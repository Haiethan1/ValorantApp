"""Regression tests for tools/agent (test-weakening guard and the verify Stop hook).

Run: python -I -m unittest discover -s tools/agent -p "test_*.py" -v
Each test builds a throwaway git repo; nothing here needs dotnet (the hook's build/test step is replaced by a fake).
Many cases are reproductions from the PR #148 reviews.
"""
import contextlib
import importlib.util
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
GUARD = os.path.join(HERE, "check_test_weakening.py")

TEST_FILE = """namespace T
{
    [TestClass]
    public class FooTests
    {
        [TestMethod]
        public void One()
        {
            var sql = @"
-- seed rows
SELECT 1";
            Assert.AreEqual(1, 1);
            Assert.AreEqual(2, 2);
        }

        [TestMethod]
        public void Two()
        {
            Assert.IsTrue(true);
            Assert.IsTrue(true);
        }
    }
}
"""


def sh(cwd, *args, check=True):
    env = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@t", GIT_COMMITTER_NAME="t",
               GIT_COMMITTER_EMAIL="t@t")
    r = subprocess.run(list(args), cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace", env=env)
    if check and r.returncode != 0:
        raise AssertionError(f"{args}: {r.stdout}{r.stderr}")
    return r


class Repo:
    def __init__(self):
        self.dir = tempfile.mkdtemp(prefix="agenttools-")
        sh(self.dir, "git", "init", "-q", "-b", "develop")
        sh(self.dir, "git", "config", "core.autocrlf", "false")
        self.write("ValorantAppTests/FooTests.cs", TEST_FILE)
        self.write("ValorantAppTests/Snapshots/daily.approved.json", '{"a": 1}\n')
        self.write("ValorantApp/App.cs", "class App {}\n")
        self.commit("base")
        sh(self.dir, "git", "checkout", "-q", "-b", "feature")

    def path(self, rel):
        return os.path.join(self.dir, *rel.split("/"))

    def write(self, rel, text):
        p = self.path(rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)

    def read(self, rel):
        with open(self.path(rel), encoding="utf-8") as f:
            return f.read()

    def replace(self, rel, old, new):
        text = self.read(rel)
        assert old in text, old
        self.write(rel, text.replace(old, new, 1))

    def commit(self, msg):
        sh(self.dir, "git", "add", "-A")
        sh(self.dir, "git", "commit", "-q", "-m", msg)

    def guard(self, base="develop", cwd=None, extra=()):
        r = subprocess.run([sys.executable, "-I", GUARD, "--base", base, "--json", *extra], cwd=cwd or self.dir,
                           capture_output=True)
        out = r.stdout.decode("utf-8")
        self.last_stderr = r.stderr.decode("utf-8", errors="replace")
        return r.returncode, (json.loads(out)["findings"] if out.strip() else None)

    def cleanup(self):
        shutil.rmtree(self.dir, ignore_errors=True)


class GuardTests(unittest.TestCase):
    def setUp(self):
        self.repo = Repo()

    def tearDown(self):
        self.repo.cleanup()

    def kinds(self, findings):
        return sorted(f["kind"] for f in findings)

    def test_clean_change_has_no_findings(self):
        self.repo.replace("ValorantApp/App.cs", "{}", "{ int x; }")
        self.assertEqual(self.repo.guard(), (0, []))

    def test_removed_assertion_is_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "            Assert.AreEqual(2, 2);\n", "")
        code, f = self.repo.guard()
        self.assertEqual(code, 1)
        self.assertEqual(self.kinds(f), ["assertion removed or rewritten (old line)"])

    def test_commented_out_assertion_is_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "Assert.AreEqual(2, 2);", "// Assert.AreEqual(2, 2);")
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["assertion removed or rewritten (old line)"])

    def test_removed_line_starting_with_dashes_does_not_hide_assertion(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", '-- seed rows\nSELECT 1";\n            Assert.AreEqual(1, 1);\n',
                          'SELECT 1";\n')
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["assertion removed or rewritten (old line)"])

    def test_diff_noprefix_config_is_ignored(self):
        sh(self.repo.dir, "git", "config", "diff.noprefix", "true")
        self.repo.replace("ValorantAppTests/FooTests.cs", "            Assert.AreEqual(2, 2);\n", "")
        self.assertEqual(len(self.repo.guard()[1]), 1)

    def test_combined_ignore_attribute_is_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "[TestMethod]\n        public void Two",
                          "[TestMethod, Ignore(\"flaky\")]\n        public void Two")
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["[Ignore] added"])

    def test_ignore_attribute_long_form_is_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "[TestMethod]\n        public void Two",
                          "[TestMethod]\n        [IgnoreAttribute]\n        public void Two")
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["[Ignore] added"])

    def test_pure_rename_is_not_flagged(self):
        sh(self.repo.dir, "git", "mv", "ValorantAppTests/FooTests.cs", "ValorantAppTests/BarTests.cs")
        self.assertEqual(self.repo.guard(), (0, []))

    def test_assertion_moved_between_files_is_not_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "            Assert.AreEqual(2, 2);\n", "")
        self.repo.write("ValorantAppTests/OtherTests.cs", "class O { void M() { \n Assert.AreEqual(2, 2);\n } }\n")
        self.assertEqual(self.repo.guard()[1], [])

    def test_new_untracked_test_file_with_ignore_is_flagged(self):
        self.repo.write("ValorantAppTests/NewTests.cs", "[TestMethod, Ignore]\nvoid N() { Assert.IsTrue(true); }\n")
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["[Ignore] added"])

    def test_one_of_two_identical_assertions_removed_is_flagged(self):
        # Two identical assertions removed, one re-added elsewhere: a set-based match would see "still there".
        self.repo.replace("ValorantAppTests/FooTests.cs", "            Assert.IsTrue(true);\n            Assert.IsTrue(true);\n", "")
        self.repo.write("ValorantAppTests/OtherTests.cs", "class O { void M() {\n Assert.IsTrue(true);\n } }\n")
        self.assertEqual(len(self.repo.guard()[1]), 1)

    def test_multiline_attribute_ignore_is_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "[TestMethod]\n        public void Two",
                          "[TestMethod,\n         Ignore(\"later\")]\n        public void Two")
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["[Ignore] added"])

    def test_global_qualified_ignore_is_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "[TestMethod]\n        public void Two",
                          "[TestMethod]\n        [global::Microsoft.VisualStudio.TestTools.UnitTesting.Ignore]\n        public void Two")
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["[Ignore] added"])

    def test_plain_unstaged_rename_is_not_flagged(self):
        os.rename(self.repo.path("ValorantAppTests/FooTests.cs"), self.repo.path("ValorantAppTests/BarTests.cs"))
        self.assertEqual(self.repo.guard(), (0, []))

    def test_git_rm_then_recreated_with_ignore_is_flagged(self):
        sh(self.repo.dir, "git", "rm", "-q", "ValorantAppTests/FooTests.cs")
        self.repo.write("ValorantAppTests/FooTests.cs", TEST_FILE.replace(
            "[TestMethod]\n        public void Two", "[TestMethod, Ignore]\n        public void Two"))
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["[Ignore] added"])

    def test_snapshot_moved_out_of_snapshots_is_flagged(self):
        os.makedirs(self.repo.path("ValorantAppTests/Old"), exist_ok=True)
        sh(self.repo.dir, "git", "mv", "ValorantAppTests/Snapshots/daily.approved.json", "ValorantAppTests/Old/daily.json")
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["snapshot moved out of Snapshots/ (deleted)"])

    def test_deleted_test_file_is_one_finding(self):
        os.remove(self.repo.path("ValorantAppTests/FooTests.cs"))
        self.assertEqual(self.kinds(self.repo.guard()[1]),
                         ["2 test method(s)/data row(s) net removed", "test file deleted (4 assertions not re-added elsewhere)"])

    def test_removed_test_method_is_flagged(self):
        text = self.repo.read("ValorantAppTests/FooTests.cs")
        start = text.index("        [TestMethod]\n        public void Two")
        end = text.index("    }\n}\n")
        self.repo.write("ValorantAppTests/FooTests.cs", text[:start] + text[end:])
        kinds = self.kinds(self.repo.guard()[1])
        self.assertIn("1 test method(s)/data row(s) net removed", kinds)

    def test_snapshot_reapproval_is_flagged(self):
        self.repo.write("ValorantAppTests/Snapshots/daily.approved.json", '{"a": 2}\n')
        self.assertEqual(self.kinds(self.repo.guard()[1]), ["snapshot re-approved (changed)"])

    def test_tests_added_on_base_after_branching_are_not_flagged(self):
        sh(self.repo.dir, "git", "checkout", "-q", "develop")
        self.repo.write("ValorantAppTests/NewOnDevelop.cs", "[TestMethod]\nvoid N() { Assert.IsTrue(true); }\n")
        self.repo.commit("develop moves on")
        sh(self.repo.dir, "git", "checkout", "-q", "feature")
        self.assertEqual(self.repo.guard(), (0, []))

    def test_committed_weakening_is_flagged(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "            Assert.AreEqual(2, 2);\n", "")
        self.repo.commit("weaken")
        self.assertEqual(len(self.repo.guard()[1]), 1)
        self.assertEqual(len(self.repo.guard(extra=("--head", "HEAD"))[1]), 1)

    def test_runs_from_subdirectory(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "            Assert.AreEqual(2, 2);\n", "")
        self.assertEqual(len(self.repo.guard(cwd=self.repo.path("ValorantAppTests"))[1]), 1)

    def test_non_ascii_output_does_not_crash(self):
        sh(self.repo.dir, "git", "checkout", "-q", "develop")
        self.repo.replace("ValorantAppTests/FooTests.cs", "Assert.AreEqual(2, 2);", 'Assert.AreEqual("→", "→");')
        self.repo.commit("unicode")
        sh(self.repo.dir, "git", "checkout", "-q", "feature")
        sh(self.repo.dir, "git", "merge", "-q", "develop")
        self.repo.replace("ValorantAppTests/FooTests.cs", '            Assert.AreEqual("→", "→");\n', "")
        r = subprocess.run([sys.executable, "-I", GUARD, "--base", "develop"], cwd=self.repo.dir, capture_output=True)
        self.assertEqual(r.returncode, 1, r.stderr)
        self.assertIn("→", r.stdout.decode("utf-8"))

    def test_bad_base_is_an_error_not_clean(self):
        code, _ = self.repo.guard(base="no-such-ref")
        self.assertEqual(code, 2)


