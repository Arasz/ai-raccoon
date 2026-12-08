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

`src/AiRaccoon/Setup/McpServerSetup.cs:126-145` calls `.WithTools([...10 types])`,
`.WithTools<DecisionTools>()` and `.WithPrompts<MemoryPrompts>()`. The C# SDK derives the
advertised capabilities from the handlers those calls register, and always advertises
`logging`. No `.WithResources*` call exists in the repository's history
(`git log --all -S'WithResources' -- src` is empty). So the advertised set is exactly the
implemented set.

### F2 — Empty capability objects are the correct wire shape [READ]

The MCP schema gives `logging` no parameters at all; the C# SDK's own type says so
("This class is intentionally empty as the Model Context Protocol specification does not
currently define any parameters" — `ModelContextProtocol.Core.xml`, `LoggingCapability`).
`tools` and `prompts` carry only an optional `listChanged`, defaulting to false. This server
registers a fixed tool and prompt list at startup and sends no `notifications/*/list_changed`,
so `{}` states the truth. Writing `"listChanged": false` explicitly would add JSON without
changing meaning.

### F3 — Version skew is not the cause; it is a separate observation [MEASURED]

The pasted event carries `serverInfo.version` `4.0.2.0`. The installed tool is 5.0.0
(`racmem --version` → `5.0.0+37adcc85…`), its `/observability` endpoint reports the same, and a
fresh stdio handshake against `~/.dotnet/tools/racmem` returns the identical
`{"logging":{},"prompts":{},"tools":{}}` with `serverInfo.version` `5.0.0.0`. The capability
set did not change between 4.0.2 and 5.0.0: `git diff v4.0.2..HEAD` on `McpServerSetup.cs`
only renames tool classes.

### F4 — Nothing asserts the advertised capability set [READ]

`rg -n "capabilit" src tests` finds no production code and no test that inspects the server's
own capabilities. The closest test, `tests/AiRaccoon.Tests/Integration/ProxyForwardTests.cs:169-177`,
compares the proxy's capabilities to the backend's — equality between two copies of the same
derivation, so a change to the set moves both sides and the test stays green. The gap is real.

### F5 — Where a new test must live to gate a merge [READ]

`tests/AiRaccoon.Tests/TestCategories.cs:9-13`: a `Speed=Nightly` test "can go red on main
without any gate seeing it". Every E2E-class test today is Nightly, including
`McpServerToolSurfaceE2ETests`. The three required lanes are `Speed=Fast`, `Category=bdd` and
`Speed=Slow`, and `build-slow` ("Slow tests (integration + E2E)", `.github/workflows/build.yml:319-324`)
runs on every code-changing PR. A capability-contract test therefore belongs in the `Slow`
lane, or it reintroduces the same gap it exists to close.

## Hypothesis to falsify in implementation

The test must be able to fail. Planned mutation: remove `.WithPrompts<MemoryPrompts>()` from
`ConfigureMcpServer` and watch the assertion go red, then restore it. If that does not redden
the test, the test is not a gate.
