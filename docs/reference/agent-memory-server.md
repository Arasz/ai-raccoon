# Agent memory server — reference

The racmem MCP server's complete agent-facing contract: tools, prompts,
environment variables, contexts, and error shapes. Consult this mid-task when
integrating or debugging; see `docs/work/records/wip/features-agent-memory/spec-issue-1.md` for the
design rationale and `docs/work/records/wip/features-native-memory/spec.json` for the native-store
scope.

The server runs a single SQLite bank (`memory.db`) with a native .NET store:
no sqlite-memory/sqlite-vector/sqlite-sync extensions, no download-on-first-run
provisioning, and no `raccoon_meta.db`. All tables — entries, workspaces, settings,
watches, watch_files, FTS5, vec0, sync_meta, and sync_tombstones — live in
`memory.db` (FR-NM-1).

**Fresh-start note (P11):** this release drops existing-bank migration — the bank
starts clean with the new native schema. A re-hash + re-embed migration path is
deferred to a deployment that needs it (D11).

## Documents shared across projects

Use the exact built-in `projectId="shared"` for supported documents outside a repository.
It needs no minted ID or registration. Configure and register its path:

```sh
racmem settings security scope add shared /absolute/documents
racmem settings watch enable shared true
racmem watch add shared /absolute/documents
racmem watch status shared
```

`add_watch` and `ingest` accept the same explicit
ID. Default searches from every project in this bank include those documents. Search directly
with `projectId="shared"` and `scope="all"` (default) or `scope="shared"`; get/list/stats also
accept the reserved ID. Ordinary `scope="project"` searches omit shared content. Reserved-target
project-only searches, custom labels, workspaces, notes, deletes, promotion operations, TTL changes, sweeps,
code retrieval and context deletion are refused.
The target is never selected implicitly from cwd. Code is skipped; supported document formats
remain `.md`, `.markdown`, `.txt`, `.json` and `.ipynb`.

Which tools the reserved target accepts is declared on the tools themselves: every MCP tool
carries `[McpToolScope(ToolScope.All)]`, `[McpToolScope(ToolScope.Shared)]` or
`[McpToolScope(ToolScope.Project)]` — the scope names the targets a tool may run against — and
the build fails if a tool declares no scope, so a new tool cannot reach the reserved target by
omission. The target's content is owned by its watch and its file — `delete_memory` is refused
there, because a delete would remove one chunk of a document, advance no watch fingerprint, and
leave the watch claiming a file that the bank no longer holds. Delete the file, or remove the
watch.

Watch removal retains indexed documents. File changes and deletions update only the shared
watch's owned rows. A legacy private owner or old unactivated watch named `shared` causes a
`shared-project-conflict` message and no publication. A foreign shared row with the same source
path and chunk hash also causes a refusal; use a different source path or resolve it with that
row's owner. The prior document/fingerprint survives and normal watch retries apply. See
[ADR-0137](../adr/0137-shared-target-for-document-watches.md) for ownership and migration details.

## Tools (29)

Every tool uses camelCase parameters and declares an `inputSchema` and an `outputSchema`. The
structured response uses the common `{data, meta}` envelope. A tool-specific result is in `data`;
queue and query metadata is in `meta`. `projectId` is optional where a tool can resolve a registered
project from the working directory, and required for decision tools. `get_project_id` looks up a
project by its exact `name`; `save_project_id_token` creates and registers a new project id.
Writes land in `project:<id>` by default. A `workspaceId` routes supported writes to its isolated
outbox and takes precedence over `context`.

`query` and `get_entry` are read-only with respect to memory content. They may record search or
usage telemetry. Use `record_usage` to record items used from a prior search or a usefulness grade.
Use `trigger_maintenance` for memory cleanup, memory sharing, or cloud sync. There is no manual
pending-embed tool; the background job drains pending rows.

The 29 tools are grouped as retrieval (4), memory (4), ingest (1), usage (1), maintenance (1),
watches (3), workspaces (3), projects (2), and decisions (10). Decision tools require
`projectId` and map to the decision HTTP routes. Tool errors return `isError` with
`<kind>: <message>` and structured error data. The separate decision import routes serve the
`racmem decisions import-semantica` CLI command.

| Tool | Parameters | `data` result |
|---|---|---|
| `add_memory` | `projectId?`, `content!`, `workspaceId?`, `agentId?`, `context?`, `sourceFile?`, `section?` | `{hash, path, context, createdAt, stored, reason?}` |
| `add_watch` | `projectId?`, `path!` | `{projectId, path, pruned, absorbedBy?}` |
| `amend_decision` | `projectId!`, `decisionId!`, `taskId!`, `sessionId!`, `requestId!`, `expectedVersion!`, `changeReason!`, `content!`, `actor?` | `DecisionResult<DecisionVersion>` |
| `close_workspace` | `projectId?`, `workspaceId!`, `keep!` | `{promoted, discarded}`; empty `keep` discards |
| `delete_memory` | `projectId?`, exactly one of `hash?` or `context?` | `{deleted}` |
| `find_decision_precedents` | `projectId!`, `scenario!`, `category?`, `limit=5`, `includeInactive=false` | `DecisionResult<DecisionQueryResult>` |
| `get_decision` | `projectId!`, `decisionId!`, `version?`, `includeHistory=false`, `includeGraph=false`, `direction=upstream`, `depth=2`, `maxNodes=100`, `includeContext=false` | `DecisionResult<DecisionReading>`; `graph` is null unless requested |
| `get_entry` | `projectId?`, `hash!`, `entryType!` (`memory`, `file`, or `code`), `correlationId?` | `{hash, value, path, context?, createdAt?, lineStart?, lineEnd?, corpus, entryKind}` |
| `get_index` | `projectId?` | `{files}` with path segments as nested objects and empty objects for files |
| `get_project_id` | `name!` | `{projectId}` |
| `get_statistics` | `projectId?`, `section=store`, `windowMinutes?`, `bucketMinutes?`, `from?` | One of `{store}`, `{engine}`, or `{quality}` |
| `get_watch_status` | `projectId?` | `{watches}` |
| `get_workspace_status` | `projectId?`, `workspaceId!` | `{entries, count, agentId, name}` |
| `ingest` | `projectId?`, `path!`, `context?` | `{target, count}`; directory count includes files actually indexed |
| `initialize_workspace` | `projectId?`, `agentId?`, `name?` | `{workspaceId, context}` |
| `link_decisions` | `projectId!`, `taskId!`, `sessionId!`, `requestId!`, `sourceId!`, `targetId!`, `kind!`, `reason!`, `expectedProjectRevision!`, `actor?` | `DecisionResult<DecisionEdge>` |
| `query` | `projectId?`, `query!`, `sessionId!`, `scope=all`, `workspaceId?`, `limit=8`, `minRelativeScore=0.6`, retrieval options, `contextLabel?`, `entryType=memory,code,file`, code result options | `{results, code?, evidenceByHash?, fusionStats?, unranked?, truncation?, warning?}` |
| `query_decisions` | `projectId!`, `query?`, `category?`, `statuses?`, `selector?`, `limit=20`, `afterId?` | `DecisionResult<DecisionQueryResult>` |
| `record_decision` | `projectId!`, `taskId!`, `sessionId!`, `requestId!`, `title!`, `category!`, `scenario!`, `outcome!`, `reasoning!`, decision content options | `DecisionResult<DecisionVersion>` |
| `record_usage` | `projectId?`, `correlationId!`, `used?`, `grade?`, `note?` | `{recorded}` |
| `register_decision_task` | `projectId!`, `taskId!`, `sessionId!`, `requestId!`, `title!`, `sourceRef?`, `actor?` | `DecisionResult<DecisionTask>` |
| `remove_watch` | `projectId?`, `path!` | `{projectId, path, removed}` |
| `save_project_id_token` | `name?` | `{projectId, instructions}` |
| `share_memory` | `projectId?`, `hash!` | `{shared, context}` |
| `supersede_decision` | `projectId!`, `taskId!`, `sessionId!`, `requestId!`, `replacementId!`, `replacedId!`, version guards, `reason!`, `actor?` | `DecisionResult<DecisionSupersession>` |
| `transition_decision` | `projectId!`, `decisionId!`, `taskId!`, `sessionId!`, `requestId!`, `expectedVersion!`, `targetStatus!`, `changeReason!`, `actor?` | `DecisionResult<DecisionVersion>` |
| `trigger_maintenance` | `action!`, `projectId?`, `projectIds?`, action-specific parameters | `{result}` for the selected maintenance action |
| `unlink_decisions` | `projectId!`, `edgeId!`, `taskId!`, `sessionId!`, `requestId!`, `reason!`, `expectedProjectRevision!`, `actor?` | `DecisionResult<DecisionEdge>` |
| `update_memory` | `projectId?`, `hash!`, `ttlDays?` (`null` clears the TTL) | `{hash, ttlDays, rating, threshold, canEverExpire}` |

### Notes on the less obvious tools

- **`scope` values:** `scope=all` (default) searches `shared` + `project:<id>` (+ workspace
  when named); `scope=project` searches `project:<id>` only; `scope=shared` searches the
  `shared` promotion tier only. Workspace scratch is never included in `scope=all` — it is
  only visible to a search that names that `workspaceId`.
- **`query` relevance floors:** `minRelativeScore` is relative to the response's own
  top hit (rank 1 always scores 1.0), so an absolute relevance floor sits on top of it: rows
  whose fused content cosine is below 0.35 are dropped, and a query nothing answers comes back
  empty instead of a confident top hit. A row whose text contains every query term (the keyword
  leg's conjunctive match: all content terms for a query of up to four, or every part of a
  `file#section` anchor) is kept whatever its cosine, so `query "AIR-4471"` finds the
  entry that says AIR-4471; a long query's OR match and a stop-word-only match get no such
  exemption. `minRelativeScore=0` is full recall and turns off every score floor. Rows that
  survive with no absolute backing at all (a flat top margin, one participating leg, no row over
  the cosine floor or matching every term) carry `unranked: true`: their ranking is rank-derived only, so read them
  as candidates to verify, not as answers. A response short of its requested `limit` reports
  each cut as `truncation:[{floor, threshold, dropped}]`, one entry per floor that dropped
  candidates (`minRelativeScore` and/or `absoluteRelevance`). A response that fills `limit`
  carries no `truncation`, and neither does one that is short because the bank simply ends:
  the marker distinguishes "the floor cut this" from "this is all there is".
