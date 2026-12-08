# Performance details

The table in [README.md](../../README.md#performance) is the summary. This page holds what stands behind it: what
changed between 1.44.3 and 1.51.2, the device benchmark on an Apple M4, how to switch the execution provider, how to
contribute a benchmark from your own chip, and the retrieval-quality benchmark.

## What changed between 1.44.3 and 1.51.2

Between 1.44.3 and 1.51.2 the server went from up to a full core of CPU and a 6.8 GB footprint to about 2% of one
core and 1.75 GB, and embeds on the GPU with 30-90x less CPU per embed, at unchanged search quality
([report](../work/records/indexed/2026-09-25-performance-cpu-memory-gpu.md)).

## Device benchmark on an Apple M4

We can only speak for one chip so far: an Apple M4 (Mac16,12). The numbers below come from
`scripts/device-benchmark.py`, which drives the shipped product through the same corpus (225 docs files, 4914 chunks)
on each device, three repeats each. Every other Mac, and every Windows or Linux machine, is unmeasured.

| device on an M4                  | drain time | system energy | server CPU | p95 search latency |
|----------------------------------|------------|---------------|------------|--------------------|
| `coreml` (Neural Engine, opt-in) | 33 s       | 379 J         | 26 CPU-s   | 35-39 ms           |
| `mlx` (GPU, opt-in)              | 49 s       | 1146 J        | 37 CPU-s   | not measured       |
| `auto` (WebGPU, the default)     | 70 s       | 1389 J        | 42 CPU-s   | 51-88 ms           |

Medians over three repeats; latency is the range of per-repeat p95s over 50 searches. Search quality is the same on
every device.

## Switch to the Neural Engine on an M4

It embeds twice as fast as the default, at about a quarter of the energy and 40% less server CPU, and searches come
back faster:

```bash
racmem settings model device coreml
racmem serve --restart
```

The first start after switching compiles the model for the Neural Engine, about 40 s, while WebGPU keeps serving. The
compiled cache takes about 808 MiB in the data root, and later starts load in about a second. Newer chips (M5, M6)
have faster Neural Engines, so we expect the same advice to hold there, but we have not measured them.

## Run the benchmark on your chip

Running racmem on a different Apple silicon chip? Please run the benchmark and share the result. You need the tool
installed, a full clone of this repo (the script reads its corpus from git history), Python 3 with `httpx`, and AC
power. From the clone:

```bash
python3 -m venv .venv && .venv/bin/pip install httpx
.venv/bin/python scripts/device-benchmark.py --devices auto,mlx,coreml --repeats 3
```

It asks for your password once, for `powermetrics` (add `--no-power` to skip it), and takes 10-15 minutes. Then
[open an issue](https://github.com/Arasz/racmem/issues/new?title=Device%20benchmark%3A%20%3Cyour%20chip%3E) and paste
the `result.md` from the results folder it prints at the end. Full findings:
[device benchmark report](../work/records/indexed/2026-09-26-device-benchmark-m4.md) and
[performance report](../work/records/indexed/2026-09-25-performance-cpu-memory-gpu.md).

## Retrieval quality

Retrieval quality on a public dataset is a re-runnable script too: on LongMemEval-S (470 questions, session-level)
hybrid search puts an answer session in the top 5 for 97.7% of questions and in the top 10 for 99.6%. Method,
caveats and the command: [LongMemEval benchmark](benchmark.md).
