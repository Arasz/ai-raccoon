# Changelog

One file per release, `{version}-{slug}.md`, written in the same PR that bumps `VERSION`. Each
entry says what changed for a user of the installed tool, and names the PRs it ships.
A PR that leaves `VERSION` alone cuts no release and adds no file: the entry of the release that
next bumps `VERSION` describes and names it, so several PRs can ship as one release.
Releases before 1.50.1 are recorded in their `chore(release)` commit messages and the README's
What's new list.

## Index

Newest first; add each release's line in the same PR that adds its file.

- [6.0.5 — the manual checklist covers a busy bank and an unread file](6.0.5-checklist-covers-a-busy-bank.md)
- [6.0.4 — a busy bank is retried, and an unchanged file is not read](6.0.4-busy-retry-and-no-read.md)
- [6.0.3 — the package says it was formerly `ai-raccoon`](6.0.3-racmem-names-the-ids-it-replaced.md)
- [6.0.2 — tool descriptions name every value the schema offers](6.0.2-tool-descriptions-name-their-values.md)
- [6.0.1 — a disclosure is not a log record](6.0.1-disclosure-is-not-a-log-record.md)
- [6.0.0 — a smaller `settings` surface](6.0.0-a-smaller-cli-surface.md)
- [5.0.3 — the console logs at Warning unless you ask for more](5.0.3-console-default-warning.md)
- [5.0.2 — prompts state the ritual](5.0.2-prompts-state-the-ritual.md)
- [5.0.1 — shorter tool descriptions](5.0.1-shorter-tool-descriptions.md)
- [5.0.0 — a smaller, typed MCP tool surface](5.0.0-smaller-tool-surface.md)
- [4.0.2 — MCP tools declare behavior hints](4.0.2-mcp-tool-behavior-hints.md)
- [4.0.1 — a bad file no longer loops the watch](4.0.1-a-bad-file-no-longer-loops-the-watch.md)
- [4.0.0 — the tool is now `racmem`](4.0.0-renamed-to-racmem.md)
- [3.0.2 — Microsoft.ML.Tokenizers 3.0.0](3.0.2-tokenizers-3.md)
- [3.0.0 — Remove structural query scoring](3.0.0-remove-structural-query-scoring.md)
- [2.11.3 — error-log fixes: counted shedding, project ids, --log-level, shutdown warnings](2.11.3-log-sink-review-fixes.md)
- [2.11.2 — ModelContextProtocol 2.4.1; wire shape unchanged](2.11.2-mcp-sdk-2.4.1.md)
- [2.11.1 — dependency updates; System.CommandLine 3.0.0; ONNX Runtime and Tokenizers held](2.11.1-dependency-updates.md)
- [2.11.0 — the bank keeps its error log, joined to the metrics of the failing call on one trace id](2.11.0-error-log-sink-and-correlation.md)
- [2.10.4 — an idle watch reads Healthy after a restart, a notebook with a lone surrogate is indexed](2.10.4-idle-watch-healthy-notebook-surrogate.md)
- [2.10.3 — an unchanged ignore file no longer re-scans its watch](2.10.3-ignore-file-rescan-loop.md)
- [2.10.2 — a skipped file is no longer re-ingested on every watch pass](2.10.2-skipped-file-stops-redigesting.md)
- [2.10.1 — a watch change in this server applies at once, and the ignore rules never keep a stale parse](2.10.1-watch-change-wakes-the-reconcile.md)
- [2.10.0 — the watcher polls every 10 s, keeps its ignore rules, and a skip stops logging as a write](2.10.0-watcher-churn-poll-rules-cache.md)
- [2.9.0 — a row keeps its declared kind, and the bank guards it](2.9.0-declared-kind-survives-copies.md)
- [2.8.0 — AiRaccoon runs on .NET 11](2.8.0-dotnet-11.md)

- [2.7.0 — MCP dispatch delay is visible in performance metrics](2.7.0-mcp-dispatch-delay.md)

