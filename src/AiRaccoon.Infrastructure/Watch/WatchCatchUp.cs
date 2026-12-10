using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Ingestion;
using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Watch;

/// <summary>
///     Catch-up scan (ADR-0121): a never-synced watch gets a full scan; otherwise each file is re-queued
///     when it has no fingerprint, its mtime is at or after its fingerprint's time, or its size differs.
///     Deletions from downtime are reconciled, and scans are single-flighted per (projectId, path).
/// </summary>
public sealed partial class WatchCatchUp(
    WatchPipeline pipeline,
    IWatchStore watchStore,
    WatchScanGuard scanGuard,
    IWatchScanLease scanLease,
    TimeProvider timeProvider,
    ILogger<WatchCatchUp> logger,
    IIgnoreRulesProvider ignoreRulesProvider,
    IndexableFileWalk walk) : IWatchScanInitiator
{
    /// <summary>
    ///     A mid-scan ignore-file edit can only ever redo the walk this many times before the
    ///     scan gives up trying to reach a stable read — defensive only; real edits settle in one.
    /// </summary>
    private const int MaxRescanAttempts = 5;

    private readonly Lock _skipRetryGate = new();
    private readonly HashSet<WatchKey> _skipsRetried = [];

    /// <summary>Task of the most recently enqueued scan (tests await it for determinism).</summary>
    internal Task? LastScan { get; private set; }

    /// <summary>
    ///     IWatchScanInitiator: triggers a full re-scan (ignore-file edit) — single-flighted,
    ///     like every other scan trigger; a scan already running is joined, not duplicated.
    /// </summary>
    void IWatchScanInitiator.EnqueueInitialScan(string projectId, string path) => EnqueueInitialScan(projectId, path);

    /// <summary>Whether a scan of this watch is running; a scan queued now would join it.</summary>
    internal bool IsScanning(string projectId, string path) => scanGuard.IsRunning(projectId, path);

    public void EnqueueInitialScan(string projectId, string path, CancellationToken cancellationToken = default) =>
        LastScan = scanGuard.Run(projectId, path, ct => ScanCoreAsync(projectId, path, false, ct), cancellationToken);

    /// <summary>Restart scan of an already-synced watch: queues only the files changed since their own fingerprint.</summary>
    public void EnqueueChangedFiles(string projectId, string path, CancellationToken cancellationToken = default) =>
        LastScan = scanGuard.Run(projectId, path, ct => ScanCoreAsync(projectId, path, true, ct), cancellationToken);

    /// <summary>Cancels every in-flight scan (host shutdown).</summary>
    public void CancelAllScans() => scanGuard.CancelAll();

    /// <summary>
    ///     Lists the files under path that are due: all of them when <paramref name="stamps" /> is null,
    ///     otherwise those with no fingerprint, an mtime at or after it, or a different size. Skips hidden
    ///     and denied directories and ignore-rule matches; a file target lists itself, a missing one nothing.
    /// </summary>
    internal static IEnumerable<string> EnumerateFiles(IndexableFileWalk walk, string path, IReadOnlyDictionary<string, WatchFileStamp>? stamps,
        IgnoreRules? ignoreRules = null, bool retrySkipped = false)
    {
        if (!Directory.Exists(path))
        {
            if (File.Exists(path) && IsDue(path, stamps, retrySkipped))
            {
                yield return path;
            }

            yield break;
        }

        var rules = ignoreRules ?? IgnoreRules.Empty;
        foreach (var file in walk.Under(path))
        {
            if (WatchDenySet.Excludes(path, file))
            {
                continue;
            }

            if (rules.HasRules && IsIgnoredFile(rules, path, file))
            {
                continue;
            }

            if (IsDue(file, stamps, retrySkipped))
            {
                yield return file;
            }
        }
    }

    private static bool IsIgnoredFile(IgnoreRules rules, string root, string file) =>
        !IgnoreRulesProvider.IsIgnoreFileName(Path.GetFileName(file)) &&
        rules.IsIgnored(Path.GetRelativePath(root, file), false);

    /// <summary>
    ///     Whether the scan queues <paramref name="file" />. A fingerprinted file deleted since the walk
    ///     listed it is not due: the reconcile pass removes its fingerprint, and the scan carries on.
    /// </summary>
    internal static bool IsDue(string file, IReadOnlyDictionary<string, WatchFileStamp>? stamps, bool retrySkipped = false)
    {
        if (stamps is null || !stamps.TryGetValue(IngestPath.Normalize(file), out var stamp))
        {
            return true;
        }

        var info = new FileInfo(file);
        if (!info.Exists)
        {
            return false;
        }

        if (retrySkipped && stamp.Skipped)
        {
            return true;
        }

        return new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds() >= stamp.UpdatedAt ||
               stamp.Size is { } size && size != info.Length;
    }

    private async Task ScanCoreAsync(string projectId, string path, bool changedOnly,
        CancellationToken cancellationToken)
    {
        if (!await scanLease.TryAcquireAsync(projectId, path, cancellationToken))
        {
            return;
        }

        var startedAt = timeProvider.GetUtcNow();
        try
        {
            var queued = 0;
            for (var attempt = 0; attempt < MaxRescanAttempts; attempt++)
            {
                var ignoreRules = await ignoreRulesProvider.LoadAsync(path, cancellationToken);
                if (await RunOnePassAsync(projectId, path, changedOnly, ignoreRules, cancellationToken) is not { } passQueued)
                {
                    // Lease lost mid-pass — already logged and released by RunOnePassAsync's caller contract.
                    return;
                }

                queued += passQueued;

                // Re-read at the end of the pass: a mid-scan ignore-file edit must apply before the
                // scan chain settles, without any new WatchScanGuard queue state (pinned H10) — the
                // running scan simply redoes its own walk, full, with fresh rules.
                var reread = await ignoreRulesProvider.LoadAsync(path, cancellationToken);
                if (reread == ignoreRules)
                {
                    break;
                }

                changedOnly = false;
            }

            // A scan that queued no digest leaves no job to settle the watch (ADR-0155).
            if (queued == 0)
            {
                pipeline.MarkSynced(projectId, path);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.ScanCancelled(logger, path, timeProvider.GetUtcNow() - startedAt);
        }
        catch (Exception ex)
        {
            Log.ScanError(logger, path, ex);
        }
        finally
        {
            // Never with the scan's own (possibly cancelled) token: a cancelled release would
            // never happen, parking the lease for a full TTL on every removal.
            await scanLease.ReleaseAsync(projectId, path, CancellationToken.None);
        }
    }

    /// <summary>One walk + reconcile pass. Returns the number of events it queued, or null when the lease was lost mid-pass (caller stops).</summary>
    private async Task<int?> RunOnePassAsync(string projectId, string path, bool changedOnly,
        IgnoreRules ignoreRules, CancellationToken cancellationToken)
    {
        var stamps = changedOnly ? await watchStore.ListFileStampsAsync(projectId, cancellationToken) : null;
        if (changedOnly)
        {
            pipeline.ForgetMissingSkips(projectId, path);
        }
        else
        {
            pipeline.ClearSkips(projectId, path);
            // ADR-0168 decision 3: a full re-scan exists because a fingerprint may be wrong, so it
            // drops the recorded file state and reads every file instead of trusting its metadata.
            await watchStore.InvalidateFileStampsAsync(projectId, path, cancellationToken);
        }

        var retrySkipped = changedOnly && !HasRetriedSkips(projectId, path);
        var nextRenew = timeProvider.GetUtcNow() + SqliteWatchScanLease.HeartbeatInterval;
        var queued = 0;
        foreach (var file in EnumerateFiles(walk, path, stamps, ignoreRules, retrySkipped))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Renew before enqueueing, never after: a lost lease must add nothing further.
            var now = timeProvider.GetUtcNow();
            if (now >= nextRenew)
            {
                if (!await scanLease.TryRenewAsync(projectId, path, cancellationToken))
                {
                    Log.ScanLeaseLost(logger, path);
                    return null;
                }

                nextRenew = timeProvider.GetUtcNow() + SqliteWatchScanLease.HeartbeatInterval;
            }

            pipeline.Enqueue(new WatchEvent(projectId, file, WatchEventKind.Created));
            queued++;
        }

        queued += await ReconcileAsync(projectId, path, ignoreRules, cancellationToken);
        if (retrySkipped)
        {
            MarkSkipsRetried(projectId, path);
        }

        return queued;
    }

    /// <summary>
    ///     One walk of the fingerprinted files under the watch: a file missing on disk was deleted
    ///     while the server was down, and one the exclusion rule (#494) or an ignore rule now covers
    ///     was indexed before that rule applied. Either way, enqueue Deleted so the digest's own gate
    ///     removes the stale chunks and the fingerprint.
    /// </summary>
    private async Task<int> ReconcileAsync(string projectId, string watchPath, IgnoreRules ignoreRules,
        CancellationToken cancellationToken)
    {
        var queued = 0;
        foreach (var file in await watchStore.ListFilesAsync(projectId, cancellationToken))
        {
            if (!IngestPath.IsWithinScope(file, watchPath))
            {
                continue;
            }

            if (!File.Exists(file) || WatchDenySet.Excludes(watchPath, file) ||
                ignoreRules.HasRules && IsIgnoredFile(ignoreRules, watchPath, file))
            {
                pipeline.Enqueue(new WatchEvent(projectId, file, WatchEventKind.Deleted));
                queued++;
            }
        }

        return queued;
    }

    /// <summary>
    ///     Whether a completed changed-files pass already retried this watch's skip-marked files in this
    ///     process; until one has, each pass retries them, so the skip list is rebuilt after a start (ADR-0153).
    /// </summary>
    private bool HasRetriedSkips(string projectId, string path)
    {
        lock (_skipRetryGate)
        {
            return _skipsRetried.Contains(new WatchKey(projectId, path));
        }
    }

    private void MarkSkipsRetried(string projectId, string path)
    {
        lock (_skipRetryGate)
        {
            _skipsRetried.Add(new WatchKey(projectId, path));
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 310, Level = LogLevel.Error, Message = "Watch catch-up scan failed for {Path}")]
        public static partial void ScanError(ILogger logger, string path, Exception exception);

        [LoggerMessage(EventId = 311, Level = LogLevel.Information,
            Message = "Watch catch-up scan for {Path} cancelled after {Elapsed}")]
        public static partial void ScanCancelled(ILogger logger, string path, TimeSpan elapsed);

        [LoggerMessage(EventId = 312, Level = LogLevel.Warning,
            Message = "Watch catch-up scan for {Path} lost its lease to another process and stopped")]
        public static partial void ScanLeaseLost(ILogger logger, string path);
    }
}
