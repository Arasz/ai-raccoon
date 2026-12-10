using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Metrics;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Ingestion;
using Dapper;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using static AiRaccoon.Infrastructure.Sqlite.Sql;

namespace AiRaccoon.Infrastructure.Sqlite.Memory;

/// <summary>
///     Replace-by-path: the watch digest's fingerprint-gated <see cref="ReplaceIfFileChangedAsync" />
///     and a repair's unconditional <see cref="ReplaceAsync" />, both over one shared transactional core.
/// </summary>
public sealed partial class SqliteMemoryStore
{
    /// <summary>A stale claim (its holder crashed mid-chunk and never released it) can be reclaimed after this long.</summary>
    internal static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     Watch-digest replace-by-path: skips when the stored fingerprint already equals
    ///     <paramref name="fileHash" />, else runs the same replace <see cref="ReplaceAsync" /> does.
    ///     The check runs under <see cref="ReplaceCoreAsync" />'s own write lock (its
    ///     <paramref name="fileHash" />-comparing <c>guard</c>), not a separate connection — two
    ///     digests racing the same stale-to-new transition still chunk and embed exactly once.
    /// </summary>
    public Task<ReplaceResult> ReplaceIfFileChangedAsync(string projectId, string path, string fileHash,
        CancellationToken cancellationToken = default) =>
        ReplaceIfChangedCoreAsync(projectId, path, fileHash,
            async connection =>
            {
                var stored = await connection.ExecuteScalarAsync<string?>(Def(MemorySql.SelectWatchFile, new { projectId, path }, cancellationToken));
                return !string.Equals(stored, fileHash, StringComparison.Ordinal);
            }, null, cancellationToken);

    /// <summary>
    ///     Unconditional replace-by-path: runs <see cref="ReplaceCoreAsync" /> regardless of the
    ///     stored fingerprint — for a repair re-chunking a file whose content has not changed.
    /// </summary>
    public Task ReplaceAsync(string projectId, string path, string fileHash,
        CancellationToken cancellationToken = default) =>
        ReplaceIfChangedCoreAsync(projectId, path, fileHash, null, null, cancellationToken);

    /// <summary>
    ///     Context-preserving unconditional replace-by-path (config-D F1/F2): the same re-ingest as
    ///     <see cref="ReplaceAsync(string, string, string, CancellationToken)" />, but under
    ///     <paramref name="context" /> and pruning only that bucket's rows — so the same path stored
    ///     in two contexts keeps both instead of one replace deleting the other. A null context
    ///     behaves as the plain replace.
    /// </summary>
    public Task ReplaceAsync(string projectId, string path, string fileHash, string? context,
        CancellationToken cancellationToken = default) =>
        ReplaceIfChangedCoreAsync(projectId, path, fileHash, null, context, cancellationToken);

