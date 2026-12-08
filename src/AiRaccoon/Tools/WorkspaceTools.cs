using System.ComponentModel;
using System.Runtime.InteropServices;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Isolation;
using AiRaccoon.Core.Memory;
using JetBrains.Annotations;
using ModelContextProtocol.Server;

// ReSharper disable ExplicitCallerInfoArgument

namespace AiRaccoon.Tools;

/// <summary>
///     Thin MCP tools over WorkspaceService — no business logic here (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §6.1).
///     The whole lifecycle is gated Write, not Destructive: a workspace is a sandbox the caller
///     created and never committed, and both terminal transitions are confined to it (ADR-0052).
/// </summary>
public sealed class WorkspaceTools(
    IWorkspaceService workspaces,
    IToolGate gate)
{
    [McpServerTool(Name = ToolNames.InitializeWorkspace, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: keep in-progress notes out of committed memory. How: write with the returned workspaceId while it is open. " +
        "Effect: a sandbox that only close_workspace folds into memory.")]
    public async Task<ApiEnvelope<WorkspaceBeginResult>> WorkspaceBegin(
        [Description("The project id.")] string? projectId = null,
        [Description("Provenance only: which agent is working in this workspace.")]
        string? agentId = null,
        [Description("Optional human-readable workspace name.")]
        string? name = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.InitializeWorkspace, cancellationToken);

        var workspace = await workspaces.BeginAsync(canonical, agentId, name, cancellationToken);
        var result = new WorkspaceBeginResult(workspace.Id, workspace.Context);
        var envelope = await gate.WrapAsync(canonical, result, cancellationToken);
        return envelope;
    }

    [McpServerTool(Name = ToolNames.GetWorkspaceStatus, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description("Why: see what a workspace has queued before closing it. How: pass its workspaceId. Effect: the outbox entries.")]
    public async Task<ApiEnvelope<WorkspaceStatusResult>> WorkspaceStatus(
        [Description("The project id.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The workspace id.")] string workspaceId,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Read, ToolNames.GetWorkspaceStatus, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);

        var outbox = await workspaces.GetStatusAsync(canonical, workspaceId, cancellationToken);
        var result = new WorkspaceStatusResult(outbox.Entries, outbox.Entries.Count,
            outbox.Workspace.AgentId, outbox.Workspace.Name);
        var envelope = await gate.WrapAsync(canonical, result, cancellationToken);
        return envelope;
    }

    [McpServerTool(Name = ToolNames.CloseWorkspace, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: finish a workspace sandbox. How: keep names the outbox hashes to promote, ['all'] for every one, [] to discard " +
        "all; an unknown or already closed workspace is refused. Effect: kept entries join committed memory, the rest are " +
        "removed, and the context closes.")]
    public async Task<ApiEnvelope<ConsolidationToolResult>> WorkspaceClose(
        [Description(ToolText.ProjectId)] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The workspace id from initialize_workspace.")] string workspaceId,
        [Description("Outbox hashes to promote, ['all'] to promote everything, or [] to discard the workspace.")]
        string[] keep,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.CloseWorkspace, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentNullException.ThrowIfNull(keep);

        var toolResult = keep.Length == 0
            ? new ConsolidationToolResult(0, await workspaces.DiscardAsync(canonical, workspaceId, cancellationToken))
            : ConsolidationToolResult.From(await workspaces.ConsolidateAsync(canonical, workspaceId, keep, cancellationToken));
        return await gate.WrapAsync(canonical, toolResult, cancellationToken);
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record WorkspaceBeginResult(
        [property: Description("Id of the new workspace sandbox.")] string WorkspaceId,
        [property: Description("Isolated context for the workspace outbox.")] string Context);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record WorkspaceStatusResult(
        [property: Description("Entries currently held in the workspace outbox.")]
        IReadOnlyList<MemoryEntry> Entries,
        [property: Description("Number of entries currently held in the outbox.")]
        int Count,
        [property: Description("Agent id recorded when the workspace began, when provided.")]
        string? AgentId,
        [property: Description("Human-readable name of the workspace, when provided.")]
        string? Name);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record ConsolidationToolResult(
        [property: Description("Outbox entries promoted into committed memory.")] int Promoted,
        [property: Description("Outbox entries removed without promotion.")] int Discarded)
    {
        internal static ConsolidationToolResult From(ConsolidationResult result) => new(result.Promoted, result.Discarded);
    }
}
