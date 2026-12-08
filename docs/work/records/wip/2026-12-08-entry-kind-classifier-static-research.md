# Research — `IEntryKindClassifier` becomes a static class (issue #917, item 1)

**Date:** 2026-12-08
**Branch:** `task/air-entry-kind-classifier-becomes-static`
**Base:** `origin/main` @ `db17a26c` (6.0.1)

## Objective

Delete the `IEntryKindClassifier` port and its one implementation and hold the same six
pure functions in a static class beside `EntryKindWireNames`. No behaviour change.

## Findings

| # | Claim | Evidence |
|---|---|---|
| R1 | The interface declares exactly six members, all pure: `Resolve`, `Classify`, `ToStoredValue`, `FromStoredValue`, `ReadStoredKind`, `ResolveStoredValue`. | `src/AiRaccoon.Core/Memory/IEntryKindClassifier.cs:1-88` |
| R2 | The single implementation holds no fields, no constructor, no I/O — `sealed class EntryKindClassifier : IEntryKindClassifier`. | `src/AiRaccoon.Core/Memory/EntryKindClassifier.cs:1-113` |
| R3 | No fake exists: nothing substitutes or mocks the port; every test constructs the real class. | `grep -rn "Substitute.For<IEntryKindClassifier>\|Mock<IEntryKindClassifier>"` → 0 hits |
| R4 | Ten production types take it by constructor: `EntryTools`, `ChunkBackfill`, `ChunkBoundaryRepair`, `ChunkBudgetReconciler`, `FileIngestor`, `WorkspaceService`, `SqliteMemoryStore` (primary + secondary ctor), `WriteChunks.InsertAsync`, `ChunkBoundaryRepairJob`, `MaintenanceJobs` (`ChunkBackfillJob`). | `grep -rn IEntryKindClassifier src` |
| R5 | Composition wires it once (`AddRequiredSingleton`) and feeds three `GetRequiredService<IEntryKindClassifier>()` calls. | `src/AiRaccoon/Setup/AppRegistrations.cs:77` (registration), `:189`, `:195`, `:375` (resolutions) |
| R6 | 96 test-side construction sites across 51 files must lose one parameter (82 unqualified, 14 qualified), plus 2 more in the benchmark fixture. | `git grep -oE "new (AiRaccoon\.Core\.Memory\.)?EntryKindClassifier\(" db17a26c -- tests` → 96 sites / 51 files; `-- benchmarks` → 2 |
| R7 | The static-class invariant *requires* this shape: static classes are allowed for pure functions with no state, no I/O, no injectable dependencies. | `.ai-badger/invariants/static-classes.md:1-8` |
| R8 | The 2026-08-06 static-class audit classified hand-rolled utilities under that same rule and concluded "0 conversions required" — it never ratified interfaces over pure functions. | `docs/work/records/indexed/2026-08-06-static-class-classification.md:1-20` |
| R9 | `StoredKind` / `StoredKindState` live in their own file, so deleting `IEntryKindClassifier.cs` removes no type the six functions return. | `src/AiRaccoon.Core/Memory/StoredKind.cs:1-31` |
| R10 | A SQL twin of the shape rule is exercised by a parity test; the refactor changes no SQL. | `src/AiRaccoon.Infrastructure/Sqlite/MemorySchema.cs:23-51`, `tests/AiRaccoon.Tests/Integration/Storage/EntryTypeRuleParityTests.cs` |

## Known unknowns / hypotheses

- **H1 (hypothesis, low risk):** no composition test asserts the *presence* of an
  `IEntryKindClassifier` registration. Verified by compiling and running the DI smoke
  suites after the change; the smoke tests resolve services, they do not enumerate ports.
- **H2 (hypothesis):** `EveryToolClass_InjectsOnlyInterfaces` (`LayeringRulesTests`)
  refuses non-interface constructor parameters on tool classes. `EntryTools` loses the
  parameter entirely, so the rule still holds. Re-run `LayeringRulesTests`.

## Gate for the change

Behaviour is unchanged, so the gate is the existing suite over the touched surface:
`EntryKindClassifierTests` (the six functions), `EntryTypeRuleParityTests` (C#/SQL parity),
`LayeringRulesTests` (no concrete injection), the maintenance/ingestion composition smoke
tests, plus a whole-solution build. Proof the gate can fail: invert `Classify`'s
`path == sourceFile` comparison and watch `Classify_KeysOnTheRowsShape` go red.

## Plan review outcome (architect, delegation d-31)

Verdict: APPROVE-WITH-CHANGES. Folded in:

| # | Finding | Verified here | Resolution |
|---|---|---|---|
| P1 | The decision step was "already done on main" at `b31756c1` | **False** — `git merge-base --is-ancestor b31756c1 db17a26c` exits 1; `b31756c1` is this worktree's own ADR commit. The reviewer read the worktree tree. | No change; rejected |
| P2 | Construction-site counts understated | **True** — 98 sites across 52 files (84 unqualified, 14 qualified), not 84/30 | Adopted |
| P3 | "four `GetRequiredService` calls" contradicted its own line numbers | **True** — three resolutions (`AppRegistrations.cs:189`, `:195`, `:375`) plus one registration (`:77`) | Adopted; ADR 0168 corrected |
| P4 | The nullability rationale lives only in the interface doc and would be deleted | **True** — `IEntryKindClassifier.cs:7-21` holds it; `EntryKindClassifier.cs:3-7` does not | Adopted: merge that paragraph into the class doc |
| P5 | No gate proves test assertions are untouched | **True** | Adopted: `assertions-unchanged` gate |
| P6 | Add a diff proof that the six bodies are unchanged | **True** — stronger than the `Classify`-only mutation | Adopted: `bodies-unchanged` gate |
| P7 | Add `McpServerSetupHostTests` to the touched suites | **True** — it builds the real host behind `EntryTools` | Adopted |
| P8 | Ruling on naming: keep all six on `EntryKindClassifier`, do not fold the vocabulary members into `EntryKindWireNames` | Accepted | No change |

`plan_replace` refuses once a step has left pending (`plan-in-progress`, 409), so the
instruction-level amendments above live here and in the implementation brief; the plan's DAG and
its acceptance criteria were already superset-compatible with them.
