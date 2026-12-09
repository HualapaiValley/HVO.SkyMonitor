"""Exercise Wave 4 bundles against the CLI and the published validation procedure."""

import ast
import contextlib
import copy
from datetime import UTC, datetime
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[2]
DOCS = ROOT / "docs/silo-qualification"
SCHEMA = DOCS / "wave4-silo-qualification-evidence.schema.json"
PLAN = DOCS / "wave4-silo-qualification-plan-1964.md"
EXAMPLE = DOCS / "examples/wave4-silo-qualification-evidence.example.json"
CLI = ROOT / "scripts/package:wave4-silo-evidence"
RUNNER = ROOT / "scripts/test:wave4-evidence-packager"
sys.path.insert(0, str(ROOT / "scripts/lib"))
import wave4_evidence_packager as packager


PLAN_CODE = PLAN.read_text(encoding="utf-8").split("<<'PY'\n", 1)[1].split("\nPY\n", 1)[0]
HAS_JSONSCHEMA = importlib.util.find_spec("jsonschema") is not None
RECORDED = "2025-01-02T00:04:12.000000002Z"
RELEASE_PROOF = "artifacts/release/verification.json"
POPULATED_PROOF = "artifacts/populated/platforms.txt"
GROUP_PROOF = "artifacts/power/group-commit.txt"
CANARY_PROOF = "artifacts/canary/observations.txt"
TRACK_OPTIONS = {"populated": "--populated", "powerLoss": "--power-loss", "canary": "--canary"}
WINDOWS = ("admission", "staging", "object-write", "group-commit")


def exact_release():
    return {
        "tag": "v0.10.0-beta.1",
        "stateContract": "cameraagent-silo-state-v1",
        "stockSiloIndexDigest": "sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329",
        "sourceCommit": "1" * 40,
        "cameraAgentImageDigest": "sha256:" + "2" * 64,
        "checksumsSha256": "3" * 64,
        "checksumsVerified": True,
        "provenanceVerified": True,
        "ownerReleaseCutRef": "private:release-cut",
        "verificationEvidence": RELEASE_PROOF,
    }


def populated():
    platform = {
        "filesystem": "ext4",
        "osync": "on",
        "fixtureDays": 7,
        "cadenceSeconds": 20,
        "capturesPerCamera": dict.fromkeys(("monoLocal", "bayerLocal", "monoArchive", "bayerArchive"), 30240),
        "cleanInstallsVerified": True,
        "fixtureRolesAndDependenciesVerified": True,
        "archiveDegradedLocalServiceVerified": True,
        "concurrentRestoreAndCatchUpVerified": True,
        "selectionExceedsCache": True,
        "stablePaginationAndRestartVerified": True,
        "pressureStatesAndPinsVerified": True,
        "oneWriterAndSemanticReadinessVerified": True,
        "independentReplacementVerified": True,
        "exactVersionsAndChecksumsVerified": True,
        "compressionAndBaselineCompared": True,
        "budgets": {
            "admissionMisses": 0,
            "publicationP95Seconds": 4.5,
            "publicationP99Seconds": 5,
            "spoolBacklogP99": 2,
            "spoolBoundSeconds": 7200,
            "spoolDrainBudgetFraction": 1,
            "startupSeconds": 60,
            "archiveReceiptP99Seconds": 300,
            "archiveCatchUpSeconds": 300,
            "archiveBacklogRemaining": 0,
            "sealedBackupIntervalSeconds": 86400,
            "catalogRtoSeconds": 1800,
            "primaryArchiveRtoSeconds": 1800,
            "primaryLocalRtoSeconds": 1800,
            "replacementSeconds": 10,
            "drainSeconds": 120,
            "switchoverReadySeconds": 120,
            "resumeSeconds": 15,
            "switchoverSeconds": 300,
            "attendedSwitchoverSeconds": 1800,
            "restoreHourMbps": 655,
            "restoreDayMbps": 655,
            "restoreWeekMbps": 655,
            "restoreToTcpFraction": 0.7,
            "reclaimedFractionWithin600Seconds": 0.95,
            "reclaimPendingBudgetFraction": 1,
            "headroomReserveBytes": 0,
        },
    }
    amd64, arm64 = copy.deepcopy(platform), copy.deepcopy(platform)
    amd64["siloManifestDigest"] = "sha256:6f48a60830eb101e19f955124914554d73c4a4721396d3d13d61634e1396eadf"
    arm64["siloManifestDigest"] = "sha256:dad2a4bc279f9095d9835398dda266abd4f2f7486d0cb66a071951f1e4a6791d"
    arm64["nvme"] = True
    return {"verdict": "pass", "results": {
        "ownerTargetAuthorizationRef": "private:target",
        "adoptionDecisionRef": "private:adoption",
        "publicationPowerLossEvidence": GROUP_PROOF,
        "evidence": [POPULATED_PROOF],
        "platforms": {"linux/amd64": amd64, "linux/arm64": arm64},
    }}


def boot(number):
    return f"abcdef01-1234-4567-abcd-{number:012x}"


