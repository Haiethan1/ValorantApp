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
        self.repo.replace("ValorantAppTests/FooTests.cs", "            Assert.IsTrue(true);\n", "")
        self.assertEqual(len(self.repo.guard()[1]), 1)

    def test_deleted_test_file_is_one_finding(self):
        os.remove(self.repo.path("ValorantAppTests/FooTests.cs"))
        f = self.repo.guard()[1]
        self.assertEqual(len(f), 1)
        self.assertTrue(f[0]["kind"].startswith("test file deleted (2 tests/rows, 4 assertions)"), f[0]["kind"])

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
        self.v.BASE = "develop"
        self.calls = 0
        self.outcome = "PASS"

        def fake_check(tier, base, do_replay, timeouts):
            self.calls += 1
            rows = [("Build", "PASS"), ("Tests", self.outcome)]
            return self.v.Result(self.outcome, rows, [] if self.outcome == "PASS" else ["Failing tests:", "X"], [])
        self.v.check = fake_check

    def tearDown(self):
        self.repo.cleanup()

    def stop(self, active=False):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = self.v.hook(json.dumps({"stop_hook_active": active}))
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

    def test_gave_up_state_is_not_rerun_on_next_turn(self):
        self.outcome = "FAIL"
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        for i in range(4):
            self.stop(active=i > 0)
        calls = self.calls
        self.assertEqual(self.stop(active=False), 0)
        self.assertEqual(self.calls, calls)
        self.assertIn("NOT verified", self.out)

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
        self.v.BASE = "no-such-ref"
        self.repo.write("ValorantApp/Broken.cs", "class Broken {")
        self.outcome = "FAIL"
        self.assertEqual(self.stop(), 2)

    def test_no_dotnet_allows_with_warning(self):
        self.repo.write("ValorantApp/New.cs", "class New {}")
        self.v.check = lambda *a: self.v.Result("ERROR", [], ["Install the .NET 8 SDK."], [])
        self.assertEqual(self.stop(), 0)
        self.assertIn("NOT verified", self.out)


if __name__ == "__main__":
    unittest.main()
