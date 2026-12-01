#!/usr/bin/env python3
"""One entry point for "is this change verified?", for agents and humans.

Tiers:
  quick  build + tests without the Docker SQL Server category (~35 s). The Stop hook runs this.
  full   build + every test (SqlServer category only if Docker is up; CI always runs it)
         + test-weakening guard vs --base + old-vs-new replay on the synthetic DB when app code changed.
Prints a markdown verdict block to paste into the PR description. Exit 0 = PASS, 1 = FAIL, 2 = harness error.
A replay DIFFERENT or guard findings don't fail the verdict: they must be explained in the PR (AGENTS.md "Agent loop
rules"). What no machine checks (a dev-bot run in Discord, replay on a real DB copy) is listed at the end.

Prerequisites: .NET 8 SDK, Python 3.10+ (stdlib only), git. Docker (Docker Desktop on Windows) for the SqlServer test
category in the full tier: without it those tests are reported as not run, never as passed.

Usage:
  python -I tools/agent/verify.py                     # full tier vs origin/develop
  python -I tools/agent/verify.py --tier quick
  python -I tools/agent/verify.py --base aiReady --no-replay
  python -I tools/agent/verify.py --hook              # Claude Code Stop hook mode (reads hook JSON on stdin)
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SLN = "ValorantApp.sln"
CODE = re.compile(r"^(ValorantApp|ValorantAppTests)/.*\.(cs|csproj|json|config|sql)$|^ValorantApp\.sln$|^db/")
APP = re.compile(r"^ValorantApp/.*\.(cs|csproj|config)$")
HOOK_MAX_BLOCKS = 3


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
    return run(["git", *args])[1].strip()


def python_exe():
    return sys.executable or "python3"


def changed_files(since):
    """Files differing between commit since and the working tree, plus untracked files."""
    tracked = git("diff", "--name-only", since).splitlines() if since else []
    untracked = git("ls-files", "--others", "--exclude-standard").splitlines()
    return sorted(set(f for f in tracked + untracked if f))


def docker_up():
    return shutil.which("docker") is not None and run(["docker", "info"], timeout=20)[0] == 0


def build():
    code, out = run(["dotnet", "build", SLN, "-nologo", "-v", "q", "-clp:ErrorsOnly"])
    errors = [l.strip() for l in out.splitlines() if re.search(r"\berror\b", l)]
    return code == 0, errors[:20] or out.splitlines()[-15:]


def tests(include_sqlserver):
    res_dir = tempfile.mkdtemp(prefix="verify-")
    cmd = ["dotnet", "test", SLN, "--no-build", "--nologo", "-v", "q",
           "--logger", "trx;LogFileName=verify.trx", "--results-directory", res_dir]
    if not include_sqlserver:
        cmd += ["--filter", "TestCategory!=SqlServer"]
    code, out = run(cmd, timeout=1200)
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
    shutil.rmtree(res_dir, ignore_errors=True)
    ok = code == 0 and not failures
    if not counts and not ok:
        failures = failures or out.splitlines()[-15:]
    return ok, counts, failures


def guard(base):
    code, out = run([python_exe(), "-I", "tools/agent/check_test_weakening.py", "--base", base])
    rows = [l for l in out.splitlines() if l.startswith("| ValorantAppTests")]
    return code, rows, out


def replay(base):
    out_dir = tempfile.mkdtemp(prefix="replay-")
    code, out = run([python_exe(), "-I", "tools/replay/replay.py", "--base", base, "--synthetic", "--out", out_dir],
                    timeout=1500)
    verdict = next((l.strip() for l in out.splitlines() if re.match(r"\s*(IDENTICAL|DIFFERENT|SKIPPED)", l)), "")
    return code, verdict or out.strip().splitlines()[-1:] and out.strip().splitlines()[-1], out_dir


def full_or_quick(tier, base, do_replay):
    rows, fail, notes = [], False, []
    if not shutil.which("dotnet"):
        return "FAIL", [("dotnet", "not installed")], ["Install the .NET 8 SDK."], 2
    ok, errs = build()
    rows.append(("Build", "PASS" if ok else "FAIL"))
    if not ok:
        return "FAIL", rows, ["Build errors:"] + errs, 1
    sql = tier == "full" and docker_up()
    ok, counts, failures = tests(sql)
    t = f"{counts.get('passed', '?')} passed, {counts.get('failed', '?')} failed, {counts.get('skipped', '?')} skipped"
    t += "" if sql else " (SqlServer category not run: " + ("quick tier" if tier == "quick" else "Docker not running: start Docker Desktop to include them; CI always runs them") + ")"
    rows.append(("Tests", ("PASS " if ok else "FAIL ") + t))
    if not ok:
        fail = True
        notes += ["Failing tests:"] + failures[:15]
    if tier == "full":
        base_ok = run(["git", "rev-parse", "--verify", "--quiet", base])[0] == 0
        if not base_ok:
            rows.append(("Test-weakening guard", f"not run: base {base} not found"))
        else:
            gcode, grows, gout = guard(base)
            if gcode == 2:
                rows.append(("Test-weakening guard", "harness error"))
                notes += [gout.strip()[-500:]]
            else:
                rows.append(("Test-weakening guard", "clean" if not grows else f"{len(grows)} finding(s): explain each in the PR"))
                notes += grows
            mb = git("merge-base", base, "HEAD")
            app_changed = any(APP.match(f) for f in changed_files(mb))
            if not do_replay:
                rows.append(("Replay (synthetic DB)", "skipped (--no-replay)"))
            elif not app_changed:
                rows.append(("Replay (synthetic DB)", "not needed: no app code changed"))
            else:
                rcode, verdict, out_dir = replay(base)
                rows.append(("Replay (synthetic DB)", verdict if rcode in (0, 1) else "HARNESS ERROR"))
                if rcode == 1:
                    notes.append(f"Replay diff: {out_dir}/diff.txt (explain every changed post in the PR)")
                elif rcode not in (0, 1):
                    fail = True
                    notes.append(f"Replay harness error, see {out_dir}")
    return ("FAIL" if fail else "PASS"), rows, notes, (1 if fail else 0)


def render(tier, base, verdict, rows, notes):
    out = [f"### Verification: {verdict} (tier {tier}" + (f", base {base})" if tier == "full" else ")"), "",
           "| Check | Result |", "| --- | --- |"] + [f"| {a} | {b} |" for a, b in rows]
    table = [n for n in notes if n.startswith("|")]
    other = [n for n in notes if not n.startswith("|")]
    if table:
        out += ["", "Test-weakening guard findings:", "", "| File | Line | Finding | Code |", "| --- | ---: | --- | --- |"] + table
    if other:
        out += [""] + [f"- {n}" for n in other]
    if tier == "full":
        out += ["", "Not machine-checked (owner): replay on a real DB copy for risky changes; dev-bot run in Discord for",
                "visible behavior changes (docs/hosting.md#development)."]
    return "\n".join(out)


# ---- Stop hook -------------------------------------------------------------------------------------------------

def state_path():
    gd = git("rev-parse", "--absolute-git-dir")
    return os.path.join(gd, "verify-hook.json")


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


def tree_fingerprint(files):
    h = hashlib.sha256(git("rev-parse", "HEAD").encode())
    for f in files:
        p = os.path.join(ROOT, f)
        h.update(f.encode())
        if os.path.isfile(p):
            with open(p, "rb") as fh:
                h.update(fh.read())
    return h.hexdigest()


def hook():
    try:
        json.load(sys.stdin)
    except Exception:
        pass
    st = load_state()
    green = st.get("green_head") or git("rev-parse", "HEAD")
    code_files = [f for f in changed_files(green) if CODE.match(f)]
    fp = tree_fingerprint(code_files)
    if not code_files or fp == st.get("green_fp"):
        return 0
    if not shutil.which("dotnet"):
        print(json.dumps({"systemMessage": "verify hook: dotnet not installed, change not verified"}))
        return 0
    verdict, rows, notes, _ = full_or_quick("quick", None, False)
    if verdict == "PASS":
        gcode, grows, _ = guard(green)
        ack = hashlib.sha256("\n".join(grows).encode()).hexdigest()
        if grows and st.get("guard_ack") != ack:
            st["guard_ack"] = ack
            save_state(st)
            print("Tests pass, but this change weakens the test suite:\n" + "\n".join(grows) +
                  "\nIf each one is intended (the issue asks for the behavior change, or a known bug is quarantined with an"
                  " issue link), say so explicitly in your final message and the PR description. Otherwise restore them."
                  " (AGENTS.md: Agent loop rules)", file=sys.stderr)
            return 2
        save_state({"green_head": git("rev-parse", "HEAD") if not code_files else green, "green_fp": fp, "blocks": 0,
                    "guard_ack": st.get("guard_ack")})
        return 0
    blocks = st.get("blocks", 0) + 1 if st.get("fail_fp") == fp else 1
    st.update({"fail_fp": fp, "blocks": blocks})
    save_state(st)
    if blocks > HOOK_MAX_BLOCKS:
        print(json.dumps({"systemMessage": f"verify hook: still failing after {HOOK_MAX_BLOCKS} attempts; stop allowed. "
                                           "The change is NOT verified."}))
        return 0
    print(render("quick", None, verdict, rows, notes) +
          f"\n\nThe change is not verified (attempt {blocks}/{HOOK_MAX_BLOCKS}). Fix it without weakening tests. If you"
          " can't, tell the user plainly what fails and why instead of claiming it's done.", file=sys.stderr)
    return 2


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--tier", choices=["quick", "full"], default="full")
    ap.add_argument("--base", default="origin/develop", help="git ref the change is measured against (full tier)")
    ap.add_argument("--no-replay", action="store_true", help="skip the synthetic replay even if app code changed")
    ap.add_argument("--hook", action="store_true", help="Claude Code Stop hook mode")
    a = ap.parse_args()
    if a.hook:
        return hook()
    verdict, rows, notes, code = full_or_quick(a.tier, a.base, not a.no_replay)
    print(render(a.tier, a.base, verdict, rows, notes))
    return code


if __name__ == "__main__":
    sys.exit(main())
