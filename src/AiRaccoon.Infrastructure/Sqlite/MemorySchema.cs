using AiRaccoon.Core.Setup;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AiRaccoon.Core.Ingestion;
using AiRaccoon.Core.Memory;
using AiRaccoon.Core.Watch;
using AiRaccoon.Infrastructure.Sqlite.Decisions;
using Dapper;
using Microsoft.Data.Sqlite;

namespace AiRaccoon.Infrastructure.Sqlite;

/// <summary>
///     Single-file bank schema (see docs/work/records/indexed/2026-08-03-native-memory-plan.md §2.2): entries, workspaces, settings, an FTS5
///     external-content index (value, source_file, section) and content + structure vec0
///     tables. Idempotent on every bank open; legacy banks migrate (see MigrateAsync).
/// </summary>
internal static class MemorySchema
{
    /// <summary>The kind vocabulary as a SQL value list, built from <see cref="EntryKindWireNames" />.</summary>
    internal const string EntryKindList =
        $"'{EntryKindWireNames.None}','{EntryKindWireNames.Memory}','{EntryKindWireNames.File}'";

    /// <summary>The statement that adds the kind column to a bank that predates it.</summary>
    internal const string AddEntryTypeColumnSql =
        $"ALTER TABLE entries ADD COLUMN entry_type TEXT NOT NULL DEFAULT '{EntryKindWireNames.None}' CHECK(entry_type IN ({EntryKindList}))";

    /// <summary>The two triggers that hold the memory-only TTL rule and the kind domain on <c>entries</c>.</summary>
    internal static readonly string[] EntryGuardTriggerNames = ["entries_guard_bi", "entries_guard_bu"];

    /// <summary>
    ///     The two guard triggers. Not part of <see cref="Ddl" />: <c>Ddl</c> reruns before the ladder, and
    ///     the v20/v21 backfills update <c>entry_type</c> on legacy rows that may carry a TTL, which the
    ///     guard would abort. A fresh bank creates them directly; a legacy bank gets them from v24.
    /// </summary>
    private static readonly string EntryGuardTriggerDdl = $"""
        CREATE TRIGGER IF NOT EXISTS entries_guard_bi BEFORE INSERT ON entries BEGIN
            SELECT RAISE(ABORT, 'entries.ttl_days: only memory rows carry a TTL')
             WHERE NEW.ttl_days IS NOT NULL AND NEW.entry_type <> '{EntryKindWireNames.Memory}';
            SELECT RAISE(ABORT, 'entries.entry_type: not a known kind')
             WHERE NEW.entry_type IS NULL OR NEW.entry_type NOT IN ({EntryKindList});
        END;

        CREATE TRIGGER IF NOT EXISTS entries_guard_bu BEFORE UPDATE OF ttl_days, entry_type ON entries BEGIN
            SELECT RAISE(ABORT, 'entries.ttl_days: only memory rows carry a TTL')
             WHERE NEW.ttl_days IS NOT NULL AND NEW.entry_type <> '{EntryKindWireNames.Memory}';
            SELECT RAISE(ABORT, 'entries.entry_type: not a known kind')
             WHERE NEW.entry_type IS NULL OR NEW.entry_type NOT IN ({EntryKindList});
        END;
        """;

    /// <summary>
    ///     Bucket uniqueness. Not part of <see cref="Ddl" />: on a legacy bank the duplicates
    ///     must be deleted before the index can be created, which is the ladder's job. A fresh
    ///     bank has no rows to violate it, so it gets the indexes directly.
    /// </summary>
    private const string BucketIndexDdl = """
                                          CREATE UNIQUE INDEX IF NOT EXISTS uq_entries_shared_bucket
                                              ON entries(path, hash)
                                              WHERE scope = 'shared';

                                          CREATE UNIQUE INDEX IF NOT EXISTS uq_entries_committed_bucket
                                              ON entries(path, hash, project_id, scope, COALESCE(context_label, ''))
                                              WHERE scope IN ('project', 'custom');

                                          CREATE UNIQUE INDEX IF NOT EXISTS uq_entries_workspace_bucket
                                              ON entries(path, hash, workspace_id)
                                              WHERE workspace_id IS NOT NULL;
                                          """;

    /// <summary>
    ///     Tombstone identity uniqueness (label-aware): SQLite never dedupes raw NULLs, so the
    ///     identity is a <c>COALESCE(context_label, '')</c> unique index like <see cref="BucketIndexDdl" />;
    ///     legacy banks reach it via <see cref="MigrateToV15Async" />'s table rebuild.
    /// </summary>
    private const string TombstoneIndexDdl = """
                                             CREATE UNIQUE INDEX IF NOT EXISTS uq_sync_tombstones_identity
                                                 ON sync_tombstones(project_id, hash, scope, COALESCE(context_label, ''));
                                             """;

    /// <summary>
    ///     The schema shape this build creates. Bumped by one per shipped schema change, with a
    ///     matching ladder step in <see cref="MigrateToV1Async" />/<see cref="MigrateToV2Async" />/
    ///     <see cref="MigrateToV3Async" />/<see cref="MigrateToV4Async" />/<see cref="MigrateToV5Async" />/<see cref="MigrateToV6Async" />/
    ///     <see cref="MigrateToV7Async" />/<see cref="MigrateToV8Async" />/
    ///     <see cref="MigrateToV9Async" />/
    ///     <see cref="MigrateToV10Async" /> (ADR-0011),
    ///     <see cref="MigrateToV11Async" />,
    ///     <see cref="MigrateToV12Async" /> (ADR-0097),
    ///     <see cref="MigrateToV13Async" /> (ADR-0099),
    ///     <see cref="MigrateToV14Async" /> (Package D, durable alias-map table),
    ///     <see cref="MigrateToV15Async" /> (label-aware sync tombstones),
    ///     <see cref="MigrateToV16Async" /> (F36, receipt-time tombstone GC),
    ///     <see cref="MigrateToV17Async" /> (F34, the workspace-XOR-scope CHECK rejects NEITHER, not
    ///     just BOTH),
    ///     <see cref="MigrateToV18Async" /> (rowless watch fingerprints dropped once),
    ///     <see cref="MigrateToV19Async" /> (ADR-0133, `ctx` is the vec0 partition key again),
    ///     <see cref="MigrateToV20Async" /> (the entry kind, denormalised onto the row),
    ///     <see cref="MigrateToV21Async" /> (ADR-0141, the kind is a second vec0 partition key),
    ///     <see cref="MigrateToV24Async" /> (ADR-0148, the guard triggers),
    ///     <see cref="MigrateToV25Async" /> (the log sink and `metrics.trace_id`); v23 (the decision tables) has no step of its own, because the digest-gated Ddl creates them. Not every schema change needs a ladder
    ///     step: a trigger body replacement that is safely re-runnable on every open belongs in the
    ///     unconditional <see cref="Ddl" /> instead (ADR-0023 amendment) — the ladder is for changes
    ///     that need guarded, one-time work.
    /// </summary>
    internal const int CurrentVersion = 25;

    private const int DefaultEmbeddingDimension = 384;


    /// <summary>
    ///     Backfill cutoff for the v12 <c>search_quality.kind</c> column (ADR-0097):
    ///     <c>git show -s --format=%ct 356afe95</c> — the commit whose rows predate kind
    ///     entirely, so every row older than this ran the memory leg and backfills to
    ///     <c>'memory'</c>. Rows at or after the cutoff keep NULL until the write path
    ///     records their kind.
    /// </summary>
    internal const long SearchQualityKindBackfillCutoff = 1788447366;

    /// <summary>
    ///     The <c>search_quality</c> table shape, declared once: the digest-gated <see cref="Ddl" />
    ///     block interpolates it for fresh banks, and the v12 ladder step executes it for the
    ///     staged-absence branch (a runtime DROP the digest gate cannot see) — one definition,
    ///     two call sites, never a copy. ADR-0097 adds the nullable <c>kind</c> column with
    ///     <c>CHECK(kind IN ('memory','code','both'))</c>; legacy NULLs backfill in the ladder.
    /// </summary>
    private const string SearchQualityTableDdl = """
                                                 CREATE TABLE IF NOT EXISTS search_quality (
                                                     id                INTEGER PRIMARY KEY,
                                                     correlation_id    TEXT NOT NULL UNIQUE,
                                                     query             TEXT NOT NULL,
                                                     scope             TEXT,
                                                     project_id        TEXT,
                                                     session_id        TEXT,
                                                     kind              TEXT CHECK(kind IN ('memory','code','both')),
                                                     -- The entry types a query asked for, as a bitmask of the query parameter's flag set
                                                     -- (Memory | Code | File). Beside the old corpus kind, not instead of it: the old
                                                     -- vocabulary is still what the runtime records, and the old rows' meaning is carried
                                                     -- here by the ladder's backfill.
                                                     kind_mask         INTEGER,
                                                     result_count      INTEGER,
                                                     top_source_files  TEXT,       -- JSON array of SourceFile paths
                                                     -- Stage-1 per-result features (P6b): compact JSON array, one
                                                     -- hash/strength/legs/cosine object per served row -- features
                                                     -- only, never values/snippets. NULL when evidence was absent.
                                                     result_features   TEXT,
                                                     follow_through_count INTEGER  DEFAULT 0,
                                                     follow_through_files TEXT,    -- JSON array of files read after search
                                                     usefulness_grade  INTEGER     CHECK(usefulness_grade BETWEEN 1 AND 5),
                                                     grade_note        TEXT,
                                                     created_at        INTEGER NOT NULL
                                                 );

                                                 CREATE INDEX IF NOT EXISTS idx_sq_project_time ON search_quality(project_id, created_at);
                                                 """;

    /// <summary>
    ///     The promotion_queue_entries_ad body (ADR-0023, amended by H4 and again by ADR-0046):
    ///     "still backed" means a row inside the project, which is <see cref="ProjectRows" /> — the
    ///     one definition ShareAsync resolves through.
    /// </summary>
    private static readonly string PromotionQueueTriggerDdl = $"""
                                                               CREATE TRIGGER IF NOT EXISTS promotion_queue_entries_ad AFTER DELETE ON entries BEGIN
                                                                   DELETE FROM promotion_queue
                                                                   WHERE project_id = OLD.project_id AND hash = OLD.hash
                                                                     AND NOT EXISTS (SELECT 1 FROM entries e
                                                                                     WHERE e.project_id = OLD.project_id AND e.hash = OLD.hash
                                                                                       AND {ProjectRows.Scope("e.")});
                                                               END;
                                                               """;

    /// <summary>
    ///     The <c>vec_entries_au</c> body, declared once: the fresh-bank <see cref="Ddl" />, the v17
    ///     rebuild and the v2 rebuild all create it, and the every-open
    ///     <see cref="EnsureVecCtxTriggerBodiesAsync" /> compares a stored body against this same
    ///     text — one definition, two roles, so the stored body and the intended body cannot drift
    ///     (ADR-0124, same reasoning as <see cref="PromotionQueueTriggerDdl" />).
    /// </summary>
    internal static readonly string VecEntriesUpdateTriggerDdl = $"""
                                                                 CREATE TRIGGER IF NOT EXISTS vec_entries_au AFTER UPDATE OF embed_state ON entries
                                                                 WHEN NEW.embed_state = 'embedded' AND NEW.embedding IS NOT NULL
                                                                 BEGIN
                                                                     DELETE FROM vec_entries WHERE rowid = NEW.id;
                                                                     INSERT INTO vec_entries(rowid, ctx, type, embedding) VALUES (NEW.id, {MemorySql.ContextKeyExpression("NEW.")}, NEW.entry_type, NEW.embedding);
                                                                 END;
                                                                 """;

    /// <summary>The <c>vec_structure_au</c> twin of <see cref="VecEntriesUpdateTriggerDdl" />.</summary>
    internal static readonly string VecStructureUpdateTriggerDdl = $"""
                                                                   CREATE TRIGGER IF NOT EXISTS vec_structure_au AFTER UPDATE OF structure_embedding ON entries
                                                                   WHEN NEW.structure_embedding IS NOT NULL
                                                                   BEGIN
                                                                       DELETE FROM vec_structure WHERE rowid = NEW.id;
                                                                       INSERT INTO vec_structure(rowid, ctx, type, embedding) VALUES (NEW.id, {MemorySql.ContextKeyExpression("NEW.")}, NEW.entry_type, NEW.structure_embedding);
                                                                   END;
                                                                   """;

    private const string MetricsTraceIdIndexDdl =
        "CREATE INDEX IF NOT EXISTS idx_metrics_trace_id ON metrics(trace_id);";

    /// <summary>
    ///     The log sink's three tables, declared once: the digest-gated <see cref="Ddl" />
    ///     block interpolates it, and the v25 ladder step executes it for a bank the digest gate
    ///     cannot repair — one definition, two call sites, never a copy, so a migrated bank and a
    ///     fresh one end up with the same <c>sqlite_master</c> text.
    ///     <para>
    ///         <c>log_entries</c> is the live sink, and the column itself refuses <c>Information</c>.
    ///         <c>log_aggregates</c> is the roll-up the reaper writes before it deletes, one row per
    ///         hour bucket × level × category × event id × exception type, holding no stack text: it
    ///         has to stay bounded after the live row it summarises is gone. <c>event_id</c> and
    ///         <c>exception_type</c> carry the <c>0</c>/<c>''</c> sentinels so uniqueness is a plain
    ///         table constraint over NOT NULL columns — the roll-up's <c>ON CONFLICT</c> can then
    ///         name the five columns directly, where an expression index would force the same
    ///         expression into every statement that conflicts on it. <c>log_settings_snapshots</c> is
    ///         write-once per distinct configuration: <c>body</c> holds the non-secret rows and a
    ///         hidden marker per secret key, never a plaintext secret.
    ///     </para>
    /// </summary>
    private const string LogSinkTableDdl = """
                                           CREATE TABLE IF NOT EXISTS log_entries (
                                               id             INTEGER PRIMARY KEY,
                                               recorded_at    INTEGER NOT NULL,
                                               level          TEXT NOT NULL CHECK(level IN ('Warning','Error','Critical')),
                                               event_id       INTEGER NULL,
                                               category       TEXT NOT NULL,
                                               message        TEXT NOT NULL,
                                               exception_type TEXT NULL,
                                               exception_text TEXT NULL,
                                               project_id     TEXT NULL,
                                               trace_id       TEXT NULL,
                                               span_id        TEXT NULL,
                                               app_version    TEXT NOT NULL,
                                               snapshot_id    INTEGER NULL
                                           );

                                           -- One index per question the sink is asked: the reaper deletes on
                                           -- recorded_at, the correlation joins on trace_id, and "what failed in
                                           -- this hour" reads level then time.
                                           CREATE INDEX IF NOT EXISTS idx_log_entries_recorded_at ON log_entries(recorded_at);
                                           CREATE INDEX IF NOT EXISTS idx_log_entries_trace_id    ON log_entries(trace_id);
                                           CREATE INDEX IF NOT EXISTS idx_log_entries_level_time  ON log_entries(level, recorded_at);

                                           CREATE TABLE IF NOT EXISTS log_aggregates (
                                               id              INTEGER PRIMARY KEY,
                                               bucket_start    INTEGER NOT NULL,
                                               level           TEXT NOT NULL,
                                               event_id        INTEGER NOT NULL DEFAULT 0,
                                               category        TEXT NOT NULL,
                                               exception_type  TEXT NOT NULL DEFAULT '',
                                               count           INTEGER NOT NULL,
                                               first_seen_at   INTEGER NOT NULL,
                                               last_seen_at    INTEGER NOT NULL,
                                               app_version     TEXT NOT NULL,
                                               sample_trace_id TEXT NULL,
                                               UNIQUE(bucket_start, level, category, event_id, exception_type)
                                           );

                                           CREATE INDEX IF NOT EXISTS idx_log_aggregates_bucket ON log_aggregates(bucket_start);

                                           CREATE TABLE IF NOT EXISTS log_settings_snapshots (
                                               id          INTEGER PRIMARY KEY,
                                               hash        TEXT NOT NULL UNIQUE,
                                               captured_at INTEGER NOT NULL,
                                               body        TEXT NOT NULL
                                           );
                                           """;

