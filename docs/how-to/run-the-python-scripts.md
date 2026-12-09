# Run the Python scripts

Run the Python tools from the repository root with `uv`.

## Prerequisites

<!-- trust:trustchecked kind=claim id=u-0158-python-version date=2026-12-06 evidence="pyproject.toml:5" -->
- Python 3.12 or newer (`pyproject.toml`'s `requires-python`).
- [`uv`](https://docs.astral.sh/uv/). If it isn't already on your machine and
  `pip install --user uv` refuses with "externally-managed-environment" (PEP 668), install it in
  an isolated environment instead — `pipx install uv` or `brew install uv` both work without
  touching the system Python.

## Set up and run

```bash
uv sync                                    # creates an empty .venv
# then install the packages listed in scripts/PYTHON_DEPENDENCIES.md into it
uv run python3 scripts/<script-name>.py    # run any script through the managed venv
```

<!-- trust:trustchecked kind=claim id=u-0158-python-dependencies date=2026-12-09 evidence="scripts/PYTHON_DEPENDENCIES.md:21" -->
`pyproject.toml` declares no dependencies, so `uv sync` leaves the environment empty. The packages
the scripts use are listed in [`scripts/PYTHON_DEPENDENCIES.md`](../../scripts/PYTHON_DEPENDENCIES.md),
together with the one command that installs them, because a manifest reader cannot tell developer
tooling from shipped production dependencies.
<!-- trust:trustchecked kind=claim id=u-0158-python-lock date=2026-12-09 evidence="uv.lock:1" -->
The lockfile resolves no packages for the same reason: the pins live in the dependencies file, not in
the lock.

Each script documents its own usage (arguments, what it does, any prerequisites specific to it) in
its module docstring — read that before running one.

## Run the test suite

```bash
uv run pytest scripts/tests
```

`scripts/tests/test_dependencies_declared.py` is a derived gate: it parses every `.py` file under
`scripts/` for third-party imports (via `ast`, so it can't be fooled by imports mentioned in
strings or comments) and the `requirements` block in `scripts/PYTHON_DEPENDENCIES.md`, and fails if an
import isn't listed there. A second check fails when a requirement is listed but missing from the
install command above it, so the two cannot drift. Add a new third-party import and this test tells
you immediately instead of someone discovering it only via `ModuleNotFoundError` on a machine that
happened to have the package installed globally.

**Python tests are not part of this repository's CI gate** (an explicit, previously recorded
owner decision) — this suite protects local runs and local development, not merges. A red test
here does not block a PR.

## See also

- [`scripts/tests/test_dependencies_declared.py`](../../scripts/tests/test_dependencies_declared.py)
