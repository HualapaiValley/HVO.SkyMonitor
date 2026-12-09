"""Drive the Wave 4 Silo Restore API and record private qualification evidence."""

import argparse
from contextlib import contextmanager, suppress
from dataclasses import dataclass
import datetime as dt
from decimal import Decimal, InvalidOperation, localcontext
import fcntl
import hashlib
import http.client
import json
import math
import os
from pathlib import Path
import re
import secrets
import shlex
import ssl
import stat
import subprocess
import sys
import time
from typing import Callable, Optional
from urllib.parse import urlsplit

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))
from wave4_release import (
    BASELINE_TAG, add_release_arguments, check_release_claims, check_release_receipt, check_release_selection,
    commit_identity, is_commit, release_selector_fields, select_release,
)


SILO = "/api/v1/operations/silo/"
RESTORE = SILO + "restore/"
EVIDENCE = "restore-campaign-evidence.json"
MANIFEST = "restore-campaign.json"
RELEASE_CONTRACT = {
    "stateContract": "cameraagent-silo-state-v1",
    "stockSiloIndexDigest": "sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329",
}
WINDOW_HOURS = {"hour": 1, "day": 24, "week": 168}
MIN_MBPS = Decimal("655")
MIN_TCP_FRACTION = Decimal("0.7")
DEFAULT_PIN_MIN_BYTES = 4 * 1024 * 1024
DEFAULT_LEASE_EXPIRY_TIMEOUT_SECONDS = 600
MAX_JSON = 32 * 1024 * 1024
MAX_EXPECTED_ITEMS_JSON = 256 * 1024 * 1024
LONG_MAX = (1 << 63) - 1
SHA256 = re.compile(r"[0-9a-f]{64}")
UTC = re.compile(r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(\.[0-9]{1,7})?(?:Z|\+00:00)")
HEADER = re.compile(r"[!#$%&'*+.^_`|~0-9A-Za-z-]+")
RESERVED_HEADERS = {"host", "content-type", "content-length", "transfer-encoding", "connection", "expect",
                    "upgrade", "te", "trailer", "proxy-authorization", "proxy-connection"}
OVERLAP_COUNTS = ("concurrentAdmissionsCount", "concurrentPublicationsCount", "concurrentCatchUpCount")
TELEMETRY_FIELDS = ("configuredCacheBytes", "peakPhysicalCacheBytes", "peakStagingBytes", *OVERLAP_COUNTS)
FILE_RETRY_STATES = {"temporarily-unavailable", "availability-changed", "cache-in-use"}
TEMPORARY_STATES = FILE_RETRY_STATES | {"retrieval-required"}
FATAL_STATES = {"missing", "policy-expired", "integrity-failed", "conflict", "cache-limit", "space-unavailable",
                "cache-unavailable", "unverified", "dependency-cycle"}
BYTE_TOTALS = ("cacheReuseBytes", "verifiedRemoteBytes", "verifiedLocalBytes")
INPUT_FIELDS = ("kind", "id", "revision", "sha256", "role", "required")
VERSION_FIELDS = ("storeId", "bucket", "key", "versionId", "tier", "source")
CURSOR_FIELDS = ("bindingId", "selection", "generation", "sequence", "afterTicks", "afterGroup", "afterRevision",
                 "fromUtc", "toUtc")


class QualificationError(Exception):
    """A campaign input, response, or invariant failed verification."""


class RetryableRestore(QualificationError):
    def __init__(self, route, reason):
        self.route = route
        self.reason = reason
        super().__init__(f"restore {route} temporarily unavailable ({reason})")


def require(condition, message):
    if not condition:
        raise QualificationError(message)


def encode(record):
    return json.dumps(record, sort_keys=True, separators=(",", ":"), allow_nan=False).encode("utf-8")


def fingerprint(record):
    return hashlib.sha256(encode(record)).hexdigest()


def decode(content):
    def unique_pairs(pairs):
        fields = {}
        for key, value in pairs:
            require(key not in fields, "duplicate JSON field in restore data")
            fields[key] = value
        return fields

    def finite_number(value):
        number = float(value)
        require(math.isfinite(number), "invalid JSON number in restore data")
        return number

    try:
        return json.loads(content.decode("utf-8"), object_pairs_hook=unique_pairs,
                          parse_float=finite_number, parse_constant=finite_number)
    except (ValueError, RecursionError):
        raise QualificationError("invalid JSON in restore data") from None


def utc_now():
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="microseconds").replace("+00:00", "Z")


def shift_utc(value, hours=0):
    match = UTC.fullmatch(value) if isinstance(value, str) else None
    require(match, "restore range needs an RFC 3339 UTC timestamp")
    whole, fraction = match.groups()
    try:
        shifted = dt.datetime.fromisoformat(whole) + dt.timedelta(hours=hours)
    except (ValueError, OverflowError):
        raise QualificationError("invalid restore range timestamp") from None
    # .NET gives cursor bounds tick precision, including the seventh decimal place.
    return shifted.isoformat() + (fraction or "").rstrip("0").rstrip(".") + "Z"


def read_private_file(path, label, limit, *, directory=None):
    try:
        descriptor = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory)
        with os.fdopen(descriptor, "rb") as source:
            info = os.fstat(source.fileno())
            require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_uid == os.geteuid()
                    and stat.S_IMODE(info.st_mode) == 0o600, f"{label} must be an owner-only regular 0600 file")
            require(info.st_size <= limit, f"{label} is too large")
            content = source.read(limit + 1)
    except (OSError, ValueError):
        raise QualificationError(f"cannot open {label} as a private regular file") from None
    require(len(content) <= limit, f"{label} is too large")
    return content


def owner_headers(path):
    content = read_private_file(path, "OWNER_HEADERS", 64 * 1024)
    headers = {}
    names = set()
    for raw in content.split(b"\n"):
        require(all(32 <= byte <= 126 for byte in raw), "OWNER_HEADERS contains a control or non-ASCII character")
        if not raw.strip():
            continue
        name, separator, value = raw.decode("ascii").partition(":")
        canonical = name.lower()
        require(separator and HEADER.fullmatch(name) and value.strip(), "invalid OWNER_HEADERS line")
        require(canonical not in RESERVED_HEADERS and canonical not in names,
                "OWNER_HEADERS contains a duplicate or reserved HTTP header")
        names.add(canonical)
        headers[name] = value.strip()
    require(headers, "OWNER_HEADERS has no headers")
    return headers


@contextmanager
def evidence_directory(path):
    try:
        with suppress(FileExistsError):
            Path(path).mkdir(mode=0o700)
        descriptor = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_DIRECTORY)
    except (OSError, ValueError):
        raise QualificationError("cannot open output as a private directory") from None
    try:
        try:
            info = os.fstat(descriptor)
            require(info.st_uid == os.geteuid() and stat.S_IMODE(info.st_mode) == 0o700,
                    "output must be an owner-only 0700 directory")
            fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)
            require(not os.listdir(descriptor), "output directory must be empty")
        except OSError:
            raise QualificationError("cannot reserve the private output directory") from None
        yield descriptor
    finally:
        os.close(descriptor)


