"""Exercise the component coverage and local developer helpers offline."""

import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import tempfile
from textwrap import dedent
import unittest


ROOT = Path(__file__).resolve().parents[2]
SLOTS = {
    "shared": (
        "TestResults/unit/astronomy",
        "TestResults/unit/imaging",
        "TestResults/unit/processing",
        "TestResults/unit/catalog-sqlite",
        "TestResults/unit/agent-core",
        "TestResults/unit/common",
        "TestResults/unit/test-support",
        "TestResults/integration/astronomy",
    ),
    "cameraagent": (
        "TestResults/unit/cameraagent",
        "TestResults/unit/cameraagent-acceptance",
        "TestResults/integration/cameraagent-storage",
        "TestResults/integration/cameraagent-standalone",
        "TestResults/integration/cameraagent",
    ),
    "delivery": (
        "TestResults/unit/deployment-cli",
        "TestResults/unit/deployment-distribution",
    ),
}
ASSEMBLY_FILTERS = {
    "shared": [],
    "cameraagent": ["-assemblyfilters:+HVO.SkyMonitor.CameraAgent;+HVO.SkyMonitor.CameraAgent.*"],
    "delivery": ["-assemblyfilters:+HVO.SkyMonitor.Deployment.*;+HVO.SkyMonitor.TerminalUi"],
}

SHIM_HEADER = """\
#!/usr/bin/env python3
import json
import os
from pathlib import Path
import sys

args = sys.argv[1:]

def record(**details):
    log = Path(os.environ['HVO_TEST_CALLS']) / Path(sys.argv[0]).name
    with log.open('a', encoding='utf-8') as stream:
        stream.write(json.dumps(dict(args=args, **details)) + '\\n')

"""


class HelperFixture(unittest.TestCase):
    def setUp(self):
        scratch = Path(tempfile.mkdtemp()).resolve()
        self.addCleanup(shutil.rmtree, scratch)
        self.checkout = scratch / "checkout with spaces"
        self.script = Path("scripts") / self.helper
        (self.checkout / "scripts").mkdir(parents=True)
        shutil.copy2(ROOT / self.script, self.checkout / self.script)
        self.bin = scratch / "bin"
        self.bin.mkdir()
        # Restrict PATH to shell utilities and the shims, even on hosts with the SDK.
        for name in ("bash", "cat", "dirname", "mktemp", "python3", "realpath", "rm"):
            (self.bin / name).symlink_to(shutil.which(name))
        self.calls_dir = scratch / "calls"
        self.calls_dir.mkdir()
        self.secret_tmp = self.checkout / "tmp"
        self.secret_tmp.mkdir(mode=0o700)
        self.env = {
            "HVO_TEST_CALLS": str(self.calls_dir),
            "LC_ALL": "C",
            "PATH": str(self.bin),
            "TMPDIR": "tmp",
        }

    def shim(self, path, body):
        path.write_text(SHIM_HEADER + dedent(body), encoding="utf-8")
        path.chmod(0o755)

    def invoke(self, *args, env=None, stdin="", cwd=None, relative=False, prefix=()):
        script = self.script if relative else self.checkout / self.script
        return subprocess.run(
            [*prefix, str(script), *args],
            cwd=cwd or self.checkout,
            env=self.env | (env or {}),
            input=stdin,
            capture_output=True,
            text=True,
            timeout=10,
        )

    def calls(self, program):
        log = self.calls_dir / program
        if not log.exists():
            return []
        return [json.loads(line) for line in log.read_text(encoding="utf-8").splitlines()]

    def decoy_cdpath(self):
        decoy = self.checkout.parent / "cdpath-decoy"
        (decoy / "scripts").mkdir(parents=True)
        return str(decoy)

    def assert_status(self, result, expected):
        self.assertEqual(expected, result.returncode, result.stdout + result.stderr)


