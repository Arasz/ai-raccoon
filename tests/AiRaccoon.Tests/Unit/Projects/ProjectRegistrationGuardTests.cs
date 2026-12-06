using AiRaccoon.Core.Setup;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Projects;
using AiRaccoon.Projects;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Projects;

/// <summary>
///     ADR-0089 decision 3: a project exists when it is registered, not when it is first written
///     to. The refusal test is "no registry row AND no rows" — a registered project with no rows,
///     or an unregistered id the bank already holds rows for, are both intended, coexisting states.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class ProjectRegistrationGuardTests
{
    private static ProjectRegistrationGuard NewGuard(FakeProjectRegistry registry, bool migrated = false) =>
        new(registry, NullLogger<ProjectRegistrationGuard>.Instance, new StubMigrationGate(migrated), TestData.SharedScope);

    [Theory]
    [InlineData(false, AccessRequirement.Read)]
    [InlineData(true, AccessRequirement.Read)]
    [InlineData(false, AccessRequirement.Write)]
    [InlineData(true, AccessRequirement.Write)]
    public async Task Shared_IsBuiltInWithoutRegistering(bool migrated, AccessRequirement requirement)
    {
        var registry = new FakeProjectRegistry();
        var guard = NewGuard(registry, migrated);

        await guard.EnsureAsync("shared", requirement, TestContext.Current.CancellationToken);

        registry.Registered.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnregisteredGuidV7_IsRefused()
    {
        var guard = NewGuard(new FakeProjectRegistry());

        await Should.ThrowAsync<UnregisteredProjectException>(() =>
            guard.EnsureAsync(Guid.CreateVersion7().ToString("D"), AccessRequirement.Write,
                TestContext.Current.CancellationToken));
    }

    /// <summary>
    ///     Pre-migration compatibility (review M1): without the P2 finished marker an unregistered
    ///     verbatim id still auto-registers — the winners' own writes must never refuse on an
    ///     unmigrated bank. Post-migration this flips to refusal (ATrueTypo_AfterMigration...).
    ///     Ledger — always-enforce : --filter AnUnregisteredRawTextId_BeforeMigration_IsAutoRegistered :
    ///     jsaa write, empty registry, gate false.
    /// </summary>
    [Fact]
    public async Task AnUnregisteredRawTextId_BeforeMigration_IsAutoRegistered()
    {
        var registry = new FakeProjectRegistry();
        var guard = NewGuard(registry, migrated: false);

        await guard.EnsureAsync("jsaa", AccessRequirement.Write, TestContext.Current.CancellationToken);

        registry.Registered.ShouldContain("jsaa");
    }

    /// <summary>
    ///     P3 activation: after the P2 finished marker, a TRUE typo (no registry row, no rows) is
    ///     refused — and nothing is registered as a side effect (zero new projects rows).
    ///     Ledger — always-legacy-guard : --filter ATrueTypo_AfterMigration_IsRefusedWithZeroNewRows :
    ///     jsaaa write against an empty registry.
    /// </summary>
    [Fact]
    public async Task ATrueTypo_AfterMigration_IsRefusedWithZeroNewRows()
    {
        var registry = new FakeProjectRegistry();
        var guard = NewGuard(registry, migrated: true);

        await Should.ThrowAsync<UnregisteredProjectException>(() =>
            guard.EnsureAsync("jsaaa", AccessRequirement.Write, TestContext.Current.CancellationToken));

        registry.Registered.ShouldBeEmpty("a refused typo must not create a projects row");
    }

    /// <summary>
    ///     The marker flips refusal, not the legacy path: an id the bank already holds rows for
    ///     keeps working after migration (warn-once), so the repair's unresolved leftovers stay writable.
    ///     Ledger — refuse-has-rows : --filter ALegacyRawTextIdWithRows_AfterMigration_IsStillAllowedAndWarns :
    ///     jsaa with rows, migrated.
    /// </summary>
    [Fact]
    public async Task ALegacyRawTextIdWithRows_AfterMigration_IsStillAllowedAndWarns()
    {
        var registry = new FakeProjectRegistry { RowsFor = { "jsaa" } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(true), TestData.SharedScope);

        await guard.EnsureAsync("jsaa", AccessRequirement.Write, TestContext.Current.CancellationToken);

        logger.Collector.GetSnapshot().ShouldContain(r =>
                r.Id.Name == "LegacyProjectIdAccepted",
            "post-migration rows-without-registration still warn-and-work");
    }

    /// <summary>D1: a read under an unregistered, row-less id is refused like a write — before migration.</summary>
    [Fact]
    public async Task Read_UnregisteredGuidWithNoRows_IsRefused()
    {
        var registry = new FakeProjectRegistry();
        var guard = NewGuard(registry, migrated: false);

        await Should.ThrowAsync<UnregisteredProjectException>(() =>
            guard.EnsureAsync(Guid.CreateVersion7().ToString("D"), AccessRequirement.Read,
                TestContext.Current.CancellationToken));

        registry.Registered.ShouldBeEmpty("a refused read registers nothing");
    }

    /// <summary>D1, after the repair marker: the marker changes nothing for a read.</summary>
    [Fact]
    public async Task Read_UnregisteredGuid_AfterMigration_IsRefused()
    {
        var registry = new FakeProjectRegistry();
        var guard = NewGuard(registry, migrated: true);

        await Should.ThrowAsync<UnregisteredProjectException>(() =>
            guard.EnsureAsync(Guid.CreateVersion7().ToString("D"), AccessRequirement.Read,
                TestContext.Current.CancellationToken));

        registry.Registered.ShouldBeEmpty();
    }

    /// <summary>Reads never inherit the pre-migration auto-registration a raw-text write gets.</summary>
    [Fact]
    public async Task Read_UnregisteredRawText_BeforeMigration_IsRefusedAndRegistersNothing()
    {
        var registry = new FakeProjectRegistry();
        var guard = NewGuard(registry, migrated: false);

        await Should.ThrowAsync<UnregisteredProjectException>(() =>
            guard.EnsureAsync("jsaa", AccessRequirement.Read, TestContext.Current.CancellationToken));

        registry.Registered.ShouldBeEmpty("a read must not create a projects row");
    }

    [Fact]
    public async Task Read_RegisteredId_PassesSilently()
    {
        var canonical = Guid.CreateVersion7().ToString("D");
        var registry = new FakeProjectRegistry { Registered = { canonical } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(true), TestData.SharedScope);

        await guard.EnsureAsync(canonical, AccessRequirement.Read, TestContext.Current.CancellationToken);

        logger.Collector.GetSnapshot().ShouldBeEmpty();
    }

    /// <summary>A legacy id the bank holds rows for stays readable, warned once per process.</summary>
    [Fact]
    public async Task Read_UnregisteredIdWithRows_PassesAndWarnsOnce()
    {
        var registry = new FakeProjectRegistry { RowsFor = { "jsaa" } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(true), TestData.SharedScope);

        await guard.EnsureAsync("jsaa", AccessRequirement.Read, TestContext.Current.CancellationToken);
        await guard.EnsureAsync("jsaa", AccessRequirement.Read, TestContext.Current.CancellationToken);

        logger.Collector.GetSnapshot().Count(r => r.Id.Id == 433).ShouldBe(1);
        registry.Registered.ShouldBeEmpty();
    }

    [Fact]
    public async Task LegacyWarning_GuidId_NamesRegister()
    {
        var id = Guid.CreateVersion7().ToString("D");
        var registry = new FakeProjectRegistry { RowsFor = { id } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(true), TestData.SharedScope);

        await guard.EnsureAsync(id, AccessRequirement.Read, TestContext.Current.CancellationToken);

        var message = logger.Collector.GetSnapshot().Single(r => r.Id.Id == 433).Message;
        message.ShouldContain($"register it with '{ToolName.Command} project id register {id}'");
        message.ShouldNotContain("repair project-ids");
        message.ShouldNotContain("convert");
    }

    [Fact]
    public async Task LegacyWarning_RawTextId_NamesRepairMapAndRegister()
    {
        var registry = new FakeProjectRegistry { RowsFor = { "jsaa" } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(true), TestData.SharedScope);

        await guard.EnsureAsync("jsaa", AccessRequirement.Read, TestContext.Current.CancellationToken);

        var message = logger.Collector.GetSnapshot().Single(r => r.Id.Id == 433).Message;
        message.ShouldContain(
            $"fold it into a registered project with '{ToolName.Command} repair project-ids --map <file> --apply', " +
            $"or keep it with '{ToolName.Command} project id register jsaa'");
        message.ShouldNotContain("convert");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankId_IsRejectedForEveryRequirement(string projectId)
    {
        var guard = NewGuard(new FakeProjectRegistry());

        await Should.ThrowAsync<ArgumentException>(() =>
            guard.EnsureAsync(projectId, AccessRequirement.Read, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ALegacyRawTextIdWithRows_IsAllowedAndWarns()
    {
        var registry = new FakeProjectRegistry { RowsFor = { "jsaa" } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(false), TestData.SharedScope);

        // Does not throw — a raw-text id the bank already holds rows for keeps working.
        await guard.EnsureAsync("jsaa", AccessRequirement.Write, TestContext.Current.CancellationToken);

        logger.Collector.GetSnapshot().ShouldContain(r =>
                r.Id.Name == "LegacyProjectIdAccepted",
            "the first write through a legacy id warns");
    }

    /// <summary>The docs row promises a ONE-time warning; the guard is a singleton, so the second
    /// write through the same id stays silent (the warned-set dedupes per process).</summary>
    [Fact]
    public async Task ASecondWriteThroughTheSameLegacyId_DoesNotWarnAgain()
    {
        var registry = new FakeProjectRegistry { RowsFor = { "jsaa" } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(false), TestData.SharedScope);

        await guard.EnsureAsync("jsaa", AccessRequirement.Write, TestContext.Current.CancellationToken);
        await guard.EnsureAsync("jsaa", AccessRequirement.Write, TestContext.Current.CancellationToken);
        await guard.EnsureAsync("jsaa", AccessRequirement.Destructive, TestContext.Current.CancellationToken);

        logger.Collector.GetSnapshot()
            .Count(r => r.Id.Name == "LegacyProjectIdAccepted")
            .ShouldBe(1);
    }

    [Fact]
    public async Task TwoDifferentLegacyIds_EachWarnOnce()
    {
        var registry = new FakeProjectRegistry { RowsFor = { "jsaa", "other-legacy" } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(false), TestData.SharedScope);

        await guard.EnsureAsync("jsaa", AccessRequirement.Write, TestContext.Current.CancellationToken);
        await guard.EnsureAsync("other-legacy", AccessRequirement.Write, TestContext.Current.CancellationToken);
        await guard.EnsureAsync("jsaa", AccessRequirement.Write, TestContext.Current.CancellationToken);

        logger.Collector.GetSnapshot().Count(r => r.Id.Name == "LegacyProjectIdAccepted").ShouldBe(2);
    }

    /// <summary>The #546-review open question: a code-only legacy project (rows in code_entries,
    /// none in entries) is indistinguishable from any other "has rows, not registered" project at
    /// this guard's contract level — the corpus distinction lives in MemorySql.ProjectHasRows,
    /// pinned separately by SqliteProjectRegistryTests.HasRowsAsync_IsTrueForACodeOnlyLegacyProject.</summary>
    [Fact]
    public async Task ACodeOnlyLegacyProjectWithRows_IsAllowedAndWarns()
    {
        var registry = new FakeProjectRegistry { RowsFor = { "code-only-legacy" } };
        var logger = new FakeLogger<ProjectRegistrationGuard>();
        var guard = new ProjectRegistrationGuard(registry, logger, new StubMigrationGate(false), TestData.SharedScope);

        await guard.EnsureAsync("code-only-legacy", AccessRequirement.Write, TestContext.Current.CancellationToken);

        logger.Collector.GetSnapshot().ShouldContain(r =>
                r.Id.Name == "LegacyProjectIdAccepted",
            "a code-only legacy id takes the same warn-and-work path");
    }

    [Fact]
    public async Task ARegisteredId_IsAllowedSilently()
    {
        var canonical = Guid.CreateVersion7().ToString("D");
        var registry = new FakeProjectRegistry { Registered = { canonical } };
        var guard = NewGuard(registry);

        await guard.EnsureAsync(canonical, AccessRequirement.Write, TestContext.Current.CancellationToken);
    }

    /// <summary>The guard's contract receives the CANONICAL form: ToolGate canonicalizes before
    /// calling (ADR-0089 decision 2), so a re-spelled input never reaches here. This pins that
    /// the guard answers on the canonical string it is given.</summary>
    [Fact]
    public async Task ACanonicalRegisteredGuid_IsAllowed()
    {
        var canonical = Guid.CreateVersion7().ToString("D");
        var registry = new FakeProjectRegistry { Registered = { canonical } };
        var guard = NewGuard(registry);

        await guard.EnsureAsync(canonical, AccessRequirement.Write, TestContext.Current.CancellationToken);
    }

    private sealed class StubMigrationGate(bool migrated) : IProjectIdsMigrationGate
    {
        public Task<bool> IsMigratedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(migrated);
    }

    private sealed class FakeProjectRegistry : IProjectRegistry
    {
        public HashSet<string> Registered { get; } = [];
        public HashSet<string> RowsFor { get; } = [];
        public List<string> IsRegisteredCalls { get; } = [];
        public List<string> HasRowsCalls { get; } = [];

        public Task RegisterAsync(string projectId, string? name, CancellationToken cancellationToken = default)
        {
            Registered.Add(projectId);
            return Task.CompletedTask;
        }

        public Task<bool> IsRegisteredAsync(string projectId, CancellationToken cancellationToken = default)
        {
            IsRegisteredCalls.Add(projectId);
            return Task.FromResult(Registered.Contains(projectId));
        }

        public Task<bool> HasRowsAsync(string projectId, CancellationToken cancellationToken = default)
        {
            HasRowsCalls.Add(projectId);
            return Task.FromResult(RowsFor.Contains(projectId));
        }
    }
}
