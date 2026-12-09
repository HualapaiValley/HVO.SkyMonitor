"""Exercise the public tools and the refusal boundaries without a site or a daemon."""

import copy
import datetime as dt
import hashlib
from itertools import product
import json
from pathlib import Path, PurePosixPath
import subprocess
import sys
import tempfile
import unittest
import uuid
from unittest.mock import Mock

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "scripts/lib"))
import cameraagent_silo_canary as canary


def sha(value):
    return hashlib.sha256(value.encode()).hexdigest()


def place(root, suffix, fs="fixture-disk"):
    return {"path": str(root / suffix), "filesystem": fs, "fsPath": str(PurePosixPath("/") / suffix)}


def inventory(root, name):
    return {"instanceId": str(uuid.uuid4()), "roots": [place(root, name)], "mounts": [],
            "containers": [sha(name)], "services": [name + ".service"]}


def make_sheet(root, release="0.10.0-beta.1"):
    old, active = inventory(root, "retired"), inventory(root, "current")
    return {
        "release": release, "startHistory": "empty", "initialExpiryHeld": True,
        "releaseProof": {"tag": f"v{release}", "commit": "a" * 40, "checksumsSha256": sha("SHA256SUMS"),
                         "cameraAgentSha256": sha("cameraagent-image"), "siloSha256": sha("silo-image")},
        "hostId": "fixture-host-id", "daemonId": "fixture-daemon-id", "site": "laboratory",
        "rig": "virtual-rig", "camera": "disposable-camera", "owner": "capture-operator",
        "endpoint": "https://canary.example.invalid", "authPrincipal": "local-owner",
        "catalogs": [{"id": "hyg-v44-fixture", "version": "fixture-release", "sha256": sha("catalog")}],
        "store": "fixture-store", "bucket": "fixture-bucket", "storageBindingId": sha("binding"), "profile": "local-only",
        "interruptionSeconds": 90, "minFreeBytes": 1024, "retentionPolicy": "held through observation",
        "obsolete": old, "active": active, "siblings": [inventory(root, "sibling")],
        "placement": {"state": place(root, "current/state"), "silo": place(root, "current/silo"),
                      "catalog": place(root, "catalog"), "backup": place(root, "vault", "backup-disk")},
        "recoveryUnit": {"roots": [place(root, "journal")], "mounts": [],
                         "containers": [sha("recovery")], "services": ["witness.service"]},
        "references": {"roots": [place(root, "reference")], "mounts": [], "containers": [], "services": []},
        "cutoverAuthorization": {"record": "lab-authorization", "operator": "fixture-operator",
                                 "scope": "disposable", "hostId": "fixture-host-id", "daemonId": "fixture-daemon-id",
                                 "camera": "disposable-camera", "oldInstance": old["instanceId"],
                                 "newInstance": active["instanceId"]},
    }


def publication(sheet, name):
    return {"instanceId": sheet["active"]["instanceId"], "captureId": name, "store": sheet["store"],
            "bucket": sheet["bucket"], "key": name, "versionId": name + "-version",
            "bytes": len(name.encode()), "sha256": sha(name)}


def closeout(sheet):
    old = sheet["obsolete"]["instanceId"]
    active = sheet["active"]["instanceId"]
    binding = {"hostId": sheet["hostId"], "daemonId": sheet["daemonId"], "instanceId": old,
               "sheetSha256": canary.checksum(sheet)}
    retained, settled = publication(sheet, "retained"), publication(sheet, "after-purge")
    now = dt.datetime.now(dt.timezone.utc)

    def at(seconds_ago):
        return (now - dt.timedelta(seconds=seconds_ago)).isoformat()

    return {
        "authorization": {**binding, "decision": "approved", "action": "purge", "operator": "site-owner",
                          "record": "disposal-order", "observationRecord": "canary-accepted",
                          "atUtc": at(60), "recheckValidSeconds": 30},
        "confirmInstanceId": old,
        "recheck": {**binding, "atUtc": at(20), "cameraHolders": [active], "writers": [active],
                    "obsoleteDisabled": True, "obsoleteRunning": False, "freeBytes": {"fixture-disk": 4096},
                    "ownedAllocatedBytes": {"fixture-disk": 1024}, "highestSequence": 5, "retained": retained},
        "purge": {**binding, "operationId": "removal-receipt", "inventoryRemoved": True,
                  "startedUtc": at(15), "finishedUtc": at(10)},
        "after": {"hostId": sheet["hostId"], "daemonId": sheet["daemonId"], "instanceId": active,
                  "atUtc": at(1), "settledUtc": at(5), "cameraHolders": [active], "writers": [active],
                  "siblingInventoryIntact": True, "freeBytes": {"fixture-disk": 5120}, "settled": settled,
                  "operationId": "removal-receipt", "ownedAllocatedBytes": {"fixture-disk": 0}, "settledSequence": 6,
                  "recentRead": settled.copy(), "restoredRead": retained.copy()},
    }