def load_verify():
    spec = importlib.util.spec_from_file_location("verify_under_test", os.path.join(HERE, "verify.py"))
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


class HookTests(unittest.TestCase):
    def setUp(self):
        self.repo = Repo()
        self.v = load_verify()
        self.v.ROOT = self.repo.dir
        self.v.DEFAULT_BASE = "develop"
        self.saved_env = os.environ.pop("VERIFY_BASE", None)
        self.calls = 0
        self.outcome = "PASS"

        def fake_check(tier, base, do_replay, timeouts):
            self.calls += 1
            rows = [("Build", "PASS"), ("Tests", self.outcome)]
            return self.v.Result(self.outcome, rows, [] if self.outcome == "PASS" else ["Failing tests:", "X"], [])
        self.v.check = fake_check

    def tearDown(self):
        self.repo.cleanup()
        if self.saved_env is not None:
            os.environ["VERIFY_BASE"] = self.saved_env

    def state(self):
        with open(self.v.state_path(), encoding="utf-8") as f:
            return json.load(f)

    def stop(self, active=False, message=None):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = self.v.hook(json.dumps({"stop_hook_active": active, "last_assistant_message": message}))
        self.out, self.err = out.getvalue(), err.getvalue()
        return code

    def test_no_code_change_allows_without_running(self):
        self.assertEqual(self.stop(), 0)
        self.assertEqual(self.calls, 0)

    def test_committed_broken_code_with_no_state_is_checked(self):
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        self.repo.commit("broken")
        self.outcome = "FAIL"
        self.assertEqual(self.stop(), 2)
        self.assertEqual(self.calls, 1)

    def test_green_state_is_cached_and_commit_does_not_invalidate(self):
        self.repo.write("ValorantApp/New.cs", "class New {}")
        self.assertEqual(self.stop(), 0)
        self.repo.commit("new")
        self.assertEqual(self.stop(), 0)
        self.assertEqual(self.calls, 1)

    def test_regenerated_digest_files_are_rechecked_after_a_failure(self):
        self.repo.write("ValorantApp/New.cs", "class New {}")
        self.outcome = "FAIL"
        self.assertEqual(self.stop(), 2)
        self.repo.write("tools/digest/log_sites.json", "{}")
        self.outcome = "PASS"
        self.assertEqual(self.stop(), 0)
        self.assertEqual(self.calls, 2)

    def test_change_after_green_is_rechecked(self):
        self.repo.write("ValorantApp/New.cs", "class New {}")
        self.assertEqual(self.stop(), 0)
        self.repo.write("ValorantApp/New.cs", "class New { int x; }")
        self.outcome = "FAIL"
        self.assertEqual(self.stop(), 2)
        self.assertEqual(self.calls, 2)

    def test_blocks_are_capped_per_turn_even_when_state_alternates(self):
        self.outcome = "FAIL"
        codes = []
        for i in range(5):
            self.repo.write("ValorantApp/Broken.cs", "class Broken { %d" % (i % 2))
            codes.append(self.stop(active=i > 0))
        self.assertEqual(codes, [2, 2, 2, 0, 0])
        self.assertIn("NOT verified", self.out)

    def give_up(self):
        self.outcome = "FAIL"
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        codes = [self.stop(active=i > 0) for i in range(4)]
        self.assertEqual(codes, [2, 2, 2, 0])
        self.assertEqual(self.calls, 1)  # unchanged code isn't retested within the turn; the 4th stop gives up

    def test_gave_up_state_still_failing_next_turn_rechecks_once_without_blocking(self):
        self.give_up()
        self.assertEqual(self.stop(active=False), 0)
        self.assertEqual(self.calls, 2)
        self.assertIn("NOT verified", self.out)

    def test_gave_up_state_that_was_a_flake_goes_green_next_turn(self):
        self.give_up()
        self.outcome = "PASS"
        self.assertEqual(self.stop(active=False), 0)
        self.assertEqual(self.stop(active=False), 0)
        self.assertEqual(self.calls, 2)  # green is cached after the re-check

    def test_weakening_after_cap_is_shown_on_next_turn_not_silently_acked(self):
        self.give_up()
        self.repo.replace("ValorantAppTests/FooTests.cs", "[TestMethod]\n        public void Two",
                          "[TestMethod, Ignore]\n        public void Two")
        self.outcome = "PASS"
        self.assertEqual(self.stop(active=True), 0)  # still capped this turn, nothing acked
        self.assertNotIn("guard_ack", self.state())
        self.assertEqual(self.stop(active=False), 2)
        self.assertIn("weakens the test suite", self.err)
        self.assertEqual(self.stop(active=True), 0)

    def test_reweakening_after_revert_blocks_again(self):
        original = self.repo.read("ValorantAppTests/FooTests.cs")
        weak = original.replace("[TestMethod]\n        public void Two", "[TestMethod, Ignore]\n        public void Two")
        self.repo.write("ValorantAppTests/FooTests.cs", weak)
        self.assertEqual(self.stop(), 2)
        self.assertEqual(self.stop(active=True), 0)
        self.repo.write("ValorantAppTests/FooTests.cs", original + "// touched\n")
        self.assertEqual(self.stop(), 0)
        self.repo.write("ValorantAppTests/FooTests.cs", weak)
        self.assertEqual(self.stop(), 2)

    def test_guard_error_blocks(self):
        self.repo.write("ValorantApp/New.cs", "class New {}")
        self.v.guard = lambda base, timeout=30: ("error", "boom")
        self.assertEqual(self.stop(), 2)
        self.assertIn("guard failed to run", self.err)

    def test_cwd_selects_the_worktree_being_edited(self):
        other = Repo()
        try:
            other.write("tools/agent/verify.py", "# marker\n")
            other.write("ValorantApp/Broken.cs", "class Broken {")
            self.outcome = "FAIL"
            out, err = io.StringIO(), io.StringIO()
            with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                code = self.v.hook(json.dumps({"stop_hook_active": False, "cwd": other.path("ValorantApp")}))
            self.assertEqual(code, 2)
            self.assertEqual(os.path.normcase(os.path.realpath(self.v.ROOT)), os.path.normcase(os.path.realpath(other.dir)))
        finally:
            other.cleanup()

    def test_needs_owner_line_allows_a_failing_stop_after_checking(self):
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        self.outcome = "FAIL"
        msg = "I can't finish this.\n\nNEEDS-OWNER: upload the Miks and Hush emojis and send me the <:name:id> strings"
        self.assertEqual(self.stop(message=msg), 0)
        self.assertEqual(self.calls, 1)  # the hook still runs its own check
        self.assertIn("waiting on you: upload the Miks", self.out)
        self.assertIn("NOT verified", self.out)
        self.assertNotIn("green_fp", self.state())

    def test_needs_owner_does_not_skip_the_check_when_code_passes(self):
        # Seen in practice: agents wrote "NEEDS-OWNER: start Docker" with passing code.
        self.repo.write("ValorantApp/New.cs", "class New {}")
        self.assertEqual(self.stop(message="Done.\nNEEDS-OWNER: start Docker Desktop"), 0)
        self.assertEqual(self.calls, 1)
        self.assertNotIn("waiting on you", self.out)
        self.assertIn("green_fp", self.state())

    def test_needs_owner_does_not_excuse_unacknowledged_weakening(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "[TestMethod]\n        public void Two",
                          "[TestMethod, Ignore]\n        public void Two")
        self.assertEqual(self.stop(message="NEEDS-OWNER: approve the Ignore"), 2)
        self.assertIn("weakens the test suite", self.err)

    def test_needs_owner_mentioned_mid_sentence_does_not_count(self):
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        self.outcome = "FAIL"
        self.assertEqual(self.stop(message="I could write NEEDS-OWNER: here but it's not its own line"), 2)
        self.assertIn("NEEDS-OWNER: <exactly what you need>", self.err)

    def test_same_failing_state_is_not_retested_within_a_turn(self):
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        self.outcome = "FAIL"
        self.assertEqual(self.stop(), 2)
        self.assertEqual(self.stop(active=True), 2)
        self.assertEqual(self.stop(active=True), 2)
        self.assertEqual(self.calls, 1)
        self.assertIn("attempt 3/3", self.err)
        self.assertEqual(self.stop(active=True), 0)  # cap

    def test_branch_verify_base_config_is_used(self):
        self.v.DEFAULT_BASE = "no-such-ref"
        sh(self.repo.dir, "git", "config", "branch.feature.verifyBase", "develop")
        self.assertEqual(self.v.base_ref(), "develop")
        self.assertEqual(self.stop(), 0)  # no code change vs develop: allowed without checking
        self.assertEqual(self.calls, 0)

    def test_verify_base_env_wins(self):
        sh(self.repo.dir, "git", "config", "branch.feature.verifyBase", "develop")
        os.environ["VERIFY_BASE"] = "other"
        try:
            self.assertEqual(self.v.base_ref(), "other")
        finally:
            del os.environ["VERIFY_BASE"]

    def test_zero_tests_is_not_a_pass(self):
        self.v.run = lambda *a, **k: (0, "")
        ok, counts, failures = self.v.tests(10)
        self.assertFalse(ok)
        self.assertIn("No test results", failures[0])

    def test_new_turn_resets_block_counter(self):
        self.outcome = "FAIL"
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        self.assertEqual(self.stop(active=False), 2)
        self.assertEqual(self.stop(active=True), 2)
        self.repo.write("ValorantApp/Broken.cs", "class Broken { int y;")
        self.assertEqual(self.stop(active=False), 2)
        self.assertIn("attempt 1/3", self.err)

    def test_weakened_tests_block_once_and_line_shifts_do_not_reblock(self):
        self.repo.replace("ValorantAppTests/FooTests.cs", "[TestMethod]\n        public void Two",
                          "[TestMethod, Ignore]\n        public void Two")
        self.assertEqual(self.stop(), 2)
        self.assertIn("weakens the test suite", self.err)
        self.repo.replace("ValorantAppTests/FooTests.cs", "namespace T\n", "// moved down\nnamespace T\n")
        self.assertEqual(self.stop(active=True), 0)

    def test_missing_base_still_checks(self):
        self.v.DEFAULT_BASE = "no-such-ref"
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        self.outcome = "FAIL"
        self.assertEqual(self.stop(), 2)

    def test_no_dotnet_allows_with_warning(self):
        self.repo.write("ValorantApp/New.cs", "class New {}")
        self.v.check = lambda *a: self.v.Result("ERROR", [], ["Install the .NET 10 SDK."], [])
        self.assertEqual(self.stop(), 0)
        self.assertIn("NOT verified", self.out)



