#!/usr/bin/env python3
"""Build the prod digest and post it as a comment on the "Prod health" issue (run daily on the Pi).

A failed or privacy-blocked run posts a fixed line instead, so a broken digest is visible. Python 3.9, stdlib only.
"""

import argparse
import json
import os
import subprocess
import sys
import tempfile
import urllib.request
from pathlib import Path
from typing import List, Optional

import digest

MAX_COMMENT = 65000  # GitHub rejects comments over 65536 characters


def read_journal(path: Path) -> bool:
    """Save the last 24 h of the bot's journal. False if unreadable: "not provided" beats a false "0 crashes"."""
    try:
        r = subprocess.run(
            ["journalctl", "-u", "valorantapp", "--since", "24 hours ago", "--no-pager"],
            capture_output=True, text=True, errors="replace", timeout=120,
        )
    except (OSError, subprocess.TimeoutExpired):
        return False
    # Without journal access, journalctl still exits 0 and only warns on stderr.
    if r.returncode != 0 or "permissions" in r.stderr or "not seeing messages" in r.stderr:
        return False
    path.write_text(r.stdout, encoding="utf-8")
    return True


def _failure_log_hint() -> str:
    if os.environ.get("KUBERNETES_SERVICE_HOST"):
        return "kubectl -n shamebot logs job/<name>"
    return "journalctl -u valdigest on the Pi"


def build_body(app_dir: str) -> str:
    with tempfile.TemporaryDirectory() as tmp:
        out, journal = Path(tmp) / "digest.md", Path(tmp) / "journal.txt"
        args = ["--app-dir", app_dir, "--out", str(out)]
        if read_journal(journal):
            args += ["--journal", str(journal)]
        try:
            code = digest.main(args)
        except Exception:  # e.g. drive not mounted: digest can't even write its error file
            code = 1
        if code == 0:
            return out.read_text(encoding="utf-8")[:MAX_COMMENT]
    reason = "privacy check blocked it" if code == 3 else f"it crashed, see {_failure_log_hint()}"
    return f"{digest.MARKER_LINE}\n\n**No digest today:** {reason}.\n"


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Post the prod digest to a GitHub issue.")
    parser.add_argument("--app-dir", required=True)
    parser.add_argument("--repo", help="owner/name")
    parser.add_argument("--issue", type=int)
    parser.add_argument("--token-file", help="File holding a token with Issues read/write on the repo.")
    parser.add_argument("--dry-run", action="store_true", help="Print the comment instead of posting it.")
    args = parser.parse_args(argv)
    if not args.dry_run and not (args.repo and args.issue and args.token_file):
        parser.error("--repo, --issue and --token-file are required unless --dry-run")

    body = build_body(args.app_dir)
    if args.dry_run:
        sys.stdout.write(body)
        return 0
    try:
        token = Path(args.token_file).read_text(encoding="utf-8").strip()
        request = urllib.request.Request(
            f"https://api.github.com/repos/{args.repo}/issues/{args.issue}/comments",
            data=json.dumps({"body": body}).encode("utf-8"),
            headers={
                "Authorization": f"Bearer {token}",
                "Accept": "application/vnd.github+json",
                "User-Agent": "prod-digest",
            },
        )
        with urllib.request.urlopen(request, timeout=60):
            pass
    except Exception as exc:  # only the type and HTTP status: a message could echo the token header
        print(f"post failed: {type(exc).__name__} {getattr(exc, 'code', '')}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