class ComponentCoverageTests(HelperFixture):
    helper = "coverage:component"

    def setUp(self):
        super().setUp()
        self.shim(self.bin / "dotnet", """\
            record()
            if (status := int(os.environ.get('HVO_TEST_MERGE_EXIT', '0'))):
                sys.exit(status)
            if args[0] != 'reportgenerator':
                sys.exit('Expected ReportGenerator')
            output = Path(next(arg.split(':', 1)[1] for arg in args if arg.startswith('-targetdir:')))
            output.mkdir(parents=True, exist_ok=True)
            (output / 'Cobertura.xml').write_text('<coverage/>', encoding='utf-8')
            (output / 'SummaryGithub.md').write_text('Merged coverage table\\n', encoding='utf-8')
            """)
        self.shim(self.checkout / "scripts/coverage:enforce", """\
            record(merged_exists=Path(args[3]).is_file())
            sys.exit(int(os.environ.get('HVO_TEST_ENFORCE_EXIT', '0')))
            """)

    def write_report(self, slot, run="run-01", cwd=None):
        path = (cwd or self.checkout) / slot / run / "coverage.cobertura.xml"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("<coverage/>", encoding="utf-8")
        return path

    def assert_no_coverage_tools(self):
        self.assertEqual([], self.calls("dotnet"))
        self.assertEqual([], self.calls("coverage:enforce"))

    def test_lists_exact_component_and_slot_inventories_without_tools(self):
        result = self.invoke("--list-components")
        self.assert_status(result, 0)
        self.assertEqual("shared\ncameraagent\ndelivery\n", result.stdout)
        self.assertEqual("", result.stderr)
        for component, slots in SLOTS.items():
            with self.subTest(component=component):
                result = self.invoke("--list-slots", component)
                self.assert_status(result, 0)
                self.assertEqual("\n".join(slots) + "\n", result.stdout)
                self.assertEqual("", result.stderr)
        self.assert_no_coverage_tools()

    def test_rejects_invalid_modes_and_arities(self):
        for args in ((), ("--unknown",), ("--list-slots",), ("--list-slots", "shared", "extra"),
                     ("shared", "extra"), ("--list-components", "extra")):
            with self.subTest(args=args):
                result = self.invoke(*args)
                self.assert_status(result, 2)
                self.assertIn("Usage:", result.stderr)
                self.assertEqual("", result.stdout)
        self.assert_no_coverage_tools()

    def test_rejects_retired_and_unknown_components_in_both_modes(self):
        for component in ("logichost", "combined", "unknown"):
            for mode in ((), ("--list-slots",)):
                with self.subTest(component=component, mode=mode):
                    result = self.invoke(*mode, component)
                    self.assert_status(result, 2)
                    self.assertIn(f"Unknown coverage component: {component}", result.stderr)
        self.assert_no_coverage_tools()

    def test_merges_exact_slots_with_assembly_filters_and_appends_summary(self):
        results = self.checkout.parent / "results with spaces"
        for slots in SLOTS.values():
            for slot in slots:
                self.write_report(slot, cwd=results)
        summary = results / "step summary.md"
        summary.write_text("Previous step\n", encoding="utf-8")
        expected_summary = "Previous step\n"
        for index, (component, slots) in enumerate(SLOTS.items()):
            with self.subTest(component=component):
                result = self.invoke(component, cwd=results, env={"GITHUB_STEP_SUMMARY": str(summary)})
                self.assert_status(result, 0)
                self.assertIn(f"{len(slots)} expected reports", result.stdout)
                target = f"coverage-report/{component}"
                reports = ";".join(f"{slot}/run-01/coverage.cobertura.xml" for slot in slots)
                self.assertEqual({"args": [
                    "reportgenerator", f"-reports:{reports}", f"-targetdir:{target}",
                    "-reporttypes:Html;TextSummary;MarkdownSummaryGithub;Cobertura", *ASSEMBLY_FILTERS[component],
                ]}, self.calls("dotnet")[index])
                self.assertEqual({"args": [
                    "--baseline", str(self.checkout / f"scripts/coverage/baseline.{component}.json"),
                    "--merged", f"{target}/Cobertura.xml",
                ], "merged_exists": True}, self.calls("coverage:enforce")[index])
                expected_summary += f"### {component} component coverage\n\nMerged coverage table\n"
                self.assertEqual(expected_summary, summary.read_text(encoding="utf-8"))

    def test_relative_invocation_ignores_cdpath(self):
        for slot in SLOTS["delivery"]:
            self.write_report(slot)
        result = self.invoke("delivery", env={"CDPATH": self.decoy_cdpath()}, relative=True)
        self.assert_status(result, 0)
        self.assertEqual("", result.stderr)
        self.assertEqual(str(self.checkout / "scripts/coverage/baseline.delivery.json"),
                         self.calls("coverage:enforce")[0]["args"][1])

    def test_missing_slot_cannot_borrow_unselected_report(self):
        self.write_report(SLOTS["delivery"][0])
        self.write_report(SLOTS["cameraagent"][0])
        result = self.invoke("delivery")
        self.assert_status(result, 1)
        self.assertIn(f"{SLOTS['delivery'][1]}, found 0", result.stderr)
        self.assert_no_coverage_tools()

    def test_duplicate_reports_are_rejected(self):
        slot = SLOTS["delivery"][0]
        self.write_report(slot)
        self.write_report(slot, run="run-02")
        result = self.invoke("delivery")
        self.assert_status(result, 1)
        self.assertIn(f"{slot}, found 2", result.stderr)
        self.assert_no_coverage_tools()

    def test_symlink_and_non_regular_reports_are_rejected(self):
        path = self.write_report(SLOTS["delivery"][0])
        self.write_report(SLOTS["delivery"][1])
        other = self.write_report(SLOTS["cameraagent"][0])
        path.unlink()
        newline_target = path.with_name(path.name + "\n")
        newline_target.write_text("<coverage/>", encoding="utf-8")
        for label, target in (("other lane", other), ("dangling", other.with_name("missing.xml")),
                              ("newline suffix", newline_target)):
            with self.subTest(symlink=label):
                path.symlink_to(target)
                try:
                    self.assert_invalid_report(path)
                finally:
                    path.unlink()
        path.mkdir()
        self.assert_invalid_report(path)
        path.rmdir()
        os.mkfifo(path)
        self.assert_invalid_report(path)

    def assert_invalid_report(self, path):
        result = self.invoke("delivery")
        self.assert_status(result, 1)
        self.assertIn("regular file without symlinks", result.stderr)
        self.assertIn(str(path.relative_to(self.checkout)), result.stderr)
        self.assert_no_coverage_tools()

    def test_symlinked_slot_and_run_directories_are_rejected(self):
        other_run = self.write_report(SLOTS["cameraagent"][0]).parent
        self.write_report(SLOTS["delivery"][1])
        slot = self.checkout / SLOTS["delivery"][0]
        slot.symlink_to(other_run.parent, target_is_directory=True)
        self.assert_invalid_report(slot / "run-01/coverage.cobertura.xml")
        slot.unlink()
        slot.mkdir()
        (slot / "run-01").symlink_to(other_run, target_is_directory=True)
        self.assert_invalid_report(slot / "run-01/coverage.cobertura.xml")

    def test_rejects_whitespace_and_reportgenerator_metacharacters(self):
        self.write_report(SLOTS["delivery"][1])
        for char in " \t\n\r;,?*[]{}":
            with self.subTest(char=char):
                report = self.write_report(SLOTS["delivery"][0], run=f"run{char}01")
                try:
                    result = self.invoke("delivery")
                    self.assert_status(result, 1)
                    self.assertIn("whitespace or ReportGenerator metacharacters", result.stderr)
                finally:
                    shutil.rmtree(report.parent)
        self.assert_no_coverage_tools()

    def test_reports_argument_keeps_literal_backslashes(self):
        paths = [self.write_report(slot, run=r"run\tag") for slot in SLOTS["delivery"]]
        result = self.invoke("delivery", env={"BASHOPTS": "xpg_echo"})
        self.assert_status(result, 0)
        expected = ";".join(str(path.relative_to(self.checkout)) for path in paths)
        self.assertIn(f"-reports:{expected}", self.calls("dotnet")[0]["args"])

    def test_stage_failures_propagate_without_appending_summary(self):
        for slot in SLOTS["delivery"]:
            self.write_report(slot)
        summary = self.checkout / "summary.md"
        summary.write_text("Previous step\n", encoding="utf-8")
        env = {"GITHUB_STEP_SUMMARY": str(summary)}
        result = self.invoke("delivery", env=env | {"HVO_TEST_MERGE_EXIT": "31"})
        self.assert_status(result, 31)
        self.assertEqual([], self.calls("coverage:enforce"))
        self.assertEqual("Previous step\n", summary.read_text(encoding="utf-8"))
        result = self.invoke("delivery", env=env | {"HVO_TEST_ENFORCE_EXIT": "32"})
        self.assert_status(result, 32)
        self.assertEqual(2, len(self.calls("dotnet")))
        self.assertEqual(1, len(self.calls("coverage:enforce")))
        self.assertEqual("Previous step\n", summary.read_text(encoding="utf-8"))


