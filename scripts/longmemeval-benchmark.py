#!/usr/bin/env python3
"""Public, re-runnable retrieval benchmark: LongMemEval-S session recall through the memory server.

For each question it mints a fresh project in one scratch bank, ingests every haystack session as a
memory entry (source file = session id), drains pending embeddings, then runs the question in three
modes and scores session-level recall at 5 and 10 against `answer_session_ids`:
keyword-only (vectorWeight=0), semantic-only (ftsWeight=0) and hybrid (bank defaults).

Usage:
    python3 scripts/longmemeval-benchmark.py [--limit N] [--binary PATH] [--dataset-dir DIR]
        [--out result.json] [--keep-scratch]

Needs httpx (the repo's .venv has it) and an embedding model reachable by `model embedding set local`.
The dataset (265 MiB) is downloaded once from a pinned Hugging Face commit into --dataset-dir
(default ~/.cache/racmem-benchmark), verified against a pinned sha256, and never committed.
The server runs in a temp data root on an ephemeral port (never 7721, never the live bank).
See docs/reference/benchmark.md for the metric, caveats and the full-run command.
"""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "src"))

from benchmark import dataset  # noqa: E402
from benchmark.machine import machine_info  # noqa: E402
from benchmark.runner import build_report, run_questions  # noqa: E402
from tool_binary import resolve_binary  # noqa: E402


def binary_version(binary: str) -> str:
    result = subprocess.run([binary, "--version"], capture_output=True, text=True, check=True)
    lines = (result.stdout + result.stderr).strip().splitlines()
    return lines[0] if lines else "unknown"


def configure_embeddings(binary: str, data_root: Path, port: int) -> None:
    """`model embedding set local` dials the server, so it always gets the scratch port, never 7721."""
    subprocess.run(
        [binary, "--data-root", str(data_root), "--port", str(port), "model", "embedding", "set", "local"],
        check=True,
        capture_output=True,
        text=True,
        timeout=1800,
    )


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--limit", type=int, default=None, help="score only the first N questions (smoke run)")
    parser.add_argument("--binary", default=resolve_binary(), help="racmem (else ai-raccoon) on PATH by default")
    parser.add_argument("--dataset-dir", type=Path, default=Path.home() / ".cache" / "racmem-benchmark")
    parser.add_argument("--out", type=Path, default=None, help="also write the JSON result here")
    parser.add_argument("--keep-scratch", action="store_true", help="keep the temp data root for inspection")
    return parser.parse_args(argv)


def main(argv: list[str]) -> int:
    args = parse_args(argv)
    if args.limit is not None and args.limit < 1:
        print("--limit must be at least 1", file=sys.stderr)
        return 2

    from benchmark.client import BenchClient  # noqa: E402 - needs httpx, kept off the import path of the tests
    from retrieval_tuning.mcp import read_token
    from retrieval_tuning.server import start_server

    path = dataset.download(args.dataset_dir)
    sha = dataset.verify_sha256(path)
    questions = dataset.scoreable(dataset.load(path), limit=args.limit)

    scratch = Path(tempfile.mkdtemp(prefix="racmem-benchmark-"))
    server = start_server(scratch, binary=args.binary, idle_timeout="0")
    try:
        configure_embeddings(args.binary, scratch, server.port)
        client = BenchClient(server.base_url, token=read_token(scratch), timeout=1800.0)
        client.initialize()
        client.require_semantic_leg()
        body = run_questions(
            questions,
            client,
            on_progress=lambda done, total: print("question %d/%d" % (done, total), file=sys.stderr, flush=True),
        )
    finally:
        server.stop()
        if not args.keep_scratch:
            shutil.rmtree(scratch, ignore_errors=True)

    report = build_report(
        body,
        {"name": dataset.DATASET_NAME, "sha256": sha, "revision": dataset.DATASET_REVISION, "file": dataset.DATASET_FILE},
        binary_version(args.binary),
        machine_info(),
    )
    text = json.dumps(report, indent=2)
    print(text)
    if args.out:
        args.out.write_text(text + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
