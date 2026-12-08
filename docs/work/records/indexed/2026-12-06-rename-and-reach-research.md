# Research: renaming ai-raccoon for reach, and how to grow its use

**Date:** 2026-12-06
**Question:** Should ai-raccoon take a more on-trend name, can old and new NuGet ids live side by side, and what do comparable agent-memory tools do that gets them found and used?

```chart:bars
title: GitHub stars, agent-memory projects (2026-12-06)
claude-mem: 121942
mem0: 70119
OpenViking: 43262
cognee: 33862
graphiti: 33340
supermemory: 32089
serena: 31997
letta: 25665
Memori: 18137
byterover-cli: 4942
basic-memory: 4857
LongMemory: 4613
mcp-memory-service: 2188
iwe: 1866
```

## Findings

### F1 — Star counts of 15 known agent-memory projects [MEASURED]

claude-mem 121,942; mem0 70,119; OpenViking 43,262; cognee 33,862; graphiti 33,340; supermemory 32,089; serena 31,997; letta 25,665; Memori 18,137; byterover-cli 4,942; basic-memory 4,857; LongMemory 4,613; mcp-memory-service 2,188; iwe 1,866; memory-bank-mcp 925.

**Evidence:** `gh api repos/<owner>/<repo> --jq .stargazers_count`, run 2026-12-06 on the dev Mac. The 15 repos are a hand-picked list of known projects; `gh search repos "mcp memory" --sort stars --limit 25` only surfaced repos under 100 stars.

### F1b — Names split about evenly between memory-word names and short coined words; no "ai-" prefix [INFERRED]

From F1's hand-picked sample, not a full census. In the top ten by stars, 4 carry a memory word (claude-mem, mem0, supermemory, Memori) and 6 are coined (OpenViking, cognee, graphiti, serena, letta, byterover-cli). Below that, descriptive names dominate (basic-memory, LongMemory, mcp-memory-service, memory-bank-mcp). Both shapes are short; none starts with "ai-". So the data supports either a descriptive name or a short coined brand. What "ai-raccoon" lacks under both shapes: it is not short, and it says neither "memory" nor "MCP", so a list reader cannot tell what it does.

### F2 — On NuGet, ai-raccoon already leads its niche by downloads, but does not rank for plain "memory" queries [MEASURED]

`ai-raccoon` 3.0.1 has 29,222 total downloads over 149 versions; the next McpServer-type memory package is MemoryLens.Mcp at 5,030. For the free-text queries `mcp memory`, `agent memory` and `memory`, ai-raccoon is not in the top 20. Its PackageTags already contain `mcp`, `agent-memory`, `memory` (`src/AiRaccoon/AiRaccoon.csproj:14`), so tags are not the gap; the id and title carry weight that tags do not.

**Evidence:** `https://azuresearch-usnc.nuget.org/query?q=packageid:ai-raccoon`, `?q=memory&packageType=McpServer&take=50`, and `?q=<term>&take=20`, fetched 2026-12-06.

### F3 — Download counts include our own CI and dev installs, so 29k is an upper bound on real users [INFERRED]

From F2's 149 versions in about four months and the project's release and manual-checklist flow that installs each version (memory notes on release gates and checklist runs). The external share is unknown.

### F4 — Renames are common and survivable in this space [MEASURED]

`CaviraOSS/OpenMemory` now resolves to `CaviraOSS/LongMemory`; `campfirein/cipher` resolves to `campfirein/byterover-cli`. Both still hold 4.6k and 4.9k stars after the rename. GitHub redirected the old paths in the API call.

**Evidence:** `gh api repos/CaviraOSS/OpenMemory` and `gh api repos/campfirein/cipher` returned the new `full_name`, 2026-12-06.

### F5 — This project has renamed its NuGet id once already, from arasz.ai-raccoon to ai-raccoon [MEASURED]

`arasz.ai-raccoon` 1.0.7 is deprecated with reason `Legacy`, alternate package `ai-raccoon` (range `*`), message "Target package id was freed (unblocked) by nuget support". It still carries 3,401 downloads.

**Evidence:** `https://api.nuget.org/v3/registration5-gz-semver2/arasz.ai-raccoon/index.json`, catalog entries 1.0.6 and 1.0.7, fetched 2026-12-06.

### F6 — NuGet has no rename; the path is a new id plus deprecation of the old one, with an optional popularity transfer [READ]

Deprecation keeps the old package installable and shows a warning plus the alternate in VS and `dotnet list package --deprecated`; the custom message shows only on nuget.org. Popularity transfer is by email to account@nuget.org. Requirements: same owners, clearly related naming and function, every legacy version deprecated and pointing at the new id, a stable new version, and **the legacy package must not itself receive a transfer from another deprecated package**. Several legacy ids can consolidate into one new id.

