"""Exercise the profiling contract with fixtures and no live CameraAgent."""

import contextlib
import errno
import hashlib
import io
import json
import os
from pathlib import Path
import signal
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts" / "lib"))
import cameraagent_profiling as profiling


def arguments(*extra):
    return profiling.arguments(["--mode", "linux", "--pid", "42", *extra])


def event(**overrides):
    return {
        "timestamp": "2026-07-31T12:05:01.1234567+02:00",
        "provider": "System.Runtime",
        "name": "dotnet.thread_pool.queue.length ({work_item} / 2 sec)",
        "counterType": "Rate",
        "value": -192,
        "tags": "",
        "meterTags": "",
        "instrumentTags": "",
        **overrides,
    }


class ArgumentTests(unittest.TestCase):
    def test_inclusive_duration_size_and_pid_bounds(self):
        for seconds, size in ((5, 16384), (60, 1048576)):
            with self.subTest(seconds=seconds, size=size):
                args = arguments("--duration", str(seconds), "--max-bytes", str(size), "--dry-run")
                self.assertEqual((seconds, size), (args.duration, args.max_bytes))
                self.assertEqual(42, args.pid)
        self.assertEqual(2147483647, profiling.arguments([
            "--mode", "counters", "--pid", "2147483647", "--dry-run",
        ]).pid)

    def test_invalid_bounds_and_intrusive_or_unrecognized_flags_are_refused(self):
        for extra in (
            ("--duration", "0"), ("--duration", "4"), ("--duration", "61"),
            ("--duration", "-1"), ("--duration", "1e2"), ("--duration", "999999999999999999999"),
            ("--max-bytes", "0"), ("--max-bytes", "16383"), ("--max-bytes", "1048577"),
            ("--pid", "0"), ("--pid", "2147483648"), ("--pid", "４２"),
            ("--mode", "trace"), ("--mode", "gcdump"), ("--mode", "dump"),
            ("--providers", "synthetic-token"), ("--force",), ("--continuous",),
            ("--diagnostic-port", "synthetic-token"), ("--host", "synthetic-token"),
            ("--dur", "5"), ("--", "synthetic-token"),
        ):
            with self.subTest(extra=extra), contextlib.redirect_stderr(io.StringIO()) as errors:
                with self.assertRaises(SystemExit) as raised:
                    arguments("--dry-run", *extra)
                self.assertEqual(2, raised.exception.code)
                self.assertNotIn("synthetic-token", errors.getvalue())

    def test_requires_one_local_selector_and_explicit_live_output(self):
        for selector in ([], ["--pid", "42", "--container", "cameraagent"],
                         ["--container", "ssh://example.invalid"], ["--container=-option"]):
            with self.subTest(selector=selector), contextlib.redirect_stderr(io.StringIO()):
                with self.assertRaises(SystemExit):
                    profiling.arguments(["--mode", "linux", "--dry-run", *selector])
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            arguments()

    def test_dry_run_never_resolves_target_or_touches_output(self):
        for mode, filename in (("linux", "linux.json"), ("counters", "runtime.json")):
            with self.subTest(mode=mode), patch.object(profiling, "capture") as capture:
                output = io.StringIO()
                with contextlib.redirect_stdout(output):
                    status = profiling.main([
                        "--mode", mode, "--container", "private-container-name",
                        "--output-dir", "private-evidence-location", "--dry-run",
                    ])
                self.assertEqual(0, status)
                capture.assert_not_called()
                self.assertEqual({
                    "schema": "cameraagent-profile-v1", "status": "planned", "mode": mode,
                    "target": {"kind": "container"},
                    "limits": {"duration_seconds": 30, "max_bytes": 1048576, "deadline_seconds": 40},
                    "artifact": {"name": filename},
                }, json.loads(output.getvalue()))


