"""Verify already-downloaded Wave 4 release assets and produce a qualification receipt."""

import argparse
from contextlib import ExitStack, contextmanager, suppress
import hashlib
import json
import math
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys

from cameraagent_silo_runtime import CHILDREN as SILO_PLATFORMS, IMAGE as SILO_IMAGE


REPOSITORY = "HualapaiValley/HVO.SkyMonitor"
WAVE4_TAG = "v0.10.0-beta.1"
CAMERA_REPOSITORY = "ghcr.io/hualapaivalley/skymonitor-cameraagent"
STATE_CONTRACT = "cameraagent-silo-state-v1"
STATE_LABEL = "io.hvo.skymonitor.state-contract"
SILO_REPOSITORY, SILO_INDEX = SILO_IMAGE.split("@")
CHECKSUMS = "SHA256SUMS"
MANIFEST = "release.json"
REQUIRED_ASSETS = {MANIFEST, "hvo-sky-install-linux-x64", "hvo-sky-install-linux-arm64"}
CHECKSUM_ROW = re.compile(rb"([0-9a-f]{64})  ([A-Za-z0-9][A-Za-z0-9._-]{0,200})\n")
MAX_CHECKSUM_ROW = 64 + 2 + 201 + 1
TAG_PATTERN = re.compile(r"v(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}-(beta|rc)\.[1-9][0-9]*")
ARTIFACT_PATH = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9._-]*(/[A-Za-z0-9_-][A-Za-z0-9._-]*)*")
DIRECTORY_FLAGS = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
EXIT_CODE = {"pass": 0, "fail": 1, "blocked": 2}


class VerificationError(Exception):
    """An input or verification step could not satisfy the release contract."""


class ReceiptParser(argparse.ArgumentParser):
    def error(self, message):
        raise VerificationError(message)


def require(condition, message):
    if not condition:
        raise VerificationError(message)


def parser():
    cli = ReceiptParser(
        prog="verify:wave4-release-assets",
        description="Verify a local release directory using Python 3.11+ and GitHub attestations.",
        epilog="Exit 0 for a verified Wave 4 release, 1 for failure, or 2 for blocked evidence.",
        allow_abbrev=False,
    )
    cli.add_argument("--release-dir", required=True, help="Directory of already-downloaded release files.")
    cli.add_argument("--release-commit", required=True, help="Owner-approved 40-character lowercase source SHA.")
    cli.add_argument("--tag", default=WAVE4_TAG,
                     help=f"Prerelease tag (default: {WAVE4_TAG}). A passing Wave 4 receipt requires the default tag.")
    cli.add_argument("--version", help="Expected version, which must match the tag without its leading v.")
    cli.add_argument("--owner-release-cut-ref", help="Reference to the owner's release approval, required for a pass.")
    cli.add_argument("--verification-evidence", help="Bundle-relative path for the receipt, required for a pass.")
    cli.add_argument("--expect-checksums-sha256", help="SHA-256 of SHA256SUMS recorded on the trusted controller.")
    cli.add_argument("--platform", choices=SILO_PLATFORMS, help="OCI architecture of the installed Silo image.")
    cli.add_argument("--installed-silo-digest", action="append", default=[],
                     help="Observed Silo manifest or config digest for --platform. Repeat to check both.")
    cli.add_argument("--installed-cameraagent-label", help=f"Observed value of the {STATE_LABEL} image label.")
    cli.add_argument("--gh-bin", default="gh", help="Trusted GitHub CLI executable (default: gh on PATH).")
    cli.add_argument("--attestation-timeout", type=float, default=120, metavar="SECONDS",
                     help="Timeout per gh invocation (default: 120 seconds).")
    mode = cli.add_mutually_exclusive_group()
    mode.add_argument("--verify-attestations", "--require-attestations", dest="verify_attestations", action="store_true",
                      help="Require GitHub attestations (default).")
    mode.add_argument("--offline-checksums-only", dest="verify_attestations", action="store_false",
                      help="Check local bytes and identity only. Always returns a non-passing verdict.")
    cli.set_defaults(verify_attestations=True)
    cli.add_argument("--output", help="Write a private JSON receipt outside the release directory under a 0700 parent.")
    return cli