def power_loss():
    windows = {}
    for minute, name in reversed(list(enumerate(WINDOWS, 1))):
        windows[name] = {
            "verdict": "pass",
            "cutUtc": f"2025-01-02t00:0{minute}:00.000000001z",
            "checkpointUtc": f"2025-01-02T00:0{minute - 1}:58.000000001Z",
            "physicalCutWitnessed": True,
            "bootIdBefore": boot(minute if minute < 3 else minute + 1),
            "bootIdAfter": boot(minute + (1 if minute < 3 else 2)),
            "witnessedAdmissions": 2,
            "verifiedAdmissions": 2,
            "witnessedPublications": 1,
            "verifiedPublications": 1,
            "verifiedBytes": 4096,
            "interruptedGroups": 3,
            "visibleCompleteGroups": 1,
            "hiddenGroups": 2,
            "partialGroupsExposed": 0,
            "sha256Mismatches": 0,
            "silentDataCorruption": 0,
            "silentCatalogCorruption": 0,
            "verificationSeconds": 8,
            "verificationMbps": 700,
            "elapsedFromCutSeconds": 12.000000001,
        }
    return {"verdict": "pass", "results": {
        "ownerAuthorizationRef": "private:power-window",
        "deviceId": "disposable-fixture",
        "cutMethod": "pdu-relay-cut",
        "cutMethodDetail": "Test receipt for the witnessed power cut",
        "physicalOperator": "test-operator",
        "authorizedFromUtc": "2025-01-02T00:00:00Z",
        "authorizedUntilUtc": "2025-01-02T00:10:00Z",
        "disposableNonProduction": True,
        "filesystem": "ext4",
        "nvme": True,
        "osync": "on",
        "evidence": [GROUP_PROOF],
        "recoveryLimitSeconds": 30,
        "faultWindows": windows,
    }}


def canary():
    observed = {
        "stages": [
            "identify-disposable", "stop-obsolete", "reboot-and-check", "install-held", "fault-before-resume",
            "fix-forward-held", "resume-and-fault-first-admission", "recover-new-layout", "resume-and-verify",
        ],
        "obsoleteInactiveAfterHostRestart": True,
        "emptyHistoryAndHeldStartVerified": True,
        "preResumeFixForwardVerified": True,
        "firstAdmissionRecovered": True,
        "operatorChecksVerified": True,
        "independentBackupReadVerified": True,
        "expiryHeld": True,
        "peakWriters": 1,
        "centralRequests": 0,
        "verifiedCaptures": 2,
        "interruptionSeconds": 60,
        "interruptionLimitSeconds": 60,
        "minimumFreeBytes": 8192,
        "freeBytesFloor": 8192,
        "observationSeconds": 900,
        "observationMinimumSeconds": 900,
        "archiveState": "reachable",
    }
    site = copy.deepcopy(observed)
    site["stages"][0] = "identify-site"
    return {"verdict": "pass", "results": {
        "labAuthorizationRef": "private:lab",
        "siteAuthorizationRef": "private:site",
        "siteSignOffRef": "private:sign-off",
        "operator": "test-operator",
        "activeOwner": "test-owner",
        "qualificationEvidence": {"populated": POPULATED_PROOF, "powerLoss": GROUP_PROOF},
        "retentionStartUtc": "2025-01-02T00:00:00Z",
        "evidence": [CANARY_PROOF],
        "rehearsal": observed,
        "site": site,
    }}


def plan_standard_library_checks(manifest):
    # The exact plan has an optional test dependency. Its filesystem and cross-field
    # checks can still run from their original definitions when that package is absent.
    module = ast.parse(PLAN_CODE, filename=str(PLAN))
    module.body = [node for node in module.body if isinstance(node, (ast.Import, ast.ImportFrom, ast.Assign, ast.FunctionDef))
                   and not (isinstance(node, ast.ImportFrom) and node.module.startswith("jsonschema"))]
    namespace = {}
    exec(compile(module, str(PLAN), "exec"), namespace)
    bundle = namespace["load_json"](manifest)
    namespace["verify_artifacts"](manifest, bundle["artifacts"], namespace["verify_results"](bundle))


class PackagerTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.inputs = self.root / "inputs"
        self.evidence = self.root / "receipts"
        self.outputs = self.root / "outputs"
        for directory in (self.inputs, self.evidence, self.outputs):
            directory.mkdir()
        self.output = self.outputs / "bundle"
        self.release = self.inputs / "release.json"
        self.release.write_text(json.dumps(exact_release()), encoding="utf-8")
        self.sources = {}
        for path in (RELEASE_PROOF, POPULATED_PROOF, GROUP_PROOF, CANARY_PROOF):
            source = self.source(path.removeprefix("artifacts/"), f"Sanitized bytes for {path}\n")
            self.sources[path] = source

    def source(self, relative, content):
        path = self.evidence / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
        return path

    def arguments(self, tracks, *, directory=True, recorded_at=RECORDED, output=None):
        argv = ["--release", str(self.release), "--output", str(output or self.output)]
        if recorded_at is not None:
            argv.extend(("--recorded-at", recorded_at))
        if directory:
            argv.extend(("--artifacts-dir", str(self.evidence)))
        for name, track in tracks.items():
            path = self.inputs / f"{name}.json"
            path.write_text(track if isinstance(track, str) else json.dumps(track), encoding="utf-8")
            argv.extend((TRACK_OPTIONS[name], str(path)))
        return argv

    def run_cli(self, argv):
        return subprocess.run([CLI, *argv], cwd=self.root, capture_output=True, encoding="utf-8", check=False)

    def rejected(self, argv, reason=None):
        result = self.run_cli(argv)
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertEqual(result.stdout, "")
        self.assertNotIn("Traceback", result.stderr)
        if reason is not None:
            self.assertIn(reason, result.stderr)
        self.assertEqual(list(self.outputs.iterdir()), [], "partial output or leaked staging directory")

    def assert_plan(self, manifest):
        if not HAS_JSONSCHEMA:
            plan_standard_library_checks(manifest)
            return
        check = subprocess.run([sys.executable, "-I", "-B", "-", str(SCHEMA), str(manifest)],
                               cwd=ROOT, input=PLAN_CODE, capture_output=True, encoding="utf-8", check=False)
        self.assertEqual(check.returncode, 0, check.stderr)
        self.assertIn("Evidence bundle valid", check.stdout)

    def packaged(self, argv, verdict="pass"):
        result = self.run_cli(argv)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(list(self.outputs.iterdir()), [self.output])
        manifest = self.output / "manifest.json"
        bundle = packager.validate_bundle(self.output)
        self.assert_plan(manifest)
        self.assertEqual(bundle["verdict"], verdict)
        files = sorted(path.relative_to(self.output).as_posix()
                       for path in self.output.rglob("*") if path.is_file() and path != manifest)
        self.assertEqual([entry["path"] for entry in bundle["artifacts"]], files)
        for entry in bundle["artifacts"]:
            file = self.output / entry["path"]
            self.assertEqual(entry["sha256"], hashlib.sha256(file.read_bytes()).hexdigest())
        return bundle

    def test_populated_only_with_explicit_artifacts(self):
        track = populated()
        track["results"]["platforms"]["linux/amd64"]["capturesPerCamera"]["monoLocal"] += 1
        args = self.arguments({"populated": track}, directory=False)
        for path in (GROUP_PROOF, POPULATED_PROOF, RELEASE_PROOF):
            args.extend(("--artifact", f"{path}={self.sources[path]}"))
        bundle = self.packaged(args)
        self.assertEqual(list(bundle["tracks"]), ["populated"])
        self.assertEqual(len(bundle["artifacts"]), 3)

    def test_power_loss_only_accepts_exact_last_recovery_timestamp(self):
        bundle = self.packaged(self.arguments({"powerLoss": power_loss()}))
        self.assertEqual(list(bundle["tracks"]), ["powerLoss"])
        self.assertEqual(bundle["recordedAt"], RECORDED)

    def test_power_loss_only_defaults_recorded_timestamp_to_current_utc(self):
        start = datetime.now(UTC)
        bundle = self.packaged(self.arguments({"powerLoss": power_loss()}, recorded_at=None))
        self.assertLessEqual(start, datetime.fromisoformat(bundle["recordedAt"]))
        self.assertLessEqual(datetime.fromisoformat(bundle["recordedAt"]), datetime.now(UTC))

    def test_canary_only_with_release_receipt(self):
        self.release.write_text(json.dumps({"release": exact_release(), "receiptVersion": 1}), encoding="utf-8")
        bundle = self.packaged(self.arguments({"canary": canary()}))
        self.assertEqual(list(bundle["tracks"]), ["canary"])
        self.assertEqual(bundle["release"], exact_release())

    def test_three_track_pass_and_owner_only_permissions(self):
        for source in self.sources.values():
            source.chmod(0o666)
        bundle = self.packaged(self.arguments({"populated": populated(), "powerLoss": power_loss(), "canary": canary()}))
        self.assertEqual(set(bundle["tracks"]), {"populated", "powerLoss", "canary"})
        for path in (self.output, *self.output.rglob("*")):
            self.assertEqual(stat.S_IMODE(path.stat().st_mode), 0o700 if path.is_dir() else 0o600, path)

    @unittest.skipUnless(sys.platform == "darwin", "macOS extended ACLs")
    def test_macos_acls_cannot_grant_access_to_new_or_validated_bundles(self):
        args = self.arguments({"populated": populated()})
        acl = "everyone allow read,execute,directory_inherit,file_inherit"
        subprocess.run(["chmod", "+a", acl, self.outputs], check=True)
        self.rejected(args, "inheritable directory ACL")
        self.rejected([*args, "--dry-run"], "inheritable directory ACL")
        subprocess.run(["chmod", "-a", acl, self.outputs], check=True)

        acl = "everyone allow read,execute"
        subprocess.run(["chmod", "+a", acl, self.outputs], check=True)
        self.packaged(args)

        artifact = self.output / POPULATED_PROOF
        subprocess.run(["chmod", "+a", acl, artifact], check=True)
        self.assertEqual(stat.S_IMODE(artifact.stat().st_mode), 0o600)
        with self.assertRaisesRegex(packager.InvalidEvidence, "unexpected extended ACL"):
            packager.validate_bundle(self.output)

    def test_committed_blocked_synthetic_example(self):
        example = json.loads(EXAMPLE.read_text(encoding="utf-8"))
        self.release.write_text(json.dumps(example["release"]), encoding="utf-8")
        args = self.arguments(example["tracks"], recorded_at=example["recordedAt"], directory=False)
        args.extend(("--execution-mode", "synthetic-example"))
        dry_run = self.run_cli([*args, "--dry-run"])
        self.assertEqual(dry_run.returncode, 0, dry_run.stderr)
        self.assertNotIn('"pass"', dry_run.stdout)
        self.assertEqual(json.loads(dry_run.stdout), example)
        self.assertEqual(list(self.outputs.iterdir()), [])
        self.assertEqual(self.packaged(args, "blocked"), example)

    def test_synthetic_refuses_a_pass_even_with_another_failed_track(self):
        tracks = {"populated": populated(), "powerLoss": {"verdict": "fail", "note": "Failed"}}
        args = self.arguments(tracks) + ["--execution-mode", "synthetic-example"]
        for flags in ([], ["--dry-run"]):
            with self.subTest(flags=flags):
                self.rejected([*args, *flags], "synthetic-example cannot contain a passing track")

    def test_live_dry_run_matches_published_manifest_and_writes_nothing(self):
        args = self.arguments({"populated": populated(), "canary": canary()})
        dry_run = self.run_cli([*args, "--dry-run"])
        self.assertEqual(dry_run.returncode, 0, dry_run.stderr)
        self.assertEqual(list(self.outputs.iterdir()), [])
        self.packaged(args)
        self.assertEqual(dry_run.stdout, (self.output / "manifest.json").read_text(encoding="utf-8"))

    def test_fail_pass_blocked_precedence(self):
        tracks = {"populated": populated(), "powerLoss": {"verdict": "fail", "note": "Witness mismatch"},
                  "canary": {"verdict": "blocked", "note": "Prerequisites pending"}}
        self.packaged(self.arguments(tracks), "fail")

    def test_blocked_run_can_contain_a_verified_passing_track(self):
        self.packaged(self.arguments({"populated": populated(), "canary": {"verdict": "blocked", "note": "Held"}}),
                      "blocked")

    def test_missing_evidence_references_for_each_track_and_release(self):
        for name, track, missing in (
            ("populated", populated(), POPULATED_PROOF),
            ("populated", populated(), GROUP_PROOF),
            ("powerLoss", power_loss(), GROUP_PROOF),
            ("canary", canary(), POPULATED_PROOF),
            ("canary", canary(), CANARY_PROOF),
            ("canary", canary(), RELEASE_PROOF),
        ):
            with self.subTest(name=name, missing=missing):
                source = self.sources[missing]
                content = source.read_bytes()
                source.unlink()
                try:
                    self.rejected(self.arguments({name: track}), "unlisted evidence references")
                finally:
                    source.write_bytes(content)

    def test_nonpass_track_evidence_must_also_be_listed(self):
        for name, results in (
            ("powerLoss", {"evidence": ["artifacts/missing.txt"]}),
            ("populated", {"publicationPowerLossEvidence": "artifacts/missing.txt"}),
            ("canary", {"qualificationEvidence": {"populated": "artifacts/missing.txt"}}),
        ):
            with self.subTest(name=name):
                self.rejected(self.arguments({name: {"verdict": "blocked", "results": results}}),
                              "unlisted evidence references")

    def test_path_references_are_case_sensitive(self):
        track = populated()
        track["results"]["evidence"] = [POPULATED_PROOF.upper()]
        self.rejected(self.arguments({"populated": track}), "unlisted evidence references")

    def test_bundle_validator_rejects_unlisted_missing_mutated_or_linked_files(self):
        self.packaged(self.arguments({"populated": populated()}))
        original = self.output / POPULATED_PROOF
        unlisted = original.with_name("unlisted.txt")
        unlisted.write_bytes(b"unlisted")
        unlisted.chmod(0o600)
        with self.assertRaisesRegex(packager.InvalidEvidence, "unlisted file"):
            packager.validate_bundle(self.output)
        unlisted.unlink()

        content = original.read_bytes()
        original.write_bytes(b"changed")
        with self.assertRaisesRegex(packager.InvalidEvidence, "SHA-256 mismatch"):
            packager.validate_bundle(self.output)
        original.unlink()
        with self.assertRaisesRegex(packager.InvalidEvidence, "missing files"):
            packager.validate_bundle(self.output)

        original.symlink_to(self.sources[POPULATED_PROOF])
        with self.assertRaisesRegex(packager.InvalidEvidence, "regular file without links"):
            packager.validate_bundle(self.output)
        original.unlink()
        original.write_bytes(content)
        original.chmod(0o600)
        os.link(original, unlisted)
        with self.assertRaisesRegex(packager.InvalidEvidence, "regular file without links"):
            packager.validate_bundle(self.output)
        unlisted.unlink()
        original.chmod(0o644)
        with self.assertRaisesRegex(packager.InvalidEvidence, "owner-only regular file"):
            packager.validate_bundle(self.output)

    def test_symlinked_release_track_and_schema_are_refused(self):
        track = {"populated": {"verdict": "blocked", "note": "Held"}}
        for option, original in (("--release", self.release), ("--populated", self.inputs / "populated.json"),
                                 ("--schema", SCHEMA)):
            with self.subTest(option=option):
                args = self.arguments(track, directory=False)
                link = self.inputs / "link.json"
                link.symlink_to(original)
                try:
                    if option in args:
                        args[args.index(option) + 1] = str(link)
                    else:
                        args.extend((option, str(link)))
                    self.rejected(args, "regular non-symlink file")
                finally:
                    link.unlink()

    def test_symlinked_artifact_file_and_directory_are_refused(self):
        track = {"populated": populated()}
        for candidate, is_directory in ((self.evidence / "late.txt", False), (self.evidence / "late-dir", True)):
            with self.subTest(candidate=candidate):
                candidate.symlink_to(self.inputs if is_directory else self.release, target_is_directory=is_directory)
                try:
                    self.rejected(self.arguments(track), "regular non-symlink file")
                finally:
                    candidate.unlink()

        link = self.root / "evidence-link"
        link.symlink_to(self.evidence, target_is_directory=True)
        args = self.arguments(track, directory=False)
        self.rejected([*args, "--artifacts-dir", str(link)])
        self.rejected([*args, "--artifact", f"{RELEASE_PROOF}={link / 'release/verification.json'}"])

    def test_explicit_symlink_and_fifo_artifacts_are_refused(self):
        link = self.evidence / "link"
        link.symlink_to(self.release)
        fifo = self.evidence / "fifo"
        os.mkfifo(fifo)
        for source in (link, fifo):
            with self.subTest(source=source):
                args = self.arguments({"populated": populated()}, directory=False)
                self.rejected([*args, "--artifact", f"{RELEASE_PROOF}={source}"], "regular non-symlink file")

    def test_symlinked_output_and_output_parent_are_refused(self):
        self.output.symlink_to(self.root / "missing", target_is_directory=True)
        args = self.arguments({"populated": populated()})
        result = self.run_cli(args)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("output already exists", result.stderr)
        self.assertTrue(self.output.is_symlink())
        self.output.unlink()

        link = self.root / "output-link"
        link.symlink_to(self.outputs, target_is_directory=True)
        self.rejected(self.arguments({"populated": populated()}, output=link / "bundle"))

    def test_output_cannot_be_inside_any_input_parent(self):
        track = {"populated": populated()}
        nested = self.inputs / "nested"
        nested.mkdir()
        for output in (self.inputs / "new", nested / "new", nested / ".." / "new",
                       self.outputs / ".." / "inputs", self.evidence / "new"):
            with self.subTest(output=output):
                self.rejected(self.arguments(track, output=output))
                self.assertFalse(output.exists() and output.name == "new")

        custom_schema = self.evidence / "schema.json"
        custom_schema.write_bytes(SCHEMA.read_bytes())
        args = self.arguments(track, directory=False, output=self.evidence / "new")
        self.rejected([*args, "--schema", str(custom_schema)], "inside an input directory")

        source = self.source("root-proof.txt", "proof")
        self.rejected([*args, "--artifact", f"root-proof.txt={source}"], "inside an input directory")

    def test_output_refuses_case_alias_to_input_parent(self):
        alias = self.inputs.with_name("INPUTS")
        if alias.exists():
            self.assertTrue(alias.samefile(self.inputs))
            reason = "inside an input directory"
        else:
            reason = "No such file or directory"
        self.rejected(self.arguments({"populated": populated()}, output=alias / "bundle"), reason)
        self.assertFalse((self.inputs / "bundle").exists())

    def test_noncanonical_and_reserved_artifact_paths(self):
        track = {"populated": populated()}
        args = self.arguments(track, directory=False)
        for path in ("manifest.json", "manifest.json/evil.json", "MANIFEST.JSON/nested", "/proof", "a/../b",
                     ".hidden", "a//b", "a/b/", "a/./b", "a\\b", "bad\npath", "a" * 513):
            with self.subTest(path=path):
                self.rejected([*args, "--artifact", f"{path}={self.release}"], "artifact path")

    def test_directory_source_cannot_supply_reserved_root(self):
        self.source("manifest.json/evil.json", "unexpected")
        self.rejected(self.arguments({"populated": populated()}), "reserved artifact path")

    def test_duplicate_and_colliding_artifact_paths(self):
        args = self.arguments({"populated": populated()}, directory=False)
        for first, second in (
            ("artifacts/Proof", "artifacts/Proof"),
            ("artifacts/PROOF", "artifacts/proof"),
            ("artifacts/Logs/a", "artifacts/logs/b"),
            ("artifacts/logs", "artifacts/logs/b"),
        ):
            with self.subTest(first=first, second=second):
                self.rejected([*args, "--artifact", f"{first}={self.release}",
                               "--artifact", f"{second}={self.release}"], "artifact path")

    def test_duplicate_json_keys_and_nonfinite_values(self):
        for invalid, reason in (
            ('{"verdict":"blocked","verdict":"pass","note":"duplicate"}', "duplicate JSON key"),
            ('{"verdict":"blocked","results":{"nested":{"x":0,"x":1}}}', "duplicate JSON key"),
            ('{"verdict":"blocked","results":{"value":NaN}}', "invalid JSON constant"),
            ('{"verdict":"blocked","results":{"value":Infinity}}', "invalid JSON constant"),
            ('{"verdict":"blocked","results":{"value":-Infinity}}', "invalid JSON constant"),
            ('{"verdict":"blocked","results":{"value":1e400}}', "non-finite JSON number"),
        ):
            with self.subTest(invalid=invalid):
                self.rejected(self.arguments({"canary": invalid}), reason)

    def test_boolean_cannot_fill_integer_number_or_numeric_constant(self):
        for field in ("headroomReserveBytes", "admissionMisses", "publicationP95Seconds"):
            with self.subTest(field=field):
                track = populated()
                track["results"]["platforms"]["linux/amd64"]["budgets"][field] = False
                self.rejected(self.arguments({"populated": track}), field)
        track = canary()
        track["results"]["site"]["peakWriters"] = True
        self.rejected(self.arguments({"canary": track}), "peakWriters")

    def test_missing_notes_empty_results_unknown_track_and_release_fields(self):
        for track, reason in (
            ({"verdict": "blocked"}, "results or note"),
            ({"verdict": "blocked", "note": "  "}, "note"),
            ({"verdict": "blocked", "results": {}}, "results"),
            ({"verdict": "blocked", "note": "Held", "unknown": True}, "unknown"),
        ):
            with self.subTest(track=track):
                self.rejected(self.arguments({"populated": track}), reason)
        self.rejected(self.arguments({}), "declare at least one track")
        release = dict(exact_release(), extra=True)
        self.release.write_text(json.dumps(release), encoding="utf-8")
        self.rejected(self.arguments({"populated": populated()}), "release.extra")

    def test_manifest_validator_rejects_extra_properties_and_wrong_run_verdict(self):
        self.packaged(self.arguments({"populated": populated()}))
        manifest = self.output / "manifest.json"
        bundle = json.loads(manifest.read_text(encoding="utf-8"))
        for changes in ({"extra": "unknown"}, {"verdict": "blocked"}, {"schemaVersion": True}):
            with self.subTest(changes=changes):
                manifest.write_text(json.dumps(bundle | changes), encoding="utf-8")
                with self.assertRaises(packager.InvalidEvidence):
                    packager.validate_bundle(self.output)

    def test_passing_track_requires_complete_exact_release(self):
        for key in exact_release():
            with self.subTest(missing=key):
                release = exact_release()
                del release[key]
                self.release.write_text(json.dumps(release), encoding="utf-8")
                self.rejected(self.arguments({"populated": populated()}), key)

    def test_newer_beta_receipts_and_tracks_must_agree_before_publication(self):
        for tag in ("v0.10.0-beta.3", "v0.10.0-beta.4"):
            with self.subTest(tag=tag):
                self.output = self.outputs / tag
                release = exact_release() | {"tag": tag}
                receipt = {"verdict": "pass", "tag": tag, "release": release,
                           "checksumsVerified": True, "attestationsVerified": True}
                self.release.write_text(json.dumps(receipt), encoding="utf-8")
                source = self.sources[RELEASE_PROOF]
                track = populated()
                mismatched = {"verdict": "blocked", "results": {"releaseTag": "v0.10.0-beta.1"}}
                self.rejected(self.arguments({"populated": mismatched}), "releaseTag does not match")
                args = self.arguments({"populated": track})
                source.write_text(json.dumps(receipt | {"tag": "v0.10.0-beta.1"}), encoding="utf-8")
                self.rejected(args, "tag does not match")
                source.write_text(json.dumps(receipt | {"attestationsVerified": False}), encoding="utf-8")
                self.rejected(args, "Decision 2 requires a passing release verification receipt")
                source.write_text(json.dumps(receipt), encoding="utf-8")
                self.assertEqual(self.packaged(args)["release"]["tag"], tag)
                shutil.rmtree(self.output)
        for key, wrong in (("checksumsVerified", False), ("provenanceVerified", 1), ("tag", "v0.10.0")):
            with self.subTest(invalid=key):
                self.release.write_text(json.dumps(exact_release() | {key: wrong}), encoding="utf-8")
                self.rejected(self.arguments({"populated": populated()}), key)

    def test_schema_option_accepts_a_trusted_copy_and_cannot_weaken_contract(self):
        schema = self.inputs / "schema.json"
        schema.write_bytes(SCHEMA.read_bytes())
        self.packaged(self.arguments({"populated": populated()}) + ["--schema", str(schema)])

        schema.write_text("true\n", encoding="utf-8")
        track = populated()
        del track["results"]["platforms"]["linux/arm64"]
        destination = self.root / "empty"
        destination.mkdir()
        args = self.arguments({"populated": track}, output=destination / "bundle")
        failed = self.run_cli([*args, "--schema", str(schema)])
        self.assertNotEqual(failed.returncode, 0, failed.stdout)
        self.assertIn("linux/arm64", failed.stderr)
        self.assertEqual(list(destination.iterdir()), [])

    def test_schema_used_for_validation_must_be_outside_the_bundle(self):
        args = self.arguments({"populated": populated()}, directory=False)
        for path in (GROUP_PROOF, POPULATED_PROOF, RELEASE_PROOF):
            args.extend(("--artifact", f"{path}={self.sources[path]}"))
        args.extend(("--artifact", f"artifacts/schema.json={SCHEMA}"))
        self.packaged(args)
        with self.assertRaisesRegex(packager.InvalidEvidence, "trusted schema must be outside the bundle"):
            packager.validate_bundle(self.output, self.output / "artifacts/schema.json")

    def test_schema_overlay_constraints_are_applied(self):
        schema = self.inputs / "schema.json"
        schema.write_text('{"properties":{"artifacts":{"minItems":5}}}\n', encoding="utf-8")
        self.rejected(self.arguments({"populated": populated()}) + ["--schema", str(schema)], "too few array items")

    def test_populated_counts_percentiles_and_budgets(self):
        for path, value in (
            (("capturesPerCamera", "monoLocal"), 30239),
            (("capturesPerCamera", "extra"), 30240),
            (("budgets", "publicationP99Seconds"), 4.25),
            (("budgets", "headroomReserveBytes"), -1),
            (("budgets", "reclaimedFractionWithin600Seconds"), 0.94),
            (("budgets", "restoreToTcpFraction"), 0.69),
            (("budgets", "reclaimPendingBudgetFraction"), 1.01),
            (("budgets", "archiveCatchUpSeconds"), 301),
        ):
            with self.subTest(path=path, value=value):
                track = populated()
                platform = track["results"]["platforms"]["linux/amd64"]
                platform[path[0]][path[1]] = value
                reason = "publication p95 exceeds p99" if path[1] == "publicationP99Seconds" else path[1]
                self.rejected(self.arguments({"populated": track}), reason)

    def test_decimal_bounds_are_exact_and_output_remains_plan_compatible(self):
        source = json.dumps(populated())
        cases = (
            ('"spoolDrainBudgetFraction": 1', '"spoolDrainBudgetFraction": 1.00000000000000000000000001',
             "spoolDrainBudgetFraction"),
            ('"restoreToTcpFraction": 0.7', '"restoreToTcpFraction": 0.69999999999999999999999999',
             "restoreToTcpFraction"),
            ('"sealedBackupIntervalSeconds": 86400', '"sealedBackupIntervalSeconds": 1e-400',
             "sealedBackupIntervalSeconds"),
        )
        for old, new, reason in cases:
            with self.subTest(reason=reason):
                self.rejected(self.arguments({"populated": source.replace(old, new)}), reason)
        precise = '"spoolDrainBudgetFraction": 0.99999999999999999999999999'
        source = source.replace(cases[0][0], precise)
        self.packaged(self.arguments({"populated": source}))
        self.assertIn(precise, (self.output / "manifest.json").read_text(encoding="utf-8"))

    def test_power_loss_authorization_timeline_and_recovery(self):
        for field, value, reason in (
            ("cutUtc", "2025-01-02T00:03:01Z", "previous window's recovery completion"),
            ("checkpointUtc", "2025-01-02T00:04:00.000000002Z", "checkpoint"),
            ("checkpointUtc", "2025-01-02T00:03:58Z", "checkpoint"),
            ("elapsedFromCutSeconds", 7, "recovery time"),
            ("elapsedFromCutSeconds", 31, "recovery time"),
            ("cutUtc", "2025-01-02T00:11:00Z", "outside the authorized UTC interval"),
        ):
            with self.subTest(field=field, value=value):
                track = power_loss()
                window = track["results"]["faultWindows"]["group-commit"]
                window[field] = value
                if field == "cutUtc":
                    window["checkpointUtc"] = value
                self.rejected(self.arguments({"powerLoss": track}), reason)

        for recorded_at in ("2025-01-02T00:04:12.000000001Z", "2025-02-29T00:00:00Z",
                            "2025-01-02T00:04:12+00:00", "2025-01-02T00:04:12.0000000000Z"):
            with self.subTest(recorded_at=recorded_at):
                self.rejected(self.arguments({"powerLoss": power_loss()}, recorded_at=recorded_at), "recordedAt")

        track = power_loss()
        track["results"]["authorizedUntilUtc"] = track["results"]["authorizedFromUtc"]
        self.rejected(self.arguments({"powerLoss": track}), "invalid power-cut authorization interval")

    def test_default_recorded_time_still_refuses_future_recovery(self):
        track = json.dumps(power_loss()).replace("2025-01-02", "9999-01-02")
        self.rejected(self.arguments({"powerLoss": track}, recorded_at=None), "recordedAt precedes")

    def test_power_loss_exact_nanosecond_ceiling(self):
        track = json.dumps(power_loss()).replace("12.000000001", "12.0000000010000000000000000001")
        self.rejected(self.arguments({"powerLoss": track}), "recordedAt precedes")

    def test_power_loss_boot_identity_and_reconciliation(self):
        for field, value, reason in (
            ("bootIdBefore", boot(1), "retired boot ID"),
            ("bootIdAfter", boot(2), "previously observed boot ID"),
            ("bootIdAfter", boot(5), "must differ"),
            ("bootIdAfter", boot(6).upper(), "bootIdAfter"),
            ("interruptedGroups", 2, "interrupted groups not reconciled"),
            ("verifiedAdmissions", 1, "missing witness confirmations"),
            ("sha256Mismatches", 1, "sha256Mismatches"),
            ("physicalCutWitnessed", False, "physicalCutWitnessed"),
        ):
            with self.subTest(field=field, value=value):
                track = power_loss()
                track["results"]["faultWindows"]["group-commit"][field] = value
                self.rejected(self.arguments({"powerLoss": track}), reason)

    def test_power_loss_schema_requires_exact_windows_and_cut_details(self):
        for verdict in ("pass", "blocked"):
            track = power_loss() if verdict == "pass" else {"verdict": "blocked", "results": {"cutMethod": "pdu-relay-cut"}}
            track["results"].pop("cutMethodDetail", None)
            self.rejected(self.arguments({"powerLoss": track}), "cutMethodDetail")
            track["results"]["cutMethodDetail"] = "test"
            track["results"]["cutMethod"] = "software-shutdown"
            self.rejected(self.arguments({"powerLoss": track}), "cutMethod")
        track = power_loss()
        window = track["results"]["faultWindows"].pop("staging")
        self.rejected(self.arguments({"powerLoss": track}), "staging")
        track["results"]["faultWindows"]["staging"] = window
        track["results"]["faultWindows"]["extra"] = window
        self.rejected(self.arguments({"powerLoss": track}), "extra")

    def test_passing_canary_refuses_nonpassing_co_present_prerequisites(self):
        for prerequisite in ("populated", "powerLoss"):
            for verdict in ("blocked", "fail"):
                with self.subTest(prerequisite=prerequisite, verdict=verdict):
                    tracks = {"canary": canary(), prerequisite: {"verdict": verdict, "note": "Prerequisite incomplete"}}
                    self.rejected(self.arguments(tracks), "expected 'pass'")

    def test_canary_authorization_stages_and_observed_limits(self):
        track = canary()
        track["results"]["siteAuthorizationRef"] = "  private:lab  "
        self.rejected(self.arguments({"canary": track}), "must be distinct")
        track = canary()
        track["results"]["siteSignOffRef"] = track["results"]["siteAuthorizationRef"]
        self.rejected(self.arguments({"canary": track}), "must be distinct")
        for stage in ("rehearsal", "site"):
            for field, value in (("minimumFreeBytes", 8191), ("observationSeconds", 899), ("interruptionSeconds", 61),
                                 ("stages", ["identify-site"] * 9)):
                with self.subTest(stage=stage, field=field):
                    track = canary()
                    track["results"][stage][field] = value
                    reason = "stages" if field == "stages" else f"canary {stage}: outside approved"
                    self.rejected(self.arguments({"canary": track}), reason)
        track = canary()
        track["results"]["site"]["stages"].append("extra")
        self.rejected(self.arguments({"canary": track}), "stages[9]")

    def test_destination_existing_at_publish_is_never_replaced(self):
        args = self.arguments({"populated": populated()})
        actual_publish = packager.publish

        def create_competitor(parent_fd, staging, destination):
            self.output.mkdir()
            actual_publish(parent_fd, staging, destination)

        with patch.object(packager, "publish", side_effect=create_competitor), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(packager.main(args), 1)
        self.assertEqual(list(self.outputs.iterdir()), [self.output])
        self.assertEqual(list(self.output.iterdir()), [])

    def test_copy_error_removes_stage_and_preserves_inputs(self):
        args = self.arguments({"populated": populated()})
        actual_copy = packager.copy_artifact
        copied = []

        def fail_after_one_copy(*arguments):
            if copied:
                raise OSError("simulated copy failure")
            digest = actual_copy(*arguments)
            copied.append(digest)
            return digest

        with patch.object(packager, "copy_artifact", side_effect=fail_after_one_copy), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(packager.main(args), 1)
        self.assertEqual(len(copied), 1)
        self.assertEqual(list(self.outputs.iterdir()), [])
        self.assertTrue(all(source.is_file() for source in self.sources.values()))
        self.packaged(args)

    def test_wrappers_find_versioned_python_when_python3_is_too_old(self):
        bin_dir = self.root / "bin"
        bin_dir.mkdir()
        obsolete = bin_dir / "python3"
        obsolete.write_text("#!/bin/sh\nexit 1\n", encoding="utf-8")
        obsolete.chmod(0o700)
        (bin_dir / "python3.11").symlink_to(sys.executable)
        env = dict(os.environ, PATH=f"{bin_dir}{os.pathsep}{os.defpath}")
        for script in (CLI, RUNNER):
            with self.subTest(script=script):
                result = subprocess.run([script, "--help"], cwd=self.root, env=env, capture_output=True,
                                        encoding="utf-8", check=False)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertIn("usage:", result.stdout.lower())


if __name__ == "__main__":
    unittest.main()
