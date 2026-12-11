"""Evidence gates for the CameraAgent clean-install handoff and obsolete-instance closeout."""

import argparse
import datetime as dt
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys
import tempfile
import uuid

from cameraagent_silo_runtime import (
    PIN, Commands, QualificationError, create_file, encode, private, require, sync_directory,
)
from wave4_release import STATE_CONTRACT, add_release_arguments, check_release_claims, is_commit, select_release


DECOMMISSION_RELEASE = "0.10.0-beta.1"
RELEASE_VERSION = re.compile(
    r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}(?:-(?:beta|rc)\.[1-9][0-9]*)?"
)
SUMMARY = "canary-rehearsal-summary.json"
WAVE4_MANIFEST = "wave4-silo-qualification-evidence.json"
STEPS = (
    "identify-disposable", "stop-obsolete", "reboot-and-check", "install-held",
    "fault-before-resume", "fix-forward-held", "resume-and-fault-first-admission",
    "recover-new-layout", "resume-and-verify",
)


def checksum(value):
    return hashlib.sha256(encode(value).encode()).hexdigest()


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"duplicate JSON field: {key}")
        result[key] = value
    return result


def field(record, name, kind=str):
    require(isinstance(record, dict) and type(record.get(name)) is kind, f"missing or invalid {name}")
    value = record[name]
    if kind is str:
        require(value and value == value.strip() and value.isprintable(), f"empty or invalid {name}")
    return value


def matches(record, **expected):
    for name, value in expected.items():
        actual = field(record, name, type(value))
        require(encode(actual) == encode(value), f"unexpected {name}")


def digest_field(record, name):
    value = field(record, name)
    require(re.fullmatch(r"[0-9a-f]{64}", value), f"invalid {name} SHA-256")
    return value


def count(record, name, minimum=0):
    value = field(record, name, int)
    require(value >= minimum, f"{name} must be at least {minimum}")
    return value


def positive_seconds(record, name):
    value = record.get(name)
    require(type(value) in (int, float) and 0 < value < float("inf"), f"{name} must be positive finite seconds")
    return value


def uuid_field(record, name):
    value = field(record, name)
    require(re.fullmatch(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", value)
            and uuid.UUID(value).int != 0, f"expected a canonical nonzero UUID for {name}")
    return value


def instance_id(group):
    return uuid_field(group, "instanceId")


def timestamp(record, name):
    value = field(record, name)
    match = re.fullmatch(
        r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]((?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9])"
        r"(?:\.([0-9]{1,9}))?(?:[Zz]|[+-]00:00)", value,
    )
    require(match is not None, f"invalid {name} timestamp")
    day, clock, fraction = match.groups()
    # Preserve datetime's microsecond precision for closeout comparisons.
    microseconds = (fraction or "").ljust(6, "0")[:6]
    try:
        return dt.datetime.fromisoformat(f"{day}T{clock}.{microseconds}+00:00")
    except ValueError as error:
        raise QualificationError(f"invalid {name} timestamp") from error


def physical_path(record, name, *, allow_root=False):
    value = field(record, name)
    path = PurePosixPath(value)
    require(path.root == "/" and str(path) == value and ".." not in path.parts
            and not any(char in value for char in "*?[]\\") and (allow_root or value != "/"),
            f"{name} must be an exact absolute canonical path")
    return path


def location(record):
    # Both coordinates come from the target host. Resolving on the controller
    # would lose bind-mount aliases and could consult an unrelated filesystem.
    filesystem = field(record, "filesystem")
    require(re.fullmatch(r"[a-z0-9][a-z0-9._:-]*", filesystem), "expected canonical backing filesystem ID")
    return (physical_path(record, "path"), filesystem,
            physical_path(record, "fsPath", allow_root=True))


def intersects(left, right):
    return left == right or left in right.parents or right in left.parents


def overlaps(left, right):
    a_path, a_fs, a_source = left
    b_path, b_fs, b_source = right
    return intersects(a_path, b_path) or (a_fs == b_fs and intersects(a_source, b_source))


def resources(group, *, owned=False):
    roots = field(group, "roots", list)
    require(roots or not owned, "an owned inventory requires roots")
    paths = [location(item) for item in roots + field(group, "mounts", list)]
    ids = {}
    for key, pattern in (("containers", r"[0-9a-f]{64}"), ("services", r"[A-Za-z0-9_:@.\-]+")):
        values = field(group, key, list)
        require(all(isinstance(v, str) and re.fullmatch(pattern, v) for v in values),
                f"{key} must contain exact identities")
        require(len(set(values)) == len(values), f"duplicate {key}")
        ids[key] = set(values)
    return paths, ids


def disjoint(left, right, label):
    paths, ids = left
    other_paths, other_ids = right
    for a in paths:
        for b in other_paths:
            require(not overlaps(a, b), f"{label}: path or backing mount overlaps ({a[0]}, {b[0]})")
    for key in ids:
        require(not (ids[key] & other_ids[key]), f"{label}: {key} overlap")


