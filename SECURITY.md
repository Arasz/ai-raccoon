# Security policy

## Reporting a vulnerability

**Do not open a public issue for a security problem.**

Report privately through GitHub's [private vulnerability reporting][pvr] (the
**Security -> Report a vulnerability** tab) once this repository is hosted there. If
private reporting is unavailable, email **araszkiewiczrafal@gmail.com** with
`racmem security` in the subject.

### What to include

- What an attacker can do, and what they need in order to do it (a malicious MCP client?
  a crafted tool argument? a hostile package in the local NuGet feed?).
- The affected file and, where possible, a failing test or a reproduction command.
- The version — the repo-root `VERSION` file, or the commit.

### What to expect

This is a **one-maintainer project**. There is no on-call rotation and no guaranteed
response time. Realistically: best effort, typically an acknowledgement within a week,
and a fix released as a normal version bump.

## Supported versions

Only the **latest tagged release** (the version currently live on nuget.org) is
supported. Fixes ship forward; there are no backports to older tagged versions.

## What this project actually is, security-wise

AiRaccoon is a **local MCP server process**. There is no hosted service, no account, and no
network surface beyond an optional localhost HTTP endpoint. The honest threat model is:

| Surface                    | What it does                                                                                                                                                                            | Who controls the input                        |
|----------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-----------------------------------------------|
| proxy transport (default)  | Reads MCP JSON-RPC from the client's stdin and forwards every message to a running racmem server over loopback HTTP: a **proven** listener on the configured port is attached to, confirmed connection refusal permits startup on that port, and an unproven listener causes refusal without another backend (ADR-0128). Opens no bank, mints no identity key, runs no tool. The only stdio shape left is this proxy wire: the `stdio` transport value was removed outright (ADR-0104) | The MCP client that launched the process      |
| `serve` HTTP endpoint (autostarted) | Serves MCP over Streamable HTTP at `/mcp` on `localhost`. **Guarded by a loopback token** read from the bank state directory (`<data-root>/mcp-token`, or `<data-root>/.ai-raccoon/mcp-token` for a project-scope install; 0600 — ADR-0106/F49), presented as `X-AiRaccoon-Token` or `Authorization: Bearer`; on the default **proxy path** the proxy supplies it itself, so no client config carries a secret there — a client connected **directly** to this endpoint, bypassing the proxy, does carry one (e.g. in `~/.claude.json` or `~/.hermes/.env`) | Any local process that can read the token file |
| `/identity/prove` endpoint (HTTP mode) | Pre-token challenge-response on the same loopback port as `/mcp` (ADR-0106, wire v1). The caller sends a fresh 32-byte nonce, the root fingerprint it expects and the key id; the listener answers only if it holds this root's `identity-key` (ECDSA P-256, bank state directory, 0600), signing a bounded transcript that binds nonce, key id, root and the port the caller actually dialled. Allowlisted through the token gate by design — it discloses a signature, never a secret — and a root mismatch is refused without signing or echoing the fingerprint. Bounded and rate-limited (8 KB bodies, 4 in flight, 503 beyond) | Any process that can reach the listening port |
| bare `--transport http` | Parses but launches the proxy like any bare run (ADR-0104). There is no ungated direct launch anymore | The MCP client that launched the process |
| `/observability` endpoint (HTTP mode) | Returns the server's PID, binary version and OTLP export state on the same loopback port as `/mcp`                                                                          | Any process that can reach the listening port |
| `/shutdown` endpoint (`serve` only) | Stops the server gracefully for `serve --restart` (ADR-0022). POST only, **guarded by the same loopback token as `/mcp`**, and mapped only on token-gated `serve` hosts | Any local process that can read the token file |
| OTLP export (opt-in)       | Exports metrics and traces to the collector named by `OTEL_EXPORTER_OTLP_ENDPOINT`; off entirely when that variable is unset                                                           | Whoever sets the environment variable for the server process |
| Memory tools (29 tools)    | Read/write/search/manage the SQLite memory bank and the indexed code corpus; watch files/directories; begin/consolidate/discard workspaces; run degradation sweeps; sync to a cloud object store (S3 or Azure Blob) | The calling MCP client                        |
| NuGet package / local feed | Ships the built tool via `dotnet pack` and the local `.nupkg-local/` feed                                                                                                               | The pack/push commands and feed contents      |
| Embedded ONNX model        | Runs `granite-embedding-small-english-r2` (fp16) inference in-process for local embeddings, serving both the memory and code corpora (~97 MB, bundled; ADR-0108, GPU-first where available) | The model file shipped with the binary        |
| Cloud sync (opt-in)        | Pushes/pulls VACUUM snapshots to/from a cloud object store (S3-compatible or Azure Blob)                                                                                                | Credentials from the bank's settings table    |
| SQLite encryption (opt-in) | Transparent page-level encryption via SQLite3MC (SQLite3MC.PCLRaw bundle, default cipher chacha20/sqleet); FTS5 and vec0 work unchanged                                              | Passphrase from `AIRACCOON_DB_PASSPHRASE`, or an ed25519 SSH key from Bitwarden Secrets Manager via `racmem encryption bitwarden` (HKDF-derived; ADR 0012) |

