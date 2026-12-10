using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Projects;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Sqlite;
using Dapper;

namespace AiRaccoon.Infrastructure.Watch;

/// <summary>Persistence seam for watches + per-file fingerprints (docs/plans/file-watcher-implementation.md S4 unit tests fake this).</summary>
public interface IWatchStore
{
    Task AddWatchAsync(string projectId, string path, long createdAt, long lastChangeTs,
        CancellationToken cancellationToken = default);

    /// <summary>Drops the watch and its fingerprints; true when a registration existed.</summary>
    Task<bool> RemoveWatchAsync(string projectId, string path, CancellationToken cancellationToken = default);

    /// <summary>
    ///     No-overlapping-watches atomicity, resolved AND committed under one lock
    ///     (docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §2.2, review codereviewer
    ///     MUST-FIX 7 + TOCTOU close): opens ONE <c>BEGIN IMMEDIATE</c> transaction, reads the
    ///     project's CURRENT watches from inside it, resolves <paramref name="candidate" /> against
    ///     that just-acquired snapshot via <paramref name="overlapResolver" />, then (when accepted)
    ///     prunes the losers (row + cascaded <c>watch_files</c>) and registers the new watch — all
    ///     before <c>COMMIT</c>. Two concurrent callers can never both decide "I win" against the
    ///     same stale pre-lock snapshot: the second caller's own <c>BEGIN IMMEDIATE</c> blocks until
    ///     the first commits, so it can only ever resolve against the first caller's already-durable
    ///     state. The caller updates runtime (<c>WatchPipeline</c>) state AFTER this returns, driven
    ///     by the returned <see cref="WatchOverlapDecision" />.
    /// </summary>
    Task<WatchOverlapDecision> ResolveAndAddAsync(string projectId, WatchOverlapCandidate candidate,
        IWatchOverlapResolver overlapResolver, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WatchRegistration>> ListWatchesAsync(CancellationToken cancellationToken = default);

    Task UpdateLastChangeAsync(string projectId, string path, long lastChangeTs,
        CancellationToken cancellationToken = default);

    Task<string?> GetFileHashAsync(string projectId, string path, CancellationToken cancellationToken = default);

    /// <summary>True when the path, or any file under it, has a fingerprint — i.e. the digest stored something for it.</summary>
    Task<bool> HasFingerprintAtOrUnderAsync(string projectId, string path, CancellationToken cancellationToken = default);

    Task UpsertFileHashAsync(string projectId, string path, string fileHash, long updatedAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Refreshes the timestamp of a fingerprint the caller has just proved unchanged, but only while
    ///     the row still holds that same hash, size and write time. False means another process stored a
    ///     new state, so the caller must not settle the file.
    /// </summary>
    Task<bool> TouchFileStampAsync(string projectId, string path, string fileHash, long size, long mtime,
        long updatedAt, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Records the size and write time of a file whose content the caller has just read and matched,
    ///     but only while the row still holds that same hash. False means another process replaced the
    ///     file meanwhile, so the caller must leave the path due rather than settle its own copy.
    /// </summary>
    Task<bool> StampFileIfHashAsync(string projectId, string path, string fileHash, long size, long mtime,
        long updatedAt, CancellationToken cancellationToken = default);

    /// <summary>Lists every fingerprinted file path for the project (catch-up reconciliation).</summary>
    Task<IReadOnlyList<string>> ListFilesAsync(string projectId, CancellationToken cancellationToken = default);

    /// <summary>Maps every fingerprinted file path for the project to when its fingerprint was written and the file's size then.</summary>
    Task<IReadOnlyDictionary<string, WatchFileStamp>> ListFileStampsAsync(string projectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Records the file length and mtime the digest saw, beside an existing fingerprint; a path
    ///     without one is left alone. <paramref name="mtime" /> is null when there was no file to
    ///     measure (a set-aside stamp).
    /// </summary>
    Task SetFileStampAsync(string projectId, string path, long? size, long? mtime,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Drops the recorded size and mtime for every fingerprint under the watch, so the next digest
    ///     reads each file instead of trusting its metadata. A full re-scan calls this: it exists
    ///     because a fingerprint may be wrong, and the metadata pre-check would otherwise keep a wrong
    ///     one forever.
    /// </summary>
    Task InvalidateFileStampsAsync(string projectId, string watchPath,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     The path's whole fingerprint — hash, write time, size, mtime — in one read, or null when
    ///     none is stored. The metadata pre-check needs the hash too, and a second round trip would
    ///     cost exactly what the pre-check exists to save.
    /// </summary>
    Task<WatchFileFingerprint?> GetFileFingerprintAsync(string projectId, string path,
        CancellationToken cancellationToken = default);
}

/// <summary>A fingerprint as the digest wrote it: content hash, bank write time, file length, file mtime.</summary>
public sealed record WatchFileFingerprint(string Hash, long UpdatedAt, long? Size, long? Mtime);

/// <summary>A fingerprint's unix-second write time and the file length the digest saw (null before sizes were recorded).</summary>
public sealed record WatchFileStamp(long UpdatedAt, long? Size, bool Skipped = false);

/// <summary>
///     Dapper impl of IWatchStore over the watches/watch_files tables (MemorySql consts); also
///     the server-side default for <see cref="IWatchRegisteredStore" /> (ADR-0075 amendment) —
///     overridden by LazyServerSettingsStore for the CLI graph, same shape as SqliteMaintenanceStatsStore.
/// </summary>
public sealed class WatchStore(ISqliteConnectionFactory factory, ISharedProjectScope scope)
    : IWatchStore, IWatchRegisteredStore
{
    public async Task AddWatchAsync(string projectId, string path, long createdAt, long lastChangeTs,
        CancellationToken cancellationToken = default)
    {
        AssertCanonical(projectId);
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(MemorySql.InsertWatchIfAbsent,
                new { projectId, path, createdAt, lastChangeTs }, cancellationToken: cancellationToken));
    }

    public async Task<bool> RemoveWatchAsync(string projectId, string path, CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);

        var deleted = 0;
        await connection.InWriteTransactionAsync(async () =>
        {
            await connection.ExecuteAsync(
                new CommandDefinition(MemorySql.DeleteWatchFilesByProjectPathCascade,
                    new { projectId, path, subtreeLow = PathSubtree.Low(path), subtreeHigh = PathSubtree.High(path) }, cancellationToken: cancellationToken));
            deleted = await connection.ExecuteAsync(
                new CommandDefinition(MemorySql.DeleteWatch, new { projectId, path },
                    cancellationToken: cancellationToken));
        }, cancellationToken);
        return deleted > 0;
    }

    public async Task<WatchOverlapDecision> ResolveAndAddAsync(string projectId, WatchOverlapCandidate candidate,
        IWatchOverlapResolver overlapResolver, CancellationToken cancellationToken = default)
    {
        AssertCanonical(projectId);
        await using var connection = await factory.OpenBankAsync(cancellationToken);

        return await connection.InWriteTransactionAsync(async () =>
        {
            await connection.RequireSharedAvailableAsync(projectId, scope, cancellationToken);

            // S4 TOCTOU close: read the project's CURRENT watches and resolve the candidate against
            // them from INSIDE the same write-locked transaction that then commits the outcome — a
            // concurrent writer either already committed before this BEGIN IMMEDIATE succeeded (so
            // its watch is visible here) or is still waiting for this transaction's own COMMIT (so
            // it will see THIS decision once it gets its turn). Either way, no two callers can ever
            // resolve against the same stale snapshot.
            var rows = await connection.QueryAsync<WatchRegistration>(
                new CommandDefinition(MemorySql.SelectWatches, cancellationToken: cancellationToken));
            var existing = rows
                .Where(w => w.ProjectId == projectId)
                .Select(w => new WatchOverlapCandidate(w.Path, w.CreatedAt))
                .ToArray();
            var decision = overlapResolver.Resolve(existing, candidate);

            if (decision.Outcome == WatchOverlapOutcome.Accepted)
            {
                foreach (var pruned in decision.Pruned)
                {
                    await connection.ExecuteAsync(
                        new CommandDefinition(MemorySql.DeleteWatchFilesByProjectPathCascade,
                            new { projectId, path = pruned.Path, subtreeLow = PathSubtree.Low(pruned.Path), subtreeHigh = PathSubtree.High(pruned.Path) }, cancellationToken: cancellationToken));
                    await connection.ExecuteAsync(
                        new CommandDefinition(MemorySql.DeleteWatch, new { projectId, path = pruned.Path },
                            cancellationToken: cancellationToken));
                }

                await connection.ExecuteAsync(
                    new CommandDefinition(MemorySql.InsertWatchIfAbsent,
                        new
                        {
                            projectId,
                            path = candidate.Path,
                            createdAt = candidate.CreatedAt,
                            lastChangeTs = 0L
                        }, cancellationToken: cancellationToken));
            }

            if (scope.IsReserved(projectId) && decision.Outcome == WatchOverlapOutcome.Accepted)
            {
                await connection.MarkSharedActiveAsync(cancellationToken);
            }

            return decision;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<WatchRegistration>> ListWatchesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        var rows = await connection.QueryAsync<WatchRegistration>(
            new CommandDefinition(MemorySql.SelectWatches, cancellationToken: cancellationToken));
        return [.. rows];
    }

    public async Task UpdateLastChangeAsync(string projectId, string path, long lastChangeTs,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(MemorySql.UpdateWatchLastChange, new { projectId, path, lastChangeTs },
                cancellationToken: cancellationToken));
    }

    public async Task<string?> GetFileHashAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(MemorySql.SelectWatchFile, new { projectId, path },
                cancellationToken: cancellationToken));
    }

    public async Task<bool> HasFingerprintAtOrUnderAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(MemorySql.SelectWatchFileAtOrUnder,
                new { projectId, path, subtreeLow = PathSubtree.Low(path), subtreeHigh = PathSubtree.High(path) },
                cancellationToken: cancellationToken));
    }

    public async Task<bool> TouchFileStampAsync(string projectId, string path, string fileHash, long size,
        long mtime, long updatedAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        var touched = await connection.ExecuteAsync(new CommandDefinition(MemorySql.TouchWatchFileStamp,
            new { projectId, path, fileHash, size, mtime, updatedAt }, cancellationToken: cancellationToken));
        return touched > 0;
    }

    public async Task<bool> StampFileIfHashAsync(string projectId, string path, string fileHash, long size,
        long mtime, long updatedAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        var stamped = await connection.ExecuteAsync(new CommandDefinition(MemorySql.StampWatchFileIfHash,
            new { projectId, path, fileHash, size, mtime, updatedAt }, cancellationToken: cancellationToken));
        return stamped > 0;
    }

    public async Task UpsertFileHashAsync(string projectId, string path, string fileHash, long updatedAt,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(MemorySql.UpsertWatchFile,
                new { projectId, path, fileHash, updatedAt }, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(string projectId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        var rows = await connection.QueryAsync<string>(
            new CommandDefinition(MemorySql.SelectWatchFilesByProject, new { projectId },
                cancellationToken: cancellationToken));
        return [.. rows];
    }

    public async Task<IReadOnlyDictionary<string, WatchFileStamp>> ListFileStampsAsync(string projectId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        var rows = await connection.QueryAsync<(string Path, long UpdatedAt, long? Size, bool Skipped)>(
            new CommandDefinition(MemorySql.SelectWatchFileStampsByProject, new { projectId },
                cancellationToken: cancellationToken));
        return rows.ToDictionary(r => r.Path, r => new WatchFileStamp(r.UpdatedAt, r.Size, r.Skipped), IngestPath.PathComparer);
    }

    public async Task SetFileStampAsync(string projectId, string path, long? size, long? mtime,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(MemorySql.UpdateWatchFileStamp, new { projectId, path, size, mtime },
                cancellationToken: cancellationToken));
    }

    public async Task InvalidateFileStampsAsync(string projectId, string watchPath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(MemorySql.ClearWatchFileStamps, new
        {
            projectId,
            watchPath,
            subtreeLow = PathSubtree.Low(watchPath),
            subtreeHigh = PathSubtree.High(watchPath)
        }, cancellationToken: cancellationToken));
    }

    public async Task<WatchFileFingerprint?> GetFileFingerprintAsync(string projectId, string path,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenBankAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<WatchFileFingerprint>(
            new CommandDefinition(MemorySql.SelectWatchFileFingerprint, new { projectId, path },
                cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     Canonical-only (air-merge P3, review S1 — mirrors
    ///     <c>SqliteMemoryStore.WriteAsync</c>): the <c>WatchService</c> boundary and the
    ///     <c>ToolGate</c> choke canonicalize every id before it reaches storage, so a re-spelled
    ///     id here means a caller bypassed them — fail loudly instead of landing a raw second
    ///     partition. Spelling-canonical only (guid D-form): alias losers still arrive verbatim on
    ///     unmigrated banks, so an alias assert here would break them — the fold lives upstream.
    /// </summary>
    private static void AssertCanonical(string projectId)
    {
        if (projectId != ProjectId.Canonicalize(projectId))
        {
            throw new InvalidOperationException(
                $"ai-raccoon: refusing to register a watch under non-canonical project id '{projectId}' (canonicalize at the ToolGate first)");
        }
    }
}