- **`query` entry types:** `entryType` is a comma-separated selection of `memory`, `code`,
  and `file`, case-insensitive. Omission selects all three. Any selection naming both `memory`
  and `file` applies no row-kind filter to memory hits, so it includes unclassified rows.
  Memory selects agent notes and transcripts; File selects mirrored documents. A selection with
  only one of the two filters FTS and both vector modalities before truncation.
  Code runs its independent hybrid and remains project-scoped; shared-only requests return
  an empty code section. With no Code bit the response has no `code` key.
  `get_entry` requires exactly one type, reads only that type and does not fall back to another
  corpus. Its result has `corpus` (`memory` or `code`) and `entryKind` (the selected
  memory/file/code taxonomy). The result names the corpus in `corpus`; the old output field
  `entryType` was removed in 3.0.0 ([ADR-0147](../adr/0147-get-entry-reports-corpus-and-deprecates-entry-type.md)).
  `codeLimit`/`codeMinRelativeScore` override `limit`/`minRelativeScore` for the code section
  only (omit them to use the same values as the memory section) — the only per-section knobs.
  Every other per-call tuning arg (`rrfK`/`ftsWeight`/`vectorWeight`/`candidateWindow`) applies
  to the code section too, at the same value passed for memory's (ADR-0088 decision 5; no
  separate `codeRrfK`/etc. namespace). Memory search degrades by configuration state too: with no
  `embedding.provider` configured, it is FTS5-only and carries a `warning`
  (`"memory engine not configured — the memory section is FTS5-only"`); `racmem model embedding
  set local` activates the bundled engine. Code search degrades the same way: with no
  `embedding.codeModel` configured, it is FTS5-only and carries its own `warning`
  (`"code engine not configured — the code section is FTS5-only"`); once a code engine is configured
  (`model code set local`, below) it runs the full vec0 hybrid, fused with the same weighted RRF
  as memory (`retrieval.rrfK`/`ftsWeight`/`vectorWeight`, or the per-call args above —
  `retrieval.structureAlpha` is read but never applied, since code has no structure modality); a
  query over the engine's
  510-token window is trimmed before embedding and carries a different `warning` naming that; a
  configured-but-**unloadable** engine (missing files, a dimension mismatch) refuses the search
  with `code-engine-unloadable` instead of degrading (see [Error shapes](#error-shapes)) — memory
  searches are unaffected, since the two engines are independent settings rows. A code hit's
  `relativeScore` is hybrid-score-relative like memory's (the top hit is always 1.0, others
  proportional to their fused score) — not the positional, rank-derived placeholder of an earlier
  wave. Code hits carry `lineStart`/`lineEnd` (1-based) instead of `chunkIndex`/`totalChunks`;
  read the full chunk with `get_entry`. A memory-section hit carries `entryKind` — `memory`,
  `file`, or `none` for an unclassified row. For a `memory` or `file` hit it is the
  `entryType` to pass `get_entry`. `get_entry` cannot read an unclassified row: `none` is not an
  accepted `entryType`, and `memory` or `file` refuse that hash as `unknown-hash`. The hit's
  `snippet` is the only text the server returns for it. Every `query` writes a `search_quality` row
  (ADR-0094): a selection including Memory or File records the memory hit count and files; a Code-only
  selection records the code hit count with an empty
  file list. Code paths never enter the table — neither the code corpus nor the telemetry
  tables ever leave the machine (code per ADR-0085, telemetry stripped from every pushed
  snapshot per ADR-0098). The exact requested type mask is recorded beside the historical corpus kind. `meta.correlationId` is present on every selection
  (the id `record_usage` uses), since every search now has a row behind it. `sessionId` is required on every search. Pass your session id. Blank fails fast. The server stores the value verbatim on the row. When you open a file the search returned, call `record_usage` with that id, the file path, and its 1-based rank when known. Passing the id to `get_entry` records the selected hash as used. When both corpora are selected a bare rank cannot name its section, and that ambiguity is intentional. Use `record_usage` with a grade from 1 to 5 (5 is best) and an optional note when you have a judgment. These calls update only a search record that belongs to the caller's `projectId`. `recorded` is true only when that record was updated; an unknown correlationId, or one from another project, changes nothing and returns `recorded: false`.
- **`ingest` feeds the code corpus too:** a file is routed
  by extension — the memory-owned extensions (`.md`/`.markdown`/`.txt`/`.json`/`.ipynb`) always win on
  overlap; a recognized code extension (`.cs`, `.py`, `.ts`, `.go`, `.rs`, … — the v1 list is
  owner-adjustable) goes to the code corpus instead; anything else is skipped in both. A `.md`
  file inside a directory of otherwise-code files still routes to memory. `ai-raccoon.ignore`
  and the hidden-file/deny-set (`node_modules`, `bin`, `obj`, `.git`, `.venv`, `__pycache__`,
  `dist`, `build`, `target`, `TestResults`) rules apply identically to both corpora. Code files
  are chunked (`CodeChunker`, line-range splitting) and stored on every ingest regardless of engine
  configuration; each row lands `embed_state = 'pending'` until a code embedding engine is
  configured (`model code set local`, below) — until then the rows are FTS5-searchable only
  (see `entryType=code` above). Memory ingest is unaffected.
- **`share_memory`:** promotes the entry whose `hash` you pass (from an `add_memory`
  or `query` result) into `shared`. It is additive, so the source project row stays.
  There is no un-share; `delete_memory` with the shared row's hash removes it from `shared`.
- **Sharing candidate queue (CLI only):** `racmem share candidates list` reads the persisted
  queue. Use `--project-id` to select one project, or `--all-projects` to review every queue. Do not combine them.
  `racmem share candidates reject --project-id <id> [--hash <hash>]` rejects one hash or clears
  that project's queue. A discard is permanent (ADR-0026): the hash is recorded in
  `promotion_discards`, and the same content is never proposed again. Changed content has a new
  hash and is eligible. Candidate listing and rejection are not MCP tools.
- **`trigger_maintenance(action=memory_sharing)`:** `projectIds` names 1 to 8 projects.
  `mode=propose` (default) ranks candidates and stores them in the queue. `mode=promote` shares
  queued candidates. `autoPromote=true` also shares candidates in the same call and requires
  `confirm=true`. `includeTtlRows=true` includes entries with a TTL; promoted entries are exempt
  from the sweep. The result is `data.memorySharing` and includes candidates, promoted hashes,
  skipped duplicates, absorbed rows and per-candidate failures.
- **Sharing queue metadata:** response `meta` reports the number waiting and the estimated wait
  time for the response's project. When that project has queued rows, `meta.capacity` reports its
  reserved and used slots and whether it is borrowing another project's space (ADR-0007).
  Calls with `projectIds` report a bank-wide count and do not include one project's capacity.
- **Embedding engine (CLI, not a tool):** `racmem model embedding set local [path]` selects
  the bundled granite-embedding-small-english-r2, fp16 export (in-process, ~97 MB,
  Apache-2.0, SHA-256 pinned, GPU-first where the platform has one — ADR-0108);
  `racmem model embedding set openai {model-id} [base-url] [--api-key <key>]`
  selects any OpenAI-compatible `baseUrl` (default `https://api.openai.com/v1`).
  `model` is the model id for openai or a custom ONNX path for local; it defaults to
  the bundled model for local, is required for openai. A local **directory** must contain
  `ai-raccoon.manifest.json` describing its dimensions, tokenizer, pooling and files, and
  is refused without one; only a `.onnx` file path keeps the pre-manifest defaults.
  `--dims <n>` declares a remote engine's output dimension (required when it is not 384 —
  sqlite-vec infers none); `model embedding set openai` probes the endpoint first and refuses a
  contradicted or undeclared non-384 dimension before the outbox commits. The API key is
  persisted in the settings table. Changing the engine re-embeds the bank, rebuilding the
  vector index first when the dimension differs. The `engine` field in the
  result is the stable fingerprint (`local:bundled`, `openai:text-embedding-3-small@<baseUrl>`,
  etc.) — a change triggers the re-embed.
- **Downloading a local model (CLI, not a tool):** `racmem model download {repo-id}`
  resolves a Hugging Face repo, downloads the ONNX model + its external data + tokenizer with
  SHA-256 pins captured from the LFS oids BEFORE download (verify-or-delete, no half-installed
  model), runs an ONNX Runtime opset smoke test, and writes `ai-raccoon.manifest.json` into
  `<data-root>/models/<slug>/` (e.g. `BAAI__bge-m3`). Flags: `--revision`, `--file` (repeatable),
  `--dir`, `--dry-run` (resolve + print sizes/oids, download nothing), `--yes` (confirm
  downloads > 500 MB). It never activates the model — `model embedding set local <dir>` is the explicit
  next step (plan `docs/work/records/indexed/2026-08-21-arbitrary-embedding-models-plan.md`, D4/D8).
