# Read back the bank's error log

Ask the bank what failed, with the stack, the settings and the timings of the call that failed —
no log file to tail, no collector required.

---

## What this is, and what it is not

AiRaccoon records how long a call took in `metrics`, and **nothing about whether it failed** there:
the save-time tag allowlist is exactly `{"phase"}`, so a failure never reached the bank and survived
only in `quiet.log`, which never rotates and cannot be queried. Since 2.11.0 the bank keeps the log
itself — Warning and above, with the exception and the settings in force — and joins it to `metrics`
on one key, `trace_id`. That join is the whole point: one key answers "what failed and why".

This page covers the three tables, the two CLI verbs, the bounds, and what a reader sees when a
secret is involved. It does not describe the console log or `quiet.log`; those are unchanged. The
decisions behind the design are in
[ADR-0156](../adr/0156-error-logs-are-a-bounded-sink-with-a-trace-id.md).

## The three tables (schema v25)

| Table | Holds | Bounded by |
|---|---|---|
| `log_entries` | One row per Warning/Error/Critical line: `level`, `event_id`, `category`, `message`, the full `exception_text` (message, inner exceptions, every stack frame), `project_id`, `trace_id`, `span_id`, the `app_version` that emitted it and `snapshot_id` | A **14-day** live window and a hard row ceiling, `logs.max-rows.global` (default **50,000**), enforced at admission and again by the reaper; both count a row into `log_aggregates` before they delete it |
| `log_aggregates` | The roll-up: one row per hour bucket × level × category × event id × exception type, with `count`, `first_seen_at`, `last_seen_at`, `app_version` and a sample trace id. **No stack text** — the aggregate has to stay bounded after the live row it summarises is gone | A **365-day** aggregate window, and **no row cap**: unlike `log_entries`, this table has no row ceiling at all — its only bound is the window, so a storm of distinct categories inside 365 days grows it |
| `log_settings_snapshots` | The settings in force when those rows were written, written once per distinct configuration: `hash`, `captured_at`, `body` | Nothing: no retention pass deletes a snapshot, so the `snapshot_id` a log row names always resolves |

All three tables are machine-local: they join `SyncService.MachineLocalTables`, the one list the
push snapshot reads ([ADR-0098](../adr/0098-telemetry-never-syncs.md)), so logs and settings
snapshots never leave the machine.

`Information` is unrepresentable. The `level` column's `CHECK` refuses it and the provider's
`IsEnabled` is false below the floor, so a lower-level line cannot arrive even if a future setting
asks for one.

`app_version` is on both the live row and the aggregate: a failure that started after an upgrade is
told apart from one that was always there.

### The live floor, and the buffer in front of it

The sink's floor is `logs.minimum-level.global`, default **`Warning`**, read once per flush pass —
so lowering it takes effect on the next pass, with no restart. It is independent of the quiet-mode
file log's level: that one is fixed before the host starts (see
[Configure and run the AiRaccoon server](configure-ai-raccoon-server.md)).

`--log-level` sets the level of the console or quiet file only; it does not change what reaches the
bank.

Entries queue in a capped buffer (default **2,048**, ceiling **16,384**, key
`logs.buffer-capacity.global`) and `LogFlusher` drains it every 30 s (`logs.flush-interval-seconds.global`),
at most 2,000 rows and 8 seconds per pass. The writer never drains while the store is unavailable,
and never re-queues a failed batch. What it loses is counted: `logs.dropped` (best-effort, a full measurement buffer can refuse it) and
`metrics.abandoned` in the measurement buffer, plus one line on stderr.

## `logs dump`

Read-only, always: it opens the bank read-only, never runs a migration, and stamps no schema
version. On a bank whose stored version is below v25 it names the remedy instead of a raw
`no such table` (exit 34) — the version, not the presence of `log_entries`, because a degraded open
can create the tables and still skip the v25 rung.