class WithEnvTests(HelperFixture):
    helper = "with-env"
    camera_args = ("dotnet", "run", "--project", "src/HVO.SkyMonitor.CameraAgent/HVO.SkyMonitor.CameraAgent.csproj")

    def setUp(self):
        super().setUp()
        (self.checkout / ".devcontainer").mkdir()
        shutil.copy2(ROOT / ".devcontainer/load-repo-env.sh", self.checkout / ".devcontainer")
        self.shim(self.bin / "dotnet", """\
            names = ('HVO_TEST_LAYER', 'HVO_TEST_BASE_ONLY', 'HVO_RUNTIME_DATA_ROOT',
                     'Catalog__Root', 'CameraAgent__RawIngressRoot')
            record(cwd=os.getcwd(), env={name: os.environ[name] for name in names if name in os.environ})
            sys.exit(int(os.environ.get('HVO_TEST_COMMAND_EXIT', '0')))
            """)

    def test_cameraagent_injects_default_paths_from_checkout(self):
        result = self.invoke(*self.camera_args, cwd=self.checkout.parent)
        self.assert_status(result, 0)
        call, = self.calls("dotnet")
        self.assertEqual(str(self.checkout.parent), call["cwd"])
        self.assertEqual({
            "Catalog__Root": str(self.checkout / "data/catalogs/hyg-v44-production"),
            "CameraAgent__RawIngressRoot": str(self.checkout / "data/agent"),
        }, call["env"])

    def test_cameraagent_uses_resolved_runtime_root_and_keeps_catalog_override(self):
        (self.checkout / ".env").write_text("HVO_RUNTIME_DATA_ROOT=base-data\n", encoding="utf-8")
        (self.checkout / ".devcontainer/devcontainer.local.env").write_text(
            "HVO_RUNTIME_DATA_ROOT='./unused/../local data'\n"
            "Catalog__Root='custom catalog'\n"
            "CameraAgent__RawIngressRoot='arbitrary ingress'\n", encoding="utf-8",
        )
        result = self.invoke(*self.camera_args, cwd=self.checkout.parent)
        self.assert_status(result, 0)
        call, = self.calls("dotnet")
        self.assertEqual({
            "HVO_RUNTIME_DATA_ROOT": "./unused/../local data",
            "Catalog__Root": "custom catalog",
            "CameraAgent__RawIngressRoot": str(self.checkout.parent / "local data/agent"),
        }, call["env"])

    def test_non_cameraagent_loads_env_layers_and_preserves_command_arguments(self):
        (self.checkout / ".env").write_text(
            "HVO_TEST_LAYER=base\nHVO_TEST_BASE_ONLY=kept\n", encoding="utf-8",
        )
        (self.checkout / ".devcontainer/devcontainer.local.env").write_text(
            "HVO_TEST_LAYER='local override'\n", encoding="utf-8",
        )
        args = ("run", "--project", "project with spaces.csproj", "--", "", "a*b")
        result = self.invoke("dotnet", *args, cwd=self.checkout.parent)
        self.assert_status(result, 0)
        call, = self.calls("dotnet")
        self.assertEqual({
            "args": list(args), "cwd": str(self.checkout.parent),
            "env": {"HVO_TEST_LAYER": "local override", "HVO_TEST_BASE_ONLY": "kept"},
        }, call)

    def test_relative_invocation_ignores_cdpath_and_propagates_command_exit(self):
        (self.checkout / ".env").write_text("HVO_TEST_LAYER=actual_checkout\n", encoding="utf-8")
        result = self.invoke("dotnet", "--info", relative=True,
                             env={"CDPATH": self.decoy_cdpath(), "HVO_TEST_COMMAND_EXIT": "27"})
        self.assert_status(result, 27)
        call, = self.calls("dotnet")
        self.assertEqual({"HVO_TEST_LAYER": "actual_checkout"}, call["env"])

    def test_missing_command_is_a_usage_error_before_loading_env(self):
        (self.checkout / ".env").write_text("HVO_TEST_LAYER=base\n", encoding="utf-8")
        result = self.invoke()
        self.assert_status(result, 2)
        self.assertIn("Usage:", result.stderr)
        self.assertEqual("", result.stdout)
        self.assertEqual([], self.calls("dotnet"))


