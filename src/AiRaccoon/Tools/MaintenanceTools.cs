using System.ComponentModel;
using System.Text.Json.Serialization;
using AiRaccoon.Access;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Degradation;
using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Degradation;
using AiRaccoon.Infrastructure.Sync;
using JetBrains.Annotations;
using ModelContextProtocol;
using ModelContextProtocol.Server;

// ReSharper disable ExplicitCallerInfoArgument

namespace AiRaccoon.Tools;

/// <summary>The batch jobs trigger_maintenance runs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MaintenanceAction>))]
public enum MaintenanceAction
{
    [JsonStringEnumMemberName("memory_cleanup")]
    MemoryCleanup,

    [JsonStringEnumMemberName("memory_sharing")]
    MemorySharing,

    [JsonStringEnumMemberName("cloud_sync")]
    CloudSync
}

/// <summary>What memory_sharing does with the candidates: queue them for review, or share the top queued ones.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SharingMode>))]
public enum SharingMode
{
    [JsonStringEnumMemberName("propose")] Propose,
    [JsonStringEnumMemberName("promote")] Promote
}

/// <summary>
///     Thin MCP tool over the three destructive batch jobs: degradation sweep, shared-tier
///     extraction and cloud sync. Each action keeps its own access level and target rules.
/// </summary>
public sealed class MaintenanceTools(
    ISweepService sweeper,
    IForgettingPolicyService knobs,
    IShareExtractService shareExtract,
    ISyncService sync,
    ISyncCloudStoreFactory syncFactory,
    IToolGate gate)
{
    /// <summary>The gate operation for memory_cleanup: not a declared tool, so it stays refused on the shared target.</summary>
    private const string CleanupOperation = "trigger_maintenance action=memory_cleanup";

    /// <summary>The gate operation for memory_sharing: not a declared tool, so it stays refused on the shared target.</summary>
    private const string SharingOperation = "trigger_maintenance action=memory_sharing";

    private const int MaxSharingProjects = 8;

    [McpServerTool(Name = ToolNames.TriggerMaintenance, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description(
        "Runs one maintenance batch job and returns its result under the member of the same name. memory_cleanup: lists (dryRun=true, the default) or deletes the project's entries whose rating is below the sweep threshold and whose TTL has passed; shared entries are never swept; deleting needs full access mode. " +
        "memory_sharing: scans projectIds for memories worth sharing; mode=propose (default) queues ranked candidates for review, mode=promote shares the top queued ones into the cross-project shared tier and needs write access. " +
        "cloud_sync: pushes and pulls the bank's committed contexts to the configured cloud storage and needs write access; it is refused with sync-not-configured until 'settings sync add' has run. " +
        "A parameter that belongs to another action is refused with invalid-argument. memory_cleanup and memory_sharing are refused on the shared target. " +
        "To change one entry's TTL use update_memory; to share one entry now use share_memory.")]
    public async Task<ApiEnvelope<MaintenanceResult>> TriggerMaintenance(
        [Description("The job to run: memory_cleanup, memory_sharing or cloud_sync.")]
        MaintenanceAction action,
        [Description("memory_cleanup and cloud_sync: " + ToolText.ProjectId)]
        string? projectId = null,
        [Description("memory_sharing only, required: the projects to scan, 1 to 8 ids, none blank.")]
        string[]? projectIds = null,
        [Description("memory_cleanup only: true (default) reports the candidates without deleting them; false deletes them.")]
        bool? dryRun = null,
        [Description("memory_sharing only: propose (default) queues ranked candidates; promote shares the top queued candidates.")]
        SharingMode? mode = null,
        [Description("memory_sharing only: maximum candidates to queue or promote per project, 1 to 50; default 20.")]
        int? limit = null,
        [Description("memory_sharing only: include entries that have a TTL; promoting one makes it sweep-exempt. Default false.")]
        bool? includeTtlRows = null,
        [Description("memory_sharing only: also promote the top queued candidates in this call. Default false; needs confirm=true because it shares data between projects.")]
        bool? autoPromote = null,
        [Description("memory_sharing only: confirms autoPromote. Default false.")]
        bool? confirm = null,
        CancellationToken cancellationToken = default)
    {
        var sharingParameters = new SharingParameters(projectIds, mode, limit, includeTtlRows, autoPromote, confirm);
        RefuseForeignParameters(action, projectId, dryRun, sharingParameters);
        return action switch
        {
            MaintenanceAction.MemorySharing => await ShareAsync(sharingParameters, cancellationToken),
            MaintenanceAction.CloudSync => await SyncAsync(projectId, cancellationToken),
            _ => await CleanupAsync(projectId, dryRun ?? true, cancellationToken)
        };
    }

    private static void RefuseForeignParameters(MaintenanceAction action, string? projectId, bool? dryRun, SharingParameters sharing)
    {
        var foreign = new List<string>();
        if (action == MaintenanceAction.MemorySharing && projectId is not null)
        {
            foreign.Add("projectId");
        }

        if (action != MaintenanceAction.MemoryCleanup && dryRun is not null)
        {
            foreign.Add("dryRun");
        }

        if (action != MaintenanceAction.MemorySharing)
        {
            foreign.AddRange(sharing.Named());
        }

        if (foreign.Count > 0)
        {
            throw new ArgumentException(
                $"{string.Join(", ", foreign)} does not apply to action={ActionName(action)}; each parameter's description names the action it belongs to.");
        }
    }

    private async Task<ApiEnvelope<MaintenanceResult>> CleanupAsync(string? projectId, bool dryRun, CancellationToken cancellationToken)
    {
        var canonical = await gate.RequireAsync(projectId, dryRun ? AccessRequirement.Read : AccessRequirement.Destructive,
            CleanupOperation, cancellationToken);
        var threshold = await knobs.GetSweepThresholdAsync(cancellationToken);
        var outcome = await sweeper.SweepAsync(canonical, threshold, dryRun, cancellationToken);
        var result = new MaintenanceResult(MemoryCleanup: new SweepResult(outcome.Candidates, outcome.DeletedHashes));
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    private async Task<ApiEnvelope<MaintenanceResult>> ShareAsync(SharingParameters sharing, CancellationToken cancellationToken)
    {
        var projectIds = sharing.ProjectIds
                         ?? throw new ArgumentException("projectIds is required for action=memory_sharing.");
        for (var i = 0; i < projectIds.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(projectIds[i]))
            {
                throw new McpException(
                    $"invalid-params: projectIds[{i}] is blank (projectIds must contain 1..{MaxSharingProjects} project ids, none blank)");
            }
        }

        var request = new ShareExtractRequest(projectIds,
            sharing.Mode == SharingMode.Promote ? ShareExtractRequest.PromoteMode : ShareExtractRequest.ProposeMode,
            sharing.Limit, sharing.IncludeTtlRows ?? false, sharing.AutoPromote ?? false, sharing.Confirm ?? false);
        var canonicalIds = new List<string>(projectIds.Length);
        foreach (var projectId in projectIds)
        {
            canonicalIds.Add(await gate.RequireAsync(projectId,
                request.Promotes ? AccessRequirement.Write : AccessRequirement.Read, SharingOperation, cancellationToken));
        }

        request = request with { ProjectIds = [.. canonicalIds.Distinct(StringComparer.Ordinal)] };
        var outcome = await shareExtract.RunAsync(request, cancellationToken);
        return await gate.WrapAsync(request.MetaProjectId, new MaintenanceResult(MemorySharing: outcome), cancellationToken);
    }

    private async Task<ApiEnvelope<MaintenanceResult>> SyncAsync(string? projectId, CancellationToken cancellationToken)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.TriggerMaintenance, cancellationToken);
        var syncSettings = await syncFactory.ReadOptionsAsync(cancellationToken);
        var outcome = await sync.MemorySyncAsync(canonical, syncSettings.ObjectKey, cancellationToken);
        var result = new MaintenanceResult(CloudSync: new SyncToolResult(outcome.Sent, outcome.Received, outcome.Reindexed));
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }

    private static string ActionName(MaintenanceAction action) =>
        action switch
        {
            MaintenanceAction.MemorySharing => "memory_sharing",
            MaintenanceAction.CloudSync => "cloud_sync",
            _ => "memory_cleanup"
        };

    /// <summary>The memory_sharing parameters, so the foreign-parameter check and the job read one set.</summary>
    private readonly record struct SharingParameters(
        string[]? ProjectIds,
        SharingMode? Mode,
        int? Limit,
        bool? IncludeTtlRows,
        bool? AutoPromote,
        bool? Confirm)
    {
        public IEnumerable<string> Named()
        {
            var given = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["projectIds"] = ProjectIds is not null,
                ["mode"] = Mode is not null,
                ["limit"] = Limit is not null,
                ["includeTtlRows"] = IncludeTtlRows is not null,
                ["autoPromote"] = AutoPromote is not null,
                ["confirm"] = Confirm is not null
            };
            return given.Where(p => p.Value).Select(p => p.Key);
        }
    }

    /// <summary>One action's result; only the member for the requested action is present.</summary>
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record MaintenanceResult(
        [property: Description("Present for action=memory_cleanup.")]
        SweepResult? MemoryCleanup = null,
        [property: Description("Present for action=memory_sharing.")]
        ShareExtractResult? MemorySharing = null,
        [property: Description("Present for action=cloud_sync.")]
        SyncToolResult? CloudSync = null);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record SweepResult(
        [property: Description("Entries that meet the sweep rule: rating below the threshold and TTL passed.")]
        IReadOnlyList<SweepCandidate> Candidates,
        [property: Description("Hashes deleted by this call; empty on a dry run.")]
        IReadOnlyList<string> Deleted);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record SyncToolResult(
        [property: Description("Rows pushed to the cloud copy.")]
        int Sent,
        [property: Description("Rows pulled from the cloud copy.")]
        int Received,
        [property: Description("Pulled rows re-indexed locally.")]
        int Reindexed);
}
