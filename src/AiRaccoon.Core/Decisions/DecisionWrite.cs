using System.ComponentModel;

namespace AiRaccoon.Core.Decisions;

/// <summary>Task and retry provenance for one committed decision command.</summary>
public sealed record DecisionWrite
{
    public DecisionWrite(string taskId, string sessionId, string requestId, string? actor = null)
    {
        DecisionText.Identifier(taskId, nameof(taskId));
        DecisionText.Identifier(sessionId, nameof(sessionId));
        DecisionText.Identifier(requestId, nameof(requestId));
        if (actor is not null)
        {
            DecisionText.Identifier(actor, nameof(actor));
        }

        TaskId = taskId;
        SessionId = sessionId;
        RequestId = requestId;
        Actor = actor ?? sessionId;
    }

    public string TaskId { get; }
    public string SessionId { get; }
    public string RequestId { get; }
    public string Actor { get; }
}

public sealed record DecisionResult<T>(
    [property: Description("Project id that owns this decision result.")] string ProjectId,
    [property: Description("Project revision at which this result was committed.")] long ProjectRevision,
    [property: Description("Result of the decision operation.")] T Value,
    [property: Description("True when the server replayed an earlier result for this request id.")] bool Replayed = false);

public sealed record DecisionDetails(DecisionRecord Record, IReadOnlyList<DecisionVersion> Versions, int SelectedVersion = 0);

public sealed record DecisionSupersession(
    [property: Description("The new decision version that replaces the prior version.")] DecisionVersion Replacement,
    [property: Description("The prior decision version being replaced.")] DecisionVersion Replaced,
    [property: Description("Relationship edge that records the supersession.")] DecisionEdge Edge);

/// <summary>A decision command refusal with a stable machine-readable kind.</summary>
public sealed class DecisionException(string kind, string message, int? currentVersion = null, long? currentProjectRevision = null) : Exception(message)
{
    public string Kind { get; } = kind;
    public int? CurrentVersion { get; } = currentVersion;
    public long? CurrentProjectRevision { get; } = currentProjectRevision;
}