class VerifyDigestTests(unittest.TestCase):
    def setUp(self):
        self.repo = Repo()
        self.v = load_verify()
        self.v.ROOT = self.repo.dir
        self.v.shutil.which = lambda name: "/usr/bin/dotnet" if name == "dotnet" else None
        self.v.build = lambda timeout: (True, [])
        self.v.tests = lambda timeout: (True, {"total": 1, "passed": 1, "failed": 0, "skipped": 0}, [])
        self.v.guard = lambda base, timeout=30: ("ok", [])

    def tearDown(self):
        self.repo.cleanup()

    def write_gen_sites(self, exit_code, stderr_text=""):
        self.repo.write(
            "tools/digest/gen_sites.py",
            f"import sys\nsys.stderr.write({stderr_text!r})\nsys.exit({exit_code})\n",
        )

    def test_quick_tier_passes_when_digest_check_passes(self):
        self.write_gen_sites(0, "Unparsed call sites (1):\n  Foo.cs:1\n")
        res = self.v.check("quick", None, False, self.v.CLI_TIMEOUTS)
        self.assertEqual(res.verdict, "PASS")
        self.assertIn(("Digest sites", "PASS"), res.rows)

    def test_quick_tier_fails_with_gen_sites_hint_when_digest_out_of_date(self):
        self.write_gen_sites(1, "Unparsed call sites (1):\n  Foo.cs:1\nOut of date: tools/digest/log_sites.json\n")
        res = self.v.check("quick", None, False, self.v.CLI_TIMEOUTS)
        self.assertEqual(res.verdict, "FAIL")
        self.assertIn(("Digest sites", "FAIL"), res.rows)
        rendered = self.v.render("quick", None, res)
        self.assertIn("gen_sites.py", rendered)
        self.assertIn("Out of date: tools/digest/log_sites.json", rendered)

    def test_full_tier_fails_when_digest_out_of_date(self):
        self.write_gen_sites(1, "Out of date: tools/digest/log_sites.json\n")
        res = self.v.check("full", "develop", False, self.v.CLI_TIMEOUTS)
        self.assertEqual(res.verdict, "FAIL")
        self.assertIn(("Digest sites", "FAIL"), res.rows)
        self.assertIn("gen_sites.py", self.v.render("full", "develop", res))


