using System.Data.Common;
using System.Text;
using System.Text.Json;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Observability;
using AiRaccoon.Infrastructure.Observability;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace AiRaccoon.Infrastructure.Logging;

/// <summary>
///     Writes log rows in bounded transactions and records the settings snapshot for each batch.
///     Secret values are removed from stored messages and exception text.
/// </summary>
public sealed class SqliteLogStore(
    ISqliteConnectionFactory factory,
    IBuildStamp buildStamp,
    ISecretValuesReader secretValuesReader,
    ILogRetentionService retention,
    TimeProvider timeProvider) : ILogStore
{
    /// <summary>Rows per multi-row INSERT; 12 bound parameters per row keeps a statement far below SQLITE_MAX_VARIABLE_NUMBER.</summary>
    internal const int RowsPerChunk = 500;

    /// <summary>Two attempts (one retry) per busy write; the flush pass's deadline is the real bound.</summary>
    private const int AttemptsPerWrite = 2;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    private readonly BusyRetry busyRetry = new(AttemptsPerWrite, RetryDelay, timeProvider);

    private const int ParametersPerRow = 12;

    private const string SelectSettingsSql = "SELECT key, value FROM settings ORDER BY key";

    private const string InsertSnapshotSql =
        "INSERT INTO log_settings_snapshots (hash, captured_at, body) VALUES (@hash, @capturedAt, @body) ON CONFLICT(hash) DO NOTHING";

    private const string SelectSnapshotIdSql = "SELECT id FROM log_settings_snapshots WHERE hash = @hash";

    private const string InsertSql =
        "INSERT INTO log_entries (recorded_at, level, event_id, category, message, exception_type, exception_text, project_id, trace_id, span_id, app_version, snapshot_id) VALUES ";

    private const string CountLiveRowsSql = "SELECT COUNT(*) FROM log_entries";

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await factory.OpenBankAsync(cancellationToken);
            await connection.ExecuteScalarAsync<int>(
                new CommandDefinition("SELECT 1", cancellationToken: cancellationToken));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<long> GetOrCreateSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var settings = await ReadSettingsAsync(cancellationToken);
        var body = BuildBody(settings);
        var hash = ContentHash.OfValue(body);

        await using var connection = await factory.OpenBankAsync(cancellationToken);
        await busyRetry.RunAsync(async () =>
            await connection.ExecuteAsync(new CommandDefinition(InsertSnapshotSql, new
            {
                hash,
                capturedAt = timeProvider.GetUtcNow().ToUnixTimeSeconds(),
                body
            }, cancellationToken: cancellationToken)), cancellationToken);

        // Resolve by hash because an ignored insert leaves last_insert_rowid() stale.
        return await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(SelectSnapshotIdSql, new { hash }, cancellationToken: cancellationToken));
    }

    public async Task<LogSaveResult> SaveBatchAsync(IReadOnlyList<LogEntry> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0)
        {
            return new LogSaveResult(0, null);
        }

        var secretValues = await ReadSecretValuesAsync(cancellationToken);

        await using var connection = await factory.OpenBankAsync(cancellationToken);

        // The ceiling is enforced here too, not only by the reaper: a flush admits far more rows between
        // two reaper passes than the ceiling allows. The oldest rows are shed in the first chunk's
        // transaction, which also holds the count, so no other writer can change it in between.
        var maxRows = LogConfigKeys.ParseMaxLiveRows(
            await connection.ReadSettingAsync(LogConfigKeys.MaxRowsGlobal, cancellationToken));

        var committed = 0;
        for (var offset = 0; offset < entries.Count; offset += RowsPerChunk)
        {
            var chunk = entries.Skip(offset).Take(RowsPerChunk).ToList();
            var (sql, parameters) = BuildChunkStatement(chunk, secretValues);
            var firstChunk = offset == 0;
            try
            {
                // The retry unit is this chunk's own transaction: a chunk that committed is never
                // re-run, so a lost lock costs one chunk's delay, not a duplicated write.
                committed += await busyRetry.RunAsync(async () =>
                {
                    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                    if (firstChunk)
                    {
                        await ShedOverflowAsync(connection, transaction, entries.Count, maxRows, cancellationToken);
                    }

                    await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction,
                        cancellationToken: cancellationToken));
                    await transaction.CommitAsync(cancellationToken);
                    return chunk.Count;
                }, cancellationToken);
            }
            catch (Exception ex)
            {
                // Keep earlier chunks committed. The caller counts only the unwritten remainder.
                return new LogSaveResult(committed, ex);
            }
        }

        return new LogSaveResult(committed, null);
    }

    /// <summary>Sheds the oldest rows that <paramref name="incoming" /> new rows would push past the ceiling.</summary>
    private async Task ShedOverflowAsync(SqliteConnection connection, DbTransaction transaction, int incoming,
        int maxRows, CancellationToken cancellationToken)
    {
        var liveRows = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            CountLiveRowsSql, transaction: transaction, cancellationToken: cancellationToken));
        var overflow = (int)Math.Max(0, liveRows + incoming - maxRows);
        if (overflow > 0)
        {
            // No age cutoff: admission sheds only what the ceiling requires.
            await retention.RollUpAndDeleteAsync(
                connection, transaction, long.MinValue, overflow, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<SettingRow>> ReadSettingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        return (await connection.QueryAsync<SettingRow>(
            new CommandDefinition(SelectSettingsSql, cancellationToken: cancellationToken))).ToList();
    }

    private async Task<IReadOnlyList<string>> ReadSecretValuesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        return await secretValuesReader.ReadAsync(connection, cancellationToken);
    }

    /// <summary>
    ///     The snapshot body: a JSON object of every setting ordered by key, with each secret-valued
    ///     row replaced by <c>sha256:&lt;hash of the value&gt;</c>. The hash is over the body text, so
    ///     the same configuration always produces the same identity.
    /// </summary>
    private static string BuildBody(IReadOnlyList<SettingRow> settings)
    {
        var body = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in settings)
        {
            body[row.Key] = SecretSettingsKeys.IsSecret(row.Key)
                ? $"sha256:{ContentHash.OfValue(row.Value)}"
                : row.Value;
        }

        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    ///     One multi-row INSERT. Dapper needs one flat parameter set, so every row gets a numbered
    ///     suffix (Message0, ExceptionText0, … MessageN), exactly as the metrics writer does.
    /// </summary>
    private ChunkStatement BuildChunkStatement(IReadOnlyList<LogEntry> chunk, IReadOnlyList<string> secretValues)
    {
        var parameters = new Dictionary<string, object?>(chunk.Count * ParametersPerRow, StringComparer.Ordinal);
        var sql = new StringBuilder(InsertSql, InsertSql.Length + chunk.Count * 40);
        for (var i = 0; i < chunk.Count; i++)
        {
            if (i > 0)
            {
                sql.Append(',');
            }

            sql.Append("(@RecordedAt").Append(i)
                .Append(",@Level").Append(i)
                .Append(",@EventId").Append(i)
                .Append(",@Category").Append(i)
                .Append(",@Message").Append(i)
                .Append(",@ExceptionType").Append(i)
                .Append(",@ExceptionText").Append(i)
                .Append(",@ProjectId").Append(i)
                .Append(",@TraceId").Append(i)
                .Append(",@SpanId").Append(i)
                .Append(",@AppVersion").Append(i)
                .Append(",@SnapshotId").Append(i)
                .Append(')');

            var entry = chunk[i];
            parameters[$"RecordedAt{i}"] = entry.RecordedAt.ToUnixTimeSeconds();
            parameters[$"Level{i}"] = entry.Level;
            parameters[$"EventId{i}"] = entry.EventId;
            parameters[$"Category{i}"] = entry.Category;
            parameters[$"Message{i}"] = entry.Message.RedactSecrets(secretValues);
            parameters[$"ExceptionType{i}"] = entry.ExceptionType;
            parameters[$"ExceptionText{i}"] = entry.ExceptionText.RedactSecrets(secretValues);
            parameters[$"ProjectId{i}"] = entry.ProjectId;
            parameters[$"TraceId{i}"] = entry.TraceId;
            parameters[$"SpanId{i}"] = entry.SpanId;
            parameters[$"AppVersion{i}"] = string.IsNullOrWhiteSpace(entry.AppVersion)
                ? buildStamp.Version
                : entry.AppVersion;
            parameters[$"SnapshotId{i}"] = entry.SnapshotId;
        }

        return new ChunkStatement(sql.ToString(), parameters);
    }

    private sealed record SettingRow(string Key, string Value);

    private readonly record struct ChunkStatement(string Sql, Dictionary<string, object?> Parameters);
}
