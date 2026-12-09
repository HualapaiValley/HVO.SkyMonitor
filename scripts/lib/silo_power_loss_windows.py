"""Prepare and package Wave 4 Track 2 evidence from offline receipts.

Run --simulate --output DIR for an annotated input example. Use --sheet for
the campaign.json layout and --receipts for the directory containing receipts/
and proof files. For live packaging, the sheet and every receipt must declare
executionMode "live" and report actual independently collected observations.
The campaign's release and powerLoss sections use the manifest fields, omitting
faultWindows and evidence. release.verificationEvidence is a {path, sha256}
receipt for the sanitized release proof. Every window has a fixed receipt path
receipts/<window-id>.json and three distinct {path, sha256} proof references.
If a window receipt declares a releaseTag, it must agree with the campaign tag.

In the witness and verification summaries, admission IDs identify exact
capture/sequence receipts. Publication IDs are (groupId, revisionId) pairs.
Use the latest durable checkpoint and count only dispatched acquisitions.
recoveryCompletedUtc is cutUtc plus elapsedFromCutSeconds, rounded up to a
nanosecond. Use Z or +00:00 on input. Windows are ordered by actual cut time.
The verification proof must record the exact versions, lengths and digests
read by the reviewed qualifier revision, identified by qualifierCommit and
qualifierReviewRef. Proof paths and SHA-256 values refer to sanitized files.
Use aliases and private record references for device, operator, run identities
and authorizations. The accountable reviewer checks those original records
and the independence of the witness and equipment observation.
"""

import argparse
from contextlib import contextmanager, ExitStack
from dataclasses import dataclass
import datetime as dt
from fractions import Fraction
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import tempfile

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from cameraagent_silo_evidence import BASELINE, POWER_LOSS_WINDOWS, SAFE_ID
from cameraagent_silo_runtime import PIN, sync_directory
from wave4_release import (
    BASELINE_TAG, COMMIT_IDENTITY_FIELDS, add_release_arguments, check_release_artifact, check_release_claims,
    commit_identity, is_commit_release, release_selector_fields, select_release,
)


SYNTHETIC = "synthetic-example"
MANIFEST = "manifest.json"
RELEASE_CONTRACT = {
    "stateContract": "cameraagent-silo-state-v1",
    "stockSiloIndexDigest": PIN,
}
CUT_METHODS = (
    "ac-cord-unplug", "pdu-relay-cut", "dc-supply-switch",
    "ups-output-cut", "breaker-trip", "poe-port-power-cut",
)
TARGET = {"disposableNonProduction": True, "filesystem": "ext4", "nvme": True, "osync": "on"}
AUTHORIZATION_FIELDS = ("ownerAuthorizationRef", "deviceId", "cutMethod", "cutMethodDetail", "physicalOperator")
PROOF_ROLES = ("equipment", "witness", "verification")
BASELINE_NOTE = "The #1964 baseline has no measured physical power-loss recovery time."
DECISION_NOTES = (
    "Decision 1 pending. Roy approves the exact non-production ARM64 NVMe target and the disposable ext4/NVMe "
    "power-cut device, physical cut method, named physical operator and UTC window. Bind the amd64 rig, daemons, "
    "mount identities, fixture profiles, archive/controller and independent witness/backup storage to the lab allocation. "
    "Keep real identities and credentials in the private evidence store.",
    "Decision 2 pending. Roy approves release cut timing after the release dependencies are satisfied. Record the "
    "approved tag, source commit and release authorization. Verify the selected release's published assets and "
    "attestations before installed trials.",
)
BUILD_DECISION_NOTES = (DECISION_NOTES[0],
                        "Decision 2 pending. Record the approved development/v1 commit, image digests and local "
                        "asset checksums before installed trials.")
NANOSECOND = 1_000_000_000
UTC = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]((?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9])"
    r"(\.[0-9]{1,9})?(?:[Zz]|\+00:00)"
)
BOOT_ID = re.compile(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")
SHA256 = re.compile(r"[0-9a-f]{64}")
IMAGE_DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
COMMIT = re.compile(r"[0-9a-f]{40}")
ARTIFACT_PATH = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9._-]*(?:/[A-Za-z0-9_-][A-Za-z0-9._-]*)*")
ZERO_COUNTS = ("partialGroupsExposed", "sha256Mismatches", "silentDataCorruption", "silentCatalogCorruption")


class UnsafeInput(ValueError):
    """Input cannot safely be read, interpreted, or published."""


class InvalidEvidence(ValueError):
    """A supplied observation contradicts a qualification requirement."""


class MissingEvidence(InvalidEvidence):
    """A required authorization or observation is absent."""


@dataclass(frozen=True)
class VerifiedWindow:
    cut: int
    recovered: int
    run_root: str
    result: dict


class Assessment:
    def __init__(self):
        self.failed = []
        self.blocked = []

    @contextmanager
    def check(self, section):
        try:
            yield
        except MissingEvidence as error:
            self.blocked.append(f"{section}: {error}")
        except InvalidEvidence as error:
            self.failed.append(f"{section}: {error}")


