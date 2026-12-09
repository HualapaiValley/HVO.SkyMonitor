"""Verify a Wave 4 evidence manifest and its files on a quiescent POSIX filesystem."""

import argparse
from contextlib import contextmanager
from dataclasses import dataclass
from datetime import datetime
from decimal import Decimal, InvalidOperation
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import sys
from uuid import UUID

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))
from wave4_release import (
    add_release_arguments, check_commit_binding, check_release_artifact, check_release_claims, check_release_selection,
    is_commit_release, select_release,
)

_EVIDENCE_DIR = Path(__file__).resolve().parents[2] / "docs" / "silo-qualification"
DEFAULT_SCHEMA = _EVIDENCE_DIR / "wave4-silo-qualification-evidence.schema.json"
DEFAULT_MANIFEST = _EVIDENCE_DIR / "examples" / "wave4-silo-qualification-evidence.example.json"
_DRAFT = "https://json-schema.org/draft/2020-12/schema"
_NANOSECOND = 1_000_000_000
_SECOND_FRACTION = Decimal("0.000000001")
_DIRECTORY_FLAGS = os.O_RDONLY | os.O_NOFOLLOW | os.O_DIRECTORY
_ANCESTOR_DIRECTORY_FLAGS = os.O_NOFOLLOW | os.O_DIRECTORY | getattr(
    os, "O_PATH", getattr(os, "O_SEARCH", os.O_RDONLY)
)
_TIMESTAMP = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]((?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9])"
    r"(?:\.([0-9]{1,9}))?([Zz]|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)
_ARTIFACT_PATH = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9._-]*(/[A-Za-z0-9_-][A-Za-z0-9._-]*)*")


class BundleError(ValueError):
    """The manifest or its filesystem evidence failed verification."""


class ConfigurationError(ValueError):
    """The schema or validator could not be configured."""


@dataclass(frozen=True)
class VerificationResult:
    execution_mode: str
    verdict: str
    schema_backend: str
    artifact_count: int


def _require(condition, message):
    if not condition:
        raise BundleError(message)


def _reject_constant(token):
    raise ValueError(f"invalid JSON constant {token}")


def _finite_number(token):
    if not math.isfinite(float(token)):
        raise ValueError(f"non-finite JSON number {token}")
    try:
        value = Decimal(token)
    except InvalidOperation as error:
        raise ValueError(f"JSON number has an unsupported exponent: {token}") from error
    # Keep fractional values exact, and use int for the Draft 2020-12 integer type.
    return int(value) if value == value.to_integral_value() else value


def _unique_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key {key!r}")
        result[key] = value
    return result


def _decode_json(source):
    return json.loads(
        source.read().decode("utf-8"),
        parse_constant=_reject_constant,
        parse_float=_finite_number,
        object_pairs_hook=_unique_keys,
    )


def _load_json(source, label, error_type):
    try:
        return _decode_json(source)
    except (OSError, ValueError, RecursionError) as error:
        raise error_type(f"{label}: {error}") from error


def _epoch_ns(value):
    """Parse RFC 3339 date-time without rounding its fractional seconds."""
    match = _TIMESTAMP.fullmatch(value)
    if match is None:
        raise ValueError("invalid RFC 3339 date-time syntax")
    day, clock, fraction, zone = match.groups()
    elapsed = datetime.fromisoformat(f"{day}T{clock}") - datetime(1970, 1, 1)
    seconds = elapsed.days * 86400 + elapsed.seconds
    if zone not in ("Z", "z"):
        offset = int(zone[1:3]) * 3600 + int(zone[4:6]) * 60
        seconds += -offset if zone[0] == "+" else offset
    return seconds * _NANOSECOND + int((fraction or "").ljust(9, "0"))


def _date_time(value):
    if isinstance(value, str):
        _epoch_ns(value)
    return True


def _checked_formats(validator, format_checker):
    formats = format_checker(formats=())
    formats.checks("date-time", raises=ValueError)(_date_time)
    probe = validator({"type": "string", "format": "date-time"}, format_checker=formats)
    valid = ("2024-02-29t00:00:00z", "2026-12-01T00:00:00.123456789+00:00")
    invalid = (
        "2026-02-30T00:00:00Z", "2026-12-31T24:00:00Z", "2026-12-01T00:60:00Z",
        "2026-12-01T00:00:60Z", "2026-12-01T00:00:00.1234567890Z", "2026-12-01T00:00:00",
    )
    if not all(map(probe.is_valid, valid)) or any(map(probe.is_valid, invalid)):
        raise ConfigurationError("jsonschema date-time format self-test failed")
    return formats


