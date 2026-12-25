#!/usr/bin/env python3
"""One entry point for "is this change verified?", for agents and humans.

Tiers:
  quick  build + every test + digest check (~35 s). The Stop hook runs this.
  full   build + every test + digest check
         + test-weakening guard vs merge-base(--base, HEAD) + old-vs-new replay on the synthetic DB when app code changed.
Prints a markdown verdict block to paste into the PR description.
Verdicts / exit codes: 0 PASS, 1 FAIL, 2 harness error (e.g. no dotnet), 3 INCOMPLETE (a check that should run didn't:
guard error, --no-replay). Guard findings and a replay DIFFERENT don't fail the verdict:
they must be explained in the PR (AGENTS.md "Agent loop rules"). What no machine checks is listed at the end.

Prerequisites: .NET 10 SDK, Python 3.10+ (stdlib only), git.

Usage:
  python -I tools/agent/verify.py                     # full tier vs origin/develop
  python -I tools/agent/verify.py --tier quick
  python -I tools/agent/verify.py --base aiReady --no-replay
  python -I tools/agent/verify.py --hook              # Claude Code Stop hook mode (reads hook JSON on stdin)
"""
import argparse
import collections
import difflib
import hashlib
import itertools
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
GUARD = os.path.join(HERE, "check_test_weakening.py")
DEFAULT_BASE = "origin/develop"  # override: VERIFY_BASE env, or git config branch.<name>.verifyBase (stacked PRs)
SLN = "ValorantApp.sln"
CODE = re.compile(r"^(ValorantApp|ValorantAppTests)/.*\.(cs|csproj|json|config|sql|props|targets|resx)$"
                  r"|^tools/digest/.*\.(py|json)$"  # verify runs gen_sites.py --check, so its inputs and outputs count
                  r"|^ValorantApp\.sln$|^db/|^Directory\.(Build|Packages)\.(props|targets)$"
                  r"|^(global\.json|[Nn]u[Gg]et\.[Cc]onfig|\.editorconfig)$", re.IGNORECASE)
APP = re.compile(r"^ValorantApp/.*\.(cs|csproj|config)$")
HOOK_MAX_BLOCKS = 3
CLI_TIMEOUTS = {"build": 900, "test": 1500}
HOOK_TIMEOUTS = {"build": 240, "test": 240}  # + guard 30 s + git: stays under the hook's 600 s limit (.claude/settings.json)

Result = collections.namedtuple("Result", "verdict rows notes findings")


class GitError(Exception):
    pass


def run(cmd, timeout=900, stdin=None):
    try:
        r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace",
                           timeout=timeout, input=stdin)
        return r.returncode, r.stdout + r.stderr
    except subprocess.TimeoutExpired:
        return 124, f"timed out after {timeout}s: {' '.join(cmd)}"
    except FileNotFoundError:
        return 127, f"not found: {cmd[0]}"


def git(*args):
    code, out = run(["git", "-c", "core.quotePath=false", *args], timeout=60)
    if code != 0:
        raise GitError(f"git {' '.join(args)}: {out.strip()[:300]}")
    return out


def base_ref():
    """The branch a change is measured against: VERIFY_BASE, else branch.<current>.verifyBase, else origin/develop."""
    env = os.environ.get("VERIFY_BASE")
    if env:
        return env
    try:
        branch = git("branch", "--show-current").strip()
        if branch:
            return git("config", "--get", f"branch.{branch}.verifyBase").strip() or DEFAULT_BASE
    except GitError:
        pass
    return DEFAULT_BASE


def build(timeout):
    code, out = run(["dotnet", "build", SLN, "-nologo", "-v", "q", "-clp:ErrorsOnly"], timeout=timeout)
    if code == 124:
        return False, [out]
    errors = [l.strip() for l in out.splitlines() if re.search(r"\berror\b", l)]
    return code == 0, errors[:20] or out.splitlines()[-15:]


