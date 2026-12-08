# logging-event-ids

`[LoggerMessage]` `EventId` allocation record — the defence against a fourth collision.
`LoggerMessageEventIdTests.EventIds_AreUniqueAcrossTheAssemblies` asserts every `EventId`
is unique across the assemblies, unconditionally. **There is no allowlist** — a
previous version of this doc described `1`/`2`/`3` as an intentionally deferred,
allowlisted exception; the test was never written that way, and no `EventId` `1`, `2`,
or `3` exists anywhere in the solution today.

## Status: measured, zero duplicates

Measured directly against `src/` on this branch: **236** `[LoggerMessage]`-attributed
methods, every one carrying an explicit `EventId`, **zero duplicates**. The table below
is that measurement, not a hand-maintained list — see "How this table is produced"
below to reproduce it.

(Remeasured 2026-12-08, task/air-disclosure-output: **236**. `CliSettingsBackend`'s 687 retires:
the N1 shared-backend disclosure is written through `IDisclosureOutput` to the console
(ADR-0156 amendment, 2026-12-08), not logged, so no console floor can hide it. The id is not reused.)

(Remeasured 2026-12-07, task/air-glama-report-tool-descriptions-fix: **237**. `EntryTools` takes
1017: a Warning when get_entry could not record its correlationId use; the read still succeeds.)

(Remeasured 2026-12-05, task/air-log-sink-error-correlation review fixes: **233**.
`LogFlusher` grows from 985-990 to 985-991: 991 a shutdown that left queued entries the final
pass could not write, so ADR-0156 (d)'s "counts what it abandoned" covers the entries that died
with the process instead of only the ones a failing write consumed. +1 over the 232 below.)

(Remeasured 2026-12-05, task/air-log-sink-error-correlation `release-mechanics`, shipping as 2.11.0:
**232**. The whole tree measured once more before the release: 231 then 232, the last one a flush pass
that threw and the loop swallowed it. The count moved for that line only, because every
id the sink needs was already taken from the 975-984 block below. Docs and version only in that
step, so a new `[LoggerMessage]` there would have been the defect.)

(Remeasured 2026-12-05, task/air-log-sink-error-correlation quality gate: **232**. `LogFlusher`'s block moved to 985-990 when 980-984 were taken by `LogRetentionJob` and `LogCommands`, and 990 is the new pass-failed line. Earlier, `logs-cli` measured 231: `LogCommands`
takes the 982-984 the sink's owner had reserved: 982 a Warning when `logs dump` could not read the
bank, 983 a Warning when `logs prune` could not open or shed it, 984 one Information line per prune
pass with the live rows deleted, the rows they rolled up into and the expired aggregates pruned.
+3 over the 228 below.)

(Remeasured 2026-12-05, task/air-log-sink-error-correlation `log-retention`: **228**.
`LogRetentionJob` takes 980-981 in the sink's own block: 980 one Information line per pass with
the live rows deleted, the aggregate rows they became and the expired aggregates pruned; 981 a
Warning when `log_entries` was over its `logs.max-rows` ceiling and the oldest rows were rolled up
and deleted. +2 over the 226 below.)

(Remeasured 2026-12-05, task/air-log-sink-error-correlation: **226**. The bank log sink
opens its block at 975 (ADR-0156): `LogFlusher` takes 975-979 for the write that failed
with its row count, the minimum level it could not read, the store that was unavailable,
a settings read fallback and the shutdown flush. +5 over the 221 below.)

(Remeasured 2026-11-18, fix/watcher-churn-poll-rules-cache: **220**. `SqliteMemoryStore` takes 896, the free id just above
its 897 block: the replace-by-path digest that lost the race for its own path skips at Debug instead of reporting
EventId 899 — the line that means a replace ran — while the wait/held/rows measurements still record. +1 over the
219 below.)

(Remeasured 2026-11-06, ADR-0143: **219**. `WatchEventSource` takes 299, the free id just below its
300-301: 302-303 belong to `WatchPipeline`, so a block grown upward would interleave with it. `WatchHostedService`
grows from 320-323 to 320-324 for a buffer-size setting that could not be read. +2 over the 217 below.)

(Remeasured 2026-10-23, task/air-ort-node-placement-log-summary: **217**. `OrtSessionLog` takes 450-452 in
the gap after `CudaFallbackReporter`'s 449: one node-placement line per ONNX Runtime session, the line
saying ORT reported none, and ORT warnings forwarded from a session being built. +3 over the 214 below.)

(Remeasured 2026-10-18, task/air-watch-cli-and-notebook-ingest: **214**. `WatchPipeline` grows
from 302 to 302-303: 303 records at Debug a file a watch digest skipped, with its path and reason.
+1 over the 213 measured below.)

(Remeasured 2026-10-05, proxy identity refusal: **213**. Automatic private startup
and cleanup removed six events: 631-632 and 688-691. All six IDs remain reserved;
proof refusal is written to stderr with exit code 50.)

(Remeasured 2026-10-05: **219**. `CudaFallbackReporter` owns 449 for the CUDA inference
fallback warning. Retired 418 remains unused; the generator’s existing 414-415/417 block is
unchanged.)

(Remeasured 2026-10-04, task/air-refuse-unregistered-project-id-tools: **218**. `SqliteProjectDirectory`
takes 694, the next free id after `BackendLaunchArguments`' 693: one Information line when the
project directory registers an id (`project id register`), so a durable registry change is never
silent. +1 over the 217 measured below.)