def resolve_release(value):
    if value is None:
        helper = Path(__file__).resolve().parents[1] / "release:version"
        result = subprocess.run([str(helper)], text=True, capture_output=True, check=False)
        require(result.returncode == 0, "could not read the repository release from scripts/release:version")
        value = result.stdout.rstrip("\n")
    version = value.removeprefix("v")
    require(RELEASE_VERSION.fullmatch(version), "invalid release; expected X.Y.Z, X.Y.Z-beta.N or X.Y.Z-rc.N with optional v")
    return version


def validate_sheet(sheet, *, release=DECOMMISSION_RELEASE, max_interruption=None):
    matches(sheet, release=release, startHistory="empty", initialExpiryHeld=True)
    for name in ("hostId", "daemonId", "site", "camera", "rig", "endpoint", "authPrincipal",
                 "owner", "store", "bucket", "retentionPolicy"):
        field(sheet, name)
    require(field(sheet, "profile") in ("local-only", "local-plus-archive"), "unknown Silo profile")
    digest_field(sheet, "storageBindingId")
    proof = field(sheet, "releaseProof", dict)
    require(re.fullmatch(r"[0-9a-f]{40}", field(proof, "commit")), "invalid release commit")
    for key in ("checksumsSha256", "cameraAgentSha256", "siloSha256"):
        digest_field(proof, key)
    if is_commit(release):
        matches(proof, commit=release, siloSha256=PIN.removeprefix("sha256:"))
        require(proof.keys() == {"commit", "checksumsSha256", "cameraAgentSha256", "siloSha256"},
                "unexpected fields in development release proof")
    interruption = positive_seconds(sheet, "interruptionSeconds")
    if max_interruption is not None:
        require(interruption <= max_interruption, f"rehearsal interruption limit exceeds {max_interruption} seconds")
    require(type(interruption) is int and interruption >= 1, "missing or invalid interruptionSeconds")
    count(sheet, "minFreeBytes", 1)
    catalogs = field(sheet, "catalogs", list)
    require(catalogs, "pinned catalogs required")
    for catalog in catalogs:
        field(catalog, "id")
        field(catalog, "version")
        digest_field(catalog, "sha256")

    placement = field(sheet, "placement", dict)
    placed = {key: location(field(placement, key, dict)) for key in ("state", "silo", "backup", "catalog")}
    for primary in ("state", "silo"):
        require(not overlaps(placed[primary], placed["backup"]), "backup overlaps primary storage")
    old = field(sheet, "obsolete", dict)
    active = field(sheet, "active", dict)
    authority = field(sheet, "cutoverAuthorization", dict)
    matches(authority, hostId=sheet["hostId"], daemonId=sheet["daemonId"], camera=sheet["camera"],
            newInstance=instance_id(active), oldInstance=instance_id(old))
    for key in ("record", "operator"):
        field(authority, key)
    require(field(authority, "scope") in ("disposable", "site"), "invalid cutover authorization scope")
    if is_commit(release):
        matches(authority, scope="disposable")
    old_resources = resources(old, owned=True)
    active_resources = resources(active, owned=True)
    active_resources[0].extend(placed.values())
    for group in ("recoveryUnit", "references"):
        paths, ids = resources(field(sheet, group, dict), owned=group == "recoveryUnit")
        active_resources[0].extend(paths)
        for key in ids:
            active_resources[1][key].update(ids[key])

    require(old["instanceId"] != active["instanceId"], "obsolete and active instance IDs coincide")
    disjoint(old_resources, active_resources, "obsolete/active")
    owners = {old["instanceId"], active["instanceId"]}
    for sibling in field(sheet, "siblings", list):
        owner = instance_id(sibling)
        require(owner not in owners, "duplicate sibling instance ID")
        owners.add(owner)
        sibling_resources = resources(sibling, owned=True)
        disjoint(old_resources, sibling_resources, "obsolete/sibling")
        disjoint(active_resources, sibling_resources, "active/sibling")
    return checksum(sheet)


def admission(receipt, sheet):
    matches(receipt, instanceId=sheet["active"]["instanceId"])
    field(receipt, "captureId")
    digest_field(receipt, "sha256")
    count(receipt, "bytes", 1)
    return receipt


def publication(receipt, sheet):
    admission(receipt, sheet)
    matches(receipt, store=sheet["store"], bucket=sheet["bucket"])
    field(receipt, "key")
    require(field(receipt, "versionId").lower() not in ("latest", "null", "current"), "exact versionId required")
    return receipt


def same_capture(receipt, witnessed):
    matches(receipt, **{key: witnessed[key] for key in ("captureId", "instanceId", "sha256", "bytes")})


def same_version(read, committed, sheet):
    publication(read, sheet)
    matches(read, **{key: committed[key] for key in
                     ("instanceId", "captureId", "store", "bucket", "key", "versionId", "sha256", "bytes")})


