# The advertised MCP capability contract — research record

Task: `air-advertised-mcp-capability-contract-test`. Date: 2026-12-08.

## The report

A client transport log showed this initialize result:

```json
{"result":{"protocolVersion":"2025-11-25",
 "capabilities":{"logging":{},"prompts":{},"tools":{}},
 "serverInfo":{"name":"AiRaccoon","version":"4.0.2.0"}, ...}}
```

Two claims to test: the capability set is wrong, and the three capability objects are empty.

## Findings

### F1 — The capability set is produced from registration calls, not configured [READ]

`src/AiRaccoon/Setup/McpServerSetup.cs:124-144` calls `.WithTools([...10 types])`,
`.WithTools<DecisionTools>()` and `.WithPrompts<MemoryPrompts>()`. The C# SDK derives the
advertised capabilities from the handlers those calls register, and always advertises
`logging`. No `.WithResources*` call exists in the repository's history
(`git log --all -S'WithResources' -- src` is empty). So the advertised set is exactly the
implemented set.

### F2 — Empty capability objects are the correct wire shape [READ]

The MCP schema gives `logging` no parameters at all; the C# SDK's own type says so
("This class is intentionally empty as the Model Context Protocol specification does not
currently define any parameters" — `ModelContextProtocol.Core.xml`, `LoggingCapability`).
`tools` and `prompts` carry only an optional `listChanged`, which this server never sets:
`ConfigureTools`/`ConfigurePrompts` leave it null and the capability setters never fill it in.
This server registers a fixed tool and prompt list at startup and sends no
`notifications/*/list_changed`, so `{}` states the truth. Writing `"listChanged": false`
explicitly would add JSON without changing meaning.

### F3 — Version skew is not the cause; it is a separate observation [MEASURED]

The pasted event carries `serverInfo.version` `4.0.2.0`. The installed tool is 5.0.0
(`racmem --version` → `5.0.0+37adcc85…`), its `/observability` endpoint reports the same, and a
fresh stdio handshake against `~/.dotnet/tools/racmem` returns the identical
`{"logging":{},"prompts":{},"tools":{}}` with `serverInfo.version` `5.0.0.0`. The capability
registrations did not change between the two releases: `git diff v4.0.2..HEAD --
src/AiRaccoon/Setup/McpServerSetup.cs` renames and replaces tool classes (`SweepTools`,
`SyncTools`, `PromotionTools` → `UpdateMemoryTools`, `MaintenanceTools`) and adds endpoint maps,
but keeps `.WithTools(...)`/`.WithTools<DecisionTools>()`/`.WithPrompts<MemoryPrompts>()`, which
is what the advertised set derives from.

### F4 — Nothing asserts the advertised capability set [READ]

`rg -n "capabilit" src tests` finds no MCP capability code and no test that inspects the
server's own capabilities (the token occurs elsewhere — `LazyServerSettingsStore`, `NodePlacement`
— never on an advertised capability). The closest test, `tests/AiRaccoon.Tests/Integration/ProxyForwardTests.cs:169-177`,
compares the proxy's capabilities to the backend's — equality between two copies of the same
derivation, so a change to the set moves both sides and the test stays green. The gap is real.

### F5 — Where a new test must live to gate a merge [READ]

`tests/AiRaccoon.Tests/TestCategories.cs:9-13`: a `Speed=Nightly` test "can go red on main
without any gate seeing it". Every E2E-class test today is Nightly, including
`McpServerToolSurfaceE2ETests`. The three required lanes are `Speed=Fast`, `Category=bdd` and
`Speed=Slow`, and both Fast and Slow run on every code-changing PR (`build-fast`
`.github/workflows/build.yml:155-169`, `build-slow` `:319-324`). The test therefore belongs in
`Fast` or `Slow`, never `Nightly`.

Settled after the plan review (architect, d-26): `Fast` is the cheaper lane and matches the two
in-folder precedents that use the same fixture (`UnknownToolCallTests`, `ToolRefusalsTests`).
`Category=bdd` is the only lane that selects on Category, so `Integration` is descriptive.

## Hypothesis to falsify in implementation

The test must be able to fail. Planned mutation: remove `.WithPrompts<MemoryPrompts>()` from
`ConfigureMcpServer` and watch the assertion go red, then restore it. If that does not redden
the test, the test is not a gate.

## Measured results (2026-12-08, after implementation)

Test: `tests/AiRaccoon.Tests/Integration/Mcp/AdvertisedCapabilitiesTests.cs`, `Category=Integration`
+ `Speed=Fast`. It starts `RealMcpServerFixture` (production host over loopback HTTP) and reads
the raw `initialize` reply: SSE `data:` parsed as JSON, never the typed client object. The reason
is the client's view, not the stateless filter: the body is already empty because the SDK's
capability setters leave `listChanged` null, so an in-memory transport would carry the same
bytes but skip the real `MapMcp` request path and the production transport profile
(`options.Stateless = true`, `src/AiRaccoon/Setup/McpServerSetup.cs:167`). It also asserts the
negotiated `protocolVersion`, so a future SDK default revision cannot redden the capability
clauses for a reason they do not name.

Both mutations reddened the test and both reverts went green:

- adding `ServerCapabilities { Resources = new ResourcesCapability() }` produced
  `["logging","prompts","resources","tools"]` and failed the key-set clause;
- deleting `.WithPrompts<MemoryPrompts>()` produced `{"logging":{},"tools":{}}` and failed the
  presence clause.

`dotnet build`: 8 projects, 0 errors, 0 warnings. The class passes under `Speed=Fast` and is
selected by neither `Speed=Slow` nor `Speed=Nightly`; those two filters exit 8 ("No tests ran")
with 0 tests, which is the intended result, not a pass.

## Can the server emit non-empty capability objects? [MEASURED]

Asked after the first round: a client may read capability *bodies* to decide what the server
offers. Two probes, each run against the production host via the new test and then reverted:

1. Setting `options.Capabilities = new ServerCapabilities { Tools = new ToolsCapability {
   ListChanged = false }, Prompts = new PromptsCapability { ListChanged = false } }` while
   `Stateless` stays `true`: the wire still carried `{"logging":{},"prompts":{},"tools":{}}`.
   The SDK's advertised-capability copy nulls `ListChanged` whenever the transport has no
   session, so an explicit `false` is stripped too.
2. Flipping `options.Stateless` to `false`: the wire carried
   `{"logging":{},"prompts":{"listChanged":true},"tools":{"listChanged":true}}`. That `true` is
   the SDK's stateful default, and this server sends no `notifications/*/list_changed` — the
   claim would be false.

So on the current transport the empty body is what the SDK permits, and `logging` has no members
to add in any case. Emitting more would mean either dropping stateless mode (a session/transport
change with its own decision record) or claiming notifications the server does not send. A client
that detects the tool surface from capabilities should test for the presence of the `tools` key,
which this server always sends, and read the tools themselves from `tools/list`.
