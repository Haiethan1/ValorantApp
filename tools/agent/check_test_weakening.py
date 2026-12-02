#!/usr/bin/env python3
"""Test-weakening guard: flag test changes that could make a check pass without the code being right.

Anthropic's Rust-migration write-up found 100+ assertions quietly weakened while tests were ported, so a green suite
meant less than it looked. This script lists, for a change, every place where the suite got weaker:
  - assertions removed or rewritten (not re-added unchanged anywhere in the change, so moves and renames are fine)
  - [Ignore] / Assert.Inconclusive added (including combined lists like [TestMethod, Ignore])
  - test methods / data rows net removed, test files deleted
  - snapshot files re-approved (modified) or deleted
A finding is not a verdict. A reviewer decides whether each one is intended; the PR description should say why.
It is a text heuristic: it can't see a weakened fixture, a widened tolerance in a helper, or a multi-line assertion
whose continuation lines changed.

Usage:
  python -I tools/agent/check_test_weakening.py --base develop            # merge-base(develop, HEAD) vs working tree
  python -I tools/agent/check_test_weakening.py --base origin/develop --head HEAD --ci
  python -I tools/agent/check_test_weakening.py --base develop --json     # machine-readable (verify.py)
Exit codes: 0 no findings (or --ci), 1 findings, 2 error.
"""
import argparse
import collections
import json
import os
import re
import subprocess
import sys

TESTS = "ValorantAppTests"
SNAPSHOTS = TESTS + "/Snapshots/"
ASSERT = re.compile(r"\b(Assert|CollectionAssert|StringAssert)\.\w+|\.Verify\(|\.Should\(")
# Attribute names may follow "[" or "," or start a continuation line of a multi-line attribute list.
IGNORE = re.compile(r"(?:^|[\[,])\s*(?:[\w.:]+\.)?Ignore(?:Attribute)?\s*(?:[\](,]|$)")
INCONCLUSIVE = re.compile(r"\bAssert\.Inconclusive\(")
TEST_ATTR = re.compile(r"(?:^|[\[,])\s*(?:[\w.:]+\.)?(?:TestMethod|DataTestMethod|DataRow)(?:Attribute)?\s*(?=[\](,]|$)")
HUNK = re.compile(r"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")
TICK = chr(96)


class GitError(Exception):
    pass


def git(root, *args):
    r = subprocess.run(["git", "-c", "core.quotePath=false", *args], cwd=root, capture_output=True, text=True,
                       encoding="utf-8", errors="replace")
    if r.returncode != 0:
        raise GitError(f"git {' '.join(args)}: {r.stderr.strip()}")
    return r.stdout


def find_root(repo):
    for start in ([repo] if repo else [os.getcwd(), os.path.dirname(os.path.abspath(__file__))]):
        try:
            return git(start, "rev-parse", "--show-toplevel").strip()
        except (GitError, OSError):
            continue
    raise GitError("not inside a git repository")


def norm(line):
    return re.sub(r"\s+", "", line)


def is_comment(line):
    s = line.lstrip()
    return s.startswith("//") or s.startswith("/*") or s.startswith("*")


def parse_diff(diff):
    """{path: {"removed": [(old_line, text)], "added": [(new_line, text)]}}. Hunk line counts decide what is content,
    so a content line that starts with '--- ' or '+++ ' can never be read as a file header."""
    files = {}
    old = new = None
    o = n = o_left = n_left = 0
    for line in diff.split("\n"):
        if o_left > 0 or n_left > 0:
            if line.startswith("\\"):
                continue
            tag, text = line[:1], line[1:].rstrip("\r")
            f = files.setdefault(new or old, {"removed": [], "added": []})
            if tag == "-":
                f["removed"].append((o, text))
                o, o_left = o + 1, o_left - 1
            elif tag == "+":
                f["added"].append((n, text))
                n, n_left = n + 1, n_left - 1
            else:
                o, n, o_left, n_left = o + 1, n + 1, o_left - 1, n_left - 1
            continue
        if line.startswith("diff --git "):
            old = new = None
        elif line.startswith("--- "):
            old = line[6:].rstrip("\r\t") if line.startswith("--- a/") else None
        elif line.startswith("+++ "):
            new = line[6:].rstrip("\r\t") if line.startswith("+++ b/") else None
        else:
            m = HUNK.match(line)
            if m:
                o, n = int(m.group(1)), int(m.group(3))
                o_left = int(m.group(2)) if m.group(2) is not None else 1
                n_left = int(m.group(4)) if m.group(4) is not None else 1
    return files


