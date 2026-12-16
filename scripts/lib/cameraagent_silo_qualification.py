"""CameraAgent Silo qualification entry point. The power-loss phases only observe and verify."""

import argparse
import collections
from concurrent.futures import FIRST_EXCEPTION, ThreadPoolExecutor, wait
import contextlib
import datetime as dt
from email.utils import parsedate_to_datetime
import errno
import hashlib
import html
import http.client
from http.cookies import CookieError, SimpleCookie
import inspect
import io
import ipaddress
import json
import math
import os
from pathlib import Path
import re
import resource
import secrets
import shutil
import signal
import socket
import sqlite3
import ssl
import stat
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import uuid
from urllib.parse import urlencode, urlsplit

from cameraagent_silo_evidence import (CADENCE, CAMERA_PIXEL_FORMATS, FORMAT, HASH, POWER_LOSS_WINDOWS, PRE_BETA_LABELS,
                                      PRE_BETA_NOTICE, PRE_BETA_VERSION, STATE,
                                      Ledger, Witness, admissions, aggregate_reports, export_populated, fixture,
                                      in_flight, normalize_admission_sha256,
                                      percentile, publications, read_sql, release_mode_matches, report,
                                      restore_concurrency, verify_publication)
from cameraagent_silo_runtime import (Commands, Docker, IMAGE, PIN, QualificationError, S3, canonical,
                                     check_silo, create_file, digest, encode, private, require, retry, silo_cgroup_memory,
                                     sync_directory)
from wave4_release import (
    BASELINE_TAG, DEV_PROVENANCE, add_release_arguments, check_asset_checksums, check_commit_manifest, is_commit,
    read_json_object, release_selector_fields, select_release,
)

REPO = Path(__file__).resolve().parents[2]
PROJECT = "HualapaiValley/HVO.SkyMonitor"
BOOT_ID = Path("/proc/sys/kernel/random/boot_id")
APP = "HVO.SkyMonitor.CameraAgent"
LIFECYCLE = "/api/internal/deployment/lifecycle"
OWNER_EMAIL = "qualification@example.test"
SAFE_FILE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,200}")
INSTALLER_CAMERA_PATH = "/app/cameraagent.deploy.json"
FIXTURE_CAMERA_PATH = "/app/data/raw/qualification-camera.json"
FIXTURE_CAMERA_FILE = "state/raw/qualification-camera.json"
WINDOWS = (("hour", 1), ("day", 24), ("week", 168))
ARCHIVE_CATCH_UP_SECONDS = 300
ARCHIVE_STATUS_SAMPLE_SECONDS = 10
# Leave one slot available under CameraAgent's eight-read limit.
ARCHIVE_RESTORE_READERS = 7
# Match the shipped appsettings and installer pipeline defaults, checked by the qualification tests.
FIXTURE_MAXIMUM_WINDOW_INPUTS = 32
FIXTURE_ROLLING_WINDOW_SIZE = 5
PROTECTED_RAW_CAPTURES = 100
PROTECTED_OUTPUTS_PER_NODE = max(100, min(512, 4 * FIXTURE_MAXIMUM_WINDOW_INPUTS))
# Combined preview lineage keeps the preceding rolling inputs. Retention preview decides exact eligibility.
PRESSURE_PROTECTION_CAPTURES = max(PROTECTED_RAW_CAPTURES,
                                   PROTECTED_OUTPUTS_PER_NODE + FIXTURE_ROLLING_WINDOW_SIZE - 1)
# Include a fresh post-fault capture, its successor, and time for processing/publication to settle.
PRESSURE_WARMUP_SECONDS = (PRESSURE_PROTECTION_CAPTURES + 2) * CADENCE + 300
# Cross the threshold without spending its staged-write and capture-rate allowance.
PRESSURE_FILL_SLACK_BYTES = 128 * 2**20
PRESSURE_RECLAIM_SECONDS = 600
BAYER_SEED_CAPTURES = 384
BAYER_SEED_PAYLOAD_BYTES = 32 * 2**20
BAYER_SEED_INTERVAL_SECONDS = 2
BAYER_SEED_TIMEOUT_SECONDS = 1500
BAYER_SEED_LIVE_CAPTURES = 18
CHECKPOINT_HEARTBEAT_SECONDS = 1
# Allow another second for observation, delivery and clock skew.
MAX_FAULT_SAMPLE_AGE = dt.timedelta(seconds=CHECKPOINT_HEARTBEAT_SECONDS + 1)
OPERATOR_MAX_RESPONSE_BYTES = 1024 * 1024
OPERATOR_READ_CHUNK_BYTES = 16384
OPERATOR_REQUEST_TIMEOUT_SECONDS = 15
OPERATOR_ACTIVATION_TIMEOUT_SECONDS = 240
OPERATOR_RETRY_INTERVAL_SECONDS = 0.2
OPERATOR_TRANSIENT_ERRNOS = frozenset({
    errno.ECONNREFUSED,
    errno.ECONNRESET,
    errno.EPIPE,
    errno.EHOSTUNREACH,
    errno.ENETUNREACH,
})
ANTIFORGERY_INPUT_PATTERN = re.compile(r"<input\b[^>]*>", re.IGNORECASE)
ANTIFORGERY_ATTR_PATTERN = re.compile(r'([A-Za-z_:][-A-Za-z0-9_:.]*)\s*=\s*(?:"([^"]*)"|\'([^\']*)\')')
TIMESPAN_PATTERN = re.compile(
    r"\A(-)?(?:([0-9]+)\.)?([0-9]{1,2}):([0-9]{2}):([0-9]{2})(?:\.([0-9]{1,7}))?\Z",
    re.ASCII,
)
TIMEONLY_PATTERN = re.compile(r"\A([0-9]{1,2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]{1,7}))?)?\Z", re.ASCII)
DATEONLY_PATTERN = re.compile(r"\A([0-9]{4})-([0-9]{2})-([0-9]{2})\Z", re.ASCII)
CENTERED_CAMERA_ID_PATTERN = re.compile(r"\A[A-Za-z0-9._-]{1,128}\Z", re.ASCII)
JSON_INT_PATTERN = re.compile(r"\A[+-]?[0-9]+\Z", re.ASCII)
JSON_NUMBER_PATTERN = re.compile(
    r"\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\Z",
    re.ASCII,
)
INT32_MIN = -(1 << 31)
INT32_MAX = (1 << 31) - 1
INT64_MIN = -(1 << 63)
INT64_MAX = (1 << 63) - 1

SENSOR_COLOR_MODES = {"mono": 0, "color": 1}
CAMERA_PIXEL_FORMAT_ENUM = {"mono8": 0, "mono16": 1, "rgb24": 2, "bayerrggb16": 3, "bayerrggb8": 4}
SENSOR_RESPONSE_MODES = {"unspecified": 0, "monochrome": 1, "renderedrgb": 2, "bayerraw": 3}
SAMPLE_BYTE_ORDERS = {"littleendian": 0, "bigendian": 1}
LENS_KINDS = {"unspecified": 0, "fisheye": 1, "rectilinear": 2, "telescope": 3}
FRAME_BINNING_ALGORITHMS = {"identityv1": 0, "chargesumv1": 1, "digitalsumv1": 2, "digitalaveragev1": 3}
FRAME_SAMPLE_PACKINGS = {"bytealigned": 0, "packed": 1}
FRAME_STORED_CODE_TRANSFORMS = {
    "identityv1": 0,
    "rightalignedv1": 1,
    "leftshiftedv1": 2,
    "fullrangescaledv1": 3,
    "opaquecontainerv1": 4,
}
FRAME_LEVEL_CODE_SPACES = {"nativesample": 0, "storedcontainer": 1}
CFA_PATTERNS = {"none": 0, "rggb": 1}
CAPTURE_CADENCE_MODES = {"minimumstartinterval": 0, "continuous": 1}
DAYS_OF_WEEK = {
    "sunday": 0,
    "monday": 1,
    "tuesday": 2,
    "wednesday": 3,
    "thursday": 4,
    "friday": 5,
    "saturday": 6,
}
SCHEDULE_BOUNDARY_KINDS = {
    "fixedlocaltime": 0,
    "sunrise": 1,
    "sunset": 2,
    "civildawn": 3,
    "civildusk": 4,
    "nauticaldawn": 5,
    "nauticaldusk": 6,
    "astronomicaldawn": 7,
    "astronomicaldusk": 8,
}
HORIZON_OBSTRUCTION_SOURCES = {"manual": 0, "synthetic": 1}
EXPOSURE_GAIN_PREFERENCES = {"exposurefirst": 0, "gainfirst": 1}
AUTOMATIC_CONTROL_OWNERSHIPS = {
    "unspecified": 0,
    "disabled": 1,
    "cameranative": 2,
    "hostmetered": 3,
}
CAPTURE_METERING_CFA_SELECTIONS = {
    "none": 0,
    "red": 1,
    "greenonredrow": 2,
    "greenonbluerow": 4,
    "blue": 8,
    "green": 6,
    "all": 15,
}
CAPTURE_METERING_CFA_ALL_MASK = 15
TEMPERATURE_CONTROL_MODES = {"unspecified": 0, "disabled": 1, "target": 2}
CAMERA_FEATURE_DIRECTIVES = {"unspecified": 0, "disabled": 1, "enabled": 2}


def utc():
    return dt.datetime.now(dt.timezone.utc).isoformat()


def parse_utc_timestamp(value, message):
    require(isinstance(value, str), message)
    try:
        timestamp = dt.datetime.fromisoformat(value)
    except ValueError as error:
        raise QualificationError(message) from error
    require(timestamp.utcoffset() == dt.timedelta(0), message)
    return timestamp


def unix_ms():
    return time.time_ns() // 1_000_000


def free_port():
    with socket.socket() as listener:
        listener.bind(("localhost", 0))
        return listener.getsockname()[1]


def check_root(path, runner, *, fresh):
    root = canonical(path, exists=not fresh)
    private(root.parent)
    require(os.getuid() != 0 and not any(character in str(root) for character in (":", ",", "\n", "\r")),
            "use a non-root Docker user and an ordinary private root path")
    require(root.parent != REPO and REPO not in root.parents, "the disposable root must be outside the source checkout")
    fstype = runner.run(["findmnt", "--noheadings", "--output", "FSTYPE", "--target", str(root.parent)]).strip()
    require(fstype == "ext4" and shutil.disk_usage(root.parent).free >= 2**31,
            "qualification needs a private local ext4 parent with at least 2 GiB free")
    if fresh:
        require(not os.path.lexists(root), "the disposable root must be absent")
    else:
        private(root)
    return root


def nvme_backed(root, runner):
    device = runner.run(["findmnt", "--noheadings", "--output", "SOURCE", "--target", str(root.parent)]).strip()
    if not device.startswith("/dev/") or any(ch.isspace() for ch in device):
        return False
    graph = json.loads(runner.run(["lsblk", "--inverse", "--json", "--output", "NAME,TRAN", device]))
    def nvme(node):
        return node["tran"] == "nvme" or any(nvme(child) for child in node.get("children", []))
    return any(nvme(node) for node in graph["blockdevices"])


def require_nvme(root, runner):
    require(nvme_backed(root, runner),
            "physical power-loss qualification must use a local NVMe-backed ext4 filesystem")


def local_catalog(root):
    catalog = root / "catalog"
    version = "hyg-v44-fixture-1"
    target = catalog / "versions" / version
    target.mkdir(parents=True)
    (catalog / "current").symlink_to(Path("versions") / version, target_is_directory=True)
    database = target / "hyg_v44.sqlite"
    shutil.copyfile(REPO / "tests/fixtures/catalog/hyg-v44-subset.sqlite", database)
    create_file(target / "manifest.json", encode({
        "manifestVersion": 2, "package": {"kind": "fixture", "version": version},
        "catalog": {"id": "hyg-v44-fixture", "name": "HYG 4.4 subset test fixture", "version": "4.4-fixture.1"},
        "schemaVersion": "3", "preprocessingVersion": "4",
        "database": {"relativePath": database.name, "sha256": digest(database),
                     "length": database.stat().st_size, "rowCount": 16},
    }))
    return catalog


def configure_qualification_exposure(config):
    # The explicit background overrides both scalar and directional solar light.
    # Keep the real solar regime and advancing sky for schedule/provenance checks.
    module = config["module"]
    module["options"] = {**(module.get("options") or {}), "illuminationMode": "SolarDriven",
                         "renderSolarSystemDisks": False, "backgroundElectronsPerSecond": 2.0}
    exposure = "00:00:00.250"
    for profile in config["schedule"]["setpointProfiles"]:
        profile.update(exposure=exposure, gain=0)
    rig = config["rig"]
    rig["controlPolicy"] = {**(rig.get("controlPolicy") or {}), "exposureControl": "Disabled", "gainControl": "Disabled"}
    pipeline = rig["pipeline"]
    pipeline.update(dayExposure=exposure, nightExposure=exposure, dayGain=0, nightGain=0)
    if (envelope := pipeline.get("envelope")) is not None:
        for setting in ("dayDefaults", "twilightDefaults", "nightDefaults"):
            if (defaults := envelope.get(setting)) is not None:
                defaults.update(exposure=exposure, gain=0)


def configure_scene(root, color, cadence):
    config = json.loads((REPO / f"src/{APP}/cameraagent.sample.json").read_text())
    configure_qualification_exposure(config)
    interval = f"00:00:{cadence:02}"
    for profile in config["schedule"]["setpointProfiles"]:
        profile["captureInterval"] = interval
    config["rig"]["pipeline"]["captureInterval"] = interval
    if color:
        sensor = config["rig"]["sensor"]
        sensor.update(colorMode="Color", pixelFormat="BayerRggb16", responseMode="BayerRaw")
        config["rig"].pop("readout", None)
        config["module"]["options"]["asi174Sensor"]["enabled"] = False
        config["module"]["options"]["asi178Sensor"] = {"enabled": True}
    result = root / "camera.json"
    create_file(result, encode(config))
    return result


class Agent:
    def __init__(self, raw, port, token, s3, *, host="127.0.0.1"):
        self.raw = raw
        self.host = str(_parse_loopback_ip(host))
        self.port = port
        self.token = token
        self.s3 = s3
        self.admissions = raw / "journal/raw-ingress.db"
        self.catalog = raw / ".silo/catalog-index.db"
        self.publisher = raw / ".silo/publication-state.db"

    def api(self, route, *, method="GET", payload=None, bounded=15, deadline=None):
        now = time.monotonic()
        request_deadline = now + bounded
        if deadline is not None:
            request_deadline = min(request_deadline, deadline)
        if request_deadline <= now:
            raise TimeoutError("deadline elapsed")
        client = _DeadlineHTTPConnection(self.host, self.port, deadline=request_deadline)
        headers = {"X-HVO-Installation-Token": self.token, "Content-Type": "application/json"}
        response = None
        try:
            client.request(method, route, encode(payload) if payload is not None else None, headers)
            response = client.getresponse()
            limit = 16 * 1024 * 1024
            chunks = []
            total = 0
            while total < limit:
                if response.isclosed():
                    break
                if time.monotonic() >= request_deadline:
                    raise TimeoutError("deadline elapsed")
                chunk = response.read1(min(64 * 1024, limit - total))
                if not chunk:
                    break
                chunks.append(chunk)
                total += len(chunk)
                if time.monotonic() > request_deadline:
                    raise TimeoutError("deadline elapsed")
            if time.monotonic() > request_deadline:
                raise TimeoutError("deadline elapsed")
            return response.status, b"".join(chunks)
        finally:
            if response is not None:
                with contextlib.suppress(OSError):
                    response.close()
            with contextlib.suppress(OSError):
                client.close()

    def archive_exact(self, client, receipt, member, deadline):
        def update_timeout():
            remaining = deadline - time.monotonic()
            require(remaining > 0, "archive window exceeded its deadline")
            client.timeout = min(30, remaining)
            if client.sock is not None:
                client.sock.settimeout(client.timeout)

        update_timeout()
        request = {"receipt": receipt, "artifactId": member["artifactId"], "artifactRevision": member["revision"]}
        client.request("POST", LIFECYCLE + "/silo/archive/read", encode(request),
                       {"X-HVO-Installation-Token": self.token, "Content-Type": "application/json"})
        with client.getresponse() as response:
            require(response.status == 200 and response.getheader("X-HVO-Content-Sha256") == member["sha256"],
                    "archive read did not return the expected exact digest")
            require(response.getheader("X-HVO-Object-Version-Id") == member["versionId"],
                    "archive read did not return the expected exact version")
            sha = hashlib.sha256()
            length = 0
            while True:
                update_timeout()
                block = response.read1(1024 * 1024)
                if not block:
                    break
                length += len(block)
                require(length <= member["length"], "archive response exceeded its committed length")
                sha.update(block)
            require(length == member["length"] and sha.hexdigest() == member["sha256"],
                    "archive payload checksum or length differed")
            return length

    def ready(self, *, deadline=None):
        def _call(route):
            if deadline is None:
                return self.api(route, bounded=2)
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("deadline elapsed")
            return self.api(route, bounded=min(2.0, remaining), deadline=deadline)

        status, content = _call(LIFECYCLE + "/first-boot")
        if status != 200 or not self.catalog.is_file():
            return None
        health, body = _call("/health")
        # Optional archive degradation does not prevent local Silo readiness.
        if health in (200, 503) and body and any(
                check["name"] == "silo-storage" and check["status"] == "Healthy" for check in json.loads(body)["checks"]):
            return json.loads(content)
        return None

    def sample(self, cursor=(0, 0, -1)):
        if not self.catalog.is_file() or not self.publisher.is_file():
            return []
        return publications(self.catalog, self.publisher, self.s3.bucket, cursor)


def startup_post(agent, route, payload):
    def submit():
        response = agent.api(route, method="POST", payload=payload, bounded=5)
        return response if response[0] != 503 else None
    return retry(submit, 30, "CameraAgent did not accept a request after startup (HTTP 503 or unavailable)")


def local_store(docker, root, arch, name, *, compression="off"):
    root.mkdir(exist_ok=True)
    secrets_dir = root / "store-secrets"
    secrets_dir.mkdir()
    access, secret = secrets.token_hex(12), secrets.token_hex(24)
    create_file(secrets_dir / "root-user", access)
    create_file(secrets_dir / "root-password", secret)
    data = root / "silo"
    data.mkdir()
    docker.run("image", "inspect", IMAGE)
    network = docker.create("network", name, "--internal")
    identity = docker.create(
        "container", name, "--pull", "never", "--platform", f"linux/{arch}", "--network", network,
        "--user", f"{os.getuid()}:{os.getgid()}", "--read-only", "--cap-drop", "ALL",
        "--security-opt", "no-new-privileges:true", "--tmpfs", "/tmp:rw,nosuid,nodev,noexec,mode=1777,size=64m",
        "--mount", f"type=bind,src={data},dst=/data",
        "--mount", f"type=bind,src={secrets_dir},dst=/run/hvo-silo,readonly",
        "--env", "MINIO_BROWSER=off", "--env", "MINIO_FS_OSYNC=on", "--env", "MINIO_UPDATE=off",
        "--env", f"MINIO_COMPRESSION_ENABLE={compression}", "--env", "MINIO_COMPRESSION_ALLOW_ENCRYPTION=off",
        "--env", "MINIO_COMPRESSION_EXTENSIONS=.bin", "--env", "MINIO_COMPRESSION_MIME_TYPES=application/octet-stream",
        "--cpus", "1", "--memory", "1g", "--pids-limit", "256",
        "--env", "MINIO_ROOT_USER_FILE=/run/hvo-silo/root-user",
        "--env", "MINIO_ROOT_PASSWORD_FILE=/run/hvo-silo/root-password",
        "--env", "MINIO_ACCESS_KEY_FILE=/run/hvo-silo/root-user",
        "--env", "MINIO_SECRET_KEY_FILE=/run/hvo-silo/root-password",
        IMAGE, "server", "/data", "--address", ":9000")
    docker.run("container", "start", identity)
    item = docker.inspect("container", identity)
    info, edge = check_silo(item, arch)
    require([v for v in item["Config"]["Env"] if v.startswith("MINIO_COMPRESSION_ENABLE=")] ==
            [f"MINIO_COMPRESSION_ENABLE={compression}"], "stock Silo compression setting differs from the probe")
    require(docker.inspect("network", network)["Internal"] and edge["NetworkID"] == network,
            "Silo network is not the private invocation network")
    host = edge["IPAddress"]
    require(host, "Silo has no bridge listener")

    wait_store(host, 9000)
    return identity, host, access, secret, info


def bootstrap(docker, container, host, instance, access, secret):
    bucket = "hvo-" + instance.replace("-", "")
    store = "local-silo:" + instance
    binding = hashlib.sha256(f"hvo.cameraagent.silo.binding/1\n{instance}\n{store}\n{bucket}".encode()).hexdigest()
    admin = S3(host, 9000, bucket, access, secret)
    admin.request("PUT")
    admin.request("VERSION", body=b'<VersioningConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Status>Enabled</Status></VersioningConfiguration>')
    policy = {"Version": "2012-10-17", "Statement": [
        {"Effect": "Allow", "Action": [f"s3:{action}" for action in
         ("GetBucketLocation", "GetBucketVersioning", "ListBucket", "ListBucketVersions")],
         "Resource": [f"arn:aws:s3:::{bucket}"]},
        {"Effect": "Allow", "Action": [f"s3:{action}" for action in
         ("GetObject", "GetObjectVersion", "PutObject", "DeleteObjectVersion")],
         "Resource": [f"arn:aws:s3:::{bucket}/*"]},
        {"Effect": "Deny", "Action": ["s3:PutObject", "s3:DeleteObject", "s3:DeleteObjectVersion"],
         "Resource": [f"arn:aws:s3:::{bucket}/meta/*"]},
    ]}
    script = """set -eu
export MC_CONFIG_DIR=/tmp/hvo-mcli
export MC_HOST_fixture="http://$(cat /run/hvo-silo/root-user):$(cat /run/hvo-silo/root-password)@localhost:9000"
cat >/tmp/hvo-policy <<'POLICY'
""" + encode(policy) + """
POLICY
mcli admin accesskey create fixture/ --policy /tmp/hvo-policy --name hvo-writer-g1 --json
"""
    writer = json.loads(docker.run("exec", "-i", container, "sh", "-s", data=script))
    key = writer["accessKey"]
    marker = {"format": "hvo.cameraagent.silo.instance/1", "instanceId": instance, "storeId": store,
              "bucket": bucket, "storageBindingId": binding, "stateContract": STATE}
    fence = {"format": "hvo.cameraagent.silo.fence/1", "instanceId": instance, "storageBindingId": binding,
             "writerGeneration": 1, "writerAccessKeyId": key}
    for name, value in (("meta/instance.v1.json", marker), ("meta/fence.json", fence)):
        content = encode(value).encode()
        _, version = admin.request("PUT", name, body=content)
        require(version and version != "null", "Silo did not version the marker or fence")
        require(admin.request("GET", name, version=version)[0] == content, "Silo marker readback differed")
    return S3(host, 9000, bucket, key, writer["secretKey"]), store, binding


def stop_process(child):
    if child.poll() is None:
        os.killpg(child.pid, signal.SIGTERM)
        try:
            child.wait(timeout=15)
        except subprocess.TimeoutExpired:
            os.killpg(child.pid, signal.SIGKILL)
            child.wait(timeout=5)


@contextlib.contextmanager
def smoke_agent(docker, root, publish, catalog, arch, instance, name, color):
    root.mkdir()
    config = configure_scene(root, color, 3)
    container, host, access, secret, silo = local_store(docker, root, arch, name)
    store, store_id, binding = bootstrap(docker, container, host, instance, access, secret)
    raw = root / "raw"
    credentials = root / "settings"
    credentials.mkdir()
    token = secrets.token_hex(32)
    pause = str(uuid.uuid4())
    port = free_port()
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(("HVO_", "CameraAgent__", "Catalog__", "ASPNETCORE_", "DOTNET_ENVIRONMENT"))}
    env.update(ASPNETCORE_URLS=f"http://localhost:{port}", HVO_KEY_PER_FILE_DIRECTORY=str(credentials))
    env["HVO_SETTINGS_FILE"] = str(root / "appsettings.local.json")
    settings = {
        "LifecycleControl__Token": token, "CameraAgent__FirstBootPause__Id": pause,
        "LocalIdentity__AdminEmail": "qualification@example.test",
        "LocalIdentity__AdminPassword": "Q1!" + secrets.token_hex(24),
        "LocalIdentity__DatabasePath": str(root / "identity.db"),
        "DeviceProvisioning__StateDirectory": str(root / "provisioning"),
        "CameraAgent__Observatory__LatitudeDegrees": "0", "CameraAgent__Observatory__LongitudeDegrees": "0",
        "CameraAgent__Observatory__TimeZoneId": "Etc/UTC",
        "CameraAgent__RawIngressRoot": str(raw), "CameraAgent__ConfigFilePath": str(config),
        "Catalog__Root": str(catalog), "Catalog__RequiredPackageKind": "Fixture",
        "Catalog__RequiredCatalogId": "hyg-v44-fixture",
        "CameraAgent__Silo__StateContract": STATE, "CameraAgent__Silo__Endpoint": f"http://{host}:9000",
        "CameraAgent__Silo__Bucket": store.bucket, "CameraAgent__Silo__StoreId": store_id,
        "CameraAgent__Silo__StorageBindingId": binding, "CameraAgent__Silo__WriterGeneration": "1",
        "CameraAgent__Silo__AccessKey": store.access, "CameraAgent__Silo__SecretKey": store.secret,
    }
    for key, value in settings.items():
        create_file(credentials / key, value)
    started = time.monotonic()
    with (root / "agent.log").open("x") as log:
        child = subprocess.Popen(["dotnet", str(publish / f"{APP}.dll"), "--contentRoot", str(publish)],
                                 cwd=root, env=env, stdout=log,
                                 stderr=log, stdin=subprocess.DEVNULL, start_new_session=True)
        try:
            agent = Agent(raw, port, token, store)
            first = retry(agent.ready, 60, "standalone CameraAgent never reached paused readiness", process=child)
            require(not agent.sample(), "standalone CameraAgent published before authorized resume")
            status, _ = startup_post(agent, LIFECYCLE + "/first-resume",
                                     {"firstBootId": pause, "expectedVersion": first["version"]})
            require(status == 200, f"CameraAgent refused first resume (HTTP {status})")
            yield agent, container, started, silo, digest(publish / f"{APP}.dll")
        finally:
            stop_process(child)


def allocated_bytes(directory):
    def walk_error(error):
        if not isinstance(error, FileNotFoundError):
            raise error

    bytes_allocated = 0
    for root, directories, files in os.walk(directory, followlinks=False, onerror=walk_error):
        for name in directories + files:
            with contextlib.suppress(FileNotFoundError):
                bytes_allocated += (Path(root) / name).stat(follow_symlinks=False).st_blocks * 512
    return bytes_allocated


def host_sample(raw):
    memory = {}
    for line in Path("/proc/meminfo").read_text().splitlines():
        key, value = line.split(":", 1)
        if key in ("MemTotal", "MemAvailable"):
            memory[key] = int(value.split()[0]) * 1024
    cpu = list(map(int, Path("/proc/stat").read_text().splitlines()[0].split()[1:9]))
    temperatures = []
    for sensor in Path("/sys/class/thermal").glob("thermal_zone*/temp"):
        try:
            temperatures.append(int(sensor.read_text().strip()) / 1000)
        except OSError:
            continue
    nvme = []
    for device in Path("/sys/block").glob("nvme*n*"):
        try:
            fields = list(map(int, (device / "stat").read_text().split()))
            nvme.append((fields[2] * 512, fields[6] * 512, fields[9]))
        except OSError:
            continue
    capacity = shutil.disk_usage(raw)
    raw_spool = read_sql(raw / "journal/raw-ingress.db",
                         "SELECT COUNT(*) AS captures, COALESCE(SUM(staged_bytes), 0) AS bytes FROM silo_raw_admissions")[0]
    return {"rawSpoolCaptures": raw_spool["captures"], "rawSpoolLogicalBytes": raw_spool["bytes"],
            "memoryAvailableBytes": memory["MemAvailable"], "memoryTotalBytes": memory["MemTotal"],
            "cpuTotalTicks": sum(cpu), "cpuIdleTicks": cpu[3] + cpu[4],
            "maximumThermalC": max(temperatures, default=None),
            "nvmeReadBytes": sum(row[0] for row in nvme) if nvme else None,
            "nvmeWriteBytes": sum(row[1] for row in nvme) if nvme else None,
            "nvmeIoMilliseconds": sum(row[2] for row in nvme) if nvme else None,
            "filesystemFreeBytes": capacity.free, "filesystemTotalBytes": capacity.total,
            "cachePhysicalBytes": allocated_bytes(raw / ".silo/restore-cache"),
            "metadataSpoolPhysicalBytes": allocated_bytes(raw / ".silo/spool"),
            "payloadSpoolPhysicalBytes": allocated_bytes(raw / ".silo/payloads-v1")}


class ResourceSamples:
    def __init__(self, agent, evidence):
        self.agent = agent
        self.evidence = evidence
        self.rows = []
        self.last = float("-inf")
        self.cpu = []
        self.nvme_read = []
        self.nvme_write = []

    def sample(self, window, *, force=False):
        now = time.monotonic()
        if not force and now - self.last < 30:
            return
        row = host_sample(self.agent.raw)
        if self.rows and now > self.last:
            prior = self.rows[-1]
            ticks = row["cpuTotalTicks"] - prior["cpuTotalTicks"]
            if ticks > 0:
                self.cpu.append(100 * (1 - (row["cpuIdleTicks"] - prior["cpuIdleTicks"]) / ticks))
            for key, rates in (("nvmeReadBytes", self.nvme_read), ("nvmeWriteBytes", self.nvme_write)):
                if row[key] is not None and prior[key] is not None and row[key] >= prior[key]:
                    rates.append((row[key] - prior[key]) / (now - self.last))
        self.rows.append(row)
        self.last = now
        self.evidence.write({"kind": "resources", "window": window, **row})

    def metrics(self):
        return {
            "peakObservedCacheBytes": max(row["cachePhysicalBytes"] for row in self.rows),
            "peakObservedMetadataSpoolBytes": max(row["metadataSpoolPhysicalBytes"] for row in self.rows),
            "peakObservedPayloadSpoolBytes": max(row["payloadSpoolPhysicalBytes"] for row in self.rows),
            "peakObservedRawSpoolBytes": max(row["rawSpoolLogicalBytes"] for row in self.rows),
            "spoolBacklogP99": percentile([row["rawSpoolCaptures"] for row in self.rows], .99),
            "peakObservedCpuBusyPercent": round(max(self.cpu), 3) if self.cpu else None,
            "peakObservedThermalC": max((row["maximumThermalC"] for row in self.rows
                                         if row["maximumThermalC"] is not None), default=None),
            "peakObservedNvmeReadBytesPerSecond": round(max(self.nvme_read)) if self.nvme_read else None,
            "peakObservedNvmeWriteBytesPerSecond": round(max(self.nvme_write)) if self.nvme_write else None,
            "minimumObservedMemoryAvailableBytes": min(row["memoryAvailableBytes"] for row in self.rows),
            "minimumObservedFilesystemFreeBytes": min(row["filesystemFreeBytes"] for row in self.rows),
        }


