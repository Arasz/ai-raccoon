using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Core.Observability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Logging;

/// <summary>
///     The only component that writes log rows (ADR-0156 (d)). It never drains while the store is
///     unavailable — a failing pass that has already drained consumes the entries and loses them, and
///     the startup failures are the ones worth keeping. A pass is bounded by
///     <see cref="LogConfigKeys.PassRowCap" /> and <see cref="LogConfigKeys.PassDeadlineSeconds" />; a
///     store failure is caught, counted on stderr and in the measurement buffer (never through the
///     store that failed) and never re-queued.
/// </summary>
public sealed partial class LogFlusher(
    ILogBuffer buffer,
    ILogStore store,
    ISettingsStore settings,
    LogLevelFloor minimumLevel,
    TimeProvider timeProvider,
    IOperationTelemetry telemetry,
    IMeasurementRecorder recorder,
    ILogger<LogFlusher> logger)
    : BackgroundService
{
    /// <summary>Span name and `operation` tag of one flush pass.</summary>
    internal const string OperationName = "logs.flush";

    /// <summary>Wall-clock budget for one pass, drain and write together.</summary>
    internal static readonly TimeSpan PassDeadline = TimeSpan.FromSeconds(LogConfigKeys.PassDeadlineSeconds);

    /// <summary>Caps the shutdown-time final flush so a slow or hanging store can never hang shutdown.</summary>
    internal static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private static readonly LogLevel FallbackMinimumLevel = LogLevel.Warning;

    private long _droppedRows;

    /// <summary>Where a loss is reported; stderr in the product, a StringWriter in tests.</summary>
    internal TextWriter StandardError { get; init; } = Console.Error;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ApplyBufferCapacitySafeAsync(stoppingToken);

        using var timer = new PeriodicTimer(await ReadFlushIntervalSafeAsync(stoppingToken), timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await FlushOnceAsync(stoppingToken);
            timer.Period = await ReadFlushIntervalSafeAsync(stoppingToken);
        }
    }

    /// <summary>
    ///     Drains and flushes whatever is still queued before the host stops. Bounded by
    ///     <see cref="ShutdownFlushTimeout" /> on the timer's own <see cref="TimeProvider" />, and what
    ///     the pass drained but could not write is counted, never silently lost.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(ShutdownFlushTimeout, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await FlushOnceAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            // The final pass counts its own abandonment; cancellation here is the bound doing its job.
        }
        catch (Exception ex)
        {
            Log.ShutdownFlushFailed(logger, ex);
        }

        await base.StopAsync(cancellationToken);
    }

    /// <summary>One flush pass. Test seam: the periodic loop and shutdown both go through it.</summary>
    internal async Task FlushOnceAsync(CancellationToken cancellationToken)
    {
        using var pass = telemetry.Begin(OperationName);
        await RefreshMinimumLevelSafeAsync(cancellationToken);

        using var deadlineCts = new CancellationTokenSource(PassDeadline, timeProvider);
        using var passCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCts.Token);

        if (!await IsStoreAvailableSafeAsync(passCts.Token))
        {
            // Nothing was drained: the entries are still in the pump, so nothing is lost and nothing
            // needs counting. Draining first is the defect this gate exists to prevent.
            Log.StoreUnavailable(logger);
            pass.Succeeded();
            return;
        }

        var batch = buffer.DrainUpTo(LogConfigKeys.PassRowCap);
        if (batch.Count == 0)
        {
            pass.Succeeded();
            return;
        }

        pass.NoteWork();
        pass.RecordRows(batch.Count);

        try
        {
            var snapshotId = await store.GetOrCreateSnapshotAsync(passCts.Token);
            await store.SaveBatchAsync([.. batch.Select(entry => entry with { SnapshotId = snapshotId })],
                passCts.Token);
            pass.Succeeded();
        }
        catch (Exception ex)
        {
            // Every store failure — including the pass deadline firing mid-write — is caught and
            // counted here. The rows are dropped, not re-queued: a re-queue into a full pump is how a
            // sink becomes a leak.
            CountDropped(batch.Count, ex);
            pass.Failed(ex);
        }
    }

    private async Task<bool> IsStoreAvailableSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await store.IsAvailableAsync(cancellationToken);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    ///     Reports a loss where the failing store cannot swallow it: stderr and the measurement buffer,
    ///     which the metrics flusher writes to a different table on its own pass.
    /// </summary>
    private void CountDropped(int rows, Exception exception)
    {
        // One number for every row the sink lost: this write's failures plus whatever the pump itself
        // refused at its cap, which the pump counted on its own.
        var total = Interlocked.Add(ref _droppedRows, rows) + buffer.DroppedCount;
        Log.FlushFailed(logger, exception, rows);
        StandardError.WriteLine(
            $"ai-raccoon: dropped {rows} log {(rows == 1 ? "entry" : "entries")} — the bank log sink write failed ({exception.GetType().Name}: {exception.Message}); {total} lost since start");
        try
        {
            recorder.Record(new Measurement(LogConfigKeys.DroppedMetricName, MeasurementKind.Counter, total,
                "count", timeProvider.GetUtcNow(), MetricsConfigKeys.SelfMetricsProjectId));
        }
        catch (Exception ex)
        {
            // Recording is best-effort diagnostics: the stderr line above is already the record of the loss.
            StandardError.WriteLine(
                $"ai-raccoon: the loss count could not be recorded in the measurement buffer ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private async Task RefreshMinimumLevelSafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var raw = await settings.GetSettingAsync(LogConfigKeys.MinimumLevelGlobal, cancellationToken);
            minimumLevel.Level = ParseLevel(LogConfigKeys.ParseMinimumLevel(raw));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            minimumLevel.Level = FallbackMinimumLevel;
            Log.MinimumLevelReadFailed(logger, ex);
        }
    }

    private static LogLevel ParseLevel(string name) =>
        Enum.TryParse<LogLevel>(name, ignoreCase: true, out var level) && Enum.IsDefined(level)
            ? level
            : FallbackMinimumLevel;

    private async Task ApplyBufferCapacitySafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var raw = await settings.GetSettingAsync(LogConfigKeys.BufferCapacityGlobal, cancellationToken);
            buffer.ApplyCapacity(LogConfigKeys.ParseBufferCapacity(raw));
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
            var raw = await settings.GetSettingAsync(LogConfigKeys.FlushIntervalSecondsGlobal, cancellationToken);
            return TimeSpan.FromSeconds(LogConfigKeys.ParseFlushIntervalSeconds(raw));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.SettingReadFailed(logger, ex);
            return TimeSpan.FromSeconds(LogConfigKeys.DefaultFlushIntervalSeconds);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 975, Level = LogLevel.Warning,
            Message = "Bank log flush failed for a batch of {Rows}; the rows are dropped, not retried")]
        public static partial void FlushFailed(ILogger logger, Exception exception, int rows);

        [LoggerMessage(EventId = 976, Level = LogLevel.Warning,
            Message = "Bank log minimum level could not be read; the sink falls back to Warning")]
        public static partial void MinimumLevelReadFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 977, Level = LogLevel.Debug,
            Message = "Bank log store is unavailable; the pass left the pump untouched")]
        public static partial void StoreUnavailable(ILogger logger);

        [LoggerMessage(EventId = 978, Level = LogLevel.Warning,
            Message = "Bank log setting read failed; falling back to the default")]
        public static partial void SettingReadFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 979, Level = LogLevel.Warning, Message = "Shutdown bank log flush failed")]
        public static partial void ShutdownFlushFailed(ILogger logger, Exception exception);
    }
}
