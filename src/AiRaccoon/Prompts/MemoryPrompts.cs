using AiRaccoon.Core.Setup;
using System.ComponentModel;
using ModelContextProtocol.Server;

namespace AiRaccoon.Prompts;

/// <summary>
///     Agent-facing rituals: the order to do things in, and the parts a tool schema cannot state.
///     Mechanics live in the tool descriptions, so a fact is written once.
/// </summary>
public sealed class MemoryPrompts
{
    [McpServerPrompt(Name = "memory-usage-guide")]
    [CommandDescription("How to use the {command} memory server: the search-first ritual, the usage loop, and where notes belong.")]
    public string MemoryUsageGuide(
        [Description("Optional project id to tailor the guide to.")]
        string? projectId = null)
    {
        var projectLine = string.IsNullOrWhiteSpace(projectId)
            ? "Pass the projectId of the project you are working in — every memory call is scoped to one project."
            : $"You are working in project '{projectId}' — pass projectId={projectId} on every memory call.";

        return $"""
                {projectLine}

                1. **Search memory first** — before web search, code search, or asking the user. Call query(projectId, sessionId, query, scope=all) with 2-3 formulations: the exact phrase, its keywords, then a plain-English restatement. sessionId is required and is how your searches are attributed.
                2. **Read the result, not only the hits.** Every hit carries a source path, so a decisive hit is evidence you can cite. A partial hit means one targeted external search for the missing piece. No hit means search externally, then write the finding back with add_memory, source path included, so the next lookup is answered from memory.
                3. **Report what you used.** record_usage(correlationId from the query's meta, used=[...], grade=1-5) is what makes the quality statistics real; without it the search-quality section stays empty.
                4. **Write facts, not chatter** — one entry per fact, source included. A plain write joins the project's committed memory; a write naming a workspaceId stays in that workspace's outbox until close_workspace folds it in.
                5. **Promote only what every project needs.** share_memory(hash) publishes one entry to the shared tier, which is curated and never swept; trigger_maintenance(action=memory_sharing) ranks candidates into the operator's review queue instead.
                6. **Mirror a directory instead of re-ingesting it.** Enable watching and its ingest scope once through the CLI, then add_watch(projectId, path); get_watch_status reports scanning → healthy.
                7. **A documents directory outside any repository is projectId=shared** — its documents join every project's default search, and labels and workspaces do not apply there.
                """;
    }

    [McpServerPrompt(Name = "workspace-consolidation-guide")]
    [Description("Ritual for finishing a workspace: review the outbox, promote durable facts, drop noise.")]
    public string WorkspaceConsolidationGuide(
        [Description("Optional workspace id being finished.")]
        string? workspaceId = null,
        [Description("Optional project id.")] string? projectId = null)
    {
        var workspaceLine = string.IsNullOrWhiteSpace(workspaceId)
            ? "Before declaring a task done, finish your workspace:"
            : $"Before declaring the task done, finish workspace '{workspaceId}':";

        return $"""
                {workspaceLine}
                1. Call get_workspace_status to list what the outbox holds.
                2. Keep the durable facts; they are what the next session cannot re-derive.
                3. Promote the keepers with close_workspace keep=[...] (or ["all"]), and anything every project needs with share_memory.
                4. Everything you do not keep is discarded with the workspace context.
                """;
    }
}
