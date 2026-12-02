"""Exercise the Bash soak runner with real file tools and jq, and no Docker daemon."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


RUNNER = Path(__file__).resolve().parents[2] / "scripts/run:cameraagent-soak"
DOCKERFILE = Path("src/HVO.SkyMonitor.CameraAgent/Dockerfile")
RUN_ID = "20261202T010203Z"
STARTED_UTC = "2026-12-02T01:02:03Z"
COMPLETED_UTC = "2026-12-02T01:02:04Z"
CONTAINER = f"hvo-cameraagent-soak-{RUN_ID}"
IMAGE = "hvo-cameraagent-soak:local"
CAPTURES = {
    "silo/frames/day/1.bin": "frame-one",
    "silo/frames/day/2.bin": "frame-two",
    "silo/frames/day/1.json": "{}\n",
    "silo/frames/day/2.json": "{}\n",
    "silo/index.jsonl": '{"id":1}\n{"id":2}\n',
    "settings.json": "{}\n",
}

SHIM = r'''#!/usr/bin/env python3
import json
import os
from pathlib import Path
import signal
import subprocess
import sys


tool = Path(sys.argv[0]).name
args = sys.argv[1:]
fixture = Path(os.environ["SOAK_FIXTURE"])
scenario = json.loads(os.environ["SOAK_SCENARIO"])
storage_size = fixture / "storage-size"

if tool == "date":
    if args == ["-u", "+%Y%m%dT%H%M%SZ"]:
        print(scenario["run_id"])
    elif args == ["-u", "+%FT%TZ"]:
        print(scenario["completed"] if storage_size.exists() else scenario["started"])
    else:
        sys.exit(f"Unexpected date arguments: {args}")
    sys.exit(0)

with (fixture / "calls.jsonl").open("a", encoding="utf-8") as journal:
    journal.write(json.dumps([tool, *args]) + "\n")

if tool == "timeout":
    # The fake Docker client triggers TERM as soon as it is ready. A new process
    # group confines that signal to the timed command and its descendants.
    env = dict(os.environ, SOAK_PARENT_GROUP=str(os.getpgrp()))
    command = subprocess.run(args[3:], env=env, start_new_session=True, check=False)
    if scenario["timed_out"]:
        if command.returncode != scenario["container_exit"]:
            sys.exit(f"Timed command exited {command.returncode} during TERM shutdown")
        sys.exit(124)
    sys.exit(command.returncode)

container = fixture / "container"
if args[0] == "build":
    if scenario["build_exit"]:
        print("fixture image build failed", file=sys.stderr)
    sys.exit(scenario["build_exit"])
if args[0] == "rm":
    if not container.exists() or args[1:] != ["-f", container.read_text(encoding="utf-8")]:
        sys.exit(1)
    container.unlink()
    sys.exit(0)
if args[0] != "run":
    sys.exit(f"Unexpected docker arguments: {args}")

mount = args[args.index("--mount") + 1]
mount_fields = dict(field.split("=", 1) for field in mount.split(","))
data = Path(mount_fields["src"]).resolve()
if not data.is_relative_to(fixture) or not data.is_dir():
    sys.exit(f"Expected a pre-created data mount in the fixture: {data}")
container.write_text(args[args.index("--name") + 1], encoding="utf-8")
print("fixture container started", flush=True)


def finish_run(*_):
    for relative, content in scenario["files"].items():
        path = data / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
    size = subprocess.check_output(["du", "-sb", str(data)], text=True).split()[0]
    storage_size.write_text(size, encoding="utf-8")
    print("fixture container stopped", file=sys.stderr, flush=True)
    sys.exit(scenario["container_exit"])


if scenario["timed_out"]:
    if os.getpgrp() == int(os.environ["SOAK_PARENT_GROUP"]):
        sys.exit("Expected a separate timeout process group")
    signal.signal(signal.SIGTERM, finish_run)
    os.killpg(os.getpgrp(), signal.SIGTERM)
    signal.pause()
finish_run()
'''


class SoakFixture:
    def __init__(self, root):
        self.root = root
        self.repo = root / "checkout with spaces"
        self.runner = self.repo / "scripts" / RUNNER.name
        self.results = self.repo / "TestResults/cameraagent-soak"
        self.run_root = self.results / RUN_ID
        self.runner.parent.mkdir(parents=True)
        shutil.copy2(RUNNER, self.runner)
        dockerfile = self.repo / DOCKERFILE
        dockerfile.parent.mkdir(parents=True)
        dockerfile.write_text("FROM scratch\n", encoding="utf-8")

        self.bin = root / "bin"
        self.bin.mkdir()
        # Allow only the actual file/report tools and the three fixture shims.
        for tool in ("bash", "cat", "cut", "dirname", "du", "find", "jq", "mkdir", "rm", "wc"):
            executable = shutil.which(tool)
            if executable is None:
                raise RuntimeError(f"The soak contract tests require {tool} on PATH")
            (self.bin / tool).symlink_to(Path(executable).resolve())
        (self.bin / "python3").symlink_to(sys.executable)
        shim = self.bin / "docker"
        shim.write_text(SHIM, encoding="utf-8")
        shim.chmod(0o700)
        for tool in ("date", "timeout"):
            (self.bin / tool).symlink_to(shim.name)

    def run(self, *args, build_exit=0, container_exit=143, timed_out=True, files=None):
        scenario = {
            "run_id": RUN_ID,
            "started": STARTED_UTC,
            "completed": COMPLETED_UTC,
            "build_exit": build_exit,
            "container_exit": container_exit,
            "timed_out": timed_out,
            "files": CAPTURES if files is None else files,
        }
        return subprocess.run(
            [self.runner, *args],
            cwd=self.root,
            env={
                "PATH": str(self.bin),
                "LC_ALL": "C",
                "SOAK_FIXTURE": str(self.root),
                "SOAK_SCENARIO": json.dumps(scenario),
            },
            capture_output=True,
            text=True,
            timeout=10,
            check=False,
        )

    def calls(self):
        journal = self.root / "calls.jsonl"
        if not journal.exists():
            return []
        return [json.loads(line) for line in journal.read_text(encoding="utf-8").splitlines()]

    def report(self):
        return json.loads((self.run_root / "report.json").read_text(encoding="utf-8"))


class CameraAgentSoakTests(unittest.TestCase):
    def fixture(self):
        root = Path(tempfile.mkdtemp(prefix="soak-")).resolve()
        self.addCleanup(shutil.rmtree, root)
        return SoakFixture(root)

    def assert_exit(self, status, result):
        self.assertEqual(status, result.returncode, f"stdout:\n{result.stdout}\nstderr:\n{result.stderr}")

    def assert_cleaned(self, fixture):
        self.assertEqual(["docker", "rm", "-f", CONTAINER], fixture.calls()[-1])
        self.assertFalse((fixture.root / "container").exists())
        self.assertFalse((fixture.run_root / "data").exists())

    def assert_rejected(self, args, diagnostic):
        fixture = self.fixture()
        result = fixture.run(*args)
        self.assert_exit(2, result)
        self.assertIn(diagnostic, result.stderr)
        self.assertEqual([], fixture.calls())
        self.assertFalse(fixture.results.exists())

    def test_accepts_positive_durations_through_24_hours(self):
        for duration in ("1s", "1m", "24h", "1440m", "86400s"):
            with self.subTest(duration=duration):
                fixture = self.fixture()
                self.assert_exit(0, fixture.run(duration))
                self.assertEqual(duration, fixture.calls()[1][3])
                self.assertEqual(duration, fixture.report()["requestedDuration"])

    def test_omitted_duration_defaults_to_24_hours(self):
        fixture = self.fixture()
        self.assert_exit(0, fixture.run())
        self.assertEqual("24h", fixture.calls()[1][3])
        self.assertEqual("24h", fixture.report()["requestedDuration"])

    def test_rejects_invalid_durations(self):
        for duration in ("0s", "0m", "-5s", "1d", "", "garbage"):
            with self.subTest(duration=duration):
                self.assert_rejected((duration,), "Duration must be a positive integer")

    def test_rejects_durations_above_24_hours_including_integer_overflow(self):
        for duration in ("25h", "1441m", "86401s", "5124095576030432h",
                         "307445734561825861m", "18446744073709551617s"):
            with self.subTest(duration=duration):
                self.assert_rejected((duration,), "Duration cannot exceed 24 hours")

    def test_rejects_extra_arguments(self):
        self.assert_rejected(("1s", "1m"), "Usage:")

    def test_timed_sigterm_retains_evidence_and_cleans_up(self):
        fixture = self.fixture()
        result = fixture.run("1s")
        self.assert_exit(0, result)
        self.assertIn(f"CameraAgent soak completed: {fixture.run_root}", result.stdout)
        build, timer, run, _ = fixture.calls()
        self.assertEqual(
            ["docker", "build", "-t", IMAGE, "-f", str(fixture.repo / DOCKERFILE), str(fixture.repo)],
            build,
        )
        self.assertEqual(["timeout", "--signal=TERM", "--kill-after=30s", "1s"], timer[:4])
        self.assertEqual(
            ["docker", "run", "--rm", "--name", CONTAINER, "--network", "none", "--mount",
             f"type=bind,src={fixture.run_root / 'data'},dst=/workspaces/HVO.SkyMonitor/data",
             "-e", "ASPNETCORE_ENVIRONMENT=Development", IMAGE],
            run,
        )
        self.assertEqual({
            "startedUtc": STARTED_UTC,
            "completedUtc": COMPLETED_UTC,
            "requestedDuration": "1s",
            "payloadFiles": 2,
            "metadataFiles": 2,
            "indexEntries": 2,
            "temporaryFiles": 0,
            "storageBytes": int((fixture.root / "storage-size").read_text(encoding="utf-8")),
        }, fixture.report())
        self.assertEqual(
            "fixture container started\nfixture container stopped\n",
            (fixture.run_root / "cameraagent.log").read_text(encoding="utf-8"),
        )
        self.assert_cleaned(fixture)
        self.assertEqual({"report.json", "cameraagent.log"}, {path.name for path in fixture.run_root.iterdir()})

    def test_build_failure_stops_before_run_and_cleans_up(self):
        fixture = self.fixture()
        result = fixture.run("1s", build_exit=17)
        self.assert_exit(17, result)
        self.assertIn("fixture image build failed", result.stderr)
        self.assertEqual([["docker", "build"], ["docker", "rm"]], [call[:2] for call in fixture.calls()])
        self.assert_cleaned(fixture)
        self.assertEqual([], list(fixture.run_root.iterdir()))

    def test_early_exit_fails_even_with_complete_evidence_and_cleans_up(self):
        for container_exit, expected_exit in ((0, 1), (42, 42), (124, 1), (125, 125), (137, 137), (143, 143)):
            with self.subTest(container_exit=container_exit):
                fixture = self.fixture()
                result = fixture.run("1s", container_exit=container_exit, timed_out=False)
                self.assert_exit(expected_exit, result)
                self.assertIn("CameraAgent soak failed with exit code", result.stdout)
                log = (fixture.run_root / "cameraagent.log").read_text(encoding="utf-8")
                self.assertIn("fixture container stopped", log)
                if container_exit == 124:
                    self.assertIn("Docker run returned exit code 124.", log)
                self.assertFalse((fixture.run_root / "report.json").exists())
                self.assert_cleaned(fixture)

    def test_invalid_evidence_fails_but_retains_diagnostics(self):
        missing_metadata = CAPTURES.copy()
        del missing_metadata["silo/frames/day/2.json"]
        cases = {
            "no payloads": ({}, {"payloadFiles": 0}),
            "missing metadata": (missing_metadata, {"metadataFiles": 1}),
            "missing index entry": ({**CAPTURES, "silo/index.jsonl": '{"id":1}\n'}, {"indexEntries": 1}),
            "stranded temporary file": ({**CAPTURES, "silo/frame.tmp": "part"}, {"temporaryFiles": 1}),
        }
        for name, (files, counts) in cases.items():
            with self.subTest(name=name):
                fixture = self.fixture()
                result = fixture.run("1s", files=files)
                self.assert_exit(1, result)
                self.assertNotIn("CameraAgent soak completed", result.stdout)
                report = fixture.report()
                self.assertEqual(counts, {field: report[field] for field in counts})
                self.assertTrue((fixture.run_root / "cameraagent.log").is_file())
                self.assert_cleaned(fixture)

    def test_existing_run_directory_and_container_are_left_intact(self):
        fixture = self.fixture()
        data = fixture.run_root / "data"
        data.mkdir(parents=True)
        existing = {"data/active.bin": b"active", "cameraagent.log": b"previous log", "report.json": b"{}\n"}
        for relative, content in existing.items():
            (fixture.run_root / relative).write_bytes(content)
        container = fixture.root / "container"
        container.write_text(CONTAINER, encoding="utf-8")

        result = fixture.run("1s")
        self.assert_exit(1, result)
        self.assertIn("File exists", result.stderr)
        self.assertEqual([], fixture.calls())
        self.assertEqual(CONTAINER, container.read_text(encoding="utf-8"))
        self.assertEqual(existing, {
            str(path.relative_to(fixture.run_root)): path.read_bytes()
            for path in fixture.run_root.rglob("*") if path.is_file()
        })


if __name__ == "__main__":
    unittest.main()
