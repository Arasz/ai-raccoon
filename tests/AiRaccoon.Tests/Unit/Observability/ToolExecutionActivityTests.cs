using System.Diagnostics;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Infrastructure.Metrics;
using AiRaccoon.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Observability;

/// <summary>Pins the ToolExecutionActivity contract: activity tags, success/error metrics, and disposal.</summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
[Collection(ObservabilityCollection.Name)]
public class ToolExecutionActivityTests
{
    [Fact]
    public void RecordInvocation_RecordsDispatchDelayFromTheRequestStartTimestamp()
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var requestStart = timeProvider.GetTimestamp();
        var requestContext = new DefaultHttpContext();
        requestContext.Items[OtlpNames.McpRequestStartTimestampKey] = requestStart;
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var recorder = new RecordingRecorder();
        using var collector = new Microsoft.Extensions.Diagnostics.Metrics.Testing.MetricCollector<double>(
            metrics.Meter, "ai_raccoon.mcp.dispatch.delay");

        using (var activity = new ToolExecutionActivity(metrics, "query", "acme", recorder: recorder,
                   timeProvider: timeProvider, requestContext: requestContext))
        {
            activity.RecordInvocation();
        }

        var metric = collector.GetMeasurementSnapshot().ShouldHaveSingleItem();
        metric.Value.ShouldBeGreaterThan(1.0);
        metric.Tags.ShouldBeEmpty();
        var dispatch = recorder.Recorded.Single(m => m.Name == "mcp.dispatch.delay_ms");
        dispatch.ProjectId.ShouldBe("acme");
        dispatch.Value.ShouldBe(2000);
    }

    [Fact]
    public void RecordInvocation_DoesNotRecordDispatchDelayWithoutAspNetCoreParent()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var collector = new Microsoft.Extensions.Diagnostics.Metrics.Testing.MetricCollector<double>(
            metrics.Meter, "ai_raccoon.mcp.dispatch.delay");
        var recorder = new RecordingRecorder();

        using (var activity = new ToolExecutionActivity(metrics, "query", "acme", recorder: recorder))
        {
            activity.RecordInvocation();
        }

        collector.GetMeasurementSnapshot().ShouldBeEmpty();
        recorder.Recorded.ShouldHaveSingleItem().Name.ShouldBe("query");
    }

    [Fact]
    public void Ctor_StartsActivity_WithToolAndProjectIdTags()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var startedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = startedActivities.Add;
        listener.ActivityStopped = _ => { };
        ActivitySource.AddActivityListener(listener);

        using var activity = new ToolExecutionActivity(metrics, "add_memory", "acme");

        var started = startedActivities.ShouldHaveSingleItem();
        started.OperationName.ShouldBe("tools/call add_memory");
        started.Tags.Any(kv => kv.Key == "tool" && kv.Value?.ToString() == "add_memory").ShouldBeTrue();
        started.Tags.Any(kv => kv.Key == "project_id" && kv.Value?.ToString() == "acme").ShouldBeTrue();
    }

    [Fact]
    public void Ctor_TagsMcpMethodName_AndGenAiToolName()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var startedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = startedActivities.Add;
        listener.ActivityStopped = _ => { };
        ActivitySource.AddActivityListener(listener);

        using var activity = new ToolExecutionActivity(metrics, "query", "acme");

        var started = startedActivities.ShouldHaveSingleItem();
        started.Tags.Any(kv => kv.Key == "mcp.method.name" && kv.Value == "tools/call").ShouldBeTrue();
        started.Tags.Any(kv => kv.Key == "gen_ai.tool.name" && kv.Value == "query").ShouldBeTrue();
    }

    [Fact]
    public void RecordInvocation_ForwardsProjectIdToTheCounter()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var collector = new MetricCollector<long>(metrics.Meter, OtlpNames.ToolInvocations);

        using var activity = new ToolExecutionActivity(metrics, "add_memory", "jsaa");
        activity.RecordInvocation();

        var measurements = collector.GetMeasurementSnapshot();
        measurements.Count.ShouldBe(1);
        measurements[0].Tags["project_id"].ShouldBe("jsaa");
    }

    [Fact]
    public void RecordInvocation_EmitsSuccessMetric()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var invocationCollector = new MetricCollector<long>(metrics.Meter, OtlpNames.ToolInvocations);
        using var durationCollector = new MetricCollector<double>(metrics.Meter, OtlpNames.ToolDuration);
        var startedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = startedActivities.Add;
        listener.ActivityStopped = _ => { };
        ActivitySource.AddActivityListener(listener);

        using var activity = new ToolExecutionActivity(metrics, "get_store_statistics", "acme");

        activity.RecordInvocation();

        var invocations = invocationCollector.GetMeasurementSnapshot();
        invocations.Count.ShouldBe(1);
        invocations[0].Tags["tool"].ShouldBe("get_store_statistics");
        invocations[0].Tags["result"].ShouldBe("success");
        durationCollector.GetMeasurementSnapshot().Count.ShouldBe(1);

        // ADR-0002: error.type is absent on success (only set on the error path).
        var started = startedActivities.ShouldHaveSingleItem();
        started.Tags.Any(kv => kv.Key == "error.type").ShouldBeFalse();
    }

    [Fact]
    public void RecordError_EmitsErrorMetric_AndTagsActivity()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var invocationCollector = new MetricCollector<long>(metrics.Meter, OtlpNames.ToolInvocations);
        var stoppedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = _ => { };
        listener.ActivityStopped = stoppedActivities.Add;
        ActivitySource.AddActivityListener(listener);

        var ex = new InvalidOperationException("boom");
        using (var activity = new ToolExecutionActivity(metrics, "query", "acme"))
        {
            activity.RecordError(ex);
        }

        var invocations = invocationCollector.GetMeasurementSnapshot();
        invocations.Count.ShouldBe(1);
        invocations[0].Tags["result"].ShouldBe("error");
        invocations[0].Tags["error.type"].ShouldBe("InvalidOperationException");
        invocations[0].Tags["project_id"].ShouldBe("acme");

        var stopped = stoppedActivities.ShouldHaveSingleItem();
        stopped.Status.ShouldBe(ActivityStatusCode.Error);
        stopped.StatusDescription.ShouldBe("boom");
        stopped.Tags.Any(kv => kv.Key == "error.type" && kv.Value?.ToString() == "InvalidOperationException").ShouldBeTrue();
    }

    [Fact]
    public void RecordError_AddsExceptionEvent_WithStackTrace()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var stoppedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = _ => { };
        listener.ActivityStopped = stoppedActivities.Add;
        ActivitySource.AddActivityListener(listener);

        Exception thrown;
        try
        {
            throw new InvalidOperationException("boom");
        }
        catch (InvalidOperationException caught)
        {
            thrown = caught;
        }

        using (var activity = new ToolExecutionActivity(metrics, "query", "acme"))
        {
            activity.RecordError(thrown);
        }

        var stopped = stoppedActivities.ShouldHaveSingleItem();
        var exceptionEvent = stopped.Events.ShouldHaveSingleItem();
        exceptionEvent.Name.ShouldBe("exception");
        exceptionEvent.Tags.Any(t => t.Key == "exception.type" && t.Value?.ToString() == "System.InvalidOperationException").ShouldBeTrue();
        var stackTrace = exceptionEvent.Tags.SingleOrDefault(t => t.Key == "exception.stacktrace").Value?.ToString();
        stackTrace.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void RecordInvocation_SetsOkStatus_AndResultTag_OnTheActivity()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var startedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = startedActivities.Add;
        listener.ActivityStopped = _ => { };
        ActivitySource.AddActivityListener(listener);

        using var activity = new ToolExecutionActivity(metrics, "add_memory", "acme");
        activity.RecordInvocation();

        var started = startedActivities.ShouldHaveSingleItem();
        started.Status.ShouldBe(ActivityStatusCode.Ok);
        started.Tags.Any(kv => kv.Key == "result" && kv.Value?.ToString() == "success").ShouldBeTrue();
    }

    [Fact]
    public void RecordError_AddsResultErrorTag_OnTheActivity()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var stoppedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = _ => { };
        listener.ActivityStopped = stoppedActivities.Add;
        ActivitySource.AddActivityListener(listener);

        using (var activity = new ToolExecutionActivity(metrics, "query", "acme"))
        {
            activity.RecordError(new InvalidOperationException("boom"));
        }

        var stopped = stoppedActivities.ShouldHaveSingleItem();
        stopped.Tags.Any(kv => kv.Key == "result" && kv.Value?.ToString() == "error").ShouldBeTrue();
    }

    [Fact]
    public void Dispose_StopsTheActivity()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var stoppedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllData;
        listener.ActivityStarted = _ => { };
        listener.ActivityStopped = stoppedActivities.Add;
        ActivitySource.AddActivityListener(listener);

        using (new ToolExecutionActivity(metrics, "sync_to_cloud", "acme"))
        {
            stoppedActivities.Count.ShouldBe(0);
        }

        stoppedActivities.Count.ShouldBe(1);
    }

    /// <summary>WP8 AC1/AC2: the tool-level measurement carries the tool name and the bounded project id.</summary>
    [Fact]
    public void RecordInvocation_RecordsAMeasurement_WithToolNameAndProjectId()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "add_memory", "acme", recorder: recorder);
        activity.RecordInvocation();

        var measurement = recorder.Recorded.ShouldHaveSingleItem();
        measurement.Name.ShouldBe("add_memory");
        measurement.ProjectId.ShouldBe("acme");
    }

    /// <summary>
    ///     Finding 6: every other timed component records RecordedAt off an injected TimeProvider;
    ///     this one used DateTimeOffset.UtcNow, so a host on a fake clock writes rows a
    ///     TimeProvider-windowed report can never see them in.
    /// </summary>
    [Fact]
    public void RecordInvocation_StampsRecordedAt_FromTheInjectedTimeProvider()
    {
        var fixedNow = new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(fixedNow);
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "add_memory", "acme", recorder: recorder, timeProvider: time);
        activity.RecordInvocation();

        recorder.Recorded.ShouldHaveSingleItem().RecordedAt.ShouldBe(fixedNow);
    }

    /// <summary>
    ///     WP8 AC1: the measurement is a duration histogram in milliseconds — percentiles apply.
    ///     A Stopwatch elapsed value can never be negative, so ">= 0" would pass even if the
    ///     constructor never started the clock at all; sleeping past a real, non-zero duration
    ///     before recording is what actually demands the clock ran.
    /// </summary>
    [Fact]
    public void RecordInvocation_RecordsAHistogramMeasurement_InMilliseconds()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "get_store_statistics", "acme", recorder: recorder);
        Thread.Sleep(5);
        activity.RecordInvocation();

        var measurement = recorder.Recorded.ShouldHaveSingleItem();
        measurement.Kind.ShouldBe(MeasurementKind.Histogram);
        measurement.Unit.ShouldBe("ms");
        measurement.Value.ShouldBeGreaterThan(0);
    }

    /// <summary>WP8 AC3: a refused call still records, tagged with the bounded refused sentinel — never the caller's project id.</summary>
    [Fact]
    public void RecordError_RecordsAMeasurement_WithTheRefusedSentinel_WhenGiven()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "add_memory", "acme", recorder: recorder);
        activity.RecordError(new InvalidOperationException("boom"), ToolTelemetry.RefusedProjectId);

        var measurement = recorder.Recorded.ShouldHaveSingleItem();
        measurement.Name.ShouldBe("add_memory");
        measurement.ProjectId.ShouldBe(ToolTelemetry.RefusedProjectId);
        measurement.ProjectId.ShouldNotBe("acme");
    }

    /// <summary>Option-1 fold: the bank measurement follows the folded id while the counter keeps the raw caller-sent id.</summary>
    [Fact]
    public void RecordInvocation_RecordsBankMeasurementUnderBankId_CounterKeepsRaw()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var collector = new MetricCollector<long>(metrics.Meter, OtlpNames.ToolInvocations);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "query", "old-slug", recorder: recorder, bankProjectId: "new-slug");
        activity.RecordInvocation();

        recorder.Recorded.ShouldHaveSingleItem().ProjectId.ShouldBe("new-slug");
        collector.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags["project_id"].ShouldBe("old-slug");
    }

    /// <summary>Without a bank id the measurement falls back to the metric id, then the raw id — pre-fold behavior, byte-identical.</summary>
    [Fact]
    public void RecordInvocation_WithoutBankId_MeasurementKeepsMetricThenRawId()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "query", "old-slug", "metric-slug", recorder: recorder);
        activity.RecordInvocation();

        recorder.Recorded.ShouldHaveSingleItem().ProjectId.ShouldBe("metric-slug");
    }

    /// <summary>Error path without an explicit override: the bank measurement follows the bank id while the counter keeps the raw id.</summary>
    [Fact]
    public void RecordError_WithoutOverride_RecordsBankMeasurementUnderBankId_CounterKeepsRaw()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var collector = new MetricCollector<long>(metrics.Meter, OtlpNames.ToolInvocations);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "query", "old-slug", recorder: recorder, bankProjectId: "new-slug");
        activity.RecordError(new InvalidOperationException("boom"));

        recorder.Recorded.ShouldHaveSingleItem().ProjectId.ShouldBe("new-slug");
        collector.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags["project_id"].ShouldBe("old-slug");
    }

    /// <summary>Error path with an explicit refused sentinel: the sentinel still wins for the bank measurement too.</summary>
    [Fact]
    public void RecordError_WithRefusedOverride_BankMeasurementKeepsSentinel()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var recorder = new RecordingRecorder();

        using var activity = new ToolExecutionActivity(metrics, "query", "old-slug", recorder: recorder, bankProjectId: "new-slug");
        activity.RecordError(new InvalidOperationException("boom"), ToolTelemetry.RefusedProjectId);

        recorder.Recorded.ShouldHaveSingleItem().ProjectId.ShouldBe(ToolTelemetry.RefusedProjectId);
    }

    /// <summary>No recorder given (e.g. a host with telemetry disabled) must never throw — best-effort per IMeasurementRecorder's contract.</summary>
    [Fact]
    public void RecordInvocation_DoesNotThrow_WhenNoRecorderGiven()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        using var activity = new ToolExecutionActivity(metrics, "add_memory", "acme");

        Should.NotThrow(() => activity.RecordInvocation());
    }

    /// <summary>
    ///     ADR-0156 (e): the measurement's trace id is the span's — the join key to log_entries.
    ///     The real <see cref="MetricsRecorder" /> is in the path on purpose: it is where the stamp
    ///     happens, so a recording stub would prove nothing about what a host writes.
    /// </summary>
    [Fact]
    public void RecordInvocation_StampsTheActivitysTraceId_OnTheMeasurement()
    {
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var buffer = new MeasurementBuffer(10);
        var recorder = new MetricsRecorder(buffer, NullLogger<MetricsRecorder>.Instance);
        var startedActivities = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == OtlpNames.MemoryToolsScope;
        listener.Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded;
        listener.ActivityStarted = startedActivities.Add;
        listener.ActivityStopped = _ => { };
        ActivitySource.AddActivityListener(listener);

        using (var activity = new ToolExecutionActivity(metrics, "add_memory", "acme", recorder: recorder))
        {
            activity.RecordInvocation();
        }

        var span = startedActivities.ShouldHaveSingleItem();
        var measurement = buffer.DrainAll().ShouldHaveSingleItem();
        measurement.TraceId.ShouldBe(span.TraceId.ToHexString());
        measurement.TraceId.ShouldNotBeNull().ShouldMatch("^[0-9a-f]{32}$");
    }

    /// <summary>
    ///     ADR-0156 (e): a measurement emitted with no ambient activity is a real case, not an
    ///     error — it stores a null trace id and the caller is unaffected.
    /// </summary>
    [Fact]
    public void Record_WithNoAmbientActivity_StoresANullTraceId_WithoutThrowing()
    {
        Activity.Current.ShouldBeNull();
        var buffer = new MeasurementBuffer(10);
        var recorder = new MetricsRecorder(buffer, NullLogger<MetricsRecorder>.Instance);

        Should.NotThrow(() => recorder.Record(new Measurement("probe", MeasurementKind.Counter, 1, "count",
            DateTimeOffset.UnixEpoch)));

        buffer.DrainAll().ShouldHaveSingleItem().TraceId.ShouldBeNull();
    }

    /// <summary>
    ///     The listener is load-bearing: with it deregistered the tool call starts no span, so the
    ///     measurement records a null trace id. Nothing else in the path can fill it in.
    /// </summary>
    [Fact]
    public void Reset_WithoutEnsureRegistered_RecordsNullTraceId()
    {
        var traceContext = SharedTraceContext.Current;
        var metrics = new ToolCallMetrics(traceContext);
        var buffer = new MeasurementBuffer(10);
        var recorder = new MetricsRecorder(buffer, NullLogger<MetricsRecorder>.Instance);
        traceContext.Reset();

        try
        {
            using (var activity = new ToolExecutionActivity(metrics, "add_memory", "acme", recorder: recorder))
            {
                activity.RecordInvocation();
            }

            buffer.DrainAll().ShouldHaveSingleItem().TraceId.ShouldBeNull();
        }
        finally
        {
            traceContext.EnsureRegistered();
        }
    }

    private sealed class RecordingRecorder : IMeasurementRecorder
    {
        public List<Measurement> Recorded { get; } = [];

        public void Record(Measurement measurement) => Recorded.Add(measurement);
    }
}
