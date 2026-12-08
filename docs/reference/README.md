# reference/

Information-oriented lookups consulted mid-task: tool contracts, environment variables,
packaging metadata. Filenames are bare nouns.

## Contents

- [`agent-memory-server.md`](agent-memory-server.md): the MCP server's complete
  agent-facing contract, 29 tools, 2 prompts, contexts, env vars, launch flags and
  transports, error shapes.
- [`ai-raccoon-ignore-template.ignore`](ai-raccoon-ignore-template.ignore): a commented
  starter `ai-raccoon.ignore` covering common noise families; copy it to a watched root
  and delete what doesn't apply.
- [`benchmark.md`](benchmark.md): the public LongMemEval-S retrieval benchmark, what it
  measures, the exact command to rerun it, and why its numbers are not comparable with
  other systems' scores by default.
- [`breaking-changes.md`](breaking-changes.md): what to do when you upgrade past each
  version, moved here from the README.
- [`cli-reference.md`](cli-reference.md): the complete `racmem` verb tree and the
  full ADR-0107 exit-code table, derived from the CLI's own command definitions.
- [`embedding-benchmark-report.html`](embedding-benchmark-report.html): the interactive
  report backing `embedding-benchmark.md`'s numbers.
- [`embedding-benchmark.md`](embedding-benchmark.md): measured retrieval quality and
  latency per embedding model, current bundled default first, with every metric
  explained and a size/speed recommendation.
- [`logging-event-ids.md`](logging-event-ids.md): the measured, zero-duplicate
  `[LoggerMessage]` `EventId` allocation across the solution, and how the table is
  reproduced.
- [`performance.md`](performance.md): what stands behind the README's performance table — the
  1.44.3-1.51.2 improvement, the M4 device benchmark, switching to the Neural Engine, and
  how to run the benchmark on your own chip.
- [`releases-and-publishing.md`](releases-and-publishing.md): how a GitHub release
  tag relates to (and doesn't guarantee) a nuget.org package, and how to check what's
  actually installable.
- [`search-parameters.md`](search-parameters.md): every `query` tuning
  parameter, its settings-table key, its CLI verb, and its default, with the
  precedence order between them.
- [`whats-new-history.md`](whats-new-history.md): archived release highlights,
  1.6.0 through 4.0.0, moved here from the README.
