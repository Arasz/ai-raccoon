# Plan: rename the public surface to racmem, and make it findable (4.0.0)

**Date:** 2026-12-06 · **Task:** `air-rename-publish-registry-readme-benchmark` · **Decision:** [ADR-0159](../adr/0159-public-name-becomes-racmem.md)
**Inputs:** [research](2026-12-06-rename-and-reach-research.md), [owner rulings](2026-12-06-rename-and-reach-feedback.md)

Top-level criterion: every step's acceptance criteria are checked and met.

| id | title | depends_on | acceptance criteria | gate |
|---|---|---|---|---|
| S0 | Registry namespace case | — | Accepted string known with source line | Done: `io.github.Arasz/racmem` (research F17) |
| S1 | ADR-0159 | S0 | Nygard shape, index row present | `AdrIndexTests` green |
| S2 | Command name from build metadata + allowlist gate | S1 | `ToolName` reads `AssemblyMetadata("ToolCommandName")`; `BackendLaunchArguments.ExecutableFileName` derives from it; `PublicNameAllowlistTests` fails on a planted literal | Red then green of the new test classes; `dotnet build AiRaccoon.slnx` |
| S3 | User-facing command strings use the derived name | S2 | Built with `-p:ToolCommandName=racmem`, help and MCP instructions say `racmem …`; allowlist holds only kept contracts (ADR-0159 §3) | Changed test classes green; repo-wide source gates |
| S4 | Package metadata flip + legacy stderr notice | S2 | Default pack gives `racmem` with command `racmem`; legacy pack (`-p:PackageId=ai-raccoon -p:ToolCommandName=ai-raccoon`) prints exactly one stderr line, stdout clean; README carries `<!-- mcp-name: io.github.Arasz/racmem -->`; `server.json` name/identifier updated | Notice test red first; `VersionContractTests`; `scripts/verify-tool-package.py` for both ids |
| S5 | publish.yml: `legacy` input, both id sets, registry job | S4 | Globs and verify scripts take the id; registry job with job-scoped `id-token: write`, pinned + cosign-verified `mcp-publisher`, bounded nuget poll, `login github-oidc`, `publish`; actions pinned to SHAs | `WorkflowActionPinTests`; `actionlint`; Python tests for parametrized scripts (red first) |
| S6 | Scripts and manual checklist | S3 | Scripts call `racmem` (fallback `ai-raccoon` where they locate a binary); checklist commands use `racmem` | stdlib scripts-harness list green; `checks.json` parses |
| S7 | Live docs + move how-to | S3, S8 | No live doc tells users to run `ai-raccoon …` except the move how-to; BDD bindings unchanged | live-doc check seen red on a planted line; `dotnet test --filter Category=bdd`; docs tests |
| S8 | Measure frozen-binary skew | S1 | Measured (research F18): old binary refuses a newer bank; old `serve --restart` stops a newer server. ADR-0159 §6 guard is required before release (PR #988): newer server stays running after refusal; same-version restart still succeeds (control) | Repro on a scratch bank (`--data-root`, `--port` ≠ 7721); guard tests in #988 |
| S9 | Release 4.0.0 | S3–S8 | VERSION, changelog `4.0.0-renamed-to-racmem.md`, README What's new + Breaking changes link | CI green, not short-circuited; merge after owner actions 1–2 |
| S10 | Post-publish proof | S9 | `racmem` installs and runs 4.0.0; `ai-raccoon` 4.0.0 prints the notice; registry returns the server; cross-command proxy attach works | scoped `run-manual-checklist` + the four commands |
| S11 | README comparison table | S7 | Every cell for mem0, basic-memory, claude-mem links its source, dated | cell-by-cell link check |
| S12 | Demo GIF from VHS tape | S10 | `docs/demo/demo.tape` regenerates the committed GIF; ≤ 5 MB | `vhs docs/demo/demo.tape` |
| S13 | Public benchmark (separate PR) | S10 | LongMemEval-S, sha256-checked, not committed; recall@5/@10 for keyword/semantic/hybrid; JSON with dataset hash, version, machine; weight 0 shown to drop that leg | unit tests red first; 5-question smoke; one full run attached |
| S14 | awesome-mcp-servers PR | S10, S11 | Entry in that repo's format, links `Arasz/racmem` | PR open, its CI green |

PR grouping: PR-A = S0+S1 (#986) · PR-B = S2+S3+S4 · PR-C = S5+S6 · PR-D = S7 (+S8 findings) · PR-E = S9 · after release: S11+S12, S13, S14 external.

## Owner actions, in order

### Before merging #999

1. Check that #999 is green on its latest head, and that `build-fast`, `build-slow` and `build-bdd` ran for minutes, not seconds.
2. Check that no review thread is open and the branch is up to date with `main` (the ruleset requires both).
3. Rename the GitHub repo `Arasz/ai-raccoon` → `Arasz/racmem` (Settings → General). Rename `Arasz/ai-raccoon-integrations` → `Arasz/racmem-integrations` at the same time.
4. On nuget.org (account → Trusted Publishing), set the policy's repository to `racmem`. Keep workflow `publish.yml` and environment `production`. The policy covers every package of its owner, so the new ids need no entry of their own ([docs](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing#policy-ownership)).
5. Tell the open agent sessions about the rename; each clone then runs `git remote set-url origin https://github.com/Arasz/racmem.git`.

### Merge and publish

6. Approve and merge #999. The merge tags `v4.0.0` and creates the GitHub release by itself (`release.yml`). It publishes no package.
7. Run `publish.yml` once, with `legacy: true` (`gh workflow run publish.yml -f legacy=true`), then approve `production`. Without `legacy`, the final `ai-raccoon` 4.0.0 is not published.
8. If the push or the registry job fails, fix the cause and rerun the failed jobs (`--skip-duplicate` makes the push safe to repeat).

### After the release is live

9. Prove the release (S10; a session can do this).
10. Switch the local install: `dotnet tool install -g racmem`, change `command` in `.mcp.json` to `racmem`, `dotnet tool uninstall -g ai-raccoon`. Tell the other sessions first.
11. Deprecate every version of `ai-raccoon`, `ai-raccoon.<rid>` ×6 and `arasz.ai-raccoon` on nuget.org, with `racmem` as the alternate.
12. After step 11, send the popularity-transfer email below to account@nuget.org.
13. `brew install vhs` for S12.
14. Approve the awesome-mcp-servers PR text (S14).

### Email to nuget.org

Subject: Popularity transfer request: ai-raccoon and arasz.ai-raccoon to racmem

> Hello,
>
> I own the packages `ai-raccoon`, `arasz.ai-raccoon` and `racmem` on nuget.org. The tool was renamed to `racmem`; it is the same .NET global tool with the same function.
>
> Please transfer the popularity of `ai-raccoon` and `arasz.ai-raccoon` to `racmem` (a consolidation of two legacy packages).
>
> - Every version of both legacy packages is deprecated and points to `racmem`.
> - `racmem` has a stable release, 4.0.0.
> - Neither legacy package has received a popularity transfer before.
>
> If the per-platform packages (`ai-raccoon.<rid>` to `racmem.<rid>`) can be transferred too, please include them.
>
> Thank you

## Remaining work for sessions, in order

| step | what | starts when |
|---|---|---|
| S10 | Install `racmem` and `ai-raccoon` 4.0.0 from nuget.org, check the notice, the registry entry and the cross-command attach | publish succeeded |
| S12 | Run `docs/demo/demo.tape` (never run yet), commit the GIF, embed it in the README | S10, owner step 13 |
| S14 | awesome-mcp-servers PR | S10, owner step 14 |
| S15 | Integrations repo: remaining names, links, tests | S10, owner step 3 |
| S16 | ai-badger: commands, templates, tests; also the hermes test shim that still says `ai-raccoon` | S10 |
| S17 | Home page: links and one rename line in articles, full rename on main and project pages | S10 |

Done already: S0–S9 (S9 waits for the #999 merge), S11 (comparison table) and S13 ([benchmark](../reference/benchmark.md)).

## Open risks

- A Trusted Publishing policy that still names the old repo fails the push (`--skip-duplicate` makes a rerun safe after the policy fix).
- The registry README check reads the indexed package; a timeout needs a manual job rerun.
- Frozen `ai-raccoon` 4.0.0 against later schema changes (S8); `serve --restart` from the older command can downgrade a running newer server.
- `racmem` starts with 0 downloads until nuget.org consolidates.
- Benchmark: dataset license and size; long embed drains need `--idle-timeout 0`; a zero weight may not fully remove a fusion leg.
- Framework copies under `.ai-badger/` keep the old name until a framework follow-up.

## Phase 2 — connected repos (after the release is live and the repo is renamed)

Owner ruling 2026-12-06: change the connected repos at the end, and rename the integrations repo together with the main repo. One PR per repo, merged on the session's own review (no review bot is available). Measured on 2026-12-06 (`gh search code`): `ai-badger` 283 files mention `ai-raccoon`, `arasz-home-page` 95, `ai-raccoon-integrations` 55. History stays: `docs/changelog`, `docs/work`, `docs/adr` and `docs/plans` in each repo are records and are not rewritten.

| id | repo | depends_on | change | acceptance criteria | gate |
|---|---|---|---|---|---|
| S15 | `Arasz/ai-raccoon-integrations` (public) | S10, owner action 1 | Rename the repo to `Arasz/racmem-integrations` at the same time as `ai-raccoon` → `racmem` (GitHub redirects the old URL). Update `common/src`, `harness/**`, `.claude-plugin/marketplace.json`, README, `docs/design`, workflows and tests: binary name `racmem` (fall back to `ai-raccoon` where a plugin finds the binary), install lines, repo links. Keep the MCP server key `ai-raccoon` and project ids that ADR-0159 §3 keeps. | `command grep -rn "ai-raccoon"` outside the allowlist is empty; plugin marketplace entry resolves under the new repo name | `bun test` (and the repo's CI) green; red-first check on the allowlist scan |
| S16 | `Arasz/ai-badger` (public, framework) | S10 | Skill `ai-raccoon-memory` and the scripts under `skills/ai-raccoon-memory/scripts`, templates for `.ai-badger/CLAUDE.md` and MCP-tool sections, docs and tests: commands become `racmem`; the MCP server key and `mcp__ai-raccoon__*` tool ids stay (kept contract). Bump ai-badger's own version and changelog per its rules. A `den-refresh` follow-up in each scaffolded repo is the owner's call. | Scaffolding a fresh project gives `racmem` commands and a working memory-first hook; tests under `tests/` green | ai-badger test suite; scaffold smoke run on a scratch dir |
| S17 | `Arasz/arasz-home-page` (private) | S10 | Two rules (owner ruling 2026-12-06). **Existing articles** (`content/articles`, `content/linkedin`, `frontend/src/app/data/articles`): only the links change (repo, NuGet, docs URLs → `racmem`), and each article gets one line saying the tool was renamed: `ai-raccoon (racmem)`; prose keeps the name that was true when it was written. **Main page and the project page** (and the project's data under `frontend/src/app/data`): full rename and update to `racmem`: name, install lines, links, descriptions, feature list for 4.0.0. The vendored `.ai-badger` copy follows ai-badger (S16), not this step. | Articles: every old link resolves or is replaced, each carries the rename line; main and project pages show only `racmem` | Site build, lint and tests; `git grep -n "ai-raccoon"` over page and project files empty outside the allowlist; article diff is links plus one line each |

Phase 2 needs no owner action beyond the repo renames (owner step 3) and the review of each PR. Change local clone remotes with `git remote set-url`, never by editing `.git`.