def require(condition, message):
    if not condition:
        raise InvalidEvidence(message)


def fields(record, label, names=(), *, optional=()):
    require(type(record) is dict, f"{label} must be an object")
    if names or optional:
        require(record.keys() <= set(names) | set(optional), f"{label} contains an unknown field")
        missing = set(names) - record.keys()
        if missing:
            raise MissingEvidence(f"{label} missing {', '.join(sorted(missing))}")
    return record


def text(value, label):
    require(isinstance(value, str) and re.search(r"\S", value) and not re.search(r"[\x00-\x1f\x7f]", value),
            f"{label} must be nonblank text without control characters")
    return value


def token(value, label, pattern):
    require(isinstance(value, str) and pattern.fullmatch(value), f"invalid {label}")
    return value


def count(value, label):
    require(type(value) is int and value >= 0, f"{label} must be a nonnegative integer")
    return value


def positive(value, label):
    require((type(value) is int or (type(value) is float and math.isfinite(value))) and value > 0,
            f"{label} must be a finite positive number")
    return value


def utc(value, label="timestamp"):
    """Return an exact nanosecond instant and its manifest spelling."""
    match = UTC.fullmatch(value) if isinstance(value, str) else None
    require(match is not None, f"invalid {label}")
    date, time, fraction = match.groups()
    try:
        interval = dt.datetime.fromisoformat(f"{date}T{time}") - dt.datetime(1970, 1, 1)
    except ValueError as error:
        raise InvalidEvidence(f"invalid calendar date in {label}") from error
    nanos = int(fraction[1:].ljust(9, "0")) if fraction else 0
    return (interval.days * 86400 + interval.seconds) * NANOSECOND + nanos, f"{date}T{time}{fraction or ''}Z"


def boot_id(value, label):
    # The Wave 4 schema and plan define the UUID wire format and boot lineage.
    return token(value, label, BOOT_ID).lower()


def invalid_number(value):
    raise UnsafeInput(f"non-finite JSON number {value!r}")


def finite_float(value):
    number = float(value)
    return number if math.isfinite(number) else invalid_number(value)


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise UnsafeInput("duplicate JSON object key")
        result[key] = value
    return result


def read_json(contents):
    value = json.loads(contents.decode("utf-8"), object_pairs_hook=unique_keys,
                       parse_constant=invalid_number, parse_float=finite_float)
    if type(value) is not dict:
        raise UnsafeInput("JSON input must be an object")
    return value


def json_bytes(value):
    return (json.dumps(value, indent=2, sort_keys=True, allow_nan=False) + "\n").encode("utf-8")


def artifact_path(value):
    if not isinstance(value, str) or len(value) > 512 or not ARTIFACT_PATH.fullmatch(value):
        raise UnsafeInput("artifact path must be a canonical relative path")
    return value


def proof_reference(record):
    fields(record, "proof", ("path", "sha256"))
    path = artifact_path(record["path"])
    if path.split("/", 1)[0].casefold() in (MANIFEST, "campaign.json", "checks.json", "receipts"):
        raise UnsafeInput(f"reserved proof path {path!r}")
    return path, token(record["sha256"], "proof SHA-256", SHA256)


def argument_path(path):
    # The caller selects the parent (which may be /tmp on macOS). The leaf
    # and all input entries beneath it are checked without following links.
    path = Path(path)
    if path.name in ("", ".", ".."):
        raise UnsafeInput("path must end with a file or directory name")
    return path.parent.resolve(strict=True) / path.name


@contextmanager
def open_artifact(root, path):
    """Open a single quiescent regular file relative to a pinned directory."""
    parts = artifact_path(path).split("/")
    directory_flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
    with ExitStack() as stack:
        parent = os.open(root, directory_flags)
        stack.callback(os.close, parent)
        device = os.fstat(parent).st_dev
        for component in parts[:-1]:
            parent = os.open(component, directory_flags, dir_fd=parent)
            stack.callback(os.close, parent)
            if os.fstat(parent).st_dev != device:
                raise UnsafeInput(f"artifact path crosses a filesystem at {path!r}")
        name = parts[-1]
        info = os.stat(name, dir_fd=parent, follow_symlinks=False)
        if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_dev != device:
            raise UnsafeInput(f"artifact must be a regular file with one link on the input filesystem: {path!r}")
        fd = os.open(name, os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW, dir_fd=parent)
        with os.fdopen(fd, "rb") as file:
            if file_stamp(os.fstat(fd)) != file_stamp(info):
                raise UnsafeInput(f"artifact changed while opening {path!r}")
            yield file
            if file_stamp(os.fstat(fd)) != file_stamp(info):
                raise UnsafeInput(f"artifact changed while reading {path!r}")


def file_stamp(info):
    return (info.st_dev, info.st_ino, info.st_mode, info.st_nlink, info.st_size, info.st_mtime_ns, info.st_ctime_ns)


