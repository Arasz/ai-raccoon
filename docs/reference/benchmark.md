# LongMemEval retrieval benchmark

A public benchmark anyone can rerun. It measures how often the memory server puts the right
chat session in its top 5 and top 10 results, on a public dataset, in three search modes.

## What it measures

The dataset is LongMemEval-S, cleaned (Wu et al., ICLR 2025,
[xiaowu0162/LongMemEval](https://github.com/xiaowu0162/LongMemEval)). Each of its 500
questions comes with a haystack of about 48 chat sessions (around 115,000 tokens), and
`answer_session_ids` names the sessions that hold the answer.

For every question the script:

1. mints a fresh project (`save_project_id_token`) in one scratch bank,
2. ingests each haystack session as one memory entry with `add_memory`, using the session id
   as `sourceFile`,
3. drains pending embeddings (`embed_deferred_entries` until nothing is pending),
4. runs the question text through `query` in three modes and collapses the ranked chunks to a
   ranked list of distinct sessions.

| mode       | per-call weights  | legs that run                |
|------------|-------------------|------------------------------|
| `keyword`  | `vectorWeight=0`  | full-text search only        |
| `semantic` | `ftsWeight=0`     | vector search only           |
| `hybrid`   | none (defaults)   | both, fused with RRF         |

A weight of 0 removes its leg. The server skips a leg whose weight is 0
(`IsFtsQueried` and `IsVectorQueried` in `SearchQueryExtensions.cs`), and a fixture check
confirmed it: with `vectorWeight=0` the query "canine pet puppy" returned nothing against a
note about a golden retriever (no shared word), and with `ftsWeight=0` it returned that note.

### Metric

Session-level recall at k, using LongMemEval's own definition (`recall_any` in its
`eval_utils.py`): a question scores 1 when any answer session is in the top k distinct
sessions. The report also carries `recall_all` (every answer session is in the top k).
Abstention questions (ids containing `_abs`, 30 of 500) are skipped, as LongMemEval does,
so a full run scores 470 questions.

## Dataset

| field    | value                                                                                   |
|----------|-----------------------------------------------------------------------------------------|
| file     | `longmemeval_s_cleaned.json`                                                            |
| source   | `huggingface.co/datasets/xiaowu0162/longmemeval-cleaned`, commit `98d7416c24c778c2fee6e6f3006e7a073259d48f` |
| size     | 277,383,467 bytes (265 MiB)                                                             |
| license  | MIT                                                                                     |
| sha256   | `d6f21ea9d60a0d56f34a05b609c79c88a451d2ae03597821ea3d5a9678c3a442`                      |

The script downloads the file from that commit into `~/.cache/racmem-benchmark` (change it
with `--dataset-dir`), refuses to run when the sha256 differs, and never writes it into the
repository.

## Run it

Prerequisites: the tool on `PATH` (`racmem`; the script also finds the pre-4.0.0 command), its bundled embedding model
(see [Run the Python scripts](../how-to/run-the-python-scripts.md) for fetching model
weights), and `httpx` (install it from the list in [Python dependencies for scripts](../../scripts/PYTHON_DEPENDENCIES.md)).

Smoke run, 20 questions:

```bash
uv run python3 scripts/longmemeval-benchmark.py --limit 20 --out longmemeval-20.json
```

Full run, all 470 scored questions:

```bash
uv run python3 scripts/longmemeval-benchmark.py --out longmemeval-full.json
```

The script starts its own server on an ephemeral port with a temporary `--data-root` and
`--idle-timeout 0`, sets the bundled local embedding model, and removes the scratch bank when it
ends. It never uses port 7721 or the live bank. Progress goes to stderr, the JSON result to
stdout and to `--out`.

The JSON carries the dataset name and sha256, the binary version, the machine (CPU, cores, OS,
RAM), the number of questions, the seconds the run took, and per mode `recall_any@5`,
`recall_any@10`, `recall_all@5` and `recall_all@10`. `sessions_not_stored` counts sessions the
server declined to store (it should be 0).

## Measured

One full run: all 470 scored questions, on an Apple M4 (10 cores, 24 GB, macOS), binary
`3.0.1+6a72ada1` (the last release before the rename; 4.0.0 changes the command name and no search
code, see [ADR-0159](../adr/0159-public-name-becomes-racmem.md)), dataset sha256
`d6f21ea9...a442`, bundled `granite-embedding-small-english-r2`. It took 7,094 seconds (about 15
seconds a question) and stored every session (`sessions_not_stored` 0). The raw result is [committed](../work/records/wip/2026-12-06-longmemeval-full-run.json). The run has no repeats,
so it carries no spread.

| mode       | recall_any@5 | recall_any@10 | recall_all@5 | recall_all@10 |
|------------|-------------:|--------------:|-------------:|--------------:|
| `keyword`  | 0.974        | 0.987         | 0.847        | 0.915         |
| `semantic` | 0.964        | 0.979         | 0.834        | 0.930         |
| `hybrid`   | 0.977        | 0.996         | 0.883        | 0.943         |

`hybrid` is best in all four columns. Its lead over `keyword` is small: 0.2 points on
`recall_any@5`, and 0.9 on `recall_any@10` (4 questions of 470). It is larger on
`recall_all@5`, 3.6 points. On `recall_all@10`, `semantic` (0.930) beats `keyword` (0.915).
Differences under about 1 point are within what a single run can show.

## Caveats

- LongMemEval tests recall over chat history. This tool's strength is project and code memory
  (notes, decisions, source files), so these numbers say little about that use.
- Numbers compare with another system's published LongMemEval score only when that system used
  the same split (LongMemEval-S, cleaned), the same session-level `recall_any` metric, and the
  same abstention rule. Many published numbers use turn-level retrieval, other splits, or an
  end-to-end answer score. Those are not comparable.
- Each session is stored as one entry and the server chunks it. The reference LongMemEval
  retrieval code indexes sessions or turns directly. Chunking can move the numbers either way.
- Each question uses its own project, so questions never see each other's sessions. The three
  modes of one question share a project, and querying updates access counts, so the script
  rotates the order of the modes from question to question.
- Embedding and ingest time dominates a full run (about 115,000 tokens per question). Expect
  about two hours on the M4 above (16 seconds a question, 470 questions).
- Runs on a different machine, binary version or embedding model give different numbers. Compare
  only runs that carry the same dataset sha256 and binary version.
