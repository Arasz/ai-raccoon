namespace AiRaccoon.Core.Memory;

/// <summary>Outcome of a deferred-embedding batch (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §4.1 embed_deferred_entries).</summary>
public sealed record EmbedPendingResult(int Processed, int Pending);