(Remeasured 2026-09-28, task/air-config-d-memory-1022-chunks-lane-fix: **217**. The config-D
review-fix batch gives `ChunkBudgetReconciler` 448, first in the clean 448-496 gap after
`ChunkBoundaryRepairJob`'s 447 and before `ExtractionHostedService`'s 497: one Information line per
chunk-budget rebudget pass carrying every report count (note and mirror groups re-chunked, unchanged,
retryable, unprovable, terminal). Before this the phase report was discarded by the drain and a
partial migration was invisible in production. +1 over the 216 measured below.)

(Remeasured 2026-09-28, fix/log-cancelled-tool-call: **216**. `ToolRefusals` takes 914-915 for the one
Warning when the caller cancels a tool call it gave up on — the tool, the elapsed milliseconds and, on 914
only, the query's length as a raw `QueryLength` number aggregation can filter on (915 is the no-query
rendering; one EventId per `[LoggerMessage]` method is unconditional, so the two cannot share 914). Since
1.59.1 that line is the only record: `CancelledRequestLogging` drops the SDK's stack-trace warn for a cancellation.)

(Remeasured 2026-09-27, fix/778-note-chunk-order: **214**. ADR-0122 gives `NoteChunkOrderRepairJob`
a single-id block, 446, right after `EntryEmbedder`'s 442-445 and before 497: one Information line per
run with the notes it put in text order and the notes it left as stored. `ChunkBoundaryRepairJob`, which
logged nothing before, takes 447 for one Information line per run with its counts, including the notes
it left as stored. +2 over the 212 measured below.)

(Remeasured 2026-09-27, fix/724-watch-catchup-stale-files: **212**. ADR-0121 grows
`WatchHostedService`'s own block from 320-321 to 320-323, in the free 322-329 gap before 330: 322
records a heal pass queuing changed-files scans (Debug), 323 a watch that digests again after a
failure and is scanned for the change the failure dropped. +2 over the 210 measured below.)

(Remeasured 2026-09-27, fix/537-embed-poison-row-isolation: **210**. ADR-0119 gives `EntryEmbedder`
its own block, 442-445, in the gap after `CoreMlCache`'s 439-441 and before 497: the one-row fallback
after a failed batch, a warning per failed attempt, an error when a row is abandoned, and a heading the structure heal gives up on. +4 over the 206
measured below.)

(Remeasured 2026-09-26, task/air-opt-in-coreml-device-764: **206**. ADR-0118's `device coreml`
adds two new owners in the clean 436-496 gap after `MlxCacheLimit`'s 434-435 and before 497, each
a contiguous block. `NeuralEngineEmbeddingGenerator` 436-438 records the background Neural Engine
compile starting, the switch to the Neural Engine (compiled or loaded from cache, with seconds),
and a refusal with its trigger and reason. `CoreMlCache` 439-441 records waiting for another
process's compile, deleting a stale cache set, and a failed `status.json` write or stale-set delete. +6 over the 200
below.)

