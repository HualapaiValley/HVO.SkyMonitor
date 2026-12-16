"""One authorized disposable Linux install, six exact readbacks, then teardown. Never profile a site."""

import argparse
from contextlib import contextmanager, nullcontext
from dataclasses import dataclass
from datetime import datetime
from decimal import Decimal
import hashlib
import http.client
import ipaddress
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import sys
import tarfile
import time
from types import SimpleNamespace
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from installed_profiling import (
    COLLECTOR, PROFILES, assets, check_freshness, check_use, load_kit, operator_inputs, private_data, silo,
)
from cameraagent_silo_runtime import (
    Commands, Docker, ID, INSTANCE_LABEL, PROJECT_LABEL, canonical, create_file, digest, private, require,
)


@dataclass(frozen=True, repr=False)
class Receiver:
    name: str
    network: str
    address: str
    peer: str
    probe: str
    started: str


def receiver(docker, identity, kit, camera, app=None):
    require(ID.fullmatch(identity), "use a full Collector container ID")
    item = docker.inspect("container", identity)
    config = item["Config"]
    host = item["HostConfig"]
    require(config["Image"] == COLLECTOR and item["State"]["Running"] and
            config["Labels"].get("io.hvo.profiling") == "244-disposable" and
            not host["Privileged"] and not host["PortBindings"] and host["ReadonlyRootfs"] and
            "ALL" in host["CapDrop"] and not host["CapAdd"] and
            re.fullmatch("[1-9][0-9]*(:[0-9]+)?", config["User"]), "unexpected Collector")
    expected = kit / "collector.yaml"
    mounts = [m for m in item["Mounts"] if m["Destination"] == "/config.yaml"]
    require(config["Entrypoint"] == ["/otelcol-contrib"] and config["Cmd"] == ["--config=/config.yaml"]
            and len(mounts) == 1 and mounts[0]["Source"] == str(expected) and not mounts[0]["RW"]
            and expected.read_bytes() == (silo.REPO / "docs/profiling/collector.yaml").read_bytes(),
            "unexpected Collector configuration")
    options = [entry.split("=", 1) for entry in config["Env"] if entry.startswith("HVO244_")]
    env = dict(options)
    require(len(options) == len(env) == 3 and env["HVO244_CAMERA"] == camera and
            re.fullmatch("[a-f0-9]{32}", env["HVO244_PROBE"]), "ambiguous probe settings")
    name = item["Name"].removeprefix("/")
    require(re.fullmatch(r"hvo244-[0-9a-f]{32}(?:\.[a-z0-9-]+)+", name) and len(name) <= 253,
            "use the disposable TLS name")
    edges = list(item["NetworkSettings"]["Networks"].values())
    require(len(edges) == 1, "need a dedicated private Collector network")
    network = docker.inspect("network", edges[0]["NetworkID"])
    peers = network["Containers"]
    require(network["Internal"] and network["Driver"] == "bridge" and
            set(peers) == ({identity, app} if app else {identity}), "unexpected receiver peers")
    address = ipaddress.IPv4Address(edges[0]["IPAddress"])
    peer = ipaddress.IPv4Address(env["HVO244_PEER"])
    require(address != peer and all(ip.is_private and not ip.is_loopback and not ip.is_link_local
                                    and not ip.is_unspecified for ip in (address, peer)), "invalid private address")
    if app:
        require(ipaddress.ip_interface(peers[app]["IPv4Address"]).ip == peer, "wrong app peer")
    require(not item["RestartCount"] and item["State"]["StartedAt"], "Collector restarted")
    return Receiver(name, network["Id"], str(address), str(peer), env["HVO244_PROBE"], item["State"]["StartedAt"])


