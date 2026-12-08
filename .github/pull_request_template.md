<!-- One pull request carries one task. Say what a user of the tool now sees that they did not see before. -->

## What changed

## Why

Closes #

## How it is proved

<!-- The test that fails without this change, and the command you ran. -->

- Test:
- Command:

## Checklist

- [ ] `dotnet build` is green
- [ ] The tests that cover this change pass (`dotnet test --project tests/AiRaccoon.Tests --filter "Speed=Fast&Performance!=Benchmark"` at minimum)
- [ ] A failing test came first for every behavior change
- [ ] Every document this change makes wrong is updated here
- [ ] `VERSION` is bumped, with `docs/changelog/{version}-{slug}.md` and its line in `docs/changelog/README.md`, when this change cuts a release
- [ ] An ADR is added under `docs/adr/` and indexed in `docs/adr/README.md` when this change alters architecture
- [ ] No credential, private path, memory-bank content or personal data appears in this diff
