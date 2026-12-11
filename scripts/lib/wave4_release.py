"""Release selection and evidence identity shared by the Wave 4 tools."""

import hashlib
import json
import math
import re

from cameraagent_silo_runtime import CHILDREN, PIN


RELEASE_SERIES = "0.10.0"
BASELINE_TAG = f"v{RELEASE_SERIES}-beta.1"
WAVE4_TAG = re.compile(rf"v{re.escape(RELEASE_SERIES)}-beta\.[1-9][0-9]*")
COMMIT = re.compile(r"[0-9a-f]{40}")
SHA256 = re.compile(r"[0-9a-f]{64}")
IMAGE_DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
DEV_PROVENANCE = "development-commit"
STATE_CONTRACT = "cameraagent-silo-state-v1"
_PRERELEASE_IDENTIFIER = r"(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)"
DEV_VERSION = re.compile(rf"{re.escape(RELEASE_SERIES)}-dev(?:\.{_PRERELEASE_IDENTIFIER})*")
ASSET_NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,200}")
COMMIT_IDENTITY_FIELDS = ("sourceCommit", "checksumsSha256", "cameraAgentImageDigest", "stockSiloIndexDigest")
RELEASE_PROOF_FIELDS = ("tag", "sourceCommit", "checksumsSha256", "cameraAgentImageDigest", "stockSiloIndexDigest",
                        "stateContract", "ownerReleaseCutRef")


def add_release_arguments(parser, *, default_help, legacy=False, release_option="--release"):
    parser.add_argument(release_option, dest="release_selection", action="append", metavar="VERSION-TAG-OR-SHA",
                        help=f"Wave 4 release or pinned development/v1 commit ({default_help})")
    parser.add_argument("--commit", action="append", metavar="SHA",
                        help="exact 40-character lowercase development/v1 commit SHA")
    parser.add_argument("--release-tag", *(("--tag",) if legacy else ()), action="append", metavar="TAG",
                        help="Wave 4 tag, including its leading v")
    parser.add_argument("--release-version", *(("--version",) if legacy else ()), action="append", metavar="VERSION",
                        help="Wave 4 version, without its leading v")


def is_commit(value):
    return isinstance(value, str) and COMMIT.fullmatch(value) is not None


def select_release(args, *, default=BASELINE_TAG, version_pattern=None):
    selections = []
    for option, tags in (
        ("--release", [value if is_commit(value) else f"v{value.removeprefix('v')}"
                       for value in args.release_selection or ()]),
        ("--commit", args.commit or ()),
        ("--release-tag", args.release_tag or ()),
        ("--release-version", [f"v{value}" for value in args.release_version or ()]),
    ):
        for tag in tags:
            if option == "--commit":
                if not is_commit(tag):
                    raise ValueError("--commit must be a 40-character lowercase hex commit SHA")
            elif not ((option == "--release" and is_commit(tag)) or WAVE4_TAG.fullmatch(tag) or
                      (version_pattern and tag.startswith("v") and version_pattern.fullmatch(tag[1:]))):
                expected = f"a Wave 4 release of the form v{RELEASE_SERIES}-beta.N"
                if version_pattern:
                    expected = "a version of the form X.Y.Z, X.Y.Z-beta.N or X.Y.Z-rc.N"
                    if option == "--release-tag":
                        expected += " with a leading v"
                raise ValueError(f"invalid release selector: {option} must select {expected}"
                                 + (" or a 40-character lowercase hex commit SHA" if option == "--release" else ""))
            selections.append(tag)
    if selections and any(tag != selections[0] for tag in selections[1:]):
        raise ValueError("release selectors must identify the same Wave 4 release")
    return selections[0] if selections else default


def release_selector_fields(selection):
    if is_commit(selection):
        return {"sourceCommit": selection}
    if isinstance(selection, str) and WAVE4_TAG.fullmatch(selection):
        return {"tag": selection}
    raise ValueError("invalid Wave 4 release selector")


def is_commit_release(release):
    return ("tag" not in release and "ownerReleaseCutRef" not in release and
            release.get("provenanceVerified") is not True and is_commit(release.get("sourceCommit")))


def check_release_selection(release, selection):
    if selection is not None:
        key, expected = next(iter(release_selector_fields(selection).items()))
        if release.get(key) != expected or (key == "sourceCommit" and not is_commit_release(release)):
            raise ValueError("evidence does not match the selected Wave 4 release")


