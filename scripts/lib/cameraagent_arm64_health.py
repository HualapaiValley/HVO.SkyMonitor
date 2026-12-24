"""Evaluate the native smoke's one health decision and project bounded evidence."""

from contextlib import closing
import json
from pathlib import Path
import sqlite3
import sys
import time


REQUIRED_CHECKS = (
    "catalog", "camera-configuration", "raw-ingress", "capture-lanes",
    "capture-processing", "owner-bootstrap", "silo-storage",
)
STATES = ("Healthy", "Degraded", "Unhealthy")
# CameraAgent registrations in Program.cs and the shared, catalog and agent services.
REGISTERED_CHECKS = frozenset(REQUIRED_CHECKS + (
    "self", "identity-database", "deployment-location", "disk-pressure", "silo-archive",
    "small-body-ephemeris", "registered-stack", "environmental-acquisition", "orbital-elements",
    "space-weather", "transient-worker", "capture-admission", "calibration-library", "clock",
    "operator-notifications",
))
BACKLOG_STATES = ("pending", "leased", "retry_wait", "quarantined")
BACKLOG_LIMIT = 256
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
    "lane-claim-failed", "lane-worker-failed", "ephemeral-worker-failed", "lane-state-unavailable",
    "startup-initialization-failed", "initializing",
    "processing-missing", "durable-state-unavailable", "reconciliation-failed", "replay-terminal",
    "replay-retry", "active-revision-superseded", "active-storage-policy-mismatch",
    "storage-policy-skipped", "retired-presentation-omissions",
    "silo-ready", "silo-initializing", "silo-store-unavailable", "silo-binding-refused",
    "silo-reconciliation-refused", "silo-publication-spool-full", "silo-staged-evidence-missing",
    "silo-local-io-unavailable", "silo-worker-failed",
    # SiloStorageWorker relays raw admission, centered-view and publisher outcomes.
    "silo-raw-admission-failed", "silo-admission-evidence-refused", "silo-admission-publication-pending",
    "silo-centered-view-unpublishable", "silo-centered-view-publication-failed",
    "silo-retention-delete-unsettled", "silo.store-unavailable", "silo.store-not-qualified",
    "silo.manifest-spool-lost", "silo.payload-checksum-rejected", "silo.qualified-version-damaged",
    "silo.create-only-conflict", "silo.readback-mismatch", "silo.operation-conflict",
    "silo.binding-mismatch", "silo.generation-fork",
    "temporarily-unavailable", "missing", "unverified", "conflict", "policy-expired",
    "Waiting for camera module and processing configuration.",
    "Owner bootstrap requires operator attention.",
    "Fixture celestial catalog snapshot is installed; production data is not active.",
    "Raw ingress is accepting captures. An invalid retained capture manifest blocks projected-scene stage cleanup.",
    "Raw ingress is accepting with reconciliation or pressure findings.",
    "Raw ingress has not completed initialization.",
    "Raw ingress cannot safely accept captures.",
    "Capture lanes have not completed initialization.",
    "Capture lanes have optional or warning-level pressure.",
    "A required capture lane cannot safely accept work.",
    "Capture processing has retryable graph work.",
    "Capture processing has a required terminal graph outcome.",
    "Silo physical capacity could not be measured.",
    "Recent retained evidence requires verification or recovery.",
    "Capture admission durable state is unavailable.",
    "The active calibration bundle failed integrity validation.",
    "The active calibration bundle is not completely published.",
    "Calibration library durable state is unavailable.",
    "Orbital elements storage is unavailable.",
    "Environmental acquisition requires operator attention.",
    "Environmental acquisition journal is unavailable.",
))


def describe(name, check):
    state = check["status"]
    data = check.get("data")
    if not isinstance(data, dict):
        data = {}
    reason = data.get("Reason")
    description = check.get("description")
    codes = reason.split(";") if isinstance(reason, str) else []
    if codes and all(code in REASONS for code in codes):
        reason = ";".join(dict.fromkeys(codes))
    elif isinstance(description, str) and description in REASONS:
        reason = description
    elif name == "disk-pressure" and isinstance(description, str) and description.startswith(
        "Silo is holding capture admission for disk pressure ("
    ):
        reason = "Silo is holding capture admission for disk pressure."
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
    unhealthy = [check for check in checks if check["status"] == "Unhealthy"]
    named_unhealthy = [describe(check["name"], check) for check in unhealthy if check["name"] in REGISTERED_CHECKS]
    result.update(response="valid", requiredChecks=required, requiredFailures=failures,
                  unhealthyCheckCount=len(unhealthy), unhealthyChecks=named_unhealthy,
                  unknownUnhealthyCheckCount=len(unhealthy) - len(named_unhealthy),
                  passed=read_exit == 0 and not failures and not unhealthy)
    return result


def elapsed(origin, sampled_at):
    return round(max(0, sampled_at - origin), 3)


def uptime():
    # Use the same Linux boot-time clock as the shell's /proc/uptime reads.
    return time.clock_gettime(time.CLOCK_BOOTTIME)


def journal_observation(database, origin, sampled_at, raw_count):
    """Read only indexed, bounded counts and dates. Never run an application health check."""
    result = {"elapsedSeconds": elapsed(origin, sampled_at), "visibleRawCaptures": raw_count,
              "journal": "unavailable"}
    try:
        with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, timeout=0)) as connection:
            connection.execute("BEGIN")
            exposures = connection.execute(
                "SELECT exposure_started_unix_ms FROM raw_captures WHERE state = 'committed' "
                "ORDER BY exposure_started_unix_ms DESC, capture_sequence DESC, raw_capture_row_id DESC LIMIT 2"
            ).fetchall()
            counts = {state: connection.execute(
                "SELECT count(*) FROM (SELECT 1 FROM capture_lane_work WHERE state = ? LIMIT ?)",
                (state, BACKLOG_LIMIT + 1),
            ).fetchone()[0] for state in BACKLOG_STATES}
    except sqlite3.Error:
        return result

    interval = exposures[0][0] - exposures[1][0] if len(exposures) == 2 else None
    result.update(journal="available", latestExposureIntervalMs=interval,
                  backlog={state: min(count, BACKLOG_LIMIT) for state, count in counts.items()},
                  cappedBacklogStates=[state for state, count in counts.items() if count > BACKLOG_LIMIT])
    return result


def main():
    command, *args = sys.argv[1:]
    if command == "sample":
        database, output, origin, started, raw_count = args
        started = float(started)
        try:
            observation = journal_observation(Path(database), float(origin), started, int(raw_count))
            output = Path(output)
            pending = output.with_suffix(".tmp")
            pending.write_text(json.dumps(observation) + "\n")
            pending.replace(output)
        finally:
            # Fit the optional work inside the capture loop's existing two-second wait.
            time.sleep(max(0, started + 2 - uptime()))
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
