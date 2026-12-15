import unittest

import fill_model


class FeeCurveTests(unittest.TestCase):
    def test_matches_the_published_table(self):
        # docs.polymarket.com/trading/fees, 100 shares at rate 0.05
        for price, expected in ((0.50, 1.25), (0.30, 1.05), (0.70, 1.05), (0.01, 0.05), (0.99, 0.05)):
            self.assertAlmostEqual(fill_model.taker_fee(100, price, 0.05), expected, places=2, msg=price)

    def test_fee_is_symmetric_around_fifty_cents(self):
        self.assertAlmostEqual(fill_model.taker_fee(100, 0.3, 0.05), fill_model.taker_fee(100, 0.7, 0.05), places=9)

    def test_rate_scales_linearly(self):
        self.assertAlmostEqual(fill_model.taker_fee(100, 0.5, 0.01), 0.25, places=9)
        self.assertAlmostEqual(fill_model.taker_fee(100, 0.5, 0.05), 1.25, places=9)

    def test_rounds_to_five_decimals_with_a_minimum_charge(self):
        # 0.00001 rate on one share at 50c is 2.5e-6 raw; the exchange bills 0.00001.
        self.assertEqual(fill_model.taker_fee(1, 0.5, 0.00001), 0.00001)
        self.assertEqual(fill_model.taker_fee(3.3333, 0.5, 0.05), round(3.3333 * 0.05 * 0.25, 5))

    def test_zero_rate_and_degenerate_inputs_pay_nothing(self):
        self.assertEqual(fill_model.taker_fee(100, 0.5, 0.0), 0.0)
        self.assertEqual(fill_model.taker_fee(0, 0.5, 0.05), 0.0)

    def test_round_trip_prices_each_leg_at_its_own_fill(self):
        # 100 shares 0.40 -> 0.60 at a 0.10 round-trip rate (0.05 per leg)
        expected = 100 * 0.05 * 0.4 * 0.6 + 100 * 0.05 * 0.6 * 0.4
        self.assertAlmostEqual(fill_model.round_trip_fee(100, 0.40, 0.60, 0.10), expected, places=9)

    def test_curve_is_not_the_flat_notional_model(self):
        # The old model charged rate * notional; at 50c the curve charges half of it.
        shares, price, rate = 100, 0.5, 0.05
        self.assertLess(fill_model.taker_fee(shares, price, rate), rate * shares * price * 0.75)


class CategoryTests(unittest.TestCase):
    def test_published_rates(self):
        self.assertEqual(fill_model.category_fee_rate("Sports"), 0.05)
        self.assertEqual(fill_model.category_fee_rate("Economics"), 0.01)
        self.assertEqual(fill_model.category_fee_rate("Geopolitics"), 0.0)
        self.assertEqual(fill_model.category_fee_rate("Politics"), 0.01)
        self.assertEqual(fill_model.category_fee_rate("Politics", election=True), 0.05)
        self.assertEqual(fill_model.category_fee_rate("Crypto"), 0.01)
        self.assertEqual(fill_model.category_fee_rate("Crypto", crypto_five_minute=True), 0.05)
        self.assertEqual(fill_model.category_fee_rate("Something new"), 0.05)


class LatencyTests(unittest.TestCase):
    PATH = [(100.0, 0.40), (100.2, 0.44), (100.5, 0.50)]

    def test_fill_uses_the_price_after_the_delay(self):
        self.assertAlmostEqual(fill_model.price_after(self.PATH, 100.0, 0.25), 0.44)
        self.assertAlmostEqual(fill_model.price_after(self.PATH, 100.0, 0.60), 0.50)

    def test_zero_latency_keeps_the_quoted_price(self):
        self.assertAlmostEqual(fill_model.price_after(self.PATH, 100.0, 0.0), 0.40)

    def test_no_data_before_the_target_returns_none(self):
        self.assertIsNone(fill_model.price_after(self.PATH, 90.0, 0.25))
        self.assertIsNone(fill_model.price_after([], 100.0))

    def test_delay_note_mentions_milliseconds(self):
        self.assertIn("250 ms", fill_model.fill_delay_note())


if __name__ == "__main__":
    unittest.main()