def restore_selection(agent, selection, *, after_page=None, sample=None, allow_reuse=False,
                      page_size=16, max_seconds=10800, local_only=False):
    start = time.monotonic()
    cursor = None
    seen_pages = set()
    seen_publications = set()
    fetched = reused = remote = verified_objects = 0
    page_count = 0
    route = LIFECYCLE + "/silo/restore"
    while True:
        require(time.monotonic() - start < max_seconds, "restore deadline elapsed")
        request = {"selection": selection, "cursor": cursor, "pageSize": page_size}
        status, content = startup_post(agent, route + "/plan", request)
        require(status == 200, f"restore plan failed (HTTP {status})")
        plan = json.loads(content)
        page = encode(plan["page"])
        require(page not in seen_pages, "restore cursor did not advance")
        seen_pages.add(page)
        identities = {(item["groupId"], item["revisionId"]) for item in plan["publications"]}
        require(len(identities) == len(plan["publications"]) and not (seen_publications & identities),
                "restore pagination repeated a publication")
        seen_publications.update(identities)
        request["cursor"] = plan["page"]
        batch = {"request": request, "selectionSha256": plan["selectionSha256"],
                 "availabilitySha256": plan["availabilitySha256"]}
        status, content = agent.api(route + "/batch", method="POST", payload=batch, bounded=180)
        require(status == 200, f"restore batch failed (HTTP {status})")
        result = json.loads(content)
        require(result["state"] == "complete" and not result["availabilityChanged"] and result["next"] == plan["next"],
                "restore batch did not complete with its planned availability and cursor")
        require(len(result["objects"]) == len(plan["objects"]), "restore batch returned a different object count")
        for item, planned in zip(result["objects"], plan["objects"]):
            require(all(item[field] == planned[field] for field in ("inputs", "bytes", "version")),
                    "restore batch returned a different exact object than planned")
            if planned["state"] != "transfer-ready":
                continue
            require(item["state"] == "verified" and item["version"] and
                    type(item["bytes"]) is int and item["bytes"] >= 0,
                    "restore batch did not verify a planned exact object")
            tier = item["version"]["tier"]
            require(not local_only or tier == "local", "degraded playback used a non-local copy")
            # A cache hit revalidates the exact version and hashes the bytes again in CameraAgent.
            verified_objects += 1
            if item.get("reused", False):
                reused += item["bytes"]
            else:
                fetched += item["bytes"]
                if tier == "archive":
                    remote += item["bytes"]
        page_count += 1
        if sample is not None:
            sample(force=page_count == 1)
        if not result["next"]:
            break
        if page_count == 1 and after_page is not None:
            after_page()
            status, content = startup_post(agent, route + "/plan", request)
            require(status == 200 and json.loads(content)["selectionSha256"] == plan["selectionSha256"],
                    "restore selection changed after restart")
        cursor = result["next"]
    require(seen_publications and (fetched or (allow_reuse and reused)), "restore selection did not verify any new bytes")
    elapsed = time.monotonic() - start
    return {"pages": page_count, "publications": len(seen_publications), "verifiedObjects": verified_objects,
            "verifiedBytes": fetched + reused, "newlyFetchedBytes": fetched, "cacheReusedBytes": reused,
            "remoteVerifiedBytes": remote, "seconds": round(elapsed, 3), "mbps": round(fetched * 8e-6 / elapsed, 3)}


def capture_metrics(agent, cadence, start_ms, end_ms, *, include_edges=False):
    rows = read_sql(agent.admissions, """
        SELECT exposure_started_unix_ms AS started, committed_unix_ms AS committed
        FROM raw_captures WHERE state = 'committed' AND exposure_started_unix_ms >= ?
          AND committed_unix_ms < ? ORDER BY exposure_started_unix_ms
        """, (start_ms, end_ms))
    elapsed = max(0, (rows[-1]["started"] - rows[0]["started"]) / 1000) if rows else 0
    latencies = [(row["committed"] - row["started"]) / 1000 for row in rows]
    delays = read_sql(agent.publisher, """
        SELECT (updated_unix_ms - staged_unix_ms) / 1000.0 AS seconds FROM staged_groups
        WHERE state = 'visible' AND updated_unix_ms >= ? AND updated_unix_ms < ?
        """, (start_ms, end_ms))
    gaps = [(right["started"] - left["started"]) / 1000 for left, right in zip(rows, rows[1:])]
    misses = sum(max(0, round(gap / cadence) - 1) for gap in gaps)
    if include_edges:
        prior = read_sql(agent.admissions, """
            SELECT MAX(exposure_started_unix_ms) AS started, MAX(committed_unix_ms) AS committed FROM raw_captures
            WHERE state = 'committed' AND exposure_started_unix_ms < ?
              AND committed_unix_ms < ?
            """, (start_ms, end_ms))[0]
        cadence_ms = cadence * 1000
        if rows:
            leading = prior["started"] if prior["started"] is not None else start_ms
            leading = max(start_ms - cadence_ms, leading)
            misses += max(0, round((rows[0]["started"] - leading) / cadence_ms) - 1)
        committed = max((row["committed"] for row in rows), default=prior["committed"])
        anchor = max(start_ms - cadence_ms, committed if committed is not None else start_ms)
        # Give the next exposure a full commit interval plus the usual timing jitter.
        misses += max(0, round((end_ms - anchor) / cadence_ms) - 1)
    return {"captureAdmissionP95Seconds": percentile(latencies, .95),
            "captureAdmissionP99Seconds": percentile(latencies, .99),
            "publicationP95Seconds": percentile([row["seconds"] for row in delays], .95),
            "publicationP99Seconds": percentile([row["seconds"] for row in delays], .99),
            "cadenceObservedP95Seconds": percentile(gaps, .95),
            "admissionMisses": misses, "publicationsObserved": len(delays),
            "admissionsObserved": len(rows), "capturesPerHour": round((len(rows) - 1) * 3600 / elapsed, 3) if elapsed else None}


def measure_capture_window(agent, cadence, resources, name, action):
    resources.sample(name, force=True)
    start = unix_ms()
    result = action()
    end = unix_ms()
    resources.sample(name, force=True)
    return result, capture_metrics(agent, cadence, start, end, include_edges=True)


def local_restores(agent, cadence, count, first, resources, evidence, after_page, *, smoke):
    def sample(*, force):
        resources.sample("local-restore", force=force)

    def restore_single():
        selection = {"captureId": str(uuid.UUID(first["groupId"])), "roles": ["raw"]}
        restored = restore_selection(agent, selection, sample=sample)
        evidence.write({"kind": "restore", "check": "capture-id", **restored})
        if smoke:
            # A tiny smoke object restores faster than one exposure. Keep issuing restores
            # across multiple capture intervals so the window actually measures contention.
            deadline = time.monotonic() + 3 * cadence
            while time.monotonic() < deadline:
                restore_selection(agent, selection, allow_reuse=True)
                resources.sample("local-restore")
                time.sleep(0.2)
        return {}

    if count <= 10:
        return measure_capture_window(agent, cadence, resources, "local-restore", restore_single)
    latest = read_sql(agent.admissions, """
        SELECT MAX(exposure_started_unix_ms) AS ended FROM raw_captures WHERE state = 'committed'
        """)[0]["ended"]
    upper = dt.datetime.fromtimestamp((latest + 1) / 1000, dt.timezone.utc)
    selections = {window: {"fromUtc": (upper - dt.timedelta(hours=hours)).isoformat(), "toUtc": upper.isoformat()}
                  for window, hours in WINDOWS}

    window_metrics = {}

    def restore_windows():
        rates = {}
        for window, selection in selections.items():
            start_ms = unix_ms()
            restored = restore_selection(agent, selection, sample=sample, allow_reuse=True)
            window_metrics[window] = capture_metrics(agent, cadence, start_ms, unix_ms(), include_edges=True)
            evidence.write({"kind": "restore", "window": window, **restored, "capture": window_metrics[window]})
            rates[f"localRestore{window.title()}Mbps"] = restored["mbps"]
        return rates

    rates, capture_window = measure_capture_window(agent, cadence, resources, "local-restore", restore_windows)
    capture_window["byWindow"] = window_metrics
    if after_page is not None:
        # Prove cursor resumption on the same hour selection after closing the active-writer window.
        resumed = restore_selection(agent, selections["hour"], after_page=after_page, allow_reuse=True,
                                    sample=lambda **options: resources.sample("local-restore-restart", **options))
        require(resumed["pages"] > 1, "restore cursor drill did not cross a page boundary")
        capture_window["cursorDrillPages"] = resumed["pages"]
        evidence.write({"kind": "restore", "check": "resumable-cursor", "window": "hour", **resumed})
    return rates, capture_window


def measure_trial(agent, docker, container, started, evidence, count, cadence, resources,
                  *, after_page=None, after_history=None, smoke=False):
    metrics, scenarios = {}, {}
    metrics["startupSeconds"] = round(time.monotonic() - started, 3)
    samples = []
    cursor = (0, 0, -1)
    nominal_seconds = count * cadence
    deadline = min(docker.command.deadline, time.monotonic() + max(90, nominal_seconds * 1.1 + 60))
    while len(samples) < count:
        require(time.monotonic() < deadline, "capture campaign did not reach its publication target")
        for row in agent.sample(cursor):
            cursor = (row["generation"], row["sequence"], row["ordinal"])
            if row["revisionId"] != "raw-1":
                continue
            samples.append(row)
            if len(samples) == count:
                break
        resources.sample("capture")
        if len(samples) < count:
            time.sleep(min(cadence / 4, 2))
    first, last = samples[0], samples[-1]
    read_start = time.monotonic()
    total = sum(verify_publication(agent.s3, row) for row in (first, last))
    metrics["localRoleVerificationMbps"] = round(total * 8e-6 / (time.monotonic() - read_start), 3)
    metrics.update(capture_metrics(agent, cadence, 0, unix_ms()))
    captures = {row["groupId"] for row in samples}
    committed = read_sql(agent.admissions, """
        SELECT COUNT(DISTINCT capture_id) AS count FROM raw_captures
        WHERE state = 'committed' AND replace(capture_id, '-', '') IN (SELECT value FROM json_each(?))
        """, (encode(sorted(captures)),))[0]["count"]
    require(committed == len(captures) == count, "raw publications did not match distinct committed captures")
    metrics["committedCaptures"] = committed
    scenarios["clean-local"] = "pass"
    evidence.write({"kind": "check", "check": "clean-local", "result": "pass",
                    "rawPublications": len(samples), "sampledExactBytes": total})
    status, content = agent.api(LIFECYCLE + "/silo/archive")
    require(status == 200, "archive status unavailable")
    evidence.write({"kind": "check", "check": "archive-status", "state": json.loads(content)["state"]})
    if after_history:
        metrics.update(after_history(first))
    rates, window = local_restores(agent, cadence, count, first, resources, evidence, after_page, smoke=smoke)
    metrics.update(rates, restoreWindow=window, admissionsWhileRestoring=window["admissionsObserved"])
    evidence.write({"kind": "restore-concurrency", "source": "local", **window})
    scenarios["concurrent-restores"] = restore_concurrency(window)
    metrics["admissionMisses"] += window["admissionMisses"]
    if smoke:
        require(window["admissionsObserved"] and window["publicationsObserved"],
                "smoke restore window did not overlap capture and publication")
    metrics.update(silo_outage(agent, docker, container, last, evidence))
    scenarios["silo-failure"] = "pass"
    return metrics, scenarios, first


class SiloMemorySamples:
    def __init__(self, docker, path):
        self.docker = docker
        self.ledger = Ledger(path)
        self.stop = threading.Event()
        self.thread = threading.Thread(target=self.run, name="qualification-silo-memory")
        self.samples = 0
        self.peak = 0
        self.oom = {}
        self.docker_oom = set()
        self.error = None

    def start(self):
        self.since_ns = time.time_ns()
        self.ledger.write({"kind": "sampling-start", "utc": utc()})
        self.thread.start()

    def record_oom_events(self):
        until_ns = time.time_ns()
        if until_ns <= self.since_ns:
            return
        since = f"{self.since_ns // 10**9}.{self.since_ns % 10**9:09d}"
        until = f"{until_ns // 10**9}.{until_ns % 10**9:09d}"
        # Docker preserves the event if Silo exits and its cgroup disappears between samples.
        rows = self.docker.run("events", "--since", since, "--until", until, "--filter", "type=container",
                               "--filter", "event=oom", "--filter", f"container={self.docker.project}-silo",
                               "--format", "{{.Actor.ID}} {{.TimeNano}}", seconds=3)
        for row in rows.splitlines():
            identity, timestamp = row.split()
            require(HASH.fullmatch(identity) and timestamp.isascii() and timestamp.isdecimal(), "invalid Silo OOM event")
            event = (identity, int(timestamp))
            if event not in self.docker_oom:
                self.ledger.write({"kind": "docker-oom", "containerId": identity, "unixTimeNs": event[1]})
                self.docker_oom.add(event)
        self.since_ns = until_ns

    def run(self):
        try:
            while not self.stop.is_set():
                identity = self.docker.run("container", "ls", "--all", "--quiet", "--no-trunc",
                                           "--filter", f"name=^/{self.docker.project}-silo$", seconds=3).strip()
                if identity:
                    require(HASH.fullmatch(identity), "invalid installed Silo memory sample identity")
                    item = self.docker.inspect("container", identity, seconds=3)
                    require(self.docker.owns("container", item), "Silo memory sample does not belong to the campaign")
                    if sample := silo_cgroup_memory(item):
                        self.ledger.write({"kind": "sample", "utc": utc(), **sample})
                        self.samples += 1
                        self.peak = max(self.peak, sample["currentBytes"])
                        generation = identity, sample["cgroupInode"]
                        self.oom[generation] = max(self.oom.get(generation, 0), sample["events"]["oom"],
                                                   sample["events"]["oom_kill"], int(sample["containerOomKilled"]))
                    elif item["State"]["OOMKilled"]:
                        self.oom[(identity, None)] = 1
                self.record_oom_events()
                self.stop.wait(1)
            self.record_oom_events()
        except (OSError, ValueError, KeyError, QualificationError, subprocess.SubprocessError) as error:
            self.error = str(error) if isinstance(error, QualificationError) else type(error).__name__
            self.ledger.write({"kind": "sampling-error", "utc": utc(), "error": self.error})

    def close(self):
        self.stop.set()
        if self.thread.ident is not None:
            self.thread.join()
        self.ledger.close()

    def result(self):
        return {"samples": self.samples, "peakBytes": self.peak,
                "cgroupGenerationsWithOom": sum(count > 0 for count in self.oom.values()),
                "dockerOomEvents": len(self.docker_oom), "error": self.error}


def seed_bayer_archive(docker, app, agent, seeder, output, evidence):
    require(docker.owns("container", docker.inspect("container", app)), "Bayer seeder requires the owned disposable writer")
    seed_log = output / "synthetic-bayer-seed.jsonl"
    docker.run("container", "stop", app, seconds=60)
    try:
        with seed_log.open("x") as log:
            docker.command.run(["dotnet", str(seeder), str(agent.raw), agent.s3.host, str(BAYER_SEED_INTERVAL_SECONDS)],
                               seconds=BAYER_SEED_TIMEOUT_SECONDS, log=log)
    finally:
        docker.run("container", "start", app, seconds=60)
    retry(agent.ready, 120, "CameraAgent did not recover after exclusive historical fixture population")
    generated = [json.loads(row) for row in seed_log.read_text().splitlines()]
    require(len(generated) == BAYER_SEED_CAPTURES and len({row["capture"] for row in generated}) == BAYER_SEED_CAPTURES and
            all(row["size"] == BAYER_SEED_PAYLOAD_BYTES for row in generated),
            "Bayer fixture did not commit every declared seed capture")
    gaps = [right["writeStartedMs"] - left["writeStartedMs"] for left, right in zip(generated, generated[1:])]
    require(min(gaps) >= BAYER_SEED_INTERVAL_SECONDS * 1000, "synthetic Bayer writes exceeded their paced rate")
    last = {"groupId": generated[-1]["capture"], "revisionId": "raw-1"}
    retry(lambda: Archive.receipt(agent, last), 600, "archive did not verify the last synthetic Bayer capture")
    retry(lambda: Archive.status(agent)["backlogCount"] == 0, 120, "synthetic Bayer archive history did not settle")
    evidence.write({"kind": "generated-history", "captures": len(generated), "pixelFormat": "BayerRggb16",
                    "width": 4096, "height": 4096, "source": "durable raw ingress and publisher",
                    "bytes": len(generated) * BAYER_SEED_PAYLOAD_BYTES, "fixtureCadenceSeconds": CADENCE,
                    "minimumObservedWriteIntervalMs": min(gaps), "seederSha256": digest(seeder)})


def silo_outage(agent, docker, container, witness, evidence):
    require(docker.owns("container", docker.inspect("container", container)), "Silo ownership changed before outage")
    boundary, cursor = last_committed_admission(agent), raw_publication_cursor(agent)
    fault_started = time.monotonic()
    stop_started_ms = unix_ms()
    docker.run("container", "kill", "--signal", "KILL", container)
    state = docker.inspect("container", container)["State"]
    require(not state["Running"], "Silo did not stop")
    spooled = spooled_admission(agent, boundary, "Silo outage", stop_started_ms)
    docker.run("container", "start", container)
    recovery_deadline = time.monotonic() + 45
    wait_store(agent.s3.host, agent.s3.port, deadline=recovery_deadline, s3=agent.s3)
    elapsed = round(time.monotonic() - fault_started, 3)
    verify_publication(agent.s3, witness, recovery_deadline=recovery_deadline)
    gap = verify_capture_continuity(agent, boundary, cursor, "Silo outage", admitted=spooled)
    evidence.write({"kind": "check", "check": "silo-failure", "result": "pass",
                    "outageSeconds": elapsed, "captureGapSeconds": gap,
                    "boundaryAdmissionRowId": boundary["cursor"], "boundaryRawPublicationPosition": cursor})
    return {"siloProcessOutageSeconds": elapsed, "siloOutageCaptureGapSeconds": gap}


def compare_compression(docker, root, arch, invocation, agent, group, evidence, metrics):
    largest = max(group["objects"][1:], key=lambda obj: obj["length"])
    require(0 < largest["length"] <= 2**26, "sample exceeds the bounded compression corpus")
    raw, version = agent.s3.request("GET", largest["key"], version=largest["versionId"], limit=largest["length"])
    require(version == largest["versionId"] and hashlib.sha256(raw).hexdigest() == largest["sha256"],
            "compression fixture did not read the captured raw bytes")
    comparison = {}
    for mode in ("off", "on"):
        directory = root / ("compression-" + mode)
        container, host, access, secret, _ = local_store(
            docker, directory, arch, "hvo-qual-" + invocation + "-compression-" + mode, compression=mode)
        store = S3(host, 9000, "compression-probe", access, secret)
        store.request("PUT")
        store.request("VERSION", body=b'<VersioningConfiguration xmlns="http://s3.amazonaws.com/doc/2006-03-01/"><Status>Enabled</Status></VersioningConfiguration>')
        before = allocated_bytes(directory / "silo")
        started = time.monotonic()
        for index in range(4):
            key = f"sample-{index}.bin"
            _, version = store.request("PUT", key, body=raw, content_type="application/octet-stream")
            require(version and version != "null", "compression probe PUT was not versioned")
            store.verify({"bucket": store.bucket, "key": key, "versionId": version,
                          "length": len(raw), "sha256": largest["sha256"]})
        elapsed = time.monotonic() - started
        comparison[mode] = {"counts": 4, "sampleSha256": largest["sha256"], "logicalBytes": len(raw) * 4,
                            "physicalBytes": allocated_bytes(directory / "silo") - before,
                            "putAndExactGetMbps": round(len(raw) * 4 * 8e-6 / elapsed, 3)}
        evidence.write({"kind": "compression", "stockCompression": mode, **comparison[mode]})
        require(docker.owns("container", docker.inspect("container", container)), "comparison store ownership changed")
        docker.run("container", "stop", container)
    metrics["stockCompression"] = comparison


def full_fixture(path, scale, *, labels=None):
    """Record the reference UTC schedule. CameraAgent uses its installed configuration for capture."""
    hasher = hashlib.sha256()
    with path.open("x", encoding="utf-8") as output:
        for count, row in enumerate(fixture(scale), 1):
            line = encode({**row, **labels} if labels else row) + "\n"
            output.write(line)
            hasher.update(line.encode())
    return {"role": "reference-schedule", "rows": count, "cadenceSeconds": 20, "sha256": hasher.hexdigest()}


def check_pre_beta_manifest(manifest, destination, sums):
    require(isinstance(manifest, dict), "expected a schema-1 development prerelease manifest")
    version, commit = manifest.get("version"), manifest.get("commit")
    require(type(manifest.get("schemaVersion")) is int and manifest["schemaVersion"] == 1 and
            isinstance(version, str) and len(version) <= 128 and PRE_BETA_VERSION.fullmatch(version) and
            manifest.get("tag") == f"v{version}" and manifest.get("prerelease") is True and
            manifest.get("repository") == f"https://github.com/{PROJECT}" and
            isinstance(commit, str) and re.fullmatch("[0-9a-f]{40}", commit),
            "expected a schema-1 development prerelease manifest with the pinned source commit and repository")
    images = manifest.get("images")
    require(isinstance(images, dict) and all(isinstance(images.get(name), dict) for name in ("cameraAgent", "silo")),
            "release manifest must identify the CameraAgent and Silo images")
    # The installer checks the complete schema and OCI archive before it loads the image.
    assets = manifest.get("assets")
    require(isinstance(assets, list), "release manifest must list its assets")
    expected = sums.keys() - {"release.json"}
    seen = set()
    for asset in assets:
        name = asset.get("name") if isinstance(asset, dict) else None
        require(isinstance(name, str) and name in expected and name not in seen and
                asset.get("sha256") == sums[name] and type(asset.get("size")) is int and
                asset["size"] == (destination / name).stat().st_size and asset["size"] > 0,
                "release manifest asset inventory differs from SHA256SUMS or the staged files")
        seen.add(name)
    require(seen == expected, "release manifest asset inventory differs from SHA256SUMS")


def copy_pre_beta_asset(source, destination):
    # Bind the regular-file check to the opened file even if the staging directory changes.
    with os.fdopen(os.open(source, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as asset:
        require(stat.S_ISREG(os.fstat(asset.fileno()).st_mode), "release asset must be a regular file")
        with destination.open("xb") as copy:
            shutil.copyfileobj(asset, copy)


def verified_release(path, runner, arch, work, *, pre_beta_unattested=False, release_tag=BASELINE_TAG):
    dev = is_commit(release_tag)
    if not pre_beta_unattested:
        release_selector_fields(release_tag)
    require(not (dev and pre_beta_unattested), "choose either a pinned commit or --pre-beta-unattested")
    local_assets = pre_beta_unattested or dev
    source = canonical(path)
    require(source.is_dir() and not work.is_relative_to(source), "release files must be staged outside the disposable root")
    if local_assets:
        require(not source.is_relative_to(work), "release files must be staged outside the disposable root")
    copy_asset = copy_pre_beta_asset if local_assets else shutil.copyfile
    destination = work / "release"
    destination.mkdir()
    sums = {}
    checksum_file = source / "SHA256SUMS"
    require(checksum_file.is_file() and not checksum_file.is_symlink(), "SHA256SUMS must be a regular file")
    copy_asset(checksum_file, destination / checksum_file.name)
    checksum_body = (destination / checksum_file.name).read_text()
    require(checksum_body.endswith("\n"), "SHA256SUMS must end in a newline")
    for line in checksum_body.splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})  ([A-Za-z0-9][A-Za-z0-9._-]{0,200})", line)
        require(match is not None and match[2] not in sums and match[2] != "SHA256SUMS", "invalid release checksum list")
        sums[match[2]] = match[1]
    require("release.json" in sums and set(sums) | {"SHA256SUMS"} == {entry.name for entry in source.iterdir()},
            "stage exactly the files listed by SHA256SUMS and SHA256SUMS itself")
    for name in sums:
        asset = source / name
        require(asset.is_file() and not asset.is_symlink(), "release asset must be a regular file")
        copy_asset(asset, destination / name)
        require(digest(destination / name) == sums[name], "release SHA-256 mismatch")
    checksum_digest = digest(destination / "SHA256SUMS")
    if dev:
        try:
            manifest = read_json_object((destination / "release.json").read_bytes(), "release.json")
            check_commit_manifest(manifest, release_tag)
            check_asset_checksums(sums, checksum_digest, "development assets")
        except ValueError as error:
            raise QualificationError(str(error)) from error
    else:
        manifest = json.loads((destination / "release.json").read_text())
    if local_assets:
        check_pre_beta_manifest(manifest, destination, sums)
    else:
        require(manifest["version"] == release_tag[1:] and manifest["tag"] == release_tag and manifest["prerelease"] is True and
                manifest["repository"] == f"https://github.com/{PROJECT}" and
                re.fullmatch("[0-9a-f]{40}", manifest["commit"]), f"expected the exact {release_tag} prerelease manifest")
    commit = manifest["commit"]
    image = manifest["images"]["cameraAgent"]
    image_hash = image.get("digest")
    repository = f"ghcr.io/{PROJECT.lower().split('/')[0]}/skymonitor-cameraagent"
    require(image.get("repository") == repository and isinstance(image_hash, str) and
            image_hash.startswith("sha256:") and HASH.fullmatch(image_hash[7:]) and
            manifest["images"]["silo"].get("digest") == PIN, "release image digests do not match the qualification contract")
    if local_assets:
        version = manifest["version"]
        require(image.get("tag") == version and image.get("reference") == f"{repository}:{version}@{image_hash}",
                "development CameraAgent image tag or pinned reference differs from the release manifest")
    else:
        source_ref = f"refs/tags/{release_tag}"
        attest = ["--repo", PROJECT, "--cert-identity", f"https://github.com/{PROJECT}/.github/workflows/release.yml@{source_ref}",
                  "--source-ref", source_ref, "--source-digest", commit, "--deny-self-hosted-runners"]
        for name in sorted([*sums, "SHA256SUMS"]):
            runner.run(["gh", "attestation", "verify", str(destination / name), *attest], seconds=180)
        runner.run(["gh", "attestation", "verify", f"oci://{repository}@{image_hash}", "--bundle-from-oci", *attest],
                   seconds=180)
    rid = "linux-x64" if arch == "amd64" else "linux-arm64"
    install = destination / f"hvo-sky-install-{rid}"
    install.chmod(0o500)
    catalogs = [name for name in sums if name.endswith(".bundle.tar.gz") and not name.startswith("openngc-")]
    require(len(catalogs) == 1, "release requires exactly one star catalog")
    catalog_root = work
    if local_assets:
        # Keep catalog paths disjoint from the verified installer, manifest and run state.
        catalog_root = work / "catalog"
        catalog_root.mkdir()
    with tarfile.open(destination / catalogs[0], "r:gz") as bundle:
        members = bundle.getmembers()
        dirs = {Path(member.name).parts[0] for member in members if Path(member.name).parts}
        require(len(dirs) == 1 and all(
            (member.isdir() or member.isfile()) and all(SAFE_FILE.fullmatch(part) for part in Path(member.name).parts)
            and len(Path(member.name).parts) in (1, 2)
            for member in members), "unsafe star catalog archive")
        if local_assets:
            paths = [Path(member.name) for member in members]
            require(len(paths) == len(set(paths)) and all(
                member.isdir() == (len(path.parts) == 1) for member, path in zip(members, paths)) and
                any(member.isfile() for member in members), "unsafe star catalog archive")
        bundle.extractall(catalog_root, filter="data")
    identity = {
        "commit": commit, "version": manifest["version"], "imageIndexDigest": image_hash,
        "assetsSha256": dict(sorted(sums.items())),
        "checksumsSha256": checksum_digest, "githubProvenance": "verified",
    }
    if pre_beta_unattested:
        identity.update(PRE_BETA_LABELS)
    elif dev:
        identity.update(sourceCommit=commit, stockSiloIndexDigest=PIN, githubProvenance=DEV_PROVENANCE)
    return install, destination, catalog_root / dirs.pop(), identity


def reverify_local_release(args, runner, arch, root, source):
    release = canonical(args.release_dir)
    require(not release.is_relative_to(root), "release files must be staged outside the disposable root")
    with tempfile.TemporaryDirectory(prefix=".verify-release-", dir=root) as work:
        _, _, _, identity = verified_release(release, runner, arch, Path(work),
                                             pre_beta_unattested=args.pre_beta_unattested, release_tag=args.release_tag)
    require(all(source.get(key) == value for key, value in identity.items()),
            "verification requires the same pinned development artifacts as arm")


def installer(runner, docker, path, args, log, *, read=False):
    env = {k: v for k, v in docker.env.items() if not k.startswith(("HVO_INSTALLER_", "HVO_PRODUCT_"))}
    env["HVO_INSTALLER_ALLOW_TEST_ROOT"] = "1"
    with log.open("a") as output:
        result = runner.run([str(path), "cameraagent", *args], env=env, seconds=900, log=None if read else output)
    return json.loads(result) if read else None


def installed_agent(root, docker, arch, state, *, start=False):
    require(set(state) == {"instance", "port", "source", "invocation", "bootId", "appImageId"} and
            str(uuid.UUID(state["instance"])) == state["instance"], "invalid campaign state")
    owned, foreign = docker.inventory(check_mounts=True)
    require(not foreign, "a foreign resource occupies the installed instance identity")
    containers = dict()
    for kind, identity in owned:
        if kind == "container":
            item = docker.inspect(kind, identity)
            if item["Name"] in ("/" + docker.project, "/" + docker.project + "-silo"):
                containers[item["Name"].removeprefix("/" + docker.project)] = item
    require(set(containers) == {"", "-silo"}, "CameraAgent and Silo containers must both belong to the run")
    app, silo = containers[""], containers["-silo"]
    require(not state["appImageId"] or app["Image"] == state["appImageId"], "running CameraAgent image has changed")
    instance = root / "p" / "cameraagents" / state["instance"]
    data_mounts = [mount for mount in silo["Mounts"] if mount["Destination"] == "/data"]
    require(len(data_mounts) == 1 and Path(data_mounts[0]["Source"]).resolve() == instance / "silo",
            "Silo data root is outside the expected installed instance")
    if start:
        for item in (silo, app):
            if not item["State"]["Running"]:
                docker.run("container", "start", item["Id"])
        silo = docker.inspect("container", silo["Id"])
    info, edge = check_silo(silo, arch)
    require(edge["IPAddress"] and docker.inspect("network", edge["NetworkID"])["Internal"],
            "installed Silo has no private listener")
    key_dir = instance / "config/secrets"

    def key(name):
        path = canonical(key_dir / name)
        return private(path, directory=False).read_text().strip()

    s3 = S3(edge["IPAddress"], 9000, key("CameraAgent__Silo__Bucket"),
            key("CameraAgent__Silo__AccessKey"), key("CameraAgent__Silo__SecretKey"))
    return Agent(instance / "state/raw", state["port"], key("LifecycleControl__Token"), s3), silo["Id"], info, app["Image"]


def installed_application(docker):
    ids, _ = docker.inventory()
    apps = [identity for kind, identity in ids if kind == "container" and
            docker.inspect(kind, identity)["Name"] == "/" + docker.project]
    require(len(apps) == 1, "the installed CameraAgent is absent")
    return apps[0]


def campaign_installation(release, install, source, docker, app, container, silo, arch):
    manifest = json.loads((release / "release.json").read_text())
    platform = "linux/" + arch
    stock = manifest["images"]["silo"]
    native_silo = [row for row in stock["platforms"] if row["platform"] == platform]
    require(stock["repository"] == "docker.io/pgsty/silo" and stock["digest"] == silo["indexDigest"] == PIN and
            len(native_silo) == 1 and all(native_silo[0][key] == silo[key] for key in ("manifestDigest", "configDigest"))
            and silo["osync"] == "on", "installed Silo differs from its exact release platform or sync setting")
    require(docker.inspect("container", container)["HostConfig"]["ReadonlyRootfs"] is True,
            "installed Silo root filesystem is not read-only")

    camera = manifest["images"]["cameraAgent"]
    native = [row for row in camera["offlineArchives"] if row["platform"] == platform]
    require(len(native) == 1 and native[0]["sha256"] == source["assetsSha256"].get(native[0]["name"]) and
            isinstance(manifest["stateContracts"]["cameraAgent"], dict), "missing native CameraAgent release inventory")
    child, config = native[0]["manifestDigest"], native[0]["configDigest"]
    require(all(re.fullmatch("sha256:[0-9a-f]{64}", value) for value in (child, config)),
            "invalid native CameraAgent digest")
    running = docker.inspect("container", app)
    image_id = running["Image"]
    descriptor = running.get("ImageManifestDescriptor")
    if descriptor:
        require(descriptor["digest"] == child and descriptor["platform"]["architecture"] == arch and
                descriptor["platform"]["os"] == "linux" and image_id in (camera["digest"], child, config),
                "running CameraAgent differs from its pinned release child"
                if source.get("qualificationMode") else "running CameraAgent differs from its attested release child")
    else:
        require(image_id in (child, config), "running CameraAgent has no matching native release identity")
    label = docker.run("image", "inspect", "--format",
                       '{{index .Config.Labels "io.hvo.skymonitor.state-contract"}}', image_id).strip()
    require(label == STATE, "installed CameraAgent image has a different state contract")
    return {"installerSha256": source["assetsSha256"][install.name], "stateContract": label,
            "cameraAgentManifestDigest": child, "cameraAgentConfigDigest": config, "cameraAgentImageId": image_id,
            "silo": silo, "siloReadOnlyRoot": True, "filesystem": "ext4"}


def installed_camera_setting(instance_root, expected_path):
    setting = private(canonical(instance_root / "config/secrets/CameraAgent__ConfigFilePath"), directory=False)
    require(setting.read_text().strip() == expected_path, "unexpected installed camera configuration path")
    return setting


def write_camera_path(setting, path):
    temporary = setting.with_suffix(".qualification")
    create_file(temporary, path)
    temporary.replace(setting)
    sync_directory(setting.parent)