def tests(timeout):
    res_dir = tempfile.mkdtemp(prefix="verify-")
    try:
        cmd = ["dotnet", "test", SLN, "--no-build", "--nologo", "-v", "q",
               "--logger", "trx;LogFileName=verify.trx", "--results-directory", res_dir]
        code, out = run(cmd, timeout=timeout)
        if code == 124:
            return False, {}, [out]
        trx = os.path.join(res_dir, "verify.trx")
        counts, failures = {}, []
        if os.path.exists(trx):
            ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
            root = ET.parse(trx).getroot()
            c = root.find(".//t:ResultSummary/t:Counters", ns)
            if c is not None:
                counts = {k: int(c.get(k, 0)) for k in ("total", "passed", "failed")}
                counts["skipped"] = counts["total"] - counts["passed"] - counts["failed"]
            for r in root.findall(".//t:UnitTestResult", ns):
                if r.get("outcome") == "Failed":
                    msg = r.find(".//t:Message", ns)
                    first = (msg.text or "").strip().splitlines()[0][:300] if msg is not None and msg.text else ""
                    failures.append(f"{r.get('testName')}: {first}")
        ok = code == 0 and not failures and counts.get("total", 0) > 0
        if not ok and not failures:
            failures = (["No test results (0 tests ran or no results file)."] if code == 0 else []) + out.splitlines()[-15:]
        return ok, counts, failures
    finally:
        shutil.rmtree(res_dir, ignore_errors=True)


def digest_sites(timeout=60):
    script = os.path.join(ROOT, "tools", "digest", "gen_sites.py")
    code, out = run([sys.executable or "python3", "-I", script, "--check"], timeout=timeout)
    if code == 0:
        return True, []
    lines = [l.strip() for l in out.splitlines() if l.strip()]
    relevant = [l for l in lines if l.startswith(("Out of date:", "Missing "))]
    return False, relevant or lines[-10:] or [f"gen_sites.py --check exited with {code}"]


def guard(base, timeout=30):
    """('ok', findings) or ('error', message)."""
    code, out = run([sys.executable or "python3", "-I", GUARD, "--base", base, "--repo", ROOT, "--json"],
                    timeout=timeout)
    if code not in (0, 1):
        return "error", out.strip()[-500:]
    try:
        return "ok", json.loads(out.strip().splitlines()[-1])["findings"]
    except Exception:
        return "error", out.strip()[-500:]


def replay(base):
    out_dir = tempfile.mkdtemp(prefix="replay-")
    code, out = run([sys.executable or "python3", "-I", "tools/replay/replay.py", "--base", base, "--synthetic",
                     "--out", out_dir], timeout=1500)
    lines = out.strip().splitlines()
    verdict = next((l.strip() for l in lines if re.match(r"\s*(IDENTICAL|DIFFERENT|SKIPPED)", l)), "")
    if not verdict:
        verdict = lines[-1] if lines else "no output"
    if code == 0:
        shutil.rmtree(out_dir, ignore_errors=True)
    return code, verdict, out_dir


def replay_post_changes(out_dir):
    """Show each changed recording, keeping each side short enough for a report."""
    posts = []
    for side in ("base", "head"):
        with open(os.path.join(out_dir, side, "posts.jsonl"), encoding="utf-8") as f:
            posts.append([json.dumps(json.loads(line), sort_keys=True, indent=2, ensure_ascii=False)
                          for line in f if line.strip()])
    before, after = posts
    changes = []
    matcher = difflib.SequenceMatcher(a=before, b=after, autojunk=False)
    for tag, i1, i2, j1, j2 in matcher.get_opcodes():
        if tag == "equal":
            continue
        for old, new in itertools.zip_longest(before[i1:i2], after[j1:j2]):
            def display(post):
                if post is None:
                    return "(no post)"
                return post[:2000] + ("\n... (truncated)" if len(post) > 2000 else "")
            changes.append(f"Changed post {len(changes) + 1}:\n\n"
                           f"  Before:\n\n" + "\n".join("      " + line for line in display(old).splitlines()) +
                           "\n\n  After:\n\n" + "\n".join("      " + line for line in display(new).splitlines()))
    if len(changes) > 10:
        changes[10:] = [f"{len(changes) - 10} more changed posts not shown; see diff.txt."]
    return changes


