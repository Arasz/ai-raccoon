# ADR-0159: The public name becomes racmem

**This document records a decision. It does not describe the running system.**

Date: 2026-12-06

Status: Accepted for 4.0.0.

## Context

The tool ships as the NuGet global tool `ai-raccoon` with the command `ai-raccoon`. The name says
neither "memory" nor "MCP". Peer projects use short names that carry a memory word or a short
coined brand, and the tool is absent from the official MCP Registry and from awesome-mcp-servers
(`docs/work/2026-12-06-rename-and-reach-research.md`, F1b, F8). The owner chose the name `racmem`
and ruled that only the public surface changes (`docs/work/2026-12-06-rename-and-reach-feedback.md`).

Two measured limits shape the transition. A .NET tool package declares exactly one command (F14).
Two tool packages with the same command cannot both be installed; with different commands they can
(F7). The MCP Registry grants GitHub OIDC publishers the prefix `io.github.<repository_owner>/`,
built from the raw owner login and matched with a case-sensitive prefix test (F17).

## Decision

### 1. The public surface is renamed

- NuGet `PackageId` and `ToolCommandName` become `racmem`; the RID payload packages become
  `racmem.<rid>`.
- The MCP Registry server name is `io.github.Arasz/racmem`. The package README carries
  `<!-- mcp-name: io.github.Arasz/racmem -->`.
- The GitHub repository becomes `Arasz/racmem`. README, live docs, scripts and the manual
  checklist show `racmem` commands.

### 2. The command name comes from the build

The csproj passes `$(ToolCommandName)` into assembly metadata, and one class reads it. Help text,
MCP server instructions, setup hints and the proxy's backend fallback use that value. A package
built with `-p:ToolCommandName=ai-raccoon` tells users to run `ai-raccoon …` and respawns
`ai-raccoon`; a `racmem` package does the same with `racmem`. Each proxy starts its own binary.

### 3. Internal and wire names stay

These keep `ai-raccoon` or `AiRaccoon`, because they are contracts with existing installs, banks or
user repositories:

- C# namespaces, project and solution file names.
- `AIRACCOON_*` environment variables and the `.ai-raccoon` data directory.
- `ServerInfo.ServerName` and the observability name, which `serve --restart` uses to tell its own
  server from a foreign one — keeping it lets a proxy from either command attach to a server
  started by the other.
- `IdentityProof.DomainLabel` (`ai-raccoon/identity/v1`) and the key-derivation label
  (`ai-raccoon-db-key/v1`); changing the second makes every encrypted bank unreadable.
- `ai-raccoon.ignore`, `ai-raccoon.manifest.json`, OTLP meter and activity-source names.

A test scans `src` for `ai-raccoon` and fails on any hit outside an allowlist with a reason per
entry.

### 4. Transition: one final ai-raccoon release, then deprecation

The 4.0.0 publish run pushes two package sets from the same commit: `racmem` and a final, fully
working `ai-raccoon` 4.0.0. The `ai-raccoon` build writes one move notice line to stderr; stdout
carries MCP traffic and stays clean. From 4.0.1 only `racmem` is published. A `legacy` input on
`publish.yml` (default off) turns the second set on. After 4.0.0 is live, the owner deprecates every
version of `ai-raccoon`, its RID packages and `arasz.ai-raccoon` with `racmem` as the alternate, and
asks nuget.org to consolidate their popularity into `racmem`. No earlier transfer exists, so both
ids are eligible (F12).

### 5. publish.yml publishes to the MCP Registry

A job after the NuGet push downloads a pinned `mcp-publisher` release, verifies it with cosign,
waits a bounded time for nuget.org to serve the new version, then runs `login github-oidc` and
`publish`. Only that job gets `id-token: write`.

### 6. `serve --restart` refuses to stop a newer server

Measured (F18): an older binary's `serve --restart` checks only the server name, stops a newer
server, then fails to open the newer bank, so nothing serves. From 4.0.0, `serve --restart` reads the
running server's version from `/observability` and refuses, with a non-zero exit and a message, when
that version is newer than its own. The frozen `ai-raccoon` 4.0.0 carries this guard, so it cannot
take down a later `racmem` server.

### 7. Ships as 4.0.0

The package id and the command change break install instructions and `.mcp.json` entries.

## Alternatives considered

- **Publish both ids on every release.** Keeps `ai-raccoon` current, but doubles the six RID
  payload packages each release with no end date, splits download counts, and leaves two names in
  search. Rejected.
- **One package with two commands.** Impossible: the SDK rejects a tool package with more than one
  command (F14).
- **Rename internals too.** Moves every install's data directory and env configuration and breaks
  encrypted banks. Rejected by the owner (S1).
- **Keep the `ai-raccoon` command in the `racmem` package.** No `.mcp.json` breaks, but the new name
  is invisible where users type it and the two packages cannot coexist. Rejected.

## Consequences

- Existing users must install `racmem` and change the `command` in `.mcp.json`; a how-to describes
  the move. Their bank, token and settings carry over unchanged.
- The frozen `ai-raccoon` 4.0.0 refuses a bank that a later `racmem` upgraded (the forward-version
  guard of ADR-0019, measured in F18), and with §6 it cannot stop a newer server. The move notice
  still tells users to uninstall the old tool.
- `racmem` starts with no NuGet download history until nuget.org applies the consolidation.
- Historical records (ADRs, changelogs, work notes) keep the old name.
- Framework-managed copies under `.ai-badger/` keep the old name until a framework follow-up.
