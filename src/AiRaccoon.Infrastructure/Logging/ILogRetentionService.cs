using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace AiRaccoon.Infrastructure.Logging;

/// <summary>Sheds log rows: each one is counted into <c>log_aggregates</c> before it is deleted.</summary>
public interface ILogRetentionService
{
    /// <summary>One retention pass, in its own transaction; what the reaper and <c>logs prune</c> run.</summary>
    Task<LogRetentionReport> PruneAsync(SqliteConnection connection, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Sheds, inside the caller's transaction, rows older than <paramref name="liveCutoff" /> plus the
    ///     <paramref name="overflow" /> oldest rows.
    /// </summary>
    Task<ShedResult> RollUpAndDeleteAsync(SqliteConnection connection, DbTransaction transaction, long liveCutoff,
        int overflow, CancellationToken cancellationToken);
}
