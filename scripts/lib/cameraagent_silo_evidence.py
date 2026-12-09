"""Deterministic fixture, independent witness journal, and qualification report."""

from contextlib import closing
import datetime as dt
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import sqlite3
import sys

from cameraagent_silo_runtime import CHILDREN, PIN, QualificationError, create_file, encode, require, sync_directory
from wave4_release import (
    DEV_PROVENANCE, DEV_VERSION as PRE_BETA_VERSION, STATE_CONTRACT as STATE, WAVE4_TAG, check_release_claims, is_commit,
    observed_installation as release_installation, read_json_object,
)

FORMAT = "cameraagent-silo-qualification/1"
CADENCE = 20
WEEK = 7 * 24 * 60 * 60 // CADENCE
EPOCH = dt.datetime(2026, 1, 5, tzinfo=dt.timezone.utc)
BASELINE = {
    "archiveRestoreMbps": 820.9,
    "directGetMbps": 904.8,
    "localGetMbps": 1972,
    "localPutOneWorkerMbps": 1038,
    "localPutEightWorkersMbps": 1580,
    "powerLossRecoverySeconds": None,
    "serialCommittedMbps": 312,
    "siloReplacementAmd64Seconds": 2.35,
    "siloReplacementArm64Seconds": 2.61,
    "tcpMbps": 936.38,
}
BUDGETS = {
    "admissionMisses": ("max", 0),
    "archiveReceiptP99Seconds": ("max", 300),
    "catalogRtoSeconds": ("max", 1800),
    "drainSeconds": ("max", 120),
    "attendedSwitchoverSeconds": ("max", 1800),
    "primaryArchiveRtoSeconds": ("max", 1800),
    "primaryLocalRtoSeconds": ("max", 1800),
    "publicationP95Seconds": ("max", 5),
    "publicationP99Seconds": ("max", 10),
    "reclaimedFractionWithin600Seconds": ("min", 0.95),
    "replacementSeconds": ("max", 10),
    "restoreHourMbps": ("min", 655),
    "restoreDayMbps": ("min", 655),
    "restoreWeekMbps": ("min", 655),
    "restoreToTcpFraction": ("min", 0.7),
    "resumeSeconds": ("max", 15),
    "sealedBackupIntervalSeconds": ("max", 86400),
    "spoolBacklogP99": ("max", 2),
    "spoolBoundSeconds": ("min", 7200),
    "spoolDrainBudgetFraction": ("max", 1),
    "reclaimPendingBudgetFraction": ("max", 1),
    "headroomReserveBytes": ("min", 0),
    "startupSeconds": ("max", 60),
    "switchoverSeconds": ("max", 300),
    "switchoverReadySeconds": ("max", 120),
}
POPULATED_BUDGETS = {**BUDGETS, "archiveCatchUpSeconds": ("max", 300), "archiveBacklogRemaining": ("max", 0)}
SCENARIOS = ("clean-local", "clean-archive", "degraded-cold-boot", "concurrent-restores",
             "pressure-disabled", "pressure-unreachable", "pressure-full", "switchover",
             "silo-failure", "replacement-restore", "semantic-readiness", "power-loss",
             "compression-comparison", "same-route-tcp")
POWER_LOSS_WINDOWS = ("admission", "staging", "object-write", "group-commit")
RELEASE_IDENTITY_FIELDS = ("version", "commit", "imageIndexDigest", "checksumsSha256", "githubProvenance")
PRE_BETA_LABELS = {"githubProvenance": "unattested-pre-beta", "qualificationMode": "pre-beta-unattested",
                   "canarySignOffEligible": False}
PRE_BETA_MODE_FIELDS = {"qualificationMode", "canarySignOffEligible"}
PRE_BETA_NOTICE = ("Pre-beta unattested run. MUST NOT be counted toward #1975 canary sign-off. "
                   "Re-confirm on the attested Wave 4 release approved for qualification.")
