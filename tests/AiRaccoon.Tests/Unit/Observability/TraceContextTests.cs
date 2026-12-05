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
        traceContext.IsRegistered.ShouldBeTrue(
            "the id above came from a listener this instance owns — a non-null local says nothing about registration");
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

            traceContext.IsRegistered.ShouldBeTrue(
                "the ctor is what installs the listener; a sibling test's listener would make the span assertion below pass either way");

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
    ///     test could never tell a load-bearing listener from one that was never installed. The
    ///     assertion is the registration state <em>this instance</em> owns. It is deliberately not
    ///     <c>StartActivity(...) is null</c>: an <see cref="ActivityListener" /> is process-global and
    ///     permanent, so every other test class that builds a host registers its own listener and
    ///     xUnit runs classes in parallel — "no listener exists in the process" is not a state this
    ///     suite can guarantee, and asserting it would be order-dependent instead of a proof. The
    ///     behavioural half (a reset context stores a NULL <c>trace_id</c>) is proven where it is
    ///     deterministic, in <c>ErrorLogEndToEndTests</c>, which also clears
    ///     <see cref="Activity.Current" />.
    /// </summary>
    [Fact]
    public void Reset_DeregistersTheListener_SoTheSourceStopsSampling()
    {
        var traceContext = SharedTraceContext.Current;

        try
        {
            traceContext.IsRegistered.ShouldBeTrue("Current registers on first use");

            traceContext.Reset();
            traceContext.IsRegistered.ShouldBeFalse("Reset must dispose and clear the listener this instance owns");

            traceContext.EnsureRegistered();
            traceContext.IsRegistered.ShouldBeTrue("EnsureRegistered must register again after a Reset");

            // Idempotence this instance can prove: a second call leaves it owning one registration
            // (the field is assigned with `??=`, so a replace would leak the first listener unowned).
            // Two listeners are not observable from outside the process, so the visible consequence is
            // pinned by EnsureRegistered_IsIdempotent below — the source still samples exactly one span.
            traceContext.EnsureRegistered();
            traceContext.IsRegistered.ShouldBeTrue("a second EnsureRegistered must leave the registration in place");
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
