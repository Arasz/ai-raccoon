# Get started with AiRaccoon

Install, run, and connect AiRaccoon to your coding agent in under two minutes.

## Overview

AiRaccoon is an MCP memory server that gives AI agents persistent, project-scoped memory over SQLite.

```mermaid
flowchart LR
    subgraph Client ["MCP Client (Claude Code / Hermes / IDE)"]
        C[Agent Tool Calls]
    end
    
    subgraph AiRaccoon ["AiRaccoon Stack"]
        P["racmem (Proxy)"]
        S["racmem serve (HTTP Backend)"]
        DB[("~/.ai-raccoon/memory.db\nSQLite + FTS5 + vec0")]
        
        C <-->|JSON-RPC stdio| P
        P <-->|HTTP Loopback :7721| S
        S <--> DB
    end
```

---

## Step 1: Install the CLI tool

Install `racmem` with the .NET 11 SDK. The tool runs on the ASP.NET Core 11 runtime, which the SDK includes:

```bash
dotnet tool install -g racmem
```

### Activate semantic search

A fresh install has no memory embedding engine, so `query` runs keyword-only until you activate the bundled model:

```bash
racmem model embedding set local
```

The model ships with the tool, so this needs no network access; it activates the engine and re-embeds pending entries in the background.

### Migrating from `ai-raccoon`

If you used the tool under its old name (`ai-raccoon`, or the preview package `arasz.ai-raccoon`), follow [Move from ai-raccoon to racmem](../how-to/move-from-ai-raccoon-to-racmem.md). Your existing memory database under `~/.ai-raccoon` stays untouched.

---

## Step 2: Pick a launch shape

AiRaccoon has two launch shapes. The default bare run is a proxy that
starts the HTTP backend on demand. `serve` runs that backend by hand
(long-lived daemon, explicit port). Pick the proxy unless you need the
backend to outlive your client or to serve several clients at once:

```mermaid
graph TD
    Start([Launch Shape]) --> Choice{Which setup do you need?}
    
    Choice -->|Zero-config / Default| Proxy["Proxy (Default)\n`racmem`"]
    Choice -->|Long-lived Daemon / Shared Backend| HTTP["Serve Mode\n`racmem serve`"]
    
    Proxy --> P_Desc["Auto-spawns HTTP background server on demand\nRecommended for general agent work"]
    HTTP --> H_Desc["Exposes HTTP endpoint at /mcp\nSupports multi-client attachment and telemetry"]
```

1. **Proxy (Default / Recommended):**
   ```bash
   racmem
   ```
   Probes port `7721`, starts a background `racmem serve` process if nothing is listening, and relays JSON-RPC messages. Details in [ADR-0020](../adr/0020-always-on-http-stdio-proxy.md). The proxy speaks MCP over stdio on its own stdin and stdout, so the client config stays a bare command with no args.

2. **Serve (Long-lived daemon):**
   ```bash
   racmem serve --port 7721
   ```
   Serves a streamable HTTP endpoint on `http://127.0.0.1:7721/mcp`, guarded by
a loopback token. Background it with `racmem serve > serve.log 2>&1 &`.
The old stdio standalone server was removed outright
(see [ADR-0104](../adr/0104-remove-the-stdio-full-server-mode.md)). Its value fails
at parse now, so do not pass it.

---

## Step 3: Add to your `.mcp.json`

Add AiRaccoon to your project or global `.mcp.json`:

```json
{
  "mcpServers": {
    "ai-raccoon": {
      "command": "racmem"
    }
  }
}
```

When your agent starts up, it connects through the proxy to the backend memory store automatically.

---

## Step 4: Verify the round trip

Confirm the install actually works by asking your agent to write and then find a memory:

1. Ask it to call `add_memory` with `projectId="get-started"` and `content="AiRaccoon install verification note"`.
2. Ask it to call `query` with `projectId="get-started"`, `sessionId="<your agent's session id>"`, and `query="install verification"`.

A successful search returns the note you just wrote in its `results`. If it comes back empty, re-check Step 3's `.mcp.json` entry and confirm your agent actually connected to the `ai-raccoon` server.

---

## Next Steps

- [Configure and run the AiRaccoon server](../how-to/configure-ai-raccoon-server.md) — Passphrases, port binding, and zero-downtime restarts.
- [Configure embedding engines](../how-to/configure-embedding-engines.md) — Local ONNX models vs remote OpenAI-compatible endpoints.
- [Agent Memory Capabilities](../explanation/agent-memory-capabilities.md) — Hybrid search, workspaces, and shared promotion tier.
- [Agent Memory Server Reference](../reference/agent-memory-server.md) — Complete tool contract and CLI verbs.
