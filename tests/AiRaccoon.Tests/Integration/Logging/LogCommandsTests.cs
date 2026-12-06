using AiRaccoon.Core.Setup;
using System.CommandLine;
using System.Text.Json;
using AiRaccoon.Core.Observability;
using AiRaccoon.Core.Projects;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Observability;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Sync;
using AiRaccoon.Observability;
using AiRaccoon.Setup.Cli;
using AiRaccoon.Setup.Cli.Commands;
using AiRaccoon.Setup.Logging;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tests.Unit.Observability;
using AiRaccoon.Tests.Unit.Projects;
using AiRaccoon.Tests.Unit.Setup;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using Shouldly;
using xRetry.v3;
using Xunit;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     Tests <c>logs dump</c> and <c>logs prune</c> against temporary banks. It checks read-only
///     behavior, secret redaction, metric joins, and use of the shared retention service.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
[Collection(ProjectIdAliasDefaultCollection.Name)]
public sealed class LogCommandsTests : IDisposable
{
    /// <summary>The 32 lowercase hexadecimal form produced by <c>Activity.TraceId</c>.</summary>
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private const string OtherTraceId = "0af7651916cd43dd8448eb211c80319c";

    /// <summary>More metrics rows than one trace may print, so the cap and its elision line both show.</summary>
    private const int DenseTraceMetrics = 237;

    /// <summary>The per-trace metric cap the reader sees, read from the one named constant.</summary>
    private const int Cap = LogCommands.MaxMetricsPerTrace;

    private const string SqliteReadOnly = "8";

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dataRoot = TestData.CreateTempRoot("airaccoon-log-commands");
    private readonly SqliteConnectionFactory _factory;
    private readonly InfrastructureOptions _options;
    private readonly FakeTimeProvider _time = new(FixedNow);

    public LogCommandsTests()
    {
        _options = TestData.CreateInfrastructureOptions(_dataRoot);
        _factory = new SqliteConnectionFactory(_options, NullKeyProvider.Resolver(_options));
    }

    public void Dispose() => TestData.DeleteTempRoot(_dataRoot);

    private LogCommands CreateCommands() =>
        new(
            _factory,
            NullKeyProvider.Resolver(_options),
            new LogRetentionService(_time),
            new SecretValuesReader(),
            NullLogger<LogCommands>.Instance);

    private Task<(int Exit, string Out, string Err)> Run(params string[] args) => CliRun.RunAsync(args, TestData.CreateConfigCommands(new FakeConfigStore(), logs: CreateCommands()));

    /// <summary>
    ///     TRAP 1: row counts do not prove read-only. A v24 bank has no log tables, so a verb that
    ///     calls <c>MemorySchema.EnsureAsync</c> writes <c>user_version</c> 24 → 25 and creates three
    ///     tables and three indexes, all while every row count stays identical. The bank is held open
    ///     by a second connection, as the server holds it.
    /// </summary>
    [RetryFact]
    public async Task Dump_OnABankHeldOpenByAServer_WritesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var bankPath = await CreateV24BankAsync(ct);
        var walPath = $"{bankPath}-wal";

        await using var server = await OpenReadWriteAsync(bankPath, ct);
        await server.ExecuteAsync(new CommandDefinition(
            "INSERT INTO settings (key, value) VALUES ('server.row', 'kept') ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            cancellationToken: ct));

        var versionBefore = await ReadUserVersionAsync(server, ct);
        var inventoryBefore = await ReadInventoryAsync(server, ct);
        var walBefore = WalLength(walPath);

        var (exit, _, err) = await Run("logs", "dump");

        // The WAL length is read before anything else opens the file, or the opening itself could
        // checkpoint it and the measurement would describe the reader, not the verb.
        var walAfter = WalLength(walPath);

        // Read the post-state on a NEW connection. The held connection keeps its own page cache,
        // so `PRAGMA user_version` and `sqlite_master` can answer from a stale header even after
        // another process committed a schema change — the first version of this test proved the
        // verb did not write while a deliberately migrating verb stayed green through it.
        await using var after = await OpenReadWriteAsync(bankPath, ct);

        versionBefore.ShouldBe(24, "the fixture must be a v24 bank, or the assertion below proves nothing");
        (await ReadUserVersionAsync(after, ct)).ShouldBe(versionBefore,
            "the read-only verb must not migrate the bank: MemorySchema.EnsureAsync would stamp v25 here");
        (await ReadInventoryAsync(after, ct)).ShouldBe(inventoryBefore,
            "no object may be created or dropped by a verb that only reads — the v25 log tables above all");
        walAfter.ShouldBe(walBefore, "a verb that writes nothing appends no WAL frames");

        exit.ShouldBe(ErrorCode.Bank.SchemaMismatch, err);
        err.ShouldContain($"{ToolName.Command} serve");
        err.ShouldNotContain("no such table");

        // The connection the command itself opens refuses the write, which is the property the
        // three reads above only infer.
        await using var own = await LogCommands.OpenBankReadOnlyAsync(bankPath, null, ct);
        var refused = await Should.ThrowAsync<SqliteException>(() => own.ExecuteAsync(
            new CommandDefinition("INSERT INTO settings (key, value) VALUES ('abuse', 'x')", cancellationToken: ct)));
        refused.SqliteErrorCode.ShouldBe(int.Parse(SqliteReadOnly), "SQLITE_READONLY");
    }

    /// <summary>
    ///     TRAP 2: redaction by key is not enough, and a hand-kept secret list is already wrong.
    ///     Every key <see cref="SecretSettingsKeys" /> names has its value scrubbed out of the printed
    ///     message, exception text and snapshot body — including <c>embedding.apiKey</c>, which a
    ///     name-suffix rule misses. Rows written before the write-time scrub existed still carry the
    ///     plaintext, so the print path must scrub too.
    /// </summary>
    [RetryFact]
    public async Task Dump_RedactsEverySecretValue()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);