# Fresh Silo install after owner bootstrap (ComposeDeployment.Render,
# SiloRuntimeProfile.CameraAgentSettings and SiloInstallation). No archive,
# retained catalog selection, password file or external replay runner.
INSTALLER_KEYS = frozenset({
    "CameraAgent__ConfigFilePath", "CameraAgent__RawIngressRoot", "CameraAgent__InstallerNightlyDefaults",
    "CameraAgent__Observatory__LatitudeDegrees", "CameraAgent__Observatory__LongitudeDegrees",
    "CameraAgent__Observatory__ElevationMeters", "CameraAgent__Observatory__TimeZoneId",
    "CameraAgent__DeploymentLocation__LocationId", "CameraAgent__DeploymentLocation__Source",
    "CameraAgent__DeploymentLocation__SourceKind", "CameraAgent__DeploymentLocation__EffectiveFromUtc",
    "CameraAgent__ProcessingGraphs__ReplayProfile", "CameraAgent__ProcessingGraphs__LocalRunner__SocketPath",
    "CameraAgent__ProcessingGraphs__LocalRunner__AuthorizationKeyFile",
    "Catalog__Root", "Catalog__RequiredCatalogId", "Catalog__RequiredPackageKind", "Catalog__RequiredPackageVersion",
    "LocalIdentity__AdminEmail", "LocalIdentity__CookieName", "LocalIdentity__DatabasePath",
    "LocalIdentity__AllowMissingAdminPassword", "InstallationVerification__Token", "LifecycleControl__Token",
    "DeviceProvisioning__StateDirectory", "CameraAgent__FirstBootPause__Id",
    "CameraAgent__Silo__StateContract", "CameraAgent__Silo__Endpoint", "CameraAgent__Silo__Bucket",
    "CameraAgent__Silo__StoreId", "CameraAgent__Silo__StorageBindingId", "CameraAgent__Silo__WriterGeneration",
    "CameraAgent__Silo__AccessKey", "CameraAgent__Silo__SecretKey",
})


def installer_inventory(instance, additions):
    # Compare exact directory entries before opening any setting. Case aliases
    # can change .NET configuration even on a case-sensitive filesystem.
    directory = private(canonical(instance / "config/secrets"))
    fd = os.open(directory, assets.DIRECTORY_FLAGS)
    try:
        before = assets.fingerprint(os.fstat(fd))
        expected = INSTALLER_KEYS.union(additions)
        require(set(os.listdir(fd)) == expected, "unexpected held settings inventory")
        generated = {}
        for name in expected:
            info = os.stat(name, dir_fd=fd, follow_symlinks=False)
            require(stat.S_ISREG(info.st_mode) and info.st_uid == os.getuid() and info.st_nlink == 1
                    and not info.st_mode & 0o077, "unsafe held setting")
            if name in INSTALLER_KEYS:
                # Pin metadata only. Never copy installer credentials into evidence.
                generated[name] = assets.fingerprint(info)
        require(assets.fingerprint(directory.lstat()) == before, "held settings directory changed")
        return before[:2], generated
    finally:
        os.close(fd)


def configure(instance, collector, camera, mode, level):
    settings = private(canonical(instance / "config/secrets"))
    expected = {"Telemetry__ProductionProfiling": mode,
                "Logging__LogLevel__HVO.SkyMonitor.CameraAgent.Common": level,
                "OTEL_EXPORTER_OTLP_ENDPOINT": f"https://{collector.name}:4318",
                "OTEL_EXPORTER_OTLP_PROTOCOL": "http/protobuf",
                "OTEL_EXPORTER_OTLP_HEADERS": "x-hvo-probe=" + collector.probe,
                "OTEL_METRIC_EXPORT_INTERVAL": "30000",
                "OTEL_RESOURCE_ATTRIBUTES": "hvo.profile=" + camera,
                "OTEL_SERVICE_NAME": "hvo-camera"}
    for key, value in expected.items():
        create_file(settings / key, value)
    return expected


def snapshot(directory):
    fd = os.open(canonical(directory), assets.DIRECTORY_FLAGS)
    try:
        return assets.release_snapshot(fd)
    finally:
        os.close(fd)