def check_ready(row, sheet, admitted):
    for key in ("release", "site", "rig", "camera", "endpoint", "authPrincipal", "catalogs", "store", "bucket", "placement",
                "storageBindingId", "releaseProof"):
        matches(row, **{key: sheet[key]})
    matches(row, instanceId=sheet["active"]["instanceId"], authenticated=True,
            bindingVerified=True, expiryHeld=True, admissionHeld=True, admissions=admitted, writers=[],
            cameraHolders=[sheet["active"]["instanceId"]], obsoleteDisabled=True)
    require(field(row, "anonymousStatus", int) in (401, 403), "anonymous operations request was not refused")
    require(count(row, "freeBytes") >= sheet["minFreeBytes"], "capacity stop limit reached")


def recovery_pause_owner(pause):
    operation = uuid_field(pause, "operationId")
    if pause.get("ownerOperationId") in (None, str(uuid.UUID(int=0))):
        return operation
    return uuid_field(pause, "ownerOperationId")


def check_recovery_pause(pause, resumed_from_version):
    owner = recovery_pause_owner(pause)
    matches(pause, cameraFenced=True)
    require(field(pause, "httpStatus", int) in (200, 500), "unexpected lifecycle pause response")
    identity = {"idempotency_key": f"lifecycle:{pause['operationId']}:pause",
                "actor": f"installer-lifecycle:{owner}", "target_state": "paused"}
    journal = field(pause, "journal", dict)
    matches(journal, state="paused")
    version = count(journal, "version", 1)
    # The held version advances to Running, then PauseRequested, then Paused.
    require(version > resumed_from_version + 2, "recovery pause must follow the accepted first resume")
    matches(field(journal, "latestCommand", dict), **identity, status="completed",
            result_state="paused", changed=1, result_version=version)
    matches(field(pause, "captureControl", dict), state="Paused", isInitialized=True, version=version)
    # A 500 can follow a committed pause request. If the first fenced read
    # found it pending, startup must complete that same command at N+1.
    if "pendingJournal" in pause:
        pending = field(pause, "pendingJournal", dict)
        matches(pending, state="pause_requested")
        pending_version = count(pending, "version", 1)
        require(pending_version + 1 == version, "completed pause must advance the pending version once")
        matches(field(pending, "latestCommand", dict), **identity, status="pending")


def check_step(step, row, sheet, history):
    active = sheet["active"]["instanceId"]
    old = sheet["obsolete"]["instanceId"]
    matches(row, hostId=sheet["hostId"], daemonId=sheet["daemonId"], camera=sheet["camera"])
    dev = is_commit(sheet["release"])
    if dev:
        matches(row, releaseProof=sheet["releaseProof"])
        try:
            check_release_claims(row, rehearsal_release(sheet["releaseProof"]), step, required=True)
        except ValueError as error:
            raise QualificationError(str(error)) from error
    if step != "identify-disposable":
        matches(row, obsoleteRunning=False)
    if step == "identify-disposable":
        matches(row, disposable=True, oldInstance=old, newInstance=active,
                authorizationRecord=sheet["cutoverAuthorization"]["record"], releaseProof=sheet["releaseProof"],
                checksumsVerified=True, provenanceVerified=not dev, sheetSha256=checksum(sheet))
        uuid_field(row, "bootId")
        minimum = positive_seconds(row, "observationMinimumSeconds")
        if "observationMinimumSeconds" in sheet:
            require(minimum == sheet["observationMinimumSeconds"], "observation minimum differs from the sheet")
    elif step in ("stop-obsolete", "reboot-and-check"):
        matches(row, instanceId=old, restartEnabled=False, cameraHolders=[], writers=[])
        boot = uuid_field(row, "bootId")
        require((boot == history["identify-disposable"]["bootId"]) == (step == "stop-obsolete"),
                "unexpected boot identity at obsolete shutdown or reboot")
    elif step in ("install-held", "fix-forward-held"):
        check_ready(row, sheet, 0)
        matches(row, galleryCaptures=0, publications=0)
        uuid_field(row, "pauseOwnerOperationId")
        count(row, "pauseVersion", 1)
        if step == "fix-forward-held":
            matches(row, route="fix-forward")
    elif step == "fault-before-resume":
        matches(row, instanceId=active, candidateStopped=True, obsoleteDisabled=True, cameraHolders=[],
                writers=[], admissions=0, journalAndSpoolChecked=True, publications=0)
    elif step == "resume-and-fault-first-admission":
        held = history["fix-forward-held"]
        matches(row, instanceId=active, resumeAccepted=True, owner=sheet["owner"], expiryHeld=True,
                resumeOwnerOperationId=held["pauseOwnerOperationId"], resumeExpectedVersion=held["pauseVersion"],
                witnessArmedBeforeResume=True, writersAtResume=[active], holdersAtResume=[active],
                faultAt="first-durable-admission", admissions=1, candidateStopped=True, obsoleteDisabled=True,
                writers=[], cameraHolders=[])
        count(admission(field(row, "firstAdmission", dict), sheet), "sequence", 1)
    elif step == "recover-new-layout":
        check_ready(row, sheet, 1)
        matches(row, route="new-layout-recovery")
        first_resume = history["resume-and-fault-first-admission"]
        check_recovery_pause(field(row, "recoveryPause", dict), first_resume["resumeExpectedVersion"])
        recovered = admission(field(row, "recoveredAdmission", dict), sheet)
        witnessed = first_resume["firstAdmission"]
        same_capture(recovered, witnessed)
        matches(recovered, sequence=witnessed["sequence"])
    elif step == "resume-and-verify":
        pause = history["recover-new-layout"]["recoveryPause"]
        matches(row, instanceId=active, resumeAccepted=True, writers=[active], cameraHolders=[active],
                resumeOwnerOperationId=recovery_pause_owner(pause), resumeExpectedVersion=pause["journal"]["version"],
                obsoleteDisabled=True, owner=sheet["owner"], expiryHeld=True, peakWriters=1, centralRequests=0)
        archive = "disabled" if sheet["profile"] == "local-only" else "reachable"
        matches(row, archiveState=archive)
        require(count(row, "freeBytes") >= sheet["minFreeBytes"], "capacity stop limit reached")
        require(positive_seconds(row, "interruptionSeconds") <= sheet["interruptionSeconds"],
                "interruption budget exceeded")
        require(positive_seconds(row, "observationSeconds") >= history["identify-disposable"]["observationMinimumSeconds"],
                "observation shorter than the approved minimum")
        positive_seconds(row, "cadenceSeconds")
        retained = publication(field(row, "retained", dict), sheet)
        same_capture(retained, history["recover-new-layout"]["recoveredAdmission"])
        fresh = publication(field(row, "settled", dict), sheet)
        require(fresh["captureId"] != retained["captureId"], "a newly settled exposure is required")
        matches(row, currentSkyCaptureId=fresh["captureId"])
        gallery = field(row, "historyCaptureIds", list)
        require(all(isinstance(value, str) and value for value in gallery),
                "historyCaptureIds must contain nonempty strings")
        require(all(capture["captureId"] in gallery for capture in (retained, fresh)),
                "new history must contain both verified captures")
        same_version(field(row, "recentRead", dict), fresh, sheet)
        same_version(field(row, "restoredRead", dict), retained, sheet)
        digest_field(row, "backupReceiptSha256")
        require(field(row, "backupRecoveryDaemonId") != sheet["daemonId"], "backup recovery used the primary daemon")
        same_version(field(row, "backupRecoveryRead", dict), retained, sheet)
    else:
        raise QualificationError(f"unknown rehearsal step: {step}")


