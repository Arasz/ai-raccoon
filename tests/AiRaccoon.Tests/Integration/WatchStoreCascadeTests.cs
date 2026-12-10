using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Watch;
using Dapper;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration;

/// <summary>
///     Real-SQLite coverage for WatchStore.RemoveWatchAsync's fingerprint cascade: removing
///     a watch must also delete its watch_files rows, scoped by project and by path prefix.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
[Collection(WatchIntegrationCollection.Name)]
public sealed class WatchStoreCascadeTests
{
    private const string Project = "acme";
    private const string OtherProject = "beta";

    /// <summary>How long an unblocked remove is given to finish before absence is believed.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    /// <summary>
    ///     The watch half of the canonical-only tripwire (d-425 SHOULD-4 covered writer): a
    ///     re-spelled guid fails LOUDLY at both watch-create entry points instead of landing a raw
    ///     second partition beside the canonical one. Spelling-only — alias losers still store
    ///     verbatim (the fold lives upstream), so no alias leg here.
    ///     Ledger — raw-respelled-watch-write : --filter AddWatchAsync_RespelledGuid_RefusesLoudly : braced upper-case guid, both entry points.
    /// </summary>
    [RetryFact]
    public async Task AddWatchAsync_RespelledGuid_RefusesLoudly()
    {
        using var stack = new Stack();
        var canonical = Guid.CreateVersion7().ToString("D");
        var respelled = $"{{{canonical.ToUpperInvariant()}}}";
        var ct = TestContext.Current.CancellationToken;

        var first = await Should.ThrowAsync<InvalidOperationException>(() =>
            stack.Store.AddWatchAsync(respelled, stack.Dir("repo"), 1, 1, ct));
        first.Message.ShouldContain("non-canonical project id");
        var second = await Should.ThrowAsync<InvalidOperationException>(() =>
            stack.Store.ResolveAndAddAsync(respelled,
                new WatchOverlapCandidate(stack.Dir("repo"), 1), new WatchOverlapResolver(), ct));
        second.Message.ShouldContain("non-canonical project id");
        (await stack.Store.ListWatchesAsync(ct)).ShouldBeEmpty("the refused creates stored nothing");
    }

    /// <summary>The digest's excluded-path gate: a fingerprint at the path or anywhere under it counts, a sibling sharing its name as a prefix does not.</summary>
    [RetryFact]
    public async Task HasFingerprintAtOrUnderAsync_SeesThePathAndItsSubtree_NotAPrefixSibling()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        var dir = stack.Dir("repo", "docs");
        await stack.Store.UpsertFileHashAsync(Project, stack.Dir("repo", "docs", "deep", "a.md"), "h", 1, ct);
        await stack.Store.UpsertFileHashAsync(Project, stack.Dir("repo", "docs-old.md"), "h", 1, ct);
        await stack.Store.UpsertFileHashAsync(OtherProject, stack.Dir("repo", "other.md"), "h", 1, ct);