**The dangerous direction is the client that launches the process.** The proxy child
inherits the privileges of whatever starts it and trusts the protocol messages it reads —
a malicious client can invoke tools, and anything a tool does runs with the server's
privileges.

**The HTTP endpoint is no longer opt-in, so a token replaces that mitigation.** Until
ADR-0020, this paragraph read "keep the HTTP endpoint opt-in and loopback-only" — an
unauthenticated `localhost` listener is reachable by any local process, and being opt-in
was half the defence. The proxy starts a server whenever a client launches it and none is
listening — connecting is enough, no tool call required — so that half is gone.
In its place, `serve` mints a random token into the bank state directory
(`<data-root>/mcp-token`, or `<data-root>/.ai-raccoon/mcp-token` for a project-scope
install; 0600 — ADR-0106/F49) before it binds and requires it on `/mcp`. That is a bar,
not a boundary: it raises the reach from
"any local process" to "any process that can read that file", which on a single-user
machine means anything running as you. `/observability` stays unauthenticated by design —
it returns a PID and OTLP on/off, nothing that touches the bank, and discovery depends on
it (ADR-0008).

**The default launch attaches or starts — and only ever to a listener that proves
identity.** The proxy used to dial the configured port and treat any listener answering
`/mcp` with a JSON-RPC body as the backend, so a local process that bound the port first
received the token and every tool payload (F70). ADR-0105 answered that by never
attaching; ADR-0106 restores attach-or-start and answers it by **proof**: `serve` mints a
per-root ECDSA P-256 `identity-key` into the bank state directory, and a listener must
demonstrate possession of it over `POST /identity/prove` — a fresh caller nonce signed
together with the root fingerprint, the key id and the port the caller dialled — before
any secret reaches it. [ADR-0128](docs/adr/0128-refuse-unproven-backend-without-private-fallback.md)
retains that proof and removes automatic private fallback. A proven listener is attached
to without spawning anything. Only confirmed connection refusal permits startup on the
configured port, and the launcher checks again before starting. An inconclusive probe
never authorizes startup, but valid proof can still permit attachment. Failed proof,
including after a shared start, causes refusal with exit `50` (`Server.Unproven`) and
never another launch. Reopening and server-routed CLI commands use the same policy.
Proof is required before acquisition sends credentials and before `serve --restart`'s
shutdown POST. The proxy closes its sessions at exit and leaves shared servers running
under their idle watchdog; it has no private backend to stop.
`--attach` no longer exists: passing it, in either the root or the `serve` spelling, is an unrecognized argument (exit `11`, `Usage.Unparseable`).
The same proof rule governs the server-routed CLI commands (`settings …`, `model …`,
`watch registered`, `noise entries`, `repair`, …).

**The invariant is *zero secret bytes*, not zero requests.** The acquire probe
(`POST /mcp` with a bare body) and the bounded nonce challenge do reach an unproven
listener; neither carries a secret. The proof bounds and shrinks the window between
"the listener proved" and "the token was sent", and does not close it: the token rides
its own later connections, so a listener that passes the proof and then changes hands in
that window is a residual (ADR-0106 residual 2).

**A mistyped `--data-root` no longer mints anything.** Client auto-launches (the proxy,
and the server-routed settings verbs) refuse an empty, non-default root before they probe
or spawn: exit `31` (`Bank.NoBank`), zero files, so a typo cannot bootstrap a bank, token
and identity key under a stray directory (F39, ADR-0106). The default root keeps its bootstrap, and
`serve`, `encryption` and `doctor` still create a bank where they are pointed.

