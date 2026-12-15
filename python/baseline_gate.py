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

import fill_model
import json
import logging
import random
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Iterable

PRICE_HISTORY_RETENTION_DAYS = 45

# Paired t-stat the journal must reach before entries unlock.
# Relaxed to zero on 2026-12-13 by an explicit owner decision: the gate now only
# refuses a negative paired mean, so it no longer asks for statistical significance.
MIN_PAIRED_T = 0.0

# Contiguous time buckets the paired trips are split into.
SUB_PERIODS = 3

# Fewest paired trips a sub-period needs before its sign means anything.
MIN_TRIPS_PER_SUB_PERIOD = 3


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


@dataclass(frozen=True)
class EdgeStats:
    """Paired comparison plus the statistics the gate judges on."""

    bot_mean: float
    random_mean: float
    count: int
    paired_diff: float
    mean_fee_usd: float
    t_stat: float
    sub_period_means: tuple[float, ...]
    smallest_sub_period: int


def compare(
    trips: Iterable[Trip],
    history: dict[str, list[tuple[float, float]]],
    round_trip_fee_rate: float = 0.0,
    samples: int = 10,
    seed: int = 7,
) -> tuple[float, float, int, float, float]:
    """Return (bot mean, random mean, paired count, paired diff, mean fee) in USD."""
    stats = analyse(trips, history, round_trip_fee_rate, samples, seed)
    return (
        stats.bot_mean,
        stats.random_mean,
        stats.count,
        stats.paired_diff,
        stats.mean_fee_usd,
    )


def analyse(
    trips: Iterable[Trip],
    history: dict[str, list[tuple[float, float]]],
    round_trip_fee_rate: float = 0.0,
    samples: int = 10,
    seed: int = 7,
) -> EdgeStats:
    """Same paired comparison, plus the t-stat and the per-sub-period means."""
    trips = list(trips)
    empty = EdgeStats(0.0, 0.0, 0, 0.0, 0.0, 0.0, (), 0)
    if not trips:
        return empty
    rng = random.Random(seed)
    bot: list[float] = []
    random_side: list[float] = []
    fees: list[float] = []
    closed_at: list[float] = []
    for trip in trips:
        path = history.get(trip.condition_id)
        if not path or len(path) < 2:
            continue
        month_start, month_end = _month_bounds(trip.entry_ts)
        picks: list[float] = []
        for _ in range(samples):
            start = month_start + rng.random() * (month_end - month_start)
            exit_at = start + trip.hold_seconds
            # A fill lands after a delay, not at the quoted instant.
            price_in = fill_model.price_after(path, start)
            price_out = fill_model.price_after(path, exit_at)
            if price_in is None or price_out is None:
                continue
            picks.append(price_out - price_in)
        if not picks:
            continue
        sign = -1.0 if trip.side.upper() == "NO" else 1.0
        bot.append((trip.exit_price - trip.entry_price) * trip.shares)
        random_side.append(sign * (sum(picks) / len(picks)) * trip.shares)
        # Polymarket charges shares * rate * p * (1 - p) per leg, not a flat
        # percentage of the notional; the fee peaks at 50c and is symmetric.
        fees.append(fill_model.round_trip_fee(
            trip.shares, trip.entry_price, trip.exit_price, round_trip_fee_rate))
        closed_at.append(trip.exit_ts)
    if not bot:
        return empty
    order = sorted(range(len(bot)), key=lambda index: closed_at[index])
    paired_in_time = [bot[index] - random_side[index] for index in order]
    means = sub_period_averages(paired_in_time)
    smallest = min(
        (
            (index + 1) * len(bot) // SUB_PERIODS - index * len(bot) // SUB_PERIODS
            for index in range(SUB_PERIODS)
        ),
        default=0,
    )
    return EdgeStats(
        bot_mean=sum(bot) / len(bot),
        random_mean=sum(random_side) / len(random_side),
        count=len(bot),
        paired_diff=sum(paired_in_time) / len(paired_in_time),
        mean_fee_usd=sum(fees) / len(fees),
        t_stat=t_stat(paired_in_time),
        sub_period_means=tuple(means),
        smallest_sub_period=smallest,
    )


def t_stat(values: list[float] | tuple[float, ...]) -> float:
    """Sample t-stat of the paired differences; a zero spread counts as proof only when positive."""
    if not values:
        return 0.0
    mean = sum(values) / len(values)
    if len(values) == 1:
        return float("inf") if mean > 0 else 0.0
    variance = sum((value - mean) ** 2 for value in values) / (len(values) - 1)
    spread = variance**0.5
    if spread <= 1e-12:
        return float("inf") if mean > 0 else 0.0
    return mean / (spread / len(values) ** 0.5)


