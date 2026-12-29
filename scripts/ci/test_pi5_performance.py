import fcntl
import io
import json
import math
import os
import signal
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from contextlib import contextmanager, redirect_stdout, suppress
from pathlib import Path
from unittest.mock import patch

from pi5_performance import (
    JOB_RESERVE_SECONDS, JOB_SECONDS, Run, compare, evaluate, load_baseline, main, measure,
    performance_projects, read_trx, ticks,
)


TEST_ID = "01234567-89ab-cdef-0123-456789abcdef"
TEST_RESULT = f'<UnitTestResult testId="{TEST_ID}" outcome="Passed" duration="00:00:00.2500000" />'
TEST_DEFINITION = f'<UnitTest id="{TEST_ID}"><TestMethod className="Suite.Measurements" name="Measured" /></UnitTest>'
CUTOFF_TEST_STARTS = (300.2, math.nextafter(1024.0, math.inf))


def trx_document(results, definitions=TEST_DEFINITION):
    return f"""
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>{results}</Results>
  <TestDefinitions>{definitions}</TestDefinitions>
</TestRun>
"""


class RegressionTests(unittest.TestCase):
    def test_strict_twenty_percent_threshold(self):
        names = ("faster", "equal", "at limit", "over limit")
        measured = dict(zip(names, [91, 100, 120, 121], strict=True))
        rows = compare(measured, {name: [100] for name in names})
        self.assertEqual([rows[name]["status"] for name in names],
                         ["accepted", "accepted", "accepted", "regressed"])
        self.assertEqual(rows["over limit"]["changePercent"], 21)

    def test_rolling_median_uses_only_prior_observations(self):
        self.assertEqual(compare({"case": 122}, {"case": [101, 102]})["case"]["baselineTicks"], 101.5)
        self.assertEqual(compare({"case": 122}, {"case": [101, 102]})["case"]["status"], "regressed")
        self.assertEqual(compare({"case": 120}, {"case": [100, 110, 100, 500, 90]})["case"]["status"],
                         "accepted")

    def test_cold_start_rollover_and_regression_preserve_accepted_history(self):
        with tempfile.TemporaryDirectory() as directory:
            baseline = Path(directory, "cache", "baseline.json")
            report = Path(directory, "evidence", "comparison.json")
            self.assertEqual(evaluate({"first": 100}, baseline, Run(report)), 0)
            self.assertEqual(load_baseline(baseline), {"first": [100]})
            self.assertEqual(json.loads(report.read_text())["cases"]["first"]["status"], "seeded")

            for value in (101, 102, 103, 104, 105):
                self.assertEqual(evaluate({"first": value, "added": 200}, baseline, Run(report)), 0)
            self.assertEqual(load_baseline(baseline), {"first": [101, 102, 103, 104, 105], "added": [200] * 5})

            prior = baseline.read_bytes()
            self.assertEqual(evaluate({"first": 124, "added": 198}, baseline, Run(report)), 1)
            self.assertEqual(baseline.read_bytes(), prior)
            self.assertEqual(json.loads(report.read_text())["cases"]["first"]["baselineTicks"], 103)

            self.assertEqual(evaluate({"first": 99}, baseline, Run(report)), 0)
            self.assertEqual(load_baseline(baseline), {"first": [102, 103, 104, 105, 99]})

    def test_corrupt_history_is_an_error(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory, "baseline.json")
            for content in ('{"version":0}', '{"version":1,"history":{"case":[0]}}',
                            '{"version":1,"history":{"case":[true]}}', '{"version":1,"history":{}}'):
                with self.subTest(content=content):
                    path.write_text(content)
                    with self.assertRaises(ValueError):
                        load_baseline(path)

    def test_report_records_the_cache_restore_outcome_and_matched_key(self):
        cache_key = "skymonitor-development-v1-pi5-performance-v1-123-1"
        with tempfile.TemporaryDirectory() as directory:
            baseline = Path(directory, "baseline.json")
            report = Path(directory, "comparison.json")
            for outcome, key in (("", ""), ("skipped", ""), ("success", ""), ("success", cache_key)):
                with self.subTest(outcome=outcome, key=key), patch.dict("os.environ", {
                    "PI5_CACHE_MATCHED_KEY": key, "PI5_CACHE_RESTORE_OUTCOME": outcome,
                }):
                    self.assertEqual(evaluate({"case": 100}, baseline, Run(report)), 0)
                    self.assertEqual(json.loads(report.read_text())["baselineCache"], {
                        "matchedKey": key or None, "restoreOutcome": outcome or None,
                    })


