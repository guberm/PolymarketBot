"""Self-tests for the python baseline gate (mirror of the .NET SelfTests)."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

import baseline_gate
from baseline_gate import BaselineGate, Trip, compare, should_block

NOV_1_2023 = 1_698_796_800.0
HOUR = 3600.0


def _month_path(mode: str) -> list[tuple[float, float]]:
    """Every hour of November 2023, so every random entry in the month has a price."""
    if mode == "flat":
        return [(NOV_1_2023 + i * HOUR, 0.30 + 0.001 * (i % 5)) for i in range(720)]
    return [(NOV_1_2023 + i * HOUR, 0.20 + 0.0005 * i) for i in range(720)]


class CompareTests(unittest.TestCase):
    def setUp(self) -> None:
        self.history = {"flat": _month_path("flat"), "rise": _month_path("rise")}

    def test_yesterday_trip_is_priced_from_the_journal(self) -> None:
        trips = [Trip("flat", "YES", NOV_1_2023 + 100, 7200, 0.30, 0.32, 10, 3, NOV_1_2023 + 7300)]
        bot_mean, random_mean, count, _, fee = compare(trips, self.history, 0.0864)
        self.assertEqual(count, 1)
        self.assertAlmostEqual(bot_mean, 0.2, places=9)
        self.assertFalse(random_mean != random_mean)  # not NaN
        self.assertAlmostEqual(fee, 0.0864 * 3, places=9)

    def test_empty_journal_reports_zero(self) -> None:
        self.assertEqual(compare([], self.history), (0.0, 0.0, 0, 0.0, 0.0))

    def test_no_trip_follows_the_no_side(self) -> None:
        trips = [Trip("rise", "NO", NOV_1_2023 + 100, 7200, 0.80, 0.70, 10, 3, NOV_1_2023 + 7300)]
        bot_mean, random_mean, count, _, _ = compare(trips, self.history)
        self.assertEqual(count, 1)
        self.assertAlmostEqual(bot_mean, -1.0, places=9)
        self.assertLess(random_mean, 0.0, "a rising YES path is a loss for NO")

    def test_trip_without_a_path_leaves_both_means_alone(self) -> None:
        trips = [
            Trip("flat", "YES", NOV_1_2023 + 100, 7200, 0.30, 0.32, 10, 3, NOV_1_2023 + 7300),
            Trip("nohist", "YES", NOV_1_2023 + 100, 7200, 0.40, 0.90, 100, 30, NOV_1_2023 + 7300),
        ]
        bot_mean, _, count, _, _ = compare(trips, self.history)
        self.assertEqual(count, 1)
        self.assertAlmostEqual(bot_mean, 0.2, places=9)


class ShouldBlockTests(unittest.TestCase):
    def test_edge_below_fee_blocks(self) -> None:
        self.assertTrue(should_block(0.052, 0.020, 0.31))

    def test_edge_on_the_fee_boundary_blocks(self) -> None:
        self.assertTrue(should_block(0.310, 0.020, 0.31))

    def test_trip_worse_than_its_own_random_entry_blocks(self) -> None:
        self.assertTrue(should_block(0.400, -1e-9, 0.05))

    def test_edge_above_fee_passes(self) -> None:
        self.assertFalse(should_block(0.400, 0.020, 0.31))


class GateTests(unittest.TestCase):
    def test_unpairable_journal_stays_blocked(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            data = Path(raw)
            now = 1_700_000_000.0
            rows = []
            for index in range(2):
                rows.append(
                    json.dumps(
                        {
                            "condition_id": f"m{index}",
                            "side": "NO",
                            "action": "BUY",
                            "price": 0.4,
                            "shares": 10,
                            "size_usd": 4,
                            "timestamp": now - 7200,
                        }
                    )
                )
                rows.append(
                    json.dumps(
                        {
                            "condition_id": f"m{index}",
                            "side": "NO",
                            "action": "SELL",
                            "price": 0.3,
                            "shares": 10,
                            "size_usd": 3,
                            "timestamp": now - 3600,
                        }
                    )
                )
            (data / "trades.jsonl").write_text("\n".join(rows) + "\n", encoding="utf-8")
            gate = BaselineGate(data, min_trips=2)
            gate.evaluate(now, 0.0864)
            self.assertTrue(gate.blocked)
            self.assertIn("price path", gate.reason)

    def test_small_journal_does_not_block(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            data = Path(raw)
            (data / "trades.jsonl").write_text("", encoding="utf-8")
            gate = BaselineGate(data, min_trips=20)
            gate.evaluate(1_700_000_000.0, 0.0)
            self.assertFalse(gate.blocked)
            self.assertIn("only 0 closed trades", gate.reason)

    def test_record_price_writes_the_observed_path(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            baseline_gate.record_price(raw, "m1", 0.42, 1_700_000_000.0)
            baseline_gate.record_price(raw, "m1", 0.0, 1_700_000_100.0)
            baseline_gate.record_price(raw, "", 0.5, 1_700_000_200.0)
            rows = (Path(raw) / "price-history.jsonl").read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(rows), 1, "out-of-range and empty ids are not recorded")
            self.assertEqual(json.loads(rows[0]), {"ts": 1_700_000_000.0, "cid": "m1", "yes": 0.42})


if __name__ == "__main__":
    unittest.main()
