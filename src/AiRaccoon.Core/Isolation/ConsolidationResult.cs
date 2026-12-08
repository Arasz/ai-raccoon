namespace AiRaccoon.Core.Isolation;

/// <summary>Outcome of promoting a workspace's outbox into committed project memory (see docs/work/records/wip/features-agent-memory/spec-issue-1.md, FR-MEM-1.6).</summary>
public sealed record ConsolidationResult(int Promoted, int Discarded);
