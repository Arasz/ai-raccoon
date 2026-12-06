"""Mode to per-call weight mapping: weight 0 removes a retrieval leg."""

import unittest

from benchmark.modes import MODES, rotate_modes, weights_for


class WeightsForTests(unittest.TestCase):
    def test_keyword_zeroes_the_vector_leg_only(self):
        self.assertEqual(weights_for("keyword"), {"vectorWeight": 0})

    def test_semantic_zeroes_the_keyword_leg_only(self):
        self.assertEqual(weights_for("semantic"), {"ftsWeight": 0})

    def test_hybrid_sends_no_overrides_so_bank_defaults_apply(self):
        self.assertEqual(weights_for("hybrid"), {})

    def test_unknown_mode_is_refused(self):
        with self.assertRaises(ValueError):
            weights_for("fuzzy")

    def test_returns_a_copy(self):
        weights_for("keyword")["vectorWeight"] = 9
        self.assertEqual(weights_for("keyword"), {"vectorWeight": 0})


class RotateModesTests(unittest.TestCase):
    def test_every_rotation_holds_every_mode_once(self):
        for index in range(7):
            self.assertEqual(sorted(rotate_modes(index)), sorted(MODES))

    def test_first_mode_changes_with_the_question_index(self):
        firsts = {rotate_modes(index)[0] for index in range(len(MODES))}
        self.assertEqual(firsts, set(MODES))


if __name__ == "__main__":
    unittest.main()