class TrxTests(unittest.TestCase):
    def test_durations_in_ticks(self):
        self.assertEqual(ticks("00:00:01.0023456"), 10_023_456)
        self.assertEqual(ticks("1.02:03:04.5"), 937_845_000_000)
        for duration in ("", "00:00:00", "00:60:00.1", "00:00:00.01234567"):
            with self.subTest(duration=duration), self.assertRaises(ValueError):
                ticks(duration)

    def test_requires_complete_passing_results_and_stable_case_identity(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory, "results.trx")
            path.write_text(trx_document(TEST_RESULT))
            self.assertEqual(read_trx(path, "Project", 1), {f"Project/Suite.Measurements.Measured [{TEST_ID}]": 2_500_000})
            with self.assertRaises(ValueError):
                read_trx(path, "Project", 2)
            path.write_text(trx_document(TEST_RESULT.replace("Passed", "NotExecuted")))
            with self.assertRaises(ValueError):
                read_trx(path, "Project", 1)
            path.write_text(trx_document(TEST_RESULT * 2))
            with self.assertRaises(ValueError):
                read_trx(path, "Project", 2)

    def test_missing_and_empty_trx_ids_raise_reportable_errors(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory, "results.trx")
            for test_id in (None, "", " "):
                with self.subTest(test_id=test_id):
                    result_id = "" if test_id is None else f' testId="{test_id}"'
                    definition_id = "" if test_id is None else f' id="{test_id}"'
                    result = TEST_RESULT.replace(f' testId="{TEST_ID}"', result_id)
                    definition = TEST_DEFINITION.replace(f' id="{TEST_ID}"', definition_id)
                    path.write_text(trx_document(result, definition))
                    with self.assertRaisesRegex(ValueError, "malformed test definition id"):
                        read_trx(path, "Project", 1)
                    path.write_text(trx_document(result))
                    with self.assertRaisesRegex(ValueError, "missing a valid test definition"):
                        read_trx(path, "Project", 1)


