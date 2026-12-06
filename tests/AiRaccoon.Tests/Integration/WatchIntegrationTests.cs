using AiRaccoon.Core.Chunking;
using AiRaccoon.Core.EventPump;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Ingestion;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using AiRaccoon.Tests.TestHelpers;
using Dapper;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;
using xRetry.v3;
using SqliteMemoryStore = AiRaccoon.Infrastructure.Sqlite.Memory.SqliteMemoryStore;

namespace AiRaccoon.Tests.Integration;

/// <summary>
///     Real-FS mirror: real temp dirs, FileSystemWatcher, SqliteMemoryStore, FakeTimeProvider for
///     the tick. Event delivery is bounded by ≤5s polling (docs/plans/file-watcher-implementation.md
///     R7); the catch-up watermark backstops coalesced events. No embedding provider: FTS-only search.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
[Collection(WatchIntegrationCollection.Name)]
public sealed class WatchIntegrationTests
{
    private const string Project = "acme";

    private static readonly DateTimeOffset FixedNow = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [RetryFact]
    public async Task CreatedFile_BecomesSearchable()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        stack.Write("a.md", "zephyralpha seed");

        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyralpha", TestContext.Current.CancellationToken))
                    .Any(r => r.SourceFile == stack.File("a.md")), TestContext.Current.CancellationToken))
            .ShouldBeTrue("created file did not become searchable within the poll bound");
    }

    [RetryFact]
    public async Task HostedService_StartsThePipelineTickLoop_FileBecomesSearchableWithoutManualTicks()
    {
        using var stack = new Stack();
        await stack.EnableAsync(TestContext.Current.CancellationToken);
        await stack.AllowScopeAsync(TestContext.Current.CancellationToken);
        await stack.AddWatchAsync(TestContext.Current.CancellationToken);

        _ = stack.Hosted.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // Wait on closure, not on a clock: the hosted reconcile starts the scan on its own
            // fake-time poll, so step the clock until it does (the token is the only hang guard).
            for (var step = 0; step < 600 && stack.CatchUp.LastScan is null; step++)
            {
                stack.Time.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(FakeClockPoller.EventDeliveryPause, TestContext.Current.CancellationToken);
            }

            var scan = stack.CatchUp.LastScan.ShouldNotBeNull("the hosted reconcile did not start a catch-up scan");
            await scan;

            stack.Write("a.md", "zephyrloop token");

            // No manual TickOnceAsync anywhere: the pipeline loop's own 1s tick (fired by
            // advancing the fake clock) must drain the channel and digest the created file.
            var searchable = false;
            for (var step = 0; step < 600 && !searchable; step++)
            {
                stack.Time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(FakeClockPoller.EventDeliveryPause, TestContext.Current.CancellationToken);
                searchable = (await stack.SearchAsync("zephyrloop", TestContext.Current.CancellationToken))
                    .Any(r => r.SourceFile == stack.File("a.md"));
            }

            searchable.ShouldBeTrue("the hosted service never started the pipeline tick loop (600 fake seconds stepped)");
        }
        finally
        {
            await stack.Hosted.StopAsync(CancellationToken.None);
        }
    }

    [RetryFact]
    public async Task ChangedFile_ReplacesItsContentInSearch()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        stack.Write("a.md", "zephyralpha v1");
        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyralpha", TestContext.Current.CancellationToken)).Any(),
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("initial content did not become searchable");

        stack.Write("a.md", "zephyrbeta v2");

        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrbeta", TestContext.Current.CancellationToken))
                    .Any(r => r.SourceFile == stack.File("a.md")), TestContext.Current.CancellationToken))
            .ShouldBeTrue("changed content did not become searchable");
        (await stack.SearchAsync("zephyralpha", TestContext.Current.CancellationToken)).Count
            .ShouldBe(0, "mirror semantics: old content must be replaced, not accumulated");
    }

    [RetryFact]
    public async Task ChangedFile_LeavesManualRowsCitingItAsSourceFileAlone()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        stack.Write("a.md", "zephyrciteorigin alone");
        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrciteorigin", TestContext.Current.CancellationToken))
                    .Any(r => r.SourceFile == stack.File("a.md")), TestContext.Current.CancellationToken))
            .ShouldBeTrue("the watched file's mirror row did not become searchable");

        // A manual write citing the watched file: its path column is <sha256>.md, its
        // source_file is the watched file — the digest's replace-by-path delete must not own it.
        await stack.Memory.WriteAsync(
            new MemoryWriteRequest(Project, "zephyrnote manual fact", SourceFile: stack.File("a.md")),
            TestContext.Current.CancellationToken);
        (await stack.SearchAsync("zephyrnote", TestContext.Current.CancellationToken)).Any()
            .ShouldBeTrue("the manual row did not land");

        stack.Write("a.md", "zephyrciterevised now");

        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrciterevised", TestContext.Current.CancellationToken))
                    .Any(r => r.SourceFile == stack.File("a.md")), TestContext.Current.CancellationToken))
            .ShouldBeTrue("the digest did not replace the file's chunks");
        (await stack.SearchAsync("zephyrciteorigin", TestContext.Current.CancellationToken)).Count
            .ShouldBe(0, "mirror semantics: the old chunk must be gone after the replace");
        (await stack.SearchAsync("zephyrnote", TestContext.Current.CancellationToken)).Any()
            .ShouldBeTrue("a manual row citing the watched file as sourceFile must survive the digest");
        (await stack.CountEntriesAsync(stack.File("a.md"), "zephyrnote", TestContext.Current.CancellationToken))
            .ShouldBe(1, "the manual row must still exist under its source_file identity");
    }

    [RetryFact]
    public async Task DeletedFile_RemovesItsChunks()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        stack.Write("a.md", "zephyrgamma content");
        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrgamma", TestContext.Current.CancellationToken)).Any(),
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("file did not become searchable");

        File.Delete(stack.File("a.md"));

        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrgamma", TestContext.Current.CancellationToken)).Count == 0,
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("deleted file's content is still searchable");
        (await stack.CountEntriesAsync(stack.File("a.md"), null, TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [RetryFact]
    public async Task RenamedFile_MovesItsMemory_AndLeavesNothingUnderTheOldPath()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        stack.Write("old.md", "zephyrdelta content");
        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrdelta", TestContext.Current.CancellationToken))
                    .Any(r => r.SourceFile == stack.File("old.md")), TestContext.Current.CancellationToken))
            .ShouldBeTrue("file did not become searchable");

        File.Move(stack.File("old.md"), stack.File("new.md"));

        (await stack.StepUntilAsync(async () =>
        {
            var results = await stack.SearchAsync("zephyrdelta", TestContext.Current.CancellationToken);
            return results.Any(r => r.SourceFile == stack.File("new.md")) &&
                   results.All(r => r.SourceFile != stack.File("old.md"));
        }, TestContext.Current.CancellationToken)).ShouldBeTrue("rename did not move the content to the new path");
        (await stack.CountEntriesAsync(stack.File("old.md"), null, TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [RetryFact]
    public async Task RenameOntoExistingPath_KeepsOnlyTheIncomingContent()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        stack.Write("target.md", "zephyrepilon target");
        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrepilon", TestContext.Current.CancellationToken)).Any(),
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("target content did not become searchable");
        stack.Write("source.md", "zephyrzeta incoming");
        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrzeta", TestContext.Current.CancellationToken)).Any(),
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("source content did not become searchable");

        File.Move(stack.File("source.md"), stack.File("target.md"), true);

        (await stack.StepUntilAsync(async () =>
        {
            var results = await stack.SearchAsync("zephyrzeta", TestContext.Current.CancellationToken);
            return results.Any(r => r.SourceFile == stack.File("target.md"));
        }, TestContext.Current.CancellationToken)).ShouldBeTrue("incoming content did not land under the target");
        (await stack.SearchAsync("zephyrepilon", TestContext.Current.CancellationToken)).Count
            .ShouldBe(0, "D2 overwrite: the target's previous content must be replaced");
        (await stack.CountEntriesAsync(stack.File("target.md"), "zephyrepilon", TestContext.Current.CancellationToken))
            .ShouldBe(0);
        (await stack.CountEntriesAsync(stack.File("target.md"), "zephyrzeta", TestContext.Current.CancellationToken))
            .ShouldBeGreaterThanOrEqualTo(1);
        (await stack.CountEntriesAsync(stack.File("source.md"), null, TestContext.Current.CancellationToken)).ShouldBe(0);
    }

    [RetryFact]
    public async Task Restart_ReWatches_AndCatchUpReDigestsChangedFiles_SkippingUnchangedOnes()
    {
        using var first = new Stack("restart", FixedNow, false);
        first.Write("a.md", "zephyrone v1");
        first.Write("c.md", "zephyrthree stable");
        first.Age("a.md", TimeSpan.FromMinutes(1));
        first.Age("c.md", TimeSpan.FromMinutes(1));

        await first.StartWatchingAsync(TestContext.Current.CancellationToken);

        (await first.StepUntilAsync(async () =>
        {
            var a = await first.SearchAsync("zephyrone", TestContext.Current.CancellationToken);
            var c = await first.SearchAsync("zephyrthree", TestContext.Current.CancellationToken);
            return a.Any() && c.Any();
        }, TestContext.Current.CancellationToken)).ShouldBeTrue("initial scan did not ingest the seed files");

        // "Server down": watchers disposed, no ticks, then downtime passes on the fake clock.
        first.EventSource.StopAll();
        first.Time.Advance(TimeSpan.FromMinutes(5));
        first.Write("a.md", "zephyrtwo v2");
        first.Write("b.md", "zephyrbee new");

        using var second = new Stack("restart", first.Time.GetUtcNow());
        await second.Hosted.ReconcileAsync(TestContext.Current.CancellationToken);
        if (second.CatchUp.LastScan is { } scan)
        {
            await scan;
        }

        (await second.StepUntilAsync(async () =>
        {
            var changed = await second.SearchAsync("zephyrtwo", TestContext.Current.CancellationToken);
            var newFile = await second.SearchAsync("zephyrbee", TestContext.Current.CancellationToken);
            var stable = await second.SearchAsync("zephyrthree", TestContext.Current.CancellationToken);
            return changed.Any(r => r.SourceFile == second.File("a.md")) &&
                   newFile.Any(r => r.SourceFile == second.File("b.md")) &&
                   stable.Any(r => r.SourceFile == second.File("c.md"));
        }, TestContext.Current.CancellationToken)).ShouldBeTrue("restart catch-up did not re-digest changed files");

        (await second.SearchAsync("zephyrone", TestContext.Current.CancellationToken)).Count
            .ShouldBe(0, "the changed file's old content must be gone after catch-up");
        (await second.CountEntriesAsync(second.File("a.md"), "zephyrone", TestContext.Current.CancellationToken))
            .ShouldBe(0);
        (await second.CountEntriesAsync(second.File("a.md"), "zephyrtwo", TestContext.Current.CancellationToken))
            .ShouldBeGreaterThanOrEqualTo(1);
        (await second.CountEntriesAsync(second.File("c.md"), "zephyrthree", TestContext.Current.CancellationToken))
            .ShouldBeGreaterThanOrEqualTo(1, "unchanged files are skipped by catch-up but stay searchable");
    }

    [RetryFact]
    public async Task DeletedDirectory_Cascades_RemovesChunksAndFingerprintsOfNestedFiles()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        Directory.CreateDirectory(stack.File("sub"));
        stack.Write("sub/a.md", "zephyrnest one");
        stack.Write("sub/b.md", "zephyrnest two");
        stack.Write("top.md", "zephyrtop root");
        // The watcher can miss writes into a just-created directory; seed through the catch-up
        // scan — production's recovery for lost events — instead of event delivery.
        stack.CatchUp.EnqueueInitialScan(Project, stack.WatchDir, TestContext.Current.CancellationToken);
        if (stack.CatchUp.LastScan is { } seeded)
        {
            await seeded;
        }

        var seededSearchable = await stack.StepUntilAsync(async () =>
        {
            var nested = await stack.SearchAsync("zephyrnest", TestContext.Current.CancellationToken);
            var top = await stack.SearchAsync("zephyrtop", TestContext.Current.CancellationToken);
            return nested.Count >= 2 && top.Any();
        }, TestContext.Current.CancellationToken);
        seededSearchable.ShouldBeTrue(
            $"seed files did not become searchable — {await stack.DiagnosticsAsync(TestContext.Current.CancellationToken)}");

        // A directory delete event digests with the DIRECTORY path — the store must remove
        // every chunk under it, not just the exact path.
        await stack.Memory.DeleteSourcePathAsync(Project, stack.File("sub"), TestContext.Current.CancellationToken);

        (await stack.CountEntriesUnderAsync(stack.File("sub"), TestContext.Current.CancellationToken))
            .ShouldBe(0, "nested chunks must be removed by the directory cascade");
        (await stack.CountFingerprintsUnderAsync(stack.File("sub"), TestContext.Current.CancellationToken))
            .ShouldBe(0, "nested fingerprints must be removed by the directory cascade");
        (await stack.SearchAsync("zephyrtop", TestContext.Current.CancellationToken))
            .Any().ShouldBeTrue("a sibling file outside the deleted directory must survive");
    }

    [RetryFact]
    public async Task Restart_CatchUp_RemovesChunksOfFilesDeletedWhileTheServerWasDown()
    {
        using var first = new Stack("restart-delete", FixedNow, false);
        first.Write("a.md", "zephyrdoomed v1");
        first.Write("c.md", "zephyrsurvivor stable");
        first.Age("a.md", TimeSpan.FromMinutes(1));
        first.Age("c.md", TimeSpan.FromMinutes(1));

        await first.StartWatchingAsync(TestContext.Current.CancellationToken);

        (await first.StepUntilAsync(async () =>
        {
            var doomed = await first.SearchAsync("zephyrdoomed", TestContext.Current.CancellationToken);
            var survivor = await first.SearchAsync("zephyrsurvivor", TestContext.Current.CancellationToken);
            return doomed.Any() && survivor.Any();
        }, TestContext.Current.CancellationToken)).ShouldBeTrue("seed files did not become searchable");

        // "Server down": the watcher stops, downtime passes, and a file is deleted while down.
        first.EventSource.StopAll();
        first.Time.Advance(TimeSpan.FromMinutes(5));
        File.Delete(first.File("a.md"));

        using var second = new Stack("restart-delete", first.Time.GetUtcNow());
        await second.Hosted.ReconcileAsync(TestContext.Current.CancellationToken);
        if (second.CatchUp.LastScan is { } scan)
        {
            await scan;
        }

        (await second.StepUntilAsync(async () =>
        {
            var doomed = await second.SearchAsync("zephyrdoomed", TestContext.Current.CancellationToken);
            var survivor = await second.SearchAsync("zephyrsurvivor", TestContext.Current.CancellationToken);
            return doomed.Count == 0 && survivor.Any();
        }, TestContext.Current.CancellationToken)).ShouldBeTrue(
            "catch-up did not remove chunks of a file deleted while the server was down");
    }

    [RetryFact]
    public async Task Restart_SingleFileWatch_FileChangedWhileDown_IsReIngestedOnCatchUp()
    {
        using var first = new Stack("restart-single", FixedNow, false);
        await first.EnableAsync(TestContext.Current.CancellationToken);
        await first.AllowScopeAsync(TestContext.Current.CancellationToken);
        first.Write("readme.md", "zephyrsingle v1");
        first.Age("readme.md", TimeSpan.FromMinutes(1));
        await first.Service.AddAsync(Project, first.File("readme.md"), TestContext.Current.CancellationToken);
        await first.Hosted.ReconcileAsync(TestContext.Current.CancellationToken);
        if (first.CatchUp.LastScan is { } initial)
        {
            await initial;
        }

        (await first.StepUntilAsync(async () =>
                (await first.SearchAsync("zephyrsingle", TestContext.Current.CancellationToken))
                .Any(r => r.SourceFile == first.File("readme.md")), TestContext.Current.CancellationToken))
            .ShouldBeTrue("the single-file watch did not ingest its file on the initial scan");

        // "Server down": watcher off, downtime passes, the watched file changes while down.
        first.EventSource.StopAll();
        first.Time.Advance(TimeSpan.FromMinutes(5));
        first.Write("readme.md", "zephyrsingle v2");

        using var second = new Stack("restart-single", first.Time.GetUtcNow());
        await second.Hosted.ReconcileAsync(TestContext.Current.CancellationToken);
        if (second.CatchUp.LastScan is { } scan)
        {
            await scan;
        }

        (await second.StepUntilAsync(async () =>
        {
            var results = await second.SearchAsync("zephyrsingle", TestContext.Current.CancellationToken);
            return results.Any(r => r.SourceFile == second.File("readme.md") &&
                                    r.Snippet.Contains("v2", StringComparison.Ordinal));
        }, TestContext.Current.CancellationToken)).ShouldBeTrue(
            "catch-up did not re-ingest the single-file watch target changed while down");
        (await second.CountEntriesAsync(second.File("readme.md"), "v1", TestContext.Current.CancellationToken))
            .ShouldBe(0, "mirror semantics: the old content must be replaced on re-ingest");
    }

    [RetryFact]
    public async Task UnreadableFile_DigestFails_StatusShowsError_PipelineKeepsRunning()
    {
        if (OperatingSystem.IsWindows())
        {
            // POSIX permission bits do not exist on Windows (OS matrix deferred — recorded deviations).
            return;
        }

        using var stack = new Stack();
        stack.Write("secret.md", "zephyrsecret hidden");
        stack.Age("secret.md", TimeSpan.FromMinutes(1));
        File.SetUnixFileMode(stack.File("secret.md"), UnixFileMode.None);

        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        (await stack.StepUntilAsync(async () =>
        {
            var status = await stack.Service.StatusAsync(Project, TestContext.Current.CancellationToken);
            return status.Count == 1 && status[0].LastError is not null;
        }, TestContext.Current.CancellationToken)).ShouldBeTrue("unreadable digest did not surface an error");
        var failed = (await stack.Service.StatusAsync(Project, TestContext.Current.CancellationToken)).Single();
        failed.State.ShouldBe(WatchState.Retrying);
        failed.LastError.ShouldNotBeNull().ShouldContain("denied");

        // The pipeline keeps running: restore permissions, change the file, digest succeeds.
        File.SetUnixFileMode(stack.File("secret.md"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        stack.Write("secret.md", "zephyrfixed recovered");

        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrfixed", TestContext.Current.CancellationToken)).Any(),
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("pipeline did not recover after the unreadable digest failure");
        var recovered = (await stack.Service.StatusAsync(Project, TestContext.Current.CancellationToken)).Single();
        recovered.State.ShouldBe(WatchState.Healthy);
    }

    [RetryFact]
    public async Task AddOnLargeDirectory_ReturnsImmediately_ScanRunsInBackground_StatusScanning()
    {
        using var stack = new Stack();
        for (var i = 0; i < 300; i++)
        {
            stack.Write($"f{i:D3}.md", $"zephyrword{i} unique");
        }

        for (var i = 0; i < 300; i++)
        {
            stack.Age($"f{i:D3}.md", TimeSpan.FromMinutes(1));
        }

        await stack.EnableAsync(TestContext.Current.CancellationToken);
        await stack.AllowScopeAsync(TestContext.Current.CancellationToken);

        await stack.AddWatchAsync(TestContext.Current.CancellationToken);

        // State == Scanning plus a zero search count are the behavioural proof that add did
        // not run the initial scan inline; a wall-clock bound only restated it, and flaked.
        var status = (await stack.Service.StatusAsync(Project, TestContext.Current.CancellationToken)).Single();
        status.State.ShouldBe(WatchState.Scanning);
        (await stack.SearchAsync("zephyrword0", TestContext.Current.CancellationToken)).Count
            .ShouldBe(0, "nothing is ingested until the background scan runs (feature rule 4)");

        await stack.Hosted.ReconcileAsync(TestContext.Current.CancellationToken);
        if (stack.CatchUp.LastScan is { } scan)
        {
            await scan;
        }

        (await stack.StepUntilAsync(async () =>
        {
            var results = await stack.SearchAsync("zephyrword299", TestContext.Current.CancellationToken);
            var current = await stack.Service.StatusAsync(Project, TestContext.Current.CancellationToken);
            return results.Any() && current.Count == 1 && current[0].State == WatchState.Healthy;
        }, TestContext.Current.CancellationToken)).ShouldBeTrue("large-dir scan did not finish");
        (await stack.CountEntriesUnderAsync(stack.WatchDir, TestContext.Current.CancellationToken))
            .ShouldBeGreaterThanOrEqualTo(300);
    }

    /// <summary>
    ///     Every non-blank line of a watched code file stays covered by a `code_entries` row after an insert, a middle change and an append.
    /// </summary>
    [RetryFact]
    public async Task EditedCodeFile_InsertModifyAppend_CoversEveryNonBlankLineAfterEachEdit()
    {
        using var stack = new Stack(codeChunker: new StubCodeChunker());
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        var v1 = "class Alpha\n{\n}\n\nclass Beta\n{\n}\n\nclass Gamma\n{\n}\n";
        stack.Write("Widget.cs", v1);
        (await stack.StepUntilAsync(
                async () => await stack.CodeEntryHasValueContainingAsync(stack.File("Widget.cs"), "Gamma",
                    TestContext.Current.CancellationToken), TestContext.Current.CancellationToken))
            .ShouldBeTrue("initial code file was never ingested");
        await AssertFullCoverageAsync(stack, "Widget.cs", v1, TestContext.Current.CancellationToken);

        // Insert lines at the top.
        var v2 = $"// zephyrtop header\n// second header line\n\n{v1}";
        stack.Write("Widget.cs", v2);
        (await stack.StepUntilAsync(
                async () => await stack.CodeEntryHasValueContainingAsync(stack.File("Widget.cs"), "zephyrtop",
                    TestContext.Current.CancellationToken), TestContext.Current.CancellationToken))
            .ShouldBeTrue("insert-at-top edit was never re-digested");
        await AssertFullCoverageAsync(stack, "Widget.cs", v2, TestContext.Current.CancellationToken);

        // Change a line in the middle.
        var v3 = v2.Replace("class Beta", "class BetaZephyrMiddle", StringComparison.Ordinal);
        stack.Write("Widget.cs", v3);
        (await stack.StepUntilAsync(
                async () => await stack.CodeEntryHasValueContainingAsync(stack.File("Widget.cs"), "BetaZephyrMiddle",
                    TestContext.Current.CancellationToken), TestContext.Current.CancellationToken))
            .ShouldBeTrue("middle edit was never re-digested");
        await AssertFullCoverageAsync(stack, "Widget.cs", v3, TestContext.Current.CancellationToken);

        // Append a new block at the end.
        var v4 = $"{v3}\nclass DeltaZephyrTail\n{{\n}}\n";
        stack.Write("Widget.cs", v4);
        (await stack.StepUntilAsync(
                async () => await stack.CodeEntryHasValueContainingAsync(stack.File("Widget.cs"), "DeltaZephyrTail",
                    TestContext.Current.CancellationToken), TestContext.Current.CancellationToken))
            .ShouldBeTrue("append-at-end edit was never re-digested");
        await AssertFullCoverageAsync(stack, "Widget.cs", v4, TestContext.Current.CancellationToken);
    }

    /// <summary>
    ///     An atomic rename onto a watched code file must digest like an ordinary edit: full coverage, no row left under the temp name.
    /// </summary>
    [RetryFact]
    public async Task EditedCodeFile_ViaAtomicRename_CoversEveryNonBlankLine()
    {
        using var stack = new Stack(codeChunker: new StubCodeChunker());
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        var v1 = "class Alpha\n{\n}\n\nclass Beta\n{\n}\n";
        stack.Write("Widget.cs", v1);
        (await stack.StepUntilAsync(
                async () => await stack.CodeEntryHasValueContainingAsync(stack.File("Widget.cs"), "Beta",
                    TestContext.Current.CancellationToken), TestContext.Current.CancellationToken))
            .ShouldBeTrue("initial code file was never ingested");
        await AssertFullCoverageAsync(stack, "Widget.cs", v1, TestContext.Current.CancellationToken);

        // write-temp-then-rename: the idiom editors and git use for an atomic replace. The temp
        // name keeps a recognized code extension (unlike a bare `.tmp` suffix) so it is actually
        // ingested under its own path before the rename fires — otherwise the zero-row assertion
        // below would pass even with broken rename cleanup, because nothing was ever indexed there.
        var v2 = "class Alpha\n{\n}\n\nclass BetaZephyrRenamed\n{\n}\n\nclass GammaZephyrNew\n{\n}\n";
        var tempPath = stack.File("Widget.tmp.cs");
        await File.WriteAllTextAsync(tempPath, v2, TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(tempPath, stack.Time.GetUtcNow().UtcDateTime);
        (await stack.StepUntilAsync(
                async () => await stack.CodeEntryHasValueContainingAsync(tempPath, "GammaZephyrNew",
                    TestContext.Current.CancellationToken), TestContext.Current.CancellationToken))
            .ShouldBeTrue("temp file was never ingested under its own path before the rename");

        File.Move(tempPath, stack.File("Widget.cs"), true);

        (await stack.StepUntilAsync(
                async () => await stack.CodeEntryHasValueContainingAsync(stack.File("Widget.cs"), "GammaZephyrNew",
                    TestContext.Current.CancellationToken), TestContext.Current.CancellationToken))
            .ShouldBeTrue("atomic-rename edit was never re-digested");
        await AssertFullCoverageAsync(stack, "Widget.cs", v2, TestContext.Current.CancellationToken);
        (await stack.CountCodeEntriesUnderAsync(tempPath, TestContext.Current.CancellationToken))
            .ShouldBe(0, "the temp file used for the atomic rename must leave no code rows under its own path");
    }

    /// <summary>1-based non-blank line numbers, split on '\n' only — the same convention <c>CodeChunker</c> uses.</summary>
    private static IReadOnlyList<int> NonBlankLineNumbers(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var result = new List<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                result.Add(i + 1);
            }
        }

        return result;
    }

    private static async Task AssertFullCoverageAsync(Stack stack, string fileName, string content,
        CancellationToken cancellationToken)
    {
        var rows = await stack.CodeRowsAsync(stack.File(fileName), cancellationToken);
        var covered = new HashSet<int>();
        foreach (var row in rows)
        {
            for (var line = row.LineStart; line <= row.LineEnd; line++)
            {
                covered.Add(line);
            }
        }

        var gaps = NonBlankLineNumbers(content).Where(n => !covered.Contains(n)).ToArray();
        gaps.ShouldBeEmpty($"non-blank lines not covered by any code_entries row: [{string.Join(", ", gaps)}]");
    }

    /// <summary>Removing a watch cascades its fingerprints away, so the re-add must fully re-ingest every file exactly once.</summary>
    [RetryFact]
    public async Task RemoveThenReAdd_ReIngestsEveryFile_WithoutDuplicateEntries()
    {
        using var stack = new Stack();
        stack.Write("a.md", "zephyrkappa alpha body");
        stack.Write("b.md", "zephyrkappa beta body");

        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrkappa", TestContext.Current.CancellationToken)).Any(),
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("initial scan never made the files searchable");
        var entriesAfterFirstScan =
            await stack.CountEntriesUnderAsync(stack.WatchDir, TestContext.Current.CancellationToken);
        entriesAfterFirstScan.ShouldBeGreaterThan(0);
        var scansStartedBeforeRemoval = stack.ScanGuard.StartedScans;
        var firstScan = stack.CatchUp.LastScan;

        await stack.Service.RemoveAsync(Project, stack.WatchDir, TestContext.Current.CancellationToken);
        (await stack.CountFingerprintsUnderAsync(stack.WatchDir, TestContext.Current.CancellationToken))
            .ShouldBe(0, "removal must cascade the fingerprints away");

        // Mutate a file on disk while the watch is removed: only a genuine second scan can pick
        // this up, so a skipped catch-up would leave the new word permanently unsearchable.
        stack.Write("a.md", "zephyrkappa alpha body edited-while-removed");

        await stack.AddWatchAsync(TestContext.Current.CancellationToken);
        await stack.Hosted.ReconcileAsync(TestContext.Current.CancellationToken);

        stack.ScanGuard.StartedScans.ShouldBe(scansStartedBeforeRemoval + 1,
            "the re-add must start exactly one new scan, not join/skip the first");
        stack.CatchUp.LastScan.ShouldNotBeSameAs(firstScan, "the re-add's scan must be a new task instance");
        if (stack.CatchUp.LastScan is { } second)
        {
            await second;
        }

        (await stack.StepUntilAsync(
                async () => await stack.CountEntriesUnderAsync(stack.WatchDir, TestContext.Current.CancellationToken) >=
                            entriesAfterFirstScan, TestContext.Current.CancellationToken))
            .ShouldBeTrue("re-add did not re-ingest the files");
        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("edited-while-removed", TestContext.Current.CancellationToken))
                    .Any(), TestContext.Current.CancellationToken))
            .ShouldBeTrue("the re-add's scan never ingested the change made while the watch was removed");
        (await stack.CountEntriesUnderAsync(stack.WatchDir, TestContext.Current.CancellationToken))
            .ShouldBe(entriesAfterFirstScan, "remove-then-re-add must replace the entries, not accumulate them");
        (await stack.CountEntriesAsync(stack.File("a.md"), "zephyrkappa", TestContext.Current.CancellationToken))
            .ShouldBe(await stack.CountEntriesAsync(stack.File("b.md"), "zephyrkappa",
                TestContext.Current.CancellationToken));
    }

    [RetryFact]
    public async Task FileIngest_CreatesSourceId_ForIngestedChunks()
    {
        using var stack = new Stack();
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        stack.Write("a.md", "zephyrsourceid ingest proof");

        (await stack.StepUntilAsync(
                async () => (await stack.SearchAsync("zephyrsourceid", TestContext.Current.CancellationToken))
                    .Any(r => r.SourceFile == stack.File("a.md")), TestContext.Current.CancellationToken))
            .ShouldBeTrue("ingested file did not become searchable");

        // WP6 acceptance: every entry produced by the ingest pipeline carries a valid source_id FK.
        (await stack.CountEntriesWithNullSourceIdAsync(TestContext.Current.CancellationToken))
            .ShouldBe(0, "all ingested entries must have source_id populated");
        (await stack.CountEntriesWithValidSourceIdAsync(stack.File("a.md"), TestContext.Current.CancellationToken))
            .ShouldBeGreaterThanOrEqualTo(1,
                "the ingested file's entries must carry a source_id pointing to a memory_source row");
    }

    /// <summary>
    ///     #494: filesystem events under a hidden or deny-set directory reach the digest even though
    ///     the catch-up enumeration skips them — that is how agent worktrees under `.claude/worktrees/`
    ///     flooded the owner's bank. Both corpora must stay empty for those paths; the events are
    ///     enqueued directly so the assertion tests the digest gate, not FileSystemWatcher delivery.
    /// </summary>
    [RetryFact]
    public async Task EventsUnderHiddenOrDeniedDirectories_LeaveBothCorporaEmpty()
    {
        using var stack = new Stack(codeChunker: new StubCodeChunker());
        await stack.StartWatchingAsync(TestContext.Current.CancellationToken);

        // Anchor first: an ordinary code file under the same watch reaches the code corpus.
        var control = stack.WriteNested("src/keep.js", "const zephyrkeep = 1;");
        stack.Pipeline.Enqueue(new WatchEvent(Project, control, WatchEventKind.Created));
        (await stack.StepUntilAsync(
                async () => await stack.CountCodeEntriesUnderAsync(control, TestContext.Current.CancellationToken) > 0,
                TestContext.Current.CancellationToken))
            .ShouldBeTrue("the non-excluded control file never reached the code corpus");

        var hidden = stack.WriteNested(".claude/worktrees/z/doc.md", "zephyrleak worktree copy");
        var denied = stack.WriteNested("node_modules/pkg/index.js", "const zephyrleak = 1;");
        stack.Pipeline.Enqueue(new WatchEvent(Project, hidden, WatchEventKind.Created));
        stack.Pipeline.Enqueue(new WatchEvent(Project, denied, WatchEventKind.Created));
        await stack.StepUntilAsync(
            async () => await stack.CountFingerprintsUnderAsync(Path.GetDirectoryName(hidden)!,
                TestContext.Current.CancellationToken) > 0, TestContext.Current.CancellationToken,
            maxFakeSeconds: 10);

        (await stack.CountEntriesUnderAsync(Path.GetDirectoryName(hidden)!, TestContext.Current.CancellationToken))
            .ShouldBe(0, "a file under .claude/worktrees/ must never reach the memory corpus");
        (await stack.CountCodeEntriesUnderAsync(Path.GetDirectoryName(denied)!, TestContext.Current.CancellationToken))
            .ShouldBe(0, "a file under node_modules/ must never reach the code corpus");
        (await stack.CountFingerprintsUnderAsync(Path.GetDirectoryName(hidden)!,
            TestContext.Current.CancellationToken)).ShouldBe(0, "an excluded path must never be fingerprinted");
        (await stack.CountFingerprintsUnderAsync(Path.GetDirectoryName(denied)!,
            TestContext.Current.CancellationToken)).ShouldBe(0, "an excluded path must never be fingerprinted");
    }

    /// <summary>Real-FS harness: bank under a temp DataRoot, watched repo dir beside it.</summary>
    [RetryFact]
    public async Task SharedWatch_PublishesInitialAndChangedFiles_AndRetainsContentAfterRemoval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stack = new Stack(projectId: "shared");
        stack.Write("guide.md", "zephyrwatchinitial document");
        await stack.StartWatchingAsync(ct);
        (await stack.StepUntilAsync(async () =>
            (await stack.Memory.SearchAsync(new SearchQuery("alpha", "zephyrwatchinitial", MinRelativeScore: 0), ct)).Results.Any(), ct))
            .ShouldBeTrue();

        stack.Write("guide.md", "zephyrwatchchanged document");
        (await stack.StepUntilAsync(async () =>
            (await stack.Memory.SearchAsync(new SearchQuery("beta", "zephyrwatchchanged", MinRelativeScore: 0), ct)).Results.Any(), ct))
            .ShouldBeTrue();
        (await stack.Memory.SearchAsync(new SearchQuery("beta", "zephyrwatchinitial", MinRelativeScore: 0), ct)).Results.ShouldBeEmpty();

        System.IO.File.Move(stack.File("guide.md"), stack.File("renamed.md"));
        (await stack.StepUntilAsync(async () =>
            (await stack.Memory.SearchAsync(new SearchQuery("beta", "zephyrwatchchanged", MinRelativeScore: 0), ct))
                .Results.Any(r => r.SourceFile == stack.File("renamed.md")), ct)).ShouldBeTrue();
        await stack.Service.RemoveAsync("shared", stack.WatchDir, ct);
        (await stack.Service.StatusAsync("shared", ct)).ShouldBeEmpty();
        (await stack.Memory.SearchAsync(new SearchQuery("beta", "zephyrwatchchanged", MinRelativeScore: 0), ct)).Results.ShouldHaveSingleItem();
    }

    [RetryFact]
    public async Task SharedWatch_RestartCatchesChangesMadeWhileStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Guid.NewGuid().ToString("N");
        using (var first = new Stack(name, deleteDataRoot: false, projectId: "shared"))
        {
            first.Write("guide.md", "zephyrrestartold document");
            await first.StartWatchingAsync(ct);
            (await first.StepUntilAsync(async () =>
                (await first.SearchAsync("zephyrrestartold", ct)).Any(), ct)).ShouldBeTrue();
            first.EventSource.StopAll();
            first.Time.Advance(TimeSpan.FromMinutes(5));
            first.Write("guide.md", "zephyrrestartnew document");
        }

        using var second = new Stack(name, now: FixedNow.AddHours(1), projectId: "shared");
        await second.StartWatchingAsync(ct);
        (await second.StepUntilAsync(async () =>
            (await second.Memory.SearchAsync(new SearchQuery("beta", "zephyrrestartnew", MinRelativeScore: 0), ct)).Results.Any(), ct)).ShouldBeTrue();
        (await second.Memory.SearchAsync(new SearchQuery("beta", "zephyrrestartold", MinRelativeScore: 0), ct)).Results.ShouldBeEmpty();
    }

    /// <summary>ADR-0160: the real bank, catch-up and recovery scan stop retrying a file that keeps failing.</summary>
    [RetryFact]
    public async Task FileThatKeepsFailing_IsSetAside_KeepsItsChunks_AndIsNotQueuedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var chunker = new PoisonCodeChunker();
        using var stack = new Stack(codeChunker: chunker);
        await stack.StartWatchingAsync(ct);
        stack.Write("bad.cs", "class Zephyr;");
        (await stack.StepUntilAsync(async () => await stack.StampAsync("bad.cs", ct) is not null, ct)).ShouldBeTrue();

        stack.Time.Advance(TimeSpan.FromSeconds(5));
        stack.Write("bad.cs", "class Zephyr; // poison");
        for (var i = 0; i < 8 && await stack.StampAsync("bad.cs", ct) != "skip:failed"; i++)
        {
            stack.Time.Advance(TimeSpan.FromSeconds(30));
            stack.Write($"good{i}.md", $"zephyrgood{i} document");
            await stack.StepUntilAsync(async () => await stack.StampAsync($"good{i}.md", ct) is not null, ct);
        }

        (await stack.StampAsync("bad.cs", ct)).ShouldBe("skip:failed");
        (await stack.CountCodeChunksAsync("bad.cs", ct)).ShouldBeGreaterThan(0);
        // The first changed-files scan of a process retries every skip-marked file once.
        await ScanAndDigestAsync(stack, ct);
        var attempts = chunker.PoisonedCalls;

        stack.Time.Advance(TimeSpan.FromMinutes(6));
        await ScanAndDigestAsync(stack, ct);

        chunker.PoisonedCalls.ShouldBe(attempts);
        stack.Pipeline.GetStatuses("acme").Single().Skipped
            .ShouldBe([new SkippedFile(IngestPath.Normalize(stack.File("bad.cs")), SkipReason.Failed)]);
    }

    private static async Task ScanAndDigestAsync(Stack stack, CancellationToken cancellationToken)
    {
        stack.CatchUp.EnqueueChangedFiles("acme", IngestPath.Normalize(stack.WatchDir));
        await stack.CatchUp.LastScan!;
        stack.Time.Advance(TimeSpan.FromSeconds(30));
        await stack.Pipeline.TickOnceAsync(cancellationToken);
    }

    private sealed class PoisonCodeChunker : ICodeChunker
    {
        private int _poisonedCalls;

        public int PoisonedCalls => Volatile.Read(ref _poisonedCalls);

        public IReadOnlyList<CodeChunk> Chunk(string text)
        {
            if (!text.Contains("poison", StringComparison.Ordinal))
            {
                return [new CodeChunk(text, 1, 1)];
            }

            Interlocked.Increment(ref _poisonedCalls);
            throw new ArgumentException("poison");
        }
    }

    private sealed class Stack : IDisposable
    {
        private readonly bool _deleteDataRoot;
        private readonly string _project;
        private readonly SqliteConnectionFactory _factory;
        private readonly FakeClockPoller _poller;
        private readonly FakeLogCollector _logs = new();

        public Stack(string? name = null, DateTimeOffset? now = null, bool deleteDataRoot = true,
            ICodeChunker? codeChunker = null, string projectId = "acme")
        {
            _deleteDataRoot = deleteDataRoot;
            _project = projectId;
            Time = new FakeTimeProvider(now ?? FixedNow);
            _poller = new FakeClockPoller(Time);
            DataRoot = Path.Combine(Path.GetTempPath(), "ai-raccoon-watch-integration",
                name ?? Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DataRoot);
            WatchDir = Path.Combine(DataRoot, "repo");
            Directory.CreateDirectory(WatchDir);
            _factory = new SqliteConnectionFactory(
                new InfrastructureOptions { DataRoot = DataRoot, Rid = "osx-arm64", Scope = InstallScope.User },
                NullKeyProvider.Resolver(new InfrastructureOptions { DataRoot = DataRoot, Rid = "osx-arm64", Scope = InstallScope.User }));
            Memory = TestData.CreateMemoryStore(_factory, new FakeLogger<SqliteMemoryStore>(_logs), new SqliteMemorySourceStore(_factory), TestData.RealMarkdownChunker(), Time,
                TestData.CreateEmbeddingService(), codeChunker: codeChunker, modelMigrationLease: null, jsonChunker: null, noisePolicies: null, settings: null, ignoreRulesProvider: null, measurements: null);
            WatchStore = new WatchStore(_factory, TestData.SharedScope);
            ScanGuard = new WatchScanGuard();
            EmbedDrainPump = TestData.NewEmbedDrainPump();
            WatchCatchUp? catchUp = null;
            Pipeline = new WatchPipeline(new WatchScheduler(),
                new WatchDigestExecutor(Memory, WatchStore, Time,
                    TestIgnoreRules.Create(), new Lazy<IWatchScanInitiator>(() => catchUp!), EmbedDrainPump,
                    new SqliteProjectIdsMigrationGate(_factory), TestData.RealFileTypeMatcher(), new CodeFileTypeMatcher(), TestData.SharedScope),
                new WatchRetryPolicy(),
                ScanGuard, Memory, Time, new FakeLogger<WatchPipeline>(_logs));
            EventSource = new WatchEventSource(evt =>
                {
                    lock (FsEvents)
                    {
                        FsEvents.Add(evt);
                    }

                    Pipeline.Enqueue(evt);
                }, Errors.Add,
                new FakeLogger<WatchEventSource>(_logs));
            CatchUp = catchUp = new WatchCatchUp(Pipeline, WatchStore, ScanGuard,
                new SqliteWatchScanLease(_factory, Time), Time, new FakeLogger<WatchCatchUp>(_logs),
                TestIgnoreRules.Create(), new IndexableFileWalk());
            var reconcileSignal = new WatchReconcileSignal();
            Hosted = new WatchHostedService(Memory, WatchStore, Pipeline, EventSource, CatchUp, Time,
                TestTelemetry.None, new FakeLogger<WatchHostedService>(_logs), reconcileSignal);
            Service = new WatchService(WatchStore, Memory, Pipeline, Time, new WatchOverlapResolver(),
                new NeverMigratedGate(), reconcileSignal);
        }

        public FakeTimeProvider Time { get; }

        public string DataRoot { get; }

        public string WatchDir { get; }

        public SqliteMemoryStore Memory { get; }

        public WatchStore WatchStore { get; }

        public IEventPump<EmbedDrainRequest> EmbedDrainPump { get; }

        public WatchScanGuard ScanGuard { get; }

        public WatchPipeline Pipeline { get; }

        public WatchEventSource EventSource { get; }

        public WatchCatchUp CatchUp { get; }

        public WatchHostedService Hosted { get; }

        public WatchService Service { get; }

        public List<WatchEventError> Errors { get; } = [];

        /// <summary>Every event the real watcher delivered, in order — the scan's own enqueues are not in here.</summary>
        public List<WatchEvent> FsEvents { get; } = [];

        public void Dispose()
        {
            EventSource.StopAll();
            if (_deleteDataRoot)
            {
                TestData.DeleteTempRoot(DataRoot);
            }
        }

        public string File(string name) => Path.Combine(WatchDir, name);

        public Task EnableAsync(CancellationToken cancellationToken) => Memory.SetSettingAsync(WatchConfigKeys.EnabledProject(_project), "true", cancellationToken);

        public Task AllowScopeAsync(CancellationToken cancellationToken) =>
            Memory.SetSettingAsync(IngestScopeKeys.ScopeProject(_project),
                IngestScopeKeys.Serialize([WatchDir]), cancellationToken);

        public Task AddWatchAsync(CancellationToken cancellationToken) => Service.AddAsync(_project, WatchDir, cancellationToken);

        /// <summary>The setup every watch test shares and must change together: enable the tier, allow the scope,
        /// add the watch dir, reconcile, then let the initial catch-up scan finish.</summary>
        public async Task StartWatchingAsync(CancellationToken cancellationToken)
        {
            await EnableAsync(cancellationToken);
            await AllowScopeAsync(cancellationToken);
            await AddWatchAsync(cancellationToken);
            await Hosted.ReconcileAsync(cancellationToken);
            if (CatchUp.LastScan is { } initial)
            {
                await initial;
            }
        }

        /// <summary>Writes the file and stamps its mtime at the CURRENT fake time.</summary>
        public void Write(string name, string content)
        {
            var path = File(name);
            System.IO.File.WriteAllText(path, content);
            System.IO.File.SetLastWriteTimeUtc(path, Time.GetUtcNow().UtcDateTime);
        }

        /// <summary>Writes a file at a relative path under the watch root, creating its directories.</summary>
        public string WriteNested(string relative, string content)
        {
            var path = Path.Combine(WatchDir, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, content);
            System.IO.File.SetLastWriteTimeUtc(path, Time.GetUtcNow().UtcDateTime);
            return path;
        }

        /// <summary>Rewinds a file's mtime so catch-up treats it as unchanged since the watermark.</summary>
        public void Age(string name, TimeSpan age)
        {
            var path = File(name);
            System.IO.File.SetLastWriteTimeUtc(path, Time.GetUtcNow().Subtract(age).UtcDateTime);
        }

        public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(string query, CancellationToken cancellationToken) =>
            (await Memory.SearchAsync(new SearchQuery(_project, query), cancellationToken)).Results;

        public async Task<int> CountEntriesAsync(string path, string? valueContains,
            CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            var sql = valueContains is null
                ? "SELECT count(*) FROM entries WHERE project_id = @p AND source_file = @path"
                : "SELECT count(*) FROM entries WHERE project_id = @p AND source_file = @path AND value LIKE @value";
            object parameters = valueContains is null
                ? new { p = _project, path }
                : new { p = _project, path, value = $"%{valueContains}%" };
            return await connection.ExecuteScalarAsync<int>(
                new CommandDefinition(sql, parameters, cancellationToken: cancellationToken));
        }

        /// <summary>What the bank and pipeline hold right now — for a failure message, so a give-up names its cause.</summary>
        public async Task<string> DiagnosticsAsync(CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            var states = await connection.QueryAsync<(string SourceFile, string State, int Count)>(new CommandDefinition(
                "SELECT source_file AS SourceFile, embed_state AS State, count(*) AS Count FROM entries WHERE project_id = @p GROUP BY source_file, embed_state",
                new { p = _project }, cancellationToken: cancellationToken));
            var fingerprints = await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT path FROM watch_files WHERE project_id = @p", new { p = _project }, cancellationToken: cancellationToken));
            var statuses = Pipeline.GetStatuses(_project).Select(st => $"{st.Path}:{st.State}");
            return
                $"entries=[{string.Join(", ", states.Select(x => $"{Path.GetFileName(x.SourceFile)}:{x.State}x{x.Count}"))}] fingerprints=[{string.Join(", ", fingerprints.Select(Path.GetFileName))}] watches=[{string.Join(", ", statuses)}] errors=[{string.Join(" | ", Errors.Select(e => e.ToString()))}] fsEvents=[{string.Join(", ", FsEvents.ToArray().Select(e => $"{e.Kind}:{Path.GetFileName(e.Path)}{(e.OldPath is null ? "" : $"<-{Path.GetFileName(e.OldPath)}")}"))}] scans started={ScanGuard.StartedScans} skipped={ScanGuard.SkippedScans} lastScanDone={CatchUp.LastScan?.IsCompleted} fakeNow={Time.GetUtcNow():O} log=[{string.Join(" | ", _logs.GetSnapshot().Select(r => $"[{r.Id.Id}] {r.Message}{(r.Exception is null ? "" : $" :: {r.Exception.GetType().Name}: {r.Exception.Message}")}"))}]";
        }

        public async Task<string?> StampAsync(string name, CancellationToken cancellationToken) =>
            await WatchStore.GetFileHashAsync(_project, IngestPath.Normalize(File(name)), cancellationToken);

        public async Task<int> CountCodeChunksAsync(string name, CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM code_entries WHERE path = @file",
                new { file = IngestPath.Normalize(File(name)) }, cancellationToken: cancellationToken));
        }

        public async Task<int> CountEntriesUnderAsync(string dirPrefix, CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM entries WHERE project_id = @p AND source_file LIKE @prefix",
                new { p = _project, prefix = $"{dirPrefix}%" }, cancellationToken: cancellationToken));
        }

        public async Task<int> CountCodeEntriesUnderAsync(string dirPrefix, CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM code_entries WHERE project_id = @p AND path LIKE @prefix",
                new { p = _project, prefix = $"{dirPrefix}%" }, cancellationToken: cancellationToken));
        }

        /// <summary>Every `code_entries` row's line range for one exact path, ordered by chunk_index.</summary>
        public async Task<IReadOnlyList<(int ChunkIndex, int TotalChunks, int LineStart, int LineEnd)>> CodeRowsAsync(
            string path, CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            var rows = await connection.QueryAsync<(int ChunkIndex, int TotalChunks, int LineStart, int LineEnd)>(
                new CommandDefinition(
                    "SELECT chunk_index AS ChunkIndex, total_chunks AS TotalChunks, line_start AS LineStart, "
                    + "line_end AS LineEnd FROM code_entries WHERE project_id = @p AND path = @path ORDER BY chunk_index",
                    new { p = _project, path }, cancellationToken: cancellationToken));
            return rows.ToList();
        }

        public async Task<bool> CodeEntryHasValueContainingAsync(string path, string marker,
            CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            var count = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM code_entries WHERE project_id = @p AND path = @path AND value LIKE @marker",
                new { p = _project, path, marker = $"%{marker}%" }, cancellationToken: cancellationToken));
            return count > 0;
        }

        public async Task<int> CountFingerprintsUnderAsync(string dirPrefix, CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM watch_files WHERE project_id = @p AND path LIKE @prefix",
                new { p = _project, prefix = $"{dirPrefix}%" }, cancellationToken: cancellationToken));
        }

        public async Task<int> CountEntriesWithNullSourceIdAsync(CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM entries WHERE project_id = @p AND source_id IS NULL",
                new { p = _project }, cancellationToken: cancellationToken));
        }

        public async Task<int> CountEntriesWithValidSourceIdAsync(string sourceFile, CancellationToken cancellationToken)
        {
            await using var connection = await _factory.OpenBankAsync(cancellationToken);
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT count(*) FROM entries WHERE project_id = @p AND source_file = @sf AND source_id IS NOT NULL",
                new { p = _project, sf = sourceFile }, cancellationToken: cancellationToken));
        }

        /// <summary>
        ///     maxFakeSeconds bounds the step count; no wall clock decides the outcome (PR #464) —
        ///     a blocked step ends only with the test's cancellation token. Delegates to
        ///     <see cref="FakeClockPoller" />.
        /// </summary>
        public Task<bool> StepUntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken,
            int maxFakeSeconds = 60) =>
            _poller.StepUntilAsync(condition, Pipeline.TickOnceAsync, cancellationToken, maxFakeSeconds,
                message => TestContext.Current.TestOutputHelper?.WriteLine(message));
    }
}
