import unittest

import analyze_estimates


class SlippageTests(unittest.TestCase):
    def test_signed_gap_against_the_quoted_side(self):
        rows = [
            {"record_type": "evaluation", "side": "YES", "market_yes_price": 0.40, "execution_vwap": 0.43},
            {"record_type": "evaluation", "side": "NO", "market_yes_price": 0.70, "execution_vwap": 0.32},
            {"record_type": "evaluation", "side": "YES", "market_yes_price": 0.40, "execution_vwap": 0.0},
            {"record_type": "resolution", "actual_outcome": 1.0},
        ]
        result = analyze_estimates.execution_slippage(rows)
        self.assertEqual(result["samples"], 2)
        self.assertAlmostEqual(result["mean_slippage"], (0.03 + 0.02) / 2, places=9)
        self.assertAlmostEqual(result["worst_slippage"], 0.03, places=9)

    def test_no_booked_fills_reports_zero(self):
        self.assertEqual(
            analyze_estimates.execution_slippage([{"record_type": "evaluation", "execution_vwap": 0.0}]),
            {"samples": 0, "mean_slippage": 0.0, "worst_slippage": 0.0},
        )


if __name__ == "__main__":
    unittest.main()