CAMERA_PIXEL_FORMATS = ("Mono16", "BayerRggb16")
POPULATED_PROFILES = {
    ("Mono16", "clean-local"): "monoLocal",
    ("BayerRggb16", "clean-local"): "bayerLocal",
    ("Mono16", "clean-archive"): "monoArchive",
    ("BayerRggb16", "clean-archive"): "bayerArchive",
}
POPULATED_PROOFS = (
    "cleanInstallsVerified", "fixtureRolesAndDependenciesVerified", "archiveDegradedLocalServiceVerified",
    "concurrentRestoreAndCatchUpVerified", "selectionExceedsCache", "stablePaginationAndRestartVerified",
    "pressureStatesAndPinsVerified", "oneWriterAndSemanticReadinessVerified", "independentReplacementVerified",
    "exactVersionsAndChecksumsVerified", "compressionAndBaselineCompared",
)
PRESSURE_CASES = ("pressure-disabled", "pressure-unreachable", "pressure-full")
RESTORE_WINDOWS = ("hour", "day", "week")
SAFE_ID = re.compile(r"[A-Za-z0-9:_-]{1,128}")
SAFE_KEY = re.compile(r"(?:p|m|j)/[A-Za-z0-9_./-]{1,400}")
HASH = re.compile(r"[0-9a-f]{64}")
ADMISSION_HASH = re.compile(r"[0-9a-fA-F]{64}")


def fixture(scale):
    """Scaled smoke samples include all seven UTC days and preserve canonical slot identities."""
    count = max(7, math.ceil(WEEK * scale))
    for index in range(count):
        slot = index * WEEK // count
        for camera, encoding in (("mono", "Mono16"), ("color", "BayerRggb16")):
            yield {
                "camera": camera, "slot": slot, "utc": (EPOCH + dt.timedelta(seconds=slot * CADENCE)).isoformat(),
                "encoding": encoding, "roles": ("raw", "preview", "science") if slot % 3 else ("raw", "preview"),
                "dependency": f"{camera}-reference-{slot // 180}",
                "sceneSeed": 2025 + slot,
            }


def percentile(values, fraction):
    return sorted(values)[math.ceil(len(values) * fraction) - 1] if values else None


def pre_beta_labels_match(record):
    return (record.get("githubProvenance") == PRE_BETA_LABELS["githubProvenance"] and
            record.get("qualificationMode") == PRE_BETA_LABELS["qualificationMode"] and
            record.get("canarySignOffEligible") is False)


def release_mode_matches(source, pre_beta_unattested, release_tag=None):
    if not isinstance(source, dict):
        return False
    version = source.get("version")
    if pre_beta_unattested:
        return (isinstance(version, str) and len(version) <= 128 and PRE_BETA_VERSION.fullmatch(version) and
                pre_beta_labels_match(source))
    if is_commit(release_tag):
        return (source.get("commit") == source.get("sourceCommit") == release_tag and
                source.get("githubProvenance") == DEV_PROVENANCE and PRE_BETA_MODE_FIELDS.isdisjoint(source))
    return (isinstance(version, str) and WAVE4_TAG.fullmatch(f"v{version}") and
            source.get("githubProvenance") == "verified" and PRE_BETA_MODE_FIELDS.isdisjoint(source))


class Ledger:
    def __init__(self, path, *, stdout=False, exclusive=True, labels=None):
        self.output = path.open("x" if exclusive else "a", encoding="utf-8") if path else None
        self.stdout = stdout
        self.labels = labels
        if path:
            sync_directory(path.parent)

    def write(self, row):
        line = encode({**row, **self.labels} if self.labels else row) + "\n"
        if self.output:
            self.output.write(line)
            self.output.flush()
            os.fsync(self.output.fileno())
        if self.stdout:
            sys.stdout.write(line)
            sys.stdout.flush()

    def close(self):
        if self.output:
            self.output.close()


class Witness:
    """Number and hash each fsynced observation so verification rejects missing interior records."""

    def __init__(self, ledger):
        self.ledger = ledger
        self.sequence = 0
        self.previous = "0" * 64

    def write(self, row):
        self.sequence += 1
        item = {"ordinal": self.sequence, "previous": self.previous, "event": row}
        self.previous = hashlib.sha256(encode(item).encode()).hexdigest()
        self.ledger.write({**item, "sha256": self.previous})

    def close(self):
        self.ledger.close()

    @staticmethod
    def events(path, *, on_truncated_tail=None):
        previous = "0" * 64
        for sequence, row in enumerate(witness_lines(path, on_truncated_tail=on_truncated_tail), 1):
            checksum = row.pop("sha256")
            require(set(row) == {"ordinal", "previous", "event"} and row["ordinal"] == sequence and
                    row["previous"] == previous and hashlib.sha256(encode(row).encode()).hexdigest() == checksum,
                    "witness sequence or digest chain differs")
            previous = checksum
            yield row["event"]


def read_sql(path, sql, params=()):
    require(path.is_file() and not path.is_symlink(), "CameraAgent SQLite database is absent or linked")
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=2)) as connection:
        connection.row_factory = sqlite3.Row
        return [dict(row) for row in connection.execute(sql, params)]


