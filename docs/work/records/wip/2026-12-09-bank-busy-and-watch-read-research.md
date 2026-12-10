# Research — bank-busy is transient, and an unchanged file is not read

**Date:** 2026-12-09 · **Base:** main `50bdfc86` (`VERSION` 6.0.2) · **Task:** `air-busy-retry-log-and-watch` · **Loop:** low · **Lane:** orchestrator (research and integration), dotnet-engineer (code).

## The report that started this

A live Windows server (`C:\Source\Common`, one `racmem` process) logged, in one burst:

- `EventId 304` — `Watch digest of …\docs\work\2026.4929-release-flow.json failed` and `…\tmpmlqgdf4z.tmp failed`,
  both `Microsoft.Data.Sqlite.SqliteException … SQLite Error 5: 'database is locked'`, both thrown at
  `SqliteMemoryStore.DeleteSourcePathAsync` → `WriteTransaction.InWriteTransactionAsync` → `BEGIN IMMEDIATE`.
- `EventId 985` — `Bank log flush failed for a batch of 9; the rows are dropped, not retried`, thrown at
  `SqliteLogStore.GetOrCreateSnapshotAsync`, `25 lost since start`.
- Separately: the same process at 600–800 % CPU (sum of per-core) with 3.4 TB of cumulative reads.

## Findings, each with its source

**F1 — both failures are the same shape: one short write, a 5 s budget, no retry, drop.**
`DefaultTimeout = 5` (`src/AiRaccoon.Infrastructure/Sqlite/SqliteConnectionFactory.cs:526`) and
`PRAGMA busy_timeout=5000` (`:577`). The failing writes are a subtree delete and one INSERT, so the lock was
held elsewhere for the whole budget — not by the two writes themselves. `VERIFIED` (source + stack line numbers
match `50bdfc86`: `SqliteMemoryStore.Deletes.cs:95`, `WatchDigestExecutor.cs:69`/`:244`).

**F2 — the log sink retries nothing, while three of its siblings do.**
`LogFlusher.FlushOnceAsync` calls `store.GetOrCreateSnapshotAsync` then `store.SaveBatchAsync` with no BUSY
handling; any throw before the first chunk drops the whole drained batch
(`src/AiRaccoon.Infrastructure/Logging/LogFlusher.cs:149-176`, `CountDropped`). `METRICS` retries BUSY
(`src/AiRaccoon.Infrastructure/Metrics/MetricsFlusher.cs:211`, `MaxSaveAttempts = 3`, `SaveRetryDelay = 50 ms`),
and `LogRetentionService` retries BUSY (`Logging/LogRetentionService.cs:98`). `VERIFIED` (source).

**F3 — ADR-0156(d) forbids *re-queueing*, not *retrying in the pass*.**
"The rows are dropped, not re-queued: a re-queue into a full pump is how a sink becomes a leak"
(`docs/adr/0156-error-logs-are-a-bounded-sink-with-a-trace-id.md`, §(d)). A bounded retry holds the rows in the
pass, never in the pump, so it is inside the ruling — but the amendment still has to say so. `VERIFIED` (source).

**F4 — the watch digest counts a transient lock against the file and the watch.**
`WatchPipeline.RunJobAsync`'s catch skips set-aside for `DbException` but still calls
`retryPolicy.RecordFailure` (`src/AiRaccoon.Infrastructure/Watch/WatchPipeline.cs:330-348`);
`WatchRetryPolicy.MaxFailures = 5` then stops the watch (`Watch/WatchRetryPolicy.cs:12,43`). A BUSY digest also
never reaches `UpdateLastChangeAsync` (`WatchDigestExecutor.cs:197,245`), so the watch's watermark does not move.
`EXTENSION_LOOP` (traced, not measured): enough BUSY digests keep the watch unsynced, and an unsynced watch
full-scans at the next registration (`WatchHostedService.cs:274`).

**F5 — an unchanged file is read whole and hashed before the bank is asked.**
`WatchDigestExecutor.DigestExistingFileAsync:166-169` — `new FileInfo(...).Length`, then
`File.ReadAllTextAsync` (whole file), then `SHA-256`, then `watchStore.GetFileHashAsync`. Every spurious OS
event therefore costs a full read plus a full hash, and a full scan costs the whole tree.
`watch_files` already stores `size` and `updated_at` (`WatchStore.cs:51-55`, `WatchFileStamp`).
`VERIFIED` (source).

