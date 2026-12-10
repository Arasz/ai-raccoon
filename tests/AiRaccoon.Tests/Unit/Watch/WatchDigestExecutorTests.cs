using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Projects;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Ingestion;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using Shouldly;
using AiRaccoon.Tests.Unit.Projects;
using Xunit;

namespace AiRaccoon.Tests.Unit.Watch;

/// <summary>Replace-by-path digest: hash-skip (R5), delete-by-source-path, rename semantics (D2).</summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
[Collection(ProjectIdAliasDefaultCollection.Name)]
public sealed class WatchDigestExecutorTests
{
    private const string Project = "acme";

    private static WatchDigestExecutor Executor(WatchTestStack stack) => stack.Executor;

    /// <summary>E6: the digest never embeds itself — it leaves the row pending and signals the
    /// embed topic's single consumer (EmbedDrainService) exactly once.</summary>
    [Fact]
    public async Task Digest_LeavesRowsPending_AndSignalsTheDrain()
    {
        using var dir = TempDir.New("digest-new");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldHaveSingleItem();
        stack.Memory.Ingested[0].Path.ShouldBe(file);
        stack.Memory.Ingested[0].Content.ShouldBe("hello");
        stack.EmbedDrainPump.EnqueuedCount.ShouldBe(1);
        var queued = stack.EmbedDrainPump.DrainUpTo(1).ShouldHaveSingleItem();
        queued.Corpus.ShouldBe(EmbedCorpus.Memory);
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBe(
            WatchDigestExecutor.ComputeHash(file, "hello"));
        stack.Store.Watches[new WatchKey(Project, dir.Path)].LastChangeTs.ShouldBe(
            WatchTestStack.FixedNow.ToUnixTimeSeconds());
    }

    /// <summary>The digest records the file's size beside its fingerprint, for the catch-up scan's size check.</summary>
    [Fact]
    public async Task Digest_RecordsTheFileSize()
    {
        using var dir = TempDir.New("digest-size");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        (await stack.Store.ListFileStampsAsync(Project, TestContext.Current.CancellationToken))[file].Size
            .ShouldBe(5);
    }

    /// <summary>A hash-skip touch fills the size too, so a fingerprint written before sizes existed gains one.</summary>
    [Fact]
    public async Task Digest_HashSkip_RecordsTheFileSize()
    {
        using var dir = TempDir.New("digest-size-touch");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, file, WatchDigestExecutor.ComputeHash(file, "hello"), 1,
            TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldBeEmpty();
        (await stack.Store.ListFileStampsAsync(Project, TestContext.Current.CancellationToken))[file].Size
            .ShouldBe(5);
    }

