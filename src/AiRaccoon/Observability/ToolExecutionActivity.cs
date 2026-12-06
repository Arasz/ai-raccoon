using System.Diagnostics;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Tools;

namespace AiRaccoon.Observability;

/// <summary>
///     One tool invocation's observability unit: starts an Activity, times the call, and records
///     the invocation metric and — when a recorder is given — a tool-level measurement on success
///     or error (docs/plans/2026-08-15-performance-metrics-implementation.md, WP8). Dispose the
///     activity to stop the trace.
/// </summary>
internal sealed class ToolExecutionActivity : IDisposable
{
    private const string ToolActivityTag = "tool";
    private const string ProjectIdActivityTag = "project_id";

    /// <summary>In-process only (never exported): the project ids the bank stores log rows under.</summary>
    internal const string BankProjectIdsProperty = "ai_raccoon.bank_project_ids";
    private const string ErrorTypeActivityTag = "error.type";
    private const string ResultActivityTag = "result";
    private const string ResultSuccess = "success";
    private const string ResultError = "error";
    private const string DurationUnit = "ms";
    private const string DispatchDelayMeasurementName = MetricsConfigKeys.McpDispatchDelayMetricName;

    private const string McpMethodNameActivityTag = "mcp.method.name";
    private const string GenAiToolNameActivityTag = "gen_ai.tool.name";
    private const string ToolsCallMethodName = "tools/call";

    private readonly Activity? _activity;
    private readonly string _bankProjectId;
    private readonly TimeSpan? _dispatchDelay;
    private readonly string _metricProjectId;
    private readonly ToolCallMetrics _metrics;
    private readonly IMeasurementRecorder? _recorder;
    private readonly Stopwatch _stopwatch;
    private readonly TimeProvider _timeProvider;
    private readonly string _toolName;
    private bool _recorded;

    /// <summary>
    ///     The span always tags <paramref name="projectId" />. The counter tags
    ///     <paramref name="metricProjectId" /> when given, or <paramref name="projectId" /> otherwise —
    ///     callers whose span id is unbounded (e.g. a joined composite) must pass a bounded value.
    ///     The bank measurement carries <paramref name="bankProjectId" /> when given, or
    ///     <paramref name="metricProjectId" /> ?? <paramref name="projectId" /> otherwise — the
    ///     telemetry filter passes the write-time-folded winner here, so the bank row correlates
    ///     with the canonical project while the span and counter keep the raw caller-sent id.
    ///     <paramref name="recorder" /> is best-effort (<see cref="IMeasurementRecorder" />'s own
    ///     contract): a null recorder — telemetry disabled, or a host that never registered one —
    ///     simply records nothing. <paramref name="timeProvider" /> stamps the recorded measurement's
    ///     RecordedAt, defaulting to the system clock like every other timed component here.
    /// </summary>
    public ToolExecutionActivity(ToolCallMetrics metrics, string toolName, string projectId, string? metricProjectId = null,
        IMeasurementRecorder? recorder = null, TimeProvider? timeProvider = null, string? bankProjectId = null,
        HttpContext? requestContext = null, IReadOnlyList<string>? bankProjectIds = null)
    {
        _metrics = metrics;
        _recorder = recorder;
        _toolName = toolName;
        _metricProjectId = metricProjectId ?? projectId;
        _bankProjectId = bankProjectId ?? metricProjectId ?? projectId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _dispatchDelay = ReadDispatchDelay(requestContext, _timeProvider);
        _activity = metrics.ActivitySource.StartActivity($"{ToolsCallMethodName} {toolName}");
        _activity?.SetTag(ToolActivityTag, toolName);
        _activity?.SetTag(ProjectIdActivityTag, projectId);
        _activity?.SetCustomProperty(BankProjectIdsProperty, bankProjectIds ?? [_bankProjectId]);
        _activity?.SetTag(McpMethodNameActivityTag, ToolsCallMethodName);
        _activity?.SetTag(GenAiToolNameActivityTag, toolName);
        _stopwatch = Stopwatch.StartNew();
    }

    public void Dispose()
    {
        _activity?.Dispose();
        _stopwatch.Stop();
        _stopwatch.Reset();
    }

    /// <summary>Records a successful invocation: counter + duration histogram, result=success.</summary>
    public void RecordInvocation()
    {
        if (_recorded)
        {
            return;
        }

        _recorded = true;
        _activity?.SetStatus(ActivityStatusCode.Ok);
        _activity?.SetTag(ResultActivityTag, ResultSuccess);
        _metrics.RecordInvocation(_toolName, _metricProjectId, _stopwatch.Elapsed, false);
        RecordMeasurement(_bankProjectId);
        RecordDispatchDelay(_bankProjectId);
    }

    /// <summary>
    ///     Marks the activity as failed and records the invocation with the exception's type name.
    ///     metricProjectId overrides the counter's project id — a refused call passes a bounded
    ///     sentinel so an unauthorised caller cannot mint one series per id it invents.
    /// </summary>
    internal void RecordError(Exception exception, string? metricProjectId = null)
    {
        if (_recorded)
        {
            return;
        }

        _recorded = true;
        var description = (exception as RefusedQueryException)?.RedactedMessage ?? exception.Message;
        _activity?.SetStatus(ActivityStatusCode.Error, description);
        _activity?.SetTag(ErrorTypeActivityTag, exception.GetType().Name);
        _activity?.SetTag(ResultActivityTag, ResultError);
        if (exception is RefusedQueryException)
        {
            // A refused query's text stays with its sender: same exception-event shape
            // (type/message/stacktrace), carrying the redacted diagnostic instead of the message.
            _activity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
            {
                ["exception.type"] = exception.GetType().FullName,
                ["exception.message"] = description,
                ["exception.stacktrace"] = exception.StackTrace ?? ""
            }));
        }
        else
        {
            _activity?.AddException(exception);
        }

        var boundedProjectId = metricProjectId ?? _metricProjectId;
        _metrics.RecordInvocation(_toolName, boundedProjectId, _stopwatch.Elapsed, true, exception.GetType().Name);
        RecordMeasurement(metricProjectId ?? _bankProjectId);
        RecordDispatchDelay(metricProjectId ?? _bankProjectId);
    }

    /// <summary>The tool-level measurement family (WP8) — no correlation id; that belongs to the search-phase family MemoryTools tags itself.</summary>
    private void RecordMeasurement(string projectId) =>
        _recorder?.Record(new Measurement(_toolName, MeasurementKind.Histogram, _stopwatch.Elapsed.TotalMilliseconds,
            DurationUnit, _timeProvider.GetUtcNow(), projectId));

    private void RecordDispatchDelay(string projectId)
    {
        if (_dispatchDelay is not { } delay)
        {
            return;
        }

        _metrics.RecordDispatchDelay(delay);
        _recorder?.Record(new Measurement(DispatchDelayMeasurementName, MeasurementKind.Histogram,
            delay.TotalMilliseconds, DurationUnit, _timeProvider.GetUtcNow(), projectId));
    }

    private static TimeSpan? ReadDispatchDelay(HttpContext? requestContext, TimeProvider timeProvider)
    {
        if (requestContext is null || !requestContext.Items.TryGetValue(OtlpNames.McpRequestStartTimestampKey, out var value) || value is not long timestamp)
        {
            return null;
        }

        var elapsed = timeProvider.GetElapsedTime(timestamp);
        return elapsed >= TimeSpan.Zero ? elapsed : null;
    }
}