class BundleFiles:
    """Write owner-only files and inventory the exact bytes written."""

    def __init__(self, root):
        self.root = root
        self.digests = {}
        self.spellings = {}

    def write(self, path, blocks, *, inventory=True):
        target = self.root
        parts = artifact_path(path).split("/")
        for index, part in enumerate(parts):
            target /= part
            prefix = "/".join(parts[:index + 1])
            if self.spellings.setdefault(prefix.lower(), prefix) != prefix:
                raise UnsafeInput(f"artifact path has a case alias: {path!r}")
            if index < len(parts) - 1:
                target.mkdir(mode=0o700, exist_ok=True)
        digest = hashlib.sha256()
        with os.fdopen(os.open(target, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "wb") as output:
            for block in blocks:
                output.write(block)
                digest.update(block)
            output.flush()
            os.fsync(output.fileno())
        if inventory:
            self.digests[path] = digest.hexdigest()

    def copy_proof(self, root, record, *, release=None, decision2=False, required=True):
        path, expected = proof_reference(record)
        if path in self.digests:
            raise UnsafeInput(f"proof files must be distinct: {path!r}")
        try:
            with open_artifact(root, path) as source:
                self.write(path, iter(lambda: source.read(1024 * 1024), b""))
        except FileNotFoundError as error:
            raise MissingEvidence(f"missing proof {path!r}") from error
        require(self.digests[path] != hashlib.sha256(b"").hexdigest(), f"empty proof {path!r}")
        require(self.digests[path] == expected, f"proof SHA-256 mismatch for {path!r}")
        if release is not None:
            with (self.root / path).open("rb") as source:
                check_release_artifact(source, release, path, lambda stream: read_json(stream.read()),
                                       decision2=decision2, required=required)
        return path

    def inventory(self):
        return [{"path": name, "sha256": value} for name, value in sorted(self.digests.items())]


def read_campaign(path):
    local = argument_path(path)
    with open_artifact(local.parent, local.name) as source:
        return read_json(source.read())


def release_gate(record, expected_release):
    fields(record, "release")
    dev = is_commit_release(expected_release)
    if "tag" in record and record["tag"] != expected_release.get("tag"):
        raise UnsafeInput("unexpected release tag in campaign sheet")
    approval = "ownerBuildRef" if dev else "ownerReleaseCutRef"
    extra_fields = ("sourceCommit", "cameraAgentImageDigest", "checksumsSha256", "checksumsVerified",
                    "provenanceVerified", approval, "verificationEvidence")
    for key, expected in expected_release.items():
        if key in record:
            require(record[key] == expected, f"unexpected release {key}")
    for key, pattern in (("sourceCommit", COMMIT), ("cameraAgentImageDigest", IMAGE_DIGEST), ("checksumsSha256", SHA256)):
        if key in record:
            token(record[key], key, pattern)
    if approval in record:
        text(record[approval], approval)
    if "verificationEvidence" in record:
        proof_reference(record["verificationEvidence"])
    for key in ("checksumsVerified", "provenanceVerified"):
        if key in record:
            require(type(record[key]) is bool, f"{key} must be a boolean")
    fields(record, "release", (*expected_release, *extra_fields))
    if not record["checksumsVerified"]:
        raise MissingEvidence("checksumsVerified is pending")
    if dev:
        require(record["provenanceVerified"] is False, "development evidence cannot claim release provenance")
    elif not record["provenanceVerified"]:
        raise MissingEvidence("provenanceVerified is pending")
    return record


def authorization_gate(record):
    fields(record, "powerLoss")
    for key, expected in TARGET.items():
        if key in record:
            require(type(record[key]) is type(expected) and record[key] == expected, f"unexpected powerLoss {key}")
    for key in AUTHORIZATION_FIELDS:
        if key in record:
            text(record[key], key)
    if "cutMethod" in record:
        require(record["cutMethod"] in CUT_METHODS, "cutMethod must be an approved physical method")
    for key in ("authorizedFromUtc", "authorizedUntilUtc"):
        if key in record:
            utc(record[key], key)
    if "recoveryLimitSeconds" in record:
        positive(record["recoveryLimitSeconds"], "recoveryLimitSeconds")
    fields(record, "powerLoss", (*AUTHORIZATION_FIELDS, *TARGET, "authorizedFromUtc",
                                "authorizedUntilUtc", "recoveryLimitSeconds"))
    start, start_utc = utc(record["authorizedFromUtc"])
    end, end_utc = utc(record["authorizedUntilUtc"])
    require(start < end, "invalid power-cut authorization interval")
    return {**record, "authorizedFromUtc": start_utc, "authorizedUntilUtc": end_utc}


def campaign_header(sheet, assessment, expected_release, *, mode=None):
    fields(sheet, "campaign", ("executionMode", "recordedAt"), optional=("release", "powerLoss"))
    if sheet["executionMode"] not in ("live", SYNTHETIC) or mode and sheet["executionMode"] != mode:
        raise UnsafeInput("campaign executionMode does not match the requested mode")
    recorded_at = utc(sheet["recordedAt"], "recordedAt")[1]
    release = authorization = None
    with assessment.check("Decision 1"):
        authorization = authorization_gate(sheet.get("powerLoss", {}))
    with assessment.check("Decision 2"):
        release = release_gate(sheet.get("release", {}), expected_release)
    return recorded_at, release, authorization


def index_records(rows, label, key):
    require(type(rows) is list, f"{label} must be an array")
    indexed = {}
    for row in rows:
        identity = key(row)
        require(identity not in indexed, f"duplicate identity in {label}")
        indexed[identity] = row
    return indexed


def group_identity(row):
    fields(row, "group identity")
    return tuple(token(row.get(key), key, SAFE_ID) for key in ("groupId", "revisionId"))


def admission_identity(row):
    fields(row, "admission identity")
    return token(row.get("id"), "admission id", SAFE_ID)


def witness_counts(window, witness, verified, cut, checkpoint):
    fields(witness, "witness", ("independent", "gapFree", "unwitnessedTail", "checkpoint",
                                "admissions", "publications"))
    require(witness["gapFree"] is True, "off-device witness has a gap")
    require(type(witness["unwitnessedTail"]) is bool, "unwitnessedTail must be a boolean")
    admissions = index_records(witness["admissions"], "witnessed admissions", admission_identity)
    publications = index_records(witness["publications"], "witnessed publications", group_identity)
    require(admissions and publications, "both admissions and publications must be witnessed")
    for row in admissions.values():
        require(utc(row.get("committedUtc"), "admission commit")[0] <= cut, "witnessed admission followed the cut")
    publication_times = {
        identity: utc(row.get("observedUtc"), "publication observation")[0]
        for identity, row in publications.items()
    }
    require(all(observed <= cut for observed in publication_times.values()), "witnessed publication followed the cut")

    latest = fields(witness["checkpoint"], "latest checkpoint", ("boundaries", "acquisitionAttempts", "inFlight",
                                                                 "publications"))
    in_flight = index_records(latest["inFlight"], "checkpoint groups", group_identity)
    observed = {"admission"} if count(latest["acquisitionAttempts"], "acquisitionAttempts") else set()
    for identity, row in in_flight.items():
        require(row.get("boundary") in POWER_LOSS_WINDOWS[1:], "invalid in-flight boundary")
        require(text(row.get("state"), "in-flight state") not in ("visible", "abandoned"),
                "checkpoint included an already visible or abandoned group")
        require(identity not in publication_times or publication_times[identity] >= checkpoint,
                "checkpoint included a group already witnessed as visible")
        observed.add(row["boundary"])
    boundaries = latest["boundaries"]
    require(type(boundaries) is list and all(boundary in POWER_LOSS_WINDOWS for boundary in boundaries)
            and len(boundaries) == len(observed) and set(boundaries) == observed and window in observed,
            "latest checkpoint does not substantiate the requested boundary")
    seen = count(latest["publications"], "checkpoint publications")
    require(seen > 0 and sum(value < checkpoint for value in publication_times.values()) <= seen
            <= sum(value <= checkpoint for value in publication_times.values()),
            "checkpoint publication count disagrees with witness")

    settled_admissions = index_records(verified["admissions"], "verified admissions",
                                       lambda value: token(value, "verified admission id", SAFE_ID))
    settled_publications = index_records(verified["publications"], "verified publications", group_identity)
    require(admissions.keys() == settled_admissions.keys() and publications.keys() == settled_publications.keys(),
            "verified identities differ from the acknowledged witness set")
    interrupted = index_records(verified["interrupted"], "interrupted groups", group_identity)
    reconciled = index_records(verified["reconciled"], "reconciled groups", group_identity)
    require(not interrupted.keys() & publications.keys(), "an interrupted group is in the witnessed publication set")
    require(interrupted.keys() == reconciled.keys() and in_flight.keys() - publications.keys() <= interrupted.keys(),
            "interrupted groups do not match the reconciliation and checkpoint")
    dispositions = [row.get("disposition") for row in reconciled.values()]
    require(all(value in ("visible-complete", "hidden") for value in dispositions),
            "interrupted group was neither verified visible complete nor hidden")
    for identity, row in in_flight.items():
        if row["state"] == "recorded" and identity in reconciled:
            require(reconciled[identity]["disposition"] == "visible-complete",
                    "recorded in-flight group must reconcile as visible-complete")
    return {
        "witnessedAdmissions": len(admissions), "verifiedAdmissions": len(settled_admissions),
        "witnessedPublications": len(publications), "verifiedPublications": len(settled_publications),
        "interruptedGroups": len(interrupted), "visibleCompleteGroups": dispositions.count("visible-complete"),
        "hiddenGroups": dispositions.count("hidden"),
    }


def preserved_identity(verified, release):
    identity_fields = ("runRootRef", "containersRef", "journalRef", "checksumsSha256", "cameraAgentImageId",
                       "cameraAgentImageDigest", "stockSiloIndexDigest", "osync")
    dev = release and is_commit_release(release)
    required_identity = (*identity_fields, "sourceCommit") if dev else identity_fields
    before = fields(verified["identityBefore"], "pre-cut identity", required_identity)
    after = fields(verified["identityAfter"], "post-cut identity", required_identity)
    require(before == after, "run root, containers, journal or runtime identity changed")
    for key in ("runRootRef", "containersRef", "journalRef"):
        text(before[key], key)
    token(before["checksumsSha256"], "runtime checksums SHA-256", SHA256)
    token(before["cameraAgentImageId"], "installed image ID", IMAGE_DIGEST)
    token(before["cameraAgentImageDigest"], "release image digest", IMAGE_DIGEST)
    require(before["stockSiloIndexDigest"] == PIN and before["osync"] == "on",
            "stock Silo pin or MINIO_FS_OSYNC differs")
    if release:
        expected = COMMIT_IDENTITY_FIELDS if dev else ("checksumsSha256", "cameraAgentImageDigest")
        require(all(before[key] == release[key] for key in expected),
                "runtime identity differs from the approved release")
    return before["runRootRef"]


def verify_window(window, row, release, authorization, mode, *, expected_release=None):
    fields(row, "window receipt", ("windowId", "executionMode", "cutUtc", "checkpointUtc",
                                   "recoveryCompletedUtc", "elapsedFromCutSeconds", "bootIdBefore", "bootIdAfter",
                                   "equipment", "witness", "verification", "proof"),
           optional=("releaseTag", *COMMIT_IDENTITY_FIELDS))
    require(row["windowId"] == window and row["executionMode"] == mode, "window or execution mode does not match")
    claims_release = release or expected_release
    if claims_release:
        check_release_claims(row, claims_release, window, required=release is not None)
    cut, cut_utc = utc(row["cutUtc"], "cutUtc")
    checkpoint, checkpoint_utc = utc(row["checkpointUtc"], "checkpointUtc")
    recovered, _ = utc(row["recoveryCompletedUtc"], "recoveryCompletedUtc")
    require(0 <= cut - checkpoint <= 2 * NANOSECOND, "latest checkpoint must be within two seconds before the cut")
    elapsed = positive(row["elapsedFromCutSeconds"], "elapsedFromCutSeconds")
    require(recovered == cut + math.ceil(Fraction(str(elapsed)) * NANOSECOND),
            "recoveryCompletedUtc disagrees with elapsedFromCutSeconds")
    before = boot_id(row["bootIdBefore"], "bootIdBefore")
    after = boot_id(row["bootIdAfter"], "bootIdAfter")
    require(before != after, "bootIdAfter must differ from bootIdBefore")

    equipment = fields(row["equipment"], "equipment", (*AUTHORIZATION_FIELDS, "cutUtc", "physicalCutWitnessed"))
    live = mode == "live"
    require(equipment["physicalCutWitnessed"] is live, "physical cut lacks independent equipment observation")
    require(utc(equipment["cutUtc"], "equipment cutUtc")[0] == cut, "equipment cut time differs from cutUtc")
    for key in AUTHORIZATION_FIELDS:
        text(equipment[key], f"equipment {key}")
    require(equipment["cutMethod"] in CUT_METHODS, "equipment cutMethod must be an approved physical method")
    if authorization:
        require(all(equipment[key] == authorization[key] for key in AUTHORIZATION_FIELDS),
                "equipment observation does not match the approved device, operator, or method")
        require(utc(authorization["authorizedFromUtc"])[0] <= cut <= utc(authorization["authorizedUntilUtc"])[0],
                "cut is outside the authorized UTC interval")
        require(elapsed <= authorization["recoveryLimitSeconds"], "recovery exceeded the approved time limit")

    witness = fields(row["witness"], "witness")
    require(witness.get("independent") is live, "witness must be independent of the tested power domain")
    verified = fields(row["verification"], "verification", (
        "identityBefore", "identityAfter", "admissions", "publications", "interrupted", "reconciled",
        "qualifierCommit", "qualifierReviewRef", "exactIdentitiesVerified", "catalogConsistent", "newCaptureCommitted",
        "verifiedBytes", "verificationSeconds", "verificationMbps", "recoveryWorkspaceBytes", *ZERO_COUNTS,
    ))
    token(verified["qualifierCommit"], "qualifier commit", COMMIT)
    text(verified["qualifierReviewRef"], "qualifier review reference")
    run_root = preserved_identity(verified, release)
    for key in ("exactIdentitiesVerified", "catalogConsistent", "newCaptureCommitted"):
        require(verified[key] is True, f"{key} must be verified")
    for key in ZERO_COUNTS:
        require(count(verified[key], key) == 0, f"{key} must be zero")
    count(verified["recoveryWorkspaceBytes"], "recoveryWorkspaceBytes")
    require(count(verified["verifiedBytes"], "verifiedBytes") > 0, "verifiedBytes must be positive")
    verification_seconds = positive(verified["verificationSeconds"], "verificationSeconds")
    require(verification_seconds <= min(1800, elapsed), "verification time exceeds elapsed time or 1800 seconds")
    positive(verified["verificationMbps"], "verificationMbps")
    counts = witness_counts(window, witness, verified, cut, checkpoint)
    result = {
        "cutUtc": cut_utc, "checkpointUtc": checkpoint_utc, "bootIdBefore": before, "bootIdAfter": after,
        "elapsedFromCutSeconds": elapsed, "physicalCutWitnessed": live, **counts,
        **{key: verified[key] for key in (*ZERO_COUNTS, "verifiedBytes", "verificationSeconds", "verificationMbps")},
    }
    return VerifiedWindow(cut, recovered, run_root, result)


def verify_sequence(windows, recorded_at):
    observed_boots = set()
    run_roots = set()
    previous_after = latest_completion = None
    for name, window in sorted(windows.items(), key=lambda item: item[1].cut):
        require(latest_completion is None or window.cut >= latest_completion,
                f"{name} cut precedes the previous window's recovery completion")
        before, after = window.result["bootIdBefore"], window.result["bootIdAfter"]
        require(before == previous_after or before not in observed_boots, f"{name} reuses a retired pre-cut boot ID")
        require(after not in observed_boots, f"{name} reuses a previously observed post-cut boot ID")
        require(window.run_root not in run_roots, f"{name} reused a run root")
        run_roots.add(window.run_root)
        observed_boots.update((before, after))
        previous_after, latest_completion = after, window.recovered
    require(latest_completion is None or utc(recorded_at)[0] >= latest_completion,
            "recordedAt precedes the last window's recovery completion")


def make_manifest(mode, verdict, recorded_at, release, results, note, files):
    if mode == SYNTHETIC and verdict == "pass":
        raise InvalidEvidence("synthetic-example cannot pass")
    track = {"verdict": verdict, "note": note, "results": results}
    return {"schemaVersion": 1, "executionMode": mode, "verdict": verdict, "recordedAt": recorded_at,
            "release": release, "tracks": {"powerLoss": track}, "artifacts": files.inventory()}


def collect(sheet, source, files, mode, expected_release):
    assessment = Assessment()
    recorded_at, release, authorization = campaign_header(sheet, assessment, expected_release, mode=mode)
    binding = commit_identity(release) if release and is_commit_release(release) else {}
    published_release = {**expected_release, **binding}
    live = mode == "live"
    proof_release = (release or expected_release) if live else None
    if release:
        with assessment.check("Decision 2 release proof"):
            identity = {**release, "verificationEvidence": release["verificationEvidence"]["path"]}
            proof = files.copy_proof(source, release["verificationEvidence"],
                                     release=identity if live else None, decision2=True)
            if live:
                published_release = {**release, "verificationEvidence": proof}

    windows = {}
    for window in POWER_LOSS_WINDOWS:
        path = f"receipts/{window}.json"
        try:
            with open_artifact(source, path) as file:
                contents = file.read()
        except FileNotFoundError:
            assessment.blocked.append(f"{window}: missing window receipt")
            continue
        row = read_json(contents)
        if live and row.get("executionMode") == SYNTHETIC:
            raise UnsafeInput("synthetic-example receipt cannot be packaged as live")
        files.write(path, (contents,))
        with assessment.check(window):
            proofs = fields(row.get("proof", {}), "window proof", PROOF_ROLES)
            for role in PROOF_ROLES:
                with assessment.check(f"{window} {role} proof"):
                    files.copy_proof(source, proofs[role], release=proof_release, required=release is not None)
        with assessment.check(window):
            windows[window] = verify_window(window, row, release, authorization, mode,
                                            expected_release=expected_release if live else None)

    with assessment.check("Campaign sequence"):
        verify_sequence(windows, recorded_at)
    checks = {**binding, "executionMode": mode, "failed": assessment.failed, "blocked": assessment.blocked,
              "validatedWindows": list(windows), "baseline": BASELINE}
    files.write("checks.json", (json_bytes(checks),))
    results = {"evidence": sorted(files.digests)}
    if assessment.failed or (mode == SYNTHETIC and assessment.blocked):
        verdict, note = "fail", " ".join(assessment.failed + assessment.blocked)
    elif assessment.blocked or mode == SYNTHETIC:
        verdict = "blocked"
        notes = BUILD_DECISION_NOTES if is_commit_release(expected_release) else DECISION_NOTES
        note = " ".join(notes if mode == SYNTHETIC else assessment.blocked)
    else:
        verdict, note = "pass", BASELINE_NOTE
        results.update(authorization)
        results["faultWindows"] = {name: {"verdict": "pass", **window.result} for name, window in windows.items()}
    return make_manifest(mode, verdict, recorded_at, published_release, results, note, files)


def write_bundle(output, build):
    """Build privately, then install the completed directory at a fresh path."""
    output = argument_path(output) if output is not None else None
    parent = output.parent if output is not None else None
    if output is not None and os.path.lexists(output):
        raise UnsafeInput("output must be a fresh directory")
    stage = Path(tempfile.mkdtemp(prefix=".wave4-", dir=parent))
    try:
        files = BundleFiles(stage)
        manifest = build(files)
        files.write(MANIFEST, (json_bytes(manifest),), inventory=False)
        if output is not None:
            for directory, _, _ in os.walk(stage, topdown=False):
                sync_directory(directory)
            # Reserve without overwriting, even if two publishers race.
            output.mkdir(mode=0o700)
            try:
                stage.rename(output)
            except BaseException:
                if stage.exists():
                    output.rmdir()
                raise
            sync_directory(parent)
        return manifest
    finally:
        if stage.exists():
            shutil.rmtree(stage)


def dry_run(sheet_path=None, output=None, *, release_tag=BASELINE_TAG):
    """Publish deterministic planning evidence and report invalid sheet fields."""
    expected_release = {**release_selector_fields(release_tag), **RELEASE_CONTRACT}
    sheet = read_campaign(sheet_path) if sheet_path is not None else {
        "executionMode": SYNTHETIC, "recordedAt": "2026-12-01T00:00:00Z", "release": expected_release,
    }
    assessment = Assessment()
    recorded_at, _, _ = campaign_header(sheet, assessment, expected_release)
    notes = BUILD_DECISION_NOTES if is_commit_release(expected_release) else DECISION_NOTES
    report = {"executionMode": SYNTHETIC, "decisionGates": list(notes), "invalid": assessment.failed,
              "missing": assessment.blocked, "windowIds": list(POWER_LOSS_WINDOWS)}

    def build(files):
        files.write("checks.json", (json_bytes(report),))
        return make_manifest(SYNTHETIC, "blocked", recorded_at, expected_release, {"evidence": ["checks.json"]},
                             " ".join(notes), files)

    return write_bundle(output, build), bool(assessment.failed)


def package(sheet_path, receipts, output, *, release_tag=BASELINE_TAG):
    """Publish live evidence from an operator's sanitized local inputs."""
    expected_release = {**release_selector_fields(release_tag), **RELEASE_CONTRACT}
    source = argument_path(receipts)
    source_info = source.lstat()
    if not stat.S_ISDIR(source_info.st_mode):
        raise UnsafeInput("--receipts must be a real directory")
    output = argument_path(output)
    # Resolved parents can still use different spellings on a case-insensitive filesystem.
    if output.is_relative_to(source) or any(
        os.path.samestat(source_info, ancestor.stat()) for ancestor in output.parents
    ):
        raise UnsafeInput("output must be outside the receipts directory")
    sheet = read_campaign(sheet_path)
    return write_bundle(output, lambda files: collect(sheet, source, files, "live", expected_release))


def rehearsal_inputs(release_tag=BASELINE_TAG):
    """Generate only synthetic observations with deterministic times and digests."""
    selection = release_selector_fields(release_tag)
    dev = is_commit_release(selection)
    approval = "ownerBuildRef" if dev else "ownerReleaseCutRef"
    artifacts = {}
    binding = {**selection, "cameraAgentImageDigest": "sha256:" + "b" * 64,
               "checksumsSha256": "c" * 64, "stockSiloIndexDigest": PIN} if dev else {}

    def proof(path, label):
        data = json_bytes({**binding, "executionMode": SYNTHETIC, "observation": label})
        artifacts[path] = data
        return {"path": path, "sha256": hashlib.sha256(data).hexdigest()}

    auth = {"ownerAuthorizationRef": "example-target-decision", "deviceId": "example-nvme",
            "cutMethod": "pdu-relay-cut", "cutMethodDetail": "Simulated actuator observation",
            "physicalOperator": "example-operator"}
    sheet = {
        "executionMode": SYNTHETIC, "recordedAt": "2026-12-01T00:05:00Z",
        "powerLoss": {**auth, **TARGET, "authorizedFromUtc": "2026-12-01T00:00:00Z",
                      "authorizedUntilUtc": "2026-12-01T00:05:00Z", "recoveryLimitSeconds": 30},
        "release": {"sourceCommit": "a" * 40, **selection, **RELEASE_CONTRACT,
                    "cameraAgentImageDigest": "sha256:" + "b" * 64,
                    "checksumsSha256": "c" * 64, "checksumsVerified": True, "provenanceVerified": not dev,
                    approval: "example-build-decision" if dev else "example-release-decision",
                    "verificationEvidence": proof("proof/release.json", "simulated release verification")},
    }
    receipts = {}
    for minute, window in enumerate(POWER_LOSS_WINDOWS, 1):
        prefix = f"2026-12-01T00:{minute:02d}:"
        cut = prefix + "05.000000001Z"
        checkpoint = prefix + "04.000000001Z"
        identity = {
            "runRootRef": f"example-root-{window}", "containersRef": f"example-containers-{window}",
            "journalRef": f"example-journal-{window}", "checksumsSha256": sheet["release"]["checksumsSha256"],
            "cameraAgentImageId": "sha256:" + "d" * 64, "cameraAgentImageDigest": sheet["release"]["cameraAgentImageDigest"],
            "stockSiloIndexDigest": PIN, "osync": "on",
        }
        if dev:
            identity["sourceCommit"] = release_tag
        acknowledged = {"groupId": f"{window}-ack", "revisionId": "raw-1"}
        visible = {"groupId": f"{window}-complete", "revisionId": "raw-1"}
        hidden = {"groupId": f"{window}-hidden", "revisionId": "raw-1"}
        boundary = "staging" if window == "admission" else window
        receipts[window] = {
            "executionMode": SYNTHETIC, "windowId": window,
            **(commit_identity(sheet["release"]) if dev else {"releaseTag": release_tag}),
            "cutUtc": cut, "checkpointUtc": checkpoint,
            "recoveryCompletedUtc": prefix + "15.000000002Z", "elapsedFromCutSeconds": 10.000000001,
            "bootIdBefore": f"00000000-0000-4000-8000-{minute:012x}",
            "bootIdAfter": f"00000000-0000-4000-8000-{minute + 1:012x}",
            "equipment": {**auth, "cutUtc": cut, "physicalCutWitnessed": False},
            "witness": {
                "independent": False, "gapFree": True, "unwitnessedTail": False,
                "checkpoint": {"boundaries": ["admission", boundary] if window == "admission" else [boundary],
                               "acquisitionAttempts": int(window == "admission"), "publications": 1,
                               "inFlight": [{**visible, "state": "staged", "boundary": boundary}]},
                "admissions": [{"id": f"{window}-capture", "committedUtc": prefix + "01Z"}],
                "publications": [{**acknowledged, "observedUtc": prefix + "02Z"}],
            },
            "verification": {
                "identityBefore": identity, "identityAfter": identity.copy(), "admissions": [f"{window}-capture"],
                "publications": [acknowledged], "interrupted": [visible, hidden],
                "reconciled": [{**visible, "disposition": "visible-complete"}, {**hidden, "disposition": "hidden"}],
                "qualifierCommit": "e" * 40, "qualifierReviewRef": "example-reviewed-cut-window-checks",
                "exactIdentitiesVerified": True, "catalogConsistent": True, "newCaptureCommitted": True,
                "verifiedBytes": 1_000_000, "verificationSeconds": 4, "verificationMbps": 2,
                "recoveryWorkspaceBytes": 2_000_000, **dict.fromkeys(ZERO_COUNTS, 0),
            },
            "proof": {role: proof(f"proof/{window}/{role}.json", f"simulated {window} {role}") for role in PROOF_ROLES},
        }
    return sheet, receipts, artifacts


def simulate(output=None, *, release_tag=BASELINE_TAG):
    sheet, receipts, artifacts = rehearsal_inputs(release_tag)
    expected_release = {**release_selector_fields(release_tag), **RELEASE_CONTRACT}
    with tempfile.TemporaryDirectory(prefix=".wave4-input-") as directory:
        source = Path(directory)
        for path, contents in artifacts.items():
            file = source / path
            file.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
            file.write_bytes(contents)
        (source / "receipts").mkdir(mode=0o700)
        for name, receipt in receipts.items():
            (source / "receipts" / f"{name}.json").write_bytes(json_bytes(receipt))

        def build(files):
            files.write("campaign.json", (json_bytes(sheet),))
            return collect(sheet, source, files, SYNTHETIC, expected_release)

        return write_bundle(output, build)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter,
                                     allow_abbrev=False,
                                     epilog="Exit 0 for live pass or a valid rehearsal/plan, 1 for failed evidence, "
                                            "2 for invalid input, and 3 for a blocked live bundle.")
    modes = parser.add_mutually_exclusive_group(required=True)
    modes.add_argument("--dry-run", action="store_true", help="validate a planning sheet with both decisions held")
    modes.add_argument("--simulate", action="store_true", help="run the built-in synthetic four-window rehearsal")
    modes.add_argument("--package", action="store_true", help="package already collected live window receipts")
    add_release_arguments(parser, default_help=f"default: {BASELINE_TAG}")
    parser.add_argument("--sheet", type=Path, help="campaign JSON (optional for --dry-run)")
    parser.add_argument("--receipts", type=Path, help="root of frozen sanitized receipts and proof files")
    parser.add_argument("--output", type=Path, help="new bundle directory (synthetic modes print the manifest without it)")
    args = parser.parse_args(argv)
    if args.package and not all((args.sheet, args.receipts, args.output)):
        parser.error("--package requires --sheet, --receipts and --output")
    if (args.simulate and args.sheet) or (args.receipts and not args.package):
        parser.error("--sheet is for --package or --dry-run, and --receipts is for --package")
    invalid_plan = False
    try:
        release_tag = select_release(args)
        if args.package:
            manifest = package(args.sheet, args.receipts, args.output, release_tag=release_tag)
        elif args.simulate:
            manifest = simulate(args.output, release_tag=release_tag)
        else:
            manifest, invalid_plan = dry_run(args.sheet, args.output, release_tag=release_tag)
    except (OSError, ValueError, RecursionError) as error:
        print(f"Cannot package Wave 4 evidence: {error}", file=sys.stderr)
        return 2
    sys.stdout.write(json_bytes(manifest).decode("utf-8"))
    if invalid_plan:
        return 2
    if manifest["verdict"] == "fail":
        return 1
    return 3 if args.package and manifest["verdict"] == "blocked" else 0


if __name__ == "__main__":
    raise SystemExit(main())
