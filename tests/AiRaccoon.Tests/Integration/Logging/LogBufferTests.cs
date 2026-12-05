using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;
using AiRaccoon.Infrastructure.Logging;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     The log pump's own arithmetic, mirroring MeasurementBufferTests: a burst within capacity is
///     whole, beyond capacity drops exactly the overflow and counts it, and one drain respects the
///     budget it is given — the row cap a single pass may take (ADR-0156 (c) and (d)).
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LogBufferTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

    private static LogEntry AnEntry(string message = "boom") =>
        new(FixedNow, "Error", 0, "Test.Category", message);

    [RetryFact]
    public void TryEnqueue_BurstWithinCapacity_AllSucceedAndDrainWhole()
    {
        var buffer = new LogBuffer(LogConfigKeys.DefaultBufferCapacity);

        for (var i = 0; i < LogConfigKeys.DefaultBufferCapacity; i++)
        {
            buffer.TryEnqueue(AnEntry()).ShouldBeTrue();
        }

        buffer.DroppedCount.ShouldBe(0);
        buffer.DrainUpTo(int.MaxValue).Count.ShouldBe(LogConfigKeys.DefaultBufferCapacity);
    }

    /// <summary>
    ///     A storm: one transaction's worth of failures more than the pump holds. Every accepted entry
    ///     is kept, every refused one is counted, and the producer was never blocked to achieve it.
    /// </summary>
    [RetryFact]
    public void CapacityDropsAndCounts()
    {
        var buffer = new LogBuffer(LogConfigKeys.DefaultBufferCapacity);
        var accepted = 0;

        for (var i = 0; i < LogConfigKeys.DefaultBufferCapacity + 500; i++)
        {
            if (buffer.TryEnqueue(AnEntry($"failure {i}")))
            {
                accepted++;
            }
        }

        accepted.ShouldBe(LogConfigKeys.DefaultBufferCapacity, "the pump never grows past its cap");
        buffer.DroppedCount.ShouldBe(500, "the overflow is counted, never silently discarded");
        buffer.DrainUpTo(int.MaxValue).Count.ShouldBe(LogConfigKeys.DefaultBufferCapacity);
    }

    [RetryFact]
    public void DrainRespectsThePerPassCap()
    {
        var buffer = new LogBuffer(LogConfigKeys.MaxBufferCapacity);
        for (var i = 0; i < LogConfigKeys.PassRowCap * 2; i++)
        {
            buffer.TryEnqueue(AnEntry($"failure {i}")).ShouldBeTrue();
        }

        buffer.DrainUpTo(LogConfigKeys.PassRowCap).Count.ShouldBe(LogConfigKeys.PassRowCap,
            "one pass may take no more than the row cap, however full the pump is");
        buffer.DrainUpTo(LogConfigKeys.PassRowCap).Count.ShouldBe(LogConfigKeys.PassRowCap);
        buffer.DrainUpTo(LogConfigKeys.PassRowCap).Count.ShouldBe(0, "the remainder stayed queued, not invented");
    }

    [RetryFact]
    public void ApplyCapacity_ChangesTheCapAppliedToFutureEnqueues()
    {
        var buffer = new LogBuffer(1);
        buffer.TryEnqueue(AnEntry()).ShouldBeTrue();
        buffer.TryEnqueue(AnEntry()).ShouldBeFalse();

        buffer.DrainUpTo(int.MaxValue);
        buffer.ApplyCapacity(2);

        buffer.TryEnqueue(AnEntry()).ShouldBeTrue();
        buffer.TryEnqueue(AnEntry()).ShouldBeTrue();
        buffer.TryEnqueue(AnEntry()).ShouldBeFalse();
    }
}
