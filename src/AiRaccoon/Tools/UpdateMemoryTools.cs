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
        "Sets or clears one memory entry's TTL and returns the TTL with the rating and sweep threshold that decide whether the entry can expire. "
        + "It does not edit content: an entry is addressed by its content hash, so to change the text call delete_memory, then add_memory. "
        + "Omitting ttlDays clears the TTL, so the entry never expires. "
        + "A TTL is necessary but not sufficient: trigger_maintenance with action=memory_cleanup deletes an entry only when its rating is also below the sweep threshold. "
        + "Fresh entries start at rating 0.5 against a default threshold of 0.3; canEverExpire=false means no amount of age expires the entry as things stand. "
        + "An entry with a TTL drops out of memory_sharing candidates unless includeTtlRows=true. "
        + "Only memory entries take a TTL: a file or code entry is refused as not-a-memory-entry, a hash this project does not own as unknown-hash. "
        + "Requires full access mode.")]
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
