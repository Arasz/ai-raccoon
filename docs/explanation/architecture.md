# AiRaccoon architecture

How the native .NET memory store works: the single-file SQLite schema, data flows,
search pipeline, sync cycle, workspace lifecycle, access control, and the algorithms
that power them. For the *why* behind the design decisions, see
[agent-memory-architecture.md](agent-memory-architecture.md). For the mechanical
contract (tool names, parameters, env vars), see
[`docs/reference/agent-memory-server.md`](../reference/agent-memory-server.md).

## Data model

Since 2.1.0, `entries.entry_type` stores one kind, while `SearchQuery.EntryTypes` is the query's
flag set. `search_quality.kind_mask` stores that set beside the historical corpus `kind`.
Historical `memory` selections map to Memory plus File, rather than Memory alone. A query that
asks for both Memory and File omits the type predicate on the memory corpus, whether or not it
also asks for Code; a narrower query excludes undeclared and unknown rows.


All tables live in a single `memory.db` file — no external extensions, no meta
database, no provisioning. The schema is idempotent (IF NOT EXISTS on every DDL
statement) and safe to run on every bank open.

```mermaid
erDiagram
    workspaces {
        TEXT id PK
        TEXT project_id
        TEXT agent_id
        TEXT name
        TEXT status
        INTEGER created_at
        INTEGER closed_at
    }

    entries {
        INTEGER id PK
        TEXT hash
        TEXT path
        TEXT value
        TEXT source_file
        TEXT section
        TEXT scope
        TEXT project_id
        TEXT context_label
        TEXT workspace_id FK
        TEXT agent_id
        INTEGER created_at
        INTEGER updated_at
        INTEGER access_count
        INTEGER last_accessed_at
        REAL rating
        INTEGER ttl_days
        TEXT embed_state
        BLOB embedding
        TEXT heading_path
        BLOB structure_embedding
        INTEGER source_id FK
    }

    memory_source {
        INTEGER id PK
        TEXT source_type
        TEXT source_locator
        TEXT section
        TEXT heading_path
    }

    settings {
        TEXT key PK
        TEXT value
    }

    sync_meta {
        TEXT key PK
        TEXT value
    }

    sync_tombstones {
        TEXT hash
        TEXT scope
        INTEGER deleted_at
    }

    metrics {
        INTEGER id PK
        TEXT name
        TEXT kind
        REAL value
        TEXT unit
        TEXT project_id
        TEXT query_hash
        TEXT correlation_id
        TEXT tags
        INTEGER recorded_at
    }

    search_quality {
        INTEGER id PK
        TEXT correlation_id
        TEXT query
        TEXT scope
        TEXT project_id
        TEXT session_id
        TEXT kind
        INTEGER result_count
        TEXT top_source_files
        TEXT result_features
        INTEGER follow_through_count
        TEXT follow_through_files
        INTEGER usefulness_grade
        TEXT grade_note
        INTEGER created_at
    }

    code_entries {
        INTEGER id PK
        TEXT hash
        TEXT path
        TEXT value
        TEXT source_file
        INTEGER line_start
        INTEGER line_end
        TEXT project_id
        INTEGER created_at
        INTEGER updated_at
        TEXT embed_state
        BLOB embedding
        INTEGER chunk_index
        INTEGER total_chunks
    }

    workspaces ||--o{ entries : "workspace_id"
    memory_source ||--o{ entries : "source_id"
```

