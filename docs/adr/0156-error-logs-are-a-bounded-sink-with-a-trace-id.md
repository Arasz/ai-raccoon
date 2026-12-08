# ADR-0156: Error logs are a bounded sink with a trace id, a settings snapshot and a roll-up

Date: 2026-12-05

Status: Accepted for 2.11.0.

## Context

AiRaccoon records what it did — `metrics` holds a measurement per tool call, per search phase and
per background job — but it records nothing about what **failed**. `metrics` carries no
success/failure signal at all: the save-time tag allowlist is exactly `{"phase"}`
(`src/AiRaccoon.Infrastructure/Metrics/SqliteMetricsStore.cs:36`) and all 151,882 rows measured on the
live bank have empty `tags` (research F8). A failure survives only on the OTel Meter
(`result`/`error.type`, `src/AiRaccoon/Observability/ToolCallMetrics.cs:65-83`), which needs a
collector that is not running, or in `quiet.log`, which never rotates and is not queryable.

Three defects made this the wrong moment to leave it alone.

1. **The measurement buffer drops.** `metrics.dropped` sums to 25,092 on the live bank, worst single
   flush 612, all inside 2026-11-12 02:05–04:00, against the 1,000 default
   (`src/AiRaccoon.Core/Memory/MetricsConfigKeys.cs:10`, research F4). Those two hours of diagnostic
   data are gone.
2. **A 100,000-row buffer cannot be flushed by the current writer.** `SaveBatchAsync` issues one
   INSERT per measurement inside a single transaction
   (`SqliteMetricsStore.cs:62-76`), so raising the default alone would replace dropped rows with a
   writer holding the lock for minutes (research F2).
3. **A log sink and a metrics table that cannot be joined are two half-answers.** The owner's question
   is "what failed and why"; that needs the failing call's timing and the log line that explains it,
   on one key.

## Decision

### (a) The flush is chunked, and the retry unit is the chunk

`SaveBatchAsync` chunks at **500 rows** per statement and one transaction per chunk; `metrics`
carries 11 bound parameters per row after `trace_id`, so a statement binds 5,500 — below SQLite's
32,766 `SQLITE_MAX_VARIABLE_NUMBER` on the pinned build. 100,000 rows therefore issue 200 statements.
The criterion is statement count, not wall clock, because a wall-clock bound measures the machine.

The retry unit is the **chunk**, never the batch. `MetricsFlusher` retries `SaveBatchAsync(batch)`
whole, up to `MaxSaveAttempts` (`src/AiRaccoon.Infrastructure/Metrics/MetricsFlusher.cs:135-157`), and
`metrics` has no unique key: a BUSY raised in chunk 150 of 200 would re-insert chunks 0-149 and
duplicate every one of them. Either the store retries inside itself, or it reports its committed
prefix and the flusher retries only the remainder (research F2).

`DefaultBufferCapacity` becomes 100,000 and `MaxBufferCapacity` stays 1,000,000 — it is both the CLI
ceiling and the `EventPump` channel's fixed ceiling
(`src/AiRaccoon.Infrastructure/Metrics/MeasurementBuffer.cs:16-18`), so 100,000 must stay inside both
(research F1).

### (b) Three tables: a live log, a roll-up, and a settings snapshot

`log_entries` is append-only: `recorded_at`, `level` (`CHECK` on Warning/Error/Critical), `event_id`,
`category`, `message`, `exception_type`, `exception_text` (the full `Exception.ToString()` — message,
inner exceptions, every stack frame), `project_id`, `trace_id`, `span_id`, `app_version`,
`snapshot_id`; indexed on `recorded_at`, `trace_id`, and `(level, recorded_at)`.

`log_aggregates` holds one row per (hour bucket × level × category × event_id × exception_type) with
`count`, `first_seen_at`, `last_seen_at`, `app_version` and `sample_trace_id`. It deliberately holds
**no stack text**: the aggregate must stay bounded after the live row it summarises is gone.
`event_id` and `exception_type` carry `0`/`''` sentinels so the uniqueness rule is a plain table
constraint, not an expression index.