def _location(path):
    return "$" + "".join(
        f".{part}" if isinstance(part, str) and part.isidentifier() else f"[{part!r}]"
        for part in path
    )


class _SchemaViolation(BundleError):
    def __init__(self, path, message):
        super().__init__(f"{_location(path)}: {message}")


def _json_key(value):
    """JSON equality distinguishes booleans from numbers, even in containers."""
    if type(value) is bool:
        return (bool, value)
    if isinstance(value, list):
        return tuple(map(_json_key, value))
    if isinstance(value, dict):
        return frozenset((key, _json_key(item)) for key, item in value.items())
    return value


@contextmanager
def _guard_manifest_nesting(path):
    """Report recursion while processing manifest values as an evidence error."""
    try:
        yield
    except RecursionError as error:
        raise BundleError(f"manifest at {_location(path)}: validation exceeded the nesting limit") from error


_JSON_TYPES = {"object": dict, "array": list, "string": str, "boolean": bool, "null": type(None)}


def _is_type(value, name):
    kind = type(value)
    if name == "number":
        return kind in (int, Decimal)
    if name == "integer":
        return kind is int
    return kind is _JSON_TYPES[name]


def _string_list(value):
    return (
        isinstance(value, list)
        and all(isinstance(item, str) for item in value)
        and len(set(value)) == len(value)
    )