def scan(root, base, head="WORKTREE"):
    if head == "WORKTREE":
        rng = [git(root, "merge-base", base, "HEAD").strip()]
    else:
        rng = [f"{base}...{head}"]
    common = ["--no-color", "--no-ext-diff", "-M", "--src-prefix=a/", "--dst-prefix=b/"]
    findings, snapshots_added, deleted = [], [], set()
    for status_line in git(root, "diff", "--name-status", *common, *rng, "--", TESTS).splitlines():
        parts = status_line.split("\t")
        status, old, new = parts[0], parts[1], parts[-1]
        if old.startswith(SNAPSHOTS) or new.startswith(SNAPSHOTS):
            if status == "A":
                snapshots_added.append(new)
            elif status == "D":
                findings.append({"file": old, "line": 0, "kind": "snapshot deleted", "code": ""})
            elif status.startswith("R") and not new.startswith(SNAPSHOTS):
                findings.append({"file": old, "line": 0, "kind": "snapshot moved out of Snapshots/ (deleted)", "code": ""})
            elif status.startswith("M") or (status.startswith("R") and status != "R100"):
                findings.append({"file": new, "line": 0, "kind": "snapshot re-approved (changed)", "code": ""})
        elif status == "D" and old.endswith(".cs"):
            deleted.add(old)
    files = {p: f for p, f in parse_diff(git(root, "diff", "-U0", *common, *rng, "--", TESTS)).items()
             if p.endswith(".cs")}
    if head == "WORKTREE":  # files an agent hasn't staged yet (new files, plain mv targets) count as added lines
        for p in git(root, "ls-files", "--others", "--exclude-standard", "--", TESTS).splitlines():
            if p.startswith(SNAPSHOTS):
                snapshots_added.append(p)
            elif p.endswith(".cs"):
                try:
                    with open(os.path.join(root, p), encoding="utf-8", errors="replace") as fh:
                        lines = fh.read().splitlines()
                except OSError:
                    continue
                files.setdefault(p, {"removed": [], "added": []})["added"] += [(i + 1, t) for i, t in enumerate(lines)]
                deleted.discard(p)  # deleted from the index but recreated: treat as modified

    def live(t, rx):
        return rx.search(t) and not is_comment(t)

    # Match across the whole change with counts, so moved/renamed assertions and tests cancel out.
    added_asserts = collections.Counter(norm(t) for f in files.values() for _, t in f["added"] if live(t, ASSERT))
    removed_skips = collections.Counter(norm(t) for f in files.values() for _, t in f["removed"]
                                        if live(t, IGNORE) or live(t, INCONCLUSIVE))
    rm_tests, add_tests = collections.Counter(), 0
    lost_in_deleted = collections.Counter()
    for p, f in sorted(files.items()):
        for ln, t in f["removed"]:
            if live(t, ASSERT):
                k = norm(t)
                if added_asserts[k] > 0:
                    added_asserts[k] -= 1
                elif p in deleted:
                    lost_in_deleted[p] += 1
                else:
                    findings.append({"file": p, "line": ln, "kind": "assertion removed or rewritten (old line)",
                                     "code": t.strip()})
            if not is_comment(t):
                rm_tests[p] += len(TEST_ATTR.findall(t))
        for ln, t in f["added"]:
            if not is_comment(t):
                add_tests += len(TEST_ATTR.findall(t))
            if live(t, IGNORE) or live(t, INCONCLUSIVE):
                k = norm(t)
                if removed_skips[k] > 0:
                    removed_skips[k] -= 1
                else:
                    kind = "[Ignore] added" if IGNORE.search(t) else "Assert.Inconclusive added"
                    findings.append({"file": p, "line": ln, "kind": kind, "code": t.strip()})
    for p in sorted(deleted):
        if lost_in_deleted[p]:
            findings.append({"file": p, "line": 0, "code": "",
                             "kind": f"test file deleted ({lost_in_deleted[p]} assertions not re-added elsewhere)"})
    net = sum(rm_tests.values()) - add_tests
    if net > 0:
        where = ", ".join(p for p, c in rm_tests.items() if c)
        findings.append({"file": where, "line": 0, "kind": f"{net} test method(s)/data row(s) net removed", "code": ""})
    return findings, snapshots_added


def report(findings, snapshots_added, base, head):
    out = [f"### Test-weakening guard ({base} -> {head})", ""]
    if not findings:
        out.append("No removed assertions, new [Ignore]s, deleted tests or re-approved snapshots.")
    else:
        out += [f"**{len(findings)} finding(s).** Each must be intended; say why in the PR description.", "",
                "| File | Line | Finding | Code |", "| --- | ---: | --- | --- |"]
        for f in findings:
            code = f["code"].replace("|", "\\|")[:120]
            shown = TICK + code + TICK if code else ""
            out.append(f"| {f['file']} | {f['line'] or ''} | {f['kind']} | {shown} |")
    if snapshots_added:
        out += ["", f"New snapshot files ({len(snapshots_added)}, informational):", ""]
        out += [f"- {s}" for s in snapshots_added[:50]]
    return "\n".join(out)


def main():
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--base", required=True, help="git ref to compare against (e.g. develop)")
    ap.add_argument("--head", default="WORKTREE", help="git ref, or WORKTREE (default) for the current files")
    ap.add_argument("--repo", help="repository root (default: the repo containing the current directory)")
    ap.add_argument("--ci", action="store_true", help="always exit 0, write the GitHub step summary and annotations")
    ap.add_argument("--json", action="store_true", help="print findings as JSON")
    a = ap.parse_args()
    try:
        root = find_root(a.repo)
        findings, added = scan(root, a.base, a.head)
    except GitError as e:
        print(f"test-weakening guard: {e}", file=sys.stderr)
        return 2
    if a.json:
        print(json.dumps({"findings": findings, "snapshots_added": added}))
        return 1 if findings else 0
    text = report(findings, added, a.base, a.head)
    print(text)
    if a.ci:
        for f in findings:
            print(f"::warning file={f['file']},line={f['line'] or 1}::Test-weakening guard: {f['kind']}")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as fh:
                fh.write(text + "\n")
        return 0
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
