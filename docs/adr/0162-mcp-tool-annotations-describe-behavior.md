# ADR-0162: MCP tool annotations describe behavior

**This document records a decision. It does not describe the running system.**

Date: 2026-12-07

Status: Accepted

## Context

The current server declares 43 tools. Thirteen decision tools set all four MCP hints, and 30 tools set none. The directory check requires explicit boolean values, and the MCP specification defines the hints as untrusted metadata, not access controls.

Tool behavior includes conditional effects. For example, `trigger_memory_cleanup` deletes entries when `dryRun=false`, and `query` records access and search measurements. The embedding service can send text to a configured OpenAI-compatible endpoint. File ingestion and cloud sync also access resources outside the MCP server.

## Decision

Every tool declares `readOnlyHint`, `destructiveHint`, `idempotentHint`, and `openWorldHint` as explicit booleans. The values describe every valid branch of the handler, not only its defaults.

- `readOnlyHint` is false when a call can change product or integration state. `query` is not read-only because it records access and search measurements.
- `destructiveHint` is true when a call can delete or replace data, remove a watch, cause expiry, or expose project data to other projects. This includes conditional cleanup, workspace close and discard, and promotion to shared memory.
- `idempotentHint` is true only when repeating the same arguments has no additional state effect. Decision writes retain true because request IDs replay their stored result.
- `openWorldHint` is true when a call accesses file paths, configured cloud storage, or a configured OpenAI-compatible embedding endpoint. A bounded bank-only operation sets it to false.

Cross-project sharing uses `destructiveHint=true` because disclosure cannot be undone. The existing `confirm` input for automatic promotion remains in place. Hints do not replace the access gate or confirmation policy.

## Alternatives considered

- **Leave the missing hints unset.** Rejected because hosts cannot distinguish a false value from an omitted value, and the directory rejects incomplete tool metadata.
- **Apply one default to all tools.** Rejected because handlers have different side effects, and conditional branches can delete data or access external resources.
- **Set only the three directory-required hints.** Rejected because this server adopts all four hints as one explicit wire contract.

## Consequences

- The live `tools/list` response carries all four boolean values for all 43 tools.
- Tool hints describe behavior only. `IToolGate` remains responsible for authorization.
- The end-to-end contract test checks the raw `tools/list` response against the behavior policy.

## Evidence

The behavior policy follows the [MCP tool annotations specification](https://modelcontextprotocol.io/specification/2025-11-25/server/tools#tool-annotations) and the current handlers in `src/AiRaccoon/Tools/` and `src/AiRaccoon.Infrastructure/`. The focused check is `McpServerToolSurfaceE2ETests.ToolsList_DeclaresBehaviorHintsForEveryTool`.