def validate_arguments(args):
    require(re.fullmatch(r"[0-9a-f]{40}", args.release_commit), "--release-commit must be 40 lowercase hex digits")
    require(TAG_PATTERN.fullmatch(args.tag), "--tag must be a version tag of the form vX.Y.Z-beta.N or vX.Y.Z-rc.N")
    require(args.version is None or args.version == args.tag[1:], "--version must match --tag without the leading v")
    if args.expect_checksums_sha256 is not None:
        require(re.fullmatch(r"[0-9a-f]{64}", args.expect_checksums_sha256),
                "--expect-checksums-sha256 must be 64 lowercase hex digits")
    require(math.isfinite(args.attestation_timeout) and args.attestation_timeout > 0,
            "--attestation-timeout must be a positive finite number of seconds")
    require(not args.installed_silo_digest or args.platform is not None, "--installed-silo-digest requires --platform")
    can_pass = args.verify_attestations and args.tag == WAVE4_TAG
    owner_ref = args.owner_release_cut_ref
    if can_pass or owner_ref is not None:
        require(owner_ref and re.search(r"\S", owner_ref) and not re.search(r"[\x00-\x1f\x7f]", owner_ref),
                "--owner-release-cut-ref must contain a non-blank release approval reference without controls")
    evidence = args.verification_evidence
    if can_pass or evidence is not None:
        require(evidence and len(evidence) <= 512 and ARTIFACT_PATH.fullmatch(evidence),
                "--verification-evidence must be a bundle-relative artifact path of at most 512 characters")


def fingerprint(info):
    # Reading a file may update atime. The other fields detect changes to the verified bytes or directory entries.
    return info.st_dev, info.st_ino, info.st_mode, info.st_size, info.st_mtime_ns, info.st_ctime_ns


def release_snapshot(directory_fd):
    directory = fingerprint(os.fstat(directory_fd))
    files = {}
    for name in sorted(os.listdir(directory_fd)):
        info = os.stat(name, dir_fd=directory_fd, follow_symlinks=False)
        require(stat.S_ISREG(info.st_mode), f"release entry {name!r} must be a regular non-symlink file")
        files[name] = fingerprint(info)
    require(fingerprint(os.fstat(directory_fd)) == directory, "release directory entries changed during verification")
    return directory, files


def require_unchanged(path, directory_fd, snapshot):
    require(fingerprint(path.lstat()) == snapshot[0] and release_snapshot(directory_fd) == snapshot,
            "release directory or assets changed during verification")


@contextmanager
def release_file(directory_fd, name, expected):
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory_fd)
    with os.fdopen(fd, "rb") as source:
        require(fingerprint(os.fstat(fd)) == expected, f"release entry {name!r} changed during verification")
        yield source
        require(fingerprint(os.fstat(fd)) == expected, f"release entry {name!r} changed during verification")


def read_checksums(directory_fd, files):
    require(CHECKSUMS in files, f"missing {CHECKSUMS}")
    checksums = {}
    digest = hashlib.sha256()
    with release_file(directory_fd, CHECKSUMS, files[CHECKSUMS]) as source:
        line_number = 0
        while line := source.readline(MAX_CHECKSUM_ROW):
            line_number += 1
            match = CHECKSUM_ROW.fullmatch(line)
            require(match,
                    f"{CHECKSUMS} line {line_number} must contain a lowercase SHA-256, two spaces, an asset name and LF")
            sha256, asset = (part.decode("ascii") for part in match.groups())
            require(asset != CHECKSUMS, f"{CHECKSUMS} cannot list itself")
            require(asset not in checksums, f"{CHECKSUMS} lists {asset!r} more than once")
            require(asset in files, f"{CHECKSUMS} lists missing asset {asset!r}")
            checksums[asset] = sha256
            digest.update(line)
    require(checksums, f"{CHECKSUMS} must not be empty")
    missing = REQUIRED_ASSETS - checksums.keys()
    require(not missing, f"{CHECKSUMS} is missing required assets {sorted(missing)!r}")
    unlisted = files.keys() - checksums.keys() - {CHECKSUMS}
    require(not unlisted, f"release directory contains unlisted entries {sorted(unlisted)!r}")
    return checksums, digest.hexdigest()


