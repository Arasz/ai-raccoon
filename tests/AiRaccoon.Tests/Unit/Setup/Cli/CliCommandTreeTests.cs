using System.CommandLine;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Setup.Cli;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup.Cli;

/// <summary>
///     Pins the CLI surface contract of the extracted command-tree component: the full
///     root exposes exactly the verb families, the launch root exposes the launch options
///     and no verbs (the verb-less re-parse fallback in CliArgs.Parse depends on it).
/// </summary>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public class CliCommandTreeTests
{
    /// <summary>
    ///     AC1 — `ai-raccoon settings metrics --help` lists the three set verbs (one per
    ///     settings-backed knob: buffer capacity, flush interval, retention) plus list. Fixes the defect
    ///     the 1.20.0 manual checklist found (#352): metrics was the only settings-backed subsystem with
    ///     no CLI family at all.
    /// </summary>
    [Fact]
    public void MetricsCommand_ExposesSetVerbsAndList()
    {
        var metrics = SettingsFamily("metrics");

        metrics.Children.OfType<Command>().Select(c => c.Name)
            .ShouldBe(["buffer-capacity", "flush-interval", "retention", "list"]);
    }

    private static Command SettingsFamily(string name) =>
        CliCommandTree.BuildFullRootCommand().Children.OfType<Command>().Single(c => c.Name == "settings")
            .Children.OfType<Command>().Single(c => c.Name == name);

    /// <summary>
    ///     `repair reingest --help` must describe requesting the server, not a manual fallback.
    ///     `--apply` only ever requests the server apply it; the help text must say that, and
    ///     must not advertise a CLI-only manual fallback as the normal case.
    /// </summary>
    [Fact]
    public void RepairReingestCommand_DescribesRequestingTheServer_NotAManualFallback()
    {
        var reingest = CommandAt("repair").Children.OfType<Command>().Single(c => c.Name == "reingest");
        var description = reingest.Description.ShouldNotBeNull();

        description.ShouldContain("server");
        description.ShouldContain("--apply");
        description.ShouldNotContain("embed_deferred_entries");
        description.ShouldNotContain("no server running");
    }

    [Fact]
    public void RepairApplyOptions_DescribeRequestingTheServer_NotWritingLocally()
    {
        var repair = CommandAt("repair");
        var reingestApply = repair.Children.OfType<Command>().Single(c => c.Name == "reingest")
            .Children.OfType<Option>().Single(o => o.Name == "--apply");
        var chunkIndexApply = repair.Children.OfType<Command>().Single(c => c.Name == "chunk-index")
            .Children.OfType<Option>().Single(o => o.Name == "--apply");
        var projectIdsApply = repair.Children.OfType<Command>().Single(c => c.Name == "project-ids")
            .Children.OfType<Option>().Single(o => o.Name == "--apply");

        reingestApply.Description.ShouldNotBeNull().ShouldContain("server");
        chunkIndexApply.Description.ShouldNotBeNull().ShouldContain("server");
        projectIdsApply.Description.ShouldNotBeNull().ShouldContain("server");
    }

    [Fact]
    public void ProjectIdsMapHelp_DescribesTheDefaultAndExplicitOverride()
    {
        var map = CommandAt("repair").Children.OfType<Command>().Single(c => c.Name == "project-ids")
            .Children.OfType<Option>().Single(o => o.Name == "--map");

        map.HelpName.ShouldBe("path");
        map.Description.ShouldNotBeNull().ShouldContain("<data-root>/project-id-map.json");
        map.Description.ShouldContain("override");
        map.Description.ShouldContain("empty map");
    }

    [Fact]
    public void RepairAndDoctorHelpText_IsSelfContainedAndShort()
    {
        var repair = CommandAt("repair");
        var chunkIndex = repair.Children.OfType<Command>().Single(c => c.Name == "chunk-index");
        var reingest = repair.Children.OfType<Command>().Single(c => c.Name == "reingest");
        var projectIds = repair.Children.OfType<Command>().Single(c => c.Name == "project-ids");
        var doctor = CommandAt("doctor");

        foreach (var description in new[] { repair.Description, chunkIndex.Description, reingest.Description, projectIds.Description, doctor.Description })
        {
            var value = description!;
            value.ShouldNotContain("ADR-");
            value.ShouldNotContain("GH #");
            value.ShouldNotContain("embed_deferred_entries");
            value.Length.ShouldBeLessThan(220);
        }

        chunkIndex.Description!.ShouldContain("document order");
        reingest.Description!.ShouldContain("unreproducible");
        projectIds.Description!.ShouldContain("folds");
        doctor.Description!.ShouldContain("read-only");
    }

    [Fact]
    public void EmbeddingDeviceHelpText_NamesEveryDeviceAndIsShort()
    {
        var description = CommandAt("settings model device").Description!;

        foreach (var device in EmbeddingDeviceSetting.Values)
        {
            description.ShouldContain(device);
        }

        description.ShouldNotContain("ADR-");
        description.Length.ShouldBeLessThan(220);
    }

    [Fact]
    public void ServeCommand_ExposesServeOptions()
    {
        var root = CliCommandTree.BuildFullRootCommand();

        var serve = root.Children.OfType<Command>().Single(c => c.Name == "serve");
        serve.Children.OfType<Option>().ShouldContain(CliCommandTree.ServePortOption);
        serve.Children.OfType<Option>().ShouldContain(CliCommandTree.ServeIdleTimeoutOption);
        serve.Children.OfType<Option>().ShouldContain(CliCommandTree.ServeMcpEntryOption);
        serve.Children.OfType<Option>().ShouldContain(CliCommandTree.ServeFormatOption);
    }

    [Fact]
    public void ServeCommand_ExposesObservabilitySubcommand()
    {
        var root = CliCommandTree.BuildFullRootCommand();

        var serve = root.Children.OfType<Command>().Single(c => c.Name == "serve");
        var observability = serve.Children.OfType<Command>().SingleOrDefault(c => c.Name == "observability");
        observability.ShouldNotBeNull();
        observability.Children.OfType<Option>().ShouldContain(CliCommandTree.ObservabilityPortOption);
    }

    /// <summary>
    ///     The help entry has to say what each kind prints: the verb is the only place a user
    ///     learns that `counters` names the server's own instruments and `pid` prints a bare id.
    /// </summary>
    [Fact]
    public void ObservabilityCommand_HelpNamesWhatEachKindPrints()
    {
        var root = CliCommandTree.BuildFullRootCommand();
        var serve = root.Children.OfType<Command>().Single(c => c.Name == "serve");
        var observability = serve.Children.OfType<Command>().Single(c => c.Name == "observability");

        var description = observability.Description.ShouldNotBeNull();
        foreach (var kind in new[] { "counters", "trace", "otlp", "pid" })
        {
            description.ShouldContain(kind);
        }

        // ADR-0167 caps the listed line, so the parent names the verb and the argument carries the
        // pairing: a keyword soup would satisfy a "names the kinds" check and still not be help.
        description.ShouldContain("monitoring");

        var kindArgument = observability.Arguments.OfType<Argument<string>>().Single();
        var kindDescription = kindArgument.Description.ShouldNotBeNull();
        foreach (var kind in new[] { "counters", "trace", "otlp", "pid" })
        {
            kindDescription.ShouldContain(kind);
        }

        // Each kind says which tool it names, so the argument pairs kind to yield.
        foreach (var pair in new[]
                 {
                     "counters: dotnet-counters",
                     "trace: dotnet-trace",
                     "otlp: the endpoint",
                     "pid: the process id"
                 })
        {
            kindDescription.ShouldContain(pair);
        }
    }

    /// <summary>
    ///     The root help is where a user looks first: the `serve` entry has to name the monitoring
    ///     verb, or `ai-raccoon serve observability --help` is a command nobody finds.
    /// </summary>
    [Fact]
    public void ServeEntryInTheRootHelp_NamesTheMonitoringVerb()
    {
        var root = CliCommandTree.BuildFullRootCommand();
        var serve = root.Children.OfType<Command>().Single(c => c.Name == "serve");

        var description = serve.Description.ShouldNotBeNull();
        description.ShouldContain("observability");
        description.ShouldContain("monitoring");
        description.Length.ShouldBeLessThan(220);
    }

    [Fact]
    public void ServeCommand_DeclaresAnAction_SoBareServeParses()
    {
        var root = CliCommandTree.BuildFullRootCommand();

        var serve = root.Children.OfType<Command>().Single(c => c.Name == "serve");
        serve.Action.ShouldNotBeNull();
    }

    [Fact]
    public void LaunchRoot_ExposesLaunchOptionsAndNoVerbs()
    {
        var root = CliCommandTree.BuildLaunchRootCommand();

        var options = root.Children.OfType<Option>().Select(o => o.Name).ToArray();
        options.ShouldContain("--transport");
        options.ShouldContain("--data-root");
        options.ShouldContain("--install-scope");
        root.Children.OfType<Command>().ShouldBeEmpty();
    }

    [Fact]
    public void LaunchRoot_ExposesTheSharedLaunchPortOption()
    {
        var root = CliCommandTree.BuildLaunchRootCommand();

        root.Children.OfType<Option>().ShouldContain(CliCommandTree.LaunchPortOption);
    }

    /// <summary>
    ///     ADR-0167: one spelling per verb. `reset`, `unset` and `remove` each resolve only where one
    ///     of them is the verb's own name, and no command carries a second name. Derived from the tree,
    ///     so a new alias fails here the moment it is added.
    /// </summary>
    [Fact]
    public void NoCommandCarriesANameAlias()
    {
        var withAliases = AllCommands(CliCommandTree.BuildFullRootCommand())
            .Where(c => c.Aliases.Count > 0)
            .Select(c => $"{c.Name} -> {string.Join(", ", c.Aliases)}")
            .ToArray();

        withAliases.ShouldBeEmpty();
    }

    private static Command CommandAt(string path)
    {
        var current = (Command)CliCommandTree.BuildFullRootCommand();
        foreach (var segment in path.Split(' '))
        {
            current = current.Children.OfType<Command>().Single(c => c.Name == segment);
        }

        return current;
    }

    private static IEnumerable<Command> AllCommands(Command root) => root.Children.OfType<Command>().SelectMany(child => AllCommands(child).Prepend(child));

    /// <summary>
    ///     ADR-0167 keeps one read verb per node, spelled `list`, and a `show` spelling no longer
    ///     resolves anywhere — a script written against the old spelling fails loudly instead of
    ///     silently reading something else.
    /// </summary>
    [Theory]
    [InlineData("settings security access")]
    [InlineData("settings watch")]
    [InlineData("settings maintenance store")]
    [InlineData("settings metrics")]
    [InlineData("settings maintenance memory")]
    [InlineData("settings model")]
    [InlineData("settings maintenance sweep")]
    [InlineData("settings sync")]
    [InlineData("settings maintenance noise")]
    [InlineData("settings search")]
    [InlineData("settings search fusion")]
    [InlineData("settings search guard")]
    [InlineData("encryption")]
    public void ShowSpelling_NoLongerResolves(string verbPath)
    {
        var parseResult = CliCommandTree.BuildFullRootCommand().Parse([.. verbPath.Split(' '), "show"]);

        parseResult.Errors.ShouldNotBeEmpty($"'{verbPath} show' still parses");
    }

    /// <summary>Every one of those nodes answers `list`, which is the read verb ADR-0167 keeps.</summary>
    [Theory]
    [InlineData("settings security access")]
    [InlineData("settings watch")]
    [InlineData("settings maintenance store")]
    [InlineData("settings metrics")]
    [InlineData("settings maintenance memory")]
    [InlineData("settings model")]
    [InlineData("settings maintenance sweep")]
    [InlineData("settings sync")]
    [InlineData("settings maintenance noise")]
    [InlineData("settings search")]
    [InlineData("settings search fusion")]
    [InlineData("settings search guard")]
    [InlineData("encryption")]
    public void List_IsTheOnlyReadVerb(string verbPath)
    {
        var parseResult = CliCommandTree.BuildFullRootCommand().Parse([.. verbPath.Split(' '), "list"]);

        parseResult.Errors.Select(e => e.Message).ShouldBeEmpty();
        parseResult.CommandResult.Command.Name.ShouldBe("list");
    }
}