def installed_camera_fixture(config_path, instance_root, docker, app, *, prepare_capture=False, profiling=None):
    path = canonical(config_path)
    require(path.is_file(), "camera fixture must be a regular JSON file")
    config = json.loads(path.read_text() if profiling is None else profiling.camera_bytes)
    require(config["module"]["type"] == "VirtualSky" and
            config["centeredExposure"]["executionVersion"] == "cameraagent-centered-exposure-v1",
            "release campaign requires a centered VirtualSky site fixture")
    profiles = config["schedule"]["setpointProfiles"]
    require(
        profiles and all(
            isinstance(profile, dict)
            and _parse_timespan_ticks(
                profile.get("captureInterval"), "fixture schedule.setpointProfiles.captureInterval"
            ) == 20 * 10_000_000
            and _get_enum_default(
                profile,
                "cadenceMode",
                CAPTURE_CADENCE_MODES["minimumstartinterval"],
                CAPTURE_CADENCE_MODES,
                "fixture schedule.setpointProfiles.cadenceMode",
            ) == CAPTURE_CADENCE_MODES["minimumstartinterval"]
            for profile in profiles
        ),
        "release campaign requires a 20-second MinimumStartInterval cadence for every scheduled profile",
    )
    pixel = config["rig"]["sensor"]["pixelFormat"]
    require(pixel in CAMERA_PIXEL_FORMATS, "release fixture must use mono or Bayer input")
    if prepare_capture:
        configure_qualification_exposure(config)
    private(canonical(instance_root / "config/camera-module.json"), directory=False)
    setting = installed_camera_setting(instance_root, INSTALLER_CAMERA_PATH)
    require(docker.owns("container", docker.inspect("container", app)), "CameraAgent ownership changed before configure")
    if profiling is not None:
        profiling.verify()
    docker.run("container", "stop", app, seconds=60)
    if profiling is not None:
        profiling.verify()
    destination = instance_root / FIXTURE_CAMERA_FILE
    content = encode(config)
    if os.path.lexists(destination):
        require(private(canonical(destination), directory=False).read_text() == content,
                "restored camera fixture differs from the verified source")
    else:
        create_file(destination, content)
    write_camera_path(setting, FIXTURE_CAMERA_PATH)
    return {"cameraFixtureSha256": digest(destination), "cameraPixelFormat": pixel}


class Archive:
    def __init__(self, path, root):
        profile = json.loads(private(canonical(path), directory=False).read_text())
        require(set(profile) == {"endpoint", "bucket", "caFile", "credentialFile", "storeId", "control"},
                "archive profile requires endpoint, bucket, CA, reader credential, store ID and control directory")
        endpoint = urlsplit(profile["endpoint"])
        require(endpoint.scheme == "https" and endpoint.hostname and not endpoint.username and not endpoint.password
                and not endpoint.path and not endpoint.query and not endpoint.fragment,
                "disposable archive endpoint must be a bare HTTPS origin")
        require(re.fullmatch(r"silo-archive-[0-9a-f]{32}", profile["storeId"]) and
                re.fullmatch(r"hvo-[a-z0-9-]{3,48}", profile["bucket"]), "invalid disposable archive identity")
        self.control = private(canonical(profile["control"]))
        require(not self.control.is_relative_to(root) and not root.is_relative_to(self.control)
                and not any(self.control.iterdir()), "archive control directory must be empty and separate from the run")
        self.profile = profile
        self.ca = canonical(profile["caFile"])
        self.credential = private(canonical(profile["credentialFile"]), directory=False)
        self.reader = self.credential.read_text().splitlines()
        require(len(self.reader) == 2 and all(self.reader), "archive reader credential requires two nonempty lines")

    def flags(self):
        return ["--silo-archive-endpoint", self.profile["endpoint"], "--silo-archive-bucket", self.profile["bucket"],
                "--silo-archive-ca-file", str(self.ca), "--silo-archive-credential-file", str(self.credential)]

    def wait(self, control, limit=900):
        path = self.control / control
        return retry(lambda: path.is_file() and private(path, directory=False), limit,
                     f"archive coordination timed out at {control}")

    def configure(self, instance_root):
        folder = instance_root / "config/secrets"
        binding = private(canonical(folder / "CameraAgent__Silo__StorageBindingId"), directory=False).read_text().strip()
        bucket = private(canonical(folder / "CameraAgent__Silo__Bucket"), directory=False).read_text().strip()
        require(HASH.fullmatch(binding) and re.fullmatch(r"hvo-[0-9a-f]{32}", bucket), "invalid installed binding")
        create_file(self.control / "source.json", encode({"bucket": bucket, "binding": binding,
                    "archiveStoreId": self.profile["storeId"]}) + "\n")
        self.wait("replication-ready")
        settings = {"StoreId": self.profile["storeId"], "Bucket": self.profile["bucket"], "SourceBindingId": binding,
                    "Endpoint": self.profile["endpoint"], "AuthorityPem": self.ca.read_text(),
                    "AccessKey": self.reader[0], "SecretKey": self.reader[1], "ReplicationEnabled": "true"}
        for key, value in settings.items():
            create_file(folder / f"CameraAgent__SiloArchive__{key}", value)

    @staticmethod
    def status(agent, *, deadline=None):
        status, content = agent.api(LIFECYCLE + "/silo/archive", deadline=deadline)
        require(status == 200, f"archive status API returned HTTP {status}")
        return json.loads(content)

    @staticmethod
    def receipt(agent, row, *, deadline=None):
        query = urlencode({"groupId": row["groupId"], "revisionId": row["revisionId"]})
        status, content = agent.api(LIFECYCLE + "/silo/archive/publication?" + query, deadline=deadline)
        if status in (404, 503):
            return None
        require(status == 200, "archive receipt lookup was refused")
        result = json.loads(content)
        return result.get("receipt") if result["state"] == "reachable" else None

    def exact_windows(self, agent, evidence, resources, *, max_seconds=10800):
        latest = read_sql(agent.admissions, """
            SELECT MAX(exposure_started_unix_ms) AS at FROM raw_captures WHERE state = 'committed'
            """)[0]["at"] + 1
        rates, lag, windows = {}, [], {}
        archive_bytes = 0
        end = latest
        seen_versions = set()
        for window, hours in WINDOWS:
            start = time.monotonic()
            deadline = start + max_seconds
            preceding = latest - hours * 3600_000
            captures = read_sql(agent.admissions, """
                SELECT replace(capture_id, '-', '') AS groupId FROM raw_captures
                WHERE state = 'committed' AND exposure_started_unix_ms >= ? AND exposure_started_unix_ms < ?
                ORDER BY exposure_started_unix_ms
                """, (preceding, end))
            end = preceding
            require(captures, f"archive {window} window did not select a distinct capture corpus")
            group_ids = encode([row["groupId"] for row in captures])
            def exact_members():
                members = read_sql(agent.catalog, """
                    SELECT group_id AS groupId, revision_id AS revisionId, artifact_id AS artifactId,
                           artifact_revision AS revision, sha256, length, key, version_id AS versionId
                    FROM publication_members WHERE revision_id = 'raw-1' AND role = 'raw'
                      AND group_id IN (SELECT value FROM json_each(?))
                    """, (group_ids,))
                by_group = {member["groupId"]: member for member in members}
                require(len(members) == len(by_group), "archive raw window resolved multiple members for one capture")
                return by_group if len(by_group) == len(captures) else None

            # A committed spool admission can precede visibility in the publication catalog.
            by_group = retry(exact_members, min(30, deadline - time.monotonic()),
                             "archive raw window did not resolve one exact member per committed capture")
            distinct = []
            for row in captures:
                member = by_group[row["groupId"]]
                identity = (member["key"], member["versionId"])
                if identity not in seen_versions:
                    seen_versions.add(identity)
                    distinct.append(member)
            require(distinct, f"archive {window} window did not select any distinct payload versions")

            resources.sample("archive-restore", force=True)
            threads = min(ARCHIVE_RESTORE_READERS, len(distinct))
            cancelled = threading.Event()
            start_ms = unix_ms()
            with ThreadPoolExecutor(max_workers=threads) as pool:
                transfers = [pool.submit(self.restore_archive_lane, agent, distinct[lane::threads], deadline, cancelled)
                             for lane in range(threads)]
                try:
                    pending = set(transfers)
                    while pending:
                        done, pending = wait(pending, timeout=5, return_when=FIRST_EXCEPTION)
                        for transfer in done:
                            transfer.result()
                        if pending:
                            resources.sample("archive-restore")
                finally:
                    cancelled.set()
                completed = [row for transfer in transfers for row in transfer.result()]
            elapsed = time.monotonic() - start
            stop_ms = unix_ms()
            resources.sample("archive-restore", force=True)
            total = sum(size for _, size, _ in completed)
            windows[window] = capture_metrics(agent, CADENCE, start_ms, stop_ms, include_edges=True)
            rate = round(total * 8e-6 / elapsed, 3)
            rates[f"restore{window.title()}Mbps"] = rate
            evidence.write({"kind": "restore", "source": "archive", "window": window, "verifiedBytes": total,
                            "verifiedVersions": len(completed), "captureCount": len(captures),
                            "seconds": round(elapsed, 3), "mbps": rate, "capture": windows[window]})
            visible = {row["groupId"]: row["at"] for row in read_sql(agent.publisher, """
                SELECT group_id AS groupId, updated_unix_ms AS at FROM staged_groups
                WHERE revision_id = 'raw-1' AND state = 'visible' AND group_id IN (SELECT value FROM json_each(?))
                """, (group_ids,))}
            for group_id, _, verified in completed:
                require(group_id in visible and verified, "archive receipt does not name a locally settled group")
                lag.append(max(0, dt.datetime.fromisoformat(verified).timestamp() - visible[group_id] / 1000))
            archive_bytes += total
        rates["archiveReceiptP99Seconds"] = percentile(lag, .99)
        rates["archiveWeekVerifiedBytes"] = archive_bytes
        rates["archiveRestoreWindows"] = windows
        return rates

    def restore_archive_lane(self, agent, members, deadline, cancelled):
        completed = []
        try:
            with contextlib.closing(http.client.HTTPConnection(agent.host, agent.port, timeout=30)) as client:
                for member in members:
                    if cancelled.is_set():
                        break
                    lookup_deadline = min(deadline, time.monotonic() + 30)
                    receipt = retry(lambda: self.receipt(agent, member, deadline=lookup_deadline),
                                    lookup_deadline - time.monotonic(), "archive exact window lacked a verified receipt")
                    size = agent.archive_exact(client, receipt, member, deadline)
                    completed.append((member["groupId"], size, receipt.get("verifiedUtc")))
        except Exception:
            cancelled.set()
            raise
        return completed

    def cold_boot(self, agent, docker, app, evidence, first, resources, cadence):
        receipt = retry(lambda: self.receipt(agent, first), 300, "archive did not verify the first exact publication")
        require(receipt["receiptVersionId"] and HASH.fullmatch(receipt["receiptSha256"]),
                "archive did not supply an exact verified receipt")
        evidence.write({"kind": "check", "check": "clean-archive", "result": "pass"})
        create_file(self.control / "disconnect-request", "")
        self.wait("disconnected")
        prior = read_sql(agent.admissions, "SELECT MAX(raw_capture_row_id) AS cursor FROM raw_captures")[0]["cursor"]
        require(docker.owns("container", docker.inspect("container", app)), "CameraAgent ownership changed before cold boot")
        docker.run("container", "restart", app, seconds=60)
        retry(agent.ready, 60, "archive outage prevented local startup")
        retry(lambda: self.status(agent)["state"] in ("blocked", "pending"), 120,
              "archive outage was not observed")
        local = retry(lambda: admissions(agent.admissions, prior, committed_only=True), 90, "archive outage stopped local capture")
        verify_publication(agent.s3, first)
        retry(lambda: self.status(agent)["state"] == "blocked", 120, "archive outage did not surface a degraded state")
        resources.sample("degraded-restore", force=True)
        restored = restore_selection(agent, {"captureId": str(uuid.UUID(first["groupId"])), "roles": ["raw"]},
                                     sample=lambda **options: resources.sample("degraded-restore", **options),
                                     local_only=True)
        resources.sample("degraded-restore", force=True)
        degraded = {"state": "blocked", "localAdmissions": len(local), "localRestoredBytes": restored["verifiedBytes"]}
        evidence.write({"kind": "check", "check": "degraded-cold-boot", "result": "pass", **degraded})
        resources.sample("archive-catch-up", force=True)
        create_file(self.control / "reconnect-request", "")
        reconnected = self.wait("reconnected").stat().st_mtime_ns // 1_000_000
        return {"degradedArchive": degraded, **self.finish_catch_up(agent, evidence, resources, cadence, reconnected)}

    def finish_catch_up(self, agent, evidence, resources, cadence, reconnected_ms):
        seconds = ARCHIVE_CATCH_UP_SECONDS - max(0, (unix_ms() - reconnected_ms) / 1000)
        deadline = time.monotonic() + seconds
        last_status = last_error = last_transition = None
        next_sample = 0
        def record(*, final=False, outcome=None):
            snapshot = archive_journal_snapshot(agent, self.profile["storeId"])
            if final and outcome == "fail":
                snapshot.update(self.catch_up_diagnostics(agent, snapshot.get("verifiedPrefix")))
            evidence.write({"kind": "archive-catch-up-status", "utc": utc(), "status": last_status,
                            "error": last_error, "final": final, "outcome": outcome,
                            **snapshot})

        def observe(transition):
            nonlocal next_sample, last_transition
            now = time.monotonic()
            if transition != last_transition or now >= next_sample:
                record()
                last_transition = transition
                next_sample = now + ARCHIVE_STATUS_SAMPLE_SECONDS

        def caught_up():
            nonlocal last_status, last_error
            try:
                state = self.status(agent, deadline=deadline)
            except (QualificationError, OSError, http.client.HTTPException, ValueError) as error:
                last_error = str(error) if isinstance(error, QualificationError) else type(error).__name__
                observe(("poll-error", last_error))
                raise
            settled = unix_ms()
            last_status, last_error = state, None
            if state["state"] == "reachable" and type(state["backlogCount"]) is int and state["backlogCount"] == 0:
                return state, settled
            observe((state["state"], state.get("reason")))
            resources.sample("archive-catch-up")
            return None

        outcome = "fail"
        try:
            final, settled = retry(caught_up, seconds, "archive catch-up did not reach verified state")
            require(settled >= reconnected_ms, "archive reconnect acknowledgment is dated after catch-up")
            require(settled - reconnected_ms <= ARCHIVE_CATCH_UP_SECONDS * 1000,
                    "archive catch-up did not reach verified state within 300 seconds of reconnect")
            outcome = "pass"
        finally:
            record(final=True, outcome=outcome)
        upper_bound = (settled - reconnected_ms) / 1000
        resources.sample("archive-catch-up", force=True)
        window = capture_metrics(agent, cadence, reconnected_ms, settled, include_edges=True)
        evidence.write({"kind": "check", "check": "archive-catch-up", "result": "pass",
                        "secondsUntilReachableUpperBound": upper_bound, "remainingBacklog": final["backlogCount"],
                        **window})
        return {"archiveCatchUpSecondsUpperBound": upper_bound, "archiveCatchUpSeconds": upper_bound,
                "archiveBacklogRemaining": final["backlogCount"], "archiveCatchUpWindow": window}

    def catch_up_diagnostics(self, agent, prefix):
        result = {"blockedReceipts": None, "journalProbe": None}
        try:
            result["blockedReceipts"] = read_sql(agent.raw / ".silo" / f"{self.profile['storeId']}.db", """
                SELECT state, reason, COUNT(*) AS count, SUM(bytes) AS bytes,
                       MAX(attempts) AS maxAttempts, MIN(next_ticks) AS earliestRetryTicks
                FROM archive_work WHERE state NOT IN ('reachable', 'policy-expired')
                GROUP BY state, reason ORDER BY state, reason
                """)
        except (QualificationError, OSError, sqlite3.Error) as error:
            result["blockedReceiptsReadError"] = type(error).__name__
        if prefix is None:
            return result
        try:
            segments = read_sql(agent.publisher, """
                SELECT generation, sequence, version_id AS versionId FROM journal_operations
                WHERE (generation, sequence) > (?, ?) ORDER BY generation, sequence LIMIT 16
                """, (prefix["generation"], prefix["sequence"]))
            if segments:
                result["journalProbe"] = self.probe_catch_up_journal(agent.s3, segments)
        except (QualificationError, OSError, sqlite3.Error, ValueError) as error:
            result["journalProbeError"] = type(error).__name__
        return result

    def probe_catch_up_journal(self, source, segments):
        endpoint = urlsplit(self.profile["endpoint"])
        destination = S3(endpoint.hostname, endpoint.port or 443, self.profile["bucket"], *self.reader,
                         tls_context=ssl.create_default_context(cafile=str(self.ca)))
        deadline = time.monotonic() + 5
        first = selected = None
        for segment in segments:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                selected = first
                break
            key = f"j/g{segment['generation']:06d}/{segment['sequence']:012d}.json"
            selected = {**segment, "key": key, "destinationGet": None}
            try:
                connection, response = destination.open("GET", key, version=segment["versionId"], timeout=min(2, remaining))
                with contextlib.closing(connection):
                    code = destination.error_code(response) if response.status != 200 else None
                    selected["destinationGet"] = {"http": response.status, "s3Code": code,
                                                  "returnedVersionId": response.getheader("x-amz-version-id")}
                    if response.status != 200 or selected["destinationGet"]["returnedVersionId"] != segment["versionId"]:
                        break
            except (OSError, http.client.HTTPException) as error:
                selected["destinationGetError"] = type(error).__name__
                break
            if first is None:
                first = selected
        else:
            selected = first

        if selected is None:
            return None
        # The provider can queue replication on HEAD. Take the archive observation first, after the verdict.
        selected["sourceHead"] = None
        try:
            connection, response = source.open("HEAD", selected["key"], version=selected["versionId"], timeout=2)
            with contextlib.closing(connection):
                selected["sourceHead"] = {"http": response.status,
                                          "replicationStatus": response.getheader("x-amz-replication-status"),
                                          "returnedVersionId": response.getheader("x-amz-version-id")}
        except (OSError, http.client.HTTPException) as error:
            selected["sourceHeadError"] = type(error).__name__
        return selected


def archive_journal_snapshot(agent, store_id):
    # The archive API exposes the receipt cutoff. The journal prefix and writer head are separate observations.
    snapshot = {}
    for name, path, query in (
            ("verifiedPrefix", agent.raw / ".silo" / f"{store_id}.db", """
                SELECT COALESCE(CAST((SELECT value FROM silo_meta WHERE key = 'prefixGeneration') AS INTEGER),
                                CASE WHEN sequence = 0 THEN 0 ELSE 1 END) AS generation, sequence, sha256
                FROM archive_prefix WHERE row_id = 1
            """),
            ("writerHead", agent.publisher, "SELECT generation, sequence, sha256 FROM journal_head WHERE head_key = 1")):
        try:
            snapshot[name] = next(iter(read_sql(path, query)), None)
        except (QualificationError, OSError, sqlite3.Error) as error:
            snapshot[name] = None
            snapshot[name + "ReadError"] = type(error).__name__
    return snapshot


def _reject_non_json_constant(token):
    raise ValueError(f"Non-standard JSON constant: {token}")


def _parse_json_object(body, message):
    try:
        text = body.decode("utf-8") if isinstance(body, (bytes, bytearray)) else body
        value = json.loads(text, parse_constant=_reject_non_json_constant)
    except (UnicodeDecodeError, json.JSONDecodeError, ValueError) as error:
        raise QualificationError(message) from error
    require(isinstance(value, dict), message)
    return value


def _has_control_chars(value):
    return any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in value)


def _extract_antiforgery_token(body, context):
    try:
        document = body.decode("utf-8") if isinstance(body, (bytes, bytearray)) else body
    except UnicodeDecodeError:
        raise QualificationError(f"{context} response was not valid UTF-8") from None
    for tag in ANTIFORGERY_INPUT_PATTERN.finditer(document):
        attrs = {}
        for match in ANTIFORGERY_ATTR_PATTERN.finditer(tag.group(0)):
            raw = match.group(2) if match.group(2) is not None else match.group(3)
            attrs[match.group(1).lower()] = html.unescape(raw)
        if attrs.get("name") == "__RequestVerificationToken":
            token = attrs.get("value")
            if token and not _has_control_chars(token):
                return token
    raise QualificationError(f"{context} did not include a valid antiforgery token")


def _validate_local_redirect(location, host, port, message):
    require(isinstance(location, str) and bool(location), message)
    require(not _has_control_chars(location) and "\\" not in location and not location.startswith("//"), message)
    parsed = urlsplit(location)
    if parsed.scheme or parsed.netloc:
        require(
            parsed.scheme.lower() == "http"
            and parsed.username is None
            and parsed.password is None
            and parsed.hostname is not None
            and parsed.hostname.lower() == host.lower(),
            message,
        )
        try:
            target_port = parsed.port if parsed.port is not None else 80
        except ValueError:
            raise QualificationError(message) from None
        require(target_port == port, message)
        path = parsed.path or "/"
    else:
        path = parsed.path or "/"
        if not path.startswith("/"):
            path = "/" + path
    return path


def _generate_owner_password(prefix, *, exclude=None):
    while True:
        candidate = f"{prefix}{secrets.token_urlsafe(24)}Aa"
        if candidate != exclude:
            return candidate


@contextlib.contextmanager
def _private_password_file(directory, password):
    path = directory / f".owner-password-{secrets.token_hex(8)}"
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0)
    fd = os.open(path, flags, 0o600)
    try:
        os.fchmod(fd, 0o600)
        with os.fdopen(fd, "wb") as output:
            fd = -1
            output.write((password + "\n").encode("utf-8"))
            output.flush()
            os.fsync(output.fileno())
        sync_directory(directory)
        yield path
    finally:
        if fd >= 0:
            os.close(fd)
        with contextlib.suppress(FileNotFoundError):
            path.unlink()


class _DeadlineSocket:
    """Socket wrapper enforcing a strict monotonic wall-clock deadline on every I/O call."""

    def __init__(self, sock, deadline):
        self._sock = sock
        self._deadline = deadline

    def _apply_deadline(self):
        if self._sock.fileno() < 0:
            raise OSError(errno.EBADF, "Bad file descriptor")
        remaining = self._deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("deadline elapsed")
        self._sock.settimeout(max(1e-6, remaining))
        return remaining

    def recv(self, bufsize, flags=0):
        self._apply_deadline()
        data = self._sock.recv(bufsize, flags)
        if time.monotonic() > self._deadline:
            raise TimeoutError("deadline elapsed")
        return data

    def recv_into(self, buffer, nbytes=0, flags=0):
        self._apply_deadline()
        count = self._sock.recv_into(buffer, nbytes, flags)
        if time.monotonic() > self._deadline:
            raise TimeoutError("deadline elapsed")
        return count

    def send(self, data, flags=0):
        self._apply_deadline()
        sent = self._sock.send(data, flags)
        if time.monotonic() > self._deadline:
            raise TimeoutError("deadline elapsed")
        return sent

    def sendall(self, data, flags=0):
        view = memoryview(data)
        total = len(view)
        offset = 0
        while offset < total:
            self._apply_deadline()
            sent = self._sock.send(view[offset:], flags)
            if sent == 0:
                raise BrokenPipeError("socket connection broken during sendall")
            offset += sent
            if time.monotonic() > self._deadline:
                raise TimeoutError("deadline elapsed")

    def makefile(self, mode="rb", buffering=None, *, encoding=None, errors=None, newline=None):
        if mode != "rb" or encoding is not None or errors is not None or newline is not None:
            return self._sock.makefile(mode, buffering, encoding=encoding, errors=errors, newline=newline)
        raw = socket.SocketIO(self, "r")
        self._sock._io_refs += 1
        if buffering is None or buffering < 0:
            buffering = io.DEFAULT_BUFFER_SIZE
        if buffering == 0:
            return raw
        return io.BufferedReader(raw, buffering)

    def _decref_socketios(self):
        self._sock._decref_socketios()

    def fileno(self):
        return self._sock.fileno()

    def setsockopt(self, *args, **kwargs):
        return self._sock.setsockopt(*args, **kwargs)

    def settimeout(self, timeout):
        if self._sock.fileno() < 0:
            return
        self._sock.settimeout(timeout)

    def close(self):
        self._sock.close()

    def __getattr__(self, name):
        return getattr(self._sock, name)


def _parse_loopback_ip(host):
    require(isinstance(host, str) and bool(host), "CameraAgent operator host must be a numeric loopback IP address")
    stripped = host[1:-1] if host.startswith("[") and host.endswith("]") else host
    require("%" not in stripped, "CameraAgent operator host must be a numeric loopback IP address without a scope ID")
    try:
        address = ipaddress.ip_address(stripped)
    except ValueError:
        raise QualificationError("CameraAgent operator host must be a numeric loopback IP address") from None
    require(getattr(address, "scope_id", None) is None,
            "CameraAgent operator host must be a numeric loopback IP address without a scope ID")
    require(address.is_loopback, "CameraAgent operator host must be a loopback IP address")
    return address


class _DeadlineHTTPConnection(http.client.HTTPConnection):
    """HTTPConnection whose connect, send, header parsing, chunk framing, and body reads share one deadline."""

    def __init__(self, host, port, *, deadline):
        self._loopback_address = _parse_loopback_ip(host)
        self._deadline = deadline
        remaining = max(1e-6, deadline - time.monotonic())
        super().__init__(str(self._loopback_address), port, timeout=remaining)

    def connect(self):
        remaining = self._deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("deadline elapsed")
        address = _parse_loopback_ip(self.host)
        family = socket.AF_INET6 if address.version == 6 else socket.AF_INET
        target = (str(address), self.port, 0, 0) if address.version == 6 else (str(address), self.port)
        sys.audit("http.client.connect", self, self.host, self.port)
        raw_sock = socket.socket(family, socket.SOCK_STREAM)
        try:
            raw_sock.settimeout(max(1e-6, remaining))
            if self.source_address:
                raw_sock.bind(self.source_address)
            raw_sock.connect(target)
            try:
                raw_sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            except OSError as error:
                if error.errno != errno.ENOPROTOOPT:
                    raise
            if time.monotonic() > self._deadline:
                raise TimeoutError("deadline elapsed")
        except BaseException:
            raw_sock.close()
            raise
        self.sock = _DeadlineSocket(raw_sock, self._deadline)


class _OwnerOperatorClient:
    def __init__(self, host, port, *, deadline, request_timeout=OPERATOR_REQUEST_TIMEOUT_SECONDS, before_change=None):
        self.host = str(_parse_loopback_ip(host))
        self.port = port
        self.deadline = deadline
        self.request_timeout = request_timeout
        self.before_change = before_change
        self._cookies = {}

    def _update_cookies(self, headers):
        set_cookies = headers.get_all("Set-Cookie") or []
        now = dt.datetime.now(dt.timezone.utc)
        for header in set_cookies:
            jar = SimpleCookie()
            try:
                jar.load(header)
            except CookieError:
                raise QualificationError("CameraAgent returned an invalid session cookie") from None
            for name, morsel in jar.items():
                max_age = morsel["max-age"]
                if max_age:
                    try:
                        if int(max_age) <= 0:
                            self._cookies.pop(name, None)
                            continue
                    except ValueError:
                        pass
                expires = morsel["expires"]
                if expires:
                    try:
                        expiry = parsedate_to_datetime(expires)
                        if expiry.tzinfo is None:
                            expiry = expiry.replace(tzinfo=dt.timezone.utc)
                        if expiry <= now:
                            self._cookies.pop(name, None)
                            continue
                    except (TypeError, ValueError):
                        pass
                value = morsel.value
                require(not _has_control_chars(name) and not _has_control_chars(value),
                        "CameraAgent returned an invalid session cookie")
                self._cookies[name] = value

    @staticmethod
    def _is_transient_transport_error(error):
        if isinstance(error, (ConnectionRefusedError, ConnectionResetError, BrokenPipeError,
                              http.client.RemoteDisconnected, http.client.BadStatusLine)):
            return True
        if isinstance(error, OSError) and getattr(error, "errno", None) in OPERATOR_TRANSIENT_ERRNOS:
            return True
        return False

    def _sleep_within_deadline(self, step, *, status=None):
        remaining = self.deadline - time.monotonic()
        if remaining <= 0:
            suffix = f" (HTTP {status})" if status is not None else ""
            raise QualificationError(f"CameraAgent operator {step} deadline elapsed{suffix}")
        time.sleep(min(OPERATOR_RETRY_INTERVAL_SECONDS, remaining))
        if time.monotonic() >= self.deadline:
            suffix = f" (HTTP {status})" if status is not None else ""
            raise QualificationError(f"CameraAgent operator {step} deadline elapsed{suffix}")

    def request(self, method, route, *, body=None, content_type=None, extra_headers=None,
                timeout=None, step="request", retry_transient=None):
        if retry_transient is None:
            retry_transient = method.upper() == "GET"
        per_request_timeout = self.request_timeout if timeout is None else timeout
        while True:
            if self.before_change is not None and method.upper() != "GET":
                self.before_change()
            now = time.monotonic()
            remaining = self.deadline - now
            require(remaining > 0, f"CameraAgent operator {step} deadline elapsed")
            request_deadline = min(self.deadline, now + per_request_timeout)
            bounded_by_deadline = request_deadline == self.deadline
            headers = {}
            if self._cookies:
                headers["Cookie"] = "; ".join(f"{name}={value}" for name, value in self._cookies.items())
            if content_type is not None:
                headers["Content-Type"] = content_type
            if extra_headers:
                headers.update(extra_headers)
            connection = _DeadlineHTTPConnection(self.host, self.port, deadline=request_deadline)
            response = None
            try:
                connection.request(method, route, body=body, headers=headers)
                response = connection.getresponse()
                chunks = []
                total = 0
                limit = OPERATOR_MAX_RESPONSE_BYTES + 1
                while total < limit:
                    if response.isclosed():
                        break
                    now = time.monotonic()
                    require(now < self.deadline, f"CameraAgent operator {step} deadline elapsed")
                    if now >= request_deadline:
                        raise TimeoutError("request timeout elapsed")
                    to_read = min(OPERATOR_READ_CHUNK_BYTES, limit - total)
                    chunk = response.read1(to_read)
                    if not chunk:
                        break
                    chunks.append(chunk)
                    total += len(chunk)
                    require(total <= OPERATOR_MAX_RESPONSE_BYTES,
                            f"CameraAgent operator {step} response exceeded its size bound")
                    now = time.monotonic()
                    require(now <= self.deadline, f"CameraAgent operator {step} deadline elapsed")
                    if now > request_deadline:
                        raise TimeoutError("request timeout elapsed")
                require(time.monotonic() <= self.deadline, f"CameraAgent operator {step} deadline elapsed")
                payload = b"".join(chunks)
                if retry_transient and response.status == 503:
                    self._sleep_within_deadline(step, status=503)
                    continue
                self._update_cookies(response.headers)
                return response.status, response.headers, payload
            except QualificationError:
                raise
            except (TimeoutError, socket.timeout):
                if time.monotonic() >= self.deadline or (bounded_by_deadline and self.deadline - time.monotonic() < 0.05):
                    raise QualificationError(f"CameraAgent operator {step} deadline elapsed") from None
                raise QualificationError(f"CameraAgent operator {step} timed out") from None
            except (OSError, http.client.HTTPException) as error:
                if time.monotonic() >= self.deadline:
                    raise QualificationError(f"CameraAgent operator {step} deadline elapsed") from None
                if retry_transient and self._is_transient_transport_error(error):
                    self._sleep_within_deadline(step)
                    continue
                raise QualificationError(f"CameraAgent operator {step} failed due to a transport error") from None
            finally:
                if response is not None:
                    with contextlib.suppress(OSError):
                        response.close()
                with contextlib.suppress(OSError):
                    connection.close()


def _parse_enum_value(value, mapping, label):
    if type(value) is int and value in mapping.values():
        return value
    if isinstance(value, str):
        key = value.strip().lower()
        if key in mapping:
            return mapping[key]
    raise QualificationError(f"{label} has an unsupported enum value")


def _parse_flags_enum_value(value, mapping, all_mask, label):
    if type(value) is int and value >= 0 and (value & ~all_mask) == 0:
        return value
    if isinstance(value, str):
        parts = [part.strip().lower() for part in value.split(",")]
        require(bool(parts) and all(part in mapping for part in parts),
                f"{label} has an unsupported flags enum value")
        combined = 0
        for part in parts:
            combined |= mapping[part]
        return combined
    raise QualificationError(f"{label} has an unsupported flags enum value")


def _parse_timespan_ticks(value, label):
    require(isinstance(value, str), f"{label} must be a valid TimeSpan string")
    match = TIMESPAN_PATTERN.fullmatch(value.strip())
    require(match is not None, f"{label} must be a valid TimeSpan string")
    neg, days_s, hours_s, mins_s, secs_s, frac_s = match.groups()
    days = int(days_s) if days_s is not None else 0
    hours = int(hours_s)
    mins = int(mins_s)
    secs = int(secs_s)
    require(hours < 24 and mins < 60 and secs < 60, f"{label} has out-of-range TimeSpan components")
    frac_ticks = int(frac_s.ljust(7, "0")) if frac_s else 0
    ticks = (((days * 24 + hours) * 60 + mins) * 60 + secs) * 10_000_000 + frac_ticks
    return -ticks if neg else ticks


