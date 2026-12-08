# Spec: racmem 5.0 tool surface

Source: Glama TDQS and coherence report for v4.0.2 (average 3.7/5, Tool Count 2/5, Disambiguation 3/5).
Decision record: [ADR-0163](../adr/0163-a-smaller-tool-surface-with-declared-schemas.md).

## Findings checked against the code

| Finding | Verdict | Action |
|---|---|---|
| 43 tools is too many | Real | Reduce, table below |
| Overlap: three statistics tools | Real | Merge |
| Overlap: delete and cleanup tools | Real | Merge deletes, move queue tools to CLI, name siblings |
| "No annotations are provided" | Stale. ADR-0162 annotated all 43 tools in v4.0.2 | Re-check after Glama inspects a new release |
| No output schema | Real. Only the 13 decision tools declare one | Declare on every tool |
| Thin descriptions, no return or failure text | Real | Rewrite from handler behavior |
| `projectId` and other parameters under-described | Real | One shared `projectId` text; enums in schema |
| No general update tool | By design. Memory is addressed by content hash | Document: delete, then add |
| `query`, `sync_to_cloud`, `save_project_id_token` break verb_noun | Real, low value | Keep `query` and `save_project_id_token`. A rename breaks callers for no behavior gain. `sync_to_cloud` folds into `trigger_maintenance` |

## Tool changes (43 to 29)

| Now | 5.0 |
|---|---|
| `close_workspace`, `discard_workspace` | `close_workspace` (empty `keep` discards) |
| `delete_entry`, `delete_context` | `delete_memory` (exactly one of `hash`, `context`) |
| `ingest_file`, `ingest_directory` | `ingest` |
| `get_store_statistics`, `get_engine_statistics`, `get_quality_report` | `get_statistics` (`section`: store, engine, quality) |
| `set_memory_usage_record`, `set_query_result_grade` | `record_usage` (`correlationId`, optional `used`, `grade`, `note`) |
| `get_decision`, `get_decision_graph` | `get_decision` (optional graph) |
| `export_decisions`, `preview_decisions` | CLI only: `racmem decisions export`, `preview` |
| `get_memories_sharing_ranking`, `delete_memory_from_ranking` | CLI only: new `racmem share candidates list`, `reject` |
| `embed_deferred_entries` | Removed. The pending-embed job drains the rows |
| `set_memory_ttl` | `update_memory` (`hash`, `ttlDays`; omitting `ttlDays` clears the TTL; no content editing) |
| `trigger_memory_cleanup`, `trigger_memory_sharing`, `sync_to_cloud` | `trigger_maintenance` (`action`: memory_cleanup, memory_sharing, cloud_sync) |

`get_entry` takes an optional `correlationId` and records the use for search quality. It stays read-only. `query` declares `readOnlyHint=true`. The [ADR-0162 amendment](../adr/0162-mcp-tool-annotations-describe-behavior.md) states the rule.

## What an agent can still do

| Area | MCP tools after 5.0 | Operator only (CLI) |
|---|---|---|
| Decisions | `register_decision_task`, `record_decision`, `amend_decision`, `transition_decision`, `supersede_decision`, `link_decisions`, `unlink_decisions`, `get_decision` (with graph), `query_decisions`, `find_decision_precedents` | Bulk `export`, `preview` |
| Watches | `add_watch`, `remove_watch`, `get_watch_status` | `racmem settings watch` |
| Ingest scope allowlist, access modes | None, today and after 5.0 | `racmem settings ingest`, `settings access` |
| Sharing | `share_memory`, `trigger_maintenance` (`action=memory_sharing`) | `racmem share candidates list`, `reject` |

The allowlist and access modes bound what an agent may read and change, so an agent does not set them.

A call to a removed name is answered with the replacement (ADR-0140).

## Acceptance criteria

1. `tools/list` returns exactly the 29 names. Gate: contract test.
2. Every tool has `inputSchema` and `outputSchema`. No output property is an untyped JSON node. Gate: contract test over `tools/list`.
3. A successful call returns `structuredContent` that validates against its `outputSchema`, including when optional members are null. Gate: one call per tool.
4. Closed value sets are `enum` in the input schema, and an unknown argument is refused on every tool. Gate: contract test.
5. Every property in both schemas has a description. Gate: contract test.
6. Each removed name answers with its replacement. Gate: unknown-tool guidance test.
7. A merged tool carries the most cautious annotation of its parts. Gate: ADR-0162 annotation test.

## Delivery

Release 5.0.0 (breaking). Update `docs/reference/agent-memory-server.md`, README, `docs/checklist/checks.json`, server instructions, hooks and prompts that name removed tools, `CLAUDE.md` source, and the skills in `Arasz/racmem-integrations` (separate PR with a plugin version bump).