class CanaryTests(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory()
        self.addCleanup(self.scratch.cleanup)
        self.root = Path(self.scratch.name).resolve()
        self.root.chmod(0o700)
        self.sheet = make_sheet(self.root)
        self.output = self.root / "evidence"

    def write_json(self, name, data):
        path = self.root / name
        path.write_text(json.dumps(data))
        return str(path)

    def cli(self, name, *args):
        return subprocess.run([str(REPO / "scripts" / name), *args], text=True, capture_output=True, check=False)

    def run_fixture(self, change=None):
        fixture_root = self.root / str(uuid.uuid4())
        fixture_root.mkdir()
        fixture = canary.DisposableFixture(fixture_root)
        called = []

        def runner(step, sheet, history):
            called.append(step)
            row = fixture.run(step, sheet, history)
            if change:
                change(step, row, fixture)
            return row

        return self.root / str(uuid.uuid4()), runner, called

    def test_timestamp_accepts_rfc3339_utc_forms(self):
        expected = dt.datetime(2024, 2, 29, 23, 59, 59, tzinfo=dt.timezone.utc)
        fractions = (0, 100000, 120000, 123000, 123400, 123450, 123456, 123456, 123456, 123456)
        for digits, microseconds in enumerate(fractions):
            fraction = "." + "123456789"[:digits] if digits else ""
            for separator, zone in product("Tt", ("Z", "z", "+00:00", "-00:00")):
                value = f"2024-02-29{separator}23:59:59{fraction}{zone}"
                with self.subTest(value=value):
                    self.assertEqual(canary.timestamp({"atUtc": value}, "atUtc"),
                                     expected.replace(microsecond=microseconds))

    def test_timestamp_rejects_invalid_calendar_and_non_rfc3339_utc_forms(self):
        for value in (
                "2026-02-29T00:00:00Z", "2026-12-31T24:00:00Z", "2026-12-01T00:60:00Z",
                "2026-12-01T00:00:60Z", "2026-12-01T00:00:00.1234567890Z", "20261201T000000Z",
                "20261201T00:00:00Z", "2026-12-01T000000Z",
                "2026-W49-2T00:00:00Z", "2026-12-01 00:00:00Z", "2026-12-01X00:00:00Z",
                "2026-12-01T00:00:00,125Z", "2026-12-01T00:00:00.Z", "2026-12-01T00Z", "2026-12-01T00:00Z",
                "2026-12-01T00:00:00+00:00:00", "2026-12-01T00:00:00+0000", "2026-12-01T00:00:00+00",
                "2026-12-01T00:00:00+00:01", "2026-12-01T00:00:00-01:00",
                "2026-12-01T00:00:00", "2026-12-01T00:00:00Z\n"):
            with self.subTest(value=value), self.assertRaises(canary.QualificationError):
                canary.timestamp({"atUtc": value}, "atUtc")

    def test_timestamp_rejects_non_string_values(self):
        for value in (None, 123, 123.45, True, False, [], {}):
            with self.subTest(value=value), self.assertRaisesRegex(canary.QualificationError, "atUtc"):
                canary.timestamp({"atUtc": value}, "atUtc")

    def test_positive_seconds_rejects_invalid_values(self):
        for value in (None, True, False, "10", 0, -1, float("inf"), float("-inf"), float("nan"), [], {}):
            with self.subTest(value=value), self.assertRaisesRegex(canary.QualificationError, "positive finite seconds"):
                canary.positive_seconds({"interruptionSeconds": value}, "interruptionSeconds")

    def test_identity_sheet_requires_every_field_and_explicit_empty_inventories(self):
        for key in self.sheet:
            with self.subTest(key=key), self.assertRaises(canary.QualificationError):
                canary.validate_sheet({k: v for k, v in self.sheet.items() if k != key})
        for key in ("roots", "mounts", "services", "containers"):
            sheet = copy.deepcopy(self.sheet)
            del sheet["obsolete"][key]
            with self.subTest(key=key), self.assertRaises(canary.QualificationError):
                canary.validate_sheet(sheet)
        self.sheet["siblings"] = []
        self.assertEqual(len(canary.validate_sheet(self.sheet)), 64)

    def test_refuses_wrong_release_carried_history_or_missing_policy_hold(self):
        for key, value in (("release", "old"), ("startHistory", "import"), ("initialExpiryHeld", False),
                           ("minFreeBytes", True), ("interruptionSeconds", 0), ("retentionPolicy", " ")):
            with self.subTest(key=key), self.assertRaises(canary.QualificationError):
                canary.validate_sheet({**self.sheet, key: value})

    def test_refuses_reused_instance_ids_even_with_disjoint_resources(self):
        sheet = copy.deepcopy(self.sheet)
        sheet["obsolete"]["instanceId"] = sheet["active"]["instanceId"]
        sheet["cutoverAuthorization"]["oldInstance"] = sheet["obsolete"]["instanceId"]
        with self.assertRaisesRegex(canary.QualificationError, "obsolete and active instance IDs coincide"):
            canary.validate_sheet(sheet)

        sibling = inventory(self.root, "another-sibling")
        self.sheet["siblings"].append(sibling)
        for other in (self.sheet["obsolete"], self.sheet["active"], self.sheet["siblings"][0]):
            sibling["instanceId"] = other["instanceId"]
            with self.subTest(owner=other["instanceId"]), self.assertRaisesRegex(
                    canary.QualificationError, "duplicate sibling instance ID"):
                canary.validate_sheet(self.sheet)

    def test_refuses_ancestor_descendant_exact_and_backing_alias_for_every_protected_root(self):
        protected = [*self.sheet["placement"].values(), self.sheet["active"]["roots"][0],
                     self.sheet["recoveryUnit"]["roots"][0], self.sheet["references"]["roots"][0],
                     self.sheet["siblings"][0]["roots"][0]]
        # Give each protected location its own host parent for the cross-filesystem cases.
        for loc in protected:
            loc["path"] = str(self.root / "mounts" / Path(loc["path"]).name / "volume")
        for loc in protected:
            parent = str(Path(loc["path"]).parent)
            for bad in (loc, {**loc, "path": loc["path"] + "/child"},
                        {**loc, "path": parent, "fsPath": "/"},
                        {"path": parent, "filesystem": "other-disk", "fsPath": "/elsewhere"},
                        {"path": loc["path"] + "/nested-disk", "filesystem": "other-disk", "fsPath": "/"},
                        {**loc, "path": str(self.root / "unrelated-alias"), "fsPath": loc["fsPath"] + "/child"}):
                for key in ("roots", "mounts"):
                    sheet = copy.deepcopy(self.sheet)
                    sheet["obsolete"][key] = [bad]
                    with self.subTest(loc=loc, key=key, bad=bad), self.assertRaisesRegex(
                            canary.QualificationError, "overlaps"):
                        canary.validate_sheet(sheet)

    def test_rejects_colliding_container_or_service_even_with_unrelated_paths(self):
        for group in ("active", "recoveryUnit", "references", "sibling"):
            for key in ("containers", "services", "mounts"):
                sheet = copy.deepcopy(self.sheet)
                group_data = sheet["siblings"][0] if group == "sibling" else sheet[group]
                if key == "mounts":
                    group_data[key] = [dict(sheet["obsolete"]["roots"][0], path=str(self.root / "bound"))]
                else:
                    group_data[key] = sheet["obsolete"][key][:]
                with self.subTest(group=group, key=key), self.assertRaisesRegex(canary.QualificationError, "overlap"):
                    canary.validate_sheet(sheet)

    def test_protects_active_from_siblings_and_accepts_disjoint_subtrees_on_same_filesystem(self):
        sheet = self.sheet
        sheet["siblings"][0]["roots"] = [place(self.root, "current-other")]
        canary.validate_sheet(sheet)
        sheet["siblings"][0]["roots"] = [place(self.root, "current/core")]
        with self.assertRaisesRegex(canary.QualificationError, "active/sibling"):
            canary.validate_sheet(sheet)
        sheet["siblings"] = []
        sheet["placement"]["backup"] = dict(sheet["placement"]["silo"], path=str(self.root / "alias"))
        with self.assertRaisesRegex(canary.QualificationError, "backup overlaps"):
            canary.validate_sheet(sheet)

    def test_unresolved_mount_identity_noncanonical_path_and_inexact_selectors_fail(self):
        for key, value in (("filesystem", ""), ("fsPath", "../x"), ("path", "/"), ("path", "relative"),
                           ("path", str(self.root) + "/one/../two"), ("path", str(self.root) + "/*")):
            sheet = copy.deepcopy(self.sheet)
            sheet["obsolete"]["roots"][0][key] = value
            with self.subTest(key=key, value=value), self.assertRaises(canary.QualificationError):
                canary.validate_sheet(sheet)
        for key, value in (("services", ["*"]), ("containers", [sha("retired")[:12]])):
            sheet = copy.deepcopy(self.sheet)
            sheet["obsolete"][key] = value
            with self.subTest(key=key), self.assertRaises(canary.QualificationError):
                canary.validate_sheet(sheet)

    def test_dry_run_and_simulation_are_distinct_and_leave_existing_evidence_alone(self):
        sheet = self.write_json("sheet.json", self.sheet)
        for mode, status in (("--dry-run", "planned"), ("--simulate", "passed")):
            output = self.root / mode[2:]
            args = ("--sheet", sheet, "--output", output, "--release", self.sheet["release"], mode)
            result = self.cli("rehearse:cameraagent-silo-canary", *args)
            self.assertEqual(result.returncode, 0, result.stderr)
            summary = json.loads((output / canary.SUMMARY).read_text())
            self.assertEqual(summary, json.loads(result.stdout))
            self.assertEqual((summary["status"], summary["steps"]), (status, list(canary.STEPS)))
            self.assertEqual(set(summary["observations"]), set(canary.STEPS) if status == "passed" else set())
            retry = self.cli("rehearse:cameraagent-silo-canary", *args)
            self.assertNotEqual(retry.returncode, 0)
            self.assertEqual(summary, json.loads((output / canary.SUMMARY).read_text()))

    def test_rehearsal_refuses_a_shared_output_parent_before_creating_evidence(self):
        parent = self.root / "shared"
        parent.mkdir()
        parent.chmod(0o755)
        output = parent / "evidence"
        runner = Mock()
        with self.assertRaisesRegex(canary.QualificationError, "owner-only"):
            canary.rehearse(self.sheet, output, "disposable-driver", runner, release=self.sheet["release"])
        self.assertFalse(output.exists())
        runner.assert_not_called()

    def test_site_or_mismatched_cutover_authorization_invokes_no_driver(self):
        for key, value in (("scope", "site"), ("record", ""), ("hostId", "another-host"), ("newInstance", "unknown")):
            sheet = copy.deepcopy(self.sheet)
            sheet["cutoverAuthorization"][key] = value
            runner = Mock()
            with self.subTest(key=key), self.assertRaises(canary.QualificationError):
                canary.rehearse(sheet, self.root / key, "disposable-driver", runner, release=self.sheet["release"])
            runner.assert_not_called()

    def test_failed_step_never_runs_the_next_command_or_reports_a_pass(self):
        cases = (
            ("identify-disposable", "disposable", False), ("identify-disposable", "daemonId", "other"),
            ("identify-disposable", "provenanceVerified", False), ("identify-disposable", "checksumsVerified", False),
            ("identify-disposable", "sheetSha256", sha("other-census")),
            ("stop-obsolete", "restartEnabled", True), ("reboot-and-check", "obsoleteRunning", True),
            ("reboot-and-check", "cameraHolders", ["previous"]), ("install-held", "admissionHeld", False),
            ("install-held", "admissions", False), ("install-held", "freeBytes", 0),
            ("install-held", "authenticated", False), ("install-held", "catalogs", []),
            ("install-held", "storageBindingId", sha("another-binding")), ("install-held", "releaseProof", {}),
            ("fault-before-resume", "admissions", 1), ("fault-before-resume", "journalAndSpoolChecked", False),
            ("fix-forward-held", "route", "restart-obsolete"), ("resume-and-fault-first-admission", "admissions", 2),
            ("resume-and-fault-first-admission", "writersAtResume", ["old", "new"]),
            ("recover-new-layout", "route", "discard"), ("resume-and-verify", "expiryHeld", False),
            ("resume-and-verify", "centralRequests", 1), ("resume-and-verify", "archiveState", "pending"),
            ("resume-and-verify", "interruptionSeconds", 91), ("resume-and-verify", "currentSkyCaptureId", "old"),
            ("resume-and-verify", "backupRecoveryDaemonId", self.sheet["daemonId"]),
        )
        for target, key, value in cases:
            def change(step, row, fixture):
                if step == target:
                    row[key] = value

            path, runner, calls = self.run_fixture(change)
            with self.subTest(step=target, key=key), self.assertRaises(canary.QualificationError):
                canary.rehearse(self.sheet, path, "simulation", runner, release=self.sheet["release"])
            summary = canary.read_json(path / canary.SUMMARY)
            self.assertEqual((calls[-1], summary["pending"], summary["status"]), (target, target, "refused"))
            self.assertNotIn(target, summary["observations"])
            self.assertEqual(summary["refusedObservation"][key], value)

    def test_reboot_requires_a_different_boot_on_the_same_host(self):
        boot = []

        def change(step, row, fixture):
            if step == "identify-disposable":
                boot.append(row["bootId"])
            elif step == "reboot-and-check":
                row["bootId"] = boot[0]

        path, runner, calls = self.run_fixture(change)
        with self.assertRaisesRegex(canary.QualificationError, "boot identity"):
            canary.rehearse(self.sheet, path, "simulation", runner, release=self.sheet["release"])
        self.assertNotIn("install-held", calls)

    def test_recovers_the_original_durable_bytes_or_stays_fenced(self):
        def change(step, row, fixture):
            if step == "resume-and-fault-first-admission":
                fixture.spool.write_bytes(b"wrong bytes with the same capture identity")

        path, runner, calls = self.run_fixture(change)
        with self.assertRaisesRegex(canary.QualificationError, "sha256"):
            canary.rehearse(self.sheet, path, "simulation", runner, release=self.sheet["release"])
        self.assertEqual(calls[-1], "recover-new-layout")

    def test_retained_exposure_cannot_double_as_the_new_settlement(self):
        def change(step, row, fixture):
            if step == "resume-and-verify":
                row["settled"] = row["retained"]
                row["currentSkyCaptureId"] = row["retained"]["captureId"]
                row["recentRead"] = row["restoredRead"]

        path, runner, _ = self.run_fixture(change)
        with self.assertRaisesRegex(canary.QualificationError, "a newly settled exposure is required"):
            canary.rehearse(self.sheet, path, "simulation", runner, release=self.sheet["release"])

    def test_backup_must_read_the_retained_exact_version(self):
        def change(step, row, fixture):
            if step == "resume-and-verify":
                row["backupRecoveryRead"]["versionId"] = row["settled"]["versionId"]

        path, runner, calls = self.run_fixture(change)
        with self.assertRaisesRegex(canary.QualificationError, "versionId"):
            canary.rehearse(self.sheet, path, "simulation", runner, release=self.sheet["release"])

    def test_mock_executable_driver_protocol_and_cancellation_preserve_checkpoints(self):
        self.sheet["profile"] = "local-plus-archive"
        path, runner, calls = self.run_fixture()
        baseline = canary.rehearse(self.sheet, path, "simulation", runner, release=self.sheet["release"])
        self.write_json("recorded.json", baseline["observations"])
        driver = self.root / "mock-driver"
        driver.write_text("""#!/usr/bin/env python3
import json, sys
from pathlib import Path
row = json.loads(Path(__file__).with_name("recorded.json").read_text())[sys.argv[1]]
request = json.load(sys.stdin)
assert request["sheet"]["daemonId"] == row["daemonId"]
if sys.argv[1] == "recover-new-layout":
    assert "resume-and-fault-first-admission" in request["observations"]
print(json.dumps(row))
""")
        driver.chmod(0o700)
        result = self.cli("rehearse:cameraagent-silo-canary", "--sheet", self.write_json("sheet", self.sheet),
                          "--release", self.sheet["release"], "--output", self.output, "--driver", driver)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(json.loads(result.stdout)["observations"], baseline["observations"])

        def cancel(step, row, fixture):
            if step == "fault-before-resume":
                raise KeyboardInterrupt

        path, runner, calls = self.run_fixture(cancel)
        with self.assertRaises(KeyboardInterrupt):
            canary.rehearse(self.sheet, path, "simulation", runner, release=self.sheet["release"])
        summary = canary.read_json(path / canary.SUMMARY)
        self.assertEqual((summary["status"], summary["pending"]), ("refused", calls[-1]))
        self.assertNotIn("resume-and-fault-first-admission", calls)

    def test_decommission_cli_phases_and_actual_space_delta(self):
        del self.sheet["releaseProof"]["tag"]  # Existing closeout sheets omit the rehearsal-only tag.
        path = self.write_json("sheet", self.sheet)
        observed = self.write_json("observed", self.sheet)
        evidence = self.write_json("evidence", closeout(self.sheet))
        for phase in ("inventory", "pre-purge", "post-purge"):
            args = [] if phase == "inventory" else ["--observed-sheet", observed, "--evidence", evidence]
            result = self.cli("verify:cameraagent-silo-decommission", "--phase", phase, "--sheet", path, *args)
            self.assertEqual(result.returncode, 0, result.stderr)
            row = json.loads(result.stdout)
            self.assertEqual(row["sheetSha256"], canary.validate_sheet(self.sheet))
            if phase == "post-purge":
                self.assertEqual(row["recoveredBytes"], {"fixture-disk": 1024})
        self.assertEqual(json.loads(Path(observed).read_text()), self.sheet)

    def test_purge_requires_site_authorization_and_exact_rechecked_selection(self):
        for group, key, value in ((None, "authorization", None), (None, "confirmInstanceId", "other"),
                                  ("authorization", "operator", ""), ("authorization", "decision", "hold"),
                                  ("authorization", "sheetSha256", sha("another census")),
                                  ("authorization", "instanceId", self.sheet["active"]["instanceId"]),
                                  ("authorization", "action", "rehearse"), ("authorization", "daemonId", "other"),
                                  ("recheck", "obsoleteDisabled", False), ("recheck", "obsoleteRunning", True),
                                  ("recheck", "writers", []), ("recheck", "ownedAllocatedBytes", {"fixture-disk": 0}),
                                  ("recheck", "sheetSha256", sha("stale")), ("recheck", "atUtc", "invalid")):
            evidence = closeout(self.sheet)
            (evidence if group is None else evidence[group])[key] = value
            with self.subTest(group=group, key=key), self.assertRaises(canary.QualificationError):
                canary.verify_decommission(self.sheet, "pre-purge", self.sheet, evidence)
        observed = copy.deepcopy(self.sheet)
        observed["siblings"].append(inventory(self.root, "another"))
        with self.assertRaisesRegex(canary.QualificationError, "recheck differs"):
            canary.verify_decommission(self.sheet, "pre-purge", observed, closeout(self.sheet))

    def test_replayed_removal_checks_and_stale_pre_purge_evidence_fail(self):
        evidence = closeout(self.sheet)
        evidence["authorization"]["atUtc"] = evidence["purge"]["startedUtc"]
        with self.assertRaisesRegex(canary.QualificationError, "recheck predates site authorization"):
            canary.verify_decommission(self.sheet, "pre-purge", self.sheet, evidence)

        evidence = closeout(self.sheet)
        evidence["authorization"]["recheckValidSeconds"] = 1
        for phase in ("pre-purge", "post-purge"):
            with self.subTest(phase=phase), self.assertRaisesRegex(canary.QualificationError, "stale"):
                canary.verify_decommission(self.sheet, phase, self.sheet, evidence)
        evidence = closeout(self.sheet)
        evidence["after"]["settledUtc"] = evidence["recheck"]["atUtc"]
        with self.assertRaisesRegex(canary.QualificationError, "new settlement"):
            canary.verify_decommission(self.sheet, "post-purge", self.sheet, evidence)

    def test_post_purge_requires_the_approved_removal_receipt_and_active_instance(self):
        for group, key, value in (("purge", "instanceId", self.sheet["active"]["instanceId"]),
                                  ("purge", "sheetSha256", sha("other sheet")), ("purge", "inventoryRemoved", False),
                                  ("after", "instanceId", self.sheet["obsolete"]["instanceId"])):
            evidence = closeout(self.sheet)
            evidence[group][key] = value
            with self.subTest(group=group, key=key), self.assertRaisesRegex(
                    canary.QualificationError, f"unexpected {key}"):
                canary.verify_decommission(self.sheet, "post-purge", self.sheet, evidence)

    def test_post_purge_requires_reclaimed_space_and_both_new_layout_reads(self):
        for key, value in (("freeBytes", {"other-disk": 8192}), ("freeBytes", {"fixture-disk": 4096}),
                           ("freeBytes", {"fixture-disk": -1}), ("siblingInventoryIntact", False),
                           ("writers", []), ("settledSequence", 5), ("operationId", "other-removal"),
                           ("ownedAllocatedBytes", {"fixture-disk": 512})):
            evidence = closeout(self.sheet)
            evidence["after"][key] = value
            with self.subTest(key=key), self.assertRaises(canary.QualificationError):
                canary.verify_decommission(self.sheet, "post-purge", self.sheet, evidence)
        for name in ("recentRead", "restoredRead"):
            for key in ("instanceId", "store", "bucket", "key", "versionId", "sha256", "bytes", "captureId"):
                evidence = closeout(self.sheet)
                evidence["after"][name][key] = 999 if key == "bytes" else sha("other")
                with self.subTest(name=name, key=key), self.assertRaises(canary.QualificationError):
                    canary.verify_decommission(self.sheet, "post-purge", self.sheet, evidence)
        evidence = closeout(self.sheet)
        evidence["after"]["settled"] = evidence["recheck"]["retained"]
        with self.assertRaisesRegex(canary.QualificationError, "repeats"):
            canary.verify_decommission(self.sheet, "post-purge", self.sheet, evidence)

    def test_unrelated_free_space_cannot_cover_an_unreclaimed_obsolete_mount(self):
        self.sheet["obsolete"]["mounts"] = [place(self.root, "separate", "second-disk")]
        evidence = closeout(self.sheet)
        evidence["recheck"]["ownedAllocatedBytes"]["second-disk"] = 512
        evidence["recheck"]["freeBytes"]["second-disk"] = 1000
        evidence["after"]["ownedAllocatedBytes"]["second-disk"] = 0
        evidence["after"]["freeBytes"]["second-disk"] = 1000
        with self.assertRaisesRegex(canary.QualificationError, "space recovery"):
            canary.verify_decommission(self.sheet, "post-purge", self.sheet, evidence)
        evidence["after"]["freeBytes"]["second-disk"] += 512
        result = canary.verify_decommission(self.sheet, "post-purge", self.sheet, evidence)
        self.assertEqual(result["recoveredBytes"], {"fixture-disk": 1024, "second-disk": 512})

    def test_duplicate_keys_and_missing_evidence_fail_at_cli(self):
        sheet = self.root / "sheet"
        sheet.write_text('{"obsolete":{},"obsolete":{}}')
        result = self.cli("verify:cameraagent-silo-decommission", "--phase", "inventory", "--sheet", sheet)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("duplicate JSON", result.stderr)
        result = self.cli("verify:cameraagent-silo-decommission", "--phase", "pre-purge",
                          "--sheet", self.write_json("sheet", self.sheet))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("--observed-sheet", result.stderr)
        result = self.cli("verify:cameraagent-silo-decommission", "--phase", "pre-purge",
                          "--sheet", sheet, "--observed-sheet", sheet,
                          "--evidence", self.write_json("evidence", closeout(self.sheet)))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("separately collected", result.stderr)


if __name__ == "__main__":
    unittest.main()
