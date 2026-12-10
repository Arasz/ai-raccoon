using System.Data.Common;
using System.Threading.Channels;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Sqlite;
using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Watch;

/// <summary>Runtime (non-persisted) status of one registered watch.</summary>
internal sealed record WatchRuntimeState(WatchState State, string? LastError, DateTimeOffset? LastSync);

public interface IWatchPipeline
{
    /// <summary>
    ///     Raised synchronously from <see cref="WatchPipeline.UnregisterWatch" />, the removal choke point.
    ///     Callers can invalidate their liveness bookkeeping immediately, without waiting for a poll.
    /// </summary>
    event Action<string, string>? Unregistered;

    /// <summary>
    ///     Raised after a watch's first successful digest following a failure, with its project id and
    ///     normalized path: the failed digest dropped its event, so the watch needs a changed-files scan.
    /// </summary>
    event Action<string, string>? Recovered;

    /// <summary>True when the watch stopped checking after repeated failures (it stays so until removed).</summary>
    bool IsStopped(string projectId, string path);

    /// <summary>Thread-safe entry point for the event source; writes into the single channel.</summary>
    void Enqueue(WatchEvent evt);

    /// <summary>Registers a watch's runtime state (Scanning); idempotent — a re-add never resets state.</summary>
    void RegisterWatch(string projectId, string path);

    /// <summary>
    ///     Drops a watch's runtime state and any pending digests under it (remove must not resurrect),
    ///     and cancels its in-flight catch-up scan.
    /// </summary>
    void UnregisterWatch(string projectId, string path);

    /// <summary>Marks a watch scanning and clears its last error.</summary>
    void MarkScanning(string projectId, string path);

    IReadOnlyList<WatchStatus> GetStatuses(string projectId);

    /// <summary>Loop: tick every second until cancelled; a failing iteration never kills the loop.</summary>
    Task RunAsync(CancellationToken cancellationToken);
}

