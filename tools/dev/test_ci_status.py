#!/usr/bin/env python3
from contextlib import redirect_stdout
import importlib.util
import io
import os
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

REPO_ROOT = Path(__file__).resolve().parents[2]
MODULE = Path(__file__).with_name("ci-status.py")
SPEC = importlib.util.spec_from_file_location("ci_status", MODULE)
ci_status = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(ci_status)
AGENT_MODULE = Path(__file__).with_name("agent-test.py")
AGENT_SPEC = importlib.util.spec_from_file_location("agent_test", AGENT_MODULE)
agent_test = importlib.util.module_from_spec(AGENT_SPEC)
AGENT_SPEC.loader.exec_module(agent_test)
MODE_MODULE = Path(__file__).with_name("ci-mode.py")
MODE_SPEC = importlib.util.spec_from_file_location("ci_mode", MODE_MODULE)
ci_mode = importlib.util.module_from_spec(MODE_SPEC)
MODE_SPEC.loader.exec_module(ci_mode)


class AgentTestProgressTests(unittest.TestCase):
    def run_child(self, command, heartbeat=60):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            log = root / "child.log"
            console = io.StringIO()
            with patch.object(agent_test, "ROOT", root), patch.object(agent_test, "HEARTBEAT_SECONDS", heartbeat), redirect_stdout(console):
                code, tail = agent_test.run("synthetic test", command, root, os.environ.copy(), log)
            return code, tail, log.read_text(encoding="utf-8"), console.getvalue()

    def test_heartbeat_keeps_output_private_and_retains_exit_code(self):
        command = [sys.executable, "-u", "-c", "import time; print('synthetic-log-marker'); time.sleep(0.25); raise SystemExit(7)"]
        code, tail, log, console = self.run_child(command, heartbeat=0.02)
        self.assertEqual(code, 7)
        self.assertIn("synthetic-log-marker", tail)
        self.assertIn("synthetic-log-marker", log)
        self.assertNotIn("synthetic-log-marker", console)
        self.assertIn("Still running synthetic test;", console)
        self.assertIn("unchanged for", console)
        self.assertIn("Completed synthetic test; exit 7;", console)

    def test_quick_success_preserves_command_output(self):
        code, tail, log, console = self.run_child([sys.executable, "-c", "print('done')"])
        self.assertEqual(code, 0)
        self.assertEqual(tail, "done")
        self.assertEqual(log, "done\n")
        self.assertIn("Completed synthetic test; exit 0;", console)

    def test_missing_executable_retains_launch_error(self):
        code, tail, log, console = self.run_child(["./missing-synthetic-executable"])
        self.assertEqual(code, 127)
        self.assertIn("Could not start command:", log)
        self.assertIn("Could not start command:", tail)
        self.assertIn("Completed synthetic test; exit 127;", console)


class AgentTestRefResolutionTests(unittest.TestCase):
    def test_short_commit_and_branch_refs_check_out_as_detached_commits(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory)
            subprocess.run(["git", "init", "--quiet", "-b", "main"], cwd=repo, check=True)
            subprocess.run(["git", "config", "user.name", "CI test"], cwd=repo, check=True)
            subprocess.run(["git", "config", "user.email", "ci@example.invalid"], cwd=repo, check=True)
            (repo / "marker").write_text("requested commit\n", encoding="utf-8")
            subprocess.run(["git", "add", "marker"], cwd=repo, check=True)
            subprocess.run(["git", "commit", "--quiet", "-m", "requested commit"], cwd=repo, check=True)
            full_sha = subprocess.run(
                ["git", "rev-parse", "HEAD"], cwd=repo, check=True, capture_output=True, text=True
            ).stdout.strip()
            subprocess.run(["git", "branch", "requested"], cwd=repo, check=True)

            for ref in (full_sha[:10], "requested"):
                with self.subTest(ref=ref):
                    result = subprocess.run(
                        [sys.executable, str(Path(__file__).with_name("resolve-agent-test-ref.py")), ref],
                        cwd=repo,
                        check=False,
                        capture_output=True,
                        text=True,
                    )
                    self.assertEqual(result.returncode, 0, result.stderr)
                    actual = subprocess.run(
                        ["git", "rev-parse", "HEAD"], cwd=repo, check=True, capture_output=True, text=True
                    ).stdout.strip()
                    self.assertEqual(actual, full_sha)
                    self.assertEqual(
                        subprocess.run(
                            ["git", "symbolic-ref", "-q", "HEAD"], cwd=repo, check=False, capture_output=True
                        ).returncode,
                        1,
                        "the requested commit must be checked out detached",
                    )

        workflow = (REPO_ROOT / ".github/workflows/agent-test.yml").read_text(encoding="utf-8")
        self.assertIn("fetch-depth: 0", workflow)
        self.assertIn('python3 tools/dev/resolve-agent-test-ref.py "$TEST_REF"', workflow)


