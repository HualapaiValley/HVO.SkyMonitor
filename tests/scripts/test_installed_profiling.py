"""Offline negative controls for the installed profiling worksheet. All package bytes and numbers here are synthetic."""

from concurrent.futures import ThreadPoolExecutor
import contextlib
import ctypes
import dis
import hashlib
import inspect
import io
import json
import os
from pathlib import Path
import re
import select
import signal
import sqlite3
import stat
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts/lib"))
import installed_profiling as profile
import installed_profiling_rehearsal as native
import cameraagent_silo_runtime as runtime
from cameraagent_silo_runtime import CHILDREN, PIN, QualificationError, digest


STOP_SIGNALS = (signal.SIGINT, signal.SIGHUP, signal.SIGTERM, signal.SIGALRM)


def delayed_marker(path):
    return f"import time\nfrom pathlib import Path\ntime.sleep(2)\nPath({str(path)!r}).touch()\n"


def pidfds():
    descriptors = set()
    for path in Path("/proc/self/fd").iterdir():
        with contextlib.suppress(FileNotFoundError):
            if os.readlink(path) == "anon_inode:[pidfd]":
                descriptors.add(path.name)
    return descriptors


@contextlib.contextmanager
def unblocked_bystander():
    ready, done = threading.Event(), threading.Event()

    def wait():
        signal.pthread_sigmask(signal.SIG_UNBLOCK, STOP_SIGNALS)
        ready.set()
        done.wait()

    thread = threading.Thread(target=wait, name="qualification-silo-memory")
    thread.start()
    try:
        if not ready.wait(1):
            raise AssertionError("signal bystander did not start")
        yield
    finally:
        done.set()
        thread.join()


@contextlib.contextmanager
def adopt_orphaned_helpers():
    # The fixture must be able to wait for the leader's orphan and read its status.
    prctl = ctypes.CDLL(None, use_errno=True).prctl
    previous = ctypes.c_int()
    if prctl(37, ctypes.byref(previous), 0, 0, 0) or prctl(36, 1, 0, 0, 0):
        raise OSError(ctypes.get_errno(), "setting child subreaper")
    try:
        yield
    finally:
        if prctl(36, previous.value, 0, 0, 0):
            raise OSError(ctypes.get_errno(), "restoring child subreaper")


@contextlib.contextmanager
def track_children(after_spawn):
    children = []
    execute = runtime._CommandProcess._execute_child

    def spawn(child, *args, **kwargs):
        execute(child, *args, **kwargs)
        children.append(child)
        after_spawn()

    try:
        with patch.object(runtime._CommandProcess, "_execute_child", spawn):
            yield children
    finally:
        for child in children:
            if child.returncode is None:
                child.kill()
                child.wait()


@contextlib.contextmanager
def stalled_launch(marker, *, stopped, signum=None, set_timer=signal.setitimer, group=None):
    """Stall a real fork before setsid, then inject a stop during the exec wait."""
    fork_exec = subprocess._fork_exec
    poll = runtime.selectors.PollSelector.select
    killpg = os.killpg
    read_ready, write_ready = os.pipe()
    main_thread = threading.get_ident()
    child = SimpleNamespace(pid=None, helper=None, missed_group=False)
    timers = []
    watchdog = None

    def spawn_helper():
        os.setsid()
        helper = os.fork()
        if helper == 0:
            try:
                time.sleep(1)
                marker.touch()
            finally:
                os._exit(0)
        os.write(write_ready, f"{helper}\n".encode())

    def preexec():
        os.write(write_ready, b"1")
        if group == "established":
            spawn_helper()
        if stopped:
            os.kill(os.getpid(), signal.SIGSTOP)
        else:
            time.sleep(0.45)
        if group == "race":
            spawn_helper()
            while True:
                signal.pause()
        fd = os.open(marker, os.O_WRONLY | os.O_CREAT, 0o600)
        os.close(fd)

    def fork(args, search, close_fds, keep_fds, *options):
        # Disable start_new_session so the test child has no group of its own.
        options = list(options)
        options[11] = False
        options[17] = preexec
        keep_fds = tuple(sorted((*keep_fds, write_ready)))
        child.pid = fork_exec(args, search, close_fds, keep_fds, *options)
        return child.pid

    def register_helper():
        if not select.select([read_ready], [], [], 1)[0]:
            raise AssertionError("pre-exec helper did not start")
        helper = int(os.read(read_ready, 32))
        child.helper = os.pidfd_open(helper)
        if os.getpgid(helper) != child.pid:
            raise AssertionError("helper is outside the leader's process group")

    def kill_group(pid, signum):
        if child.missed_group:
            exit_info = os.waitid(os.P_PID, pid, os.WEXITED | os.WNOWAIT | os.WNOHANG)
            if exit_info is None or exit_info.si_status != signal.SIGKILL:
                raise AssertionError("second group kill must hold the exited leader unreaped")
        try:
            killpg(pid, signum)
        except ProcessLookupError:
            if group == "race" and not child.missed_group:
                child.missed_group = True
                os.kill(pid, signal.SIGCONT)
                register_helper()
            raise

    def select_after_stall(selector, timeout):
        nonlocal watchdog
        if watchdog is None:
            watchdog = time.monotonic() + 3
            if not select.select([read_ready], [], [], 1)[0] or os.read(read_ready, 1) != b"1":
                raise AssertionError("child did not enter the pre-exec hook")
            if stopped:
                _, status = os.waitpid(child.pid, os.WUNTRACED)
                if not os.WIFSTOPPED(status):
                    raise AssertionError("pre-exec child did not stop")
            if group == "established":
                register_helper()
            if signum == signal.SIGALRM:
                set_timer(signal.ITIMER_REAL, 0.025)
            elif signum is not None:
                timer = threading.Timer(0.025, signal.pthread_kill, (main_thread, signum))
                timers.append(timer)
                timer.start()
        remaining = watchdog - time.monotonic()
        if remaining <= 0:
            raise AssertionError("pre-exec handshake watchdog expired")
        return poll(selector, min(remaining, timeout))

    try:
        with patch.object(subprocess, "_fork_exec", fork), \
                patch.object(runtime.selectors.PollSelector, "select", select_after_stall), \
                patch.object(os, "killpg", kill_group):
            yield child
    finally:
        for timer in timers:
            timer.cancel()
            timer.join()
        os.close(read_ready)
        os.close(write_ready)
        if child.helper is not None:
            with contextlib.suppress(ProcessLookupError):
                signal.pidfd_send_signal(child.helper, signal.SIGKILL)
            os.close(child.helper)
        if child.pid is not None:
            # Rescue the fixture on assertion failure only.
            try:
                if os.waitpid(child.pid, os.WNOHANG)[0] == 0:
                    os.kill(child.pid, signal.SIGKILL)
                    os.waitpid(child.pid, 0)
            except ChildProcessError:
                pass


class ProfilingTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.kit = self.root / "kit"
        self.packet = self.root / "packet"
        self.packet.mkdir(mode=0o700)
        self.assets = self.root / "assets"
        self.assets.mkdir()
        self.operator = self.root / "trusted"
        self.operator.mkdir(mode=0o700)
        self.decision = self.operator / "operator.json"
        self.builder = self.operator / "builder.json"
        self.commit = "a" * 40
        self.options = ["package", "--commit", self.commit, "--platform", "arm64", "--owner-build-ref",
                        "synthetic-only", "--release-dir", self.assets, "--output", self.kit,
                        "--operator-dir", self.operator]

    def run_tool(self, *args, code=0):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            result = profile.main([str(a) for a in args])
        self.assertEqual(code, result, err.getvalue())
        self.assertNotIn(str(self.root), err.getvalue())
        return json.loads(out.getvalue()) if out.getvalue() else None

    def make_assets(self, arch="arm64"):
        image = "sha256:" + "c" * 64
        repo = profile.assets.CAMERA_REPOSITORY
        archive = "camera.oci.tar"
        for name in ("hvo-sky-install-linux-x64", "hvo-sky-install-linux-arm64", archive):
            (self.assets / name).write_bytes(b"not executable, test fixture only")
        with tarfile.open(self.assets / "stars.bundle.tar.gz", "w:gz") as bundle:
            entry = tarfile.TarInfo("stars/catalog")
            entry.size = 4
            bundle.addfile(entry, io.BytesIO(b"fake"))
        manifest = dict(schemaVersion=1, version="0.10.0-dev", tag="v0.10.0-dev", commit=self.commit,
                        prerelease=True, repository="https://github.com/HualapaiValley/HVO.SkyMonitor",
                        stateContracts={"cameraAgent": {"name": profile.release.STATE_CONTRACT}},
                        assets=[dict(name=p.name, size=p.stat().st_size, sha256=digest(p)) for p in self.assets.iterdir()],
                        images={"silo": dict(repository="docker.io/pgsty/silo", digest=PIN, platforms=[
                            dict(platform="linux/" + key, manifestDigest=child, configDigest=config)
                            for key, (child, config) in CHILDREN.items()]),
                            "cameraAgent": dict(repository=repo, digest=image, tag="0.10.0-dev",
                                                reference=repo + ":0.10.0-dev@" + image, offlineArchives=[
                                                    dict(platform="linux/" + arch, name=archive,
                                                         sha256=digest(self.assets / archive),
                                                         manifestDigest=image, configDigest=image)])})
        (self.assets / "release.json").write_text(json.dumps(manifest))
        sums = "".join(f"{digest(p)}  {p.name}\n" for p in sorted(self.assets.iterdir()))
        (self.assets / "SHA256SUMS").write_text(sums)
        checksum = hashlib.sha256(sums.encode()).hexdigest()
        self.options.extend(["--expect-checksums-sha256", checksum])
        # Exercise the pinned builder procedure on fake, non-executable asset bytes.
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(0, profile.assets.main([
                "--commit", self.commit, "--release-dir", str(self.assets), "--owner-build-ref", "synthetic-only",
                "--verification-evidence", "proof/build.json", "--output", str(self.builder)]))
        self.now = 1_800_000_000
        self.clock = self.enterContext(patch.object(profile.time, "time", return_value=self.now))
        self.ancestry = self.enterContext(patch.object(profile, "check_ancestry"))
        self.review = dict(schema="installed-profiling-operator/1", phase="package", status="approved",
                           branch="development/v1", developmentTip="d"*40, sourceCommit=self.commit,
                           platform="arm64", logLevel="Information", ownerBuildRef="synthetic-only",
                           checksumsSha256=checksum, builderReceiptSha256=digest(self.builder),
                           checkedAt=self.now, expiresAt=self.now+3600)
        self.write_review()

    def write_review(self, **changes):
        self.decision.write_text(json.dumps({**self.review, **changes}))
        self.decision.chmod(0o600)

    def use_review(self, result):
        self.clock.return_value = self.now+10
        self.review.update(phase="rehearse", camera="W2", planSha256=result["planSha256"], checkedAt=self.now+10)
        self.write_review()
        return SimpleNamespace(kit=self.kit, plan_sha256=result["planSha256"], camera="W2",
                               output=self.root / "result", root=self.root / "install", operator_dir=self.operator,
                               release_dir=self.assets, docker_socket="unused", collector_id="collector")

    def test_rehearsal_is_private_and_cannot_be_screened(self):
        result = self.run_tool("rehearse", "--output", self.kit)
        self.assertEqual(("incomplete", 120, 66404710400),
                         (result["qualification"], result["totalTrials"], result["rawBytes"]))
        plan = json.loads((self.kit / "plan.json").read_bytes())
        self.assertIsNone(plan["package"])
        self.assertEqual("Information", plan["logLevel"])
        self.assertEqual(0o700, stat.S_IMODE(self.kit.stat().st_mode))
        for name, expected in plan["files"].items():
            self.assertEqual(expected, digest(self.kit / name))
            self.assertEqual(0o600, stat.S_IMODE((self.kit / name).stat().st_mode))
        self.run_tool("screen", "--kit", self.kit, "--packet", self.packet,
                      "--plan-sha256", result["planSha256"], "--index-sha256", "0" * 64, code=2)
        self.run_tool("rehearse", "--output", self.kit, code=2)

    def test_generated_profiles_match_installed_qualifier(self):
        for key, width, height in (("W1", 1936, 1216), ("W2", 3096, 2080)):
            config = json.loads(profile.fixture(key))
            profile.silo.configure_qualification_exposure(config)
            self.assertEqual(profile.fixture(key), profile.encode(config))
            data = profile.silo._extract_expected_fixture_identity(config)
            self.assertEqual((width, height), (data["sensor"]["widthPixels"], data["sensor"]["heightPixels"]))
            self.assertEqual(["ProjectedScene", "Preview"], [step["type"] for step in config["pipeline"]["steps"]])
            self.assertEqual("00:00:20", config["rig"]["pipeline"]["captureInterval"])

    def test_matrix(self):
        identities = set()
        for key in profile.BLOCKS:
            block = profile.schedule(key)
            self.assertEqual(100 if key == "W3MP" else 30, block["captures"])
            self.assertEqual(10000 if key == "W3MP" else 0, block["metadataRecords"])
            if key.startswith("W4"):
                self.assertEqual((int(key[-1]), 20, 200),
                                 (block["concurrency"], block["warmupRequests"], block["requests"]))
            for i in range(1, 6):
                self.assertCountEqual(profile.ARMS, [t["arm"] for t in block["trials"] if t["round"] == i])
            for i in range(4):
                self.assertCountEqual(profile.ARMS, [t["arm"] for t in block["trials"][i:16:4]])
            identities.update(t["id"] for t in block["trials"])
        self.assertEqual(120, len(identities))

    def test_refuse_mismatched_package(self):
        self.make_assets()
        self.run_tool(*self.options[:-1], "e" * 64, code=2)
        (self.assets / "camera.oci.tar").write_bytes(b"changed")
        self.run_tool(*self.options, code=2)
        self.assertFalse(self.kit.exists())

    def test_refuse_wrong_platform(self):
        self.make_assets("amd64")
        self.run_tool(*self.options, code=2)

    def test_refuse_unsafe_output(self):
        self.kit.symlink_to(self.packet)
        self.run_tool("rehearse", "--output", self.kit, code=2)
        self.packet.chmod(0o755)
        self.run_tool("rehearse", "--output", self.packet / "new", code=2)

    def examples(self, block):
        rows = []
        faults = {}
        for entry in block["trials"]:
            size = block["captures"]
            scrape = int(entry["arm"] != "Disabled")
            rows.append(dict(id=entry["id"], arm=entry["arm"], seconds=size * 20, cpuMs=10 * size,
                             allocatedBytes=10000, rssBytes=30 * profile.MIB, lohBytes=0,
                             startMs=list(range(1, size + 1)), publicationMs=[10] * size,
                             verified=size, terminalWork=0, misses=0, lost=0, mismatches=0, duplicates=0,
                             oom=0, reserveBreaches=0, drainSeconds=8, collectorCores=.05,
                             collectorRssBytes=128 * profile.MIB, scrapeSamples=4000 * scrape,
                             scrapeBytes=100000 * scrape, requestMs=[1] * block["requests"], drainedMetadata=10000))
            if entry["arm"] == "Enabled":
                window = dict(seconds=120, acks=5, previews=4, missedExports=3, freshMetrics65s=2, freshSpans300s=1,
                              observedDrops=12, dropsAfterRecovery=0, drainSeconds=12, unchangedProcess=True,
                              independentScrape=True, heldRequests=1)
                faults[entry["id"]] = dict(stopped=window.copy(), stalled=window.copy(),
                                           scrapeLost=dict(seconds=150, alertAndRecovery=True, pushContinued=True),
                                           silo=dict(seconds=60, spooled=2, drainSeconds=200, degradedThenReady=True,
                                                     exactReadback=True, burstSeconds=60))
        return rows, faults

    def test_nearest_rank_and_resource_boundaries(self):
        block = profile.schedule("W1")
        rows, faults = self.examples(block)
        enabled = [r for r in rows if r["arm"] == "Enabled"]
        for row in enabled:
            row.update(cpuMs=315, rssBytes=34 * profile.MIB)
        result = profile.measurements(block, rows, faults)
        self.assertEqual([], result["violations"])
        self.assertEqual([29] * 3, result["minMedianMax"]["Baseline"]["startMsP95"])
        self.assertEqual("incomplete", result["qualification"])
        for row in enabled:
            row.update(cpuMs=316, rssBytes=34 * profile.MIB + 1, startMs=[35] * 30, seconds=700)
        self.assertCountEqual(["Enabled/" + k for k in ("cpuMsPerCapture", "rss", "startMsP95", "throughput")],
                              profile.measurements(block, rows, faults)["violations"])

    def test_request_tail_counts_bursts_once(self):
        timings = {"requestMs": list(range(1, 201))}
        self.assertEqual({"requestMsMedian": 104, "requestMsMax": 200},
                         profile.timings(timings, "requestMs", 200, burst=8))
        self.assertEqual(192, profile.timings(timings, "requestMs", 200, burst=4)["requestMsP95"])
        self.assertEqual(190, profile.timings(timings, "requestMs", 200)["requestMsP95"])

    def test_bad_population_and_order(self):
        for key in profile.BLOCKS:
            block = profile.schedule(key)
            rows, _ = self.examples(block)
            for invalid in (rows[:-1], rows[::-1], rows + rows[:1]):
                with self.assertRaises(QualificationError):
                    profile.measurements(block, invalid, None)
            field = "requestMs" if block["requests"] else "publicationMs"
            rows[-1][field].pop()
            with self.assertRaises(QualificationError):
                profile.measurements(block, rows, None)

    def test_fault_violation_and_missing_drop_witness(self):
        block = profile.schedule("W2")
        rows, faults = self.examples(block)
        windows = next(iter(faults.values()))
        windows["stalled"]["heldRequests"] = 0
        windows["stopped"]["freshMetrics65s"] = 1
        windows["silo"]["spooled"] = 0
        windows["scrapeLost"]["pushContinued"] = False
        rows[-1].update(mismatches=1, collectorCores=.051)
        self.assertEqual(6, len(profile.measurements(block, rows, faults)["violations"]))
        windows["stopped"]["observedDrops"] = None
        with self.assertRaises(QualificationError):
            profile.measurements(block, rows, faults)

    def test_sealed_packet_and_tampering(self):
        self.make_assets()
        receipt = self.run_tool(*self.options)
        plan = json.loads((self.kit / "plan.json").read_bytes())
        rows, faults = self.examples(plan["blocks"]["W1"])
        artifacts = {role: {"fixture": True} for role in profile.ROLES}
        artifacts["preflight"]["package"] = plan["package"]
        artifacts["measurements"]["trials"] = rows
        artifacts["silo"]["windows"] = {k: v.pop("silo") for k, v in faults.items()}
        artifacts["collector"]["windows"] = faults
        index = dict(block="W1", planSha256=receipt["planSha256"], artifacts={})
        for role, record in artifacts.items():
            path = self.packet / (role + ".json")
            path.write_text(json.dumps(record))
            index["artifacts"][role] = digest(path)
        manifest = self.packet / "index.json"
        manifest.write_text(json.dumps(index))
        args = ["screen", "--kit", self.kit, "--packet", self.packet, "--plan-sha256",
                receipt["planSha256"], "--index-sha256", digest(manifest)]
        self.assertEqual("incomplete", self.run_tool(*args)["qualification"])
        self.run_tool(*args[:-1], "f" * 64, code=2)
        (self.packet / "paging.json").write_text("{}")
        self.run_tool(*args, code=2)
        index["artifacts"]["paging"] = digest(self.packet / "paging.json")
        manifest.write_text(json.dumps(index))
        self.run_tool(*args[:-1], digest(manifest), code=2)

    def test_invalid_documents(self):
        path = self.packet / "input.json"
        for value in ('{"a":1,"a":2}', '{"a":NaN}', '{"a":1e999}', '[]'):
            path.write_text(value)
            with self.assertRaises(ValueError):
                profile.read_record(path, digest(path))
        path.write_text("{}")
        link = self.packet / "alias.json"
        link.symlink_to(path)
        with self.assertRaises(QualificationError):
            profile.read_record(link, digest(path))

    collector = native.Receiver("collector.invalid", "internal", "172.20.0.2", "172.20.0.3", "d" * 32, "held")

    def test_held_settings_are_exclusive(self):
        keys = self.root / "config/secrets"
        keys.mkdir(parents=True)
        native.configure(self.root, self.collector, "W1", "Enabled", "Information")
        self.assertEqual("Enabled", (keys / "Telemetry__ProductionProfiling").read_text())
        self.assertEqual("https://collector.invalid:4318", (keys / "OTEL_EXPORTER_OTLP_ENDPOINT").read_text())
        self.assertEqual("http/protobuf", (keys / "OTEL_EXPORTER_OTLP_PROTOCOL").read_text())
        self.assertEqual("hvo.profile=W1", (keys / "OTEL_RESOURCE_ATTRIBUTES").read_text())
        self.assertEqual("x-hvo-probe=" + self.collector.probe, (keys / "OTEL_EXPORTER_OTLP_HEADERS").read_text())
        with self.assertRaises(FileExistsError):
            native.configure(self.root, self.collector, "W1", "Disabled", "Warning")

    def test_collector_must_be_private_and_exclusive(self):
        docker = Mock()
        identity = "a" * 64
        self.run_tool("rehearse", "--output", self.kit)
        config = dict(Image=profile.COLLECTOR, Labels={"io.hvo.profiling": "244-disposable"}, User="10001",
                      Entrypoint=["/otelcol-contrib"], Cmd=["--config=/config.yaml"],
                      Env=["HVO244_CAMERA=W1", "HVO244_PEER=172.20.0.3", "HVO244_PROBE=" + self.collector.probe])
        network = dict(Internal=True, Driver="bridge", Id="b" * 64, Containers={identity: {}})
        mount = dict(Destination="/config.yaml", Source=str(self.kit / "collector.yaml"), RW=False)
        item = dict(State={"Running": True, "StartedAt": "held"}, RestartCount=0, Mounts=[mount], Config=config,
                    Name="/hvo244-" + "c" * 32 + ".example.org",
                    HostConfig=dict(Privileged=False, PortBindings={}, ReadonlyRootfs=True, CapDrop=["ALL"], CapAdd=[]),
                    NetworkSettings=dict(Networks={"lab": dict(NetworkID=network["Id"], IPAddress="172.20.0.2")}))
        docker.inspect.side_effect = lambda kind, _: item if kind == "container" else network
        args = (docker, identity, self.kit, "W1")
        self.assertEqual("172.20.0.2", native.receiver(*args).address)
        for target, change in [(network, {"Internal": False}), (config, {"User": "0"}), (mount, {"RW": True}),
                               (config, {"Env": config["Env"] + ["HVO244_CAMERA=W2"]}), (item, {"RestartCount": 1}),
                               (network, {"Containers": {identity: {}, "foreign": {}}}),
                               (item["HostConfig"], {"PortBindings": {"4318/tcp": []}})]:
            with patch.dict(target, change), self.assertRaises(QualificationError):
                native.receiver(*args)
        network["Containers"]["app"] = {"IPv4Address": "172.20.0.4/24"}
        with self.assertRaises(QualificationError):
            native.receiver(*args, "app")
        network["Containers"]["app"]["IPv4Address"] = "172.20.0.3/24"
        self.assertEqual(self.collector.peer, native.receiver(*args, "app").peer)
        with self.assertRaises(QualificationError):
            native.receiver(docker, identity, self.kit, "W2", "app")

    epoch = 1797033600000  # installed_app's synthetic StartedAt

    def sample(self, batch=1, count=2, *, stamp=None, **override):
        stamp = stamp if stamp is not None else self.epoch + 30000 * batch
        values = dict(points=batch*2, frames=batch, bytes=batch, frames_start=self.epoch,
                      bytes_start=self.epoch, frames_time=stamp, bytes_time=stamp,
                      frames_value=count, bytes_value=100*count)
        values.update(override)
        return "".join(f"witness_{key} {value} {stamp}\n" for key, value in values.items()).encode()

    def test_reject_mixed_duplicate_invalid_and_unmatched_series(self):
        fixture = self.sample()
        self.assertEqual(2, native.parse_sample(fixture.replace(b" 200 ", b" 2e+02 "), 100).frames)
        for invalid in (self.sample(points=3), self.sample(bytes=2), self.sample(frames=0), self.sample(bytes_value=201),
                        self.sample(bytes_time=self.epoch), self.sample(frames_value="NaN"),
                        fixture + fixture, fixture.split(b"\n", 1)[1], fixture + b'x' * 16385,
                        fixture.replace(b"witness_frames ", b'witness_frames{peer="other"} '),
                        fixture.replace(b"30000\n", b"30001\n", 1)):
            with self.subTest(invalid=invalid[:48]), self.assertRaises(QualificationError):
                native.parse_sample(invalid, 100)

    def test_window_rejects_reset_gap_stale_and_loss(self):
        first = native.parse_sample(self.sample(), 100)
        next_sample = native.parse_sample(self.sample(2, 3), 100)
        native.check_progress(first, None, first.received, self.epoch)
        native.check_progress(next_sample, first, next_sample.received, self.epoch)
        for invalid in (self.sample(2, 3, frames_start=self.epoch+1), self.sample(3, 3),
                        self.sample(2, 1), self.sample(2, 2), self.sample(2, 3, bytes_start=self.epoch+2)):
            with self.assertRaises(QualificationError):
                native.check_progress(native.parse_sample(invalid, 100), first, next_sample.received, self.epoch)
        for args in [(None, first, first.received, self.epoch), (first, None, first.received, self.epoch+1),
                     (first, first, first.received+35001, self.epoch), (next_sample, None, next_sample.received, self.epoch)]:
            with self.assertRaises(QualificationError):
                native.check_progress(*args)

    def test_witness_timeout_and_transport_fault_close(self):
        with patch.object(native.http.client, "HTTPConnection") as client:
            client.return_value.getresponse.side_effect = TimeoutError()
            with self.assertRaises(TimeoutError):
                native.read_sample(self.collector.address, 100)
            client.return_value.close.assert_called_once()
        with patch.object(native.time, "monotonic", side_effect=[1, 67]), self.assertRaises(QualificationError):
            native.observe(Mock(), 100, Mock(), self.collector, Mock(), self.epoch)

    def test_high_water_and_six_new_contiguous_admissions(self):
        rows = [dict(capture=str(i), cursor=i, sequence=i, length=100, state="committed",
                     committedMs=self.epoch+i*20000+100, startedMs=self.epoch+i*20000) for i in range(8)]
        for change in (None, {"sequence": 4}, {"capture": "0"}, {"cursor": 4}, {"state": "quarantined"},
                       {"length": 99}, {"startedMs": self.epoch+30000}):
            batch = [row.copy() for row in rows]
            if change:
                batch[2].update(change)
            samples = [native.parse_sample(self.sample(i, n), 100) for i, n in enumerate((2, 3, 5, 6, 8), 1)]
            stamps = [s.received for s in samples]
            ledger = Mock()
            with patch.object(native, "read_sample", side_effect=samples + samples[-1:]), \
                    patch.object(native.silo, "admissions", side_effect=[batch[:s.frames] for s in samples] + [batch]), \
                    patch.object(native.time, "sleep"), patch.object(native, "exact_pairs") as exact, \
                    patch.object(native.time, "time_ns", side_effect=[ms*1_000_000 for ms in stamps[:1]+stamps+stamps[-1:]]):
                if change:
                    with self.assertRaises(QualificationError):
                        native.observe(Mock(), 100, ledger, self.collector, Mock(), self.epoch)
                    exact.assert_not_called()
                else:
                    native.observe(Mock(), 100, ledger, self.collector, Mock(), self.epoch)
                    self.assertEqual(batch[2:], exact.call_args.args[3])
                    self.assertEqual(1, ledger.write.call_args_list[0].args[0]["cursor"])
                    self.assertEqual(600, ledger.write.call_args.args[0]["bytesDelta"])
        with self.assertRaises(QualificationError):
            native.check_admissions(rows[1:], rows[:2], 100)

    def test_fetched_development_ancestry(self):
        repo = self.root / "checkout"

        def git(*args):
            return subprocess.run(["git", "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", *args],
                                  cwd=repo, input="", text=True, capture_output=True, check=True).stdout.strip()

        repo.mkdir()
        git("init", "--bare")
        git("config", "remote.origin.url", "https://github.com/HualapaiValley/HVO.SkyMonitor.git")
        tree = git("mktree")
        base = git("commit-tree", tree, "-m", "base")
        tip = git("commit-tree", tree, "-p", base, "-m", "tip")
        other = git("commit-tree", tree, "-m", "unrelated")
        ref = "refs/remotes/origin/development/v1"
        git("update-ref", ref, tip)
        with patch.object(profile.silo, "REPO", repo):
            profile.check_ancestry(base, tip)
            for commit, head in ((other, tip), (base, base), ("a"*40, tip), ("HEAD", tip)):
                with self.assertRaises(QualificationError):
                    profile.check_ancestry(commit, head)
            git("config", "remote.origin.url", "https://example.invalid/other")
            with self.assertRaises(QualificationError):
                profile.check_ancestry(base, tip)

    def test_package_refuses_unverified_reference_before_writing(self):
        self.make_assets()
        options = self.options.copy()
        options[options.index("--owner-build-ref")+1] = "arbitrary-unverified"
        self.run_tool(*options, code=2)
        # Even agreement with the operator input cannot replace the builder's original receipt.
        self.write_review(ownerBuildRef="arbitrary-unverified")
        self.run_tool(*options, code=2)
        for changes in ({"status": "withdrawn"}, {"checkedAt": self.now-901}, {"expiresAt": self.now},
                        {"phase": "rehearse"}, {"sourceCommit": "c"*40}, {"platform": "amd64"},
                        {"builderReceiptSha256": "1"*64}, {"checksumsSha256": "2"*64}, {"logLevel": "Warning"}):
            with self.subTest(changes=changes):
                self.write_review(**changes)
                self.run_tool(*self.options, code=2)
        self.decision.unlink()
        self.run_tool(*self.options, code=2)
        self.write_review()
        self.builder.unlink()
        self.run_tool(*self.options, code=2)
        self.assertFalse(self.kit.exists())

    def assert_no_effects(self, args):
        with patch.object(native.silo, "check_root") as root, patch.object(native, "Docker") as docker, \
                patch.object(native.silo, "install_release") as install, patch.object(native, "read_sample") as read:
            with self.assertRaises((QualificationError, ValueError, OSError, profile.assets.VerificationError)):
                native.rehearse(args)
            for boundary in (root, docker, install, read):
                boundary.assert_not_called()
        self.assertFalse(args.root.exists())
        self.assertFalse(args.output.exists())

    def test_use_needs_current_separate_scope_and_rechecks_the_receipt(self):
        self.make_assets()
        result = self.run_tool(*self.options)
        original = self.decision.read_bytes()
        args = self.use_review(result)
        options = ["check-use", "--camera", args.camera, "--release-dir", self.assets, "--kit", self.kit,
                   "--plan-sha256", args.plan_sha256, "--operator-dir", self.operator]
        self.assertEqual({"bindingsMatch": True, "qualification": "incomplete"}, self.run_tool(*options))
        self.ancestry.assert_called_with(self.commit, self.review["developmentTip"])
        self.decision.write_bytes(original)
        self.run_tool(*options, code=2)
        self.assert_no_effects(args)
        for changes in ({"phase": "package"}, {"status": "revoked"}, {"status": "superseded"},
                        {"checkedAt": self.now}, {"expiresAt": self.now+10}, {"checkedAt": self.now+11},
                        {"checkedAt": True}, {"ownerBuildRef": "arbitrary-unverified"}, {"sourceCommit": "0"*40},
                        {"ownerBuildRef": "--help"}, {"ownerBuildRef": " "}, {"checkedAt": self.now-901},
                        {"camera": "W1"}, {"logLevel": "Warning"}, {"planSha256": "0"*64},
                        {"platform": "amd64"}, {"branch": "main"}, {"checksumsSha256": "1"*64},
                        {"unexpected": True}, {"builderReceiptSha256": "2"*64}):
            with self.subTest(changes=changes):
                self.write_review(**changes)
                self.assert_no_effects(args)
        self.write_review()
        self.ancestry.side_effect = QualificationError("not an ancestor")
        self.assert_no_effects(args)
        self.ancestry.side_effect = None
        self.decision.unlink()
        self.assert_no_effects(args)
        self.write_review()
        self.builder.unlink()
        self.assert_no_effects(args)

    def test_verification_rejects_mid_check_expiry_and_changed_evidence(self):
        self.make_assets()
        args = self.use_review(self.run_tool(*self.options))
        verify = profile.assets.verify_release

        def expire(*params):
            verify(*params)
            self.clock.return_value = self.review["checkedAt"] + profile.MAX_CHECK_AGE + 1

        def replace_kit(*params):
            verify(*params)
            (self.kit / "W2.json").write_text("{}")

        with patch.object(profile.assets, "verify_release", side_effect=expire):
            self.assert_no_effects(args)
        self.clock.return_value = self.review["checkedAt"]
        with patch.object(profile.assets, "verify_release", side_effect=replace_kit):
            self.assert_no_effects(args)

    def test_receipt_requires_matching_platform_and_no_attestation_upgrade(self):
        self.make_assets()
        receipt = json.loads(self.builder.read_bytes())
        observations = {"platform": "arm64", "siloDigests": [], "cameraAgentStateContractLabel": None}
        for changes in ({"verdict": "blocked"}, {"attestationsVerified": True},
                        {"release": dict(receipt["release"], provenanceVerified=True)},
                        {"installedObservations": dict(observations, platform="amd64")}):
            self.builder.write_text(json.dumps({**receipt, **changes}))
            self.write_review(builderReceiptSha256=digest(self.builder))
            self.run_tool(*self.options, code=2)
            self.assertFalse(self.kit.exists())
        self.builder.write_text(json.dumps(dict(receipt, installedObservations=observations)))
        self.review["builderReceiptSha256"] = digest(self.builder)
        self.write_review()
        args = self.use_review(self.run_tool(*self.options))
        profile.check_use(args)
        # Even a second valid receipt for identical bytes cannot silently replace the original.
        self.builder.write_text(json.dumps(receipt))
        self.write_review(builderReceiptSha256=digest(self.builder))
        self.assert_no_effects(args)

    def test_receipt_and_operator_evidence_cannot_be_taken_from_the_kit(self):
        self.make_assets()
        args = self.use_review(self.run_tool(*self.options))
        binding = (self.kit / "build.json").read_bytes()
        self.assertNotIn(b"pass", binding)
        self.builder.write_bytes(binding)
        self.write_review(builderReceiptSha256=digest(self.builder))
        self.run_tool("check-use", "--camera", args.camera, "--release-dir", self.assets, "--kit", self.kit,
                      "--plan-sha256", args.plan_sha256, "--operator-dir", self.operator, code=2)
        self.assert_no_effects(args)
        self.builder.unlink()
        self.builder.symlink_to(self.kit / "build.json")
        self.assert_no_effects(args)
        args.operator_dir = self.kit
        self.assert_no_effects(args)

    def test_rehashed_plan_and_changed_assets_fail_before_installed_actions(self):
        self.make_assets()
        args = self.use_review(self.run_tool(*self.options))
        plan_path = self.kit / "plan.json"
        original = plan_path.read_bytes()
        plan = json.loads(original)
        plan["package"]["configDigest"] = "sha256:" + "0"*64
        plan_path.write_text(profile.encode(plan))
        args.plan_sha256 = digest(plan_path)
        self.assert_no_effects(args)
        self.write_review(planSha256=args.plan_sha256)
        self.assert_no_effects(args)
        plan_path.write_bytes(original)
        args.plan_sha256 = digest(plan_path)
        self.write_review()
        (self.assets / "camera.oci.tar").write_bytes(b"changed")
        self.assert_no_effects(args)

    def test_changed_package_never_reaches_installer(self):
        args = Mock(pre_beta_unattested=False, expect_checksums_sha256="a" * 64)
        with patch.object(native.silo, "verified_release", return_value=(None, None, None, {"checksumsSha256": "b" * 64})), \
                patch.object(native.silo, "installer") as installer, self.assertRaises(QualificationError):
            native.silo.install_release(args, Mock(), Mock(), self.root, "arm64", "instance", "id",
                                        prepare_held=Mock(), profiling=Mock())
        installer.assert_not_called()

    def installed_app(self, docker, instance):
        docker.project = "hvo-skymonitor-" + instance.replace("-", "")
        docker.native_arch.return_value = "arm64"
        labels = {native.INSTANCE_LABEL: instance, native.PROJECT_LABEL: docker.project,
                  "com.docker.compose.service": "cameraagent"}
        docker.inspect.return_value = dict(
            State={"Running": True, "StartedAt": "2026-12-12T00:00:00Z"}, RestartCount=0,
            HostConfig=dict(Privileged=False, ReadonlyRootfs=True, CapDrop=["ALL"], CapAdd=[]),
            Config={"User": "1234:1234", "Labels": labels},
            NetworkSettings={"Networks": {"fixture": {"NetworkID": "internal"}}})

    def test_unrelated_receiver_traffic_cannot_satisfy_rehearsal(self):
        self.make_assets()
        plan = self.run_tool(*self.options)
        args = self.use_review(plan)
        docker = Mock()
        instance = native.uuid.uuid4()
        self.installed_app(docker, str(instance))
        reply = Mock(status=200)
        reply.read.side_effect = [
            b"", b'otelcol_receiver_accepted_metric_points_total{receiver="other"} 1\n',
            b'otelcol_receiver_accepted_metric_points_total{receiver="other"} 2\n']
        with patch.object(native, "Docker", return_value=docker), patch.object(native.uuid, "uuid4", return_value=instance), \
                patch.object(native.shutil, "disk_usage", return_value=Mock(free=2**36)), \
                patch.object(native, "receiver", return_value=self.collector), \
                patch.object(native.http.client, "HTTPConnection") as connection, \
                patch.object(native, "exact_pairs"), patch.object(native.silo, "check_root", return_value=args.root), \
                patch.object(native.silo, "install_release", return_value=(
                    Mock(), None, None, None, None, {"source": {}}, "app", None)), \
                patch.object(native.silo, "cleanup_run") as cleanup:
            connection.return_value.getresponse.return_value = reply
            with self.assertRaisesRegex(QualificationError, "unexpected or duplicate series"):
                native.rehearse(args)
            self.assertEqual(2, reply.read.call_count)
            cleanup.assert_called_once()

    def test_rehearsal_cleanup_after_success_and_interruption(self):
        self.make_assets()
        receipt = self.run_tool(*self.options)
        args = self.use_review(receipt)
        docker = Mock()
        docker.native_arch.return_value = "arm64"
        seen = []

        def install(args, runner, host, root, arch, instance, invocation, *, prepare_held, profiling):
            self.installed_app(docker, instance)
            self.installed_files(root, profiling.camera_bytes)
            source = {"cameraFixtureSha256": digest(args.camera_config)}
            with patch.dict(docker.inspect.return_value["State"], Running=False):
                prepare_held(root, "app", source)
            if case == "restart":
                docker.inspect.return_value["RestartCount"] = 1
            if case == "instance":
                docker.inspect.return_value["Config"]["Labels"][native.INSTANCE_LABEL] = "different"
            seen.append((root / "config/secrets/Telemetry__ProductionProfiling").read_text())
            return Mock(), None, None, None, None, {"source": source}, "app", None

        for case in ("normal", "interrupted", "loss", "restart", "instance"):
            args.output = self.root / case
            args.root = self.root / ("temp-" + case)
            with patch.object(native, "Docker", return_value=docker), \
                    patch.object(native.shutil, "disk_usage", return_value=Mock(free=2**36)), \
                    patch.object(native, "receiver", return_value=self.collector), \
                    patch.object(native, "read_sample", return_value=None), \
                    patch.object(native, "observe") as observe, \
                    patch.object(native.silo, "check_root", return_value=args.root), \
                    patch.object(native.silo, "install_release", side_effect=install), \
                    patch.object(native.silo, "cleanup_run") as cleanup:
                if case == "normal":
                    native.rehearse(args)
                elif case in ("restart", "instance"):
                    message = "unexpected installed instance" if case == "instance" else "app, Collector or network changed"
                    with self.assertRaisesRegex(QualificationError, message):
                        native.rehearse(args)
                    observe.assert_not_called()
                else:
                    observe.side_effect = InterruptedError if case == "interrupted" else ConnectionError
                    with self.assertRaises(observe.side_effect):
                        native.rehearse(args)
                cleanup.assert_called_once()
                events = [json.loads(line) for line in (args.output / "rehearsal.jsonl").read_text().splitlines()]
                self.assertTrue(all(e["qualification"] == "incomplete" for e in events))
                self.assertEqual("cleanup" if case == "normal" else "aborted", events[-1]["kind"])
        self.assertEqual(["Enabled"] * 5, seen)

    def installed_files(self, instance, fixture=None):
        silo = native.silo
        (instance / "config/secrets").mkdir(parents=True)
        (instance / "state/raw").mkdir(parents=True)
        silo.create_file(instance / "config/camera-module.json", "{}")
        silo.create_file(instance / "config/secrets/CameraAgent__ConfigFilePath",
                         silo.INSTALLER_CAMERA_PATH if fixture is None else silo.FIXTURE_CAMERA_PATH)
        # Independently mirror fresh, post-bootstrap installer output. Only
        # setting names come from product source. All values here are dummies.
        cli = silo.REPO / "src/HVO.SkyMonitor.Deployment.Cli"
        defaults = (cli / "ComposeDeployment.cs").read_text().split(
            "var settings = new Dictionary<string, string>(StringComparer.Ordinal)", 1)[1].split(
            "if (passwordAuthorityEnabled)", 1)[0]
        keys = set(re.findall(r'\["(\w+)"\]', defaults))
        keys.update(re.findall(r'public const string \w+Setting = "(CameraAgent__Silo__\w+)"',
                               (cli / "SiloRuntime.cs").read_text()))
        keys.remove("CameraAgent__Silo__WriterAuthoritySha256")
        keys.add("CameraAgent__FirstBootPause__Id")
        self.assertEqual(34, len(keys))
        for key in keys - {"CameraAgent__ConfigFilePath"}:
            (instance / "config/secrets" / key).write_text("private-fixture-only")
        if fixture is not None:
            (instance / silo.FIXTURE_CAMERA_FILE).write_bytes(fixture)

    def assert_child_reaped(self, children, marker):
        (child,) = children
        self.assertEqual(-signal.SIGKILL, child.returncode)
        self.assert_pid_reaped(child.pid, marker)

    def assert_pid_reaped(self, pid, marker):
        with self.assertRaises(ChildProcessError):
            os.waitpid(pid, os.WNOHANG)
        self.assertFalse(marker.exists())

    def assert_helper_exited(self, child, marker, *, missed_group):
        self.assertEqual(missed_group, child.missed_group)
        self.assertIsNotNone(child.helper)
        self.assertTrue(select.select([child.helper], [], [], 0.35)[0], "same-group helper survived")
        time.sleep(1.05)
        self.assertFalse(marker.exists())

    def exercise_install(self, point=None, change=None, *, ordinary=False, stop_at=None, cli=False,
                         launch_signal=None, launch_group=None):
        # Use the actual staging, fixture and cleanup code without a socket,
        # credentials, containers or an owner service.
        args = self.use_review(self.result)
        work = Path(self.enterContext(tempfile.TemporaryDirectory(dir=self.root)))
        for key in ("release_dir", "operator_dir", "kit"):
            setattr(args, key, native.shutil.copytree(getattr(args, key), work / key))
        args.root, args.output = work / "work", work / "out"
        marker = work / "late-installer"
        approval = args.operator_dir / "operator.json"
        check = self.review.copy()
        if change == "expiry":
            check["expiresAt"] = check["checkedAt"] + 30
            approval.write_text(json.dumps(check))
        if change == "last-second":
            check["expiresAt"] = check["checkedAt"] + 901
            approval.write_text(json.dumps(check))
            self.clock.return_value = check["checkedAt"] + 900
        silo = native.silo
        stage, fixture = silo.verified_release, silo.installed_camera_fixture
        installer, cleanup_run = silo.installer, silo.cleanup_run
        docker, agent = Mock(), Mock()
        docker.native_arch.return_value = "arm64"
        agent.sample.return_value = None
        agent.ready.return_value = {"inForce": True, "resumed": False}
        instance = None
        effects, injections = [], []
        attempts, scrubs, bindings = [], [], []
        failed_cleanup = stop_at in ("cleanup-error", "replaced")
        late = stop_at in ("scrub", "record", "record-error", "abort-error", "closed", "restore")
        unbound = stop_at == "unbound"
        set_timer = signal.setitimer
        set_handler = signal.signal
        write, close = silo.Ledger.write, silo.Ledger.close
        configure = native.configure
        remove = silo.remove_tree
        identity = silo._capture_directory_identity

        def interrupt(site, signum):
            if stop_at != site:
                return
            attempts.append(site)
            if len(attempts) > 1:
                return  # a swallowed signal must fail the attempt count without hanging this test
            remaining = signal.getitimer(signal.ITIMER_REAL)[0]
            if late or site == "unwinding":
                self.assertEqual(0, remaining)
            else:
                self.assertTrue(0 < remaining <= 900)
            if site == "alarm":
                # Expire the already armed outer timer inside retry(agent.ready).
                set_timer(signal.ITIMER_REAL, 0.005)
                native.time.sleep(0.1)
            else:
                signal.raise_signal(signum)

        def bind(path):
            if path == args.root and not attempts:
                if unbound:
                    (path / "foreign").write_text("untouched")
                    interrupt("unbound", signal.SIGHUP)
                    return None, False
                interrupt("bind", signal.SIGTERM)
            captured = identity(path)
            if path == args.root:
                bindings.append(captured[0])
            return captured

        def record(ledger, row):
            if row["kind"] == "cleanup":
                interrupt("record", signal.SIGALRM)
                interrupt("record-error", signal.SIGTERM)
                interrupt("abort-error", signal.SIGINT)
                if stop_at == "record-error":
                    raise OSError("private-write-error")
            if row["kind"] == "aborted" and stop_at == "abort-error":
                raise OSError("private-abort-error")
            write(ledger, row)

        def finish(ledger):
            close(ledger)
            interrupt("closed", signal.SIGHUP)

        def handler(sig, action):
            if sig == signal.SIGINT and not isinstance(action, native.StopHandler):
                interrupt("restore", sig)
            return set_handler(sig, action)

        def scrub(path, root, **kwargs):
            if instance and path == instance / "config":
                scrubs.append(kwargs["expected_root_identity"])
                interrupt("scrub", signal.SIGHUP)
                interrupt("unwinding", signal.SIGTERM)
                if stop_at == "ready":
                    signal.raise_signal(signal.SIGTERM)  # repeat during teardown
            return remove(path, root, **kwargs)

        def ready():
            if "activate" not in effects:
                if stop_at == "unwinding":
                    raise QualificationError("private-readiness-failure")
                interrupt("ready", signal.SIGINT)
                interrupt("alarm", signal.SIGALRM)
                if stop_at == "replaced":
                    args.root.rename(work / "original")
                    args.root.mkdir()
                    (args.root / "foreign").write_text("untouched")
                    interrupt("replaced", signal.SIGTERM)
                if stop_at == "cleanup-error":
                    docker.cleanup.side_effect = QualificationError("private-failure-detail")
                    interrupt("cleanup-error", signal.SIGHUP)
            return agent.ready.return_value

        def wait(*params):
            inject("resume" if "activate" in effects else "activate")
            original = docker.inspect

            def inspect(*args, **kwargs):
                interrupt("resume" if "activate" in effects else "inspect", signal.SIGTERM)
                return original(*args, **kwargs)

            with patch.object(docker, "inspect", inspect):
                wait_healthy(*params)

        agent.ready.side_effect = ready
        wait_healthy = silo.wait_healthy

        def inject(when):
            if when != point:
                return
            injections.append(when)
            if change == "expiry":
                self.clock.return_value = check["expiresAt"]
            elif change == "age901":
                self.clock.return_value = check["checkedAt"] + 901
            elif change == "withdrawn":
                approval.write_text(json.dumps(dict(check, status="withdrawn")))
            elif change == "replacement":
                approval.write_text(json.dumps(dict(check, expiresAt=check["expiresAt"] + 1)))
            elif change == "receipt":
                (args.operator_dir / "builder.json").write_text("{}")
            elif change == "fixture":
                (instance / silo.FIXTURE_CAMERA_FILE).write_text("{}")
            elif change == "settings":
                (instance / "config/secrets/OTEL_RESOURCE_ATTRIBUTES").write_text("hvo.profile=W1")
            elif change == "path":
                (instance / "config/secrets/CameraAgent__ConfigFilePath").write_text(silo.INSTALLER_CAMERA_PATH)
            elif change.startswith("inventory:"):
                settings = instance / "config/secrets"
                key = change.split(":", 1)[1]
                existing = settings / "CameraAgent__Silo__SecretKey"
                if key == "missing":
                    existing.unlink()
                elif key == "mutate":
                    existing.write_text("mutated-private-value")
                elif key in ("symlink", "directory", "hardlink", "mode"):
                    existing.unlink()
                    if key == "symlink":
                        existing.symlink_to(approval)
                    elif key == "directory":
                        existing.mkdir()
                    elif key == "hardlink":
                        existing.hardlink_to(approval)
                    else:
                        existing.write_text("fixture")
                        existing.chmod(0o644)
                elif key == "alias":
                    name = "CameraAgent__ConfigFilePath" if when == "held" else "OTEL_EXPORTER_OTLP_ENDPOINT"
                    (settings / name).rename(settings / name.lower())
                else:
                    (settings / key).write_text("foreign-private-value")
            else:
                path = {"kit": args.kit / "W2.json", "plan": args.kit / "plan.json",
                        "source": args.release_dir / "camera.oci.tar", "staged": args.root / "release/camera.oci.tar",
                        "catalog": args.root / "catalog/stars/catalog",
                        "sums": args.root / "release/SHA256SUMS"}[change]
                path.write_text("{}")

        def verified(*params, **kwargs):
            result = stage(*params, **kwargs)
            inject("stage")
            return result

        @contextlib.contextmanager
        def empty_file(*_):
            inject("install")
            yield None

        def install(_runner, _docker, _path, command, _log):
            nonlocal instance
            effects.append(command[0])
            if stop_at == "launch":
                stub = work / "installer"
                stub.write_text(f"#!{sys.executable}\n" + delayed_marker(marker))
                stub.chmod(0o700)
                docker.env = {}
                started = time.monotonic()
                try:
                    return installer(_runner, _docker, stub, command, _log)
                finally:
                    if launch_signal is not None:
                        self.assertLess(time.monotonic() - started, 0.35)
            if command[0] == "install":
                key = command[command.index("--instance-id") + 1]
                self.installed_app(docker, key)
                instance = silo.deployment_paths(args.root, key)
                self.installed_files(instance)

        def configure_fixture(*params, **kwargs):
            result = fixture(*params, **kwargs)
            inject("held")
            return result

        def configure_held(*params):
            settings = configure(*params)
            inject("start")
            return settings

        def docker_action(*command, **kwargs):
            if command[0] == "container":
                docker.inspect.return_value["State"]["Running"] = command[1] == "start"
                if command[1] == "stop" and "activate" in effects:
                    inject("restart")
            if command[1] in ("connect", "start"):
                effects.append(command[1])

        def activate(*params, **kwargs):
            effects.append("activate")
            self.assertEqual(json.loads(profile.fixture("W2")), kwargs["fixture_config"])
            if ordinary:
                self.assertNotIn("before_change", kwargs)
                return
            if point == "restart" or change == "restart-ok":
                kwargs["restart_host"]()
            inject("write")
            kwargs["before_change"]()
            effects.append("write")

        def clean(*params, **kwargs):
            if launch_signal is not None:
                self.assert_pid_reaped(children.pid, marker)
                if launch_group is not None:
                    self.assert_helper_exited(children, marker, missed_group=launch_group == "race")
            elif stop_at == "launch":
                self.assert_child_reaped(children, marker)
            return cleanup_run(*params, **kwargs)

        launch = contextlib.nullcontext()
        if launch_signal is not None:
            launch = stalled_launch(marker, stopped=True, signum=launch_signal, set_timer=set_timer, group=launch_group)
        elif stop_at == "launch":
            launch = track_children(lambda: interrupt("launch", signal.SIGTERM))
        docker.run.side_effect = docker_action
        with launch as children, patch.object(native, "Docker", return_value=docker), \
                patch.object(native.shutil, "disk_usage", return_value=Mock(free=2**36)), \
                patch.object(native, "receiver", return_value=self.collector), \
                patch.object(native, "read_sample", side_effect=lambda *_: inject("preflight")), \
                patch.object(native, "configure", configure_held), \
                patch.object(native, "observe") as observe, \
                patch.object(silo, "cleanup_run", side_effect=clean) as cleanup, \
                patch.multiple(silo, check_root=Mock(return_value=args.root), verified_release=verified,
                               free_port=Mock(return_value=1), installer=install, BOOT_ID=Mock(),
                               _generate_owner_password=Mock(return_value=None),
                               _private_password_file=empty_file,
                               installed_agent=Mock(return_value=(agent, "silo", {}, "image")),
                               installed_application=Mock(return_value="app"), campaign_installation=Mock(return_value={}),
                               nvme_backed=Mock(return_value=True), installed_camera_fixture=configure_fixture,
                               wait_healthy=wait, remove_tree=scrub, _capture_directory_identity=bind,
                               activate_camera_fixture=activate):
            silo.BOOT_ID.read_text.return_value = "synthetic"
            if ordinary:
                approval.unlink()
                args.root.mkdir()
                plain = SimpleNamespace(release_dir=args.release_dir, release_tag=self.commit, archive_profile=None,
                                        pre_beta_unattested=False, phase="campaign", camera_config=args.kit / "W2.json")
                silo.install_release(plain, Mock(), docker, args.root, "arm64", str(native.uuid.uuid4()), "ordinary")
                self.assertEqual(["install", "start", "activate", "first-resume"], effects)
                return
            if stop_at or cli:
                argv = ["rehearse", "--disposable-install"]
                for name, value in vars(args).items():
                    argv.extend(["--" + name.replace("_", "-"), str(value)])
                out, err = io.StringIO(), io.StringIO()
                self.addCleanup(os.umask, os.umask(0o077))
                previous = {sig: signal.getsignal(sig) for sig in
                            (signal.SIGINT, signal.SIGHUP, signal.SIGTERM, signal.SIGALRM)}
                with patch.object(sys, "argv", argv), patch.object(signal, "setitimer", wraps=set_timer) as timer, \
                        patch.object(signal, "signal", handler), patch.multiple(silo.Ledger, write=record, close=finish), \
                        contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                    self.assertEqual(1 if stop_at else 0, native.main())
                self.assertEqual([stop_at] if stop_at and launch_signal is None else [], attempts)
                self.assertEqual([(signal.ITIMER_REAL, 900), (signal.ITIMER_REAL, 0)],
                                 [call.args for call in timer.call_args_list])
                self.assertEqual(previous, {sig: signal.getsignal(sig) for sig in previous})
                self.assertEqual((0, 0), signal.getitimer(signal.ITIMER_REAL))
                if stop_at:
                    self.assertEqual("", out.getvalue())
                    reason = "RehearsalStopped"
                    if failed_cleanup or unbound or stop_at == "unwinding":
                        reason = "QualificationError"
                    if stop_at in ("record-error", "abort-error"):
                        reason = "OSError"
                    self.assertEqual(f"Installed rehearsal stopped: {reason}\n", err.getvalue())
                else:
                    self.assertEqual("", err.getvalue())
                    self.assertEqual("Six exact pairs and matching ingress counters. Qualification incomplete.\n",
                                     out.getvalue())
                permitted = ["install", "connect", "start", "activate", "write", "first-resume"]
                limit = {"bind": 0, "unbound": 0, "launch": 1, "ready": 3, "alarm": 3, "inspect": 3, "resume": 5,
                         "cleanup-error": 3, "replaced": 3, "unwinding": 3}
                self.assertEqual(permitted if late or not stop_at else permitted[:limit[stop_at]], effects)
                self.assertEqual(int(late or not stop_at), observe.call_count)
            elif point is None:
                native.rehearse(args)
                observe.assert_called_once()
                restart = ["start"] if change == "restart-ok" else []
                self.assertEqual(["install", "connect", "start", "activate", *restart, "write", "first-resume"], effects)
            else:
                with self.assertRaises((QualificationError, profile.assets.VerificationError)):
                    native.rehearse(args)
                self.assertEqual([point], injections)
                observe.assert_not_called()
                allowed = {"preflight": [], "stage": [], "install": [], "held": ["install"],
                           "start": ["install", "connect"],
                           "activate": ["install", "connect", "start"],
                           "restart": ["install", "connect", "start", "activate"],
                           "write": ["install", "connect", "start", "activate"],
                           "resume": ["install", "connect", "start", "activate", "write"]}
                self.assertEqual(allowed[point], effects)
            if stop_at == "replaced" or unbound:
                self.assertEqual("untouched", (args.root / "foreign").read_text())
            elif stop_at == "cleanup-error":
                self.assertTrue(args.root.exists())
                self.assertFalse((instance / "config").exists())
            else:
                self.assertFalse(args.root.exists())
            if point == "preflight":
                cleanup.assert_not_called()
                self.assertFalse(args.output.exists())
                return
            if unbound:
                cleanup.assert_not_called()
                docker.cleanup.assert_not_called()
            else:
                cleanup.assert_called_once()
                (binding,) = bindings
                self.assertIsNotNone(binding)
                self.assertEqual(binding, cleanup.call_args.kwargs["expected_root_identity"])
                self.assertEqual((docker, args.root), cleanup.call_args.args[:2])
                if instance:
                    self.assertEqual(instance.name, cleanup.call_args.args[2])
                docker.cleanup.assert_called_once()
            events = [json.loads(line) for line in (args.output / "rehearsal.jsonl").read_text().splitlines()]
            expected = ["start"]
            if not point and (not stop_at or late):
                expected.append("installed")
            if not (unbound or failed_cleanup or stop_at == "record-error"):
                expected.append("cleanup")
            if point or (stop_at and stop_at not in ("closed", "restore", "abort-error")):
                expected.append("aborted")
                if stop_at:
                    self.assertEqual(reason, events[-1]["type"])
            if stop_at:
                if instance:
                    self.assertEqual([cleanup.call_args.kwargs["expected_root_identity"]], scrubs)
                self.assertTrue(approval.exists())
            self.assertEqual(expected, [event["kind"] for event in events])
            self.assertTrue(all(event["qualification"] == "incomplete" for event in events))
            self.assertNotIn("private-", json.dumps(events))

    def test_cli_stop_escapes_both_retries_and_finishes_owned_scrub(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        for site in ("bind", "unbound", "ready", "inspect", "alarm", "resume", "scrub", "cleanup-error",
                     "replaced", "unwinding", "record", "record-error", "abort-error", "closed", "restore"):
            with self.subTest(site=site):
                self.exercise_install(stop_at=site)

    def test_cli_reaps_installer_before_owned_cleanup(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        self.exercise_install(stop_at="launch")

    def test_cli_reaps_stopped_preexec_installer_before_owned_cleanup(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        for signum in STOP_SIGNALS:
            with self.subTest(signal=signum):
                self.exercise_install(stop_at="launch", launch_signal=signum)

    def test_cli_kills_late_process_group_before_owned_cleanup(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        self.exercise_install(stop_at="launch", launch_signal=signal.SIGTERM, launch_group="race")

    def test_stop_kills_established_and_late_process_groups_before_reap(self):
        for group in ("established", "race"):
            with self.subTest(group=group):
                marker = self.root / "late-helper"
                stop = native.StopHandler()
                previous = signal.signal(signal.SIGTERM, stop)
                try:
                    with stalled_launch(marker, stopped=True, signum=signal.SIGTERM, group=group) as child:
                        with self.assertRaises(native.RehearsalStopped):
                            native.Commands(30, command_scope=stop.command_scope).run([sys.executable, "-c", "pass"])
                        self.assert_pid_reaped(child.pid, marker)
                        self.assert_helper_exited(child, marker, missed_group=group == "race")
                finally:
                    signal.signal(signal.SIGTERM, previous)

    def test_stop_after_fork_before_pid_registration_reaps_child(self):
        marker = self.root / "late-child"
        stop = native.StopHandler()
        fork_exec = subprocess._fork_exec
        pid = None

        def fork_and_stop(*args):
            nonlocal pid
            pid = fork_exec(*args)
            signal.raise_signal(signal.SIGTERM)
            return pid

        previous = signal.signal(signal.SIGTERM, stop)
        try:
            with patch.object(subprocess, "_fork_exec", fork_and_stop):
                with self.assertRaises(native.RehearsalStopped):
                    native.Commands(10, command_scope=stop.command_scope).run(
                        [sys.executable, "-c", delayed_marker(marker)])
            self.assertIsNotNone(pid)
            self.assert_pid_reaped(pid, marker)
            time.sleep(2.05)
            self.assertFalse(marker.exists())
        finally:
            signal.signal(signal.SIGTERM, previous)
            if pid is not None:
                with contextlib.suppress(ChildProcessError):
                    if os.waitpid(pid, os.WNOHANG)[0] == 0:
                        os.kill(pid, signal.SIGKILL)
                        os.waitpid(pid, 0)

    def test_command_disables_vfork_without_a_preexec_hook(self):
        with patch.object(subprocess, "_fork_exec", wraps=subprocess._fork_exec) as fork:
            self.assertEqual("ready\n", native.Commands(10).run([sys.executable, "-c", "print('ready')"]))
        fork.assert_called_once()
        args = fork.call_args.args
        self.assertIsNone(args[21])  # preexec_fn
        if sys.version_info < (3, 14):
            self.assertIs(args[22], False)  # allow_vfork
        else:
            self.assertNotEqual(-1, args[17])  # gid

    def test_stop_during_command_launch_reaps_child(self):
        lines, first = inspect.getsourcelines(native.Commands.run)
        (after_launch,) = [i for i, line in enumerate(lines, first) if line.strip() == "with interruptible():"]
        reap = runtime._CommandProcess.terminate_and_reap
        lines, first = inspect.getsourcelines(reap)
        (before_wait,) = [i for i, line in enumerate(lines, first) if "self._wait_for_exit()" in line]

        for signum in STOP_SIGNALS:
            for site in ("spawn", "before try", "direct handler"):
                with self.subTest(signal=signum, site=site):
                    marker = self.root / "late-child"
                    stop = native.StopHandler()
                    delivered = []

                    def send_stop():
                        delivered.append(site)
                        if site == "direct handler":
                            stop(signum, None)
                        else:
                            os.kill(os.getpid(), signum)
                        if site == "direct handler":
                            self.assertTrue(stop.requested)

                    def trace(frame, event, _arg):
                        if frame.f_code.co_qualname == "Commands.run.<locals>.execute":
                            if event == "line" and frame.f_lineno == after_launch and site != "spawn":
                                send_stop()
                            return trace
                        if frame.f_code is not reap.__code__:
                            return None
                        if event == "line" and frame.f_lineno == before_wait:
                            delivered.append("reap")
                            signal.raise_signal(signum)
                        return trace

                    def spawned():
                        if site == "spawn":
                            send_stop()

                    previous = signal.signal(signum, stop)
                    previous_trace = sys.gettrace()
                    try:
                        with track_children(spawned) as children:
                            sys.settrace(trace)
                            try:
                                with self.assertRaises(native.RehearsalStopped):
                                    native.Commands(10, command_scope=stop.command_scope).run(
                                        [sys.executable, "-c", delayed_marker(marker)])
                            finally:
                                sys.settrace(previous_trace)
                            self.assertEqual([site, "reap"], delivered)
                            self.assertTrue(stop.requested)
                            self.assert_child_reaped(children, marker)
                    finally:
                        signal.signal(signum, previous)

    def test_command_timeout_and_next_command_with_or_without_stop_scope(self):
        for scope in (None, native.StopHandler().command_scope):
            with self.subTest(guarded=scope is not None):
                marker = self.root / "timed-out-child"
                runner = native.Commands(10, command_scope=scope)
                with track_children(lambda: None) as children:
                    with self.assertRaises(subprocess.TimeoutExpired):
                        runner.run([sys.executable, "-c", delayed_marker(marker)], seconds=0.1)
                    self.assert_child_reaped(children, marker)
                result = runner.run([sys.executable, "-c", "print(input())"], data="ready\n")
                self.assertEqual("ready\n", result)

    def test_stop_interrupts_slow_or_stopped_preexec_child(self):
        for stopped in (False, True):
            for signum in STOP_SIGNALS:
                with self.subTest(stopped=stopped, signal=signum):
                    marker = self.root / "late-preexec"
                    stop = native.StopHandler()
                    previous = signal.signal(signum, stop)
                    try:
                        with stalled_launch(marker, stopped=stopped, signum=signum) as child:
                            start = time.monotonic()
                            with self.assertRaises(native.RehearsalStopped):
                                native.Commands(30, command_scope=stop.command_scope).run(
                                    [sys.executable, "-c", delayed_marker(marker)], seconds=30)
                            self.assertLess(time.monotonic() - start, 0.35)
                            self.assert_pid_reaped(child.pid, marker)
                    finally:
                        if signum == signal.SIGALRM:
                            signal.setitimer(signal.ITIMER_REAL, 0)
                        signal.signal(signum, previous)

    def test_timeout_interrupts_preexec_and_preserves_deferred_scope(self):
        for deferred in (False, True):
            with self.subTest(deferred=deferred):
                marker = self.root / "late-preexec"
                stop = native.StopHandler()
                stop.deferred = deferred
                scope = stop.command_scope if deferred else None
                runner = native.Commands(10, command_scope=scope)
                previous = signal.signal(signal.SIGTERM, stop)
                try:
                    with stalled_launch(marker, stopped=deferred,
                                        signum=signal.SIGTERM if deferred else None) as child:
                        start = time.monotonic()
                        command = [sys.executable, "-c", delayed_marker(marker)]
                        with self.assertRaises(subprocess.TimeoutExpired) as expired:
                            runner.run(command, seconds=0.1)
                        self.assertEqual((command, 0.1), (expired.exception.cmd, expired.exception.timeout))
                        self.assertLess(time.monotonic() - start, 0.35)
                        self.assert_pid_reaped(child.pid, marker)
                finally:
                    signal.signal(signal.SIGTERM, previous)
                self.assertEqual(deferred, stop.deferred)
                self.assertEqual(deferred, stop.requested)
                self.assertEqual("ready\n", runner.run([sys.executable, "-c", "print('ready')"]))

    def test_exec_errors_keep_errno_filename_and_allow_another_command(self):
        runner = native.Commands(10)
        missing = str(self.root / "missing")
        for command, cwd in (([missing], None), ([sys.executable], missing)):
            with self.subTest(cwd=cwd), self.assertRaises(FileNotFoundError) as failed:
                runner.run(command, cwd=cwd)
            self.assertEqual(missing, failed.exception.filename)
        self.assertEqual("ready\n", runner.run([sys.executable, "-c", "print('ready')"]))

    def test_stop_after_waitpid_keeps_reaped_pid_out_of_signal_targets(self):
        stop = native.StopHandler()
        waitid = os.waitid

        def stop_after_reap(idtype, ident, flags):
            result = waitid(idtype, ident, flags)
            if result is not None and not flags & os.WNOWAIT:
                stop(signal.SIGTERM, None)
            return result

        with track_children(lambda: None) as children, patch.object(os, "waitid", stop_after_reap), \
                patch.object(os, "killpg") as kill_group, patch.object(os, "kill") as kill_child:
            with self.assertRaises(native.RehearsalStopped):
                native.Commands(10, command_scope=stop.command_scope).run([sys.executable, "-c", "pass"])
            (child,) = children
            self.assertEqual(0, child.returncode)
            self.assert_pid_reaped(child.pid, self.root / "unused")
            kill_group.assert_not_called()
            kill_child.assert_not_called()

    def test_unscoped_sigint_at_reap_keeps_pid_out_of_signal_targets(self):
        waitpid = os.waitpid
        waitid = os.waitid
        try_wait = runtime._CommandProcess._try_wait
        runner = native.Commands(10)
        previous_mask = signal.pthread_sigmask(signal.SIG_BLOCK, {signal.SIGUSR1})
        previous_handler = signal.signal(signal.SIGINT, signal.default_int_handler)
        try:
            expected_mask = signal.pthread_sigmask(signal.SIG_UNBLOCK, {signal.SIGINT}) - {signal.SIGINT}
            for site in ("waitid", "_try_wait"):
                with self.subTest(site=site):
                    injected = []

                    def interrupt(pid):
                        injected.append(pid)
                        signal.raise_signal(signal.SIGINT)

                    def reap_then_interrupt(idtype, ident, flags):
                        result = waitid(idtype, ident, flags)
                        if site == "waitid" and result is not None and not flags & os.WNOWAIT:
                            interrupt(result.si_pid)
                        return result

                    def wait_then_interrupt(child, flags):
                        result = try_wait(child, flags)
                        if site == "_try_wait" and result[0]:
                            interrupt(child.pid)
                        return result

                    with track_children(lambda: None) as children, patch.object(os, "waitid", reap_then_interrupt), \
                            patch.object(runtime._CommandProcess, "_try_wait", wait_then_interrupt), \
                            patch.object(os, "killpg") as kill_group, patch.object(os, "kill") as kill_child:
                        with self.assertRaises(KeyboardInterrupt):
                            runner.run([sys.executable, "-c", "raise SystemExit(7)"])
                        (child,) = children
                        self.assertEqual([child.pid], injected)
                        self.assertEqual(7, child.returncode)
                        with self.assertRaises(ChildProcessError):
                            waitpid(child.pid, os.WNOHANG)
                        kill_group.assert_not_called()
                        kill_child.assert_not_called()
                        self.assertEqual(expected_mask, signal.pthread_sigmask(signal.SIG_BLOCK, set()))
                    self.assertEqual("ready\n", runner.run([sys.executable, "-c", "print('ready')"]))
        finally:
            signal.signal(signal.SIGINT, previous_handler)
            signal.pthread_sigmask(signal.SIG_SETMASK, previous_mask)

    def exercise_threaded_reap_signal(self, signum, *, delivery="kill", count=1, site="after reap"):
        exception = KeyboardInterrupt if signum == signal.SIGINT else QualificationError
        waitid, waitpid = os.waitid, os.waitpid
        kill, sigmask = os.kill, signal.pthread_sigmask
        parent = os.getpid()
        delivered = []

        def receive(received, _frame):
            delivered.append(received)
            raise exception()

        previous = signal.signal(signum, receive)
        previous_mask = sigmask(signal.SIG_SETMASK, set())
        try:
            with unblocked_bystander():
                for mask in (set(), {signal.SIGUSR1}):
                    with self.subTest(mask=mask, delivery=delivery, count=count, site=site):
                        sigmask(signal.SIG_SETMASK, mask)
                        delivered.clear()
                        before = pidfds()
                        sent = False
                        group_signals = []

                        def send():
                            nonlocal sent
                            sent = True
                            for _ in range(count):
                                if delivery == "timer":
                                    signal.setitimer(signal.ITIMER_REAL, 0.001)
                                    time.sleep(0.02)
                                else:
                                    kill(parent, signum)

                        def wait_by_fd(idtype, ident, flags):
                            destructive = not flags & os.WNOWAIT
                            if destructive and site == "before reap" and not sent:
                                send()
                            info = waitid(idtype, ident, flags)
                            if destructive and info is not None and site == "after reap" and not sent:
                                send()
                            return info

                        def wait_by_pid(pid, flags):
                            # Also exercises the same boundary on R5's waitpid.
                            if flags == os.WNOHANG and site == "before reap" and not sent:
                                send()
                            result = waitpid(pid, flags)
                            if result[0] and site == "after reap" and not sent:
                                send()
                            return result

                        def check_mask(how, signals):
                            result = sigmask(how, signals)
                            if site == "mask acquisition" and how == signal.SIG_BLOCK and signals and not sent:
                                send()
                            return result

                        def check_group_ownership(pid, received):
                            # ECHILD here indicates a stale numeric signal target.
                            waitid(os.P_PID, pid, os.WEXITED | os.WNOWAIT | os.WNOHANG)
                            group_signals.append(received)

                        runner = native.Commands(10)
                        with track_children(lambda: None) as children, patch.object(os, "waitid", wait_by_fd), \
                                patch.object(os, "waitpid", wait_by_pid), \
                                patch.object(signal, "pthread_sigmask", check_mask), \
                                patch.object(os, "killpg", check_group_ownership), \
                                patch.object(os, "kill") as kill_child, \
                                patch.object(signal, "pidfd_send_signal") as kill_pidfd:
                            expected = (QualificationError, exception) if site == "mask acquisition" else exception
                            with self.assertRaises(expected):
                                runner.run(["/bin/sh", "-c", "exit 7"])
                            (child,) = children
                            self.assertEqual(mask, sigmask(signal.SIG_BLOCK, set()))
                            expected_signals = [] if site == "mask acquisition" else [signum] * count
                            self.assertEqual(expected_signals, delivered)
                            self.assertIs(signal.getsignal(signum), receive)
                            self.assertEqual(7, child.returncode)
                            if site != "before reap":
                                self.assertEqual([], group_signals)
                            kill_child.assert_not_called()
                            kill_pidfd.assert_not_called()
                            with self.assertRaises(ChildProcessError):
                                waitpid(child.pid, os.WNOHANG)
                            self.assertEqual(before, pidfds())
                        if signum == signal.SIGINT:
                            with self.assertRaises(subprocess.TimeoutExpired):
                                runner.run(["/bin/sleep", "10"], seconds=0.05)
                        self.assertEqual("ready\n", runner.run(["/bin/echo", "ready"]))
                        self.assertEqual(before, pidfds())
        finally:
            if delivery == "timer":
                signal.setitimer(signal.ITIMER_REAL, 0)
            sigmask(signal.SIG_SETMASK, previous_mask)
            signal.signal(signum, previous)

    def test_threaded_sigalrm_after_reap_preserves_exit_status_and_ownership(self):
        for delivery in ("timer", "kill"):
            self.exercise_threaded_reap_signal(signal.SIGALRM, delivery=delivery)

    def test_threaded_sigint_after_reap_preserves_exit_status_and_ownership(self):
        for count in (1, 3):
            self.exercise_threaded_reap_signal(signal.SIGINT, count=count)

    def test_threaded_sigalrm_before_reap_recovers_the_observed_status(self):
        self.exercise_threaded_reap_signal(signal.SIGALRM, site="before reap")

    def test_threaded_reap_never_acquires_a_signal_mask(self):
        self.exercise_threaded_reap_signal(signal.SIGINT, site="mask acquisition")

    def test_exited_leader_group_cleanup(self):
        waitid = os.waitid
        communicate = runtime._CommandProcess._communicate
        for scoped in (False, True):
            for signum in (None, signal.SIGINT, signal.SIGALRM):
                with self.subTest(scoped=scoped, signal=signum), adopt_orphaned_helpers():
                    identity = self.root / "helper-pid"
                    marker = self.root / "helper-ran"
                    identity.unlink(missing_ok=True)
                    marker.unlink(missing_ok=True)
                    program = (
                        "import os, time\nfrom pathlib import Path\n"
                        "helper = os.fork()\n"
                        "if helper == 0:\n"
                        "    time.sleep(1.5)\n"
                        f"    Path({str(marker)!r}).touch()\n"
                        "    os._exit(0)\n"
                        f"Path({str(identity)!r}).write_text(str(helper))\n"
                        "os._exit(7)\n"
                    )
                    stop = native.StopHandler()
                    scope = stop.command_scope if scoped else None
                    helper_fd = helper_pid = None
                    dead_before_reap = []
                    caught = KeyboardInterrupt

                    def alarm(_signum, _frame):
                        raise QualificationError("exit deadline")

                    if signum == signal.SIGALRM:
                        handler, caught = alarm, QualificationError
                    elif scoped and signum == signal.SIGINT:
                        handler, caught = stop, native.RehearsalStopped
                    else:
                        handler = signal.default_int_handler

                    def wait_after_exit(child, *args, **kwargs):
                        nonlocal helper_fd, helper_pid
                        info = waitid(os.P_PID, child.pid, os.WEXITED | os.WNOWAIT)
                        self.assertEqual(7, info.si_status)
                        helper_pid = int(identity.read_text())
                        self.assertEqual(child.pid, os.getpgid(helper_pid))
                        helper_fd = os.pidfd_open(helper_pid)
                        self.assertFalse(select.select([helper_fd], [], [], 0)[0])
                        if signum is not None:
                            os.kill(os.getpid(), signum)
                        return communicate(child, *args, **kwargs)

                    def check_reap(idtype, ident, flags):
                        if not flags & os.WNOWAIT:
                            dead_before_reap.append(bool(select.select([helper_fd], [], [], 0.25)[0]))
                        return waitid(idtype, ident, flags)

                    previous = signal.signal(signum, handler) if signum is not None else None
                    try:
                        with track_children(lambda: None) as children, patch.object(os, "waitid", check_reap), \
                                patch.object(runtime._CommandProcess, "_communicate", wait_after_exit):
                            with self.assertRaises(caught if signum is not None else subprocess.TimeoutExpired):
                                native.Commands(10, command_scope=scope).run(
                                    [sys.executable, "-c", program], seconds=0.35)
                            (child,) = children
                            self.assertEqual(7, child.returncode)
                            self.assert_pid_reaped(child.pid, self.root / "unused")
                        self.assertTrue(select.select([helper_fd], [], [], 2)[0])
                        _, status = os.waitpid(helper_pid, 0)
                        helper_pid = None
                        self.assertEqual(([True], -9, False),
                                         (dead_before_reap, os.waitstatus_to_exitcode(status), marker.exists()))
                    finally:
                        if signum is not None:
                            signal.signal(signum, previous)
                        if helper_fd is not None:
                            if helper_pid is not None:
                                with contextlib.suppress(ProcessLookupError):
                                    signal.pidfd_send_signal(helper_fd, signal.SIGKILL)
                            os.close(helper_fd)
                        if helper_pid is not None:
                            os.waitpid(helper_pid, 0)

    def test_interrupted_registration_owns_pid_and_pidfd(self):
        fork_exec, open_pidfd = subprocess._fork_exec, os.pidfd_open
        for scoped in (False, True):
            for site in ("pid store", "pidfd return"):
                for signum in (signal.SIGINT, signal.SIGALRM):
                    with self.subTest(scoped=scoped, site=site, signal=signum), unblocked_bystander():
                        child_pid = fd = None
                        triggered = []
                        stop = native.StopHandler()
                        scope = stop.command_scope if scoped else None
                        failure = KeyboardInterrupt() if signum == signal.SIGINT else QualificationError("launch alarm")

                        def receive(_signum, _frame):
                            raise failure

                        def fork(*args):
                            nonlocal child_pid
                            child_pid = fork_exec(*args)
                            return child_pid

                        def open_and_signal(*args):
                            nonlocal fd
                            fd = open_pidfd(*args)
                            if site == "pidfd return":
                                triggered.append(site)
                                os.kill(os.getpid(), signum)
                            return fd

                        execute = runtime._CommandProcess._execute_child.__code__
                        store_pid, = (op.offset for op in dis.get_instructions(execute)
                                      if op.opname == "STORE_ATTR" and op.argval == "pid")

                        def trace(frame, event, _arg):
                            if frame.f_code is not execute:
                                return None
                            frame.f_trace_opcodes = True
                            if event == "opcode" and frame.f_lasti == store_pid:
                                triggered.append(site)
                                os.kill(os.getpid(), signum)
                            return trace

                        before = pidfds()
                        saved_handler = signal.signal(signum, receive)
                        saved_trace = sys.gettrace()
                        try:
                            with patch.object(subprocess, "_fork_exec", fork), patch.object(os, "pidfd_open", open_and_signal):
                                if site == "pid store":
                                    sys.settrace(trace)
                                try:
                                    with self.assertRaises(type(failure)) as caught:
                                        native.Commands(10, command_scope=scope).run(["/bin/sleep", "10"])
                                finally:
                                    sys.settrace(saved_trace)
                            self.assertIs(failure, caught.exception)
                            self.assertEqual([site], triggered)
                            self.assertIs(signal.getsignal(signum), receive)
                            self.assertEqual(before, pidfds())
                            self.assert_pid_reaped(child_pid, self.root / "unused")
                        finally:
                            signal.signal(signum, saved_handler)
                            if child_pid is not None:
                                with contextlib.suppress(ChildProcessError):
                                    if os.waitpid(child_pid, os.WNOHANG)[0] == 0:
                                        os.kill(child_pid, signal.SIGKILL)
                                        os.waitpid(child_pid, 0)
                            if fd is not None and str(fd) in pidfds():
                                os.close(fd)

    def test_repeated_alarms_during_finalization_preserve_first_failure(self):
        waitid, send_signal = os.waitid, os.kill
        mask = signal.pthread_sigmask
        saved_mask = mask(signal.SIG_BLOCK, set())
        try:
            for caller_mask in (set(), {signal.SIGUSR1}):
                for site in ("before reap", "after reap"):
                    with self.subTest(mask=caller_mask, site=site), unblocked_bystander():
                        mask(signal.SIG_SETMASK, caller_mask)
                        failure = QualificationError("original alarm")
                        delivered = []
                        emitted = 0
                        reaped = False
                        signals_to_group = []

                        def receive(_signum, _frame):
                            delivered.append(signal.SIGALRM)
                            if len(delivered) == 1:
                                raise failure
                            raise QualificationError("cleanup alarm")

                        def interrupt_communication(child, *_args, **_kwargs):
                            waitid(os.P_PID, child.pid, os.WEXITED | os.WNOWAIT)
                            send_signal(os.getpid(), signal.SIGALRM)
                            self.fail("the communication alarm did not interrupt")

                        def alarms():
                            nonlocal emitted
                            while emitted < 3:
                                emitted += 1
                                send_signal(os.getpid(), signal.SIGALRM)

                        def wait_with_alarms(idtype, ident, flags):
                            nonlocal reaped
                            destructive = not flags & os.WNOWAIT
                            if (site == "before reap" and destructive) or (site == "after reap" and reaped):
                                alarms()
                            info = waitid(idtype, ident, flags)
                            if destructive and info is not None:
                                reaped = True
                                if site == "after reap":
                                    alarms()
                            return info

                        def checked_group(pid, _signum):
                            waitid(os.P_PID, pid, os.WEXITED | os.WNOWAIT | os.WNOHANG)
                            signals_to_group.append(pid)

                        before = pidfds()
                        saved = signal.signal(signal.SIGALRM, receive)
                        handlers = [signal.getsignal(sig) for sig in STOP_SIGNALS]
                        try:
                            with track_children(lambda: None) as children, patch.object(os, "waitid", wait_with_alarms), \
                                    patch.object(runtime._CommandProcess, "communicate", interrupt_communication), \
                                    patch.object(os, "killpg", checked_group), patch.object(os, "kill") as kill_child, \
                                    patch.object(signal, "pidfd_send_signal") as kill_pidfd:
                                with self.assertRaises(QualificationError) as caught:
                                    native.Commands(10).run(["/bin/sh", "-c", "exit 7"])
                                (child,) = children
                                self.assertIs(failure, caught.exception)
                                self.assertEqual([signal.SIGALRM] * 4, delivered)
                                self.assertEqual([child.pid], signals_to_group)
                                self.assertEqual(7, child.returncode)
                                self.assertTrue(child._pidfd.closed)
                                self.assert_pid_reaped(child.pid, self.root / "unused")
                                kill_child.assert_not_called()
                                kill_pidfd.assert_not_called()
                            self.assertEqual(caller_mask, mask(signal.SIG_BLOCK, set()))
                            self.assertEqual(handlers, [signal.getsignal(sig) for sig in STOP_SIGNALS])
                            self.assertEqual(before, pidfds())
                        finally:
                            signal.signal(signal.SIGALRM, saved)
        finally:
            mask(signal.SIG_SETMASK, saved_mask)

    def test_interrupt_before_popen_initialization_preserves_original_failure(self):
        for signum, failure in ((signal.SIGINT, KeyboardInterrupt()), (signal.SIGALRM, QualificationError("alarm"))):
            with self.subTest(signal=signum):
                def receive(_signum, _frame):
                    raise failure

                def interrupt_init(*_args, **_kwargs):
                    os.kill(os.getpid(), signum)

                previous = signal.signal(signum, receive)
                try:
                    with patch.object(subprocess.Popen, "__init__", interrupt_init):
                        with self.assertRaises(type(failure)) as caught:
                            native.Commands(10).run(["/bin/false"])
                    self.assertIs(failure, caught.exception)
                finally:
                    signal.signal(signum, previous)

    def test_signal_after_wait_lock_acquisition_releases_lock(self):
        for scoped in (False, True):
            for method in ("poll", "wait"):
                with self.subTest(scoped=scoped, method=method):
                    stop = native.StopHandler()
                    scope = stop.command_scope if scoped else None
                    previous = signal.signal(signal.SIGINT, stop if scoped else signal.default_int_handler)
                    injected = []
                    timed_out = []

                    class InterruptAfterAcquire:
                        def __init__(self, lock):
                            self.lock = lock

                        def acquire(self, blocking):
                            acquired = self.lock.acquire(blocking)
                            if acquired and not injected:
                                injected.append(True)
                                signal.raise_signal(signal.SIGINT)
                            return acquired

                        def release(self):
                            self.lock.release()

                        def __enter__(self):
                            if not self.lock.acquire(timeout=0.25):
                                timed_out.append(True)
                                self.lock.release()  # Reclaim the fixture lock so a failing control can clean up.
                                raise AssertionError("interrupted acquisition left _waitpid_lock locked")

                        def __exit__(self, *_exc):
                            self.release()

                    def interrupt_wait(child, *_args, **_kwargs):
                        child._waitpid_lock = InterruptAfterAcquire(child._waitpid_lock)
                        if method == "poll":
                            child.poll()
                        else:
                            child.wait(timeout=1)
                        self.fail("the wait lock signal did not interrupt")

                    before = pidfds()
                    try:
                        with track_children(lambda: None) as children, \
                                patch.object(runtime._CommandProcess, "communicate", interrupt_wait):
                            with self.assertRaises(native.RehearsalStopped if scoped else KeyboardInterrupt):
                                native.Commands(10, command_scope=scope).run(["/bin/sleep", "10"])
                            (child,) = children
                            self.assertEqual([True], injected)
                            self.assertEqual([], timed_out)
                            self.assertEqual(-9, child.returncode)
                            self.assert_pid_reaped(child.pid, self.root / "unused")
                        self.assertEqual(before, pidfds())
                    finally:
                        signal.signal(signal.SIGINT, previous)

    def test_signal_deferral_restores_handlers_after_interrupted_install_and_restore(self):
        set_handler = signal.signal
        previous = {sig: signal.getsignal(sig) for sig in STOP_SIGNALS}
        failure = QualificationError("during handler replacement")
        deliveries = []

        def receive(signum, _frame):
            deliveries.append(signum)
            raise failure

        try:
            for signum in STOP_SIGNALS:
                set_handler(signum, receive)
            for site in ("install", "restore", "between restores"):
                with self.subTest(site=site):
                    attempts = []

                    def replace(signum, handler):
                        replaced = set_handler(signum, handler)
                        if site == "install" and not attempts:
                            attempts.append(signum)
                            signal.raise_signal(signal.SIGALRM)  # This handler is still the original.
                        if site == "restore" and handler is receive and len(attempts) < 3:
                            attempts.append(signum)
                            signal.raise_signal(signal.SIGALRM)  # Its original handler was restored first.
                        return replaced

                    def trace(frame, event, _arg):
                        if frame.f_code is not restore_code:
                            return None
                        if (event == "line" and frame.f_lineno == restore_line and not attempts and
                                signal.getsignal(signal.SIGALRM) is receive and
                                signal.getsignal(signal.SIGINT) is not receive):
                            attempts.append(signal.SIGALRM)
                            signal.raise_signal(signal.SIGALRM)
                        return trace

                    saved_trace = sys.gettrace()
                    try:
                        with patch.object(signal, "signal", replace):
                            if site == "between restores":
                                install = runtime._install_run_handlers
                                restore_code = install.__code__
                                lines, first = inspect.getsourcelines(install)
                                restore_line = next(i for i, line in enumerate(lines, first)
                                                    if line.strip() == "signal.signal(signum, previous)")
                                sys.settrace(trace)
                            def nested(_guard):
                                signal.raise_signal(signal.SIGINT)
                                self.assertEqual([], deliveries)

                            with self.assertRaises(QualificationError) as caught:
                                runtime._run_signal_guard(lambda _: runtime._run_signal_guard(nested))
                    finally:
                        sys.settrace(saved_trace)
                    self.assertIs(failure, caught.exception)
                    count = 3 if site == "restore" else 1
                    self.assertEqual(count, len(attempts))
                    self.assertEqual([receive] * 4, [signal.getsignal(sig) for sig in STOP_SIGNALS])
                    expected = [signal.SIGALRM] * count
                    if site != "install":
                        expected.append(signal.SIGINT)
                    self.assertEqual(expected, deliveries)
                    deliveries.clear()
        finally:
            for signum, handler in previous.items():
                set_handler(signum, handler)

    def test_raising_delivery_at_each_owned_finalization_transition(self):
        run = runtime.Commands.run
        lines, first = inspect.getsourcelines(run)
        start = next(i for i, line in enumerate(lines, first) if line == "                    finally:\n")
        end = next(i for i, line in enumerate(lines, first) if line == "                    if failure is None:\n"
                   and i > start)
        execute, = (code for code in run.__code__.co_consts
                    if inspect.iscode(code) and code.co_name == "execute")
        backedges = {op.offset for op in dis.get_instructions(execute)
                     if "JUMP_BACKWARD" in op.opname and start <= (op.positions.lineno or 0) < end}
        self.assertEqual(set(), backedges)
        window = runtime._RunSignalGuard.interruptible.__wrapped__
        window_lines, window_start = inspect.getsourcelines(window)
        window_exit = next(i for i, line in enumerate(window_lines, window_start)
                           if line.strip() == "self.defer_depth = previous")
        before_mask = signal.pthread_sigmask(signal.SIG_BLOCK, set())
        before_handlers = {sig: signal.getsignal(sig) for sig in STOP_SIGNALS}
        send_group = os.killpg

        for exited in (False, True):
            for initial, second in ((signal.SIGINT, signal.SIGALRM),
                                    (signal.SIGALRM, signal.SIGALRM),
                                    (None, signal.SIGALRM), (None, signal.SIGINT), (None, signal.SIGTERM)):
                sites = set()
                target = None
                with self.subTest(exited=exited, initial=initial, second=second), adopt_orphaned_helpers():
                    # Discover reachable cleanup lines with the same kind of
                    # failure, then repeat with delivery at each line. A
                    # back-edge must also be exercised if the runtime has one.
                    def exercise():
                        original = (KeyboardInterrupt("initial stop") if initial == signal.SIGINT else
                                    QualificationError("initial deadline") if initial == signal.SIGALRM else
                                    subprocess.TimeoutExpired("owned command", 2))
                        subsequent = QualificationError("second delivery")
                        identity = self.root / "finalization-helper"
                        marker = self.root / "late-finalization-helper"
                        identity.unlink(missing_ok=True)
                        marker.unlink(missing_ok=True)
                        delivered = []
                        injected = []
                        group_targets = []
                        helper_pid = None
                        before_fds = pidfds()
                        program = (
                            "import os, time\nfrom pathlib import Path\n"
                            "helper = os.fork()\n"
                            "if helper == 0:\n"
                            "    time.sleep(1)\n"
                            f"    Path({str(marker)!r}).touch()\n"
                            "    os._exit(0)\n"
                            f"Path({str(identity)!r}).write_text(str(helper))\n"
                            + ("os._exit(7)\n" if exited else "time.sleep(5)\n")
                        )

                        def receive(signum, _frame):
                            delivered.append(signum)
                            raise original if initial is not None and len(delivered) == 1 else subsequent

                        def communicate(child, *_args, **_kwargs):
                            nonlocal helper_pid
                            if exited:
                                self.assertEqual(7, os.waitid(os.P_PID, child.pid, os.WEXITED | os.WNOWAIT).si_status)
                            else:
                                deadline = time.monotonic() + 1
                                while time.monotonic() < deadline:
                                    if identity.exists() and identity.stat().st_size:
                                        break
                                    time.sleep(0.001)
                            helper_pid = int(identity.read_text())
                            self.assertEqual(child.pid, os.getpgid(helper_pid))
                            if initial is not None:
                                signal.raise_signal(initial)
                            raise original

                        def kill_group(pid, signum):
                            # WNOWAIT fails with ECHILD for an already reaped
                            # leader. That identity must never be signaled.
                            os.waitid(os.P_PID, pid, os.WEXITED | os.WNOWAIT | os.WNOHANG)
                            group_targets.append(pid)
                            send_group(pid, signum)

                        def trace(frame, event, _arg):
                            if frame.f_code is window.__code__:
                                if (target == "window exit" and event == "line" and
                                        frame.f_lineno == window_exit and helper_pid is not None and not injected):
                                    injected.append(target)
                                    signal.raise_signal(second)
                                return trace
                            if frame.f_code is not execute:
                                return None
                            if event == "line" and start < frame.f_lineno < end:
                                site = frame.f_lineno
                                sites.add(site)
                                if not injected and site == target:
                                    injected.append(site)
                                    signal.raise_signal(second)
                            return trace

                        saved_trace = sys.gettrace()
                        for signum in STOP_SIGNALS:
                            signal.signal(signum, receive)
                        try:
                            with track_children(lambda: None) as children, patch.object(os, "killpg", kill_group), \
                                    patch.object(runtime._CommandProcess, "communicate", communicate):
                                sys.settrace(trace)
                                try:
                                    with self.assertRaises(type(original)) as caught:
                                        native.Commands(10).run([sys.executable, "-c", program], seconds=2)
                                finally:
                                    sys.settrace(saved_trace)
                                (child,) = children
                                self.assertIs(original, caught.exception)
                                self.assertEqual(7 if exited else -signal.SIGKILL, child.returncode)
                                self.assert_pid_reaped(child.pid, marker)
                                self.assertTrue(child._pidfd.closed)
                                self.assertTrue(child.stdout.closed)
                                self.assertTrue(group_targets)
                                self.assertEqual({child.pid}, set(group_targets))
                            _, status = os.waitpid(helper_pid, 0)
                            helper_pid = None
                            self.assertEqual(-signal.SIGKILL, os.waitstatus_to_exitcode(status))
                            self.assertFalse(marker.exists())
                            self.assertEqual(before_fds, pidfds())
                            self.assertEqual(before_mask, signal.pthread_sigmask(signal.SIG_BLOCK, set()))
                            self.assertEqual([receive] * 4, [signal.getsignal(sig) for sig in STOP_SIGNALS])
                            self.assertEqual(([initial] if initial is not None else []) +
                                             ([second] if target is not None else []), delivered)
                            if target is not None:
                                self.assertIn(target, injected)
                        finally:
                            for signum, handler in before_handlers.items():
                                signal.signal(signum, handler)
                            if helper_pid is not None:
                                with contextlib.suppress(ProcessLookupError):
                                    os.kill(helper_pid, signal.SIGKILL)
                                os.waitpid(helper_pid, 0)

                    exercise()
                    for target in sorted(sites):
                        with self.subTest(site=target):
                            exercise()
                    if initial is None:
                        target = "window exit"
                        with self.subTest(site=target):
                            exercise()

    def test_run_guard_handler_swap_line_opcode_and_call_boundaries(self):
        install = runtime._install_run_handlers
        self.assertFalse([op for op in dis.get_instructions(install) if "JUMP_BACKWARD" in op.opname])
        set_handler = signal.signal
        previous = {sig: signal.getsignal(sig) for sig in STOP_SIGNALS}
        before_mask = signal.pthread_sigmask(signal.SIG_BLOCK, set())
        sites = set()
        injected = []
        count = 0

        def receive(_signum, _frame):
            raise KeyboardInterrupt

        def exercise(signum, target=None, *, restore_first=False, nested=False):
            injected.clear()
            guards = []
            saved_trace = sys.gettrace()

            def send(site):
                if target is None:
                    sites.add(site)
                elif site == target and not injected:
                    injected.append(site)
                    try:
                        signal.raise_signal(signum)
                    finally:
                        signal.raise_signal(signum)

            def trace(frame, event, _arg):
                if frame.f_code is not install.__code__:
                    return None
                frame.f_trace_opcodes = True
                if event in ("line", "opcode"):
                    send((frame.f_locals["index"], event,
                          frame.f_lineno if event == "line" else frame.f_lasti))
                return trace

            def swap(sig, handler):
                is_restore = handler is receive
                send((int(sig), "pre-restore" if is_restore else "pre-install", 0))
                old = set_handler(sig, handler)
                send((int(sig), "post-restore" if is_restore else "post-install", 0))
                if restore_first and sig == signum and is_restore:
                    signal.raise_signal(signum)
                return old

            for sig in STOP_SIGNALS:
                set_handler(sig, receive)
            try:
                with patch.object(signal, "signal", swap):
                    sys.settrace(trace)
                    def body(guard):
                        guards.append(guard)
                        if nested:
                            def nested_body(inner):
                                self.assertIs(guard, inner)
                                with inner.interruptible(contextlib.nullcontext):
                                    self.assertEqual(1, inner.defer_depth)

                            runtime._run_signal_guard(nested_body)

                    try:
                        if target is not None or restore_first:
                            with self.assertRaises(KeyboardInterrupt):
                                runtime._run_signal_guard(body)
                        else:
                            runtime._run_signal_guard(body)
                    finally:
                        sys.settrace(saved_trace)
                if target is not None:
                    self.assertEqual([target], injected)
                for guard in guards:
                    self.assertFalse(guard.active)
                    self.assertFalse(guard.pending)
                self.assertEqual([receive] * 4, [signal.getsignal(sig) for sig in STOP_SIGNALS])
                self.assertEqual(before_mask, signal.pthread_sigmask(signal.SIG_BLOCK, set()))
                with self.assertRaises(KeyboardInterrupt):
                    os.kill(os.getpid(), signal.SIGINT)
            finally:
                for sig, handler in previous.items():
                    set_handler(sig, handler)

        for signum in STOP_SIGNALS:
            for restore_first in (False, True):
                sites.clear()
                exercise(signum, restore_first=restore_first, nested=True)
                for site in sorted(sites):
                    with self.subTest(signal=signum, site=site, first_restore_delivery=restore_first):
                        exercise(signum, site, restore_first=restore_first)
                        count += 1
        self.assertGreater(count, 1000)

    def test_nested_commands_keep_one_guard_and_worker_thread_leaves_handlers_alone(self):
        original = signal.getsignal(signal.SIGINT)
        command = native.Commands(10)
        communicate = runtime._CommandProcess.communicate
        outer = ["/bin/echo", "outer"]
        inner = ["/bin/echo", "inner"]

        def run_nested(child, *args, **kwargs):
            guard = signal.getsignal(signal.SIGINT)
            if child.args == outer:
                self.assertIsInstance(guard, runtime._RunSignalGuard)
                self.assertEqual("inner\n", command.run(inner))
                self.assertIs(guard, signal.getsignal(signal.SIGINT))
                self.assertEqual(0, guard.defer_depth)
            return communicate(child, *args, **kwargs)

        with patch.object(runtime._CommandProcess, "communicate", run_nested), \
                patch.object(signal, "signal", wraps=signal.signal) as install:
            self.assertEqual("outer\n", command.run(outer))
            sigint_calls = [call for call in install.call_args_list if call.args[0] == signal.SIGINT]
            self.assertEqual(2, len(sigint_calls))
            self.assertIs(original, signal.getsignal(signal.SIGINT))
            install.reset_mock()
            with ThreadPoolExecutor(max_workers=1) as worker:
                self.assertEqual("inner\n", worker.submit(command.run, inner).result(timeout=3))
            install.assert_not_called()
            self.assertIs(original, signal.getsignal(signal.SIGINT))

    def test_exhausted_restore_attempts_forward_stop_and_next_install_unwraps_guard(self):
        target = signal.SIGINT
        set_handler = signal.signal
        previous = set_handler(target, signal.default_int_handler)
        attempts = []
        guards = []

        def fail_before_restore(signum, handler):
            if signum == target and handler is signal.default_int_handler:
                attempts.append(signum)
                raise KeyboardInterrupt
            return set_handler(signum, handler)

        try:
            with patch.object(signal, "signal", fail_before_restore):
                with self.assertRaises(KeyboardInterrupt):
                    runtime._run_signal_guard(guards.append)
            guard, = guards
            self.assertEqual([target] * 4, attempts)
            self.assertIs(guard, signal.getsignal(target))
            self.assertFalse(guard.active)
            self.assertFalse(guard.pending)
            with self.assertRaises(KeyboardInterrupt):
                os.kill(os.getpid(), target)
            def check_next(next_guard):
                self.assertIs(signal.default_int_handler, next_guard.handlers[target])
                self.assertIs(next_guard, signal.getsignal(target))

            runtime._run_signal_guard(check_next)
            self.assertIs(signal.default_int_handler, signal.getsignal(target))
        finally:
            set_handler(target, previous)

    def test_second_raising_signal_during_termination_preserves_owned_group_cleanup(self):
        marker = self.root / "late-helper"
        before = pidfds()
        waitid = os.waitid
        previous = signal.signal(signal.SIGINT, signal.default_int_handler)
        try:
            for stage in (os.WNOWAIT, os.WNOHANG):
                with self.subTest(stage=stage):
                    interrupted = False

                    def interrupt_exit_wait(idtype, ident, flags):
                        nonlocal interrupted
                        info = waitid(idtype, ident, flags)
                        if idtype == os.P_PIDFD and flags == os.WEXITED | stage and not interrupted:
                            interrupted = True
                            os.kill(os.getpid(), signal.SIGINT)
                        return info

                    with stalled_launch(marker, stopped=True, signum=signal.SIGINT, group="race") as child, \
                            patch.object(os, "waitid", interrupt_exit_wait):
                        with self.assertRaises(KeyboardInterrupt):
                            native.Commands(10).run(["/bin/false"], seconds=1)
                        self.assertTrue(interrupted)
                        self.assert_pid_reaped(child.pid, marker)
                        self.assert_helper_exited(child, marker, missed_group=True)
                    self.assertEqual(before, pidfds())
        finally:
            signal.signal(signal.SIGINT, previous)

    def test_pidfd_registration_failure_checks_child_ownership(self):
        before = pidfds()
        for already_reaped in (False, True):
            with self.subTest(already_reaped=already_reaped):
                pids = []

                def fail_open(pid, flags=0):
                    pids.append(pid)
                    if already_reaped:
                        os.waitpid(pid, 0)
                    raise ProcessLookupError("pidfd unavailable")

                with patch.object(os, "pidfd_open", fail_open), \
                        patch.object(os, "killpg", wraps=os.killpg) as kill_group, \
                        patch.object(os, "kill", wraps=os.kill) as kill_child:
                    with self.assertRaisesRegex(ProcessLookupError, "pidfd unavailable"):
                        native.Commands(10).run(["/bin/true"] if already_reaped else ["/bin/sleep", "10"])
                    (pid,) = pids
                    self.assert_pid_reaped(pid, self.root / "unused")
                    if already_reaped:
                        kill_group.assert_not_called()
                        kill_child.assert_not_called()
                self.assertEqual(before, pidfds())

    def test_command_process_poll_wait_and_communicate_publish_exit_status(self):
        for method in ("poll", "wait", "communicate"):
            with self.subTest(method=method):
                child = runtime._CommandProcess(time.monotonic() + 10, 10, contextlib.nullcontext,
                                                contextlib.nullcontext)
                try:
                    child.launch([sys.executable, "-c", "print('ready'); raise SystemExit(7)"],
                                 env=None, cwd=None, data=None, log=None, docker=False)
                    if method == "poll":
                        os.waitid(os.P_PID, child.pid, os.WEXITED | os.WNOWAIT)
                        self.assertEqual(7, child.poll())
                    elif method == "wait":
                        mask = signal.pthread_sigmask(signal.SIG_BLOCK, set())
                        waitid = os.waitid

                        def check_wait_mask(*args):
                            self.assertEqual(mask, signal.pthread_sigmask(signal.SIG_BLOCK, set()))
                            return waitid(*args)

                        with patch.object(os, "waitid", side_effect=check_wait_mask) as observed:
                            self.assertEqual(7, child.wait())
                        probes = [(call.args[0], call.args[2]) for call in observed.call_args_list]
                        self.assertGreaterEqual(len(probes), 2)
                        self.assertEqual([(os.P_PIDFD, os.WEXITED | os.WNOWAIT | os.WNOHANG)] * (len(probes) - 1),
                                         probes[:-1])
                        self.assertEqual((os.P_PIDFD, os.WEXITED | os.WNOHANG), probes[-1])
                    else:
                        self.assertEqual(("ready\n", None), child.communicate(timeout=10))
                    self.assertEqual(7, child.returncode)
                    with self.assertRaises(ChildProcessError):
                        os.waitpid(child.pid, os.WNOHANG)
                finally:
                    child.terminate_and_reap()
                    child.close_pipes()

    def test_first_stop_across_teardown_entry_still_scrubs_once(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        # Inject before the selected statement executes, including the gap
        # before deferral itself. Mocking only cleanup_run would miss that gap.
        for function, statement in (
                (native.rehearse, "require(agent.ready(),"),
                (native.StopHandler.interruptible.__wrapped__, "self.deferred = True"),
                (native.rehearse, "stop.disarm()"),
                (native.rehearse, "silo.cleanup_run(")):
            lines, first = inspect.getsourcelines(function)
            (target,) = [i for i, line in enumerate(lines, first) if line.strip().startswith(statement)]
            for sig in (signal.SIGINT, signal.SIGHUP, signal.SIGTERM, signal.SIGALRM):
                with self.subTest(statement=statement, signal=sig):
                    injected = []

                    def inject(frame, event, arg):
                        if frame.f_code is not function.__code__:
                            return None
                        if event == "line" and frame.f_lineno == target and not injected:
                            self.assertFalse(signal.getsignal(sig).requested)
                            injected.append(sig)
                            signal.raise_signal(sig)
                        return inject

                    previous = sys.gettrace()
                    try:
                        sys.settrace(inject)
                        self.exercise_install(stop_at="scrub")  # repeat SIGHUP while removing owned config
                    finally:
                        sys.settrace(previous)
                    self.assertEqual([sig], injected)

    def test_late_staging_mutations_never_reach_installer(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        for point in ("preflight", "stage", "install"):
            for change in ("expiry", "age901", "withdrawn", "kit"):
                with self.subTest(point=point, change=change):
                    self.exercise_install(point, change)
        for point in ("stage", "install"):
            for change in ("receipt", "replacement", "plan", "sums", "catalog", "source", "staged"):
                with self.subTest(point=point, change=change):
                    self.exercise_install(point, change)

    def test_held_activation_and_first_resume_refuse_late_changes(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        for point in ("held", "activate", "write", "resume"):
            for change in ("expiry", "withdrawn", "fixture", "kit", "receipt", "staged"):
                with self.subTest(point=point, change=change):
                    self.exercise_install(point, change)
        self.exercise_install("resume", "settings")
        self.exercise_install("activate", "path")
        self.exercise_install("restart", "expiry")

    def test_exact_held_inventory_persists_through_activation_and_resume(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        for point in ("held", "start", "activate", "write", "resume"):
            for key in ("OTEL_EXPORTER_OTLP_CERTIFICATE", "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
                        "otel_exporter_otlp_traces_headers", "OTEL_EXPORTER_OTLP_LOGS_INSECURE",
                        "otel_exporter_otlp_endpoint", "SSL_CERT_FILE", "LocalIdentity__AdminPasswordFile", "unrelated",
                        "alias", "missing", "symlink", "hardlink", "directory", "mode"):
                with self.subTest(point=point, key=key):
                    self.exercise_install(point, "inventory:" + key)
        for point in ("activate", "restart", "resume"):
            with self.subTest(point=point):
                self.exercise_install(point, "inventory:mutate")

    def test_operator_age_and_expiry_edges(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        args = self.use_review(self.result)
        checked = self.review["checkedAt"]
        for age, life, allowed in ((900, 3600, True), (901, 3600, False), (0, 1, True),
                                   (1, 1, False), (-1, 1, False)):
            with self.subTest(age=age, life=life):
                self.write_review(expiresAt=checked + life)
                self.clock.return_value = checked + age
                if allowed:
                    profile.check_use(args)
                else:
                    with self.assertRaisesRegex(QualificationError, "stale operator comparison"):
                        profile.check_use(args)
        self.exercise_install(change="last-second")

    def test_expiry_stops_activation_write_before_transport(self):
        def auth(client, *_args, **_kwargs):
            client.request("POST", "/unused")

        guard = Mock(side_effect=QualificationError("expired"))
        with patch.object(native.silo, "_authenticate_owner", side_effect=auth), \
                patch.object(native.silo, "_DeadlineHTTPConnection") as transport:
            with self.assertRaisesRegex(QualificationError, "expired"):
                native.silo.activate_camera_fixture(1, None, None, fixture_config=json.loads(profile.fixture("W2")),
                                                    admissions_db=None, before_change=guard)
            guard.assert_called_once()
            transport.assert_not_called()

    def test_checked_install_and_ordinary_silo_path(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        self.exercise_install(cli=True)
        self.exercise_install(change="restart-ok")
        self.exercise_install(ordinary=True)

    def test_exact_raw_and_preview_join_rejects_corruption(self):
        agent = Mock(catalog=self.root / "catalog.db")
        raw = [dict(capture=str(i), length=100, sha256="a" * 64, sequence=i) for i in range(6)]
        db = self.enterContext(contextlib.closing(sqlite3.connect(agent.catalog)))
        db.executescript("""
            CREATE TABLE publications(group_id, revision_id, state, group_kind, manifest_json, generation, sequence, record_index);
            CREATE TABLE publication_members(group_id, revision_id, role, sha256, length);
        """)
        for i, row in enumerate(raw):
            for role, rev, kind in (("raw", "raw-1", "raw-capture"), ("Preview", "1", "processing-products")):
                manifest = json.dumps({"provenance": {"retentionCaptureId": str(i)}})
                db.execute("INSERT INTO publications VALUES (?,?,'visible',?,?,1,?,0)",
                           (str(i), rev, kind, manifest, i * 2 + int(role == "Preview")))
                db.execute("INSERT INTO publication_members VALUES (?,?,?,?,100)", (str(i), rev, role, row["sha256"]))
        db.commit()
        agent.sample.side_effect = lambda pos: [dict(generation=1, sequence=pos[1], ordinal=0,
                                                      groupId=str(pos[1] // 2),
                                                      revisionId="1" if pos[1] % 2 else "raw-1",
                                                      objects=[{}, dict(sha256="a" * 64, length=100)])]
        with patch.object(native.silo, "verify_publication") as verify:
            native.exact_pairs(agent, 100, Mock(), raw, native.time.monotonic()+2)
            self.assertEqual(12, verify.call_count)
            raw[0]["sha256"] = "b" * 64
            with self.assertRaises(QualificationError):
                native.exact_pairs(agent, 100, Mock(), raw, native.time.monotonic()+2)


    def exercise_window(self, case, error=None, pairs=0, *, camera="W2", final=()):
        args = self.use_review(self.result)
        args.camera = camera
        self.write_review(camera=camera)
        size = profile.PROFILES[camera][1]
        docker = Mock()
        docker.native_arch.return_value = "arm64"
        work = Path(self.enterContext(tempfile.TemporaryDirectory(dir=self.root)))
        args.root, args.output = work / "owned", work / "private"
        path = work / "synthetic.db"
        db = self.enterContext(contextlib.closing(sqlite3.connect(path)))
        window = ReadbackWindow(self, db, path, case, size)
        agent = Mock(catalog=path, admissions=path, sample=window.sample, s3=window.s3)
        agent.ready.return_value = True
        ownership = []

        def install(params, runner, host, root, arch, instance, invocation, **hooks):
            self.installed_app(docker, instance)
            ownership.append((host, root, instance, native.silo._capture_directory_identity(root)[0]))
            return agent, None, None, None, None, {"source": {}}, "app", None

        def receiver(*args):
            if case == "changed-peer" and len(window.members) == 12:
                return None
            return self.collector

        with patch.object(native, "Docker", return_value=docker), \
                patch.object(native.shutil, "disk_usage", return_value=Mock(free=2**36)), \
                patch.object(native, "receiver", receiver), \
                patch.object(native, "time", window), patch.object(native, "read_sample", window.poll), \
                patch.object(native.silo, "admissions", window.journal), \
                patch.object(native.silo, "check_root", return_value=args.root), \
                patch.object(native.silo, "install_release", install), \
                patch.object(native.silo, "cleanup_run", wraps=native.silo.cleanup_run) as cleanup:
            if error:
                with self.assertRaisesRegex(QualificationError, "^" + re.escape(error) + "$"):
                    native.rehearse(args)
                agent.ready.assert_not_called()
            else:
                native.rehearse(args)
                agent.ready.assert_called_once()
        ((host, root, instance, identity),) = ownership
        self.assertIsNotNone(identity)
        cleanup.assert_called_once_with(host, root, instance, expected_root_identity=identity)
        docker.cleanup.assert_called_once()
        self.assertFalse(root.exists())
        self.assertTrue(path.is_file())
        self.assertEqual(list(final), window.final_checks)
        events = [json.loads(line) for line in (args.output / "rehearsal.jsonl").read_text().splitlines()]
        self.assertTrue(all(e["qualification"] == "incomplete" for e in events))
        expected = ["start", "installed"]
        if case not in ("no-export", "first-at", "late-baseline", "high-water", "late-commit", "before-start",
                        "missing-initial", "stale-initial"):
            expected.append("baseline")
            self.assertEqual((2, 2, 2*size), tuple(events[2][k] for k in ("cursor", "frames", "bytes")))
        expected += ["readback"] * pairs
        expected += ["cleanup", "aborted"] if error else ["ingress", "cleanup"]
        self.assertEqual(expected, [e["kind"] for e in events])
        reads = [e for e in events if e["kind"] == "readback"]
        self.assertEqual([(i, f"{i*2:064x}", f"{i*2+1:064x}") for i in range(3, 3 + pairs)],
                         [(e["sequence"], e["rawSha256"], e["previewSha256"]) for e in reads])
        if error:
            self.assertEqual("QualificationError", events[-1]["type"])
            self.assertNotIn("ingress", [e["kind"] for e in events])
            if case == "overrun":
                self.assertEqual((7, 9), window.counts[window.polls-3:window.polls-1])
                self.assertEqual([], window.members)
            if case in ("cutoff-wait", "cutoff-export", "member-at", "cutoff-at", "cutoff-read"):
                self.assertEqual(240000, window.ms - window.baseline)
            if case in ("first-at", "no-export"):
                self.assertEqual(65000, window.ms)
        else:
            self.assertCountEqual([f"p/{i}" for i in range(6, 18)], window.members)
            self.assertEqual((6, 6*size, len(window.counts)),
                             tuple(events[-2][k] for k in ("framesDelta", "bytesDelta", "exports")))
            if case in ("cutoff-before", "member-before"):
                self.assertEqual(239999, window.ms - window.baseline)

    def test_end_to_end_synthetic_readback_window_and_deadlines(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        for case in ("normal", "first-before", "fresh-limit", "member-before", "cutoff-before"):
            with self.subTest(case=case):
                self.exercise_window(case, pairs=6, camera="W1" if case == "normal" else "W2",
                                     final=("export", "journal"))
        cases = {
            "missing fresh ingress export or pairs": ("no-export", "cutoff-wait"),
            "export deadline elapsed": ("first-at", "cutoff-export"),
            "baseline was not aligned in time": ("late-baseline",),
            "export does not match the journal high-water mark": ("high-water", "late-commit", "before-start"),
            "overlapping or ambiguous capture window": ("overlap", "overrun"),
            "missing initial export": ("missing-initial",),
            "lost stream": ("lost",),
            "stale stream": ("stale-initial",),
            "lost, reset or replayed stream": ("reset",),
            "admission loss or mutation": ("changed-prefix",),
            "duplicate capture": ("duplicate-capture",),
            "invalid admission": ("uncommitted",),
            "noncontiguous admissions": ("gap",),
        }
        for error, variants in cases.items():
            for case in variants:
                with self.subTest(case=case):
                    self.exercise_window(case, error)

    def test_pair_refusals_abort_before_ingress(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        cases = {
            "six-pair deadline elapsed": ("member-missing", "member-at", "member-late"),
            "admission or product mismatch": ("third-role", "same-role", "raw-length", "raw-hash"),
            "duplicate publication": ("duplicate", "reused"),
            "missing exact member": ("no-batch", "ordinal", "groupId", "revisionId", "no-object", "sha256", "length"),
            "synthetic exact read failed": ("failed-read",),
            "readback timeout": ("cutoff-read", "cutoff-late"),
        }
        for error, variants in cases.items():
            for case in variants:
                with self.subTest(case=case):
                    self.exercise_window(case, error, 5)
        # observe rejects these before dispatching to exact_pairs.
        rows = [{"capture": i} for i in range(6)]
        for invalid in (rows[:5], rows[:5] + rows[:1]):
            with self.assertRaisesRegex(QualificationError, "need six independent captures"):
                native.exact_pairs(Mock(), 100, Mock(), invalid, 0)

    def test_every_post_read_fence_aborts_without_ingress(self):
        self.make_assets()
        self.result = self.run_tool(*self.options)
        self.exercise_window("changed-peer", "app, Collector or network changed", 6)
        for case in ("new-final", "lost-final", "stale-final", "future-final"):
            with self.subTest(case=case):
                self.exercise_window(case, "window changed during readback", 6, final=("export",))
        for case in ("extra-final", "changed-final", "lost-row", "cutoff-at", "cutoff-after"):
            with self.subTest(case=case):
                self.exercise_window(case, "window changed during readback", 6, final=("export", "journal"))


class ReadbackWindow:
    """Synthetic exports and S3 responses, real SQLite joins, locators and ledger. No installed evidence."""

    def __init__(self, test, db, path, case, size):
        self.test, self.case, self.db, self.size = test, case, db, size
        self.catalog = self.publisher = self.admissions = path
        self.read_admissions = native.silo.admissions
        self.s3 = SimpleNamespace(bucket="synthetic", verify=self.verify)
        self.objects, self.members, self.final_checks = {}, [], []
        self.ms, self.polls, self.frames, self.wall_offset = 0, 0, 0, 0
        self.baseline = 64999 if case == "first-before" else 30000
        self.cutoff = self.baseline + 240000
        self.counts = (2, 3, 5, 6, 8)
        self.times = [self.baseline + i * 30000 for i in range(5)]
        if case == "overrun":
            self.counts, self.times = (2, 3, 5, 7, 9), [30000, 60000, 91000, 126000, 161000]
        if case.startswith(("cutoff-", "member-")):
            self.counts, self.times = tuple(range(2, 9)), [30000 + i * 35000 for i in range(7)]
        db.executescript("""
            CREATE TABLE raw_captures(raw_capture_row_id, capture_id, capture_sequence, payload_sha256,
                                      payload_length, state, committed_unix_ms, exposure_started_unix_ms);
            CREATE TABLE publications(group_id, revision_id, state, group_kind, manifest_json,
                                      generation, sequence, record_index);
            CREATE TABLE publication_members(group_id, revision_id, role, sha256, length);
            CREATE TABLE journal_records(generation, sequence, record_index, record_type, rejection, record_json);
            CREATE TABLE journal_operations(generation, sequence, sha256, version_id);
        """)

    def monotonic(self):
        return self.ms / 1000

    def time_ns(self):
        return (self.test.epoch + self.ms + self.wall_offset) * 1_000_000

    def sleep(self, seconds):
        self.ms += int(seconds * 1000)
        if self.case == "cutoff-wait":
            self.ms = self.cutoff
        if self.frames == 8 and self.case.startswith("member-"):
            self.test.assertEqual(10, len(self.members))
            if self.case != "member-missing":
                self.ms = self.cutoff + {"member-before": -1, "member-at": 0, "member-late": 1}[self.case]
                self.db.execute("UPDATE publications SET state='visible'")
                self.db.commit()

    def publish(self, number, role, length):
        raw = role == "raw"
        seq = number * 2 + int(not raw)
        group = f"{number:032x}" if raw else f"product-{number}"
        rev, kind = ("raw-1", "raw-capture") if raw else ("1", "processing-products")
        identity = dict(groupId=group, revisionId=rev, groupKind=kind)
        manifest = dict(identity, provenance={"retentionCaptureId": f"{number:032x}"})
        sha = f"{seq:064x}"

        def locator(key, size):
            return dict(required=True, locator=dict(bucket="synthetic", key=key, versionId=f"v{seq}"),
                        sha256=sha, length=size)

        record = dict(identity, type="publish", manifest=locator(f"m/{seq}", 100),
                      members=[locator(f"p/{seq}", length)])
        self.objects[f"j/g000001/{seq:012}.json"] = (200, dict(generation=1, sequence=seq, records=[record]))
        self.objects[f"m/{seq}"] = (100, manifest)
        self.objects[f"p/{seq}"] = (length, None)
        waiting = number == 8 and not raw and self.case.startswith("member-")
        self.db.execute("INSERT INTO publications VALUES (?,?,?,?,?,1,?,0)",
                        (group, rev, "pending" if waiting else "visible", kind, json.dumps(manifest), seq))
        self.db.execute("INSERT INTO publication_members VALUES (?,?,?,?,?)", (group, rev, role, sha, length))
        self.db.execute("INSERT INTO journal_records VALUES (1,?,0,'publish',NULL,?)", (seq, json.dumps(record)))
        self.db.execute("INSERT INTO journal_operations VALUES (1,?,?,?)", (seq, sha, f"j{seq}"))
        return sha

    def admit(self, number):
        started = self.test.epoch + (number - 1) * 20000
        if number > 2:
            started += self.baseline - 30000
            if len(self.counts) == 7:
                started += (number - 3) * 15000
        sha = self.publish(number, "raw", self.size)
        self.publish(number, "Preview", 4096)
        self.db.execute("INSERT INTO raw_captures VALUES (?,?,?,?,?,'committed',?,?)",
                        (number, f"{number:032x}", number, sha, self.size, started + 100, started))

    def poll(self, address, size):
        self.test.assertEqual((self.test.collector.address, self.size), (address, size))
        case = self.case
        self.polls += 1
        if self.polls == 1:  # empty before installation
            return None
        if case == "no-export":
            return None
        index = self.polls - 2
        if index == len(self.counts):
            self.test.assertEqual(12, len(self.members))
            self.final_checks.append("export")
            if case == "lost-final":
                return None
            if case == "new-final":
                later = self.last.received + 30000
                self.ms += 30000
                return native.Sample(self.last.exports+1, 9, self.last.starts, (later, later), later)
            if case in ("fresh-limit", "stale-final"):
                self.ms += 35000 if case == "fresh-limit" else 35001
            if case == "future-final":
                self.wall_offset = -1
            if case == "extra-final":
                self.ms += 11000
                self.admit(9)
            elif case == "changed-final":
                self.db.execute("UPDATE raw_captures SET payload_sha256=? WHERE raw_capture_row_id=3", ("b"*64,))
            elif case == "lost-row":
                self.db.execute("DELETE FROM raw_captures WHERE raw_capture_row_id=8")
            self.db.commit()
            return self.last
        self.ms = self.times[index]
        count = self.counts[index]
        for number in range(self.frames + 1, count + 1):
            self.admit(number)
        self.frames = count
        stamp = self.test.epoch + self.ms
        if index == 0:
            if case == "missing-initial":
                self.ms += 5001
            if case == "stale-initial":
                self.ms += 35001
            if case == "high-water":
                self.db.execute("DELETE FROM raw_captures WHERE raw_capture_row_id=2")
            if case == "before-start":
                self.db.execute("UPDATE raw_captures SET exposure_started_unix_ms=? WHERE raw_capture_row_id=1",
                                (self.test.epoch-1,))
            if case == "late-commit":
                self.db.execute("UPDATE raw_captures SET committed_unix_ms=? WHERE raw_capture_row_id=2", (stamp+1,))
        if index == 1:
            if case == "lost":
                return None
            if case == "reset":
                count = 1
            if case == "changed-prefix":
                self.db.execute("UPDATE raw_captures SET payload_sha256=? WHERE raw_capture_row_id=1", ("a"*64,))
            if case == "overlap":
                self.db.execute("UPDATE raw_captures SET exposure_started_unix_ms=? WHERE raw_capture_row_id=3",
                                (self.test.epoch + self.baseline,))
            if case == "duplicate-capture":
                self.db.execute("UPDATE raw_captures SET capture_id=? WHERE raw_capture_row_id=3", (f"{1:032x}",))
            if case == "gap":
                self.db.execute("UPDATE raw_captures SET capture_sequence=4 WHERE raw_capture_row_id=3")
            if case == "uncommitted":
                self.db.execute("UPDATE raw_captures SET state='pending' WHERE raw_capture_row_id=3")
        self.db.commit()
        self.last = native.parse_sample(self.test.sample(index+1, count, stamp=stamp, bytes_value=count*size), size)
        return self.last

    def journal(self, path):
        rows = self.read_admissions(path)
        if self.final_checks:
            self.final_checks.append("journal")
            if self.case in ("cutoff-before", "cutoff-at", "cutoff-after"):
                self.ms = self.cutoff + {"cutoff-before": -1, "cutoff-at": 0, "cutoff-after": 1}[self.case]
        elif self.frames == 2:
            if self.case == "first-at":
                self.ms = 65000
            if self.case == "late-baseline":
                self.ms += 5001
        elif self.case == "cutoff-export" and self.frames == 8:
            self.ms = self.cutoff
        return rows

    def sample(self, cursor):
        batch = native.silo.Agent.sample(self, cursor)
        if len(self.members) == 11:
            if self.case == "no-batch":
                return []
            if self.case == "no-object":
                batch[0]["objects"].pop()
            if self.case in ("ordinal", "groupId", "revisionId"):
                batch[0][self.case] = 42
            if self.case in ("sha256", "length"):
                batch[0]["objects"][1][self.case] = 42
        return batch

    def verify(self, locator, *, document, recovery_deadline):
        self.test.assertEqual(self.cutoff / 1000, recovery_deadline)
        key = locator["key"]
        result = self.objects[key]
        self.test.assertEqual(document, result[1] is not None)
        if not document:
            self.members.append(key)
            if len(self.members) == 10:
                if self.case in ("duplicate", "reused"):
                    seq = 16 if self.case == "duplicate" else 14
                    self.db.execute("UPDATE publications SET sequence=? WHERE sequence=17", (seq,))
                if self.case == "third-role":
                    self.db.execute("INSERT INTO publication_members SELECT * FROM publication_members "
                                    "WHERE group_id='product-8'")
                if self.case == "same-role":
                    self.db.execute("DELETE FROM publication_members WHERE group_id='product-8'")
                    self.db.execute("INSERT INTO publication_members SELECT * FROM publication_members "
                                    "WHERE group_id=?", (f"{8:032x}",))
                if self.case == "raw-length":
                    self.db.execute("UPDATE publication_members SET length=1 WHERE group_id=?", (f"{8:032x}",))
                if self.case == "raw-hash":
                    self.db.execute("UPDATE publication_members SET sha256=? WHERE group_id=?", ("a"*64, f"{8:032x}"))
                self.db.commit()
            if len(self.members) == 12:
                if self.case in ("cutoff-read", "cutoff-late"):
                    self.ms = self.cutoff + int(self.case == "cutoff-late")
                if self.case == "failed-read":
                    raise QualificationError("synthetic exact read failed")
        return result


if __name__ == "__main__":
    unittest.main()
