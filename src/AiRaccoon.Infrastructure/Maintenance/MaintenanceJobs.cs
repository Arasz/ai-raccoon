using AiRaccoon.Core.Chunking;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Ingestion;
using AiRaccoon.Infrastructure.Logging;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AiRaccoon.Infrastructure.Maintenance;

/// <summary>Cadences the jobs run at. Settings, because every one of these numbers is expected to move.</summary>
public static class MaintenanceJobDefaults
{
    /// <summary>
    ///     Was 7 days on a per-process clock, which no short-lived process ever reached. Two hours
    ///     on a bank-persisted clock is a cadence a real process actually hits, and VACUUM measured
    ///     0.6 s on a 183 MB bank — the cost that made the old caution unnecessary.
    /// </summary>
    public static readonly TimeSpan VacuumInterval = TimeSpan.FromHours(2);

    /// <summary>
    ///     How often the metrics reaper checks for rows past the retention window. Independent of
    ///     <see cref="VacuumInterval" /> even though it starts at the same value — the two jobs
    ///     reap different tables for different reasons and each may move on its own.
    /// </summary>
    public static readonly TimeSpan MetricsRetentionInterval = TimeSpan.FromHours(2);

    /// <summary>
    ///     How often the log reaper runs. Same starting value as the metrics reaper and independent of
    ///     it: `log_entries` holds 2-6 KB per row, so its ceiling and its window may move on their own.
    /// </summary>
    public static readonly TimeSpan LogRetentionInterval = TimeSpan.FromHours(2);
}

/// <summary>
///     VACUUM + ANALYZE. Converted from the hosted service's own timer (ADR-0070). An explicitly
///     configured <c>maintenance.vacuum-interval-days</c> still wins — the CLI verb that sets it did
///     not stop meaning anything — and only the DEFAULT moved from 7 days to 2 hours.
/// </summary>
public sealed class VacuumJob(Func<SqliteConnection, CancellationToken, Task<TimeSpan?>>? configuredInterval = null)
    : IMaintenanceJob
{
    public const string JobName = "vacuum";

    private TimeSpan? _resolved;

    public string Name => JobName;

    public string DisplayName => "compact the bank";

    public TimeSpan? Interval => _resolved ?? MaintenanceJobDefaults.VacuumInterval;

    public async ValueTask<bool> RunAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        // The trailing semicolons are load-bearing: Dapper infers CommandType.StoredProcedure for a
        // SQL string with no whitespace, so a bare "VACUUM" throws "The CommandType 'StoredProcedure'
        // is not supported" instead of running. Found by a test asserting the job actually ran.
        await connection.ExecuteAsync(new CommandDefinition("VACUUM;", cancellationToken: cancellationToken));
        // VACUUM drops sqlite_stat1, so ANALYZE has to follow it rather than precede it.
        await connection.ExecuteAsync(new CommandDefinition("ANALYZE;", cancellationToken: cancellationToken));
        return false;
    }

    /// <summary>Reads the configured override, if any. Called by the runner before it asks for <see cref="Interval" />.</summary>
    public async Task RefreshIntervalAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (configuredInterval is not null)
        {
            _resolved = await configuredInterval(connection, cancellationToken);
            return;
        }

        var raw = await connection.ReadSettingAsync(BankMaintenanceConfigKeys.VacuumIntervalDaysGlobal,
            cancellationToken);
        _resolved = raw is null ? null : TimeSpan.FromDays(BankMaintenanceConfigKeys.ParseVacuumIntervalDays(raw));
    }
}

/// <summary>
///     Reclaims the pages ladder step v9 freed, once, without waiting for the vacuum cadence.
///     Separate from <see cref="VacuumJob" /> because it is a one-off consequence of a migration:
///     v9 rebuilds both vec0 tables and frees 42 MB on a real bank, and the file does not shrink
///     until something vacuums it.
/// </summary>
public sealed class Vec0ReclaimJob : IMaintenanceJob
{
    public const string JobName = "vec0-reclaim";

    public string Name => JobName;

    public string DisplayName => "reclaim vector-table space freed by the v9 migration";

    /// <summary>Once ever. The shape it reclaims is created exactly once, by the v9 migration.</summary>
    public TimeSpan? Interval => null;

    public async ValueTask<bool> RunAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await connection.ExecuteAsync(new CommandDefinition("VACUUM;", cancellationToken: cancellationToken));
        return false;
    }
}

