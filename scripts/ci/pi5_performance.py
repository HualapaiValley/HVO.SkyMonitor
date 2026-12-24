"""Discover Performance cases, then run them and compare their TRX durations."""

import argparse
import fcntl
import json
import os
import re
import signal
import statistics
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET
from contextlib import contextmanager, nullcontext, suppress
from pathlib import Path


SAMPLES_PER_RUN = 3
HISTORY_SIZE = 5
JOB_SECONDS = 30 * 60
# Includes runner setup before the marker and headroom for either the stopped
# or accepted job tail. See the Pi runbook for the historical tradeoff.
JOB_RESERVE_SECONDS = 45
POLL_SECONDS = 0.1
TERMINATION_GRACE_SECONDS = 3
STOP_SIGNALS = (signal.SIGINT, signal.SIGTERM)
NS = {"trx": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
DURATION = re.compile(r"(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?")
TEST_ID = re.compile(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")
TEST_NAME = re.compile(r"[\w.+]+", re.ASCII)
REPO_ROOT = Path(__file__).resolve().parents[2]
AUDIT_PROJECT = "scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj"
PROJECT_NAME = re.compile(r"[A-Za-z0-9]+(?:\.[A-Za-z0-9]+)+")


class RunStopped(ValueError):
    def __init__(self, status, message, requested_seconds):
        super().__init__(message)
        self.status = status
        self.requested_seconds = requested_seconds


class Run:
    clock = staticmethod(time.monotonic)

    def __init__(self, report, job_start=None):
        self.report = report
        self.started = self.clock() if job_start is None else job_start
        self.limit = None if job_start is None else JOB_SECONDS - JOB_RESERVE_SECONDS
        self.phase = "starting"
        self.phase_starts = {self.phase: self.elapsed()}
        self.signal_stop = None
        self.cleanup_seconds = 0.0
        self.revision = None
        self.projects = {}
        self.trials = []

    def elapsed(self):
        return round(self.clock() - self.started, 3)

    def report_data(self, status, *, complete=False, stop=None, **data):
        expected_trials = len(self.projects) * SAMPLES_PER_RUN if self.projects else None
        return dict(
            version=1, baselineCache={
                "matchedKey": os.environ.get("PI5_CACHE_MATCHED_KEY") or None,
                "restoreOutcome": os.environ.get("PI5_CACHE_RESTORE_OUTCOME") or None,
            },
            status=status, complete=complete, revision=self.revision,
            samplesPerProject=SAMPLES_PER_RUN, projects=self.projects, trials=self.trials,
            expectedTrials=expected_trials, completedTrials=len(self.trials),
            phase=self.phase, phaseStartsSeconds=self.phase_starts,
            elapsedSeconds=self.elapsed(), cutoffSeconds=self.limit,
            stopRequestedSeconds=stop.requested_seconds if stop is not None else None,
            processCleanupSeconds=round(self.cleanup_seconds, 3), **data,
        )

    def write(self, status, **data):
        write_json(self.report, self.report_data(status, **data))

    def request_stop(self, signum, _frame):
        if self.signal_stop is None:
            name = signal.Signals(signum).name
            self.signal_stop = RunStopped("external_termination", f"Received {name} during {self.phase}", self.elapsed())

    def check(self, *, check_deadline=True):
        elapsed = self.clock() - self.started
        if self.signal_stop is not None:
            raise self.signal_stop
        if check_deadline and self.limit is not None and elapsed >= self.limit:
            raise RunStopped("deadline", f"Controlled stop at the Pi job cutoff during {self.phase}", round(elapsed, 3))

    def start_phase(self, phase):
        self.phase = phase
        self.phase_starts[phase] = self.elapsed()
        self.write("in_progress")

    @contextmanager
    def lock(self, path):
        if path is None:
            yield
            return
        self.start_phase("lock wait")
        # Hold the existing host lock in the collector only, including while
        # stopping a child. Opening read-only also supports an existing lock
        # file owned by another runner account.
        try:
            lock = path.open("rb")
        except FileNotFoundError:
            lock = path.open("ab")
        with lock:
            while True:
                self.check()
                try:
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    break
                except BlockingIOError:
                    time.sleep(POLL_SECONDS)
            yield

    def command(self, command, *, stdout, stderr):
        self.check()
        process = subprocess.Popen(
            command, cwd=REPO_ROOT, stdout=stdout, stderr=stderr, start_new_session=True,
        )
        try:
            while True:
                self.check()
                # Keep the launcher PID reserved until we have decided whether
                # to signal its group, even if the launcher already exited.
                status = os.waitid(os.P_PID, process.pid, os.WEXITED | os.WNOHANG | os.WNOWAIT)
                if status is not None:
                    break
                time.sleep(POLL_SECONDS)
            if status.si_code == os.CLD_EXITED and status.si_status == 0:
                self.check()
                return process.wait()
        except BaseException as error:
            self.stop(process)
            # The stop that started cleanup already carries its timestamp.
            if not isinstance(error, RunStopped):
                self.check(check_deadline=False)
            raise
        self.stop(process)
        self.check(check_deadline=False)
        return status.si_status if status.si_code == os.CLD_EXITED else -status.si_status

    def stop(self, process):
        started = time.monotonic()
        if not stop_process_group(process):
            print("Pi performance: process group did not exit after shutdown")
        self.cleanup_seconds += time.monotonic() - started

    def verify_revision(self):
        self.check()
        try:
            head = subprocess.check_output(
                ["git", "rev-parse", "--verify", "HEAD"], cwd=REPO_ROOT,
                stderr=subprocess.DEVNULL, text=True, timeout=1,
            ).strip()
        except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
            raise ValueError("Could not verify the Pi measurement checkout") from error
        if not re.fullmatch(r"[0-9a-f]{40}", head) or head != (self.revision or os.environ.get("GITHUB_SHA") or head):
            raise ValueError("Pi measurement checkout does not match the expected revision")
        self.revision = head
        self.check()


def stop_process_group(process):
    # A terminated dotnet launcher can leave testhost or build children alive.
    # Wait on the group before releasing the heavy-work lock.
    with suppress(ProcessLookupError):
        os.killpg(process.pid, signal.SIGTERM)
        if wait_for_group(process, TERMINATION_GRACE_SECONDS):
            return True
        os.killpg(process.pid, signal.SIGKILL)
    return wait_for_group(process, 1)


def wait_for_group(process, seconds):
    until = time.monotonic() + seconds
    while True:
        process.poll()
        try:
            os.killpg(process.pid, 0)
        except ProcessLookupError:
            return True
        remaining = until - time.monotonic()
        if remaining <= 0:
            return False
        time.sleep(min(POLL_SECONDS, remaining))


def ticks(duration):
    match = DURATION.fullmatch(duration)
    if not match:
        raise ValueError("Invalid TRX duration")
    days, hours, minutes, seconds, fraction = match.groups(default="0")
    if int(hours) >= 24 or int(minutes) >= 60 or int(seconds) >= 60:
        raise ValueError("Invalid TRX duration")
    whole_seconds = ((int(days) * 24 + int(hours)) * 60 + int(minutes)) * 60 + int(seconds)
    value = whole_seconds * 10_000_000 + int(fraction.ljust(7, "0"))
    if value <= 0:
        raise ValueError("TRX duration must be positive")
    return value


def read_trx(path, project, expected_count):
    document = ET.parse(path)
    results = document.findall("trx:Results/trx:UnitTestResult", NS)

    methods = {}
    for definition in document.findall("trx:TestDefinitions/trx:UnitTest", NS):
        test_id = definition.get("id", "")
        if not TEST_ID.fullmatch(test_id):
            raise ValueError("TRX contains a missing or malformed test definition id")
        method = definition.find("trx:TestMethod", NS)
        if method is not None:
            class_name = method.get("className", "")
            method_name = method.get("name", "")
            if not TEST_NAME.fullmatch(class_name) or not TEST_NAME.fullmatch(method_name):
                raise ValueError("TRX contains a malformed test name")
            methods[test_id] = f"{class_name}.{method_name}"

    cases = {}
    failures = []
    for result in results:
        test_id = result.get("testId", "")
        if test_id not in methods:
            raise ValueError("TRX result is missing a valid test definition")
        # VSTest distinguishes data rows in testId. Class and method names give
        # the reader an identifier without copying arbitrary TRX display text.
        case = f"{project}/{methods[test_id]} [{test_id}]"
        if case in cases:
            raise ValueError("TRX contains duplicate results")
        cases[case] = result
        outcome = result.get("outcome", "")
        if outcome != "Passed":
            outcome = outcome if re.fullmatch(r"[A-Za-z]+", outcome) else "Unknown"
            failures.append(f"{methods[test_id]} (testId={test_id}, outcome={outcome})")
    if failures or len(cases) != expected_count:
        passed = len(cases) - len(failures)
        message = f"expected {expected_count} passing cases, found {passed} of {len(cases)} results"
        if failures:
            message += "\n  " + "\n  ".join(failures)
        raise ValueError(message)
    return {case: ticks(result.get("duration", "")) for case, result in cases.items()}


def performance_projects(root, matrix):
    seen = set()
    for line in matrix.read_text().splitlines():
        fields = line.split("\t")
        if len(fields) != 3:
            raise ValueError("Invalid test category discovery row")
        category, path, count = fields
        if category != "Performance":
            continue
        project = root / path
        name = project.stem
        if (not PROJECT_NAME.fullmatch(name) or path != f"tests/{name}/{name}.csproj"
                or not project.is_file() or path in seen or not re.fullmatch(r"[0-9]+", count)):
            raise ValueError("Invalid or duplicate Performance discovery row")
        seen.add(path)
        if int(count) > 0:
            yield project, int(count)


def measure(scratch, no_build, run):
    if SAMPLES_PER_RUN < 1 or SAMPLES_PER_RUN % 2 == 0:
        raise ValueError("Performance trial count must be a positive odd integer")
    scratch.mkdir(mode=0o700, parents=True)
    run.verify_revision()
    if not no_build:
        run.start_phase("build")
        with (scratch / "build.log").open("w") as log:
            build = run.command(
                ["dotnet", "build", "HVO.SkyMonitor.v9.slnx", "--configuration", "Release", "-warnaserror"],
                stdout=log, stderr=subprocess.STDOUT,
            )
        if build:
            raise ValueError(f"Performance preparation build failed (exit {build})")
    run.start_phase("discovery")
    matrix = scratch / "discovery.tsv"
    with matrix.open("w") as output, (scratch / "discovery.log").open("w") as log:
        discovery = run.command(
            ["dotnet", "run", "--project", AUDIT_PROJECT, "--configuration", "Release", "--verbosity", "quiet",
             "--", "--emit-matrix"],
            stdout=output, stderr=log,
        )
    if discovery:
        raise ValueError(f"Performance discovery failed (exit {discovery})")
    run.verify_revision()
    projects = list(performance_projects(REPO_ROOT, matrix))
    if not projects:
        raise ValueError("No projects discovered Performance cases")
    run.projects = {project.stem: count for project, count in projects}
    measurements = {}
    for project, count in projects:
        output = scratch / project.stem
        output.mkdir()
        trials = []
        for trial in range(SAMPLES_PER_RUN):
            run.start_phase(f"{project.stem} trial {trial + 1}")
            started = time.monotonic()
            trx = output / f"sample-{trial + 1}.trx"
            command = [
                "dotnet", "test", str(project), "--configuration", "Release",
                "--no-build", "--no-restore",
                "--filter", "TestCategory=Performance", "--results-directory", str(output),
                "--logger", f"trx;LogFileName={trx.name}",
            ]
            with trx.with_suffix(".log").open("w") as log:
                result = run.command(command, stdout=log, stderr=subprocess.STDOUT)
                try:
                    if not trx.is_file():
                        raise ValueError("dotnet test produced no TRX")
                    sample = read_trx(trx, project.stem, count)
                    if result:
                        raise ValueError("dotnet test exited unsuccessfully")
                except (ValueError, ET.ParseError) as error:
                    detail = "malformed TRX" if isinstance(error, ET.ParseError) else str(error)
                    message = f"{project.stem} Performance trial {trial + 1} failed (exit {result}): {detail}"
                    print(message, file=log)
                    raise ValueError(message) from error
            run.verify_revision()
            if trials and sample.keys() != trials[0].keys():
                raise ValueError(f"{project.stem} discovered different Performance cases between trials")
            trials.append(sample)
            run.trials.append({
                "project": project.stem, "trial": trial + 1, "cases": sample,
                "elapsedSeconds": round(time.monotonic() - started, 3),
            })
            run.write("in_progress")
        measurements.update({
            case: statistics.median(trial[case] for trial in trials) for case in trials[0]
        })
    return measurements


def load_baseline(path):
    if not path.exists():
        return {}
    document = json.loads(path.read_text())
    if not isinstance(document, dict) or document.get("version") != 1:
        raise ValueError("Invalid Pi baseline version")
    history = document.get("history")
    if not isinstance(history, dict) or not history:
        raise ValueError("Pi baseline must contain timing history")
    for samples in history.values():
        if not isinstance(samples, list) or not 1 <= len(samples) <= HISTORY_SIZE or any(
            type(sample) is not int or sample <= 0 for sample in samples
        ):
            raise ValueError("Invalid Pi baseline samples")
    return history


def compare(measurements, history):
    rows = {}
    for case, measured in measurements.items():
        previous = history.get(case)
        reference = statistics.median(previous) if previous else None
        # 6/5 is exact, including when the median falls between two whole ticks.
        regressed = reference is not None and 5 * measured > 6 * reference
        rows[case] = {
            "measuredTicks": measured,
            "baselineTicks": reference,
            "changePercent": round(100 * (measured - reference) / reference, 2) if reference else None,
            "status": "seeded" if reference is None else "regressed" if regressed else "accepted",
        }
    return rows


@contextmanager
def stage_file(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, name = tempfile.mkstemp(prefix=f".{path.name}.", dir=path.parent)
    replacement = Path(name)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(content)
        yield replacement
    finally:
        try:
            replacement.unlink(missing_ok=True)
        except OSError:
            print("Pi performance: could not remove a staged timing file")


def json_bytes(data):
    return (json.dumps(data, indent=2) + "\n").encode()


def write_json(path, data):
    with stage_file(path, json_bytes(data)) as replacement:
        replacement.replace(path)


def publish_accepted(run, baseline, updated, comparison):
    try:
        prior = baseline.read_bytes()
    except FileNotFoundError:
        prior = None
    backup = nullcontext() if prior is None else stage_file(baseline, prior)
    accepted = run.report_data("accepted", complete=True, cases=comparison)
    with (backup as previous,
          stage_file(baseline, json_bytes(updated)) as replacement,
          stage_file(run.report, json_bytes(accepted)) as report):
        mask = signal.pthread_sigmask(signal.SIG_BLOCK, STOP_SIGNALS)
        try:
            # All files are staged. This final check is the acceptance decision.
            # Signals already delivered or pending reject the set. Later signals
            # cannot split the two renames, and Actions still gates cache save.
            pending = signal.sigpending().intersection(STOP_SIGNALS)
            if pending:
                run.request_stop(min(pending), None)
            run.check()
            replacement.replace(baseline)
            try:
                report.replace(run.report)
            except OSError:
                if previous is None:
                    baseline.unlink()
                else:
                    previous.replace(baseline)
                raise
        finally:
            signal.pthread_sigmask(signal.SIG_SETMASK, mask)


def evaluate(measurements, baseline_path, run):
    if not measurements:
        raise ValueError("No Performance measurements to compare")
    history = load_baseline(baseline_path)
    comparison = compare(measurements, history)
    regressions = [case for case, row in comparison.items() if row["status"] == "regressed"]
    run.check()
    if regressions:
        run.write("regressed", complete=True, cases=comparison)
        for case in regressions:
            print(f"Regression: {case} is {comparison[case]['changePercent']:.2f}% above its Pi baseline")
        return 1

    updated = {
        case: (history.get(case, []) + [value])[-HISTORY_SIZE:] for case, value in measurements.items()
    }
    publish_accepted(run, baseline_path, {"version": 1, "history": updated}, comparison)
    seeded = sum(row["status"] == "seeded" for row in comparison.values())
    print(f"Pi performance: {len(comparison)} cases passed, {seeded} seeded")
    return 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scratch", type=Path, help="New private directory for raw TRX and dotnet output")
    parser.add_argument("baseline", type=Path)
    parser.add_argument("report", type=Path)
    parser.add_argument("--no-build", action="store_true", help="Use prebuilt Release tests")
    parser.add_argument("--job-start", type=float, help="Monotonic timestamp from the first workflow step")
    parser.add_argument("--lock", type=Path, help="Acquire the host's heavy-work lock within the job budget")
    args = parser.parse_args(argv)
    if args.job_start is not None and not float("-inf") < args.job_start <= time.monotonic():
        parser.error("--job-start must be a valid monotonic timestamp in the past")
    run = Run(args.report, args.job_start)
    handlers = {sig: signal.signal(sig, run.request_stop) for sig in STOP_SIGNALS}
    try:
        with run.lock(args.lock):
            measurements = measure(args.scratch, args.no_build, run)
            run.start_phase("comparison")
            run.verify_revision()
            return evaluate(measurements, args.baseline, run)
    except (OSError, ValueError, ET.ParseError) as error:
        # I/O and parse exceptions can embed absolute paths or raw test output.
        if isinstance(error, (OSError, ET.ParseError)):
            message = f"Could not read or write timing evidence ({type(error).__name__})"
        else:
            message = str(error)
        print(f"Pi performance: {message}")
        if run.projects:
            print(f"Pi performance: checkpointed {len(run.trials)} of {len(run.projects) * SAMPLES_PER_RUN} trials")
        try:
            stop = error if isinstance(error, RunStopped) else None
            run.write(stop.status if stop is not None else "failed", stop=stop, error=message)
        except OSError:
            print("Pi performance: could not record failure evidence")
        return 1
    finally:
        for sig, handler in handlers.items():
            signal.signal(sig, handler)


if __name__ == "__main__":
    raise SystemExit(main())