def save_record(directory, name, record):
    content = encode(record) + b"\n"
    pending = ".restore-" + secrets.token_hex(12)
    try:
        descriptor = os.open(pending, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600, dir_fd=directory)
        try:
            with os.fdopen(descriptor, "wb") as output:
                os.fchmod(output.fileno(), 0o600)
                output.write(content)
                output.flush()
                os.fsync(output.fileno())
            os.link(pending, name, src_dir_fd=directory, dst_dir_fd=directory, follow_symlinks=False)
        finally:
            os.unlink(pending, dir_fd=directory)
        os.fsync(directory)
    except OSError:
        raise QualificationError("cannot publish a private restore record") from None
    return hashlib.sha256(content).hexdigest()


class RestoreApi:
    def __init__(self, base_url, headers, allow_loopback_http, timeout):
        try:
            require(isinstance(base_url, str) and all(33 <= ord(char) <= 126 for char in base_url)
                    and not any(char in base_url for char in "?#\\"), "invalid restore base URL")
            origin = urlsplit(base_url)
            require(re.fullmatch(r"(?:[A-Za-z0-9][A-Za-z0-9.-]*|\[[0-9A-Fa-f:.]+\])(?::[0-9]+)?", origin.netloc)
                    and origin.path in ("", "/") and origin.port != 0,
                    "restore base URL must be an origin without credentials")
        except ValueError:
            raise QualificationError("invalid restore base URL") from None
        self.https = origin.scheme == "https"
        require(self.https or (origin.scheme == "http" and allow_loopback_http
                               and origin.hostname in {"localhost", "127.0.0.1", "::1"}),
                "restore requires HTTPS unless loopback HTTP is explicitly allowed")
        self.host = origin.hostname
        self.port = origin.port or (443 if self.https else 80)
        self.timeout = timeout
        self.tls = None
        if self.https:
            # Keep normal certificate and hostname verification without enabling SSLKEYLOGFILE.
            self.tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            self.tls.load_default_certs()
        self.headers = {"Content-Type": "application/json", **headers}
        self.secrets = set(headers.values())
        for name, value in headers.items():
            if name.lower() == "authorization" and " " in value:
                self.secrets.add(value.split(" ", 1)[1].strip())
            if name.lower() == "cookie":
                self.secrets.update(part.partition("=")[2].strip() for part in value.split(";"))
        self.secrets.discard("")
        if not self.https and self.host == "localhost":
            # Do not send cleartext credentials to a DNS or hosts-file override.
            self.host = "127.0.0.1"
            self.headers["Host"] = origin.netloc

    def protect_metadata(self, value):
        if isinstance(value, str):
            require(not any(secret == value or (len(secret) >= 8 and secret in value) for secret in self.secrets),
                    "restore metadata contains reflected authentication material")
        elif isinstance(value, dict):
            for part in value.values():
                self.protect_metadata(part)
        elif isinstance(value, (tuple, list)):
            for part in value:
                self.protect_metadata(part)

    @contextmanager
    def response(self, method, path, payload=None):
        connection = (http.client.HTTPSConnection(self.host, self.port, timeout=self.timeout, context=self.tls)
                      if self.https else http.client.HTTPConnection(self.host, self.port, timeout=self.timeout))
        connection.set_debuglevel(0)
        try:
            connection.request(method, path, None if payload is None else encode(payload), self.headers)
            with connection.getresponse() as response:
                yield response
        finally:
            connection.close()

    def cache_ceiling(self):
        try:
            with self.response("GET", SILO + "status") as response:
                if response.status in (404, 405, 501):
                    return None
                require(response.status == 200, f"Silo status refused (HTTP {response.status})")
                record = self.read_json(response, "status")
                require(isinstance(record, dict), "Silo status must return an object")
                if record.get("restoreCacheMaximumBytes") is None:
                    return None
                maximum = count(record, "restoreCacheMaximumBytes")
                require(maximum > 0, "Silo status restore cache size must be positive")
                return maximum
        except (OSError, http.client.HTTPException, RetryableRestore):
            raise QualificationError("could not verify Silo status") from None

    @contextmanager
    def post(self, route, payload):
        try:
            with self.response("POST", RESTORE + route, payload) as response:
                if 300 <= response.status < 400:
                    raise QualificationError(f"restore {route} refused an HTTP redirect")
                if response.status == 503 and route != "file":
                    raise RetryableRestore(route, "HTTP 503")
                if response.status in (409, 503):
                    try:
                        body = self.read_json(response, route) if response.length != 0 else None
                    except QualificationError:
                        if route != "file":
                            raise
                        raise QualificationError(f"restore file could not verify error state (HTTP {response.status})") from None
                    state = body.get("state") if isinstance(body, dict) else None
                    if response.status == 503 and isinstance(state, str):
                        if state in FILE_RETRY_STATES:
                            raise RetryableRestore(route, state)
                        if state in FATAL_STATES:
                            raise QualificationError(f"restore file {state} (HTTP 503)")
                    if response.status == 409:
                        if state == "retrieval-required":
                            raise RetryableRestore(route, state)
                        if state == "integrity-failed":
                            raise QualificationError(f"restore {route} integrity-failed (HTTP 409)")
                require(response.status == 200, f"restore {route} refused (HTTP {response.status})")
                yield response
        except (ssl.SSLError, http.client.InvalidURL):
            raise QualificationError(f"restore {route} could not establish a verified connection") from None
        except (OSError, http.client.HTTPException):
            if route != "file":
                raise RetryableRestore(route, "interrupted response") from None
            raise QualificationError("restore file could not open a verified stream") from None

    @staticmethod
    def read_json(response, route):
        content = response.read(MAX_JSON + 1)
        require(len(content) <= MAX_JSON, f"restore {route} JSON response is too large")
        if response.length not in (None, 0):
            raise RetryableRestore(route, "interrupted response")
        return decode(content)

    def json(self, route, payload):
        with self.post(route, payload) as response:
            return self.read_json(response, route)

    @staticmethod
    def read_file_chunk(response, size):
        try:
            return response.read(size)
        except (OSError, http.client.HTTPException) as error:
            if isinstance(error, ssl.SSLError) and not isinstance(error, (ssl.SSLEOFError, ssl.SSLZeroReturnError)):
                raise
            raise RetryableRestore("file", "interrupted stream") from None

    def verify_file(self, item, length, on_open):
        with self.post("file", {"input": item, "bytes": length}) as response:
            sums = [value for name, value in response.getheaders() if name.lower() == "x-hvo-content-sha256"]
            require(sums == [item["sha256"]], "restore file X-HVO-Content-Sha256 mismatch")
            declared = response.headers.get_all("Content-Length")
            require(declared is None or (not response.chunked and declared == [str(length)]),
                    "restore file byte length mismatch")
            digest = hashlib.sha256()
            received = 0
            if on_open is not None:
                # Start the witness after the server begins streaming the file.
                first = self.read_file_chunk(response, 1)
                if not first and not response.chunked:
                    raise RetryableRestore("file", "interrupted stream")
                require(first, "restore file byte length mismatch")
                digest.update(first)
                received = len(first)
                on_open()
            while True:
                chunk = self.read_file_chunk(response, 256 * 1024)
                if not chunk:
                    break
                received += len(chunk)
                require(received <= length, "restore file byte length mismatch")
                digest.update(chunk)
            if received < length and not response.chunked:
                raise RetryableRestore("file", "interrupted stream")
            require(received == length, "restore file byte length mismatch")
            require(digest.hexdigest() == item["sha256"], "restore file computed SHA-256 mismatch")