    /// <summary>
    ///     The file is deleted after the digest saw it exist but before it is read: that is a delete,
    ///     not a digest failure that counts against the watch.
    /// </summary>
    [Fact]
    public async Task Digest_FileDeletedBeforeItIsRead_TakesTheDeletePath()
    {
        using var dir = TempDir.New("digest-vanish-before-read");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, IngestPath.Normalize(file), "old", 1,
            TestContext.Current.CancellationToken);
        stack.IgnoreRules.OnLoad = () => File.Delete(file);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, IngestPath.Normalize(file)));
        (await stack.Store.GetFileHashAsync(Project, IngestPath.Normalize(file), TestContext.Current.CancellationToken))
            .ShouldBeNull();
    }

    /// <summary>The file is deleted while the replace re-ingests it: also a delete, not a digest failure.</summary>
    [Fact]
    public async Task Digest_FileDeletedDuringTheReplace_TakesTheDeletePath()
    {
        using var dir = TempDir.New("digest-vanish-in-replace");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, IngestPath.Normalize(file), "old", 1,
            TestContext.Current.CancellationToken);
        stack.Store.OnGetFileHash = _ => File.Delete(file);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldBeEmpty();
        stack.Memory.DeletedPaths.ShouldContain((Project, IngestPath.Normalize(file)));
        (await stack.Store.GetFileHashAsync(Project, IngestPath.Normalize(file), TestContext.Current.CancellationToken))
            .ShouldBeNull();
    }

    /// <summary>A watched file that routed to the code corpus must wake the code drain, not
    /// memory — the fake reports which corpus the replace actually wrote to, exactly like the
    /// real store's ReplaceIfFileChangedAsync now does.</summary>
    [Fact]
    public async Task Digest_FileRoutedToCodeCorpus_SignalsCodeNotMemory()
    {
        using var dir = TempDir.New("digest-code-corpus");
        var file = dir.File("Program.cs");
        await File.WriteAllTextAsync(file, "class Program\n{\n}\n", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        stack.Memory.IngestedCorpus = CorpusKind.Code;

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        var queued = stack.EmbedDrainPump.DrainUpTo(10).ShouldHaveSingleItem();
        queued.Corpus.ShouldBe(EmbedCorpus.Code);
    }

    /// <summary>ADR-0099: the digest boundary passes ids through even when migrated — the
    /// fingerprint lands under the id the scan ran as. Folding needs a one-shot --map repair.</summary>
    [Fact]
    public async Task Digest_PassesLoserThroughWhenMigrated()
    {
        // Ledger — remove-the-fold : --filter Digest_PassesLoserThroughWhenMigrated : migrated
        // stack, loser-id digest; fingerprint stays loser-keyed.
        using var dir = TempDir.New("digest-fold");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "fold me", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack(new MigratedGate());
        await stack.Store.AddWatchAsync("job-search-ai-assistant", dir.Path, 0, 0,
            TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync("job-search-ai-assistant", dir.Path, file,
            WatchEventKind.Created, null, TestContext.Current.CancellationToken);

        (await stack.Store.GetFileHashAsync("job-search-ai-assistant", file,
            TestContext.Current.CancellationToken))
            .ShouldBe(WatchDigestExecutor.ComputeHash(file, "fold me"));
    }

    /// <summary>Pre-migration the boundary passes ids through verbatim (marker-gated fold).</summary>
    [Fact]
    public async Task Digest_PassesIdThroughWhenUnmigrated()
    {
        // Ledger — force-fold-always : --filter Digest_PassesIdThroughWhenUnmigrated : unmigrated
        // stack, loser-id digest; fingerprint must stay loser-keyed.
        using var dir = TempDir.New("digest-passthrough");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "pass me", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync("job-search-ai-assistant", dir.Path, 0, 0,
            TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync("job-search-ai-assistant", dir.Path, file,
            WatchEventKind.Created, null, TestContext.Current.CancellationToken);

        (await stack.Store.GetFileHashAsync("job-search-ai-assistant", file,
            TestContext.Current.CancellationToken))
            .ShouldBe(WatchDigestExecutor.ComputeHash(file, "pass me"));
    }

    private sealed class MigratedGate : IProjectIdsMigrationGate
    {
        public Task<bool> IsMigratedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    [Fact]
    public async Task Digest_UnchangedContent_HashSkips_NoIngestNoFingerprintChange()
    {
        using var dir = TempDir.New("digest-skip");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "same", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        // Metadata-only touch: same content, new event.
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldHaveSingleItem();
        // The signal fired on the first (ingesting) digest; the hash-skip must not signal again.
        stack.EmbedDrainPump.EnqueuedCount.ShouldBe(1);
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBe(
            WatchDigestExecutor.ComputeHash(file, "same"));
    }

    /// <summary>A Memory signal already queued (not yet taken) coalesces the digest's own enqueue
    /// away — it must never fail the digest. TryEnqueue cannot throw, so this exercises the real
    /// degenerate case (coalesced, counted) rather than an injected exception.</summary>
    [Fact]
    public async Task Digest_SignalAlreadyQueued_CoalescesAndIsTolerated_DigestStillCompletes()
    {
        using var dir = TempDir.New("digest-pump-coalesced");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        stack.EmbedDrainPump.TryEnqueue(new EmbedDrainRequest(EmbedCorpus.Memory)).ShouldBeTrue();

        await Should.NotThrowAsync(() => Executor(stack).DigestAsync(Project, dir.Path, file,
            WatchEventKind.Created, null, TestContext.Current.CancellationToken));

        stack.Memory.Ingested.ShouldHaveSingleItem();
        stack.EmbedDrainPump.CoalescedCount.ShouldBe(1);
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBe(
            WatchDigestExecutor.ComputeHash(file, "hello"));
    }

    [Fact]
    public async Task Digest_RealContentChange_IsNeverSkipped()
    {
        using var dir = TempDir.New("digest-change");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "v1", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        await File.WriteAllTextAsync(file, "v2", TestContext.Current.CancellationToken);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.Count.ShouldBe(2);
        stack.Memory.Ingested[1].Content.ShouldBe("v2");
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBe(
            WatchDigestExecutor.ComputeHash(file, "v2"));
    }

    [Fact]
    public async Task Digest_FileGone_DeletesChunksAndFingerprint()
    {
        using var dir = TempDir.New("digest-delete");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "bye", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        File.Delete(file);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Deleted, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, file));
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBeNull();
        stack.Memory.Ingested.ShouldHaveSingleItem();
        // The signal fired on the create-digest only; the delete-digest must not signal.
        stack.EmbedDrainPump.EnqueuedCount.ShouldBe(1);
    }

    /// <summary>
    ///     The watcher raises Created/Changed for a DIRECTORY too. A directory is not a file that
    ///     vanished: digesting its event must never take the delete-by-source-path cascade over the
    ///     files inside it (which a sibling digest in the same batch may just have ingested).
    /// </summary>
    [Fact]
    public async Task Digest_CreatedEventForAnExistingDirectory_DoesNotCascadeDeleteItsFiles()
    {
        using var dir = TempDir.New("digest-dir-event");
        var sub = Path.Combine(dir.Path, "sub");
        Directory.CreateDirectory(sub);
        var file = Path.Combine(sub, "a.md");
        await File.WriteAllTextAsync(file, "inside", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, sub, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldNotContain((Project, sub),
            "a directory that exists is not a deleted file — its event must not cascade over its contents");
        stack.Memory.Ingested.ShouldHaveSingleItem();
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Digest_DeleteOfNeverIngestedFile_IsSilentForMemory()
    {
        using var dir = TempDir.New("digest-delete-never");
        var file = dir.File("never.md");
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Deleted, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, file));
        stack.Memory.Ingested.ShouldBeEmpty();
    }

    [Fact]
    public async Task Digest_Rename_RemovesOldPathChunksAndDigestsNewPath()
    {
        using var dir = TempDir.New("digest-rename");
        var oldFile = dir.File("old.md");
        var newFile = dir.File("new.md");
        await File.WriteAllTextAsync(oldFile, "moved", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await Executor(stack).DigestAsync(Project, dir.Path, oldFile, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        File.Move(oldFile, newFile);
        await Executor(stack).DigestAsync(Project, dir.Path, newFile, WatchEventKind.Renamed, oldFile,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, oldFile));
        stack.Memory.Ingested.Count.ShouldBe(2);
        stack.Memory.Ingested[1].Path.ShouldBe(newFile);
        stack.Memory.Ingested[1].Content.ShouldBe("moved");
        (await stack.Store.GetFileHashAsync(Project, oldFile, TestContext.Current.CancellationToken)).ShouldBeNull();
        (await stack.Store.GetFileHashAsync(Project, newFile, TestContext.Current.CancellationToken)).ShouldBe(
            WatchDigestExecutor.ComputeHash(newFile, "moved"));
    }

    [Fact]
    public async Task Digest_RenameOntoExisting_Overwrites_TargetChunksReplaced()
    {
        using var dir = TempDir.New("digest-rename-overwrite");
        var aFile = dir.File("a.md");
        var bFile = dir.File("b.md");
        await File.WriteAllTextAsync(aFile, "from-a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(bFile, "old-b", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await Executor(stack).DigestAsync(Project, dir.Path, bFile, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        File.Move(aFile, bFile, overwrite: true);
        await Executor(stack).DigestAsync(Project, dir.Path, bFile, WatchEventKind.Renamed, aFile,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, aFile));
        stack.Memory.DeletedPaths.ShouldContain((Project, bFile));
        stack.Memory.Ingested.Count.ShouldBe(2);
        stack.Memory.Ingested[^1].Content.ShouldBe("from-a");
        (await stack.Store.GetFileHashAsync(Project, bFile, TestContext.Current.CancellationToken)).ShouldBe(
            WatchDigestExecutor.ComputeHash(bFile, "from-a"));
    }

    [Fact]
    public async Task Digest_RenameOntoIdenticalContent_HashSkipsTarget_ButOldPathStillRemoved()
    {
        using var dir = TempDir.New("digest-rename-same");
        var aFile = dir.File("a.md");
        var bFile = dir.File("b.md");
        await File.WriteAllTextAsync(aFile, "identical", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(bFile, "identical", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await Executor(stack).DigestAsync(Project, dir.Path, bFile, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        File.Move(aFile, bFile, overwrite: true);
        await Executor(stack).DigestAsync(Project, dir.Path, bFile, WatchEventKind.Renamed, aFile,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, aFile));
        stack.Memory.Ingested.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Digest_IgnoredFile_NeverFingerprinted_TouchesNothing()
    {
        using var dir = TempDir.New("digest-ignored");
        var file = dir.File("secret.md");
        await File.WriteAllTextAsync(file, "hush", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        stack.IgnoreRules.Set(dir.Path, "secret.md");
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldBeEmpty();
        stack.Memory.DeletedPaths.ShouldBeEmpty("nothing of an ignored, never-fingerprinted file is stored, so there is nothing to delete");
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBeNull();
        stack.Store.Watches[new WatchKey(Project, dir.Path)].LastChangeTs.ShouldBe(0);
    }

    [Fact]
    public async Task Digest_PreviouslyIndexedFile_ThenIgnoreLineAdded_ThenDigest_DeletesStaleChunksAndFingerprint()
    {
        using var dir = TempDir.New("digest-newly-ignored");
        var file = dir.File("was-tracked.md");
        await File.WriteAllTextAsync(file, "content", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);
        stack.Memory.Ingested.ShouldHaveSingleItem();

        // The ignore line is added AFTER the file was already indexed.
        stack.IgnoreRules.Set(dir.Path, "was-tracked.md");
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, file));
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    // Digest_ExplicitMemoryIngestFile_OfAnIgnoredPath_Unaffected_IgnoreAppliesOnlyToTheWatchPath
    // removed (B2 finding, small item 3): it set no ignore rules and exercised WatchDigestExecutor
    // (the watch pipeline, which already resolves its own correct watch-scoped ignore root) rather
    // than the explicit `ingest_file` pipeline its name and comment described — so it could
    // never fail on the contract it claimed to pin, and that claimed contract (explicit
    // ingest_file bypassing a watch's ignore rules) is exactly what §2.1/B2 forbids: ignore
    // now wins for BOTH pipelines. The correct-contract witness for explicit ingest_file
    // honoring ignore rules lives with FileIngestor, which owns that pipeline:
    // FileIngestorCodeRoutingTests.IngestFileAsync_ExplicitlyIgnoredMemoryFile_UnderWatchRoot_ReturnsZeroChunks.

    [Fact]
    public async Task Digest_IgnoreFileItself_IsNeverMatchedAgainstItsOwnRules()
    {
        using var dir = TempDir.New("digest-ignore-self");
        var ignoreFile = dir.File(IgnoreRulesProvider.FileName);
        await File.WriteAllTextAsync(ignoreFile, "*\n", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        stack.IgnoreRules.Set(dir.Path, "*");
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, ignoreFile, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        // Unindexable extension either way, but the digest must still fingerprint it (never
        // routed through the "ignored, no fingerprint" branch) so future edits are detected.
        (await stack.Store.GetFileHashAsync(Project, ignoreFile, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
    }

    [Fact]
    public async Task Digest_IgnoreFileEdited_TriggersAFullRescan()
    {
        using var dir = TempDir.New("digest-ignore-edit-rescan");
        var ignoreFile = dir.File(IgnoreRulesProvider.FileName);
        await File.WriteAllTextAsync(ignoreFile, "bin/\n", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, ignoreFile, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.ScanInitiator.Calls.ShouldContain((Project, dir.Path));
    }

    /// <summary>
    ///     ADR-0151: the event is positive evidence the rules may have moved, so the cache is dropped
    ///     before the rescan reads them — a stamp comparison alone cannot see every edit (a coarse
    ///     filesystem, or a rewrite that keeps the write time and the length).
    /// </summary>
    [Fact]
    public async Task Digest_IgnoreFileEdited_InvalidatesTheCachedRules()
    {
        using var dir = TempDir.New("digest-ignore-edit-invalidate");
        var ignoreFile = dir.File(IgnoreRulesProvider.FileName);
        await File.WriteAllTextAsync(ignoreFile, "bin/\n", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        // The order is the contract: the scan this event queues reads the rules, so the cache must be
        // dropped before the request, asserted at the moment the request arrives.
        var invalidatedBeforeScan = false;
        stack.ScanInitiator.OnEnqueue = (_, root) => invalidatedBeforeScan = stack.IgnoreRules.Invalidated.Contains(root);

        await Executor(stack).DigestAsync(Project, dir.Path, ignoreFile, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.IgnoreRules.Invalidated.ShouldContain(dir.Path);
        stack.ScanInitiator.Calls.ShouldContain((Project, dir.Path));
        invalidatedBeforeScan.ShouldBeTrue("the cached rules must be dropped before the rescan is queued");
    }

    /// <summary>A rename can move the ignore file away: the rules on disk changed, so the cache drops.</summary>
    [Fact]
    public async Task Digest_IgnoreFileRenamedAway_InvalidatesTheCachedRules()
    {
        using var dir = TempDir.New("digest-ignore-rename-away");
        var ignoreFile = dir.File(IgnoreRulesProvider.FileName);
        var renamed = dir.File("ai-raccoon.ignore.bak");
        await File.WriteAllTextAsync(ignoreFile, "bin/\n", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, renamed, WatchEventKind.Renamed, ignoreFile,
            TestContext.Current.CancellationToken);

        stack.IgnoreRules.Invalidated.ShouldContain(dir.Path);
        stack.ScanInitiator.Calls.ShouldContain((Project, dir.Path),
            "a rename away removes the rules, exactly as a delete does, so it earns the same rescan");
    }

    /// <summary>
    ///     ADR-0154: the ignore file keeps its real hash and never reaches replace-by-path, so the
    ///     rescan its edit queues does not queue another one when it digests the unchanged file.
    /// </summary>
    [Fact]
    public async Task Digest_IgnoreFileUnchangedAfterItsRescan_QueuesNoFurtherRescan()
    {
        using var dir = TempDir.New("digest-ignore-unchanged");
        var ignoreFile = dir.File(IgnoreRulesProvider.FileName);
        await File.WriteAllTextAsync(ignoreFile, "bin/\n", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        // No corpus routes the ignore file: a replace of it is skipped, as the real ingest does.
        stack.Memory.SkipReasons[ignoreFile] = SkipReason.UnsupportedType;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, ignoreFile, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);
        await Executor(stack).DigestAsync(Project, dir.Path, ignoreFile, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.ScanInitiator.Calls.ShouldBe([(Project, dir.Path)]);
        stack.Memory.ReplaceCalls.ShouldBe(0);
        (await stack.Store.GetFileHashAsync(Project, ignoreFile, TestContext.Current.CancellationToken))
            .ShouldBe(WatchDigestExecutor.ComputeHash(ignoreFile, "bin/\n"));
    }

    /// <summary>ADR-0154: an edit after the stored hash queues exactly one rescan and stores the new hash.</summary>
    [Fact]
    public async Task Digest_IgnoreFileEditedAfterItsHashIsStored_QueuesOneRescan()
    {
        using var dir = TempDir.New("digest-ignore-edit-once");
        var ignoreFile = dir.File(IgnoreRulesProvider.FileName);
        await File.WriteAllTextAsync(ignoreFile, "obj/\n", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        stack.Memory.SkipReasons[ignoreFile] = SkipReason.UnsupportedType;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, ignoreFile, WatchDigestExecutor.ComputeHash(ignoreFile, "bin/\n"),
            1, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, ignoreFile, WatchEventKind.Changed, null,
            TestContext.Current.CancellationToken);

        stack.ScanInitiator.Calls.ShouldBe([(Project, dir.Path)]);
        stack.Memory.ReplaceCalls.ShouldBe(0);
        (await stack.Store.GetFileHashAsync(Project, ignoreFile, TestContext.Current.CancellationToken))
            .ShouldBe(WatchDigestExecutor.ComputeHash(ignoreFile, "obj/\n"));
    }

    [Fact]
    public async Task Digest_IgnoreFileDeleted_TriggersAFullRescan()
    {
        using var dir = TempDir.New("digest-ignore-delete-rescan");
        var ignoreFile = dir.File(IgnoreRulesProvider.FileName);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        // File does not exist on disk — mirrors a Deleted event for the ignore file.
        await Executor(stack).DigestAsync(Project, dir.Path, ignoreFile, WatchEventKind.Deleted, null,
            TestContext.Current.CancellationToken);

        stack.ScanInitiator.Calls.ShouldContain((Project, dir.Path));
    }

    [Fact]
    public async Task Digest_UnrelatedFileEdited_NeverTriggersARescan()
    {
        using var dir = TempDir.New("digest-no-spurious-rescan");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.ScanInitiator.Calls.ShouldBeEmpty();
    }

    /// <summary>
    ///     #494: the enumeration skipped hidden/deny-set segments but the digest did not, so any
    ///     file written under `.claude/worktrees/` or `node_modules/` after registration was indexed
    ///     anyway. An excluded event is now handled exactly like an `ai-raccoon.ignore` match.
    /// </summary>
    [Theory]
    [InlineData(".hidden/x.md")]
    [InlineData("node_modules/y.js")]
    [InlineData(".claude/worktrees/z/doc.md")]
    public async Task Digest_PathUnderAHiddenOrDeniedDirectory_IsNeverIngestedOrFingerprinted(string relative)
    {
        using var dir = TempDir.New("digest-excluded");
        var file = Nested(dir, relative, "worktree copy");
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldBeEmpty();
        stack.Memory.DeletedPaths.ShouldBeEmpty("an excluded path that was never fingerprinted has nothing stored to delete");
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBeNull();
        stack.Store.Watches[new WatchKey(Project, dir.Path)].LastChangeTs.ShouldBe(0);
    }

    /// <summary>
    ///     A `.git` or `.ai-badger` write that has already vanished (a lock or -shm file) is still
    ///     excluded: with no fingerprint at or under it, it must not run the delete cascade, whose
    ///     cost scales with the whole project's rows.
    /// </summary>
    [Theory]
    [InlineData(".git/index.lock")]
    [InlineData(".ai-badger/task-tracking/tracking.db-shm")]
    [InlineData("obj/Debug/x.cache")]
    public async Task Digest_VanishedExcludedPath_NeverFingerprinted_SkipsTheDeleteCascade(string relative)
    {
        using var dir = TempDir.New("digest-excluded-vanished");
        var file = Path.Combine(dir.Path, relative.Replace('/', Path.DirectorySeparatorChar));
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Deleted, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldBeEmpty();
        stack.Store.Watches[new WatchKey(Project, dir.Path)].LastChangeTs.ShouldBe(0);
    }

    /// <summary>
    ///     Negative control for the skip: a vanished excluded directory whose subtree still holds a
    ///     leaked fingerprint takes the cascade, so the leak is cleaned.
    /// </summary>
    [Fact]
    public async Task Digest_VanishedExcludedDirectory_WithAFingerprintUnderIt_TakesTheDeleteCascade()
    {
        using var dir = TempDir.New("digest-excluded-dir-leak");
        var worktree = Path.Combine(dir.Path, ".claude", "worktrees", "z");
        var leaked = Path.Combine(worktree, "doc.md");
        var stack = new WatchTestStack();
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, leaked, "stale-hash", 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, worktree, WatchEventKind.Deleted, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, worktree));
    }

    /// <summary>Negative control for the exclusion gate: an ordinary sibling still ingests.</summary>
    [Fact]
    public async Task Digest_SiblingOfAnExcludedDirectory_StillIngests()
    {
        using var dir = TempDir.New("digest-excluded-control");
        Nested(dir, "node_modules/y.js", "vendored");
        var visible = Nested(dir, "docs/keep.md", "zephyrkeep");
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, visible, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldHaveSingleItem();
        stack.Memory.Ingested[0].Path.ShouldBe(visible);
        (await stack.Store.GetFileHashAsync(Project, visible, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
    }

    [Fact]
    public async Task Digest_FileIndexedBeforeTheExclusionGateExisted_DeletesStaleChunksAndFingerprint()
    {
        using var dir = TempDir.New("digest-excluded-cleanup");
        var file = Nested(dir, ".claude/worktrees/z/doc.md", "leaked copy");
        var stack = new WatchTestStack();
        stack.Memory.OnDeletePath = stack.Store.RemoveFingerprint;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, file, "stale-hash", 0,
            TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Deleted, null,
            TestContext.Current.CancellationToken);

        stack.Memory.DeletedPaths.ShouldContain((Project, file));
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    /// <summary>
    ///     The rule is the directory walk's, so a watch registered ON a hidden file is still
    ///     digested — the same target distinction <c>WatchCatchUp.EnumerateFiles</c> already makes.
    /// </summary>
    [Fact]
    public async Task Digest_SingleFileWatchOnAHiddenFile_StillIngests()
    {
        using var dir = TempDir.New("digest-hidden-file-target");
        var file = dir.File(".notes.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        await stack.Store.AddWatchAsync(Project, file, 0, 0, TestContext.Current.CancellationToken);

        await Executor(stack).DigestAsync(Project, file, file, WatchEventKind.Created, null,
            TestContext.Current.CancellationToken);

        stack.Memory.Ingested.ShouldHaveSingleItem();
        (await stack.Store.GetFileHashAsync(Project, file, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    /// <summary>ADR-0168 decision 3: the fingerprint's own mtime and size prove "unchanged" without opening the file.</summary>
    [Fact]
    public async Task Digest_UnchangedFile_IsNeverOpened()
    {
        using var dir = TempDir.New("digest-mtime-skip");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        StampSubSecond(file);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);
        reader.ReadCount.ShouldBe(1);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        reader.ReadCount.ShouldBe(1, "the second digest proves the file unchanged from the fingerprint alone");
        (await stack.Store.ListFileStampsAsync(Project, ct))[file].Size.ShouldBe(5);
        stack.Memory.ReplaceCalls.ShouldBe(1, "nothing changed, so nothing was replaced");
    }

    /// <summary>
    ///     The equality rule's whole point: a file restored from a backup or checked out by git carries
    ///     an mtime on either side of the recorded one, and must still be read — an inequality rule
    ///     would skip the older case while its content changed.
    /// </summary>
    [Theory]
    [InlineData(-TimeSpan.TicksPerSecond)]
    [InlineData(TimeSpan.TicksPerSecond)]
    public async Task Digest_FileWhoseRecordedMtimeDiffers_IsRead(long offset)
    {
        using var dir = TempDir.New("digest-mtime-differs");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);
        var recorded = stack.Store.FileMtimes.Single().Value;
        stack.Store.RecordMtime(Project, file, recorded + offset);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        reader.ReadCount.ShouldBe(2, "only an exact mtime match may skip the read");
    }

    /// <summary>Equal mtime but a different length is still a changed file, and is read.</summary>
    [Fact]
    public async Task Digest_FileWhoseRecordedSizeDiffers_IsRead()
    {
        using var dir = TempDir.New("digest-size-differs");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);
        stack.Store.RecordSize(Project, file, 4);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        reader.ReadCount.ShouldBe(2, "an unequal size defeats the skip even when the mtime matches");
    }

    /// <summary>ADR-0168 decision 4: a lost claim reads nothing, and transient contention is not a SkipReason.</summary>
    [Fact]
    public async Task Digest_WhileAnotherHolderOwnsTheClaim_ReadsNothingAndRecordsNoSkip()
    {
        using var dir = TempDir.New("digest-claim-lost");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        stack.Memory.DigestClaimGranted = false;

        var outcome = await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);

        outcome.Skipped.ShouldBeNull("a lost claim is not a property of the file");
        reader.ReadCount.ShouldBe(0, "the loser must not pay for the read");
        stack.Memory.Ingested.ShouldBeEmpty();
        stack.Memory.ReleaseCalls.ShouldBe(0, "a claim that was never taken is never released");
    }

    /// <summary>
    ///     A set-aside file keeps a <c>skip:</c> fingerprint with a size and a write time of its own, and
    ///     the restart catch-up deliberately retries those. Matching metadata must not silence that retry.
    /// </summary>
    [Fact]
    public async Task Digest_WhenTheStoredFingerprintIsASetAsideSkip_StillReads()
    {
        using var dir = TempDir.New("digest-skip-marked");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        stack.Store.SetFingerprint(Project, file, MemorySql.SkippedFileHashPrefix + "failed", 100);
        stack.Store.RecordSize(Project, file, new FileInfo(file).Length);
        stack.Store.RecordMtime(Project, file, File.GetLastWriteTimeUtc(file).Ticks);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        reader.ReadCount.ShouldBe(1, "a set-aside row is a retry, not proof that the file is unchanged");
    }

    /// <summary>
    ///     A settled outcome is still a success, so it may only be reported once the claim is actually back.
    ///     A claim left behind stops every other digest of this path until its stale window ends.
    /// </summary>
    [Fact]
    public async Task Digest_PostReadSkipWhoseClaimReleaseFails_IsNotReportedAsSettled()
    {
        using var dir = TempDir.New("digest-settled-release-failed");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        StampSubSecond(file);
        var stack = new WatchTestStack();
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);
        await stack.Store.SetFileStampAsync(Project, file, null, null, ct);
        stack.Memory.DigestClaimReleaseFails = true;

        var outcome = await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        outcome.ClaimLost.ShouldBeTrue("the path is not settled while its claim is still held");
        outcome.Skipped.ShouldBeNull();
    }

    /// <summary>
    ///     The same rule on the post-read skip: the content matched, but the row must still record that hash
    ///     before this digest may settle the file. Otherwise the bank keeps a hash for content it no longer
    ///     holds, beside the write time of the copy this digest read.
    /// </summary>
    [Fact]
    public async Task Digest_PostReadSkipWhoseRowWasReplacedMeanwhile_IsNotSettled()
    {
        using var dir = TempDir.New("digest-stamp-if-hash-lost");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        StampSubSecond(file);
        var stack = new WatchTestStack();
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);

        // An older bank, or a row whose write time was cleared: the hash is known but the stamp is not,
        // so the digest has to read the content and lands on the post-read skip.
        await stack.Store.SetFileStampAsync(Project, file, null, null, ct);
        stack.Store.StampSucceeds = false;

        var outcome = await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        outcome.ClaimLost.ShouldBeTrue("another process holds newer content, so this copy decides nothing");
        outcome.Skipped.ShouldBeNull();
        stack.Store.StampCalls.ShouldBe(1, "the skip was attempted once, against the hash it compared");
        stack.Memory.ReplaceCalls.ShouldBe(1, "and the replace never ran a second time");
    }

    /// <summary>
    ///     The unchanged path must not settle a file whose stored state moved while the digest was reading
    ///     metadata: the copy it judged is not the copy the bank holds, so the path stays due.
    /// </summary>
    [Fact]
    public async Task Digest_UnchangedFileWhoseStampMovedMidCheck_IsNotSettled()
    {
        using var dir = TempDir.New("digest-touch-lost");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        StampSubSecond(file);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);
        stack.Store.TouchSucceeds = false;

        var outcome = await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        outcome.ClaimLost.ShouldBeTrue("the digest did not get to decide this path");
        outcome.Skipped.ShouldBeNull();
        reader.ReadCount.ShouldBe(1, "and it still read nothing, because the metadata matched when it looked");
        stack.Memory.ReplaceCalls.ShouldBe(1);
    }

    /// <summary>
    ///     A claim that cannot be handed back would make the replace below lose to this very claim, so the
    ///     digest must not report an ordinary success with nothing ingested.
    /// </summary>
    [Fact]
    public async Task Digest_WhoseClaimReleaseFails_DoesNotProceedToTheReplace()
    {
        using var dir = TempDir.New("digest-release-failed");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var stack = new WatchTestStack();
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        stack.Memory.DigestClaimReleaseFails = true;

        var outcome = await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);

        outcome.ClaimLost.ShouldBeTrue("the path is unresolved, not settled");
        stack.Memory.ReplaceCalls.ShouldBe(0, "the replace would have lost to the claim this digest could not release");
        stack.Memory.Ingested.ShouldBeEmpty();
    }

    /// <summary>The claim is taken before the read and given back before the replace takes its own.</summary>
    [Fact]
    public async Task Digest_ChangedFile_TakesTheClaimBeforeReadingAndGivesItBackBeforeTheReplace()
    {
        using var dir = TempDir.New("digest-claim-order");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        reader.ClaimProbe = () => stack.Memory.ClaimCalls;

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);

        stack.Memory.ClaimCalls.ShouldBe(1);
        reader.ClaimCallsAtFirstRead.ShouldBe(1, "the claim exists by the time the file is opened");
        stack.Memory.ReleaseCalls.ShouldBe(1);
        stack.Memory.ReleaseCallsAtReplace.ShouldBe(1,
            "holding the claim through the replace would make the store's own claim fail");
        stack.Memory.Ingested.ShouldHaveSingleItem();
    }

    /// <summary>
    ///     A replace that declined (another process won the in-transaction claim) wrote no fingerprint,
    ///     so the digest must not record the new file state beside the old hash — that would make every
    ///     later digest skip a real change for good.
    /// </summary>
    [Fact]
    public async Task Digest_ReplaceThatDeclines_DoesNotStampTheNewFileState()
    {
        using var dir = TempDir.New("digest-declined-replace");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "v1", TestContext.Current.CancellationToken);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);

        await File.WriteAllTextAsync(file, "v2 is longer", ct);
        stack.Memory.DeclineReplace = true;
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);
        stack.Memory.DeclineReplace = false;
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        reader.ReadCount.ShouldBe(3, "a declined replace leaves the path still stale, so it is read again");
        stack.Memory.Ingested.Count.ShouldBe(2);
        stack.Memory.Ingested[^1].Content.ShouldBe("v2 is longer");
    }

    /// <summary>
    ///     A coarse filesystem stamps whole seconds (FAT, some SMB/NFS mounts) and a rename preserves
    ///     both length and write time, so a stamp that lands on a second boundary proves nothing.
    /// </summary>
    [Fact]
    public async Task Digest_WhenTheRecordedWriteTimeIsCoarse_IsReadAnyway()
    {
        using var dir = TempDir.New("digest-coarse-stamp");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "hello", TestContext.Current.CancellationToken);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);
        var wholeSecond = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, wholeSecond);
        stack.Store.RecordMtime(Project, file, wholeSecond.Ticks);

        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        reader.ReadCount.ShouldBe(2, "a whole-second write time cannot separate two rewrites");
    }

    /// <summary>
    ///     The accepted hazard, pinned: when a writer changes the content but restores the length and
    ///     the write time to the recorded values, no metadata rule can tell, and the digest does not
    ///     read. This is the price of the skip; a future rule that widens it must fail here.
    /// </summary>
    [Fact]
    public async Task Digest_WhenTheRecordedStateMatchesExactly_AContentChangeIsNotSeen()
    {
        using var dir = TempDir.New("digest-blind-spot");
        var file = dir.File("a.md");
        await File.WriteAllTextAsync(file, "aaaaaaaa", TestContext.Current.CancellationToken);
        StampSubSecond(file);
        var reader = new CountingFileContentReader();
        var stack = new WatchTestStack(contentReader: reader);
        var ct = TestContext.Current.CancellationToken;
        await stack.Store.AddWatchAsync(Project, dir.Path, 0, 0, ct);
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Created, null, ct);
        var recordedTicks = stack.Store.FileMtimes.Single().Value;

        await File.WriteAllTextAsync(file, "bbbbbbbb", ct);
        File.SetLastWriteTimeUtc(file, new DateTime(recordedTicks, DateTimeKind.Utc));
        await Executor(stack).DigestAsync(Project, dir.Path, file, WatchEventKind.Changed, null, ct);

        reader.ReadCount.ShouldBe(1, "equal length and equal write time is the documented blind spot");
        stack.Memory.ReplaceCalls.ShouldBe(1);
    }

    /// <summary>
    ///     Stamps a file with a sub-second write time. The fast path refuses a whole-second stamp by
    ///     design, so a test that relies on the filesystem's own timestamp would fail on the day it
    ///     landed on a boundary.
    /// </summary>
    private static void StampSubSecond(string file)
    {
        var at = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567);
        File.SetLastWriteTimeUtc(file, at);
        File.GetLastWriteTimeUtc(file).Ticks.ShouldBe(at.Ticks, "the filesystem must keep a sub-second write time");
    }

    private static string Nested(TempDir dir, string relative, string content)
    {
        var path = Path.Combine(dir.Path, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void ComputeHash_IsSha256OfPathPlusContent()
    {
        var hash = WatchDigestExecutor.ComputeHash("/repo/a.md", "x");
        hash.Length.ShouldBe(64);
        hash.ShouldMatch(@"^[0-9a-f]{64}$");
        hash.ShouldNotBe(WatchDigestExecutor.ComputeHash("/repo/b.md", "x"));
        hash.ShouldNotBe(WatchDigestExecutor.ComputeHash("/repo/a.md", "y"));
        hash.ShouldBe(WatchDigestExecutor.ComputeHash("/repo/a.md", "x"));
    }
}
