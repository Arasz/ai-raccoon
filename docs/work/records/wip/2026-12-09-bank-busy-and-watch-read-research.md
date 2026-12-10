# Research — bank-busy is transient, and an unchanged file is not read

**Date:** 2026-12-09 · **Base:** main `50bdfc86` (`VERSION` 6.0.2) · **Task:** `air-busy-retry-log-and-watch` · **Loop:** low · **Lane:** orchestrator (research and integration), dotnet-engineer (code).

## The report that started this

A live Windows server (`C:\Source\Common`, one `racmem` process) logged, in one burst:

- `EventId 304`, `Watch digest of …\docs\work\2026.4929-release-flow.json failed` and `…\tmpmlqgdf4z.tmp failed`,
  both `Microsoft.Data.Sqlite.SqliteException … SQLite Error 5: 'database is locked'`, both thrown at
  `SqliteMemoryStore.DeleteSourcePathAsync` → `WriteTransaction.InWriteTransactionAsync` → `BEGIN IMMEDIATE`.
- `EventId 985`, `Bank log flush failed for a batch of 9; the rows are dropped, not retried`, thrown at
  `SqliteLogStore.GetOrCreateSnapshotAsync`, `25 lost since start`.
- Separately: the same process at 600–800 % CPU (sum of per-core) with 3.4 TB of cumulative reads.

## Findings, each with its source

**F1, both failures are the same shape: one short write, a 5 s budget, no retry, drop.**
`DefaultTimeout = 5` (`src/AiRaccoon.Infrastructure/Sqlite/SqliteConnectionFactory.cs:526`) and
`PRAGMA busy_timeout=5000` (`:577`). The failing writes are a subtree delete and one INSERT, so the lock was
held elsewhere for the whole budget, not by the two writes themselves. `VERIFIED` (source + stack line numbers
match `50bdfc86`: `SqliteMemoryStore.Deletes.cs:95`, `WatchDigestExecutor.cs:69`/`:244`).

**F2, the log sink retries nothing, while three of its siblings do.**
`LogFlusher.FlushOnceAsync` calls `store.GetOrCreateSnapshotAsync` then `store.SaveBatchAsync` with no BUSY
handling; any throw before the first chunk drops the whole drained batch
(`src/AiRaccoon.Infrastructure/Logging/LogFlusher.cs:149-176`, `CountDropped`). `METRICS` retries BUSY
(`src/AiRaccoon.Infrastructure/Metrics/MetricsFlusher.cs:211`, `MaxSaveAttempts = 3`, `SaveRetryDelay = 50 ms`),
and `LogRetentionService` retries BUSY (`Logging/LogRetentionService.cs:98`). `VERIFIED` (source).

**F3, ADR-0156(d) forbids *re-queueing*, not *retrying in the pass*.**
"The rows are dropped, not re-queued: a re-queue into a full pump is how a sink becomes a leak"
(`docs/adr/0156-error-logs-are-a-bounded-sink-with-a-trace-id.md`, §(d)). A bounded retry holds the rows in the
pass, never in the pump, so it is inside the ruling, but the amendment still has to say so. `VERIFIED` (source).

**F4, the watch digest counts a transient lock against the file and the watch.**
`WatchPipeline.RunJobAsync`'s catch skips set-aside for `DbException` but still calls
`retryPolicy.RecordFailure` (`src/AiRaccoon.Infrastructure/Watch/WatchPipeline.cs:330-348`);
`WatchRetryPolicy.MaxFailures = 5` then stops the watch (`Watch/WatchRetryPolicy.cs:12,43`). A BUSY digest also
never reaches `UpdateLastChangeAsync` (`WatchDigestExecutor.cs:197,245`), so the watch's watermark does not move.
`EXTENSION_LOOP` (traced, not measured): enough BUSY digests keep the watch unsynced, and an unsynced watch
full-scans at the next registration (`WatchHostedService.cs:274`).

