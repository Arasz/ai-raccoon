using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     LogConfigKeys' contract: the pump is bounded twice (a 2,048 default under a 16,384 ceiling),
///     each knob falls back to its documented default when the setting is absent or unusable, and the
///     sink's own loss counter has one name (ADR-0156 (c) and (d)).
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LogConfigKeysTests
{
    [Fact]
    public void BufferCapacity_DefaultSitsUnderItsCeiling()
    {
        LogConfigKeys.DefaultBufferCapacity.ShouldBe(2_048);
        LogConfigKeys.MaxBufferCapacity.ShouldBe(16_384);
        LogConfigKeys.DefaultBufferCapacity.ShouldBeLessThan(LogConfigKeys.MaxBufferCapacity);
    }

    [Theory]
    [InlineData(null, LogConfigKeys.DefaultBufferCapacity)]
    [InlineData("", LogConfigKeys.DefaultBufferCapacity)]
    [InlineData("not a number", LogConfigKeys.DefaultBufferCapacity)]
    [InlineData("0", LogConfigKeys.DefaultBufferCapacity)]
    [InlineData("-1", LogConfigKeys.DefaultBufferCapacity)]
    [InlineData("4096", 4096)]
    public void ParseBufferCapacity_FallsBackTheWayMetricsConfigKeysDoes(string? raw, int expected) =>
        LogConfigKeys.ParseBufferCapacity(raw).ShouldBe(expected);

    [Fact]
    public void MinimumLevel_NamesTheSettingTheBankSinkReadsAndDefaultsToWarning()
    {
        LogConfigKeys.MinimumLevelGlobal.ShouldBe("logs.minimum-level.global");
        LogConfigKeys.ParseMinimumLevel(null).ShouldBe("Warning");
        LogConfigKeys.ParseMinimumLevel("  ").ShouldBe("Warning");
        LogConfigKeys.ParseMinimumLevel(" Error ").ShouldBe("Error");
    }

    [Fact]
    public void RetentionAndPassBounds_AreTheDocumentedOnes()
    {
        LogConfigKeys.LiveRetentionDays.ShouldBe(14);
        LogConfigKeys.AggregateRetentionDays.ShouldBe(365);
        LogConfigKeys.PassRowCap.ShouldBe(2_000);
        LogConfigKeys.PassDeadlineSeconds.ShouldBe(8);
        LogConfigKeys.MaxLiveRows.ShouldBeGreaterThan(LogConfigKeys.PassRowCap,
            "a hard row ceiling below one pass's row cap would make every pass hit it");
    }

    [Fact]
    public void MaxRows_NamesTheSettingTheReaperReadsAndFallsBackToTheCeiling()
    {
        LogConfigKeys.MaxRowsGlobal.ShouldBe("logs.max-rows.global");
        LogConfigKeys.ParseMaxLiveRows(null).ShouldBe(LogConfigKeys.MaxLiveRows);
        LogConfigKeys.ParseMaxLiveRows("  ").ShouldBe(LogConfigKeys.MaxLiveRows);
        LogConfigKeys.ParseMaxLiveRows("not-a-number").ShouldBe(LogConfigKeys.MaxLiveRows);
        LogConfigKeys.ParseMaxLiveRows("0").ShouldBe(LogConfigKeys.MaxLiveRows);
        LogConfigKeys.ParseMaxLiveRows("-5").ShouldBe(LogConfigKeys.MaxLiveRows);
        LogConfigKeys.ParseMaxLiveRows("1000").ShouldBe(1_000);
    }

    [Fact]
    public void TheSinksOwnLossCounter_HasOneName()
    {
        LogConfigKeys.DroppedMetricName.ShouldBe("logs.dropped");
        MetricsConfigKeys.SelfMetricNames.ShouldNotContain(LogConfigKeys.DroppedMetricName);
    }
}
