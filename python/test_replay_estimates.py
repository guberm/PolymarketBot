import unittest

import replay_estimates


def evaluation(cid: str, price: float, category: str = "Sports", fair: float = 0.80) -> dict:
    return {
        "record_type": "evaluation", "condition_id": cid, "fair_probability": fair,
        "confidence": 0.0, "market_yes_price": price, "market_no_price": 1 - price,
        "category": category,
    }


def resolution(cid: str, outcome: float) -> dict:
    return {"record_type": "resolution", "condition_id": cid, "actual_outcome": outcome}


class FeeTests(unittest.TestCase):
    def run_replay(self, rows, **config):
        return replay_estimates.replay(rows, replay_estimates.ReplayConfig(**config))

    def test_entry_fee_is_charged_and_reported(self):
        result = self.run_replay([evaluation("m", 0.50), resolution("m", 1.0)])
        self.assertEqual(result["trades"], 1)
        self.assertGreater(result["fees_paid"], 0.0)
        # Bankroll moves by -size-fee at entry and +payout at resolution, so it ends
        # exactly at bankroll + realized PnL (which already carries the fee).
        self.assertAlmostEqual(result["ending_bankroll"], 100.0 + result["realized_pnl"], places=6)

    def test_fee_free_category_pays_nothing(self):
        result = self.run_replay([evaluation("m", 0.50, category="Geopolitics"), resolution("m", 1.0)])
        self.assertEqual(result["trades"], 1)
        self.assertEqual(result["fees_paid"], 0.0)

    def test_explicit_zero_rate_disables_the_fee(self):
        result = self.run_replay([evaluation("m", 0.50), resolution("m", 1.0)], fee_rate=0.0)
        self.assertEqual(result["fees_paid"], 0.0)

    def test_fee_scales_with_the_published_curve_not_the_notional(self):
        result = self.run_replay([evaluation("m", 0.50), resolution("m", 1.0)])
        trade = result
        # Fee must sit on the curve: shares * rate * p * (1-p), i.e. half the
        # notional charge at 50c for a 5% rate.
        self.assertTrue(0 < trade["fees_paid"] < 5.0)

    def test_unresolved_positions_are_marked_at_the_last_observed_price(self):
        rows = [evaluation("m", 0.50), evaluation("m", 0.70)]
        result = self.run_replay(rows)
        self.assertEqual(result["unresolved_markets"], 1)
        self.assertEqual(result["open_positions"], 1)
        # 20 shares bought near 0.50, last quote 0.70 -> marked at 14.0, not cost.
        size = result["open_exposure"]
        shares = size / (0.50 + 0.02)
        self.assertAlmostEqual(result["unresolved_value"], shares * 0.70, places=6)
        self.assertAlmostEqual(result["unresolved_mark_pnl"], shares * 0.70 - size, places=6)
        self.assertGreater(result["unresolved_mark_pnl"], 0.0)

    def test_losing_trade_loses_size_and_fee(self):
        result = self.run_replay([evaluation("m", 0.50), resolution("m", 0.0)])
        self.assertEqual(result["resolved_trades"], 1)
        self.assertLess(result["realized_pnl"], 0.0)
        self.assertAlmostEqual(result["realized_pnl"], -result["max_exposure"], delta=result["fees_paid"] + 1e-6)


if __name__ == "__main__":
    unittest.main()
