using System.ComponentModel;
using System.Text.Json.Serialization;

namespace AiRaccoon.Core.Decisions;

public sealed record DecisionSearchHit(string DecisionId, double Rank);

public sealed record DecisionNode(
    [property: Description("Unique id of the decision.")] string DecisionId,
    [property: Description("Human-readable title of the decision.")] string Title,
    [property: Description("Current lifecycle status of the decision.")] DecisionStatus Status,
    [property: Description("Newest version number of the decision.")] int CurrentVersion,
    [property: Description("True when this node is included only as a boundary reference.")] bool Boundary = false);

public sealed record DecisionTouch(string TaskId, string Reason, int? Version = null, string? EdgeId = null);

public sealed record ExportedDecision(DecisionRecord Record, IReadOnlyList<DecisionVersion> Versions, IReadOnlyList<DecisionTouch> Touches);

public sealed record DecisionExportCounts(int Tasks, int Decisions, int Versions, int Edges, int BoundaryNodes, int Imports);

public sealed record DecisionExport(
    int SchemaVersion,
    DateTimeOffset ExportedAt,
    DecisionTaskSelector Selector,
    IReadOnlyList<string> SelectedTaskIds,
    IReadOnlyList<DecisionTask> Tasks,
    IReadOnlyList<ExportedDecision> Decisions,
    IReadOnlyList<DecisionEdge> Edges,
    IReadOnlyList<DecisionNode> BoundaryNodes,
    IReadOnlyList<DecisionTask> ReferencedTasks,
    IReadOnlyList<DecisionImport> ImportRecords,
    DecisionExportCounts Counts);

public sealed record DecisionMatch(
    [property: Description("Decision and its current status.")]
    DecisionNode Decision,
    [property: Description("Category of the decision.")]
    string Category,
    [property: Description("Outcome recorded for the decision.")]
    string Outcome,
    [property: Description("Reasoning recorded for the decision.")]
    string Reasoning,
    [property: Description("Evidence sources attached to the decision.")]
    IReadOnlyList<DecisionSource> Sources,
    [property: Description("Search rank of this decision, when available.")]
    double? Rank = null);

public sealed record DecisionQueryResult(
    [property: Description("Decisions that match the query and filters.")]
    IReadOnlyList<DecisionMatch> Decisions,
    [property: Description("Total number of matching decisions.")]
    int TotalMatched,
    [property: Description("True when more matching decisions remain.")]
    bool HasMore,
    [property: Description("Decision id to use as the next page cursor, when more results remain.")]
    string? NextAfterId,
    [property: Description("Search method used to find the decisions.")]
    string Method);

public sealed record DecisionQuery(
    string? Query = null,
    string? Category = null,
    IReadOnlyList<DecisionStatus>? Statuses = null,
    DecisionTaskSelector? Selector = null,
    int Limit = 20,
    string? AfterId = null);

[JsonConverter(typeof(DecisionEnumConverter<DecisionDirection>))]
public enum DecisionDirection
{
    Upstream,
    Downstream,
    Both
}

public sealed record DecisionGraphRequest(
    string DecisionId,
    DecisionDirection Direction = DecisionDirection.Upstream,
    int Depth = 2,
    int MaxNodes = 100,
    bool IncludeContext = false);

public sealed record DecisionGraph(
    [property: Description("Decision nodes in the graph.")]
    IReadOnlyList<DecisionNode> Nodes,
    [property: Description("Relationships between graph nodes.")]
    IReadOnlyList<DecisionEdge> Edges,
    [property: Description("True when the graph was cut at a node or edge limit.")]
    bool Truncated,
    [property: Description("Reasons the graph was truncated, when applicable.")]
    IReadOnlyList<string> Reasons,
    [property: Description("Number of omitted nodes, when known.")]
    int? OmittedNodes,
    [property: Description("Number of omitted edges, when known.")]
    int? OmittedEdges);

/// <summary>One decision and the edges around it, read in one snapshot.</summary>
public sealed record DecisionDetailsWithGraph(DecisionDetails Details, DecisionGraph Graph);

public sealed record DecisionPreviewOptions(
    DecisionTaskSelector? Selector = null,
    int MaxDecisions = 20,
    int MaxEdges = 30,
    int MaxChars = 12000);

public sealed record DecisionPreviewCounts(int Tasks, int Decisions, int BoundaryNodes, int Edges);

public sealed record DecisionPreview(
    string Text,
    DecisionPreviewCounts Total,
    DecisionPreviewCounts Shown,
    DecisionPreviewCounts Omitted,
    int AbbreviatedFields);
