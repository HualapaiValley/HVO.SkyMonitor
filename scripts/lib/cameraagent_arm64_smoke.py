"""Provision the ARM64 smoke's local Silo and verify committed capture evidence."""

from collections import Counter
import datetime as dt
import ipaddress
import json
import os
from pathlib import Path
import signal
import sqlite3
import subprocess
import sys
import uuid

from cameraagent_silo_evidence import exact, publications, verify_publication
from cameraagent_silo_qualification import STATE, bootstrap, local_store
from cameraagent_silo_runtime import Commands, Docker, ID, IMAGE, QualificationError, S3, create_file, private, require

LABEL = "io.hvo.skymonitor.arm64-ci-run"
PORT = 9000
SETTINGS = "CameraAgent__Silo__"
ROLES = {"raw": "Raw", "preview": "Preview", "annotatedpreview": "AnnotatedPreview"}


class SmokeDocker:
    """Use the harness's Docker context and ownership label with the shared fixture."""

    def __init__(self, run_key):
        self.command = Commands(240)
        self.run_key = run_key

    def run(self, *args, **kwargs):
        return self.command.run(["docker", *args], **kwargs)

    def create(self, kind, name, *args):
        flags = ["--name", name] if kind == "container" else []
        identity = self.run(kind, "create", "--label", f"{LABEL}={self.run_key}", *flags, *args,
                            *([name] if kind == "network" else [])).strip()
        require(ID.fullmatch(identity), "Docker create did not return a full resource ID")
        item = self.inspect(kind, identity)
        require(item["Id"] == identity and item["Name"].lstrip("/") == name,
                "Docker create returned an unexpected resource")
        return identity

    def inspect(self, kind, identity):
        item, = json.loads(self.run(kind, "inspect", identity))
        labels = item["Config"]["Labels"] if kind == "container" else item["Labels"]
        require((labels or {}).get(LABEL) == self.run_key, "Docker resource is not owned by this ARM64 run")
        return item


def private_bridge(docker, name, container_names):
    network = docker.inspect("network", name)
    require(network["Internal"] is True and network["Driver"] == "bridge",
            "smoke network is not an internal Docker bridge")
    identities = set()
    for container_name in container_names:
        container = docker.inspect("container", container_name)
        host_config = container["HostConfig"]
        endpoints = container["NetworkSettings"]["Networks"]
        require(not host_config["PortBindings"] and not host_config["PublishAllPorts"] and
                len(endpoints) == 1 and next(iter(endpoints.values()))["NetworkID"] == network["Id"],
                "smoke container must use only the internal bridge with no published ports")
        identities.add(container["Id"])
    require(identities == set(network["Containers"] or {}), "smoke bridge has unexpected members")


def prepare_silo(run_key, name, root, publish_settings, container_settings, evidence):
    docker = SmokeDocker(run_key)
    arch = Docker.arch(os.uname().machine)
    docker.run("pull", "--platform", f"linux/{arch}", IMAGE, seconds=120)
    container, host, admin, password, image = local_store(docker, root, arch, name)
    private_bridge(docker, name, (container,))
    require(ipaddress.ip_address(host).version == 4, "Silo internal bridge has no IPv4 endpoint")

    # Each smoke starts with its own versioned bucket, writer binding, and local state.
    for settings, endpoint in ((publish_settings, host), (container_settings, name)):
        store, store_id, binding = bootstrap(docker, container, host, str(uuid.uuid4()), admin, password)
        settings.mkdir(mode=0o700)
        for key, value in {
            "StateContract": STATE, "Endpoint": f"http://{endpoint}:{PORT}", "Bucket": store.bucket,
            "StoreId": store_id, "StorageBindingId": binding, "WriterGeneration": "1",
            "AccessKey": store.access, "SecretKey": store.secret,
        }.items():
            create_file(settings / (SETTINGS + key), value)
    create_file(evidence / "silo-runtime.json", json.dumps({
        **image, "architecture": arch, "internalNetwork": True, "publishedPorts": False,
    }) + "\n")


