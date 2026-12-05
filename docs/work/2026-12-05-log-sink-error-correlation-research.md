# Research record — error-log sink, correlation, and the metrics buffer default

Date: 2026-12-05 · Task: `air-log-sink-error-correlation` · Loop: high

Everything below was read from this worktree at `521a077a` or measured on the live bank
(`~/.ai-raccoon/memory.db`) unless marked HYPOTHESIS. Grades follow
`evidence-first-research`: MEASURED, READ, INFERRED, HYPOTHESIS.

## 1. Objective (owner's stated goal)

Collect data that tells us **what fails and why**. Concretely:

1. Metrics buffer default `1000 → 100_000`.
2. Quiet-mode file log defaults to `Warning` and above; a config option changes the level.
3. Every error log — exception plus full stack trace — is stored in the bank with the
   **app version** that emitted it and a **settings snapshot** (snapshot taken on each settings change).
4. A sink for logs over channels.
5. Metrics and logs are **correlatable**.
6. A CLI command dumps logs (optionally cleans up), correlated with metrics and settings.
7. A live append-only table, and an aggregated table fed by retention rules like `metrics`.

## 2. Constraints already fixed by the owner

- Start a bounded channel sink; never block a producer (ADR-0091 is the house rule).
- Settings snapshot on each settings change (owner's words) — but see F9: there is no single
  funnel to hook, so the snapshot must be derived at write time.
- Live table + aggregate table; retention mirrors `MetricsRetentionJob`.
- Correlation by trace id is the chosen join key (owner accepted recommendation (e)).

## 3. Findings

**F1 — the buffer default and its ceiling.** `MetricsConfigKeys.DefaultBufferCapacity = 1000`
(`src/AiRaccoon.Core/Memory/MetricsConfigKeys.cs:10`). `MaxBufferCapacity = 1_000_000`
(`:12-13`) is used twice: as the CLI's write-time ceiling and as the **fixed channel ceiling**
passed to `EventPump` (`src/AiRaccoon.Infrastructure/Metrics/MeasurementBuffer.cs:16-18`,
`PumpTopic.Ceiling`). Raising the default to 100_000 stays inside both. **READ**

**F2 — the flush writes row by row.** `SqliteMetricsStore.SaveBatchAsync` opens a transaction and
issues one `INSERT` per measurement in a `foreach`
(`src/AiRaccoon.Infrastructure/Metrics/SqliteMetricsStore.cs:62-76`). At a 100_000-row buffer a
worst-case flush is 100_000 round-trips inside one write transaction — minutes of holding the
write lock. **READ** → the buffer bump is incomplete without a multi-row insert or a bounded
flush chunk; otherwise the change trades dropped measurements for a stalled flusher and a
convoyed writer.

**F3 — retention and drop accounting already exist.** `MetricsRetentionJob` deletes
`metrics WHERE recorded_at < cutoff` (`src/AiRaccoon.Infrastructure/Maintenance/MaintenanceJobs.cs:139-170`),
default 28 days (`MetricsConfigKeys.cs:20-23`), registered in the job list
(`src/AiRaccoon/Setup/AppRegistrations.cs:178-202`). Drop count is a self-metric row
(`MetricsFlusher.RecordSelfMetricsAsync`). **READ**

**F4 — drops are real on this installation.** `metrics.dropped` sums to 25,092 over 3,772 flush
rows, worst single flush 612 dropped, all inside 2026-11-12 02:05–04:00. `metrics.flush.batch_size`
reached its 1000 ceiling. No `metrics.*` setting rows exist, so all knobs are default. **MEASURED**
(SQL against the live bank) — this is the defect the 100_000 default exists to remove.

**F5 — logging is configured in two places, both level-less.** `HostLogging.Configure` chooses
file or console; `PreHostLogging.CreateLogger` builds a logger before DI exists
(`src/AiRaccoon/Setup/Logging/PreHostLogging.cs`), used by OTLP export, `ServeRunner` and
`ObservabilityRunner`. `QuietLogging.Configure` clears providers, sets the minimum to `Trace`
and adds the file provider (`src/AiRaccoon/Setup/Logging/QuietLogging.cs:17-27`). No option
carries a level today. **READ**

**F6 — the pump is the right sink primitive.** `EventPump<T>` is a bounded channel with a
runtime-mutable soft cap, `TryWrite`-based enqueue, a monotonic drop counter, and a
never-block contract (`src/AiRaccoon.Core/EventPump/EventPump.cs:42-64`, ADR-0091).
`MeasurementBuffer` is a 26-line adapter over it. **READ** → a log sink reuses this exactly;
no new concurrency mechanism is needed.

**F7 — `Activity.Current` is null in production today.** `ToolCallMetrics` constructs an
`ActivitySource` (`src/AiRaccoon/Observability/ToolCallMetrics.cs:22`) and `ToolExecutionActivity`
calls `StartActivity` (`src/AiRaccoon/Observability/ToolExecutionActivity.cs:63`), but a grep of
`src/` for `ActivityListener`, `HasListeners` and `AddActivityListener` returns **zero** matches.
.NET returns `null` from `ActivitySource.StartActivity` when no listener samples the source, so
`Activity.Current?.TraceId` is null unless an OTLP exporter happens to be attached. **READ +
INFERRED** (the inference is .NET's documented `StartActivity` contract, not a measurement).
→ CONSEQUENCE: trace correlation needs either (a) an always-on `ActivityListener` registered at
startup that samples `AiRaccoon.MemoryTools` (`ActivitySamplingResult.AllDataAndRecorded`), or
(b) a correlation id the tool-call boundary mints itself. (a) is smaller and keeps the existing
span code untouched. This must be proven red-then-green by a test, not assumed.

**F8 — metrics carry no success/failure.** The save-time tag allowlist is exactly `{"phase"}`
(`SqliteMetricsStore.cs:36`); all 151,882 live rows have empty `tags`. Success/error exists only
on the Meter (`ToolCallMetrics.cs:65-83`, `result` + `error.type`). **MEASURED + READ** → a log
row is the only durable record of a failure today, which is the whole point of this task.

**F9 — settings writes have no single funnel.** `SqliteSettingsStore.SetSettingAsync` is one path
(`src/AiRaccoon.Infrastructure/Sqlite/SqliteSettingsStore.cs:16-26`), but `MemorySql.UpsertSetting`
is executed directly by at least five other call sites: `CodeEmbedder.cs:117,120`,
`EntryEmbedder.cs:105`, `ChunkBudgetReconciler.cs:268,328`, `SqliteCodeEngineStore.cs:60-66`.
A hook on the store would miss all of them, and a hook on the CLI would miss the server's own
writes. **MEASURED** (grep) → "snapshot on each settings change" must be satisfied by a
**write-once snapshot derived at log-write time**: serialise the current settings, hash them,
and insert the snapshot only when that hash is absent. Same guarantee (every distinct settings
state that ever produced a log row is stored, exactly once), no hook, no trigger, no changed
call sites. A SQLite trigger cannot do it: SQLite has no SHA-256.

**F10 — settings hold secrets.** `sync.accessKey`, `sync.secretKey` and `sync.connectionString`
are settings rows (`src/AiRaccoon.Infrastructure/Sync/SyncSettingsKeys.cs:15-24`), and
`SyncService` deletes the settings table from every pushed snapshot for exactly that reason
(`src/AiRaccoon.Infrastructure/Sync/SyncService.cs:701,715`). **READ** → a stored snapshot inside
the bank adds no new exposure (the bank already holds those rows), but the **CLI dump must
redact** keys matching the secret list before printing.

**F11 — telemetry never syncs, and the mechanism is a DROP list.** ADR-0098; the push snapshot
runs `DROP TABLE IF EXISTS search_quality` and `DROP TABLE IF EXISTS metrics`
(`SyncService.cs:740-750`). **READ** → the new tables must be added to that list, or logs and
snapshots will be uploaded to cloud storage.

**F12 — version and commit are available without git.** `BuildStamp.Parse` splits
`version+sha` out of `AssemblyInformationalVersion` and reads the commit timestamp from the
assembly's `CommitTimestamp` metadata (`src/AiRaccoon.Core/Observability/BuildStamp.cs:1-42`).
`ServerInfo.BinaryVersion` is the string the Meter and ActivitySource already report. **READ**

**F13 — schema ladder reaches v25.** `MemorySchema.CurrentVersion = 24`
(`src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:107`), with a hard refusal for a bank
stamped newer (`:743-747`). **READ**

**F14 — `doctor` diffs the real schema against a freshly-created reference bank**, table by
table and column by column (`src/AiRaccoon.Infrastructure/Sqlite/SchemaDoctor.cs:88-168`).
**READ** → new tables automatically fall under `doctor`; the `Ddl` block and the ladder step
must therefore produce byte-identical shapes, and a legacy bank migrated to v25 must show none
of the "unexpected column" findings.

**F15 — the changelog and ADR conventions.** One changelog file per release, `{version}-{slug}.md`,
added in the PR that bumps `VERSION` (`docs/changelog/README.md`). ADRs are numbered; the
highest on disk is `0155`, so the next is **0156**. **READ**

**F16 — the live bank's shape and scale.** 1.14 GB, `metrics` 151,882 rows, `search_quality`
19,588, `maintenance_jobs` 16, `watches` 16, `watch_files` 12,342, `sync_meta` 0.
**MEASURED**

## 4. Hypotheses that must be proven before they are relied on

- **H1** — that registering one always-on `ActivityListener` at startup makes
  `Activity.Current.TraceId` non-empty inside a tool call, with no measurable cost when no
  exporter is configured. Proof: a test that fails with the listener absent.
- **H2** — that a multi-row `INSERT ... VALUES (...),(...)` batch of 100_000 rows is faster than
  100_000 single inserts by enough to matter on this bank. Proof: a timed comparison, or a
  smaller measured batch extrapolated (see `measure-when-it-pays`). If unmeasured, the plan must
  still bound the flush chunk size.
- **H3** — that `ai-raccoon logs dump` reading the bank read-only (doctor's
  `OpenSnapshotReadOnly` precedent, `AppRegistrations.cs`) is possible while a server holds the
  bank open in WAL mode. Doctor already does this, so this is expected to hold.

## 5. Design options considered

| Decision | Options | Recommendation |
|---|---|---|
| Log minimum level source | (a) CLI flag + env var, resolved before the host; (b) bank settings row read after startup; (c) both | **(a) as the base, (b) as the in-host override.** (b) alone cannot work: `PreHostLogging` runs before any bank read, so the first lines of a session would ignore it. |
| Correlation key | (a) `Activity.TraceId` with an always-on listener; (b) a minted id per tool call; (c) `correlation_id` only | **(a)**, with (b) as the fallback if H1 fails. `correlation_id` is per-query and cannot join writes, background jobs or CLI runs. |
| Settings snapshot hook | (a) hook every settings writer; (b) SQLite trigger; (c) write-once snapshot derived at log-flush time | **(c)** — see F9. Simplest, complete, and no call site changes. |
| Flush batching | (a) leave row-by-row; (b) multi-row insert; (c) cap the flush chunk and keep row inserts | **(b) plus (c)** — see F2. |
| Dump vs prune in one verb | (a) one verb with `--clean`; (b) two verbs | **(b)**: `logs dump` is read-only; `logs prune` writes. Read-only tools must not carry a delete flag. |
| Where the sink writes | (a) through `IMetricsStore`-style store interface; (b) a new `ILogStore` | **(b)**, mirroring `IMetricsStore`/`SqliteMetricsStore`. |

## 6. What this record does NOT settle

- Whether the aggregated table should keep counts only, or counts plus the last stack trace text.
- Whether info-level log rows (no exception) belong in the bank at all, given volume.
- The exact retention defaults for the log tables (the metrics default is 28 days).
- Whether the log sink should also write to the console in quiet mode (owner said file-only).

These are plan-time decisions for the architect, and the owner can veto any of them.