    // workspace_id carries its own FK to workspaces and a CHECK enforcing "workspace XOR
    // committed scope": an entry is either workspace-scratch or one of shared/project/custom, never
    // both AND NEVER NEITHER (F34) — `scope IS NOT NULL` in the workspace-less arm is load-bearing:
    // without it, a NULL/NULL row makes the whole CHECK evaluate NULL, which SQLite passes.
    private static readonly string Ddl = $"""
                                          {DecisionSchema.Ddl}
                                          CREATE TABLE IF NOT EXISTS workspaces (
                                              id TEXT PRIMARY KEY,
                                              project_id TEXT NOT NULL,
                                              agent_id TEXT NULL,
                                              name TEXT NULL,
                                              status TEXT NOT NULL,
                                              created_at INTEGER NOT NULL,
                                              closed_at INTEGER NULL
                                          );

                                          CREATE TABLE IF NOT EXISTS entries (
                                              id INTEGER PRIMARY KEY,
                                              hash TEXT,
                                              path TEXT,
                                              value TEXT,
                                              source_file TEXT,
                                              section TEXT,
                                              scope TEXT CHECK(scope IN ('shared','project','custom')) NULL,
                                              project_id TEXT NULL,
                                              context_label TEXT NULL,
                                              workspace_id TEXT NULL,
                                              agent_id TEXT NULL,
                                              created_at INTEGER NOT NULL,
                                              updated_at INTEGER NOT NULL,
                                              access_count INTEGER NOT NULL DEFAULT 0,
                                              last_accessed_at INTEGER NULL,
                                              rating REAL NOT NULL DEFAULT 0.5,
                                              ttl_days INTEGER NULL,
                                              embed_state TEXT NOT NULL DEFAULT 'pending' CHECK(embed_state IN ('pending','embedded')),
                                              embedding BLOB NULL,
                                              entry_type TEXT NOT NULL DEFAULT '{EntryKindWireNames.None}' CHECK(entry_type IN ({EntryKindList})),
                                              heading_path TEXT NULL,
                                              structure_embedding BLOB NULL,
                                              chunk_index INTEGER NOT NULL DEFAULT -1,
                                              total_chunks INTEGER NOT NULL DEFAULT 0,
                                              source_id INTEGER NULL,
                                              FOREIGN KEY (workspace_id) REFERENCES workspaces(id) ON DELETE RESTRICT,
                                              CHECK ((workspace_id IS NULL AND scope IS NOT NULL AND scope IN ('shared','project','custom')) OR (workspace_id IS NOT NULL AND scope IS NULL))
                                          );

                                          CREATE TABLE IF NOT EXISTS settings (
                                              key TEXT PRIMARY KEY,
                                              value TEXT NOT NULL
                                          );

                                          -- Maintenance job ledger (ADR-0070). The clock lives in the BANK, not in the
                                          -- process: the previous per-process timer was seeded on first run, so a bank
                                          -- only ever opened by short-lived processes never vacuumed at all. A job with
                                          -- no interval runs once ever, which is what `last_run_at` existing records.
                                          CREATE TABLE IF NOT EXISTS maintenance_jobs (
                                              name        TEXT PRIMARY KEY,
                                              last_run_at INTEGER NOT NULL,
                                              run_count   INTEGER NOT NULL DEFAULT 0
                                          );

                                          CREATE VIRTUAL TABLE IF NOT EXISTS entries_fts USING fts5(
                                              value,
                                              source_file,
                                              section,
                                              content='entries',
                                              content_rowid='id'
                                          );

                                          -- vec0 stays empty until the embed pipeline fills it; the embedder owns the embedding
                                          -- dimension if the model is not all-MiniLM (384). `ctx` is the vec0 partition key, so a
                                          -- KNN reads only its own context's chunks (ADR-0133, ladder step v19); cosine is declared
                                          -- explicitly so a bare MATCH cannot fall back to L2.
                                          -- `type` is the second partition key (ADR-0141, ladder step v21): the row's declared
                                          -- kind, so a typed query restricts BEFORE the KNN truncation instead of after it.
                                          CREATE VIRTUAL TABLE IF NOT EXISTS vec_entries USING vec0(ctx TEXT partition key, type TEXT partition key, embedding float[384] distance_metric=cosine);

                                          -- Structure modality: heading-path vectors, rowid = entry id. Written by the
                                          -- embed transition (EntryEmbedder, ADR-0004); the triggers below keep it consistent.
                                          CREATE VIRTUAL TABLE IF NOT EXISTS vec_structure USING vec0(ctx TEXT partition key, type TEXT partition key, embedding float[384] distance_metric=cosine);

                                          CREATE TRIGGER IF NOT EXISTS vec_structure_ad AFTER DELETE ON entries BEGIN
                                              DELETE FROM vec_structure WHERE rowid = OLD.id;
                                          END;

                                          -- Mirrors vec_entries_au: fires when the embed transition writes
                                          -- structure_embedding (MarkEmbedded/MarkStructure).
                                          {VecStructureUpdateTriggerDdl}

                                          -- Clear arm for vec_structure: merge-reindex invalidates a row by setting
                                          -- embed_state back to 'pending' (see SyncService's reindex UPDATE, which also
                                          -- nulls structure_embedding/heading_path); without this the vec_structure row
                                          -- survives a deliberately invalidated content vector. Mirrors vec_entries_pending.
                                          CREATE TRIGGER IF NOT EXISTS vec_structure_pending AFTER UPDATE OF embed_state ON entries
                                          WHEN NEW.embed_state = 'pending' AND OLD.embed_state = 'embedded'
                                          BEGIN
                                              DELETE FROM vec_structure WHERE rowid = OLD.id;
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS entries_fts_ai AFTER INSERT ON entries BEGIN
                                              INSERT INTO entries_fts(rowid, value, source_file, section)
                                              VALUES (new.id, new.value, new.source_file, new.section);
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS entries_fts_ad AFTER DELETE ON entries BEGIN
                                              INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                                              VALUES ('delete', old.id, old.value, old.source_file, old.section);
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS entries_fts_au AFTER UPDATE OF value, source_file, section ON entries BEGIN
                                              INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                                              VALUES ('delete', old.id, old.value, old.source_file, old.section);
                                              INSERT INTO entries_fts(rowid, value, source_file, section)
                                              VALUES (new.id, new.value, new.source_file, new.section);
                                          END;

                                          -- vec0 has no triggers: embedding rows follow embed_state. Marking embedded
                                          -- upserts the vec row (delete-then-insert, so a re-embed replaces rather than
                                          -- duplicates); marking pending or deleting the entry removes it.
                                          {VecEntriesUpdateTriggerDdl}

                                          CREATE TRIGGER IF NOT EXISTS vec_entries_pending AFTER UPDATE OF embed_state ON entries
                                          WHEN NEW.embed_state = 'pending' AND OLD.embed_state = 'embedded'
                                          BEGIN
                                              DELETE FROM vec_entries WHERE rowid = OLD.id;
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS vec_entries_ad AFTER DELETE ON entries BEGIN
                                              DELETE FROM vec_entries WHERE rowid = OLD.id;
                                          END;

                                          -- promotion_queue_entries_ad (ADR-0023) is *not* declared here. Its guard
                                          -- needed a body replacement (H4, see EnsurePromotionQueueTriggerScopeGuardAsync
                                          -- below), and CREATE TRIGGER IF NOT EXISTS can only ever create — replacing a
                                          -- body needs a DROP first, which is a real schema write and must not run on
                                          -- every open the way every other statement here (all IF NOT EXISTS, all
                                          -- no-ops once the object exists) safely can.

                                          CREATE TABLE IF NOT EXISTS sync_meta (
                                              key TEXT PRIMARY KEY,
                                              value TEXT NOT NULL
                                          );

                                          -- noise_clusters/vec_noise (ADR-0039's centroid-clustering store) are
                                          -- removed from the fresh-bank DDL (this task, amending ADR-0039): dead by
                                          -- evidence — leader-follower produced 1,583 clusters from 1,940 items (93%
                                          -- singletons) on real traffic, and noise silhouette (0.047-0.142) is no
                                          -- better than signal (0.045-0.075). MigrateToV6Async is left unchanged as a
                                          -- historical no-op ladder step, so a legacy bank stamped &lt;v6 still gets
                                          -- these tables (inert) on upgrade; only a fresh bank now skips them.
                                          --
                                          -- noise_entries (ADR-0029) is restored: the write-time reject log is the
                                          -- noise-learning training-data source (ADR-0039) — shadow mode plus this
                                          -- table is how a deployment produces the labelled set the research named as
                                          -- missing. expires_at is computed at insert time from the
                                          -- noise.retention-days.global setting (default 14, ADR-0029).
                                          CREATE TABLE IF NOT EXISTS noise_entries (
                                              id                 INTEGER PRIMARY KEY,
                                              request_content    TEXT NOT NULL,
                                              project_id         TEXT NOT NULL,
                                              source_file        TEXT NULL,
                                              detected_by_policy TEXT NOT NULL,
                                              expires_at         INTEGER NOT NULL,
                                              created_at         INTEGER NOT NULL
                                          );

                                          CREATE INDEX IF NOT EXISTS idx_noise_entries_expires_at ON noise_entries(expires_at);

                                          -- No inline PRIMARY KEY: the identity (project_id, hash, scope,
                                          -- context_label) has a nullable member, and SQLite never dedupes
                                          -- NULLs against each other in a key — TombstoneIndexDdl's
                                          -- COALESCE-based unique index is the real uniqueness (same idiom as
                                          -- uq_entries_committed_bucket). received_at (F36, v16) is THIS
                                          -- bank's own clock: equal to deleted_at for a locally-originated
                                          -- tombstone, but the pull merge's own "now" for one learned from a
                                          -- peer — GC compares it, never the remote deleted_at, against the
                                          -- local watermark.
                                          CREATE TABLE IF NOT EXISTS sync_tombstones (
                                              project_id TEXT NOT NULL,
                                              hash TEXT NOT NULL,
                                              scope TEXT NOT NULL,
                                              context_label TEXT NULL,
                                              deleted_at INTEGER NOT NULL,
                                              received_at INTEGER NULL
                                          );

                                          -- File-watcher feature: persisted watch registrations and per-path
                                          -- fingerprints (hash-skip). Normalized paths; runtime state is not persisted.
                                          CREATE TABLE IF NOT EXISTS watches (
                                              project_id            TEXT NOT NULL,
                                              path                  TEXT NOT NULL,
                                              created_at            INTEGER NOT NULL,
                                              last_change_ts        INTEGER NOT NULL,       -- catch-up watermark (D1)
                                              scan_owner            TEXT NULL,              -- cross-process scan lease (D2)
                                              scan_lease_expires_at INTEGER NOT NULL DEFAULT 0,
                                              PRIMARY KEY (project_id, path)
                                          );

                                          CREATE TABLE IF NOT EXISTS watch_files (
                                              project_id      TEXT NOT NULL,
                                              path            TEXT NOT NULL,
                                              file_hash       TEXT NOT NULL,          -- SHA-256(path + full content)
                                              updated_at      INTEGER NOT NULL,
                                              PRIMARY KEY (project_id, path)
                                          );
                                          -- size (ADR-0121, file length at the last digest, NULL before it was
                                          -- recorded) is added by EnsureWatchFilesSizeColumnAsync, not declared here.
                                          -- mtime (ADR-0168, the file's own write time at the last digest) is added by
                                          -- EnsureWatchFilesMtimeColumnAsync, the same shape.

                                          -- WP12 Fix A: the chunker runs outside the write lock, so two replaces
                                          -- racing the same stale-to-new transition (SqliteMemoryStore.ReplaceCoreAsync)
                                          -- need a claim to still chunk exactly once — see MemorySql.TryClaimWatchDigest.
                                          -- A crashed claim holder never deletes its row, so claimed_at (not presence
                                          -- alone) lets the next digest reclaim it once it is stale.
                                          CREATE TABLE IF NOT EXISTS watch_digest_claims (
                                              project_id  TEXT NOT NULL,
                                              path        TEXT NOT NULL,
                                              claimed_at  INTEGER NOT NULL,
                                              PRIMARY KEY (project_id, path)
                                          );

                                          -- Propose tier: candidates waiting for promotion review, kept separate from
                                          -- entries — queue rows are never searchable and never counted by get_store_statistics.
                                          -- Capacity/eviction lives on this table only (the shared tier stays curated and sweep-exempt).
                                          CREATE TABLE IF NOT EXISTS promotion_queue (
                                              id          INTEGER PRIMARY KEY,
                                              project_id  TEXT NOT NULL,
                                              hash        TEXT NOT NULL,
                                              path        TEXT NULL,
                                              value       TEXT NOT NULL,
                                              source_file TEXT NULL,
                                              score       REAL NOT NULL,
                                              reasons     TEXT NOT NULL DEFAULT '[]',
                                              scorer_version INTEGER NOT NULL DEFAULT 0,
                                              claimed_at  INTEGER NULL,
                                              created_at  INTEGER NOT NULL,
                                              updated_at  INTEGER NOT NULL,
                                              UNIQUE (project_id, hash)
                                          );

                                          -- Agent rejections (delete_memory_from_ranking): a permanent per-project
                                          -- "no" for a content identity — propose never re-queues it (docs/adr/0026).
                                          CREATE TABLE IF NOT EXISTS promotion_discards (
                                              project_id   TEXT NOT NULL,
                                              hash         TEXT NOT NULL,
                                              discarded_at INTEGER NOT NULL,
                                              PRIMARY KEY (project_id, hash)
                                          );

                                          CREATE INDEX IF NOT EXISTS idx_entries_scope_project ON entries(scope, project_id);
                                          CREATE INDEX IF NOT EXISTS idx_entries_hash ON entries(hash);
                                          CREATE INDEX IF NOT EXISTS idx_entries_project_path ON entries(project_id, path);
                                          CREATE INDEX IF NOT EXISTS idx_entries_workspace ON entries(workspace_id);
                                          CREATE INDEX IF NOT EXISTS idx_entries_embed_state ON entries(embed_state, project_id);
                                          CREATE INDEX IF NOT EXISTS idx_watches_project ON watches(project_id);
                                          CREATE INDEX IF NOT EXISTS idx_promotion_queue_project ON promotion_queue(project_id);
                                          CREATE INDEX IF NOT EXISTS idx_promotion_queue_score ON promotion_queue(score);

                                          CREATE TABLE IF NOT EXISTS memory_source (
                                              id            INTEGER PRIMARY KEY,
                                              source_type   TEXT NOT NULL CHECK(source_type IN ('file','transcript','manual')),
                                              source_locator TEXT NOT NULL,
                                              section       TEXT NULL,
                                              heading_path  TEXT NULL
                                          );

                                          CREATE UNIQUE INDEX IF NOT EXISTS uq_memory_source
                                              ON memory_source(source_type, source_locator, COALESCE(section, ''));

                                          -- Search-quality metric: tracks every query call with correlation-id,
                                          -- follow-through (did the agent use the result?), and usefulness grade.
                                          -- See docs/plans/2026-08-11-search-quality-metric-plan.md.
                                          {SearchQualityTableDdl}

                                          -- Universal self-instrumentation row (docs/plans/2026-08-15-performance-metrics-implementation.md,
                                          -- WP0). project_id/query_hash/correlation_id are real, indexed columns rather than
                                          -- entries inside tags: project_id is the performance report's primary filter, and the
                                          -- other two join back to search_quality. Every other deferred dimension stores as a
                                          -- row under a new `name`, not a new column. In Ddl (not the `if (fresh)` branch) so
                                          -- it and both indexes reach legacy banks on the next open, not only fresh ones —
                                          -- idx_entries_source_id already had to be written twice for missing exactly this.
                                          CREATE TABLE IF NOT EXISTS metrics (
                                              id             INTEGER PRIMARY KEY,
                                              name           TEXT NOT NULL,
                                              kind           TEXT NOT NULL,
                                              value          REAL NOT NULL,
                                              unit           TEXT NOT NULL,
                                              project_id     TEXT NULL,
                                              query_hash     TEXT NULL,
                                              correlation_id TEXT NULL,
                                              tags           TEXT NULL,
                                              recorded_at    INTEGER NOT NULL,
                                              -- ADR-0156 (e): the join key to log_entries.trace_id, stamped at record
                                              -- time because the tool's activity is gone once an exception propagates.
                                              -- The LAST column on purpose: ALTER TABLE ADD COLUMN appends, so any
                                              -- other position leaves a migrated bank carrying its columns in a
                                              -- different order than a fresh one, and SchemaDoctor compares columns
                                              -- by name only, so nothing else would notice.
                                              trace_id       TEXT NULL
                                          );

                                          CREATE INDEX IF NOT EXISTS idx_metrics_name_time    ON metrics(name, recorded_at);
                                          CREATE INDEX IF NOT EXISTS idx_metrics_project_time ON metrics(project_id, recorded_at);

                                          -- The retention reaper (MetricsRetentionJob) deletes on recorded_at alone; neither
                                          -- index above leads with it, so every reap was a full-table SCAN (review-fixes
                                          -- finding 4, confirmed with EXPLAIN QUERY PLAN). In the unconditional Ddl block,
                                          -- not the `if (fresh)` branch, for the same reason as the two indexes above.
                                          CREATE INDEX IF NOT EXISTS idx_metrics_recorded_at ON metrics(recorded_at);

                                          -- Log sink (ADR-0156, schema v25): the live log, its roll-up and the
                                          -- settings snapshot, beside metrics and keyed back to it by trace_id.
                                          -- Interpolated from LogSinkTableDdl rather than inlined, because the v25
                                          -- ladder step executes the same text: the two must produce the same shape
                                          -- or `doctor` reports a migrated bank as broken.
                                          {LogSinkTableDdl}

                                          -- Project registry (ADR-0089 decision 5): which project ids exist, as a fact of
                                          -- record rather than derived from entries rows. name is optional and never an
                                          -- identifier — not unique, never accepted where an id is expected. In the
                                          -- unconditional Ddl block, not the `if (fresh)` branch, same reason as metrics
                                          -- above: no CurrentVersion bump, reaches a legacy bank via the digest-rerun path.
                                          CREATE TABLE IF NOT EXISTS projects (
                                              id         TEXT PRIMARY KEY,
                                              name       TEXT,
                                              created_at INTEGER NOT NULL
                                          );

                                          -- Model-migration outbox (ADR-0076): a single-row lock+ledger for an in-flight
                                          -- embedding-engine change. `model embedding set` writes the new engine settings and this
                                          -- row in ONE transaction — the outbox pattern, so no crash can produce the
                                          -- settings change without the record of the re-embed it owes, or vice versa.
                                          -- finished_at is null for exactly as long as a re-embed is owed; a separate
                                          -- relay (ModelMigrationJob) drains it. lease_* let a running relay resist a
                                          -- second one claiming the same row, with stale-lease reclamation mirroring
                                          -- watches.scan_owner (ADR-0037).
                                          CREATE TABLE IF NOT EXISTS model_migration (
                                              id               INTEGER PRIMARY KEY CHECK (id = 1),
                                              provider         TEXT NOT NULL,
                                              model            TEXT NULL,
                                              base_url         TEXT NULL,
                                              engine           TEXT NOT NULL,
                                              started_at       INTEGER NOT NULL,
                                              finished_at      INTEGER NULL,
                                              lease_owner      TEXT NULL,
                                              lease_expires_at INTEGER NULL
                                          );

                                          -- Repair outbox (ADR-0075 amendment): `repair <verb> --apply` commits a request
                                          -- row through the server instead of writing the bank itself. Keyed by kind
                                          -- (RepairKinds), not a single id=1 row like model_migration, since chunk-index
                                          -- and reingest repairs are independent and either can have its own open request.
                                          -- finished_at is null for exactly as long as the corresponding maintenance job
                                          -- (ReingestRepairJob/ChunkIndexRepairJob) owes the apply.
                                          -- map_json (ADR-0099) carries the one-shot project-ids alias map — null
                                          -- for every other kind and for requests predating the v13 migration
                                          -- (null/empty means the empty map).
                                          CREATE TABLE IF NOT EXISTS repair_requests (
                                              kind         TEXT PRIMARY KEY,
                                              requested_at INTEGER NOT NULL,
                                              finished_at  INTEGER NULL,
                                              map_json     TEXT NULL
                                          );

                                          -- Durable alias map (Package D, D4 storage): the repair job appends
                                          -- the applied one-shot map here on success — shape declared once in
                                          -- ProjectIdAliases.TableDdl, executed here for fresh banks and in
                                          -- MigrateToV14Async for v13-stamped banks.
                                          {ProjectIdAliases.TableDdl};

                                          -- Promotion-queue-prune outbox (ADR-0075 amendment): `extract prune --apply`
                                          -- commits a request row through the server instead of deleting the orphaned
                                          -- rows itself. A single id=1 row, like model_migration — there is only ever
                                          -- one prune operation, not independent kinds the way repair has. finished_at
                                          -- is null for exactly as long as PromotionQueuePruneJob owes the apply.
                                          CREATE TABLE IF NOT EXISTS promotion_queue_prune_requests (
                                              id           INTEGER PRIMARY KEY CHECK (id = 1),
                                              requested_at INTEGER NOT NULL,
                                              finished_at  INTEGER NULL
                                          );

                                          -- Code corpus (docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §3.1): a second,
                                          -- code-only corpus alongside entries — additive, digest-gated, no ladder step, no
                                          -- CurrentVersion bump (metrics-table precedent above). Project-scoped only: no
                                          -- scope/workspace_id/agent_id, no rating/ttl_days/access_count (no degradation — code is
                                          -- a re-derivable cache, §3.2), no heading_path/section/source_id (no structure modality
                                          -- in v1).
                                          CREATE TABLE IF NOT EXISTS code_entries (
                                              id           INTEGER PRIMARY KEY,
                                              hash         TEXT NOT NULL,
                                              path         TEXT NOT NULL,
                                              value        TEXT NOT NULL,
                                              source_file  TEXT NOT NULL,
                                              line_start   INTEGER NOT NULL,
                                              line_end     INTEGER NOT NULL,
                                              project_id   TEXT NOT NULL,
                                              created_at   INTEGER NOT NULL,
                                              updated_at   INTEGER NOT NULL,
                                              embed_state  TEXT NOT NULL DEFAULT 'pending' CHECK(embed_state IN ('pending','embedded')),
                                              embedding    BLOB NULL,
                                              chunk_index  INTEGER NOT NULL DEFAULT -1,
                                              total_chunks INTEGER NOT NULL DEFAULT 0
                                          );

                                          -- entries.embed_attempts (ADR-0119), code_entries.embed_attempts (S2) and
                                          -- identifiers (P2-B, docs/adr/0109) are NOT declared here: ALTER TABLE ADD COLUMN isn't idempotent under a race (two connections
                                          -- opening the bank at once, e.g. the maintenance hosted service and the first
                                          -- real request, can both see it missing before either commits), unlike every
                                          -- CREATE/DROP ... IF [NOT] EXISTS statement in this block — see
                                          -- EnsureEmbedAttemptsColumnAsync/EnsureCodeIdentifiersColumnAsync, called
                                          -- right after this block runs (same digest-mismatch-only cadence, never on a
                                          -- steady-state open) and tolerant of losing that race.

                                          CREATE UNIQUE INDEX IF NOT EXISTS uq_code_chunk ON code_entries(project_id, path, hash);
                                          CREATE INDEX IF NOT EXISTS idx_code_entries_project ON code_entries(project_id);
                                          CREATE INDEX IF NOT EXISTS idx_code_entries_hash ON code_entries(hash);
                                          CREATE INDEX IF NOT EXISTS idx_code_entries_embed_state ON code_entries(embed_state, project_id);
                                          -- idx_code_entries_path (project_id, path) was a redundant left-prefix of
                                          -- uq_code_chunk (project_id, path, hash): the planner already uses uq_code_chunk
                                          -- for the digest-event delete legs (proven: dropping this index left the plan
                                          -- unchanged), so the index cost a B-tree write per insert for no query it alone
                                          -- served. Self-cleans dev banks that already created it — the digest change
                                          -- re-runs this block (integration review, code-search-implementation-plan §3.1).
                                          DROP INDEX IF EXISTS idx_code_entries_path;

                                          -- identifiers (P2-B, docs/adr/0109): a derived, space-joined lowercase word
                                          -- list of every multi-part identifier in `value` (IdentifierSplitter), equal
                                          -- bm25 weight with the other two columns — no column weighting, no query-side
                                          -- change (MATCH stays unqualified). CREATE ... IF NOT EXISTS only takes effect
                                          -- on a fresh bank; a legacy 2-column code_fts is rebuilt by
                                          -- EnsureCodeFtsIdentifiersAsync, called right after this block runs.
                                          CREATE VIRTUAL TABLE IF NOT EXISTS code_fts USING fts5(
                                              value,
                                              source_file,
                                              identifiers,
                                              content='code_entries',
                                              content_rowid='id'
                                          );

                                          CREATE TRIGGER IF NOT EXISTS code_fts_ai AFTER INSERT ON code_entries BEGIN
                                              INSERT INTO code_fts(rowid, value, source_file, identifiers)
                                              VALUES (new.id, new.value, new.source_file, new.identifiers);
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS code_fts_ad AFTER DELETE ON code_entries BEGIN
                                              INSERT INTO code_fts(code_fts, rowid, value, source_file, identifiers)
                                              VALUES ('delete', old.id, old.value, old.source_file, old.identifiers);
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS code_fts_au AFTER UPDATE OF value, source_file, identifiers ON code_entries BEGIN
                                              INSERT INTO code_fts(code_fts, rowid, value, source_file, identifiers)
                                              VALUES ('delete', old.id, old.value, old.source_file, old.identifiers);
                                              INSERT INTO code_fts(rowid, value, source_file, identifiers)
                                              VALUES (new.id, new.value, new.source_file, new.identifiers);
                                          END;

                                          -- vec0 for the code corpus: `ctx` is the project id directly — code is project-scoped
                                          -- only, so it never needs ContextKeyExpression's shared/workspace/custom branching.
                                          CREATE VIRTUAL TABLE IF NOT EXISTS vec_code USING vec0(ctx TEXT partition key, embedding float[768] distance_metric=cosine);

                                          CREATE TRIGGER IF NOT EXISTS vec_code_au AFTER UPDATE OF embed_state ON code_entries
                                          WHEN NEW.embed_state = 'embedded' AND NEW.embedding IS NOT NULL
                                          BEGIN
                                              DELETE FROM vec_code WHERE rowid = NEW.id;
                                              INSERT INTO vec_code(rowid, ctx, embedding) VALUES (NEW.id, NEW.project_id, NEW.embedding);
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS vec_code_pending AFTER UPDATE OF embed_state ON code_entries
                                          WHEN NEW.embed_state = 'pending' AND OLD.embed_state = 'embedded'
                                          BEGIN
                                              DELETE FROM vec_code WHERE rowid = OLD.id;
                                          END;

                                          CREATE TRIGGER IF NOT EXISTS vec_code_ad AFTER DELETE ON code_entries BEGIN
                                              DELETE FROM vec_code WHERE rowid = OLD.id;
                                          END;

                                          """;

