using AiRaccoon.Core.Memory;
using AiRaccoon.Setup.Cli.Commands;
using AiRaccoon.Tests.TestHelpers;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup;

/// <summary>
///     Extract-config commands pin the settings-key contract the background extraction service
///     reads: extract.enabled.global, extract.mode.global, extract.interval-minutes.global.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public class ConfigCommandsExtractTests
{
    private static Task<(int Exit, string Out, string Err)> Run(string[] args, FakeConfigStore store) =>
        CliRun.RunAsync(args,
            TestData.CreateConfigCommands(store, extract: new ExtractCommands(TestData.UnusedPromotionQueuePruneStore())));

    [Fact]
    public async Task ExtractEnableTrue_WritesGlobalRow()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "enable", "true"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.EnabledGlobal].ShouldBe("true");
        outp.ShouldContain("shared extraction enabled");
    }

    [Fact]
    public async Task ExtractEnableFalse_WritesGlobalRow()
    {
        var store = new FakeConfigStore();

        await Run(["settings", "maintenance", "memory", "enable", "false"], store);

        store.Settings[ExtractionConfigKeys.EnabledGlobal].ShouldBe("false");
    }

    [Fact]
    public async Task ExtractModePromote_WritesRow_AndWarnsAboutCrossProjectSharing()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "mode", "promote"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.ModeGlobal].ShouldBe("promote");
        outp.ShouldContain("shares candidates with ALL projects");
    }

    [Fact]
    public async Task ExtractModePropose_WritesRow()
    {
        var store = new FakeConfigStore();

        await Run(["settings", "maintenance", "memory", "mode", "propose"], store);

        store.Settings[ExtractionConfigKeys.ModeGlobal].ShouldBe("propose");
    }

    [Fact]
    public async Task ExtractModeInvalid_Returns1_AndWritesError()
    {
        var store = new FakeConfigStore();

        var (exit, _, err) = await Run(["settings", "maintenance", "memory", "mode", "auto"], store);

        exit.ShouldBe(ErrorCode.Usage.InvalidValue);
        err.ShouldContain("mode must be 'propose' or 'promote'");
        store.Settings.ShouldNotContainKey(ExtractionConfigKeys.ModeGlobal);
    }

    [Fact]
    public async Task ExtractIntervalSet_WritesGlobalRow()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "interval", "30"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.IntervalMinutesGlobal].ShouldBe("30");
        outp.ShouldContain("interval: 30 min");
    }

    [Fact]
    public async Task ExtractIntervalInvalid_Returns1_AndWritesError()
    {
        var store = new FakeConfigStore();

        var (exit, _, err) = await Run(["settings", "maintenance", "memory", "interval", "0"], store);

        exit.ShouldBe(ErrorCode.Usage.InvalidValue);
        err.ShouldContain("interval must be a positive number of minutes");
        store.Settings.ShouldNotContainKey(ExtractionConfigKeys.IntervalMinutesGlobal);
    }

    [Fact]
    public async Task ExtractIntervalNonNumeric_Returns1_AndWritesError()
    {
        var store = new FakeConfigStore();

        var (exit, _, err) = await Run(["settings", "maintenance", "memory", "interval", "often"], store);

        exit.ShouldBe(ErrorCode.Usage.InvalidValue);
        err.ShouldContain("interval must be a positive number of minutes");
        store.Settings.ShouldNotContainKey(ExtractionConfigKeys.IntervalMinutesGlobal);
    }

    [Fact]
    public async Task ExtractCapacitySet_WritesGlobalRow()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "capacity", "3"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.QueueCapacityGlobal].ShouldBe("3");
        outp.ShouldContain("capacity: 3 candidates");
    }

    [Fact]
    public async Task ExtractCapacityInvalid_Returns1_AndWritesError()
    {
        var store = new FakeConfigStore();

        var (exit, _, err) = await Run(["settings", "maintenance", "memory", "capacity", "0"], store);

        exit.ShouldBe(ErrorCode.Usage.InvalidValue);
        err.ShouldContain("capacity must be a positive number");
        store.Settings.ShouldNotContainKey(ExtractionConfigKeys.QueueCapacityGlobal);
    }

    [Fact]
    public async Task ExtractAutoPromoteThresholdSet_WritesGlobalRow()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "auto-promote-threshold", "3.5"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.AutoPromoteThresholdGlobal].ShouldBe("3.5");
        outp.ShouldContain("auto-promote-threshold: 3.5");
    }

    [Fact]
    public async Task ExtractAutoPromoteThresholdOff_DeletesTheSettingRow()
    {
        var store = new FakeConfigStore();
        store.Settings[ExtractionConfigKeys.AutoPromoteThresholdGlobal] = "3.5";

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "auto-promote-threshold", "off"], store);

        exit.ShouldBe(0);
        store.Settings.ShouldNotContainKey(ExtractionConfigKeys.AutoPromoteThresholdGlobal);
        outp.ShouldContain("off");
    }

    [Theory]
    [InlineData("much")]
    [InlineData("-1")]
    [InlineData("4.1")]
    public async Task ExtractAutoPromoteThresholdInvalid_Returns1_AndWritesError(string raw)
    {
        var store = new FakeConfigStore();

        var (exit, _, err) = await Run(["settings", "maintenance", "memory", "auto-promote-threshold", raw], store);

        exit.ShouldBe(ErrorCode.Usage.InvalidValue);
        err.ShouldContain("threshold must be a score 0..4 or 'off'");
        store.Settings.ShouldNotContainKey(ExtractionConfigKeys.AutoPromoteThresholdGlobal);
    }

    [Fact]
    public async Task ExtractList_ShowsAutoPromoteThresholdOff_WhenUnset()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "list"], store);

        exit.ShouldBe(0);
        outp.ShouldContain("auto-promote-threshold: off");
    }

    [Fact]
    public async Task ExtractList_ShowsConfiguredAutoPromoteThreshold()
    {
        var store = new FakeConfigStore();
        store.Settings[ExtractionConfigKeys.AutoPromoteThresholdGlobal] = "3.5";

        var (_, outp, _) = await Run(["settings", "maintenance", "memory", "list"], store);

        outp.ShouldContain("auto-promote-threshold: 3.5");
    }

    [Fact]
    public async Task ExtractList_ShowsTheQueueCapacity()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "list"], store);

        exit.ShouldBe(0);
        outp.ShouldContain("queue-capacity: 1000");
    }

    [Fact]
    public async Task ExtractList_ShowsDefaults_WhenUnset()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "list"], store);

        exit.ShouldBe(0);
        outp.ShouldContain("enabled: False");
        outp.ShouldContain("mode: propose");
        outp.ShouldContain("interval: 30 min");
    }

    [Fact]
    public async Task ExtractList_ShowsConfiguredValues()
    {
        var store = new FakeConfigStore();
        store.Settings[ExtractionConfigKeys.EnabledGlobal] = "true";
        store.Settings[ExtractionConfigKeys.ModeGlobal] = "promote";
        store.Settings[ExtractionConfigKeys.IntervalMinutesGlobal] = "30";

        var (_, outp, _) = await Run(["settings", "maintenance", "memory", "list"], store);

        outp.ShouldContain("enabled: True");
        outp.ShouldContain("mode: promote");
        outp.ShouldContain("interval: 30 min");
    }

    [Fact]
    public async Task ExtractExcludeAdd_WritesGlobalRow()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "exclude", "add", "hermes/"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.ExcludePrefixesGlobal].ShouldBe("hermes/");
        outp.ShouldContain("hermes/");
    }

    [Fact]
    public async Task ExtractExcludeAdd_DedupesExistingPrefix()
    {
        var store = new FakeConfigStore();
        store.Settings[ExtractionConfigKeys.ExcludePrefixesGlobal] = "hermes/,docs/";

        var (exit, _, _) = await Run(["settings", "maintenance", "memory", "exclude", "add", "hermes/"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.ExcludePrefixesGlobal].ShouldBe("hermes/,docs/");
    }

    [Fact]
    public async Task ExtractExcludeRemove_DeletesPrefix()
    {
        var store = new FakeConfigStore();
        store.Settings[ExtractionConfigKeys.ExcludePrefixesGlobal] = "hermes/,docs/";

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "exclude", "remove", "hermes/"], store);

        exit.ShouldBe(0);
        store.Settings[ExtractionConfigKeys.ExcludePrefixesGlobal].ShouldBe("docs/");
        outp.ShouldContain("docs/");
    }

    [Fact]
    public async Task ExtractExcludeRemove_LastPrefix_DeletesTheSettingRow()
    {
        var store = new FakeConfigStore();
        store.Settings[ExtractionConfigKeys.ExcludePrefixesGlobal] = "hermes/";

        var (exit, _, _) = await Run(["settings", "maintenance", "memory", "exclude", "remove", "hermes/"], store);

        exit.ShouldBe(0);
        store.Settings.ShouldNotContainKey(ExtractionConfigKeys.ExcludePrefixesGlobal);
    }

    [Fact]
    public async Task ExtractExcludeList_ShowsNone_WhenUnset()
    {
        var store = new FakeConfigStore();

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "exclude", "list"], store);

        exit.ShouldBe(0);
        outp.ShouldContain("none");
    }

    [Fact]
    public async Task ExtractExcludeList_ShowsConfiguredPrefixes()
    {
        var store = new FakeConfigStore();
        store.Settings[ExtractionConfigKeys.ExcludePrefixesGlobal] = "hermes/,docs/";

        var (exit, outp, _) = await Run(["settings", "maintenance", "memory", "exclude", "list"], store);

        exit.ShouldBe(0);
        outp.ShouldContain("hermes/");
        outp.ShouldContain("docs/");
    }
}
