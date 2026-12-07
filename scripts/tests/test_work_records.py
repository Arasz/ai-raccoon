"""Behaviour of the docs/work records script: structure check and reindex."""

import json
import subprocess
import sys
from pathlib import Path

import pytest

SCRIPT = Path(__file__).resolve().parents[1] / "work_records.py"


def run(work: Path, command: str):
    return subprocess.run([sys.executable, str(SCRIPT), command, "--work", str(work)],
                          capture_output=True, text=True)


def put(work: Path, relative: str, text: str = "x") -> Path:
    path = work / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text)
    return path


def index(work: Path):
    return json.loads((work / "index.json").read_text())["records"]


@pytest.fixture
def work(tmp_path):
    root = tmp_path / "work"
    put(root, "README.md")
    put(root, "records/indexed/2026-01-02-kept.md")
    put(root, "records/wip/.gitkeep", "")
    put(root, "index.json", json.dumps({"records": ["2026-01-02-kept.md"]}))
    return root


def test_check_passes_on_a_conforming_tree_with_unstructured_wip(work):
    put(work, "records/wip/run/raw/data.json")

    result = run(work, "check")

    assert result.returncode == 0, result.stdout


@pytest.mark.parametrize("stray", [
    "2026-01-03-at-the-root.md",
    "notes/2026-01-03-in-a-folder.md",
    "records/2026-01-03-beside-the-two-dirs.md",
    "records/archive/2026-01-03-third-dir.md",
    "records/indexed/2026-01-03-multi/part.md",
    "records/indexed/undated.md",
    "records/indexed/2026-01-03-data.json",
])
def test_check_rejects_a_file_in_the_wrong_place(work, stray):
    put(work, stray)

    result = run(work, "check")

    assert result.returncode == 1
    assert stray.split("/")[0] in result.stdout


def test_check_rejects_a_record_missing_from_the_index(work):
    put(work, "records/indexed/2026-01-03-new.md")

    result = run(work, "check")

    assert result.returncode == 1
    assert "2026-01-03-new.md" in result.stdout


def test_check_rejects_an_index_entry_without_a_file(work):
    (work / "records/indexed/2026-01-02-kept.md").unlink()

    result = run(work, "check")

    assert result.returncode == 1
    assert "2026-01-02-kept.md" in result.stdout


def test_reindex_moves_a_dated_markdown_record_and_indexes_it(work):
    put(work, "records/wip/2026-01-01-done.md", "body")

    result = run(work, "reindex")

    assert result.returncode == 0, result.stderr
    assert (work / "records/indexed/2026-01-01-done.md").read_text() == "body"
    assert not (work / "records/wip/2026-01-01-done.md").exists()
    assert index(work) == ["2026-01-01-done.md", "2026-01-02-kept.md"]
    assert run(work, "check").returncode == 0


@pytest.mark.parametrize("item", [
    "undated.md", "2026-01-03-data.json", "2026-01-03-run/part.md",
])
def test_reindex_lists_what_it_cannot_move_and_leaves_it(work, item):
    put(work, f"records/wip/{item}")

    result = run(work, "reindex")

    assert (work / "records/wip" / item).exists()
    assert item.split("/")[0] in result.stdout


def test_reindex_never_overwrites_an_indexed_record(work):
    put(work, "records/wip/2026-01-02-kept.md", "newer")

    result = run(work, "reindex")

    assert (work / "records/indexed/2026-01-02-kept.md").read_text() == "x"
    assert (work / "records/wip/2026-01-02-kept.md").read_text() == "newer"
    assert "already indexed" in result.stdout


def test_reindex_reports_a_record_that_left_the_index(work):
    (work / "records/indexed/2026-01-02-kept.md").unlink()

    result = run(work, "reindex")

    assert "2026-01-02-kept.md" in result.stdout
    assert index(work) == []


def test_reindex_creates_the_layout_in_an_empty_work_directory(tmp_path):
    work = tmp_path / "work"
    work.mkdir()

    result = run(work, "reindex")

    assert result.returncode == 0, result.stderr
    assert index(work) == []
    assert run(work, "check").returncode == 0


@pytest.mark.parametrize("command", ["check", "reindex"])
def test_a_missing_work_directory_is_an_error(tmp_path, command):
    result = run(tmp_path / "nowhere", command)

    assert result.returncode == 2
    assert not (tmp_path / "nowhere").exists()