def normalize_admission_sha256(value):
    require(isinstance(value, str) and ADMISSION_HASH.fullmatch(value), "invalid SHA-256 in raw admission evidence")
    return value.lower()


def admissions(path, after=0, *, committed_only=False):
    state_filter = "AND state = 'committed'" if committed_only else ""
    result = read_sql(path, f"""
        SELECT raw_capture_row_id AS cursor, replace(capture_id, '-', '') AS capture, capture_sequence AS sequence,
               payload_sha256 AS sha256, payload_length AS length, state,
               committed_unix_ms AS committedMs, exposure_started_unix_ms AS startedMs
        FROM raw_captures WHERE raw_capture_row_id > ? {state_filter} ORDER BY raw_capture_row_id LIMIT 256
        """, (after,))
    for row in result:
        require(re.fullmatch("[0-9a-f]{32}", row["capture"]), "invalid capture identity in admission journal")
        row["sha256"] = normalize_admission_sha256(row["sha256"])
    return result


def publications(catalog, publisher, bucket, cursor=(0, 0, -1)):
    rows = read_sql(catalog, """
        SELECT p.group_id AS groupId, p.revision_id AS revisionId, p.group_kind AS groupKind,
               p.generation, p.sequence, p.record_index AS ordinal, j.record_json AS record
        FROM publications p JOIN journal_records j USING(generation, sequence, record_index)
        WHERE p.state = 'visible' AND j.record_type = 'publish' AND j.rejection IS NULL
          AND (p.generation, p.sequence, p.record_index) > (?, ?, ?)
        ORDER BY p.generation, p.sequence, p.record_index LIMIT 256
        """, cursor)
    for row in rows:
        record = json.loads(row.pop("record"))
        raw_members = [member for member in record["members"] if member["required"]]
        row["objects"] = [exact(record["manifest"]), *(exact(member) for member in raw_members)]
        commit = read_sql(publisher, """
            SELECT sha256, version_id AS versionId FROM journal_operations WHERE generation = ? AND sequence = ?
            """, (row["generation"], row["sequence"]))
        require(len(commit) == 1, "visible publication lacks its exact commit segment")
        row["segment"] = dict(commit[0], bucket=bucket, key=f"j/g{row['generation']:06}/{row['sequence']:012}.json")
        validate_publication(row, bucket)
    return rows


def exact(member):
    return {**{key: member["locator"][key] for key in ("bucket", "key", "versionId")},
            "sha256": member["sha256"], "length": member["length"]}


def validate_publication(row, bucket):
    require(SAFE_ID.fullmatch(row["groupId"]) and SAFE_ID.fullmatch(row["revisionId"]) and
            SAFE_ID.fullmatch(row["groupKind"]), "invalid publication identity")
    require(row["objects"] and row["objects"][0]["key"].startswith("m/"), "publication lacks a manifest")
    for obj in [row["segment"], *row["objects"]]:
        require(obj["bucket"] == bucket and SAFE_KEY.fullmatch(obj["key"]) and
                all(part not in ("", ".", "..") for part in obj["key"].split("/")) and
                SAFE_ID.fullmatch(obj["versionId"]) and HASH.fullmatch(obj["sha256"]),
                "invalid exact locator in witness")
        if "length" in obj:
            require(type(obj["length"]) is int and obj["length"] >= 0, "invalid object length in witness")


def verify_publication(s3, row, *, recovery_deadline=None):
    validate_publication(row, s3.bucket)
    options = {"recovery_deadline": recovery_deadline} if recovery_deadline is not None else {}
    length, segment = s3.verify(row["segment"], document=True, **options)
    require(segment["generation"] == row["generation"] and segment["sequence"] == row["sequence"],
            "exact segment has a different journal position")
    record = segment["records"][row["ordinal"]]
    require(record["type"] == "publish" and record["groupId"] == row["groupId"] and
            record["revisionId"] == row["revisionId"] and record["groupKind"] == row["groupKind"],
            "exact segment has a different publication identity")
    required = [exact(item) for item in record["members"] if item["required"]]
    require(row["objects"] == [exact(record["manifest"]), *required], "witness differs from committed exact locators")
    for index, obj in enumerate(row["objects"]):
        size, manifest = s3.verify(obj, document=index == 0, **options)
        if manifest:
            require(manifest["groupId"] == row["groupId"] and manifest["revisionId"] == row["revisionId"],
                    "exact manifest has a different logical identity")
        length += size
    return length