def _parse_timeonly_ticks(value, label):
    require(isinstance(value, str), f"{label} must be a valid TimeOnly string")
    match = TIMEONLY_PATTERN.fullmatch(value.strip())
    require(match is not None, f"{label} must be a valid TimeOnly string")
    hours_s, mins_s, secs_s, frac_s = match.groups()
    hours = int(hours_s)
    mins = int(mins_s)
    secs = int(secs_s) if secs_s is not None else 0
    require(hours < 24 and mins < 60 and secs < 60, f"{label} has out-of-range TimeOnly components")
    frac_ticks = int(frac_s.ljust(7, "0")) if frac_s else 0
    return ((hours * 60 + mins) * 60 + secs) * 10_000_000 + frac_ticks


def _parse_dateonly(value, label):
    require(isinstance(value, str), f"{label} must be a valid DateOnly string")
    text = value.strip()
    require(DATEONLY_PATTERN.fullmatch(text) is not None, f"{label} must be a valid DateOnly string")
    try:
        return dt.date.fromisoformat(text).isoformat()
    except ValueError:
        raise QualificationError(f"{label} must be a valid DateOnly string") from None


def _require_number(value, label):
    if type(value) in (int, float):
        try:
            result = float(value)
        except OverflowError:
            raise QualificationError(f"{label} must be a finite number") from None
    elif isinstance(value, str) and JSON_NUMBER_PATTERN.fullmatch(value) is not None:
        result = float(value)
    else:
        raise QualificationError(f"{label} must be a finite number")
    require(math.isfinite(result), f"{label} must be a finite number")
    return result


def _require_optional_number(value, label):
    return None if value is None else _require_number(value, label)


def _require_int(value, label, *, min_value=INT32_MIN, max_value=INT32_MAX):
    if type(value) is int:
        parsed = value
    elif isinstance(value, str) and JSON_INT_PATTERN.fullmatch(value) is not None:
        sign = value[0] if value[0] in "+-" else ""
        digits = value[1:] if sign else value
        stripped = digits.lstrip("0")
        if not stripped:
            parsed = 0
        elif len(stripped) > 20:
            raise QualificationError(f"{label} must be an integer")
        else:
            parsed = int(sign + stripped)
    else:
        raise QualificationError(f"{label} must be an integer")
    require(min_value <= parsed <= max_value, f"{label} must be an integer")
    return parsed


def _require_optional_int(value, label, *, min_value=INT32_MIN, max_value=INT32_MAX):
    return None if value is None else _require_int(value, label, min_value=min_value, max_value=max_value)


def _require_bool(value, label):
    require(type(value) is bool, f"{label} must be a boolean")
    return value


def _require_nonempty_string(value, label):
    require(isinstance(value, str) and bool(value), f"{label} is invalid")
    return value


def _require_optional_string(value, label):
    if value is None:
        return None
    require(isinstance(value, str), f"{label} must be a string")
    return value


def _get_number_default(mapping, key, default, label):
    if key not in mapping:
        return float(default)
    return _require_number(mapping[key], label)


def _get_int_default(mapping, key, default, label, *, min_value=INT32_MIN, max_value=INT32_MAX):
    if key not in mapping:
        return default
    return _require_int(mapping[key], label, min_value=min_value, max_value=max_value)


def _get_bool_default(mapping, key, default, label):
    if key not in mapping:
        return default
    return _require_bool(mapping[key], label)


def _get_enum_default(mapping, key, default, enum_map, label):
    if key not in mapping:
        return default
    return _parse_enum_value(mapping[key], enum_map, label)


def _get_flags_enum_default(mapping, key, default, enum_map, all_mask, label):
    if key not in mapping:
        return default
    return _parse_flags_enum_value(mapping[key], enum_map, all_mask, label)


def _get_timespan_default(mapping, key, default_ticks, label):
    if key not in mapping:
        return default_ticks
    return _parse_timespan_ticks(mapping[key], label)


def _get_string_default(mapping, key, default, label):
    if key not in mapping:
        return default
    value = mapping[key]
    if value is None:
        return None
    require(isinstance(value, str), f"{label} must be a string")
    return value


def _normalize_crop(crop, label):
    if crop is None:
        return None
    require(isinstance(crop, dict), f"{label} must be an object")
    return (
        _get_int_default(crop, "x", 0, f"{label}.x"),
        _get_int_default(crop, "y", 0, f"{label}.y"),
        _get_int_default(crop, "width", 0, f"{label}.width"),
        _get_int_default(crop, "height", 0, f"{label}.height"),
    )


def _normalize_color_response(color, label):
    if color is None:
        return None
    require(isinstance(color, dict), f"{label} is malformed")
    return {
        "red": _get_number_default(color, "red", 0.0, f"{label}.red"),
        "green": _get_number_default(color, "green", 0.0, f"{label}.green"),
        "blue": _get_number_default(color, "blue", 0.0, f"{label}.blue"),
        "model": _get_string_default(color, "model", "configured-relative-response", f"{label}.model"),
    }


def _normalize_simulation_response(simulation_response, label):
    if simulation_response is None:
        return None
    require(isinstance(simulation_response, dict), f"{label} is malformed")
    points_raw = simulation_response.get("readNoisePoints")
    require(isinstance(points_raw, list) and bool(points_raw), f"{label}.readNoisePoints must be a non-empty list")
    points = []
    for index, point in enumerate(points_raw):
        point_label = f"{label}.readNoisePoints[{index}]"
        require(isinstance(point, dict), f"{point_label} is malformed")
        points.append({
            "gainControl": _get_number_default(point, "gainControl", 0.0, f"{point_label}.gainControl"),
            "readNoiseElectrons": _get_number_default(
                point, "readNoiseElectrons", 0.0, f"{point_label}.readNoiseElectrons"
            ),
        })
    return {
        "modelVersion": _require_nonempty_string(simulation_response.get("modelVersion"), f"{label}.modelVersion"),
        "adcBitDepth": _get_int_default(simulation_response, "adcBitDepth", 0, f"{label}.adcBitDepth"),
        "minimumGainControl": _get_number_default(
            simulation_response, "minimumGainControl", 0.0, f"{label}.minimumGainControl"
        ),
        "maximumGainControl": _get_number_default(
            simulation_response, "maximumGainControl", 0.0, f"{label}.maximumGainControl"
        ),
        "electronsPerAduAtZeroGain": _get_number_default(
            simulation_response, "electronsPerAduAtZeroGain", 0.0, f"{label}.electronsPerAduAtZeroGain"
        ),
        "gainControlDivisor": _get_number_default(
            simulation_response, "gainControlDivisor", 0.0, f"{label}.gainControlDivisor"
        ),
        "maximumFullWellElectrons": _get_number_default(
            simulation_response, "maximumFullWellElectrons", 0.0, f"{label}.maximumFullWellElectrons"
        ),
        "readNoisePoints": points,
        "blackLevelAdu": _get_number_default(
            simulation_response, "blackLevelAdu", 0.0, f"{label}.blackLevelAdu"
        ),
        "gainUnits": _require_nonempty_string(simulation_response.get("gainUnits"), f"{label}.gainUnits"),
        "compatibilityLabel": _require_nonempty_string(
            simulation_response.get("compatibilityLabel"), f"{label}.compatibilityLabel"
        ),
        "shotNoiseEnabled": _get_bool_default(
            simulation_response, "shotNoiseEnabled", True, f"{label}.shotNoiseEnabled"
        ),
        "darkNoiseEnabled": _get_bool_default(
            simulation_response, "darkNoiseEnabled", True, f"{label}.darkNoiseEnabled"
        ),
        "clampFullWellToAdcRange": _get_bool_default(
            simulation_response, "clampFullWellToAdcRange", False, f"{label}.clampFullWellToAdcRange"
        ),
        "colorResponse": _normalize_color_response(
            simulation_response.get("colorResponse"), f"{label}.colorResponse"
        ),
        "excludeBlackLevelFromFullWellRange": _get_bool_default(
            simulation_response,
            "excludeBlackLevelFromFullWellRange",
            False,
            f"{label}.excludeBlackLevelFromFullWellRange",
        ),
        "highConversionGainControl": _require_optional_number(
            simulation_response.get("highConversionGainControl"), f"{label}.highConversionGainControl"
        ),
        "highConversionReadNoiseElectrons": _require_optional_number(
            simulation_response.get("highConversionReadNoiseElectrons"),
            f"{label}.highConversionReadNoiseElectrons",
        ),
        "calibrationStatus": _require_optional_string(
            simulation_response.get("calibrationStatus"), f"{label}.calibrationStatus"
        ),
    }


def _normalize_horizon_obstruction(horizon, label):
    if horizon is None:
        return None
    require(isinstance(horizon, dict), f"{label} is malformed")
    site_sha = horizon.get("siteIdentitySha256")
    require(isinstance(site_sha, str) and HASH.fullmatch(site_sha.lower()) is not None,
            f"{label}.siteIdentitySha256 is invalid")
    geom_sha = horizon.get("geometryIdentitySha256")
    require(isinstance(geom_sha, str) and HASH.fullmatch(geom_sha.lower()) is not None,
            f"{label}.geometryIdentitySha256 is invalid")
    samples_raw = horizon.get("samples")
    require(isinstance(samples_raw, list), f"{label}.samples must be a list")
    samples = []
    for index, sample in enumerate(samples_raw):
        sample_label = f"{label}.samples[{index}]"
        require(isinstance(sample, dict), f"{sample_label} is malformed")
        samples.append({
            "azimuthDegrees": _get_number_default(sample, "azimuthDegrees", 0.0, f"{sample_label}.azimuthDegrees"),
            "elevationDegrees": _require_optional_number(
                sample.get("elevationDegrees"), f"{sample_label}.elevationDegrees"
            ),
        })
    return {
        "schemaVersion": _require_nonempty_string(horizon.get("schemaVersion"), f"{label}.schemaVersion"),
        "profileId": _require_nonempty_string(horizon.get("profileId"), f"{label}.profileId"),
        "revision": _get_int_default(
            horizon, "revision", 0, f"{label}.revision", min_value=INT64_MIN, max_value=INT64_MAX
        ),
        "installationId": _require_nonempty_string(horizon.get("installationId"), f"{label}.installationId"),
        "siteIdentitySha256": site_sha.upper(),
        "geometryIdentitySha256": geom_sha.upper(),
        "source": _get_enum_default(
            horizon, "source", HORIZON_OBSTRUCTION_SOURCES["manual"], HORIZON_OBSTRUCTION_SOURCES, f"{label}.source"
        ),
        "maximumInterpolationGapDegrees": _get_number_default(
            horizon, "maximumInterpolationGapDegrees", 0.0, f"{label}.maximumInterpolationGapDegrees"
        ),
        "samples": samples,
    }


def _normalize_sensor(sensor, label):
    require(isinstance(sensor, dict), f"{label} is missing or malformed")
    name = sensor.get("name")
    require(isinstance(name, str) and bool(name), f"{label}.name is invalid")
    return {
        "name": name,
        "widthPixels": _get_int_default(sensor, "widthPixels", 0, f"{label}.widthPixels"),
        "heightPixels": _get_int_default(sensor, "heightPixels", 0, f"{label}.heightPixels"),
        "pixelSizeMicrons": _get_number_default(sensor, "pixelSizeMicrons", 0.0, f"{label}.pixelSizeMicrons"),
        "colorMode": _get_enum_default(
            sensor, "colorMode", SENSOR_COLOR_MODES["mono"], SENSOR_COLOR_MODES, f"{label}.colorMode"
        ),
        "pixelFormat": _get_enum_default(
            sensor, "pixelFormat", CAMERA_PIXEL_FORMAT_ENUM["mono8"], CAMERA_PIXEL_FORMAT_ENUM, f"{label}.pixelFormat"
        ),
        "responseMode": _get_enum_default(
            sensor, "responseMode", SENSOR_RESPONSE_MODES["unspecified"], SENSOR_RESPONSE_MODES, f"{label}.responseMode"
        ),
        "strideBytes": _require_optional_int(sensor.get("strideBytes"), f"{label}.strideBytes"),
        "byteOrder": _get_enum_default(
            sensor, "byteOrder", SAMPLE_BYTE_ORDERS["littleendian"], SAMPLE_BYTE_ORDERS, f"{label}.byteOrder"
        ),
        "sensorRecipeVersion": _get_string_default(
            sensor, "sensorRecipeVersion", "unspecified", f"{label}.sensorRecipeVersion"
        ),
        "simulationResponse": _normalize_simulation_response(
            sensor.get("simulationResponse"), f"{label}.simulationResponse"
        ),
    }


def _normalize_readout(readout, label):
    if readout is None:
        return None
    require(isinstance(readout, dict), f"{label} is malformed")
    return {
        "roi": _normalize_crop(readout.get("roi"), f"{label}.roi"),
        "binX": _get_int_default(readout, "binX", 0, f"{label}.binX"),
        "binY": _get_int_default(readout, "binY", 0, f"{label}.binY"),
        "binningAlgorithm": _get_enum_default(
            readout,
            "binningAlgorithm",
            FRAME_BINNING_ALGORITHMS["identityv1"],
            FRAME_BINNING_ALGORITHMS,
            f"{label}.binningAlgorithm",
        ),
        "pixelFormat": _get_enum_default(
            readout, "pixelFormat", CAMERA_PIXEL_FORMAT_ENUM["mono8"], CAMERA_PIXEL_FORMAT_ENUM, f"{label}.pixelFormat"
        ),
        "sampleDepthBits": _get_int_default(readout, "sampleDepthBits", 0, f"{label}.sampleDepthBits"),
        "containerDepthBits": _get_int_default(readout, "containerDepthBits", 0, f"{label}.containerDepthBits"),
        "packing": _get_enum_default(
            readout, "packing", FRAME_SAMPLE_PACKINGS["bytealigned"], FRAME_SAMPLE_PACKINGS, f"{label}.packing"
        ),
        "storedCodeTransform": _get_enum_default(
            readout,
            "storedCodeTransform",
            FRAME_STORED_CODE_TRANSFORMS["identityv1"],
            FRAME_STORED_CODE_TRANSFORMS,
            f"{label}.storedCodeTransform",
        ),
        "levelCodeSpace": _get_enum_default(
            readout,
            "levelCodeSpace",
            FRAME_LEVEL_CODE_SPACES["nativesample"],
            FRAME_LEVEL_CODE_SPACES,
            f"{label}.levelCodeSpace",
        ),
        "blackLevel": _require_optional_number(readout.get("blackLevel"), f"{label}.blackLevel"),
        "whiteLevel": _require_optional_number(readout.get("whiteLevel"), f"{label}.whiteLevel"),
        "strideBytes": _require_optional_int(readout.get("strideBytes"), f"{label}.strideBytes"),
        "byteOrder": _get_enum_default(
            readout, "byteOrder", SAMPLE_BYTE_ORDERS["littleendian"], SAMPLE_BYTE_ORDERS, f"{label}.byteOrder"
        ),
        "cfaPattern": _get_enum_default(
            readout, "cfaPattern", CFA_PATTERNS["none"], CFA_PATTERNS, f"{label}.cfaPattern"
        ),
        "cfaOriginX": _require_optional_int(readout.get("cfaOriginX"), f"{label}.cfaOriginX"),
        "cfaOriginY": _require_optional_int(readout.get("cfaOriginY"), f"{label}.cfaOriginY"),
    }


def _normalize_optics(optics, label):
    require(isinstance(optics, dict), f"{label} is missing or malformed")
    projection = optics.get("projectionModel")
    require(isinstance(projection, str) and bool(projection), f"{label}.projectionModel is invalid")
    horizontal_flip = _get_bool_default(optics, "horizontalFlip", False, f"{label}.horizontalFlip")
    return {
        "projectionModel": projection,
        "focalLengthMillimeters": _get_number_default(
            optics, "focalLengthMillimeters", 0.0, f"{label}.focalLengthMillimeters"
        ),
        "fieldOfViewDegrees": _get_number_default(
            optics, "fieldOfViewDegrees", 0.0, f"{label}.fieldOfViewDegrees"
        ),
        "rollDegrees": _get_number_default(optics, "rollDegrees", 0.0, f"{label}.rollDegrees"),
        "lensKind": _get_enum_default(
            optics, "lensKind", LENS_KINDS["unspecified"], LENS_KINDS, f"{label}.lensKind"
        ),
        "principalPointX": _require_optional_number(optics.get("principalPointX"), f"{label}.principalPointX"),
        "principalPointY": _require_optional_number(optics.get("principalPointY"), f"{label}.principalPointY"),
        "imageCircleRadiusPixels": _require_optional_number(
            optics.get("imageCircleRadiusPixels"), f"{label}.imageCircleRadiusPixels"
        ),
        "focalLengthXPixels": _require_optional_number(optics.get("focalLengthXPixels"), f"{label}.focalLengthXPixels"),
        "focalLengthYPixels": _require_optional_number(optics.get("focalLengthYPixels"), f"{label}.focalLengthYPixels"),
        "verticalFieldOfViewDegrees": _require_optional_number(
            optics.get("verticalFieldOfViewDegrees"), f"{label}.verticalFieldOfViewDegrees"
        ),
        "horizontalFlip": horizontal_flip,
        "crop": _normalize_crop(optics.get("crop"), f"{label}.crop"),
        "calibrationVersion": _get_string_default(
            optics, "calibrationVersion", "unspecified", f"{label}.calibrationVersion"
        ),
        "radialDistortionK1": _get_number_default(optics, "radialDistortionK1", 0.0, f"{label}.radialDistortionK1"),
    }


def _normalize_orientation(orientation, label):
    require(isinstance(orientation, dict), f"{label} is missing or malformed")
    return {
        "boresightAltitudeDegrees": _get_number_default(
            orientation, "boresightAltitudeDegrees", 0.0, f"{label}.boresightAltitudeDegrees"
        ),
        "boresightAzimuthDegrees": _get_number_default(
            orientation, "boresightAzimuthDegrees", 0.0, f"{label}.boresightAzimuthDegrees"
        ),
        "rollAdjustmentDegrees": _get_number_default(
            orientation, "rollAdjustmentDegrees", 0.0, f"{label}.rollAdjustmentDegrees"
        ),
    }


def _normalize_exposure_defaults(defaults, label):
    require(isinstance(defaults, dict), f"{label} is missing or malformed")
    return {
        "exposureTicks": _get_timespan_default(defaults, "exposure", 0, f"{label}.exposure"),
        "gain": _get_number_default(defaults, "gain", 0.0, f"{label}.gain"),
    }


def _normalize_exposure_envelope(envelope, label):
    if envelope is None:
        return None
    require(isinstance(envelope, dict), f"{label} is malformed")
    twilight = envelope.get("twilightDefaults")
    return {
        "minExposureTicks": _get_timespan_default(envelope, "minExposure", 0, f"{label}.minExposure"),
        "maxExposureTicks": _get_timespan_default(envelope, "maxExposure", 0, f"{label}.maxExposure"),
        "minGain": _get_number_default(envelope, "minGain", 0.0, f"{label}.minGain"),
        "maxGain": _get_number_default(envelope, "maxGain", 0.0, f"{label}.maxGain"),
        "dayDefaults": _normalize_exposure_defaults(envelope.get("dayDefaults"), f"{label}.dayDefaults"),
        "nightDefaults": _normalize_exposure_defaults(envelope.get("nightDefaults"), f"{label}.nightDefaults"),
        "targetAduLevel": _get_number_default(envelope, "targetAduLevel", 0.0, f"{label}.targetAduLevel"),
        "twilightDefaults": (
            None if twilight is None else _normalize_exposure_defaults(twilight, f"{label}.twilightDefaults")
        ),
        "preference": _get_enum_default(
            envelope,
            "preference",
            EXPOSURE_GAIN_PREFERENCES["exposurefirst"],
            EXPOSURE_GAIN_PREFERENCES,
            f"{label}.preference",
        ),
        "hysteresis": _require_optional_number(envelope.get("hysteresis"), f"{label}.hysteresis"),
        "adjustmentFactor": _require_optional_number(envelope.get("adjustmentFactor"), f"{label}.adjustmentFactor"),
        "gainStep": _require_optional_number(envelope.get("gainStep"), f"{label}.gainStep"),
    }


def _normalize_rig_pipeline(pipeline, label):
    require(isinstance(pipeline, dict), f"{label} is missing or malformed")
    initial_delay = pipeline.get("captureFailureInitialDelay")
    max_delay = pipeline.get("captureFailureMaximumDelay")
    return {
        "captureIntervalTicks": _get_timespan_default(pipeline, "captureInterval", 0, f"{label}.captureInterval"),
        "dayExposureTicks": _get_timespan_default(pipeline, "dayExposure", 0, f"{label}.dayExposure"),
        "nightExposureTicks": _get_timespan_default(pipeline, "nightExposure", 0, f"{label}.nightExposure"),
        "dayGain": _get_number_default(pipeline, "dayGain", 0.0, f"{label}.dayGain"),
        "nightGain": _get_number_default(pipeline, "nightGain", 0.0, f"{label}.nightGain"),
        "envelope": _normalize_exposure_envelope(pipeline.get("envelope"), f"{label}.envelope"),
        "captureFailureInitialDelayTicks": (
            None if initial_delay is None else _parse_timespan_ticks(initial_delay, f"{label}.captureFailureInitialDelay")
        ),
        "captureFailureMaximumDelayTicks": (
            None if max_delay is None else _parse_timespan_ticks(max_delay, f"{label}.captureFailureMaximumDelay")
        ),
        "cadenceMode": _get_enum_default(
            pipeline,
            "cadenceMode",
            CAPTURE_CADENCE_MODES["minimumstartinterval"],
            CAPTURE_CADENCE_MODES,
            f"{label}.cadenceMode",
        ),
    }


def _normalize_metering_policy(metering, label):
    if metering is None:
        return None
    require(isinstance(metering, dict), f"{label} is malformed")
    excluded_raw = metering.get("excludedRegions")
    if excluded_raw is None:
        excluded = None
    else:
        require(isinstance(excluded_raw, list), f"{label}.excludedRegions must be a list")
        excluded = [
            _normalize_crop(item, f"{label}.excludedRegions[{index}]")
            for index, item in enumerate(excluded_raw)
        ]
    return {
        "xStride": _get_int_default(metering, "xStride", 16, f"{label}.xStride"),
        "yStride": _get_int_default(metering, "yStride", 16, f"{label}.yStride"),
        "region": _normalize_crop(metering.get("region"), f"{label}.region"),
        "excludedRegions": excluded,
        "useImageCircle": _get_bool_default(metering, "useImageCircle", True, f"{label}.useImageCircle"),
        "saturationFraction": _get_number_default(
            metering, "saturationFraction", 0.98, f"{label}.saturationFraction"
        ),
        "cfaSelection": _get_flags_enum_default(
            metering,
            "cfaSelection",
            CAPTURE_METERING_CFA_SELECTIONS["green"],
            CAPTURE_METERING_CFA_SELECTIONS,
            CAPTURE_METERING_CFA_ALL_MASK,
            f"{label}.cfaSelection",
        ),
    }


def _normalize_solar_regimes(solar, label):
    if solar is None:
        return None
    require(isinstance(solar, dict), f"{label} is malformed")
    return {
        "dayAltitudeThresholdDegrees": _get_number_default(
            solar, "dayAltitudeThresholdDegrees", 0.0, f"{label}.dayAltitudeThresholdDegrees"
        ),
        "nightAltitudeThresholdDegrees": _get_number_default(
            solar, "nightAltitudeThresholdDegrees", -12.0, f"{label}.nightAltitudeThresholdDegrees"
        ),
    }


def _normalize_temperature_directive(directive, label):
    if directive is None:
        return None
    require(isinstance(directive, dict), f"{label} is malformed")
    return {
        "mode": _get_enum_default(
            directive, "mode", TEMPERATURE_CONTROL_MODES["unspecified"], TEMPERATURE_CONTROL_MODES, f"{label}.mode"
        ),
        "targetC": _require_optional_number(directive.get("targetC"), f"{label}.targetC"),
    }


def _normalize_control_policy(policy, label):
    if policy is None:
        return None
    require(isinstance(policy, dict), f"{label} is malformed")
    if "temperature" not in policy:
        temperature = {"mode": TEMPERATURE_CONTROL_MODES["unspecified"], "targetC": None}
    else:
        temperature = _normalize_temperature_directive(policy["temperature"], f"{label}.temperature")
    auto_gain = policy.get("autoGain")
    auto_exposure = policy.get("autoExposure")
    return {
        "exposureControl": _get_enum_default(
            policy,
            "exposureControl",
            AUTOMATIC_CONTROL_OWNERSHIPS["unspecified"],
            AUTOMATIC_CONTROL_OWNERSHIPS,
            f"{label}.exposureControl",
        ),
        "gainControl": _get_enum_default(
            policy,
            "gainControl",
            AUTOMATIC_CONTROL_OWNERSHIPS["unspecified"],
            AUTOMATIC_CONTROL_OWNERSHIPS,
            f"{label}.gainControl",
        ),
        "metering": _normalize_metering_policy(policy.get("metering"), f"{label}.metering"),
        "solarRegimes": _normalize_solar_regimes(policy.get("solarRegimes"), f"{label}.solarRegimes"),
        "temperature": temperature,
        "autoGain": (
            None if auto_gain is None else _parse_enum_value(auto_gain, CAMERA_FEATURE_DIRECTIVES, f"{label}.autoGain")
        ),
        "autoExposure": (
            None if auto_exposure is None else _parse_enum_value(
                auto_exposure, CAMERA_FEATURE_DIRECTIVES, f"{label}.autoExposure"
            )
        ),
    }


def _normalize_profile_version(rig, label):
    return _get_string_default(rig, "profileVersion", "unversioned", f"{label}.profileVersion")


def _normalize_boundary(boundary, label):
    require(isinstance(boundary, dict), f"{label} is missing or malformed")
    local_time = boundary.get("localTime")
    fallback = boundary.get("noEventFallbackLocalTime")
    return {
        "kind": _parse_enum_value(boundary.get("kind"), SCHEDULE_BOUNDARY_KINDS, f"{label}.kind"),
        "localTime": None if local_time is None else _parse_timeonly_ticks(local_time, f"{label}.localTime"),
        "offset": _get_timespan_default(boundary, "offset", 0, f"{label}.offset"),
        "dayOffset": _get_int_default(boundary, "dayOffset", 0, f"{label}.dayOffset"),
        "noEventFallbackLocalTime": (
            None if fallback is None else _parse_timeonly_ticks(fallback, f"{label}.noEventFallbackLocalTime")
        ),
    }


def _normalize_setpoint_profiles(profiles, label):
    require(isinstance(profiles, list) and bool(profiles), f"{label} must be a non-empty list")
    normalized = []
    for index, entry in enumerate(profiles):
        item_label = f"{label}[{index}]"
        require(isinstance(entry, dict), f"{item_label} is malformed")
        profile_id = entry.get("id")
        require(isinstance(profile_id, str) and bool(profile_id), f"{item_label}.id is invalid")
        normalized.append({
            "id": profile_id,
            "exposureTicks": _get_timespan_default(entry, "exposure", 0, f"{item_label}.exposure"),
            "gain": _get_number_default(entry, "gain", 0.0, f"{item_label}.gain"),
            "captureIntervalTicks": _get_timespan_default(entry, "captureInterval", 0, f"{item_label}.captureInterval"),
            "cadenceMode": _get_enum_default(
                entry,
                "cadenceMode",
                CAPTURE_CADENCE_MODES["minimumstartinterval"],
                CAPTURE_CADENCE_MODES,
                f"{item_label}.cadenceMode",
            ),
            "targetFps": _require_optional_number(entry.get("targetFps"), f"{item_label}.targetFps"),
        })
    return normalized


def _normalize_weekly_windows(windows, label):
    require(isinstance(windows, list), f"{label} must be a list")
    normalized = []
    for index, entry in enumerate(windows):
        item_label = f"{label}[{index}]"
        require(isinstance(entry, dict), f"{item_label} is malformed")
        window_id = entry.get("id")
        profile_id = entry.get("setpointProfileId")
        require(isinstance(window_id, str) and bool(window_id), f"{item_label}.id is invalid")
        require(isinstance(profile_id, str) and bool(profile_id), f"{item_label}.setpointProfileId is invalid")
        normalized.append({
            "id": window_id,
            "day": _get_enum_default(entry, "day", DAYS_OF_WEEK["sunday"], DAYS_OF_WEEK, f"{item_label}.day"),
            "start": _normalize_boundary(entry.get("start"), f"{item_label}.start"),
            "end": _normalize_boundary(entry.get("end"), f"{item_label}.end"),
            "setpointProfileId": profile_id,
        })
    return normalized


def _normalize_date_exceptions(rules, label):
    if rules is None:
        return []
    require(isinstance(rules, list), f"{label} must be a list")
    normalized = []
    for index, entry in enumerate(rules):
        item_label = f"{label}[{index}]"
        require(isinstance(entry, dict), f"{item_label} is malformed")
        rule_id = _require_nonempty_string(entry.get("id"), f"{item_label}.id")
        parsed_date = _parse_dateonly(entry.get("date"), f"{item_label}.date")
        force_closed = _get_bool_default(entry, "forceClosed", False, f"{item_label}.forceClosed")
        raw_windows = entry.get("windows")
        windows = []
        if raw_windows is not None:
            require(isinstance(raw_windows, list), f"{item_label}.windows must be a list")
            for win_index, win in enumerate(raw_windows):
                win_label = f"{item_label}.windows[{win_index}]"
                require(isinstance(win, dict), f"{win_label} is malformed")
                windows.append({
                    "id": _require_nonempty_string(win.get("id"), f"{win_label}.id"),
                    "start": _normalize_boundary(win.get("start"), f"{win_label}.start"),
                    "end": _normalize_boundary(win.get("end"), f"{win_label}.end"),
                    "setpointProfileId": _require_nonempty_string(
                        win.get("setpointProfileId"), f"{win_label}.setpointProfileId"
                    ),
                })
        normalized.append({
            "id": rule_id,
            "date": parsed_date,
            "forceClosed": force_closed,
            "windows": windows,
        })
    return normalized


def _normalize_blackouts(blackouts, label):
    if blackouts is None:
        return []
    require(isinstance(blackouts, list), f"{label} must be a list")
    normalized = []
    for index, entry in enumerate(blackouts):
        item_label = f"{label}[{index}]"
        require(isinstance(entry, dict), f"{item_label} is malformed")
        normalized.append({
            "id": _require_nonempty_string(entry.get("id"), f"{item_label}.id"),
            "startUtc": parse_utc_timestamp(entry.get("startUtc"), f"{item_label}.startUtc must be a UTC timestamp"),
            "endUtc": parse_utc_timestamp(entry.get("endUtc"), f"{item_label}.endUtc must be a UTC timestamp"),
        })
    return normalized


def _normalize_schedule(schedule, label):
    require(isinstance(schedule, dict), f"{label} is missing or malformed")
    return {
        "schemaVersion": _require_nonempty_string(schedule.get("schemaVersion"), f"{label}.schemaVersion"),
        "setpointProfiles": _normalize_setpoint_profiles(
            schedule.get("setpointProfiles"), f"{label}.setpointProfiles"
        ),
        "weeklyWindows": _normalize_weekly_windows(schedule.get("weeklyWindows"), f"{label}.weeklyWindows"),
        "dateExceptions": _normalize_date_exceptions(schedule.get("dateExceptions"), f"{label}.dateExceptions"),
        "blackouts": _normalize_blackouts(schedule.get("blackouts"), f"{label}.blackouts"),
        "legacyAlwaysOpen": _get_bool_default(schedule, "legacyAlwaysOpen", False, f"{label}.legacyAlwaysOpen"),
        "legacySetpointProfileId": _require_optional_string(
            schedule.get("legacySetpointProfileId"), f"{label}.legacySetpointProfileId"
        ),
    }


