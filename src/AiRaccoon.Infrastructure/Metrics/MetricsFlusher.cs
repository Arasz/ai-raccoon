using System.Diagnostics;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Core.Observability;
using AiRaccoon.Infrastructure.Maintenance;
using AiRaccoon.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Metrics;

/// <summary>
///     Fixed-interval background flusher (docs/plans/2026-08-15-performance-metrics-implementation.md,
///     WP3): on every tick, drains the buffer and batch-writes it. Only when that batch was
///     non-empty, it also records its own flush duration, batch size, cumulative drop count, the
///     buffer's live fill and the cumulative abandoned-row count directly to the store (F7 owner
///     ruling: no self-metrics for an empty run) — never through the buffer, so it cannot recurse by
///     construction. A pass is bounded by <see cref="PassDeadline" /> as well as the buffer's own row
///     bound, and a transient BUSY/LOCKED failure is retried on the store's committed prefix only
///     (ADR-0156 (a)), never on the whole batch.
/// </summary>
public sealed partial class MetricsFlusher(
    IMeasurementBuffer buffer,
    IMetricsStore store,
    ISettingsStore settings,
    TimeProvider timeProvider,
    IOperationTelemetry telemetry,
    ILogger<MetricsFlusher> logger)
    : BackgroundService
{
    /// <summary>Span name and `operation` tag of one flush pass.</summary>
    internal const string OperationName = "metrics.flush";

    /// <summary>Attempts, at most: the first counts as an attempt too, so this is the retry ceiling, not a retry count.</summary>
    internal const int MaxSaveAttempts = 3;

    /// <summary>
    ///     ADR-0156 (a): a pass's wall-clock bound. Without it, 200 chunk transactions each waiting
    ///     out the 5 s busy timeout would hold a pass for many multiples of the flush interval.
    /// </summary>
    internal static readonly TimeSpan PassDeadline = TimeSpan.FromSeconds(8);

    /// <summary>Caps the shutdown-time final flush so a slow or hanging store can never hang shutdown.</summary>
    internal static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Short and bounded — a convoy on the write lock clears in milliseconds, not seconds; TimeProvider-driven so tests never wait on the real clock.</summary>
    private static readonly TimeSpan SaveRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Rows drained but not written, cumulative; reported on the next pass whose save succeeded.</summary>
    private long _abandonedCount;

    /// <summary>Rows drained but never written, cumulative — the figure <c>metrics.abandoned</c> carries. Test seam.</summary>
    internal long AbandonedCount => Interlocked.Read(ref _abandonedCount);

    /// <summary>Completed after each flush pass (batch write + self-metrics write); test seam.</summary>
    internal TickSignal Flushes { get; } = new();

    /// <summary>Completed once the periodic timer is armed; test seam.</summary>
    internal TickSignal TimerArmed { get; } = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ApplyBufferCapacitySafeAsync(stoppingToken);

        using var timer = new PeriodicTimer(await ReadFlushIntervalSafeAsync(stoppingToken),
            timeProvider);
        TimerArmed.Increment();
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await FlushOnceAsync(stoppingToken);
            timer.Period = await ReadFlushIntervalSafeAsync(stoppingToken);
        }
    }

    /// <summary>
    ///     Drains and flushes whatever is still buffered before the host stops — without this, a
    ///     session that only ever enqueues (never lives to the next periodic tick) writes zero rows.
    ///     Bounded by <see cref="ShutdownFlushTimeout" />, on <paramref name="cancellationToken" /> and
    ///     the timer's own <see cref="TimeProvider" />, so a slow or hanging store cannot hang shutdown.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(ShutdownFlushTimeout, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await FlushOnceAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Log.ShutdownFlushTimedOut(logger);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host's own shutdown token fired, not our timeout: nothing more to log.
        }
        catch (Exception ex)
        {
            Log.ShutdownFlushFailed(logger, ex);
        }

        await base.StopAsync(cancellationToken);
    }

    /// <summary>One flush pass: drain the buffer, batch-write it, then record self-metrics directly. Test seam.</summary>
    internal async Task FlushOnceAsync(CancellationToken cancellationToken)
    {
        using var pass = telemetry.Begin(OperationName);
        var start = timeProvider.GetTimestamp();
        var fillAtDrain = buffer.QueuedCount;
        var batch = buffer.DrainAll();

        if (batch.Count > 0)
        {
            // A flush that persisted buffered measurements is always worth reading, unlike an
            // idle one (WP13 span-volume fix, SweepHostedService's precedent): NoteWork only
            // fires here, never unconditionally. At this service's cadence (default 30s) —
            // far more frequent than BankMaintenanceHostedService's hourly-or-slower pass —
            // spanning every idle tick would flood span storage for no reason.
            pass.NoteWork();
        }

        using var deadline = new CancellationTokenSource(PassDeadline, timeProvider);
        using var passToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var (batchFailure, consumed) = await TrySaveBatchAsync(batch, passToken.Token, cancellationToken);

        // Rows drained but not written leave the buffer without moving DroppedCount, so they are
        // counted here, and the value reported is read after the add: the pass that lost the rows is
        // the pass that reports them, and the counter still carries them into every later pass
        // (ADR-0156 (a)/(d)).
        var unwritten = batch.Count - consumed;
        if (batchFailure is not null && unwritten > 0)
        {
            Interlocked.Add(ref _abandonedCount, unwritten);
        }

        var abandonedSoFar = Interlocked.Read(ref _abandonedCount);

        // F7 (owner ruling): self-metrics are worth a row under exactly the condition NoteWork()
        // already uses above — an empty run gets no self-metrics either, not just no span. A pass the
        // host cancelled writes none at all: the bank is going away with the process, and an
        // intentional shutdown is not a self-instrumentation failure worth a warning about. The
        // abandoned count still stands in the field the next pass reports from.
        var selfMetricsFailure = batch.Count > 0 && !cancellationToken.IsCancellationRequested
            ? await RecordSelfMetricsAsync(start, batch.Count, fillAtDrain, abandonedSoFar, cancellationToken)
            : null;
        Flushes.Increment();

        var failure = batchFailure ?? selfMetricsFailure;
        if (failure is not null)
        {
            pass.Failed(failure);
        }
        else
        {
            pass.Succeeded();
        }
    }

    /// <summary>
    ///     Retries a transient BUSY/LOCKED failure on what the store has consumed, never on what it
    ///     committed: the two differ by the rows the save-time allowlist rejected, so skipping the
    ///     committed count alone re-offers rows a committed chunk already holds (ADR-0156 (a)).
    /// </summary>
    /// <returns>The failure (null on success) and how much of the batch the store is finished with.</returns>
    private async Task<(Exception? Failure, int Consumed)> TrySaveBatchAsync(
        IReadOnlyList<Measurement> batch, CancellationToken passToken, CancellationToken hostToken)
    {
        if (batch.Count == 0)
        {
            return (null, 0);
        }

        var consumed = 0;
        for (var attempt = 1; attempt <= MaxSaveAttempts; attempt++)
        {
            IReadOnlyList<Measurement> remainder = consumed == 0 ? batch : batch.Skip(consumed).ToArray();
            MetricsSaveResult result;
            try
            {
                result = await store.SaveBatchAsync(remainder, passToken);
            }
            catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // The pass deadline fired: the unwritten rows are abandoned, not retried forever.
                return (ex, consumed);
            }
            catch (Exception ex)
            {
                Log.FlushFailed(logger, ex, batch.Count - consumed);
                return (ex, consumed);
            }

            var failure = result.Failure;
            if (failure is OperationCanceledException && hostToken.IsCancellationRequested)
            {
                throw failure;
            }

            consumed += result.Consumed;
            if (failure is null)
            {
                return (null, consumed);
            }

            if (failure is SqliteException busy && busy.IsBankBusy() && attempt < MaxSaveAttempts)
            {
                // SQLITE_BUSY / SQLITE_LOCKED: the same write-lock convoy WP12 shortens elsewhere.
                // Retried silently — only the final failure (below) is worth a log line.
                if (passToken.IsCancellationRequested)
                {
                    return (failure, consumed);
                }

                try
                {
                    await Task.Delay(SaveRetryDelay, timeProvider, hostToken);
                }
                catch (OperationCanceledException ex)
                {
                    // Shutdown began inside the backoff. The rows the batch still owes are
                    // abandoned, and the pass that abandons them counts them: throwing out of here
                    // skips that count entirely (ADR-0156 (a)/(d)).
                    return (ex, consumed);
                }

                continue;
            }

            Log.FlushFailed(logger, failure, batch.Count - consumed);
            return (failure, consumed);
        }

        // Unreachable: MaxSaveAttempts >= 1 guarantees the loop above always returns on its final
        // iteration (the BUSY/LOCKED retry branch is unreachable there).
        throw new UnreachableException();
    }

    /// <summary>
    ///     Written directly to the store — never through <see cref="IMeasurementBuffer" /> or
    ///     <see cref="IMeasurementRecorder" /> — so a flush cannot recurse into itself, and self-metrics
    ///     land even when the buffer is at capacity (AC5).
    /// </summary>
    private async Task<Exception?> RecordSelfMetricsAsync(long start, int batchSize, long fillAtDrain, long abandoned,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var durationMs = timeProvider.GetElapsedTime(start).TotalMilliseconds;
        const string selfMetricsProjectId = MetricsConfigKeys.SelfMetricsProjectId;
        Measurement[] selfMetrics =
        [
            new("metrics.flush.duration_ms", MeasurementKind.Histogram, durationMs, "ms", now, selfMetricsProjectId),
            new("metrics.flush.batch_size", MeasurementKind.Gauge, batchSize, "count", now, selfMetricsProjectId),
            new("metrics.dropped", MeasurementKind.Counter, buffer.DroppedCount, "count", now, selfMetricsProjectId),
            new(MetricsConfigKeys.BufferFillMetricName, MeasurementKind.Gauge, fillAtDrain, "count", now,
                selfMetricsProjectId),
            new(MetricsConfigKeys.AbandonedMetricName, MeasurementKind.Counter, abandoned, "count", now,
                selfMetricsProjectId)
        ];

        try
        {
            var result = await store.SaveBatchAsync(selfMetrics, cancellationToken);
            if (result.Failure is null)
            {
                return null;
            }

            Log.SelfMetricsWriteFailed(logger, result.Failure);
            return result.Failure;
        }
        catch (OperationCanceledException ex)
        {
            // A deadline- or shutdown-cancelled self-metrics write is a failed pass, not a crash:
            // the batch path above already rethrows on host shutdown.
            Log.SelfMetricsWriteFailed(logger, ex);
            return ex;
        }
        catch (Exception ex)
        {
            Log.SelfMetricsWriteFailed(logger, ex);
            return ex;
        }
    }

    private async Task ApplyBufferCapacitySafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var raw = await settings.GetSettingAsync(MetricsConfigKeys.BufferCapacityGlobal, cancellationToken);
            buffer.ApplyCapacity(MetricsConfigKeys.ParseBufferCapacity(raw));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.SettingReadFailed(logger, ex);
        }
    }

    private async Task<TimeSpan> ReadFlushIntervalSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var raw = await settings.GetSettingAsync(MetricsConfigKeys.FlushIntervalSecondsGlobal, cancellationToken);
            return TimeSpan.FromSeconds(MetricsConfigKeys.ParseFlushIntervalSeconds(raw));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.SettingReadFailed(logger, ex);
            return TimeSpan.FromSeconds(MetricsConfigKeys.DefaultFlushIntervalSeconds);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 970, Level = LogLevel.Warning,
            Message = "Metrics flush failed for {UnwrittenRows} unwritten row(s); those rows are counted in metrics.abandoned and not retried again")]
        public static partial void FlushFailed(ILogger logger, Exception exception, int unwrittenRows);

        [LoggerMessage(EventId = 971, Level = LogLevel.Warning, Message = "Metrics self-instrumentation write failed")]
        public static partial void SelfMetricsWriteFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 972, Level = LogLevel.Warning,
            Message = "Metrics setting read failed; falling back to the default")]
        public static partial void SettingReadFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 973, Level = LogLevel.Warning,
            Message = "Shutdown metrics flush timed out; some buffered measurements from this session may be lost")]
        public static partial void ShutdownFlushTimedOut(ILogger logger);

        [LoggerMessage(EventId = 974, Level = LogLevel.Warning, Message = "Shutdown metrics flush failed")]
        public static partial void ShutdownFlushFailed(ILogger logger, Exception exception);
    }
}