class UseGuard:
    """Pin the original comparison through staging, held activation and first resume."""

    def __init__(self, args):
        self.args = args
        self.snapshots = {canonical(path): snapshot(path) for path in (args.release_dir, args.kit, args.operator_dir)}
        self.plan, self.check = check_use(args)
        name = args.camera + ".json"
        self.camera_bytes = private_data(Path(args.kit) / name)
        require(hashlib.sha256(self.camera_bytes).hexdigest() == self.plan["files"][name], "camera changed")
        self.instance = None
        self.settings = {}

    def hold(self, instance):
        self.instance = instance
        self.generated = installer_inventory(instance, ())
        self.verify()

    def configure_held(self, collector):
        self.verify()
        self.settings = configure(self.instance, collector, self.args.camera, "Enabled", self.plan["logLevel"])
        self.verify()
        directory = self.instance / "config/secrets"
        self.snapshots[directory] = snapshot(directory)

    def staged(self, root, install, release, catalog, source):
        self.verify()
        package = self.plan["package"]
        require(release == root / "release" and install == silo.release_installer(root, package["platform"]) and
                catalog.parent == root / "catalog", "unexpected staged paths")
        self.snapshots.update({release: snapshot(release), catalog: snapshot(catalog)})
        # Recompute the full builder comparison on the actual private copies.
        staged_args = SimpleNamespace(**{**vars(self.args), "release_dir": release})
        require(check_use(staged_args) == (self.plan, self.check), "staged package changed")
        _, builder = operator_inputs(self.args, self.plan)
        require(source["sourceCommit"] == source["commit"] == package["sourceCommit"] and
                source["imageIndexDigest"] == builder["release"]["cameraAgentImageDigest"] and
                source["assetsSha256"] == builder["assetChecksums"] and
                digest(install) == package["installerSha256"], "staged release identity changed")

        # The installer consumes the extracted catalog, not just its verified archive.
        archive, = (name for name in builder["assetChecksums"]
                    if name.endswith(".bundle.tar.gz") and not name.startswith("openngc-"))
        with tarfile.open(release / archive, "r:gz") as bundle:
            remaining = set(self.snapshots[catalog][1])
            for member in bundle:
                if member.isdir():
                    continue
                path = Path(member.name)
                require(member.isfile() and path.parent == Path(catalog.name) and path.name in remaining,
                        "unexpected catalog entry")
                with bundle.extractfile(member) as stream:
                    require(hashlib.file_digest(stream, "sha256").hexdigest() == digest(catalog / path.name),
                            "staged catalog changed")
                remaining.remove(path.name)
            require(not remaining, "unexpected staged catalog files")
        self.verify()

    def verify(self):
        # Reuse only pinned hashes. Re-read the trusted inputs and check the
        # private files' identities after potentially slow ancestry checks.
        require(operator_inputs(self.args, self.plan)[0] == self.check and load_kit(self.args) == self.plan,
                "profiling inputs changed")
        if self.instance is not None:
            require(installer_inventory(self.instance, self.settings) == self.generated,
                    "installer settings changed")
            require(private_data(canonical(self.instance / silo.FIXTURE_CAMERA_FILE)) == self.camera_bytes,
                    "installed fixture changed")
            for key, expected in {"CameraAgent__ConfigFilePath": silo.FIXTURE_CAMERA_PATH, **self.settings}.items():
                require(private_data(canonical(self.instance / "config/secrets" / key)) == expected.encode(),
                        "held settings changed")
        require(all(snapshot(path) == pinned for path, pinned in self.snapshots.items()), "profiling files changed")
        check_freshness(self.check)


# The Collector derives fixed, unlabelled gauges from the two ingress sums.
# Require one point of each type per export, including the first one. Any
# unmatched point makes the cumulative witness counts inconsistent.
FIELDS = {"points", "frames", "bytes", "frames_value", "bytes_value",
          "frames_time", "bytes_time", "frames_start", "bytes_start"}


@dataclass(frozen=True)
class Sample:
    exports: int
    frames: int
    starts: tuple
    times: tuple
    received: int


def parse_sample(body, size):
    require(len(body) <= 16384, "oversized witness")
    values = {}
    stamps = set()
    for line in body.decode("ascii").splitlines():
        if not line or line.startswith("#"):
            continue
        match = re.fullmatch(r"witness_([a-z_]+) (\d+(?:\.\d+)?(?:e\+?\d{1,2})?) (\d{13})", line)
        require(match and match[1] in FIELDS and match[1] not in values, "unexpected or duplicate series")
        value = Decimal(match[2])
        require(0 < value < 2**53 and value == int(value), "invalid witness value")
        values[match[1]] = int(value)
        stamps.add(int(match[3]))
    if not values:
        return None
    require(values.keys() == FIELDS and len(stamps) == 1, "partial or mixed export")
    require(values["frames"] == values["bytes"] and values["frames"] * 2 == values["points"],
            "unmatched peer, metric or workload")
    frames = values["frames_value"]
    require(values["bytes_value"] == frames * size, "unexpected sensor or inconsistent counters")
    starts = values["frames_start"], values["bytes_start"]
    times = values["frames_time"], values["bytes_time"]
    received = stamps.pop()
    require(max(starts) <= min(times) and max(times) <= received <= min(times) + 5000,
            "invalid export timestamps")
    return Sample(values["frames"], frames, starts, times, received)


