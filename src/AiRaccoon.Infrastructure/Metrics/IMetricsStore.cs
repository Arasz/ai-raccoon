using AiRaccoon.Core.Metrics;

namespace AiRaccoon.Infrastructure.Metrics;

/// <summary>Persists a batch of measurements to the bank's `metrics` table.</summary>
public interface IMetricsStore
{
    /// <summary>
    ///     Writes as much of <paramref name="measurements" /> as it can, one committed chunk at a
    ///     time, so a failure never costs the chunks that already committed.
    /// </summary>
    /// <returns>
    ///     Rows committed, the prefix of the batch the save finished with, and the failure that stopped it
    ///     (null when the whole batch landed).
    /// </returns>
    Task<MetricsSaveResult> SaveBatchAsync(IReadOnlyList<Measurement> measurements, CancellationToken cancellationToken = default);
}

/// <summary>
///     One save call's outcome. <paramref name="Committed" /> counts rows written; <paramref name="Consumed" />
///     counts the entries at the front of the offered batch the store is finished with — committed rows
///     plus the rows the save-time allowlist rejected on the way. The two differ by those rejections, so
///     a caller that resumes the batch must skip <paramref name="Consumed" />: skipping
///     <paramref name="Committed" /> restarts inside the rejected run and re-inserts rows that already
///     landed, and <c>metrics</c> has no unique key to refuse them.
/// </summary>
public readonly record struct MetricsSaveResult(int Committed, int Consumed, Exception? Failure);