**F6 — the metadata rule the fix reuses already exists, with a safe direction.**
`WatchCatchUp.IsDue` treats a file as due when `LastWriteTimeUtc >= stamp.UpdatedAt` or the size differs
(`Watch/WatchCatchUp.cs`, `IsDue`). So "not due" is `mtime < updated_at` **and** equal size. The strict `<` is
load-bearing: `updated_at` is whole seconds (`ToUnixTimeSeconds`), so a same-second rewrite must fall through to
the content read, or the digest would skip a real change forever. `VERIFIED` (source).

**F7 — the cross-process claim happens after the read and the hash.**
`SqliteMemoryStore.ReplaceCoreAsync` reads content first (in `FileIngestor.IngestFileAsync`,
`SqliteMemoryStore.Replace.cs:226`) and only then opens the write transaction and claims the path
(`TryClaimChunkerAsync`, `:317-321`). So N processes watching one tree each read and hash every changed file;
only one writes. F5's metadata pre-check removes the unchanged case; the changed case needs the claim moved
ahead of the read. `VERIFIED` (source); the process multiplier is `NOT_MEASURED` on the reporter's machine
(one process, per the owner).

**F8 — the reporter's measurement could not run here.**
`Get-Process`, Process Monitor and `dotnet-stack` read the Windows host; this session runs on macOS. Procedure
recorded for the owner: (1) `Get-Process ai-raccoon | measure`; (2) ProcMon filtered on the process, 30 s,
sorted by Path — `memory.db`/`-wal` at the top means SQLite and maintenance, source paths mean digests;
(3) `dotnet-stack report -p <pid>`. `UNVERIFIED` on the host.

**F9 — the incident shape has a shipped precedent.**
`docs/plans/2026-08-07-watch-scan-runaway-fix.md` records a runaway catch-up scan (wrong project id, watch
removed mid-scan, ~7 files/s, 100–150 % CPU, 5,600 duplicate entries) and its five work packages. Every WP
landed; the "one process per tree" and unbounded-scan causes were fixed there. This task does not reopen it.
`VERIFIED` (source).

## Hazards this task must not introduce

| # | Hazard | Bound |
|---|---|---|
| H1 | Retrying a log chunk that the store may have partially written duplicates rows | the retry unit is one chunk's own transaction; a chunk that committed is never re-run (`SaveBatchAsync`'s per-chunk `committed` count is already the contract) |
| H2 | The retry budget outlives the pass deadline | 4 chunks (`PassRowCap` 2000 / `RowsPerChunk` 500) × 2 extra attempts × 200 ms = 1.6 s against the 8 s `PassDeadline`; the pass token cancels the delay |
| H3 | A BUSY digest that is retried forever starves the pipeline | bounded attempts; the exhausted case still logs 304 and leaves the file to the next changed-files scan (its fingerprint is unchanged, so it stays due) |
| H4 | The metadata pre-check skips a real same-second edit | strict `mtime < updated_at`, plus equal size; a same-second mtime reads the content (F6) |
| H5 | Claim-before-read deadlocks two processes on the same path | the existing claim is a row with `ClaimStaleAfter = 5 min` and a `finally` release; a loser skips the file, it does not wait on a lock |

## Test list (designed before the code, per `design-tests`)

| # | Test | Failure mode it targets | Mutation that proves it real |
|---|---|---|---|
| T1 | `SaveBatchAsync` with a busy bank on the snapshot INSERT → 0 rows dropped | the whole batch is lost on transient contention | remove the snapshot retry → `25 lost` reappears |
| T2 | `SaveBatchAsync` with a busy bank on chunk 2 → chunk 1 kept, chunk 2 retried, no duplicate of chunk 1 | double-write on retry | retry the whole batch instead of the chunk → duplicate rows |
| T3 | retries exhausted → `LogSaveResult.Failure` set, `Committed` = the prefix | a silent swallow of a real failure | cap attempts at 1 → test goes green on a failure that should be reported |
| T4 | `RunJobAsync` with `SqliteException(…, 5)` once then success → digest ran twice, no `RecordFailure`, watch Healthy | transient lock counted against the file/watch | remove the busy branch → `RecordFailure` fires |
| T5 | `RunJobAsync` with busy on every attempt → 304 logged once, `RecordFailure` **not** called, event not set aside | retry loop hides a real lock storm; or set-aside on a lock | call `RecordFailure` on exhaustion → counter moves |
| T6 | digest of a file whose stamp is `mtime < updated_at` and size equal → no `ReadAllTextAsync` | the read is the defect | make the pre-check compare `<=` → the same-second test goes red instead |
| T7 | digest of a file whose `mtime == updated_at` (same second) and size equal → content is read and the change is ingested | skipping a real change (H4) | drop the size comparison → skipped-change test goes red |
| T8 | digest of a changed file: the claim is taken before the content read, and a second process's claim attempt sees it | two processes read and hash the same file | move the claim back after the read → the second read is observed |

