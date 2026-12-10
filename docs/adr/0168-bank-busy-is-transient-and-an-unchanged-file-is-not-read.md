# ADR-0168: Bank-busy is transient, and an unchanged file is not read

Date: 2026-12-09

Status: Accepted for 6.0.4.

Amends: [0156](0156-error-logs-are-a-bounded-sink-with-a-trace-id.md) §(d) (a failed flush drops its rows);
[0121](0121-restart-catch-up-compares-each-file-with-its-own-fingerprint.md) (each file is compared with its own
fingerprint); [0161](0161-one-failing-file-is-set-aside-instead-of-stopping-the-watch.md) §2 (database and timeout
errors stop the watch).

## Context

One live server logged two drops in one burst. `WatchPipeline` reported `SQLITE_BUSY (5)` on the deletes of two files
that no longer existed, and `LogFlusher` dropped nine log rows because the snapshot `INSERT` lost the same write lock.
Both writes take milliseconds when they hold the lock, so another writer held it for the whole 5 s busy budget. The
same process was also at 600–800 % CPU with 3.4 TB of reads.

Three things made the contention permanent instead of momentary:

1. **The log sink retried nothing.** `GetOrCreateSnapshotAsync` and each chunk of `SaveBatchAsync` fail on the first
   busy error, and `LogFlusher` drops the drained batch. Its siblings already retry: `MetricsFlusher` and
   `LogRetentionService` both retry `SQLITE_BUSY`.
2. **The digest treated a lock as a fault.** `WatchPipeline.RunJobAsync` skipped set-aside for a `DbException` but
   still called `retryPolicy.RecordFailure`, and five such failures stop the watch. A busy digest also never stamps
   `last_change_ts`, so the watch looks unsynced and full-scans again later.
3. **Every digest read the whole file before asking whether the file had changed.** `DigestExistingFileAsync` reads
   the content, hashes it, and only then compares with the stored fingerprint. A spurious event therefore cost a full
   read and a full hash, a full scan cost the whole tree, and every process watching that tree paid it independently,
   because the cross-process claim runs after the read.

ADR-0156 §(d) forbids *re-queueing* rows into the pump, not retrying them inside the pass that drained them. ADR-0121
already accepts a per-file fingerprint (`updated_at`, size) as the catch-up rule; the digest was stricter than the
decision it implements.

## Decision

1. **The log sink retries the busy unit in the pass.** The retry unit is the snapshot insert and one chunk's own
   transaction: two attempts (one retry), 200 ms apart on the injected `TimeProvider`, bounded by the pass token, and
   a chunk that committed is never re-run. The real bound is the pass deadline, not the attempt count: one attempt
   already waits the 5 s busy timeout, so the pass token cuts the second wait. Rows are reported as dropped only when
   the attempts are exhausted, and a dropped row is still never re-queued (ADR-0156 §(d) stands).
2. **A busy digest is transient, not a fault.** `RunJobAsync` retries the digest in place — three attempts, with no
   extra sleep between them, because the attempt that lost the lock already spent the bank's 5 s busy timeout and
   that is the spacing — and when the attempts are exhausted it logs the existing digest failure and calls neither
   `TrySetAsideAsync` nor `RecordFailure`. The watch's state and the five-failure stop are untouched by a lock; every
   other database error and every timeout still reach them, as ADR-0161 §2 says. The file keeps its old fingerprint,
   so the next changed-files scan finds it still due. The cost is stated: an exhausted digest occupies its scheduler
   slot for about 15 s (three attempts, each its own 5 s busy timeout), which the per-project pool of four absorbs.