def field(record, name, kind):
    require(isinstance(record, dict) and type(record.get(name)) is kind, f"missing or invalid restore {name}")
    return record[name]


def count(record, name):
    value = field(record, name, int)
    require(0 <= value <= LONG_MAX, f"invalid restore {name} count")
    return value


def string(record, name, *, maximum=4096, empty=False):
    value = field(record, name, str)
    require((empty and not value) or (0 < len(value) <= maximum and value.isprintable()), f"invalid restore {name}")
    return value


def sha256_field(record, name):
    value = field(record, name, str)
    require(SHA256.fullmatch(value), f"invalid restore {name} SHA-256")
    return value


def identity(item):
    return item["kind"], item["id"], item["revision"]


def locator(version):
    return tuple(version[name] for name in VERSION_FIELDS[:4])


def read_input(record):
    item = {name: string(record, name, maximum=256) for name in INPUT_FIELDS[:5]}
    require(item["kind"] in ("member", "manifest"), "invalid restore input kind")
    item["sha256"] = sha256_field(record, "sha256")
    item["required"] = field(record, "required", bool)
    return item


def read_version(record):
    version = {name: string(record, name) for name in VERSION_FIELDS}
    require(version["tier"] in ("local", "archive", "cold"), "invalid restore version tier")
    return version


def read_cursor(record, selection):
    cursor = {"bindingId": string(record, "bindingId"), "selection": sha256_field(record, "selection"),
              "generation": count(record, "generation"), "sequence": count(record, "sequence"),
              "afterTicks": count(record, "afterTicks"), "afterGroup": string(record, "afterGroup", maximum=128, empty=True),
              "afterRevision": string(record, "afterRevision", maximum=128, empty=True),
              "fromUtc": string(record, "fromUtc"), "toUtc": string(record, "toUtc")}
    require((cursor["generation"] == 0) == (cursor["sequence"] == 0)
            and bool(cursor["afterGroup"]) == bool(cursor["afterRevision"])
            and cursor["afterTicks"] <= 3155378975999999999
            and all(shift_utc(cursor[name]) == selection[name] for name in ("fromUtc", "toUtc")),
            "restore cursor does not bind the fixed selection")
    return cursor


def next_cursor(record, selection):
    require(isinstance(record, dict) and "next" in record, "restore response omitted next cursor")
    return None if record["next"] is None else read_cursor(record["next"], selection)


def position(cursor):
    return cursor["afterTicks"], cursor["afterGroup"], cursor["afterRevision"]


@dataclass(frozen=True)
class RestoreObject:
    inputs: tuple
    length: int
    version: Optional[dict]
    state: str
    reused: bool


def read_objects(record, *, preview):
    objects = []
    for row in field(record, "objects", list):
        state = string(row, "state")
        if state in FATAL_STATES:
            raise QualificationError(f"restore object reported {state}")
        require(state in TEMPORARY_STATES or state == ("transfer-ready" if preview else "verified"),
                "restore object is not available for exact verification")
        inputs = tuple(read_input(item) for item in field(row, "inputs", list))
        require(inputs and all(item["sha256"] == inputs[0]["sha256"] for item in inputs),
                "restore object does not bind one exact payload")
        require("version" in row, "restore object omitted version")
        version = None if row["version"] is None else read_version(row["version"])
        require(version is not None or (not preview and state in TEMPORARY_STATES), "restore object lacks an exact version")
        reused = field(row, "reused", bool)
        if preview:
            require(not reused, "restore plan claimed an unverified cache reuse")
        objects.append(RestoreObject(inputs, count(row, "bytes"), version, state, reused))
    return objects


def bindings(objects):
    items = {}
    versions = {}
    for entry in objects:
        if entry.version is not None:
            exact_version = locator(entry.version)
            require(exact_version not in versions, "restore page repeated an exact object version")
            versions[exact_version] = (entry.length, entry.inputs[0]["sha256"], entry.version)
        for item in entry.inputs:
            key = identity(item)
            require(key not in items, "restore page repeated an input identity")
            items[key] = {"input": item, "bytes": entry.length, "version": entry.version}
    return items, versions


@dataclass(frozen=True)
class PlanPage:
    page: dict
    next: Optional[dict]
    selection_sha: str
    availability_sha: str
    items: dict
    versions: dict
    publications: dict


def parse_plan(record, selection, cursor, api):
    require(field(record, "selectionState", str) == "available", "restore plan selection is not available")
    page = read_cursor(field(record, "page", dict), selection)
    require(page == cursor if cursor is not None else position(page) == (0, "", ""),
            "restore plan returned a different page cursor")
    next_page = next_cursor(record, selection)
    if next_page is not None:
        require(all(next_page[key] == page[key] for key in CURSOR_FIELDS if not key.startswith("after"))
                and position(next_page) > position(page), "restore next cursor changed the cutoff or failed to advance")
    publications = {}
    for row in field(record, "publications", list):
        key = string(row, "groupId"), string(row, "revisionId")
        require(key not in publications, "restore plan repeated a publication")
        require(field(row, "state", str) == "available", "restore publication is not available")
        publications[key] = string(row, "kind")
    objects = read_objects(record, preview=True)
    items, versions = bindings(objects)
    require(count(record, "onlineBytes") == sum(entry.length for entry in objects if entry.state == "transfer-ready"),
            "restore plan online byte count does not match its objects")
    selection_sha = sha256_field(record, "selectionSha256")
    availability_sha = sha256_field(record, "availabilitySha256")
    api.protect_metadata((page, next_page, selection_sha, availability_sha))
    for item in items.values():
        api.protect_metadata(item)
    return PlanPage(page, next_page, selection_sha, availability_sha, items, versions, publications)


def read_expected(rows):
    require(isinstance(rows, list), "expected restore items must be an array per window")
    items = {}
    for row in rows:
        item = read_input(field(row, "input", dict))
        key = identity(item)
        require(key not in items, "expected restore items repeat an input identity")
        items[key] = {"input": item, "bytes": count(row, "bytes"), "version": read_version(field(row, "version", dict))}
    return items


