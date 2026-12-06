"""Five-question smoke run through the benchmark runner with a fake client (no server)."""

import itertools
import unittest

from benchmark import runner
from benchmark.modes import MODES


def _turn(text):
    return [{"role": "user", "content": text}]


def _fixture():
    """Five questions; each haystack holds one answer session and two distractors."""
    topics = ["dog", "pasta", "tax", "piano", "marathon"]
    rows = []
    for index, topic in enumerate(topics):
        sessions = [
            ("ans_%d" % index, _turn("I talked about my %s at length" % topic)),
            ("d1_%d" % index, _turn("unrelated chatter about weather %d" % index)),
            ("d2_%d" % index, _turn("more unrelated chatter about trains %d" % index)),
        ]
        rows.append({
            "question_id": "q%d" % index,
            "question": "what about my %s" % topic,
            "answer_session_ids": ["ans_%d" % index],
            "haystack_session_ids": [sid for sid, _ in sessions],
            "haystack_sessions": [turns for _, turns in sessions],
        })
    return rows


class FakeClient:
    """Token-overlap search per project; records every call so the runner's wiring is checkable."""

    def __init__(self):
        self.projects = {}
        self.searches = []
        self.drained = []

    def new_project(self, name):
        project_id = "p%d" % len(self.projects)
        self.projects[project_id] = {}
        return project_id

    def add_session(self, project_id, session_id, text):
        self.projects[project_id][session_id] = text
        return True

    def drain(self, project_id):
        self.drained.append(project_id)

    def search(self, project_id, query, weights, limit):
        self.searches.append((project_id, weights, limit))
        words = set(query.split())
        scored = sorted(
            self.projects[project_id].items(),
            key=lambda item: -len(words & set(item[1].split())),
        )
        return [session_id for session_id, _ in scored]


class SmokeRunTests(unittest.TestCase):
    def run_it(self, client=None, limit=None):
        client = client or FakeClient()
        questions = runner.dataset.scoreable(_fixture(), limit=limit)
        result = runner.run_questions(questions, client, clock=itertools.count(0, 5).__next__)
        return client, result

    def test_every_mode_is_reported_with_both_recall_depths(self):
        _, result = self.run_it()
        self.assertEqual(sorted(result["modes"]), sorted(MODES))
        for mode in MODES:
            self.assertEqual(
                sorted(result["modes"][mode]),
                ["recall_all@10", "recall_all@5", "recall_any@10", "recall_any@5"],
            )

    def test_perfect_fake_search_scores_one(self):
        _, result = self.run_it()
        self.assertEqual(result["modes"]["hybrid"]["recall_any@5"], 1.0)

    def test_counts_questions_and_reports_seconds(self):
        _, result = self.run_it()
        self.assertEqual(result["n_questions"], 5)
        self.assertGreater(result["seconds"], 0)

    def test_limit_restricts_the_run(self):
        client, result = self.run_it(limit=2)
        self.assertEqual(result["n_questions"], 2)
        self.assertEqual(len(client.projects), 2)

    def test_one_fresh_project_per_question_drained_before_search(self):
        client, _ = self.run_it()
        self.assertEqual(len(client.projects), 5)
        self.assertEqual(sorted(client.drained), sorted(client.projects))

    def test_each_mode_sends_its_weights(self):
        client, _ = self.run_it(limit=1)
        sent = [weights for _, weights, _ in client.searches]
        self.assertIn({"vectorWeight": 0}, sent)
        self.assertIn({"ftsWeight": 0}, sent)
        self.assertIn({}, sent)

    def test_unstored_sessions_are_counted_not_hidden(self):
        class Dropping(FakeClient):
            def add_session(self, project_id, session_id, text):
                super().add_session(project_id, session_id, text)
                return not session_id.startswith("d1_")

        _, result = self.run_it(Dropping())
        self.assertEqual(result["sessions_not_stored"], 5)

    def test_a_blind_search_scores_zero(self):
        class Blind(FakeClient):
            def search(self, project_id, query, weights, limit):
                return ["nothing"]

        _, result = self.run_it(Blind())
        self.assertEqual(result["modes"]["keyword"]["recall_any@5"], 0.0)

    def test_search_limit_asks_for_many_chunks_so_ten_sessions_can_surface(self):
        client, _ = self.run_it(limit=1)
        self.assertTrue(all(limit >= 50 for _, _, limit in client.searches))


class ReportTests(unittest.TestCase):
    def test_report_carries_dataset_binary_and_machine(self):
        report = runner.build_report(
            body={"modes": {}, "n_questions": 0, "seconds": 0.0, "sessions_not_stored": 0},
            dataset_info={"name": "LongMemEval-S (cleaned)", "sha256": "ab" * 32},
            binary_version="3.0.1",
            machine={"cpu": "x", "os": "y", "ram_gb": 1.0},
        )
        self.assertEqual(report["dataset"]["sha256"], "ab" * 32)
        self.assertEqual(report["binary_version"], "3.0.1")
        self.assertEqual(report["machine"]["cpu"], "x")
        self.assertIn("n_questions", report)


if __name__ == "__main__":
    unittest.main()
