using System.CommandLine;
using System.Globalization;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Observability;
using AiRaccoon.Infrastructure.Sqlite;
using AiRaccoon.Infrastructure.Sqlite.Encryption;
using Dapper;
using Microsoft.Data.Sqlite;

namespace AiRaccoon.Setup.Cli.Commands;

/// <summary>
///     The bank's error log (ADR-0156): <c>{CommandName}</c> reads it, <c>logs prune</c> sheds it.
///     <para>
///         <c>dump</c> opens the bank read-only, exactly like <see cref="DoctorCommands" /> and
///         <c>OpenSnapshotReadOnly</c>, and never runs <c>MemorySchema.EnsureAsync</c> — a read must
///         not stamp a schema version, and on an unmigrated bank it names the remedy instead. Each
///         entry prints with its stack, its app version, its settings snapshot and the metrics rows
///         sharing its <c>trace_id</c>; that join is the reason the sink exists.
///     </para>
///     <para>
///         <c>prune</c> is a separate verb because a read-only verb that deletes is a trap, and it
///         calls <see cref="LogRetentionService.PruneAsync" /> rather than reimplementing the roll-up
///         and its windows — a second implementation would be a second definition of the rule.
///     </para>
/// </summary>
public sealed partial class LogCommands(
    ISqliteConnectionFactory bankConnectionFactory,
    IEncryptionKeyResolver keyResolver,
    LogRetentionService retention,
    ILogger<LogCommands> logger)
{
    /// <summary>The stored version the log tables arrive at; below it, `dump` names the remedy.</summary>
    private const int LogTablesVersion = 25;

    private const int DefaultLimit = 100;

    private const int MaxLimit = 10_000;

    /// <summary>
    ///     The metric rows one trace may print. <c>--limit</c> bounds entries, not the metrics rows they
    ///     name: one dense trace owns thousands, so an uncapped join would let a diagnostic verb walk
    ///     most of the <c>metrics</c> table.
    /// </summary>
    internal const int MaxMetricsPerTrace = 200;

    /// <summary>SQLITE_NOTADB (26): the file exists but is not a database (or not this key's database).</summary>
    private const int NotADatabaseErrorCode = 26;

    private const string SelectEntriesSql = """
                                            SELECT id AS Id, recorded_at AS RecordedAt, level AS Level, event_id AS EventId,
                                                   category AS Category, message AS Message, exception_type AS ExceptionType,
                                                   exception_text AS ExceptionText, project_id AS ProjectId, trace_id AS TraceId,
                                                   span_id AS SpanId, app_version AS AppVersion, snapshot_id AS SnapshotId
                                            FROM log_entries
                                            {0}
                                            ORDER BY recorded_at DESC, id DESC
                                            LIMIT @limit
                                            """;

    /// <summary>
    ///     One query for every trace the printed entries name: the join, not one read per entry. The cap
    ///     binds in SQL, so a dense trace costs <see cref="MaxMetricsPerTrace" /> rows rather than all of
    ///     them, and <c>Total</c> carries the partition's real size on every row the cap kept.
    /// </summary>
    private const string SelectMetricsSql = """
                                            SELECT Name, Kind, Value, Unit, RecordedAt, TraceId, Total
                                            FROM (
                                                SELECT name AS Name, kind AS Kind, value AS Value, unit AS Unit,
                                                       recorded_at AS RecordedAt, trace_id AS TraceId,
                                                       COUNT(*) OVER (PARTITION BY trace_id) AS Total,
                                                       ROW_NUMBER() OVER (PARTITION BY trace_id ORDER BY recorded_at, id) AS RowNumber
                                                FROM metrics
                                                WHERE trace_id IN @traceIds
                                            )
                                            WHERE RowNumber <= @perTraceLimit
                                            ORDER BY RecordedAt, TraceId
                                            """;

    private const string SelectSnapshotsSql =
        "SELECT id AS Id, captured_at AS CapturedAt, body AS Body FROM log_settings_snapshots WHERE id IN @ids ORDER BY id";

    private const string SelectSettingsSql = "SELECT key AS Key, value AS Value FROM settings ORDER BY key";
    private const string AppName = "ai-raccoon";
    private const string CommandName = "{CommandName}";

    public async Task<int> DumpAsync(ParseResult parseResult, StandardStreams streams, CancellationToken cancellationToken)
    {
        var bankPath = bankConnectionFactory.BankPath;
        if (!File.Exists(bankPath))
        {
            await streams.WriteErrorLineAsync($"{AppName}:  {CommandName}: no bank at {bankPath}");
            return ErrorCode.Bank.NoBank;
        }

        var (window, parseFailure) = ReadDumpRequest(parseResult, streams);
        if (window is null)
        {
            return parseFailure;
        }

        var (resolvedKey, keyFailure) = await TryResolveKeyAsync(streams, cancellationToken);
        if (resolvedKey is null)
        {
            return keyFailure;
        }

        SqliteConnection connection;
        try
        {
            connection = await OpenBankReadOnlyAsync(bankPath, resolvedKey.Passphrase, cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == NotADatabaseErrorCode)
        {
            return await ReportUnreadableBankAsync(bankPath, ex, streams);
        }
        catch (SqliteException ex)
        {
            Log.FailedToRead(logger, bankPath, ex);
            await streams.WriteErrorLineAsync($"{AppName}:  {CommandName}: could not open the bank read-only: {ex.Message}");
            return CliFailureErrorCode.For(ex);
        }

        await using (connection)
        {
            try
            {
                return await DumpAsync(connection, bankPath, window, streams, cancellationToken);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == NotADatabaseErrorCode)
            {
                return await ReportUnreadableBankAsync(bankPath, ex, streams);
            }
            catch (SqliteException ex)
            {
                Log.FailedToRead(logger, bankPath, ex);
                await streams.WriteErrorLineAsync($"{AppName}:  {CommandName}: could not read the log tables: {ex.Message}");
                return CliFailureErrorCode.For(ex);
            }
        }
    }

    public async Task<int> PruneAsync(StandardStreams streams, CancellationToken cancellationToken)
    {
        var bankPath = bankConnectionFactory.BankPath;
        if (!File.Exists(bankPath))
        {
            await streams.WriteErrorLineAsync($"{AppName}:  logs prune: no bank at {bankPath}");
            return ErrorCode.Bank.NoBank;
        }

        var (resolvedKey, keyFailure) = await TryResolveKeyAsync(streams, cancellationToken);
        if (resolvedKey is null)
        {
            return keyFailure;
        }

        SqliteConnection connection;
        try
        {
            connection = await OpenBankReadWriteAsync(bankPath, resolvedKey.Passphrase, cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == NotADatabaseErrorCode)
        {
            return await ReportUnreadableBankAsync(bankPath, ex, streams);
        }
        catch (SqliteException ex)
        {
            Log.FailedToPrune(logger, bankPath, ex);
            await streams.WriteErrorLineAsync($"{AppName}:  logs prune: could not open the bank: {ex.Message}");
            return CliFailureErrorCode.For(ex);
        }

        await using (connection)
        {
            // A writer too, but not a migrator: the schema is the server's to stamp, and an
            // unmigrated bank gets the same named remedy `dump` gives rather than a silent upgrade.
            try
            {
                if (await IsBelowTheLogSinkVersionAsync(connection, cancellationToken))
                {
                    return await ReportUnmigratedBankAsync(connection, bankPath, "logs prune", streams, cancellationToken);
                }

                var report = await retention.PruneAsync(connection, cancellationToken);
                Log.Pruned(logger, report.LiveRowsDeleted, report.AggregateRowsWritten, report.AggregatesPruned);
                await streams.WriteOutputLineAsync(
                    $"logs prune: deleted {report.LiveRowsDeleted} live rows, rolled {report.AggregateRowsWritten} rows into log_aggregates, pruned {report.AggregatesPruned} expired aggregates (live ceiling {report.MaxRows} rows)");
                return ErrorCode.Ok.Success;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == NotADatabaseErrorCode)
            {
                // A damaged file or a wrong key can open and only fail at the first read.
                return await ReportUnreadableBankAsync(bankPath, ex, streams);
            }
            catch (SqliteException ex)
            {
                Log.FailedToPrune(logger, bankPath, ex);
                await streams.WriteErrorLineAsync($"{AppName}:  logs prune: could not prune the log tables: {ex.Message}");
                return CliFailureErrorCode.For(ex);
            }
        }
    }

    /// <summary>
    ///     The one read-only open shape this CLI uses (the <c>OpenSnapshotReadOnly</c> precedent): no
    ///     <c>EnableAsync</c>, no <c>LoadVector</c>, no schema pass — a plain read-only connection.
    /// </summary>
    internal static async Task<SqliteConnection> OpenBankReadOnlyAsync(string bankPath, string? passphrase,
        CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString(bankPath, passphrase, SqliteOpenMode.ReadOnly));
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>The pruning half: read-write, and still no schema pass — see <see cref="PruneAsync" />.</summary>
    private static async Task<SqliteConnection> OpenBankReadWriteAsync(string bankPath, string? passphrase,
        CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString(bankPath, passphrase, SqliteOpenMode.ReadWrite));
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static string ConnectionString(string bankPath, string? passphrase, SqliteOpenMode mode)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = bankPath, Mode = mode };
        if (passphrase is not null)
        {
            builder.Password = passphrase;
        }

        return builder.ToString();
    }

    private static async Task<int> DumpAsync(SqliteConnection connection, string bankPath, DumpRequest request,
        StandardStreams streams, CancellationToken cancellationToken)
    {
        if (await IsBelowTheLogSinkVersionAsync(connection, cancellationToken))
        {
            return await ReportUnmigratedBankAsync(connection, bankPath, "{CommandName}", streams, cancellationToken);
        }

        if (request.ProjectId is { } requestedProjectId)
        {
            var aliasMap = await ProjectIdAliases.LoadAsync(connection, cancellationToken);
            request = request with { ProjectId = string.IsNullOrWhiteSpace(requestedProjectId) ? requestedProjectId : aliasMap.Fold(requestedProjectId) };
        }

        var (entrySql, entryParameters) = BuildDumpQuery(request);
        var entries = (await connection.QueryAsync<LogRow>(new CommandDefinition(
            entrySql, entryParameters, cancellationToken: cancellationToken))).ToList();

        var secrets = await ReadSecretValuesAsync(connection, cancellationToken);
        await streams.WriteOutputLineAsync($"ai-raccoon {CommandName}: {bankPath}");
        if (entries.Count == 0)
        {
            await streams.WriteOutputLineAsync("no log entries matched");
            return ErrorCode.Ok.Success;
        }

        var metricsByTrace = await ReadMetricsAsync(connection, entries, cancellationToken);
        foreach (var entry in entries)
        {
            await WriteEntryAsync(entry, metricsByTrace, secrets, streams);
        }

        await WriteSnapshotsAsync(connection, entries, secrets, streams, cancellationToken);
        return ErrorCode.Ok.Success;
    }

    /// <summary>
    ///     One entry: the header names the level, event, category, app version, snapshot and trace —
    ///     the four facts an operator asks for first — then the message, the stack, and the metrics
    ///     rows sharing the trace id, cut at <see cref="MaxMetricsPerTrace" /> with one line naming what
    ///     the cut left out. A silent cut reads as a quiet trace.
    /// </summary>
    private static async Task WriteEntryAsync(LogRow entry,
        IReadOnlyDictionary<string, TraceMetrics> metricsByTrace, IReadOnlyList<string> secrets,
        StandardStreams streams)
    {
        var headerLine = $"{FormatTimestamp(entry.RecordedAt)} {entry.Level} event={Show(entry.EventId)} {entry.Category} app={entry.AppVersion} snapshot={Show(entry.SnapshotId)} trace={Show(entry.TraceId)} span={Show(entry.SpanId)}";
        await streams.WriteOutputLineAsync(headerLine);
        await WriteIndentedFieldAsync("message", entry.Message.RedactSecrets(secrets) ?? "", streams);
        if (!string.IsNullOrEmpty(entry.ExceptionText))
        {
            await WriteIndentedFieldAsync("exception", entry.ExceptionText.RedactSecrets(secrets) ?? "", streams);
        }
        else if (!string.IsNullOrEmpty(entry.ExceptionType))
        {
            await streams.WriteOutputLineAsync($"  exception: {entry.ExceptionType.RedactSecrets(secrets)}");
        }

        if (entry.TraceId is null)
        {
            return;
        }

        if (!metricsByTrace.TryGetValue(entry.TraceId, out var metrics))
        {
            await streams.WriteOutputLineAsync("  metrics with this trace: none");
            return;
        }

        await streams.WriteOutputLineAsync("  metrics with this trace:");
        foreach (var metric in metrics.Shown)
        {
            await streams.WriteOutputLineAsync(
                $"    {FormatTimestamp(metric.RecordedAt)} {metric.Name} ({metric.Kind}) {metric.Value.ToString("0.###", CultureInfo.InvariantCulture)} {metric.Unit}");
        }

        if (metrics.Omitted > 0)
        {
            await streams.WriteOutputLineAsync(
                $"    ... {metrics.Omitted} more rows omitted (cap {MaxMetricsPerTrace} per trace)");
        }
    }

    /// <summary>
    ///     The settings state the printed entries were written under. Bodies written before the
    ///     write-time scrub existed carry plaintext secrets, so the values are scrubbed here too.
    /// </summary>
    private static async Task WriteSnapshotsAsync(SqliteConnection connection, IReadOnlyList<LogRow> entries,
        IReadOnlyList<string> secrets, StandardStreams streams, CancellationToken cancellationToken)
    {
        var ids = entries.Where(static e => e.SnapshotId is not null).Select(static e => e.SnapshotId!.Value).ToHashSet();
        if (ids.Count == 0)
        {
            return;
        }

        var snapshots = (await connection.QueryAsync<SnapshotRow>(new CommandDefinition(
            SelectSnapshotsSql, new { ids }, cancellationToken: cancellationToken))).ToList();
        if (snapshots.Count == 0)
        {
            return;
        }

        await streams.WriteOutputLineAsync("settings snapshots:");
        foreach (var snapshot in snapshots)
        {
            await streams.WriteOutputLineAsync(
                $"  snapshot {snapshot.Id} captured {FormatTimestamp(snapshot.CapturedAt)}: {snapshot.Body.RedactSecrets(secrets) ?? ""}");
        }
    }

    /// <summary>
    ///     The metric rows the joined queries share one trace id with, grouped by trace. One query for
    ///     every trace the page names — not one read per printed entry — and at most
    ///     <see cref="MaxMetricsPerTrace" /> rows per trace, with the rest counted rather than read.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, TraceMetrics>> ReadMetricsAsync(
        SqliteConnection connection, IReadOnlyList<LogRow> entries, CancellationToken cancellationToken)
    {
        var traceIds = entries.Where(static logRow => logRow.TraceId is not null).Select(static logRow => logRow.TraceId!).ToHashSet();
        if (traceIds.Count == 0)
        {
            return new Dictionary<string, TraceMetrics>(StringComparer.Ordinal);
        }

        var rows = await connection.QueryAsync<MetricRow>(new CommandDefinition(
            SelectMetricsSql, new { traceIds, perTraceLimit = MaxMetricsPerTrace },
            cancellationToken: cancellationToken));

        return rows.GroupBy(static row => row.TraceId ?? "", StringComparer.Ordinal)
            .ToDictionary(static group => group.Key,
                static group => new TraceMetrics([.. group], group.First().Total - group.Count()),
                StringComparer.Ordinal);
    }

    /// <summary>
    ///     The values to scrub out of free text, from <see cref="SecretSettingsKeys" /> — the one list
    ///     <c>doctor</c> reads too, so neither keeps its own. Longest first, so a shorter value cannot
    ///     cut a longer one in half.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadSecretValuesAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(connection, "settings", cancellationToken))
        {
            return [];
        }

        var settings = await connection.QueryAsync<SettingRow>(new CommandDefinition(
            SelectSettingsSql, cancellationToken: cancellationToken));

        return settings.Select(static row => new SettingEntry(row.Key, row.Value)).GetSecrets();
    }

    /// <summary>
    ///     The entry query with only the predicates the request actually supplied. A null-tolerant
    ///     <c>WHERE (@since IS NULL OR recorded_at >= @since)</c> reads naturally and cannot be
    ///     seeked: SQLite cannot use an index through an <c>OR</c>, so a windowed dump sorted the whole
    ///     live table before its <c>LIMIT</c>. Composed per request, the planner sees a plain range on
    ///     <c>recorded_at</c> and seeks <c>idx_log_entries_recorded_at</c>.
    /// </summary>
    internal static DumpStatement BuildDumpQuery(DumpRequest request)
    {
        var filters = new List<string>(5);
        var parameters = new DynamicParameters();
        parameters.Add("limit", request.Limit);
        if (request.Since is { } since)
        {
            filters.Add("recorded_at >= @since");
            parameters.Add("since", since.ToUnixTimeSeconds());
        }

        if (request.Until is { } until)
        {
            filters.Add("recorded_at <= @until");
            parameters.Add("until", until.ToUnixTimeSeconds());
        }

        if (request.Level is { } level)
        {
            filters.Add("level = @level");
            parameters.Add("level", level);
        }

        if (request.ProjectId is { } projectId)
        {
            filters.Add("""
                EXISTS (
                    SELECT 1 FROM json_each(project_id) AS project_member
                    WHERE project_member.type = 'text' AND project_member.value = @projectId
                )
                """);
            parameters.Add("projectId", projectId);
        }

        if (request.TraceId is { } traceId)
        {
            filters.Add("trace_id = @traceId");
            parameters.Add("traceId", traceId);
        }

        var where = filters.Count == 0 ? "" : $"WHERE {string.Join("\n  AND ", filters)}";
        return new DumpStatement(string.Format(CultureInfo.InvariantCulture, SelectEntriesSql, where), parameters);
    }

    private static async Task WriteIndentedFieldAsync(string name, string text, StandardStreams streams)
    {
        var lines = text.Split('\n');
        await streams.WriteOutputLineAsync($"  {name}: {lines[0].TrimEnd('\r')}");
        foreach (var line in lines.Skip(1))
        {
            await streams.WriteOutputLineAsync($"  {new string(' ', name.Length + 2)}{line.TrimEnd('\r')}");
        }
    }

    /// <summary>
    ///     Keyed on the stored version, never on <c>log_entries</c> existing: a degraded open runs the
    ///     digest-gated <c>Ddl</c> before it computes health, so it creates the tables and then skips the
    ///     v25 rung — the bank reads v24 WITH log tables and no <c>metrics.trace_id</c>. A table probe
    ///     sent that bank down the read path and printed "could not read the log tables"; the version is
    ///     the fact that says the rung never ran.
    /// </summary>
    private static async Task<bool> IsBelowTheLogSinkVersionAsync(SqliteConnection connection,
        CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "PRAGMA user_version", cancellationToken: cancellationToken)) < LogTablesVersion;

    /// <summary>
    ///     The unmigrated bank, which <c>dump</c> meets first because it deliberately skips
    ///     <c>EnsureAsync</c>: v25 is a one-way door, so a downgraded operator is the reader this
    ///     message is written for. Never a raw <c>no such table</c>.
    /// </summary>
    private static async Task<int> ReportUnmigratedBankAsync(SqliteConnection connection, string bankPath,
        string verb, StandardStreams streams, CancellationToken cancellationToken)
    {
        var stored = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "PRAGMA user_version", cancellationToken: cancellationToken));
        await streams.WriteErrorLineAsync(
            $"{AppName}:  {verb}: the bank at {bankPath} is schema v{stored} and has no log tables — they arrive with v{LogTablesVersion}. Start the server (ai-raccoon serve) and it creates them on open, or upgrade ai-raccoon to a build that writes v{LogTablesVersion}. Back up memory.db first: the upgrade is a one-way door.");
        return ErrorCode.Bank.SchemaMismatch;
    }

    /// <summary>The request, or null with the exit code once the bad value is reported on stderr.</summary>
    private static DumpRequestWithCode ReadDumpRequest(ParseResult parseResult, StandardStreams streams)
    {
        var now = DateTimeOffset.UtcNow;
        var since = TryReadInstant(parseResult.GetValue<string?>("--since"), now, "--since");
        if (since.Error is not null)
        {
            streams.WriteErrorLine($"{AppName}:  {CommandName}: {since.Error}");
            return new DumpRequestWithCode(null, ErrorCode.Usage.InvalidValue);
        }

        var until = TryReadInstant(parseResult.GetValue<string?>("--until"), now, "--until");
        if (until.Error is not null)
        {
            streams.WriteErrorLine($"{AppName}:  {CommandName}: {until.Error}");
            return new DumpRequestWithCode(null, ErrorCode.Usage.InvalidValue);
        }

        if (since.Instant is { } from && until.Instant is { } to && from > to)
        {
            streams.WriteErrorLine($"{AppName}:  {CommandName}: --since {FormatTimestamp(from.ToUnixTimeSeconds())} is after --until {FormatTimestamp(to.ToUnixTimeSeconds())} — the window is empty; swap the two bounds");
            return new DumpRequestWithCode(null, ErrorCode.Usage.InvalidValue);
        }

        var level = parseResult.GetValue<string?>("--level");
        if (level is not null && level is not ("Warning" or "Error" or "Critical"))
        {
            streams.WriteErrorLine($"{AppName}:  {CommandName}: --level must be Warning, Error or Critical, got '{level}'");
            return new DumpRequestWithCode(null, ErrorCode.Usage.InvalidValue);
        }

        var limit = parseResult.GetValue<int?>("--limit") ?? DefaultLimit;
        if (limit is >= 1 and <= MaxLimit)
        {
            var dumpRequest = new DumpRequest(since.Instant, until.Instant, level, parseResult.GetValue<string?>("--project-id"), parseResult.GetValue<string?>("--trace-id"), limit);
            return new DumpRequestWithCode(dumpRequest, 0);
        }

        streams.WriteErrorLine($"{AppName}: {CommandName}: --limit must be between 1 and {MaxLimit}, got {limit}");
        return new DumpRequestWithCode(null, ErrorCode.Usage.InvalidValue);

    }

    /// <summary>
    ///     <c>--since</c>/<c>--until</c> take either a span back from now (<c>30m</c>, <c>24h</c>,
    ///     <c>7d</c>) or an absolute instant (<c>2026-12-05T12:00:00Z</c>, <c>2026-12-05</c>).
    /// </summary>
    private static TimedError TryReadInstant(string? value, DateTimeOffset now,
        string option)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new TimedError(null, null);
        }

        var trimmed = value.Trim();
        if (trimmed.Length <= 1 || !char.IsAsciiLetter(trimmed[^1]) || !int.TryParse(trimmed[..^1], out var amount) || amount <= 0)
        {
            return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var absolute)
                ? new TimedError(absolute, null)
                : new TimedError(null, $"{option} must be a span (30m, 24h, 7d) or an instant (2026-12-05T12:00:00Z), got '{value}'");
        }

        var unitSeconds = trimmed[^1] switch
        {
            's' => 1L,
            'm' => 60L,
            'h' => 3600L,
            'd' => 86400L,
            _ => 0L
        };
        if (unitSeconds == 0)
        {
            return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var absolute)
                ? new TimedError(absolute, null)
                : new TimedError(null, $"{option} must be a span (30m, 24h, 7d) or an instant (2026-12-05T12:00:00Z), got '{value}'");
        }

        var seconds = amount * unitSeconds;
        return seconds > (now - DateTimeOffset.MinValue).TotalSeconds
            ? new TimedError(null, $"{option} reaches further back than any date, got '{value}'")
            : new TimedError(now - TimeSpan.FromSeconds(seconds), null);

    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table,
        CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table",
            new { table }, cancellationToken: cancellationToken)) > 0;

    /// <summary>The resolved key, or null with the exit code once the failure is logged and on stderr.</summary>
    private async Task<ResolvedKeyWithCode> TryResolveKeyAsync(StandardStreams streams,
        CancellationToken cancellationToken)
    {
        try
        {
            return new ResolvedKeyWithCode(await keyResolver.ResolveAsync(cancellationToken), ErrorCode.Ok.Success);
        }
        catch (Exception ex)
        {
            Log.FailedToRead(logger, bankConnectionFactory.BankPath, ex);
            await streams.WriteErrorLineAsync($"{AppName}:  logs: could not resolve the encryption key: {ex.Message}");
            return new ResolvedKeyWithCode(null, CliFailureErrorCode.For(ex, ErrorCode.Key.Unresolved));
        }
    }

    private async Task<int> ReportUnreadableBankAsync(string bankPath, SqliteException ex, StandardStreams streams)
    {
        Log.FailedToRead(logger, bankPath, ex);
        await streams.WriteErrorLineAsync(
            $"{AppName}:  logs: the bank at {bankPath} is not a readable SQLite database (SQLite error {ex.SqliteErrorCode}); the resolved encryption key may be wrong, or the file is damaged");
        return ErrorCode.Bank.Corrupted;
    }

    private static string Show(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

    private static string Show(string? value) => string.IsNullOrEmpty(value) ? "-" : value;

    /// <summary>An absolute UTC instant, matching doctor's own rendering; an out-of-range value stays readable as data.</summary>
    private static string FormatTimestamp(long unixSeconds)
    {
        if (unixSeconds is < -62_135_596_800 or > 253_402_300_799)
        {
            return $"<unrepresentable unix time {unixSeconds}>";
        }

        return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    internal sealed record DumpRequest(
        DateTimeOffset? Since,
        DateTimeOffset? Until,
        string? Level,
        string? ProjectId,
        string? TraceId,
        int Limit);

    private sealed record LogRow
    {
        public long RecordedAt { get; init; }

        public string Level { get; init; } = "";

        public long? EventId { get; init; }

        public string Category { get; init; } = "";

        public string Message { get; init; } = "";

        public string? ExceptionType { get; init; }

        public string? ExceptionText { get; init; }

        public string AppVersion { get; init; } = "";

        public string? TraceId { get; init; }

        public string? SpanId { get; init; }

        public long? SnapshotId { get; init; }
    }

    /// <summary>The rows kept for one trace, and how many the cap left out.</summary>
    private sealed record TraceMetrics(IReadOnlyList<MetricRow> Shown, long Omitted);

    private sealed record MetricRow
    {
        public string Name { get; init; } = "";

        public string Kind { get; init; } = "";

        public double Value { get; init; }

        public string Unit { get; init; } = "";

        public long RecordedAt { get; init; }

        public string? TraceId { get; init; }

        /// <summary>The trace's row count, as the query's window reports it; equal to <c>Shown</c> count when nothing was cut.</summary>
        public long Total { get; init; }
    }

    private sealed record SnapshotRow
    {
        public long Id { get; init; }

        public long CapturedAt { get; init; }

        public string Body { get; init; } = "";
    }

    private sealed record SettingRow(string Key, string Value);

    internal readonly record struct DumpStatement(string Sql, DynamicParameters Parameters);
    private readonly record struct TimedError(DateTimeOffset? Instant, string? Error);
    private readonly record struct ResolvedKeyWithCode(ResolvedKey? Key, int Exit);
    private readonly record struct DumpRequestWithCode(DumpRequest? Request, int Exit);

    private static partial class Log
    {
        [LoggerMessage(EventId = 982, Level = LogLevel.Warning,
            Message = "logs: could not read the bank at {BankPath}")]
        public static partial void FailedToRead(ILogger logger, string bankPath, Exception exception);

        [LoggerMessage(EventId = 983, Level = LogLevel.Warning,
            Message = "logs prune: could not open or prune the bank at {BankPath}")]
        public static partial void FailedToPrune(ILogger logger, string bankPath, Exception exception);

        [LoggerMessage(EventId = 984, Level = LogLevel.Information,
            Message = "logs prune: deleted {LiveRows} live rows, rolled up {AggregateRows}, pruned {PrunedAggregates} expired aggregates")]
        public static partial void Pruned(ILogger logger, int liveRows, int aggregateRows, int prunedAggregates);
    }
}
