"""Offline CLI contracts for the merge-group, migration, and review helpers."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
MERGE_GROUP = ROOT / "scripts/ci:merge-group-success"
MIGRATION = ROOT / "scripts/ci:canonical-migration"
REVIEW = ROOT / "scripts/review:v1"
MIGRATIONS = Path("src/HVO.SkyMonitor.CameraAgent/Data/Migrations")
REPOSITORY = "Example-org/SkyMonitor.tools_v1"
SHA = "a" * 40
BRANCH = "development/v1"
QUEUE_PREFIX = f"gh-readonly-queue/{BRANCH}/"
TRACKING_REF = f"refs/remotes/origin/{BRANCH}"
PR_URL = f"https://github.com/{REPOSITORY}/pull/42"
WORKFLOW_RUN = {
    "id": 42,
    "run_attempt": 3,
    "head_sha": SHA,
    "event": "merge_group",
    "status": "completed",
    "conclusion": "success",
    "path": ".github/workflows/development-v1.yml",
    "head_branch": f"{QUEUE_PREFIX}pr-17-{'b' * 40}",
}
REUSE_JOBS = (
    "Development v1 / Wave 4 Contracts",
    "Development v1 / Secret History",
    "Development v1 / Secret Scan Contract",
    "Development v1 / Release Scripts",
    "Development v1 / Preflight",
    "Development v1 / Build and Unit",
)

GH_STUB = """#!/usr/bin/env python3
import json
import os
import sys

endpoint = next((arg for arg in sys.argv[1:] if arg.startswith("repos/")), "")
jobs = endpoint.endswith("/jobs")
with open(os.environ["STUB_GH_CALL"] + (".jobs" if jobs else ""), "w") as log:
    json.dump(sys.argv[1:], log)
status = int(os.environ["STUB_JOBS_EXIT" if jobs else "STUB_GH_EXIT"])
response = os.environ["STUB_JOB_RESPONSE" if jobs else "STUB_RESPONSE"]
if jobs and not response:
    run, attempt = endpoint.split("/")[5:8:2]
    names = json.loads(os.environ["STUB_REUSE_JOBS"])
    jobs = [{"id": i, "name": name, "run_id": int(run), "run_attempt": int(attempt),
             "head_sha": "a" * 40, "status": "completed", "conclusion": "success"}
            for i, name in enumerate(names, 1)]
    response = json.dumps([{"total_count": len(jobs), "jobs": jobs}])
sys.stdout.write(response)
if status:
    print("simulated gh failure", file=sys.stderr)
sys.exit(status)
"""

TIMEOUT_STUB = """#!/usr/bin/env python3
import json
import os
import sys

args = sys.argv[1:]
with open(os.environ["STUB_TIMEOUT_CALL"] + (".jobs" if any(arg.endswith("/jobs") for arg in args) else ""), "w") as log:
    json.dump(args, log)
if args[:3] != ["--kill-after=5s", "20s", "gh"]:
    sys.exit("unexpected timeout invocation")
status = int(os.environ["STUB_TIMEOUT_EXIT"])
if status:
    sys.stdout.write(os.environ["STUB_RESPONSE"])
    sys.exit(status)