**Evidence:** https://learn.microsoft.com/nuget/nuget-org/deprecate-packages — "Popularity transfer requirements" and "Package consolidations"/"Popularity transfer chains".

### F7 — Two package ids from one project pack fine, but the second install fails when both use the same command [MEASURED]

Packed one throwaway project twice (`-p:PackageId=probe-old`, `-p:PackageId=probe-new`, same `ToolCommandName`). The first `dotnet tool install` succeeds; the second fails: "Failed to create shell shim for tool 'probe-new': Command 'rcn-probe' conflicts with an existing command from another tool." Our csproj has PackageId and ToolCommandName both `ai-raccoon` (`src/AiRaccoon/AiRaccoon.csproj:12-13`), so the same applies.

**Evidence:** scratch project in the session scratchpad, `dotnet pack` x2, `dotnet tool install --tool-path <dir> <id> --add-source <feed>` x2, .NET SDK 11.0.100, macOS arm64, 2026-12-06.

### F7b — Do not run both ids live; publish new, deprecate old, transfer popularity [INFERRED]

From F7 and F6. Two live ids mean double publishing, split download counts (loses F2's lead), and an install error for anyone who has both. Two workable shapes for the command name: (a) the new package keeps `ToolCommandName=ai-raccoon` for a transition period, so existing `.mcp.json` files keep working, then switches; (b) the new package uses the new command, and the old id ships one last version that prints a move notice. Then deprecate every old version (both `ai-raccoon` and `arasz.ai-raccoon`) with the new id as alternate, and ask nuget.org for a consolidation transfer (F6). Whether one tool package can expose two commands (old and new) was not checked.

### F8 — The project is absent from the official MCP Registry and from awesome-mcp-servers [MEASURED]

Registry search for `raccoon` returns 0 servers; the same endpoint returns `io.github.basicmachines-co/basic-memory` for its own name, so the search works. `punkpeye/awesome-mcp-servers` (98.9k stars) has zero mentions of "raccoon". No workflow calls `mcp-publisher`. The tracked `src/AiRaccoon/.mcp/server.json:4` uses the name `ai-raccoon/agent-memory`; every registry entry seen uses a reverse-DNS namespace (`io.github.<owner>/...`), so that name likely would not be accepted as is.

**Evidence:** `curl https://registry.modelcontextprotocol.io/v0/servers?search=raccoon` and `?search=basic-memory`; `gh api repos/punkpeye/awesome-mcp-servers/readme | grep -ci raccoon`; `grep mcp-publisher .github/workflows/*.yml`, 2026-12-06.

### F9 — Peer READMEs sell visually and with proof; ours leads with architecture [MEASURED]

Pattern counts over README text (regex, approximate): peers carry 4-18 badges, 5-48 images or GIFs, Discord links (7 of 10), star-history charts (claude-mem, byterover), trendshift badges (mem0, cognee, LongMemory), and benchmark sections (supermemory 24 hits, byterover 12, mem0 and LongMemory 8, naming LoCoMo/LongMemEval). basic-memory and LongMemory include comparison tables against alternatives. Ours: 185 lines, 4 badges, 3 images, a mermaid architecture diagram as the first visual, 0 Discord, 0 comparison, benchmarks present but internal (11 hits). One-click install buttons (Cursor/VS Code): 0 pattern hits, not hand-checked.

**Evidence:** `gh api repos/<r>/readme` for 11 repos into the scratchpad, regex counts by a Python one-liner, 2026-12-06. Counts are pattern hits, not hand-checked.

### F10 — A better name alone will not move usage much; listing and proof will [INFERRED]

From F2 (we already lead NuGet in the niche), F8 (absent from the two largest MCP discovery channels) and F9 (no demo GIF, no public benchmark against mem0/LongMemEval, no comparison table). The name affects whether a reader in a list understands the tool (F1); the listings decide whether the reader sees it at all.

### F11 — Candidate names: none of raccoon-memory, raccoonmem, raccoon-mcp, mcp-raccoon are taken on NuGet or npm [MEASURED]

All four return 404 on `api.nuget.org/v3-flatcontainer/<id>/index.json` and `registry.npmjs.org/<id>`. GitHub has 0-7 repos with each string in the name. These are the descriptive option: they keep the brand, the namespace `AiRaccoon.*` and the env vars (`AIRACCOON_*`), and add the missing "memory" word. F1b supports a short coined name equally well; no coined candidates were checked for availability.

**Evidence:** curl status codes and `gh search repos "<n> in:name"`, 2026-12-06.

### F12 — ai-raccoon received no popularity transfer from arasz.ai-raccoon [READ]

In August 2026 nuget.org support only freed the `ai-raccoon` id; no popularity transfer was requested. So F6's chain rule does not block `ai-raccoon`: both `ai-raccoon` and `arasz.ai-raccoon` can transfer to `racmem`, as one consolidation request or two separate ones.

**Evidence:** owner statement in this session, 2026-12-06 ("we didnt ask for any transfer, just the name transfer"); consistent with the 1.0.7 deprecation message "Target package id was freed (unblocked) by nuget support" (F5).

### F13 — Code-side rename cost [UNVERIFIED]

The package id, command name, `AIRACCOON_*` env vars, data directory paths, `.mcp.json` entries in user projects and the `ai-raccoon-integrations` repo all carry the name. Not counted; a full sweep is needed before the decision record.

### F14 — One .NET tool package can expose only one command [MEASURED]

Edited a packed tool's `DotnetToolSettings.xml` to declare two `<Command>` entries and installed it: "The settings file in the tool's NuGet package is invalid: More than one command is defined for the tool." So `racmem` and `ai-raccoon` can both work only as two packages with different command names (F7 shows different names install side by side).

**Evidence:** probe nupkg repacked with two commands, `dotnet tool install --tool-path <dir> probe-multi --add-source <feed>`, .NET SDK 11.0.100, macOS arm64, 2026-12-06.

### F15 — The MCP Registry verifies a NuGet package by an `mcp-name:` marker in the package README [READ]

The package README must contain `mcp-name: <server name>`, which may sit in an HTML comment and must be followed by a boundary (newline, space, tag or `-->`). `server.json` uses `registryType: "nuget"`, `identifier` = package id, and a version that matches the package. Publishing from GitHub Actions uses `mcp-publisher login github-oidc` with `id-token: write`; the docs pin `mcp-publisher` to a release and verify its Sigstore bundle with cosign.

**Evidence:** modelcontextprotocol/registry `docs/modelcontextprotocol-io/package-types.mdx` (NuGet Packages, Ownership Verification) and `docs/modelcontextprotocol-io/github-actions.mdx`, via Context7, 2026-12-06.

### F16 — `racmem` is free on NuGet, npm, PyPI, GitHub (Arasz/racmem) and the MCP Registry [MEASURED]

**Evidence:** HTTP 404 from `api.nuget.org/v3-flatcontainer/racmem/index.json`, `registry.npmjs.org/racmem`, `pypi.org/pypi/racmem/json`, `gh api repos/Arasz/racmem`; registry search `racmem` returned 0 servers; GitHub name search returned 2 unrelated 0-star repos. 2026-12-06.

### F17 — The registry namespace for this repo is `io.github.Arasz/`, case-sensitive [READ]

The GitHub OIDC handler grants `io.github.%s/*` from the raw `repository_owner` claim, with no lowercasing, and `isResourceMatch` uses `strings.HasPrefix`. The owner login is `Arasz`, so the server name must be `io.github.Arasz/racmem`. Live registry entries with mixed-case owners exist (`io.github.0Mattias/bettermemory`).

**Evidence:** modelcontextprotocol/registry at `73003361b3a36d960020df645fd29076bb9e2ba4`: `internal/api/handlers/v0/auth/github_oidc.go:431`, `internal/auth/jwt.go:165-170`; `GET /v0/servers?search=io.github.`, 2026-12-06.

### F18 — An older binary refuses a newer bank, but its `serve --restart` stops a newer server [MEASURED]

ai-raccoon 2.10.4 (schema v24) against a bank made by 3.0.1 (v25): `serve` exits with "bank schema v25 is newer than this binary supports (v24)"; `doctor` reports the mismatch; the bank's SHA1 and `integrity_check` are unchanged. Gate: `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:822-832` (ADR-0019). But 2.10.4 `serve --restart --port 7799` against a running 3.0.1 server stopped it (`ServerRestart.cs:85` matches only `ServerInfo.ServerName`; the version is logged, not compared), then failed at the bank gate: nothing served afterwards.

**Evidence:** scratch data root under the session scratchpad, `--port 7799`, `--idle-timeout 0`, old tool from nuget.org 2.10.4, new tool 3.0.1; commands and logs in the S8 lane report, 2026-12-06, macOS arm64. Bank had no user data.

## Still open

- Closed: no popularity transfer was made in August 2026 (F12, owner).
- How much of the 29k is CI? NuGet stats per version (nuget.org "Statistics" page) would bound it.
- Rename blast radius in code, data paths and user config (F13): run a repo-wide sweep and decide what keeps the old name (env vars, data dir) for compatibility.
- Is the registry namespace rule for `server.json` really reverse-DNS only? Read the registry's publishing docs before the first `mcp-publisher publish`.
- Does a benchmark on LongMemEval or LoCoMo fit this tool's design (project-scoped, code-aware), or would it compare on the wrong axis?
