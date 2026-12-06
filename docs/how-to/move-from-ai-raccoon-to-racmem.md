# Move from ai-raccoon to racmem

The tool is now called `racmem`. The NuGet package, the command and the repository changed name in 4.0.0 ([ADR-0159](../adr/0159-public-name-becomes-racmem.md)). Your bank, your token and your settings do not move: `racmem` reads the same data directory (`~/.ai-raccoon` or `<project>/.ai-raccoon`) as the old tool did.

The move takes four steps. Do them in this order.

## 1. Install racmem

```bash
dotnet tool install -g racmem
```

`racmem` and `ai-raccoon` can sit on one machine at the same time, because their commands differ. That is useful for the next two steps and harmful after them, so do not stop here.

## 2. Change the command in `.mcp.json`

In every `.mcp.json` (or other MCP client config) that starts the tool, change `command` to `racmem`. Keep the server key as it is. The key names the server inside your agent, and changing it would rename the tools your agent sees.

```json
{
  "mcpServers": {
    "ai-raccoon": { "command": "racmem" }
  }
}
```

## 3. Restart the agent

Close and reopen the agent client so it starts `racmem` instead of `ai-raccoon`. A server that the old command started keeps running until you stop it. If one is still running, `racmem serve --restart` replaces it.

## 4. Uninstall the old tool

```bash
dotnet tool uninstall -g ai-raccoon
```

## Why you should uninstall it

Leaving the old tool installed is not safe. Measured against real banks:

- An old `ai-raccoon` refuses to open a bank that a newer `racmem` has upgraded. It reports a newer schema and does nothing.
- Before 4.0.0, `ai-raccoon serve --restart` stopped a newer server and then failed to open the newer bank, so nothing served at all.
- The `ai-raccoon` 4.0.0 release carries a guard. When the running server is newer than the binary, `serve --restart` stops nothing and exits with code 45 (see the [exit code table](../reference/cli-reference.md#exit-codes)). Older `ai-raccoon` versions have no guard.

If you ran the preview package `arasz.ai-raccoon`, uninstall that too: `dotnet tool uninstall -g arasz.ai-raccoon`.

## What stays the same

- The data directory, the bank, the MCP token and every setting.
- The `AIRACCOON_*` environment variables.
- `ai-raccoon.ignore` and `ai-raccoon.manifest.json`.
- The server key in your MCP client config.

## Check the move

```bash
racmem doctor
```

`doctor` opens the bank and reports its state. A healthy result means the new tool reads the old bank.