/// <summary>
///     Splits rows holding more text than the embedding window into in-budget pieces (WP3 step 4).
///     Once ever: it heals a defect the write paths no longer create, so a second pass would find
///     nothing and cost a full-table tokenize to discover that. Renamed to "-v2" when the routing
///     rule gained per-file-type chunkers, so every bank still runs it once more under the new rule.
/// </summary>
public sealed class ChunkBackfillJob(
    IEntryKindClassifier entryTypeClassifier,
    IFileTypeMatcher fileTypeMatcher,
    IMarkdownChunker chunker,
    IPlainTextChunker fallbackChunker,
    TimeProvider timeProvider,
    IEmbeddingService embeddingService) : IMaintenanceJob
{
    public const string JobName = "chunk-backfill-v2";

    public string Name => JobName;

    public string DisplayName => "re-chunk entries larger than the embedding window";

    public TimeSpan? Interval => null;

    public async ValueTask<bool> RunAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var report = await new ChunkBackfill(entryTypeClassifier, fileTypeMatcher, chunker, fallbackChunker, timeProvider, embeddingService)
            .RunAsync(connection, false, cancellationToken);
        // Only a backfill that actually replaced rows leaves anything to embed.
        return report.RowsReplaced > 0;
    }
}

/// <summary>
///     Deletes `metrics` rows past the retention window
///     (docs/plans/2026-08-15-performance-metrics-implementation.md, WP4). Retention is best-effort:
///     the window bounds growth, it does not guarantee a ceiling — holding more than it is within
///     contract. Re-cast from the plan's original inline-purge shape onto ADR-0070's job list, the
///     same generalisation <see cref="VacuumJob" /> underwent.
/// </summary>
public sealed class MetricsRetentionJob(TimeProvider timeProvider) : IMaintenanceJob
{
    public const string JobName = "metrics-retention";

    public string Name => JobName;

    public string DisplayName => "purge metrics rows past the retention window";

    public TimeSpan? Interval => MaintenanceJobDefaults.MetricsRetentionInterval;

    public async ValueTask<bool> RunAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var days = await ReadRetentionDaysAsync(connection, cancellationToken);
        var cutoff = timeProvider.GetUtcNow().AddDays(-days).ToUnixTimeSeconds();
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM metrics WHERE recorded_at < @cutoff",
            new { cutoff }, cancellationToken: cancellationToken));
        // A reaper only deletes; it never leaves a row needing an embedding.
        return false;
    }

    private static async Task<int> ReadRetentionDaysAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var raw = await connection.ReadSettingAsync(MetricsConfigKeys.RetentionDaysGlobal, cancellationToken);
        return MetricsConfigKeys.ParseRetentionDays(raw);
    }
}

/// <summary>
///     Bounds the bank's log sink (ADR-0156 (c) and (f)) on the job list: rows past the 14-day live
///     window are rolled up into `log_aggregates` and then deleted, in that order and in one
///     transaction, and a live table past `logs.max-rows` sheds its oldest rows the same way so a
///     failure storm cannot fill the bank inside the window. The pass itself lives in
///     <see cref="LogRetentionService" />, which `logs prune` calls too.
/// </summary>
public sealed partial class LogRetentionJob(LogRetentionService retention, ILogger<LogRetentionJob> logger) : IMaintenanceJob
{
    public const string JobName = "log-retention";

    /// <summary>The retention pass this job runs: the container's, the same one `logs prune` calls.</summary>
    internal LogRetentionService Retention => retention;

    public string Name => JobName;

    public string DisplayName => "roll up and delete log rows past their windows";

    public TimeSpan? Interval => MaintenanceJobDefaults.LogRetentionInterval;

    public async ValueTask<bool> RunAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var report = await retention.PruneAsync(connection, cancellationToken);
        Log.Pruned(logger, report.LiveRowsDeleted, report.AggregateRowsWritten, report.AggregatesPruned);
        if (report.OverflowRows > 0)
        {
            // Overflow is what the table held beyond the ceiling, so their sum is the count before the pass.
            Log.CeilingEnforced(logger, report.MaxRows + report.OverflowRows, report.MaxRows, report.OverflowRows);
        }

        // A reaper only deletes; it never leaves a row needing an embedding.
        return false;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 980, Level = LogLevel.Information,
            Message = "Log retention rolled {LiveRows} live rows into {AggregateRows} aggregate rows and pruned {PrunedAggregates} expired aggregate rows")]
        public static partial void Pruned(ILogger logger, int liveRows, int aggregateRows, int prunedAggregates);

        [LoggerMessage(EventId = 981, Level = LogLevel.Warning,
            Message = "log_entries held {LiveRows} rows, over its {MaxRows}-row ceiling: the {Overflow} oldest were rolled up and deleted")]
        public static partial void CeilingEnforced(ILogger logger, int liveRows, int maxRows, int overflow);
    }
}