- **Code corpus embedding engine (CLI, not a tool):** `racmem model code set local <dir>`
  activates a manifest directory for the code corpus — independent of the memory engine above,
  its own `embedding.codeModel`/`embedding.codeEngine`/`embedding.codeDimensions` settings rows.
  `<dir>` must contain `ai-raccoon.manifest.json`; its declared dimension is accepted as-is and
  `vec_code` is reconciled to it in the same transaction (like the memory bank's D3 reconcile —
  fresh banks and legacy ones default to `float[768]`, an arbitrary starting shape from before
  any engine is configured, not tied to any particular model's dimension — vec-code-unfix-dim).
  A missing/invalid manifest is
  refused with the loader's own error. On success the write commits in one transaction with
  invalidating every already-embedded code row back to `pending` — `vec_code` empties at that
  same commit, no stale-vector window — and the `code-reindex` maintenance job signals the embed
  topic's single consumer (`EmbedDrainService`, ADR-0091) whenever it finds pending rows, on its
  own on-demand
  cadence, rather than re-embedding inline itself; there is no outbox, no relay wait, and memory
  tools are never blocked.
  `racmem model code set default` activates the bundled granite-embedding-small-english-r2
  model — the same files memory uses — for the code corpus; nothing is downloaded (ADR-0108,
  replacing the earlier default of downloading `faxenoff/code-daemon-embed-v1`)
  (`CodeEngineSetup.DefaultModelCommand`, the exact string the search warning, `doctor`, and the
  `query` tool description all quote). For a non-default model, the manual two-step still
  applies: `racmem model download {repo-id}` then `racmem model code
  set local <dir>`. `racmem settings model
  list` includes the `codeModel`/`codeEngine` rows when set; `racmem settings model embedding reset`
  never touches them; `racmem settings model code reset` deletes only them, leaving the
  memory engine untouched (`docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md` §3.3).
- **Structure alpha (CLI, not a tool):** `racmem settings search alpha {0..1}`
  writes the dual-vector fusion alpha (`retrieval.structureAlpha`, 0..1; default 0.5)
  used by search as `score = alpha × content + (1 − alpha) × heading-path structure`.
  Applies to subsequent searches, no re-embedding.
- **`query`:** hybrid fusion from two modalities: FTS5 (keyword) and vec0
  (semantic, when an embedding engine is configured). The two ranked lists are fused
  with Reciprocal Rank Fusion (RRF): each result's score = Σ weight / (k + rank) per
  modality, then normalized so the top result is 1.0 (range 0..1). `rrfK=60` (default),
  `ftsWeight=1`, `vectorWeight=1` (default 1:1). When no memory engine is configured, search
  degrades to FTS5-only, carries the `warning` that names the remedy, and never crashes. The FTS5 MATCH expression is constructed per
  query (plan C Wave 1): stopwords are stripped and the remaining content tokens joined
  with AND when there are ≤4 (precision), with an OR fallback — all query tokens plus
  quoted adjacent-token bigram phrases — whenever the AND under-matches (zero rows,
  fewer rows than terms, or fewer than the requested limit); longer queries keep the
  plain OR join of all tokens. Punctuation never reaches the FTS5 grammar. A
  `file#section` query matches the file name as an ordered phrase in `source_file` and the
  section as a phrase, then keeps only rows whose path is that file (the typed name, or a
  path ending in it after a `/`). So `ferry-notes.md` never picks up `ferry/notes.md` or
  `notes-ferry.md`. The section may be written as a slug (`#coastal-duties`) or the way the
  heading reads (`#Coastal duties`). When no row in the bank carries that file and section,
  the query is searched as ordinary text instead, so a question that happens to follow
  `file#` still gets keyword matches. A `.txt` file is chunked as plain text (a `#` or
  ```` ``` ```` line is just text), so it never has sections: `notes.txt` anchors the file,
  and `notes.txt#install` is searched as ordinary text. The rows an anchor matched lead the response ahead of
  anything the vector leg found for the path string. A row that both legs rank first stays first: the `sourceLambda` sibling boost
  reorders the rows below it and never lifts a neighbour above it.
- **`close_workspace`:** `keep` is an array of hashes to promote, or
  `["all"]` to promote every entry in the workspace. It then deletes the workspace
  context entirely — entries not kept are gone.
- **Workspace lifecycle record:** `initialize_workspace` inserts an `Active` row into
  the `workspaces` table inside `memory.db` (no separate meta DB), carrying the `agentId`
  and `name` it was given as provenance; consolidate marks it `Closed` and discard marks
  it `Discarded`, both with `closed_at`, so the record says which trigger ended it. A
  workspace begun but never finished stays traceable after a crash.
- **`trigger_maintenance(action=memory_cleanup)`:** `dryRun=true` (default) only lists candidates; pass `dryRun=false`
  to delete. An entry is a candidate only when it carries a per-entry TTL, its rating is
  below the sweep threshold (default 0.3) *and* its age exceeds that TTL. `shared` entries
  are never swept, and the delete stays inside the `project` scope it enumerated — a
  same-hash row in an active workspace or a custom context is not collateral.
  Counter-intuitive but worth knowing: the rating is only recomputed when a search returns
  the entry, so an entry nothing ever searches keeps its starting 0.5 and never becomes a
  candidate, while searching an entry older than ~26 days is what drops it under the
  threshold. `rating` does not affect search ranking.
- **Background reaper:** the same sweep also runs unattended on HTTP/S hosts, and it is
  **ON by default** — every 24 h it sweeps each project and *deletes* (never a dry run).
  It is the one background service that destroys data, so it has a kill switch:
  `racmem settings maintenance sweep disable`. `racmem settings maintenance sweep list` reports the whole policy —
  `enabled: True  interval: 24 h  threshold: 0.3` — and `settings maintenance sweep interval-hours {1..8760}`
  retunes the cadence live, no server restart needed. The kill switch fails safe: any
  casing of `false` in `sweep.enabled.global` disarms it, and only an explicit `false`
  does — an absent or unreadable row leaves the reaper armed. Nothing without a per-entry
  TTL is ever a candidate, so a bank that has never called `update_memory` has nothing
  to lose. It honours the same per-project access mode `trigger_maintenance(action=memory_cleanup)` enforces at the
  tool boundary: a project not in `full` mode is skipped, not reaped, even while the
  reaper is armed and the pass is running against every other project (see
  [ADR-0025](../adr/0025-the-sweep-reaper.md)).
- **`update_memory`:** sets or clears a TTL only for Memory entries, including transcripts.
  Setting or clearing a TTL on a File or unclassified entry is refused as `not-a-memory-entry`;
  since schema v24 no such row can carry a TTL
  ([ADR-0148](../adr/0148-bank-guards-memory-only-ttl-and-the-kind-domain.md),
  [ADR-0150](../adr/0150-clearing-a-ttl-is-memory-only.md)). Without a TTL an entry can never be
  swept.
  `ttlDays` is 1..36500, or `null` to clear it; `0` is rejected. A TTL is necessary
  but not sufficient: fresh entries start at rating 0.5 against a 0.3 threshold, so
  `ttlDays=7` does not expire an entry at age 30. The returned `canEverExpire` reports
  whether the rating gate is already met. An unknown hash — or one owned by another
  project — is refused as `unknown-hash`. Side effect: an entry carrying a TTL leaves
  `trigger_maintenance(action=memory_sharing)` excludes it unless that call passes `includeTtlRows`.
- **File watching:** watching is enabled per project (or `*`) with
  `racmem settings watch enable|disable {project-id|*} {true|false}`, restricted to a scope
  allowlist (`settings security scope add|remove|list`) and a concurrency cap (`settings watch
  concurrency {project-id|*} {1..16}`, default 4) — all CLI-only, except `watch registered`,
  which stays top-level. Quote the `*` wildcard in the
  shell (`'*'`); an unquoted `*` expands into the current directory's files and the CLI
  reports each as an unrecognized argument. The `settings watch` family CONFIGURES watching —
  registrations are created by agents via `add_watch`; `settings watch list` prints the
  config per target in block format (`target: <id>  enabled: ..  concurrency: ..  scope:`,
  one path per line, `(none)` when empty — `enabled: true` means watching is enabled for
  that target, not that a watch is registered), `watch registered [{project-id}]` lists
  the persisted registrations (project, path, registered, lastChange; live state stays on
  `get_watch_status`), and `settings watch remove {project-id|*}` deletes a target's config rows
  (`'*'` clears only the global config; a file-name ghost row — written by an unquoted `*` —
  is removed individually, e.g. `settings watch remove CLAUDE.md`). `add_watch` registers a
  file or directory and returns immediately (the initial scan runs in the background —
  status reports `scanning`); a registration becomes live — watcher started, initial scan
  queued — when the watch loop next reconciles. A change this process made wakes that loop at
  once (an `add_watch`, a `remove_watch`, or a server-side write of a watch-enabled setting); a
  registration another process made is seen by the registration poll, which runs about every 10
  seconds (10 s is the delay between passes, not a deadline); an exact re-add of an
  already-watched path is a no-op (`absorbedBy` in the result names it). **No overlapping watches**
  (docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §2.2/§5.5): a path already covered
  by an existing watch is refused (`watch-overlap:`, naming the covering watch — nothing is
  written); registering a broader watch instead prunes every watch it contains (registration
  row + fingerprints removed, listed in the result's `pruned`) — already-ingested entries are
  kept, and the broader watch's catch-up scan re-covers them (idempotent, hash-skip cheap).
  `get_watch_status` lists every registered watch with live state
  (`scanning`/`healthy`/`retrying`/`stopped`), last error and last sync, and the files its
  digests could not index: `skippedCount` is exact, `skipped` lists the first 20 by path with a
  reason (`unsupported-type`, `binary`, `unparseable`, `failed`: its digest kept failing). A file of a type no corpus takes has no
  stamp, so every catch-up looks at it again. A file whose content ingest refused, or a `failed` one, keeps a skip
  mark: it is retried when it changes, on a full scan, and once after a server start. A file leaves the list once it
  indexes, is deleted, or is excluded. It
  is available in every access tier. `remove_watch` stops and unregisters; a non-existent watch is a
  no-op, and the result's `removed` says which happened. Registration failures surface as `watching-disabled:` / `path-outside-scope:` /
  `path-not-found:` / `watch-overlap:` tool errors; watch failures never fail the server.
- **Healing a missed change:** a watch's catch-up scan re-queues a file whose mtime or size no
  longer matches the fingerprint recorded at its last digest — not only a file changed while the
  server was stopped; a running server can miss a live event too (a `git checkout` burst, a
  digest that failed, a watch stopped after five retries). Catch-up runs on restart, once every 5
  minutes for every watch that has not stopped, and right away when a watch's first digest
  succeeds after a failure ([ADR-0121](../adr/0121-restart-catch-up-compares-each-file-with-its-own-fingerprint.md)).
- **Buffer overflows:** a burst that fills a watcher's event buffer drops events. The overflows of
  one watch collapse into one warning (event 299, with the count) and one changed-files scan after
  a fixed 2-second window. If that watch is scanning, the rescan waits for the scan to end; a stopped
  watch gets none. The buffer size is the global setting `watch.buffer-size.global`, in bytes: 65536 by
  default, clamped to 4096-65536, read when a watcher starts, and used only on Windows. No
  `settings watch` command writes it; it goes through the settings endpoint
  ([ADR-0143](../adr/0143-watcher-overflow-is-one-debounced-rescan.md)).
- **`ai-raccoon.ignore`:** an optional gitignore-subset exclude file at the root of a watched
  directory (or an `ingest` call's directory root) — `<root>/ai-raccoon.ignore`, one file
  per root, never discovered in subdirectories; an `ingest` directory root without its own
  file falls back to the same ancestor resolution as a single-file ingest. An explicit
  `ingest` call for one file has no walk root of its own, so it resolves one: the containing registered watch if the path falls under
  one, else the ingest-scope allowlist entry that admits it, else the file's own parent directory
  as a last resort — and the same rule applies whether the file routes to memory or to the code
  corpus. Syntax: `*` (one path segment), `**` (zero or
  more segments), a trailing `/` for a directory pattern (matches the directory and everything
  beneath it), a leading `/` (or any `/` elsewhere in the pattern) anchors it to the root — a
  pattern with no `/` at all matches at any depth; `#` comments and blank lines are inert; no
  `!` negation in v1; case sensitivity follows the host OS. A matched file is never
  fingerprinted or chunked; a file that was already indexed before a matching rule appeared has
  its stale chunks removed (and its fingerprint cleared) the next time its watch digests it or
  its watch rescans. Editing the ignore file itself triggers a full re-scan of that watch. The
  ignore file is never matched against its own rules. A commented starter covering the
  five universal noise families (eval corpora, snapshot harnesses, coverage/perf reports,
  checklist transcripts, vendored mirrors) lives at `docs/reference/ai-raccoon-ignore-template.ignore` —
  copy it to a new watched root and delete what does not apply, rather than extending
  the built-in deny set, which would silently change ingest for every project.
- **Deferred writes:** until an engine is configured, writes are stored deferred
  (`get_statistics(section=store).pending > 0`) and become searchable after the background job embeds them.
- **A row that cannot embed** is retried on its own, not with its batch, and after three failed
  attempts it is abandoned: no background drain or migration selects it again,
  and event 444 names it. It still counts in `get_statistics(section=store).pending`, because it is not embedded.
  Rewriting or re-ingesting it gives it a fresh row; switching the embedding model resets every
  row's attempts. An engine that cannot answer at all fails the pass instead and charges no row
  ([ADR-0119](../adr/0119-poison-memory-rows-are-isolated-and-abandoned.md)).
- **`get_statistics(section=engine)`:** project-scoped, except the reserved `__self_metrics__` project id (an
  exact, case-sensitive match), which returns the bank-wide series instead and needs no
  registration; any other unregistered id, `__SELF_METRICS__` included, is refused with
  `project-not-registered` (a per-tenant whole-bank scope is still deferred). The
  `series` list is derived from the server's tool inventory plus the nine
  `query` phases (`search.open`, `search.embed`, `search.fts`, `search.vector`,
  `search.fusion`, `search.affinity`, `search.adjustment`, `search.snippets`,
  `search.bump`) — not from what happens to be
  in the metrics table — so a tool or phase that has never been recorded still appears,
  at `count: 0`, rather than being omitted. `bucketMinutes` wider than `windowMinutes`
  is never an error: it clamps to the window and the series returns one averaged point.
  A window with no measurements is an empty series (every `count: 0`), never an error.
  Maintenance-job series (`job.<name>.duration_ms` on every completed run, `job.<name>.rows` for a
  job that reports an outstanding-row count) are bank-wide, not project-scoped, so they only
  appear in the whole-bank self-metrics report — same surface as `metrics.dropped` (#477).
  Three more series recorded as measurements beside their log line (WP11, "log-values-as-metrics"):
  `drain.<memory|code>.rows` and `drain.<memory|code>.duration_ms` (an embed-drain pass, EventId
  1003) and `search.query.truncated_tokens` — how many tokens a search query ran OVER the
  embedding window, `tokens - maxTokens` (EventId 426) — are bank-wide like `job.*` — neither a
  drain pass nor the embedding engine's query-trim path has a project id to record under.
  `write.replace.wait_ms`, `write.replace.held_ms` and `write.replace.rows` (a replace-by-path
  transaction, EventId 899) are project-scoped, recorded under the writing project's own id, and
  so appear in an ordinary project's report the same way a tool series does. `wait_ms` is time
  spent waiting for `BEGIN IMMEDIATE` to return; `held_ms` is time from there to
  `COMMIT`/`ROLLBACK`. WP12 moved the chunker (file read, chunk, hash, insert) OUTSIDE the write
  lock — only a short claim transaction (decides which of two racing replaces on the same path
  chunks it) and the prune-and-fingerprint transaction still hold it, each a few statements long
  — so `held_ms` reflects the write itself, never the chunker; a slow chunker under contention now
  shows up as `wait_ms`, not `held_ms`. The claim transaction's own authoritative guard re-check
  can decline (a rare race between two replaces on the same path): that path records `rows = 0`
  with a real `held_ms`, the same `0` the EventId 899 log line reports there. The common no-race
  decline (fingerprint already matches) is checked in an unlocked read before the claim transaction
  and records nothing at all — there is no wait or held time to report.

### Unknown-id rule

An id that a tool cannot act on is handled one of two ways, and which way depends on what kind of
tool it is (see [ADR-0024](../adr/0024-unknown-id-contract.md)):

- **A removal verb is idempotent and reports a count.** An unknown id is a no-op, not an error —
  `delete_memory` returns `0` for the count it would otherwise report; `remove_watch` treats a non-existent watch the same
  way. Calling a removal verb twice on the same id is safe by construction.
- **A state transition refuses an id it cannot act on.** `share_memory` and the workspace family
  (`add_memory` with `workspaceId`, `get_workspace_status`, `close_workspace`)
  return a typed refusal (`unknown-hash` / `unknown-workspace`, see
  [Error shapes](#error-shapes)) instead of silently doing nothing — there is no well-defined
  "already done" state for promoting a hash that was never written or writing into a workspace
  that was never begun.
- **An unregistered `projectId` is refused on every call, reads included, not silently founded.**
  ADR-0089 decision 3, amended by ADR-0127: a call is refused (`project-not-registered`, see
  [Error shapes](#error-shapes)) unless the id is registered (`save_project_id_token` or `racmem project id register <id>`) or the bank already holds rows
  for it (a legacy id, which keeps working with a one-time warning, EventId 433). Reads never
  register an id; until a project-ids repair finishes, a write under an unregistered raw-text id
  still registers it. The only calls that pass without a registered id are `save_project_id_token`,
  `get_project_id`, and `get_statistics(section=engine)` under
  `__self_metrics__`.

### `capacity` semantics

`reserved` is not a fixed entitlement — it's `cap ÷ (number of projects currently
holding at least one queued row)`, recomputed fresh on every meta read
(`PromotionQueueService.GetMetaAsync`, `PromotionCapacityPolicy.CapacityFor`). The
denominator moves: it shrinks as unrelated projects' rows drain out of the queue and
grows the moment another project proposes its first row, so `reserved` for a project
that hasn't changed its own usage can still go up or down between two calls.

`borrowing: true` means "using more than the current fair share," not "at risk of
eviction." Eviction is a wholly separate rule — `PromotionCapacityPolicy.NeedsEviction`
fires only when the queue's total row count exceeds the total cap, regardless of which
projects are borrowing. A project can sit at `borrowing: true` indefinitely as long as
nobody pushes the total over cap.

**Worked example** (cap = 1000):

1. One project (`p1`) has proposed 400 rows. It is the only occupant, so
   `projectCount = 1`, `reserved = 1000 / 1 = 1000`. `p1` shows `reserved: 1000, used:
   400, borrowing: false` (400 ≤ 1000).
2. Four unrelated projects each propose one row. The queue now has 5 occupying
   projects and 404 total rows (well under the 1000 cap, so no eviction fires).
   `projectCount = 5`, `reserved = 1000 / 5 = 200`. Without `p1` proposing or
   discarding anything, its next meta read shows `reserved: 200, used: 400,
   borrowing: true` (400 > 200) — the same 400 rows, a smaller fair share, because
   four other projects showed up.

> **Evidence:** `src/AiRaccoon.Core/Memory/PromotionCapacityPolicy.cs:12-35`
> (`ReservationFor`, `NeedsEviction`, `CapacityInfo`),
> `src/AiRaccoon.Infrastructure/Promotion/PromotionQueueService.cs:138-150`
> (`GetMetaAsync`, `projectCount` = occupying projects)

## Prompts (2)

| Prompt | Purpose |
|---|---|
| `memory-usage-guide` | Ritual, in order: pass `projectId` and `sessionId`; **search memory first** (2-3 query formulations) and escalate to web/code search only by result, writing findings back and citing source paths; close the loop with `record_usage`; write facts into committed memory or a workspace outbox; promote with `share_memory`; mirror a directory with `add_watch`; `projectId=shared` for documents outside any repository. Mechanics live in each tool's description and parameter schema. |
| `workspace-consolidation-guide` | Ritual: list the outbox, promote durable facts, drop noise. |

## Contexts

| Context | Meaning | Synced? | Swept? |
|---|---|---|---|
| `shared` | curated cross-project knowledge — only via `share_memory` | yes | exempt |
| `project:<project-id>` | committed, durable project memory | yes | yes |
| `workspace:<workspace-id>` | sandboxed workspace scratch (outbox) | never | no |
| custom | user-defined labels (`docs:api`, …) | yes | project sweep only |

## Access modes

Three-tier access control (FR-NM-2), enforced at the tool boundary:

| Mode | Reads | Writes | Destructive (delete, sweep, consolidate) |
|---|---|---|---|
| `ro` | ✓ | ✗ | ✗ |
| `rw` (default) | ✓ | ✓ | ✗ |
| `full` | ✓ | ✓ | ✓ |

- The **global default** is `rw`.
- The global default is set with `racmem settings security access default set {ro|rw|full}`
  (row `access.mode.global` in the settings table; unset resolves to `rw`).
- A **per-project override** is stored in the settings table under
  `access.mode.project:<id>` — it takes precedence over the global setting.

## Environment variables

| Variable                  | Purpose                                                                                                                             |
|---------------------------|-------------------------------------------------------------------------------------------------------------------------------------|
| `AIRACCOON_DB_PASSPHRASE` | SQLite encryption passphrase (page-level via SQLite3MC, SQLite3MC.PCLRaw bundle, default cipher chacha20/sqleet; unset = plaintext) |

Beyond that, the only other environment variables read are the `OTEL_*` ones the
OpenTelemetry SDK itself reads for OTLP export (serve/HTTP mode only, opt-in) —
notably `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_PROTOCOL`,
`OTEL_METRIC_EXPORT_INTERVAL`, and `OTEL_METRIC_EXPORT_TIMEOUT` —
see [OTLP export](#serve-mode) below and [ADR 0009](../adr/0009-otlp-export.md) for the
current set and behavior rather than treating this list as exhaustive.
`OTEL_SERVICE_NAME` is read by the SDK but has no effect here: `service.name` is a
fixed product identity (`ai-raccoon`) that this codebase's own resource registration
always wins over.

All other configuration (access modes, embedding engine, retrieval alpha, sweep,
sync, watch) lives in the settings table and is changed with the CLI verbs below —
environment variables are not read for that runtime configuration (single-channel
ruling). Secrets (OpenAI API key, S3 access/secret keys or the Azure Blob connection
string) are stored in the settings table (encrypted at rest when a passphrase is set),
never in the environment and never in tracked files.

## Command-line options

The server parses its own arguments (System.CommandLine 2.0.10) before the host
builds. Launch-identity flags are CLI-only; a verb runs a one-shot config command
against the bank (results to stdout), bare `racmem` (with optional launch flags)
runs the server. A server-routed verb (`settings …`, `model …`, `watch registered`,
`noise entries`, `repair`, …) reaches its backend the same way the proxy does:
attach-or-start behind a cryptographic proof of backend identity
([ADR-0128](../adr/0128-refuse-unproven-backend-without-private-fallback.md),
retaining the identity protocol from ADR-0106). A proven listener on `--port` is
attached to. Connection refusal permits startup there. Failed proof causes
refusal without starting another backend. An inconclusive probe never permits
startup, but valid identity proof can still permit attachment. A shared backend (whether attached to or just
started) is shared and outlives the command under the 4h idle watchdog, so the command
says so on stderr and names how to stop it:
`ai-raccoon: the backend on port <n> keeps running after this command exits, under its
own idle timeout — stop it with racmem serve --restart --port <n>`.

| Option | Values | Default |
|---|---|---|
| `--transport` | `proxy`, `http` (`stdio` and `https` are rejected at parse) | `proxy` |
| `--data-root <path>` | any (`~` expanded) | `~/.ai-raccoon` |
| `--install-scope` | `user`, `project` | `user` |
| `--port <n>` | `1`-`65535`; `0` (random free port) is `serve`-only | `7721` |
| `--quiet` | flag | off |
| `--log-level <level>` | `trace`, `debug`, `information`, `warning`, `error`, `critical` | `warning`, from `AIRACCOON_LOG_LEVEL` when the flag is absent |

`--attach` no longer exists — root and `serve` spellings alike; passing it is an
unrecognized argument (exit 11, `Usage.Unparseable`). Attaching is no longer opt-in
because it is no longer unconditionally trusted: a listener earns it by proving
possession of this root's `identity-key` first (ADR-0106 §D1/D2).

`proxy` is the default and the zero-config path
([ADR 0020](../adr/0020-always-on-http-stdio-proxy.md)): bare `racmem`
opens no bank, resolves no encryption key, and loads no embedding model. It probes the
configured port and, when a listener there proves it holds this root's identity key
over a bounded `POST /identity/prove` challenge, attaches to it and starts nothing —
this process never dials `/mcp` on an unproven listener, so a process that merely
holds the configured port cannot receive the loopback token or a tool payload
([ADR 0106](../adr/0106-attach-or-start-with-backend-identity-proof.md), F70). Only connection refusal permits starting `racmem serve --port <configured>`.
The launcher rechecks the three-state probe immediately before starting; an
inconclusive result is not an absent listener. Failed proof, including failure
of a listener returned by a new shared start, causes exit `50` (`Server.Unproven`)
and never starts a private fallback. The existing server remains untouched.
A shared backend serves other clients and outlives this proxy under its idle
watchdog. Reopening repeats acquisition against the configured port.

No tool method is named in the proxy, so a new tool needs no proxy change.
Ordinary startup failure exits `63` (`Reach.BackendUnavailable`); failure to prove
identity preserves the proof reason and names the configured endpoint. Both
paths write a diagnostic to stderr, including under `--quiet`.
A `--port` the proxy cannot dial (`0`, or outside 1-65535) is a bad
value, not an unavailable backend: it exits 13 (`Usage.UndialablePort`) before anything is spawned, and so does a
settings verb given one. A separate, earlier refusal applies before any of this: **F39**
— a `--data-root` that resolves to neither the default root nor an existing bank
refuses before the proxy ever probes a port or spawns a process, with exit `31`
(`ErrorCode.Bank.NoBank`) and a line naming the typo-check remedy
(`ai-raccoon: no bank exists at '<path>' — create it with 'racmem --data-root <path> serve', or check --data-root for a typo`; a project-scope launch adds `--install-scope project` before `serve`);
the default root keeps its unconditional bootstrap. The stdio and https transports were removed outright
([ADR-0104](../adr/0104-remove-the-stdio-full-server-mode.md)): on a bare
launch the removed `stdio` value exits 14 (`Usage.RemovedTransport`) with a
hint naming the proxy and `serve`, and `https` exits 14 too; after `serve`, which takes
no `--transport` at all, the option is unparseable (exit 11, `Usage.Unparseable`). A bare `--transport http`
still parses but launches the proxy like any bare run. Full servers come
only from `serve`.

`--quiet` sends Warning and above from the *serve* host to a file beside the bank instead of
stdout/stderr: `~/.ai-raccoon/quiet.log` at the default user scope, or
`<data-root>/.ai-raccoon/quiet.log` at project scope, the same directory `memory.db` lives
in (`HostLogging.Configure`, `QuietLogging.LogFilePath`,
`SqliteConnectionFactory.BankPathFor`). Warning is the default floor, not a hard one:
`--log-level debug` (or `AIRACCOON_LOG_LEVEL=debug`, which the flag overrides) lowers it. A value
that is not one of the six level names stops the run with exit `11` (`Usage.Unparseable`) and one
stderr line, and writes nothing. Nothing from that host, not even a warning,
reaches stdout or stderr in this mode, so a `--quiet` server that fails to start or
misbehaves (e.g. an invalid `OTEL_EXPORTER_OTLP_ENDPOINT`) leaves no trace on the
console — check `quiet.log` first. The file is append-only and never rotated; it
accumulates for the life of the installation.

`--log-level` sets the console's floor too, so the console is quiet unless you ask for more and a
louder run needs no second switch. With no level named by the flag or `AIRACCOON_LOG_LEVEL`, the
console keeps `Warning` — the same floor as the quiet file — so the transport chatter of a relayed
request (`System.Net.Http.HttpClient` Information lines) stays off the terminal. Two levels stay
separate: this one is fixed before the host starts, while the bank log sink's floor is
`logs.minimum-level.global`, read on every flush pass (ADR-0156).

The proxy keeps the console floor too: a bare launch goes through
`AppRunner.ConfigureCliLogging`, so with no level named its console is `Warning` and above — the
`System.Net.Http.HttpClient` relay lines are gone there as well. It writes that console to stderr,
and `--quiet` swaps it for the same quiet file the `serve` backend uses; the one line that says the
backend could neither be reached nor started is *written* to stderr rather than logged, so
`--quiet` cannot silence it. A proxy that cannot get a backend says so on the console either way.
The `serve` backend it spawns inherits `--quiet` too, so the backend's own logs land in
`quiet.log`.

### Client compatibility

Two floors bound the removal (see [ADR-0104](../adr/0104-remove-the-stdio-full-server-mode.md)
for the full contract). Going forward, a client must never pass the removed `stdio`
or `https` values: the first release carrying the removal (after 1.41.2) rejects
both at parse, so any launcher still passing them gets exit 14 (`Usage.RemovedTransport`) on a bare
launch, with a hint, instead of a server (exit 11, `Usage.Unparseable`, when it follows `serve`). A bare spawn with no `--transport` at all speaks MCP
over stdio through the proxy and needs no extra args. Going back, that same bare
spawn works against any server from 1.6.0 on, the release that made bare launches
proxy ([ADR-0020](../adr/0020-always-on-http-stdio-proxy.md)). Older servers predate
the proxy and cannot serve a flagless child.

### Serve mode

Since ADR-0020, `serve` is also the backend launched by the default proxy.
The proxy attaches after identity proof, or starts on the configured port after
confirmed connection refusal. It closes its sessions at exit but leaves the
shared server running under the idle watchdog. Failed identification refuses
acquisition without creating another backend ([ADR-0128](../adr/0128-refuse-unproven-backend-without-private-fallback.md)).
This section describes `serve` itself, whether started by the proxy or by hand.

`racmem serve` is the HTTP mode as a first-class verb: it forces the http
transport, applies a 4h idle watchdog (`--idle-timeout 90s|30m|4h|1d`, `0`
disables), prints the bound URL to stdout, and stays in the foreground —
background it with `racmem serve > serve.log 2>&1 &` (POSIX). A busy port
tries the identity proof before anything else: a listener that proves it
holds this root's `identity-key` is attached to, and `serve` exits `0`
without ever opening the bank — the owning process keeps the watchdog. A
listener that cannot prove — a foreign process, or an racmem serving
another root — is refused with exit code `50` (`Server.Unproven`) and a line naming the remedy
(stop the listener yourself, or pass `--port 0` for a private one); nothing
is asked to stop and nothing is joined
([ADR-0106](../adr/0106-attach-or-start-with-backend-identity-proof.md),
reverting [ADR-0105](../adr/0105-private-spawn-is-the-launch-default.md)).

`serve --restart` cycles a proven server instead of attaching to it
(ADR-0022). Cycling is needed on exactly one path — an update: `dotnet tool
update` replaces the binary while the always-on backend keeps the old assembly
loaded, so every later client attaches to the stale one. `--restart` proves
the listener, then asks it to stop over `POST /shutdown` (token-guarded,
POST-only), waits for the port to free, then serves in its place; with
nothing listening it is a plain `serve`. A listener that cannot prove is
refused before the token file is even read, with exit 50 (`Server.Unproven`) and a line naming
the manual stop (`racmem serve observability pid --port <n>`, then serve
again) — never the token it would have sent, and never a flag that no longer
exists ([ADR-0106](../adr/0106-attach-or-start-with-backend-identity-proof.md)
D1/D2, reverting F70/K1's `--attach`-shaped trust decision from
[ADR-0105](../adr/0105-private-spawn-is-the-launch-default.md)). The stop gets
10s in total — the host's stated `ShutdownTimeout`,
shared by in-flight calls and every background service, not a per-call
guarantee — after which what is left is aborted and the proxy's documented
at-least-once retry re-issues it against the new backend. The port is then
given 20s to free.

`--restart` kills no process and never falls back to attaching. Every way the
cycle can fail exits `52`, `55`, `51`, `44`, `42`, or `43` with a line naming the port and the
manual escape:
the server refuses our token (`Server.RestartTokenRefused`, 52 — it serves another data root), it has no
`/shutdown` (`Server.TooOldToRestart`, 55 — too old to be cycled — the first update *onto* this version still
needs the old process stopped by hand), our data root holds no token to
present (`Server.NoToken`, 51 — nothing is asked to stop), the port is still held after the bound (`Port.RestartTimedOut`, 44), or
another start won the port while this one was binding (`Port.LostDuringRestart`, 42) — or the port gave the probe no answer at all (`Port.HeldUnanswered`, 43). The restart proves the
listener before anything else ([ADR-0106](../adr/0106-attach-or-start-with-backend-identity-proof.md)
D5): one that cannot prove this root's identity key receives only the probe and
the challenge — no `/observability` read, no token, no shutdown — and is refused
with exit code 50 (`Server.Unproven`) and a line naming the manual stop. A proven listener that does
not identify as an racmem over `/observability` is refused the same way.

`/mcp` and `/shutdown` require `X-AiRaccoon-Token` or `Authorization: Bearer
<token>` (the Bearer envelope added 2026-08-09, see
[ADR 0020](../adr/0020-always-on-http-stdio-proxy.md) §"Amendment
2026-08-09"): before binding, `serve` mints a random token — and, since
[ADR-0106](../adr/0106-attach-or-start-with-backend-identity-proof.md), the
per-root `identity-key` a listener signs the proof with — into the **bank
state directory**: the data root itself for a user-scope install, or
`<dataRoot>/.ai-raccoon` for a project-scope one (0600, exclusive create,
reused across restarts). A project-scope install's legacy top-level
`<dataRoot>/mcp-token` is migrated into the state directory once, on the
first current binary to open that root, and only when it is owned by the
current user and not group/world readable or writable; user-scope paths are
unchanged (F49). Every request to `/mcp` or `/shutdown` must present the
token — the proxy reads it from the state directory after a successful
attach or start and sends `X-AiRaccoon-Token` automatically. An
unauthorised call gets one of two 401 bodies: one naming the headers when no
credential was sent at all, one saying the presented value does not match when
it was — the difference matters because an unexpanded `${AIRACCOON_MCP_TOKEN}`
placeholder is a *present* credential, and the first wording would tell you to
add the header you just added. Neither body names anything the other does not.
`/observability` stays unauthenticated by design (it returns a PID, the binary
version and OTLP on/off state, nothing that touches the bank). Every HTTP endpoint
is a `serve` host now: a bare `--transport http` launch proxies instead of serving,
so the ungated direct launch is gone with the removal, and `/shutdown` exists only
on token-gated `serve` hosts (see [SECURITY.md](../../SECURITY.md)).

`serve --mcp-entry [--format hermes|claude|all]` prints the client config
entry for the actually-bound URL, now with a `headers` map carrying
`X-AiRaccoon-Token: ${AIRACCOON_MCP_TOKEN}` alongside the URL — a
placeholder, never a live token. Keep stderr out of the entry file:
`racmem serve --mcp-entry > entry.json 2> serve.log &`. One long-lived
HTTP server replaced the old per-connection stdio processes (removed outright,
see [ADR-0104](../adr/0104-remove-the-stdio-full-server-mode.md)) and lets the
background extraction and bank-maintenance hosted services actually
fire. Turning that entry, or `hermes mcp add`'s own auth prompt, into a
connection that actually authenticates is the advanced path below.

#### Direct HTTP access (advanced)

Bare `racmem` (the proxy) is the default, handles the token itself, and
needs none of what follows. Connecting a client straight to `serve`'s URL,
bypassing the proxy, is still genuinely useful for two narrower cases: a
client that cannot spawn a process at all (a containerised or remote client,
a gateway reaching in over a tunnel), and bisecting a **proxy** failure.
When bare `racmem` itself is what is broken, start a `serve` on a scratch
port and `curl` it directly. That split is the diagnostic you reach for exactly
when the default is down.

Every incantation below uses single quotes, or an unquoted `$(...)` meant to
expand immediately, around the token — `--header "X: ${VAR}"` in double
quotes is expanded by *your own shell* before the CLI ever sees it, silently
storing an empty or corrupted value. That footgun sits directly in the
copy-paste path, which is why it is worth avoiding by construction rather
than by care.

**1 — Hermes, via the CLI's own auth prompt.** The token lands in
`~/.hermes/.env`, never in `config.yaml`:

```bash
racmem serve > serve.log 2>&1 &
hermes mcp add ai-raccoon --url http://127.0.0.1:7721/mcp
#   "Does this server require authentication?" -> y
#   "API key / Bearer token"                   -> paste the output of: cat ~/.ai-raccoon/mcp-token
```

`hermes mcp add` only prompts when the `.env` key for this server is empty —
a retry against a *different* `--data-root` (a different token) gets a
silent 401 with no prompt the second time round; edit the `.env` line by
hand or start from a fresh profile.

**2 — Hermes, via the printed entry.** Paste `entry.json` under
`mcp_servers` in `~/.hermes/config.yaml`, then add the one `.env` line the
placeholder resolves against:

```bash
racmem serve --mcp-entry > entry.json 2> serve.log &
echo "AIRACCOON_MCP_TOKEN=$(cat ~/.ai-raccoon/mcp-token)" >> ~/.hermes/.env
```

**3 — Claude Code.** Verified against the installed CLI: `${VAR}` expansion
in `.mcp.json` covers `command`, `args`, `env`, `url` and `headers`, and
`${VAR:-default}` works. An unset variable is not a hard failure —
`claude mcp list` prints a warning, but the connection still fires and sends
the literal `${AIRACCOON_MCP_TOKEN}` string, which the server's 401 then
names. Export the variable before adding the server, and single-quote the
header so *your* shell leaves the placeholder alone for Claude Code to
expand. Use `--scope local` (the default) or `--scope user` — **never
`--scope project`**, which writes `.mcp.json`, the one file a repo is likely
to commit; `local` and `user` both write `~/.claude.json`, which is per-user
and untracked:

```bash
export AIRACCOON_MCP_TOKEN=$(cat ~/.ai-raccoon/mcp-token)
claude mcp add --transport http --scope user racmem http://127.0.0.1:7721/mcp \
  --header 'X-AiRaccoon-Token: ${AIRACCOON_MCP_TOKEN}'
```

None of the three commands above has been run by this change — the gate
that makes `Authorization: Bearer` and the `${AIRACCOON_MCP_TOKEN}`
placeholder real ships in a parallel lane. Treat all three as
**untested-by-you**: the proof is
[the regression-fix plan](../plans/2026-08-09-http-token-clients.md)'s own
§E integration gate, run against a live `serve`, not this doc.

`serve observability <counters|trace|otlp|pid> [--port <n>]` prints a ready-to-run
diagnostic command for the **running** server, with its process id filled in. It
does not start or touch a server: it reads the PID from `GET /observability` on
the loopback port (default `7721`), so the value cannot go stale, and it returns
the owning process's PID even when the server it dials was itself started by an
attached `serve`. The verb never opens the bank, resolves the encryption key, or
loads the embedding engine.

| Kind | stdout |
|---|---|
| `counters` | `dotnet-counters monitor -p <pid> --counters AiRaccoon.MemoryTools,AiRaccoon.PromotionQueue,AiRaccoon.Background,System.Runtime,System.Net.Http` (every meter in the server's metric registry); the CLI appends the list, so the ready command covers the server's own instruments directly. The previous form, bare `dotnet-counters monitor -p <pid>`, showed `System.Runtime` only and missed the AiRaccoon meters. Appending the flag by hand is no longer required |
| `trace` | `dotnet-trace collect -p <pid> --providers AiRaccoon.MemoryTools,AiRaccoon.Background,Microsoft.AspNetCore,System.Net.Http` |
| `otlp` | the OTLP endpoint the server exports to; the protocol goes to stderr |
| `pid` | the bare process id, for composing with other tools |

Exit codes: `0` success; `61` (`Reach.NothingListening`) nothing listening on the port;
`56` (`Server.TooOldForObservability`) the server predates the endpoint; `41`
(`Port.ForeignListener`) the port is held by a foreign listener; `58`
(`Server.OtlpNotEnabled`) `otlp` was asked for but the server has no OTLP export
configured. `--port 0` is a parse error — unlike
`serve --port 0`, there is no "any free port" to dial. Failures write nothing to
stdout, so command substitution yields an empty string rather than an error message.

OTLP export is **serve mode only**. The removed stdio servers were per-connection
processes on a short recycle, too short-lived for a batch exporter to be worth
its schedule delay and shutdown grace; the `serve` backend that replaces them lives
long enough for export to make sense. Since ADR-0020 that scope covers nearly
all traffic: the default `proxy` transport forwards every call to a `serve`
backend, so instrumentation now reaches whatever a client does, not only
callers who opt into `serve` directly. The proxy itself wires no exporter and
propagates no `traceparent` — it records nothing, so there is nothing of its
own to export, and the server it forwards to stays the trace root. It is
opt-in and configured only through the standard `OTEL_EXPORTER_OTLP_ENDPOINT` /
`OTEL_EXPORTER_OTLP_PROTOCOL` variables, read at host-build time; unset means
no exporter is constructed. Exported: the
`AiRaccoon.MemoryTools` meter and ActivitySource, the `AiRaccoon.PromotionQueue`
meter, and the built-in `System.Runtime` meter. See
[ADR 0008](../adr/0008-live-pid-discovery-for-monitoring.md),
[ADR 0009](../adr/0009-otlp-export.md), and
[ADR 0020](../adr/0020-always-on-http-stdio-proxy.md).

Config verbs (each writes settings rows in the bank's settings table; the running
server hot-reloads them). This section covers the memory/embedding/retrieval/sync verbs
inline; [cli-reference.md](cli-reference.md) is the complete verb tree, including
`settings maintenance noise`, `settings search guard`, `settings metrics`, `repair`, `doctor` and
every exit code.

`settings` is grouped by the question an operator is asking — `security`, `model`, `search`,
`sync`, `watch`, `maintenance`, `metrics` — and holds configuration only (ADR-0076, ADR-0167). A
verb that reads a table `settings` does not own, or that performs an operation rather than a
settings write, stays at the top level: `racmem watch registered` (reads the watches table),
`racmem extract prune` (deletes `promotion_queue` rows), `racmem noise entries` (reads
`noise_entries`), `racmem model embedding set` / `racmem model code set` (start a re-embed or
invalidate rows), and `racmem encryption` / `racmem serve`.

A parameter is one command with its value as the argument, and `list` is the only read verb; `list`
with no target prints every target. A listed description is one line of at most 107 characters —
the detail is in [cli-reference.md](cli-reference.md).

```bash
# settings security: the two server-enforced refusals. `access` bounds what a caller may do to a
# project's rows; `scope` bounds which disk paths the server may read (empty by default).
racmem settings security access default set {ro|rw|full}
racmem settings security access default list
racmem settings security access set {project-id|*} {ro|rw|full}
racmem settings security access unset {project-id|*}
racmem settings security access list
racmem settings security scope add {project-id|*} {path}
racmem settings security scope remove {project-id|*} {path}
racmem settings security scope list [{project-id|*}]   # no argument: every target's allowlist

# model: embedding engine selection ('set' stays top-level — it starts re-embedding the whole bank in
# the background, ADR-0076; configuration lives under settings)
racmem model embedding set local [path]
racmem model embedding set openai {model-id} [base-url] [--api-key <key>]
racmem settings model embedding reset
racmem settings model threads {n}       # ONNX Runtime intra-op thread cap; 0 = its default, unset = max(1, logicalCores/2)
racmem settings model device {auto|gpu|cpu|mlx|coreml|cuda [path]}   # auto (default) puts only the bundled model on the GPU (ADR-0108); mlx is bundled-engine + osx-arm64 only (ADR-0110); coreml is bundled-engine + osx-arm64 only, the Neural Engine (ADR-0118); cuda needs a path to a CUDA provider library and applies to every local model (ADR-0112)
racmem settings model list              # memory engine, plus the code engine rows when set

# model code set: the code corpus's own engine — independent settings rows, any manifest
# dimension accepted (vec_code is reconciled to it), no memory-bank re-embed
racmem model code set default   # activates the bundled granite-embedding-small-english-r2 model — the same one memory uses; downloads nothing (ADR-0108)
racmem model code set local <dir>
racmem settings model code reset   # deletes only the code rows

# settings search: the ranking parameters and the two read-path switches
# (full list and defaults, docs/reference/search-parameters.md)
racmem settings search rrfk {n}
racmem settings search fts-weight {n}
racmem settings search vector-weight {n}
racmem settings search source-lambda {0..1}
racmem settings search consolidation {n}
racmem settings search doc-formula {max|sum}
racmem settings search window {max3x100|max5x50}
racmem settings search alpha {0..1}
racmem settings search fusion enable|disable|list   # no-fusion-regression reorder, off by default (ADR-0078)
racmem settings search guard enable|disable|list    # read-path query guard, armed by default (ADR-0040)
racmem settings search guard shadow enable|disable
racmem settings search list   # every parameter with its stored value or default

# settings maintenance sweep: the background reaper — ON by default, deletes expired entries on its
# cadence (default every 24 h). 'sweep disable' is the kill switch; 'sweep list'
# reports the whole policy (enabled, interval, threshold). Interval changes apply
# live, no server restart needed.
racmem settings maintenance sweep enable
racmem settings maintenance sweep disable
racmem settings maintenance sweep interval-hours {1..8760}
racmem settings maintenance sweep threshold {0..1}
racmem settings maintenance sweep list

# settings maintenance noise: the pre-write filter, armed by default. Rejected writes are read
# with the top-level 'noise entries'.
racmem settings maintenance noise enable|disable|list

# settings sync: cloud snapshot sync
racmem settings sync add s3 {url} --bucket {name} [--region {name}] [--object-key {key}] [--cli]
racmem settings sync add azure {container} [--object-key {key}] [--cli --account {name}]
racmem settings sync remove
racmem settings sync list

# watch: file-watcher configuration (registers happen via add_watch).
# 'watch registered' stays top-level — it reads the watches table, not settings.
racmem settings watch enable {project-id|*} {true|false}
racmem settings watch disable {project-id|*} {true|false}
racmem settings watch concurrency {project-id|*} {1..16}
racmem settings watch list
racmem settings watch remove {project-id|*}
racmem watch registered [{project-id}]

# encryption: bank key source (unaffected — the bootstrap path stays on the CLI)
racmem encryption bitwarden [-t <token>]
racmem encryption 1password
racmem encryption list
racmem encryption unset
racmem encryption migrate

# settings maintenance memory: background shared-extraction (serve hosts only — the loop needs a
# long-lived host; default interval 30 min; config changes apply live, no server restart needed;
# propose logs the ranked candidates — path, preview, reasons — to the server log).
# 'extract prune' stays top-level: it deletes promotion_queue rows orphaned by a deleted or
# re-chunked entries row (ADR-0023) — read-only by default, --apply removes, idempotent.
racmem settings maintenance memory enable {true|false}
racmem settings maintenance memory mode {propose|promote}
racmem settings maintenance memory interval {minutes}
racmem settings maintenance memory capacity {capacity}
racmem settings maintenance memory auto-promote-threshold {score|off}
racmem settings maintenance memory exclude add|remove {prefix}
racmem settings maintenance memory exclude list
racmem settings maintenance memory list
racmem extract prune [--apply]

# settings maintenance store: bank housekeeping (every process checkpoints the WAL at startup
# and shutdown; the periodic timer runs on serve hosts,
# default 60 min — and VACUUM + ANALYZE on the vacuum cadence, default 7 days;
# embed-rows-per-run bounds the embed topic's single consumer's rows per drain
# pass, for both corpora, default 128, range 64-4096; config changes apply live,
# no server restart needed)
racmem settings maintenance store interval {minutes}
racmem settings maintenance store vacuum-interval {days}
racmem settings maintenance store embed-rows-per-run {rows}
racmem settings maintenance store list

# settings metrics: the metrics writer (buffer capacity applies on the next restart, the flush
# interval on the next tick, retention on the next maintenance pass)
racmem settings metrics buffer-capacity {n}
racmem settings metrics flush-interval {seconds}
racmem settings metrics retention {days}
racmem settings metrics list
```

**Encryption key sources.** Default: `AIRACCOON_DB_PASSPHRASE` (env). Alternative:
`encryption bitwarden` fetches an unencrypted ed25519 SSH private key from a Bitwarden
Secrets Manager secret via the `bws` CLI and derives the raw SQLCipher key with
`HKDF-SHA-256` (`System.Security.Cryptography.HKDF`, seed as IKM, no salt,
`"ai-raccoon-db-key/v1"` as `info`) → `x'<64hex>'` — see
[ADR 0012](../adr/0012-ssh-key-derivation-hkdf-replacement.md). The command checks
`bws` presence (install guidance when missing), collects project id + secret id
(default: an obviously fake placeholder, unless `AIRACCOON_BITWARDEN_PROJECT_ID` /
`AIRACCOON_BITWARDEN_SECRET_ID` is set — no default may identify a real vault entry),
accepts a per-run-only `-t <token>`, warns that rotating the secret in the Bitwarden UI
without `PRAGMA rekey` bricks the bank, then rekeys + persists. Server startup refuses
loudly when the configured source cannot produce the key.

`encryption 1password` is the second source ([ADR 0132](../adr/0132-1password-cli-as-a-second-bank-key-source.md)).
It reads an SSH Key item's ed25519 private key with `op read <reference>`, where the reference is
`op://<vault>/<item>/private key?ssh-format=openssh`, and runs the same parse, HKDF derivation,
sidecar and rekey flow. The prompt (`AIRACCOON_1PASSWORD_REFERENCE` sets its default) refuses a
reference that does not start with `op://`. The reference is stored verbatim in the `SecretId`
slot of the sidecar and settings; `ProjectId` stays unset. `op` authenticates through the
inherited `OP_SERVICE_ACCOUNT_TOKEN` (headless; service accounts cannot read the Personal or
Private vaults) or the desktop-app integration, with `OP_ACCOUNT` choosing among several accounts.
There is no `-t` option, because a token on argv is visible through `ps`. The `op read` bound is
30 s, twice the `bws` bound, since the desktop app may wait on an approval prompt. A 1Password
bank has no pre-ADR-0012 key, so `encryption migrate` never applies to it. `encryption list` prints
`source: 1password` and `reference: <op://...>`. Rotation means rotating the key and re-running
the command together.

**`encryption migrate`** rekeys a bank still encrypted under the pre-ADR-0012
`SHA-256(label ‖ seed)` derivation to the current HKDF key. It affects only the
Bitwarden/SSH key source — the env-var passphrase path never went through
`SshKeyDerivation` and is unaffected. It needs exclusive access to the bank (run it
with the MCP server stopped); one of three outcomes follows: the bank is rekeyed, the
bank is already on the current derivation (no-op), or the command refuses (wrong
secret or a damaged bank) and leaves the file byte-identical, so it is safe to retry.
See [how to rekey an encrypted bank](../how-to/rekey-an-encrypted-bank.md).

The backend is selected by the `sync.provider` settings row (default `s3`): `sync add
s3` writes `provider=s3`; `sync add azure` writes `provider=azure`. Each clears the
other provider's rows, so at most one backend is configured at a time. Provider secrets
are **prompted interactively** — the S3 access/secret keys on `sync add s3`, the Azure
connection string on `sync add azure` (prompt on stderr, input read
from stdin; an empty answer aborts with exit 12, `Usage.MissingValue`, and persists nothing) — never accepted on the
command line.

**`--cli` credential modes** skip the prompts and use the machine's CLI login state:
`sync add azure <container> --cli --account <name>` (account required — `--cli` without
`--account` is an error) uses `DefaultAzureCredential`; `sync add s3 <url> --bucket
<name> --cli` uses the AWS default credential chain. Only non-secret rows are stored
(`sync.azureAccount`, `sync.s3Chain`); switching modes clears the other mode's rows.
Auth failures map to `sync-auth-failed:` with a "run `az login`" / "run `aws configure` |
`aws sso login`" hint.

**Sync authentication methods** — four ways to authenticate, two per backend. Secrets are
never accepted on the command line; the prompt-based methods read from stdin (an empty
answer aborts with exit 12, `Usage.MissingValue`, and persists nothing). Only one provider is active at a time
(`sync add` clears the other provider's rows), and switching modes clears the other
mode's rows — settings never leave the local machine (ADR 0014), but a stale secret row
left behind on this one is still a needless liability once its mode is no longer in use.

| Method | Configure with | Stored in the settings table | Auth at sync time | On failure |
|---|---|---|---|---|
| S3 access/secret keys | `sync add s3 {url} --bucket {name}` (keys prompted) | `endpoint`, `bucket`, `region`, `accessKey`, `secretKey`, `objectKey` | `BasicAWSCredentials` from the stored keys (long-lived; encrypted at rest when a passphrase is set) | 403 → `sync-auth-failed:` ("verify the keys with `sync show`"); network → `sync-network:` |
| S3 AWS chain | `sync add s3 {url} --bucket {name} --cli` | `endpoint`, `bucket`, `region`, `s3Chain`, `objectKey` (no secrets) | AWS default credential chain — env vars, `~/.aws/credentials`, SSO (`aws sso login`), container/IMDS — resolved lazily on the first call | no credentials → `sync-auth-failed:` ("run `aws configure` \| `aws sso login`"); 403 → `sync-auth-failed:`; network → `sync-network:` |
| Azure connection string | `sync add azure {container}` (string prompted) | `connectionString`, `container`, `objectKey` | `BlobServiceClient(connection string)` — account name + key in one string (long-lived; encrypted at rest when a passphrase is set) | malformed string → `sync-not-configured:`; 401/403 → `sync-auth-failed:`; missing container (404) → `sync-network:` — create the container first |
| Azure az CLI | `sync add azure {container} --cli --account {name}` | `azureAccount`, `container`, `objectKey` (no secrets) | `DefaultAzureCredential` chain — env (`AZURE_TENANT_ID`/`AZURE_CLIENT_ID`/`AZURE_CLIENT_SECRET`), workload identity, managed identity, VS/VS Code, az CLI login — endpoint built as `https://{account}.blob.core.windows.net` | no login → `sync-auth-failed:` ("run `az login`"); 401/403 → `sync-auth-failed:`; network → `sync-network:` |

**Which method when:**

- **`--cli` methods** suit developer machines that already log into az/aws — nothing
  long-lived is stored in the settings table, the tokens are short-lived and revocable,
  and auth failures are loud and fixable. Prefer SSO over static keys in
  `~/.aws/credentials`.
- **Prompted-secret methods** suit headless/CI environments (env-var credentials work
  through the same `--cli` chains) and non-AWS S3-compatible endpoints (MinIO, R2, …)
  where no CLI login exists. The secrets live in the settings table, encrypted at rest
  when a passphrase is set.
- If both modes' rows exist (manual settings edits), the stored secret wins the
  tie-break: connection string over az CLI, keys over chain.
- `sync show` prints the provider first, then the mode's fields, with secrets redacted
  (`set`/`unset`); `sync remove` deletes every `sync.*` row.

> `sync add azure` does **not** create the container — create it first (e.g. `az storage
> container create --account-name <account> --name <container>`), or the first sync
> fails with `sync-network:`.

**Azure (az CLI mode) setup — least privilege:**

```bash
az login                                        # sign in once (Azure CLI)
az storage account show -g <rg> -n <account> --query id   # find the storage account resource id
az role assignment create --assignee "you@domain.com" --role "Storage Blob Data Contributor" \
  --scope "<storage-account-resource-id>"       # least privilege: scope to account or container
```

`--cli` mode uses DefaultAzureCredential — az CLI login state, or the env vars
`AZURE_TENANT_ID`/`AZURE_CLIENT_ID`/`AZURE_CLIENT_SECRET` for headless use. Nothing
long-lived is stored in the settings table; the token is short-lived and revocable.

**AWS (chain mode) setup — least privilege** (the sync only GETs and PUTs one object):

```bash
aws configure   # or: aws sso login (short-lived SSO tokens)
```

```json
{ "Version": "2012-10-17", "Statement": [ { "Effect": "Allow", "Action": ["s3:GetObject", "s3:PutObject"],
  "Resource": "arn:aws:s3:::<bucket>/<object-key-prefix>*" } ] }
```

`--cli` mode uses the default credential chain (env, `~/.aws/credentials`, SSO, IMDS);
prefer SSO/short-lived credentials over static keys in `~/.aws/credentials`.

Secrets (OpenAI API key via `model embedding set openai --api-key`, S3 access/secret keys via
`sync add s3`, or the Azure connection string via `sync add azure`) are persisted in the settings table and are never launch flags — the
parser's unknown-option error is the defense. `--help`/`--version` and parse errors
print to **stderr**; help and version exit 0, argv outside the grammar exits 11
(`Usage.Unparseable`), a missing value exits 12 (`Usage.MissingValue`), and an invalid
value exits 10 (`Usage.InvalidValue`). Generic host flags (`--environment`,
`--contentRoot`, `--applicationName`) are accepted hidden and ignored. A zero-config
`.mcp.json` entry is just `{"mcpServers": {"ai-raccoon": {"command": "racmem"}}}`;
registry installs (`.mcp/server.json`) pass no args (`packageArguments: []`).

When a client points `command` at the repo instead of the installed tool (e.g. VS Code's
`.vscode/mcp.json`):

```json
{
  "servers": {
    "AiRaccoon": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["run", "--project", "<PATH TO PROJECT DIRECTORY>", "--no-launch-profile"]
    }
  }
}
```

`--no-launch-profile` matters: without it `dotnet run` prints its launch-settings
notice to stdout, which corrupts the newline-delimited JSON-RPC stream strict MCP
clients expect on stdio.

`"type": "stdio"` here is the client's process-spawn convention (the proxy speaks
MCP over stdio on that pipe). It is unrelated to the removed `stdio` server-transport
value, which no launcher should pass anymore.

Encrypted-bank setups set `AIRACCOON_DB_PASSPHRASE` in the client's user-scoped
config, never in a shared or tracked file:

```json
{
  "mcpServers": {
    "ai-raccoon": {
      "command": "racmem",
      "env": {
        "AIRACCOON_DB_PASSPHRASE": "change-me"
      }
    }
  }
}
```

## Local embedding model

Local embeddings run in-process on ONNX Runtime over granite-embedding-small-english-r2,
fp16 export (dimension 384, pools through the graph's own `sentence_embedding` output)
**bundled inside the tool package** as a manifest model directory —
`racmem model embedding set local` needs no sidecar, server process or download.
It is also the code corpus's default engine (`racmem model code set default`
activates the same bundled files for code — see [ADR-0108](../adr/0108-one-bundled-engine-granite-small-fp16-on-the-gpu.md)).
Sessions try the GPU first where the platform's ONNX Runtime build has one — WebGPU on macOS
(built in) and on Windows and Linux x64 (a WebGPU-enabled core bundled in the package, [ADR-0115](../adr/0115-bundle-onnxruntimes-webgpu-core-for-windows-and-linux-x64.md); linux-arm64 stays on the CPU),
or MLX or CoreML (the Neural Engine) on osx-arm64 ([ADR-0110](../adr/0110-opt-in-mlx-execution-provider-for-the-bundled-engine.md),
[ADR-0118](../adr/0118-opt-in-coreml-device-on-the-neural-engine.md))
(`settings model device` forces `cpu`/`gpu`/`mlx`/`coreml`/`cuda [path]`, default `auto`). The files are gitignored
and fetched once by the pinned script (SHA-256 verified); the tests FAIL (never skip)
when they are missing:

```bash
scripts/download-embedding-model.py          # -> src/AiRaccoon/Models/granite-embedding-small-english-r2/
                                              #    (model_fp16.onnx, model_fp16.onnx_data, tokenizer.json, ai-raccoon.manifest.json, …)
```

A custom model overrides the bundled one via `racmem model embedding set local <dir>`
(a manifest directory) or, for the legacy single-file path, `racmem model embedding
set local /path/to/model.onnx` — the same download script also fetches the
all-MiniLM-L6-v2 `vocab.txt` that lone-file path still tokenizes with.

## Embedding configuration matrix

The embedding engine (configured via `racmem model …`) resolves exactly two engines:

| Engine | `provider` | `model` | `baseUrl` | Key | Notes |
|---|---|---|---|---|---|
| Local (bundled or manifest ONNX) | `local` | optional path (default: bundled granite model) | ignored | none | In-process, offline, no API cost; GPU-first for the bundled model (`settings model device`) |
| OpenAI-compatible | `openai` | model id (required), e.g. `nomic-embed-text` | optional endpoint (default `https://api.openai.com/v1`) | `--api-key` (persisted in settings table) | Any OpenAI-compatible `/embeddings` backend (LM Studio, Ollama, self-hosted, OpenAI) |

Changing the engine (provider, model or baseUrl) re-embeds the bank with the new
engine.

## Error shapes

A known, expected refusal — an invalid argument, a disabled feature, a path outside
scope, a tool name this server does not have — comes back as a normal MCP tool error
(`CallToolResult.IsError = true`) rather
than an escaping exception, and is logged at `Information`, not `Error` (issue #151,
fixed by the `ToolRefusals` CallToolFilter in PR #163). Its message always starts with
one of the wire prefixes below — that mapping lives in
`ToolRefusals.RefusalPrefixes` (`src/AiRaccoon/Tools/ToolRefusals.cs`), which is the
source of truth; a test cross-checks this table against it.

| Prefix | Condition | Example message |
|---|---|---|
| `path-outside-scope` | Ingest/watch path falls outside the project's declared ingest scope | `path-outside-scope: Path '<path>' is outside the ingest scope. Run 'racmem settings security scope add <projectId|*> <path>' to allow it.` |
| `path-not-found` | Ingest/watch path does not exist | `path-not-found: Path '<path>' does not exist.` |
| `unknown-workspace` | `workspaceId` does not exist, or is not active, for the project | `unknown-workspace: Workspace '<id>' does not exist for project '<project>'.` |
| `unknown-hash` | `hash` (e.g. passed to `share_memory`) does not exist in the project's scope | `unknown-hash: No entry with hash '<hash>' in project '<project>'.` |
| `not-a-memory-entry` | `update_memory` was asked to set or clear (`ttlDays: null`) a TTL on an entry of the caller's project that is not a Memory entry (a File entry, or one with no kind); a hash another project owns stays `unknown-hash` | `not-a-memory-entry: Entry '<hash>' in project '<project>' is not a memory entry; only memory entries take a TTL.` |
| `schema-version-unsupported` | The bank's stored schema version is newer than this binary supports (issue #200) | `schema-version-unsupported: bank schema v<n> is newer than this binary supports (v<m>); update racmem` |
| `watching-disabled` | Watching is disabled for the project | `watching-disabled: Watching is disabled for project '<project>'. Run 'racmem settings watch enable <projectId|*> true' to enable it.` |
| `watch-overlap` | `add_watch`'s path is already covered by an existing watch (no overlapping watches — the broader watch wins; adding a broader watch instead prunes the narrower ones rather than refusing) | `watch-overlap: Path '<path>' is already covered by watch '<covering-path>'.` |
| `sync-not-configured` | No sync credentials configured | `sync-not-configured: Memory sync is not configured or its connection string is invalid. Run 'racmem sync add s3 <url> --bucket <name>' or 'racmem sync add azure <container>' and enter the credentials when prompted.` |
| `sync-auth-failed` | Sync credentials missing/invalid, or a 401/403 from the cloud provider | `sync-auth-failed: Azure auth failed — run 'az login' (or set AZURE_TENANT_ID/AZURE_CLIENT_ID/AZURE_CLIENT_SECRET for headless use).` (Azure) / `sync-auth-failed: AWS auth failed — run 'aws configure' or 'aws sso login', or verify the keys with 'racmem sync show'.` (S3) |
| `sync-conflict` | Remote snapshot kept changing mid-merge, past the 3 re-pull/re-merge/re-push retries | `sync-conflict: <detail>` |
| `sync-alias-conflict` | The pull found a `project_id_aliases` row whose alias the local bank already maps to a different winner (or kind) — first-writer-wins keeps the local row and the merge aborts before entries move, naming the alias and both winners for a human to reconcile | `sync-alias-conflict: <detail>` |
| `sync-network` | Network-level failure during sync push/pull. A missing bucket/container (404) on **push** also lands here; on **pull** a 404 means "no remote snapshot yet" and returns null instead — it is not a refusal | `sync-network: <detail>` |
| `sync-corrupt-file` | `PRAGMA quick_check` failed on the pulled remote snapshot — the local DB is not replaced | `sync-corrupt-file: <detail>` |
| `sync-tampered-remote` | The pulled remote snapshot's embedded HMAC authenticity tag does not match its bytes, **or** the blob has no tag at all for an objectKey this bank has previously verified one for (checked before `PRAGMA quick_check` and before `ATTACH`) — the local DB is not replaced. An encrypted bank keys the tag from its own passphrase via `HKDF`; a headerless remote is accepted with a logged warning only the first time this objectKey is ever seen (trust-on-first-use). An encrypted bank synced by ≥1.31 cannot be pulled by <1.31 — upgrade both ends of an encrypted sync pair together | `sync-tampered-remote: <detail>` |
| `access-denied` | The resolved access mode (`ro`/`rw`/`full`) does not permit the attempted operation; the refusal names the `settings security access` remedy | `access-denied: <tool> requires mode <required> (current <mode>); run 'racmem settings security access set <project> <required>' to raise this project's mode, or 'racmem settings security access default set <required>' for all projects` |
| `project-not-registered` | A call, read or write, named a `projectId` with no registry row and no existing rows either (ADR-0089, ADR-0127). A legacy id the bank already holds rows for keeps working, with a one-time warning, instead of this refusal | `project-not-registered: Project '<id>' is not registered. Look up this repository's id with get_project_id, mint a new one with save_project_id_token, or register an id you already use with 'racmem project id register <id>'.` |
| `project-retired` | A call, read or write, named a `projectId` the project-ids repair dropped with a tombstone; it is refused with the repair attribution, also while a repair request is open. An alias loser folds to its winner instead of refusing | `project-retired: Project '<id>' is retired: the project-ids repair attributed it as dropped test residue and deleted its rows with a tombstone. Calls under a retired id are refused — use the canonical project id instead.` |
| `project-not-found` | `get_project_id` found no project registered under that exact, case-sensitive name. Nothing is registered; mint one with `save_project_id_token` | `project-not-found: No project is registered under the name '<name>'. Call save_project_id_token with this name to mint and register one.` |
| `project-name-ambiguous` | `get_project_id` found several projects registered under that exact name; the message lists every id so a human can pick one | `project-name-ambiguous: 2 projects are registered under the name '<name>': <id1>, <id2>. Ask the user which one to use and pass that id as projectId.` |
| `reserved-name` | A registration or rename named a project `shared`, the name of the reserved shared target; the registry refuses it, whether it came from `save_project_id_token`, the HTTP endpoint or the CLI, and registers nothing | `reserved-name: 'shared' is the reserved shared target; it needs no minted id and cannot be registered under another id. Nothing was registered.` |
| `context-outside-project` | A write's `context` names a project other than the request's `project_id` | `context-outside-project: Context '<context>' writes into a project other than '<project_id>'. A write may only target its own project.` |
| `invalid-params` | FluentValidation rejected the request (invalid `scope`, out-of-range `limit`, etc.), or the call named no `projectId` and cwd-default resolution found no candidate — the refusal names the probed working directory. When resolution finds two or more candidates the message is `invalid-params: projectId is ambiguous from cwd <cwd>: candidates <ids>`. No MCP tool uses an omitted `projectId` to request every project's sharing queue; candidate review is CLI-only. | `invalid-params: projectId is required (no registered project's scope contains cwd <cwd>; pass projectId explicitly, or register this directory with add_watch / settings security scope add)` |
| `invalid-argument` | A call's JSON argument shape doesn't match the tool's declared parameter type (e.g. a scalar where an array is declared), a required parameter is missing, or a present-but-blank value fails a guard clause — caught at argument-binding time or by a guard clause at the top of the tool method, before its logic runs. A decision tool or decision HTTP route also refuses an argument or body field it does not declare, naming it, instead of dropping it. Mapped from `JsonException`, `ArgumentException` and `ArgumentNullException`. `ArgumentOutOfRangeException` is deliberately **not** mapped: it is how .NET reports the server's own index arithmetic going wrong, so refusing it would mute Error-level alerting and tell the caller to retry an argument that was never at fault | `invalid-argument: The JSON value could not be converted to System.String[]. Path: $ \| LineNumber: 0 \| BytePositionInLine: 5.` |
| `confirm-required` | `trigger_maintenance` with `action=memory_sharing` used `autoPromote=true` but did not set `confirm=true` — an explicit gate for promotion across the listed projects | `confirm-required: autoPromote shares candidates with ALL projects — pass confirm=true to enable` |
| `cancelled` | The tool's work was cancelled while the request connection was still live (a client abort racing completion, or a downstream timeout) — answered as a normal tool error instead of escaping to the SDK's warn-level "request handler failed" | `cancelled: tool 'query' request was cancelled` |
| `bank-busy` | A transient write-lock loss: SQLITE_BUSY (5) / SQLITE_LOCKED (6) anywhere in the exception chain (WP12's write-lock convoy — another writer holds the bank's write lock past the busy timeout). Special-cased in `ToolRefusals.Filter` rather than tabled by exception type, because the same `SqliteException` also carries non-transient faults (26, `file is not a database`) that stay unmapped. The call did not happen; retry it. The search's access-rating bump is best-effort on top of this: `query` returns its results and logs one Warning instead (EventId 897) when only that bookkeeping write loses the race | `bank-busy: the bank is busy (another writer holds the lock); retry the call` |
| `model-migration-in-progress` | Every bank operation is refused for the duration of an embedding-model migration (`model embedding set`, ADR-0076) — a bank whose rows are half old-model and half new-model vectors is not detectably broken, it just retrieves worse, so the migration locks the bank rather than serving through it | `model-migration-in-progress: ai-raccoon: a model migration is in progress; try again once it finishes (add_memory)` |
| `embedding-install-replaced` | The bundled embedding model/vocab could not be resolved because the install this server process started from (`AppContext.BaseDirectory`) no longer exists on disk — replaced or removed out from under a still-running server (e.g. `dotnet tool update` moving the outgoing version into `.store/.stage` and deleting it; already-mapped assemblies keep the process serving MCP calls even though its own install root is gone). A plain `InvalidOperationException` from the same lookup still means the asset is genuinely missing next to a live install and stays unmapped — only this replaced-install case is refused. As of 1.52.1 (ADR-0116) a restart is no longer a manual step: `InstallWatchdog` notices the same missing directory within 20 seconds and shuts the server down on its own, so the next MCP call's proxy forward starts the new install | `embedding-install-replaced: Bundled embedding model 'model_fp16.onnx' could not be resolved: the install this server started from ('<dir>') no longer exists, likely replaced by a tool update (e.g. 'dotnet tool update'). Restart the MCP server (or its host) to pick up the new install.` |
| `code-engine-unloadable` | A code engine IS configured (`embedding.codeModel`) but its manifest or model/tokenizer files fail to load at search time (missing files, a dimension mismatch, a corrupt asset) — distinct from "no engine configured" (which degrades to FTS5-only with a section warning, no refusal). Affects queries including `entryType=code` only; selections without Code are unaffected, since the memory and code engines are independent settings rows | `code-engine-unloadable: The configured code engine at '<dir>' could not be loaded: <detail> Run 'racmem model code set local <dir>' to reconfigure it, or clear it with 'racmem settings model code reset'.` |
| `unknown-tool` | The call named a tool this server does not have. A name the 2.0.0 rename took away is answered with the name to call instead (ADR-0140); any other name gets the general message. The SDK's own answer to such a call is a JSON-RPC `-32602` with no hint, which the caller cannot act on — the MCP protocol says a tool error belongs in the result, where a model can read it and call again | `unknown-tool: 'memory_search' was renamed to 'query' in 2.0.0 — call 'query' instead.` |
| `decision-not-found` | A decision tool named a task, decision or edge this project does not hold (another project's id looks the same: not found). HTTP 404 | `decision-not-found: Decision was not found in this project.` |
| `decision-conflict` | A decision write's `expectedVersion` or `expectedProjectRevision` is stale, and the message carries the current value; or a link repeats a live edge with a different reason or task (an identical repeat returns the existing edge). HTTP 409 | `decision-conflict: <detail> (currentVersion=2)` |
| `decision-request-conflict` | A decision write reused a `requestId` for a different command. HTTP 409 | `decision-request-conflict: This requestId already identifies a different command. Use a new requestId.` |
| `decision-invalid-transition` | The decision status change, amend or supersession is not allowed from the current state. HTTP 409 | `decision-invalid-transition: Cannot transition from Proposed to Deprecated.` |
| `decision-invalid-link` | The edge would link a decision to itself or close a `depends_on` or `supersedes` cycle. HTTP 409 | `decision-invalid-link: <detail>` |
| `decision-export-too-large` | A decision export request exceeds a configured size limit; use the CLI export command for a complete file | `decision-export-too-large: <detail>` |
| `decision-import-too-large` | A Semantica import file is over 10 MiB, or the request body hit the server limit. HTTP 413. Not an MCP tool refusal | `decision-import-too-large: <detail>` |
| `decision-import-blocked` | Import apply refused because the preview reports blockers. Run the preview and fix the mapping. HTTP 409. Not an MCP tool refusal | `decision-import-blocked: <n> blockers; run the preview.` |

Anything `ToolRefusals` does not recognize — a remote embedding provider called without
a key, or any other unmapped exception — is a genuine failure, not a refusal, and its message
does **not** reach the caller. The MCP SDK's `CreateToolCallErrorResult` surfaces the exception
message only for `McpException`; for every other exception type it discards the message and
replaces it with the bare string `"An error occurred invoking '<tool>'."` (measured against the
live server; see `docs/adr/0019-forward-version-write-guard.md`). So a call that hits, say, the
embeddings service's plain `InvalidOperationException`
(`src/AiRaccoon.Infrastructure/Embedding/EmbeddingService.cs` —
`"OpenAI-compatible embeddings require an API key: run 'racmem model embedding set openai <model>
--api-key <key>'."`, thrown from whichever tool needed the embedding engine — `add_memory`,
`query`, `ingest`, or `trigger_maintenance`) does not get that text on
the wire at all: the caller sees only `"An error occurred invoking '<tool>'."`, logged at `Error`,
with no indication of what to fix. This is precisely why the `ArgumentException` family is mapped
to `invalid-argument` above instead of being left unmapped — an unmapped exception type's message
is unrecoverable information loss, not just an untyped prefix.

## Managed store

All tables, indexes, FTS5 virtual table, vec0 virtual table, and triggers live in
`memory.db` with no native extension dependencies. `MemorySchema.EnsureAsync` creates
the schema on first open with `IF NOT EXISTS` on every DDL statement — idempotent,
safe to run on every bank open. No download-on-first-run provisioning, no per-RID
extension binaries, no external SQLite modules.

**Encryption at rest.** When `AIRACCOON_DB_PASSPHRASE` is set, the connection opens with `Password` in the connection string, enabling transparent page-level encryption via the bundled SQLite3MC engine (default cipher chacha20, sqleet
ChaCha20-Poly1305 scheme; the scheme is stored per-database and auto-detected on open). FTS5, vec0, and all SQL operations
work unchanged — encryption is at the page level, invisible to queries. Without
the passphrase the bank is plaintext (backward compatible).

## Deletion and sync semantics

- Deletes are permanent — there is no trash or recovery.
- `delete_memory` targets the whole write behind one hash, wherever it lives, including a
  `shared` row: a multi-chunk `add_memory` produces N rows under one content-addressed path,
  and any of their hashes deletes all of them, not just the chunk it names. The response's
  `deleted` count is the true number of rows removed (N7). An ingested/watched file keeps its
  own narrower reach — deleting one of its chunks by hash removes only that chunk (its siblings
  share the real file path with `source_file`, which excludes them from the whole-write match);
  passing a `context` deletes every entry under that context label. Nothing forbids
  targeting `shared` — use it deliberately.
- Deleting a synced context (`shared`, `project:<id>`, custom) removes rows locally;
  the deletion is pushed as a tombstone on the next `trigger_maintenance(action=cloud_sync)`, so the removal
  propagates to the cloud copy.
- Tombstones are label-aware: each deletion carries its context label, so a
  label-scoped delete (`delete_memory` with a context, or `delete_memory` of
  a row that lived under a label) removes only that label's rows on other replicas —
  a peer's same-hash row under a different label survives and keeps syncing.
  Label-less tombstones (a whole `shared` or `project:<id>` context delete, or a
  tombstone written before labels were tracked) keep their reach over every label.
- Workspace contexts are never synced, so `close_workspace` with an empty `keep` array and
  consolidation discards have no cloud counterpart.

## Known limitations

- There is no tool to list active workspaces: `get_workspace_status` needs a
  `workspaceId` you must already hold (keep the value returned by `initialize_workspace`).
- No un-share tool exists; see `share_memory` notes above.
- No existing-bank migration (P11): a fresh bank is created; migrating an older
  sqlite-memory format bank is deferred (D11).
- **Ranking is not identical across CPU architectures.** The bundled model is u8s8-quantized, and
  ONNX Runtime evaluates that with different instructions on AVX512-VNNI hosts, on other x64 hosts,
  and on arm64 — different arithmetic, not different rounding. Query embeddings differ in the third
  decimal place, so `query` can order results differently on different machines. A bank
  embedded and queried on one machine is self-consistent; the case to know about is a bank moved
  between machines by `sync_to_cloud`, where stored vectors and query vectors come from two
  implementations of the same model. Content remains reachable — the keyword leg is unaffected and
  hybrid fusion usually rescues a reordering — but exact rank is not portable. Measured and
  accepted, with the rejected remedies costed, in
  [ADR-0049](../adr/0049-embeddings-depend-on-the-host-cpu.md).
