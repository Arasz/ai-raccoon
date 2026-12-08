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
    put(root, "index.json", json.dumps({"records": ["2026-01-02-kept.md"]}, indent=2) + "\n")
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


@pytest.mark.parametrize("stray", [
    ".draft.md",
    ".scratch/a.md",
    "records/indexed/.raw/d.json",
    "records/indexed/2026-01-03-a-directory.md/part.md",
    "records/indexed/notes-2026-01-03-prefixed.md",
])
def test_check_rejects_hidden_and_misnamed_entries(work, stray):
    put(work, stray)

    result = run(work, "check")

    assert result.returncode == 1
    named = stray.split("/")[2] if stray.startswith("records/") else stray.split("/")[0]
    assert named in result.stdout


def test_check_ignores_finder_metadata(work):
    put(work, ".DS_Store")
    put(work, "records/indexed/.DS_Store")

    assert run(work, "check").returncode == 0


@pytest.mark.parametrize("name", ["records", "records/wip", "README.md", "index.json"])
def test_check_rejects_the_wrong_kind_of_entry(tmp_path, name):
    work = tmp_path / "work"
    put(work, "index.json", json.dumps({"records": []}, indent=2) + "\n")
    if name == "README.md":
        put(work, "README.md/stray.txt")
    elif name == "index.json":
        (work / "index.json").unlink()
        (work / "index.json").mkdir()
    else:
        put(work, name)

    result = run(work, "check")

    assert result.returncode == 1
    assert name in result.stdout


@pytest.mark.parametrize("content", [
    None,
    "<<<<<<< conflict",
    json.dumps({"records": ["2026-01-02-kept.md", "2026-01-02-kept.md"]}),
    json.dumps({"records": ["2026-01-02-kept.md"], "extra": 1}),
    json.dumps({"records": "2026-01-02-kept.md"}),
])
def test_check_rejects_a_bad_index_and_reindex_repairs_it(work, content):
    if content is None:
        (work / "index.json").unlink()
    else:
        (work / "index.json").write_text(content)

    broken = run(work, "check")
    repaired = run(work, "reindex")

    assert broken.returncode == 1, broken.stderr
    assert "index.json" in broken.stdout
    assert repaired.returncode == 0, repaired.stderr
    assert run(work, "check").returncode == 0


def test_check_rejects_a_symlinked_record(work):
    target = put(work, "records/wip/2026-01-03-linked.md")
    (work / "records/indexed/2026-01-03-linked.md").symlink_to(target)

    result = run(work, "check")

    assert result.returncode == 1
    assert "records/indexed/2026-01-03-linked.md" in result.stdout


def test_reindex_leaves_a_symlink_in_wip(work):
    link = work / "records/wip/2026-01-03-linked.md"
    link.symlink_to("../../README.md")

    run(work, "reindex")

    assert link.is_symlink()


def test_reindex_does_not_overwrite_a_dangling_link(work):
    link = work / "records/indexed/2026-01-03-taken.md"
    link.symlink_to("nowhere.md")
    put(work, "records/wip/2026-01-03-taken.md")

    run(work, "reindex")

    assert link.is_symlink()
    assert (work / "records/wip/2026-01-03-taken.md").exists()


def test_reindex_keeps_both_record_directories_in_git(tmp_path):
    work = tmp_path / "work"
    work.mkdir()

    run(work, "reindex")

    assert (work / "records/indexed/.gitkeep").is_file()
    assert (work / "records/wip/.gitkeep").is_file()


@pytest.mark.parametrize("document", [
    json.dumps({"records": "2026-01-02-kept.md"}),
    json.dumps({"records": [1, 2]}),
    json.dumps({"records": {"2026-01-02-kept.md": True}}),
    json.dumps({"records": None}),
    json.dumps(["2026-01-02-kept.md"]),
])
def test_check_rejects_an_index_that_is_not_a_list_of_names(work, document):
    (work / "index.json").write_text(document)

    result = run(work, "check")

    assert result.returncode == 1, result.stdout
    assert "index.json" in result.stdout
    assert "list of names" in result.stdout


def test_check_rejects_a_tree_without_a_records_directory(tmp_path):
    work = tmp_path / "work"
    put(work, "README.md")
    put(work, "index.json", json.dumps({"records": []}, indent=2) + "\n")

    result = run(work, "check")

    assert result.returncode == 1, result.stdout
    assert "records/" in result.stdout
