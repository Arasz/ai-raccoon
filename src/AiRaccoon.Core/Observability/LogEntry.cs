namespace AiRaccoon.Core.Observability;

/// <summary>
///     One stored log record, including its level, trace data, and settings snapshot.
/// </summary>
public sealed record LogEntry(
    DateTimeOffset RecordedAt,
    string Level,
    int EventId,
    string Category,
    string Message,
    string? ExceptionType = null,
    string? ExceptionText = null,
    string? ProjectId = null,
    string? TraceId = null,
    string? SpanId = null,
    string? AppVersion = null,
    long? SnapshotId = null);
