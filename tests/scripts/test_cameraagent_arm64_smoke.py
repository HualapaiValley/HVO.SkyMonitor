"""Exercise ARM64 harness evidence, Silo startup, and cleanup off-runner."""

from contextlib import ExitStack, closing, contextmanager, redirect_stderr, suppress
import copy
import csv
import ctypes
import io
import json
import os
from pathlib import Path
import secrets
import select
import shutil
import signal
import sqlite3
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/lib"))

import cameraagent_arm64_health as health
import cameraagent_arm64_smoke as smoke
from cameraagent_arm64_process import owned_pidfd, process_stat
import cameraagent_arm64_test_activity as test_activity

HARNESS = (ROOT / "scripts/test:cameraagent-arm64-ci").read_text()
PRODUCER = (ROOT / "scripts/build:cameraagent-arm64-advisory").read_text()
TRACE_LINE_PREFIX = b"TpTrace Verbose: 0 : 123, 4, 2026/12/07, 19:02:50.221, 42, testhost.dll, "


class HealthTests(unittest.TestCase):
    @staticmethod
    def report(lanes="Healthy"):
        names = ("catalog", "camera-configuration", "raw-ingress", "capture-lanes",
                 "capture-processing", "owner-bootstrap", "silo-storage")
        checks = [{"name": name, "status": "Healthy"} for name in names]
        checks[3].update(status=lanes, data={
            "Reason": "live-cadence-warning" if lanes == "Degraded" else "accepting",
            "PendingCount": 4, "PendingBytes": 153600, "LeasedCount": 1, "QuarantineCount": 0,
        })
        return {"status": lanes, "checks": checks}

    def test_required_checks_and_global_unhealthy_rule(self):
        report = self.report()
        report["checks"].append({"name": "extra", "status": "Degraded"})
        self.assertTrue(health.observe(json.dumps(report).encode(), 0, 1)["passed"])
        report["checks"][-1]["status"] = "Unhealthy"
        decision = health.observe(json.dumps(report).encode(), 0, 1)
        self.assertFalse(decision["passed"])
        self.assertEqual(decision["requiredFailures"], [])
        self.assertEqual(decision["unhealthyCheckCount"], 1)
        self.assertEqual(decision["unhealthyChecks"], [])
        self.assertEqual(decision["unknownUnhealthyCheckCount"], 1)
        self.assertNotIn('"extra"', json.dumps(decision))
        report["checks"].pop()
        for check in report["checks"]:
            with self.subTest(missing=check["name"]):
                missing = {"checks": [item for item in report["checks"] if item != check]}
                decision = health.observe(json.dumps(missing).encode(), 0, 1)
                self.assertFalse(decision["passed"])
                self.assertEqual(decision["requiredFailures"], [
                    {"name": check["name"], "state": "Missing", "reason": "Required check absent"},
                ])

    def test_degraded_health_reports_only_safe_reasons_and_typed_diagnostics(self):
        report = self.report("Degraded")
        lane = report["checks"][3]
        lane["description"] = "fixture-secret"
        lane["data"].update(Token="fixture-secret", LaneCount="fixture-secret", LiveExecutionCadenceRatio=0.9)
        decision = health.observe(json.dumps(report).encode(), 0, 2)
        self.assertFalse(decision["passed"])
        self.assertEqual(decision["requiredFailures"], [{
            "name": "capture-lanes", "state": "Degraded", "reason": "live-cadence-warning",
            "counts": {"PendingCount": 4, "PendingBytes": 153600, "LeasedCount": 1, "QuarantineCount": 0},
            "cadence": {"warning": True, "executionRatio": 0.9},
        }])
        lane["data"]["Reason"] = "fixture-secret"
        decision = health.observe(json.dumps(report).encode(), 0, 2)
        self.assertNotIn("fixture-secret", json.dumps(decision))
        self.assertEqual(decision["requiredFailures"][0]["cadence"]["warning"], None)

    def test_malformed_and_failed_reads_do_not_pass(self):
        for body in (b"", b"not-json", b"\xff", b"[]", b'{"checks":null}', b'{"checks":[false]}',
                     b'{"checks":[{"name":"capture-lanes","status":{}}]}'):
            with self.subTest(body=body):
                decision = health.observe(body, 0, 1)
                self.assertFalse(decision["passed"])
                self.assertEqual(decision["response"], "invalid" if body else "empty")
        decision = health.observe(json.dumps(self.report()).encode(), 22, 1)
        self.assertFalse(decision["passed"])
        self.assertEqual(decision["readExitCode"], 22)

    def test_optional_global_veto_retains_fixed_reasons_without_copying_free_text(self):
        reasons = (
            ("orbital-elements", "Orbital elements storage is unavailable."),
            ("environmental-acquisition", "Environmental acquisition requires operator attention."),
            ("environmental-acquisition", "Environmental acquisition journal is unavailable."),
        )
        for name, reason in reasons:
            with self.subTest(reason=reason):
                report = self.report()
                check = {"name": name, "status": "Unhealthy", "description": reason, "data": {"Other": "fixture-secret"}}
                report["checks"].append(check)
                decision = health.observe(json.dumps(report).encode(), 22, 1)
                self.assertFalse(decision["passed"])
                self.assertEqual(decision["requiredFailures"], [])
                self.assertEqual(decision["unhealthyChecks"], [{"name": name, "state": "Unhealthy", "reason": reason}])
                check["description"] += " fixture-secret"
                decision = health.observe(json.dumps(report).encode(), 22, 1)
                self.assertEqual(decision["unhealthyChecks"][0]["reason"], "No safe reason reported")
                self.assertNotIn("fixture-secret", json.dumps(decision))

    def test_http_failure_reports_known_lane_and_silo_codes_without_private_fields(self):
        lane_codes = ("lane-claim-failed", "lane-worker-failed", "ephemeral-worker-failed",
                      "lane-state-unavailable", "startup-initialization-failed")
        silo_codes = (
            "silo-raw-admission-failed", "silo-admission-evidence-refused", "silo-admission-publication-pending",
            "silo-centered-view-unpublishable", "silo-centered-view-publication-failed",
            "silo.store-unavailable", "silo.store-not-qualified", "silo.qualified-version-damaged",
            "silo.manifest-spool-lost", "silo.payload-checksum-rejected", "silo.create-only-conflict",
            "silo.readback-mismatch", "silo.operation-conflict", "silo-retention-delete-unsettled",
            "temporarily-unavailable", "missing", "unverified", "conflict", "policy-expired",
        )
        with tempfile.TemporaryDirectory() as directory:
            body, output = (Path(directory) / name for name in ("response.json", "decision.json"))
            for category, codes in (("capture-lanes", lane_codes), ("silo-storage", silo_codes)):
                for code in codes:
                    with self.subTest(category=category, code=code):
                        report = self.report()
                        failing = next(check for check in report["checks"] if check["name"] == category)
                        failing.update(status="Unhealthy", error="fixture-secret")
                        if category == "capture-lanes":
                            failing["data"].update(Reason=code, OperationalFailureCount=1, Private="fixture-secret")
                            failing["description"] = "A required capture lane cannot safely accept work."
                        else:
                            failing.update(description=code, data=None)
                        body.write_text(json.dumps(report))
                        stderr = io.StringIO()
                        with patch.object(sys, "argv", ["health", "decide", str(body), str(output), "22", "1", "6"]), \
                                redirect_stderr(stderr):
                            self.assertEqual(health.main(), 1)
                        decision = json.loads(output.read_text())
                        row, = decision["requiredFailures"]
                        self.assertEqual((row["name"], row["state"], row["reason"]), (category, "Unhealthy", code))
                        self.assertEqual(decision["unhealthyChecks"], [row])
                        self.assertEqual(decision["readExitCode"], 22)
                        if category == "capture-lanes":
                            self.assertEqual(row["counts"]["OperationalFailureCount"], 1)
                            self.assertEqual(row["counts"]["PendingCount"], 4)
                        self.assertIn(code, stderr.getvalue())
                        self.assertNotIn("fixture-secret", stderr.getvalue() + output.read_text())

    def test_supplemental_samples_retain_failure_and_recovery_at_bounded_relative_times(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            database = root / "journal.sqlite"
            outputs = []

            def sample_at(started, raw_count):
                output = root / f"health-sample-{len(outputs)}.json"
                output.write_text('{"journal":"sample-interrupted"}\n')
                with patch.object(sys, "argv", ["health", "sample", str(database), str(output),
                                               "100", str(started), str(raw_count)]), \
                        patch.object(health, "uptime", return_value=started + 0.25), \
                        patch.object(health.time, "sleep") as sleep:
                    self.assertEqual(health.main(), 0)
                    sleep.assert_called_once_with(1.75)
                outputs.append(output)

            sample_at(100.25, 0)
            self.assertFalse(database.exists(), "missing diagnostic journal must not be created")
            with closing(sqlite3.connect(database)) as connection:
                connection.executescript("""
                    CREATE TABLE raw_captures (raw_capture_row_id INTEGER PRIMARY KEY, capture_sequence INTEGER,
                                              exposure_started_unix_ms INTEGER, state TEXT);
                    CREATE TABLE capture_lane_work (state TEXT, failure_reason TEXT);
                    INSERT INTO raw_captures VALUES (1, 1, 1000, 'committed'), (2, 2, 3210, 'committed'),
                                                   (3, 3, 9123, 'quarantined');
                    INSERT INTO capture_lane_work VALUES ('quarantined', 'fixture-secret'), ('leased', NULL),
                                                       ('completed', NULL), ('fixture-private-state', NULL);
                """)
                connection.executemany("INSERT INTO capture_lane_work VALUES ('pending', NULL)",
                                       [()] * (health.BACKLOG_LIMIT + 1))
                connection.commit()
                sample_at(104.25, 2)
                connection.execute("UPDATE capture_lane_work SET state = 'completed'")
                connection.commit()
            sample_at(110.25, 3)
            rows = [json.loads(output.read_text()) for output in outputs]
            self.assertEqual([row["elapsedSeconds"] for row in rows], [0.25, 4.25, 10.25])
            self.assertEqual([row["visibleRawCaptures"] for row in rows], [0, 2, 3])
            self.assertEqual([row["journal"] for row in rows], ["unavailable", "available", "available"])
            self.assertEqual(rows[1]["latestExposureIntervalMs"], 2210)
            self.assertEqual(rows[1]["backlog"], {"pending": 256, "leased": 1, "retry_wait": 0, "quarantined": 1})
            self.assertEqual(rows[1]["cappedBacklogStates"], ["pending"])
            self.assertEqual(sum(rows[2]["backlog"].values()), 0)
            self.assertNotIn("fixture-", json.dumps(rows))

    def test_journal_observations_spend_existing_waits_from_start_to_tail(self):
        start = HARNESS.index("\ncapture_wait_started=")
        end = HARNESS.index("\ncapture_docker_logs", start)
        setup = r"""
fail() { printf '%s\n' "$*" >&2; exit 1; }
check_watchdog() { :; }
sqlite3() { if (( SECONDS >= ready_at )); then printf '3\n'; else printf '0\n'; fi; }
sleep() { SECONDS=$((SECONDS + 2)); }
read() { printf -v "$2" '%d.25' "$((100 + SECONDS))"; }
run_workload() {
    [[ "$*" == 'timeout --foreground --kill-after=0.1 2 python3 -B '* ]] || return 90
    printf '%s\n' "$SECONDS" >> "$RESULTS/sample-times"
    if (( journal_sample % 2 == 0 )); then
        # Timeout during the write, with no complete replacement for this attempt.
        printf '{' > "${10%.json}.tmp"
    else
        # Share the poll's clock with the helper, independently of host uptime.
        # Model a timeout after the atomic write and spend this wait only once.
        JOURNAL_FIXTURE_UPTIME="$((102 + SECONDS)).25" command "$@" || fail "fixture helper did not finish"
    fi
    sleep 2
    return 124
}
AGENT_ROOT="$RESULTS"
health_origin=100.00
unset SECONDS  # Use a manual clock rather than Bash's running timer.
SECONDS=0
"""
        tail_samples = [0, 4, 12, 30, 50, 70, 90, 110]
        for ready_at, sample_times, exit_code in ((0, [], 0), (10, [0, 4], 0),
                                                  (116, tail_samples, 0), (120, tail_samples, 1)):
            with self.subTest(ready_at=ready_at), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                (root / "container-samples.jsonl").write_text("{}\n{}\n{}\n")
                helper = root / "journal_fixture.py"
                helper.write_text(
                    "import os\nimport sys\n"
                    f"sys.path.insert(0, {str(ROOT / 'scripts/lib')!r})\n"
                    "import cameraagent_arm64_health as health\n"
                    "health.uptime = lambda: float(os.environ['JOURNAL_FIXTURE_UPTIME'])\n"
                    "raise SystemExit(health.main())\n"
                )
                run = subprocess.run(["bash", "-eu", "-c", setup + HARNESS[start:end]],
                                     env={**os.environ, "RESULTS": str(root), "ready_at": str(ready_at),
                                          "TEMP_ROOT": str(root), "SMOKE_HEALTH": str(helper)},
                                     text=True, capture_output=True, timeout=5)
                self.assertEqual(run.returncode, exit_code, run.stderr)
                if exit_code:
                    self.assertIn("fewer than three committed raw captures", run.stderr)
                times = root / "sample-times"
                self.assertEqual(times.read_text().splitlines() if times.exists() else [], list(map(str, sample_times)))
                rows = []
                for slot in sorted(root.glob("health-sample-*.json")):
                    lines = slot.read_text().splitlines()
                    self.assertEqual(len(lines), 1, slot.name)
                    rows.append(json.loads(lines[0]))
                self.assertEqual([row["elapsedSeconds"] for row in rows], [time + 0.25 for time in sample_times])
                self.assertEqual([row["visibleRawCaptures"] for row in rows], [0] * len(sample_times))
                self.assertEqual(
                    [row["journal"] for row in rows],
                    ["unavailable" if index % 2 else "sample-interrupted" for index in range(len(sample_times))],
                )

    def test_pre_shutdown_uses_only_the_decisive_read_even_if_a_later_sample_recovers(self):
        # Run the real telemetry projection, pre-shutdown decision and original runtime log gate.
        sampler_start = HARNESS.index("\nsample_container() {")
        sampler_end = HARNESS.index("\nstart_sampler CONTAINER_SAMPLER_PID", sampler_start)
        poll_start = HARNESS.index("\ncapture_wait_started=")
        poll_end = HARNESS.index("\ncapture_docker_logs", poll_start)
        start = HARNESS.index('\n[[ "$(docker inspect --format \'{{.State.Health.Status}}\'')
        end = HARNESS.index("\ndatabase_count=", start)
        setup = r"""
fail() { printf '%s\n' "$*" >&2; exit 1; }
check_watchdog() { :; }
timeout() { if [[ "$1" == --foreground ]]; then shift; fi; shift; "$@"; }
sleep() { if [[ "$1" == 2 ]]; then SECONDS=$((SECONDS + 2)); fi; }
sqlite3() { printf '3\n'; }
docker() {
    case "$1 $2" in
        'container inspect')
            [[ "$*" == *'.State.Health'* && "$*" != *'.Log'* ]] || exit 90
            local inspect_count=0
            if [[ -f "$TEMP_ROOT/inspect-count" ]]; then
                read -r inspect_count < "$TEMP_ROOT/inspect-count"
            fi
            printf '%s\n' "$((inspect_count + 1))" > "$TEMP_ROOT/inspect-count"
            case "$inspect_count" in
                0) printf '{"state":"unhealthy","failingStreak":3,"Output":"fixture-secret"}\n' ;;
                1) printf '{"state":"healthy","failingStreak":0}\n' ;;
                2) [[ "$SCENARIO" == cache-unopenable ]] || printf '["fixture-secret"]\n' ;;
                *) return 1 ;;
            esac
            ;;
        'stats --no-stream')
            case "$SCENARIO:$(<"$TEMP_ROOT/inspect-count")" in
                missing-stats:3) return 1 ;;
                *) printf '{"CPUPerc":"3.00%%"}\n' ;;
            esac
            ;;
        'inspect --format') case "$3" in *ExitCode*) printf '0\n';; *) printf 'healthy\n';; esac ;;
        *) return 91 ;;
    esac
}
export -f docker
run_workload() {
    if [[ "$1 $2" == 'docker stop' ]]; then return 0; fi
    if [[ "$1 $2" == 'timeout --foreground' ]]; then sleep 2; return 124; fi
    printf '%s\n' "$*" >> "$TEMP_ROOT/requests"
    cat "$TEMP_ROOT/fixture.json"
    printf '{"journal":"available","backlog":{"quarantined":0}}\n' >> "$RESULTS/health-samples.jsonl"
    return "$READ_EXIT"
}
capture_docker_logs() {
    printf 'Capture lane workers drained before shutdown\n' > "$RESULTS/cameraagent.log"
    if [[ "$SCENARIO" == runtime-error ]]; then
        printf '[22:00:00 ERR] Fixture runtime error\n' >> "$RESULTS/cameraagent.log"
    fi
}
CONTAINER=fixture
AGENT_ROOT="$TEMP_ROOT"
read -r health_origin _ </proc/uptime
unset SECONDS  # Use a manual clock rather than Bash's running timer.
SECONDS=0
"""
        for scenario, state, read_exit, expected in (
            ("transient", "Healthy", 0, 0), ("runtime-error", "Healthy", 0, 1),
            ("degraded", "Degraded", 0, 1), ("unhealthy", "Unhealthy", 22, 1),
            ("global-veto", "Healthy", 22, 1),
            ("cache-unopenable", "Healthy", 0, 0), ("missing-stats", "Healthy", 0, 1),
        ):
            with self.subTest(scenario=scenario), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                results = root / "evidence"
                results.mkdir()
                fake_docker = root / "docker"
                fake_docker.write_text('#!/bin/bash\ndocker "$@"\n')
                fake_docker.chmod(0o700)
                if scenario == "cache-unopenable":
                    (root / "container-health-state.json").mkdir()
                report = self.report(state)
                if state == "Unhealthy":
                    report["checks"][3]["data"]["Reason"] = "lane-worker-failed"
                if scenario == "global-veto":
                    report["checks"].extend((
                        {"name": "disk-pressure", "status": "Unhealthy",
                         "description": "Silo physical capacity could not be measured."},
                        {"name": "fixture-secret", "status": "Unhealthy", "description": "fixture-secret"},
                    ))
                (root / "fixture.json").write_text(json.dumps(report))
                (results / "health-samples.jsonl").write_text('{"journal":"available","backlog":{"quarantined":1}}\n')
                telemetry = '\nsample_container > "$RESULTS/container-samples.jsonl"\n'
                run = subprocess.run(
                    ["bash", "-euo", "pipefail", "-c", setup + HARNESS[sampler_start:sampler_end] +
                     telemetry + HARNESS[poll_start:poll_end] + HARNESS[start:end]],
                    env={**os.environ, "TEMP_ROOT": str(root), "RESULTS": str(results), "READ_EXIT": str(read_exit),
                         "SCENARIO": scenario, "PATH": f"{root}:{os.environ['PATH']}",
                         "SMOKE_HEALTH": str(ROOT / "scripts/lib/cameraagent_arm64_health.py")},
                    text=True, capture_output=True, timeout=5,
                )
                self.assertEqual(run.returncode, expected, run.stderr)
                rows = [json.loads(line) for line in (results / "container-samples.jsonl").read_text().splitlines()]
                if scenario == "missing-stats":
                    self.assertEqual(len(rows), 2)
                    self.assertIn("fewer than three container telemetry samples", run.stderr)
                    self.assertFalse((root / "requests").exists())
                    continue
                requests = (root / "requests").read_text().splitlines()
                self.assertEqual(len(requests), 1)
                self.assertIn("timeout 45 docker exec fixture curl", requests[0])
                self.assertIn("--connect-timeout 5 --max-time 30", requests[0])
                self.assertTrue(requests[0].endswith("http://127.0.0.1:8080/health"))
                decision = json.loads((results / "health-decision.json").read_text())
                self.assertEqual(decision["passed"], state == "Healthy" and read_exit == 0)
                self.assertEqual(decision["readExitCode"], read_exit)
                self.assertEqual((results / "cameraagent.log").exists(), decision["passed"])
                self.assertEqual([row["CPUPerc"] for row in rows], ["3.00%"] * 3)
                self.assertEqual([row["dockerHealth"] for row in rows], [
                    {"state": "unhealthy", "failingStreak": 3}, {"state": "healthy", "failingStreak": 0}, None,
                ])
                samples = [json.loads(line) for line in (results / "health-samples.jsonl").read_text().splitlines()]
                self.assertEqual([row["backlog"]["quarantined"] for row in samples], [1, 0])
                if scenario in ("degraded", "unhealthy"):
                    self.assertIn("capture-lanes", run.stderr)
                    self.assertIn(decision["requiredFailures"][0]["reason"], run.stderr)
                if scenario == "runtime-error":
                    self.assertIn("CameraAgent logged a runtime error during the bounded smoke", run.stderr)
                if scenario == "global-veto":
                    self.assertEqual(decision["requiredFailures"], [])
                    self.assertEqual(decision["unhealthyChecks"], [{
                        "name": "disk-pressure", "state": "Unhealthy",
                        "reason": "Silo physical capacity could not be measured.",
                    }])
                    self.assertEqual(decision["unknownUnhealthyCheckCount"], 1)
                    self.assertIn("disk-pressure", run.stderr)
                self.assertNotIn("fixture-secret", run.stderr + json.dumps(decision) + json.dumps(rows))
                self.assertEqual((results / "health.json").exists(), read_exit == 0)


class TestActivityTests(unittest.TestCase):
    def test_malformed_stats_shapes_do_not_hide_valid_activity(self):
        def event(payload):
            return {"MessageType": "TestExecution.StatsChange", "Payload": payload}

        case = {"FullyQualifiedName": "Fixture.Suite.Case", "DisplayName": "Case (data row)"}
        events = (
            [event({})], event(["bad-payload"]), event({"ActiveTests": {"bad": case}}),
            event({"ActiveTests": 42}), event({"ActiveTests": [None, "bad-case", case]}),
        )
        with tempfile.TemporaryDirectory() as directory:
            traces = Path(directory)
            prefix = TRACE_LINE_PREFIX + b"TestRequestHandler.SendData: sending data from testhost: "
            (traces / "vstest.host.fixture.log").write_bytes(b"".join(
                prefix + json.dumps(value, separators=(",", ":")).encode() + b"\n" for value in events
            ))
            activity = io.BytesIO()
            test_activity.drain_activity(traces, activity, {})
            self.assertEqual(activity.getvalue(), TRACE_LINE_PREFIX
                             + b'Active test: ["Fixture.Suite.Case", "Case (data row)"]\n')

    def test_trace_drain_orders_files_and_retries_short_writes(self):
        class ShortWriter(io.BytesIO):
            def write(self, data):
                return super().write(data[:7])

        with tempfile.TemporaryDirectory() as directory:
            traces = Path(directory)
            marker = TRACE_LINE_PREFIX + b"TestExecutionRecorder.RecordStart: Starting test: "
            first, second = marker + b"First\n", marker + b"Second\n"
            (traces / "vstest.host.z.log").write_bytes(second)
            (traces / "vstest.host.a.log").write_bytes(first)
            activity = ShortWriter()
            test_activity.drain_activity(traces, activity, {})
            self.assertEqual(activity.getvalue(), first + second)

    def test_post_kill_wait_timeout_still_drains_final_activity(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            activity = root / "activity.log"
            line = TRACE_LINE_PREFIX + b"TestExecutionRecorder.RecordEnd: test: Fixture.Terminated\n"
            command = ["fixture-test"]
            child = Mock()
            child.poll.return_value = None
            handlers = {}

            def wait(timeout):
                if child.wait.call_count == 2:
                    (root / "vstest.host.child.log").write_bytes(line)
                raise subprocess.TimeoutExpired(command, timeout)

            def deliver_term(_seconds):
                handlers[signal.SIGTERM](signal.SIGTERM, None)

            child.wait.side_effect = wait
            with (
                patch.object(test_activity.subprocess, "Popen", return_value=child),
                patch.object(test_activity.signal, "signal", side_effect=handlers.__setitem__),
                patch.object(test_activity.time, "sleep", side_effect=deliver_term),
            ):
                self.assertEqual(test_activity.run_with_activity(root, activity, command), 128 + signal.SIGTERM)
            child.terminate.assert_called_once_with()
            child.kill.assert_called_once_with()
            self.assertEqual(child.wait.call_count, 2)
            self.assertEqual(activity.read_bytes(), line)

    def test_direct_sigint_and_sigterm_reap_child_and_drain_termination_trace(self):
        child = """
import os
from pathlib import Path
import signal
import sys
import time

trace = Path(sys.argv[1])

def terminate(_signum, _frame):
    trace.write_bytes(bytes.fromhex(sys.argv[2]))
    if sys.argv[3] == "exit":
        sys.exit(0)

signal.signal(signal.SIGTERM, terminate)
print(os.getpid(), flush=True)
time.sleep(30)
"""
        for sig, behavior in ((signal.SIGINT, "exit"), (signal.SIGTERM, "stay")):
            with self.subTest(signal=sig.name), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                evidence = root / "activity.log"
                line = TRACE_LINE_PREFIX + b"TestExecutionRecorder.RecordEnd: test: Fixture.Terminated\n"
                with subprocess.Popen([
                    sys.executable, str(ROOT / "scripts/lib/cameraagent_arm64_test_activity.py"),
                    str(root), str(evidence), sys.executable, "-c", child,
                    str(root / "vstest.host.child.log"), line.hex(), behavior,
                ], stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True, text=True) as wrapper:
                    try:
                        # Signalling only the wrapper requires it to forward TERM itself.
                        self.assertTrue(select.select([wrapper.stdout], [], [], 5)[0])
                        child_pid = int(wrapper.stdout.readline())
                        wrapper.send_signal(sig)
                        stdout, stderr = wrapper.communicate(timeout=4)
                        self.assertEqual(wrapper.returncode, 128 + sig, stdout + stderr)
                        self.assertFalse(Path(f"/proc/{child_pid}").exists(), "wrapper did not reap its child")
                        self.assertEqual(evidence.read_bytes(), line)
                    finally:
                        if wrapper.poll() is None:
                            with suppress(ProcessLookupError):
                                os.killpg(wrapper.pid, signal.SIGKILL)


class EvidencePersistenceTests(unittest.TestCase):
    PROCESS_FIXTURE = r"""
from pathlib import Path
import errno
import os
import signal

import cameraagent_arm64_process as process

fault = os.environ["FIXTURE_FAULT"]
mode = sys.argv[1]

def deny_stderr(root):
    # Leave stdout and private evidence writable, but reject real fd 2 writes.
    (root / "stderr-denied").touch(exist_ok=False)
    with (root / "stderr-denied").open("rb") as read_only:
        os.dup2(read_only.fileno(), 2)

if fault == "watch-init" and mode == "watch":
    def deny(*_args):
        raise PermissionError("fixture denied pidfd_open")
    process.os.pidfd_open = deny
elif fault.startswith("inventory-") and mode == "run":
    root = Path(os.environ["FIXTURE"])
    completion = Path(sys.argv[4]).name
    original = process.children
    def check_inventory():
        children = list(original())
        if fault == "inventory-init" and completion == "workload-1-status":
            raise PermissionError("fixture denied initial inventory")
        if fault == "inventory-sampler" and completion == "host-sampler-status" and children:
            samples = Path(os.environ["HVO_ARM64_RESULTS_ROOT"], "host-samples.csv")
            if len(samples.read_text().splitlines()) >= 2:
                (root / "sampler-child").write_text(str(children[0]))
                raise PermissionError("fixture denied sampler inventory")
        if fault == "inventory-adoption" and completion == "workload-2-status":
            workload = root / "workload-pids"
            if workload.exists() and int(workload.read_text().split()[-1]) in children:
                (root / "inventory-orphan").touch()
                raise PermissionError("fixture denied adopted-child inventory")
        if fault == "inventory-known" and completion == "workload-2-status" and (root / "term-seen").exists():
            (root / "lost-after-term").touch()
            deny_stderr(root)
            raise OSError(errno.EIO, "fixture denied inventory after adopted TERM")
        return children
    process.children = check_inventory
    if fault == "inventory-known" and completion == "workload-2-status":
        def deny_fallback():
            (root / "fallback-denied").touch()
            raise OSError(errno.EIO, "fixture denied fallback inventory")
        process.scan_children = deny_fallback
elif fault in ("marker-stat", "marker-stat-log", "marker-cancel", "publish-clock") and mode == "run" and sys.argv[4].endswith("publish-status"):
    root = Path(os.environ["FIXTURE"])
    if fault == "publish-clock" and os.environ.get("ARM64_FIXTURE_REAL_PUBLISH_STOP") != "1":
        monotonic = process.time.monotonic
        process.time.monotonic = lambda: monotonic() + (45 if (root / "advance-publish").exists() else 0)
    elif fault != "publish-clock":
        original_is_file = Path.is_file
        original_cancelled = process.cancelled
        cancelled = False
        def observe_cancel(reader):
            global cancelled
            cancelled = original_cancelled(reader)
            return cancelled
        def check_marker(path):
            if path.name == "stop-publish" and (cancelled or (fault.startswith("marker-stat") and path.exists())):
                (root / "marker-stat-failed").touch()
                if fault == "marker-stat-log":
                    deny_stderr(root)
                raise OSError(errno.EIO, "fixture denied marker stat")
            return original_is_file(path)
        Path.is_file = check_marker
        process.cancelled = observe_cancel
elif fault in ("before-setsid", "before-exec") and mode == "run" and sys.argv[4].endswith("workload-2-status"):
    def stop_child():
        marker = Path(os.environ["FIXTURE"], "pre-exec-pid")
        marker.with_suffix(".tmp").write_text(str(os.getpid()))
        marker.with_suffix(".tmp").replace(marker)
        signal.raise_signal(signal.SIGSTOP)
    if fault == "before-setsid":
        setsid, supervisor = os.setsid, os.getpid()
        def stop_then_setsid():
            if os.getpid() != supervisor:
                stop_child()
            setsid()
        process.os.setsid = stop_then_setsid
    else:
        execvp = os.execvp
        def stop_then_exec(*args):
            stop_child()
            execvp(*args)
        process.os.execvp = stop_then_exec
sys.exit(process.main())
"""

    APPHOST = r"""#!/usr/bin/env python3
import os
from pathlib import Path
import signal
import sys
import time

root = Path(os.environ["FIXTURE"])
scenario = os.environ["SCENARIO"]

def record_term(_signum, _frame):
    (root / "apphost-term").touch()
    if scenario in ("publish-ignore-term", "publish-late-stall"):
        return
    sys.exit(23 if scenario == "publish-bad-exit" else 0)

signal.signal(signal.SIGTERM, record_term)
if scenario == "publish-early-exit":
    sys.exit(0)
if scenario == "publish-marker-error":
    (Path(os.environ["RUNNER_TEMP"]) / "hvo-arm64-artifact-test-2" / "stop-publish").mkdir()
if scenario in ("publish-stall", "publish-adopted", "publish-cancel-marker", "publish-late-stall"):
    (root / "apphost-ready").touch()
    deadline = time.monotonic() + 10
    while not (root / "apphost-release").exists():
        if time.monotonic() >= deadline:
            sys.exit(1)
        time.sleep(0.02)
print("Camera module Virtual Sky Camera initialized", flush=True)
print("CameraAgent Silo storage state silo-ready", flush=True)
while True:
    signal.pause()
"""

    STATS_DOCKER = r'''#!/usr/bin/env bash
if [[ "$FIXTURE_FAULT:$1:$2" == sampler:container:inspect ]]; then
    [[ "$3" == --format ]] || exit 90
    printf '{"state":"healthy","failingStreak":0,"Output":"%s"}\n' "$SILO_TEST_SECRET"
elif [[ "$FIXTURE_FAULT:$1" == sampler:stats ]]; then
    if [[ -f "$FIXTURE/first-stats" ]]; then
        exec python3 "$FIXTURE/stats.py"
    fi
    touch "$FIXTURE/first-stats"
    printf '{"ID":"fixture"}\n'
else
    printf 'fixture-daemon\n'
fi
'''

    STATS_WORKLOAD = r"""
import os
from pathlib import Path
import signal

signal.signal(signal.SIGTERM, signal.SIG_IGN)
ready = Path(os.environ["FIXTURE"], "stats-pid")
ready.with_suffix(".tmp").write_text(str(os.getpid()))
ready.with_suffix(".tmp").replace(ready)
while True:
    signal.pause()
"""

    DOTNET = r'''#!/usr/bin/env bash
set -euo pipefail
[[ "$1" == test ]] || exit 0
[[ "$DOCKER_HOST" == unix:///tmp/hvo-no-docker.sock ]]
[[ "$HVO_PRODUCTION_CATALOG_BUNDLE" == "$FIXTURE/hyg" ]]
touch "$FIXTURE/unit-invoked"
project="$2"
shift 2
progress=false
while (( $# )); do
    case "$1" in
        --results-directory) results="$2"; shift ;;
        --logger)
            case "$2" in
                trx\;LogFileName=*) trx_name="${2#*=}" ;;
                'console;verbosity=normal') progress=true ;;
            esac
            shift ;;
        --diag) diagnostic="$2"; shift ;;
    esac
    shift
done
[[ "$progress" == true ]]
trace="${diagnostic%.log}.host.fixture.log"
printf 'TpTrace Information: other diagnostic payload %s\n' "$SILO_TEST_SECRET" > "$trace"
printf '  Passed FinishedCase [5 ms]\n'
if [[ "$project" == */HVO.SkyMonitor.CameraAgent.AcceptanceTests.csproj && "$SCENARIO" != success ]]; then
    printf 'partial XML' > "$results/$trx_name"
    printf '%s\n' "$$" > "$FIXTURE/test.pid"
    printf 'TpTrace Verbose: 0 : 123, 4, 2026/12/07, 19:02:50.221, 42, testhost.dll, TestExecutionRecorder.RecordStart: Starting test: Fixture.Suite.RunningCase.\n' >> "$trace"
    printf 'TpTrace Verbose: 0 : 123, 5, 2026/12/07, 19:02:50.225, 43, testhost.dll, TestRequestHandler.SendData: sending data from testhost: {"MessageType":"TestExecution.StatsChange","Payload":{"ActiveTests":[{"FullyQualifiedName":"Fixture.Suite.RunningCase","DisplayName":"RunningCase (data row)","Other":"%s"}]}}\n' "$SILO_TEST_SECRET" >> "$trace"
    if [[ "$SCENARIO" == stubborn || "$SCENARIO" == separate-session ]]; then
        exec python3 "$FIXTURE/workload.py" "$results"
    fi
    exec sleep 30
fi
outcome=Passed
[[ "$SCENARIO" != rejected-trx ]] || outcome=NotExecuted
printf '<TestRun><UnitTestResult testName="FinishedCase" outcome="%s" /></TestRun>\n' "$outcome" > "$results/$trx_name"
mkdir "$results/attachment"
printf 'test attachment\n' > "$results/attachment/case.txt"
[[ "$SCENARIO" != failed-process ]] || exit 23
'''

    STUBBORN_WORKLOAD = """
import os
from pathlib import Path
import signal
import sys
import time

fixture = Path(os.environ["FIXTURE"])
private = Path(sys.argv[1])
leader = os.getpid()
child = os.fork()
if child == 0:
    child = os.getpid()
    grandchild = os.fork()
    if grandchild == 0:
        group = os.getpgrp()
        if os.environ["SCENARIO"] == "separate-session":
            os.setsid()
        def record_term(_signum, _frame):
            (fixture / "term-seen").touch()

        signal.signal(signal.SIGTERM, record_term)
        pids = fixture / "workload-pids"
        def proc_stat(pid):
            return Path(f"/proc/{pid}/stat").read_bytes().rsplit(b")", 1)[1].split()
        group_stat = proc_stat(group)
        supervisor = int(group_stat[1])
        (fixture / "workload-owners").write_text(f"{supervisor} {int(proc_stat(supervisor)[19])} {int(group_stat[19])}")
        pids.with_suffix(".tmp").write_text(f"{group} {leader} {child} {os.getpid()}\\n")
        pids.with_suffix(".tmp").replace(pids)
        while True:
            (private / "grandchild-evidence").touch()
            time.sleep(0.02)
time.sleep(30)
"""

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.runner_temp = self.root / "runner-temp"
        self.upload = self.root / "upload"
        scripts = self.root / "scripts"
        bin_dir = self.root / "bin"
        for directory in (self.runner_temp, self.upload, scripts, bin_dir, self.root / "hyg", self.root / "openngc"):
            directory.mkdir()
        (self.root / "payload.tar").touch()
        (self.upload / "workflow-start.json").write_text('{"start":"sentinel"}\n')
        (scripts / "lib").symlink_to(ROOT / "scripts/lib", target_is_directory=True)
        (self.root / "process-fixture.py").write_text(f"import sys\nsys.path.insert(0, {str(ROOT / 'scripts/lib')!r})\n" + self.PROCESS_FIXTURE)
        self.executable(scripts / "test:linux-build-rids", "#!/usr/bin/env bash\nexit 0\n")
        self.executable(bin_dir / "dotnet", self.DOTNET)
        (self.root / "workload.py").write_text(self.STUBBORN_WORKLOAD)
        self.executable(bin_dir / "docker", self.STATS_DOCKER)
        (self.root / "stats.py").write_text(self.STATS_WORKLOAD)
        app = self.root / "payload/publish/HVO.SkyMonitor.CameraAgent"
        app.parent.mkdir(parents=True)
        self.executable(app, self.APPHOST)
        self.executable(bin_dir / "git", "#!/usr/bin/env bash\nexit 0\n")
        self.executable(bin_dir / "grep", """#!/usr/bin/env bash
if [[ "$SCENARIO:$1" == scan-error:-R ]]; then exit 2; fi
exec /usr/bin/grep "$@"
""")
        self.secret = secrets.token_hex(24)
        self.env = {
            **os.environ, "PATH": f"{bin_dir}:{os.environ['PATH']}", "RUNNER_TEMP": str(self.runner_temp),
            "HVO_ARM64_RESULTS_ROOT": str(self.upload), "HVO_OPENNGC_CATALOG_BUNDLE": str(self.root / "openngc"),
            "GITHUB_RUN_ID": "artifact-test", "GITHUB_RUN_ATTEMPT": "2", "FIXTURE": str(self.root),
            "SILO_TEST_SECRET": self.secret,
        }
        # Run the real native startup, sampler, process wrapper, and cleanup. Use
        # the producer Unit recorder with fake commands as a controllable workload.
        tool_check = HARNESS.index("\nfor command in curl ")
        startup = HARNESS.index('\nupload_path=', tool_check)
        host_check = HARNESS.index('\nHOST_ARCH=', startup)
        projects = PRODUCER.index('\nreadonly CAMERA_PROJECT=')
        publish = PRODUCER.index('\nstart_phase publish\n', projects)
        unit_runner = PRODUCER[PRODUCER.index("run_unit_project() {"):projects].replace(
            'local uploaded_tests="$RESULTS/', 'local uploaded_tests="$UPLOAD_RESULTS/'
        ).replace('        python3 -B', '        run_workload python3 -B').replace(
            'mktemp -d /var/tmp/hXXXX', 'mktemp -d "$TEMP_ROOT/hXXXX"'
        )
        prefix = HARNESS[:tool_check].replace(
            'PROCESS_HELPER="$SCRIPT_DIR/lib/cameraagent_arm64_process.py"', 'PROCESS_HELPER="$FIXTURE/process-fixture.py"'
        )
        sampler_start = HARNESS.index("sample_container() {")
        sampler = HARNESS[sampler_start:HARNESS.index('\nrun_workload timeout 45', sampler_start)]
        apphost = HARNESS[HARNESS.index("start_phase publish-smoke"):HARNESS.index("start_phase container-smoke")]
        apphost = apphost.replace('# CameraCaptureService emits',
            'printf \'%s %s\\n\' "$PUBLISH_PID" "$PUBLISH_START" > "$FIXTURE/publish-supervisor"\n'
            '# CameraCaptureService emits')
        self.harness = scripts / "test:cameraagent-arm64-ci"
        self.executable(self.harness, prefix + HARNESS[startup:host_check] + r'''
printf '%s\n' "$$" "$WATCHDOG_PID" > "$FIXTURE/harness-pids"
read_process_stat "$$"
printf '%s %s\n' "${PROCESS_STAT[19]}" "$WATCHDOG_START" > "$FIXTURE/harness-owners"
DOCKER_ROOT="$TEMP_BASE"
start_sampler SAMPLER_PID sample_host "$TEMP_ROOT/host-sampler-status" >> "$HOST_SAMPLES"
if [[ "$FIXTURE_FAULT" == cancel-marker ]]; then
    mkdir "$TEMP_ROOT/cancel-processes"
fi
if [[ "$FIXTURE_FAULT" == status-controls ]]; then
    answer=0
    run_workload /missing-arm64-fixture-command || answer=$?
    [[ "$answer" == 127 ]]
    printf 'bad executable\n' > "$TEMP_ROOT/non-executable"
    answer=0
    run_workload "$TEMP_ROOT/non-executable" || answer=$?
    [[ "$answer" == 126 ]]
    answer=0
    run_workload timeout 0.1 sleep 30 || answer=$?
    [[ "$answer" == 124 ]]
    answer=0
    run_workload bash -c 'exit 23' || answer=$?
    [[ "$answer" == 23 ]]
    run_workload true
    while [[ $(wc -l < "$HOST_SAMPLES") == 1 ]]; do command sleep 0.02; done
    exit 0
fi
if [[ "$SCENARIO" == stubborn || "$SCENARIO" == separate-session || "$SCENARIO" == publish-ignore-term ]]; then
''' + CleanupTests.DOCKER + r'''
    mkdir -p "$FIXTURE"/{container,image,network}
    printf '%s\n' "$RUN_KEY" | tee "$FIXTURE/container/silo" "$FIXTURE/container/$CONTAINER" \
        > "$FIXTURE/network/silo-bridge"
    printf '%s\n' "$RUN_ID-$PRODUCER_ATTEMPT" > "$FIXTURE/image/agent"
    INSTALL_TOKEN="$SILO_TEST_SECRET"
    DOCKER_RESOURCES_ACTIVE=true
fi
if [[ "$SCENARIO" == publish-* ]]; then
    PAYLOAD="$FIXTURE/payload"
    INSTALL_TOKEN="$SILO_TEST_SECRET"
    stop_ticks=0
    sleep() {
        if [[ "$SCENARIO" == publish-late-stall && "${FUNCNAME[1]}" == wait_for_child &&
              -n "$CLEANUP_STATUS" && ! -e "$FIXTURE/cleanup-poll" ]]; then
            : > "$FIXTURE/cleanup-poll"
        fi
        # Accelerate the 450 grace polls, leaving the terminal polls real.
        if [[ "$SCENARIO" == publish-stall || "$SCENARIO" == publish-ignore-term ]] &&
            [[ "$1:${FUNCNAME[1]}" == 0.1:wait_for_child && -f "$STOP_PUBLISH" &&
               -z "$CLEANUP_STATUS" && "${ARM64_FIXTURE_REAL_PUBLISH_STOP:-0}" == 0 ]] &&
            (( stop_ticks < 450 )); then
            if [[ "$SCENARIO" == publish-ignore-term && "$stop_ticks" == 0 ]]; then
                for ((tick=0; tick<100; tick++)); do
                    [[ -f "$FIXTURE/apphost-term" ]] && break
                    command sleep 0.02
                done
                [[ -f "$FIXTURE/apphost-term" ]] || fail "fixture apphost did not receive TERM"
            fi
            stop_ticks=$((stop_ticks + 1))
            if (( stop_ticks == 450 )); then
                builtin printf '%s\n' "$stop_ticks" > "$FIXTURE/stop-polls"
                if [[ "$SCENARIO" == publish-ignore-term ]]; then
                    : > "$FIXTURE/advance-publish"
                fi
            fi
            return
        fi
        command sleep "$@"
    }
    if [[ "$FIXTURE_FAULT" == publish-interrupt-* ]]; then
        printf() {
            builtin printf "$@"
            if [[ "$1:${2:-}" == -v:PUBLISH_TERMINAL_POLLS ]]; then
                kill -s "${FIXTURE_FAULT##*-}" "$SCRIPT_PID"
            fi
        }
        python3() {
            if [[ "${3:-}" == stop-publish ]]; then
                : > "$FIXTURE/masked-emergency"
                if [[ "$FIXTURE_FAULT" == publish-interrupt-INT ]]; then
                    kill -TERM "$SCRIPT_PID"
                else
                    kill -INT "$SCRIPT_PID"
                fi
            fi
            command python3 "$@"
        }
    fi
''' + apphost + r'''
    exit 0
fi
if [[ "$FIXTURE_FAULT" == sampler ]]; then
''' + sampler + r'''
fi
mkdir -p "$SILO_ROOT/store-secrets"
printf '%s\n' "$SILO_TEST_SECRET" > "$SILO_ROOT/store-secrets/root-password"
if [[ "$SCENARIO" != stubborn && "$SCENARIO" != separate-session && "$SCENARIO" != success ]]; then
    printf 'unsanitized: %s\n' "$SILO_TEST_SECRET" > "$RESULTS/publish-smoke.log"
fi
printf 'clean smoke evidence\n' > "$RESULTS/health.json"
printf 'must never overwrite live samples\n' > "$RESULTS/host-samples.csv"
python3() {
    if [[ "$FIXTURE_FAULT" == inventory-known && "$1" == -c && "$2" == *shutil.rmtree* ]]; then
        cp "$TEMP_ROOT/workload-2-status" "$FIXTURE/known-child-status"
    fi
    if [[ -f "$FIXTURE/workload-pids" && "$1" == -c && "$2" == *shutil.rmtree* ]]; then
        local pid state
        for pid in $(<"$FIXTURE/workload-pids"); do
            if state="$(awk '{ print $3 }' "/proc/$pid/stat" 2>/dev/null)" && [[ "$state" != Z ]]; then
                printf '%s\n' "$pid" >> "$FIXTURE/removal-while-live"
            fi
        done
    fi
    command python3 "$@"
}
if [[ "$INJECT_LAUNCH_INTERRUPT" == 1 ]]; then
    printf() {
        # Signal the harness at PID assignment, after the new group is active.
        if [[ "$1" == -v && "$2" == WORKLOAD_PID && "$ACTIVE_PHASE" == unit-cameraagent-acceptance ]]; then
            until [[ -s "$FIXTURE/workload-pids" ]]; do sleep 0.02; done
            kill -TERM "$$"
        fi
        builtin printf "$@"
    }
fi
''' + r'''
finish_phase
BUNDLE="$FIXTURE/hyg" OPENNGC="$FIXTURE/openngc"
source "$SCRIPT_DIR/lib/trx-evidence.sh"
''' + unit_runner + PRODUCER[projects:publish])

    @staticmethod
    def executable(path, content):
        path.write_text(content)
        path.chmod(0o700)

    @property
    def first_trx(self):
        return self.upload / "unit-cameraagent/unit-cameraagent-arm64.trx"

    @contextmanager
    def launch(self, scenario, output, *, wrapped=False, launch_interrupt=False, fault=""):
        command = [str(self.harness), str(self.root / "payload.tar"), "unused-digest", "1"]
        if wrapped:
            wrapper = self.root / "runner-step.sh"
            wrapper.write_text('"$FIXTURE/scripts/test:cameraagent-arm64-ci" "$FIXTURE/payload.tar" unused-digest 1\n:\n')
            command = ["bash", "-e", str(wrapper)]
        # The fixture is the nearest subreaper outside the harness. It can
        # clean up a broken implementation without relying on its saved PIDs.
        self.assertFalse(self.adopted_children())
        libc = ctypes.CDLL(None, use_errno=True)
        previous = ctypes.c_int()
        self.assertEqual(libc.prctl(37, ctypes.byref(previous), 0, 0, 0), 0)
        self.assertEqual(libc.prctl(36, 1, 0, 0, 0), 0)
        self.cleanup_signals = []
        try:
            with subprocess.Popen(
                command, start_new_session=True, stdout=output, stderr=subprocess.STDOUT,
                env={**self.env, "SCENARIO": scenario, "FIXTURE_FAULT": fault,
                     "INJECT_LAUNCH_INTERRUPT": str(int(launch_interrupt))},
            ) as process:
                try:
                    yield process
                finally:
                    if process.poll() is None:
                        self.cleanup_signals.append(process.pid)
                        process.kill()
                    process.wait(timeout=2)
                    self.reap_fixture_children(kill=True)
        finally:
            self.assertEqual(libc.prctl(36, previous.value, 0, 0, 0), 0)

    @staticmethod
    def adopted_children():
        return list(map(int, Path("/proc/thread-self/children").read_text().split()))

    def reap_fixture_children(self, *, kill=False):
        deadline = time.monotonic() + 5
        while children := self.adopted_children():
            for pid in children:
                if not os.waitpid(pid, os.WNOHANG)[0] and kill:
                    # The unreaped direct child reserves its PID. This test
                    # process is the sole reaper and has no unrelated children.
                    with suppress(ProcessLookupError):
                        os.kill(pid, signal.SIGKILL)
                        self.cleanup_signals.append(pid)
            self.assertLess(time.monotonic(), deadline, f"fixture children remain: {children}")
            time.sleep(0.02)

    @staticmethod
    def process_stat(pid):
        with suppress(FileNotFoundError):
            return Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
        return None

    def check_retained_evidence(self):
        self.assertEqual((self.upload / "workflow-start.json").read_text(), '{"start":"sentinel"}\n')
        with (self.upload / "host-samples.csv").open() as samples:
            rows = list(csv.reader(samples))
        self.assertGreaterEqual(len(rows), 2, rows)
        self.assertEqual(rows[0][0], "timestamp_utc")
        self.assertTrue(all(len(row) == 9 for row in rows), rows)
        self.assertTrue(self.first_trx.is_file())
        with (self.upload / "phase-durations.csv").open() as timings:
            phases = dict(list(csv.reader(timings))[1:])
        for phase in ("preflight", "build", "unit-cameraagent"):
            self.assertGreaterEqual(int(phases[phase]), 0)
        for path in self.upload.rglob("*"):
            if path.is_file():
                self.assertNotIn(self.secret.encode(), path.read_bytes(), path)
        self.assertFalse((self.upload / "publish-smoke.log").exists())
        self.assertFalse(list(self.upload.rglob("vstest*.log")))
        self.assertFalse(list(self.upload.rglob(".*.trx.*")))
        return phases

    def test_sigint_sigterm_and_sigkill_during_the_second_project(self):
        for sig, scenario in ((signal.SIGINT, "scan-error"), (signal.SIGTERM, "secret"), (signal.SIGKILL, "secret")):
            with self.subTest(signal=sig.name):
                # Give each run a fresh upload and runner-temp directory.
                shutil.rmtree(self.upload)
                self.upload.mkdir()
                self.runner_temp.mkdir(exist_ok=True)
                (self.upload / "workflow-start.json").write_text('{"start":"sentinel"}\n')
                pid_file = self.root / "test.pid"
                pid_file.unlink(missing_ok=True)
                second = self.upload / "unit-cameraagent-acceptance"
                activity = second / "case-activity.log"
                output_path = self.root / "harness.log"
                with output_path.open("w") as output, self.launch(scenario, output) as process:
                    deadline = time.monotonic() + 10
                    while (process.poll() is None and time.monotonic() < deadline
                           and not (activity.exists() and "RunningCase (data row)" in activity.read_text())):
                        time.sleep(0.02)
                    self.assertTrue(activity.exists() and "RunningCase (data row)" in activity.read_text(),
                                    output_path.read_text())
                    self.assertTrue(self.first_trx.exists())
                    self.assertFalse((second / "unit-cameraagent-acceptance-arm64.trx").exists())
                    if sig == signal.SIGKILL:
                        process.kill()
                    else:
                        process.send_signal(sig)
                    self.assertEqual(process.wait(timeout=10), -sig if sig == signal.SIGKILL else 128 + sig,
                                     output_path.read_text())
                    self.reap_fixture_children()
                self.assertEqual(self.cleanup_signals, [])
                if sig == signal.SIGKILL:
                    self.assertFalse((self.upload / "cleanup.json").exists())
                else:
                    self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())
                    self.assertTrue(json.loads((self.upload / "cleanup.json").read_text())["cleanupFailed"])
                shutil.rmtree(self.runner_temp)
                phases = self.check_retained_evidence()
                self.assertIn("Passed FinishedCase [5 ms]", (second / "progress.log").read_text())
                self.assertIn("Starting test: Fixture.Suite.RunningCase", activity.read_text())
                self.assertIn('Active test: ["Fixture.Suite.RunningCase", "RunningCase (data row)"]', activity.read_text())
                self.assertFalse((second / "unit-cameraagent-acceptance-arm64.trx").exists())
                self.assertEqual((self.upload / "health.json").exists(), sig == signal.SIGTERM)
                if sig != signal.SIGKILL:
                    self.assertGreaterEqual(int(phases[f"unit-cameraagent-acceptance-interrupted-{sig.name[3:]}"]), 0)
                else:
                    self.assertNotIn("unit-cameraagent-acceptance", phases)

    def test_cancellation_kills_stubborn_descendants_before_removing_private_state(self):
        for sig, launch_interrupt in ((signal.SIGINT, False), (signal.SIGTERM, False), (signal.SIGTERM, True)):
            with self.subTest(signal=sig.name, launch_interrupt=launch_interrupt):
                pid_file = self.root / "workload-pids"
                term_seen = self.root / "term-seen"
                pid_file.unlink(missing_ok=True)
                term_seen.unlink(missing_ok=True)
                removed = self.root / "removed"
                removed.unlink(missing_ok=True)
                shutil.rmtree(self.upload)
                self.upload.mkdir()
                output_path = self.root / "stubborn.log"
                with output_path.open("w") as output, self.launch("stubborn", output, launch_interrupt=launch_interrupt) as process:
                    group = None
                    deadline = time.monotonic() + 10
                    while not pid_file.exists() and process.poll() is None and time.monotonic() < deadline:
                        time.sleep(0.02)
                    self.assertTrue(pid_file.exists(), output_path.read_text())
                    group, *pids = map(int, pid_file.read_text().split())
                    started = time.monotonic()
                    if not launch_interrupt:
                        process.send_signal(sig)
                    while not term_seen.exists() and process.poll() is None and time.monotonic() - started < 3:
                        time.sleep(0.02)
                    self.assertTrue(term_seen.exists(), output_path.read_text())
                    if not launch_interrupt:
                        process.send_signal(signal.SIGTERM)
                    self.assertEqual(process.wait(timeout=max(0, 7.5 - (time.monotonic() - started))),
                                     128 + sig, output_path.read_text())
                    # The trace wrapper is the session and group leader.
                    for pid in (group, *pids):
                        if stat := self.process_stat(pid):
                            self.assertEqual(stat[0], "Z", f"process {pid} survived cleanup")
                    self.assertFalse((self.root / "removal-while-live").exists())
                    self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())
                    self.assertEqual(json.loads((self.upload / "cleanup.json").read_text()),
                                     {"exitCode": 128 + sig, "cleanupFailed": False, "remainingContainers": 0,
                                      "remainingImages": 0, "remainingNetworks": 0})
                    self.assertEqual(removed.read_text().splitlines(),
                                     ["container hvo-arm64-artifact-test-2", "container silo",
                                      "image agent", "network silo-bridge"])
                    self.assertEqual((self.upload / "health.json").read_text(), "clean smoke evidence\n")
                    self.assertNotIn("warning:", output_path.read_text())
                self.assertEqual(self.cleanup_signals, [])

    def test_wrapper_sigterm_triggers_cleanup_and_retains_sanitized_evidence(self):
        self.check_wrapper_cancellation()

    def test_wrapper_sigterm_after_workload_leader_exit(self):
        self.check_wrapper_cancellation(leader_exits=True)

    def test_wrapper_sigterm_reaps_separate_session_after_leader_exit(self):
        self.check_wrapper_cancellation(leader_exits=True, scenario="separate-session")

    def test_wrapper_sigterm_during_container_stats(self):
        self.check_wrapper_cancellation(fault="sampler")
        samples = (self.upload / "container-samples.jsonl").read_text().splitlines()
        self.assertEqual(len(samples), 1)
        sample = json.loads(samples[0])
        self.assertEqual(sample["ID"], "fixture")
        self.assertEqual(sample["dockerHealth"], {"state": "healthy", "failingStreak": 0})

    def test_wrapper_sigterm_when_old_cancel_marker_is_unwritable(self):
        self.check_wrapper_cancellation(fault="cancel-marker")

    def test_wrapper_sigterm_with_stopped_watcher(self):
        self.check_wrapper_cancellation(fault="watch-stopped")

    def test_inventory_failure_still_reaps_separate_session(self):
        self.check_wrapper_cancellation(leader_exits=True, scenario="separate-session", fault="inventory-adoption")
        self.assertTrue((self.root / "inventory-orphan").exists())
        progress = self.upload / "unit-cameraagent-acceptance/progress.log"
        self.assertIn("child inventory failed during work", progress.read_text())

    def test_inventory_failure_after_term_still_reaps_known_child(self):
        self.check_wrapper_cancellation(leader_exits=True, scenario="separate-session", fault="inventory-known")
        self.assertTrue((self.root / "lost-after-term").exists())
        self.assertTrue((self.root / "stderr-denied").is_file())
        self.assertTrue((self.root / "fallback-denied").exists())
        self.assertEqual((self.root / "known-child-status").read_text(), "1\n")

    def check_wrapper_cancellation(self, *, leader_exits=False, scenario="stubborn", fault=""):
        workload_file = self.root / "workload-pids"
        term_seen = self.root / "term-seen"
        second = self.upload / "unit-cameraagent-acceptance"
        activity = second / "case-activity.log"
        output_path = self.root / "wrapper.log"
        with output_path.open("w") as output, self.launch(scenario, output, wrapped=True, fault=fault) as wrapper:
            with ExitStack() as identities:
                deadline = time.monotonic() + 10
                while wrapper.poll() is None and time.monotonic() < deadline:
                    if workload_file.exists() and activity.exists() and "RunningCase (data row)" in activity.read_text():
                        break
                    time.sleep(0.02)
                else:
                    self.fail(output_path.read_text())

                harness, watchdog = map(int, (self.root / "harness-pids").read_text().split())
                self.assertEqual(self.process_stat(harness)[1], str(wrapper.pid))
                self.assertIsNotNone(self.process_stat(watchdog))
                group, *pids = map(int, workload_file.read_text().split())
                if fault == "sampler":
                    stats_pid = int(self.wait_for_fixture_file("stats-pid", wrapper, output_path).read_text())
                    pids.append(stats_pid)
                if scenario == "separate-session":
                    self.assertEqual(os.getsid(pids[-1]), pids[-1])
                    decoy = identities.enter_context(subprocess.Popen(["sleep", "30"], start_new_session=True))
                    identities.callback(decoy.terminate)
                if leader_exits:
                    supervisor, supervisor_birth, leader_birth = map(int, (self.root / "workload-owners").read_text().split())
                    deadline = time.monotonic() + 2
                    supervisor_fd = identities.enter_context(owned_pidfd(supervisor, harness, supervisor_birth))
                    leader_fd = identities.enter_context(owned_pidfd(group, supervisor, leader_birth))
                    self.assertFalse(select.select([supervisor_fd], [], [], 0)[0])
                    signal.pidfd_send_signal(supervisor_fd.fileno(), signal.SIGSTOP)
                    while self.process_stat(supervisor)[0] != "T" and time.monotonic() < deadline:
                        time.sleep(0.02)
                    self.assertEqual(self.process_stat(supervisor)[0], "T")
                    signal.pidfd_send_signal(leader_fd.fileno(), signal.SIGKILL)
                    while self.process_stat(group)[0] != "Z" and time.monotonic() < deadline:
                        time.sleep(0.02)
                    self.assertEqual(self.process_stat(group)[0], "Z")
                    self.assertIsNotNone(self.process_stat(pids[-1]))
                if fault == "watch-stopped":
                    harness_birth, watcher_birth = map(int, (self.root / "harness-owners").read_text().split())
                    supervisor, supervisor_birth, leader_birth = map(int, (self.root / "workload-owners").read_text().split())
                    harness_fd = identities.enter_context(owned_pidfd(harness, wrapper.pid, harness_birth))
                    watcher_fd = identities.enter_context(owned_pidfd(watchdog, harness, watcher_birth))
                    owner_fd = identities.enter_context(owned_pidfd(supervisor, harness, supervisor_birth))
                    leader_fd = identities.enter_context(owned_pidfd(group, supervisor, leader_birth))
                    self.assertFalse(select.select([harness_fd, owner_fd], [], [], 0)[0])
                    signal.pidfd_send_signal(harness_fd.fileno(), signal.SIGSTOP)
                    signal.pidfd_send_signal(watcher_fd.fileno(), signal.SIGSTOP)
                    signal.pidfd_send_signal(leader_fd.fileno(), signal.SIGSTOP)
                    deadline = time.monotonic() + 2
                    while any(self.process_stat(pid)[0] != "T" for pid in (harness, watchdog, group)):
                        self.assertLess(time.monotonic(), deadline)
                        time.sleep(0.02)
                started = time.monotonic()
                wrapper.send_signal(signal.SIGTERM)
                self.assertEqual(wrapper.wait(timeout=2), -signal.SIGTERM)
                if fault == "watch-stopped":
                    signal.pidfd_send_signal(harness_fd.fileno(), signal.SIGCONT)
                if leader_exits:
                    pipe = self.runner_temp / "hvo-arm64-artifact-test-2" / "cancel-pipe"
                    with os.fdopen(os.open(pipe, os.O_RDONLY | os.O_NONBLOCK), "rb") as reader:
                        while True:
                            try:
                                self.assertEqual(os.read(reader.fileno(), 1), b"")
                                break
                            except BlockingIOError:
                                self.assertLess(time.monotonic() - started, 2, output_path.read_text())
                                time.sleep(0.02)
                    signal.pidfd_send_signal(supervisor_fd.fileno(), signal.SIGCONT)
                while not term_seen.exists() and time.monotonic() - started < 2:
                    time.sleep(0.02)
                self.assertTrue(term_seen.exists(), output_path.read_text())
                while (stat := self.process_stat(harness)) and stat[0] != "Z" and time.monotonic() - started < 7.5:
                    time.sleep(0.02)
                self.assertTrue(stat is None or stat[0] == "Z", output_path.read_text())
                self.assertIsNone(self.process_stat(watchdog), "watchdog was not reaped")
                for pid in (group, *pids):
                    if leader_exits or fault == "watch-stopped":
                        self.assertIsNone(self.process_stat(pid), f"process {pid} was not reaped")
                    elif stat := self.process_stat(pid):
                        self.assertEqual(stat[0], "Z", f"process {pid} survived cleanup")
                if fault == "sampler":
                    self.assertIsNone(self.process_stat(stats_pid))
                if scenario == "separate-session":
                    self.assertIsNone(decoy.poll())
            self.reap_fixture_children()
        self.assertEqual(self.cleanup_signals, [])

        phases = self.check_retained_evidence()
        self.assertGreaterEqual(int(phases["unit-cameraagent-acceptance-interrupted-TERM"]), 0)
        self.assertIn('outcome="Passed"', self.first_trx.read_text())
        self.assertIn("Passed FinishedCase [5 ms]", (second / "progress.log").read_text())
        self.assertIn('Active test: ["Fixture.Suite.RunningCase", "RunningCase (data row)"]', activity.read_text())
        self.assertFalse((second / "unit-cameraagent-acceptance-arm64.trx").exists())
        self.assertEqual((self.upload / "health.json").read_text(), "clean smoke evidence\n")
        inspection, = json.loads((self.upload / "container-inspect.json").read_text())
        self.assertEqual(inspection["Config"]["Env"], ["ASPNETCORE_ENVIRONMENT=Production"])
        self.assertEqual(inspection["NetworkSettings"]["Networks"]["silo"], {"Aliases": ["agent"]})
        self.assertFalse((self.root / "removal-while-live").exists())
        self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())
        self.assertFalse((self.upload / "cleanup-errors.txt").exists())
        self.assertEqual(json.loads((self.upload / "cleanup.json").read_text()),
                         {"exitCode": 143, "cleanupFailed": False, "remainingContainers": 0,
                          "remainingImages": 0, "remainingNetworks": 0})
        self.assertEqual((self.root / "removed").read_text().splitlines(),
                         ["container hvo-arm64-artifact-test-2", "container silo", "image agent", "network silo-bridge"])

    def wait_for_fixture_file(self, name, process, output):
        path = self.root / name
        deadline = time.monotonic() + 10
        while not path.exists() and process.poll() is None and time.monotonic() < deadline:
            time.sleep(0.02)
        self.assertTrue(path.exists(), output.read_text())
        return path

    def check_pre_exec_cancel(self, fault):
        output_path = self.root / "pre-exec.log"
        with output_path.open("w") as output, self.launch("stubborn", output, wrapped=True, fault=fault) as wrapper:
            pid = int(self.wait_for_fixture_file("pre-exec-pid", wrapper, output_path).read_text())
            deadline = time.monotonic() + 2
            while self.process_stat(pid)[0] != "T" and time.monotonic() < deadline:
                time.sleep(0.02)
            self.assertEqual(self.process_stat(pid)[0], "T")
            self.assertEqual(os.getpgid(pid) == pid, fault == "before-exec")
            harness, _ = map(int, (self.root / "harness-pids").read_text().split())
            started = time.monotonic()
            wrapper.terminate()
            self.assertEqual(wrapper.wait(timeout=2), -signal.SIGTERM)
            while self.process_stat(harness) and self.process_stat(harness)[0] != "Z" and time.monotonic() - started < 7.5:
                time.sleep(0.02)
            self.assertIsNone(self.process_stat(pid), f"pre-exec child {pid} was not reaped")
            self.assertFalse((self.root / "test.pid").exists())
            self.assertTrue((self.upload / "cleanup.json").exists(), output_path.read_text())
            self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())
            self.assertEqual(json.loads((self.upload / "cleanup.json").read_text())["exitCode"], 143)
            self.assertTrue(self.first_trx.exists())
            self.reap_fixture_children()
        self.assertEqual(self.cleanup_signals, [])

    def test_wrapper_loss_before_sets_id(self):
        self.check_pre_exec_cancel("before-setsid")

    def test_wrapper_loss_after_sets_id_before_exec(self):
        self.check_pre_exec_cancel("before-exec")

    def test_watchdog_initialization_error_fails_closed(self):
        output_path = self.root / "watch-init.log"
        with output_path.open("w") as output, self.launch("success", output, fault="watch-init") as harness:
            self.assertEqual(harness.wait(timeout=7.5), 1, output_path.read_text())
        self.assertEqual(self.cleanup_signals, [])
        logs = [output_path, *self.upload.glob("unit-*/progress.log")]
        self.assertTrue(any("wrapper watchdog stopped unexpectedly" in log.read_text() for log in logs))
        self.assertFalse((self.root / "test.pid").exists())

    def test_supervisor_preserves_launch_and_timeout_status(self):
        output_path = self.root / "status.log"
        with output_path.open("w") as output, self.launch("success", output, fault="status-controls") as harness:
            self.assertEqual(harness.wait(timeout=7.5), 0, output_path.read_text())
        self.assertEqual(self.cleanup_signals, [])

    def test_watchdog_exit_stops_active_workload(self):
        output_path = self.root / "watch-exit.log"
        with output_path.open("w") as output, self.launch("stubborn", output) as harness:
            workload = self.wait_for_fixture_file("workload-pids", harness, output_path)
            _, watchdog = map(int, (self.root / "harness-pids").read_text().split())
            _, watcher_birth = map(int, (self.root / "harness-owners").read_text().split())
            with owned_pidfd(watchdog, harness.pid, watcher_birth) as identity:
                signal.pidfd_send_signal(identity.fileno(), signal.SIGKILL)
            self.assertEqual(harness.wait(timeout=7.5), 1, output_path.read_text())
            self.assertTrue((self.root / "term-seen").exists())
            for pid in map(int, workload.read_text().split()):
                self.assertIsNone(self.process_stat(pid))
        self.assertEqual(self.cleanup_signals, [])
        progress = self.upload / "unit-cameraagent-acceptance/progress.log"
        self.assertIn("wrapper watchdog stopped unexpectedly", progress.read_text())
        self.check_retained_evidence()

    def test_denied_inventory_prevents_launch(self):
        output_path = self.root / "inventory-init.log"
        with output_path.open("w") as output, self.launch("success", output, fault="inventory-init") as harness:
            self.assertEqual(harness.wait(timeout=7.5), 1, output_path.read_text())
        self.assertFalse((self.root / "unit-invoked").exists())
        self.assertEqual(self.cleanup_signals, [])
        progress = self.upload / "unit-cameraagent/progress.log"
        self.assertIn("child inventory unavailable before launch", progress.read_text())

    def test_inventory_failure_stops_active_host_sampler(self):
        output_path = self.root / "inventory-sampler.log"
        with output_path.open("w") as output, self.launch("success", output, fault="inventory-sampler") as harness:
            self.assertEqual(harness.wait(timeout=7.5), 1, output_path.read_text())
            child = int((self.root / "sampler-child").read_text())
            self.assertIsNone(self.process_stat(child))
        self.assertEqual(self.cleanup_signals, [])
        self.assertTrue(json.loads((self.upload / "cleanup.json").read_text())["cleanupFailed"])
        self.assertTrue(self.first_trx.exists())

    def check_apphost(self, scenario, status, *, term, message="", timeout=7.5, fault=""):
        output_path = self.root / "apphost.log"
        with output_path.open("w") as output, self.launch(scenario, output, fault=fault) as process:
            self.assertEqual(process.wait(timeout=timeout), status, output_path.read_text())
        self.assertEqual((self.root / "apphost-term").exists(), term)
        self.assertIn(message, output_path.read_text())
        result = json.loads((self.upload / "cleanup.json").read_text())
        self.assertEqual(result["exitCode"], status)
        self.assertEqual(self.cleanup_signals, [])

    def test_published_apphost_stops_cleanly_after_readiness(self):
        self.check_apphost("publish-ok", 0, term=True)

    def test_published_apphost_early_exit_and_failed_stop(self):
        self.check_apphost("publish-early-exit", 1, term=False, message="exited before startup completed")
        shutil.rmtree(self.upload)
        self.upload.mkdir()
        self.check_apphost("publish-bad-exit", 1, term=True, message="did not stop cleanly")

    def test_published_apphost_stops_when_marker_write_fails(self):
        self.check_apphost("publish-marker-error", 1, term=True, message="stop-publish")
        self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())

    def test_publish_marker_stat_failure_stops_live_apphost(self):
        self.check_apphost("publish-ok", 1, term=True, message="did not stop cleanly", fault="marker-stat")
        self.assertTrue((self.root / "marker-stat-failed").exists())
        self.assertIn("publish stop marker could not be checked", (self.upload / "publish-smoke.log").read_text())
        self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())

    def test_publish_marker_stat_failure_with_unwritable_log(self):
        self.check_apphost("publish-ok", 1, term=True, message="did not stop cleanly", fault="marker-stat-log")
        self.assertTrue((self.root / "marker-stat-failed").exists())
        self.assertTrue((self.root / "stderr-denied").is_file())
        log = (self.upload / "publish-smoke.log").read_text()
        self.assertIn("CameraAgent Silo storage state silo-ready", log)
        self.assertNotIn(self.secret, log)
        self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())

    def test_publish_cancellation_skips_marker_stat(self):
        output_path = self.root / "apphost-cancel.log"
        with output_path.open("w") as output, self.launch("publish-cancel-marker", output, fault="marker-cancel") as harness:
            supervisor, started, pid, birth = self.publish_identities(harness, output_path)
            with owned_pidfd(supervisor, harness.pid, started) as owner, owned_pidfd(pid, supervisor, birth) as leader:
                self.assertFalse(select.select([leader, owner], [], [], 0)[0])
                harness.terminate()
                self.assertEqual(harness.wait(timeout=7.5), 143, output_path.read_text())
                self.assertTrue(select.select([leader], [], [], 0)[0])
        self.assertTrue((self.root / "apphost-term").exists())
        self.assertFalse((self.root / "marker-stat-failed").exists())
        self.assertEqual(self.cleanup_signals, [])
        self.assertEqual(json.loads((self.upload / "cleanup.json").read_text())["exitCode"], 143)

    def test_healthy_publish_supervisor_finishes_forced_stop(self):
        real_ticks = os.environ.get("ARM64_FIXTURE_REAL_PUBLISH_STOP") == "1"
        self.check_apphost("publish-ignore-term", 1, term=True, message="did not stop cleanly",
                           timeout=50 if real_ticks else 7.5, fault="publish-clock")
        if not real_ticks:
            self.assertEqual((self.root / "stop-polls").read_text(), "450\n")
        log = (self.upload / "publish-smoke.log").read_text()
        self.assertIn("CameraAgent Silo storage state silo-ready", log)
        self.assertNotIn(self.secret, log)
        inspection = json.loads((self.upload / "container-inspect.json").read_text())
        self.assertEqual(inspection[0]["Config"]["Env"], ["ASPNETCORE_ENVIRONMENT=Production"])
        self.assertEqual((self.root / "removed").read_text().splitlines(),
                         ["container hvo-arm64-artifact-test-2", "container silo", "image agent", "network silo-bridge"])
        self.assertEqual(json.loads((self.upload / "cleanup.json").read_text()),
                         {"exitCode": 1, "cleanupFailed": False, "remainingContainers": 0,
                          "remainingImages": 0, "remainingNetworks": 0})

    def test_published_apphost_stalled_supervisor_is_bounded(self):
        self.check_stalled_apphost()

    def test_publish_emergency_stop_survives_interrupt(self):
        self.check_stalled_apphost("INT", 130)

    def test_publish_emergency_stop_survives_termination(self):
        self.check_stalled_apphost("TERM", 143)

    def test_publish_supervisor_stalls_during_interrupt(self):
        self.check_stalled_apphost("INT", 130, late=True)

    def test_publish_supervisor_stalls_during_termination(self):
        self.check_stalled_apphost("TERM", 143, late=True)

    def check_stalled_apphost(self, interrupt=None, status=1, *, late=False):
        real_ticks = not late and os.environ.get("ARM64_FIXTURE_REAL_PUBLISH_STOP") == "1"
        started = time.monotonic()
        output_path = self.root / "apphost-stall.log"
        fault = f"publish-interrupt-{interrupt}" if interrupt and not late else ""
        scenario = "publish-late-stall" if late else "publish-stall"
        with output_path.open("w") as output, self.launch(scenario, output, fault=fault) as harness:
            supervisor, started_supervisor, pid, birth = self.publish_identities(harness, output_path)
            with owned_pidfd(supervisor, harness.pid, started_supervisor) as owner, owned_pidfd(pid, supervisor, birth) as leader:
                self.assertFalse(select.select([owner, leader], [], [], 0)[0])
                timeout = 50 if real_ticks else 7.5
                if late:
                    self.assertNotIn(process_stat(supervisor)[0], (b"T", b"t"))
                    cancelled_at = time.monotonic()
                    harness.send_signal(getattr(signal, f"SIG{interrupt}"))
                    # The first poll and the real TERM must both precede the
                    # stop, while both verified identities are still live.
                    self.wait_for_fixture_file("cleanup-poll", harness, output_path)
                    self.wait_for_fixture_file("apphost-term", harness, output_path)
                    self.assertFalse(select.select([owner, leader], [], [], 0)[0])
                    timeout -= time.monotonic() - cancelled_at
                signal.pidfd_send_signal(owner.fileno(), signal.SIGSTOP)
                if not late:
                    (self.root / "apphost-release").touch()
                self.assertEqual(harness.wait(timeout=timeout), status, output_path.read_text())
                # This check runs before leaving launch(), whose failure
                # cleanup would otherwise fix a leaked process.
                self.assertTrue(select.select([leader], [], [], 0)[0], "apphost survived the harness stop")
                self.assertTrue(select.select([owner], [], [], 0)[0], "supervisor survived emergency cleanup")
            self.reap_fixture_children()
        if interrupt:
            if not late:
                self.assertTrue((self.root / "masked-emergency").exists())
            phases = (self.upload / "phase-durations.csv").read_text()
            self.assertIn(f"publish-smoke-interrupted-{interrupt},", phases)
            self.assertEqual(phases.count("publish-smoke-interrupted-"), 1)
        else:
            self.assertIn("process group did not stop", output_path.read_text())
        if real_ticks:
            self.assertGreaterEqual(time.monotonic() - started, 45)
        elif late:
            self.assertFalse((self.root / "stop-polls").exists())
        else:
            self.assertEqual((self.root / "stop-polls").read_text(), "450\n")
        self.assertEqual(self.cleanup_signals, [])
        result = json.loads((self.upload / "cleanup.json").read_text())
        self.assertEqual(result["exitCode"], status)
        self.assertTrue(result["cleanupFailed"])
        self.assertIn("published-process-cleanup-failed", (self.upload / "cleanup-errors.txt").read_text())
        self.assertFalse((self.upload / "publish-smoke.log").exists())
        self.assertTrue((self.runner_temp / "hvo-arm64-artifact-test-2").is_dir())

    def publish_identities(self, harness, output):
        self.wait_for_fixture_file("apphost-ready", harness, output)
        marker = self.wait_for_fixture_file("publish-supervisor", harness, output)
        supervisor, started = map(int, marker.read_text().split())
        deadline = time.monotonic() + 2
        identity = self.runner_temp / "hvo-arm64-artifact-test-2/publish-status.pid"
        while not identity.exists() or not identity.read_text().strip():
            self.assertLess(time.monotonic(), deadline, output.read_text())
            time.sleep(0.02)
        pid, birth = map(int, identity.read_text().split())
        return supervisor, started, pid, birth

    def test_adopted_apphost_cannot_stall_fixture_controller(self):
        output_path = self.root / "apphost-adopted.log"
        with output_path.open("w") as output, self.launch("publish-adopted", output) as harness:
            supervisor, started, pid, birth = self.publish_identities(harness, output_path)
            with owned_pidfd(supervisor, harness.pid, started) as owner:
                signal.pidfd_send_signal(owner.fileno(), signal.SIGKILL)
                self.assertTrue(select.select([owner], [], [], 2)[0])
            self.assertEqual(int(process_stat(pid)[1]), os.getpid())
            with self.assertRaises(ProcessLookupError), owned_pidfd(pid, supervisor, birth):
                self.fail("an adopted child passed the original ownership check")
            (self.root / "apphost-release").touch()
            self.assertEqual(harness.wait(timeout=7.5), 1, output_path.read_text())
        self.assertIn(pid, self.cleanup_signals, "the disposable adopter did not collect the rejected orphan")
        self.assertIn("exited before startup completed", output_path.read_text())
        self.assertFalse((self.upload / "publish-smoke.log").exists())

    def test_verified_signal_rejects_substituted_identity(self):
        with subprocess.Popen(["sleep", "30"]) as decoy:
            try:
                birth = int(process_stat(decoy.pid)[19])
                with self.assertRaises(ProcessLookupError), owned_pidfd(decoy.pid, os.getpid(), birth + 1):
                    self.fail("a different process generation was accepted")
                with self.assertRaises(ProcessLookupError), owned_pidfd(decoy.pid, decoy.pid, birth):
                    self.fail("a different parent was accepted")
                self.assertIsNone(decoy.poll())
            finally:
                decoy.terminate()

    def test_success_reaps_watchdog_without_an_interrupt(self):
        result = self.root / "wrapper.log"
        with result.open("w") as output, self.launch("success", output, wrapped=True) as wrapper:
            self.assertEqual(wrapper.wait(timeout=10), 0, result.read_text())
        _, watchdog = map(int, (self.root / "harness-pids").read_text().split())
        self.assertIsNone(self.process_stat(watchdog), "watchdog was not reaped")
        phases = self.check_retained_evidence()
        self.assertFalse(any("-interrupted-" in phase for phase in phases), phases)
        self.assertFalse((self.runner_temp / "hvo-arm64-artifact-test-2").exists())

    def test_trx_survives_nonzero_test_exit_and_validation_failure(self):
        for scenario, status, outcome in (("failed-process", 23, "Passed"), ("rejected-trx", 1, "NotExecuted")):
            with self.subTest(scenario=scenario):
                self.first_trx.unlink(missing_ok=True)
                output_path = self.root / "harness.log"
                with output_path.open("w") as output, self.launch(scenario, output) as process:
                    self.assertEqual(process.wait(timeout=10), status, output_path.read_text())
                self.assertIn(f'outcome="{outcome}"', self.first_trx.read_text())
                self.assertFalse((self.upload / "unit-cameraagent-acceptance").exists())
                attachment = self.first_trx.parent / "attachment/case.txt"
                self.assertEqual(attachment.read_text(), "test attachment\n")
                self.check_retained_evidence()

    def test_refuses_overlapping_upload_and_private_paths(self):
        private = self.runner_temp / "hvo-arm64-artifact-test-2"
        alias = self.root / "alias"
        alias.symlink_to(self.runner_temp, target_is_directory=True)
        for upload in (alias, alias / private.name / "upload"):
            with self.subTest(upload=upload):
                result = subprocess.run(
                    [str(self.harness), str(self.root / "payload.tar"), "unused-digest", "1"],
                    env={**self.env, "HVO_ARM64_RESULTS_ROOT": str(upload)},
                    capture_output=True, text=True, timeout=10,
                )
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertIn("must use separate directory trees", result.stderr)
                self.assertFalse(private.exists())


