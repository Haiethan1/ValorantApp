#!/usr/bin/env python3
"""Tests for tools/digest/privacy.py (find_leaks).

Python 3.9+ compatible, stdlib only.
"""

import json
import sys
import tempfile
import unittest
from pathlib import Path
from typing import Any, Callable, Dict, List

DIGEST_DIR = Path(__file__).resolve().parent
FIXTURES_DIR = DIGEST_DIR / "fixtures"
for _p in (str(DIGEST_DIR), str(FIXTURES_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

from make_fake_db import build as build_fake_db  # noqa: E402


def _load_identities() -> Dict[str, List[str]]:
    path = FIXTURES_DIR / "fake_identities.json"
    with path.open("r", encoding="utf-8") as fh:
        return json.load(fh)


class TestPrivacy(unittest.TestCase):
    _tmpdir: tempfile.TemporaryDirectory
    db_path: str
    identities: Dict[str, List[str]]

    @classmethod
    def setUpClass(cls) -> None:
        cls._tmpdir = tempfile.TemporaryDirectory()
        cls.db_path = str(Path(cls._tmpdir.name) / "fake_test.db")
        build_fake_db(cls.db_path)
        cls.identities = _load_identities()

    @classmethod
    def tearDownClass(cls) -> None:
        cls._tmpdir.cleanup()

    def _get_find_leaks(self) -> Callable[[str, str], List[str]]:
        try:
            import privacy  # type: ignore[import-not-found]
        except ImportError as exc:
            self.fail(
                f"tools/digest/privacy.py is missing or could not be imported: {exc}"
            )
        fn: Any = getattr(privacy, "find_leaks", None)
        if not callable(fn):
            self.fail("tools/digest/privacy.py must define find_leaks(text, db_path)")
        return fn

    def _assert_leaks_detected(self, text: str, secret: str) -> None:
        find_leaks = self._get_find_leaks()
        reasons = find_leaks(text, self.db_path)
        self.assertIsInstance(reasons, list)
        self.assertTrue(len(reasons) > 0, f"Expected leak detection for secret type in: {text!r}")
        for reason in reasons:
            self.assertIsInstance(reason, str)
            self.assertNotIn(
                secret.lower(),
                reason.lower(),
                "Reason string must never contain the leaked value itself",
            )

    def test_clean_digest_text_is_safe(self) -> None:
        find_leaks = self._get_find_leaks()
        clean_text = (
            "<!-- prod-digest v1 -->\n"
            "Window: 2026-11-30T15:00:00Z .. 2026-12-01T17:00:00Z\n"
            "Ticks: 142 (median gap 0.52m, max gap 25.4m)\n"
            "Log sites: 506fb6ce (INF x12), 9a8281d0 (WRN x1), other: 3\n"
            "Matches stored: 3\n"
            "Content gaps: agent=FakeAgentX, map=FakeMapX\n"
        )
        self.assertEqual(find_leaks(clean_text, self.db_path), [])

    def test_leaked_usernames(self) -> None:
        for username in self.identities["usernames"]:
            with self.subTest(username=username):
                self._assert_leaks_detected(
                    f"when updating user {username} in poll loop",
                    username,
                )

    def test_leaked_tags(self) -> None:
        for tag in self.identities["tags"]:
            with self.subTest(tag=tag):
                self._assert_leaks_detected(
                    f"account lookup failed for player#{tag}",
                    tag,
                )

    def test_leaked_puuids_any_case(self) -> None:
        for puuid in self.identities["puuids"]:
            for variant_name, variant in (
                ("lower", puuid.lower()),
                ("upper", puuid.upper()),
                ("mixed", puuid[:8].upper() + puuid[8:].lower()),
            ):
                with self.subTest(puuid=puuid, case=variant_name):
                    self._assert_leaks_detected(
                        f"GET /valorant/v1/by-puuid/{variant}",
                        variant,
                    )

    def test_leaked_url_encoded_username(self) -> None:
        encoded = "Fake%20Player"
        text = f"https://api.henrikdev.xyz/valorant/v1/account/{encoded}/0000"
        find_leaks = self._get_find_leaks()
        reasons = find_leaks(text, self.db_path)
        self.assertTrue(len(reasons) > 0, "Expected leak detection for URL-encoded username")
        for reason in reasons:
            self.assertNotIn("fake player", reason.lower())
            self.assertNotIn("fake%20player", reason.lower())

    def test_leaked_snowflakes(self) -> None:
        samples = list(self.identities["discord_snowflakes"]) + [
            "12345678901234567",
            "12345678901234567890",
        ]
        for snowflake in samples:
            with self.subTest(snowflake=snowflake):
                self._assert_leaks_detected(
                    f"Could not find channel {snowflake}",
                    snowflake,
                )

    def test_leaked_hex_run_32_plus(self) -> None:
        for hex_run in (
            "abcdef0123456789abcdef0123456789",
            "0123456789abcdef0123456789abcdef01234567",
        ):
            with self.subTest(length=len(hex_run)):
                self._assert_leaks_detected(
                    f"unexpected id {hex_run} in response",
                    hex_run,
                )

    def test_leaked_tokens(self) -> None:
        for token in self.identities["tokens"]:
            with self.subTest(token=token):
                self._assert_leaks_detected(
                    f"Authorization: Bot {token}",
                    token,
                )


if __name__ == "__main__":
    unittest.main()
