"""Exercise Required CI's CLI contract without running any of its gates."""

import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
REQUIRE = SCRIPTS / "ci:require"
LAUNCHER = SCRIPTS / "test:ci-require"

REDUCED_PLAN = {
    "mode": "reduced",
    "complete": "false",
    "shared": "false",
    "cameraagent": "false",
    "delivery": "false",
    "deployment": "false",
    "catalog_recipe": "false",
}
COMPLETE_PLAN = dict(
    REDUCED_PLAN, mode="full", complete="true", shared="true", cameraagent="true", delivery="true"
)
NON_PR_PLAN = dict(COMPLETE_PLAN, deployment="true", catalog_recipe="true")
SHARED_PLAN = dict(COMPLETE_PLAN, complete="false")
CAMERA_PLAN = dict(REDUCED_PLAN, mode="full", cameraagent="true")

REDUCED_RESULTS = {
    "changes": "success",
    "quality": "success",
    "catalog-contracts": "skipped",
    "catalog-reproducibility": "skipped",
    "deployment-contracts": "skipped",
    "build": "skipped",
    "architecture": "skipped",
    "coverage-policy": "skipped",
    "migrations-cameraagent": "skipped",
    "unit-shards": "skipped",
    "unit": "skipped",
    "integration-shards": "skipped",
    "integration": "skipped",
    "coverage": "skipped",
    "shared-libraries": "skipped",
    "cameraagent-component": "skipped",
    "delivery-component": "skipped",
}
COMPONENT_JOBS = ("shared-libraries", "cameraagent-component", "delivery-component")


def succeeded(results, *jobs):
    return {**results, **dict.fromkeys(jobs, "success")}


FULL_RESULTS = succeeded(
    REDUCED_RESULTS, "catalog-contracts", "build", "architecture", "coverage-policy", "migrations-cameraagent"
)
COMPLETE_RESULTS = succeeded(FULL_RESULTS, "unit-shards", "unit", "integration-shards", "integration", "coverage")
NON_PR_RESULTS = succeeded(COMPLETE_RESULTS, "catalog-reproducibility", "deployment-contracts")
SHARED_RESULTS = succeeded(FULL_RESULTS, *COMPONENT_JOBS)
CAMERA_RESULTS = succeeded(FULL_RESULTS, "cameraagent-component")

# Accept only the flags needed by ci:require, and read through the end of stdin.
GREP = """\
[ "$#" -eq 3 ] && [ "$1" = -Fx ] && [ "$2" = -- ] || exit 2
status=1
while IFS= read -r line; do
    if [ "$line" = "$3" ]; then
        printf '%s\\n' "$line"
        status=0
    fi
done
exit "$status"
"""


def pairs(mapping):
    if isinstance(mapping, str):
        return mapping
    return " ".join(f"{key}={value}" for key, value in mapping.items())


def gate_report(results, expected):
    return " ".join(f"{job}={results[job]}(expected {value})" for job, value in expected.items())


