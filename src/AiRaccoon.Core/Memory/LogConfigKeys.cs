namespace AiRaccoon.Core.Memory;

/// <summary>
///     Settings keys and bounds for the bank log sink (ADR-0156 (c) and (d)): the pump's cap, the
///     sink's own floor, the retention windows and the bounds one flush pass may spend.
/// </summary>
public static class LogConfigKeys
{
    public const string BufferCapacityGlobal = "logs.buffer-capacity.global";

    /// <summary>
    ///     Sized for volume, not for symmetry with metrics: a log entry costs 2-6 KB, fifty times a
    ///     measurement, so a cap that is generous there is not one here.
    /// </summary>
    public const int DefaultBufferCapacity = 2_048;

    /// <summary>
    ///     Ceiling the CLI enforces on write, and the pump's fixed channel ceiling
    ///     (<see cref="EventPump.PumpTopic.Ceiling" />) — the effective cap can never exceed it.
    /// </summary>
    public const int MaxBufferCapacity = 16_384;

    /// <summary>The bank sink's own floor (ADR-0156 (c)); independent of the quiet-mode file log's level.</summary>
    public const string MinimumLevelGlobal = "logs.minimum-level.global";

    /// <summary>What an absent, blank or unreadable floor resolves to — Information is unrepresentable in the sink.</summary>
    public const string DefaultMinimumLevel = "Warning";

    public const string FlushIntervalSecondsGlobal = "logs.flush-interval-seconds.global";

    public const int DefaultFlushIntervalSeconds = 30;

    /// <summary>Best-effort window for `log_entries`; the roll-up's own window is <see cref="AggregateRetentionDays" />.</summary>
    public const int LiveRetentionDays = 14;

    public const int AggregateRetentionDays = 365;

    /// <summary>
    ///     Hard ceiling on live rows, enforced at admission and by the reaper (ADR-0156 (c)). At 2-6 KB
    ///     a row this bounds the live table near 100-300 MB; the 14-day window normally keeps far fewer.
    /// </summary>
    public const int MaxLiveRows = 50_000;

    /// <summary>The ceiling as an operator can move it; absent or unreadable resolves to <see cref="MaxLiveRows" />.</summary>
    public const string MaxRowsGlobal = "logs.max-rows.global";

    /// <summary>Rows one flush pass may take from the pump, so a storm cannot become one unbounded write.</summary>
    public const int PassRowCap = 2_000;

    /// <summary>
    ///     Wall-clock budget for one pass. Bounded because a chunk transaction may wait up to the 5 s
    ///     busy timeout, so a cap alone bounds the row count and not the time.
    /// </summary>
    public const int PassDeadlineSeconds = 8;

    /// <summary>
    ///     Rows the sink lost — to the pump's cap, to a failed write, or to shutdown. Recorded into the
    ///     measurement buffer, never written through the store that failed (ADR-0156 (d)).
    /// </summary>
    /// <summary>Prefix of every metric series the sink records (its settings keys live under the same "logs." namespace).</summary>
    public const string MetricPrefix = "logs.";

    /// <summary>Rows the sink lost — to the pump's cap, to a failed write, or to shutdown — under <see cref="MetricPrefix" />.</summary>
    public const string DroppedMetricName = $"{MetricPrefix}dropped";

    public static int ParseBufferCapacity(string? value) =>
        int.TryParse(value, out var capacity) && capacity > 0 ? capacity : DefaultBufferCapacity;

    /// <summary>The configured level's own name, or <see cref="DefaultMinimumLevel" /> when absent or blank.</summary>
    public static string ParseMinimumLevel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DefaultMinimumLevel : value.Trim();

    public static int ParseFlushIntervalSeconds(string? value) =>
        int.TryParse(value, out var seconds) && seconds > 0 ? seconds : DefaultFlushIntervalSeconds;

    /// <summary>The configured ceiling, or <see cref="MaxLiveRows" /> when it is absent, blank or not a positive count.</summary>
    public static int ParseMaxLiveRows(string? value) =>
        int.TryParse(value, out var rows) && rows > 0 ? rows : MaxLiveRows;
}
