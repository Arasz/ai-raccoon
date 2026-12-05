using System.Diagnostics;
using AiRaccoon.Observability;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Observability;

/// <summary>
///     ADR-0156 (e): <c>ActivitySource.StartActivity</c> returns null when no listener samples the
///     source, so <see cref="Activity.Current" /> was null in production and every trace id would
///     have been silently null. <see cref="TraceContext" /> owns the one always-on listener; these
///     tests are that finding, and the proof that the listener is what fills the id.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
[Collection(ObservabilityCollection.Name)]
public class TraceContextTests
{
    private const string ThirtyTwoLowercaseHex = "^[0-9a-f]{32}$";

    /// <summary>
    ///     The control, and the defect reproduced: a source no listener matches starts no activity.
    ///     The name is unique per run because listener registration is process-global — reusing the
    ///     memory-tools name here would let a sibling test's listener turn the control green, making
    ///     it order-dependent rather than a control.
    /// </summary>
    [Fact]
    public void FreshSource_WithNoListener_StartsNoActivity()
    {
        using var source = new ActivitySource($"AiRaccoon.Unlistened.{Guid.NewGuid():N}");

        source.StartActivity("probe").ShouldBeNull();
    }

    /// <summary>The listener is what makes <see cref="Activity.Current" /> exist inside a tool call.</summary>
    [Fact]
    public void EnsureRegistered_MakesTheMemoryToolsSourceProduceA32HexTraceId()
    {
        var traceContext = SharedTraceContext.Current;

        using var source = new ActivitySource(OtlpNames.MemoryToolsScope);
        using var activity = source.StartActivity("probe");

        activity.ShouldNotBeNull();
        Activity.Current.ShouldBeSameAs(activity);
        activity.TraceId.ToHexString().ShouldMatch(ThirtyTwoLowercaseHex);
        traceContext.ShouldNotBeNull();
    }

    /// <summary>
    ///     The listener is installed by <see cref="ToolCallMetrics" />'s constructor, so it exists
    ///     wherever the memory-tools source does — no host startup call to forget. Deregistering first
    ///     is what makes the assertion the constructor's doing rather than a sibling's leftovers.
    /// </summary>
    [Fact]
    public void ToolCallMetricsCtor_InstallsTheListener()
    {
        var traceContext = SharedTraceContext.Current;
        traceContext.Reset();

        try
        {
            var metrics = new ToolCallMetrics(traceContext);

            using var activity = metrics.ActivitySource.StartActivity("probe");

            activity.ShouldNotBeNull();
            activity.TraceId.ToHexString().ShouldMatch(ThirtyTwoLowercaseHex);
        }
        finally
        {
            traceContext.EnsureRegistered();
        }
    }

    /// <summary>
    ///     <see cref="TraceContext.Reset" /> must actually deregister, not just forget: without it a
    ///     test could never tell a load-bearing listener from one that was never installed.
    /// </summary>
    [Fact]
    public void Reset_DeregistersTheListener_SoTheSourceStopsSampling()
    {
        var traceContext = SharedTraceContext.Current;

        try
        {
            using (var source = new ActivitySource(OtlpNames.MemoryToolsScope))
            {
                using var started = source.StartActivity("probe");
                started.ShouldNotBeNull();
            }

            traceContext.Reset();

            using (var source = new ActivitySource(OtlpNames.MemoryToolsScope))
            {
                source.StartActivity("probe").ShouldBeNull();
            }
        }
        finally
        {
            traceContext.EnsureRegistered();
        }
    }

    /// <summary>Registering twice must not install a second listener — a host can build it more than once.</summary>
    [Fact]
    public void EnsureRegistered_IsIdempotent()
    {
        var traceContext = SharedTraceContext.Current;

        traceContext.EnsureRegistered();
        traceContext.EnsureRegistered();

        using var source = new ActivitySource(OtlpNames.MemoryToolsScope);
        using var activity = source.StartActivity("probe");

        activity.ShouldNotBeNull();
        activity.TraceId.ToHexString().ShouldMatch(ThirtyTwoLowercaseHex);
    }
}
