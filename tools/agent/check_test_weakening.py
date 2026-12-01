#!/usr/bin/env python3
"""Test-weakening guard: flag test changes that could make a check pass without the code being right.

Anthropic's Rust-migration write-up found 100+ assertions quietly weakened while tests were ported, so a green suite
meant less than it looked. This script lists, for a change, every place where the suite got weaker:
  - assertions removed or rewritten (an Assert line deleted that doesn't reappear unchanged elsewhere in the file)
  - [Ignore] added, Assert.Inconclusive added
  - test methods / data rows removed, test files deleted
  - snapshot files changed or deleted (informational: an intended output change updates them too)
A finding is not a verdict. A reviewer decides whether each one is intended; the PR description should say why.

Usage:
  python -I tools/agent/check_test_weakening.py --base develop            # base vs the working tree
  python -I tools/agent/check_test_weakening.py --base origin/develop --head HEAD --ci
Exit codes: 0 no findings (or --ci), 1 findings (without --ci), 2 error.
"""
import argparse
import os
import re
import subprocess
import sys

TESTS = "ValorantAppTests"
SNAPSHOTS = TESTS + "/Snapshots"
ASSERT = re.compile(r"\b(Assert|CollectionAssert|StringAssert)\.\w+|\.Verify\(|\.Should\(")
IGNORE = re.compile(r"\[\s*Ignore\b")
INCONCLUSIVE = re.compile(r"\bAssert\.Inconclusive\(")
TEST_ATTR = re.compile(r"\[\s*(TestMethod|DataTestMethod|DataRow)\b")
HUNK = re.compile(r"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")
TICK = chr(96)


def git(*args):
    r = subprocess.run(["git", *args], capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        print(f"git {' '.join(args)} failed: {r.stderr.strip()}", file=sys.stderr)
        sys.exit(2)
    return r.stdout


def norm(line):
    return re.sub(r"\s+", "", line)


def scan(base, head):
    rng = [base] if head == "WORKTREE" else [f"{base}...{head}"]
    findings, snapshots = [], []
    for status_line in git("diff", "--name-status", "--no-renames", *rng, "--", TESTS).splitlines():
        status, path = status_line.split("\t", 1)
        if path.startswith(SNAPSHOTS):
            snapshots.append(f"{status} {path}")
        elif status == "D" and path.endswith(".cs"):
            findings.append((path, 0, "test file deleted", ""))
    diff = git("diff", "-U0", "--no-color", "--no-renames", *rng, "--", f"{TESTS}/*.cs")
    files, path, o, n = {}, None, 0, 0
    for line in diff.splitlines():
        if line.startswith("--- "):
            path = line[6:] if line.startswith("--- a/") else None
            continue
        if line.startswith("+++ "):
            path = line[6:] if line.startswith("+++ b/") else path
            continue
        m = HUNK.match(line)
        if m:
            o, n = int(m.group(1)), int(m.group(2))
            continue
        if path is None or line.startswith("\\"):
            continue
        f = files.setdefault(path, {"removed": [], "added": []})
        if line.startswith("-"):
            f["removed"].append((o, line[1:]))
            o += 1
        elif line.startswith("+"):
            f["added"].append((n, line[1:]))
            n += 1
    for path, f in files.items():
        added_norm = {norm(t) for _, t in f["added"]}
        removed_norm = {norm(t) for _, t in f["removed"]}
        for ln, text in f["removed"]:
            if ASSERT.search(text) and not text.lstrip().startswith("//") and norm(text) not in added_norm:
                findings.append((path, ln, "assertion removed or rewritten (old line)", text.strip()))
        rm_tests = sum(1 for _, t in f["removed"] if TEST_ATTR.search(t))
        add_tests = sum(1 for _, t in f["added"] if TEST_ATTR.search(t))
        if rm_tests > add_tests:
            findings.append((path, 0, f"{rm_tests - add_tests} test method(s)/data row(s) net removed", ""))
        for ln, text in f["added"]:
            if norm(text) in removed_norm:
                continue
            if IGNORE.search(text):
                findings.append((path, ln, "[Ignore] added", text.strip()))
            elif INCONCLUSIVE.search(text):
                findings.append((path, ln, "Assert.Inconclusive added", text.strip()))
    return findings, snapshots


def report(findings, snapshots, base, head):
    out = [f"### Test-weakening guard ({base} -> {head})", ""]
    if not findings:
        out.append("No removed assertions, new [Ignore]s or deleted tests.")
    else:
        out += [f"**{len(findings)} finding(s).** Each must be intended; say why in the PR description.", "",
                "| File | Line | Finding | Code |", "| --- | ---: | --- | --- |"]
        for p, ln, kind, code in findings:
            code = code.replace("|", "\\|")[:120]
            shown = TICK + code + TICK if code else ""
            out.append(f"| {p} | {ln or ''} | {kind} | {shown} |")
    if snapshots:
        out += ["", f"Snapshot files changed ({len(snapshots)}), check they match an intended output change:", ""]
        out += [f"- {s}" for s in snapshots[:50]]
    return "\n".join(out)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--base", required=True, help="git ref to compare against (e.g. develop)")
    ap.add_argument("--head", default="WORKTREE", help="git ref, or WORKTREE (default) for the current files")
    ap.add_argument("--ci", action="store_true", help="always exit 0, write the GitHub step summary and annotations")
    a = ap.parse_args()
    findings, snapshots = scan(a.base, a.head)
    text = report(findings, snapshots, a.base, a.head)
    print(text)
    if a.ci:
        for p, ln, kind, _ in findings:
            print(f"::warning file={p},line={ln or 1}::Test-weakening guard: {kind}")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as fh:
                fh.write(text + "\n")
        return 0
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