@dataclass(frozen=True)
class CampaignOptions:
    base_url: str
    owner_headers: Path
    output: Path
    to_utc: str
    window: Optional[str] = None
    from_utc: Optional[str] = None
    purpose: str = "All"
    roles: tuple = ()
    page_size: int = 16
    restart_after_batch: Optional[int] = None
    max_batch_retries: int = 2
    retry_delay_seconds: float = 1
    timeout_seconds: float = 300
    configured_cache_bytes: Optional[int] = None
    same_route_tcp_mbps: Optional[float | Decimal] = None
    allow_loopback_http: bool = False
    lease_expiry_timeout_seconds: float = DEFAULT_LEASE_EXPIRY_TIMEOUT_SECONDS
    pin_min_bytes: int = DEFAULT_PIN_MIN_BYTES
    interrupt_batch_hook: Optional[Callable[[dict], dict]] = None
    release_tag: str = BASELINE_TAG
    release_receipt: Optional[dict] = None


def selections(options):
    require(options.window is None or options.window in WINDOW_HOURS, "invalid restore window")
    require(options.from_utc is None or options.window is not None, "an explicit from-utc needs one restore window")
    require(options.purpose in ("All", "Display", "Reprocess"), "invalid restore purpose")
    require(len(options.roles) <= 32 and all(isinstance(role, str) and 0 < len(role) <= 128 and role.isprintable()
                                            for role in options.roles), "invalid restore roles")
    require(type(options.page_size) is int and 1 <= options.page_size <= 128, "restore page size must be 1 through 128")
    end = shift_utc(options.to_utc)
    result = {}
    for name, hours in WINDOW_HOURS.items():
        if options.window is not None and options.window != name:
            continue
        start = shift_utc(end, -hours)
        require(options.from_utc is None or shift_utc(options.from_utc) == start,
                "restore range must have the exact selected hour, day, or week duration")
        selection = {"fromUtc": start, "toUtc": end, "purpose": options.purpose}
        if options.roles:
            selection["roles"] = list(options.roles)
        result[name] = selection
    return result


def call_hook(hook, context, purpose, identity=None):
    try:
        observation = hook({**context, **({"releaseIdentity": identity.copy()} if identity else {})})
    except Exception:
        raise QualificationError(f"restore {purpose} hook failed") from None
    if identity:
        try:
            check_release_claims(observation, identity, f"restore {purpose} observation", required=True)
        except ValueError as error:
            raise QualificationError(str(error)) from error
    return observation


class TransferTiming:
    def __init__(self, clock):
        self.clock = clock
        self.transfer_seconds = Decimal(0)
        self.control_seconds = Decimal(0)
        self.start = self.now()

    def now(self):
        try:
            instant = Decimal(str(self.clock()))
        except InvalidOperation:
            raise QualificationError("restore clock must be finite") from None
        require(instant.is_finite(), "restore clock must be finite")
        return instant

    def since(self, started):
        elapsed = self.now() - started
        require(elapsed >= 0, "restore clock moved backwards")
        return elapsed

    @contextmanager
    def transfer(self):
        started, paused = self.now(), self.control_seconds
        try:
            yield
        finally:
            elapsed = self.since(started) - (self.control_seconds - paused)
            require(elapsed >= 0, "restore transfer interval must not be negative")
            self.transfer_seconds += elapsed

    def control(self, hook, context, purpose, identity=None):
        started = self.now()
        try:
            return call_hook(hook, context, purpose, identity)
        finally:
            self.control_seconds += self.since(started)

    def measurements(self):
        wall = float(self.since(self.start))
        return {"transferElapsedSeconds": float(self.transfer_seconds), "controlPauseSeconds": float(self.control_seconds),
                "wallElapsedSeconds": wall, "elapsedSeconds": wall}


def throughput(remote_bytes, transfer_seconds, baseline):
    require(transfer_seconds > 0, "restore transfer time must be positive")
    numerator = Decimal(remote_bytes * 8)
    rates = {}
    with localcontext() as context:
        # Keep the cross products exact even if the operator supplied more than 28 significant digits.
        baseline_digits = len(baseline.as_tuple().digits) if baseline is not None else 0
        context.prec = max(28, len(transfer_seconds.as_tuple().digits) + baseline_digits + 10)
        divisor = transfer_seconds.scaleb(6)
        rates["restoreMbps"] = rate(numerator, divisor, MIN_MBPS)
        if baseline is not None:
            rates["restoreToTcpFraction"] = rate(numerator, divisor * baseline, MIN_TCP_FRACTION)
    return rates


def rate(numerator, divisor, floor):
    measured = float(numerator / divisor)
    require(math.isfinite(measured), "restore throughput and TCP fraction must be finite")
    if numerator < divisor * floor:
        # The JSON number must preserve a floor failure even when binary64 rounds up to the threshold.
        return min(measured, math.nextafter(float(floor), 0))
    return measured


class WindowCoverage:
    def __init__(self):
        self.pin_key = None
        self.verified_items = set()
        self.fetched_versions = {}
        self.completed_versions = {}

    def account_bytes(self, window):
        batches = window["batches"]
        for version, (first_page, length, tier) in self.completed_versions.items():
            # Credit a version once, to its first observed fill or its first completed cache hit.
            fetched_at = self.fetched_versions.get(version)
            if fetched_at is None or fetched_at >= len(batches):
                bucket, page = "cacheReuseBytes", first_page
            else:
                bucket = "verifiedLocalBytes" if tier == "local" else "verifiedRemoteBytes"
                page = fetched_at
            batches[page][bucket] += length
            window[bucket] += length
            window["totalRestoredBytes"] += length


