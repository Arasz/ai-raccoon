using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Metrics;

/// <summary>
///     Batch-writes measurements into the bank's `metrics` table (WP0 schema), one multi-row INSERT
///     per 500-row chunk and one transaction per chunk (ADR-0156 (a)). Enforces the save-time
///     query-identity allowlist: a measurement's query identity is exactly
///     {query_hash, correlation_id, trace_id} — each must match its real shape, every Tags key must
///     be on a known-good list and its value must match that key's known-good shape too, and the
///     check fails closed on anything it cannot verify as safe
///     (docs/plans/2026-08-15-performance-metrics-implementation.md, WP3 AC6).
/// </summary>
public sealed partial class SqliteMetricsStore(ISqliteConnectionFactory factory, ILogger<SqliteMetricsStore> logger)
    : IMetricsStore
{
    /// <summary>
    ///     ADR-0156 (a): rows per multi-row INSERT. 100,000 rows therefore issue 200 statements,
    ///     and one statement binds <see cref="RowsPerChunk" /> × <see cref="ParametersPerRow" />
    ///     parameters — asserted against the pinned build's SQLITE_MAX_VARIABLE_NUMBER, not assumed.
    /// </summary>
    internal const int RowsPerChunk = 500;

    /// <summary>Every bound column on one row: name, kind, value, unit, project_id, query_hash, correlation_id, tags, recorded_at, trace_id.</summary>
    internal const int ParametersPerRow = 10;

    private const string InsertSql =
        "INSERT INTO metrics (name, kind, value, unit, project_id, query_hash, correlation_id, tags, recorded_at, trace_id) VALUES ";

    /// <summary>
    ///     Tags keys allowed at save time — a positive allowlist, not a list of known-bad keys to
    ///     exclude. Derived from every current caller of the Measurement constructor: production
    ///     code (ToolExecutionActivity, MemoryTools) sets no Tags at all today; "phase" is the one
    ///     key any caller uses (MemoryTools' search-phase measurements, exercised by
    ///     SqliteMetricsStoreTests), and its value must be one of SearchTimings' own series suffixes —
    ///     checked below, not just the key.
    /// </summary>
    private static readonly HashSet<string> AllowedTagKeys = [with(StringComparer.Ordinal), "phase"];

    /// <summary>The series suffixes "phase" may legitimately hold — derived from SearchTimings, not a second hand-kept list.</summary>
    private static readonly HashSet<string> AllowedPhaseValues =
        SearchTimings.SeriesNames.Select(name => name["search.".Length..]).ToHashSet(StringComparer.Ordinal);

    /// <summary>QueryHash's real shape: SHA-256 lowercase hex, matching ContentHash.OfValue's output.</summary>
    private static readonly Regex QueryHashShape = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    /// <summary>CorrelationId's real shape: Guid.CreateVersion7().ToString("N") — 32 lowercase hex digits.</summary>
    private static readonly Regex CorrelationIdShape = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

    /// <summary>TraceId's real shape: Activity.Current.TraceId.ToHexString() — 32 lowercase hex digits (ADR-0156 (e)).</summary>
    private static readonly Regex TraceIdShape = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

    private long _statementsIssued;

    /// <summary>Test seam: how many INSERT statements this instance has issued, one per chunk.</summary>
    internal long StatementsIssued => Interlocked.Read(ref _statementsIssued);

    public async Task<MetricsSaveResult> SaveBatchAsync(IReadOnlyList<Measurement> measurements, CancellationToken cancellationToken = default)
    {
        if (measurements.Count == 0)
        {
            return new MetricsSaveResult(0, 0, null);
        }

        // The rejected rows keep their place, so a chunk can name the offered-batch index past its last
        // row: the caller resumes the batch there, never inside a run it has already finished with.
        var allowed = new List<int>(measurements.Count);
        for (var index = 0; index < measurements.Count; index++)
        {
            if (!CarriesQueryText(measurements[index]))
            {
                allowed.Add(index);
            }
        }

        var rejected = measurements.Count - allowed.Count;
        if (rejected > 0)
        {
            Log.RowsRejected(logger, rejected);
        }

        if (allowed.Count == 0)
        {
            return new MetricsSaveResult(0, measurements.Count, null);
        }

        await using var connection = await factory.OpenBankAsync(cancellationToken);
        var committed = 0;
        var consumed = 0;
        for (var offset = 0; offset < allowed.Count; offset += RowsPerChunk)
        {
            var rows = Math.Min(RowsPerChunk, allowed.Count - offset);
            var chunk = new List<Measurement>(rows);
            for (var i = 0; i < rows; i++)
            {
                chunk.Add(measurements[allowed[offset + i]]);
            }

            try
            {
                var (sql, parameters) = BuildChunkStatement(chunk);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                Interlocked.Increment(ref _statementsIssued);
                await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction,
                    cancellationToken: cancellationToken));
                await transaction.CommitAsync(cancellationToken);
                committed += chunk.Count;
                consumed = allowed[offset + rows - 1] + 1;
            }
            catch (Exception ex)
            {
                // The committed chunks before this one stay committed: the caller retries the
                // remainder, never the whole batch (ADR-0156 (a)).
                return new MetricsSaveResult(committed, consumed, ex);
            }
        }

        return new MetricsSaveResult(committed, measurements.Count, null);
    }

    /// <summary>
    ///     Builds one multi-row INSERT for <paramref name="chunk" />. Dapper needs one flat parameter
    ///     set, so every row gets a numbered suffix (Name0, Kind0, … NameN) rather than a collection.
    /// </summary>
    private static (string Sql, Dictionary<string, object?> Parameters) BuildChunkStatement(IReadOnlyList<Measurement> chunk)
    {
        var parameters = new Dictionary<string, object?>(chunk.Count * ParametersPerRow, StringComparer.Ordinal);
        var sql = new StringBuilder(InsertSql, InsertSql.Length + chunk.Count * 32);
        for (var i = 0; i < chunk.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(',');
            }

            sql.Append("(@Name").Append(i)
                .Append(",@Kind").Append(i)
                .Append(",@Value").Append(i)
                .Append(",@Unit").Append(i)
                .Append(",@ProjectId").Append(i)
                .Append(",@QueryHash").Append(i)
                .Append(",@CorrelationId").Append(i)
                .Append(",@Tags").Append(i)
                .Append(",@RecordedAt").Append(i)
                .Append(",@TraceId").Append(i)
                .Append(')');

            var measurement = chunk[i];
            parameters[$"Name{i}"] = measurement.Name;
            parameters[$"Kind{i}"] = measurement.Kind.ToString();
            parameters[$"Value{i}"] = measurement.Value;
            parameters[$"Unit{i}"] = measurement.Unit;
            parameters[$"ProjectId{i}"] = measurement.ProjectId;
            parameters[$"QueryHash{i}"] = measurement.QueryHash;
            parameters[$"CorrelationId{i}"] = measurement.CorrelationId;
            parameters[$"Tags{i}"] = measurement.Tags;
            parameters[$"RecordedAt{i}"] = measurement.RecordedAt.ToUnixTimeSeconds();
            parameters[$"TraceId{i}"] = measurement.TraceId;
        }

        return (sql.ToString(), parameters);
    }

    /// <summary>
    ///     Fails closed: QueryHash/CorrelationId/TraceId that do not match their real shape, and Tags
    ///     that are not a verifiably safe JSON object with only allowlisted keys and values, are all
    ///     treated as carrying query text.
    /// </summary>
    private static bool CarriesQueryText(Measurement measurement)
    {
        if (measurement.QueryHash is not null && !QueryHashShape.IsMatch(measurement.QueryHash))
        {
            return true;
        }

        if (measurement.CorrelationId is not null && !CorrelationIdShape.IsMatch(measurement.CorrelationId))
        {
            return true;
        }

        if (measurement.TraceId is not null && !TraceIdShape.IsMatch(measurement.TraceId))
        {
            return true;
        }

        if (string.IsNullOrEmpty(measurement.Tags))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(measurement.Tags);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            return document.RootElement.EnumerateObject().Any(property => !IsAllowedTag(property));
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static bool IsAllowedTag(JsonProperty property) =>
        AllowedTagKeys.Contains(property.Name)
        && property.Value.ValueKind == JsonValueKind.String
        && AllowedPhaseValues.Contains(property.Value.GetString() ?? "");

    private static partial class Log
    {
        [LoggerMessage(EventId = 961, Level = LogLevel.Warning,
            Message = "Rejected {Count} measurement(s) on save: failed the query-identity allowlist (Tags key/value, or QueryHash/CorrelationId/TraceId shape)")]
        public static partial void RowsRejected(ILogger logger, int count);
    }
}