`metrics` carries no foreign key — `project_id`/`query_hash`/`correlation_id` are loose string
references (the last two join back to `search_quality` by value, not by constraint), consistent
with the rest of this table's "universal row" design (see
[Performance metrics](#performance-metrics) below).

### Context partitioning

The `scope` + `project_id` + `context_label` + `workspace_id` columns partition
entries into five logical contexts:

| Context | scope | workspace_id | Synced | Swept |
|---|---|---|---|---|
| `shared` | `'shared'` | NULL | yes | exempt |
| `project:<id>` | `'project'` | NULL | yes | yes |
| `workspace:<id>` | NULL | set | never | no |
| `custom` (e.g. `docs:api`) | `'custom'` | NULL | yes | project sweep only |

The CHECK constraint `(workspace_id IS NULL AND scope IN ('shared','project','custom'))
OR (workspace_id IS NOT NULL AND scope IS NULL)` enforces the mutual exclusion at
the schema level.

### Propose tier (`promotion_queue`)

Candidates waiting for promotion review live in their own table, deliberately outside
`entries`: they are not searchable, not counted by `get_store_statistics`, and never swept.
`UNIQUE(project_id, hash)` makes re-propose an upsert (first `created_at` survives);
`idx_promotion_queue_project` / `idx_promotion_queue_score` serve the review order
(score DESC, created_at ASC) and the per-project eviction query (lowest score, oldest
first). Capacity is enforced by `PromotionQueueService` against the
`extract.queue-capacity.global` setting (default 1000) with `UniformCountEvictionPolicy`
— the biggest occupier loses its weakest row (docs/adr/0007).

Two invariants (docs/adr/0026) keep the queue honest: the upsert refuses rows whose hash
was discarded (`promotion_discards`) or whose exact value is already in the shared tier,
and every propose/promote pass starts by pruning such residue. Discards are the agent's
permanent, per-project "no" — never synced, never swept, written only by the
`delete_memory_from_ranking` path (promote claims and evictions never write them).

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:146-172`

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:21-119`

### Indexes and virtual tables

- `entries_fts` — FTS5 external-content index over `entries(value, source_file, section)`
  with triggers for INSERT, DELETE, and UPDATE of the indexed columns. Searches rank with
  `bm25(entries_fts, 1.0, 8.0, 16.0)`: a source-path match (ADR-0070) carries 8× and a
  section match (decision) 16× the signal of a body-text match (ADR 0003, plan C §3
  Wave 2c). Queries shaped like a source path
  (`docs/adr/0011-frontend-chassis-stack.md#decision`) match the source/section columns
  with AND semantics, so the exact chunk ranks first.
- `vec_entries` — vec0 virtual table (dimension 384, matching the bundled
  granite-embedding-small-english-r2 engine, ADR-0108) for semantic search. Triggers sync it
  with `embed_state` changes. Both memory vector tables partition by context and stored entry
  kind (`memory`, `file`, or `none`); typed KNN restricts these partitions before truncation.
  See [ADR-0141](../adr/0141-typed-vector-partitions.md).
- `vec_structure` — vec0 virtual table over heading-path embeddings (rowid = entry
  id). Populated by `EntryEmbedder` at the embed transition — it derives the
  heading path per chunk and embeds distinct non-empty paths once per batch —
  with a healing pass that backfills banks embedded before the writer existed;
  insert, delete, and pending-clear triggers keep it in sync. Banks without
  structure vectors degrade to content-only fusion (docs/adr/0004).
- `idx_entries_scope_project` — the primary lookup path for context-filtered queries.
- `idx_entries_hash` — content dedup and per-hash lookups.
- `idx_entries_workspace` — workspace-scoped queries.
- `idx_entries_embed_state` — pending-embed queue scans.

Legacy banks (no `source_file`/`section` columns, single-column FTS) are migrated on
open: the columns are added and `entries_fts` is dropped, recreated in the three-column
shape, and repopulated from `entries` (ADR 0003). V5 banks additionally carry a
`memory_source` table (canonical source identity: type, locator, section, heading path)
with a `source_id` FK on entries; `source_file`/`section` remain on entries as
denormalized FTS-backing columns (see `docs/work/records/indexed/2026-08-11-memory-source-normalization-plan.md`).

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:59-117`

### Code corpus

A second, code-only corpus lives in the same `memory.db` file, added additively in the
digest-gated DDL block (no `CurrentVersion` bump — the metrics-table precedent above):

- `code_entries` — one row per code chunk: `hash`/`path`/`value`/`source_file` mirror
  `entries`; `line_start`/`line_end` (1-based, inclusive) replace `section`/`heading_path`,
  since code has no structure modality. `uq_code_chunk UNIQUE(project_id, path, hash)` is the
  dedup bucket; `idx_code_entries_project`, `idx_code_entries_hash`, and
  `idx_code_entries_embed_state` mirror the `entries` indexes. There is no separate
  `idx_code_entries_path(project_id, path)`: it was a redundant left-prefix of `uq_code_chunk`
  (the planner already picks `uq_code_chunk` for the per-project-path delete legs), so it was
  dropped rather than kept as dead weight on every insert.
  `project_id` is `NOT NULL` — code has no shared/workspace/custom context, so there is no
  `scope`/`context_label`/`workspace_id`/`agent_id` column, and no
  `rating`/`ttl_days`/`access_count` (no degradation: a code row is a re-derivable cache, not
  curated knowledge).
- `code_fts` — FTS5 external-content index over `code_entries(value, source_file)`, with the
  same insert/delete/update trigger family as `entries_fts`.
- `vec_code` — vec0 virtual table, `float[768]` by default (a legacy placeholder dimension
  from before ADR-0108, distinct from `vec_entries`' 384; reconciled to whatever dimension the
  activated engine declares, vec-code-unfix-dim) with `ctx = project_id` directly (no
  `ContextKeyExpression` branching, since code is project-scoped only). `embed_state` UPDATE
  triggers keep it in sync with `code_entries`, mirroring `vec_entries`. Since ADR-0108,
  `racmem model code set default` activates the same bundled granite-embedding-small-english-r2
  engine memory uses (384 dims, nothing downloaded); `model code set local <dir>` still accepts
  any other manifest model and dimension.

**Lifecycle exclusions** (deliberate, not oversights): the code corpus never syncs (a pushed
snapshot `DROP`s `code_entries`/`code_fts`/`vec_code` rather than stripping rows), never
sweeps, carries no TTL, and never promotes to the shared tier. Losing it costs a re-ingest
from disk, not knowledge — the opposite of `entries`.

**Its own embedding engine and drain, deliberately simpler than the memory engine's:**
`racmem model code set default` (the bundled engine, nothing downloaded) or
`model code set local <dir>` writes `embedding.codeModel`/`embedding.codeEngine`
and marks every currently-embedded code row `pending`, in one transaction — the
`vec_code_pending` trigger empties `vec_code` at that same commit, so there is no
stale-vector window. Unlike a memory engine change, this does **not** go through the
`model_migration` outbox: that mechanism is single-row, its relay hard-codes the memory
query, and its `ToolGate` closes every tool for the migration's duration — none of which
fits a second, independent corpus. Instead, a standing `code-reindex` maintenance job (same
on-demand shape as `PendingEmbedJob`: `HasWorkAsync` reads `code_entries.embed_state`
directly, so a bank with no code engine configured is never "due") signals the embed topic's
single consumer (`EmbedDrainService`, ADR-0091) rather than draining inline itself; each
signal drains up to `maintenance.embed-rows-per-run.global` pending rows (default 128, range
64–4096) — no relay wait, no gate, memory tools stay fully available the whole time. A re-ingested
code file also prunes `code_entries` rows its new chunk set no longer covers (#481). While rows
drain, `entryType=code` search naturally degrades to FTS5-only for them (`code_fts` is populated at
ingest time, independent of `embed_state`).

> **Evidence:** `docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md` §3.1/§3.2/§3.3/§3.8,
> `src/AiRaccoon.Infrastructure/Maintenance/CodeReindexJob.cs`,
> `src/AiRaccoon.Infrastructure/Embedding/EmbedDrainService.cs`

#### How the rows-per-run moves performance and memory

`maintenance.embed-rows-per-run.global` is a **pass-size** knob, not a throughput knob
(ADR-0136). One pass = one signal: read the setting, open the bank, `SELECT … LIMIT
<rows-per-run>` over the pending rows, **materialise the whole result as one list**,
sub-batch it at 32 (one transaction per sub-batch, one ONNX session call per row), then
re-signal itself if it drained a full budget.

| rows-per-run | passes for a 4 914-row backlog | transactions per pass (÷32) | managed memory held at once (memory corpus) |
|---|---|---|---|
| 64 (floor) | 77 | 2 | ~0.3 MB |
| **128 (default)** | **39** | **4** | **~0.6 MB** |
| 512 | 10 | 16 | ~2.4 MB |
| 4096 (ceiling) | 2 | 128 | ~19 MB |

The per-row figures are measured from the live bank (25 190 `entries` rows, mean 2 325.6 UTF-8
bytes each; .NET strings are UTF-16, so ~4 673 B per materialised row). What the value does
**not** change: the per-row embedding cost, the native ONNX peak (the session shape is one
padded row, not N), and the transaction scope per row. Raising it buys fewer passes — less
per-pass overhead, less waiting on the 15 s poll — at the price of a proportionally larger
resident set; lowering it towards the floor buys a smaller resident set at the price of more
passes. The throughput curve is flat between them, because the row is the unit of work.

### Schema versioning

`MemorySchema.EnsureAsync` reads `PRAGMA user_version` before the DDL runs and walks an
ordered ladder (`MigrateToV1Async` … `MigrateToV17Async`) up to `CurrentVersion` (currently
**17**) on every read-write open (ADR 0011). A fresh bank is stamped at the current version
directly and never walks the ladder; a stamped bank at the current version skips it entirely.

**The DDL block is gated on a digest of itself** (ADR-0075). `PRAGMA application_id` holds the
first 32 bits of `SHA-256(Ddl)`, stamped only *after* the block completes. When it matches, the
whole block is skipped: an open on an existing bank executes **4 statements instead of 42**. The
digest is derived from the same string the block runs, so it cannot drift — a `Ddl` edit changes
it and forces the rerun, which is why additive DDL still reaches existing banks with no version
bump (ADR-0026).

Two repairs deliberately stay *outside* the digest gate and run on every open: the ingest-scope
key migration, and the promotion-queue trigger's scope guard (ADR-0023). Both are data-shaped
rather than DDL-shaped, so no digest of the DDL text would ever notice they were needed.

The ladder only ever moves a bank forward. If the stored version is *ahead of* the
binary's own `CurrentVersion` — an older binary opening a bank a newer one already
migrated — `EnsureAsync` refuses the open with `UnsupportedSchemaVersionException` rather
than silently no-oping past the check, which is what let issue #200 write stale-shaped
rows into a newer bank undetected. The fix is updating the binary; there is no downgrade
path (ADR 0019).

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:220-240` (`CurrentVersion`,
> the forward-version guard)

### Connection opens

Normal bank opens are pooled. Two rekey paths open with `Pooling = false`:
`LegacyKeyOpensHealthyBankAsync` (the legacy-key probe) and `OpenRekeyConnectionAsync`.
`OpenWithPragmasAsync` disposes the connection when any pragma after the open fails, so a failed
open hands its native connection back to the pool at once. Before 1.58.1 every pooled checkout
was also serialized, because Microsoft.Data.Sqlite 10.0.12 could lend one native connection to two
racing opens (ADR-0131). The pinned 10.0.13 carries the upstream fix, dotnet/efcore#39012.

`OpenWithPragmasAsync` owns the connection until it returns. If the open or any of its PRAGMAs
throws, it disposes the connection before rethrowing, so a failed open never leaves a live
connection for the pool's leak recovery to collect.

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/SqliteConnectionFactory.cs`
> (`OpenPooledAsync`, `OpenWithPragmasAsync`), `tests/AiRaccoon.Tests/Unit/Sqlite/PooledOpenTests.cs`

## Write path

```mermaid
sequenceDiagram
    participant C as MCP Client
    participant M as MemoryTools
    participant S as SqliteMemoryStore
    participant H as ContentHash
    participant K as MarkdownChunker
    participant E as EmbeddingService
    participant D as SQLite (memory.db)

    C->>M: add_memory(projectId, content)
    M->>S: WriteAsync(request)
    S->>S: Resolve context (project/shared/workspace/custom)
    S->>H: Of(path, value) -> SHA-256 hash
    S->>D: SELECT committed rows by value (global dedup)
    alt existing row found
        D-->>S: existing entry
        S-->>M: return existing entry
    else new row
        S->>D: INSERT entry (embed_state='pending')
        S->>D: SELECT entry by bucket key (path+hash)
        Note right of S: not last_insert_rowid — a concurrent same-bucket<br/>insert may have won (ON CONFLICT DO NOTHING)
        D-->>S: inserted row
        S->>D: SELECT embedding settings
        alt engine configured
            S->>E: Generate embedding
            E-->>S: float[384]
            S->>D: UPDATE embed_state='embedded', embedding=blob
        else no engine
            Note right of S: stays pending — embed later
        end
        S-->>M: return new entry
    end
```

For file ingestion (`ingest_file`, `ingest_directory`), `SqliteMemoryStore`
opens the bank once for the whole call and hands the open connection to `FileIngestor`
(`src/AiRaccoon.Infrastructure/Ingestion/FileIngestor.cs`, extracted from the store in WI-8/PR
#161) — the compiler enforces one bank-open per ingest. `FileIngestor` first checks the path
against the project's declared ingest scope (`ingest.scope.<project>`, falling back to
`ingest.scope.global`) and refuses with `PathOutsideScopeException` when it falls outside — the
same rule and primitive `add_watch` uses. An unscoped project refuses every ingest. Past
the scope check, a memory-indexable file (`.md`/`.markdown`/`.txt`/`.json`/`.ipynb`) is split into
**token-aware chunks** before hashing and insertion; a recognized code extension (`.cs`, `.py`,
`.ts`, `.go`, `.rs`, … — the v1 list, `CodeExtensions`) routes instead to `CodeIngestor` and the
code corpus (`code_entries`) — memory extensions always win on overlap, so a `.md` file inside a
code directory still lands in `entries`. A hidden or ignored file is skipped silently. A file
neither pipeline claims, a binary file, or a claimed file that yields no chunks is skipped with a
`SkipReason` (`unsupported-type`, `binary`, `unparseable`): it is never fingerprinted, so it is
retried on the next catch-up, and the watcher lists it in `get_watch_status` and
`racmem watch status`. Every new memory or code chunk lands `embed_state = 'pending'` — no chunk is
embedded inline as part of ingest, whether or not an engine is configured (`FileIngestor` does
not hold an embedder reference at all). The caller enqueues the corpus's `EmbedDrainRequest` on
the shared embed topic once it is safe to (after any wrapping transaction commits), and
`EmbedDrainService`'s single background reader drains it (ADR-0076's outbox, ADR-0091's pump). A
write is searchable via FTS5 immediately; the vector modality follows once that drain pass runs
— no extension-host hook sits on this path either (that pipeline was removed entirely, ADR-0016).
`embed_deferred_entries` remains the operator-initiated direct drain for whatever a passive poll
has not yet reached. The chunker uses the o200k_base tokenizer with code-fence-aware splitting
and an overlay window for context continuity between chunks.

**Chunk bounds** are clamped to the configured embedding engine's maximum input
tokens: 1022 content tokens for the bundled granite-embedding-small-english-r2 engine, via
the bundled manifest's `chunkTokens` (ADR-0125; 254 until 1.54.0, ADR-0108), 8191 for
OpenAI-compatible models. An unconfigured bank resolves to the same bundled default: 1022
tokens per chunk with a 48-token overlay (unchanged).

A line longer than the budget is split at the last whitespace inside it, else at the last
keyword-term boundary (a character outside letters, digits and `_`), so every search term stays
whole in one chunk. Only a term longer than the whole budget is hard-cut, and the keyword leg
matches a query term longer than 64 characters by its first 64 as an FTS5 prefix query, which
the row holding the term's start always contains (ADR-0120).

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/SqliteMemoryStore.cs:36-113`
> (`add_memory`), `src/AiRaccoon.Infrastructure/Ingestion/FileIngestor.cs:27-61`
> (ingest entry points, single open), `src/AiRaccoon.Infrastructure/Ingestion/FileIngestor.cs:175-191`
> (scope check), `src/AiRaccoon.Infrastructure/Ingestion/FileIngestor.cs:64-144`
> (chunk insertion), `src/AiRaccoon.Infrastructure/Embedding/EntryEmbedder.cs:53-69`
> (per-chunk embed), `src/AiRaccoon.Core/Memory/ContentHash.cs:12-23`
> (hashing), `src/AiRaccoon.Core/Chunking/MarkdownChunker.cs:19-55`
> (splitting), `src/AiRaccoon.Infrastructure/Chunking/O200kTokenizer.cs:6-11`
> (tokenizer)

## Query flow

```mermaid
sequenceDiagram
    participant C as MCP Client
    participant M as MemoryTools
    participant S as SqliteMemoryStore
    participant E as EmbeddingService
    participant F as FTS5
    participant V as vec0
    participant R as ReciprocalRankFusion
    participant D as SQLite

    C->>M: query(projectId, query, scope, workspaceId)
    M->>S: SearchAsync(query)
    S->>D: Read embedding settings
    alt engine configured
        S->>E: Embed query -> float[384]
        E-->>S: query vector
    else no engine
        Note right of S: vector modality absent
    end
    Note right of S: For each context in scope
    loop per context (shared, project, workspace)
        S->>D: Pending-count filter
        S->>F: FTS5 search (keyword modality)
        F-->>S: ranked list (snippet)
        opt query vector available
            S->>V: vec0 KNN search (semantic modality)
            V-->>S: ranked list (distance)
        end
        S->>R: Fuse(ftsList, vectorList, k, weights)
        R-->>S: per-context fused results
    end
    S->>S: SearchResultMerger.Merge(batches)
    S->>D: Bump access_count, rating (per hash)
    S-->>M: merged results (sorted by ranking)
    M-->>C: SearchResultList
```

### Hybrid fusion

The search pipeline runs **one query per in-scope context** (`shared`,
`project:<id>`, and optionally `workspace:<id>`). Within each context, two
modalities produce ranked lists:

1. **FTS5 (keyword):** the normalized query expression is matched against the
   `entries_fts` external-content index. Results carry a snippet from
   `snippet()`. If the FTS5 tokenizer rejects a pathological query, the
   keyword modality silently returns an empty list — search degrades, never
   crashes.

2. **vec0 (semantic, dual-vector):** when an embedding engine is configured, the
   query is embedded and KNN search runs against both `vec_entries` (content)
   and `vec_structure` (heading path). The two lists are fused with a fixed
   alpha (Wave 6, docs/adr/0004):
   `score = alpha × sim(q, content) + (1 − alpha) × sim(q, structure)`.
   Chunks without a heading path contribute zero structure similarity. Alpha
   defaults to 0.5 and is configurable per bank via the
   `retrieval.structureAlpha` setting; without an engine, the modality is
   simply absent, and without structure vectors the fusion degrades to
   content-only ordering.

**Per-modality candidate window:** `K = max(limit × 3, 100)` — this prevents
overlap candidates ranked beyond the caller's limit (e.g. rank 30 when
`limit=10`) from being starved out of the fusion.

