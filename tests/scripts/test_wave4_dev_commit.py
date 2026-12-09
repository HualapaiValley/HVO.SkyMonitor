"""Exercise the pinned-commit Wave 4 evidence chain with disposable fixtures."""

import argparse
from copy import deepcopy
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
sys.path[:0] = [str(Path(__file__).resolve().parent), str(SCRIPTS / "lib")]

from test_cameraagent_silo_canary import make_sheet
from test_wave4_silo_evidence_verifier import populated_results

from cameraagent_silo_canary import RELEASE_VERSION, SUMMARY, WAVE4_MANIFEST
from cameraagent_silo_evidence import BUDGETS, POWER_LOSS_WINDOWS, report_data
from cameraagent_silo_runtime import CHILDREN, PIN
import silo_power_loss_windows as power_loss
from wave4_release import DEV_PROVENANCE, add_release_arguments, commit_identity, select_release
from wave4_release_verifier import CAMERA_REPOSITORY, REPOSITORY, SILO_REPOSITORY, STATE_CONTRACT


COMMIT = "a1" * 20
OTHER_COMMIT = "f1" * 20
CAMERA_DIGEST = "sha256:" + "b" * 64
BUILD_PROOF = "proof/build.json"
PENDING_RELEASE = {**power_loss.RELEASE_CONTRACT, "sourceCommit": COMMIT}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def save(path, record):
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    path.write_text(json.dumps(record) + "\n", encoding="utf-8")
    path.chmod(0o600)
    return path


def read(path):
    return json.loads(path.read_bytes())


class DevCommitSelectorTests(unittest.TestCase):
    def test_explicit_commit_and_release_selectors_are_exact_and_unambiguous(self):
        parser = argparse.ArgumentParser()
        add_release_arguments(parser, default_help="test", legacy=True)
        for selection in (("--commit", COMMIT), ("--release", COMMIT), ("--release", COMMIT, "--commit", COMMIT)):
            self.assertEqual(select_release(parser.parse_args(selection)), COMMIT)
        for selection in (
            ("--commit", COMMIT[:39]), ("--release", "g" * 40), ("--commit", COMMIT.upper()),
            ("--commit", COMMIT + "\n"), ("--release", "v" + COMMIT), ("--tag", COMMIT),
            ("--version", COMMIT), ("--commit", COMMIT, "--commit", OTHER_COMMIT),
            ("--release", COMMIT, "--release", OTHER_COMMIT), ("--release", COMMIT, "--commit", OTHER_COMMIT),
            ("--release", COMMIT, "--tag", "v0.10.0-beta.3"), ("--release", "v0.10.0-beta.3", "--commit", COMMIT),
        ):
            with self.subTest(selection=selection), self.assertRaises(ValueError):
                select_release(parser.parse_args(selection))

    def test_rehearsal_selector_lists_all_supported_versions(self):
        parser = argparse.ArgumentParser()
        add_release_arguments(parser, default_help="test")
        for version in ("1.2.3", "1.2.3-beta.4", "1.2.3-rc.4"):
            args = parser.parse_args(["--release", version])
            self.assertEqual(select_release(args, version_pattern=RELEASE_VERSION), f"v{version}")
        args = parser.parse_args(["--release", "invalid"])
        with self.assertRaisesRegex(ValueError, r"X\.Y\.Z, X\.Y\.Z-beta\.N or X\.Y\.Z-rc\.N"):
            select_release(args, version_pattern=RELEASE_VERSION)


class DevCommitEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory(prefix="wave4-dev-"))).resolve()
        self.inputs = self.root / "inputs"
        self.outputs = self.root / "outputs"
        self.outputs.mkdir(mode=0o700)
        self.release_dir = self.inputs / "release"
        self.release_dir.mkdir(mode=0o700, parents=True)
        version = "0.10.0-dev.3"
        self.build_manifest = {
            "schemaVersion": 1, "repository": f"https://github.com/{REPOSITORY}", "commit": COMMIT,
            "version": version, "tag": f"v{version}", "prerelease": True,
            "stateContracts": {"cameraAgent": {"contract": STATE_CONTRACT}},
            "images": {
                "cameraAgent": {"repository": CAMERA_REPOSITORY, "tag": version, "digest": CAMERA_DIGEST,
                                "reference": f"{CAMERA_REPOSITORY}:{version}@{CAMERA_DIGEST}"},
                "silo": {"repository": SILO_REPOSITORY, "digest": PIN, "platforms": [
                    {"platform": "linux/" + arch, "manifestDigest": child, "configDigest": config}
                    for arch, (child, config) in CHILDREN.items()
                ]},
            },
        }
        for rid in ("linux-x64", "linux-arm64"):
            (self.release_dir / f"hvo-sky-install-{rid}").write_text(f"installer fixture {rid}")
        self.write_build()
        self.proof = self.inputs / BUILD_PROOF
        self.proof.parent.mkdir(mode=0o700)
        self.refresh_receipt()
        self.receipt = read(self.proof)
        self.release = self.receipt["release"]
        self.identity = commit_identity(self.release)

    def cli(self, name, *args, status=0):
        result = subprocess.run([SCRIPTS / name, *args], capture_output=True, text=True, timeout=30)
        self.assertEqual(result.returncode, status, result.stderr or result.stdout)
        return result

    def write_build(self):
        save(self.release_dir / "release.json", self.build_manifest)
        (self.release_dir / "SHA256SUMS").write_text("".join(
            f"{digest(path)}  {path.name}\n" for path in sorted(self.release_dir.iterdir()) if path.name != "SHA256SUMS"))

    def refresh_receipt(self, *args, status=0):
        return self.cli("verify:wave4-release-assets", "--release-dir", self.release_dir, "--commit", COMMIT,
                        "--owner-build-ref", "approved fixture build", "--verification-evidence", BUILD_PROOF,
                        "--gh-bin", "unavailable-gh", "--output", self.proof, *args, status=status)

    def native_reports(self):
        metrics = {name: limit for name, (_, limit) in BUDGETS.items()}
        base = {"version": self.build_manifest["version"], "sourceCommit": COMMIT, "commit": COMMIT,
                "imageIndexDigest": CAMERA_DIGEST, "checksumsSha256": self.release["checksumsSha256"],
                "stockSiloIndexDigest": PIN, "githubProvenance": DEV_PROVENANCE,
                "assetsSha256": self.receipt["assetChecksums"]}
        paths = []
        for arch, (child, config) in CHILDREN.items():
            installer = "hvo-sky-install-" + ("linux-x64" if arch == "amd64" else "linux-arm64")
            source = {**base, "installation": {
                "filesystem": "ext4", "stateContract": STATE_CONTRACT, "installerSha256": base["assetsSha256"][installer],
                "cameraAgentConfigDigest": "sha256:" + "d" * 64, "cameraAgentManifestDigest": "sha256:" + "e" * 64,
                "cameraAgentImageId": "sha256:" + "d" * 64,
                "silo": {"indexDigest": PIN, "manifestDigest": child, "configDigest": config, "osync": "on"},
            }}
            for pixel in ("Mono16", "BayerRggb16"):
                for profile in ("clean-local", "clean-archive"):
                    scenarios = {profile: "pass"}
                    if profile == "clean-local":
                        scenarios.update(dict.fromkeys(("concurrent-restores", "switchover", "silo-failure",
                                                        "semantic-readiness", "replacement-restore",
                                                        "compression-comparison"), "pass"))
                    else:
                        scenarios.update({"degraded-cold-boot": "pass", "same-route-tcp": "pass"})
                    path = self.inputs / "native" / f"{arch}-{pixel}-{profile}.json"
                    paths.append(save(path, report_data("release", arch, {**source, "cameraPixelFormat": pixel},
                                                        metrics, scenarios)))
            for state in ("disabled", "unreachable", "full"):
                path = self.inputs / "native" / f"{arch}-pressure-{state}.json"
                paths.append(save(path, report_data("release", arch, source, {}, {f"pressure-{state}": "pass"})))
        for window in POWER_LOSS_WINDOWS:
            path = self.inputs / "native" / f"power-{window}.json"
            paths.append(save(path, report_data("release", arch, source, {"recordedFaultWindow": window},
                                                {"power-loss": "pass"})))
        return paths

    def power_loss_inputs(self):
        sheet, windows, _ = power_loss.rehearsal_inputs(COMMIT)
        root = self.inputs / "power"
        proof = save(root / BUILD_PROOF, self.receipt)
        sheet.update(executionMode="live", release={
            **self.release, "verificationEvidence": {"path": BUILD_PROOF, "sha256": digest(proof)},
        })
        for window, row in windows.items():
            row.update(self.identity, executionMode="live")
            row["equipment"]["physicalCutWitnessed"] = True
            row["witness"]["independent"] = True
            for key in ("identityBefore", "identityAfter"):
                row["verification"][key].update(self.identity)
            for name, reference in row["proof"].items():
                path = save(root / reference["path"], {**self.identity, "observation": name})
                reference["sha256"] = digest(path)
            save(root / f"receipts/{window}.json", row)
        return save(self.inputs / "power-sheet.json", sheet), root

    def package(self, name, tracks, artifacts, *, status=0, dry_run=False):
        output = self.outputs / name
        options = ["--release-proof", self.proof, "--release", COMMIT, "--commit", COMMIT, "--output", output]
        for track, row in tracks.items():
            options.extend(("--" + track, save(self.inputs / "tracks" / f"{track}.json", row)))
        for relative, path in {BUILD_PROOF: self.proof, **artifacts}.items():
            options.extend(("--artifact", f"{relative}={path}"))
        if dry_run:
            options.append("--dry-run")
        result = self.cli("package:wave4-silo-evidence", *options, status=status)
        if status or dry_run:
            self.assertFalse(output.exists())
        return output / "manifest.json", result

    def package_pending(self, output, release, track, artifact, *, status=0, dry_run=False):
        options = ["--release-proof", save(self.inputs / "pending-release.json", release), "--commit", COMMIT,
                   "--populated", save(self.inputs / "pending-track.json", track), "--output", output,
                   "--artifact", f"checks.json={artifact}"]
        if dry_run:
            options.append("--dry-run")
        return self.cli("package:wave4-silo-evidence", *options, status=status)

    def assert_blocked_report(self, manifest):
        verified = self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", manifest, "--json")
        self.assertEqual(json.loads(verified.stdout)["verdict"], "blocked")
        report = self.cli("report:wave4-silo-adoption", "--manifest", manifest, "--commit", COMMIT, "--json")
        row = json.loads(report.stdout)
        self.assertTrue(row["verification"]["valid"])
        self.assertEqual((row["adoptionDecision"], row["verdict"], row["sourceCommit"]), ("blocked", "blocked", COMMIT))

    def test_pending_decision_two_bundles_package_verify_and_report_as_blocked(self):
        receipts = self.inputs / "empty-receipts"
        receipts.mkdir(mode=0o700)
        sheet = save(self.inputs / "pending-sheet.json", {
            "executionMode": "live", "recordedAt": "2026-12-09T00:00:00Z", "release": PENDING_RELEASE,
        })
        power_output = self.outputs / "power-pending"
        self.cli("package:silo-power-loss-evidence", "--package", "--commit", COMMIT, "--sheet", sheet,
                 "--receipts", receipts, "--output", power_output, status=3)
        manifest = power_output / "manifest.json"
        self.assertEqual(read(manifest)["release"], PENDING_RELEASE)
        self.assert_blocked_report(manifest)

        track = {"verdict": "blocked", "results": {"evidence": ["checks.json"]}}
        output = self.outputs / "repackaged-pending"
        for dry_run in (True, False):
            result = self.package_pending(output, PENDING_RELEASE, track, power_output / "checks.json", dry_run=dry_run)
            manifest = json.loads(result.stdout) if dry_run else read(output / "manifest.json")
            self.assertEqual(manifest["verdict"], "blocked")
        self.assert_blocked_report(output / "manifest.json")

    def test_missing_decision_two_proof_retains_digest_binding_in_blocked_bundle(self):
        sheet, receipts = self.power_loss_inputs()
        (receipts / BUILD_PROOF).unlink()
        output = self.outputs / "missing-build-proof"
        self.cli("package:silo-power-loss-evidence", "--package", "--commit", COMMIT, "--sheet", sheet,
                 "--receipts", receipts, "--output", output, status=3)
        manifest = output / "manifest.json"
        self.assertEqual(read(manifest)["release"], {**PENDING_RELEASE, **self.identity})
        checks = read(output / "checks.json")
        self.assertEqual(commit_identity(checks), self.identity)
        self.assertTrue(any("missing proof 'proof/build.json'" in reason for reason in checks["blocked"]))
        self.assert_blocked_report(manifest)

    def test_pending_decision_two_still_rejects_mixed_window_receipts(self):
        sheet, receipts = self.power_loss_inputs()
        save(sheet, {**read(sheet), "release": PENDING_RELEASE})
        receipt = receipts / "receipts/admission.json"
        original = read(receipt)
        for claim, value, error in (("sourceCommit", OTHER_COMMIT, "sourceCommit does not match"),
                                    ("releaseTag", "v0.10.0-beta.3", "tag-based evidence")):
            with self.subTest(claim=claim):
                save(receipt, {**original, claim: value})
                output = self.outputs / claim
                refused = self.cli("package:silo-power-loss-evidence", "--package", "--commit", COMMIT,
                                   "--sheet", sheet, "--receipts", receipts, "--output", output, status=2)
                self.assertIn(error, refused.stderr)
                self.assertFalse(output.exists())

    def test_pending_commit_artifacts_must_be_live_json_objects_for_the_selected_commit(self):
        track = {"verdict": "blocked", "results": {"evidence": ["checks.json"]}}
        output = self.outputs / "pending"
        artifact = save(self.inputs / "checks.json", {"sourceCommit": COMMIT})
        self.package_pending(output, PENDING_RELEASE, track, artifact)
        manifest = output / "manifest.json"
        for contents, error in (
            (b"not JSON", "Expecting value"),
            (b"[]", "expected a development evidence object"),
            (b'{"sourceCommit": 1, "sourceCommit": 2}', "duplicate JSON key"),
            (b'{"executionMode": "synthetic-example"}', "synthetic evidence"),
            (b'{"mode": "dry-run"}', "synthetic evidence"),
            (b'{"mode": "simulation"}', "synthetic evidence"),
            (json.dumps({"sourceCommit": OTHER_COMMIT}).encode(), "sourceCommit does not match"),
            (b'{"releaseTag": "v0.10.0-beta.3"}', "tag-based evidence"),
        ):
            with self.subTest(contents=contents):
                artifact.write_bytes(contents)
                for dry_run in (True, False):
                    refused = self.package_pending(self.outputs / "refused", PENDING_RELEASE, track, artifact,
                                                   status=1, dry_run=dry_run)
                    self.assertIn(f"checks.json: {error}", refused.stderr)
                self.assertFalse((self.outputs / "refused").exists())
                (output / "checks.json").write_bytes(contents)
                edited = read(manifest)
                edited["artifacts"][0]["sha256"] = digest(artifact)
                save(manifest, edited)
                refused = self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", manifest,
                                   "--json", status=1)
                self.assertIn(f"checks.json: {error}", json.loads(refused.stdout)["error"])

    def test_passing_track_or_partial_digest_binding_requires_both_digests(self):
        track = {"verdict": "blocked", "results": {"evidence": ["checks.json"]}}
        checks = save(self.inputs / "checks.json", {"sourceCommit": COMMIT})
        output = self.outputs / "digest-required"
        self.package_pending(output, PENDING_RELEASE, track, checks)
        manifest = output / "manifest.json"
        original = read(manifest)
        passed = {"verdict": "pass", "results": {**populated_results(), "evidence": ["checks.json"],
                                                 "publicationPowerLossEvidence": "checks.json"}}
        for release, row, verdict, missing in (
            (PENDING_RELEASE, passed, "pass", "checksumsSha256|cameraAgentImageDigest"),
            ({**PENDING_RELEASE, "cameraAgentImageDigest": CAMERA_DIGEST}, track, "blocked", "checksumsSha256"),
            ({**PENDING_RELEASE, "checksumsSha256": self.identity["checksumsSha256"]}, track, "blocked",
             "cameraAgentImageDigest"),
        ):
            with self.subTest(release=release, verdict=verdict):
                for dry_run in (True, False):
                    refused = self.package_pending(self.outputs / "refused", release, row, checks, status=1,
                                                   dry_run=dry_run)
                    self.assertRegex(refused.stderr, missing)
                self.assertFalse((self.outputs / "refused").exists())
                save(manifest, {**original, "release": release, "tracks": {"populated": row}, "verdict": verdict})
                refused = self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", manifest,
                                   "--json", status=1)
                self.assertRegex(json.loads(refused.stdout)["error"], missing)
        save(manifest, {**original, "tracks": {"populated": passed, "powerLoss": track}})
        refused = self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", manifest,
                           "--json", status=1)
        self.assertRegex(json.loads(refused.stdout)["error"], "checksumsSha256|cameraAgentImageDigest")

    def test_qualify_package_verify_report_and_rehearse_one_development_commit(self):
        self.assertNotIn("tag", self.release)
        self.assertIs(self.receipt["attestationsVerified"], False)
        self.assertIs(self.release["provenanceVerified"], False)
        paths = self.native_reports()
        aggregate, export = (self.outputs / name for name in ("aggregate", "populated"))
        self.cli("qualify:cameraagent-silo", "aggregate", "--release", COMMIT, "--output", aggregate, *paths)
        result = read(aggregate / "report.json")
        self.assertEqual((result["verdict"], result["source"]["sourceCommit"]), ("pass", COMMIT))
        self.cli("qualify:cameraagent-silo", "export-populated", "--commit", COMMIT, "--output", export, *paths)
        self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", export / "manifest.json")
        exported = read(export / "manifest.json")
        self.assertEqual(commit_identity(exported["release"]), self.identity)
        native = {entry["path"]: export / entry["path"] for entry in exported["artifacts"]}

        power_sheet, power_inputs = self.power_loss_inputs()
        for flag in ("--dry-run", "--simulate"):
            output = self.outputs / f"power-{flag[2:]}"
            self.cli("package:silo-power-loss-evidence", flag, "--release", COMMIT, "--output", output)
            self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", output / "manifest.json")
            self.assertEqual(read(output / "manifest.json")["verdict"], "blocked")
            self.assertEqual(read(output / "checks.json")["executionMode"], "synthetic-example")
        power_output = self.outputs / "power"
        self.cli("package:silo-power-loss-evidence", "--package", "--commit", COMMIT, "--sheet", power_sheet,
                 "--receipts", power_inputs, "--output", power_output)
        power = read(power_output / "manifest.json")
        self.assertEqual(power["verdict"], "pass")
        self.cli("verify:wave4-silo-evidence", "--release", COMMIT, "--manifest", power_output / "manifest.json")
        group_commit = "receipts/group-commit.json"
        power_files = {entry["path"]: power_output / entry["path"] for entry in power["artifacts"]}
        populated = {**populated_results(), "evidence": list(native), "publicationPowerLossEvidence": group_commit}
        tracks = {"populated": {"verdict": "pass", "results": populated}, "power-loss": power["tracks"]["powerLoss"]}
        bundle, _ = self.package("qualified", tracks, {**native, **power_files})
        self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", bundle)
        report = json.loads(self.cli("report:wave4-silo-adoption", "--manifest", bundle, "--commit", COMMIT,
                                     "--json", "--fail-on-blocked").stdout)
        self.assertEqual(report["adoptionDecision"], "ready-for-disposable-rehearsal")
        self.assertEqual((report["verdict"], report["sourceCommit"], report["releaseTag"]), ("pass", COMMIT, None))
        refused = self.cli("report:wave4-silo-adoption", "--manifest", bundle, "--release-tag", "v0.10.0-beta.3",
                           "--json", status=1)
        self.assertFalse(json.loads(refused.stdout)["verification"]["valid"])

        sheet = make_sheet(self.root, COMMIT)
        sheet["releaseProof"] = {"commit": COMMIT, "checksumsSha256": self.identity["checksumsSha256"],
                                 "cameraAgentSha256": CAMERA_DIGEST.removeprefix("sha256:"),
                                 "siloSha256": PIN.removeprefix("sha256:")}
        sheet_path = save(self.inputs / "canary-sheet.json", sheet)
        summaries = {}
        for operation, status in (("dry-run", "planned"), ("simulate", "passed")):
            output = self.outputs / operation
            summary = self.cli("rehearse:cameraagent-silo-canary", "--release", COMMIT, "--sheet", sheet_path,
                               "--output", output, "--" + operation)
            summaries[operation] = json.loads(summary.stdout)
            self.assertEqual(summaries[operation]["status"], status)
            self.cli("verify:wave4-silo-evidence", "--commit", COMMIT, "--manifest", output / WAVE4_MANIFEST)
            self.assertEqual(read(output / WAVE4_MANIFEST)["verdict"], "blocked")
        rows = save(self.inputs / "driver-rows.json", summaries["simulate"]["observations"])
        driver = self.inputs / "fixture-driver"
        driver.write_text(f"#!{sys.executable}\nimport json, sys\nfrom pathlib import Path\n"
                          "rows = json.loads(Path(__file__).with_name('driver-rows.json').read_bytes())\n"
                          "print(json.dumps(rows[sys.argv[1]]))\n")
        driver.chmod(0o700)
        driver_output = self.outputs / "driver"
        self.cli("rehearse:cameraagent-silo-canary", "--commit", COMMIT, "--sheet", sheet_path,
                 "--output", driver_output, "--driver", driver)
        summary = read(driver_output / SUMMARY)
        self.assertEqual((summary["mode"], summary["status"]), ("disposable-driver", "passed"))
        self.assertTrue(all(row["releaseProof"] == sheet["releaseProof"] for row in summary["observations"].values()))
        tracks["canary"] = {"verdict": "pass", "results": {
            "labAuthorizationRef": sheet["cutoverAuthorization"]["record"],
            "operator": sheet["cutoverAuthorization"]["operator"], "activeOwner": sheet["owner"],
            "qualificationEvidence": {"populated": next(iter(native)), "powerLoss": group_commit},
            "evidence": [SUMMARY], "rehearsal": summary["rehearsal"],
        }}
        files = {**native, **power_files, SUMMARY: driver_output / SUMMARY}
        combined, _ = self.package("rehearsed", tracks, files)
        self.cli("verify:wave4-silo-evidence", "--manifest", combined, "--release", COMMIT)
        mixed, refused = self.package("synthetic-as-live", tracks, {**files, SUMMARY: self.outputs / "simulate" / SUMMARY},
                                      status=1)
        self.assertIn("synthetic evidence", refused.stderr)
        self.assertFalse(mixed.exists())
        observations = read(rows)
        observations["stop-obsolete"]["releaseProof"]["cameraAgentSha256"] = "9" * 64
        save(rows, observations)
        bad_driver = self.outputs / "wrong-driver"
        refused = self.cli("rehearse:cameraagent-silo-canary", "--commit", COMMIT, "--sheet", sheet_path,
                           "--output", bad_driver, "--driver", driver, status=1)
        self.assertIn("unexpected releaseProof", refused.stderr)
        self.assertNotIn("reboot-and-check", read(bad_driver / SUMMARY)["observations"])

    def test_local_asset_verification_rejects_other_commits_and_changed_bytes(self):
        self.build_manifest["commit"] = OTHER_COMMIT
        self.write_build()
        self.assertIn("selected Wave 4 source commit", self.refresh_receipt(status=1).stdout)
        self.build_manifest["commit"] = COMMIT
        self.write_build()
        self.assertIn("does not match --expect-checksums-sha256",
                      self.refresh_receipt("--expect-checksums-sha256", "f" * 64, status=1).stdout)
        (self.release_dir / "hvo-sky-install-linux-x64").write_text("changed asset")
        self.assertIn("SHA-256 mismatch", self.refresh_receipt(status=1).stdout)

    def test_aggregate_rejects_mixed_and_tampered_reports(self):
        first, second, *_ = self.native_reports()
        original = read(second)
        for field, value in (("sourceCommit", OTHER_COMMIT), ("imageIndexDigest", "sha256:" + "d" * 64),
                             ("githubProvenance", "verified"), ("stockSiloIndexDigest", "sha256:" + "7" * 64),
                             ("assetsSha256", {"release.json": "1" * 64})):
            with self.subTest(field=field):
                row = deepcopy(original)
                row["source"][field] = value
                save(second, row)
                output = self.outputs / field
                self.cli("qualify:cameraagent-silo", "aggregate", "--commit", COMMIT,
                         "--output", output, first, second, status=1)
                self.assertFalse(output.exists())
        ambiguous = json.dumps(original).replace('"sourceCommit":', f'"sourceCommit": "{OTHER_COMMIT}", "sourceCommit":', 1)
        second.write_text(ambiguous)
        output = self.outputs / "ambiguous"
        refused = self.cli("qualify:cameraagent-silo", "aggregate", "--commit", COMMIT,
                           "--output", output, first, second, status=1)
        self.assertIn("duplicate JSON keys", refused.stderr)
        self.assertFalse(output.exists())

    def test_packager_and_verifier_reject_rehashed_identity_tampering(self):
        native, *_ = self.native_reports()
        tracks = {"populated": {"verdict": "blocked", "results": {"evidence": ["native.json"]}}}
        manifest, _ = self.package("verified", tracks, {"native.json": native})
        original = read(native)
        for field, value in (("sourceCommit", OTHER_COMMIT), ("imageIndexDigest", "sha256:" + "d" * 64),
                             ("checksumsSha256", "7" * 64), ("stockSiloIndexDigest", "sha256:" + "7" * 64)):
            with self.subTest(field=field):
                wrong = deepcopy(original)
                wrong["source"][field] = value
                save(native, wrong)
                for dry_run in (False, True):
                    _, refused = self.package("no-publish", tracks, {"native.json": native}, status=1, dry_run=dry_run)
                    self.assertIn(field, refused.stderr)
                copied = save(manifest.parent / "native.json", wrong)
                bundle = read(manifest)
                next(entry for entry in bundle["artifacts"] if entry["path"] == "native.json")["sha256"] = digest(copied)
                save(manifest, bundle)
                refused = self.cli("verify:wave4-silo-evidence", "--manifest", manifest, "--json", status=1)
                self.assertIn(field, json.loads(refused.stdout)["error"])

    def test_power_loss_requires_the_same_commit_before_and_after_the_cut(self):
        sheet, inputs = self.power_loss_inputs()
        receipt = inputs / "receipts/admission.json"
        row = read(receipt)
        row["verification"]["identityAfter"]["sourceCommit"] = OTHER_COMMIT
        save(receipt, row)
        output = self.outputs / "power-mismatch"
        result = self.cli("package:silo-power-loss-evidence", "--package", "--release", COMMIT, "--sheet", sheet,
                          "--receipts", inputs, "--output", output, status=2)
        self.assertIn("sourceCommit", result.stderr)


if __name__ == "__main__":
    unittest.main()
