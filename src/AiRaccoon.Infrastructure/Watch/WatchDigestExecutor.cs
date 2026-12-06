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
///     overwrite (docs/plans/file-watcher-implementation.md D2). File gone → chunks removed.
///     Excluded paths are never fingerprinted or chunked — stale chunks and any stale fingerprint
///     are removed instead: a hidden or deny-set segment below the watch root (ADR-0086 §6, the same
///     rule the catch-up enumeration applies) or an `ai-raccoon.ignore` match
///     (docs/work/2026-08-21-code-search-implementation-plan.md §2.1/§5.3). The ignore file itself is
///     never matched, and an edit to it (including its deletion) triggers a full re-scan of the watch.
/// </summary>
public sealed class WatchDigestExecutor(
    IMemoryStore store,
    IWatchStore watchStore,
    TimeProvider timeProvider,
    IIgnoreRulesProvider ignoreRulesProvider,
    Lazy<IWatchScanInitiator> scanInitiator,
    IEventPump<EmbedDrainRequest> embedDrainPump,
    IProjectIdsMigrationGate migrationGate,
    IFileTypeMatcher fileTypeMatcher,
    ICodeFileTypeMatcher codeFileTypeMatcher,
    ISharedProjectScope scope) : IWatchDigestExecutor
{
    private const string SetAsideHash = MemorySql.SkippedFileHashPrefix + "failed";
    private static readonly FileSniffer Sniffer = new();

    private readonly ISharedProjectScope _scope = scope;

    public async Task<SkipReason?> DigestAsync(string projectId, string watchPath, string filePath, WatchEventKind kind,
        string? oldPath, CancellationToken cancellationToken = default)
    {
        // Bank-write boundary (air-merge: in-flight scans outlive the repair rename holding the
        // loser id — without this fold a post-repair scan resurrects the loser key in watch_files).
        // Marker-gated like the ToolGate choke: unmigrated banks pass through verbatim.
        projectId = await FoldAsync(projectId, cancellationToken);

        if (_scope.IsReserved(projectId))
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
            return null;
        }

        if (!File.Exists(normalized))
        {
            if (!isIgnoreFile && await IsExcludedAsync(projectId, normalizedWatch, normalized, cancellationToken))
            {
                await DeleteIfFingerprintedAsync(projectId, normalizedWatch, normalized, cancellationToken);
                return null;
            }

            await DeletePathAsync(projectId, normalizedWatch, normalized, cancellationToken);
            if (isIgnoreFile)
            {
                scanInitiator.Value.EnqueueInitialScan(projectId, normalizedWatch);
            }

            return null;
        }

        if (!isIgnoreFile && await IsExcludedAsync(projectId, normalizedWatch, normalized, cancellationToken))
        {
            // Never fingerprinted (a later un-exclude must not hash-skip on unchanged content),
            // never chunked — only stale chunks from before the rule started matching are cleaned.
            // DeleteSourcePathAsync already cascades the fingerprint delete for this exact path
            // (MemorySql.DeleteWatchFilesByProjectPathCascade).
            await DeleteIfFingerprintedAsync(projectId, normalizedWatch, normalized, cancellationToken);
            return null;
        }

        try
        {
            return await DigestExistingFileAsync(projectId, normalizedWatch, normalized, isIgnoreFile, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(normalized))
        {
            // Deleted after the existence check above, e.g. by a branch switch: a delete, not a
            // digest failure that would count against the whole watch.
            await DeletePathAsync(projectId, normalizedWatch, normalized, cancellationToken);
            return null;
        }
    }

    public async Task<bool> WasSetAsideAsync(string projectId, string filePath,
        CancellationToken cancellationToken = default) =>
        await watchStore.GetFileHashAsync(await FoldAsync(projectId, cancellationToken), IngestPath.Normalize(filePath),
            cancellationToken) == SetAsideHash;

    public async Task SetAsideAsync(string projectId, string watchPath, string filePath,
        CancellationToken cancellationToken = default)
    {
        projectId = await FoldAsync(projectId, cancellationToken);
        var normalized = IngestPath.Normalize(filePath);
        if (!File.Exists(normalized))
        {
            return;
        }

        await DeleteIfFingerprintedAsync(projectId, IngestPath.Normalize(watchPath), normalized, cancellationToken);
        await watchStore.UpsertFileHashAsync(projectId, normalized, SetAsideHash, Now(), cancellationToken);
        await watchStore.SetFileSizeAsync(projectId, normalized, new FileInfo(normalized).Length, cancellationToken);
    }

    private async Task<string> FoldAsync(string projectId, CancellationToken cancellationToken) =>
        await migrationGate.IsMigratedAsync(cancellationToken) ? ProjectIdAliasMap.Default.Fold(projectId) : projectId;

    /// <summary>Hash-skip or replace for a file that existed when the digest looked; throws FileNotFoundException if it vanishes mid-way.</summary>
    private async Task<SkipReason?> DigestExistingFileAsync(string projectId, string normalizedWatch, string normalized,
        bool isIgnoreFile, CancellationToken cancellationToken)
    {
        if (!isIgnoreFile && !IsRouted(normalized))
        {
            return await SkipUnroutedAsync(projectId, normalizedWatch, normalized, cancellationToken);
        }

        // Read before the content: a write racing the digest then leaves a size that no longer matches.
        var size = new FileInfo(normalized).Length;
        var content = await File.ReadAllTextAsync(normalized, cancellationToken);
        var hash = ComputeHash(normalized, content);
        var previous = await watchStore.GetFileHashAsync(projectId, normalized, cancellationToken);
        if (string.Equals(previous, hash, StringComparison.Ordinal))
        {
            // Hash-skip: metadata-only touch — refresh timestamps, never touch memory or hooks.
            await TouchAsync(projectId, normalizedWatch, normalized, hash, cancellationToken);
            await watchStore.SetFileSizeAsync(projectId, normalized, size, cancellationToken);
            return null;
        }

        if (isIgnoreFile)
        {
            // ADR-0154: a control file, not content — it keeps its real hash and never reaches the
            // replace, so only a changed file queues the rescan.
            await TouchAsync(projectId, normalizedWatch, normalized, hash, cancellationToken);
            await watchStore.SetFileSizeAsync(projectId, normalized, size, cancellationToken);
            scanInitiator.Value.EnqueueInitialScan(projectId, normalizedWatch);
            return null;
        }

        // Delete + re-ingest + fingerprint are one transaction in the store: the pre-check above is
        // only a cheap filter, and a concurrent process either loses the race and skips or, on a
        // crash mid-digest, rolls back — the file is never left chunkless behind a matching hash.
        var replaceResult = await store.ReplaceIfFileChangedAsync(projectId, normalized, hash, cancellationToken);
        await watchStore.SetFileSizeAsync(projectId, normalized, size, cancellationToken);
        // Signals whichever corpus the replace actually wrote to; rows stay embed_state='pending'
        // (the durable outbox, ADR-0076) until EmbedDrainService's single reader drains them.
        embedDrainPump.SignalWritten(replaceResult.Corpus);

        await watchStore.UpdateLastChangeAsync(projectId, normalizedWatch, Now(), cancellationToken);

        return replaceResult.Skipped;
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
    ///     The digest's gate: the enumeration's hidden/deny-set rule first (#494 — an event
    ///     under an agent worktree must be skipped exactly like the walk skips it), then the watch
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

    /// <summary>SHA-256 over the normalized path concatenated with the full file content (docs/plans/file-watcher-implementation.md R5).</summary>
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
