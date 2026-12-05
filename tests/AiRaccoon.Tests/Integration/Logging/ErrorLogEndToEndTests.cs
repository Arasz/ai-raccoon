using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Core.Observability;
using AiRaccoon.Hosting.Common;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Metrics;
using AiRaccoon.Infrastructure.Options;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Observability;
using AiRaccoon.Setup;
using AiRaccoon.Tests.Integration.Setup;
using AiRaccoon.Tests.TestHelpers;
using AiRaccoon.Tools;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NSubstitute;
using Shouldly;
using Xunit;
using xRetry.v3;

namespace AiRaccoon.Tests.Integration.Logging;

/// <summary>
///     The join ADR-0156 exists for, proven as one run rather than as four independently green
///     pieces: a failure raised by the real producer (<see cref="ToolRefusals" />'s EventId 912, the
///     Error record for an exception nothing maps) is written by the real flusher pass and read back
///     out of the bank with its stack, its app version, its settings snapshot, and a trace id that
///     <c>metrics</c> shares — then printed by <c>logs dump</c> through the real CLI runner.
///     <para>
///         One test, because each half can be green while the join is broken: a stack without a
///         snapshot is not the answer the owner asked for, and a trace id nothing shares is not a
///         correlation. The last phase is the falsification — with the trace context reset and no
///         ambient activity the same correlation assertion fails, so it cannot be true by
///         construction.
///     </para>
///     <para>
///         The producer is driven through its filter, not through <c>ToolTelemetry</c>: that filter only
///         adds an Activity event and never writes a log line, so a test built on it would have to log
///         the exception itself.
///     </para>
/// </summary>
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Speed, TestCategories.Slow)]
[Collection(QuietLoggingCollection.Name)]
public sealed class ErrorLogEndToEndTests : IAsyncLifetime
{
    /// <summary>A third entry's event id: the one log row written under the unrelated trace.</summary>
    private const int UnrelatedTraceEventId = 1977;

    /// <summary>EventId 912 — <c>ToolRefusals.Log.ToolFailed</c>, the producer of the Error row.</summary>
    private const long UnmappedFailureEventId = 912;

    /// <summary>Distinct per phase, so "exactly one row for this failure" is a real filter, not a row count.</summary>
    private const string CorrelatedMarker = "e2e-boom-correlated-9d13";

    private const string NoAmbientMarker = "e2e-boom-no-ambient-6b02";

    /// <summary>A secret value in <c>settings</c> the snapshot must never carry in plaintext.</summary>
    private const string SnapshotSecret = "e2e-snapshot-NEEDLE-4f21";

    /// <summary>A non-secret setting seeded beside it, so the snapshot prints a real value and a hash side by side.</summary>
    private const string PlainSettingKey = "retrieval.rrfK";

    private const string PlainSettingValue = "61";

    /// <summary>
    ///     A measurement recorded under an UNRELATED trace id, with a second entry that names that trace
    ///     so its rows are fetched too. The correlated entry's block must list only its own trace's
    ///     metrics: a join that returns everything prints this row there as well.
    /// </summary>
    private const string UnrelatedTraceMetricName = "e2e.unrelated-trace-metric";

    /// <summary>The third entry's message, so its presence and its block can be found in the dump.</summary>
    private const string UnrelatedTraceMarker = "e2e-unrelated-trace-line-3f9c";

    private static readonly Regex EntryHeaderPattern = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z (Warning|Error|Critical) event=", RegexOptions.Compiled);

    private readonly string _dataRoot = TestData.CreateTempRoot("ai-raccoon-error-log-e2e");

    private IAsyncDisposable? _envGate;