def read_sample(address, size):
    client = http.client.HTTPConnection(address, 8889, timeout=3)
    try:
        client.request("GET", "/metrics")
        response = client.getresponse()
        require(response.status == 200, "Collector witness unavailable")
        return parse_sample(response.read(16385), size)
    finally:
        client.close()


def check_progress(sample, previous, now, held):
    if sample is None:
        require(previous is None, "lost stream")
        return
    require(min(sample.starts) >= held and sample.received <= now <= sample.received + 35000,
            "stale stream")
    if previous is None:
        require(sample.exports == 1 and now - sample.received <= 5000, "missing initial export")
    elif sample != previous:
        require(sample.exports == previous.exports + 1 and sample.frames > previous.frames and
                sample.starts == previous.starts and now - sample.received <= 5000 and
                all(15000 <= end - start <= 35000 for start, end in zip(previous.times, sample.times)),
                "lost, reset or replayed stream")


def check_admissions(rows, prior, size):
    require(len(rows) < 256 and rows[:len(prior)] == prior, "admission loss or mutation")
    require(len({row["capture"] for row in rows}) == len(rows), "duplicate capture")
    for i, row in enumerate(rows):
        require(row["length"] == size and row["state"] == "committed" and
                row["startedMs"] <= row["committedMs"], "invalid admission")
        if i:
            require(row["cursor"] == rows[i-1]["cursor"] + 1 and row["sequence"] == rows[i-1]["sequence"] + 1,
                    "noncontiguous admissions")


def exact_pairs(agent, size, ledger, captures, deadline):
    require(len(captures) == 6 and len({c["capture"] for c in captures}) == 6, "need six independent captures")
    seen = set()
    for capture in captures:
        key = capture["capture"]
        while True:
            require(time.monotonic() < deadline, "six-pair deadline elapsed")
            rows = silo.read_sql(agent.catalog, """
                SELECT p.generation, p.sequence, p.record_index, p.group_id, p.revision_id, m.sha256, m.length, m.role
                FROM publications p JOIN publication_members m USING(group_id, revision_id)
                WHERE p.state='visible' AND (
                    (p.group_id=? AND p.revision_id='raw-1' AND m.role='raw') OR
                    (p.group_kind='processing-products' AND m.role='Preview'
                     AND json_extract(p.manifest_json, '$.provenance.retentionCaptureId')=?))
                """, (key, key))
            if len(rows) < 2:
                time.sleep(1)
                continue
            pair = {item["role"]: item for item in rows}
            require(len(rows) == 2 and set(pair) == {"raw", "Preview"} and
                    pair["raw"]["sha256"] == capture["sha256"] and pair["raw"]["length"] == size,
                    "admission or product mismatch")
            positions = [(row["generation"], row["sequence"], row["record_index"]) for row in rows]
            require(len(set(positions)) == 2 and not seen.intersection(positions), "duplicate publication")
            seen.update(positions)
            for role in rows:
                position = role["generation"], role["sequence"], role["record_index"]
                batch = agent.sample((*position[:2], position[2] - 1))
                require(batch and tuple(batch[0][k] for k in ("generation", "sequence", "ordinal")) == position and
                        batch[0]["groupId"] == role["group_id"] and batch[0]["revisionId"] == role["revision_id"] and
                        any(x["sha256"] == role["sha256"] and x["length"] == role["length"]
                            for x in batch[0]["objects"][1:]), "missing exact member")
                silo.verify_publication(agent.s3, batch[0], recovery_deadline=deadline)
            require(time.monotonic() < deadline, "readback timeout")
            ledger.write({"kind": "readback", "sequence": capture["sequence"], "rawSha256": capture["sha256"],
                          "previewSha256": pair["Preview"]["sha256"]})
            break


