"""Exercise the Wave 4 verifier with private, temporary evidence bundles."""

from contextlib import nullcontext, redirect_stdout
from copy import deepcopy
import hashlib
from io import StringIO
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
from uuid import UUID


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts" / "lib"))
import wave4_silo_evidence_verifier as verifier

try:
    import jsonschema
except ModuleNotFoundError as error:
    if error.name != "jsonschema":
        raise
    jsonschema = None


CLI = ROOT / "scripts" / "verify:wave4-silo-evidence"
EXAMPLE = json.loads(verifier.DEFAULT_MANIFEST.read_text(encoding="utf-8"))
SCHEMA = json.loads(verifier.DEFAULT_SCHEMA.read_text(encoding="utf-8"))
RECEIPT = "evidence/receipt.txt"
RECEIPT_BYTES = b"Temporary Wave 4 test evidence\n"
TRACKS = ("populated", "powerLoss", "canary")
OMIT = object()


def populated_results():
    budgets = {
        "admissionMisses": 0,
        "publicationP95Seconds": 5,
        "publicationP99Seconds": 9.5,
        "spoolBacklogP99": 2,
        "spoolBoundSeconds": 7200,
        "spoolDrainBudgetFraction": 0.8,
        "startupSeconds": 60,
        "archiveReceiptP99Seconds": 295,
        "archiveCatchUpSeconds": 300,
        "archiveBacklogRemaining": 0,
        "sealedBackupIntervalSeconds": 86400,
        "catalogRtoSeconds": 1600,
        "primaryArchiveRtoSeconds": 1700,
        "primaryLocalRtoSeconds": 1500,
        "replacementSeconds": 10,
        "drainSeconds": 112,
        "switchoverReadySeconds": 120,
        "resumeSeconds": 15,
        "switchoverSeconds": 280,
        "attendedSwitchoverSeconds": 1750,
        "restoreHourMbps": 655,
        "restoreDayMbps": 660,
        "restoreWeekMbps": 680,
        "restoreToTcpFraction": 0.7,
        "reclaimedFractionWithin600Seconds": 0.95,
        "reclaimPendingBudgetFraction": 1,
        "headroomReserveBytes": 4096,
    }
    platform = {
        "filesystem": "ext4",
        "osync": "on",
        "fixtureDays": 7,
        "cadenceSeconds": 20,
        "capturesPerCamera": {"monoLocal": 30240, "bayerLocal": 30240, "monoArchive": 30500, "bayerArchive": 30500},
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
        "budgets": budgets,
    }
    amd64 = {"siloManifestDigest": "sha256:6f48a60830eb101e19f955124914554d73c4a4721396d3d13d61634e1396eadf",
             **deepcopy(platform)}
    arm64 = {"siloManifestDigest": "sha256:dad2a4bc279f9095d9835398dda266abd4f2f7486d0cb66a071951f1e4a6791d",
             "nvme": True, **deepcopy(platform)}
    return {
        "ownerTargetAuthorizationRef": "test target approval",
        "adoptionDecisionRef": "test adoption decision",
        "publicationPowerLossEvidence": RECEIPT,
        "evidence": [RECEIPT],
        "platforms": {"linux/amd64": amd64, "linux/arm64": arm64},
    }


def power_loss_results():
    windows = {}
    for minute, name in enumerate(("admission", "staging", "object-write", "group-commit"), 1):
        windows[name] = {
            "verdict": "pass",
            "cutUtc": f"2026-12-01t01:{minute:02}:00.123456789z",
            "checkpointUtc": f"2026-12-01T01:{minute - 1:02}:58.123456789Z",
            "physicalCutWitnessed": True,
            "bootIdBefore": str(UUID(int=0xabcd + minute - 1)),
            "bootIdAfter": str(UUID(int=0xabcd + minute)),
            "witnessedAdmissions": 2,
            "verifiedAdmissions": 2,
            "witnessedPublications": 1,
            "verifiedPublications": 1,
            "verifiedBytes": 4096,
            "interruptedGroups": 2,
            "visibleCompleteGroups": 1,
            "hiddenGroups": 1,
            "partialGroupsExposed": 0,
            "sha256Mismatches": 0,
            "silentDataCorruption": 0,
            "silentCatalogCorruption": 0,
            "verificationSeconds": 9.5,
            "verificationMbps": 1,
            "elapsedFromCutSeconds": 10.000000001,
        }
    return {
        "ownerAuthorizationRef": "test device approval",
        "deviceId": "test device",
        "cutMethod": "pdu-relay-cut",
        "cutMethodDetail": "test cut detail",
        "physicalOperator": "test operator",
        "authorizedFromUtc": "2026-12-01T01:00:00Z",
        "authorizedUntilUtc": "2026-12-01T01:05:00Z",
        "disposableNonProduction": True,
        "filesystem": "ext4",
        "nvme": True,
        "osync": "on",
        "evidence": [RECEIPT],
        "recoveryLimitSeconds": 90,
        "faultWindows": windows,
    }