/// <summary>
///     Mirror pipeline core: one channel of filesystem events, per-path pending aggregation,
///     a 1s tick (injected TimeProvider), drain to the scheduler. Every iteration is contained —
///     errors land in status, and nothing escapes the MCP server.
/// </summary>
public sealed partial class WatchPipeline(
    IWatchScheduler scheduler,
    IWatchDigestExecutor executor,
    IWatchRetryPolicy retryPolicy,
    IWatchScanGuard scanGuard,
    IMemoryStore memoryStore,
    TimeProvider timeProvider,
    ILogger<WatchPipeline> logger) : IWatchPipeline
{
    private readonly Channel<WatchEvent> _events = Channel.CreateUnbounded<WatchEvent>();
    private readonly BusyRetry busyRetry = new(DigestAttempts, TimeSpan.Zero, timeProvider);
    private readonly WatchFileFailures _fileFailures = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<WatchKey, WatchEvent> _pending = [];
    private readonly Dictionary<WatchKey, WatchRuntimeState> _runtime = [];
    private readonly Dictionary<WatchKey, SortedDictionary<string, SkipReason>> _skipped = [];
    private readonly Dictionary<string, List<string>> _watchPathsByProject = [with(StringComparer.Ordinal)];

    /// <summary>Three attempts per busy digest; the cost is the bank's own busy timeout, spent twice more.</summary>
    private const int DigestAttempts = 3;

    public static TimeSpan TickInterval { get; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     Raised synchronously from <see cref="UnregisterWatch" />, the removal choke point.
    ///     Callers can invalidate their liveness bookkeeping immediately, without waiting for a poll.
    /// </summary>
    public event Action<string, string>? Unregistered;

    /// <inheritdoc />
    public event Action<string, string>? Recovered;

    /// <inheritdoc />
    public bool IsStopped(string projectId, string path) => retryPolicy.IsStopped(projectId, IngestPath.Normalize(path));

    /// <summary>Thread-safe entry point for the event source; writes into the single channel.</summary>
    public void Enqueue(WatchEvent evt)
    {
        var normalized = evt with
        {
            Path = IngestPath.Normalize(evt.Path),
            OldPath = evt.OldPath is null ? null : IngestPath.Normalize(evt.OldPath)
        };
        _events.Writer.TryWrite(normalized);
    }

    /// <summary>Registers a watch's runtime state (Scanning); idempotent — a re-add never resets state.</summary>
    public void RegisterWatch(string projectId, string path)
    {
        var normalized = IngestPath.Normalize(path);
        lock (_gate)
        {
            if (_runtime.TryAdd(new WatchKey(projectId, normalized), new WatchRuntimeState(WatchState.Scanning, null, null)))
            {
                if (!_watchPathsByProject.TryGetValue(projectId, out var watches))
                {
                    watches = [];
                    _watchPathsByProject[projectId] = watches;
                }

                watches.Add(normalized);
            }
        }
    }

    /// <summary>
    ///     Drops a watch's runtime state and any pending digests under it (remove must not resurrect),
    ///     and cancels its in-flight catch-up scan.
    /// </summary>
    public void UnregisterWatch(string projectId, string path)
    {
        var normalized = IngestPath.Normalize(path);
        lock (_gate)
        {
            _runtime.Remove(new WatchKey(projectId, normalized));
            _skipped.Remove(new WatchKey(projectId, normalized));
            if (_watchPathsByProject.TryGetValue(projectId, out var watches))
            {
                watches.Remove(normalized);
            }

            foreach (var key in _pending.Keys
                         .Where(k => k.ProjectId == projectId && IngestPath.IsWithinScope(k.Path, normalized))
                         .ToArray())
            {
                _pending.Remove(key);
            }
        }

        retryPolicy.Forget(projectId, normalized);
        _fileFailures.ForgetWatch(new WatchKey(projectId, normalized));
        scanGuard.Cancel(projectId, normalized);
        Unregistered?.Invoke(projectId, normalized);
    }

    /// <summary>Marks a watch scanning and clears its last error.</summary>
    public void MarkScanning(string projectId, string path)
    {
        var normalized = IngestPath.Normalize(path);
        lock (_gate)
        {
            if (_runtime.TryGetValue(new WatchKey(projectId, normalized), out var current))
            {
                _runtime[new WatchKey(projectId, normalized)] = current with { State = WatchState.Scanning, LastError = null };
            }
        }
    }

    public IReadOnlyList<WatchStatus> GetStatuses(string projectId)
    {
        lock (_gate)
        {
            return
            [
                .. _runtime
                    .Where(kv => kv.Key.ProjectId == projectId)
                    .Select(kv => ToStatus(kv.Key, kv.Value))
                    .OrderBy(s => s.Path, IngestPath.PathComparer)
            ];
        }
    }

    /// <summary>Loop: tick every second until cancelled; a failing iteration never kills the loop.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TickInterval, timeProvider, cancellationToken);
                await TickOnceAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Log.PipelineLoopError(logger, ex);
            }
        }
    }

    /// <summary>Moves a Scanning watch to Healthy with LastSync now, after a scan that queued no digest; any other state stays.</summary>
    public void MarkSynced(string projectId, string path)
    {
        var key = new WatchKey(projectId, IngestPath.Normalize(path));
        lock (_gate)
        {
            if (_runtime.TryGetValue(key, out var current) && current.State == WatchState.Scanning)
            {
                _runtime[key] = new WatchRuntimeState(WatchState.Healthy, null, timeProvider.GetUtcNow());
            }
        }
    }

    /// <summary>
    ///     Forgets a watch's skipped files ahead of a full scan, which re-reports whatever is still
    ///     skipped; a file the scan now filters out (an ignore edit) is otherwise never digested again.
    /// </summary>
    public void ClearSkips(string projectId, string path)
    {
        lock (_gate)
        {
            _skipped.Remove(new WatchKey(projectId, IngestPath.Normalize(path)));
        }
    }

    /// <summary>Forgets a watch's skipped files that no longer exist — a delete whose event was missed.</summary>
    public void ForgetMissingSkips(string projectId, string path)
    {
        var key = new WatchKey(projectId, IngestPath.Normalize(path));
        string[] listed;
        lock (_gate)
        {
            listed = _skipped.TryGetValue(key, out var files) ? [.. files.Keys] : [];
        }

        var missing = listed.Where(file => !File.Exists(file)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_skipped.TryGetValue(key, out var files))
            {
                missing.ForEach(file => files.Remove(file));
            }
        }
    }

    private WatchStatus ToStatus(WatchKey key, WatchRuntimeState state)
    {
        var skipped = _skipped.GetValueOrDefault(key);
        return new WatchStatus(key.ProjectId, key.Path, state.State, state.LastError, state.LastSync,
            skipped?.Count ?? 0,
            skipped?.Take(WatchStatus.MaxListedSkips).Select(kv => new SkippedFile(kv.Key, kv.Value)).ToArray());
    }

    /// <summary>One tick: fold channel events into pending, drain due paths to the scheduler, await the batch.</summary>
    internal async Task TickOnceAsync(CancellationToken cancellationToken)
    {
        while (_events.Reader.TryRead(out var evt))
        {
            lock (_gate)
            {
                _pending[new WatchKey(evt.ProjectId, evt.Path)] = evt;
            }
        }

        var now = timeProvider.GetUtcNow();
        var jobs = new List<WatchJob>();
        lock (_gate)
        {
            foreach (var (key, evt) in _pending)
            {
                var watchPath = FindContainingWatch(key.ProjectId, evt.Path);
                if (watchPath is null)
                {
                    _pending.Remove(key);
                    continue;
                }

                if (!retryPolicy.ShouldAttempt(key.ProjectId, watchPath, now))
                {
                    if (retryPolicy.IsStopped(key.ProjectId, watchPath))
                    {
                        _pending.Remove(key);
                    }

                    continue;
                }

                _pending.Remove(key);
                jobs.Add(new WatchJob(evt, watchPath));
            }
        }

        if (jobs.Count == 0)
        {
            return;
        }

        var concurrency = await ResolveConcurrencyAsync(jobs, cancellationToken);
        await scheduler.RunBatchAsync(jobs, concurrency, RunJobAsync, cancellationToken);
    }

    /// <summary>Puts an event back in the pending set, so the next tick offers it to the scheduler again.</summary>
    private void Requeue(WatchEvent evt)
    {
        lock (_gate)
        {
            _pending[new WatchKey(evt.ProjectId, evt.Path)] = evt;
        }
    }

    private async Task RunJobAsync(WatchJob job, CancellationToken cancellationToken)
    {
        var evt = job.Event;
        var attempt = DigestAttempt.Begin(evt.Path, timeProvider);
        try
        {
            var outcome = await busyRetry.RunAsync(() => executor.DigestAsync(evt.ProjectId, job.WatchPath, evt.Path,
                evt.Kind, evt.OldPath, cancellationToken), cancellationToken);
            if (evt.OldPath is null && outcome.WasDirectory)
            {
                MarkSynced(evt.ProjectId, job.WatchPath);
                return;
            }

            if (outcome.ClaimLost)
            {
                // Another holder has the path: no read happened, so there is nothing to settle, and a
                // success here would reset the file's failure streak and clear a real skip reason. The
                // path must stay scheduled, though, because dispatch already removed its pending entry
                // and the holder's completion second can move `updated_at` past this edit's write time,
                // which would leave newer content out of the mirror until the file changed again.
                if (evt.OldPath is not null)
                {
                    // A rename's source side ran before the digest could lose its claim, and deleting a
                    // path is not idempotent once the user recreates that file: replaying the rename
                    // would drop the rows of a file that exists on disk again. Retry only the
                    // destination, and settle the source's status here rather than on a success that may
                    // never arrive.
                    _fileFailures.Forget(new WatchKey(evt.ProjectId, evt.OldPath));
                    Requeue(new WatchEvent(evt.ProjectId, evt.Path, evt.Kind));
                    return;
                }

                Requeue(evt);
                return;
            }

            var skip = outcome.Skipped;
            _fileFailures.RecordSuccess(new WatchKey(evt.ProjectId, job.WatchPath), new WatchKey(evt.ProjectId, evt.Path));
            if (evt.OldPath is not null)
            {
                _fileFailures.Forget(new WatchKey(evt.ProjectId, evt.OldPath));
            }

            Settle(job, skip);
            if (skip is { } reason)
            {
                Log.FileSkipped(logger, evt.Path, reason.ToWireName());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex.IsBankBusy())
        {
            // A lock is transient, not a fault: neither the file nor the watch's five-failure stop is
            // touched, and the old fingerprint leaves the file due for the next changed-files scan.
            // Each lost attempt already waited the bank's 5 s busy timeout before it threw, so the
            // retry is immediate: an exhausted digest costs about 10 s of a scheduler slot, not a
            // further sleep on top (ADR-0168 decision 2).
            Log.DigestFailed(logger, evt.Path, ex);
        }
        catch (Exception ex)
        {
            Log.DigestFailed(logger, evt.Path, ex);
            if (ex is not (DbException or TimeoutException) && await TrySetAsideAsync(job, attempt, cancellationToken))
            {
                return;
            }

            var state = retryPolicy.RecordFailure(evt.ProjectId, job.WatchPath, timeProvider.GetUtcNow());
            lock (_gate)
            {
                // Same rule on the failure path: a removed watch stays removed.
                if (_runtime.TryGetValue(new WatchKey(evt.ProjectId, job.WatchPath), out var current))
                {
                    _runtime[new WatchKey(evt.ProjectId, job.WatchPath)] =
                        current with { State = state, LastError = $"{evt.Path}: {ex.Message}" };
                }
            }
        }
    }

    /// <summary>Records a finished digest on its watch, and raises <see cref="Recovered" /> after a failure.</summary>
    private void Settle(WatchJob job, SkipReason? skip)
    {
        var evt = job.Event;
        retryPolicy.RecordSuccess(evt.ProjectId, job.WatchPath);
        var recovered = SettleRegisteredWatch(job, skip);

        if (recovered)
        {
            Recovered?.Invoke(evt.ProjectId, job.WatchPath);
        }
    }

    /// <summary>Settles a watch only while it remains registered and returns whether it recovered.</summary>
    private bool SettleRegisteredWatch(WatchJob job, SkipReason? skip)
    {
        var evt = job.Event;
        var key = new WatchKey(evt.ProjectId, job.WatchPath);
        lock (_gate)
        {
            if (!_runtime.TryGetValue(key, out var previous))
            {
                return false;
            }

            var recovered = previous.State == WatchState.Retrying;
            _runtime[key] = new WatchRuntimeState(WatchState.Healthy, null, timeProvider.GetUtcNow());
            RecordSkip(key, evt, skip);
            return recovered;
        }
    }

    /// <summary>
    ///     Counts the failure and sets the file aside when it was set aside before, or when it keeps
    ///     failing while other files of the watch succeed; false leaves the failure to the watch's retry.
    /// </summary>
    private async Task<bool> TrySetAsideAsync(WatchJob job, DigestAttempt attempt, CancellationToken cancellationToken)
    {
        var evt = job.Event;
        var atFault = _fileFailures.RecordFailure(new WatchKey(evt.ProjectId, job.WatchPath),
            new WatchKey(evt.ProjectId, evt.Path));

        try
        {
            if (!atFault && !await executor.WasSetAsideAsync(evt.ProjectId, evt.Path, cancellationToken))
            {
                return false;
            }

            if (!await executor.SetAsideAsync(evt.ProjectId, evt.Path, attempt, cancellationToken))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.SetAsideFailed(logger, evt.Path, ex);
            return false;
        }

        _fileFailures.EndStreak(new WatchKey(evt.ProjectId, job.WatchPath));
        Settle(job, SkipReason.Failed);
        Log.FileSetAside(logger, evt.Path);
        return true;
    }

    /// <summary>
    ///     Lists a skipped file under its watch; a digest that indexed, removed or excluded it takes
    ///     it off the list, with a renamed-away old path and anything under a vanished directory. Caller holds the gate.
    /// </summary>
    private void RecordSkip(WatchKey key, WatchEvent evt, SkipReason? skip)
    {
        if (!_skipped.TryGetValue(key, out var files))
        {
            if (skip is null)
            {
                return;
            }

            files = [with(StringComparer.Ordinal)];
            _skipped[key] = files;
        }

        if (evt.OldPath is not null)
        {
            foreach (var moved in files.Keys.Where(path => IngestPath.IsWithinScope(path, evt.OldPath)).ToArray())
            {
                files.Remove(moved);
            }
        }

        if (skip is { } reason)
        {
            files[evt.Path] = reason;
        }
        else if (!File.Exists(evt.Path) && !Directory.Exists(evt.Path))
        {
            foreach (var gone in files.Keys.Where(path => IngestPath.IsWithinScope(path, evt.Path)).ToArray())
            {
                files.Remove(gone);
            }
        }
        else
        {
            files.Remove(evt.Path);
        }
    }

    /// <summary>Most specific registered watch containing the file (deterministic digest ownership).</summary>
    private string? FindContainingWatch(string projectId, string filePath)
    {
        if (!_watchPathsByProject.TryGetValue(projectId, out var watches))
        {
            return null;
        }

        string? best = null;
        foreach (var watch in watches)
        {
            if (IngestPath.IsWithinScope(filePath, watch) && (best is null || watch.Length > best.Length))
            {
                best = watch;
            }
        }

        return best;
    }

    private async Task<Dictionary<string, int>> ResolveConcurrencyAsync(IReadOnlyList<WatchJob> jobs,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, int>();
        foreach (var projectId in jobs.Select(j => j.Event.ProjectId).Distinct())
        {
            var settings = new Dictionary<string, string?>
            {
                [WatchConfigKeys.ConcurrencyProject(projectId)] =
                    await memoryStore.GetSettingAsync(WatchConfigKeys.ConcurrencyProject(projectId),
                        cancellationToken),
                [WatchConfigKeys.ConcurrencyGlobal] =
                    await memoryStore.GetSettingAsync(WatchConfigKeys.ConcurrencyGlobal, cancellationToken)
            };
            result[projectId] = WatchConfig.Resolve(projectId, key => settings.GetValueOrDefault(key)).Concurrency;
        }

        return result;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 302, Level = LogLevel.Error, Message = "Watch pipeline loop iteration failed")]
        public static partial void PipelineLoopError(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 303, Level = LogLevel.Debug, Message = "Watch skipped {Path}: {Reason}")]
        public static partial void FileSkipped(ILogger logger, string path, string reason);

        [LoggerMessage(EventId = 304, Level = LogLevel.Warning, Message = "Watch digest of {Path} failed")]
        public static partial void DigestFailed(ILogger logger, string path, Exception exception);

        [LoggerMessage(EventId = 305, Level = LogLevel.Warning,
            Message = "Watch set {Path} aside: its digest keeps failing; it is retried when it changes or the server restarts")]
        public static partial void FileSetAside(ILogger logger, string path);

        [LoggerMessage(EventId = 306, Level = LogLevel.Warning, Message = "Watch could not set {Path} aside")]
        public static partial void SetAsideFailed(ILogger logger, string path, Exception exception);
    }
}