        var secrets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EmbeddingSettingsKeys.ApiKey] = "api-key-NEEDLE-0f13",
            [SyncSettingsKeys.AccessKey] = "access-key-NEEDLE-77a4",
            [SyncSettingsKeys.SecretKey] = "secret-key-NEEDLE-b210",
            [SyncSettingsKeys.ConnectionString] = "connection-NEEDLE-5c6d"
        };
        foreach (var (key, value) in secrets)
        {
            await ExecuteAsync(ct, "INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { key, value });
        }

        // An older row: written before the store scrubbed on write, so the plaintext is still in it.
        // apiKey rides in the message bare, and the connection string inside a SqliteException text —
        // the two shapes suffix matching and key matching both miss on their own.
        await ExecuteAsync(ct,
            """
            INSERT INTO log_entries (recorded_at, level, event_id, category, message, exception_type, exception_text,
                                     project_id, trace_id, span_id, app_version, snapshot_id)
            VALUES (@recordedAt, 'Error', 975, 'AiRaccoon.Infrastructure.Logging.SqliteLogStore',
                    @message, 'Microsoft.Data.Sqlite.SqliteException', @exceptionText,
                    'p1', @traceId, NULL, '2.10.4', 1)
            """,
            new
            {
                recordedAt = FixedNow.ToUnixTimeSeconds(),
                message = $"embedding endpoint refused key {secrets[EmbeddingSettingsKeys.ApiKey]} while syncing",
                exceptionText =
                    $"Microsoft.Data.Sqlite.SqliteException: unable to open database '{secrets[SyncSettingsKeys.ConnectionString]}'",
                traceId = TraceId
            });

        await ExecuteAsync(ct,
            "INSERT INTO log_settings_snapshots (id, hash, captured_at, body) VALUES (1, 'old', @capturedAt, @body)",
            new
            {
                capturedAt = FixedNow.ToUnixTimeSeconds(),
                body = $"{{\"{EmbeddingSettingsKeys.ApiKey}\":\"{secrets[EmbeddingSettingsKeys.ApiKey]}\"}}"
            });

        var (exit, outp, err) = await Run("logs", "dump");

        exit.ShouldBe(ErrorCode.Ok.Success, err);
        // A dump that prints nothing leaks nothing, so the entry must still be there with the
        // secret excised from inside it.
        outp.ShouldContain("embedding endpoint refused key");
        outp.ShouldContain("[redacted]");
        foreach (var (key, value) in secrets)
        {
            // The message names the key, so a failure says which one escaped.
            outp.ShouldNotContain(value);
        }
    }

    /// <summary>
    ///     Prints each entry with its stack, app version, snapshot, and metrics for the same trace.
    ///     Metrics from another trace must stay out of the entry's block.
    /// </summary>
    [RetryFact]
    public async Task Dump_PrintsEachEntryWithItsMetricsRows()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await ExecuteAsync(ct, "INSERT INTO settings (key, value) VALUES ('retrieval.rrfK', '60')");
        await ExecuteAsync(ct,
            "INSERT INTO log_settings_snapshots (id, hash, captured_at, body) VALUES (7, 'h7', @capturedAt, @body)",
            new { capturedAt = FixedNow.ToUnixTimeSeconds(), body = """{"retrieval.rrfK":"60"}""" });
        await ExecuteAsync(ct,
            """
            INSERT INTO log_entries (recorded_at, level, event_id, category, message, exception_type, exception_text,
                                     project_id, trace_id, span_id, app_version, snapshot_id)
            VALUES (@recordedAt, 'Error', 976, 'AiRaccoon.Infrastructure.Logging.LogFlusher',
                    'flush pass failed', 'System.InvalidOperationException',
                    @exceptionText, 'p1', @traceId, '00f067aa0ba902b7', '2.10.4', 7)
            """,
            new
            {
                recordedAt = FixedNow.ToUnixTimeSeconds(),
                exceptionText =
                    "System.InvalidOperationException: flush pass failed\n   at AiRaccoon.Infrastructure.Logging.LogFlusher.FlushAsync(Int32 rows) in LogFlusher.cs:line 88",
                traceId = TraceId
            });
        await InsertMetricAsync(ct, "search.vector", TraceId);
        await InsertMetricAsync(ct, "search.fts", OtherTraceId);

        var (exit, outp, err) = await Run("logs", "dump");

        exit.ShouldBe(ErrorCode.Ok.Success, err);
        outp.ShouldContain("Error");
        outp.ShouldContain("event=976");
        outp.ShouldContain("flush pass failed");
        outp.ShouldContain("LogFlusher.cs:line 88");
        outp.ShouldContain("app=2.10.4");
        outp.ShouldContain("snapshot=7");
        outp.ShouldContain("search.vector");
        outp.ShouldContain("snapshot 7");

        var entryLine = outp.IndexOf("event=976", StringComparison.Ordinal);
        outp.IndexOf("search.vector", StringComparison.Ordinal).ShouldBeGreaterThan(entryLine,
            "the metrics rows belong to this entry's block, not a separate listing");
        outp.ShouldNotContain("search.fts");
    }

    /// <summary>
    ///     <c>--limit</c> bounds ENTRIES, and the metrics join hangs off every trace the page names: one
    ///     dense trace can own thousands of <c>metrics</c> rows, so an uncapped join walks most of a
    ///     151k-row table from a verb an operator runs by hand. The cap prints the rows it kept and one
    ///     line naming the remainder — silence is worse than a bound, because a reader cannot tell a
    ///     quiet trace from a truncated one.
    ///     <para>
    ///         The cap and the omission count are PER TRACE, so a second trace on the same page is what
    ///         proves it: its two rows are kept whole, and neither its rows nor its total reaches the
    ///         dense trace's omission line.
    ///     </para>
    /// </summary>
    [RetryFact]
    public async Task Dump_CapsMetricRowsPerTrace_AndNamesWhatItElided()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await InsertLogRowAsync(ct, FixedNow, TraceId, "dense trace failure");
        await InsertDenseMetricsAsync(ct, TraceId, DenseTraceMetrics);

        const int quietTraceRows = 2;
        await InsertLogRowAsync(ct, FixedNow.AddSeconds(-30), OtherTraceId, "quiet trace failure");
        await InsertMetricAsync(ct, "other.trace.one", OtherTraceId);
        await InsertMetricAsync(ct, "other.trace.two", OtherTraceId);

        var (exit, outp, err) = await Run("logs", "dump");

        exit.ShouldBe(ErrorCode.Ok.Success, err);
        var printedMetricLines = outp.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains("(counter)", StringComparison.Ordinal))
            .ToArray();
        printedMetricLines.Length.ShouldBe(Cap + quietTraceRows,
            "the cap applies per trace: the dense trace is cut at the cap and the second trace keeps every row it owns");

        var omissionLines = outp.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains("more rows omitted", StringComparison.Ordinal))
            .Select(line => line.Trim())
            .ToArray();
        // The number first: it is the claim a per-trace count makes, and the line count alone would be
        // satisfied by a wrong number. The dense trace prints first (newest recorded_at).
        omissionLines.ShouldNotBeEmpty("a truncated trace must say so, or a reader cannot tell it from a quiet one");
        omissionLines[0].ShouldBe($"... {DenseTraceMetrics - Cap} more rows omitted (cap {Cap} per trace)",
            "the omission is the cut trace's own total minus the cap; a count taken over every fetched row names a different number");
        omissionLines.Length.ShouldBe(1, "only the trace that was cut says anything — a quiet trace stays silent");

        outp.ShouldContain("other.trace.one");
        outp.ShouldContain("other.trace.two");
        outp.ShouldNotContain($"{DenseTraceMetrics + quietTraceRows - Cap} more rows omitted",
            customMessage: "the second trace's rows are not the dense trace's omission");
    }

    /// <summary>
    ///     Every flag, one row of argv each, against one fixed three-row set: each flag must bound the
    ///     page it names, and <c>--limit 0</c> must be refused rather than answered. Without this the
    ///     flags were reachable only through whichever combination a review happened to write, so an
    ///     option wired to the wrong predicate (or to nothing) had no test that could fail.
    /// </summary>
    [RetryTheory]
    [InlineData("--since 2026-12-03T00:00:00Z", "row-mid|row-new", "row-old", ErrorCode.Ok.Success)]
    [InlineData("--until 2026-12-03T00:00:00Z", "row-old", "row-mid|row-new", ErrorCode.Ok.Success)]
    [InlineData("--level Warning", "row-mid", "row-old|row-new", ErrorCode.Ok.Success)]
    [InlineData("--project-id p2", "row-mid", "row-old|row-new", ErrorCode.Ok.Success)]
    [InlineData("--trace-id 0af7651916cd43dd8448eb211c80319c", "row-old", "row-mid|row-new", ErrorCode.Ok.Success)]
    [InlineData("--limit 2", "row-new|row-mid", "row-old", ErrorCode.Ok.Success)]
    [InlineData("--limit 0", "", "row-old|row-mid|row-new", ErrorCode.Usage.InvalidValue)]
    [InlineData("--since 1000000d", "", "row-old|row-mid|row-new", ErrorCode.Usage.InvalidValue)]
    [InlineData("--since 99999999d", "", "row-old|row-mid|row-new", ErrorCode.Usage.InvalidValue)]
    [InlineData("--until 99999999d", "", "row-old|row-mid|row-new", ErrorCode.Usage.InvalidValue)]
    public async Task Dump_EachFlagBoundsThePageItPrints(string argv, string mustShow, string mustNotShow,
        int expectedExit)
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await InsertFilterFixtureAsync(ct);

        var flags = argv.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var (exit, outp, err) = await Run(["logs", "dump", .. flags]);

        exit.ShouldBe(expectedExit, err);

        if (expectedExit != ErrorCode.Ok.Success)
        {
            // A refused request names the flag that was wrong. It must never answer "no entries":
            // an impossible request and a quiet bank are different facts, and conflating them hides
            // the typo the operator actually made.
            err.ShouldContain("logs dump:", customMessage: "the refusal names the command that rejected the request");
            err.ShouldContain(flags[0], customMessage: $"the refusal names the flag that was wrong: {err}");
            outp.ShouldNotContain("no log entries matched",
                customMessage: "a refused request is not an empty page");
            foreach (var message in mustNotShow.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                outp.ShouldNotContain(message, customMessage: $"{argv} refused, so it must print no row at all");
            }

            return;
        }

        outp.ShouldContain($"{ToolName.Command} logs dump:", customMessage: "the dump ran, so it printed its page");
        foreach (var message in mustShow.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            outp.ShouldContain(message, customMessage: $"{argv} must keep '{message}'");
        }

        foreach (var message in mustNotShow.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            outp.ShouldNotContain(message, customMessage: $"{argv} must exclude '{message}'");
        }
    }

    /// <summary>
    ///     A reversed window cannot be answered. It used to be answered: the composed predicate matched
    ///     no row and the verb printed "no log entries matched", which reads as a quiet bank and hides
    ///     the swapped bounds — the operator's actual mistake.
    /// </summary>
    [RetryFact]
    public async Task Dump_WithAReversedWindow_IsRefusedRatherThanReportedEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await InsertFilterFixtureAsync(ct);

        var (exit, outp, err) = await Run("logs", "dump", "--since", "2026-12-05T00:00:00Z", "--until",
            "2026-12-01T00:00:00Z");

        exit.ShouldBe(ErrorCode.Usage.InvalidValue, err);
        err.ShouldContain("--since");
        err.ShouldContain("--until");
        outp.ShouldNotContain("no log entries matched", customMessage: "an impossible window is not an empty bank");
        outp.ShouldBeEmpty("a refused request prints no page");
    }

    /// <summary>
    ///     TRAP 4's second half: <c>--clean</c> on a read-only verb is a trap, so pruning is its own
    ///     verb. It calls <see cref="LogRetentionService" />, whose 14-day window is what decides the
    ///     rows — a second implementation would keep its own rule, and the injected clock is how that
    ///     shows: an in-window row survives, and the same row goes once the service's clock passes it.
    /// </summary>
    [RetryFact]
    public async Task Prune_IsASeparateVerb_AndRollsUpWhatItDeletes()
    {
        var ct = TestContext.Current.CancellationToken;

        CliCommandTree.BuildFullRootCommand().Children.OfType<Command>().ShouldContain(c => c.Name == "logs");
        var logs = CliCommandTree.BuildFullRootCommand().Children.OfType<Command>().Single(c => c.Name == "logs");
        var dump = logs.Children.OfType<Command>().Single(c => c.Name == "dump");
        dump.Children.OfType<Option>().ShouldNotContain(o => o.Name == "--clean");
        logs.Children.OfType<Command>().ShouldContain(c => c.Name == "prune");

        await SeedV25BankAsync(ct);
        await InsertLogRowAsync(ct, FixedNow.AddDays(-1), TraceId, "recent failure");
        await InsertLogRowAsync(ct, FixedNow.AddDays(-20), OtherTraceId, "old failure");

        var (inWindowExit, inWindowOut, inWindowErr) = await Run("logs", "prune");

        inWindowExit.ShouldBe(ErrorCode.Ok.Success, inWindowErr);
        inWindowOut.ShouldContain("deleted");
        var afterInWindow = await ReadLogMessagesAsync(ct);
        afterInWindow.ShouldBe(["recent failure"], "a row inside the service's 14-day window survives");

        // Move only the injected clock. Nothing else changes, so the row can move from kept to
        // deleted for exactly one reason: LogRetentionService's own window made the decision.
        _time.Advance(TimeSpan.FromDays(20));

        var (exit, outp, err) = await Run("logs", "prune");

        exit.ShouldBe(ErrorCode.Ok.Success, err);
        outp.ShouldContain("deleted 1");
        (await ReadLogMessagesAsync(ct)).ShouldBeEmpty();

        await using var connection = await OpenReadWriteAsync(_factory.BankPath, ct);
        var rolledUp = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM log_aggregates WHERE count = 1 AND level = 'Error'", cancellationToken: ct));
        rolledUp.ShouldBe(2, "every deleted row was rolled up first — by the service, not a second rule");
    }

    /// <summary>
    ///     TRAP 3: <c>logs dump</c> skips <c>EnsureAsync</c> on purpose, so on a v24 bank the log
    ///     tables do not exist. A downgraded operator — the first person to meet this, because v25 is
    ///     a one-way door — must read a remedy, not <c>SqliteException: no such table</c>.
    /// </summary>
    [RetryFact]
    public async Task Dump_OnAnUnmigratedBank_NamesTheRemedy()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateV24BankAsync(ct);

        var (exit, outp, err) = await Run("logs", "dump");

        exit.ShouldBe(ErrorCode.Bank.SchemaMismatch);
        outp.ShouldBeEmpty();
        // A raw SQLite message is not a remedy.
        err.ShouldNotContain("no such table");
        err.ShouldNotContain("SqliteException");
        err.ShouldContain($"{ToolName.Command}:  logs dump:");
        err.ShouldNotContain("{CommandName}");
        err.ShouldContain($"{ToolName.Command} serve");
        err.ShouldContain("upgrade");
        err.ShouldContain("v25");
    }

    /// <summary>
    ///     The query planner, not the row count, is what proves the window is cheap: an
    ///     <c>OR</c>-wrapped predicate cannot be seeked through, so <c>--since</c> used to sort the
    ///     whole live table before the <c>LIMIT</c>. The composed SQL is planned against the real v25
    ///     bank, and the same request is then run through the verb to show the filter still filters.
    /// </summary>
    [RetryFact]
    public async Task Dump_WithASince_SeeksThroughTheRecordedAtIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await InsertLogRowAsync(ct, FixedNow, TraceId, "recent failure");
        await InsertLogRowAsync(ct, FixedNow.AddDays(-3), OtherTraceId, "old failure");

        var request = new LogCommands.DumpRequest(FixedNow.AddDays(-1), null, null, null, null, 100);
        var (sql, parameters) = LogCommands.BuildDumpQuery(request);

        await using var connection = await _factory.OpenBankAsync(ct);
        var planRows = await connection.QueryAsync<PlanRow>(new CommandDefinition(
            $"EXPLAIN QUERY PLAN {sql}", parameters, cancellationToken: ct));
        var plan = string.Join('\n', planRows.Select(row => row.Detail));

        plan.ShouldContain("SEARCH log_entries USING INDEX idx_log_entries_recorded_at",
            customMessage: $"a windowed dump must seek, not sort the whole live table; the plan was:\n{plan}");
        plan.ShouldNotContain("SCAN log_entries", customMessage: plan);

        var (exit, outp, err) = await Run("logs", "dump", "--since", "2026-12-04T12:00:00Z");

        exit.ShouldBe(ErrorCode.Ok.Success, err);
        outp.ShouldContain("recent failure");
        outp.ShouldNotContain("old failure", customMessage: "the composed predicate still bounds the window");
    }

    /// <summary>
    ///     A degraded open runs the digest-gated <c>Ddl</c> before it decides the bank is unhealthy,
    ///     so it creates the log tables and then skips the v25 rung: the bank carries <c>log_entries</c>
    ///     but still reads version 24, without <c>metrics.trace_id</c>. Keying the remedy on the table
    ///     existing made both verbs fail with "could not read the log tables" instead of the documented
    ///     remedy. The stored version is the only fact that says which rung ran.
    /// </summary>
    [RetryFact]
    public async Task DumpAndPrune_OnAV24BankThatCarriesTheLogTables_StillNameTheRemedy()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        // The half-built v25 a degraded open leaves behind: the tables exist, the version did not move.
        await ExecuteAsync(ct, "PRAGMA user_version = 24; PRAGMA application_id = 0");

        var (dumpExit, dumpOut, dumpErr) = await Run("logs", "dump");

        dumpExit.ShouldBe(ErrorCode.Bank.SchemaMismatch, dumpErr);
        dumpOut.ShouldBeEmpty();
        dumpErr.ShouldContain("schema v24");
        dumpErr.ShouldContain("v25");
        dumpErr.ShouldNotContain("could not read the log tables");

        var (pruneExit, _, pruneErr) = await Run("logs", "prune");

        pruneExit.ShouldBe(ErrorCode.Bank.SchemaMismatch, pruneErr);
        pruneErr.ShouldContain("schema v24");
        pruneErr.ShouldNotContain("could not prune the log tables");
    }

    [RetryTheory]
    [InlineData("dump")]
    [InlineData("prune")]
    public async Task ADamagedBank_IsNamedAsUnreadable_ByBothVerbs(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.GetDirectoryName(_factory.BankPath)!);
        await File.WriteAllTextAsync(_factory.BankPath, new string('x', 4096), ct);

        var (exit, _, err) = await Run(["logs", verb]);

        exit.ShouldBe(ErrorCode.Bank.Corrupted, err);
        err.ShouldContain("not a readable SQLite database");
    }

    /// <summary>The full v25 shape — what a served bank looks like — created through the factory.</summary>
    private async Task SeedV25BankAsync(CancellationToken ct)
    {
        await using var connection = await _factory.OpenBankAsync(ct);
        (await ReadUserVersionAsync(connection, ct)).ShouldBe(MemorySchema.CurrentVersion);
    }

    /// <summary>
    ///     A genuine v24 bank: the v25 shape built, then the three log tables dropped and the
    ///     version and digest rolled back, so the fixture cannot self-heal through the digest gate.
    /// </summary>
    private async Task<string> CreateV24BankAsync(CancellationToken ct)
    {
        await using (var connection = await _factory.OpenBankAsync(ct))
        {
            foreach (var table in new[] { "log_entries", "log_aggregates", "log_settings_snapshots" })
            {
                await connection.ExecuteAsync(new CommandDefinition($"DROP TABLE IF EXISTS {table}", cancellationToken: ct));
            }

            await connection.ExecuteAsync(new CommandDefinition("PRAGMA user_version = 24", cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("PRAGMA application_id = 0", cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO settings (key, value) VALUES ('server.row', 'v24') ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                cancellationToken: ct));
        }

        return _factory.BankPath;
    }

    /// <summary>A plain connection: it must never run <c>MemorySchema.EnsureAsync</c>, or the fixture would be migrated.</summary>
    private static async Task<SqliteConnection> OpenReadWriteAsync(string bankPath, CancellationToken ct)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = bankPath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        await connection.OpenAsync(ct);
        return connection;
    }

    private async Task ExecuteAsync(CancellationToken ct, string sql, object? parameters = null)
    {
        await using var connection = await _factory.OpenBankAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    /// <summary>
    ///     Three rows, one per shape the flags select on: distinct instants, levels and project ids, and
    ///     a trace id shared by two of them. <c>row-mid</c> is the row exactly one flag names alone, so
    ///     a flag wired to nothing (or to the wrong predicate) cannot answer with the whole page.
    /// </summary>
    private async Task InsertFilterFixtureAsync(CancellationToken ct)
    {
        await InsertFilterRowAsync(ct, FixedNow.AddDays(-3), "Error", "p1", OtherTraceId, "row-old");
        await InsertFilterRowAsync(ct, FixedNow.AddDays(-1), "Warning", "p2", TraceId, "row-mid");
        await InsertFilterRowAsync(ct, FixedNow, "Error", "p1", TraceId, "row-new");
    }

    private Task InsertFilterRowAsync(CancellationToken ct, DateTimeOffset recordedAt, string level,
        string projectId, string traceId, string message) => InsertFilterMembersAsync(ct, recordedAt, level, [projectId], traceId, message);

    private Task InsertFilterMembersAsync(CancellationToken ct, DateTimeOffset recordedAt, string level,
        string[] projectIds, string traceId, string message) =>
        ExecuteAsync(ct,
            """
            INSERT INTO log_entries (recorded_at, level, event_id, category, message, exception_type, exception_text,
                                     project_id, trace_id, span_id, app_version, snapshot_id)
            VALUES (@recordedAt, @level, 975, 'Test.Category', @message, NULL, NULL, @projectId, @traceId, NULL, '2.10.4', NULL)
            """,
            new { recordedAt = recordedAt.ToUnixTimeSeconds(), level, projectId = JsonSerializer.Serialize(projectIds), traceId, message });

    [RetryFact]
    public async Task Dump_ProjectIdFilter_MatchesCommaIdsAndMembersExactly()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await InsertFilterRowAsync(ct, FixedNow, "Error", "a,b", TraceId, "single-comma-id");
        await InsertFilterRowAsync(ct, FixedNow, "Error", "a", TraceId, "single-a-id");
        await InsertFilterMembersAsync(ct, FixedNow, "Error", ["a", "b"], TraceId, "encoded-separate-members");
        await InsertFilterMembersAsync(ct, FixedNow, "Error", ["a,b", "c"], TraceId, "encoded-comma-member");
        await InsertFilterMembersAsync(ct, FixedNow, "Error", ["a", "b,c"], TraceId, "encoded-adjacent-member");
        await InsertFilterRowAsync(ct, FixedNow, "Error", "[\"a\",\"b\"]", TraceId, "json-like-id");

        var (commaExit, commaOut, commaErr) = await Run("logs", "dump", "--project-id", "a,b");

        commaExit.ShouldBe(ErrorCode.Ok.Success, commaErr);
        commaOut.ShouldContain("single-comma-id");
        commaOut.ShouldContain("encoded-comma-member");
        commaOut.ShouldNotContain("single-a-id");
        commaOut.ShouldNotContain("encoded-separate-members");
        commaOut.ShouldNotContain("encoded-adjacent-member");

        var (singleExit, singleOut, singleErr) = await Run("logs", "dump", "--project-id", "a");

        singleExit.ShouldBe(ErrorCode.Ok.Success, singleErr);
        singleOut.ShouldContain("single-a-id");
        singleOut.ShouldContain("encoded-separate-members");
        singleOut.ShouldContain("encoded-adjacent-member");
        singleOut.ShouldNotContain("single-comma-id");
        singleOut.ShouldNotContain("encoded-comma-member");
        singleOut.ShouldNotContain("json-like-id");

        var (adjacentExit, adjacentOut, adjacentErr) = await Run("logs", "dump", "--project-id", "b,c");

        adjacentExit.ShouldBe(ErrorCode.Ok.Success, adjacentErr);
        adjacentOut.ShouldContain("encoded-adjacent-member");
        adjacentOut.ShouldNotContain("encoded-comma-member");
        adjacentOut.ShouldNotContain("encoded-separate-members");

        var (jsonExit, jsonOut, jsonErr) = await Run("logs", "dump", "--project-id", "[\"a\",\"b\"]");
        jsonExit.ShouldBe(ErrorCode.Ok.Success, jsonErr);
        jsonOut.ShouldContain("json-like-id");
        jsonOut.ShouldNotContain("encoded-separate-members");
        jsonOut.ShouldNotContain("single-a-id");
    }

    [RetryTheory]
    [InlineData("p1", "exact-prefix-row", "longer-prefix-row")]
    [InlineData("p10", "longer-prefix-row", "exact-prefix-row")]
    [InlineData("Acme", "uppercase-row", "lowercase-row")]
    [InlineData("acme", "lowercase-row", "uppercase-row")]
    public async Task Dump_ProjectIdFilter_DistinguishesPrefixesAndCase(string projectId, string expected, string excluded)
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await InsertFilterRowAsync(ct, FixedNow, "Error", "p1", TraceId, "exact-prefix-row");
        await InsertFilterRowAsync(ct, FixedNow, "Error", "p10", TraceId, "longer-prefix-row");
        await InsertFilterRowAsync(ct, FixedNow, "Error", "Acme", TraceId, "uppercase-row");
        await InsertFilterRowAsync(ct, FixedNow, "Error", "acme", TraceId, "lowercase-row");
        await ExecuteAsync(ct, "INSERT INTO log_entries (recorded_at, level, category, message, app_version) VALUES (@at, 'Error', 'Test', 'unattributed-row', '2.10.4')",
            new { at = FixedNow.ToUnixTimeSeconds() });

        var (exit, output, error) = await Run("logs", "dump", "--project-id", projectId);
        exit.ShouldBe(ErrorCode.Ok.Success, error);
        output.ShouldContain(expected);
        output.ShouldNotContain(excluded);
        output.ShouldNotContain("unattributed-row");
    }

    [RetryFact]
    public async Task Dump_ProjectIdFilter_FoldsGuidSpellingsAndBankAliases()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await using (var connection = await _factory.OpenBankAsync(ct))
        {
            await ProjectIdAliases.PersistAppliedAsync(connection,
                new ProjectIdAliasMap([new ProjectIdAliasEntry("log-alias", "log-winner")], [], []),
                FixedNow.ToUnixTimeSeconds(), ct);
        }

        const string canonicalGuid = "0199a1b2-0000-7000-8000-0000000000c1";
        const string xGuid = "{0x0199a1b2,0x0000,0x7000,{0x80,0x00,0x00,0x00,0x00,0x00,0x00,0xc1}}";
        await InsertFilterRowAsync(ct, FixedNow, "Error", canonicalGuid, TraceId, "canonical-guid-row");
        await InsertFilterRowAsync(ct, FixedNow, "Error", "log-winner", TraceId, "canonical-alias-row");
        await InsertFilterMembersAsync(ct, FixedNow, "Error", [canonicalGuid, "log-winner"], TraceId, "multi-guid-alias-row");

        await using var held = await OpenReadWriteAsync(_factory.BankPath, ct);
        var versionBefore = await ReadUserVersionAsync(held, ct);
        var inventoryBefore = await ReadInventoryAsync(held, ct);
        var bankBefore = await File.ReadAllBytesAsync(_factory.BankPath, ct);
        var walPath = $"{_factory.BankPath}-wal";
        var walBefore = File.Exists(walPath) ? await File.ReadAllBytesAsync(walPath, ct) : null;

        var (guidExit, guidOut, guidErr) = await Run("logs", "dump", "--project-id", xGuid);

        guidExit.ShouldBe(ErrorCode.Ok.Success, guidErr);
        guidOut.ShouldContain("canonical-guid-row");
        guidOut.ShouldContain("multi-guid-alias-row");
        guidOut.ShouldNotContain("canonical-alias-row");

        var (aliasExit, aliasOut, aliasErr) = await Run("logs", "dump", "--project-id", "log-alias");

        aliasExit.ShouldBe(ErrorCode.Ok.Success, aliasErr);
        aliasOut.ShouldContain("canonical-alias-row");
        aliasOut.ShouldContain("multi-guid-alias-row");
        aliasOut.ShouldNotContain("canonical-guid-row");
        (await File.ReadAllBytesAsync(_factory.BankPath, ct)).ShouldBe(bankBefore);
        var walAfter = File.Exists(walPath) ? await File.ReadAllBytesAsync(walPath, ct) : null;
        walAfter.ShouldBe(walBefore);
        await using var after = await OpenReadWriteAsync(_factory.BankPath, ct);
        (await ReadUserVersionAsync(after, ct)).ShouldBe(versionBefore);
        (await ReadInventoryAsync(after, ct)).ShouldBe(inventoryBefore);
        (await after.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT winner FROM project_id_aliases WHERE alias = 'log-alias'", cancellationToken: ct))).ShouldBe("log-winner");
    }

    [RetryTheory]
    [InlineData("old-name")]
    [InlineData("new-name")]
    public async Task Dump_ProjectIdFilter_FindsRowsStoredUnderAnAliasBeforeItExisted(string asked)
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await InsertFilterMembersAsync(ct, FixedNow, "Error", ["old-name"], TraceId, "before-the-alias-row");
        await using (var connection = await _factory.OpenBankAsync(ct))
        {
            await ProjectIdAliases.PersistAppliedAsync(connection,
                new ProjectIdAliasMap([new ProjectIdAliasEntry("old-name", "new-name")], [], []),
                FixedNow.ToUnixTimeSeconds(), ct);
        }

        var (exit, output, error) = await Run("logs", "dump", "--project-id", asked);

        exit.ShouldBe(ErrorCode.Ok.Success, error);
        output.ShouldContain("before-the-alias-row");
    }

    [RetryFact]
    public async Task Dump_ProjectIdFilter_ReadsEntriesWrittenByToolTelemetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await SeedV25BankAsync(ct);
        await using (var connection = await _factory.OpenBankAsync(ct))
        {
            await ProjectIdAliases.PersistAppliedAsync(connection,
                new ProjectIdAliasMap([new ProjectIdAliasEntry("end-to-end-alias", "end-to-end-winner")], [], []),
                FixedNow.ToUnixTimeSeconds(), ct);
        }

        var buffer = new LogBuffer(16);
        var stamp = new AssemblyBuildStamp(typeof(BankLogLoggerProvider).Assembly);
        using var provider = new BankLogLoggerProvider(buffer, new LogLevelFloor(), stamp, _time);
        var logger = provider.CreateLogger("Test.ToolCall");
        var metrics = new ToolCallMetrics(SharedTraceContext.Current);
        var single = new Dictionary<string, JsonElement> { ["projectId"] = JsonSerializer.SerializeToElement("a,b") };
        const string xGuid = "{0x0199a1b2,0x0000,0x7000,{0x80,0x00,0x00,0x00,0x00,0x00,0x00,0xc1}}";
        var multi = new Dictionary<string, JsonElement>
        {
            ["projectIds"] = JsonSerializer.SerializeToElement(new[] { "a", "b", "end-to-end-alias", xGuid })
        };

        await ToolTelemetry.RecordAsync(metrics, "query", single, _ =>
        {
            logger.LogWarning("single-comma-entry");
            return ValueTask.FromResult(new CallToolResult());
        }, ct);
        ProjectIdAliasMap.ReplaceDefault(new ProjectIdAliasMap(
            [new ProjectIdAliasEntry("end-to-end-alias", "end-to-end-winner")], [], []));
        try
        {
            await ToolTelemetry.RecordAsync(metrics, "trigger_memory_sharing", multi, _ =>
            {
                logger.LogWarning("multi-entry");
                return ValueTask.FromResult(new CallToolResult());
            }, ct);
            foreach (var (id, message) in new[] { ("end-to-end-alias", "scalar-alias-entry"), (xGuid, "scalar-guid-entry") })
            {
                var args = new Dictionary<string, JsonElement> { ["projectId"] = JsonSerializer.SerializeToElement(id) };
                await ToolTelemetry.RecordAsync(metrics, "query", args, _ =>
                {
                    logger.LogWarning("{Message}", message);
                    return ValueTask.FromResult(new CallToolResult());
                }, ct);
            }
        }
        finally
        {
            ProjectIdAliasMap.ResetDefault();
        }

        var entries = buffer.DrainUpTo(10);
        entries.Count.ShouldBe(4);
        JsonSerializer.Deserialize<string[]>(entries.Single(entry => entry.Message == "multi-entry").ProjectId!)
            .ShouldBe(["a", "b", "end-to-end-winner", "0199a1b2-0000-7000-8000-0000000000c1"]);
        JsonSerializer.Deserialize<string[]>(entries.Single(entry => entry.Message == "scalar-alias-entry").ProjectId!)
            .ShouldBe(["end-to-end-winner"]);
        JsonSerializer.Deserialize<string[]>(entries.Single(entry => entry.Message == "scalar-guid-entry").ProjectId!)
            .ShouldBe(["0199a1b2-0000-7000-8000-0000000000c1"]);
        var store = new SqliteLogStore(_factory, stamp, new SecretValuesReader(), new LogRetentionService(_time), _time);
        (await store.SaveBatchAsync(entries, ct)).Committed.ShouldBe(4);

        var (commaExit, commaOut, commaErr) = await Run("logs", "dump", "--project-id", "a,b");
        commaExit.ShouldBe(ErrorCode.Ok.Success, commaErr);
        commaOut.ShouldContain("single-comma-entry");
        commaOut.ShouldNotContain("multi-entry");

        var (singleExit, singleOut, singleErr) = await Run("logs", "dump", "--project-id", "a");
        singleExit.ShouldBe(ErrorCode.Ok.Success, singleErr);
        singleOut.ShouldContain("multi-entry");
        singleOut.ShouldNotContain("single-comma-entry");

        var (aliasExit, aliasOut, aliasErr) = await Run("logs", "dump", "--project-id", "end-to-end-alias");
        aliasExit.ShouldBe(ErrorCode.Ok.Success, aliasErr);
        aliasOut.ShouldContain("multi-entry");
        aliasOut.ShouldContain("scalar-alias-entry");
        aliasOut.ShouldNotContain("single-comma-entry");

        var (guidExit, guidOut, guidErr) = await Run("logs", "dump", "--project-id", xGuid);
        guidExit.ShouldBe(ErrorCode.Ok.Success, guidErr);
        guidOut.ShouldContain("multi-entry");
        guidOut.ShouldContain("scalar-guid-entry");
        guidOut.ShouldNotContain("single-comma-entry");
    }

    private Task InsertMetricAsync(CancellationToken ct, string name, string traceId) =>
        ExecuteAsync(ct,
            """
            INSERT INTO metrics (name, kind, value, unit, project_id, tags, recorded_at, trace_id)
            VALUES (@name, 'counter', 3, 'rows', 'p1', NULL, @recordedAt, @traceId)
            """,
            new { name, recordedAt = FixedNow.ToUnixTimeSeconds(), traceId });

    private Task InsertLogRowAsync(CancellationToken ct, DateTimeOffset recordedAt, string traceId, string message) =>
        ExecuteAsync(ct,
            """
            INSERT INTO log_entries (recorded_at, level, event_id, category, message, exception_type, exception_text,
                                     project_id, trace_id, span_id, app_version, snapshot_id)
            VALUES (@recordedAt, 'Error', 975, 'Test.Category', @message, NULL, NULL, 'p1', @traceId, NULL, '2.10.4', NULL)
            """,
            new { recordedAt = recordedAt.ToUnixTimeSeconds(), message, traceId });

    /// <summary>
    ///     One trace holding <paramref name="count" /> metric rows, in one statement: a dense trace is the
    ///     case the cap exists for, and 237 one-row inserts would spend the test's time on the fixture.
    /// </summary>
    private Task InsertDenseMetricsAsync(CancellationToken ct, string traceId, int count)
    {
        var start = FixedNow.ToUnixTimeSeconds();
        var values = string.Join(", ", Enumerable.Range(0, count).Select(index =>
            $"('search.metric{index}', 'counter', {index}, 'rows', 'p1', NULL, {start + index}, '{traceId}')"));
        return ExecuteAsync(ct,
            $"INSERT INTO metrics (name, kind, value, unit, project_id, tags, recorded_at, trace_id) VALUES {values}");
    }

    private async Task<IReadOnlyList<string>> ReadLogMessagesAsync(CancellationToken ct)
    {
        await using var connection = await _factory.OpenBankAsync(ct);
        return
        [
            .. await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT message FROM log_entries ORDER BY recorded_at", cancellationToken: ct))
        ];
    }

    private static async Task<long> ReadUserVersionAsync(SqliteConnection connection, CancellationToken ct) =>
        await connection.ExecuteScalarAsync<long>(new CommandDefinition("PRAGMA user_version", cancellationToken: ct));

    private static async Task<string> ReadInventoryAsync(SqliteConnection connection, CancellationToken ct) =>
        string.Join('|', await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT type || ':' || name FROM sqlite_master ORDER BY type, name", cancellationToken: ct)));

    private static long WalLength(string walPath) => File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

    /// <summary>EXPLAIN QUERY PLAN's fourth column; Dapper cannot map the plan to a bare string.</summary>
    private sealed record PlanRow
    {
        public string Detail { get; init; } = "";
    }
}
