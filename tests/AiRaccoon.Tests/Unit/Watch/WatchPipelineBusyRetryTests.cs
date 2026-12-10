using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Watch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Watch;

/// <summary>
///     ADR-0168 decision 2: a busy bank is transient, so the digest is retried in place and an
///     exhausted retry leaves the watch's state and its five-failure stop untouched.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class WatchPipelineBusyRetryTests : IDisposable
{
    private const string Project = "acme";
    private const int DigestFailedEventId = 304;
    private const int AttemptsPerDigest = 3;

    private readonly TempDir _dir = TempDir.New("pipeline-busy-retry");
    private readonly WatchTestStack _stack = new();
    private readonly FakeLogCollector _logs = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Digest_ThatLosesTheLockOnce_IsRetriedInPlaceWithoutAFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = await WriteAsync("busy.md");
        var recorder = new RecordingWatchRetryPolicy(_stack.RetryPolicy);
        var executor = new BusyExecutor(_stack.Executor, busyCalls: 1);
        var pipeline = Pipeline(executor, recorder);

        await TickAsync(pipeline, file, ct);

        executor.DigestCalls.ShouldBe(2, "the busy attempt is retried in place, not surfaced to the watch");
        recorder.Failures.ShouldBe(0, "a lock is not a fault, so the retry counter is untouched");
        _logs.GetSnapshot().ShouldNotContain(r => r.Id.Id == DigestFailedEventId,
            "the retried digest succeeded, so nothing is reported as a digest failure");
        pipeline.GetStatuses(Project).Single().State.ShouldBe(WatchState.Healthy);
    }

    [Fact]
    public async Task FiveBusyDigests_NeitherStopTheWatchNorSetTheFileAside()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = await WriteAsync("busy.md");
        var recorder = new RecordingWatchRetryPolicy(_stack.RetryPolicy);
        var executor = new BusyExecutor(_stack.Executor, busyCalls: int.MaxValue);
        var pipeline = Pipeline(executor, recorder);

        for (var i = 0; i < 5; i++)
        {
            await TickAsync(pipeline, file, ct);
        }

        executor.DigestCalls.ShouldBe(5 * AttemptsPerDigest, "every digest spends its three attempts before it gives up");
        executor.SetAsideCalls.ShouldBe(0, "a lock never sets a file aside");
        executor.WasSetAsideCalls.ShouldBe(0, "the exhausted retry does not even ask whether the file was set aside");
        recorder.Failures.ShouldBe(0, "five transient locks must not reach the five-failure stop");
        pipeline.GetStatuses(Project).Single().State.ShouldNotBe(WatchState.Stopped);
        _logs.GetSnapshot().Count(r => r.Id.Id == DigestFailedEventId).ShouldBe(5,
            "each exhausted digest still reports the existing digest failure");
    }

    /// <summary>
    ///     A lost claim leaves the path scheduled. Dispatch removes the pending entry before it runs the
    ///     job, so a bare return would drop this edit: the mirror would keep the older version until the
    ///     file changed again.
    /// </summary>
    [Fact]
    public async Task Digest_ThatLosesTheClaim_ComesBackOnTheNextTickAndThenSettles()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = await WriteAsync("claimed.md");
        var recorder = new RecordingWatchRetryPolicy(_stack.RetryPolicy);
        var executor = new LosingClaimExecutor(_stack.Executor, losingCalls: 1);
        var pipeline = Pipeline(executor, recorder);

        await TickAsync(pipeline, file, ct);
        _stack.Memory.Ingested.ShouldBeEmpty("the loser reads nothing, so nothing is ingested yet");

        // No new event: only a requeued path can be dispatched on the next tick.
        await TickOnlyAsync(pipeline, ct);

        executor.DigestCalls.ShouldBe(2, "the path was offered again on the next tick");
        _stack.Memory.Ingested.ShouldNotBeEmpty("and the second attempt ingested it");
        recorder.Failures.ShouldBe(0, "contention is not a fault");
    }

    /// <summary>
    ///     A rename deletes its source before it can lose the claim, and that delete is not idempotent
    ///     once the user recreates the file: replaying the rename would drop the rows of a file that is
    ///     back on disk. Repeated claim loss must retry the destination alone.
    /// </summary>
    [Fact]
    public async Task Rename_ThatLosesTheClaimRepeatedly_DeletesItsSourceOnlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var from = await WriteAsync("renamed-from.md");
        var to = await WriteAsync("renamed-to.md");
        var recorder = new RecordingWatchRetryPolicy(_stack.RetryPolicy);
        var executor = new RenameLosingClaimExecutor(_stack.Executor, _stack.Memory, losingCalls: 2);
        var pipeline = Pipeline(executor, recorder);

        pipeline.Enqueue(new WatchEvent(Project, to, WatchEventKind.Renamed, from));
        _stack.Time.Advance(TimeSpan.FromMinutes(1));
        await pipeline.TickOnceAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

        // The source is back on disk by now, as a branch switch or a recreate would leave it.
        await File.WriteAllTextAsync(from, "recreated", ct);
        await TickOnlyAsync(pipeline, ct);
        await TickOnlyAsync(pipeline, ct);

        executor.SourcesSeen.ShouldBe([from], "the retry carries no source path, so the rename cannot be replayed");
        _stack.Memory.DeletedPaths.Count(d => d.Path == from).ShouldBe(1,
            "the source cleanup ran once; a replay would have deleted the recreated file's rows");
        _stack.Memory.Ingested.ShouldContain(i => i.Path == to, "and the destination finally landed");
        recorder.Failures.ShouldBe(0, "contention is still not a fault");
    }

    private WatchPipeline Pipeline(IWatchDigestExecutor executor, IWatchRetryPolicy retryPolicy)
    {
        var pipeline = new WatchPipeline(new WatchScheduler(), executor, retryPolicy, _stack.ScanGuard,
            _stack.Memory, _stack.Time, new FakeLogger<WatchPipeline>(_logs));
        pipeline.RegisterWatch(Project, _dir.Path);
        return pipeline;
    }

    /// <summary>Advance past the tick interval, then run one tick — the retry itself waits for nothing.</summary>
    private async Task TickAsync(WatchPipeline pipeline, string file, CancellationToken ct)
    {
        pipeline.Enqueue(new WatchEvent(Project, file, WatchEventKind.Changed));
        _stack.Time.Advance(TimeSpan.FromMinutes(1));
        await pipeline.TickOnceAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    /// <summary>Runs a tick with no new event, so only a path the pipeline still holds can be dispatched.</summary>
    private async Task TickOnlyAsync(WatchPipeline pipeline, CancellationToken ct)
    {
        _stack.Time.Advance(TimeSpan.FromMinutes(1));
        await pipeline.TickOnceAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    private async Task<string> WriteAsync(string name)
    {
        var file = _dir.File(name);
        await File.WriteAllTextAsync(file, "v1", TestContext.Current.CancellationToken);
        return file;
    }

    /// <summary>The real executor behind a busy window; only the first <c>busyCalls</c> digests lose the lock.</summary>
    private sealed class BusyExecutor(IWatchDigestExecutor inner, int busyCalls) : IWatchDigestExecutor
    {
        private int _digestCalls;

        public int DigestCalls => Volatile.Read(ref _digestCalls);

        public int SetAsideCalls { get; private set; }

        public int WasSetAsideCalls { get; private set; }

        public Task<WatchDigestOutcome> DigestAsync(string projectId, string watchPath, string filePath,
            WatchEventKind kind, string? oldPath, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _digestCalls) <= busyCalls)
            {
                throw new SqliteException("database is locked", 5);
            }

            return inner.DigestAsync(projectId, watchPath, filePath, kind, oldPath, cancellationToken);
        }

        public Task<bool> WasSetAsideAsync(string projectId, string filePath,
            CancellationToken cancellationToken = default)
        {
            WasSetAsideCalls++;
            return inner.WasSetAsideAsync(projectId, filePath, cancellationToken);
        }

        public Task<bool> SetAsideAsync(string projectId, string filePath, DigestAttempt attempt,
            CancellationToken cancellationToken = default)
        {
            SetAsideCalls++;
            return inner.SetAsideAsync(projectId, filePath, attempt, cancellationToken);
        }
    }

    /// <summary>Loses the claim for the first <c>losingCalls</c> digests, as a second process would.</summary>
    private sealed class LosingClaimExecutor(IWatchDigestExecutor inner, int losingCalls) : IWatchDigestExecutor
    {
        private int _digestCalls;

        public int DigestCalls => Volatile.Read(ref _digestCalls);

        public Task<WatchDigestOutcome> DigestAsync(string projectId, string watchPath, string filePath,
            WatchEventKind kind, string? oldPath, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _digestCalls) <= losingCalls
                ? Task.FromResult(new WatchDigestOutcome(null, ClaimLost: true))
                : inner.DigestAsync(projectId, watchPath, filePath, kind, oldPath, cancellationToken);

        public Task<bool> WasSetAsideAsync(string projectId, string filePath,
            CancellationToken cancellationToken = default) =>
            inner.WasSetAsideAsync(projectId, filePath, cancellationToken);

        public Task<bool> SetAsideAsync(string projectId, string filePath, DigestAttempt attempt,
            CancellationToken cancellationToken = default) =>
            inner.SetAsideAsync(projectId, filePath, attempt, cancellationToken);
    }

    /// <summary>
    ///     Loses the claim for the first <c>losingCalls</c> digests, after doing the source cleanup a rename
    ///     does before it can lose one; the caller asserts the cleanup is never repeated.
    /// </summary>
    private sealed class RenameLosingClaimExecutor(
        IWatchDigestExecutor inner, FakeWatchMemoryStore memory, int losingCalls) : IWatchDigestExecutor
    {
        private int _digestCalls;

        public List<string> SourcesSeen { get; } = [];

        public async Task<WatchDigestOutcome> DigestAsync(string projectId, string watchPath, string filePath,
            WatchEventKind kind, string? oldPath, CancellationToken cancellationToken = default)
        {
            if (oldPath is not null)
            {
                SourcesSeen.Add(oldPath);
            }

            if (Volatile.Read(ref _digestCalls) is var seen && seen < losingCalls)
            {
                Interlocked.Increment(ref _digestCalls);
                if (oldPath is not null)
                {
                    await memory.DeleteSourcePathAsync(projectId, oldPath, cancellationToken);
                }

                return new WatchDigestOutcome(null, ClaimLost: true);
            }

            return await inner.DigestAsync(projectId, watchPath, filePath, kind, oldPath, cancellationToken);
        }

        public Task<bool> WasSetAsideAsync(string projectId, string filePath,
            CancellationToken cancellationToken = default) =>
            inner.WasSetAsideAsync(projectId, filePath, cancellationToken);

        public Task<bool> SetAsideAsync(string projectId, string filePath, DigestAttempt attempt,
            CancellationToken cancellationToken = default) =>
            inner.SetAsideAsync(projectId, filePath, attempt, cancellationToken);
    }

    /// <summary>Counts the failure path so a transient lock shows up as an untouched watch.</summary>
    private sealed class RecordingWatchRetryPolicy(IWatchRetryPolicy inner) : IWatchRetryPolicy
    {
        public int Failures { get; private set; }

        public bool ShouldAttempt(string projectId, string watchPath, DateTimeOffset now) =>
            inner.ShouldAttempt(projectId, watchPath, now);

        public bool IsStopped(string projectId, string watchPath) => inner.IsStopped(projectId, watchPath);

        public WatchState RecordFailure(string projectId, string watchPath, DateTimeOffset now)
        {
            Failures++;
            return inner.RecordFailure(projectId, watchPath, now);
        }

        public void RecordSuccess(string projectId, string watchPath) => inner.RecordSuccess(projectId, watchPath);

        public void Forget(string projectId, string watchPath) => inner.Forget(projectId, watchPath);
    }
}
