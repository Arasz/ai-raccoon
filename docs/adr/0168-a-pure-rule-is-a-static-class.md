# ADR-0168: A pure rule is a static class, not a port

**This document records a decision. It does not describe the running system.**

Date: 2026-12-08

Status: Accepted

## Context

`IEntryKindClassifier` declared six members — `Resolve`, `Classify`, `ToStoredValue`,
`FromStoredValue`, `ReadStoredKind`, `ResolveStoredValue` — and `EntryKindClassifier`
implemented all six. Every member is a pure function of its arguments: the class held no field,
no constructor and no dependency, and nothing about the answer depended on which instance
answered.

The port was injected into ten types: `EntryTools`, `ChunkBackfill`, `ChunkBoundaryRepair`,
`ChunkBudgetReconciler`, `FileIngestor`, `WorkspaceService`, `SqliteMemoryStore`,
`WriteChunks.InsertAsync`, `ChunkBoundaryRepairJob` and the `ChunkBackfillJob` in
`MaintenanceJobs`. `AppRegistrations` registered it once and passed it into three constructor
calls. No test substituted it: no `Substitute.For<IEntryKindClassifier>` and no mock exists
anywhere in the suite — every test constructed the real class and handed it over.

The 2.x release review recorded the shape as a deferred structural fault: "a 6-method interface
over pure functions with one implementation, injected into about 9 types. A static class beside
`EntryKindWireNames` would do" (`docs/work/records/indexed/2026-10-23-2x-release-review.md`). Issue #917
carries it as its first open item.

The project's own invariant already ruled on it. `.ai-badger/invariants/static-classes.md`:
"Static classes are allowed for extensions, constants, and pure functions — no state, no I/O, no
injectable dependencies. Anything with state, I/O, or dependencies is an injectable component."
A rule with six pure members and one implementation therefore had to be static, and the audit
that classified every utility class under that rule on 2026-08-06 concluded "0 conversions
required" — it never ratified an interface over pure functions
(`docs/work/records/indexed/2026-08-06-static-class-classification.md`).

## Decision

Delete the port. Hold the six functions as static members of `EntryKindClassifier`, a static
class in `src/AiRaccoon.Core/Memory/` beside `EntryKindWireNames`, and delete
`IEntryKindClassifier.cs`. No type takes the classifier by constructor any more, and
`AppRegistrations` registers nothing for it: a caller writes `EntryKindClassifier.Resolve(...)`
where it used to write `entryTypeClassifier.Resolve(...)`.

The six names, signatures, doc comments and behaviour stay as they were. The stored vocabulary
stays in `EntryKindWireNames`; this class reads and writes that vocabulary, it does not own it,
so the two remain separate classes.

No release is cut. `docs/changelog/README.md` states the rule: "A PR that leaves `VERSION` alone
cuts no release and adds no file: the entry of the release that next bumps `VERSION` describes
and names it." Nothing a user of the installed tool can observe changes here — no tool, no
schema, no CLI surface, no stored value — so `VERSION` stays at 6.0.1 and no changelog file is
added.

## Alternatives considered

- **Keep the port, delete only the DI registration.** Rejected: the class hierarchy is the fault,
  not the registration. The ten constructors would still carry a parameter that names a rule
  every caller applies identically.
- **Keep the port for a future fake.** Rejected: the seam has never been used. Five years of
  tests would have found the case that needs a different classifier, and none did — a file row is
  a file row. An unused seam is a parameter every caller pays for.
- **Move the six functions onto `EntryKindWireNames`.** Rejected: that class is the stored
  vocabulary, one word per kind. The shape rule — a row is a file when `path` equals
  `source_file` — is not a wire name, and folding it in would make one class answer two
  questions.
- **Make the class `internal` instead.** Rejected: `EntryTools` lives in the host assembly and
  `EntryKindClassifier` is a `Core` type; `internal` would need an `InternalsVisibleTo` that the
  port never needed.

## Consequences

- Eleven constructors across ten types lose a parameter, three `GetRequiredService<IEntryKindClassifier>()`
  calls and one `AddRequiredSingleton` registration disappear, and 96 test construction sites across
  51 files lose one argument (82 unqualified, 14 spelled
  `AiRaccoon.Core.Memory.EntryKindClassifier`), plus the 2 in the benchmark fixture.
  `EveryToolClass_InjectsOnlyInterfaces` still holds, because `EntryTools` now injects one fewer
  port rather than a concrete type.
- The rule is callable without an instance, so the test that pins it no longer needs a local
  named `classifier`. The compile-time cost is the gate: `new EntryKindClassifier()` stops
  compiling everywhere at once, so no call site can be missed silently.
- The C#/SQL parity guarantee is untouched — `MemorySql.EntryTypeFromShape` and
  `EntryTypeRuleParityTests` do not read this class through an interface.
- A future behaviour that genuinely needs a different classification per bank will need a new
  decision: the seam to put it behind no longer exists, and re-introducing one is the same
  argument as above, revisited with a caller in hand.
