"""Benchmark loop: one project per question, sessions ingested, then every mode scored.

The client is a small seam (see `BenchClient` in benchmark.client for the real one) so the loop is
testable without a server.
"""

from __future__ import annotations

import time
from typing import Callable, Protocol

from benchmark import dataset
from benchmark.metrics import mean, recall_all_at_k, recall_any_at_k, unique_in_rank_order
from benchmark.modes import MODES, rotate_modes, weights_for

DEPTHS = (5, 10)
# Chunk results, not sessions, come back from `query`: ask for many so 10 distinct sessions surface.
SEARCH_LIMIT = 100


class Client(Protocol):
    def new_project(self, name: str) -> str: ...

    def add_session(self, project_id: str, session_id: str, text: str) -> bool: ...

    def drain(self, project_id: str) -> None: ...

    def search(self, project_id: str, query: str, weights: dict, limit: int) -> list[str]: ...


def run_questions(
    questions: list[dict],
    client: Client,
    clock: Callable[[], float] = time.monotonic,
    on_progress: Callable[[int, int], None] = lambda done, total: None,
) -> dict:
    """Scores every question in every mode; returns the report body (modes, n_questions, seconds)."""
    started = clock()
    scores: dict[str, dict[str, list[float]]] = {
        mode: {"recall_%s@%d" % (kind, k): [] for kind in ("any", "all") for k in DEPTHS} for mode in MODES
    }
    not_stored = 0
    for index, question in enumerate(questions):
        project_id = client.new_project("longmemeval-%s" % question["question_id"])
        for session_id, text in dataset.session_entries(question):
            if not client.add_session(project_id, session_id, text):
                not_stored += 1
        client.drain(project_id)
        answers = set(question["answer_session_ids"])
        for mode in rotate_modes(index):
            chunks = client.search(project_id, question["question"], weights_for(mode), SEARCH_LIMIT)
            ranked = unique_in_rank_order(chunks)
            for k in DEPTHS:
                scores[mode]["recall_any@%d" % k].append(recall_any_at_k(ranked, answers, k))
                scores[mode]["recall_all@%d" % k].append(recall_all_at_k(ranked, answers, k))
        on_progress(index + 1, len(questions))
    return {
        "modes": {mode: {name: mean(values) for name, values in per_mode.items()} for mode, per_mode in scores.items()},
        "n_questions": len(questions),
        "sessions_not_stored": not_stored,
        "seconds": clock() - started,
    }


def build_report(body: dict, dataset_info: dict, binary_version: str, machine: dict) -> dict:
    """The published JSON: what was measured, on what data, with which binary, on which machine."""
    return {
        "dataset": dataset_info,
        "binary_version": binary_version,
        "machine": machine,
        "metric": "session-level recall_any/recall_all at k; abstention questions skipped (LongMemEval rule)",
        **body,
    }
