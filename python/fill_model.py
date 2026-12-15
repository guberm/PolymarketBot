"""Polymarket execution model for the backtests: taker-fee curve and fill latency.

Fees are not a flat percentage of the notional. Polymarket charges
``fee = shares * feeRate * p * (1 - p)`` where ``p`` is the share price
(https://docs.polymarket.com/trading/fees), so the same dollar fee is paid at
30c and at 70c and the fee peaks at 50c. A backtest that multiplies the notional
by a single rate is wrong in both directions: it overcharges near the extremes
and undercharges near 50c.

Fills also do not happen at the quoted instant. The tests here model an order
that lands ``LATENCY_SECONDS`` later against the recorded price path, which is
the same shape resolvedkit and marketlens use (250 ms by default).
"""
from __future__ import annotations

import bisect

# Polymarket taker fee rates by market category (docs, 2026-12).
CATEGORY_RATES: dict[str, float] = {
    "crypto_5m": 0.05,
    "crypto": 0.01,
    "sports": 0.05,
    "finance": 0.05,
    "tech": 0.05,
    "politics_election": 0.05,
    "politics": 0.01,
    "economics": 0.01,
    "culture": 0.01,
    "weather": 0.01,
    "mentions": 0.01,
    "geopolitics": 0.0,
    "combos": 0.05,
    "other": 0.05,
}

DEFAULT_FEE_RATE = CATEGORY_RATES["other"]
MIN_FEE_USD = 0.00001
LATENCY_SECONDS = 0.25


def taker_fee(shares: float, price: float, fee_rate: float) -> float:
    """Fee in USDC for one taker leg: shares * rate * p * (1 - p)."""
    if shares <= 0 or fee_rate <= 0:
        return 0.0
    p = min(max(price, 0.0), 1.0)
    raw = shares * fee_rate * p * (1.0 - p)
    # Polymarket rounds the charge to five decimal places with a minimum of
    # 0.00001 USDC (docs.polymarket.com/trading/fees).
    return max(round(raw, 5), MIN_FEE_USD) if raw > 0 else 0.0


def round_trip_fee(shares: float, entry_price: float, exit_price: float, round_trip_rate: float) -> float:
    """Both legs at half the round-trip rate, priced at their own fill prices."""
    leg_rate = max(0.0, round_trip_rate) / 2.0
    return taker_fee(shares, entry_price, leg_rate) + taker_fee(shares, exit_price, leg_rate)


def category_fee_rate(category: str, *, election: bool = False, crypto_five_minute: bool = False) -> float:
    """Map a market category to the published taker rate; unknown categories use 'other'."""
    key = str(category).strip().casefold()
    if key in ("crypto", "crypto_5m") and crypto_five_minute:
        return CATEGORY_RATES["crypto_5m"]
    if key.startswith("politic") and election:
        return CATEGORY_RATES["politics_election"]
    if key in CATEGORY_RATES:
        return CATEGORY_RATES[key]
    return CATEGORY_RATES["other"]


def price_after(path: list[tuple[float, float]], ts: float, latency_seconds: float = LATENCY_SECONDS) -> float | None:
    """Price the order actually sees: the last recorded point at or before ts + latency."""
    if not path:
        return None
    target = ts + max(0.0, latency_seconds)
    index = bisect.bisect_right(path, (target, float("inf"))) - 1
    if index < 0:
        return None
    return path[index][1]


def fill_delay_note(latency_seconds: float = LATENCY_SECONDS) -> str:
    """One line for reports, so a reader knows the fill assumption behind the numbers."""
    return f"fills land after {latency_seconds * 1000:.0f} ms against the recorded price path"
