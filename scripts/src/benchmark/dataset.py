"""LongMemEval-S (cleaned): pinned download, hash check, and question shaping.

Wu et al., "LongMemEval: Benchmarking Chat Assistants on Long-Term Interactive Memory" (ICLR 2025).
The file is fetched from a pinned Hugging Face commit and never committed to this repository.
"""

from __future__ import annotations

import hashlib
import json
import urllib.request
from pathlib import Path
from typing import Optional

DATASET_NAME = "LongMemEval-S (cleaned)"
DATASET_REPO = "xiaowu0162/longmemeval-cleaned"
DATASET_REVISION = "98d7416c24c778c2fee6e6f3006e7a073259d48f"
DATASET_FILE = "longmemeval_s_cleaned.json"
DATASET_URL = "https://huggingface.co/datasets/%s/resolve/%s/%s" % (DATASET_REPO, DATASET_REVISION, DATASET_FILE)
PINNED_SHA256 = "d6f21ea9d60a0d56f34a05b609c79c88a451d2ae03597821ea3d5a9678c3a442"
DATASET_BYTES = 277383467
DATASET_LICENSE = "MIT"

_CHUNK = 1 << 20


class DatasetHashError(RuntimeError):
    """The dataset file does not match the pinned sha256."""


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for block in iter(lambda: handle.read(_CHUNK), b""):
            digest.update(block)
    return digest.hexdigest()


def verify_sha256(path: Path, expected: str = PINNED_SHA256) -> str:
    """Returns the file's sha256 when it equals `expected`; raises DatasetHashError otherwise."""
    actual = sha256_file(path)
    if actual != expected:
        raise DatasetHashError("%s has sha256 %s, expected %s" % (path, actual, expected))
    return actual


def download(dest_dir: Path, url: str = DATASET_URL, expected: str = PINNED_SHA256) -> Path:
    """Fetches the dataset into `dest_dir` unless it is already there, then verifies the pin."""
    dest_dir = Path(dest_dir)
    dest_dir.mkdir(parents=True, exist_ok=True)
    target = dest_dir / DATASET_FILE
    if not target.is_file():
        partial = target.with_suffix(".part")
        with urllib.request.urlopen(url) as response, open(partial, "wb") as out:  # noqa: S310 - pinned https URL
            for block in iter(lambda: response.read(_CHUNK), b""):
                out.write(block)
        partial.replace(target)
    verify_sha256(target, expected)
    return target


def load(path: Path) -> list[dict]:
    with open(path, encoding="utf-8") as handle:
        return json.load(handle)


def scoreable(questions: list[dict], limit: Optional[int] = None) -> list[dict]:
    """Questions LongMemEval scores for retrieval: abstention (`_abs`) and answer-less ones are skipped."""
    kept = [q for q in questions if "_abs" not in q["question_id"] and q.get("answer_session_ids")]
    return kept if limit is None else kept[:limit]


def session_text(turns: list[dict]) -> str:
    return "\n\n".join("%s: %s" % (turn["role"], turn["content"]) for turn in turns)


def session_entries(question: dict) -> list[tuple[str, str]]:
    """(session id, text) for every haystack session of one question."""
    return [
        (session_id, session_text(turns))
        for session_id, turns in zip(question["haystack_session_ids"], question["haystack_sessions"])
    ]