class WindowsAndPrePushCoverageTests(unittest.TestCase):
    def test_required_ci_pre_push_toolchain_and_windows_character_entry(self):
        ci = (REPO_ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        windows = (REPO_ROOT / ".github/workflows/ci-windows.yml").read_text(encoding="utf-8")
        pre_push = (REPO_ROOT / "tools/dev/check-all.sh").read_text(encoding="utf-8")
        fixture_test = (REPO_ROOT / "tools/headless-client/tests/test_marshal_golden.py").read_text(encoding="utf-8")

        self.assertIn('RUST_TOOLCHAIN: "1.94.1"', ci)
        self.assertIn('RUST_TOOLCHAIN: "1.94.1"', windows)
        self.assertIn('TOOLCHAIN="${RUST_TOOLCHAIN:-1.94.1}"', pre_push)
        self.assertIn("Verify global.json SDK selection", windows)
        self.assertIn("tools/windows/start-server.ps1", windows)
        self.assertIn("tests/test_login_to_character.py", windows)
        self.assertIn('read_text(encoding="utf-8")', fixture_test)


class WorkflowDispatchTests(unittest.TestCase):
    def test_nightly_dispatch_sends_no_workflow_inputs(self):
        args = SimpleNamespace(workflow="ci-nightly.yml", ref="main", jobs="all", test_file="all")
        with patch.object(ci_status, "request", return_value=(204, b"", {})) as request:
            ci_status.dispatch(args, "token")
        request.assert_called_once_with(
            "/actions/workflows/ci-nightly.yml/dispatches",
            "token",
            method="POST",
            body={"ref": "main", "inputs": {}},
        )


class FailureParsingTests(unittest.TestCase):
    def test_pytest_failure_name_and_section_tail(self):
        log = """=================================== FAILURES ===================================
________________ test_character_walk __________________
assert actual == expected
E AssertionError: state differs
=========================== short test summary info ============================
FAILED tests/test_walk.py::test_character_walk - AssertionError
"""
        name = "tests/test_walk.py::test_character_walk"
        self.assertEqual(ci_status.parse_test_failures(log), [name])
        self.assertIn("AssertionError", "\n".join(ci_status.failure_log_tail(log, name)))

    def test_pytest_failure_heading_without_summary_name(self):
        log = """=================================== FAILURES ===================================
________________ test_character_walk _________________
E AssertionError: state differs
"""
        name = "test_character_walk"
        self.assertEqual(ci_status.parse_test_failures(log), [name])
        self.assertIn("AssertionError", "\n".join(ci_status.failure_log_tail(log, name)))

    def test_dotnet_failure_name_and_timestamped_tail(self):
        log = """2026-10-23T08:18:12.0707975Z \x1b[36;1m  Failed Eve.Host.Tests.RpcFuzzTests.Hostile_method_is_refused [27 ms]\x1b[0m
2026-10-23T08:18:12.0708907Z Error Message:
2026-10-23T08:18:12.0709557Z PAPERDOLL_ARGUMENT_INVALID
"""
        name = "Eve.Host.Tests.RpcFuzzTests.Hostile_method_is_refused"
        self.assertEqual(ci_status.parse_test_failures(log), [name])
        self.assertIn("PAPERDOLL_ARGUMENT_INVALID", "\n".join(ci_status.failure_log_tail(log, name)))

    def test_rust_failure_name_and_output_tail(self):
        log = """test eve_marshal::decoder_rejects_bad_tag ... FAILED
failures:

---- eve_marshal::decoder_rejects_bad_tag stdout ----
bad tag 99
failures:
    eve_marshal::decoder_rejects_bad_tag
"""
        name = "eve_marshal::decoder_rejects_bad_tag"
        self.assertEqual(ci_status.parse_test_failures(log), [name])
        self.assertIn("bad tag 99", "\n".join(ci_status.failure_log_tail(log, name)))

    def test_agent_report_name_and_timestamped_tail(self):
        log = """2026-10-23T08:18:12.0707975Z Agent test summary
2026-10-23T08:18:12.0708907Z [agent-test failure] Skills.Training_speed
2026-10-23T08:18:12.0709557Z Expected 1200000, received 20.
2026-10-23T08:18:12.0710168Z   at TrainingSpeedTest.cs:42
"""
        name = "Skills.Training_speed"
        self.assertEqual(ci_status.parse_test_failures(log), [name])
        tail = "\n".join(ci_status.failure_log_tail(log, name))
        self.assertIn("Expected 1200000, received 20.", tail)
        self.assertIn("TrainingSpeedTest.cs:42", tail)

    def test_success_log_has_no_failure_names(self):
        self.assertEqual(ci_status.parse_test_failures("test ok ... ok\nPassed! 1, Failed: 0"), [])

    def test_trx_result_counts_and_test_message(self):
        report = Path(__file__).with_name("ci-status-sample.trx")
        report.write_text("""<TestRun><ResultSummary><Counters executed="1" passed="0" notExecuted="1" /></ResultSummary>
<Results><UnitTestResult outcome="Failed" testName="Example.TrainingSpeed"><Output><ErrorInfo><Message>expected fast speed</Message><StackTrace>at Test.cs:9</StackTrace></ErrorInfo></Output></UnitTestResult></Results></TestRun>""", encoding="utf-8")
        try:
            self.assertEqual(agent_test.trx_results(report), (1, 0, 1, [("Example.TrainingSpeed", "expected fast speed\nat Test.cs:9")]))
        finally:
            report.unlink(missing_ok=True)

    def test_live_selection_accepts_only_test_files(self):
        files, slow = agent_test.live_files_for("test_login_to_character.py")
        self.assertEqual(files, ["test_login_to_character.py"])
        self.assertFalse(slow)
        slow_files, slow = agent_test.live_files_for("slow")
        self.assertIn("test_login_to_character.py", slow_files)
        self.assertTrue(slow)
        with self.assertRaises(ValueError):
            agent_test.live_files_for("../ci-status.py")

    def test_trigger_modes_restore_nightly_and_reusable_events(self):
        with tempfile.TemporaryDirectory() as directory:
            workflows = Path(directory)
            paths = []
            for name in ("ci-nightly.yml", "live-slow.yml"):
                target = workflows / name
                shutil.copy2(ci_mode.WORKFLOWS / name, target)
                paths.append(target)
            for path in paths:
                ci_mode.rewrite(path, "manual")
            nightly = (workflows / "ci-nightly.yml").read_text(encoding="utf-8")
            live = (workflows / "live-slow.yml").read_text(encoding="utf-8")
            self.assertNotIn("  schedule:", nightly)
            self.assertIn("  workflow_dispatch:", nightly)
            self.assertIn("  workflow_call:\n    inputs:\n      test_file:", live)
            for path in paths:
                ci_mode.rewrite(path, "auto")
            nightly = (workflows / "ci-nightly.yml").read_text(encoding="utf-8")
            self.assertIn("- cron: '0 4 * * *'", nightly)
            self.assertFalse(ci_mode.rewrite(workflows / "ci-nightly.yml", "auto"))


class LiveSlowMatrixTests(unittest.TestCase):
    def test_every_live_file_runs_once_and_every_test_of_a_split_file_is_in_one_job(self):
        script = Path(__file__).with_name("live-slow-matrix.py")
        run = subprocess.run([sys.executable, str(script), "all"], check=True, stdout=subprocess.PIPE, text=True)
        jobs = json.loads(run.stdout)
        self.assertEqual(len({job["name"] for job in jobs}), len(jobs))
        self.assertEqual(len({job["log"] for job in jobs}), len(jobs))
        self.assertLess(len(jobs), 256, "GitHub takes at most 256 jobs of a matrix")
        workflow = (REPO_ROOT / ".github/workflows/live-slow.yml").read_text(encoding="utf-8")
        listed = [line.strip("- ") for line in workflow.splitlines() if line.startswith("          - test_")]
        self.assertEqual(sorted({job["name"].split(",")[0] for job in jobs}), sorted(listed))
        for file in {job["name"].split(",")[0] for job in jobs if ", " in job["name"]}:
            of_file = [job for job in jobs if job["name"].split(",")[0] == file]
            if file == "test_arc29_walk.py":
                parts = [job["environment"].rsplit("ARC29_PART=", 1)[1] for job in of_file]
                self.assertEqual(parts, [f"{part}/{len(parts)}" for part in range(1, len(parts) + 1)])
                continue
            path = f"tools/headless-client/tests/{file}"
            named = [target.split("::")[1] for job in of_file for target in job["targets"].split() if target.startswith(f"{path}::")]
            self.assertEqual(len(set(named)), len(named))
            rest = [job for job in of_file if path in job["targets"].split()]
            self.assertEqual(len(rest), 1, f"{file} needs one job that runs what the others do not name")
            self.assertEqual(sorted(target.split("::")[1] for target in rest[0]["targets"].split() if target.startswith("--deselect=")), sorted(named))


if __name__ == "__main__":
    unittest.main()