Each context's two lists are fused with **Reciprocal Rank Fusion (RRF)**:
`score = Σ weight / (k + rank)`, then normalized to the max so the top result
is 1.0. The per-context batches are then merged with a second RRF pass at
uniform weight, and `minRelativeScore` + `limit` are applied.

### Search result identity

Every result carries `SourceFile` (the original relative path, e.g.
`docs/adr/0011-frontend-chassis-stack.md`), `ChunkIndex` (0-based position within the
source), and `TotalChunks` — persisted columns on `entries`, recomputed at the write
paths that can change a source-file group's membership (ingest, write, share/promote,
delete, sync merge) rather than per query
(docs/plans/2026-08-08-search-knn-perf.md §3.3). Rows without a source report `-1`/`0`
— `-1` is the "document position unknown" sentinel, never a guess
(`ChunkIndexRepair`, GH #371; `SourceAffinityRanker` guards `ChunkIndex < 0` so an
unknown-position row never reads as adjacent to chunk 0). This supersedes ADR-0003's
`0`/`0`, which held when chunk identity was a per-query window function.

`query` also accepts `contextLabel`: when set, the project scope additionally
searches the project's `scope='custom'` rows under that label (plan C §3 Wave 2e).

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/SqliteMemoryStore.cs:115-217`
> (search), `src/AiRaccoon.Infrastructure/Sqlite/SqliteMemoryStore.cs:695-730`
> (dual-vector fusion), `src/AiRaccoon.Infrastructure/Embedding/StructureFusion.cs:1-50`
> (fusion math), `src/AiRaccoon.Infrastructure/Sqlite/ReciprocalRankFusion.cs:14-59`
> (RRF), `src/AiRaccoon.Infrastructure/Sqlite/SearchResultMerger.cs:12-24`
> (merger), `src/AiRaccoon.Infrastructure/Sqlite/SearchContexts.cs:9-29`
> (context resolution)

## Performance metrics

AiRaccoon measures itself: every tool call and every `query` phase (`search.open`, `search.embed`, `search.fts`, `search.vector`, `search.fusion`, `search.affinity`, `search.adjustment`, `search.snippets`, `search.bump`) plus measured `search.total` is recorded off the hot path into the `metrics` table
above, and read back through the `get_engine_statistics` tool — without an OTLP collector. See
[Monitor and export server telemetry](../how-to/monitor-and-export-telemetry.md) for the
unchanged Meter/OTLP path and
[Read back performance metrics](../how-to/read-performance-metrics.md) for using this one.

```mermaid
flowchart LR
    subgraph HotPath["Hot path — never blocks, never writes to the bank"]
        Tool["MCP tool call"] --> Activity["ToolExecutionActivity<br/>(one row per call)"]
        Search["SqliteMemoryStore.SearchAsync<br/>(SearchTimings: open/embed/fts/vector/fusion/<br/>affinity/adjustment/snippets/bump + total)"] --> MT["MemoryTools<br/>(tags correlation id)"]
    end
    Activity --> Recorder["MetricsRecorder"]
    MT --> Recorder
    Recorder -->|"TryEnqueue<br/>(drop + count past capacity)"| Buffer["MeasurementBuffer<br/>capped, default 100 000"]
    Buffer -->|"DrainAll, fixed interval<br/>default 30s"| Flusher["MetricsFlusher<br/>(BackgroundService)"]
    Flusher -->|batch INSERT| Metrics[("metrics table")]
    Flusher -.->|"self-metrics (flush duration,<br/>batch size, drop count) —<br/>written directly, never enqueued"| Metrics
    Reaper["MetricsRetentionJob<br/>(BankMaintenanceHostedService, every 2h)"] -->|"DELETE past<br/>the retention window"| Metrics
    Metrics --> ReportSvc["MetricsReportService<br/>(window/bucket aggregation)"]
    ReportSvc --> PerfTool["get_engine_statistics"]