def parse_json(content):
    def reject_constant(value):
        raise QualificationError(f"invalid JSON constant: {value}")

    parsed = json.loads(content, object_pairs_hook=unique_keys, parse_constant=reject_constant)
    encode(parsed)  # Also reject numeric overflow to infinity before recording any evidence.
    return parsed


def read_json(path):
    return parse_json(Path(path).read_text(encoding="utf-8"))


def record_bytes(record):
    return (encode(record) + "\n").encode("utf-8")


def save_record(path, content):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as stream:
        pending = Path(stream.name)
        try:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
            pending.replace(path)
            sync_directory(path.parent)
        finally:
            pending.unlink(missing_ok=True)


def observed_rehearsal(sheet, observations):
    """Project the nine accepted driver observations into Wave 4's canaryObserved row."""
    reboot = observations["reboot-and-check"]
    install = observations["install-held"]
    fault = observations["fault-before-resume"]
    fixed = observations["fix-forward-held"]
    first = observations["resume-and-fault-first-admission"]["firstAdmission"]
    recovered = observations["recover-new-layout"]
    final = observations["resume-and-verify"]
    return {
        "stages": list(STEPS),
        "obsoleteInactiveAfterHostRestart": not reboot["obsoleteRunning"] and not reboot["restartEnabled"],
        "emptyHistoryAndHeldStartVerified": install["admissionHeld"] and install["galleryCaptures"] == 0,
        "preResumeFixForwardVerified": fault["journalAndSpoolChecked"] and fixed["route"] == "fix-forward",
        "firstAdmissionRecovered": recovered["recoveredAdmission"]["sha256"] == first["sha256"],
        "operatorChecksVerified": final["currentSkyCaptureId"] == final["recentRead"]["captureId"],
        "independentBackupReadVerified": final["backupRecoveryDaemonId"] != sheet["daemonId"],
        "expiryHeld": final["expiryHeld"], "peakWriters": final["peakWriters"], "centralRequests": final["centralRequests"],
        "verifiedCaptures": len({final["recentRead"]["captureId"], final["restoredRead"]["captureId"]}),
        "interruptionSeconds": final["interruptionSeconds"], "interruptionLimitSeconds": sheet["interruptionSeconds"],
        "minimumFreeBytes": min(row["freeBytes"] for row in (install, fixed, recovered, final)),
        "freeBytesFloor": sheet["minFreeBytes"], "observationSeconds": final["observationSeconds"],
        "observationMinimumSeconds": observations["identify-disposable"]["observationMinimumSeconds"],
        "archiveState": final["archiveState"],
    }