def in_flight(publisher):
    groups = read_sql(publisher, """
        SELECT g.group_id AS groupId, g.revision_id AS revisionId, g.state,
          CASE
            WHEN EXISTS(SELECT 1 FROM journal_pending p
                        WHERE (p.purpose_group_id, p.purpose_revision_id) = (g.group_id, g.revision_id)
                          AND p.attempt_in_flight = 1) THEN 'group-commit'
            WHEN g.manifest_put_unresolved_unix_ms IS NOT NULL OR EXISTS(
                 SELECT 1 FROM staged_members m WHERE (m.group_id, m.revision_id) = (g.group_id, g.revision_id)
                 AND m.put_unresolved_unix_ms IS NOT NULL) THEN 'object-write'
            ELSE 'staging'
          END AS boundary
        FROM staged_groups g WHERE g.state NOT IN ('visible', 'abandoned')
        ORDER BY g.group_id, g.revision_id LIMIT 257
        """)
    require(len(groups) <= 256, "too many staged groups for one witness checkpoint")
    require(all(SAFE_ID.fullmatch(row["groupId"]) and SAFE_ID.fullmatch(row["revisionId"]) for row in groups),
            "invalid in-flight identity")
    return groups


def witness_lines(path, *, on_truncated_tail=None):
    limit = 2**20
    with path.open("rb") as source:
        while True:
            line = source.readline(limit)
            if not line:
                break
            if not line.endswith(b"\n"):
                require(len(line) < limit and on_truncated_tail is not None,
                        "witness has a truncated or overlong record")
                on_truncated_tail()
                break
            yield json.loads(line.decode("utf-8"))


def observation_rows(metrics, prefix=""):
    for name, value in sorted(metrics.items()):
        if isinstance(value, dict):
            yield from observation_rows(value, prefix + name + " ")
        else:
            yield f"| {prefix}{name} | {value if value is not None else 'missing'} |"


def report_data(mode, architecture, source, metrics, scenarios):
    checks = {}
    for name, (direction, limit) in BUDGETS.items():
        value = metrics.get(name)
        meets = value is not None and (value <= limit if direction == "max" else value >= limit)
        checks[name] = {"value": value, "direction": direction, "limit": limit,
                        "status": "missing" if value is None else "pass" if meets else "fail"}
    result = {
        "format": FORMAT, "mode": mode, "architecture": architecture, "source": source,
        "budgets": checks, "observations": metrics,
        "scenarios": {name: scenarios.get(name, "missing") for name in SCENARIOS}, "baseline": BASELINE,
        "decision": "qualification-incomplete",
        "siteChecklist": {
            "nativeAmd64AndArm64Reports": "requires paired evidence",
            "centeredPipelineCases": "requires accepted integration-source evidence",
            "explicitSiteGoAhead": "product owner",
            "executeProductionWork": "operations",
        },
    }
    if (not PRE_BETA_MODE_FIELDS.isdisjoint(source) or
            source.get("githubProvenance") == PRE_BETA_LABELS["githubProvenance"]):
        require(release_mode_matches(source, True), "report source has inconsistent pre-beta qualification labels")
        result.update(PRE_BETA_LABELS, decision="pre-beta-only")
        del result["siteChecklist"]
    return result


def report(output, mode, architecture, source, metrics, scenarios):
    write_report(output, report_data(mode, architecture, source, metrics, scenarios))


def combined_status(states):
    observed = set(states) - {None, "missing"}
    if observed - {"pass", "same-daemon-pass", "insufficient-overlap"}:
        return "fail"
    return next((state for state in ("pass", "same-daemon-pass", "insufficient-overlap") if state in observed), "missing")