## Out of scope

- The VACUUM/checkpoint cadence and its exclusive lock (`MaintenanceJobs.cs:19-26`, `BankMaintenanceHostedService.cs:229`). A root cause of the *window*, not of the drop; it needs its own decision.
- Moving the log tables to their own file. ADR-level, not this task.
- The owner's Windows measurement (F8) — recorded, not run.

## Plan revision 4 — the architect review's 12 findings, folded

The review returned **REJECT** with six MUST and six SHOULD/QUESTION findings. All twelve are folded; the changed
design is what ADR-0168 now says. The plan graph is frozen at revision 3 (a step had already completed when the
review landed), so this section is the amendment of record.

| # | Finding | What changed |
|---|---|---|
| F1 | The pre-read claim blocks the replace it protects: `TryClaimWatchDigest` is one row per (project_id, path), so a claim held through `ReplaceIfFileChangedAsync` makes `ReplaceCoreAsync`'s own `TryClaimChunkerAsync` fail and the replace silently ingests nothing | The digest **releases** the claim as soon as the content is hashed, before it calls the replace. The replace's in-transaction claim stays authoritative. A happy-path "a changed file still ingests" AC is added to prove it |
| F2 | `mtime < updated_at` hides real changes: a file restored by git or a backup has an *older* mtime than the digest's stamp and would be skipped while its content changed | Skip only when the file's mtime **equals** the mtime recorded with the fingerprint. Requires `watch_files.mtime`, added the way `size` was (`EnsureWatchFilesSizeColumnAsync` pattern, no numbered migration) |
| F3 | The "no read" ACs cannot go red — the executor calls `File.ReadAllTextAsync` directly, so nothing can observe the absence of a read | The read goes through a new `IFileContentReader` port; the test counts calls on it |
| F4 | The log-sink integration test cannot raise BUSY cleanly (the connection waits 5 s) | The retry is extracted as `BusyRetry` and unit-tested with `FakeTimeProvider` and a throwing delegate; one `[Slow]` integration test holds the lock past the timeout to prove the wiring |
| F5 | The stated budget was wrong: each attempt already waits the 5 s busy timeout | Restated in ADR-0168: the pass deadline is the bound, the log sink gets one retry (attempts = 2), a digest gets three attempts and about 10.5 s worst case in a four-slot pool |
| F6 | Two release ACs could not fail (`cat VERSION`, `grep ... \|\| true`) | `test "$(cat VERSION)" = "6.0.4"`, and the EventId count asserted equal to 0 |
| F7 | Two shipped texts contradict the change: 985's message and its `logging-event-ids.md` row say "no retry" | `log-busy-retry` now owns `LogFlusher.cs` and the reference page, with an AC that the "no retry" claim is gone |
| F8 | Nothing tests the drop-accounting seam once retries exist | A fake store returning `LogSaveResult(200, failure)` asserts the dropped count is exactly `batch.Count - 200` |
| F9 | Filtered AC checks pass on zero executed tests; `~Claim` is an unanchored substring | Every filtered AC carries `--minimum-expected-tests` |
| F10 | File lists understated the blast radius of adding interface members | `NullCodeSupport.cs` (NullWatchStore), `WatchTestFakes.cs`, `FakeMemoryStore.cs` are named in the owning step |
| F11 | A lost claim has no honest `SkipReason`, and any value would show the file as a fault in `watch status` | A lost claim returns `default` with **no** `SkipReason`: transient contention is not a property of the file |
| F12 | The skip path needs the hash, which the new getter did not return | One single-path getter returns hash + updated_at + size + mtime together; two round trips would cost what the step exists to save |

Attacks that did not land, recorded so they are not re-litigated: the log chunk retry cannot re-run a committed chunk
(one transaction per chunk, the offset advances only on success); the digest retry cannot double-ingest (fingerprint
and chunks commit together, so a second attempt re-reads and hash-skips); the pre-read claim holds no lock across the
read, so it introduces no lock-order deadlock.
