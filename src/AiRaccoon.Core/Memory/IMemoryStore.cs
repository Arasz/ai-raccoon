namespace AiRaccoon.Core.Memory;

/// <summary>Port over the sqlite-memory SQL surface; thin and SQL-shaped, implemented by the Infrastructure layer.</summary>
public interface IMemoryStore : IModelMigrationStore
{
    Task<MemoryEntry> WriteAsync(MemoryWriteRequest request, CancellationToken cancellationToken = default);

    Task<SearchResults> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Reads one entry's full content by hash (get_entry; ADR-0035) — a hash addressable in
    ///     the caller's own scopes plus the cross-project shared tier, the same reach BumpAccess
    ///     already uses for search hits. Null when the project owns no such hash. Abstract on
    ///     purpose: a default of "not found" is a wrong answer, not a safe one (ADR-0054).
    /// </summary>
    /// <summary>Reads the selected declared row kind before choosing one matching hash.</summary>
    Task<MemoryEntry?> GetAsync(string projectId, string hash, CancellationToken cancellationToken = default,
        EntryKind? entryKind = null);

    /// <summary>
    ///     Deletes the whole write behind <paramref name="hash" /> and returns the number of rows
    ///     removed (N7): every chunk of a multi-chunk write shares its path, so the write is gone
    ///     as a unit, not one chunk of it. A hash unknown to the project reports 0.
    /// </summary>
    Task<int> DeleteAsync(string projectId, string hash, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Deletes hash within one scope only — the sweep's own delete (H2), so a project-scoped
    ///     pass cannot reach a sibling row sharing this hash in another scope (hash alone is not
    ///     a unique row). Abstract on purpose: defaulting to <see cref="DeleteAsync" /> widened a
    ///     scoped delete into an unscoped one — the exact reach this member exists to prevent (ADR-0054).
    /// </summary>
    Task<bool> DeleteInScopeAsync(string projectId, string hash, string scope,
        CancellationToken cancellationToken = default);

    Task<int> DeleteContextAsync(string projectId, string context, CancellationToken cancellationToken = default);

    Task<MemoryStats> GetStatsAsync(string projectId, CancellationToken cancellationToken = default);

    /// <summary>Promotes the content behind hash into the flat shared context; the source project row may stay (see docs/work/records/wip/features-agent-memory/spec-issue-1.md, FR-MEM-1.21).</summary>
    Task<MemoryEntryResult> ShareAsync(string projectId, string hash, CancellationToken cancellationToken = default);

    /// <summary>Committed project-scoped rows eligible for shared-extraction (scope='project', embedded; TTL rows only when opted in).</summary>
    Task<IReadOnlyList<ExtractionCandidateRow>> ExtractCandidatesAsync(string projectId, bool includeTtlRows,
        CancellationToken cancellationToken = default);

    /// <summary>Existing shared tier contents — values and materialized paths — as the extraction dedup index.</summary>
    Task<SharedIndex> GetSharedIndexAsync(CancellationToken cancellationToken = default);

    /// <summary>Every project id with committed project-scoped rows (the extraction sweep's universe).</summary>
    Task<IReadOnlyList<string>> GetProjectIdsAsync(CancellationToken cancellationToken = default);

    /// <summary>The bank's file tree as returned by get_index (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §4.1).</summary>
    Task<string> ListFilesAsync(string projectId, CancellationToken cancellationToken = default);

    /// <summary>Indexes one file into the given context (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §4.1 ingest_file).</summary>
    Task<int> IngestFileAsync(string projectId, string path, string? context,
        CancellationToken cancellationToken = default);

    /// <summary>Indexes a directory tree into the given context (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §4.1 ingest_directory).</summary>
    Task<int> IngestDirectoryAsync(string projectId, string path, string? context,
        CancellationToken cancellationToken = default);

    /// <summary>Embeds pending deferred rows in batches (see docs/work/records/wip/features-agent-memory/spec-issue-1.md §4.1 embed_deferred_entries).</summary>
    Task<EmbedPendingResult> EmbedPendingAsync(string projectId, int? limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Indexes caller-provided file content under an explicit logical path and context (memory_add_content;
    ///     consolidation, share). The row is written with <paramref name="entryKind" />; <c>None</c> resolves it from the path and source file shape.
    ///     Created tells the caller whether the row was actually inserted.
    /// </summary>
    Task<MemoryEntryResult> AddContentAsync(string projectId, string path, string content, string? context, EntryKind entryKind,
        string? sourceFile = null, string? section = null, CancellationToken cancellationToken = default);

    /// <summary>Lists the entries stored under one context (workspace status, sweep enumeration).</summary>
    Task<IReadOnlyList<MemoryEntry>> ListContextAsync(string projectId, string context,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the on-row rating/ttl metadata for one entry (degradation policy input).</summary>
    Task<EntryMetadata?> GetMetadataAsync(string projectId, string hash,
        CancellationToken cancellationToken = default);

    /// <summary>Reads one settings row (access modes, forgetting knobs); null when the key is absent.</summary>
    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Upserts one settings row.</summary>
    Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default);

    /// <summary>Deletes every committed chunk whose source path is the given path or lies under it (mirror delete/rename/directory cascade).</summary>
    Task<int> DeleteSourcePathAsync(string projectId, string path, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Watch-digest replace-by-path: skips when the stored fingerprint already equals
    ///     <paramref name="fileHash" />, else atomically deletes the path's chunks, re-ingests the
    ///     file and stores the fingerprint. <see cref="ReplaceResult.Replaced" /> false means the
    ///     fingerprint already matched and nothing changed.
    /// </summary>
    Task<ReplaceResult> ReplaceIfFileChangedAsync(string projectId, string path, string fileHash,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Claims the right to read and chunk one path, so concurrent digests of the same file read it
    ///     once. False means a live holder owns it and this caller must not read. A claim older than
    ///     the stale window is taken over, so a crashed holder never blocks the path.
    /// </summary>
    Task<bool> TryClaimDigestAsync(string projectId, string path, CancellationToken cancellationToken = default);

    /// <summary>Gives the claim back; safe on a path this caller no longer owns.</summary>
    Task ReleaseDigestClaimAsync(string projectId, string path, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Unconditional replace-by-path: the same atomic delete/re-ingest/fingerprint-write as
    ///     <see cref="ReplaceIfFileChangedAsync" />, but runs regardless of the stored fingerprint —
    ///     for a repair that must re-chunk a file whose content has not changed.
    /// </summary>
    Task ReplaceAsync(string projectId, string path, string fileHash,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Context-preserving unconditional replace-by-path: the same re-ingest as
    ///     <see cref="ReplaceAsync(string, string, string, CancellationToken)" />, but under
    ///     <paramref name="context" /> and pruning only that bucket's rows, so the same path stored
    ///     in two contexts keeps both. A re-ingest keeps the row's declared kind and TTL.
    /// </summary>
    Task ReplaceAsync(string projectId, string path, string fileHash, string? context,
        CancellationToken cancellationToken = default);

    /// <summary>Reads every settings row whose key starts with the prefix (config listing commands).</summary>
    Task<IReadOnlyDictionary<string, string>> GetSettingsByPrefixAsync(string prefix,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes one settings row (unset/reset commands); absent keys are a no-op.</summary>
    Task DeleteSettingAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Sets (or clears, when null) an entry's ttl_days override — a forgetting knob gated to full mode at
    ///     the boundary. False when the project owns no such hash, so the caller cannot mistake a no-op for a write.
    /// </summary>
    Task<bool> SetEntryTtlAsync(string projectId, string hash, int? ttlDays,
        CancellationToken cancellationToken = default);
}
