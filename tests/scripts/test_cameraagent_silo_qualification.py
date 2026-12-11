"""Off-host contract checks for the qualification tool."""

from contextlib import closing, redirect_stderr, redirect_stdout, suppress
import datetime as dt
import errno
import hashlib
from http.cookies import SimpleCookie
import http.server
import io
import json
import os
from pathlib import Path
import socket
import sqlite3
import ssl
import stat
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, call, patch
from urllib.parse import parse_qs
import uuid

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "scripts" / "lib"))

import cameraagent_silo_evidence as evidence
import cameraagent_silo_qualification as qualification
from cameraagent_silo_evidence import (BUDGETS, CADENCE, FORMAT, POWER_LOSS_WINDOWS, SCENARIOS, Ledger, WEEK,
                                      Witness, admissions, fixture, report, verify_publication, witness_lines)
from cameraagent_silo_qualification import arguments, pressure_mount, restore_selection, verified_release
from cameraagent_silo_runtime import (CHILDREN, Commands, Docker, PIN, SILO_MEMORY_LIMIT, QualificationError, S3,
                                     S3StartupError, check_silo, create_file, digest, silo_cgroup_memory)
from wave4_release import BASELINE_TAG

BASELINE_VERSION = BASELINE_TAG[1:]
DEV_VERSION = "0.10.0-dev.3"
PRE_BETA = {"githubProvenance": "unattested-pre-beta", "qualificationMode": "pre-beta-unattested",
            "canarySignOffEligible": False}


def setUpModule():
    # The qualifier accepts canonical paths only. TMPDIR can name a symlink on macOS.
    unittest.enterModuleContext(patch.object(tempfile, "tempdir", str(Path(tempfile.gettempdir()).resolve())))


class FixtureTests(unittest.TestCase):
    def test_scene_uses_bounded_exposure_for_mono_and_bayer_at_every_utc_hour(self):
        for hour in range(24):
            utc = dt.datetime(2026, 3, 20, hour, 30, tzinfo=dt.timezone.utc)
            for color, pixel in ((False, "Mono16"), (True, "BayerRggb16")):
                with self.subTest(utc=utc, pixel=pixel), tempfile.TemporaryDirectory() as parent, \
                        patch.object(qualification.time, "time", return_value=utc.timestamp()), \
                        patch.object(qualification.dt, "datetime", wraps=dt.datetime) as clock:
                    clock.now.return_value = utc
                    config = json.loads(qualification.configure_scene(Path(parent), color, CADENCE).read_text())

                    self.assertEqual(pixel, config["rig"]["sensor"]["pixelFormat"])
                    options = config["module"]["options"]
                    self.assertEqual(color, options.get("asi178Sensor", {}).get("enabled", False))
                    self.assertEqual(not color, options["asi174Sensor"]["enabled"])
                    self.assertEqual("SolarDriven", options["illuminationMode"])
                    self.assertEqual(2.0, options["backgroundElectronsPerSecond"])
                    self.assertFalse(options["renderSolarSystemDisks"])
                    self.assertNotIn("fixedSceneUtc", options)
                    self.assertNotIn("fixedSequenceStartUtc", options)
                    for profile in config["schedule"]["setpointProfiles"]:
                        self.assertEqual(("00:00:00.250", 0, "00:00:20", "MinimumStartInterval"),
                                         (profile["exposure"], profile["gain"], profile["captureInterval"],
                                          profile["cadenceMode"]))
                    pipeline = config["rig"]["pipeline"]
                    self.assertEqual("00:00:20", pipeline["captureInterval"])
                    for regime in ("day", "night"):
                        self.assertEqual("00:00:00.250", pipeline[f"{regime}Exposure"])
                        self.assertEqual(0, pipeline[f"{regime}Gain"])
                        self.assertEqual({"exposure": "00:00:00.250", "gain": 0},
                                         pipeline["envelope"][f"{regime}Defaults"])

    def test_full_fixture_is_two_camera_seven_day_utc_cadence(self):
        rows = list(fixture(1))
        self.assertEqual(2 * 30240, len(rows))
        for camera in ("mono", "color"):
            selected = [r for r in rows if r["camera"] == camera]
            self.assertEqual(list(range(WEEK)), [r["slot"] for r in selected])
            starts = [dt.datetime.fromisoformat(r["utc"]) for r in selected]
            self.assertTrue(all((b - a).total_seconds() == CADENCE for a, b in zip(starts, starts[1:])))
            self.assertEqual(7, len({start.date() for start in starts}))
            self.assertTrue(all(start.utcoffset() == dt.timedelta(0) for start in starts))
            self.assertGreater(len({r["roles"] for r in selected}), 1)
            self.assertLess(len({r["dependency"] for r in selected}), len(selected))

    def test_smoke_fixture_uses_canonical_slots_and_covers_every_day(self):
        scaled = list(fixture(0.0002))
        self.assertEqual(scaled, list(fixture(0.0002)))
        self.assertEqual(7, len({row["utc"][:10] for row in scaled}))
        full = list(fixture(1))
        self.assertTrue(all(row == full[2 * row["slot"] + (row["camera"] == "color")] for row in scaled))

    def test_fixture_file_is_recorded_as_reference_schedule_evidence(self):
        with tempfile.TemporaryDirectory() as parent:
            path = Path(parent) / "fixture.jsonl"
            evidence = qualification.full_fixture(path, 0.0002)
            rows = path.read_text().splitlines()
            self.assertEqual(14, len(rows))
            self.assertEqual({"role": "reference-schedule", "rows": 14, "cadenceSeconds": CADENCE,
                              "sha256": digest(path)}, evidence)

    def test_pre_beta_fixture_rows_carry_the_same_provenance_as_the_report(self):
        with tempfile.TemporaryDirectory() as parent:
            path = Path(parent) / "fixture.jsonl"
            result = qualification.full_fixture(path, 0.0002, labels=PRE_BETA)
            self.assertEqual(digest(path), result["sha256"])
            self.assertEqual(14, len(list(witness_lines(path))))
            self.assertTrue(all(evidence.pre_beta_labels_match(row) for row in witness_lines(path)))


class EvidenceTests(unittest.TestCase):
    def test_ledger_fsync_and_exclusive_create(self):
        with tempfile.TemporaryDirectory() as parent, patch("cameraagent_silo_evidence.os.fsync") as sync:
            path = Path(parent) / "witness.jsonl"
            ledger = Ledger(path)
            try:
                ledger.write({"format": FORMAT, "kind": "header"})
                self.assertGreaterEqual(sync.call_count, 2)
            finally:
                ledger.close()
            self.assertEqual([{"format": FORMAT, "kind": "header"}], list(witness_lines(path)))
            with self.assertRaises(FileExistsError):
                Ledger(path)
            with path.open("a") as output:
                output.write('{"kind":"publication"')
            with self.assertRaisesRegex(QualificationError, "truncated"):
                list(witness_lines(path))

    def test_witness_chain_refuses_middle_record_omission(self):
        with tempfile.TemporaryDirectory() as parent:
            path = Path(parent) / "witness.jsonl"
            chain = Witness(Ledger(path))
            try:
                for ordinal in range(3):
                    chain.write({"value": ordinal})
            finally:
                chain.close()
            self.assertEqual([{"value": ordinal} for ordinal in range(3)], list(Witness.events(path)))
            records = path.read_text().splitlines(keepends=True)
            path.write_text(records[0] + records[2])
            with self.assertRaisesRegex(QualificationError, "sequence or digest chain"):
                list(Witness.events(path))

    def test_power_loss_ignores_only_an_unterminated_bounded_tail(self):
        with tempfile.TemporaryDirectory() as parent:
            path = Path(parent) / "witness.jsonl"
            chain = Witness(Ledger(path))
            chain.write({"kind": "header"})
            chain.write({"kind": "checkpoint"})
            chain.close()
            complete = path.read_bytes()
            truncated = Mock()
            path.write_bytes(complete + b'{"event":"\xc3')
            self.assertEqual([{"kind": "header"}, {"kind": "checkpoint"}],
                             list(Witness.events(path, on_truncated_tail=truncated)))
            truncated.assert_called_once_with()
            truncated.reset_mock()
            first, second = complete.splitlines(keepends=True)
            for corrupt, error in ((first + b'{\n' + second, ValueError),
                                   (first + second.replace(b'checkpoint', b'corrupted'), QualificationError),
                                   (complete + b"x" * 2**20, QualificationError)):
                path.write_bytes(corrupt)
                with self.subTest(error=error), self.assertRaises(error):
                    list(Witness.events(path, on_truncated_tail=truncated))
            truncated.assert_not_called()

    def test_missing_and_failed_evidence_never_recommends_adoption(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            report(root, "release", "arm64", {"commit": "a" * 40},
                   {"admissionMisses": 1, "publicationP95Seconds": 5}, {"clean-local": "pass"})
            document = json.loads((root / "report.json").read_text())
            self.assertEqual("qualification-incomplete", document["decision"])
            self.assertEqual("fail", document["budgets"]["admissionMisses"]["status"])
            self.assertEqual("pass", document["budgets"]["publicationP95Seconds"]["status"])
            self.assertEqual("missing", document["budgets"]["publicationP99Seconds"]["status"])
            self.assertEqual("missing", document["scenarios"]["power-loss"])
            self.assertNotIn(str(root), (root / "report.md").read_text())

    def test_nested_observations_have_scalar_markdown_rows_and_unchanged_json(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            metrics = {"mono": {"restoreWindow": {"admissionMisses": 0, "publicationP99Seconds": None}}}
            report(root, "smoke", "amd64", {}, metrics, {})
            self.assertEqual(metrics, json.loads((root / "report.json").read_text())["observations"])
            rows = (root / "report.md").read_text().splitlines()
            self.assertIn("| mono restoreWindow admissionMisses | 0 |", rows)
            self.assertIn("| mono restoreWindow publicationP99Seconds | missing |", rows)
            self.assertFalse(any(row.startswith("| mono restoreWindow |") for row in rows))


class AggregateEvidenceTests(unittest.TestCase):
    source = {"version": BASELINE_VERSION, "commit": "a" * 40, "imageIndexDigest": "sha256:" + "b" * 64,
              "checksumsSha256": "c" * 64, "githubProvenance": "verified"}
    passing_budgets = {name: limit for name, (_, limit) in BUDGETS.items()}

    def setUp(self):
        parent = tempfile.TemporaryDirectory()
        self.addCleanup(parent.cleanup)
        self.root = Path(parent.name)
        self.addCleanup(os.umask, os.umask(0o077))

    def release_report(self, name, architecture, observations, scenarios, *, mode="release", **source):
        output = self.root / name
        output.mkdir()
        report(output, mode, architecture, {**self.source, **source}, observations, scenarios)
        return output / "report.json"

    def complete_reports(self, **source):
        def make_report(name, arch, observations, scenarios, **fixture_source):
            return self.release_report(name, arch, observations, scenarios, **{**source, **fixture_source})

        budgets = self.passing_budgets.copy()
        supplemental = {name: budgets.pop(name) for name in (
            "catalogRtoSeconds", "primaryLocalRtoSeconds", "primaryArchiveRtoSeconds", "sealedBackupIntervalSeconds",
            "spoolBoundSeconds", "spoolDrainBudgetFraction", "reclaimPendingBudgetFraction", "headroomReserveBytes")}
        mono = {"cameraPixelFormat": "Mono16", "cameraFixtureSha256": "d" * 64}
        bayer = {"cameraPixelFormat": "BayerRggb16", "cameraFixtureSha256": "e" * 64}
        local = {name: "pass" for name in ("clean-local", "concurrent-restores", "switchover", "silo-failure",
                                          "semantic-readiness", "compression-comparison")}
        archive = {"clean-archive": "pass", "degraded-cold-boot": "pass", "same-route-tcp": "pass"}
        reports = {
            "amd64-local": make_report("amd64-local", "amd64", budgets,
                                               {**local, "replacement-restore": "same-daemon-pass"}, **mono),
            "arm64-local": make_report("arm64-local", "arm64", {"replacementSeconds": 8},
                                               local, **mono),
            "pressure-disabled": make_report("pressure-disabled", "amd64", {},
                                                     {"pressure-disabled": "pass"}, **mono),
            "pressure-unreachable": make_report("pressure-unreachable", "amd64", {},
                                                         {"pressure-unreachable": "pass"}, **mono),
            "pressure-full": make_report("pressure-full", "arm64", {},
                                                 {"pressure-full": "pass", "concurrent-restores": "insufficient-overlap"},
                                                 **mono),
            "independent-recovery": make_report("independent-recovery", "arm64", supplemental,
                                                        {"replacement-restore": "pass"}),
        }
        for arch in ("amd64", "arm64"):
            for profile, scenarios, pixel_source in (("archive", archive, mono), ("local-bayer", local, bayer),
                                                      ("archive-bayer", archive, bayer)):
                name = f"{arch}-{profile}"
                reports[name] = make_report(name, arch, {}, scenarios, **pixel_source)
        for window in POWER_LOSS_WINDOWS:
            reports[window] = make_report(window, "arm64", {"recordedFaultWindow": window}, {"power-loss": "pass"})
        return reports

    def aggregate(self, name, paths):
        output = self.root / name
        self.assertEqual(0, qualification.main(["aggregate", "--output", str(output), *map(str, paths)]))
        return json.loads((output / "report.json").read_text())

    def test_offline_help_distinguishes_supplemental_reports_from_wave4_exports(self):
        help_text = {}
        for subcommand in ("aggregate", "export-populated"):
            output = io.StringIO()
            with redirect_stdout(output), self.assertRaises(SystemExit) as stopped:
                qualification.main([subcommand, "--help"])
            self.assertEqual(0, stopped.exception.code)
            help_text[subcommand] = " ".join(output.getvalue().split())
        self.assertIn("Use the same report.json format for independently measured cases.", help_text["aggregate"])
        self.assertIn("matching release source, native architecture, observations, scenarios", help_text["aggregate"])
        self.assertNotIn("blocked or failed manifest", help_text["aggregate"])
        self.assertIn("blocked or failed manifest", help_text["export-populated"])
        self.assertNotIn("independently measured cases", help_text["export-populated"])

    def test_aggregate_reaches_owner_review_with_matching_reports_and_all_fault_windows(self):
        reports = self.complete_reports()
        with patch.object(qualification, "check_root") as check_root:
            result = self.aggregate("combined", reports.values())
        check_root.assert_not_called()
        self.assertEqual("awaiting-product-owner-go-ahead", result["decision"])
        self.assertEqual(self.source, result["source"])
        self.assertEqual(
            {digest(path): json.loads(path.read_text())["source"].get("cameraPixelFormat") for path in reports.values()},
            {item["sha256"]: item["cameraPixelFormat"] for item in result["reports"]})
        self.assertEqual("paired native evidence complete", result["siteChecklist"]["nativeAmd64AndArm64Reports"])
        self.assertEqual("product owner", result["siteChecklist"]["explicitSiteGoAhead"])
        self.assertEqual({window: "pass" for window in POWER_LOSS_WINDOWS}, result["coverage"]["power-loss"])
        self.assertEqual(10, result["budgets"]["replacementSeconds"]["value"])
        markdown = (self.root / "combined/report.md").read_text()
        self.assertIn("| arm64 clean-archive | pass |", markdown)
        self.assertIn("| arm64 BayerRggb16 clean-archive | pass |", markdown)

    def test_pre_beta_aggregate_stays_ineligible_even_with_all_passes(self):
        reports = self.complete_reports(version=DEV_VERSION, **PRE_BETA)
        output = self.root / "pre-beta-aggregate"
        stderr = io.StringIO()
        with redirect_stderr(stderr):
            self.assertEqual(0, qualification.main(["aggregate", "--pre-beta-unattested", "--output", str(output),
                                                    *map(str, reports.values())]))
        data = json.loads((output / "report.json").read_text())
        self.assertEqual("pre-beta-only", data["decision"])
        self.assertEqual("pass", data["scenarios"]["power-loss"])
        self.assertNotIn("siteChecklist", data)
        for key, value in PRE_BETA.items():
            self.assertEqual(value, data[key])
            self.assertEqual(value, data["source"][key])
        self.assertIn("MUST NOT be counted toward #1975 canary sign-off", stderr.getvalue())
        markdown = (output / "report.md").read_text()
        self.assertIn("attested Wave 4 release approved for qualification", markdown.split("## Scenario results")[0])
        self.assertNotIn("## Site decision", markdown)

    def test_pre_beta_reports_require_matching_opt_in_and_cannot_be_exported(self):
        attested = self.release_report("attested", "amd64", {}, {})
        pre_beta = self.release_report("pre-beta", "arm64", {}, {}, version=DEV_VERSION, **PRE_BETA)
        output = self.root / "refused"
        for command, inputs in ((["aggregate"], [attested, pre_beta]),
                                (["aggregate", "--pre-beta-unattested"], [pre_beta, attested]),
                                (["export-populated"], [pre_beta])):
            with self.subTest(command=command), redirect_stderr(io.StringIO()), \
                    self.assertRaisesRegex(QualificationError, "qualification mode"):
                qualification.main([*command, "--output", str(output), *map(str, inputs)])
            self.assertFalse(output.exists())

        data = json.loads(pre_beta.read_text())
        data["canarySignOffEligible"] = True
        pre_beta.write_text(json.dumps(data))
        with self.assertRaisesRegex(QualificationError, "qualification mode"):
            evidence.aggregate_reports(output, [pre_beta], pre_beta_unattested=True)
        self.assertFalse(output.exists())

    def test_report_generation_rejects_partial_pre_beta_labels(self):
        with self.assertRaisesRegex(QualificationError, "inconsistent pre-beta qualification labels"):
            report(self.root, "release", "amd64", {"version": DEV_VERSION, "githubProvenance": "unattested-pre-beta"}, {}, {})
        self.assertFalse((self.root / "report.json").exists())

    def test_pressure_or_archive_reports_cannot_supply_clean_local_coverage(self):
        reports = self.complete_reports()
        for scenario in ("pressure-unreachable", "pressure-full", "pressure-disabled", "clean-archive"):
            with self.subTest(scenario=scenario):
                paths = []
                for name, path in reports.items():
                    if "-local" not in name:
                        paths.append(path)
                        continue
                    run = json.loads(path.read_text())
                    paths.append(self.release_report(f"{name}-{scenario}", run["architecture"], run["observations"],
                                                     {**run["scenarios"], scenario: "pass"}, **run["source"]))
                result = self.aggregate(f"only-{scenario}", paths)
                self.assertEqual("qualification-incomplete", result["decision"])
                self.assertEqual("pass", result["scenarios"][scenario])
                self.assertEqual("missing", result["scenarios"]["clean-local"])
                for arch in ("amd64", "arm64"):
                    self.assertEqual("missing", result["coverage"][arch]["clean-local"])
                    self.assertEqual("pass", result["coverage"][arch]["clean-archive"])
                self.assertTrue(all(budget["status"] == "pass" for budget in result["budgets"].values()))

    def test_aggregate_requires_mono_and_bayer_on_each_architecture(self):
        reports = self.complete_reports()
        for bayer_arches in ((), ("amd64",), ("arm64",)):
            with self.subTest(bayer_arches=bayer_arches):
                paths = [path for name, path in reports.items()
                         if not name.endswith("-bayer") or name.split("-")[0] in bayer_arches]
                result = self.aggregate("bayer-on-" + "-".join(bayer_arches or ("neither",)), paths)
                self.assertEqual("qualification-incomplete", result["decision"])
                self.assertTrue(all(status == "pass" for status in result["scenarios"].values()))
                self.assertTrue(all(budget["status"] == "pass" for budget in result["budgets"].values()))
                for arch in ("amd64", "arm64"):
                    coverage = result["cameraPixelFormatCoverage"][arch]
                    self.assertEqual({"clean-local": "pass", "clean-archive": "pass"}, coverage["Mono16"])
                    status = "pass" if arch in bayer_arches else "missing"
                    self.assertEqual({"clean-local": status, "clean-archive": status}, coverage["BayerRggb16"])

    def test_passing_bayer_pressure_report_cannot_supply_missing_bayer_clean_profile(self):
        reports = self.complete_reports()
        reports.pop("arm64-local-bayer")
        reports["bayer-pressure"] = self.release_report("bayer-pressure", "arm64", {}, {"pressure-full": "pass"},
                                                        cameraPixelFormat="BayerRggb16")
        result = self.aggregate("combined", reports.values())
        self.assertEqual("qualification-incomplete", result["decision"])
        self.assertEqual("pass", result["coverage"]["arm64"]["clean-local"])
        self.assertEqual({"clean-local": "missing", "clean-archive": "pass"},
                         result["cameraPixelFormatCoverage"]["arm64"]["BayerRggb16"])

    def test_single_release_report_with_all_passing_checks_stays_incomplete(self):
        path = self.release_report("one", "amd64", {**self.passing_budgets, "recordedFaultWindow": "admission"},
                                   dict.fromkeys(SCENARIOS, "pass"), cameraPixelFormat="Mono16")
        result = self.aggregate("combined", [path])
        self.assertEqual("qualification-incomplete", result["decision"])
        self.assertEqual("requires paired evidence", result["siteChecklist"]["nativeAmd64AndArm64Reports"])
        self.assertTrue(all(budget["status"] == "pass" for budget in result["budgets"].values()))

    def test_aggregate_rejects_the_same_file_and_byte_identical_copies(self):
        native = self.release_report("native", "amd64", {}, {}, cameraPixelFormat="Mono16")
        copied = self.root / "copy.json"
        copied.write_bytes(native.read_bytes())
        for name, duplicate in (("same-file", native), ("same-bytes", copied)):
            with self.subTest(name=name):
                with self.assertRaisesRegex(QualificationError, "duplicate report"):
                    self.aggregate(name, [native, duplicate])
                self.assertFalse((self.root / name).exists())

    def test_missing_native_profile_fault_window_or_independent_recovery_stays_incomplete(self):
        reports = self.complete_reports()
        reports["without-window"] = self.release_report("without-window", "arm64", {}, {"power-loss": "pass"})
        for omitted, coverage, scenario in (
                (("arm64-archive", "arm64-archive-bayer"), ("arm64", "clean-archive"), None),
                (("group-commit",), ("power-loss", "group-commit"), ("power-loss", "missing")),
                (("independent-recovery",), None, ("replacement-restore", "same-daemon-pass"))):
            with self.subTest(omitted=omitted):
                result = self.aggregate("without-" + omitted[0], [path for name, path in reports.items() if name not in omitted])
                self.assertEqual("qualification-incomplete", result["decision"])
                if coverage:
                    group, name = coverage
                    self.assertEqual("missing", result["coverage"][group][name])
                if scenario:
                    name, status = scenario
                    self.assertEqual(status, result["scenarios"][name])
        single = self.aggregate("one-architecture", [reports["amd64-local"], reports["amd64-archive"]])
        self.assertEqual("qualification-incomplete", single["decision"])
        self.assertEqual("missing", single["budgets"]["primaryArchiveRtoSeconds"]["status"])

    def test_aggregate_keeps_budget_and_scenario_failures_from_other_runs(self):
        reports = self.complete_reports()
        failed = self.release_report("failed", "amd64", {"replacementSeconds": 11, "restoreHourMbps": 654},
                                     {"concurrent-restores": "outside-budget", "pressure-full": "below-reclamation-budget"})
        result = self.aggregate("combined", [failed, *reports.values()])
        self.assertEqual("qualification-incomplete", result["decision"])
        self.assertEqual(("fail", 11), tuple(result["budgets"]["replacementSeconds"][key] for key in ("status", "value")))
        self.assertEqual(("fail", 654), tuple(result["budgets"]["restoreHourMbps"][key] for key in ("status", "value")))
        self.assertEqual("fail", result["scenarios"]["concurrent-restores"])
        self.assertEqual("fail", result["scenarios"]["pressure-full"])

    def test_aggregate_refuses_smoke_and_release_identity_mismatch_before_writing(self):
        native = self.release_report("native", "amd64", {}, {})
        for path, error in (
                (self.release_report("smoke", "arm64", {}, {}, mode="smoke"), "native release reports"),
                (self.release_report("different", "arm64", {}, {}, checksumsSha256="d" * 64), "different releases"),
                (self.release_report("unverified", "arm64", {}, {}, githubProvenance="absent"), "attested release")):
            with self.subTest(path=path.name, error=error), self.assertRaisesRegex(QualificationError, error):
                self.aggregate("combined", [native, path])
            self.assertFalse((self.root / "combined").exists())


class ExactReadTests(unittest.TestCase):
    def setUp(self):
        self.s3 = Mock(bucket="disposable-bucket")
        checksum = "a" * 64

        def locator(key, version):
            return {"bucket": self.s3.bucket, "key": key, "versionId": version}

        self.manifest = dict(locator=locator("m/group/r1.json", "manifest-version"), length=3, sha256=checksum)
        self.member = dict(locator=locator("p/full/raw", "raw-version"), length=5, sha256=checksum, required=True)
        self.record = {"type": "publish", "groupId": "g", "revisionId": "r1", "groupKind": "capture",
                       "manifest": self.manifest, "members": [self.member]}
        self.row = {"groupId": "g", "revisionId": "r1", "groupKind": "capture", "generation": 1,
                    "sequence": 2, "ordinal": 0,
                    "segment": {**locator("j/g000001/000000000002.json", "segment-version"), "sha256": checksum},
                    "objects": [{**obj["locator"], "length": obj["length"], "sha256": obj["sha256"]}
                                for obj in (self.manifest, self.member)]}
        self.segment = {"generation": 1, "sequence": 2, "records": [self.record]}
        self.s3.verify.side_effect = [(8, self.segment), (3, {"groupId": "g", "revisionId": "r1"}), (5, None)]

    def test_verifies_commit_manifest_and_original_member(self):
        self.assertEqual(16, verify_publication(self.s3, self.row))
        self.assertEqual(["segment-version", "manifest-version", "raw-version"],
                         [call.args[0]["versionId"] for call in self.s3.verify.call_args_list])

    def test_detects_missing_member_or_version_substitution(self):
        self.row["objects"][1]["versionId"] = "later-version"
        with self.assertRaisesRegex(QualificationError, "committed exact locators"):
            verify_publication(self.s3, self.row)
        self.assertEqual(1, self.s3.verify.call_count)

    def test_detects_partial_group(self):
        self.row["objects"].pop()
        with self.assertRaisesRegex(QualificationError, "committed exact locators"):
            verify_publication(self.s3, self.row)

    def test_refuses_a_locator_outside_the_bound_bucket(self):
        self.row["objects"][0]["bucket"] = "unrelated-bucket"
        with self.assertRaisesRegex(QualificationError, "invalid exact locator"):
            verify_publication(self.s3, self.row)
        self.s3.verify.assert_not_called()


class DockerRuntimeTests(unittest.TestCase):
    def test_failed_docker_retains_verb_and_error_without_credentials_or_arguments(self):
        with tempfile.TemporaryDirectory() as parent:
            docker = Path(parent) / "docker"
            docker.write_text("""#!/bin/sh
printf '%s\n' 'Error response from daemon: permission denied opening the mount' \
    'MINIO_ROOT_PASSWORD=do-not-print' \
    'Authorization: Bearer hidden-token' \
    '"SecretKey": "quoted-secret"' \
    '{"secretKey":"object-secret"}' \
    'Get "https://user:private@registry.example/image?X-Amz-Signature=private-signature": refused' >&2
exit 125
""")
            docker.chmod(0o700)
            with self.assertRaisesRegex(QualificationError, "docker container start failed \\(exit 125\\)") as failure:
                Commands(10).run([str(docker), "container", "start", "argument-secret"])
        error = str(failure.exception)
        self.assertIn("permission denied opening the mount", error)
        self.assertIn("registry.example/image?[redacted]", error)
        self.assertIn("[redacted Docker stderr line]", error)
        self.assertEqual(4, error.count("[redacted Docker stderr line]"))
        for value in ("do-not-print", "hidden-token", "quoted-secret", "object-secret",
                      "private-signature", "user:private", "argument-secret"):
            self.assertNotIn(value, error)

    def test_failed_docker_event_query_names_the_verb(self):
        with tempfile.TemporaryDirectory() as parent:
            docker = Path(parent) / "docker"
            docker.write_text("#!/bin/sh\nexit 1\n")
            docker.chmod(0o700)
            with self.assertRaisesRegex(QualificationError, r"^docker events failed \(exit 1\)$"):
                Commands(10).run([str(docker), "events"])

    def test_cgroup_v2_memory_and_oom_counters_require_installer_limit_and_container_identity(self):
        identity = "a" * 64
        name = f"docker-{identity}.scope"
        item = {"Id": identity, "State": {"Pid": 42, "OOMKilled": False}, "HostConfig": {"Memory": SILO_MEMORY_LIMIT}}
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            process = root / "proc/42"
            process.mkdir(parents=True)
            (process / "cgroup").write_text(f"0::/system.slice/{name}\n")
            cgroups = root / "sys"
            scope = cgroups / "system.slice" / name
            scope.mkdir(parents=True)
            (scope / "memory.max").write_text(f"{SILO_MEMORY_LIMIT}\n")
            (scope / "memory.current").write_text("900000000\n")
            (scope / "memory.stat").write_text("anon 1000\nfile 800000000\nfile_dirty 42\nfile_writeback 9\n")
            (scope / "memory.events").write_text("max 317\noom 2\noom_kill 1\n")
            measured = silo_cgroup_memory(item, proc=process.parent, cgroups=cgroups)
            with patch.object(Path, "read_text", side_effect=ProcessLookupError(errno.ESRCH, "exited")):
                self.assertIsNone(silo_cgroup_memory(item, proc=process.parent, cgroups=cgroups))
            self.assertEqual(900000000, measured["currentBytes"])
            self.assertEqual(800000000, measured["fileBytes"])
            self.assertEqual({"max": 317, "oom": 2, "oom_kill": 1}, measured["events"])
            with self.assertRaisesRegex(QualificationError, "shipped 1 GiB"):
                silo_cgroup_memory({**item, "HostConfig": {"Memory": 2 * SILO_MEMORY_LIMIT}},
                                   proc=process.parent, cgroups=cgroups)
            (process / "cgroup").write_text("0::/system.slice/another-container.scope\n")
            with self.assertRaisesRegex(QualificationError, "matching cgroup"):
                silo_cgroup_memory(item, proc=process.parent, cgroups=cgroups)


class BayerSeedTests(unittest.TestCase):
    def test_memory_sampler_can_close_before_thread_start(self):
        with tempfile.TemporaryDirectory() as parent:
            monitor = qualification.SiloMemorySamples(Mock(), Path(parent) / "memory.jsonl")
            monitor.close()
            self.assertTrue(monitor.stop.is_set())

    def test_oom_events_survive_cgroup_exit_and_are_deduplicated(self):
        with tempfile.TemporaryDirectory() as parent:
            docker = Mock(project="disposable")
            identity = "4" * 64
            docker.run.return_value = f"{identity} 1250000000\n"
            ledger = Path(parent) / "memory.jsonl"
            monitor = qualification.SiloMemorySamples(docker, ledger)
            monitor.since_ns = 1_000_000_000
            with patch.object(qualification.time, "time_ns", side_effect=[1_250_000_000, 1_500_000_000]):
                monitor.record_oom_events()
                monitor.record_oom_events()
            monitor.ledger.close()
            sample = json.loads(ledger.read_text())
            self.assertEqual({"kind": "docker-oom", "containerId": identity, "unixTimeNs": 1250000000}, sample)
            self.assertEqual(1, monitor.result()["dockerOomEvents"])
            self.assertIn("container=disposable-silo", docker.run.call_args.args)

    def test_campaign_starts_cgroup_sampling_before_install_and_fails_on_oom(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            root = base / "run"
            socket_path = base / "docker.sock"
            socket_path.touch()
            binary = base / "seed.dll"
            binary.touch()
            memory = Mock(samples=1, error=None)
            memory.result.return_value = {"samples": 12, "peakBytes": 2**30, "cgroupGenerationsWithOom": 1,
                                          "dockerOomEvents": 1, "error": None}
            archive = Mock()
            docker = Mock()
            docker.native_arch.return_value = "amd64"
            sha = "3" * 40
            runner = Mock(deadline=time.monotonic() + 60)
            runner.run.return_value = sha + "\n"
            agent = Mock()
            state = {"source": {"cameraPixelFormat": "BayerRggb16"}}

            def install(*_args):
                memory.start.assert_called_once()
                return agent, "silo", 0, {}, {}, state, "app", archive

            def measure(*args, after_history, **_kwargs):
                self.assertEqual(18, args[5])
                after_history("capture")
                return {"admissionMisses": 0, "archiveCatchUpWindow": {"admissionMisses": 0}, "restoreWindow": {}}, {}, {}

            output = base / "evidence"
            args = ["--root", str(root), "--output", str(output), "--docker-socket", str(socket_path),
                    "--release-dir", "release", "--commit", sha, "--camera-config", "fixture",
                    "--archive-profile", "archive", "--synthetic-bayer-seeder", str(binary)]
            with patch.multiple(qualification, Commands=Mock(return_value=runner), Docker=Mock(return_value=docker),
                                check_root=Mock(return_value=root), full_fixture=Mock(return_value={}),
                                SiloMemorySamples=Mock(return_value=memory), install_release=Mock(side_effect=install),
                                measure_trial=Mock(side_effect=measure), seed_bayer_archive=Mock(),
                                compare_compression=Mock(), measure_capture_window=Mock(return_value=(
                                    {"archiveRestoreWindows": {}}, {"admissionMisses": 0})),
                                ResourceSamples=Mock(return_value=Mock(metrics=Mock(return_value={}))), cleanup_run=Mock()):
                with self.assertRaisesRegex(QualificationError, "recorded an OOM event"):
                    qualification.main(args)
                qualification.seed_bayer_archive.assert_called_once()
            memory.close.assert_called_once()
            self.assertTrue(any(json.loads(row).get("cgroupGenerationsWithOom") == 1
                                for row in (output / "events.jsonl").read_text().splitlines()))

    def test_seed_checks_real_write_intervals_and_restarts_writer(self):
        for interval in (1999, 2000):
            with self.subTest(interval=interval), tempfile.TemporaryDirectory() as parent:
                root = Path(parent)
                binary = root / "seeder.dll"
                binary.write_bytes(b"fixture")
                agent = Mock(raw=root / "raw")
                agent.s3.host = "192.0.2.4"
                docker, ledger = Mock(), Mock()

                def seed(_argv, *, seconds, log):
                    for i in range(3):
                        log.write(json.dumps({"size": 32 * 2**20, "capture": str(i), "writeStartedMs": i * interval}) + "\n")

                docker.command.run.side_effect = seed
                with patch.object(qualification, "BAYER_SEED_CAPTURES", 3), \
                        patch.object(qualification.Archive, "receipt", return_value=True), \
                        patch.object(qualification.Archive, "status", return_value={"backlogCount": 0}):
                    if interval == 2000:
                        qualification.seed_bayer_archive(docker, "app", agent, binary, root, ledger)
                        self.assertEqual(2000, ledger.write.call_args.args[0]["minimumObservedWriteIntervalMs"])
                    else:
                        with self.assertRaisesRegex(QualificationError, "exceeded their paced rate"):
                            qualification.seed_bayer_archive(docker, "app", agent, binary, root, ledger)
                self.assertEqual([call("container", "stop", "app", seconds=60),
                                  call("container", "start", "app", seconds=60)], docker.run.call_args_list)
                self.assertEqual(["dotnet", str(binary), str(agent.raw), "192.0.2.4", "2"],
                                 docker.command.run.call_args.args[0])


class StartupTests(unittest.TestCase):
    def exact_read(self, status=200, *, version="v1", payload=b"capture", code=None):
        response = Mock(status=status)
        headers = {"x-amz-version-id": version, "x-minio-error-code": code}
        response.getheader.side_effect = headers.get
        response.read.side_effect = io.BytesIO(payload).read
        return Mock(), response

    def exact_locator(self):
        return {"bucket": "fixture", "key": "p/witness", "versionId": "v1", "length": 7,
                "sha256": hashlib.sha256(b"capture").hexdigest()}

    def test_s3_open_uses_https_context_and_a_bracketed_ipv6_host_header(self):
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        store = S3("::1", 443, "fixture", "example", "secret", tls_context=context)
        with patch.object(qualification.http.client, "HTTPSConnection") as connect, \
                patch.object(qualification.http.client, "HTTPConnection") as plain_connect:
            connection, response = store.open("GET", "p/witness", version="v1", timeout=7)

        connect.assert_called_once_with("::1", 443, timeout=7, context=context)
        plain_connect.assert_not_called()
        self.assertIs(connect.return_value, connection)
        self.assertIs(connection.getresponse.return_value, response)
        connection.request.assert_called_once()
        self.assertEqual(("GET", "/fixture/p/witness?versionId=v1"), connection.request.call_args.args)
        self.assertEqual("[::1]:443", connection.request.call_args.kwargs["headers"]["host"])

    def test_exact_read_recovery_retries_only_transient_startup_failures(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        reads = [self.exact_read(503, version=None, payload=b""),
                 self.exact_read(429, version=None, payload=b"<Error xmlns='urn:s3'><Code>SlowDown</Code></Error>"),
                 self.exact_read(503, version=None, code="ServiceUnavailable"),
                 self.exact_read(503, version=None, code="XMinioIAMNotInitialized"), self.exact_read()]
        with patch.object(store, "open", side_effect=[ConnectionRefusedError(), *reads]) as request, \
                patch.object(qualification.time, "sleep") as sleep:
            self.assertEqual((7, None), store.verify(self.exact_locator(), recovery_deadline=time.monotonic() + 2))
        self.assertEqual(6, request.call_count)
        self.assertEqual(5, sleep.call_count)
        for request_call in request.call_args_list:
            self.assertEqual(("GET", "p/witness"), request_call.args)
            self.assertEqual({"version": "v1"}, request_call.kwargs)
        for connection, _ in reads:
            connection.close.assert_called_once()

    def test_healthy_exact_read_uses_full_socket_timeout_with_one_ms_left(self):
        clock = Mock()
        clock.monotonic.return_value = 0

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                time.sleep(.03)
                clock.monotonic.return_value = .03
                with suppress(BrokenPipeError, ConnectionResetError):
                    self.send_response(200)
                    self.send_header("Content-Length", "7")
                    self.send_header("x-amz-version-id", "v1")
                    self.end_headers()
                    self.wfile.write(b"capture")

            def log_message(self, *_args):
                pass

        with http.server.HTTPServer(("127.0.0.1", 0), Handler) as server:
            host, port = server.server_address
            store = S3(host, port, "fixture", "example", "secret")
            thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": .01})
            thread.start()
            try:
                with patch("cameraagent_silo_runtime.time", clock), \
                        patch("cameraagent_silo_runtime.http.client.HTTPConnection",
                              wraps=qualification.http.client.HTTPConnection) as connect:
                    self.assertEqual((7, None), store.verify(self.exact_locator(), recovery_deadline=.001))
                connect.assert_called_once_with(host, port, timeout=10)
                clock.sleep.assert_not_called()
            finally:
                server.shutdown()
                thread.join()

    def test_exact_read_body_interruptions_are_reported_and_can_retry(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        failures = (TimeoutError(), ConnectionResetError(), ConnectionAbortedError(), BrokenPipeError(),
                    qualification.http.client.IncompleteRead(b"cap", 4))
        for deadline, failure in ((deadline, failure) for deadline in (None, 1) for failure in failures):
            name = type(failure).__name__
            with self.subTest(deadline=deadline, failure=name):
                connection, response = self.exact_read()
                response.read.side_effect = [b"cap", failure]
                retry_connection, retry_response = self.exact_read()
                with patch.object(store, "open", side_effect=[(connection, response),
                                                              (retry_connection, retry_response)]) as request, \
                        patch("cameraagent_silo_runtime.time") as clock:
                    clock.monotonic.return_value = 0
                    if deadline is None:
                        with self.assertRaisesRegex(S3StartupError, rf"HTTP=200 .*returnedVersionId='v1' \({name}\)"):
                            store.verify(self.exact_locator())
                        request.assert_called_once()
                        clock.sleep.assert_not_called()
                    else:
                        self.assertEqual((7, None), store.verify(self.exact_locator(), recovery_deadline=deadline))
                        self.assertEqual(2, request.call_count)
                        clock.sleep.assert_called_once_with(.2)
                        retry_connection.close.assert_called_once()
                connection.close.assert_called_once()

    def test_exact_read_keeps_terminal_http_version_and_integrity_diagnostics(self):
        for status, code, returned, payload in (
                (404, "NoSuchKey", None, b"<Error><Code>NoSuchKey</Code></Error>"),
                (404, "NoSuchVersion", None, b"<Error><Code>NoSuchVersion</Code></Error>"),
                (503, "NoSuchVersion", None, b"<Error><Code>NoSuchVersion</Code></Error>"),
                (403, "AccessDenied", None, b"non-XML"),
                (200, None, "v2", b"capture"),
                (200, None, "v1", b"corrupt"),
                (200, None, "v1", b"")):
            with self.subTest(status=status, code=code, version=returned, payload=payload):
                store = S3("localhost", 9000, "fixture", "example", "secret")
                connection, response = self.exact_read(status, version=returned, payload=payload,
                                                       code=code if status == 403 else None)
                with patch.object(store, "open", return_value=(connection, response)) as request, \
                        patch.object(qualification.time, "sleep") as sleep, \
                        self.assertRaises(QualificationError) as failure:
                    store.verify(self.exact_locator(), recovery_deadline=time.monotonic() + 2)
                for detail in ("key='p/witness'", "requestedVersionId='v1'", f"HTTP={status}",
                               f"s3Code={code!r}", f"returnedVersionId={returned!r}"):
                    self.assertIn(detail, str(failure.exception))
                if status == 200 and returned == "v1":
                    self.assertIn("unequal SHA-256 or length", str(failure.exception))
                request.assert_called_once()
                connection.close.assert_called_once()
                sleep.assert_not_called()

    def test_exact_read_preserves_last_startup_error_without_retry_budget(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        for deadline in (None, 0, .1):
            with self.subTest(deadline=deadline):
                connection, response = self.exact_read(503, version=None, code="XMinioServerNotInitialized")
                with patch.object(store, "open", return_value=(connection, response)) as request, \
                        patch.object(qualification.time, "monotonic", side_effect=[0, deadline]), \
                        patch.object(qualification.time, "sleep") as sleep, \
                        self.assertRaisesRegex(S3StartupError, "HTTP=503 s3Code='XMinioServerNotInitialized'"):
                    store.verify(self.exact_locator(), recovery_deadline=deadline)
                request.assert_called_once_with("GET", "p/witness", version="v1")
                connection.close.assert_called_once()
                self.assertEqual([call(.1)] if deadline else [], sleep.call_args_list)

    def test_s3_retries_initialization_503_and_closes_each_connection(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        early = Mock(status=503)
        early.read.return_value = b"<Error><Code>XMinioServerNotInitialized</Code></Error>"
        ready = Mock(status=200)
        ready.read.return_value = b""
        ready.getheader.return_value = "version"
        first, second = Mock(), Mock()
        with patch.object(store, "open", side_effect=[(first, early), (second, ready)]) as request, \
                patch("cameraagent_silo_runtime.time.sleep") as sleep:
            self.assertEqual((b"", "version"), store.request("PUT", "sample", body=b"bytes"))
        self.assertEqual([call("PUT", "sample", body=b"bytes")] * 2, request.call_args_list)
        sleep.assert_called_once_with(.25)
        first.close.assert_called_once()
        second.close.assert_called_once()

    def test_persistent_iam_initialization_fails_at_recovery_deadline(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        now = 10.0
        attempts = []

        def initialize(*_args, **_kwargs):
            attempts.append(now)
            return self.exact_read(503, version=None, payload=b"<Error><Code>XMinioIAMNotInitialized</Code></Error>")

        def advance(seconds):
            nonlocal now
            now += seconds

        with patch.object(store, "open", side_effect=initialize), \
                patch.multiple(qualification.time, monotonic=lambda: now, sleep=advance), \
                self.assertRaisesRegex(S3StartupError, "HTTP=503 s3Code='XMinioIAMNotInitialized'"):
            store.verify(self.exact_locator(), recovery_deadline=10.45)
        self.assertEqual(3, len(attempts))
        self.assertAlmostEqual(10.45, now)
        self.assertLess(attempts[-1], now)

    def test_s3_does_not_retry_other_503s(self):
        store = S3("localhost", 9000, "fixture", "example", "secret")
        response = Mock(status=503)
        response.read.return_value = b"<Error><Code>SlowDown</Code></Error>"
        with patch.object(store, "open", return_value=(Mock(), response)) as request, \
                self.assertRaisesRegex(QualificationError, "HTTP 503"):
            store.request("PUT", "sample", body=b"bytes")
        request.assert_called_once()

    def test_store_waits_on_minio_readiness(self):
        client = Mock()
        client.getresponse.side_effect = [Mock(status=503), Mock(status=200)]
        with patch.object(qualification.http.client, "HTTPConnection", return_value=client), \
                patch.object(qualification.time, "sleep"):
            qualification.wait_store("localhost", 9000)
        self.assertEqual([call("GET", "/minio/health/ready")] * 2, client.request.call_args_list)
        self.assertEqual(2, client.close.call_count)

    def test_store_health_is_insufficient_until_authenticated_versioning_succeeds(self):
        client = Mock()
        client.getresponse.return_value.status = 200
        store = S3("localhost", 9000, "fixture", "example", "secret")
        for persistent in (False, True):
            now = 0
            connection, initializing = self.exact_read(503, version=None, code="XMinioIAMNotInitialized")
            ready = Mock(status=200)
            ready.read.return_value = b"<VersioningConfiguration><Status>Enabled</Status></VersioningConfiguration>"

            def read_bucket(*args, **kwargs):
                self.assertEqual(("GET", ""), args)
                self.assertEqual({"versioning": ""}, kwargs["query"])
                self.assertLessEqual(kwargs["timeout"], .5 - now)
                return connection, initializing if persistent or now < .2 else ready

            def advance(seconds):
                nonlocal now
                now += seconds

            with self.subTest(persistent=persistent), patch.object(store, "open", side_effect=read_bucket) as request, \
                    patch.object(qualification.http.client, "HTTPConnection", return_value=client), \
                    patch.multiple(qualification.time, monotonic=lambda: now, sleep=advance):
                if persistent:
                    with self.assertRaisesRegex(QualificationError, "authenticated bucket readiness"):
                        qualification.wait_store("localhost", 9000, deadline=.5, s3=store)
                    self.assertEqual(.5, now)
                    self.assertEqual(3, request.call_count)
                else:
                    qualification.wait_store("localhost", 9000, deadline=.5, s3=store)
                    self.assertEqual(.2, now)
                    self.assertEqual(2, request.call_count)

    def test_store_fails_fast_on_permanent_authenticated_readiness_errors(self):
        client = Mock()
        client.getresponse.return_value.status = 200
        store = S3("localhost", 9000, "fixture", "example", "secret")
        for status, code in ((403, "AccessDenied"), (503, "UnknownServiceError")):
            payload = f"<Error><Code>{code}</Code></Error>".encode()
            connection, refusal = self.exact_read(status, version=None, payload=payload)
            with self.subTest(status=status, code=code), \
                    patch.object(store, "open", return_value=(connection, refusal)) as request, \
                    patch.object(qualification.http.client, "HTTPConnection", return_value=client), \
                    patch.object(qualification.time, "sleep") as sleep, \
                    self.assertRaisesRegex(QualificationError, f"HTTP {status} s3Code='{code}'"):
                qualification.wait_store("localhost", 9000, s3=store)
            request.assert_called_once()
            self.assertEqual(("GET", ""), request.call_args.args)
            self.assertEqual({"versioning": ""}, request.call_args.kwargs["query"])
            sleep.assert_not_called()
            connection.close.assert_called_once()

    def test_agent_waits_for_local_silo_health_even_when_first_boot_is_queryable(self):
        with tempfile.TemporaryDirectory() as parent:
            agent = qualification.Agent(Path(parent), 1, "token", Mock())
            agent.catalog.parent.mkdir()
            agent.catalog.touch()
            health = lambda state: json.dumps({"checks": [{"name": "silo-storage", "status": state}]})
            with patch.object(agent, "api", side_effect=[
                (200, '{"version":1}'), (503, health("Unhealthy")),
                (200, '{"version":1}'), (503, health("Healthy")),
            ]), patch.object(qualification.time, "sleep") as sleep:
                self.assertEqual({"version": 1}, qualification.retry(agent.ready, 5, "not ready"))
            sleep.assert_called_once()

    def test_first_resume_retries_only_transient_failure(self):
        agent = Mock()
        agent.api.side_effect = [(503, b""), (409, b"refused")]
        route = qualification.LIFECYCLE + "/first-resume"
        payload = {"expectedVersion": 2, "firstBootId": "fixture"}
        with patch.object(qualification.time, "sleep"):
            self.assertEqual((409, b"refused"), qualification.startup_post(agent, route, payload))
        self.assertEqual([call(route, method="POST", payload=payload, bounded=5)] * 2, agent.api.call_args_list)

    def test_restore_plan_retries_after_restart(self):
        agent = Mock()
        obj = {"version": {"tier": "local", "versionId": "exact"}, "bytes": 5, "inputs": [], "state": "transfer-ready"}
        plans = [{"page": {"position": i}, "next": {"position": 2} if i == 1 else None,
                  "publications": [{"groupId": str(i), "revisionId": "1"}],
                  "selectionSha256": "selection", "availabilitySha256": "availability", "objects": [obj]} for i in (1, 2)]
        batches = [dict(state="complete", availabilityChanged=False, next=plan["next"], objects=[
            {**obj, "state": "verified", "reused": False}]) for plan in plans]
        agent.api.side_effect = [(503, b""), (200, json.dumps(plans[0])), (200, json.dumps(batches[0])),
                                 (503, b""), (200, json.dumps(plans[0])),
                                 (200, json.dumps(plans[1])), (200, json.dumps(batches[1]))]
        restart = Mock()
        with patch.object(qualification.time, "sleep"):
            result = restore_selection(agent, {"captureId": "fixture"}, after_page=restart)
        restart.assert_called_once()
        self.assertEqual((2, 10), (result["pages"], result["verifiedBytes"]))

    def test_wait_healthy_retries_starting_until_healthy(self):
        docker = Mock()
        docker.inspect.side_effect = [
            {"State": {"Running": True, "Health": {"Status": "starting"}}},
            {"State": {"Running": True, "Health": {"Status": "starting"}}},
            {"State": {"Running": True, "Health": {"Status": "healthy"}}},
        ]
        with patch.object(qualification.time, "sleep") as sleep:
            qualification.wait_healthy(docker, "app", 30, "app never healthy")
        self.assertEqual([("container", "app")] * 3, [entry.args for entry in docker.inspect.call_args_list])
        for entry in docker.inspect.call_args_list:
            self.assertGreater(entry.kwargs["seconds"], 0)
            self.assertLessEqual(entry.kwargs["seconds"], 30)
        self.assertEqual(2, sleep.call_count)

    def test_wait_healthy_accepts_running_container_without_healthcheck(self):
        for state in ({"Running": True}, {"Running": True, "Health": None},
                      {"Running": True, "Health": {"Status": "none"}}):
            with self.subTest(state=state):
                docker = Mock()
                docker.inspect.return_value = {"State": state}
                with patch.object(qualification.time, "sleep") as sleep:
                    qualification.wait_healthy(docker, "app", 30, "app never healthy")
                docker.inspect.assert_called_once()
                self.assertEqual(("container", "app"), docker.inspect.call_args.args)
                self.assertGreater(docker.inspect.call_args.kwargs["seconds"], 0)
                self.assertLessEqual(docker.inspect.call_args.kwargs["seconds"], 30)
                sleep.assert_not_called()

    def test_wait_healthy_fails_fast_when_unhealthy_stopped_or_invalid(self):
        cases = (
            ({"State": {"Running": True, "Health": {"Status": "unhealthy"}}}, "unhealthy"),
            ({"State": {"Running": False, "Health": {"Status": "starting"}}}, "not running"),
            ({"State": {"Running": False}}, "not running"),
            ({"State": {"Running": True, "Health": {"Status": "bogus"}}}, "unexpected health status"),
            ({"State": {"Running": True, "Health": "bad"}}, "invalid container health state"),
            ({}, "missing container state"),
            (None, "missing container state"),
        )
        for inspected, message in cases:
            with self.subTest(inspected=inspected):
                docker = Mock()
                docker.inspect.return_value = inspected
                with patch.object(qualification.time, "sleep") as sleep, \
                        self.assertRaisesRegex(QualificationError, message):
                    qualification.wait_healthy(docker, "app", 30, "app health failed")
                docker.inspect.assert_called_once()
                self.assertEqual(("container", "app"), docker.inspect.call_args.args)
                sleep.assert_not_called()

    def test_wait_healthy_rejects_healthy_result_completed_after_deadline(self):
        clock = [0.0]

        def monotonic():
            return clock[0]

        def slow_inspect(kind, identity, *, seconds=30):
            self.assertEqual(("container", "app"), (kind, identity))
            self.assertAlmostEqual(1.0, seconds)
            clock[0] = 1.5
            return {"State": {"Running": True, "Health": {"Status": "healthy"}}}

        docker = Mock()
        docker.inspect.side_effect = slow_inspect
        with patch.object(qualification.time, "monotonic", side_effect=monotonic), \
                patch.object(qualification.time, "sleep") as sleep, \
                self.assertRaisesRegex(QualificationError, "app health deadline exceeded"):
            qualification.wait_healthy(docker, "app", 1, "app health deadline exceeded")
        docker.inspect.assert_called_once()
        sleep.assert_not_called()

        # Verify shrinking per-call timeout and post-deadline rejection across retries, plus TimeoutExpired.
        clock[0] = 0.0
        observed_timeouts = []
        responses = iter([
            (0.4, {"State": {"Running": True, "Health": {"Status": "starting"}}}),
            (1.2, {"State": {"Running": True, "Health": {"Status": "healthy"}}}),
        ])

        def shrinking_inspect(kind, identity, *, seconds=30):
            self.assertEqual(("container", "app"), (kind, identity))
            observed_timeouts.append(seconds)
            new_time, response = next(responses)
            clock[0] = new_time
            return response

        def fake_sleep(delay):
            clock[0] += delay

        docker = Mock()
        docker.inspect.side_effect = shrinking_inspect
        with patch.object(qualification.time, "monotonic", side_effect=monotonic), \
                patch.object(qualification.time, "sleep", side_effect=fake_sleep), \
                self.assertRaisesRegex(QualificationError, "app health deadline exceeded"):
            qualification.wait_healthy(docker, "app", 1, "app health deadline exceeded")
        self.assertEqual(2, len(observed_timeouts))
        self.assertAlmostEqual(1.0, observed_timeouts[0])
        self.assertAlmostEqual(0.4, observed_timeouts[1])

        clock[0] = 0.0

        def timed_out_inspect(_kind, _identity, *, seconds=30):
            clock[0] += seconds
            raise subprocess.TimeoutExpired(["docker", "container", "inspect", "app"], seconds)

        docker = Mock()
        docker.inspect.side_effect = timed_out_inspect
        with patch.object(qualification.time, "monotonic", side_effect=monotonic), \
                patch.object(qualification.time, "sleep") as sleep, \
                self.assertRaisesRegex(QualificationError, "app health timed out"):
            qualification.wait_healthy(docker, "app", 1, "app health timed out")
        sleep.assert_not_called()

    def test_docker_inspect_and_wait_healthy_reject_malformed_json_envelopes(self):
        for payload in ("[null]", "[]", "[{}]", '["bad"]', "null", "{}", "", "not-json"):
            with self.subTest(payload=payload):
                docker = Docker.__new__(Docker)
                docker.env = {}
                docker.command = Mock()
                docker.command.run.return_value = payload
                with self.assertRaises(QualificationError):
                    docker.inspect("container", "app")
                with patch.object(qualification.time, "sleep") as sleep, \
                        self.assertRaises(QualificationError):
                    qualification.wait_healthy(docker, "app", 1, "app health failed")
                sleep.assert_not_called()

        for payload in (
            '[{"Id": "app", "State": {"Running": true, "Health": {"Status": "healthy"}, "Score": NaN}}]',
            '[{"Id": "app", "State": {"Running": true, "Health": {"Status": "healthy"}, "Score": Infinity}}]',
            '[{"Id": "app", "State": {"Running": true, "Health": {"Status": "healthy"}, "Score": -Infinity}}]',
        ):
            with self.subTest(nonstandard=payload):
                docker = Docker.__new__(Docker)
                docker.env = {}
                docker.command = Mock()
                docker.command.run.return_value = payload
                with self.assertRaisesRegex(QualificationError, "malformed JSON"):
                    docker.inspect("container", "app")
                with patch.object(qualification.time, "sleep") as sleep, \
                        self.assertRaisesRegex(QualificationError, "malformed JSON"):
                    qualification.wait_healthy(docker, "app", 1, "app health failed")
                sleep.assert_not_called()

        docker = Docker.__new__(Docker)
        docker.env = {}
        docker.command = Mock()
        docker.command.run.return_value = json.dumps([
            {"Id": "app", "State": {"Running": True, "Health": {"Status": "healthy"}}}
        ])
        with patch.object(qualification.time, "sleep") as sleep:
            qualification.wait_healthy(docker, "app", 1, "app health failed")
        sleep.assert_not_called()
        self.assertEqual(["docker", "container", "inspect", "app"], docker.command.run.call_args.args[0])
        self.assertGreater(docker.command.run.call_args.kwargs["seconds"], 0)
        self.assertLessEqual(docker.command.run.call_args.kwargs["seconds"], 1)

    def test_wait_healthy_rejects_restarting_zero_pid_and_paused_containers_even_with_cached_healthy(self):
        # Restarting container with cached healthy status keeps polling until stably running with Pid > 0.
        docker = Mock()
        docker.inspect.side_effect = [
            {"State": {"Running": True, "Restarting": True, "Paused": False, "Status": "restarting",
                       "Pid": 0, "Health": {"Status": "healthy"}}},
            {"State": {"Running": True, "Restarting": False, "Paused": False, "Status": "running",
                       "Pid": 0, "Health": {"Status": "healthy"}}},
            {"State": {"Running": True, "Restarting": False, "Paused": False, "Status": "running",
                       "Pid": 1234, "Health": {"Status": "healthy"}}},
        ]
        with patch.object(qualification.time, "sleep") as sleep:
            qualification.wait_healthy(docker, "app", 30, "app never healthy")
        self.assertEqual(3, docker.inspect.call_count)
        self.assertEqual(2, sleep.call_count)

        # Stuck restarting container times out at the deadline instead of returning healthy.
        clock = [0.0]

        def fake_sleep(delay):
            clock[0] += delay

        docker = Mock()
        docker.inspect.return_value = {
            "State": {"Running": True, "Restarting": True, "Status": "restarting",
                      "Pid": 0, "Health": {"Status": "healthy"}}
        }
        with patch.object(qualification.time, "monotonic", side_effect=lambda: clock[0]), \
                patch.object(qualification.time, "sleep", side_effect=fake_sleep), \
                self.assertRaisesRegex(QualificationError, "stuck restarting"):
            qualification.wait_healthy(docker, "app", 0.5, "stuck restarting")
        self.assertGreaterEqual(docker.inspect.call_count, 2)

        # Paused or non-running status fails fast even when Running=True and Health.Status="healthy".
        fail_fast_cases = (
            ({"State": {"Running": True, "Paused": True, "Status": "paused", "Pid": 1234,
                        "Health": {"Status": "healthy"}}}, "paused"),
            ({"State": {"Running": True, "Status": "paused", "Health": {"Status": "healthy"}}}, "paused"),
            ({"State": {"Running": True, "Status": "exited", "Health": {"Status": "healthy"}}}, "status is exited"),
            ({"State": {"Running": True, "Status": "dead", "Health": {"Status": "healthy"}}}, "status is dead"),
            ({"State": {"Running": True, "Pid": True, "Health": {"Status": "healthy"}}}, "invalid container pid"),
        )
        for inspected, message in fail_fast_cases:
            with self.subTest(inspected=inspected):
                docker = Mock()
                docker.inspect.return_value = inspected
                with patch.object(qualification.time, "sleep") as sleep, \
                        self.assertRaisesRegex(QualificationError, message):
                    qualification.wait_healthy(docker, "app", 30, "app health failed")
                docker.inspect.assert_called_once()
                sleep.assert_not_called()

    def test_install_release_waits_for_docker_healthy_before_first_resume(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            boot = root / "boot-id"
            boot.write_text("boot-1\n")
            order = []
            docker = Mock()
            health_states = iter(("starting", "healthy", "healthy"))
            captured_passwords = []
            captured_password_files = []

            def docker_run(*args, **_kwargs):
                if args[:3] == ("container", "start", "app"):
                    order.append("start")
                return ""

            def docker_inspect(kind, identity, *, seconds=30):
                self.assertEqual(("container", "app"), (kind, identity))
                self.assertGreater(seconds, 0)
                self.assertLessEqual(seconds, 30)
                status = next(health_states)
                order.append(f"inspect:{status}")
                return {"State": {"Running": True, "Health": {"Status": status}}}

            docker.run.side_effect = docker_run
            docker.inspect.side_effect = docker_inspect
            agent = Mock()
            agent.sample.return_value = []

            def ready():
                order.append("ready")
                return {"inForce": True, "resumed": False}

            agent.ready.side_effect = ready

            def run_installer(_runner, _docker, _path, args, _log):
                order.append(f"installer:{args[0]}")
                if args[0] == "install":
                    self.assertNotIn("--generate-password", args)
                    self.assertIn("--password-file", args)
                    password_file = Path(args[args.index("--password-file") + 1])
                    self.assertTrue(password_file.is_file())
                    self.assertEqual(root, password_file.parent)
                    self.assertEqual(0o600, stat.S_IMODE(password_file.lstat().st_mode))
                    captured_password_files.append(password_file)
                    captured_passwords.append(password_file.read_text().strip())

            def activate(port, email, password, **_kwargs):
                order.append("activate")
                self.assertEqual(12345, port)
                self.assertEqual(qualification.OWNER_EMAIL, email)
                self.assertEqual(captured_passwords[0], password)
                self.assertFalse(captured_password_files[0].exists())
                return {"revisionId": "profile-00000002", "profileSha256": "b" * 64, "alreadyActive": False}

            args = SimpleNamespace(release_dir=str(root / "release"), pre_beta_unattested=False, release_tag=BASELINE_TAG,
                                   archive_profile=None, phase="campaign", camera_config=str(root / "camera.json"))
            with patch.multiple(
                qualification,
                verified_release=Mock(return_value=(root / "installer", root / "rel", root / "cat", {"commit": "a" * 40})),
                free_port=Mock(return_value=12345),
                installer=Mock(side_effect=run_installer),
                installed_agent=Mock(return_value=(agent, "silo", {"osync": "on"}, "img")),
                installed_application=Mock(return_value="app"),
                campaign_installation=Mock(return_value={}),
                installed_camera_fixture=Mock(return_value={}),
                activate_camera_fixture=Mock(side_effect=activate),
                BOOT_ID=boot,
            ), patch.object(qualification.time, "sleep"):
                qualification.install_release(args, Mock(), docker, root, "amd64",
                                              "12345678-1234-1234-1234-123456789abc", "inv")
            self.assertEqual(["installer:install", "start", "ready", "inspect:starting",
                              "inspect:healthy", "activate", "ready", "inspect:healthy", "installer:first-resume"],
                             order)
            self.assertFalse(captured_password_files[0].exists())
            self.assertNotIn(captured_passwords[0], (root / "state.json").read_text())


class InstalledFixtureTests(unittest.TestCase):
    instance = "12345678-1234-1234-1234-123456789abc"

    def installed_files(self, root):
        instance = qualification.deployment_paths(root, self.instance)
        (instance / "config/secrets").mkdir(parents=True)
        (instance / "state/raw").mkdir(parents=True)
        create_file(instance / "config/camera-module.json", "{}")
        setting = instance / "config/secrets/CameraAgent__ConfigFilePath"
        create_file(setting, qualification.INSTALLER_CAMERA_PATH)
        return instance, setting

    def setUp(self):
        parent = tempfile.TemporaryDirectory()
        self.addCleanup(parent.cleanup)
        self.root = Path(parent.name)
        self.source, self.setting = self.installed_files(self.root)
        self.config = self.root / "input.json"
        # The qualifier uses an owner-only umask in main.
        prior = os.umask(0o077)
        self.addCleanup(os.umask, prior)
        for path in (self.setting, self.source / "config/camera-module.json"):
            path.chmod(0o600)
        create_file(self.config, json.dumps({
            "module": {"type": "VirtualSky"}, "centeredExposure": {"executionVersion": "cameraagent-centered-exposure-v1"},
            "schedule": {"setpointProfiles": [{"captureInterval": "00:00:20"}]},
            "rig": {"sensor": {"pixelFormat": "BayerRggb16"}},
        }, indent=2))
        self.docker = Mock()
        self.docker.owns.return_value = True

    def test_fixture_digest_is_from_the_installed_centered_configuration(self):
        result = qualification.installed_camera_fixture(self.config, self.source, self.docker, "primary")
        destination = self.source / qualification.FIXTURE_CAMERA_FILE
        self.assertEqual({"cameraFixtureSha256": digest(destination), "cameraPixelFormat": "BayerRggb16"}, result)
        self.assertEqual(json.loads(self.config.read_text()), json.loads(destination.read_text()))
        self.assertEqual(qualification.FIXTURE_CAMERA_PATH, self.setting.read_text())
        self.assertEqual("{}", (self.source / "config/camera-module.json").read_text())
        self.docker.run.assert_called_once_with("container", "stop", "primary", seconds=60)

    def test_installed_campaign_stages_and_hashes_the_bounded_fixture_for_either_sensor(self):
        for pixel in ("Mono16", "BayerRggb16"):
            with self.subTest(pixel=pixel):
                config = json.loads(self.config.read_text())
                config["module"]["options"] = {"seed": 42, "renderSolarSystemDisks": True}
                config["rig"]["sensor"]["pixelFormat"] = pixel
                config["rig"]["controlPolicy"] = {"exposureControl": "HostMetered", "gainControl": "HostMetered",
                                                  "temperature": {"mode": "Target", "targetC": -5.0}}
                config["rig"]["pipeline"] = {"envelope": {"twilightDefaults": {"exposure": "00:00:10", "gain": 150}}}
                config["schedule"]["setpointProfiles"][0].update(exposure="00:00:20", gain=150)
                self.config.write_text(json.dumps(config))
                result = qualification.installed_camera_fixture(
                    self.config, self.source, self.docker, "primary", prepare_capture=True)
                destination = self.source / qualification.FIXTURE_CAMERA_FILE
                staged = json.loads(destination.read_text())
                self.assertEqual({"cameraFixtureSha256": digest(destination), "cameraPixelFormat": pixel}, result)
                self.assertEqual(config, json.loads(self.config.read_text()))
                self.assertEqual({"seed": 42, "illuminationMode": "SolarDriven",
                                  "renderSolarSystemDisks": False, "backgroundElectronsPerSecond": 2.0},
                                 staged["module"]["options"])
                self.assertEqual([{"exposure": "00:00:00.250", "gain": 0, "captureInterval": "00:00:20"}],
                                 staged["schedule"]["setpointProfiles"])
                self.assertEqual({"exposure": "00:00:00.250", "gain": 0},
                                 staged["rig"]["pipeline"]["envelope"]["twilightDefaults"])
                # A restart or replacement must consume the exact prepared bytes.
                self.setting.write_text(qualification.INSTALLER_CAMERA_PATH)
                self.assertEqual(result, qualification.installed_camera_fixture(
                    destination, self.source, self.docker, "primary"))
                destination.unlink()
                self.setting.write_text(qualification.INSTALLER_CAMERA_PATH)
                self.assertEqual({"exposureControl": "Disabled", "gainControl": "Disabled",
                                  "temperature": config["rig"]["controlPolicy"]["temperature"]},
                                 staged["rig"]["controlPolicy"])

    def test_arm_activates_and_records_the_prepared_fixture_before_resume(self):
        config = json.loads(self.config.read_text())
        config["module"]["options"] = {"backgroundElectronsPerSecond": 500.0}
        config["rig"]["pipeline"] = {"dayExposure": "00:00:10", "dayGain": 150}
        self.config.write_text(json.dumps(config))
        boot = self.root / "boot-id"
        boot.write_text("boot-1\n")
        agent = Mock()
        agent.sample.return_value = []
        agent.ready.return_value = {"inForce": True, "resumed": False}
        args = SimpleNamespace(release_dir="release", pre_beta_unattested=False, release_tag=BASELINE_TAG,
                               archive_profile=None, phase="arm", camera_config=self.config)
        activate = Mock()

        def installer(_runner, _docker, _install, command, _log):
            if command[0] == "first-resume":
                activate.assert_called_once()
                self.assertEqual(qualification.FIXTURE_CAMERA_PATH, self.setting.read_text())

        with patch.multiple(
            qualification,
            verified_release=Mock(return_value=("installer", "release", "catalog", {})),
            free_port=Mock(return_value=12345),
            installer=Mock(side_effect=installer),
            installed_agent=Mock(return_value=(agent, "silo", {}, "img")),
            installed_application=Mock(return_value="primary"),
            wait_healthy=Mock(),
            activate_camera_fixture=activate,
            BOOT_ID=boot,
        ):
            qualification.install_release(args, Mock(), self.docker, self.root, "amd64", self.instance, "arm-test")
            self.assertEqual(["install", "first-resume"], [entry.args[3][0] for entry in qualification.installer.call_args_list])

        destination = self.source / qualification.FIXTURE_CAMERA_FILE
        staged = json.loads(destination.read_text())
        self.assertEqual(staged, activate.call_args.kwargs["fixture_config"])
        self.assertEqual(2.0, staged["module"]["options"]["backgroundElectronsPerSecond"])
        self.assertEqual("00:00:00.250", staged["rig"]["pipeline"]["dayExposure"])
        self.assertEqual(0, staged["rig"]["pipeline"]["dayGain"])
        self.assertEqual(config, json.loads(self.config.read_text()))
        state = json.loads((self.root / "state.json").read_text())
        self.assertEqual(digest(destination), state["source"]["cameraFixtureSha256"])

    def test_replacement_verifies_installer_configuration_then_resumes_the_same_fixture(self):
        source = self.root / "p"
        workspace = self.root / "replacement"
        target = workspace / "p"
        (source / "catalogs").mkdir()
        retirement = source / "retirement"
        retirement.mkdir()
        fixture = qualification.installed_camera_fixture(self.config, self.source, self.docker, "primary")
        self.docker.reset_mock()
        self.docker.run.return_value = "disposable-daemon"
        self.docker.inventory.return_value = ([], [])
        agent, restored, evidence = Mock(), Mock(), Mock()
        restored.ready.return_value = {"inForce": True, "resumed": False}
        steps = []
        backup_order = []
        health_order = []
        write = qualification.write_camera_path
        health_polls = {"primary": iter(("starting", "healthy", "starting", "healthy")),
                        "replacement": iter(("starting", "healthy"))}
        in_health_wait = {"primary": False, "replacement": False}

        def docker_run(*args, **_kwargs):
            if args[:3] == ("container", "stop", "primary"):
                backup_order.append(("stop", self.setting.read_text()))
            if args[:3] == ("container", "start", "primary"):
                backup_order.append(("start", self.setting.read_text()))
            return "disposable-daemon"

        def docker_inspect(kind, identity, *, seconds=30):
            self.assertEqual("container", kind)
            self.assertGreater(seconds, 0)
            self.assertLessEqual(seconds, 30)
            if in_health_wait.get(identity):
                status = next(health_polls[identity])
                health_order.append((identity, status))
                if status == "healthy":
                    in_health_wait[identity] = False
                    if identity == "primary":
                        backup_order.append(("healthy", self.setting.read_text()))
                return {"State": {"Running": True, "Health": {"Status": status}}}
            return {"State": {"Running": True, "Health": {"Status": "healthy"}}}

        def write_setting(path, value):
            if path == self.setting:
                backup_order.append(("swap", value))
            write(path, value)

        def ready():
            backup_order.append(("ready", self.setting.read_text()))
            in_health_wait["primary"] = True
            return {"seeded": True}

        def replacement_ready():
            in_health_wait["replacement"] = True
            return {"inForce": True, "resumed": False}

        self.docker.run.side_effect = docker_run
        self.docker.inspect.side_effect = docker_inspect
        agent.ready.side_effect = ready
        restored.ready.side_effect = replacement_ready

        def run_installer(_runner, _docker, _executable, args, _log, *, read):
            command = args[0]
            steps.append(command)
            if command == "backup":
                backup_order.append(("backup", self.setting.read_text()))
                self.assertEqual([("stop", qualification.FIXTURE_CAMERA_PATH)] +
                                 [(step, qualification.INSTALLER_CAMERA_PATH)
                                  for step in ("swap", "start", "ready", "healthy", "backup")], backup_order)
                agent.api.assert_not_called()
                backup = backup_path
                backup.parent.mkdir(parents=True)
                create_file(backup, "fixture backup")
                create_file(backup.parent / "archived-camera-path", self.setting.read_text())
                receipt = backup.with_name(backup.name + ".json")
                create_file(receipt, "{}")
                return {"backup": {"archive": backup.name, "path": str(backup), "archiveSha256": digest(backup),
                                   "archiveBytes": 14}, "warnings": [{"code": "silo-backup-receipt",
                                   "message": "Keep receipt SHA-256 " + digest(receipt)}]}
            if command == "silo-verify-backup":
                return {"archiveSha256": digest(backup_path)}
            if command == "silo-stage-recovery":
                self.assertEqual(backup_path.read_bytes(), (target / "backups/fixture.tar.gz").read_bytes())
                self.assertEqual(b"{}", (target / "backups/fixture.tar.gz.json").read_bytes())
                return {"state": "restoring"}
            if command == "silo-retire-primary":
                self.assertEqual([(step, qualification.FIXTURE_CAMERA_PATH) for step in ("swap", "start", "ready", "healthy")],
                                 backup_order[-4:])
                self.assertEqual(qualification.FIXTURE_CAMERA_PATH, self.setting.read_text())
                return {"retirementDirectory": str(retirement), "retirementSha256": "a" * 64,
                        "admissionsAfterCutoff": 0}
            target_instance = target / "cameraagents" / self.instance
            target_setting = target_instance / "config/secrets/CameraAgent__ConfigFilePath"
            if command == "silo-activate-recovery":
                self.installed_files(workspace)
                archive_setting = backup_path.parent / "archived-camera-path"
                target_setting.write_text(archive_setting.read_text())
                self.assertEqual(qualification.INSTALLER_CAMERA_PATH, target_setting.read_text())
                return {"state": "resume-ready"}
            self.assertEqual("first-resume", command)
            self.assertEqual(qualification.FIXTURE_CAMERA_PATH, target_setting.read_text())
            self.assertEqual(fixture["cameraFixtureSha256"], digest(target_instance / qualification.FIXTURE_CAMERA_FILE))
            self.assertEqual([("primary", "starting"), ("primary", "healthy"),
                              ("primary", "starting"), ("primary", "healthy"),
                              ("replacement", "starting"), ("replacement", "healthy")], health_order)
            restored.ready.assert_called_once()

        backup_path = source / "backups/fixture.tar.gz"
        with patch.multiple(qualification, installer=Mock(side_effect=run_installer),
                            installed_application=Mock(side_effect=["primary", "primary", "replacement"]),
                            installed_agent=Mock(return_value=(restored, None, None, None)),
                            read_sql=Mock(return_value=[{"cursor": 3}]), admissions=Mock(return_value=[{}]),
                            verify_publication=Mock(), write_camera_path=Mock(side_effect=write_setting)), \
                patch.object(qualification.time, "sleep"):
            qualification.replacement_restore(Mock(), self.docker, self.root, "amd64",
                                              {"instance": self.instance, "source": fixture}, agent, {}, evidence)
        self.assertEqual(["backup", "silo-verify-backup", "silo-stage-recovery", "silo-retire-primary",
                          "silo-activate-recovery", "first-resume"], steps)


class ScopeTests(unittest.TestCase):
    def test_python_startup_requires_version_and_tarfile_data_filter(self):
        with patch.object(qualification.sys, "version_info", (3, 9)), self.assertRaisesRegex(
                QualificationError, "use Python 3.12"):
            qualification.main([])
        with patch.object(qualification.tarfile.TarFile, "extractall", lambda self, path: None), self.assertRaisesRegex(
                QualificationError, "tarfile data extraction filters"):
            qualification.main([])

    def test_no_local_power_loss_and_smoke_scale_is_bounded(self):
        smoke = ["--root", "/fixture", "--output", "/evidence", "--local-build", "--smoke"]
        self.assertTrue(arguments(smoke).smoke)
        for extra in (["--phase", "arm", "--witness", "-", "--fault-window", "staging"],
                      ["--scale", "nan"], ["--scale", "0"], ["--scale", "2"], ["--max-seconds", "1"]):
            with self.subTest(extra=extra), self.assertRaises(QualificationError):
                arguments([*smoke, *extra])

    def test_native_child_and_sync_are_both_required(self):
        for arch, (manifest, config) in CHILDREN.items():
            image = {"Image": PIN, "ImageManifestDescriptor": {"digest": manifest,
                     "platform": {"architecture": arch, "os": "linux"}},
                     "Config": {"Env": ["MINIO_FS_OSYNC=on"]}, "HostConfig": {"PortBindings": None},
                     "NetworkSettings": {"Networks": {"private": {"NetworkID": "network"}}}}
            self.assertEqual(config, check_silo(image, arch)[0]["configDigest"])
            image["ImageManifestDescriptor"]["platform"]["architecture"] = "unknown"
            with self.assertRaisesRegex(QualificationError, "pinned native"):
                check_silo(image, arch)
            image["ImageManifestDescriptor"] = None
            image["Image"] = config
            image["Config"]["Env"] = ["MINIO_FS_OSYNC=off"]
            with self.assertRaisesRegex(QualificationError, "sync"):
                check_silo(image, arch)

    def test_cleanup_refuses_foreign_reserved_name_and_does_not_remove_it(self):
        docker = Docker.__new__(Docker)
        owned = "a" * 64
        foreign = "b" * 64
        docker.instance = None
        docker.invocation = "c" * 32
        docker.ids = {"container": {owned}, "network": set()}
        docker.names = {"container": {"fixture-a", "fixture-b"}, "network": set()}
        docker.listing = Mock(side_effect=[[owned, foreign], [], [foreign], []])
        items = {owned: {"Name": "/fixture-a", "Config": {"Labels": {"io.hvo.qualification.invocation": docker.invocation}}},
                 foreign: {"Name": "/fixture-b", "Config": {"Labels": None}}}
        docker.inspect = Mock(side_effect=lambda kind, identity: items[identity])
        docker.run = Mock()
        with self.assertRaisesRegex(QualificationError, "final Docker inventory"):
            docker.cleanup()
        docker.run.assert_called_once_with("container", "rm", "--force", owned)

    def test_inventory_ignores_blank_tmpfs_source_and_still_rejects_real_overlap(self):
        docker = Docker.__new__(Docker)
        docker.root = Path.cwd() / "fixture"
        docker.ids = {"container": set()}
        docker.names = {"container": set()}
        docker.instance = None
        docker.invocation = "fixture"
        docker.listing = Mock(return_value=["foreign"])
        mounts = [{"Source": ""}, {"Source": "  "}]
        docker.inspect = Mock(return_value={"Name": "/foreign", "Config": {"Labels": None}, "Mounts": mounts})
        self.assertEqual(([], []), docker.inventory(check_mounts=True))
        mounts.append({"Source": str(docker.root.parent)})
        with self.assertRaisesRegex(QualificationError, "overlapping mount"):
            docker.inventory(check_mounts=True)

    def test_retirement_ignores_stopped_helpers_but_detects_all_managed_containers(self):
        docker = Docker.__new__(Docker)
        docker.root = Path.cwd() / "fixture"
        docker.invocation, docker.instance, docker.project = "invocation", "instance", "hvo-skymonitor-instance"
        names = [docker.project + suffix for suffix in ("", "-silo", "-replay")]
        docker.names = {"container": set(names), "network": set()}
        docker.ids = {"container": set(), "network": set()}

        instance = {"io.hvo.skymonitor.instance-id": docker.instance}
        project = {"com.docker.compose.project": docker.project}
        def stopped(name, labels):
            return {"Name": "/" + name, "Config": {"Labels": labels}, "State": {"Running": False}, "Mounts": []}

        items = {"compression": stopped("hvo-qual-invocation-compression-off", {"io.hvo.qualification.invocation": docker.invocation}),
                 "probe": stopped("silo-probe", {**instance, **project, "io.hvo.skymonitor.component": "SiloProbe"}),
                 "other": stopped("other-application", {**project, "com.docker.compose.service": "cameraagent"})}
        docker.listing = lambda kind: list(items) if kind == "container" else []
        docker.inspect = lambda _kind, identity: items[identity]
        docker.require_retired_instance()

        for name in [*names, "renamed-cameraagent"]:
            with self.subTest(name=name):
                items["managed"] = stopped(name, {**instance, **project, "com.docker.compose.service": "cameraagent"})
                with self.assertRaisesRegex(QualificationError, "survived retirement"):
                    docker.require_retired_instance()

    def test_cleanup_continues_if_ephemeral_container_disappeared_after_inventory(self):
        docker = Docker.__new__(Docker)
        docker.invocation = "fixture"
        docker.instance = None
        docker.ids = {"container": set(), "network": set()}
        docker.names = {"container": set(), "network": set()}
        labels = {"io.hvo.qualification.invocation": "fixture"}
        container = {"Name": "/fixture", "Config": {"Labels": labels}}
        network = {"Name": "fixture", "Labels": labels}
        docker.listing = Mock(side_effect=[["probe", "app"], ["network"], ["app"], [], []])
        docker.inspect = Mock(side_effect=[container, container, network,
                                          QualificationError("already gone"), container, network])
        docker.run = Mock()
        docker.cleanup()
        self.assertEqual([call("container", "rm", "--force", "app"), call("network", "rm", "network")],
                         docker.run.call_args_list)

    def test_credentials_are_scrubbed_even_if_docker_cleanup_fails(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            docker = Mock()
            docker.cleanup.side_effect = QualificationError("Docker unavailable")
            for directory in ("docker", "mono/store-secrets", "color/settings", "compression-off/store-secrets",
                              "p/cameraagents/instance/config/secrets", "p/backups", "replacement/p/backups",
                              "replacement/p/operations/backups"):
                path = root / directory
                path.mkdir(parents=True)
                (path / "private").touch()
            (root / "retained-data").touch()
            with self.assertRaisesRegex(QualificationError, "Docker unavailable"):
                qualification.cleanup_run(docker, root, "instance")
            self.assertEqual([root / "retained-data"], list(root.rglob("retained-data")))
            self.assertEqual([], list(root.rglob("private")))

    def test_cleanup_run_removes_read_only_catalog_and_credential_trees(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent) / "run"
            version = root / "p/catalogs/hyg-v44-production/versions/hyg-v4.4-p4-s3-r1"
            version.mkdir(parents=True)
            database = version / "hyg_v44.sqlite"
            manifest = version / "manifest.json"
            database.write_bytes(b"sqlite")
            manifest.write_text("{}")
            database.chmod(0o444)
            manifest.chmod(0o444)
            version.chmod(0o555)
            version.parent.chmod(0o555)
            (root / "p/catalogs/hyg-v44-production/current").symlink_to("versions/hyg-v4.4-p4-s3-r1")

            locked = root / "locked"
            locked.mkdir()
            (locked / "nested").write_text("x")
            locked.chmod(0o000)

            secrets = root / "p/cameraagents/instance/config/secrets"
            secrets.mkdir(parents=True)
            token = secrets / "LifecycleControl__Token"
            token.write_text("secret")
            token.chmod(0o400)
            secrets.chmod(0o500)
            secrets.parent.chmod(0o555)

            qualification.cleanup_run(Mock(), root, "instance")
            self.assertFalse(root.exists())

    def test_cleanup_run_scrubs_read_only_credentials_when_docker_cleanup_fails(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent) / "run"
            docker = Mock()
            docker.cleanup.side_effect = QualificationError("Docker unavailable")
            secrets = root / "p/cameraagents/instance/config/secrets"
            secrets.mkdir(parents=True)
            (secrets / "private").write_text("token")
            (secrets / "private").chmod(0o400)
            secrets.chmod(0o555)
            secrets.parent.chmod(0o555)
            secrets.parent.parent.chmod(0o555)
            (root / "retained-data").write_text("keep")
            with self.assertRaisesRegex(QualificationError, "Docker unavailable"):
                qualification.cleanup_run(docker, root, "instance")
            self.assertFalse((root / "p/cameraagents/instance/config").exists())
            self.assertEqual("keep", (root / "retained-data").read_text())

    def test_cleanup_run_never_follows_or_chmods_external_symlinks(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            outside = base / "outside"
            outside.mkdir()
            keep = outside / "keep.txt"
            keep.write_text("keep")
            keep.chmod(0o444)
            outside.chmod(0o555)
            try:
                root = base / "run-leaf"
                root.mkdir()
                (root / "docker").symlink_to(outside)
                (root / "escape").symlink_to(outside)
                qualification.cleanup_run(Mock(), root, "instance")
                self.assertFalse(root.exists())
                self.assertEqual(0o555, stat.S_IMODE(outside.stat().st_mode))
                self.assertEqual("keep", keep.read_text())

                escaped = base / "run-parent"
                escaped.mkdir()
                (escaped / "p").symlink_to(outside)
                with self.assertRaisesRegex(QualificationError, "credential scrub did not complete"):
                    qualification.cleanup_run(Mock(), escaped, "instance")
                self.assertEqual(0o555, stat.S_IMODE(outside.stat().st_mode))
                self.assertEqual("keep", keep.read_text())

                with self.assertRaisesRegex(QualificationError, "left the disposable root"):
                    qualification.remove_tree(outside, escaped)
                with self.assertRaisesRegex(QualificationError, "left the disposable root"):
                    qualification.remove_tree(escaped / "a/../outside", escaped)
                symlink_root = base / "root-link"
                symlink_root.symlink_to(outside)
                with self.assertRaisesRegex(QualificationError, "absolute and canonical"):
                    qualification.remove_tree(symlink_root, symlink_root)
                self.assertEqual(0o555, stat.S_IMODE(outside.stat().st_mode))
                self.assertEqual("keep", keep.read_text())
            finally:
                outside.chmod(0o700)
                keep.chmod(0o600)

    def test_open_directory_recovers_0555_via_fchmod_and_0000_via_inode_without_following_symlinks(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            outside = base / "outside"
            outside.mkdir()
            outside.chmod(0o555)
            run = base / "run"
            run.mkdir()
            ro_dir = run / "readonly-555"
            ro_dir.mkdir()
            ro_dir.chmod(0o555)
            locked = run / "locked-000"
            locked.mkdir()
            locked.chmod(0o000)
            moved = run / "moved"
            other = run / "other"
            try:
                parent_fd = os.open(run, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
                try:
                    # 0555 directory opens directly with O_RDONLY and uses fchmod without any chmod-by-name.
                    with patch.object(qualification.os, "chmod", side_effect=AssertionError("unexpected chmod")):
                        fd = qualification._open_directory("readonly-555", dir_fd=parent_fd)
                        try:
                            self.assertEqual(0o700, stat.S_IMODE(os.fstat(fd).st_mode))
                        finally:
                            os.close(fd)

                    # 0000 directory on Linux uses O_PATH + /proc/self/fd/<fd> bound to the directory inode.
                    chmod_calls = []
                    real_chmod = os.chmod

                    def record_chmod(target, mode, **kwargs):
                        chmod_calls.append((target, mode, kwargs))
                        return real_chmod(target, mode, **kwargs)

                    expected_stat = os.lstat("locked-000", dir_fd=parent_fd)
                    with patch.object(qualification.os, "chmod", side_effect=record_chmod):
                        fd = qualification._open_directory("locked-000", dir_fd=parent_fd)
                        try:
                            reopened = os.fstat(fd)
                            self.assertEqual((expected_stat.st_dev, expected_stat.st_ino),
                                             (reopened.st_dev, reopened.st_ino))
                            self.assertEqual(0o700, stat.S_IMODE(reopened.st_mode))
                        finally:
                            os.close(fd)
                    self.assertEqual(1, len(chmod_calls))
                    if hasattr(os, "O_PATH"):
                        self.assertTrue(str(chmod_calls[0][0]).startswith("/proc/self/fd/"))
                        self.assertEqual({}, chmod_calls[0][2])
                    else:
                        self.assertIs(False, chmod_calls[0][2].get("follow_symlinks"))

                    # TOCTOU race #1: entry swapped to symlink after O_RDONLY PermissionError, before O_PATH open.
                    race1 = run / "race-before-opath"
                    race1.mkdir()
                    race1.chmod(0o000)
                    real_open = os.open
                    swapped = {"done": False}

                    def open_swap_before_opath(path, flags, *args, **kwargs):
                        try:
                            return real_open(path, flags, *args, **kwargs)
                        except PermissionError:
                            if not swapped["done"] and path == "race-before-opath":
                                swapped["done"] = True
                                race1.rename(moved)
                                race1.symlink_to(outside)
                            raise

                    with patch.object(qualification.os, "open", side_effect=open_swap_before_opath), \
                            patch.object(qualification.os, "chmod", side_effect=AssertionError("must not chmod symlink")), \
                            self.assertRaises(OSError) as raised:
                        qualification._open_directory("race-before-opath", dir_fd=parent_fd)
                    self.assertIn(raised.exception.errno, (errno.ENOTDIR, errno.ELOOP))
                    self.assertEqual(0o555, stat.S_IMODE(outside.stat().st_mode))
                    moved.chmod(0o700)
                    moved.rmdir()
                    race1.unlink()

                    # TOCTOU race #2: entry swapped to symlink between O_PATH open and /proc/self/fd chmod + reopen.
                    if hasattr(os, "O_PATH"):
                        race2 = run / "race-before-chmod"
                        race2.mkdir()
                        race2.chmod(0o000)

                        def chmod_after_symlink_swap(target, mode, **kwargs):
                            self.assertTrue(str(target).startswith("/proc/self/fd/"))
                            race2.rename(moved)
                            race2.symlink_to(outside)
                            return real_chmod(target, mode, **kwargs)

                        with patch.object(qualification.os, "chmod", side_effect=chmod_after_symlink_swap), \
                                self.assertRaises(OSError) as raised:
                            qualification._open_directory("race-before-chmod", dir_fd=parent_fd)
                        self.assertIn(raised.exception.errno, (errno.ENOTDIR, errno.ELOOP))
                        self.assertEqual(0o555, stat.S_IMODE(outside.stat().st_mode))
                        self.assertEqual(0o700, stat.S_IMODE(moved.stat().st_mode))
                        moved.rmdir()
                        race2.unlink()

                        # TOCTOU race #3: entry swapped to a different directory before reopen fails inode check.
                        race3 = run / "race-dir-swap"
                        race3.mkdir()
                        race3.chmod(0o000)

                        def chmod_after_dir_swap(target, mode, **kwargs):
                            race3.rename(moved)
                            other.mkdir()
                            other.rename(race3)
                            return real_chmod(target, mode, **kwargs)

                        with patch.object(qualification.os, "chmod", side_effect=chmod_after_dir_swap), \
                                self.assertRaisesRegex(QualificationError, "changed during permission recovery"):
                            qualification._open_directory("race-dir-swap", dir_fd=parent_fd)
                        moved.rmdir()
                        race3.rmdir()

                    # Non-O_PATH fallback uses follow_symlinks=False when supported, else fails closed.
                    fallback = run / "fallback-000"
                    fallback.mkdir()
                    fallback.chmod(0o000)
                    fallback_stat = os.lstat("fallback-000", dir_fd=parent_fd)
                    fallback_calls = []

                    def fake_nofollow_chmod(target, mode, *, dir_fd=None, follow_symlinks=True):
                        fallback_calls.append((target, mode, dir_fd, follow_symlinks))
                        self.assertIs(False, follow_symlinks)
                        real_chmod(fallback, mode)

                    with patch.object(qualification.os, "O_PATH", create=True), \
                            patch.object(qualification.os, "chmod", side_effect=fake_nofollow_chmod) as mock_chmod:
                        delattr(qualification.os, "O_PATH")
                        with patch.object(qualification.os, "supports_follow_symlinks", {mock_chmod}):
                            fd = qualification._open_directory("fallback-000", dir_fd=parent_fd)
                            try:
                                reopened = os.fstat(fd)
                                self.assertEqual((fallback_stat.st_dev, fallback_stat.st_ino),
                                                 (reopened.st_dev, reopened.st_ino))
                            finally:
                                os.close(fd)
                    self.assertEqual([("fallback-000", stat.S_IRWXU, parent_fd, False)], fallback_calls)
                    fallback.chmod(0o000)
                    with patch.object(qualification.os, "O_PATH", create=True), \
                            patch.object(qualification.os, "supports_follow_symlinks", set()), \
                            self.assertRaises(PermissionError):
                        delattr(qualification.os, "O_PATH")
                        qualification._open_directory("fallback-000", dir_fd=parent_fd)
                    fallback.chmod(0o700)
                    fallback.rmdir()
                finally:
                    os.close(parent_fd)
            finally:
                outside.chmod(0o700)
                for leftover in (moved, other):
                    if leftover.exists():
                        leftover.chmod(0o700)
                for candidate in run.rglob("*"):
                    if not candidate.is_symlink() and candidate.is_dir():
                        candidate.chmod(0o700)

    def test_cleanup_run_handles_deep_directory_tree_without_recursion_error_and_scrubs_later_targets(self):
        depth = 1150
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent) / "run"
            root.mkdir()
            docker_dir = root / "docker"
            docker_dir.mkdir()

            # Build a 1,150-level nested tree using dir_fd so test setup does not depend on PATH_MAX.
            current_fd = os.open(docker_dir, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
            try:
                for level in range(depth):
                    os.mkdir("d", dir_fd=current_fd)
                    next_fd = os.open("d", os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=current_fd)
                    if level == depth - 1:
                        file_fd = os.open("leaf.txt", os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o444, dir_fd=next_fd)
                        os.close(file_fd)
                        os.mkdir("locked", dir_fd=next_fd)
                        os.chmod("locked", 0o000, dir_fd=next_fd)
                        os.fchmod(next_fd, 0o555)
                    os.close(current_fd)
                    current_fd = next_fd
            finally:
                os.close(current_fd)

            secrets = root / "p/cameraagents/instance/config/secrets"
            secrets.mkdir(parents=True)
            token = secrets / "LifecycleControl__Token"
            token.write_text("secret")
            token.chmod(0o400)
            secrets.chmod(0o555)
            secrets.parent.chmod(0o555)
            (root / "retained-data").write_text("keep")

            docker = Mock()
            docker.cleanup.side_effect = QualificationError("Docker unavailable")
            before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None
            with patch.object(qualification, "MAX_OPEN_CLEANUP_DIRS", 8), \
                    self.assertRaisesRegex(QualificationError, "Docker unavailable"):
                qualification.cleanup_run(docker, root, "instance")
            self.assertFalse(docker_dir.exists())
            self.assertFalse((root / "p/cameraagents/instance/config").exists())
            self.assertEqual("keep", (root / "retained-data").read_text())

            # Full cleanup with no Docker error removes the entire run root without leaking FDs.
            qualification.cleanup_run(Mock(), root, "instance")
            self.assertFalse(root.exists())
            if before_fds is not None:
                self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))

    def test_remove_tree_pins_ancestors_against_toctou_symlink_swap_and_verifies_evicted_inodes(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            outside_parent = base / "outside-parent"
            outside_run = outside_parent / "run"
            (outside_run / "docker").mkdir(parents=True)
            keep = outside_run / "docker/keep.txt"
            keep.write_text("keep")
            keep.chmod(0o444)
            (outside_run / "docker").chmod(0o555)
            outside_run.chmod(0o555)
            moved_parent = base / "moved-parent"
            try:
                # Ancestor swap right after canonical() verification is blocked for both target == root and target < root.
                for target_rel in (None, "docker"):
                    with self.subTest(target_rel=target_rel):
                        real_parent = base / f"real-parent-{target_rel or 'root'}"
                        run = real_parent / "run"
                        (run / "docker").mkdir(parents=True)
                        (run / "docker/file.txt").write_text("x")
                        real_canonical = qualification.canonical
                        swapped = {"done": False}

                        def canonical_then_swap_ancestor(value, *, exists=True):
                            result = real_canonical(value, exists=exists)
                            if not swapped["done"] and result == run:
                                swapped["done"] = True
                                real_parent.rename(moved_parent)
                                real_parent.symlink_to(outside_parent)
                            return result

                        target = run if target_rel is None else run / target_rel
                        with patch.object(qualification, "canonical", side_effect=canonical_then_swap_ancestor), \
                                self.assertRaisesRegex(QualificationError, "left the disposable root"):
                            qualification.remove_tree(target, run)
                        self.assertEqual(0o555, stat.S_IMODE(outside_run.stat().st_mode))
                        self.assertEqual("keep", keep.read_text())
                        real_parent.unlink()
                        qualification.remove_tree(moved_parent, moved_parent)

                # Ancestor swap AFTER _open_boundary_parent pins parent_fd still unlinks the pinned original root.
                pinned_parent = base / "pinned-parent"
                pinned_run = pinned_parent / "run"
                (pinned_run / "sub").mkdir(parents=True)
                (pinned_run / "sub/file.txt").write_text("x")
                real_clear = qualification._clear_directory

                def clear_then_swap_parent(fd):
                    real_clear(fd)
                    pinned_parent.rename(moved_parent)
                    pinned_parent.symlink_to(outside_parent)

                with patch.object(qualification, "_clear_directory", side_effect=clear_then_swap_parent):
                    qualification.remove_tree(pinned_run, pinned_run)
                self.assertFalse((moved_parent / "run").exists())
                self.assertEqual(0o555, stat.S_IMODE(outside_run.stat().st_mode))
                self.assertEqual("keep", keep.read_text())
                pinned_parent.unlink()
                moved_parent.rmdir()

                # Evicted frame swapped to a different directory inode fails closed on reopen without touching replacement.
                evict_root = base / "evict-run"
                current = evict_root
                for level in range(6):
                    current = current / f"d{level}"
                    current.mkdir(parents=True)
                (current / "leaf.txt").write_text("leaf")
                evict_target = evict_root / "d0/d1"
                evict_moved = base / "evict-moved"
                replacement_dir = base / "evict-replacement"
                replacement_dir.mkdir()
                victim = replacement_dir / "victim.txt"
                victim.write_text("do-not-delete")

                real_reopen = qualification._reopen_stack_frame
                did_swap = {"done": False}
                before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None

                def swap_before_reopen(stack, index, open_indices, budget):
                    if not did_swap["done"]:
                        did_swap["done"] = True
                        evict_target.rename(evict_moved)
                        replacement_dir.rename(evict_target)
                    return real_reopen(stack, index, open_indices, budget)

                with patch.object(qualification, "MAX_OPEN_CLEANUP_DIRS", 2), \
                        patch.object(qualification, "_reopen_stack_frame", side_effect=swap_before_reopen), \
                        self.assertRaisesRegex(QualificationError, "changed during traversal"):
                    qualification.remove_tree(evict_root, evict_root)
                self.assertTrue(did_swap["done"])
                self.assertEqual("do-not-delete", (evict_target / "victim.txt").read_text())
                if before_fds is not None:
                    self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))
                qualification.remove_tree(evict_moved, evict_moved)
                qualification.remove_tree(evict_root, evict_root)
            finally:
                outside_run.chmod(0o700)
                (outside_run / "docker").chmod(0o700)
                keep.chmod(0o600)

    def test_remove_tree_fails_loudly_when_proc_self_fd_is_unavailable_for_0000_dir(self):
        if not hasattr(os, "O_PATH"):
            self.skipTest("requires O_PATH")
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent) / "run"
            secrets = root / "p/cameraagents/instance/config/secrets"
            secrets.mkdir(parents=True)
            token = secrets / "LifecycleControl__Token"
            token.write_text("secret")
            secrets.chmod(0o000)
            try:
                def missing_proc_chmod(target, mode, **kwargs):
                    self.assertTrue(str(target).startswith("/proc/self/fd/"))
                    raise FileNotFoundError(errno.ENOENT, "No such file or directory", target)

                with patch.object(qualification.os, "chmod", side_effect=missing_proc_chmod):
                    with self.assertRaisesRegex(QualificationError, "/proc/self/fd"):
                        qualification.remove_tree(secrets, root)
                    with self.assertRaisesRegex(QualificationError, "credential scrub did not complete"):
                        qualification.cleanup_run(Mock(), root, "instance")
                secrets.chmod(0o700)
                self.assertEqual("secret", token.read_text())
            finally:
                secrets.chmod(0o700)

    def test_remove_tree_cleans_100_level_0500_tree_under_64_fd_rlimit_with_production_budget(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent) / "run-rlimit"
            root.mkdir()
            deep = root / "deep"
            deep.mkdir()
            depth = 100
            current_fd = os.open(deep, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
            try:
                for level in range(depth):
                    os.mkdir("d", dir_fd=current_fd)
                    next_fd = os.open("d", os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=current_fd)
                    try:
                        if level == depth - 1:
                            file_fd = os.open("leaf.txt", os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o444, dir_fd=next_fd)
                            os.close(file_fd)
                            os.mkdir("locked", dir_fd=next_fd)
                            os.chmod("locked", 0o000, dir_fd=next_fd)
                        os.fchmod(current_fd, 0o500)
                    except BaseException:
                        os.close(next_fd)
                        raise
                    os.close(current_fd)
                    current_fd = next_fd
                os.fchmod(current_fd, 0o500)
            finally:
                os.close(current_fd)

            script = "\n".join((
                "import os, resource, sys",
                "from pathlib import Path",
                f"sys.path.insert(0, {str(REPO / 'scripts' / 'lib')!r})",
                "import cameraagent_silo_qualification as qualification",
                "assert qualification.MAX_OPEN_CLEANUP_DIRS == 64",
                "soft, hard = resource.getrlimit(resource.RLIMIT_NOFILE)",
                "resource.setrlimit(resource.RLIMIT_NOFILE, (64, min(64, hard) if hard != resource.RLIM_INFINITY else 64))",
                "before = len(os.listdir('/proc/self/fd')) if Path('/proc/self/fd').is_dir() else None",
                f"root = Path({str(root)!r})",
                "qualification.remove_tree(root, root)",
                "assert not root.exists()",
                "if before is not None:",
                "    after = len(os.listdir('/proc/self/fd'))",
                "    assert after == before, f'fd leak: {before} -> {after}'",
            ))
            result = subprocess.run(
                [sys.executable, "-W", "error", "-c", script],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(0, result.returncode, f"stdout={result.stdout!r}\nstderr={result.stderr!r}")
            self.assertFalse(root.exists())

    def test_remove_tree_rejects_cross_device_0500_and_0000_dirs_before_chmod(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None
            real_fstat = os.fstat

            def spoof_dev_for(target_dir):
                target_stat = os.lstat(target_dir)
                target_dev, target_ino = target_stat.st_dev, target_stat.st_ino

                def fake_fstat(fd):
                    result = real_fstat(fd)
                    if result.st_dev == target_dev and result.st_ino == target_ino:
                        values = list(result)
                        values[stat.ST_DEV] = target_dev + 1
                        return os.stat_result(values)
                    return result

                return fake_fstat

            for mode in (0o500, 0o000):
                # Recursive descent into a cross-device directory must fail before any chmod/fchmod.
                with self.subTest(path="recursive", mode=oct(mode)):
                    run = base / f"xdev-recursive-{mode:o}"
                    mounted = run / "mounted"
                    mounted.mkdir(parents=True)
                    keep = mounted / "keep.txt"
                    keep.write_text("do-not-delete")
                    fake_fstat = spoof_dev_for(mounted)
                    mounted.chmod(mode)
                    try:
                        with patch.object(qualification.os, "fstat", side_effect=fake_fstat), \
                                self.assertRaisesRegex(QualificationError, "crossed filesystem boundary"):
                            qualification.remove_tree(run, run)
                        self.assertEqual(mode, stat.S_IMODE(os.lstat(mounted).st_mode))
                    finally:
                        mounted.chmod(0o700)
                    self.assertEqual("do-not-delete", keep.read_text())

                # Intermediate credential-path traversal into a cross-device directory must fail before chmod.
                with self.subTest(path="credential-intermediate", mode=oct(mode)):
                    run = base / f"xdev-cred-mid-{mode:o}"
                    intermediate = run / "p/cameraagents"
                    config = intermediate / "instance/config"
                    config.mkdir(parents=True)
                    keep = config / "secret.txt"
                    keep.write_text("keep-secret")
                    fake_fstat = spoof_dev_for(intermediate)
                    intermediate.chmod(mode)
                    try:
                        with patch.object(qualification.os, "fstat", side_effect=fake_fstat), \
                                self.assertRaisesRegex(QualificationError, "credential directory crossed filesystem boundary"):
                            qualification.remove_tree(config, run)
                        self.assertEqual(mode, stat.S_IMODE(os.lstat(intermediate).st_mode))
                    finally:
                        intermediate.chmod(0o700)
                    self.assertEqual("keep-secret", keep.read_text())

                # Leaf credential-path directory crossing devices (even if lstat matched) must fail before chmod.
                with self.subTest(path="credential-leaf", mode=oct(mode)):
                    run = base / f"xdev-cred-leaf-{mode:o}"
                    leaf = run / "p/cameraagents/instance/config"
                    leaf.mkdir(parents=True)
                    keep = leaf / "secret.txt"
                    keep.write_text("keep-leaf")
                    fake_fstat = spoof_dev_for(leaf)
                    leaf.chmod(mode)
                    try:
                        with patch.object(qualification.os, "fstat", side_effect=fake_fstat), \
                                self.assertRaisesRegex(QualificationError, "credential directory crossed filesystem boundary"):
                            qualification.remove_tree(leaf, run)
                        self.assertEqual(mode, stat.S_IMODE(os.lstat(leaf).st_mode))
                    finally:
                        leaf.chmod(0o700)
                    self.assertEqual("keep-leaf", keep.read_text())

            if before_fds is not None:
                self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))

    def test_remove_tree_rejects_replacement_root_and_child_directory_inodes_before_chmod(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None

            for mode in (0o500, 0o000):
                # Replacement root directory swapped between canonical() and _open_boundary_parent() fails before chmod.
                with self.subTest(case="root-swap-after-canonical", mode=oct(mode)):
                    run = base / f"swap-root-{mode:o}"
                    moved = base / f"moved-root-{mode:o}"
                    replacement = base / f"replacement-root-{mode:o}"
                    run.mkdir()
                    (run / "orig.txt").write_text("orig")
                    replacement.mkdir()
                    (replacement / "victim.txt").write_text("do-not-delete")
                    replacement.chmod(mode)
                    real_canonical = qualification.canonical
                    swapped = {"done": False}

                    def canonical_then_swap_root(value, *, exists=True):
                        result = real_canonical(value, exists=exists)
                        if not swapped["done"] and result == run:
                            swapped["done"] = True
                            run.rename(moved)
                            replacement.rename(run)
                        return result

                    try:
                        with patch.object(qualification, "canonical", side_effect=canonical_then_swap_root), \
                                self.assertRaisesRegex(QualificationError, "changed before removal"):
                            qualification.remove_tree(run, run)
                        self.assertTrue(swapped["done"])
                        self.assertEqual(mode, stat.S_IMODE(os.lstat(run).st_mode))
                    finally:
                        run.chmod(0o700)
                    self.assertEqual("do-not-delete", (run / "victim.txt").read_text())

                # Explicit expected_root_identity mismatch fails before chmod or deletion.
                with self.subTest(case="explicit-root-identity-mismatch", mode=oct(mode)):
                    run = base / f"explicit-root-{mode:o}"
                    other = base / f"other-root-{mode:o}"
                    run.mkdir()
                    (run / "victim.txt").write_text("do-not-delete")
                    other.mkdir()
                    other_stat = os.lstat(other)
                    run.chmod(mode)
                    try:
                        with self.assertRaisesRegex(QualificationError, "changed before removal"):
                            qualification.remove_tree(run, run, expected_root_identity=(other_stat.st_dev, other_stat.st_ino))
                        self.assertEqual(mode, stat.S_IMODE(os.lstat(run).st_mode))
                    finally:
                        run.chmod(0o700)
                    self.assertEqual("do-not-delete", (run / "victim.txt").read_text())

                # Child directory swapped between os.scandir() and _open_directory() fails before chmod or descent.
                with self.subTest(case="child-swap-after-scandir", mode=oct(mode)):
                    run = base / f"swap-child-{mode:o}"
                    child = run / "child"
                    moved_child = base / f"moved-child-{mode:o}"
                    replacement_child = base / f"replacement-child-{mode:o}"
                    child.mkdir(parents=True)
                    (child / "orig.txt").write_text("orig")
                    replacement_child.mkdir()
                    (replacement_child / "victim.txt").write_text("do-not-delete")
                    real_open_dir = qualification._open_directory
                    swapped = {"done": False}

                    def open_dir_after_child_swap(name, *args, **kwargs):
                        if not swapped["done"] and name == "child":
                            swapped["done"] = True
                            child.rename(moved_child)
                            replacement_child.rename(child)
                            child.chmod(mode)
                        return real_open_dir(name, *args, **kwargs)

                    try:
                        with patch.object(qualification, "_open_directory", side_effect=open_dir_after_child_swap), \
                                self.assertRaisesRegex(QualificationError, "changed during traversal"):
                            qualification.remove_tree(run, run)
                        self.assertTrue(swapped["done"])
                        self.assertEqual(mode, stat.S_IMODE(os.lstat(child).st_mode))
                    finally:
                        for candidate in (child, replacement_child):
                            if candidate.exists():
                                candidate.chmod(0o700)
                    self.assertEqual("do-not-delete", (child / "victim.txt").read_text())

            # cleanup_run pins root identity once so a swap during docker.cleanup() or before final removal is rejected.
            with self.subTest(case="cleanup-run-root-swap-during-docker-cleanup"):
                run = base / "cleanup-swap-docker"
                moved = base / "cleanup-moved-docker"
                replacement = base / "cleanup-replacement-docker"
                (run / "docker").mkdir(parents=True)
                (run / "docker/config.json").write_text("{}")
                (replacement / "docker").mkdir(parents=True)
                (replacement / "docker/victim.txt").write_text("do-not-delete")
                replacement.chmod(0o500)

                def swap_during_docker():
                    run.rename(moved)
                    replacement.rename(run)

                docker = Mock()
                docker.cleanup.side_effect = swap_during_docker
                try:
                    with self.assertRaisesRegex(QualificationError, "credential scrub did not complete"):
                        qualification.cleanup_run(docker, run, "instance")
                    self.assertEqual(0o500, stat.S_IMODE(os.lstat(run).st_mode))
                finally:
                    run.chmod(0o700)
                self.assertEqual("do-not-delete", (run / "docker/victim.txt").read_text())

            with self.subTest(case="cleanup-run-root-swap-before-final-remove"):
                run = base / "cleanup-swap-final"
                moved = base / "cleanup-moved-final"
                replacement = base / "cleanup-replacement-final"
                run.mkdir()
                replacement.mkdir()
                (replacement / "victim.txt").write_text("do-not-delete")
                replacement.chmod(0o500)
                real_remove_tree = qualification.remove_tree
                swapped = {"done": False}

                def swap_before_final_remove(path, boundary, **kwargs):
                    if not swapped["done"] and Path(path) == run and Path(boundary) == run:
                        swapped["done"] = True
                        run.rename(moved)
                        replacement.rename(run)
                    return real_remove_tree(path, boundary, **kwargs)

                try:
                    with patch.object(qualification, "remove_tree", side_effect=swap_before_final_remove), \
                            self.assertRaisesRegex(QualificationError, "changed before removal"):
                        qualification.cleanup_run(Mock(), run, "instance")
                    self.assertTrue(swapped["done"])
                    self.assertEqual(0o500, stat.S_IMODE(os.lstat(run).st_mode))
                finally:
                    run.chmod(0o700)
                self.assertEqual("do-not-delete", (run / "victim.txt").read_text())

            # Ancestor renamed after _open_boundary_parent() is caught by /proc/self/fd path check before chmod.
            if Path("/proc/self/fd").is_dir():
                with self.subTest(case="parent-renamed-after-boundary-open"):
                    real_parent = base / "rename-parent"
                    moved_parent = base / "rename-parent-moved"
                    run = real_parent / "run"
                    run.mkdir(parents=True)
                    (run / "victim.txt").write_text("do-not-delete")
                    run.chmod(0o500)
                    real_open_parent = qualification._open_boundary_parent

                    def open_parent_then_rename(boundary):
                        fd, name = real_open_parent(boundary)
                        real_parent.rename(moved_parent)
                        return fd, name

                    try:
                        with patch.object(qualification, "_open_boundary_parent", side_effect=open_parent_then_rename), \
                                self.assertRaisesRegex(QualificationError, "left the disposable root"):
                            qualification.remove_tree(run, run)
                        self.assertEqual(0o500, stat.S_IMODE(os.lstat(moved_parent / "run").st_mode))
                    finally:
                        (moved_parent / "run").chmod(0o700)
                    self.assertEqual("do-not-delete", (moved_parent / "run/victim.txt").read_text())

            if before_fds is not None:
                self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))

    def test_cleanup_fails_when_pinned_root_disappears_while_tolerating_missing_credential_subpaths(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None

            # Moving the pinned run root during Docker cleanup must fail cleanup_run loudly.
            with self.subTest(case="root-moved-during-docker-cleanup"):
                run = base / "moved-during-docker"
                moved = base / "moved-during-docker-elsewhere"
                (run / "docker").mkdir(parents=True)
                (run / "docker/config.json").write_text("{}")
                docker = Mock()
                docker.cleanup.side_effect = lambda: run.rename(moved)
                with self.assertRaisesRegex(QualificationError, "credential scrub did not complete"):
                    qualification.cleanup_run(docker, run, "instance")
                self.assertFalse(run.exists())
                self.assertEqual("{}", (moved / "docker/config.json").read_text())

            # Moving the pinned run root after credential scrub and before final removal must fail loudly.
            with self.subTest(case="root-moved-before-final-remove"):
                run = base / "moved-before-final"
                moved = base / "moved-before-final-elsewhere"
                run.mkdir()
                (run / "retained.txt").write_text("still-here")
                real_remove_tree = qualification.remove_tree
                moved_flag = {"done": False}

                def move_before_final(path, boundary, **kwargs):
                    if not moved_flag["done"] and Path(path) == run and Path(boundary) == run:
                        moved_flag["done"] = True
                        run.rename(moved)
                    return real_remove_tree(path, boundary, **kwargs)

                with patch.object(qualification, "remove_tree", side_effect=move_before_final), \
                        self.assertRaisesRegex(QualificationError, "pinned cleanup root disappeared before removal"):
                    qualification.cleanup_run(Mock(), run, "instance")
                self.assertTrue(moved_flag["done"])
                self.assertEqual("still-here", (moved / "retained.txt").read_text())

            # Moving the boundary's parent directory away makes _open_boundary_parent return None and must fail when pinned.
            with self.subTest(case="boundary-parent-missing-when-pinned"):
                holder = base / "missing-holder"
                moved_holder = base / "moved-holder"
                run = holder / "run"
                run.mkdir(parents=True)
                run_stat = os.lstat(run)
                holder.rename(moved_holder)
                with self.assertRaisesRegex(QualificationError, "pinned cleanup root disappeared before removal"):
                    qualification.remove_tree(run, run, expected_root_identity=(run_stat.st_dev, run_stat.st_ino))

            # Moving the pinned root between root lstat and _open_directory must fail loudly.
            with self.subTest(case="root-moved-before-open-directory"):
                run = base / "moved-before-open"
                moved = base / "moved-before-open-elsewhere"
                run.mkdir()
                run_stat = os.lstat(run)
                real_open_dir = qualification._open_directory
                moved_flag = {"done": False}

                def move_then_open(name, *args, **kwargs):
                    if not moved_flag["done"] and name == run.name:
                        moved_flag["done"] = True
                        run.rename(moved)
                    return real_open_dir(name, *args, **kwargs)

                with patch.object(qualification, "_open_directory", side_effect=move_then_open), \
                        self.assertRaisesRegex(QualificationError, "pinned cleanup root disappeared before removal"):
                    qualification.remove_tree(run, run, expected_root_identity=(run_stat.st_dev, run_stat.st_ino))
                self.assertTrue(moved_flag["done"])
                self.assertTrue(moved.is_dir())

            # Unpinned absent root is still tolerated.
            with self.subTest(case="unpinned-absent-root-tolerated"):
                absent = base / "already-absent"
                qualification.remove_tree(absent, absent)
                qualification.cleanup_run(Mock(), absent, "instance")

            # Missing optional credential subpaths inside a present pinned root still succeed.
            with self.subTest(case="missing-credential-subpaths-in-present-pinned-root"):
                run = base / "present-pinned-root"
                run.mkdir()
                (run / "docker").mkdir()
                (run / "docker/config.json").write_text("{}")
                run_stat = os.lstat(run)
                qualification.remove_tree(
                    run / "mono/store-secrets",
                    run,
                    expected_root_identity=(run_stat.st_dev, run_stat.st_ino),
                )
                qualification.cleanup_run(Mock(), run, "instance", expected_root_identity=(run_stat.st_dev, run_stat.st_ino))
                self.assertFalse(run.exists())

            if before_fds is not None:
                self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))

    def test_cleanup_translates_enoent_after_clear_directory_on_final_root_removal(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None

            # Root moved right after _clear_directory() raises ENOENT at final root os.lstat().
            with self.subTest(case="cleanup-run-root-enoent-at-final-lstat"):
                run = base / "moved-after-clear-lstat"
                moved = base / "moved-after-clear-lstat-elsewhere"
                (run / "docker").mkdir(parents=True)
                (run / "docker/config.json").write_text("{}")
                (run / "leftover.txt").write_text("leftover")
                run_stat = os.lstat(run)
                run_identity = (run_stat.st_dev, run_stat.st_ino)
                real_clear_directory = qualification._clear_directory
                moved_flag = {"done": False}

                def clear_then_move(fd):
                    fd_stat = os.fstat(fd)
                    real_clear_directory(fd)
                    if not moved_flag["done"] and (fd_stat.st_dev, fd_stat.st_ino) == run_identity:
                        moved_flag["done"] = True
                        run.rename(moved)

                with patch.object(qualification, "_clear_directory", side_effect=clear_then_move), \
                        self.assertRaises(QualificationError) as raised:
                    qualification.cleanup_run(Mock(), run, "instance")
                self.assertEqual("pinned cleanup root disappeared before removal", str(raised.exception))
                self.assertNotIn(run.name, str(raised.exception))
                self.assertTrue(moved_flag["done"])
                self.assertFalse(run.exists())
                self.assertTrue(moved.is_dir())

            # Root moved between final root os.lstat() and os.rmdir() raises ENOENT at final root os.rmdir().
            with self.subTest(case="cleanup-run-root-enoent-at-final-rmdir"):
                run = base / "moved-before-final-rmdir"
                moved = base / "moved-before-final-rmdir-elsewhere"
                (run / "docker").mkdir(parents=True)
                (run / "docker/config.json").write_text("{}")
                (run / "leftover.txt").write_text("leftover")
                real_rmdir = qualification.os.rmdir
                moved_flag = {"done": False}

                def move_then_rmdir(target, *args, **kwargs):
                    if not moved_flag["done"] and target == run.name and kwargs.get("dir_fd") is not None:
                        moved_flag["done"] = True
                        run.rename(moved)
                    return real_rmdir(target, *args, **kwargs)

                with patch.object(qualification.os, "rmdir", side_effect=move_then_rmdir), \
                        self.assertRaises(QualificationError) as raised:
                    qualification.cleanup_run(Mock(), run, "instance")
                self.assertEqual("pinned cleanup root disappeared before removal", str(raised.exception))
                self.assertNotIn(run.name, str(raised.exception))
                self.assertTrue(moved_flag["done"])
                self.assertFalse(run.exists())
                self.assertTrue(moved.is_dir())

            # Direct remove_tree() on a root opened and pinned internally also translates post-clear ENOENT.
            with self.subTest(case="remove-tree-direct-root-enoent-at-final-lstat"):
                run = base / "direct-moved-after-clear"
                moved = base / "direct-moved-after-clear-elsewhere"
                run.mkdir()
                (run / "leftover.txt").write_text("leftover")
                real_clear_directory = qualification._clear_directory
                moved_flag = {"done": False}

                def clear_then_move_direct(fd):
                    real_clear_directory(fd)
                    if not moved_flag["done"]:
                        moved_flag["done"] = True
                        run.rename(moved)

                with patch.object(qualification, "_clear_directory", side_effect=clear_then_move_direct), \
                        self.assertRaises(QualificationError) as raised:
                    qualification.remove_tree(run, run)
                self.assertEqual("pinned cleanup root disappeared before removal", str(raised.exception))
                self.assertNotIn(run.name, str(raised.exception))
                self.assertTrue(moved_flag["done"])
                self.assertFalse(run.exists())
                self.assertTrue(moved.is_dir())

            if before_fds is not None:
                self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))

    def test_cleanup_tolerates_concurrent_enoent_on_non_root_entries(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None

            # Optional docker credential directory removed right before its final os.lstat().
            with self.subTest(case="docker-enoent-before-final-lstat"):
                run = base / "docker-enoent-lstat"
                docker_dir = run / "docker"
                docker_dir.mkdir(parents=True)
                (docker_dir / "config.json").write_text("{}")
                (run / "leftover.txt").write_text("leftover")
                docker_stat = os.lstat(docker_dir)
                docker_identity = (docker_stat.st_dev, docker_stat.st_ino)
                real_clear_directory = qualification._clear_directory
                triggered = {"done": False}

                def clear_then_remove_docker(fd):
                    fd_stat = os.fstat(fd)
                    real_clear_directory(fd)
                    if not triggered["done"] and (fd_stat.st_dev, fd_stat.st_ino) == docker_identity:
                        triggered["done"] = True
                        docker_dir.rmdir()

                with patch.object(qualification, "_clear_directory", side_effect=clear_then_remove_docker):
                    qualification.cleanup_run(Mock(), run, "instance")
                self.assertTrue(triggered["done"])
                self.assertFalse(run.exists())

            # Optional docker credential directory removed right before its final os.rmdir().
            with self.subTest(case="docker-enoent-before-final-rmdir"):
                run = base / "docker-enoent-rmdir"
                docker_dir = run / "docker"
                docker_dir.mkdir(parents=True)
                (docker_dir / "config.json").write_text("{}")
                (run / "leftover.txt").write_text("leftover")
                real_rmdir = qualification.os.rmdir
                triggered = {"done": False}

                def remove_before_final_rmdir(target, *args, **kwargs):
                    if not triggered["done"] and target == "docker" and kwargs.get("dir_fd") is not None:
                        triggered["done"] = True
                        real_rmdir(target, *args, **kwargs)
                    return real_rmdir(target, *args, **kwargs)

                with patch.object(qualification.os, "rmdir", side_effect=remove_before_final_rmdir):
                    qualification.cleanup_run(Mock(), run, "instance")
                self.assertTrue(triggered["done"])
                self.assertFalse(run.exists())

            # Non-directory optional credential leaf removed right before os.unlink().
            with self.subTest(case="docker-file-enoent-before-unlink"):
                run = base / "docker-file-enoent-unlink"
                run.mkdir()
                docker_file = run / "docker"
                docker_file.write_text("stale")
                (run / "leftover.txt").write_text("leftover")
                real_unlink = qualification.os.unlink
                triggered = {"done": False}

                def remove_before_leaf_unlink(target, *args, **kwargs):
                    if not triggered["done"] and target == "docker" and kwargs.get("dir_fd") is not None:
                        triggered["done"] = True
                        real_unlink(target, *args, **kwargs)
                    return real_unlink(target, *args, **kwargs)

                with patch.object(qualification.os, "unlink", side_effect=remove_before_leaf_unlink):
                    qualification.cleanup_run(Mock(), run, "instance")
                self.assertTrue(triggered["done"])
                self.assertFalse(run.exists())

            # Concurrent child removals inside _clear_directory(): unlink, _open_directory, lstat, rmdir, reopen.
            with self.subTest(case="clear-directory-child-enoent"):
                run = base / "clear-dir-child-enoent"
                docker_dir = run / "docker"
                (docker_dir / "vanish-open").mkdir(parents=True)
                (docker_dir / "vanish-lstat").mkdir(parents=True)
                (docker_dir / "vanish-rmdir").mkdir(parents=True)
                (docker_dir / "vanish-file.txt").write_text("gone")
                deep = docker_dir / "a" / "b" / "c" / "d"
                deep.mkdir(parents=True)
                (deep / "leaf.txt").write_text("deep")
                (run / "leftover.txt").write_text("leftover")

                real_open_dir = qualification._open_directory
                real_unlink = qualification.os.unlink
                real_lstat = qualification.os.lstat
                real_rmdir = qualification.os.rmdir
                real_reopen = qualification._reopen_stack_frame
                triggered = {"open": False, "unlink": False, "lstat": False, "rmdir": False, "reopen": False}

                def hooked_open_dir(name, *args, **kwargs):
                    if not triggered["open"] and name == "vanish-open" and kwargs.get("dir_fd") is not None:
                        triggered["open"] = True
                        (docker_dir / "vanish-open").rmdir()
                    return real_open_dir(name, *args, **kwargs)

                def hooked_unlink(name, *args, **kwargs):
                    if not triggered["unlink"] and name == "vanish-file.txt" and kwargs.get("dir_fd") is not None:
                        triggered["unlink"] = True
                        real_unlink(name, *args, **kwargs)
                    return real_unlink(name, *args, **kwargs)

                def hooked_lstat(name, *args, **kwargs):
                    if not triggered["lstat"] and name == "vanish-lstat" and kwargs.get("dir_fd") is not None:
                        triggered["lstat"] = True
                        (docker_dir / "vanish-lstat").rmdir()
                    return real_lstat(name, *args, **kwargs)

                def hooked_rmdir(name, *args, **kwargs):
                    if not triggered["rmdir"] and name == "vanish-rmdir" and kwargs.get("dir_fd") is not None:
                        triggered["rmdir"] = True
                        real_rmdir(name, *args, **kwargs)
                    return real_rmdir(name, *args, **kwargs)

                def hooked_reopen(stack, index, open_indices, budget):
                    if not triggered["reopen"] and stack[index][0] == "b":
                        triggered["reopen"] = True
                        (docker_dir / "a" / "b" / "c").rmdir()
                        (docker_dir / "a" / "b").rmdir()
                    return real_reopen(stack, index, open_indices, budget)

                with patch.object(qualification, "_cleanup_dir_budget", return_value=2), \
                        patch.object(qualification, "_open_directory", side_effect=hooked_open_dir), \
                        patch.object(qualification, "_reopen_stack_frame", side_effect=hooked_reopen), \
                        patch.object(qualification.os, "unlink", side_effect=hooked_unlink), \
                        patch.object(qualification.os, "lstat", side_effect=hooked_lstat), \
                        patch.object(qualification.os, "rmdir", side_effect=hooked_rmdir):
                    qualification.cleanup_run(Mock(), run, "instance")
                self.assertEqual({"open": True, "unlink": True, "lstat": True, "rmdir": True, "reopen": True}, triggered)
                self.assertFalse(run.exists())

            if before_fds is not None:
                self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))

    def test_remove_tree_pins_intermediate_credential_directory_identity_before_chmod(self):
        with tempfile.TemporaryDirectory() as parent:
            base = Path(parent)
            before_fds = len(os.listdir("/proc/self/fd")) if Path("/proc/self/fd").is_dir() else None

            for mode in (0o500, 0o000):
                with self.subTest(case="intermediate-swap-before-open", mode=oct(mode)):
                    run = base / f"cred-mid-swap-{mode:o}"
                    intermediate = run / "p/cameraagents"
                    config = intermediate / "instance/config"
                    config.mkdir(parents=True)
                    (config / "orig.txt").write_text("orig")
                    moved = base / f"cred-mid-moved-{mode:o}"
                    replacement = base / f"cred-mid-replacement-{mode:o}"
                    (replacement / "instance/config").mkdir(parents=True)
                    victim = replacement / "instance/config/secret.txt"
                    victim.write_text("do-not-delete")
                    orig_stat = os.lstat(intermediate)
                    expected_identity = (orig_stat.st_dev, orig_stat.st_ino)
                    real_open_dir = qualification._open_directory
                    observed = {"swapped": False, "expected_identity": None}

                    def swap_before_open(name, *args, **kwargs):
                        if not observed["swapped"] and name == "cameraagents":
                            observed["swapped"] = True
                            observed["expected_identity"] = kwargs.get("expected_identity")
                            intermediate.rename(moved)
                            replacement.rename(intermediate)
                            intermediate.chmod(mode)
                        return real_open_dir(name, *args, **kwargs)

                    try:
                        with patch.object(qualification, "_open_directory", side_effect=swap_before_open), \
                                self.assertRaisesRegex(QualificationError, "changed during traversal"):
                            qualification.remove_tree(config, run)
                        self.assertTrue(observed["swapped"])
                        self.assertEqual(expected_identity, observed["expected_identity"])
                        self.assertEqual(mode, stat.S_IMODE(os.lstat(intermediate).st_mode))
                    finally:
                        for candidate in (intermediate, replacement):
                            if candidate.exists():
                                candidate.chmod(0o700)
                    self.assertEqual("do-not-delete", (intermediate / "instance/config/secret.txt").read_text())

            with self.subTest(case="intermediate-non-directory-rejected"):
                run = base / "cred-mid-file"
                (run / "p").mkdir(parents=True)
                (run / "p/cameraagents").write_text("not-a-dir")
                with self.assertRaisesRegex(QualificationError, "credential directory left the disposable root"):
                    qualification.remove_tree(run / "p/cameraagents/instance/config", run)
                self.assertEqual("not-a-dir", (run / "p/cameraagents").read_text())

            if before_fds is not None:
                self.assertEqual(before_fds, len(os.listdir("/proc/self/fd")))


class RecoveryTests(unittest.TestCase):
    def test_promotion_between_sql_reads_is_rechecked(self):
        agent = Mock()
        record = dict(state="visible", generation=1, sequence=2, record_index=0)
        reads = [[{"state": "recorded"}], [record], [{"state": "visible"}],
                 [{"state": "visible"}], [record], [{"state": "visible"}]]
        with patch.object(qualification, "read_sql", side_effect=reads) as sql, \
                patch.object(qualification.time, "sleep"):
            self.assertEqual(record, qualification.reconciled_publication(agent, ("group", "revision"), committed=True))
        self.assertEqual([agent.publisher, agent.catalog, agent.publisher] * 2, [c.args[0] for c in sql.call_args_list])

    def test_partial_exposure_and_disappeared_recorded_group_fail_closed(self):
        agent = Mock()
        for publisher, catalog, committed in (
            ([{"state": "recorded"}], [{"state": "visible"}], True),
            ([], [], True),
        ):
            with self.subTest(publisher=publisher, catalog=catalog), \
                    patch.object(qualification, "read_sql", side_effect=[publisher, catalog, publisher]), \
                    patch.object(qualification.time, "monotonic", side_effect=[0, 0, 60]), \
                    patch.object(qualification.time, "sleep"), \
                    self.assertRaisesRegex(QualificationError, "did not reconcile"):
                qualification.reconciled_publication(agent, ("group", "revision"), committed=committed)

    def test_verify_waits_for_readiness_before_opening_witness(self):
        agent = Mock()
        agent.ready.side_effect = [None, {"seeded": True}]
        with patch.object(qualification, "private", side_effect=QualificationError("witness opened")) as witness, \
                patch.object(qualification, "canonical"), patch.object(qualification.time, "sleep"), \
                self.assertRaisesRegex(QualificationError, "witness opened"):
            qualification.verify(agent, {}, SimpleNamespace(witness="fixture", max_seconds=60), Mock(), 0, {})
        self.assertEqual(2, agent.ready.call_count)
        witness.assert_called_once()

    def test_semantic_readiness_reads_cutoff_after_stopping_writer(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            setting = root / "p/cameraagents/instance/config/secrets/CameraAgent__Silo__SecretKey"
            setting.parent.mkdir(parents=True)
            create_file(setting, "original")
            setting.chmod(0o600)
            agent, docker = Mock(), Mock()
            agent.api.side_effect = [(200, b""), (503, '{"checks":[{"name":"silo-storage","status":"Unhealthy"}]}')]

            def read_cursor(*args):
                docker.run.assert_called_once_with("container", "stop", "app", seconds=60)
                return [{"cursor": 41}]

            with patch.object(qualification, "read_sql", side_effect=read_cursor), \
                    patch.object(qualification, "admissions", side_effect=[[], [{}]]) as admissions:
                qualification.semantic_readiness(agent, docker, "app", root, {"instance": "instance"}, Mock())
            self.assertEqual([call(agent.admissions, 41)] * 2, admissions.call_args_list)
            self.assertEqual("original", setting.read_text())

    def test_archive_cold_boot_waits_through_worker_initialization(self):
        with tempfile.TemporaryDirectory() as parent:
            archive = qualification.Archive.__new__(qualification.Archive)
            archive.control = Path(parent)
            archive.profile = {"storeId": "archive"}
            reconnected = archive.control / "reconnected"
            reconnected.touch()
            os.utime(reconnected, ns=(10_000_000_000, 10_000_000_000))
            archive.wait = Mock(side_effect=[None, reconnected])
            archive.receipt = Mock(return_value={"receiptVersionId": "v1", "receiptSha256": "a" * 64})
            archive.status = Mock(side_effect=[{"state": state, "backlogCount": count} for state, count in (
                ("disabled", 0), ("disabled", 0), ("pending", 2), ("blocked", 2),
                ("reachable", 1), ("pending", 0), ("reachable", 0))])
            evidence, resources = Mock(), Mock()
            agent = Mock()
            with patch.multiple(qualification, read_sql=Mock(return_value=[{"cursor": 1}]),
                                admissions=Mock(return_value=[{}]), verify_publication=Mock(),
                                restore_selection=Mock(return_value={"verifiedBytes": 1}),
                                archive_journal_snapshot=Mock(return_value={}),
                                capture_metrics=Mock(return_value={"admissionMisses": 0}),
                                unix_ms=Mock(return_value=12300)), \
                    patch.object(qualification.time, "sleep"):
                metrics = archive.cold_boot(agent, Mock(), "app", evidence, {"groupId": "a" * 32}, resources, CADENCE)
                qualification.capture_metrics.assert_called_once_with(agent, CADENCE, 10000, 12300, include_edges=True)
            self.assertEqual([call("disconnected"), call("reconnected")], archive.wait.call_args_list)
            self.assertEqual(7, archive.status.call_count)
            self.assertEqual(2.3, metrics["archiveCatchUpSecondsUpperBound"])
            self.assertEqual({"admissionMisses": 0}, metrics["archiveCatchUpWindow"])
            self.assertEqual(0, evidence.write.call_args.args[0]["remainingBacklog"])
            self.assertEqual([call("archive-catch-up")] * 2 + [call("archive-catch-up", force=True)],
                             resources.sample.call_args_list[-3:])

    def test_archive_catch_up_retains_periodic_error_and_final_timeout_snapshots(self):
        with tempfile.TemporaryDirectory() as parent:
            raw = Path(parent)
            (raw / ".silo").mkdir()
            archive = qualification.Archive.__new__(qualification.Archive)
            archive.profile = {"storeId": "archive", "endpoint": "https://archive.test", "bucket": "archive-bucket"}
            archive.reader, archive.ca = ("reader", "secret"), raw / "ca.pem"
            publisher = raw / ".silo/publisher.db"
            with closing(sqlite3.connect(raw / ".silo/archive.db")) as db, db:
                db.execute("CREATE TABLE silo_meta(key, value)")
                db.execute("INSERT INTO silo_meta VALUES ('prefixGeneration', '1')")
                db.execute("CREATE TABLE archive_prefix(row_id, sequence, sha256)")
                db.execute("INSERT INTO archive_prefix VALUES (1, 42, 'prefix-sha')")
                db.execute("CREATE TABLE archive_work(state, reason, bytes, attempts, next_ticks)")
                db.executemany("INSERT INTO archive_work VALUES (?, ?, ?, ?, ?)", [
                    ("blocked", "archive-exact-version-pending", 100, 7, 200),
                    ("blocked", "archive-exact-version-pending", 300, 6, 100),
                    ("reachable", None, 900, 0, 400)])
            with closing(sqlite3.connect(publisher)) as db, db:
                db.execute("CREATE TABLE journal_head(head_key, generation, sequence, sha256)")
                db.execute("INSERT INTO journal_head VALUES (1, 1, 44, 'head-sha')")
                db.execute("CREATE TABLE journal_operations(generation, sequence, version_id)")
                db.execute("INSERT INTO journal_operations VALUES (1, 43, 'present'), (1, 44, 'missing')")

            now = 0
            def advance(seconds):
                nonlocal now
                now += seconds

            def status(_agent, *, deadline):
                self.assertEqual(300, deadline)
                self.assertLess(now, deadline)
                if 3 < now < 6:
                    raise ConnectionResetError()
                return {"state": "pending", "reason": "archive-journal-version-pending", "backlogCount": 2}

            archive.status = Mock(side_effect=status)
            source, destination = Mock(), Mock()
            calls = Mock()
            calls.attach_mock(source.open, "source")
            calls.attach_mock(destination.open, "destination")
            destination.open.side_effect = [(Mock(), Mock(status=200, getheader=Mock(return_value="present"))),
                                            (Mock(), Mock(status=404, getheader=Mock(return_value=None)))]
            destination.error_code.return_value = "NoSuchVersion"
            source.open.return_value = (Mock(), Mock(status=200, getheader=Mock(side_effect={
                "x-amz-replication-status": "FAILED", "x-amz-version-id": "missing"}.get)))
            events = raw / "events.jsonl"
            ledger = Ledger(events)
            try:
                with patch.multiple(qualification.time, monotonic=lambda: now, sleep=advance), \
                        patch.object(qualification, "S3", return_value=destination), \
                        patch.object(qualification.ssl, "create_default_context"), \
                        patch.object(qualification, "unix_ms", side_effect=lambda: 10000 + int(now * 1000)), \
                        self.assertRaisesRegex(QualificationError, "did not reach verified state"):
                    archive.finish_catch_up(SimpleNamespace(raw=raw, publisher=publisher, s3=source), ledger, Mock(), CADENCE, 10000)
            finally:
                ledger.close()
            rows = [json.loads(line) for line in events.read_text().splitlines()]
            self.assertGreater(len(rows), 25)
            self.assertLess(len(rows), 40)
            self.assertEqual(1, sum(row["error"] == "ConnectionResetError" for row in rows))
            self.assertTrue(all(row["status"]["reason"] == "archive-journal-version-pending" for row in rows))
            self.assertEqual(2, rows[-1]["status"]["backlogCount"])
            self.assertEqual({"generation": 1, "sequence": 42, "sha256": "prefix-sha"}, rows[-1]["verifiedPrefix"])
            self.assertEqual(44, rows[-1]["writerHead"]["sequence"])
            self.assertTrue(rows[-1]["final"])
            self.assertEqual("fail", rows[-1]["outcome"])
            self.assertEqual([{"state": "blocked", "reason": "archive-exact-version-pending", "count": 2,
                               "bytes": 400, "maxAttempts": 7, "earliestRetryTicks": 100}], rows[-1]["blockedReceipts"])
            probe = rows[-1]["journalProbe"]
            self.assertEqual("j/g000001/000000000044.json", probe["key"])
            self.assertEqual("missing", probe["versionId"])
            self.assertEqual({"http": 404, "s3Code": "NoSuchVersion", "returnedVersionId": None}, probe["destinationGet"])
            self.assertEqual({"http": 200, "replicationStatus": "FAILED", "returnedVersionId": "missing"}, probe["sourceHead"])
            self.assertEqual([call.destination("GET", "j/g000001/000000000043.json", version="present", timeout=2),
                              call.destination("GET", probe["key"], version="missing", timeout=2),
                              call.source("HEAD", probe["key"], version="missing", timeout=2)], calls.mock_calls)

    def test_archive_catch_up_rejects_late_zero_backlog(self):
        archive = qualification.Archive.__new__(qualification.Archive)
        archive.profile = {"storeId": "archive"}
        archive.status = Mock(return_value={"state": "reachable", "backlogCount": 0})
        archive.catch_up_diagnostics = Mock(return_value={})
        evidence, metrics = Mock(), Mock()
        with patch.multiple(qualification, unix_ms=Mock(side_effect=[10000, 310001]),
                            archive_journal_snapshot=Mock(return_value={}), capture_metrics=metrics), \
                self.assertRaisesRegex(QualificationError, "within 300 seconds"):
            archive.finish_catch_up(Mock(), evidence, Mock(), CADENCE, 10000)
        metrics.assert_not_called()
        self.assertEqual("fail", evidence.write.call_args.args[0]["outcome"])
        self.assertEqual(0, evidence.write.call_args.args[0]["status"]["backlogCount"])

    def test_week_capture_deadline_has_headroom_but_respects_command_deadline(self):
        agent, docker = Mock(), Mock()
        elapsed = WEEK * CADENCE + 61
        agent.sample.side_effect = RuntimeError("still sampling")
        docker.command.deadline = elapsed + 100
        with patch.object(qualification.time, "monotonic", side_effect=[0, 0, elapsed]), \
                self.assertRaisesRegex(RuntimeError, "still sampling"):
            qualification.measure_trial(agent, docker, "silo", 0, Mock(), WEEK, CADENCE, Mock())
        docker.command.deadline = elapsed - 1
        with patch.object(qualification.time, "monotonic", side_effect=[0, 0, elapsed]), \
                self.assertRaisesRegex(QualificationError, "publication target"):
            qualification.measure_trial(agent, docker, "silo", 0, Mock(), WEEK, CADENCE, Mock())

    def test_power_loss_checks_unwitnessed_stages_and_reports_boundary_and_tail(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            path = root / "witness.jsonl"
            runtime = {"osync": "on"}
            state = {"source": {"commit": "a" * 40}, "instance": "instance", "bootId": "pre-cut"}
            chain = Witness(Ledger(path))
            chain.write({"kind": "header", "format": FORMAT, **state, "runtime": runtime, "faultWindow": "staging"})
            chain.write({"kind": "publication", "groupId": "prior", "revisionId": "raw-1"})
            chain.write({"kind": "admission", "capture": "prior", "sequence": 1, "sha256": "b" * 64,
                         "length": 9, "committedMs": 1767225600000})
            chain.write({"kind": "checkpoint", "publications": 1, "boundaries": ["staging"],
                         "utc": "2026-01-01T00:00:00+00:00", "inFlight": []})
            chain.close()
            path.chmod(0o600)
            with path.open("ab") as output:
                output.write(b'{"ordinal":5')
            args = SimpleNamespace(witness=path, fault_utc="2026-01-01T00:00:00.250+00:00", max_seconds=60)
            reads = [[{"groupId": "unwitnessed", "revisionId": "raw-1", "state": "abandoned"}], [{"state": "visible"}],
                     [{"sha256": "b" * 64, "length": 9, "state": "committed"}], [{"sha256": "b" * 64, "length": 9}]]
            agent, evidence, reconcile = Mock(), Mock(), Mock(return_value=None)
            with patch.multiple(qualification, read_sql=Mock(side_effect=reads), verify_publication=Mock(return_value=9),
                                reconciled_publication=reconcile, BOOT_ID=Mock(read_text=Mock(return_value="post-cut\n"))), \
                    patch.object(qualification.time, "monotonic", return_value=1):
                metrics = qualification.verify(agent, state, args, evidence, 0, runtime)
            reconcile.assert_called_once_with(agent, ("unwitnessed", "raw-1"), committed=False)
            report(root, "release", "amd64", {}, metrics, {"power-loss": "pass"})
            observations = json.loads((root / "report.json").read_text())["observations"]
            self.assertEqual("staging", observations["recordedFaultWindow"])
            self.assertEqual(0.25, observations["boundaryGapSeconds"])
            self.assertIs(True, observations["truncatedTailIgnored"])
            self.assertEqual({"hidden": 1}, evidence.write.call_args.args[0]["reconciliation"])


class PowerLossWitnessTests(unittest.TestCase):
    def setUp(self):
        root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        boot_id = root / "boot-id"
        boot_id.write_text("post-cut\n")
        self.enterContext(patch.object(qualification, "BOOT_ID", boot_id))
        self.path = root / "witness.jsonl"
        self.runtime = {"osync": "on"}
        self.state = {"source": {"commit": "a" * 40}, "instance": "instance", "bootId": "pre-cut"}
        self.args = SimpleNamespace(witness=self.path, fault_utc="2026-01-01T00:00:00.250+00:00",
                                    fault_window="staging", max_seconds=60)
        database = root / "cameraagent.db"
        self.agent = Mock(admissions=database, catalog=database, publisher=database)
        self.payload = b"Wave 4 raw capture"
        checksum = hashlib.sha256(self.payload).hexdigest()
        capture = "b" * 32
        self.admission = {"kind": "admission", "capture": capture, "sequence": 1, "sha256": checksum,
                          "length": len(self.payload), "committedMs": 1767225600000, "startedMs": 1767225599750}
        self.publication = {"kind": "publication", "groupId": capture, "revisionId": "raw-1",
                            "generation": 1, "sequence": 2, "ordinal": 0}
        self.checkpoint = {"kind": "checkpoint", "utc": "2026-01-01T00:00:00+00:00",
                           "publications": 1, "boundaries": ["staging"], "inFlight": []}
        self.db = self.enterContext(closing(sqlite3.connect(database)))
        self.db.executescript("""
            CREATE TABLE raw_captures(raw_capture_row_id INTEGER PRIMARY KEY, capture_id TEXT,
                capture_sequence INTEGER, payload_sha256, payload_length INTEGER, state TEXT,
                committed_unix_ms INTEGER, exposure_started_unix_ms INTEGER);
            CREATE TABLE centered_exposure_attempts(attempt_id TEXT, status TEXT, ordinal INTEGER);
            CREATE TABLE staged_groups(group_id TEXT, revision_id TEXT, state TEXT);
            CREATE TABLE publications(group_id TEXT, revision_id TEXT, state TEXT);
            CREATE TABLE publication_members(group_id TEXT, revision_id TEXT, role TEXT, sha256 TEXT,
                length INTEGER, store_id TEXT, bucket TEXT, key TEXT, version_id TEXT);
            """)
        with self.db:
            self.db.execute("INSERT INTO raw_captures VALUES (1, ?, 1, ?, ?, 'committed', ?, ?)",
                            (capture, checksum, len(self.payload),
                             self.admission["committedMs"], self.admission["startedMs"]))
            self.db.execute("INSERT INTO publications VALUES (?, 'raw-1', 'visible')", (capture,))
            self.db.execute("""
                INSERT INTO publication_members VALUES (?, 'raw-1', 'raw', ?, ?, 'store', 'bucket', 'p/raw', 'version')
                """, (capture, checksum, len(self.payload)))

    def write_witness(self, *events):
        self.path.unlink(missing_ok=True)
        chain = Witness(Ledger(self.path))
        try:
            chain.write({"kind": "header", "format": FORMAT, **self.state, "runtime": self.runtime,
                         "faultWindow": self.args.fault_window})
            for event in events:
                chain.write(event)
        finally:
            chain.close()

    def verify(self):
        self.path.chmod(0o600)
        self.evidence = Mock()
        with patch.object(qualification, "verify_publication", return_value=len(self.payload)), \
                patch.object(qualification.time, "monotonic", return_value=1):
            return qualification.verify(self.agent, self.state, self.args, self.evidence, 0, self.runtime)

    def test_arm_and_verify_accept_uppercase_digest_from_the_raw_journal(self):
        with self.db:
            self.db.execute("UPDATE raw_captures SET payload_sha256=?", (self.admission["sha256"].upper(),))
        self.agent.sample.return_value = [{key: value for key, value in self.publication.items() if key != "kind"}]
        pending = [{"groupId": self.admission["capture"], "revisionId": "raw-1", "state": "staged", "boundary": "staging"}]
        with patch.multiple(qualification, witness_output=Mock(return_value=Ledger(self.path)),
                            in_flight=Mock(return_value=pending), utc=Mock(return_value=self.checkpoint["utc"])), \
                patch.object(qualification.time, "monotonic", side_effect=[0, 0, 60]), \
                patch.object(qualification.time, "sleep"), \
                self.assertRaisesRegex(QualificationError, "arm deadline expired"):
            qualification.arm(self.agent, self.state, self.path.parent, self.args, 0, self.runtime)

        _, admitted, published, _ = Witness.events(self.path)
        self.assertEqual(self.admission, admitted)
        self.assertEqual(self.checkpoint["utc"], published["utc"])
        stored = self.db.execute("SELECT payload_sha256 FROM raw_captures").fetchone()[0]
        self.assertEqual(self.admission["sha256"].upper(), stored)
        self.assertEqual(0.25, self.verify()["boundaryGapSeconds"])
        self.assertEqual(1, self.evidence.write.call_args.args[0]["admissionsVerified"])

    def test_arm_reader_rejects_invalid_sha256_values(self):
        for checksum in ("G" * 64, "a" * 63, "a" * 65, "a" * 64 + "\n", "Ａ" * 64, b"a" * 64, None):
            with self.subTest(checksum=checksum):
                with self.db:
                    self.db.execute("UPDATE raw_captures SET payload_sha256=?", (checksum,))
                with self.assertRaisesRegex(QualificationError, "invalid.*SHA-256"):
                    admissions(self.agent.admissions)

    def test_verify_requires_witness_and_state_to_record_the_same_qualification_mode(self):
        self.write_witness(self.admission, self.publication, self.checkpoint)
        self.state["source"].update(PRE_BETA, version=DEV_VERSION)
        with self.assertRaisesRegex(QualificationError, "witness does not name this installation"):
            self.verify()
        self.write_witness(self.admission, self.publication, self.checkpoint)
        self.assertEqual("staging", self.verify()["recordedFaultWindow"])

    def test_verify_rejects_invalid_sha256_in_witness_or_recovered_journal(self):
        for checksum in ("G" * 64, "a" * 63, "a" * 65, "a" * 64 + "\n", None):
            with self.subTest(checksum=checksum):
                self.write_witness({**self.admission, "sha256": checksum}, self.publication, self.checkpoint)
                with self.assertRaisesRegex(QualificationError, "invalid.*SHA-256"):
                    self.verify()
                self.write_witness(self.admission, self.publication, self.checkpoint)
                with self.db:
                    self.db.execute("UPDATE raw_captures SET payload_sha256=?", (checksum,))
                with self.assertRaisesRegex(QualificationError, "invalid.*SHA-256"):
                    self.verify()
                self.evidence.write.assert_not_called()

    def test_verify_rejects_a_different_well_formed_sha256(self):
        with self.db:
            different = hashlib.sha256(b"different raw capture").hexdigest().upper()
            self.db.execute("UPDATE raw_captures SET payload_sha256=?", (different,))
        self.write_witness(self.admission, self.publication, self.checkpoint)
        with self.assertRaisesRegex(QualificationError, "witnessed admission did not survive"):
            self.verify()

    def test_verify_accepts_cut_at_checkpoint_and_at_freshness_limit(self):
        for cut_utc, gap in (("2026-01-01T00:00:00Z", 0), ("2026-01-01T00:00:02+00:00", 2)):
            with self.subTest(cut_utc=cut_utc):
                self.args.fault_utc = cut_utc
                self.write_witness({**self.admission, "sha256": self.admission["sha256"].upper()},
                                   self.publication, self.checkpoint)
                self.assertEqual(gap, self.verify()["boundaryGapSeconds"])

    def test_verify_rejects_admission_committed_after_cut(self):
        committed_ms = 1767225600251
        with self.db:
            self.db.execute("UPDATE raw_captures SET committed_unix_ms=?", (committed_ms,))
        self.write_witness(self.publication, self.checkpoint, {**self.admission, "committedMs": committed_ms})
        with self.assertRaisesRegex(QualificationError, "admission committed after the reported cut"):
            self.verify()
        self.evidence.write.assert_not_called()

    def test_verify_rejects_checkpoint_after_cut_despite_earlier_valid_window(self):
        self.write_witness(self.admission, self.publication, self.checkpoint,
                           {**self.checkpoint, "utc": "2026-01-01T00:00:00.250001+00:00", "boundaries": []})
        with self.assertRaisesRegex(QualificationError, "checkpoint.*after the reported cut"):
            self.verify()
        self.evidence.write.assert_not_called()

    def test_verify_rejects_publication_observed_after_cut(self):
        self.write_witness(self.admission, {**self.publication, "utc": "2026-01-01T00:00:00.251+00:00"},
                           self.checkpoint)
        with self.assertRaisesRegex(QualificationError, "publication observed after the reported cut"):
            self.verify()
        self.evidence.write.assert_not_called()

    def test_verify_rejects_stale_fault_window(self):
        self.write_witness(self.admission, self.publication, self.checkpoint)
        for cut_utc in ("2026-01-01T00:00:02.000001+00:00", "2026-01-01T00:00:10+00:00"):
            with self.subTest(cut_utc=cut_utc):
                self.args.fault_utc = cut_utc
                with self.assertRaisesRegex(QualificationError, "fault-window checkpoint is too old"):
                    self.verify()
                self.evidence.write.assert_not_called()

    def test_verify_rejects_window_superseded_by_a_different_boundary(self):
        self.write_witness(self.admission, self.publication, self.checkpoint,
                           {**self.checkpoint, "utc": "2026-01-01T00:00:00.125+00:00", "boundaries": ["object-write"]})
        with self.assertRaisesRegex(QualificationError, "latest checkpoint does not show the requested fault window"):
            self.verify()
        self.evidence.write.assert_not_called()

    def test_verify_rejects_malformed_admission_commit_times(self):
        for committed_ms in (None, "1767225600000", True):
            with self.subTest(committed_ms=committed_ms):
                self.write_witness({**self.admission, "committedMs": committed_ms}, self.publication, self.checkpoint)
                with self.assertRaisesRegex(QualificationError, "admission lacks a valid commit time"):
                    self.verify()

    def test_verify_requires_checkpoint_utc_and_nondecreasing_sample_order(self):
        for sample_utc, error in (
            ("2026-01-01T00:00:00", "checkpoint time must be a UTC timestamp"),
            ("2025-12-31T23:59:59+00:00", "checkpoint timestamps went backwards"),
        ):
            with self.subTest(sample_utc=sample_utc):
                self.write_witness(self.admission, self.publication, self.checkpoint,
                                   {**self.checkpoint, "utc": sample_utc})
                with self.assertRaisesRegex(QualificationError, error):
                    self.verify()

    def test_verify_requires_an_independent_cut_time_in_past_utc(self):
        self.write_witness(self.admission, self.publication, self.checkpoint)
        for cut_utc in ("invalid", "2026-01-01T00:00:00.250", "2026-01-01T01:00:00.250+01:00", "9999-01-01T00:00:00Z"):
            with self.subTest(cut_utc=cut_utc):
                self.args.fault_utc = cut_utc
                with self.assertRaisesRegex(QualificationError, "fault time must be an observed UTC timestamp in the past"):
                    self.verify()


class CaptureContinuityTests(unittest.TestCase):
    @staticmethod
    def retry_once(action, _seconds, message):
        return action() or qualification.require(False, message)

    def spool_agent(self, root):
        agent = Mock(admissions=root / "raw.db", catalog=root / "catalog.db")
        with closing(sqlite3.connect(agent.admissions)) as db, db:
            db.execute("CREATE TABLE raw_captures(raw_capture_row_id, capture_id, committed_unix_ms, state)")
            db.execute("CREATE TABLE silo_raw_admissions(raw_capture_row_id)")
        with closing(sqlite3.connect(agent.catalog)) as db, db:
            db.execute("CREATE TABLE publications(group_id, revision_id, state)")
        return agent

    def test_fault_scenarios_require_fresh_committed_admission_and_matching_raw_publication(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            compose = root / "p/cameraagents/instance/config/compose"
            compose.mkdir(parents=True)
            for name in ("compose.yml", "instance.env"):
                (compose / name).touch()
            witness = {"groupId": "old", "generation": 1, "sequence": 1, "ordinal": 0, "revisionId": "raw-1"}
            boundary = {"cursor": 42, "committedMs": 10000}
            position = {"generation": 3, "sequence": 500, "ordinal": 1}
            fresh = {"cursor": 43, "capture": "fresh", "committedMs": 30000, "state": "committed"}
            later = {"generation": 3, "sequence": 501, "ordinal": 0, "revisionId": "raw-1"}

            for scenario in ("Silo outage", "Silo replacement", "switchover"):
                for failure in ("admission", "publication", None):
                    with self.subTest(scenario=scenario, failure=failure):
                        agent, docker, evidence = Mock(), Mock(), Mock()
                        docker.inspect.return_value = {"State": {"Running": False}}
                        agent.api.side_effect = [(200, '{"version": 8}'), (200, "{}")]
                        unrelated = {**later, "groupId": "pre-boundary-admission"}
                        published = {**later, "groupId": fresh["capture"]}
                        agent.sample.return_value = [unrelated if failure == "publication" else published]

                        def sql(_path, query, params=()):
                            if "JOIN raw_captures" in query:
                                self.assertEqual((42, 28000), params)
                                stop = ("container", "kill", "--signal", "KILL", "old") if scenario == "Silo outage" \
                                    else ("container", "stop", "old")
                                self.assertEqual(stop, docker.run.call_args.args)
                                return [] if failure == "admission" else [fresh]
                            if "SELECT 1 FROM publications" in query:
                                self.assertEqual((fresh["capture"],), params)
                                return []
                            return [position] if "FROM publications" in query else [boundary]

                        def clock():
                            return 30001 if scenario == "Silo outage" and docker.run.called else 28000

                        with patch.multiple(qualification, retry=self.retry_once, read_sql=Mock(side_effect=sql),
                                            admissions=Mock(return_value=[] if failure == "admission" else [fresh]),
                                            wait_store=Mock(), unix_ms=clock, verify_publication=Mock(),
                                            installed_agent=Mock(return_value=(agent, "new", None, None))), \
                                patch.object(qualification.time, "sleep"):
                            actions = {
                                "Silo outage": lambda: qualification.silo_outage(agent, docker, "old", witness, evidence),
                                "Silo replacement": lambda: qualification.replace_silo(
                                    agent, docker, "old", root, {"instance": "instance"}, "amd64", witness, evidence, CADENCE),
                                "switchover": lambda: qualification.switchover(agent, docker, "app", evidence, witness),
                            }
                            if failure:
                                with self.assertRaisesRegex(QualificationError, "no new .*" + failure):
                                    actions[scenario]()
                                evidence.write.assert_not_called()
                            else:
                                actions[scenario]()
                                self.assertEqual(20, evidence.write.call_args.args[0]["captureGapSeconds"])
                                qualification.verify_publication.assert_called_with(agent.s3, published)
                        if failure == "admission":
                            agent.sample.assert_not_called()
                        else:
                            agent.sample.assert_called_once_with((3, 500, 1))

    def test_spooled_admission_requires_commit_at_or_after_stop_start(self):
        with tempfile.TemporaryDirectory() as parent:
            agent = self.spool_agent(Path(parent))
            with closing(sqlite3.connect(agent.admissions)) as db, db:
                db.executemany("INSERT INTO raw_captures VALUES (?, ?, ?, 'committed')",
                               [(1, "boundary", 10000), (2, "before", 27999), (3, "at-stop", 28000)])
                db.executemany("INSERT INTO silo_raw_admissions VALUES (?)", [(1,), (2,), (3,)])
            with patch.object(qualification, "retry", self.retry_once):
                spooled = qualification.spooled_admission(agent, {"cursor": 1}, "Silo outage", 28000)
            self.assertEqual({"cursor": 3, "capture": "atstop", "committedMs": 28000}, spooled)

    def test_spooled_admission_skips_visible_raw_even_if_the_queue_row_remains(self):
        with tempfile.TemporaryDirectory() as parent:
            agent = self.spool_agent(Path(parent))
            with closing(sqlite3.connect(agent.catalog)) as db, db:
                db.executemany("INSERT INTO publications VALUES (?, ?, ?)",
                               [("settled", "raw-1", "visible"), ("spooled", "raw-1", "pending"),
                                ("spooled", "single-1", "visible")])
            with closing(sqlite3.connect(agent.admissions)) as db, db:
                db.execute("INSERT INTO raw_captures VALUES (2, 'settled', 29999, 'committed')")
                db.execute("INSERT INTO silo_raw_admissions VALUES (2)")
                db.commit()

                with patch.object(qualification, "retry", self.retry_once):
                    with self.assertRaisesRegex(QualificationError, "no new committed spool admission"):
                        qualification.spooled_admission(agent, {"cursor": 1}, "Silo replacement", 28000)
                    db.execute("INSERT INTO raw_captures VALUES (3, 'spooled', 30001, 'committed')")
                    db.execute("INSERT INTO silo_raw_admissions VALUES (3)")
                    db.commit()
                    spooled = qualification.spooled_admission(agent, {"cursor": 1}, "Silo replacement", 28000)
            self.assertEqual({"cursor": 3, "capture": "spooled", "committedMs": 30001}, spooled)

    def test_replacement_times_through_prior_version_verification_and_separates_spool_wait(self):
        for commit_ms, expected_wait in ((29900, 0), (50000, 20)):
            with self.subTest(commit_ms=commit_ms), tempfile.TemporaryDirectory() as parent:
                root = Path(parent)
                compose = root / "p/cameraagents/instance/config/compose"
                compose.mkdir(parents=True)
                for name in ("compose.yml", "instance.env"):
                    (compose / name).touch()
                agent = self.spool_agent(root)
                docker, evidence = Mock(), Mock()
                now = 28000
                with closing(sqlite3.connect(agent.admissions)) as db, db:
                    db.execute("INSERT INTO raw_captures VALUES (1, 'old', 10000, 'committed')")
                    db.commit()

                    def advance(seconds):
                        nonlocal now
                        end = now + round(seconds * 1000)
                        if now < commit_ms <= end:
                            db.execute("INSERT INTO raw_captures VALUES (2, 'new', ?, 'committed')", (commit_ms,))
                            db.execute("INSERT INTO silo_raw_admissions VALUES (2)")
                            db.commit()
                        now = end

                    docker.run.side_effect = lambda *args, **_: advance(2) if args[:2] == ("container", "stop") else None
                    witness = {"groupId": "old"}

                    def verify_prior(_s3, row, *, recovery_deadline):
                        self.assertIs(witness, row)
                        self.assertGreater(recovery_deadline, now / 1000)
                        advance(.75)

                    def verify_continuity(*_args, **_kwargs):
                        advance(5)
                        return (commit_ms - 10000) / 1000

                    continuity = Mock(side_effect=verify_continuity)
                    with patch.multiple(qualification, unix_ms=lambda: now, raw_publication_cursor=Mock(return_value=(1, 1, 0)),
                                        installed_agent=Mock(return_value=(agent, "new", None, None)),
                                        wait_store=Mock(side_effect=lambda *_, **__: advance(.5)),
                                        verify_publication=verify_prior, verify_capture_continuity=continuity), \
                            patch.multiple(qualification.time, monotonic=lambda: now / 1000, sleep=advance):
                        _, _, metrics = qualification.replace_silo(
                            agent, docker, "old", root, {"instance": "instance"}, "amd64", witness, evidence, CADENCE)
                self.assertEqual({"cursor": 2, "capture": "new", "committedMs": commit_ms},
                                 continuity.call_args.kwargs["admitted"])
                self.assertEqual(3.25, metrics["replacementSeconds"])
                self.assertEqual(expected_wait, metrics["replacementSpoolAdmissionWaitSeconds"])
                self.assertEqual(3.25 + expected_wait, evidence.write.call_args.args[0]["outageSeconds"])

    def test_switchover_pause_checks_only_committed_admissions(self):
        for new_state, stage in (("missing_evidence", "stop"), ("quarantined", "start"),
                                 ("committed", "stop"), ("committed", "start")):
            with self.subTest(state=new_state, stage=stage), tempfile.TemporaryDirectory() as parent:
                agent = Mock(admissions=Path(parent) / "raw.db")
                agent.api.side_effect = [(200, '{"version": 8}'), (200, "{}")]
                docker = Mock()
                docker.inspect.return_value = {"State": {"Running": False}}
                with closing(sqlite3.connect(agent.admissions)) as db, db:
                    db.execute("CREATE TABLE raw_captures(raw_capture_row_id, committed_unix_ms, state)")
                    db.execute("INSERT INTO raw_captures VALUES (1, 10000, 'committed')")
                    db.commit()

                    def transition(_container, action, _app, **_):
                        if action == stage:
                            db.execute("INSERT INTO raw_captures VALUES (2, 30000, ?)", (new_state,))
                            db.commit()

                    docker.run.side_effect = transition
                    continuity = Mock(return_value=20)
                    with patch.multiple(qualification, raw_publication_cursor=Mock(return_value=(1, 1, 0)),
                                        verify_publication=Mock(), verify_capture_continuity=continuity):
                        if new_state == "committed":
                            with self.assertRaisesRegex(QualificationError, "admitted .*durable pause"):
                                qualification.switchover(agent, docker, "app", Mock(), {})
                            continuity.assert_not_called()
                        else:
                            qualification.switchover(agent, docker, "app", Mock(), {})
                            continuity.assert_called_once()


class CampaignTests(unittest.TestCase):
    def setUp(self):
        self.addCleanup(os.umask, os.umask(0o077))
        self.parent = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.socket = self.parent / "docker.sock"
        self.socket.touch()
        self.runner = Mock(deadline=qualification.time.monotonic() + 60)
        self.runner.run.return_value = "3" * 40 + "\n"
        self.docker = Mock()
        self.docker.native_arch.return_value = "amd64"

    def arguments(self, root, output):
        return ["--root", str(root), "--output", str(output), "--docker-socket", str(self.socket),
                "--release-dir", "release", "--camera-config", "fixture"]

    def test_tooling_commit_failure_precedes_installation(self):
        root, output = self.parent / "run", self.parent / "evidence"
        self.runner.run.side_effect = QualificationError("git command failed (exit 128)")
        check_root = Mock(return_value=root)
        install = Mock(side_effect=AssertionError("installer reached before tooling commit check"))
        docker = Mock(return_value=self.docker)
        with patch.multiple(qualification, Commands=Mock(return_value=self.runner), check_root=check_root,
                            Docker=docker, install_release=install, full_fixture=Mock(), cleanup_run=Mock()), \
                self.assertRaisesRegex(QualificationError, "git command failed"):
            qualification.main(self.arguments(root, output))
        self.runner.run.assert_called_once_with(["git", "rev-parse", "HEAD"], cwd=REPO)
        check_root.assert_not_called()
        docker.assert_not_called()
        install.assert_not_called()
        self.assertFalse(root.exists())
        self.assertFalse(output.exists())

    def test_archive_campaign_checks_each_restore_window_and_catch_up(self):
        good = {"admissionsObserved": 1, "publicationsObserved": 1, "admissionMisses": 0,
                "publicationP95Seconds": 2, "publicationP99Seconds": 3}
        no_overlap = {**good, "publicationsObserved": 0, "publicationP95Seconds": None, "publicationP99Seconds": None}
        missed = {**good, "admissionMisses": 1}
        for case, (local, archive_window, catch_up, expected) in enumerate((
                (good, good, good, "pass"),
                (no_overlap, good, good, "insufficient-overlap"),
                (good, no_overlap, good, "insufficient-overlap"),
                (good, good, no_overlap, "insufficient-overlap"),
                (good, missed, good, "outside-budget"),
                (good, good, missed, "outside-budget"),
                (no_overlap, missed, good, "outside-budget"))):
            with self.subTest(case=case, expected=expected):
                root, output = self.parent / f"run-{case}", self.parent / f"evidence-{case}"
                archive = Mock()
                archive.exact_windows.return_value = {"archiveRestoreWindows": {"hour": good, "day": archive_window,
                                                                               "week": good}}
                local_window = {**good, "byWindow": {"hour": local, "day": good, "week": good}}
                measured = {"admissionMisses": 0, "restoreWindow": local_window, "archiveCatchUpWindow": catch_up}
                scenarios = {"concurrent-restores": qualification.restore_concurrency(local_window)}
                install = Mock(return_value=(None, "silo", 0, {}, {}, {"source": {}}, "app", archive))
                with patch.multiple(qualification, Commands=Mock(return_value=self.runner),
                                    check_root=Mock(return_value=root), Docker=Mock(return_value=self.docker),
                                    install_release=install, full_fixture=Mock(return_value={}),
                                    measure_trial=Mock(return_value=(measured, scenarios, {})),
                                    measure_capture_window=lambda _agent, _cadence, _resources, _name, action: (action(), good),
                                    compare_compression=Mock(),
                                    ResourceSamples=Mock(return_value=Mock(metrics=Mock(return_value={}))),
                                    switchover=Mock(return_value={}), semantic_readiness=Mock(),
                                    replace_silo=Mock(return_value=(None, "replacement", {})), cleanup_run=Mock()):
                    self.assertEqual(0, qualification.main([*self.arguments(root, output), "--archive-profile", "archive"]))
                result = json.loads((output / "report.json").read_text())
                self.assertEqual(expected, result["scenarios"]["concurrent-restores"])
                self.assertEqual(archive_window, result["observations"]["archiveRestoreWindows"]["day"])
                self.assertEqual(catch_up, result["observations"]["archiveCatchUpWindow"])


class PressureTests(unittest.TestCase):
    soft = 16 * 2**30
    target = soft - qualification.PRESSURE_FILL_SLACK_BYTES
    capacity = {"totalBytes": 28 * 2**30, "availableBytes": 27 * 2**30,
                "admissionHoldFloorBytes": 11 * 2**30, "admissionReleaseFloorBytes": 12 * 2**30,
                "pressureReclamationThresholdBytes": soft, "pressureReclamationActive": False,
                "captureAdmissionState": "accepting"}
    def test_pressure_warmup_matches_shipped_processing_defaults(self):
        source = REPO / "src" / "HVO.SkyMonitor.CameraAgent"
        settings = json.loads((source / "appsettings.json").read_text())
        maximum_inputs = settings["CameraAgent"]["ProcessingGraphs"]["MaximumWindowInputs"]
        self.assertEqual(maximum_inputs, qualification.FIXTURE_MAXIMUM_WINDOW_INPUTS)

        pipeline = source / "Components/PipelineBuilder/installer-defaults-6.pipeline.json"
        steps = {step["id"]: step for step in json.loads(pipeline.read_text())["steps"]}
        self.assertIn("RollingCombination", steps["CombinedPreview"]["dependsOn"])
        self.assertEqual(steps["RollingCombination"]["options"]["windowSize"], qualification.FIXTURE_ROLLING_WINDOW_SIZE)
        self.assertEqual(132, qualification.PRESSURE_PROTECTION_CAPTURES)
        self.assertEqual(2980, qualification.PRESSURE_WARMUP_SECONDS)

    def test_pressure_trial_distinguishes_warmup_headroom_and_allocation_cap(self):
        max_bytes = 1024 * 2**20
        args = SimpleNamespace(pressure="disabled", max_fill_mib=1024)
        witness = {"groupId": "group", "revisionId": "raw-1"}
        for amount, error in (
                (0, "at or below the soft pressure threshold after warmup.*storage headroom"),
                (qualification.PRESSURE_FILL_SLACK_BYTES, "at or below the soft pressure threshold"),
                (max_bytes + 1, "allocation exceeds its explicit maximum")):
            with self.subTest(amount=amount), tempfile.TemporaryDirectory() as parent:
                agent, docker, evidence = Mock(), Mock(), Mock()
                agent.api.return_value = (204, b"")
                docker.command.deadline = time.monotonic() + 60
                root = Path(parent)
                (root / "p/cameraagents/instance/silo").mkdir(parents=True)
                with patch.multiple(qualification, read_sql=Mock(return_value=[
                                        {"artifactId": "pinned", "revision": "1", "key": "pinned-key"}]),
                                    pressure_eligible_allocations=Mock(return_value=({"raw": 4096}, {"raw": "v1"})),
                                    pressure_capacity=Mock(return_value={**self.capacity, "availableBytes": self.target + amount}),
                                    capture_metrics=Mock(return_value={"admissionMisses": 0})), \
                        self.assertRaisesRegex(QualificationError, error):
                    qualification.pressure_trial(agent, docker, "app", "silo", root, {"instance": "instance"},
                                                 None, args, evidence, witness)
                agent.api.assert_called_once()
                self.assertFalse((root / "pressure-allocation").exists())
                docker.run.assert_not_called()

    def test_restart_requires_fresh_capture_and_preserves_persisted_reclaim_checkpoint(self):
        for loses_checkpoint in (False, True):
            with self.subTest(loses_checkpoint=loses_checkpoint), tempfile.TemporaryDirectory() as parent:
                raw = Path(parent)
                ledger = raw / ".silo/retention-v1.json"
                ledger.parent.mkdir()
                original = {"lastSettledAttemptId": "settled", "reclaim": {"entries": [{"attemptId": "settled"}]}}
                ledger.write_text(json.dumps(original))
                agent, docker, evidence = Mock(raw=raw), Mock(), Mock()
                boundary, cursor = {"cursor": 4}, (1, 5, 0)
                stale, fresh = {"startedMs": 9, "capture": "stale"}, {"startedMs": 11, "capture": "new"}
                capacity = {**self.capacity, "availableBytes": self.target, "pressureReclamationActive": True}
                health = {"httpStatus": 200, "status": "Healthy", "disk-pressure": "Healthy", "silo-storage": "Healthy"}

                def restart(*_args, **_kwargs):
                    if loses_checkpoint:
                        ledger.write_text(json.dumps({**original, "reclaim": None}))

                docker.run.side_effect = restart
                with patch.multiple(qualification, last_committed_admission=Mock(return_value=boundary),
                                    raw_publication_cursor=Mock(return_value=cursor), pressure_capacity=Mock(return_value=capacity),
                                    pressure_health=Mock(return_value=health), admissions=Mock(return_value=[stale, fresh]),
                                    verify_capture_continuity=Mock(), unix_ms=Mock(return_value=10)):
                    if loses_checkpoint:
                        with self.assertRaisesRegex(QualificationError, "persisted reclaim ledger changed"):
                            qualification.pressure_restart(agent, docker, "app", "silo", "disabled", evidence)
                        evidence.write.assert_not_called()
                    else:
                        result = qualification.pressure_restart(agent, docker, "app", "silo", "disabled", evidence)
                        self.assertEqual("new", result["freshVerifiedCapture"])
                        self.assertEqual(1, result["pendingReclaimVersions"])
                        self.assertTrue(result["reclaimLedgerPreserved"])
                    qualification.verify_capture_continuity.assert_called_once_with(
                        agent, boundary, cursor, "restart under pressure", admitted=fresh)
                docker.inspect.assert_has_calls([call("container", "app"), call("container", "silo")])
                docker.run.assert_called_once_with("container", "restart", "app", "silo", seconds=90)

    def test_hard_hold_requires_503_zero_admissions_and_release_above_hysteresis(self):
        for start, failure in ((9, None), (10, "unexpected-admission"), (11, "unexpected-admission"),
                               (13, None), (9, "early-release")):
            with self.subTest(exposure_started=start, failure=failure), tempfile.TemporaryDirectory() as parent:
                filler = Path(parent) / "hard-hold"
                agent, evidence = Mock(admissions=Path(parent) / "raw.db"), Mock()
                with closing(sqlite3.connect(agent.admissions)) as database, database:
                    database.execute("CREATE TABLE raw_captures(state, exposure_started_unix_ms, committed_unix_ms)")
                    database.execute("INSERT INTO raw_captures VALUES ('committed', ?, ?)", (start, max(11, start)))
                boundary, cursor = {"cursor": 4}, (1, 5, 0)
                fresh = {"startedMs": 13, "capture": "resumed"}
                clock = 10
                hard, release = self.capacity["admissionHoldFloorBytes"], self.capacity["admissionReleaseFloorBytes"]
                observed = []

                def capacity(_agent):
                    free = self.target - (filler.stat().st_size if filler.exists() else 0)
                    held = free < release and (failure != "early-release" or free < hard)
                    sample = {**self.capacity, "availableBytes": free, "pressureReclamationActive": True,
                              "captureAdmissionState": "disk-pressure" if held else "accepting"}
                    observed.append(sample)
                    return sample

                def health(_agent):
                    held = observed[-1]["captureAdmissionState"] == "disk-pressure"
                    status = "Unhealthy" if held else "Healthy"
                    return {"httpStatus": 503 if held else 200, "status": status, "disk-pressure": status,
                            "silo-storage": "Healthy"}

                def sleep(seconds):
                    nonlocal clock
                    clock += seconds

                with patch.multiple(qualification, last_committed_admission=Mock(return_value=boundary),
                                    raw_publication_cursor=Mock(return_value=cursor), pressure_capacity=Mock(side_effect=capacity),
                                    pressure_health=Mock(side_effect=health), admissions=Mock(return_value=[fresh]),
                                    verify_capture_continuity=Mock(), unix_ms=lambda: clock, CADENCE=2), \
                    patch.object(qualification.os, "posix_fallocate", create=True,
                                 side_effect=lambda fd, _, size: os.ftruncate(fd, size)), \
                    patch.object(qualification.time, "sleep", sleep):
                    if failure:
                        with self.assertRaisesRegex(QualificationError, "installed (admission hold|hard hold)"):
                            qualification.pressure_hard_hold(agent, filler, 8 * 2**30, "disabled", evidence)
                        qualification.verify_capture_continuity.assert_not_called()
                    else:
                        result = qualification.pressure_hard_hold(agent, filler, 8 * 2**30, "disabled", evidence)
                        self.assertLess(result["capped"]["capacity"]["availableBytes"], hard)
                        self.assertEqual((hard + release) // 2, result["hysteresis"]["capacity"]["availableBytes"])
                        self.assertEqual(503, result["hysteresis"]["health"]["httpStatus"])
                        self.assertGreaterEqual(result["released"]["capacity"]["availableBytes"], release)
                        self.assertEqual(0, result["admissionsWhileHeld"])
                        self.assertEqual((10, 12), (result["heldUnixMs"], result["releaseStartedUnixMs"]))
                        qualification.verify_capture_continuity.assert_called_once_with(
                            agent, boundary, cursor, "installed admission hold release", admitted=fresh)
                self.assertFalse(filler.exists())

    def test_pressure_resilience_restores_expiry_after_failed_phase(self):
        restore_timeout = TimeoutError("Sensitive request details")
        for failed_phase, restore_result, diagnostic in (
            ("restart", (204, b""), None),
            ("hold", (204, b""), None),
            ("hold", (503, b"Sensitive response details"), "HTTP 503"),
            ("hold", restore_timeout, "TimeoutError"),
            (None, (503, b""), "HTTP 503"),
            (None, restore_timeout, "TimeoutError"),
            (None, (204, b""), None),
        ):
            with self.subTest(failed_phase=failed_phase, diagnostic=diagnostic), \
                    tempfile.TemporaryDirectory() as parent, redirect_stderr(io.StringIO()) as diagnostics:
                root = Path(parent)
                agent = Mock()
                agent.api.side_effect = [(204, b""), restore_result]
                policy = {"expiryHeld": False, "roles": [{"role": "raw"}]}
                original = QualificationError("pressure phase failed")
                restart = Mock(side_effect=original if failed_phase == "restart" else None, return_value={"restart": True})
                hold = Mock(side_effect=original if failed_phase == "hold" else None, return_value={"hold": True})
                with patch.multiple(qualification, pressure_capacity=Mock(return_value=self.capacity),
                                    pressure_fill_plan=Mock(return_value=(self.target, 1024)),
                                    pressure_restart=restart, pressure_hard_hold=hold), \
                        patch.object(qualification.os, "posix_fallocate", create=True,
                                     side_effect=lambda fd, _, size: os.ftruncate(fd, size)):
                    def run():
                        return qualification.pressure_resilience(
                            agent, Mock(), "app", "silo", root, "disabled", policy, 4096, Mock())

                    if failed_phase:
                        with self.assertRaises(QualificationError) as raised:
                            run()
                        self.assertIs(original, raised.exception)
                    elif restore_result is restore_timeout:
                        with self.assertRaises(TimeoutError) as raised:
                            run()
                        self.assertIs(restore_timeout, raised.exception)
                    elif diagnostic:
                        with self.assertRaisesRegex(QualificationError, "expiry policy could not be restored.*HTTP 503"):
                            run()
                    else:
                        self.assertEqual({"pressureRestart": {"restart": True}, "pressureHardHold": {"hold": True}}, run())
                route = qualification.LIFECYCLE + "/silo/retention/policy"
                self.assertEqual([call(route, method="PUT", payload={**policy, "expiryHeld": True}),
                                  call(route, method="PUT", payload=policy)], agent.api.call_args_list)
                self.assertFalse((root / "pressure-restart-allocation").exists())
                self.assertEqual(failed_phase != "restart", hold.called)
                if diagnostic:
                    self.assertIn(diagnostic, diagnostics.getvalue())
                    self.assertNotIn("Sensitive", diagnostics.getvalue())
                else:
                    self.assertEqual("", diagnostics.getvalue())

    def test_pressure_campaign_does_not_report_clean_local(self):
        self.addCleanup(os.umask, os.umask(0o077))
        for mode in ("disabled", "unreachable", "full"):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as parent:
                root = Path(parent) / "run"
                output = Path(parent) / "evidence"
                docker_socket = Path(parent) / "docker.sock"
                docker_socket.touch()
                docker = Mock()
                docker.native_arch.return_value = "arm64"
                archive = Mock() if mode != "disabled" else None
                measure = Mock(return_value=({"admissionMisses": 0}, {"clean-local": "pass"}, {}))
                args = ["--root", str(root), "--output", str(output), "--docker-socket", str(docker_socket),
                        "--release-dir", "release", "--camera-config", "fixture", "--pressure", mode,
                        "--max-fill-mib", "1"]
                if archive:
                    args += ["--archive-profile", "archive"]
                runner = Mock(deadline=qualification.time.monotonic() + 60)
                runner.run.return_value = "3" * 40 + "\n"
                with patch.multiple(qualification, check_root=Mock(return_value=root), Docker=Mock(return_value=docker),
                                    Commands=Mock(return_value=runner),
                                    pressure_mount=Mock(), full_fixture=Mock(return_value={}), measure_trial=measure,
                                    install_release=Mock(return_value=(None, "silo", 0, {}, {}, {"source": {}}, "app", archive)),
                                    pressure_trial=Mock(return_value=("outside-admission-budget", {
                                        "pressureWarmupAdmissionMisses": 0, "pressureAdmissionMisses": 15})),
                                    compare_compression=Mock(),
                                    ResourceSamples=Mock(return_value=Mock(metrics=Mock(return_value={}))),
                                    switchover=Mock(return_value={}), semantic_readiness=Mock(),
                                    replace_silo=Mock(return_value=(None, "replacement", {})), cleanup_run=Mock()):
                    self.assertEqual(0, qualification.main(args))
                self.assertEqual(8, measure.call_args.args[5])
                report_data = json.loads((output / "report.json").read_text())
                runner.run.assert_called_once_with(["git", "rev-parse", "HEAD"], cwd=REPO)
                self.assertEqual("3" * 40, report_data["source"]["toolingCommit"])
                scenarios = report_data["scenarios"]
                self.assertEqual("outside-admission-budget", scenarios[f"pressure-{mode}"])
                self.assertEqual(15, report_data["observations"]["admissionMisses"])
                self.assertEqual("missing", scenarios["clean-local"])

    def test_unreachable_pressure_requires_fresh_last_copy_but_counts_replicated_allocations(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            pinned = {"artifactId": "a" * 32, "revision": "raw", "key": "p/full/aa/" + "a" * 64}
            key = "p/full/bb/" + "b" * 64
            fresh_other = "p/full/cc/" + "c" * 64
            older = "p/full/dd/" + "d" * 64
            survivor = "p/full/ee/" + "e" * 64
            expired = {"artifactId": "b" * 32, "revision": "raw", "captureId": "c" * 32, "key": key}
            expired_other = {**expired, "artifactId": "f" * 32, "captureId": "e" * 32, "key": fresh_other}
            agent, docker, evidence = Mock(), Mock(), Mock()
            now = 0
            first_aged_capture = 133 * CADENCE
            docker.command.deadline = 10000
            archive = Mock(control=root)
            archive.status.return_value = {"state": "blocked"}
            agent.s3.bucket = "fixture"
            source = root / "p/cameraagents/instance/silo"
            for payload_key in (key, fresh_other, older, survivor):
                (source / "fixture" / payload_key).mkdir(parents=True)
                create_file(source / "fixture" / payload_key / "xl.meta", "fixture blocks")
            agent.s3.object_versions.return_value = {"version"}
            fresh = [{"key": payload, "version": "version"} for payload in (key, fresh_other)]
            snapshots = iter(([], fresh, fresh))
            expiry_checks = Mock(side_effect=[[expired], [expired, expired_other]])
            old_expiry = {"roles": ["raw"], "decision": "expire-role", "key": older, "version": "version"}
            previews = iter((
                [old_expiry],
                [{"roles": ["raw"], "decision": "verify-survivor", "key": survivor, "version": "version"},
                 old_expiry, *({"roles": ["raw"], "decision": "expire-role", **entry} for entry in fresh)],
            ))

            def sql(_path, query, params=()):
                if "SELECT artifact_id" in query:
                    return [pinned]
                if "ORDER BY generation DESC" in query:
                    archive.status.assert_called_once_with(agent)
                    return [{"generation": 2, "sequence": 10, "ordinal": 1}]
                if "OFFSET" in query:
                    self.assertEqual((1, 132), params)
                    return [{"capture": "fresh"}] if now >= first_aged_capture else []
                if "SELECT m.key" in query:
                    self.assertEqual((2, 10, 1, '["fresh"]'), params)
                    return next(snapshots)
                if "policy-expired" in query:
                    self.assertEqual({key: "version", fresh_other: "version"}, json.loads(params[0]))
                    return expiry_checks()
                return [{"cursor": 1}]

            def api(route, *, method, payload, bounded=None):
                if route.endswith(("/pin", "/policy")):
                    self.assertEqual("PUT", method)
                    if route.endswith("/policy"):
                        self.assertGreaterEqual(now, first_aged_capture)
                        self.assertEqual(2, archive.status.call_count)
                    return 204, b""
                if route.endswith("/preview"):
                    self.assertTrue(payload["underPressure"])
                    self.assertEqual({"raw", "Calibrated"}, {row["role"] for row in payload["policy"]["roles"]})
                    return 200, json.dumps(next(previews))
                role = next(row for row in (pinned, expired, expired_other)
                            if row["artifactId"] == payload["selection"]["artifactId"].replace("-", ""))
                is_expired = role is not pinned
                self.assertEqual(role["revision"], payload["selection"]["revisionId"])
                return 200, json.dumps({"objects": [{"state": "policy-expired" if is_expired else "transfer-ready",
                    "inputs": [{"id": role["artifactId"], "revision": "raw", "role": "raw"}]}]})

            agent.api.side_effect = api
            available = self.soft + 160 * 2**20
            filled = {**self.capacity, "availableBytes": self.target, "pressureReclamationActive": True}
            capacity = Mock(side_effect=[{**self.capacity, "availableBytes": self.soft + 4096},
                                         {**self.capacity, "availableBytes": available}, filled, filled, filled, self.capacity])

            def reclaim(_source, _bucket, allocations, started, observe):
                self.assertEqual({key, fresh_other, older, survivor}, allocations.keys())
                self.assertGreaterEqual(started, first_aged_capture)
                self.assertEqual(started, now)
                observe()
                advance(300)
                create_file(source / "unrelated-growth", "bookkeeping grew")
                return sum(allocations.values()), sum(allocations.values())

            def advance(seconds):
                nonlocal now
                now += seconds

            verify = Mock()

            def resilience(*_args):
                self.assertEqual("pressure-unreachable", evidence.write.call_args.args[0]["check"])
                self.assertEqual(0, evidence.write.call_args.args[0]["pressureAdmissionWindow"]["admissionMisses"])
                self.assertFalse((root / "pressure-allocation").exists())
                return {"pressureRestart": {"reclaimLedgerPreserved": True}, "pressureHardHold": {"admissionsWhileHeld": 0}}

            with patch.multiple(qualification, read_sql=Mock(side_effect=sql),
                                pressure_capacity=capacity, pressure_reclamation=Mock(side_effect=reclaim),
                                pressure_resilience=Mock(side_effect=resilience),
                                verify_publication=verify, capture_metrics=Mock(return_value={"admissionMisses": 0}),
                                unix_ms=lambda: now * 1000), \
                    patch.object(qualification.os, "posix_fallocate", create=True) as fill, \
                    patch.multiple(qualification.time, monotonic=lambda: now, sleep=advance):
                result, metrics = qualification.pressure_trial(
                    agent, docker, "app", "silo", root, {"instance": "instance"}, archive,
                    SimpleNamespace(pressure="unreachable", max_fill_mib=512), evidence,
                    {"groupId": "d" * 32, "revisionId": "raw-1"})
            self.assertEqual("pass", result)
            self.assertEqual([(0, available - self.target)], [item.args[1:] for item in fill.call_args_list])
            fill_evidence = next(entry.args[0] for entry in evidence.write.call_args_list
                                 if entry.args[0]["check"] == "pressure-fill")
            self.assertEqual((available - self.target, self.target),
                             (fill_evidence["allocatedFillerBytes"], fill_evidence["freeBytesAfter"]))
            verify.assert_called_once_with(agent.s3, {"groupId": "d" * 32, "revisionId": "raw-1"})
            self.assertEqual(1, metrics["reclaimedFractionWithin600Seconds"])
            self.assertEqual(0, metrics["pressureAdmissionMisses"])
            self.assertTrue(metrics["pressureRestart"]["reclaimLedgerPreserved"])
            self.assertEqual(0, metrics["pressureHardHold"]["admissionsWhileHeld"])
            pressure = evidence.write.call_args.args[0]
            self.assertEqual([expired["captureId"], expired_other["captureId"]], pressure["policyExpiredCaptures"])
            self.assertLess(pressure["siloNetReclaimedBytes"], 0)
            self.assertFalse((root / "pressure-allocation").exists())
            archive.wait.assert_called_once_with("disconnect-archive-observed")
            self.assertEqual(2, expiry_checks.call_count)
            self.assertEqual([call(payload) for payload in (survivor, older, key, fresh_other)],
                             agent.s3.object_versions.call_args_list)
            plans = [c.kwargs["payload"]["selection"]["purpose"] for c in agent.api.call_args_list
                     if c.args[0].endswith("/plan")]
            self.assertEqual(["All", "Display"] * 3, plans)

    def test_disabled_pressure_waits_for_protected_window_and_unpinned_exact_preview(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            agent = Mock(admissions=root / "raw.db")
            agent.s3.bucket = "bucket"
            key, version = "p/full/aa/" + "a" * 64, "version"
            payload = root / agent.s3.bucket / key
            payload.mkdir(parents=True)
            (payload / "xl.meta").write_bytes(b"exact raw")
            agent.s3.object_versions.return_value = {version}
            with closing(sqlite3.connect(agent.admissions)) as db, db:
                db.execute("CREATE TABLE raw_captures(raw_capture_row_id, capture_sequence, capture_id, state)")
                db.executemany("INSERT INTO raw_captures VALUES (?, ?, ?, 'committed')",
                               [(i, i, str(i)) for i in range(1, 129)])

            now = 0
            def advance(seconds):
                nonlocal now
                now += seconds
                if now % CADENCE == 0:
                    with closing(sqlite3.connect(agent.admissions)) as db, db:
                        row = 128 + now // CADENCE
                        db.execute("INSERT INTO raw_captures VALUES (?, ?, ?, 'committed')", (row, row, str(row)))

            previews = []
            def preview(_route, **_options):
                previews.append(now)
                decision = "held-reference" if now < 6 * CADENCE else "expire-role"
                return 200, json.dumps([{"roles": ["raw"], "decision": decision, "key": key, "version": version}])

            agent.api.side_effect = preview
            with patch.multiple(qualification.time, monotonic=lambda: now, sleep=advance):
                allocations, last_copies = qualification.pressure_eligible_allocations(agent, root, {}, 7 * CADENCE, Mock())
            self.assertEqual(5 * CADENCE, previews[0])
            self.assertEqual(6 * CADENCE, previews[-1])
            self.assertGreater(allocations[key], 0)
            self.assertEqual({key: version}, last_copies)
            agent.s3.object_versions.assert_called_once_with(key)

    def test_pressure_warmup_failure_records_final_hold_sources_before_any_allocation(self):
        agent, evidence = Mock(), Mock()
        held = {"roles": ["raw"], "decision": "held-reference", "skipReason": "runtime-hold",
                "key": "p/full/aa/" + "a" * 64, "version": "v1"}
        pinned = {**held, "version": "v2", "skipReason": "pin"}
        agent.api.return_value = (200, json.dumps([held, pinned]))
        with patch.object(qualification, "read_sql", return_value=[]), \
                patch.multiple(qualification.time, monotonic=Mock(side_effect=[0, 0, 0, 0, 2, 2]), sleep=Mock()), \
                self.assertRaisesRegex(QualificationError, "no fresh unpinned exact last-copy raw"):
            qualification.pressure_eligible_allocations(agent, Path("fixture"), {}, 2, evidence, blocked_after=(123, (1, 45, 0)))
        agent.api.assert_called_once()
        agent.s3.object_versions.assert_not_called()
        observation = evidence.write.call_args.args[0]
        self.assertEqual("fail", observation["result"])
        self.assertEqual((123, (1, 45, 0)), observation["postFaultBoundary"])
        self.assertEqual(0, observation["agedCaptures"])
        self.assertEqual(132, observation["protectedCaptures"])
        self.assertEqual(2980, observation["warmupBudgetSeconds"])
        self.assertEqual(2, observation["seconds"])
        self.assertIsNotNone(dt.datetime.fromisoformat(observation["warmupStartedUtc"]).tzinfo)
        self.assertEqual([held, pinned], observation["preview"])
        self.assertEqual({"runtime-hold": 1, "pin": 1}, observation["holdSources"])

    def test_physical_reclamation_waits_until_moved_blocks_leave_trash(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            trash = root / ".minio.sys/tmp/.trash"
            trash.mkdir(parents=True)
            key = "p/full/fixture"
            original = root / "bucket" / key
            original.mkdir(parents=True)
            create_file(original / "part.1", "still allocated")
            allocated = qualification.allocated_bytes(original)
            times = iter((0, 0, 1, 1, 2, 2))
            moved = trash / "version"
            step = Mock(side_effect=[lambda: original.rename(moved), lambda: qualification.shutil.rmtree(moved)])
            with patch.object(qualification.time, "monotonic", side_effect=times), \
                    patch.object(qualification.time, "sleep", side_effect=lambda _: step()()) as sleep:
                self.assertEqual((allocated, allocated),
                                 qualification.pressure_reclamation(root, "bucket", {key: allocated}, 0))
            self.assertEqual(2, sleep.call_count)

    def test_admission_gap_feeds_the_report_budget(self):
        with tempfile.TemporaryDirectory() as parent, patch.object(qualification, "read_sql",
                side_effect=[[{"started": 0, "committed": 100}, {"started": 40000, "committed": 40100}], []]):
            metrics = qualification.capture_metrics(Mock(), CADENCE, 0, 60000)
            root = Path(parent)
            report(root, "release", "amd64", {}, metrics, {})
            budget = json.loads((root / "report.json").read_text())["budgets"]["admissionMisses"]
        self.assertEqual((1, "fail"), (budget["value"], budget["status"]))


class RestoreTests(unittest.TestCase):
    def test_nested_restore_windows_count_verified_cache_hits_without_inflating_transfer_bytes(self):
        agent, resources, evidence = Mock(), Mock(), Mock()
        windows = iter((range(16), range(18), range(18)))
        objects = [{"state": "transfer-ready", "bytes": 100,
                    "version": {"tier": "local", "versionId": f"v{i}"},
                    "inputs": [{"sha256": f"{i:064x}", "required": True}]} for i in range(18)]
        cached = set()
        current = None
        plan = None

        def api(route, *, method, payload, bounded):
            nonlocal current, plan
            self.assertEqual("POST", method)
            if route.endswith("/plan"):
                cursor = payload["cursor"]
                if cursor is None:
                    current = next(windows)
                start = cursor["position"] if cursor else 0
                indices = current[start:start + 16]
                plan = {"page": {"position": start}, "next": {"position": start + 16} if len(current) > start + 16 else None,
                        "publications": [{"groupId": str(i), "revisionId": "raw-1"} for i in indices],
                        "selectionSha256": "selection", "availabilitySha256": "availability",
                        "objects": [objects[i] for i in indices]}
                return 200, json.dumps(plan)
            self.assertTrue(route.endswith("/batch"))
            outcomes = []
            for obj in plan["objects"]:
                version = obj["version"]["versionId"]
                outcomes.append({**obj, "state": "verified", "reused": version in cached})
                cached.add(version)
            return 200, json.dumps({"state": "complete", "availabilityChanged": False,
                                    "next": plan["next"], "objects": outcomes})

        agent.api.side_effect = api
        with patch.multiple(qualification, read_sql=Mock(return_value=[{"ended": 359999}]),
                            capture_metrics=Mock(return_value={})), \
                patch.object(qualification.time, "monotonic", side_effect=range(30)):
            rates, _ = qualification.local_restores(agent, CADENCE, 18, {}, resources, evidence, None, smoke=False)
        records = [entry.args[0] for entry in evidence.write.call_args_list]
        self.assertEqual(["hour", "day", "week"], [row["window"] for row in records])
        self.assertEqual([(1, 16, 16, 1600, 1600, 0), (2, 18, 18, 1800, 200, 1600), (2, 18, 18, 1800, 0, 1800)],
                         [tuple(row[field] for field in ("pages", "publications", "verifiedObjects", "verifiedBytes",
                                                        "newlyFetchedBytes", "cacheReusedBytes")) for row in records])
        self.assertEqual(0, rates["localRestoreWeekMbps"])

    def test_warm_restore_rejects_missing_substituted_and_unverified_objects(self):
        obj = {"state": "transfer-ready", "bytes": 100, "version": {"tier": "local", "versionId": "exact"},
               "inputs": [{"sha256": "a" * 64, "required": True}]}
        verified = {**obj, "state": "verified", "reused": True}
        plan = {"page": {"position": 1}, "next": None, "publications": [{"groupId": "a", "revisionId": "1"}],
                "selectionSha256": "selection", "availabilitySha256": "available", "objects": [obj]}
        for rows, message in (([], "different object count"),
                              ([{**verified, "version": {"tier": "local", "versionId": "wrong"}}], "different exact object"),
                              ([{**verified, "state": "integrity-failed"}], "did not verify")):
            with self.subTest(message=message):
                agent = Mock()
                agent.api.side_effect = [(200, json.dumps(plan)), (200, json.dumps({"state": "complete",
                    "availabilityChanged": False, "next": None, "objects": rows}))]
                with self.assertRaisesRegex(QualificationError, message):
                    restore_selection(agent, {"captureId": "a"}, allow_reuse=True)

    def metrics_agent(self, root):
        agent = SimpleNamespace(raw=root, admissions=root / "admissions.db", publisher=root / "publisher.db")
        with closing(sqlite3.connect(agent.admissions)) as db, db:
            db.execute("CREATE TABLE raw_captures(exposure_started_unix_ms, committed_unix_ms, state)")
        with closing(sqlite3.connect(agent.publisher)) as db, db:
            db.execute("CREATE TABLE staged_groups(staged_unix_ms, updated_unix_ms, state)")
        return agent

    def test_concurrency_checks_each_local_window_even_if_the_outer_window_passes(self):
        good = {"admissionsObserved": 2, "publicationsObserved": 2, "admissionMisses": 0,
                "publicationP95Seconds": 3, "publicationP99Seconds": 4}
        self.assertEqual("pass", qualification.restore_concurrency(
            {**good, "byWindow": dict.fromkeys(evidence.RESTORE_WINDOWS, good)}))
        for window in evidence.RESTORE_WINDOWS:
            for field, value, expected in (("admissionsObserved", 0, "insufficient-overlap"),
                                           ("publicationsObserved", 0, "insufficient-overlap"),
                                           ("admissionMisses", 1, "outside-budget"),
                                           ("publicationP99Seconds", 11, "outside-budget")):
                with self.subTest(window=window, field=field):
                    windows = dict.fromkeys(evidence.RESTORE_WINDOWS, good)
                    windows[window] = {**good, field: value}
                    self.assertEqual(expected, qualification.restore_concurrency({**good, "byWindow": windows}))

    def test_restore_restart_gap_is_excluded_but_active_page_gap_fails(self):
        for missed_page, drill_pages in ((False, 2), (True, 2), (False, 1)):
            with self.subTest(missed_page=missed_page, drill_pages=drill_pages), tempfile.TemporaryDirectory() as parent:
                agent = self.metrics_agent(Path(parent))
                now = 29000

                def capture(start, publication_delay=1000):
                    committed = start + 15000
                    with closing(sqlite3.connect(agent.admissions)) as db, db:
                        db.execute("INSERT INTO raw_captures VALUES (?, ?, 'committed')", (start, committed))
                    with closing(sqlite3.connect(agent.publisher)) as db, db:
                        db.execute("INSERT INTO staged_groups VALUES (?, ?, 'visible')",
                                   (committed, committed + publication_delay))

                capture(10000)

                def restart():
                    nonlocal now
                    now += 60000
                    capture(now, publication_delay=35000)
                    now += 51000

                def restore(_agent, selection, *, sample, after_page=None, allow_reuse=False):
                    nonlocal now
                    if after_page is not None:
                        self.assertEqual(90000, now)
                        self.assertEqual({"fromUtc": "1969-12-31T23:00:10.001000+00:00",
                                          "toUtc": "1970-01-01T00:00:10.001000+00:00"}, selection)
                        self.assertTrue(allow_reuse)
                        if drill_pages > 1:
                            after_page()
                        return {"mbps": 25, "pages": drill_pages}
                    start = (now // 20000) * 20000 + 10000
                    now = start + 20000
                    if not (missed_page and start == 50000):
                        capture(start)
                    return {"mbps": 25, "pages": 2}

                evidence = Mock()
                with patch.multiple(qualification, unix_ms=lambda: now, restore_selection=Mock(side_effect=restore)):
                    if drill_pages == 1:
                        with self.assertRaisesRegex(QualificationError, "did not cross a page boundary"):
                            qualification.local_restores(agent, CADENCE, WEEK, {}, Mock(), evidence, restart, smoke=False)
                        self.assertFalse(any(row.args[0].get("check") == "resumable-cursor"
                                             for row in evidence.write.call_args_list))
                        continue
                    rates, window = qualification.local_restores(
                        agent, CADENCE, WEEK, {}, Mock(), evidence, restart, smoke=False)
                self.assertEqual({"localRestoreHourMbps", "localRestoreDayMbps", "localRestoreWeekMbps"}, rates.keys())
                self.assertEqual(int(missed_page), window["admissionMisses"])
                self.assertEqual(1, window["publicationP99Seconds"])
                self.assertEqual("outside-budget" if missed_page else "pass", qualification.restore_concurrency(window))
                self.assertEqual("resumable-cursor", evidence.write.call_args.args[0]["check"])
                spanning_restart = qualification.capture_metrics(agent, CADENCE, 29000, now, include_edges=True)
                self.assertGreater(spanning_restart["admissionMisses"], window["admissionMisses"])
                self.assertEqual(35, spanning_restart["publicationP99Seconds"])

    def test_capture_window_edges_use_commit_time_for_long_exposures(self):
        with tempfile.TemporaryDirectory() as parent:
            agent = self.metrics_agent(Path(parent))
            with closing(sqlite3.connect(agent.admissions)) as db, db:
                db.executemany("INSERT INTO raw_captures VALUES (?, ?, 'committed')",
                               [(0, 15000), (20000, 35000), (40000, 55000)])
            for start, end, count, misses in (
                    (19000, 52000, 1, 0),   # Next exposure is still running.
                    (39000, 52000, 0, 0),   # No in-window commit yet.
                    (30000, 34000, 0, 0),   # Pre-window exposure commits after this window ends.
                    (19000, 87000, 2, 1),   # Trailing stall.
                    (57000, 87000, 0, 1),   # Trailing stall with no in-window commit.
                    (61000, 107000, 0, 2),  # Sustained stall.
            ):
                with self.subTest(start=start, end=end):
                    window = qualification.capture_metrics(agent, CADENCE, start, end, include_edges=True)
                    self.assertEqual((count, misses), (window["admissionsObserved"], window["admissionMisses"]))
            with closing(sqlite3.connect(agent.admissions)) as db, db:
                db.execute("INSERT INTO raw_captures VALUES (80000, 95000, 'committed')")
            window = qualification.capture_metrics(agent, CADENCE, 55001, 95001, include_edges=True)
            self.assertEqual((1, 1), (window["admissionsObserved"], window["admissionMisses"]))

    def test_capture_window_clamps_stale_anchors_and_excludes_commits_at_end(self):
        for name, rows, end, expected in (
                ("leading clamp", [(0, 15000), (112000, 127000)], 137000, (1, 1)),
                ("trailing clamp", [(0, 15000)], 131000, (0, 2)),
                ("prior exposure commits at end", [(0, 15000), (90000, 146000)], 146000, (0, 2)),
                ("in-window exposure commits at end", [(90000, 99000), (120000, 146000)], 146000, (0, 1))):
            with self.subTest(case=name), tempfile.TemporaryDirectory() as parent:
                agent = self.metrics_agent(Path(parent))
                with closing(sqlite3.connect(agent.admissions)) as db, db:
                    db.executemany("INSERT INTO raw_captures VALUES (?, ?, 'committed')", rows)
                window = qualification.capture_metrics(agent, CADENCE, 100000, end, include_edges=True)
                self.assertEqual(expected, (window["admissionsObserved"], window["admissionMisses"]))

    def test_restore_window_reports_only_overlapping_capture_and_keeps_intermediate_cache_peak(self):
        with tempfile.TemporaryDirectory() as parent:
            raw = Path(parent)
            agent = self.metrics_agent(raw)
            with closing(sqlite3.connect(agent.admissions)) as db, db:
                db.executemany("INSERT INTO raw_captures VALUES (?, ?, ?)",
                               [(t, t + latency, "committed") for t, latency in (
                                   (0, 9000), (20000, 100), (60000, 400), (80000, 17000))])
            with closing(sqlite3.connect(agent.publisher)) as db, db:
                db.executemany("INSERT INTO staged_groups VALUES (?, ?, 'visible')",
                               [(1, 19000), (20000, 21000), (60000, 63000), (78000, 96000)])
            cache = raw / ".silo/restore-cache"
            cache.mkdir(parents=True)
            evidence = Mock()
            resources = qualification.ResourceSamples(agent, evidence)

            def host_sample(_raw):
                return {"cachePhysicalBytes": qualification.allocated_bytes(cache), "metadataSpoolPhysicalBytes": 0,
                        "payloadSpoolPhysicalBytes": 0, "rawSpoolLogicalBytes": 0, "rawSpoolCaptures": 0,
                        "cpuTotalTicks": 1, "cpuIdleTicks": 1, "maximumThermalC": None, "nvmeReadBytes": None,
                        "nvmeWriteBytes": None, "memoryAvailableBytes": 1, "filesystemFreeBytes": 1}

            def restore():
                cached = cache / "sample.blob"
                create_file(cached, "verified restore payload")
                resources.sample("local-restore")
                cached.unlink()
                return "complete"

            with patch.multiple(qualification, unix_ms=Mock(side_effect=[19001, 79000]),
                                host_sample=Mock(side_effect=host_sample)), \
                    patch.object(qualification.time, "monotonic", side_effect=[0, 35, 59]):
                result, window = qualification.measure_capture_window(agent, CADENCE, resources, "local-restore", restore)
            self.assertEqual("complete", result)
            self.assertGreater(resources.metrics()["peakObservedCacheBytes"], 0)
            self.assertEqual(["local-restore"] * 3, [c.args[0]["window"] for c in evidence.write.call_args_list])
            self.assertEqual((2, 2, 1), (window["admissionsObserved"], window["publicationsObserved"], window["admissionMisses"]))
            self.assertEqual((.4, .4, 3, 3), tuple(window[f"{phase}P{p}Seconds"]
                                                  for phase in ("captureAdmission", "publication") for p in (95, 99)))
            self.assertEqual("outside-budget", qualification.restore_concurrency(window))

    def test_same_route_tcp_rejects_measurement_that_rounds_to_zero(self):
        for bits in (499, 936_380_000):
            with self.subTest(bits=bits):
                runner, ledger, docker = Mock(), Mock(), Mock()
                docker.inspect.return_value = {"State": {"Pid": 123}}
                docker.run.return_value = "192.0.2.6 STREAM archive\n192.0.2.6 DGRAM\n"
                runner.run.return_value = json.dumps({
                    "start": {"connected": [{"remote_host": "192.0.2.6", "local_host": "192.0.2.5"}],
                              "test_start": {"reverse": 1}},
                    "end": {"sum_received": {"bits_per_second": bits}},
                })
                with patch.object(qualification.shutil, "which", return_value="/usr/bin/iperf3"), \
                        patch.object(qualification.os, "geteuid", return_value=0):
                    if bits == 499:
                        with self.assertRaisesRegex(QualificationError, "rounded to zero Mbps"):
                            qualification.compare_restore_route(
                                {"endpoint": "https://fixture.invalid"}, runner, ledger, docker, "agent")
                        ledger.write.assert_not_called()
                    else:
                        self.assertEqual(936.38, qualification.compare_restore_route(
                            {"endpoint": "https://fixture.invalid"}, runner, ledger, docker, "agent"))
                        observation = ledger.write.call_args.args[0]
                        self.assertEqual("cameraagent", observation["clientNamespace"])
                        self.assertEqual("192.0.2.6", observation["archiveAddress"])
                        self.assertEqual(["192.0.2.5"], observation["clientAddresses"])
                docker.run.assert_called_once_with("exec", "agent", "getent", "ahosts", "fixture.invalid")
                runner.run.assert_called_once_with(["nsenter", "--target", "123", "--net", "--", "/usr/bin/iperf3",
                                                    "--client", "192.0.2.6", "--reverse", "--time", "15", "--json"],
                                                   seconds=30)

    def test_archive_read_checks_response_version_digest_and_length(self):
        agent = qualification.Agent(Path("/tmp/fixture"), 1, "token", Mock())
        sha = hashlib.sha256(b"raw16").hexdigest()
        member = {"artifactId": "artifact", "revision": "1", "sha256": sha, "versionId": "v1", "length": 5}
        for body, version, claimed_sha, error in (
                (b"raw16", "v1", sha, None),
                (b"raw16", "v2", sha, "expected exact version"),
                (b"raw16", "v1", "", "expected exact digest"),
                (b"raw", "v1", sha, "checksum or length"),
                (b"RAW16", "v1", sha, "checksum or length"),
                (b"raw16x", "v1", sha, "committed length")):
            with self.subTest(body=body, version=version, error=error):
                client = Mock(sock=None)
                response = Mock(status=200)
                response.getheader.side_effect = {"X-HVO-Content-Sha256": claimed_sha,
                                                  "X-HVO-Object-Version-Id": version}.get
                response.read1.side_effect = (body, b"")
                client.getresponse.return_value = closing(response)
                if error:
                    with self.assertRaisesRegex(QualificationError, error):
                        agent.archive_exact(client, {}, member, time.monotonic() + 2)
                else:
                    self.assertEqual(5, agent.archive_exact(client, {}, member, time.monotonic() + 2))
                response.close.assert_called_once()
                client.close.assert_not_called()

    def test_archive_windows_report_unique_payload_rates_and_independent_overlap(self):
        archive = object.__new__(qualification.Archive)
        agent, ledger, resources = Mock(), Mock(), Mock()
        now = 1_000
        latest = 7 * 24 * 3600_000
        ranges = []
        results = []
        extra_hour_members = [(f"hour-{index}", f"payload-{index}", "v1") for index in range(7)]
        members = {
            "hour": [("a", "first", "v1"), ("b", "shared", "v2"), *extra_hour_members],
            "day": [("c", "shared", "v2"), ("d", "middle", "v3")],
            "week": [("e", "last", "v4")],
        }

        def sql(path, query, params=()):
            if "MAX(exposure_started" in query:
                return [{"at": latest - 1}]
            if path == agent.admissions:
                window = ("hour", "day", "week")[len(ranges)]
                ranges.append(params)
                return [{"groupId": row[0]} for row in members[window]]
            selected = json.loads(params[0])
            if path == agent.catalog:
                return [{"groupId": group, "key": key, "versionId": version}
                        for corpus in members.values() for group, key, version in corpus if group in selected]
            return [{"groupId": group, "at": 0} for group in selected]

        def transfer(_agent, lane, _deadline, _cancelled):
            results.extend(row["groupId"] for row in lane)
            return [(row["groupId"], 2_500_000_000, "1970-01-01T00:00:05+00:00") for row in lane]

        def overlap(_agent, _cadence, started, end, *, include_edges):
            self.assertTrue(include_edges)
            self.assertEqual(10, end - started)
            return {"admissionsObserved": 0 if end == 1040 else 1, "publicationsObserved": 1}

        with patch.object(archive, "restore_archive_lane", side_effect=transfer), \
                patch.object(qualification, "ThreadPoolExecutor", wraps=qualification.ThreadPoolExecutor) as executor, \
                patch.multiple(qualification, read_sql=sql, capture_metrics=overlap,
                               retry=lambda action, *_args: action(),
                               unix_ms=Mock(side_effect=(1010, 1020, 1030, 1040, 1050, 1060))), \
                patch.object(qualification.time, "monotonic", side_effect=(now, now + 1, now + 20) * 3):
            rates = archive.exact_windows(agent, ledger, resources)
        self.assertEqual([call(max_workers=7), call(max_workers=1), call(max_workers=1)], executor.call_args_list)
        self.assertCountEqual(["a", "b", "d", "e", *(group for group, _, _ in extra_hour_members)], results)
        self.assertEqual([(latest - 3600_000, latest), (latest - 24 * 3600_000, latest - 3600_000),
                          (0, latest - 24 * 3600_000)], ranges)
        self.assertEqual((9000, 1000, 1000), tuple(rates[f"restore{window}Mbps"] for window in ("Hour", "Day", "Week")))
        self.assertEqual((1, 0, 1), tuple(rates["archiveRestoreWindows"][window]["admissionsObserved"]
                                         for window in ("hour", "day", "week")))
        self.assertEqual(5, rates["archiveReceiptP99Seconds"])
        self.assertEqual(27_500_000_000, rates["archiveWeekVerifiedBytes"])
        self.assertEqual([9, 1, 1], [entry.args[0]["verifiedVersions"] for entry in ledger.write.call_args_list])

    def test_refuses_batch_with_changed_availability(self):
        agent = Mock()
        plan = {"page": {"position": 1}, "next": None, "publications": [{"groupId": "a", "revisionId": "1"}],
                "selectionSha256": "1", "availabilitySha256": "2"}
        agent.api.side_effect = [(200, json.dumps(plan)), (200, json.dumps({
            "state": "complete", "availabilityChanged": True, "next": None, "objects": [],
        }))]
        with self.assertRaisesRegex(QualificationError, "planned availability"):
            restore_selection(agent, {"captureId": "a"})

    def test_refuses_pressure_filler_on_ordinary_parent(self):
        with tempfile.TemporaryDirectory() as parent:
            runner = Mock()
            runner.run.return_value = "/"
            with self.assertRaisesRegex(QualificationError, "dedicated ext4"):
                pressure_mount(runner, Path(parent) / "new")


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.addCleanup(os.umask, os.umask(0o077))
        self.runner = Mock(deadline=qualification.time.monotonic() + 60)

    def write_release(self, parent, version=DEV_VERSION, *, tar_members=None):
        stage = parent / "staged"
        stage.mkdir(parents=True)
        install = stage / "hvo-sky-install-linux-x64"
        install.write_text("fixture installer")
        catalog = stage / "hyg.bundle.tar.gz"
        with tarfile.open(catalog, "w:gz") as bundle:
            for name, kind in tar_members or (("hyg", tarfile.DIRTYPE), ("hyg/manifest.json", tarfile.REGTYPE)):
                member = tarfile.TarInfo(name)
                member.type = kind
                if member.isfile():
                    member.size = 2
                    bundle.addfile(member, io.BytesIO(b"{}"))
                else:
                    member.linkname = "../release"
                    bundle.addfile(member)
        archive = stage / f"skymonitor-cameraagent-{version}-linux-amd64.oci.tar"
        archive.write_text("fixture image archive")
        assets = [{"name": path.name, "kind": kind, "platform": platform, "size": path.stat().st_size,
                   "sha256": digest(path)} for path, kind, platform in (
                       (install, "installer", "linux-x64"), (catalog, "catalog", None),
                       (archive, "image-archive", "linux-x64"))]
        repository = "ghcr.io/hualapaivalley/skymonitor-cameraagent"
        image_digest = "sha256:" + "b" * 64
        silo_child, silo_config = CHILDREN["amd64"]
        manifest = {"schemaVersion": 1, "version": version, "tag": f"v{version}", "prerelease": True,
                    "repository": "https://github.com/HualapaiValley/HVO.SkyMonitor", "commit": "a" * 40,
                    "created": "2026-12-04T01:00:00Z", "upgradeNotes": [], "assets": assets,
                    "stateContracts": {"cameraAgent": {}}, "images": {
                        "cameraAgent": {"repository": repository, "tag": version, "digest": image_digest,
                                        "reference": f"{repository}:{version}@{image_digest}", "platforms": ["linux/amd64"],
                                        "offlineArchives": [{"platform": "linux/amd64", "name": archive.name,
                                                             "size": archive.stat().st_size, "sha256": digest(archive),
                                                             "manifestDigest": "sha256:" + "c" * 64,
                                                             "configDigest": "sha256:" + "d" * 64}]},
                        "silo": {"repository": "docker.io/pgsty/silo", "digest": PIN, "platforms": [
                            {"platform": "linux/amd64", "manifestDigest": silo_child, "configDigest": silo_config}]}}}
        self.write_manifest(stage, manifest)
        return stage, manifest

    def write_manifest(self, stage, manifest):
        (stage / "release.json").write_text(json.dumps(manifest))
        (stage / "SHA256SUMS").write_text("".join(f"{digest(path)}  {path.name}\n" for path in sorted(stage.iterdir())
                                                 if path.name != "SHA256SUMS"))

    def acquire(self, stage, *, pre_beta=False, name="run", release_tag=BASELINE_TAG):
        work = self.root / name
        work.mkdir()
        return verified_release(stage, self.runner, "amd64", work, pre_beta_unattested=pre_beta, release_tag=release_tag)

    def test_pinned_commit_installed_assets_require_the_matching_manifest_and_bytes(self):
        stage, manifest = self.write_release(self.root / "dev")
        commit = manifest["commit"]
        _, verified, catalog, source = self.acquire(stage, release_tag=commit)
        self.assertEqual((source["sourceCommit"], source["commit"], source["githubProvenance"]),
                         (commit, commit, "development-commit"))
        self.assertEqual(source["stockSiloIndexDigest"], PIN)
        self.assertEqual(source["checksumsSha256"], digest(verified / "SHA256SUMS"))
        self.assertEqual(source["imageIndexDigest"], manifest["images"]["cameraAgent"]["digest"])
        self.assertEqual(catalog.parent.name, "catalog")
        for selector in ("--release", "--commit"):
            args = arguments(["--root", "run", "--output", "out", "--release-dir", str(stage),
                              "--camera-config", "fixture", selector, commit])
            self.assertEqual(args.release_tag, commit)
        with self.assertRaisesRegex(QualificationError, "selected Wave 4 source commit"):
            self.acquire(stage, release_tag="b" * 40, name="wrong-commit")
        (stage / "hvo-sky-install-linux-x64").write_text("changed native installer")
        with self.assertRaisesRegex(QualificationError, "SHA-256 mismatch"):
            self.acquire(stage, release_tag=commit, name="wrong-bytes")
        self.runner.run.assert_not_called()

    def test_default_requires_the_exact_prerelease_and_all_asset_and_oci_attestations(self):
        stage, _ = self.write_release(self.root / "dev")
        with self.assertRaisesRegex(QualificationError, "exact v0.10.0-beta.1 prerelease"):
            self.acquire(stage, name="refused-development")
        self.runner.run.assert_not_called()

        stage, manifest = self.write_release(self.root / "beta", BASELINE_VERSION)
        self.runner.run.side_effect = QualificationError("attestation unavailable")
        with self.assertRaisesRegex(QualificationError, "attestation unavailable"):
            self.acquire(stage, name="unattested-beta")
        self.assertFalse((self.root / "unattested-beta/hyg").exists())

        self.runner.run.reset_mock(side_effect=True)
        _, staged, _, source = self.acquire(stage)
        tag_ref = "refs/tags/v0.10.0-beta.1"
        attestation = ["--repo", qualification.PROJECT, "--cert-identity",
                       f"https://github.com/{qualification.PROJECT}/.github/workflows/release.yml@{tag_ref}",
                       "--source-ref", tag_ref, "--source-digest", manifest["commit"], "--deny-self-hosted-runners"]
        image = manifest["images"]["cameraAgent"]
        self.assertEqual(
            [call(["gh", "attestation", "verify", str(path), *attestation], seconds=180) for path in sorted(staged.iterdir())]
            + [call(["gh", "attestation", "verify", f"oci://{image['repository']}@{image['digest']}",
                     "--bundle-from-oci", *attestation], seconds=180)], self.runner.run.call_args_list)
        self.assertEqual("verified", source["githubProvenance"])
        self.assertNotIn("qualificationMode", source)

    def test_selected_beta_binds_all_asset_attestations_and_the_native_identity(self):
        common = ["--root", "run", "--output", "out", "--release-dir", "assets", "--camera-config", "fixture"]
        for version in ("0.10.0-beta.3", "0.10.0-beta.4"):
            with self.subTest(version=version):
                tag = f"v{version}"
                args = arguments([*common, "--release-version", version])
                self.assertEqual(args.release_tag, tag)
                stage, manifest = self.write_release(self.root / version, version)
                self.runner.run.reset_mock()
                with self.assertRaisesRegex(QualificationError, "exact v0.10.0-beta.1"):
                    self.acquire(stage, name=f"{version}-mismatch")
                self.runner.run.assert_not_called()
                _, staged, _, source = self.acquire(stage, name=f"{version}-run", release_tag=tag)
                self.assertEqual(source["version"], version)
                self.assertEqual(source["checksumsSha256"], digest(staged / "SHA256SUMS"))
                self.assertEqual(source["githubProvenance"], "verified")
                self.assertEqual(len(self.runner.run.call_args_list), len(list(staged.iterdir())) + 1)
                for request in self.runner.run.call_args_list:
                    command = request.args[0]
                    self.assertEqual(command[command.index("--source-ref") + 1], f"refs/tags/{tag}")
                    self.assertEqual(command[command.index("--source-digest") + 1], manifest["commit"])
        for invalid in (["--release-tag", "v0.10.0-rc.4"],
                        ["--release", "0.10.0-beta.3", "--release-version", "0.10.0-beta.4"]):
            with self.assertRaisesRegex(QualificationError, "Wave 4 release"):
                arguments([*common, *invalid])

    def test_pre_beta_acquires_pinned_release_without_attestation_and_isolates_catalog(self):
        stage, manifest = self.write_release(self.root, tar_members=(("release", tarfile.DIRTYPE),
                                                                    ("release/release.json", tarfile.REGTYPE)))
        install, staged, catalog, source = self.acquire(stage, pre_beta=True)
        self.runner.run.assert_not_called()
        self.assertEqual(manifest, json.loads((staged / "release.json").read_text()))
        self.assertEqual("{}", (catalog / "release.json").read_text())
        self.assertEqual(digest(install), source["assetsSha256"][install.name])
        self.assertEqual(digest(stage / "SHA256SUMS"), source["checksumsSha256"])
        self.assertEqual(DEV_VERSION, source["version"])
        self.assertEqual(manifest["commit"], source["commit"])
        self.assertEqual(PRE_BETA, {key: source[key] for key in PRE_BETA})

    def test_pre_beta_refuses_bad_file_sets_checksums_and_file_types(self):
        for case, message in (("missing", "exactly the files"), ("extra", "exactly the files"),
                              ("modified", "SHA-256 mismatch"), ("bad-checksum-list", "invalid release checksum list"),
                              ("symlink", "asset must be a regular file"), ("directory", "asset must be a regular file"),
                              ("symlink-sums", "SHA256SUMS must be a regular file")):
            with self.subTest(case=case):
                stage, _ = self.write_release(self.root / case)
                install = stage / "hvo-sky-install-linux-x64"
                if case in ("missing", "symlink", "directory"):
                    install.unlink()
                if case == "extra":
                    (stage / "extra").touch()
                elif case == "modified":
                    install.write_text("changed fixture installer")
                elif case == "bad-checksum-list":
                    (stage / "SHA256SUMS").write_text("bad checksum\n")
                elif case == "symlink":
                    install.symlink_to(stage / "release.json")
                elif case == "directory":
                    install.mkdir()
                elif case == "symlink-sums":
                    sums = stage / "SHA256SUMS"
                    target = stage.parent / sums.name
                    sums.rename(target)
                    sums.symlink_to(target)
                with self.assertRaisesRegex(QualificationError, message):
                    self.acquire(stage, pre_beta=True, name=f"run-{case}")
        self.runner.run.assert_not_called()

    def test_pre_beta_refuses_manifest_identity_or_inventory_mismatches(self):
        for path, value, message in (
                (("commit",), "a" * 39, "pinned source commit"),
                (("commit",), "g" * 40, "pinned source commit"),
                (("repository",), "https://example.test/other", "pinned source commit"),
                (("schemaVersion",), True, "schema-1"),
                (("tag",), "v0.10.0-beta.1", "development prerelease"),
                (("version",), "0.10.0-dev.03", "development prerelease"),
                (("prerelease",), False, "development prerelease"),
                (("images", "silo", "digest"), "sha256:" + "e" * 64, "image digests"),
                (("images", "cameraAgent", "digest"), "sha256:" + "x" * 64, "image digests"),
                (("images", "cameraAgent", "repository"), "example.test/skymonitor-cameraagent", "image digests"),
                (("images", "cameraAgent", "tag"), "latest", "image tag or pinned reference"),
                (("assets", 0, "sha256"), "b" * 64, "asset inventory"),
                (("assets", 0, "size"), 9, "asset inventory"),
                (("assets",), [], "asset inventory")):
            with self.subTest(path=path, value=value):
                directory = Path(self.enterContext(tempfile.TemporaryDirectory(dir=self.root)))
                stage, manifest = self.write_release(directory)
                entry = manifest
                for key in path[:-1]:
                    entry = entry[key]
                entry[path[-1]] = value
                image = manifest["images"]["cameraAgent"]
                image["reference"] = f"{image['repository']}:{manifest['version']}@{image['digest']}"
                self.write_manifest(stage, manifest)
                with self.assertRaisesRegex(QualificationError, message):
                    self.acquire(stage, pre_beta=True, name=f"run-{directory.name}")
        self.runner.run.assert_not_called()

    def test_pre_beta_refuses_unsafe_catalog_members_even_with_matching_checksums(self):
        for index, member in enumerate((("../manifest.json", tarfile.REGTYPE), ("/manifest.json", tarfile.REGTYPE),
                                        ("hyg/link", tarfile.SYMTYPE), ("hyg/link", tarfile.LNKTYPE),
                                        ("hyg/pipe", tarfile.FIFOTYPE), ("hyg/manifest.json", tarfile.REGTYPE))):
            with self.subTest(member=member):
                stage, _ = self.write_release(self.root / str(index), tar_members=(
                    ("hyg", tarfile.DIRTYPE), ("hyg/manifest.json", tarfile.REGTYPE), member))
                with self.assertRaisesRegex(QualificationError, "unsafe star catalog archive"):
                    self.acquire(stage, pre_beta=True, name=f"run-{index}")
        self.runner.run.assert_not_called()

    def test_pre_beta_arm_and_verify_keep_mode_and_revalidate_assets_before_restart(self):
        stage, _ = self.write_release(self.root)
        run = self.root / "run"
        socket = self.root / "docker.sock"
        socket.touch()
        common = ["--root", str(run), "--release-dir", str(stage), "--docker-socket", str(socket)]
        flag = "--pre-beta-unattested"
        witness = self.root / "witness.jsonl"
        arm_evidence = self.root / "arm-evidence"
        verify_evidence = self.root / "verify-evidence"
        boot = self.root / "boot-id"
        boot.write_text("before-cut\n")
        docker = Mock(native_arch=Mock(return_value="amd64"), inspect=Mock(side_effect=[
            {"State": {"Running": True, "Health": {"Status": "starting"}}},
            {"State": {"Running": True, "Health": {"Status": "healthy"}}},
            {"State": {"Running": True, "Health": {"Status": "healthy"}}},
        ]))
        agent = Mock(admissions=run / "journal.db")
        agent.sample.side_effect = [[], KeyboardInterrupt]
        installed = Mock(return_value=(agent, "silo", {"osync": "on"}, "image"))
        verify = Mock(return_value={"recordedFaultWindow": "staging"})
        cleanup = Mock()
        self.enterContext(patch.multiple(
            qualification, check_root=Mock(return_value=run), require_nvme=Mock(), BOOT_ID=boot,
            Docker=Mock(return_value=docker), Commands=Mock(return_value=self.runner),
            installer=Mock(), installed_agent=installed, installed_application=Mock(return_value="app"),
            campaign_installation=Mock(return_value={}), installed_camera_fixture=Mock(return_value={}),
            activate_camera_fixture=Mock(return_value={"revisionId": "profile-00000002", "profileSha256": "b" * 64,
                                                       "alreadyActive": False}),
            verify=verify, cleanup_run=cleanup))
        self.enterContext(patch.object(qualification.time, "sleep"))

        arm_args = [*common, flag, "--phase", "arm", "--camera-config", "fixture", "--fault-window", "staging",
                    "--witness", "-", "--output", str(arm_evidence)]
        stderr = io.StringIO()
        # Preserve the simulated interrupted installation for the post-boot checks.
        with witness.open("x") as stream, redirect_stdout(stream), redirect_stderr(stderr), self.assertRaises(KeyboardInterrupt):
            qualification.main(arm_args)
        state_path = run / "state.json"
        state = json.loads(state_path.read_text())
        original_source = state["source"].copy()
        header = next(Witness.events(witness))
        self.assertEqual(original_source, header["source"])
        self.assertEqual(PRE_BETA, {key: original_source[key] for key in PRE_BETA})
        self.assertIn("MUST NOT be counted toward #1975 canary sign-off", stderr.getvalue())
        self.assertIn("unattested", (run / "installer.log").read_text())
        self.assertTrue(all(evidence.pre_beta_labels_match(row) for row in witness_lines(arm_evidence / "events.jsonl")))

        installed.reset_mock()
        cleanup.reset_mock()
        boot.write_text("after-cut\n")
        verify_args = [*common, "--phase", "verify", "--fault-utc", "2026-12-04T01:01:00Z", "--witness", str(witness),
                       "--output", str(verify_evidence)]
        with self.assertRaisesRegex(QualificationError, "qualification mode differs from arm"):
            qualification.main(verify_args)
        state["source"] = {**{key: value for key, value in original_source.items() if key not in PRE_BETA},
                           "githubProvenance": "verified", "version": BASELINE_VERSION}
        state_path.write_text(json.dumps(state))
        with redirect_stderr(io.StringIO()), self.assertRaisesRegex(QualificationError, "qualification mode differs from arm"):
            qualification.main([*verify_args, flag])
        state["source"] = original_source
        state_path.write_text(json.dumps(state))
        self.assertFalse(verify_evidence.exists())
        installed.assert_not_called()

        install = stage / "hvo-sky-install-linux-x64"
        original = install.read_bytes()
        install.write_bytes(b"tampered after arm")
        with redirect_stderr(io.StringIO()), self.assertRaisesRegex(QualificationError, "SHA-256 mismatch"):
            qualification.main([*verify_args, flag])
        installed.assert_not_called()
        cleanup.assert_not_called()
        self.assertTrue(state_path.is_file())
        self.assertFalse(list(run.glob(".verify-release-*")))
        self.assertTrue(all(evidence.pre_beta_labels_match(row) for row in witness_lines(verify_evidence / "events.jsonl")))

        install.write_bytes(original)
        verify_args[verify_args.index(str(verify_evidence))] = str(self.root / "retry-evidence")
        with redirect_stderr(io.StringIO()):
            self.assertEqual(0, qualification.main([*verify_args, flag]))
        self.assertTrue(installed.call_args.kwargs["start"])
        self.assertEqual(original_source, verify.call_args.args[1]["source"])
        cleanup.assert_called_once()
        self.runner.run.assert_not_called()
        data = json.loads((self.root / "retry-evidence/report.json").read_text())
        self.assertEqual(PRE_BETA, {key: data[key] for key in PRE_BETA})
        self.assertEqual("pre-beta-only", data["decision"])
        self.assertIn("MUST NOT be counted toward #1975 canary sign-off", (self.root / "retry-evidence/report.md").read_text())

    def test_pre_beta_opt_in_requires_full_flag_and_installed_release(self):
        common = ["--root", "run", "--output", "results"]
        for invocation in (("--local-build", "--smoke", "--pre-beta-unattested"),
                           ("--release-dir", "assets", "--camera-config", "fixture", "--pre-beta")):
            with self.subTest(invocation=invocation), self.assertRaisesRegex(QualificationError, "explicit"):
                arguments([*common, *invocation])
        self.assertFalse(arguments([*common, "--release-dir", "assets", "--camera-config", "fixture"]).pre_beta_unattested)

    def test_checksum_path_traversal_is_refused_before_attestation_or_install(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            release = root / "staged"
            release.mkdir()
            scratch = root / "scratch"
            scratch.mkdir()
            (release / "SHA256SUMS").write_text("a" * 64 + "  ../release.json\n")
            runner = Mock()
            with self.assertRaisesRegex(QualificationError, "invalid release checksum list"):
                verified_release(release, runner, "arm64", scratch)
            runner.run.assert_not_called()

    def test_checksum_mismatch_is_refused_before_attestation_or_install(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            release = root / "staged"
            release.mkdir()
            scratch = root / "scratch"
            scratch.mkdir()
            (release / "SHA256SUMS").write_text("a" * 64 + "  release.json\n")
            (release / "release.json").write_text("{}")
            runner = Mock()
            with self.assertRaisesRegex(QualificationError, "SHA-256 mismatch"):
                verified_release(release, runner, "amd64", scratch)
            runner.run.assert_not_called()


class Wave4EvidenceTests(unittest.TestCase):
    def setUp(self):
        parent = tempfile.TemporaryDirectory()
        self.addCleanup(parent.cleanup)
        self.root = Path(parent.name)
        self.addCleanup(os.umask, os.umask(0o077))
        self.source = {"version": BASELINE_VERSION, "commit": "a" * 40, "checksumsSha256": "b" * 64,
                       "githubProvenance": "verified", "imageIndexDigest": "sha256:" + "c" * 64}

    def installed_source(self, arch, pixel):
        manifest, config = CHILDREN[arch]
        rid = "linux-x64" if arch == "amd64" else "linux-arm64"
        return {
            "cameraPixelFormat": pixel, "cameraFixtureSha256": "a" * 64 if pixel == "Mono16" else "f" * 64,
            "referenceFixture": {"rows": 2 * WEEK, "cadenceSeconds": CADENCE, "sha256": "d" * 64},
            "assetsSha256": {"hvo-sky-install-" + rid: "e" * 64},
            "installation": {
                "filesystem": "ext4", "nvme": arch == "arm64", "installerSha256": "e" * 64,
                "stateContract": evidence.STATE, "cameraAgentImageId": self.source["imageIndexDigest"],
                "cameraAgentManifestDigest": "sha256:" + "1" * 64,
                "cameraAgentConfigDigest": "sha256:" + "2" * 64,
                "silo": {"indexDigest": PIN, "manifestDigest": manifest, "configDigest": config, "osync": "on"},
                "siloReadOnlyRoot": True,
            },
        }

    def native_report(self, arch, observations, scenarios, *, pixel=None, mode="release", **overrides):
        destination = Path(tempfile.mkdtemp(dir=self.root))
        source = {**self.source, **(self.installed_source(arch, pixel) if pixel else {})}
        evidence.report(destination, mode, arch, {**source, **overrides}, observations, scenarios)
        return destination / "report.json"

    def export(self, paths, *, name="bundle", release_args=()):
        output = self.root / name
        with patch.object(qualification, "Docker") as docker:
            self.assertEqual(0, qualification.main(["export-populated", "--output", str(output), *release_args, *map(str, paths)]))
        docker.assert_not_called()
        bundle = json.loads((output / "manifest.json").read_text())
        self.assertEqual({"manifest.json", *(entry["path"] for entry in bundle["artifacts"])},
                         {p.relative_to(output).as_posix() for p in output.rglob("*") if p.is_file()})
        self.assertEqual([digest(path) for path in paths], [entry["sha256"] for entry in bundle["artifacts"]])
        for path, artifact in zip(paths, bundle["artifacts"], strict=True):
            copy = output / artifact["path"]
            self.assertEqual(path.read_bytes(), copy.read_bytes())
            self.assertEqual(0o600, copy.stat().st_mode & 0o777)
        return bundle

    def test_export_selects_or_infers_the_same_release_from_paired_native_reports(self):
        for version in ("0.10.0-beta.3", "0.10.0-beta.4"):
            reports = [self.native_report(arch, {}, {}, version=version) for arch in CHILDREN]
            tag = f"v{version}"
            with self.subTest(tag=tag):
                for name, release_args in (("implicit", ()), ("explicit", ("--release-tag", tag))):
                    bundle = self.export(reports, name=f"{version}-{name}", release_args=release_args)
                    self.assertEqual(bundle["release"]["tag"], tag)
                with self.assertRaisesRegex(QualificationError, "selected Wave 4 release"):
                    self.export(reports, name="mismatch", release_args=("--release-tag", BASELINE_TAG))
                mixed = [reports[0], self.native_report("arm64", {}, {}, version=BASELINE_VERSION)]
                self.assert_export_refused(mixed, "different releases")
        invalid = self.native_report("amd64", {}, {}, version="0.10.0-beta.04")
        self.assert_export_refused([invalid], "attested release")

    def assert_export_refused(self, paths, message):
        name = "refused-" + paths[0].parent.name
        with self.assertRaisesRegex(QualificationError, message):
            self.export(paths, name=name)
        self.assertFalse((self.root / name).exists())

    def test_export_binds_pins_capture_counts_and_platform_specific_budgets(self):
        overlap = {"admissionsObserved": 1, "publicationsObserved": 1, "publicationP95Seconds": 3,
                   "publicationP99Seconds": 4}
        windows = dict.fromkeys(evidence.RESTORE_WINDOWS, overlap)
        paths = []
        for arch in CHILDREN:
            for index, ((pixel, scenario), _) in enumerate(evidence.POPULATED_PROFILES.items()):
                archive = scenario == "clean-archive"
                metrics = {"committedCaptures": evidence.WEEK + index, "admissionMisses": 0,
                           "restoreWindow": {"byWindow": windows, "cursorDrillPages": 5}}
                if archive:
                    metrics.update(archiveRestoreWindows=windows, archiveCatchUpWindow=overlap,
                                   archiveBacklogRemaining=0, archiveCatchUpSecondsUpperBound=90 + index,
                                   degradedArchive={"state": "blocked", "localAdmissions": 1, "localRestoredBytes": 200},
                                   restoreWeekMbps=810 - index if arch == "amd64" else 690 - index)
                scenarios = {scenario: "pass", "replacement-restore": "same-daemon-pass"}
                if archive:
                    scenarios["degraded-cold-boot"] = "pass"
                paths.append(self.native_report(arch, metrics, scenarios, pixel=pixel))
        paths.extend(self.native_report("amd64", {"reclaimedFractionWithin600Seconds": fraction}, {case: "pass"})
                     for case, fraction in zip(evidence.PRESSURE_CASES, (.98, .97, .96), strict=True))
        paths.append(self.native_report("arm64", {"recordedFaultWindow": "group-commit", "startupSeconds": 120},
                                        {"power-loss": "pass"}))
        bundle = self.export(paths)
        track = bundle["tracks"]["populated"]
        self.assertEqual(("live", "blocked", "blocked"), (bundle["executionMode"], bundle["verdict"], track["verdict"]))
        self.assertTrue(bundle["recordedAt"].endswith("Z"))
        self.assertEqual(self.source["imageIndexDigest"], bundle["release"]["cameraAgentImageDigest"])
        self.assertEqual(PIN, bundle["release"]["stockSiloIndexDigest"])
        self.assertEqual(self.source["checksumsSha256"], bundle["release"]["checksumsSha256"])
        self.assertEqual([entry["path"] for entry in bundle["artifacts"]], track["results"]["evidence"])
        self.assertNotIn("cleanInstallsVerified", track["note"])
        self.assertNotIn("concurrentRestoreAndCatchUpVerified", track["note"])
        amd, arm = (track["results"]["platforms"]["linux/" + arch] for arch in CHILDREN)
        for arch, row in zip(CHILDREN, (amd, arm), strict=True):
            self.assertEqual(CHILDREN[arch][0], row["siloManifestDigest"])
            self.assertEqual(("ext4", "on", 7, 20), tuple(row[key] for key in ("filesystem", "osync", "fixtureDays", "cadenceSeconds")))
            self.assertEqual({name: evidence.WEEK + i for i, name in enumerate(evidence.POPULATED_PROFILES.values())},
                             row["capturesPerCamera"])
            self.assertTrue(row["concurrentRestoreAndCatchUpVerified"])
            self.assertTrue(row["archiveDegradedLocalServiceVerified"])
            self.assertTrue(row["stablePaginationAndRestartVerified"])
            self.assertEqual(93, row["budgets"]["archiveCatchUpSeconds"])
            self.assertEqual(0, row["budgets"]["archiveBacklogRemaining"])
            self.assertNotIn("independentReplacementVerified", row)
        self.assertEqual((807, 687), (amd["budgets"]["restoreWeekMbps"], arm["budgets"]["restoreWeekMbps"]))
        self.assertEqual(.96, amd["budgets"]["reclaimedFractionWithin600Seconds"])
        self.assertTrue(amd["pressureStatesAndPinsVerified"])
        self.assertNotIn("pressureStatesAndPinsVerified", arm)
        self.assertNotIn("reclaimedFractionWithin600Seconds", arm["budgets"])

    def test_outside_budget_values_and_inconsistent_pairs_cannot_hide_in_platform_summary(self):
        full = self.native_report("amd64", {"reclaimedFractionWithin600Seconds": .94, "archiveBacklogRemaining": 1,
                                            "archiveCatchUpSeconds": 301,
                                            "restoreWindow": {"byWindow": {"day": {"publicationP95Seconds": 4,
                                                                                  "publicationP99Seconds": 3}}}},
                                  {"pressure-full": "below-reclamation-budget"})
        local = self.native_report("amd64", {"publicationP95Seconds": 3, "publicationP99Seconds": 7}, {})
        bundle = self.export([full, local])
        track = bundle["tracks"]["populated"]
        self.assertEqual(("fail", "fail"), (bundle["verdict"], track["verdict"]))
        for failed in ("publication percentiles", "reclaimedFractionWithin600Seconds", "archiveBacklogRemaining",
                       "archiveCatchUpSeconds", "pressure-full"):
            self.assertIn(failed, track["note"])
        self.assertEqual(7, track["results"]["platforms"]["linux/amd64"]["budgets"]["publicationP99Seconds"])

    def test_legacy_unmeasured_proofs_stay_missing(self):
        bundle = self.export([self.native_report("arm64", {"admissionsObserved": 30240}, {"clean-local": "pass"})])
        track = bundle["tracks"]["populated"]
        platform = track["results"]["platforms"]["linux/arm64"]
        self.assertEqual("blocked", bundle["verdict"])
        self.assertEqual({"budgets": {}}, platform)
        for missing in ("linux/amd64 is missing a native populated report", "linux/arm64", "installation evidence",
                        "NVMe evidence", "monoLocal", "bayerLocal", "monoArchive", "bayerArchive",
                        "independentReplacementVerified", "fixtureRolesAndDependenciesVerified", "restoreWeekMbps",
                        "release verification", "target authorization", "group-commit power-loss", "adoption decision"):
            self.assertIn(missing, track["note"])
        overlap = {"admissionsObserved": 1, "publicationsObserved": 1}
        windows = dict.fromkeys(evidence.RESTORE_WINDOWS, overlap)
        self.assertFalse(evidence.observed_restore_overlap({"restoreWindow": {"byWindow": {"week": overlap}}}, False))
        self.assertFalse(evidence.observed_restore_overlap(
            {"restoreWindow": {"byWindow": windows}, "archiveRestoreWindows": windows, "archiveBacklogRemaining": 0},
            True))

    def test_archive_catch_up_rejects_booleans_before_matching_numeric_aliases(self):
        names = ("archiveCatchUpSeconds", "archiveCatchUpSecondsUpperBound")
        for boolean in (False, True):
            for field, other in (names, names[::-1]):
                with self.subTest(field=field, value=boolean):
                    path = self.native_report("amd64", {field: boolean, other: int(boolean)}, {})
                    self.assert_export_refused([path], f"invalid budget observation for {field}")

    def test_restore_and_catch_up_proof_requires_integer_zero_backlog(self):
        overlap = {"admissionsObserved": 1, "publicationsObserved": 1, "admissionMisses": 0}
        windows = dict.fromkeys(evidence.RESTORE_WINDOWS, overlap)
        metrics = {"restoreWindow": {"byWindow": windows}, "archiveRestoreWindows": windows,
                   "archiveCatchUpWindow": overlap}
        self.assertTrue(evidence.observed_restore_overlap({**metrics, "archiveBacklogRemaining": 0}, True))
        for value in (False, True, 0.0, "0", None, 1):
            with self.subTest(value=value):
                self.assertFalse(evidence.observed_restore_overlap({**metrics, "archiveBacklogRemaining": value}, True))

    def test_restore_and_catch_up_proof_excludes_missed_admissions_in_any_window(self):
        overlap = {"admissionsObserved": 1, "publicationsObserved": 1, "admissionMisses": 0}
        windows = dict.fromkeys(evidence.RESTORE_WINDOWS, overlap)
        missed = {**overlap, "admissionMisses": 1}
        metrics = {"restoreWindow": {"byWindow": windows}, "archiveRestoreWindows": windows,
                   "archiveCatchUpWindow": overlap, "archiveBacklogRemaining": 0}
        for field, affected in (("restoreWindow", {"byWindow": {**windows, "day": missed}}),
                                ("archiveRestoreWindows", {**windows, "hour": missed}),
                                ("archiveCatchUpWindow", missed)):
            with self.subTest(field=field):
                self.assertFalse(evidence.observed_restore_overlap({**metrics, field: affected}, True))

    def test_reported_installation_requires_installer_hash_image_identity_and_read_only_root(self):
        for field, value, message in (
                ("installerSha256", "8" * 64, "reported installer differs"),
                ("cameraAgentImageId", "sha256:" + "7" * 64, "reported CameraAgent image"),
                ("siloReadOnlyRoot", False, "reported Silo root filesystem"),
                ("siloReadOnlyRoot", 1, "reported Silo root filesystem"),
                ("siloReadOnlyRoot", "true", "reported Silo root filesystem"),
                ("siloReadOnlyRoot", None, "reported Silo root filesystem")):
            with self.subTest(field=field, value=value):
                source = self.installed_source("amd64", "Mono16")
                source["installation"][field] = value
                path = self.native_report("amd64", {}, {}, **source)
                self.assert_export_refused([path], message)

    def test_legacy_installation_without_read_only_flag_still_binds_committed_captures(self):
        source = self.installed_source("amd64", "Mono16")
        del source["installation"]["siloReadOnlyRoot"]
        scenarios = {"clean-local": "pass"}
        legacy = self.native_report("amd64", {"committedCaptures": WEEK}, scenarios, **source)
        unmeasured = self.native_report("amd64", {"committedCaptures": None}, scenarios, **source)
        track = self.export([legacy, unmeasured])["tracks"]["populated"]
        self.assertEqual("blocked", track["verdict"])
        self.assertEqual({"monoLocal": WEEK}, track["results"]["platforms"]["linux/amd64"]["capturesPerCamera"])

    def test_arm64_non_nvme_fails_even_with_an_nvme_sibling(self):
        source = self.installed_source("arm64", "Mono16")
        source["installation"]["nvme"] = False
        reports = [self.native_report("arm64", {}, {}, **source), self.native_report("arm64", {}, {}, pixel="Mono16")]
        track = self.export(reports)["tracks"]["populated"]
        self.assertEqual("fail", track["verdict"])
        self.assertIn("linux/arm64 NVMe", track["note"])
        self.assertIs(False, track["results"]["platforms"]["linux/arm64"]["nvme"])

    def test_short_committed_count_fails_even_with_a_full_capture_sibling(self):
        observed = {"clean-local": "pass"}
        good = self.native_report("amd64", {"committedCaptures": WEEK}, observed, pixel="Mono16")
        for count in (0, WEEK - 1):
            with self.subTest(count=count):
                short = self.native_report("amd64", {"committedCaptures": count}, observed, pixel="Mono16")
                track = self.export([short, good], name=f"bundle-{count}")["tracks"]["populated"]
                self.assertEqual("fail", track["verdict"])
                self.assertIn("linux/amd64 committed captures", track["note"])
                self.assertEqual({"monoLocal": count}, track["results"]["platforms"]["linux/amd64"]["capturesPerCamera"])

    def test_corrupted_committed_count_is_refused_even_with_a_valid_sibling(self):
        scenarios = {"clean-local": "pass"}
        good = self.native_report("amd64", {"committedCaptures": WEEK}, scenarios, pixel="Mono16")
        for count in (True, False, -1, float(WEEK), str(WEEK)):
            with self.subTest(count=count):
                corrupt = self.native_report("amd64", {"committedCaptures": count}, scenarios, pixel="Mono16")
                self.assert_export_refused([corrupt, good], "invalid committedCaptures observation")

    def test_clean_profiles_require_installed_and_bound_fixtures(self):
        for field, value in (("installation", None), ("cameraFixtureSha256", None),
                             ("cameraFixtureSha256", "z" * 64), ("referenceFixture", None),
                             ("rows", 2 * WEEK - 1), ("cadenceSeconds", CADENCE + 1), ("sha256", "z" * 64)):
            with self.subTest(field=field, value=value):
                source = self.installed_source("amd64", "Mono16")
                if field in source["referenceFixture"]:
                    source["referenceFixture"][field] = value
                else:
                    source[field] = value
                path = self.native_report("amd64", {"committedCaptures": WEEK}, {"clean-local": "pass"}, **source)
                track = self.export([path], name=path.parent.name + "-bundle")["tracks"]["populated"]
                row = track["results"]["platforms"]["linux/amd64"]
                self.assertNotIn("capturesPerCamera", row)
                self.assertNotIn("cleanInstallsVerified", row)
                self.assertEqual("blocked", track["verdict"])

    def test_pressure_proof_requires_all_three_passing_cases(self):
        reports = {case: self.native_report("amd64", {}, {case: "pass"}) for case in evidence.PRESSURE_CASES}
        for missing in reports:
            with self.subTest(missing=missing):
                paths = [path for case, path in reports.items() if case != missing]
                track = self.export(paths, name=missing)["tracks"]["populated"]
                self.assertNotIn("pressureStatesAndPinsVerified", track["results"]["platforms"]["linux/amd64"])
                self.assertIn("pressureStatesAndPinsVerified", track["note"])
                self.assertEqual("blocked", track["verdict"])

    def test_budget_constraints_apply_to_each_input_before_aggregation(self):
        budgets = {"admissionMisses": 0, "sealedBackupIntervalSeconds": 10, "spoolBacklogP99": 2,
                   "headroomReserveBytes": 0, "reclaimedFractionWithin600Seconds": .95, "archiveCatchUpSeconds": .5}
        good = self.native_report("amd64", budgets, {})
        passing = self.export([good])["tracks"]["populated"]
        self.assertEqual("blocked", passing["verdict"])
        self.assertEqual(budgets, passing["results"]["platforms"]["linux/amd64"]["budgets"])
        for field, value in (("admissionMisses", -1), ("sealedBackupIntervalSeconds", 0),
                             ("spoolBacklogP99", 1.5), ("headroomReserveBytes", 4.5),
                             ("reclaimedFractionWithin600Seconds", 1.001)):
            with self.subTest(field=field, value=value):
                bad = self.native_report("amd64", {field: value}, {})
                track = self.export([bad, good], name=field)["tracks"]["populated"]
                self.assertEqual("fail", track["verdict"])
                self.assertIn(f"linux/amd64 {field}", track["note"])
                self.assertEqual(budgets, track["results"]["platforms"]["linux/amd64"]["budgets"])

    def test_refuses_wrong_release_mixed_identity_wrong_runtime_and_smoke(self):
        good = self.native_report("amd64", {}, {})
        wrong_runtime = self.native_report("arm64", {}, {}, pixel="Mono16")
        payload = json.loads(wrong_runtime.read_text())
        payload["source"]["installation"]["silo"]["manifestDigest"] = CHILDREN["amd64"][0]
        wrong_runtime.write_text(json.dumps(payload))
        for paths, message in (
                ([self.native_report("amd64", {}, {}, version="0.10.0-rc.2")], "attested release"),
                ([good, self.native_report("arm64", {}, {}, checksumsSha256="8" * 64)], "different releases"),
                ([good, good], "duplicate report"),
                ([wrong_runtime], "reported Silo runtime"),
                ([self.native_report("amd64", {}, {}, mode="smoke")], "native release reports"),
                ([self.native_report("amd64", {"archiveCatchUpSecondsUpperBound": 5, "archiveCatchUpSeconds": 3}, {})],
                 "conflicting archive catch-up")):
            with self.subTest(message=message), self.assertRaisesRegex(QualificationError, message):
                self.export(paths)
            self.assertFalse((self.root / "bundle").exists())

    def test_export_cleans_owned_output_after_failed_write(self):
        path = self.native_report("amd64", {}, {})
        with patch.object(evidence, "create_file", side_effect=OSError("write failed")), self.assertRaises(OSError):
            self.export([path])
        self.assertFalse((self.root / "bundle").exists())
        self.assertTrue(path.is_file())

    def test_populated_schema_budget_and_proof_names_match_projection(self):
        schema = REPO / "docs/silo-qualification/wave4-silo-qualification-evidence.schema.json"
        definitions = json.loads(schema.read_text())["$defs"]
        platform = definitions["populatedPlatform"]
        proofs = {name for name in platform["required"] if platform["properties"][name].get("const") is True}
        self.assertEqual(proofs, set(evidence.POPULATED_PROOFS))
        self.assertEqual(set(definitions["populatedBudgets"]["required"]), set(evidence.POPULATED_BUDGETS))
        self.assertEqual(set(platform["properties"]["capturesPerCamera"]["required"]), set(evidence.POPULATED_PROFILES.values()))

    def test_installation_checks_native_camera_manifest_and_state_label(self):
        platform = "linux/amd64"
        silo_manifest, silo_config = CHILDREN["amd64"]
        silo = {"indexDigest": PIN, "manifestDigest": silo_manifest, "configDigest": silo_config, "osync": "on"}
        child, config, archive = "sha256:" + "1" * 64, "sha256:" + "2" * 64, "agent.oci"
        install = self.root / "hvo-sky-install-linux-x64"
        source = {**self.source, "assetsSha256": {install.name: "f" * 64, archive: "9" * 64}}
        release = {"stateContracts": {"cameraAgent": {}}, "images": {
            "silo": {"repository": "docker.io/pgsty/silo", "digest": PIN,
                     "platforms": [{"platform": platform, "manifestDigest": silo_manifest, "configDigest": silo_config}]},
            "cameraAgent": {"digest": source["imageIndexDigest"], "offlineArchives": [
                {"platform": platform, "name": archive, "sha256": "9" * 64, "manifestDigest": child,
                 "configDigest": config}]},
        }}
        (self.root / "release.json").write_text(json.dumps(release))
        docker = Mock()
        docker.run.return_value = evidence.STATE
        running = {"Image": source["imageIndexDigest"], "ImageManifestDescriptor": {
            "digest": child, "platform": {"architecture": "amd64", "os": "linux"}}}
        docker.inspect.side_effect = lambda _kind, container: (
            running if container == "app" else {"HostConfig": {"ReadonlyRootfs": True}})
        observed = qualification.campaign_installation(self.root, install, source, docker, "app", "silo", silo, "amd64")
        self.assertEqual("f" * 64, observed["installerSha256"])
        self.assertEqual(child, observed["cameraAgentManifestDigest"])
        running["ImageManifestDescriptor"]["digest"] = "sha256:" + "4" * 64
        with self.assertRaisesRegex(QualificationError, "attested release child"):
            qualification.campaign_installation(self.root, install, source, docker, "app", "silo", silo, "amd64")
        running = {"Image": config}
        docker.run.return_value = "different"
        with self.assertRaisesRegex(QualificationError, "different state contract"):
            qualification.campaign_installation(self.root, install, source, docker, "app", "silo", silo, "amd64")


def _make_sample_fixture_config(*, color=False, camera_id="virtual-sky-1", exposure="00:00:00.250",
                                capture_interval="00:00:20", same_rig_as_installer=False,
                                module_options_override=None, simulation_response=None,
                                horizon_obstruction=None, rig_pipeline_override=None,
                                control_policy_override=None, profile_version=None,
                                date_exceptions=None, blackouts=None):
    if same_rig_as_installer:
        sensor = {
            "name": "VirtualAsi174Mm",
            "widthPixels": 1936,
            "heightPixels": 1216,
            "pixelSizeMicrons": 5.86,
            "colorMode": "Mono",
            "pixelFormat": "Mono16",
            "responseMode": "Monochrome",
            "strideBytes": 3872,
            "byteOrder": "LittleEndian",
            "sensorRecipeVersion": "virtual-asi174mm-electron-domain-v2",
        }
        readout = {
            "roi": {"x": 0, "y": 0, "width": 1936, "height": 1216},
            "binX": 1,
            "binY": 1,
            "binningAlgorithm": "IdentityV1",
            "pixelFormat": "Mono16",
            "sampleDepthBits": 12,
            "containerDepthBits": 16,
            "packing": "ByteAligned",
            "storedCodeTransform": "RightAlignedV1",
            "levelCodeSpace": "NativeSample",
            "blackLevel": 64,
            "whiteLevel": 4095,
            "strideBytes": 3872,
        }
        optics = {
            "projectionModel": "EquidistantFisheye",
            "focalLengthMillimeters": 0.0,
            "fieldOfViewDegrees": 180.0,
            "rollDegrees": 0.0,
            "lensKind": "Fisheye",
            "principalPointX": 968.0,
            "principalPointY": 608.0,
            "imageCircleRadiusPixels": 595.84,
            "horizontalFlip": True,
            "calibrationVersion": "virtual-fisheye-180-equidistant-v1",
        }
        module_options = {"seed": 2025, "asi174Sensor": {"enabled": True, "blackLevelAdu": 64.0}}
    else:
        sensor = {
            "name": "VirtualAsi174MmReduced",
            "widthPixels": 484,
            "heightPixels": 304,
            "pixelSizeMicrons": 5.86,
            "colorMode": "Color" if color else "Mono",
            "pixelFormat": "BayerRggb16" if color else "Mono16",
            "responseMode": "BayerRaw" if color else "Monochrome",
            "strideBytes": 968,
            "byteOrder": "LittleEndian",
            "sensorRecipeVersion": "virtual-asi174mm-electron-domain-v2",
        }
        readout = None if color else {
            "roi": {"x": 0, "y": 0, "width": 484, "height": 304},
            "binX": 1,
            "binY": 1,
            "binningAlgorithm": "IdentityV1",
            "pixelFormat": "Mono16",
            "sampleDepthBits": 12,
            "containerDepthBits": 16,
            "packing": "ByteAligned",
            "storedCodeTransform": "RightAlignedV1",
            "levelCodeSpace": "NativeSample",
            "blackLevel": 64,
            "whiteLevel": 4095,
            "strideBytes": 968,
        }
        optics = {
            "projectionModel": "EquidistantFisheye",
            "focalLengthMillimeters": 0.0,
            "fieldOfViewDegrees": 180.0,
            "rollDegrees": 0.0,
            "lensKind": "Fisheye",
            "principalPointX": 242.0,
            "principalPointY": 152.0,
            "imageCircleRadiusPixels": 148.96,
            "horizontalFlip": False,
            "calibrationVersion": "virtual-fisheye-180-equidistant-v1",
        }
        module_options = (
            {"seed": 2025, "asi174Sensor": {"enabled": False}, "asi178Sensor": {"enabled": True}}
            if color
            else {"seed": 2025, "asi174Sensor": {"enabled": True, "blackLevelAdu": 64.0}}
        )
    if simulation_response is not None:
        sensor["simulationResponse"] = json.loads(json.dumps(simulation_response))
    if module_options_override is not None:
        module_options = dict(module_options_override)
    rig_pipeline = (
        json.loads(json.dumps(rig_pipeline_override))
        if rig_pipeline_override is not None
        else {
            "captureInterval": capture_interval,
            "cadenceMode": "MinimumStartInterval",
            "dayExposure": exposure,
            "nightExposure": exposure,
            "dayGain": 0.0,
            "nightGain": 150.0,
            "captureFailureInitialDelay": "00:00:00.2500000",
            "captureFailureMaximumDelay": "00:00:30",
            "envelope": {
                "minExposure": "00:00:00.0500000",
                "maxExposure": "00:00:30",
                "minGain": 0.0,
                "maxGain": 400.0,
                "dayDefaults": {"exposure": exposure, "gain": 0.0},
                "nightDefaults": {"exposure": exposure, "gain": 150.0},
                "targetAduLevel": 0.65,
            },
        }
    )
    control_policy = (
        json.loads(json.dumps(control_policy_override))
        if control_policy_override is not None
        else {
            "exposureControl": "Disabled",
            "gainControl": "Disabled",
            "temperature": {"mode": "Target", "targetC": -5.0},
        }
    )
    rig = {
        "sensor": sensor,
        "optics": optics,
        "orientation": {
            "boresightAltitudeDegrees": 90.0,
            "boresightAzimuthDegrees": 0.0,
            "rollAdjustmentDegrees": 0.0,
        },
        "pipeline": rig_pipeline,
        "controlPolicy": control_policy,
    }
    if profile_version is not None:
        rig["profileVersion"] = profile_version
    if readout is not None:
        rig["readout"] = readout
    if horizon_obstruction is not None:
        rig["horizonObstruction"] = json.loads(json.dumps(horizon_obstruction))
    schedule = {
        "schemaVersion": "capture-schedule-v1",
        "setpointProfiles": [{
            "id": "continuous",
            "exposure": exposure,
            "gain": 150.0,
            "captureInterval": capture_interval,
            "cadenceMode": "MinimumStartInterval",
        }],
        "weeklyWindows": [{
            "id": "continuous-sunday",
            "day": "Sunday",
            "start": {"kind": "FixedLocalTime", "localTime": "00:00:00"},
            "end": {"kind": "FixedLocalTime", "localTime": "00:00:00", "dayOffset": 1},
            "setpointProfileId": "continuous",
        }],
    }
    if date_exceptions is not None:
        schedule["dateExceptions"] = json.loads(json.dumps(date_exceptions))
    if blackouts is not None:
        schedule["blackouts"] = json.loads(json.dumps(blackouts))
    return {
        "module": {"type": "VirtualSky", "options": module_options},
        "centeredExposure": {"cameraId": camera_id, "executionVersion": "cameraagent-centered-exposure-v1"},
        "rig": rig,
        "schedule": schedule,
    }


def _to_wire_timespan(value):
    if value is None:
        return None
    if "." in value and len(value.split(".", 1)[1]) < 7:
        head, frac = value.split(".", 1)
        return f"{head}.{frac.ljust(7, '0')}"
    return value


def _to_wire_simulation_response(sim):
    if sim is None:
        return None
    color = sim.get("colorResponse")
    wire_color = None
    if color is not None:
        wire_color = {
            "red": float(color.get("red", 0.0)),
            "green": float(color.get("green", 0.0)),
            "blue": float(color.get("blue", 0.0)),
            "model": color["model"] if "model" in color else "configured-relative-response",
        }
    return {
        "modelVersion": sim["modelVersion"],
        "adcBitDepth": int(sim.get("adcBitDepth", 0)),
        "minimumGainControl": float(sim.get("minimumGainControl", 0.0)),
        "maximumGainControl": float(sim.get("maximumGainControl", 0.0)),
        "electronsPerAduAtZeroGain": float(sim.get("electronsPerAduAtZeroGain", 0.0)),
        "gainControlDivisor": float(sim.get("gainControlDivisor", 0.0)),
        "maximumFullWellElectrons": float(sim.get("maximumFullWellElectrons", 0.0)),
        "readNoisePoints": [
            {
                "gainControl": float(p.get("gainControl", 0.0)),
                "readNoiseElectrons": float(p.get("readNoiseElectrons", 0.0)),
            }
            for p in sim["readNoisePoints"]
        ],
        "blackLevelAdu": float(sim.get("blackLevelAdu", 0.0)),
        "gainUnits": sim["gainUnits"],
        "compatibilityLabel": sim["compatibilityLabel"],
        "shotNoiseEnabled": bool(sim.get("shotNoiseEnabled", True)),
        "darkNoiseEnabled": bool(sim.get("darkNoiseEnabled", True)),
        "clampFullWellToAdcRange": bool(sim.get("clampFullWellToAdcRange", False)),
        "colorResponse": wire_color,
        "excludeBlackLevelFromFullWellRange": bool(sim.get("excludeBlackLevelFromFullWellRange", False)),
        "highConversionGainControl": (
            None if sim.get("highConversionGainControl") is None else float(sim["highConversionGainControl"])
        ),
        "highConversionReadNoiseElectrons": (
            None if sim.get("highConversionReadNoiseElectrons") is None else float(sim["highConversionReadNoiseElectrons"])
        ),
        "calibrationStatus": sim.get("calibrationStatus"),
    }


def _to_wire_horizon_obstruction(horizon):
    if horizon is None:
        return None
    source_code = qualification._get_enum_default(
        horizon,
        "source",
        qualification.HORIZON_OBSTRUCTION_SOURCES["manual"],
        qualification.HORIZON_OBSTRUCTION_SOURCES,
        "mock.horizon.source",
    )
    source_name = "Manual" if source_code == 0 else "Synthetic"
    return {
        "schemaVersion": horizon["schemaVersion"],
        "profileId": horizon["profileId"],
        "revision": int(horizon.get("revision", 0)),
        "installationId": horizon["installationId"],
        "siteIdentitySha256": horizon["siteIdentitySha256"].upper(),
        "geometryIdentitySha256": horizon["geometryIdentitySha256"].upper(),
        "source": source_name,
        "maximumInterpolationGapDegrees": float(horizon.get("maximumInterpolationGapDegrees", 0.0)),
        "samples": [
            {
                "azimuthDegrees": float(sample.get("azimuthDegrees", 0.0)),
                "elevationDegrees": (
                    None if sample.get("elevationDegrees") is None else float(sample["elevationDegrees"])
                ),
            }
            for sample in horizon["samples"]
        ],
    }


def _to_wire_pipeline(pipeline):
    wire = {
        "captureInterval": _to_wire_timespan(pipeline["captureInterval"]),
        "dayExposure": _to_wire_timespan(pipeline["dayExposure"]),
        "nightExposure": _to_wire_timespan(pipeline["nightExposure"]),
        "dayGain": float(pipeline.get("dayGain", 0.0)),
        "nightGain": float(pipeline.get("nightGain", 0.0)),
        "envelope": None,
        "captureFailureInitialDelay": _to_wire_timespan(pipeline.get("captureFailureInitialDelay")),
        "captureFailureMaximumDelay": _to_wire_timespan(pipeline.get("captureFailureMaximumDelay")),
    }
    cadence = qualification._parse_enum_value(
        pipeline.get("cadenceMode", "MinimumStartInterval"),
        qualification.CAPTURE_CADENCE_MODES,
        "mock.pipeline.cadenceMode",
    )
    if cadence != 0:
        wire["cadenceMode"] = cadence
    env = pipeline.get("envelope")
    if env is not None:
        wire_env = {
            "minExposure": _to_wire_timespan(env["minExposure"]),
            "maxExposure": _to_wire_timespan(env["maxExposure"]),
            "minGain": float(env.get("minGain", 0.0)),
            "maxGain": float(env.get("maxGain", 0.0)),
            "dayDefaults": {
                "exposure": _to_wire_timespan(env["dayDefaults"]["exposure"]),
                "gain": float(env["dayDefaults"].get("gain", 0.0)),
            },
            "nightDefaults": {
                "exposure": _to_wire_timespan(env["nightDefaults"]["exposure"]),
                "gain": float(env["nightDefaults"].get("gain", 0.0)),
            },
            "targetAduLevel": float(env.get("targetAduLevel", 0.0)),
        }
        if env.get("twilightDefaults") is not None:
            wire_env["twilightDefaults"] = {
                "exposure": _to_wire_timespan(env["twilightDefaults"]["exposure"]),
                "gain": float(env["twilightDefaults"].get("gain", 0.0)),
            }
        pref = qualification._parse_enum_value(
            env.get("preference", "ExposureFirst"),
            qualification.EXPOSURE_GAIN_PREFERENCES,
            "mock.envelope.preference",
        )
        if pref != 0:
            wire_env["preference"] = pref
        for opt_key in ("hysteresis", "adjustmentFactor", "gainStep"):
            if env.get(opt_key) is not None:
                wire_env[opt_key] = float(env[opt_key])
        wire["envelope"] = wire_env
    return wire


def _to_wire_control_policy(policy):
    if policy is None:
        return None
    wire = {}
    exp_ctrl = qualification._parse_enum_value(
        policy.get("exposureControl", "Unspecified"),
        qualification.AUTOMATIC_CONTROL_OWNERSHIPS,
        "mock.controlPolicy.exposureControl",
    )
    if exp_ctrl != 0:
        wire["exposureControl"] = exp_ctrl
    gain_ctrl = qualification._parse_enum_value(
        policy.get("gainControl", "Unspecified"),
        qualification.AUTOMATIC_CONTROL_OWNERSHIPS,
        "mock.controlPolicy.gainControl",
    )
    if gain_ctrl != 0:
        wire["gainControl"] = gain_ctrl
    metering = policy.get("metering")
    if metering is not None:
        wire_metering = {
            "xStride": int(metering.get("xStride", 16)),
            "yStride": int(metering.get("yStride", 16)),
            "region": metering.get("region"),
            "useImageCircle": bool(metering.get("useImageCircle", True)),
            "saturationFraction": float(metering.get("saturationFraction", 0.98)),
            "cfaSelection": qualification._parse_flags_enum_value(
                metering.get("cfaSelection", "Green"),
                qualification.CAPTURE_METERING_CFA_SELECTIONS,
                qualification.CAPTURE_METERING_CFA_ALL_MASK,
                "mock.metering.cfaSelection",
            ),
        }
        if metering.get("excludedRegions") is not None:
            wire_metering["excludedRegions"] = list(metering["excludedRegions"])
        wire["metering"] = wire_metering
    solar = policy.get("solarRegimes")
    if solar is not None:
        wire["solarRegimes"] = {
            "dayAltitudeThresholdDegrees": float(solar.get("dayAltitudeThresholdDegrees", 0.0)),
            "nightAltitudeThresholdDegrees": float(solar.get("nightAltitudeThresholdDegrees", -12.0)),
        }
    temp = policy.get("temperature") if "temperature" in policy else {}
    if temp is None:
        wire["temperature"] = None
    else:
        wire["temperature"] = {
            "mode": qualification._parse_enum_value(
                temp.get("mode", "Unspecified"),
                qualification.TEMPERATURE_CONTROL_MODES,
                "mock.temperature.mode",
            ),
            "targetC": None if temp.get("targetC") is None else float(temp["targetC"]),
        }
    for legacy_key in ("autoGain", "autoExposure"):
        if policy.get(legacy_key) is not None:
            wire[legacy_key] = qualification._parse_enum_value(
                policy[legacy_key], qualification.CAMERA_FEATURE_DIRECTIVES, f"mock.controlPolicy.{legacy_key}"
            )
    return wire


def _to_wire_profile(config, *, centered=True):
    rig = config["rig"]
    wire_sensor = qualification._encode_sensor_for_equipment_api(rig["sensor"])
    if "simulationResponse" in rig["sensor"] and rig["sensor"]["simulationResponse"] is not None:
        wire_sensor["simulationResponse"] = _to_wire_simulation_response(rig["sensor"]["simulationResponse"])
    else:
        wire_sensor.pop("simulationResponse", None)
    wire_rig = {
        "sensor": wire_sensor,
        "optics": qualification._encode_optics_for_equipment_api(rig["optics"]),
        "orientation": dict(rig["orientation"]),
        "pipeline": _to_wire_pipeline(rig["pipeline"]),
        "controlPolicy": _to_wire_control_policy(rig.get("controlPolicy")),
        "profileVersion": rig["profileVersion"] if "profileVersion" in rig else "unversioned",
    }
    if rig.get("readout") is not None:
        wire_rig["readout"] = qualification._encode_readout_for_equipment_api(rig.get("readout"))
    if rig.get("horizonObstruction") is not None:
        wire_rig["horizonObstruction"] = _to_wire_horizon_obstruction(rig["horizonObstruction"])
    schedule = config["schedule"]
    wire_profiles = []
    for entry in schedule["setpointProfiles"]:
        wire_profiles.append({
            "id": entry["id"],
            "exposure": _to_wire_timespan(entry["exposure"]),
            "gain": float(entry["gain"]),
            "captureInterval": _to_wire_timespan(entry["captureInterval"]),
            "cadenceMode": qualification.CAPTURE_CADENCE_MODES[entry.get("cadenceMode", "MinimumStartInterval").lower()],
        })

    def _wire_boundary(boundary):
        wire_b = {
            "kind": qualification.SCHEDULE_BOUNDARY_KINDS[boundary["kind"].lower()],
        }
        if boundary.get("localTime") is not None:
            wire_b["localTime"] = boundary["localTime"]
        if boundary.get("offset") is not None:
            wire_b["offset"] = _to_wire_timespan(boundary["offset"])
        if boundary.get("dayOffset", 0) != 0:
            wire_b["dayOffset"] = boundary["dayOffset"]
        if boundary.get("noEventFallbackLocalTime") is not None:
            wire_b["noEventFallbackLocalTime"] = boundary["noEventFallbackLocalTime"]
        return wire_b

    wire_windows = []
    for win in schedule["weeklyWindows"]:
        wire_windows.append({
            "id": win["id"],
            "day": qualification.DAYS_OF_WEEK[win["day"].lower()],
            "start": _wire_boundary(win["start"]),
            "end": _wire_boundary(win["end"]),
            "setpointProfileId": win["setpointProfileId"],
        })
    wire_schedule = {
        "schemaVersion": schedule.get("schemaVersion", "capture-schedule-v1"),
        "setpointProfiles": wire_profiles,
        "weeklyWindows": wire_windows,
    }
    if schedule.get("dateExceptions") is not None:
        wire_schedule["dateExceptions"] = [
            {
                "id": rule["id"],
                "date": rule["date"],
                "forceClosed": bool(rule.get("forceClosed", False)),
                **(
                    {
                        "windows": [
                            {
                                "id": win["id"],
                                "start": _wire_boundary(win["start"]),
                                "end": _wire_boundary(win["end"]),
                                "setpointProfileId": win["setpointProfileId"],
                            }
                            for win in rule["windows"]
                        ]
                    }
                    if rule.get("windows") is not None
                    else {}
                ),
            }
            for rule in schedule["dateExceptions"]
        ]
    if schedule.get("blackouts") is not None:
        wire_schedule["blackouts"] = [
            {
                "id": item["id"],
                "startUtc": qualification.parse_utc_timestamp(item["startUtc"], "mock.blackout.startUtc").isoformat(),
                "endUtc": qualification.parse_utc_timestamp(item["endUtc"], "mock.blackout.endUtc").isoformat(),
            }
            for item in schedule["blackouts"]
        ]
    profile = {
        "schemaVersion": "cameraagent-local-profile-v2",
        "module": {"type": config["module"]["type"], "options": None},
        "rig": wire_rig,
        "schedule": wire_schedule,
    }
    if centered and "centeredExposure" in config:
        profile["centeredExposure"] = dict(config["centeredExposure"])
    return profile


def _equipment_signature(module, wire_rig):
    return json.dumps({
        "module": module,
        "sensor": qualification._normalize_sensor(wire_rig["sensor"], "mock.sensor"),
        "readout": qualification._normalize_readout(wire_rig.get("readout"), "mock.readout"),
        "optics": qualification._normalize_optics(wire_rig["optics"], "mock.optics"),
        "orientation": qualification._normalize_orientation(wire_rig["orientation"], "mock.orientation"),
        "horizonObstruction": qualification._normalize_horizon_obstruction(
            wire_rig.get("horizonObstruction"), "mock.horizonObstruction"
        ),
    }, sort_keys=True)


class _MockCameraAgentState:
    def __init__(self, *, email=qualification.OWNER_EMAIL, password="Q1!initial-secret-passwordAa",
                 password_change_required=True, already_active=False, missing_pending=False,
                 pending_source="file-draft", active_centered=False, pending_centered=True,
                 login_redirect_override=None, replace_redirect_override=None,
                 activate_status=200, activate_mismatch=False, reread_mismatch=False,
                 post_replace_still_required=False, malformed_schedule_body=None,
                 fixture_config=None, server_fixture_config=None, admissions_db=None,
                 attach_centered_worker=True, transient_503_counts=None, slow_drip_path=None,
                 absolute_redirects=False, pending_runtime_failure_on_restart=None,
                 active_runtime_failure=None, runtime_availability="Available"):
        self.email = email
        self.password = password
        self.replacement_password = None
        self.password_change_required = password_change_required
        self.antiforgery_cookie = "af-cookie-secret-999"
        self.pre_auth_token = "af-token-anon-111"
        self.temp_auth_cookie = "auth-cookie-temp-222"
        self.temp_replace_token = "af-token-replace-333"
        self.ready_auth_cookie = "auth-cookie-ready-444"
        self.ready_af_token = "af-token-ready-555"
        self.default_sha = "1" * 64
        self.fixture_sha = "2" * 64
        self.state_version = 2
        self.login_redirect_override = login_redirect_override
        self.replace_redirect_override = replace_redirect_override
        self.activate_status = activate_status
        self.activate_mismatch = activate_mismatch
        self.reread_mismatch = reread_mismatch
        self.post_replace_still_required = post_replace_still_required
        self.malformed_schedule_body = malformed_schedule_body
        self.admissions_db = Path(admissions_db) if admissions_db is not None else None
        self.attach_centered_worker = attach_centered_worker
        self.transient_503_counts = dict(transient_503_counts or {})
        self.slow_drip_path = slow_drip_path
        self.absolute_redirects = absolute_redirects
        self.pending_runtime_failure_on_restart = pending_runtime_failure_on_restart
        self.pending_runtime_failure = None
        self.active_runtime_failure = active_runtime_failure
        self.runtime_availability = runtime_availability
        self.agent_id = "12345678-1234-1234-1234-123456789abc"
        self.requests = []
        self.activation_calls = []
        self.rig_stage_calls = []
        self.restarts = 0

        self.installer_config = _make_sample_fixture_config(same_rig_as_installer=True, capture_interval="00:00:25")
        self.installer_config.pop("centeredExposure", None)
        self.fixture_config = fixture_config if fixture_config is not None else _make_sample_fixture_config(
            same_rig_as_installer=True,
        )
        effective_server_fixture = server_fixture_config if server_fixture_config is not None else self.fixture_config

        default_profile = _to_wire_profile(self.installer_config, centered=False)
        fixture_profile = _to_wire_profile(effective_server_fixture, centered=True)
        non_centered_fixture = _to_wire_profile(effective_server_fixture, centered=False)

        self.default_revision = {
            "revisionId": "profile-00000001-default",
            "revisionNumber": 1,
            "profile": fixture_profile if active_centered else default_profile,
            "profileSha256": self.fixture_sha if already_active else self.default_sha,
            "scheduleSha256": "a" * 64,
            "source": "file-bootstrap",
            "actor": "system",
            "reason": "initial configuration",
        }
        self.pending_revision = None if (already_active or missing_pending) else {
            "revisionId": "profile-00000002-fixture",
            "revisionNumber": 2,
            "profile": fixture_profile if pending_centered else non_centered_fixture,
            "profileSha256": self.fixture_sha,
            "scheduleSha256": "b" * 64,
            "source": pending_source,
            "actor": "system",
            "reason": "configuration file differs from active revision",
        }
        self.revisions_by_id = {self.default_revision["revisionId"]: self.default_revision}
        self.revision_modules = {
            self.default_revision["revisionId"]: (
                effective_server_fixture["module"] if active_centered else self.installer_config["module"]
            ),
        }
        if self.pending_revision is not None:
            self.revisions_by_id[self.pending_revision["revisionId"]] = self.pending_revision
            self.revision_modules[self.pending_revision["revisionId"]] = effective_server_fixture["module"]
        self.next_revision_number = 3 if self.pending_revision is not None else 2
        self.active_revision = self.default_revision
        self.file_sha = self.fixture_sha

        initial_rig_module = effective_server_fixture["module"] if active_centered else self.installer_config["module"]
        initial_rig_wire = fixture_profile["rig"] if active_centered else default_profile["rig"]
        self.rig_selection_version = 1
        self.active_rig_revision_id = "rig-rev-installed-1"
        self.pending_rig_revision_id = None
        self.pending_rig_schedule_revision_id = None
        self.rig_profiles = {"rig-profile-installed": "Installed rig"}
        self.equipment_revisions = {}
        self.rig_revisions = {
            self.active_rig_revision_id: {
                "revisionId": self.active_rig_revision_id,
                "profileId": "rig-profile-installed",
                "revisionNumber": 1,
                "module": initial_rig_module,
                "rig": initial_rig_wire,
                "signature": _equipment_signature(initial_rig_module, initial_rig_wire),
            },
        }
        if self.admissions_db is not None:
            self._init_admissions_db()
            if already_active and active_centered and self.attach_centered_worker:
                self._record_centered_owner(self.active_revision)

    def _init_admissions_db(self):
        self.admissions_db.parent.mkdir(parents=True, exist_ok=True)
        with sqlite3.connect(self.admissions_db) as conn:
            conn.execute("""
                CREATE TABLE IF NOT EXISTS centered_acquisition_owners (
                    agent_id TEXT PRIMARY KEY,
                    camera_id TEXT,
                    attachment_id TEXT NOT NULL,
                    profile_identity TEXT,
                    device_identity TEXT,
                    active_flag INTEGER NOT NULL CHECK (active_flag IN (0, 1))
                )
            """)
            conn.commit()

    def _record_centered_owner(self, revision):
        if self.admissions_db is None or not self.attach_centered_worker:
            return
        centered = revision.get("profile", {}).get("centeredExposure")
        if not isinstance(centered, dict):
            return
        with sqlite3.connect(self.admissions_db) as conn:
            conn.execute("""
                INSERT INTO centered_acquisition_owners(
                    agent_id, camera_id, attachment_id, profile_identity, device_identity, active_flag)
                VALUES (?, ?, ?, ?, ?, 1)
                ON CONFLICT(agent_id) DO UPDATE SET
                    camera_id = excluded.camera_id,
                    attachment_id = excluded.attachment_id,
                    profile_identity = excluded.profile_identity,
                    device_identity = excluded.device_identity,
                    active_flag = excluded.active_flag
            """, (
                self.agent_id,
                centered["cameraId"],
                uuid.uuid4().hex,
                hashlib.sha256(revision["revisionId"].encode("utf-8")).hexdigest(),
                f"virtualsky:{centered['cameraId']}",
            ))
            conn.commit()

    def simulate_restart(self):
        self.restarts += 1
        if self.pending_rig_revision_id is None:
            return
        if self.pending_runtime_failure_on_restart:
            self.pending_runtime_failure = self.pending_runtime_failure_on_restart
            return
        staged_schedule = self.revisions_by_id[self.pending_rig_schedule_revision_id]
        self.active_rig_revision_id = self.pending_rig_revision_id
        self.pending_rig_revision_id = None
        self.pending_rig_schedule_revision_id = None
        self.rig_selection_version += 1
        self.active_revision = staged_schedule
        self.pending_revision = None
        self.state_version += 1
        self.pending_runtime_failure = None

    def equipment_matches_active_rig(self, revision_id):
        rev = self.revisions_by_id[revision_id]
        module = self.revision_modules[revision_id]
        sig = _equipment_signature(module, rev["profile"]["rig"])
        active_rig = self.rig_revisions[self.active_rig_revision_id]
        return sig == active_rig["signature"]


def _start_mock_cameraagent(state):
    class Handler(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, _format, *_args):
            return

        def _cookies(self):
            parsed = {}
            raw = self.headers.get("Cookie", "")
            if raw:
                jar = SimpleCookie()
                jar.load(raw)
                for key, morsel in jar.items():
                    parsed[key] = morsel.value
            return parsed

        def _send(self, status, body=b"", *, content_type="text/plain", headers=None):
            if isinstance(body, str):
                body = body.encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            for name, value in (headers or []):
                self.send_header(name, value)
            self.end_headers()
            if body:
                self.wfile.write(body)

        def _send_json(self, status, obj, *, headers=None):
            self._send(status, json.dumps(obj), content_type="application/json", headers=headers)

        def _current_auth_state(self):
            auth = self._cookies().get("HvoCameraAgent.Auth")
            if auth == state.ready_auth_cookie and not state.password_change_required:
                return "ready"
            if auth == state.temp_auth_cookie and state.password_change_required:
                return "temp"
            if auth == state.ready_auth_cookie and state.post_replace_still_required:
                return "temp"
            return None

        def _check_antiforgery(self, cookies):
            return (
                cookies.get(".AspNetCore.Antiforgery.Test") == state.antiforgery_cookie
                and self.headers.get("RequestVerificationToken") == state.ready_af_token
            )

        def _format_location(self, path):
            if state.absolute_redirects and path.startswith("/"):
                port = self.server.server_address[1]
                return f"http://127.0.0.1:{port}{path}"
            return path

        def do_GET(self):
            state.requests.append(("GET", self.path))
            if state.slow_drip_path == self.path:
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", "4096")
                self.end_headers()
                try:
                    for _ in range(4096):
                        self.wfile.write(b"x")
                        self.wfile.flush()
                        time.sleep(0.05)
                except OSError:
                    pass
                return
            remaining_503 = state.transient_503_counts.get(self.path, 0)
            if remaining_503 > 0:
                state.transient_503_counts[self.path] = remaining_503 - 1
                self._send_json(503, {"title": "starting up"})
                return
            auth_state = self._current_auth_state()
            if self.path == "/Account/Login":
                token = state.ready_af_token if auth_state == "ready" else state.pre_auth_token
                html_body = (
                    f'<form method="post"><input name="__RequestVerificationToken" type="hidden" value="{token}" /></form>'
                )
                self._send(200, html_body, content_type="text/html; charset=utf-8", headers=[
                    ("Set-Cookie", f".AspNetCore.Antiforgery.Test={state.antiforgery_cookie}; path=/; httponly"),
                ])
                return
            if self.path == "/Account/ReplaceTemporaryPassword":
                if auth_state != "temp":
                    self._send(302, headers=[("Location", self._format_location("/Account/Login"))])
                    return
                html_body = (
                    f'<form method="post"><input type="hidden" value="{state.temp_replace_token}" '
                    'name="__RequestVerificationToken" /></form>'
                )
                self._send(200, html_body, content_type="text/html; charset=utf-8")
                return
            if self.path == "/api/internal/owner-bootstrap/status":
                if auth_state is None:
                    self._send(401)
                    return
                required = state.password_change_required or state.post_replace_still_required
                status_text = "owner-password-change-required" if required else "owner-ready"
                self._send_json(200, {"state": status_text, "passwordChangeRequired": required})
                return
            if self.path == "/api/v1/operations/schedule":
                if auth_state is None:
                    self._send(401)
                    return
                if auth_state != "ready":
                    self._send_json(403, {"status": 403, "code": "owner-password-change-required"}, headers=[
                        ("X-HVO-Authorization-Reason", "owner-password-change-required"),
                    ])
                    return
                if state.malformed_schedule_body is not None:
                    self._send(200, state.malformed_schedule_body, content_type="application/json")
                    return
                active = state.active_revision
                pending = state.pending_revision
                if state.reread_mismatch and state.activation_calls:
                    active = state.default_revision
                self._send_json(200, {
                    "stateVersion": state.state_version,
                    "activeRevision": active,
                    "pendingRevision": pending,
                    "history": [active],
                    "decision": {"admitted": True},
                    "preview": {},
                    "overrides": [],
                    "fileConfigurationProfileSha256": state.file_sha,
                })
                return
            if self.path == "/api/v1/operations/rig-profiles/":
                if auth_state != "ready":
                    self._send(403 if auth_state == "temp" else 401)
                    return
                self._send_json(200, {
                    "selection": {
                        "activeRevisionId": state.active_rig_revision_id,
                        "pendingRevisionId": state.pending_rig_revision_id,
                        "version": state.rig_selection_version,
                        "pendingScheduleRevisionId": state.pending_rig_schedule_revision_id,
                    },
                    "pendingRuntimeFailure": state.pending_runtime_failure,
                    "activeRuntimeFailure": state.active_runtime_failure,
                    "revisions": [
                        {
                            "revisionId": rev["revisionId"],
                            "profileId": rev["profileId"],
                            "revisionNumber": rev["revisionNumber"],
                            "moduleType": rev["module"]["type"],
                            "sensorName": rev["rig"]["sensor"]["name"],
                        }
                        for rev in state.rig_revisions.values()
                    ],
                })
                return
            if self.path.startswith("/api/v1/operations/rig-profiles/preview/"):
                if auth_state != "ready":
                    self._send(403 if auth_state == "temp" else 401)
                    return
                rig_rev_id = self.path.rsplit("/", 1)[-1]
                if rig_rev_id not in state.rig_revisions:
                    self._send_json(404, {"title": "Rig revision was not found."})
                    return
                if state.pending_rig_revision_id is not None or state.pending_revision is not None:
                    self._send_json(200, {
                        "scheduleRevisionId": state.active_revision["revisionId"],
                        "scheduleProfileSha256": state.active_revision["profileSha256"],
                        "rigRevisionId": rig_rev_id,
                        "valid": False,
                        "failure": "pending-named-rig" if state.pending_rig_revision_id else "pending-schedule-draft",
                        "runtimeVerified": False,
                    })
                    return
                self._send_json(200, {
                    "scheduleRevisionId": state.active_revision["revisionId"],
                    "scheduleProfileSha256": state.active_revision["profileSha256"],
                    "rigRevisionId": rig_rev_id,
                    "valid": True,
                    "failure": None,
                    "runtimeVerified": False,
                })
                return
            if self.path == "/api/v1/operations/summary":
                if auth_state != "ready":
                    self._send(403 if auth_state == "temp" else 401)
                    return
                self._send_json(200, {
                    "captureRuntime": {
                        "source": "capture-runtime-state",
                        "freshness": "fresh",
                        "value": {"availability": state.runtime_availability},
                    },
                    "configuration": {
                        "source": "validated-configuration",
                        "freshness": "static",
                        "value": {
                            "isCurrent": True,
                            "validationStatus": "validated",
                            "agentId": state.agent_id,
                            "moduleType": state.active_revision["profile"]["module"]["type"],
                        },
                    },
                })
                return
            self._send(404)

        def do_POST(self):
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length)
            cookies = self._cookies()
            state.requests.append(("POST", self.path))
            if self.path == "/Account/Login":
                form = {k: v[0] for k, v in parse_qs(raw.decode("utf-8"), keep_blank_values=True).items()}
                valid_password = (
                    state.replacement_password
                    if (not state.password_change_required and state.replacement_password is not None)
                    else state.password
                )
                valid = (
                    cookies.get(".AspNetCore.Antiforgery.Test") == state.antiforgery_cookie
                    and form.get("__RequestVerificationToken") == state.pre_auth_token
                    and form.get("_handler") == "login"
                    and form.get("Input.RememberMe") == "false"
                    and form.get("Input.Email") == state.email
                    and form.get("Input.Password") == valid_password
                )
                if not valid:
                    self._send(200, f'<input name="Input.Password" value="{form.get("Input.Password", "")}" />',
                               content_type="text/html; charset=utf-8")
                    return
                cookie_val = state.temp_auth_cookie if state.password_change_required else state.ready_auth_cookie
                location = state.login_redirect_override
                if location is None:
                    location = self._format_location(
                        "/Account/ReplaceTemporaryPassword" if state.password_change_required else "/"
                    )
                self._send(302, headers=[
                    ("Location", location),
                    ("Set-Cookie", f"HvoCameraAgent.Auth={cookie_val}; path=/; httponly"),
                ])
                return
            if self.path == "/Account/ReplaceTemporaryPassword":
                if self._current_auth_state() != "temp":
                    self._send(401)
                    return
                form = {k: v[0] for k, v in parse_qs(raw.decode("utf-8"), keep_blank_values=True).items()}
                new_pw = form.get("Input.NewPassword", "")
                valid = (
                    cookies.get(".AspNetCore.Antiforgery.Test") == state.antiforgery_cookie
                    and form.get("__RequestVerificationToken") == state.temp_replace_token
                    and form.get("_handler") == "replace-temporary-password"
                    and form.get("Input.CurrentPassword") == state.password
                    and new_pw == form.get("Input.ConfirmPassword")
                    and 8 <= len(new_pw) <= 100
                    and new_pw != state.password
                    and new_pw.lower() != "skymonitor"
                )
                if not valid:
                    self._send(200, f'<input value="{form.get("Input.CurrentPassword", "")}" /><input value="{new_pw}" />',
                               content_type="text/html; charset=utf-8")
                    return
                state.replacement_password = new_pw
                if not state.post_replace_still_required:
                    state.password_change_required = False
                location = (
                    state.replace_redirect_override
                    if state.replace_redirect_override is not None
                    else self._format_location("/")
                )
                self._send(302, headers=[
                    ("Location", location),
                    ("Set-Cookie", f"HvoCameraAgent.Auth={state.ready_auth_cookie}; path=/; httponly"),
                ])
                return
            if self.path == "/api/v1/operations/schedule/stage":
                if self._current_auth_state() != "ready":
                    self._send(403)
                    return
                if not self._check_antiforgery(cookies):
                    self._send_json(400, {"title": "antiforgery validation failed"})
                    return
                idem_key = self.headers.get("Idempotency-Key")
                if not idem_key or len(idem_key) > 128:
                    self._send_json(400, {"title": "invalid idempotency key"})
                    return
                payload = json.loads(raw.decode("utf-8"))
                if payload.get("expectedVersion") != state.state_version:
                    self._send_json(409, {"title": "version conflict"})
                    return
                if payload.get("basisRevisionId") == state.active_revision["revisionId"]:
                    if state.pending_revision is not None:
                        state.pending_revision = None
                        state.state_version += 1
                    self._send_json(200, {
                        "activeRevision": state.active_revision,
                        "pendingRevision": state.pending_revision,
                        "version": state.state_version,
                    })
                    return
                self._send_json(409, {"title": "unsupported basis"})
                return
            if self.path in ("/api/v1/operations/schedule/activate", "/api/v1/operations/schedule/rollback"):
                is_rollback = self.path.endswith("/rollback")
                if self._current_auth_state() != "ready":
                    self._send(403)
                    return
                af_header = self.headers.get("RequestVerificationToken")
                idem_key = self.headers.get("Idempotency-Key")
                payload = json.loads(raw.decode("utf-8"))
                state.activation_calls.append({
                    "route": self.path,
                    "cookies": dict(cookies),
                    "antiforgery": af_header,
                    "idempotencyKey": idem_key,
                    "contentType": self.headers.get("Content-Type"),
                    "payload": payload,
                })
                if not self._check_antiforgery(cookies):
                    self._send_json(400, {"title": "antiforgery validation failed"})
                    return
                if not idem_key or len(idem_key) > 128:
                    self._send_json(400, {"title": "invalid idempotency key"})
                    return
                if state.activate_status != 200:
                    self._send_json(state.activate_status, {"title": "activation refused"})
                    return
                target_id = payload.get("revisionId")
                if (state.pending_rig_revision_id is not None or
                        payload.get("expectedVersion") != state.state_version or
                        target_id not in state.revisions_by_id):
                    self._send_json(409, {"title": "conflict"})
                    return
                target = state.revisions_by_id[target_id]
                # Enforce the real C# SqliteCaptureScheduleStore VerifyNamedRigAsync + revisionNumber guards!
                if not state.equipment_matches_active_rig(target_id):
                    self._send_json(409, {"title": "The schedule equipment differs from the selected named rig."})
                    return
                if is_rollback and target["revisionNumber"] >= state.active_revision["revisionNumber"]:
                    self._send_json(409, {"title": "A rollback target must be older than the active revision."})
                    return
                if not is_rollback and target["revisionNumber"] <= state.active_revision["revisionNumber"]:
                    self._send_json(409, {"title": "An activation target must be newer than the active revision."})
                    return
                state.state_version += 1
                if not state.activate_mismatch:
                    state.active_revision = target
                    if state.pending_revision and state.pending_revision["revisionId"] == target_id:
                        state.pending_revision = None
                    state._record_centered_owner(state.active_revision)
                self._send_json(200, {
                    "activeRevision": state.active_revision,
                    "pendingRevision": state.pending_revision,
                    "version": state.state_version,
                })
                return
            if self.path == "/api/v1/operations/rig-profiles/profiles":
                if self._current_auth_state() != "ready" or not self._check_antiforgery(cookies):
                    self._send_json(400, {"title": "invalid"})
                    return
                payload = json.loads(raw.decode("utf-8"))
                profile_id = payload.get("profileId") or f"rig-profile-{uuid.uuid4().hex[:8]}"
                state.rig_profiles[profile_id] = payload["displayName"]
                self._send_json(200, {"profileId": profile_id, "displayName": payload["displayName"]})
                return
            if self.path == "/api/v1/operations/rig-profiles/equipment":
                if self._current_auth_state() != "ready" or not self._check_antiforgery(cookies):
                    self._send_json(400, {"title": "invalid"})
                    return
                payload = json.loads(raw.decode("utf-8"))
                kind = payload["kind"]
                definition = payload["definition"]
                # Enforce integer enum requirement matching C# EquipmentJson (JsonSerializerDefaults.Web)!
                if kind == "camera":
                    sensor = definition["sensor"]
                    if not all(type(sensor[k]) is int for k in ("colorMode", "pixelFormat")):
                        self._send_json(400, {"title": "Invalid equipment definition."})
                        return
                elif kind == "optics":
                    if "lensKind" in definition and type(definition["lensKind"]) is not int:
                        self._send_json(400, {"title": "Invalid equipment definition."})
                        return
                rev_id = f"eq-{kind}-{uuid.uuid4().hex[:8]}"
                state.equipment_revisions[rev_id] = {"kind": kind, "definition": definition}
                self._send_json(200, {
                    "definitionId": f"def-{uuid.uuid4().hex[:8]}",
                    "kind": kind,
                    "displayName": payload["displayName"],
                    "revisionNumber": 1,
                    "revisionId": rev_id,
                })
                return
            if self.path == "/api/v1/operations/rig-profiles/compose":
                if self._current_auth_state() != "ready" or not self._check_antiforgery(cookies):
                    self._send_json(400, {"title": "invalid"})
                    return
                payload = json.loads(raw.decode("utf-8"))
                cam = state.equipment_revisions[payload["cameraRevisionId"]]["definition"]
                optics = state.equipment_revisions[payload["opticsRevisionId"]]["definition"]
                mount = state.equipment_revisions[payload["mountRevisionId"]]["definition"]
                wire_rig = {
                    "sensor": cam["sensor"],
                    "readout": cam.get("readout"),
                    "optics": optics,
                    "orientation": mount,
                }
                rev_id = f"rig-rev-{uuid.uuid4().hex[:8]}"
                state.rig_revisions[rev_id] = {
                    "revisionId": rev_id,
                    "profileId": payload["profileId"],
                    "revisionNumber": 1,
                    "module": cam["module"],
                    "rig": wire_rig,
                    "signature": _equipment_signature(cam["module"], wire_rig),
                }
                self._send_json(200, {
                    "revisionId": rev_id,
                    "profileId": payload["profileId"],
                    "revisionNumber": 1,
                    "cameraRevisionId": payload["cameraRevisionId"],
                    "opticsRevisionId": payload["opticsRevisionId"],
                    "mountRevisionId": payload["mountRevisionId"],
                })
                return
            if self.path == "/api/v1/operations/rig-profiles/stage":
                if self._current_auth_state() != "ready" or not self._check_antiforgery(cookies):
                    self._send_json(400, {"title": "invalid"})
                    return
                idem_key = self.headers.get("Idempotency-Key")
                if not idem_key or len(idem_key) > 128:
                    self._send_json(400, {"title": "invalid idempotency key"})
                    return
                payload = json.loads(raw.decode("utf-8"))
                state.rig_stage_calls.append(payload)
                if (state.pending_revision is not None or
                        state.pending_rig_revision_id is not None or
                        payload.get("expectedVersion") != state.rig_selection_version or
                        payload.get("expectedScheduleRevisionId") != state.active_revision["revisionId"] or
                        payload.get("expectedScheduleProfileSha256") != state.active_revision["profileSha256"] or
                        not payload.get("acknowledgeUnvalidated")):
                    self._send_json(409, {"title": "rig stage conflict"})
                    return
                rig_rev = state.rig_revisions[payload["revisionId"]]
                staged_profile = json.loads(json.dumps(state.active_revision["profile"]))
                staged_profile["module"] = {"type": rig_rev["module"]["type"], "options": None}
                merged_rig = dict(staged_profile["rig"])
                merged_rig["sensor"] = rig_rev["rig"]["sensor"]
                if rig_rev["rig"].get("readout") is None:
                    merged_rig.pop("readout", None)
                else:
                    merged_rig["readout"] = rig_rev["rig"]["readout"]
                merged_rig["optics"] = rig_rev["rig"]["optics"]
                merged_rig["orientation"] = rig_rev["rig"]["orientation"]
                staged_profile["rig"] = merged_rig
                staged_schedule_id = f"profile-{state.next_revision_number:08d}-rigstage"
                staged_schedule = {
                    "revisionId": staged_schedule_id,
                    "revisionNumber": state.next_revision_number,
                    "profile": staged_profile,
                    "profileSha256": "3" * 64,
                    "scheduleSha256": state.active_revision["scheduleSha256"],
                    "source": "named-rig-stage",
                    "actor": "owner",
                    "reason": "restart required",
                }
                state.next_revision_number += 1
                state.revisions_by_id[staged_schedule_id] = staged_schedule
                state.revision_modules[staged_schedule_id] = rig_rev["module"]
                state.pending_revision = staged_schedule
                state.state_version += 1
                state.pending_rig_revision_id = rig_rev["revisionId"]
                state.pending_rig_schedule_revision_id = staged_schedule_id
                state.rig_selection_version += 1
                self._send_json(200, {
                    "receiptId": uuid.uuid4().hex,
                    "revisionId": rig_rev["revisionId"],
                    "version": state.rig_selection_version,
                    "disposition": "restart_required",
                    "acknowledgedUnvalidated": True,
                    "scheduleRevisionId": staged_schedule_id,
                })
                return
            self._send(404)

    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)
    thread.start()
    return server, thread


class FixtureActivationTests(unittest.TestCase):
    def make_db(self):
        parent = tempfile.TemporaryDirectory()
        self.addCleanup(parent.cleanup)
        return Path(parent.name) / "journal" / "raw-ingress.db"

    def start_server(self, state):
        server, thread = _start_mock_cameraagent(state)

        def stop():
            server.shutdown()
            server.server_close()
            thread.join(timeout=5)

        self.addCleanup(stop)
        return server.server_address[1]

    def test_activate_camera_fixture_happy_path_and_exact_contract(self):
        db_path = self.make_db()
        state = _MockCameraAgentState(admissions_db=db_path)
        port = self.start_server(state)
        result = qualification.activate_camera_fixture(
            port, state.email, state.password,
            fixture_config=state.fixture_config, admissions_db=db_path,
        )
        self.assertEqual("profile-00000002-fixture", result["revisionId"])
        self.assertEqual(state.fixture_sha, result["profileSha256"])
        self.assertFalse(result["alreadyActive"])
        self.assertFalse(result["rigReconciled"])
        self.assertEqual("virtual-sky-1", result["centeredAttachment"]["cameraId"])
        self.assertEqual(state.agent_id, result["centeredAttachment"]["agentId"])
        self.assertIsNotNone(state.replacement_password)
        self.assertNotEqual(state.password, state.replacement_password)
        self.assertEqual([
            ("GET", "/Account/Login"),
            ("POST", "/Account/Login"),
            ("GET", "/api/internal/owner-bootstrap/status"),
            ("GET", "/Account/ReplaceTemporaryPassword"),
            ("POST", "/Account/ReplaceTemporaryPassword"),
            ("GET", "/api/internal/owner-bootstrap/status"),
            ("GET", "/api/v1/operations/schedule"),
            ("GET", "/Account/Login"),
            ("POST", "/api/v1/operations/schedule/activate"),
            ("GET", "/api/v1/operations/schedule"),
            ("GET", "/api/v1/operations/rig-profiles/"),
            ("GET", "/api/v1/operations/summary"),
            ("GET", "/api/v1/operations/schedule"),
        ], state.requests)
        self.assertEqual(1, len(state.activation_calls))
        activation = state.activation_calls[0]
        self.assertEqual("application/json", activation["contentType"])
        self.assertEqual(state.ready_af_token, activation["antiforgery"])
        self.assertEqual(state.antiforgery_cookie, activation["cookies"][".AspNetCore.Antiforgery.Test"])
        self.assertEqual(state.ready_auth_cookie, activation["cookies"]["HvoCameraAgent.Auth"])
        self.assertTrue(activation["idempotencyKey"].startswith("qual-fixture-activate-"))
        self.assertLessEqual(len(activation["idempotencyKey"]), 128)
        self.assertEqual({
            "revisionId": "profile-00000002-fixture",
            "expectedVersion": 2,
            "reason": "Activate qualification camera fixture",
        }, activation["payload"])

    def test_activate_camera_fixture_cross_rig_bayer_rggb16_stages_named_rig_restarts_and_activates(self):
        db_path = self.make_db()
        bayer_fixture = _make_sample_fixture_config(color=True, camera_id="virtual-sky-bayer-1")
        state = _MockCameraAgentState(fixture_config=bayer_fixture, admissions_db=db_path)
        # Verify the real C# equipment guard would reject direct activation before rig reconciliation.
        self.assertFalse(state.equipment_matches_active_rig("profile-00000002-fixture"))
        port = self.start_server(state)
        result = qualification.activate_camera_fixture(
            port, state.email, state.password,
            fixture_config=bayer_fixture, admissions_db=db_path,
            restart_host=state.simulate_restart,
        )
        self.assertEqual("profile-00000002-fixture", result["revisionId"])
        self.assertEqual(state.fixture_sha, result["profileSha256"])
        self.assertFalse(result["alreadyActive"])
        self.assertTrue(result["rigReconciled"])
        self.assertEqual("virtual-sky-bayer-1", result["centeredAttachment"]["cameraId"])
        self.assertEqual(1, state.restarts)
        self.assertEqual(1, len(state.rig_stage_calls))
        self.assertTrue(state.equipment_matches_active_rig("profile-00000002-fixture"))
        self.assertEqual("profile-00000002-fixture", state.active_revision["revisionId"])
        self.assertIsNone(state.pending_revision)
        self.assertEqual(1, len(state.activation_calls))
        self.assertEqual("/api/v1/operations/schedule/rollback", state.activation_calls[0]["route"])
        self.assertIn(("POST", "/api/v1/operations/schedule/stage"), state.requests)
        self.assertIn(("POST", "/api/v1/operations/rig-profiles/stage"), state.requests)

    def test_activate_camera_fixture_cross_rig_module_options_only_diff_falls_back_on_409(self):
        db_path = self.make_db()
        options_diff_fixture = _make_sample_fixture_config(
            same_rig_as_installer=True,
            camera_id="virtual-sky-opts-1",
            module_options_override={"seed": 9999, "asi174Sensor": {"enabled": True, "blackLevelAdu": 64.0}},
        )
        state = _MockCameraAgentState(fixture_config=options_diff_fixture, admissions_db=db_path)
        self.assertFalse(state.equipment_matches_active_rig("profile-00000002-fixture"))
        port = self.start_server(state)
        result = qualification.activate_camera_fixture(
            port, state.email, state.password,
            fixture_config=options_diff_fixture, admissions_db=db_path,
            restart_host=state.simulate_restart,
        )
        self.assertTrue(result["rigReconciled"])
        self.assertEqual(1, state.restarts)
        self.assertEqual(2, len(state.activation_calls))
        self.assertEqual("/api/v1/operations/schedule/activate", state.activation_calls[0]["route"])
        self.assertEqual("/api/v1/operations/schedule/rollback", state.activation_calls[1]["route"])

    def test_activate_camera_fixture_fails_closed_when_centered_worker_never_attaches_despite_healthy(self):
        db_path = self.make_db()
        state = _MockCameraAgentState(admissions_db=db_path, attach_centered_worker=False)
        port = self.start_server(state)
        with self.assertRaisesRegex(QualificationError, "centered worker attachment deadline elapsed"):
            qualification.activate_camera_fixture(
                port, state.email, state.password,
                fixture_config=state.fixture_config, admissions_db=db_path,
                deadline=time.monotonic() + 0.35,
            )

    def test_activate_camera_fixture_rejects_different_valid_centered_fixture_even_with_matching_file_sha(self):
        expected_fixture = _make_sample_fixture_config(same_rig_as_installer=True, camera_id="expected-cam")
        wrong_fixtures = (
            ("different-camera-id", _make_sample_fixture_config(same_rig_as_installer=True, camera_id="other-cam")),
            ("different-pixel-format", _make_sample_fixture_config(color=True, camera_id="expected-cam")),
            ("different-exposure", _make_sample_fixture_config(
                same_rig_as_installer=True, camera_id="expected-cam", exposure="00:00:01.000",
            )),
            ("different-dimensions", _make_sample_fixture_config(same_rig_as_installer=False, camera_id="expected-cam")),
        )
        for name, server_fixture in wrong_fixtures:
            with self.subTest(case=name):
                db_path = self.make_db()
                state = _MockCameraAgentState(
                    fixture_config=expected_fixture,
                    server_fixture_config=server_fixture,
                    admissions_db=db_path,
                )
                port = self.start_server(state)
                with self.assertRaisesRegex(QualificationError, "does not match the supplied camera fixture"):
                    qualification.activate_camera_fixture(
                        port, state.email, state.password,
                        fixture_config=expected_fixture, admissions_db=db_path,
                        restart_host=state.simulate_restart,
                    )

    def test_activate_camera_fixture_slow_drip_response_enforces_elapsed_deadline(self):
        db_path = self.make_db()
        state = _MockCameraAgentState(admissions_db=db_path, slow_drip_path="/api/v1/operations/schedule")
        port = self.start_server(state)
        started = time.monotonic()
        with self.assertRaisesRegex(QualificationError, "deadline elapsed"):
            qualification.activate_camera_fixture(
                port, state.email, state.password,
                fixture_config=state.fixture_config, admissions_db=db_path,
                deadline=started + 0.5,
            )
        elapsed = time.monotonic() - started
        self.assertLess(elapsed, 2.0)

    def test_activate_camera_fixture_retries_transient_503_on_login_and_accepts_absolute_same_origin_redirects(self):
        db_path = self.make_db()
        state = _MockCameraAgentState(
            admissions_db=db_path,
            transient_503_counts={"/Account/Login": 2, "/api/v1/operations/schedule": 1},
            absolute_redirects=True,
        )
        port = self.start_server(state)
        result = qualification.activate_camera_fixture(
            port, state.email, state.password,
            fixture_config=state.fixture_config, admissions_db=db_path,
        )
        self.assertEqual("profile-00000002-fixture", result["revisionId"])
        self.assertEqual(0, state.transient_503_counts["/Account/Login"])
        self.assertEqual(0, state.transient_503_counts["/api/v1/operations/schedule"])

    def test_activate_camera_fixture_cross_rig_pending_runtime_failure_fails_closed(self):
        db_path = self.make_db()
        bayer_fixture = _make_sample_fixture_config(color=True, camera_id="virtual-sky-bayer-fail")
        state = _MockCameraAgentState(
            fixture_config=bayer_fixture,
            admissions_db=db_path,
            pending_runtime_failure_on_restart="Pending rig failed startup validation (InvalidOperationException).",
        )
        port = self.start_server(state)
        with self.assertRaisesRegex(QualificationError, "pending rig failed startup reconciliation"):
            qualification.activate_camera_fixture(
                port, state.email, state.password,
                fixture_config=bayer_fixture, admissions_db=db_path,
                restart_host=state.simulate_restart,
            )

    def test_install_release_end_to_end_activates_fixture_before_first_resume_without_leaking_secrets(self):
        for name, fixture_cfg, expected_reconciled in (
            ("mono16-same-rig", _make_sample_fixture_config(same_rig_as_installer=True), False),
            ("bayer-rggb16-cross-rig", _make_sample_fixture_config(color=True, camera_id="virtual-sky-bayer"), True),
        ):
            with self.subTest(case=name), tempfile.TemporaryDirectory() as parent:
                root = Path(parent)
                db_path = root / "journal" / "raw-ingress.db"
                state = _MockCameraAgentState(fixture_config=fixture_cfg, admissions_db=db_path)
                port = self.start_server(state)
                boot = root / "boot-id"
                boot.write_text("boot-1\n")
                camera_path = root / "camera.json"
                camera_path.write_text(json.dumps(fixture_cfg))
                order = []
                docker = Mock()
                docker.owns.return_value = True
                docker.inspect.return_value = {"State": {"Running": True, "Health": {"Status": "healthy"}}}

                def docker_run(*cmd_args, **_kwargs):
                    if cmd_args[:3] == ("container", "start", "app") and state.pending_rig_revision_id is not None:
                        state.simulate_restart()
                    return ""

                docker.run.side_effect = docker_run
                agent = Mock(admissions=db_path)
                agent.sample.return_value = []
                agent.ready.return_value = {"inForce": True, "resumed": False}
                password_files = []

                def run_installer(_runner, _docker, _path, args, log):
                    order.append(f"installer:{args[0]}")
                    if args[0] == "install":
                        self.assertNotIn("--generate-password", args)
                        pw_path = Path(args[args.index("--password-file") + 1])
                        self.assertEqual(0o600, stat.S_IMODE(pw_path.lstat().st_mode))
                        password_files.append(pw_path)
                        state.password = pw_path.read_text().strip()
                    elif args[0] == "first-resume":
                        self.assertEqual("profile-00000002-fixture", state.active_revision["revisionId"])
                        self.assertIsNone(state.pending_revision)
                        owners = qualification._read_centered_owners(db_path)
                        self.assertEqual(1, len(owners))
                        self.assertEqual(1, owners[0]["active_flag"])
                        self.assertEqual(fixture_cfg["centeredExposure"]["cameraId"], owners[0]["camera_id"])
                    with log.open("a") as output:
                        output.write(f"command:{args[0]}\n")

                args = SimpleNamespace(release_dir=str(root / "release"), pre_beta_unattested=False, release_tag=BASELINE_TAG,
                                       archive_profile=None, phase="campaign", camera_config=str(camera_path))
                with patch.multiple(
                    qualification,
                    verified_release=Mock(return_value=(root / "installer", root / "rel", root / "cat", {"commit": "a" * 40})),
                    free_port=Mock(return_value=port),
                    installer=Mock(side_effect=run_installer),
                    installed_agent=Mock(return_value=(agent, "silo", {"osync": "on"}, "img")),
                    installed_application=Mock(return_value="app"),
                    campaign_installation=Mock(return_value={}),
                    installed_camera_fixture=Mock(return_value={
                        "cameraFixtureSha256": "c" * 64,
                        "cameraPixelFormat": fixture_cfg["rig"]["sensor"]["pixelFormat"],
                    }),
                    BOOT_ID=boot,
                ):
                    qualification.install_release(args, Mock(), docker, root, "amd64",
                                                  "12345678-1234-1234-1234-123456789abc", "inv")
                self.assertEqual(["installer:install", "installer:first-resume"], order)
                self.assertEqual(1 if expected_reconciled else 0, state.restarts)
                self.assertEqual(1, len(state.activation_calls))
                self.assertFalse(password_files[0].exists())
                secrets_to_hide = (
                    state.password,
                    state.replacement_password,
                    state.antiforgery_cookie,
                    state.temp_auth_cookie,
                    state.ready_auth_cookie,
                    state.pre_auth_token,
                    state.temp_replace_token,
                    state.ready_af_token,
                )
                for path in (root / "state.json", root / "installer.log"):
                    content = path.read_text()
                    for secret in secrets_to_hide:
                        self.assertNotIn(secret, content)

    def test_private_password_file_cleans_up_when_installer_fails(self):
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            seen = []
            with self.assertRaisesRegex(RuntimeError, "boom"):
                with qualification._private_password_file(root, "Q1!secret-value-1234Aa") as path:
                    seen.append(path)
                    self.assertTrue(path.is_file())
                    self.assertEqual(0o600, stat.S_IMODE(path.lstat().st_mode))
                    raise RuntimeError("boom")
            self.assertFalse(seen[0].exists())

    def test_activate_camera_fixture_accepts_already_active_centered_fixture_and_rejects_non_centered(self):
        db_path = self.make_db()
        ready_state = _MockCameraAgentState(
            password_change_required=False, already_active=True, active_centered=True, admissions_db=db_path,
        )
        port = self.start_server(ready_state)
        result = qualification.activate_camera_fixture(
            port, ready_state.email, ready_state.password,
            fixture_config=ready_state.fixture_config, admissions_db=db_path,
        )
        self.assertEqual("profile-00000001-default", result["revisionId"])
        self.assertEqual(ready_state.fixture_sha, result["profileSha256"])
        self.assertTrue(result["alreadyActive"])
        self.assertEqual([], ready_state.activation_calls)

        bad_db = self.make_db()
        non_centered = _MockCameraAgentState(
            password_change_required=False, already_active=True, active_centered=False, admissions_db=bad_db,
        )
        bad_port = self.start_server(non_centered)
        with self.assertRaisesRegex(QualificationError, "centeredExposure does not match"):
            qualification.activate_camera_fixture(
                bad_port, non_centered.email, non_centered.password,
                fixture_config=non_centered.fixture_config, admissions_db=bad_db,
            )

    def test_activate_camera_fixture_failure_modes_and_secret_hygiene(self):
        cases = (
            ("wrong-password", {}, "wrong-secret-password-XYZ", "owner sign-in failed"),
            ("login-redirect-to-login", {"login_redirect_override": "/Account/Login"}, None,
             "unexpected location"),
            ("login-external-redirect", {"login_redirect_override": "https://evil.example/"}, None,
             "invalid redirect"),
            ("login-protocol-relative-redirect", {"login_redirect_override": "//evil.example/"}, None,
             "invalid redirect"),
            ("login-backslash-redirect", {"login_redirect_override": "\\\\evil.example\\p"}, None,
             "invalid redirect"),
            ("login-wrong-port-redirect", {"login_redirect_override": "http://127.0.0.1:1/"}, None,
             "invalid redirect"),
            ("login-userinfo-redirect", {"login_redirect_override": "http://user@127.0.0.1:80/"}, None,
             "invalid redirect"),
            ("replace-external-redirect", {"replace_redirect_override": "https://evil.example/"}, None,
             "invalid redirect"),
            ("replace-unexpected-path", {"replace_redirect_override": "/Account/InvalidUser"}, None,
             "did not redirect to the root page"),
            ("replace-still-required", {"post_replace_still_required": True}, None,
             "did not reach owner-ready"),
            ("missing-pending-revision", {"missing_pending": True}, None,
             "neither active nor staged"),
            ("non-file-draft-pending", {"pending_source": "operator-draft"}, None,
             "not staged from the installed camera fixture"),
            ("non-centered-pending", {"pending_centered": False}, None,
             "centeredExposure does not match"),
            ("activation-http-conflict", {"activate_status": 409}, None,
             "schedule activation failed \\(HTTP 409\\)"),
            ("activation-response-mismatch", {"activate_mismatch": True}, None,
             "pending revision active"),
            ("reread-active-mismatch", {"reread_mismatch": True}, None,
             "does not match the installed camera fixture digest"),
            ("malformed-nan-schedule-json", {"malformed_schedule_body": '{"stateVersion": NaN}'}, None,
             "malformed JSON"),
            ("malformed-infinity-schedule-json", {"malformed_schedule_body": '{"stateVersion": Infinity}'}, None,
             "malformed JSON"),
            ("cross-rig-without-restart-hook", {"fixture_config": _make_sample_fixture_config(color=True)}, None,
             "requires a supported container restart"),
        )
        for name, kwargs, override_password, pattern in cases:
            with self.subTest(case=name):
                db_path = self.make_db()
                state = _MockCameraAgentState(admissions_db=db_path, **kwargs)
                port = self.start_server(state)
                supplied_password = override_password or state.password
                with self.assertRaisesRegex(QualificationError, pattern) as raised:
                    qualification.activate_camera_fixture(
                        port, state.email, supplied_password,
                        fixture_config=state.fixture_config, admissions_db=db_path,
                    )
                message = str(raised.exception)
                for secret in (
                    supplied_password,
                    state.password,
                    state.replacement_password,
                    state.antiforgery_cookie,
                    state.temp_auth_cookie,
                    state.ready_auth_cookie,
                    state.pre_auth_token,
                    state.temp_replace_token,
                    state.ready_af_token,
                ):
                    if secret:
                        self.assertNotIn(secret, message)

    def test_activate_camera_fixture_password_replacement_failure_hides_echoed_passwords(self):
        db_path = self.make_db()
        state = _MockCameraAgentState(admissions_db=db_path)
        port = self.start_server(state)
        with patch.object(qualification, "_generate_owner_password", return_value="skymonitor"):
            with self.assertRaisesRegex(QualificationError, "password replacement failed \\(HTTP 200\\)") as raised:
                qualification.activate_camera_fixture(
                    port, state.email, state.password,
                    fixture_config=state.fixture_config, admissions_db=db_path,
                )
        message = str(raised.exception)
        self.assertNotIn(state.password, message)
        self.assertNotIn("skymonitor", message)
        self.assertNotIn(state.temp_replace_token, message)

    def test_activate_camera_fixture_enforces_deadline(self):
        db_path = self.make_db()
        state = _MockCameraAgentState(admissions_db=db_path)
        port = self.start_server(state)
        with self.assertRaisesRegex(QualificationError, "deadline elapsed"):
            qualification.activate_camera_fixture(
                port, state.email, state.password,
                fixture_config=state.fixture_config, admissions_db=db_path,
                deadline=qualification.time.monotonic() - 1,
            )

    def test_operator_activation_timeout_provides_arm64_headroom(self):
        self.assertEqual(240, qualification.OPERATOR_ACTIVATION_TIMEOUT_SECONDS)

    def test_activate_camera_fixture_normalizes_simulation_response_and_horizon_obstruction_web_defaults(self):
        minimal_sim_response = {
            "modelVersion": "zwo-asi174mm-12bit-v1",
            "adcBitDepth": 12,
            "minimumGainControl": 0,
            "maximumGainControl": 400,
            "electronsPerAduAtZeroGain": 7.9,
            "gainControlDivisor": 200,
            "maximumFullWellElectrons": 32400,
            "readNoisePoints": [
                {"gainControl": 0, "readNoiseElectrons": 5.9},
                {"gainControl": 400, "readNoiseElectrons": 3.6},
            ],
            "blackLevelAdu": 64,
            "gainUnits": "ZWO 0.1 dB",
            "compatibilityLabel": "ASI174MM native 12-bit ADU in Mono16",
            # Deliberately omit shotNoiseEnabled, darkNoiseEnabled, clampFullWellToAdcRange,
            # colorResponse, excludeBlackLevelFromFullWellRange, highConversionGainControl,
            # highConversionReadNoiseElectrons, and calibrationStatus.
        }
        minimal_horizon = {
            "schemaVersion": "horizon-obstruction-v1",
            "profileId": "site-horizon-1",
            "revision": 1,
            "installationId": "inst-1",
            "siteIdentitySha256": "a" * 64,
            "geometryIdentitySha256": "b" * 64,
            "source": "Manual",
            "maximumInterpolationGapDegrees": 15,
            "samples": [
                {"azimuthDegrees": 0, "elevationDegrees": 12},
                {"azimuthDegrees": 180},  # Omit elevationDegrees -> serialized as null by Web JSON.
            ],
        }
        fixture_cfg = _make_sample_fixture_config(
            same_rig_as_installer=True,
            camera_id="virtual-sky-mono-sim",
            simulation_response=minimal_sim_response,
            horizon_obstruction=minimal_horizon,
        )
        db_path = self.make_db()
        state = _MockCameraAgentState(fixture_config=fixture_cfg, admissions_db=db_path)
        # Keep active revision on matching horizon + simulationResponse in full Web JSON form
        # so _equipment_differs exercises omitted-vs-explicit Web defaults directly too.
        state.default_revision["profile"]["rig"]["sensor"]["simulationResponse"] = _to_wire_simulation_response(
            minimal_sim_response
        )
        state.default_revision["profile"]["rig"]["horizonObstruction"] = _to_wire_horizon_obstruction(
            minimal_horizon
        )
        state.rig_revisions[state.active_rig_revision_id]["rig"]["sensor"]["simulationResponse"] = (
            _to_wire_simulation_response(minimal_sim_response)
        )
        state.rig_revisions[state.active_rig_revision_id]["rig"]["horizonObstruction"] = (
            _to_wire_horizon_obstruction(minimal_horizon)
        )
        state.rig_revisions[state.active_rig_revision_id]["signature"] = _equipment_signature(
            state.installer_config["module"],
            state.rig_revisions[state.active_rig_revision_id]["rig"],
        )
        # Confirm the wire profile indeed carries explicit nulls and uppercase SHAs.
        wire_sim = state.pending_revision["profile"]["rig"]["sensor"]["simulationResponse"]
        self.assertIsNone(wire_sim["colorResponse"])
        self.assertIsNone(wire_sim["calibrationStatus"])
        self.assertFalse(wire_sim["clampFullWellToAdcRange"])
        wire_horizon = state.pending_revision["profile"]["rig"]["horizonObstruction"]
        self.assertEqual("A" * 64, wire_horizon["siteIdentitySha256"])
        self.assertIn("elevationDegrees", wire_horizon["samples"][1])
        self.assertIsNone(wire_horizon["samples"][1]["elevationDegrees"])

        expected = qualification._extract_expected_fixture_identity(fixture_cfg)
        self.assertFalse(qualification._equipment_differs(state.default_revision["profile"], expected))

        port = self.start_server(state)
        result = qualification.activate_camera_fixture(
            port, state.email, state.password,
            fixture_config=fixture_cfg, admissions_db=db_path,
        )
        self.assertEqual("profile-00000002-fixture", result["revisionId"])
        self.assertFalse(result["rigReconciled"])

        # Real differences in simulationResponse or horizonObstruction must still fail activation.
        for label, mutated_sim, mutated_horizon in (
            ("sim-clamp-mismatch", {**minimal_sim_response, "clampFullWellToAdcRange": True}, minimal_horizon),
            (
                "sim-color-response-mismatch",
                {**minimal_sim_response, "colorResponse": {"red": 1.0, "green": 1.0, "blue": 1.0}},
                minimal_horizon,
            ),
            (
                "horizon-sample-mismatch",
                minimal_sim_response,
                {
                    **minimal_horizon,
                    "samples": [
                        {"azimuthDegrees": 0, "elevationDegrees": 18.0},
                        {"azimuthDegrees": 180, "elevationDegrees": None},
                    ],
                },
            ),
        ):
            with self.subTest(case=label):
                bad_db = self.make_db()
                server_cfg = _make_sample_fixture_config(
                    same_rig_as_installer=True,
                    camera_id="virtual-sky-mono-sim",
                    simulation_response=mutated_sim,
                    horizon_obstruction=mutated_horizon,
                )
                bad_state = _MockCameraAgentState(
                    fixture_config=fixture_cfg,
                    server_fixture_config=server_cfg,
                    admissions_db=bad_db,
                )
                bad_port = self.start_server(bad_state)
                with self.assertRaisesRegex(QualificationError, "equipment does not match the supplied camera fixture"):
                    qualification.activate_camera_fixture(
                        bad_port, bad_state.email, bad_state.password,
                        fixture_config=fixture_cfg, admissions_db=bad_db,
                    )

    def test_activate_camera_fixture_verifies_rig_pipeline_control_policy_profile_version_and_schedule_rules(self):
        # Equivalent omitted-default fixture vs full Web-serialized server response must succeed.
        omitted_defaults_fixture = _make_sample_fixture_config(
            same_rig_as_installer=True,
            camera_id="virtual-sky-policy",
            rig_pipeline_override={
                "captureInterval": "00:00:20",
                "dayExposure": "00:00:00.250",
                "nightExposure": "00:00:00.250",
                "dayGain": 0,
                "nightGain": 150,
                # Omit cadenceMode, captureFailureInitialDelay, captureFailureMaximumDelay, preference, etc.
                "envelope": {
                    "minExposure": "00:00:00.050",
                    "maxExposure": "00:00:30",
                    "minGain": 0,
                    "maxGain": 400,
                    "dayDefaults": {"exposure": "00:00:00.250", "gain": 0},
                    "nightDefaults": {"exposure": "00:00:00.250", "gain": 150},
                    "targetAduLevel": 0.65,
                },
            },
            control_policy_override={
                "exposureControl": "HostMetered",
                "gainControl": "HostMetered",
                # Omit temperature, metering defaults, solarRegimes defaults; use flags string for cfaSelection.
                "metering": {"cfaSelection": "GreenOnRedRow, GreenOnBlueRow"},
                "solarRegimes": {},
            },
            # Omit profileVersion -> defaults to "unversioned".
            profile_version=None,
            date_exceptions=[{
                "id": "exc-1",
                "date": "2026-12-25",
                "forceClosed": True,
            }],
            blackouts=[{
                "id": "blk-1",
                "startUtc": "2026-12-26T01:00:00Z",
                "endUtc": "2026-12-26T02:00:00Z",
            }],
        )
        db_path = self.make_db()
        state = _MockCameraAgentState(fixture_config=omitted_defaults_fixture, admissions_db=db_path)
        # Confirm Web wire payload uses explicit defaults/ints/+00:00.
        wire_rig = state.pending_revision["profile"]["rig"]
        self.assertEqual("unversioned", wire_rig["profileVersion"])
        self.assertEqual({"mode": 0, "targetC": None}, wire_rig["controlPolicy"]["temperature"])
        self.assertEqual(6, wire_rig["controlPolicy"]["metering"]["cfaSelection"])
        self.assertEqual(
            "2026-12-26T01:00:00+00:00",
            state.pending_revision["profile"]["schedule"]["blackouts"][0]["startUtc"],
        )
        port = self.start_server(state)
        result = qualification.activate_camera_fixture(
            port, state.email, state.password,
            fixture_config=omitted_defaults_fixture, admissions_db=db_path,
        )
        self.assertEqual("profile-00000002-fixture", result["revisionId"])

        # Omitted dateExceptions/blackouts in fixture must match empty [] arrays from server.
        empty_rules_fixture = _make_sample_fixture_config(same_rig_as_installer=True, camera_id="virtual-sky-empty")
        empty_rules_server = _make_sample_fixture_config(
            same_rig_as_installer=True, camera_id="virtual-sky-empty", date_exceptions=[], blackouts=[],
        )
        db_empty = self.make_db()
        empty_state = _MockCameraAgentState(
            fixture_config=empty_rules_fixture,
            server_fixture_config=empty_rules_server,
            admissions_db=db_empty,
        )
        empty_port = self.start_server(empty_state)
        empty_result = qualification.activate_camera_fixture(
            empty_port, empty_state.email, empty_state.password,
            fixture_config=empty_rules_fixture, admissions_db=db_empty,
        )
        self.assertEqual("profile-00000002-fixture", empty_result["revisionId"])

        # Tampering with rig.pipeline, rig.controlPolicy, rig.profileVersion, dateExceptions, or blackouts MUST fail.
        base_fixture = _make_sample_fixture_config(
            same_rig_as_installer=True,
            camera_id="virtual-sky-tamper",
            profile_version="rig-profile-v1",
            date_exceptions=[{
                "id": "exc-1",
                "date": "2026-12-25",
                "forceClosed": True,
            }],
            blackouts=[{
                "id": "blk-1",
                "startUtc": "2026-12-26T01:00:00Z",
                "endUtc": "2026-12-26T02:00:00Z",
            }],
        )
        tamper_cases = []

        # 1. rig.pipeline.envelope.minExposure changed 50ms -> 150ms
        min_exp_cfg = json.loads(json.dumps(base_fixture))
        min_exp_cfg["rig"]["pipeline"]["envelope"]["minExposure"] = "00:00:00.1500000"
        tamper_cases.append(("rig-pipeline-min-exposure", min_exp_cfg, "rig policy does not match"))

        # 2. rig.pipeline.cadenceMode changed
        cadence_cfg = json.loads(json.dumps(base_fixture))
        cadence_cfg["rig"]["pipeline"]["cadenceMode"] = "Continuous"
        tamper_cases.append(("rig-pipeline-cadence", cadence_cfg, "rig policy does not match"))

        # 3. rig.controlPolicy exposureControl changed
        ctrl_cfg = json.loads(json.dumps(base_fixture))
        ctrl_cfg["rig"]["controlPolicy"]["exposureControl"] = "HostMetered"
        tamper_cases.append(("rig-control-policy-ownership", ctrl_cfg, "rig policy does not match"))

        # 4. rig.controlPolicy temperature.targetC changed
        temp_cfg = json.loads(json.dumps(base_fixture))
        temp_cfg["rig"]["controlPolicy"]["temperature"]["targetC"] = -10.0
        tamper_cases.append(("rig-control-policy-temperature", temp_cfg, "rig policy does not match"))

        # 5. rig.profileVersion changed
        ver_cfg = json.loads(json.dumps(base_fixture))
        ver_cfg["rig"]["profileVersion"] = "rig-profile-v2"
        tamper_cases.append(("rig-profile-version", ver_cfg, "rig policy does not match"))

        # 6. schedule.dateExceptions changed
        date_exc_cfg = json.loads(json.dumps(base_fixture))
        date_exc_cfg["schedule"]["dateExceptions"] = [{
            "id": "exc-1",
            "date": "2026-12-26",
            "forceClosed": True,
        }]
        tamper_cases.append(("schedule-date-exceptions", date_exc_cfg, "schedule does not match"))

        # 7. schedule.blackouts changed
        blackout_cfg = json.loads(json.dumps(base_fixture))
        blackout_cfg["schedule"]["blackouts"] = [{
            "id": "blk-1",
            "startUtc": "2026-12-26T01:00:00Z",
            "endUtc": "2026-12-26T03:00:00Z",
        }]
        tamper_cases.append(("schedule-blackouts", blackout_cfg, "schedule does not match"))

        for case_name, tampered_expected, pattern in tamper_cases:
            with self.subTest(case=case_name):
                bad_db = self.make_db()
                bad_state = _MockCameraAgentState(
                    fixture_config=tampered_expected,
                    server_fixture_config=base_fixture,
                    admissions_db=bad_db,
                )
                bad_port = self.start_server(bad_state)
                with self.assertRaisesRegex(QualificationError, pattern):
                    qualification.activate_camera_fixture(
                        bad_port, bad_state.email, bad_state.password,
                        fixture_config=tampered_expected, admissions_db=bad_db,
                    )

    def _start_raw_tcp_server(self, handler):
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind(("127.0.0.1", 0))
        listener.listen(8)
        listener.settimeout(0.05)
        stop_event = threading.Event()
        workers = []

        def accept_loop():
            while not stop_event.is_set():
                try:
                    conn, _addr = listener.accept()
                except TimeoutError:
                    continue
                except OSError:
                    break
                worker = threading.Thread(target=handler, args=(conn, stop_event), daemon=True)
                workers.append(worker)
                worker.start()

        thread = threading.Thread(target=accept_loop, daemon=True)
        thread.start()

        def cleanup():
            stop_event.set()
            with closing(listener):
                pass
            thread.join(timeout=2)
            for worker in workers:
                worker.join(timeout=2)

        self.addCleanup(cleanup)
        return listener.getsockname()[1]

    def test_owner_operator_client_enforces_total_deadline_on_slow_drip_headers_and_chunked_framing(self):
        def _drain_request(conn):
            conn.settimeout(1.0)
            buf = b""
            while b"\r\n\r\n" not in buf:
                chunk = conn.recv(1024)
                if not chunk:
                    break
                buf += chunk

        def _drip_bytes(conn, payload, stop_event):
            for byte in payload:
                if stop_event.is_set():
                    break
                try:
                    conn.sendall(bytes([byte]))
                except OSError:
                    break
                time.sleep(0.035)

        def header_drip_handler(conn, stop_event):
            with closing(conn):
                _drain_request(conn)
                _drip_bytes(conn, b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK", stop_event)

        def chunked_framing_drip_handler(conn, stop_event):
            with closing(conn):
                _drain_request(conn)
                try:
                    conn.sendall(b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n")
                except OSError:
                    return
                # Drip chunk-size line + body + terminating chunk 1 byte every 35 ms.
                _drip_bytes(conn, b"10;ext=slow\r\n0123456789abcdef\r\n0\r\n\r\n", stop_event)

        for label, handler in (
            ("slow-drip-headers", header_drip_handler),
            ("slow-drip-chunked-framing", chunked_framing_drip_handler),
        ):
            with self.subTest(case=label):
                port = self._start_raw_tcp_server(handler)
                started = time.monotonic()
                client = qualification._OwnerOperatorClient("127.0.0.1", port, deadline=started + 0.2)
                with self.assertRaisesRegex(QualificationError, "deadline elapsed"):
                    client.request("GET", "/slow", step=label, retry_transient=False)
                elapsed = time.monotonic() - started
                self.assertLess(elapsed, 0.4)

    def test_owner_operator_client_handles_connection_close_200_and_503_retry_without_ebadf(self):
        attempts = {"count": 0}

        def _drain_request(conn):
            conn.settimeout(1.0)
            buf = b""
            while b"\r\n\r\n" not in buf:
                chunk = conn.recv(1024)
                if not chunk:
                    break
                buf += chunk

        def close_200_handler(conn, _stop_event):
            with closing(conn):
                _drain_request(conn)
                conn.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK")

        def close_empty_200_handler(conn, _stop_event):
            with closing(conn):
                _drain_request(conn)
                conn.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")

        def close_503_then_200_handler(conn, _stop_event):
            with closing(conn):
                _drain_request(conn)
                attempts["count"] += 1
                if attempts["count"] == 1:
                    conn.sendall(
                        b"HTTP/1.1 503 Service Unavailable\r\nContent-Length: 11\r\nConnection: close\r\n\r\nstarting up"
                    )
                else:
                    conn.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK")

        port_200 = self._start_raw_tcp_server(close_200_handler)
        client_200 = qualification._OwnerOperatorClient("127.0.0.1", port_200, deadline=time.monotonic() + 5.0)
        status, _, body = client_200.request("GET", "/ok", step="close-200", retry_transient=False)
        self.assertEqual((200, b"OK"), (status, body))

        port_empty = self._start_raw_tcp_server(close_empty_200_handler)
        client_empty = qualification._OwnerOperatorClient("127.0.0.1", port_empty, deadline=time.monotonic() + 5.0)
        status, _, body = client_empty.request("GET", "/empty", step="close-empty", retry_transient=False)
        self.assertEqual((200, b""), (status, body))

        port_503 = self._start_raw_tcp_server(close_503_then_200_handler)
        client_503 = qualification._OwnerOperatorClient("127.0.0.1", port_503, deadline=time.monotonic() + 5.0)
        status, _, body = client_503.request("GET", "/retry", step="close-503", retry_transient=True)
        self.assertEqual((200, b"OK"), (status, body))
        self.assertEqual(2, attempts["count"])

    def test_activate_camera_fixture_matches_web_serializer_defaults_and_numeric_strings(self):
        sim_response_with_web_variants = {
            "modelVersion": "zwo-asi174mm-12bit-v1",
            "adcBitDepth": "12",
            "minimumGainControl": "0",
            "maximumGainControl": 400,
            "electronsPerAduAtZeroGain": "7.9",
            "gainControlDivisor": 200,
            "maximumFullWellElectrons": 32400,
            "readNoisePoints": [
                # Omit gainControl (defaults to 0.0) and quote readNoiseElectrons ("2.9").
                {"readNoiseElectrons": "2.9"},
                {"gainControl": "400", "readNoiseElectrons": "1.6"},
            ],
            # Omit blackLevelAdu (defaults to 0.0).
            "gainUnits": "ZWO 0.1 dB",
            "compatibilityLabel": "ASI174MM native 12-bit ADU in Mono16",
            "colorResponse": {
                # Omit red (defaults to 0.0) and quote green/blue.
                "green": "1.0",
                "blue": "0.85",
            },
        }
        horizon_without_source = {
            "schemaVersion": "horizon-obstruction-v1",
            "profileId": "site-horizon-1",
            "revision": "1",
            "installationId": "inst-1",
            "siteIdentitySha256": "a" * 64,
            "geometryIdentitySha256": "b" * 64,
            # Omit source -> defaults to Manual (0).
            "maximumInterpolationGapDegrees": "15",
            "samples": [
                # Omit azimuthDegrees -> defaults to 0.0.
                {"elevationDegrees": "12.5"},
                {"azimuthDegrees": "180"},
            ],
        }
        fixture_cfg = _make_sample_fixture_config(
            same_rig_as_installer=True,
            camera_id="virtual-sky-web-defaults",
            simulation_response=sim_response_with_web_variants,
            horizon_obstruction=horizon_without_source,
            rig_pipeline_override={
                "captureInterval": "00:00:20",
                "dayExposure": "00:00:00.250",
                "nightExposure": "00:00:00.250",
                # Omit dayGain -> defaults to 0.0; quote nightGain.
                "nightGain": "150",
                "envelope": {
                    "minExposure": "00:00:00.050",
                    "maxExposure": "00:00:30",
                    "maxGain": "400",
                    "dayDefaults": {"exposure": "00:00:00.250"},
                    "nightDefaults": {"exposure": "00:00:00.250", "gain": "150"},
                    "targetAduLevel": "0.65",
                },
            },
            control_policy_override={
                "exposureControl": "Disabled",
                "gainControl": "Disabled",
                "metering": {"xStride": "16", "saturationFraction": "0.98"},
                "solarRegimes": {"nightAltitudeThresholdDegrees": "-12"},
            },
        )
        # Verify the server wire representation carries numeric types and defaulted 0 / "Manual".
        db_path = self.make_db()
        state = _MockCameraAgentState(fixture_config=fixture_cfg, admissions_db=db_path)
        wire_rig = state.pending_revision["profile"]["rig"]
        self.assertEqual(0.0, wire_rig["pipeline"]["dayGain"])
        self.assertEqual(0.0, wire_rig["sensor"]["simulationResponse"]["readNoisePoints"][0]["gainControl"])
        self.assertEqual(2.9, wire_rig["sensor"]["simulationResponse"]["readNoisePoints"][0]["readNoiseElectrons"])
        self.assertEqual(0.0, wire_rig["sensor"]["simulationResponse"]["blackLevelAdu"])
        self.assertEqual(0.0, wire_rig["sensor"]["simulationResponse"]["colorResponse"]["red"])
        self.assertEqual("Manual", wire_rig["horizonObstruction"]["source"])
        # Align active revision's simulationResponse + horizonObstruction to test same-rig activation directly.
        state.default_revision["profile"]["rig"]["sensor"]["simulationResponse"] = (
            wire_rig["sensor"]["simulationResponse"]
        )
        state.default_revision["profile"]["rig"]["horizonObstruction"] = wire_rig["horizonObstruction"]
        state.rig_revisions[state.active_rig_revision_id]["rig"]["sensor"]["simulationResponse"] = (
            wire_rig["sensor"]["simulationResponse"]
        )
        state.rig_revisions[state.active_rig_revision_id]["rig"]["horizonObstruction"] = wire_rig["horizonObstruction"]
        state.rig_revisions[state.active_rig_revision_id]["signature"] = _equipment_signature(
            state.installer_config["module"],
            state.rig_revisions[state.active_rig_revision_id]["rig"],
        )

        port = self.start_server(state)
        result = qualification.activate_camera_fixture(
            port, state.email, state.password,
            fixture_config=fixture_cfg, admissions_db=db_path,
        )
        self.assertEqual("profile-00000002-fixture", result["revisionId"])
        self.assertFalse(result["rigReconciled"])

        # Match .NET 10 System.Text.Json AllowReadingFromString (Utf8Parser) accepted ASCII syntax.
        for ok_label, ok_value, expected_float in (
            ("plus-decimal", "+2.9", 2.9),
            ("leading-zero-decimal", "02.9", 2.9),
            ("neg-leading-zero-decimal", "-02.9", -2.9),
            ("plus-leading-zero-decimal", "+02.9", 2.9),
            ("leading-dot", ".5", 0.5),
            ("plus-leading-dot", "+.5", 0.5),
            ("neg-leading-dot", "-.5", -0.5),
            ("trailing-dot", "2.", 2.0),
            ("plus-trailing-dot", "+2.", 2.0),
            ("trailing-dot-exp", "1.e5", 100000.0),
            ("leading-dot-exp", ".5e2", 50.0),
            ("leading-zero-int", "01", 1.0),
            ("plus-leading-zero-int", "+007", 7.0),
            ("neg-leading-zero-int", "-007", -7.0),
            ("zero-decimal", "00.00", 0.0),
        ):
            with self.subTest(ok_number=ok_label):
                self.assertEqual(expected_float, qualification._require_number(ok_value, "test.number"))

        for ok_int_label, ok_int, expected_int in (
            ("plus-leading-zero", "+007", 7),
            ("neg-leading-zero", "-007", -7),
            ("leading-zero", "02", 2),
            ("plus-zero", "+0", 0),
            ("neg-zero", "-0", 0),
            ("int32-max", "2147483647", 2147483647),
            ("plus-int32-max", "+2147483647", 2147483647),
            ("int32-min", "-2147483648", -2147483648),
            ("many-leading-zeros", "0" * 5000 + "1", 1),
        ):
            with self.subTest(ok_int=ok_int_label):
                self.assertEqual(expected_int, qualification._require_int(ok_int, "test.int"))

        # Reject bools, NaN/Inf, Unicode digits, whitespace-padded/non-numeric strings, explicit null, and out-of-range ints.
        for bad_label, bad_value in (
            ("bool-true", True),
            ("bool-false", False),
            ("nan-string", "NaN"),
            ("inf-string", "Infinity"),
            ("neg-inf-string", "-Infinity"),
            ("plus-inf-string", "+Infinity"),
            ("nan-float", float("nan")),
            ("inf-float", float("inf")),
            ("overflow-string", "1e400"),
            ("overflow-int", 10**400),
            ("padded-string", " 2.9 "),
            ("newline-string", "2.9\n"),
            ("tab-string", "\t2.9"),
            ("unicode-arabic-indic-mixed", "2\u0662"),
            ("unicode-arabic-indic-only", "\u0662"),
            ("bare-dot", "."),
            ("plus-dot", "+."),
            ("neg-dot", "-."),
            ("incomplete-exp", "1e"),
            ("incomplete-signed-exp", "1e+"),
            ("empty-string", ""),
            ("bare-plus", "+"),
            ("bare-minus", "-"),
            ("alpha-string", "not-a-number"),
            ("explicit-null", None),
        ):
            with self.subTest(bad_number=bad_label):
                with self.assertRaisesRegex(QualificationError, "must be a finite number"):
                    qualification._require_number(bad_value, "test.number")

        for bad_int_label, bad_int in (
            ("bool-true", True),
            ("bool-false", False),
            ("float-whole", 16.0),
            ("float-frac", 16.5),
            ("frac-string", "16.0"),
            ("exp-string", "1e2"),
            ("padded-string", " 16 "),
            ("newline-string", "16\n"),
            ("unicode-arabic-indic-mixed", "2\u0662"),
            ("unicode-arabic-indic-only", "\u0662"),
            ("int32-overflow-str", "2147483648"),
            ("int32-underflow-str", "-2147483649"),
            ("int32-overflow-int", 2147483648),
            ("int32-underflow-int", -2147483649),
            ("empty-string", ""),
            ("bare-plus", "+"),
            ("bare-minus", "-"),
            ("explicit-null", None),
        ):
            with self.subTest(bad_int=bad_int_label):
                with self.assertRaisesRegex(QualificationError, "must be an integer"):
                    qualification._require_int(bad_int, "test.int")

        # HorizonObstructionProfile.Revision is a C# Int64 (long), so values above Int32.MaxValue remain valid there.
        long_rev_fixture = json.loads(json.dumps(fixture_cfg))
        long_rev_fixture["rig"]["horizonObstruction"]["revision"] = "+002147483648"
        expected_long_rev = qualification._extract_expected_fixture_identity(long_rev_fixture)
        self.assertEqual(2147483648, expected_long_rev["horizonObstruction"]["revision"])

        # Explicit null for non-nullable value-type fields in fixture must still be rejected.
        null_source_fixture = json.loads(json.dumps(fixture_cfg))
        null_source_fixture["rig"]["horizonObstruction"]["source"] = None
        with self.assertRaisesRegex(QualificationError, "horizonObstruction\\.source"):
            qualification._extract_expected_fixture_identity(null_source_fixture)

        null_day_gain_fixture = json.loads(json.dumps(fixture_cfg))
        null_day_gain_fixture["rig"]["pipeline"]["dayGain"] = None
        with self.assertRaisesRegex(QualificationError, "dayGain"):
            qualification._extract_expected_fixture_identity(null_day_gain_fixture)

    def test_activate_camera_fixture_distinguishes_omitted_default_strings_from_explicit_null(self):
        # 1. Fixture omits rig.profileVersion (C# default "unversioned") vs server returning "profileVersion": null -> REJECT.
        omitted_profile_version_fixture = _make_sample_fixture_config(
            same_rig_as_installer=True,
            camera_id="virtual-sky-profile-ver",
            profile_version=None,
        )
        self.assertNotIn("profileVersion", omitted_profile_version_fixture["rig"])
        null_profile_version_server = json.loads(json.dumps(omitted_profile_version_fixture))
        null_profile_version_server["rig"]["profileVersion"] = None

        db_path = self.make_db()
        state = _MockCameraAgentState(
            fixture_config=omitted_profile_version_fixture,
            server_fixture_config=null_profile_version_server,
            admissions_db=db_path,
        )
        self.assertIn("profileVersion", state.pending_revision["profile"]["rig"])
        self.assertIsNone(state.pending_revision["profile"]["rig"]["profileVersion"])
        port = self.start_server(state)
        with self.assertRaisesRegex(QualificationError, "rig policy does not match"):
            qualification.activate_camera_fixture(
                port, state.email, state.password,
                fixture_config=omitted_profile_version_fixture, admissions_db=db_path,
            )

        # 2. Fixture omits rig.profileVersion vs server returning "profileVersion": "unversioned" -> ACCEPT.
        db_ok = self.make_db()
        ok_state = _MockCameraAgentState(fixture_config=omitted_profile_version_fixture, admissions_db=db_ok)
        self.assertEqual("unversioned", ok_state.pending_revision["profile"]["rig"]["profileVersion"])
        ok_port = self.start_server(ok_state)
        ok_result = qualification.activate_camera_fixture(
            ok_port, ok_state.email, ok_state.password,
            fixture_config=omitted_profile_version_fixture, admissions_db=db_ok,
        )
        self.assertEqual("profile-00000002-fixture", ok_result["revisionId"])

        # 3. Same omission-vs-explicit-null distinction on sensorRecipeVersion, calibrationVersion, colorResponse.model.
        sim_with_omitted_model = {
            "modelVersion": "zwo-asi174mm-12bit-v1",
            "adcBitDepth": 12,
            "minimumGainControl": 0,
            "maximumGainControl": 400,
            "electronsPerAduAtZeroGain": 7.9,
            "gainControlDivisor": 200,
            "maximumFullWellElectrons": 32400,
            "readNoisePoints": [{"gainControl": 0, "readNoiseElectrons": 5.9}],
            "blackLevelAdu": 64,
            "gainUnits": "ZWO 0.1 dB",
            "compatibilityLabel": "ASI174MM native 12-bit ADU in Mono16",
            "colorResponse": {"red": 1.0, "green": 1.0, "blue": 1.0},
        }
        base = _make_sample_fixture_config(
            same_rig_as_installer=True,
            camera_id="virtual-sky-str-defaults",
            simulation_response=sim_with_omitted_model,
        )
        base["rig"]["sensor"].pop("sensorRecipeVersion", None)
        base["rig"]["optics"].pop("calibrationVersion", None)

        for field_label, mutate in (
            ("sensorRecipeVersion", lambda cfg: cfg["rig"]["sensor"].__setitem__("sensorRecipeVersion", None)),
            ("calibrationVersion", lambda cfg: cfg["rig"]["optics"].__setitem__("calibrationVersion", None)),
            (
                "colorResponse.model",
                lambda cfg: cfg["rig"]["sensor"]["simulationResponse"]["colorResponse"].__setitem__("model", None),
            ),
        ):
            with self.subTest(field=field_label):
                server_cfg = json.loads(json.dumps(base))
                mutate(server_cfg)
                expected = qualification._extract_expected_fixture_identity(base)
                wire_profile = _to_wire_profile(server_cfg, centered=True)
                self.assertTrue(qualification._equipment_differs(wire_profile, expected))

    def test_deadline_http_connection_requires_numeric_loopback_ip_and_never_calls_getaddrinfo(self):
        getaddrinfo_calls = []

        def slow_failing_getaddrinfo(*args, **kwargs):
            getaddrinfo_calls.append((args, kwargs))
            time.sleep(0.25)
            raise AssertionError("socket.getaddrinfo must not be called")

        def ok_handler(conn, _stop_event):
            with closing(conn):
                conn.settimeout(1.0)
                buf = b""
                while b"\r\n\r\n" not in buf:
                    chunk = conn.recv(1024)
                    if not chunk:
                        break
                    buf += chunk
                conn.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK")

        port = self._start_raw_tcp_server(ok_handler)
        with patch.object(socket, "getaddrinfo", side_effect=slow_failing_getaddrinfo):
            # Non-numeric hostnames, non-loopback IPs, and scoped IPv6 literals fail closed without invoking getaddrinfo.
            for bad_host in ("localhost", "example.com", "192.168.1.1", "8.8.8.8", "", "::1%0", "[::1%0]", "::1%lo", "[::1%lo]"):
                with self.subTest(bad_host=bad_host):
                    with self.assertRaisesRegex(QualificationError, "loopback IP address"):
                        qualification._parse_loopback_ip(bad_host)
                    with self.assertRaisesRegex(QualificationError, "loopback IP address"):
                        qualification._DeadlineHTTPConnection(bad_host, port, deadline=time.monotonic() + 1.0)
                    with self.assertRaisesRegex(QualificationError, "loopback IP address"):
                        qualification._OwnerOperatorClient(bad_host, port, deadline=time.monotonic() + 1.0)
                    with self.assertRaisesRegex(QualificationError, "loopback IP address"):
                        qualification.Agent(Path("/tmp"), port, "tok", Mock(), host=bad_host)
            self.assertEqual([], getaddrinfo_calls)

            # A stubbed 250 ms getaddrinfo cannot delay or break a numeric loopback connection under a 50 ms budget.
            started = time.monotonic()
            client = qualification._OwnerOperatorClient("127.0.0.1", port, deadline=started + 0.05)
            status, _, body = client.request("GET", "/fast", step="loopback-direct", retry_transient=False)
            elapsed = time.monotonic() - started
            self.assertEqual((200, b"OK"), (status, body))
            self.assertLess(elapsed, 0.05)
            self.assertEqual([], getaddrinfo_calls)

            # IPv6 loopback literals (with or without brackets) normalize cleanly without getaddrinfo.
            v6_conn = qualification._DeadlineHTTPConnection("[::1]", port, deadline=time.monotonic() + 1.0)
            self.assertEqual("::1", v6_conn.host)
            v6_client = qualification._OwnerOperatorClient("[::1]", port, deadline=time.monotonic() + 1.0)
            self.assertEqual("::1", v6_client.host)
            self.assertEqual([], getaddrinfo_calls)

    def test_named_rig_restart_strictly_bounds_stop_to_activation_deadline_and_never_starts_after_expiry(self):
        # Case 1: Real Commands(60) + 50 ms activation cap + 120 ms fake docker stop subprocess ->
        # stop times out within the 50 ms budget and container start is NEVER issued.
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            fake_bin = root / "bin"
            fake_bin.mkdir()
            log_file = root / "docker-calls.log"
            fake_docker = fake_bin / "docker"
            fake_docker.write_text(
                "#!/bin/sh\n"
                f'printf "%s\\n" "$*" >> "{log_file}"\n'
                'if [ "$1" = "container" ] && [ "$2" = "inspect" ]; then\n'
                '  printf \'[{"Id":"app","Name":"/app","Config":{"Labels":{"io.hvo.qualification.invocation":"inv"}},"State":{"Running":true,"Health":{"Status":"healthy"}}}]\'\n'
                "  exit 0\n"
                "fi\n"
                'if [ "$1" = "container" ] && [ "$2" = "stop" ]; then\n'
                "  sleep 0.12\n"
                f'  printf "stop-completed\\n" >> "{log_file}"\n'
                "  exit 0\n"
                "fi\n"
                "exit 0\n"
            )
            fake_docker.chmod(0o755)
            sock_path = root / "docker.sock"
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as srv:
                srv.bind(str(sock_path))
                runner = qualification.Commands(60)
                docker = qualification.Docker(runner, sock_path, root / "docker-cfg", "inv", root)
                docker.env["PATH"] = f"{fake_bin}:{os.environ.get('PATH', '')}"

                fixture_cfg = _make_sample_fixture_config(color=True, camera_id="virtual-sky-timeout")
                camera_path = root / "camera.json"
                camera_path.write_text(json.dumps(fixture_cfg))
                boot = root / "boot-id"
                boot.write_text("boot-1\n")
                agent = Mock(admissions=root / "journal" / "raw-ingress.db")
                agent.sample.return_value = []
                agent.ready.return_value = {"inForce": True, "resumed": False}
                args = SimpleNamespace(
                    release_dir=str(root / "release"), pre_beta_unattested=False, release_tag=BASELINE_TAG,
                    archive_profile=None, phase="campaign", camera_config=str(camera_path),
                )

                def invoke_restart_only(*_args, restart_host=None, **_kwargs):
                    self.assertIsNotNone(restart_host)
                    log_file.write_text("")
                    restart_host()

                with patch.multiple(
                    qualification,
                    OPERATOR_ACTIVATION_TIMEOUT_SECONDS=0.05,
                    verified_release=Mock(return_value=(root / "installer", root / "rel", root / "cat", {"commit": "a" * 40})),
                    free_port=Mock(return_value=12345),
                    installer=Mock(),
                    installed_agent=Mock(return_value=(agent, "silo", {"osync": "on"}, "img")),
                    installed_application=Mock(return_value="app"),
                    campaign_installation=Mock(return_value={}),
                    installed_camera_fixture=Mock(return_value={
                        "cameraFixtureSha256": "c" * 64,
                        "cameraPixelFormat": "BayerRggb16",
                    }),
                    activate_camera_fixture=Mock(side_effect=invoke_restart_only),
                    BOOT_ID=boot,
                ):
                    started = time.monotonic()
                    with self.assertRaisesRegex(QualificationError, "named-rig restart deadline elapsed"):
                        qualification.install_release(
                            args, runner, docker, root, "amd64",
                            "12345678-1234-1234-1234-123456789abc", "inv",
                        )
                    elapsed = time.monotonic() - started
                self.assertLess(elapsed, 0.5)
                calls = log_file.read_text().splitlines()
                self.assertTrue(any(line.startswith("container stop -t 0 app") for line in calls), calls)
                self.assertNotIn("stop-completed", calls)
                self.assertFalse(any(line.startswith("container start") for line in calls), calls)

        # Case 2: Even if a fake stop returns normally after deadline expiry, container start is NEVER issued.
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            fixture_cfg = _make_sample_fixture_config(color=True, camera_id="virtual-sky-post-stop-expiry")
            camera_path = root / "camera.json"
            camera_path.write_text(json.dumps(fixture_cfg))
            boot = root / "boot-id"
            boot.write_text("boot-1\n")
            docker = Mock()
            docker.owns.return_value = True
            docker.inspect.return_value = {"State": {"Running": True, "Health": {"Status": "healthy"}}}
            restart_calls = []

            def docker_run(*cmd_args, **kwargs):
                restart_calls.append((cmd_args, kwargs))
                if cmd_args[:2] == ("container", "stop"):
                    self.assertLessEqual(kwargs["seconds"], 0.05)
                    time.sleep(0.07)
                return ""

            docker.run.side_effect = docker_run
            agent = Mock(admissions=root / "journal" / "raw-ingress.db")
            agent.sample.return_value = []
            agent.ready.return_value = {"inForce": True, "resumed": False}
            args = SimpleNamespace(
                release_dir=str(root / "release"), pre_beta_unattested=False, release_tag=BASELINE_TAG,
                archive_profile=None, phase="campaign", camera_config=str(camera_path),
            )

            def invoke_restart_only(*_args, restart_host=None, **_kwargs):
                restart_calls.clear()
                restart_host()

            with patch.multiple(
                qualification,
                OPERATOR_ACTIVATION_TIMEOUT_SECONDS=0.05,
                verified_release=Mock(return_value=(root / "installer", root / "rel", root / "cat", {"commit": "a" * 40})),
                free_port=Mock(return_value=12345),
                installer=Mock(),
                installed_agent=Mock(return_value=(agent, "silo", {"osync": "on"}, "img")),
                installed_application=Mock(return_value="app"),
                campaign_installation=Mock(return_value={}),
                installed_camera_fixture=Mock(return_value={
                    "cameraFixtureSha256": "c" * 64,
                    "cameraPixelFormat": "BayerRggb16",
                }),
                activate_camera_fixture=Mock(side_effect=invoke_restart_only),
                BOOT_ID=boot,
            ):
                with self.assertRaisesRegex(QualificationError, "named-rig restart deadline elapsed"):
                    qualification.install_release(
                        args, qualification.Commands(60), docker, root, "amd64",
                        "12345678-1234-1234-1234-123456789abc", "inv",
                    )
            self.assertEqual([("container", "stop", "-t", "0", "app")], [cmd for cmd, _ in restart_calls])

    def test_fixture_20s_gate_requires_minimum_start_interval_cadence_mode(self):
        continuous_fixture = _make_sample_fixture_config(same_rig_as_installer=True, camera_id="virtual-sky-cont")
        continuous_fixture["schedule"]["setpointProfiles"][0]["cadenceMode"] = "Continuous"
        with self.assertRaisesRegex(QualificationError, "MinimumStartInterval"):
            qualification._extract_expected_fixture_identity(continuous_fixture)

        explicit_msi_fixture = _make_sample_fixture_config(same_rig_as_installer=True, camera_id="virtual-sky-msi")
        explicit_msi_fixture["schedule"]["setpointProfiles"][0]["cadenceMode"] = "MinimumStartInterval"
        expected_msi = qualification._extract_expected_fixture_identity(explicit_msi_fixture)
        self.assertEqual(
            qualification.CAPTURE_CADENCE_MODES["minimumstartinterval"],
            expected_msi["schedule"]["setpointProfiles"][0]["cadenceMode"],
        )

        omitted_cadence_fixture = _make_sample_fixture_config(same_rig_as_installer=True, camera_id="virtual-sky-omitted")
        omitted_cadence_fixture["schedule"]["setpointProfiles"][0].pop("cadenceMode", None)
        expected_omitted = qualification._extract_expected_fixture_identity(omitted_cadence_fixture)
        self.assertEqual(
            qualification.CAPTURE_CADENCE_MODES["minimumstartinterval"],
            expected_omitted["schedule"]["setpointProfiles"][0]["cadenceMode"],
        )

        # Also verify installed_camera_fixture rejects Continuous cadenceMode on a 00:00:20 profile.
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            cfg_path = root / "continuous.json"
            cfg_path.write_text(json.dumps(continuous_fixture))
            with self.assertRaisesRegex(QualificationError, "MinimumStartInterval"):
                qualification.installed_camera_fixture(cfg_path, root / "instance", Mock(), "app")

    def test_agent_api_and_restart_enforce_total_wall_clock_deadline_on_dripping_first_boot(self):
        drip_payload = b'{"inForce":true,"resumed":false}'

        def dripping_first_boot_handler(conn, stop_event):
            with closing(conn):
                conn.settimeout(1.0)
                buf = b""
                while b"\r\n\r\n" not in buf:
                    chunk = conn.recv(1024)
                    if not chunk:
                        return
                    buf += chunk
                headers = (
                    "HTTP/1.1 200 OK\r\n"
                    "Content-Type: application/json\r\n"
                    f"Content-Length: {len(drip_payload)}\r\n"
                    "Connection: close\r\n\r\n"
                ).encode("ascii")
                try:
                    conn.sendall(headers)
                    # Drip 4 bytes every 50 ms (~400 ms total > 120 ms deadline).
                    for idx in range(0, len(drip_payload), 4):
                        if stop_event.wait(0.05):
                            return
                        conn.sendall(drip_payload[idx:idx + 4])
                except OSError:
                    return

        port = self._start_raw_tcp_server(dripping_first_boot_handler)

        # Case 1: Direct Agent.ready(deadline=...) against dripping /first-boot fails promptly at ~120 ms.
        with tempfile.TemporaryDirectory() as parent:
            raw = Path(parent)
            (raw / ".silo").mkdir(parents=True)
            (raw / ".silo" / "catalog-index.db").touch()
            agent = qualification.Agent(raw, port, "tok", Mock())
            started = time.monotonic()
            with self.assertRaises(TimeoutError):
                agent.ready(deadline=started + 0.12)
            elapsed = time.monotonic() - started
            self.assertGreaterEqual(elapsed, 0.08)
            self.assertLess(elapsed, 0.25)

        # Case 2: restart_installed_agent inside install_release with a real Agent and 120 ms remaining budget
        # aborts promptly near 120 ms instead of waiting >300 ms for the dripped /first-boot body.
        with tempfile.TemporaryDirectory() as parent:
            root = Path(parent)
            raw = root / "raw"
            (raw / ".silo").mkdir(parents=True)
            (raw / ".silo" / "catalog-index.db").touch()
            fixture_cfg = _make_sample_fixture_config(color=True, camera_id="virtual-sky-drip-ready")
            camera_path = root / "camera.json"
            camera_path.write_text(json.dumps(fixture_cfg))
            boot = root / "boot-id"
            boot.write_text("boot-1\n")

            real_agent = qualification.Agent(raw, port, "tok", Mock())

            docker = Mock()
            docker.owns.return_value = True
            docker.inspect.return_value = {"State": {"Running": True, "Health": {"Status": "healthy"}}}
            docker.run.return_value = ""
            args = SimpleNamespace(
                release_dir=str(root / "release"), pre_beta_unattested=False, release_tag=BASELINE_TAG,
                archive_profile=None, phase="campaign", camera_config=str(camera_path),
            )

            # Use real_agent for restart_installed_agent while bypassing the initial pre-activation ready probe.
            original_ready = real_agent.ready
            initial_ready_done = {"done": False}

            def staged_ready(*, deadline=None):
                if not initial_ready_done["done"]:
                    initial_ready_done["done"] = True
                    return {"inForce": True, "resumed": False}
                return original_ready(deadline=deadline)

            real_agent.ready = staged_ready
            elapsed_holder = {}

            def invoke_restart_only(*_args, restart_host=None, **_kwargs):
                started = time.monotonic()
                try:
                    restart_host()
                finally:
                    elapsed_holder["elapsed"] = time.monotonic() - started

            with patch.multiple(
                qualification,
                OPERATOR_ACTIVATION_TIMEOUT_SECONDS=0.12,
                verified_release=Mock(return_value=(root / "installer", root / "rel", root / "cat", {"commit": "a" * 40})),
                free_port=Mock(return_value=port),
                installer=Mock(),
                installed_agent=Mock(return_value=(real_agent, "silo", {"osync": "on"}, "img")),
                installed_application=Mock(return_value="app"),
                campaign_installation=Mock(return_value={}),
                installed_camera_fixture=Mock(return_value={
                    "cameraFixtureSha256": "c" * 64,
                    "cameraPixelFormat": "BayerRggb16",
                }),
                activate_camera_fixture=Mock(side_effect=invoke_restart_only),
                BOOT_ID=boot,
            ):
                with self.assertRaisesRegex(
                    QualificationError,
                    r"installed CameraAgent (did not become ready after named-rig restart|named-rig restart deadline elapsed)",
                ):
                    qualification.install_release(
                        args, qualification.Commands(60), docker, root, "amd64",
                        "12345678-1234-1234-1234-123456789abc", "inv",
                    )
            self.assertIn("elapsed", elapsed_holder)
            self.assertGreaterEqual(elapsed_holder["elapsed"], 0.08)
            self.assertLess(elapsed_holder["elapsed"], 0.25)

        # Case 3: Normal fast /first-boot + /health responses succeed through Agent.api / _DeadlineHTTPConnection.
        def fast_ready_handler(conn, _stop_event):
            with closing(conn):
                conn.settimeout(1.0)
                buf = b""
                while b"\r\n\r\n" not in buf:
                    chunk = conn.recv(1024)
                    if not chunk:
                        return
                    buf += chunk
                request_line = buf.split(b"\r\n", 1)[0].decode("ascii", "replace")
                if "/first-boot" in request_line:
                    body = b'{"inForce":true,"resumed":false,"version":3}'
                    conn.sendall(
                        b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"
                        + f"{len(body):x}\r\n".encode("ascii") + body + b"\r\n0\r\n\r\n"
                    )
                else:
                    body = b'{"checks":[{"name":"silo-storage","status":"Healthy"}]}'
                    conn.sendall(
                        b"HTTP/1.1 200 OK\r\nContent-Length: "
                        + str(len(body)).encode("ascii")
                        + b"\r\nConnection: close\r\n\r\n"
                        + body
                    )

        ok_port = self._start_raw_tcp_server(fast_ready_handler)
        with tempfile.TemporaryDirectory() as parent:
            raw = Path(parent)
            (raw / ".silo").mkdir(parents=True)
            (raw / ".silo" / "catalog-index.db").touch()
            agent = qualification.Agent(raw, ok_port, "tok", Mock())
            result = agent.ready(deadline=time.monotonic() + 2.0)
            self.assertEqual({"inForce": True, "resumed": False, "version": 3}, result)


if __name__ == "__main__":
    unittest.main()
