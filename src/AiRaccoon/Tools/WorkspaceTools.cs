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
///     Thin MCP tools over WorkspaceService — no business logic here (see docs/work/features-agent-memory/spec-issue-1.md §6.1).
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
        "Begins a workspace sandbox: returns a workspace_id whose context is isolated by design. While it is active, write with that workspace_id so notes stay in the outbox.")]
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
    [Description("Lists the entries currently in a workspace's outbox.")]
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
        "Finishes a workspace. A non-empty keep promotes those outbox hashes (or ['all']) into the project's committed memory and removes the rest; " +
        "an empty keep discards the whole outbox without promoting anything. Either way the workspace is closed and its context removed. " +
        "Returns {promoted, discarded}. An unknown or already closed workspace is refused with unknown-workspace.")]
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
