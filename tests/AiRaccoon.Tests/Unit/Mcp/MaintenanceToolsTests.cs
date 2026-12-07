using AiRaccoon.Access;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Degradation;
using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Degradation;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sync;
using AiRaccoon.Tools;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Mcp;

/// <summary>
///     trigger_maintenance runs one of three batch jobs. Each action keeps its own access level,
///     target rules and safe default, and a parameter that belongs to another action is refused.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class MaintenanceToolsTests
{
    private const string Project = "acme";
    private const string Shared = "shared";

    private readonly ISweepService _sweeper = Substitute.For<ISweepService>();
    private readonly IShareExtractService _sharing = Substitute.For<IShareExtractService>();
    private readonly ISyncService _sync = Substitute.For<ISyncService>();
    private readonly RecordingGuard _access = new();
    private readonly MaintenanceTools _tools;

    public MaintenanceToolsTests()
    {
        _sweeper.SweepAsync(default!, default, default, default).ReturnsForAnyArgs(new SweepOutcome([], []));
        _sharing.RunAsync(default!, default).ReturnsForAnyArgs(new ShareExtractResult([], []));
        _sync.MemorySyncAsync(default!, default, default).ReturnsForAnyArgs(new SyncResult(1, 2, 3));
        var syncFactory = Substitute.For<ISyncCloudStoreFactory>();
        syncFactory.ReadOptionsAsync(default).ReturnsForAnyArgs(new SyncOptions());
        var knobs = Substitute.For<IForgettingPolicyService>();
        knobs.GetSweepThresholdAsync(default).ReturnsForAnyArgs(0.3);
        var gate = new ToolGate(_access, new FakePromotionQueue(), new NeverMigratingStore(), new AllowingRegistrationGuard(), TestData.ScopeCheck);
        _tools = new MaintenanceTools(_sweeper, knobs, _sharing, _sync, syncFactory, gate);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Cleanup_ByDefault_IsADryRunThatNeedsOnlyRead()
    {
        var result = await _tools.TriggerMaintenance(MaintenanceAction.MemoryCleanup, projectId: Project, cancellationToken: Ct);

        await _sweeper.Received(1).SweepAsync(Project, 0.3, true, Arg.Any<CancellationToken>());
        _access.Requirements.ShouldBe([AccessRequirement.Read]);
        result.Data!.MemoryCleanup.ShouldNotBeNull();
        result.Data.MemorySharing.ShouldBeNull();
        result.Data.CloudSync.ShouldBeNull();
    }

    [Fact]
    public async Task Cleanup_ThatDeletes_NeedsDestructiveAccess()
    {
        await _tools.TriggerMaintenance(MaintenanceAction.MemoryCleanup, projectId: Project, dryRun: false, cancellationToken: Ct);

        _access.Requirements.ShouldBe([AccessRequirement.Destructive]);
    }

    [Fact]
    public async Task Sharing_ByDefault_ProposesWithReadAccess()
    {
        var result = await _tools.TriggerMaintenance(MaintenanceAction.MemorySharing, projectIds: [Project], cancellationToken: Ct);

        await _sharing.Received(1).RunAsync(
            Arg.Is<ShareExtractRequest>(r => r.Mode == ShareExtractRequest.ProposeMode && r.ProjectIds.SequenceEqual(new[] { Project })),
            Arg.Any<CancellationToken>());
        _access.Requirements.ShouldBe([AccessRequirement.Read]);
        result.Data!.MemorySharing.ShouldNotBeNull();
        result.Data.MemoryCleanup.ShouldBeNull();
    }

    [Fact]
    public async Task Sharing_InPromoteMode_NeedsWriteAccess()
    {
        await _tools.TriggerMaintenance(MaintenanceAction.MemorySharing, projectIds: [Project], mode: SharingMode.Promote, cancellationToken: Ct);

        _access.Requirements.ShouldBe([AccessRequirement.Write]);
    }

    [Fact]
    public async Task CloudSync_NeedsWriteAccess_AndReturnsTheCounts()
    {
        var result = await _tools.TriggerMaintenance(MaintenanceAction.CloudSync, projectId: Project, cancellationToken: Ct);

        _access.Requirements.ShouldBe([AccessRequirement.Write]);
        result.Data!.CloudSync.ShouldBe(new MaintenanceTools.SyncToolResult(1, 2, 3));
    }

    public static TheoryData<MaintenanceAction, string> ForeignParameters() => new()
    {
        { MaintenanceAction.MemoryCleanup, "projectIds" },
        { MaintenanceAction.MemoryCleanup, "mode" },
        { MaintenanceAction.MemoryCleanup, "confirm" },
        { MaintenanceAction.MemorySharing, "projectId" },
        { MaintenanceAction.MemorySharing, "dryRun" },
        { MaintenanceAction.CloudSync, "dryRun" },
        { MaintenanceAction.CloudSync, "limit" },
        { MaintenanceAction.CloudSync, "projectIds" }
    };

    [Theory]
    [MemberData(nameof(ForeignParameters))]
    public async Task AParameterOfAnotherAction_IsRefused_BeforeAnyWork(MaintenanceAction action, string parameter)
    {
        var ex = await Should.ThrowAsync<ArgumentException>(() => parameter switch
        {
            "projectIds" => _tools.TriggerMaintenance(action, projectId: Project, projectIds: [Project], cancellationToken: Ct),
            "mode" => _tools.TriggerMaintenance(action, projectId: Project, mode: SharingMode.Propose, cancellationToken: Ct),
            "confirm" => _tools.TriggerMaintenance(action, projectId: Project, confirm: false, cancellationToken: Ct),
            "projectId" => _tools.TriggerMaintenance(action, projectId: Project, projectIds: [Project], cancellationToken: Ct),
            "dryRun" => _tools.TriggerMaintenance(action, projectId: action == MaintenanceAction.CloudSync ? Project : null,
                projectIds: action == MaintenanceAction.MemorySharing ? [Project] : null, dryRun: true, cancellationToken: Ct),
            "limit" => _tools.TriggerMaintenance(action, projectId: Project, limit: 5, cancellationToken: Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(parameter))
        });

        ex.Message.ShouldContain(parameter);
        _access.Requirements.ShouldBeEmpty();
        _sweeper.ReceivedCalls().ShouldBeEmpty();
        _sharing.ReceivedCalls().ShouldBeEmpty();
        _sync.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task Sharing_WithoutProjectIds_IsRefused() =>
        (await Should.ThrowAsync<ArgumentException>(() =>
            _tools.TriggerMaintenance(MaintenanceAction.MemorySharing, cancellationToken: Ct))).Message.ShouldContain("projectIds");

    [Fact]
    public async Task Cleanup_OnTheSharedTarget_IsRefused() =>
        await Should.ThrowAsync<ArgumentException>(() =>
            _tools.TriggerMaintenance(MaintenanceAction.MemoryCleanup, projectId: Shared, cancellationToken: Ct));

    [Fact]
    public async Task Sharing_OnTheSharedTarget_IsRefused() =>
        await Should.ThrowAsync<ArgumentException>(() =>
            _tools.TriggerMaintenance(MaintenanceAction.MemorySharing, projectIds: [Shared], cancellationToken: Ct));

    [Fact]
    public async Task CloudSync_OnTheSharedTarget_IsAllowed()
    {
        var result = await _tools.TriggerMaintenance(MaintenanceAction.CloudSync, projectId: Shared, cancellationToken: Ct);

        result.Data!.CloudSync.ShouldNotBeNull();
    }

    private sealed class RecordingGuard : IMemoryAccessGuard
    {
        public List<AccessRequirement> Requirements { get; } = [];

        public Task<AccessMode> ResolveAsync(string projectId, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccessMode.Full);

        public Task EnsureAsync(string projectId, AccessRequirement requirement, string toolName,
            CancellationToken cancellationToken = default)
        {
            Requirements.Add(requirement);
            return Task.CompletedTask;
        }
    }
}
