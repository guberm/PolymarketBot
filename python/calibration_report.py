"""Market-level calibration: are the ensemble's fairs better than the market's price?

Complements `calibration.py`, which derives per-provider weights. This module answers
a different question on the same journal: over markets that RESOLVED, how well did the
ensemble's fair for YES predict the outcome compared with the market's own YES price?

A model that cannot beat the market's Brier score is not demonstrating an edge, and
its "edge" is noise. The paired bootstrap keeps the report deterministic; with a
handful of resolved markets the honest output is a direction, not a verdict.
"""
from __future__ import annotations

import json
import random
import statistics
from dataclasses import dataclass
from pathlib import Path

BINS = 5
BOOTSTRAP_ROUNDS = 4000
SEED = 7


@dataclass(frozen=True)
class Sample:
    condition_id: str
    fair: float
    market: float
    outcome: float
    timestamp: float


def load_samples(path: str | Path) -> list[Sample]:
    """Last pre-resolution estimate per market, joined to its own resolution record.

    Two passes over the journal: resolutions can appear anywhere in the file, and an
    estimate written after its market resolved is not a forecast, so it never counts.
    """
    resolutions = _load_resolutions(path)
    latest: dict[str, Sample] = {}
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            try:
                row = json.loads(line)
            except ValueError:
                continue
            if row.get("record_type") == "resolution":
                continue
            fair, market = row.get("fair_probability"), row.get("market_yes_price")
            if fair is None or market is None:
                continue
            cid = str(row["condition_id"])
            resolved = resolutions.get(cid)
            if resolved is None:
                continue
            timestamp = float(row["timestamp"])
            if timestamp >= resolved[0]:
                continue
            current = latest.get(cid)
            if current is None or timestamp > current.timestamp:
                latest[cid] = Sample(cid, float(fair), float(market), resolved[1], timestamp)
    return sorted(latest.values(), key=lambda s: s.timestamp)


def _load_resolutions(path: str | Path) -> dict[str, tuple[float, float]]:
    resolutions: dict[str, tuple[float, float]] = {}
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            try:
                row = json.loads(line)
            except ValueError:
                continue
            if row.get("record_type") != "resolution" or row.get("actual_outcome") is None:
                continue
            try:
                outcome = float(row["actual_outcome"])
            except (TypeError, ValueError):
                continue
            if not 0.0 <= outcome <= 1.0:
                continue
            resolutions[str(row["condition_id"])] = (float(row["timestamp"]), outcome)
    return resolutions


def brier(samples: list[Sample], field: str) -> float:
    if not samples:
        return float("nan")
    return sum((getattr(s, field) - s.outcome) ** 2 for s in samples) / len(samples)


def bin_index(probability: float) -> int:
    return min(max(int(probability * BINS), 0), BINS - 1)


def bin_table(samples: list[Sample]) -> list[dict]:
    buckets: dict[int, list[Sample]] = {}
    for sample in samples:
        buckets.setdefault(bin_index(sample.fair), []).append(sample)
    rows = []
    for index in sorted(buckets):
        group = buckets[index]
        rows.append({
            "bin": f"{index / BINS:.1f}-{(index + 1) / BINS:.1f}",
            "n": len(group),
            "predicted": round(statistics.mean(s.fair for s in group), 3),
            "market": round(statistics.mean(s.market for s in group), 3),
            "actual": round(statistics.mean(s.outcome for s in group), 3),
            "bot_mse": round(statistics.mean((s.fair - s.outcome) ** 2 for s in group), 3),
            "market_mse": round(statistics.mean((s.market - s.outcome) ** 2 for s in group), 3),
        })
    return rows


def paired_difference(samples: list[Sample]) -> dict:
    """Mean squared-error difference (bot minus market); positive means the bot is worse."""
    diffs = [(s.fair - s.outcome) ** 2 - (s.market - s.outcome) ** 2 for s in samples]
    if not diffs:
        return {"n": 0, "mean": None, "ci_low": None, "ci_high": None}
    rng = random.Random(SEED)
    means = sorted(statistics.mean(rng.choices(diffs, k=len(diffs)))
                   for _ in range(BOOTSTRAP_ROUNDS))
    return {
        "n": len(diffs),
        "mean": round(statistics.mean(diffs), 4),
        "ci_low": round(means[int(0.025 * len(means))], 4),
        "ci_high": round(means[int(0.975 * len(means)) - 1], 4),
    }


def report(samples: list[Sample]) -> dict:
    return {
        "markets": len(samples),
        "base_rate": round(statistics.mean(s.outcome for s in samples), 3) if samples else None,
        "brier_bot": round(brier(samples, "fair"), 4),
        "brier_market": round(brier(samples, "market"), 4),
        "paired_diff": paired_difference(samples),
        "bins": bin_table(samples),
        "note": "direction only: a handful of resolved markets cannot prove calibration",
    }


def main(path: str | Path) -> dict:
    data = report(load_samples(path))
    print(json.dumps(data, ensure_ascii=False, indent=2))
    return data


if __name__ == "__main__":
    import sys

    main(sys.argv[1] if len(sys.argv) > 1 else "data/estimates.jsonl")
