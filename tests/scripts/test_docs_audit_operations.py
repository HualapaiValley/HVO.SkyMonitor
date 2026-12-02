"""Run the operations documentation audit against the checkout and small offline Git repos."""

import json
import os
import shutil
import subprocess
import tempfile
import unittest
from contextlib import contextmanager
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
AUDIT = "scripts/docs:audit-operations"
SUCCESS = "Identity and security operations documentation audit passed."
RUNBOOK = "docs/identity/operations-runbook.md"
CI_RUNBOOK = "docs/runbooks/ci-pipeline.md"
CAMERA = "src/HVO.SkyMonitor.CameraAgent"
BASELINE = "scripts/coverage/baseline.json"

# Keep the expected inventory independent of the script so removing a rule breaks a test.
DOCUMENTS = (
    "README.md",
    "docs/identity/overview.md",
    RUNBOOK,
    "docs/security/secrets.md",
    "docs/runbooks/space-weather-refresh.md",
    "docs/runbooks/cameraagent-retention.md",
    "docs/runbooks/cameraagent-arm64-ci.md",
    "docs/runbooks/cameraagent-production-profiling.md",
    "docs/runbooks/infra-operations.md",
    "docs/runbooks/local-dev.md",
    "docs/runbooks/smoke-test.md",
    CI_RUNBOOK,
    "docs/runbooks/deployment-installer.md",
    "docs/runbooks/releases.md",
    "docs/runbooks/prereleases.md",
    "docs/catalog/production-install.md",
    "docs/planning/standalone-cameraagent-course-correction.md",
    "docs/validation/ci-reduced-mode.md",
    "docs/validation/issue-331-production-like-install-findings.md",
    "src/HVO.SkyMonitor.Astronomy/README.md",
    f"{CAMERA}/README.md",
)

# The synthetic percentages exercise both rounding and a trailing zero.
REFERENCES = {
    "src/HVO.SkyMonitor.Common/Security/ApiKeyAuthenticationOptions.cs": ("X-API-Key",),
    "docker-compose.apps.yml": (
        "DeviceProvisioning__StateDirectory: /app/data/provisioning",
        "LocalIdentity__AdminPassword:",
    ),
    CI_RUNBOOK: (
        "./scripts/test:silo-runtime-qualification",
        "The Coverlet 10.0.1 baseline is 91.2346% line and 80.1230% branch coverage.",
    ),
    "docs/planning/performance-validation.md": (
        "aggregate baseline is 91.2346 percent line and 80.1230 percent branch",
    ),
    "docs/catalog/production-install.md": (
        "canonical builder for package `hyg-v4.4-p4-s3-r1` is Ubuntu 24.04 on",
        "ARM64 operators must install the",
    ),
    ".github/workflows/ci.yml": (
        "name: Catalog Contracts",
        "name: Deployment Contracts",
        "deployment: ${{ steps.classify.outputs.deployment }}",
    ),
    "scripts/ci:classify": ("is_deployment_path()",),
    "AGENTS.md": ("<harness>:<provider>:<host>:<session-short-id>", "UNREGISTERED/WAIT"),
    "docs/planning/agent-execution.md": (
        "JOIN REQUEST",
        "JOIN ACK <ack-id>",
        "JOINED ACK <ack-id>",
        "targetParticipantId",
        "scripts/coordination:guard",
    ),
    ".agents/skills/pr-lifecycle/SKILL.md": ("scripts/pr:review-request", "scripts/pr:dispatch-review"),
}

# The audit scans this source file too. Join the names before writing them to the fixtures.
RETIRED_NAMES = (
    "test:" + "phase14-campaign",
    "test:" + "phase14-normal-campaign",
    "test:" + "cameraagent-dual-197",
    "test:" + "cameraagent-standalone-171",
    "test:" + "cameraagent-ui-106",
    "test:" + "logichost-ui-107",
    "deploy/acceptance/" + "issue-197",
    "logichost-ui-107-" + "runtime-signals",
)

# A caller's Git index, excludes file or init template must not select the fixture's inputs.
SCRATCH_ENV = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
SCRATCH_ENV.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, LC_ALL="C")


def write(root, path, text):
    target = root / path
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(text, encoding="utf-8")


def git(root, *args):
    subprocess.run(["git", *args], cwd=root, env=SCRATCH_ENV, check=True)


def commit(root, *paths):
    git(root, "add", "--", *paths)
    git(root, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
        "commit", "--quiet", "-m", "Fixture")