(Remeasured 2026-09-25, fix/air-backend-executable-fallback: **200** —
`BackendLaunchArguments` 693, an ADR-0116 follow-up: when the spawn executable derived from
the proxy's own resolved `Environment.ProcessPath` no longer exists on disk (`dotnet tool
update` deleted it out from under a still-running proxy), `BackendSessions.AcquireBackend`
falls back to the dotnet global-tool shim, then to `PATH`, before keeping today's refusal —
logged once naming the missing path and the fallback used. A new owner's single-id block: it
could not grow inside `BackendSessions`' own 688-691 (boxed in by `CliSettingsBackend`'s 687
below and `OwnerOnlyFile`'s 692 above, the same wedge `MetricsFlusher` and `DoctorCommands`
hit), so the log lives beside the pure resolution logic in `BackendLaunchArguments` instead —
a fresh owner, free to take 693 in the clean gap before `PromotionQueueService`'s 700.)

(Remeasured 2026-09-25, task/air-server-exits-when-install-replaced: **199** —
`InstallWatchdog` 613-614, ADR-0116: 613 warns once, then stops the host, when this
process's own install directory (`AppContext.BaseDirectory`) has disappeared — most likely
`dotnet tool update -g racmem` replacing it out from under a still-running backend; 614
records a failed check without stopping, the same convention as `IdleWatchdog`'s 612. A new
owner's block in the clean 613-619 gap between `IdleWatchdog`'s 610-612 and
`ObservabilityRunner`'s 620-623. `MaintenanceJobRunner` also grows in place to 529: a
due-check failing with `BundledModelInstallReplacedException` logs quietly at Debug instead
of repeating 527's Warning every ~15s poll while the install watchdog above is already
shutting the process down. +3 over the 196 below.)

(Remeasured 2026-09-25, task/air-mlx-bucket-padding-cache-cap: **196** —
`MlxCacheLimit` 434-435, ADR-0114: 434 records the MLX free-buffer cache cap and the limit it
replaced, 435 warns when the cap could not be set and the session runs uncapped. A new owner
in the clean gap after `ProjectRegistrationGuard`'s 433 and before 497.)

(Remeasured 2026-09-24, task/air-bank-key-verifier-sidecar-705: **194** —
`SqliteConnectionFactory` 905-906, ADR-0111's key-check sidecar: 905 logs a rewrite when
the sidecar no longer matches the key that just opened the bank, 906 a best-effort mint
or rewrite that could not be written. Grown in place inside the 901-904 block, which had
905-909 free before `ToolRefusals`' 910.)

(Remeasured 2026-09-09, air-remove-stdio-full-server-mode: **175** — the `AppRunner.cs`
10-12 block (`DirectRunAsync` log lines) and the `McpServerSetup.cs` 30 row went away with
the stdio full-server host and the `CreateAppHost`/`McpServerSetup.Log` deletion.
Remeasured 2026-09-09, air-handle-tool-cancellation-errors-gracefully: **176** —
`ToolRefusals.cs` 913, the live-connection cancellation line.)

(Remeasured 2026-09-11, fix/extraction-busy-no-stack-trace: **179** —
`ExtractionHostedService` 497-499, the transient BUSY/LOCKED deferrals.)

(Remeasured 2026-09-14, fix/bank-busy-tool-ux: **180** — `SqliteMemoryStore` 897,
the search access-rating bump skipped when the bank is busy; the `bank-busy` tool
refusal itself adds no `[LoggerMessage]` (it reuses `ToolRefusals` 911).)

(Remeasured 2026-09-14, fix/search-quality-busy-log: **181** —
`SqliteSearchQualityService` 964, the best-effort search_quality row skipped on a
busy bank; 965 keeps genuine failures with their exception.)

(Remeasured 2026-09-22, PSR W1 P1.3 lane A: **187** — `BackendSessions` 688-689,
the private backend's shutdown stop: 688 it stopped with the proxy, 689 it did not
stop within the bound and is left to its idle timeout. New block directly above
`CliSettingsBackend`'s 687 in value order — the two new owners' blocks are
adjacent but disjoint.)

(Remeasured 2026-09-22, task/psr-w3-p31 (merged after the P1.3 line above): **188** —
`DoctorCommands` 1016, the bank-is-not-a-database warning behind exit 26 (F7). The
whole block relocated to 1014-1016: the new id could not grow in place because 1002
was already `EmbedDrainReporter`'s, the same wedge as 416/418/424. +1 over the 187
above — the branch measured 182 against its own pre-P1.3 base.)

(Remeasured 2026-09-23, task/air-identity-proof-p4: **191** — `BackendSessions` 690-691,
ADR-0106's attach-or-start: 690 the configured port could not be proven and a private fallback is
started, naming the held port and the remedy; 691 the private backend could not prove at stop time,
so nothing was sent and it is left to its idle timeout.)

(Remeasured 2026-09-23, task/air-identity-proof-p5-fixes: **192** — `OwnerOnlyFile` 692, ADR-0106
D1's upgrade rule: an existing state directory the current user owns whose only leak is group/world
read or execute is tightened to 0700, logged once by `serve`. A new owner's single-id block directly
above `BackendSessions`' 688-691.)

(Remeasured 2026-09-23, air-review-f34-scope-check: **189** — `SqliteConnectionFactory`
904, the v17 schema migration's scope-less-row count, grown in place inside its own
901-903 block since 904-909 sat free before the next owner's block at 910.)

Worth recording why this doc exists at all: colliding ids compile, log, and pass every
assertion that isn't specifically checking for the collision — a duplicate is invisible
until someone reads real output from a live server and sees two different events
logged under the same id. `LoggerMessageEventIdTests` is that specific assertion, added
after such a collision was found this way; it is what makes a *fourth* collision a
build failure instead of a live-log surprise.

## The full allocation

Historical measurements above retain the events that existed at the time. In
1.57.2, private-backend events 631-632 and 688-691 were retired and remain reserved.
The allocation below records their current status.

One block per source file that owns a `Log` class or equivalent:

| Ids | File |
|---|---|
| 13-14 | `src/AiRaccoon/Observability/BankEngineReporter.cs` (added 2026-08-15: the startup line naming the running binary against the bank's embedding engine, WP3 step 5) |
| 20 | `src/AiRaccoon/Setup/Extensions/HostExtensions.cs` |
| 40-41 | `src/AiRaccoon/Setup/Models/EmbeddingAvailability.cs` |
| 100-103 | `src/AiRaccoon.Infrastructure/Sync/SyncService.cs` (101-103 added 2026-08-22: the remote-blob HMAC authenticity check, docs/work/records/indexed/2026-08-21-delta-review-fix-plan.md S2 — 101 skips the push-side tag for an unencrypted bank, 102 skips the pull-side check for the same reason, 103 warns on a legacy remote blob with no tag) |
| 200-202 | `src/AiRaccoon.Infrastructure/Sync/S3CloudStore.cs` |
| 203-205 | `src/AiRaccoon.Infrastructure/Sync/AzureBlobCloudStore.cs` |
| 299-301 | `src/AiRaccoon.Infrastructure/Watch/WatchEventSource.cs` (299 added 2026-11-06, ADR-0143: one Warning per debounced buffer-overflow window, with its count) |
| 302-306 | `src/AiRaccoon.Infrastructure/Watch/WatchPipeline.cs` (303 added 2026-10-18: `FileSkipped` at Debug, a digest skipped a file as unsupported-type, binary or unparseable; 304 added 2026-11-19: `DigestFailed` at Warning, a digest failed, with the file path and the exception; 305 and 306 added 2026-12-07: `FileSetAside` and `SetAsideFailed` at Warning, a file that keeps failing was set aside, or could not be) |
| 310-312 | `src/AiRaccoon.Infrastructure/Watch/WatchCatchUp.cs` |
| 320-324 | `src/AiRaccoon.Infrastructure/Watch/WatchHostedService.cs` (324 added 2026-11-06, ADR-0143: the buffer-size setting could not be read, so the watcher starts with the default) |
| 330 | `src/AiRaccoon/Setup/AppRegistrations.cs` |
| 400 | *(retired 2026-08-22, WP11-B2)* — was `src/AiRaccoon.Infrastructure/Watch/WatchDigestExecutor.cs`'s best-effort-embed-failed warning; the digest no longer embeds inline (it signals the embed topic via `IEventPump<EmbedDrainRequest>.TryEnqueue`, which cannot throw), so the call site — and the `Log` class it lived in — is gone. Retired rather than reused, same convention as 416/512/516. |
| 410-413 | `src/AiRaccoon.Infrastructure/Embedding/BundledModel.cs` |
| 414-415, 417 | `src/AiRaccoon.Infrastructure/Embedding/OnnxEmbeddingGenerator.cs` (docs/adr/0036: embed-time truncation and possible-[UNK]-collapse detectors — 414 is STORED CONTENT only since ADR-0071; 417 added 2026-08-22, #466: the graph pools its own output, so the manifest's pooling.mode cannot be applied. **416 is a hole in this block, not a free id** — it was `EmbeddingService`'s query-trim event and moved to 418 (itself later moved to 426, #522 — see below) to open 417, because this owner sat wedged between `BundledModel`'s 413 and that 416 with nowhere to grow, the same wedge that moved `MetricsFlusher` off 962-964. Retired, never reused) |
| 418, 419 | *(retired 2026-08-23, #522 review)* — was `src/AiRaccoon.Infrastructure/Embedding/EmbeddingService.cs`'s query-trimmed-to-window (418, itself ex-416) and invalid-threads-setting (419) events. Moved to 426, 427 to make room for the new session-created event (428) without extending into `NoOpCodeChunker`/`CodeEmbedder`/`ManifestPoolingRepair` (420-425), which `EventIdBlocks_DoNotInterleaveBetweenOwners` forbids — the same convention as the 416 move: the owner's block relocates rather than orphaning a new type. ADR-0071 and ADR-0072 carry a second amendment naming the new number. Retired, never reused, same convention as 400/416/512/516 |
| 420 | `src/AiRaccoon.Infrastructure/Chunking/NoOpCodeChunker.cs` (added 2026-08-21: the interim `ICodeChunker` — one Information line marking the code-engine-wave gap, logged once per process, docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §12.5) |
| 421-423 | `src/AiRaccoon.Infrastructure/Embedding/CodeEmbedder.cs` (added 2026-08-22, #466: a code row that cannot embed used to reach `CodeCorpusSchema.MaxEmbedAttempts` and drop out of the drain's selection with no log line at all — 421 records the whole-batch fallback at Debug, 422 warns per failed attempt with its exception, 423 errors the moment a row crosses the ceiling and is abandoned) |
| 424, 425 | *(retired 2026-08-23, #497/#504 review)* — was `src/AiRaccoon.Infrastructure/Embedding/ManifestPoolingRepair.cs`'s pooling-mode-repaired and pooling-mode-not-repaired events (#470). Moved to 429-432 to add a second, truthful id pair for the #497 shape without extending into `EmbeddingService` (426-428), which `EventIdBlocks_DoNotInterleaveBetweenOwners` forbids for a second block on the same owner too — the same convention as the 418/419 move. Retired, never reused, same convention as 400/416/418/419/512/516 |
| 426-428 | `src/AiRaccoon.Infrastructure/Embedding/EmbeddingService.cs` (relocated from 418-419 on 2026-08-23, #522 review: 426 is `QueryTrimmedToWindow` (ex-418, ex-416), 427 is `InvalidThreadsSetting` (ex-419) — both unchanged in behavior, only the id moved. 428 is new: the resolved ORT intra-op thread count a local session was actually built with, logged in the same nested `Log` class as the other two — the round-tripped `embedding.threads` setting had no observable confirmation it took effect before this. Event 428 has one structured `Threads` string: the count, or `ORT default` for 0. Sinks can group by this field.) |
| 429-432 | `src/AiRaccoon.Infrastructure/Embedding/ManifestPoolingRepair.cs` (relocated from 424-425 on 2026-08-23, #497/#504 review, and doubled: 429/430 are the #470 sole-output shape unchanged in behavior (only the id moved) — 429 records the pooling block rewritten to 'model-output' at engine activation with vectors unchanged, 430 warns when it could not be written and 417 will therefore keep firing. 431/432 are new, for the #497 shape — a distinctly-named `onnx.embeddingOutput` the graph itself pools beside a genuinely token-level output: 431 records the same rewrite but says truthfully that vectors CHANGE (a different tensor is now read, so the D7 fingerprint change re-embeds, ADR-0084), 432 warns that event 417 will NOT catch a failed write here — it only fires when the output actually read is itself rank-2, and this shape's read output stays rank-3) |
| 433 | `src/AiRaccoon/Projects/ProjectRegistrationGuard.cs` (added 2026-08-23, WP6-6c, ADR-0089 decision 3): `LegacyProjectIdAccepted` at Warning — a project id has no registry row but the bank already holds rows for it, so the call (read or write) proceeds instead of being refused, warned once per id per process; the remedy branches on the id's shape: a guid names `racmem project id register <id>`, a raw-text id names `racmem repair project-ids --map <file> --apply` or `project id register <id>`. A clean non-interleaving gap after 429-432 (`ManifestPoolingRepair`) and before 497 (`ExtractionHostedService`) |
| 434-435 | `src/AiRaccoon.Infrastructure/Embedding/MlxCacheLimit.cs` (added 2026-09-25, ADR-0114): 434 `Applied` at Information — MLX's free-buffer cache capped for the MLX session, with the previous limit; 435 `NotApplied` at Warning — `libmlxc.dylib` could not be loaded, lacks the export, or refused the call, so the session runs with MLX's default cache (up to its memory limit) |
| 436-438 | `src/AiRaccoon.Infrastructure/Embedding/NeuralEngine/NeuralEngineEmbeddingGenerator.cs` (added 2026-09-26, ADR-0118): 436 `CompileStarted` at Information: the Neural Engine sessions load in the background while WebGPU serves; 437 `NeuralEngineServing` at Information: rows moved to the Neural Engine, sessions compiled or loaded from cache, with the seconds it took; 438 `Refused` at Warning: a load failure, timeout or parity-probe miss kept WebGPU until restart, with the trigger and reason |
| 439-441 | `src/AiRaccoon.Infrastructure/Embedding/NeuralEngine/CoreMlCache.cs` (added 2026-09-26, ADR-0118): 439 `WaitingForOtherProcess` at Information: another process holds the cache set's exclusive lock while it compiles; 440 `StaleSetPruned` at Information: a set for another model sha or ORT version, or a bucket's compiled model whose source graph is gone (an uninstalled tool version), was deleted; 441 `WriteFailed` at Warning: `coreml-cache/status.json` could not be written, or a stale set could not be deleted |
| 442-445 | `src/AiRaccoon.Infrastructure/Embedding/EntryEmbedder.cs` (added 2026-09-27, ADR-0119): 442 `BatchFellBackToOneRowAtATime` at Debug, a sub-batch failed as one call and its rows are retried one at a time; 443 `RowEmbedAttemptFailed` at Warning, one memory row failed on its own and was charged an attempt, with the exception; 444 `RowAbandonedAfterMaxEmbedAttempts` at Error, the row reached the ceiling and leaves every pending selection until it is rewritten or the model changes; 445 `HeadingCannotEmbed` at Warning, the structure heal gave a heading that fails alone the '' sentinel, and the row keeps its content vector |
| 446 | `src/AiRaccoon.Infrastructure/Maintenance/NoteChunkOrderRepairJob.cs` (added 2026-09-27, ADR-0122): 446 `Repaired` at Information, the once-per-bank note chunk order repair ran: how many source-citing notes it put in text order, and how many it left as stored because no order of their rows joins back into the body their path names |
| 447 | `src/AiRaccoon.Infrastructure/Maintenance/ChunkBoundaryRepairJob.cs` (added 2026-09-27, ADR-0122): 447 `Repaired` at Information, the once-per-bank chunk-boundary repair ran: files re-ingested, groups re-chunked, rows written, and notes left as stored because their text order is not provable from their rows |
| 448 | `src/AiRaccoon.Infrastructure/Ingestion/ChunkBudgetReconciler.cs` (added 2026-09-28, config-D review-fix F4): 448 `RebudgetCompleted` at Information, the chunk-budget rebudget pass ran: its report's counts (note and mirror groups re-chunked, unchanged, retryable, unprovable, terminal) at the resolved budget, and since 1.55.0 the phase's wall-clock as ` in {Elapsed}` (ChunkRebudgetReport.Elapsed). The report had no production reader before this; now a partial migration is visible in one line per pass |
| 449 | `src/AiRaccoon.Infrastructure/Embedding/CudaFallbackReporter.cs` — CUDA inference failed; warning carries the original exception and the selected persistent fallback provider |
| 450-452 | `src/AiRaccoon.Infrastructure/Embedding/OrtSessionLog.cs` (added 2026-10-23): 450 `NodePlacement` at Information, which execution provider got which nodes when a session was built, replacing ORT's generic "Some nodes were not assigned" warning; 451 `PlacementNotReported` at Information, ORT logged no placement for the session; 452 `Forwarded`, an ORT warning or error from a session being built, at its own level |
| 497-506, 508 | `src/AiRaccoon.Infrastructure/Extraction/ExtractionHostedService.cs` (507/509 removed 2026-08-11: per-element candidate/failure logs de-noised; 497-499 added 2026-09-11: a transient SQLITE_BUSY/LOCKED — the WP12 write-lock convoy — logs one concise line with no stack trace instead of 503/505/506: 497 the interval read, 498 the run-level read, 499 a per-project deferral. The exception-carrying events stay for genuine failures, and a deferred project still counts toward the pass's `failures` tag) |
| 525-529 | `src/AiRaccoon.Infrastructure/Maintenance/MaintenanceJobRunner.cs` (added 2026-08-15: one line per maintenance job that ran or failed, ADR-0070 — 530+ was taken by SweepHostedService and the uniqueness gate caught it; 527 added 2026-08-22, delta-review D6: the lastRun-ledger SELECT and `HasWorkAsync` used to run before the per-job try/catch, so either throwing escaped `RunDueAsync` and stopped every job registered after it — moved inside the same guard, logged distinctly from a run failure; 528 added 2026-08-23, WP3/#477: a job's `IReportsOutstandingRows.CountOutstandingRowsAsync` failing after the job itself already ran and is already ledger-stamped — only that pass's `job.<name>.rows` gauge is missing, logged distinctly from a run failure so it is not confused with one; 529 added 2026-09-25, ADR-0116: a due-check failing with `BundledModelInstallReplacedException` — the install watchdog is already shutting the process down — logs quietly at Debug instead of repeating 527's Warning every ~15s poll until then, grown in place since 530 is SweepHostedService's) |
| 510-524 | `src/AiRaccoon.Infrastructure/Maintenance/BankMaintenanceHostedService.cs` (517-519 added 2026-08-14: the pending-embed retry sweep, .NET-F1 — a watch-driven embedding failure used to leave a row permanently pending; 520-521 added 2026-08-14: the noise-entry retention purge, ADR-0039; 522-524 added 2026-08-15: the promotion-discard and search-quality retention purges, ADR-0055. **512 and 516 are retired**: both are still declared here but have had no call site since ADR-0070 moved vacuuming into `MaintenanceJobRunner`, which logs 525 instead — they cannot fire. Retired rather than deleted so the numbers are not reused; found by the 2026-08-16 checklist run. ADR-0076's on-demand poll loop deliberately reuses `RunFailed` (513) instead of minting a new id — a second near-duplicate would have interleaved with `MaintenanceJobRunner`'s adjacent 525-526 block) |
| 530-537 | `src/AiRaccoon.Infrastructure/Degradation/SweepHostedService.cs` (537 is H6: skipped for access mode; moved from 520-527 on 2026-08-14 so the maintenance owner could stay contiguous when the noise purge extended it) |
| 601-609 | `src/AiRaccoon/Hosting/Node/NodeRunner.cs` (606-607 are the loopback token, ADR-0020; 608 is the lost-the-port restart, ADR-0022; 604 and 609 are the unanswered probe, ADR-0043) |
| 610-612 | `src/AiRaccoon/Hosting/Watchdog/IdleWatchdog.cs` |
| 613-614 | `src/AiRaccoon/Hosting/Watchdog/InstallWatchdog.cs` (added 2026-09-25, ADR-0116: shuts the serve host down cleanly once its own install directory has been removed, most likely by `dotnet tool update -g racmem` replacing it out from under a still-running backend — automates ADR-0022's manual `serve --restart`; 613 is the one warning logged before stopping, 614 a failed check that leaves the loop to retry) |
| 620-623 | `src/AiRaccoon/Hosting/Node/ObservabilityRunner.cs` (landed in `4c4be1c`, #109) |
| 630 | `src/AiRaccoon/Hosting/Proxy/ProxyRunner.cs` (ADR-0020) |
| 631-635 | `src/AiRaccoon/Hosting/Proxy/BackendLauncher.cs`: 633 starts the shared backend, 634 reports it answering (pre-proof; proven only after the identity challenge), 635 reports startup failure. 631-632 are reserved since 1.57.2 removed automatic private backend startup. |
| 636-639 | `src/AiRaccoon/Hosting/Proxy/ProxyForwarder.cs` (ADR-0020) |
| 640 | `src/AiRaccoon/Observability/OtlpExport.cs` (ADR-0009; OTLP export disabled warning) |
| 650-658 | `src/AiRaccoon/Hosting/Node/ServerRestart.cs` (ADR-0022; 656 is the unanswered probe, ADR-0043; 657 is the unproven-listener refusal before the token is read, ADR-0106; 658 is the refusal to stop a server newer than this binary, ADR-0159) |
| 660 | `src/AiRaccoon/Hosting/Node/ShutdownEndpoint.cs` (ADR-0022) |
| 670-675 | `src/AiRaccoon/Settings/SettingsEndpoint.cs` (ADR-0075: the control-plane settings resource; 672/673 log the key only, never the value — sync credentials and the embedding API key go through here; 674 is the model-migration outbox commit, ADR-0076; 675 added 2026-08-21: the code corpus's own activation commit, no outbox, docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §3.3) |
| 680-681 | `src/AiRaccoon/Settings/RepairEndpoint.cs` (ADR-0075 amendment: the control-plane repair resource — 680 is a report served, 681 is a repair_requests outbox commit) |
| 682-683 | `src/AiRaccoon/Settings/PromotionQueuePruneEndpoint.cs` (ADR-0075 amendment: the control-plane promotion-queue-prune resource — 682 is a report served, 683 is a promotion_queue_prune_requests outbox commit) |
| 684 | `src/AiRaccoon/Settings/MaintenanceStatsEndpoint.cs` (ADR-0075 amendment: the control-plane maintenance-stats resource — read-only, no outbox) |
| 685 | `src/AiRaccoon/Settings/NoiseSummaryEndpoint.cs` (ADR-0075 amendment: the control-plane noise-summary resource — read-only, no outbox; closes `noise entries`' latent bank-open) |
| 686 | `src/AiRaccoon/Settings/WatchRegisteredEndpoint.cs` (ADR-0075 amendment: the control-plane watch-registered resource — read-only, no outbox; closes `watch registered`'s latent bank-open) |
| 687 | Retired 2026-12-08 (task/air-disclosure-output). `CliSettingsBackend.cs` owned it from 2026-09-22 for the N1 F38 residual disclosure — a settings command's acquired backend keeps running after the command exits, and the line named how to stop it; the 4h idle watchdog stays intended, so that was disclosure only. The disclosure is console output through `IDisclosureOutput` now (ADR-0156 amendment, 2026-12-08), not a log record, so the id is not reused. |
| 688-691 | Reserved since 1.57.2 removed `BackendSessions` private-backend shutdown and fallback warnings. Proof refusal is written to stderr as `Server.Unproven`; these IDs are not reused. |
| 692 | `src/AiRaccoon/Hosting/Common/OwnerOnlyFile.cs` (added 2026-09-23, ADR-0106 D1: an owned state directory whose only leak is group/world read or execute was tightened to owner-only, 0700 — logged once by `serve` through `NodeRunner`; a group/world-writable or foreign-owned directory is still refused) |
| 693 | `src/AiRaccoon/Hosting/Common/BackendLaunchArguments.cs` (added 2026-09-25, ADR-0116 follow-up: `ResolveExecutable` falls back off a missing own executable — the dotnet global-tool shim, then `PATH` — for a proxy whose resolved `Environment.ProcessPath` was deleted by `dotnet tool update`; logged once naming the missing own path and the fallback in use. New owner, since `BackendSessions`' 688-691 had no room to grow between `CliSettingsBackend`'s 687 and this file's own neighbor at 692) |
| 694 | `src/AiRaccoon.Infrastructure/Sqlite/SqliteProjectDirectory.cs` (added 2026-10-04: the project directory registered an id — a guid, or a raw-text id the bank already holds rows for — through `POST /projects`; logged once per registration, never for an id that was already registered) |
| 700, 702-704, 707-709 | `src/AiRaccoon.Infrastructure/Promotion/PromotionQueueService.cs` (701/705/706 removed 2026-08-11: per-element eviction/failure logs de-noised; 708 = prune summary; 709 added 2026-08-14 = stale promotion claims reclaimed, ADR-0037) |
| 710-711 | `src/AiRaccoon.Infrastructure/Maintenance/ProjectIdsRepairJob.cs` (ADR-0099: a stored `repair_requests.map_json` that bypassed endpoint validation — the poll refuses to fold and leaves the request open for a corrected `--apply`; 711 added 2026-09-05, Package F of docs/work/records/wip/air-run-once-repair-fully-converges-plan.md: the per-pass result receipt — one Information line per requested run stamping folds/drops/retires applied, rows moved, and chunk rows repositioned) |
| 713 | `src/AiRaccoon.Infrastructure/Maintenance/ProjectIdAliasCacheHostedService.cs` (Package E1: the startup warm of the choke-point alias cache failed — P3 enforcement stays disarmed until the next reload; fail-open, never blocks startup) |
| 714 | `src/AiRaccoon.Infrastructure/Maintenance/ProjectIdAliasCacheHostedService.cs` (added 2026-09-05: the startup warm was cancelled by shutdown — Information, one line per occurrence, enforcement warms on the next reload) |
| 712 | `src/AiRaccoon.Infrastructure/Sqlite/ProjectIdAliases.cs` (added 2026-09-05, Package E of docs/work/records/wip/air-run-once-repair-fully-converges-plan.md: the cache reload skips direct-SQL `alias` rows with a NULL winner and says so — a null winner would fold an id to null downstream) |
| 800-807 | `src/AiRaccoon/Setup/Cli/Commands/EncryptionCommands.cs` |
| 896-900 | `src/AiRaccoon.Infrastructure/Sqlite/Memory/SqliteMemoryStore.cs` and `SqliteMemoryStore.Replace.cs` (896 added 2026-11-18, ADR-0151: a replace-by-path digest that lost the race for its own path — the guard's re-check under the lock, or a claim another digest holds — wrote 0 rows and logged it at Information through 899, which is the line that says a replace ran; the skip is now Debug under 896 with its reason, and `write.replace.rows` still records the 0, the same convention as 897-898 below it; path corrected 2026-08-22, same commit that added 899: the doc named `Sqlite/SqliteMemoryStore.cs`, but the file has lived at `Sqlite/Memory/SqliteMemoryStore.cs` since the class was split into partials — 899 is WP11 Finding (b)'s `ReplaceCoreAsync` transaction-span log, in `Replace.cs`, sharing the `Log` class nested in the outer `SqliteMemoryStore` partial (WP12 split its single "held the write lock" message into separate wait/held numbers once the chunker moved outside the lock); 898 added WP12 review round 3: the watch-digest chunk claim's best-effort release failing in the catch path (a rare BUSY/LOCKED on that DELETE), placed just below 899 rather than after 900 to leave `SqliteMemoryStore.cs`'s own 900 undisturbed; 897 added 2026-09-14, fix/bank-busy-tool-ux: the search's access-rating bump skipped on a busy bank — one friendly Warning with no exception, and the search still returns its results; grew the block downward rather than into `SqliteConnectionFactory`'s 901-903, the same convention as 898) |
| 901-906 | `src/AiRaccoon.Infrastructure/Sqlite/SqliteConnectionFactory.cs` (added 2026-08-21: the overlap-prune report (formerly the v11 ladder step, now an unconditional open-time step)'s overlap-prune report — one line per pruned watch + a count, docs/work/records/indexed/2026-08-21-code-search-implementation-plan.md §4; the migration itself is silent and only returns the pruned list, since `SqliteConnectionFactory.InitializeAsync` is the one caller in the chain that owns a logger. 904 added 2026-09-23, F34: the one-time v17 ladder step's scope-less/workspace-less `entries` row count, same silent-migration/logging-caller split as 901-903. 905-906 added 2026-09-24, ADR-0111: the key-check sidecar's rewrite-on-mismatch and write-unavailable lines) |
| 910-915 | `src/AiRaccoon/Tools/ToolRefusals.cs` (913 added air-handle-tool-cancellation-errors-gracefully: the live-connection cancellation line; 914 added 2026-09-28: the caller-cancelled timeout line with elapsed ms and the query's length as a raw `QueryLength` number; 915 added same day: the no-query rendering of that same timeout line) |
| 920-921 | `src/AiRaccoon/Tools/MemoryTools.cs` (docs/adr/0040: read-path query guard shadow-mode verdict; 921 added — WP10, docs/plans/2026-08-15-performance-metrics-implementation.md: best-effort phase-measurement recording failure) |
| 951 | `src/AiRaccoon.Infrastructure/Sqlite/NoiseShadowObserver.cs` (ADR-0039: shadow mode records what a detector would have rejected, without rejecting) |
| 960 | `src/AiRaccoon.Infrastructure/Metrics/MetricsRecorder.cs` (docs/plans/2026-08-15-performance-metrics-implementation.md, WP3) |
| 961 | `src/AiRaccoon.Infrastructure/Metrics/SqliteMetricsStore.cs` (WP3: the save-time query-identity allowlist) |
| 970-974 | `src/AiRaccoon.Infrastructure/Metrics/MetricsFlusher.cs` (WP3; moved from 962-964 and extended to 973-974 — the bounded shutdown-time final flush, review-fixes blocker 2 — freeing room the old block did not have: it sat wedged between SqliteMetricsStore's 961 and SqliteSearchQualityService's 965) |
| 980-981 | `src/AiRaccoon.Infrastructure/Maintenance/MaintenanceJobs.cs` (added 2026-12-05, ADR-0156 (f): the sink's reaper, on the same job list as `MetricsRetentionJob` and calling the same `LogRetentionService` `logs prune` calls. 980 `Pruned` at Information, one line per pass: the live rows it deleted after rolling them into `log_aggregates`, the aggregate rows written and the expired aggregate rows pruned; 981 `CeilingEnforced` at Warning, `log_entries` held more rows than `logs.max-rows` and the oldest were rolled up and deleted in that pass, with the ceiling and the overflow. 982-984 were its owner's reservation until `logs-cli` took them) |
| 982-984 | `src/AiRaccoon/Setup/Cli/Commands/LogCommands.cs` (added 2026-12-05, ADR-0156 consequences + ADR-0075 amendment: the log sink's CLI verbs. 982 `FailedToRead` at Warning, 983 `FailedToPrune` at Warning, 984 `Pruned` at Information — the pass's counts. `logs dump` only reads; `logs prune` is the second CLI writer and calls `LogRetentionService` rather than a second roll-up) |
| 985-991 | `src/AiRaccoon.Infrastructure/Logging/LogFlusher.cs` (added 2026-12-05, ADR-0156: the bank log sink's block, relocated from 975-979 when 980-984 were taken by the reaper and the CLI - a file's range is min..max, so a fresh id above a neighbour's block interleaves and `EventIdBlocks_DoNotInterleaveBetweenOwners` fails. 985 is a flush that failed for a batch, with the row count it dropped and no retry; 986 the bank sink's minimum level, which could not be read, so the sink falls back to Warning; 987 a pass that found the store unavailable and left the pump untouched, at Debug because it repeats every interval while the bank is closed; 988 a settings read that fell back, the same shape as MetricsFlusher's 972; 989 a shutdown flush that failed outright; 990 a flush pass that threw and the loop swallowed it, because an escaping exception stops the host; 991 added 2026-12-05 by the review fixes: a shutdown whose final pass could not drain, with the rows still queued - the entries die with the process and are counted as dropped in the measurement buffer and on stderr, so ADR-0156 (d) counts what it abandoned) |
| 964-965 | `src/AiRaccoon.Infrastructure/Sqlite/SqliteSearchQualityService.cs` (WP10, docs/plans/2026-08-15-performance-metrics-implementation.md: `RecordSearchSafeAsync`'s best-effort failure. 964 added 2026-09-14, fix/search-quality-busy-log: the write lost the lock to another writer (SQLITE_BUSY/LOCKED anywhere in the chain) now logs one friendly Warning with no exception — the same raw-exception noise class the tool path's 912 had; grew the block downward into the room `MetricsFlusher` vacated with its 962-964 move. 965 stays for the genuine failures and keeps the exception attached) |
| 1000-1001 | *(retired 2026-09-22, task/psr-w3-p31)* — was `src/AiRaccoon/Setup/Cli/Commands/DoctorCommands.cs`'s key-resolution and bank-open failure logs (GH #357). Relocated to 1014-1016 to add the bank-is-not-a-database warning without extending into `EmbedDrainReporter` (1002-1013), which `EventIdBlocks_DoNotInterleaveBetweenOwners` forbids — the same convention as the 418/419 and 424/425 moves. Retired, never reused, same convention as 400/416/512/516 |
| 1017 | `src/AiRaccoon/Tools/EntryTools.cs` (2026-12-07, 5.0 tool surface: get_entry records a correlationId use best-effort; 1017 is the Warning when that record fails and the read still succeeds) |
| 1014-1016 | `src/AiRaccoon/Setup/Cli/Commands/DoctorCommands.cs` (relocated from 1000-1001 on 2026-09-22, task/psr-w3-p31: 1014 is `FailedToResolveKey` (ex-1000) and 1015 is `FailedToOpenBank` (ex-1001), both unchanged in behavior, only the id moved. 1016 is new — the bank exists but is not a SQLite database (SQLITE_NOTADB), the log half of F7's documented exit, `Bank.Corrupted` 32 since 1.45.0 (ADR-0107), 26 before) |
| 1002-1013 | `src/AiRaccoon.Infrastructure/Embedding/EmbedDrainReporter.cs` (relocated 2026-08-26 from `EmbedDrainService.cs` — the whole nested Log class moved so the migration relay reports through the same declarations instead of a second copy; moving only the pass ids would have left EmbedDrainService owning 1004/1006 inside the reporter's 1002-1013 span, which `EventIdBlocks_DoNotInterleaveBetweenOwners` forbids, same wedge as 416/418/424. 1002-1007 unchanged in behavior, only the owning type moved. 1008-1013 new, LANE P4: the migration relay had no log line at all — 1008 the drain starting with rows owed, 1009 a stale lease reclaimed from a dead holder (the shape `PromotionQueueService`'s 709 already logs for promotion claims), 1010 the lease held by another relay pass (was a silent `return false`), 1011 the migration already finished by another pass (also silent), 1012 no embedding provider configured — observability only, one Warning per process per migration; the drain still throws and the bank stays ToolGate-locked until the model-reset guard lands (its own follow-up), 1013 a time-strided progress heartbeat — one line per lease TTL, O(elapsed time) not O(rows)) |

## How this table is produced

Regenerate it by measuring, not by hand-editing a row: reserving a block by inference
from the nearest file you happen to be reading is exactly how ids collide.

```bash
# every EventId with its file:line, sorted
grep -rn "LoggerMessage(EventId = " src --include="*.cs" \
  | sed -E 's/^([^:]+):([0-9]+):.*EventId = ([0-9]+).*/\3\t\1:\2/' \
  | sort -n

# duplicate check — must print nothing
grep -rho "LoggerMessage(EventId = [0-9]\+" src --include="*.cs" | grep -oE "[0-9]+" | sort -n | uniq -d
```

Both greps are scoped to `LoggerMessage(EventId = `: a bare `EventId = ` also matches plain
constants such as `ProjectIdsRepairJob.PassReceiptEventId = 711`, which over-counts and reports a
false duplicate.

Before claiming a new block is free, run the duplicate check above across the *whole*
assembly, not just the file or module you're adding to — a block picked by "this looks
free from here" is how a collision gets introduced even with the numbering otherwise
clean.