def native_reports(paths, *, pre_beta_unattested=False, release_tag=None):
    """Read each report once so its provenance and artifact hash describe the same bytes."""
    seen = set()
    source = None
    for path in paths:
        data = path.read_bytes()
        sha256 = hashlib.sha256(data).hexdigest()
        require(sha256 not in seen, "aggregate inputs contain a duplicate report")
        seen.add(sha256)
        try:
            run = read_json_object(data, "native report")
        except ValueError as error:
            raise QualificationError(str(error)) from error
        require(run.get("format") == FORMAT and run.get("mode") == "release" and
                run.get("architecture") in tuple(CHILDREN) and isinstance(run.get("source"), dict) and
                isinstance(run.get("observations"), dict) and isinstance(run.get("scenarios"), dict) and
                all(isinstance(status, str) for status in run["scenarios"].values()),
                "aggregate inputs must be native release reports")
        identity = {name: run["source"].get(name) for name in RELEASE_IDENTITY_FIELDS}
        if source is None and release_tag is None and not pre_beta_unattested:
            if run["source"].get("githubProvenance") == DEV_PROVENANCE:
                release_tag = run["source"].get("sourceCommit")
        require(release_mode_matches(run["source"], pre_beta_unattested, release_tag) and
                (pre_beta_labels_match(run) if pre_beta_unattested else PRE_BETA_LABELS.keys().isdisjoint(run)),
                "aggregate inputs must match the selected commit and qualification mode "
                "(pinned development commit, attested release or explicitly pre-beta unattested)")
        require(all(isinstance(value, str) and value for value in identity.values()) and
                re.fullmatch("[0-9a-f]{40}", identity["commit"]) and
                HASH.fullmatch(identity["checksumsSha256"]) and
                re.fullmatch("sha256:[0-9a-f]{64}", identity["imageIndexDigest"]),
                "aggregate inputs must identify their pinned release")
        if is_commit(release_tag):
            try:
                check_release_claims(run, release_from_source(run["source"]), "native report", required=True)
            except ValueError as error:
                raise QualificationError(str(error)) from error
        else:
            require(release_tag in (None, f"v{identity['version']}"),
                    "native report does not match the selected Wave 4 release")
        if source is None:
            source = identity
        require(source == identity, "aggregate reports identify different releases")

        # Older pressure reports labeled their short capture warm-up as clean-local.
        scenarios = run["scenarios"]
        if scenarios.get("clean-local") == "pass" and any(
                status != "missing" and (name.startswith("pressure-") or
                                         name in ("clean-archive", "degraded-cold-boot", "same-route-tcp"))
                for name, status in scenarios.items()):
            scenarios.pop("clean-local")
        yield run, sha256, data
    require(seen, "supply at least one native release report")


def release_from_source(source):
    release = {"stateContract": STATE, "stockSiloIndexDigest": PIN,
               "sourceCommit": source["commit"], "cameraAgentImageDigest": source["imageIndexDigest"],
               "checksumsSha256": source["checksumsSha256"], "checksumsVerified": True}
    if source["githubProvenance"] == DEV_PROVENANCE:
        return {**release, "provenanceVerified": False}
    return {**release, "tag": f"v{source['version']}", "provenanceVerified": True}


def least_favorable(observations, budgets):
    metrics = {}
    for name, (direction, _) in budgets.items():
        values = [row[name] for row in observations if row.get(name) is not None]
        require(all(type(value) is int or (type(value) is float and math.isfinite(value)) for value in values),
                f"invalid budget observation for {name}")
        if values:
            metrics[name] = max(values) if direction == "max" else min(values)
    return metrics


def populated_budget_rows(observations):
    metrics = dict(observations)
    for name in ("archiveCatchUpSeconds", "archiveCatchUpSecondsUpperBound"):
        require(type(metrics.get(name)) is not bool, f"invalid budget observation for {name}")
    catch_up = metrics.get("archiveCatchUpSecondsUpperBound")
    if catch_up is not None:
        require(metrics.get("archiveCatchUpSeconds", catch_up) == catch_up, "conflicting archive catch-up observations")
        metrics["archiveCatchUpSeconds"] = catch_up
    yield metrics
    for name in ("restoreWindow", "archiveRestoreWindow", "archiveCatchUpWindow"):
        window = observations.get(name, {})
        require(isinstance(window, dict), "invalid capture window")
        yield window
    archive = observations.get("archiveRestoreWindows", {})
    local = observations.get("restoreWindow", {}).get("byWindow", {})
    for windows in (archive, local):
        require(isinstance(windows, dict) and all(isinstance(row, dict) for row in windows.values()),
                "invalid per-window restore observations")
        yield from windows.values()


def populated_budget_failures(rows):
    failures = set()
    for row in rows:
        for name, (direction, limit) in POPULATED_BUDGETS.items():
            value = row.get(name)
            if value is None:
                continue
            require(type(value) is int or (type(value) is float and math.isfinite(value)),
                    f"invalid budget observation for {name}")
            if value < 0 or (value > limit if direction == "max" else value < limit):
                failures.add(name)
            if name in ("spoolBacklogP99", "headroomReserveBytes") and type(value) is not int:
                failures.add(name)
            if (name == "sealedBackupIntervalSeconds" and value == 0 or
                    name == "reclaimedFractionWithin600Seconds" and value > 1):
                failures.add(name)
        p95, p99 = row.get("publicationP95Seconds"), row.get("publicationP99Seconds")
        if p95 is not None and p99 is not None and p95 > p99:
            failures.add("publication percentiles")
    return failures


