using System.Data.Common;
using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace AiRaccoon.Infrastructure.Logging;

/// <summary>What one reaper pass did, for the job's log line and the CLI's <c>logs prune</c> output.</summary>
public sealed record LogRetentionReport(
    int LiveRowsDeleted,
    int AggregateRowsWritten,
    int OverflowRows,
    int MaxRows,
    int AggregatesPruned);

/// <summary>What one shed did: the aggregate rows it wrote and the live rows it deleted.</summary>
internal readonly record struct ShedResult(int AggregateRows, int DeletedRows);

/// <summary>
///     Bounds the bank's log sink (ADR-0156 (f)): roll up, then delete, in one transaction. A crash
///     between the two statements rolls both back, so a row is never deleted before it is rolled up
///     and a retry never counts it twice; the order is asserted by a test hook because one
///     transaction makes "both untouched" true for any statement order.
///     <para>
///         The live table is bounded twice: the 14-day window, and a hard row ceiling
///         (<c>logs.max-rows</c>) applied in the same pass, because a failure storm is not bounded by
///         time. Both predicates name the same rows in the roll-up and in the delete, so the shed rows
///         are summarised before they go. The same service is what <c>logs prune</c> calls.
///     </para>
/// </summary>
public sealed class LogRetentionService(TimeProvider timeProvider)
{
    /// <summary>The hour a row's bucket starts at: the floor its roll-up groups on.</summary>
    private const string BucketStart = "recorded_at - (recorded_at % 3600)";

    /// <summary>
    ///     The rows this pass sheds: past the live window, plus the oldest rows past the ceiling.
    ///     Both statements below use this one predicate, so the roll-up covers exactly what it deletes,
    ///     and <c>LIMIT 0</c> leaves the ceiling arm empty on a table that is under it.
    /// </summary>
    private const string DeadLiveRows = """
                                        recorded_at < @liveCutoff
                                        OR id IN (SELECT id FROM log_entries ORDER BY recorded_at, id LIMIT @overflow)
                                        """;

    /// <summary>
    ///     The roll-up. <c>MAX(app_version)</c> is load-bearing: <c>log_aggregates.app_version</c> is
    ///     NOT NULL, so a SELECT that omits it throws on the first pass that has rows to roll up.
    ///     <c>app_version = excluded.app_version</c> in the conflict clause follows from the same
    ///     column, and <c>count = count + excluded.count</c> is idempotent only because the DELETE
    ///     below is in the same transaction.
    /// </summary>
    private const string RollUpSql = $"""
                                      INSERT INTO log_aggregates (bucket_start, level, event_id, category, exception_type, count, first_seen_at, last_seen_at, app_version, sample_trace_id)
                                      SELECT {BucketStart}, level, COALESCE(event_id, 0), category, COALESCE(exception_type, ''),
                                             COUNT(*), MIN(recorded_at), MAX(recorded_at), MAX(app_version), MAX(trace_id)
                                      FROM log_entries
                                      WHERE {DeadLiveRows}
                                      GROUP BY {BucketStart}, level, COALESCE(event_id, 0), category, COALESCE(exception_type, '')
                                      ON CONFLICT(bucket_start, level, category, event_id, exception_type) DO UPDATE SET
                                          count = count + excluded.count,
                                          first_seen_at = MIN(first_seen_at, excluded.first_seen_at),
                                          last_seen_at = MAX(last_seen_at, excluded.last_seen_at),
                                          app_version = excluded.app_version,
                                          sample_trace_id = COALESCE(sample_trace_id, excluded.sample_trace_id)
                                      """;

    private const string DeleteLiveRowsSql = $"DELETE FROM log_entries WHERE {DeadLiveRows}";

    /// <summary>The same bound one level down: the aggregate is what the live rows become, so it needs a window too.</summary>
    private const string DeleteExpiredAggregatesSql = "DELETE FROM log_aggregates WHERE bucket_start < @aggregateCutoff";

    private const string CountLiveRowsSql = "SELECT COUNT(*) FROM log_entries";