class Campaign:
    def __init__(self, options, api, output, restart_hook, lease_expiry_hook, telemetry_probe, clock, identity):
        self.options = options
        self.api = api
        self.output = output
        self.restart_hook = restart_hook
        self.lease_expiry_hook = lease_expiry_hook
        self.telemetry_probe = telemetry_probe
        self.clock = clock
        self.identity = identity
        self.artifacts = []
        self.baseline = Decimal(str(options.same_route_tcp_mbps)) if options.same_route_tcp_mbps is not None else None
        self.report = {"formatVersion": 1, **(identity or {"releaseTag": options.release_tag}),
                       "windows": {}, "restartCheckpointAudit": None, "leasePinAudit": None,
                       "batchInterruptionAudit": None, "statusCacheMaximumBytes": None,
                       "sameRouteTcpMbps": float(self.baseline) if self.baseline is not None else None,
                       "thresholds": {"restoreMbps": int(MIN_MBPS), "restoreToTcpFraction": float(MIN_TCP_FRACTION)}}

    def save_artifact(self, path, record):
        checksum = save_record(self.output, path, {**record, **self.identity})
        self.artifacts.append({"path": path, "sha256": checksum})
        return checksum

    def preflight(self):
        ceiling = self.api.cache_ceiling()
        self.report["statusCacheMaximumBytes"] = ceiling
        configured = self.options.configured_cache_bytes
        require(configured is None or ceiling in (None, configured), "configured restore cache size disagrees with Silo status")

    def pause(self, attempt):
        if self.options.retry_delay_seconds:
            time.sleep(min(5, self.options.retry_delay_seconds * 2 ** attempt))

    def request(self, selection, cursor):
        return {"selection": selection, "cursor": cursor, "pageSize": self.options.page_size}

    def plan(self, request, window):
        for attempt in range(self.options.max_batch_retries + 1):
            try:
                record = self.api.json("plan", request)
                return parse_plan(record, request["selection"], request["cursor"], self.api)
            except RetryableRestore as error:
                if attempt == self.options.max_batch_retries:
                    raise QualificationError(f"restore plan retry limit reached ({error.reason})") from None
                window["retryAudit"].append({"route": "plan", "retry": attempt + 1, "reason": error.reason})
                self.pause(attempt)

    def freeze(self, selection, window, expected):
        pages = []
        planned = {}
        versions = {}
        publications = set()
        cursor = None
        while True:
            page = self.plan(self.request(selection, cursor), window)
            require(not publications.intersection(page.publications), "restore pagination repeated a publication")
            for key, item in page.items.items():
                previous = planned.get(key)
                if previous is not None:
                    require(item["bytes"] == previous["bytes"] and item["version"] == previous["version"]
                            and all(item["input"][field] == previous["input"][field] for field in ("role", "sha256")),
                            "restore pagination changed a shared input role, SHA-256, length, or exact version")
                if previous is None or item["input"]["required"]:
                    planned[key] = item
            for key, binding in page.versions.items():
                # The locator binds the payload. Roles are checked on their logical inputs, including aliases.
                require(versions.setdefault(key, binding) == binding,
                        "restore pagination changed a shared object version, SHA-256, or length")
            publications.update(page.publications)
            pages.append(page)
            cursor = page.next
            if cursor is None:
                break
        require(planned and publications, "restore plan selected no verifiable items")
        if expected is not None:
            require(planned == expected, "restore plan is missing or differs from expected exact items")
        member_roles = sorted({item["input"]["role"] for item in planned.values() if item["input"]["kind"] == "member"})
        window.update(selectionBytes=sum(binding[0] for binding in versions.values()), expectedItems=len(planned),
                      plannedPages=len(pages), expectedItemsSource="provided" if expected is not None else "plan",
                      memberRoles=member_roles,
                      selectionSha256=pages[0].selection_sha, availabilitySha256=pages[0].availability_sha,
                      frozenSelectionSha256=fingerprint([page.selection_sha for page in pages]))
        return pages, planned

    def refresh(self, request, frozen, window):
        current = self.plan(request, window)
        require(current.selection_sha == frozen.selection_sha, "restore selectionSha256 changed for a frozen page")
        require(current.next == frozen.next and current.items == frozen.items and current.publications == frozen.publications,
                "restore plan changed the frozen identities, exact versions, or pagination")
        return current

    def exercise_pin(self, name, number, item, length, timing):
        audit = {"window": name, "batch": number, "inputSha256": item["sha256"], "inputKind": item["kind"],
                 "inputId": item["id"], "inputRevision": item["revision"], "inputRole": item["role"],
                 "inputBytes": length, "verified": False}
        self.report["leasePinAudit"] = audit
        witness = timing.control(self.lease_expiry_hook, audit, "lease-expiry", self.identity)
        require(isinstance(witness, dict) and witness.get("expiryObserved") is True
                and witness.get("pinActiveAtExpiry") is True, "restore lease expiry and active pin were not witnessed")
        audit.update(expiryObserved=True, pinActiveAtExpiry=True, witnessedAt=utc_now())

    def interrupt_batch(self, name, number, frozen, timing):
        audit = {"window": name, "batch": number, "selectionSha256": frozen.selection_sha,
                 "pageCursorSha256": fingerprint(frozen.page), "retryObserved": False}
        self.report["batchInterruptionAudit"] = audit
        witness = timing.control(self.options.interrupt_batch_hook, audit, "batch interruption", self.identity)
        audit["triggered"] = field(witness, "triggered", bool)

    def batch(self, name, number, selection, frozen, preview, window, timing, coverage):
        request = self.request(selection, frozen.page)
        if self.options.interrupt_batch_hook is not None and self.report["batchInterruptionAudit"] is None:
            self.interrupt_batch(name, number, frozen, timing)
        for attempt in range(self.options.max_batch_retries + 1):
            try:
                payload = {"request": request, "selectionSha256": frozen.selection_sha,
                           "availabilitySha256": preview.availability_sha}
                with timing.transfer():
                    result = self.api.json("batch", payload)
                state = field(result, "state", str)
                require(state != "selection-changed", "restore selectionSha256 changed for a frozen page")
                require(field(result, "selectionState", str) == "available", "restore batch selection is not available")
                availability_changed = field(result, "availabilityChanged", bool)
                returned_next = next_cursor(result, selection)
                objects = read_objects(result, preview=False)
                items, _ = bindings(objects)
                require(items.keys() == frozen.items.keys(), "restore batch omitted or added a planned input identity")
                for key, item in items.items():
                    expected = frozen.items[key]
                    require(item["input"] == expected["input"] and item["bytes"] == expected["bytes"]
                            and (item["version"] is None or item["version"] == expected["version"]),
                            "restore batch changed a planned input, length, or exact version")
                # Keep proven fills from a partial receipt or a batch whose subsequent file read is interrupted.
                for entry in objects:
                    if entry.state == "verified" and not entry.reused:
                        coverage.fetched_versions.setdefault(locator(entry.version), number - 1)
                if state == "incomplete" and returned_next is None:
                    for reason in ("retrieval-required", "availability-changed", "temporarily-unavailable", "cache-in-use"):
                        if any(entry.state == reason for entry in objects):
                            raise RetryableRestore("batch", reason)
                require(state == "complete" and returned_next == frozen.next
                        and all(entry.state == "verified" for entry in objects),
                        "restore batch did not verify the whole page and its planned next cursor")
                confirmed = self.refresh(request, frozen, window).availability_sha if availability_changed else None
                for entry in objects:
                    for item in entry.inputs:
                        key = identity(item)
                        if key in coverage.verified_items:
                            continue
                        exercise = key == coverage.pin_key
                        on_open = (lambda: self.exercise_pin(name, number, item, entry.length, timing)) if exercise else None
                        with timing.transfer():
                            self.api.verify_file(item, entry.length, on_open)
                        coverage.verified_items.add(key)
                        if exercise:
                            self.report["leasePinAudit"]["verified"] = True
                return payload["availabilitySha256"], confirmed
            except RetryableRestore as error:
                if attempt == self.options.max_batch_retries:
                    raise QualificationError(f"restore batch retry limit reached ({error.reason})") from None
                window["retryAudit"].append({"batch": number, "route": error.route, "retry": attempt + 1,
                                             "reason": error.reason})
                if error.route == "batch" and error.reason in ("HTTP 503", "interrupted response", "temporarily-unavailable"):
                    window["interruptedBatchRetries"] += 1
                    audit = self.report["batchInterruptionAudit"]
                    if audit is not None and (audit["window"], audit["batch"]) == (name, number):
                        audit["retryObserved"] = True
                self.pause(attempt)
                if error.route == "file" or error.reason in ("retrieval-required", "availability-changed"):
                    preview = self.refresh(request, frozen, window)

    def restart(self, name, number, checkpoint, checksum, selection, page, upcoming, window, timing):
        audit = {"window": name, "afterBatch": number, "checkpointFile": checkpoint, "checkpointSha256": checksum,
                 "nextCursorSha256": fingerprint(page.next), "startedAt": utc_now(), "verified": False}
        self.report["restartCheckpointAudit"] = audit
        witness = timing.control(self.restart_hook, audit, "isolated writer restart", self.identity)
        require(isinstance(witness, dict) and witness.get("ready") is True,
                "restore writer restart and readiness were not witnessed")
        before, after = (string(witness, key, maximum=256) for key in ("writerBefore", "writerAfter"))
        require(before != after and before.strip() == before and after.strip() == after,
                "restore restart witness must show a changed writer identity")
        self.api.protect_metadata((before, after))
        audit.update(writerBeforeSha256=fingerprint(before), writerAfterSha256=fingerprint(after), ready=True)
        content = read_private_file(checkpoint, "restore checkpoint", MAX_JSON, directory=self.output)
        require(hashlib.sha256(content).hexdigest() == checksum, "restore checkpoint changed across writer restart")
        saved = decode(content)
        self.refresh(self.request(selection, page.page), page, window)
        resumed = self.refresh(self.request(selection, saved["next"]), upcoming, window)
        audit.update(verified=True, verifiedAt=utc_now(), completedPageSelectionSha256=page.selection_sha,
                     resumedPageSelectionSha256=resumed.selection_sha)
        return resumed

    def run_window(self, name, selection, expected):
        window = {"selection": {key: selection[key] for key in ("fromUtc", "toUtc", "purpose")},
                  "pageSize": self.options.page_size, "rolesSha256": fingerprint(selection.get("roles", [])),
                  "startedAt": utc_now(), "batches": [], "retryAudit": [], "interruptedBatchRetries": 0,
                  "selectionBytes": 0, "totalRestoredBytes": 0, "cacheReuseBytes": 0, "verifiedRemoteBytes": 0,
                  "verifiedLocalBytes": 0, "verifiedItems": 0, "exactVersionsAndChecksumsVerified": False}
        self.report["windows"][name] = window
        timing = TransferTiming(self.clock)
        coverage = WindowCoverage()
        try:
            self.restore_pages(name, selection, expected, window, timing, coverage)
        finally:
            coverage.account_bytes(window)
            window.update(timing.measurements())
        require(window["verifiedItems"] == window["expectedItems"] and window["totalRestoredBytes"] == window["selectionBytes"],
                "restore stream did not cover the complete frozen selection")
        window["exactVersionsAndChecksumsVerified"] = True
        window.update(endedAt=utc_now(), **throughput(window["verifiedRemoteBytes"], timing.transfer_seconds, self.baseline))
        context = {"window": name, "startedAt": window["startedAt"], "endedAt": window["endedAt"]}
        sample = call_hook(self.telemetry_probe, context, "telemetry", self.identity) if self.telemetry_probe else {}
        require(isinstance(sample, dict), "restore telemetry must return an object")
        measurements = {key: count(sample, key) if key in sample else None for key in TELEMETRY_FIELDS}
        measured_cache = measurements["configuredCacheBytes"]
        require(measured_cache != 0, "configured restore cache bytes must be positive")
        configured = self.options.configured_cache_bytes or self.report["statusCacheMaximumBytes"]
        require(configured is None or measured_cache in (None, configured), "configured restore cache size disagrees with telemetry")
        configured = configured if configured is not None else measured_cache
        measurements["configuredCacheBytes"] = configured
        window.update(measurements)
        window["selectionExceedsCache"] = configured is not None and window["selectionBytes"] > configured
        window["concurrentRestoreAndCatchUpVerified"] = all((measurements[key] or 0) > 0 for key in OVERLAP_COUNTS)

    def restore_pages(self, name, selection, expected, window, timing, coverage):
        pages, planned = self.freeze(selection, window, expected)
        if self.lease_expiry_hook is not None and not (self.report["leasePinAudit"] or {}).get("verified"):
            eligible = (item for item in planned.values() if item["input"]["kind"] == "member"
                        and item["bytes"] >= self.options.pin_min_bytes)
            largest = max(eligible, key=lambda item: item["bytes"], default=None)
            if largest is not None:
                coverage.pin_key = identity(largest["input"])
        resumed = None
        previous_checksum = None
        for index, frozen in enumerate(pages):
            number = index + 1
            upcoming = pages[number] if frozen.next is not None else None
            availability, confirmed = self.batch(name, number, selection, frozen, resumed or frozen, window, timing, coverage)
            new_items = len(coverage.verified_items) - window["verifiedItems"]
            items = [frozen.items[key] for key in sorted(frozen.items)]
            checkpoint = f"restore-checkpoint-{name}-{number:06}.json"
            # Each checkpoint commits one page and links to the previous page without rewriting prior receipts.
            checksum = self.save_artifact(checkpoint, {"window": name, "batch": number, "page": frozen.page,
                                   "next": frozen.next, "selectionSha256": frozen.selection_sha,
                                   "availabilitySha256": availability, "completedItems": items,
                                   "nextSelectionSha256": upcoming.selection_sha if upcoming else None,
                                   "nextAvailabilitySha256": upcoming.availability_sha if upcoming else None,
                                   "previousCheckpointSha256": previous_checksum})
            previous_checksum = checksum
            window["batches"].append({"batch": number, "checkpointFile": checkpoint, "checkpointSha256": checksum,
                                      "pageCursorSha256": fingerprint(frozen.page), "selectionSha256": frozen.selection_sha,
                                      "plannedAvailabilitySha256": frozen.availability_sha, "availabilitySha256": availability,
                                      "availabilityChanged": confirmed is not None, "confirmedAvailabilitySha256": confirmed,
                                      "verifiedItems": new_items, **dict.fromkeys(BYTE_TOTALS, 0)})
            for version, (length, _, metadata) in frozen.versions.items():
                coverage.completed_versions.setdefault(version, (index, length, metadata["tier"]))
            window["verifiedItems"] += new_items
            resumed = None
            if (upcoming is not None and number == self.options.restart_after_batch
                    and self.report["restartCheckpointAudit"] is None):
                resumed = self.restart(name, number, checkpoint, checksum, selection, frozen, upcoming, window, timing)

    def finish(self, requested, failure):
        windows = self.report["windows"]
        largest = max(windows.values(), key=lambda window: window["selectionBytes"], default={})
        configured = {window["configuredCacheBytes"] for window in windows.values()
                      if window.get("configuredCacheBytes") is not None}
        stable = bool((self.report["restartCheckpointAudit"] or {}).get("verified"))
        exact = all(windows.get(name, {}).get("exactVersionsAndChecksumsVerified", False) for name in requested)
        stable = stable and exact
        pinned = bool((self.report["leasePinAudit"] or {}).get("verified"))
        interrupted = sum(window["interruptedBatchRetries"] for window in windows.values())
        interruption_drill = self.report["batchInterruptionAudit"] or {}
        overlap = all(windows.get(name, {}).get("concurrentRestoreAndCatchUpVerified", False) for name in requested)
        exceeds = largest.get("selectionExceedsCache", False)
        fractions = [window["restoreToTcpFraction"] for window in windows.values() if "restoreToTcpFraction" in window]
        budgets = {f"restore{name.title()}Mbps": windows.get(name, {}).get("restoreMbps") for name in WINDOW_HOURS}
        budgets["restoreToTcpFraction"] = min(fractions) if len(fractions) == len(requested) else None
        reasons = [failure] if failure else []
        if not failure:
            if not stable:
                reasons.append("writer restart and multi-batch resumption were not verified")
            if not interrupted:
                reasons.append("no interrupted batch retry was observed")
            elif self.options.interrupt_batch_hook is not None and not (
                    interruption_drill.get("triggered") and interruption_drill["retryObserved"]):
                reasons.append("requested batch interruption was not witnessed and retried")
            if not pinned:
                if self.lease_expiry_hook is not None:
                    reasons.append(f"no restore member met the {self.options.pin_min_bytes}-byte minimum for the lease expiry exercise")
                else:
                    reasons.append("lease expiry with an active restore pin was not verified")
            if not exceeds:
                reasons.append("no verified selection exceeded the configured cache size")
            elif not any(window["selectionExceedsCache"]
                         and sum(not role.endswith("-evidence") for role in window["memberRoles"]) >= 2
                         for window in windows.values()):
                reasons.append("no oversized restore selection exercised mixed member roles")
            if len(configured) > 1:
                reasons.append("configured cache size changed across restore windows")
            for name in requested:
                window = windows[name]
                if window["expectedItemsSource"] == "plan":
                    reasons.append(f"{name} restore lacks independent expected items")
                if window["peakPhysicalCacheBytes"] is None or window["peakStagingBytes"] is None:
                    reasons.append(f"{name} restore lacks physical cache or staging peak measurements")
                if window["restoreMbps"] < float(MIN_MBPS):
                    reasons.append(f"{name} verified remote restore throughput is below 655 Mbps")
                if window.get("restoreToTcpFraction", 0) < float(MIN_TCP_FRACTION):
                    reasons.append(f"{name} restore lacks a passing same-route TCP fraction of at least 0.7")
        verdict = "failed" if reasons else "passed" if overlap else "insufficient-overlap"
        if not overlap and not failure:
            reasons.extend(f"{name} restore lacks concurrent admissions, publications, or replica catch-up evidence"
                           for name in requested if not windows[name]["concurrentRestoreAndCatchUpVerified"])
        self.report.update(recordedAt=utc_now(), requestedWindows=list(requested), budgets=budgets, verdict=verdict,
                           reasons=reasons, selectionBytes=largest.get("selectionBytes", 0),
                           configuredCacheBytes=largest.get("configuredCacheBytes"), selectionExceedsCache=exceeds,
                           stablePaginationAndRestartVerified=stable, interruptedBatchRetries=interrupted,
                           exactVersionsAndChecksumsVerified=exact, concurrentRestoreAndCatchUpVerified=overlap,
                           leasePinAcrossExpiryVerified=pinned)
        for key in (*BYTE_TOTALS, "totalRestoredBytes"):
            self.report[key] = sum(window[key] for window in windows.values())
        for key in ("peakPhysicalCacheBytes", "peakStagingBytes"):
            self.report[key] = max((window[key] for window in windows.values() if window.get(key) is not None), default=None)
        self.save_artifact(EVIDENCE, self.report)
        # The bundle describes this one restore slice. Full Track 1 requires paired installed evidence.
        track_verdict = "fail" if verdict == "failed" else "blocked"
        save_record(self.output, MANIFEST, {"schemaVersion": 1, "executionMode": "live", "verdict": track_verdict,
                    "recordedAt": self.report["recordedAt"],
                    "release": {**RELEASE_CONTRACT, **(self.identity or {"tag": self.options.release_tag})},
                    "tracks": {"populated": {"verdict": track_verdict, "results": {"evidence": [EVIDENCE]},
                                             "note": "Restore campaign only. Full populated qualification requires paired "
                                                     "installed trials and exact-release verification."}},
                    "artifacts": self.artifacts})


