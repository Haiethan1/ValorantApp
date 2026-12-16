#!/usr/bin/env python3
"""Tests for post.py. No network, no journalctl."""

import io
import json
import os
import tempfile
import unittest
from contextlib import redirect_stderr
from pathlib import Path
from unittest import mock

import digest
import post


class PostTests(unittest.TestCase):
    def run_post(self, digest_code, urlopen):
        def fake_digest(args):
            if isinstance(digest_code, Exception):
                raise digest_code
            if digest_code == 0:
                Path(args[args.index("--out") + 1]).write_text("REPORT", encoding="utf-8")
            return digest_code

        with tempfile.TemporaryDirectory() as tmp:
            token = Path(tmp) / "token"
            token.write_text("secret-token\n", encoding="utf-8")
            with mock.patch.object(post, "read_journal", return_value=False), \
                    mock.patch.object(digest, "main", side_effect=fake_digest), \
                    mock.patch("urllib.request.urlopen", urlopen):
                return post.main(["--app-dir", tmp, "--repo", "o/r", "--issue", "7", "--token-file", str(token)])

    def test_posts_report_or_fixed_failure_line(self):
        for code, expected in ((0, "REPORT"), (3, "privacy check"), (1, "crashed")):
            urlopen = mock.MagicMock()
            self.assertEqual(self.run_post(code, urlopen), 0)
            request = urlopen.call_args[0][0]
            self.assertEqual(request.full_url, "https://api.github.com/repos/o/r/issues/7/comments")
            self.assertEqual(request.get_header("Authorization"), "Bearer secret-token")
            self.assertIn(expected, json.loads(request.data)["body"])

    def test_digest_raising_still_posts_the_failure_line(self):
        urlopen = mock.MagicMock()
        self.assertEqual(self.run_post(PermissionError(), urlopen), 0)
        self.assertIn("crashed", json.loads(urlopen.call_args[0][0].data)["body"])

    def test_failed_post_exits_1_without_echoing_the_token(self):
        err = io.StringIO()
        with redirect_stderr(err):
            code = self.run_post(0, mock.MagicMock(side_effect=ValueError("Bearer secret-token")))
        self.assertEqual(code, 1)
        self.assertNotIn("secret-token", err.getvalue())

    def test_journal_without_access_counts_as_not_provided(self):
        result = mock.Mock(returncode=0, stdout="", stderr="Hint: You are currently not seeing messages from other users")
        with mock.patch("subprocess.run", return_value=result):
            self.assertFalse(post.read_journal(Path("unused")))

    def test_pod_failure_body_points_to_kubectl_logs(self):
        urlopen = mock.MagicMock()
        with mock.patch.dict(os.environ, {"KUBERNETES_SERVICE_HOST": "10.43.0.1"}):
            self.assertEqual(self.run_post(1, urlopen), 0)
        body = json.loads(urlopen.call_args[0][0].data)["body"]
        self.assertIn("kubectl -n shamebot logs job/<name>", body)
        self.assertNotIn("Pi", body)


class MessageColumnTests(unittest.TestCase):
    def test_pattern_is_one_table_safe_line(self):
        site = {"level": "ERR", "template": "bad | `x`\n{*}"}
        messages = digest.load_messages([site])
        self.assertEqual(list(messages.values()), ["bad \\| 'x' {*}"])
        row = {"count": 1, "last_seen_utc": "t"}
        table = digest._site_table([dict(row, id=next(iter(messages)), level="ERR")], messages)
        self.assertIn("bad", table[-1])


if __name__ == "__main__":
    unittest.main()
