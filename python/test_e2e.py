"""End-to-end paper cycle: Gamma scan -> CLOB book -> estimate -> buy -> resolution -> restart.

Only the HTTP layer is faked. The scanner, estimator, portfolio, paper trader,
persistence, replay and calibration modules are the real ones.
"""
from __future__ import annotations

import json
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

import estimator as estimator_module
import persistence
import replay_estimates
from config import BotConfig
from estimator import Estimator
from market_scanner import MarketScanner
from models import Estimate, Side, Trade, TradeAction
from portfolio import Portfolio
from trader import PaperTrader

NO_BOOK = {"bids": [], "asks": [], "timestamp": "0"}


class FakeResponse:
    def __init__(self, data, status: int = 200):
        self._data = data
        self.status_code = status
        self.headers: dict = {}

    def json(self):
        return self._data

    def raise_for_status(self):
        if self.status_code >= 400:
            raise RuntimeError(f"HTTP {self.status_code}")


def future_date(days: float = 20) -> str:
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + days * 86400))


def market_payload(condition_id: str, yes_token: str, no_token: str) -> dict:
    return {
        "conditionId": condition_id,
        "question": "Will the Fed leave rates unchanged in March 2026?",
        "description": "Resolves YES if the target range is unchanged after the March 2026 meeting.",
        "outcomes": json.dumps(["Yes", "No"]),
        "outcomePrices": json.dumps(["0.45", "0.55"]),
        "clobTokenIds": json.dumps([yes_token, no_token]),
        "liquidity": 50_000,
        "volume": 200_000,
        "volume24hr": 50_000,
        "bestBid": 0.44,
        "bestAsk": 0.46,
        "endDate": future_date(),
        "active": True,
        "closed": False,
    }


def event_payload(market: dict) -> list[dict]:
    return [{
        "title": "Fed decision in March 2026",
        "slug": "fed-decision-in-march-2026",
        "description": "Fed interest-rate decision",
        "markets": [market],
    }]


def book_payload(asks: list[tuple[str, str]], ts_ms: int | None = None) -> dict:
    return {
        "bids": [{"price": "0.44", "size": "500"}],
        "asks": [{"price": price, "size": size} for price, size in asks],
        "timestamp": str(ts_ms if ts_ms is not None else int(time.time() * 1000)),
    }


class FakeSession:
    def __init__(self, events: list[dict], books: dict[str, dict], resolutions: dict[str, dict]):
        self.events = events
        self.books = books
        self.resolutions = resolutions
        self.calls: list[tuple[str, dict]] = []

    def get(self, url, params=None, timeout=None):
        params = params or {}
        self.calls.append((url, dict(params)))
        if url.endswith("/events"):
            return FakeResponse(self.events if int(params.get("offset", 0)) == 0 else [])
        if url.endswith("/book"):
            return FakeResponse(self.books.get(params.get("token_id"), NO_BOOK))
        if "/markets/" in url:
            condition_id = url.rsplit("/", 1)[-1]
            data = self.resolutions.get(condition_id)
            if data is None:
                return FakeResponse({"closed": False, "tokens": []})
            return FakeResponse(data)
        raise AssertionError(f"unexpected HTTP call: {url} {params}")


def llm_response(probability: float) -> FakeResponse:
    return FakeResponse({
        "choices": [{"message": {"content": json.dumps({
            "probability": probability, "reasoning": "Polymarket prices an unchanged Fed.",
        })}}],
        "usage": {"prompt_tokens": 120, "completion_tokens": 40},
    })


def config_for(data_dir: str) -> BotConfig:
    return BotConfig(
        data_dir=data_dir,
        initial_bankroll=1000.0,
        ai_provider="openai",
        openai_api_key="e2e-test-key",
        openai_api_host="http://e2e.invalid",
        openai_enabled=True,
        anthropic_enabled=False,
        gemini_enabled=False,
        openrouter_enabled=False,
        azure_openai_enabled=False,
        jev_enabled=False,
        multi_provider=False,
        min_edge=0.05,
        kelly_fraction=0.15,
        max_position_pct=0.15,
        max_concurrent_positions=8,
    )


class EndToEndTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="hermes-e2e-")
        self.data_dir = self.tmp.name
        self.config = config_for(self.data_dir)
        self.condition_id = "0x" + "a" * 64
        self.market_dict = market_payload(self.condition_id, "tok-yes-e2e", "tok-no-e2e")
        self.events = event_payload(self.market_dict)
        self.books = {"tok-yes-e2e": book_payload([("0.46", "500"), ("0.47", "1000")])}
        self.resolutions: dict[str, dict] = {}
        self.session = FakeSession(self.events, self.books, self.resolutions)

    def tearDown(self):
        self.tmp.cleanup()

    def scanner(self) -> MarketScanner:
        scanner = MarketScanner(self.config)
        scanner.session = self.session
        return scanner

    def buy_cycle(self) -> tuple[MarketScanner, Portfolio, Trade]:
        scanner = self.scanner()
        markets = scanner.scan()
        self.assertEqual([m.condition_id for m in markets], [self.condition_id])
        market = markets[0]

        with patch.object(estimator_module.requests, "post", return_value=llm_response(0.80)):
            estimate = Estimator(self.config).estimate(market)
        self.assertIsInstance(estimate, Estimate)
        self.assertAlmostEqual(estimate.fair_probability, 0.80, places=6)

        portfolio = Portfolio(self.config)
        signal = portfolio.generate_signal(market, estimate)
        self.assertIsNotNone(signal)
        self.assertEqual(signal.side, Side.YES)

        quote = scanner.get_buy_quote(market.token_id_yes, signal.position_size_usd)
        self.assertIsNotNone(quote)
        self.assertTrue(quote.complete)
        self.assertAlmostEqual(quote.vwap, 0.46, places=9)

        repriced = portfolio.reprice_signal(
            signal, quote.vwap, quote.worst_price, quote.age_seconds
        )
        self.assertIsNotNone(repriced)
        self.assertGreater(repriced.edge, self.config.min_edge)
        self.assertTrue(portfolio.check_risk(repriced))
        self.assertIsNone(portfolio.generate_signal(market, Estimate(
            market_condition_id=market.condition_id, question=market.question,
            fair_probability=0.46, raw_estimates=[0.46], confidence=0.0,
            reasoning_summary="no edge",
        )), "a fair value at the ask must not produce a signal")

        trade = PaperTrader().execute(repriced, portfolio)
        self.assertIsNotNone(trade)
        self.assertTrue(trade.is_paper)
        persistence.append_trade(trade, self.data_dir)
        persistence.append_estimate_evaluation(
            market, estimate, self.data_dir, "openai", "buy", "edge",
            signal=repriced,
        )
        persistence.save_snapshot(portfolio.snapshot(), self.data_dir)
        return scanner, portfolio, trade

    def test_buy_then_resolution_then_restart(self):
        scanner, portfolio, trade = self.buy_cycle()
        position = portfolio.positions[0]
        self.assertEqual(position.side, Side.YES)
        self.assertAlmostEqual(position.entry_price, 0.46, places=9)
        self.assertAlmostEqual(portfolio.bankroll, 1000.0 - trade.size_usd, places=6)
        self.assertTrue(Path(self.data_dir, "trades.jsonl").exists())
        self.assertEqual(len(Path(self.data_dir, "estimates.jsonl").read_text().splitlines()), 1)

        # The market resolves YES: the position pays out its shares ($1 each).
        self.resolutions[self.condition_id] = {
            "closed": True,
            "tokens": [
                {"outcome": "Yes", "winner": True, "token_id": "tok-yes-e2e"},
                {"outcome": "No", "winner": False, "token_id": "tok-no-e2e"},
            ],
        }
        resolution = scanner.check_market_resolutions([self.condition_id])[self.condition_id]
        self.assertIsNotNone(resolution)
        self.assertEqual(resolution["winning_side"], "YES")

        won = position.side.value == resolution["winning_side"]
        pnl = portfolio.resolve_position(self.condition_id, won)
        self.assertTrue(won)
        self.assertAlmostEqual(pnl, position.shares - position.size_usd, places=6)
        self.assertEqual(portfolio.positions, [])
        exit_trade = Trade(
            trade_id="e2e-exit", condition_id=position.condition_id,
            question=position.question, side=position.side, action=TradeAction.SELL,
            price=1.0 if won else 0.0, size_usd=position.size_usd, shares=position.shares,
            timestamp=time.time(), is_paper=True, rationale="Market resolved: WON",
            exit_reason="resolved_won",
        )
        persistence.append_trade(exit_trade, self.data_dir)
        persistence.save_snapshot(portfolio.snapshot(), self.data_dir)

        # Restart from disk: the journal and snapshot must survive.
        snapshot = persistence.load_snapshot(self.data_dir)
        self.assertIsNotNone(snapshot)
        restarted = Portfolio(self.config, snapshot)
        self.assertEqual(restarted.positions, [])
        self.assertAlmostEqual(restarted.bankroll, portfolio.bankroll, places=6)
        self.assertAlmostEqual(restarted.total_realized_pnl, pnl, places=6)
        trades = [json.loads(line) for line in
                  Path(self.data_dir, "trades.jsonl").read_text().splitlines()]
        self.assertEqual([t["action"] for t in trades], ["BUY", "SELL"])
        self.assertAlmostEqual(trades[0]["size_usd"], trades[1]["size_usd"], places=9)

        # The estimate journal is replayable and the calibration report accepts it.
        journal = Path(self.data_dir, "estimates.jsonl")
        replayed = replay_estimates.replay(
            replay_estimates.load_jsonl(journal), replay_estimates.ReplayConfig(bankroll=1000.0)
        )
        self.assertEqual(replayed["evaluations"], 1)
        self.assertEqual(replayed["trades"], 1)
        self.assertEqual(replayed["open_positions"], 1, "no resolution row was written")

    def test_stale_book_blocks_the_buy(self):
        self.books["tok-yes-e2e"] = book_payload(
            [("0.46", "500")], ts_ms=int((time.time() - 300) * 1000)
        )
        scanner = self.scanner()
        market = scanner.scan()[0]
        portfolio = Portfolio(self.config)
        signal = portfolio.generate_signal(market, Estimate(
            market_condition_id=market.condition_id, question=market.question,
            fair_probability=0.80, raw_estimates=[0.80], confidence=0.0,
            reasoning_summary="cheap YES",
        ))
        self.assertIsNotNone(signal)
        self.assertIsNone(
            scanner.get_buy_quote(market.token_id_yes, signal.position_size_usd),
            "a 5-minute-old book must not fill the order",
        )

    def test_no_edge_market_is_skipped(self):
        scanner = self.scanner()
        market = scanner.scan()[0]
        portfolio = Portfolio(self.config)
        with patch.object(estimator_module.requests, "post", return_value=llm_response(0.50)):
            estimate = Estimator(self.config).estimate(market)
        self.assertIsNone(portfolio.generate_signal(market, estimate))
        self.assertEqual(portfolio.positions, [])


if __name__ == "__main__":
    unittest.main()