def valid_timeout(value):
    return type(value) in (int, float) and 0 < value <= sys.float_info.max


def run_campaign(options, *, restart_hook=None, lease_expiry_hook=None, telemetry_probe=None, expected_items=None,
                 clock=time.monotonic):
    """Run against an approved isolated instance. Hooks receive copies of sanitized audit context.

    The telemetry probe reports measured peaks and overlap over the supplied UTC interval.
    A lease hook must witness an active pin at expiry while the file response is open.
    The restart hook must witness a changed writer identity and readiness. An interruption hook arms one batch.
    """
    release_selector_fields(options.release_tag)
    identity = {}
    if is_commit(options.release_tag):
        receipt = options.release_receipt
        require(isinstance(receipt, dict) and isinstance(receipt.get("release"), dict),
                "a pinned commit requires --release-proof with the local build verification receipt")
        require(telemetry_probe is not None, "a pinned commit requires --telemetry-command to observe the installed identity")
        release = receipt["release"]
        check_release_selection(release, options.release_tag)
        check_release_receipt(receipt, release, "--release-proof")
        require(all(release.get(key) == value for key, value in RELEASE_CONTRACT.items()),
                "local build receipt differs from the Wave 4 release contract")
        identity = commit_identity(release)
    else:
        require(options.release_receipt is None, "--release-proof requires a pinned commit")
    requested = selections(options)
    require((options.restart_after_batch is None) == (restart_hook is None)
            and (options.restart_after_batch is None or
                 (type(options.restart_after_batch) is int and options.restart_after_batch > 0)),
            "restore restart needs a positive batch number and an isolated writer hook")
    require(type(options.max_batch_retries) is int and 0 <= options.max_batch_retries <= 10
            and type(options.retry_delay_seconds) in (int, float) and 0 <= options.retry_delay_seconds <= 5
            and valid_timeout(options.timeout_seconds) and valid_timeout(options.lease_expiry_timeout_seconds),
            "invalid restore retry or timeout configuration")
    require(type(options.pin_min_bytes) is int and 2 <= options.pin_min_bytes <= LONG_MAX,
            "restore pin minimum must be at least two bytes")
    require(options.interrupt_batch_hook is None or callable(options.interrupt_batch_hook),
            "restore interruption hook must be callable")
    require(options.configured_cache_bytes is None or
            (type(options.configured_cache_bytes) is int and 0 < options.configured_cache_bytes <= LONG_MAX),
            "configured restore cache bytes must be positive")
    baseline = options.same_route_tcp_mbps
    require(baseline is None or (type(baseline) in (int, float, Decimal)
            and (type(baseline) is not Decimal or baseline.is_finite()) and 0 < baseline <= sys.float_info.max
            and float(baseline) > 0),
            "same-route TCP Mbps must be positive and finite")
    if expected_items is not None:
        require(isinstance(expected_items, dict) and requested.keys() <= expected_items.keys(),
                "expected restore items must cover each requested window")
        expected_items = {name: read_expected(expected_items[name]) for name in requested}
    api = RestoreApi(options.base_url, owner_headers(options.owner_headers), options.allow_loopback_http,
                     options.timeout_seconds)
    with evidence_directory(options.output) as output:
        campaign = Campaign(options, api, output, restart_hook, lease_expiry_hook, telemetry_probe, clock, identity)
        try:
            campaign.preflight()
            for name, selection in requested.items():
                campaign.run_window(name, selection, expected_items[name] if expected_items is not None else None)
        except KeyboardInterrupt:
            campaign.finish(requested, "restore campaign interrupted")
            raise
        except QualificationError as error:
            campaign.finish(requested, str(error))
            raise
        campaign.finish(requested, None)
        return campaign.report