os.execvp("gh", args[2:])
"""


def page(*runs):
    return {"workflow_runs": runs}


class OfflineFixture(unittest.TestCase):
    def setUp(self):
        self.work = Path(tempfile.mkdtemp(prefix="guards-"))
        self.addCleanup(shutil.rmtree, self.work)
        bin_dir = self.work / "bin"
        bin_dir.mkdir()
        for name, source in (("gh", GH_STUB), ("timeout", TIMEOUT_STUB)):
            stub = bin_dir / name
            stub.write_text(source, encoding="utf-8")
            stub.chmod(0o700)
        self.gh_call = self.work / "gh.json"
        self.timeout_call = self.work / "timeout.json"
        self.git_trace = self.work / "git.trace"
        decoy = self.work / "decoy"
        (decoy / "scripts").mkdir(parents=True)
        self.env = {
            "PATH": os.pathsep.join((str(bin_dir), os.environ["PATH"])),
            "TMPDIR": tempfile.gettempdir(),
            "CDPATH": str(decoy),
            "LC_ALL": "C",
            "GIT_CONFIG_GLOBAL": os.devnull,
            "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_ALLOW_PROTOCOL": "",
        }

    def invoke(self, script, *args, cwd=None, response="", gh_exit=0, timeout_exit=0,
               job_response="", jobs_exit=0):
        for log in (self.gh_call, self.timeout_call, self.git_trace,
                    Path(f"{self.gh_call}.jobs"), Path(f"{self.timeout_call}.jobs")):
            log.unlink(missing_ok=True)
        env = dict(
            self.env,
            STUB_RESPONSE=response,
            STUB_JOB_RESPONSE=job_response,
            STUB_JOBS_EXIT=str(jobs_exit),
            STUB_REUSE_JOBS=json.dumps(REUSE_JOBS),
            STUB_GH_EXIT=str(gh_exit),
            STUB_TIMEOUT_EXIT=str(timeout_exit),
            STUB_GH_CALL=str(self.gh_call),
            STUB_TIMEOUT_CALL=str(self.timeout_call),
            GIT_TRACE=str(self.git_trace),
        )
        return subprocess.run(
            [str(script), *args], cwd=cwd or self.work, env=env,
            stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=10,
        )

    def assert_success(self, result, stdout):
        self.assertEqual(result.returncode, 0, result)
        self.assertEqual(result.stdout, stdout)
        self.assertEqual(result.stderr, "")

    def assert_failure(self, result, status=None, stderr=None):
        if status is None:
            self.assertNotEqual(result.returncode, 0, result)
        else:
            self.assertEqual(result.returncode, status, result)
        self.assertEqual(result.stdout, "")
        if stderr is not None:
            self.assertIn(stderr, result.stderr)


class MergeGroupTests(OfflineFixture):
    def lookup(self, pages, **kwargs):
        response = pages if isinstance(pages, str) else json.dumps(pages)
        return self.invoke(MERGE_GROUP, REPOSITORY, SHA, response=response, **kwargs)

    def test_exact_match_uses_bounded_paginated_workflow_query(self):
        self.assert_success(self.lookup([page(WORKFLOW_RUN)]), "42\n")
        expected = [
            "api", "--method", "GET", "--paginate", "--slurp",
            f"repos/{REPOSITORY}/actions/workflows/development-v1.yml/runs",
            "-f", "event=merge_group", "-f", f"head_sha={SHA}", "-F", "per_page=100",
        ]
        self.assertEqual(json.loads(self.gh_call.read_text()), expected)
        self.assertEqual(
            json.loads(self.timeout_call.read_text()), ["--kill-after=5s", "20s", "gh", *expected],
        )
        expected = [
            "api", "--method", "GET", "--paginate", "--slurp",
            f"repos/{REPOSITORY}/actions/runs/42/attempts/3/jobs", "-F", "per_page=100",
        ]
        self.assertEqual(json.loads(Path(f"{self.gh_call}.jobs").read_text()), expected)
        self.assertEqual(json.loads(Path(f"{self.timeout_call}.jobs").read_text()),
                         ["--kill-after=5s", "20s", "gh", *expected])

    def test_maximum_matching_id_across_pages(self):
        self.assert_success(self.lookup([
            page(dict(WORKFLOW_RUN, id=99), dict(WORKFLOW_RUN, id=101, event="push")),
            page(),
            page(dict(WORKFLOW_RUN, id=100), WORKFLOW_RUN),
        ]), "100\n")

    def test_empty_workflow_run_lists_return_no_id(self):
        self.assert_success(self.lookup([page()]), "")

    def test_each_mismatch_returns_no_id(self):
        for field, value in (
            ("head_sha", "c" * 40), ("event", "push"), ("event", "pull_request"),
            ("status", "in_progress"), ("status", None),
            ("conclusion", "failure"), ("conclusion", None),
            ("path", ".github/workflows/ci.yml"),
            ("head_branch", "gh-readonly-queue/development/v10/pr-17"),
            ("head_branch", QUEUE_PREFIX), ("head_branch", None),
        ):
            with self.subTest(field=field, value=value):
                self.assert_success(self.lookup([page(dict(WORKFLOW_RUN, **{field: value}))]), "")
                self.assertFalse(Path(f"{self.gh_call}.jobs").exists())

    def successful_jobs(self):
        return [
            dict(id=index, name=name, run_id=42, run_attempt=3, head_sha=SHA,
                 status="completed", conclusion="success")
            for index, name in enumerate(REUSE_JOBS, 1)
        ]

    def lookup_jobs(self, *job_pages, **kwargs):
        return self.lookup([page(WORKFLOW_RUN)], job_response=json.dumps(job_pages), **kwargs)

    def test_all_named_jobs_must_succeed_once(self):
        for index, job in enumerate(self.successful_jobs()):
            for conclusion in ("missing", "failure", "cancelled", "skipped", "duplicate"):
                with self.subTest(job=job["name"], conclusion=conclusion):
                    jobs = self.successful_jobs()
                    if conclusion == "missing":
                        del jobs[index]
                    elif conclusion == "duplicate":
                        jobs.append(dict(job, id=100))
                    else:
                        jobs[index]["conclusion"] = conclusion
                    self.assert_success(self.lookup_jobs(dict(total_count=len(jobs), jobs=jobs)), "")

    def test_forged_or_partial_job_pages_never_return_receipt(self):
        jobs = self.successful_jobs()
        good = dict(total_count=len(jobs), jobs=jobs)
        first = dict(good, jobs=jobs[:1])
        second = dict(good, jobs=jobs[1:])
        self.assert_success(self.lookup_jobs(first, second), "42\n")
        for label, pages in (
            ("truncated pagination", [first]),
            ("wrong SHA", [dict(good, jobs=[dict(jobs[0], head_sha="b" * 40), *jobs[1:]])]),
            ("wrong run", [dict(good, jobs=[dict(jobs[0], run_id=43), *jobs[1:]])]),
            ("wrong attempt", [dict(good, jobs=[dict(jobs[0], run_attempt=2), *jobs[1:]])]),
            ("malformed second page", [first, None]),
        ):
            with self.subTest(label=label):
                self.assert_failure(self.lookup_jobs(*pages), stderr="Development v1 workflow jobs response")
        self.assert_failure(self.lookup_jobs(good, jobs_exit=17), 17, "simulated gh failure")

    def test_malformed_page_or_document_never_returns_prior_match(self):
        good_page = page(WORKFLOW_RUN)
        for response in (
            "", " \n", '{"workflow_runs":[', [], good_page,
            [good_page, None], [good_page, {}], [good_page, {"workflow_runs": {}}],
            [good_page, page(None)], json.dumps([good_page]) + "\n[]",
        ):
            with self.subTest(response=response):
                self.assert_failure(self.lookup(response))

    def test_malformed_workflow_run_fields_never_return_prior_match(self):
        malformed = [
            (field, {key: value for key, value in WORKFLOW_RUN.items() if key != field})
            for field in WORKFLOW_RUN
        ]
        for field, value in (
            ("id", "42"), ("id", -1), ("id", 0), ("id", 42.5), ("id", 1e100),
            ("id", 10000000000000000000), ("head_sha", "z" * 40), ("head_sha", []),
            ("event", []), ("status", False), ("conclusion", 3), ("path", ""),
            ("head_branch", {}), ("head_branch", QUEUE_PREFIX + "branch\nother"),
        ):
            malformed.append((field, dict(WORKFLOW_RUN, **{field: value})))
        for field, run in malformed:
            with self.subTest(field=field, value=run.get(field, "<missing>")):
                self.assert_failure(
                    self.lookup([page(WORKFLOW_RUN), page(run)]),
                    stderr="Invalid Development v1 workflow runs response",
                )

    def test_failed_or_timed_out_read_discards_stdout(self):
        self.assert_failure(
            self.lookup([page(WORKFLOW_RUN)], gh_exit=17), 17, "simulated gh failure",
        )
        self.assertTrue(self.gh_call.exists())
        self.assert_failure(self.lookup([page(WORKFLOW_RUN)], timeout_exit=124), 124)
        self.assertTrue(self.timeout_call.exists())
        self.assertFalse(self.gh_call.exists())

    def test_argument_validation_precedes_the_lookup(self):
        for args in ((), (REPOSITORY,), (REPOSITORY, SHA, "extra")):
            with self.subTest(args=args):
                self.assert_failure(self.invoke(MERGE_GROUP, *args), 2, "Usage:")
                self.assertFalse(self.timeout_call.exists())
                self.assertFalse(self.gh_call.exists())

    def test_invalid_repository_cannot_reach_the_api(self):
        for repo in (
            "", "repo", "/repo", "owner/", "owner/repo/extra", "owner/repo?x=1",
            "owner/repo#fragment", "owner/repo%2fextra", "owner/.", "owner/..", "../repo",
        ):
            with self.subTest(repo=repo):
                self.assert_failure(self.invoke(MERGE_GROUP, repo, SHA), 2, "Usage:")
                self.assertFalse(self.timeout_call.exists())
                self.assertFalse(self.gh_call.exists())

    def test_sha_must_be_full_lowercase_hex_before_lookup(self):
        for sha in ("", SHA[:-1], SHA.upper(), "g" * 40):
            with self.subTest(sha=sha):
                self.assert_failure(self.invoke(MERGE_GROUP, REPOSITORY, sha), 1)
                self.assertFalse(self.timeout_call.exists())
                self.assertFalse(self.gh_call.exists())


class MigrationTests(OfflineFixture):
    def setUp(self):
        super().setUp()
        self.checkout = self.work / "checkout"
        self.script = self.checkout / "scripts" / MIGRATION.name
        self.script.parent.mkdir(parents=True)
        shutil.copy2(MIGRATION, self.script)
        self.migrations = self.checkout / MIGRATIONS
        self.migrations.mkdir(parents=True)
        self.canonical = "20260101000000_Initial.cs"
        self.designer = "20260101000000_Initial.Designer.cs"

    def test_real_checkout_has_one_canonical_migration(self):
        result = self.invoke(MIGRATION, "cameraagent")
        self.assertEqual(result.returncode, 0, result)
        self.assertEqual(result.stderr, "")
        prefix = "Canonical cameraagent migration: "
        self.assertTrue(result.stdout.startswith(prefix), result)
        path = Path(result.stdout[len(prefix):].rstrip("\n"))
        self.assertEqual(path.parent, MIGRATIONS)
        self.assertTrue(path.match("20*_*.cs"))
        self.assertFalse(path.name.endswith(".Designer.cs"))
        self.assertTrue((ROOT / path).is_file())

    def test_canonical_migration_excludes_designer_snapshot_and_other_names(self):
        for name in (self.canonical, self.designer, "ContextModelSnapshot.cs", "Notes.cs"):
            (self.migrations / name).touch()
        self.assert_success(
            self.invoke(self.script, "cameraagent"),
            f"Canonical cameraagent migration: {MIGRATIONS / self.canonical}\n",
        )

    def test_relative_invocation_ignores_cdpath(self):
        (self.migrations / self.canonical).touch()
        self.assert_success(
            self.invoke(Path("scripts") / MIGRATION.name, "cameraagent", cwd=self.checkout),
            f"Canonical cameraagent migration: {MIGRATIONS / self.canonical}\n",
        )

    def test_exact_argument_count_and_active_host(self):
        (self.migrations / self.canonical).touch()
        for args in ((), ("logichost",), ("cameraagent", "extra")):
            with self.subTest(args=args):
                self.assert_failure(self.invoke(self.script, *args), 2, "Usage:")

    def test_missing_migrations_directory_is_rejected(self):
        self.migrations.rmdir()
        self.assert_failure(
            self.invoke(self.script, "cameraagent"), 1, f"migrations directory at {MIGRATIONS}",
        )

    def test_symlinked_migrations_directory_is_rejected(self):
        self.migrations.rmdir()
        external = self.work / "external"
        external.mkdir()
        (external / self.canonical).touch()
        self.migrations.symlink_to(external, target_is_directory=True)
        self.assert_failure(
            self.invoke(self.script, "cameraagent"), 1, f"migrations directory at {MIGRATIONS}",
        )

    def test_matching_symlink_or_non_regular_entry_is_rejected(self):
        outside = self.work / "outside.cs"
        outside.touch()
        path = self.migrations / self.canonical
        for kind, create in (
            ("symlink", lambda: path.symlink_to(outside)),
            ("dangling symlink", lambda: path.symlink_to(self.work / "absent.cs")),
            ("directory", path.mkdir), ("FIFO", lambda: os.mkfifo(path)),
        ):
            with self.subTest(kind=kind):
                create()
                result = self.invoke(self.script, "cameraagent")
                if kind == "directory":
                    path.rmdir()
                else:
                    path.unlink()
                self.assert_failure(result, 1, f"migration file at {MIGRATIONS / path.name}")

    def test_matching_designer_symlink_is_rejected(self):
        (self.migrations / self.canonical).touch()
        (self.migrations / self.designer).symlink_to(self.canonical)
        self.assert_failure(
            self.invoke(self.script, "cameraagent"), 1, f"migration file at {MIGRATIONS / self.designer}",
        )

    def test_zero_migrations_reports_count_without_empty_bullet(self):
        (self.migrations / self.designer).touch()
        result = self.invoke(self.script, "cameraagent")
        self.assert_failure(result, 1)
        self.assertEqual(
            result.stderr, f"Expected one canonical cameraagent migration in {MIGRATIONS}; found 0\n",
        )

    def test_multiple_migrations_lists_each_source(self):
        second = "20260102000000_Second.cs"
        for name in (second, self.designer, self.canonical):
            (self.migrations / name).touch()
        result = self.invoke(self.script, "cameraagent")
        self.assert_failure(result, 1)
        self.assertEqual(
            result.stderr,
            f"Expected one canonical cameraagent migration in {MIGRATIONS}; found 2\n"
            f"- {MIGRATIONS / self.canonical}\n- {MIGRATIONS / second}\n",
        )


class ReviewTests(OfflineFixture):
    def setUp(self):
        super().setUp()
        self.git_env = dict(
            self.env,
            GIT_AUTHOR_NAME="Fixture",
            GIT_AUTHOR_EMAIL="fixture@example.invalid",
            GIT_AUTHOR_DATE="2026-01-01T00:00:00Z",
            GIT_COMMITTER_NAME="Fixture",
            GIT_COMMITTER_EMAIL="fixture@example.invalid",
            GIT_COMMITTER_DATE="2026-01-01T00:00:00Z",
        )
        self.git("init", "-q", "--object-format=sha1", "--template=")
        self.tree = self.git("mktree")
        self.recorded_base = self.commit("recorded base")
        self.merge_base = self.commit("common ancestor", self.recorded_base)
        self.remote_tip = self.commit("current target tip", self.merge_base)
        self.previous = self.commit("previous reviewed head", self.merge_base)
        self.head = self.commit("current head", self.previous)
        self.git("update-ref", TRACKING_REF, self.remote_tip)
        self.pr = {
            "number": 42, "url": PR_URL, "baseRefName": BRANCH,
            "baseRefOid": self.recorded_base, "headRefOid": self.head,
            "isDraft": True, "title": "Fixture PR",
        }

    def git(self, *args):
        return subprocess.run(
            ["git", *args], cwd=self.work, env=self.git_env, input="",
            capture_output=True, text=True, check=True, timeout=10,
        ).stdout.strip()

    def commit(self, message, parent=None):
        parents = ["-p", parent] if parent else []
        return self.git("commit-tree", self.tree, *parents, "-m", message)

    def review(self, *args, response=None, **kwargs):
        if response is None:
            response = json.dumps(self.pr)
        return self.invoke(REVIEW, *args, response=response, **kwargs)

    def assert_no_merge_base(self):
        if self.git_trace.exists():
            self.assertNotIn("git merge-base ", self.git_trace.read_text())

    def test_request_uses_remote_tracking_tip_and_prints_recorded_base(self):
        result = self.review("request", "42")
        self.assertEqual(result.returncode, 0, result)
        self.assertEqual(result.stderr, "")
        self.assertTrue(result.stdout.startswith("## Review Request\n"))
        self.assertIn(f"Review ID: `PR-42-R0-{self.head[:8]}`\n", result.stdout)
        self.assertIn(
            f"PR: {PR_URL}\nBase branch: `{BRANCH}`\nBase SHA: `{self.recorded_base}`\n"
            f"Current head: `{self.head}`\nExact range: `{self.merge_base}..{self.head}`\n",
            result.stdout,
        )
        self.assertEqual(json.loads(self.gh_call.read_text()), [
            "pr", "view", "42", "--json", "number,url,baseRefName,baseRefOid,headRefOid,isDraft,title",
        ])

    def test_request_ignores_a_tag_with_the_remote_shorthand_name(self):
        self.git("update-ref", f"refs/tags/origin/{BRANCH}", self.head)
        result = self.review("request", "42")
        self.assertEqual(result.returncode, 0, result)
        self.assertIn(f"Exact range: `{self.merge_base}..{self.head}`\n", result.stdout)
        self.assertEqual(result.stderr, "")

    def test_correction_uses_previous_ancestor_range(self):
        for previous in (self.previous, self.previous.upper(), self.head):
            with self.subTest(previous=previous):
                result = self.review("correction", "42", previous)
                self.assertEqual(result.returncode, 0, result)
                self.assertEqual(result.stderr, "")
                self.assertTrue(result.stdout.startswith("## Correction Review Request\n"))
                self.assertIn(
                    f"Previous reviewed head: `{previous}`\nCurrent head: `{self.head}`\n"
                    f"Exact range: `{previous}..{self.head}`\n", result.stdout,
                )

    def test_correction_rejects_a_non_ancestor(self):
        self.assert_failure(
            self.review("correction", "42", self.remote_tip), 1,
            "Previous reviewed head is not an ancestor of current head.",
        )

    def test_correction_propagates_a_missing_previous_commit(self):
        result = self.review("correction", "42", SHA)
        self.assert_failure(result, 128)
        self.assertIn(SHA, result.stderr)
        self.assertNotIn("not an ancestor", result.stderr)

    def test_converged_accepts_a_positive_decimal_pr_and_enterprise_url(self):
        self.pr["url"] = f"https://git.example.invalid:8443/{REPOSITORY}/pull/42"
        result = self.review("converged", "0042")
        self.assertEqual(result.returncode, 0, result)
        self.assertEqual(result.stderr, "")
        self.assertTrue(result.stdout.startswith("## Review Converged\n"))
        self.assertIn(f"Reviewed head: `{self.head}`\n", result.stdout)
        self.assertIn("Current PR head matches the reviewed head.\n", result.stdout)
        self.assertEqual(json.loads(self.gh_call.read_text())[:3], ["pr", "view", "0042"])

    def test_invalid_mode_pr_count_or_previous_sha_fails_before_gh(self):
        for args in (
            (), ("request",), ("unknown", "42"), ("request", "0"), ("converged", "000"),
            ("request", "-1"), ("request", "4.2"), ("request", "42", "extra"),
            ("converged", "42", "extra"), ("correction", "42"),
            ("correction", "42", self.previous, "extra"), ("correction", "42", "HEAD"),
        ):
            with self.subTest(args=args):
                self.assert_failure(self.review(*args), 2, "Usage:")
                self.assertFalse(self.gh_call.exists())
                self.assert_no_merge_base()

    def test_bad_json_and_multiple_documents_fail_before_git(self):
        for response in ("", "{", "null", "[]", json.dumps(self.pr) + "\n" + json.dumps(self.pr)):
            with self.subTest(response=response):
                self.assert_failure(self.review("request", "42", response=response))
                self.assert_no_merge_base()

    def test_missing_or_malformed_pr_fields_fail_before_git(self):
        fields = ("number", "url", "baseRefName", "baseRefOid", "headRefOid")
        invalid = [
            (field, {key: value for key, value in self.pr.items() if key != field})
            for field in fields
        ]
        for field, value in (
            ("number", "42"), ("number", 0), ("number", 42.5), ("number", 43),
            ("url", []), ("url", "invalid"), ("url", PR_URL + "\ntext"),
            ("url", PR_URL.removesuffix("42") + "43"),
            ("baseRefName", []), ("baseRefName", ""), ("baseRefName", BRANCH + "\0"),
            ("baseRefOid", 42), ("baseRefOid", "bad"), ("baseRefOid", self.recorded_base + "\n"),
            ("headRefOid", "--is-ancestor"), ("headRefOid", self.head[:8]),
        ):
            invalid.append((field, dict(self.pr, **{field: value})))
        for field, values in invalid:
            with self.subTest(field=field, value=values.get(field, "<missing>")):
                self.assert_failure(
                    self.review("request", "42", response=json.dumps(values)),
                    stderr="Invalid gh pr view response",
                )
                self.assert_no_merge_base()

    def test_revision_expression_cannot_be_used_as_the_base_branch(self):
        self.pr["baseRefName"] = BRANCH + "^"
        self.assert_failure(self.review("request", "42"), 1, "Invalid PR base branch")
        self.assert_no_merge_base()

    def test_missing_tracking_ref_cannot_be_replaced_by_a_local_branch_or_tag(self):
        self.git("update-ref", "-d", TRACKING_REF)
        self.git("update-ref", f"refs/heads/origin/{BRANCH}", self.remote_tip)
        self.git("update-ref", f"refs/tags/{TRACKING_REF}", self.remote_tip)
        self.assert_failure(
            self.review("request", "42"), 1, f"Missing local remote-tracking ref: {TRACKING_REF}",
        )
        self.assert_no_merge_base()

    def test_missing_head_commit_fails_without_review_output(self):
        self.pr["headRefOid"] = SHA
        self.assert_failure(self.review("converged", "42"), 128, SHA)

    def test_gh_failure_discards_pr_json(self):
        self.assert_failure(self.review("request", "42", gh_exit=17), 17, "simulated gh failure")
        self.assert_no_merge_base()


if __name__ == "__main__":
    unittest.main()