class VerifyReplayReportTests(unittest.TestCase):
    def test_report_shows_each_changed_post_and_bounds_content(self):
        repo = Repo()
        self.addCleanup(repo.cleanup)
        v = load_verify()
        v.ROOT = repo.dir
        v.shutil.which = lambda name: "/usr/bin/dotnet"
        v.build = lambda timeout: (True, [])
        v.tests = lambda timeout: (True, {"passed": 1, "failed": 0, "skipped": 0}, [])
        v.digest_sites = lambda: (True, [])
        v.guard = lambda base, timeout=30: ("ok", [])
        repo.write("ValorantApp/App.cs", "class Changed {}\n")
        repo.write("output/base/posts.jsonl", '\n'.join(json.dumps(p) for p in [
            {"text": "unchanged"}, {"text": "old post"}, {"text": "removed"}]))
        repo.write("output/head/posts.jsonl", '\n'.join(json.dumps(p) for p in [
            {"text": "unchanged"}, {"text": "new post " + "x" * 3000}]))
        v.replay = lambda base: (1, "DIFFERENT: posts changed", repo.path("output"))

        result = v.check("full", "develop", True, v.CLI_TIMEOUTS)
        report = v.render("full", "develop", result)
        self.assertIn("| Replay (synthetic DB) | DIFFERENT: posts changed |", report)
        self.assertIn("old post", report)
        self.assertIn("new post", report)
        self.assertIn("removed", report)
        self.assertIn("(no post)", report)
        self.assertIn("(truncated)", report)
        self.assertNotIn("unchanged", report)
        self.assertNotIn("x" * 2001, report)


class SmokeContainerTests(unittest.TestCase):
    """The env-file parser behind tools/agent/smoke_container.py (the rest needs Docker)."""

    def parse(self, text):
        spec = importlib.util.spec_from_file_location("smoke_container", os.path.join(HERE, "smoke_container.py"))
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "x.env")
            with open(path, "w", encoding="utf-8", newline="") as f:
                f.write(text)
            return module.parse_env_file(path)

    def test_parses_plain_quoted_export_and_comment_lines(self):
        values = self.parse('# c\nA=1\nexport B="two"\nC=\n\nD=x=y\n')
        self.assertEqual({"A": "1", "B": "two", "C": "", "D": "x=y"}, values)

    def test_crlf_line_endings_do_not_leak_into_values(self):
        self.assertEqual({"A": "1"}, self.parse("A=1\r\n"))

if __name__ == "__main__":
    unittest.main()
