"""Dataset pin, hash check and question shaping for the LongMemEval benchmark."""

import hashlib
import json
import tempfile
import unittest
from pathlib import Path

from benchmark import dataset


def _question(question_id, answer_ids, sessions):
    return {
        "question_id": question_id,
        "question": "q " + question_id,
        "answer_session_ids": answer_ids,
        "haystack_session_ids": [sid for sid, _ in sessions],
        "haystack_sessions": [turns for _, turns in sessions],
    }


class HashCheckTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.path = Path(self.dir.name) / "d.json"
        self.path.write_bytes(b"[1,2,3]")
        self.digest = hashlib.sha256(b"[1,2,3]").hexdigest()

    def test_matching_hash_passes_and_is_returned(self):
        self.assertEqual(dataset.verify_sha256(self.path, self.digest), self.digest)

    def test_mismatch_is_refused_with_both_hashes_named(self):
        with self.assertRaises(dataset.DatasetHashError) as raised:
            dataset.verify_sha256(self.path, "0" * 64)
        self.assertIn(self.digest, str(raised.exception))
        self.assertIn("0" * 64, str(raised.exception))

    def test_pin_is_a_full_sha256_and_a_commit_pinned_url(self):
        self.assertRegex(dataset.PINNED_SHA256, r"^[0-9a-f]{64}$")
        self.assertRegex(dataset.DATASET_URL, r"/resolve/[0-9a-f]{40}/")


class QuestionShapingTests(unittest.TestCase):
    def test_abstention_questions_are_not_scored(self):
        rows = [_question("q1", ["s1"], []), _question("q2_abs", ["s1"], [])]
        self.assertEqual([q["question_id"] for q in dataset.scoreable(rows)], ["q1"])

    def test_questions_without_answer_sessions_are_not_scored(self):
        rows = [_question("q1", [], [])]
        self.assertEqual(dataset.scoreable(rows), [])

    def test_limit_takes_the_first_scoreable_questions(self):
        rows = [_question("a_abs", ["s"], []), _question("b", ["s"], []), _question("c", ["s"], [])]
        self.assertEqual([q["question_id"] for q in dataset.scoreable(rows, limit=1)], ["b"])

    def test_session_text_labels_each_turn_with_its_role(self):
        turns = [{"role": "user", "content": "hi"}, {"role": "assistant", "content": "hello"}]
        self.assertEqual(dataset.session_text(turns), "user: hi\n\nassistant: hello")

    def test_session_entries_pair_ids_with_text(self):
        row = _question("q", ["s2"], [("s1", [{"role": "user", "content": "a"}]), ("s2", [{"role": "user", "content": "b"}])])
        self.assertEqual(dataset.session_entries(row), [("s1", "user: a"), ("s2", "user: b")])

    def test_load_reads_the_json_array(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "d.json"
            path.write_text(json.dumps([_question("q", ["s"], [])]))
            self.assertEqual(len(dataset.load(path)), 1)


if __name__ == "__main__":
    unittest.main()