    /// <summary>
    ///     First 32 bits of SHA-256(<see cref="Ddl" />), stored in <c>PRAGMA application_id</c>
    ///     (ADR-0075) to gate the <see cref="Ddl" /> block without a <see cref="CurrentVersion" />
    ///     bump. Derived from the same string the block executes, so the two cannot drift.
    ///     Content addressing, not cryptography — truncated to 32 bits to fit the pragma; a
    ///     collision costs a skipped rerun, not a security failure (accepted trade,
    ///     docs/plans/2026-08-16-bank-open-cost-implementation.md §4.2).
    /// </summary>
    internal static readonly int SchemaDigest = ComputeSchemaDigest();

    /// <summary>
    ///     Test seam only: invoked once, immediately after the Ddl block (and S2's column ensure)
    ///     durably completes, before anything else in this open proceeds — lets a test simulate a
    ///     process crash in that exact window. <see cref="AsyncLocal{T}" />, not a plain static
    ///     field: xUnit runs test classes in parallel, and a plain static would leak a thrown hook
    ///     into every other concurrently-running test that also calls <see cref="EnsureAsync" />.
    ///     Null (no-op) in production.
    /// </summary>
    internal static readonly AsyncLocal<Func<CancellationToken, Task>?> TestOnlyAfterDdlHookAsync = new();

    /// <summary>
    ///     Test seam only: when true for the calling async flow, forces this open's ladder to report
    ///     unhealthy without engineering a genuine dedupe failure — lets a test pin "the digest and
    ///     version stamps only land when the ladder actually finished". Same <see cref="AsyncLocal{T}" />
    ///     rationale as <see cref="TestOnlyAfterDdlHookAsync" />. False (no-op) in production.
    /// </summary>
    internal static readonly AsyncLocal<bool> TestOnlyForceUnhealthyLadder = new();

    private static readonly Regex VecDimensionPattern = new(@"float\[(\d+)\]", RegexOptions.Compiled);