def commit_identity(release):
    identity = {}
    for key, pattern in zip(COMMIT_IDENTITY_FIELDS, (COMMIT, SHA256, IMAGE_DIGEST, IMAGE_DIGEST)):
        value = release.get(key)
        if not isinstance(value, str) or not pattern.fullmatch(value):
            raise ValueError(f"pinned development evidence requires a valid {key}")
        identity[key] = value
    return identity


def check_commit_binding(release, tracks):
    """Return whether development artifacts must carry the full bundle identity."""
    required = is_commit_release(release) and (
        bool({"checksumsSha256", "cameraAgentImageDigest"} & release.keys()) or
        any(track["verdict"] == "pass" for track in tracks.values())
    )
    if required:
        commit_identity(release)
    return required


def read_json_object(content, label):
    def unique_object(pairs):
        result = dict(pairs)
        if len(result) != len(pairs):
            raise ValueError("duplicate JSON keys")
        return result

    def finite_number(value):
        number = float(value)
        if not math.isfinite(number):
            raise ValueError("non-finite number")
        return number

    try:
        record = json.loads(content.decode("utf-8"), object_pairs_hook=unique_object,
                            parse_constant=finite_number, parse_float=finite_number)
    except (ValueError, RecursionError) as error:
        raise ValueError(f"{label} must be strict UTF-8 JSON: {error}") from error
    if not isinstance(record, dict):
        raise ValueError(f"{label} must be a JSON object")
    return record


def check_asset_checksums(assets, expected, label):
    """Bind the asset map to the canonical SHA256SUMS written by release:assets."""
    if (not isinstance(assets, dict) or "release.json" not in assets or
            any(not ASSET_NAME.fullmatch(name) or name == "SHA256SUMS" or
                not isinstance(digest, str) or not SHA256.fullmatch(digest) for name, digest in assets.items())):
        raise ValueError(f"{label}: invalid asset checksum inventory")
    sums = "".join(f"{digest}  {name}\n" for name, digest in sorted(assets.items()))
    if hashlib.sha256(sums.encode("ascii")).hexdigest() != expected:
        raise ValueError(f"{label}: asset checksums do not match checksumsSha256")


def check_commit_manifest(manifest, commit):
    version = manifest.get("version")
    # The installer manifest carries a development version label for local assets.
    if not (type(manifest.get("schemaVersion")) is int and manifest["schemaVersion"] == 1 and
            manifest.get("commit") == commit and isinstance(version, str) and len(version) <= 128 and
            DEV_VERSION.fullmatch(version) and manifest.get("tag") == f"v{version}" and
            manifest.get("prerelease") is True):
        raise ValueError("expected a development asset manifest for the selected Wave 4 source commit")


def observed_installation(source, arch):
    installation = source.get("installation")
    if installation is None:
        return {}
    child, config = CHILDREN[arch]
    expected_silo = {"indexDigest": PIN, "manifestDigest": child, "configDigest": config, "osync": "on"}
    if (not isinstance(installation, dict) or installation.get("stateContract") != STATE_CONTRACT or
            installation.get("filesystem") != "ext4" or installation.get("silo") != expected_silo):
        raise ValueError("reported Silo runtime does not match the release platform and sync setting")
    if "siloReadOnlyRoot" in installation and installation["siloReadOnlyRoot"] is not True:
        raise ValueError("reported Silo root filesystem is not read-only")
    rid = "linux-x64" if arch == "amd64" else "linux-arm64"
    installer = installation.get("installerSha256")
    assets = source.get("assetsSha256", {})
    if (not isinstance(assets, dict) or not isinstance(installer, str) or not SHA256.fullmatch(installer) or
            assets.get("hvo-sky-install-" + rid) != installer):
        raise ValueError("reported installer differs from the release checksums")
    digests = tuple(installation.get(name) for name in ("cameraAgentManifestDigest", "cameraAgentConfigDigest"))
    if (not all(isinstance(value, str) and IMAGE_DIGEST.fullmatch(value) for value in digests) or
            installation.get("cameraAgentImageId") not in (*digests, source.get("imageIndexDigest"))):
        raise ValueError("reported CameraAgent image does not match the native release identity")
    result = {"filesystem": installation["filesystem"], "siloManifestDigest": child, "osync": expected_silo["osync"]}
    if "nvme" in installation:
        if type(installation["nvme"]) is not bool:
            raise ValueError("invalid NVMe observation")
        result["nvme"] = installation["nvme"]
    return result


