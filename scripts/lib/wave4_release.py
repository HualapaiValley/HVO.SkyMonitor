"""Release selection and evidence identity shared by the Wave 4 tools."""

import re


RELEASE_SERIES = "0.10.0"
BASELINE_TAG = f"v{RELEASE_SERIES}-beta.1"
WAVE4_TAG = re.compile(rf"v{re.escape(RELEASE_SERIES)}-beta\.[1-9][0-9]*")
RELEASE_PROOF_FIELDS = ("tag", "sourceCommit", "checksumsSha256", "cameraAgentImageDigest", "stockSiloIndexDigest",
                        "stateContract", "ownerReleaseCutRef")


def add_release_arguments(parser, *, default_help, legacy=False):
    parser.add_argument("--release", action="append", metavar="VERSION-OR-TAG",
                        help=f"Wave 4 beta release ({default_help})")
    parser.add_argument("--release-tag", *(("--tag",) if legacy else ()), action="append", metavar="TAG",
                        help="Wave 4 tag, including its leading v")
    parser.add_argument("--release-version", *(("--version",) if legacy else ()), action="append", metavar="VERSION",
                        help="Wave 4 version, without its leading v")


def select_release(args, *, default=BASELINE_TAG):
    selections = []
    for option, tags in (
        ("--release", [f"v{value.removeprefix('v')}" for value in args.release or ()]),
        ("--release-tag", args.release_tag or ()),
        ("--release-version", [f"v{value}" for value in args.release_version or ()]),
    ):
        for tag in tags:
            if not WAVE4_TAG.fullmatch(tag):
                raise ValueError(f"{option} must select a Wave 4 release of the form v{RELEASE_SERIES}-beta.N")
            selections.append(tag)
    if selections and any(tag != selections[0] for tag in selections[1:]):
        raise ValueError("release selectors must identify the same Wave 4 release")
    return selections[0] if selections else default


def check_release_claims(record, release, label):
    """Compare the release fields used by Wave 4 reports, sheets and driver observations."""
    if not isinstance(record, dict):
        return
    tag = release.get("tag")
    if not isinstance(tag, str) or not tag.startswith("v"):
        return  # The canonical release check diagnoses a malformed manifest.

    def check(fields, data, *, required=()):
        if not isinstance(data, dict):
            raise ValueError(f"{label}: expected a release proof object")
        for field, expected in fields.items():
            if (field in data or field in required) and data.get(field) != expected:
                raise ValueError(f"{label}: {field} does not match the bundle release {tag}")

    identity = {key: release[key] for key in RELEASE_PROOF_FIELDS if key in release}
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
    check_release_claims(record, release, label)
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


def check_release_artifact(source, release, label, load_json, *, decision2=False):
    """Inspect JSON evidence while retaining support for manually reviewed proof files."""
    if not decision2 and not label.lower().endswith(".json"):
        return
    source.seek(0)
    for block in iter(lambda: source.read(4096), b""):
        if prefix := block.lstrip():
            break
    else:
        return
    if not prefix.startswith(b"{"):
        return
    source.seek(0)
    record = load_json(source)
    if decision2:
        check_release_receipt(record, release, label)
    else:
        check_release_claims(record, release, label)
