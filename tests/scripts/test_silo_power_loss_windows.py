"""Offline packager tests. Live-shaped fixtures here are fabricated test data."""

import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

try:
    from jsonschema import Draft202012Validator, FormatChecker
except ModuleNotFoundError as error:
    if error.name != "jsonschema":
        raise
    Draft202012Validator = None

ROOT = Path(__file__).resolve().parents[2]
COMMAND = ROOT / "scripts/package:silo-power-loss-evidence"
SCHEMA = json.loads(
    (ROOT / "docs/silo-qualification/wave4-silo-qualification-evidence.schema.json").read_text(encoding="utf-8")
)
DEFS = SCHEMA["$defs"]
WINDOWS = ("admission", "staging", "object-write", "group-commit")
SYNTHETIC = "synthetic-example"

sys.path.insert(0, str(ROOT / "scripts/lib"))
import silo_power_loss_windows as power_loss


def valid_utc(value):
    if not isinstance(value, str) or not re.fullmatch(DEFS["utc"]["pattern"], value):
        return False
    # Independently check the calendar date. The schema supplies the clock bounds.
    try:
        dt.date.fromisoformat(value[:10])
    except ValueError:
        return False
    return True


if Draft202012Validator is not None:
    CHECKER = FormatChecker(formats=())
    CHECKER.checks("date-time")(valid_utc)
    Draft202012Validator.check_schema(SCHEMA)
    VALIDATOR = Draft202012Validator(SCHEMA, format_checker=CHECKER)
else:
    VALIDATOR = None


def write_json(path, data):
    path.write_text(json.dumps(data) + "\n", encoding="utf-8")


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


class TimestampTests(unittest.TestCase):
    def test_strict_utc_and_nanosecond_precision(self):
        first, normalized = power_loss.utc("2024-02-29t23:59:59.999999999z")
        second, next_day = power_loss.utc("2024-03-01T00:00:00+00:00")
        self.assertEqual(second - first, 1)
        self.assertEqual(normalized, "2024-02-29T23:59:59.999999999Z")
        self.assertEqual(next_day, "2024-03-01T00:00:00Z")

    def test_invalid_calendar_clock_offset_or_precision(self):
        for value in (
            "2026-02-29T00:00:00Z", "0000-01-01T00:00:00Z", "2026-12-01T24:00:00Z",
            "2026-12-01T00:60:00Z", "2026-12-01T00:00:60Z", "2026-12-01T00:00:00.1234567890Z",
            "2026-12-01T00:00:00-00:00", "2026-12-01T00:00:00+01:00", "2026-12-01T00:00:00",
            "2026-12-01 00:00:00Z", "2026-12-01T00:00:00Z\n", "", 60, float("nan"), float("inf"),
        ):
            with self.subTest(value=value), self.assertRaises(power_loss.InvalidEvidence):
                power_loss.utc(value)

    def test_json_rejects_nonfinite_numbers_and_duplicate_keys(self):
        for document in (b'{"a":NaN}', b'{"a":Infinity}', b'{"a":-Infinity}', b'{"a":1e10000}', b'{"a":1,"a":2}'):
            with self.subTest(document=document), self.assertRaises(power_loss.UnsafeInput):
                power_loss.read_json(document)


class BundleTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(prefix="pwl-"))).resolve()
        self.source = self.root / "input"
        self.source.mkdir(mode=0o700)
        (self.source / "receipts").mkdir(mode=0o700)
        self.destination = self.root / "out"
        self.sheet_path = self.root / "campaign.json"
        self.sheet, self.windows, example_artifacts = power_loss.rehearsal_inputs()
        self.sheet["executionMode"] = "live"
        proof_refs = [self.sheet["release"]["verificationEvidence"]]
        for receipt in self.windows.values():
            receipt["executionMode"] = "live"
            receipt["equipment"]["physicalCutWitnessed"] = True
            receipt["witness"]["independent"] = True
            proof_refs.extend(receipt["proof"].values())
        for reference in proof_refs:
            name = reference["path"]
            self.assertIn(name, example_artifacts)
            file = self.source / name
            file.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
            write_json(file, {"testFixture": True, "proofPath": name})
            reference["sha256"] = hashlib.sha256(file.read_bytes()).hexdigest()

    def run_cli(self, *arguments, env=None):
        return subprocess.run([COMMAND, *arguments], cwd=self.root, text=True, capture_output=True,
                              timeout=15, env=env)

    def assert_properties(self, value, definition):
        self.assertEqual(type(value), dict)
        self.assertGreaterEqual(value.keys(), set(definition["required"]))
        if definition.get("additionalProperties") is False:
            self.assertLessEqual(value.keys(), definition["properties"].keys())

    def assert_bundle(self, destination, mode, verdict, *, tag="v0.10.0-beta.1"):
        manifest = load(destination / "manifest.json")
        # Validate the emitted schema subset and all local bytes without any third-party package.
        self.assert_properties(manifest, SCHEMA)
        self.assertEqual(type(manifest["schemaVersion"]), int)
        self.assertEqual(manifest["schemaVersion"], 1)
        self.assertEqual(manifest["executionMode"], mode)
        self.assertTrue(valid_utc(manifest["recordedAt"]))
        self.assertEqual(manifest["verdict"], verdict)
        self.assertEqual(set(manifest["tracks"]), {"powerLoss"})
        track = manifest["tracks"]["powerLoss"]
        self.assert_properties(track, DEFS["track"])
        self.assertEqual(track["verdict"], verdict)
        self.assertRegex(track["note"], DEFS["text"]["pattern"])
        self.assertNotRegex(track["note"], DEFS["text"]["not"]["pattern"])
        if mode == SYNTHETIC:
            self.assertIn(verdict, ("blocked", "fail"))

        release = manifest["release"]
        self.assert_properties(release, DEFS["release"])
        self.assertEqual(release["tag"], tag)
        for key in ("stateContract", "stockSiloIndexDigest"):
            self.assertEqual(release[key], DEFS["release"]["properties"][key]["const"])
        evidence = track["results"]["evidence"]
        paths = [entry["path"] for entry in manifest["artifacts"]]
        self.assertEqual(paths, sorted(set(paths)))
        self.assertFalse(set(evidence) - set(paths))
        if "verificationEvidence" in release:
            self.assertIn(release["verificationEvidence"], paths)
        items = list(destination.rglob("*"))
        actual_files = {file.relative_to(destination).as_posix() for file in items if file.is_file()}
        self.assertEqual(actual_files, set(paths) | {"manifest.json"})
        for entry in manifest["artifacts"]:
            self.assertEqual(set(entry), {"path", "sha256"})
            self.assertIsNotNone(re.fullmatch(DEFS["artifactPath"]["pattern"], entry["path"]))
            self.assertLessEqual(len(entry["path"]), DEFS["artifactPath"]["maxLength"])
            with (destination / entry["path"]).open("rb") as file:
                self.assertEqual(hashlib.file_digest(file, "sha256").hexdigest(), entry["sha256"])
        for path in (destination, *items):
            info = path.lstat()
            self.assertEqual(info.st_uid, os.getuid())
            if stat.S_ISDIR(info.st_mode):
                self.assertEqual(stat.S_IMODE(info.st_mode), 0o700)
            else:
                self.assertTrue(stat.S_ISREG(info.st_mode))
                self.assertEqual(stat.S_IMODE(info.st_mode), 0o600)
                self.assertEqual(info.st_nlink, 1)

        if verdict == "pass":
            self.assertGreaterEqual(release.keys(), set(DEFS["verifiedRelease"]["required"]))
            self.assertIs(release["checksumsVerified"], True)
            self.assertIs(release["provenanceVerified"], True)
            results = track["results"]
            self.assert_properties(results, DEFS["powerLossPass"])
            self.assertEqual(set(results["faultWindows"]), set(WINDOWS))
            for window in results["faultWindows"].values():
                self.assert_properties(window, DEFS["faultWindowPass"])
                self.assertTrue(valid_utc(window["cutUtc"]))
                self.assertTrue(valid_utc(window["checkpointUtc"]))
                self.assertEqual(window["verdict"], "pass")
                self.assertIs(window["physicalCutWitnessed"], True)
                self.assertRegex(window["bootIdBefore"], DEFS["bootId"]["pattern"])
                self.assertRegex(window["bootIdAfter"], DEFS["bootId"]["pattern"])
                self.assertNotEqual(window["bootIdBefore"], window["bootIdAfter"])
                for field in ("partialGroupsExposed", "sha256Mismatches", "silentDataCorruption", "silentCatalogCorruption"):
                    self.assertEqual(window[field], 0)
                self.assertEqual(window["witnessedAdmissions"], window["verifiedAdmissions"])
                self.assertEqual(window["witnessedPublications"], window["verifiedPublications"])
                self.assertEqual(window["interruptedGroups"], window["visibleCompleteGroups"] + window["hiddenGroups"])
        if VALIDATOR is not None:
            VALIDATOR.validate(manifest)
        return manifest

    def package(self, verdict=None, *, message=None, omit=(), receipts=None, selection=None):
        write_json(self.sheet_path, self.sheet)
        for name in self.windows.keys() - set(omit):
            path = self.source / "receipts" / (name + ".json")
            write_json(path, self.windows[name])
        completed = self.run_cli("--package", "--sheet", self.sheet_path, "--receipts", receipts or self.source,
                                 "--output", self.destination, *(("--release", selection) if selection else ()))
        if verdict is None:
            self.assertEqual(completed.returncode, 2, completed)
            self.assertFalse(self.destination.exists())
            self.assertEqual(completed.stdout, "")
            if message:
                self.assertIn(message, completed.stderr)
            self.assertEqual(list(self.root.glob(".wave4-*")), [])
            return None
        self.assertEqual(completed.returncode, {"pass": 0, "fail": 1, "blocked": 3}[verdict], completed)
        self.assertEqual(completed.stderr, "")
        tag = f"v{selection.removeprefix('v')}" if selection else "v0.10.0-beta.1"
        manifest = self.assert_bundle(self.destination, "live", verdict, tag=tag)
        self.assertEqual(json.loads(completed.stdout), manifest)
        if message:
            self.assertIn(message, manifest["tracks"]["powerLoss"]["note"])
        self.destination = self.destination.with_name(self.destination.name + "-next")
        return manifest

    def test_dry_run_uses_held_decisions_and_deterministic_artifacts(self):
        first = self.run_cli("--dry-run", "--output", self.destination)
        self.assertEqual(first.returncode, 0, first)
        manifest = self.assert_bundle(self.destination, SYNTHETIC, "blocked")
        self.assertEqual(json.loads(first.stdout), manifest)
        notes = load(self.destination / "checks.json")
        self.assertEqual(notes["windowIds"], list(WINDOWS))
        self.assertIn("Decision 1 pending.", notes["decisionGates"][0])
        self.assertIn("disposable ext4/NVMe power-cut device", notes["decisionGates"][0])
        self.assertIn("Decision 2 pending.", notes["decisionGates"][1])
        self.assertIn("selected release's published assets and attestations", notes["decisionGates"][1])
        second = self.run_cli("--dry-run")
        self.assertEqual((second.returncode, second.stdout), (0, first.stdout))

    def test_dry_run_checks_supplied_sheet_even_with_outstanding_gate(self):
        self.sheet["powerLoss"]["cutMethod"] = "soft-restart"
        del self.sheet["release"]["ownerReleaseCutRef"]
        write_json(self.sheet_path, self.sheet)
        result = self.run_cli("--dry-run", "--sheet", self.sheet_path, "--output", self.destination)
        self.assertEqual(result.returncode, 2, result)
        self.assert_bundle(self.destination, SYNTHETIC, "blocked")
        checks = load(self.destination / "checks.json")
        self.assertIn("approved physical method", checks["invalid"][0])
        self.assertIn("ownerReleaseCutRef", checks["missing"][0])

    def test_simulation_validates_every_window_without_asserting_pass(self):
        first = self.run_cli("--simulate", "--output", self.destination)
        self.assertEqual(first.returncode, 0, first)
        self.assert_bundle(self.destination, SYNTHETIC, "blocked")
        checks = load(self.destination / "checks.json")
        self.assertEqual(checks["validatedWindows"], list(WINDOWS))
        self.assertEqual(checks["failed"] + checks["blocked"], [])
        self.assertIsNone(checks["baseline"]["powerLossRecoverySeconds"])
        for name in WINDOWS:
            receipt = load(self.destination / f"receipts/{name}.json")
            self.assertEqual(receipt["executionMode"], SYNTHETIC)
            self.assertNotEqual(receipt["bootIdBefore"], receipt["bootIdAfter"])
            self.assertFalse(receipt["equipment"]["physicalCutWitnessed"])
        second = self.run_cli("--simulate")
        self.assertEqual((second.returncode, second.stdout), (0, first.stdout))

    def test_simulation_exercises_failure_path(self):
        sheet, receipts, artifacts = power_loss.rehearsal_inputs()
        receipts["admission"]["bootIdAfter"] = receipts["admission"]["bootIdBefore"]
        del receipts["object-write"]
        with patch.object(power_loss, "rehearsal_inputs", return_value=(sheet, receipts, artifacts)):
            power_loss.simulate(self.destination)
        manifest = self.assert_bundle(self.destination, SYNTHETIC, "fail")
        self.assertIn("must differ", manifest["tracks"]["powerLoss"]["note"])
        self.assertIn("object-write: missing window receipt", manifest["tracks"]["powerLoss"]["note"])

    def test_incomplete_simulation_is_failed_evidence(self):
        sheet, receipts, artifacts = power_loss.rehearsal_inputs()
        del receipts["staging"]
        with patch.object(power_loss, "rehearsal_inputs", return_value=(sheet, receipts, artifacts)):
            power_loss.simulate(self.destination)
        manifest = self.assert_bundle(self.destination, SYNTHETIC, "fail")
        self.assertIn("staging: missing window receipt", manifest["tracks"]["powerLoss"]["note"])

    def test_cannot_construct_a_passing_synthetic_manifest(self):
        with self.assertRaisesRegex(power_loss.InvalidEvidence, "synthetic-example cannot pass"):
            power_loss.make_manifest(SYNTHETIC, "pass", "", {}, {}, "", None)
        if VALIDATOR is not None:
            tampered = self.package("pass")
            tampered["executionMode"] = SYNTHETIC
            self.assertFalse(VALIDATOR.is_valid(tampered))
            tampered["executionMode"] = "live"
            tampered["recordedAt"] = "2026-02-30T00:00:00Z"
            self.assertFalse(VALIDATOR.is_valid(tampered))
            self.assertTrue(CHECKER.conforms("2024-02-29T00:00:00.123456789Z", "date-time"))
            self.assertFalse(CHECKER.conforms("2026-02-30T00:00:00Z", "date-time"))

    def test_live_fixture_passes_with_complete_window_and_byte_evidence(self):
        self.windows["admission"]["bootIdBefore"] = "ABCDEF12-AB34-4C56-8D78-9ABCDEF01234"
        self.windows["admission"]["cutUtc"] = self.windows["admission"]["cutUtc"][:-1] + "+00:00"
        (self.source / "private-original.json").write_text("unreferenced\n", encoding="utf-8")
        manifest = self.package("pass")
        windows = manifest["tracks"]["powerLoss"]["results"]["faultWindows"]
        self.assertEqual(windows["admission"]["bootIdBefore"], "abcdef12-ab34-4c56-8d78-9abcdef01234")
        self.assertTrue(windows["admission"]["cutUtc"].endswith("Z"))
        for row in windows.values():
            self.assertEqual(row["elapsedFromCutSeconds"], 10.000000001)
            self.assertEqual((row["witnessedAdmissions"], row["witnessedPublications"]), (1, 1))
            self.assertEqual((row["interruptedGroups"], row["visibleCompleteGroups"], row["hiddenGroups"]), (2, 1, 1))
        self.assertNotIn("private-original.json", {entry["path"] for entry in manifest["artifacts"]})

    def test_live_release_selection_binds_release_receipt_and_all_four_windows(self):
        release = self.sheet["release"]
        proof_ref = release["verificationEvidence"]
        proof_path = self.source / proof_ref["path"]
        for tag in ("v0.10.0-beta.3", "v0.10.0-beta.4"):
            with self.subTest(tag=tag):
                release["tag"] = tag
                proof = {"verdict": "pass", "tag": tag, "checksumsVerified": True, "attestationsVerified": True,
                         "release": {**release, "verificationEvidence": proof_ref["path"]}}
                for receipt in self.windows.values():
                    receipt["releaseTag"] = tag
                write_json(proof_path, proof)
                proof_ref["sha256"] = hashlib.sha256(proof_path.read_bytes()).hexdigest()
                manifest = self.package("pass", selection=tag[1:])
                self.assertEqual(set(manifest["tracks"]["powerLoss"]["results"]["faultWindows"]), set(WINDOWS))
                self.package(message="unexpected release tag")
                self.windows["staging"]["releaseTag"] = "v0.10.0-beta.1"
                self.package(message="releaseTag does not match", selection=tag)
                self.windows["staging"]["releaseTag"] = tag
                proof["release"]["tag"] = "v0.10.0-beta.1"
                write_json(proof_path, proof)
                proof_ref["sha256"] = hashlib.sha256(proof_path.read_bytes()).hexdigest()
                self.package(message="tag does not match", selection=tag)

    def test_synthetic_sheet_and_receipt_rejected_in_live_mode(self):
        self.sheet["executionMode"] = SYNTHETIC
        self.package(message="executionMode does not match")
        self.sheet["executionMode"] = "live"
        self.windows["staging"]["executionMode"] = SYNTHETIC
        self.package(message="cannot be packaged as live")

    def test_missing_window_blocks(self):
        self.package("blocked", message="group-commit: missing window receipt", omit=("group-commit",))

    def test_missing_cut_method_detail_blocks(self):
        del self.sheet["powerLoss"]["cutMethodDetail"]
        manifest = self.package("blocked", message="cutMethodDetail")
        self.assertNotIn("cutMethod", manifest["tracks"]["powerLoss"]["results"])

    def test_missing_target_or_release_authorization_blocks(self):
        del self.sheet["powerLoss"]["ownerAuthorizationRef"]
        self.package("blocked", message="Decision 1: powerLoss missing ownerAuthorizationRef")
        self.sheet["powerLoss"]["ownerAuthorizationRef"] = self.windows["admission"]["equipment"]["ownerAuthorizationRef"]
        del self.sheet["release"]["ownerReleaseCutRef"]
        self.package("blocked", message="Decision 2: release missing ownerReleaseCutRef")

    def test_cut_must_match_authorized_equipment_receipt(self):
        for field in ("ownerAuthorizationRef", "deviceId", "cutMethodDetail", "physicalOperator"):
            with self.subTest(field=field):
                equipment = self.windows["object-write"]["equipment"]
                approved = equipment[field]
                equipment[field] = "different"
                self.package("fail", message="does not match the approved device")
                equipment[field] = approved
        self.windows["object-write"]["equipment"]["physicalCutWitnessed"] = False
        self.package("fail", message="lacks independent equipment observation")

    def test_invalid_equipment_fails_while_authorization_is_pending(self):
        del self.sheet["powerLoss"]["ownerAuthorizationRef"]
        equipment = self.windows["object-write"]["equipment"]
        for field, value, message in (
            ("cutMethod", "soft-restart", "equipment cutMethod must be an approved physical method"),
            ("cutMethodDetail", "", "equipment cutMethodDetail must be nonblank text"),
            ("deviceId", 42, "equipment deviceId must be nonblank text"),
        ):
            with self.subTest(field=field), patch.dict(equipment, {field: value}):
                self.destination = self.root / f"out-{field}"
                manifest = self.package("fail", message=message)
                self.assertIn("Decision 1: powerLoss missing ownerAuthorizationRef",
                              manifest["tracks"]["powerLoss"]["note"])

    def test_cut_outside_authorization_and_recovery_over_budget_fail(self):
        self.sheet["powerLoss"]["authorizedUntilUtc"] = "2026-12-01T00:04:05Z"
        self.package("fail", message="cut is outside the authorized UTC interval")
        self.sheet["powerLoss"]["authorizedUntilUtc"] = "2026-12-01T00:05:00Z"
        self.sheet["powerLoss"]["recoveryLimitSeconds"] = 10
        self.package("fail", message="recovery exceeded the approved time limit")

    def test_same_normalized_boot_id_and_malformed_id_fail(self):
        row = self.windows["admission"]
        row["bootIdBefore"] = "ABCDEF12-AB34-4C56-8D78-9ABCDEF01234"
        row["bootIdAfter"] = row["bootIdBefore"].lower()
        self.package("fail", message="bootIdAfter must differ from bootIdBefore")
        for invalid in ("soft restart", "00000000000040008000000000000002", row["bootIdBefore"] + "\n"):
            with self.subTest(invalid=invalid):
                row["bootIdAfter"] = invalid
                self.package("fail", message="invalid bootIdAfter")

    def test_reused_pre_and_post_boot_ids_fail(self):
        staging = self.windows["staging"]
        staging["bootIdBefore"] = self.windows["admission"]["bootIdBefore"]
        self.package("fail", message="retired pre-cut boot ID")
        staging["bootIdBefore"] = self.windows["admission"]["bootIdAfter"]
        staging["bootIdAfter"] = self.windows["admission"]["bootIdBefore"]
        self.package("fail", message="previously observed post-cut boot ID")

    def test_cut_cannot_overlap_previous_recovery(self):
        row = self.windows["admission"]
        self.sheet["powerLoss"]["recoveryLimitSeconds"] = 90
        row["elapsedFromCutSeconds"] = 60.000000001
        row["recoveryCompletedUtc"] = "2026-12-01T00:02:05.000000002Z"
        self.package("fail", message="cut precedes the previous window's recovery completion")
        row["elapsedFromCutSeconds"] = 60
        row["recoveryCompletedUtc"] = "2026-12-01T00:02:05.000000001Z"
        self.package("pass")

    def test_windows_are_ordered_by_cut_time_and_can_have_new_boots(self):
        def retime(value, old, new):
            if isinstance(value, dict):
                return {key: retime(item, old, new) for key, item in value.items()}
            if isinstance(value, list):
                return [retime(item, old, new) for item in value]
            if isinstance(value, str) and value.startswith(old):
                return new + value[len(old):]
            return value

        self.windows["admission"] = retime(self.windows["admission"], "2026-12-01T00:01:", "2026-12-01T00:04:")
        self.windows["group-commit"] = retime(self.windows["group-commit"], "2026-12-01T00:04:", "2026-12-01T00:01:")
        for number, row in enumerate(self.windows.values(), 10):
            row["bootIdBefore"] = f"00000000-0000-4000-8000-{2 * number:012x}"
            row["bootIdAfter"] = f"00000000-0000-4000-8000-{2 * number + 1:012x}"
        self.package("pass")

    def test_recorded_at_cannot_precede_final_recovery_even_by_one_nanosecond(self):
        self.sheet["recordedAt"] = "2026-12-01T00:04:15.000000001Z"
        self.package("fail", message="recordedAt precedes the last window's recovery completion")
        self.sheet["recordedAt"] = "2026-12-01T00:04:15.000000002Z"
        self.package("pass")

    def test_checkpoint_deadline_and_elapsed_consistency(self):
        row = self.windows["admission"]
        for checkpoint in ("2026-12-01T00:01:03Z", "2026-12-01T00:01:05.000000002Z"):
            with self.subTest(checkpoint=checkpoint):
                row["checkpointUtc"] = checkpoint
                self.package("fail", message="within two seconds")
        row["checkpointUtc"] = "2026-12-01T00:01:03.000000001Z"
        self.package("pass")
        row["elapsedFromCutSeconds"] = 10
        self.package("fail", message="disagrees with elapsedFromCutSeconds")

    def test_checkpoint_must_substantiate_each_window(self):
        for name, row in self.windows.items():
            with self.subTest(window=name):
                checkpoint = row["witness"]["checkpoint"]
                boundaries = checkpoint["boundaries"]
                checkpoint["boundaries"] = []
                self.package("fail", message="does not substantiate the requested boundary")
                checkpoint["boundaries"] = boundaries

    def test_checkpoint_rejects_already_visible_in_flight_group(self):
        receipt = self.windows["group-commit"]
        witness = receipt["witness"]
        witness["checkpoint"]["inFlight"][0].update(receipt["verification"]["publications"][0])
        publication = witness["publications"][0]
        publication["observedUtc"] = "2026-12-01T00:04:04.000000000Z"
        self.package("fail", message="checkpoint included a group already witnessed as visible")
        publication["observedUtc"] = receipt["checkpointUtc"]
        self.package("pass")

    def test_recorded_checkpoint_group_must_reconcile_as_visible_complete(self):
        receipt = self.windows["group-commit"]
        receipt["witness"]["checkpoint"]["inFlight"][0]["state"] = "recorded"
        self.package("pass")
        receipt["verification"]["reconciled"][0]["disposition"] = "hidden"
        self.package("fail", message="recorded in-flight group must reconcile as visible-complete")

    def test_witness_independence_gap_and_post_cut_receipts(self):
        witness = self.windows["staging"]["witness"]
        witness["independent"] = False
        self.package("fail", message="witness must be independent")
        witness["independent"] = True
        witness["gapFree"] = False
        self.package("fail", message="witness has a gap")
        witness["gapFree"] = True
        witness["admissions"][0]["committedUtc"] = "2026-12-01T00:02:05.000000002Z"
        self.package("fail", message="admission followed the cut")
        witness["admissions"][0]["committedUtc"] = "2026-12-01T00:02:01Z"
        witness["publications"][0]["observedUtc"] = "2026-12-01T00:02:05.000000002Z"
        self.package("fail", message="publication followed the cut")

    def test_exact_witness_identities_required_even_with_equal_counts(self):
        verified = self.windows["group-commit"]["verification"]
        verified["publications"][0] = {"groupId": "unwitnessed", "revisionId": "raw-1"}
        self.package("fail", message="verified identities differ")

    def test_interrupted_group_mismatch_duplicates_and_witness_overlap(self):
        verified = self.windows["group-commit"]["verification"]
        original = verified["reconciled"][1]
        verified["reconciled"][1] = {**original, "groupId": "different"}
        self.package("fail", message="interrupted groups do not match")
        verified["reconciled"][1] = verified["reconciled"][0]
        self.package("fail", message="duplicate identity in reconciled groups")
        verified["reconciled"][1] = {**verified["publications"][0], "disposition": "hidden"}
        verified["interrupted"][1] = verified["publications"][0]
        self.package("fail", message="interrupted group is in the witnessed publication set")

    def test_preservation_mismatch_and_nonzero_corruption_fail(self):
        verified = self.windows["admission"]["verification"]
        old = verified["identityAfter"]["cameraAgentImageId"]
        verified["identityAfter"]["cameraAgentImageId"] = "sha256:" + "e" * 64
        self.package("fail", message="runtime identity changed")
        verified["identityAfter"]["cameraAgentImageId"] = old
        for key in ("silentCatalogCorruption", "silentDataCorruption", "sha256Mismatches", "partialGroupsExposed"):
            with self.subTest(key=key):
                verified[key] = 1
                self.package("fail", message=f"{key} must be zero")
                verified[key] = 0

    def test_requires_reviewed_qualifier_identity(self):
        verified = self.windows["admission"]["verification"]
        del verified["qualifierReviewRef"]
        self.package("blocked", message="qualifierReviewRef")
        verified["qualifierReviewRef"] = "reviewed-fixture"
        verified["qualifierCommit"] = "truncated"
        self.package("fail", message="invalid qualifier commit")

    def test_known_failure_takes_precedence_over_missing_gate(self):
        self.windows["admission"]["verification"]["partialGroupsExposed"] = 1
        del self.sheet["release"]["ownerReleaseCutRef"]
        self.package("fail", message="partialGroupsExposed must be zero")

    def test_missing_and_tampered_proof(self):
        path = self.source / self.windows["staging"]["proof"]["equipment"]["path"]
        path.unlink()
        self.package("blocked", message="missing proof")
        path.write_bytes(b"altered\n")
        self.package("fail", message="proof SHA-256 mismatch")

    def test_proof_traversal_absolute_noncanonical_and_reserved_paths_rejected(self):
        reference = self.windows["admission"]["proof"]["equipment"]
        for name in ("../private.json", "/private.json", "proof//file", "proof/./file", r"proof\file",
                     "proof/file\n", "manifest.json", "receipts/admission.json"):
            with self.subTest(name=name):
                reference["path"] = name
                self.package(message="proof path" if name in ("manifest.json", "receipts/admission.json")
                             else "canonical relative path")

    def test_nested_proofs_cannot_use_reserved_top_level_names(self):
        reference = self.windows["admission"]["proof"]["equipment"]
        for name in ("checks.json", "manifest.json", "CAMPAIGN.JSON", "RECEIPTS"):
            with self.subTest(name=name):
                self.destination = self.root / f"out-{name}"
                reference["path"] = f"{name}/evil.json"
                path = self.source / reference["path"]
                path.parent.mkdir(mode=0o700, exist_ok=True)
                write_json(path, {"testFixture": True})
                reference["sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
                self.package(message="reserved proof path")

    def test_linked_and_nonregular_artifacts_are_refused(self):
        path = self.source / self.windows["admission"]["proof"]["equipment"]["path"]
        target = self.root / "outside.json"
        path.rename(target)
        path.symlink_to(target)
        self.package(message="regular file with one link")
        path.unlink()
        os.link(target, path)
        self.package(message="regular file with one link")
        path.unlink()
        os.mkfifo(path)
        self.package(message="regular file with one link")

    def test_symlinked_proof_ancestor_is_refused(self):
        proof_dir = self.source / "proof/admission"
        external = self.root / "external"
        proof_dir.rename(external)
        proof_dir.symlink_to(external, target_is_directory=True)
        self.package()

    def test_proof_roles_cannot_reference_same_artifact(self):
        proofs = self.windows["admission"]["proof"]
        proofs["witness"] = proofs["equipment"]
        self.package(message="proof files must be distinct")

    def test_root_symlink_and_existing_destination_are_refused(self):
        self.destination.mkdir()
        sentinel = self.destination / "existing"
        sentinel.write_text("preserve", encoding="utf-8")
        result = self.run_cli("--simulate", "--output", self.destination)
        self.assertEqual(result.returncode, 2, result)
        self.assertEqual(sentinel.read_text(encoding="utf-8"), "preserve")
        alias = self.root / "alias"
        alias.symlink_to(self.source, target_is_directory=True)
        write_json(self.sheet_path, self.sheet)
        result = self.run_cli("--package", "--sheet", self.sheet_path, "--receipts", alias,
                              "--output", self.root / "new")
        self.assertEqual(result.returncode, 2, result)
        self.assertIn("real directory", result.stderr)
        self.assertFalse((self.root / "new").exists())

    def test_receipts_with_trailing_parent_component_are_refused(self):
        self.destination = self.source / "out"
        self.package(message="path must end with a file or directory name",
                     receipts=self.source / "proof" / "..")

    def test_output_inside_case_alias_of_receipts_is_refused(self):
        alias = self.source.with_name("INPUT")
        if not alias.exists():
            self.skipTest("requires a case-insensitive filesystem")
        self.destination = self.source / "proof" / "admission" / "out"
        self.package(message="output must be outside the receipts directory", receipts=alias)

    def test_interrupted_output_leaves_no_partial_bundle_and_can_retry(self):
        def interrupted(files):
            files.write("partial.json", (b"partial",))
            raise KeyboardInterrupt

        with self.assertRaises(KeyboardInterrupt):
            power_loss.write_bundle(self.destination, interrupted)
        self.assertFalse(self.destination.exists())
        self.assertEqual(list(self.root.glob(".wave4-*")), [])
        self.package("pass")

    def test_concurrent_publisher_cannot_overwrite_winner(self):
        command = [COMMAND, "--simulate", "--output", self.destination]
        with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.PIPE, cwd=self.root) as first:
            second = self.run_cli("--simulate", "--output", self.destination)
            first.communicate(timeout=15)
        self.assertEqual(sorted((first.returncode, second.returncode)), [0, 2])
        self.assert_bundle(self.destination, SYNTHETIC, "blocked")
        self.assertEqual(list(self.root.glob(".wave4-*")), [])

    def test_cli_ignores_pythonpath_and_current_directory_modules(self):
        (self.root / "sitecustomize.py").write_text("print('untrusted Python startup')\n", encoding="utf-8")
        (self.root / "cameraagent_silo_evidence.py").write_text("raise RuntimeError('untrusted module')\n", encoding="utf-8")
        result = self.run_cli("--dry-run", env={**os.environ, "PYTHONPATH": str(self.root)})
        self.assertEqual(result.returncode, 0, result)
        self.assertEqual(json.loads(result.stdout)["executionMode"], SYNTHETIC)
        self.assertEqual(result.stderr, "")


if __name__ == "__main__":
    print("Schema checks: stdlib and Draft 2020-12" if VALIDATOR else "Schema checks: stdlib", flush=True)
    unittest.main()