class _StdlibValidator:
    """Evaluate the Draft 2020-12 keywords used by the Wave 4 schema."""

    def __init__(self, schema):
        self.schema = schema
        self.definitions = schema.get("$defs", {})
        self._check_schema(schema, ())

    def _reference(self, value, path):
        match = re.fullmatch(r"#/\$defs/([A-Za-z0-9_-]+)", value) if isinstance(value, str) else None
        if match is None:
            self._unsupported(path, "only local #/$defs references are supported")
        name = match[1]
        if not isinstance(self.definitions, dict) or name not in self.definitions:
            raise ConfigurationError(f"invalid schema at {_location(path)}: unresolved reference {value!r}")
        return self.definitions[name]

    @staticmethod
    def _unsupported(path, message):
        raise ConfigurationError(
            f"schema at {_location(path)}: {message} in stdlib mode. Install jsonschema >= 4.2 for this schema."
        )

    def _check_schema(self, schema, path):
        if isinstance(schema, bool):
            return
        if not isinstance(schema, dict):
            raise ConfigurationError(f"invalid schema at {_location(path)}: expected an object or boolean")
        for keyword, value in schema.items():
            here = (*path, keyword)
            valid = True
            if keyword in ("$defs", "properties"):
                valid = isinstance(value, dict)
                if valid:
                    for name, rule in value.items():
                        self._check_schema(rule, (*here, name))
            elif keyword in ("allOf", "anyOf", "prefixItems"):
                valid = isinstance(value, list) and bool(value)
                if valid:
                    for index, rule in enumerate(value):
                        self._check_schema(rule, (*here, index))
            elif keyword in ("if", "then", "else", "not", "propertyNames", "items", "additionalProperties"):
                self._check_schema(value, here)
            elif keyword == "$ref":
                self._reference(value, here)
            elif keyword == "type":
                valid = isinstance(value, str) and value in (*_JSON_TYPES, "integer", "number")
            elif keyword in ("$schema", "title", "description", "$comment"):
                valid = isinstance(value, str)
            elif keyword == "pattern":
                valid = isinstance(value, str)
                if valid:
                    try:
                        re.compile(value)
                    except re.error as error:
                        raise ConfigurationError(f"invalid pattern at {_location(here)}: {error}") from error
            elif keyword == "format":
                if value != "date-time":
                    self._unsupported(here, f"unsupported format {value!r}")
            elif keyword == "required":
                valid = _string_list(value)
            elif keyword == "dependentRequired":
                valid = isinstance(value, dict) and all(map(_string_list, value.values()))
            elif keyword in ("minProperties", "minItems", "maxLength"):
                valid = _is_type(value, "integer") and value >= 0
            elif keyword in ("minimum", "maximum", "exclusiveMinimum"):
                valid = _is_type(value, "number")
            elif keyword == "enum":
                valid = isinstance(value, list) and bool(value)
            elif keyword == "uniqueItems":
                valid = isinstance(value, bool)
            elif keyword != "const":
                self._unsupported(here, f"unsupported keyword {keyword!r}")
            if not valid:
                raise ConfigurationError(f"invalid schema at {_location(here)}: invalid {keyword!r} value")

    def validate(self, value):
        self._validate(value, self.schema, ())

    def _matches(self, value, schema, path):
        try:
            self._validate(value, schema, path)
        except _SchemaViolation:
            return False
        return True

    def _validate(self, value, schema, path):
        if schema is False:
            raise _SchemaViolation(path, "value is not allowed")
        if schema is True:
            return
        if "$ref" in schema:
            name = schema["$ref"].rsplit("/", 1)[1]
            self._validate(value, self.definitions[name], path)
        if "type" in schema and not _is_type(value, schema["type"]):
            raise _SchemaViolation(path, f"expected {schema['type']}")
        if "const" in schema or "enum" in schema:
            with _guard_manifest_nesting(path):
                key = _json_key(value)
            if "const" in schema and key != _json_key(schema["const"]):
                raise _SchemaViolation(path, f"expected {schema['const']!r}")
            if "enum" in schema and key not in map(_json_key, schema["enum"]):
                raise _SchemaViolation(path, f"expected one of {schema['enum']!r}")
        for rule in schema.get("allOf", ()):
            self._validate(value, rule, path)
        if "anyOf" in schema and not any(self._matches(value, rule, path) for rule in schema["anyOf"]):
            required = [rule.get("required") for rule in schema["anyOf"] if isinstance(rule, dict)]
            hint = f" (required fields for alternatives {required!r})" if any(required) else ""
            raise _SchemaViolation(path, f"no anyOf alternative matched{hint}")
        if "not" in schema and self._matches(value, schema["not"], path):
            raise _SchemaViolation(path, "value matches a forbidden schema")
        if "if" in schema:
            branch = "then" if self._matches(value, schema["if"], path) else "else"
            self._validate(value, schema.get(branch, True), path)

        if isinstance(value, dict):
            self._object(value, schema, path)
        elif isinstance(value, list):
            self._array(value, schema, path)
        elif isinstance(value, str):
            if "maxLength" in schema and len(value) > schema["maxLength"]:
                raise _SchemaViolation(path, f"string exceeds {schema['maxLength']} characters")
            if "pattern" in schema and re.search(schema["pattern"], value) is None:
                raise _SchemaViolation(path, f"expected pattern {schema['pattern']!r}")
            if "format" in schema:
                try:
                    _date_time(value)
                except ValueError as error:
                    raise _SchemaViolation(path, f"invalid RFC 3339 date-time: {error}") from error
        elif _is_type(value, "number"):
            for key, violates in (
                ("minimum", lambda bound: value < bound),
                ("maximum", lambda bound: value > bound),
                ("exclusiveMinimum", lambda bound: value <= bound),
            ):
                if key in schema and violates(schema[key]):
                    raise _SchemaViolation(path, f"value violates {key} {schema[key]}")

    def _object(self, value, schema, path):
        if len(value) < schema.get("minProperties", 0):
            raise _SchemaViolation(path, f"expected at least {schema['minProperties']} properties")
        for name in schema.get("required", ()):
            if name not in value:
                raise _SchemaViolation(path, f"missing required property {name!r}")
        for name, dependencies in schema.get("dependentRequired", {}).items():
            if name in value:
                for dependency in dependencies:
                    if dependency not in value:
                        raise _SchemaViolation(path, f"{name!r} requires {dependency!r}")
        properties = schema.get("properties", {})
        additional = schema.get("additionalProperties", True)
        for name, item in value.items():
            here = (*path, name)
            if "propertyNames" in schema:
                self._validate(name, schema["propertyNames"], here)
            self._validate(item, properties.get(name, additional), here)

    def _array(self, value, schema, path):
        if len(value) < schema.get("minItems", 0):
            raise _SchemaViolation(path, f"expected at least {schema['minItems']} items")
        if schema.get("uniqueItems"):
            with _guard_manifest_nesting(path):
                unique = len(set(map(_json_key, value))) == len(value)
            if not unique:
                raise _SchemaViolation(path, "array items must be unique")
        prefix = schema.get("prefixItems", ())
        items = schema.get("items", True)
        for index, item in enumerate(value):
            self._validate(item, prefix[index] if index < len(prefix) else items, (*path, index))