- [2.6.1 — decision tools match their output schema](2.6.1-decision-tools-match-their-output-schema.md)
- [2.6.0 — Semantica decisions import into the native graph](2.6.0-semantica-import.md)
- [2.5.1 — a watcher overflow during a scan is no longer lost until the heal](2.5.1-overflow-rescan-waits-for-running-scan.md)
- [2.5.0 — a watcher overflow logs once and rescans; the buffer size is a setting](2.5.0-watcher-overflow-rescan.md)
- [2.4.0 — AiRaccoon keeps the project's decisions](2.4.0-native-decision-graph.md)
- [2.3.0 — the log says where ONNX Runtime put each model's nodes](2.3.0-onnx-node-placement-log.md)
- [2.2.1 — the Neural Engine cache no longer grows with every tool update](2.2.1-coreml-cache-stops-growing.md)
- [2.2.0 — query hits carry their entry kind, and the 2.x review fixes](2.2.0-entry-kind-on-query-hits.md)
- [2.1.0 — typed search and Memory-only TTL](2.1.0-typed-search-memory-ttl.md)

- [2.0.1 — a call to a tool this server does not have is answered with the tool to call](2.0.1-unknown-tool-guidance.md)

- [2.0.0 — the MCP tool surface is renamed: every tool has a new name, and there are no aliases](2.0.0-mcp-tool-surface-renamed.md)

- [1.63.0 — the reserved shared target refuses a delete, and a new MCP tool must say where it may run](1.63.0-derive-tool-scope.md)

- [1.62.0 — shared document watches](1.62.0-shared-document-watches.md)

- [1.61.1 — how to change the embed drain's rows-per-run, and the CLI help names the setting](1.61.1-embed-rows-per-run-how-to.md)
- [1.61.0 — the embed drain's rows-per-run runs from 64 to 4096, and what that value costs](1.61.0-embed-rows-per-run-range.md)
- [1.60.3 — the root help points at the monitoring command](1.60.3-observability-help-names-the-monitoring-verb.md)
- [1.60.2 — `serve observability counters` names every registered meter](1.60.2-observability-counters-flag.md)
- [1.60.1 — the project id repair counts open workspaces](1.60.1-repair-counts-open-workspaces.md)
- [1.60.0 — project id repair uses the default alias map](1.60.0-project-id-repair-default-map.md)
- [1.59.5 — MCP tool inventory is generated at compile time](1.59.5-mcp-tool-inventory-generated.md)
- [1.59.4 — vector search reads only its own context](1.59.4-partitioned-vector-search.md)
- [1.59.3 — concurrent searches run in parallel](1.59.3-parallel-searches.md)
- [1.59.2 — `watch remove` says when nothing was watched; a missing encryption key is named](1.59.2-watch-remove-and-missing-key-messages.md)
- [1.59.1 — a tool call the caller gave up on is answered, not logged as a stack trace](1.59.1-caller-cancelled-calls-answered.md)
- [1.59.0 — register watches from a terminal; notebooks are indexed; skipped files are reported](1.59.0-watch-cli-and-notebooks.md)
- [1.58.1 — SQLite3 Multiple Ciphers 2.6.1 and the upstream pool fix](1.58.1-sqlite-engine-and-pool-fix.md)
- [1.58.0 — the 1Password CLI can key the bank](1.58.0-1password-key-source.md)
- [1.57.6 — concurrent bank opens no longer share a pooled connection](1.57.6-serialized-pooled-opens.md)
- [1.57.5 — the file watcher ignores directory-name notifications](1.57.5-watcher-ignores-directory-events.md)
- [1.57.4 — the file watcher's event buffer is 64 KB](1.57.4-file-watcher-buffer-64kb.md)
- [1.57.3 — an inconclusive probe says why no backend was started](1.57.3-inconclusive-probe-names-its-reason.md)
- [1.57.2 — failed identification no longer starts another server](1.57.2-proxy-refuses-unproven-backend.md)
- [1.57.1 — recover CUDA failures during embedding](1.57.1-cuda-runtime-fallback.md)
- [1.57.0 — reads need a registered project id too](1.57.0-reads-need-a-registered-project.md)
- [1.56.1 — long queries no longer time out in keyword search](1.56.1-long-query-fts-cap.md)
- [1.56.0 — stop-path secrets ride the proven connection; cancel-safe writes everywhere](1.56.0-stop-path-token-and-cancel-safe-writes.md)
- [1.55.6 — a named backend executable is never silently replaced](1.55.6-named-executable-never-swapped.md)
- [1.55.5 — `doctor` handler split into named steps](1.55.5-doctor-run-split.md)
- [1.55.0 — re-chunk phase instrumentation](1.55.0-rechunk-phase-instrumentation.md)