class UserSecretTests(HelperFixture):
    helper = "user-secret:set"
    flags = ("src/project with spaces.csproj", "Fixture:Secret")
    value = ' \tfixture-canary-672 \\ $ "quote"\t '

    def setUp(self):
        super().setUp()
        self.shim(self.bin / "jq", """\
            secret = Path(args[3])
            record(mode=secret.stat().st_mode & 0o777)
            value = secret.read_bytes().decode('utf-8')
            if signum := os.environ.get('HVO_TEST_SIGNAL'):
                os.kill(int(os.environ['HVO_TEST_SCRIPT_PID']), int(signum))
            # Write output even on failure to model a failed encoder with partial output.
            print(json.dumps({args[6]: value}))
            sys.exit(int(os.environ.get('HVO_TEST_JQ_EXIT', '0')))
            """)
        self.shim(self.bin / "dotnet", """\
            record(stdin=sys.stdin.read(), temp_files=sorted(os.listdir(os.environ['TMPDIR'])),
                   exported=[name for name in ('secret_value', 'secret_json') if name in os.environ])
            sys.exit(int(os.environ.get('HVO_TEST_DOTNET_EXIT', '0')))
            """)

    def assert_no_secret_artifacts(self, result):
        self.assertNotIn("fixture-canary-672", result.stdout + result.stderr)
        self.assertEqual([], list(self.secret_tmp.iterdir()))
        for command in ("dotnet", "jq", "mktemp"):
            for call in self.calls(command):
                self.assertNotIn("fixture-canary-672", json.dumps(call["args"]))

    def test_stdin_round_trip_uses_private_file_and_no_secret_args(self):
        result = self.invoke(*self.flags, stdin=self.value + "\n")
        self.assert_status(result, 0)
        jq, = self.calls("jq")
        dotnet, = self.calls("dotnet")
        self.assertEqual(0o600, jq["mode"])
        secret_path = Path(jq["args"][3])
        self.assertEqual(self.secret_tmp, (self.checkout / secret_path).parent)
        self.assertEqual([
            "-Rn", "--rawfile", "value", str(secret_path), "--arg", "key", self.flags[1], "{($key): $value}",
        ], jq["args"])
        self.assertEqual(["user-secrets", "set", "--project", self.flags[0]], dotnet["args"])
        self.assertEqual({self.flags[1]: self.value}, json.loads(dotnet["stdin"]))
        self.assertEqual([], dotnet["temp_files"])
        self.assert_no_secret_artifacts(result)

    def test_explicit_empty_line_is_a_value(self):
        result = self.invoke(*self.flags, stdin="\n")
        self.assert_status(result, 0)
        dotnet, = self.calls("dotnet")
        self.assertEqual({self.flags[1]: ""}, json.loads(dotnet["stdin"]))
        self.assert_no_secret_artifacts(result)

    def test_trace_and_auto_export_do_not_expose_secret(self):
        mktemp = self.bin / "mktemp"
        real_mktemp = str(mktemp.resolve())
        mktemp.unlink()
        self.shim(mktemp, f"""\
            record(exported=[name for name in ('secret_value', 'secret_json') if name in os.environ])
            os.execv({real_mktemp!r}, ['mktemp', *args])
            """)
        env = {"BASH_XTRACEFD": "1", "secret_value": "previous-value", "secret_json": "previous-json"}
        result = self.invoke(*self.flags, prefix=("bash", "-ax"), env=env, stdin=self.value + "\n")
        self.assert_no_secret_artifacts(result)
        self.assert_status(result, 0)
        mktemp_call, = self.calls("mktemp")
        self.assertEqual([], mktemp_call["exported"])
        dotnet, = self.calls("dotnet")
        self.assertEqual([], dotnet["exported"])

    def test_invalid_arguments_do_not_start_tools(self):
        for args in ((), self.flags[:1], (*self.flags, "extra"), ("", self.flags[1]), (self.flags[0], "")):
            with self.subTest(args=args):
                result = self.invoke(*args, stdin=self.value + "\n")
                self.assert_status(result, 1)
                self.assertIn("Usage:", result.stderr)
                self.assert_no_secret_artifacts(result)
        self.assertEqual([], self.calls("jq"))
        self.assertEqual([], self.calls("dotnet"))

    def test_eof_and_truncated_input_do_not_start_tools(self):
        for stdin in ("", self.value):
            with self.subTest(truncated=bool(stdin)):
                result = self.invoke(*self.flags, stdin=stdin)
                self.assert_status(result, 1)
                self.assertIn("Unable to read a secret value", result.stderr)
                self.assert_no_secret_artifacts(result)
        self.assertEqual([], self.calls("jq"))
        self.assertEqual([], self.calls("dotnet"))

    def test_missing_jq_is_reported_without_running_dotnet(self):
        (self.bin / "jq").unlink()
        result = self.invoke(*self.flags, stdin=self.value + "\n")
        self.assert_status(result, 1)
        self.assertIn("jq is required", result.stderr)
        self.assertEqual([], self.calls("dotnet"))
        self.assert_no_secret_artifacts(result)

    def test_jq_failure_propagates_without_sending_partial_output_to_dotnet(self):
        result = self.invoke(*self.flags, stdin=self.value + "\n", env={"HVO_TEST_JQ_EXIT": "41"})
        self.assert_status(result, 41)
        self.assertEqual(1, len(self.calls("jq")))
        self.assertEqual([], self.calls("dotnet"))
        self.assert_no_secret_artifacts(result)

    def test_dotnet_failure_propagates_after_temp_file_cleanup(self):
        result = self.invoke(*self.flags, stdin=self.value + "\n", env={"HVO_TEST_DOTNET_EXIT": "42"})
        self.assert_status(result, 42)
        dotnet, = self.calls("dotnet")
        self.assertEqual([], dotnet["temp_files"])
        self.assert_no_secret_artifacts(result)

    def test_signals_clean_up_after_the_secret_file_exists(self):
        # The jq shim signals only this invocation, after observing the private file.
        prefix = ("python3", "-c", dedent("""\
            import os
            import signal
            import sys

            # Bash cannot trap signals that were ignored when it started.
            for signum in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
                signal.signal(signum, signal.SIG_DFL)
            os.environ['HVO_TEST_SCRIPT_PID'] = str(os.getpid())
            os.execv(sys.argv[1], sys.argv[1:])
            """))
        for index, signum in enumerate((signal.SIGINT, signal.SIGTERM, signal.SIGHUP), start=1):
            with self.subTest(signal=signum.name):
                result = self.invoke(*self.flags, stdin=self.value + "\n", prefix=prefix,
                                     env={"HVO_TEST_SIGNAL": str(signum.value)})
                self.assert_status(result, 128 + signum)
                self.assertEqual(index, len(self.calls("jq")))
                self.assertEqual([], self.calls("dotnet"))
                self.assert_no_secret_artifacts(result)


if __name__ == "__main__":
    unittest.main()