def command_hook(command, timeout):
    try:
        arguments = shlex.split(command)
    except ValueError:
        raise QualificationError("invalid restore hook command") from None
    require(arguments, "restore hook command is empty")

    def run(context):
        child = subprocess.run(arguments, input=encode(context), check=True, timeout=timeout,
                               stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        require(len(child.stdout) <= MAX_JSON, "restore hook observation is too large")
        return decode(child.stdout)

    return run


def decimal_argument(value):
    try:
        return Decimal(value)
    except InvalidOperation:
        raise argparse.ArgumentTypeError("expected a decimal number") from None


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False, epilog=(
        "Telemetry command JSON fields are configuredCacheBytes, peakPhysicalCacheBytes, peakStagingBytes, "
        "concurrentAdmissionsCount, concurrentPublicationsCount, and concurrentCatchUpCount. Measure overlap where "
        "restore and catch-up run together. Lease expiry JSON must witness expiryObserved and pinActiveAtExpiry. "
        "Restart JSON must give distinct writerBefore and writerAfter identities and ready=true. "
        "Batch interruption JSON must report triggered as a boolean after arming the upcoming batch. "
        "Each command receives its audit context as JSON on stdin and runs without a shell. "
        "The restore-campaign.json bundle references the driver result and checkpoints for the wider qualification."))
    parser.add_argument("--base-url", required=True, help="approved isolated CameraAgent origin")
    add_release_arguments(parser, default_help=f"default: {BASELINE_TAG}")
    parser.add_argument("--release-proof", type=Path, help="owner-only local build verification receipt for a pinned commit")
    parser.add_argument("--owner-headers", default=os.environ.get("OWNER_HEADERS"), type=Path,
                        help="private curl-format header file (defaults to OWNER_HEADERS)")
    parser.add_argument("--output", required=True, type=Path, help="new or empty private evidence directory")
    parser.add_argument("--to-utc", required=True, help="exclusive UTC endpoint for the hour, day, and week selections")
    parser.add_argument("--window", choices=WINDOW_HOURS, help="run just the named selection window")
    parser.add_argument("--from-utc", help="explicit inclusive UTC endpoint for a single selected window")
    parser.add_argument("--purpose", choices=("All", "Display", "Reprocess"), default="All")
    parser.add_argument("--role", action="append", default=[], help="select a publication role (repeatable)")
    parser.add_argument("--page-size", type=int, default=16)
    parser.add_argument("--restart-after-batch", type=int)
    parser.add_argument("--restart-command", help="isolated writer restart command that witnesses the restart and readiness")
    parser.add_argument("--lease-expiry-command", help="observation command run with a file stream open")
    parser.add_argument("--lease-expiry-timeout-seconds", type=float, default=DEFAULT_LEASE_EXPIRY_TIMEOUT_SECONDS,
                        help=f"lease expiry observation timeout (default {DEFAULT_LEASE_EXPIRY_TIMEOUT_SECONDS} seconds)")
    parser.add_argument("--pin-min-bytes", type=int, default=DEFAULT_PIN_MIN_BYTES,
                        help=f"minimum member bytes for the pin observation (default {DEFAULT_PIN_MIN_BYTES})")
    parser.add_argument("--interrupt-batch-command", help="arm an interruption before the first batch request")
    parser.add_argument("--telemetry-command", help="observation command for the completed restore interval")
    parser.add_argument("--expected-items", type=Path, help="0600 JSON object of window arrays of input, bytes, and version")
    parser.add_argument("--configured-cache-bytes", type=int)
    parser.add_argument("--same-route-tcp-mbps", type=decimal_argument)
    parser.add_argument("--max-batch-retries", type=int, default=2)
    parser.add_argument("--retry-delay-seconds", type=float, default=1)
    parser.add_argument("--timeout-seconds", type=float, default=300, help="HTTP and other hook timeouts in seconds")
    parser.add_argument("--allow-loopback-http", action="store_true")
    args = parser.parse_args(argv)
    try:
        release_tag = select_release(args)
        require(args.owner_headers is not None, "set OWNER_HEADERS or pass --owner-headers")
        hooks = {}
        for name, command, timeout in (("restart_hook", args.restart_command, args.timeout_seconds),
                                       ("lease_expiry_hook", args.lease_expiry_command, args.lease_expiry_timeout_seconds),
                                       ("telemetry_probe", args.telemetry_command, args.timeout_seconds)):
            if command is not None:
                hooks[name] = command_hook(command, timeout)
        interrupt = (command_hook(args.interrupt_batch_command, args.timeout_seconds)
                     if args.interrupt_batch_command is not None else None)
        expected = (decode(read_private_file(args.expected_items, "expected restore items", MAX_EXPECTED_ITEMS_JSON))
                    if args.expected_items else None)
        receipt = (decode(read_private_file(args.release_proof, "local build verification receipt", MAX_JSON))
                   if args.release_proof else None)
        options = CampaignOptions(args.base_url, args.owner_headers, args.output, args.to_utc, window=args.window,
                                  from_utc=args.from_utc, purpose=args.purpose, roles=tuple(args.role), page_size=args.page_size,
                                  restart_after_batch=args.restart_after_batch, max_batch_retries=args.max_batch_retries,
                                  retry_delay_seconds=args.retry_delay_seconds, timeout_seconds=args.timeout_seconds,
                                  lease_expiry_timeout_seconds=args.lease_expiry_timeout_seconds, pin_min_bytes=args.pin_min_bytes,
                                  configured_cache_bytes=args.configured_cache_bytes, same_route_tcp_mbps=args.same_route_tcp_mbps,
                                  allow_loopback_http=args.allow_loopback_http, interrupt_batch_hook=interrupt,
                                  release_tag=release_tag, release_receipt=receipt)
        report = run_campaign(options, expected_items=expected, **hooks)
        print(report["verdict"])
        for reason in report["reasons"]:
            print(reason, file=sys.stderr)
        return 0 if report["verdict"] == "passed" else 1
    except (QualificationError, ValueError) as error:
        print(str(error), file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("restore campaign interrupted", file=sys.stderr)
        return 130


if __name__ == "__main__":
    sys.exit(main())
