# racmem

[![build](https://github.com/Arasz/racmem/actions/workflows/build.yml/badge.svg)](https://github.com/Arasz/racmem/actions/workflows/build.yml)
[![publish](https://github.com/Arasz/racmem/actions/workflows/publish.yml/badge.svg)](https://github.com/Arasz/racmem/actions/workflows/publish.yml)
[![NuGet](https://img.shields.io/nuget/v/racmem.svg)](https://www.nuget.org/packages/racmem)
[![MCP Registry](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fregistry.modelcontextprotocol.io%2Fv0.1%2Fservers%2Fio.github.Arasz%252Fracmem%2Fversions%2Flatest&query=%24.server.version&label=MCP%20Registry&prefix=v)](https://registry.modelcontextprotocol.io/?q=racmem)
[![M8ven Score](https://m8ven.ai/badge/mcp/arasz/racmem)](https://m8ven.ai/mcp/arasz/racmem)
[![Glama](https://glama.ai/mcp/servers/Arasz/racmem/badges/score.svg)](https://glama.ai/mcp/servers/Arasz/racmem)
[![io.github.Arasz/racmem — listed on Serverdex](https://serverdex.io/brand/badge.svg)](https://serverdex.io/server/io-github-arasz-racmem?utm_source=badge)
[![Racmem MCP on mcprush](https://mcprush.com/badge/racmem-mcp/score.svg)](https://mcprush.com/to/racmem-mcp?ref=badge)

An MCP server that gives AI agents persistent, project-scoped memory and a searchable index of the project's own code. It runs locally on .NET 11 and SQLite, with hybrid keyword and semantic search, workspace sandboxes, a shared
cross-project tier, and optional cloud sync.

![Terminal demo: save two facts, then find the right one by meaning](https://raw.githubusercontent.com/Arasz/racmem/main/docs/demo/demo.gif)

```mermaid
flowchart LR
    Agent["MCP client<br/>Claude Code / Hermes / IDE"] <-->|JSON-RPC over stdio| Proxy["racmem<br/>(proxy)"]
    Proxy <-->|authenticated loopback :7721| Server["racmem serve<br/>(HTTP backend)"]
    Server <--> Store[("memory.db<br/>FTS5 + vec0<br/>memory + code")]
    Server -.->|optional snapshot sync| Cloud[("S3 / Azure Blob")]
```

Documents outside repositories can use the built-in `shared` ID for ingestion and watches;
every project's default search includes them. See [shared document setup](docs/reference/agent-memory-server.md#documents-shared-across-projects).

## How it compares

Facts read from each project's README on 2026-12-06; "not stated" means the README does not say. The racmem column comes from this README and its docs.

| | racmem | mem0[^mem0] | basic-memory[^basic] | claude-mem[^cmem] |
|---|---|---|---|---|
| Runs locally without a cloud account | Yes; cloud sync is optional | Library and self-hosted server exist beside a cloud platform; the default embedding model is OpenAI `text-embedding-3-small` | Yes; local install keeps data on your disk, cloud is optional | Yes; memory lives in `~/.claude-mem`, cloud sync is opt-in; the installer's sign-in can be skipped |
| Storage | SQLite (`memory.db`, FTS5 and vec0) | Not stated | Markdown files; SQLite (default) or Postgres | SQLite and a Chroma vector database |
| Code index | Yes, a searchable index of the project's own code | Not stated | Not stated | Code navigation tools (`smart_search`, `smart_outline`, `smart_unfold`); an index is not stated |
| Per-project scope | Yes, notes partitioned by project id | Not stated (memory levels are user, session and agent) | Yes, named projects | Search filters by project |
| Hybrid search | Yes, keyword and vector search fused with Reciprocal Rank Fusion | Yes, semantic, BM25 keyword and entity matching; BM25 needs the `mem0ai[nlp]` extra | Semantic search, with vector and hybrid results | Chroma vector search on top of SQLite keyword search |
| MCP | Yes | Not stated | Yes | Yes |
| Language | C# (.NET 11) | Python | Python 3.12+ | TypeScript |
| License | MIT | Apache-2.0 | AGPL-3.0 | Apache-2.0 |

[^mem0]: [github.com/mem0ai/mem0](https://github.com/mem0ai/mem0), README and repository metadata, read 2026-12-06.
[^basic]: [github.com/basicmachines-co/basic-memory](https://github.com/basicmachines-co/basic-memory), README and repository metadata, read 2026-12-06.
[^cmem]: [github.com/thedotmack/claude-mem](https://github.com/thedotmack/claude-mem), README and repository metadata, read 2026-12-06.

## Quick Start

Install the global tool:

```bash
dotnet tool install -g racmem
```

Activate the bundled embedding engine. A fresh bank has no memory engine until you run this, and `query` stays keyword-only (it says so in its `warning`):

```bash
racmem model embedding set local
```

Add racmem to your agent's `.mcp.json`:

```json
{
  "mcpServers": {
    "ai-raccoon": { "command": "racmem" }
  }
}
```

The full walkthrough, including indexing your code, is [Get started with racmem](docs/tutorials/get-started-with-ai-raccoon.md).

## What's new

- The MCP surface drops from 43 tools to 29. Every tool declares input and output schemas; removed names have no aliases. [5.0.0 release notes](docs/changelog/5.0.0-smaller-tool-surface.md)
- `racmem serve --restart` refuses to stop a newer server and exits with code 45, so an old binary cannot take down a newer one (4.0.0). [CLI reference](docs/reference/cli-reference.md#exit-codes)
- The bank keeps its error log: warnings and errors persist with the stack and the settings in force, and join the metrics of the failing call on one trace id. Read it with `racmem logs dump`, shed it with `logs prune` (2.11.0). [Release notes](docs/changelog/2.11.0-error-log-sink-and-correlation.md)
- `get_entry` reports `corpus`, and workspace consolidation, `share_memory` and re-ingest keep each row's declared kind (2.9.0). [Release notes](docs/changelog/2.9.0-declared-kind-survives-copies.md)
- `racmem decisions import-semantica` previews, then imports, a Semantica export into the decision graph (2.6.0). [Release notes](docs/changelog/2.6.0-semantica-import.md)
- A watcher buffer overflow rescans within seconds, and `watch.buffer-size.global` sets the buffer size (2.5.0). [Release notes](docs/changelog/2.5.0-watcher-overflow-rescan.md)
- Agents record decisions with versions, status and typed links, and `racmem decisions export|preview` reads them back (2.4.0). [Release notes](docs/changelog/2.4.0-native-decision-graph.md)
- The log names where ONNX Runtime placed each model's nodes, per execution provider (2.3.0). [Release notes](docs/changelog/2.3.0-onnx-node-placement-log.md)
- Query hits name their `entryKind`, which passes straight into `get_entry` for `memory` and `file` hits (2.2.0). [Release notes](docs/changelog/2.2.0-entry-kind-on-query-hits.md)
- `query entryType=memory|file|code` picks what to search; omit it to search everything (2.1.0). [Upgrade notes](docs/changelog/2.1.0-typed-search-memory-ttl.md)
- The built-in `shared` target indexes documents outside a repository, with no project id to mint (1.62.0). [Release notes](docs/changelog/1.62.0-shared-document-watches.md)
- `racmem watch add|remove|status` manage watches from a terminal, and the watcher indexes Jupyter notebooks by cell (1.59.0). [CLI reference](docs/reference/cli-reference.md)
- `racmem encryption 1password` keys the bank from an SSH Key item in 1Password (1.58.0). [ADR-0132](docs/adr/0132-1password-cli-as-a-second-bank-key-source.md)
- `racmem project id register|get|check` and the `get_project_id` tool find the id a project already uses (1.57.0). [ADR-0127](docs/adr/0127-reads-need-a-registered-project-id.md)
- On Apple silicon the bundled engine can run on the Neural Engine, opt-in (1.53.0). [How-to](docs/how-to/configure-embedding-engines.md)
- On Windows and Linux x64 the bundled engine runs on the GPU through WebGPU (1.52.0). [How-to](docs/how-to/configure-embedding-engines.md)

Older releases: [What's new history](docs/reference/whats-new-history.md). A release tag is not proof of a nuget.org package, see [Releases and publishing](docs/reference/releases-and-publishing.md).

## Breaking changes

Upgrading from an older version? Check [Breaking changes](docs/reference/breaking-changes.md) for what to do past each version. The latest one is 5.0.0: update the MCP tool names and schemas. [Old-to-new tool map](docs/changelog/5.0.0-smaller-tool-surface.md)

## Performance

Between 1.44.3 and 1.51.2 the server went from up to a full core of CPU and a 6.8 GB footprint to about 2% of one core and 1.75 GB, and embeds on the GPU with 30-90x less CPU per embed, at unchanged search quality
([report](docs/work/records/indexed/2026-09-25-performance-cpu-memory-gpu.md)).

We can only speak for one chip so far: an Apple M4 (Mac16,12). The numbers below come from `scripts/device-benchmark.py`, which drives the shipped product through the same corpus (225 docs files, 4914 chunks) on each device, three repeats
each. Every other Mac, and every Windows or Linux machine, is unmeasured.

| device on an M4                  | drain time | system energy | server CPU | p95 search latency |
|----------------------------------|------------|---------------|------------|--------------------|
| `coreml` (Neural Engine, opt-in) | 33 s       | 379 J         | 26 CPU-s   | 35-39 ms           |
| `mlx` (GPU, opt-in)              | 49 s       | 1146 J        | 37 CPU-s   | not measured       |
| `auto` (WebGPU, the default)     | 70 s       | 1389 J        | 42 CPU-s   | 51-88 ms           |

Medians over three repeats; latency is the range of per-repeat p95s over 50 searches. Search quality is the same on every device.

**On an M4, switch to the Neural Engine.** It embeds twice as fast as the default, at about a quarter of the energy and 40% less server CPU, and searches come back faster:

```bash
racmem settings model device coreml
racmem serve --restart
```

The first start after switching compiles the model for the Neural Engine, about 40 s, while WebGPU keeps serving. The compiled cache takes about 808 MiB in the data root, and later starts load in about a second. Newer chips (M5, M6) have
faster Neural Engines, so we expect the same advice to hold there, but we have not measured them.

Running racmem on a different Apple silicon chip? Please run the benchmark and share the result. You need the tool installed, a full clone of this repo (the script reads its corpus from git history), Python 3 with `httpx`, and AC power.
From the clone:

```bash
python3 -m venv .venv && .venv/bin/pip install httpx
.venv/bin/python scripts/device-benchmark.py --devices auto,mlx,coreml --repeats 3
```

It asks for your password once, for `powermetrics` (add `--no-power` to skip it), and takes 10-15 minutes. Then [open an issue](https://github.com/Arasz/racmem/issues/new?title=Device%20benchmark%3A%20%3Cyour%20chip%3E) and paste the
`result.md` from the results folder it prints at the end. Full findings: [device benchmark report](docs/work/records/indexed/2026-09-26-device-benchmark-m4.md) and [performance report](docs/work/records/indexed/2026-09-25-performance-cpu-memory-gpu.md).

Retrieval quality on a public dataset is a re-runnable script too: on LongMemEval-S (470 questions, session-level) hybrid search puts an answer session in the top 5 for 97.7% of questions and in the top 10 for 99.6%. Method, caveats and the command: [LongMemEval benchmark](docs/reference/benchmark.md).

## What it does

| Feature               | What you get                                                                                                                                                                                                                                                                                 | Docs                                                                                                                                                        |
|-----------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Project-scoped memory | Notes partitioned by project id, in `~/.ai-raccoon` or `<project>/.ai-raccoon`                                                                                                                                                                                                               | [Capabilities](docs/explanation/agent-memory-capabilities.md#storage-architecture-and-scope-partitioning)                                                   |
| Hybrid search         | FTS5 keyword and vec0 vector search, fused with Reciprocal Rank Fusion, with relevance floors and per-hit evidence                                                                                                                                                                           | [Search pipeline](docs/explanation/agent-memory-capabilities.md#hybrid-search-pipeline-fts5--vec0--rrf) · [Parameters](docs/reference/search-parameters.md) |
| Code corpus           | A separate, never-synced index of 37 source extensions across C#, F#, Java, Kotlin, Scala, Python, Ruby, PHP, Lua, shell, TS/JS, Vue, Go, Rust, C/C++, Objective-C, Swift, HTML, CSS/SCSS, SQL, Terraform/HCL and Gherkin; `query entryType=code` or all types, `get_entry` by hash and type | [How-to](docs/how-to/search-the-code-corpus.md) · [Dossier](docs/features/code-corpus/)                                                                     |
| File watching         | Watched directories re-ingest on change, honouring `ai-raccoon.ignore` ([template](docs/reference/ai-raccoon-ignore-template.ignore))                                                                                                                                                        | [Dossier](docs/features/file-watcher/)                                                                                                                      |
| Workspace sandboxes   | Isolated in-progress notes that consolidate into the project or get discarded                                                                                                                                                                                                                | [Workspaces](docs/explanation/agent-memory-capabilities.md#workspace-sandbox-context-lifecycle)                                                             |
| Shared tier           | Cross-project facts promoted by `share_memory`, exempt from decay                                                                                                                                                                                                                            | [Shared tier](docs/explanation/agent-memory-capabilities.md#propose-and-shared-promotion-tier)                                                              |
| Rating and decay      | Retrieval raises a memory's rating; a background sweep expires what nobody uses                                                                                                                                                                                                              | [Degradation](docs/explanation/agent-memory-capabilities.md#memory-rating-and-degradation-sweep-reaper)                                                     |
| Decision graph        | Versioned project decisions with status and typed links; agents record and query over MCP, while bulk export and preview use `racmem decisions`                                                                                                                                          | [Record decisions](docs/how-to/record-project-decisions.md)                                                                                                 |
| Cloud sync            | Optional S3 or Azure Blob snapshot sync with optimistic locking                                                                                                                                                                                                                              | [Architecture](docs/explanation/architecture.md#sync-cycle)                                                                                                 |
| Encryption at rest    | Page-level ChaCha20 via `AIRACCOON_DB_PASSPHRASE`, rekeyable                                                                                                                                                                                                                                 | [Configure](docs/how-to/configure-ai-raccoon-server.md#manage-database-encryption) · [Rekey](docs/how-to/rekey-an-encrypted-bank.md)                        |
| Telemetry             | OpenTelemetry metrics and traces, OTLP export, `get_statistics section=engine`                                                                                                                                                                                                                | [Monitor](docs/how-to/monitor-and-export-telemetry.md) · [Metrics](docs/how-to/read-performance-metrics.md)                                                 |

Every MCP tool and its parameters are in the [tool reference](docs/reference/agent-memory-server.md); every command, option and exit code is in the [CLI reference](docs/reference/cli-reference.md).

## Embedding models

Memory and code each have their own engine. Both default to the same bundled model, so nothing is downloaded.

| Engine            | Model                                                                                                   | Dimensions        | Notes                                                                                            |
|-------------------|---------------------------------------------------------------------------------------------------------|-------------------|--------------------------------------------------------------------------------------------------|
| Bundled (default) | `granite-embedding-small-english-r2`, fp16                                                              | 384               | Memory and code. GPU through WebGPU on macOS, Windows and Linux x64; CPU on linux-arm64 and musl |
| Downloaded        | Any Hugging Face model with a `tokenizer.json` or a WordPiece/SentencePiece vocab, via `model download` | from the model    | Memory or code                                                                                   |
| Remote            | Any OpenAI-compatible `/v1/embeddings` endpoint                                                         | from the endpoint | Memory only                                                                                      |

Against the previous defaults, granite scores memory nDCG@10 0.632 (MiniLM 0.605) and code MRR@10 0.788 over 12 languages (MiniLM 0.643, code-daemon-embed-v1 0.391). With identifier-aware code search on top, code nDCG@5 went from 0.501 to
0.824. Sources: [ADR-0108](docs/adr/0108-one-bundled-engine-granite-small-fp16-on-the-gpu.md), [code retrieval eval](docs/work/records/indexed/2026-09-23-code-retrieval-eval-results.md). Setup and the full model
table: [Configure embedding engines](docs/how-to/configure-embedding-engines.md) · [Benchmarks](docs/reference/embedding-benchmark.md).

## Running the server

```bash
racmem        # proxy (what MCP clients run): attaches to the backend, starting it if needed
racmem serve  # the HTTP backend: owns the bank, idle watchdog, token-authenticated loopback
racmem serve observability counters   # live counters via dotnet-counters
```

Ports, environment variables, encryption and upgrades: [Configure and run the server](docs/how-to/configure-ai-raccoon-server.md).

## Project layout

```text
src/AiRaccoon/                 # CLI, proxy and MCP tool handlers (thin)
src/AiRaccoon.Core/            # Domain: memory, search fusion, chunking, workspaces, rating
src/AiRaccoon.Infrastructure/  # SQLite store, embeddings, sync, maintenance jobs
tests/AiRaccoon.Tests/         # xUnit v3 suite (about 5,500 test methods)
benchmarks/                    # BenchmarkDotNet and retrieval benchmarks
scripts/                       # Python tooling, see docs/how-to/run-the-python-scripts.md
```

Design background: [Architecture](docs/explanation/architecture.md) and the [ADRs](docs/adr/README.md).

## Integrations

Skills and harness integrations (Claude Code first; pi and Codex planned) live in [racmem-integrations](https://github.com/Arasz/racmem-integrations). racmem works without it.

## Documentation

[Documentation tree](docs/README.md): [tutorials](docs/tutorials/README.md), [how-to](docs/how-to/README.md), [explanation](docs/explanation/README.md), [reference](docs/reference/README.md), [ADRs](docs/adr/README.md).

## Contributing & Security

- [CLAUDE.md](CLAUDE.md) holds repo conventions, including the mandatory TDD workflow.
- Before packing the tool from source, run `python3 scripts/download-embedding-model.py`. The bundled
  model's weights are downloaded, not committed, and `dotnet pack` stops without them.
- The same file is what a plain `dotnet build` needs to *run*: the weights are gitignored, so a
  fresh clone or a `git archive` build has an incomplete `Models/` directory and every write and
  every search answers `unexpected-error: EmbeddingModelRejectedException` — which reads as a
  product bug and is not one. Copy `model_fp16.onnx_data` from an installed build's output
  directory, or run `racmem model download`, and the build behaves like the installed tool.
- Report security issues privately per [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE). Copyright (c) 2026 Rafał Araszkiewicz.
