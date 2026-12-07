# Finish list: racmem 5.0 tool surface

PR: https://github.com/Arasz/racmem/pull/1013. Branch: `task/air-glama-report-tool-descriptions-fix`.
Task id: `air-glama-report-tool-descriptions-fix`. State as of 2026-12-07 18:10.

## Done

- Report checked; spec, ADR-0163 and owner gate answers committed.
- `b00392f6`: first set of tool merges.
- `c0708641`: `racmem share candidates list|reject`.

## In progress (implementation agent)

- Uncommitted when the usage limit hit: `trigger_maintenance`, `update_memory`, `get_entry` usage tracing, schema contract tests.
- `query` and `get_entry` read-only; ADR-0162 amendment; ADR-0163 to Accepted; spec at 29 tools.
- CodeRabbit review findings and the red `build-fast` and `build-slow` checks.

## Remaining, in order

1. Check the agent's commits: whole-solution build, touched tests, `tools/list` shows exactly 29 tools with input and output schemas.
2. Reply in each review thread with the fix or the reason for rejecting it; resolve the threads.
3. Review the diff with the `code-reviewer` agent; run `review-tests` on the changed tests.
4. Bump `VERSION` to 5.0.0 and add `docs/changelog/5.0.0-smaller-tool-surface.md` with the old-to-new tool table.
5. Update `docs/reference/agent-memory-server.md` (areas: Retrieval, Memory, Maintenance, Workspaces, Watches, Project, Decisions), README (What's new, Breaking changes), `SECURITY.md`.
6. Update `docs/checklist/checks.json`: 29 tools, schemas, removed-name guidance.
7. Update server instructions, prompts and hooks that name removed tools, and `.ai-badger/CLAUDE.md`.
8. Mark ready, wait for green CI and review. Merging a `VERSION` bump publishes a public release.
9. `Arasz/racmem-integrations` (separate PR): new tool names, a `query` alias for the `search` skill, plugin version bump.
10. After the release: re-check the Glama scores, close the tracked task, run the documentation-gap audit.

`data/glama-racmem-admin-reports.json` stays untracked.
