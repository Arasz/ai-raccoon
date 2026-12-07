using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Watch;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Watch;

/// <summary>A file whose digest keeps failing is set aside as skipped, so it cannot loop the watch.</summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class WatchPipelineFailingFileTests : IDisposable
{
    private const string Project = "acme";

    private readonly TempDir _dir = TempDir.New("pipeline-failing-file");
    private readonly WatchTestStack _stack = new();

    public WatchPipelineFailingFileTests() => _stack.Pipeline.RegisterWatch(Project, _dir.Path);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task ThirdFailure_WithOtherFilesSucceedingBetween_ListsTheFileAsSkipped()
    {
        var bad = await WriteAsync("bad.md");
        var good = await WriteAsync("good.md");

        for (var i = 0; i < 3; i++)
        {
            await DigestAsync(bad, new ArgumentException("poison"));
            await File.WriteAllTextAsync(good, $"v{i}", TestContext.Current.CancellationToken);
            await DigestAsync(good, null);
        }

        var status = Status();
        status.State.ShouldBe(WatchState.Healthy);
        status.Skipped.ShouldBe([new SkippedFile(bad, SkipReason.Failed)]);
        _stack.Store.PeekFingerprint(Project, bad).ShouldNotBeNull().ShouldStartWith("skip:");
    }

    [Fact]
    public async Task FifthFailure_OfTheOnlyFile_SetsItAside_InsteadOfStoppingTheWatch()
    {
        var bad = await WriteAsync("bad.md");

        for (var i = 0; i < 4; i++)
        {
            await DigestAsync(bad, new ArgumentException("poison"));
        }

        Status().State.ShouldBe(WatchState.Retrying);
        Status().SkippedCount.ShouldBe(0);
        await DigestAsync(bad, new ArgumentException("poison"));

        Status().State.ShouldBe(WatchState.Healthy);
        Status().Skipped.ShouldBe([new SkippedFile(bad, SkipReason.Failed)]);
    }

    [Fact]
    public async Task FiveFailures_OfDifferentFiles_StopTheWatch()
    {
        var first = await WriteAsync("first.md");
        var second = await WriteAsync("second.md");

        for (var i = 0; i < 5; i++)
        {
            await DigestAsync(i % 2 == 0 ? first : second, new ArgumentException("poison"));
        }

        Status().State.ShouldBe(WatchState.Stopped);
        Status().SkippedCount.ShouldBe(0);
    }

    [Fact]
    public async Task AFileSetAsideAlone_StartsAFreshStreakForTheNextOne()
    {
        var first = await WriteAsync("first.md");
        var second = await WriteAsync("second.md");
        foreach (var file in new[] { first, second })
        {
            for (var i = 0; i < 5; i++)
            {
                await DigestAsync(file, new ArgumentException("poison"));
            }
        }

        Status().State.ShouldBe(WatchState.Healthy);
        Status().SkippedCount.ShouldBe(2);
    }

    /// <summary>A directory event digests no file, so it neither clears a failure nor blames a file.</summary>
    [Fact]
    public async Task DirectoryEvents_AreNotSuccesses_SoTheyDoNotBlameTheOnlyFileEarly()
    {
        var bad = await WriteAsync("bad.md");
        var sub = _dir.File("sub");
        Directory.CreateDirectory(sub);

        for (var i = 0; i < 4; i++)
        {
            await DigestAsync(bad, new ArgumentException("poison"));
            await DigestAsync(sub, null);
        }

        Status().State.ShouldBe(WatchState.Retrying);
        Status().SkippedCount.ShouldBe(0);
    }

    [Fact]
    public async Task DirectoryRemovedDuringItsEvent_IsStillNotASuccess()
    {
        var bad = await WriteAsync("bad.md");
        var sub = _dir.File("sub");
        var pipeline = new WatchPipeline(new WatchScheduler(), new RemovesDirectoryAfterDigest(_stack.Executor),
            _stack.RetryPolicy, _stack.ScanGuard, _stack.Memory, _stack.Time, NullLogger<WatchPipeline>.Instance);
        pipeline.RegisterWatch(Project, _dir.Path);

        for (var i = 0; i < 4; i++)
        {
            Directory.CreateDirectory(sub);
            await DigestAsync(bad, new ArgumentException("poison"), pipeline);
            await DigestAsync(sub, null, pipeline);
        }

        var status = pipeline.GetStatuses(Project).Single();
        status.State.ShouldBe(WatchState.Retrying);
        status.SkippedCount.ShouldBe(0);
    }

    [Theory]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(SqliteException))]
    public async Task StorageFailures_NeverSetTheFileAside(Type error)
    {
        var bad = await WriteAsync("bad.md");
        var storage = error == typeof(SqliteException) ? new SqliteException("busy", 5) : (Exception)new TimeoutException();

        await FailBetweenSuccessesAsync(bad, storage, 4);

        Status().SkippedCount.ShouldBe(0);
        _stack.Store.PeekFingerprint(Project, bad).ShouldBeNull();
    }

    [Fact]
    public async Task SuccessOfTheFile_ResetsItsFailureCount()
    {
        var file = await WriteAsync("a.md");
        await FailBetweenSuccessesAsync(file, new ArgumentException("poison"), 2);
        await DigestAsync(file, null);
        await File.WriteAllTextAsync(file, "v2", TestContext.Current.CancellationToken);

        await FailBetweenSuccessesAsync(file, new ArgumentException("poison"), 1);

        Status().SkippedCount.ShouldBe(0);
    }

    [Fact]
    public async Task SetAsideFile_ThatDigestsAgain_LeavesTheSkippedList()
    {
        var file = await WriteAsync("a.md");
        await FailBetweenSuccessesAsync(file, new ArgumentException("poison"), 3);

        await DigestAsync(file, null);

        Status().SkippedCount.ShouldBe(0);
        _stack.Store.PeekFingerprint(Project, file).ShouldNotBeNull().ShouldNotStartWith("skip:");
    }

    [Fact]
    public async Task SetAsideFile_FailingOnceAfterARestart_IsListedAgainAtOnce()
    {
        var file = await WriteAsync("a.md");
        await FailBetweenSuccessesAsync(file, new ArgumentException("poison"), 3);

        _stack.Pipeline.UnregisterWatch(Project, _dir.Path);
        _stack.Pipeline.RegisterWatch(Project, _dir.Path);
        await DigestAsync(file, new ArgumentException("poison"));

        Status().State.ShouldBe(WatchState.Healthy);
        Status().Skipped.ShouldBe([new SkippedFile(file, SkipReason.Failed)]);
    }

    [Theory]
    [InlineData("v2", 0)]
    [InlineData("a longer v2", -60)]
    public async Task FileChangedDuringTheFailedAttempt_StaysDueForTheNextScan(string content, int mtimeOffsetSeconds)
    {
        var file = await WriteAsync("a.md");
        await FailBetweenSuccessesAsync(file, new ArgumentException("poison"), 2);
        _stack.Memory.OnFailingIngest = _ =>
        {
            File.WriteAllText(file, content);
            File.SetLastWriteTimeUtc(file, _stack.Time.GetUtcNow().AddSeconds(mtimeOffsetSeconds).UtcDateTime);
            _stack.Time.Advance(TimeSpan.FromSeconds(5));
        };

        await DigestAsync(file, new ArgumentException("poison"));

        Status().Skipped.ShouldBe([new SkippedFile(file, SkipReason.Failed)]);
        WatchCatchUp.IsDue(file, await StampsAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task SetAsideFile_LeftUnchanged_IsNotDueForTheNextScan()
    {
        var file = await WriteAsync("a.md");
        File.SetLastWriteTimeUtc(file, _stack.Time.GetUtcNow().AddMinutes(-1).UtcDateTime);

        await FailBetweenSuccessesAsync(file, new ArgumentException("poison"), 3);

        Status().SkippedCount.ShouldBe(1);
        WatchCatchUp.IsDue(file, await StampsAsync()).ShouldBeFalse();
    }

    private Task<IReadOnlyDictionary<string, WatchFileStamp>> StampsAsync() =>
        _stack.Store.ListFileStampsAsync(Project, TestContext.Current.CancellationToken);

    private async Task FailBetweenSuccessesAsync(string bad, Exception error, int times)
    {
        var good = _dir.File("good.md");
        for (var i = 0; i < times; i++)
        {
            await DigestAsync(bad, error);
            await File.WriteAllTextAsync(good, Guid.NewGuid().ToString(), TestContext.Current.CancellationToken);
            await DigestAsync(good, null);
        }
    }

    private WatchStatus Status() => _stack.Pipeline.GetStatuses(Project).Single();

    private async Task<string> WriteAsync(string name)
    {
        var file = _dir.File(name);
        await File.WriteAllTextAsync(file, "v1", TestContext.Current.CancellationToken);
        return file;
    }

    private async Task DigestAsync(string file, Exception? error, WatchPipeline? pipeline = null)
    {
        pipeline ??= _stack.Pipeline;
        _stack.Memory.IngestError = error;
        pipeline.Enqueue(new WatchEvent(Project, file, WatchEventKind.Changed));
        _stack.Time.Advance(TimeSpan.FromMinutes(1));
        await pipeline.TickOnceAsync(TestContext.Current.CancellationToken);
    }

    private sealed class RemovesDirectoryAfterDigest(IWatchDigestExecutor inner) : IWatchDigestExecutor
    {
        public async Task<WatchDigestOutcome> DigestAsync(string projectId, string watchPath, string filePath,
            WatchEventKind kind, string? oldPath, CancellationToken cancellationToken = default)
        {
            var result = await inner.DigestAsync(projectId, watchPath, filePath, kind, oldPath, cancellationToken);
            if (Directory.Exists(filePath))
            {
                Directory.Delete(filePath);
            }

            return result;
        }

        public Task<bool> WasSetAsideAsync(string projectId, string filePath, CancellationToken cancellationToken = default) =>
            inner.WasSetAsideAsync(projectId, filePath, cancellationToken);

        public Task<bool> SetAsideAsync(string projectId, string filePath, DigestAttempt attempt,
            CancellationToken cancellationToken = default) =>
            inner.SetAsideAsync(projectId, filePath, attempt, cancellationToken);
    }
}
