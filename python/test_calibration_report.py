import json
import tempfile
import unittest
from pathlib import Path

import calibration_report as cr


def write_journal(rows: list[dict]) -> str:
    handle = tempfile.NamedTemporaryFile("w", suffix=".jsonl", delete=False, encoding="utf-8")
    with handle:
        for row in rows:
            handle.write(json.dumps(row) + "\n")
    return handle.name


def evaluation(cid: str, ts: float, fair: float, market: float) -> dict:
    return {"condition_id": cid, "timestamp": ts, "fair_probability": fair, "market_yes_price": market}


def resolution(cid: str, ts: float, outcome: float) -> dict:
    return {"record_type": "resolution", "condition_id": cid, "timestamp": ts, "actual_outcome": outcome}


class JoinTests(unittest.TestCase):
    def test_keeps_the_last_estimate_before_resolution(self):
        path = write_journal([
            evaluation("m1", 100.0, 0.2, 0.5),
            evaluation("m1", 300.0, 0.7, 0.5),
            evaluation("m1", 900.0, 0.9, 0.5),      # after resolution, must be ignored
            resolution("m1", 500.0, 1.0),
        ])
        samples = cr.load_samples(path)
        self.assertEqual(len(samples), 1)
        self.assertAlmostEqual(samples[0].fair, 0.7)
        self.assertEqual(samples[0].outcome, 1.0)

    def test_unresolved_and_incomplete_rows_are_skipped(self):
        path = write_journal([
            evaluation("open", 100.0, 0.3, 0.4),
            {"condition_id": "half", "timestamp": 110.0, "fair_probability": None, "market_yes_price": 0.4},
            resolution("done", 200.0, 0.0),
        ])
        self.assertEqual(cr.load_samples(path), [])

    def test_one_sample_per_market(self):
        rows = [evaluation(f"m{i}", 100.0 + i, 0.4, 0.5) for i in range(3)]
        rows += [resolution(f"m{i}", 1000.0, i % 2) for i in range(3)]
        self.assertEqual(len(cr.load_samples(write_journal(rows))), 3)


class MetricTests(unittest.TestCase):
    def samples(self):
        return [
            cr.Sample("a", 0.1, 0.2, 0.0, 1.0),
            cr.Sample("b", 0.5, 0.6, 1.0, 2.0),
            cr.Sample("c", 0.9, 0.8, 1.0, 3.0),
        ]

    def test_brier_matches_the_definition(self):
        self.assertAlmostEqual(cr.brier(self.samples(), "fair"), (0.01 + 0.25 + 0.01) / 3, places=6)

    def test_a_worse_forecast_has_a_positive_paired_difference(self):
        result = cr.paired_difference(self.samples())
        self.assertGreater(result["mean"], 0)
        self.assertLessEqual(result["ci_low"], result["mean"])
        self.assertGreaterEqual(result["ci_high"], result["mean"])

    def test_bins_are_five_and_cover_the_range(self):
        self.assertEqual([cr.bin_index(p) for p in (0.0, 0.199, 0.2, 0.79, 1.0)], [0, 0, 1, 3, 4])
        table = cr.bin_table(self.samples())
        self.assertEqual([row["bin"] for row in table], ["0.0-0.2", "0.4-0.6", "0.8-1.0"])
        self.assertEqual(sum(row["n"] for row in table), 3)

    def test_report_is_deterministic(self):
        first = cr.report(self.samples())
        second = cr.report(self.samples())
        self.assertEqual(first, second)
        self.assertEqual(first["paired_diff"]["n"], 3)


if __name__ == "__main__":
    unittest.main()
