import unittest

from config import BotConfig
from execution import BookLevel, calculate_buy_quote, calculate_buy_shares_quote, calculate_sell_quote
from models import Estimate, MarketInfo, PortfolioSnapshot, Position, Side
from portfolio import Portfolio


class ExecutionPricingTests(unittest.TestCase):
    def test_token_denominated_buy_walks_asks(self):
        quote = calculate_buy_shares_quote([BookLevel(0.5, 3), BookLevel(0.6, 4)], 5)
        self.assertTrue(quote.complete)
        self.assertAlmostEqual(quote.filled_value, 2.7)
        self.assertAlmostEqual(quote.vwap, 0.54)
        self.assertAlmostEqual(quote.worst_price, 0.6)

    def test_buy_walks_asks_and_returns_vwap(self):
        quote = calculate_buy_quote(
            [BookLevel(0.50, 10), BookLevel(0.40, 10)],
            amount_usd=6.0,
        )

        self.assertTrue(quote.complete)
        self.assertAlmostEqual(quote.filled_quantity, 14.0)
        self.assertAlmostEqual(quote.vwap, 6.0 / 14.0)
        self.assertAlmostEqual(quote.worst_price, 0.50)

    def test_buy_reports_insufficient_depth(self):
        quote = calculate_buy_quote([BookLevel(0.40, 10)], amount_usd=10.0)

        self.assertFalse(quote.complete)
        self.assertAlmostEqual(quote.filled_value, 4.0)
        self.assertAlmostEqual(quote.filled_quantity, 10.0)

    def test_sell_walks_bids_and_returns_vwap(self):
        quote = calculate_sell_quote(
            [BookLevel(0.50, 10), BookLevel(0.60, 10)],
            shares=15.0,
        )

        self.assertTrue(quote.complete)
        self.assertAlmostEqual(quote.filled_value, 8.5)
        self.assertAlmostEqual(quote.vwap, 8.5 / 15.0)
        self.assertAlmostEqual(quote.worst_price, 0.50)


class SignalUncertaintyTests(unittest.TestCase):
    @staticmethod
    def _market() -> MarketInfo:
        return MarketInfo(
            condition_id="uncertain", question="Uncertain?", slug="uncertain",
            outcome_yes_price=.50, outcome_no_price=.50,
            token_id_yes="yes", token_id_no="no", liquidity=10_000,
            volume=10_000, volume_24hr=1_000, best_bid=.49, best_ask=.50,
            spread=.01, end_date="", category="test", event_title="test",
            description="",
        )

    def test_edge_smaller_than_estimate_uncertainty_is_rejected(self):
        portfolio = Portfolio(BotConfig(
            initial_bankroll=100,
            min_edge=.05,
            entry_price_buffer=0,
            uncertainty_edge_multiplier=1,
        ))
        estimate = Estimate("uncertain", "Uncertain?", .60, [.53, .67], .07, "")

        self.assertIsNone(portfolio.generate_signal(self._market(), estimate))

    @staticmethod
    def _cheap_market() -> MarketInfo:
        m = SignalUncertaintyTests._market()
        return MarketInfo(
            condition_id=m.condition_id, question=m.question, slug=m.slug,
            outcome_yes_price=.40, outcome_no_price=.60,
            token_id_yes=m.token_id_yes, token_id_no=m.token_id_no,
            liquidity=m.liquidity, volume=m.volume, volume_24hr=m.volume_24hr,
            best_bid=.39, best_ask=.40, spread=.01, end_date="",
            category="test", event_title="test", description="",
        )

    def test_min_size_override_sizes_up_to_clob_min_on_strong_edge(self):
        # kelly(0.45 @ 0.40) = 8.3% raw; x0.15 x $80 = $1.00 — above MinTrade,
        # below the $2.00 CLOB minimum; edge 5% clears the override threshold.
        portfolio = Portfolio(BotConfig(
            initial_bankroll=80, min_edge=.02, entry_price_buffer=0,
            uncertainty_edge_multiplier=1, min_size_override_edge=.05,
        ))
        estimate = Estimate("cheap", "Cheap?", .45, [.43, .47], .0, "")
        signal = portfolio.generate_signal(self._cheap_market(), estimate)
        self.assertIsNotNone(signal)
        self.assertAlmostEqual(signal.position_size_usd, 2.00, places=2)
        self.assertTrue(signal.min_size_overridden)

    def test_min_size_override_does_not_fire_below_threshold(self):
        portfolio = Portfolio(BotConfig(
            initial_bankroll=80, min_edge=.02, entry_price_buffer=0,
            uncertainty_edge_multiplier=1, min_size_override_edge=.05,
        ))
        estimate = Estimate("cheap", "Cheap?", .43, [.41, .45], .0, "")
        self.assertIsNone(portfolio.generate_signal(self._cheap_market(), estimate))

    def test_reprice_keeps_override_when_cap_allows_clob_min(self):
        # VWAP reprice path: the previous (overridden) size is passed as the cap.
        # A cap that still covers the CLOB minimum must NOT disable the override
        # (Lisnard regression: "edge disappeared at VWAP" on an edge that held).
        portfolio = Portfolio(BotConfig(
            initial_bankroll=80, min_edge=.02, entry_price_buffer=0,
            uncertainty_edge_multiplier=1, min_size_override_edge=.05,
        ))
        estimate = Estimate("cheap", "Cheap?", .45, [.43, .47], .0, "")
        signal = portfolio.generate_signal(self._cheap_market(), estimate)
        self.assertIsNotNone(signal)
        self.assertTrue(signal.min_size_overridden)
        # Better VWAP 0.38: edge 7% >= 5%, min CLOB $1.90 <= cap $2.00 -> override holds
        repriced = portfolio.reprice_signal(signal, .38, .38)
        self.assertIsNotNone(repriced)
        self.assertTrue(repriced.min_size_overridden)
        self.assertAlmostEqual(repriced.position_size_usd, 1.90, places=2)

    def test_reprice_drops_signal_when_edge_decays_at_worse_vwap(self):
        # The VWAP recheck must still drop the trade when the executable price
        # eats the override threshold (existing protection stays intact).
        portfolio = Portfolio(BotConfig(
            initial_bankroll=80, min_edge=.02, entry_price_buffer=0,
            uncertainty_edge_multiplier=1, min_size_override_edge=.05,
        ))
        estimate = Estimate("cheap", "Cheap?", .45, [.43, .47], .0, "")
        signal = portfolio.generate_signal(self._cheap_market(), estimate)
        self.assertIsNotNone(signal)
        # Worse VWAP 0.41: edge 4% < 5% threshold -> no trade
        self.assertIsNone(portfolio.reprice_signal(signal, .41, .41))

    def test_kelly_sizing_uses_conservative_probability(self):
        portfolio = Portfolio(BotConfig(
            initial_bankroll=100,
            min_edge=.05,
            entry_price_buffer=0,
            uncertainty_edge_multiplier=1,
            kelly_fraction=1,
            max_position_pct=1,
        ))
        estimate = Estimate("uncertain", "Uncertain?", .80, [.75, .85], .05, "")

        signal = portfolio.generate_signal(self._market(), estimate)

        self.assertIsNotNone(signal)
        self.assertAlmostEqual(signal.edge, .25)
        self.assertAlmostEqual(signal.position_size_usd, 50)


