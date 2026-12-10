using System.Security.Cryptography;
using System.Text;
using AiRaccoon.Core.EventPump;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Projects;
using AiRaccoon.Infrastructure.Embedding;
using AiRaccoon.Infrastructure.Ingestion;
using AiRaccoon.Infrastructure.Sqlite;

namespace AiRaccoon.Infrastructure.Watch;

/// <summary>
///     Replace-by-path digest: hash-skip (SHA-256 of normalized path + content), delete-by-source-path,
///     re-digest through the existing ingest path, rename = remove old path + digest new path with
///     overwrite. A missing file removes its chunks. Excluded paths are never fingerprinted or
///     chunked; stale chunks and fingerprints are removed for hidden or deny-set paths and for paths
///     matched by `ai-raccoon.ignore`. The ignore file itself is never matched, and an edit or
///     deletion triggers a full re-scan of the watch.
/// </summary>
public sealed class WatchDigestExecutor(
    IMemoryStore store,
    IDigestClaimStore digestClaims,
    IWatchStore watchStore,
    TimeProvider timeProvider,
    IIgnoreRulesProvider ignoreRulesProvider,
    Lazy<IWatchScanInitiator> scanInitiator,
    IEventPump<EmbedDrainRequest> embedDrainPump,
    IProjectIdsMigrationGate migrationGate,
    IFileTypeMatcher fileTypeMatcher,
    ICodeFileTypeMatcher codeFileTypeMatcher,
    ISharedProjectScope scope,
    IFileContentReader? contentReader = null) : IWatchDigestExecutor
{
    private const string SetAsideHash = MemorySql.SkippedFileHashPrefix + "failed";
    private static readonly FileSniffer Sniffer = new();

    // The seam a test counts to prove an unchanged file was never opened (ADR-0168 decision 3).
    private readonly IFileContentReader contentReader = contentReader ?? new FileContentReader();

    public async Task<WatchDigestOutcome> DigestAsync(string projectId, string watchPath, string filePath, WatchEventKind kind,
        string? oldPath, CancellationToken cancellationToken = default)
    {
        // Bank-write boundary (air-merge: in-flight scans outlive the repair rename holding the
        // loser id — without this fold a post-repair scan resurrects the loser key in watch_files).
        // Marker-gated like the ToolGate choke: unmigrated banks pass through verbatim.
        projectId = await FoldAsync(projectId, cancellationToken);

        if (scope.IsReserved(projectId))
        {
            if (store is not IProjectRegistry registry)
            {
                throw new ArgumentException("shared-project-unsupported: this watch backend cannot validate shared ownership.");
            }

            await registry.IsRegisteredAsync(projectId, cancellationToken);
        }

        var normalizedWatch = IngestPath.Normalize(watchPath);
        var normalized = IngestPath.Normalize(filePath);
        var isIgnoreFile = IsIgnoreFileItself(normalizedWatch, normalized);
        // A rename both ways counts: the destination may be the ignore file, or the source may be one
        // moving away — either way the rules the watch holds are no longer the rules on disk, and the
        // rescan this event triggers must not run on the parse from before it (ADR-0151).
        var ignoreFileMovedAway = oldPath is not null && !isIgnoreFile &&
                                  IsIgnoreFileItself(normalizedWatch, IngestPath.Normalize(oldPath));
        if (isIgnoreFile || ignoreFileMovedAway)
        {
            ignoreRulesProvider.Invalidate(normalizedWatch);
        }

        if (kind == WatchEventKind.Renamed && oldPath is not null)
        {
            await DeletePathAsync(projectId, normalizedWatch, IngestPath.Normalize(oldPath), cancellationToken);
        }

        if (ignoreFileMovedAway)
        {
            // A rename away removes the rules exactly as a delete does, so it earns the same full
            // rescan: files the old rules excluded are now eligible (ADR-0151). Queued after the old
            // path's chunks are gone, so the scan cannot read what this event is deleting.
            scanInitiator.Value.EnqueueInitialScan(projectId, normalizedWatch);
        }

        if (Directory.Exists(normalized))
        {
            // A directory's own Created/Changed event: nothing to digest, and NOT a vanished file —
            // taking the delete cascade here would wipe the files inside it that a sibling digest in
            // the same batch just ingested (#509).
            return new WatchDigestOutcome(null, WasDirectory: true);
        }

        if (!File.Exists(normalized))
        {
            if (!isIgnoreFile && await IsExcludedAsync(projectId, normalizedWatch, normalized, cancellationToken))
            {
                await DeleteIfFingerprintedAsync(projectId, normalizedWatch, normalized, cancellationToken);
                return default;
            }

            await DeletePathAsync(projectId, normalizedWatch, normalized, cancellationToken);
            if (isIgnoreFile)
            {
                scanInitiator.Value.EnqueueInitialScan(projectId, normalizedWatch);
            }

            return default;
        }

        if (!isIgnoreFile && await IsExcludedAsync(projectId, normalizedWatch, normalized, cancellationToken))
        {
            // Never fingerprinted (a later un-exclude must not hash-skip on unchanged content),
            // never chunked — only stale chunks from before the rule started matching are cleaned.
            // DeleteSourcePathAsync already cascades the fingerprint delete for this exact path
            // (MemorySql.DeleteWatchFilesByProjectPathCascade).
            await DeleteIfFingerprintedAsync(projectId, normalizedWatch, normalized, cancellationToken);
            return default;
        }

        try
        {
            return await DigestExistingFileAsync(projectId, normalizedWatch, normalized, isIgnoreFile,
                cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(normalized))
        {
            // Deleted after the existence check above, e.g. by a branch switch: a delete, not a
            // digest failure that would count against the whole watch.
            await DeletePathAsync(projectId, normalizedWatch, normalized, cancellationToken);
            return default;
        }
    }

    public async Task<bool> WasSetAsideAsync(string projectId, string filePath,
        CancellationToken cancellationToken = default) =>
        await watchStore.GetFileHashAsync(await FoldAsync(projectId, cancellationToken), IngestPath.Normalize(filePath),
            cancellationToken) == SetAsideHash;

    public async Task<bool> SetAsideAsync(string projectId, string filePath, DigestAttempt attempt,
        CancellationToken cancellationToken = default)
    {
        projectId = await FoldAsync(projectId, cancellationToken);
        var normalized = IngestPath.Normalize(filePath);
        if (!File.Exists(normalized))
        {
            return false;
        }

        await watchStore.UpsertFileHashAsync(projectId, normalized, SetAsideHash, attempt.StartedAt, cancellationToken);
        if (attempt.Size is { } size)
        {
            // No mtime: a set-aside stamp records no file state the pre-check may trust.
            await watchStore.SetFileStampAsync(projectId, normalized, size, null, cancellationToken);
        }

        return true;
    }

    private async Task<string> FoldAsync(string projectId, CancellationToken cancellationToken) =>
        await migrationGate.IsMigratedAsync(cancellationToken) ? ProjectIdAliasMap.Default.Fold(projectId) : projectId;

    /// <summary>Hash-skip or replace for a file that existed when the digest looked; throws FileNotFoundException if it vanishes mid-way.</summary>
    private async Task<WatchDigestOutcome> DigestExistingFileAsync(string projectId, string normalizedWatch,
        string normalized, bool isIgnoreFile, CancellationToken cancellationToken)
    {
        if (!isIgnoreFile && !IsRouted(normalized))
        {
            return new WatchDigestOutcome(
                await SkipUnroutedAsync(projectId, normalizedWatch, normalized, cancellationToken));
        }

        // Read before the content: a write racing the digest then leaves a size that no longer matches.
        var size = new FileInfo(normalized).Length;
        var mtime = MtimeOf(normalized);

        var stamp = await watchStore.GetFileFingerprintAsync(projectId, normalized, cancellationToken);
        if (stamp is { } unchanged && unchanged.Size == size && unchanged.Mtime == mtime && ProvenByAStamp(mtime)
            && !unchanged.Hash.StartsWith(MemorySql.SkippedFileHashPrefix, StringComparison.Ordinal))
        {
            // A skip-marked row carries the same stamp shape, but it means "this file was set aside",
            // not "this file is unchanged": the restart catch-up deliberately retries those, so they
            // must never take the shortcut.
            // ADR-0168 decision 3: the fingerprint recorded this exact write time and size, so the file
            // is unchanged and is never opened. Equality only — a restored file's older write time must
            // fall through to the read, or a real change would be hidden by a clock that moved back.
            // Conditional on purpose: if another process stored a new hash or a new stamp while this
            // digest was reading metadata, the path is not settled — the copy this digest judged is not
            // the copy the bank holds. Recording the timestamp anyway would also let this digest write a
            // hash it never read, so the touch leaves the hash alone.
            if (!await watchStore.TouchFileStampAsync(projectId, normalized, unchanged.Hash, size, mtime, Now(),
                    cancellationToken))
            {
                return new WatchDigestOutcome(null, ClaimLost: true);
            }

            await watchStore.UpdateLastChangeAsync(projectId, normalizedWatch, Now(), cancellationToken);
            return default;
        }

        // The claim is taken before the read and given back before the replace takes its own: two
        // processes never pay for the same read, and ReplaceCoreAsync's in-transaction claim stays
        // free to be taken (holding this one through it would make the replace ingest nothing). It is
        // deliberately below the unchanged-file return, so that path never needs the write lock.
        if (!await digestClaims.TryClaimDigestAsync(projectId, normalized, cancellationToken))
        {
            // Transient contention is not a property of the file: it records no SkipReason and it must
            // not be settled as a success either, or a file that keeps failing loses its streak.
            return new WatchDigestOutcome(null, ClaimLost: true);
        }

        var hash = string.Empty;
        WatchDigestOutcome? settled = null;
        var released = true;
        try
        {
            var content = await contentReader.ReadAsync(normalized, cancellationToken);
            hash = ComputeHash(normalized, content);
            if (stamp is { } same && string.Equals(same.Hash, hash, StringComparison.Ordinal))
            {
                // Hash-skip: the content matched, so only the file state is refreshed, never memory or
                // hooks. Conditional on the row still holding that same hash: a process that replaced
                // the file while this one was reading has a copy that is newer, and stamping over it
                // would leave the bank's hash and this file's state describing different content.
                if (!await watchStore.StampFileIfHashAsync(projectId, normalized, same.Hash, size, mtime, Now(),
                        cancellationToken))
                {
                    return new WatchDigestOutcome(null, ClaimLost: true);
                }

                await watchStore.UpdateLastChangeAsync(projectId, normalizedWatch, Now(), cancellationToken);
                settled = default(WatchDigestOutcome);
            }
            else if (isIgnoreFile)
            {
                // ADR-0154: a control file, not content — it keeps its real hash and never reaches the
                // replace, so only a changed file queues the rescan.
                await TouchAsync(projectId, normalizedWatch, normalized, hash, cancellationToken);
                await watchStore.SetFileStampAsync(projectId, normalized, size, mtime, cancellationToken);
                scanInitiator.Value.EnqueueInitialScan(projectId, normalizedWatch);
                settled = default(WatchDigestOutcome);
            }
        }
        finally
        {
            // Never with the digest's own token: a cancelled release would park the claim for a full
            // stale window and leave the path unscannable in the meantime.
            released = await digestClaims.ReleaseDigestClaimAsync(projectId, normalized, CancellationToken.None);
        }

        if (!released)
        {
            // A claim that outlived its holder is never a success, settled or not: the replace below would
            // lose to this same claim and decline, and holding it stops every other digest of this path
            // until the stale window ends. Leave the path due, so the next digest retries the release.
            return new WatchDigestOutcome(null, ClaimLost: true);
        }

        if (settled is { } done)
        {
            return done;
        }

        // Delete + re-ingest + fingerprint are one transaction in the store: the pre-checks above are
        // only cheap filters, and a concurrent process either loses the race and skips or, on a
        // crash mid-digest, rolls back — the file is never left chunkless behind a matching hash.
        var replaceResult = await store.ReplaceIfFileChangedAsync(projectId, normalized, hash, cancellationToken);
        if (replaceResult.Replaced)
        {
            // Only a replace that actually wrote may record the file state. A replace that declined
            // (another process owns the in-transaction claim) leaves the OLD hash stored, and stamping
            // the new write time beside it would make every later digest skip a real change forever.
            await watchStore.SetFileStampAsync(projectId, normalized, size, mtime, cancellationToken);
        }

        // Signals whichever corpus the replace actually wrote to; rows stay embed_state='pending'
        // (the durable outbox, ADR-0076) until EmbedDrainService's single reader drains them.
        embedDrainPump.SignalWritten(replaceResult.Corpus);

        await watchStore.UpdateLastChangeAsync(projectId, normalizedWatch, Now(), cancellationToken);

        return new WatchDigestOutcome(replaceResult.Skipped);
    }

    private bool IsRouted(string path) => fileTypeMatcher.TryGetHandler(path, out _) || codeFileTypeMatcher.IsCodeFile(path);

    /// <summary>
    ///     A file no corpus routes is classified from a bounded prefix: never hashed, replaced or
    ///     fingerprinted, so a tree of media files costs a few KB per file per scan. Rows or a
    ///     fingerprint left from a build that did route it are removed.
    /// </summary>
    private async Task<SkipReason?> SkipUnroutedAsync(string projectId, string watchPath, string path,
        CancellationToken cancellationToken)
    {
        await DeleteIfFingerprintedAsync(projectId, watchPath, path, cancellationToken);
        return await Sniffer.IsBinaryAsync(path, cancellationToken) ? SkipReason.Binary : SkipReason.UnsupportedType;
    }

    private static bool IsIgnoreFileItself(string normalizedWatch, string normalizedPath) =>
        IgnoreRulesProvider.IsIgnoreFileName(Path.GetFileName(normalizedPath)) &&
        IngestPath.PathComparer.Equals(Path.GetDirectoryName(normalizedPath), normalizedWatch);

    /// <summary>
    ///     The digest's gate: the enumeration's hidden/deny-set rule first — an event under an agent
    ///     worktree must be skipped exactly like the walk skips it — then the watch
    ///     root's `ai-raccoon.ignore` rules.
    /// </summary>
    private async Task<bool> IsExcludedAsync(string projectId, string normalizedWatch, string normalized,
        CancellationToken cancellationToken)
    {
        if (WatchDenySet.Excludes(normalizedWatch, normalized))
        {
            return true;
        }

        var ignoreRules = await ignoreRulesProvider.LoadAsync(normalizedWatch, cancellationToken);
        return ignoreRules.HasRules &&
               ignoreRules.IsIgnored(Path.GetRelativePath(normalizedWatch, normalized), false);
    }

    /// <summary>
    ///     The file's own write time in ticks — the value the fingerprint records. Ticks, not whole
    ///     seconds: a rewrite inside the second a digest ran must still differ, or the equality rule
    ///     would skip a real change (ADR-0168 decision 3).
    /// </summary>
    private static long MtimeOf(string normalized) => new FileInfo(normalized).LastWriteTimeUtc.Ticks;

    /// <summary>
    ///     Whether a write time can prove "unchanged" at all. A filesystem with whole-second (or
    ///     two-second) timestamps cannot separate two rewrites, and a rename onto an existing path
    ///     preserves both the length and the write time, so a coarse stamp always reads instead.
    /// </summary>
    private static bool ProvenByAStamp(long mtimeTicks) => mtimeTicks % TimeSpan.TicksPerSecond != 0;

    /// <summary>Computes SHA-256 over the normalized path and full file content.</summary>
    public static string ComputeHash(string normalizedPath, string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath + content)));

    private async Task DeletePathAsync(string projectId, string watchPath, string path,
        CancellationToken cancellationToken)
    {
        await store.DeleteSourcePathAsync(projectId, path, cancellationToken);
        await watchStore.UpdateLastChangeAsync(projectId, watchPath, Now(), cancellationToken);
    }

    /// <summary>
    ///     An excluded path's cleanup: only a path the digest once fingerprinted (it was indexed before
    ///     the rule matched) has stored rows. The rest — every `.git` and build-output write — is a
    ///     no-op, answered by a key lookup instead of the delete cascade.
    /// </summary>
    private async Task DeleteIfFingerprintedAsync(string projectId, string watchPath, string path,
        CancellationToken cancellationToken)
    {
        if (await watchStore.HasFingerprintAtOrUnderAsync(projectId, path, cancellationToken))
        {
            await DeletePathAsync(projectId, watchPath, path, cancellationToken);
        }
    }

    private async Task TouchAsync(string projectId, string watchPath, string path, string hash,
        CancellationToken cancellationToken)
    {
        await watchStore.UpsertFileHashAsync(projectId, path, hash, Now(), cancellationToken);
        await watchStore.UpdateLastChangeAsync(projectId, watchPath, Now(), cancellationToken);
    }

    private long Now() => timeProvider.GetUtcNow().ToUnixTimeSeconds();
}
