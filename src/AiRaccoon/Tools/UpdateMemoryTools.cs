using System.ComponentModel;
using System.Runtime.InteropServices;
using AiRaccoon.Access;
using AiRaccoon.Core.Access;
using AiRaccoon.Core.Degradation;
using ModelContextProtocol.Server;

// ReSharper disable ExplicitCallerInfoArgument

namespace AiRaccoon.Tools;

/// <summary>Thin MCP tool over the per-entry TTL: the one field of a memory entry an agent may change in place.</summary>
public sealed class UpdateMemoryTools(IForgettingPolicyService knobs, IToolGate gate)
{
    [McpServerTool(Name = ToolNames.UpdateMemory, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [McpToolScope(ToolScope.Project)]
    [Description(
        "Why: give an entry an expiry. How: omitting ttlDays clears it; content is immutable, so replace it with delete_memory " +
        "then add_memory. Effect: a TTL that memory_cleanup honours only when the rating is also below the sweep threshold.")]
    public async Task<ApiEnvelope<TtlResult>> UpdateMemory(
        [Description(ToolText.ProjectId)] [Optional] [DefaultParameterValue("")]
        string projectId,
        [Description("The memory entry's content hash, as query or add_memory returned it.")]
        string hash,
        [Description("Days of age before the entry is sweepable, 1-36500. Omitted or null clears the TTL; 0 is refused.")]
        int? ttlDays = null,
        CancellationToken cancellationToken = default)
    {
        var canonical = await gate.RequireAsync(projectId, AccessRequirement.Destructive, ToolNames.UpdateMemory, cancellationToken);
        var result = await knobs.SetEntryTtlAsync(canonical, hash, ttlDays, cancellationToken);
        return await gate.WrapAsync(canonical, result, cancellationToken);
    }
}