def rehearsal_release(proof):
    return {**({"tag": proof["tag"]} if "tag" in proof else {}), "stateContract": STATE_CONTRACT,
            "stockSiloIndexDigest": PIN, "sourceCommit": proof["commit"], "checksumsSha256": proof["checksumsSha256"],
            "cameraAgentImageDigest": "sha256:" + proof["cameraAgentSha256"]}


def planning_manifest(sheet, summary, summary_digest):
    results = {"evidence": [SUMMARY]}
    if summary["mode"] == "simulation":
        results.update(
            rehearsal=summary["rehearsal"], activeOwner=summary["observations"]["resume-and-verify"]["owner"],
            labAuthorizationRef=sheet["cutoverAuthorization"]["record"], operator=sheet["cutoverAuthorization"]["operator"],
        )
    return {
        "schemaVersion": 1, "executionMode": "synthetic-example", "verdict": "blocked",
        "recordedAt": dt.datetime.now(dt.timezone.utc).isoformat().replace("+00:00", "Z"),
        "release": rehearsal_release(sheet["releaseProof"]),
        "tracks": {"canary": {
            "verdict": "blocked", "results": results,
            "note": "Planning evidence only. Exact-release qualification, installed rehearsal and site sign-off are pending.",
        }},
        "artifacts": [{"path": SUMMARY, "sha256": summary_digest}],
    }


def rehearse(sheet, output, mode, run=None, *, release):
    # Claim a new evidence directory before the first action. A killed driver
    # leaves an incomplete record identifying the last attempted command.
    private(output.parent)
    output.mkdir(mode=0o700)
    summary = {"format": 1, "mode": mode, "status": "incomplete", "steps": [], "observations": {}}
    try:
        fingerprint = validate_sheet(sheet, release=release, max_interruption=1800)
        if is_commit(release):
            summary.update(release=release, releaseProof=sheet["releaseProof"])
        else:
            matches(sheet["releaseProof"], tag=f"v{release}")
        summary["sheetSha256"] = fingerprint
        if "observationMinimumSeconds" in sheet:
            positive_seconds(sheet, "observationMinimumSeconds")
        hyg_catalogs = {"hyg-v44-production", "hyg-v44-openngc-production"}
        if sheet["cutoverAuthorization"]["scope"] == "disposable":
            hyg_catalogs.update(("hyg-v44-fixture", "hyg-v44-openngc-fixture"))
        require(any(pin["id"] in hyg_catalogs for pin in sheet["catalogs"]), "a pinned HYG 4.4 catalog is required")
        summary["steps"] = list(STEPS)
        if mode == "dry-run":
            summary["status"] = "planned"
        else:
            require(mode in ("simulation", "disposable-driver") and callable(run), "missing rehearsal runner")
            matches(sheet["cutoverAuthorization"], scope="disposable")
            for step in STEPS:
                summary["pending"] = step
                save_record(output / SUMMARY, record_bytes(summary))
                row = run(step, sheet, summary["observations"])
                # Direct callers can return values the CLI JSON parser already rejects.
                try:
                    encode(row)
                except (TypeError, ValueError) as error:
                    raise QualificationError(f"{step}: observation is not valid JSON: {error}") from error
                try:
                    check_step(step, row, sheet, summary["observations"])
                except QualificationError:
                    summary["refusedObservation"] = row
                    raise
                summary["observations"][step] = row
            del summary["pending"]
            summary["rehearsal"] = observed_rehearsal(sheet, summary["observations"])
            summary["status"] = "passed"
        # The final summary commits the run. An interruption during manifest
        # publication leaves the prior checkpoint and cannot validate as a bundle.
        final = record_bytes(summary)
        if mode in ("dry-run", "simulation"):
            manifest = planning_manifest(sheet, summary, hashlib.sha256(final).hexdigest())
            save_record(output / WAVE4_MANIFEST, record_bytes(manifest))
        save_record(output / SUMMARY, final)
    except (KeyboardInterrupt, Exception) as error:
        summary["status"] = "refused"
        summary["reason"] = str(error) or type(error).__name__
        summary.pop("rehearsal", None)
        if mode in ("dry-run", "simulation"):
            (output / WAVE4_MANIFEST).unlink(missing_ok=True)
        save_record(output / SUMMARY, record_bytes(summary))
        raise
    return summary