**F5, an unchanged file is read whole and hashed before the bank is asked.**
`WatchDigestExecutor.DigestExistingFileAsync:166-169`, `new FileInfo(...).Length`, then
`File.ReadAllTextAsync` (whole file), then `SHA-256`, then `watchStore.GetFileHashAsync`. Every spurious OS
event therefore costs a full read plus a full hash, and a full scan costs the whole tree.
`watch_files` already stores `size` and `updated_at` (`WatchStore.cs:51-55`, `WatchFileStamp`).
`VERIFIED` (source).

**F6, the metadata rule the fix reuses already exists, with a safe direction.**
`WatchCatchUp.IsDue` treats a file as due when `LastWriteTimeUtc >= stamp.UpdatedAt` or the size differs
(`Watch/WatchCatchUp.cs`, `IsDue`). So "not due" is `mtime < updated_at` **and** equal size. The strict `<` is
load-bearing: `updated_at` is whole seconds (`ToUnixTimeSeconds`), so a same-second rewrite must fall through to
the content read, or the digest would skip a real change forever. `VERIFIED` (source).

**F7, the cross-process claim happens after the read and the hash.**
`SqliteMemoryStore.ReplaceCoreAsync` reads content first (in `FileIngestor.IngestFileAsync`,
`SqliteMemoryStore.Replace.cs:226`) and only then opens the write transaction and claims the path
(`TryClaimChunkerAsync`, `:317-321`). So N processes watching one tree each read and hash every changed file;
only one writes. F5's metadata pre-check removes the unchanged case; the changed case needs the claim moved
ahead of the read. `VERIFIED` (source); the process multiplier is `NOT_MEASURED` on the reporter's machine
(one process, per the owner).

**F8, the reporter's measurement could not run here.**
`Get-Process`, Process Monitor and `dotnet-stack` read the Windows host; this session runs on macOS. Procedure
recorded for the owner: (1) `Get-Process ai-raccoon | measure`; (2) ProcMon filtered on the process, 30 s,
sorted by Path, `memory.db`/`-wal` at the top means SQLite and maintenance, source paths mean digests;
(3) `dotnet-stack report -p <pid>`. `UNVERIFIED` on the host.

**F9, the incident shape has a shipped precedent.**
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
- The owner's Windows measurement (F8), recorded, not run.

## Plan revision 4, the architect review's 12 findings, folded

The review returned **REJECT** with six MUST and six SHOULD/QUESTION findings. All twelve are folded; the changed
design is what ADR-0168 now says. The plan graph is frozen at revision 3 (a step had already completed when the
review landed), so this section is the amendment of record.

| # | Finding | What changed |
|---|---|---|
| F1 | The pre-read claim blocks the replace it protects: `TryClaimWatchDigest` is one row per (project_id, path), so a claim held through `ReplaceIfFileChangedAsync` makes `ReplaceCoreAsync`'s own `TryClaimChunkerAsync` fail and the replace silently ingests nothing | The digest **releases** the claim as soon as the content is hashed, before it calls the replace. The replace's in-transaction claim stays authoritative. A happy-path "a changed file still ingests" AC is added to prove it |
| F2 | `mtime < updated_at` hides real changes: a file restored by git or a backup has an *older* mtime than the digest's stamp and would be skipped while its content changed | Skip only when the file's mtime **equals** the mtime recorded with the fingerprint. Requires `watch_files.mtime`, added the way `size` was (`EnsureWatchFilesSizeColumnAsync` pattern, no numbered migration) |
| F3 | The "no read" ACs cannot go red, the executor calls `File.ReadAllTextAsync` directly, so nothing can observe the absence of a read | The read goes through a new `IFileContentReader` port; the test counts calls on it |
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

## Code review, second round, 1 BLOCKER, 4 MAJOR, 7 MINOR, all folded

The `code-reviewer` pass returned **REJECT** on the first implementation. The findings and what changed:

