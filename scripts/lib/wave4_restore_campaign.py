"""Drive the Wave 4 Silo Restore API and record private qualification evidence."""

import argparse
from contextlib import contextmanager, suppress
from dataclasses import dataclass
import datetime as dt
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
from typing import Optional
from urllib.parse import urlsplit


RESTORE = "/api/v1/operations/silo/restore/"
EVIDENCE = "restore-campaign-evidence.json"
WINDOW_HOURS = {"hour": 1, "day": 24, "week": 168}
MIN_MBPS = 655
MIN_TCP_FRACTION = 0.7
MAX_JSON = 32 * 1024 * 1024
LONG_MAX = (1 << 63) - 1
SHA256 = re.compile(r"[0-9a-f]{64}")
UTC = re.compile(r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(\.[0-9]{1,7})?(?:Z|\+00:00)")
HEADER = re.compile(r"[!#$%&'*+.^_`|~0-9A-Za-z-]+")
RESERVED_HEADERS = {"host", "content-type", "content-length", "transfer-encoding", "connection", "expect",
                    "upgrade", "te", "trailer", "proxy-authorization", "proxy-connection"}
OVERLAP_COUNTS = ("concurrentAdmissionsCount", "concurrentPublicationsCount", "concurrentCatchUpCount")
TELEMETRY_FIELDS = ("configuredCacheBytes", "peakPhysicalCacheBytes", "peakStagingBytes", *OVERLAP_COUNTS)
TEMPORARY_STATES = {"retrieval-required", "temporarily-unavailable", "availability-changed"}
FATAL_STATES = {"missing", "policy-expired", "integrity-failed", "conflict", "cache-limit", "space-unavailable",
                "cache-unavailable", "cache-in-use", "unverified", "dependency-cycle"}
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
    return dt.datetime.now(dt.timezone.utc).isoformat().replace("+00:00", "Z")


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
        self.port = origin.port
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
    def post(self, route, payload):
        connection = (http.client.HTTPSConnection(self.host, self.port, timeout=self.timeout, context=self.tls)
                      if self.https else http.client.HTTPConnection(self.host, self.port, timeout=self.timeout))
        connection.set_debuglevel(0)
        try:
            connection.request("POST", RESTORE + route, encode(payload), self.headers)
            with connection.getresponse() as response:
                if 300 <= response.status < 400:
                    raise QualificationError(f"restore {route} refused an HTTP redirect")
                if response.status == 503 and route != "file":
                    raise RetryableRestore(route, "HTTP 503")
                if response.status == 409:
                    body = self.read_json(response, route) if response.length != 0 else None
                    state = body.get("state") if isinstance(body, dict) else None
                    if state == "retrieval-required":
                        raise RetryableRestore(route, "retrieval-required")
                    if state == "integrity-failed":
                        raise QualificationError(f"restore {route} integrity-failed (HTTP 409)")
                require(response.status == 200, f"restore {route} refused (HTTP {response.status})")
                yield response
        except (ssl.SSLError, http.client.InvalidURL):
            raise QualificationError(f"restore {route} could not establish a verified connection") from None
        except (OSError, http.client.HTTPException):
            if route != "file":
                raise RetryableRestore(route, "interrupted response") from None
            raise QualificationError("restore file stream was interrupted") from None
        finally:
            connection.close()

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
                first = response.read(1)
                require(first, "restore file byte length mismatch")
                digest.update(first)
                received = len(first)
                on_open()
            while True:
                chunk = response.read(256 * 1024)
                if not chunk:
                    break
                received += len(chunk)
                require(received <= length, "restore file byte length mismatch")
                digest.update(chunk)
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
    versions = set()
    for entry in objects:
        if entry.version is not None:
            exact_version = locator(entry.version)
            require(exact_version not in versions, "restore page repeated an exact object version")
            versions.add(exact_version)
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
    versions: set
    publications: dict
    length: int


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
    return PlanPage(page, next_page, selection_sha, availability_sha, items, versions, publications,
                    sum(entry.length for entry in objects))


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
    same_route_tcp_mbps: Optional[float] = None
    allow_loopback_http: bool = False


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


def call_hook(hook, context, purpose):
    try:
        return hook(dict(context))
    except Exception:
        raise QualificationError(f"restore {purpose} hook failed") from None


class Campaign:
    def __init__(self, options, api, output, restart_hook, lease_expiry_hook, telemetry_probe, clock):
        self.options = options
        self.api = api
        self.output = output
        self.restart_hook = restart_hook
        self.lease_expiry_hook = lease_expiry_hook
        self.telemetry_probe = telemetry_probe
        self.clock = clock
        self.report = {"formatVersion": 1, "windows": {}, "restartCheckpointAudit": None, "leasePinAudit": None,
                       "sameRouteTcpMbps": options.same_route_tcp_mbps,
                       "thresholds": {"restoreMbps": MIN_MBPS, "restoreToTcpFraction": MIN_TCP_FRACTION}}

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
        versions = set()
        publications = set()
        cursor = None
        while True:
            page = self.plan(self.request(selection, cursor), window)
            require(not planned.keys() & page.items.keys(), "restore pagination repeated an input identity")
            require(not versions.intersection(page.versions), "restore pagination repeated an exact object version")
            require(not publications.intersection(page.publications), "restore pagination repeated a publication")
            planned.update(page.items)
            versions.update(page.versions)
            publications.update(page.publications)
            pages.append(page)
            cursor = page.next
            if cursor is None:
                break
        require(planned and publications, "restore plan selected no verifiable items")
        if expected is not None:
            require(planned == expected, "restore plan is missing or differs from expected exact items")
        window.update(selectionBytes=sum(page.length for page in pages), expectedItems=len(planned),
                      plannedPages=len(pages), expectedItemsSource="provided" if expected is not None else "plan",
                      selectionSha256=pages[0].selection_sha, availabilitySha256=pages[0].availability_sha,
                      frozenSelectionSha256=fingerprint([page.selection_sha for page in pages]))
        return pages

    def refresh(self, request, frozen, window):
        current = self.plan(request, window)
        require(current.selection_sha == frozen.selection_sha, "restore selectionSha256 changed for a frozen page")
        require(current.next == frozen.next and current.items == frozen.items and current.publications == frozen.publications,
                "restore plan changed the frozen identities, exact versions, or pagination")
        return current

    def exercise_pin(self, name, number, item):
        audit = {"window": name, "batch": number, "inputSha256": item["sha256"], "verified": False}
        self.report["leasePinAudit"] = audit
        witness = call_hook(self.lease_expiry_hook, audit, "lease-expiry")
        require(isinstance(witness, dict) and witness.get("expiryObserved") is True
                and witness.get("pinActiveAtExpiry") is True, "restore lease expiry and active pin were not witnessed")
        audit.update(expiryObserved=True, pinActiveAtExpiry=True, witnessedAt=utc_now())

    def batch(self, name, number, selection, frozen, preview, window):
        request = self.request(selection, frozen.page)
        for attempt in range(self.options.max_batch_retries + 1):
            try:
                payload = {"request": request, "selectionSha256": frozen.selection_sha,
                           "availabilitySha256": preview.availability_sha}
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
                if state == "incomplete" and returned_next is None:
                    for reason in ("retrieval-required", "availability-changed", "temporarily-unavailable"):
                        if any(entry.state == reason for entry in objects):
                            raise RetryableRestore("batch", reason)
                require(state == "complete" and returned_next == frozen.next
                        and all(entry.state == "verified" for entry in objects),
                        "restore batch did not verify the whole page and its planned next cursor")
                confirmed = self.refresh(request, frozen, window).availability_sha if availability_changed else None
                for entry in objects:
                    for item in entry.inputs:
                        exercise = (self.lease_expiry_hook is not None and self.report["leasePinAudit"] is None
                                    and entry.length > 1)
                        on_open = (lambda: self.exercise_pin(name, number, item)) if exercise else None
                        self.api.verify_file(item, entry.length, on_open)
                        if exercise:
                            self.report["leasePinAudit"]["verified"] = True
                return objects, payload["availabilitySha256"], confirmed
            except RetryableRestore as error:
                if attempt == self.options.max_batch_retries:
                    raise QualificationError(f"restore batch retry limit reached ({error.reason})") from None
                window["retryAudit"].append({"batch": number, "route": error.route, "retry": attempt + 1,
                                             "reason": error.reason})
                if error.route == "batch" and error.reason in ("HTTP 503", "interrupted response", "temporarily-unavailable"):
                    window["interruptedBatchRetries"] += 1
                self.pause(attempt)
                if error.reason in ("retrieval-required", "availability-changed"):
                    preview = self.refresh(request, frozen, window)

    def restart(self, name, number, checkpoint, checksum, selection, page, upcoming, window):
        audit = {"window": name, "afterBatch": number, "checkpointFile": checkpoint, "checkpointSha256": checksum,
                 "nextCursorSha256": fingerprint(page.next), "startedAt": utc_now(), "verified": False}
        self.report["restartCheckpointAudit"] = audit
        call_hook(self.restart_hook, audit, "isolated writer restart")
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
        start = self.clock()
        pages = self.freeze(selection, window, expected)
        resumed = None
        previous_checksum = None
        for index, frozen in enumerate(pages):
            number = index + 1
            upcoming = pages[number] if frozen.next is not None else None
            objects, availability, confirmed = self.batch(name, number, selection, frozen, resumed or frozen, window)
            reused = sum(item.length for item in objects if item.reused)
            remote = sum(item.length for item in objects if not item.reused and item.version["tier"] != "local")
            local = sum(item.length for item in objects if not item.reused and item.version["tier"] == "local")
            items = [frozen.items[key] for key in sorted(frozen.items)]
            checkpoint = f"restore-checkpoint-{name}-{number:06}.json"
            # Each checkpoint commits one page and links to the previous page without rewriting prior receipts.
            checksum = save_record(self.output, checkpoint, {"window": name, "batch": number, "page": frozen.page,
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
                                      "verifiedItems": len(items),
                                      "cacheReuseBytes": reused, "verifiedRemoteBytes": remote, "verifiedLocalBytes": local})
            window["cacheReuseBytes"] += reused
            window["verifiedRemoteBytes"] += remote
            window["verifiedLocalBytes"] += local
            window["totalRestoredBytes"] += reused + remote + local
            window["verifiedItems"] += len(items)
            resumed = None
            if (upcoming is not None and number == self.options.restart_after_batch
                    and self.report["restartCheckpointAudit"] is None):
                resumed = self.restart(name, number, checkpoint, checksum, selection, frozen, upcoming, window)
        require(window["verifiedItems"] == window["expectedItems"] and window["totalRestoredBytes"] == window["selectionBytes"],
                "restore stream did not cover the complete frozen selection")
        window["exactVersionsAndChecksumsVerified"] = True
        elapsed = self.clock() - start
        require(0 < elapsed < float("inf"), "restore elapsed time must be positive and finite")
        window.update(endedAt=utc_now(), elapsedSeconds=elapsed,
                      restoreMbps=(window["verifiedRemoteBytes"] * 8) / (elapsed * 1_000_000))
        require(math.isfinite(window["restoreMbps"]), "restore throughput must be finite")
        baseline = self.options.same_route_tcp_mbps
        if baseline is not None:
            fraction = window["restoreMbps"] / baseline
            require(math.isfinite(fraction), "restore TCP fraction must be finite")
            window["restoreToTcpFraction"] = fraction
        context = {"window": name, "startedAt": window["startedAt"], "endedAt": window["endedAt"]}
        sample = call_hook(self.telemetry_probe, context, "telemetry") if self.telemetry_probe else {}
        require(isinstance(sample, dict), "restore telemetry must return an object")
        measurements = {key: count(sample, key) if key in sample else None for key in TELEMETRY_FIELDS}
        require(measurements["configuredCacheBytes"] != 0, "configured restore cache bytes must be positive")
        configured = self.options.configured_cache_bytes
        if configured is not None:
            require(measurements["configuredCacheBytes"] in (None, configured), "configured restore cache size disagrees with telemetry")
        else:
            configured = measurements["configuredCacheBytes"]
        measurements["configuredCacheBytes"] = configured
        window.update(measurements)
        window["selectionExceedsCache"] = configured is not None and window["selectionBytes"] > configured
        window["concurrentRestoreAndCatchUpVerified"] = all((measurements[key] or 0) > 0 for key in OVERLAP_COUNTS)

    def finish(self, requested, failure):
        windows = self.report["windows"]
        largest = max(windows.values(), key=lambda window: window["selectionBytes"], default={})
        configured = {window["configuredCacheBytes"] for window in windows.values()
                      if window.get("configuredCacheBytes") is not None}
        stable = bool((self.report["restartCheckpointAudit"] or {}).get("verified"))
        exact = all(windows.get(name, {}).get("exactVersionsAndChecksumsVerified", False) for name in requested)
        overlap = all(windows.get(name, {}).get("concurrentRestoreAndCatchUpVerified", False) for name in requested)
        exceeds = largest.get("selectionExceedsCache", False)
        fractions = [window["restoreToTcpFraction"] for window in windows.values() if "restoreToTcpFraction" in window]
        budgets = {f"restore{name.title()}Mbps": windows.get(name, {}).get("restoreMbps") for name in WINDOW_HOURS}
        budgets["restoreToTcpFraction"] = min(fractions) if len(fractions) == len(requested) else None
        reasons = [failure] if failure else []
        if not failure:
            if not stable:
                reasons.append("writer restart and multi-batch resumption were not verified")
            if not exceeds:
                reasons.append("no verified selection exceeded the configured cache size")
            if len(configured) > 1:
                reasons.append("configured cache size changed across restore windows")
            for name in requested:
                window = windows[name]
                if window["peakPhysicalCacheBytes"] is None or window["peakStagingBytes"] is None:
                    reasons.append(f"{name} restore lacks physical cache or staging peak measurements")
                if window["restoreMbps"] < MIN_MBPS:
                    reasons.append(f"{name} verified remote restore throughput is below 655 Mbps")
                if window.get("restoreToTcpFraction", 0) < MIN_TCP_FRACTION:
                    reasons.append(f"{name} restore lacks a passing same-route TCP fraction of at least 0.7")
        verdict = "failed" if reasons else "passed" if overlap else "insufficient-overlap"
        if not overlap and not failure:
            reasons.extend(f"{name} restore lacks concurrent admissions, publications, or replica catch-up evidence"
                           for name in requested if not windows[name]["concurrentRestoreAndCatchUpVerified"])
        self.report.update(recordedAt=utc_now(), requestedWindows=list(requested), budgets=budgets, verdict=verdict,
                           reasons=reasons, selectionBytes=largest.get("selectionBytes", 0),
                           configuredCacheBytes=largest.get("configuredCacheBytes"), selectionExceedsCache=exceeds,
                           stablePaginationAndRestartVerified=stable and exact,
                           exactVersionsAndChecksumsVerified=exact, concurrentRestoreAndCatchUpVerified=overlap,
                           leasePinAcrossExpiryVerified=bool((self.report["leasePinAudit"] or {}).get("verified")))
        for key in ("cacheReuseBytes", "verifiedRemoteBytes", "verifiedLocalBytes", "totalRestoredBytes", "interruptedBatchRetries"):
            self.report[key] = sum(window[key] for window in windows.values())
        for key in ("peakPhysicalCacheBytes", "peakStagingBytes"):
            self.report[key] = max((window[key] for window in windows.values() if window.get(key) is not None), default=None)
        save_record(self.output, EVIDENCE, self.report)


def run_campaign(options, *, restart_hook=None, lease_expiry_hook=None, telemetry_probe=None, expected_items=None,
                 clock=time.monotonic):
    """Run against an approved isolated instance. Hooks receive copies of sanitized audit context.

    The telemetry probe reports measured peaks and overlap over the supplied UTC interval.
    A lease hook must witness an active pin at expiry while the file response is open.
    """
    requested = selections(options)
    require((options.restart_after_batch is None) == (restart_hook is None)
            and (options.restart_after_batch is None or options.restart_after_batch > 0),
            "restore restart needs a positive batch number and an isolated writer hook")
    require(type(options.max_batch_retries) is int and 0 <= options.max_batch_retries <= 10
            and 0 <= options.retry_delay_seconds <= 5 and 0 < options.timeout_seconds < float("inf"),
            "invalid restore retry or timeout configuration")
    require(options.configured_cache_bytes is None or
            (type(options.configured_cache_bytes) is int and 0 < options.configured_cache_bytes <= LONG_MAX),
            "configured restore cache bytes must be positive")
    require(options.same_route_tcp_mbps is None or 0 < options.same_route_tcp_mbps < float("inf"),
            "same-route TCP Mbps must be positive and finite")
    if expected_items is not None:
        require(isinstance(expected_items, dict) and requested.keys() <= expected_items.keys(),
                "expected restore items must cover each requested window")
        expected_items = {name: read_expected(expected_items[name]) for name in requested}
    api = RestoreApi(options.base_url, owner_headers(options.owner_headers), options.allow_loopback_http,
                     options.timeout_seconds)
    with evidence_directory(options.output) as output:
        campaign = Campaign(options, api, output, restart_hook, lease_expiry_hook, telemetry_probe, clock)
        try:
            for name, selection in requested.items():
                campaign.run_window(name, selection, expected_items[name] if expected_items is not None else None)
            if lease_expiry_hook is not None:
                require(campaign.report["leasePinAudit"] is not None, "no restore file was suitable for the lease expiry exercise")
        except KeyboardInterrupt:
            campaign.finish(requested, "restore campaign interrupted")
            raise
        except QualificationError as error:
            campaign.finish(requested, str(error))
            raise
        campaign.finish(requested, None)
        return campaign.report


def command_hook(command, timeout, *, observation):
    try:
        arguments = shlex.split(command)
    except ValueError:
        raise QualificationError("invalid restore hook command") from None
    require(arguments, "restore hook command is empty")

    def run(context):
        child = subprocess.run(arguments, input=encode(context), check=True, timeout=timeout,
                               stdout=subprocess.PIPE if observation else subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if observation:
            require(len(child.stdout) <= MAX_JSON, "restore hook observation is too large")
            return decode(child.stdout)

    return run


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, epilog=(
        "Telemetry command JSON fields are configuredCacheBytes, peakPhysicalCacheBytes, peakStagingBytes, "
        "concurrentAdmissionsCount, concurrentPublicationsCount, and concurrentCatchUpCount. Measure overlap where "
        "restore and catch-up run together. Lease expiry command JSON must witness expiryObserved and pinActiveAtExpiry. "
        "Each command receives its audit context as JSON on stdin and runs without a shell."))
    parser.add_argument("--base-url", required=True, help="approved isolated CameraAgent origin")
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
    parser.add_argument("--restart-command", help="isolated writer restart command that waits for readiness")
    parser.add_argument("--lease-expiry-command", help="observation command run with a file stream open")
    parser.add_argument("--telemetry-command", help="observation command for the completed restore interval")
    parser.add_argument("--expected-items", type=Path, help="0600 JSON object of window arrays of input, bytes, and version")
    parser.add_argument("--configured-cache-bytes", type=int)
    parser.add_argument("--same-route-tcp-mbps", type=float)
    parser.add_argument("--max-batch-retries", type=int, default=2)
    parser.add_argument("--retry-delay-seconds", type=float, default=1)
    parser.add_argument("--timeout-seconds", type=float, default=300, help="HTTP and command timeout in seconds")
    parser.add_argument("--allow-loopback-http", action="store_true")
    args = parser.parse_args(argv)
    try:
        require(args.owner_headers is not None, "set OWNER_HEADERS or pass --owner-headers")
        hooks = {}
        for name, command, observation in (("restart_hook", args.restart_command, False),
                                           ("lease_expiry_hook", args.lease_expiry_command, True),
                                           ("telemetry_probe", args.telemetry_command, True)):
            if command is not None:
                hooks[name] = command_hook(command, args.timeout_seconds, observation=observation)
        expected = (decode(read_private_file(args.expected_items, "expected restore items", MAX_JSON))
                    if args.expected_items else None)
        options = CampaignOptions(args.base_url, args.owner_headers, args.output, args.to_utc, window=args.window,
                                  from_utc=args.from_utc, purpose=args.purpose, roles=tuple(args.role), page_size=args.page_size,
                                  restart_after_batch=args.restart_after_batch, max_batch_retries=args.max_batch_retries,
                                  retry_delay_seconds=args.retry_delay_seconds, timeout_seconds=args.timeout_seconds,
                                  configured_cache_bytes=args.configured_cache_bytes, same_route_tcp_mbps=args.same_route_tcp_mbps,
                                  allow_loopback_http=args.allow_loopback_http)
        report = run_campaign(options, expected_items=expected, **hooks)
        print(report["verdict"])
        for reason in report["reasons"]:
            print(reason, file=sys.stderr)
        return 0 if report["verdict"] == "passed" else 1
    except QualificationError as error:
        print(str(error), file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("restore campaign interrupted", file=sys.stderr)
        return 130
