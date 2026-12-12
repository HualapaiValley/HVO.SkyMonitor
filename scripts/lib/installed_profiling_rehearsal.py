"""One authorized disposable Linux install, six exact readbacks, then teardown. Never profile a site."""

import argparse
import http.client
import ipaddress
import os
from pathlib import Path
import re
import shutil
import signal
import sys
import time
from types import SimpleNamespace
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from installed_profiling import COLLECTOR, PROFILES, fixture, load_kit, silo
from cameraagent_silo_runtime import Commands, Docker, ID, canonical, create_file, private, require, retry


def receiver(docker, identity):
    require(ID.fullmatch(identity), "use a full Collector container ID")
    item = docker.inspect("container", identity)
    config = item["Config"]
    host = item["HostConfig"]
    require(config["Image"] == COLLECTOR and item["State"]["Running"] and
            config["Labels"].get("io.hvo.profiling") == "244-disposable" and
            not host["Privileged"] and not host["PortBindings"] and host["ReadonlyRootfs"] and
            "ALL" in host["CapDrop"] and not host["CapAdd"] and
            re.fullmatch("[1-9][0-9]*(:[0-9]+)?", config["User"]), "unexpected Collector")
    name = item["Name"].removeprefix("/")
    require(re.fullmatch(r"hvo244-[0-9a-f]{32}(?:\.[a-z0-9-]+)+", name) and len(name) <= 253,
            "use the disposable TLS name")
    edges = list(item["NetworkSettings"]["Networks"].values())
    require(len(edges) == 1, "need a dedicated private Collector network")
    network = docker.inspect("network", edges[0]["NetworkID"])
    require(network["Internal"] and network["Driver"] == "bridge" and
            set(network["Containers"]) == {identity}, "Collector network is shared")
    address = ipaddress.IPv4Address(edges[0]["IPAddress"])
    require(address.is_private and not address.is_loopback and not address.is_link_local and not address.is_unspecified,
            "invalid Collector address")
    return name, network["Id"], str(address)


def points(address):
    client = http.client.HTTPConnection(address, 8888, timeout=3)
    try:
        client.request("GET", "/metrics")
        response = client.getresponse()
        body = response.read(1_048_577)
        require(response.status == 200 and len(body) <= 1_048_576, "Collector self-metrics unavailable")
        pattern = rb"^otelcol_receiver_accepted_metric_points(?:_total)?(?:\{[^\n]*\})? ([0-9]+)$"
        values = re.findall(pattern, body, re.MULTILINE)
        return sum(int(value) for value in values) if values else None
    finally:
        client.close()


def configure(instance, name, mode, level):
    settings = private(canonical(instance / "config/secrets"))
    for key, value in {"Telemetry__ProductionProfiling": mode,
                       "Logging__LogLevel__HVO.SkyMonitor.CameraAgent.Common": level,
                       "OTEL_EXPORTER_OTLP_ENDPOINT": f"https://{name}:4318",
                       "OTEL_EXPORTER_OTLP_PROTOCOL": "http/protobuf"}.items():
        create_file(settings / key, value)


def exact_pairs(agent, size, ledger):
    deadline = time.monotonic() + 240
    verified = set()
    while len(verified) < 6:
        require(time.monotonic() < deadline, "six-pair deadline elapsed")
        for capture in silo.admissions(agent.admissions, committed_only=True)[:6]:
            key = capture["capture"]
            if key in verified:
                continue
            require(capture["length"] == size, "wrong frame size")
            rows = silo.read_sql(agent.catalog, """
                SELECT p.generation, p.sequence, p.record_index, m.sha256, m.length, m.role
                FROM publications p JOIN publication_members m USING(group_id, revision_id)
                WHERE p.state='visible' AND (
                    (p.group_id=? AND p.revision_id='raw-1' AND m.role='raw') OR
                    (p.group_kind='processing-products' AND m.role='Preview'
                     AND json_extract(p.manifest_json, '$.provenance.retentionCaptureId')=?))
                """, (key, key))
            if len(rows) < 2:
                continue
            pair = {item["role"]: item for item in rows}
            require(len(rows) == 2 and set(pair) == {"raw", "Preview"} and
                    pair["raw"]["sha256"] == capture["sha256"] and pair["raw"]["length"] == size,
                    "admission or product mismatch")
            for role in rows:
                position = role["generation"], role["sequence"], role["record_index"]
                batch = agent.sample((*position[:2], position[2] - 1))
                require(batch and tuple(batch[0][k] for k in ("generation", "sequence", "ordinal")) == position and
                        any(x["sha256"] == role["sha256"] and x["length"] == role["length"]
                            for x in batch[0]["objects"][1:]), "missing exact member")
                silo.verify_publication(agent.s3, batch[0], recovery_deadline=deadline)
            ledger.write({"kind": "readback", "sequence": capture["sequence"], "rawSha256": capture["sha256"],
                          "previewSha256": pair["Preview"]["sha256"]})
            verified.add(key)
        if len(verified) < 6:
            time.sleep(2)