def read_manifest(content):
    def unique_object(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), "release.json contains duplicate JSON keys")
        return result

    def finite_number(value):
        number = float(value)
        require(math.isfinite(number), "release.json contains a non-finite number")
        return number

    try:
        manifest = json.loads(content.decode("utf-8"), object_pairs_hook=unique_object,
                              parse_constant=finite_number, parse_float=finite_number)
    except (ValueError, RecursionError) as error:
        raise VerificationError(f"release.json must be strict UTF-8 JSON: {error}") from error
    require(isinstance(manifest, dict), "release.json must be a JSON object")
    return manifest


def verify_platforms(silo, args):
    if "platforms" not in silo:
        require(args.platform is None and not args.installed_silo_digest and args.installed_cameraagent_label is None,
                "release.json images.silo.platforms is required for installed image checks")
        return

    remaining = {f"linux/{arch}": pins for arch, pins in SILO_PLATFORMS.items()}
    entries = silo["platforms"]
    require(isinstance(entries, list), "release.json images.silo.platforms must be an array")
    for entry in entries:
        require(isinstance(entry, dict), "release.json images.silo.platforms entries must be objects")
        platform = entry.get("platform")
        pins = remaining.pop(platform, None) if isinstance(platform, str) else None
        require(pins is not None and pins == (entry.get("manifestDigest"), entry.get("configDigest")),
                f"release.json images.silo.platforms has duplicate, unknown or mismatched pins for {platform!r}")
    require(not remaining, f"release.json images.silo.platforms is missing pins for {sorted(remaining)!r}")

    for digest in args.installed_silo_digest:
        require(digest in SILO_PLATFORMS[args.platform],
                f"--installed-silo-digest must match the pinned {args.platform} manifest or config digest")
    require(args.installed_cameraagent_label in (None, STATE_CONTRACT),
            f"--installed-cameraagent-label ({STATE_LABEL}) must equal {STATE_CONTRACT}")


def verify_manifest(content, args):
    manifest = read_manifest(content)
    for field, expected in {"tag": args.tag, "version": args.tag[1:], "commit": args.release_commit}.items():
        require(manifest.get(field) == expected, f"release.json {field} does not match the approved release")
    require(manifest.get("prerelease") is True, "release.json prerelease must be boolean true")

    state = manifest.get("stateContracts")
    inventory = state.get("cameraAgent") if isinstance(state, dict) else None
    require(isinstance(inventory, dict) and inventory,
            "release.json stateContracts.cameraAgent must be a non-empty object")
    # The release writer records per-store objects; the baseline label is separate image metadata.
    for name in ("stateContract", STATE_LABEL, "name", "contract", "label"):
        if name in inventory and (name == STATE_LABEL or not isinstance(inventory[name], dict)):
            require(inventory[name] == STATE_CONTRACT,
                    f"release.json stateContracts.cameraAgent {name} must equal {STATE_CONTRACT}")

    images = manifest.get("images")
    require(isinstance(images, dict), "release.json images must be an object")
    silo = images.get("silo")
    require(isinstance(silo, dict) and silo.get("repository") == SILO_REPOSITORY and silo.get("digest") == SILO_INDEX,
            "release.json images.silo does not match the stock Silo repository and index digest")
    verify_platforms(silo, args)

    camera = images.get("cameraAgent")
    require(isinstance(camera, dict) and camera.get("repository") == CAMERA_REPOSITORY,
            "release.json images.cameraAgent.repository does not match the CameraAgent repository")
    camera_digest = camera.get("digest")
    require(isinstance(camera_digest, str) and re.fullmatch(r"sha256:[0-9a-f]{64}", camera_digest),
            "release.json images.cameraAgent.digest must be sha256: followed by 64 lowercase hex digits")
    return camera_digest