    /// <summary>
    ///     ADR-0168 decision 4: taken before the digest opens the file, released before the replace takes
    ///     its own claim. False means another holder owns the path.
    /// </summary>
    public async Task<bool> TryClaimDigestAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        await using var connection = await factory.OpenBankAsync(cancellationToken);
        var claimed = await connection.ExecuteAsync(Def(MemorySql.TryClaimWatchDigest, new
        {
            projectId,
            path,
            claimedAt = timeProvider.GetUtcNow().ToUnixTimeSeconds(),
            staleAfterSeconds = (long)ClaimStaleAfter.TotalSeconds
        }, cancellationToken));
        return claimed > 0;
    }

    /// <summary>
    ///     Best effort by contract: it runs from the digest's <c>finally</c>, so a busy bank here must
    ///     not replace the exception the digest is already unwinding. A failed release leaves the row
    ///     to go stale after <see cref="ClaimStaleAfter" />, which the next digest takes over.
    /// </summary>
    public async Task<bool> ReleaseDigestClaimAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        try
        {
            await using var connection = await factory.OpenBankAsync(cancellationToken);
            await connection.ExecuteAsync(
                Def(MemorySql.ReleaseWatchDigestClaim, new { projectId, path }, cancellationToken));
            return true;
        }
        catch (Exception releaseEx)
        {
            Log.ClaimReleaseFailed(logger, path, releaseEx);
            return false;
        }
    }

    /// <summary>
    ///     Direct-tool ingest that replaces the path's chunk set (Defect B). Ingest runs first and
    ///     reports the chunks it wrote or rediscovered unchanged; anything else still stored for the
    ///     path is a leftover of a previous chunking and is pruned.
    ///     <para>
    ///         Ingest-then-prune, not delete-then-ingest: a blanket delete rewrites every row of an
    ///         UNCHANGED file and re-queues its embeddings, and `ingest_directory` walks per
    ///         file, so a no-op directory re-ingest would demote the whole tree in hybrid search
    ///         until it drained.
    ///     </para>
    ///     <para>
    ///         The ingest leaves its row(s) `embed_state = 'pending'` and deliberately does NOT run
    ///         inside the prune's transaction — each insert autocommits, so by the time this method
    ///         enqueues the embed-drain signal below, the rows it is signaling for already exist.
    ///         Only the prune takes the write lock, and only for one DELETE. A crash between the two
    ///         leaves the stale rows exactly where today's code leaves them, so the window costs
    ///         nothing that is not already the status quo.
    ///     </para>
    ///     No watch fingerprint is written: a direct ingest of a file nobody watches must not claim
    ///     one.
    /// </summary>
    internal async Task<int> ReplaceForDirectIngestAsync(string projectId, string path, string? context, CancellationToken cancellationToken)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);

        var ingestResult = await fileIngestor.IngestFileAsync(connection, projectId, path, context, cancellationToken);

        await PruneChunksNotIn(connection, projectId, path, ingestResult.ChunkHashes ?? [],
            ingestResult.CodeChunkHashes, cancellationToken);

        embedDrainPump.SignalWritten(ingestResult.WrittenCorpus);
        return ingestResult.RowsInserted;
    }

    /// <summary>
    ///     Deletes what the ingest did not account for, holding the write lock only for that (its own
    ///     short <c>BEGIN IMMEDIATE</c>/<c>COMMIT</c> around <see cref="PruneAsync" />) — the shape
    ///     every caller but <see cref="ReplaceCoreAsync" /> wants. <see cref="ReplaceCoreAsync" />
    ///     instead calls <see cref="PruneAsync" /> directly, inside its own already-open transaction,
    ///     since it has more to do (guard re-check, fingerprint) under the same lock.
    /// </summary>
    private async Task PruneChunksNotIn(SqliteConnection connection, string projectId, string path,
        IReadOnlyList<string> keep, IReadOnlyList<string>? keepCode, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () => { await PruneAsync(connection, projectId, path, keep, keepCode, null, cancellationToken); }, cancellationToken);

    /// <summary>
    ///     Deletes what the ingest did not account for. The caller holds the write lock for this
    ///     (and whatever else shares its transaction) — this method issues no BEGIN/COMMIT of its
    ///     own. The embed-queue capture/restore comes along because the delete fires
    ///     <c>promotion_queue_entries_ad</c> (ADR-0023); <c>RestoreQueueRowsStillBacked</c> restores
    ///     only rows a surviving entry still backs, so a pruned chunk's queue row correctly goes
    ///     with it. `code_entries` has no promotion-queue trigger, so its leg needs no such dance.
    ///     <paramref name="keepCode" /> null (#436) means the ingest has no trustworthy code-corpus
    ///     chunk set to prune by — never a stand-in chunker's zero chunks read as "delete
    ///     everything" — so the code leg is skipped entirely rather than run with an empty keep list.
    ///     <para>
    ///         WP12 review finding: a KEPT hash (still in <paramref name="keep" />) is never deleted
    ///         from `entries`, so the cascade above never fires for it — a discarded hash whose row
    ///         survives a replace (unchanged content) would otherwise keep its stale
    ///         `promotion_queue` row forever. <see cref="MemorySql.DeleteDiscardedQueueRowsForSourcePath" />
    ///         sweeps that residue explicitly, scoped to this path.
    ///     </para>
    ///     <para>
    ///         Residual #4: the entries leg is tombstoned before it deletes (same predicate,
    ///         <see cref="MemorySql.TombstoneFromPredicate" />), inside the caller's transaction — a
    ///         stale chunk a watcher CHANGE prunes must not resurrect on a peer's next sync pull. The
    ///         code-corpus leg is never tombstoned: `code_entries` has no `scope` column and never syncs.
    ///     </para>
    /// </summary>
    private async Task PruneAsync(SqliteConnection connection, string projectId, string path,
        IReadOnlyList<string> keep, IReadOnlyList<string>? keepCode, string? pruneContext,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(Def(MemorySql.CreateQueueRestoreTable, null, cancellationToken));
        await connection.ExecuteAsync(
            Def(MemorySql.CaptureQueueRowsForSourcePath,
                new { projectId, path, subtreeLow = PathSubtree.Low(path), subtreeHigh = PathSubtree.High(path) }, cancellationToken));
        await connection.ExecuteAsync(
            Def(MemorySql.DeleteDiscardedQueueRowsForSourcePath,
                new { projectId, path, subtreeLow = PathSubtree.Low(path), subtreeHigh = PathSubtree.High(path) }, cancellationToken));

        var deletedAt = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var ctx = pruneContext is null ? null : MemorySql.ContextKeyFor(pruneContext, projectId);
        var deleteAllPredicate = pruneContext is null
            ? MemorySql.DeleteAllChunksForPathPredicate
            : MemorySql.DeleteAllChunksForPathBucketPredicate;
        var deleteAll = pruneContext is null ? MemorySql.DeleteAllChunksForPath : MemorySql.DeleteAllChunksForPathBucket;
        var deleteExceptPredicate = pruneContext is null
            ? MemorySql.DeleteChunksForPathExceptPredicate
            : MemorySql.DeleteChunksForPathExceptBucketPredicate;
        var deleteExcept = pruneContext is null
            ? MemorySql.DeleteChunksForPathExcept
            : MemorySql.DeleteChunksForPathExceptBucket;
        if (keep.Count == 0)
        {
            await connection.ExecuteAsync(
                Def(MemorySql.TombstoneFromPredicate(deleteAllPredicate),
                    new { projectId, path, deletedAt, ctx }, cancellationToken));
            await connection.ExecuteAsync(
                Def(deleteAll, new { projectId, path, ctx }, cancellationToken));
        }
        else
        {
            await connection.ExecuteAsync(
                Def(MemorySql.TombstoneFromPredicate(deleteExceptPredicate),
                    new { projectId, path, keep, deletedAt, ctx }, cancellationToken));
            await connection.ExecuteAsync(
                Def(deleteExcept, new { projectId, path, keep, ctx }, cancellationToken));
        }

        if (keepCode is not null)
        {
            var codeParams = new
            {
                projectId,
                path,
                subtreeLow = PathSubtree.Low(path),
                subtreeHigh = PathSubtree.High(path),
                keep = keepCode
            };
            await connection.ExecuteAsync(keepCode.Count == 0
                ? Def(MemorySql.DeleteAllCodeChunksForPath, codeParams, cancellationToken)
                : Def(MemorySql.DeleteCodeChunksForPathExcept, codeParams, cancellationToken));
        }

        await connection.ExecuteAsync(Def(MemorySql.RestoreQueueRowsStillBacked, null, cancellationToken));
    }

    private async Task<ReplaceResult> ReplaceIfChangedCoreAsync(string projectId, string path, string fileHash,
        Func<SqliteConnection, Task<bool>>? guard, string? context, CancellationToken cancellationToken)
    {
        var result = await ReplaceCoreAsync(projectId, path, fileHash, guard, context, true, cancellationToken);
        return new ReplaceResult(result.Ran, result.Corpus, result.Skipped);
    }

    /// <summary>
    ///     Replace-by-path (WP12 Fix A): the chunker runs OUTSIDE the write lock (ingest-then-prune,
    ///     same shape as <see cref="ReplaceForDirectIngestAsync" />), gated by an unlocked
    ///     <paramref name="guard" /> then a claim transaction that lets only one of two racing
    ///     replaces on the same path chunk it (<see cref="MemorySql.TryClaimWatchDigest" /> — the
    ///     fingerprint alone can't gate this, it's written last). See <see cref="PruneAsync" />'s
    ///     doc comment for the trade against the old delete-then-ingest shape.
    /// </summary>
    private async Task<ReplaceCoreResult> ReplaceCoreAsync(string projectId, string path,
        string? fileHash, Func<SqliteConnection, Task<bool>>? guard, string? context, bool fingerprint,
        CancellationToken cancellationToken)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);

        await connection.ActivateSharedAsync(projectId, scope, cancellationToken);

        if (guard is not null && !await guard(connection))
        {
            return new ReplaceCoreResult(false, 0, CorpusKind.Neither);
        }

        var ownsClaim = false;
        if (guard is not null)
        {
            ownsClaim = await TryClaimChunkerAsync(connection, projectId, path, guard, cancellationToken);
            if (!ownsClaim)
            {
                return new ReplaceCoreResult(false, 0, CorpusKind.Neither);
            }
        }

        try
        {
            var ingestResult = await fileIngestor.IngestFileAsync(connection, projectId, path, context, cancellationToken);

            var waitFrom = timeProvider.GetTimestamp();
            await BeginTransaction(connection, cancellationToken);
            var waitMs = timeProvider.GetElapsedTime(waitFrom).TotalMilliseconds;
            var heldFrom = timeProvider.GetTimestamp();

            try
            {
                return await ExecuteReplacementAsync(connection, ingestResult, projectId, path, fileHash, context, fingerprint, ownsClaim, heldFrom, waitMs, cancellationToken);
            }
            catch
            {
                await RollbackTransaction(connection);
                throw;
            }
        }
        catch when (ownsClaim)
        {
            try
            {
                await using var releaseConnection = await factory.OpenBankAsync(CancellationToken.None);
                await releaseConnection.ExecuteAsync(Def(MemorySql.ReleaseWatchDigestClaim, new { projectId, path }, CancellationToken.None));
            }
            catch (Exception releaseEx)
            {
                Log.ClaimReleaseFailed(logger, path, releaseEx);
            }

            throw;
        }
    }

    private static async Task RollbackTransaction(SqliteConnection connection) => await connection.ExecuteAsync(new CommandDefinition("ROLLBACK", cancellationToken: CancellationToken.None));

    private async Task<ReplaceCoreResult> ExecuteReplacementAsync(SqliteConnection connection, FileIngestResult ingestResult, string projectId, string path, string? fileHash, string? context,
        bool fingerprint, bool ownsClaim,
        long heldFrom, double waitMs, CancellationToken cancellationToken)
    {
        await PruneAsync(connection, projectId, path, ingestResult.ChunkHashes ?? [], ingestResult.CodeChunkHashes, context, cancellationToken);

        if (ownsClaim)
        {
            await connection.ExecuteAsync(Def(MemorySql.ReleaseWatchDigestClaim, new { projectId, path }, cancellationToken));
        }

        switch (fingerprint)
        {
            case true when ingestResult.FingerprintEligible:
                await connection.ExecuteAsync(
                    Def(MemorySql.UpsertWatchFile,
                        new
                        {
                            projectId,
                            path,
                            fileHash,
                            updatedAt = timeProvider.GetUtcNow().ToUnixTimeSeconds()
                        }, cancellationToken));
                break;
            case true:
                // ADR-0153: a skip-marked stamp — catch-up sees the file as unchanged, yet the marker
                // equals no real hash, so the next digest of this path still runs the replace.
                await connection.ExecuteAsync(
                    Def(MemorySql.UpsertWatchFile,
                        new
                        {
                            projectId,
                            path,
                            fileHash = MemorySql.SkippedFileHashPrefix + fileHash,
                            updatedAt = timeProvider.GetUtcNow().ToUnixTimeSeconds()
                        }, cancellationToken));
                break;
        }

        await CommitTransaction(connection, cancellationToken);

        var heldMs = timeProvider.GetElapsedTime(heldFrom).TotalMilliseconds;
        Log.TransactionHeld(logger, waitMs, heldMs, ingestResult.RowsInserted);

        RecordReplaceLockMetrics(projectId, waitMs, heldMs, ingestResult.RowsInserted);

        return new ReplaceCoreResult(true, ingestResult.RowsInserted, ingestResult.WrittenCorpus, ingestResult.Skipped);
    }

    /// <summary>
    ///     A short <c>BEGIN IMMEDIATE</c> that re-checks <paramref name="guard" /> authoritatively
    ///     (a racer that already committed while this call waited for the lock) and, if still
    ///     stale, claims the chunker for <paramref name="path" /> — <see cref="MemorySql.TryClaimWatchDigest" />'s
    ///     affected-row count says whether this call now owns it. Either way the lock is released
    ///     immediately after; the chunker itself never runs under it.
    /// </summary>
    private async Task<bool> TryClaimChunkerAsync(SqliteConnection connection, string projectId, string path,
        Func<SqliteConnection, Task<bool>> guard, CancellationToken cancellationToken)
    {
        var waitFrom = timeProvider.GetTimestamp();
        await BeginTransaction(connection, cancellationToken);
        var waitMs = timeProvider.GetElapsedTime(waitFrom).TotalMilliseconds;
        var heldFrom = timeProvider.GetTimestamp();
        try
        {
            if (!await guard(connection))
            {
                await CommitTransaction(connection, cancellationToken);
                var declinedHeldMs = timeProvider.GetElapsedTime(heldFrom).TotalMilliseconds;
                Log.ReplaceSkipped(logger, waitMs, declinedHeldMs, "a racing digest already committed the fingerprint");
                RecordReplaceLockMetrics(projectId, waitMs, declinedHeldMs, 0);
                return false;
            }

            var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
            var claimed = await connection.ExecuteAsync(
                Def(MemorySql.TryClaimWatchDigest,
                    new { projectId, path, claimedAt = now, staleAfterSeconds = (long)ClaimStaleAfter.TotalSeconds },
                    cancellationToken)) > 0;

            await CommitTransaction(connection, cancellationToken);

            if (claimed)
            {
                return claimed;
            }

            var heldMs = timeProvider.GetElapsedTime(heldFrom).TotalMilliseconds;
            Log.ReplaceSkipped(logger, waitMs, heldMs, "another digest holds this path's claim");
            RecordReplaceLockMetrics(projectId, waitMs, heldMs, 0);

            return claimed;
        }
        catch
        {
            // Uncancellable: a cancelled token would skip the ROLLBACK and return the pooled connection mid-transaction.
            await RollbackTransaction(connection);
            throw;
        }
    }

    private static async Task BeginTransaction(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition("BEGIN IMMEDIATE", cancellationToken: cancellationToken));

    private static async Task CommitTransaction(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition("COMMIT", cancellationToken: cancellationToken));

    /// <summary>
    ///     WP11 (log-values-as-metrics) + WP12 (wait/held split): EventId 899's wait/held ms and row
    ///     count, recorded beside the log line above — same values, not a second computation. Under
    ///     the WRITING project's own id: unlike a drain pass, a replace transaction always has one.
    /// </summary>
    private void RecordReplaceLockMetrics(string projectId, double waitMs, double heldMs, int rows)
    {
        var now = timeProvider.GetUtcNow();
        measurements.Record(new Measurement(MetricsConfigKeys.ReplaceWaitMsMetricName,
            MeasurementKind.Histogram, waitMs, "ms", now, projectId));
        measurements.Record(new Measurement(MetricsConfigKeys.ReplaceHeldMsMetricName,
            MeasurementKind.Histogram, heldMs, "ms", now, projectId));
        measurements.Record(new Measurement(MetricsConfigKeys.ReplaceRowsMetricName,
            MeasurementKind.Histogram, rows, "count", now, projectId));
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 898, Level = LogLevel.Warning,
            Message = "Releasing the watch-digest chunk claim for {Path} failed; it will self-heal after ClaimStaleAfter")]
        public static partial void ClaimReleaseFailed(ILogger logger, string path, Exception exception);

        [LoggerMessage(EventId = 899, Level = LogLevel.Information,
            Message = "Replace-by-path waited {WaitMs:F1} ms for the write lock and held it {HeldMs:F1} ms ({Rows} row(s) written)")]
        public static partial void TransactionHeld(ILogger logger, double waitMs, double heldMs, int rows);

        /// <summary>
        ///     ADR-0151: a digest that lost the race for its own path wrote nothing, which is the
        ///     correct outcome — Debug, so a healthy skip is not printed beside the writes.
        /// </summary>
        [LoggerMessage(EventId = 896, Level = LogLevel.Debug,
            Message = "Replace-by-path skipped ({Reason}): waited {WaitMs:F1} ms for the write lock and held it {HeldMs:F1} ms (0 row(s) written)")]
        public static partial void ReplaceSkipped(ILogger logger, double waitMs, double heldMs, string reason);
    }

    /// <summary><see cref="ReplaceCoreAsync" />'s outcome: whether it ran at all, the rows it wrote, and which corpus.</summary>
    [UsedImplicitly]
    private readonly record struct ReplaceCoreResult(bool Ran, int Rows, CorpusKind Corpus, SkipReason? Skipped = null);
}
