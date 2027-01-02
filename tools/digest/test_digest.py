#!/usr/bin/env python3
"""Unit tests for tools/digest/digest.py (Python 3.9+ compatible, stdlib only)."""

import datetime
import io
import json
import os
import re
import sqlite3
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

DIGEST_DIR = Path(__file__).resolve().parent
if str(DIGEST_DIR) not in sys.path:
    sys.path.insert(0, str(DIGEST_DIR))

import digest  # noqa: E402


def _extract_json_block(markdown: str) -> dict:
    m = re.search(r"```json\s*\n(.*?)\n```", markdown, re.DOTALL)
    if not m:
        raise AssertionError("No JSON code block found in markdown output")
    return json.loads(m.group(1))


class TestDigestFixtures(unittest.TestCase):
    def test_fixtures_directory(self) -> None:
        fixtures_dir = DIGEST_DIR / "fixtures"
        logs_path = fixtures_dir / "logs.txt"
        if not logs_path.exists():
            self.skipTest("tools/digest/fixtures/logs.txt is not present")

        # Determine window end just after the latest timestamp in fixtures/logs.txt.
        latest_utc = None
        for line in logs_path.read_text(encoding="utf-8").splitlines():
            m = digest.SERILOG_LINE_RE.match(line)
            if m:
                dt = digest.parse_iso8601_utc(f"{m.group(1)}{m.group(2)}")
                if latest_utc is None or dt > latest_utc:
                    latest_utc = dt
        self.assertIsNotNone(latest_utc)
        now_iso = digest.format_utc(latest_utc + datetime.timedelta(seconds=1))

        with tempfile.TemporaryDirectory() as tmp:
            out_path = Path(tmp) / "out.md"
            argv = [
                "--app-dir",
                str(fixtures_dir),
                "--now",
                now_iso,
                "--hours",
                "24",
                "--out",
                str(out_path),
            ]
            db_env = os.environ.get("DIGEST_TEST_DB")
            if db_env:
                argv.extend(["--db", db_env])

            fake_privacy = SimpleNamespace(find_leaks=lambda text, db_path: [])
            with mock.patch.object(digest, "privacy", fake_privacy):
                rc = digest.main(argv)

            self.assertEqual(rc, 0)
            md = out_path.read_text(encoding="utf-8")
            self.assertTrue(md.startswith("<!-- prod-digest v1 -->\n"))
            data = _extract_json_block(md)
            self.assertGreater(data["ticks"]["count"], 0)
            self.assertGreaterEqual(data["log_sites"]["other_count"], 3)
            self.assertTrue(data["daily_report"]["ran"])
            self.assertEqual(data["crashes"], {"provided": True, "unhandled_exceptions": 0, "scheduled_restarts": 0})
            self.assertIn("- **Unplanned restarts:** 0", md)

            if db_env:
                self.assertTrue(data["matches_stored"]["available"])
                self.assertTrue(data["content_gaps"]["available"])