def _check_fields(fields, record, label, *, required=()):
    if not isinstance(record, dict):
        raise ValueError(f"{label}: expected a release proof object")
    for field, expected in fields.items():
        if (field in record or field in required) and (record.get(field) != expected or
                (isinstance(expected, bool) and type(record.get(field)) is not bool)):
            raise ValueError(f"{label}: {field} does not match the bundle release")


def _check_commit_claims(record, release, label, *, required):
    if not isinstance(record, dict):
        raise ValueError(f"{label}: expected a development evidence object")
    if {"tag", "releaseTag", "releaseVersion"} & record.keys():
        raise ValueError(f"{label}: tag-based evidence cannot identify a development commit")
    identity = {key: release[key] for key in COMMIT_IDENTITY_FIELDS if key in release}
    fields = identity.keys() if required else ()
    if required:
        commit_identity(release)
    proof = record.get("releaseProof")
    if record.get("format") == "cameraagent-silo-qualification/1":
        source = record.get("source")
        native = {**identity, "commit": release["sourceCommit"], "githubProvenance": DEV_PROVENANCE}
        native["imageIndexDigest"] = native.pop("cameraAgentImageDigest", None)
        _check_fields(native, source, label, required=native)
        if not isinstance(source.get("version"), str) or not DEV_VERSION.fullmatch(source["version"]):
            raise ValueError(f"{label}: expected a development asset version")
        check_asset_checksums(source.get("assetsSha256"), source.get("checksumsSha256"), label)
        if record.get("mode") != "aggregate":
            arch = record.get("architecture")
            if not isinstance(arch, str) or arch not in CHILDREN or not observed_installation(source, arch):
                raise ValueError(f"{label}: pinned development report must record installed image identities")
        fields = ()
    if "releaseProof" in record:
        proof_fields = {
            "commit": release["sourceCommit"], "checksumsSha256": release.get("checksumsSha256"),
            "cameraAgentSha256": release.get("cameraAgentImageDigest", "").removeprefix("sha256:"),
            "siloSha256": release.get("stockSiloIndexDigest", "").removeprefix("sha256:"),
        }
        _check_fields(proof_fields, proof, label, required=proof_fields)
        if proof.keys() != proof_fields.keys():
            raise ValueError(f"{label}: unexpected fields in development release proof")
        fields = ()
    if "release" in record:
        nested = record["release"]
        if isinstance(nested, str):
            _check_fields({"release": release["sourceCommit"]}, record, label)
        else:
            _check_commit_claims(nested, release, label, required=required)
            fields = ()
    _check_fields({**identity, "provenanceVerified": False, "githubProvenance": DEV_PROVENANCE},
                  record, label, required=fields)
    if record.get("format") == 1 and "sheetSha256" in record and isinstance(record.get("observations"), dict):
        for observation in record["observations"].values():
            _check_commit_claims(observation, release, label, required=True)
    for stage in ("rehearsal", "site", "identityBefore", "identityAfter", "verification", "equipment", "witness"):
        if isinstance(record.get(stage), dict):
            _check_commit_claims(record[stage], release, label, required=False)


