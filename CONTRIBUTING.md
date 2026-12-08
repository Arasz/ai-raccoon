# Contributing to racmem

Thanks for your interest in racmem. This file says how to report a problem, how to build and
test the repository, and what a pull request carries before it merges.

racmem is an MCP server that gives AI agents persistent, project-scoped memory and a searchable
index of the project's own code. It runs locally on .NET 11 and SQLite. `README.md` describes
what the tool does and how users install it. `docs/` is the specification.

## Ways to contribute

- **Report a bug.** Use the bug report form and name the version you ran.
- **Ask for a feature.** Use the feature request form and describe what you cannot do today.
- **Fix documentation.** A small fix needs no prior issue.
- **Send a code change.** Open an issue first when the change is more than one focused fix.
- **Review an open pull request.**

Read `CODE_OF_CONDUCT.md` before you take part. Everyone who contributes agrees to it.

Found a security problem? Do not open an issue. `SECURITY.md` says how to report it privately.

## Before you start

Check the open issues and pull requests. Someone may already be at work on the same problem.

A change that alters architecture needs an architecture decision record. `docs/adr/README.md`
explains the format and the index rule: an ADR is numbered, added to the index, and never
edited after it reaches Accepted. A later decision is a new number.

## Set up the repository

You need:

- The .NET SDK at version 11.0.100. `global.json` pins it and accepts newer patch releases.
- Git.
- Python 3.12 or later with `uv`, only when you change `scripts/`. See
  [Run the Python scripts](docs/how-to/run-the-python-scripts.md).

```bash
git clone https://github.com/Arasz/racmem.git
cd racmem
dotnet build
```

The bundled embedding model's weights are downloaded, not committed. A build compiles without
them, but the built binary cannot index or search until they are present. Download them before
you run the tool from source:

```bash
racmem model download
```

A missing model answers `unexpected-error: EmbeddingModelRejectedException`, which reads as a
product bug and is not one.

## Build and test

Build the whole solution from the repository root:

```bash
dotnet build
```

Tests carry traits, so you can run one group at a time. The first group is the fast set, and it
is the one to run while you work:

```bash
dotnet test --project tests/AiRaccoon.Tests --filter "Speed=Fast&Performance!=Benchmark"
```

CI runs the remaining groups as separate jobs:

```bash
dotnet test --project tests/AiRaccoon.Tests --filter "Category=bdd"
dotnet test --project tests/AiRaccoon.Tests --filter "Speed=Slow&Performance!=Benchmark"
dotnet test --project tests/AiRaccoon.Tests --filter "Speed=Nightly&Performance!=Benchmark"
```

Tests marked `Performance=Benchmark` are benchmarks, and no required check runs them.

## Make a change

1. Branch from the current main branch:
   `git fetch origin main && git switch -c fix/short-slug origin/main`
2. Write the test first. A behavior change starts with a test that fails because the behavior is
   missing or wrong, and the same change makes it pass.
3. Run the group above that covers what you touched.
4. Commit in small steps. A message follows the history in `git log`: a type, an optional scope,
   then a sentence in the imperative mood, for example
   `fix(cli): --quiet still silences the disclosure`.
5. Push the branch and open a pull request. A draft is welcome while the work is in progress.

One pull request carries one task. Split unrelated changes into separate pull requests.

## What a pull request carries

- A description of what a user of the tool now sees that they did not see before, and the issue
  it closes.
- The test that fails without the change, named in the description.
- Every document the change makes wrong, updated in the same pull request.
- A `VERSION` bump and a changelog entry when the change cuts a release: add
  `docs/changelog/{version}-{slug}.md` plus its line in `docs/changelog/README.md` in the same
  pull request that bumps `VERSION`. A pull request that leaves `VERSION` alone cuts no release
  and adds no file.
- An ADR, indexed in `docs/adr/README.md`, when the change alters architecture. `AdrIndexTests`
  fails the build when the index and the directory disagree.
- The current tool name in user-facing prose. `LiveDocsNameTests` scans `README.md`,
  `SECURITY.md`, this file and the documentation folders, and fails when the old name appears
  outside the allowlist that keeps it for migration text and file names.

## What CI checks

`.github/workflows/build.yml` runs on every pull request. Three status checks are required
before merge: `build-fast`, `build-bdd` and `build-slow`. A classifier job decides whether the
diff touches code, so a documentation-only pull request still reports those three checks as
passed without running the suite.

Two more jobs run beside them. `scripts-harness` runs the standard-library subset of
`scripts/tests`. `build-nightly-gates` runs the `Speed=Nightly` group when a maintainer adds the
`run-nightly-gates` label.

## Code style

`Directory.Build.props` turns warnings into errors, enables nullable reference types, and turns
on the latest analyzers and code-style checks. A clean `dotnet build` locally is a clean build on
CI.

Conventions a reader will notice:

- A doc comment states the contract in one to three lines: what the thing is and how to call it.
- Argument validation goes through a guard helper, not a hand-written null check.
- Logging goes through a nested partial `Log` class with `[LoggerMessage]` methods, not
  `logger.LogInformation(...)`.
- NuGet versions live in `Directory.Packages.props`. A `PackageReference` carries no `Version`.
- The domain layer stays free of framework, persistence and SDK dependencies. The MCP and CLI
  layers stay thin and hold no business rules.

## License

racmem is MIT licensed, see `LICENSE`. A contribution is accepted under the same license.