def _extract_expected_fixture_identity(fixture_config):
    require(isinstance(fixture_config, dict), "installed camera fixture configuration must be a JSON object")
    module = fixture_config.get("module")
    require(isinstance(module, dict) and module.get("type") == "VirtualSky",
            "camera fixture must specify module.type = VirtualSky")
    centered = fixture_config.get("centeredExposure")
    require(isinstance(centered, dict), "camera fixture must define centeredExposure")
    camera_id = centered.get("cameraId")
    require(isinstance(camera_id, str) and CENTERED_CAMERA_ID_PATTERN.fullmatch(camera_id) is not None,
            "camera fixture must define a valid centeredExposure.cameraId")
    execution_version = centered.get("executionVersion")
    require(execution_version == "cameraagent-centered-exposure-v1",
            "camera fixture must specify centeredExposure.executionVersion = cameraagent-centered-exposure-v1")
    rig = fixture_config.get("rig")
    require(isinstance(rig, dict), "camera fixture must define rig")
    sensor = _normalize_sensor(rig.get("sensor"), "fixture rig.sensor")
    pixel_format_name = next(
        name for name, code in CAMERA_PIXEL_FORMAT_ENUM.items() if code == sensor["pixelFormat"]
    )
    require(pixel_format_name in {fmt.lower() for fmt in CAMERA_PIXEL_FORMATS},
            "camera fixture must use a supported mono or Bayer pixel format")
    readout = _normalize_readout(rig.get("readout"), "fixture rig.readout")
    optics = _normalize_optics(rig.get("optics"), "fixture rig.optics")
    orientation = _normalize_orientation(rig.get("orientation"), "fixture rig.orientation")
    horizon = _normalize_horizon_obstruction(rig.get("horizonObstruction"), "fixture rig.horizonObstruction")
    rig_pipeline = _normalize_rig_pipeline(rig.get("pipeline"), "fixture rig.pipeline")
    control_policy = _normalize_control_policy(rig.get("controlPolicy"), "fixture rig.controlPolicy")
    profile_version = _normalize_profile_version(rig, "fixture rig")
    schedule = _normalize_schedule(fixture_config.get("schedule"), "fixture schedule")
    expected_interval_ticks = 20 * 10_000_000
    require(
        all(
            entry["captureIntervalTicks"] == expected_interval_ticks
            and entry["cadenceMode"] == CAPTURE_CADENCE_MODES["minimumstartinterval"]
            for entry in schedule["setpointProfiles"]
        ),
        "camera fixture must specify a 00:00:20 MinimumStartInterval cadence for every setpoint profile",
    )
    return {
        "moduleType": module["type"],
        "cameraId": camera_id,
        "executionVersion": execution_version,
        "sensor": sensor,
        "readout": readout,
        "optics": optics,
        "orientation": orientation,
        "horizonObstruction": horizon,
        "rigPipeline": rig_pipeline,
        "controlPolicy": control_policy,
        "profileVersion": profile_version,
        "schedule": schedule,
    }


def _extract_profile_equipment(profile, label):
    require(isinstance(profile, dict), f"{label} is missing or malformed")
    module = profile.get("module")
    rig = profile.get("rig")
    require(isinstance(module, dict) and isinstance(module.get("type"), str) and bool(module["type"]),
            f"{label} is missing module.type")
    require(isinstance(rig, dict), f"{label} is missing rig")
    return {
        "moduleType": module["type"],
        "sensor": _normalize_sensor(rig.get("sensor"), f"{label}.rig.sensor"),
        "readout": _normalize_readout(rig.get("readout"), f"{label}.rig.readout"),
        "optics": _normalize_optics(rig.get("optics"), f"{label}.rig.optics"),
        "orientation": _normalize_orientation(rig.get("orientation"), f"{label}.rig.orientation"),
        "horizonObstruction": _normalize_horizon_obstruction(
            rig.get("horizonObstruction"), f"{label}.rig.horizonObstruction"
        ),
    }


def _equipment_differs(active_profile, expected):
    active_eq = _extract_profile_equipment(active_profile, "active schedule revision profile")
    for key in ("moduleType", "sensor", "readout", "optics", "orientation", "horizonObstruction"):
        if active_eq[key] != expected[key]:
            return True
    return False


def _encode_sensor_for_equipment_api(sensor):
    encoded = dict(sensor)
    encoded["colorMode"] = _get_enum_default(
        encoded, "colorMode", SENSOR_COLOR_MODES["mono"], SENSOR_COLOR_MODES, "sensor.colorMode"
    )
    encoded["pixelFormat"] = _get_enum_default(
        encoded, "pixelFormat", CAMERA_PIXEL_FORMAT_ENUM["mono8"], CAMERA_PIXEL_FORMAT_ENUM, "sensor.pixelFormat"
    )
    if "responseMode" in encoded:
        encoded["responseMode"] = _parse_enum_value(encoded["responseMode"], SENSOR_RESPONSE_MODES, "sensor.responseMode")
    if "byteOrder" in encoded:
        encoded["byteOrder"] = _parse_enum_value(encoded["byteOrder"], SAMPLE_BYTE_ORDERS, "sensor.byteOrder")
    return encoded


def _encode_readout_for_equipment_api(readout):
    if readout is None:
        return None
    encoded = dict(readout)
    encoded["binningAlgorithm"] = _get_enum_default(
        encoded,
        "binningAlgorithm",
        FRAME_BINNING_ALGORITHMS["identityv1"],
        FRAME_BINNING_ALGORITHMS,
        "readout.binningAlgorithm",
    )
    encoded["pixelFormat"] = _get_enum_default(
        encoded, "pixelFormat", CAMERA_PIXEL_FORMAT_ENUM["mono8"], CAMERA_PIXEL_FORMAT_ENUM, "readout.pixelFormat"
    )
    encoded["packing"] = _get_enum_default(
        encoded, "packing", FRAME_SAMPLE_PACKINGS["bytealigned"], FRAME_SAMPLE_PACKINGS, "readout.packing"
    )
    encoded["storedCodeTransform"] = _get_enum_default(
        encoded,
        "storedCodeTransform",
        FRAME_STORED_CODE_TRANSFORMS["identityv1"],
        FRAME_STORED_CODE_TRANSFORMS,
        "readout.storedCodeTransform",
    )
    encoded["levelCodeSpace"] = _get_enum_default(
        encoded,
        "levelCodeSpace",
        FRAME_LEVEL_CODE_SPACES["nativesample"],
        FRAME_LEVEL_CODE_SPACES,
        "readout.levelCodeSpace",
    )
    if "byteOrder" in encoded:
        encoded["byteOrder"] = _parse_enum_value(encoded["byteOrder"], SAMPLE_BYTE_ORDERS, "readout.byteOrder")
    if "cfaPattern" in encoded:
        encoded["cfaPattern"] = _parse_enum_value(encoded["cfaPattern"], CFA_PATTERNS, "readout.cfaPattern")
    return encoded


def _encode_optics_for_equipment_api(optics):
    encoded = dict(optics)
    if "lensKind" in encoded:
        encoded["lensKind"] = _parse_enum_value(encoded["lensKind"], LENS_KINDS, "optics.lensKind")
    return encoded


def _validate_fixture_revision(revision, expected_sha, expected, label):
    require(isinstance(revision, dict), f"{label} is missing or malformed")
    revision_id = revision.get("revisionId")
    require(isinstance(revision_id, str) and 0 < len(revision_id) <= 128, f"{label} has an invalid revision id")
    profile_sha = revision.get("profileSha256")
    require(isinstance(profile_sha, str) and HASH.fullmatch(profile_sha.lower()) is not None,
            f"{label} has an invalid profile digest")
    require(profile_sha.lower() == expected_sha, f"{label} does not match the installed camera fixture digest")
    profile = revision.get("profile")
    require(isinstance(profile, dict), f"{label} is missing its capture profile")
    centered = profile.get("centeredExposure")
    require(
        isinstance(centered, dict)
        and centered.get("cameraId") == expected["cameraId"]
        and centered.get("executionVersion") == expected["executionVersion"],
        f"{label} centeredExposure does not match the supplied camera fixture",
    )
    equipment = _extract_profile_equipment(profile, label)
    require(
        equipment["moduleType"] == expected["moduleType"]
        and equipment["sensor"] == expected["sensor"]
        and equipment["readout"] == expected["readout"]
        and equipment["optics"] == expected["optics"]
        and equipment["orientation"] == expected["orientation"]
        and equipment["horizonObstruction"] == expected["horizonObstruction"],
        f"{label} equipment does not match the supplied camera fixture",
    )
    rig = profile["rig"]
    rig_pipeline = _normalize_rig_pipeline(rig.get("pipeline"), f"{label}.rig.pipeline")
    control_policy = _normalize_control_policy(rig.get("controlPolicy"), f"{label}.rig.controlPolicy")
    profile_version = _normalize_profile_version(rig, f"{label}.rig")
    require(
        rig_pipeline == expected["rigPipeline"]
        and control_policy == expected["controlPolicy"]
        and profile_version == expected["profileVersion"],
        f"{label} rig policy does not match the supplied camera fixture",
    )
    normalized_schedule = _normalize_schedule(profile.get("schedule"), f"{label}.schedule")
    require(
        normalized_schedule == expected["schedule"],
        f"{label} schedule does not match the supplied camera fixture",
    )
    return revision_id


def _authenticate_owner(client, host, port, owner_email, password, *, allow_password_replacement=True):
    status, _, body = client.request("GET", "/Account/Login", step="login page", retry_transient=True)
    require(status == 200, f"CameraAgent login page returned HTTP {status}")
    login_token = _extract_antiforgery_token(body, "CameraAgent login page")
    login_form = urlencode({
        "__RequestVerificationToken": login_token,
        "Input.Email": owner_email,
        "Input.Password": password,
        "Input.RememberMe": "false",
        "_handler": "login",
    }).encode("utf-8")
    status, headers, _ = client.request(
        "POST", "/Account/Login", body=login_form,
        content_type="application/x-www-form-urlencoded", step="owner sign-in", retry_transient=False,
    )
    require(status in (302, 303), f"CameraAgent owner sign-in failed (HTTP {status})")
    login_redirect = _validate_local_redirect(
        headers.get("Location"), host, port, "CameraAgent owner sign-in returned an invalid redirect",
    )
    require(login_redirect.lower() in ("/", "/account/replacetemporarypassword"),
            "CameraAgent owner sign-in redirected to an unexpected location")

    status, _, body = client.request(
        "GET", "/api/internal/owner-bootstrap/status", step="owner bootstrap status", retry_transient=True,
    )
    require(status == 200, f"CameraAgent owner bootstrap status returned HTTP {status}")
    bootstrap = _parse_json_object(body, "CameraAgent owner bootstrap status returned malformed JSON")
    bootstrap_state = bootstrap.get("state")
    change_required = bootstrap.get("passwordChangeRequired")
    require(isinstance(bootstrap_state, str) and isinstance(change_required, bool),
            "CameraAgent owner bootstrap status had an invalid payload")
    active_password = password
    if bootstrap_state in ("owner-password-change-required", "owner-temporary-password") or change_required:
        require(allow_password_replacement,
                "CameraAgent unexpectedly requested temporary password replacement after restart")
        status, _, body = client.request(
            "GET", "/Account/ReplaceTemporaryPassword", step="password replacement page", retry_transient=True,
        )
        require(status == 200, f"CameraAgent password replacement page returned HTTP {status}")
        replace_token = _extract_antiforgery_token(body, "CameraAgent password replacement page")
        replacement_password = _generate_owner_password("R2!", exclude=password)
        replace_form = urlencode({
            "__RequestVerificationToken": replace_token,
            "Input.CurrentPassword": password,
            "Input.NewPassword": replacement_password,
            "Input.ConfirmPassword": replacement_password,
            "_handler": "replace-temporary-password",
        }).encode("utf-8")
        status, headers, _ = client.request(
            "POST", "/Account/ReplaceTemporaryPassword", body=replace_form,
            content_type="application/x-www-form-urlencoded", step="password replacement", retry_transient=False,
        )
        require(status in (302, 303), f"CameraAgent password replacement failed (HTTP {status})")
        replace_redirect = _validate_local_redirect(
            headers.get("Location"), host, port, "CameraAgent password replacement returned an invalid redirect",
        )
        require(replace_redirect == "/", "CameraAgent password replacement did not redirect to the root page")

        status, _, body = client.request(
            "GET", "/api/internal/owner-bootstrap/status",
            step="post-replacement bootstrap status", retry_transient=True,
        )
        require(status == 200, f"CameraAgent post-replacement bootstrap status returned HTTP {status}")
        bootstrap = _parse_json_object(body, "CameraAgent post-replacement bootstrap status returned malformed JSON")
        require(bootstrap.get("state") == "owner-ready" and bootstrap.get("passwordChangeRequired") is False,
                "CameraAgent owner did not reach owner-ready after temporary password replacement")
        active_password = replacement_password
    else:
        require(bootstrap_state == "owner-ready" and change_required is False,
                "CameraAgent owner bootstrap state does not allow schedule operations")
    return active_password


def _refresh_antiforgery_token(client):
    status, _, body = client.request("GET", "/Account/Login", step="antiforgery refresh", retry_transient=True)
    require(status == 200, f"CameraAgent antiforgery refresh returned HTTP {status}")
    return _extract_antiforgery_token(body, "CameraAgent antiforgery refresh")


def _read_schedule_state(client, *, step="schedule read"):
    status, _, body = client.request("GET", "/api/v1/operations/schedule", step=step, retry_transient=True)
    require(status == 200, f"CameraAgent {step} returned HTTP {status}")
    schedule_state = _parse_json_object(body, f"CameraAgent {step} returned malformed JSON")
    state_version = schedule_state.get("stateVersion")
    require(type(state_version) is int and state_version >= 0,
            f"CameraAgent {step} reported an invalid stateVersion")
    file_sha_raw = schedule_state.get("fileConfigurationProfileSha256")
    require(isinstance(file_sha_raw, str) and HASH.fullmatch(file_sha_raw.lower()) is not None,
            f"CameraAgent {step} omitted a valid fileConfigurationProfileSha256")
    active = schedule_state.get("activeRevision")
    require(
        isinstance(active, dict)
        and isinstance(active.get("revisionId"), str)
        and 0 < len(active["revisionId"]) <= 128
        and isinstance(active.get("profileSha256"), str)
        and HASH.fullmatch(active["profileSha256"].lower()) is not None,
        f"CameraAgent {step} reported an invalid activeRevision",
    )
    pending = schedule_state.get("pendingRevision")
    require(pending is None or isinstance(pending, dict),
            f"CameraAgent {step} reported an invalid pendingRevision")
    return schedule_state, state_version, file_sha_raw.lower(), active, pending


def _read_rig_catalog(client, *, step="rig profiles read"):
    status, _, body = client.request("GET", "/api/v1/operations/rig-profiles/", step=step, retry_transient=True)
    require(status == 200, f"CameraAgent {step} returned HTTP {status}")
    catalog = _parse_json_object(body, f"CameraAgent {step} returned malformed JSON")
    selection = catalog.get("selection")
    require(isinstance(selection, dict) and type(selection.get("version")) is int and selection["version"] >= 0,
            f"CameraAgent {step} reported an invalid selection")
    return catalog, selection


def _read_centered_owners(admissions_db):
    if admissions_db is None:
        return None
    path = Path(admissions_db)
    if not path.is_file():
        return None
    try:
        return read_sql(path, """
            SELECT agent_id, camera_id, attachment_id, profile_identity, device_identity, active_flag
            FROM centered_acquisition_owners
            """)
    except sqlite3.OperationalError:
        return None


def _reconcile_named_rig(client, fixture_config, expected, active, state_version, antiforgery_token):
    active_eq = _extract_profile_equipment(active["profile"], "active schedule revision profile")
    require(expected["horizonObstruction"] == active_eq["horizonObstruction"],
            "camera fixture changes horizonObstruction, which is not supported by automated rig staging")

    # 1. Clear the pending file-draft schedule revision so named-rig staging is permitted.
    clear_payload = encode({
        "profile": active["profile"],
        "basisRevisionId": active["revisionId"],
        "expectedVersion": state_version,
        "reason": "Clear pending file draft before staging qualification rig",
    }).encode("utf-8")
    status, _, body = client.request(
        "POST",
        "/api/v1/operations/schedule/stage",
        body=clear_payload,
        content_type="application/json",
        extra_headers={
            "RequestVerificationToken": antiforgery_token,
            "Idempotency-Key": f"qual-clear-draft-{uuid.uuid4().hex}",
        },
        step="clear pending file draft",
        retry_transient=False,
    )
    require(status == 200, f"CameraAgent clearing pending schedule draft failed (HTTP {status})")
    cleared = _parse_json_object(body, "CameraAgent clearing pending schedule draft returned malformed JSON")
    require(cleared.get("pendingRevision") is None,
            "CameraAgent retained a pending schedule revision before named-rig staging")

    # 2. Read named-rig selection and ensure no pending rig or runtime failure exists.
    catalog, selection = _read_rig_catalog(client, step="rig profiles read before staging")
    require(selection.get("pendingRevisionId") is None,
            "CameraAgent already has an unexpected pending named rig before fixture staging")
    require(not catalog.get("pendingRuntimeFailure"),
            "CameraAgent reported a pending named-rig runtime failure before fixture staging")
    require(not catalog.get("activeRuntimeFailure"),
            "CameraAgent reported an active named-rig runtime failure before fixture staging")
    rig_version = selection["version"]

    # 3. Create named rig profile and equipment revisions matching the supplied fixture.
    tag = uuid.uuid4().hex[:12]
    rig_headers = {"RequestVerificationToken": antiforgery_token}

    status, _, body = client.request(
        "POST",
        "/api/v1/operations/rig-profiles/profiles",
        body=encode({"profileId": None, "displayName": f"Qualification rig {tag}"}).encode("utf-8"),
        content_type="application/json",
        extra_headers=rig_headers,
        step="rig profile creation",
        retry_transient=False,
    )
    require(status == 200, f"CameraAgent rig profile creation failed (HTTP {status})")
    profile_id = _parse_json_object(body, "CameraAgent rig profile creation returned malformed JSON").get("profileId")
    require(isinstance(profile_id, str) and bool(profile_id), "CameraAgent rig profile creation omitted profileId")

    rig = fixture_config["rig"]
    camera_definition = {
        "module": fixture_config["module"],
        "sensor": _encode_sensor_for_equipment_api(rig["sensor"]),
        "readout": _encode_readout_for_equipment_api(rig.get("readout")),
    }
    equipment_specs = (
        ("camera", f"Qualification camera {tag}", camera_definition),
        ("optics", f"Qualification optics {tag}", _encode_optics_for_equipment_api(rig["optics"])),
        ("mount", f"Qualification mount {tag}", rig["orientation"]),
    )
    equipment_revisions = {}
    for kind, display_name, definition in equipment_specs:
        status, _, body = client.request(
            "POST",
            "/api/v1/operations/rig-profiles/equipment",
            body=encode({
                "definitionId": None,
                "kind": kind,
                "displayName": display_name,
                "definition": definition,
            }).encode("utf-8"),
            content_type="application/json",
            extra_headers=rig_headers,
            step=f"{kind} equipment save",
            retry_transient=False,
        )
        require(status == 200, f"CameraAgent {kind} equipment save failed (HTTP {status})")
        rev_id = _parse_json_object(body, f"CameraAgent {kind} equipment save returned malformed JSON").get("revisionId")
        require(isinstance(rev_id, str) and bool(rev_id), f"CameraAgent {kind} equipment save omitted revisionId")
        equipment_revisions[kind] = rev_id

    status, _, body = client.request(
        "POST",
        "/api/v1/operations/rig-profiles/compose",
        body=encode({
            "profileId": profile_id,
            "cameraRevisionId": equipment_revisions["camera"],
            "opticsRevisionId": equipment_revisions["optics"],
            "mountRevisionId": equipment_revisions["mount"],
        }).encode("utf-8"),
        content_type="application/json",
        extra_headers=rig_headers,
        step="rig composition",
        retry_transient=False,
    )
    require(status == 200, f"CameraAgent rig composition failed (HTTP {status})")
    rig_revision_id = _parse_json_object(body, "CameraAgent rig composition returned malformed JSON").get("revisionId")
    require(isinstance(rig_revision_id, str) and bool(rig_revision_id),
            "CameraAgent rig composition omitted revisionId")

    # 4. Preview and stage the composed rig revision.
    status, _, body = client.request(
        "GET",
        f"/api/v1/operations/rig-profiles/preview/{rig_revision_id}",
        step="rig preview",
        retry_transient=True,
    )
    require(status == 200, f"CameraAgent rig preview failed (HTTP {status})")
    preview = _parse_json_object(body, "CameraAgent rig preview returned malformed JSON")
    require(preview.get("valid") is True and preview.get("failure") is None,
            f"CameraAgent rig preview rejected the fixture rig ({preview.get('failure')})")
    expected_schedule_id = preview.get("scheduleRevisionId")
    expected_schedule_sha = preview.get("scheduleProfileSha256")
    require(isinstance(expected_schedule_id, str) and bool(expected_schedule_id)
            and isinstance(expected_schedule_sha, str) and HASH.fullmatch(expected_schedule_sha.lower()) is not None,
            "CameraAgent rig preview omitted expected schedule identity")

    status, _, body = client.request(
        "POST",
        "/api/v1/operations/rig-profiles/stage",
        body=encode({
            "revisionId": rig_revision_id,
            "expectedVersion": rig_version,
            "acknowledgeUnvalidated": True,
            "expectedScheduleRevisionId": expected_schedule_id,
            "expectedScheduleProfileSha256": expected_schedule_sha,
        }).encode("utf-8"),
        content_type="application/json",
        extra_headers={
            "RequestVerificationToken": antiforgery_token,
            "Idempotency-Key": f"qual-rig-stage-{uuid.uuid4().hex}",
        },
        step="rig staging",
        retry_transient=False,
    )
    require(status == 200, f"CameraAgent rig staging failed (HTTP {status})")
    receipt = _parse_json_object(body, "CameraAgent rig staging returned malformed JSON")
    require(receipt.get("revisionId") == rig_revision_id and receipt.get("disposition") == "restart_required",
            "CameraAgent rig staging did not return a restart_required receipt for the composed rig")
    return rig_revision_id


def _wait_named_rig_committed(client, rig_revision_id):
    while True:
        catalog, selection = _read_rig_catalog(client, step="post-restart rig verification")
        require(not catalog.get("pendingRuntimeFailure"),
                f"CameraAgent pending rig failed startup reconciliation: {catalog.get('pendingRuntimeFailure')}")
        require(not catalog.get("activeRuntimeFailure"),
                f"CameraAgent active rig reported a runtime failure after restart: {catalog.get('activeRuntimeFailure')}")
        if selection.get("activeRevisionId") == rig_revision_id and selection.get("pendingRevisionId") is None:
            return
        client._sleep_within_deadline("post-restart rig commit")


def _wait_centered_worker_attached(client, admissions_db, expected, verified_id, file_sha, *, prior_attachment_ids=None):
    require(admissions_db is not None, "positive centered worker attachment check requires raw-ingress.db path")
    prior_ids = set(prior_attachment_ids or ())
    while True:
        catalog, selection = _read_rig_catalog(client, step="post-activation rig health")
        require(selection.get("pendingRevisionId") is None,
                "CameraAgent unexpectedly reported a pending named rig after fixture activation")
        require(not catalog.get("pendingRuntimeFailure"),
                f"CameraAgent reported a pending rig runtime failure: {catalog.get('pendingRuntimeFailure')}")
        require(not catalog.get("activeRuntimeFailure"),
                f"CameraAgent reported an active capture runtime failure: {catalog.get('activeRuntimeFailure')}")

        status, _, body = client.request(
            "GET", "/api/v1/operations/summary", step="operations summary", retry_transient=True,
        )
        require(status == 200, f"CameraAgent operations summary returned HTTP {status}")
        summary = _parse_json_object(body, "CameraAgent operations summary returned malformed JSON")
        capture_runtime = summary.get("captureRuntime")
        runtime_val = capture_runtime.get("value") if isinstance(capture_runtime, dict) else None
        configuration = summary.get("configuration")
        config_val = configuration.get("value") if isinstance(configuration, dict) else None
        runtime_ready = (
            isinstance(runtime_val, dict)
            and runtime_val.get("availability") == "Available"
            and isinstance(config_val, dict)
            and config_val.get("isCurrent") is True
            and config_val.get("validationStatus") == "validated"
            and config_val.get("moduleType") == expected["moduleType"]
        )
        summary_agent_id = config_val.get("agentId") if isinstance(config_val, dict) else None

        owners = _read_centered_owners(admissions_db)
        matched_owner = None
        if runtime_ready and owners:
            for row in owners:
                if (
                    row.get("camera_id") == expected["cameraId"]
                    and row.get("active_flag") == 1
                    and isinstance(row.get("device_identity"), str)
                    and bool(row["device_identity"].strip())
                    and isinstance(row.get("attachment_id"), str)
                    and bool(row["attachment_id"].strip())
                    and row["attachment_id"] not in prior_ids
                    and isinstance(row.get("profile_identity"), str)
                    and HASH.fullmatch(row["profile_identity"].lower()) is not None
                    and (not summary_agent_id or row.get("agent_id") == summary_agent_id)
                ):
                    matched_owner = row
                    break
        if matched_owner is not None:
            _, _, verified_file_sha, verified_active, verified_pending = _read_schedule_state(
                client, step="post-attachment schedule check",
            )
            require(verified_file_sha == file_sha and verified_pending is None
                    and verified_active["revisionId"] == verified_id,
                    "CameraAgent schedule drifted before centered worker attachment settled")
            _validate_fixture_revision(verified_active, file_sha, expected, "attached active schedule revision")
            return {
                "agentId": matched_owner["agent_id"],
                "cameraId": matched_owner["camera_id"],
                "attachmentId": matched_owner["attachment_id"],
                "profileIdentity": matched_owner["profile_identity"].lower(),
                "deviceIdentity": matched_owner["device_identity"],
            }
        client._sleep_within_deadline("centered worker attachment")


def activate_camera_fixture(
    port,
    owner_email,
    temporary_password,
    *,
    fixture_config,
    admissions_db,
    restart_host=None,
    host="127.0.0.1",
    deadline=None,
    before_change=None,
):
    expected = _extract_expected_fixture_identity(fixture_config)
    if deadline is None:
        deadline = time.monotonic() + OPERATOR_ACTIVATION_TIMEOUT_SECONDS
    client = _OwnerOperatorClient(host, port, deadline=deadline, before_change=before_change)
    active_password = None
    try:
        # 1. Authenticate as the site owner and complete mandatory password replacement.
        active_password = _authenticate_owner(
            client, client.host, port, owner_email, temporary_password, allow_password_replacement=True,
        )

        # 2. Inspect schedule state and determine whether the installed fixture needs activation.
        _, state_version, file_sha, active, pending = _read_schedule_state(client, step="schedule read")

        if active["profileSha256"].lower() == file_sha:
            require(pending is None, "CameraAgent retained an unexpected pendingRevision alongside an active fixture")
            active_id = _validate_fixture_revision(active, file_sha, expected, "active schedule revision")
            attachment = _wait_centered_worker_attached(client, admissions_db, expected, active_id, file_sha)
            return {
                "revisionId": active_id,
                "profileSha256": file_sha,
                "alreadyActive": True,
                "rigReconciled": False,
                "centeredAttachment": attachment,
            }

        require(isinstance(pending, dict),
                "installed camera fixture is neither active nor staged as a pending schedule revision")
        require(pending.get("source") == "file-draft",
                "pending schedule revision was not staged from the installed camera fixture file")
        target_revision_id = _validate_fixture_revision(pending, file_sha, expected, "pending schedule revision")
        require(target_revision_id != active["revisionId"],
                "pending schedule revision matches the stale active revision identifier")
        target_revision_number = pending.get("revisionNumber")
        require(type(target_revision_number) is int and target_revision_number > 0,
                "pending schedule revision reported an invalid revisionNumber")

        prior_owners = _read_centered_owners(admissions_db) or []
        prior_attachment_ids = {
            row["attachment_id"]
            for row in prior_owners
            if isinstance(row.get("attachment_id"), str) and row["attachment_id"]
        }

        # 3. Obtain a fresh antiforgery token bound to the ready owner session.
        antiforgery_token = _refresh_antiforgery_token(client)

        needs_rig_reconciliation = _equipment_differs(active.get("profile"), expected)
        rig_reconciled = False

        if not needs_rig_reconciliation:
            # 4a. Same visible rig equipment: attempt direct schedule activation first.
            activation_payload = encode({
                "revisionId": target_revision_id,
                "expectedVersion": state_version,
                "reason": "Activate qualification camera fixture",
            }).encode("utf-8")
            status, _, body = client.request(
                "POST",
                "/api/v1/operations/schedule/activate",
                body=activation_payload,
                content_type="application/json",
                extra_headers={
                    "RequestVerificationToken": antiforgery_token,
                    "Idempotency-Key": f"qual-fixture-activate-{uuid.uuid4().hex}",
                },
                step="schedule activation",
                retry_transient=False,
            )
            if status == 409 and restart_host is not None:
                # Module options (redacted in GET /schedule) may differ from the active named rig.
                _, current_version, current_file_sha, current_active, current_pending = _read_schedule_state(
                    client, step="post-conflict schedule read",
                )
                if (
                    current_version == state_version
                    and current_file_sha == file_sha
                    and isinstance(current_pending, dict)
                    and current_pending.get("revisionId") == target_revision_id
                ):
                    active = current_active
                    needs_rig_reconciliation = True
                else:
                    raise QualificationError("CameraAgent schedule activation failed (HTTP 409)")
            else:
                require(status == 200, f"CameraAgent schedule activation failed (HTTP {status})")
                activated = _parse_json_object(body, "CameraAgent schedule activation returned malformed JSON")
                require(activated.get("pendingRevision") is None,
                        "CameraAgent schedule activation left a pending revision active")
                activated_id = _validate_fixture_revision(
                    activated.get("activeRevision"), file_sha, expected, "activated schedule revision",
                )
                require(activated_id == target_revision_id,
                        "CameraAgent schedule activation activated an unexpected revision")

        if needs_rig_reconciliation:
            # 4b. Cross-rig fixture: stage named rig matching fixture equipment, restart, verify commit, then apply fixture schedule.
            require(callable(restart_host),
                    "CameraAgent fixture changes rig equipment and requires a supported container restart")
            rig_revision_id = _reconcile_named_rig(
                client, fixture_config, expected, active, state_version, antiforgery_token,
            )
            restart_host()
            client = _OwnerOperatorClient(host, port, deadline=deadline, before_change=before_change)
            _authenticate_owner(
                client, client.host, port, owner_email, active_password, allow_password_replacement=False,
            )
            _wait_named_rig_committed(client, rig_revision_id)
            rig_reconciled = True

            _, post_version, post_file_sha, post_active, post_pending = _read_schedule_state(
                client, step="post-restart schedule read",
            )
            require(post_file_sha == file_sha,
                    "CameraAgent file configuration digest changed across named-rig restart")
            if post_active["profileSha256"].lower() != file_sha or post_pending is not None:
                post_active_number = post_active.get("revisionNumber")
                require(type(post_active_number) is int and post_active_number > 0,
                        "CameraAgent post-restart activeRevision reported an invalid revisionNumber")
                require(target_revision_number != post_active_number,
                        "CameraAgent post-restart schedule revision number collided with the fixture draft")
                route = (
                    "/api/v1/operations/schedule/rollback"
                    if target_revision_number < post_active_number
                    else "/api/v1/operations/schedule/activate"
                )
                antiforgery_token = _refresh_antiforgery_token(client)
                apply_payload = encode({
                    "revisionId": target_revision_id,
                    "expectedVersion": post_version,
                    "reason": "Activate qualification camera fixture",
                }).encode("utf-8")
                status, _, body = client.request(
                    "POST",
                    route,
                    body=apply_payload,
                    content_type="application/json",
                    extra_headers={
                        "RequestVerificationToken": antiforgery_token,
                        "Idempotency-Key": f"qual-fixture-apply-{uuid.uuid4().hex}",
                    },
                    step="post-restart schedule activation",
                    retry_transient=False,
                )
                require(status == 200, f"CameraAgent post-restart schedule activation failed (HTTP {status})")
                applied = _parse_json_object(
                    body, "CameraAgent post-restart schedule activation returned malformed JSON",
                )
                require(applied.get("pendingRevision") is None,
                        "CameraAgent post-restart schedule activation left a pending revision active")
                applied_id = _validate_fixture_revision(
                    applied.get("activeRevision"), file_sha, expected, "post-restart activated schedule revision",
                )
                require(applied_id == target_revision_id,
                        "CameraAgent post-restart schedule activation activated an unexpected revision")

        # 5. Re-read schedule state to confirm durable activation settled.
        _, _, verified_file_sha, verified_active, verified_pending = _read_schedule_state(
            client, step="post-activation schedule read",
        )
        require(verified_file_sha == file_sha,
                "CameraAgent file configuration digest changed during schedule activation")
        require(verified_pending is None,
                "CameraAgent still reports a pending schedule revision after activation")
        verified_id = _validate_fixture_revision(
            verified_active, file_sha, expected, "verified active schedule revision",
        )
        require(verified_id == target_revision_id,
                "CameraAgent active schedule revision does not match the activated fixture")

        # 6. Wait for positive centered worker attachment before returning to first-resume.
        attachment = _wait_centered_worker_attached(
            client, admissions_db, expected, verified_id, file_sha, prior_attachment_ids=prior_attachment_ids,
        )
        return {
            "revisionId": verified_id,
            "profileSha256": file_sha,
            "alreadyActive": False,
            "rigReconciled": rig_reconciled,
            "centeredAttachment": attachment,
        }
    finally:
        active_password = None