def restore_concurrency(window, *additional_windows):
    windows = (window, *window.get("byWindow", {}).values(), *additional_windows)
    budget_names = ("admissionMisses", "publicationP95Seconds", "publicationP99Seconds")
    if any(row[name] > BUDGETS[name][1] for row in windows for name in budget_names if row.get(name) is not None):
        return "outside-budget"
    if any(type(row.get(name)) is not int or row[name] <= 0 for row in windows
           for name in ("admissionsObserved", "publicationsObserved")):
        return "insufficient-overlap"
    return "pass"


def observed_installation(source, arch):
    try:
        return release_installation(source, arch)
    except ValueError as error:
        raise QualificationError(str(error)) from error


def observed_restore_overlap(metrics, archive):
    local = metrics.get("restoreWindow", {}).get("byWindow", {})
    windows = [local.get(window, {}) for window in RESTORE_WINDOWS]
    if archive:
        if type(metrics.get("archiveBacklogRemaining")) is not int or metrics["archiveBacklogRemaining"] != 0:
            return False
        remote = metrics.get("archiveRestoreWindows", {})
        windows.extend(remote.get(window, {}) for window in RESTORE_WINDOWS)
        windows.append(metrics.get("archiveCatchUpWindow", {}))
    return restore_concurrency(*windows) == "pass"


def populated_platform(arch, runs):
    captures, result, failures = {}, {}, set()
    overlap = set()
    installations = [observed_installation(run["source"], arch) for run in runs]
    scopes = {name: [run for run in runs if run["scenarios"].get(name) == "pass"] for name in SCENARIOS}
    for installation in installations:
        result.update(installation)
    if any(installation.get("nvme") is False for installation in installations):
        result["nvme"] = False
        if arch == "arm64":
            failures.add("NVMe")

    measured = [run["observations"] for run in runs]
    budget_rows = []
    for metrics in measured:
        count = metrics.get("committedCaptures")
        if count is not None:
            require(type(count) is int and count >= 0, "invalid committedCaptures observation")
        budget_rows.extend(populated_budget_rows(metrics))
    failures.update(populated_budget_failures(budget_rows))
    result["budgets"] = least_favorable(budget_rows, POPULATED_BUDGETS)
    failures.update(populated_budget_failures([result["budgets"]]))
    for (pixel, scenario), field in POPULATED_PROFILES.items():
        for run in scopes[scenario]:
            source, observations = run["source"], run["observations"]
            if source.get("cameraPixelFormat") != pixel or not observed_installation(source, arch):
                continue
            reference, camera_hash = source.get("referenceFixture", {}), source.get("cameraFixtureSha256")
            if (not isinstance(camera_hash, str) or not HASH.fullmatch(camera_hash) or not isinstance(reference, dict) or
                    reference.get("rows") != 2 * WEEK or reference.get("cadenceSeconds") != CADENCE or
                    not isinstance(reference.get("sha256"), str) or not HASH.fullmatch(reference["sha256"])):
                continue
            count = observations.get("committedCaptures")
            if count is not None:
                captures[field] = min(captures.get(field, count), count)
                if count >= WEEK and observed_restore_overlap(observations, scenario == "clean-archive"):
                    overlap.add(field)
    if captures:
        result.update(fixtureDays=7, cadenceSeconds=CADENCE, capturesPerCamera=captures)
    if set(captures) == set(POPULATED_PROFILES.values()) and min(captures.values()) >= WEEK:
        result["cleanInstallsVerified"] = True
    if any(count < WEEK for count in captures.values()):
        failures.add("committed captures")
    if overlap == set(POPULATED_PROFILES.values()):
        result["concurrentRestoreAndCatchUpVerified"] = True
    for scenario in SCENARIOS:
        if scenario != "power-loss" and combined_status(run["scenarios"].get(scenario) for run in runs) == "fail":
            failures.add(scenario)
    degraded = [run["observations"].get("degradedArchive") for run in scopes["degraded-cold-boot"]]
    if any(isinstance(row, dict) and row.get("state") == "blocked" and
           all(type(row.get(field)) is int and row[field] > 0 for field in ("localAdmissions", "localRestoredBytes"))
           for row in degraded):
        result["archiveDegradedLocalServiceVerified"] = True
    if all(scopes[case] for case in PRESSURE_CASES):
        result["pressureStatesAndPinsVerified"] = True
    if scopes["switchover"] and scopes["semantic-readiness"]:
        result["oneWriterAndSemanticReadinessVerified"] = True
    if scopes["replacement-restore"]:
        result["independentReplacementVerified"] = True
    if any(type(pages) is int and pages > 1
           for pages in (metrics.get("restoreWindow", {}).get("cursorDrillPages") for metrics in measured)):
        result["stablePaginationAndRestartVerified"] = True
    return result, failures