`log_settings_snapshots` holds `hash`, `captured_at` and `body`. It is the "settings in force" half of
the question, and the body holds no plaintext secret — see (g).

### (c) Warning and above only, bounded twice

`Information` is unrepresentable: the column's `CHECK` refuses it and the provider's `IsEnabled`
returns false below `Warning`. Two bounds, because one does not bound anything: the pump caps at
**2,048** entries (ceiling 16,384), and the live table carries a hard row ceiling enforced at
admission and by the reaper. A log entry costs 2-6 KB, fifty times a measurement, so a volume bound
that would be generous for metrics is not one here.

### (d) One writer, and it cannot take the process down

`LogFlusher` is the only component that writes log rows. It **does not drain while the store is
unavailable** — draining a failing pass consumes the entries and loses them, and the startup failures
are the interesting ones. A pass is bounded by a row cap (2,000) and a deadline (8 s), because 200
chunk transactions each waiting up to the 5 s busy timeout is 1,000 s of worst case, thirty-three
times the flush interval (research F2). Every store failure is caught and never re-queued: a
re-queue into a full pump is how a sink becomes a leak.

The failure count must not be written **through** the failing store. It goes to stderr and into the
measurement buffer, and a `metrics.abandoned` self-metric lands on the next successful pass, so rows
drained and not written are never silent. `StopAsync` does one time-bounded final flush, repeating its row-capped pass while the buffer shrinks, and counts what it
abandoned. The flusher takes `IOperationTelemetry` and calls `NoteWork()` only on a pass that drained
rows.

### (e) `trace_id` is a column with its own shape gate

`metrics.trace_id` and `log_entries.trace_id` share one key, `Activity.Current.TraceId.ToHexString()`,
stamped at **record** time by `MetricsRecorder.Record` — not at save time, because the tool activity is
disposed when an exception propagates and anything reading it later sees the ambient parent or null.
`trace_id` is a first-class column, never a `Tags` key: the allowlist stays `{"phase"}`, so the new
column is not a back door, and it carries its own fail-closed gate (null, or exactly 32 lowercase hex;
anything else is rejected like query text) in `CarriesQueryText` (research F8).

`ActivitySource.StartActivity` returns null when nothing samples the source, and a grep of `src/` for
`ActivityListener` finds nothing (research F7). A single always-on `ActivityListener` on
`AiRaccoon.MemoryToolsScope` returning `AllDataAndRecorded` makes `Activity.Current` non-null wherever
the source exists. A null trace id stays legal — a log emitted with no ambient activity is a real
case, not an error — and a test asserts exactly that, so the correlation is never vacuous.

### (f) Roll up, then delete, in one transaction; the order is asserted

The reaper runs `INSERT ... SELECT ... ON CONFLICT DO UPDATE SET count = count + excluded.count`
followed by `DELETE` on the same predicate, both inside one transaction. A crash between them rolls
both back, so a row is never deleted before it is rolled up and a retry never double-counts. Because a
transaction makes "both untouched" true for any statement order, the test asserts the order as well.
Live window 14 days, aggregate window 365. The live table carries both a window and a row ceiling;
the aggregate table carries **only the window** — no row cap — because a roll-up row is small and
bounded by the distinct (level, category, event id, exception type) combinations the window holds.

The roll-up must satisfy `app_version NOT NULL`, so the `SELECT` carries `MAX(app_version)` under its
`GROUP BY` and the conflict clause sets `app_version = excluded.app_version`. A `SELECT` that omits it
fails on the first pass — the schema and the roll-up are one decision, not two.

### (g) The settings snapshot is write-once and derived at flush time

There is no settings funnel to hook. `SqliteSettingsStore.SetSettingAsync` is one path
(`src/AiRaccoon.Infrastructure/Sqlite/SqliteSettingsStore.cs:16-26`), but `MemorySql.UpsertSetting` is
executed directly by at least five more call sites (`CodeEmbedder.cs:117,120`, `EntryEmbedder.cs:105`,
`ChunkBudgetReconciler.cs:268,328`, `SqliteCodeEngineStore.cs:60-66`), and the server writes settings
without the CLI (research F9). A SQLite trigger cannot do it either: SQLite has no SHA-256.

