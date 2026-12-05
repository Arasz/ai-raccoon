# Plan amendments — `air-log-sink-error-correlation`

Date: 2026-12-05. Plan revision 1, recorded at `plan_create`/`plan_replace`, has 11 steps.

Once `design-record-0156` and `schema-v25` left `pending`, `plan_replace` refuses by design
(`plan-in-progress`, HTTP 409) — the recorded plan is a contract, not a draft. The three corrections
below therefore travel in each lane's dispatch brief and are recorded here, rather than edited into
the stored plan. Everything else in revision 1 stands.

## A1 — `trace-context`: the listener belongs on an injected singleton, not a static class

Revision 1 said "add `src/AiRaccoon/Observability/TraceContext.cs` with an idempotent
`EnsureRegistered()`". A static class holding an installed `ActivityListener` is mutable static
state, which `.ai-badger/invariants/static-classes.md` allows only for extensions, constants and pure
functions. Ruling: the listener lives on an injected `ITraceContext` singleton registered in DI and
taken by `ToolCallMetrics`. An ADR exception was the alternative; a 10-line singleton is cheaper than
an exception to a rule the codebase otherwise keeps.

## A2 — `metrics-write-path`: parameter projection, and the pressure gauge that replaces `dropped`

1. **The projection cannot be reused.** Revision 1 said "one multi-row INSERT ... from the same
   `ToParameters` projection". `ToParameters` returns an anonymous object, and Dapper needs one flat
   set of uniquely named parameters for a 500-row `VALUES` list. Use a
   `Dictionary<string, object?>` with a per-row suffix (`Name0`, `Kind0`, …).
2. **`metrics.dropped` stops being a useful signal.** At a 100,000-point buffer the drop counter is
   structurally zero, so it can no longer act as the leading indicator of pressure. Add a per-pass
   `metrics.buffer.fill` gauge (the pump's queued count at drain time, written directly to the store
   like the other self-metrics) and a test for it.

## A3 — `release-mechanics`: two more places the number lives, and the EventId block

1. `docs/how-to/configure-ai-raccoon-server.md:398` carries a default table that still says
   `1000` measurements, and `docs/reference/cli-reference.md:212` describes the same knob. Both are
   in scope; the plan listed only the how-to for performance metrics.
2. The EventId record needs the **block row** (975–979) in its allocation table, not only a
   re-measured count prose: `LoggerMessageEventIdTests` has a block-coverage check, and a count alone
   does not tell the next author which ids are taken.

## Not amended

`R15` also suggested making `TraceContext` idempotent; A1 supersedes it. `R17`'s "no reader assumes
`batch_size ≤ 1000`" was verified by the reviewer (greps found no consumer of the series outside the
flusher), so the gauge change needs no reader migration.