class TrialTests(unittest.TestCase):
    def test_discovery_matrix_selects_performance_projects_without_count_inventories(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            project = Path("tests/Fixture.Performance.Tests/Fixture.Performance.Tests.csproj")
            (root / project).parent.mkdir(parents=True)
            (root / project).touch()
            matrix = root / "discovery.tsv"
            matrix.write_text(f"Unit\t{project}\t4\nPerformance\t{project}\t2\n")
            self.assertEqual(list(performance_projects(root, matrix)), [(root / project, 2)])
            matrix.write_text(f"Unit\t{project}\t4\nPerformance\t{project}\t0\n")
            self.assertEqual(list(performance_projects(root, matrix)), [])
            for rows in (
                f"Performance\t{project}\t1\nPerformance\t{project}\t2\n",
                f"Performance\t{project}\t-1\n",
                f"Performance\t../{project}\t2\n",
            ):
                with self.subTest(rows=rows):
                    matrix.write_text(rows)
                    with self.assertRaisesRegex(ValueError, "Invalid or duplicate Performance discovery row"):
                        list(performance_projects(root, matrix))

    def test_fresh_run_builds_before_discovery_and_rejects_partial_discovery(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            scratch = root / "raw"
            actions = []

            def run(command, *, stdout, **_):
                actions.append(command[1])
                if command[1] == "build":
                    self.assertEqual(command[2:], ["HVO.SkyMonitor.v9.slnx", "--configuration", "Release", "-warnaserror"])
                    return 0
                self.assertEqual(command[1], "run")
                stdout.write("Performance\ttests/Fixture.Tests/Fixture.Tests.csproj\t1\n")
                return 1

            with (patch("pi5_performance.REPO_ROOT", root),
                  patch.object(Run, "verify_revision"),
                  patch.object(Run, "command", side_effect=run)):
                with self.assertRaisesRegex(ValueError, "Performance discovery failed"):
                    measure(scratch, no_build=False, run=Run(root / "comparison.json"))
            self.assertEqual(actions, ["build", "run"])

    def test_failed_trial_reports_its_case_to_stdout_log_and_artifact(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            scratch = root / "raw"
            baseline = root / "baseline.json"
            report = root / "comparison.json"
            project = root / "tests/Fixture.Performance.Tests/Fixture.Performance.Tests.csproj"
            project.parent.mkdir(parents=True)
            project.touch()
            trx = scratch / project.stem / "sample-1.trx"
            baseline.write_text('{"version":1,"history":{"case":[100]}}')
            before = baseline.read_bytes()

            def run_test(command, *, stdout, **_):
                if command[1] == "run":
                    self.assertEqual(command[-2:], ["--", "--emit-matrix"])
                    stdout.write(f"Performance\t{project.relative_to(root)}\t1\n")
                    return 0
                self.assertEqual(command[1:3], ["test", str(project)])
                self.assertIn("--no-build", command)
                self.assertIn("TestCategory=Performance", command)
                result = TEST_RESULT.replace('outcome="Passed"', 'outcome="Failed" testName="Raw display text"')
                trx.write_text(trx_document(result))
                return 1

            stdout = io.StringIO()
            with (patch("pi5_performance.REPO_ROOT", root),
                  patch.object(Run, "verify_revision"),
                  patch.object(Run, "command", side_effect=run_test),
                  patch.dict("os.environ", {"PI5_CACHE_MATCHED_KEY": "prior-key", "PI5_CACHE_RESTORE_OUTCOME": "success"}),
                  redirect_stdout(stdout)):
                self.assertEqual(main([str(scratch), str(baseline), str(report), "--no-build"]), 1)

            artifact = json.loads(report.read_text())
            for evidence in (stdout.getvalue(), trx.with_suffix(".log").read_text(), artifact["error"]):
                self.assertIn(f"{project.stem} Performance trial 1 failed (exit 1)", evidence)
                self.assertIn(f"Suite.Measurements.Measured (testId={TEST_ID}, outcome=Failed)", evidence)
                self.assertNotIn("Raw display text", evidence)
            self.assertEqual(artifact["baselineCache"], {"matchedKey": "prior-key", "restoreOutcome": "success"})
            self.assertEqual(baseline.read_bytes(), before)

    def test_even_trial_counts_are_rejected_before_they_can_write_a_baseline(self):
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory, "raw")
            for count in (0, 2):
                with self.subTest(count=count), patch("pi5_performance.SAMPLES_PER_RUN", count):
                    with self.assertRaisesRegex(ValueError, "positive odd integer"):
                        measure(scratch, no_build=True, run=Run(scratch / "comparison.json"))
            self.assertFalse(scratch.exists())


class ProgressTests(unittest.TestCase):
    project = Path("tests/Fixture.Performance.Tests/Fixture.Performance.Tests.csproj")
    case = f"{project.stem}/Suite.Measurements.Measured [{TEST_ID}]"
    cutoff = JOB_SECONDS - JOB_RESERVE_SECONDS

    def setUp(self):
        self.create_fixture()

    def create_fixture(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.baseline = self.root / "baseline.json"
        self.report = self.root / "comparison.json"
        self.lock = self.root / "heavy.lock"
        self.scratch = self.root / "raw"
        self.script = self.root / "scripts/ci/pi5_performance.py"
        self.script.parent.mkdir(parents=True)
        shutil.copyfile(Path(__file__).with_name(self.script.name), self.script)
        (self.root / self.project).parent.mkdir(parents=True)
        (self.root / self.project).touch()
        self.baseline.write_text(json.dumps({"version": 1, "history": {self.case: [2_500_000]}}))
        self.prior = self.baseline.read_bytes()

        home = self.root / "home"
        home.mkdir()
        self.env = {
            "PATH": f"{self.root}{os.pathsep}{os.defpath}", "HOME": str(home),
            "XDG_CONFIG_HOME": str(home), "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_CONFIG_GLOBAL": os.devnull, "LC_ALL": "C",
            "TMPDIR": str(self.root), "TMP": str(self.root), "TEMP": str(self.root),
        }
        self.git("init", "--quiet", "--template=", "--object-format=sha1")
        self.git("add", "scripts", "tests")
        self.git("commit", "--quiet", "-m", "Fixture initial")
        previous = self.git("rev-parse", "HEAD").strip()
        self.git("commit", "--quiet", "--allow-empty", "-m", "Fixture checkout")
        revision = self.git("rev-parse", "HEAD").strip()
        self.env.update({
            "GITHUB_SHA": revision, "FIXTURE_PREVIOUS": previous, "FIXTURE_MODE": "complete",
        })

        dotnet = self.root / "dotnet"
        matrix_row = f"Performance\t{self.project}\t1"
        dotnet.write_text(f"""#!{sys.executable}
import os
import signal
import subprocess
import sys
import time
from pathlib import Path

def hang():
    child = subprocess.Popen(["sleep", "12"])
    def stopped(signum, frame):
        Path("child-exit").write_text(str(child.wait(timeout=1)))
        sys.exit(143)
    signal.signal(signal.SIGTERM, stopped)
    Path("trial-ready").touch()
    time.sleep(12)
    child.wait(timeout=1)
    sys.exit(99)

def leave_child():
    code = '''
import fcntl, signal, sys, time
from pathlib import Path
def stopped(signum, frame):
    with Path("heavy.lock").open("rb") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            Path("child-exit").write_text("terminated with collector lock held")
    if os.environ["FIXTURE_MODE"] == "launcher-stubborn":
        return
    sys.exit(143)
import os
signal.signal(signal.SIGTERM, stopped)
Path("child-ready").touch()
time.sleep(8)
'''
    child = subprocess.Popen([sys.executable, "-c", code])
    Path("child-pid").write_text(str(child.pid))
    until = time.monotonic() + 5
    while not Path("child-ready").exists() and time.monotonic() < until:
        time.sleep(0.01)
    sys.exit(9)

action = sys.argv[1]
mode = os.environ["FIXTURE_MODE"]
if action == "build":
    if mode == "build-hang":
        hang()
    print("Fixture build")
elif action == "run":
    print({matrix_row!r})
else:
    assert action == "test"
    output = Path(sys.argv[sys.argv.index("--results-directory") + 1])
    name = sys.argv[-1].removeprefix("trx;LogFileName=")
    result = {trx_document(TEST_RESULT)!r}
    if name == "sample-2.trx" and mode == "different-case":
        result = result.replace("Measured", "Other")
    (output / name).write_text(result)
    if name == "sample-2.trx" and mode == "failed":
        sys.exit(9)
    if name == "sample-2.trx" and mode in ("different-revision", "revision-at-cutoff"):
        subprocess.run(["git", "update-ref", "HEAD", os.environ["FIXTURE_PREVIOUS"]], check=True)
    if name == "sample-2.trx" and mode.startswith("launcher-"):
        leave_child()
    if name == "sample-3.trx" and mode in ("hang", "deadline-then-signal"):
        hang()
""")
        dotnet.chmod(0o700)

    def git(self, *args):
        return subprocess.check_output(
            ["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
             "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", *args],
            cwd=self.root, env=self.env, stderr=subprocess.PIPE, text=True, timeout=8,
        )

    @contextmanager
    def launch(self, mode, setup_seconds=0, *, clock_start=0.0):
        start = time.monotonic() - setup_seconds
        # Only the budget clock advances on a fixture event. Child waits,
        # shutdown grace and the test watchdog continue to use real time.
        wrapper = """
import ctypes, os, select, signal, sys, time
from contextlib import suppress
from pathlib import Path
import pi5_performance as pi

mode = os.environ["FIXTURE_MODE"]
clock_start = float(sys.argv.pop(1))
real_start = float(sys.argv[sys.argv.index("--job-start") + 1])
cutoff_elapsed = None
shutdown_started = Path("shutdown-started")
def budget_clock():
    global cutoff_elapsed
    elapsed = time.monotonic() - real_start
    if cutoff_elapsed is None and Path("cutoff").exists():
        cutoff_elapsed = elapsed
    if cutoff_elapsed is not None:
        # Cross the unrounded deadline on the first read while retaining
        # exactly the cutoff in the millisecond-resolution report.
        elapsed = pi.JOB_SECONDS - pi.JOB_RESERVE_SECONDS + 1 / 4096 + (elapsed - cutoff_elapsed)
    # Separate the two stop timestamps without waiting for the clock.
    later_signal_offset = 2 if mode == "deadline-then-signal" and shutdown_started.exists() else 0
    return clock_start + elapsed + later_signal_offset

class FixtureRun(pi.Run):
    clock = staticmethod(budget_clock)

    def __init__(self, report, job_start):
        if job_start != real_start:
            raise AssertionError(f"main forwarded job-start {job_start!r}, expected CLI marker {real_start!r}")
        # Rebase only after verifying the production marker handoff.
        super().__init__(report, clock_start)

pi.Run = FixtureRun
if mode.startswith("launcher-"):
    # Reap the deliberately orphaned fixture child inside this disposable
    # collector process, even on hosts with a non-reaping container init.
    assert ctypes.CDLL(None).prctl(36, 1, 0, 0, 0) == 0  # PR_SET_CHILD_SUBREAPER
    stop = pi.stop_process_group
    def reap(process):
        poll = process.poll
        def poll_and_reap():
            result = poll()
            pid = int(Path("child-pid").read_text())
            with suppress(ChildProcessError):
                child, status = os.waitpid(pid, os.WNOHANG)
                if child:
                    Path("child-status").write_text(str(os.waitstatus_to_exitcode(status)))
            return result
        process.poll = poll_and_reap
        return stop(process)
    pi.stop_process_group = reap
    if mode == "launcher-signaled":
        waitid = os.waitid
        def signal_at_exit(*args):
            status = waitid(*args)
            if status is not None and status.si_code == os.CLD_EXITED and status.si_status == 9:
                signal.raise_signal(signal.SIGINT)
            return status
        os.waitid = signal_at_exit
elif mode == "deadline-then-signal":
    ready, notified = os.pipe()
    request_stop = pi.Run.request_stop
    wait_for_group = pi.wait_for_group
    def notify_after_signal(run, signum, frame):
        request_stop(run, signum, frame)
        Path("later-signal-time").write_text(str(run.elapsed()))
        os.write(notified, b"1")
    def wait_after_term(process, seconds):
        # The real stop helper has sent TERM to the process group. Keep
        # cleanup open until the parent test has sent SIGINT to this collector.
        if not shutdown_started.exists():
            shutdown_started.touch()
            assert select.select([ready], [], [], 6)[0], "Collector did not receive the later signal"
        return wait_for_group(process, seconds)
    pi.Run.request_stop = notify_after_signal
    pi.wait_for_group = wait_after_term
elif mode == "revision-at-cutoff":
    verify = pi.Run.verify_revision
    def cutoff_at_verification(run):
        if run.phase.endswith("trial 2"):
            Path("cutoff").touch()
        verify(run)
    pi.Run.verify_revision = cutoff_at_verification
elif mode == "publication-signal":
    sigmask = signal.pthread_sigmask
    def stop_at_publication(how, mask):
        previous = sigmask(how, mask)
        if how == signal.SIG_BLOCK:
            signal.raise_signal(signal.SIGTERM)
        return previous
    signal.pthread_sigmask = stop_at_publication
elif mode in ("baseline-failure", "report-failure"):
    replace = Path.replace
    def fail_publication(path, destination):
        if ((mode == "baseline-failure" and destination == Path(sys.argv[2])) or
            (mode == "report-failure" and destination == Path(sys.argv[3]) and
             '"status": "accepted"' in path.read_text())):
            raise OSError("Fixture publication failed")
        return replace(path, destination)
    Path.replace = fail_publication
sys.exit(pi.main())
"""
        process = subprocess.Popen(
            [sys.executable, "-B", "-c", wrapper, str(clock_start), str(self.scratch), str(self.baseline), str(self.report),
             "--job-start", str(start), "--lock", str(self.lock)],
            cwd=self.root, env={**self.env, "FIXTURE_MODE": mode, "PYTHONPATH": str(self.script.parent)},
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
        )
        try:
            yield process
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.communicate(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=2)
            process.stdout.close()

    def wait_for(self, process, marker):
        until = time.monotonic() + 6
        while not marker.exists() and process.poll() is None and time.monotonic() < until:
            time.sleep(0.02)
        self.assertTrue(marker.exists(), f"Fixture did not reach {marker.name}")

    def finish(self, process, status, code, *, timeout=6):
        output, _ = process.communicate(timeout=timeout)
        self.assertEqual(process.returncode, code, output)
        report = json.loads(self.report.read_text())
        self.assertEqual(report["status"], status, report)
        self.assertEqual(report["complete"], status == "accepted", report)
        self.assertEqual(report["revision"], self.env["GITHUB_SHA"] if report["phase"] != "lock wait" else None)
        return report

    def assert_trials(self, report, count):
        self.assertEqual(report["projects"], {self.project.stem: 1})
        self.assertEqual(report["samplesPerProject"], 3)
        self.assertEqual(report["expectedTrials"], 3)
        self.assertEqual(report["completedTrials"], count)
        self.assertEqual([trial["trial"] for trial in report["trials"]], list(range(1, count + 1)))
        for trial in report["trials"]:
            self.assertEqual(trial["cases"], {self.case: 2_500_000})

    def test_complete_trials_update_baseline_and_report_all_results(self):
        with self.launch("complete") as process:
            report = self.finish(process, "accepted", 0)
        self.assert_trials(report, 3)
        self.assertEqual(report["cases"][self.case]["status"], "accepted")
        self.assertEqual(load_baseline(self.baseline), {self.case: [2_500_000, 2_500_000]})

    def test_cutoff_checkpoints_partial_trials_stops_children_and_allows_next_attempt(self):
        with self.launch("hang") as process:
            self.wait_for(process, self.root / "trial-ready")
            (self.root / "cutoff").touch()
            report = self.finish(process, "deadline", 1)
        self.assert_trials(report, 2)
        self.assertEqual(report["cutoffSeconds"], self.cutoff)
        self.assertGreaterEqual(report["stopRequestedSeconds"], self.cutoff)
        self.assertLess(report["elapsedSeconds"], JOB_SECONDS)
        self.assertLess(report["processCleanupSeconds"], 4.5)
        self.assertEqual((self.root / "child-exit").read_text(), str(-signal.SIGTERM))
        self.assertEqual(self.baseline.read_bytes(), self.prior)

        (self.root / "cutoff").unlink()
        self.scratch = self.root / "retry-raw"
        with self.launch("complete") as process:
            self.assert_trials(self.finish(process, "accepted", 0), 3)
        self.assertEqual(load_baseline(self.baseline), {self.case: [2_500_000, 2_500_000]})

    def test_external_signal_is_distinct_and_preserves_checkpoints_and_baseline(self):
        with self.launch("hang") as process:
            self.wait_for(process, self.root / "trial-ready")
            live_report = json.loads(self.report.read_text())
            process.send_signal(signal.SIGINT)
            report = self.finish(process, "external_termination", 1)
        self.assertEqual(live_report["status"], "in_progress")
        self.assert_trials(live_report, 2)
        self.assert_trials(report, 2)
        self.assertIn("Received SIGINT", report["error"])
        self.assertGreaterEqual(report["stopRequestedSeconds"], report["phaseStartsSeconds"][report["phase"]])
        self.assertLessEqual(report["stopRequestedSeconds"], report["elapsedSeconds"])
        self.assertEqual((self.root / "child-exit").read_text(), str(-signal.SIGTERM))
        self.assertEqual(self.baseline.read_bytes(), self.prior)

    def test_later_signal_keeps_the_cutoff_time_and_reason_during_cleanup(self):
        for start in CUTOFF_TEST_STARTS:
            with self.subTest(start=start):
                self.create_fixture()
                with self.launch("deadline-then-signal", clock_start=start) as process:
                    self.wait_for(process, self.root / "trial-ready")
                    (self.root / "cutoff").touch()
                    self.wait_for(process, self.root / "shutdown-started")
                    with self.lock.open("rb") as lock:
                        with self.assertRaises(BlockingIOError):
                            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    process.send_signal(signal.SIGINT)
                    report = self.finish(process, "deadline", 1)
                self.assert_trials(report, 2)
                self.assertIn("Controlled stop", report["error"])
                self.assertEqual(report["stopRequestedSeconds"], self.cutoff)
                signal_time = float((self.root / "later-signal-time").read_text())
                self.assertGreaterEqual(signal_time, self.cutoff + 2)
                self.assertGreaterEqual(report["elapsedSeconds"], signal_time)
                self.assertLess(report["elapsedSeconds"], JOB_SECONDS)
                self.assertLess(report["processCleanupSeconds"], 4.5)
                self.assertEqual((self.root / "child-exit").read_text(), str(-signal.SIGTERM))
                with self.lock.open("rb") as lock:
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                self.assertEqual(self.baseline.read_bytes(), self.prior)

    def test_setup_and_lock_wait_spend_the_same_budget(self):
        with self.lock.open("wb") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            with self.launch("complete", setup_seconds=self.cutoff - 10) as process:
                self.wait_for(process, self.report)
                (self.root / "cutoff").touch()
                report = self.finish(process, "deadline", 1)
        self.assertEqual(report["phase"], "lock wait")
        self.assertGreaterEqual(report["phaseStartsSeconds"]["lock wait"], self.cutoff - 10)
        self.assertFalse(self.scratch.exists())
        self.assertEqual(report["trials"], [])
        self.assertEqual(self.baseline.read_bytes(), self.prior)

    def test_cutoff_stops_build_inside_the_job_budget(self):
        with self.launch("build-hang") as process:
            self.wait_for(process, self.root / "trial-ready")
            (self.root / "cutoff").touch()
            report = self.finish(process, "deadline", 1)
        self.assertEqual(report["phase"], "build")
        self.assertFalse((self.scratch / "discovery.tsv").exists())
        self.assertEqual(report["trials"], [])
        self.assertEqual((self.root / "child-exit").read_text(), str(-signal.SIGTERM))
        self.assertEqual(self.baseline.read_bytes(), self.prior)

    def test_failing_or_inconsistent_trials_never_update_baseline(self):
        for mode, message, count in (
            ("failed", "exit 9", 1),
            ("different-case", "different Performance cases", 1),
            ("different-revision", "expected revision", 1),
        ):
            with self.subTest(mode=mode):
                self.scratch = self.root / mode
                with self.launch(mode) as process:
                    report = self.finish(process, "failed", 1)
                self.assertIn(message, report["error"])
                self.assert_trials(report, count)
                self.assertEqual(self.baseline.read_bytes(), self.prior)

    def test_revision_drift_at_cutoff_preserves_only_verified_trials(self):
        for start in CUTOFF_TEST_STARTS:
            with self.subTest(start=start):
                self.create_fixture()
                with self.launch("revision-at-cutoff", clock_start=start) as process:
                    report = self.finish(process, "deadline", 1)
                self.assert_trials(report, 1)
                self.assertEqual(report["stopRequestedSeconds"], self.cutoff)
                self.assertEqual(self.git("rev-parse", "HEAD").strip(), self.env["FIXTURE_PREVIOUS"])
                self.assertEqual(self.baseline.read_bytes(), self.prior)

    def test_abnormal_launcher_terminates_group_before_unlocking(self):
        for mode, status, child_exit in (
            ("launcher-failed", "failed", 143),
            ("launcher-signaled", "external_termination", 143),
            ("launcher-stubborn", "failed", -signal.SIGKILL),
        ):
            with self.subTest(mode=mode):
                self.scratch = self.root / mode
                for name in ("child-ready", "child-exit", "child-status"):
                    (self.root / name).unlink(missing_ok=True)
                with self.launch(mode) as process:
                    report = self.finish(process, status, 1, timeout=15 if mode == "launcher-stubborn" else 6)
                self.assert_trials(report, 1)
                self.assertIn("SIGINT" if mode == "launcher-signaled" else "exit 9", report["error"])
                self.assertEqual((self.root / "child-exit").read_text(), "terminated with collector lock held")
                self.assertEqual((self.root / "child-status").read_text(), str(child_exit))
                self.assertLess(report["processCleanupSeconds"], 4.5)
                with self.lock.open("rb") as lock:
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                self.assertEqual(self.baseline.read_bytes(), self.prior)

    def test_publication_signal_or_io_failure_preserves_baseline_and_provisional_report(self):
        modes = (("publication-signal", "external_termination"), ("baseline-failure", "failed"),
                 ("report-failure", "failed"))
        for mode, status in modes:
            with self.subTest(mode=mode):
                self.scratch = self.root / mode
                with self.launch(mode) as process:
                    report = self.finish(process, status, 1)
                self.assert_trials(report, 3)
                self.assertEqual(self.baseline.read_bytes(), self.prior)
                self.assertNotIn("cases", report)
                self.assertFalse(list(self.root.glob(".baseline.json.*")))
                self.assertFalse(list(self.root.glob(".comparison.json.*")))

    def test_git_setup_and_descendants_ignore_caller_repository_overrides(self):
        outer = self.root
        index = outer / ".git/index"
        refs = self.git("show-ref")
        head = self.git("rev-parse", "HEAD")
        prior = index.read_bytes()
        with patch.dict(os.environ, {
            "GIT_DIR": str(outer / ".git"), "GIT_WORK_TREE": str(outer),
            "GIT_INDEX_FILE": str(index), "GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "core.bare",
            "GIT_CONFIG_VALUE_0": "true",
        }):
            self.create_fixture()
            with self.launch("different-revision") as process:
                report = self.finish(process, "failed", 1)
            self.assert_trials(report, 1)
            self.assertIn("expected revision", report["error"])
            self.assertEqual(self.git("rev-parse", "HEAD").strip(), self.env["FIXTURE_PREVIOUS"])
        self.assertEqual(index.read_bytes(), prior)
        self.assertEqual(self.git("-C", str(outer), "show-ref"), refs)
        self.assertEqual(self.git("-C", str(outer), "rev-parse", "HEAD"), head)


if __name__ == "__main__":
    unittest.main()
