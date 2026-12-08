"""Exercise the adoption report against the verifier's Wave 4 test bundles."""

from contextlib import redirect_stderr, redirect_stdout
from copy import deepcopy
from decimal import Decimal
import hashlib
from importlib.util import find_spec
from io import StringIO
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import sysconfig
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

    def permissive_schema(self):
        schema = self.temp / "schema.json"
        self.save_json(schema, {"$schema": "https://json-schema.org/draft/2020-12/schema"})
        return schema

    def bundle_files(self):
        return {path.relative_to(self.bundle): path.read_bytes() for path in self.bundle.rglob("*") if path.is_file()}

    def run_cli(self, *args, status=0, shell=False, env=None):
        if shell:
            result = subprocess.run([CLI, *map(str, args)], cwd=ROOT, capture_output=True, encoding="utf-8", env=env)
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
        reordered = self.report(**args)
        for key in ("baseline", "openCases"):
            self.assertNotEqual(reordered["inputDigests"].pop(key), report["inputDigests"].pop(key))
        self.assertEqual(adoption.render_json(reordered), adoption.render_json(report))

    def test_both_formats_record_exact_input_digests_and_accept_a_canonical_copy(self):
        schema = self.temp / "schema.json"
        schema.write_bytes(verifier.DEFAULT_SCHEMA.read_bytes())
        self.save_json(self.baseline, {"budgets": [self.budget("populated", P95, 5)]})
        self.save_json(self.cases, [])
        out, err = self.run_cli(self.manifest, "--schema", schema, "--baseline", self.baseline, "--open-cases",
                                self.cases, "--format", "both", "--fail-on-blocked")
        self.assertEqual(err, "")
        markdown, document = out.split("\n{\n", 1)
        report = json.loads("{\n" + document)
        self.assertEqual(report["adoptionDecision"], READY)
        self.assertIs(report["usesCanonicalSchema"], True)
        self.assertIn("**Uses canonical schema** Yes", markdown)
        for key, label, path in (("manifest", "Manifest", self.manifest), ("schema", "Schema", schema),
                                 ("baseline", "Baseline", self.baseline), ("openCases", "Open cases", self.cases)):
            with self.subTest(input=key):
                digest = hashlib.sha256(path.read_bytes()).hexdigest()
                self.assertEqual(report["inputDigests"][key], digest)
                self.assertIn(f"| {label} | {digest} |", markdown)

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

    def test_permissive_schema_cannot_clear_cutover_review(self):
        schema = self.permissive_schema()
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        del bundle["schemaVersion"]
        bundle["tracks"]["populated"]["results"]["platforms"].clear()
        bundle["tracks"]["powerLoss"]["results"]["faultWindows"].clear()
        self.save_manifest(bundle)
        for args, status in (((), 0), (("--fail-on-blocked",), 2)):
            with self.subTest(status=status):
                out, err = self.run_cli(self.manifest, "--schema", schema, "--format", "both", *args, status=status)
                self.assertEqual(err, "")
                markdown, document = out.split("\n{\n", 1)
                report = json.loads("{\n" + document)
                self.assertTrue(report["verification"]["valid"])
                self.assertIs(report["usesCanonicalSchema"], False)
                self.assertEqual(report["adoptionDecision"], "blocked")
                self.assertIn("Non-canonical schema override", report["blockingReasons"])
                self.assertIn("**Uses canonical schema** No", markdown)
                self.assertIn(hashlib.sha256(schema.read_bytes()).hexdigest(), markdown)

    def test_permissive_schema_blocks_deep_release_and_track_values(self):
        schema = self.permissive_schema()
        nested = None
        for _ in range(2 * sys.getrecursionlimit() // 3):
            nested = {"value": nested}
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        bundle["release"]["tag"] = nested
        bundle["release"]["sourceCommit"] = nested
        bundle["tracks"]["powerLoss"]["results"]["faultWindows"]["admission"]["verdict"] = nested
        self.save_manifest(bundle)

        out, err = self.run_cli(self.manifest, "--schema", schema, "--format", "both", "--fail-on-blocked", status=2)
        self.assertEqual(err, "")
        markdown, document = out.split("\n{\n", 1)
        report = json.loads("{\n" + document)
        self.assertIn("**Adoption decision** blocked", markdown)
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], "blocked")
        self.assertIsNone(report["releaseTag"])
        self.assertIsNone(report["sourceCommit"])
        statuses = {gate["gate"]: gate["status"] for gate in report["decisionGates"]}
        self.assertEqual(statuses["decision2"], "blocked")
        self.assertEqual(statuses["powerLoss"], "blocked")
        self.assertEqual(statuses["populated"], "pass")
        self.assertEqual(statuses["canary"], "pass")

    def test_permissive_schema_rejects_nontext_execution_mode(self):
        schema = self.permissive_schema()
        bundle = evidence(dict.fromkeys(TRACKS, "pass"), execution_mode={"mode": "live"})
        self.save_manifest(bundle)

        out, err = self.run_cli(self.manifest, "--schema", schema, "--format", "both", status=1)
        self.assertEqual(err, "")
        markdown, document = out.split("\n{\n", 1)
        report = json.loads("{\n" + document)
        self.assertIn("**Adoption decision** blocked", markdown)
        self.assertFalse(report["verification"]["valid"])
        self.assertIn("executionMode", report["verification"]["errors"][0])
        self.assertIsNone(report["executionMode"])

    def test_failing_extra_track_blocks_a_verified_run(self):
        schema = self.permissive_schema()
        bundle = evidence(dict.fromkeys(TRACKS, "pass"), verdict="fail")
        bundle["tracks"]["supplemental"] = {"verdict": "fail", "note": "Supplemental observations failed."}
        self.save_manifest(bundle)
        out, _ = self.run_cli(self.manifest, "--schema", schema, "--json", "--fail-on-blocked", status=2)
        report = json.loads(out)
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["verdict"], "fail")
        self.assertEqual(report["adoptionDecision"], "blocked")
        statuses = {gate["gate"]: gate["status"] for gate in report["decisionGates"]}
        self.assertEqual([statuses[track] for track in TRACKS], ["pass"] * 3)
        self.assertEqual(statuses["verdict"], "blocked")

    def test_decision_two_requires_nonblank_canonical_release_fields(self):
        schema = self.permissive_schema()
        for field in ("tag", "stateContract", "stockSiloIndexDigest", "sourceCommit", "checksumsSha256",
                      "cameraAgentImageDigest", "ownerReleaseCutRef", "checksumsVerified", "provenanceVerified"):
            for invalid in (None, " ", "\n" if field == "ownerReleaseCutRef" else "mismatched"):
                with self.subTest(field=field, invalid=invalid):
                    bundle = evidence(dict.fromkeys(TRACKS, "pass"))
                    if invalid is None:
                        del bundle["release"][field]
                    else:
                        bundle["release"][field] = invalid
                    self.save_manifest(bundle)
                    report = self.report(schema=schema)
                    self.assertTrue(report["verification"]["valid"])
                    self.assertEqual(report["adoptionDecision"], "blocked")
                    decision = next(gate for gate in report["decisionGates"] if gate["gate"] == "decision2")
                    self.assertEqual(decision["status"], "blocked")

    def test_decision_two_enforces_live_release_series_with_permissive_schema(self):
        schema = self.permissive_schema()
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        for tag, expected in (("v0.10.0-beta.1", "pass"), ("v0.10.0-beta.3", "pass"), ("v0.10.0-beta.4", "pass"),
                              ("v0.10.0-beta.04", "blocked"), ("v0.10.0-rc.4", "blocked"),
                              ("v0.11.0-beta.4", "blocked"), ("v0.10.0-beta.4\n", "blocked")):
            with self.subTest(tag=tag):
                bundle["release"]["tag"] = tag
                self.save_manifest(bundle)
                out, err = self.run_cli(self.manifest, "--schema", schema, "--json", "--fail-on-blocked", status=2)
                self.assertEqual(err, "")
                report = json.loads(out)
                self.assertTrue(report["verification"]["valid"])
                self.assertEqual(report["executionMode"], "live")
                self.assertIn("Non-canonical schema override", report["blockingReasons"])
                decision = next(gate for gate in report["decisionGates"] if gate["gate"] == "decision2")
                self.assertEqual(decision["status"], expected)

    def test_live_tracks_use_the_same_attested_release_and_reject_mixed_evidence(self):
        schema = self.permissive_schema()
        receipt_path = "evidence/release.json"
        proof_path = "evidence/canary-rehearsal.json"
        for tag in ("v0.10.0-beta.3", "v0.10.0-beta.4"):
            with self.subTest(tag=tag):
                bundle = evidence(dict.fromkeys(TRACKS, "pass"))
                release = bundle["release"]
                release.update(tag=tag, verificationEvidence=receipt_path)
                canary = bundle["tracks"]["canary"]["results"]
                canary["evidence"].append(proof_path)
                receipt = {"verdict": "pass", "tag": tag, "checksumsVerified": True, "attestationsVerified": True,
                           "release": release.copy()}
                observation = {"release": tag[1:], "releaseProof": {"tag": tag, "commit": release["sourceCommit"]}}
                rehearsal = {"format": 1, "sheetSha256": "a" * 64, "observations": {"install-held": observation}}

                def save(release_receipt=receipt):
                    bundle["artifacts"] = bundle["artifacts"][:1]
                    for path, data in ((receipt_path, release_receipt), (proof_path, rehearsal)):
                        self.save_json(self.bundle / path, data)
                        bundle["artifacts"].append({"path": path,
                                                    "sha256": hashlib.sha256((self.bundle / path).read_bytes()).hexdigest()})
                    self.save_manifest(bundle)

                save()
                report = self.report()
                self.assertEqual(report["adoptionDecision"], READY, report)
                self.assertEqual(report["releaseTag"], tag)
                for document, field, value in ((receipt["release"], "tag", "v0.10.0-beta.1"),
                                                (receipt["release"], "checksumsSha256", "a" * 64),
                                                (receipt, "attestationsVerified", False),
                                                (observation["releaseProof"], "tag", "v0.10.0-beta.1"),
                                                (canary, "releaseTag", "v0.10.0-beta.1")):
                    with self.subTest(field=field, value=value):
                        original = document.get(field)
                        document[field] = value
                        save()
                        for schema_path in (verifier.DEFAULT_SCHEMA, schema):
                            blocked = self.report(schema=schema_path)
                            self.assertEqual(blocked["adoptionDecision"], "blocked")
                            self.assertFalse(blocked["verification"]["valid"])
                        if original is None:
                            del document[field]
                        else:
                            document[field] = original
                save(dict(release, provenanceVerified=False))
                blocked = self.report()
                self.assertEqual(blocked["adoptionDecision"], "blocked")
                self.assertIn("Decision 2 requires provenanceVerified=true", blocked["verification"]["errors"][0])

    def test_historical_beta1_canary_proof_without_tag_still_binds_the_digests(self):
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        release = bundle["release"]
        path = "evidence/historical-canary.json"
        bundle["tracks"]["canary"]["results"]["evidence"].append(path)
        proof = {"commit": release["sourceCommit"], "checksumsSha256": release["checksumsSha256"],
                 "cameraAgentSha256": release["cameraAgentImageDigest"].removeprefix("sha256:"),
                 "siloSha256": release["stockSiloIndexDigest"].removeprefix("sha256:")}
        record = {"release": "0.10.0-beta.1", "releaseProof": proof}
        artifact = {"path": path}
        bundle["artifacts"].append(artifact)
        for field, value, expected in ((None, None, READY), ("checksumsSha256", "a" * 64, "blocked"),
                                       ("tag", "v0.10.0-beta.4", "blocked")):
            with self.subTest(field=field):
                self.save_json(self.bundle / path, record if field is None else dict(record, releaseProof=proof | {field: value}))
                artifact["sha256"] = hashlib.sha256((self.bundle / path).read_bytes()).hexdigest()
                self.save_manifest(bundle)
                self.assertEqual(self.report()["adoptionDecision"], expected)

    def test_readiness_requires_every_platform_and_fault_window_to_pass(self):
        schema = self.permissive_schema()
        for track, group, row_names, field, failed in (
            ("populated", "platforms", ("linux/amd64", "linux/arm64"), "cleanInstallsVerified", False),
            ("powerLoss", "faultWindows", ("admission", "staging", "object-write", "group-commit"), "verdict", "fail"),
        ):
            for name in row_names:
                for missing in (True, False):
                    with self.subTest(track=track, name=name, missing=missing):
                        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
                        results = bundle["tracks"][track]["results"][group]
                        if missing:
                            del results[name]
                        else:
                            results[name][field] = failed
                        self.save_manifest(bundle)
                        report = self.report(schema=schema)
                        self.assertTrue(report["verification"]["valid"])
                        self.assertEqual(report["adoptionDecision"], "blocked")
                        gate = next(gate for gate in report["decisionGates"] if gate["gate"] == track)
                        self.assertEqual(gate["status"], "blocked")

    def test_passing_canary_requires_canonical_results(self):
        schema = self.permissive_schema()
        for group in ("rehearsal", "site"):
            with self.subTest(group=group):
                bundle = evidence(dict.fromkeys(TRACKS, "pass"))
                bundle["tracks"]["canary"]["results"][group]["peakWriters"] = 2
                self.save_manifest(bundle)

                out, err = self.run_cli(self.manifest, "--schema", schema, "--format", "both",
                                        "--fail-on-blocked", status=2)
                self.assertEqual(err, "")
                markdown, document = out.split("\n{\n", 1)
                report = json.loads("{\n" + document)
                self.assertTrue(report["verification"]["valid"])
                gate = next(gate for gate in report["decisionGates"] if gate["gate"] == "canary")
                self.assertEqual(gate["status"], "blocked")
                self.assertIn(gate["detail"], report["blockingReasons"])
                self.assertIn(f"| Track 3 #1975 — canary | blocked | {gate['detail']} |", markdown)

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
        cases = [
            {"id": "#11", "title": "Review | <tag> [link]", "classification": "held",
             "owner": "Hana", "rationale": "Wait for follow-up."},
            {"id": "#12", "title": "Catalog cleanup", "classification": "deferred-post-cutover",
             "owner": "Luis", "rationale": "Schedule after cutover."},
            {"id": "#10", "title": "Recovery rehearsal", "classification": "blocking",
             "owner": "Priya", "rationale": "Verify recovery before cutover."},
        ]
        self.save_json(self.cases, cases)
        markdown, _ = self.run_cli(self.manifest, "--open-cases", self.cases, "--fail-on-blocked", status=2)
        report = self.report(open_cases=self.cases)
        self.assertEqual(report["adoptionDecision"], "blocked")
        self.assertEqual([row["id"] for row in report["openCases"]], ["#10", "#12", "#11"])
        self.assertEqual(report["blockingReasons"], ["Open case #10 is blocking."])
        table = markdown.split("## Open pipeline cases\n\n", 1)[1]
        self.assertEqual(table.splitlines(), [
            "| ID | Title | Classification | Owner | Rationale |",
            "| --- | --- | --- | --- | --- |",
            "| #10 | Recovery rehearsal | blocking | Priya | Verify recovery before cutover. |",
            "| #12 | Catalog cleanup | deferred-post-cutover | Luis | Schedule after cutover. |",
            "| #11 | Review &#124; &lt;tag&gt; &#91;link&#93; | held | Hana | Wait for follow-up. |",
        ])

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

    def test_open_case_fields_reject_invisible_format_and_separator_characters(self):
        case = self.case("#1", "held")
        for field, char in (("id", "\u200b"), ("id", "\u202e"), ("title", "\ufeff"),
                            ("owner", "\u2028"), ("rationale", "\u2029"), ("classification", "\u2066")):
            with self.subTest(field=field, char=char):
                self.save_json(self.cases, [{**case, field: case[field] + char}])
                out, _ = self.run_cli(self.manifest, "--open-cases", self.cases, "--json", status=1)
                report = json.loads(out)
                error, = report["inputErrors"]
                self.assertIn(f"Open cases[0].{field}", error)
                self.assertIn("must be non-empty text", error)
                self.assertEqual(report["adoptionDecision"], "blocked")

    def test_open_case_ids_reject_invisible_private_use_and_unassigned_characters(self):
        case = self.case("#10", "held")
        for char in (
            "\u034f", "\ufe00", "\ufe0f", "\U000e0100", "\U000e01ef", "\u180b", "\u180f", "\u17b4",
            "\u17b5", "\u3164", "\u115f", "\u1160", "\uffa0", "\u2800", "\ue000", "\u0378",
        ):
            with self.subTest(code_point=f"U+{ord(char):04X}"):
                self.save_json(self.cases, [case, {**case, "id": case["id"] + char}])
                out, _ = self.run_cli(self.manifest, "--open-cases", self.cases, "--json", status=1)
                report = json.loads(out)
                error, = report["inputErrors"]
                self.assertIn("Open cases[1].id must be non-empty text", error)
                self.assertEqual(report["adoptionDecision"], "blocked")

    def test_omitted_optional_inputs_are_distinct_from_an_empty_cases_file(self):
        report = self.report()
        self.assertIs(report["baselineProvided"], False)
        self.assertIs(report["openCasesProvided"], False)
        self.assertIsNone(report["inputDigests"]["baseline"])
        self.assertIsNone(report["inputDigests"]["openCases"])
        markdown = adoption.render_markdown(report)
        self.assertIn("## Budget comparisons\n\nNot provided.", markdown)
        self.assertIn("## Open pipeline cases\n\nNot provided.", markdown)

        self.save_json(self.cases, [])
        out, _ = self.run_cli(self.manifest, "--open-cases", self.cases, "--format", "both")
        markdown, document = out.split("\n{\n", 1)
        report = json.loads("{\n" + document)
        self.assertIs(report["baselineProvided"], False)
        self.assertIs(report["openCasesProvided"], True)
        self.assertEqual(report["openCases"], [])
        self.assertIn("## Open pipeline cases\n\nNo open cases listed.", markdown)

    def test_optional_input_directories_report_the_path(self):
        for flag in ("--baseline", "--open-cases"):
            with self.subTest(flag=flag):
                out, _ = self.run_cli(self.manifest, flag, self.temp, "--json", status=1)
                error, = json.loads(out)["inputErrors"]
                self.assertIn(repr(str(self.temp)), error)

    def test_unreadable_positional_path_exits_one_without_traceback(self):
        with patch.object(Path, "is_dir", side_effect=PermissionError(13, "Permission denied", self.manifest)):
            out, err = self.run_cli(self.manifest, status=1)
        self.assertEqual(out, "")
        self.assertIn(str(self.manifest), err)
        self.assertIn("Permission denied", err)
        self.assertNotIn("Traceback", err)

    def test_markdown_agrees_with_singular_and_plural_artifact_counts(self):
        out, _ = self.run_cli(self.manifest)
        self.assertIn(", 1 artifact).", out)
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        extra = self.bundle / "extra.txt"
        extra.write_bytes(b"more evidence\n")
        extra.chmod(0o600)
        bundle["artifacts"].append({"path": extra.name, "sha256": hashlib.sha256(extra.read_bytes()).hexdigest()})
        self.save_manifest(bundle)
        out, _ = self.run_cli(self.manifest)
        self.assertIn(", 2 artifacts).", out)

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
        self.assertEqual(report["inputDigests"]["manifest"], hashlib.sha256(self.manifest.read_bytes()).hexdigest())
        self.assertIn(report["inputDigests"]["manifest"], md.read_text(encoding="utf-8"))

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

    def test_manifest_digest_detects_changed_bytes_with_identical_stamps(self):
        original_verify, original_stamp = verifier.verify_bundle, verifier._stamp
        bundle = evidence(dict.fromkeys(TRACKS, "pass"))
        self.save_manifest(bundle)

        def verify_then_change(*args, **kwargs):
            result = original_verify(*args, **kwargs)
            bundle["release"]["sourceCommit"] = "2" * 40
            self.save_manifest(bundle)
            return result

        with (patch.object(verifier, "verify_bundle", side_effect=verify_then_change),
              patch.object(verifier, "_stamp", side_effect=lambda info: original_stamp(info)[:-2])):
            report = self.report()
        self.assertFalse(report["verification"]["valid"])
        self.assertIn("bundle changed during verification", report["verification"]["errors"][0])
        self.assertEqual(report["adoptionDecision"], "blocked")

    def test_unrelated_sibling_creation_during_verification_preserves_readiness(self):
        sibling = self.bundle.parent / "unrelated.txt"
        original = verifier._verify_artifacts

        def verify_with_sibling_creation(*args, **kwargs):
            sibling.write_bytes(b"unrelated\n")
            return original(*args, **kwargs)

        with patch.object(verifier, "_verify_artifacts", side_effect=verify_with_sibling_creation):
            report = self.report()
        self.assertTrue(sibling.is_file())
        self.assertTrue(report["verification"]["valid"])
        self.assertEqual(report["adoptionDecision"], READY)

    def test_bundle_directory_change_after_verification_fails_closed(self):
        original = verifier.verify_bundle

        def verify_then_change(*args, **kwargs):
            result = original(*args, **kwargs)
            (self.bundle / "unlisted.txt").touch()
            return result

        with patch.object(verifier, "verify_bundle", side_effect=verify_then_change):
            report = self.report()
        self.assertFalse(report["verification"]["valid"])
        self.assertIn("bundle changed during verification", report["verification"]["errors"][0])
        self.assertEqual(report["adoptionDecision"], "blocked")

    def test_schema_change_during_verification_fails_closed(self):
        schema = self.temp / "schema.json"
        schema.write_bytes(verifier.DEFAULT_SCHEMA.read_bytes())
        original = verifier.verify_bundle

        def verify_then_change(*args, **kwargs):
            result = original(*args, **kwargs)
            self.permissive_schema()
            return result

        with patch.object(verifier, "verify_bundle", side_effect=verify_then_change):
            report = self.report(schema=schema)
        self.assertFalse(report["verification"]["valid"])
        self.assertIn("schema changed during verification", report["verification"]["errors"][0])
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

    def test_new_outputs_inside_bundle_are_rejected_even_after_failed_verification(self):
        for valid in (True, False):
            if not valid:
                self.receipt.write_bytes(b"invalid evidence\n")
            original = self.bundle_files()
            for directory in (self.bundle, self.receipt.parent):
                for flag in ("--output-md", "--output-json"):
                    with self.subTest(valid=valid, directory=directory, flag=flag):
                        _, err = self.run_cli(self.manifest, flag, directory / "report.md", status=1)
                        self.assertIn("is inside the Wave 4 evidence bundle", err)
                        self.assertEqual("SHA-256 mismatch" in err, not valid)
                        self.assertEqual(self.bundle_files(), original)

    def test_case_variant_output_paths_preserve_bundle_evidence_and_inventory(self):
        alias = self.bundle.with_name("BUNDLE")
        if not alias.is_dir():
            self.skipTest("requires a case-insensitive filesystem")
        self.assertTrue(alias.samefile(self.bundle))
        original = self.bundle_files()
        for output in (alias / RECEIPT, alias / "report.md"):
            with self.subTest(output=output):
                _, err = self.run_cli(self.manifest, "--output-md", output, status=1)
                self.assertIn("is inside the Wave 4 evidence bundle", err)
                self.assertEqual(self.bundle_files(), original)

    def test_bundle_output_protection_survives_manifest_aliases_and_missing_file(self):
        directory = self.temp / "x"
        directory.mkdir()
        directory_link = self.temp / "bundle-link"
        directory_link.symlink_to(self.bundle, target_is_directory=True)
        manifest_link = directory / "manifest-link.json"
        manifest_link.symlink_to(self.manifest)
        original = self.bundle_files()
        outside = self.temp / "report.md"
        for manifest in (directory / ".." / "bundle" / self.manifest.name, directory_link / self.manifest.name,
                         manifest_link, self.bundle / "missing-manifest.json"):
            for output in (self.receipt, self.receipt.parent / "report.json"):
                with self.subTest(manifest=manifest, output=output):
                    _, err = self.run_cli("--manifest", manifest, "--output-md", outside, "--output-json",
                                          output, status=1)
                    self.assertIn("is inside the Wave 4 evidence bundle", err)
                    self.assertEqual(self.bundle_files(), original)
                    self.assertFalse(outside.exists())

    def test_casefolded_output_collision_is_rejected_before_staging(self):
        markdown, report_json = self.temp / "report.md", self.temp / "REPORT.MD"
        for present in (False, True):
            with self.subTest(present=present):
                if present:
                    markdown.write_bytes(b"keep\n")
                with patch.object(adoption, "_stage_output") as stage:
                    _, err = self.run_cli(self.manifest, "--output-md", markdown, "--output-json", report_json,
                                          status=1)
                stage.assert_not_called()
                self.assertIn("Markdown and JSON must use distinct output files", err)
                self.assertEqual(sorted(path.name for path in self.temp.iterdir()),
                                 ["bundle", "report.md"] if present else ["bundle"])
                if present:
                    self.assertEqual(markdown.read_bytes(), b"keep\n")

    def test_unicode_normalized_output_collision_is_rejected_before_staging(self):
        markdown, report_json = self.temp / "b\u00fcndle.md", self.temp / "bu\u0308ndle.md"
        with patch.object(adoption, "_stage_output") as stage:
            _, err = self.run_cli(self.manifest, "--output-md", markdown, "--output-json", report_json, status=1)
        stage.assert_not_called()
        self.assertIn("Markdown and JSON must use distinct output files", err)
        self.assertEqual(list(self.temp.iterdir()), [self.bundle])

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

    def test_report_wrapper_isolates_python_environment_and_uses_utf8(self):
        user_base = self.temp / "userbase"
        site = Path(sysconfig.get_path("purelib", scheme=sysconfig.get_preferred_scheme("user"),
                                      vars={"userbase": str(user_base)}))
        site.mkdir(parents=True)
        (site / "usercustomize.py").write_text("raise RuntimeError('unexpected user site import')\n", encoding="utf-8")
        self.save_json(self.cases, [{**self.case("#1", "held"), "title": "Prêt à réviser"}])
        env = {**os.environ, "PYTHONUSERBASE": str(user_base), "PYTHONIOENCODING": "ascii", "PYTHONPATH": str(site)}
        out, err = self.run_cli(self.manifest, "--open-cases", self.cases, "--fail-on-blocked", shell=True, env=env)
        self.assertEqual(err, "")
        self.assertIn("Prêt à réviser", out)


if __name__ == "__main__":
    unittest.main()
