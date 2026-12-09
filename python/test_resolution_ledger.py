"""Held-position resolution scheduling and the settlement ledger.

The bot asks the exchange about a held position only when its next check is due
(defer-and-retry), and records every payout in an append-only ledger that keeps
the payload the verdict came from. Both behaviours are pinned here.
"""

import json
import os
import shutil
import tempfile
import time
import unittest
from unittest.mock import Mock, patch

from config import BotConfig
from market_scanner import MarketScanner
from persistence import (
    append_settlement,
    clear_held_resolution_check,
    defer_held_resolution_check,
    get_due_held_resolution_checks,
)


class HeldResolutionCheckTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp(prefix="pmb-held-test-")

    def tearDown(self):
        shutil.rmtree(self.dir, ignore_errors=True)

    def test_due_checks_are_capped_and_ordered(self):
        due = get_due_held_resolution_checks(["a", "b", "c"], self.dir, 2)
        self.assertEqual(due, ["a", "b"])

    def test_deferred_check_drops_out_until_it_is_due(self):
        defer_held_resolution_check("a", self.dir, 60)
        due = get_due_held_resolution_checks(["a", "b", "c"], self.dir, 10)
        self.assertNotIn("a", due)
        self.assertIn("b", due)
        self.assertIn("c", due)

        with open(os.path.join(self.dir, "held-resolution-checks.json")) as stream:
            state = json.load(stream)
        self.assertEqual(state["a"]["attempts"], 1)
        remaining = state["a"]["next_check_at"] - time.time()
        self.assertTrue(3590 < remaining < 3610, remaining)

    def test_clearing_a_check_makes_it_due_again(self):
        defer_held_resolution_check("a", self.dir, 60)
        clear_held_resolution_check("a", self.dir)
        self.assertEqual(get_due_held_resolution_checks(["a"], self.dir, 10), ["a"])

    def test_settlement_ledger_appends_one_row_per_settlement(self):
        append_settlement(
            {
                "settlement_id": "s-1", "condition_id": "c-1", "won": True,
                "payout_usd": 5, "pnl_usd": 4, "source": "test-source",
                "resolution_raw": "{\"closed\": true}",
            },
            self.dir,
        )
        append_settlement({"settlement_id": "s-2", "condition_id": "c-2"}, self.dir)
        with open(os.path.join(self.dir, "settlements.jsonl")) as stream:
            lines = stream.read().splitlines()
        self.assertEqual(len(lines), 2)
        first = json.loads(lines[0])
        self.assertEqual(first["settlement_id"], "s-1")
        self.assertIs(first["won"], True)
        self.assertEqual(first["payout_usd"], 5)
        self.assertEqual(first["source"], "test-source")
        self.assertEqual(first["resolution_raw"], "{\"closed\": true}")


class ResolutionPayloadTests(unittest.TestCase):
    def test_resolution_carries_the_payload_it_came_from(self):
        scanner = MarketScanner(BotConfig())
        body = {
            "closed": True,
            "tokens": [
                {"outcome": "Yes", "winner": False},
                {"outcome": "No", "winner": True},
            ],
        }
        response = Mock()
        response.status_code = 200
        response.json.return_value = body
        response.raise_for_status.return_value = None
        with patch.object(scanner.session, "get", return_value=response) as get:
            resolution = scanner.check_market_resolution("0xabc")

        self.assertEqual(resolution["winning_side"], "NO")
        self.assertTrue(resolution["source"].endswith("/markets/0xabc"))
        self.assertGreater(resolution["checked_at"], 0)
        self.assertIn("\"closed\"", resolution["raw"])
        self.assertEqual(get.call_args.kwargs.get("timeout"), 10)

    def test_unresolved_market_reports_nothing(self):
        scanner = MarketScanner(BotConfig())
        response = Mock()
        response.status_code = 200
        response.json.return_value = {"closed": False, "tokens": []}
        response.raise_for_status.return_value = None
        with patch.object(scanner.session, "get", return_value=response):
            self.assertIsNone(scanner.check_market_resolution("0xabc"))


if __name__ == "__main__":
    unittest.main()
