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
| R5 | Composition wires it once and feeds four `GetRequiredService<IEntryKindClassifier>()` calls. | `src/AiRaccoon/Setup/AppRegistrations.cs:77,189,195,375` |
| R6 | 84 test-side `new EntryKindClassifier()` arguments must lose one parameter. | `grep -rn "new EntryKindClassifier()"` → 84 hits in 30 files |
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
