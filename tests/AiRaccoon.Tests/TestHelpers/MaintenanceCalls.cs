using AiRaccoon.Access;
using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Degradation;
using AiRaccoon.Infrastructure.Sync;
using NSubstitute;
using AiRaccoon.Tools;

namespace AiRaccoon.Tests.TestHelpers;

/// <summary>One trigger_maintenance action per call, returning that action's member as the envelope data.</summary>
internal static class MaintenanceCalls
{
    /// <summary>A maintenance tool whose memory_sharing runs on <paramref name="sharing" />; the other actions are inert.</summary>
    public static MaintenanceTools ForSharing(IShareExtractService sharing, IToolGate gate) =>
        new(Substitute.For<ISweepService>(), Substitute.For<IForgettingPolicyService>(), sharing, Substitute.For<ISyncService>(),
            Substitute.For<ISyncCloudStoreFactory>(), gate);

    /// <summary>A maintenance tool whose memory_cleanup runs on the given sweep; the other actions are inert.</summary>
    public static MaintenanceTools ForCleanup(ISweepService sweeper, IForgettingPolicyService knobs, IToolGate gate) =>
        new(sweeper, knobs, Substitute.For<IShareExtractService>(), Substitute.For<ISyncService>(), Substitute.For<ISyncCloudStoreFactory>(), gate);

    /// <summary>A maintenance tool whose cloud_sync runs on the given sync service; the other actions are inert.</summary>
    public static MaintenanceTools ForSync(ISyncService sync, ISyncCloudStoreFactory syncFactory, IToolGate gate) =>
        new(Substitute.For<ISweepService>(), Substitute.For<IForgettingPolicyService>(), Substitute.For<IShareExtractService>(), sync,
            syncFactory, gate);

    extension(MaintenanceTools tools)
    {
        public async Task<ApiEnvelope<MaintenanceTools.SweepResult>> Sweep(string? projectId, bool dryRun = true,
            CancellationToken cancellationToken = default)
        {
            var envelope = await tools.TriggerMaintenance(MaintenanceAction.MemoryCleanup, projectId: projectId, dryRun: dryRun,
                cancellationToken: cancellationToken);
            return new ApiEnvelope<MaintenanceTools.SweepResult>(envelope.Data!.MemoryCleanup, envelope.Meta);
        }

        public async Task<ApiEnvelope<ShareExtractResult>> ShareExtract(string[] projectIds, string mode = ShareExtractRequest.ProposeMode,
            int? limit = null, bool includeTtlRows = false, bool autoPromote = false, bool confirm = false,
            CancellationToken cancellationToken = default)
        {
            var sharingMode = mode == ShareExtractRequest.PromoteMode ? SharingMode.Promote : SharingMode.Propose;
            var envelope = await tools.TriggerMaintenance(MaintenanceAction.MemorySharing, projectIds: projectIds, mode: sharingMode,
                limit: limit, includeTtlRows: includeTtlRows, autoPromote: autoPromote, confirm: confirm,
                cancellationToken: cancellationToken);
            return new ApiEnvelope<ShareExtractResult>(envelope.Data!.MemorySharing, envelope.Meta);
        }

        public async Task<ApiEnvelope<MaintenanceTools.SyncToolResult>> Sync(string? projectId, CancellationToken cancellationToken = default)
        {
            var envelope = await tools.TriggerMaintenance(MaintenanceAction.CloudSync, projectId: projectId,
                cancellationToken: cancellationToken);
            return new ApiEnvelope<MaintenanceTools.SyncToolResult>(envelope.Data!.CloudSync, envelope.Meta);
        }
    }
}
