using System.CommandLine;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Memory.Filtering;
using AiRaccoon.Core.Projects;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Setup.Cli.Commands;
using AiRaccoon.Sharing;
using AiRaccoon.Tests.Integration.Setup;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tests.Unit.Watch;
using NSubstitute;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup.Cli;

/// <summary>
///     WP6 (docs/plans/2026-08-16-bank-open-cost-implementation.md §5.2): configuration lives under
///     `settings &lt;subsystem&gt;`, operations stay top level, and the old top-level config verbs are
///     gone rather than aliased.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public class SettingsCommandTreeTests
{
    /// <summary>The end-state top level: one config noun plus the operations that are not configuration.</summary>
    private static readonly string[] TopLevel = ["settings", "model", "watch", "extract", "encryption", "repair", "project", "serve", "noise", "doctor", "logs", "decisions", "share"];

    /// <summary>
    ///     Every configuration leaf, with a sample argv that satisfies its arguments. The coverage test
    ///     compares the paths here against the leaves the tree actually exposes, so a settings verb
    ///     added without a row here fails rather than going unchecked.
    /// </summary>
    public static readonly (string Path, string[] Argv)[] SettingsLeaves =
    [
        ("settings security access default set", ["settings", "security", "access", "default", "set", "rw"]),
        ("settings security access default list", ["settings", "security", "access", "default", "list"]),
        ("settings security access set", ["settings", "security", "access", "set", "p1", "ro"]),
        ("settings security access unset", ["settings", "security", "access", "unset", "p1"]),
        ("settings security access list", ["settings", "security", "access", "list"]),
        ("settings security scope add", ["settings", "security", "scope", "add", "*", "/tmp"]),
        ("settings security scope remove", ["settings", "security", "scope", "remove", "*", "/tmp"]),
        ("settings security scope list", ["settings", "security", "scope", "list", "*"]),
        ("settings model embedding reset", ["settings", "model", "embedding", "reset"]),
        ("settings model code reset", ["settings", "model", "code", "reset"]),
        ("settings model threads", ["settings", "model", "threads", "5"]),
        ("settings model device", ["settings", "model", "device", "gpu"]),
        ("settings model list", ["settings", "model", "list"]),
        ("settings search rrfk", ["settings", "search", "rrfk", "30"]),
        ("settings search fts-weight", ["settings", "search", "fts-weight", "2"]),
        ("settings search vector-weight", ["settings", "search", "vector-weight", "0"]),
        ("settings search source-lambda", ["settings", "search", "source-lambda", "0.3"]),
        ("settings search consolidation", ["settings", "search", "consolidation", "0.05"]),
        ("settings search doc-formula", ["settings", "search", "doc-formula", "sum"]),
        ("settings search window", ["settings", "search", "window", "max5x50"]),
        ("settings search alpha", ["settings", "search", "alpha", "0.5"]),
        ("settings search fusion enable", ["settings", "search", "fusion", "enable"]),
        ("settings search fusion disable", ["settings", "search", "fusion", "disable"]),
        ("settings search fusion list", ["settings", "search", "fusion", "list"]),
        ("settings search guard enable", ["settings", "search", "guard", "enable"]),
        ("settings search guard disable", ["settings", "search", "guard", "disable"]),
        ("settings search guard shadow enable", ["settings", "search", "guard", "shadow", "enable"]),
        ("settings search guard shadow disable", ["settings", "search", "guard", "shadow", "disable"]),
        ("settings search guard list", ["settings", "search", "guard", "list"]),
        ("settings search list", ["settings", "search", "list"]),
        ("settings sync add s3", ["settings", "sync", "add", "s3", "https://example.invalid", "--bucket", "b", "--cli"]),
        ("settings sync add azure", ["settings", "sync", "add", "azure", "c", "--cli", "--account", "a"]),
        ("settings sync remove", ["settings", "sync", "remove"]),
        ("settings sync list", ["settings", "sync", "list"]),
        ("settings watch enable", ["settings", "watch", "enable", "*", "true"]),
        ("settings watch disable", ["settings", "watch", "disable", "*", "false"]),
        ("settings watch concurrency", ["settings", "watch", "concurrency", "*", "4"]),
        ("settings watch remove", ["settings", "watch", "remove", "*"]),
        ("settings watch list", ["settings", "watch", "list"]),
        ("settings maintenance store interval", ["settings", "maintenance", "store", "interval", "60"]),
        ("settings maintenance store vacuum-interval", ["settings", "maintenance", "store", "vacuum-interval", "7"]),
        ("settings maintenance store embed-rows-per-run", ["settings", "maintenance", "store", "embed-rows-per-run", "128"]),
        ("settings maintenance store list", ["settings", "maintenance", "store", "list"]),
        ("settings maintenance memory enable", ["settings", "maintenance", "memory", "enable", "true"]),
        ("settings maintenance memory mode", ["settings", "maintenance", "memory", "mode", "propose"]),
        ("settings maintenance memory interval", ["settings", "maintenance", "memory", "interval", "30"]),
        ("settings maintenance memory capacity", ["settings", "maintenance", "memory", "capacity", "100"]),
        ("settings maintenance memory auto-promote-threshold", ["settings", "maintenance", "memory", "auto-promote-threshold", "3.5"]),
        ("settings maintenance memory exclude add", ["settings", "maintenance", "memory", "exclude", "add", "scratch/"]),
        ("settings maintenance memory exclude remove", ["settings", "maintenance", "memory", "exclude", "remove", "scratch/"]),
        ("settings maintenance memory exclude list", ["settings", "maintenance", "memory", "exclude", "list"]),
        ("settings maintenance memory list", ["settings", "maintenance", "memory", "list"]),
        ("settings maintenance sweep enable", ["settings", "maintenance", "sweep", "enable"]),
        ("settings maintenance sweep disable", ["settings", "maintenance", "sweep", "disable"]),
        ("settings maintenance sweep interval-hours", ["settings", "maintenance", "sweep", "interval-hours", "12"]),
        ("settings maintenance sweep threshold", ["settings", "maintenance", "sweep", "threshold", "0.3"]),
        ("settings maintenance sweep list", ["settings", "maintenance", "sweep", "list"]),
        ("settings maintenance noise enable", ["settings", "maintenance", "noise", "enable"]),
        ("settings maintenance noise disable", ["settings", "maintenance", "noise", "disable"]),
        ("settings maintenance noise list", ["settings", "maintenance", "noise", "list"]),
        ("settings metrics buffer-capacity", ["settings", "metrics", "buffer-capacity", "1000"]),
        ("settings metrics flush-interval", ["settings", "metrics", "flush-interval", "30"]),
        ("settings metrics retention", ["settings", "metrics", "retention", "28"]),
        ("settings metrics list", ["settings", "metrics", "list"])
    ];

    /// <summary>
    ///     Leaves outside `settings` that are exempt from the bare-argv no-write check: verbs that
    ///     legitimately write configuration outside settings (`model set` re-embeds the bank §5.2,
    ///     `encryption` is the bootstrap path §5.3), commands that start a process (`serve`), or
    ///     that cannot run with no arguments at all (`model download` needs a repo-id).
    /// </summary>
    private static readonly string[] WriteOptOuts =
    [
        "model embedding set local", "model embedding set openai", "model code set default", "model code set local", "model download", "encryption bitwarden", "encryption 1password",
        "encryption list", "encryption unset", "encryption migrate", "serve", "serve observability"
    ];

    /// <summary>Sample arguments for the leaves outside `settings` that cannot run bare.</summary>
    private static readonly Dictionary<string, string[]> RequiredArguments = new(StringComparer.Ordinal)
    {
        ["project id register"] = ["0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70"],
        ["share candidates reject"] = ["--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70"],
        ["project id get"] = ["--name", "acme"],
        ["project id check"] = ["0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70"],
        ["watch add"] = ["0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70", "/tmp"],
        ["watch remove"] = ["0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70", "/tmp"],
        ["decisions task register"] = ["--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70", "--task-id", "t", "--title", "T"],
        ["decisions export"] = ["--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70"],
        ["decisions preview"] = ["--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70"],
        ["decisions record"] = ["--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70", "--task-id", "t", "--input", "/nonexistent/decision.json"],
        ["decisions get"] = ["d1", "--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70"],
        ["decisions query"] = ["--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70"],
        ["decisions import-semantica"] = ["--project-id", "0b7c2b0e-6a8e-4f7e-9d1a-2f3c4d5e6f70", "--input", "/nonexistent/export.json", "--mapping", "/nonexistent/mapping.json"]
    };

    /// <summary>`--apply` leaves that reach the bank only through the server's HTTP routes, never an outbox request; DecisionImportCliTests proves the route.</summary>
    private static readonly string[] ServerRoutedApplyLeaves = ["decisions import-semantica"];

    public static TheoryData<string[]> SettingsArgv()
    {
        var data = new TheoryData<string[]>();
        foreach (var (_, argv) in SettingsLeaves)
        {
            data.Add(argv);
        }

        return data;
    }

    /// <summary>The pre-WP6 spelling of each moved verb: the same argv without the `settings` head.</summary>
    public static TheoryData<string[]> RemovedArgv()
    {
        var data = new TheoryData<string[]>();
        foreach (var (_, argv) in SettingsLeaves)
        {
            data.Add([.. argv.Skip(1)]);
        }

        return data;
    }

    [Fact]
    public void Root_ExposesTheEndStateTopLevel()
    {
        var root = CliCommandTree.BuildFullRootCommand();

        root.Children.OfType<Command>().Select(c => c.Name).ShouldBe(TopLevel, ignoreOrder: true);
    }

    /// <summary>
    ///     The verb set used to be a hand-maintained mirror of the tree. It is read off the tree now,
    ///     so a new top-level verb needs no second edit: parsing it must not fall back to the launch root.
    /// </summary>
    [Fact]
    public void NewTopLevelVerb_NeedsNoSecondList()
    {
        CliArgs.TryParse(["settings", "maintenance", "sweep", "list"], out var parsed).ShouldBeTrue();

        parsed!.Errors.ShouldBeEmpty();
        parsed.CommandPath.ShouldBe(["settings", "maintenance", "sweep", "list"]);
    }

    [Fact]
    public void QueryGuardStructuralCommand_IsNotAvailable()
    {
        var parseResult = CliCommandTree.BuildFullRootCommand()
            .Parse(["settings", "search", "guard", "structural", "enable"]);

        parseResult.Errors.Select(e => e.Message).ShouldNotBeEmpty();
    }

    /// <summary>The table above must name every settings leaf the tree exposes — no row, no check.</summary>
    [Fact]
    public void SettingsLeaves_CoverEverySettingsPath()
    {
        var settings = CliCommandTree.BuildFullRootCommand().Children.OfType<Command>().Single(c => c.Name == "settings");

        LeafPaths(settings, ["settings"]).Select(l => l.Path).ShouldBe(SettingsLeaves.Select(l => l.Path), ignoreOrder: true);
    }

    /// <summary>
    ///     ADR-0075's route-table guard is a check that must be able to fail (item 3 of the
    ///     CLI-off-the-bank task): a leaf offering --apply is exactly the shape whose write path a
    ///     new command could silently reintroduce a direct bank write on. Deriving this from the
    ///     tree, rather than hand-listing it in <see cref="CliBankWriteTests" />, means a new --apply
    ///     leaf fails this test the moment it is added without a matching write-mode row there.
    /// </summary>
    [Fact]
    public void ApplyLeaves_MatchCliBankWriteTestsCoverage()
    {
        var root = CliCommandTree.BuildFullRootCommand();

        var applyLeaves = LeafPaths(root, [])
            .Where(leaf => leaf.Command.Options.Any(o => o.Name == "--apply"))
            .Select(leaf => leaf.Path)
            .ToArray();

        applyLeaves.ShouldBe([.. CliBankWriteTests.ApplyCommandPaths, .. ServerRoutedApplyLeaves], ignoreOrder: true,
            "a new --apply leaf needs a CliBankWriteTests.ApplyCommands() row proving its write is server-routed, not a direct bank write");
    }

    [Theory]
    [MemberData(nameof(SettingsArgv))]
    public void SettingsPath_Parses(string[] argv)
    {
        var parseResult = CliCommandTree.BuildFullRootCommand().Parse(argv);

        parseResult.Errors.Select(e => e.Message).ShouldBeEmpty();
    }

    [Fact]
    public void ModelDevice_TakesAnOptionalLibraryPath()
    {
        var parseResult = CliCommandTree.BuildFullRootCommand()
            .Parse(["settings", "model", "device", "cuda", "/opt/ort/libonnxruntime_providers_cuda.so"]);

        parseResult.Errors.Select(e => e.Message).ShouldBeEmpty();
        parseResult.GetValue<string?>("path").ShouldBe("/opt/ort/libonnxruntime_providers_cuda.so");
    }

    /// <summary>Every device the setting accepts is named in the device command's help, so a new device cannot ship undocumented.</summary>
    [Fact]
    public void ModelDevice_HelpNamesEveryAcceptedDevice()
    {
        var device = CliCommandTree.BuildFullRootCommand().Subcommands.Single(c => c.Name == "settings")
            .Subcommands.Single(c => c.Name == "model").Subcommands.Single(c => c.Name == "device");
        var helpName = device.Arguments.Single(a => a.Name == "device").HelpName;

        helpName.ShouldBe(string.Join('|', EmbeddingDeviceSetting.Values));
        foreach (var value in EmbeddingDeviceSetting.Values)
        {
            device.Description.ShouldNotBeNull().ShouldContain(value);
        }
    }

    /// <summary>
    ///     The embed-rows-per-run cap sits under `settings maintenance store`, beside the `list` leaf
    ///     that reads it back. ADR-0167 caps the listed description, so the settings-key name left the
    ///     help line; the leaf's own path is what the reader needs.
    /// </summary>
    [Fact]
    public void EmbedRowsPerRun_LivesBesideItsReadBack()
    {
        var maintenance = CliCommandTree.BuildFullRootCommand().Subcommands.Single(c => c.Name == "settings")
            .Subcommands.Single(c => c.Name == "maintenance");
        var store = maintenance.Subcommands.Single(c => c.Name == "store");

        store.Subcommands.Select(c => c.Name).ShouldContain("embed-rows-per-run");
        store.Subcommands.Select(c => c.Name).ShouldContain("list");
        maintenance.Subcommands.Select(c => c.Name).ShouldBe(["store", "memory", "sweep", "noise"]);
    }

    [Theory]
    [MemberData(nameof(RemovedArgv))]
    public void OldTopLevelConfigPath_NoLongerParses(string[] argv)
    {
        var parseResult = CliCommandTree.BuildFullRootCommand().Parse(argv);

        parseResult.Errors.ShouldNotBeEmpty($"'{string.Join(' ', argv)}' still parses");
    }

    /// <summary>The deprecated alias goes with the no-migration ruling (§5.2).</summary>
    [Fact]
    public void WatchScopeAlias_IsGone()
    {
        var parseResult = CliCommandTree.BuildFullRootCommand().Parse(["settings", "watch", "scope", "list", "*"]);

        parseResult.Errors.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("watch", "registered")]
    [InlineData("extract", "prune")]
    [InlineData("noise", "entries")]
    public void OperationVerb_StaysTopLevel(string family, string verb)
    {
        var parseResult = CliCommandTree.BuildFullRootCommand().Parse([family, verb]);

        parseResult.Errors.Select(e => e.Message).ShouldBeEmpty();
        parseResult.CommandResult.Command.Name.ShouldBe(verb);
    }

    [Theory]
    [InlineData("embedding set local")]
    [InlineData("embedding set openai text-embedding-3-small")]
    [InlineData("code set default")]
    [InlineData("code set local /tmp")]
    public void ModelSet_StaysTopLevel(string tail)
    {
        var parseResult = CliCommandTree.BuildFullRootCommand().Parse(["model", .. tail.Split(' ')]);

        parseResult.Errors.Select(e => e.Message).ShouldBeEmpty();
    }

    /// <summary>
    ///     The gate that tells a split from a rename: every leaf still outside `settings`, minus the
    ///     declared opt-outs, is dispatched and must write no configuration at all.
    /// </summary>
    [Fact]
    public async Task NoConfigurationWriteRemainsReachableOutsideSettings()
    {
        var root = CliCommandTree.BuildFullRootCommand();
        var outside = LeafPaths(root, [])
            .Select(l => l.Path)
            .Where(path => !path.StartsWith("settings", StringComparison.Ordinal))
            .Except(WriteOptOuts, StringComparer.Ordinal)
            .ToArray();

        outside.ShouldNotBeEmpty();
        foreach (var path in outside)
        {
            var store = new FakeConfigStore();
            var commands = TestData.CreateConfigCommands(
                store,
                watch: new WatchCommands(new FakeWatchStore()),
                extract: new ExtractCommands(new EmptyOrphanQueueStore()),
                noiseEntries: new NoiseEntriesCommands(NoOpNoiseEntryStore.Instance),
                projectIds: new ProjectIdCommands(Substitute.For<IProjectDirectory>()),
                decisions: new DecisionCommands(new FakeDecisionClient()),
                share: new ShareCommands(EmptyCandidates()));

            var (exit, _, err) = await CliRun.RunAsync([.. path.Split(' '), .. RequiredArguments.GetValueOrDefault(path, [])], commands);

            if (path.StartsWith("decisions ", StringComparison.Ordinal))
            {
                exit.ShouldNotBe(ErrorCode.Internal.Unexpected, $"'{path}' did not run its handler to a named outcome: {err}");
            }

            store.Settings.ShouldBeEmpty($"'{path}' wrote configuration outside settings");
            store.Configured.ShouldBeNull($"'{path}' reconfigured the embedder outside settings");
        }
    }

    private static IPromotionCandidates EmptyCandidates()
    {
        var candidates = Substitute.For<IPromotionCandidates>();
        candidates.ListAsync(default, default, default, default, default).ReturnsForAnyArgs(new PromotionCandidateList([]));
        candidates.RejectAsync(default!, default, default).ReturnsForAnyArgs(new PromotionRejectResult(0));
        return candidates;
    }

    /// <summary>
    ///     Every executable path under the command, as space-joined argv. A command with its own
    ///     action is a path too, even when it also has children (`serve`).
    /// </summary>
    private static IEnumerable<(string Path, Command Command)> LeafPaths(Command command, IReadOnlyList<string> path)
    {
        var children = command.Children.OfType<Command>().ToArray();
        if (path.Count > 0 && (children.Length == 0 || command.Action is not null))
        {
            yield return (string.Join(' ', path), command);
        }

        foreach (var child in children)
        {
            foreach (var leaf in LeafPaths(child, [.. path, child.Name]))
            {
                yield return leaf;
            }
        }
    }

    private sealed class EmptyOrphanQueueStore : IPromotionQueuePruneStore
    {
        public Task<PromotionQueueOrphanReport> ReportPruneOrphansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PromotionQueueOrphanReport(0, new Dictionary<string, int>(StringComparer.Ordinal)));

        public Task RequestPruneOrphansAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
