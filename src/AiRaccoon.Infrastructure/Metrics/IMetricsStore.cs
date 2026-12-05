using AiRaccoon.Core.Metrics;

namespace AiRaccoon.Infrastructure.Metrics;

/// <summary>Persists a batch of measurements to the bank's `metrics` table.</summary>
public interface IMetricsStore
{
    /// <summary>
    ///     Writes as much of <paramref name="measurements" /> as it can, one committed chunk at a
    ///     time, so a failure never costs the chunks that already committed.
    /// </summary>
    /// <returns>Rows committed, and the failure that stopped the save (null when the whole batch landed).</returns>
    Task<MetricsSaveResult> SaveBatchAsync(IReadOnlyList<Measurement> measurements, CancellationToken cancellationToken = default);
}

/// <summary>One save call's outcome: how many rows committed before the failure, and the failure itself.</summary>
public readonly record struct MetricsSaveResult(int Committed, Exception? Failure);
