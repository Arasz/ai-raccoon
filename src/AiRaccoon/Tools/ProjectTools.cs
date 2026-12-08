using System.ComponentModel;
using AiRaccoon.Core.Projects;
using CommunityToolkit.Diagnostics;
using JetBrains.Annotations;
using ModelContextProtocol.Server;

// ReSharper disable ExplicitCallerInfoArgument

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tools over the project registry and directory: look an id up by name, or mint and register one (ADR-0089 decision 4).</summary>
public sealed class ProjectTools(
    IProjectRegistry registry,
    IProjectDirectory directory,
    IToolGate gate)
{
    private const string ProjectToolsInstructions =
        "This id is where the project's memory lives from now on — not a secret and not access "
        + "control, just which project's memory a call reaches. Store it (e.g. in a local file kept "
        + "out of memory) and pass it as projectId on every later call for this project; losing it "
        + "means the project's memory becomes unreachable, not deleted.";

    [McpServerTool(Name = ToolNames.SaveProjectIdToken, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description(
        "Why: mint a project id only when get_project_id finds none. How: call it once per project and keep the returned id. " +
        "Effect: a registered project id that every tool accepts.")]
    public async Task<ApiEnvelope<ProjectIdTokenResult>> Get(
        [Description("Optional label for the new project; not unique, never an id.")]
        string? name = null,
        CancellationToken cancellationToken = default)
    {
        await gate.RequireBankAvailableAsync(ToolNames.SaveProjectIdToken, cancellationToken);

        var projectId = Guid.CreateVersion7().ToString("D");
        await registry.RegisterAsync(projectId, name, cancellationToken);

        var result = new ProjectIdTokenResult(projectId, ProjectToolsInstructions);
        return await gate.WrapAsync(projectId, result, cancellationToken);
    }

    [McpServerTool(Name = ToolNames.GetProjectId, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.All)]
    [Description(
        "Why: resolve a repository name to its registered project id before minting one. How: matching is exact and " +
        "case-sensitive; no match means mint with save_project_id_token, several matches mean ask the caller. " +
        "Effect: the stored id, or a refusal listing the ambiguous ids.")]
    public async Task<ApiEnvelope<ProjectIdGetResult>> FindByName(
        [Description("The project's name, matched exactly and case-sensitively.")]
        string name,
        CancellationToken cancellationToken = default)
    {
        Guard.IsNotNullOrWhiteSpace(name);
        await gate.RequireBankAvailableAsync(ToolNames.GetProjectId, cancellationToken);

        var ids = await directory.FindByNameAsync(name, cancellationToken);
        var projectId = ProjectNameMatch.Single(name, ids);
        return await gate.WrapAsync(projectId, new ProjectIdGetResult(projectId), cancellationToken);
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record ProjectIdTokenResult(
        [property: Description("Newly registered project id to pass to later tool calls.")]
        string ProjectId,
        [property: Description("Instructions for storing and reusing the project id.")]
        string Instructions);

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record ProjectIdGetResult(
        [property: Description("Registered project id found under the exact name.")]
        string ProjectId);
}
