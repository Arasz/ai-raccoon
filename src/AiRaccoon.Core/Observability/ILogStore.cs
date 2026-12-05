namespace AiRaccoon.Core.Observability;

/// <summary>
///     The bank side of the log sink (ADR-0156 (b)), mirroring <c>IMetricsStore</c>: one batch write,
///     one write-once settings snapshot, and an availability probe the flusher gates its drain on.
/// </summary>
public interface ILogStore
{
    /// <summary>
    ///     Whether the bank is open and writable right now. A flusher must not drain its buffer until
    ///     this says yes: draining a failing pass consumes the entries and loses them.
    /// </summary>
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     The id of the snapshot of the settings currently in force, inserting it when this state has
    ///     not been captured before. Never <c>last_insert_rowid()</c> — that is stale on the conflict path.
    /// </summary>
    Task<long> GetOrCreateSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Persists a batch of log rows, stamping each one with the snapshot id it resolves.</summary>
    Task SaveBatchAsync(IReadOnlyList<LogEntry> entries, CancellationToken cancellationToken = default);
}