def capture_evidence(agent_root, settings, network, run_key, evidence):
    def setting(key):
        return private(settings / (SETTINGS + key), directory=False).read_text()

    docker = SmokeDocker(run_key)
    silo = docker.inspect("container", network)
    host = silo["NetworkSettings"]["Networks"][network]["IPAddress"]
    s3 = S3(host, PORT, setting("Bucket"), setting("AccessKey"), setting("SecretKey"))
    rows = publications(agent_root / ".silo/catalog-index.db", agent_root / ".silo/publication-state.db", s3.bucket)
    require(len(rows) < 256, "bounded smoke exceeded the Silo publication evidence limit")
    counts = Counter()
    captures = []
    for row in rows:
        if row["groupKind"] not in ("raw-capture", "processing-products"):
            continue
        verify_publication(s3, row)
        _, manifest = s3.verify(row["objects"][0], document=True)
        members = [member for member in manifest["members"] if member["required"]]
        require([exact(member) for member in members] == row["objects"][1:],
                "exact Silo manifest members disagree with the committed journal")
        by_role = {member["role"]: member for member in members}
        for member in members:
            if role := ROLES.get(member["role"].lower()):
                require(member["length"] > 0, f"committed {role} payload is empty")
                counts[role] += 1
        if row["groupKind"] == "raw-capture":
            raw = by_role["raw"]
            _, sidecar = s3.verify(exact(by_role["raw-evidence"]), document=True)
            descriptor = sidecar["descriptor"]
            capture = descriptor["capture"]
            require(sidecar["schemaVersion"] == "v2" and descriptor["artifact"]["role"] == "Raw" and
                    capture["captureId"].replace("-", "") == row["groupId"] and
                    descriptor["artifact"]["checksumSha256"].lower() == raw["sha256"] and
                    descriptor["layout"]["byteLength"] == raw["length"],
                    "committed raw object disagrees with its capture sidecar")
            timing = descriptor["timing"]
            captures.append({
                "manifest": row["objects"][0]["key"], "payload": raw["locator"]["key"],
                "versionId": raw["locator"]["versionId"], "sha256": raw["sha256"].upper(),
                "captureSequence": capture["captureSequence"], "exposureStartUtc": timing["exposureStartedUtc"],
                "exposureEndUtc": timing["exposureEndedUtc"],
            })

    require(all(counts[role] > 0 for role in ROLES.values()), "bounded smoke lacks a required committed artifact role")
    captures = sorted(captures, key=lambda row: row["captureSequence"])[:3]
    require(len(captures) == 3, "bounded smoke produced fewer than three verified raw captures")
    sequences = [row["captureSequence"] for row in captures]
    require(sequences == list(range(sequences[0], sequences[0] + 3)), "bounded VirtualSky captures are not consecutive")
    starts = [dt.datetime.fromisoformat(row["exposureStartUtc"]) for row in captures]
    intervals = [round((end - start).total_seconds() * 1000) for start, end in zip(starts, starts[1:])]
    require(all(1500 <= interval <= 5000 for interval in intervals),
            "bounded VirtualSky capture intervals are outside 1.5-5 seconds")

    for filename, data in {
        "capture-evidence.json": captures[0],
        "capture-cadence.json": {"captureCount": 3, "captureSequences": sequences, "intervalMilliseconds": intervals,
                                 "exposureStartedUtc": [row["exposureStartUtc"] for row in captures],
                                 "exposureEndedUtc": [row["exposureEndUtc"] for row in captures]},
        "artifact-role-counts.json": [{"role": role, "count": count} for role, count in sorted(counts.items())],
    }.items():
        create_file(evidence / filename, json.dumps(data) + "\n")


def main():
    os.umask(0o077)
    command, run_key, name, *args = sys.argv[1:]
    try:
        if command == "prepare":
            prepare_silo(run_key, name, *map(Path, args))
        elif command == "verify-network":
            private_bridge(SmokeDocker(run_key), name, (name, args[0]))
        elif command == "verify-captures":
            agent_root, settings, evidence = map(Path, args)
            capture_evidence(agent_root, settings, name, run_key, evidence)
        else:
            raise QualificationError("unknown smoke command")
    except QualificationError as error:
        sys.exit(f"ARM64 Silo smoke failed: {error}")
    except (OSError, ValueError, KeyError, sqlite3.Error, subprocess.TimeoutExpired) as error:
        # Paths, endpoints, and credential files are private to the smoke.
        sys.exit(f"ARM64 Silo smoke failed: {type(error).__name__}")


def interrupted(signum, _frame):
    # Unwind Commands.run so an interrupted Docker CLI is reaped before shell cleanup.
    raise SystemExit(128 + signum)


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, interrupted)
    signal.signal(signal.SIGINT, interrupted)
    main()