def canary_results():
    def observed(first_stage):
        return {
            "stages": [
                first_stage, "stop-obsolete", "reboot-and-check", "install-held", "fault-before-resume",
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
            "interruptionSeconds": 15,
            "interruptionLimitSeconds": 20,
            "minimumFreeBytes": 4096,
            "freeBytesFloor": 4096,
            "observationSeconds": 30,
            "observationMinimumSeconds": 30,
            "archiveState": "disabled",
        }

    return {
        "labAuthorizationRef": "test lab approval",
        "siteAuthorizationRef": "test site approval",
        "siteSignOffRef": "test sign-off",
        "operator": "test operator",
        "activeOwner": "test owner",
        "qualificationEvidence": {"populated": RECEIPT, "powerLoss": RECEIPT},
        "retentionStartUtc": "2026-12-01T01:04:00Z",
        "evidence": [RECEIPT],
        "rehearsal": observed("identify-disposable"),
        "site": observed("identify-site"),
    }


RESULTS = {"populated": populated_results, "powerLoss": power_loss_results, "canary": canary_results}


def evidence(tracks, verdict="pass", execution_mode="live"):
    bundle = deepcopy(EXAMPLE)
    bundle.update(
        executionMode=execution_mode,
        verdict=verdict,
        recordedAt="2026-12-01T01:04:10.123456790Z",
        tracks={
            name: ({"verdict": track_verdict, "results": RESULTS[name]()} if track_verdict == "pass"
                   else {"verdict": track_verdict, "note": "Test observations pending or failed."})
            for name, track_verdict in tracks.items()
        },
        artifacts=[{"path": RECEIPT, "sha256": hashlib.sha256(RECEIPT_BYTES).hexdigest()}],
    )
    if "pass" in tracks.values():
        bundle["release"].update(
            sourceCommit="1" * 40,
            cameraAgentImageDigest="sha256:" + "2" * 64,
            checksumsSha256="3" * 64,
            checksumsVerified=True,
            provenanceVerified=True,
            ownerReleaseCutRef="test release approval",
            verificationEvidence=RECEIPT,
        )
    return bundle


class VerifierTests(unittest.TestCase):
    def setUp(self):
        self.temp = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.root = self.temp / "bundle"
        self.root.mkdir(mode=0o700)
        self.manifest = self.root / "manifest.json"
        self.receipt = self.root / RECEIPT
        self.receipt.parent.mkdir(mode=0o700)
        self.receipt.write_bytes(RECEIPT_BYTES)
        self.receipt.chmod(0o600)

    def save(self, bundle):
        self.manifest.write_text(json.dumps(bundle), encoding="utf-8")
        self.manifest.chmod(0o600)

    @staticmethod
    def backends():
        yield "stdlib", patch.dict(sys.modules, {"jsonschema": None})
        if jsonschema is not None:
            yield "jsonschema", nullcontext()

    def assert_valid(self, verdict, *, manifest=None, schema=verifier.DEFAULT_SCHEMA, mode="live", artifacts=1):
        for backend, context in self.backends():
            with self.subTest(backend=backend), context:
                result = verifier.verify_bundle(manifest or self.manifest, schema)
                self.assertEqual(result, verifier.VerificationResult(mode, verdict, backend, artifacts))

    def assert_invalid(self, message, *, manifest=None, schema=verifier.DEFAULT_SCHEMA, error=verifier.BundleError):
        for backend, context in self.backends():
            with self.subTest(backend=backend), context, self.assertRaisesRegex(error, message):
                verifier.verify_bundle(manifest or self.manifest, schema)

    def assert_cli_error(self, code, message, *args):
        with redirect_stdout(StringIO()) as output:
            status = verifier.main(["--json", *map(str, args)])
        self.assertEqual(status, code, output.getvalue())
        result = json.loads(output.getvalue())
        self.assertFalse(result["valid"])
        self.assertRegex(result["error"], message)

    def assert_mutations(self, bundle, mutations, prefix=()):
        for suffix, value, message in mutations:
            path = (*prefix, *suffix)
            with self.subTest(field=path, value=value):
                mutated = deepcopy(bundle)
                parent = mutated
                for part in path[:-1]:
                    parent = parent[part]
                if value is OMIT:
                    del parent[path[-1]]
                else:
                    parent[path[-1]] = value
                self.save(mutated)
                self.assert_invalid(message)

    def test_committed_example_passes_verification(self):
        self.assert_valid("blocked", manifest=verifier.DEFAULT_MANIFEST, mode="synthetic-example", artifacts=0)

    def test_pass_each_track_alone_and_together(self):
        for tracks in [(track,) for track in TRACKS] + [TRACKS]:
            with self.subTest(tracks=tracks):
                self.save(evidence(dict.fromkeys(tracks, "pass")))
                self.assert_valid("pass")

    def test_blocked_and_failed_tracks(self):
        for track in TRACKS:
            for verdict in ("blocked", "fail"):
                for mode in ("live", "synthetic-example"):
                    with self.subTest(track=track, verdict=verdict, mode=mode):
                        bundle = evidence({track: verdict}, verdict, mode)
                        bundle["tracks"][track]["results"] = {"evidence": [RECEIPT]}
                        self.save(bundle)
                        self.assert_valid(verdict, mode=mode)

    def test_run_verdict_matches_all_declared_tracks(self):
        for tracks, verdict in (
            ({"populated": "pass"}, "pass"),
            ({"populated": "pass", "powerLoss": "blocked"}, "blocked"),
            ({"populated": "pass", "powerLoss": "fail", "canary": "blocked"}, "fail"),
            (dict.fromkeys(TRACKS, "blocked"), "blocked"),
        ):
            with self.subTest(tracks=tracks):
                bundle = evidence(tracks, verdict)
                self.save(bundle)
                self.assert_valid(verdict)
                for wrong in {"pass", "fail", "blocked"} - {verdict}:
                    self.assert_mutations(bundle, [(("verdict",), wrong, "verdict")])

    def test_synthetic_example_cannot_have_a_passing_track(self):
        bundle = evidence({"populated": "pass", "powerLoss": "blocked"}, "blocked", "synthetic-example")
        self.save(bundle)
        self.assert_invalid("populated|synthetic-example")
        self.save(evidence({"powerLoss": "pass"}, "pass", "synthetic-example"))
        self.assert_invalid("powerLoss|synthetic-example")

    def test_synthetic_example_cannot_pass_with_a_custom_schema(self):
        schema = deepcopy(SCHEMA)
        schema["allOf"] = [rule for rule in schema["allOf"] if "executionMode" not in rule["if"]["properties"]]
        schema_path = self.temp / "custom.json"
        schema_path.write_text(json.dumps(schema), encoding="utf-8")
        self.save(evidence({"powerLoss": "pass"}, execution_mode="synthetic-example"))

        for backend, context in self.backends():
            with self.subTest(backend=backend), context:
                self.assert_cli_error(1, "synthetic-example cannot pass", "--manifest", self.manifest,
                                      "--schema", schema_path)

    def test_track_needs_results_or_a_nonblank_note(self):
        bundle = evidence({"populated": "blocked"}, "blocked")
        self.assert_mutations(bundle, [
            (("note",), OMIT, "anyOf|valid under any"),
            (("note",), "   ", "note"),
            (("note",), "test\ntext", "note"),
            (("results",), {}, "results"),
        ], ("tracks", "populated"))

    def test_verified_release_required_for_pass_in_blocked_or_failed_run(self):
        for verdict in ("blocked", "fail"):
            bundle = evidence({"populated": "pass", "powerLoss": verdict}, verdict)
            self.assert_mutations(bundle, [
                (("verificationEvidence",), OMIT, "verificationEvidence"),
                (("provenanceVerified",), False, "provenanceVerified"),
                (("checksumsVerified",), 1, "checksumsVerified"),
                (("sourceCommit",), "a" * 39, "sourceCommit"),
                (("tag",), "v0.10.0-rc.2", "release.tag"),
            ], ("release",))

    def test_live_release_series_and_historical_baseline_across_both_backends(self):
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        for tag in ("v0.10.0-beta.1", "v0.10.0-beta.3", "v0.10.0-beta.4", "v0.10.0-beta.42"):
            with self.subTest(tag=tag):
                bundle["release"]["tag"] = tag
                self.save(bundle)
                self.assert_valid("pass")
        self.assert_mutations(bundle, [
            (("tag",), tag, "release.tag") for tag in (
                "v0.10.0-beta.0", "v0.10.0-beta.04", "v0.10.0-beta.4\n", "v0.10.0", "v0.11.0-beta.4",
            )
        ], ("release",))

    def test_populated_platforms_and_budget_bounds(self):
        bundle = evidence({"populated": "pass"})
        platforms = ("tracks", "populated", "results", "platforms")
        self.assert_mutations(bundle, [
            (("linux/arm64",), OMIT, "linux/arm64"),
            (("linux/arm64", "nvme"), False, "nvme"),
            (("linux/arm64", "siloManifestDigest"), "sha256:" + "4" * 64, "siloManifestDigest"),
            (("linux/amd64", "capturesPerCamera", "monoLocal"), 30239, "monoLocal"),
            (("linux/amd64", "capturesPerCamera", "extra"), 30300, "capturesPerCamera|not one of"),
            (("linux/amd64", "budgets", "publicationP99Seconds"), 4, "publication p95 exceeds p99"),
            (("linux/amd64", "budgets", "publicationP95Seconds"), 5.01, "publicationP95Seconds"),
            (("linux/amd64", "budgets", "restoreWeekMbps"), 654, "restoreWeekMbps"),
            (("linux/amd64", "budgets", "admissionMisses"), False, "admissionMisses"),
        ], platforms)

    def test_integral_json_numbers_are_integers_but_booleans_are_not(self):
        bundle = evidence({"populated": "pass"})
        counts = bundle["tracks"]["populated"]["results"]["platforms"]["linux/amd64"]["capturesPerCamera"]
        counts["monoLocal"] = 30240.0
        self.save(bundle)
        self.assert_valid("pass")
        self.assert_mutations(bundle, [
            (("monoLocal",), 30240.5, "monoLocal"),
            (("monoLocal",), True, "monoLocal"),
        ], ("tracks", "populated", "results", "platforms", "linux/amd64", "capturesPerCamera"))

    def test_numeric_budget_fields_reject_booleans(self):
        bundle = evidence({"populated": "pass"})
        self.assert_mutations(bundle, [
            ((field,), value, f"{field}.*{kind}")
            for field, kind in (("publicationP95Seconds", "number"), ("spoolBacklogP99", "integer"))
            for value in (True, False)
        ], ("tracks", "populated", "results", "platforms", "linux/amd64", "budgets"))

    def test_decimal_precision_cannot_hide_budget_or_recovery_violations(self):
        populated = evidence({"populated": "pass"})
        source = json.dumps(populated).replace('"publicationP95Seconds": 5,',
                                               '"publicationP95Seconds": 5.000000000000000000001,', 1)
        self.manifest.write_text(source, encoding="utf-8")
        self.manifest.chmod(0o600)
        self.assert_invalid("publicationP95Seconds")

        power_loss = evidence({"powerLoss": "pass"})
        source = json.dumps(power_loss).replace('"elapsedFromCutSeconds": 10.000000001}',
                                                '"elapsedFromCutSeconds": 10.000000001000000000001}')
        self.manifest.write_text(source, encoding="utf-8")
        self.assert_invalid("recordedAt precedes")

    def test_power_loss_boot_identity(self):
        bundle = evidence({"powerLoss": "pass"})
        prefix = ("tracks", "powerLoss", "results", "faultWindows")
        windows = bundle["tracks"]["powerLoss"]["results"]["faultWindows"]
        self.assert_mutations(bundle, [
            (("admission", "bootIdAfter"), windows["admission"]["bootIdBefore"], "must differ"),
            (("admission", "bootIdBefore"), windows["admission"]["bootIdBefore"].upper(), "bootIdBefore"),
            (("admission", "bootIdAfter"), "not-a-uuid", "bootIdAfter"),
            (("staging", "bootIdBefore"), windows["admission"]["bootIdBefore"], "retired boot ID"),
            (("object-write", "bootIdAfter"), windows["admission"]["bootIdAfter"], "previously observed boot ID"),
        ], prefix)

    def test_power_loss_accepts_a_new_pre_cut_boot_and_sorts_windows_by_cut_time(self):
        bundle = evidence({"powerLoss": "pass"})
        results = bundle["tracks"]["powerLoss"]["results"]
        windows = results["faultWindows"]
        windows["staging"]["bootIdBefore"] = str(UUID(int=0xabcdef))
        results["faultWindows"] = dict(reversed(list(windows.items())))
        self.save(bundle)
        self.assert_valid("pass")

    def test_power_loss_checks_chronology_at_nanosecond_precision(self):
        bundle = evidence({"powerLoss": "pass"})
        prefix = ("tracks", "powerLoss", "results")
        self.assert_mutations(bundle, [
            (("authorizedUntilUtc",), "2026-12-01T01:00:00Z", "authorization interval"),
            (("authorizedFromUtc",), "2026-12-01T01:01:00.123456790Z", "outside the authorized UTC interval"),
            (("faultWindows", "admission", "checkpointUtc"), "2026-12-01T01:01:00.123456790Z", "checkpoint is after"),
            (("faultWindows", "admission", "checkpointUtc"), "2026-12-01T01:00:58.123456788Z", "more than 2 seconds"),
            (("faultWindows", "admission", "elapsedFromCutSeconds"), 60.000000001, "precedes the previous window"),
        ], prefix)
        self.assert_mutations(bundle, [
            (("recordedAt",), "2026-12-01T01:04:10.123456789Z", "recordedAt precedes"),
        ])

    def test_power_loss_counts_and_recovery_limits(self):
        bundle = evidence({"powerLoss": "pass"})
        self.assert_mutations(bundle, [
            (("verifiedAdmissions",), 1, "missing witness confirmations"),
            (("verifiedPublications",), 2, "missing witness confirmations"),
            (("hiddenGroups",), 0, "not reconciled"),
            (("verificationSeconds",), 12, "outside the approved limit"),
            (("elapsedFromCutSeconds",), 91, "outside the approved limit"),
            (("physicalCutWitnessed",), False, "physicalCutWitnessed"),
            (("sha256Mismatches",), 1, "sha256Mismatches"),
        ], ("tracks", "powerLoss", "results", "faultWindows", "group-commit"))

    def test_elapsed_from_cut_seconds_rejects_zero(self):
        bundle = evidence({"powerLoss": "pass"})
        window = ("tracks", "powerLoss", "results", "faultWindows", "group-commit")
        self.assert_mutations(bundle, [(("elapsedFromCutSeconds",), 0, "elapsedFromCutSeconds")], window)

    def test_power_loss_cut_method_detail_required_for_all_verdicts(self):
        for verdict in ("pass", "blocked", "fail"):
            with self.subTest(verdict=verdict):
                bundle = evidence({"powerLoss": verdict}, verdict)
                results = bundle["tracks"]["powerLoss"].setdefault("results", {})
                results.update(cutMethod="pdu-relay-cut", cutMethodDetail="test cut detail")
                self.save(bundle)
                self.assert_valid(verdict)
                self.assert_mutations(bundle, [
                    (("cutMethodDetail",), OMIT, "cutMethodDetail"),
                    (("cutMethodDetail",), "   ", "cutMethodDetail"),
                    (("cutMethod",), "software-reboot", "cutMethod"),
                ], ("tracks", "powerLoss", "results"))

    def test_canary_authorizations_and_signoff_must_be_distinct(self):
        bundle = evidence({"canary": "pass"})
        self.assert_mutations(bundle, [
            (("siteAuthorizationRef",), " test lab approval ", "must be distinct"),
            (("siteSignOffRef",), "test site approval", "must be distinct"),
        ], ("tracks", "canary", "results"))

    def test_passing_canary_requires_co_present_tracks_to_pass(self):
        for prerequisite in ("populated", "powerLoss"):
            for verdict in ("blocked", "fail"):
                with self.subTest(prerequisite=prerequisite, verdict=verdict):
                    self.save(evidence({"canary": "pass", prerequisite: verdict}, verdict))
                    self.assert_invalid(prerequisite)

    def test_canary_stages_and_approved_limits(self):
        bundle = evidence({"canary": "pass"})
        stages = bundle["tracks"]["canary"]["results"]["site"]["stages"]
        self.assert_mutations(bundle, [
            (("site", "stages", 0), "identify-disposable", "stages"),
            (("rehearsal", "stages", 1), "install-held", "stages"),
            (("site", "stages"), stages + ["extra"], "stages"),
            (("site", "stages"), stages[:-1], "stages"),
            (("rehearsal", "interruptionSeconds"), 21, "rehearsal: interruption exceeds"),
            (("site", "minimumFreeBytes"), 4095, "site: free bytes below"),
            (("site", "observationSeconds"), 29, "site: observation below"),
            (("site", "peakWriters"), True, "peakWriters"),
        ], ("tracks", "canary", "results"))

    def test_utc_timestamp_syntax_and_calendar_dates(self):
        bundle = evidence({"powerLoss": "blocked"}, "blocked")
        for stamp in ("2024-02-29t00:00:00z", "2026-12-31T23:59:59.0Z", "2026-12-31T23:59:59.123456789Z"):
            with self.subTest(stamp=stamp):
                bundle["recordedAt"] = stamp
                self.save(bundle)
                self.assert_valid("blocked")
        self.assert_mutations(bundle, [
            (("recordedAt",), stamp, "recordedAt")
            for stamp in (
                "2026-02-29T00:00:00Z", "0000-01-01T00:00:00Z", "2026-12-31T24:00:00Z",
                "2026-12-31T23:60:00Z", "2026-12-31T23:59:60Z", "2026-12-31T23:59:59.1234567890Z",
                "2026-12-31T23:59:59.Z", "2026-12-31T23:59:59+00:00", "2026-12-31T23:59:59+01:00",
                "2026-12-31T23:59:59Z\n", "2026-12-31 23:59:59Z",
            )
        ])
        self.assert_mutations(evidence({"canary": "pass"}), [
            (("retentionStartUtc",), "2026-02-30T00:00:00Z", "retentionStartUtc"),
        ], ("tracks", "canary", "results"))
        self.assert_mutations(evidence({"powerLoss": "pass"}), [
            (("cutUtc",), "2026-12-01T01:01:00+01:00", "cutUtc"),
        ], ("tracks", "powerLoss", "results", "faultWindows", "admission"))

    def test_strict_json_rejects_duplicate_keys_nonfinite_numbers_and_invalid_utf8(self):
        bundle = evidence({"powerLoss": "blocked"}, "blocked")
        bundle["tracks"]["powerLoss"]["results"] = {"observed": "placeholder"}
        source = json.dumps(bundle)
        for token in ("NaN", "Infinity", "-Infinity", "1e400", "-1e400"):
            with self.subTest(token=token):
                self.manifest.write_text(source.replace('"placeholder"', token), encoding="utf-8")
                self.assert_invalid("invalid JSON constant|non-finite JSON number")
        self.manifest.write_text(source.replace('"observed":', '"observed": 1, "observed":'), encoding="utf-8")
        self.assert_invalid("duplicate JSON key 'observed'")
        self.manifest.write_bytes(source.encode("utf-8") + b"\xff")
        self.assert_invalid("utf-8")

    def test_artifact_paths_must_be_canonical_relative_names(self):
        bundle = evidence({"powerLoss": "blocked"}, "blocked")
        self.assert_mutations(bundle, [
            (("artifacts", 0, "path"), path, "path")
            for path in (
                "../receipt.txt", "/etc/receipt.txt", "./evidence/receipt.txt", "evidence//receipt.txt",
                "evidence/../receipt.txt", "evidence/.receipt.txt", r"evidence\receipt.txt",
                "evidence/receipt.txt\n", "evidence/" + "a" * 512,
            )
        ])

    def test_duplicate_and_reserved_artifact_paths(self):
        bundle = evidence({"canary": "blocked"}, "blocked")
        items = bundle["artifacts"]
        self.assert_mutations(bundle, [
            (("artifacts",), items * 2, "unique|non-unique"),
            (("artifacts",), items + [{"path": RECEIPT, "sha256": "4" * 64}], "duplicate or reserved"),
            (("artifacts", 0, "path"), self.manifest.name, "duplicate or reserved"),
            (("artifacts", 0, "sha256"), "F" * 64, "sha256"),
        ])

    def test_all_evidence_references_must_be_listed(self):
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        self.assert_mutations(bundle, [
            (("release", "verificationEvidence"), "unlisted.txt", "unlisted evidence references"),
            (("tracks", "populated", "results", "publicationPowerLossEvidence"), "unlisted.txt", "unlisted evidence references"),
            (("tracks", "powerLoss", "results", "evidence"), ["unlisted.txt"], "unlisted evidence references"),
            (("tracks", "canary", "results", "qualificationEvidence", "populated"), "unlisted.txt", "unlisted evidence references"),
        ])
        bundle = evidence({"powerLoss": "fail"}, "fail")
        bundle["tracks"]["powerLoss"]["results"] = {"evidence": ["unlisted.txt"]}
        self.save(bundle)
        self.assert_invalid("unlisted evidence references")

    def test_unlisted_missing_and_digest_mismatch(self):
        self.save(evidence({"populated": "pass"}))
        extra = self.receipt.parent / ".unlisted"
        extra.touch(mode=0o600)
        self.assert_invalid(r"unlisted file.*\.unlisted")
        extra.unlink()
        self.receipt.write_bytes(b"changed")
        self.assert_invalid("SHA-256 mismatch")
        self.receipt.unlink()
        self.assert_invalid("missing files")

    def test_manifest_rejects_symlink_path_and_hardlink(self):
        self.save(evidence({"canary": "pass"}))
        alias = self.temp / "bundle-alias"
        alias.symlink_to(self.root, target_is_directory=True)
        self.assert_invalid("canonical path without links", manifest=alias / self.manifest.name)
        manifest_link = self.temp / "manifest-link.json"
        manifest_link.symlink_to(self.manifest)
        self.assert_invalid("canonical path without links", manifest=manifest_link)
        os.link(self.manifest, self.temp / "manifest-hardlink.json")
        self.assert_invalid("regular file without links")

    def test_bundle_under_search_only_parent(self):
        self.save(evidence({"canary": "pass"}))
        search = getattr(os, "O_PATH", getattr(os, "O_SEARCH", os.O_RDONLY))
        directory = os.O_DIRECTORY | os.O_NOFOLLOW
        if search != os.O_RDONLY:
            self.temp.chmod(0o111)
        try:
            with patch.object(os, "open", wraps=os.open) as opened:
                with verifier._open_bundle_root(self.root) as root_fd:
                    self.assertIn(self.manifest.name, os.listdir(root_fd))
            self.assertEqual(
                [entry.args[:2] for entry in opened.call_args_list],
                [(part, directory | search) for part in self.root.parts[:-1]]
                + [(self.root.name, directory | os.O_RDONLY)],
            )
            self.assert_valid("pass")
        finally:
            self.temp.chmod(0o700)

    def test_descriptor_walk_rejects_symlink_ancestors_and_root(self):
        parent_alias = self.temp / "parent-alias"
        parent_alias.symlink_to(self.temp, target_is_directory=True)
        root_alias = self.temp / "root-alias"
        root_alias.symlink_to(self.root, target_is_directory=True)
        for root in (parent_alias / self.root.name, root_alias):
            with self.subTest(root=root), self.assertRaises(OSError):
                self.enterContext(verifier._open_bundle_root(root))

    def test_evidence_rejects_linked_files_and_directories(self):
        self.save(evidence({"canary": "pass"}))
        outside = self.temp / "outside"
        outside.write_bytes(RECEIPT_BYTES)
        outside.chmod(0o600)
        self.receipt.unlink()
        self.receipt.symlink_to(outside)
        self.assert_invalid("symbolic link.*receipt.txt")
        self.receipt.unlink()
        os.link(outside, self.receipt)
        self.assert_invalid("regular file without links")
        self.receipt.unlink()
        self.receipt.write_bytes(RECEIPT_BYTES)
        self.receipt.chmod(0o600)
        (self.root / "alias-dir").symlink_to(self.receipt.parent, target_is_directory=True)
        self.assert_invalid("symbolic link.*alias-dir")

    def test_nonregular_artifact_is_rejected_before_reading(self):
        self.save(evidence({"canary": "pass"}))
        self.receipt.unlink()
        os.mkfifo(self.receipt, 0o600)
        self.assert_invalid("regular file without links")

    def test_live_inventory_requires_owner_only_modes(self):
        self.save(evidence({"canary": "pass"}))
        for path, mode in ((self.root, 0o750), (self.manifest, 0o640),
                           (self.receipt.parent, 0o701), (self.receipt, 0o604)):
            with self.subTest(path=path, mode=mode):
                original = path.stat().st_mode & 0o777
                path.chmod(mode)
                try:
                    self.assert_invalid("owner-only permissions")
                finally:
                    path.chmod(original)
        self.receipt.chmod(0o400)
        self.assert_valid("pass")

    def test_synthetic_bundle_can_be_group_readable(self):
        self.save(evidence({"canary": "blocked"}, "blocked", "synthetic-example"))
        self.root.chmod(0o755)
        self.manifest.chmod(0o644)
        self.receipt.parent.chmod(0o755)
        self.receipt.chmod(0o644)
        self.assert_valid("blocked", mode="synthetic-example")

    def test_file_changed_while_its_digest_is_calculated(self):
        self.save(evidence({"canary": "pass"}))
        file_digest = hashlib.file_digest

        def change_after_hash(source, algorithm):
            digest = file_digest(source, algorithm)
            self.receipt.write_bytes(b"changed while hashing")
            return digest

        for backend, context in self.backends():
            self.receipt.write_bytes(RECEIPT_BYTES)
            with self.subTest(backend=backend), context, patch.object(hashlib, "file_digest", change_after_hash):
                with self.assertRaisesRegex(verifier.BundleError, "changed during verification"):
                    verifier.verify_bundle(self.manifest)

    def test_directory_inventory_must_stay_quiescent_while_hashing(self):
        self.save(evidence({"canary": "pass"}))
        extra = self.receipt.with_name("late.txt")
        file_digest = hashlib.file_digest

        def add_file_after_hash(source, algorithm):
            digest = file_digest(source, algorithm)
            extra.touch(mode=0o600)
            return digest

        for backend, context in self.backends():
            extra.unlink(missing_ok=True)
            with self.subTest(backend=backend), context, patch.object(hashlib, "file_digest", add_file_after_hash):
                with self.assertRaisesRegex(verifier.BundleError, "changed during verification.*evidence"):
                    verifier.verify_bundle(self.manifest)

    def test_second_inventory_catches_a_change_to_an_already_hashed_file(self):
        bundle = evidence({"canary": "pass"})
        second = self.receipt.with_name("second.txt")
        second.write_bytes(RECEIPT_BYTES)
        second.chmod(0o600)
        bundle["artifacts"].append({"path": "evidence/second.txt", "sha256": hashlib.sha256(RECEIPT_BYTES).hexdigest()})
        self.save(bundle)
        file_digest = hashlib.file_digest
        second_inode = second.stat().st_ino

        def change_first_after_last_hash(source, algorithm):
            digest = file_digest(source, algorithm)
            if os.fstat(source.fileno()).st_ino == second_inode:
                self.receipt.write_bytes(b"changed after first hash")
            return digest

        for backend, context in self.backends():
            self.receipt.write_bytes(RECEIPT_BYTES)
            with self.subTest(backend=backend), context, patch.object(hashlib, "file_digest", change_first_after_last_hash):
                with self.assertRaisesRegex(verifier.BundleError, "changed during verification.*receipt.txt"):
                    verifier.verify_bundle(self.manifest)

    def test_trusted_alternate_schema_and_schema_errors(self):
        bundle = evidence({"canary": "blocked"}, "blocked")
        self.save(bundle)
        schema_path = self.temp / "schema.json"
        schema = deepcopy(SCHEMA)
        schema_path.write_text(json.dumps(schema), encoding="utf-8")
        self.assert_valid("blocked", schema=schema_path)
        schema["properties"]["schemaVersion"]["const"] = 2
        schema_path.write_text(json.dumps(schema), encoding="utf-8")
        self.assert_invalid("schemaVersion", schema=schema_path)
        schema["properties"]["schemaVersion"]["required"] = "malformed"
        schema_path.write_text(json.dumps(schema), encoding="utf-8")
        self.assert_invalid("invalid schema", schema=schema_path, error=verifier.ConfigurationError)
        schema_path.write_text('{"type": "object", "type": "array"}', encoding="utf-8")
        self.assert_invalid("duplicate JSON key", schema=schema_path, error=verifier.ConfigurationError)
        schema_path.write_text('{"$ref": "#/$defs/missing"}', encoding="utf-8")
        self.assert_invalid("missing|Unresolvable", schema=schema_path, error=verifier.ConfigurationError)

    def test_deep_manifest_nesting_is_an_evidence_error(self):
        bundle = evidence({"canary": "blocked"}, "blocked")
        bundle["artifacts"][0]["path"] = None
        template = json.dumps(bundle)
        for shape, nested_path in (
            ("arrays", "[" * 990 + "0" + "]" * 990),
            ("objects", '{"nested":' * 550 + "0" + "}" * 550),
        ):
            source = template.replace('"path": null', f'"path": {nested_path}', 1)
            self.manifest.write_text(source, encoding="utf-8")
            self.manifest.chmod(0o600)
            for backend, context in self.backends():
                with self.subTest(shape=shape, backend=backend), context:
                    self.assert_cli_error(1, r"manifest.*(?:nesting|recursion)|artifacts\[0\]\.path",
                                          "--manifest", self.manifest)

    def test_recursive_trusted_schema_is_a_configuration_error(self):
        schema_path = self.temp / "recursive.json"
        ref = {"$ref": "#/$defs/loop"}
        schema_path.write_text(json.dumps({"$defs": {"loop": ref}, **ref}), encoding="utf-8")
        for backend, context in self.backends():
            with self.subTest(backend=backend), context:
                self.assert_cli_error(2, r"schema.*(?:nesting|recursion)", "--schema", schema_path)

    def test_stdlib_fails_closed_for_schema_keywords_it_cannot_evaluate(self):
        schema = deepcopy(SCHEMA)
        schema["unevaluatedProperties"] = False
        schema_path = self.temp / "unsupported.json"
        schema_path.write_text(json.dumps(schema), encoding="utf-8")
        self.save(evidence({"populated": "blocked"}, "blocked"))
        with patch.dict(sys.modules, {"jsonschema": None}):
            with self.assertRaisesRegex(verifier.ConfigurationError, "unsupported keyword.*Install jsonschema"):
                verifier.verify_bundle(self.manifest, schema_path)

    def test_require_jsonschema_fails_closed_when_import_is_disabled(self):
        with patch.dict(sys.modules, {"jsonschema": None}):
            with self.assertRaisesRegex(verifier.ConfigurationError, r"jsonschema >= 4\.2 is required"):
                verifier.verify_bundle(require_jsonschema=True)

    def test_present_but_broken_jsonschema_import_does_not_fall_back(self):
        original_import = __import__

        def broken_import(name, *args, **kwargs):
            if name == "jsonschema":
                raise error
            return original_import(name, *args, **kwargs)

        for error in (
            ModuleNotFoundError("missing jsonschema dependency", name="referencing"),
            RuntimeError("jsonschema initialization failed"),
        ):
            with self.subTest(error=error), patch("builtins.__import__", side_effect=broken_import):
                message = f"working jsonschema.*{error}"
                with self.assertRaisesRegex(verifier.ConfigurationError, message):
                    verifier.verify_bundle()
                self.assert_cli_error(2, message)

    def test_unique_items_self_test_rejects_broken_jsonschema(self):
        validator = Mock()
        modules = {
            "jsonschema": SimpleNamespace(Draft202012Validator=validator, FormatChecker=Mock()),
            "jsonschema.exceptions": SimpleNamespace(SchemaError=LookupError, ValidationError=AssertionError),
        }
        message = r"uniqueItems.*jsonschema >= 4\.2"
        with patch.dict(sys.modules, modules), patch.object(verifier, "_checked_formats", return_value=None):
            for valid_arrays in (
                {("a", "b"), ("a", "b", "a")},
                {("a", "b"), ("b", "a", "b")},
                set(),
            ):
                validator.return_value.is_valid.side_effect = lambda value, arrays=valid_arrays: tuple(value) in arrays
                for args in ((), ("--require-jsonschema",)):
                    with self.subTest(valid_arrays=valid_arrays, require_jsonschema=bool(args)):
                        with self.assertRaisesRegex(verifier.ConfigurationError, message):
                            verifier.verify_bundle(require_jsonschema=bool(args))
                        self.assert_cli_error(2, message, *args)

    @unittest.skipIf(jsonschema is None, "jsonschema is optional")
    def test_require_jsonschema_uses_a_working_draft_validator(self):
        self.assertEqual(verifier.verify_bundle(require_jsonschema=True).schema_backend, "jsonschema")
        self.save(evidence({"powerLoss": "blocked"}, "blocked"))
        bundle = json.loads(self.manifest.read_text(encoding="utf-8"))
        bundle["recordedAt"] = "2026-02-30T00:00:00Z"
        self.save(bundle)
        with self.assertRaisesRegex(verifier.BundleError, "recordedAt.*date-time"):
            verifier.verify_bundle(self.manifest, require_jsonschema=True)

    @unittest.skipIf(jsonschema is None, "jsonschema is optional")
    def test_negative_self_test_detects_disabled_date_time_validation(self):
        with patch.object(jsonschema.FormatChecker, "check", return_value=None):
            for strict in (False, True):
                with self.subTest(require_jsonschema=strict):
                    with self.assertRaisesRegex(verifier.ConfigurationError, "date-time format self-test failed"):
                        verifier.verify_bundle(require_jsonschema=strict)

    def run_cli(self, *args):
        env = os.environ.copy()
        env["PATH"] = f"{Path(sys.executable).parent}{os.pathsep}{env['PATH']}"
        env["PYTHONPATH"] = str(self.temp)
        return subprocess.run([CLI, *args], cwd=self.temp, env=env, text=True, capture_output=True, timeout=15)

    def test_cli_clears_pythonpath_and_runs_safely_from_another_directory(self):
        (self.temp / "jsonschema.py").write_text('raise AssertionError("untrusted import")', encoding="utf-8")
        process = self.run_cli("--json")
        self.assertEqual(process.returncode, 0, process.stderr or process.stdout)
        self.assertEqual(process.stderr, "")
        self.assertEqual(json.loads(process.stdout), {
            "valid": True,
            "executionMode": "synthetic-example",
            "verdict": "blocked",
            "schemaBackend": "jsonschema" if jsonschema is not None else "stdlib",
            "artifactCount": 0,
        })

    def test_cli_json_and_exit_codes_distinguish_valid_evidence_from_errors(self):
        self.save(evidence({"populated": "fail"}, "fail"))
        process = self.run_cli("--json", "--manifest", self.manifest)
        self.assertEqual(process.returncode, 0, process.stderr or process.stdout)
        self.assertEqual(json.loads(process.stdout)["verdict"], "fail")
        self.receipt.write_bytes(b"bad checksum")
        process = self.run_cli("--json", "--manifest", self.manifest)
        self.assertEqual(process.returncode, 1, process.stderr or process.stdout)
        output = json.loads(process.stdout)
        self.assertFalse(output["valid"])
        self.assertIn("SHA-256 mismatch", output["error"])
        process = self.run_cli("--json", "--schema", self.temp / "missing.json")
        self.assertEqual(process.returncode, 2, process.stderr or process.stdout)
        output = json.loads(process.stdout)
        self.assertFalse(output["valid"])
        self.assertIn("cannot open schema", output["error"])
        process = self.run_cli("--require-jsonschema", "--json")
        self.assertEqual(process.returncode, 0 if jsonschema is not None else 2, process.stderr or process.stdout)
        self.assertEqual(json.loads(process.stdout)["valid"], jsonschema is not None)


if __name__ == "__main__":
    unittest.main()
