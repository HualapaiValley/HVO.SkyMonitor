"""Exercise the adoption report against the verifier's Wave 4 test bundles."""

from contextlib import redirect_stderr, redirect_stdout
from copy import deepcopy
from decimal import Decimal
from importlib.util import find_spec
from io import StringIO
import json
from pathlib import Path
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_wave4_silo_evidence_verifier import EXAMPLE, RECEIPT, RECEIPT_BYTES, SCHEMA, TRACKS, evidence

import wave4_adoption_report as adoption
import wave4_silo_evidence_verifier as verifier


CLI = ROOT / "scripts" / "report:wave4-silo-adoption"
READY = "ready-for-cutover-review"
P95 = "platforms.linux/amd64.budgets.publicationP95Seconds"
RESTORE = "platforms.linux/arm64.budgets.restoreWeekMbps"
RECOVERY = "faultWindows.group-commit.elapsedFromCutSeconds"
FREE = "site.minimumFreeBytes"


class AdoptionReportTests(unittest.TestCase):
    def setUp(self):
        self.temp = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.bundle = self.temp / "bundle"
        self.bundle.mkdir(mode=0o700)
        self.manifest = self.bundle / "manifest.json"
        self.receipt = self.bundle / RECEIPT
        self.receipt.parent.mkdir(mode=0o700)
        self.receipt.write_bytes(RECEIPT_BYTES)
        self.receipt.chmod(0o600)
        self.baseline = self.temp / "baseline.json"
        self.cases = self.temp / "cases.json"
        self.save_manifest(evidence(dict.fromkeys(TRACKS, "pass")))

    @staticmethod
    def save_json(path, document):
        path.write_text(json.dumps(document), encoding="utf-8")
        path.chmod(0o600)

    def save_manifest(self, document):
        self.save_json(self.manifest, document)

    @staticmethod
    def budget(track, metric, limit, **optional):
        return {"track": track, "metric": metric, "limit": limit, **optional}

    @staticmethod
    def case(case_id, classification):
        return {
            "id": case_id, "title": "Pipeline review", "classification": classification,
            "owner": "Review owner", "rationale": "Review outstanding observations.",
        }

    def report(self, **kwargs):
        return adoption.build_report(self.manifest, **kwargs)

    def run_cli(self, *args, status=0, shell=False):
        if shell:
            result = subprocess.run([CLI, *map(str, args)], cwd=ROOT, capture_output=True, text=True)
            code, out, err = result.returncode, result.stdout, result.stderr
        else:
            with redirect_stdout(StringIO()) as stdout, redirect_stderr(StringIO()) as stderr:
                code = adoption.main(list(map(str, args)))
            out, err = stdout.getvalue(), stderr.getvalue()
        self.assertEqual(code, status, f"{out}\n{err}")
        return out, err

    def test_example_is_valid_and_blocked_with_both_exit_policies(self):
        markdown, err = self.run_cli(shell=True)
        self.assertEqual(err, "")
        self.assertIn("**Adoption decision** blocked", markdown)
        example = verifier.DEFAULT_MANIFEST.relative_to(ROOT)
        out, err = self.run_cli(example, "--json", "--fail-on-blocked", status=2, shell=True)
        self.assertEqual(err, "")
        report = json.loads(out)
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], "blocked")
        self.assertEqual(report["executionMode"], "synthetic-example")
        for name in TRACKS:
            self.assertIn(f"{name} track verdict is blocked.", report["blockingReasons"])
        self.assertIn("executionMode is synthetic-example", markdown)

    def test_all_live_gates_pass_with_optional_inputs(self):
        budgets = [
            self.budget("canary", FREE, 4096),
            self.budget("powerLoss", RECOVERY, 30),
            self.budget("populated", RESTORE, 655, baseline=675),
            self.budget("populated", P95, 5, baseline=4.5),
        ]
        cases = [self.case("#10", "held"), self.case("#8", "deferred-post-cutover"), self.case("#7", "held")]
        self.save_json(self.baseline, {"budgets": budgets})
        self.save_json(self.cases, cases)
        args = {"baseline": self.baseline, "open_cases": self.cases}
        report = self.report(**args)
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], READY)
        self.assertEqual(report["blockingReasons"], [])
        self.assertEqual([row["status"] for row in report["decisionGates"]], ["pass"] * 7)
        self.assertIn("Human sign-off", adoption.render_markdown(report))
        rows = report["budgetComparisons"]
        self.assertEqual([(row["metric"], row["comparator"], row["status"]) for row in rows], [
            (P95, "<=", "pass"), (RESTORE, ">=", "pass"), (RECOVERY, "<=", "pass"), (FREE, ">=", "pass"),
        ])
        self.assertEqual(rows[0]["baselineDelta"], Decimal("0.5"))
        self.assertEqual(rows[0]["margin"], 0)
        self.assertEqual(rows[1]["baselineDelta"], 5)
        self.assertEqual(rows[2]["margin"], Decimal("19.999999999"))
        self.assertEqual([row["id"] for row in report["openCases"]], ["#8", "#10", "#7"])

        self.save_json(self.baseline, {"budgets": list(reversed(budgets))})
        self.save_json(self.cases, list(reversed(cases)))
        self.assertEqual(adoption.render_json(self.report(**args)), adoption.render_json(report))

    def test_location_forms_accept_complete_live_bundle(self):
        for location in (("--manifest", self.manifest), ("--bundle-dir", self.bundle), (self.manifest,), (self.bundle,)):
            with self.subTest(location=location):
                out, err = self.run_cli(*location, "--format", "json", "--fail-on-blocked")
                self.assertEqual(err, "")
                report = json.loads(out)
                self.assertEqual(report["adoptionDecision"], READY)
                self.assertEqual([row["status"] for row in report["decisionGates"]][-2:], ["not-provided"] * 2)

    def test_passing_live_subset_cannot_clear_missing_tracks(self):
        self.save_manifest(evidence({"canary": "pass"}))
        report = self.report()
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["verdict"], "pass")
        self.assertEqual(report["adoptionDecision"], "blocked")
        self.assertIn("populated track verdict is missing.", report["blockingReasons"])
        self.assertIn("powerLoss track verdict is missing.", report["blockingReasons"])

    def test_blocked_and_failed_tracks_hold_adoption(self):
        for verdict in ("blocked", "fail"):
            with self.subTest(verdict=verdict):
                self.save_manifest(evidence({"populated": "pass", "powerLoss": "pass", "canary": verdict}, verdict))
                report = self.report()
                self.assertTrue(report["verification"]["valid"])
                self.assertEqual(report["adoptionDecision"], "blocked")
                self.assertIn(f"canary track verdict is {verdict}.", report["blockingReasons"])

    def test_track_passes_cannot_replace_decision_approval_records(self):
        alternate = deepcopy(SCHEMA)
        alternate["$defs"]["populatedPass"]["required"].remove("ownerTargetAuthorizationRef")
        alternate["$defs"]["verifiedRelease"]["required"].remove("ownerReleaseCutRef")
        schema = self.temp / "schema.json"
        self.save_json(schema, alternate)
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        del bundle["tracks"]["populated"]["results"]["ownerTargetAuthorizationRef"]
        del bundle["release"]["ownerReleaseCutRef"]
        self.save_manifest(bundle)
        report = self.report(schema=schema)
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], "blocked")
        self.assertEqual([gate["status"] for gate in report["decisionGates"]][:5],
                         ["blocked", "blocked", "pass", "pass", "pass"])

    def test_supported_budgets_resolve_in_canonical_results(self):
        budgets = [
            self.budget(track, metric, 200000 if comparator == "<=" else 0)
            for (track, metric), comparator in adoption._METRIC_COMPARATORS.items()
        ]
        self.save_json(self.baseline, {"budgets": budgets})
        report = self.report(baseline=self.baseline)
        self.assertEqual(report["adoptionDecision"], READY)
        self.assertEqual(len(report["budgetComparisons"]), len(budgets))
        self.assertTrue(all(row["observed"] is not None and row["status"] == "pass"
                            for row in report["budgetComparisons"]))

    def test_exact_budget_regressions_block_both_comparison_directions(self):
        self.baseline.write_text(
            '{"budgets": ['
            f'{{"track": "populated", "metric": "{P95}", "limit": 4.{"9" * 40}}},'
            f'{{"track": "canary", "metric": "{FREE}", "limit": 4097}}]}}',
            encoding="utf-8",
        )
        out, _ = self.run_cli(self.manifest, "--baseline", self.baseline, "--json", "--fail-on-blocked", status=2)
        report = json.loads(out, parse_float=Decimal)
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], "blocked")
        publication, space = report["budgetComparisons"]
        self.assertEqual(publication["limit"], Decimal("4." + "9" * 40))
        self.assertEqual(publication["margin"], Decimal("-1e-40"))
        self.assertEqual(space["margin"], -1)
        self.assertEqual([publication["status"], space["status"]], ["fail", "fail"])

    def test_missing_budget_on_passing_track_blocks(self):
        alternate = deepcopy(SCHEMA)
        alternate["$defs"]["populatedBudgets"]["required"].remove("restoreWeekMbps")
        schema = self.temp / "schema.json"
        self.save_json(schema, alternate)
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        del bundle["tracks"]["populated"]["results"]["platforms"]["linux/arm64"]["budgets"]["restoreWeekMbps"]
        self.save_manifest(bundle)
        self.save_json(self.baseline, {"budgets": [self.budget("populated", RESTORE, 655)]})
        out, _ = self.run_cli(self.manifest, "--schema", schema, "--baseline", self.baseline, "--json",
                              "--fail-on-blocked", status=2)
        report = json.loads(out)
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], "blocked")
        comparison, = report["budgetComparisons"]
        self.assertEqual(comparison["metric"], RESTORE)
        self.assertEqual(comparison["status"], "missing")
        self.assertIsNone(comparison["observed"])

    def test_baseline_input_rejects_unknown_fields_and_malformed_numbers(self):
        budget = self.budget("populated", P95, 5)
        samples = [
            "null", '{"budgets": [], "other": 1}', '{"budgets": []}',
            '{"budgets": [], "budgets": []}',
            json.dumps({"budgets": [budget, budget]}),
            json.dumps({"budgets": [{**budget, "comparator": ">="}]}),
            json.dumps({"budgets": [{**budget, "metric": "platforms.linux/amd64.budgets.cachePeakBytes"}]}),
            json.dumps({"budgets": [{**budget, "metric": []}]}),
            json.dumps({"budgets": [{**budget, "baseline": True}]}),
            *(f'{{"budgets": [{{"track": "populated", "metric": "{P95}", "limit": {token}}}]}}'
              for token in ("true", "null", '"5"', "-1", "NaN", "Infinity", "-Infinity", "1e309")),
        ]
        for sample in samples:
            with self.subTest(sample=sample):
                self.baseline.write_text(sample, encoding="utf-8")
                out, _ = self.run_cli(self.manifest, "--baseline", self.baseline, "--json", "--fail-on-blocked", status=1)
                report = json.loads(out)
                self.assertTrue(report["verification"]["valid"])
                self.assertTrue(report["inputErrors"])
                self.assertEqual(report["adoptionDecision"], "blocked")

    def test_blocking_case_blocks_and_markdown_escapes_case_text(self):
        held = {**self.case("#11", "held"), "title": "Review | <tag> [link]"}
        cases = [held, self.case("#12", "deferred-post-cutover"), self.case("#10", "blocking")]
        self.save_json(self.cases, cases)
        markdown, _ = self.run_cli(self.manifest, "--open-cases", self.cases, "--fail-on-blocked", status=2)
        report = self.report(open_cases=self.cases)
        self.assertEqual(report["adoptionDecision"], "blocked")
        self.assertEqual([row["id"] for row in report["openCases"]], ["#10", "#12", "#11"])
        self.assertEqual(report["blockingReasons"], ["Open case #10 is blocking."])
        self.assertIn("Review &#124; &lt;tag&gt; &#91;link&#93;", markdown)

    def test_invalid_open_cases_are_input_errors(self):
        case = self.case("#10", "held")
        for rows in (
            {}, [case, {**case, "id": " #10 "}], [{**case, "id": 10}], [{**case, "owner": " "}],
            [{**case, "title": "First\nSecond"}], [{**case, "classification": "deferred"}],
            [{**case, "extra": "unexpected"}], [{key: value for key, value in case.items() if key != "rationale"}],
        ):
            with self.subTest(rows=rows):
                self.save_json(self.cases, rows)
                out, _ = self.run_cli(self.manifest, "--open-cases", self.cases, "--json", status=1)
                report = json.loads(out)
                self.assertTrue(report["inputErrors"])
                self.assertEqual(report["adoptionDecision"], "blocked")

    def test_invalid_digest_is_reported_in_both_formats_and_exits_one(self):
        self.receipt.write_bytes(b"changed evidence\n")
        md, js = self.temp / "report.md", self.temp / "report.json"
        out, err = self.run_cli(self.manifest, "--format", "both", "--output-md", md, "--output-json", js,
                                "--fail-on-blocked", status=1)
        self.assertEqual((out, err), ("", ""))
        self.assertIn("SHA-256 mismatch", md.read_text(encoding="utf-8"))
        report = json.loads(js.read_text(encoding="utf-8"))
        self.assertFalse(report["verification"]["valid"])
        self.assertIn("SHA-256 mismatch", report["verification"]["errors"][0])
        self.assertEqual(report["adoptionDecision"], "blocked")

    def test_verifier_rejects_missing_artifacts_and_invalid_recovery_timing(self):
        self.receipt.unlink()
        report = self.report()
        self.assertIn("missing files", report["verification"]["errors"][0])
        self.receipt.write_bytes(RECEIPT_BYTES)
        self.receipt.chmod(0o600)
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        bundle["tracks"]["powerLoss"]["results"]["recoveryLimitSeconds"] = 10
        self.save_manifest(bundle)
        report = self.report()
        self.assertIn("recovery time outside the approved limit", report["verification"]["errors"][0])
        self.assertEqual(report["adoptionDecision"], "blocked")

    def test_rehearsal_without_site_is_unverified(self):
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        del bundle["tracks"]["canary"]["results"]["site"]
        self.save_manifest(bundle)
        out, _ = self.run_cli(self.manifest, "--format", "both", status=1)
        md, js = out.split("\n{\n", 1)
        self.assertIn("site", md)
        report = json.loads("{\n" + js)
        self.assertFalse(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], "blocked")

    def test_manifest_changed_after_verification_fails_closed(self):
        self.save_manifest(evidence({"canary": "blocked"}, verdict="blocked"))
        original = verifier.verify_bundle

        def verify_then_change(*args, **kwargs):
            result = original(*args, **kwargs)
            self.save_manifest(evidence(dict.fromkeys(TRACKS, "pass")))
            return result

        with patch.object(verifier, "verify_bundle", side_effect=verify_then_change):
            report = self.report()
        self.assertFalse(report["verification"]["valid"])
        self.assertIn("bundle changed during verification", report["verification"]["errors"][0])
        self.assertEqual(report["adoptionDecision"], "blocked")

    def test_output_options_publish_private_files_and_replace_atomically(self):
        md, js = self.temp / "report.md", self.temp / "report.json"
        js.write_text("old report", encoding="utf-8")
        js.chmod(0o644)
        out, err = self.run_cli(self.manifest, "--output-md", md, "--output-json", js)
        self.assertEqual((out, err), ("", ""))
        self.assertIn(READY, md.read_text(encoding="utf-8"))
        self.assertEqual(json.loads(js.read_text(encoding="utf-8"))["adoptionDecision"], READY)
        self.assertEqual(sorted(path.name for path in self.temp.iterdir()), ["bundle", "report.json", "report.md"])
        for path in (md, js):
            self.assertEqual(stat.S_IMODE(path.stat().st_mode), 0o600)

    def test_output_rejects_symlinks_traversal_and_replacing_input(self):
        target = self.temp / "existing"
        target.write_text("keep", encoding="utf-8")
        target_link = self.temp / "file-link"
        target_link.symlink_to(target)
        directory = self.temp / "directory"
        directory.mkdir()
        dir_link = self.temp / "directory-link"
        dir_link.symlink_to(directory, target_is_directory=True)
        md = self.temp / "report.md"
        inputs = [
            target_link, dir_link / "other", directory / ".." / "existing",
            directory, self.manifest, self.receipt, md,
        ]
        manifest_bytes = self.manifest.read_bytes()
        for path in inputs:
            with self.subTest(path=path):
                _, err = self.run_cli(self.manifest, "--output-md", md, "--output-json", path, status=1)
                self.assertIn("Could not write Wave 4 report", err)
                self.assertFalse(md.exists())
                self.assertEqual(target.read_text(encoding="utf-8"), "keep")
                self.assertEqual(self.manifest.read_bytes(), manifest_bytes)
                self.assertEqual(self.receipt.read_bytes(), RECEIPT_BYTES)
                self.assertEqual(list(directory.iterdir()), [])
                self.assertEqual(list(self.temp.glob(".wave4-report-*")), [])

    def test_publish_failure_keeps_original_and_cleans_staging(self):
        output = self.temp / "report.json"
        output.write_text("keep", encoding="utf-8")
        with patch.object(adoption.os, "replace", side_effect=OSError("test publication failure")):
            _, err = self.run_cli(self.manifest, "--output-json", output, status=1)
        self.assertIn("test publication failure", err)
        self.assertEqual(output.read_text(encoding="utf-8"), "keep")
        self.assertEqual(list(self.temp.glob(".wave4-report-*")), [])

    def test_require_jsonschema_checks_the_active_python_environment(self):
        available = find_spec("jsonschema") is not None
        out, _ = self.run_cli(self.manifest, "--require-jsonschema", "--json", status=0 if available else 1)
        check = json.loads(out)["verification"]
        self.assertEqual(check["valid"], available)
        if available:
            self.assertEqual(check["schemaBackend"], "jsonschema")
        else:
            self.assertIn("jsonschema", check["errors"][0])

    def test_invalid_arguments_exit_one(self):
        _, err = self.run_cli("--manifest", self.manifest, "--bundle-dir", self.bundle, status=1, shell=True)
        self.assertIn("not allowed with argument", err)


if __name__ == "__main__":
    unittest.main()