def install_release(args, runner, docker, root, arch, instance, invocation, *, prepare_held=None, profiling=None):
    require((prepare_held is None) == (profiling is None), "profiling requires both checks and held setup")
    install, release, catalog, source = verified_release(args.release_dir, runner, arch, root,
                                                         pre_beta_unattested=args.pre_beta_unattested,
                                                         release_tag=args.release_tag)
    if prepare_held is not None:
        require(source["checksumsSha256"] == args.expect_checksums_sha256, "profiling package changed before install")
        profiling.staged(root, install, release, catalog, source)
    port = free_port()
    common = ["--instance-id", instance, "--product-root", str(root / "p"), "--json"]
    log = root / "installer.log"
    if args.pre_beta_unattested:
        create_file(log, PRE_BETA_NOTICE + "\n")
    archive = Archive(args.archive_profile, root) if args.archive_profile else None
    temporary_password = _generate_owner_password("Q1!")
    with _private_password_file(root, temporary_password) as password_file:
        if profiling is not None:
            profiling.verify()
        installer(runner, docker, install, ["install", *common, "--release", str(release),
                  "--catalog-bundle", str(catalog), "--friendly-name", "Silo Qualification",
                  "--owner-email", OWNER_EMAIL, "--bind-address", "127.0.0.1",
                  "--port", str(port), "--latitude", "0", "--longitude", "0", "--elevation", "0",
                  "--time-zone", "Etc/UTC", "--password-file", str(password_file), "--storage-layout", "silo",
                  *(archive.flags() if archive else [])], log)
    state = {"instance": instance, "port": port, "source": source, "invocation": invocation,
             "bootId": BOOT_ID.read_text().strip(), "appImageId": None}
    agent, container, silo, image = installed_agent(root, docker, arch, state)
    state["appImageId"] = image
    require(not agent.sample(), "installed CameraAgent published before authorized resume")
    app = installed_application(docker)
    if args.phase == "campaign" or args.pre_beta_unattested or is_commit(args.release_tag):
        source["installation"] = campaign_installation(release, install, source, docker, app, container, silo, arch)
        if args.phase == "campaign" and arch == "arm64":
            source["installation"]["nvme"] = nvme_backed(root, runner)
    instance_root = root / "p" / "cameraagents" / state["instance"]
    source.update(installed_camera_fixture(args.camera_config, instance_root, docker, app,
                                           prepare_capture=args.phase in ("campaign", "arm"),
                                           profiling=profiling))
    if prepare_held is not None:
        prepare_held(instance_root, app, source)
    if archive:
        archive.configure(instance_root)
    started = time.monotonic()
    if profiling is not None:
        profiling.verify()
    docker.run("container", "start", app)
    lifecycle = retry(agent.ready, 120, "installed CameraAgent did not become ready with the campaign fixture")
    if args.phase == "campaign":
        require(lifecycle["inForce"] and not lifecycle["resumed"],
                "installed CameraAgent did not retain its first-boot pause")
    wait_healthy(docker, app, 120, "installed CameraAgent did not become healthy before fixture activation")
    activation_deadline = time.monotonic() + OPERATOR_ACTIVATION_TIMEOUT_SECONDS
    if isinstance(getattr(runner, "deadline", None), (int, float)):
        activation_deadline = min(activation_deadline, runner.deadline)
    staged_fixture_path = instance_root / FIXTURE_CAMERA_FILE
    if profiling is not None:
        # Require the staged file at each use, and consume only the pinned bytes.
        fixture_config = json.loads(profiling.camera_bytes)
    elif staged_fixture_path.is_file():
        fixture_config = json.loads(private(canonical(staged_fixture_path), directory=False).read_text())
    elif Path(args.camera_config).is_file():
        fixture_config = json.loads(canonical(args.camera_config).read_text())
    else:
        fixture_config = None

    def _remaining_restart_budget():
        remaining = activation_deadline - time.monotonic()
        require(remaining > 0, "installed CameraAgent named-rig restart deadline elapsed")
        return remaining

    def _ready_within_activation_deadline():
        _remaining_restart_budget()
        if isinstance(agent, Agent):
            return agent.ready(deadline=activation_deadline)
        return agent.ready()

    def restart_installed_agent():
        try:
            inspect_budget = min(30.0, _remaining_restart_budget())
            require(docker.owns("container", docker.inspect("container", app, seconds=inspect_budget)),
                    "CameraAgent ownership changed before named-rig restart")

            if profiling is not None:
                profiling.verify()
            stop_budget = min(60.0, _remaining_restart_budget())
            docker.run("container", "stop", "-t", str(max(0, int(stop_budget))), app, seconds=stop_budget)

            if profiling is not None:
                profiling.verify()
            start_budget = min(30.0, _remaining_restart_budget())
            docker.run("container", "start", app, seconds=start_budget)

            ready_budget = min(120.0, _remaining_restart_budget())
            restarted = retry(_ready_within_activation_deadline, ready_budget,
                              "installed CameraAgent did not become ready after named-rig restart")
            _remaining_restart_budget()
            if args.phase == "campaign":
                require(restarted["inForce"] and not restarted["resumed"],
                        "installed CameraAgent did not retain its first-boot pause after named-rig restart")

            healthy_budget = min(120.0, _remaining_restart_budget())
            wait_healthy(docker, app, healthy_budget,
                         "installed CameraAgent did not become healthy after named-rig restart")
            _remaining_restart_budget()
        except subprocess.TimeoutExpired:
            raise QualificationError("installed CameraAgent named-rig restart deadline elapsed") from None

    if profiling is not None:
        profiling.verify()
    activate_camera_fixture(
        port,
        OWNER_EMAIL,
        temporary_password,
        fixture_config=fixture_config,
        admissions_db=agent.admissions,
        restart_host=restart_installed_agent,
        deadline=activation_deadline,
        **({"before_change": profiling.verify} if profiling is not None else {}),
    )
    temporary_password = None
    retry(agent.ready, 30, "installed CameraAgent did not remain ready after fixture activation")
    wait_healthy(docker, app, 120, "installed CameraAgent did not remain healthy before first-resume")
    if profiling is not None:
        profiling.verify()
    installer(runner, docker, install, ["first-resume", *common], log)
    create_file(root / "state.json", encode(state))
    return agent, container, started, silo, image, state, app, archive


def deployment_paths(root, instance):
    return root / "p" / "cameraagents" / instance


def release_installer(root, arch):
    return root / "release" / ("hvo-sky-install-linux-x64" if arch == "amd64" else "hvo-sky-install-linux-arm64")


def compare_restore_route(profile, runner, evidence, docker, app):
    host = urlsplit(profile["endpoint"]).hostname
    identity = docker.inspect("container", app)
    pid = identity["State"]["Pid"]
    require(docker.owns("container", identity) and type(pid) is int and pid > 0,
            "same-route TCP requires the running disposable CameraAgent")
    addresses = {ipaddress.ip_address(row.split()[0]) for row in
                 docker.run("exec", app, "getent", "ahosts", host).splitlines() if row.strip()}
    require(len(addresses) == 1, "same-route TCP needs one unambiguous archive IP as resolved by CameraAgent")
    address = str(addresses.pop())
    iperf = shutil.which("iperf3")
    require(iperf, "same-route TCP requires iperf3 on the qualification host")
    namespace = ["nsenter", "--target", str(pid), "--net"]
    if os.geteuid() != 0:
        namespace = ["sudo", "-n", *namespace, "--setuid", str(os.getuid()), "--setgid", str(os.getgid())]
    data = json.loads(runner.run([*namespace, "--", iperf, "--client", address, "--reverse", "--time", "15",
                                  "--json"], seconds=30))
    connections = data["start"]["connected"]
    require(data["start"]["test_start"]["reverse"] == 1 and connections and
            all(ipaddress.ip_address(stream["remote_host"]) == ipaddress.ip_address(address) for stream in connections),
            "same-route TCP did not measure a download from the archive address")
    bits = data["end"]["sum_received"]["bits_per_second"]
    require(type(bits) in (int, float) and 0 < bits < 10**12, "same-route TCP did not report a measured download")
    result = round(bits / 1e6, 3)
    require(result > 0, "same-route TCP measurement rounded to zero Mbps")
    evidence.write({"kind": "measurement", "check": "same-route-tcp", "mbps": result,
                    "clientNamespace": "cameraagent", "archiveAddress": address,
                    "clientAddresses": sorted({stream["local_host"] for stream in connections})})
    return result


def raw_publication_cursor(agent):
    rows = read_sql(agent.catalog, """
        SELECT generation, sequence, record_index AS ordinal FROM publications
        WHERE state = 'visible' AND revision_id = 'raw-1'
        ORDER BY generation DESC, sequence DESC, record_index DESC LIMIT 1
        """)
    return (rows[0]["generation"], rows[0]["sequence"], rows[0]["ordinal"]) if rows else (0, 0, -1)


def last_committed_admission(agent):
    rows = read_sql(agent.admissions, """
        SELECT raw_capture_row_id AS cursor, committed_unix_ms AS committedMs
        FROM raw_captures WHERE state = 'committed' ORDER BY raw_capture_row_id DESC LIMIT 1
        """)
    require(rows, "capture boundary has no preceding committed admission")
    return rows[0]


def spooled_admission(agent, boundary, scenario, stop_started_ms):
    def unpublished():
        rows = read_sql(agent.admissions, """
            SELECT raw.raw_capture_row_id AS cursor, replace(raw.capture_id, '-', '') AS capture,
                   raw.committed_unix_ms AS committedMs
            FROM silo_raw_admissions pending JOIN raw_captures raw USING(raw_capture_row_id)
            WHERE raw.state = 'committed' AND raw.raw_capture_row_id > ? AND raw.committed_unix_ms >= ?
            ORDER BY raw.raw_capture_row_id
            """, (boundary["cursor"], stop_started_ms))
        for row in rows:
            # A publication can become visible during a graceful stop before its spool row is cleared.
            if not read_sql(agent.catalog, """
                SELECT 1 FROM publications WHERE group_id = ? AND revision_id = 'raw-1' AND state = 'visible'
                """, (row["capture"],)):
                return row
        return None

    return retry(unpublished, 60, f"no new committed spool admission during {scenario}")


def verify_capture_continuity(agent, boundary, cursor, scenario, *, admitted=None):
    if admitted is None:
        admitted = retry(lambda: next((row for row in admissions(agent.admissions, boundary["cursor"])
                                       if row["state"] == "committed"), None),
                         60, f"no new committed admission after {scenario}")

    def published():
        nonlocal cursor
        for row in agent.sample(cursor):
            cursor = row["generation"], row["sequence"], row["ordinal"]
            if row["revisionId"] == "raw-1" and row["groupId"] == admitted["capture"]:
                return row
        return None

    row = retry(published, 60, f"no new raw publication for the committed admission after {scenario}")
    verify_publication(agent.s3, row)
    return round(max(0, admitted["committedMs"] - boundary["committedMs"]) / 1000, 3)


def switchover(agent, docker, app, evidence, witness):
    owner = str(uuid.uuid4())
    require(docker.owns("container", docker.inspect("container", app)), "CameraAgent ownership changed")
    started = time.monotonic()
    status, body = agent.api(LIFECYCLE + "/pause", method="POST",
                              payload={"operationId": owner, "ownerOperationId": owner,
                                       "reason": "disposable qualification switchover"}, bounded=120)
    require(status == 200, "capture did not durably pause")
    paused = json.loads(body)["version"]
    boundary = last_committed_admission(agent)
    raw_cut = boundary["cursor"]
    drained = time.monotonic()
    docker.run("container", "stop", app, seconds=60)
    require(not docker.inspect("container", app)["State"]["Running"], "previous capture process is still running")
    require(last_committed_admission(agent)["cursor"] == raw_cut,
            "another exposure was admitted after the durable pause")
    docker.run("container", "start", app)
    retry(agent.ready, 120, "candidate CameraAgent did not become queryable")
    require(last_committed_admission(agent)["cursor"] == raw_cut, "another writer admitted while the durable pause held")
    ready = time.monotonic()
    group_cursor = raw_publication_cursor(agent)
    status, _ = agent.api(LIFECYCLE + "/resume", method="POST", payload={
        "operationId": str(uuid.uuid4()), "ownerOperationId": owner, "expectedVersion": paused}, bounded=15)
    require(status == 200, "the paused writer did not resume")
    resumed = time.monotonic()
    verify_publication(agent.s3, witness)
    gap = verify_capture_continuity(agent, boundary, group_cursor, "switchover")
    metrics = {"switchoverSeconds": gap, "drainSeconds": drained - started, "switchoverReadySeconds": ready - drained,
               "resumeSeconds": resumed - ready, "attendedSwitchoverSeconds": time.monotonic() - started}
    metrics = {key: round(value, 3) for key, value in metrics.items()}
    evidence.write({"kind": "check", "check": "switchover", "result": "pass", "captureGapSeconds": gap,
                    "boundaryAdmissionRowId": raw_cut, "boundaryRawPublicationPosition": group_cursor, **metrics})
    return metrics


def restart_writer(docker, app, agent):
    require(docker.owns("container", docker.inspect("container", app)), "CameraAgent ownership changed")
    docker.run("container", "restart", app, seconds=60)
    retry(agent.ready, 90, "CameraAgent did not recover between restore pages")


def semantic_readiness(agent, docker, app, root, state, evidence):
    path = deployment_paths(root, state["instance"]) / "config/secrets/CameraAgent__Silo__SecretKey"
    secret = private(canonical(path), directory=False).read_text()
    require(docker.owns("container", docker.inspect("container", app)), "CameraAgent ownership changed")
    docker.run("container", "stop", app, seconds=60)
    try:
        cursor = read_sql(agent.admissions, "SELECT MAX(raw_capture_row_id) AS cursor FROM raw_captures")[0]["cursor"]
        path.write_text(secrets.token_hex(32))
        docker.run("container", "start", app)
        def refused():
            alive = agent.api("/alive", bounded=3)[0]
            health, body = agent.api("/health", bounded=3)
            return alive == 200 and health == 503 and any(
                check["name"] == "silo-storage" and check["status"] == "Unhealthy"
                for check in json.loads(body)["checks"])
        retry(refused, 90, "Silo refusal did not register as a semantic readiness failure")
        require(not admissions(agent.admissions, cursor), "a writer admitted work with a refused Silo binding")
    finally:
        docker.run("container", "stop", app, seconds=60)
        path.write_text(secret)
        docker.run("container", "start", app)
    retry(lambda: admissions(agent.admissions, cursor), 90, "capture did not recover after restoring the writer credential")
    evidence.write({"kind": "check", "check": "semantic-readiness", "result": "pass"})


def replace_silo(agent, docker, container, root, state, arch, witness, evidence, cadence):
    instance = deployment_paths(root, state["instance"])
    compose = instance / "config/compose"
    model = compose / "compose.yml"
    env = compose / "instance.env"
    require(canonical(model).is_file() and canonical(env).is_file(), "installer Compose assets are absent")
    require(docker.owns("container", docker.inspect("container", container)), "Silo ownership changed")
    # Start near the next expected commit to minimize the time spent holding Silo stopped.
    previous = last_committed_admission(agent)
    since_commit = max(0, unix_ms() - previous["committedMs"]) / 1000
    time.sleep(max(0, cadence - 2 - since_commit))
    boundary, cursor = last_committed_admission(agent), raw_publication_cursor(agent)
    started = time.monotonic()
    stop_started_ms = unix_ms()
    docker.run("container", "stop", container, seconds=60)
    spool_wait_started = time.monotonic()
    spooled = spooled_admission(agent, boundary, "Silo replacement", stop_started_ms)
    spool_wait = time.monotonic() - spool_wait_started
    docker.run("container", "rm", container)
    docker.run("compose", "--project-name", docker.project, "--env-file", str(env), "--file", str(model),
               "up", "--detach", "--no-deps", "silo", seconds=60)
    restarted, new_id, _, _ = installed_agent(root, docker, arch, state)
    require(new_id != container, "Silo replacement did not create a different container")
    recovery_deadline = time.monotonic() + 45
    wait_store(restarted.s3.host, restarted.s3.port, deadline=recovery_deadline, s3=restarted.s3)
    verify_publication(restarted.s3, witness, recovery_deadline=recovery_deadline)
    outage = time.monotonic() - started
    gap = verify_capture_continuity(restarted, boundary, cursor, "Silo replacement", admitted=spooled)
    metrics = {"replacementSeconds": round(outage - spool_wait, 3),
               "replacementSpoolAdmissionWaitSeconds": round(spool_wait, 3), "replacementCaptureGapSeconds": gap}
    evidence.write({"kind": "check", "check": "retained-volume-replacement", "result": "pass",
                    "outageSeconds": round(outage, 3), "captureGapSeconds": gap, **metrics,
                    "boundaryAdmissionRowId": boundary["cursor"], "boundaryRawPublicationPosition": cursor})
    return restarted, new_id, metrics


def wait_store(host, port, *, deadline=None, s3=None):
    if deadline is None:
        deadline = time.monotonic() + 45

    def ready():
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return False
        client = http.client.HTTPConnection(host, port, timeout=min(2, remaining))
        try:
            client.request("GET", "/minio/health/ready")
            return client.getresponse().status == 200
        finally:
            client.close()
    retry(ready, deadline - time.monotonic(), "stock Silo did not reach readiness")
    # A restarting process can pass /health/ready before IAM is ready for the installed writer.
    if s3 is not None:
        def authenticated_ready():
            remaining = deadline - time.monotonic()
            return remaining > 0 and s3.bucket_ready(min(2, remaining))

        retry(authenticated_ready, deadline - time.monotonic(), "stock Silo did not reach authenticated bucket readiness")


def wait_healthy(docker, container, seconds=120, message="installed CameraAgent did not become healthy"):
    deadline = time.monotonic() + seconds
    while True:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise QualificationError(message)
        try:
            item = docker.inspect("container", container, seconds=min(30, remaining))
        except (OSError, http.client.HTTPException, subprocess.TimeoutExpired):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise QualificationError(message)
            time.sleep(min(0.2, remaining))
            continue
        if time.monotonic() > deadline:
            raise QualificationError(message)
        state = item.get("State") if isinstance(item, dict) else None
        require(isinstance(state, dict), f"{message} (missing container state)")
        paused = state.get("Paused")
        require(paused is None or isinstance(paused, bool), f"{message} (invalid container paused state)")
        restarting = state.get("Restarting")
        require(restarting is None or isinstance(restarting, bool), f"{message} (invalid container restarting state)")
        container_status = state.get("Status")
        require(container_status is None or isinstance(container_status, str), f"{message} (invalid container status)")
        if paused is True or container_status == "paused":
            raise QualificationError(f"{message} (container is paused)")
        if restarting is True or container_status == "restarting":
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise QualificationError(message)
            time.sleep(min(0.2, remaining))
            continue
        require(state.get("Running") is True, f"{message} (container is not running)")
        if container_status is not None:
            require(container_status == "running", f"{message} (container status is {container_status})")
        pid = state.get("Pid")
        if pid is not None:
            require(isinstance(pid, int) and not isinstance(pid, bool) and pid >= 0,
                    f"{message} (invalid container pid)")
            if pid == 0:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise QualificationError(message)
                time.sleep(min(0.2, remaining))
                continue
        health = state.get("Health")
        if health is None:
            return
        require(isinstance(health, dict), f"{message} (invalid container health state)")
        status = health.get("Status")
        if status in ("healthy", "none"):
            return
        if status == "unhealthy":
            raise QualificationError(f"{message} (unhealthy)")
        if status != "starting":
            raise QualificationError(f"{message} (unexpected health status)")
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise QualificationError(message)
        time.sleep(min(0.2, remaining))


def replacement_restore(runner, docker, root, arch, state, agent, audit, evidence):
    source = root / "p"
    workspace = root / "replacement"
    target = workspace / "p"
    workspace.mkdir()
    target.mkdir()
    witnesses = root / "recovery-witnesses"
    witnesses.mkdir()
    instance = state["instance"]
    executable = release_installer(root, arch)
    log = root / "installer.log"
    def call(command, product, *flags):
        return installer(runner, docker, executable,
                         [command, "--instance-id", instance, "--product-root", str(product), "--json", *flags],
                         log, read=True)

    source_instance = deployment_paths(root, instance)
    fixture_source = private(canonical(source_instance / FIXTURE_CAMERA_FILE), directory=False)
    fixture_copy = workspace / "camera.json"
    create_file(fixture_copy, fixture_source.read_text())
    require(digest(fixture_copy) == state["source"]["cameraFixtureSha256"], "campaign camera fixture changed before backup")
    app = installed_application(docker)
    require(docker.owns("container", docker.inspect("container", app)), "CameraAgent ownership changed before backup")
    # KeyPerFile loads at startup, and backup verifies the live installer configuration
    # before taking its own pause.
    setting = installed_camera_setting(source_instance, FIXTURE_CAMERA_PATH)
    docker.run("container", "stop", app, seconds=60)
    write_camera_path(setting, INSTALLER_CAMERA_PATH)
    docker.run("container", "start", app)
    retry(agent.ready, 120, "primary did not become ready with the installer configuration before backup")
    wait_healthy(docker, app, 120, "primary did not become healthy with the installer configuration before backup")
    sealed = call("backup", source)
    app = installed_application(docker)
    installed_camera_fixture(fixture_copy, source_instance, docker, app)
    docker.run("container", "start", app)
    retry(agent.ready, 120, "primary did not regain readiness with the campaign fixture after backup")
    wait_healthy(docker, app, 120, "primary did not become healthy with the campaign fixture after backup")
    backup = sealed["backup"]
    require(SAFE_FILE.fullmatch(backup["archive"]) is not None and backup["archive"].endswith(".tar.gz"),
            "backup did not report a safe sealed archive name")
    relative = Path("backups") / backup["archive"]
    archive = canonical(source / relative)
    receipt = canonical(archive.with_name(archive.name + ".json"))
    require(archive == canonical(backup["path"]) and digest(archive) == backup["archiveSha256"],
            "sealed backup bytes differ from the reported SHA-256")
    receipts = [re.search(r"Keep receipt SHA-256 ([0-9a-f]{64})", warning["message"])
                for warning in sealed.get("warnings") or [] if warning["code"] == "silo-backup-receipt"]
    require(len(receipts) == 1 and receipts[0] and digest(receipt) == receipts[0][1],
            "backup receipt does not match its reported SHA-256")
    receipt_hash = receipts[0][1]
    backup_flags = ["--backup", backup["archive"], "--receipt-sha256", receipt_hash]
    authenticated = call("silo-verify-backup", source, *backup_flags)
    require(authenticated["archiveSha256"] == backup["archiveSha256"], "authenticated backup checksum differs")
    target_archive = target / relative
    target_archive.parent.mkdir(parents=True)
    shutil.copyfile(archive, target_archive)
    shutil.copyfile(receipt, target_archive.with_name(receipt.name))
    shutil.copytree(source / "catalogs", target / "catalogs", symlinks=True)
    daemon = docker.run("info", "--format", "{{.ID}}").strip()
    require(daemon and not any(character.isspace() for character in daemon), "unable to prove a local replacement daemon ID")
    target_flags = [*backup_flags, "--target-daemon-id", daemon]
    witness_flags = ["--witness-directory", str(witnesses)]
    require(not (target / "cameraagents" / instance).exists(), "replacement instance root must start empty")
    started = time.monotonic()
    staged = call("silo-stage-recovery", target, *target_flags)
    require(staged["state"] == "restoring", "installer did not stage a held recovery")
    retirement = call("silo-retire-primary", source, *target_flags, *witness_flags)
    retirement_path = canonical(retirement["retirementDirectory"])
    require(retirement_path.is_relative_to(source) and HASH.fullmatch(retirement["retirementSha256"]),
            "writer retirement evidence was outside the disposable instance")
    docker.require_retired_instance()
    activated = call("silo-activate-recovery", target, *target_flags, *witness_flags,
                     "--retirement-directory", str(retirement_path), "--retirement-sha256", retirement["retirementSha256"])
    require(activated["state"] == "resume-ready", "replacement host did not reach held readiness")
    # Activation verifies the archived installer path before returning the replacement under its own durable pause.
    restored, _, _, _ = installed_agent(workspace, docker, arch, state)
    app = installed_application(docker)
    fixture_evidence = installed_camera_fixture(fixture_copy, deployment_paths(workspace, instance), docker, app)
    require(fixture_evidence["cameraFixtureSha256"] == state["source"]["cameraFixtureSha256"],
            "replacement camera fixture differs from the campaign")
    docker.run("container", "start", app)
    recovery_deadline = time.monotonic() + 120
    first_boot = retry(restored.ready, 120, "replacement did not reach readiness with the campaign fixture")
    require(first_boot["inForce"] and not first_boot["resumed"], "replacement first-boot pause did not survive configuration")
    wait_healthy(docker, app, 120, "replacement did not become healthy before first-resume")
    ready = time.monotonic()
    verify_publication(restored.s3, audit, recovery_deadline=recovery_deadline)
    cutoff = read_sql(restored.admissions, "SELECT MAX(raw_capture_row_id) AS cursor FROM raw_captures")[0]["cursor"]
    call("first-resume", target)
    retry(lambda: admissions(restored.admissions, cutoff), 90, "replacement writer did not admit a new capture")
    evidence.write({"kind": "check", "check": "replacement-restore", "result": "same-daemon-pass",
                    "resumeReadySeconds": round(ready - started, 3), "archiveBytes": backup["archiveBytes"],
                    **fixture_evidence,
                    "targetAllocatedBytes": allocated_bytes(target),
                    "admissionsAfterCutoff": retirement["admissionsAfterCutoff"]})
    return {"sameDaemonReplacementReadySeconds": round(ready - started, 3),
            "replacementArchiveBytes": backup["archiveBytes"], "replacementTargetAllocatedBytes": allocated_bytes(target)}


def pressure_mount(runner, root):
    mount = runner.run(["findmnt", "--noheadings", "--output", "TARGET", "--target", str(root.parent)]).strip()
    require(Path(mount) == root.parent and root.parent.stat().st_dev != Path("/").stat().st_dev and
            runner.run(["findmnt", "--noheadings", "--output", "FSTYPE", "--target", str(root.parent)]).strip() == "ext4",
            "physical pressure requires a dedicated ext4 mount as the disposable root parent")


def pressure_eligible_allocations(agent, source, policy, deadline, evidence, *, blocked_after=None):
    warmup_started_utc = utc()
    warmup_started = time.monotonic()
    admission_cutoff, publication_cutoff = blocked_after if blocked_after is not None else (0, None)
    last_preview = None
    aged_count = fresh_count = None

    def read_preview():
        nonlocal last_preview
        status, content = agent.api(LIFECYCLE + "/silo/retention/preview", method="POST", bounded=5,
                                    payload={"policy": policy, "asOfUtc": utc(), "underPressure": True})
        if status == 503:
            return None
        require(status == 200, "unable to preview exact raw versions eligible for pressure reclamation")
        last_preview = [row for row in json.loads(content) if "raw" in row["roles"]]
        return last_preview

    def preview():
        nonlocal aged_count, fresh_count
        aged = read_sql(agent.admissions, """
            SELECT replace(capture_id, '-', '') AS capture FROM raw_captures
            WHERE state = 'committed' AND raw_capture_row_id > ?
            ORDER BY capture_sequence DESC LIMIT -1 OFFSET ?
            """, (admission_cutoff, PRESSURE_PROTECTION_CAPTURES))
        aged_count = len(aged)
        if not aged:
            return None
        fresh = None
        if publication_cutoff is not None:
            fresh = {(row["key"], row["version"]) for row in read_sql(agent.catalog, """
                SELECT m.key, m.version_id AS version FROM publication_members m JOIN publications p USING(group_id, revision_id)
                WHERE p.state = 'visible' AND p.revision_id = 'raw-1' AND m.role = 'raw'
                  AND (p.generation, p.sequence, p.record_index) > (?, ?, ?)
                  AND p.group_id IN (SELECT value FROM json_each(?))
                  AND 1 = (SELECT COUNT(*) FROM locators l WHERE l.kind = 'member'
                           AND l.id = m.artifact_id AND l.revision = m.artifact_revision
                           AND l.eligible = 1 AND l.copy_state <> 'evicted')
                """, (*publication_cutoff, encode([row["capture"] for row in aged])))}
            fresh_count = len(fresh)
            if not fresh:
                return None
        candidates = [row for row in read_preview() or [] if row["decision"] in ("expire-role", "verify-survivor")]
        if any(row["decision"] == "expire-role" and (fresh is None or (row["key"], row["version"]) in fresh)
               for row in candidates):
            return candidates, fresh
        return None

    message = ("no fresh unpinned exact last-copy raw became eligible after archive became blocked"
               if blocked_after is not None else "no unpinned exact last-copy raw became eligible for pressure reclamation")
    try:
        candidates, fresh = retry(preview, deadline - time.monotonic(), message, interval=2)
    except (QualificationError, sqlite3.Error, ValueError) as error:
        warmup_elapsed = round(time.monotonic() - warmup_started, 3)
        preview_error = None
        try:
            if read_preview() is None:
                preview_error = "HTTP 503"
        except (QualificationError, OSError, http.client.HTTPException, ValueError) as preview_failure:
            preview_error = type(preview_failure).__name__
        evidence.write({"kind": "check", "check": "pressure-eligibility", "result": "fail", "utc": utc(),
                        "error": str(error), "postFaultBoundary": blocked_after, "agedCaptures": aged_count,
                        "freshExactLastCopies": fresh_count, "protectedCaptures": PRESSURE_PROTECTION_CAPTURES,
                        "warmupBudgetSeconds": PRESSURE_WARMUP_SECONDS,
                        "warmupStartedUtc": warmup_started_utc,
                        "seconds": warmup_elapsed,
                        "previewError": preview_error, "preview": last_preview,
                        "holdSources": dict(collections.Counter(row["skipReason"] for row in last_preview or []
                                                               if row.get("skipReason")))})
        raise
    allocations = {}
    versions = {}
    last_copies = {}
    for candidate in candidates:
        key, version = candidate["key"], candidate["version"]
        require(re.fullmatch(r"p/full/[0-9a-f]{2}/[0-9a-f]{64}", key), "invalid pressure payload key")
        require(versions.setdefault(key, version) == version, "pressure preview named multiple exact versions for one key")
        if candidate["decision"] == "expire-role" and (fresh is None or (key, version) in fresh):
            last_copies[key] = version
        if key in allocations:
            continue
        # Stock Silo stores versions together in the key directory. Count it only when the exact
        # eligible version owns the whole allocation, without retained versions or delete markers.
        require(agent.s3.object_versions(key) == {version}, "eligible Silo key does not have one exact version")
        path = canonical(source / agent.s3.bucket / key)
        size = allocated_bytes(path)
        require(size > 0, "eligible Silo version has no measurable allocation")
        allocations[key] = size
    return allocations, last_copies


def pressure_capacity(agent):
    status, content = agent.api(LIFECYCLE + "/silo/status", bounded=5)
    require(status == 200, f"unable to sample Silo pressure thresholds (HTTP {status})")
    snapshot = json.loads(content)
    capacity = snapshot.get("capacity") or {}
    fields = ("availableBytes", "totalBytes", "admissionHoldFloorBytes", "admissionReleaseFloorBytes",
              "pressureReclamationThresholdBytes")
    require(all(type(capacity.get(field)) is int and capacity[field] >= 0 for field in fields) and
            type(capacity.get("pressureReclamationActive")) is bool,
            "Silo status did not report the admission and pressure-reclamation thresholds")
    return {**capacity, "captureAdmissionState": snapshot["captureAdmissionState"]}


def pressure_fill_plan(capacity, max_fill_bytes):
    soft = capacity["pressureReclamationThresholdBytes"]
    hard = capacity["admissionHoldFloorBytes"]
    available = capacity["availableBytes"]
    target = soft - PRESSURE_FILL_SLACK_BYTES
    require(hard < capacity["admissionReleaseFloorBytes"] < target < soft < capacity["totalBytes"],
            "dedicated pressure filesystem has no usable soft pressure band")
    require(available > soft and not capacity["pressureReclamationActive"],
            "free space is already at or below the soft pressure threshold after warmup. "
            "Provide additional storage headroom on the dedicated pressure filesystem")
    amount = available - target
    require(amount <= max_fill_bytes, "dedicated pressure allocation exceeds its explicit maximum")
    return target, amount


def pressure_reclamation(source, bucket, allocations, started, observe=None):
    eligible = sum(allocations.values())
    trash = source / ".minio.sys/tmp/.trash"
    deadline = started + PRESSURE_RECLAIM_SECONDS
    reclaimed = 0
    while (remaining := deadline - time.monotonic()) > 0:
        if observe is not None:
            observe()
        allocated = sum(allocated_bytes(source / bucket / key) for key in allocations)
        trash_bytes = allocated_bytes(trash)
        if time.monotonic() <= deadline and trash_bytes == 0:
            reclaimed = max(reclaimed, eligible - allocated)
            if reclaimed == eligible:
                break
        time.sleep(min(remaining, 1))
    return reclaimed, eligible