class SanitizationTests(unittest.TestCase):
    def test_runtime_keeps_only_allowlisted_numeric_events_and_fixed_dimensions(self):
        worker_delta = event(name="dotnet.thread_pool.thread.count ({thread} / 2 sec)", value=-8)
        cpu_sample = event(name="dotnet.process.cpu.time (s / 2 sec)", value=0.029164, tags="cpu.mode=user")
        tagged_heap = event(name="dotnet.gc.last_collection.heap.size (By)", counterType="Metric",
                            value=100024, tags="gc.heap.generation=loh")
        raw = json.dumps({
            "TargetProcess": "Authorization: Bearer synthetic-token",
            "StartTime": "Cookie: synthetic-session",
            "Events": [
                event(value=192), event(), worker_delta, cpu_sample, tagged_heap,
                event(name="dotnet.exceptions", tags="error.type=some-private-type"),
                event(tags="Cookie=synthetic-session"),
                event(instrumentTags="api-key=synthetic-token"),
                event(meterTags="private-path=fixture/secret"),
                event(provider="Application.With.Private.Labels"),
                event(name="dotnet.process.cpu.time", tags="cpu.mode=user,token=synthetic-token"),
                {**tagged_heap, "tags": "gc.heap.generation=private"},
                event(name="dotnet.thread_pool.queue.length (cookie=synthetic-session)"),
                event(name="dotnet.thread_pool.queue.length ({work_item} / 1 sec)"),
                event(value="9000"), event(value=True), event(value=float("inf")),
                event(value=-float("inf")), event(value=float("nan")),
                event(name="dotnet.process.memory.working_set (By)", counterType="Metric", value=-1),
                event(timestamp="synthetic-private-timestamp"), event(counterType="private"),
                event(value=10**400), event(value=-(10**400)),
            ],
        }).encode()
        self.assertEqual([
            {"utc": "2026-07-31T10:05:01.123456Z", "name": "dotnet.thread_pool.queue.length",
             "type": "Rate", "value": 192},
            {"utc": "2026-07-31T10:05:01.123456Z", "name": "dotnet.thread_pool.queue.length",
             "type": "Rate", "value": -192},
            {"utc": "2026-07-31T10:05:01.123456Z", "name": "dotnet.thread_pool.thread.count",
             "type": "Rate", "value": -8},
            {"utc": "2026-07-31T10:05:01.123456Z", "name": "dotnet.process.cpu.time", "type": "Rate",
             "value": 0.029164, "series": "user"},
            {"utc": "2026-07-31T10:05:01.123456Z", "name": "dotnet.gc.last_collection.heap.size", "type": "Metric",
             "value": 100024, "series": "loh"},
        ], profiling.runtime_samples(raw))

    def test_invalid_counter_export_cannot_make_a_successful_bundle(self):
        for raw in (b"", b"{", b'{"Events":42}', b'{"Events":[]}',
                    b'{"Events":[{"provider":"secret"}]}'):
            with self.subTest(raw=raw), self.assertRaises(profiling.ProfileError):
                profiling.runtime_samples(raw)


class TargetAndBundleTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        self.output = root / "evidence"
        self.output.mkdir(mode=0o700)
        self.proc = root / "proc"
        self.process = self.proc / "42"
        self.process.mkdir(parents=True)
        self.cgroup_root = root / "cgroup"
        self.cgroup = self.cgroup_root / "fixture.service"
        self.cgroup.mkdir(parents=True)
        self.write_stat()
        (self.process / "exe").symlink_to("dotnet")
        (self.process / "cmdline").write_bytes(
            b"dotnet\0HVO.SkyMonitor.CameraAgent.dll\0synthetic-credential\0"
        )
        (self.process / "cgroup").write_text("0::/fixture.service\n")
        (self.process / "io").write_text("read_bytes: 12\nwrite_bytes: 34\nSecret: 5678\n")
        (self.process / "status").write_text("Name:\tprivate\nVmRSS:\t25 kB\nThreads:\t4\n")
        (self.cgroup_root / "cgroup.controllers").touch()
        (self.cgroup / "cpu.max").write_text("max 100000\n")
        (self.cgroup / "cpu.stat").write_text("usage_usec 100\nnr_throttled 2\nthrottled_usec 25\n")
        (self.cgroup / "memory.current").write_text("2000\n")
        (self.cgroup / "memory.max").write_text("4096\n")
        (self.cgroup / "memory.events").write_text("high 0\noom 1\noom_kill 0\n")
        (self.cgroup / "io.stat").write_text("7:1 rbytes=10 wbytes=20\n7:2 rbytes=3 cookie=42\n")
        (self.cgroup / "io.pressure").write_text("some avg10=0.25 avg60=0.01 avg300=0.00 total=85\n")
        for name, value in (("IS_LINUX", True), ("PROC", self.proc), ("CGROUP", self.cgroup_root)):
            replacement = patch.object(profiling, name, value)
            replacement.start()
            self.addCleanup(replacement.stop)

    def write_stat(self, start=900):
        # Field 2 may contain spaces and closing parentheses. Field 22 is start time.
        fields = ["S", *(["0"] * 18), str(start), "0"]
        (self.process / "stat").write_text("42 (agent) worker) " + " ".join(fields) + "\n")

    def collection_args(self, *extra):
        return arguments("--duration", "5", "--max-bytes", "16384", "--output-dir", str(self.output), *extra)

    def test_linux_capture_publishes_private_manifest_and_two_sanitized_samples(self):
        with patch.object(profiling.time, "sleep") as sleep:
            manifest = profiling.capture(self.collection_args())
        sleep.assert_called_once()
        bundle = self.output / manifest["bundle"]
        self.assertEqual([bundle], list(self.output.iterdir()))
        self.assertEqual({"linux.json", "profile-manifest.json"}, {path.name for path in bundle.iterdir()})
        self.assertEqual(0o700, stat.S_IMODE(bundle.stat().st_mode))
        manifest_bytes = (bundle / "profile-manifest.json").read_bytes()
        artifact = (bundle / "linux.json").read_bytes()
        self.assertEqual(manifest, json.loads(manifest_bytes))
        self.assertEqual("complete", manifest["status"])
        self.assertEqual("cameraagent-profile-v1", manifest["schema"])
        self.assertEqual({"kind": "pid", "pid": 42, "start_ticks": 900}, manifest["target"])
        self.assertRegex(manifest["started_utc"], r"^\d{4}-\d{2}-\d{2}T.*Z$")
        self.assertLessEqual(manifest["started_utc"], manifest["finished_utc"])
        self.assertEqual({
            "name": "linux.json", "bytes": len(artifact), "sha256": hashlib.sha256(artifact).hexdigest(),
        }, manifest["artifact"])
        self.assertLessEqual(len(artifact) + len(manifest_bytes), 16384)
        for path in bundle.iterdir():
            self.assertEqual(0o600, stat.S_IMODE(path.stat().st_mode))
        data = json.loads(artifact)
        self.assertEqual(2, len(data["samples"]))
        snapshot = data["samples"][0]
        self.assertEqual({"read_bytes": 12, "write_bytes": 34}, snapshot["proc"]["io"])
        self.assertEqual({"VmRSS": 25, "Threads": 4}, snapshot["proc"]["status"])
        self.assertEqual({"quota_usec": None, "period_usec": 100000}, snapshot["cgroup_v2"]["cpu.max"])
        self.assertEqual(2000, snapshot["cgroup_v2"]["memory.current"])
        self.assertEqual({"rbytes": 13, "wbytes": 20}, snapshot["cgroup_v2"]["io.stat"])
        self.assertEqual({"some": 85}, snapshot["cgroup_v2"]["io.pressure"])
        for secret in (b"credential", b"fixture.service", b"Secret", b"private", b"cookie"):
            self.assertNotIn(secret, manifest_bytes + artifact)

    def test_optional_kernel_reads_omit_unavailable_data(self):
        path = self.cgroup / "io.pressure"
        for code in (errno.ENOENT, errno.EACCES, errno.EOPNOTSUPP, errno.ENODATA, errno.ENOSYS):
            with self.subTest(code=code), patch.object(Path, "open", side_effect=OSError(code, "unavailable")):
                self.assertEqual(b"", profiling.read_limited(path, optional=True))
                with self.assertRaises(OSError) as raised:
                    profiling.read_limited(path)
                self.assertEqual(code, raised.exception.errno)
        with patch.object(Path, "open", side_effect=OSError(errno.EIO, "read failed")):
            with self.assertRaises(OSError) as raised:
                profiling.read_limited(path, optional=True)
        self.assertEqual(errno.EIO, raised.exception.errno)

    def test_wrong_or_reused_pid_leaves_no_bundle(self):
        self.write_stat()
        (self.process / "cmdline").write_bytes(b"dotnet\0Other.dll\0HVO.SkyMonitor.CameraAgent.dll\0")
        with self.assertRaisesRegex(profiling.ProfileError, "CameraAgent"):
            profiling.capture(self.collection_args())
        (self.process / "cmdline").write_bytes(b"dotnet\0HVO.SkyMonitor.CameraAgent.dll\0")
        with patch.object(profiling.time, "sleep", side_effect=lambda _: self.write_stat(start=901)):
            with self.assertRaisesRegex(profiling.ProfileError, "target changed"):
                profiling.capture(self.collection_args())
        self.assertEqual([], list(self.output.iterdir()))

    def test_container_inspection_is_local_bounded_and_checks_cgroup_membership(self):
        container_id = "a" * 64
        (self.process / "cgroup").write_text(f"0::/system.slice/docker-{container_id}.scope\n")
        args = profiling.arguments([
            "--mode", "linux", "--container", "private-container-name", "--output-dir", str(self.output),
        ])

        def inspect(command, timeout, file_limit, cwd, environment, stdout):
            self.assertEqual(["docker", "--host", "unix:///var/run/docker.sock"], command[:3])
            self.assertEqual(["--", "private-container-name"], command[-2:])
            self.assertIn("{{.Id}} {{.State.Pid}}", command)
            self.assertLessEqual(timeout, 3)
            self.assertEqual(512, file_limit)
            self.assertNotIn("DOCKER_HOST", environment)
            self.assertNotIn("DOCKER_CONTEXT", environment)
            stdout.write(f"{container_id} 42\n".encode())
            stdout.flush()

        with patch.dict(os.environ, {"DOCKER_HOST": "ssh://example.invalid", "DOCKER_CONTEXT": "remote"}):
            with patch.object(profiling, "run_tool", side_effect=inspect), patch.object(profiling.time, "sleep"):
                manifest = profiling.capture(args)
                self.assertEqual({"kind": "container", "pid": 42, "start_ticks": 900}, manifest["target"])
                self.assertNotIn(container_id, json.dumps(manifest))
                (self.process / "cgroup").write_text("0::/unrelated.scope\n")
                with self.assertRaisesRegex(profiling.ProfileError, "cgroup"):
                    profiling.capture(args)
        self.assertEqual(1, len(list(self.output.iterdir())))

    def test_over_budget_failure_rolls_back_and_retry_can_succeed(self):
        args = self.collection_args()
        with patch.object(profiling, "linux_samples", return_value={"samples": [1] * args.max_bytes}):
            with self.assertRaisesRegex(profiling.ProfileError, "byte limit"):
                profiling.capture(args)
        self.assertEqual([], list(self.output.iterdir()))
        with patch.object(profiling.time, "sleep"):
            self.assertEqual("complete", profiling.capture(args)["status"])

    def test_signal_cancellation_removes_staging(self):
        with patch.object(profiling.time, "sleep", side_effect=lambda _: signal.raise_signal(signal.SIGTERM)):
            with self.assertRaisesRegex(profiling.ProfileError, "interrupted"):
                profiling.capture(self.collection_args())
        self.assertEqual([], list(self.output.iterdir()))

    def test_refuses_public_or_symlinked_evidence_root(self):
        self.output.chmod(0o755)
        with self.assertRaisesRegex(profiling.ProfileError, "0700"):
            profiling.capture(self.collection_args())
        self.output.chmod(0o700)
        alias = self.output.with_name("alias")
        alias.symlink_to(self.output, target_is_directory=True)
        with self.assertRaisesRegex(profiling.ProfileError, "0700"):
            profiling.capture(self.collection_args("--output-dir", str(alias)))
        self.assertEqual([], list(self.output.iterdir()))

    def test_counter_command_and_staging_are_bounded_on_failure(self):
        args = self.collection_args("--mode", "counters")

        def fail(command, timeout, file_limit, cwd, environment, watch_file):
            self.assertEqual(["dotnet-counters", "collect", "--process-id", "42"], command[:4])
            self.assertIn("--resume-runtime:false", command)
            self.assertIn("00:00:05", command)
            self.assertIn("--maxTimeSeries", command)
            self.assertLessEqual(timeout, 10)
            self.assertLess(file_limit, args.max_bytes)
            self.assertNotIn("COOKIE", environment)
            self.assertEqual(cwd / command[command.index("--output") + 1], watch_file)
            watch_file.write_text("synthetic raw secret")
            raise profiling.ProfileError("diagnostic tool failed")

        with patch.dict(os.environ, {"COOKIE": "synthetic-session"}):
            with patch.object(profiling, "same_diagnostic_namespace", return_value=True):
                with patch.object(profiling, "run_tool", side_effect=fail):
                    with self.assertRaisesRegex(profiling.ProfileError, "tool failed"):
                        profiling.capture(args)
        self.assertEqual([], list(self.output.iterdir()))

    def test_counters_publish_allowlisted_data_and_discard_private_export(self):
        args = self.collection_args("--mode", "counters")

        def collect(command, *_args, watch_file):
            self.assertEqual("2", command[command.index("--refresh-interval") + 1])
            watch_file.write_text(json.dumps({
                "TargetProcess": "private-process-value",
                "Events": [event(), event(tags="Cookie=private-session")],
            }))

        with patch.object(profiling, "same_diagnostic_namespace", return_value=True):
            with patch.object(profiling, "run_tool", side_effect=collect):
                manifest = profiling.capture(args)
        bundle = self.output / manifest["bundle"]
        self.assertEqual([bundle], list(self.output.iterdir()))
        self.assertEqual({"runtime.json", "profile-manifest.json"}, {path.name for path in bundle.iterdir()})
        payload = (bundle / "runtime.json").read_bytes()
        data = json.loads(payload)
        self.assertEqual(2, data["refresh_interval_seconds"])
        self.assertEqual(1, len(data["samples"]))
        self.assertEqual(-192, data["samples"][0]["value"])
        self.assertEqual(hashlib.sha256(payload).hexdigest(), manifest["artifact"]["sha256"])
        self.assertNotIn(b"private", payload)

    def test_tool_timeout_kills_only_the_collector_group(self):
        command = ["docker", "inspect"]
        with patch.object(profiling.shutil, "which", side_effect=lambda name: name):
            with patch.object(profiling.subprocess, "Popen") as spawn:
                child = spawn.return_value
                child.pid = 500
                child.wait.side_effect = [subprocess.TimeoutExpired(command, 1), 0]
                with patch.object(profiling.os, "killpg") as kill:
                    with self.assertRaisesRegex(profiling.ProfileError, "deadline"):
                        profiling.run_tool(command, 1, 4096, self.output, {})
                kill.assert_called_once_with(500, signal.SIGKILL)
                argv, = spawn.call_args.args
                self.assertIn("--fsize=4096:4096", argv)
                self.assertTrue(spawn.call_args.kwargs["start_new_session"])

    def test_oversize_counter_export_stops_only_collector_group(self):
        command = ["dotnet-counters", "collect"]
        export = self.output / "raw-runtime.json"

        def write_oversized_export(timeout):
            if not export.exists():
                export.write_bytes(b"x" * 4097)
                raise subprocess.TimeoutExpired(command, timeout)
            return 0

        with patch.object(profiling.shutil, "which", side_effect=lambda name: name):
            with patch.object(profiling.subprocess, "Popen") as spawn:
                child = spawn.return_value
                child.pid = 501
                child.wait.side_effect = write_oversized_export
                with patch.object(profiling.os, "killpg") as kill:
                    with self.assertRaisesRegex(profiling.ProfileError, "byte limit"):
                        profiling.run_tool(command, 5, 4096, self.output, {}, watch_file=export)
                kill.assert_called_once_with(501, signal.SIGKILL)
                argv, = spawn.call_args.args
                self.assertEqual("dotnet-counters", Path(argv[argv.index("--") + 1]).name)
                self.assertFalse(any(arg.startswith("--fsize=") for arg in argv))


if __name__ == "__main__":
    unittest.main()
