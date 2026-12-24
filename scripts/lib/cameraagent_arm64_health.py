"""Evaluate the native smoke's one health decision and project bounded evidence."""

import json
from pathlib import Path
import subprocess
import sys
import time


REQUIRED_CHECKS = (
    "catalog", "camera-configuration", "raw-ingress", "capture-lanes",
    "capture-processing", "owner-bootstrap", "silo-storage",
)
STATES = ("Healthy", "Degraded", "Unhealthy")
MAX_RESPONSE_BYTES = 65536
SAMPLE_INTERVAL_SECONDS = 4
SAMPLE_COUNT = 3
COUNTS = (
    "RowCount", "DeepSkyObjectCount", "DeepSkyOutlineObjectCount", "LaneCount",
    "PendingCount", "PendingBytes", "LeasedCount", "QuarantineCount", "QuarantineBytes",
    "OperationalFailureCount", "RequiredQuarantinedLaneCount", "RequiredPressureLaneCount",
    "RequiredProcessingQuarantineCount", "RetryCount", "TerminalCount", "LaneQuarantineTerminalCount",
    "ProcessingQuarantineCount", "MissingProductCount", "ReplayRetryCount", "ReplayTerminalCount",
)
# Only known product reason codes and fixed descriptions belong in the new evidence.
REASONS = frozenset((
    "accepting", "completed", "live-cadence-warning", "live-queue-age-pressure",
    "projected-scene-gate-pressure", "required-quarantine", "required-pressure",
    "required-warning", "optional-pressure", "terminal", "retry", "processing-quarantine",
    "processing-missing", "durable-state-unavailable", "reconciliation-failed", "replay-terminal",
    "replay-retry", "active-revision-superseded", "active-storage-policy-mismatch",
    "storage-policy-skipped", "retired-presentation-omissions",
    "silo-ready", "silo-initializing", "silo-store-unavailable", "silo-binding-refused",
    "silo-reconciliation-refused", "silo-publication-spool-full", "silo-staged-evidence-missing",
    "silo-local-io-unavailable", "silo-worker-failed",
    "Waiting for camera module and processing configuration.",
    "Owner bootstrap requires operator attention.",
    "Fixture celestial catalog snapshot is installed; production data is not active.",
    "Raw ingress is accepting captures. An invalid retained capture manifest blocks projected-scene stage cleanup.",
    "Raw ingress is accepting with reconciliation or pressure findings.",
    "Raw ingress has not completed initialization.",
    "Raw ingress cannot safely accept captures.",
    "Capture lanes have not completed initialization.",
    "Capture processing has retryable graph work.",
    "Capture processing has a required terminal graph outcome.",
))


def describe(name, check):
    state = check["status"]
    data = check.get("data")
    if not isinstance(data, dict):
        data = {}
    reason = data.get("Reason")
    codes = reason.split(";") if isinstance(reason, str) else []
    if codes and all(code in REASONS for code in codes):
        reason = ";".join(dict.fromkeys(codes))
    elif isinstance(check.get("description"), str) and check["description"] in REASONS:
        reason = check["description"]
    elif check.get("error") is not None:
        reason = "Health check failed."
    else:
        reason = "No safe reason reported"
    result = {"name": name, "state": state, "reason": reason}
    counts = {key: data[key] for key in COUNTS
              if type(data.get(key)) is int and 0 <= data[key] <= 2**63 - 1}
    if counts:
        result["counts"] = counts
    if name == "capture-lanes":
        ratio = data.get("LiveExecutionCadenceRatio")
        warning = data.get("LiveCadenceWarning")
        if type(warning) is not bool:
            warning = True if reason == "live-cadence-warning" else None
        result["cadence"] = {
            "warning": warning,
            "executionRatio": ratio if type(ratio) in (int, float) and 0 <= ratio <= sys.float_info.max else None,
        }
    return result


def observe(body, read_exit, elapsed_seconds):
    result = {"elapsedSeconds": elapsed_seconds, "readExitCode": read_exit, "passed": False}
    try:
        payload = json.loads(body)
        checks = payload.get("checks") if isinstance(payload, dict) else None
        if not isinstance(checks, list) or any(
            not isinstance(check, dict) or not isinstance(check.get("name"), str)
            or check.get("status") not in STATES for check in checks
        ):
            raise ValueError
    except (ValueError, RecursionError):
        result["response"] = "invalid" if body else "empty"
        return result

    required = []
    failures = []
    for name in REQUIRED_CHECKS:
        matches = [check for check in checks if check["name"] == name]
        if not matches:
            row = {"name": name, "state": "Missing", "reason": "Required check absent"}
        else:
            # Match the original any-Healthy policy, including when names repeat.
            row = describe(name, next((check for check in matches if check["status"] == "Healthy"), matches[0]))
        required.append(row)
        if row["state"] != "Healthy":
            failures.append(row)

    # The original check rejected any Unhealthy entry, even outside the required set.
    unhealthy_count = sum(check["status"] == "Unhealthy" for check in checks)
    result.update(response="valid", requiredChecks=required, requiredFailures=failures,
                  unhealthyCheckCount=unhealthy_count, passed=read_exit == 0 and not failures and unhealthy_count == 0)
    return result


def elapsed(origin, sampled_at):
    return round(max(0, sampled_at - origin), 3)


def uptime():
    # Use the same Linux boot-time clock as the shell's /proc/uptime reads.
    return time.clock_gettime(time.CLOCK_BOOTTIME)


def sample(container, origin, stop_file, output):
    for index in range(SAMPLE_COUNT):
        time.sleep(max(0, origin + index * SAMPLE_INTERVAL_SECONDS - uptime()))
        if stop_file.exists():
            return
        sampled_at = uptime()
        try:
            response = subprocess.run(
                ["docker", "exec", container, "curl", "--fail-with-body", "--silent",
                 "--connect-timeout", "1", "--max-time", "2", "--max-filesize", str(MAX_RESPONSE_BYTES),
                 "http://127.0.0.1:8080/health"],
                stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=3, check=False,
            )
            body, status = response.stdout, response.returncode
        except subprocess.TimeoutExpired:
            body, status = b"", 124
        except OSError:
            body, status = b"", 125
        observation = observe(body, status, elapsed(origin, sampled_at))
        # Flush each completed observation so failure and cancellation keep the evidence so far.
        with output.open("a") as stream:
            stream.write(json.dumps(observation, allow_nan=False) + "\n")


def main():
    command, *args = sys.argv[1:]
    if command == "sample":
        container, origin, stop_file, output = args
        sample(container, float(origin), Path(stop_file), Path(output))
        return 0

    body_path, output, read_exit, origin, sampled_at = args
    try:
        body = Path(body_path).read_bytes()
    except OSError:
        body = b""
    decision = observe(body, int(read_exit), elapsed(float(origin), float(sampled_at)))
    try:
        Path(output).write_text(json.dumps(decision, indent=2, allow_nan=False) + "\n")
    except OSError:
        print("ARM64 health decision evidence could not be written", file=sys.stderr)
    if not decision["passed"]:
        print("ARM64 health decision:", json.dumps({
            key: value for key, value in decision.items() if key != "requiredChecks"
        }), file=sys.stderr)
    return 0 if decision["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