class RequiredCITests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.cwd = self.root / "caller workspace"
        self.cwd.mkdir()
        self.bin = self.root / "stub tools"
        self.bin.mkdir()
        bash = shutil.which("bash")
        self.assertIsNotNone(bash, "Bash must be on PATH")
        (self.bin / "bash").symlink_to(Path(bash).resolve())
        self.env = {"PATH": str(self.bin), "HOME": str(self.root), "LC_ALL": "C"}
        self.stub("grep", GREP)

    def stub(self, tool, body):
        path = self.bin / tool
        path.write_text("#!/bin/sh\n" + body, encoding="utf-8")
        path.chmod(0o755)

    def run_script(self, command, *args, **env):
        return subprocess.run(
            [command, *args], cwd=self.cwd, env={**self.env, **env},
            capture_output=True, text=True, encoding="utf-8", timeout=10,
        )

    def assert_accepted(self, event, plan, results, *, expected=None, **env):
        if expected is None:
            expected = results
        outcome = self.run_script(REQUIRE, event, pairs(plan), pairs(results), **env)
        self.assertEqual(0, outcome.returncode, outcome.stderr)
        self.assertEqual("", outcome.stderr)
        self.assertEqual(
            f"Required CI accepted the current head: event={event} plan={pairs(plan)}\n"
            f"Gate results: {gate_report(expected, expected)}\n",
            outcome.stdout,
        )

    def assert_rejection(self, outcome, reason, event, plan, results):
        self.assertEqual(1, outcome.returncode, outcome)
        self.assertEqual("", outcome.stdout)
        self.assertEqual(
            f"Required CI rejected the current head: {reason}\n"
            f"Event: {event}\nPlan: {plan}\nResults: {results}\n",
            outcome.stderr,
        )

    def assert_rejected(self, reason, *, event="pull_request", plan=REDUCED_PLAN, results=REDUCED_RESULTS, **env):
        args = event, pairs(plan), pairs(results)
        self.assert_rejection(self.run_script(REQUIRE, *args, **env), reason, *args)

    def test_accepts_pull_request_plans(self):
        cases = (
            (REDUCED_PLAN, REDUCED_RESULTS),
            (dict(REDUCED_PLAN, catalog_recipe="true"), REDUCED_RESULTS),
            (COMPLETE_PLAN, COMPLETE_RESULTS),
            (dict(COMPLETE_PLAN, catalog_recipe="true"), succeeded(COMPLETE_RESULTS, "catalog-reproducibility")),
            (NON_PR_PLAN, NON_PR_RESULTS),
            (CAMERA_PLAN, CAMERA_RESULTS),
            (dict(CAMERA_PLAN, catalog_recipe="true"), succeeded(CAMERA_RESULTS, "catalog-reproducibility")),
            (dict(REDUCED_PLAN, mode="full", delivery="true", deployment="true"),
             succeeded(FULL_RESULTS, "delivery-component", "deployment-contracts")),
            (dict(CAMERA_PLAN, delivery="true"), succeeded(CAMERA_RESULTS, "delivery-component")),
            (SHARED_PLAN, SHARED_RESULTS),
        )
        for plan, results in cases:
            with self.subTest(plan=plan):
                self.assert_accepted("pull_request", plan, results)

    def test_accepts_complete_plans_for_non_pull_request_events(self):
        for event in ("push", "workflow_dispatch", "merge_group", "schedule"):
            with self.subTest(event=event):
                self.assert_accepted(event, NON_PR_PLAN, NON_PR_RESULTS)

    def test_accepts_reordered_pairs_and_shell_whitespace(self):
        plan = "\t" + "\n".join(pairs(REDUCED_PLAN).split()[::-1]) + " \t"
        results = " \n" + "\t".join(pairs(REDUCED_RESULTS).split()[::-1]) + "\n"
        self.assert_accepted("pull_request", plan, results, expected=REDUCED_RESULTS, CDPATH=str(self.root))

    def test_requires_exactly_three_arguments(self):
        valid = ("push", pairs(NON_PR_PLAN), pairs(NON_PR_RESULTS))
        reason = "expected exactly three arguments: event, plan, results"
        for args in (valid[:0], valid[:1], valid[:2], (*valid, ""), (*valid, "extra")):
            with self.subTest(args=args):
                context = (*args, "", "", "")[:3]
                self.assert_rejection(self.run_script(REQUIRE, *args), reason, *context)

    def test_rejects_missing_or_malformed_event(self):
        for event in ("", " ", "pull request", "push\n", "--help"):
            with self.subTest(event=event):
                self.assert_rejected(
                    "event name is missing or malformed", event=event, plan=NON_PR_PLAN, results=NON_PR_RESULTS,
                )

    def test_rejects_missing_and_duplicate_pairs(self):
        for argument, values, missing in (
            ("plan", REDUCED_PLAN, "plan is missing"),
            ("results", REDUCED_RESULTS, "results are missing"),
        ):
            for key, value in values.items():
                with self.subTest(argument=argument, key=key):
                    self.assert_rejected(
                        f"{missing} '{key}'", **{argument: {name: values[name] for name in values if name != key}},
                    )
                    kind = "result" if argument == "results" else argument
                    self.assert_rejected(
                        f"duplicate {kind} entry '{key}'", **{argument: f"{pairs(values)} {key}={value}"},
                    )
            self.assert_rejected(f"{missing} '{next(iter(values))}'", **{argument: " \t\n"})

    def test_rejects_malformed_and_unknown_entries(self):
        for argument, values, kind, unknown, key in (
            ("plan", REDUCED_PLAN, "plan", "plan contains unknown key", "logichost"),
            ("results", REDUCED_RESULTS, "result", "results contain unknown job", "combined-integration"),
        ):
            for token in ("bad-token", "=success"):
                with self.subTest(argument=argument, token=token):
                    self.assert_rejected(
                        f"malformed {kind} entry '{token}'", **{argument: f"{pairs(values)} {token}"},
                    )
            for undeclared in (key, "--extra", "delivery*"):
                with self.subTest(argument=argument, undeclared=undeclared):
                    self.assert_rejected(
                        f"{unknown} '{undeclared}'", **{argument: f"{pairs(values)} {undeclared}=skipped"},
                    )

    def test_rejects_unusable_modes_booleans_and_job_results(self):
        for mode in ("", "partial", "full=extra"):
            with self.subTest(mode=mode):
                self.assert_rejected(
                    f"unknown or missing CI classification mode '{mode}'", plan=dict(REDUCED_PLAN, mode=mode),
                )
        for flag in sorted(REDUCED_PLAN.keys() - {"mode"}):
            for value in ("", "1"):
                with self.subTest(flag=flag, value=value):
                    self.assert_rejected(
                        f"plan flag '{flag}' is not a boolean: '{value}'", plan={**REDUCED_PLAN, flag: value},
                    )
        for value in ("", "neutral", "canceled", "success=extra"):
            with self.subTest(result=value):
                self.assert_rejected(
                    f"job 'quality' reported an unusable result '{value}'", results=dict(REDUCED_RESULTS, quality=value),
                )

    def test_rejects_invalid_pull_request_plans(self):
        cases = (
            (dict(REDUCED_PLAN, deployment="true"), "reduced CI requires deployment=false"),
            (dict(REDUCED_PLAN, complete="true"), "reduced CI requires complete=false"),
            (dict(REDUCED_PLAN, cameraagent="true"), "reduced CI must select no component lane"),
            (dict(REDUCED_PLAN, mode="full"), "full CI must select the complete matrix or at least one component lane"),
            (dict(COMPLETE_PLAN, shared="false"), "the complete matrix must claim every component lane"),
            (dict(SHARED_PLAN, cameraagent="false"), "a shared plan must claim every consuming lane"),
            (dict(SHARED_PLAN, delivery="false"), "a shared plan must claim every consuming lane"),
        )
        for plan, reason in cases:
            with self.subTest(plan=plan):
                self.assert_rejected(reason, plan=plan)

    def test_rejects_incomplete_non_pull_request_plans(self):
        requirements = {
            "mode": ("reduced", "mode=full"),
            "complete": ("false", "complete=true"),
            "deployment": ("false", "deployment=true"),
            "catalog_recipe": ("false", "catalog_recipe=true"),
            "delivery": ("false", "every component lane"),
        }
        for flag, (value, requirement) in requirements.items():
            with self.subTest(flag=flag):
                self.assert_rejected(
                    f"non-pull-request CI requires {requirement}", event="push",
                    plan={**NON_PR_PLAN, flag: value}, results=NON_PR_RESULTS,
                )

    def test_rejects_every_mismatched_gate_result(self):
        cases = ((NON_PR_PLAN, NON_PR_RESULTS), (SHARED_PLAN, SHARED_RESULTS), (REDUCED_PLAN, REDUCED_RESULTS))
        checked = set()
        for plan, expected in cases:
            for job, wanted in expected.items():
                if (job, wanted) in checked:
                    continue
                checked.add((job, wanted))
                for reported in ("success", "failure", "cancelled", "skipped"):
                    if reported == wanted:
                        continue
                    with self.subTest(job=job, wanted=wanted, reported=reported):
                        results = {**expected, job: reported}
                        self.assert_rejected(
                            f"at least one gate did not match its planned result: {gate_report(results, expected)}",
                            plan=plan, results=results,
                        )

    def test_does_not_expand_pairs_against_workspace_filenames(self):
        (self.cwd / "mode=reduced").touch()
        (self.cwd / "quality=success").touch()
        self.assert_rejected(
            "unknown or missing CI classification mode '*'", plan=dict(REDUCED_PLAN, mode="*"),
        )
        self.assert_rejected(
            "job 'quality' reported an unusable result '*'", results=dict(REDUCED_RESULTS, quality="*"),
        )

    def test_checks_case_even_when_bash_inherits_nocasematch(self):
        env = {"BASHOPTS": "nocasematch"}
        self.assert_rejected("non-pull-request CI requires mode=full", event="PULL_REQUEST", **env)
        self.assert_rejected(
            "unknown or missing CI classification mode 'REDUCED'", plan=dict(REDUCED_PLAN, mode="REDUCED"), **env,
        )
        self.assert_rejected(
            "plan flag 'complete' is not a boolean: 'FALSE'", plan=dict(REDUCED_PLAN, complete="FALSE"), **env,
        )
        self.assert_rejected(
            "job 'quality' reported an unusable result 'SUCCESS'", results=dict(REDUCED_RESULTS, quality="SUCCESS"), **env,
        )

    def test_reports_missing_grep(self):
        (self.bin / "grep").unlink()
        self.assert_rejected("required tool 'grep' was not found on PATH")

    def test_reports_grep_failure_when_checking_either_input(self):
        for key in ("mode", "quality"):
            with self.subTest(key=key):
                self.stub("grep", f'if [ "$3" = "{key}" ]; then exit 2; fi\n' + GREP)
                self.assert_rejected(f"could not check key '{key}' (printf=0, grep=2)")

    def test_reports_membership_producer_failure_even_if_grep_succeeds(self):
        startup = self.root / "failing printf"
        startup.write_text(
            """\
printf() {
    builtin printf "$@"
    if [[ "$1" == '%s\\n' && "$2" == mode ]]; then
        return 9
    fi
}
""",
            encoding="utf-8",
        )
        outcome = self.run_script(
            REQUIRE, "pull_request", pairs(REDUCED_PLAN), pairs(REDUCED_RESULTS), BASH_ENV=str(startup),
        )
        self.assertEqual(1, outcome.returncode, outcome)
        self.assertEqual("", outcome.stdout)
        self.assertRegex(outcome.stderr, r"^Required CI rejected the current head: could not check key")
        self.assertIn(" (printf=9, grep=0)\n", outcome.stderr)

    def test_launcher_ignores_cdpath_and_forwards_python_arguments_and_exit(self):
        scripts = self.cwd / "scripts"
        scripts.mkdir()
        (scripts / LAUNCHER.name).symlink_to(LAUNCHER)
        decoy = self.root / "CDPATH decoy"
        (decoy / "scripts").mkdir(parents=True)
        self.stub("dirname", '[ "$1" = -- ] && printf "%s\\n" "${2%/*}"\n')
        self.stub("python3", 'printf "%s\\n" "$@"\nexit 17\n')

        outcome = self.run_script(f"scripts/{LAUNCHER.name}", "--verbose", "test name", CDPATH=str(decoy))
        self.assertEqual(17, outcome.returncode, outcome.stderr)
        self.assertEqual("", outcome.stderr)
        self.assertEqual(
            f"-B\n{self.cwd / 'tests/scripts/test_ci_require.py'}\n--verbose\ntest name\n",
            outcome.stdout,
        )


if __name__ == "__main__":
    unittest.main()