def check(tier, base, do_replay, timeouts):
    rows, notes, findings = [], [], []
    fail = incomplete = False
    if not shutil.which("dotnet"):
        return Result("ERROR", [("dotnet", "not installed")], ["Install the .NET 10 SDK."], [])
    ok, errs = build(timeouts["build"])
    rows.append(("Build", "PASS" if ok else "FAIL"))
    if not ok:
        return Result("FAIL", rows, ["Build errors:"] + errs, [])
    ok, counts, failures = tests(timeouts["test"])
    t = f"{counts.get('passed', '?')} passed, {counts.get('failed', '?')} failed, {counts.get('skipped', '?')} skipped"
    rows.append(("Tests", ("PASS " if ok else "FAIL ") + t))
    if not ok:
        fail = True
        notes += ["Failing tests:"] + failures[:15]
    ok, digest_errs = digest_sites()
    rows.append(("Digest sites", "PASS" if ok else "FAIL"))
    if not ok:
        fail = True
        notes += ["Digest sites out of date (run: python tools/digest/gen_sites.py):"] + digest_errs
    if tier == "full":
        try:
            mb = git("merge-base", base, "HEAD").strip()
        except GitError as e:
            mb = None
            incomplete = True
            rows.append(("Test-weakening guard", f"NOT RUN: {e}"))
            rows.append(("Replay (synthetic DB)", "NOT RUN: no base"))
        if mb:
            status, payload = guard(base, timeout=120)
            if status == "error":
                incomplete = True
                rows.append(("Test-weakening guard", "ERROR"))
                notes.append(f"Guard error: {payload}")
            else:
                findings = payload
                rows.append(("Test-weakening guard",
                             "clean" if not findings else f"{len(findings)} finding(s): explain each in the PR"))
            changed = git("diff", "--name-only", mb).splitlines() + \
                git("ls-files", "--others", "--exclude-standard").splitlines()
            if not any(APP.match(f) for f in changed):
                rows.append(("Replay (synthetic DB)", "not needed: no app code changed"))
            elif not do_replay:
                incomplete = True
                rows.append(("Replay (synthetic DB)", "NOT RUN (--no-replay)"))
            else:
                rcode, verdict, out_dir = replay(base)
                rows.append(("Replay (synthetic DB)", verdict if rcode in (0, 1) else "HARNESS ERROR"))
                if rcode == 1:
                    notes.append(f"Replay diff: {out_dir}/diff.txt (explain every changed post in the PR)")
                    try:
                        notes.extend(replay_post_changes(out_dir))
                    except (OSError, ValueError) as e:
                        notes.append(f"Could not read replay posts: {e}")
                elif rcode not in (0, 1):
                    fail = True
                    notes.append(f"Replay harness error, see {out_dir}")
    verdict = "FAIL" if fail else "INCOMPLETE" if incomplete else "PASS"
    return Result(verdict, rows, notes, findings)


def render(tier, base, res):
    tick = chr(96)
    out = [f"### Verification: {res.verdict} (tier {tier}" + (f", base {base})" if tier == "full" else ")"), "",
           "| Check | Result |", "| --- | --- |"] + [f"| {a} | {b} |" for a, b in res.rows]
    if res.findings:
        out += ["", "Test-weakening guard findings:", "", "| File | Line | Finding | Code |", "| --- | ---: | --- | --- |"]
        for f in res.findings:
            code = f["code"].replace("|", "\\|")[:120]
            out.append(f"| {f['file']} | {f['line'] or ''} | {f['kind']} | {tick + code + tick if code else ''} |")
    if res.notes:
        out += [""] + [f"- {n}" for n in res.notes]
    if tier == "full":
        out += ["", "Not machine-checked (owner): replay on a real DB copy for risky changes; dev-bot run in Discord for",
                "visible behavior changes (docs/hosting.md#development)."]
    return "\n".join(out)


EXIT = {"PASS": 0, "FAIL": 1, "ERROR": 2, "INCOMPLETE": 3}


