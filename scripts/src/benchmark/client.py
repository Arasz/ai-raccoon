"""The real benchmark client: MCP tool calls against a scratch server (needs httpx, like the tuning harness)."""

from __future__ import annotations

import time
import uuid
from typing import Any

from retrieval_tuning.mcp import MCPClient, McpError

SESSION_ID = "longmemeval-benchmark"
MAX_DRAIN_ROUNDS = 10_000
TRANSIENT_REFUSALS = ("model-migration-in-progress", "bank-busy")
MIGRATION_POLL_SECONDS = 2.0
MIGRATION_WAIT_SECONDS = 3600.0


def _is_invalid(char: str) -> bool:
    code = ord(char)
    return 0xD800 <= code <= 0xDFFF or 0xFDD0 <= code <= 0xFDEF or (code & 0xFFFE) == 0xFFFE


def _valid_text(text: str) -> str:
    """The text with unpaired surrogates and Unicode noncharacters replaced by U+FFFD; the server refuses them."""
    return "".join("\ufffd" if _is_invalid(char) else char for char in text)


def _data(payload: Any) -> dict:
    """The tool payload, unwrapped from the `{data, meta}` envelope when present."""
    if isinstance(payload, dict) and isinstance(payload.get("data"), dict):
        return payload["data"]
    return payload


class BenchClient(MCPClient):
    """Implements runner.Client over the memory server's MCP tools."""

    def _sleep(self, seconds: float) -> None:
        time.sleep(seconds)

    def _call_tool(self, name: str, arguments: dict) -> Any:
        """A tool call that waits out a transient refusal: a model migration (refuses every call) or a busy bank."""
        waited = 0.0
        while True:
            try:
                return super()._call_tool(name, arguments)
            except McpError as error:
                if not any(refusal in str(error) for refusal in TRANSIENT_REFUSALS) or waited >= MIGRATION_WAIT_SECONDS:
                    raise
                self._sleep(MIGRATION_POLL_SECONDS)
                waited += MIGRATION_POLL_SECONDS

    def new_project(self, name: str) -> str:
        minted = _data(self._call_tool("save_project_id_token", {"name": name}))
        return minted["projectId"]

    def add_session(self, project_id: str, session_id: str, text: str) -> bool:
        written = _data(self._call_tool("add_memory", {"projectId": project_id, "content": _valid_text(text), "sourceFile": session_id}))
        return bool(written.get("stored"))

    def drain(self, project_id: str) -> None:
        """Embeds every deferred row; scoring before this runs would demote the semantic leg."""
        for _ in range(MAX_DRAIN_ROUNDS):
            embedded = _data(self._call_tool("embed_deferred_entries", {"projectId": project_id}))
            if not embedded.get("pending"):
                return
        raise McpError("embed_deferred_entries still reports pending rows after %d rounds" % MAX_DRAIN_ROUNDS)

    def search(self, project_id: str, query: str, weights: dict, limit: int) -> list[str]:
        arguments = {
            "projectId": project_id,
            "query": query,
            "scope": "project",
            "entryType": "memory",
            "limit": limit,
            "minRelativeScore": 0.0,
            "sessionId": SESSION_ID,
            **weights,
        }
        found = _data(self._call_tool("query", arguments)).get("results", [])
        return [row.get("sourceFile") for row in found]

    def require_semantic_leg(self) -> None:
        """Raises unless a semantic-only query finds a row with no word in common: proof the vector leg is live."""
        project_id = self.new_project("semantic-probe-%s" % uuid.uuid4().hex[:8])
        self.add_session(project_id, "probe", "user: I adopted a golden retriever named Biscuit last spring.")
        self.drain(project_id)
        hits = self.search(project_id, "canine pet puppy", {"ftsWeight": 0}, 5)
        if hits != ["probe"]:
            raise McpError("semantic-only probe returned %r; the embedding engine is not serving vectors" % hits)