def _validate_schema(bundle, schema, require_jsonschema):
    if not isinstance(schema, dict) or schema.get("$schema", _DRAFT) != _DRAFT:
        raise ConfigurationError(f"expected a Draft 2020-12 schema object ({_DRAFT})")

    try:
        from jsonschema import Draft202012Validator, FormatChecker
        from jsonschema.exceptions import SchemaError, ValidationError
    except Exception as error:
        absent = isinstance(error, ModuleNotFoundError) and error.name == "jsonschema"
        if require_jsonschema or not absent:
            raise ConfigurationError(f"a working jsonschema >= 4.2 is required: {error}") from error
        _StdlibValidator(schema).validate(bundle)
        return "stdlib"

    try:
        Draft202012Validator.check_schema(schema)
        formats = _checked_formats(Draft202012Validator, FormatChecker)
        probe = Draft202012Validator({"type": "array", "uniqueItems": True})
        # Older jsonschema releases checked only the first sorted pair for duplicates.
        duplicates = (["a", "b", "a"], ["b", "a", "b"])
        rejects_duplicates = all(probe.is_valid(items) is False for items in duplicates)
        if not rejects_duplicates or probe.is_valid(["a", "b"]) is not True:
            raise ConfigurationError("jsonschema uniqueItems self-test failed. Install jsonschema >= 4.2.")
        Draft202012Validator(schema, format_checker=formats).validate(bundle)
    except SchemaError as error:
        raise ConfigurationError(f"invalid schema at {_location(error.absolute_path)}: {error.message}") from error
    except ValidationError as error:
        raise _SchemaViolation(error.absolute_path, error.message) from error
    except ConfigurationError:
        raise
    except Exception as error:
        # jsonschema releases expose reference-resolution failures through different exception types.
        raise ConfigurationError(f"jsonschema could not evaluate the Wave 4 schema: {error}") from error
    return "jsonschema"


def _utc_ns(value, field):
    _require(value.endswith(("Z", "z")), f"{field}: expected a UTC timestamp ending in Z or z")
    try:
        return _epoch_ns(value)
    except ValueError as error:
        raise BundleError(f"{field}: invalid RFC 3339 UTC timestamp ({error})") from error


def _boot_id(value, field):
    # The Wave 4 contract records canonical lowercase UUIDs.
    try:
        boot = UUID(value)
    except ValueError as error:
        raise BundleError(f"{field}: invalid boot ID UUID") from error
    _require(str(boot) == value, f"{field}: expected a canonical lowercase boot ID UUID")
    return boot