# ---- Stop hook -------------------------------------------------------------------------------------------------
# State (per worktree, in its git dir): green_fp = fingerprint of the code files that last passed; blocks = stops
# blocked in the current user turn; gave_up_fp = a state we stopped blocking on; guard_ack = guard findings already
# shown once. The fingerprint covers every tracked and untracked code file, so commits, branch switches and fresh
# clones can't make an unverified tree look verified.

def state_path():
    return os.path.join(git("rev-parse", "--absolute-git-dir").strip(), "verify-hook.json")


def load_state():
    try:
        with open(state_path(), encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return {}


def save_state(s):
    try:
        with open(state_path(), "w", encoding="utf-8") as f:
            json.dump(s, f)
    except Exception:
        pass


def code_fingerprint():
    h = hashlib.sha256()
    files = sorted(set(git("ls-files", "--cached", "--others", "--exclude-standard").splitlines()))
    for f in files:
        if not CODE.match(f):
            continue
        h.update(f.encode() + b"\0")
        p = os.path.join(ROOT, f)
        if os.path.isfile(p):
            with open(p, "rb") as fh:
                h.update(hashlib.sha256(fh.read()).digest())
        else:
            h.update(b"<missing>")
    return h.hexdigest()


def baseline():
    try:
        return git("merge-base", base_ref(), "HEAD").strip()
    except GitError:
        return None


def code_changed_since(base):
    files = git("diff", "--name-only", base).splitlines() + git("ls-files", "--others", "--exclude-standard").splitlines()
    return any(CODE.match(f) for f in files)


def findings_key(findings):
    # No line numbers: edits above a finding must not make it look new.
    items = sorted("|".join((f["file"], f["kind"], re.sub(r"\s+", "", f["code"]))) for f in findings)
    return hashlib.sha256("\n".join(items).encode()).hexdigest()


def allow(msg=None):
    if msg:
        print(json.dumps({"systemMessage": msg}))
    return 0


def hook(stdin_text=""):
    global ROOT
    try:
        data = json.loads(stdin_text or "{}")
    except Exception:
        data = {}
    cwd = data.get("cwd")
    if cwd and os.path.isdir(cwd):  # the session may have moved into a worktree of this repo
        try:
            top = subprocess.run(["git", "rev-parse", "--show-toplevel"], cwd=cwd, capture_output=True, text=True,
                                 timeout=30).stdout.strip()
            if top and os.path.isfile(os.path.join(top, "tools", "agent", "verify.py")):
                ROOT = top
        except Exception:
            pass
    active = bool(data.get("stop_hook_active"))
    try:
        st = load_state()
        if not active:
            st["blocks"] = 0
        base = baseline()
        if base is not None and not code_changed_since(base):
            save_state(st)
            return allow()
        fp = code_fingerprint()
    except GitError as e:
        # Can't tell what changed, and can't keep a block counter: report instead of blocking forever.
        return allow(f"verify hook: git error, the change is NOT verified ({e})")
    if fp == st.get("green_fp"):
        save_state(st)
        return allow()
    # NEEDS-OWNER only excuses a stop the hook's own check can't pass; it never skips the check.
    need = needs_owner(data.get("last_assistant_message"))
    if active and st.get("blocks", 0) >= HOOK_MAX_BLOCKS:
        st["gave_up_fp"] = fp
        save_state(st)
        return allow(f"verify hook: gave up after {HOOK_MAX_BLOCKS} blocked stops this turn. The change is NOT verified.")
    # A new turn on a state we gave up on: check it again (it may have been a flake), but don't block on a failure.
    retry_only = not active and fp == st.get("gave_up_fp")

    if active and st.get("fail_fp") == fp and st.get("fail_problem"):
        # Same code as the failure Claude was just shown: don't rebuild and retest, repeat the result.
        if need:
            save_state(st)
            return allow(f"verify hook: the agent is waiting on you: {need} The change is NOT verified.")
        st["blocks"] = st.get("blocks", 0) + 1
        save_state(st)
        print(st["fail_problem"] + block_tail(st["blocks"], False), file=sys.stderr)
        return 2

    res = check("quick", None, False, HOOK_TIMEOUTS)
    if res.verdict == "ERROR":
        return allow("verify hook: " + "; ".join(res.notes) + " The change is NOT verified.")
    problem, ack = None, None
    if res.verdict == "PASS":
        if base is not None:
            status, payload = guard(base)
            if status == "error":
                problem = "Tests pass, but the test-weakening guard failed to run:\n" + payload
            elif payload:
                key = findings_key(payload)
                if st.get("guard_ack") != key:
                    ack = key
                    rows = "\n".join(f"- {f['file']}:{f['line'] or ''} {f['kind']} {f['code'][:100]}" for f in payload)
                    problem = ("Tests pass, but this change weakens the test suite:\n" + rows +
                               "\nIf each one is intended (the issue asks for the behavior change, or a known bug is"
                               " quarantined with an issue link), say so explicitly in your final message and the PR"
                               " description, then stop again. Otherwise restore them. (AGENTS.md: Agent loop rules)")
            else:
                st.pop("guard_ack", None)  # a later re-weakening must be shown again
        if problem is None:
            st.update({"green_fp": fp, "blocks": 0})
            st.pop("gave_up_fp", None)
            save_state(st)
            return allow()
    else:
        problem = render("quick", None, res)
        if retry_only:
            save_state(st)
            first = next((l for l in problem.splitlines() if l.startswith("- ") and "Failing" not in l), "")
            return allow("verify hook: this code state still fails verification (re-checked once, not blocking). "
                         "The change is NOT verified. " + first)
    if need and not ack:
        st["fail_fp"], st["fail_problem"] = fp, problem
        save_state(st)
        return allow(f"verify hook: the agent is waiting on you: {need} The change is NOT verified.")
    st["blocks"] = st.get("blocks", 0) + 1
    if ack:
        st["guard_ack"] = ack  # only once the findings are actually shown
    else:
        st["fail_fp"], st["fail_problem"] = fp, problem
    save_state(st)
    print(problem + block_tail(st["blocks"], bool(ack)), file=sys.stderr)
    return 2


NEEDS_OWNER = re.compile(r"^\s*\**NEEDS-OWNER:\**\s*(.+?)\s*$", re.MULTILINE)


def needs_owner(message):
    """The agent's own declaration that only the owner can unblock it (AGENTS.md: Agent loop rules)."""
    if not message:
        return None
    if not isinstance(message, str):
        message = json.dumps(message)
    m = NEEDS_OWNER.search(message)
    return m.group(1)[:300] if m else None


def block_tail(blocks, guard_only):
    tail = f"\n\nThe change is not verified (attempt {blocks}/{HOOK_MAX_BLOCKS})."
    if not guard_only:
        tail += (" Fix it without weakening tests. If only the owner can unblock it (an upload, a decision, access you"
                 " don't have), stop and end your message with one line: NEEDS-OWNER: <exactly what you need>.")
    return tail


def main():
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--tier", choices=["quick", "full"], default="full")
    ap.add_argument("--base", default=None, help="git ref the change is measured against (full tier; default: "
                    "VERIFY_BASE, else git config branch.<name>.verifyBase, else origin/develop)")
    ap.add_argument("--no-replay", action="store_true", help="skip the synthetic replay (verdict becomes INCOMPLETE)")
    ap.add_argument("--hook", action="store_true", help="Claude Code Stop hook mode")
    a = ap.parse_args()
    if not a.hook:
        try:
            a.base = a.base or base_ref()
        except GitError:
            a.base = DEFAULT_BASE
    if a.hook:
        return hook(sys.stdin.buffer.read().decode("utf-8", errors="replace"))
    try:
        res = check(a.tier, a.base, not a.no_replay, CLI_TIMEOUTS)
    except GitError as e:
        print(f"### Verification: ERROR\n\ngit error: {e}")
        return EXIT["ERROR"]
    print(render(a.tier, a.base, res))
    return EXIT[res.verdict]


if __name__ == "__main__":
    sys.exit(main())