class SiloStartupTests(unittest.TestCase):
    def test_bootstraps_two_private_writers_with_their_own_routes(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            output = root / "evidence"
            output.mkdir()
            writers = [SimpleNamespace(bucket=f"bucket-{index}", access=secrets.token_hex(12),
                                       secret=secrets.token_hex(24)) for index in range(2)]
            host, service = "172.18.0.2", "internal-silo"
            old_umask = os.umask(0o077)
            try:
                with patch.object(smoke, "SmokeDocker") as docker, patch.object(smoke, "private_bridge") as bridge, \
                     patch.object(smoke, "local_store", return_value=("silo-id", host, "admin", "password", {})) as store, \
                     patch.object(smoke, "bootstrap", side_effect=[(writer, "store", "binding") for writer in writers]) as boot:
                    smoke.prepare_silo("run", service, root / "silo", root / "host", root / "container", output)
            finally:
                os.umask(old_umask)
            docker.return_value.run.assert_called_once_with(
                "pull", "--platform", f"linux/{smoke.Docker.arch(os.uname().machine)}", smoke.IMAGE, seconds=120)
            self.assertEqual(store.call_args.args[-1], service)
            bridge.assert_called_once_with(docker.return_value, service, ("silo-id",))
            self.assertEqual(boot.call_count, 2)
            self.assertNotEqual(boot.call_args_list[0].args[3], boot.call_args_list[1].args[3])
            for folder, endpoint, writer in zip(("host", "container"), (host, service), writers, strict=True):
                settings = root / folder
                self.assertEqual(settings.stat().st_mode & 0o777, 0o700)
                values = {item.name.removeprefix(smoke.SETTINGS): item.read_text() for item in settings.iterdir()}
                self.assertEqual(values, {"StateContract": smoke.STATE, "Endpoint": f"http://{endpoint}:9000",
                                          "Bucket": writer.bucket, "StoreId": "store", "StorageBindingId": "binding",
                                          "WriterGeneration": "1", "AccessKey": writer.access, "SecretKey": writer.secret})
                self.assertTrue(all(item.stat().st_mode & 0o777 == 0o600 for item in settings.iterdir()))
                self.assertNotIn(writer.secret, (output / "silo-runtime.json").read_text())
            self.assertNotIn(host, (output / "silo-runtime.json").read_text())

    def test_refuses_public_ports_noninternal_networks_and_unexpected_peers(self):
        service = "internal-silo"
        base = {"Id": "bridge-id", "Driver": "bridge", "Internal": True, "Containers": {"silo": {}, "camera": {}}}
        endpoints = {service: {"NetworkID": "bridge-id"}}
        container = {"HostConfig": {"PortBindings": None, "PublishAllPorts": False},
                     "NetworkSettings": {"Networks": endpoints}}
        for fault in (None, "external", "published", "second-network", "foreign-peer"):
            with self.subTest(fault=fault):
                network = copy.deepcopy(base)
                camera = copy.deepcopy(container) | {"Id": "camera"}
                if fault == "external":
                    network["Internal"] = False
                elif fault == "published":
                    camera["HostConfig"]["PortBindings"] = {"8080/tcp": [{"HostPort": "8080"}]}
                elif fault == "second-network":
                    camera["NetworkSettings"]["Networks"]["outside"] = {"NetworkID": "outside-id"}
                elif fault == "foreign-peer":
                    network["Containers"]["foreign"] = {}
                docker = Mock()
                docker.inspect.side_effect = [network, container | {"Id": "silo"}, camera]
                if fault is None:
                    smoke.private_bridge(docker, service, (service, "camera"))
                else:
                    with self.assertRaises(smoke.QualificationError):
                        smoke.private_bridge(docker, service, (service, "camera"))

    def test_smoke_graph_materializes_and_stores_the_annotated_preview(self):
        start = HARNESS.index('\n(\n    umask 077\n    printf')
        end = HARNESS.index('\nstart_phase publish-smoke', start)
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            config = root / "config.json"
            publish = root / "publish-config.json"
            subprocess.run(["bash", "-e", "-c", HARNESS[start:end]], check=True, env={
                **os.environ, "OWNER_PASSWORD": "fixture-password", "PASSWORD_PATH": str(root / "password"),
                "REPO_ROOT": str(ROOT), "RUN_KEY": "fixture", "CONFIG_PATH": str(config),
                "PUBLISH_SMOKE_CONFIG": str(publish),
            })
            smoke_config = json.loads(config.read_text())
            steps = {step["id"]: step for step in smoke_config["pipeline"]["steps"]}
            materializer = steps["presentation-materializer"]
            self.assertEqual(materializer["type"], "PresentationMaterializer")
            self.assertEqual(materializer["options"]["basePreviewVariant"], steps["preview"]["options"]["outputVariant"])
            self.assertEqual(set(materializer["dependsOn"]), {"preview", "scene-presentation", "frame-facts", "overlay-manifest"})
            self.assertIn("presentation-materializer", steps["storage"]["dependsOn"])
            self.assertEqual(steps["preview"]["dependsOn"], ["smoke-stack"])
            self.assertEqual(steps["smoke-stack"]["dependsOn"], ["smoke-linear"])
            self.assertEqual(steps["smoke-stack"]["options"]["windowSize"], 1)
            self.assertEqual(smoke_config["rig"]["readout"]["pixelFormat"], "Mono16")
            facts = steps["frame-facts"]["options"]
            self.assertEqual((facts["widthPixels"], facts["heightPixels"]), (160, 120))
            self.assertEqual(json.loads(publish.read_text())["pipeline"], smoke_config["pipeline"])

    def test_cameraagent_launches_use_separate_key_per_file_directories(self):
        setup, publish = HARNESS.split('start_phase publish-smoke\n', 1)
        publish, container = publish.split('timeout 60 docker run --detach', 1)
        self.assertIn('prepare "$RUN_KEY" "$SILO_NETWORK"', setup)
        self.assertIn('supervise "$PUBLISH_STATUS" "$STOP_PUBLISH" ./HVO.SkyMonitor.CameraAgent', publish)
        self.assertIn('HVO_KEY_PER_FILE_DIRECTORY="$PUBLISH_SILO_SETTINGS"', publish)
        self.assertIn('ASPNETCORE_URLS=http://127.0.0.1:0', publish)
        self.assertIn('grep -Fq "$SILO_READY_SIGNAL"', publish)
        self.assertIn('--network "$SILO_NETWORK"', container)
        self.assertIn('source=$CONTAINER_SILO_SETTINGS,target=/run/hvo-silo-settings,readonly', container)
        self.assertIn('--env HVO_KEY_PER_FILE_DIRECTORY=/run/hvo-silo-settings', container)
        self.assertNotIn("options.storageRoot", HARNESS)


class CleanupTests(unittest.TestCase):
    # Exercise the real trap and cleanup functions while modelling a Docker daemon's label inventories.
    DOCKER = r'''
timeout() { shift; "$@"; }
docker() {
    local kind="$1" action="$2" resource label
    local last="${@: -1}"
    if [[ "$kind" == info ]]; then
        printf 'fixture-daemon\n'
        return 0
    fi
    case "$action" in
        ls)
            case "$SCENARIO:$kind" in
                inventory-error:network|process-cleanup-error:network) return 5 ;;
            esac
            for resource in "$FIXTURE/$kind/"*; do
                [[ -f "$resource" ]] || continue
                label="$(<"$resource")"
                [[ -n "$label" ]] || continue
                case "$last" in
                    "label=$OWNERSHIP_LABEL_KEY=$label"|"label=$OWNERSHIP_LABEL_KEY")
                        printf '%s\n' "${resource##*/}"
                        ;;
                esac
            done
            ;;
        inspect)
            [[ -f "$FIXTURE/$kind/$last" ]] || return 1
            if [[ "$SCENARIO:$kind" == ownership-mismatch:network ]]; then
                printf 'other-run\n'
            elif [[ "$kind:$last" == "container:$CONTAINER" && $# == 3 ]]; then
                jq -n --arg token "$INSTALL_TOKEN" \
                    '[{Config:{Env:["InstallationVerification__Token="+$token,"ASPNETCORE_ENVIRONMENT=Production"]},
                       NetworkSettings:{Networks:{silo:{IPAddress:"192.0.2.42",Aliases:["agent"]}}}}]'
            else
                cat "$FIXTURE/$kind/$last"
            fi
            ;;
        rm)
            printf '%s %s\n' "$kind" "$last" >> "$FIXTURE/removed"
            rm "$FIXTURE/$kind/$last"
            ;;
        *) return 9 ;;
    esac
}
'''

    FIXTURE = r'''
mkdir -p "$RESULTS" "$UPLOAD_RESULTS" "$FIXTURE"/{container,image,network} "$SILO_ROOT/store-secrets"
touch "$FIXTURE/network/unlabelled-bridge"
printf '%s\n' "$RUN_KEY" > "$FIXTURE/network/silo-bridge"
if [[ "$SCENARIO" != partial && "$SCENARIO" != stale ]]; then
    printf '%s\n' "$RUN_KEY" | tee "$FIXTURE/container/silo" "$FIXTURE/container/camera" >/dev/null
    printf '%s\n' "$RUN_ID-$PRODUCER_ATTEMPT" > "$FIXTURE/image/agent"
fi
printf '%s' "$SILO_TEST_SECRET" > "$SILO_ROOT/store-secrets/root-password"
if [[ "$SCENARIO" == secret ]]; then
    printf '%s\n' "$SILO_TEST_SECRET" > "$RESULTS/leak.log"
fi
printf 'header\n1,2,3,4,5,6,7,8,9\n' > "$HOST_SAMPLES"
if [[ "$SCENARIO" == process-cleanup-error ]]; then
    WORKLOAD_PID=$$
    PI_MODEL='Raspberry Pi fixture'
    read_throttle() { printf 'throttled=0x1'; }
    printf 'header\n' > "$HOST_SAMPLES"
fi
printf '0\n' > "$TEMP_ROOT/host-sampler-status"
(:) &
SAMPLER_PID=$!
trap 'CLEANUP_STATUS=$?; cleanup' EXIT
trap 'exit 143' TERM
if [[ "$SCENARIO" == stale ]]; then
    require_clean_docker_inventory
fi
DOCKER_RESOURCES_ACTIVE=true
case "$SCENARIO" in
    cancel)
        mkfifo -m 600 -- "$CANCEL_PIPE"
        exec {CANCEL_FD}<>"$CANCEL_PIPE"
        WORKLOAD_STATUS="$TEMP_ROOT/journal-workload-status"
        start_background WORKLOAD_PID supervise "$WORKLOAD_STATUS" "" bash -c '
            printf "%s\n" "$$" > "$2"
            printf "{\"journal\":\"unavailable\"}\n" > "$1"
            exec sleep 30
        ' fixture "$TEMP_ROOT/health-sample-0.json" "$FIXTURE/journal-worker-pid"
        printf '%s\n' "$WORKLOAD_PID" > "$FIXTURE/journal-supervisor-pid"
        while [[ ! -s "$TEMP_ROOT/health-sample-0.json" ]]; do sleep 0.01; done
        printf '{"journal":"sample-interrupted"}\n' > "$TEMP_ROOT/health-sample-1.json"
        printf '{' > "$TEMP_ROOT/health-sample-1.tmp"
        kill -TERM "$$"
        ;;
    partial) exit 23 ;;
esac
'''

    def run_cleanup(self, scenario):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            prefix = HARNESS[:HARNESS.index('\nif [[ $# -ne 3')]
            prefix = prefix.replace('SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"',
                                    'SCRIPT_DIR="$TEST_SCRIPTS"')
            fixture = root / "fixture"
            results = root / "results"
            env = {**os.environ, "RUNNER_TEMP": directory, "TEST_SCRIPTS": str(ROOT / "scripts"),
                   "HVO_ARM64_RESULTS_ROOT": str(results), "GITHUB_RUN_ID": "fixture", "GITHUB_RUN_ATTEMPT": "2",
                   "FIXTURE": str(fixture), "SCENARIO": scenario, "SILO_TEST_SECRET": secrets.token_hex(24)}
            process = subprocess.run(["bash", "-c", prefix + self.DOCKER + self.FIXTURE,
                                      "fixture", "payload.tar", "unused-digest", "1"],
                                     env=env, capture_output=True, text=True, timeout=10)
            self.assertEqual((root / "hvo-arm64-fixture-2").exists(), scenario == "process-cleanup-error", process.stderr)
            self.assertFalse((results / "leak.log").exists())
            self.assertTrue((fixture / "network/unlabelled-bridge").exists())
            if scenario == "cancel":
                for identity in ("journal-worker-pid", "journal-supervisor-pid"):
                    self.assertIsNone(EvidencePersistenceTests.process_stat(int((fixture / identity).read_text())))
                rows = [json.loads(line) for line in (results / "health-samples.jsonl").read_text().splitlines()]
                self.assertEqual(rows, [{"journal": "unavailable"}, {"journal": "sample-interrupted"}])
            removed = fixture / "removed"
            errors = results / "cleanup-errors.txt"
            return SimpleNamespace(
                code=process.returncode,
                evidence=json.loads((results / "cleanup.json").read_text()),
                removed=removed.read_text().splitlines() if removed.exists() else [],
                errors=errors.read_text().splitlines() if errors.exists() else [],
                published_postflight=(results / "postflight.json").exists(),
            )

    def test_success_failure_and_cancel_remove_only_owned_resources(self):
        for scenario, expected in (("success", 0), ("partial", 23), ("cancel", 143), ("secret", 1)):
            with self.subTest(scenario=scenario):
                run = self.run_cleanup(scenario)
                self.assertEqual(run.code, expected)
                self.assertEqual(run.evidence, {"exitCode": expected, "cleanupFailed": scenario == "secret",
                                               "remainingContainers": 0, "remainingImages": 0, "remainingNetworks": 0})
                self.assertEqual(run.removed[-1], "network silo-bridge")
                self.assertEqual(set(run.removed[:-1]), set() if scenario == "partial"
                                 else {"container camera", "container silo", "image agent"})

    def test_stale_or_unverifiable_network_fails_closed(self):
        for scenario, count in (("stale", -1), ("ownership-mismatch", 1), ("inventory-error", -1)):
            with self.subTest(scenario=scenario):
                run = self.run_cleanup(scenario)
                self.assertEqual(run.code, 1)
                self.assertEqual(run.evidence["remainingNetworks"], count)
                self.assertNotIn("network silo-bridge", run.removed)
                if scenario == "stale":
                    self.assertEqual(run.removed, [])
                else:
                    self.assertTrue(run.evidence["cleanupFailed"])
                if scenario == "inventory-error":
                    self.assertEqual(run.errors, ["network-inventory-failed", "network-final-inventory-failed"])

    def test_cleanup_errors_survive_when_process_cleanup_blocks_staged_upload(self):
        run = self.run_cleanup("process-cleanup-error")
        self.assertEqual(run.code, 1)
        self.assertTrue(run.evidence["cleanupFailed"])
        self.assertFalse(run.published_postflight)
        self.assertEqual(run.removed, [])
        self.assertEqual(run.errors, [
            "workload-process-cleanup-failed",
            "postflight-throttle-state-failed",
            "host-sample-validation-failed",
            "temp-root-remains",
        ])


if __name__ == "__main__":
    unittest.main(verbosity=2)
