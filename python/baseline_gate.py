"""Baseline gate: does the bot beat a random entry on the same price path?

Python port of ``dotnet/PolymarketBot/Services/BaselineGate.cs``. The journal is a
list of survivors, so a real edge has to survive a comparison against a random
entry on the same market, in the same month, held for the same time.

Two rules keep the comparison honest:

* the recorded path is the YES price while the journal prices the side held, so a
  NO trip's random move is flipped onto the NO side before averaging;
* the bot mean and the random mean describe the SAME paired trips, and a sample
  that cannot be paired must not unlock live entries.

The python runtime has no learned taker fee, so ``round_trip_fee_rate`` is passed
by the caller (0.0 here); the fee clause is inert until one exists, while the
paired comparison still applies.
"""

from __future__ import annotations

import bisect
import json
import logging
import random
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Iterable

PRICE_HISTORY_RETENTION_DAYS = 45


@dataclass(frozen=True)
class Trip:
    condition_id: str
    side: str
    entry_ts: float
    hold_seconds: float
    entry_price: float
    exit_price: float
    shares: float
    size_usd: float
    exit_ts: float


def record_price(data_dir: str | Path, condition_id: str, yes_price: float, now_seconds: float) -> None:
    """Append one observed YES price; a missing write never stops the scan."""
    if not condition_id or yes_price <= 0 or yes_price >= 1:
        return
    try:
        path = Path(data_dir)
        path.mkdir(parents=True, exist_ok=True)
        record = {"ts": now_seconds, "cid": condition_id, "yes": yes_price}
        with (path / "price-history.jsonl").open("a", encoding="utf-8") as handle:
            handle.write(json.dumps(record) + "\n")
    except OSError:
        return


def _number(row: dict, name: str) -> float:
    value = row.get(name)
    return float(value) if isinstance(value, (int, float)) else 0.0


def load_trips(data_dir: str | Path, now_seconds: float, window_days: float = 30.0) -> list[Trip]:
    """Rebuild closed round trips from the journal, FIFO per condition and side."""
    path = Path(data_dir) / "trades.jsonl"
    if not path.exists():
        return []
    cutoff = now_seconds - window_days * 86400.0
    open_entries: dict[tuple[str, str], tuple[float, float, float, float]] = {}
    trips: list[Trip] = []
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            row = json.loads(line)
        except ValueError:
            continue
        cid = row.get("condition_id") or ""
        side = row.get("side") or ""
        if not cid or not side:
            continue
        key = (cid, side)
        action = row.get("action")
        if action == "BUY":
            open_entries[key] = (
                _number(row, "timestamp"),
                _number(row, "price"),
                _number(row, "shares"),
                _number(row, "size_usd"),
            )
            continue
        entry = open_entries.pop(key, None)
        if entry is None:
            continue
        ts = _number(row, "timestamp")
        if ts < cutoff:
            continue
        entry_ts, entry_price, entry_shares, entry_size = entry
        trips.append(
            Trip(
                condition_id=cid,
                side=side,
                entry_ts=entry_ts,
                hold_seconds=ts - entry_ts,
                entry_price=entry_price,
                exit_price=_number(row, "price"),
                shares=min(entry_shares, _number(row, "shares")),
                size_usd=entry_size,
                exit_ts=ts,
            )
        )
    return trips


def load_history(data_dir: str | Path, now_seconds: float) -> dict[str, list[tuple[float, float]]]:
    path = Path(data_dir) / "price-history.jsonl"
    if not path.exists():
        return {}
    cutoff = now_seconds - (PRICE_HISTORY_RETENTION_DAYS + 40) * 86400.0
    history: dict[str, list[tuple[float, float]]] = {}
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            row = json.loads(line)
        except ValueError:
            continue
        cid = row.get("cid") or ""
        ts = _number(row, "ts")
        if not cid or ts < cutoff:
            continue
        history.setdefault(cid, []).append((ts, _number(row, "yes")))
    for points in history.values():
        points.sort()
    return history


def _price_at(path: list[tuple[float, float]], ts: float) -> float | None:
    index = bisect.bisect_right(path, (ts, float("inf"))) - 1
    return path[index][1] if index >= 0 else None


def _month_bounds(ts: float) -> tuple[float, float]:
    moment = datetime.fromtimestamp(ts, tz=timezone.utc)
    start = datetime(moment.year, moment.month, 1, tzinfo=timezone.utc)
    end = datetime(moment.year + (moment.month == 12), 1 if moment.month == 12 else moment.month + 1, 1, tzinfo=timezone.utc)
    return start.timestamp(), end.timestamp()


