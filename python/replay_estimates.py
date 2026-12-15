"""Deterministically replay recorded estimate decisions without external APIs."""

from __future__ import annotations

import argparse
import json
from dataclasses import asdict, dataclass
from pathlib import Path

import fill_model


@dataclass
class ReplayConfig:
    bankroll: float = 100.0
    # Per-leg taker rate for a category the row does not name; 0 disables fees.
    fee_rate: float | None = None
    min_edge: float = 0.12
    uncertainty_edge_multiplier: float = 1.0
    entry_buffer: float = 0.02
    kelly_fraction: float = 0.15
    max_position_pct: float = 0.15
    max_total_exposure_pct: float = 1.0
    max_category_exposure_pct: float = 0.80
    max_event_exposure_pct: float = 0.30
    min_trade_usd: float = 0.50


def load_jsonl(path: Path) -> list[dict]:
    if not path.exists():
        return []
    rows = []
    for line in path.read_text(encoding="utf-8").splitlines():
        try:
            rows.append(json.loads(line))
        except (json.JSONDecodeError, ValueError):
            continue
    return rows


def replay(rows: list[dict], config: ReplayConfig) -> dict:
    bankroll = config.bankroll
    positions: dict[str, dict] = {}
    trades = signals = risk_blocked = resolved = wins = 0
    brier_sum = 0.0
    equity_points = [bankroll]
    category_pnl: dict[str, float] = {}
    expected_value = realized_pnl = max_exposure = total_fees = 0.0

    for row in rows:
        condition_id = str(row.get("condition_id", ""))
        if row.get("record_type") == "resolution":
            position = positions.pop(condition_id, None)
            if position is None:
                continue
            won = (position["side"] == "YES") == (float(row.get("actual_outcome", 0)) == 1.0)
            payout = position["shares"] if won else 0.0
            bankroll += payout
            pnl = payout - position["size"] - position["fee"]
            realized_pnl += pnl
            resolved += 1
            wins += won
            brier_sum += (position["fair"] - (1.0 if won else 0.0)) ** 2
            category_pnl[position["category"]] = category_pnl.get(position["category"], 0.0) + pnl
            equity_points.append(bankroll)
            continue
        if row.get("record_type", "evaluation") != "evaluation":
            continue
        if condition_id in positions:
            # Keep the latest quote for open positions so unresolved markets can
            # be marked at the last observed price instead of cost.
            mark = float(row.get("market_yes_price", 0) or 0)
            if 0 < mark < 1:
                positions[condition_id]["last_yes"] = mark
            continue

        fair = float(row.get("fair_probability", 0.5))
        uncertainty = max(0.0, float(row.get("confidence", 0)) * config.uncertainty_edge_multiplier)
        yes_price = min(float(row.get("market_yes_price", 0)) + config.entry_buffer, 0.99)
        no_price = min(float(row.get("market_no_price", 0)) + config.entry_buffer, 0.99)
        yes_probability = max(0.0, fair - uncertainty)
        no_probability = max(0.0, 1 - fair - uncertainty)
        yes_edge, no_edge = yes_probability - yes_price, no_probability - no_price
        side, price, probability, edge = (
            ("YES", yes_price, yes_probability, yes_edge)
            if yes_edge > no_edge else ("NO", no_price, no_probability, no_edge)
        )
        if edge <= config.min_edge or not 0 < price < 1:
            continue
        signals += 1

        exposure = sum(position["size"] for position in positions.values())
        equity = bankroll + exposure
        odds = 1 / price - 1
        kelly_raw = max(0.0, (odds * probability - (1 - probability)) / odds)
        size = min(kelly_raw * config.kelly_fraction * equity,
                   config.max_position_pct * equity, bankroll)
        category = str(row.get("category", "other"))
        event = str(row.get("event_title", "")).strip().casefold()
        category_exposure = sum(p["size"] for p in positions.values() if p["category"] == category)
        event_exposure = sum(p["size"] for p in positions.values() if event and p["event"] == event)
        blocked = (
            size < max(config.min_trade_usd, 5 * price, 1.0)
            or exposure + size > equity * config.max_total_exposure_pct
            or category_exposure + size > equity * config.max_category_exposure_pct
            or (event and event_exposure + size > equity * config.max_event_exposure_pct)
        )
        if blocked:
            risk_blocked += 1
            continue

        shares = size / price
        # Polymarket charges shares * rate * p * (1 - p) on the taker entry; a
        # resolution payout is a redemption, so the exit leg carries no fee.
        rate = (config.fee_rate if config.fee_rate is not None
                else fill_model.category_fee_rate(category))
        fee = fill_model.taker_fee(shares, price, rate)
        positions[condition_id] = {"side": side, "shares": shares, "size": size,
                                   "category": category, "event": event, "fair": fair,
                                   "fee": fee, "last_yes": None}
        bankroll -= size + fee
        total_fees += fee
        trades += 1
        expected_value += edge * shares
        max_exposure = max(max_exposure, exposure + size)

    # Unresolved markets stay open at cost in bankroll; mark them at the last
    # observed YES price so the report shows the paper loss or gain (resolvedkit).
    unresolved_value = 0.0
    for position in positions.values():
        last = position.get("last_yes")
        if last is None:
            last = position["fair"] if position["side"] == "YES" else 1.0 - position["fair"]
        side_price = last if position["side"] == "YES" else 1.0 - last
        unresolved_value += position["shares"] * side_price
    open_cost = sum(p["size"] for p in positions.values())

    peak, max_drawdown = bankroll, 0.0
    for point in equity_points:
        peak = max(peak, point)
        max_drawdown = max(max_drawdown, peak - point)

    return {
        "evaluations": sum(row.get("record_type", "evaluation") == "evaluation" for row in rows),
        "signals": signals, "trades": trades, "risk_blocked": risk_blocked,
        "resolved_trades": resolved,        "open_positions": len(positions),
        "unresolved_markets": len(positions),
        "unresolved_value": round(unresolved_value, 6),
        "unresolved_mark_pnl": round(unresolved_value - open_cost, 6),
        "ending_bankroll": round(bankroll, 6),
        "open_exposure": round(sum(p["size"] for p in positions.values()), 6),
        "max_exposure": round(max_exposure, 6),
        "expected_value": round(expected_value, 6),
        "realized_pnl": round(realized_pnl, 6),
        "fees_paid": round(total_fees, 6),
        "win_rate": round(wins / resolved, 4) if resolved else None,
        "max_drawdown": round(max_drawdown, 6),
        "brier_mean": round(brier_sum / resolved, 6) if resolved else None,
        "category_pnl": {k: round(v, 6) for k, v in sorted(category_pnl.items())},
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--estimates", default="../data/estimates.jsonl")
    defaults = asdict(ReplayConfig())
    for name, default in defaults.items():
        parser.add_argument(f"--{name.replace('_', '-')}", type=float, default=default)
    args = parser.parse_args()
    config = ReplayConfig(**{name: getattr(args, name) for name in defaults})
    print(json.dumps(replay(load_jsonl(Path(args.estimates)), config), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