class LiquidationEquityTests(unittest.TestCase):
    def test_drawdown_uses_liquidation_value_not_cost_basis(self):
        config = BotConfig(
            initial_bankroll=100.0,
            daily_stop_loss_pct=0.20,
            max_drawdown_pct=0.90,
        )
        portfolio = Portfolio(config)
        portfolio.bankroll = 50.0
        portfolio.positions = [
            Position(
                condition_id="market-1",
                question="Test",
                side=Side.YES,
                token_id="token-1",
                entry_price=0.50,
                size_usd=50.0,
                shares=100.0,
                current_price=0.20,
                unrealized_pnl=-30.0,
                category="test",
            )
        ]

        self.assertAlmostEqual(portfolio.liquidation_value(), 20.0)
        self.assertAlmostEqual(portfolio.equity(), 70.0)
        self.assertFalse(portfolio.check_portfolio_risk())

    def test_healthy_refreshed_portfolio_clears_persisted_halt(self):
        position = Position(
            condition_id="recovery-market",
            question="Recovery test",
            side=Side.YES,
            token_id="recovery-token",
            entry_price=0.50,
            size_usd=5.0,
            shares=10.0,
            current_price=0.60,
            unrealized_pnl=1.0,
            category="test",
        )
        portfolio = Portfolio(BotConfig(daily_stop_loss_pct=1.0, max_drawdown_pct=0.99), PortfolioSnapshot(
            bankroll=0.50,
            initial_bankroll=10.0,
            positions=[position],
            high_water_mark=6.50,
            daily_start_value=6.50,
            total_realized_pnl=0.0,
            total_trades=0,
            is_halted=True,
        ))

        self.assertTrue(portfolio.check_portfolio_risk())
        self.assertFalse(portfolio.is_halted)

    def test_missing_position_quotes_hold_haircut_without_deferral(self):
        portfolio = Portfolio(BotConfig(initial_bankroll=.98, quote_failure_grace_cycles=3))
        portfolio.positions = [
            Position("market", "Quote outage", Side.YES, "token", .5, 5, 10, .4, -1, "test")
        ]

        for _ in range(3):
            portfolio.update_position_quotes({})

        # Grace exhausted: held at the haircut value forever — never zeroed,
        # never deferred; risk checks and the scan keep running.
        self.assertAlmostEqual(portfolio.positions[0].current_price, 0.3)
        self.assertTrue(portfolio.check_portfolio_risk())
        self.assertFalse(portfolio.is_halted)


if __name__ == "__main__":
    unittest.main()