def _recovery_ns(seconds):
    # Avoid constructing a large denominator for tiny positive decimal durations.
    if 0 < seconds <= _SECOND_FRACTION:
        return 1
    numerator, denominator = seconds.as_integer_ratio()
    return -(-(numerator * _NANOSECOND) // denominator)


def _verify_power_loss(results, recorded_at):
    start = _utc_ns(results["authorizedFromUtc"], "powerLoss.authorizedFromUtc")
    end = _utc_ns(results["authorizedUntilUtc"], "powerLoss.authorizedUntilUtc")
    _require(start < end, "powerLoss: invalid power-cut authorization interval")
    windows = sorted(
        (_utc_ns(row["cutUtc"], f"powerLoss.{name}.cutUtc"), name, row)
        for name, row in results["faultWindows"].items()
    )
    seen_boots = set()
    previous_after = None
    latest_completion = start
    for cut, name, row in windows:
        label = f"powerLoss.{name}"
        gap = cut - _utc_ns(row["checkpointUtc"], f"{label}.checkpointUtc")
        _require(start <= cut <= end, f"{label}: cut is outside the authorized UTC interval")
        _require(gap >= 0, f"{label}: checkpoint is after the cut")
        _require(gap <= 2 * _NANOSECOND, f"{label}: checkpoint is more than 2 seconds before the cut")
        _require(cut >= latest_completion, f"{label}: cut precedes the previous window's recovery completion")
        before = _boot_id(row["bootIdBefore"], f"{label}.bootIdBefore")
        after = _boot_id(row["bootIdAfter"], f"{label}.bootIdAfter")
        _require(before == previous_after or before not in seen_boots, f"{label}: bootIdBefore reuses a retired boot ID")
        _require(after != before, f"{label}: bootIdAfter must differ from bootIdBefore")
        _require(after not in seen_boots, f"{label}: bootIdAfter reuses a previously observed boot ID")
        seen_boots.update((before, after))
        previous_after = after
        _require(
            row["witnessedAdmissions"] == row["verifiedAdmissions"]
            and row["witnessedPublications"] == row["verifiedPublications"],
            f"{label}: missing witness confirmations",
        )
        _require(
            row["interruptedGroups"] == row["visibleCompleteGroups"] + row["hiddenGroups"],
            f"{label}: interrupted groups not reconciled",
        )
        elapsed = row["elapsedFromCutSeconds"]
        _require(
            row["verificationSeconds"] <= elapsed <= results["recoveryLimitSeconds"],
            f"{label}: recovery time outside the approved limit",
        )
        latest_completion = cut + _recovery_ns(elapsed)
    _require(recorded_at >= latest_completion, "recordedAt precedes power-loss recovery completion")


def _verify_canary(results, tracks, *, dev):
    for prerequisite in ("populated", "powerLoss"):
        if prerequisite in tracks:
            _require(tracks[prerequisite]["verdict"] == "pass", f"canary: declared {prerequisite} prerequisite must pass")

    if not dev:
        authorization_refs = {
            results[field].strip() for field in ("labAuthorizationRef", "siteAuthorizationRef", "siteSignOffRef")
        }
        _require(len(authorization_refs) == 3, "canary: lab authorization, site authorization and sign-off must be distinct")
        _utc_ns(results["retentionStartUtc"], "canary.retentionStartUtc")
    for stage in (("rehearsal",) if dev else ("rehearsal", "site")):
        row = results[stage]
        _require(row["interruptionSeconds"] <= row["interruptionLimitSeconds"], f"canary {stage}: interruption exceeds limit")
        _require(row["minimumFreeBytes"] >= row["freeBytesFloor"], f"canary {stage}: free bytes below floor")
        _require(row["observationSeconds"] >= row["observationMinimumSeconds"], f"canary {stage}: observation below minimum")


def _verify_results(bundle):
    tracks = bundle["tracks"]
    verdicts = {track["verdict"] for track in tracks.values()}
    expected = "fail" if "fail" in verdicts else "pass" if verdicts == {"pass"} else "blocked"
    _require(bundle["verdict"] == expected, f"run verdict must be {expected} for the declared track verdicts")
    _require(bundle["executionMode"] != "synthetic-example" or "pass" not in verdicts, "synthetic-example cannot pass")
    recorded_at = _utc_ns(bundle["recordedAt"], "recordedAt")
    references = set()
    if "verificationEvidence" in bundle["release"]:
        references.add(bundle["release"]["verificationEvidence"])
    for name, track in tracks.items():
        results = track.get("results", {})
        check_release_claims(results, bundle["release"], f"{name} results")
        references.update(results.get("evidence", ()))
        if track["verdict"] != "pass":
            continue
        if name == "populated":
            references.add(results["publicationPowerLossEvidence"])
            for platform, row in results["platforms"].items():
                budgets = row["budgets"]
                _require(budgets["publicationP95Seconds"] <= budgets["publicationP99Seconds"], f"{platform}: publication p95 exceeds p99")
        elif name == "powerLoss":
            _verify_power_loss(results, recorded_at)
        elif name == "canary":
            _verify_canary(results, tracks, dev=is_commit_release(bundle["release"]))
            references.update(results["qualificationEvidence"].values())
    return references


def _stamp(info):
    # Reading files can change access time.
    return (info.st_dev, info.st_ino, info.st_mode, info.st_nlink, info.st_uid, info.st_gid,
            info.st_size, info.st_mtime_ns, info.st_ctime_ns)


def _unchanged(condition, label):
    _require(condition, f"bundle changed during verification at {label!r}. Quiesce the bundle and retry.")


def _regular_file(info, label):
    _require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, f"expected a regular file without links: {label!r}")