class DisposableFixture:
    """Model a reboot and capture faults on temporary files. Never opens a device or daemon."""

    def __init__(self, root):
        self.root = root
        self.boot_id = str(uuid.uuid4())
        self.autostart = root / "obsolete-autostart"
        self.autostart.touch()
        self.spool = root / "first-admission"
        self.journal = root / "admission-journal"
        self.capture = str(uuid.uuid4())
        self.pause_owner = str(uuid.uuid4())
        self.pause_version = 1
        self.versions = root / "versions"
        self.versions.mkdir()

    def receipt(self, path, capture, sheet):
        data = path.read_bytes()
        return {"instanceId": sheet["active"]["instanceId"], "captureId": capture,
                "sha256": hashlib.sha256(data).hexdigest(), "bytes": len(data)}

    def journal_receipt(self, sheet):
        entry = read_json(self.journal)
        return {**self.receipt(self.spool, entry["captureId"], sheet), **entry}

    def recover_pause(self):
        # Model the runbook's pending pause followed by fenced startup on the
        # preserved state. The admission journal and spool are left in place.
        operation = str(uuid.uuid4())
        self.pause_owner = str(uuid.uuid4())
        command = {"idempotency_key": f"lifecycle:{operation}:pause",
                   "actor": f"installer-lifecycle:{self.pause_owner}", "target_state": "paused"}
        pending = {"state": "pause_requested", "version": self.pause_version + 1,
                   "latestCommand": dict(command, status="pending")}
        self.pause_version = pending["version"] + 1
        completed = dict(command, status="completed", changed=1, result_state="paused", result_version=self.pause_version)
        return {"operationId": operation, "ownerOperationId": self.pause_owner, "httpStatus": 500,
                "cameraFenced": True, "pendingJournal": pending,
                "journal": {"state": "paused", "version": self.pause_version, "latestCommand": completed},
                "captureControl": {"state": "Paused", "isInitialized": True, "version": self.pause_version}}

    def run(self, step, sheet, history):
        old, active = sheet["obsolete"]["instanceId"], sheet["active"]["instanceId"]
        row = {key: sheet[key] for key in ("hostId", "daemonId", "camera")}
        dev = is_commit(sheet["release"])
        if dev:
            row["releaseProof"] = sheet["releaseProof"]
        if step == "identify-disposable":
            row.update(disposable=True, bootId=self.boot_id, oldInstance=old, newInstance=active,
                       authorizationRecord=sheet["cutoverAuthorization"]["record"], releaseProof=sheet["releaseProof"],
                       checksumsVerified=True, provenanceVerified=not dev, sheetSha256=checksum(sheet),
                       observationMinimumSeconds=sheet.get("observationMinimumSeconds", 1))
        elif step in ("stop-obsolete", "reboot-and-check"):
            if step == "stop-obsolete":
                self.autostart.unlink()
            else:
                self.boot_id = str(uuid.uuid4())
            running = self.autostart.exists()
            row.update(instanceId=old, bootId=self.boot_id, obsoleteRunning=running, restartEnabled=running,
                       writers=[old] if running else [], cameraHolders=[old] if running else [])
        elif step in ("install-held", "fix-forward-held", "recover-new-layout"):
            row.update({key: sheet[key] for key in
                        ("release", "site", "rig", "endpoint", "authPrincipal", "catalogs", "store", "bucket", "placement",
                         "storageBindingId", "releaseProof")})
            row.update(instanceId=active, authenticated=True, anonymousStatus=401,
                       bindingVerified=True, expiryHeld=True, admissionHeld=True,
                       admissions=int(self.journal.exists()), writers=[], cameraHolders=[active],
                       obsoleteDisabled=not self.autostart.exists(), freeBytes=sheet["minFreeBytes"])
            if step != "recover-new-layout":
                published = len(list(self.versions.iterdir()))
                row.update(pauseOwnerOperationId=self.pause_owner, pauseVersion=self.pause_version,
                           galleryCaptures=published, publications=published)
            if step == "fix-forward-held":
                row["route"] = "fix-forward"
            if step == "recover-new-layout":
                row.update(route="new-layout-recovery", recoveryPause=self.recover_pause(),
                           recoveredAdmission=self.journal_receipt(sheet))
        elif step == "fault-before-resume":
            row.update(instanceId=active, candidateStopped=True, obsoleteDisabled=not self.autostart.exists(),
                       cameraHolders=[], writers=[], admissions=int(self.journal.exists()),
                       journalAndSpoolChecked=self.journal.exists() == self.spool.exists(),
                       publications=len(list(self.versions.iterdir())))
        elif step == "resume-and-fault-first-admission":
            create_file(self.spool, str(uuid.uuid4()))
            create_file(self.journal, encode({"instanceId": active, "captureId": self.capture, "sequence": 1}))
            row.update(instanceId=active, resumeAccepted=True, writersAtResume=[active], holdersAtResume=[active],
                       owner=sheet["owner"], expiryHeld=True, witnessArmedBeforeResume=True,
                       resumeOwnerOperationId=self.pause_owner, resumeExpectedVersion=self.pause_version,
                       faultAt="first-durable-admission", admissions=1, candidateStopped=True,
                       obsoleteDisabled=not self.autostart.exists(), cameraHolders=[], writers=[],
                       firstAdmission=self.journal_receipt(sheet))
            self.pause_version += 1
        elif step == "resume-and-verify":
            def publish(path, capture):
                version = str(uuid.uuid4())
                (self.versions / version).write_bytes(path.read_bytes())
                return dict(self.receipt(path, capture, sheet), store=sheet["store"], bucket=sheet["bucket"],
                            key=capture, versionId=version)

            def read_version(committed, directory):
                read = self.receipt(directory / committed["versionId"], committed["captureId"], sheet)
                return {**committed, **read}

            recent = self.root / "next-admission"
            create_file(recent, str(uuid.uuid4()))
            retained = publish(self.spool, self.capture)
            settled = publish(recent, str(uuid.uuid4()))
            backup = self.root / "backup"
            backup.mkdir()
            for item in (retained, settled):
                (backup / item["versionId"]).write_bytes((self.versions / item["versionId"]).read_bytes())
            row.update(instanceId=active, resumeAccepted=True, writers=[active], cameraHolders=[active],
                       resumeExpectedVersion=self.pause_version, resumeOwnerOperationId=self.pause_owner,
                       obsoleteDisabled=not self.autostart.exists(), owner=sheet["owner"], expiryHeld=True,
                       centralRequests=0, archiveState="disabled" if sheet["profile"] == "local-only" else "reachable",
                       freeBytes=sheet["minFreeBytes"], peakWriters=1, interruptionSeconds=1, cadenceSeconds=1,
                       observationSeconds=history["identify-disposable"]["observationMinimumSeconds"],
                       retained=retained, settled=settled, historyCaptureIds=[retained["captureId"], settled["captureId"]],
                       currentSkyCaptureId=settled["captureId"], recentRead=read_version(settled, self.versions),
                       restoredRead=read_version(retained, self.versions), backupReceiptSha256=checksum([retained, settled]),
                       backupRecoveryDaemonId="simulated-recovery-" + self.boot_id,
                       backupRecoveryRead=read_version(retained, backup))
        else:
            raise QualificationError(f"unknown fixture step: {step}")
        if step != "identify-disposable":
            row["obsoleteRunning"] = self.autostart.exists()
        return row