def check_release_claims(record, release, label, *, required=False):
    """Compare the release fields used by Wave 4 reports, sheets and driver observations."""
    if is_commit_release(release):
        _check_commit_claims(record, release, label, required=required)
        return
    if not isinstance(record, dict):
        return
    tag = release.get("tag")
    if not isinstance(tag, str) or not tag.startswith("v"):
        return  # The canonical release check diagnoses a malformed manifest.

    def check(fields, data, *, required=()):
        _check_fields(fields, data, label, required=required)

    if (record.get("githubProvenance") == DEV_PROVENANCE or "ownerBuildRef" in record or
            ("tag" not in record and "releaseTag" not in record and
             all(key in record for key in COMMIT_IDENTITY_FIELDS))):
        raise ValueError(f"{label}: development evidence cannot identify a beta release")

    identity = {key: release[key] for key in RELEASE_PROOF_FIELDS if key in release}
    check({key: identity[key] for key in COMMIT_IDENTITY_FIELDS if key in identity}, record)
    check({"releaseTag": tag, "releaseVersion": tag[1:]}, record)
    if "release" in record:
        nested = record["release"]
        if isinstance(nested, str):
            check({"release": tag[1:]}, record)
        else:
            check(identity, nested, required=("tag",))
    if "releaseProof" in record:
        proof = {"tag": tag}
        for field, key, prefix in (
            ("commit", "sourceCommit", ""),
            ("checksumsSha256", "checksumsSha256", ""),
            ("cameraAgentSha256", "cameraAgentImageDigest", "sha256:"),
            ("siloSha256", "stockSiloIndexDigest", "sha256:"),
        ):
            if isinstance(release.get(key), str):
                proof[field] = release[key].removeprefix(prefix)
        # The original beta.1 canary recorded the version beside a digest-only proof.
        check(proof, record["releaseProof"], required=() if tag == BASELINE_TAG else ("tag",))
    if record.get("format") == "cameraagent-silo-qualification/1":
        source = {"version": tag[1:], "githubProvenance": "verified"}
        for field, key in (("commit", "sourceCommit"), ("imageIndexDigest", "cameraAgentImageDigest"),
                           ("checksumsSha256", "checksumsSha256")):
            if key in release:
                source[field] = release[key]
        check(source, record.get("source"), required=source)
    for stage in ("rehearsal", "site"):
        if stage in record:
            check_release_claims(record[stage], release, label)
    if (record.get("format") == 1 and "sheetSha256" in record and
            isinstance(record.get("observations"), dict)):
        for observation in record["observations"].values():
            check_release_claims(observation, release, label)


def check_release_receipt(record, release, label):
    dev = is_commit_release(release)
    check_release_claims(record, release, label, required=dev)
    if dev:
        proof = record.get("release")
        if (record.get("verdict") != "pass" or record.get("checksumsVerified") is not True or
                record.get("attestationsVerified") is not False or record.get("attestations") or
                not isinstance(proof, dict) or proof.get("checksumsVerified") is not True or
                proof.get("provenanceVerified") is not False or
                any(not isinstance(proof.get(key), str) or not proof[key].strip() or proof[key] != release.get(key) for key in
                    ("stateContract", "ownerBuildRef", "verificationEvidence"))):
            raise ValueError(f"{label}: expected a passing local build verification receipt")
        check_asset_checksums(record.get("assetChecksums"), release["checksumsSha256"], label)
        return
    for field in RELEASE_PROOF_FIELDS:
        if field in record and field in release and record[field] != release[field]:
            raise ValueError(f"{label}: {field} does not match the bundle release {release.get('tag')}")
    for field in ("checksumsVerified", "provenanceVerified"):
        if release.get(field) is True and field in record and record[field] is not True:
            raise ValueError(f"{label}: Decision 2 requires {field}=true")
    if "attestationsVerified" in record or {"verdict", "release"} <= record.keys():
        proof = record.get("release")
        if (record.get("verdict") != "pass" or record.get("checksumsVerified") is not True or
                record.get("attestationsVerified") is not True or not isinstance(proof, dict) or
                proof.get("checksumsVerified") is not True or proof.get("provenanceVerified") is not True or
                any(field not in proof for field in RELEASE_PROOF_FIELDS)):
            raise ValueError(f"{label}: Decision 2 requires a passing release verification receipt")


def check_release_artifact(source, release, label, load_json, *, decision2=False, live=True, required=True):
    """Inspect JSON evidence while retaining support for manually reviewed proof files."""
    dev = is_commit_release(release)
    source.seek(0)
    if not dev:
        if not decision2 and not label.lower().endswith(".json"):
            return
        for block in iter(lambda: source.read(4096), b""):
            if prefix := block.lstrip():
                break
        else:
            return
        if not prefix.startswith(b"{"):
            return
        source.seek(0)
    try:
        record = load_json(source)
    except (OSError, ValueError, RecursionError) as error:
        raise ValueError(f"{label}: {error}") from error
    if dev and live and isinstance(record, dict):
        if record.get("executionMode") == "synthetic-example" or record.get("mode") in ("dry-run", "simulation"):
            raise ValueError(f"{label}: synthetic evidence cannot be used for live qualification")
        if (record.get("format") == 1 and "sheetSha256" in record and
                (record.get("mode") != "disposable-driver" or record.get("status") != "passed")):
            raise ValueError(f"{label}: live rehearsal requires a passing disposable driver summary")
    if decision2:
        check_release_receipt(record, release, label)
    else:
        check_release_claims(record, release, label, required=dev and required)
