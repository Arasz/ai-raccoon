# Configure and run the AiRaccoon server

Set server flags, manage database passphrases, run background daemons, and trigger zero-downtime updates.

---

## Configuration summary

AiRaccoon stores settings directly in the SQLite `memory.db` settings table. Environment variables are reserved for boot parameters and passphrases.

### Environment variables

| Variable | Purpose | Default |
|---|---|---|
| `AIRACCOON_DB_PASSPHRASE` | Passphrase for page-level SQLite3MC encryption | `(unset - plaintext)` |
| `AIRACCOON_LOG_LEVEL` | Floor for the console, and for the quiet-mode file log under `--quiet`, when `--log-level` is absent (`trace`, `debug`, `information`, `warning`, `error`, `critical`) | `warning` |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Endpoint for OTLP metrics and trace export | `(unset - disabled)` |

### Launch flags

| Flag | Description | Allowed Values | Default |
|---|---|---|---|
| `--transport` | Communication transport | `proxy`, `http` (`stdio` and `https` were removed, see below) | `proxy` |
| `--data-root <path>` | Directory for `memory.db` and state | Any valid directory path | `~/.ai-raccoon` |
| `--install-scope` | Scope partition for database storage | `user`, `project` | `user` |
| `--port <n>` | HTTP listen port for serve mode | `1-65535` (`0` for random free port) | `7721` |
| `--quiet` | Send the serve host's log to a file beside the bank instead of stdout/stderr | flag | off |
| `--log-level <level>` | Floor for the console, and for the quiet-mode file log under `--quiet` | `trace`, `debug`, `information`, `warning`, `error`, `critical` | `warning` when neither the flag nor `AIRACCOON_LOG_LEVEL` names a level |

Two `--transport` values were removed outright
([ADR-0104](../adr/0104-remove-the-stdio-full-server-mode.md)). On a bare launch,
`stdio` and `https` exit `14` (`Usage.RemovedTransport`, `stdio` with a hint); after
`serve`, which takes no `--transport` at all, the option is unparseable and exits `11` (`Usage.Unparseable`). A bare `--transport http` still parses but launches the
proxy like any bare run. Full servers come only from `serve`.

---

## Manage database encryption

AiRaccoon uses **SQLite3MC** (ChaCha20/sqleet cipher) for page-level encryption at rest.

### Enable encryption

Set the passphrase variable before launching:

```bash
export AIRACCOON_DB_PASSPHRASE="your-secure-passphrase"
racmem
```

When encrypted, FTS5 and vec0 virtual tables stay encrypted on disk without breaking hybrid search.

### Key the bank from 1Password