class TestDigestUnit(unittest.TestCase):
    def test_crashes_from_logs(self) -> None:
        cases = {
            "crash": (["[INF] Starting ValorantApp", "[FTL] Unhandled exception, the process is exiting.\nSystem.Exception: boom\n  stack frame", "[INF] Starting ValorantApp"], 1, 1),
            "watchdog": (["[ERR] Poll watchdog: no poll tick finished in 10 minutes. Exiting.", "[INF] Starting ValorantApp"], 0, 1),
            "prior record": (["[INF] Polling", "[INF] Starting ValorantApp"], 0, 1),
            "clean shutdown": (["[INF] Starting ValorantApp", "[INF] Shutdown: all running work finished.", "[INF] Starting ValorantApp"], 0, 0),
            "first record": (["[INF] Starting ValorantApp", "[INF] ValorantApp version 1"], 0, 0),
            "shutdown reset": (["[INF] Shutdown: finished", "[INF] Starting ValorantApp", "[INF] Starting ValorantApp"], 0, 1),
            "exact matches": (["[ERR] Unhandled exception, the process is exiting.", "[FTL] Other Unhandled exception, the process is exiting.", "[INF] Starting ValorantApp extra"], 0, 0),
        }
        end = digest.parse_iso8601_utc("2026-12-03T12:00:00Z")
        for name, (lines, exceptions, restarts) in cases.items():
            with self.subTest(name=name), tempfile.TemporaryDirectory() as tmp:
                logs = "\n".join(f"2026-12-03 10:{i:02d}:00.000 +00:00 {line}" for i, line in enumerate(lines))
                (Path(tmp) / "logs.txt").write_text(logs + "\n", encoding="utf-8")
                _, data, _ = digest.build_digest(Path(tmp), end, 24)
                self.assertEqual(data["crashes"], {"provided": True, "unhandled_exceptions": exceptions, "scheduled_restarts": restarts})

    def test_crashes_without_records_in_window(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            (Path(tmp) / "logs.txt").write_text("2026-12-01 10:00:00.000 +00:00 [INF] Starting ValorantApp\n", encoding="utf-8")
            end = digest.parse_iso8601_utc("2026-12-03T12:00:00Z")
            _, data, _ = digest.build_digest(Path(tmp), end, 24)
            self.assertEqual(data["crashes"], {"provided": False, "unhandled_exceptions": None, "scheduled_restarts": None})

    def test_current_and_legacy_henrik_endpoints(self) -> None:
        endpoints = (
            "v2/account", "v3/by-puuid/mmr", "v2/by-puuid/mmr-history",
            "v4/by-puuid/matches", "v1/account", "v2/by-puuid/mmr",
            "v1/by-puuid/mmr-history", "v3/by-puuid/matches",
        )
        for endpoint in endpoints:
            with self.subTest(endpoint=endpoint):
                self.assertEqual(endpoint, digest.classify_endpoint(
                    f"https://api.henrikdev.xyz/valorant/{endpoint}/na/pc/example?size=1"))
                self.assertEqual("other", digest.classify_endpoint(
                    f"/valorant/{endpoint}-unexpected/na"))

    def _write_synthetic_logs(self, app_dir: Path) -> None:
        # Window will be [2026-12-02T12:00:00Z, 2026-12-03T12:00:00Z)
        # Logs use -05:00 offset: 2026-12-02 07:00:00 -05:00 == 2026-12-02T12:00:00Z
        rolled_log = "\n".join(
            [
                "2026-12-02 06:55:00.000 -05:00 [INF] Starting Send of scheduled messages.",
                "2026-12-02 07:05:00.123 -05:00 [INF] Starting Send of scheduled messages.",
                "2026-12-02 07:06:00.000 -05:00 [INF] Starting Send of scheduled messages.",
                "2026-12-02 07:07:00.000 -05:00 [ERR] Unmatched library line one",
            ]
        )
        main_log = "\n".join(
            [
                "2026-12-02 07:32:00.000 -05:00 [INF] Starting Send of scheduled messages.",
                "2026-12-03 06:00:00.000 -05:00 [INF] Starting SendDailyReport: 12/02/2026 - 12/03/2026 UTC",
                "2026-12-03 06:10:00.000 -05:00 [WRN] Unmatched library warning two",
                "  continuation line of unmatched warning",
                "2026-12-03 06:20:00.000 -05:00 [INF] Unmatched library info three",
                "2026-12-03 07:00:00.000 -05:00 [INF] Starting Send of scheduled messages.",
            ]
        )
        (app_dir / "logs_001.txt").write_text(rolled_log + "\n", encoding="utf-8")
        (app_dir / "logs.txt").write_text(main_log + "\n", encoding="utf-8")

        apilog = "\n".join(
            [
                "2026-12-02 08:00:00.100 -05:00 [INF] GET https://api.henrikdev.xyz/valorant/v3/by-puuid/matches/na/11111111-2222-3333-4444-555555555551?size=1 - 200 OK in 120.5ms. (4.2 KB)",
                "2026-12-02 08:01:00.200 -05:00 [WRN] GET https://api.henrikdev.xyz/valorant/v3/by-puuid/matches/na/11111111-2222-3333-4444-555555555551?size=1 - 429 TooManyRequests in 50.0ms. (120 B)",
                "StatusCode: 429, ReasonPhrase: 'Too Many Requests'",
                "2026-12-02 08:02:00.300 -05:00 [INF] GET https://api.henrikdev.xyz/valorant/v2/by-puuid/mmr/na/11111111-2222-3333-4444-555555555552 - 200 OK in 80.0ms. (1.1 KB)",
                "2026-12-02 08:03:00.400 -05:00 [WRN] GET https://api.henrikdev.xyz/valorant/v1/account/FakePlayerOne/TAG1 - 404 NotFound in 40.0ms. (80 B)",
                "2026-12-02 08:03:00.450 -05:00 [WRN] AccountQuery: HTTP 404 code 22: Account not found - v1/account/FakePlayerOne/TAG1",
                "2026-12-02 08:04:00.500 -05:00 [ERR] GET https://api.henrikdev.xyz/valorant/v1/by-puuid/mmr-history/na/11111111-2222-3333-4444-555555555553 failed to respond in 5000.0ms.",
            ]
        )
        (app_dir / "apilogs.txt").write_text(apilog + "\n", encoding="utf-8")

    def test_daily_report_ran_comes_from_the_database_when_no_log_says_so(self) -> None:
        # #307: the daily-report CronJob writes no log file.
        with tempfile.TemporaryDirectory() as tmp:
            db = Path(tmp) / "myDatabase.db"
            end = digest.parse_iso8601_utc("2026-12-03T12:00:00Z")
            start = end - datetime.timedelta(hours=24)
            self.assertFalse(digest.daily_report_succeeded_in_window(db, start, end))  # no database

            conn = sqlite3.connect(db)
            conn.execute("CREATE TABLE Matches (match_id TEXT, map TEXT, mode TEXT, game_start INTEGER, game_start_patched_utc TEXT)")
            conn.commit()
            self.assertFalse(digest.daily_report_succeeded_in_window(db, start, end))  # no table

            conn.execute("CREATE TABLE daily_report_status (id INTEGER PRIMARY KEY, last_success_unix INTEGER)")
            conn.execute("INSERT INTO daily_report_status VALUES (1, ?)", (int(start.timestamp()) - 1,))
            conn.commit()
            self.assertFalse(digest.daily_report_succeeded_in_window(db, start, end))  # yesterday's run

            conn.execute("UPDATE daily_report_status SET last_success_unix = ?", (int(end.timestamp()) - 3600,))
            conn.commit()
            conn.close()
            out_path = Path(tmp) / "out.md"
            fake_privacy = SimpleNamespace(find_leaks=lambda text, db_path: [])
            with mock.patch.object(digest, "privacy", fake_privacy):
                rc = digest.main(["--app-dir", tmp, "--now", "2026-12-03T12:00:00Z", "--hours", "24", "--out", str(out_path)])

            self.assertEqual(rc, 0)
            self.assertTrue(_extract_json_block(out_path.read_text(encoding="utf-8"))["daily_report"]["ran"])

    def test_end_to_end_synthetic_logs_and_journal(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            app_dir = Path(tmp)
            self._write_synthetic_logs(app_dir)
            journal_path = app_dir / "journal.txt"
            journal_path.write_text(
                "\n".join(
                    [
                        "Dec 03 05:00:00 pi dotnet[100]: Unhandled exception. System.InvalidOperationException: boom",
                        "Dec 03 05:00:00 pi dotnet[100]: [05:00:00 FTL] Unhandled exception, the process is exiting.",
                        "Dec 03 05:00:05 pi systemd[1]: valorantapp.service: Scheduled restart job, restart counter is at 1.",
                        "Dec 03 05:10:00 pi dotnet[200]: Unhandled exception. System.Exception: boom2",
                    ]
                )
                + "\n",
                encoding="utf-8",
            )
            out_path = app_dir / "digest.md"

            fake_privacy = SimpleNamespace(find_leaks=lambda text, db_path: [])
            with mock.patch.object(digest, "privacy", fake_privacy):
                rc = digest.main(
                    [
                        "--app-dir",
                        str(app_dir),
                        "--now",
                        "2026-12-03T12:00:00Z",
                        "--hours",
                        "24",
                        "--journal",
                        str(journal_path),
                        "--out",
                        str(out_path),
                    ]
                )

            self.assertEqual(rc, 0)
            md = out_path.read_text(encoding="utf-8")
            self.assertTrue(md.startswith("<!-- prod-digest v1 -->\n"))
            self.assertNotIn("FakePlayerOne", md)
            self.assertNotIn("11111111-2222-3333-4444-555555555551", md)
            self.assertNotIn("Unmatched library", md)

            data = _extract_json_block(md)
            self.assertEqual(data["ticks"]["count"], 3)
            self.assertEqual(data["ticks"]["median_gap_minutes"], 13.5)
            self.assertEqual(data["ticks"]["longest_gap_minutes"], 26.0)
            self.assertEqual(data["log_sites"]["other_count"], 3)
            self.assertTrue(data["daily_report"]["ran"])
            self.assertEqual(
                data["henrikdev"]["endpoints"],
                {
                    "v1/account": {"404": 1},
                    "v1/by-puuid/mmr-history": {"error": 1},
                    "v2/by-puuid/mmr": {"200": 1},
                    "v3/by-puuid/matches": {"200": 1, "429": 1},
                },
            )
            self.assertEqual(data["henrikdev"]["error_codes"], {"22": 1})
            self.assertEqual(
                data["crashes"],
                {
                    "provided": True,
                    "unhandled_exceptions": 2,
                    "scheduled_restarts": 1,
                },
            )

    def test_ongoing_hang_shows_minutes_since_last_tick(self) -> None:
        # Seen in prod: the poller stopped ticking while the process stayed up. Gaps between ticks can't show that.
        utc = datetime.timezone.utc
        start = datetime.datetime(2026, 11, 30, 0, 0, tzinfo=utc)
        end = start + datetime.timedelta(hours=24)
        sites = json.loads((digest.DIGEST_DIR / "log_sites.json").read_text(encoding="utf-8"))
        tick = "Starting Send of scheduled messages."
        records = [(start + datetime.timedelta(minutes=m), "INF", tick) for m in (1, 2, 3)]

        ticks = digest.analyze_logs(records, sites, window_start=start, window_end=end)["ticks"]
        self.assertEqual(ticks["longest_gap_minutes"], 1.0)
        self.assertEqual(ticks["minutes_since_last_tick"], 1437.0)

        new_line = "Poll tick finished in 1.2s: 15 players polled, 0 new matches, 0 failed."
        records.append((start + datetime.timedelta(minutes=5), "INF", new_line))
        ticks = digest.analyze_logs(records, sites, window_start=start, window_end=end)["ticks"]
        self.assertEqual(ticks["count"], 4)
        self.assertEqual(ticks["longest_gap_minutes"], 2.0)

        silent = digest.analyze_logs([], sites, window_start=start, window_end=end)["ticks"]
        self.assertEqual(silent["minutes_since_last_tick"], 1440.0)

    def test_content_gaps_compare_like_the_bot_does(self) -> None:
        known = {"teamdeathmatch", "spikerush"}
        modes = digest._bucket_unknown_strings(
            ["Team Deathmatch", "Spike Rush", "Gauntlet: Glitched"], known, ignore_spaces=True
        )
        self.assertEqual(modes, {"allowed": ["Gauntlet: Glitched"], "redacted_count": 0})

        # Maps are matched exactly (ignoring case) by the bot, so a spaced variant is still unknown.
        maps = digest._bucket_unknown_strings(["As cent"], {"ascent"})
        self.assertEqual(maps["allowed"], ["As cent"])

    def test_sqlite_matches_and_content_gaps(self) -> None:
        db_env = os.environ.get("DIGEST_TEST_DB")
        if db_env:
            db_path = Path(db_env)
            with tempfile.TemporaryDirectory() as tmp:
                app_dir = Path(tmp)
                out_path = app_dir / "digest.md"
                fake_privacy = SimpleNamespace(find_leaks=lambda text, db_p: [])
                with mock.patch.object(digest, "privacy", fake_privacy):
                    rc = digest.main(
                        [
                            "--app-dir",
                            str(app_dir),
                            "--now",
                            "2026-12-03T12:00:00Z",
                            "--hours",
                            "24",
                            "--db",
                            str(db_path),
                            "--out",
                            str(out_path),
                        ]
                    )
                self.assertEqual(rc, 0)
                data = _extract_json_block(out_path.read_text(encoding="utf-8"))
                self.assertTrue(data["matches_stored"]["available"])
                self.assertTrue(data["content_gaps"]["available"])
            return

        with tempfile.TemporaryDirectory() as tmp:
            app_dir = Path(tmp)
            db_path = app_dir / "myDatabase.db"
            conn = sqlite3.connect(str(db_path))
            conn.execute(
                """
                CREATE TABLE Matches (
                    match_index INTEGER PRIMARY KEY AUTOINCREMENT,
                    match_id TEXT UNIQUE NOT NULL,
                    map TEXT,
                    mode TEXT,
                    game_start INTEGER,
                    game_start_patched_utc TEXT
                )
                """
            )
            conn.execute(
                """
                CREATE TABLE MatchStats (
                    match_id TEXT NOT NULL,
                    map TEXT NOT NULL,
                    mode TEXT NOT NULL,
                    character TEXT NOT NULL
                )
                """
            )
            # In window: 2026-12-02T12:00:00Z .. 2026-12-03T12:00:00Z
            conn.execute(
                "INSERT INTO Matches (match_id, map, mode, game_start, game_start_patched_utc) VALUES (?, ?, ?, ?, ?)",
                ("m1", "Ascent", "Competitive", 1796220000, "2026-12-02 15:00:00"),
            )
            conn.execute(
                "INSERT INTO Matches (match_id, map, mode, game_start, game_start_patched_utc) VALUES (?, ?, ?, ?, ?)",
                ("m2", "NewMapX", "New Mode 2", 1796230000, "2026-12-03T01:00:00"),
            )
            # Outside window (before)
            conn.execute(
                "INSERT INTO Matches (match_id, map, mode, game_start, game_start_patched_utc) VALUES (?, ?, ?, ?, ?)",
                ("m0", "FutureOut", "Competitive", 1796100000, "2026-12-01 10:00:00"),
            )
            conn.execute(
                "INSERT INTO MatchStats (match_id, map, mode, character) VALUES (?, ?, ?, ?)",
                ("m1", "Ascent", "Competitive", "Jett"),
            )
            conn.execute(
                "INSERT INTO MatchStats (match_id, map, mode, character) VALUES (?, ?, ?, ?)",
                ("m2", "NewMapX", "New Mode 2", "NewAgent9"),
            )
            conn.execute(
                "INSERT INTO MatchStats (match_id, map, mode, character) VALUES (?, ?, ?, ?)",
                ("m2", "bad_map!@#", "Competitive", "TooLongAgentNameExceeding20Chars"),
            )
            conn.commit()
            conn.close()

            out_path = app_dir / "digest.md"
            fake_privacy = SimpleNamespace(find_leaks=lambda text, db_p: [])
            with mock.patch.object(digest, "privacy", fake_privacy):
                rc = digest.main(
                    [
                        "--app-dir",
                        str(app_dir),
                        "--now",
                        "2026-12-03T12:00:00Z",
                        "--hours",
                        "24",
                        "--out",
                        str(out_path),
                    ]
                )
            self.assertEqual(rc, 0)
            data = _extract_json_block(out_path.read_text(encoding="utf-8"))
            self.assertEqual(data["matches_stored"], {"available": True, "count": 2})
            self.assertEqual(
                data["content_gaps"]["agents"],
                {"allowed": ["NewAgent9"], "redacted_count": 1},
            )
            self.assertEqual(
                data["content_gaps"]["maps"],
                {"allowed": ["NewMapX"], "redacted_count": 1},
            )
            self.assertEqual(
                data["content_gaps"]["modes"],
                {"allowed": ["New Mode 2"], "redacted_count": 0},
            )

    def test_privacy_abort_exits_3_and_writes_nothing(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            app_dir = Path(tmp)
            self._write_synthetic_logs(app_dir)
            out_path = app_dir / "digest.md"

            fake_privacy = SimpleNamespace(
                find_leaks=lambda text, db_path: ["found_puuid", "found_name"]
            )
            stdout_buf = io.StringIO()
            stderr_buf = io.StringIO()
            with mock.patch.object(digest, "privacy", fake_privacy):
                with redirect_stdout(stdout_buf), redirect_stderr(stderr_buf):
                    rc = digest.main(
                        [
                            "--app-dir",
                            str(app_dir),
                            "--now",
                            "2026-12-03T12:00:00Z",
                            "--stdout",
                            "--out",
                            str(out_path),
                        ]
                    )

            self.assertEqual(rc, 3)
            self.assertEqual(stdout_buf.getvalue(), "")
            self.assertEqual(
                stderr_buf.getvalue().strip(),
                "digest aborted: privacy check failed (2 findings)",
            )
            self.assertFalse(out_path.exists())
            self.assertFalse((app_dir / "digest-latest.md").exists())

    def test_error_writes_digest_latest_with_type_only_and_exits_1(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            app_dir = Path(tmp)
            rc = digest.main(
                [
                    "--app-dir",
                    str(app_dir),
                    "--now",
                    "not-a-timestamp",
                ]
            )
            self.assertEqual(rc, 1)
            latest = (app_dir / "digest-latest.md").read_text(encoding="utf-8")
            self.assertEqual(latest, "ValueError\n")

    def test_error_on_readonly_app_dir_exits_1_without_traceback(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            app_dir = Path(tmp)
            with mock.patch.object(Path, "write_text", side_effect=PermissionError("read-only")):
                rc = digest.main(["--app-dir", str(app_dir), "--now", "not-a-timestamp"])
            self.assertEqual(rc, 1)


if __name__ == "__main__":
    unittest.main()