**The token now also authorises stopping the server (ADR-0022).** `serve --restart` cycles
the running backend by asking it to stop over `POST /shutdown`, so a token holder can shut
memory down as well as call tools. That is a small addition to an already-large authority:
the same token already reaches `delete_memory` and `trigger_maintenance(action=memory_cleanup)` across the whole bank, and
the proxy starts a new backend on the next call. The endpoint is POST-only, and — the part
that actually keeps a browser out — it requires the `X-AiRaccoon-Token` header: a
cross-origin `POST` can be a CORS *simple request* and reach the port unpreflighted, but it
cannot carry a custom header without a preflight, and that preflight fails. It goes through
the same `FixedTimeEquals` comparison as `/mcp`, answers every unauthorised call identically whether
the header is absent, the wrong length or simply wrong, and is **not mapped at all** on a
host with no token. `serve --restart` itself no longer reads or sends that token to a
listener that merely answers `/observability` with the racmem name: the join review
measured the handover. Since ADR-0106 a bare cycle requires the listener to prove its
per-root identity first — a different root's server is refused — and an unproven holder
gets no token and earns exit `50` (`Server.Unproven`) with a line naming the manual stop.

**One known gap, stated rather than implied, and one retired.** The ungated
direct `--transport http` launch this section used to warn about is gone: a bare
`--transport http` now proxies, and every HTTP endpoint is a token-gated `serve`
host, so that listener no longer exists to be left open. What remains is platform:
`UnixFileMode` is POSIX-only: on Windows the token file **and the identity key** inherit
the state directory's ACL rather than being owner-only, and the identity key is plaintext
even when the bank is encrypted — a state-directory backup carries the trust anchor along
with the data (ADR-0106 residual 7).

**Access modes provide a defence-in-depth layer:** `ro` mode allows only reads *of entry
content*; `rw` (default) adds writes; `full` enables destructive operations (delete, sweep,
forget). Per-project modes override the global setting, stored in the bank's `settings` table.

**`ro` is not literally read-only.** `query` is gated `Read`, and it updates
`access_count`, `last_accessed_at` and `rating` on the rows it returns — including rows in the
shared tier, which belong to no single project. `rating` is the sweep's deletion input, so search
traffic from a project pinned to `ro` still influences what the sweep later removes. Treat `ro` as
"cannot add or destroy content", not as "writes nothing". The same holds for the MCP
`readOnlyHint` that `query` and `get_entry` declare: it states that the call cannot change memory
content, scope, TTL or integration state, and it does not cover these usage fields (ADR-0162,
amended 2026-12-07).

**Access mode is a per-project setting, not a per-caller permission.** It resolves the mode of the
project the caller *names*; nothing in the tool surface carries caller identity. It limits what a
cooperating client can do by accident, not what a hostile one can do on purpose.

**Path-reading tools are contained by the declared scope.** `ingest` and `add_watch` take
a caller-supplied path, and the
server reads it with its own privileges — without containment, a malicious client could
read any file the process can and turn it into searchable memory that cloud sync may then
push. All three refuse a path outside `ingest.scope.<project>` (falling back to
`ingest.scope.global`), and the scope is **empty by default**, so a project refuses every
path until an operator declares one with `racmem settings security scope add`. Containment is
enforced in the store, not in the tool layer, so the CLI and the file watcher are bound by
it too.

### What leaves the process when OTLP export is on

Spans carry `project_id` in **plaintext**, alongside `tool`, `result`, `error_type`,
and duration (`src/AiRaccoon/Observability/ToolExecutionActivity.cs`).

Metrics differ by meter, and the difference matters:

| Meter | Carries `project_id`? |
|---|---|
| `AiRaccoon.MemoryTools` (tool calls) | **Partially** — the `ai_raccoon.tool.invocations` counter carries it; the `mcp.server.operation.duration` histogram does not (`ToolCallMetrics.RecordInvocation`) |
| `AiRaccoon.PromotionQueue` | **Yes**, on four of its seven instruments — the queued/evicted/promoted/discarded instruments: `evicted`/`promoted`/`discarded` via `PromotionQueueMetrics.RecordEviction`/`RecordPromoted`/`RecordDiscarded`, `queued` via the observable counter that `RecordSnapshot` publishes. The wait-seconds histogram and the capacity gauge carry no project tag |
| `System.Runtime` (built-in) | No — process-level GC/CPU/memory only |

Instrument names above are the current OTel-convention names; the single source of truth
is `src/AiRaccoon/Observability/OtlpNames.cs`.

