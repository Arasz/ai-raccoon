namespace AiRaccoon.Core.Observability;

/// <summary>
///     One warning-or-above log line as the sink stores it (ADR-0156 (b)). <see cref="Level" /> is the
///     stored value, not a framework enum, because the bank's column accepts exactly Warning, Error and
///     Critical; <see cref="SnapshotId" /> is stamped by the flusher at write time, so every row says
///     which settings state produced it.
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
