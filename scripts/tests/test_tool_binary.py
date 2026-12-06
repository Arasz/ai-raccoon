"""tool_binary: scripts call `racmem`, falling back to `ai-raccoon` when only that is on PATH."""

import tool_binary


def _which(installed):
    return lambda name: "/bin/" + name if name in installed else None


def test_prefers_racmem_when_both_are_installed():
    assert tool_binary.resolve_binary(_which({"racmem", "ai-raccoon"})) == "/bin/racmem"


def test_falls_back_to_ai_raccoon_when_only_it_is_installed():
    assert tool_binary.resolve_binary(_which({"ai-raccoon"})) == "/bin/ai-raccoon"


def test_names_racmem_when_neither_is_installed():
    assert tool_binary.resolve_binary(_which(set())) == "racmem"


def test_default_binary_is_resolved_once_at_import():
    assert tool_binary.DEFAULT_BINARY.endswith(("racmem", "ai-raccoon"))