| # | Finding | What changed |
|---|---|---|
| F1 BLOCKER | A replace that **declined** (another process won the in-transaction claim) still wrote the new size and write time beside the old hash, so every later digest took the unchanged path and the stale chunks stayed for good | `SetFileStampAsync` now runs only when `replaceResult.Replaced`. New test: a declining replace leaves the path stale, and the next digest reads it again |
| F3 MAJOR | The claim was taken before the unchanged check, so the cheap path needed the **write lock** and the ADR's "one query, no file open" was false | The stamp check comes first; the claim is taken only when a read is needed. An unchanged file now touches no write lock |
| F2 MAJOR | The "claim precedes the read" test could not fail if the claim moved after the read | `CountingFileContentReader.ClaimProbe` records the claim count at the first read; the test asserts it is 1 |
| F4 MAJOR | Four plan ACs were false or vacuous (changelog filename, `grep -c … \|\| true`, "reports a skip", "mtime equals updated_at", one-chunk "no duplicate" test) | Each corrected in this record; a two-chunk busy test now proves the retried unit is the chunk |
| F5 MAJOR | The new `LogFlusher` test passes on `origin/main` and proves nothing about the retry | Its summary now states the truth: it guards the accounting seam; the retry is proven by `BusyRetryTests` and `SqliteLogStoreBusyRetryTests` |
| F6 MINOR | No migration test for the column and no real-SQL mapping test, a silently-null mapping would leave every unit test green and the skip never taken | `MemorySchemaWatchFilesMtimeTests`: nullable column, an older bank gains it and keeps its rows, and the fingerprint round-trips size + write time through `MemorySql` |
| F7 MINOR | The claim release in `finally` could throw and mask the digest's own exception, leaking the claim for the stale window | `ReleaseDigestClaimAsync` is best effort and logs EventId 898 |
| F8 MINOR | A lost claim returned "no skip", which the pipeline settled as a **success**, resetting the file's failure streak and clearing a real skip reason | `WatchDigestOutcome.ClaimLost`; the pipeline returns without `RecordSuccess`/`Settle` |
| F9 MINOR | ADR-0168's Consequences restated the rejected inequality rule and claimed a cost the code does not pay | Rewritten: equality, the coarse-stamp rule, and the real cost |
| F10 MINOR | Three XML doc blocks were orphaned by inserting members above them | Each moved back to the method it describes; the doubled `WriteFile` summary merged |
| F11 MINOR | Ticks only separate two rewrites on a filesystem with sub-second stamps; a rename preserves length and write time | `ProvenByAStamp`: a write time on a whole-second boundary is read, never trusted. Test added |
| F12 MINOR | The BDD tick change removed the harness's only route to the rule's real hazard | A unit test pins the accepted blind spot: equal length, equal write time, different content → no read, no replace |

### CI found what the local gates could not: the memory port grew past its cap

`build-fast` failed on `SqliteMemoryStoreSizeRatchetTests`: adding the two claim methods to `IMemoryStore` took it
from 27 members to 29, and that ratchet says **split it, don't raise the cap**. The claim is a watch-digest concern,
not a general memory one, so it now lives on its own `IDigestClaimStore` port in `AiRaccoon.Core.Ingestion`
(`TryClaimDigestAsync` + `ReleaseDigestClaimAsync`). `SqliteMemoryStore` still implements them; `IMemoryStore` is back
at 27 and the ratchet is untouched. `WatchDigestExecutor` takes the narrow port beside the memory port, and DI
registers it off the store singleton.

This is the second time this task's own tests could not see a gate: the ratchet is a *fast* unit test, but it reads the
reflected member count of the shipped interface, so only a build of the real type sees it. It ran under the touched
filters, but the filters were chosen before the interface had the members.

## Third review: CodeRabbit on PR #1032, 3 MAJOR, 1 BLOCKER-adjacent, the rest minor

CI's `build-fast` caught the interface ratchet first (above). The bot review then found four defects that no local
gate could see, because each needs two processes or a row the local fakes did not model.

