using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Projects;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Setup.Cli.Commands;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup.Cli;

/// <summary>
///     Package F loop state-machine tests (D5): `repair project-ids --apply` is derive→commit-
///     request→poll→reap→re-derive until done. The fake <see cref="IRepairStore" /> serves scripted
///     census sequences (the stand-in for the server applying requests between polls); the loop
///     never opens the bank itself — ADR-0075. All runs use zero-delay loop options so no test
///     ever sleeps for the ~15s production poll interval.
/// </summary>
/// <para>
///     RED-proof ledger (Package F lane): the file was written test-first against missing
///     production APIs — the initial build failed on P3PendingNote/RepairLoopOptions/
///     PassReceiptEventId and the commands' 2-arg constructor (all 8 tests demanded
///     nonexistent surface); two test-code slips were fixed without weakening assertions.
///     Per-test behavior mutations were not recorded by the lane — each test pins its behavior
///     through the scripted census sequence it serves (converge / live-writer / pinned-only /
///     stuck / reads-only / queue-only x2 / bounds).
/// </para>
[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class ProjectIdsRepairLoopTests
{
    /// <summary>The P3 clause those two alias rows produce, spelled out where the verdicts assert it.</summary>
    private const string P3Armed = "P3 armed (2 alias, 0 dropped)";

    private static readonly Dictionary<string, string> LoopTranscripts = new(StringComparer.Ordinal)
    {
        ["converges"] = """
                        exit 0; requests 2; reports 3
                        project-ids repair: 3 id(s) censused — 2 fold, 0 drop (test residue), 0 retire (registered, empty), 0 need a human to attribute, 1 need nothing (already correct or empty). Request will be queued for the server.
                        project-ids repair: 2 id(s) own entries with no projects-table registration.
                        project-ids repair: 'a' owns 2 entries (0 NULL-context, fold), 0 queued — folds to 'w'
                        project-ids repair: 'b' owns 2 entries (0 NULL-context, fold), 0 queued — folds to 'w'
                        project-ids repair: pass 1/3 — derived 2 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                        project-ids repair: pass 1/3 — reaped: moved 2 row(s); census totals 4 → 4 entries.
                        project-ids repair: pass 2/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                        project-ids repair: pass 2/3 — reaped: moved 2 row(s); census totals 4 → 4 entries.
                        project-ids repair: summary — converged: 0 fold, 0 drop, 0 retire, 0 unresolved, 0 pinned, P3 armed (2 alias, 0 dropped).
                        """,
        ["writers-active"] = """
                             exit 38; requests 3; reports 4
                             project-ids repair: 2 id(s) censused — 1 fold, 0 drop (test residue), 0 retire (registered, empty), 0 need a human to attribute, 1 need nothing (already correct or empty). Request will be queued for the server.
                             project-ids repair: 1 id(s) own entries with no projects-table registration.
                             project-ids repair: 'a' owns 2 entries (0 NULL-context, fold), 0 queued — folds to 'w'
                             project-ids repair: pass 1/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                             project-ids repair: pass 1/3 — reaped: moved 0 row(s); census totals 2 → 4 entries.
                             project-ids repair: pass 1/3 — census totals grew (2 → 4); writers are active under folded ids — quiesce writers, then the loop re-checks.
                             project-ids repair: pass 2/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                             project-ids repair: pass 2/3 — reaped: moved 0 row(s); census totals 4 → 6 entries.
                             project-ids repair: pass 2/3 — census totals grew (4 → 6); writers are active under folded ids — quiesce writers, then the loop re-checks.
                             project-ids repair: pass 3/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                             project-ids repair: pass 3/3 — reaped: moved 0 row(s); census totals 6 → 8 entries.
                             project-ids repair: pass 3/3 — census totals grew (6 → 8); writers are active under folded ids — quiesce writers, then the loop re-checks.
                             project-ids repair: summary — writers-active: 1 fold, 0 drop, 0 retire, 0 unresolved, 0 pinned — census totals grew 2 → 8 entries across 3 pass(es); quiesce writers under folded ids ('a'), then re-run 'repair project-ids'.
                             """,
        ["bound-without-growth"] = """
                                   exit 37; requests 3; reports 4
                                   project-ids repair: 2 id(s) censused — 1 fold, 0 drop (test residue), 0 retire (registered, empty), 0 need a human to attribute, 1 need nothing (already correct or empty). Request will be queued for the server.
                                   project-ids repair: 1 id(s) own entries with no projects-table registration.
                                   project-ids repair: 'a' owns 4 entries (0 NULL-context, fold), 0 queued — folds to 'w'
                                   project-ids repair: pass 1/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                                   project-ids repair: pass 1/3 — reaped: moved 1 row(s); census totals 4 → 4 entries.
                                   project-ids repair: pass 2/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                                   project-ids repair: pass 2/3 — reaped: moved 1 row(s); census totals 4 → 4 entries.
                                   project-ids repair: pass 3/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                                   project-ids repair: pass 3/3 — reaped: moved 1 row(s); census totals 4 → 4 entries.
                                   project-ids repair: summary — stuck: 1 fold, 0 drop, 0 retire, 0 unresolved, 0 pinned — still actionable after 3 pass(es) with no census growth; quiesce writers under folded ids and check the server log for the job receipt, then re-run.
                                   """,
        ["new-loser-appears"] = """
                                exit 0; requests 2; reports 3
                                project-ids repair: 2 id(s) censused — 1 fold, 0 drop (test residue), 0 retire (registered, empty), 0 need a human to attribute, 1 need nothing (already correct or empty). Request will be queued for the server.
                                project-ids repair: 1 id(s) own entries with no projects-table registration.
                                project-ids repair: 'a' owns 2 entries (0 NULL-context, fold), 0 queued — folds to 'w'
                                project-ids repair: pass 1/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                                project-ids repair: pass 1/3 — reaped: moved 2 row(s); census totals 2 → 4 entries.
                                project-ids repair: pass 1/3 — census totals grew (2 → 4); writers are active under folded ids — quiesce writers, then the loop re-checks.
                                project-ids repair: pass 2/3 — derived 1 fold, 0 drop, 0 retire; request committed; the server applies it on its next maintenance poll (~15s).
                                project-ids repair: pass 2/3 — reaped: moved 2 row(s); census totals 4 → 4 entries.
                                project-ids repair: summary — converged: 0 fold, 0 drop, 0 retire, 0 unresolved, 0 pinned, P3 armed (2 alias, 0 dropped).
                                """
    };

    /// <summary>
    ///     The durable map an applied bank holds under the test map ('a' and 'b' fold to 'w'):
    ///     every fake census carries it, so the D6 (iv) clause reads real rows instead of a
    ///     constant — the same two aliases <see cref="TempScope" /> writes to disk.
    /// </summary>
    private static readonly ProjectIdAliasEntry[] DurableAliases =
        [new("a", "w"), new("b", "w")];

    /// <summary>
    ///     F AC(1): one invocation converges a quiesced multi-pass bank — two folds drain over two
    ///     passes (proving the loop re-derives instead of single-shotting), then the D6 converged
    ///     line closes the run.
    /// </summary>
    [Fact]
    public async Task Loop_QuiescedMultiPass_Converges()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore(
        [
            Report(("a", 2), ("b", 2), ("w", 0)),
            Report(("b", 2), ("w", 2)),
            Report(("w", 4))
        ]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot);

        store.RequestCalls.ShouldBe(2, "two passes each commit one request; the converged re-derive commits none");
        stdout.ShouldContain("pass 1");
        stdout.ShouldContain("pass 2");
        stdout.ShouldContain("moved");
        LastNonEmptyLine(stdout).ShouldBe(
            $"project-ids repair: summary — converged: 0 fold, 0 drop, 0 retire, 0 unresolved, 0 pinned, {P3Armed}.");
    }

    /// <summary>
    ///     F AC(2): a live writer keeps census totals growing — the loop runs to its pass bound,
    ///     reports writers-active with quiesce guidance, and never claims a false converged.
    /// </summary>
    [Fact]
    public async Task Loop_LiveWriter_EndsWritersActiveWithQuiesceGuidance_AndExitsRepairWritersActive()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore(
        [
            Report(("a", 2), ("w", 0)),
            Report(("a", 2), ("w", 2)),
            Report(("a", 2), ("w", 4)),
            Report(("a", 2), ("w", 6)),
            Report(("a", 2), ("w", 8))
        ]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot,
            ErrorCode.Bank.RepairWritersActive);

        store.RequestCalls.ShouldBe(
            ProjectIdsRepairCommands.RepairLoopOptions.Test.MaxPasses,
            "writers-active loops to the pass bound instead of converging or going stuck");
        stdout.ShouldContain("writers-active");
        stdout.ShouldContain("quiesce");
        stdout.ShouldNotContain("converged");
        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — writers-active:");
    }

    /// <summary>
    ///     F1 no-blind-request rule (review #614): the loop re-derives FIRST, so a pinned-only
    ///     plan reports pinned-only without committing a (possibly empty) repair_requests row.
    /// </summary>
    [Fact]
    public async Task Loop_PinnedOnly_CommitsNoRequest_ReportsPinnedOnly()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([PinnedOnlyReport()]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot);

        store.RequestCalls.ShouldBe(0, "a pinned-only first derive commits nothing");
        store.ReportCalls.ShouldBe(1, "nothing to request means nothing to poll — one derive, then the verdict");
        LastNonEmptyLine(stdout).ShouldBe(
            $"project-ids repair: summary — pinned-only: 0 fold, 0 drop, 0 retire, 0 unresolved, 2 pinned (pinned-shared-only: 'a', pinned-telemetry-only: 't'), {P3Armed}.");
    }

    /// <summary>
    ///     F1 stuck class: an identical actionable set across 2 passes with zero rows moved aborts
    ///     with a diagnosis naming the stuck ids — and commits no second request onto the pile.
    /// </summary>
    [Fact]
    public async Task Loop_IdenticalActionableZeroMoved_AbortsStuck_WithDiagnosis_AndExitsRepairStuck()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([Report(("a", 2), ("w", 0))]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot,
            ErrorCode.Bank.RepairStuck);

        store.RequestCalls.ShouldBe(1, "the stuck verdict fires before a second blind request piles on");
        stdout.ShouldContain("stuck");
        stdout.ShouldContain("'a'");
        stdout.ShouldContain("zero rows moved");
        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — stuck:");
    }

    /// <summary>The server stamps finished_at some polls after the commit: no verdict prints before it does.</summary>
    [Fact]
    public async Task Apply_DoesNotReportSettledWhileTheRequestIsOpen()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore(
        [
            Report(("a", 2), ("w", 0)),
            Open(Report(("w", 2))),
            Open(Report(("w", 2))),
            Report(("w", 2))
        ]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot);

        var firstVerdict = stdout.IndexOf("summary — converged", StringComparison.Ordinal);
        firstVerdict.ShouldBeGreaterThan(-1);
        store.ReportCalls.ShouldBe(4, "the verdict waits for the read that reports the request closed");
        stdout.Split("reaped:").Length.ShouldBe(2, "one pass reaps once, after the request closed");
    }

    [Fact]
    public async Task Apply_KeepsPollingUntilTheRequestCloses()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore(
        [
            Report(("a", 2), ("w", 0)),
            Open(Report(("a", 2), ("w", 0))),
            Open(Report(("a", 2), ("w", 0))),
            Open(Report(("a", 1), ("w", 1))),
            Report(("w", 2))
        ]);

        await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot);

        store.RequestCalls.ShouldBe(1);
        store.ReportCalls.ShouldBe(5, "one initial read plus a read per poll until the request closes");
    }

    [Fact]
    public async Task Apply_BudgetSpentWithRequestOpen_Exits37NamingTheServer()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([Report(("a", 2), ("w", 0)), Open(Report(("a", 2), ("w", 0)))]);
        var options = new ProjectIdsRepairCommands.RepairLoopOptions(3, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(30));

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot,
            ErrorCode.Bank.RepairStuck, options);

        stdout.ShouldContain("the server has not finished");
        stdout.ShouldNotContain("summary — converged");
        stdout.ShouldNotContain("summary — pinned-only");
        // A request still open at the budget is not a completed pass: no reaped or census verdict.
        stdout.ShouldNotContain("reaped");
        stdout.ShouldNotContain("census totals");
    }

    /// <summary>A request left open by an earlier run must not hang or change a settled census.</summary>
    [Fact]
    public async Task Apply_StaleOpenRequestAtPassZero_EndsAsToday()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([Open(Report(("w", 2)))]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot);

        store.RequestCalls.ShouldBe(0);
        store.ReportCalls.ShouldBe(1);
        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — converged:");
    }

    private static ProjectIdCensusReport Open(ProjectIdCensusReport report) => report with { RepairOpen = true };

    /// <summary>
    ///     F AC(3) / ADR-0075: the loop issues requests plus reads only — it constructs against a
    ///     fake implementing exactly <see cref="IRepairStore" /> (no bank surface exists to write),
    ///     and its constructor takes nothing that could open the bank from the CLI process.
    /// </summary>
    [Fact]
    public async Task Loop_UsesOnlyRepairStoreReadsAndRequests()
    {
        using var scope = new TempScope();
        SequenceRepairStore store = new([Report(("w", 1))]);

        await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot);

        store.ReportCalls.ShouldBeGreaterThan(0);
        typeof(ProjectIdsRepairCommands).GetConstructors().ShouldHaveSingleItem();
        foreach (var parameter in typeof(ProjectIdsRepairCommands).GetConstructors()[0].GetParameters())
        {
            (parameter.IsOptional
             || parameter.ParameterType == typeof(IRepairStore)
             || parameter.ParameterType == typeof(ProjectIdsRepairCommands.RepairLoopOptions)
             || parameter.ParameterType == typeof(TimeProvider)).ShouldBeTrue(
                $"CLI commands stay read-and-request-only: unexpected constructor dependency {parameter.ParameterType.Name}");
        }
    }

    /// <summary>
    ///     A run that hits the pass bound with no census growth is stuck, not writers-active: the
    ///     other stop the bound produces.
    /// </summary>
    [Fact]
    public async Task Loop_BoundReachedWithoutGrowth_ExitsRepairStuck()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore(
        [
            Report(("a", 4), ("w", 0)),
            Report(("a", 3), ("w", 1)),
            Report(("a", 2), ("w", 2)),
            Report(("a", 1), ("w", 3)),
            Report(("a", 1), ("w", 3))
        ]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot,
            ErrorCode.Bank.RepairStuck);

        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — stuck:");
    }

    /// <summary>
    ///     Converged except for an id only a person can attribute: under --apply that is a failure
    ///     the machine cannot clear, so it exits RepairAttentionNeeded.
    /// </summary>
    [Fact]
    public async Task Loop_ConvergedButAnIdNeedsAHuman_ExitsRepairAttentionNeeded()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([Report(("w", 2), ("stray", 3))]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--apply", "--map", scope.MapPath], store, scope.DataRoot,
            ErrorCode.Bank.RepairAttentionNeeded);

        store.RequestCalls.ShouldBe(0, "nothing is actionable, so nothing is committed");
        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — attention needed:");
    }

    [Fact]
    public async Task QueueOnly_ConvergedButAnIdNeedsAHuman_ExitsRepairAttentionNeeded()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([Report(("w", 2), ("stray", 3))]);

        var stdout = await RunLoopAsync(
            ["repair", "project-ids", "--apply", "--queue-only", "--map", scope.MapPath], store, scope.DataRoot,
            ErrorCode.Bank.RepairAttentionNeeded);

        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — attention needed:");
    }

    /// <summary>A dry run only reports: the same attention-needed outcome still exits 0.</summary>
    [Fact]
    public async Task DryRun_ConvergedButAnIdNeedsAHuman_StillExitsSuccess()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([Report(("w", 2), ("stray", 3))]);

        var stdout = await RunLoopAsync(["repair", "project-ids", "--map", scope.MapPath], store, scope.DataRoot);

        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — attention needed:");
    }

    /// <summary>
    ///     F1 escape hatch: --queue-only preserves fire-and-forget — one derive, one request,
    ///     no reaping, and the in-progress D6 line.
    /// </summary>
    [Fact]
    public async Task QueueOnly_CommitsOnceAndExitsWithoutReaping()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([Report(("a", 2), ("w", 0))]);

        var stdout = await RunLoopAsync(
            ["repair", "project-ids", "--apply", "--queue-only", "--map", scope.MapPath], store, scope.DataRoot);

        store.RequestCalls.ShouldBe(1);
        store.ReportCalls.ShouldBe(1, "queue-only never re-derives — it queues and exits");
        stdout.ShouldNotContain("pass 1");
        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — repair in progress:");
    }

    /// <summary>F1 + no-blind-request: --queue-only on a pinned-only plan still commits nothing.</summary>
    [Fact]
    public async Task QueueOnly_PinnedOnly_CommitsNoRequest()
    {
        using var scope = new TempScope();
        var store = new SequenceRepairStore([PinnedOnlyReport()]);

        var stdout = await RunLoopAsync(
            ["repair", "project-ids", "--apply", "--queue-only", "--map", scope.MapPath], store, scope.DataRoot);

        store.RequestCalls.ShouldBe(0);
        LastNonEmptyLine(stdout).ShouldStartWith("project-ids repair: summary — pinned-only:");
    }

    /// <summary>
    ///     The F1 bound, pinned by reasoning: one server maintenance poll is ~15s (H7), so each
    ///     pass waits one poll; ≤10 passes cap the repair_requests rows at ten and the wall clock
    ///     near three minutes, with a 10-minute total backstop for loaded machines.
    /// </summary>
    [Fact]
    public void LoopOptions_Defaults_BoundTheLoop()
    {
        var defaults = ProjectIdsRepairCommands.RepairLoopOptions.Default;

        defaults.MaxPasses.ShouldBe(10);
        defaults.PollInterval.ShouldBe(TimeSpan.FromSeconds(15));
        defaults.TotalBudget.ShouldBe(TimeSpan.FromMinutes(10));
    }

    /// <summary>
    ///     A census row owning project-scope entries under the test map's aliases: the alias
    ///     target 'w' is canonical (needs nothing), every other id folds to it.
    /// </summary>
    public static TheoryData<string> LoopScenarios() => ["converges", "writers-active", "bound-without-growth", "new-loser-appears"];

    /// <summary>Every line of the loop's multi-pass runs, in order: the pins a restructured loop must keep.</summary>
    [Theory]
    [MemberData(nameof(LoopScenarios))]
    public async Task Loop_Transcript_IsUnchanged(string scenario)
    {
        using var scope = new TempScope();
        ProjectIdCensusReport[] snapshots = scenario switch
        {
            "converges" => [Report(("a", 2), ("b", 2), ("w", 0)), Report(("b", 2), ("w", 2)), Report(("w", 4))],
            "writers-active" => [Report(("a", 2), ("w", 0)), Report(("a", 2), ("w", 2)), Report(("a", 2), ("w", 4)), Report(("a", 2), ("w", 6))],
            "bound-without-growth" => [Report(("a", 4), ("w", 0)), Report(("a", 3), ("w", 1)), Report(("a", 2), ("w", 2)), Report(("a", 1), ("w", 3))],
            // Moved rows count against the plan the pass committed for, not the re-derived one.
            "new-loser-appears" => [Report(("a", 2), ("w", 0)), Report(("b", 2), ("w", 2)), Report(("w", 4))],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var store = new SequenceRepairStore(snapshots);
        CliArgs.TryParse(["repair", "project-ids", "--apply", "--map", scope.MapPath], out var parsed).ShouldBeTrue();
        var stdout = new StringWriter();

        var exit = await new ProjectIdsRepairCommands(store, ProjectIdsRepairCommands.RepairLoopOptions.Test, TimeProvider.System)
            .RunAsync(parsed!.ParsedCliArgs, scope.DataRoot, new StandardStreams(TextReader.Null, stdout, new StringWriter()),
                TestContext.Current.CancellationToken);

        var actual = $"exit {exit}; requests {store.RequestCalls}; reports {store.ReportCalls}\n{stdout}".Replace("\r\n", "\n");
        if (Environment.GetEnvironmentVariable("REPAIR_TRANSCRIPT_DUMP") is { } dump)
        {
            Directory.CreateDirectory(dump);
            await File.WriteAllTextAsync(Path.Combine(dump, $"loop-{scenario}.txt"), actual, TestContext.Current.CancellationToken);
        }

        actual.TrimEnd().ShouldBe(LoopTranscripts[scenario].TrimEnd());
    }

    private static ProjectIdCensusReport Report(params (string Id, long Entries)[] rows) =>
        new(
            rows.Select(entry => new ProjectIdCensusRow(
                entry.Id, false, null, entry.Entries, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [])).ToList(),
            0, 0, 0, 0, [], DurableAliases, []);

    /// <summary>
    ///     Pinned-only under the test map: 'w' canonical, 'a' shared-only, 't' telemetry-only —
    ///     zero actionable, two pins.
    /// </summary>
    private static ProjectIdCensusReport PinnedOnlyReport() =>
        new(
        [
            new ProjectIdCensusRow("w", false, null, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []),
            new ProjectIdCensusRow("a", false, null, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []),
            new ProjectIdCensusRow("t", false, null, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, [])
        ], 0, 0, 0, 0, [], DurableAliases, []);

    private static string LastNonEmptyLine(string stdout) => stdout.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).Last();

    private static async Task<string> RunLoopAsync(string[] argv, IRepairStore store, string dataRoot,
        int expectedExit = ErrorCode.Ok.Success, ProjectIdsRepairCommands.RepairLoopOptions? options = null)
    {
        CliArgs.TryParse(argv, out var parsed).ShouldBeTrue();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await new ProjectIdsRepairCommands(
                store, options ?? ProjectIdsRepairCommands.RepairLoopOptions.Test, TimeProvider.System)
            .RunAsync(parsed!.ParsedCliArgs, dataRoot,
                new StandardStreams(TextReader.Null, stdout, stderr), TestContext.Current.CancellationToken);
        exit.ShouldBe(expectedExit, $"stdout: {stdout}\nstderr: {stderr}");
        return stdout.ToString();
    }

    /// <summary>
    ///     An <see cref="IRepairStore" /> scripted with census snapshots: each report call serves
    ///     the next snapshot (the last repeats — the server at rest), each request call is counted.
    ///     Implements exactly <see cref="IRepairStore" /> — the ADR-0075 half of the contract.
    /// </summary>
    private sealed class SequenceRepairStore(IReadOnlyList<ProjectIdCensusReport> snapshots) : IRepairStore
    {
        private int _served;

        public int ReportCalls { get; private set; }

        public int RequestCalls { get; private set; }

        public string? LastMapJson { get; private set; }

        public Task<ProjectIdCensusReport> ReportProjectIdsAsync(CancellationToken cancellationToken = default)
        {
            ReportCalls++;
            var snapshot = snapshots[Math.Min(_served, snapshots.Count - 1)];
            _served++;
            return Task.FromResult(snapshot);
        }

        public Task RequestRepairAsync(RepairKind kind, CancellationToken cancellationToken = default, string? projectIdsMapJson = null)
        {
            kind.ShouldBe(RepairKind.ProjectIds);
            RequestCalls++;
            LastMapJson = projectIdsMapJson;
            return Task.CompletedTask;
        }

        public Task<ReingestRepairReport> ReportReingestAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("project-ids loop tests never ask for the reingest report");

        public Task<ChunkIndexRepairReport> ReportChunkIndexAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("project-ids loop tests never ask for the chunk-index report");
    }

    private sealed class TempScope : IDisposable
    {
        public TempScope()
        {
            Directory.CreateDirectory(DataRoot);
            // 'w' is canonical; 'a' and 'b' fold to it. 't' is unmapped on purpose: owning
            // only telemetry it pins telemetry-only instead of going unresolved (D3).
            var map = new ProjectIdAliasMap(
                [new ProjectIdAliasEntry("a", "w"), new ProjectIdAliasEntry("b", "w")],
                ["w"],
                []);
            MapPath = Path.Combine(DataRoot, "map.json");
            File.WriteAllText(MapPath, map.ToJson(indented: true));
        }

        public string DataRoot { get; } = Path.Combine(Path.GetTempPath(), $"repair-loop-test-{Guid.CreateVersion7():N}");

        public string MapPath { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(DataRoot))
                {
                    Directory.Delete(DataRoot, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