    private static int ComputeSchemaDigest()
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(Ddl), hash);
        return BinaryPrimitives.ReadInt32BigEndian(hash);
    }

    /// <summary>
    ///     The steps that run on every open, version or digest current or not. The connection
    ///     factory runs these alone on a pooled handle whose bank state has not moved since its
    ///     last full pass (<see cref="SqliteConnectionFactory" />).
    /// </summary>
    internal static async Task<WatchOverlapPruneResult> RunEveryOpenStepsAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        // Runs on every open, version or not: it is a data move guarding a deny-by-default gate,
        // it costs one indexed count, and a bank that was stamped by a newer build and then
        // written by an older one would otherwise keep an unreachable scope forever.
        await MigrateIngestScopeKeysAsync(connection, cancellationToken);

        // Runs on every open, version or not, same shape as above: one indexed sqlite_master read,
        // write only when the stored trigger body still needs the H4 scope guard.
        await EnsurePromotionQueueTriggerScopeGuardAsync(connection, cancellationToken);

        // Runs on every open, version or not, same shape as above: one indexed sqlite_master read
        // for both vec0 ctx triggers, write only when a stored body predates ADR-0124's total key.
        await EnsureVecCtxTriggerBodiesAsync(connection, cancellationToken);

        // Runs on every open, version or not (orchestrator ruling, S7): no-overlapping-watches was
        // originally a one-time v11 ladder step; demoted to an unconditional, ungated step in the
        // same "runs regardless" family as the two calls above — it must reach a fresh bank too
        // (harmlessly no-ops: no watches rows yet) and a bank already at CurrentVersion.
        return await PruneOverlappingWatchesAsync(connection, cancellationToken);
    }

    /// <summary>
    ///     Returns the unconditional no-overlapping-watches prune step's outcome for THIS call
    ///     (pruned list empty on a fresh bank or when nothing overlapped; warnings non-empty only
    ///     when a project's rows could not be resolved) — <see cref="SqliteConnectionFactory.InitializeAsync" />
    ///     is the one caller that owns a logger and reports both
    ///     (docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §4). MemorySchema itself stays
    ///     silent and only returns data.
    /// </summary>
    public static async Task<WatchOverlapPruneResult> EnsureAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var storedVersion = await ReadVersionAsync(connection, cancellationToken);

        // EnsureAsync runs on the read-write open path (SqliteConnectionFactory.InitializeAsync) and
        // refuses a bank stamped newer than CurrentVersion rather than silently no-oping. Note the sync
        // merge path opens snapshots read-only and does not pass through here.
        if (storedVersion > CurrentVersion)
        {
            throw new UnsupportedSchemaVersionException(
                $"bank schema v{storedVersion} is newer than this binary supports (v{CurrentVersion}); update {ToolName.Command}");
        }

        // A pre-versioning bank and a brand-new file both read 0 and need opposite treatment.
        // What separates them is whether the file holds any table at all — checked before the
        // DDL creates them, and not keyed to one table: the oldest banks predate `entries`.
        var fresh = storedVersion == 0
                    && await connection.ExecuteScalarAsync<long>(
                        new CommandDefinition(
                            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'",
                            cancellationToken: cancellationToken)) == 0;

        // ADR-0075: Ddl is a no-op read once every object exists (all CREATE ... IF NOT EXISTS),
        // but it is still ~30 statements to reach that no-op, so it is gated on a digest of
        // itself rather than run unconditionally on every open.
        var storedDigest = await ReadApplicationIdAsync(connection, cancellationToken);
        // Data F1 / D5: the digest is stamped only once this whole open's schema work is durable
        // (every return point below), never here — a crash between the Ddl block and the version
        // ladder's own stamp must leave the digest stale, or EnsureCheapAsync's digest-only check
        // (the per-tool-call hot path) would trust a half-migrated bank forever.
        var needsDigestStamp = storedDigest != SchemaDigest;
        if (needsDigestStamp)
        {
            // Before the Ddl: the typed vec0 trigger bodies name NEW.entry_type, and SQLite
            // validates that reference when it parses the trigger.
            await EnsureEntryTypeColumnAsync(connection, cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = Ddl;
            await command.ExecuteNonQueryAsync(cancellationToken);

            // Not folded into the Ddl string: unlike CREATE/DROP ... IF [NOT] EXISTS there, a
            // bare ALTER TABLE ADD COLUMN is not idempotent under two connections racing the same
            // digest mismatch — its own step, with its own column-existence check (see
            // EnsureEmbedAttemptsColumnAsync).
            await EnsureEmbedAttemptsColumnAsync(connection, "entries", cancellationToken);
            await EnsureEmbedAttemptsColumnAsync(connection, "code_entries", cancellationToken);
            await EnsureSearchQualityResultFeaturesColumnAsync(connection, cancellationToken);
            await EnsureRepairRequestsMapJsonColumnAsync(connection, cancellationToken);
            await EnsureWatchFilesSizeColumnAsync(connection, cancellationToken);
            await EnsureWatchFilesMtimeColumnAsync(connection, cancellationToken);

            // P2-B (docs/adr/0109): identifiers column first, then the code_fts rebuild that reads
            // it — EnsureCodeFtsIdentifiersAsync's backfill assumes the column already exists.
            await EnsureCodeIdentifiersColumnAsync(connection, cancellationToken);
            await EnsureCodeFtsIdentifiersAsync(connection, cancellationToken);

            var testHook = TestOnlyAfterDdlHookAsync.Value;
            if (testHook is not null)
            {
                await testHook(cancellationToken);
            }
        }

        var overlapResult = await RunEveryOpenStepsAsync(connection, cancellationToken);

        if (fresh)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(BucketIndexDdl, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(
                new CommandDefinition(EntryGuardTriggerDdl, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(
                new CommandDefinition(TombstoneIndexDdl, cancellationToken: cancellationToken));
            // source_id index: created here for fresh banks (DDL already has the column),
            // and in MigrateToV5Async for v4→v5 migration banks.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "CREATE INDEX IF NOT EXISTS idx_entries_source_id ON entries(source_id)",
                    cancellationToken: cancellationToken));
            // The join index on the column the Ddl just declared. It cannot live in the
            // Ddl string: a pre-v25 bank still lacks metrics.trace_id when the Ddl executes, so an
            // index naming it there would fail every real upgrade. The v25 rung creates it after its
            // own ALTER, the same two-call-site shape as idx_entries_source_id above.
            await connection.ExecuteAsync(
                new CommandDefinition(MetricsTraceIdIndexDdl, cancellationToken: cancellationToken));
            await StampAsync(connection, CurrentVersion, cancellationToken);
            if (needsDigestStamp)
            {
                await StampSchemaDigestAsync(connection, cancellationToken);
            }

            return overlapResult;
        }

        if (storedVersion >= CurrentVersion)
        {
            // No ladder step is needed, but the Ddl block above may just have run (a digest-gated,
            // no-version-bump addition, e.g. the metrics/code-corpus tables) — this is the only
            // remaining exit for that case, so the digest must be stamped here too.
            if (needsDigestStamp)
            {
                await StampSchemaDigestAsync(connection, cancellationToken);
            }

            return overlapResult;
        }

        // Stamped only when the ladder completed: the v1 step's bucket-index dedupe is
        // deliberately soft (a bank must never fail to open), and a bank stamped past a step
        // that silently failed would never retry it. The v1 step must run — and its dedupe
        // complete — before the v2 step, or chunk-column numbering bakes in rows the dedupe
        // would have deleted (docs/plans/2026-08-08-search-knn-perf.md).
        var healthy = !TestOnlyForceUnhealthyLadder.Value;
        if (healthy && storedVersion < 1)
        {
            healthy = await MigrateToV1Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 2)
        {
            // Hard step, deliberately not soft: an empty-shell vec_entries answers every vector
            // query with silence, which is worse than the bank failing to open.
            await MigrateToV2Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 3)
        {
            // Hard step: heals rows a pre-guard binary wrote into a v2 bank without running the
            // write-path chunk recompute.
            await MigrateToV3Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 4)
        {
            // Hard step: ALTER TABLE ADD COLUMN is not idempotent, so it needs the version gate
            // (unlike promotion_queue_entries_ad above, which reaches every bank on every open —
            // no version gate at all — because EnsurePromotionQueueTriggerScopeGuardAsync runs
            // unconditionally, outside both the version ladder and the Ddl digest gate).
            await MigrateToV4Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 5)
        {
            await MigrateToV5Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 6)
        {
            await MigrateToV6Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 7)
        {
            // Soft, like the v1 step: a dedupe failure leaves the bank open, degraded, retried
            // on the next open, rather than refusing to open at all.
            healthy = await MigrateToV7Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 8)
        {
            await MigrateToV8Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 9)
        {
            await MigrateToV9Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 10)
        {
            await MigrateToV10Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 11)
        {
            await MigrateToV11Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 12)
        {
            await MigrateToV12Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 13)
        {
            await MigrateToV13Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 14)
        {
            await MigrateToV14Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 15)
        {
            await MigrateToV15Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 16)
        {
            await MigrateToV16Async(connection, cancellationToken);
        }

        var scopelessEntriesRemoved = 0L;
        if (healthy && storedVersion < 17)
        {
            scopelessEntriesRemoved = await MigrateToV17Async(connection, cancellationToken);

            // The v17 rebuild copies a fixed column list, so it drops entries.embed_attempts.
            await EnsureEmbedAttemptsColumnAsync(connection, "entries", cancellationToken);
        }

        if (healthy && storedVersion < 18)
        {
            await MigrateToV18Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 19)
        {
            await MigrateToV19Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 20)
        {
            await MigrateToV20Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 21)
        {
            await MigrateToV21Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 22)
        {
            await MigrateToV22Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 24)
        {
            await MigrateToV24Async(connection, cancellationToken);
        }

        if (healthy && storedVersion < 25)
        {
            await MigrateToV25Async(connection, cancellationToken);
        }

        // Both stamps land together, only once the ladder actually finished (healthy): stamping the
        // digest on a degraded (unhealthy) run would let EnsureCheapAsync trust a bank whose ladder
        // never completed, the same bug this reordering exists to close (Data F1 / D5).
        if (healthy)
        {
            await StampAsync(connection, CurrentVersion, cancellationToken);
            if (needsDigestStamp)
            {
                await StampSchemaDigestAsync(connection, cancellationToken);
            }
        }

        if (scopelessEntriesRemoved > 0)
        {
            overlapResult = overlapResult with { ScopelessEntriesRemoved = scopelessEntriesRemoved };
        }

        return overlapResult;
    }

    private static async Task MigrateToV6Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
                           CREATE TABLE IF NOT EXISTS noise_clusters (
                               id                 INTEGER PRIMARY KEY,
                               project_id         TEXT NOT NULL,
                               user_id            TEXT NULL,
                               cluster_label      TEXT NOT NULL,
                               sample_content     TEXT NOT NULL,
                               frequency          INTEGER NOT NULL DEFAULT 1,
                               status             TEXT NOT NULL CHECK(status IN ('candidate','active','suppressed')),
                               centroid_embedding BLOB NOT NULL,
                               created_at         INTEGER NOT NULL,
                               last_seen_at       INTEGER NOT NULL,
                               UNIQUE(project_id, cluster_label)
                           );

                           CREATE VIRTUAL TABLE IF NOT EXISTS vec_noise USING vec0(
                               ctx TEXT partition key,
                               embedding float[384] distance_metric=cosine
                           );
                           """;
        await connection.ExecuteAsync(new CommandDefinition(sql, cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     Ladder step 7 (WP5b/DA-F1): <see cref="BucketIndexDdl" />'s two partial indexes are
    ///     declared <c>WHERE scope = 'shared'</c> / <c>WHERE scope IN ('project','custom')</c>, but
    ///     a workspace row's CHECK constraint forces <c>scope IS NULL</c> — neither index can ever
    ///     match a workspace row, so a retried workspace write silently duplicated. Dedupes existing
    ///     workspace-scope duplicates first (survivor = earliest row; same shape as
    ///     <see cref="MigrateToV1Async" />'s bucket dedupe, GROUP BY mirroring the index expression
    ///     exactly) so index creation can never fail on a real bank, then creates the index. Soft
    ///     like the v1 step: a dedupe failure leaves the bank open, degraded, retried next open.
    /// </summary>
    private static async Task<bool> MigrateToV7Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var hasWorkspaceIndex = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(
                "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'uq_entries_workspace_bucket'",
                cancellationToken: cancellationToken)) is not null;
        if (hasWorkspaceIndex)
        {
            return true;
        }

        try
        {
            await connection.InWriteTransactionAsync(async () =>
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        """
                        DELETE FROM entries
                        WHERE workspace_id IS NOT NULL
                          AND path IS NOT NULL AND hash IS NOT NULL
                          AND id NOT IN (SELECT MIN(id) FROM entries
                                         WHERE workspace_id IS NOT NULL
                                         GROUP BY path, hash, workspace_id);

                        CREATE UNIQUE INDEX IF NOT EXISTS uq_entries_workspace_bucket
                            ON entries(path, hash, workspace_id)
                            WHERE workspace_id IS NOT NULL;
                        """,
                        cancellationToken: cancellationToken));
            }, cancellationToken);
        }
        catch
        {
            // Degraded but open; the next open retries the dedupe + index creation.
            return false;
        }

        return true;
    }

    /// <summary>
    ///     Ladder step 8 (WP5b/A-F11): promotion_queue.claimed_at backs the claim-by-update pattern
    ///     PromotionQueueService.PromoteAsync uses instead of claim-by-delete, so a ShareAsync
    ///     failure mid-promotion leaves the candidate reclaimable instead of destroying it. DEFAULT
    ///     covers a fresh bank; existing rows backfill to NULL (unclaimed) by SQLite's own ADD
    ///     COLUMN default — none of them were ever claimed by a versioned claim mechanism.
    /// </summary>
    private static async Task MigrateToV8Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var columns = (await connection.QueryAsync<string>(
            new CommandDefinition(
                "SELECT name FROM pragma_table_info('promotion_queue')",
                cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
        if (!columns.Contains("claimed_at"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE promotion_queue ADD COLUMN claimed_at INTEGER NULL",
                    cancellationToken: cancellationToken));
        }
    }

    /// <summary>
    ///     Ladder step 9: rebuilds vec_entries/vec_structure from entries. The shared VecTableDdl
    ///     emits the current partition-key shape; v19 repairs banks already migrated by older
    ///     binaries to the metadata-column shape. Rethrows for the same reason the v2 step does —
    ///     an empty-shell vec_entries answers every query with silence.
    /// </summary>
    private static async Task MigrateToV9Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var entriesDimension = await ReadVecDimensionAsync(connection, "vec_entries", cancellationToken);
        var structureDimension = await ReadVecDimensionAsync(connection, "vec_structure", cancellationToken);

        await connection.InWriteTransactionAsync(async () =>
        {
            await RebuildVecTableAsync(connection, "vec_entries", entriesDimension, "embedding",
                "embed_state = 'embedded' AND embedding IS NOT NULL", cancellationToken);
            await RebuildVecTableAsync(connection, "vec_structure", structureDimension, "structure_embedding",
                "structure_embedding IS NOT NULL", cancellationToken);
        }, cancellationToken);

        await VacuumBestEffortAsync(connection, cancellationToken);
    }

    /// <summary>
    ///     Reclaims the pages a table rebuild freed: the FILE does not shrink until VACUUM, and the
    ///     maintenance service's vacuum clock is per-process and seeded on first run, so a bank only
    ///     ever opened by short-lived processes never reaches it. Measured on a 183 MB bank: the
    ///     migration freed 42.0 MB and the file did not move; VACUUM returned 53.2 MB in 0.6 s.
    ///     Outside the transaction because VACUUM cannot run inside one, and best-effort because a
    ///     deferred reclaim is not a reason to fail a migration that already succeeded.
    /// </summary>
    private static async Task VacuumBestEffortAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            await connection.ExecuteAsync(new CommandDefinition("VACUUM;", cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.IsBankBusy())
        {
            // Another connection holds the bank. The pages stay on the free list and the next
            // maintenance vacuum collects them; nothing is lost but the disk saving is deferred.
        }
    }

    /// <summary>Ladder step 10 (ADR-0070): the maintenance job ledger, so the cadence clock lives in the bank.</summary>
    private static async Task MigrateToV10Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(new CommandDefinition(
            """
            CREATE TABLE IF NOT EXISTS maintenance_jobs (
                name        TEXT PRIMARY KEY,
                last_run_at INTEGER NOT NULL,
                run_count   INTEGER NOT NULL DEFAULT 0
            )
            """, cancellationToken: cancellationToken));

    /// <summary>
    ///     Ladder step 11: the <c>sync_tombstones</c> table must carry the v11-era exact composite
    ///     shape — <c>project_id TEXT NOT NULL PRIMARY KEY</c>, and <c>hash</c>/<c>scope</c> also
    ///     members of the composite <c>PRIMARY KEY (project_id, hash, scope)</c>. A legacy bank that
    ///     had <c>project_id</c> added via ALTER TABLE carries it as plain <c>TEXT</c> — the DDL's
    ///     <c>CREATE TABLE IF NOT EXISTS</c> silently no-ops against that shape. The whole repair —
    ///     inspect, copy, drop, create, reinsert — runs inside one <see cref="MigrateToV9Async" />-style
    ///     <c>BEGIN IMMEDIATE</c> transaction: a concurrent opener cannot read the legacy rows and
    ///     then clobber the repaired table with them, and a crash mid-rebuild rolls back to the
    ///     intact legacy table. Idempotent: a table already at the correct shape is skipped, and
    ///     the shape is re-checked under the write lock in case another opener migrated first.
    /// </summary>
    private static async Task MigrateToV11Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'sync_tombstones'",
            cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return;
        }

        await connection.InWriteTransactionAsync(async () =>
        {
            var columnRows = (await connection.QueryAsync<PragmaColumnRow>(
                new CommandDefinition(
                    "SELECT name, type, \"notnull\", pk FROM pragma_table_info('sync_tombstones')",
                    cancellationToken: cancellationToken))).ToList();

            // Full-shape check, not just project_id: every column's declared type must match the
            // Ddl and all three key members must be part of the composite PRIMARY KEY (pk 1..3).
            // Re-read under the lock — another opener may have migrated between our cheap probe
            // above and this BEGIN.
            if (ShapeMatchesDdl(columnRows))
            {
                return;
            }

            // Copy policy: tombstone identity is (project_id, hash, scope) text + an integer
            // timestamp; SQLite's TEXT affinity has already coerced any pre-affinity values to
            // text on disk, so reading every column through its declared type via CAST keeps the
            // copy total — no dynamic cast can throw and strand a bank that cannot reach v11.
            // A pre-ALTER legacy table has NO project_id column at all: there is nothing
            // meaningful to keep (every row would be unscoped), so skip the copy entirely.
            // Rows are read as untyped dynamics and converted in C#: sqlite3mc's reader reports
            // field types that break Dapper's typed materializer on empty/edge result shapes.
            List<TombstoneRow> existingRows;
            if (columnRows.Any(c => c.Name == "project_id"))
            {
                var raw = (await connection.QueryAsync(
                    new CommandDefinition(
                        """
                        SELECT CAST(project_id AS TEXT) AS ProjectId,
                               CAST(hash AS TEXT) AS Hash,
                               CAST(scope AS TEXT) AS Scope,
                               CAST(deleted_at AS INTEGER) AS DeletedAt
                        FROM sync_tombstones
                        WHERE project_id IS NOT NULL AND project_id != ''
                        """,
                        cancellationToken: cancellationToken))).ToList();
                existingRows = raw.Select(r => new TombstoneRow(
                    (string)r.ProjectId, (string)r.Hash, (string)r.Scope, (long)r.DeletedAt)).ToList();
            }
            else
            {
                existingRows = [];
            }

            await connection.ExecuteAsync(
                new CommandDefinition("DROP TABLE sync_tombstones", cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    CREATE TABLE sync_tombstones (
                        project_id TEXT NOT NULL,
                        hash TEXT NOT NULL,
                        scope TEXT NOT NULL,
                        deleted_at INTEGER NOT NULL,
                        PRIMARY KEY (project_id, hash, scope)
                    )
                    """,
                    cancellationToken: cancellationToken));

            foreach (var row in existingRows)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "INSERT OR IGNORE INTO sync_tombstones (project_id, hash, scope, deleted_at) VALUES (@ProjectId, @Hash, @Scope, @DeletedAt)",
                        row,
                        cancellationToken: cancellationToken));
            }

            // Drop the legacy unique index if it survived the table drop (it did not — SQLite
            // drops indexes on the table — but be explicit for clarity).
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "DROP INDEX IF EXISTS uq_sync_tombstones_project_identity",
                    cancellationToken: cancellationToken));
        }, cancellationToken);
    }

    /// <summary>
    ///     Ladder step 12 (ADR-0097): the <c>search_quality.kind</c> column — nullable
    ///     <c>TEXT CHECK(kind IN ('memory','code','both'))</c> — with a cutoff backfill to
    ///     <c>'memory'</c> for rows older than <see cref="SearchQualityKindBackfillCutoff" />
    ///     (the <c>356afe95</c> landing: every pre-kind row ran the memory leg). The whole step
    ///     runs inside one <c>BEGIN IMMEDIATE</c> transaction, single-writer by construction: a
    ///     concurrent opener blocks on the lock instead of racing the ALTER, and a crash
    ///     mid-step rolls back to the intact v11 shape, retried on the next open. The only
    ///     early return is the table-absence one — a runtime DROP the digest gate cannot see
    ///     (it hashes the Ddl string, not the live objects), recreated here from
    ///     <see cref="SearchQualityTableDdl" />. Otherwise the column is ensured probe-first
    ///     and the backfill is a set UPDATE over <c>kind IS NULL</c> — rerunnable, idempotent,
    ///     explicit kinds never clobbered, and a no-op on an empty table (no row reads at all,
    ///     so emptiness cannot trip a materializer).
    /// </summary>
    private static async Task MigrateToV12Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () =>
        {
            // Re-probed under the write lock — another opener may have migrated between the
            // ladder's version read and this BEGIN.
            var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'search_quality'",
                cancellationToken: cancellationToken)) > 0;
            if (!hasTable)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(SearchQualityTableDdl, cancellationToken: cancellationToken));
                return;
            }

            var columns = (await connection.QueryAsync<string>(
                new CommandDefinition(
                    "SELECT name FROM pragma_table_info('search_quality')",
                    cancellationToken: cancellationToken))).ToList();
            if (!columns.Contains("kind", StringComparer.Ordinal))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "ALTER TABLE search_quality ADD COLUMN kind TEXT CHECK(kind IN ('memory','code','both'))",
                        cancellationToken: cancellationToken));
            }

            await connection.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE search_quality SET kind = 'memory' WHERE kind IS NULL AND created_at < @Cutoff",
                    new { Cutoff = SearchQualityKindBackfillCutoff },
                    cancellationToken: cancellationToken));
        }, cancellationToken);

    /// <summary>
    ///     v12→v13 (ADR-0099): adds <c>repair_requests.map_json</c> (nullable, one-shot project-ids
    ///     alias map). Existing rows keep working with no backfill — null/empty means the empty map.
    ///     Same tolerant shape as the v12 step: re-probed under the write lock, COMMIT/ROLLBACK paired.
    /// </summary>
    private static async Task MigrateToV13Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () =>
        {
            var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'repair_requests'",
                cancellationToken: cancellationToken)) > 0;
            if (!hasTable)
            {
                return;
            }

            var columns = (await connection.QueryAsync<string>(
                new CommandDefinition(
                    "SELECT name FROM pragma_table_info('repair_requests')",
                    cancellationToken: cancellationToken))).ToList();
            if (!columns.Contains("map_json", StringComparer.Ordinal))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "ALTER TABLE repair_requests ADD COLUMN map_json TEXT NULL",
                        cancellationToken: cancellationToken));
            }
        }, cancellationToken);

    /// <summary>
    ///     v13→v14 (Package D, D4 storage): creates <c>project_id_aliases</c> (shape declared once
    ///     in <see cref="ProjectIdAliases.TableDdl" />) for banks stamped before this change. Fresh
    ///     banks get it from the digest-gated <see cref="Ddl" /> block instead; this step is the
    ///     ladder path for legacy banks. Same tolerant shape as the v13 step: re-probed under the
    ///     write lock, COMMIT/ROLLBACK paired, re-runnable (CREATE TABLE IF NOT EXISTS + no data
    ///     copy, so a second run is a no-op and pre-existing rows survive byte-identical).
    ///     Downgrade-safe by additivity: no FK, no change to any existing table — and an older
    ///     binary opening a v14-stamped bank refuses loudly through the forward-version guard
    ///     (witnessed by <c>EnsureAsync_WhenStoredVersionIsAheadOfCurrent_ThrowsNamingBothVersions</c>),
    ///     never by silently misreading the bank.
    /// </summary>
    private static async Task MigrateToV14Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () =>
        {
            await connection.ExecuteAsync(
                new CommandDefinition(ProjectIdAliases.TableDdl, cancellationToken: cancellationToken));
        }, cancellationToken);

    /// <summary>
    ///     v14→v15 (label-aware tombstones): <c>sync_tombstones</c> gains <c>context_label</c> and
    ///     drops its PRIMARY KEY (two labels' tombstones for one identity must coexist), so the
    ///     table is rebuilt like <see cref="MigrateToV11Async" /> — uniqueness moves to
    ///     <see cref="TombstoneIndexDdl" />, and a NULL label keeps the legacy "any label" reach.
    /// </summary>
    private static async Task MigrateToV15Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await connection.InWriteTransactionAsync(async () =>
        {
            // Re-probed under the write lock: another opener may have migrated between the
            // ladder's version read and this BEGIN.
            var columns = (await connection.QueryAsync<string>(
                new CommandDefinition(
                    "SELECT name FROM pragma_table_info('sync_tombstones')",
                    cancellationToken: cancellationToken))).ToList();

            if (!columns.Contains("context_label", StringComparer.Ordinal))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition("ALTER TABLE sync_tombstones RENAME TO sync_tombstones_v14",
                        cancellationToken: cancellationToken));
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        """
                        CREATE TABLE sync_tombstones (
                            project_id TEXT NOT NULL,
                            hash TEXT NOT NULL,
                            scope TEXT NOT NULL,
                            context_label TEXT NULL,
                            deleted_at INTEGER NOT NULL
                        )
                        """,
                        cancellationToken: cancellationToken));
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        """
                        INSERT INTO sync_tombstones (project_id, hash, scope, context_label, deleted_at)
                        SELECT project_id, hash, scope, NULL, deleted_at FROM sync_tombstones_v14
                        """,
                        cancellationToken: cancellationToken));
                await connection.ExecuteAsync(
                    new CommandDefinition("DROP TABLE sync_tombstones_v14", cancellationToken: cancellationToken));
            }

            await connection.ExecuteAsync(
                new CommandDefinition(TombstoneIndexDdl, cancellationToken: cancellationToken));
        }, cancellationToken);

        // The rebuild's DROP frees the old table's pages only after the new table allocated its own
        // root page, so unlike the v11 rebuild they are not reused and the reclaim has to run here
        // too — same reasoning as the v9 rebuild's vacuum. Or Vec0PartitionKeyDemotionTests'
        // freelist-0 contract reads 1 the moment a v15 bank is migrated.
        await VacuumBestEffortAsync(connection, cancellationToken);
    }

    /// <summary>
    ///     v15→v16 (F36): <c>sync_tombstones</c> gains <c>received_at</c> — a plain
    ///     <c>
    ///         ALTER TABLE
    ///         ADD COLUMN
    ///     </c>
    ///     , no rebuild, since the v15 table already carries no PK for this to conflict
    ///     with. Existing rows backfill <c>received_at = deleted_at</c>: the best available answer for
    ///     a row this binary cannot ask "when did THIS bank first learn of you" — same clock, so GC's
    ///     old (buggy) comparison is exactly what a pre-fix row keeps until it is next refreshed by a
    ///     local delete or a pull merge.
    /// </summary>
    private static async Task MigrateToV16Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () =>
        {
            var columns = (await connection.QueryAsync<string>(
                new CommandDefinition(
                    "SELECT name FROM pragma_table_info('sync_tombstones')",
                    cancellationToken: cancellationToken))).ToList();

            if (!columns.Contains("received_at", StringComparer.Ordinal))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "ALTER TABLE sync_tombstones ADD COLUMN received_at INTEGER NULL",
                        cancellationToken: cancellationToken));
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "UPDATE sync_tombstones SET received_at = deleted_at WHERE received_at IS NULL",
                        cancellationToken: cancellationToken));
            }
        }, cancellationToken);

    /// <summary>
    ///     v17→v18: drops every watch fingerprint whose own project holds no memory or code rows for
    ///     the path. Builds before skip reporting fingerprinted files they could not index, which then
    ///     hash-skipped forever; without the fingerprint the next catch-up re-digests them.
    /// </summary>
    private static async Task MigrateToV18Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () =>
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                DELETE FROM watch_files
                WHERE NOT EXISTS (SELECT 1 FROM entries e
                                  WHERE e.path = watch_files.path AND e.project_id = watch_files.project_id)
                  AND NOT EXISTS (SELECT 1 FROM code_entries c
                                  WHERE c.project_id = watch_files.project_id AND c.path = watch_files.path)
                """, cancellationToken: cancellationToken));
        }, cancellationToken);

    /// <summary>
    ///     v19→v20: the entry KIND a row holds, denormalised onto <c>entries.entry_type</c> so the
    ///     query path can filter by it without a join. An entry has exactly one kind (the owner's
    ///     ruling of 2026-10-22), so the column is NOT NULL with the default <c>none</c>: a row that
    ///     carries no kind yet says so in the column rather than by a null. The backfill classifies
    ///     every row by its SHAPE: a row that MIRRORS a file on disk has <c>path = source_file</c>
    ///     and is a document; every other row is agent-written memory — its path is a synthetic
    ///     <c>&lt;sha256&gt;.md</c> and its source file is a locator (a transcript it came from, or a
    ///     file it cites). The provenance channel cannot make that distinction: the write path calls
    ///     anything with a non-transcript source file a file, which filed 654 of 2,150 agent notes as
    ///     documents.
    /// </summary>
    private static async Task MigrateToV20Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await EnsureEntryTypeColumnAsync(connection, cancellationToken);

        // Only rows that carry no kind: an explicit kind (a rerun, or a row the write path already
        // typed) is never clobbered. 'none' is the marker the NOT NULL column carries, and NULL is
        // the marker a bank touched by an earlier build of this schema carries — the same state
        // written two ways, so the backfill has to read both. A bank with the column as NULL is
        // real: this schema shipped as nullable first, and a row left NULL there is a row no
        // typed query can place.
        await connection.ExecuteAsync(new CommandDefinition(
            $"""
             UPDATE entries
             SET entry_type = {MemorySql.EntryTypeFromShape("entries.")}
             WHERE entry_type IS NULL OR entry_type = 'none'
             """, cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     v23→v24 (ADR-0148): only a memory row carries a TTL, so the TTL of every other row is
    ///     cleared, and then the guard triggers keep it that way. Clear first: the triggers refuse
    ///     the state the repair removes.
    /// </summary>
    private static async Task MigrateToV24Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE entries SET ttl_days = NULL WHERE ttl_days IS NOT NULL AND entry_type <> '{EntryKindWireNames.Memory}'",
            cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(EntryGuardTriggerDdl, cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     v24→v25: the log sink's three tables, and <c>metrics.trace_id</c> as its own
    ///     column rather than a <c>tags</c> key. The tables are <see cref="LogSinkTableDdl" /> — the
    ///     same text the <see cref="Ddl" /> block interpolates — and the column is an appended
    ///     <c>ALTER TABLE</c>, which is why it is declared last in the metrics CREATE text: the two
    ///     paths then leave a bank with the same column order.
    /// </summary>
    private static async Task MigrateToV25Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(LogSinkTableDdl, cancellationToken: cancellationToken));

        // A bank that never got the metrics table has nothing to alter; the Ddl's own
        // CREATE TABLE IF NOT EXISTS carries the column for it.
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'metrics'",
            cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return;
        }

        var columns = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT name FROM pragma_table_info('metrics')", cancellationToken: cancellationToken)))
            .ToHashSet(StringComparer.Ordinal);

        if (!columns.Contains("trace_id", StringComparer.Ordinal))
        {
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "ALTER TABLE metrics ADD COLUMN trace_id TEXT NULL", cancellationToken: cancellationToken));
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
            {
                // Another connection added it between the probe and the ALTER.
            }
        }

        // The dump's join seeks on trace_id, so the rung that adds the column also adds
        // its index — a migrated bank must not be the one bank whose dump scans metrics.
        await connection.ExecuteAsync(new CommandDefinition(MetricsTraceIdIndexDdl, cancellationToken: cancellationToken));
    }

    /// <summary>Preserves historical corpus selections as entry-type masks beside the original value.</summary>
    private static async Task MigrateToV22Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'search_quality'",
            cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return;
        }

        var columns = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT name FROM pragma_table_info('search_quality')", cancellationToken: cancellationToken)))
            .ToHashSet(StringComparer.Ordinal);

        if (!columns.Contains("kind_mask", StringComparer.Ordinal))
        {
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "ALTER TABLE search_quality ADD COLUMN kind_mask INTEGER NULL",
                    cancellationToken: cancellationToken));
            }
            catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
            {
                // Another connection added it between the probe and the ALTER.
            }
        }

        // The historical meaning, carried over: the old 'memory' meant Memory AND File, the old
        // 'both' meant everything. A row with no kind (older than the kind column) says nothing
        // about which kinds it asked for, so its mask stays NULL.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE search_quality
            SET kind_mask = CASE kind
                WHEN 'memory' THEN 5
                WHEN 'code' THEN 2
                WHEN 'both' THEN 7
                ELSE NULL
            END
            WHERE kind_mask IS NULL AND kind IS NOT NULL
            """, cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     v20→v21 (ADR-0141): the memory vector tables gain the row's declared kind as a SECOND
    ///     vec0 partition key, so a typed query restricts natively — before the KNN truncation —
    ///     instead of postfiltering a truncated list, which starves a minority kind. The tables are
    ///     rebuilt from the stored embedding blobs: the vectors are already paid for, and a native
    ///     partition key cannot be updated in place, so the row has to be reinserted.
    ///     <para>
    ///         The rebuild preserves the row ids, the dimension and the bytes: the same vectors,
    ///         addressed the same way. The kind comes from the row's own <c>entry_type</c> column —
    ///         the denormalised kind the v20 step backfilled — so the vector lands in the partition
    ///         its row is in.
    ///     </para>
    /// </summary>
    private static async Task MigrateToV21Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var rebuilds = new List<VecRebuild>();
        foreach (var spec in MemoryVecTables.All)
        {
            var sql = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = @table",
                new { table = spec.Table }, cancellationToken: cancellationToken));
            if (sql is null)
            {
                continue;
            }

            rebuilds.Add(new VecRebuild(spec.Table, "entries", MemorySql.ContextKeyExpression(""),
                spec.EmbeddingColumn, spec.RebuildWhere,
                await ReadVecDimensionAsync(connection, spec.Table, cancellationToken)));
        }

        if (rebuilds.Count == 0)
        {
            return;
        }

        await connection.InWriteTransactionAsync(async () =>
        {
            // The kinds first: the rebuild files each vector under its row's kind, so a row whose
            // kind is still NULL would file its vector under a NULL partition - a row no typed
            // query could reach. A bank that went through the first v20 build carries a NULLABLE
            // column and its NULL rows, and the ladder never returns early for it, so the
            // normalization lands here rather than in the v20 step.
            await connection.ExecuteAsync(new CommandDefinition(
                $"""
                 UPDATE entries
                 SET entry_type = {MemorySql.EntryTypeFromShape("entries.")}
                 WHERE entry_type IS NULL OR entry_type = 'none'
                 """, cancellationToken: cancellationToken));

            foreach (var r in rebuilds)
            {
                await RebuildTypedVecTableAsync(connection, r.Table, r.Dimension, r.Source, r.Ctx, r.Column, r.Where,
                    cancellationToken);
            }

            // The typed trigger bodies belong to the typed tables: they insert the row's kind as
            // the second partition key. Installed with the tables, in the same transaction, so the
            // bank is never left holding a typed table and an untyped body (or the other way
            // round) - a body that names a column its table does not have fails the moment a row is
            // embedded.
            await connection.ExecuteAsync(new CommandDefinition(
                $"""
                 {ReplaceVecUpdateTriggersSql()}
                 """,
                cancellationToken: cancellationToken));
        }, cancellationToken);

        await VacuumBestEffortAsync(connection, cancellationToken);
    }

    /// <summary>
    ///     v18→v19 (ADR-0133): rebuilds vec_entries, vec_structure and vec_code with `ctx` as the vec0
    ///     partition key, so a KNN prunes every other context's chunks before reading them. A table
    ///     already partitioned is left alone, which makes the step safe to re-run after a crash.
    /// </summary>
    private static async Task MigrateToV19Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var rebuilds = new List<VecRebuild>();
        foreach (var spec in new[]
                 {
                     new VecRebuild("vec_entries", "entries", MemorySql.ContextKeyExpression(""), "embedding",
                         "embed_state = 'embedded' AND embedding IS NOT NULL"),
                     new VecRebuild("vec_structure", "entries", MemorySql.ContextKeyExpression(""), "structure_embedding",
                         "structure_embedding IS NOT NULL"),
                     new VecRebuild("vec_code", "code_entries", "project_id", "embedding",
                         "embed_state = 'embedded' AND embedding IS NOT NULL")
                 })
        {
            var sql = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = @table",
                new { table = spec.Table }, cancellationToken: cancellationToken));
            if (sql is null || sql.Contains("partition key", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rebuilds.Add(spec with
            {
                Dimension = await ReadVecDimensionAsync(connection, spec.Table, cancellationToken)
            });
        }

        if (rebuilds.Count == 0)
        {
            return;
        }

        await connection.InWriteTransactionAsync(async () =>
        {
            foreach (var r in rebuilds)
            {
                await RebuildVecTableAsync(connection, r.Table, r.Dimension, r.Source, r.Ctx, r.Column, r.Where,
                    cancellationToken);
            }
        }, cancellationToken);

        await VacuumBestEffortAsync(connection, cancellationToken);
    }

    /// <summary>
    ///     v16→v17 (F34): the workspace-XOR-scope CHECK reads
    ///     <c>
    ///         (workspace_id IS NULL AND scope IN
    ///         (...)) OR (workspace_id IS NOT NULL AND scope IS NULL)
    ///     </c>
    ///     — SQLite passes a CHECK that
    ///     evaluates to NULL, so a row with BOTH null (neither tier) slips through: unreachable by
    ///     every tier's own predicates, uncounted, never tombstoned, and exactly the shape the sync
    ///     merge's <c>WHERE r.workspace_id IS NULL</c> guard admits from a remote. Fixed by adding
    ///     <c>scope IS NOT NULL</c> to the workspace-less arm so the neither case evaluates FALSE.
    ///     SQLite cannot ALTER a CHECK in place, so <c>entries</c> is rebuilt like
    ///     <see cref="MigrateToV15Async" /> — rename, recreate, copy every column (id included, so
    ///     FTS/vec0's rowid-keyed rows stay correctly addressed), drop the renamed original. The
    ///     scope-less rows are deleted FIRST, while the table still carries its real name and
    ///     triggers, so <c>entries_fts</c>/<c>vec_entries</c>/<c>vec_structure</c>/
    ///     <c>promotion_queue</c> clean up exactly the way an ordinary delete always does — the
    ///     rebuild's copy then has nothing left to filter. Dropping the renamed original also drops
    ///     every trigger and index that followed it through the rename (SQLite ties both to the
    ///     table), so this step recreates all of them, identically to <see cref="Ddl" />,
    ///     <see cref="BucketIndexDdl" /> and <see cref="PromotionQueueTriggerDdl" />, before COMMIT.
    /// </summary>
    /// <returns>How many scope-less rows were deleted — 0 on a bank that never had one.</returns>
    private static async Task<long> MigrateToV17Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var scopelessCount = await connection.InWriteTransactionAsync(async () =>
        {
            var scopeless = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    "SELECT count(*) FROM entries WHERE scope IS NULL AND workspace_id IS NULL",
                    cancellationToken: cancellationToken));
            if (scopeless > 0)
            {
                // Fires entries_fts_ad / vec_entries_ad / vec_structure_ad / promotion_queue_entries_ad
                // exactly as a normal delete would — the row is unreachable by every tier, so nothing
                // in the copy below needs to filter it out again.
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "DELETE FROM entries WHERE scope IS NULL AND workspace_id IS NULL",
                        cancellationToken: cancellationToken));
            }

            await connection.ExecuteAsync(
                new CommandDefinition("ALTER TABLE entries RENAME TO entries_v16", cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    CREATE TABLE entries (
                        id INTEGER PRIMARY KEY,
                        hash TEXT,
                        path TEXT,
                        value TEXT,
                        source_file TEXT,
                        section TEXT,
                        scope TEXT CHECK(scope IN ('shared','project','custom')) NULL,
                        project_id TEXT NULL,
                        context_label TEXT NULL,
                        workspace_id TEXT NULL,
                        agent_id TEXT NULL,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL,
                        access_count INTEGER NOT NULL DEFAULT 0,
                        last_accessed_at INTEGER NULL,
                        rating REAL NOT NULL DEFAULT 0.5,
                        ttl_days INTEGER NULL,
                        embed_state TEXT NOT NULL DEFAULT 'pending' CHECK(embed_state IN ('pending','embedded')),
                        embedding BLOB NULL,
                        heading_path TEXT NULL,
                        structure_embedding BLOB NULL,
                        chunk_index INTEGER NOT NULL DEFAULT -1,
                        total_chunks INTEGER NOT NULL DEFAULT 0,
                        source_id INTEGER NULL,
                        FOREIGN KEY (workspace_id) REFERENCES workspaces(id) ON DELETE RESTRICT,
                        CHECK ((workspace_id IS NULL AND scope IS NOT NULL AND scope IN ('shared','project','custom')) OR (workspace_id IS NOT NULL AND scope IS NULL))
                    )
                    """,
                    cancellationToken: cancellationToken));

            // Explicit column list, id included: the rebuild must preserve every surviving row's
            // rowid, since entries_fts (content_rowid='id') and vec_entries/vec_structure
            // (rowid = entry id) address their rows by it.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO entries (id, hash, path, value, source_file, section, scope, project_id,
                                          context_label, workspace_id, agent_id, created_at, updated_at,
                                          access_count, last_accessed_at, rating, ttl_days, embed_state,
                                          embedding, heading_path, structure_embedding, chunk_index,
                                          total_chunks, source_id)
                    SELECT id, hash, path, value, source_file, section, scope, project_id,
                           context_label, workspace_id, agent_id, created_at, updated_at,
                           access_count, last_accessed_at, rating, ttl_days, embed_state,
                           embedding, heading_path, structure_embedding, chunk_index,
                           total_chunks, source_id
                    FROM entries_v16
                    """,
                    cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition("DROP TABLE entries_v16", cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition(
                    $"""
                     CREATE TRIGGER entries_fts_ai AFTER INSERT ON entries BEGIN
                         INSERT INTO entries_fts(rowid, value, source_file, section)
                         VALUES (new.id, new.value, new.source_file, new.section);
                     END;

                     CREATE TRIGGER entries_fts_ad AFTER DELETE ON entries BEGIN
                         INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                         VALUES ('delete', old.id, old.value, old.source_file, old.section);
                     END;

                     CREATE TRIGGER entries_fts_au AFTER UPDATE OF value, source_file, section ON entries BEGIN
                         INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                         VALUES ('delete', old.id, old.value, old.source_file, old.section);
                         INSERT INTO entries_fts(rowid, value, source_file, section)
                         VALUES (new.id, new.value, new.source_file, new.section);
                     END;

                     {VecEntriesUpdateTriggerDdl}

                     CREATE TRIGGER vec_entries_pending AFTER UPDATE OF embed_state ON entries
                     WHEN NEW.embed_state = 'pending' AND OLD.embed_state = 'embedded'
                     BEGIN
                         DELETE FROM vec_entries WHERE rowid = OLD.id;
                     END;

                     CREATE TRIGGER vec_entries_ad AFTER DELETE ON entries BEGIN
                         DELETE FROM vec_entries WHERE rowid = OLD.id;
                     END;

                     CREATE TRIGGER vec_structure_ad AFTER DELETE ON entries BEGIN
                         DELETE FROM vec_structure WHERE rowid = OLD.id;
                     END;

                     {VecStructureUpdateTriggerDdl}

                     CREATE TRIGGER vec_structure_pending AFTER UPDATE OF embed_state ON entries
                     WHEN NEW.embed_state = 'pending' AND OLD.embed_state = 'embedded'
                     BEGIN
                         DELETE FROM vec_structure WHERE rowid = OLD.id;
                     END;
                     """,
                    cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition(PromotionQueueTriggerDdl, cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition(BucketIndexDdl, cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    CREATE INDEX idx_entries_scope_project ON entries(scope, project_id);
                    CREATE INDEX idx_entries_hash ON entries(hash);
                    CREATE INDEX idx_entries_project_path ON entries(project_id, path);
                    CREATE INDEX idx_entries_workspace ON entries(workspace_id);
                    CREATE INDEX idx_entries_embed_state ON entries(embed_state, project_id);
                    CREATE INDEX idx_entries_source_id ON entries(source_id);
                    """,
                    cancellationToken: cancellationToken));

            return scopeless;
        }, cancellationToken);

        // Same reclaim reasoning as the v9/v15 rebuilds: the DROP's freed pages are not reused by
        // the new table's own root page, so the file does not shrink without an explicit VACUUM.
        await VacuumBestEffortAsync(connection, cancellationToken);

        return scopelessCount;
    }

    /// <summary>The v11-era shape of <c>sync_tombstones</c>: declared types, NOT NULL, and the pk position of every composite-key member.</summary>
    private static bool ShapeMatchesDdl(IReadOnlyList<PragmaColumnRow> columnRows)
    {
        foreach (var expected in new[]
                 {
                     (Name: "project_id", Type: "TEXT", Pk: 1L),
                     (Name: "hash", Type: "TEXT", Pk: 2L),
                     (Name: "scope", Type: "TEXT", Pk: 3L),
                     (Name: "deleted_at", Type: "INTEGER", Pk: 0L)
                 })
        {
            var actual = columnRows.FirstOrDefault(c => c.Name == expected.Name);
            if (actual is null
                || !string.Equals(actual.Type, expected.Type, StringComparison.OrdinalIgnoreCase)
                || actual.NotNull == 0
                || actual.Pk != expected.Pk)
            {
                return false;
            }
        }

        return columnRows.Count == 4;
    }

    /// <summary>
    ///     Unconditional, ungated, every-open no-overlapping-watches prune (orchestrator ruling, S7:
    ///     demoted from a one-time v11 ladder step — see <see cref="CurrentVersion" />'s doc comment).
    ///     Per-project outermost-watch prune, resolved through <see cref="WatchOverlapResolver" />,
    ///     the SAME implementation the runtime <c>WatchService.AddAsync</c>/<c>WatchStore.ResolveAndAddAsync</c>
    ///     path uses (one implementation, many call sites) — tie-break for mutual (real-path-
    ///     equivalent) registrations: longest literal path, then earliest registration. Prune +
    ///     cascade in one transaction, mirroring <c>WatchStore.RemoveWatchAsync</c>'s shape, and only
    ///     opened when there is something to prune — idempotent and cheap otherwise (one SELECT,
    ///     grouped and resolved in memory, no write). S8 hardening: one project's malformed row
    ///     (e.g. a blank path <see cref="IngestPath.ResolveReal" /> cannot resolve) must never fail
    ///     the whole bank open — that project's resolution is skipped and reported as a warning
    ///     instead of pruned, and every other project still resolves normally.
    /// </summary>
    private static async Task<WatchOverlapPruneResult> PruneOverlappingWatchesAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync<WatchRow>(
            new CommandDefinition(
                "SELECT project_id AS ProjectId, path AS Path, created_at AS CreatedAt FROM watches",
                cancellationToken: cancellationToken));

        var resolver = new WatchOverlapResolver();
        var toPrune = new List<ProjectPrune>();
        var warnings = new List<WatchOverlapPruneWarning>();
        foreach (var group in rows.GroupBy(r => r.ProjectId, StringComparer.Ordinal))
        {
            var candidates = group.Select(r => new WatchOverlapCandidate(r.Path, r.CreatedAt)).ToArray();
            try
            {
                foreach (var pruned in resolver.SelectPruned(candidates))
                {
                    toPrune.Add(new ProjectPrune(group.Key, pruned));
                }
            }
            catch (Exception ex)
            {
                // Broad by design: any failure resolving one project's watches (a blank path, an
                // unresolvable symlink chain, ...) must skip that project, never crash the bank
                // open every other project still depends on.
                warnings.Add(new WatchOverlapPruneWarning(group.Key, ex.Message));
            }
        }

        if (toPrune.Count == 0)
        {
            return new WatchOverlapPruneResult([], warnings);
        }

        await connection.InWriteTransactionAsync(async () =>
        {
            foreach (var (projectId, pruned) in toPrune)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(MemorySql.DeleteWatchFilesByProjectPathCascade,
                        new { projectId, path = pruned.Path, subtreeLow = PathSubtree.Low(pruned.Path), subtreeHigh = PathSubtree.High(pruned.Path) }, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(
                    new CommandDefinition(MemorySql.DeleteWatch, new { projectId, path = pruned.Path },
                        cancellationToken: cancellationToken));
            }
        }, cancellationToken);

        return new WatchOverlapPruneResult([.. toPrune.Select(t => t.Pruned)], warnings);
    }

    /// <summary>Adds the kind column before installing triggers and running older migrations.</summary>
    private static async Task EnsureEntryTypeColumnAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'entries'",
            cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return; // the Ddl block creates the table with the column already in it
        }

        var hasColumn = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT name FROM pragma_table_info('entries')", cancellationToken: cancellationToken)))
            .Contains("entry_type", StringComparer.Ordinal);
        if (hasColumn)
        {
            return;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(AddEntryTypeColumnSql,
                cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
            // Another connection added it between the probe and the ALTER.
        }
    }

    /// <summary>Adds the retry counter, tolerating another opener winning the ALTER race.</summary>
    private static async Task EnsureEmbedAttemptsColumnAsync(SqliteConnection connection, string table,
        CancellationToken cancellationToken)
    {
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = @table",
            new { table }, cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return; // the Ddl block just above creates the table; nothing to alter yet
        }

        var hasColumn = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT name FROM pragma_table_info(@table)", new { table }, cancellationToken: cancellationToken)))
            .Contains("embed_attempts", StringComparer.Ordinal);
        if (hasColumn)
        {
            return;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                $"ALTER TABLE {table} ADD COLUMN embed_attempts INTEGER NOT NULL DEFAULT 0",
                cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>ADR-0168: the file's own write time at the last digest, so "unchanged" is provable without a read.</summary>
    private static async Task EnsureWatchFilesMtimeColumnAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var hasColumn = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT name FROM pragma_table_info('watch_files')", cancellationToken: cancellationToken)))
            .Contains("mtime", StringComparer.Ordinal);
        if (hasColumn)
        {
            return;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "ALTER TABLE watch_files ADD COLUMN mtime INTEGER NULL", cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>
    ///     ADR-0121: adds the nullable watch_files.size if it is missing, on a digest mismatch only.
    ///     Existing fingerprints keep NULL until their next digest; "duplicate column" means another
    ///     connection won the race.
    /// </summary>
    private static async Task EnsureWatchFilesSizeColumnAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var hasColumn = (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT name FROM pragma_table_info('watch_files')", cancellationToken: cancellationToken)))
            .Contains("size", StringComparer.Ordinal);
        if (hasColumn)
        {
            return;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "ALTER TABLE watch_files ADD COLUMN size INTEGER NULL", cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>
    ///     P2-B (docs/adr/0109): adds code_entries.identifiers if it is missing — same tolerant
    ///     shape as <see cref="EnsureEmbedAttemptsColumnAsync" /> (pragma probe + duplicate-column
    ///     catch for two connections racing the same digest mismatch). Called only from inside the
    ///     Ddl block's own digest-mismatch branch, before <see cref="EnsureCodeFtsIdentifiersAsync" />,
    ///     whose backfill reads this column.
    /// </summary>
    private static async Task EnsureCodeIdentifiersColumnAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'code_entries'",
            cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return; // the Ddl block just above creates code_entries; nothing to alter yet
        }

        var hasColumn = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM pragma_table_info('code_entries')", cancellationToken: cancellationToken))).Contains("identifiers", StringComparer.Ordinal);
        if (hasColumn)
        {
            return;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "ALTER TABLE code_entries ADD COLUMN identifiers TEXT NOT NULL DEFAULT ''",
                cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>
    ///     P2-B (docs/adr/0109): rebuilds <c>code_fts</c> from a 2-column to a 3-column shape
    ///     (value, source_file, identifiers) on a bank stamped before this task's Ddl change — a
    ///     legacy <c>code_fts</c> already exists, so the Ddl block's own
    ///     <c>CREATE VIRTUAL TABLE IF NOT EXISTS</c>/<c>CREATE TRIGGER IF NOT EXISTS</c> statements
    ///     no-op against it. Skips entirely once <c>code_fts</c> already carries the column (a fresh
    ///     bank, or an already-migrated one) — a no-op must never re-run the backfill, which would
    ///     recompute every row's identifiers from its current <c>value</c> and silently discard
    ///     whatever a caller wrote there directly. Otherwise: backfill every row's identifiers from
    ///     its value (<see cref="IdentifierSplitter" />), then drop and recreate
    ///     <c>code_fts</c> and its 3 triggers in the new shape and run <c>'rebuild'</c> — all inside
    ///     one <c>BEGIN IMMEDIATE</c>, so a crash mid-rebuild cannot leave a bank without a working
    ///     FTS index (same shape as the <c>entries_fts</c> rebuild in <see cref="MigrateToV9Async" />).
    /// </summary>
    private static async Task<bool> CodeFtsHasIdentifiersAsync(SqliteConnection connection,
        CancellationToken cancellationToken) =>
        (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM pragma_table_info('code_fts')", cancellationToken: cancellationToken))).Contains("identifiers", StringComparer.Ordinal);

    private static async Task EnsureCodeFtsIdentifiersAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (await CodeFtsHasIdentifiersAsync(connection, cancellationToken))
        {
            return;
        }

        await connection.InWriteTransactionAsync(async () =>
        {
            // Re-checked under the write lock: a connection that raced the same digest mismatch may
            // have finished the rebuild while this one waited on BEGIN IMMEDIATE.
            if (await CodeFtsHasIdentifiersAsync(connection, cancellationToken))
            {
                return;
            }

            var rows = (await connection.QueryAsync<(long Id, string Value)>(new CommandDefinition(
                "SELECT id, value FROM code_entries", cancellationToken: cancellationToken))).ToList();
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE code_entries SET identifiers = @identifiers WHERE id = @id",
                rows.Select(row => new { id = row.Id, identifiers = IdentifierSplitter.Identifiers(row.Value) }),
                cancellationToken: cancellationToken));

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    DROP TRIGGER IF EXISTS code_fts_ai;
                    DROP TRIGGER IF EXISTS code_fts_ad;
                    DROP TRIGGER IF EXISTS code_fts_au;
                    DROP TABLE IF EXISTS code_fts;

                    CREATE VIRTUAL TABLE code_fts USING fts5(
                        value,
                        source_file,
                        identifiers,
                        content='code_entries',
                        content_rowid='id'
                    );

                    CREATE TRIGGER code_fts_ai AFTER INSERT ON code_entries BEGIN
                        INSERT INTO code_fts(rowid, value, source_file, identifiers)
                        VALUES (new.id, new.value, new.source_file, new.identifiers);
                    END;

                    CREATE TRIGGER code_fts_ad AFTER DELETE ON code_entries BEGIN
                        INSERT INTO code_fts(code_fts, rowid, value, source_file, identifiers)
                        VALUES ('delete', old.id, old.value, old.source_file, old.identifiers);
                    END;

                    CREATE TRIGGER code_fts_au AFTER UPDATE OF value, source_file, identifiers ON code_entries BEGIN
                        INSERT INTO code_fts(code_fts, rowid, value, source_file, identifiers)
                        VALUES ('delete', old.id, old.value, old.source_file, old.identifiers);
                        INSERT INTO code_fts(rowid, value, source_file, identifiers)
                        VALUES (new.id, new.value, new.source_file, new.identifiers);
                    END;

                    INSERT INTO code_fts(code_fts) VALUES('rebuild');
                    """,
                    cancellationToken: cancellationToken));
        }, cancellationToken);
    }

    /// <summary>
    ///     P6b: adds search_quality.result_features if it is missing — same tolerant shape as
    ///     <see cref="EnsureEmbedAttemptsColumnAsync" /> (pragma probe + duplicate-column catch
    ///     for two connections racing the same digest mismatch). Called only from inside the Ddl
    ///     block's own digest-mismatch branch: no <see cref="CurrentVersion" /> bump (M1) — legacy
    ///     banks gain the column on their next open's digest rerun. Old rows stay valid with no
    ///     backfill: absent evidence has always written NULL, which the new column defaults to.
    /// </summary>
    private static async Task EnsureSearchQualityResultFeaturesColumnAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'search_quality'",
            cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return; // the Ddl block just above creates search_quality; nothing to alter yet
        }

        var hasColumn = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM pragma_table_info('search_quality')", cancellationToken: cancellationToken))).Contains("result_features", StringComparer.Ordinal);
        if (hasColumn)
        {
            return;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "ALTER TABLE search_quality ADD COLUMN result_features TEXT",
                cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>
    ///     Adds <c>repair_requests.map_json</c> if it is missing — same tolerant shape as
    ///     <see cref="EnsureEmbedAttemptsColumnAsync" /> (pragma probe + duplicate-column catch
    ///     for two connections racing the same digest mismatch). Called only from inside the Ddl
    ///     block's own digest-mismatch branch: the v13 ladder step covers version-gated banks.
    ///     Old rows stay valid with no backfill: null means the empty map.
    /// </summary>
    private static async Task EnsureRepairRequestsMapJsonColumnAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var hasTable = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'repair_requests'",
            cancellationToken: cancellationToken)) > 0;
        if (!hasTable)
        {
            return; // the Ddl block just above creates repair_requests; nothing to alter yet
        }

        var hasColumn = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT name FROM pragma_table_info('repair_requests')", cancellationToken: cancellationToken))).Contains("map_json", StringComparer.Ordinal);
        if (hasColumn)
        {
            return;
        }

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "ALTER TABLE repair_requests ADD COLUMN map_json TEXT NULL",
                cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>
    ///     The scope allowlist bounds every disk-reading surface, not just watching, so its keys
    ///     moved from watch.scope.* to ingest.scope.*. Carrying old rows over is not cosmetic: the
    ///     scope is deny-by-default, so a bank that kept the old key would refuse every ingest and watch add.
    /// </summary>
    private static async Task MigrateIngestScopeKeysAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Probe first: this runs on every bank open, and an unconditional write would take a
        // write lock every time — enough to change how a busy bank behaves under maintenance.
        var legacyScopeRows = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT count(*) FROM settings WHERE key LIKE 'watch.scope.%'",
                cancellationToken: cancellationToken));
        if (legacyScopeRows == 0)
        {
            return;
        }

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE OR IGNORE settings
                   SET key = 'ingest.scope.' || substr(key, length('watch.scope.') + 1)
                 WHERE key LIKE 'watch.scope.%';
                DELETE FROM settings WHERE key LIKE 'watch.scope.%';
                """,
                cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     H4 (ADR-0023 amendment): the trigger's guard needed a body *replacement*
    ///     (<c>AND e.scope = 'project'</c>), and <c>CREATE TRIGGER IF NOT EXISTS</c> — the mechanism
    ///     every other object in <see cref="Ddl" /> relies on — can only ever create, never replace. An
    ///     unconditional <c>DROP TRIGGER</c> + <c>CREATE TRIGGER</c> on every open was tried and
    ///     rejected: unlike the no-op <c>IF NOT EXISTS</c> statements around it, that pair is a real
    ///     schema write every time, and <see cref="SqliteConnectionFactory" /> runs
    ///     <see cref="EnsureAsync" /> on every checkout regardless of pooling — SweepService checks
    ///     one out per entry, so a large bank would turn one maintenance pass into thousands of
    ///     schema writes, each bumping
    ///     <c>PRAGMA schema_version</c> (forcing every other connection's prepared-statement cache to
    ///     re-prepare) and each opening a window between the DROP and the CREATE where the trigger
    ///     does not exist — a concurrent delete landing in that window would produce exactly the
    ///     orphan ADR-0023 exists to prevent. Probing first (one indexed <c>sqlite_master</c> read,
    ///     same shape as <see cref="MigrateIngestScopeKeysAsync" /> above) avoids all three: no write,
    ///     no cookie bump, no window, on every open after the first corrected one.
    /// </summary>
    private static async Task EnsurePromotionQueueTriggerScopeGuardAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var storedSql = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'promotion_queue_entries_ad'",
                cancellationToken: cancellationToken));
        // Compared against the body we intend, not sniffed for a substring: the previous probe
        // asked whether the stored SQL mentioned "scope" at all, so the ADR-0046 widening would
        // have left every existing bank on the old body forever while reading as up to date.
        if (storedSql is not null && Normalize(storedSql) == Normalize(PromotionQueueTriggerDdl))
        {
            return;
        }

        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""
                 DROP TRIGGER IF EXISTS promotion_queue_entries_ad;

                 {PromotionQueueTriggerDdl}
                 """,
                cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     ADR-0124: the <c>vec_entries_au</c>/<c>vec_structure_au</c> bodies embed
    ///     <see cref="MemorySql.ContextKeyExpression" />, and the totality fix to it must reach a
    ///     bank whose bodies an older build already stored — <c>CREATE TRIGGER IF NOT EXISTS</c> can
    ///     only ever create. Same probe-first body replacement, and the same
    ///     no-write/no-cookie-bump/no-missing-trigger-window reasoning, as the promotion-queue guard
    ///     above: one sqlite_master read covers both triggers, and the comparison is against the
    ///     same constants the creation sites use, so a stored body and the intended one cannot
    ///     drift.
    /// </summary>
    private static async Task EnsureVecCtxTriggerBodiesAsync(SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        // A bank below v21 still holds the untyped tables and the untyped bodies: the ladder's v21
        // step rebuilds the tables and installs the typed bodies together. Installing the typed
        // bodies here instead would leave a body naming a column its table does not have, and the
        // next embedded row would fail. So the typed shape is read first, structurally: every spec
        // table must expose the expected columns (pragma_table_xinfo lists vec0's partition keys).
        // One statement covers the columns and the stored bodies: this runs on every open.
        var rows = (await connection.QueryAsync<VecGuardRow>(
                new CommandDefinition(
                    """
                    SELECT 'column' AS Kind, m.name AS Name, c.name AS Detail
                    FROM sqlite_master m, pragma_table_xinfo(m.name) c
                    WHERE m.type = 'table' AND m.name IN @tables
                    UNION ALL
                    SELECT 'trigger', name, sql FROM sqlite_master WHERE type = 'trigger' AND name IN @triggers
                    """,
                    new
                    {
                        tables = MemoryVecTables.Names.ToArray(),
                        triggers = MemoryVecTables.All.Select(spec => spec.UpdateTrigger).ToArray()
                    },
                    cancellationToken: cancellationToken)))
            .ToList();

        var columnsByTable = rows.Where(r => r.Kind == "column")
            .ToLookup(r => r.Name, r => r.Detail, StringComparer.Ordinal);
        if (MemoryVecTables.All.Any(spec =>
                !MemoryVecTables.ExpectedColumns.All(column =>
                    columnsByTable[spec.Table].Contains(column, StringComparer.OrdinalIgnoreCase))))
        {
            return;
        }

        var stored = rows.Where(r => r.Kind == "trigger").ToDictionary(r => r.Name, r => r.Detail, StringComparer.Ordinal);
        if (MemoryVecTables.All.All(spec =>
                stored.TryGetValue(spec.UpdateTrigger, out var body)
                && body is not null
                && Normalize(body) == Normalize(spec.UpdateTriggerDdl)))
        {
            return;
        }

        await connection.ExecuteAsync(
            new CommandDefinition(ReplaceVecUpdateTriggersSql(), cancellationToken: cancellationToken));
    }

    /// <summary>Drops and recreates every spec'd <c>AFTER UPDATE</c> vec trigger from its declared body.</summary>
    private static string ReplaceVecUpdateTriggersSql() =>
        string.Join("\n\n", MemoryVecTables.All.Select(spec => $"DROP TRIGGER IF EXISTS {spec.UpdateTrigger};")
            .Concat(MemoryVecTables.All.Select(spec => spec.UpdateTriggerDdl)));

    /// <summary>
    ///     Whitespace-insensitive comparison against what sqlite_master actually stores: the body as
    ///     written, minus the <c>IF NOT EXISTS</c> and minus the statement's trailing semicolon.
    /// </summary>
    private static string Normalize(string sql) =>
        string.Join(' ', sql.Replace("IF NOT EXISTS ", "", StringComparison.Ordinal)
                .Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .TrimEnd(';', ' ');

    /// <summary>
    ///     Cheaper than <see cref="EnsureAsync" /> for a hot, pre-every-call read that only needs the
    ///     schema to already be current: one <c>application_id</c> read, falling back to the full
    ///     <see cref="EnsureAsync" /> only when the digest does not match (ADR-0076's ToolGate
    ///     migration check is the first caller — see the ADR's "ToolGate's migration check cost").
    /// </summary>
    public static async Task EnsureCheapAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var digest = await ReadApplicationIdAsync(connection, cancellationToken);
        if (digest != SchemaDigest)
        {
            await EnsureAsync(connection, cancellationToken);
        }
    }

    private static async Task<long> ReadVersionAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<long>(
            new CommandDefinition("PRAGMA user_version", cancellationToken: cancellationToken));

    /// <summary>PRAGMA user_version takes no parameter binding, hence the interpolation of an int constant.</summary>
    private static async Task StampAsync(SqliteConnection connection, int version, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(
            new CommandDefinition($"PRAGMA user_version = {version}", cancellationToken: cancellationToken));

    private static async Task<int> ReadApplicationIdAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteScalarAsync<int>(
            new CommandDefinition("PRAGMA application_id", cancellationToken: cancellationToken));

    /// <summary>PRAGMA application_id takes no parameter binding, hence the interpolation of an int constant.</summary>
    private static async Task StampSchemaDigestAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.ExecuteAsync(
            new CommandDefinition($"PRAGMA application_id = {SchemaDigest}", cancellationToken: cancellationToken));

    /// <summary>
    ///     Ladder step 1 — everything shipped before the version marker existed: entries/watch-lease
    ///     columns, the ingest-scope key move, the FTS rebuild and the bucket-uniqueness indexes.
    ///     Idempotent; returns false when the soft bucket-index step didn't complete (bank stays
    ///     unstamped, retried next open) — must finish before <see cref="MigrateToV2Async" />.
    /// </summary>
    private static async Task<bool> MigrateToV1Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var columns = (await connection.QueryAsync<string>(
            new CommandDefinition(
                "SELECT name FROM pragma_table_info('entries')",
                cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
        if (!columns.Contains("source_file"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE entries ADD COLUMN source_file TEXT",
                    cancellationToken: cancellationToken));
        }

        if (!columns.Contains("section"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE entries ADD COLUMN section TEXT",
                    cancellationToken: cancellationToken));
        }

        if (!columns.Contains("heading_path"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE entries ADD COLUMN heading_path TEXT",
                    cancellationToken: cancellationToken));
        }

        if (!columns.Contains("structure_embedding"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE entries ADD COLUMN structure_embedding BLOB",
                    cancellationToken: cancellationToken));
        }

        // Cross-process scan lease (docs/plans/2026-08-07-watch-scan-runaway-fix.md): the lease
        // lives on the watches row, so DELETE FROM watches is lease release.
        var watchColumns = (await connection.QueryAsync<string>(
            new CommandDefinition(
                "SELECT name FROM pragma_table_info('watches')",
                cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
        if (!watchColumns.Contains("scan_owner"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE watches ADD COLUMN scan_owner TEXT",
                    cancellationToken: cancellationToken));
        }

        if (!watchColumns.Contains("scan_lease_expires_at"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE watches ADD COLUMN scan_lease_expires_at INTEGER NOT NULL DEFAULT 0",
                    cancellationToken: cancellationToken));
        }

        var ftsSql = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'entries_fts'",
                cancellationToken: cancellationToken));
        var ftsNeedsRebuild = ftsSql is null
                              || !ftsSql.Contains("source_file", StringComparison.Ordinal)
                              || !ftsSql.Contains("section", StringComparison.Ordinal);
        if (!ftsNeedsRebuild)
        {
            // New shape in place; verify it is not an empty shell left by a crash between the
            // DROP/CREATE and the repopulate — the triggers keep it in sync only from here on.
            var ftsRows = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition("SELECT count(*) FROM entries_fts", cancellationToken: cancellationToken));
            var entryRows = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition("SELECT count(*) FROM entries", cancellationToken: cancellationToken));
            if (ftsRows != entryRows)
            {
                ftsNeedsRebuild = true;
            }
        }

        if (ftsNeedsRebuild)
        {
            // The old index cannot host weighted source/section columns: drop it with its
            // triggers, recreate in the new shape, and repopulate from the content table.
            // One transaction, so a crash mid-rebuild cannot leave a bank without an FTS index
            // (or with an empty shell) that never heals on reopen.
            await connection.InWriteTransactionAsync(async () =>
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        """
                        DROP TRIGGER IF EXISTS entries_fts_ai;
                        DROP TRIGGER IF EXISTS entries_fts_ad;
                        DROP TRIGGER IF EXISTS entries_fts_au;
                        DROP TABLE IF EXISTS entries_fts;

                        CREATE VIRTUAL TABLE entries_fts USING fts5(
                            value,
                            source_file,
                            section,
                            content='entries',
                            content_rowid='id'
                        );

                        CREATE TRIGGER entries_fts_ai AFTER INSERT ON entries BEGIN
                            INSERT INTO entries_fts(rowid, value, source_file, section)
                            VALUES (new.id, new.value, new.source_file, new.section);
                        END;

                        CREATE TRIGGER entries_fts_ad AFTER DELETE ON entries BEGIN
                            INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                            VALUES ('delete', old.id, old.value, old.source_file, old.section);
                        END;

                        CREATE TRIGGER entries_fts_au AFTER UPDATE OF value, source_file, section ON entries BEGIN
                            INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                            VALUES ('delete', old.id, old.value, old.source_file, old.section);
                            INSERT INTO entries_fts(rowid, value, source_file, section)
                            VALUES (new.id, new.value, new.source_file, new.section);
                        END;

                        INSERT INTO entries_fts(rowid, value, source_file, section)
                        SELECT id, value, source_file, section FROM entries;
                        """,
                        cancellationToken: cancellationToken));
            }, cancellationToken);
        }

        // Bucket-uniqueness indexes (docs/work/records/indexed/2026-08-06-extraction-followups-plan.md): one
        // row per (path, hash) in the shared tier, and per (path, hash, project, scope,
        // context-label) in the committed tiers. A violating legacy bank is deduped before the
        // indexes are created (survivor = earliest row), so creation can never fail on a real bank;
        // a dedupe failure leaves the bank open, degraded, retried on the next open — deliberately
        // softer than the FTS rebuild above, which rethrows.
        var hasSharedIndex = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(
                "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'uq_entries_shared_bucket'",
                cancellationToken: cancellationToken)) is not null;
        var hasCommittedIndex = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(
                "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'uq_entries_committed_bucket'",
                cancellationToken: cancellationToken)) is not null;
        if (!hasSharedIndex || !hasCommittedIndex)
        {
            try
            {
                await connection.InWriteTransactionAsync(async () =>
                {
                    // Dedupe first (survivor = earliest row; content is identical within a group by
                    // construction). The GROUP BY mirrors the index expressions exactly (COALESCE
                    // included); NULL path/hash are guarded since GROUP BY equates them but UNIQUE treats them as distinct.
                    await connection.ExecuteAsync(
                        new CommandDefinition(
                            """
                            DELETE FROM entries
                            WHERE scope = 'shared'
                              AND path IS NOT NULL AND hash IS NOT NULL
                              AND id NOT IN (SELECT MIN(id) FROM entries
                                             WHERE scope = 'shared'
                                             GROUP BY path, hash);

                            DELETE FROM entries
                            WHERE scope IN ('project', 'custom')
                              AND path IS NOT NULL AND hash IS NOT NULL
                              AND id NOT IN (SELECT MIN(id) FROM entries
                                             WHERE scope IN ('project', 'custom')
                                             GROUP BY path, hash, project_id, scope,
                                                      COALESCE(context_label, ''));

                            CREATE UNIQUE INDEX IF NOT EXISTS uq_entries_shared_bucket
                                ON entries(path, hash)
                                WHERE scope = 'shared';

                            CREATE UNIQUE INDEX IF NOT EXISTS uq_entries_committed_bucket
                                ON entries(path, hash, project_id, scope, COALESCE(context_label, ''))
                                WHERE scope IN ('project', 'custom');
                            """,
                            cancellationToken: cancellationToken));
                }, cancellationToken);
            }
            catch
            {
                // Degraded but open; the next open retries the dedupe + index creation.
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Ladder step 2 (docs/plans/2026-08-08-search-knn-perf.md): persists chunk_index/total_chunks
    ///     and rebuilds vec_entries/vec_structure with a `ctx` column. It shared its DDL with the v9
    ///     step from the start, so it now creates the demoted shape directly — the end state after a
    ///     full ladder run is identical either way, and one vec0 DDL beats two that can drift.
    ///     Rethrows on failure —
    ///     an empty-shell vec_entries answers every query with silence, worse than failing to open.
    /// </summary>
    private static async Task MigrateToV2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var columns = (await connection.QueryAsync<string>(
            new CommandDefinition(
                "SELECT name FROM pragma_table_info('entries')",
                cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
        if (!columns.Contains("chunk_index"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    // GH #371: -1, not 0 — 0 is a real, meaningful first-chunk position; a row
                    // this migration cannot yet order needs its own "unknown" default so the
                    // bank-wide recompute below (fill-unknown-only) actually fills it in.
                    "ALTER TABLE entries ADD COLUMN chunk_index INTEGER NOT NULL DEFAULT -1",
                    cancellationToken: cancellationToken));
        }

        if (!columns.Contains("total_chunks"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE entries ADD COLUMN total_chunks INTEGER NOT NULL DEFAULT 0",
                    cancellationToken: cancellationToken));
        }

        // The embedder owns the dimension when the model is not all-MiniLM (384); read each
        // table's own declared dimension rather than re-hardcoding, so a bank on a different
        // model keeps its vectors through the rebuild.
        var entriesDimension = await ReadVecDimensionAsync(connection, "vec_entries", cancellationToken);
        var structureDimension = await ReadVecDimensionAsync(connection, "vec_structure", cancellationToken);

        await connection.InWriteTransactionAsync(async () =>
        {
            await connection.ExecuteAsync(
                new CommandDefinition(MemorySql.RecomputeChunkColumnsBankWide, cancellationToken: cancellationToken));

            await RebuildVecTableAsync(connection, "vec_entries", entriesDimension, "embedding",
                "embed_state = 'embedded' AND embedding IS NOT NULL", cancellationToken);
            await RebuildVecTableAsync(connection, "vec_structure", structureDimension, "structure_embedding",
                "structure_embedding IS NOT NULL", cancellationToken);

            // vec_entries_pending/vec_entries_ad need no ctx and are unchanged in shape; dropped
            // and recreated anyway so every trigger on the table comes from one place post-rebuild.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    $"""
                     DROP TRIGGER IF EXISTS vec_entries_au;
                     DROP TRIGGER IF EXISTS vec_entries_pending;
                     DROP TRIGGER IF EXISTS vec_entries_ad;

                     {VecEntriesUpdateTriggerDdl}

                     CREATE TRIGGER vec_entries_pending AFTER UPDATE OF embed_state ON entries
                     WHEN NEW.embed_state = 'pending' AND OLD.embed_state = 'embedded'
                     BEGIN
                         DELETE FROM vec_entries WHERE rowid = OLD.id;
                     END;

                     CREATE TRIGGER vec_entries_ad AFTER DELETE ON entries BEGIN
                         DELETE FROM vec_entries WHERE rowid = OLD.id;
                     END;
                     """,
                    cancellationToken: cancellationToken));
        }, cancellationToken);
    }

    /// <summary>
    ///     Ladder step 3: a bank-wide self-heal recompute of chunk_index/total_chunks, reusing the
    ///     exact SQL <see cref="AiRaccoon.Infrastructure.Sync.SyncService" />'s merge uses. Heals rows
    ///     an older binary wrote without running the write-path recompute (docs/plans/2026-08-08-search-knn-perf.md §3.3).
    /// </summary>
    private static async Task MigrateToV3Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () =>
        {
            await connection.ExecuteAsync(
                new CommandDefinition(MemorySql.RecomputeChunkColumnsBankWide, cancellationToken: cancellationToken));
        }, cancellationToken);

    /// <summary>
    ///     Ladder step 4 (ADR-0018): adds promotion_queue.scorer_version. DEFAULT 0 on the column
    ///     covers a fresh bank; existing rows backfill to 0 by SQLite's own ADD COLUMN default —
    ///     deliberately, since none of them were ever scored by a versioned scorer.
    /// </summary>
    private static async Task MigrateToV4Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var columns = (await connection.QueryAsync<string>(
            new CommandDefinition(
                "SELECT name FROM pragma_table_info('promotion_queue')",
                cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
        if (!columns.Contains("scorer_version"))
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "ALTER TABLE promotion_queue ADD COLUMN scorer_version INTEGER NOT NULL DEFAULT 0",
                    cancellationToken: cancellationToken));
        }
    }

    /// <summary>
    ///     Ladder step 5 (memory source normalization): creates memory_source table, adds source_id
    ///     FK column to entries, backfills from existing source_file/section, and rebuilds FTS.
    /// </summary>
    private static async Task MigrateToV5Async(SqliteConnection connection, CancellationToken cancellationToken) =>
        await connection.InWriteTransactionAsync(async () =>
        {
            // 1. Create memory_source table (idempotent via IF NOT EXISTS in Ddl, but the
            //    migration needs it before the backfill so we ensure it here too).
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    CREATE TABLE IF NOT EXISTS memory_source (
                        id            INTEGER PRIMARY KEY,
                        source_type   TEXT NOT NULL CHECK(source_type IN ('file','transcript','manual')),
                        source_locator TEXT NOT NULL,
                        section       TEXT NULL,
                        heading_path  TEXT NULL
                    );

                    CREATE UNIQUE INDEX IF NOT EXISTS uq_memory_source
                        ON memory_source(source_type, source_locator, COALESCE(section, ''));
                    """,
                    cancellationToken: cancellationToken));

            // 2. Populate from existing entries (deduplicated by the unique constraint).
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT OR IGNORE INTO memory_source (source_type, source_locator, section)
                    SELECT
                        CASE
                            WHEN source_file LIKE 'hermes/%' OR source_file LIKE '%/hermes/%' THEN 'transcript'
                            WHEN source_file IS NULL OR source_file = '' THEN 'manual'
                            ELSE 'file'
                        END,
                        COALESCE(source_file, ''),
                        section
                    FROM entries
                    WHERE source_file IS NOT NULL OR section IS NOT NULL;

                    INSERT OR IGNORE INTO memory_source (source_type, source_locator, section)
                    VALUES ('manual', '', NULL);
                    """,
                    cancellationToken: cancellationToken));

            // 3. Add source_id column to entries.
            var columns = (await connection.QueryAsync<string>(
                new CommandDefinition(
                    "SELECT name FROM pragma_table_info('entries')",
                    cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
            if (!columns.Contains("source_id"))
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "ALTER TABLE entries ADD COLUMN source_id INTEGER NULL",
                        cancellationToken: cancellationToken));
            }

            // 4. Backfill source_id.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE entries
                    SET source_id = (
                        SELECT ms.id FROM memory_source ms
                        WHERE ms.source_locator = COALESCE(entries.source_file, '')
                          AND ms.section IS entries.section
                          AND ms.source_type = CASE
                              WHEN entries.source_file LIKE 'hermes/%' OR entries.source_file LIKE '%/hermes/%' THEN 'transcript'
                              WHEN entries.source_file IS NULL OR entries.source_file = '' THEN 'manual'
                              ELSE 'file'
                          END
                    );
                    """,
                    cancellationToken: cancellationToken));

            // 5. Verify no NULL source_id remains.
            var nullCount = await connection.ExecuteScalarAsync<long>(
                new CommandDefinition(
                    "SELECT count(*) FROM entries WHERE source_id IS NULL",
                    cancellationToken: cancellationToken));
            if (nullCount > 0)
            {
                throw new InvalidOperationException(
                    $"MigrateToV5Async: {nullCount} entries still have NULL source_id after backfill");
            }

            // 6. Create source_id index.
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "CREATE INDEX IF NOT EXISTS idx_entries_source_id ON entries(source_id)",
                    cancellationToken: cancellationToken));

            // 7. Rebuild FTS (same pattern as MigrateToV1Async).
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    DROP TRIGGER IF EXISTS entries_fts_ai;
                    DROP TRIGGER IF EXISTS entries_fts_ad;
                    DROP TRIGGER IF EXISTS entries_fts_au;
                    DROP TABLE IF EXISTS entries_fts;

                    CREATE VIRTUAL TABLE entries_fts USING fts5(
                        value, source_file, section, content='entries', content_rowid='id'
                    );

                    CREATE TRIGGER entries_fts_ai AFTER INSERT ON entries BEGIN
                        INSERT INTO entries_fts(rowid, value, source_file, section)
                        VALUES (new.id, new.value, new.source_file, new.section);
                    END;

                    CREATE TRIGGER entries_fts_ad AFTER DELETE ON entries BEGIN
                        INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                        VALUES ('delete', old.id, old.value, old.source_file, old.section);
                    END;

                    CREATE TRIGGER entries_fts_au AFTER UPDATE OF value, source_file, section ON entries BEGIN
                        INSERT INTO entries_fts(entries_fts, rowid, value, source_file, section)
                        VALUES ('delete', old.id, old.value, old.source_file, old.section);
                        INSERT INTO entries_fts(rowid, value, source_file, section)
                        VALUES (new.id, new.value, new.source_file, new.section);
                    END;

                    INSERT INTO entries_fts(rowid, value, source_file, section)
                    SELECT id, value, source_file, section FROM entries;
                    """,
                    cancellationToken: cancellationToken));
        }, cancellationToken);

    /// <summary>Drops and recreates one memory vec0 table, repopulating it from <paramref name="sourceColumn" /> of entries.</summary>
    private static Task RebuildVecTableAsync(SqliteConnection connection, string table, int dimension,
        string sourceColumn, string wherePredicate, CancellationToken cancellationToken) =>
        RebuildVecTableAsync(connection, table, dimension, "entries", MemorySql.ContextKeyExpression(""), sourceColumn,
            wherePredicate, cancellationToken);

    /// <summary>Drops and recreates one vec0 table in the <see cref="VecTableDdl" /> shape, repopulating it from <paramref name="sourceTable" />.</summary>
    private static async Task RebuildVecTableAsync(SqliteConnection connection, string table, int dimension,
        string sourceTable, string ctxExpression, string sourceColumn, string wherePredicate,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(
            new CommandDefinition($"DROP TABLE IF EXISTS {table}", cancellationToken: cancellationToken));
        await connection.ExecuteAsync(
            new CommandDefinition(VecTableDdl(table, dimension), cancellationToken: cancellationToken));
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""
                 INSERT INTO {table}(rowid, ctx, embedding)
                 SELECT id, {ctxExpression}, {sourceColumn} FROM {sourceTable} WHERE {wherePredicate}
                 """,
                cancellationToken: cancellationToken));
    }

    /// <summary>
    ///     Drops and recreates one MEMORY vec0 table in the <see cref="TypedVecTableDdl" /> shape,
    ///     repopulating it from the source rows' own kind. The kind is the row's
    ///     <c>entry_type</c> column: the same column the row is filtered by, so a vector never lands
    ///     in a partition its row is not in.
    /// </summary>
    private static async Task RebuildTypedVecTableAsync(SqliteConnection connection, string table, int dimension,
        string sourceTable, string ctxExpression, string sourceColumn, string wherePredicate,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(
            new CommandDefinition($"DROP TABLE IF EXISTS {table}", cancellationToken: cancellationToken));
        await connection.ExecuteAsync(
            new CommandDefinition(TypedVecTableDdl(table, dimension), cancellationToken: cancellationToken));
        await connection.ExecuteAsync(
            new CommandDefinition(
                $"""
                 INSERT INTO {table}(rowid, ctx, type, embedding)
                 SELECT id, {ctxExpression}, entry_type, {sourceColumn} FROM {sourceTable} WHERE {wherePredicate}
                 """,
                cancellationToken: cancellationToken));
    }

    /// <summary>The one runtime DDL for a vec0 table: `ctx` partitions the chunks, cosine is explicit (ADR-0133).</summary>
    internal static string VecTableDdl(string table, int dimension) => $"CREATE VIRTUAL TABLE {table} USING vec0(ctx TEXT partition key, embedding float[{dimension}] distance_metric=cosine)";

    /// <summary>
    ///     The typed runtime DDL for a MEMORY vec0 table (ADR-0141): a second partition key for the
    ///     row's declared kind, so a typed query restricts before the KNN truncation rather than
    ///     after it. The code corpus keeps the untyped shape — a code chunk is not a row of
    ///     <c>entries</c> and carries no row kind.
    /// </summary>
    internal static string TypedVecTableDdl(string table, int dimension) =>
        $"CREATE VIRTUAL TABLE {table} USING vec0(ctx TEXT partition key, type TEXT partition key, embedding float[{dimension}] distance_metric=cosine)";

    /// <summary>Reads the embedding dimension a vec0 table was declared with, falling back to 384 when the table (or a recognizable declaration) is absent.</summary>
    private static async Task<int> ReadVecDimensionAsync(SqliteConnection connection, string table,
        CancellationToken cancellationToken)
    {
        var sql = await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = @table",
                new { table }, cancellationToken: cancellationToken));
        if (sql is null)
        {
            return DefaultEmbeddingDimension;
        }

        var match = VecDimensionPattern.Match(sql);
        return match.Success
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : DefaultEmbeddingDimension;
    }

    /// <summary>
    ///     One vec table the v19 step rebuilds: which table, the columns it copies, and the
    ///     dimension read from it. The dimension is read from the table itself, so a spec carries
    ///     it unset until the read fills it; only a read spec reaches the rebuild.
    /// </summary>
    private sealed record VecRebuild(string Table, string Source, string Ctx, string Column, string Where, int Dimension = 0);

    private sealed record PragmaColumnRow(string Name, string Type, long NotNull, long Pk);

    private sealed record TriggerRow(string Name, string? Sql);

    private sealed record VecGuardRow(string Kind, string Name, string? Detail);

    private sealed record TombstoneRow(string ProjectId, string Hash, string Scope, long DeletedAt);

    private sealed record WatchRow(string ProjectId, string Path, long CreatedAt);

    private readonly record struct ProjectPrune(string ProjectId, PrunedWatch Pruned);

    /// <summary>
    ///     One project's watch-overlap resolution failed on this bank open and was skipped —
    ///     its watches are left untouched rather than risk failing the whole bank open (S8).
    /// </summary>
    internal sealed record WatchOverlapPruneWarning(string ProjectId, string Reason);

    /// <summary>
    ///     The unconditional no-overlapping-watches prune step's outcome for one bank open, plus
    ///     (F34) the count of scope-less/workspace-less <c>entries</c> rows the v17 ladder step
    ///     deleted on THIS open — zero on every open that does not run that one-time step.
    /// </summary>
    internal sealed record WatchOverlapPruneResult(
        IReadOnlyList<PrunedWatch> Pruned,
        IReadOnlyList<WatchOverlapPruneWarning> Warnings,
        long ScopelessEntriesRemoved = 0);
}