```bash
ai-raccoon logs dump                                  # the last 100 entries
ai-raccoon logs dump --since 24h                      # a window back from now
ai-raccoon logs dump --level Error --limit 500         # one level, more rows
ai-raccoon logs dump --trace-id 4bf92f3577b34da6a3ce929d0e0e4736   # one failing call
ai-raccoon logs dump --project-id acme --until 2026-12-05T12:00:00Z
```

| Flag | Takes | Default |
|---|---|---|
| `--since` | A span back from now (`30m`, `24h`, `7d`) or an instant (`2026-12-05T12:00:00Z`, `2026-12-05`) | no lower bound |
| `--until` | The same two forms | no upper bound |
| `--level` | `Warning`, `Error` or `Critical` | every level stored (Warning and above) |
| `--project-id` | The project id the bank stores the call under. The filter folds GUID spellings and bank aliases, then matches any member that is the canonical id or one of its aliases, so rows written before an alias existed are found too. Lines logged outside a tool call have none | every project |
| `--trace-id` | 32 lowercase hex characters | every trace |
| `--limit` | 1 to 10,000 | 100 |

Log rows store folded project IDs as a JSON array. A comma inside one ID stays part of that ID, whether a call names one project or several.

`--limit` bounds **entries**, not the metric rows they name. Per trace, at most 200 `metrics` rows
print, and one line names the rest — a dense trace cannot make a diagnostic verb walk most of the
metrics table, and a silent cut never reads as a quiet trace.

A `--since` later than `--until` is refused (exit 10, naming both bounds) rather than answered with
`no log entries matched`: an impossible window matches no row whatever the bank holds, so "no
entries" would report a quiet bank and hide the swapped bounds.

Each entry prints as a header, then its message, then its exception:

```
2026-12-05T09:14:02Z Error event=444 SqliteMemoryStore app=2.11.0 snapshot=3 trace=4bf92f3577b34da6a3ce929d0e0e4736 span=00f067aa0ba902b7
  message: memory row abandoned after 5 embed attempts
  exception: System.InvalidOperationException: the model returned no vector
    at AiRaccoon.Infrastructure.Embedding.EntryEmbedder...
  metrics with this trace:
    2026-12-05T09:13:59Z write.replace.held_ms (histogram) 42.1 ms
    ... 3 more rows omitted (cap 200 per trace)
settings snapshots:
  snapshot 3 captured 2026-12-05T09:00:11Z: {"embedding.engine":"local", ...}
```

## `logs prune`

```bash
ai-raccoon logs prune
```

Rolls the live rows past the window (and the oldest rows past the ceiling) into `log_aggregates`,
deletes them, and prunes expired aggregates — one transaction, so a crash rolls both statements
back and a retry never double-counts. It calls the same `LogRetentionService` the server's reaper
runs on every maintenance pass, so the CLI and the server cannot disagree about the rule. It prints
the live rows deleted, the aggregate rows written, the expired aggregates pruned and the ceiling in
force.

`prune` is a separate verb rather than a `--clean` flag on `dump`: a read-only verb that deletes is
a trap. It is the second CLI command that writes the bank directly
([ADR-0075](../adr/0075-only-the-server-writes-to-the-bank.md) amendment).

## What a settings snapshot is

The "and why" half is often configuration, so every flush stores the settings state that produced
its rows. There is no settings funnel to hook — six code paths write settings rows — so the snapshot
is derived where it is used: on a flush, the settings are serialised ordered by key, hashed, and the
row is inserted only when that hash is absent. The guarantee is what matters: **every distinct
settings state that ever produced a log row is stored, exactly once.** A log entry names its
snapshot with `snapshot_id`, and `logs dump` prints each named snapshot once, after the entries.

## What is redacted

Two mechanisms, because one is not enough.

**By key** — the snapshot body stores every non-secret row verbatim, and every secret-valued row as
`sha256:<hash of the value>`, never plaintext. The key list is one constant,
`SecretSettingsKeys.All`, which `doctor` reads too, so the two cannot drift apart:

| Key |
|---|
| `embedding.apiKey` |
| `sync.accessKey` |
| `sync.secretKey` |
| `sync.connectionString` |

`embedding.apiKey` is why suffix matching is not enough: it ends in neither `accessKey` nor
`secretKey`, so a name-suffix rule would have printed it.

**By value** — a connection string can appear inside a `SqliteException` message or in any log
message, so every secret **value** is also scrubbed from `message` and `exception_text` before
insert, and again from the message, the stack and a snapshot body before print (a body written by an
earlier build may hold plaintext). The replacement is one marker, `[redacted]`. Values are matched
longest first, so a short secret cannot cut a longer one in half.

The bank already holds those secrets in `settings`, so storing the snapshot adds no new exposure to
the file — but printing them to a terminal would, which is why the print path scrubs independently
of the write path.

### The guarantee, said precisely

It is a **value match against the settings table as it stands** — on the write path at save time, on
the print path at print time. Precisely: *the string that is a secret setting's value at that moment
does not appear in `message`, `exception_text` or a snapshot body.* That is the whole guarantee, and
it is weaker than "a secret is never printed":

- **Rotation is not retroactive.** A value rotated out of `settings` is no longer a settings row, so
  a row that still holds the old value is not matched — the old secret prints.
- **A key that did not exist is not matched.** A row written before a secret key was configured can
  carry the value only if it arrived some other way (a message, an exception text); it is scrubbed
  only if the same string is a settings row at write or print time. A value that never was a
  settings row is never matched.
- **There is no minimum-length guard.** Every non-blank secret value is matched verbatim and in
  full, longest first. A one-character value therefore rewrites every occurrence of that character
  in the text it is matched against: the dump becomes unreadable rather than secret-free. The real
  values are API keys and connection strings, but the guard is a known gap — the guarantee above
  says nothing about values too short to match safely.

So redaction is a defence against the accident the sink exists for — a connection string inside a
`SqliteException`, an API key echoed by an endpoint — not a claim that no historical secret can ever
print. Read `logs dump` output before sharing it.

## Correlating a log line with a measurement

`log_entries.trace_id` and `metrics.trace_id` are the same string: `Activity.Current.TraceId` as 32
lowercase hex, stamped when the row is **recorded**, not when it is saved — the tool activity is
already disposed when a failure propagates, so anything reading it later would see the ambient
parent or null. A single always-on `ActivityListener` on `AiRaccoon.MemoryToolsScope` keeps that
activity non-null wherever the source exists. A null `trace_id` is legal and means "no ambient
activity", which is a real case, not an error.

Read the pair either way:

```bash
ai-raccoon logs dump --trace-id <hex>     # the log line and the metric rows sharing it
```

```sql
-- the same join, from the tables
SELECT l.recorded_at, l.level, l.event_id, l.category, l.message,
       m.name, m.value, m.unit
FROM log_entries l JOIN metrics m ON m.trace_id = l.trace_id
WHERE l.trace_id = '<hex>'
ORDER BY l.recorded_at, m.recorded_at;
```

`trace_id` is a column, never a `Tags` key: the tag allowlist stays `{"phase"}`, so the correlation
is not a back door around it. It carries its own fail-closed gate — null, or exactly 32 lowercase
hex; anything else is rejected like query text.

## Related documentation

- [Read back performance metrics](read-performance-metrics.md) — the other half of the join, and
  the buffer defaults this page shares
- [CLI reference](../reference/cli-reference.md) — both verbs, every flag, exit codes
- [Configure and run the AiRaccoon server](configure-ai-raccoon-server.md) — the settings rows: the
  sink floor, the buffer cap, the flush interval and the ceiling
- [Architecture: the log sink](../explanation/architecture.md#the-log-sink) — write → buffer →
  flusher → table, and the retention roll-up
- [ADR-0156](../adr/0156-error-logs-are-a-bounded-sink-with-a-trace-id.md) — the decision