def verify_pressure_availability(agent, pinned, last_copies):
    def expired_roles():
        rows = read_sql(agent.catalog, """
            SELECT m.group_id AS captureId, m.artifact_id AS artifactId, m.artifact_revision AS revision, m.key
            FROM publication_members m JOIN publications p USING(group_id, revision_id)
            JOIN roles r ON r.kind = 'member' AND r.id = m.artifact_id AND r.revision = m.artifact_revision
            JOIN json_each(?) target ON target.key = m.key AND target.value = m.version_id
            WHERE p.state = 'visible' AND p.revision_id = 'raw-1' AND m.role = 'raw' AND m.group_id <> ?
              AND r.journaled = 'policy-expired' AND r.disposition = 'policy-expired'
            ORDER BY m.group_id
            """, (encode(last_copies), pinned["captureId"]))
        return rows if {row["key"] for row in rows} == last_copies.keys() else None

    expired = retry(expired_roles, 60, "eligible last-copy expiry did not settle in visible capture history")

    for role, expected in [(pinned, "transfer-ready"), *((row, "policy-expired") for row in expired)]:
        for purpose in ("All", "Display"):
            status, content = startup_post(agent, LIFECYCLE + "/silo/restore/plan", {
                "selection": {"artifactId": str(uuid.UUID(role["artifactId"])), "revisionId": role["revision"],
                              "roles": ["raw"], "purpose": purpose}})
            require(status == 200, "pressure restore or display plan was refused")
            plan = json.loads(content)
            objects = [item for item in plan["objects"] if any(
                entry["role"] == "raw" and entry["id"] == role["artifactId"] and entry["revision"] == role["revision"]
                for entry in item["inputs"])]
            require(len(objects) == 1 and objects[0]["state"] == expected,
                    f"pressure {purpose} plan for the exact raw role expected {expected}; "
                    f"selection={plan.get('selectionState')}, matching states={[item['state'] for item in objects]}")
    return [row["captureId"] for row in expired]


def pressure_health(agent):
    status, body = agent.api("/health", bounded=5)
    if status not in (200, 503):
        return None
    report = json.loads(body)
    return {"httpStatus": status, "status": report["status"],
            **{check["name"]: check["status"] for check in report["checks"]
               if check["name"] in ("disk-pressure", "silo-storage")}}


def healthy_pressure(health):
    # An unreachable optional archive can degrade the overall report while local storage is ready.
    return (health and health["httpStatus"] == 200 and health["status"] in ("Healthy", "Degraded") and
            health.get("disk-pressure") == health.get("silo-storage") == "Healthy")


def in_soft_pressure(sample):
    return (sample["admissionHoldFloorBytes"] < sample["availableBytes"] <= sample["pressureReclamationThresholdBytes"] and
            sample["pressureReclamationActive"] and sample["captureAdmissionState"] == "accepting")


def pressure_restart(agent, docker, app, container, trial, evidence):
    for child in (app, container):
        require(docker.owns("container", docker.inspect("container", child)), "pressure resource ownership changed")
    boundary, cursor = last_committed_admission(agent), raw_publication_cursor(agent)
    state_path = agent.raw / ".silo/retention-v1.json"

    def checkpoint():
        saved = json.loads(state_path.read_bytes())
        if saved.get("attempt") is None and saved.get("lastSettledAttemptId"):
            return {key: saved.get(key) for key in ("lastSettledAttemptId", "reclaim", "reclaimPending")}
        return None

    before = retry(checkpoint, 60, "pressure reclaim did not leave a durable settled attempt before restart")
    capacity = pressure_capacity(agent)
    require(in_soft_pressure(capacity), "installed restart did not start within the accepting soft pressure band")
    started = unix_ms()
    docker.run("container", "restart", app, container, seconds=90)
    retry(agent.ready, 120, "CameraAgent did not recover readiness after restart under pressure")

    def ready():
        sample = pressure_capacity(agent)
        health = pressure_health(agent)
        return (sample, health) if in_soft_pressure(sample) and healthy_pressure(health) else None

    after, health = retry(ready, 120, "CameraAgent did not recover healthy admissions in the soft pressure band")
    ready_at = unix_ms()
    admitted = retry(lambda: next((row for row in admissions(agent.admissions, boundary["cursor"], committed_only=True)
                                   if row["startedMs"] >= started), None), 120,
                     "no fresh exposure committed after restart under pressure")
    verify_capture_continuity(agent, boundary, cursor, "restart under pressure", admitted=admitted)
    require(checkpoint() == before, "persisted reclaim ledger changed across restart under pressure")
    result = {"startedUnixMs": started, "readyUnixMs": ready_at, "verifiedUnixMs": unix_ms(),
              "capacityBefore": capacity, "capacityAfter": after, "health": health,
              "freshVerifiedCapture": admitted["capture"], "reclaimLedgerPreserved": True,
              "lastSettledAttemptId": before["lastSettledAttemptId"],
              "pendingReclaimVersions": len((before["reclaim"] or {}).get("entries", []))}
    evidence.write({"kind": "check", "check": "pressure-restart", "trial": trial, "result": "pass", **result})
    return result


def pressure_hard_hold(agent, filler, max_fill_bytes, trial, evidence):
    initial = pressure_capacity(agent)
    hard = initial["admissionHoldFloorBytes"]
    amount = initial["availableBytes"] - (hard - PRESSURE_FILL_SLACK_BYTES)
    require(in_soft_pressure(initial) and 0 < amount <= max_fill_bytes,
            "installed hard hold requires additional filler within the explicit allocation maximum")
    boundary, cursor = last_committed_admission(agent), raw_publication_cursor(agent)
    started = unix_ms()

    def observe_hold(*, below_floor):
        sample = pressure_capacity(agent)
        available = sample["availableBytes"]
        hold_floor = sample["admissionHoldFloorBytes"]
        release_floor = sample["admissionReleaseFloorBytes"]
        correct_band = available < hold_floor if below_floor else hold_floor < available < release_floor
        health = pressure_health(agent)
        require(correct_band and sample["captureAdmissionState"] == "disk-pressure" and health and
                health["httpStatus"] == 503 and health["status"] == health.get("disk-pressure") == "Unhealthy",
                "health and Operations did not confirm the installed admission hold at the expected capacity")
        return {"capacity": sample, "health": health}

    with filler.open("xb") as output:
        try:
            os.posix_fallocate(output.fileno(), 0, amount)
            os.fsync(output.fileno())
            capped = observe_hold(below_floor=True)
            held_at = unix_ms()
            for _ in range(CADENCE):
                time.sleep(1)
                observe_hold(below_floor=True)

            # Return blocks above the hard floor while staying below the release floor.
            sample = pressure_capacity(agent)
            midpoint = (sample["admissionHoldFloorBytes"] + sample["admissionReleaseFloorBytes"]) // 2
            remaining = amount - (midpoint - sample["availableBytes"])
            require(0 < remaining < amount, "installed hard-hold filler cannot reach the hysteresis band")
            output.truncate(remaining)
            os.fsync(output.fileno())
            hysteresis = observe_hold(below_floor=False)
            release_started = unix_ms()
            admissions_while_held = read_sql(agent.admissions, """
                SELECT COUNT(*) AS count FROM raw_captures WHERE state = 'committed'
                  AND exposure_started_unix_ms >= ? AND exposure_started_unix_ms <= ?
                """, (held_at, release_started))[0]["count"]
            require(admissions_while_held == 0, "capture committed an admission during the installed hard hold")
        finally:
            filler.unlink()
    # The extent is released when the unlinked file closes.
    def recovered():
        sample = pressure_capacity(agent)
        health = pressure_health(agent)
        return (sample, health) if (sample["availableBytes"] >= sample["admissionReleaseFloorBytes"] and
                                    sample["captureAdmissionState"] == "accepting" and healthy_pressure(health)) else None

    released, health = retry(recovered, 120, "installed admission hold did not release above the hysteresis floor")
    healthy_at = unix_ms()
    admitted = retry(lambda: next((row for row in admissions(agent.admissions, boundary["cursor"], committed_only=True)
                                   if row["startedMs"] >= release_started), None), 120,
                     "no fresh exposure committed after the installed admission hold released")
    verify_capture_continuity(agent, boundary, cursor, "installed admission hold release", admitted=admitted)
    result = {"startedUnixMs": started, "heldUnixMs": held_at, "releaseStartedUnixMs": release_started,
              "healthyUnixMs": healthy_at, "admissionsWhileHeld": admissions_while_held,
              "allocatedHardHoldFillerBytes": amount, "capped": capped, "hysteresis": hysteresis,
              "released": {"capacity": released, "health": health}, "resumedVerifiedCapture": admitted["capture"]}
    evidence.write({"kind": "check", "check": "pressure-hard-hold", "trial": trial, "result": "pass", **result})
    return result


def pressure_resilience(agent, docker, app, container, root, trial, policy, max_fill_bytes, evidence):
    route = LIFECYCLE + "/silo/retention/policy"
    filler = root / "pressure-restart-allocation"
    failure = None
    try:
        # Freeze new expiry so the existing durable reclaim checkpoint can be compared across restart.
        status, _ = agent.api(route, method="PUT", payload={**policy, "expiryHeld": True})
        require(status == 204, "disposable expiry hold before restart was refused")
        try:
            capacity = pressure_capacity(agent)
            amount = 0
            if not in_soft_pressure(capacity):
                _, amount = pressure_fill_plan(capacity, max_fill_bytes)
                with filler.open("xb") as output:
                    os.posix_fallocate(output.fileno(), 0, amount)
                    os.fsync(output.fileno())
            restart = pressure_restart(agent, docker, app, container, trial, evidence)
            hold = pressure_hard_hold(agent, root / "pressure-hard-hold-allocation", max_fill_bytes - amount, trial, evidence)
        finally:
            filler.unlink(missing_ok=True)
    except BaseException as error:
        failure = error
        raise
    finally:
        status = None
        try:
            status, _ = agent.api(route, method="PUT", payload=policy)
            require(status == 204, f"disposable expiry policy could not be restored after pressure resilience (HTTP {status})")
        except Exception as error:
            reason = f"HTTP {status}" if status is not None else type(error).__name__
            print(f"Disposable expiry policy could not be restored after pressure resilience ({reason}).", file=sys.stderr)
            if failure is None:
                raise
    return {"pressureRestart": restart, "pressureHardHold": hold}


def pressure_trial(agent, docker, app, container, root, state, archive, args, evidence, witness):
    trial = args.pressure
    source = deployment_paths(root, state["instance"]) / "silo"
    role = read_sql(agent.catalog, """
        SELECT artifact_id AS artifactId, artifact_revision AS revision, key FROM publication_members
        WHERE group_id = ? AND revision_id = ? AND role = 'raw' LIMIT 1
        """, (witness["groupId"], witness["revisionId"]))
    require(len(role) == 1, "pressure fixture did not publish an exact raw role")
    base = LIFECYCLE + "/silo/retention"
    proof = {"pinId": "qualification-pressure-pin", "kind": "member",
             "artifactId": role[0]["artifactId"], "revision": role[0]["revision"],
             "active": True, "reason": "qualification exact dependency witness"}
    status, _ = agent.api(base + "/pin", method="PUT", payload=proof)
    require(status == 204, "disposable exact dependency pin was refused")
    # The disposable centered fixture can publish the unchanged raw payload as Calibrated.
    policy = {"expiryHeld": False, "roles": [
        {"role": role_name, "maximumAge": None, "expireUnderPressure": True, "allowLastCopyExpiry": True}
        for role_name in ("raw", "Calibrated")
    ]}
    blocked_after = None
    if archive:
        action = "fill-archive" if trial == "full" else "disconnect-archive"
        create_file(archive.control / (action + "-request"), "")
        archive.wait(action + "-observed")
        retry(lambda: archive.status(agent)["state"] == "blocked", 180, "archive pressure state never became blocked")
        blocked_after = (last_committed_admission(agent)["cursor"], raw_publication_cursor(agent))
    elif trial != "disabled":
        raise QualificationError("this pressure scenario requires a disposable archive profile")
    warmup_start = unix_ms()
    deadline = min(docker.command.deadline, time.monotonic() + PRESSURE_WARMUP_SECONDS)
    eligible, last_copies = pressure_eligible_allocations(agent, source, policy, deadline, evidence, blocked_after=blocked_after)
    require(role[0]["key"] not in eligible, "the pinned exact raw was eligible for pressure reclamation")
    if archive:
        require(archive.status(agent)["state"] == "blocked", "archive fault did not hold through pressure warmup")
    warmup_end = unix_ms()
    warmup = capture_metrics(agent, CADENCE, warmup_start, warmup_end, include_edges=True)
    evidence.write({"kind": "check", "check": "pressure-eligibility", "result": "pass", "trial": trial,
                    "warmupStartedUtc": dt.datetime.fromtimestamp(warmup_start / 1000, dt.timezone.utc).isoformat(),
                    "seconds": (warmup_end - warmup_start) / 1000, "eligibleVersions": len(eligible),
                    "eligibleLastCopies": len(last_copies), "eligibleExactLastCopies": last_copies,
                    "postFaultBoundary": blocked_after, **warmup})
    require(source.stat().st_dev == root.stat().st_dev, "pressure filler and primary Silo must share the dedicated filesystem")
    initial = pressure_capacity(agent)
    max_fill_bytes = args.max_fill_mib * 2**20
    pressure_fill_plan(initial, max_fill_bytes)
    require(initial["captureAdmissionState"] == "accepting", "capture was not accepting before pressure fill")
    status, _ = agent.api(base + "/policy", method="PUT", payload=policy)
    require(status == 204, "disposable pressure policy was refused")
    filler = root / "pressure-allocation"
    before = allocated_bytes(source)
    fill_started = unix_ms()
    minimum_headroom = None
    capture_states = set()

    def observe():
        nonlocal minimum_headroom
        sample = pressure_capacity(agent)
        headroom = sample["availableBytes"] - sample["admissionHoldFloorBytes"]
        minimum_headroom = headroom if minimum_headroom is None else min(minimum_headroom, headroom)
        capture_states.add(sample["captureAdmissionState"])
        return sample

    try:
        # Policy setup and live cleanup may change free blocks before this allocation.
        initial = pressure_capacity(agent)
        target, amount = pressure_fill_plan(initial, max_fill_bytes)
        with filler.open("xb") as output:
            # Allocate once. Refilling would consume reclaimed blocks and obscure physical recovery.
            os.posix_fallocate(output.fileno(), 0, amount)
            os.fsync(output.fileno())
        allocated_at = time.monotonic()
        filled = observe()
        require(filled["availableBytes"] <= filled["pressureReclamationThresholdBytes"] and
                filled["pressureReclamationActive"] and
                minimum_headroom > 0 and capture_states == {"accepting"} and
                filled["availableBytes"] >= filled["pressureReclamationThresholdBytes"] - 2 * PRESSURE_FILL_SLACK_BYTES,
                "filler did not enter the top of the soft pressure band with capture headroom available")
        evidence.write({"kind": "check", "check": "pressure-fill", "result": "pass", "trial": trial,
                        "freeBytesBefore": initial["availableBytes"], "freeBytesAfter": filled["availableBytes"],
                        "targetFreeBytes": target, "allocatedFillerBytes": amount, "capacity": filled,
                        "seconds": (unix_ms() - fill_started) / 1000})
        reclaimed, eligible_bytes = pressure_reclamation(source, agent.s3.bucket, eligible, allocated_at, observe)
        reclaimed_at = unix_ms()
        reclaim_seconds = round(time.monotonic() - allocated_at, 3)
        after = allocated_bytes(source)
        fraction = reclaimed / eligible_bytes
        evidence.write({"kind": "measurement", "check": "pressure-reclamation", "trial": trial,
                        "eligibleAllocatedBytes": eligible_bytes, "eligibleReclaimedBytes": reclaimed,
                        "reclaimedFractionWithin600Seconds": fraction,
                        "seconds": reclaim_seconds})
        verify_publication(agent.s3, witness)
        expired = verify_pressure_availability(agent, {"captureId": witness["groupId"], **role[0]}, last_copies)
        observe()
    finally:
        filler.unlink(missing_ok=True)
    released_at = unix_ms()
    def recovered():
        sample = observe()
        return not sample["pressureReclamationActive"] and sample["captureAdmissionState"] == "accepting"

    retry(recovered, 120,
          "Silo did not leave the soft pressure band after the filler was removed")
    retry(lambda: read_sql(agent.admissions, """
        SELECT 1 FROM raw_captures WHERE state = 'committed' AND exposure_started_unix_ms >= ? LIMIT 1
        """, (released_at,)), 120, "no new exposure committed after the pressure filler was removed")
    recovery_end = unix_ms() + 1
    continuity = capture_metrics(agent, CADENCE, warmup_start, recovery_end, include_edges=True)
    windows = {name: capture_metrics(agent, CADENCE, start, end, include_edges=True)
               for name, start, end in (("fillThroughPhysicalReclaim", fill_started, reclaimed_at),
                                        ("expiryVerification", reclaimed_at, released_at),
                                        ("recovery", released_at, recovery_end))}
    misses = continuity["admissionMisses"]
    result = "pass"
    if fraction < .95:
        result = "below-reclamation-budget"
    elif misses:
        result = "outside-admission-budget"
    elif minimum_headroom <= 0 or capture_states != {"accepting"}:
        result = "outside-pressure-band"
    evidence.write({"kind": "check", "check": "pressure-" + trial, "result": result,
                    "policyExpiredCaptures": expired, "exactPlanPurposesVerified": ["All", "Display"],
                    "pinnedExactRawVerified": True, "minimumHeadroomAboveAdmissionHoldBytes": minimum_headroom,
                    "captureAdmissionStates": sorted(capture_states),
                    "siloAllocatedBytesBefore": before, "siloAllocatedBytesAfter": after,
                    "siloNetReclaimedBytes": before - after, "eligibleAllocatedBytes": eligible_bytes,
                    "eligibleReclaimedBytes": reclaimed, "reclaimedFractionWithin600Seconds": fraction,
                    "pressureAdmissionWindow": continuity, "pressureAdmissionWindows": {"warmup": warmup, **windows}})
    resilience = (pressure_resilience(agent, docker, app, container, root, trial, policy, max_fill_bytes, evidence)
                  if result == "pass" else {})
    return result, {"reclaimedFractionWithin600Seconds": fraction, "pressureAdmissionMisses": misses,
                    "pressureWarmupAdmissionMisses": warmup["admissionMisses"],
                    "pressureCapacityAtFill": filled, "pressurePhysicalReclaimSeconds": reclaim_seconds,
                    "pressureMinimumHeadroomAboveAdmissionHoldBytes": minimum_headroom,
                    "pressureAdmissionWindow": continuity, "pressureAdmissionWindows": windows, **resilience}


def witness_output(arg, root):
    if arg == "-":
        require(not os.isatty(sys.stdout.fileno()), "stream witness stdout to an independent fsyncing collector")
        return Ledger(None, stdout=True)
    path = canonical(arg, exists=False)
    private(path.parent)
    require(not path.is_relative_to(root) and path.parent.stat().st_dev != root.stat().st_dev,
            "the witness destination must be off the tested filesystem")
    return Ledger(path)


def arm(agent, state, root, args, started, runtime):
    ledger = Witness(witness_output(args.witness, root))
    try:
        ledger.write({"kind": "header", "format": FORMAT, "utc": utc(),
                      "instance": state["instance"], "bootId": state["bootId"],
                      "source": state["source"], "runtime": runtime, "faultWindow": args.fault_window})
        seen = (0, 0, -1)
        raw_cursor = 0
        acknowledged = 0
        checkpoint = None
        next_heartbeat = 0
        deadline = started + args.max_seconds
        while time.monotonic() < deadline:
            for row in admissions(agent.admissions, raw_cursor) if agent.admissions.is_file() else []:
                raw_cursor = row.pop("cursor")
                require(row.pop("state") == "committed", "admission lost evidence before fault")
                ledger.write({"kind": "admission", **row})
            for row in agent.sample(seen):
                seen = (row["generation"], row["sequence"], row["ordinal"])
                ledger.write({"kind": "publication", **row, "utc": utc()})
                acknowledged += 1
            if acknowledged:
                pending = in_flight(agent.publisher)
                activity = read_sql(agent.admissions, """
                    SELECT attempt_id AS attemptId FROM centered_exposure_attempts
                    WHERE status = 'dispatched' ORDER BY ordinal LIMIT 16
                    """)
                observed = {item["boundary"] for item in pending}
                if activity:
                    observed.add("admission")
                snapshot = raw_cursor, acknowledged, pending, activity
                now = time.monotonic()
                if snapshot != checkpoint or now >= next_heartbeat:
                    ledger.write({"kind": "checkpoint", "utc": utc(), "admissionCursor": raw_cursor,
                                  "publications": acknowledged, "inFlight": pending,
                                  "acquisitionAttempts": len(activity), "boundaries": sorted(observed)})
                    checkpoint = snapshot
                    next_heartbeat = now + CHECKPOINT_HEARTBEAT_SECONDS
            time.sleep(0.05)
        raise QualificationError("arm deadline expired with no external interruption")
    finally:
        ledger.close()


def reconciled_publication(agent, identity, *, committed):
    def settled():
        publisher_query = "SELECT state FROM staged_groups WHERE group_id=? AND revision_id=?"
        before = read_sql(agent.publisher, publisher_query, identity)
        catalog = read_sql(agent.catalog, """
            SELECT state, generation, sequence, record_index FROM publications WHERE group_id=? AND revision_id=?
            """, identity)
        # Each read is a separate SQLite snapshot. A promotion can commit in either DB
        # between reads. Require a matching publisher state on both sides of the catalog read.
        if before != read_sql(agent.publisher, publisher_query, identity):
            return None
        visible = catalog and catalog[0]["state"] == "visible"
        if before == [{"state": "visible"}]:
            return (catalog[0],) if visible else None
        if not committed and before != [{"state": "recorded"}] and not visible:
            return (None,)
        return None

    return retry(settled, 60, "interrupted group did not reconcile to a complete visible or hidden revision")[0]


def verify(agent, state, args, evidence, started, runtime):
    recovery_deadline = min(started + args.max_seconds, time.monotonic() + 60)
    retry(agent.ready, 60, "CameraAgent Silo did not finish startup reconciliation after reboot")
    path = private(canonical(args.witness), directory=False)
    truncated_tail = False

    def mark_truncated_tail():
        nonlocal truncated_tail
        truncated_tail = True

    records = Witness.events(path, on_truncated_tail=mark_truncated_tail)
    header = next(records, {})
    require(header.get("kind") == "header" and header.get("format") == FORMAT and
            header.get("instance") == state["instance"] and header.get("source") == state["source"] and
            header.get("bootId") == state["bootId"] and header["bootId"] != BOOT_ID.read_text().strip(),
            "witness does not name this installation, release, and previous boot")
    require(header["runtime"] == runtime and runtime["osync"] == "on",
            "runtime changed since arm or witness lacked MINIO_FS_OSYNC=on")
    fault_window = header.get("faultWindow")
    require(fault_window in POWER_LOSS_WINDOWS, "witness names an invalid fault window")
    fault_time_error = "fault time must be an observed UTC timestamp in the past"
    fault_time = parse_utc_timestamp(args.fault_utc, fault_time_error)
    require(fault_time < dt.datetime.now(dt.timezone.utc), fault_time_error)
    since_epoch = fault_time - dt.datetime(1970, 1, 1, tzinfo=dt.timezone.utc)
    fault_ms = since_epoch // dt.timedelta(milliseconds=1)
    publications_verified = total = admissions_verified = 0
    seen = set()
    seen_admissions = {}
    # A crash can interrupt a group before the independent witness sees it.
    pending = {(row["groupId"], row["revisionId"]): row["state"] in ("recorded", "visible")
               for row in read_sql(agent.publisher, """
                   SELECT group_id AS groupId, revision_id AS revisionId, state FROM staged_groups
                   """)}
    last_checkpoint = None
    last_checkpoint_time = None
    for row in records:
        require(time.monotonic() - started < args.max_seconds, "power-loss verification deadline elapsed")
        kind = row.pop("kind")
        if kind == "publication":
            # Earlier witnesses recorded the publication without an observation time.
            if "utc" in row:
                observed = parse_utc_timestamp(row["utc"], "publication observation time must be a UTC timestamp")
                require(observed <= fault_time, "witness contains a publication observed after the reported cut")
            identity = (row["groupId"], row["revisionId"])
            require(identity not in seen, "duplicate publication in witness")
            seen.add(identity)
            total += verify_publication(agent.s3, row, recovery_deadline=recovery_deadline)
            recovered = read_sql(agent.catalog, "SELECT state FROM publications WHERE group_id=? AND revision_id=?", identity)
            require(recovered == [{"state": "visible"}], "exact witnessed revision is not visible after restart")
            publications_verified += 1
        elif kind == "admission":
            committed_ms = row.get("committedMs")
            require(type(committed_ms) is int, "witness admission lacks a valid commit time")
            require(committed_ms <= fault_ms, "witness contains an admission committed after the reported cut")
            require(row["capture"] not in seen_admissions, "duplicate capture in witness")
            checksum = normalize_admission_sha256(row.get("sha256"))
            prior = read_sql(agent.admissions, """
                SELECT payload_sha256 AS sha256, payload_length AS length, state
                FROM raw_captures WHERE replace(capture_id, '-', '')=? AND capture_sequence=?
                """, (row["capture"], row["sequence"]))
            if len(prior) == 1:
                prior[0]["sha256"] = normalize_admission_sha256(prior[0]["sha256"])
            require(prior == [{"sha256": checksum, "length": row["length"], "state": "committed"}],
                    "witnessed admission did not survive")
            seen_admissions[row["capture"]] = (checksum, row["length"])
            admissions_verified += 1
        elif kind == "checkpoint":
            checkpoint_time = parse_utc_timestamp(row.get("utc"), "checkpoint time must be a UTC timestamp")
            require(checkpoint_time <= fault_time, "witness contains a checkpoint after the reported cut")
            require(last_checkpoint_time is None or last_checkpoint_time <= checkpoint_time,
                    "witness checkpoint timestamps went backwards")
            boundaries = row.get("boundaries")
            require(isinstance(boundaries, list) and all(boundary in POWER_LOSS_WINDOWS for boundary in boundaries),
                    "witness checkpoint has invalid fault-window boundaries")
            require(row["publications"] == publications_verified,
                    "witness publication count disagrees with its checkpoint")
            last_checkpoint_time = checkpoint_time
            last_checkpoint = row
            for item in row["inFlight"]:
                identity = item["groupId"], item["revisionId"]
                pending[identity] = pending.get(identity, False) or item["state"] == "recorded"
        else:
            raise QualificationError("unknown witness record")
    require(publications_verified > 0 and admissions_verified > 0 and last_checkpoint is not None,
            "witness must include admissions, acknowledged groups and a checkpoint")
    require(fault_window in last_checkpoint["boundaries"], "latest checkpoint does not show the requested fault window")
    sample_age = fault_time - last_checkpoint_time
    require(sample_age <= MAX_FAULT_SAMPLE_AGE, "latest fault-window checkpoint is too old for the reported cut")
    delay = sample_age.total_seconds()
    for capture, (checksum, length) in seen_admissions.items():
        role = retry(lambda: read_sql(agent.catalog, """
            SELECT m.sha256, m.length, m.store_id, m.bucket, m.key, m.version_id AS versionId
            FROM publication_members m JOIN publications p USING(group_id, revision_id)
            WHERE m.group_id=? AND m.revision_id='raw-1' AND m.role='raw' AND p.state='visible'
            """, (capture,)), 60, "witnessed admission never settled to visible raw")
        require(len(role) == 1 and role[0]["sha256"] == checksum and role[0]["length"] == length,
                "settled raw bytes differ from the witnessed admission")
        if (capture, "raw-1") not in seen:
            total += agent.s3.verify(role[0], recovery_deadline=recovery_deadline)[0]
    settled = collections.Counter()
    for identity, committed in pending.items():
        require(time.monotonic() - started < args.max_seconds, "power-loss verification deadline elapsed")
        if identity in seen:
            continue
        record = reconciled_publication(agent, identity, committed=committed)
        if record is not None:
            key = record["generation"], record["sequence"], record["record_index"] - 1
            published = next((row for row in agent.sample(key) if (row["groupId"], row["revisionId"]) == identity), None)
            require(published is not None, "reconciled revision has no committed exact locators")
            total += verify_publication(agent.s3, published, recovery_deadline=recovery_deadline)
            settled["visibleComplete"] += 1
        else:
            settled["hidden"] += 1
    elapsed = time.monotonic() - started
    evidence.write({"kind": "power-loss", "recordedFaultWindow": fault_window,
                    "lastWitnessUtc": last_checkpoint["utc"], "observedFaultUtc": fault_time.isoformat(),
                    "secondsFromSampleToFault": delay, "truncatedTailIgnored": truncated_tail,
                    "publicationsVerified": publications_verified,
                    "admissionsVerified": admissions_verified, "verifiedBytes": total,
                    "secondsFromVerificationStart": round(elapsed, 3), "reconciliation": dict(settled), "osync": "on"})
    return {"powerLossVerifySeconds": round(elapsed, 3), "powerLossVerificationMbps": round(total * 8e-6 / elapsed, 3),
            "recordedFaultWindow": fault_window, "boundaryGapSeconds": delay, "truncatedTailIgnored": truncated_tail,
            "powerLossElapsedFromCutSeconds": round((dt.datetime.now(dt.timezone.utc) - fault_time).total_seconds(), 3)}


def qualification_release(args, *, default=BASELINE_TAG):
    try:
        return select_release(args, default=default)
    except ValueError as error:
        raise QualificationError(str(error)) from error


def arguments(argv):
    parser = argparse.ArgumentParser(description=__doc__, epilog="See 'aggregate --help' to combine release reports "
                                     "or 'export-populated --help' for a Wave 4 Track 1 evidence bundle.")
    parser.add_argument("--root", required=True, help="fresh disposable directory under an owner-only ext4 parent")
    parser.add_argument("--output", required=True, help="fresh owner-only evidence directory outside the run root")
    parser.add_argument("--docker-socket", default="/var/run/docker.sock")
    modes = parser.add_mutually_exclusive_group(required=True)
    modes.add_argument("--local-build", action="store_true")
    modes.add_argument("--release-dir")
    add_release_arguments(parser, default_help=f"default for attested installs: {BASELINE_TAG}")
    parser.add_argument("--pre-beta-unattested", action="store_true",
                        help="use pinned development release assets without attestations (ineligible for #1975)")
    parser.add_argument("--smoke", action="store_true")
    parser.add_argument("--camera-config", help="centered VirtualSky camera fixture for the installed release "
                        "(campaign normalizes the synthetic lighting and exposure)")
    parser.add_argument("--archive-profile", help="owner-only JSON for a dedicated stock Silo archive campaign")
    parser.add_argument("--same-route-tcp", action="store_true", help="download benchmark from the archive's iperf3 server")
    parser.add_argument("--synthetic-bayer-seeder", help="built Bayer fixture seeder DLL for a bounded archive diagnostic")
    parser.add_argument("--pressure", choices=("disabled", "unreachable", "full"),
                        help="run a bounded pressure trial on a dedicated disposable ext4 filesystem")
    parser.add_argument("--max-fill-mib", type=int, help="maximum number of MiB allocated for the pressure trial")
    parser.add_argument("--replacement-restore", action="store_true", help="seal, retire and restore onto a second disposable root")
    parser.add_argument("--scale", type=float, default=None, help="fraction of the seven-day reference schedule recorded for smoke")
    parser.add_argument("--phase", choices=("campaign", "arm", "verify"), default="campaign")
    parser.add_argument("--witness", help="off-device witness file or - for an external collector during arm")
    parser.add_argument("--fault-window", choices=POWER_LOSS_WINDOWS)
    parser.add_argument("--fault-utc", help="UTC time of the independently observed interruption")
    parser.add_argument("--max-seconds", type=int)
    args = parser.parse_args(argv)
    require(not args.pre_beta_unattested or (args.release_dir and "--pre-beta-unattested" in argv),
            "use the explicit --pre-beta-unattested option with --release-dir")
    release_tag = qualification_release(args, default=None)
    require(release_tag is None or (args.release_dir and not args.pre_beta_unattested),
            "a Wave 4 release selection requires --release-dir without --pre-beta-unattested")
    args.release_tag = release_tag or BASELINE_TAG
    args.max_seconds = args.max_seconds or (900 if args.smoke or args.phase != "campaign" else 8 * 86400)
    require(30 <= args.max_seconds <= 9 * 86400, "invalid qualification deadline")
    require(args.smoke == args.local_build and (not args.smoke or args.phase == "campaign"),
            "use --local-build --smoke together or qualify an exact release")
    require(bool(args.camera_config) == (not args.smoke and args.phase != "verify"),
            "release campaigns and arm require a centered camera fixture")
    require(not args.archive_profile or (args.release_dir and args.phase == "campaign"),
            "archive profile is supported only in an installed release campaign")
    require(not args.same_route_tcp or args.archive_profile, "same-route TCP requires a dedicated archive profile")
    require(not args.synthetic_bayer_seeder or (args.archive_profile and not args.pressure and is_commit(args.release_tag)),
            "synthetic Bayer seeding requires a non-pressure archive campaign pinned to a development commit")
    require(bool(args.pressure) == bool(args.max_fill_mib), "pressure requires an explicit maximum allocation")
    require(not args.pressure or
            (not args.smoke and args.phase == "campaign" and args.max_fill_mib > 0 and
             bool(args.archive_profile) == (args.pressure != "disabled")),
            "pressure trial needs an installed campaign and its matching archive mode")
    require(not args.replacement_restore or (not args.smoke and args.phase == "campaign" and not args.archive_profile),
            "same-daemon replacement restore requires a local-only installed campaign")
    require(args.scale is None or (args.smoke and 0 < args.scale <= 1), "scale is only for smoke, in the range (0, 1]")
    require((args.phase == "campaign") == (args.witness is None), "power-loss phases require an independent witness")
    require((args.phase == "arm") == (args.fault_window is not None), "arm requires its intended fault window")
    require(args.phase != "verify" or args.witness != "-", "verification requires an externally retained file")
    require((args.phase == "verify") == (args.fault_utc is not None), "verify requires its observed fault time")
    return args


