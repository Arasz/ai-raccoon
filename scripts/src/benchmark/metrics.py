"""Session-level recall as LongMemEval defines it: any-hit and all-hit within the top k sessions."""

from __future__ import annotations

from typing import Iterable, Optional


def unique_in_rank_order(source_files: Iterable[Optional[str]]) -> list[str]:
    """Session ids in first-seen rank order; chunk results of one session collapse to one."""
    seen: set[str] = set()
    ordered: list[str] = []
    for source in source_files:
        if not source or source in seen:
            continue
        seen.add(source)
        ordered.append(source)
    return ordered


def _top_k(ranked_sessions: list[str], answer_ids: set[str], k: int) -> set[str]:
    if k < 1:
        raise ValueError("k must be at least 1")
    if not answer_ids:
        raise ValueError("a scored question needs at least one answer session")
    return set(ranked_sessions[:k])


def recall_any_at_k(ranked_sessions: list[str], answer_ids: set[str], k: int) -> float:
    """1.0 when any answer session is in the top k, else 0.0 (LongMemEval's recall_any)."""
    return 1.0 if _top_k(ranked_sessions, answer_ids, k) & answer_ids else 0.0


def recall_all_at_k(ranked_sessions: list[str], answer_ids: set[str], k: int) -> float:
    """1.0 when every answer session is in the top k, else 0.0 (LongMemEval's recall_all)."""
    return 1.0 if answer_ids <= _top_k(ranked_sessions, answer_ids, k) else 0.0


def mean(values: list[float]) -> float:
    if not values:
        raise ValueError("mean of no values")
    return sum(values) / len(values)
