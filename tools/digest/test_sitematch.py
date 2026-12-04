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

from sitematch import match_line  # noqa: E402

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


if __name__ == "__main__":
    unittest.main()