def missing_populated_evidence(platforms):
    for arch in CHILDREN:
        platform = "linux/" + arch
        if platform not in platforms:
            yield f"{platform} is missing a native populated report."
            continue
        row = platforms[platform]
        missing = []
        if "filesystem" not in row:
            missing.append("installation evidence")
        if arch == "arm64" and "nvme" not in row:
            missing.append("NVMe evidence")
        profiles = POPULATED_PROFILES.values()
        missing_profiles = [profile for profile in profiles if profile not in row.get("capturesPerCamera", {})]
        if missing_profiles:
            missing.append("committed-capture counts for " + ", ".join(missing_profiles))
        missing.extend(proof for proof in POPULATED_PROOFS if proof not in row)
        missing_budgets = sorted(POPULATED_BUDGETS.keys() - row["budgets"].keys())
        if missing_budgets:
            missing.append("budget observations for " + ", ".join(missing_budgets))
        if missing:
            yield f"{platform} is missing " + ", ".join(missing) + "."


def export_populated(output, paths, *, release_tag=None):
    """Stage measured Track 1 evidence for completion with separately accepted records."""
    inputs = list(native_reports(paths, release_tag=release_tag))
    source = inputs[0][0]["source"]
    platforms, failures, files = {}, [], []
    for arch in CHILDREN:
        runs = [run for run, _, _ in inputs if run["architecture"] == arch and
                "recordedFaultWindow" not in run["observations"]]
        if runs:
            platform = "linux/" + arch
            platforms[platform], failed = populated_platform(arch, runs)
            failures.extend(f"{platform} {name}" for name in sorted(failed))
    for index, (run, sha256, data) in enumerate(inputs, start=1):
        name = f"reports/{run['architecture']}-{index}.json"
        files.append(({"path": name, "sha256": sha256}, data))

    verdict = "fail" if failures else "blocked"
    if failures:
        note = "Measured failures include " + ", ".join(failures) + "."
    else:
        note = " ".join((*missing_populated_evidence(platforms),
                         "Attach accepted release verification, target authorization, group-commit power-loss evidence, "
                         "and adoption decision records."))
    artifacts = [artifact for artifact, _ in files]
    manifest = {
        "schemaVersion": 1, "executionMode": "live", "verdict": verdict,
        "recordedAt": dt.datetime.now(dt.timezone.utc).isoformat().replace("+00:00", "Z"),
        "release": release_from_source(source),
        "tracks": {"populated": {"verdict": verdict, "note": note,
                                 "results": {"platforms": platforms, "evidence": [entry["path"] for entry in artifacts]}}},
        "artifacts": artifacts,
    }
    output.mkdir(mode=0o700)
    try:
        (output / "reports").mkdir(mode=0o700)
        for artifact, data in files:
            with (output / artifact["path"]).open("xb") as copied:
                copied.write(data)
                copied.flush()
                os.fsync(copied.fileno())
        sync_directory(output / "reports")
        create_file(output / "manifest.json", json.dumps(manifest, indent=2, sort_keys=True, allow_nan=False) + "\n")
    except BaseException:
        shutil.rmtree(output)
        raise