```

**Recording is best-effort and never on the caller's thread.** `MetricsRecorder.Record` swallows
every exception a full or misbehaving buffer can throw, so a metrics failure never fails the
search or tool call it is measuring. `MeasurementBuffer` is a thin adapter over `EventPump<Measurement>`
(ADR-0091), the bounded-`Channel`-based pump every topic now shares — a slot is still reserved with
`Interlocked.Increment` before enqueueing, so concurrent writers cannot overrun the cap; past it, the
measurement is dropped and `DroppedCount` counts it, the same drop-and-count contract
[ADR-0074](../adr/0074-a-capped-buffer-satisfies-the-channel-rule-and-reshapes-g4.md)'s original
capped-`ConcurrentQueue` design shipped, carried over byte-for-byte onto the shared pump (ADR-0091).
`MetricsFlusher` drains the buffer on a fixed interval and
batch-inserts it, then writes its own flush duration, batch size and cumulative drop count
*directly* to the store — bypassing the buffer, so the writer measuring itself cannot recurse
into itself. See ADR-0074 for why the original design replaced a channel and what that forced on the "no bank write during a
search" gate.

**`MetricsRetentionJob`** is one entry in the same job list `VacuumJob` and `ChunkBackfillJob`
run from (ADR-0070) — every 2 hours it deletes `metrics` rows older than
`metrics.retention-days.global` (default 28). Retention is best-effort: holding more than the
window is within contract, not a defect (docs/work/records/wip/specs/PerformanceMetrics.feature).

**`get_engine_statistics`** derives its series list from the server's own tool inventory
(`McpToolInventory.Names()`) plus `SearchTimings.SeriesNames` — the nine `search.*` phase names
(`SearchTimings.PhaseNames`) plus the measured `search.total` — never from
`SELECT DISTINCT name FROM metrics`, so a tool or phase nothing has called yet still appears, at
count zero, rather than being silently omitted (derive-or-delete-the-list). `search.total` is a
measured total, not a phase, and is deliberately excluded from `PhaseNames` so a caller that sums
the phase series cannot silently double-count it; the phases close against `search.total`, never
against `query`'s own reported duration — see
[ADR-0080](../adr/0080-the-phases-close-against-search-total-not-the-tool-total.md) for why a gate
against `query` cannot be built at all. The report is project-scoped only; the whole-bank
scope is deferred (D6, docs/plans/2026-08-15-performance-metrics-implementation.md §5).

The report also discovers `mcp.dispatch.delay_ms` and `mcp.request.duration_ms` by the `mcp.`
prefix. Dispatch delay uses a monotonic timestamp from the `/mcp` middleware to MCP tool filter
entry. Request duration is recorded after the middleware returns from the full endpoint pipeline.
The dispatch series uses the tool's project id. Request duration uses `__self_metrics__` because
the middleware does not own a project id. Traces retain the ASP.NET Core request span when tracing
is enabled.

**Buffer pressure moves with phase count, and the default answers it.** Search phase rows go from 6
to 10: each `query` call enqueues nine phase measurements (`search.adjustment` added, #483) plus
`search.total`. An HTTP search call also records tool duration, `mcp.dispatch.delay_ms`, and
`mcp.request.duration_ms`, for 13 rows in total.
Against `DefaultBufferCapacity` (100 000, `MetricsConfigKeys.cs:8`) and the default 30 s flush
(`DefaultFlushIntervalSeconds`, `MetricsConfigKeys.cs:15`), roughly 7,600 HTTP searches fit in one
flush window before the buffer starts dropping — the drop counter measured 25,092 lost rows against
the old 1,000 default, and at this size it is structurally zero. The leading pressure signal is now
`metrics.buffer.fill`, the queue's live fill at drain time, with `metrics.abandoned` counting rows
drained but never written (ADR-0156 (a)).

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:332-353` (schema, in `Ddl` so
> it reaches legacy banks), `src/AiRaccoon.Infrastructure/Metrics/MeasurementBuffer.cs`,
> `src/AiRaccoon.Infrastructure/Metrics/MetricsFlusher.cs`,
> `src/AiRaccoon.Infrastructure/Metrics/SqliteMetricsStore.cs`,
> `src/AiRaccoon.Infrastructure/Maintenance/MaintenanceJobs.cs` (`MetricsRetentionJob`),
> `src/AiRaccoon.Infrastructure/Metrics/MetricsReportService.cs`,
> `src/AiRaccoon/Tools/PerformanceTools.cs`, `src/AiRaccoon/Tools/McpToolInventory.cs`,
> `src/AiRaccoon.Core/Memory/SearchResults.cs` (`SearchTimings`)

## The log sink

