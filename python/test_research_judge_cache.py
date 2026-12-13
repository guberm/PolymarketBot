"""Unittest coverage for the research judge cache and its resolution rule.

The judge is asked up to 49 times about one market in a day, paying an LLM call
for the same headlines, so a verdict answers for six hours. The "already
happened" rule only settles markets that resolve within a week: a ranking from
October says nothing about December 31.
"""
import tempfile
import unittest
from pathlib import Path

from research_judge import (NewsItem, ResearchVerdict, build_judge_prompt, days_to_resolution,
                            get_cached_verdict, store_verdict)


class ResolutionRuleTests(unittest.TestCase):
    def test_far_market_keeps_the_outcome_in_the_future(self):
        prompt = build_judge_prompt(
            "Will Google have the best AI model at the end of December 2026?", "NO", 0.115, 0.34,
            [NewsItem("Google leads AI race for best model in October", "Seeking Alpha", "Mon, 02 Nov 2026")],
            days_to_resolution=48.0)
        self.assertIn("still in the future", prompt)
        self.assertIn("stale evidence", prompt)
        self.assertNotIn("already happened or the market is clearly stale", prompt)

    def test_near_market_keeps_the_already_happened_rule(self):
        prompt = build_judge_prompt(
            "AI bubble burst in 2026?", "NO", 0.51, 0.62,
            [NewsItem("Has the AI Bubble Already Burst?", "WSJ", "Fri, 11 Dec 2026")],
            days_to_resolution=2.0)
        self.assertIn("already happened", prompt)
        self.assertNotIn("still in the future", prompt)

    def test_unknown_end_date_uses_the_near_rule(self):
        prompt = build_judge_prompt("Who wins?", "NO", 0.4, 0.3, [NewsItem("x", "y", "z")])
        self.assertIn("already happened", prompt)

    def test_days_to_resolution_reads_an_end_date(self):
        far = days_to_resolution("2027-01-31T00:00:00Z", now=1766000000.0)
        self.assertIsNotNone(far)
        self.assertGreater(far, 30)
        self.assertIsNone(days_to_resolution("", now=1766000000.0))
        self.assertIsNone(days_to_resolution("not a date", now=1766000000.0))


class VerdictCacheTests(unittest.TestCase):
    def test_cache_answers_for_six_hours(self):
        with tempfile.TemporaryDirectory() as raw:
            store_verdict(raw, "m|NO",
                          ResearchVerdict("DENY", 0.82, "already happened", 7), 1700000000.0)
            hit = get_cached_verdict(raw, "m|NO", 1700000000.0 + 5 * 3600)
            self.assertIsNotNone(hit)
            self.assertEqual(hit.verdict, "DENY")
            self.assertEqual(hit.news_count, 7)
            self.assertIsNone(get_cached_verdict(raw, "m|NO", 1700000000.0 + 7 * 3600))
            self.assertIsNone(get_cached_verdict(raw, "m|YES", 1700000000.0))

    def test_a_newer_verdict_replaces_the_older_one(self):
        with tempfile.TemporaryDirectory() as raw:
            store_verdict(raw, "m|NO", ResearchVerdict("DENY", 0.9, "resolved", 3), 1700000000.0)
            store_verdict(raw, "m|NO", ResearchVerdict("CONFIRM", 0.6, "supports", 4), 1700003600.0)
            hit = get_cached_verdict(raw, "m|NO", 1700003600.0)
            self.assertEqual(hit.verdict, "CONFIRM")

    def test_cache_survives_a_restart(self):
        with tempfile.TemporaryDirectory() as raw:
            store_verdict(raw, "m|NO", ResearchVerdict("DENY", 0.9, "resolved YES", 3), 1700000000.0)
            self.assertTrue((Path(raw) / "research-verdicts.json").exists())
            hit = get_cached_verdict(raw, "m|NO", 1700000100.0)
            self.assertEqual(hit.verdict, "DENY")
            self.assertEqual(hit.reason, "resolved YES")


if __name__ == "__main__":
    unittest.main()