3. **The digest skips the content read only when the stamp proves the file unchanged**: the file's own write time and
   size are exactly the ones recorded with the fingerprint. That needs the file's write time stored beside the
   fingerprint (`watch_files.mtime`, added the same way the `size` column was), because `updated_at` is when the digest
   ran — a different clock, in whole seconds, and later than the file. It is stored in **ticks**, not seconds: a
   rewrite inside the second a digest ran must still fail the equality, or the skip would hide it. Equality is the
   rule, not "older than the stamp": an *inequality* rule would also skip a file whose write time moved backwards
   (restored from a backup, checked out by git) while its content changed, which is the failure the content hash exists
   to prevent. The skip refreshes the fingerprint exactly as the hash-skip path does, from the same single query that
   produced the stamp. A **full re-scan drops the recorded file state first**, for every file under the watch, so
   the re-scan reads them: the scan exists because a fingerprint may be wrong, and a metadata shortcut would keep a
   wrong one forever.
4. **The claim precedes the read, and is given back before the replace takes its own.** The digest takes the
   per-path watch-digest claim before it opens the file, then releases it as soon as the content is hashed and before
   it calls the replace — on every exit, including the skip paths and cancellation. A process that loses the claim
   reads nothing and reports no skip. `ReplaceCoreAsync`'s in-transaction claim stays the authoritative check and must
   stay free to take: holding the outer claim through the replace would make the replace lose its own claim and
   silently ingest nothing. The outer claim decides who pays for the read; it never decides whether a write is safe.

## Consequences

- A transient lock costs a short delay instead of a lost log row, a lost edit, or a stopped watch.
- An unchanged file costs one fingerprint query, one touch of its timestamp and **no file open**. The touch is still a
  write into `watch_files`, so it can wait on another writer; what it skips is the read, the hashing and the digest
  claim. A changed file takes two claims — one before the read, one inside the transaction — and the outer one is
  released first, so the inner claim is never blocked by the caller that just read the file.
- A file whose write time differs from the recorded one in either direction is read, because the rule is equality: a
  restored or checked-out file cannot prove itself unchanged. A write time that lands on a whole second proves nothing
  either — a coarse filesystem cannot separate two rewrites — so it is read as well.
- A replace that declines (another process won the in-transaction claim) writes no fingerprint, and the digest records
  no file state beside it: the old hash stays authoritative until a replace actually lands.
- A lost claim leaves the path scheduled: the dispatch loop has already dropped its pending entry, so the pipeline puts
  the event back and the next tick offers it again. Without that, the holder's completion second can move `updated_at`
  past the edit's write time and leave the newer content out of the mirror until the file changed once more.
- A file set aside by an earlier failure keeps a `skip:` fingerprint with a size and a write time of its own. Those
  rows are read, never skipped: the restart catch-up retries them on purpose.
- The unchanged path refreshes the timestamp **conditionally**: the update applies only while the row still holds the
  hash, size and write time the digest checked, and it never writes a hash. If the row moved, the path stays due — a
  digest that only read metadata must not settle a copy it never saw.
- A digest that read the content and found it unchanged stamps only the state of the hash it compared, so a row
  another process replaced meanwhile is left alone instead of being given one copy's hash beside another's write time.
- A claim that cannot be handed back ends the digest before it reports anything as settled, including a skip. Taking
  the replace anyway would lose to that same claim and report an ordinary success with nothing ingested; the stale
  window hands the path to the next digest instead.
- A rename that loses its claim retries the destination alone. Its source cleanup already ran, and deleting a path
  stops being idempotent the moment the user recreates that file: replaying the rename would drop the rows of a file
  that is back on disk.
- The retry budgets are bounded by the deadline they sit inside, not by their delay count: one extra attempt for a log
  chunk (the pass token cuts a second full busy wait), three attempts for a digest (about 15 s worst case in a
  four-slot pool).
- A digest retry does not move the injected clock, so a pipeline tick never depends on another actor advancing time;
  the wait it would have added is already inside the failed attempt.
- A skipped-because-lost claim records no `SkipReason`, so `watch status` shows no fault for the file. It is transient
  contention, not a property of the file.
- Not addressed here: the 2-hour VACUUM and the `wal_checkpoint(TRUNCATE)` that create the exclusive windows in the
  first place. Those need their own decision.
