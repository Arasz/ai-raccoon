using AiRaccoon.Core.Setup;

namespace AiRaccoon.Tools;

/// <summary>What replaces a tool name 5.0.0 removed: a tool to call, or a CLI command to run.</summary>
/// <param name="Tool">The tool to call instead, or null when no tool replaces it.</param>
/// <param name="Instead">How to get the same result, in one clause.</param>
internal sealed record Replacement(string? Tool, string Instead);

/// <summary>The tool names 5.0.0 removed, each with what to do instead (ADR-0163).</summary>
internal static class RemovedToolNames
{
    internal const string RemovedInVersion = "5.0.0";

    internal static readonly IReadOnlyDictionary<string, Replacement> Map = new Dictionary<string, Replacement>(StringComparer.Ordinal)
    {
        ["discard_workspace"] = new(ToolNames.CloseWorkspace, "call 'close_workspace' with keep=[]"),
        ["delete_entry"] = new(ToolNames.DeleteMemory, "call 'delete_memory' with hash"),
        ["delete_context"] = new(ToolNames.DeleteMemory, "call 'delete_memory' with context"),
        ["ingest_file"] = new(ToolNames.Ingest, "call 'ingest' with the file path"),
        ["ingest_directory"] = new(ToolNames.Ingest, "call 'ingest' with the directory path"),
        ["get_store_statistics"] = new(ToolNames.GetStatistics, "call 'get_statistics' with section=store"),
        ["get_engine_statistics"] = new(ToolNames.GetStatistics, "call 'get_statistics' with section=engine"),
        ["get_quality_report"] = new(ToolNames.GetStatistics, "call 'get_statistics' with section=quality"),
        ["set_memory_usage_record"] = new(ToolNames.RecordUsage, "call 'record_usage' with used"),
        ["set_query_result_grade"] = new(ToolNames.RecordUsage, "call 'record_usage' with grade"),
        ["get_decision_graph"] = new(ToolNames.GetDecision, "call 'get_decision' with includeGraph=true"),
        ["export_decisions"] = new(null, $"run '{ToolName.Command} decisions export'"),
        ["preview_decisions"] = new(null, $"run '{ToolName.Command} decisions preview'"),
        ["get_memories_sharing_ranking"] = new(null, $"run '{ToolName.Command} share candidates list'"),
        ["delete_memory_from_ranking"] = new(null, $"run '{ToolName.Command} share candidates reject'"),
        ["embed_deferred_entries"] = new(null, "nothing to call: the background pending-embed job embeds deferred entries"),
        ["set_memory_ttl"] = new(ToolNames.UpdateMemory, "call 'update_memory' with hash and ttlDays"),
        ["trigger_memory_cleanup"] = new(ToolNames.TriggerMaintenance, "call 'trigger_maintenance' with action=memory_cleanup"),
        ["trigger_memory_sharing"] = new(ToolNames.TriggerMaintenance, "call 'trigger_maintenance' with action=memory_sharing"),
        ["sync_to_cloud"] = new(ToolNames.TriggerMaintenance, "call 'trigger_maintenance' with action=cloud_sync")
    };
}