def space_readings(record, key, filesystems):
    readings = field(record, key, dict)
    require(set(readings) == filesystems, f"{key} must cover the obsolete inventory filesystems")
    return {fs: count(readings, fs) for fs in filesystems}


def verify_decommission(sheet, phase, observed=None, evidence=None, *, now=None):
    fingerprint = validate_sheet(sheet)
    result = {"format": 1, "phase": phase, "sheetSha256": fingerprint}
    if phase == "inventory":
        return dict(result, status="isolated")

    # The observed sheet is a fresh census of the same immutable selection,
    # including sibling resources, recovery dependencies and all backing paths.
    require(validate_sheet(observed) == fingerprint, "ownership recheck differs from approved sheet")
    active, old = sheet["active"]["instanceId"], sheet["obsolete"]["instanceId"]
    auth = field(evidence, "authorization", dict)
    matches(auth, action="purge", decision="approved", instanceId=old, sheetSha256=fingerprint,
            hostId=sheet["hostId"], daemonId=sheet["daemonId"])
    field(auth, "operator")
    field(auth, "record")
    field(auth, "observationRecord")
    matches(evidence, confirmInstanceId=old)
    recheck = field(evidence, "recheck", dict)
    matches(recheck, instanceId=old, obsoleteDisabled=True, obsoleteRunning=False, cameraHolders=[active], writers=[active],
            hostId=sheet["hostId"], daemonId=sheet["daemonId"], sheetSha256=fingerprint)
    checked_at = timestamp(recheck, "atUtc")
    require(timestamp(auth, "atUtc") <= checked_at, "ownership recheck predates site authorization")
    valid_seconds = count(auth, "recheckValidSeconds", 1)
    now = now or dt.datetime.now(dt.timezone.utc)
    filesystems = {item["filesystem"] for item in sheet["obsolete"]["roots"] + sheet["obsolete"]["mounts"]}
    before = space_readings(recheck, "freeBytes", filesystems)
    allocated = space_readings(recheck, "ownedAllocatedBytes", filesystems)
    require(sum(allocated.values()) > 0, "no obsolete physical allocation to reclaim")
    high_sequence = count(recheck, "highestSequence")
    retained = publication(field(recheck, "retained", dict), sheet)
    if phase == "pre-purge":
        require(0 <= (now - checked_at).total_seconds() <= valid_seconds, "ownership recheck is stale or in the future")
        return dict(result, status="pre-purge-verified")

    require(phase == "post-purge", "unknown decommission phase")
    purge = field(evidence, "purge", dict)
    matches(purge, instanceId=old, hostId=sheet["hostId"], daemonId=sheet["daemonId"],
            sheetSha256=fingerprint, inventoryRemoved=True)
    operation = field(purge, "operationId")
    started, finished = timestamp(purge, "startedUtc"), timestamp(purge, "finishedUtc")
    post = field(evidence, "after", dict)
    settled_at = timestamp(post, "settledUtc")
    require(0 <= (started - checked_at).total_seconds() <= valid_seconds, "ownership recheck was stale at removal")
    require(checked_at <= started <= finished < settled_at <= timestamp(post, "atUtc") <= now,
            "expected pre-removal recheck, purge, new settlement, then reads")
    matches(post, hostId=sheet["hostId"], daemonId=sheet["daemonId"], instanceId=active,
            cameraHolders=[active], writers=[active], siblingInventoryIntact=True, operationId=operation)
    after = space_readings(post, "freeBytes", filesystems)
    require(not any(space_readings(post, "ownedAllocatedBytes", filesystems).values()),
            "obsolete allocation remains after purge")
    deltas = {fs: after[fs] - before[fs] for fs in filesystems}
    require(all(delta >= 0 and (not allocated[fs] or delta > 0) for fs, delta in deltas.items()),
            "no verified space recovery on an inventoried filesystem")
    settled = publication(field(post, "settled", dict), sheet)
    require(count(post, "settledSequence") > high_sequence, "settled exposure predates the pre-purge watermark")
    require(settled["captureId"] != retained["captureId"], "newly settled exposure repeats retained capture")
    same_version(field(post, "recentRead", dict), settled, sheet)
    same_version(field(post, "restoredRead", dict), retained, sheet)
    return dict(result, status="post-purge-verified", recoveredBytes=deltas)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    rehearsal = commands.add_parser(
        "rehearse", description="Rehearse on a disposable fixture or an approved lab driver.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=f"""Dry runs and simulations write {WAVE4_MANIFEST} beside the private summary.
Their Wave 4 verdict is blocked. An installed, exact-release driver run supplies
the rehearsal row for the operator's live bundle.

Track 3 driver observations supplement the runbook as follows.
  identify-disposable reads observationMinimumSeconds from the authorized window.
    If the sheet also supplies this limit, the values must agree. The maximum
    interruption limit on the sheet is 1800 seconds.
  Held readiness includes anonymousStatus (401 or 403). Before first resume,
    supply galleryCaptures, publications (both zero), pauseOwnerOperationId and
    pauseVersion. The pre-resume fault must independently observe zero publications.
  Both resumes report owner, expiryHeld, resumeOwnerOperationId and the accepted
    resumeExpectedVersion. At the first fault also report witnessArmedBeforeResume
    and the journal sequence on firstAdmission and later on recoveredAdmission.
  recover-new-layout supplies recoveryPause with operationId, optional
    ownerOperationId, httpStatus (200 or reconciled 500), cameraFenced (true),
    journal (state, version, latestCommand) and captureControl (the authenticated
    lifecycle value). Keep the SQL column names on latestCommand. Include
    pendingJournal in the same shape if the first fenced read saw pause_requested.
  resume-and-verify reports peakWriters over the handoff, historyCaptureIds,
    measured cadenceSeconds, interruptionSeconds and observationSeconds.""")
    rehearsal.add_argument("--sheet", required=True, type=Path)
    add_release_arguments(rehearsal, default_help="default: repository version from scripts/release:version", legacy=True)
    rehearsal.add_argument("--output", required=True, type=Path, help="new owner-only evidence directory")
    rehearsal.add_argument("--max-seconds", type=int, default=3600, help="total deadline for the disposable driver")
    modes = rehearsal.add_mutually_exclusive_group(required=True)
    modes.add_argument("--dry-run", action="store_true", help="validate identities and emit a plan")
    modes.add_argument("--simulate", action="store_true", help="exercise the handoff on temporary fixture bytes")
    modes.add_argument("--driver", type=Path, help="trusted executable on the disposable host's controller")
    verify = commands.add_parser("decommission", description="Verify supplied evidence without changing the target.")
    verify.add_argument("--sheet", required=True, type=Path)
    verify.add_argument("--phase", required=True, choices=("inventory", "pre-purge", "post-purge"))
    verify.add_argument("--observed-sheet", type=Path, help="immediate pre-removal census")
    verify.add_argument("--evidence", type=Path, help="authorization, recheck and phase observations")
    args = parser.parse_args(argv)
    try:
        if args.command == "rehearse":
            selection = select_release(args, default=None, version_pattern=RELEASE_VERSION)
            release = selection if is_commit(selection) else resolve_release(selection)
        sheet = read_json(args.sheet)
        if args.command == "decommission":
            if args.phase == "inventory":
                result = verify_decommission(sheet, args.phase)
            else:
                require(args.observed_sheet and args.evidence, "pre/post-purge require --observed-sheet and --evidence")
                require(not args.sheet.samefile(args.observed_sheet), "supply a separately collected ownership recheck")
                result = verify_decommission(sheet, args.phase, read_json(args.observed_sheet), read_json(args.evidence))
        elif args.dry_run:
            result = rehearse(sheet, args.output, "dry-run", release=release)
        elif args.simulate:
            with tempfile.TemporaryDirectory() as folder:
                fixture = DisposableFixture(Path(folder))
                result = rehearse(sheet, args.output, "simulation", fixture.run, release=release)
        else:
            driver = args.driver.resolve(strict=True)
            require(driver.is_file() and os.access(driver, os.X_OK), "expected an executable disposable driver")
            require(args.max_seconds > 0, "driver deadline must be positive")
            commands = Commands(args.max_seconds)

            def run(step, sheet, history):
                raw = commands.run([str(driver), step], data=encode({"sheet": sheet, "observations": history}),
                                   seconds=args.max_seconds)
                return parse_json(raw)

            result = rehearse(sheet, args.output, "disposable-driver", run, release=release)
        print(encode(result))
        return 0
    except (QualificationError, OSError, ValueError, subprocess.TimeoutExpired) as error:
        print(encode({"status": "refused", "reason": str(error)}), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
