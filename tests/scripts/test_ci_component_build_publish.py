"""Offline contracts for the project roots and evidence in the component CI lanes."""

import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


REPO = Path(__file__).resolve().parents[2]
BUILD = "ci:component-build"
PUBLISH = "ci:component-publish"
EVIDENCE = Path("TestResults/publish/component")


def project(directory, suffix):
    name = f"HVO.SkyMonitor.{suffix}"
    return f"{directory}/{name}/{name}.csproj"


CAMERA = project("src", "CameraAgent")
REPLAY = project("src", "CameraAgent.ReplayRunner")
INSTALLER = project("src", "Deployment.Cli")
BUILD_ROOTS = {
    "shared": [
        project("tests", "AgentCore.Tests"),
        project("tests", "Astronomy.Tests"),
        project("tests", "Catalog.Sqlite.Tests"),
        project("tests", "Catalog.Sqlite.PerformanceTests"),
        project("tests", "Common.Tests"),
        project("tests", "Imaging.Tests"),
        project("tests", "Processing.Tests"),
        project("tests", "TestSupport.Tests"),
    ],
    "cameraagent": [
        CAMERA,
        REPLAY,
        project("tests", "CameraAgent.Tests"),
        project("tests", "CameraAgent.AcceptanceTests"),
        project("tests", "CameraAgent.IntegrationTests"),
    ],
    "delivery": [
        INSTALLER,
        project("tests", "Deployment.Cli.Tests"),
        project("tests", "Deployment.Distribution.Tests"),
    ],
}

# The component jobs choose one component and supply no RID argument.
PUBLISH_TARGETS = {
    "cameraagent": [(CAMERA, "cameraagent", None), (REPLAY, "replay-runner-linux-x64", "linux-x64")],
    "delivery": [(INSTALLER, "installer-linux-x64", "linux-x64")],
}
CAMERA_DLL = "HVO.SkyMonitor.CameraAgent.dll"
REPLAY_EXE = "HVO.SkyMonitor.CameraAgent.ReplayRunner"
INSTALLER_EXE = "HVO.SkyMonitor.Deployment.Cli"
RETIRED_DLL = "HVO.SkyMonitor.LogicHost.dll"
DEV_VERSION = "1.2.3-dev"
COMMIT = "0123456789abcdef0123456789abcdef01234567"
EXTRA_FILES = {
    "z-last.txt": b"last\n",
    "directory with spaces/[data]\\version\nnotes.txt": b"\0\xff\n",
    "A-first.txt": b"first\n",
}
INSTALLER_STUB = rb"""#!/usr/bin/env bash
[[ $# == 1 && "$1" == --version ]] || exit 97
printf '%s\n' "$INSTALLER_VERSION"
exit "${INSTALLER_EXIT:-0}"
"""

TOOL_SHIM = r"""#!/usr/bin/env python3
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

tool = Path(sys.argv[0]).name
args = sys.argv[1:]
cwd = Path.cwd()
with open(os.environ["TOOL_LOG"], "a", encoding="utf-8") as log:
    print(json.dumps([tool, str(cwd), args]), file=log)

if "TOOL_FAILURE" in os.environ:
    prefix, status, directory = json.loads(os.environ["TOOL_FAILURE"])
    if [tool, *args][:len(prefix)] == prefix and (directory is None or cwd.name == directory):
        if tool == "sha256sum":
            # Leave a valid first record before failing the checksum batch.
            subprocess.run([os.environ["REAL_SHA256SUM"], "--", args[-1]], check=True)
        print(f"injected {tool} failure", file=sys.stderr)
        sys.exit(status)

if tool == "dotnet" and args:
    if args[0] in ("restore", "build"):
        sys.exit(0)
    if args[0] == "publish":
        output = Path(args[args.index("--output") + 1])
        if not output.resolve().is_relative_to(Path(os.environ["SCRATCH"])):
            sys.exit(f"publication escaped scratch directory: {output}")
        source = Path(os.environ["PAYLOADS"]) / output.name
        shutil.copytree(source, output, dirs_exist_ok=True, symlinks=True)
        sys.exit(0)
elif tool == "sha256sum":
    sha256sum = os.environ["REAL_SHA256SUM"]
    os.execv(sha256sum, [sha256sum, *args])
elif tool == "release:version" and args == ["--dev"]:
    print(os.environ["DEV_VERSION"])
    sys.exit(0)
elif tool == "git" and args == ["rev-parse", "HEAD"]:
    print(os.environ["FIXTURE_COMMIT"])
    sys.exit(0)

sys.exit(f"unexpected {tool} arguments: {args}")
"""