def rehearse(args):
    silo.check_python()
    plan = load_kit(args)
    package = plan["package"]
    runner = Commands(900)
    root = silo.check_root(args.root, runner, fresh=True)
    output = canonical(args.output, exists=False)
    private(output.parent)
    require(not output.is_relative_to(silo.REPO) and not os.path.lexists(output), "need fresh private output")
    for parent in (canonical(args.release_dir), canonical(args.kit)):
        require(not root.is_relative_to(parent) and not output.is_relative_to(parent), "overlapping roots")
    camera = Path(args.kit) / (args.camera + ".json")
    require(camera.read_text() == fixture(args.camera), "unexpected camera profile")
    release_dir = canonical(args.release_dir)
    require(shutil.disk_usage(root.parent).free >= 16 * 2**30 + sum(p.stat().st_size for p in release_dir.iterdir()),
            "insufficient disposable capacity")
    invocation = uuid.uuid4().hex
    instance = str(uuid.uuid4())
    docker = Docker(runner, args.docker_socket, root / "docker", invocation, root, instance)
    arch = docker.native_arch()
    require(arch == package["platform"], "wrong native platform")
    docker.require_fresh()
    name, network, address = receiver(docker, args.collector_id)
    require(points(address) in (None, 0), "use a fresh Collector")
    install = SimpleNamespace(release_dir=args.release_dir, pre_beta_unattested=False, archive_profile=None,
                              release_tag=package["sourceCommit"], expect_checksums_sha256=package["checksumsSha256"],
                              phase="campaign", camera_config=camera)

    def while_held(path, app, source):
        item = docker.inspect("container", app)
        require(docker.owns("container", item) and not item["State"]["Running"] and
                source["cameraFixtureSha256"] == plan["files"][camera.name], "held instance changed")
        require(receiver(docker, args.collector_id) == (name, network, address), "Collector changed")
        docker.run("network", "connect", network, app)
        configure(path, name, "Enabled", plan["logLevel"])

    output.mkdir(mode=0o700)
    evidence = silo.Ledger(output / "rehearsal.jsonl", labels={"qualification": "incomplete"})
    try:
        evidence.write({"kind": "start", "planSha256": args.plan_sha256, "camera": args.camera,
                        "invocation": invocation, "instance": instance})
        root.mkdir(mode=0o700)
        identity, _ = silo._capture_directory_identity(root)
        try:
            signal.setitimer(signal.ITIMER_REAL, max(.001, runner.deadline - time.monotonic()))
            (root / "docker").mkdir()
            agent, _, _, _, _, state, app, _ = silo.install_release(
                install, runner, docker, root, arch, instance, invocation, prepare_held=while_held)
            evidence.write({"kind": "installed", "source": state["source"]})
            item = docker.inspect("container", app)
            host = item["HostConfig"]
            require(docker.owns("container", item) and not host["Privileged"] and host["ReadonlyRootfs"] and
                    "ALL" in host["CapDrop"] and not host["CapAdd"] and
                    re.fullmatch("[1-9][0-9]*(:[0-9]+)?", item["Config"]["User"]) and
                    network in [edge["NetworkID"] for edge in item["NetworkSettings"]["Networks"].values()],
                    "unexpected installed isolation")
            before = retry(lambda: points(address), 65, "no Collector activity")
            exact_pairs(agent, PROFILES[args.camera][1], evidence)
            after = points(address)
            require(after is not None and after > before and
                    docker.inspect("container", args.collector_id)["State"]["Running"], "no fresh metric points")
            require(agent.ready(), "lost Silo readiness")
            evidence.write({"kind": "receiver", "acceptedMetricPointsDelta": after - before})
        finally:
            signal.setitimer(signal.ITIMER_REAL, 0)
            silo.cleanup_run(docker, root, instance, expected_root_identity=identity)
            evidence.write({"kind": "cleanup", "completed": True})
    except BaseException as error:
        evidence.write({"kind": "aborted", "type": type(error).__name__})
        raise
    finally:
        evidence.close()


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--disposable-install", action="store_true", required=True)
    for field in ("kit", "plan-sha256", "release-dir", "root", "output", "docker-socket", "collector-id"):
        parser.add_argument("--" + field, required=True)
    parser.add_argument("--camera", required=True, choices=PROFILES)
    args = parser.parse_args()

    def stop(_signum, _frame):
        raise InterruptedError

    for sig in (signal.SIGINT, signal.SIGHUP, signal.SIGTERM, signal.SIGALRM):
        signal.signal(sig, stop)
    try:
        rehearse(args)
    except Exception as error:
        print("Installed rehearsal stopped:", type(error).__name__, file=sys.stderr)
        return 1
    print("Six readbacks and fresh Collector metrics. Qualification incomplete.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
