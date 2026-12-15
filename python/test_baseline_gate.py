"""Self-tests for the python baseline gate (mirror of the .NET SelfTests)."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

import baseline_gate
import fill_model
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
        # The curve charges shares * rate * p * (1 - p) per leg, so the pinned
        # number is the curve at the journal's own fill prices, not notional * rate.
        expected = fill_model.round_trip_fee(10, 0.30, 0.32, 0.0864)
        self.assertAlmostEqual(fee, expected, places=9)
        self.assertNotAlmostEqual(fee, 0.0864 * 3, places=4)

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
    def _stats(
        self,
        *,
        count: int = 9,
        paired_diff: float = 0.4,
        mean_fee_usd: float = 0.31,
        t_stat: float = 8.0,
        sub_period_means: tuple[float, ...] = (0.4, 0.4, 0.4),
        smallest_sub_period: int = 3,
    ) -> baseline_gate.EdgeStats:
        return baseline_gate.EdgeStats(
            0.5,
            0.05,
            count,
            paired_diff,
            mean_fee_usd,
            t_stat,
            sub_period_means,
            smallest_sub_period,
        )

    def test_edge_below_fee_no_longer_blocks(self) -> None:
        stats = self._stats(paired_diff=0.01, t_stat=0.1)
        self.assertFalse(should_block(stats))

    def test_non_positive_edge_blocks(self) -> None:
        stats = self._stats(paired_diff=0.0)
        self.assertTrue(should_block(stats))
        self.assertIn("is not positive", baseline_gate.block_reason(stats))

    def test_negative_t_stat_blocks(self) -> None:
        stats = self._stats(t_stat=-1.0)
        self.assertTrue(should_block(stats))
        self.assertIn("t-stat", baseline_gate.block_reason(stats))

    def test_a_single_negative_sub_period_no_longer_blocks(self) -> None:
        stats = self._stats(sub_period_means=(0.9, -0.7, 0.3))
        self.assertFalse(should_block(stats))

    def test_every_negative_sub_period_blocks(self) -> None:
        stats = self._stats(sub_period_means=(-0.9, -0.7, -0.3))
        self.assertTrue(should_block(stats))
        self.assertIn("every sub-period mean is negative", baseline_gate.block_reason(stats))

    def test_small_sub_period_blocks(self) -> None:
        stats = self._stats(smallest_sub_period=2)
        self.assertTrue(should_block(stats))
        self.assertIn("a sub-period holds only", baseline_gate.block_reason(stats))

    def test_sample_too_small_for_three_sub_periods_blocks(self) -> None:
        stats = self._stats(count=8)
        self.assertTrue(should_block(stats))
        self.assertIn("paired trips", baseline_gate.block_reason(stats))

    def test_edge_above_fee_with_t_and_flat_sign_passes(self) -> None:
        self.assertFalse(should_block(self._stats()))
        self.assertEqual("", baseline_gate.block_reason(self._stats()))

    def test_t_stat_matches_the_paired_sample(self) -> None:
        self.assertAlmostEqual(2.0 * 3**0.5, baseline_gate.t_stat([1.0, 2.0, 3.0]), places=9)

    def test_sub_period_averages_are_time_ordered(self) -> None:
        self.assertEqual([1.5, 3.5, 5.5], baseline_gate.sub_period_averages([1.0, 2.0, 3.0, 4.0, 5.0, 6.0]))
        seventeen = baseline_gate.sub_period_averages([float(index) for index in range(17)])
        self.assertEqual(3, len(seventeen))
        self.assertAlmostEqual(2.0, seventeen[0])
        self.assertAlmostEqual(7.5, seventeen[1])
        self.assertAlmostEqual(13.5, seventeen[2])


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

    def test_coverage_floor_is_eighteen_paired_trips(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            gate = BaselineGate(raw)
            self.assertEqual(gate.min_trips, 18)
            self.assertEqual(BaselineGate(raw, min_trips=20).min_trips, 20)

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