@contextmanager
def _open_bundle_root(root):
    parts = root.parts[1:]
    directory_fd = os.open(root.anchor, _ANCESTOR_DIRECTORY_FLAGS if parts else _DIRECTORY_FLAGS)
    try:
        for index, name in enumerate(parts, 1):
            flags = _DIRECTORY_FLAGS if index == len(parts) else _ANCESTOR_DIRECTORY_FLAGS
            child_fd = os.open(name, flags, dir_fd=directory_fd)
            os.close(directory_fd)
            directory_fd = child_fd
        yield directory_fd
    finally:
        os.close(directory_fd)


@contextmanager
def _open_bundle_file(directory_fd, name, info, label):
    _regular_file(info, label)
    descriptor = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory_fd)
    with os.fdopen(descriptor, "rb") as source:
        expected = _stamp(info)
        _unchanged(_stamp(os.fstat(source.fileno())) == expected, label)
        os.set_blocking(source.fileno(), True)
        yield source
        _unchanged(_stamp(os.fstat(source.fileno())) == expected, label)


def _owner_only(info, label):
    mode = stat.S_IMODE(info.st_mode)
    _require(mode & 0o077 == 0, f"live bundle needs owner-only permissions at {label!r} (mode {mode:04o})")


def _inventory(root_fd, root_info, live):
    """Yield names and metadata using directory descriptors anchored to the bundle root."""
    seen = {(root_info.st_dev, root_info.st_ino)}

    def walk(directory_fd, parent, parent_info):
        expected = _stamp(parent_info)
        _unchanged(_stamp(os.fstat(directory_fd)) == expected, parent.as_posix())
        with os.scandir(directory_fd) as entries:
            names = sorted(entry.name for entry in entries)
        for name in names:
            path = parent / name
            relative = path.as_posix()
            info = os.stat(name, dir_fd=directory_fd, follow_symlinks=False)
            identity = (info.st_dev, info.st_ino)
            _require(not stat.S_ISLNK(info.st_mode), f"symbolic link in bundle: {relative!r}")
            _require(info.st_dev == root_info.st_dev, f"entry crosses the bundle filesystem: {relative!r}")
            _require(identity not in seen, f"aliased bundle entry: {relative!r}")
            seen.add(identity)
            if live:
                _owner_only(info, relative)
            is_directory = stat.S_ISDIR(info.st_mode)
            if not is_directory:
                _regular_file(info, relative)
            yield relative, directory_fd, name, info
            if is_directory:
                child_fd = os.open(name, _DIRECTORY_FLAGS, dir_fd=directory_fd)
                try:
                    yield from walk(child_fd, path, info)
                finally:
                    os.close(child_fd)
        _unchanged(_stamp(os.fstat(directory_fd)) == expected, parent.as_posix())

    if live:
        _owner_only(root_info, ".")
    yield from walk(root_fd, Path("."), root_info)


def _verify_artifacts(root_fd, root_info, name, manifest_info, bundle, references):
    release = bundle["release"]
    live = bundle["executionMode"] == "live"
    required = check_commit_binding(release, bundle["tracks"])
    inspect_commit_artifacts = is_commit_release(release) and (live or required)
    expected = {}
    for entry in bundle["artifacts"]:
        relative = entry["path"]
        _require(len(relative) <= 512 and _ARTIFACT_PATH.fullmatch(relative), f"noncanonical artifact path: {relative!r}")
        _require(relative != name and relative not in expected, f"duplicate or reserved artifact path: {relative!r}")
        expected[relative] = entry["sha256"]
    unlisted = references - expected.keys()
    _require(not unlisted, f"unlisted evidence references: {sorted(unlisted)!r}")

    initial = {}
    for relative, directory_fd, filename, info in _inventory(root_fd, root_info, live):
        initial[relative] = _stamp(info)
        if relative == name:
            _unchanged(initial[relative] == _stamp(manifest_info), relative)
        elif not stat.S_ISDIR(info.st_mode):
            _require(relative in expected, f"unlisted file: {relative!r}")
            with _open_bundle_file(directory_fd, filename, info, relative) as source:
                digest = hashlib.file_digest(source, "sha256").hexdigest()
                _require(digest == expected.pop(relative), f"SHA-256 mismatch: {relative!r}")
                if inspect_commit_artifacts or (live and relative in references):
                    check_release_artifact(
                        source, release, relative, _decode_json,
                        decision2=relative == release.get("verificationEvidence"), live=live, required=required,
                    )
    _require(name in initial, f"manifest filename is not canonical inside the bundle: {name!r}")
    _require(not expected, f"missing files: {sorted(expected)!r}")

    final = {relative: _stamp(info) for relative, _, _, info in _inventory(root_fd, root_info, live)}
    if final != initial:
        for relative in sorted(initial.keys() | final.keys()):
            _unchanged(initial.get(relative) == final.get(relative), relative)


