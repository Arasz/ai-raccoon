using System.ComponentModel;

namespace AiRaccoon.Core.Metrics;

/// <summary>One raw `metrics` row, projected to what the report builder needs (no I/O here).</summary>
public readonly record struct MetricSample(string Name, double Value, DateTimeOffset RecordedAt);

/// <summary>One bucket of a tool's series: the point count and their average, or an empty bucket.</summary>
public sealed record PerformanceBucket(
    [property: Description("Start time of this bucket.")] DateTimeOffset Start,
    [property: Description("Number of measurements in this bucket.")] int Count,
    [property: Description("Average measurement in this bucket, when it has samples.")] double? Average);

/// <summary>
///     One tool's window-wide summary (via <see cref="Core.Metrics.Statistics" />) plus its bucketed
///     points. A tool with no samples in the window is still present, at count zero
///     (docs/plans/2026-08-15-performance-metrics-implementation.md, WP6 derived-inventory gate).
/// </summary>
public sealed record ToolPerformanceSeries(
    [property: Description("Tool name for this series.")]
    string Tool,
    [property: Description("Number of measurements in the requested window.")]
    int Count,
    [property: Description("50th percentile latency in the requested window, in milliseconds.")]
    double? P50,
    [property: Description("95th percentile latency in the requested window, in milliseconds.")]
    double? P95,
    [property: Description("99th percentile latency in the requested window, in milliseconds.")]
    double? P99,
    [property: Description("Minimum latency in the requested window, in milliseconds.")]
    double? Min,
    [property: Description("Maximum latency in the requested window, in milliseconds.")]
    double? Max,
    [property: Description("Measurements grouped into time buckets.")]
    IReadOnlyList<PerformanceBucket> Buckets);

/// <summary>The `get_engine_statistics` report: one series per tool on the derived inventory.</summary>
public sealed record PerformanceReport(
    [property: Description("Time when this report was generated.")]
    DateTimeOffset GeneratedAt,
    [property: Description("Time range covered by this report.")]
    TimeSpan Window,
    [property: Description("Duration of each measurement bucket.")]
    TimeSpan Bucket,
    [property: Description("Number of buckets in the report window.")]
    int BucketCount,
    [property: Description("Performance series for the registered tools and query phases.")]
    IReadOnlyList<ToolPerformanceSeries> Series);
