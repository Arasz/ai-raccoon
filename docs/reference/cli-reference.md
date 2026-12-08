# CLI reference

The complete `racmem` verb tree and exit codes, read directly from
`src/AiRaccoon/Setup/Cli/CliCommandTree.cs` (the System.CommandLine grammar) and
`src/AiRaccoon/ErrorCode.cs` (ADR-0107's exit codes). This page is the flat list; for
the behavior behind `serve`, the proxy, attach-or-start, and what each config verb
actually changes, see [agent-memory-server.md](agent-memory-server.md#command-line-options).

To re-derive this page after the CLI grammar changes, read `CliCommandTree.cs` for the
verb tree and `ErrorCode.cs` for the exit codes: both are short, single files, and this
page has no test wired to either one, so it drifts unless someone re-reads them by hand.

## Launch (no verb)

A bare `racmem [options]` runs the proxy (or, with `--transport http`, still the
proxy; full servers come only from `serve`).

| Option | Values | Default |
|---|---|---|
| `--transport` | `proxy`, `http` | `proxy` |
| `--data-root <path>` | any path (`~` expanded); must precede the verb | `~/.ai-raccoon` |
| `--install-scope` | `user`, `project`; must precede the verb | `user` |
| `--quiet` | flag | off |
| `--log-level <level>` (before the verb) | `trace`, `debug`, `information`, `warning`, `error`, `critical`; the console's floor, and the quiet-mode file log's floor under `--quiet` | `warning` when neither the flag nor `AIRACCOON_LOG_LEVEL` names a level (`AIRACCOON_LOG_LEVEL` applies when the flag is absent) |
| `--port <n>` | `1`-`65535` | `7721` |
| `--environment`, `--contentRoot`, `--applicationName` | hidden generic host flags, accepted and ignored | n/a |

## Top-level verbs

| Verb | Purpose |
|---|---|
| `settings <family> …` | Runtime configuration, one node per subsystem; see [settings](#settings) below |
| `model embedding set local [path]` | Selects the memory bank's embedding engine: the bundled model, or an override path |
| `model embedding set openai <model-id> [base-url] [--api-key <key>] [--dims <n>]` | Selects an OpenAI-compatible embedding endpoint for memory |
| `model code set default` | Activates the bundled embedding model for the code corpus (same model memory uses); downloads nothing |
| `model code set local <dir>` | Activates a manifest directory for the code corpus |
| `model download <repo-id> [--revision <rev>] [--file <path>]... [--dir <path>] [--dry-run] [--yes]` | Downloads a Hugging Face embedding model into `<data-root>/models/<slug>` with SHA-256 pins; does not activate it |
| `watch registered [project-id]` | Lists registered watches (project, path, registered at, last change) from the watches table |
| `watch add <project-id> <path>` | Registers a watch through the running server, with the same guards as `add_watch`: watching enabled, path inside the ingest scope and existing, no overlap with an existing watch. Prints the registered path, any pruned narrower watches, and `absorbedBy` for an exact re-add. A refusal prints the fix (`settings watch enable …`, `settings security scope add …`); exit 18 for an unregistered or retired project, 10 for the other refusals |
| `watch remove <project-id> <path>` | Removes a watch through the running server, like `remove_watch`. Prints `removed: <path>`, or `not watched: <path> (nothing removed)` when no watch was registered there; exit 0 either way |
| `watch status [project-id]` | Live watch state from the running server, like `get_watch_status`: state, last sync, last error, and the files the watcher skipped with the reason (`unsupported-type`, `binary`, `unparseable`, `failed`). Without a project id it covers every project that has a watch |
| `extract prune [--apply]` | Reports (default) or removes `promotion_queue` rows whose backing entry is gone |
| `noise entries` | Summarizes `noise_entries`, the training-data source for a future noise learner |
| `encryption bitwarden [-t <token>]` | Configures Bitwarden Secrets Manager as the bank key source; rekeys the bank |
| `encryption 1password` | Configures the 1Password CLI (`op`) as the bank key source: prompts for an `op://` reference to an SSH Key item, authenticates through the inherited `OP_SERVICE_ACCOUNT_TOKEN` or the desktop app (no `-t` option), rekeys the bank |
| `encryption show` | Shows the current encryption source |
| `encryption unset` | Returns to the env-passphrase default; rekeys when `AIRACCOON_DB_PASSPHRASE` is set |
| `encryption migrate` | Rekeys a bank still on the pre-ADR-0012 key derivation |
| `repair chunk-index [--apply]` | Reports (default) or fixes chunk positions that drifted from document order |
| `repair reingest [--apply]` | Reports (default) or re-ingests files a chunker change made unreproducible |
| `repair project-ids [--apply] [--queue-only] [--diagnose] [--map <path>]` | Diagnoses (default) or folds fragment project ids into one; loads `<data-root>/project-id-map.json` when present unless `--map` overrides it |
| `project id register <id> [--name <name>]` | Registers a project id. Prints `registered <id>`, or `already registered <id>` for a registered id or an alias of one (the id it resolves to). A name fills an unset one and never overwrites it. Exits 10 for raw text that no project is registered or holds rows under, 18 for a retired id |
| `project id get --name <name>` | Prints the one id registered under an exact, case-sensitive name, with no prefix. Exits 18 when none matches and 19 when several do, listing each id on stderr with stdout empty |
| `project id check <id>` | Prints `known <id>` (the id it resolves to) and exits 0, or prints `unknown <id>` / `retired <id>` and exits 18. Accepts any non-blank id, guid or raw text |
| `decisions task register --project-id <id> --task-id <task> --title <text> [--source-ref <uri>] [--session-id <id>] [--request-id <id>]` | Registers a decision task through the server, like `register_decision_task`; see [decisions](#decisions) below |
| `decisions record --project-id <id> --task-id <task> --input <path> [--session-id <id>] [--request-id <id>]` | Records one decision from a JSON file under a registered task, like `record_decision`. A field `record_decision` does not take is refused (exit 10), not dropped |
| `decisions get <decision> --project-id <id> [--history] [--format json\|markdown]` | Prints one decision, its current version or every version, like `get_decision` |
| `decisions query --project-id <id> [--query <text>] [--category <category>]` | Prints current decision summaries matching literal text and a category, like `query_decisions` |
| `decisions export --project-id <id> [--tasks <n> \| --all \| --task-id <task>...] [--format json\|markdown] [--output <path>] [--force]` | Writes the complete selected decision snapshot, uncapped, as lossless JSON or as Markdown for reading |
| `decisions preview --project-id <id> [--tasks <n> \| --all \| --task-id <task>...] [--format text\|json] [--max-decisions <n>] [--max-edges <n>] [--max-chars <n>]` | Prints a compact, budgeted summary of the selected tasks' decisions |
| `decisions import-semantica --project-id <id> --input <path> --mapping <path> [--apply --request-id <id> [--session-id <id>] --source-digest <hex> --mapping-digest <hex> --expected-project-revision <n>]` | Imports a Semantica 0.7.0 `export_graph` file: a dry run by default, a write with `--apply` |
| `serve [options]` | Runs the HTTP MCP endpoint in the foreground; see [serve](#serve) below. `serve observability` prints a ready-to-run monitoring command for the running server |
| `doctor` | Shows bank schema/version, code engine state and embedding settings, without changing the bank |
| `logs dump [--since <span\|instant>] [--until <span\|instant>] [--level <level>] [--project-id <id>] [--trace-id <hex>] [--limit <n>]` | Prints the bank's error log read-only: each entry with its message, stack, app version, settings snapshot and the metrics rows sharing its `trace_id`, at most 200 metric rows per trace — a trace that owns more prints the rows it kept and one line naming the remainder. `--limit` bounds entries, not those metric rows. Never changes the bank, and on a bank below v25 it names the remedy (exit 34) instead of a raw `no such table`. `--since`/`--until` take a span (`30m`, `24h`, `7d`) or an instant (`2026-12-05T12:00:00Z`) |
| `logs prune` | Rolls the log rows past the retention window into `log_aggregates` and deletes them, through the same `LogRetentionService` the server's reaper calls. The second CLI command that writes the bank directly (ADR-0075 amendment) |

The three `project id` verbs are built for scripts. They never read stdin or prompt, and on
success they write exactly one stdout line. Under `--quiet` their stderr stays empty on success;
without it, stderr may carry the backend-acquire notice. A blank argument exits 10 before any
server is contacted. They reach the server like every other routed verb and never open the
bank, so a server older than `/projects` exits 57.

Registration refuses the nil GUID (exit 10). A supplied `--name` must be nonblank,
at most 200 characters, and contain no control characters. Only direct registration can
fill an unset name; registering an alias leaves the winner unchanged.
Project settings alias resolution never rewrites a per-project key into a machine-global key.

## decisions

The `decisions` verbs read and write the project decision graph through the running server, under
the same project gate and access mode as the MCP decision tools. They never open the bank. Every
verb needs `--project-id`; nothing is guessed from the working directory.

`export` and `preview` select tasks, not decisions. With no selector they take the latest
registered task. `--tasks <n>` takes the latest `n` tasks (1 to 1000), `--all` every task, and
`--task-id` names tasks and may repeat (up to 100). Mixing two of them is a parse error (exit 10).
A selected task with no decisions still counts as selected.

`export` has no size cap, unlike the MCP `export_decisions` tool, which refuses anything over
1 MiB and points here. JSON is the default and lossless format: the project id and revision,
then the server's export fields (`schemaVersion`, `selector`, `selectedTaskIds`, `tasks`,
`decisions` with every version, `edges` including removed ones, `boundaryNodes`,
`referencedTasks`, `importRecords`, `counts`). Markdown is a reading format, not a lossless
one: it renders the same snapshot for people, with full rationale and history, but drops each
edge's `sessionId`, `removedAt`, `removalActor` and `removalSessionId`. Decision text is escaped there, so neither a Markdown viewer nor
a terminal interprets it, and source URIs are shown but never linked or fetched. The output is
plaintext even when the bank is encrypted.

Without `--output` the export goes to stdout, and only after the whole answer was read; a
connection that ends early prints nothing and exits nonzero. Printing itself streams, so a failure
while writing (a closed pipe, Ctrl-C) can leave partial output on stdout: check the exit status.
With `--output` the CLI writes a file next to the destination and renames it into place only when
it is complete, so the publish is atomic. On POSIX that file is owner-only (`0600`); on Windows it
takes the permissions the destination directory gives new files. An interrupted export leaves an existing destination
untouched and removes its staging file. An existing destination is refused (exit 10) unless
`--force` is given.

`preview` prints the server's compact summary: task headers, each shown decision's status, title
and a bounded outcome and rationale excerpt, the direct edges between shown decisions (boundary
decisions labelled as outside the selection), and a footer with shown and omitted counts.
`--max-chars` bounds the whole text in Unicode scalar values (1000 to 50000, default 12000);
`--max-decisions` (1 to 100) and `--max-edges` (0 to 200) bound the rest. `--all` still applies
these limits. In text form, terminal controls, bidirectional and other format characters are
replaced with U+FFFD one for one, so the budget holds. `--format json` prints the same preview
with its counts as JSON.

`task register` prints the server's result as JSON (`projectId`, `projectRevision`, `value`,
`replayed`). Without `--session-id` and `--request-id` it generates them and prints them to stderr
before sending; sending the same pair again replays the first result instead of registering twice.

`record` reads `--input`, a JSON file holding one object with the record fields: `title`,
`category`, `scenario`, `outcome` and `reasoning`, and optionally `status` (default `proposed`),
`confidence`, `maker`, `alternatives`, `consequences`, `sources`, `validFrom` and `validUntil`.
The file must not name `taskId`, `sessionId` or `requestId`, and its field names must be unique;
otherwise nothing is sent (exit 10). An unreadable file exits 80. The task comes from `--task-id`
and must already be registered. Retry ids work as for `task register`, and the result prints the
same way, with the new version as `value`.

`get` prints the server's result as JSON, the current version unless `--history` asks for every
version. `--format markdown` renders the same decision for people, escaped as in `export`.

`query` prints the server's result as JSON: matching current decisions, `totalMatched`, `hasMore`,
`nextAfterId` and the `method` used. `--query` is literal search text, not search syntax. With
neither `--query` nor `--category` it lists the project's decisions by id.

Refusals map to exit codes: an unregistered or retired project exits 18, an invalid value 10,
any other refusal (a conflict, a missing record, a read-only project) 17.

`import-semantica` reads one Semantica 0.7.0 `export_graph` JSON file and an operator-written mapping,
each at most 10 MiB, and sends their bytes to the server. Without `--apply` it prints the report as JSON.
With blockers it exits 17 and prints their count on stderr. A clean report exits 0 and prints the exact
apply command on stderr, with a fresh request id, both digests and the project revision filled in.
`--apply` needs `--request-id`, `--source-digest`, `--mapping-digest` and `--expected-project-revision`
together; the companion flags without `--apply`, or `--apply` without all four, exit 10 and send nothing,
as does a file over 10 MiB. `--session-id` defaults to the request id, so repeating the printed command
replays the import. An unreadable file exits with the IO failure code. See the
[how-to](../how-to/record-project-decisions.md#semantica) for the mapping file.

## settings

`settings` is configuration only. A verb that rewrites rows or reads a non-settings table stays at
the top level: `watch registered|add|remove|status`, `extract prune`, `noise entries`,
`model embedding set`, `model code set`, `model download`, `encryption`, `serve`.

One verb per action (ADR-0167): a parameter is one command with its value as the argument, and
`list` is the only read verb. `list` with no target lists every target. Every listed description
is at most 107 characters; the detail lives here.

A per-project write (`access set`, `watch enable|disable`, `watch concurrency`, `scope add`) needs
a project id the bank knows: registered, or holding rows. An unknown or retired id exits 18 and
writes nothing. An alias writes its winner's settings, and `scope remove` works under any id.

`settings` holds seven nodes: `security`, `model`, `search`, `sync`, `watch`, `maintenance`,
`metrics`.

### settings security

`access` bounds what a caller may do to a project's rows; `scope` bounds which disk paths the
server may read. Both are server-enforced refusals.

| Command | Purpose |
|---|---|
| `settings security access default set {ro\|rw\|full}` | Sets the global default access mode |
| `settings security access default list` | Effective global default: the stored value, else `rw` |
| `settings security access set {project-id\|*} {ro\|rw\|full}` | Per-project override; `*` writes the global default |
| `settings security access unset {project-id\|*}` | Drops a per-project override |
| `settings security access list` | The default and every override |
| `settings security scope add {project-id\|*} <path>` | Adds an absolute path to the disk read allowlist; a directory covers its subdirectories |
| `settings security scope remove {project-id\|*} <path>` | Removes a path from the allowlist |
| `settings security scope list [project-id\|*]` | One target's paths, or every target's with no argument |

The allowlist is empty by default, so a project ingests nothing until a scope exists. It bounds
ingest, `watch add` and the file watcher.

### settings model

The engine itself is selected at the top level: `model embedding set` re-embeds the memory bank,
and `model code set` invalidates the code rows.

| Command | Purpose |
|---|---|
| `settings model embedding reset` | Back to no engine, so search is FTS5-only; the code engine is untouched |
| `settings model code reset` | Deletes only the code engine rows; the memory engine is untouched |
| `settings model threads {n}` | ONNX Runtime intra-op thread cap for local embedding sessions: `0` lets it choose, unset is `max(1, logicalCores/2)`; takes effect on the next restart |
| `settings model device {auto\|gpu\|cpu\|mlx\|coreml\|cuda [path]}` | Where local embedding sessions run: `auto` (default) puts only the bundled model on the GPU; `mlx` and `coreml` are bundled-engine, osx-arm64 only (ADR-0110, ADR-0118); `cuda` needs a path to a CUDA provider library (ADR-0112); takes effect on the next restart (ADR-0108) |
| `settings model list` | The memory engine, and the code engine rows when set |

### settings search

The ranking parameters and the two read-path switches. The stored keys keep their `retrieval.*`
and `fusion.*` names, so no bank changes.

| Command | Purpose |
|---|---|
| `settings search rrfk {n}` | `retrieval.rrfK`, integer ≥ 1, default `60` |
| `settings search fts-weight {n}` | `retrieval.ftsWeight`, integer ≥ 0, default `1` |
| `settings search vector-weight {n}` | `retrieval.vectorWeight`, integer ≥ 0, default `1` |
| `settings search source-lambda {0..1}` | `retrieval.sourceLambda`, default `0.1` |
| `settings search consolidation {n}` | `retrieval.consolidationThreshold`, ≥ 0, default `0.1` |
| `settings search doc-formula {max\|sum}` | `retrieval.docScoreFormula`, default `max` |
| `settings search window {max3x100\|max5x50}` | `retrieval.candidateWindow`, default `max3x100` |
| `settings search alpha {0..1}` | Dual-vector structure alpha, `retrieval.structureAlpha`, default `0.5` |
| `settings search fusion enable` / `disable` / `list` | No-fusion-regression reorder; off by default (ADR-0078) |
| `settings search guard enable` / `disable` | Read-path query guard kill switch, armed by default (ADR-0040) |
| `settings search guard shadow enable` / `disable` | Shadow mode records verdicts without acting; off by default |
| `settings search guard list` | Whether the guard and shadow mode are enabled |
| `settings search list` | Every parameter with its stored value or its default |

### settings sync

| Command | Purpose |
|---|---|
| `settings sync add s3 <url> --bucket <name> [--region <name>] [--object-key <key>] [--cli]` | S3-compatible cloud sync; `--cli` uses the AWS credential chain instead of stored keys |
| `settings sync add azure <container> [--object-key <key>] [--cli --account <name>]` | Azure Blob cloud sync; `--cli` uses `DefaultAzureCredential` |
| `settings sync remove` | Back to sync off |
| `settings sync list` | Sync configuration with secrets redacted |

### settings watch

This node configures watching. It registers nothing: `watch add` registers a watch and
`watch registered` lists them.

| Command | Purpose |
|---|---|
| `settings watch enable {project-id\|*} {true\|false}` / `disable …` | Enables or disables watching for a target |
| `settings watch concurrency {project-id\|*} {1..16}` | Watcher concurrency, default `4` |
| `settings watch remove {project-id\|*}` | Removes every watch config row for a target |
| `settings watch list` | Each target's watch configuration: enabled, concurrency, scope |

### settings maintenance

Four background rules: the bank file, the shared-extraction service, the expired-entry reaper and
the pre-write noise filter.

| Command | Purpose |
|---|---|
| `settings maintenance store interval {minutes}` | WAL checkpoint interval, default `60` |
| `settings maintenance store vacuum-interval {days}` | VACUUM + ANALYZE interval, default `7` |
| `settings maintenance store embed-rows-per-run {n}` | Embed drain rows per signal, both corpora, default `128`, range `64`–`4096`. Writes `maintenance.embed-rows-per-run.global`; [how-to](../how-to/change-the-embed-rows-per-run.md) |
| `settings maintenance store list` | Checkpoint interval, vacuum interval and embed rows per run |
| `settings maintenance memory enable {true\|false}` | Background shared-extraction service, disabled by default |
| `settings maintenance memory mode {propose\|promote}` | Extraction mode, default `propose` |
| `settings maintenance memory interval {minutes}` | Extraction pass interval, default `30` |
| `settings maintenance memory capacity {n}` | Propose-tier queue capacity, default `1000` |
| `settings maintenance memory auto-promote-threshold {score\|off}` | Score-gated auto-promote threshold, default `off` |
| `settings maintenance memory exclude add\|remove\|list {prefix}` | `source_file` prefixes excluded from shared-extraction candidacy |
| `settings maintenance memory list` | Enabled, mode, interval, capacity and threshold |
| `settings maintenance sweep enable` / `disable` | Expired-entry reaper kill switch, armed by default |
| `settings maintenance sweep interval-hours {1..8760}` | Reaper cadence, default `24`; applies live |
| `settings maintenance sweep threshold {0..1}` | Rating below which an expired entry is deleted, default `0.3` |
| `settings maintenance sweep list` | Enabled, interval hours and threshold |
| `settings maintenance noise enable` / `disable` | Pre-write noise rejection kill switch, armed by default |
| `settings maintenance noise list` | Whether pre-write noise rejection is enabled |

### settings metrics

Written by the metrics subsystem; the writer is CLI-only configuration.

| Command | Purpose |
|---|---|
| `settings metrics buffer-capacity {n}` | Measurement buffer capacity, default `100000`, max `1000000`; takes effect on the next restart |
| `settings metrics flush-interval {seconds}` | Metrics flush interval; takes effect on the next flush tick |
| `settings metrics retention {days}` | Hot metrics-table retention, default `28`, max `36500`; takes effect on the next maintenance pass |
| `settings metrics list` | Buffer capacity, flush interval and retention |

## serve

| Option | Purpose |
|---|---|
| `--port <n>` | HTTP port to bind; `0` picks a random free port. Default `7721` |
| `--idle-timeout <span>` | Idle shutdown span (`90s`/`30m`/`4h`/`1d`); `0` disables. Default `4h` |
| `--mcp-entry` | Prints the MCP client config entry for the bound URL |
| `--format <hermes\|claude\|all>` | Entry format for `--mcp-entry`. Default `hermes` |
| `--restart` | Stops the racmem server already on the port and serves in its place |
| `serve observability {counters\|trace\|otlp\|pid} [--port <n>]` | Prints a ready-to-run monitoring command for the live server |

`serve observability` has four kinds. The CLI asks the running server's `/observability` endpoint for its PID (not a remembered file), so the value stays live.

| Kind | What it prints |
|---|---|
| `counters` | `dotnet-counters monitor -p <pid> --counters AiRaccoon.MemoryTools,AiRaccoon.PromotionQueue,AiRaccoon.Background,System.Runtime,System.Net.Http` (every meter in the server's metric registry) |
| `trace` | `dotnet-trace collect -p <pid> --providers AiRaccoon.MemoryTools,AiRaccoon.Background,Microsoft.AspNetCore,System.Net.Http` (every activity source the server registers) |
| `otlp` | The OTLP endpoint (`stdout`); the protocol (`grpc`/`http/protobuf`) goes to `stderr` |
| `pid` | The bare process id (`<pid>`), for composing with other tools |

Exit codes: `0` success; `61` nothing listening (`Reach.NothingListening`); `56` the server predates `/observability`; `41` a foreign process holds the port; `58` `otlp` asked but OTLP is off. `--port 0` is a parse error — unlike `serve --port 0` there is no "any free port" to dial. On failure nothing is written to `stdout`, so command substitution yields an empty string rather than an error message. The command opens no bank and resolves no encryption key.

## Exit codes

Two digits, `{category}{case}`: the tens digit is one of nine categories, the ones digit
a case within it, and `x0` is always that category's most general case. `Ok` (`0` and
`130`) sits outside the range. **Retryable** means rerunning unchanged can succeed; a
non-retryable code needs the config, argv, environment or product fixed first.

| Digit | Category | Concept |
|---|---|---|
| 0 | `Ok` | Not a failure |
| 1 | `Usage` | The argv, a value, or an interactive answer is wrong |
| 2 | `Key` | The encryption key cannot be resolved, is wrong, or its source is unusable |
| 3 | `Bank` | The bank file itself: absent, corrupt, locked, wrong shape, mid-migration, repair not converging |
| 4 | `Port` | Something holds the port and this run cannot bind, cycle or use it |
| 5 | `Server` | An racmem server answered but cannot serve this invocation |
| 6 | `Reach` | No server could be reached, and none could be started |
| 7 | `Model` | An embedding model or endpoint is unusable |
| 8 | `Environment` | The local machine refuses: permissions, read-only root, disk space, state-directory secrets |
| 9 | `Internal` | The product broke: a server 5xx, an unusable response, an unexpected exception |

| Code | Const | Meaning | Retry |
|---|---|---|---|
| 0 | `Ok.Success` | The command did what was asked | n/a |
| 130 | `Ok.SIGC` | Cancelled by Ctrl-C/SIGTERM before it finished; nothing changed | yes |
| 10 | `Usage.InvalidValue` | A value fits its slot in the grammar but is invalid: bad enum (including `--log-level` / `AIRACCOON_LOG_LEVEL` naming no level), non-number, out of range | no |
| 11 | `Usage.Unparseable` | The argv does not fit the grammar | no |
| 12 | `Usage.MissingValue` | A required value is absent | no |
| 13 | `Usage.UndialablePort` | `--port` is `0` or outside 1-65535 on a path that must dial a fixed port | no |
| 14 | `Usage.RemovedTransport` | `--transport` names a removed value (`stdio`, `https`) | no |
| 15 | `Usage.AliasMapInvalid` | the explicit `--map` file or existing default `<data-root>/project-id-map.json` is missing, unreadable or invalid | no |
| 16 | `Usage.ConfirmationDeclined` | `model download` over the size guard was not confirmed | no |
| 17 | `Usage.RequestRejected` | The server rejected the request as malformed (HTTP 400) | no |
| 18 | `Usage.ProjectUnknown` | The project id or name names no usable project: unknown, retired, or not found by name | no |
| 19 | `Usage.ProjectAmbiguous` | A project name matches several registered projects; a human picks one | no |
| 20 | `Key.Unresolved` | No encryption key could be resolved | no |
| 21 | `Key.WrongKey` | The resolved key does not open the bank | no |
| 22 | `Key.LegacyKeyDerivation` | The bank is still keyed under the pre-ADR-0012 derivation; `encryption migrate` fixes it | no |
| 23 | `Key.SecretCliNotInstalled` | The secret CLI (`bws` or `op`) is not on `PATH` or cannot be started | no |
| 24 | `Key.SecretCliTimedOut` | The secret CLI did not answer within its bound | yes |
| 25 | `Key.SecretCliFailed` | The secret CLI ran but gave nothing usable | no |
| 26 | `Key.SecretNotAKey` | The Bitwarden secret or 1Password item is not a parseable OpenSSH ed25519 private key | no |
| 27 | `Key.SourceSidecarInvalid` | The `memory.db.source` sidecar is corrupt or names an unknown source | no |
| 28 | `Key.NoEnvPassphrase` | `encryption unset` cannot rekey back to env: no `AIRACCOON_DB_PASSPHRASE` | no |
| 29 | `Key.BankKeyedToEnv` | `encryption bitwarden` or `encryption 1password` did not switch the source | no |
| 30 | `Bank.OpenFailed` | SQLite refused to open or read the bank | no |
| 31 | `Bank.NoBank` | No bank file exists at the resolved path | no |
| 32 | `Bank.Corrupted` | The file exists but does not open as a database: a corrupt bank or a wrong key, which SQLCipher cannot tell apart (the message names both remedies) | no |
| 33 | `Bank.Busy` | The bank is locked or busy | yes |
| 34 | `Bank.SchemaMismatch` | The schema shape differs from this binary's DDL; `serve` repairs it on open | no |
| 35 | `Bank.SchemaNewerThanBinary` | The bank's `user_version` is newer than this binary supports | no |
| 36 | `Bank.MigrationOpen` | A `model_migration` row is open; MCP tool calls are refused until the re-embed finishes | no |
| 37 | `Bank.RepairStuck` | `repair project-ids --apply` stopped with actionable rows still in place, or the server had not finished the committed request when the time budget ended | no |
| 38 | `Bank.RepairWritersActive` | `repair project-ids --apply` hit its bound while writers are still active | yes |
| 39 | `Bank.RepairAttentionNeeded` | The repair converged everything it can attribute; a person must pick the rest | no |
| 40 | `Port.InUse` | The port is in use by a holder this run cannot cycle or identify | no |
| 41 | `Port.ForeignListener` | The listener on the port is not an racmem server | no |
| 42 | `Port.LostDuringRestart` | `serve --restart`: another server took the port while this one was starting | yes |
| 43 | `Port.HeldUnanswered` | `serve --restart`: the port gave the probe no answer | no |
| 44 | `Port.RestartTimedOut` | `serve --restart`: the server accepted shutdown but still held the port at the bound | no |
| 45 | `Port.NewerServer` | `serve --restart`: the running server is a newer version than this binary; nothing was stopped | no |
| 50 | `Server.Unproven` | The configured listener could not prove it serves this data root; proxy/settings acquisition starts no additional backend (the message names why proof failed) | no |
| 51 | `Server.NoToken` | This data root holds no token, so the server on the port cannot be asked anything | no |
| 52 | `Server.RestartTokenRefused` | `serve --restart`: the server refused this root's token | no |
| 53 | `Server.RequestTokenRefused` | A control-plane request got 401 | no |
| 54 | `Server.SessionRefused` | The proxy reached a proven backend, which would not open an MCP session with this root's token | no |
| 55 | `Server.TooOldToRestart` | `serve --restart`: the server on the port is too old to accept a shutdown request | no |
| 56 | `Server.TooOldForObservability` | `serve observability`: the server answered 404 on `/observability` | no |
| 57 | `Server.EndpointMissing` | A control-plane verb got 404: the server predates the verb | no |
| 58 | `Server.OtlpNotEnabled` | `serve observability otlp`: the server does not export OTLP | no |
| 59 | `Server.MigrationRefused` | A model verb was refused (409) because a model migration is open | yes |
| 60 | `Reach.Unavailable` | No settings server answered at the port, and none could be started there | n/a |
| 61 | `Reach.NothingListening` | `serve observability`: nothing is listening on the port | n/a |
| 62 | `Reach.StoppedAnswering` | A settings server was acquired but a request failed at the transport | n/a |
| 63 | `Reach.BackendUnavailable` | The proxy found no backend on the port and could not start one there | n/a |
| 64 | Reserved (formerly `Reach.PrivateFallbackFailed`) | Automatic private fallback was removed in 1.57.2 | n/a |
| 65 | `Reach.StartFailed` | The backend executable could not be started as a process | n/a |
| 66 | `Reach.AutoStartUnsupported` | This process cannot auto-start a backend (launched through the `dotnet` host, or its path is unknown) | no |
| 70 | `Model.DownloadFailed` | A model download failed after the plan was accepted; nothing half-installed is left | no |
| 71 | `Model.RepoNotFound` | Hugging Face did not resolve the repo id at the revision | no |
| 72 | `Model.HubUnreachable` | The model hub could not be reached before any file was planned | yes |
| 73 | `Model.ChecksumMismatch` | A downloaded file's SHA-256 does not match its LFS pin | no |
| 74 | `Model.RuntimeRejected` | The downloaded ONNX graph failed the ONNX Runtime smoke load | no |
| 75 | `Model.RepoUnsupported` | The repo cannot be planned: no ONNX export, unsupported model or tokenizer | no |
| 76 | `Model.ManifestRejected` | A local model directory is unusable: no/invalid manifest, or a declared file missing or re-hashed | no |
| 77 | `Model.EndpointUnreachable` | `model embedding set openai`: the endpoint could not be reached, refused the probe, or rejected the API key (the message names the key) | no |
| 78 | `Model.BadBaseUrl` | `model embedding set openai`: `base-url` is not a usable absolute http(s) URL | no |
| 79 | `Model.DimensionMismatch` | `model embedding set openai`: the endpoint's dimension contradicts `--dims`, or is non-384 with no `--dims` | no |
| 80 | `Environment.IoFailed` | A local filesystem operation failed for a reason no narrower case names | no |
| 81 | `Environment.PermissionDenied` | The OS denied access under `--data-root` | no |
| 82 | `Environment.ReadOnlyDataRoot` | `--data-root` is on a read-only filesystem | no |
| 83 | `Environment.PathTooLong` | `--data-root` is too long for this filesystem | no |
| 84 | `Environment.DiskFull` | The target volume has less free space than the model download needs | no |
| 85 | `Environment.TokenUnavailable` | `serve` cannot read, heal or mint the MCP loopback token | no |
| 86 | `Environment.IdentityKeyUnavailable` | `serve` cannot read or mint the identity key in the state directory | no |
| 87 | `Environment.SecretNotPrivate` | The state directory or a secret file in it is not owner-only | no |
| 88 | `Environment.BindDenied` | `serve`: the bind failed for a reason other than address-in-use | no |
| 90 | `Internal.Unexpected` | The command failed for a reason no other code names; stderr carries the exception message | no |
| 91 | `Internal.ServerError` | A control-plane request reached the server, which failed processing it (HTTP 5xx) | yes |
| 92 | `Internal.UnusableResponse` | The server answered with a status the CLI cannot use | no |
| 93 | `Internal.ManifestBug` | A model download succeeded but the manifest it generated failed validation | no |
| 94 | `Internal.UnhandledCommand` | A parsed command path has no dispatch arm | no |
| 95 | `Internal.Timeout` | An operation timed out inside the command, outside paths that name their own timeout | yes |

`60` and `63` name the same underlying condition (nothing answering, nothing started) on
different surfaces: settings commands exit `60`, the proxy exits `63`.

See [ADR-0107](../adr/0107-categorized-two-digit-exit-codes.md) for the design rationale,
and `docs/how-to/configure-ai-raccoon-server.md` for the test-verified subset `doctor`
and the settings channel actually exit with.