        (await stack.Store.HasFingerprintAtOrUnderAsync(Project, dir, ct)).ShouldBeTrue("a file under the directory");
        (await stack.Store.HasFingerprintAtOrUnderAsync(Project, stack.Dir("repo", "docs-old.md"), ct)).ShouldBeTrue("the path itself");
        (await stack.Store.HasFingerprintAtOrUnderAsync(Project, stack.Dir("repo", "docs-old"), ct)).ShouldBeFalse("docs-old.md is a sibling, not under docs-old");
        (await stack.Store.HasFingerprintAtOrUnderAsync(Project, stack.Dir("repo", "other.md"), ct)).ShouldBeFalse("another project's fingerprint");
    }

    /// <summary>The catch-up scan's per-file due check reads each fingerprint's own time and size, scoped to the project.</summary>
    [RetryFact]
    public async Task ListFileStampsAsync_ReturnsEachFingerprintsTimeAndSize_ForTheProjectOnly()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        var a = stack.Dir("repo", "a.md");
        var b = stack.Dir("repo", "b.md");
        await stack.Store.UpsertFileHashAsync(Project, a, "h", 100, ct);
        await stack.Store.UpsertFileHashAsync(Project, b, "h", 200, ct);
        await stack.Store.SetFileStampAsync(Project, b, 42, null, ct);
        await stack.Store.UpsertFileHashAsync(OtherProject, stack.Dir("repo", "c.md"), "h", 300, ct);

        var stamps = await stack.Store.ListFileStampsAsync(Project, ct);

        stamps.Count.ShouldBe(2);
        stamps[a].ShouldBe(new WatchFileStamp(100, null));
        stamps[b].ShouldBe(new WatchFileStamp(200, 42));
    }

    /// <summary>A size is only ever set on an existing fingerprint; a path never fingerprinted stays absent.</summary>
    [RetryFact]
    public async Task SetFileStampAsync_OnAPathWithoutAFingerprint_WritesNothing()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;

        await stack.Store.SetFileStampAsync(Project, stack.Dir("repo", "a.md"), 42, null, ct);

        (await stack.Store.ListFileStampsAsync(Project, ct)).ShouldBeEmpty();
    }

    /// <summary>A new fingerprint for changed content keeps the old size until the digest writes the new one.</summary>
    [RetryFact]
    public async Task UpsertFileHashAsync_OnAnExistingFingerprint_KeepsItsSize()
    {
        using var stack = new Stack();
        var ct = TestContext.Current.CancellationToken;
        var a = stack.Dir("repo", "a.md");
        await stack.Store.UpsertFileHashAsync(Project, a, "h1", 100, ct);
        await stack.Store.SetFileStampAsync(Project, a, 42, null, ct);

        await stack.Store.UpsertFileHashAsync(Project, a, "h2", 200, ct);

        (await stack.Store.ListFileStampsAsync(Project, ct))[a].ShouldBe(new WatchFileStamp(200, 42));
    }

    [RetryFact]
    public async Task RemoveWatchAsync_AlsoDeletesTheFingerprintsUnderTheWatch()
    {
        using var stack = new Stack();
        var watchPath = stack.Dir("repo");
        var nested = stack.Dir("repo", "sub", "b.md");
        var direct = stack.Dir("repo", "a.md");
        var sibling = stack.Dir("outside", "c.md");
        await stack.Store.AddWatchAsync(Project, watchPath, 1, 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, direct, "hash-a", 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, nested, "hash-b", 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, sibling, "hash-c", 1, TestContext.Current.CancellationToken);

        await stack.Store.RemoveWatchAsync(Project, watchPath, TestContext.Current.CancellationToken);

        var remaining = await stack.Store.ListFilesAsync(Project, TestContext.Current.CancellationToken);
        remaining.ShouldNotContain(direct);
        remaining.ShouldNotContain(nested);
        remaining.ShouldContain(sibling);
    }

    [RetryFact]
    public async Task RemoveWatchAsync_DeletesTheFingerprintForTheWatchPathItself()
    {
        using var stack = new Stack();
        var filePath = stack.Dir("readme.md");
        await stack.Store.AddWatchAsync(Project, filePath, 1, 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, filePath, "hash-a", 1, TestContext.Current.CancellationToken);

        await stack.Store.RemoveWatchAsync(Project, filePath, TestContext.Current.CancellationToken);

        var remaining = await stack.Store.ListFilesAsync(Project, TestContext.Current.CancellationToken);
        remaining.ShouldNotContain(filePath);
    }

    [RetryFact]
    public async Task RemoveWatchAsync_LeavesAnotherProjectsFingerprintsAlone()
    {
        using var stack = new Stack();
        var watchPath = stack.Dir("shared");
        var filePath = stack.Dir("shared", "a.md");
        await stack.Store.AddWatchAsync(Project, watchPath, 1, 1, TestContext.Current.CancellationToken);
        await stack.Store.AddWatchAsync(OtherProject, watchPath, 1, 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, filePath, "hash-a", 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(OtherProject, filePath, "hash-b", 1,
            TestContext.Current.CancellationToken);

        await stack.Store.RemoveWatchAsync(Project, watchPath, TestContext.Current.CancellationToken);

        (await stack.Store.ListFilesAsync(Project, TestContext.Current.CancellationToken)).ShouldNotContain(filePath);
        (await stack.Store.ListFilesAsync(OtherProject, TestContext.Current.CancellationToken))
            .ShouldContain(filePath);
    }

    [RetryFact]
    public async Task RemoveWatchAsync_ReportsWhetherARegistrationExisted()
    {
        using var stack = new Stack();
        var watchPath = stack.Dir("known");
        await stack.Store.AddWatchAsync(Project, watchPath, 1, 1, TestContext.Current.CancellationToken);

        var first = await stack.Store.RemoveWatchAsync(Project, watchPath, TestContext.Current.CancellationToken);
        var again = await stack.Store.RemoveWatchAsync(Project, watchPath, TestContext.Current.CancellationToken);
        var unknown = await stack.Store.RemoveWatchAsync(Project, stack.Dir("never-added"), TestContext.Current.CancellationToken);

        first.ShouldBeTrue();
        again.ShouldBeFalse();
        unknown.ShouldBeFalse();
    }

    [RetryFact]
    public async Task RemoveWatchAsync_WithNoFingerprints_StillRemovesTheWatch()
    {
        using var stack = new Stack();
        var watchPath = stack.Dir("empty");
        await stack.Store.AddWatchAsync(Project, watchPath, 1, 1, TestContext.Current.CancellationToken);

        await stack.Store.RemoveWatchAsync(Project, watchPath, TestContext.Current.CancellationToken);

        var watches = await stack.Store.ListWatchesAsync(TestContext.Current.CancellationToken);
        watches.ShouldNotContain(w => w.ProjectId == Project && w.Path == watchPath);
    }

    [RetryFact]
    public async Task RemoveWatchAsync_WithAPathContainingLikeWildcards_DoesNotOverMatch()
    {
        using var stack = new Stack();
        var watchPath = stack.Dir("foo_bar");
        var matching = stack.Dir("foo_bar", "real.md");
        // Differs from the watch path only where the literal '_' sits; an unescaped LIKE
        // pattern treats '_' as "any single character" and would wrongly match this too.
        var decoy = stack.Dir("fooXbar", "evil.md");
        await stack.Store.AddWatchAsync(Project, watchPath, 1, 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, matching, "hash-a", 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, decoy, "hash-b", 1, TestContext.Current.CancellationToken);

        await stack.Store.RemoveWatchAsync(Project, watchPath, TestContext.Current.CancellationToken);

        var remaining = await stack.Store.ListFilesAsync(Project, TestContext.Current.CancellationToken);
        remaining.ShouldNotContain(matching);
        remaining.ShouldContain(decoy);
    }

    /// <summary>
    ///     The removal's cascade takes a write lock while the digest path is still writing.
    ///     Pinned against a real held write transaction, because `busy_timeout` is only
    ///     observable when the lock is genuinely held when the remove asks for it.
    /// </summary>
    [RetryFact]
    public async Task RemoveWatchAsync_WhileFingerprintsAreBeingWritten_Succeeds()
    {
        using var stack = new Stack();
        var watchPath = stack.Dir("busy");
        await stack.Store.AddWatchAsync(Project, watchPath, 1, 1, TestContext.Current.CancellationToken);
        await stack.Store.UpsertFileHashAsync(Project, Path.Combine(watchPath, "a.md"), "hash-a", 1,
            TestContext.Current.CancellationToken);

        await using var holder = await stack.Factory.OpenBankAsync(TestContext.Current.CancellationToken);
        await using var held = await holder.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await holder.ExecuteAsync(new CommandDefinition(
            "UPDATE watch_files SET file_hash = 'held' WHERE project_id = @Project",
            new { Project }, held, cancellationToken: TestContext.Current.CancellationToken));

        // Task.Run, not a bare call: Microsoft.Data.Sqlite's *Async methods run synchronously, so
        // an un-offloaded remove would block this thread and the release below would never happen.
        var remove = Task.Run(() => stack.Store.RemoveWatchAsync(Project, watchPath,
            TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);

        // The claim: the cascade takes the write lock, so the remove cannot finish while it is
        // held. The grace period is what gives an unblocked remove the chance to prove otherwise.
        await Task.WhenAny(remove, Task.Delay(Grace, TestContext.Current.CancellationToken));
        remove.IsCompleted.ShouldBeFalse("the remove must block on the held write transaction");
        await held.CommitAsync(TestContext.Current.CancellationToken);
        await remove;

        var watches = await stack.Store.ListWatchesAsync(TestContext.Current.CancellationToken);
        watches.ShouldNotContain(w => w.ProjectId == Project && w.Path == watchPath);
    }

    /// <summary>Real-SQLite bank under a throwaway temp DataRoot; disposed at test end.</summary>
    private sealed class Stack : IDisposable
    {
        private readonly string _dataRoot;

        public Stack()
        {
            _dataRoot = Path.Combine(Path.GetTempPath(), "ai-raccoon-watch-cascade", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dataRoot);
            var options = new InfrastructureOptions
            {
                DataRoot = _dataRoot, Rid = "osx-arm64", Scope = InstallScope.User
            };
            Factory = new SqliteConnectionFactory(options, NullKeyProvider.Resolver(options));
            Store = new WatchStore(Factory, TestData.SharedScope);
        }

        public SqliteConnectionFactory Factory { get; }

        public WatchStore Store { get; }

        public string Dir(params string[] segments) => Path.Combine([_dataRoot, .. segments]);

        public void Dispose()
        {
            TestData.DeleteTempRoot(_dataRoot);
        }
    }
}
