# Python dependencies for `scripts/`

`pyproject.toml` declares no dependencies on purpose. The scripts here are developer tooling, not part
of the shipped server, and a scanner reading manifests cannot tell the two apart. The packages live in
[`requirements.txt`](requirements.txt) beside this file instead, and
`scripts/tests/test_dependencies_declared.py` fails when a third-party import appears in a
`scripts/**/*.py` file without a line there.

`uv sync` therefore creates an empty `.venv`. Install the list into it before running anything that
needs these packages:

```bash
uv sync
uv pip install -r scripts/requirements.txt
```

`requirements.txt` is a full freeze: every package the script environment resolves to, transitively,
not only the ones the scripts import by name. Most scripts need only `httpx`, `numpy` or `pytest`; the
retrieval-tuning harness needs the rest.

## Why the exact pins

A tuning harness must resolve identically on every machine, or its numbers are not comparable across
machines. The harness pins were recorded from the resolving environment on 2026-09-09 — chromadb
1.5.9, llama-index 0.14.24, hf-embed 0.8.0, torch 2.13.0, sqlite-vec 0.1.9 — and `requirements.txt`
freezes that environment's whole resolution, not just those five lines.

`onnxruntime==1.30.0` matches the product's pinned ORT, so the chunk-window eval's CPU arithmetic is
the product's arithmetic. `transformers==5.17.0` is needed by the ANE-layout re-export, which loads
the granite weights through `ModernBertModel`.

## Changing a pin

Edit the line in `requirements.txt`, install it, and re-run the eval gate before accepting a new
harness number: the pins exist so a number compares to the number measured before it. The import gate
fails when a script imports a package the list does not name.

## Security note: chromadb 1.5.9

`chromadb==1.5.9` in `requirements.txt` is the newest release and carries four published
advisories: CVE-2026-45829 (critical, pre-authentication code injection), CVE-2026-45833 (critical, code injection),
CVE-2026-45830 (high, cross-tenant read and write) and CVE-2026-45831 (high, the RBAC provider
ignores tenant scope). No fixed release exists, so there is no upgrade path.

The harness reaches none of them. It uses `chromadb.PersistentClient` (embedded, single user, no
HTTP server) and never sets `trust_remote_code`, while every advisory attacks the Chroma server's
`/api/v2` endpoints and the `SimpleRBAC` provider. Do not stand up a Chroma server from this
environment.

See also: [Run the Python scripts](../docs/how-to/run-the-python-scripts.md), and [`requirements.txt`](requirements.txt) beside this file.