def aggregate_reports(output, paths, *, pre_beta_unattested=False, release_tag=None):
    """Combine reports for one release and qualification mode."""
    runs, fingerprints = [], []
    for run, sha256, _ in native_reports(paths, pre_beta_unattested=pre_beta_unattested, release_tag=release_tag):
        runs.append(run)
        fingerprints.append({"architecture": run["architecture"], "sha256": sha256,
                             "cameraPixelFormat": run["source"].get("cameraPixelFormat")})
    source = {name: runs[0]["source"][name] for name in RELEASE_IDENTITY_FIELDS}
    dev = source["githubProvenance"] == DEV_PROVENANCE
    if dev:
        source.update({key: runs[0]["source"][key] for key in ("sourceCommit", "stockSiloIndexDigest", "assetsSha256")})
    if pre_beta_unattested:
        source.update(PRE_BETA_LABELS)
    metrics = least_favorable([run["observations"] for run in runs], BUDGETS)

    scenarios = {name: combined_status(run["scenarios"].get(name) for run in runs) for name in SCENARIOS}
    clean_profiles = ("clean-local", "clean-archive")
    coverage, pixel_coverage = {}, {}
    for arch in CHILDREN:
        native_runs = [run for run in runs if run["architecture"] == arch]
        coverage[arch] = {name: combined_status(run["scenarios"].get(name) for run in native_runs)
                          for name in clean_profiles}
        pixel_coverage[arch] = {}
        for pixel in CAMERA_PIXEL_FORMATS:
            camera_runs = [run for run in native_runs if run["source"].get("cameraPixelFormat") == pixel]
            pixel_coverage[arch][pixel] = {name: combined_status(run["scenarios"].get(name) for run in camera_runs)
                                          for name in clean_profiles}
    windows = {name: combined_status(run["scenarios"].get("power-loss") for run in runs
                                     if run["observations"].get("recordedFaultWindow") == name)
               for name in POWER_LOSS_WINDOWS}
    coverage["power-loss"] = windows
    if scenarios["power-loss"] != "fail":
        scenarios["power-loss"] = "pass" if all(status == "pass" for status in windows.values()) else "missing"

    result = report_data("aggregate", None, source, metrics, scenarios)
    result.update(coverage=coverage, cameraPixelFormatCoverage=pixel_coverage, reports=fingerprints)
    pixel_statuses = (status for formats in pixel_coverage.values() for profiles in formats.values()
                      for status in profiles.values())
    if (not pre_beta_unattested and all(status == "pass" for status in scenarios.values()) and
            all(status == "pass" for cases in coverage.values() for status in cases.values()) and
            all(status == "pass" for status in pixel_statuses) and
            all(item["status"] == "pass" for item in result["budgets"].values())):
        result["decision"] = "awaiting-product-owner-go-ahead"
        result["siteChecklist"]["nativeAmd64AndArm64Reports"] = "paired native evidence complete"
    if dev:
        statuses = [item["status"] for item in result["budgets"].values()]
        statuses.extend(status for cases in coverage.values() for status in cases.values())
        statuses.extend(status for formats in pixel_coverage.values() for profiles in formats.values()
                        for status in profiles.values())
        statuses.extend(scenarios.values())
        result["verdict"] = ("pass" if result["decision"] == "awaiting-product-owner-go-ahead" else
                             "fail" if "fail" in statuses else "blocked")
    output.mkdir()
    write_report(output, result)


def write_report(output, result):
    create_file(output / "report.json", json.dumps(result, indent=2, sort_keys=True) + "\n")
    platform = f", native **{result['architecture']}**" if result["architecture"] else ""
    pre_beta = pre_beta_labels_match(result)
    lines = ["# CameraAgent Silo qualification", ""]
    if pre_beta:
        lines += [f"> **{PRE_BETA_NOTICE}**", ""]
    lines += [f"Mode **{result['mode']}**{platform}.", f"Result **{result['decision']}**.", "",
              "## Scenario results", "", "| Scenario | Result |", "| --- | --- |"]
    lines.extend(f"| {name} | {state} |" for name, state in result["scenarios"].items())
    if "coverage" in result:
        lines += ["", "## Architecture and fault coverage", "", "| Required evidence | Result |", "| --- | --- |"]
        lines.extend(observation_rows(result["coverage"]))
        lines.extend(observation_rows(result.get("cameraPixelFormatCoverage", {})))
    lines += ["", "## Cutover budgets", "", "| Measurement | Observed | Target | Result |", "| --- | ---: | ---: | --- |"]
    lines.extend(f"| {name} | {item['value'] if item['value'] is not None else 'missing'} | "
                 f"{'≤' if item['direction'] == 'max' else '≥'} {item['limit']} | {item['status']} |"
                 for name, item in result["budgets"].items())
    lines += ["", "## Measured observations", "", "| Measurement | Observed |", "| --- | ---: |"]
    lines.extend(observation_rows(result["observations"]))
    lines += ["", "## Epic baseline", "", "| Measurement | Recorded baseline |", "| --- | ---: |"]
    lines.extend(f"| {name} | {value if value is not None else 'unmeasured'} |" for name, value in sorted(BASELINE.items()))
    if not pre_beta:
        lines += ["", "## Site decision", ""]
        if result["mode"] != "aggregate":
            lines.append("- Use `qualify:cameraagent-silo aggregate --help` to combine native reports for the same release.")
        lines += ["- Link accepted centered-pipeline evidence and list open reconciliation cases.",
                  "- Obtain explicit site go-ahead from the product owner.",
                  "- Operations executes the production work after site go-ahead."]
    lines.append("")
    create_file(output / "report.md", "\n".join(lines))
