#!/usr/bin/env python3
"""Check and index the dated work records under <docs>/work.

Layout: README.md, index.json, records/indexed (one dated .md file per record)
and records/wip (anything). `check` reports violations; `reindex` moves what it
can from wip to indexed, lists the rest and rewrites index.json. Never deletes.
"""

import argparse
import json
import re
import sys
from pathlib import Path

RECORD_NAME = re.compile(r"\d{4}-\d{2}-\d{2}-[^/]+\.md")
INDEX = "index.json"


def entries(directory: Path):
    """Visible children of a directory, sorted; empty when it does not exist."""
    if not directory.is_dir():
        return []
    return sorted(p for p in directory.iterdir() if not p.name.startswith("."))


def is_record(path: Path) -> bool:
    return path.is_file() and RECORD_NAME.fullmatch(path.name) is not None


def indexed_names(work: Path):
    return [p.name for p in entries(work / "records" / "indexed") if is_record(p)]


def read_index(work: Path):
    path = work / INDEX
    return json.loads(path.read_text(encoding="utf-8"))["records"] if path.is_file() else []


def violations(work: Path):
    records = work / "records"
    for path in entries(work):
        if path.name not in ("README.md", INDEX, "records"):
            yield f"{path.name}: move it to records/wip/"
    for path in entries(records):
        if path.name not in ("indexed", "wip") or not path.is_dir():
            yield f"records/{path.name}: only indexed/ and wip/ belong here"
    for path in entries(records / "indexed"):
        if not is_record(path):
            yield f"records/indexed/{path.name}: not a single YYYY-MM-DD-slug.md file"
    if not (work / INDEX).is_file():
        yield f"{INDEX}: missing; run reindex"
        return
    listed, present = read_index(work), indexed_names(work)
    for name in sorted(set(present) - set(listed)):
        yield f"{INDEX}: {name} is not listed; run reindex"
    for name in sorted(set(listed) - set(present)):
        yield f"{INDEX}: {name} is listed but not in records/indexed/"


def check(work: Path) -> int:
    found = list(violations(work))
    for line in found:
        print(line)
    print(f"{len(found)} violation(s), {len(indexed_names(work))} indexed record(s)")
    return 1 if found else 0


def reindex(work: Path) -> int:
    indexed = work / "records" / "indexed"
    wip = work / "records" / "wip"
    before = read_index(work)
    for directory in (indexed, wip):
        directory.mkdir(parents=True, exist_ok=True)
        (directory / ".gitkeep").touch()

    unresolved = []
    for path in entries(wip):
        if path.is_dir():
            unresolved.append(f"{path.name}/: directory")
        elif not is_record(path):
            unresolved.append(f"{path.name}: not a YYYY-MM-DD-slug.md file")
        elif (indexed / path.name).exists():
            unresolved.append(f"{path.name}: a record of this name is already indexed")
        else:
            path.rename(indexed / path.name)
            print(f"indexed: {path.name}")

    names = indexed_names(work)
    for name in sorted(set(before) - set(names)):
        print(f"no longer indexed: {name}")
    (work / INDEX).write_text(json.dumps({"records": names}, indent=2) + "\n", encoding="utf-8")

    if unresolved:
        print("left in records/wip/ for an agent to resolve:")
        for line in unresolved:
            print(f"  {line}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("check", "reindex"))
    parser.add_argument("--work", default="docs/work", type=Path)
    args = parser.parse_args()
    if not args.work.is_dir():
        print(f"{args.work}: no such directory", file=sys.stderr)
        return 2
    return check(args.work) if args.command == "check" else reindex(args.work)


if __name__ == "__main__":
    sys.exit(main())