`metrics` records how long a call took and nothing about whether it failed: its save-time tag
allowlist is exactly `{"phase"}`, so a failure reached only the OTel Meter or `quiet.log`, which
never rotates and cannot be queried. The log sink is the second half (ADR-0156): Warning and above
persist in the bank, with the exception and the settings state that produced them, and join
`metrics` on one key. See [Read back the bank's error log](../how-to/read-error-logs.md) for using
it.

```mermaid
flowchart LR
    subgraph App["Any caller — never blocks, never writes to the bank"]
        Logger["ILogger (any category)"] --> Provider["BankLogLoggerProvider<br/>(IsEnabled vs LogLevelFloor)"]
    end
    Provider -->|"TryEnqueue<br/>(drop + count past capacity)"| LogBuffer["LogBuffer<br/>EventPump, capped: default 2 048,<br/>ceiling 16 384"]
    LogBuffer -->|"DrainUpTo(2 000), every 30s,<br/>pass deadline 8s"| LogFlusher["LogFlusher<br/>(BackgroundService)"]
    Settings[("settings")] -->|"logs.minimum-level.global<br/>once per pass"| LogFlusher
    LogFlusher -->|"500-row chunks,<br/>one transaction each"| Entries[("log_entries")]
    LogFlusher -->|"write-once per settings hash"| Snapshots[("log_settings_snapshots")]
    LogFlusher -.->|"a lost pass: stderr +<br/>logs.dropped, never re-queued"| Stderr["stderr"]
    Reaper["LogRetentionJob<br/>(BankMaintenanceHostedService)"] -->|"roll up, then DELETE,<br/>one transaction"| Aggregates[("log_aggregates")]
    Entries -->|"14 days, or past the<br/>logs.max-rows ceiling"| Reaper
    CliDump["logs dump<br/>(read-only)"] -.->|"entries + metrics rows<br/>sharing trace_id"| Entries
    CliPrune["logs prune"] -->|"the same LogRetentionService"| Reaper
```

**One writer, and it cannot take the process down.** `LogFlusher` is the only component that writes
log rows. It does not drain while the store is unavailable — a failing pass that has already
drained consumes the entries and loses them, and the startup failures are the interesting ones —
and every store failure is caught, counted (stderr, plus `logs.dropped` in the measurement buffer,
never through the store that failed) and never re-queued, because a re-queue into a full pump is
how a sink becomes a leak. A pass is bounded by 2,000 rows and 8 seconds: the row cap alone bounds
count, not time, because four 500-row chunk transactions each waiting up to the 5 s busy timeout is
20 s of worst case — long enough to overrun the 30 s interval it repeats on.

**Warning and above only, bounded twice.** `log_entries.level` carries a `CHECK` on
`Warning`/`Error`/`Critical` and the provider's `IsEnabled` is false below `LogLevelFloor`, so
`Information` is unrepresentable rather than merely unused; the floor itself is
`logs.minimum-level.global`, read once per pass. A log entry costs 2–6 KB, fifty times a
measurement, so a volume bound that would be generous for metrics is not one here: the live table
is bounded by a 14-day window **and** a hard row ceiling (`logs.max-rows.global`, default 50,000)
enforced at admission and again by the reaper.

**The roll-up happens before the delete, in one transaction.** `LogRetentionJob` runs
`INSERT … SELECT … ON CONFLICT DO UPDATE SET count = count + excluded.count` and then `DELETE` on
the same predicate, inside one transaction: a crash between them rolls both back, so a row is never
deleted before it is summarised and a retry never double-counts. `log_aggregates` keeps one row per
hour bucket × level × category × event id × exception type for 365 days and deliberately holds no
stack text — it must stay bounded after the live row it summarises is gone. Its bound is that window
alone: unlike `log_entries` it has no row cap, so distinct categories inside the window are what
grows it. `event_id` and
`exception_type` carry `0`/`''` sentinels so uniqueness is a plain table constraint and the
`ON CONFLICT` can name the five columns directly.

**`trace_id` is the join, stamped at record time.** `metrics.trace_id` and `log_entries.trace_id`
are both `Activity.Current.TraceId.ToHexString()` captured when the row is **recorded**, not when it
is saved — the tool activity is disposed by the time a failure propagates, so a save-time read would
see the ambient parent or null. A single always-on `ActivityListener` on
`AiRaccoon.MemoryToolsScope` returning `AllDataAndRecorded` keeps that activity non-null wherever the
source exists; a null trace id stays legal for a line emitted with no ambient activity. `trace_id`
is a column, never a `Tags` key, so the `{"phase"}` allowlist is not a back door, and it carries its
own fail-closed shape gate (null, or exactly 32 lowercase hex).

**The settings snapshot is derived, not hooked.** Six code paths write settings rows, so instead of
a funnel the flush serialises the settings ordered by key, hashes them, and inserts the row only
when that hash is absent (`ON CONFLICT(hash) DO NOTHING`, then a `SELECT` for the id — never
`last_insert_rowid()`, which is stale on the conflict path). Every distinct settings state that ever
produced a log row is therefore stored exactly once. Secret-valued rows are stored as
`sha256:<hash of the value>` from one list (`SecretSettingsKeys.All`, which `doctor` reads too), and
secret **values** are additionally scrubbed from `message` and `exception_text` on both the write and
the print path, because a connection string can appear inside a `SqliteException` message.

The three tables join `SyncService.MachineLocalTables` (ADR-0098), so logs and settings snapshots
never leave the machine.

> **Evidence:** `src/AiRaccoon.Infrastructure/Logging/LogFlusher.cs`,
> `src/AiRaccoon.Infrastructure/Logging/LogBuffer.cs`,
> `src/AiRaccoon.Infrastructure/Logging/LogLevelFloor.cs`,
> `src/AiRaccoon.Infrastructure/Logging/SqliteLogStore.cs`,
> `src/AiRaccoon.Infrastructure/Logging/LogRetentionService.cs`,
> `src/AiRaccoon/Setup/Logging/BankLogLoggerProvider.cs`,
> `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs` (`LogSinkTableDdl`, v25 ladder step),
> `src/AiRaccoon.Infrastructure/Maintenance/MaintenanceJobs.cs` (`LogRetentionJob`),
> `src/AiRaccoon/Setup/Cli/Commands/LogCommands.cs`,
> `src/AiRaccoon.Infrastructure/Observability/SecretSettingsKeys.cs`,
> `src/AiRaccoon.Core/Memory/LogConfigKeys.cs`

## Sync cycle

Sync pushes and pulls the bank's committed contexts (`shared` + every
`project:<id>`) to a cloud object store (S3-compatible or Azure Blob, selected by the
`sync.provider` settings row — default `s3`). Workspace rows are stripped
before they leave the bank — they are never synced. The cycle is serialised
by a `SemaphoreSlim(1,1)` gate.

```mermaid
sequenceDiagram
    participant C as MCP Client
    participant T as MemoryTools
    participant S as SyncService
    participant L as Local SQLite
    participant R as Cloud Store

    C->>T: sync_to_cloud(projectId)
    T->>S: MemorySyncAsync(projectId, objectKey)
    Note right of S: acquire gate (SemaphoreSlim)

    Note over S,L: 1. Snapshot
    S->>L: VACUUM INTO temp snapshot
    S->>L: DELETE workspace entries + settings from snapshot
    S->>L: DROP code_entries/code_fts/vec_code IF EXISTS
    S->>L: VACUUM (compact snapshot)
    S->>L: PRAGMA quick_check

    Note over S,R: 2. Pull
    S->>R: PullAsync(objectKey)
    R-->>S: remote blob (or null)
    alt remote exists
        Note right of S: unwrap embedded header+HMAC; verify BEFORE<br/>quick_check/ATTACH — refuse on mismatch or on a headerless<br/>blob this objectKey has verified a tag for before; warn<br/>and accept a genuinely first-contact headerless blob
        S->>L: PRAGMA quick_check on the unwrapped remote
        S->>L: ATTACH DATABASE remote
        S->>L: INSERT OR IGNORE entries (merge)
        S->>L: INSERT OR IGNORE sync_tombstones (merge)
        S->>L: DELETE FROM entries WHERE hash IN tombstones
        S->>L: GC old tombstones
        S->>L: Record last_pull_at watermark
        S->>L: Reindex: mark merged rows pending
        S->>L: DETACH DATABASE remote
        S->>L: WAL checkpoint TRUNCATE
        S->>L: VACUUM INTO merged snapshot
    end

    Note over S,R: 3. Push (If-Match, max 3 retries)
    Note right of S: wrap snapshot with header+HMAC (encrypted bank only)
    S->>R: PushAsync(objectKey, wrapped snapshot, if-match=remoteETag)
    R-->>S: new ETag
    S->>L: UPSERT sync_meta.last_etag = new ETag
    S->>L: UPSERT sync_meta.sync_auth_seen:objectKey
    alt 412 conflict
        Note right of S: re-pull, re-merge, re-push
    end

    Note right of S: release gate
    S-->>T: SyncResult(sent, received, reindexed)
```

**Settings never sync:** the `settings` table (cloud credentials, embedding endpoint/key)
is stripped from every snapshot before it's pushed and is never read from a pulled
remote — settings stay per-machine in both directions (ADR 0014).

**The code corpus never syncs either:** `StripNonSyncableAsync` DROPs `code_entries`,
`code_fts`, and `vec_code` (table absence, not row-deletion — their FTS5/vec0 shadow
tables and trigger families drop with them) from every pushed snapshot, on all three
push paths (local, merged, retry-merged). `DROP TABLE IF EXISTS`: a snapshot is opened
through `openSnapshot`, which never runs `MemorySchema.EnsureAsync`, so a snapshot taken
from a bank that predates the code corpus has none of these tables — a bare `DROP TABLE`
would abort the push. Pull/merge never names the code tables at all, so a pull leaves the
local code corpus untouched (ADR 0014 amendment).

