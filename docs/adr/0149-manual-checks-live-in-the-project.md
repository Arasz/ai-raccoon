# ADR-0149: Manual checks live in the project, not in the framework skill

Date: 2026-11-12

Status: Accepted.

## Context

The ai-badger framework shipped `ai-raccoon-manual-checklist`, a skill that held AiRaccoon's 44 manual checks, its fact script and its poison embedding stub. A skill that names one project's checks is not framework material: every release of the framework had to carry AiRaccoon's checklist, and a check change needed a framework release.

Framework ADR-0050 (proposed in ai-badger PR #672) is the decision this follows. It replaces the skill with a generic `run-manual-checklist` skill. The skill reads the checks from the project's own `docs/checklist/checks.json`, and a project that has no such file has no checks.

## Decision

**The checks live in `docs/checklist/checks.json`.** The file holds the rules, the facts and the items (one `expected-result` each, with an optional `anchor` to the ADR or how-to that states the expectation). The framework skill `run-manual-checklist` runs them.

**The two helper scripts are project scripts.** `scripts/checklist-derive-facts.py` derives the version, the MCP tool count and the MCP prompt count from the tree; the `facts` block in `checks.json` calls it. `scripts/checklist-poison-embedding-stub.py` is the embedding engine the poison-row item starts. Their tests sit in `scripts/tests/` and join the stdlib list in `build.yml`.

**Results stay in `docs/work/checklist/`.** The location does not change.

Amended 2026-12-07 by [ADR-0164](0164-work-records-are-indexed-or-in-progress.md): the results
move out of here. Manual checklist runs are command output, not work records, so they belong in
`docs/checklist/runs/` and move there with the record reindex. Everything else in this decision
stands: the checks stay in `docs/checklist/checks.json`, and the fact script and the poison
embedding stub stay project scripts.

## Consequences

- **Positive.** A new or changed check is one edit in this repository, reviewed with the code that makes it necessary.
- **Positive.** The framework carries no AiRaccoon knowledge in this area.
- **Negative.** This repository owns two more scripts and their tests.
- **Neutral.** Until the follow-up below lands, the old skill copy in `.ai-badger/skills/ai-raccoon-manual-checklist` is what agents load.

## Follow-up

After ai-badger 0.220.0 is released, a separate PR:

1. re-scaffolds this repository;
2. adds `run-manual-checklist` to `include.skills` and removes `ai-raccoon` from `stacks` in `.ai-badger/config.json`;
3. deletes the old `.ai-badger/skills/ai-raccoon-manual-checklist` copy by hand if the refresh keeps it (it was hand-edited, so the prune may leave it), plus its `.claude/skills` link and the `~/.hermes/skills` link.
