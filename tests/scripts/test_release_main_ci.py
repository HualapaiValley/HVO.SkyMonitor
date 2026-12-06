"""Offline API and workflow contracts for Release's main-push CI qualification."""

from copy import deepcopy
from dataclasses import dataclass
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from time import monotonic
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github/workflows"
LOOKUP = ROOT / "scripts/release:find-main-ci"
REQUIRED = json.loads((ROOT / "scripts/ci/release-main-ci-jobs.json").read_text())
REPO = "example/project"
SHA = "a" * 40
OTHER_SHA = "b" * 40
ACTIONS = f"repos/{REPO}/actions"
RUNS = f"{ACTIONS}/workflows/ci.yml/runs?branch=main&event=push&head_sha={SHA}&"
ATTEMPT_STARTED = "2026-12-05T23:00:00Z"
PROOF = {"reuse_ci": "1", "ci_run_id": "15", "ci_run_attempt": "2",
         "ci_run_url": f"https://github.com/{REPO}/actions/runs/15/attempts/2"}
OPTIONAL = {
    "shared-libraries": "Shared Libraries",
    "cameraagent-component": "CameraAgent Component",
    "delivery-component": "Delivery Component",
    "advisory-summary": "Advisory Summary",
    "badges": "Coverage Badges",
}


def run_record(run_id=15, number=300, attempt=2, **fields):
    return dict({"id": run_id, "run_number": number, "run_attempt": attempt,
                 "repository": {"full_name": REPO}, "head_repository": {"full_name": REPO},
                 "head_sha": SHA, "event": "push", "head_branch": "main",
                 "path": ".github/workflows/ci.yml", "status": "completed",
                 "conclusion": "success", "run_started_at": ATTEMPT_STARTED}, **fields)


def job_record(job_id, name, run=None, **fields):
    if run is None:
        run = run_record()
    return dict({"id": job_id, "name": name, "run_id": run["id"], "run_attempt": run["run_attempt"],
                 "head_sha": SHA, "status": "completed", "conclusion": "success",
                 "started_at": "2026-12-05T23:00:04Z", "completed_at": "2026-12-05T23:01:00Z"}, **fields)


def required_jobs(run=None):
    return [job_record(i, name, run) for i, name in enumerate(REQUIRED, 1)]


@dataclass(frozen=True)
class Reply:
    body: object
    status: int = 200
    exit_code: int = 0
    delay: float = 0


def page(endpoint, key, records, number=1, total=None):
    return (f"{endpoint}per_page=100&page={number}",
            {"total_count": len(records) if total is None else total, key: records})


def run_page(records, **kwargs):
    return page(RUNS, "workflow_runs", records, **kwargs)


def job_page(run, records, **kwargs):
    endpoint = f"{ACTIONS}/runs/{run['id']}/attempts/{run['run_attempt']}/jobs?"
    return page(endpoint, "jobs", records, **kwargs)


def reread(run, response=None):
    return f"{ACTIONS}/runs/{run['id']}", run if response is None else response


# gh emits the real wire format (including CRLF), with ordered endpoints and
# response/exit status controlled independently. PATH has no network client.
GH = r"""
import json
import os
from pathlib import Path
import sys
import time

fixture = Path(os.environ["FIXTURE"])
log = fixture / "calls"
i = len(log.read_text().splitlines()) if log.exists() else 0
with log.open("a") as handle:
    print(json.dumps(sys.argv[1:]), file=handle)
responses = json.loads((fixture / "replies").read_text())
if i >= len(responses):
    sys.exit(90)
status, body, exit_code, delay = responses[i]
if status:
    sys.stdout.buffer.write(f"HTTP/2.0 {status} Response\r\nContent-Type: application/json\r\n\r\n{body}".encode("utf-8"))
    sys.stdout.buffer.flush()
time.sleep(delay)
sys.exit(exit_code)
"""