**Telemetry never syncs either (ADR-0098):** `StripNonSyncableAsync` DROPs `search_quality`
and `metrics` (table absence, not row-deletion — their indexes shed with them, and a restored
snapshot's `EnsureAsync` recreates them via the digest-DDL path) from every pushed snapshot, on all three
push paths. `DROP TABLE IF EXISTS`: a pre-telemetry snapshot has neither table, so a bare `DROP`
would abort the push. Pull/merge reads `entries` + `sync_tombstones` only, so nothing ever
consumes synced telemetry — both tables stay per-machine.

> **Evidence:** `src/AiRaccoon.Infrastructure/Sync/SyncService.cs:557-560` (`StripNonSyncableAsync` telemetry strip)

**Tombstone GC:** tombstones older than `last_pull_at` are deleted after each
merge — they've done their job and the cloud copy has the deletion record.

**Remote blob authenticity:** `PRAGMA quick_check` only detects corruption, not a
valid-but-substituted blob, so on an encrypted bank a push wraps the snapshot bytes with a
fixed magic header and an HMAC-SHA256 tag (`SyncBlobAuthenticator`), keyed by `HKDF.DeriveKey`
(SHA-256, info `"ai-raccoon-sync-auth"`) over the bank's own passphrase — platform primitives
composed, not a hand-rolled scheme. The tag is embedded **in** the pushed object rather than a
separate sidecar: publication is then atomic under the existing If-Match CAS push, so there is
no window in which a torn write (a failed second push, or a losing device's concurrent push)
could leave a new blob paired with a stale or missing tag, and there is no second object an
attacker with delete-only access could strip to defeat the check for free. A pull unwraps and
verifies the tag (`CryptographicOperations.FixedTimeEquals`) **before** `quick_check` and
**before** `ATTACH`: a mismatching tag refuses the merge outright and never touches the live
bank. A headerless blob is accepted with a logged warning only the *first* time this objectKey
is ever seen (a legacy blob predating this feature); once this bank has verified a tag for an
objectKey (`sync_meta.sync_auth_seen:<objectKey>`), a later headerless blob for that same key is
refused instead — it can only arise from an attacker rewriting the whole object without the key.
An unencrypted bank has no passphrase to key from and skips the check entirely — a keyless
checksum would only duplicate what `quick_check` already covers (integrity, not authenticity),
so unencrypted sync is documented as depending on transport/storage trust alone. **Residual
risk:** this is trust-on-first-use — a remote object tampered with before its first tagged push
is indistinguishable from a genuinely untagged legacy blob.

**If-Match push:** the push carries the `remoteETag` from the pull. If another
client pushed in between, the store returns 412 Precondition Failed. The
service re-pulls, re-merges, and re-pushes up to 3 times before surfacing a
`SyncConflictException`.

> **Evidence:** `src/AiRaccoon.Infrastructure/Sync/SyncService.cs:42-187`
> (cycle), `src/AiRaccoon.Infrastructure/Sync/SyncService.cs:189-339`
> (merge), `src/AiRaccoon.Infrastructure/Sync/S3CloudStore.cs`
> (S3 backend)

## Workspace lifecycle

```mermaid
stateDiagram-v2
    [*] --> Active: initialize_workspace
    state Active {
        [*] --> Writing
        Writing --> Writing: add_memory(workspaceId)
        Writing --> Reviewing: get_workspace_status
        Reviewing --> Writing: more writes
    }
    Active --> Closed: close_workspace
    Active --> Closed: discard_workspace
    Closed --> Closed: add_memory(workspaceId) → refused (unknown-workspace:)
    Closed --> [*]
    note right of Closed
        A write against a Closed or never-registered workspaceId
        is refused, not silently accepted (#152).
    end note
```

`initialize_workspace` inserts an `Active` row into the `workspaces` table and
returns a **v7 (time-sortable) UUID** as the workspace id. The agent writes into
the workspace by passing that id to `add_memory`; the write lands in
`workspace:<id>`, fully isolated from the project's committed memory.

**Consolidate:** `close_workspace(keep=["all"])` promotes every
entry from the workspace outbox into `project:<id>`. Passing specific hashes
promotes only those; everything else in the workspace context is deleted. The
workspace row is marked `Closed` with `closed_at` set — traceable after a
crash.

**Discard:** `discard_workspace` deletes the entire workspace context
and marks the workspace `Closed` — nothing promoted, nothing kept.

**Guard:** a write naming a `workspaceId` that is `Closed` or was never registered is refused
with `unknown-workspace:` rather than landing silently — `RequireActiveWorkspaceAsync` checks
the row's status is `Active` before the insert proceeds (#152).

> **Evidence:** `src/AiRaccoon.Infrastructure/Workspace/WorkspaceService.cs:14-83`
> (lifecycle), `src/AiRaccoon/Tools/MemoryTools.cs:279-344` (tool boundary),
> `src/AiRaccoon.Infrastructure/Sqlite/SqliteMemoryStore.cs:671-681`
> (`RequireActiveWorkspaceAsync` guard)

## Access mode resolution

Three-tier access control, enforced at the tool boundary before any store
operation:

```mermaid
flowchart TD
    A["memory_* tool called"] --> B{"AccessRequirement?"}
    B -->|Read| C[Always allowed]
    B -->|Write| D{"Mode is rw or full?"}
    B -->|Destructive| E{"Mode is full?"}
    D -->|yes| C
    D -->|no| F["MemoryAccessGuard throws AccessDeniedException"]
    E -->|yes| C
    E -->|no| F
    F --> G{"ToolRefusals CallToolFilter"}
    G -->|"mapped refusal (AccessDeniedException, etc.)"| H["isError result: 'access-denied: ...'<br/>logged Information (EventId 910)"]
    G -->|unmapped exception| I["rethrows — SDK logs Error"]

    J["Mode Resolution"] --> K{"per-project setting?"}
    K -->|yes| L["use per-project"]
    K -->|no| M{"global setting?"}
    M -->|yes| N["use global"]
    M -->|no| O["default: rw"]
```

`MemoryAccessGuard.EnsureAsync` is the only source of the deny branch (`AccessDeniedException`);
every tool call — deny or not — additionally passes through the `ToolRefusals` CallToolFilter
(#151, PR #163), which turns a mapped refusal into a normal `isError` result logged at
`Information` instead of an escaping exception logged at `Error`. See
[`docs/reference/agent-memory-server.md#error-shapes`](../reference/agent-memory-server.md#error-shapes)
for the full refusal-prefix table.

The global default is `rw`. It is set with `racmem settings security access default set {ro|rw|full}`
(`access.mode.global` in the settings table); unset rows resolve to `rw`. A per-project
override (`access.mode.project:<id>`) takes precedence over the global setting.

| Mode | Reads | Writes | Destructive (delete, sweep, consolidate) |
|---|---|---|---|
| `ro` | ✓ | ✗ | ✗ |
| `rw` (default) | ✓ | ✓ | ✗ |
| `full` | ✓ | ✓ | ✓ |

> **Evidence:** `src/AiRaccoon.Core/Access/AccessMode.cs:6-8` (enum),
> `src/AiRaccoon.Core/Access/AccessModePolicy.cs:14-22` (resolution),
> `src/AiRaccoon/Access/MemoryAccessGuard.cs:26-44` (enforcement, throws
> `AccessDeniedException`), `src/AiRaccoon/Tools/ToolRefusals.cs` (the CallToolFilter
> that turns the exception into an `isError` result)

## Algorithms

### Path-scoped SHA-256 content identity

`ContentHash.Of(path, value)` computes `SHA-256(UTF8(path) || UTF8(value))`
with **no separator** between path and value bytes. This means identical content
under different paths yields different hashes — the logical path is part of the
identity. The result is lowercase hex.

For `add_memory` (which has no caller-supplied path), a stable path is derived
from the content itself: `SHA-256(UTF8(content)).md`. This keeps the slot
stable — identical content written twice maps to the same logical path.

> **Evidence:** `src/AiRaccoon.Core/Memory/ContentHash.cs:12-23`

### Reciprocal Rank Fusion (RRF)

Each modality list contributes `weight / (k + rank)` to a result's fused score.
Default `k = 60`, default weights = 1:1. The fused scores are normalised to
their maximum so the top result is always 1.0, and results below
`minRelativeScore` are filtered out. That floor is therefore a fraction of *this
response's* top hit, not an absolute quality bar — an off-corpus query still
scores 1.0 at rank 1 — so it defaults to 0 (off); see
[ADR-0047](../adr/0047-relative-score-floor.md).

The first modality list that carries a result supplies the payload (so FTS5's
`snippet()` wins when both modalities retrieve the same hash). An empty list
contributes nothing — a result is scored by whichever modality retrieved it.

> **Evidence:** `src/AiRaccoon.Infrastructure/Sqlite/ReciprocalRankFusion.cs:14-59`

### Rating and degradation

**Rating** follows a half-life decay model:

```
rating = baseScore × 0.5^(ageDays / halfLifeDays) × (1 + accessCount × multiplier)
```

Defaults: `baseScore = 0.5`, `halfLifeDays = 30`, `multiplier = 0.1`. `ageDays` is
measured from **creation**, not from last use.

Two properties of this follow from *where* the formula is called, and both surprise
people, so they are worth stating plainly:

- **The stored `rating` is written only by `BumpAccessAsync`, on a search hit.** An entry
  no search ever returns keeps the schema default `0.5` — above the `0.3` threshold —
  indefinitely. Never being used does not decay an entry; it preserves it.
- **A search hit recomputes the value from creation age rather than nudging it up.**
  Because the half-life is 30 days, the recomputed rating for an entry older than roughly
  26 days lands *below* the threshold. So searching an old entry is what makes it
  sweepable, and the access multiplier is far too small to offset the decay term — at a
  year old it would take tens of thousands of accesses to climb back over `0.3`.

`rating` also does not take part in retrieval ranking. It is read in exactly two places:
the degradation gate below, and `set_memory_ttl`'s `canEverExpire` response.

> This is a known gap rather than a design position: the intended model is that disuse
> should decay a memory and use should protect it. See
> `docs/plans/2026-08-09-memory-decay-implementation-plan.md` for the rulings and the
> staged plan. **Nothing in that plan is implemented yet** — this section describes what
> the code does today.

**Degradation** (`trigger_memory_cleanup`) evaluates each entry against its per-entry TTL
and the sweep threshold:

```
ShouldDegrade = ttlDays IS SET AND rating < threshold AND ageDays > ttlDays
```

`set_memory_ttl` mutates only Memory rows, including transcripts. A File set or clear
request leaves the existing TTL unchanged. Sync and rechunking drop new File TTLs; the sweep
still honors historical explicit values.

There is no global TTL knob: an entry without a `ttl_days` value set by
`set_memory_ttl` is never a candidate — so a bank that has never called that tool has
nothing to sweep. `shared` entries are never swept.

The sweep deletes only within the scope it enumerated (`project`), so a same-hash sibling
in an active workspace or a custom context is left alone; `hash` does not encode scope, so
`(project_id, hash)` is not a row identity. The background reaper additionally honours the
per-project access mode that `trigger_memory_cleanup` enforces at the tool boundary: a project not
in `full` mode is skipped rather than reaped ([ADR-0025](../adr/0025-the-sweep-reaper.md)).

> **Evidence:** `src/AiRaccoon.Core/Rating/RatingPolicy.cs:12-24` (rating),
> `src/AiRaccoon.Core/Degradation/DegradationPolicy.cs:6-7` (degradation),
> `src/AiRaccoon.Infrastructure/Sqlite/SqliteMemoryStore.cs:745-766` (bump)

### Token-aware chunking

File ingestion splits content into chunks bounded by the configured embedding
engine's maximum input tokens:

1. **Normalise** line endings (`\r\n` → `\n`, `\r` → `\n`).
2. **Build units:** each line is a unit; code fences (``` ``` and `~~~`) are
   atomic — their boundaries never split a fence block.
3. **Token-count** each unit using the `o200k_base` Tiktoken tokenizer.
4. **Accumulate** units until adding the next would exceed `maxTokens`, then
   emit a chunk.
5. **Overlay** the tail of the previous chunk (up to `overlayTokens`) onto the
   start of the next, so context carries across chunk boundaries.

> **Evidence:** `src/AiRaccoon.Core/Chunking/MarkdownChunker.cs:19-55` (split),
> `src/AiRaccoon.Infrastructure/Chunking/O200kTokenizer.cs:6-11` (tokenizer)

### Line-range code chunking

The code corpus does not reuse the markdown chunker: `CodeChunker`
(`src/AiRaccoon.Infrastructure/Chunking/CodeChunker.cs`) emits line-ranged
`CodeChunk(Text, LineStart, LineEnd)` records (1-based, inclusive) instead of
prose strings, and there is no AST — the splitting heuristic is purely
line/brace based:

1. **Build blank-line-block units.** A unit is a maximal run of non-blank
   lines plus its trailing blank-line run (leading blank lines merge into the
   first real block, so every line in the file belongs to exactly one unit).
2. **Fall back to per-line units** when a block doesn't fit the budget alone;
   a single line that still doesn't fit alone is hard-split via
   `TokenBudget.Trim`'s binary search — the same idiom
   `EmbeddingService.TrimQueryToWindow` uses for queries.
3. **Pack units into chunks**, preferring to end a chunk at the *last*
   candidate boundary within budget whose cumulative brace balance
   (`{` count minus `}` count from the start of the file) is zero — so a
   chunk boundary avoids landing inside an open scope when a zero-balance
   point is reachable; otherwise the budget wins and the chunk fills to the
   greedy maximum.
4. **Exact joined-recount** the chosen unit range against the real
   tokenizer and shed trailing units if the summed per-unit estimate drifted
   over budget (token counts are not composable across a join, ADR-0036) —
   the same shape `MarkdownChunker`'s packing uses, minus overlay: code
   chunks are always overlay 0 (line ranges, not prose continuity).

The budget is a fixed **510** tokens — `EmbeddingService.MaxManifestChunkTokens`
(512 minus the 2-token `<s>`/`</s>` reservation), the same manifest cap
`ResolveChunkBudgetFor` derives for manifest-local embedding models, never
the memory chunker's budget (1022 since ADR-0125). An earlier **126** figure (`min(510,
128 − 2)`) rested on a 128-token context claim the ONNX graph does not have
(measured on #422, retired by #453). Counting uses `ICodeTokenizer`: since ADR-0108, the
bundled granite-embedding-small-english-r2 `tokenizer.json` (the same tokenizer the memory
engine uses), whenever no code engine is configured (`embedding.codeModel` absent); a
configured code engine's own tokenizer is a later extension point, not exercised in v1.

> **Evidence:** `src/AiRaccoon.Infrastructure/Chunking/CodeChunker.cs`
> (splitter), `src/AiRaccoon.Infrastructure/Embedding/CodeTokenizer.cs`
> (bundled counting tokenizer), `src/AiRaccoon.Core/Chunking/TokenBudget.cs`
> (hard-split), `src/AiRaccoon.Infrastructure/Embedding/EmbeddingService.cs:170-180`
> (`ResolveChunkBudgetFor`, the shared min(510, ctx−reservation) rule)

## Projects

Five `.csproj` projects, one solution:

| Project | Kind | Role |
|---|---|---|
| `src/AiRaccoon` | Exe | The MCP server binary: tools, CLI, hosting, DI. Depends on Core and Infrastructure. |
| `src/AiRaccoon.Core` | Library | Pure domain layer: ports, records, policies. Zero framework deps. |
| `src/AiRaccoon.Infrastructure` | Library | Adapters implementing Core's ports: SQLite/Dapper, sync, embedding, watch. |
| `tests/AiRaccoon.Tests` | Test suite | `BDD/`, `E2E/`, `Integration/`, `Unit/` (the four tiers), plus `Resources/`, `TestData/`, `TestHelpers/`. |
| `benchmarks/AiRaccoon.Benchmarks` | Benchmark suite | `Benchmarks/` (BenchmarkDotNet cases), `Corpus/` (real-world query/document fixtures), `Embedders/`, `Metrics/`, `SearchFixture/`. |

## Layering

```
src/AiRaccoon/              Thin MCP server — tool definitions, transport, DI
  Tools/                    29 [McpServerTool] methods across 11 classes (MemoryTools carries 10,
                            the rest split across CodeTools, PerformanceTools, ProjectTools,
                            PromotionTools, QualityTools, ShareTools, SweepTools, SyncTools,
                            WatchTools, WorkspaceTools), no business logic
  Access/MemoryAccessGuard  Enforces access modes at the tool boundary
  Setup/McpServerSetup.cs   launch routing (bare runs proxy, `serve` builds the HTTP host)
  Setup/Cli/                the `racmem` CLI: command tree, settings/doctor/model/repair verbs
  Setup/Diagnostics/        `doctor`'s per-corpus engine report (CorpusEngineProbe/Lines)
  Hosting/                  proxy (the default) and serve, moved out of Setup/Serve/ 2026-08-22:
                            Proxy/ (ProxyRunner, ProxyForwarder, BackendLauncher), Node/ (NodeRunner,
                            ServerRestart, ObservabilityRunner, McpTokenGate), Common/ (ServerProbe,
                            McpTokenFile, IdentityProof/IdentityKeyFile primitives, ADR-0106),
                            Watchdog/ (IdleWatchdog) (ADR-0020)
  Setup/Identity/           the `/identity/prove` endpoint mapping (IdentityProofEndpoint, ADR-0106)
  Observability/            OTLP export, ToolCallMetrics/ToolExecutionActivity, the /observability endpoint
  Settings/                 the settings server backend and its endpoints (model/repair/watch/noise/…)
  Projects/                 cwd-based project id resolution and registration guards
  Prompts/MemoryPrompts.cs  MCP prompt definitions
  Models/                   the bundled granite-embedding-small-english-r2 manifest + weights,
                            and the legacy all-MiniLM-L6-v2 BERT vocab (ADR-0108)
  .mcp/server.json          MCP registry manifest

src/AiRaccoon.Core/         Pure domain layer — zero framework deps
  Memory/                   IMemoryStore port, records, ContentHash, SearchQuery, ContextNaming,
                            SearchResults/SearchTimings (nine search-phase durations plus a
                            measured search.total, not itself a phase — ADR-0080),
                            MetricsConfigKeys (buffer/flush/retention settings)
  Metrics/                  Measurement, MeasurementKind, IMeasurementRecorder,
                            Statistics (pure percentile/min/max/mean), PerformanceReport/Builder
  Chunking/                 IChunker base, IMarkdownChunker, IJsonChunker, MarkdownChunker (pure splitter),
                            ICodeChunker, CodeChunk (line-ranged, code corpus)
  Access/                   AccessMode enum, AccessModePolicy, AccessRequirement, AccessDeniedException
  Ingestion/                IFileTypeHandler, IFileTypeMatcher, IngestPath, IngestScopeKeys/List,
                            PathOutsideScopeException, PathNotFoundException, CodeExtensions,
                            ICodeFileTypeMatcher, CorpusKind, IngestDispatcher (code corpus routing)
  Embedding/                EmbeddingMath (pure vector ops), EmbeddingModelRejectedException
  Rating/                   RatingPolicy
  Degradation/              DegradationPolicy
  Isolation/                Workspace record, IWorkspaceStore/IWorkspaceService ports, ConsolidationResult
  Encryption/               SshKeyDerivation, OpenSshPrivateKeyParser, EncryptionData
  Validation/               ValidatorConfiguration (FluentValidation wiring)
  Watch/                    IWatchService port, WatchConfig, WatchState, WatchPath
  Projects/                 ProjectId, IProjectRegistry, alias map, fold plan, census report
  SearchQuality/            ISearchQualityService port, FollowThroughEntry, SearchQualityMetrics
  Sync/                     SyncNotConfiguredException and the other sync-port exceptions
  EventPump/                IEventPump<T>/EventPump<T>, PumpTopic (bounded-channel pump, one instance
                            per topic — metrics and embed-drain signalling, ADR-0091)

src/AiRaccoon.Infrastructure/   Adapters — Dapper over SQLite, sync, embedding
  Sqlite/                   SqliteMemoryStore, MemorySchema, ReciprocalRankFusion,
                            SearchContexts, SearchResultMerger, EntryBucket
  Sqlite/Encryption/        EncryptionKeyResolver, EncryptionSourceSidecar, key Providers
  Embedding/                EmbeddingService, OnnxEmbeddingGenerator, BundledModel (ADR-0108's
                            granite-embedding-small-english-r2 fp16, GPU-first), EntryEmbedder,
                            CodeEmbedder, EmbedDrainService (the embed topic's single consumer,
                            ADR-0076/ADR-0091), EmbedDrainRequest/EmbedDrainSignal,
                            ICodeTokenizer/CodeTokenizer (the bundled granite tokenizer.json,
                            shared with the memory engine, when no code engine is configured)
  Ingestion/                FileIngestor (scope containment, chunking, chunk insertion; WI-8),
                            FileTypeMatcher, MarkdownFileTypeHandler, JsonFileTypeHandler, IFileIngestor,
                            CodeIngestor, CodeFileTypeMatcher (code corpus, self-filtering)
  Sync/                     SyncService, SyncCloudStoreFactory, S3CloudStore, AzureBlobCloudStore, NullCloudStore, FakeCloudStore
  Chunking/                 O200kTokenizer (o200k_base), JsonFileTypeChunker, CodeChunker (line-range,
                            budget 510, brace-balance boundary preference), NoOpCodeChunker (retained
                            as a zero-chunk test stand-in, not the production ICodeChunker)
  Workspace/                WorkspaceService
  Watch/                    WatchService, WatchPipeline, WatchScheduler, WatchHostedService
  Promotion/                PromotionQueueService (propose-tier queue, ADR-0007)
  Extraction/               ExtractionHostedService (background shared-extraction loop, #55)
  Assets/                   AssetDownloader (fetches and SHA-256-verifies bundled model files)
  Resilience/               ResiliencePipelineFactory (retry/timeout policies for outbound calls)
  Maintenance/              BankMaintenanceHostedService (WAL checkpoint, #79) running a job list
                            (ADR-0070): VacuumJob, Vec0ReclaimJob, ChunkBackfillJob,
                            NoteChunkOrderRepairJob (once: puts source-citing notes' positions in text order),
                            ChunkBoundaryRepairJob (once: re-chunks rows an older chunker cut mid-word),
                            MetricsRetentionJob (purges `metrics` past its retention window),
                            LogRetentionJob (rolls `log_entries` past its window and ceiling into
                            `log_aggregates`, then deletes them, in one transaction),
                            ChunkIndexRepairJob, ReingestRepairJob (on-demand repair verbs),
                            PendingEmbedJob, CodeReindexJob (enqueue-only embed-drain signalers;
                            `HasWorkAsync` is the crash-recovery path, kept deliberately even though
                            they only ever signal, never drain inline)
  Metrics/                  MeasurementBuffer (thin adapter over EventPump<Measurement>, ADR-0091), MetricsFlusher (fixed-interval
                            BackgroundService), SqliteMetricsStore, MetricsRecorder,
                            MetricsReportService (window/bucket aggregation for get_engine_statistics)
  Logging/                  LogFlusher (the only writer of log rows, ADR-0156), LogBuffer (the
                            EventPump<LogEntry> adapter), LogLevelFloor (the bank sink's live floor),
                            SqliteLogStore (chunked writes, the write-once settings snapshot, the value
                            scrub), LogRetentionService (roll up then delete; shared by the reaper and
                            `logs prune`)
  Encryption/               CliSecretManager + CliSecretTool (runs `bws` for the Bitwarden key source and `op` for the 1Password one, ADR-0132)
  Degradation/              SweepService
  Options/                  SyncOptions, InfrastructureOptions
```

> **Evidence:** `src/AiRaccoon/Tools/MemoryTools.cs:17` (thin MCP layer),
> `src/AiRaccoon.Infrastructure/Sqlite/SqliteMemoryStore.cs:22-31` (store
> constructor), `src/AiRaccoon.Core/Memory/IMemoryStore.cs` (port)