So the snapshot is derived where it is used: on a flush, serialise the current settings ordered by
key, hash them in C#, and insert the row only when that hash is absent — `INSERT ... ON CONFLICT(hash)
DO NOTHING`, then a `SELECT` for the id, never `last_insert_rowid()`, which is stale on the conflict
path. The guarantee is the same one the owner asked for: every distinct settings state that ever
produced a log row is stored, exactly once.

Secret-valued rows are stored as the key plus a hash of the value, never plaintext, so the snapshot is
not a second secret store inside the bank's WAL and backups (research F10).

### (h) Redaction is by key and by value

`logs dump` redacts every key whose name is a secret, from one list that `DoctorCommands` also reads —
and that list includes `embedding.apiKey`, which ends in neither `accessKey` nor `secretKey`
(`src/AiRaccoon.Infrastructure/Embedding/EmbeddingSettingsKeys.cs:24`). Key-name redaction alone is not
enough: a connection string can appear inside a `SqliteException` message or an arbitrary log message,
so a secret **value** is scrubbed from `message` and `exception_text` before insert and before print.
The bank already holds those secrets in `settings`, so storing the snapshot adds no new exposure — but
printing them to a terminal does.

## Consequences

- A failure is queryable, correlated and versioned: `log_entries.trace_id` joins `metrics.trace_id`,
  `app_version` says which binary emitted it, `snapshot_id` says what was configured.
- `ai-raccoon logs dump` reads the bank read-only (the `doctor` precedent) and `logs prune` writes;
  the read-only verb prints no secret and stamps no schema version.
- Upgrading to schema v25 is a **one-way door**: a 2.10.x binary refuses a bank stamped newer
  (`src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:825-829`). The changelog entry says so and says
  to back up `memory.db` first; `logs dump` on an unmigrated bank names the remedy instead of throwing
  a raw `no such table`.
- The three log tables join `SyncService.MachineLocalTables`, the one list the push snapshot reads
  (ADR-0098), so logs and settings snapshots never leave the machine (research F11).
- `doctor` compares the real schema against a freshly-created reference bank (research F14), so the
  unconditional Ddl block and the v25 ladder rung must produce identical `sqlite_master` SQL — the
  ladder test compares SQL, indexes and `user_version`, not `pragma_table_info` alone.
- The quiet-mode file log now defaults to `Warning`; the pre-host resolution is `--log-level`, then
  `AIRACCOON_LOG_LEVEL`, then `Warning`. `PreHostLogging` runs before any bank read, so its level can
  never come from the settings table; the bank sink's own level is `logs.minimum-level.global`, read
  once per flush pass. The two are independent by design.
- This task claims the EventId block starting at **975**; every new `[LoggerMessage]` takes one id
  from it, and `docs/reference/logging-event-ids.md` records the block.

## Alternatives considered

**Hook every settings writer.** Rejected on evidence: six write paths including five direct
`MemorySql.UpsertSetting` call sites, and a seventh added by any future feature silently stops
producing snapshots (F9). A guard test could pin the list, but the write-once derivation needs no list
at all.

**A SQLite trigger on the settings table.** Rejected: the snapshot's identity is a hash of the whole
configuration, and SQLite has no SHA-256. A trigger could only key on rowid or a timestamp, which
either duplicates a snapshot on every write or cannot deduplicate without a schema-wide read per write.

**Store the snapshot verbatim.** Rejected: it replicates `sync.secretKey` and `embedding.apiKey` into
every WAL frame and every `VACUUM INTO` backup (F10).

**A correlation table where logs reference metric ids.** Rejected: it needs a write per metric row on
the hot path, and it cannot join a background job's log line to anything, because background passes
record metrics under no query identity at all. A trace id costs one column and covers both.

**Correlate on `correlation_id` alone.** Rejected: it is per-query, minted by the query path, so it
cannot join a write, a watch pass or a CLI run — the events most likely to fail.

**Keep one transaction for the whole 100,000-row batch.** Rejected: it holds the write lock for the
whole flush, and every existing writer contends with it (F2).

**Put `Information` in the bank too.** Rejected: the live installation's `quiet.log` holds 760 lines
over seven weeks, but a failure storm is not bounded by the steady rate, and the question is "what
failed", which `Warning` and above answers.

**A `--clean` flag on `logs dump`.** Rejected: a read-only verb that deletes is a trap. `logs prune` is
its own verb and reuses the retention service rather than reimplementing the roll-up.

## Amendment — 2026-12-05: the quiet-mode "every level" ruling

The 2026-08-09 ruling recorded in `QuietLogging`'s doc comment — "every level goes to one file" — is
amended here, and the test that pinned it (`tests/AiRaccoon.Tests/Integration/Setup/QuietLoggingTests.cs:93`)
changes with it. The file keeps one destination and one format; its default floor becomes `Warning`,
and `--log-level` / `AIRACCOON_LOG_LEVEL` lowers it on request. This is the same ruling with its
volume defect removed, not a reversal.

## Amendment 2026-12-05: how the rulings are enforced

- (c) The bank provider has its own filter rule at `Warning`, so `--log-level` cannot narrow the sink.
- (d) The metrics and log flushers are registered first, so they stop last and drain what other
  services log while stopping. A pump-cap refusal is recorded in `logs.dropped` on the next pass.
- (f) Admission sheds through the same roll-up-then-delete operation as the reaper.

## Amendment — 2026-12-08: the console's floor is Warning too

The 2026-12-05 amendment set the quiet-mode file's floor to `Warning` and left the console on the
host's own default, `Information`. That default printed four `System.Net.Http.HttpClient` lines per
relayed request (two handler stages, start and end) on the terminal the operator reads warnings on.
The console's floor is now the same resolution as the file's — `--log-level`, then
`AIRACCOON_LOG_LEVEL`, then `Warning` — applied to the two long-lived consoles: the `serve`
host (`HostLogging`) and the bare launch's proxy (`AppRunner.ConfigureCliLogging`, opted in by
`RunProxy`). One-shot CLI commands keep the host default — corrected in 6.0.0, after 5.0.3's
first cut hid a settings command's disclosure that its shared backend keeps running. The floor is a rule on
the console provider, not a global minimum, so providers with their own levels (the bank sink,
`EventSource`, a test's provider) keep them. `--log-level information` still gives the old console
behaviour back.

The bank sink is unaffected and is not changed by this amendment: its provider rule
(`AddFilter<BankLogLoggerProvider>(null, Warning)`) is more specific than the global minimum, so it
outranks the floor in both directions, and `BankLogLogger.IsEnabled` clamps to `Warning` on its own.
`logs.minimum-level.global` remains the sink's only level.

## Amendment — 2026-12-08: a disclosure is not a log record

The console floor hid a line the operator was owed. A one-shot `settings` command acquires a
shared backend that keeps running after the command exits, and says so on stderr, naming the port
that holds it and the `serve --restart` command that stops it. That disclosure was written through
`ILogger` at `Information`, so 5.0.3's unscoped floor silenced it along with the relay noise it was
aimed at; scoping the floor in 6.0.0 brought the line back, but it still existed only at a level an
operator could turn off.

A disclosure is not a log record. It is the command's word about what it did, or left running, and
it is owed to the operator whatever level is configured. Such lines now go through
`IDisclosureSink` straight to the console's error stream — the stream every `ai-raccoon:` line
already uses — and never through the logging pipeline, so no console floor, `--log-level`, or
quiet-mode file floor can hide them. `--quiet` is the exception, and it is a mode rather than a
level: it asks for a silent stderr, which the reference names as a promise for the verbs built for
scripts, so the composition passes `NullDisclosureSink` there and writes nothing.
`CliSettingsBackend`'s event 687 retires with this, and the id is not reused.

The floor itself is unchanged for genuine log records, which is what it was introduced for: the
`System.Net.Http.HttpClient` relay lines still stay quiet at `Warning`.
