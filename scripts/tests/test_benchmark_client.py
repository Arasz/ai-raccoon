"""BenchClient wire behaviour against a canned JSON-RPC layer (no server)."""

import json
import unittest

from benchmark.client import BenchClient
from retrieval_tuning.mcp import McpError


def _text(payload):
    return {"content": [{"type": "text", "text": json.dumps(payload)}]}


class CannedClient(BenchClient):
    """Replays queued results or errors for `_rpc` and records every tool call."""

    def __init__(self, replies):
        super().__init__("http://127.0.0.1:1/mcp")
        self.replies = list(replies)
        self.calls = []
        self.slept = []

    def _rpc(self, method, params, notify=False):
        self.calls.append(params)
        reply = self.replies.pop(0)
        if isinstance(reply, Exception):
            raise reply
        return reply

    def _sleep(self, seconds):
        self.slept.append(seconds)


class MigrationWaitTests(unittest.TestCase):
    def test_a_migration_refusal_is_waited_out_then_retried(self):
        refusal = {"content": [{"type": "text", "text": "model-migration-in-progress: a model migration is in progress"}]}
        client = CannedClient([refusal, refusal, _text({"data": {"stored": True}})])
        self.assertTrue(client.add_session("p", "s1", "text"))
        self.assertEqual(len(client.calls), 3)
        self.assertEqual(len(client.slept), 2)

    def test_a_bank_busy_refusal_is_waited_out_then_retried(self):
        busy = {"content": [{"type": "text", "text": "bank-busy: the bank is busy (another writer holds the lock); retry the call"}]}
        client = CannedClient([busy, _text({"data": {"pending": 0}})])
        client.drain("p")
        self.assertEqual(len(client.calls), 2)
        self.assertEqual(len(client.slept), 1)

    def test_other_errors_are_not_retried(self):
        client = CannedClient([McpError("project-not-registered: nope")])
        with self.assertRaises(McpError):
            client.add_session("p", "s1", "text")
        self.assertEqual(client.slept, [])


class SearchTests(unittest.TestCase):
    def test_search_sends_weights_project_scope_and_zero_floor(self):
        client = CannedClient([_text({"data": {"results": [{"sourceFile": "s2"}, {"sourceFile": "s1"}]}})])
        self.assertEqual(client.search("p", "q", {"vectorWeight": 0}, 100), ["s2", "s1"])
        arguments = client.calls[0]["arguments"]
        self.assertEqual(arguments["vectorWeight"], 0)
        self.assertEqual(arguments["scope"], "project")
        self.assertEqual(arguments["minRelativeScore"], 0.0)
        self.assertEqual(arguments["limit"], 100)

    def test_drain_loops_until_nothing_is_pending(self):
        client = CannedClient([
            _text({"data": {"processed": 5, "pending": 3}}),
            _text({"data": {"processed": 3, "pending": 0}}),
        ])
        client.drain("p")
        self.assertEqual(len(client.calls), 2)

    def test_semantic_probe_fails_loudly_when_vectors_are_absent(self):
        client = CannedClient([
            _text({"data": {"projectId": "p"}}),
            _text({"data": {"stored": True}}),
            _text({"data": {"processed": 0, "pending": 0}}),
            _text({"data": {"results": []}}),
        ])
        with self.assertRaises(McpError):
            client.require_semantic_leg()


if __name__ == "__main__":
    unittest.main()


class AddSessionTextTests(unittest.TestCase):
    def test_lone_surrogates_are_replaced_before_sending(self):
        client = CannedClient([_text({"data": {"stored": True}})])
        client.add_session("p", "s", "ok \ud83d broken \ude00 end")
        sent = client.calls[0]["arguments"]["content"]
        sent.encode("utf-8")
        self.assertEqual(sent, "ok � broken � end")

    def test_noncharacters_are_replaced_before_sending(self):
        client = CannedClient([_text({"data": {"stored": True}})])
        client.add_session("p", "s", "a￾b￿c﷐d\U0001fffee")
        self.assertEqual(client.calls[0]["arguments"]["content"], "a�b�c�d�e")