def verify_attestations(args, path, checksums, camera_digest, transcript):
    gh = shutil.which(args.gh_bin)
    require(gh, f"gh binary could not be found or executed: {args.gh_bin!r}")
    # The executable may be relative to the caller, while gh must read the subjects from the release directory.
    gh = Path(gh).absolute()
    source_ref = f"refs/tags/{args.tag}"
    flags = ["--repo", REPOSITORY,
             "--cert-identity", f"https://github.com/{REPOSITORY}/.github/workflows/release.yml@{source_ref}",
             "--source-ref", source_ref, "--source-digest", args.release_commit, "--deny-self-hosted-runners"]
    subjects = [[f"./{name}"] for name in (CHECKSUMS, *sorted(checksums))]
    subjects.append([f"oci://{CAMERA_REPOSITORY}@{camera_digest}", "--bundle-from-oci"])
    for subject in subjects:
        command = ["attestation", "verify", *subject, *flags]
        try:
            result = subprocess.run([gh, *command], cwd=path, stdin=subprocess.DEVNULL, capture_output=True,
                                    encoding="utf-8", errors="replace", timeout=args.attestation_timeout)
        except subprocess.TimeoutExpired as error:
            raise VerificationError(f"gh attestation verify timed out for {subject[0]}") from error
        except OverflowError as error:
            raise VerificationError("--attestation-timeout exceeds the platform limit") from error
        transcript.append({
            "args": command, "exitCode": result.returncode, "stdout": result.stdout, "stderr": result.stderr,
        })
        require(result.returncode == 0, f"gh attestation verify failed for {subject[0]} (exit {result.returncode})")


def verify_release(args, path, directory_fd, receipt):
    snapshot = release_snapshot(directory_fd)
    _, files = snapshot
    checksums, checksum_digest = read_checksums(directory_fd, files)
    receipt["checksumsSha256"] = checksum_digest
    require(args.expect_checksums_sha256 in (None, checksum_digest),
            "SHA256SUMS SHA-256 does not match --expect-checksums-sha256")

    manifest = b""
    for name, expected in sorted(checksums.items()):
        with release_file(directory_fd, name, files[name]) as source:
            require(hashlib.file_digest(source, "sha256").hexdigest() == expected, f"SHA-256 mismatch for {name!r}")
            if name == MANIFEST:
                source.seek(0)
                manifest = source.read()

    camera_digest = verify_manifest(manifest, args)
    require_unchanged(path, directory_fd, snapshot)
    receipt.update(checksumsVerified=True, assetChecksums=checksums, tag=args.tag, sourceCommit=args.release_commit)
    if any((args.platform, args.installed_silo_digest, args.installed_cameraagent_label)):
        receipt["installedObservations"] = {"platform": args.platform, "siloDigests": args.installed_silo_digest,
                                            "cameraAgentStateContractLabel": args.installed_cameraagent_label}

    if not args.verify_attestations:
        receipt.update(verdict="blocked", reason="Offline checksums matched. A passing receipt requires GitHub attestations.")
        return

    receipt["attestations"] = []
    verify_attestations(args, path, checksums, camera_digest, receipt["attestations"])
    require_unchanged(path, directory_fd, snapshot)
    receipt["attestationsVerified"] = True
    if args.tag != WAVE4_TAG:
        receipt.update(verdict="blocked", reason=f"The Wave 4 evidence schema requires {WAVE4_TAG}.")
        return

    receipt["verdict"] = "pass"
    receipt["release"] = {
        "tag": args.tag, "stateContract": STATE_CONTRACT, "stockSiloIndexDigest": SILO_INDEX,
        "sourceCommit": args.release_commit, "cameraAgentImageDigest": camera_digest, "checksumsSha256": checksum_digest,
        "checksumsVerified": True, "provenanceVerified": True, "ownerReleaseCutRef": args.owner_release_cut_ref,
        "verificationEvidence": args.verification_evidence,
    }


def check_receipt_name(parent_fd, name):
    try:
        info = os.stat(name, dir_fd=parent_fd, follow_symlinks=False)
    except FileNotFoundError:
        return
    require(stat.S_ISREG(info.st_mode), "--output must name a regular non-symlink file")