class MainCiLookup(unittest.TestCase):
    def setUp(self):
        self.fixture = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.bin = self.fixture / "bin"
        self.bin.mkdir()
        for name in ("bash", "cat", "cut", "dirname", "jq", "mktemp", "rm", "sed", "timeout", "tr"):
            (self.bin / name).symlink_to(shutil.which(name))
        (self.bin / "python3").symlink_to(sys.executable)
        gh = self.bin / "gh"
        gh.write_text(f"#!{sys.executable}\n{GH}")
        gh.chmod(0o700)
        self.environment = {"PATH": str(self.bin), "GITHUB_REPOSITORY": REPO,
                            "TMPDIR": str(self.fixture), "FIXTURE": str(self.fixture)}

    def lookup(self, *requests, commit=SHA):
        log = self.fixture / "calls"
        log.unlink(missing_ok=True)
        answers = []
        for _, response in requests:
            if not isinstance(response, Reply):
                response = Reply(response)
            body = response.body if isinstance(response.body, str) else json.dumps(response.body)
            answers.append([response.status, body, response.exit_code, response.delay])
        (self.fixture / "replies").write_text(json.dumps(answers))
        result = subprocess.run([LOOKUP, commit], env=self.environment, text=True,
                                capture_output=True, timeout=55, check=True)
        log_lines = log.read_text().splitlines() if log.exists() else []
        self.assertEqual([json.loads(line) for line in log_lines],
                         [["api", "--include", endpoint] for endpoint, _ in requests], result.stderr)
        return dict(line.split("=", 1) for line in result.stdout.splitlines()), result.stderr

    def assert_miss(self, reason, *requests, **kwargs):
        outputs, diagnostics = self.lookup(*requests, **kwargs)
        self.assertEqual(outputs, {"reuse_ci": "0"}, diagnostics)
        self.assertIn("Full CI fallback:", diagnostics)
        self.assertIn(reason, diagnostics)

    def test_full_rerun_allows_skipped_lanes_and_optional_badges(self):
        run = run_record()
        jobs = required_jobs(run)
        jobs[0].update(started_at=ATTEMPT_STARTED, completed_at=ATTEMPT_STARTED)
        jobs.extend(job_record(101 + i, name, conclusion="skipped", completed_at=None)
                    for i, name in enumerate(OPTIONAL.values()) if name != "Coverage Badges")
        for extra in ([], [job_record(200, "Coverage Badges")]):
            with self.subTest(extra=extra):
                outputs, diagnostics = self.lookup(run_page([run]), job_page(run, jobs + extra), reread(run))
                self.assertEqual(outputs, PROOF)
                self.assertIn("run 15 attempt 2", diagnostics)

    def test_multiple_runs_checked_newest_first_and_independently(self):
        older = run_record()
        newer = run_record(31, 301, 3)
        outputs, diagnostics = self.lookup(run_page([older, newer]), job_page(newer, required_jobs(newer)[1:]),
                                           job_page(older, required_jobs()), reread(older))
        self.assertEqual(outputs, PROOF)
        self.assertIn("run 31 attempt 3 rejected: missing required job", diagnostics)

    def test_valid_candidate_on_page_two(self):
        run = run_record()
        rejected = [run_record(1000 + i, 400 + i, conclusion="failure") for i in range(100)]
        outputs, _ = self.lookup(run_page(rejected, total=101), run_page([run], total=101, number=2),
                                 job_page(run, required_jobs()), reread(run))
        self.assertEqual(outputs, PROOF)

    def test_job_pages_must_all_be_complete_and_unique(self):
        run = run_record()
        # Put one required job on page 2 so a first-page-only read cannot pass.
        jobs = required_jobs()
        first = jobs[:-1] + [job_record(1000 + i, f"Ancillary {i}") for i in range(101 - len(jobs))]
        first_page = job_page(run, first, total=101)
        last_page = job_page(run, jobs[-1:], total=101, number=2)
        outputs, _ = self.lookup(run_page([run]), first_page, last_page, reread(run))
        self.assertEqual(outputs, PROOF)
        for reason, last in (
            ("inconsistent total_count or page size", job_page(run, jobs[-1:], total=102, number=2)),
            ("inconsistent total_count or page size", job_page(run, [], total=101, number=2)),
            ("duplicate job ID", job_page(run, jobs[:1], total=101, number=2)),
        ):
            with self.subTest(reason=reason, last=last):
                self.assert_miss(reason, run_page([run]), first_page, last)

    def test_full_job_page_fits_tight_lookup_budget(self):
        run = run_record()
        jobs = required_jobs() + [job_record(1000 + i, f"Ancillary {i}") for i in range(100 - len(REQUIRED))]
        # Include step metadata to approximate a full GitHub API page (~280 KB).
        steps = [{"name": f"Run check {i}", "number": i, "status": "completed", "conclusion": "success",
                  "started_at": ATTEMPT_STARTED, "completed_at": "2026-12-05T23:01:00Z"}
                 for i in range(1, 17)]
        for job in jobs:
            job["steps"] = steps
        started = monotonic()
        outputs, diagnostics = self.lookup(run_page([run]), job_page(run, jobs), reread(run))
        elapsed = monotonic() - started
        self.assertEqual(outputs, PROOF, diagnostics)
        self.assertLess(elapsed, 2.0, f"100-job lookup took {elapsed:.3f} s")

    def test_unrelated_numbers_and_utf8_do_not_prevent_reuse(self):
        run = run_record()
        jobs = required_jobs() + [job_record(1000 + i, f'Ancillary "星-é" \\ {text}', metric=metric)
                                 for i, (text, metric) in enumerate((("1.0", 1.0), ("1e2", float("inf"))))]
        endpoint, page_body = job_page(run, jobs)
        outputs, diagnostics = self.lookup(run_page([run]), (endpoint, json.dumps(page_body, ensure_ascii=False)),
                                           reread(run))
        self.assertEqual(outputs, PROOF, diagnostics)

    def test_noncanonical_job_numbers_fail_closed(self):
        run = run_record()
        jobs = required_jobs()
        endpoint, page_body = job_page(run, jobs)
        for field in ("id", "run_id", "run_attempt"):
            for number in ("1.0", "1e2", "1.", "+1", "01", "-0"):
                with self.subTest(field=field, number=number):
                    invalid = json.dumps(page_body).replace(f'"{field}": {jobs[0][field]}', f'"{field}": {number}', 1)
                    self.assert_miss("not the expected answer", run_page([run]), (endpoint, invalid))

    def test_missing_or_failing_python_falls_back(self):
        python = self.bin / "python3"
        python.unlink()
        self.assert_miss("python3 is required")

        # A filter that writes a valid answer and then fails must still be rejected.
        python.write_text("#!/bin/sh\n/bin/cat\nexit 1\n")
        python.chmod(0o700)
        self.assert_miss("not the expected answer", run_page([run_record()]))

    def test_run_identity_and_result(self):
        for fields, reason in (
            ({"head_sha": OTHER_SHA}, "SHA mismatch"),
            ({"repository": {"full_name": "example/other"}}, "repository provenance mismatch"),
            ({"head_repository": {"full_name": "fork/project"}}, "repository provenance mismatch"),
            ({"path": ".github/workflows/advisory.yml"}, "workflow path mismatch"),
            ({"head_branch": "release/v1"}, "head branch is not main"),
            ({"event": "pull_request"}, "event is not push"),
            ({"event": "workflow_dispatch"}, "event is not push"),
            ({"conclusion": "failure"}, "not completed successfully"),
            ({"conclusion": "cancelled"}, "not completed successfully"),
            ({"status": "in_progress", "conclusion": None}, "not completed successfully"),
        ):
            with self.subTest(fields=fields):
                self.assert_miss(reason, run_page([run_record(**fields)]))

    def test_every_required_job_requires_one_completed_success(self):
        run = run_record()
        for index, original in enumerate(required_jobs()):
            for change, reason in (
                ("missing", "missing required job"),
                ("duplicate", "duplicate job name"),
                ("skipped", "required job did not complete successfully"),
                ("cancelled", "required job did not complete successfully"),
                ("failure", "required job did not complete successfully"),
                ("in_progress", "required job did not complete successfully"),
            ):
                with self.subTest(job=original["name"], change=change):
                    jobs = required_jobs()
                    if change == "missing":
                        del jobs[index]
                    elif change == "duplicate":
                        jobs.append(dict(original, id=500))
                    elif change == "in_progress":
                        jobs[index].update(status="in_progress", conclusion=None)
                    else:
                        jobs[index]["conclusion"] = change
                    self.assert_miss(reason, run_page([run]), job_page(run, jobs))

    def test_mixed_job_provenance_and_missing_jobs(self):
        run = run_record()
        for fields in ({"run_id": 199}, {"run_attempt": 1}, {"head_sha": OTHER_SHA}):
            with self.subTest(fields=fields):
                jobs = required_jobs()
                jobs[-1].update(fields)
                self.assert_miss("job run ID, attempt, or head SHA mismatch",
                                 run_page([run]), job_page(run, jobs))
        self.assert_miss("missing required job", run_page([run]), job_page(run, required_jobs()[:1]))
        self.assert_miss("missing required job", run_page([run]), job_page(run, []))

    def test_partial_rerun_relabels_carried_over_jobs(self):
        run = run_record()
        previous = run_record(attempt=1, run_started_at="2026-12-05T22:00:00Z")
        jobs = required_jobs(run)
        for index, job in enumerate(jobs):
            if job["name"] in ("Build", "Catalog Contracts"):
                original = job_record(job["id"], job["name"], previous,
                                      started_at="2026-12-05T22:00:04Z", completed_at="2026-12-05T22:06:00Z")
                jobs[index] = dict(original, id=100 + job["id"], run_attempt=run["run_attempt"])
        self.assert_miss('required job started before the attempt: "Build"', run_page([run]), job_page(run, jobs))

    def test_required_job_timestamps(self):
        run = run_record()
        for field in ("started_at", "completed_at"):
            for value in (None, "invalid", "2026-02-30T23:00:00Z", "2026-12-05T23:00:00+00:00"):
                with self.subTest(field=field, value=value):
                    jobs = required_jobs(run)
                    if value is None:
                        del jobs[0][field]
                    else:
                        jobs[0][field] = value
                    self.assert_miss("required job has invalid timestamps", run_page([run]), job_page(run, jobs))
        jobs = required_jobs(run)
        jobs[0]["completed_at"] = ATTEMPT_STARTED
        self.assert_miss("required job completed before it started", run_page([run]), job_page(run, jobs))

    def test_run_is_rechecked_before_proof(self):
        run = run_record()
        for fields in ({"run_attempt": 3}, {"id": 16}, {"head_sha": OTHER_SHA}, {"conclusion": "cancelled"},
                       {"head_repository": {"full_name": "fork/project"}}, {"status": "queued"},
                       {"run_started_at": "2026-12-05T23:00:01Z"}):
            with self.subTest(fields=fields):
                self.assert_miss("latest attempt or run metadata changed", run_page([run]),
                                 job_page(run, required_jobs()), reread(run, dict(run, **fields)))

    def test_empty_and_invalid_run_lists(self):
        self.assert_miss("no main-push CI run", run_page([]))
        self.assert_miss("full commit SHA", commit=SHA[:-1])
        run = run_record()
        for reason, response in (
            ("duplicate run ID or run number", run_page([run, run])),
            ("duplicate run ID or run number", run_page([run, dict(run, id=99)])),
            ("inconsistent total_count or page size", run_page([run], total=101)),
            ("inconsistent total_count or page size", run_page([run], total=0)),
            ("exceeds the 1000-record lookup limit", run_page([], total=1001)),
            ("not the expected answer", run_page([run], total=-1)),
            ("not the expected answer", run_page([run], total=1.0)),
            ("not the expected answer", run_page([dict(run, id="15")])),
            ("not the expected answer", run_page([dict(run, id=15.0)])),
            ("not the expected answer", run_page([{key: value for key, value in run.items() if key != "run_started_at"}])),
            ("not the expected answer", run_page([dict(run, run_started_at="2026-02-30T00:00:00Z")])),
        ):
            with self.subTest(reason=reason):
                self.assert_miss(reason, response)
        endpoint, _ = run_page([run])
        for number in ("1e0", "1.", "+1", "01", "-0", "NaN", "Infinity", "-Infinity"):
            with self.subTest(number=number):
                invalid = f'{{"total_count": {number}, "workflow_runs": {json.dumps([run])}}}'
                self.assert_miss("not the expected answer", (endpoint, invalid))

    def test_api_and_transport_errors_at_each_lookup_stage(self):
        run = run_record()
        requests = [run_page([run]), job_page(run, required_jobs()), reread(run)]
        for index, (endpoint, body) in enumerate(requests):
            for reply, reason in (
                (Reply('{"truncated":'), "not one JSON document"),
                (Reply("{}\n{}"), "not one JSON document"),
                (Reply({}), "not the expected answer"),
                (Reply({"message": "Unavailable"}, status=503, exit_code=1), "(503)"),
                (Reply("", status=0, exit_code=1), "no answer from GitHub"),
                (Reply(body, exit_code=1), "200, but gh failed"),
            ):
                with self.subTest(endpoint=endpoint, reply=reply, reason=reason):
                    self.assert_miss(reason, *requests[:index], (endpoint, reply))
        # Exercise the real GNU timeout, shortening only the test's wait.
        timeout = self.bin / "timeout"
        executable = timeout.resolve()
        timeout.unlink()
        timeout.write_text(f'#!/bin/bash\nexec "{executable}" "$1" "$2" 0.1s "${{@:4}}"\n')
        timeout.chmod(0o700)
        self.assert_miss("sending signal TERM", (requests[0][0], Reply(requests[0][1], delay=5)))

    def test_slow_replies_exhaust_cumulative_budget(self):
        self.environment["RELEASE_MAIN_CI_LOOKUP_BUDGET_SECONDS"] = "3"
        run = run_record()
        runs_endpoint, runs = run_page([run])
        jobs_endpoint, jobs = job_page(run, required_jobs(run))
        self.assert_miss("main CI lookup timed out",
                         (runs_endpoint, Reply(runs, delay=1.5)),
                         (jobs_endpoint, Reply(jobs, delay=2.5)))

    def test_invalid_lookup_budgets_fail_closed(self):
        for value in ("", "0", "05", "46", "999999999999999999999999", "1+1"):
            with self.subTest(value=value):
                self.environment["RELEASE_MAIN_CI_LOOKUP_BUDGET_SECONDS"] = value
                self.assert_miss("invalid main CI lookup budget")