If your SSH keys live in 1Password, `racmem encryption 1password` derives the bank key from one of them instead of a passphrase in the environment. It needs the [1Password CLI](https://www.1password.dev/cli) (`op`) on `PATH`.

1. In 1Password, create an **SSH Key** item and generate an **ed25519** key. Other key types are refused.
2. Build the secret reference for its private key in OpenSSH format: `op://<vault>/<item>/private key?ssh-format=openssh`. Without `?ssh-format=openssh`, `op` returns a format racmem cannot parse.
3. Authenticate `op`. For a server nobody sits in front of, export `OP_SERVICE_ACCOUNT_TOKEN`. Service accounts cannot read the Personal or Private vaults, so keep the item in a shared vault. With several accounts, set `OP_ACCOUNT`. Interactively you can use the desktop-app integration instead, which may show an approval prompt; a server that no one can answer needs the token.
4. Run the command and give it the reference when prompted:

```bash
export OP_SERVICE_ACCOUNT_TOKEN="..."   # headless; omit to use the desktop app
racmem encryption 1password
# secret reference [op://example-vault/example-item/private key?ssh-format=openssh]: op://team/bank-key/private key?ssh-format=openssh
# encryption source set to 1password
```

Set `AIRACCOON_1PASSWORD_REFERENCE` to change the prompt's default. A reference that does not start with `op://` is refused with exit code `10` (`Usage.InvalidValue`) before `op` runs. The command rekeys the bank to the derived key, so stop any running server first. `racmem encryption list` prints `source: 1password` and the `reference:`; `racmem encryption unset` rekeys back to `AIRACCOON_DB_PASSPHRASE` (which must be set).

There is no `-t` option, unlike `encryption bitwarden`. A token on the command line is readable through `ps` by any process of the same user, so `op` reads `OP_SERVICE_ACCOUNT_TOKEN` from the environment and nothing else. The server opens the bank at start-up through the same `op read`, so `op` must be reachable there, with the token in the server's own environment.

Rotating the key in 1Password without rekeying locks the bank. Rotate the key and run `racmem encryption 1password` again together. See [ADR 0132](../adr/0132-1password-cli-as-a-second-bank-key-source.md).

---

## Serve mode lifecycle and authentication

In serve mode (or default proxy mode), the background server authenticates loopback calls with a local token.

```mermaid
sequenceDiagram
    autonumber
    participant Client as MCP Client / Proxy
    participant Server as racmem serve
    participant TokenFile as Bank state directory
    
    Server->>TokenFile: Mint random token + identity-key (0600 permissions)
    Client->>Server: POST /identity/prove (nonce, rootFp, keyId)
    Server-->>Client: Signature over identity-key
    Client->>TokenFile: Read token from disk
    Client->>Server: HTTP POST /mcp<br/>Header: X-AiRaccoon-Token or Authorization: Bearer
    Server-->>Client: 200 OK (RPC Stream)
```

The token and the new identity-key both live in the bank state directory
([ADR-0106](../adr/0106-attach-or-start-with-backend-identity-proof.md), F49): the data
root itself for a user-scope install (`~/.ai-raccoon/mcp-token`), or
`<data-root>/.ai-raccoon/mcp-token` for a project-scope one. A client attaches to a
listener only after it proves it holds this root's identity key over the bounded
`/identity/prove` challenge — the launch section below covers attach-or-start itself.

### Backend launch: attach-or-start behind the identity proof

`serve`, a bare `racmem` proxy launch, and server-routed settings commands
check the configured `--port`. A listener that proves it holds this data root's
identity key can be reused. Automatic startup requires connection refusal, the
`NotListening` verdict that confirms the port is free.

If a listener cannot prove its identity, the proxy and settings commands refuse
with exit `50` (`Server.Unproven`). They start no additional backend. A timeout,
reset, or foreign HTTP reply also prevents startup unless identity proof succeeds.
Check the selected port and data root, then resolve the identity-key problem or
stop the conflicting server yourself before retrying. A missing key is a refusal,
not permission to mint one in the verifier or start on another port.

The identity challenge is unchanged; an unproven listener receives no loopback
token or tool payload. See [ADR-0128](../adr/0128-refuse-unproven-backend-without-private-fallback.md).
`serve` still accepts an explicit `--port 0` for a random free port. `--attach`
remains an unrecognized argument (exit `11`, `Usage.Unparseable`).

A `--data-root` that resolves to neither the default root nor an existing bank refuses
before any of this — a client auto-launch never mints a bank at a typo'd path (F39,
`ErrorCode.Bank.NoBank` = `31`), with a line naming the fix:
`ai-raccoon: no bank exists at '<path>' — create it with 'racmem --data-root <path> serve', or check --data-root for a typo` (a project-scope launch adds `--install-scope project` before `serve`).

### Idle watchdog

By default, `racmem serve` shuts down after 4 hours without traffic to free memory:

```bash
# Custom idle timeout (e.g. 30 minutes)
racmem serve --idle-timeout 30m

# Disable idle watchdog (run indefinitely)
racmem serve --idle-timeout 0
```

A one-shot CLI settings command that attaches to a proven listener, or finds none and
starts one, leaves that shared backend running under this watchdog — deliberately
shared and long-lived. The command discloses that on stderr (`ai-raccoon: the backend
on port <n> keeps running after this command exits, under its own idle timeout …`) and
names the stop: `racmem serve --restart --port <n>`.
An unproven listener makes the command refuse without starting another server.
A shared backend also outlives a proxy that started it; proxy exit closes its MCP
sessions and leaves backend lifetime to the idle watchdog.

---

## Zero-downtime server updates