@contextmanager
def receipt_directory(raw_path, release_stat, *, create=False):
    name = raw_path.rsplit(os.sep, 1)[-1]
    require(name not in ("", ".", ".."), "--output must name a receipt file")
    path = Path(raw_path).absolute()
    fd = os.open(path.anchor, DIRECTORY_FLAGS)
    try:
        # Walk the actual path, preserving '..' and refusing links before they can change its meaning.
        for part in path.parent.parts[1:]:
            if part != "..":
                require(not os.path.samestat(os.fstat(fd), release_stat), "--output must be outside --release-dir")
            try:
                child = os.open(part, DIRECTORY_FLAGS, dir_fd=fd)
            except FileNotFoundError:
                if not create:
                    raise
                with suppress(FileExistsError):
                    os.mkdir(part, 0o700, dir_fd=fd)
                child = os.open(part, DIRECTORY_FLAGS, dir_fd=fd)
            os.close(fd)
            fd = child
        info = os.fstat(fd)
        require(not os.path.samestat(info, release_stat), "--output must be outside --release-dir")
        require(info.st_uid == os.geteuid() and stat.S_IMODE(info.st_mode) == 0o700,
                "--output parent must be owned by the current user with mode 0700")
        check_receipt_name(fd, name)
        yield fd, name
    except OSError as error:
        raise VerificationError(f"--output requires a writable path with no symlinks: {error}") from error
    finally:
        os.close(fd)


def encode(receipt):
    return json.dumps(receipt, indent=2, sort_keys=True, allow_nan=False) + "\n"


def write_receipt(parent_fd, name, receipt):
    temporary = f".wave4-receipt-{secrets.token_hex(16)}.tmp"
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600, dir_fd=parent_fd)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as output:
            os.fchmod(output.fileno(), 0o600)
            output.write(encode(receipt))
            output.flush()
            os.fsync(output.fileno())
        check_receipt_name(parent_fd, name)
        os.replace(temporary, name, src_dir_fd=parent_fd, dst_dir_fd=parent_fd)
    finally:
        with suppress(FileNotFoundError):
            os.unlink(temporary, dir_fd=parent_fd)


def fail_receipt(receipt, error):
    receipt.pop("release", None)
    receipt.pop("reason", None)
    receipt.update(verdict="fail", error=str(error) or "Verification interrupted")


def main(argv=None):
    receipt = {"schemaVersion": 1, "verdict": "fail", "checksumsVerified": False, "attestationsVerified": False}
    output = None
    with ExitStack() as stack:
        try:
            require(sys.version_info >= (3, 11), "Python 3.11 or newer is required")
            args = parser().parse_args(argv)
            require(args.release_dir, "--release-dir must name an existing directory")
            path = Path(args.release_dir).absolute()
            try:
                directory_fd = os.open(path, DIRECTORY_FLAGS)
            except OSError as error:
                raise VerificationError(f"--release-dir must be an existing non-symlink directory: {error}") from error
            stack.callback(os.close, directory_fd)
            release_stat = os.fstat(directory_fd)
            # Give gh the resolved directory after opening the final component without following links.
            path = Path(os.path.realpath(path, strict=True))
            require(os.path.samestat(path.lstat(), release_stat), "--release-dir changed while it was opened")
            if args.output is not None:
                with receipt_directory(args.output, release_stat, create=True):
                    output = args.output
            validate_arguments(args)
            verify_release(args, path, directory_fd, receipt)
        except (VerificationError, OSError, KeyboardInterrupt) as error:
            fail_receipt(receipt, error)

        if output is not None:
            try:
                require(os.path.samestat(path.lstat(), release_stat), "--release-dir changed before receipt publication")
                with receipt_directory(output, release_stat) as (parent_fd, name):
                    write_receipt(parent_fd, name, receipt)
            except (VerificationError, OSError, KeyboardInterrupt) as error:
                fail_receipt(receipt, error)
    print(encode(receipt), end="")
    return EXIT_CODE[receipt["verdict"]]


if __name__ == "__main__":
    raise SystemExit(main())