def workflow(name):
    # BaseLoader keeps GitHub's `on` key and all Actions scalars as strings.
    return yaml.load((WORKFLOWS / name).read_text(), Loader=yaml.BaseLoader)


def needs(job):
    value = job.get("needs", [])
    return [value] if isinstance(value, str) else value


class FullCiInventory(unittest.TestCase):
    def assert_inventory(self, jobs):
        self.assertEqual(set(jobs["required"]["needs"]), set(jobs) - {"required", "badges", "advisory-summary"})
        expected = []
        for key, job in jobs.items():
            name = job.get("name", key)
            if key in OPTIONAL:
                self.assertEqual(name, OPTIONAL[key])
                continue
            matrix = job.get("strategy", {}).get("matrix")
            if matrix is None:
                expected.append(name)
            else:
                self.assertIn(key, ("unit-shards", "integration-shards"))
                self.assertEqual(set(matrix), {"shard"})
                self.assertNotIn("${{", name)
                expected.extend(f"{name} ({shard})" for shard in matrix["shard"])
        self.assertCountEqual(REQUIRED, expected)
        self.assertEqual(len(REQUIRED), len(set(REQUIRED)))

    def test_inventory_matches_entire_full_ci_graph(self):
        jobs = workflow("ci.yml")["jobs"]
        self.assert_inventory(jobs)
        for mutate in (
            lambda j: j["unit-shards"]["strategy"]["matrix"]["shard"].pop(),
            lambda j: j["integration-shards"]["strategy"]["matrix"]["shard"].append("extra"),
            lambda j: j["build"].update(name="Another name"),
            lambda j: j.update(new_job={"name": "Another gate"}),
            lambda j: j["required"]["needs"].remove("coverage"),
            lambda j: j["required"]["needs"].append("badges"),
        ):
            altered = deepcopy(jobs)
            mutate(altered)
            with self.subTest(jobs=altered.keys()), self.assertRaises(AssertionError):
                self.assert_inventory(altered)