def verify_bundle(
    manifest: Path | str = DEFAULT_MANIFEST,
    schema: Path | str = DEFAULT_SCHEMA,
    *,
    require_jsonschema: bool = False,
    selection: str | None = None,
) -> VerificationResult:
    """Return the result for a valid bundle or raise BundleError or ConfigurationError."""
    schema = Path(schema)
    try:
        with schema.open("rb") as source:
            rules = _load_json(source, f"schema {schema}", ConfigurationError)
    except OSError as error:
        raise ConfigurationError(f"cannot open schema {schema}: {error}") from error

    manifest = Path(manifest).absolute()
    try:
        _require(manifest.resolve(strict=True) == manifest, f"manifest must use a canonical path without links: {manifest}")
        root_info = manifest.parent.lstat()
        with _open_bundle_root(manifest.parent) as root_fd:
            _unchanged(_stamp(os.fstat(root_fd)) == _stamp(root_info), ".")
            info = os.stat(manifest.name, dir_fd=root_fd, follow_symlinks=False)
            with _open_bundle_file(root_fd, manifest.name, info, manifest.name) as source:
                bundle = _load_json(source, f"manifest {manifest}", BundleError)
            try:
                backend = _validate_schema(bundle, rules, require_jsonschema)
            except RecursionError as error:
                raise ConfigurationError(f"schema {schema}: validation exceeded the nesting limit") from error
            try:
                check_release_selection(bundle["release"], selection)
                references = _verify_results(bundle)
                _verify_artifacts(root_fd, root_info, manifest.name, info, bundle, references)
            except BundleError:
                raise
            except ValueError as error:
                raise BundleError(str(error)) from error
            except (KeyError, AttributeError, TypeError) as error:
                raise ConfigurationError(f"schema {schema} did not enforce the Wave 4 evidence structure: {error}") from error
            _unchanged(_stamp(manifest.parent.lstat()) == _stamp(root_info), ".")
    except (OSError, RuntimeError) as error:
        raise BundleError(f"cannot verify bundle at {manifest}: {error}") from error

    return VerificationResult(bundle["executionMode"], bundle["verdict"], backend, len(bundle["artifacts"]))


def main(argv=None):
    parser = argparse.ArgumentParser(
        prog="verify:wave4-silo-evidence",
        description="Verify a Wave 4 manifest and the inventory of its quiescent bundle directory.",
        epilog="Exit codes: 0 for a valid bundle of any recorded verdict, 1 for invalid evidence, "
               "2 for usage or schema setup errors.",
        allow_abbrev=False,
    )
    parser.add_argument("--schema", type=Path, default=DEFAULT_SCHEMA, help="trusted Wave 4 schema (default: committed schema)")
    parser.add_argument("--manifest", type=Path, default=DEFAULT_MANIFEST, help="bundle manifest (default: committed example)")
    parser.add_argument("--json", action="store_true", help="emit the verification result as JSON")
    parser.add_argument("--require-jsonschema", action="store_true", help="require a working jsonschema >= 4.2 installation")
    add_release_arguments(parser, default_help="default: identity in the manifest")
    args = parser.parse_args(argv)

    try:
        selection = select_release(args, default=None)
    except ValueError as error:
        parser.error(str(error))

    try:
        result = verify_bundle(args.manifest, args.schema, require_jsonschema=args.require_jsonschema, selection=selection)
    except (BundleError, ConfigurationError) as error:
        if args.json:
            print(json.dumps({"valid": False, "error": str(error)}))
        else:
            print(f"Cannot verify Wave 4 evidence bundle: {error}", file=sys.stderr)
        return 1 if isinstance(error, BundleError) else 2

    if args.json:
        print(json.dumps({
            "valid": True,
            "executionMode": result.execution_mode,
            "verdict": result.verdict,
            "schemaBackend": result.schema_backend,
            "artifactCount": result.artifact_count,
        }))
    else:
        print(f"Evidence bundle valid ({result.execution_mode}, {result.verdict})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