def compare(
    trips: Iterable[Trip],
    history: dict[str, list[tuple[float, float]]],
    round_trip_fee_rate: float = 0.0,
    samples: int = 10,
    seed: int = 7,
) -> tuple[float, float, int, float, float]:
    """Return (bot mean, random mean, paired count, paired diff, mean fee) in USD."""
    trips = list(trips)
    if not trips:
        return 0.0, 0.0, 0, 0.0, 0.0
    rng = random.Random(seed)
    bot: list[float] = []
    random_side: list[float] = []
    fees: list[float] = []
    for trip in trips:
        path = history.get(trip.condition_id)
        if not path or len(path) < 2:
            continue
        month_start, month_end = _month_bounds(trip.entry_ts)
        picks: list[float] = []
        for _ in range(samples):
            start = month_start + rng.random() * (month_end - month_start)
            exit_at = start + trip.hold_seconds
            price_in = _price_at(path, start)
            price_out = _price_at(path, exit_at)
            if price_in is None or price_out is None:
                continue
            picks.append(price_out - price_in)
        if not picks:
            continue
        sign = -1.0 if trip.side.upper() == "NO" else 1.0
        bot.append((trip.exit_price - trip.entry_price) * trip.shares)
        random_side.append(sign * (sum(picks) / len(picks)) * trip.shares)
        fees.append(round_trip_fee_rate * trip.size_usd)
    if not bot:
        return 0.0, 0.0, 0, 0.0, 0.0
    paired = [bot_value - random_value for bot_value, random_value in zip(bot, random_side)]
    return (
        sum(bot) / len(bot),
        sum(random_side) / len(random_side),
        len(bot),
        sum(paired) / len(paired),
        sum(fees) / len(fees),
    )


def should_block(bot_mean: float, paired_diff: float, mean_fee_usd: float) -> bool:
    """A trip is worth repeating only when it beat random AND clears the fee."""
    return paired_diff <= 0 or bot_mean <= mean_fee_usd + 1e-9


class BaselineGate:
    """Block new live entries while the closed trades show no net edge."""

    def __init__(
        self,
        data_dir: str | Path,
        log: logging.Logger | None = None,
        min_trips: int = 20,
        window_days: float = 30.0,
    ) -> None:
        self._data_dir = data_dir
        self._log = log
        self._min_trips = max(1, min_trips)
        self._window_days = max(1.0, window_days)
        self.blocked = False
        self.reason = ""

    def evaluate(self, now_seconds: float, round_trip_fee_rate: float = 0.0) -> None:
        try:
            trips = load_trips(self._data_dir, now_seconds, self._window_days)
            history = load_history(self._data_dir, now_seconds)
            bot_mean, random_mean, paired_count, paired_diff, mean_fee = compare(
                trips, history, round_trip_fee_rate
            )
            if len(trips) < self._min_trips:
                self.blocked = False
                self.reason = (
                    f"only {len(trips)} closed trades in {self._window_days:.0f}d (need {self._min_trips})"
                )
                self._info(f"Baseline gate: {self.reason}")
                return
            if paired_count < self._min_trips:
                self.blocked = True
                self.reason = (
                    f"only {paired_count} of {len(trips)} closed trades have a price path "
                    f"(need {self._min_trips}) - cannot prove an edge over random entry"
                )
                self._warn(f"BASELINE GATE: {self.reason}; new live entries blocked")
                return
            self.blocked = should_block(bot_mean, paired_diff, mean_fee)
            self.reason = (
                f"bot {bot_mean:+.3f} vs random {random_mean:+.3f} USD/trade, "
                f"paired {paired_diff:+.3f} vs fee ${mean_fee:.2f} over {paired_count} paired trips"
            )
            if self.blocked:
                self._warn(f"BASELINE GATE: no net edge over random entry - {self.reason}; new live entries blocked")
            else:
                self._info(f"Baseline gate: net edge over random entry after fees - {self.reason}")
        except Exception as error:  # noqa: BLE001 - the gate must never stop the scan
            self.blocked = False
            self.reason = f"gate failed open: {error}"
            self._warn(f"Baseline gate error, continuing: {error}")

    def _info(self, message: str) -> None:
        if self._log is not None:
            self._log.info(message)

    def _warn(self, message: str) -> None:
        if self._log is not None:
            self._log.warning(message)