class ReleaseGraph(unittest.TestCase):
    def setUp(self):
        self.release = workflow("release.yml")

    def assert_graph(self, release):
        self.assertEqual(set(release["on"]), {"push"})
        self.assertEqual(set(release["on"]["push"]), {"tags"})
        jobs = release["jobs"]
        dependencies = {
            "gate": [], "ci-fallback": ["gate"], "ci": ["gate", "ci-fallback"],
            "build-amd64": ["gate", "ci"], "build-arm64": ["gate", "ci"],
            "build": ["gate", "build-amd64", "build-arm64"], "draft": ["gate", "build"],
            "install-test": ["gate", "draft"], "publish": ["gate", "draft", "install-test"],
            "latest": ["gate", "draft", "publish"],
        }
        self.assertEqual({key: needs(job) for key, job in jobs.items()}, dependencies)
        conditions = {
            "ci-fallback": "needs.gate.outputs.reuse_ci != '1'",
            "ci": "${{ !failure() && !cancelled() && needs.gate.result == 'success' }}",
        }
        extra_checks = {
            "install-test": ["github.event_name == 'push'", "github.ref_type == 'tag'"],
            "latest": ["needs.publish.outputs.moved == 'true'"],
        }
        for key in ("build-amd64", "build-arm64", "build", "draft", "install-test", "publish", "latest"):
            checks = ["!cancelled()", *[f"needs.{dep}.result == 'success'" for dep in dependencies[key]],
                      *extra_checks.get(key, [])]
            conditions[key] = "${{ " + " && ".join(checks) + " }}"
        self.assertEqual({key: " ".join(job["if"].split()) for key, job in jobs.items() if "if" in job},
                         conditions)
        self.assertEqual(jobs["ci-fallback"]["uses"], "./.github/workflows/ci.yml")
        self.assertIn("workflow_call", workflow("ci.yml")["on"])
        self.assertEqual(jobs["ci-fallback"]["permissions"], {"contents": "read"})
        self.assertEqual(jobs["gate"]["permissions"], {"contents": "read", "actions": "read"})
        steps = jobs["gate"]["steps"]
        self.assertIn("./scripts/release:gate", steps[-2]["run"])
        self.assertEqual(steps[-2]["id"], "gate")
        lookup = steps[-1]
        self.assertEqual(lookup["env"], {"COMMIT": "${{ steps.gate.outputs.commit }}", "GH_TOKEN": "${{ github.token }}"})
        self.assertEqual(lookup["run"], './scripts/release:find-main-ci "$COMMIT" >> "$GITHUB_OUTPUT"')
        self.assertNotIn("if", lookup)
        self.assertNotIn("continue-on-error", lookup)
        for key in PROOF:
            self.assertEqual(jobs["gate"]["outputs"][key], f"${{{{ steps.{lookup['id']}.outputs.{key} }}}}")
        join = jobs["ci"]["steps"]
        self.assertEqual(len(join), 1)
        self.assertNotIn("if", join[0])
        self.assertEqual(join[0]["env"], {
            **{key.upper(): f"${{{{ needs.gate.outputs.{key} }}}}" for key in PROOF},
            "FALLBACK_RESULT": "${{ needs.ci-fallback.result }}",
        })
        self.assertFalse(any("continue-on-error" in job for job in jobs.values()))
        self.assertNotIn("continue-on-error", join[0])
        self.assertEqual(jobs["install-test"]["strategy"], {
            "fail-fast": "false", "matrix": {"include": [{"platform": "linux-x64"}, {"platform": "linux-arm64"}]},
        })
        self.assertEqual(jobs["publish"]["environment"], "production-release")
        self.assertEqual(jobs["publish"]["steps"][1]["run"], "./scripts/release:check-environment production-release")

    def test_release_graph_rejects_bypasses(self):
        self.assert_graph(self.release)
        for name, key, new_value in (
            ("gate", "permissions", {"contents": "write"}),
            ("ci", "needs", ["gate"]),
            ("ci-fallback", "if", "false"),
            ("build-amd64", "needs", ["gate"]),
            ("build-arm64", "needs", ["gate"]),
            ("build-amd64", "if", "needs.ci.result == 'success'"),
            ("build-arm64", "if", "${{ !cancelled() }}"),
            ("build", "needs", ["gate", "build-amd64"]),
            ("build", "needs", ["gate", "build-arm64"]),
            ("draft", "needs", ["gate", "ci"]),
            ("install-test", "needs", ["gate", "build"]),
            ("install-test", "strategy", {"matrix": {"include": [{"platform": "linux-arm64"}]}}),
            ("install-test", "strategy", {"matrix": {"include": [{"platform": "linux-x64"}]}}),
            ("publish", "needs", ["gate", "draft"]),
            ("publish", "environment", "staging"),
            ("publish", "if", "${{ always() }}"),
            ("latest", "needs", ["gate", "draft"]),
        ):
            with self.subTest(job=name, key=key, value=new_value), self.assertRaises(AssertionError):
                altered = deepcopy(self.release)
                altered["jobs"][name][key] = new_value
                self.assert_graph(altered)

    def join_result(self, outputs, fallback):
        step = self.release["jobs"]["ci"]["steps"][0]
        env = {key.upper(): outputs.get(key, "") for key in PROOF}
        env["FALLBACK_RESULT"] = fallback
        return subprocess.run(["bash", "-e", "-c", step["run"]], env=env, capture_output=True, text=True)

    def test_join_checks_every_combination_and_proof_field(self):
        cases = [PROOF, {"reuse_ci": "0"}, {},
                 *[{key: value for key, value in PROOF.items() if key != missing}
                   for missing in PROOF if missing != "reuse_ci"]]
        for outputs in cases:
            for fallback in ("success", "skipped", "failure", "cancelled", ""):
                with self.subTest(outputs=outputs, fallback=fallback):
                    result = self.join_result(outputs, fallback)
                    expected = ((outputs == PROOF and fallback == "skipped") or
                                (outputs.get("reuse_ci") != "1" and fallback == "success"))
                    self.assertEqual(result.returncode == 0, expected, result.stdout + result.stderr)

    def release_route(self, gate, outputs, fallback_outcome, *,
                      failures=(), approved=False, cancelled=False, moved=False):
        # Model GitHub's implicit success() over ancestors, including skipped jobs
        # beyond a successful join (actions/runner#2205). Execute the real join step.
        self.assert_graph(self.release)
        jobs = self.release["jobs"]
        results = {"gate": gate}
        ancestors = {"gate": set()}
        for key, job in jobs.items():
            if key == "gate":
                continue
            dependencies = needs(job)
            ancestors[key] = set(dependencies).union(*(ancestors[dependency] for dependency in dependencies))
            if key == "ci":
                if gate == "success" and not cancelled and not any(
                    results[ancestor] in ("failure", "cancelled") for ancestor in ancestors[key]
                ):
                    result = self.join_result(outputs, results["ci-fallback"])
                    results[key] = "failure" if result.returncode else "success"
                else:
                    results[key] = "skipped"
            elif cancelled or any(
                results[dependency] != "success"
                for dependency in (dependencies if "!cancelled()" in job["if"] else ancestors[key])
            ):
                results[key] = "skipped"
            elif key == "ci-fallback":
                results[key] = "skipped" if outputs.get("reuse_ci") == "1" else fallback_outcome
            elif key == "install-test":
                for shard in job["strategy"]["matrix"]["include"]:
                    platform = shard["platform"]
                    results[platform] = "failure" if platform in failures else "success"
                results[key] = "failure" if any(results[p["platform"]] == "failure"
                                                for p in job["strategy"]["matrix"]["include"]) else "success"
            elif key == "publish" and not approved:
                results[key] = "waiting for approval"
            elif key == "latest" and not moved:
                results[key] = "skipped"
            else:
                results[key] = "failure" if key in failures else "success"
        return results

    def test_reuse_and_fallback_reach_both_images_and_wait_for_approval(self):
        for outputs, expected_fallback in ((PROOF, "skipped"), ({}, "success"), ({"reuse_ci": "0"}, "success")):
            with self.subTest(outputs=outputs):
                route = self.release_route("success", outputs, "success")
                self.assertEqual(route["ci-fallback"], expected_fallback)
                for key in ("ci", "build-amd64", "build-arm64", "build", "draft", "linux-x64", "linux-arm64", "install-test"):
                    self.assertEqual(route[key], "success", key)
                self.assertEqual(route["publish"], "waiting for approval")
                self.assertEqual(route["latest"], "skipped")
                published = self.release_route("success", outputs, "success", approved=True)
                self.assertEqual(published["publish"], "success")
                self.assertEqual(published["latest"], "skipped")
                promoted = self.release_route("success", outputs, "success", approved=True, moved=True)
                self.assertEqual(promoted["latest"], "success")

    def test_gate_or_unverified_fallback_blocks_the_entire_release_chain(self):
        for gate, outputs, fallback in (
            ("failure", PROOF, "success"), ("cancelled", PROOF, "success"), ("skipped", PROOF, "success"),
            ("success", {}, "failure"), ("success", {}, "cancelled"), ("success", {}, "skipped"),
            ("success", {"reuse_ci": "1"}, "success"),
        ):
            with self.subTest(gate=gate, outputs=outputs, fallback=fallback):
                route = self.release_route(gate, outputs, fallback, approved=True)
                self.assertNotEqual(route["ci"], "success")
                for key in ("build-amd64", "build-arm64", "build", "draft", "install-test", "publish", "latest"):
                    self.assertEqual(route[key], "skipped", key)
        cancelled = self.release_route("success", PROOF, "success", approved=True, cancelled=True)
        self.assertTrue(all(result == "skipped" for key, result in cancelled.items() if key != "gate"))

    def test_failed_image_draft_or_install_platform_blocks_publication(self):
        for job in ("build-amd64", "build-arm64", "draft", "linux-x64", "linux-arm64"):
            with self.subTest(job=job):
                route = self.release_route("success", PROOF, "success", failures=(job,), approved=True)
                self.assertEqual(route.get(job, "skipped"), "failure")
                self.assertEqual(route["publish"], "skipped")


if __name__ == "__main__":
    unittest.main()
