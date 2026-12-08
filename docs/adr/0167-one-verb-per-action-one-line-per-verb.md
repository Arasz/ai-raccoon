# ADR-0167: One verb per action, one line per verb

**This document records a decision. It does not describe the running system.**

Date: 2026-12-08

Status: Accepted

## Context

The CLI grew one node per subsystem (ADR-0076) and, inside each node, one command per direction
of every knob: `settings retrieval rrfk set 30`, `settings retrieval rrfk show`,
`settings sweep threshold set 0.3`, `settings sweep threshold show`. Twelve nodes held 74
operations under `settings` alone, and the descriptions grew with them — from 40 characters to
394 (`settings maintenance`). A help listing wrapped each entry over three or four lines, which
pushed the verb beside it off the screen, and the reader lost the tree they came to read.

Three specific faults came out of reading the listing:

- `retrieval` said nothing about what it configures. Its eight parameters, the no-fusion-regression
  reorder and the query guard are all ranking and read-path behaviour — one subject, named after
  the internal mechanism instead of the thing the operator is tuning.
- `access` and `ingest scope` sat apart although both refuse a caller: `access` bounds what a
  caller may do to a project's rows, `scope` bounds which disk paths the server may read.
- A knob that deletes data (the reaper) and a knob that drops writes (the noise filter) sat
  beside knobs that change ranking weights. All four are rules the server applies on its own,
  which is a different question from what it writes on request.

## Decision

`settings` is grouped by the operator's question, one verb per action, and every listed
description fits 107 characters and carries no parenthetical.

- `security` holds `access` (what a caller may do) and `scope` (what the server may read).
  `ingest scope` is renamed `scope`: it is the allowlist, and the path allowlist is what an
  operator reasons about.
- `search` holds the ranking parameters and the two read-path switches. The query guard becomes
  `search guard`, because it gates the query before retrieval runs (ADR-0040).
- `maintenance` holds `store` (bank file, drain cap), `memory` (shared extraction), `sweep` (the
  reaper) and `noise` (the pre-write filter). `performance` becomes `metrics`.
- A parameter is one command whose value is its argument: `settings search rrfk 60`. The only
  read verb is `list`, and `list` with no input lists every target. `show`, `show-all`, the
  per-parameter `show`, and the `reset|unset|remove` aliases are removed — a second spelling is
  a second name to learn.
- Descriptions name the verb, its default and its effect, in one line. Detail that cannot fit
  moves to `docs/reference/`.

`CliDescriptionBudgetTests` is the gate: it walks the built command tree and fails when a listed
command or option description is missing, longer than 107 characters, or contains `(`. The budget
is a ratchet — an ADR raises it, never one long description.

`settings` stays configuration-only: a verb that rewrites rows (`model embedding set`,
`watch add`, `extract prune`, `noise entries`, `watch registered`) remains at the top level
(ADR-0076). The old descriptions said this in forty words per node; the tree now says it by
placement.

The verb renames are breaking (see `docs/reference/breaking-changes.md`), so this ships in 6.0.0.

## Alternatives considered

- **Keep `set`/`show` pairs and shorten only the descriptions.** Rejected: it leaves 74
  operations and two verbs per knob, and the wrapping is a symptom of the count, not only of the
  text.
- **Collapse every parameter into `settings search set <key> <value>`.** Rejected: the value set
  and the default of each parameter would move into one description nobody reads, which is the
  ADR-0165 mistake in CLI form.
- **Alias the old paths so no script breaks.** Rejected: the surface shrinks only if the names
  go; an alias keeps both names in every listing and in every reader's head.
- **Keep `noise` as its own node.** Rejected: it is a background rule beside three others, and
  its kill switch belongs where the operator looks for the reaper.
- **Enforce the budget in a document instead of a test.** Rejected for the reason ADR-0165
  records: a rule with no gate drifts on the next description that "needs" one more clause.

## Consequences

- Breaking: `settings access …`, `settings ingest scope …`, `settings retrieval …`,
  `settings queryguard …`, `settings sweep …`, `settings noise …`, `settings performance …`,
  `settings maintenance …` (library verbs), `settings extract …` and `encryption show` do not
  parse. The remedy is in `docs/reference/breaking-changes.md`; the exit is a parse error
  (exit 11), so a stale script fails loudly rather than reading the wrong thing.
- `settings` drops from 12 nodes to 7 and from 74 operations to 60. No settings key changes, so
  no bank migration is involved: only the CLI path to a key moved.
- The messages that quote a command (tool refusals, watch and maintenance hints, doctor) carry
  the new paths, so an agent that copies the remedy from an error gets a path that parses.
- Detail that left the help — the embed-drain settings key, the `serve` background recipe, the
  `--file` external-data note — lives in `docs/reference/cli-reference.md`. Help is no longer the
  only place an operator can learn it, which was already true of the reference doc.
- `docs/reference/cli-reference.md` is still hand-maintained against `CliCommandTree.cs`; the
  budget gate protects the shape of the help, not the truth of the reference page.