MAX_OPEN_CLEANUP_DIRS = 64
MIN_CLEANUP_FD_RESERVE = 16
FALLBACK_CLEANUP_FD_RESERVE = 24


def _open_fd_count():
    try:
        # os.listdir itself holds one transient descriptor while reading /proc/self/fd.
        return max(0, len(os.listdir("/proc/self/fd")) - 1)
    except OSError:
        return None


def _cleanup_dir_budget():
    limit = max(2, MAX_OPEN_CLEANUP_DIRS)
    try:
        soft_limit, _ = resource.getrlimit(resource.RLIMIT_NOFILE)
    except (OSError, ValueError):
        return limit
    if soft_limit <= 0 or soft_limit == resource.RLIM_INFINITY:
        return limit
    current_open = _open_fd_count()
    if current_open is not None:
        available = soft_limit - current_open - MIN_CLEANUP_FD_RESERVE
    else:
        available = min(soft_limit - FALLBACK_CLEANUP_FD_RESERVE, soft_limit // 2)
    return max(2, min(limit, available))


def _directory_identity(fd, message="cleanup directory changed during traversal"):
    info = os.fstat(fd)
    require(stat.S_ISDIR(info.st_mode), message)
    return info.st_dev, info.st_ino


def _capture_directory_identity(path):
    raw = Path(path)
    if not raw.is_absolute():
        return None, False
    try:
        info = os.lstat(raw)
    except FileNotFoundError:
        return None, True
    except OSError as error:
        if error.errno in (errno.ENOTDIR, errno.ELOOP):
            return None, False
        raise
    if stat.S_ISDIR(info.st_mode):
        return (info.st_dev, info.st_ino), False
    return None, False


def _verify_fd_path(fd, expected_path, message):
    fd_link = f"/proc/self/fd/{fd}"
    if os.path.islink(fd_link):
        require(os.path.realpath(fd_link) == str(expected_path), message)


def _open_traversal_directory(name, *, dir_fd=None):
    cloexec = getattr(os, "O_CLOEXEC", 0)
    access = getattr(os, "O_PATH", os.O_RDONLY)
    flags = access | os.O_DIRECTORY | os.O_NOFOLLOW | cloexec
    return os.open(name, flags, dir_fd=dir_fd)


def _open_boundary_parent(boundary):
    parts = boundary.parts
    require(len(parts) >= 2 and parts[0] == "/", "removal path left the disposable root")
    try:
        current_fd = _open_traversal_directory("/")
    except OSError as error:
        if error.errno in (errno.ELOOP, errno.ENOTDIR):
            raise QualificationError("removal path left the disposable root") from error
        raise
    try:
        for part in parts[1:-1]:
            try:
                next_fd = _open_traversal_directory(part, dir_fd=current_fd)
            except FileNotFoundError:
                os.close(current_fd)
                return None, parts[-1]
            except OSError as error:
                if error.errno in (errno.ELOOP, errno.ENOTDIR):
                    raise QualificationError("removal path left the disposable root") from error
                raise
            os.close(current_fd)
            current_fd = next_fd
    except BaseException:
        os.close(current_fd)
        raise
    return current_fd, parts[-1]


def _open_directory(
    name,
    *,
    dir_fd=None,
    expected_dev=None,
    expected_identity=None,
    boundary_message="cleanup directory crossed filesystem boundary",
):
    cloexec = getattr(os, "O_CLOEXEC", 0)
    flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | cloexec
    try:
        fd = os.open(name, flags, dir_fd=dir_fd)
    except PermissionError:
        if hasattr(os, "O_PATH"):
            path_fd = os.open(name, os.O_PATH | os.O_DIRECTORY | os.O_NOFOLLOW | cloexec, dir_fd=dir_fd)
            try:
                path_info = os.fstat(path_fd)
                if not stat.S_ISDIR(path_info.st_mode):
                    raise
                if expected_dev is not None:
                    require(path_info.st_dev == expected_dev, boundary_message)
                path_identity = (path_info.st_dev, path_info.st_ino)
                if expected_identity is not None:
                    require(path_identity == expected_identity, "cleanup directory changed during traversal")
                try:
                    os.chmod(f"/proc/self/fd/{path_fd}", stat.S_IRWXU)
                except FileNotFoundError as error:
                    raise QualificationError(
                        "cleanup directory permission recovery requires /proc/self/fd"
                    ) from error
                fd = os.open(name, flags, dir_fd=dir_fd)
                try:
                    reopened = os.fstat(fd)
                    require(stat.S_ISDIR(reopened.st_mode) and (reopened.st_dev, reopened.st_ino) == path_identity,
                            "cleanup directory changed during permission recovery")
                except BaseException:
                    os.close(fd)
                    raise
            finally:
                os.close(path_fd)
        elif os.chmod in os.supports_follow_symlinks:
            info = os.lstat(name, dir_fd=dir_fd)
            if not stat.S_ISDIR(info.st_mode):
                raise
            if expected_dev is not None:
                require(info.st_dev == expected_dev, boundary_message)
            path_identity = (info.st_dev, info.st_ino)
            if expected_identity is not None:
                require(path_identity == expected_identity, "cleanup directory changed during traversal")
            os.chmod(name, stat.S_IRWXU, dir_fd=dir_fd, follow_symlinks=False)
            fd = os.open(name, flags, dir_fd=dir_fd)
            try:
                reopened = os.fstat(fd)
                require(stat.S_ISDIR(reopened.st_mode) and (reopened.st_dev, reopened.st_ino) == path_identity,
                        "cleanup directory changed during permission recovery")
            except BaseException:
                os.close(fd)
                raise
        else:
            raise
    try:
        info = os.fstat(fd)
        require(stat.S_ISDIR(info.st_mode), "cleanup directory changed during traversal")
        if expected_dev is not None:
            require(info.st_dev == expected_dev, boundary_message)
        if expected_identity is not None:
            require((info.st_dev, info.st_ino) == expected_identity, "cleanup directory changed during traversal")
        if (info.st_mode & stat.S_IRWXU) != stat.S_IRWXU:
            os.fchmod(fd, stat.S_IRWXU)
        return fd
    except BaseException:
        os.close(fd)
        raise


def _reopen_stack_frame(stack, index, open_indices, budget):
    anchor = index
    while stack[anchor][1] is None:
        anchor -= 1
    while len(open_indices) >= budget and open_indices[0] != anchor:
        evict = open_indices.popleft()
        evict_fd = stack[evict][1]
        stack[evict][1] = None
        if evict_fd is not None:
            os.close(evict_fd)
    window = max(1, budget - len(open_indices))
    keep_from = max(anchor + 1, index - window + 1)
    current_fd = stack[anchor][1]
    temp_fd = None
    opened = []
    try:
        for pos in range(anchor + 1, index + 1):
            try:
                next_fd = _open_directory(
                    stack[pos][0],
                    dir_fd=current_fd,
                    expected_dev=stack[pos][3][0],
                    expected_identity=stack[pos][3],
                )
            except FileNotFoundError:
                if temp_fd is not None:
                    os.close(temp_fd)
                    temp_fd = None
                while opened:
                    os.close(opened.pop()[1])
                del stack[pos:]
                return None
            except OSError as error:
                if error.errno in (errno.ELOOP, errno.ENOTDIR):
                    raise QualificationError("cleanup directory changed during traversal") from error
                raise
            try:
                reopened_identity = _directory_identity(next_fd)
                require(reopened_identity == stack[pos][3], "cleanup directory changed during traversal")
            except BaseException:
                os.close(next_fd)
                raise
            if temp_fd is not None:
                os.close(temp_fd)
                temp_fd = None
            if pos >= keep_from:
                opened.append((pos, next_fd))
            else:
                temp_fd = next_fd
            current_fd = next_fd
    except BaseException:
        if temp_fd is not None:
            os.close(temp_fd)
        for _, fd in opened:
            os.close(fd)
        raise
    for pos, fd in opened:
        stack[pos][1] = fd
        open_indices.append(pos)
    return stack[index][1]


def _clear_directory(fd):
    budget = _cleanup_dir_budget()
    root_identity = _directory_identity(fd)
    root_dev = root_identity[0]
    stack = [[None, fd, None, root_identity]]
    open_indices = collections.deque()
    try:
        while stack:
            index = len(stack) - 1
            frame = stack[index]
            dir_fd = frame[1]
            if dir_fd is None:
                dir_fd = _reopen_stack_frame(stack, index, open_indices, budget)
                if dir_fd is None:
                    continue
            children = frame[2]
            if children is None:
                with os.scandir(dir_fd) as entries:
                    children = []
                    for entry in entries:
                        try:
                            is_dir = entry.is_dir(follow_symlinks=False)
                        except FileNotFoundError:
                            continue
                        children.append((entry.name, is_dir, entry.inode() if is_dir else None))
                frame[2] = children
            if children:
                name, is_dir, child_ino = children.pop()
                if is_dir:
                    while len(open_indices) >= budget:
                        evict = open_indices.popleft()
                        evict_fd = stack[evict][1]
                        stack[evict][1] = None
                        if evict_fd is not None:
                            os.close(evict_fd)
                    try:
                        child_fd = _open_directory(
                            name,
                            dir_fd=dir_fd,
                            expected_dev=root_dev,
                            expected_identity=(root_dev, child_ino),
                        )
                    except FileNotFoundError:
                        continue
                    except OSError as error:
                        if error.errno in (errno.ELOOP, errno.ENOTDIR):
                            raise QualificationError("cleanup directory changed during traversal") from error
                        raise
                    try:
                        child_identity = _directory_identity(child_fd)
                        require(child_identity[0] == root_dev, "cleanup directory crossed filesystem boundary")
                        require(child_identity == (root_dev, child_ino), "cleanup directory changed during traversal")
                    except BaseException:
                        os.close(child_fd)
                        raise
                    child_index = len(stack)
                    stack.append([name, child_fd, None, child_identity])
                    open_indices.append(child_index)
                else:
                    try:
                        os.unlink(name, dir_fd=dir_fd)
                    except FileNotFoundError:
                        continue
            else:
                if index > 0:
                    finished_fd = frame[1]
                    if finished_fd is not None:
                        frame[1] = None
                        open_indices.pop()
                        os.close(finished_fd)
                    name, _, _, child_identity = stack.pop()
                    parent_index = index - 1
                    parent_fd = stack[parent_index][1]
                    if parent_fd is None:
                        parent_fd = _reopen_stack_frame(stack, parent_index, open_indices, budget)
                        if parent_fd is None:
                            continue
                    try:
                        current_info = os.lstat(name, dir_fd=parent_fd)
                    except FileNotFoundError:
                        continue
                    require(stat.S_ISDIR(current_info.st_mode) and
                            (current_info.st_dev, current_info.st_ino) == child_identity,
                            "cleanup directory changed before removal")
                    try:
                        os.rmdir(name, dir_fd=parent_fd)
                    except FileNotFoundError:
                        continue
                else:
                    stack.pop()
    finally:
        for pos in range(1, len(stack)):
            frame_fd = stack[pos][1]
            if frame_fd is not None:
                stack[pos][1] = None
                os.close(frame_fd)


def remove_tree(path, boundary, *, expected_root_identity=None):
    raw_boundary = Path(boundary)
    boundary_absent = False
    if expected_root_identity is None:
        expected_root_identity, boundary_absent = _capture_directory_identity(raw_boundary)
    boundary = canonical(raw_boundary, exists=False)
    path = Path(path)
    require(path.is_absolute() and path.is_relative_to(boundary), "removal path left the disposable root")
    parts = path.relative_to(boundary).parts
    require(all(part not in ("", ".", "..") for part in parts), "removal path left the disposable root")
    if boundary_absent:
        return
    boundary_parent_fd, boundary_name = _open_boundary_parent(boundary)
    if boundary_parent_fd is None:
        if expected_root_identity is not None:
            raise QualificationError("pinned cleanup root disappeared before removal")
        return
    parent_fd = None
    try:
        _verify_fd_path(boundary_parent_fd, boundary.parent, "removal path left the disposable root")
        try:
            root_lstat = os.lstat(boundary_name, dir_fd=boundary_parent_fd)
        except FileNotFoundError as error:
            if expected_root_identity is not None:
                raise QualificationError("pinned cleanup root disappeared before removal") from error
            return
        require(stat.S_ISDIR(root_lstat.st_mode), "removal path left the disposable root")
        root_expected = (root_lstat.st_dev, root_lstat.st_ino)
        if expected_root_identity is not None:
            require(root_expected == expected_root_identity, "cleanup directory changed before removal")
        try:
            root_fd = _open_directory(
                boundary_name,
                dir_fd=boundary_parent_fd,
                expected_dev=root_expected[0],
                expected_identity=root_expected,
                boundary_message="removal path left the disposable root",
            )
        except FileNotFoundError as error:
            if expected_root_identity is not None:
                raise QualificationError("pinned cleanup root disappeared before removal") from error
            return
        except OSError as error:
            if error.errno in (errno.ELOOP, errno.ENOTDIR):
                raise QualificationError("removal path left the disposable root") from error
            raise
        parent_fd = root_fd
        root_identity = _directory_identity(parent_fd, "removal path left the disposable root")
        require(root_identity == root_expected, "cleanup directory changed before removal")
        _verify_fd_path(parent_fd, boundary, "removal path left the disposable root")
        if not parts:
            _clear_directory(parent_fd)
            try:
                current_info = os.lstat(boundary_name, dir_fd=boundary_parent_fd)
            except FileNotFoundError as error:
                raise QualificationError("pinned cleanup root disappeared before removal") from error
            require(stat.S_ISDIR(current_info.st_mode) and
                    (current_info.st_dev, current_info.st_ino) == root_identity,
                    "cleanup directory changed before removal")
            try:
                os.rmdir(boundary_name, dir_fd=boundary_parent_fd)
            except FileNotFoundError as error:
                raise QualificationError("pinned cleanup root disappeared before removal") from error
            return
        os.close(boundary_parent_fd)
        boundary_parent_fd = None
        root_dev = root_identity[0]
        for part in parts[:-1]:
            try:
                comp_stat = os.lstat(part, dir_fd=parent_fd)
            except FileNotFoundError:
                return
            require(stat.S_ISDIR(comp_stat.st_mode), "credential directory left the disposable root")
            require(comp_stat.st_dev == root_dev, "credential directory crossed filesystem boundary")
            expected_identity = (root_dev, comp_stat.st_ino)
            try:
                next_fd = _open_directory(
                    part,
                    dir_fd=parent_fd,
                    expected_dev=root_dev,
                    expected_identity=expected_identity,
                    boundary_message="credential directory crossed filesystem boundary",
                )
            except FileNotFoundError:
                return
            except OSError as error:
                if error.errno in (errno.ELOOP, errno.ENOTDIR):
                    raise QualificationError("credential directory left the disposable root") from error
                raise
            try:
                next_identity = _directory_identity(next_fd, "credential directory left the disposable root")
                require(next_identity[0] == root_dev, "credential directory crossed filesystem boundary")
                require(next_identity == expected_identity, "cleanup directory changed during traversal")
            except BaseException:
                os.close(next_fd)
                raise
            os.close(parent_fd)
            parent_fd = next_fd
        leaf = parts[-1]
        try:
            info = os.lstat(leaf, dir_fd=parent_fd)
        except FileNotFoundError:
            return
        if stat.S_ISDIR(info.st_mode):
            expected_identity = (info.st_dev, info.st_ino)
            require(expected_identity[0] == root_dev, "credential directory crossed filesystem boundary")
            try:
                leaf_fd = _open_directory(
                    leaf,
                    dir_fd=parent_fd,
                    expected_dev=root_dev,
                    expected_identity=expected_identity,
                    boundary_message="credential directory crossed filesystem boundary",
                )
            except FileNotFoundError:
                return
            except OSError as error:
                if error.errno in (errno.ELOOP, errno.ENOTDIR):
                    raise QualificationError("credential directory left the disposable root") from error
                raise
            try:
                leaf_identity = _directory_identity(leaf_fd, "credential directory left the disposable root")
                require(leaf_identity == expected_identity, "cleanup directory changed before removal")
                _clear_directory(leaf_fd)
                try:
                    current_info = os.lstat(leaf, dir_fd=parent_fd)
                except FileNotFoundError:
                    return
                require(stat.S_ISDIR(current_info.st_mode) and
                        (current_info.st_dev, current_info.st_ino) == leaf_identity,
                        "cleanup directory changed before removal")
                try:
                    os.rmdir(leaf, dir_fd=parent_fd)
                except FileNotFoundError:
                    return
            finally:
                os.close(leaf_fd)
        else:
            try:
                os.unlink(leaf, dir_fd=parent_fd)
            except FileNotFoundError:
                return
    finally:
        if parent_fd is not None:
            os.close(parent_fd)
        if boundary_parent_fd is not None:
            os.close(boundary_parent_fd)


def cleanup_run(docker, root, instance, *, expected_root_identity=None):
    root = Path(root)
    if expected_root_identity is None:
        expected_root_identity, _ = _capture_directory_identity(root)
    try:
        docker.cleanup()
    finally:
        directories = [root / "docker"]
        directories.extend(root / name / folder for name in ("mono", "color", "compression-off", "compression-on")
                           for folder in ("store-secrets", "settings"))
        for workspace in (root, root / "replacement"):
            installed = deployment_paths(workspace, instance)
            directories.extend((installed / "config", installed / "state/deployment/silo-bootstrap",
                                workspace / "p/backups", workspace / "p/operations/backups",
                                workspace / "p/operations/recovery"))
        failure = False
        for directory in directories:
            try:
                remove_tree(directory, root, expected_root_identity=expected_root_identity)
            except (OSError, QualificationError):
                failure = True
        require(not failure, "qualification credential scrub did not complete")
    remove_tree(root, root, expected_root_identity=expected_root_identity)


def check_python():
    require(sys.version_info >= (3, 11) and hasattr(tarfile, "data_filter") and
            "filter" in inspect.signature(tarfile.TarFile.extractall).parameters,
            "use Python 3.12 or newer, or a patched Python 3.11 with tarfile data extraction filters")


def main(argv):
    check_python()
    os.umask(0o077)
    if argv[:1] in (["aggregate"], ["export-populated"]):
        exporting = argv[0] == "export-populated"
        if exporting:
            description = "Export a Wave 4 populated-track manifest and hashed native reports."
            epilog = ("Supply native report.json files for one pinned commit or attested release. The Wave 4 export writes a blocked or "
                      "failed manifest. The Wave 4 plan describes the evidence and approval records needed to complete the bundle.")
        else:
            description = "Combine retained evidence for one pinned commit or attested release."
            epilog = ("Use the same report.json format for independently measured cases. Include the matching release "
                      "source, native architecture, observations, scenarios and references to the retained evidence.")
        parser = argparse.ArgumentParser(prog="qualify:cameraagent-silo " + argv[0],
                                         description=description, epilog=epilog, allow_abbrev=False)
        parser.add_argument("--output", required=True, help="fresh evidence directory under an owner-only parent")
        parser.add_argument("reports", nargs="+", help="absolute paths to owner-only native release report.json files")
        add_release_arguments(parser, default_help="default: the common release in the native reports")
        if not exporting:
            parser.add_argument("--pre-beta-unattested", action="store_true",
                                help="combine only pre-beta unattested reports for one pinned development release")
        args = parser.parse_args(argv[1:])
        release_tag = qualification_release(args, default=None)
        output = canonical(args.output, exists=False)
        private(output.parent)
        paths = [private(canonical(path), directory=False) for path in args.reports]
        if exporting:
            export_populated(output, paths, release_tag=release_tag)
        else:
            require(not args.pre_beta_unattested or "--pre-beta-unattested" in argv,
                    "use the explicit --pre-beta-unattested option")
            if args.pre_beta_unattested:
                require(release_tag is None, "--pre-beta-unattested cannot be combined with a Wave 4 release selector")
                print(PRE_BETA_NOTICE, file=sys.stderr)
            aggregate_reports(output, paths, pre_beta_unattested=args.pre_beta_unattested, release_tag=release_tag)
        return 0
    args = arguments(argv)
    labels = PRE_BETA_LABELS if args.pre_beta_unattested else None
    if labels:
        print(PRE_BETA_NOTICE, file=sys.stderr)
    runner = Commands(args.max_seconds)
    tooling_commit = runner.run(["git", "rev-parse", "HEAD"], cwd=REPO).strip() if args.phase == "campaign" else None
    seeder = None
    if args.synthetic_bayer_seeder:
        seeder = canonical(args.synthetic_bayer_seeder)
        require(args.release_tag == tooling_commit and seeder.is_file() and seeder.suffix == ".dll",
                "Bayer seeding requires a built fixture DLL and tooling from the same commit as the installed release")
    fresh = args.phase != "verify"
    root = check_root(args.root, runner, fresh=fresh)
    if args.pressure:
        pressure_mount(runner, root)
    if args.phase in ("arm", "verify"):
        require_nvme(root, runner)
    if args.phase == "arm" and args.witness != "-":
        witness_path = canonical(args.witness, exists=False)
        private(witness_path.parent)
        require(not os.path.lexists(witness_path) and witness_path.parent.stat().st_dev != root.parent.stat().st_dev,
                "arm requires a fresh off-device witness path")
    output = canonical(args.output, exists=False)
    private(output.parent)
    require(not output.is_relative_to(root) and not root.is_relative_to(output) and not os.path.lexists(output),
            "evidence must be a fresh directory outside the disposable root")
    requested_socket = Path(args.docker_socket)
    require(requested_socket.is_absolute() and not requested_socket.is_symlink(),
            "Docker socket must be an absolute local socket path")
    docker_socket = canonical(requested_socket.resolve(strict=True))
    state = None if fresh else json.loads(private(root / "state.json", directory=False).read_text())
    if state is not None:
        require(release_mode_matches(state["source"], args.pre_beta_unattested, args.release_tag),
                "verification qualification mode differs from arm. Repeat the same --pre-beta-unattested choice")
        require(args.pre_beta_unattested or is_commit(args.release_tag) or args.release_tag == f"v{state['source']['version']}",
                "verification requires the same Wave 4 release selection as arm")
    invocation = uuid.uuid4().hex if fresh else state["invocation"]
    instance = str(uuid.uuid4()) if fresh else state["instance"]
    require(re.fullmatch("[0-9a-f]{32}", invocation) and str(uuid.UUID(instance)) == instance,
            "invalid run identity")
    docker_config = root / "docker"
    docker = Docker(runner, docker_socket, docker_config, invocation, root, None if args.smoke else instance)
    arch = docker.native_arch()
    if fresh:
        docker.require_fresh()
        root.mkdir()
        root_identity, _ = _capture_directory_identity(root)
        docker_config.mkdir()
    else:
        root_identity, _ = _capture_directory_identity(root)
    if args.phase == "verify":
        require(state["bootId"] != BOOT_ID.read_text().strip(), "verification must follow a different host boot")
        sums = canonical(args.release_dir) / "SHA256SUMS"
        require(sums.is_file() and not sums.is_symlink() and digest(sums) == state["source"]["checksumsSha256"],
                "verification requires the same pinned pre-beta release as arm" if labels else
                "verification requires the same Wave 4 artifacts as arm")
        private(canonical(args.witness), directory=False)
    output.mkdir()
    evidence = Ledger(output / "events.jsonl", labels=labels)
    keep = args.phase == "verify"
    memory = None
    try:
        signal.setitimer(signal.ITIMER_REAL, max(0.001, runner.deadline - time.monotonic()))
        source = {"commit": tooling_commit} if args.smoke else {}
        metrics, scenarios = {}, {}
        evidence.write({"kind": "platform", "architecture": arch, "filesystem": "ext4", "mode": args.phase})
        if args.phase == "campaign":
            reference = full_fixture(output / "fixture.jsonl", args.scale or (0.0002 if args.smoke or seeder else 1), labels=labels)
            evidence.write({"kind": "fixture", **reference})
        if args.smoke:
            publish = root / "publish"
            with (root / "build.log").open("x") as log:
                runner.run(["dotnet", "publish", f"src/{APP}/{APP}.csproj", "-c", "Release", "-o", str(publish)],
                           cwd=REPO, seconds=600, log=log)
            catalog = local_catalog(root)
            for camera in ("mono", "color"):
                with smoke_agent(docker, root / camera, publish, catalog, arch, str(uuid.uuid4()),
                                 "hvo-qual-" + invocation + "-" + camera, camera == "color") as trial:
                    agent, container, started, silo, image = trial
                    evidence.write({"kind": "runtime", "camera": camera, "silo": silo, "agentBinarySha256": image})
                    resources = ResourceSamples(agent, evidence)
                    camera_metrics, camera_scenarios, first = measure_trial(
                        agent, docker, container, started, evidence, 2, 3, resources, smoke=True)
                    camera_metrics.update(resources.metrics())
                    metrics[camera] = camera_metrics
                    for name, result in camera_scenarios.items():
                        if scenarios.get(name, "pass") == "pass":
                            scenarios[name] = result
                    if camera == "mono":
                        compare_compression(docker, root, arch, invocation, agent, first, evidence, camera_metrics)
                        scenarios["compression-comparison"] = "smoke-pass"
            metrics["admissionMisses"] = sum(metrics[camera]["admissionMisses"] for camera in ("mono", "color"))
        elif fresh:
            if seeder:
                memory = SiloMemorySamples(docker, output / "source-silo-memory.jsonl")
                memory.start()
            agent, container, started, silo, image, state, application, archive = install_release(
                args, runner, docker, root, arch, instance, invocation)
            source = state["source"]
            evidence.write({"kind": "runtime", "silo": silo, "cameraAgentImage": image})
            if args.phase == "arm":
                arm(agent, state, root, args, time.monotonic(), silo)
            else:
                source["referenceFixture"] = reference
                source["toolingCommit"] = tooling_commit
                resources = ResourceSamples(agent, evidence)
                count = 8 if args.pressure else 30240
                if seeder:
                    require(source["cameraPixelFormat"] == "BayerRggb16", "Bayer seeding requires a Bayer RGGB16 camera fixture")
                    retry(lambda: memory.samples or memory.error, 30, "no startup cgroup memory sample for the installed Silo")
                    require(memory.error is None, f"source Silo memory sampling failed: {memory.error}")
                    count = BAYER_SEED_LIVE_CAPTURES
                    source["boundedQualification"] = {"targetCommittedCaptures": count, "syntheticBayerCaptures": BAYER_SEED_CAPTURES}

                def after_history(group):
                    if seeder:
                        seed_bayer_archive(docker, application, agent, seeder, output, evidence)
                    return archive.cold_boot(agent, docker, application, evidence, group, resources, CADENCE)

                metrics, scenarios, first = measure_trial(
                    agent, docker, container, started, evidence, count, CADENCE, resources,
                    after_page=lambda: restart_writer(docker, application, agent),
                    after_history=after_history if archive and not args.pressure else None)
                if args.pressure:
                    scenarios.pop("clean-local", None)
                    pressure_result, pressure_metrics = pressure_trial(
                        agent, docker, application, container, root, state, archive, args, evidence, first)
                    scenarios["pressure-" + args.pressure] = pressure_result
                    metrics.update(pressure_metrics)
                    metrics["admissionMisses"] += pressure_metrics["pressureAdmissionMisses"]
                compare_compression(docker, root, arch, invocation, agent, first, evidence, metrics)
                scenarios["compression-comparison"] = "pass"
                if archive and not args.pressure:
                    if args.same_route_tcp:
                        metrics["sameRouteTcpMbps"] = compare_restore_route(archive.profile, runner, evidence, docker, application)
                        scenarios["same-route-tcp"] = "pass"
                    rates, window = measure_capture_window(agent, 20, resources, "archive-restore",
                                                           lambda: archive.exact_windows(agent, evidence, resources))
                    metrics.update(rates, archiveRestoreWindow=window)
                    metrics["admissionMisses"] += window["admissionMisses"] + metrics["archiveCatchUpWindow"]["admissionMisses"]
                    evidence.write({"kind": "restore-concurrency", "source": "archive", **window})
                    scenarios["concurrent-restores"] = restore_concurrency(
                        metrics["restoreWindow"], window, *rates["archiveRestoreWindows"].values(), metrics["archiveCatchUpWindow"])
                    scenarios.pop("clean-local", None)
                    scenarios.update({"clean-archive": "pass", "degraded-cold-boot": "pass"})
                    if args.same_route_tcp:
                        metrics["restoreToTcpFraction"] = min(
                            metrics[f"restore{window}Mbps"] for window in ("Hour", "Day", "Week")) / metrics["sameRouteTcpMbps"]
                metrics.update(resources.metrics())
                if memory:
                    memory.close()
                    metrics["sourceSiloCgroupMemory"] = memory.result()
                    memory = None
                    summary = metrics["sourceSiloCgroupMemory"]
                    evidence.write({"kind": "source-silo-memory", **summary})
                    require(not summary["error"] and not summary["cgroupGenerationsWithOom"] and not summary["dockerOomEvents"],
                            "source Silo cgroup sampling failed or recorded an OOM event")
                metrics.update(switchover(agent, docker, application, evidence, first))
                scenarios["switchover"] = "pass"
                semantic_readiness(agent, docker, application, root, state, evidence)
                scenarios["semantic-readiness"] = "pass"
                agent, container, replacement = replace_silo(agent, docker, container, root, state, arch, first, evidence, 20)
                metrics.update(replacement)
                if args.replacement_restore:
                    metrics.update(replacement_restore(runner, docker, root, arch, state, agent, first, evidence))
                    scenarios["replacement-restore"] = "same-daemon-pass"
        else:
            if args.pre_beta_unattested or is_commit(args.release_tag):
                reverify_local_release(args, runner, arch, root, state["source"])
            started = time.monotonic()
            agent, _, silo, image = installed_agent(root, docker, arch, state, start=True)
            evidence.write({"kind": "runtime", "silo": silo, "cameraAgentImage": image})
            source = state["source"]
            metrics = verify(agent, state, args, evidence, started, silo)
            scenarios = {"power-loss": "pass"}
            keep = False
        report(output, "smoke" if args.smoke or seeder else "release", arch, source, metrics, scenarios)
        return 0
    except BaseException as failure:
        error = str(failure) if isinstance(failure, QualificationError) else type(failure).__name__
        evidence.write({"kind": "failure", "code": error})
        raise
    finally:
        signal.setitimer(signal.ITIMER_REAL, 0)
        try:
            if memory:
                memory.close()
        finally:
            try:
                if not keep:
                    cleanup_run(docker, root, instance, expected_root_identity=root_identity)
                    evidence.write({"kind": "cleanup", "result": "pass"})
            finally:
                evidence.close()


if __name__ == "__main__":
    def interrupt(_signum, _frame):
        raise KeyboardInterrupt

    for signum in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        signal.signal(signum, interrupt)
    def deadline(_signum, _frame):
        raise QualificationError("campaign deadline elapsed")
    signal.signal(signal.SIGALRM, deadline)
    try:
        sys.exit(main(sys.argv[1:]))
    except (QualificationError, KeyError, ValueError, OSError, sqlite3.Error, subprocess.TimeoutExpired, tarfile.TarError,
            KeyboardInterrupt) as failure:
        # Command output, endpoints, file names and credentials are deliberately excluded from public evidence.
        message = str(failure) if isinstance(failure, QualificationError) else type(failure).__name__
        print(f"CameraAgent Silo qualification stopped: {message}", file=sys.stderr)
        sys.exit(1)