def observe(agent, size, ledger, collector, verify_peer, held):
    deadline = time.monotonic() + 65
    baseline = previous = None
    prior = []
    while True:
        require(time.monotonic() < deadline, "missing fresh ingress export or pairs")
        sample = read_sample(collector.address, size)
        now = time.time_ns() // 1_000_000
        check_progress(sample, previous, now, held)
        if sample != previous:
            verify_peer()
            rows = silo.admissions(agent.admissions)
            check_admissions(rows, prior, size)
            require(len(rows) == sample.frames and all(held <= r["startedMs"] and
                    r["committedMs"] <= min(sample.times) for r in rows),
                    "export does not match the journal high-water mark")
            require(time.monotonic() < deadline, "export deadline elapsed")
            if baseline is None:
                baseline = sample
                boundary = time.time_ns() // 1_000_000
                require(now <= boundary <= sample.received + 5000, "baseline was not aligned in time")
                deadline = time.monotonic() + 240
                ledger.write({"kind": "baseline", "frames": baseline.frames, "bytes": baseline.frames * size,
                              "cursor": rows[-1]["cursor"], "sequence": rows[-1]["sequence"],
                              "observedMs": boundary, "receivedMs": baseline.received})
            else:
                captures = rows[baseline.frames:]
                require(len(captures) <= 6 and all(row["startedMs"] > boundary for row in captures),
                        "overlapping or ambiguous capture window")
                if len(captures) == 6:
                    exact_pairs(agent, size, ledger, captures, deadline)
                    verify_peer()
                    # The same receipt must still be present after exact reads. A
                    # later export needs a new journal boundary and a fresh run.
                    require(read_sample(collector.address, size) == sample and
                            0 <= time.time_ns() // 1_000_000 - sample.received <= 35000 and
                            silo.admissions(agent.admissions) == rows and time.monotonic() < deadline,
                            "window changed during readback")
                    ledger.write({"kind": "ingress", "framesDelta": sample.frames - baseline.frames,
                                  "bytesDelta": len(captures) * size, "exports": sample.exports,
                                  "receivedMs": sample.received})
                    return
            previous, prior = sample, rows
        time.sleep(1)


class RehearsalStopped(BaseException):
    """An operator stop or the outer deadline must escape transient request retries."""


class StopHandler:
    def __init__(self):
        self.deferred = False
        self.requested = False
        self.armed = False

    def __call__(self, _signum, _frame):
        if not self.requested:
            self.requested = True
            if not self.deferred:
                raise RehearsalStopped

    def check(self):
        if self.requested:
            raise RehearsalStopped

    @contextmanager
    def interruptible(self):
        # The caller's finally must already be in force when we switch back.
        # A first stop can interrupt this very transition. It latches before
        # raising, so even then no repeat can interrupt the caller's teardown.
        try:
            self.deferred = False
            self.check()
            yield
        finally:
            self.deferred = True

    @contextmanager
    def defer(self):
        previous = self.deferred
        try:
            self.deferred = True
            yield
        finally:
            self.deferred = previous
            if not previous:
                self.check()

    @contextmanager
    def command_scope(self):
        if self.deferred:
            yield nullcontext, nullcontext
            return
        # Latch stops during PID registration and cleanup. The exec handshake
        # and communication each open an interruptible interval.
        with self.defer():
            self.check()
            yield self.interruptible, self.defer

    def disarm(self):
        if self.armed:
            signal.setitimer(signal.ITIMER_REAL, 0)
            self.armed = False


COMMAND_SECONDS = 900


