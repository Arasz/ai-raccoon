"""Recall computation for the LongMemEval benchmark (session-level, any-hit and all-hit)."""

import unittest

from benchmark.metrics import mean, recall_all_at_k, recall_any_at_k, unique_in_rank_order


class UniqueInRankOrderTests(unittest.TestCase):
    def test_keeps_first_occurrence_in_rank_order(self):
        self.assertEqual(unique_in_rank_order(["a", "b", "a", "c", "b"]), ["a", "b", "c"])

    def test_skips_empty_source_files(self):
        self.assertEqual(unique_in_rank_order(["", "a", None, "b"]), ["a", "b"])


class RecallTests(unittest.TestCase):
    def test_any_hit_inside_k_is_one(self):
        self.assertEqual(recall_any_at_k(["x", "y", "ans"], {"ans"}, 3), 1.0)

    def test_any_hit_outside_k_is_zero(self):
        self.assertEqual(recall_any_at_k(["x", "y", "ans"], {"ans"}, 2), 0.0)

    def test_any_needs_only_one_of_several_answers(self):
        self.assertEqual(recall_any_at_k(["a1", "x"], {"a1", "a2"}, 5), 1.0)

    def test_all_needs_every_answer_session(self):
        self.assertEqual(recall_all_at_k(["a1", "x"], {"a1", "a2"}, 5), 0.0)
        self.assertEqual(recall_all_at_k(["a1", "x", "a2"], {"a1", "a2"}, 5), 1.0)

    def test_empty_answer_set_is_an_error_not_a_free_point(self):
        with self.assertRaises(ValueError):
            recall_any_at_k(["a"], set(), 5)

    def test_k_must_be_positive(self):
        with self.assertRaises(ValueError):
            recall_any_at_k(["a"], {"a"}, 0)


class MeanTests(unittest.TestCase):
    def test_mean_of_values(self):
        self.assertAlmostEqual(mean([1.0, 0.0, 1.0, 1.0]), 0.75)

    def test_mean_of_nothing_is_an_error(self):
        with self.assertRaises(ValueError):
            mean([])


if __name__ == "__main__":
    unittest.main()