> **Upgrading from 1.43 or earlier to 1.44.0 is not zero-downtime.** A pre-1.44 server
> cannot answer the identity proof, so `serve --restart` from the new binary treats it as
> an unproven listener and refuses with exit code `50` (`Server.Unproven`). Stop the old server yourself
> (for example `kill $(lsof -t -i :7721 -sTCP:LISTEN)`, or wait for its idle timeout), then
> start the new one. On its first run the new `serve` moves the old top-level `mcp-token`
> into the bank state directory, and tightens a state directory that others can read
> (0755) to 0700. A proxy launch that finds nothing running starts that `serve` itself,
> so no manual step is needed beyond stopping the old server. Don't run an old and a new binary
> against the same root: the old one writes a second top-level token.
> See the [ADR-0106 upgrade note](../adr/0106-attach-or-start-with-backend-identity-proof.md#upgrade-note-mixed-version-operation-is-not-supported).

Updating the global tool replaces the binary on disk, but the running server keeps using the old version until restarted. Between 1.44+ versions, run `serve --restart` for a clean, zero-downtime handoff:

```mermaid
sequenceDiagram
    autonumber
    participant Dev as Developer / Script
    participant NewServer as New Binary (racmem serve --restart)
    participant OldServer as Running Server Process
    
    Dev->>NewServer: Run `dotnet tool update -g racmem`
    Dev->>NewServer: Run `racmem serve --restart`
    NewServer->>OldServer: POST /shutdown (Authenticated via token)
    OldServer-->>NewServer: Drain in-flight calls (up to 10s)...
    OldServer->>OldServer: Exit 0
    NewServer->>NewServer: Bind Port 7721 & Resume Serving
```

Command sequence:

```bash
# 1. Update global tool binary
dotnet tool update -g racmem

# 2. Trigger graceful restart
racmem serve --restart > serve.log 2>&1 &

# 3. Verify new server PID and version
racmem serve observability pid
curl -s http://127.0.0.1:7721/observability
```

---

## Connecting over HTTP directly

If your agent environment cannot spawn processes directly, connect over HTTP:

1. Launch server: `racmem serve --port 7721`
2. Read loopback token from `~/.ai-raccoon/mcp-token`
3. Send HTTP requests directly:

```bash
curl -X POST http://127.0.0.1:7721/mcp \
  -H "X-AiRaccoon-Token: $(cat ~/.ai-raccoon/mcp-token)" \
  -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"curl-test","version":"1.0.0"}}}'
```

---

## Who writes to the bank

**The server is the only process that writes to the bank** (ADR-0075). Every `racmem settings …`
command you type below runs in the CLI, but the write itself is performed by the server.

**This is invisible in normal use, with one thing worth knowing: a settings command starts the
server if it is not already running.** So the first `settings` command after a reboot takes a
moment longer than the rest, and it leaves a server running afterwards. That is deliberate — it is
the same launcher `serve` uses, with a 30-second budget.

Two commands are exceptions and still act directly:

| command | why |
|---|---|
| `serve` | it *is* the server |
| `encryption …` | it rekeys the bank file itself, and moving it is tracked separately |

`racmem model set` used to be a third exception. It is not any more — it routes through the
server like everything else, so `encryption` is now the only command that writes the bank directly.

### Changing the embedding model

`model set` is the one settings command that owes real work afterwards: changing the engine makes
every stored vector stale. It is handled as an **outbox** (ADR-0076), which is worth knowing about
because it is visible:

1. One transaction commits the new engine settings, a durable migration record, **and** marks every
   embedded row pending — so the old vectors leave the search index the moment it commits.
2. The command returns. There is no progress output; re-embedding happens in the background.
3. **While a migration is open, every tool call is refused** with `model-migration-in-progress`.
   **Budget for this: it is minutes, not seconds, on a real bank.** Measured on a 25,917-entry
   bank, the re-embed took **~6 minutes**, and the bank refused every read and write for all of it.
   Plan a model change like a maintenance window rather than a settings tweak.
   That is deliberate: the alternative is serving searches against a half-migrated bank.
4. A relay finishes the re-embed and marks the record complete. Only then does the bank serve again.

**If the server dies mid-migration, the next one finishes it** — the record survives the crash and
the startup pass picks it up. You do not need to re-run `model set`. Verified on a real bank: a
`kill -9` at 12,288 of 25,917 rows recovered on restart and finished exactly the remainder, with no
duplicates and nothing lost.

One thing that will not do what you expect: **`model set` with the engine you are already on does
nothing.** It reports success, but there is no migration, no re-embed and no refusal window —
correctly, since nothing has been made stale. The same is true of the first-ever `model set` on a
bank that never had an engine. If you are trying to force a re-embed, changing the engine to an
identical model by a different path is what actually triggers one.

The reason the old vectors are dropped at commit rather than replaced one by one: a bank holding
half one model's vectors and half another's returns quietly worse results with no error anywhere.
Dropping them degrades search to keyword-only until the re-embed lands, which is visible and
recoverable.

If the server cannot be reached, a settings command **fails loudly rather than falling back to
writing directly**, with a distinct exit code per failure shape. A write that could not be
delivered never reports success:

| Exit code | Meaning                                                                                                                                                                                                                                             |
|-----------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `13`      | `Usage.UndialablePort` — `--port` is 0 or outside 1-65535 on a path that must dial a fixed port                                                                                                                                                     |
| `17`      | `Usage.RequestRejected` — the server rejected the request as malformed (HTTP 400) for a reason the CLI pre-flight did not catch                                                                                                                     |
| `31`      | `Bank.NoBank` — no bank file exists at the resolved path; a client auto-launch refuses rather than minting one at a non-default root (F39)                                                                                                          |
| `50`      | `Server.Unproven` — the configured listener could not prove this data root's identity; no additional backend was started                                                                                                                            |
| `51`      | `Server.NoToken` — this data root holds no token, so the server on the port cannot be asked anything                                                                                                                                                |
| `53`      | `Server.RequestTokenRefused` — the server refused the loopback token — it may serve another data root                                                                                                                                               |
| `57`      | `Server.EndpointMissing` — the server predates this verb (404 on its endpoint)                                                                                                                                                                      |
| `59`      | `Server.MigrationRefused` — the settings server refused a model verb (`settings model embedding reset`, `model embedding set`) because a model migration outbox row is open (ADR-0076); every MCP tool call is refused until it finishes, and nothing changed |
| `60`      | `Reach.Unavailable` — no settings server answered at the port within the acquire budget, and none could be started there                                                                                                                            |
| `62`      | `Reach.StoppedAnswering` — a settings server was acquired but a request failed at the transport; the write certainly did not land                                                                                                                   |
| `65`      | `Reach.StartFailed` — the backend executable could not be started as a process                                                                                                                                                                      |
| `66`      | `Reach.AutoStartUnsupported` — this process cannot auto-start a backend (launched through the dotnet host, or its executable path is unknown)                                                                                                       |
| `91`      | `Internal.ServerError` — the server answered but failed with a 5xx — a server-side fault, distinct from `10` (`Usage.InvalidValue`, "you mistyped")                                                                                                 |
| `92`      | `Internal.UnusableResponse` — the server answered with a status or body the CLI cannot use                                                                                                                                                          |
| `130`     | `Ok.Sigc` — the command was cancelled before it finished (Ctrl-C / SIGTERM); the command changed nothing                                                                                                                                            |

Exit `64` remains reserved for the removed private-fallback failure.

Two categories apply to every command, not just this channel ([ADR-0107](../adr/0107-categorized-two-digit-exit-codes.md)).
Any `Usage.*` code (10-17) means a value you passed was rejected — a bad enum, an undialable
`--port`, or a 400 the CLI's own checks did not catch. Any `Internal.*` code (90-95) means the
command failed for a reason no other code names: an I/O fault, a server answer it could not use,
or a bug. `Internal` is never a bad argument, so a script can tell "fix the call" from "look at
stderr" by checking the tens digit.

**Why it works this way.** Two processes writing one SQLite file is a lock-contention problem nobody
chose; it accumulated one command family at a time. Routing every settings write through the server
removes that contention, and it is what makes the encryption rekey's connection-pool clear
meaningful — clearing a pool only affects the process doing the clearing.

---

## Tune what gets stored and what gets searched

Four settings families gate the write path, the read path and the reaper. All are bank-global
and all are stored in the `settings` table, so they survive restarts and apply to every project.

### Write-path noise filtering

Rejects machine-generated content before it reaches the bank; the rejected text is kept in the
noise store rather than discarded ([ADR-0039](../adr/0039-noise-learning-substrate-and-shadow-mode.md)).

```bash
racmem settings maintenance noise list        # enabled: True
racmem settings maintenance noise disable     # accept every write, even ones a policy would reject
racmem settings maintenance noise enable      # the default
racmem noise entries              # summarize what has been rejected — reads noise_entries, not settings
```

### Read-path query guard

<!-- trust:trustchecked kind=claim id=u-0158-queryguard-refuse date=2026-12-06 evidence="src/AiRaccoon.Core/Memory/QueryGuard/QueryGuardPolicy.cs:52" -->
Refuses a query that is itself machine output.
<!-- trust:trustchecked kind=claim id=u-0158-queryguard-warn date=2026-12-06 evidence="src/AiRaccoon.Core/Memory/QueryGuard/QueryGuardPolicy.cs:57" -->
Annotates a query that contains log-like content ([ADR-0040](../adr/0040-read-path-query-guard.md)).
<!-- trust:trustchecked kind=claim id=u-0158-queryguard-default date=2026-12-06 evidence="src/AiRaccoon.Core/Memory/QueryGuard/QueryGuardConfigKeys.cs:13" -->
The guard is armed by default.

<!-- trust:trustchecked kind=claim id=u-0158-queryguard-status date=2026-12-06 evidence="src/AiRaccoon/Setup/Cli/Commands/SettingsCommands.cs:763" -->
```bash
racmem settings search guard list             # enabled: True  shadow: False
racmem settings search guard disable          # every query runs untouched
racmem settings search guard shadow enable    # record what the guard would have done, without acting on it
```

Shadow mode is the safe way to measure your own traffic before arming anything: verdicts are
logged and then discarded, so no caller sees a refusal or an annotation.

### The sweep reaper

Deletes low-rated, aged project entries on a cadence ([ADR-0025](../adr/0025-the-sweep-reaper.md)).
On by default; shared-tier entries are exempt, and a project not in `full` access mode is skipped.

```bash
racmem settings maintenance sweep list                  # enabled: True  interval: 24 h  threshold: 0.3
racmem settings maintenance sweep disable               # the kill switch
racmem settings maintenance sweep interval-hours 168
racmem settings maintenance sweep threshold 0.55
```

### Retrieval fusion

```bash
racmem settings search list              # every parameter with its stored value or default
racmem settings search alpha 0.7         # 0..1; weights the structure vector against the content vector
```

#### The no-fusion-regression rule (off by default)

[ADR-0006](../adr/0006-rrf-parameter-optimization.md) declares that the hybrid never ranks the
expected chunk below the best single modality. It holds across the tuning queries — and
[#367](https://github.com/Arasz/racmem/issues/367) found a real bank where it does not: a chunk
ranked **1st** by keyword search alone came back **18th** under the default hybrid.

This setting enforces that rule as an ordering. It has **no tunable parameter** — it is on or off:

```bash
racmem settings search fusion list       # enabled: False  (default: False — off serves the baseline fusion)
racmem settings search fusion enable
racmem settings search fusion disable
```

**It ships off, deliberately.** The offline query corpus cannot adjudicate a fusion change —
[ADR-0072](../adr/0072-a-term-budget-for-long-queries-is-not-adjudicable.md) records a change that
was measured and *not* shipped for exactly this reason, because choosing from a three-query held-out
set is fitting noise. So enabling it is how the evidence gets collected, not a setting you are
expected to leave alone.

**When enabled it records what it changed.** Each search computes both the baseline ordering and the
adjusted one, serves the adjusted one, and writes three measurements to the `metrics` table:
whether the top result changed, how far the baseline's top result moved, and how much of the top 5
shifted. `metrics.correlation_id` joins back to `search_quality`, so a run can be scored against the
usefulness grades it produced. That extra work is why it is gated rather than always on.

Turning it off restores the previous behaviour exactly — the baseline path is unchanged when the
flag is absent or false.

### Self-instrumentation (metrics)

Controls the background writer for AiRaccoon's own performance measurements (see
[Read back performance metrics](read-performance-metrics.md)). Recording itself cannot be turned
off — these three settings only tune the writer, not whether it runs.

| Setting | Key | Default |
|---|---|---|
| Buffer capacity | `metrics.buffer-capacity.global` | `100000` measurements |
| Flush interval | `metrics.flush-interval-seconds.global` | `30` seconds |
| Hot-table retention | `metrics.retention-days.global` (best-effort — holding more is not a violation) | `28` days |

```bash
racmem settings metrics list                  # buffer capacity, flush interval, retention — with take-effect timing
racmem settings metrics buffer-capacity 2000   # takes effect on the next server restart
racmem settings metrics flush-interval 10      # takes effect on the next flush tick
racmem settings metrics retention 60           # takes effect on the next maintenance pass
```

The three knobs take effect on different cadences, and each command's own output states which:
`MetricsFlusher` re-reads the flush interval inside its periodic loop, so a change applies on the
next tick with no restart needed, but reads buffer capacity only once, at the top of its startup
loop — a change there needs the server restarted; `MetricsRetentionJob` re-reads the retention
window on every maintenance pass. `buffer-capacity` and `retention` are bounded
(`MetricsConfigKeys.MaxBufferCapacity`, `MaxRetentionDays`) — an unbounded buffer capacity is an
allocation an operator could otherwise set arbitrarily large, and an unbounded retention window
overflows the reaper's `DateTimeOffset.AddDays` arithmetic.

The buffer holds 100,000 measurements by default and flushes every 30 seconds. At that size the
drop counter is structurally zero; `metrics.buffer.fill` (the queue's live fill at drain time) and
`metrics.abandoned` (rows drained but never written) are the pressure signals that replaced it.

### Self-instrumentation (bank log)

Controls the server's error-log sink — the three `log_*` tables that arrive at schema v25 (see
[Read back the bank's error log](read-error-logs.md)). The floors are settings-table rows like
every other family, and each is read on its own schedule:

| Setting | Key | Default |
|---|---|---|
| Minimum level | `logs.minimum-level.global` (Warning, Error or Critical — `Information` is unrepresentable in this sink) | `Warning` |
| Buffer capacity | `logs.buffer-capacity.global` (ceiling `16384`) | `2048` entries |
| Flush interval | `logs.flush-interval-seconds.global` | `30` seconds |
| Hard row ceiling | `logs.max-rows.global` (rows kept in `log_entries`; the 14-day window usually bites first) | `50000` rows |

`LogFlusher` re-reads the minimum level and the flush interval once per pass, so both apply with no
restart; it reads buffer capacity once at startup, like `MetricsFlusher` does; `LogRetentionService`
reads the ceiling on every maintenance pass and again for `racmem logs prune`. There is no
`settings logs` verb yet — every settings write goes through the server
([ADR-0075](../adr/0075-only-the-server-writes-to-the-bank.md)) rather than the CLI — so absent a
row, each key falls back to the default above.

---

## Diagnose a bank's schema

`CREATE TABLE IF NOT EXISTS` is silent when an object of that name already exists with a **different
shape**. Opening a bank proves its objects *exist*; it never proves they have the right columns,
types or constraints. A bank that diverged unintentionally — an aborted migration, hand surgery, a
partial restore — keeps that shape indefinitely and fails later at query time, far from the cause.

```bash
racmem doctor                          # verifies the configured bank
racmem --data-root /path/to/dir doctor # verifies a bank elsewhere (a copy, a restore)
```

A healthy bank:

```
racmem doctor: /tmp/doctor-demo-healthy/memory.db
user_version: 17 (this binary: 17)
application_id: 1412756172 (expected: 1412756172)
memory engine: onnx-community/granite-embedding-small-english-r2-ONNX (/tmp/doctor-demo-healthy/models/granite-embedding-small-english-r2)
code engine: onnx-community/granite-embedding-small-english-r2-ONNX (/tmp/doctor-demo-healthy/models/granite-embedding-small-english-r2)
embedding threads: 5 (halved-core default)
memory rows pending: 0
code rows pending: 0
model migration: none open
doctor verifies schema shape only; it never repairs a bank
status: HEALTHY
```

The engine lines print the model each corpus embeds with, side by side — if `embedding.model` and
`embedding.codeModel` point at the same directory, that is where it shows. `memory rows pending` /
`code rows pending` count rows waiting on an engine; `model migration` reports the ADR-0076 outbox
(`none open` when settled).

The same bank with one index dropped by hand:

```
status: SHAPE MISMATCH (1 finding(s))
  - idx_entries_scope_project: missing index
```

Note what the second example shows: `user_version` is correct **and** `application_id` matches, so
neither the version ladder nor the schema digest considers anything wrong — while an index is
missing. That gap is the reason this verb exists.

**It reports; it never repairs.** A wrongly-shaped table may hold data the correct shape cannot
represent, so recreating it is a data-loss decision, not a schema decision — one for you to make
with the bank in front of you.

It opens the bank **read-only** and does not modify it, so it is safe to run against a live bank or
a backup. Exit code is `0` when healthy, non-zero on a mismatch (`34`/`35`/`31`), and `36` while a
model migration is open (schema shape is still healthy), so it composes into a script:

| Exit code | Meaning |
|---|---|
| `0` | `Ok.Success` — HEALTHY, including `model migration: none open` |
| `20` | `Key.Unresolved` — the encryption key could not be resolved |
| `23` | `Key.SecretCliNotInstalled` — the secret CLI (`bws` or `op`) is not on `PATH` or cannot be started |
| `24` | `Key.SecretCliTimedOut` — the secret CLI did not answer within its bound (5 s presence; 15 s `bws` fetch, 30 s `op` fetch) |
| `25` | `Key.SecretCliFailed` — the secret CLI ran but gave nothing usable (non-zero exit or empty output) |
| `26` | `Key.SecretNotAKey` — the Bitwarden secret or 1Password item is not a parseable OpenSSH ed25519 private key |
| `27` | `Key.SourceSidecarInvalid` — the `memory.db.source` sidecar is corrupt, names an unknown source, or is `bitwarden` or `1password` without a secret id or reference |
| `30` | `Bank.OpenFailed` — the bank could not be opened read-only |
| `31` | `Bank.NoBank` — no bank file exists at the resolved path — distinct from HEALTHY, so a wrong `--data-root` is never mistaken for a healthy bank. A client auto-launch (the proxy, a settings verb) returns the same code when it refuses to mint one at a non-default root |
| `32` | `Bank.Corrupted` — the bank file exists but is not a SQLite database — corrupt, or not readable with the resolved encryption key; restore it from a backup or check `--data-root` |
| `33` | `Bank.Busy` — the bank is locked or busy (another process holds it); retry |
| `34` | `Bank.SchemaMismatch` — SHAPE MISMATCH: the bank's actual schema differs from this binary's DDL |
| `35` | `Bank.SchemaNewerThanBinary` — the bank's `user_version` is newer than this binary supports |
| `36` | `Bank.MigrationOpen` — MODEL MIGRATION OPEN: an embedding-engine re-embed is in progress; every MCP tool call is refused until it finishes (ADR-0076). Only reported when the schema shape is healthy (`34`/`35` take precedence), so `exit == 36` is itself a positive statement that the shape is clean. Scripts that want the old semantics test `rc == 0 || rc == 36` |

If the bank is encrypted and the passphrase cannot be resolved, that is reported as a *read* failure
and is distinguishable from a shape problem — a locked bank is not a broken one.

## Repair chunk ordering on an existing bank

`chunk_index` records where a chunk sits **in its document**. Until 1.23.0 it was derived from row
insertion order instead, and ingest only ever inserted — so a paragraph edited into the *middle* of a
watched file was numbered *last*. Measured on a real 25,995-entry bank: 908 of 1,343 source files had
been re-ingested incrementally, and every one checked was out of document order.

That matters because the adjacent-chunk boost ([ADR-0005](../adr/0005-source-affinity-ranking.md))
tests whether two results are neighbours. Wrong ordering means it rewards chunks that are not.

New ingests are correct from 1.23.0 onward. Rows already in your bank are not — repair them
explicitly:

```bash
racmem repair chunk-index            # dry run: reports what it would change, writes nothing
racmem repair chunk-index --apply    # performs the repair
```

**Nothing repairs itself.** This is not in the maintenance job list, so upgrading does not silently
rewrite your bank — you choose when it runs, and the default is a report.

It is **UPDATE-only**: it never inserts or deletes a row. A file's own rows take their document
positions; a `add_memory` note that cites the file keeps its place after them, and every row's
`total_chunks` becomes the number of rows sharing that file. Where a file row's position genuinely
cannot be known (the source file has been moved or deleted, or the row's text is no longer where its
position puts it) it sets `chunk_index = -1`, meaning *position unknown*, rather than guessing. The
ranker skips those rows when testing adjacency instead of treating `-1` as a neighbour of `0`.

### Rows from an older chunker keep their order

The repair re-chunks each source file with the **current** chunker and matches rows by content hash.
This project has changed chunk boundaries several times ([ADR-0036](../adr/0036-engine-aware-chunk-token-budget.md),
[ADR-0048](../adr/0048-a-chunk-is-a-well-formed-markdown-fragment.md), [ADR-0120](../adr/0120-chunk-boundaries-fall-on-whitespace.md)),
so on a bank with any history most rows were cut by an older chunker and match nothing it writes today.

Those rows are not wrong. Their stored numbering came from the file, in document order, and the file
has not moved them since. So when a file's stored positions run 0..n-1 and the rows the current
chunker does reproduce sit in document order, the repair keeps that numbering
([ADR-0123](../adr/0123-chunk-index-repair-keeps-a-valid-stored-order.md)). It still checks each kept
row against the file. It looks for every row's text in the file (line endings read the way the
chunkers read them) and keeps the longest run of rows whose text appears in stored order; a row whose
text left the file, moved, or survives only somewhere its position cannot be goes to `-1` on its own.
Every other row keeps its exact position, so a `-1` leaves a hole rather than shifting its neighbours.

Measured on a snapshot of a real 4,027-file bank:

| | before 1.53.9 | 1.53.9 |
|---|---|---|
| rows marked position-unknown (`-1`) | 23,459 | 742 |
| rows repositioned | 2,797 | 21 |

The dry run also reports a third number: rows whose position is already right but whose
`total_chunks` is not. Fixing those changes nothing about adjacency.

A dry run on a large bank can take minutes; the command waits for the server's answer (Ctrl-C to
stop it) rather than giving up after a fixed time.

So: **run the dry run, read the numbers, and decide.** A row the repair marks `-1` loses its
adjacency signal. If that is a large share of a file, re-ingesting it under the current chunker is
the thorough fix: that is what
[`repair reingest`](#re-ingesting-files-chunk-index-repair-could-only-mark-unknown) below does, and
this repair is not a substitute for it.

Run it against a **copy** first if you want to see the scale of the change on your own data:

```bash
racmem --data-root /path/to/copy --port 7799 repair chunk-index
```

## Re-ingesting files chunk-index repair could only mark unknown

`repair chunk-index` never guesses: a row an older chunker produced keeps its stored position only
while its text still sits where that position puts it, and gets `chunk_index = -1` otherwise. `-1`
is honest, but it leaves those chunks with no adjacency signal at all. `repair reingest` is the
thorough fix: it re-ingests the file itself under the current chunker, so every chunk gets a real
position. It also re-chunks files whose older rows `repair chunk-index` kept, because it targets
every file with a row the current chunker cannot reproduce by hash.

```bash
racmem repair reingest            # dry run: reports what it would re-ingest, changes nothing
racmem repair reingest --apply    # performs the re-ingest
```

**When to reach for this instead of `repair chunk-index`.** Use `repair chunk-index` first — it is
cheap (a pure `UPDATE`) and fixes every row it can. Reach for `repair reingest` only for the files
`repair chunk-index`'s dry run left at `-1`, or when you want every chunk cut by the current
chunker rather than kept in an older chunker's order. It targets exactly that subset: a source
file that still exists on disk with at least one stored row the current chunker cannot reproduce by
hash. A `add_memory` entry that merely cites a file as its source, and a row whose source file is
gone, are never touched — there is nothing to re-ingest from either.

**Per-row metadata is discarded for every row it replaces, on purpose.** Re-ingesting deletes a
file's chunks and re-inserts them under the current chunker, which cuts new chunk boundaries, so the
new chunks hash differently from the old ones. There is no 1:1 row to carry `rating`, `access_count`,
or `last_accessed_at` onto — this is an accepted consequence of a real re-chunk, not a bug, and there
is deliberately no fuzzy carry-over. Both the dry run and `--apply` print how many rows this affects
before it happens.

**Cost.** Re-ingesting re-embeds every affected chunk. On a large bank this can be thousands of
chunks; the dry run reports the scale (files, rows, chunks to embed) before you commit to it.
Embedding is left pending after `--apply` commits, the same way the file watcher's own replace does —
run `embed_deferred_entries` afterward rather than holding the bank's write lock through the embedding
engine.

## Related documentation

- [ADR-0020: Always-on HTTP stdio proxy](../adr/0020-always-on-http-stdio-proxy.md)
- [ADR-0022: Authenticated loopback restart](../adr/0022-authenticated-loopback-restart.md)
- [Security threat model](../../SECURITY.md)