def rehearse(args, stop=None):
    silo.check_python()
    stop = stop or StopHandler()
    runner = Commands(COMMAND_SECONDS, command_scope=stop.command_scope)
    guard = UseGuard(args)
    plan = guard.plan
    package = plan["package"]
    root = silo.check_root(args.root, runner, fresh=True)
    output = canonical(args.output, exists=False)
    private(output.parent)
    require(not output.is_relative_to(silo.REPO) and not os.path.lexists(output), "need fresh private output")
    for parent in (canonical(args.release_dir), canonical(args.kit)):
        require(not root.is_relative_to(parent) and not output.is_relative_to(parent), "overlapping roots")
    camera = Path(args.kit) / (args.camera + ".json")
    release_dir = canonical(args.release_dir)
    require(shutil.disk_usage(root.parent).free >= 16 * 2**30 + sum(p.stat().st_size for p in release_dir.iterdir()),
            "insufficient disposable capacity")
    invocation = uuid.uuid4().hex
    instance = str(uuid.uuid4())
    docker = Docker(runner, args.docker_socket, root / "docker", invocation, root, instance)
    arch = docker.native_arch()
    require(arch == package["platform"], "wrong native platform")
    docker.require_fresh()
    size = PROFILES[args.camera][1]

    def inspect_receiver(app=None):
        return receiver(docker, args.collector_id, Path(args.kit), args.camera, app)

    collector = inspect_receiver()
    require(read_sample(collector.address, size) is None, "use a fresh Collector")
    install = SimpleNamespace(release_dir=args.release_dir, pre_beta_unattested=False, archive_profile=None,
                              release_tag=package["sourceCommit"], expect_checksums_sha256=package["checksumsSha256"],
                              phase="campaign", camera_config=camera)

    def inspect_app(app):
        item = docker.inspect("container", app)
        labels = item["Config"]["Labels"]
        require(labels.get(INSTANCE_LABEL) == instance and labels.get(PROJECT_LABEL) == docker.project and
                labels.get("com.docker.compose.service") == "cameraagent", "unexpected installed instance")
        return item

    def while_held(path, app, source):
        item = inspect_app(app)
        require(not item["State"]["Running"] and
                source["cameraFixtureSha256"] == plan["files"][camera.name], "held instance changed")
        require(inspect_receiver() == collector, "Collector changed")
        guard.hold(path)
        docker.run("network", "connect", "--ip", collector.peer, collector.network, app)
        guard.configure_held(collector)

    guard.verify()
    output.mkdir(mode=0o700)
    evidence = silo.Ledger(output / "rehearsal.jsonl", labels={"qualification": "incomplete"})
    try:
        evidence.write({"kind": "start", "planSha256": args.plan_sha256, "camera": args.camera,
                        "invocation": invocation})
        identity = None
        try:
            stop.deferred = True
            root.mkdir(mode=0o700)
            identity, _ = silo._capture_directory_identity(root)
            require(identity is not None, "missing owned root identity")
            with stop.interruptible():
                (root / "docker").mkdir()
                agent, _, _, _, _, state, app, _ = silo.install_release(
                    install, runner, docker, root, arch, instance, invocation, prepare_held=while_held, profiling=guard)
                evidence.write({"kind": "installed", "source": state["source"]})
                item = inspect_app(app)
                host = item["HostConfig"]
                require(not host["Privileged"] and host["ReadonlyRootfs"] and
                        "ALL" in host["CapDrop"] and not host["CapAdd"] and
                        re.fullmatch("[1-9][0-9]*(:[0-9]+)?", item["Config"]["User"]) and
                        collector.network in [edge["NetworkID"] for edge in item["NetworkSettings"]["Networks"].values()],
                        "unexpected installed isolation")
                started = item["State"]["StartedAt"]

                def verify_peer():
                    current = inspect_app(app)
                    require(current["State"]["Running"] and
                            current["State"]["StartedAt"] == started and not current["RestartCount"] and
                            inspect_receiver(app) == collector, "app, Collector or network changed")

                verify_peer()
                observe(agent, size, evidence, collector, verify_peer,
                        int(datetime.fromisoformat(started).timestamp() * 1000))
                require(agent.ready(), "lost Silo readiness")
        finally:
            try:
                stop.disarm()
            finally:
                if identity is not None:
                    silo.cleanup_run(docker, root, instance, expected_root_identity=identity)
                    evidence.write({"kind": "cleanup", "completed": True})
        stop.check()
    except BaseException as error:
        evidence.write({"kind": "aborted", "type": type(error).__name__})
        raise
    finally:
        evidence.close()


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--disposable-install", action="store_true", required=True)
    for field in ("kit", "plan-sha256", "release-dir", "operator-dir", "root", "output", "docker-socket", "collector-id"):
        parser.add_argument("--" + field, required=True)
    parser.add_argument("--camera", required=True, choices=PROFILES)
    args = parser.parse_args()

    stop = StopHandler()
    stop.deferred = True
    previous = {}
    try:
        try:
            for sig in (signal.SIGINT, signal.SIGHUP, signal.SIGTERM, signal.SIGALRM):
                previous[sig] = signal.signal(sig, stop)
            stop.armed = True
            signal.setitimer(signal.ITIMER_REAL, COMMAND_SECONDS)
            with stop.interruptible():
                rehearse(args, stop)
        finally:
            try:
                stop.disarm()
            finally:
                for sig, handler in previous.items():
                    signal.signal(sig, handler)
        stop.check()
    except (RehearsalStopped, Exception) as error:
        print("Installed rehearsal stopped:", type(error).__name__, file=sys.stderr)
        return 1
    print("Six exact pairs and matching ingress counters. Qualification incomplete.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