    /// <summary>
    ///     Holds the env gate as a reader (docs/adr/0066): this class stands up the real host, whose DI
    ///     graph registers <c>EnvEncryptionKeyProvider</c>, so it reads the process-global
    ///     AIRACCOON_DB_PASSPHRASE whether it means to or not. The same hold serialises the Console
    ///     redirect below with the other classes that redirect it.
    /// </summary>
    public async ValueTask InitializeAsync() =>
        _envGate = await TestData.HoldEnvGateAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        TestData.DeleteTempRoot(_dataRoot);
        if (_envGate is not null)
        {
            await _envGate.DisposeAsync();
        }
    }

    [RetryFact]
    public async Task AFailureIsReadableBackFromTheBank_WithItsStackVersionSnapshotAndASharedTraceId()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new InfrastructureOptions { DataRoot = _dataRoot, Scope = InstallScope.User, Quiet = true };

        // A real bank at the resolved path, created by the production schema path, so the flusher's
        // availability probe meets a v25 bank rather than an empty file.
        await TestData.SeedBankAsync(options, ct);

        // Quiet is the host shape that matters (ADR-0156 (c)): it calls ClearProviders() before the
        // bank sink is registered, so this run also proves the sink survives the hostile ordering.
        using var host = McpServerSetup.CreateServerHost(new ServerConfig(DefaultOptions.Port, McpTransport.Http, options));
        var bank = host.Services.GetRequiredService<ISqliteConnectionFactory>();
        var pump = host.Services.GetRequiredService<ILogBuffer>();

        // A secret the flush's settings snapshot must hash, never copy — beside a plain setting the
        // same body must print verbatim, so the redaction half cannot pass by printing nothing.
        await using (var seeding = await bank.OpenBankAsync(ct))
        {
            await seeding.ExecuteAsync(new CommandDefinition(
                "INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { key = EmbeddingSettingsKeys.ApiKey, value = SnapshotSecret },
                cancellationToken: ct));
            await seeding.ExecuteAsync(new CommandDefinition(
                "INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { key = PlainSettingKey, value = PlainSettingValue },
                cancellationToken: ct));
        }

        // ADR-0156 (e): the always-on listener is what makes Activity.Current non-null wherever the
        // product's own source exists. Installed here as the host installs it (ToolCallMetrics would).
        var traceContext = (TraceContext)host.Services.GetRequiredService<ITraceContext>();
        traceContext.EnsureRegistered();
        using var source = new ActivitySource(OtlpNames.MemoryToolsScope);
        var recorder = host.Services.GetRequiredService<IMeasurementRecorder>();

        // ── Phase 1: a failure inside a live trace. ──
        var (expectedTraceId, callerText) = await FailingCallUnderAParentActivityAsync(source, recorder, host.Services, ct);
        callerText.ShouldBe("unexpected-error: InvalidOperationException",
            "the producer's answer to the caller is unchanged: the type, and never the message");
        Activity.Current.ShouldBeNull("the parent activity is disposed, so nothing is ambient from here on");

        // A second measurement, under a DIFFERENT trace id, recorded while the listener is still
        // installed — and one entry naming that trace, so the dump fetches its rows and the join has
        // something to get wrong. Without the entry the row is never read and no assertion could fail.
        using (var unrelatedTrace = source.StartActivity("unrelated tool call"))
        {
            unrelatedTrace.ShouldNotBeNull("the listener is still registered, so this activity is real");
            unrelatedTrace.TraceId.ToHexString().ShouldNotBe(expectedTraceId,
                "the fixture only proves the join filters if the two traces differ");
            recorder.Record(new Measurement(UnrelatedTraceMetricName, MeasurementKind.Counter, 1, "calls",
                DateTimeOffset.UtcNow));
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AiRaccoon.Tests.Unrelated")
                .LogWarning(new EventId(UnrelatedTraceEventId), "{Marker}", UnrelatedTraceMarker);
        }

        // ── Phase 2: the same failure with the trace context reset and nothing ambient. ──
        traceContext.Reset();
        Activity.Current = null;
        var noAmbient = await FailThroughToolRefusalsAsync(host.Services, ct, UnmappedFailure(NoAmbientMarker));
        TextOf(noAmbient).ShouldBe("unexpected-error: InvalidOperationException",
            "a log line outside any activity is a real case, not a throw");
        pump.EnqueuedCount.ShouldBe(3,
            "both failures and the unrelated-trace line reached the bank sink's pump, so every row read back below was produced here");

        // ── The one real flusher pass each, never a hand-called store save. ──
        var logsFlusher = ActivatorUtilities.CreateInstance<LogFlusher>(host.Services);
        await logsFlusher.FlushOnceAsync(ct);
        pump.DrainUpTo(10).ShouldBeEmpty("the flusher pass drained the pump into the bank");
        var metricsFlusher = ActivatorUtilities.CreateInstance<MetricsFlusher>(host.Services);
        await metricsFlusher.FlushOnceAsync(ct);

        await using var connection = await bank.OpenBankAsync(ct);
        var rows = (await connection.QueryAsync<LogRow>(new CommandDefinition(
            """
            SELECT id AS Id, recorded_at AS RecordedAt, level AS Level, event_id AS EventId, category AS Category,
                   message AS Message, exception_type AS ExceptionType, exception_text AS ExceptionText,
                   trace_id AS TraceId, span_id AS SpanId, app_version AS AppVersion, snapshot_id AS SnapshotId
            FROM log_entries
            ORDER BY id
            """, cancellationToken: ct))).ToList();

        var correlated = rows.Where(row => row.ExceptionText?.Contains(CorrelatedMarker, StringComparison.Ordinal) == true)
            .ShouldHaveSingleItem("one failure is one row — a re-queued or re-written entry would show up here");
        var withoutTrace = rows.Where(row => row.ExceptionText?.Contains(NoAmbientMarker, StringComparison.Ordinal) == true)
            .ShouldHaveSingleItem();
        rows.Count.ShouldBe(3, "two failures wrote two rows and the unrelated-trace line wrote the third");

        // ── (1) The stack, the version, the snapshot. ──
        correlated.Level.ShouldBe("Error");
        correlated.EventId.ShouldBe(UnmappedFailureEventId, "the row came from the real producer, not a test-written line");
        correlated.Category.ShouldBe("AiRaccoon.Tools.ToolRefusals");
        correlated.Message.ShouldBe("\"add_memory\" failed with an unmapped InvalidOperationException");
        correlated.ExceptionType.ShouldBe(typeof(InvalidOperationException).FullName);
        correlated.ExceptionText.ShouldContain(CorrelatedMarker, Case.Sensitive);
        correlated.ExceptionText.ShouldContain("   at ", Case.Sensitive);

        // The version the row carries is the semver, never the commit sha: both facts are on the same
        // build stamp, so stamping the wrong one still prints a value that matches itself below.
        var stamp = new AssemblyBuildStamp(typeof(MemoryTools).Assembly);
        stamp.Commit.ShouldNotBeNullOrWhiteSpace("the fixture needs the commit sha to prove the version is not it");
        correlated.AppVersion.ShouldMatch(@"^\d+\.\d+\.\d+",
            customMessage: $"app_version is the release version an operator matches against VERSION, in X.Y.Z form; got '{correlated.AppVersion}'");
        correlated.AppVersion.ShouldNotBe(stamp.Commit,
            "the commit sha is a different fact; carrying it in app_version makes the field name a lie");
        correlated.SnapshotId.ShouldNotBeNull("every flushed entry is stamped with the settings in force");
        (await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM log_settings_snapshots WHERE id = @id", new { id = correlated.SnapshotId },
                cancellationToken: ct)))
            .ShouldBe(1, "snapshot_id must resolve to a settings snapshot, or it names nothing");

        // ── (2) The trace id is the parent's, and metrics shares it. ──
        IsTraceId(correlated.TraceId).ShouldBeTrue(
            $"ADR-0156 (e): 32 lowercase hex digits, got '{correlated.TraceId ?? "null"}'");
        correlated.TraceId.ShouldBe(expectedTraceId,
            "the sink reads Activity.Current at log time, so the parent activity's id is what lands");
        correlated.SpanId.ShouldNotBeNullOrEmpty();

        var metricNames = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM metrics WHERE trace_id = @traceId", new { traceId = expectedTraceId },
            cancellationToken: ct))).ToList();
        metricNames.ShouldContain(MetricsConfigKeys.McpRequestDurationMetricName,
            "at least one measurement row must carry the log row's trace id — that join is the reason the sink exists");

        // ── (2, negative half) The same assertion fails without a trace context. ──
        withoutTrace.TraceId.ShouldBeNull(
            "with the listener deregistered and nothing ambient there is no trace id to stamp — this is what makes the assertion above load-bearing rather than true by construction");
        IsTraceId(withoutTrace.TraceId).ShouldBeFalse();
        withoutTrace.ExceptionText.ShouldContain(NoAmbientMarker, Case.Sensitive);
        withoutTrace.ExceptionText.ShouldContain("   at ", Case.Sensitive);

        // ── (3) The operator's read: `logs dump` through the real CLI runner. ──
        var exit = 0;
        var (stdout, stderr) = await ConsoleCapture.RunAsync(async () =>
            exit = await new AppRunner((_, _, _) => Task.FromResult<ISettingsStore>(new InMemorySettings()))
                .Run(["--data-root", _dataRoot, "--install-scope", "user", "logs", "dump"]));

        exit.ShouldBe(0, stderr);
        stdout.Contains(expectedTraceId, StringComparison.Ordinal).ShouldBeTrue(
            "the dump prints the log row's trace id, which is how an operator reaches the metrics beside it");
        stdout.ShouldContain($"event={UnmappedFailureEventId}");
        stdout.ShouldContain("InvalidOperationException");
        stdout.Contains(CorrelatedMarker, StringComparison.Ordinal).ShouldBeTrue("the failure's own text is printed");
        stdout.Contains("trace=-", StringComparison.Ordinal).ShouldBeTrue(
            "the no-ambient entry prints with no trace id rather than being dropped");
        stdout.ShouldContain(MetricsConfigKeys.McpRequestDurationMetricName);
        stdout.Contains(UnrelatedTraceMarker, StringComparison.Ordinal).ShouldBeTrue(
            "the entry written under the other trace printed, so its metric row was fetched too");

        // One block is one entry plus its metrics. The correlated entry's block must carry its own
        // trace's measurement and nothing from the other trace: a join that returns everything prints
        // the second trace's row here, which no output-wide substring check can see.
        var blocks = EntryBlocks(stdout);
        blocks.Count.ShouldBe(3, "the dump printed one block per entry");
        // Both failures carry event 912, so the block is found by its own marker, not the event id.
        var correlatedBlock = blocks.Single(block => block.Contains(CorrelatedMarker, StringComparison.Ordinal));
        correlatedBlock.ShouldContain(MetricsConfigKeys.McpRequestDurationMetricName);
        correlatedBlock.ShouldNotContain(UnrelatedTraceMetricName, Case.Sensitive,
            "this entry's block lists the metrics of ITS trace only; the other trace's row belongs to the other entry");
        blocks.ShouldContain(block => block.Contains(UnrelatedTraceMetricName, StringComparison.Ordinal),
            "the other trace's row does print under the entry that names that trace, so the absence above is a filter, not a silent drop");
        stdout.ShouldContain($"snapshot={correlated.SnapshotId}");
        stdout.Contains($"app={correlated.AppVersion}", StringComparison.Ordinal).ShouldBeTrue(
            "the printed row is the stored row, version included, not a lookalike assembled by the verb");
        stdout.ShouldContain("settings snapshots:");
        stdout.Contains($"\"{PlainSettingKey}\":\"{PlainSettingValue}\"", StringComparison.Ordinal).ShouldBeTrue(
            "the snapshot body was printed with its non-secret setting verbatim, so the absence below is not an empty print");
        stdout.Contains("sha256:", StringComparison.Ordinal).ShouldBeTrue(
            "the secret row kept its key and a hash of its value");
        stdout.Contains(SnapshotSecret, StringComparison.Ordinal).ShouldBeFalse(
            "the printed snapshot is secret-free: a secret row keeps its key and a hash of its value, never the value");
    }

    /// <summary>
    ///     One failing tool call inside a live trace, exactly as the product shapes it: the parent
    ///     activity comes from the product's own source, so the run proves the ADR-0156 (e) listener
    ///     is installed — without it <c>StartActivity</c> returns null and nothing is ambient.
    /// </summary>
    private static async Task<(string TraceId, string CallerText)> FailingCallUnderAParentActivityAsync(
        ActivitySource source, IMeasurementRecorder recorder, IServiceProvider services, CancellationToken ct)
    {
        using var parent = source.StartActivity("tool-call add_memory", ActivityKind.Server);

        // Shouldly's ShouldNotBeNull does not narrow, so the local carries the proof for the analyzer too.
        var activity = parent.ShouldNotBeNull(
            "ADR-0156 (e): the host's TraceContext listener samples this source, so Activity.Current is non-null when the sink stamps the row");

        // What a failing call leaves in the measurement buffer, under the same ambient activity.
        recorder.Record(new Measurement(MetricsConfigKeys.McpRequestDurationMetricName, MeasurementKind.Histogram,
            12.5, "ms", DateTimeOffset.UtcNow));

        var result = await FailThroughToolRefusalsAsync(services, ct, UnmappedFailure(CorrelatedMarker));
        return (activity.TraceId.ToHexString(), TextOf(result));
    }

    /// <summary>
    ///     The real producer: an exception nothing maps reaches <see cref="ToolRefusals.Filter" />'s
    ///     final catch, which resolves the host's own logger factory and logs EventId 912 at Error.
    /// </summary>
    private static async Task<CallToolResult> FailThroughToolRefusalsAsync(
        IServiceProvider services, CancellationToken ct, Exception exception)
    {
        var server = Substitute.For<McpServer>();
        var context = new RequestContext<CallToolRequestParams>(server,
            new JsonRpcRequest { Method = "tools/call", Id = new RequestId("error-log-e2e") },
            new CallToolRequestParams { Name = "add_memory" })
        {
            Services = services
        };

        return await ToolRefusals.Filter((_, _) => ValueTask.FromException<CallToolResult>(exception))(context, ct);
    }

    /// <summary>A thrown-and-caught exception, so <c>ToString()</c> carries at least one real stack frame.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception UnmappedFailure(string marker)
    {
        try
        {
            throw new InvalidOperationException(marker);
        }
        catch (InvalidOperationException ex)
        {
            return ex;
        }
    }

    /// <summary>ADR-0156 (e)'s shape gate, as the store applies it: exactly 32 lowercase hex digits.</summary>
    private static bool IsTraceId(string? value) =>
        value is { Length: 32 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>The dump's entry blocks, split at the header line that opens each one.</summary>
    private static List<string> EntryBlocks(string dump)
    {
        var blocks = new List<string>();
        var current = new StringBuilder();
        foreach (var line in dump.Split('\n'))
        {
            var isHeader = EntryHeaderPattern.IsMatch(line);
            if (isHeader && current.Length > 0)
            {
                blocks.Add(current.ToString());
                current.Clear();
            }

            if (isHeader || current.Length > 0)
            {
                current.Append(line).Append('\n');
            }
        }

        if (current.Length > 0)
        {
            blocks.Add(current.ToString());
        }

        return blocks;
    }

    private static string TextOf(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private sealed record LogRow
    {
        public long Id { get; init; }

        public string Level { get; init; } = "";

        public long EventId { get; init; }

        public string Category { get; init; } = "";

        public string Message { get; init; } = "";

        public string? ExceptionType { get; init; }

        public string ExceptionText { get; init; } = "";

        public string? TraceId { get; init; }

        public string? SpanId { get; init; }

        public string AppVersion { get; init; } = "";

        public long? SnapshotId { get; init; }
    }
}
