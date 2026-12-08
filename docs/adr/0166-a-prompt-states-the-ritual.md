# ADR-0166: A prompt states the ritual, a tool description states the mechanics

**This document records a decision. It does not describe the running system.**

Date: 2026-12-08

Status: Accepted

## Context

The server exports two MCP prompts. `memory-usage-guide` was 3,684 characters of prose that mixed
four different things: the search-first policy, tool mechanics, CLI commands, and the internal
rules of the promotion queue. It also spelled every parameter in snake_case (`project_id`,
`workspace_id`) while the tools of 5.0.0 declare camelCase (`projectId`), and it never named
`sessionId` — the one argument `query` refuses without — or `record_usage`, the call that fills
the search-quality statistics.

The same facts were therefore written three times: in the prompt, in the tool descriptions and
parameter schemas (ADR-0165), and in the server instructions (`McpServerInstructions`), which also
carry the embedding-engine remedies.

## Decision

A prompt carries the *ritual*: the order of operations, the policy that justifies the order, and
the obligations a tool schema cannot express — attribution, citation, and the usage loop. It does
not restate a parameter's meaning, a tool's side effects, a CLI flag, or the queue's internal rules.

- `memory-usage-guide` becomes a seven-step ritual: search first with `query(projectId, sessionId,
  query, scope=all)`; read the result rather than the hits; report with `record_usage`; write facts;
  promote only cross-project knowledge; mirror directories instead of re-ingesting; `projectId=shared`
  for documents outside any repository.
- `workspace-consolidation-guide` keeps its four steps and loses the explanatory tail.
- Parameters are spelled the way the schema declares them. The snake_case vocabulary survives only
  inside tool names.
- The total prompt text is a ratchet: 2,600 characters for both prompts, raised only when a new
  obligation is added.

Three gates replace review by eye: no prompt may use a snake_case parameter name, no prompt may
name a tool that 5.0.0 removed (read from `RemovedToolNames`, not restated), and the two prompts
together stay under the ratchet.

## Alternatives considered

- **Delete the prompts and rely on the server instructions plus tool descriptions.** Rejected: the
  instructions carry the engine remedies and the prompts carry the search-first ritual, and a client
  that loads a prompt has an explicit context window for it. Both are cheap after compaction.
- **Keep the guide as the single source and drop the duplicated tool descriptions.** Rejected: a
  client that lists tools but never loads a prompt would lose every mechanic.
- **Leave the snake_case names and add camelCase aliases to the tools.** Rejected: the schema is the
  contract, an alias would be a second vocabulary to keep in step, and no test could tell which one
  an agent used.

## Consequences

- The prompt pair falls from 4,178 to 2,239 characters; the guide alone falls from 3,684 to 1,798.
- A renamed or removed tool now fails a prompt test, so the two surfaces cannot drift apart again.
- The guide no longer teaches CLI flags for watches or the promotion queue; `add_watch`'s
  description and `docs/reference/agent-memory-server.md` carry them.

## Evidence

The gates are in `tests/AiRaccoon.Tests/Unit/Mcp/MemoryPromptsTests.cs`; each was watched red before
it passed — the snake_case gate by rewriting one call as `query(project_id, session_id, ...)`, the
removed-tool gate by naming `trigger_memory_sharing`. The removed names come from
`src/AiRaccoon/Tools/RemovedToolNames.cs`.
