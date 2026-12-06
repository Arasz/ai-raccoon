"""Shape of .github/workflows/publish.yml: package id is a parameter, the legacy set is
opt-in, and the registry job is gated, least-privileged and cosign-verified (text-level;
no YAML dependency)."""

import re
from pathlib import Path

WORKFLOW = Path(__file__).resolve().parents[2] / ".github" / "workflows" / "publish.yml"


def _text():
    return WORKFLOW.read_text(encoding="utf-8")


def _job(name):
    """The text of one top-level job: from `  <name>:` to the next top-level job or EOF."""
    text = _text()
    start = re.search(r"^  %s:\n" % re.escape(name), text, re.M)
    assert start, "job %s missing" % name
    rest = text[start.end():]
    nxt = re.search(r"^  [a-z-]+:\n", rest, re.M)
    return rest[: nxt.start()] if nxt else rest


def test_no_package_id_literal_in_globs():
    assert "ai-raccoon.[0-9]" not in _text()
    assert "'ai-raccoon." not in _text()


def test_legacy_input_is_a_boolean_defaulting_to_false():
    text = _text()
    assert re.search(r"inputs:\n\s+legacy:\n(?:\s+.*\n)*?\s+type: boolean\n\s+default: false", text)


def test_legacy_steps_are_gated_on_the_input():
    text = _text()
    assert text.count("if: inputs.legacy") == 2  # legacy pack + legacy patch
    assert 'PUSH_LEGACY: ${{ inputs.legacy }}' in text


def test_registry_job_is_gated_and_least_privileged():
    registry = _job("registry")
    assert "needs: publish" in registry
    assert "id-token: write" in registry
    assert "id-token" not in _text().split("jobs:")[0], "workflow default must not grant id-token"


def test_registry_job_never_touches_the_legacy_id():
    assert "LEGACY" not in _job("registry")


def test_registry_job_verifies_the_publisher_with_cosign_and_polls_boundedly():
    registry = _job("registry")
    assert "cosign verify-blob" in registry
    assert "releases/latest" not in registry
    assert "seq 1 30" in registry and "sleep 20" in registry
    assert "mcp-publisher login github-oidc" in registry
    assert registry.index("verify-blob") < registry.index("login github-oidc") < registry.index("mcp-publisher publish")


def test_every_action_is_pinned_to_a_full_sha():
    uses = re.findall(r"^\s*(?:-\s+)?uses:\s+(\S+)", _text(), re.M)
    assert uses
    for ref in uses:
        assert re.fullmatch(r"[\w./-]+@[0-9a-f]{40}", ref), ref
