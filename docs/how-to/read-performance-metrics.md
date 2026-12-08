# Read back performance metrics

Ask the running server how it is performing — no OpenTelemetry collector required.

---

## What this is, and what it is not

AiRaccoon records a measurement for every MCP tool call, the HTTP-to-tool dispatch delay and
request duration for each HTTP `POST /mcp`, every `query` phase
(`search.open`, `search.embed`, `search.fts`, `search.vector`, `search.fusion`, `search.affinity`,
`search.adjustment`, `search.snippets`, `search.bump`), and one measured total per search (`search.total` — not itself
a phase; see [Reading `search.*` series](#reading-search-series) below), persists them in a
`metrics` table inside `memory.db`, and reads them back through the `get_engine_statistics` MCP tool.
This is diagnostics for **you**, the person running or
developing AiRaccoon — not a replacement for
[the Meter/OTLP export path](monitor-and-export-telemetry.md), which is unchanged and keeps
exporting the same counters and spans to a collector when one is configured. Use this page when
there is no collector, or when you want a quick answer from inside an agent conversation instead
of standing one up.

## Call `get_engine_statistics`

```json
{"tool": "get_engine_statistics", "arguments": {"projectId": "acme"}}
```

`projectId` is the only required argument. With no other arguments the report covers the last 3
hours in 1-minute buckets (180 points):

```json
{
  "generatedAt": "2026-08-15T14:32:07Z",
  "window": "03:00:00",
  "bucket": "00:01:00",
  "bucketCount": 180,
  "series": [
    {
      "tool": "query",
      "count": 42,
      "p50": 18.4,
      "p95": 61.2,
      "p99": 94.0,
      "min": 6.1,
      "max": 101.7,
      "buckets": [{"start": "2026-08-15T11:32:00Z", "count": 3, "average": 22.1}, "..."]
    },
    {
      "tool": "search.fts",
      "count": 42,
      "p50": 4.2,
      "p95": 9.8,
      "p99": 12.5,
      "min": 1.0,
      "max": 15.0,
      "buckets": ["..."]
    },
    {"tool": "add_memory", "count": 0, "p50": null, "p95": null, "p99": null, "min": null, "max": null, "buckets": []}
  ]
}
```

A few things worth knowing before reading a report:

- **The tool/phase series list is fixed, not discovered.** It is every tool on the server's own
  tool inventory plus `SearchTimings.SeriesNames` — the nine `query` phases and the
  measured `search.total` — so a tool or phase nothing has called yet still appears, at
  `count: 0`, rather than being silently omitted.
- **Internal series families are discovered by the prefixes in
  `MetricsConfigKeys.InternalSeriesPrefixes`, scoped to the project id you ask
  `get_engine_statistics` for** — no `count: 0` placeholder if nothing in that family was recorded
  for that project in the window, unlike the fixed tool/phase list above.
  - `job.<name>.duration_ms` on every completed maintenance-job run, `job.<name>.rows` for a job
    that reports an outstanding-row count (#477) — `<name>` is dynamic (one per job).
  - `drain.<memory|code>.rows` and `drain.<memory|code>.duration_ms` for an embed-drain pass
    (EventId 1003, WP11).
  - `search.query.truncated_tokens` — how many tokens a search query ran OVER the embedding
    window (`tokens - maxTokens`, not how many survived or were dropped) for a query that had to
    be trimmed (EventId 426, WP11).
  - `write.replace.wait_ms`, `write.replace.held_ms` and `write.replace.rows` for a
    replace-by-path transaction (EventId 899, WP11/WP12): `wait_ms` is time spent waiting for
    `BEGIN IMMEDIATE` to return, `held_ms` is time from there to `COMMIT`/`ROLLBACK` — the chunker
    itself runs OUTSIDE the write lock (WP12 Fix A); only the claim transaction (decides which of
    two racing replaces on the same path chunks it) and the prune/fingerprint transaction hold it,
    each a few statements long, so `held_ms` reflects the write, not the chunker. **A race-losing
    replace records `rows = 0` with a real `held_ms`** — the claim transaction's own authoritative
    re-check still takes and releases the lock even when it declines; the common no-race decline
    (fingerprint unchanged) never reaches the lock at all and records nothing.
  - `mcp.dispatch.delay_ms` measures from the `/mcp` middleware to MCP tool filter entry. It
    includes protocol parsing and any wait before dispatch. It is not a pure queue measurement.
  - `mcp.request.duration_ms` measures from entry to the `/mcp` middleware through response
    completion. It is stored under `__self_metrics__`, so use that project id to read it. It includes
    requests that do not call a tool.

  `job.*`, `drain.*` and `search.query.*` are bank-wide — none of a maintenance job, an
  embed-drain pass, or the embedding engine's query-trim path has a project id — so they only
  ever appear when you ask for the whole-bank self-metrics project id (see below). `write.*` is
  recorded under the WRITING project's own real id, so it surfaces in an ordinary project's report
  the same way a tool series does.
- **A quiet window is an empty series, never an error.** Asking about a bank with no traffic in
  the requested window is a well-formed answer ("nothing happened"), not a failure.
- **The report is project-scoped**, with one exception: passing the reserved
  `__self_metrics__` project id returns the bank-wide series instead — the five series
  `MetricsConfigKeys.SelfMetricNames` names, which `MetricsFlusher` writes directly to the store:
  `metrics.flush.duration_ms`, `metrics.flush.batch_size`, `metrics.dropped`,
  `metrics.buffer.fill` and `metrics.abandoned`, plus the bank-wide
  `job.*`/`drain.*`/`search.query.*` series above. There is still no per-tenant whole-bank view
  (deferred — see [the implementation plan](../plans/2026-08-15-performance-metrics-implementation.md), item D6).
- **`windowMinutes` / `bucketMinutes`** override the defaults. A `bucketMinutes` wider than
  `windowMinutes` is never rejected — it clamps to the window and the series returns one averaged
  point covering the whole thing.
- **`search.*` series carry no correlation id of their own in this report** — they are aggregated
  durations, not individual events. The raw `metrics` rows do carry one, in two columns with two
  different jobs: `correlation_id` joins a per-query row back to `search_quality`'s usefulness grade,
  and `trace_id` (32 lowercase hex, `Activity.Current.TraceId` stamped at record time) joins a row to
  the `log_entries` rows written by the same call. `get_engine_statistics` exposes neither; the raw
  rows are read with `racmem logs dump --trace-id <hex>`, which prints the metrics rows sharing
  a failing entry's trace id (see [Read back the bank's error log](read-error-logs.md)).

## Reading `search.*` series

Four things a reader can get wrong about the phase series, each because the shape of the data
looks like something it is not:

1. **A window spanning the day `search.open`/`search.embed`/`search.total` were added will show
   them at a lower count than `search.fts`.** Rows recorded before the change never wrote those
   three names, and `PerformanceReportBuilder` reports a series with no samples in the window as
   `count: 0` with null percentiles and empty buckets — it does not backfill, because an old row
   does not know its own bank-open or embed duration. Sum-versus-total arithmetic (`Σ phases` vs.
   `search.total`) is only valid where `search.total`'s count in the window equals `search.fts`'s;
   a count mismatch is the honest signal that the window straddles the change, not a defect in
   either series.
2. **`search.total` is not `query`.** `search.total` brackets only
   `SqliteMemoryStore.SearchAsync`; `query`'s own reported duration additionally covers the
   access gate, the query guard, the post-search `search_quality` write, envelope shaping and MCP
   SDK dispatch. The two will not agree, and that gap is expected — see
   [ADR-0080](../adr/0080-the-phases-close-against-search-total-not-the-tool-total.md) for why it
   cannot be closed from inside `SearchAsync`. Sum the phases against `search.total`, never against
   `query`.
3. **`search.open` covers only `SearchAsync`'s own bank open**, not the query guard's separate one
   (a single settings-prefix read, evaluated before `SearchAsync` is even called). Connection
   dispose / return-to-pool happens at method exit, after the `search.total` bracket has already
   closed, so it is in neither `search.open` nor `search.total`.
4. **`search.embed` reads near zero on a bank with no embedding engine configured** — that is
   `EntryEmbedder` returning null right after its own settings read, not evidence that embedding is
   cheap. On a bank *with* an engine configured, the same span also covers the ONNX session build
   on its first use, so the very first search after server startup can show as an outlier in this
   series without anything being wrong.

## What is not read back yet

Some of what the owner-elicited spec describes is deferred past this first phase — see
`docs/work/records/wip/specs/PerformanceMetrics.feature` and
[the implementation plan](../plans/2026-08-15-performance-metrics-implementation.md) §5 for the
full list and why each is safe to defer:

- No `racmem performance` CLI verb — `get_engine_statistics` (the MCP tool) is the only read
  surface today.
- No checkpoint rollups — the `metrics` table holds a rolling window (default 28 days,
  best-effort), not a year of summarized history pinned to a release commit/version/timestamp.
- No whole-bank (cross-project) scope.

## Tuning the writer

The measurement buffer holds **100_000** measurements by default
(`MetricsConfigKeys.DefaultBufferCapacity`, ceiling 1,000,000), flushes every 30 seconds, and the
hot table keeps 28 days. At that size the drop counter is structurally zero: the buffer is large
enough that a burst drains before it overflows, so a drop uptick now means the writer itself is
stuck rather than that the buffer was small. `metrics.buffer.fill` — the queue's live fill at drain
time — is the leading pressure signal, and `metrics.abandoned` counts rows drained but never
written. The buffer capacity, flush interval and hot-table retention are settings-table rows with
defaults — see
[Configure and run the AiRaccoon server](configure-ai-raccoon-server.md#self-instrumentation-metrics)
for the keys and how to change them.

## Related documentation

- [Monitor and export server telemetry](monitor-and-export-telemetry.md) — the Meter/OTLP path,
  unchanged and complementary
- [Read back the bank's error log](read-error-logs.md) — what failed and why, joined to these
  measurements on `trace_id`
- [Architecture: Performance metrics](../explanation/architecture.md#performance-metrics) — the
  data flow from hot path to table to report
- [ADR-0074](../adr/0074-a-capped-buffer-satisfies-the-channel-rule-and-reshapes-g4.md) — why the
  writer is a capped buffer, not a channel
- [ADR-0080](../adr/0080-the-phases-close-against-search-total-not-the-tool-total.md) — why the
  phases close against `search.total`, not `query`
- [docs/reference/agent-memory-server.md](../reference/agent-memory-server.md#tools-29) — the full
  `get_engine_statistics` tool contract
