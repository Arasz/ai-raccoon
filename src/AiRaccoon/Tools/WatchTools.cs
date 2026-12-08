using System.ComponentModel;
using System.Runtime.InteropServices;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Setup;
using AiRaccoon.Core.Watch;
using JetBrains.Annotations;
using ModelContextProtocol.Server;

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tools over IWatchService, with no business logic.</summary>
public sealed class WatchTools(
    IWatchService watch,
    IToolGate gate)
{
    [McpServerTool(Name = ToolNames.AddWatch, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [CommandDescription(
        "Registers a file or directory to be mirrored into the project's memory. Pass projectId=shared explicitly for documents available to all projects in this bank; no ID minting or registration needed. Watching must be enabled and the path inside the scope allowlist — both configured via the CLI ('{command} settings watch enable' / 'settings ingest scope add'). No overlapping watches: a path already covered by an existing watch is refused (watch-overlap, naming the covering watch); registering a broader watch prunes every watch it contains (reported in `pruned`; already-ingested entries are kept and the broader watch re-scans them). An exact re-add of an already-watched path is a no-op (`absorbedBy` reports it). Returns immediately — the initial scan runs in the background (status reports scanning).")]
    public async Task<ApiEnvelope<WatchAddResult>> Add(
        [Description("The project id; use shared explicitly for documents shared across projects.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("Absolute path of the file or directory to watch.")]
        string path,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.AddWatch, cancellationToken);

        var outcome = await watch.AddAsync(canonical, path, cancellationToken);
        var envelope = await gate.WrapAsync(canonical,
            new WatchAddResult(canonical, path, outcome.Pruned, outcome.AbsorbedBy), cancellationToken);

        return envelope;
    }

    [McpServerTool(Name = ToolNames.GetWatchStatus, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description(
        "Lists the project's registered watches with their live state (scanning/healthy/retrying/stopped), last error, last sync, and the files the watch could not index: skippedCount plus up to 20 skipped entries (path, reason unsupported-type/binary/unparseable/failed). Empty list when none. Available in every access tier.")]
    public async Task<ApiEnvelope<WatchStatusResult>> Status(
        [Description("The project id.")] string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.GetWatchStatus, cancellationToken);

        var states = await watch.StatusAsync(canonical, cancellationToken);
        var envelope = await gate.WrapAsync(canonical, new WatchStatusResult(states), cancellationToken);
        return envelope;
    }

    [McpServerTool(Name = ToolNames.RemoveWatch, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description("Stops watching a path for the project and removes its registration; a non-existent watch is a no-op, reported as removed=false.")]
    public async Task<ApiEnvelope<WatchRemoveResult>> Remove(
        [Description("The project id.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("Absolute path of the watched file or directory.")]
        string path,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.RemoveWatch, cancellationToken);

        var removed = await watch.RemoveAsync(canonical, path, cancellationToken);
        var envelope = await gate.WrapAsync(canonical, new WatchRemoveResult(canonical, path, removed), cancellationToken);
        return envelope;
    }

    /// <summary>
    ///     Pruned and AbsorbedBy are additive. Pruned lists watches contained by this add (empty
    ///     when none). AbsorbedBy is set only for an exact-literal-path re-add, never with a
    ///     non-empty Pruned.
    /// </summary>
    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record WatchAddResult(
        [property: Description("Project id that owns the watch.")]
        string ProjectId,
        [property: Description("Path registered by this call.")]
        string Path,
        [property: Description("Paths of narrower watches removed by this registration.")]
        IReadOnlyList<string> Pruned,
        [property: Description("Existing watch that absorbed an exact re-add, when present.")]
        string? AbsorbedBy);

    public sealed record WatchStatusResult(
        [property: Description("Registered watches and their live status.")]
        IReadOnlyList<WatchStatus> Watches);

    public sealed record WatchRemoveResult(
        [property: Description("Project id that owned the watch.")]
        string ProjectId,
        [property: Description("Path passed to the removal call.")]
        string Path,
        [property: Description("True when a watch registration was removed.")]
        bool Removed);
}
