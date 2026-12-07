# ADR-0163: A smaller tool surface with declared schemas

**This document records a decision. It does not describe the running system.**

Date: 2026-12-07

Status: Accepted

## Context

The server declares 43 tools. A directory review of v4.0.2 scored Tool Count 2/5 and Disambiguation 3/5. Only the 13 decision tools declare an output schema. The owner set two priorities: reduce the surface, and give every tool a declared input and output schema.

## Decision

1. The surface goes from 43 to 29 tools. Tools that do the same job on the same resource merge. The three maintenance triggers merge into `trigger_maintenance`, and `set_memory_ttl` becomes `update_memory`. Operator tasks move to the CLI. The [5.0 spec](../work/2026-12-07-tool-surface-5.0-spec.md) holds the table.
2. A read tool is never merged with a destructive tool, so annotations stay precise.
3. Every tool sets `UseStructuredContent` and returns a typed result. Nullable members are optional properties, not required positional members, so null omission (ADR-0088) stays valid against the schema.
4. Closed value sets are enums in the input schema. Unknown arguments are refused on every tool.
5. Names that survive are not renamed.

## Consequences

- Breaking change: release 5.0.0.
- `tools/list` grows per tool by the output schema and shrinks by 14 tools. The change in context cost is measured before release.
- ADR-0140 guidance covers the removed names.

## Alternatives

**Decision writes behind one `action` parameter (about 24 tools).** `amend_decision`, `transition_decision` and `supersede_decision` would become one tool, as would `link_decisions` and `unlink_decisions`, and task registration would fold into `record_decision`. Rejected for three reasons. Each action needs different fields (`supersede` needs two ids and two expected versions, `amend` needs new content), so the schema would mark almost everything optional and could not state what a call needs. `unlink` is destructive and `link` is not, so the merged tool would carry the cautious hint for both. Task registration is immutable and orders tasks, so folding it into `record_decision` would change behavior, not only names. The maintenance triggers are the exception: `trigger_memory_cleanup`, `trigger_memory_sharing` and `sync_to_cloud` were all destructive batch jobs already, so the merged `trigger_maintenance` carries no hint that is more cautious than its parts. Each action keeps its own access level, scope and safe defaults, and the tool refuses a parameter that belongs to another action, so the schema does not hide what a call needs.

**Decision tools behind an opt-in setting (about 19 default tools).** The 13 decision tools would appear only after an operator enables them. Rejected: the surface would differ per machine, shared skills and instructions could not rely on a tool being present, and an agent could not tell a disabled tool from a missing one. A directory that inspects the default server would also not see the decision features.

**Improve descriptions only.** Rejected: it does not reduce the surface, which is the first owner priority.

**Aliases for removed names.** Rejected: aliases are listed tools, so the surface would stay at 43.
