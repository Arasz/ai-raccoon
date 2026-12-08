# work/

Work records: plans, designs, research, reviews, incidents, measurements. A record is a
snapshot. It states what was true when it was written, not what is true now.

## Layout

    README.md
    index.json          generated; lists the names in records/indexed/
    records/indexed/    one `YYYY-MM-DD-slug.md` per record
    records/wip/        in-progress work; no structure rules

A new record starts in `records/wip/` under any name and any shape. `scripts/work_records.py
reindex` moves every top-level `YYYY-MM-DD-slug.md` from `wip/` to `indexed/`, lists what it
could not move, and rewrites `index.json`. It never deletes anything.

`scripts/work_records.py check` fails on a file that breaks this layout or on an `index.json`
that differs from the directory. CI runs it in the `scripts-harness` job.

The layout, the first migration and the reason the hand-written table is gone are in
[ADR-0164](../adr/0164-work-records-are-indexed-or-in-progress.md).