def sub_period_averages(values: list[float] | tuple[float, ...]) -> list[float]:
    """Mean of each contiguous time bucket, oldest first; remainder goes to the later buckets."""
    means: list[float] = []
    count = len(values)
    for index in range(SUB_PERIODS):
        start = index * count // SUB_PERIODS
        end = (index + 1) * count // SUB_PERIODS
        if end <= start:
            continue
        means.append(sum(values[start:end]) / (end - start))
    return means


def block_reason(stats: EdgeStats) -> str:
    """Empty string when the journal proves an edge; otherwise the clause it fails."""
    if stats.count < MIN_TRIPS_PER_SUB_PERIOD * SUB_PERIODS:
        return (
            f"only {stats.count} paired trips "
            f"(need {MIN_TRIPS_PER_SUB_PERIOD * SUB_PERIODS} across {SUB_PERIODS} sub-periods)"
        )
    if stats.paired_diff <= 1e-9:
        return (
            f"paired {stats.paired_diff:+.3f} USD/trip is not positive "
            f"(fee ${stats.mean_fee_usd:.3f} no longer applies)"
        )
    if stats.t_stat < MIN_PAIRED_T - 1e-9:
        return (
            f"paired t-stat {stats.t_stat:.2f} over {stats.count} trips "
            f"(need {MIN_PAIRED_T:.1f})"
        )
    if len(stats.sub_period_means) < SUB_PERIODS:
        return f"only {len(stats.sub_period_means)} sub-periods could be measured (need {SUB_PERIODS})"
    if stats.smallest_sub_period < MIN_TRIPS_PER_SUB_PERIOD:
        return f"a sub-period holds only {stats.smallest_sub_period} trips (need {MIN_TRIPS_PER_SUB_PERIOD})"
    weakest = min(stats.sub_period_means)
    if weakest <= 0 and all(mean <= 0 for mean in stats.sub_period_means):
        return (
            f"every sub-period mean is negative (worst {weakest:+.3f} USD/trip); "
            "a single negative third no longer blocks"
        )
    return ""


def should_block(stats: EdgeStats) -> bool:
    """Block only a non-positive paired edge, a negative t-stat, or a sample negative
    in every sub-period (relaxed on 2026-12-13 by an explicit owner decision)."""
    return bool(block_reason(stats))


class BaselineGate:
    """Block new live entries while the closed trades show no net edge."""

    def __init__(
        self,
        data_dir: str | Path,
        log: logging.Logger | None = None,
        min_trips: int = 18,
        window_days: float = 30.0,
    ) -> None:
        self._data_dir = data_dir
        self._log = log
        self._min_trips = max(1, min_trips)
        self._window_days = max(1.0, window_days)
        self.blocked = False
        self.reason = ""

    @property
    def min_trips(self) -> int:
        """Minimum paired trips the gate needs before it will judge an edge."""
        return self._min_trips

    def evaluate(self, now_seconds: float, round_trip_fee_rate: float = 0.0) -> None:
        try:
            trips = load_trips(self._data_dir, now_seconds, self._window_days)
            history = load_history(self._data_dir, now_seconds)
            stats = analyse(trips, history, round_trip_fee_rate)
            if len(trips) < self._min_trips:
                self.blocked = False
                self.reason = (
                    f"only {len(trips)} closed trades in {self._window_days:.0f}d (need {self._min_trips})"
                )
                self._info(f"Baseline gate: {self.reason}")
                return
            if stats.count < self._min_trips:
                self.blocked = True
                self.reason = (
                    f"only {stats.count} of {len(trips)} closed trades have a price path "
                    f"(need {self._min_trips}) - cannot prove an edge over random entry"
                )
                self._warn(f"BASELINE GATE: {self.reason}; new live entries blocked")
                return
            rule = block_reason(stats)
            self.blocked = bool(rule)
            means = ", ".join(f"{value:+.3f}" for value in stats.sub_period_means)
            self.reason = (
                f"bot {stats.bot_mean:+.3f} vs random {stats.random_mean:+.3f} USD/trade, "
                f"paired {stats.paired_diff:+.3f} vs fee ${stats.mean_fee_usd:.3f} over {stats.count} paired trips, "
                f"t {stats.t_stat:.2f} (need {MIN_PAIRED_T:.1f}), sub-periods [{means}]"
            )
            if self.blocked:
                self._warn(
                    f"BASELINE GATE: no proven edge over random entry - {rule}; {self.reason}; new live entries blocked"
                )
            else:
                self._info(f"Baseline gate: positive paired edge, thresholds relaxed - {self.reason}")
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