So project names reach a collector through more than just trace spans: the
tool-invocation counter and four of the promotion-queue instruments carry
`project_id` too. In both cases the tag is dropped on the paired histogram —
counters and histograms get the same treatment on this dimension. There is a
second, non-privacy cost to the metric channel — `project_id` is unbounded, so
each distinct project becomes its own time series, on both meters. That is
free over EventPipe locally, but a hosted collector generally bills per series.

**Memory content never leaves.** No entry text, no search queries, no file contents,
no embeddings — only the scope name (`project_id`) and call-shape telemetry (which
tool, how long, success or failure). If your first worry on reading this is "is my
memory bank being shipped to a collector" — it is not.

**One exception to "content never leaves", and it is not entry text.** When a tool call fails,
the span carries `exception.message` and `exception.stacktrace`. Some refusal messages interpolate
the caller-supplied path — `PathOutsideScopeException` renders `Path '<absolute path>' is outside
the ingest scope.` — so an **absolute filesystem path** can reach the collector, directory names
included. No entry content, no query text, no file contents.

**Refused search queries stay with their sender.** When the query guard refuses a
machine-output-shaped query, the error result echoes the query text back to the caller who
sent it — but the server's own channels get a fingerprint instead (policy name, query length,
content hash). No log line and no span carries the refused text.

The exposure this creates is: whoever can read your collector learns your **project
names**, any absolute paths that appear in refusals, and your usage pattern. Do not use a project id that is itself sensitive (a
client name, an unreleased codename) if you point `OTEL_EXPORTER_OTLP_ENDPOINT` at a
shared team or third-party vendor collector.

For completeness: `project_id` already appears in plaintext in the server's own
stderr log (`serve.log`, when redirected per the README's
`racmem serve > serve.log 2>&1 &` pattern) regardless of whether OTLP export is
on — e.g. `PromotionQueueService.Log.Proposed`
(`src/AiRaccoon.Infrastructure/Promotion/PromotionQueueService.cs:179`,
`"Propose for {ProjectId}: ..."`) and `ExtractionHostedService.Log.Pass`
(`src/AiRaccoon.Infrastructure/Extraction/ExtractionHostedService.cs:156`,
`"Extraction pass for {ProjectId} ({Mode}): ..."`). OTLP export is not a new class of
disclosure for this value — this is precisely why no hashing is applied before export
(ADR 0009).

The `/observability` endpoint discloses the server's PID and, since ADR-0022, the
binary version it is running — unauthenticated, on loopback. Neither is a secret, and
both are what makes a running server diagnosable at all: ADR-0008's PID discovery and
`serve --restart`'s check that an update actually took. The cost is that any local
process learns which build is serving, and therefore which published version's known
issues apply. Kept open deliberately, because gating it would break discovery for
exactly the case it exists for — a server whose data root the caller does not know.

## What is deliberately not here yet

State plainly, so nobody assumes coverage that does not exist:

- **No automated security scanning.** CI (`.github/workflows/build.yml`) runs the fast,
  BDD and slow test tiers on every PR and every push to `main`; the `Speed=Nightly` tier
  runs only when a PR carries the `run-nightly-gates` label or is triggered manually
  (`workflow_dispatch`); there is no cron-scheduled nightly run. None of these tiers is a
  security scan: no CodeQL, no Dependabot, no gitleaks. Secrets are kept out by review
  and by the "no hardcoded secrets" invariant in [`CLAUDE.md`](CLAUDE.md) — verify with
  a manual scan (`grep -riE 'api[_-]?key|secret|password' src tests`) before any push.
- **Releases are automated past a human gate, not manual.** The version lives in a
  single top-level `VERSION` file (`Directory.Build.props` reads it into every csproj); a
  push to `main` that changes it (`.github/workflows/release.yml`) tags the commit and cuts
  a GitHub release automatically. Publishing the NuGet package (`publish.yml`) still waits
  on a manual approval under the `production` environment before it pushes.

## Out of scope

- Vulnerabilities in the [ModelContextProtocol C# SDK](https://www.nuget.org/packages/ModelContextProtocol)
  or the .NET runtime — report those to their maintainers.
- Vulnerabilities in the MCP clients (VS Code, Copilot, Claude, …) — report upstream.
- Anything requiring you to already have write access to this repository or to the
  machine it runs on.

[pvr]: https://docs.github.com/en/code-security/security-advisories/guidance-on-reporting-and-writing-information-about-vulnerabilities/privately-reporting-a-security-vulnerability