| # | Finding | What changed |
|---|---|---|
| MAJOR | `ClearWatchFileStamps` cleared `path >= watchPath + "/"`, so a **single-file watch's own row survived** the full re-scan that exists to repair a wrong fingerprint | the statement matches the exact path as well as its descendants; `WatchStoreStampInvalidationTests` covers a file watch, a directory watch and a name-prefix sibling |
| MAJOR | A set-aside file keeps a `skip:` fingerprint **with a size and a write time**, so the metadata shortcut silenced the restart catch-up's deliberate retry | the shortcut now refuses a skip-marked hash; `Digest_WhenTheStoredFingerprintIsASetAsideSkip_StillReads` |
| MAJOR | A lost claim returned without re-queuing, and dispatch had already dropped the pending entry: a newer same-size edit could stay out of the mirror until the file changed again (the bot backed this with a TLA model) | `WatchPipeline.Requeue` puts the event back; the test ticks **without** a new event, so only a requeued path can run |
| MINOR | EventId 985's new text blamed an exhausted busy retry, but the same event fires for a non-busy failure and a pass cancellation | the text names the row count and carries the exception; the docs row says why the cause is not in the message |
| MINOR | The ADR said 10 s worst case (three attempts × 5 s is 15 s) and claimed the unchanged path never takes the write lock (`TouchAsync` writes) | both corrected |
| MINOR | The ADR index row still said 6.0.3 after the renumber, and the changelog did not name PR #1032 | corrected |
| MINOR | Two fakes were more forgiving than production: a null stamp kept the old value, and invalidation cleared the whole project instead of the watch | both now mirror the real statement |
| MINOR | Two no-read tests relied on the filesystem's own write time, which a whole-second boundary would break | `StampSubSecond` sets one and asserts the filesystem kept it |

Rejected, with the reason recorded: the bot asked for a fingerprint re-read **after** the claim, calling the pre-claim
read stale. The pre-claim read decides only whether to *skip*; the replace's own in-transaction guard compares the hash
it is given against the stored one, so a racing writer cannot make it write a wrong hash. Re-reading after the claim
would move the same window, not close it.

Three mutations were run to prove the new tests fail without their fix: the exact-path clause, the skip-marked
exclusion, and the requeue. All three went red, then green again.

## Fourth pass: what the re-review's remaining findings changed, and what was declined

Applied: the unchanged path touches **conditionally** (`MemorySql.TouchWatchFileStamp`, the update applies only while
hash, size and write time still match, and it never writes a hash); the post-read skip stamps only the state of the
hash it compared (`MemorySql.StampWatchFileIfHash`); a failed claim release returns `ClaimLost` before *any* settled
outcome is reported; and a rename that loses its claim retries the destination alone, because deleting a source path
stops being idempotent the moment the user recreates that file. Proven by two real-SQL tests, three executor tests
and one pipeline test, each mutation-checked.

Declined, each with its reason:

- **A claim token, so an expired holder cannot delete its replacement's claim.** What a token buys is narrower than it
  looks. The pre-read claim only decides who may read; it no longer settles anything, because both settle paths are
  now guarded by the row itself (the touch and the stamp match on the hash and stamp the digest checked). Chunk
  pruning is not this claim's business either: a replace prunes inside its own transaction, under its own chunker
  claim, so one digest cannot delete another's chunks by releasing a digest claim. What is left is one duplicate read
  of one file, and a stamp that finds the row moved and gives the path back. A token column is a schema change this
  decision does not need for that.
- **Re-read the fingerprint after taking the claim** (offered three times, most recently for the post-read skip). The
  pre-claim read only decides whether to skip, and both settle paths now refuse to settle a row that moved: the
  unchanged path by matching hash, size and write time, the post-read skip by matching the hash it compared. A second
  read would move the window, not close it.
- **Bound each log-store attempt by the remaining pass deadline.** A synchronous `busy_timeout` wait cannot be
  interrupted by a cancellation token, and shortening it per attempt would mean a busy handler of our own. What is
  true, and now says so, is that the attempt count is the ceiling and the pass token ends the retry loop between
  attempts.
- **A synchronized test where specifically chunk two loses the lock.** Reaching that state needs a seam into the
  store's per-chunk transaction. The two-chunk test releases the lock while the batch is in flight, so it does not
  force the lock across the boundary; it asserts only that every row lands once, which holds however the retry lands.
  The changelog says exactly that now.
- **Keep a completed skip across a busy retry.** The skip-marked exclusion makes the retry re-read the file and
  re-derive the same skip, so `Settle` no longer clears it. The executor test pins the mechanism.
