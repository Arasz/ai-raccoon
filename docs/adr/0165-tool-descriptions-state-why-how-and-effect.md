# ADR-0165: A tool description states why, how and effect within a byte budget

**This document records a decision. It does not describe the running system.**

Date: 2026-12-08

Status: Accepted

## Context

`tools/list` is paid for on every turn. At 5.0.0 the 29 tool descriptions carried 11,550
characters and the parameter descriptions another 12,522; the whole response was 142,835 bytes.
The `query` description alone was 3,093 characters. It explained the response payload
(`evidenceByHash`, `fusionStats`, `truncation`) that the output schema already describes, restated
parameter rules that the input schema already states, and repeated refusal behaviour that
`docs/reference/agent-memory-server.md` documents.

The published Tool Description Quality Score (TDQS) for v4.0.2 scored 3.7/5 over six dimensions. The two
lowest were Usage Guidelines (3.19) and Parameters (3.19); the highest were Conciseness (4.47) and
Purpose (4.16). Long descriptions did not win those scores: the facts that scored low were absent,
and the facts that scored high were short.

## Decision

Every tool description has three labelled clauses and nothing else.

- `Why:` the purpose and when to call this tool rather than a sibling.
- `How:` the one non-obvious rule that changes the call — a prerequisite, a precedence, an
  access requirement, or the alternative tool.
- `Effect:` what changes in the bank and what comes back.

A description does not restate what another declaration already says:

- parameter syntax, defaults and value sets belong to the input schema;
- returned fields and their meaning belong to the output schema;
- read-only, destructive, idempotent and open-world behaviour belongs to the annotations
  (ADR-0162);
- refusal identifiers and recovery steps belong to `docs/reference/agent-memory-server.md`.

Three facts stay in the `query` description because no schema or document reaches a client that
ignores server instructions: the embedding-engine warnings, their two remedies, and how to read
`fusionStrength`, `legs` and `margin` without reading them as relevance.

The budget is a gate, not a style guide. `McpToolDescriptionContractTests` fails the build when
a description does not open with `Why:`, lacks `How:` or `Effect:`, exceeds
`240 + 30 × parameterCount` characters, or when the descriptions together exceed the recorded
totals. The two totals are ratchets: lower them when the surface shrinks, never raise them to
admit a longer description.

## Alternatives considered

- **Keep the prose and rely on clients to truncate.** Rejected: the cost is paid by every client,
  and a truncated description loses the tail that carries the usage guidance.
- **Move all prose into `docs/` and keep one line per tool.** Rejected: a client that reads only
  `tools/list` would lose the engine remedies, which FirstRunMemoryEngineTests treats as a
  contract.
- **Generate descriptions from a data file at build time.** Deferred: the source of truth is
  already a single declaration per tool, and a generator adds a build dependency without removing
  a duplicate. Revisit if descriptions must vary by client or by version.
- **Deduplicate the output schema with `$defs` in the same change.** Deferred: the shared
  `ApiEnvelope` and decision result schemas are inlined 29 and 10 times (95,606 of the 134,700
  bytes). That is a schema-generation change, not a description change.

## Consequences

- Tool descriptions fall from 11,550 to 6,154 characters and parameter descriptions from 12,522 to
  9,885; the `tools/list` payload falls from 142,835 to 134,773 bytes.
- A description edit that adds a paragraph now fails a test rather than silently costing every
  client tokens.
- The output schema is now the single place that documents returned fields, so a new field needs
  its `[Description]` there or `ToolSchemaContractTests` fails.
- The remaining payload is dominated by the inlined output schemas; the deferred `$defs` work is
  the next reduction, and it does not change the wire shape a client binds to.

## Evidence

Before and after payloads were read from a live `tools/list` on a scratch bank at ports 7817 and
7819 (`serve` plus a bearer token from `<data-root>/mcp-token`). The gate is
`tests/AiRaccoon.Tests/Unit/Mcp/McpToolDescriptionContractTests.cs`; it reported five failures
against 5.0.0 and passes after the rewrite. The dimension names and scores come from the TDQS report for v4.0.2 at
<https://glama.ai/mcp/servers/Arasz/racmem/admin/score>.

## Amendment 2026-12-08 — the `$defs` deferral is withdrawn

This record deferred deduplicating the output schema with `$defs` because the shared envelope and
decision-result shapes looked repeated. Measured on the 5.0.1 surface, that premise was wrong.

Each tool's `outputSchema` is its own JSON Schema document inside `tools/list`, and `$ref` resolves
within a document. The 95,606 bytes are 29 genuinely distinct documents: 39% of them (37,416 bytes)
is property description text, and the exact repeated subtrees — the only thing `$defs` can collapse
— total 1,097 bytes, 1.1% of the payload.

So there is no `$defs` reduction to take. The remaining lever is the length of the property
descriptions themselves, which is a different decision: `ToolSchemaContractTests` requires a
description on every property, and a shorter one trades bytes for first-call accuracy.

That lever was priced and declined the same day. The 741 property descriptions carry 37,416
characters at a median of 49; a 40-character cap would save 9,979 of them — 7% of the
`tools/list` payload — and shorten 512 of the 741 descriptions, which is the text a model reads
while choosing a parameter value. The owner ruled to keep them. A future attempt needs a wire-shape
change (the `ApiEnvelope` meta block repeats at about 900 bytes per document and about 26 KB in
total, and cannot be `$ref`-shared across documents), not a text edit.
