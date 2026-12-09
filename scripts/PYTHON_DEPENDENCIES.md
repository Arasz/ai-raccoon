# Python dependencies for `scripts/`

`pyproject.toml` declares no dependencies on purpose. The scripts here are developer tooling, not part
of the shipped server, and a scanner reading manifests cannot tell the two apart. This file is the
complete list instead, and `scripts/tests/test_dependencies_declared.py` fails when a third-party
import appears in a `scripts/**/*.py` file without a line here.

`uv sync` therefore creates an empty `.venv`. Install these into it before running anything that
needs them:

```bash
uv sync
uv pip install \
  httpx numpy onnx pytest 'optuna>=4.9.0' matplotlib chromadb==1.5.9 \
  llama-index==0.14.24 llama-index-embeddings-huggingface==0.8.0 torch==2.13.0 sqlite-vec==0.1.9 \
  onnxruntime==1.30.0 tokenizers==0.23.2 transformers==5.17.0
```

Most scripts need only `httpx`, `numpy` or `pytest`. The retrieval-tuning harness needs the rest.

## Declared dependencies

```requirements
httpx
numpy
onnx
pytest
optuna>=4.9.0
matplotlib
chromadb==1.5.9
llama-index==0.14.24
llama-index-embeddings-huggingface==0.8.0
torch==2.13.0
sqlite-vec==0.1.9
onnxruntime==1.30.0
tokenizers==0.23.2
transformers==5.17.0
```

## Why the exact pins

A tuning harness must resolve identically on every machine, or its numbers are not comparable across
machines. The harness pins were recorded from the resolving environment on 2026-09-09: chromadb 1.5.9,
llama-index 0.14.24, hf-embed 0.8.0, torch 2.13.0, sqlite-vec 0.1.9.

`onnxruntime==1.30.0` matches the product's pinned ORT, so the chunk-window eval's CPU arithmetic is
the product's arithmetic. `transformers==5.17.0` is needed by the ANE-layout re-export, which loads
the granite weights through `ModernBertModel`.

## Security note: chromadb 1.5.9

`chromadb==1.5.9` is the newest release and carries four published advisories: CVE-2026-45829
(critical, pre-authentication code injection), CVE-2026-45833 (critical, code injection),
CVE-2026-45830 (high, cross-tenant read and write) and CVE-2026-45831 (high, the RBAC provider
ignores tenant scope). No fixed release exists, so there is no upgrade path.

The harness reaches none of them. It uses `chromadb.PersistentClient` (embedded, single user, no
HTTP server) and never sets `trust_remote_code`, while every advisory attacks the Chroma server's
`/api/v2` endpoints and the `SimpleRBAC` provider. Do not stand up a Chroma server from this
environment.

See also: [Run the Python scripts](../docs/how-to/run-the-python-scripts.md).
