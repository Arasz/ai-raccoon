using System.ComponentModel;
using System.Runtime.InteropServices;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Memory;
using JetBrains.Annotations;
using ModelContextProtocol.Server;

// ReSharper disable ExplicitCallerInfoArgument

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tools over the shared-extraction pipeline — no business logic here (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §6.1).</summary>
public sealed class ShareTools(
    IMemoryStore store,
    IToolGate gate)
{
    [McpServerTool(Name = ToolNames.ShareMemory, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: publish one project entry to every project. How: pass the entry's hash; this promotes one entry only and " +
        "does not gate cloud sync. Effect: a copy in the shared, sweep-exempt tier.")]
    public async Task<ApiEnvelope<ShareResult>> Share(
        [Description("The project id.")] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The content hash to promote.")]
        string hash,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Write, ToolNames.ShareMemory, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);

        var entry = await store.ShareAsync(canonical, hash, cancellationToken);
        var result = new ShareResult(true, entry.Entry.Context);
        var envelope = await gate.WrapAsync(canonical, result, cancellationToken);
        return envelope;
    }

    [UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
    public sealed record ShareResult(
        [property: Description("True when the entry was promoted into shared memory.")]
        bool Shared,
        [property: Description("Shared context that contains the promoted entry.")]
        string Context);
}