@contextmanager
def scratch_repo():
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        git(root, "init", "--quiet", "--template=", ".")
        for path in DOCUMENTS:
            write(root, path, "# Operations\n")
        for path, values in REFERENCES.items():
            write(root, path, "\n".join(values) + "\n")
        write(root, BASELINE, json.dumps({"aggregate": {"line": 0.91234567, "branch": 0.80123}}))
        shutil.copy2(ROOT / AUDIT, root / AUDIT)
        commit(root, ".")
        yield root


def run_audit(root):
    return subprocess.run(
        [root / AUDIT], cwd=root, env=None if root == ROOT else SCRATCH_ENV,
        capture_output=True, text=True, timeout=60,
    )


class OperationsAuditTests(unittest.TestCase):
    def assert_passes(self, root):
        result = run_audit(root)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(result.stderr, "")
        self.assertEqual(result.stdout.strip(), SUCCESS)

    def assert_rejected(self, root, diagnostic, *details):
        result = run_audit(root)
        output = result.stdout + result.stderr
        self.assertNotEqual(result.returncode, 0, output)
        self.assertIn(diagnostic, result.stderr, output)
        for detail in details:
            self.assertIn(detail, output)
        self.assertNotIn(SUCCESS, output)
        return output

    def test_committed_repository(self):
        self.assert_passes(ROOT)

    def test_minimal_repository(self):
        with scratch_repo() as root:
            self.assert_passes(root)

    def test_each_required_document_must_exist(self):
        for path in DOCUMENTS:
            with self.subTest(path=path), scratch_repo() as root:
                (root / path).unlink()
                self.assert_rejected(root, f"missing or not a regular file: {path}")

    def test_required_document_must_be_a_regular_file(self):
        for replacement in ("directory", "symlink", "dangling symlink"):
            with self.subTest(replacement=replacement), scratch_repo() as root:
                document = root / RUNBOOK
                document.unlink()
                if replacement == "directory":
                    document.mkdir()
                else:
                    document.symlink_to("overview.md" if replacement == "symlink" else "missing.md")
                self.assert_rejected(root, f"missing or not a regular file: {RUNBOOK}")

    def test_forbidden_guidance(self):
        cases = (
            (RUNBOOK, "contains a prohibited command", (
                "pg_dump database",
                "  $ PsQl database",
                "\tkubectl get pods",
                "az\tkeyvault list",
                "redis-cli -n 0 FLUSHDB",
                "redis-cli flushall",
                "$ docker compose exec camera env",
            )),
            (f"{CAMERA}/README.md", "obsolete singular frame route", ("GET /api/v1.0/frame/latest",)),
            ("docs/identity/overview.md", "runbook as quarantined", (
                "Historical and non-executable", "quarantined historical",
            )),
            ("README.md", "retired application path or command", (
                "src/HVO.SkyMonitor.LogicHost/README.md",
                "./scripts/deploy:environment",
                "  ./scripts/identity:smoke --local",
                "Run `./scripts/identity:smoke`.",
                "./scripts/smoke:env",
                "./scripts/infra:backup-app-state",
                "./scripts/infra:restore-app-state",
                "docker compose -f compose.logichost.yml up",
            )),
        )
        for document, diagnostic, lines in cases:
            for line in lines:
                with self.subTest(line=line), scratch_repo() as root:
                    write(root, document, f"# Operations\n{line}\n")
                    self.assert_rejected(root, diagnostic, f"{document}:2:", line)

    def test_valid_guidance_and_documents_outside_the_inventory(self):
        with scratch_repo() as root:
            write(root, RUNBOOK, (
                "Mention psql in prose.\n# kubectl\nredis-cli ping # FLUSHALL\n"
                "docker compose ps # env\naz account show\nGET /api/v1.0/frames/latest\n"
                "Run `./scripts/identity:smoke-example`.\n"
            ))
            write(root, "docs/archive/old.md", (
                "pg_dump\n/api/v1.0/frame/old\nquarantined historical\n"
                "./scripts/identity:smoke\n[old](missing.md)\n"
            ))
            commit(root, "docs/archive/old.md")
            self.assert_passes(root)

    def test_each_credential_field_in_cameraagent_appsettings(self):
        for field in ("AdminPassword", "ClientSecret", "AccessKey", "SecretKey", "Key"):
            with self.subTest(field=field), scratch_repo() as root:
                path = f"{CAMERA}/module/appsettings.Production.json"
                write(root, path, json.dumps({field: "fixture-value"}) + "\n")
                commit(root, path)
                output = self.assert_rejected(root, "appsettings contains a usable committed credential", path)
                self.assertNotIn("fixture-value", output)

    def test_committed_password_can_contain_spaces(self):
        with scratch_repo() as root:
            path = f"{CAMERA}/appsettings.json"
            write(root, path, '{"AdminPassword": "two fixture words"}\n')
            commit(root, path)
            output = self.assert_rejected(root, "appsettings contains a usable committed credential", path)
            self.assertNotIn("two fixture words", output)

    def test_credential_scan_exclusions(self):
        with scratch_repo() as root:
            for path in (
                f"{CAMERA}/bin/Release/appsettings.json",
                f"{CAMERA}/module/obj/appsettings.Development.json",
                f"{CAMERA}/settings.json",
                f"{CAMERA}/appsettings.json.example",
                "src/Other/appsettings.json",
            ):
                write(root, path, '{"Key": "fixture-value"}\n')
            write(root, f"{CAMERA}/appsettings.json", '{"Key": "", "SecretKey": " ", "KeyId": "id"}\n')
            commit(root, "src")
            self.assert_passes(root)

    def test_only_tracked_runtime_key_paths_are_rejected(self):
        for path in (
            "DataProtection-Keys/key.xml",
            'node/DataProtection-Keys/archive/key "one".xml',
            "node/DataProtection-Keys/café\nkey.xml",
        ):
            with self.subTest(path=path), scratch_repo() as root:
                write(root, path, "fixture\n")
                write(root, "DataProtection-Keys-example/key.xml", "fixture\n")
                git(root, "add", "--", "DataProtection-Keys-example")
                self.assert_passes(root)
                commit(root, path)
                self.assert_rejected(root, "Runtime Data Protection keys must not be tracked")

    def test_retired_names_in_untracked_and_tracked_files(self):
        for name in RETIRED_NAMES:
            with self.subTest(name=name), scratch_repo() as root:
                path = "tests/scripts/example.py"
                write(root, path, f"{name}\n")
                self.assert_rejected(root, "obsolete issue or milestone name", path, name)
                commit(root, path)
                self.assert_rejected(root, "obsolete issue or milestone name", path, name)

    def test_retired_name_scan_excludes_the_audit_and_ignored_files(self):
        with scratch_repo() as root:
            with (root / AUDIT).open("a", encoding="utf-8") as script:
                script.write(f"\n# {RETIRED_NAMES[0]}\n")
            write(root, ".gitignore", "/local-output/\n")
            write(root, "local-output/report.md", RETIRED_NAMES[1])
            self.assert_passes(root)

    def test_each_reference_is_required_in_its_own_source(self):
        for path, values in REFERENCES.items():
            for value in values:
                with self.subTest(path=path, value=value), scratch_repo() as root:
                    write(root, path, "\n".join(line for line in values if line != value) + "\n")
                    write(root, "elsewhere.md", value + "\n")
                    self.assert_rejected(root, f"Documented value {value} is missing from {path}")

    def test_coverage_drift_reports_the_new_baseline(self):
        with scratch_repo() as root:
            write(root, BASELINE, '{"aggregate":{"line":0.875,"branch":0.625}}\n')
            self.assert_rejected(root, "87.5000% line and 62.5000% branch", CI_RUNBOOK)
            path = root / CI_RUNBOOK
            path.write_text(path.read_text().replace("91.2346", "87.5000").replace("80.1230", "62.5000"))
            self.assert_rejected(root, "87.5000 percent line and 62.5000 percent branch",
                                 "docs/planning/performance-validation.md")

    def test_baseline_must_be_readable_json_with_both_numbers(self):
        cases = (
            (None, BASELINE),
            ("{", "parse error"),
            ('{"aggregate":{"branch":0.5}}', "cannot be multiplied"),
            ('{"aggregate":{"line":0.5}}', "cannot be multiplied"),
        )
        for content, diagnostic in cases:
            with self.subTest(content=content), scratch_repo() as root:
                if content is None:
                    (root / BASELINE).unlink()
                else:
                    write(root, BASELINE, content)
                self.assert_rejected(root, diagnostic)

    def test_relative_links_resolve_from_the_document(self):
        with scratch_repo() as root:
            write(root, RUNBOOK, (
                "[root](../../README.md) [sibling](overview.md#section)\n"
                "[dir](../security/) [here](#anchor) [empty]() [mail](mailto:test@example.invalid)\n"
                "[http](http://example.invalid/missing) [https](https://example.invalid/missing)\n"
            ))
            self.assert_passes(root)

    def test_broken_relative_links_report_the_document_and_target(self):
        for target in ("absent.md", "../security/absent.md#section"):
            with self.subTest(target=target), scratch_repo() as root:
                write(root, RUNBOOK, f"[valid](overview.md) [broken]({target})\n")
                self.assert_rejected(root, f"Broken relative link in {RUNBOOK}: {target.split('#')[0]}\n")


if __name__ == "__main__":
    unittest.main()