    /// <summary>
    ///     Test seam only: runs inside the pass's transaction, after the roll-up and before the DELETE,
    ///     so a test can assert the order and a failure here rolls both statements back.
    ///     <see cref="AsyncLocal{T}" />, not a plain static field: xUnit runs test classes in parallel
    ///     and a plain static would leak a thrown hook into every other test. Null (no-op) in production.
    /// </summary>
    internal static readonly AsyncLocal<Func<SqliteConnection, DbTransaction, CancellationToken, Task>?>
        TestOnlyBetweenRollupAndDeleteAsync = new();

    /// <summary>
    ///     Attempts, at most, of one prune. The pass reads <c>overflow</c> inside a deferred
    ///     transaction, so a second pruner that commits in that window leaves this one's snapshot
    ///     stale and SQLite answers SQLITE_BUSY_SNAPSHOT on the first write — the loser rolls back and
    ///     re-reads, and one immediate retry is enough for that. Anything else is a real failure.
    /// </summary>
    private const int MaxAttempts = 2;

    /// <summary>
    ///     One retention pass, and the entry point <c>logs prune</c> calls. Reads the ceiling from
    ///     <c>logs.max-rows</c>; the two windows are <see cref="LogConfigKeys.LiveRetentionDays" /> and
    ///     <see cref="LogConfigKeys.AggregateRetentionDays" />.
    /// </summary>
    /// <summary>Passes this instance has run, so a test can tell which instance a caller used.</summary>
    internal int PruneCalls { get; private set; }

    public async Task<LogRetentionReport> PruneAsync(SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        PruneCalls++;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await PruneOnceAsync(connection, cancellationToken);
            }
            catch (Exception ex) when (ex.IsBankBusy() && attempt < MaxAttempts)
            {
                // Another pruner won the race between this pass's read and its first write.
                // The transaction rolled back with the exception, so the retry starts from a
                // fresh snapshot and counts the same rows exactly once.
            }
        }
    }

    private async Task<LogRetentionReport> PruneOnceAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var maxRows = LogConfigKeys.ParseMaxLiveRows(
            await connection.ReadSettingAsync(LogConfigKeys.MaxRowsGlobal, cancellationToken));
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var liveRows = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            CountLiveRowsSql, transaction: transaction, cancellationToken: cancellationToken));
        var overflow = (int)Math.Max(0, liveRows - maxRows);
        var parameters = new
        {
            liveCutoff = now - Seconds(LogConfigKeys.LiveRetentionDays),
            aggregateCutoff = now - Seconds(LogConfigKeys.AggregateRetentionDays),
            overflow
        };

        var shed = await RollUpAndDeleteAsync(
            connection, transaction, parameters.liveCutoff, overflow, cancellationToken);
        var prunedAggregates = await connection.ExecuteAsync(new CommandDefinition(
            DeleteExpiredAggregatesSql, parameters, transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);

        return new LogRetentionReport(shed.DeletedRows, shed.AggregateRows, overflow, maxRows, prunedAggregates);
    }

    /// <summary>
    ///     The one way a live row is shed: counted into <c>log_aggregates</c>, then deleted, inside the
    ///     caller's transaction. Sheds rows older than <paramref name="liveCutoff" /> plus the
    ///     <paramref name="overflow" /> oldest rows.
    /// </summary>
    internal static async Task<ShedResult> RollUpAndDeleteAsync(SqliteConnection connection,
        DbTransaction transaction, long liveCutoff, int overflow, CancellationToken cancellationToken)
    {
        var parameters = new { liveCutoff, overflow };
        var aggregateRows = await connection.ExecuteAsync(new CommandDefinition(
            RollUpSql, parameters, transaction, cancellationToken: cancellationToken));

        var hook = TestOnlyBetweenRollupAndDeleteAsync.Value;
        if (hook is not null)
        {
            await hook(connection, transaction, cancellationToken);
        }

        var deletedRows = await connection.ExecuteAsync(new CommandDefinition(
            DeleteLiveRowsSql, parameters, transaction, cancellationToken: cancellationToken));
        return new ShedResult(aggregateRows, deletedRows);
    }

    private static long Seconds(int days) => (long)TimeSpan.FromDays(days).TotalSeconds;
}
