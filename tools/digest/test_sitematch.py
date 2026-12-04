#!/usr/bin/env python3
"""Tests for sitematch.match_line against synthetic fixture logs."""

import json
import re
import sys
import unittest
from pathlib import Path
from typing import List, Tuple

DIGEST_DIR = Path(__file__).resolve().parent
if str(DIGEST_DIR) not in sys.path:
    sys.path.insert(0, str(DIGEST_DIR))

from sitematch import group_id, groups, match_line, match_site  # noqa: E402

SERILOG_LINE_RE = re.compile(
    r"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[([A-Z]{3})\] (.*)$"
)


def parse_serilog_records(text: str) -> List[Tuple[str, str]]:
    """Parse Serilog log text into (level, message) records."""
    records: List[Tuple[str, List[str]]] = []
    for line in text.splitlines():
        m = SERILOG_LINE_RE.match(line)
        if m:
            records.append((m.group(1), [m.group(2)]))
        elif records:
            records[-1][1].append(line)
    return [(lvl, "\n".join(lines)) for lvl, lines in records]


class TestSiteMatch(unittest.TestCase):
    def test_fixture_logs_match_rate(self) -> None:
        sites = json.loads((DIGEST_DIR / "log_sites.json").read_text(encoding="utf-8"))
        log_text = (DIGEST_DIR / "fixtures" / "logs.txt").read_text(encoding="utf-8")
        records = parse_serilog_records(log_text)
        self.assertGreater(len(records), 0)

        matched = 0
        unmatched: List[Tuple[str, str]] = []
        for level, message in records:
            site_id = match_line(message, sites, level=level)
            if site_id is not None:
                matched += 1
            else:
                unmatched.append((level, message))

        print(f"Unmatched records: {len(unmatched)} / {len(records)}")
        rate = matched / len(records)
        self.assertGreaterEqual(
            rate,
            0.90,
            f"Expected >= 90% match rate, got {rate:.2%} ({matched}/{len(records)})",
        )


class TestMatchRules(unittest.TestCase):
    SITES = [
        {"id": "a1", "level": "INF", "template": "Starting {*}", "literals": ["Starting "]},
        {"id": "a2", "level": "INF", "template": "Starting {*}", "literals": ["Starting "]},
        {"id": "b1", "level": "ERR", "template": "Starting job failed: {*}", "literals": ["Starting job failed: "]},
        {"id": "c1", "level": "ERR", "template": "{*}: {*} - {*}", "literals": [": ", " - "]},
        {"id": "d1", "level": "WRN", "template": "Error: {*} - when updating user {*}", "literals": ["Error: ", " - when updating user "]},
    ]

    def test_identical_templates_share_a_group(self) -> None:
        g = match_line("Starting SendDailyReport", self.SITES, level="INF")
        self.assertIsNotNone(g)
        self.assertEqual(groups(self.SITES)[g], ["a1", "a2"])

    def test_level_filters_candidates(self) -> None:
        # The longer ERR template would win on length, but the line is INF.
        site = match_site("Starting job failed: x", self.SITES, level="INF")
        self.assertEqual(site["id"], "a1")
        self.assertEqual(match_site("Starting job failed: x", self.SITES, level="ERR")["id"], "b1")

    def test_falls_back_to_any_level(self) -> None:
        self.assertEqual(match_site("Error: boom - when updating user X", self.SITES, level="ERR")["id"], "d1")

    def test_loose_template_never_matches(self) -> None:
        self.assertIsNone(match_line("anything: at all - really", self.SITES, level="ERR"))

    def test_group_ids_are_stable(self) -> None:
        self.assertEqual(group_id(self.SITES[0]), group_id(dict(self.SITES[1])))


if __name__ == "__main__":
    unittest.main()
