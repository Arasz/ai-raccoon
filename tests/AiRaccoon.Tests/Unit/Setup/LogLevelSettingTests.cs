using AiRaccoon.Setup.Logging;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup;

/// <summary>
///     The console's level, and the quiet-mode file log's level under <c>--quiet</c>, which
///     ADR-0156's 2026-12-05 amendment changed from "every level" to "Warning, lowered on request"
///     and its 2026-12-08 amendment extended to the console: <c>--log-level</c>, then
///     <c>AIRACCOON_LOG_LEVEL</c>, then Warning. One pure resolver, so the precedence is pinned
///     without a host and without a bank — the pre-host paths have neither.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class LogLevelSettingTests
{
    [Fact]
    public void TheFileFloor_IsWarning()
    {
        LogLevelSetting.Default.ShouldBe(LogLevel.Warning);
    }

    /// <summary>
    ///     Null, not Warning: the resolver reports what a source said, leaving each destination — the
    ///     console and the quiet file — to fall back to <see cref="LogLevelSetting" />'s floor.
    /// </summary>
    [Fact]
    public void NeitherSourceNamesALevel_ResolvesToNothing()
    {
        var resolution = LogLevelSetting.Resolve(null, null);

        resolution.Level.ShouldBeNull();
        resolution.UnusableValue.ShouldBeNull();
    }

    [Fact]
    public void TheFlagNamesALevel_ItResolves()
    {
        LogLevelSetting.Resolve("Debug", null).Level.ShouldBe(LogLevel.Debug);
    }

    [Fact]
    public void WithoutTheFlag_TheEnvironmentVariableResolves()
    {
        LogLevelSetting.Resolve(null, "Debug").Level.ShouldBe(LogLevel.Debug);
    }

    [Fact]
    public void TheFlagBeatsTheEnvironmentVariable()
    {
        LogLevelSetting.Resolve("Information", "Debug").Level.ShouldBe(LogLevel.Information);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankSource_CountsAsAbsent(string blank)
    {
        LogLevelSetting.Resolve(blank, "Debug").Level.ShouldBe(LogLevel.Debug);
        LogLevelSetting.Resolve(null, blank).Level.ShouldBeNull();
    }

    [Theory]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("DEBUG", LogLevel.Debug)]
    [InlineData(" warning ", LogLevel.Warning)]
    [InlineData("Information", LogLevel.Information)]
    public void LevelNames_AreCaseInsensitiveAndTrimmed(string name, LogLevel expected)
    {
        var resolution = LogLevelSetting.Resolve(name, null);

        resolution.UnusableValue.ShouldBeNull();
        resolution.Level.ShouldBe(expected,
            "the name is matched case-insensitively and trimmed, not merely accepted as unparseable-free");
    }

    [Fact]
    public void AnUnparseableFlag_IsNamedBack()
    {
        var resolution = LogLevelSetting.Resolve("Loud", null);

        resolution.Level.ShouldBeNull();
        resolution.UnusableValue.ShouldBe("Loud");
    }

    [Fact]
    public void AnUnparseableEnvironmentVariable_IsNamedBack()
    {
        var resolution = LogLevelSetting.Resolve(null, "Loud");

        resolution.Level.ShouldBeNull();
        resolution.UnusableValue.ShouldBe("Loud");
    }

    /// <summary>
    ///     A number inside <see cref="LogLevel" />'s range parses; one outside it does not, which is
    ///     the same rule the bank sink's own floor applies to <c>logs.minimum-level.global</c>.
    /// </summary>
    [Fact]
    public void AValueOutsideTheEnum_IsUnusable()
    {
        LogLevelSetting.Resolve("99", null).UnusableValue.ShouldBe("99");
    }
}
