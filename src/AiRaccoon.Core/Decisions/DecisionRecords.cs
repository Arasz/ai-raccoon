using System.ComponentModel;

namespace AiRaccoon.Core.Decisions;

public sealed record DecisionTask(
    [property: Description("Unique id of the task that groups its decisions.")] string TaskId,
    [property: Description("Human-readable title of the task.")] string Title,
    [property: Description("Server-assigned order of task registration.")] long RegisteredOrder,
    [property: Description("Time when the task was registered.")] DateTimeOffset RegisteredAt,
    [property: Description("Optional source reference for the task.")] string? SourceRef);

public sealed record DecisionRecord(
    [property: Description("Unique id of the decision.")] string DecisionId,
    [property: Description("Task that first recorded the decision.")] string OriginTaskId,
    [property: Description("Newest version number of the decision.")] int CurrentVersion,
    [property: Description("Time when the decision was first recorded.")] DateTimeOffset CreatedAt);

public sealed record DecisionVersion(
    [property: Description("Unique id of the decision.")]
    string DecisionId,
    [property: Description("Version number of this decision record.")]
    int Version,
    [property: Description("Task that recorded this version.")]
    string TaskId,
    [property: Description("Project revision at which this version was recorded.")]
    long ProjectRevision,
    [property: Description("Decision title, rationale, outcome, and evidence.")]
    DecisionContent Content,
    [property: Description("Current lifecycle status of this version.")]
    DecisionStatus Status,
    [property: Description("Time when this version was recorded.")]
    DateTimeOffset RecordedAt,
    [property: Description("Identity of the actor that recorded this version.")]
    string Actor,
    [property: Description("Session that recorded this version.")]
    string SessionId,
    [property: Description("Reason for changing the decision, when provided.")]
    string? ChangeReason);

public sealed record DecisionEdge(
    [property: Description("Unique id of the relationship between decisions.")]
    string EdgeId,
    [property: Description("Id of the source decision.")]
    string SourceId,
    [property: Description("Id of the target decision.")]
    string TargetId,
    [property: Description("Type of relationship between the decisions.")]
    DecisionEdgeKind Kind,
    [property: Description("Reason for the relationship.")]
    string Reason,
    [property: Description("Task that created the relationship.")]
    string TaskId,
    [property: Description("Project revision that created the relationship.")]
    long CreatedRevision,
    [property: Description("Time when the relationship was created.")]
    DateTimeOffset CreatedAt,
    [property: Description("Identity of the actor that created the relationship.")]
    string Actor,
    [property: Description("Session that created the relationship.")]
    string SessionId,
    [property: Description("Project revision that removed the relationship, when removed.")]
    long? RemovedRevision = null,
    [property: Description("Time when the relationship was removed, when removed.")]
    DateTimeOffset? RemovedAt = null,
    [property: Description("Task that removed the relationship, when removed.")]
    string? RemovalTaskId = null,
    [property: Description("Reason the relationship was removed, when removed.")]
    string? RemovalReason = null,
    [property: Description("Identity of the actor that removed the relationship, when removed.")]
    string? RemovalActor = null,
    [property: Description("Session that removed the relationship, when removed.")]
    string? RemovalSessionId = null);

public sealed record DecisionReceipt(string PayloadHash, string ResultJson, long CommittedRevision);

public sealed record DecisionImport(
    string SourceNamespace,
    string ExternalId,
    string? DecisionId,
    string TaskId,
    string SourceDigest,
    string RawPayload,
    string Mapping);