def write_executable(path, contents):
    path.write_text(contents, encoding="utf-8")
    path.chmod(0o700)


def snapshot(directory):
    return {
        path.relative_to(directory): None if path.is_dir() else path.read_bytes()
        for path in directory.rglob("*")
    }


def checksum_record(name, contents):
    escaped = name.replace("\\", "\\\\").replace("\n", "\\n")
    prefix = "\\" if escaped != name else ""
    return f"{prefix}{hashlib.sha256(contents).hexdigest()}  ./{escaped}\n"


class ComponentContracts(unittest.TestCase):
    def setUp(self):
        self.scratch = Path(tempfile.mkdtemp(prefix="cb-")).resolve()
        self.addCleanup(shutil.rmtree, self.scratch)
        self.repo = self.scratch / "workspace [with spaces]"
        self.scripts = self.repo / "scripts"
        self.caller = self.scratch / "caller directory"
        self.bin = self.scratch / "bin"
        self.payloads = self.scratch / "payloads"
        self.evidence = self.repo / EVIDENCE
        self.log = self.scratch / "tool-calls.jsonl"
        for directory in (self.scripts, self.caller, self.bin):
            directory.mkdir(parents=True)
        for script in (BUILD, PUBLISH):
            shutil.copy2(REPO / "scripts" / script, self.scripts / script)

        # No inherited PATH, credentials, SDK, or network clients are needed.
        for tool in ("awk", "bash", "cat", "dirname", "find", "mkdir", "mktemp", "mv", "rm", "sort", "wc", "xargs"):
            (self.bin / tool).symlink_to(self.system_tool(tool))
        (self.bin / "python3").symlink_to(sys.executable)
        for tool in ("dotnet", "git", "sha256sum"):
            write_executable(self.bin / tool, TOOL_SHIM)
        write_executable(self.scripts / "release:version", TOOL_SHIM)

        self.env = {
            "PATH": str(self.bin),
            "LC_ALL": "C",
            "TMPDIR": tempfile.gettempdir(),
            "PYTHONDONTWRITEBYTECODE": "1",
            "TOOL_LOG": str(self.log),
            "REAL_SHA256SUM": self.system_tool("sha256sum"),
            "SCRATCH": str(self.scratch),
            "PAYLOADS": str(self.payloads),
            "DEV_VERSION": DEV_VERSION,
            "FIXTURE_COMMIT": COMMIT,
            "INSTALLER_VERSION": f"{DEV_VERSION}+{COMMIT}",
        }
        self.files = {
            "cameraagent": {**EXTRA_FILES, CAMERA_DLL: b"camera assembly\n"},
            "replay-runner-linux-x64": {**EXTRA_FILES, REPLAY_EXE: b"replay executable\n"},
            "installer-linux-x64": {**EXTRA_FILES, INSTALLER_EXE: INSTALLER_STUB},
        }
        for name, files in self.files.items():
            for relative, contents in files.items():
                path = self.payloads / name / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(contents)
                if relative in (REPLAY_EXE, INSTALLER_EXE):
                    path.chmod(0o700)

    def system_tool(self, name):
        tool = shutil.which(name, path=os.defpath)
        self.assertIsNotNone(tool, f"Linux tool required by the component scripts: {name}")
        return tool

    def run_script(self, script, *args, relative=False, **overrides):
        self.log.unlink(missing_ok=True)
        command = Path("scripts") / script if relative else self.scripts / script
        return subprocess.run(
            [command, *args],
            cwd=self.repo if relative else self.caller,
            env={**self.env, **overrides},
            capture_output=True,
            text=True,
            timeout=10,
        )

    def calls(self, tool=None):
        if not self.log.exists():
            return []
        records = (json.loads(line) for line in self.log.read_text(encoding="utf-8").splitlines())
        return [(Path(cwd), args) for name, cwd, args in records if tool is None or name == tool]

    def assert_status(self, result, status):
        self.assertEqual(result.returncode, status, f"{result.args}\n{result.stdout}{result.stderr}")

    def assert_usage_without_side_effects(self, script, args):
        before = snapshot(self.repo)
        result = self.run_script(script, *args)
        self.assert_status(result, 2)
        self.assertIn(f"Usage: scripts/{script} ", result.stderr)
        self.assertEqual(result.stdout, "")
        self.assertEqual(self.calls(), [])
        self.assertEqual(snapshot(self.repo), before)
        self.assertEqual(snapshot(self.caller), {})

    def build_calls(self, roots):
        restore = [(self.repo, ["restore", path]) for path in roots]
        build = [(self.repo, ["build", path, "--no-restore", "--configuration", "Release", "-warnaserror"])
                 for path in roots]
        return restore + build

    def publish_calls(self, component):
        calls = []
        for path, name, runtime in PUBLISH_TARGETS[component]:
            args = ["publish", path, "--configuration", "Release"]
            if runtime:
                args.extend(["--runtime", runtime])
            calls.append((self.repo, [*args, "--output", str(EVIDENCE / name)]))
        return calls

    def seed_stale_evidence(self, component):
        for _, name, _ in PUBLISH_TARGETS[component]:
            output = self.evidence / name / "old files"
            output.mkdir(parents=True)
            (output / "stale").write_bytes(b"stale product")
            (self.evidence / f"{name}.sha256").write_bytes(b"stale checksum")
        (self.evidence / "summary.txt").write_bytes(b"stale summary")

    def assert_no_publish_evidence(self, component):
        outputs = {name for _, name, _ in PUBLISH_TARGETS[component]}
        self.assertLessEqual({path.name for path in self.evidence.iterdir()}, outputs)

    def assert_publish_evidence(self, result, component):
        self.assert_status(result, 0)
        self.assertEqual(self.calls("dotnet"), self.publish_calls(component))
        summary = ""
        for _, name, _ in PUBLISH_TARGETS[component]:
            output = self.evidence / name
            files = self.files[name]
            actual = {path.relative_to(output).as_posix(): path.read_bytes()
                      for path in output.rglob("*") if path.is_file()}
            self.assertEqual(actual, files)
            manifest = self.evidence / f"{name}.sha256"
            expected = "".join(checksum_record(path, files[path]) for path in sorted(files))
            self.assertEqual(manifest.read_bytes(), expected.encode("ascii"))
            check = subprocess.run(
                [self.env["REAL_SHA256SUM"], "--check", "--strict", manifest],
                cwd=output, env=self.env, capture_output=True, text=True, timeout=10,
            )
            self.assert_status(check, 0)
            summary += f"{name} files={len(files)} bytes={sum(map(len, files.values()))}\n"
        self.assertEqual((self.evidence / "summary.txt").read_text(encoding="utf-8"), summary)
        self.assertEqual(result.stdout, f"Published {component} component evidence:\n{summary}")

    def test_build_lists_and_builds_exact_project_roots(self):
        for component, roots in BUILD_ROOTS.items():
            with self.subTest(component=component):
                for path in roots:
                    self.assertTrue((REPO / path).is_file(), path)
                before = snapshot(self.repo)
                plan = self.run_script(BUILD, component, "--list-projects")
                self.assert_status(plan, 0)
                self.assertEqual(plan.stdout, "".join(f"{path}\n" for path in roots))
                self.assertEqual(self.calls(), [])
                self.assertEqual(snapshot(self.repo), before)
                self.assert_status(self.run_script(BUILD, component), 0)
                self.assertEqual(self.calls("dotnet"), self.build_calls(roots))
                self.assertFalse((self.repo / "TestResults").exists())
                self.assertEqual(snapshot(self.caller), {})

    def test_build_rejects_invalid_arguments_before_side_effects(self):
        for args in ((), ("",), ("unknown",), ("logichost", "--list-projects"),
                     ("shared", ""), ("cameraagent", "--configuration"),
                     ("delivery", "--list-projects", "extra")):
            with self.subTest(args=args):
                self.assert_usage_without_side_effects(BUILD, args)

    def test_build_stops_at_restore_or_build_failure_and_preserves_exit_code(self):
        roots = BUILD_ROOTS["cameraagent"]
        expected = self.build_calls(roots)
        for verb, status, count in (("restore", 37, 2), ("build", 41, len(roots) + 2)):
            with self.subTest(verb=verb):
                fault = json.dumps([["dotnet", verb, roots[1]], status, None])
                result = self.run_script(BUILD, "cameraagent", TOOL_FAILURE=fault)
                self.assert_status(result, status)
                self.assertIn("injected dotnet failure", result.stderr)
                self.assertEqual(self.calls(), expected[:count])

    def test_relative_entry_points_ignore_cdpath(self):
        alternate = self.scratch / "unrelated checkout"
        (alternate / "scripts").mkdir(parents=True)
        foreign_output = alternate / EVIDENCE / "installer-linux-x64"
        foreign_output.mkdir(parents=True)
        (foreign_output / "foreign.txt").write_bytes(b"foreign publish output\n")
        before = snapshot(alternate)

        for cdpath in (".", str(alternate)):
            with self.subTest(script=BUILD, cdpath=cdpath):
                build = self.run_script(BUILD, "delivery", relative=True, CDPATH=cdpath)
                self.assert_status(build, 0)
                self.assertEqual(self.calls("dotnet"), self.build_calls(BUILD_ROOTS["delivery"]))
            with self.subTest(script=PUBLISH, cdpath=cdpath):
                publish = self.run_script(PUBLISH, "delivery", relative=True, CDPATH=cdpath)
                self.assert_publish_evidence(publish, "delivery")

        self.assertEqual(snapshot(alternate), before)

    def test_entry_points_stop_if_script_directory_lookup_fails(self):
        shim = self.bin / "dirname"
        shim.unlink()
        write_executable(shim, """#!/usr/bin/env bash
printf '%s\\n' "$ALTERNATE_SCRIPTS"
exit 73
""")
        alternate = self.caller / "scripts"
        alternate.mkdir()
        for script in (BUILD, PUBLISH):
            with self.subTest(script=script):
                result = self.run_script(script, "delivery", ALTERNATE_SCRIPTS=str(alternate))
                self.assert_status(result, 73)
                self.assertEqual(self.calls(), [])
                self.assertEqual(snapshot(self.caller), {Path("scripts"): None})
                self.assertFalse(self.evidence.exists())

    def test_publish_cameraagent_and_replay_runner(self):
        result = self.run_script(PUBLISH, "cameraagent")
        self.assert_publish_evidence(result, "cameraagent")
        self.assertEqual(self.calls("git"), [])
        self.assertFalse((self.evidence / "installer-linux-x64").exists())

    def test_publish_delivery_checks_installer_identity(self):
        result = self.run_script(PUBLISH, "delivery")
        self.assert_publish_evidence(result, "delivery")
        self.assertEqual(self.calls("release:version"), [(self.repo, ["--dev"])])
        self.assertEqual(self.calls("git"), [(self.repo, ["rev-parse", "HEAD"])])
        self.assertFalse((self.evidence / "cameraagent").exists())

    def test_publish_rejects_component_and_rid_arguments_before_side_effects(self):
        self.seed_stale_evidence("cameraagent")
        for args in ((), ("",), ("shared",), ("logichost",), ("unknown",), ("cameraagent", ""),
                     ("cameraagent", "linux-arm64"), ("delivery", "linux-x64"),
                     ("delivery", "invalid-rid"), ("delivery", "--runtime", "linux-x64")):
            with self.subTest(args=args):
                self.assert_usage_without_side_effects(PUBLISH, args)

    def test_publish_replaces_owned_stale_outputs_and_preserves_other_evidence(self):
        self.seed_stale_evidence("cameraagent")
        self.seed_stale_evidence("delivery")
        installer = self.evidence / "installer-linux-x64"
        installer_before = snapshot(installer)
        canary = self.caller / "untouched"
        canary.write_bytes(b"unrelated bytes")
        for filename in ("summary.txt", "cameraagent.sha256"):
            path = self.evidence / filename
            path.unlink()
            path.symlink_to(canary)

        result = self.run_script(PUBLISH, "cameraagent")
        self.assert_status(result, 0)
        self.assertEqual(canary.read_bytes(), b"unrelated bytes")
        self.assert_publish_evidence(result, "cameraagent")
        self.assertEqual(snapshot(installer), installer_before)
        self.assertEqual((self.evidence / "installer-linux-x64.sha256").read_bytes(), b"stale checksum")

    def test_publish_rejects_symlinked_evidence_paths_before_cleanup(self):
        for directory in (Path("TestResults"), Path("TestResults/publish"), EVIDENCE):
            with self.subTest(directory=directory):
                target = self.caller / directory.name
                foreign_output = target / EVIDENCE.relative_to(directory) / "cameraagent"
                foreign_output.mkdir(parents=True)
                (foreign_output / "keep").write_bytes(b"unrelated evidence")
                before = snapshot(target)

                link = self.repo / directory
                link.parent.mkdir(parents=True, exist_ok=True)
                link.symlink_to(target, target_is_directory=True)
                try:
                    result = self.run_script(PUBLISH, "cameraagent")
                    self.assert_status(result, 1)
                    self.assertIn(f"symlink at {directory}.", result.stderr)
                    self.assertEqual(self.calls(), [])
                    self.assertEqual(snapshot(target), before)
                finally:
                    link.unlink()

    def test_publish_sorts_paths_in_byte_order_regardless_of_caller_locale(self):
        # Simulate a different collation without relying on installed locale data.
        shim = self.bin / "sort"
        shim.unlink()
        write_executable(shim, """#!/usr/bin/env bash
if [[ "$LC_ALL" != C ]]; then
  exec "$REAL_SORT" -r "$@"
fi
exec "$REAL_SORT" "$@"
""")
        result = self.run_script(PUBLISH, "delivery", LC_ALL="POSIX", REAL_SORT=self.system_tool("sort"))
        self.assert_publish_evidence(result, "delivery")

    def test_publish_stops_on_dotnet_failure_and_retry_rebuilds_evidence(self):
        self.seed_stale_evidence("cameraagent")
        fault = json.dumps([["dotnet", "publish", CAMERA], 53, None])
        result = self.run_script(PUBLISH, "cameraagent", TOOL_FAILURE=fault)
        self.assert_status(result, 53)
        self.assertEqual(self.calls(), self.publish_calls("cameraagent")[:1])
        self.assert_no_publish_evidence("cameraagent")
        self.assertFalse((self.evidence / "replay-runner-linux-x64").exists())

        self.assert_publish_evidence(self.run_script(PUBLISH, "cameraagent"), "cameraagent")

    def test_checksum_failure_cannot_leave_partially_written_evidence(self):
        self.seed_stale_evidence("cameraagent")
        fault = json.dumps([["sha256sum"], 59, "replay-runner-linux-x64"])
        result = self.run_script(PUBLISH, "cameraagent", TOOL_FAILURE=fault)
        self.assert_status(result, 123)  # GNU xargs reports a failed checksum subprocess.
        self.assertIn("injected sha256sum failure", result.stderr)
        self.assertEqual(self.calls("dotnet"), self.publish_calls("cameraagent"))
        self.assert_no_publish_evidence("cameraagent")

    def test_file_discovery_failure_cannot_publish_a_partial_manifest(self):
        shim = self.bin / "find"
        shim.unlink()
        write_executable(shim, """#!/usr/bin/env bash
if [[ "$PWD" == */installer-linux-x64 ]]; then
  printf '%s\\0' ./A-first.txt
  exit 67
fi
exec "$REAL_FIND" "$@"
""")
        result = self.run_script(PUBLISH, "delivery", REAL_FIND=self.system_tool("find"))
        self.assert_status(result, 67)
        self.assert_no_publish_evidence("delivery")

    def test_publish_rejects_empty_payload_without_hashing_stdin(self):
        payload = self.payloads / "cameraagent"
        shutil.rmtree(payload)
        payload.mkdir()

        self.assert_status(self.run_script(PUBLISH, "cameraagent"), 1)
        self.assertEqual(self.calls("sha256sum"), [])
        self.assert_no_publish_evidence("cameraagent")

    def test_publish_requires_a_regular_cameraagent_assembly(self):
        assembly = Path("cameraagent") / CAMERA_DLL
        payload = self.payloads / assembly
        alternate = payload.rename(payload.with_name("renamed.dll"))
        for kind in ("missing", "symlink"):
            with self.subTest(kind=kind):
                if kind == "symlink":
                    payload.symlink_to(alternate.name)
                result = self.run_script(PUBLISH, "cameraagent")
                self.assert_status(result, 1)
                self.assertIn(f"Expected a regular assembly at {EVIDENCE / assembly}.", result.stderr)
                self.assertEqual(self.calls(), self.publish_calls("cameraagent"))
                self.assert_no_publish_evidence("cameraagent")

    def test_publish_rejects_cameraagent_payload_containing_retired_host(self):
        retired = self.payloads / "cameraagent" / RETIRED_DLL
        retired.write_bytes(b"old host")
        with self.subTest(kind="assembly"):
            result = self.run_script(PUBLISH, "cameraagent")
            self.assert_status(result, 1)
            self.assert_no_publish_evidence("cameraagent")
            self.assertIn(RETIRED_DLL, result.stderr)
        retired.unlink()
        retired.symlink_to("missing.dll")
        with self.subTest(kind="dangling symlink"):
            result = self.run_script(PUBLISH, "cameraagent")
            self.assert_status(result, 1)
            self.assert_no_publish_evidence("cameraagent")
            self.assertIn(RETIRED_DLL, result.stderr)

    def test_publish_requires_a_regular_replay_executable(self):
        executable = self.payloads / "replay-runner-linux-x64" / REPLAY_EXE
        executable.chmod(0o600)
        with self.subTest(kind="non-executable"):
            self.assert_status(self.run_script(PUBLISH, "cameraagent"), 1)
            self.assert_no_publish_evidence("cameraagent")
        executable.unlink()
        executable.mkdir()
        with self.subTest(kind="searchable directory"):
            self.assert_status(self.run_script(PUBLISH, "cameraagent"), 1)
            self.assert_no_publish_evidence("cameraagent")
        executable.rmdir()
        executable.symlink_to(self.bin / "bash")
        with self.subTest(kind="unhashed symlink"):
            self.assert_status(self.run_script(PUBLISH, "cameraagent"), 1)
            self.assert_no_publish_evidence("cameraagent")

    def test_delivery_rejects_non_executable_installer(self):
        installer = Path("installer-linux-x64") / INSTALLER_EXE
        (self.payloads / installer).chmod(0o600)
        result = self.run_script(PUBLISH, "delivery")
        self.assert_status(result, 1)
        self.assertIn(f"Expected a regular executable at {EVIDENCE / installer}.", result.stderr)
        self.assertEqual(self.calls(), self.publish_calls("delivery"))
        self.assert_no_publish_evidence("delivery")

    def test_delivery_rejects_installer_with_wrong_commit(self):
        result = self.run_script(PUBLISH, "delivery", INSTALLER_VERSION=f"{DEV_VERSION}+{'f' * 40}")
        self.assert_status(result, 1)
        self.assertIn("Installer --version", result.stderr)
        self.assert_no_publish_evidence("delivery")

    def test_delivery_propagates_version_probe_errors(self):
        for tool, status in (("release:version", 43), ("git", 47)):
            with self.subTest(tool=tool):
                fault = json.dumps([[tool], status, None])
                result = self.run_script(PUBLISH, "delivery", TOOL_FAILURE=fault, INSTALLER_VERSION=f"+{COMMIT}")
                self.assert_status(result, status)
                if tool == "release:version":
                    self.assertEqual(self.calls("git"), [])
                self.assert_no_publish_evidence("delivery")

        self.assert_status(self.run_script(PUBLISH, "delivery", INSTALLER_EXIT="61"), 61)
        self.assert_no_publish_evidence("delivery")


if __name__ == "__main__":
    unittest.main()
