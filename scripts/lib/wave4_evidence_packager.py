"""Assemble owner-only Wave 4 qualification evidence from sanitized local files."""

import argparse
from contextlib import contextmanager, nullcontext
import ctypes
from datetime import UTC, datetime
from decimal import Decimal, InvalidOperation
import errno
from functools import cache, partial
import hashlib
import json
import math
import operator
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import sys

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))
from wave4_release import (
    add_release_arguments, check_commit_binding, check_release_artifact, check_release_claims, check_release_receipt,
    check_release_selection, is_commit_release, select_release,
)

SCHEMA = Path(__file__).resolve().parents[2] / "docs/silo-qualification/wave4-silo-qualification-evidence.schema.json"
MANIFEST = "manifest.json"
TRACKS = (("populated", "populated"), ("powerLoss", "power_loss"), ("canary", "canary"))
NANOSECOND = 1_000_000_000
UTC_TIMESTAMP = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]((?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9])"
    r"(?:\.([0-9]{1,9}))?[Zz]"
)
ARTIFACT_PATH = re.compile(r"[A-Za-z0-9_-][A-Za-z0-9._-]*(/[A-Za-z0-9_-][A-Za-z0-9._-]*)*")
DIRECTORY_FLAGS = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW


class InvalidEvidence(ValueError):
    """Invalid manifest or evidence files."""


def require(condition, message):
    if not condition:
        raise InvalidEvidence(message)


def reject_constant(token):
    raise InvalidEvidence(f"invalid JSON constant: {token}")


def unique_keys(pairs):
    values = {}
    for key, value in pairs:
        require(key not in values, f"duplicate JSON key: {key!r}")
        values[key] = value
    return values


def plan_float(token):
    value = float(token)
    require(math.isfinite(value), f"non-finite JSON number: {token}")
    return value


def exact_decimal(token):
    # The plan checker also requires each numeric token to fit in a finite float.
    plan_float(token)
    return Decimal(token)


def decode_json(data, parse_float=exact_decimal):
    if isinstance(data, bytes):
        data = data.decode("utf-8")
    return json.loads(data, parse_constant=reject_constant, parse_float=parse_float, object_pairs_hook=unique_keys)


def render_json(value, depth=0):
    """Render Decimal values as JSON numbers without rounding or quoting them."""
    if isinstance(value, Decimal):
        return str(value)
    if isinstance(value, dict):
        rows = [f"{json.dumps(key)}: {render_json(item, depth + 1)}" for key, item in value.items()]
        left, right = "{", "}"
    elif isinstance(value, list):
        rows = [render_json(item, depth + 1) for item in value]
        left, right = "[", "]"
    else:
        return json.dumps(value, allow_nan=False)
    if not rows:
        return left + right
    indent = "\n" + "  " * (depth + 1)
    return left + indent + ("," + indent).join(rows) + "\n" + "  " * depth + right


def epoch_ns(value):
    match = UTC_TIMESTAMP.fullmatch(value)
    require(match is not None, "invalid RFC 3339 UTC timestamp")
    day, clock, fraction = match.groups()
    since_epoch = datetime.fromisoformat(f"{day}T{clock}") - datetime(1970, 1, 1)
    return (since_epoch.days * 86400 + since_epoch.seconds) * NANOSECOND + int((fraction or "").ljust(9, "0"))


def json_key(value):
    # Python's True == 1 must never make JSON booleans equal to JSON numbers.
    if isinstance(value, bool):
        return ("boolean", value)
    if isinstance(value, dict):
        return ("object", frozenset((key, json_key(item)) for key, item in value.items()))
    if isinstance(value, list):
        return ("array", tuple(json_key(item) for item in value))
    return value


def is_number(value):
    return type(value) in (int, float, Decimal)


def is_integer(value):
    return is_number(value) and value == int(value)


class Wave4Schema:
    """Evaluate the Draft 2020-12 vocabulary used by the Wave 4 contract."""

    SUBSCHEMAS = ("additionalProperties", "propertyNames", "items", "not", "if", "then", "else")
    SCHEMA_LISTS = ("allOf", "anyOf", "prefixItems")
    SCHEMA_MAPS = ("$defs", "properties")
    TYPES = {
        "object": lambda value: isinstance(value, dict),
        "array": lambda value: isinstance(value, list),
        "string": lambda value: isinstance(value, str),
        "number": is_number,
        "integer": is_integer,
        "boolean": lambda value: isinstance(value, bool),
        "null": lambda value: value is None,
    }
    BOUNDS = {"minimum": operator.ge, "maximum": operator.le, "exclusiveMinimum": operator.gt,
              "exclusiveMaximum": operator.lt}
    KEYWORDS = {
        "$schema", "$ref", "title", "description", "type", "const", "enum", "pattern", "format", "required",
        "dependentRequired", "minProperties", "maxLength", "minItems", "uniqueItems",
        *SUBSCHEMAS, *SCHEMA_LISTS, *SCHEMA_MAPS, *BOUNDS,
    }

    def __init__(self, schema):
        self.schema = schema
        self.definitions = schema.get("$defs", {}) if isinstance(schema, dict) else {}
        self.check_schema(schema)

    def reference(self, ref):
        require(isinstance(ref, str) and ref.startswith("#/$defs/") and ref[8:] in self.definitions,
                f"unsupported schema reference: {ref!r}")
        return self.definitions[ref[8:]]

    def check_schema(self, rule):
        if isinstance(rule, bool):
            return
        require(isinstance(rule, dict), "expected a schema object or boolean")
        require(not (unknown := rule.keys() - self.KEYWORDS), f"unsupported schema keywords: {sorted(unknown)!r}")
        if "$schema" in rule:
            require(rule["$schema"] == "https://json-schema.org/draft/2020-12/schema", "expected a Draft 2020-12 schema")
        if "$ref" in rule:
            self.reference(rule["$ref"])
        if "type" in rule:
            require(isinstance(rule["type"], str) and rule["type"] in self.TYPES, "unsupported schema type")
        if "pattern" in rule:
            re.compile(rule["pattern"])
        if "format" in rule:
            require(rule["format"] == "date-time", "unsupported schema format")
        for key in self.BOUNDS.keys() & rule.keys():
            require(is_number(rule[key]), f"expected a numeric schema {key}")
        for key in ("minProperties", "maxLength", "minItems"):
            if key in rule:
                require(is_integer(rule[key]) and rule[key] >= 0, f"expected a nonnegative schema {key}")
        if "uniqueItems" in rule:
            require(isinstance(rule["uniqueItems"], bool), "expected a boolean schema uniqueItems")
        if "enum" in rule:
            require(isinstance(rule["enum"], list) and rule["enum"], "expected a nonempty schema enum")
        dependencies = rule.get("dependentRequired", {})
        require(isinstance(dependencies, dict), "expected a schema dependentRequired object")
        for keys in [rule.get("required", []), *dependencies.values()]:
            require(isinstance(keys, list) and all(isinstance(key, str) for key in keys)
                    and len(keys) == len(set(keys)), "expected unique schema property names")
        for key in self.SUBSCHEMAS:
            if key in rule:
                self.check_schema(rule[key])
        for key in self.SCHEMA_LISTS:
            if key in rule:
                require(isinstance(rule[key], list) and rule[key], f"expected a nonempty schema {key} array")
                for child in rule[key]:
                    self.check_schema(child)
        for key in self.SCHEMA_MAPS:
            if key in rule:
                require(isinstance(rule[key], dict), f"expected a schema {key} object")
                for child in rule[key].values():
                    self.check_schema(child)

    def matches(self, value, rule, path):
        try:
            self.validate(value, rule, path)
        except InvalidEvidence:
            return False
        return True

    def validate(self, value, rule, path="$"):
        if isinstance(rule, bool):
            require(rule, f"{path}: disallowed by schema")
            return
        if "$ref" in rule:
            self.validate(value, self.reference(rule["$ref"]), path)
        if "type" in rule:
            require(self.TYPES[rule["type"]](value), f"{path}: expected {rule['type']}")
        if "const" in rule:
            require(json_key(value) == json_key(rule["const"]), f"{path}: expected {rule['const']!r}")
        if "enum" in rule:
            require(json_key(value) in map(json_key, rule["enum"]), f"{path}: unsupported value")
        if isinstance(value, dict):
            self.validate_object(value, rule, path)
        elif isinstance(value, list):
            self.validate_array(value, rule, path)
        elif isinstance(value, str):
            if "pattern" in rule:
                require(re.search(rule["pattern"], value) is not None, f"{path}: invalid text or syntax")
            if "maxLength" in rule:
                require(len(value) <= rule["maxLength"], f"{path}: text exceeds maximum length")
            if rule.get("format") == "date-time":
                try:
                    epoch_ns(value)
                except ValueError as error:
                    raise InvalidEvidence(f"{path}: invalid RFC 3339 UTC timestamp") from error
        elif is_number(value):
            for key in self.BOUNDS.keys() & rule.keys():
                require(self.BOUNDS[key](value, rule[key]), f"{path}: outside schema {key} of {rule[key]}")
        for child in rule.get("allOf", []):
            self.validate(value, child, path)
        if "anyOf" in rule:
            require(any(self.matches(value, child, path) for child in rule["anyOf"]),
                    f"{path}: does not satisfy any schema alternative (track needs results or note)")
        if "not" in rule:
            require(not self.matches(value, rule["not"], path), f"{path}: disallowed by schema")
        if "if" in rule:
            branch = "then" if self.matches(value, rule["if"], path) else "else"
            self.validate(value, rule.get(branch, True), path)

    def validate_object(self, value, rule, path):
        require(len(value) >= rule.get("minProperties", 0), f"{path}: missing object properties")
        for key in rule.get("required", []):
            require(key in value, f"{path}: missing required property {key!r}")
        for trigger, keys in rule.get("dependentRequired", {}).items():
            if trigger in value:
                for key in keys:
                    require(key in value, f"{path}: {trigger} requires {key}")
        properties = rule.get("properties", {})
        fallback = rule.get("additionalProperties", True)
        for key, item in value.items():
            if "propertyNames" in rule:
                self.validate(key, rule["propertyNames"], f"{path}.{key}")
            self.validate(item, properties.get(key, fallback), f"{path}.{key}")

    def validate_array(self, value, rule, path):
        require(len(value) >= rule.get("minItems", 0), f"{path}: too few array items")
        if rule.get("uniqueItems"):
            require(len({json_key(item) for item in value}) == len(value), f"{path}: duplicate array items")
        prefix = rule.get("prefixItems", [])
        for index, item in enumerate(value):
            child = prefix[index] if index < len(prefix) else rule.get("items", True)
            self.validate(item, child, f"{path}[{index}]")


def verify_power_loss(results, recorded_at, *, plan_numbers):
    start = epoch_ns(results["authorizedFromUtc"])
    end = epoch_ns(results["authorizedUntilUtc"])
    require(start < end, "invalid power-cut authorization interval")
    seen_boots = set()
    previous_after = None
    latest_completion = start
    windows = sorted((epoch_ns(row["cutUtc"]), name, row) for name, row in results["faultWindows"].items())
    for cut, name, row in windows:
        gap = cut - epoch_ns(row["checkpointUtc"])
        require(start <= cut <= end, f"{name}: cut is outside the authorized UTC interval")
        require(0 <= gap <= 2 * NANOSECOND, f"{name}: checkpoint must be at most 2 seconds before the cut")
        require(cut >= latest_completion, f"{name}: cut precedes the previous window's recovery completion")
        before, after = row["bootIdBefore"], row["bootIdAfter"]
        require(before == previous_after or before not in seen_boots, f"{name}: bootIdBefore reuses a retired boot ID")
        require(after != before, f"{name}: bootIdAfter must differ from bootIdBefore")
        require(after not in seen_boots, f"{name}: bootIdAfter reuses a previously observed boot ID")
        seen_boots.update((before, after))
        previous_after = after
        require(row["witnessedAdmissions"] == row["verifiedAdmissions"]
                and row["witnessedPublications"] == row["verifiedPublications"], f"{name}: missing witness confirmations")
        visible, hidden = row["visibleCompleteGroups"], row["hiddenGroups"]
        reconciled = visible + hidden if plan_numbers else int(visible) + int(hidden)
        require(row["interruptedGroups"] == reconciled, f"{name}: interrupted groups not reconciled")
        elapsed = row["elapsedFromCutSeconds"]
        require(row["verificationSeconds"] <= elapsed <= results["recoveryLimitSeconds"],
                f"{name}: recovery time outside the approved limit")
        seconds = Decimal(str(elapsed))
        if plan_numbers:
            duration_ns = seconds * NANOSECOND
        else:
            sign, digits, exponent = seconds.as_tuple()
            duration_ns = Decimal((sign, digits, exponent + 9))
        latest_completion = cut + math.ceil(duration_ns)
    require(epoch_ns(recorded_at) >= latest_completion, "recordedAt precedes power-loss recovery completion")


def verify_canary(results, *, dev):
    if not dev:
        refs = {results[key].strip() for key in ("labAuthorizationRef", "siteAuthorizationRef", "siteSignOffRef")}
        require(len(refs) == 3, "canary: lab authorization, site authorization and sign-off must be distinct")
    for stage in (("rehearsal",) if dev else ("rehearsal", "site")):
        row = results[stage]
        require(row["interruptionSeconds"] <= row["interruptionLimitSeconds"]
                and row["minimumFreeBytes"] >= row["freeBytesFloor"]
                and row["observationSeconds"] >= row["observationMinimumSeconds"],
                f"canary {stage}: outside approved interruption, headroom or observation limits")


def track_verdict(tracks):
    verdicts = {track["verdict"] for track in tracks.values()}
    if "fail" in verdicts:
        return "fail"
    return "pass" if verdicts == {"pass"} else "blocked"


def artifact_parts(name):
    require(isinstance(name, str) and len(name) <= 512 and ARTIFACT_PATH.fullmatch(name),
            f"invalid artifact path: {name!r}")
    parts = name.split("/")
    require(parts[0].casefold() != MANIFEST, f"reserved artifact path: {name!r}")
    return parts


def verify_manifest(bundle, schemas, *, plan_numbers=False):
    for schema in schemas:
        schema.validate(bundle, schema.schema)
    require(bundle["verdict"] == track_verdict(bundle["tracks"]), "run verdict must match the declared track verdicts")
    references = []
    if "verificationEvidence" in bundle["release"]:
        references.append(bundle["release"]["verificationEvidence"])
    for name, track in bundle["tracks"].items():
        results = track.get("results", {})
        check_release_claims(results, bundle["release"], f"{name} results")
        references.extend(results.get("evidence", []))
        if name == "populated" and "publicationPowerLossEvidence" in results:
            references.append(results["publicationPowerLossEvidence"])
        if name == "canary" and "qualificationEvidence" in results:
            qualification = results["qualificationEvidence"]
            require(isinstance(qualification, dict), "canary qualificationEvidence must be an object")
            references.extend(qualification.values())
        if track["verdict"] != "pass":
            continue
        if name == "populated":
            for platform, row in results["platforms"].items():
                budgets = row["budgets"]
                require(budgets["publicationP95Seconds"] <= budgets["publicationP99Seconds"],
                        f"{platform}: publication p95 exceeds p99")
        elif name == "powerLoss":
            verify_power_loss(results, bundle["recordedAt"], plan_numbers=plan_numbers)
        else:
            verify_canary(results, dev=is_commit_release(bundle["release"]))
    for path in references:
        artifact_parts(path)
    inventory = ArtifactPaths()
    for entry in bundle["artifacts"]:
        inventory.add(entry["path"])
    missing = set(references) - {entry["path"] for entry in bundle["artifacts"]}
    require(not missing, f"unlisted evidence references: {sorted(missing)!r}")
    return set(references)


def validate_manifest_json(content, schema_documents):
    bundle = decode_json(content)
    references = verify_manifest(bundle, [Wave4Schema(decode_json(doc)) for doc in schema_documents])
    # Recheck the bytes as the embedded plan checker will parse them.
    plan_bundle = decode_json(content, plan_float)
    verify_manifest(plan_bundle, [Wave4Schema(decode_json(doc, plan_float)) for doc in schema_documents],
                    plan_numbers=True)
    return bundle, references


class ArtifactPaths:
    def __init__(self):
        self.paths = {}

    def add(self, name, *, directory=False):
        parts = artifact_parts(name)
        for index in range(1, len(parts) + 1):
            prefix = "/".join(parts[:index])
            is_dir = directory or index < len(parts)
            key = prefix.casefold()
            if key in self.paths:
                previous = self.paths[key]
                require(previous == (prefix, is_dir), f"colliding artifact paths: {previous[0]!r} and {prefix!r}")
                require(is_dir, f"duplicate artifact path: {prefix!r}")
            self.paths[key] = (prefix, is_dir)


def identity(info):
    return info.st_dev, info.st_ino


@contextmanager
def descend(start_fd, parts, *, create=False):
    """Walk with directory descriptors so symlinked ancestors cannot redirect I/O."""
    fd = os.dup(start_fd)
    ancestors = {identity(os.fstat(fd))}
    try:
        for part in parts:
            created = False
            if create:
                try:
                    os.mkdir(part, 0o700, dir_fd=fd)
                    created = True
                except FileExistsError:
                    pass
            child = os.open(part, DIRECTORY_FLAGS, dir_fd=fd)
            os.close(fd)
            fd = child
            if created:
                os.fchmod(fd, 0o700)
            ancestors.add(identity(os.fstat(fd)))
        yield fd, ancestors
    finally:
        os.close(fd)


@contextmanager
def open_directory(path):
    path = Path(path).absolute()
    root_fd = os.open(path.anchor, DIRECTORY_FLAGS)
    try:
        with descend(root_fd, path.parts[1:]) as directory:
            yield directory
    finally:
        os.close(root_fd)


def ensure_disjoint(input_fd, output_ancestors, path):
    # Directory identity also matches alternate spellings on case-insensitive filesystems.
    require(identity(os.fstat(input_fd)) not in output_ancestors,
            f"output is inside an input directory: {path}")


@contextmanager
def open_regular(parent_fd, name):
    before = os.stat(name, dir_fd=parent_fd, follow_symlinks=False)
    require(stat.S_ISREG(before.st_mode), f"expected a regular non-symlink file: {name!r}")
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=parent_fd)
    with os.fdopen(fd, "rb") as source:
        info = os.fstat(fd)
        require(stat.S_ISREG(info.st_mode) and identity(info) == identity(before),
                f"file changed while opening: {name!r}")
        yield source, info
        after = os.fstat(fd)
        require((info.st_size, info.st_mtime_ns, info.st_ctime_ns) == (after.st_size, after.st_mtime_ns, after.st_ctime_ns),
                f"file changed while reading: {name!r}")


def read_input(path, output_ancestors=(), *, bundle_root=None):
    path = Path(path)
    with open_directory(path.parent) as (parent_fd, ancestors):
        ensure_disjoint(parent_fd, output_ancestors, path.parent)
        require(bundle_root not in ancestors, "trusted schema must be outside the bundle")
        with open_regular(parent_fd, path.name) as (source, _):
            return source.read()


def schema_inputs(schema, output_ancestors=(), *, bundle_root=None):
    paths = (SCHEMA,) if schema is None else (SCHEMA, schema)
    return [read_input(path, output_ancestors, bundle_root=bundle_root) for path in paths]


@cache
def darwin_acl_functions():
    libc = ctypes.CDLL(None, use_errno=True)
    pointer = ctypes.c_void_p
    pointer_output = ctypes.POINTER(pointer)
    libc.acl_get_fd_np.argtypes = (ctypes.c_int, ctypes.c_int)
    libc.acl_get_fd_np.restype = pointer
    libc.acl_free.argtypes = (pointer,)
    libc.acl_get_entry.argtypes = (pointer, ctypes.c_int, pointer_output)
    libc.acl_get_flagset_np.argtypes = (pointer, pointer_output)
    libc.acl_get_flag_np.argtypes = (pointer, ctypes.c_int)
    return libc


def check_darwin_acl(fd, name, *, output_parent=False):
    # macOS extended ACLs can grant access even when the POSIX mode is private.
    if sys.platform != "darwin":
        return
    libc = darwin_acl_functions()
    acl = libc.acl_get_fd_np(fd, 0x100)  # ACL_TYPE_EXTENDED
    if acl is None:
        error = ctypes.get_errno()
        if error in (errno.ENOENT, errno.ENOTSUP, errno.EOPNOTSUPP):
            return
        raise OSError(error, os.strerror(error), name)
    try:
        require(output_parent, f"{name}: unexpected extended ACL on an owner-only bundle entry")
        entry = ctypes.c_void_p()
        flags = ctypes.c_void_p()
        cursor = 0  # ACL_FIRST_ENTRY
        while libc.acl_get_entry(acl, cursor, ctypes.byref(entry)) == 0:
            require(libc.acl_get_flagset_np(entry, ctypes.byref(flags)) == 0, "cannot inspect output parent ACL")
            inherited = libc.acl_get_flag_np(flags, 1 << 6)  # ACL_ENTRY_DIRECTORY_INHERIT
            require(inherited == 0, f"{name}: output parent has an inheritable directory ACL")
            cursor = -1  # ACL_NEXT_ENTRY
        require(ctypes.get_errno() == errno.EINVAL, "cannot inspect output parent ACL")
    finally:
        libc.acl_free(acl)


def walk_entries(parent_fd, prefix="", *, private=False):
    for name in sorted(os.listdir(parent_fd)):
        relative = prefix + name
        info = os.stat(name, dir_fd=parent_fd, follow_symlinks=False)
        yield relative, parent_fd, name, info
        if stat.S_ISDIR(info.st_mode):
            with descend(parent_fd, (name,)) as (child_fd, _):
                require(identity(os.fstat(child_fd)) == identity(info), f"directory changed while opening: {relative!r}")
                if private:
                    check_darwin_acl(child_fd, relative)
                yield from walk_entries(child_fd, relative + "/", private=private)


@contextmanager
def create_file(root_fd, path):
    parts = path.split("/")
    with descend(root_fd, parts[:-1], create=True) as (parent_fd, _):
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW
        fd = os.open(parts[-1], flags, 0o600, dir_fd=parent_fd)
        with os.fdopen(fd, "wb") as destination:
            os.fchmod(fd, 0o600)
            yield destination


def copy_artifact(source_fd, leaf, stage_fd, path, *, release=None, live=True, required=False):
    with open_regular(source_fd, leaf) as (source, _):
        if stage_fd is None:
            digest = hashlib.file_digest(source, "sha256").hexdigest()
            if release is not None:
                check_release_artifact(source, release, path, lambda stream: decode_json(stream.read()),
                                       decision2=path == release.get("verificationEvidence"), live=live, required=required)
            return digest
        digest = hashlib.sha256()
        with create_file(stage_fd, path) as destination:
            while chunk := source.read(1024 * 1024):
                destination.write(chunk)
                digest.update(chunk)
        return digest.hexdigest()


def collect_artifacts(args, output_ancestors, stage_fd, *, release=None, required=False):
    inventory = ArtifactPaths()
    entries = []
    copy = copy_artifact
    if release is not None:
        copy = partial(copy_artifact, release=release, live=args.execution_mode == "live", required=required)
    if args.artifacts_dir is not None:
        with open_directory(args.artifacts_dir) as (root_fd, _):
            ensure_disjoint(root_fd, output_ancestors, args.artifacts_dir)
            for relative, parent_fd, leaf, info in walk_entries(root_fd):
                artifact_parts(relative)
                path = "artifacts/" + relative
                directory = stat.S_ISDIR(info.st_mode)
                inventory.add(path, directory=directory)
                if not directory:
                    digest = copy(parent_fd, leaf, stage_fd, path)
                    entries.append({"path": path, "sha256": digest})
    for specification in args.artifact:
        path, separator, filename = specification.partition("=")
        require(separator and filename, "--artifact requires a bundle-relative PATH=SOURCE")
        inventory.add(path)
        source = Path(filename)
        with open_directory(source.parent) as (parent_fd, _):
            ensure_disjoint(parent_fd, output_ancestors, source.parent)
            digest = copy(parent_fd, source.name, stage_fd, path)
        entries.append({"path": path, "sha256": digest})
    return sorted(entries, key=lambda entry: entry["path"])


def verify_bundle_files(root_fd, schema_documents):
    root = os.fstat(root_fd)
    require(stat.S_IMODE(root.st_mode) == 0o700, "bundle root must have mode 0700")
    check_darwin_acl(root_fd, "bundle root")
    with open_regular(root_fd, MANIFEST) as (source, manifest_info):
        check_darwin_acl(source.fileno(), MANIFEST)
        bundle, references = validate_manifest_json(source.read(), schema_documents)
    release = bundle["release"]
    live = bundle["executionMode"] == "live"
    required = check_commit_binding(release, bundle["tracks"])
    inspect_commit_artifacts = is_commit_release(release) and (live or required)
    expected = {entry["path"]: entry["sha256"] for entry in bundle["artifacts"]}
    seen = {identity(root)}
    inventory = ArtifactPaths()
    for path, parent_fd, leaf, info in walk_entries(root_fd, private=True):
        require(info.st_dev == root.st_dev and identity(info) not in seen, f"aliased bundle entry: {path!r}")
        seen.add(identity(info))
        directory = stat.S_ISDIR(info.st_mode)
        if path != MANIFEST:
            inventory.add(path, directory=directory)
        if directory:
            require(stat.S_IMODE(info.st_mode) == 0o700, f"expected an owner-only directory: {path!r}")
            continue
        require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and stat.S_IMODE(info.st_mode) == 0o600,
                f"expected an owner-only regular file without links: {path!r}")
        if path == MANIFEST:
            require(identity(manifest_info) == identity(info), "manifest changed during validation")
            continue
        require(path in expected, f"unlisted file: {path!r}")
        with open_regular(parent_fd, leaf) as (source, current):
            require(identity(info) == identity(current), f"artifact changed during validation: {path!r}")
            check_darwin_acl(source.fileno(), path)
            digest = hashlib.file_digest(source, "sha256").hexdigest()
            require(digest == expected.pop(path), f"SHA-256 mismatch: {path!r}")
            if inspect_commit_artifacts or (live and path in references):
                check_release_artifact(source, release, path, lambda stream: decode_json(stream.read()),
                                       decision2=path == release.get("verificationEvidence"),
                                       live=live, required=required)
    require(not expected, f"missing files: {sorted(expected)!r}")
    return bundle


def validate_bundle(root, schema=None):
    """Validate a quiescent bundle directory and return its manifest."""
    with open_directory(root) as (root_fd, _):
        return verify_bundle_files(root_fd, schema_inputs(schema, bundle_root=identity(os.fstat(root_fd))))


@contextmanager
def private_stage(parent_fd, output_name):
    name = ".wave4-evidence-" + secrets.token_hex(12)
    os.mkdir(name, 0o700, dir_fd=parent_fd)
    try:
        with descend(parent_fd, (name,)) as (stage_fd, _):
            check_darwin_acl(stage_fd, "staging directory")
            os.fchmod(stage_fd, 0o700)
            yield stage_fd
        publish(parent_fd, name, output_name)
    except BaseException:
        try:
            os.rmdir(name, dir_fd=parent_fd)
        except FileNotFoundError:
            pass
        except OSError as error:
            if error.errno not in (errno.ENOTEMPTY, errno.EEXIST):
                raise
            shutil.rmtree(name, dir_fd=parent_fd)
        raise


def publish(parent_fd, stage_name, output_name):
    # POSIX rename can replace an empty directory created by a concurrent writer.
    if sys.platform == "darwin":
        function, exclusive = "renameatx_np", 0x00000004  # RENAME_EXCL
    elif sys.platform == "linux":
        function, exclusive = "renameat2", 1  # RENAME_NOREPLACE
    else:
        raise InvalidEvidence("atomic exclusive publication requires Linux or macOS")
    rename = getattr(ctypes.CDLL(None, use_errno=True), function, None)
    require(rename is not None, "atomic exclusive publication is unavailable")
    rename.argtypes = (ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint)
    rename.restype = ctypes.c_int
    if rename(parent_fd, os.fsencode(stage_name), parent_fd, os.fsencode(output_name), exclusive) != 0:
        error = ctypes.get_errno()
        raise OSError(error, os.strerror(error), output_name)


def check_absent(parent_fd, output):
    try:
        os.stat(output.name, dir_fd=parent_fd, follow_symlinks=False)
    except FileNotFoundError:
        return
    raise InvalidEvidence(f"output already exists: {output}")


def load_tracks(args, output_ancestors):
    tracks = {}
    for name, option in TRACKS:
        path = getattr(args, option)
        if path is None:
            continue
        track = decode_json(read_input(path, output_ancestors))
        require(isinstance(track, dict) and track.get("verdict") in ("pass", "fail", "blocked"),
                f"{name}: expected a track object with a supported verdict")
        tracks[name] = track
    require(tracks, "declare at least one track with --populated, --power-loss or --canary")
    if args.execution_mode == "synthetic-example":
        require(all(track["verdict"] != "pass" for track in tracks.values()), "synthetic-example cannot contain a passing track")
    return tracks


def package(args):
    output = Path(args.output).absolute()
    require(output.name and ".." not in output.parts, "output must name a new directory without '..' components")
    with open_directory(output.parent) as (parent_fd, output_ancestors):
        check_absent(parent_fd, output)
        check_darwin_acl(parent_fd, output.parent, output_parent=True)
        schemas = schema_inputs(args.schema, output_ancestors)
        release = decode_json(read_input(args.release, output_ancestors))
        if isinstance(release, dict) and "release" in release:
            receipt = release
            release = release["release"]
            if isinstance(release, dict):
                check_release_receipt(receipt, release, "--release")
        require(isinstance(release, dict), "expected a release object or verification receipt")
        check_release_selection(release, args.selection)
        tracks = load_tracks(args, output_ancestors)
        staging = nullcontext(None) if args.dry_run else private_stage(parent_fd, output.name)
        with staging as stage_fd:
            required = check_commit_binding(release, tracks) if args.dry_run else False
            inspect_commit_artifacts = args.dry_run and is_commit_release(release) and (
                args.execution_mode == "live" or required
            )
            entries = collect_artifacts(args, output_ancestors, stage_fd,
                                        release=release if inspect_commit_artifacts else None, required=required)
            recorded_at = args.recorded_at
            if recorded_at is None:
                recorded_at = datetime.now(UTC).isoformat().removesuffix("+00:00") + "Z"
            manifest = {
                "schemaVersion": 1,
                "executionMode": args.execution_mode,
                "verdict": track_verdict(tracks),
                "recordedAt": recorded_at,
                "release": release,
                "tracks": tracks,
                "artifacts": entries,
            }
            content = render_json(manifest) + "\n"
            if args.dry_run:
                validate_manifest_json(content, schemas)
                return content
            with create_file(stage_fd, MANIFEST) as destination:
                destination.write(content.encode("utf-8"))
            verify_bundle_files(stage_fd, schemas)
            with open_directory(output.parent) as (current_fd, current_ancestors):
                require(identity(os.fstat(current_fd)) == identity(os.fstat(parent_fd))
                        and current_ancestors == output_ancestors, "output parent changed during packaging")
    return None


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--release", action="append", help="release proof JSON, or a selector with --release-proof")
    parser.add_argument("--release-proof", help="release object or verification receipt JSON")
    add_release_arguments(parser, default_help="default: identity in the release proof", release_option="--select-release")
    parser.add_argument("--populated", help="populated track JSON")
    parser.add_argument("--power-loss", help="powerLoss track JSON")
    parser.add_argument("--canary", help="canary track JSON")
    artifacts = parser.add_mutually_exclusive_group()
    artifacts.add_argument("--artifacts-dir", help="directory of sanitized evidence to copy under artifacts/")
    artifacts.add_argument("--artifact", action="append", default=[], metavar="PATH=SOURCE",
                           help="copy a sanitized file to the specified bundle-relative path (repeatable)")
    parser.add_argument("--execution-mode", default="live", choices=("live", "synthetic-example"))
    parser.add_argument("--recorded-at", help="RFC 3339 UTC timestamp (default: current UTC time)")
    parser.add_argument("--output", required=True, help="new directory with an existing parent outside the inputs")
    parser.add_argument("--schema", help="trusted alternate schema path, checked in addition to the committed schema")
    parser.add_argument("--dry-run", action="store_true", help="validate and print the manifest without writing a bundle")
    args = parser.parse_args(argv)
    try:
        if args.release_proof is not None:
            args.release_selection = [*(args.release_selection or ()), *(args.release or ())]
            args.release = args.release_proof
        else:
            require(args.release and len(args.release) == 1, "supply one release proof using --release or --release-proof")
            args.release = args.release[0]
        args.selection = select_release(args, default=None)
        content = package(args)
        if content is not None:
            sys.stdout.write(content)
    except (OSError, ValueError, TypeError, InvalidOperation, RuntimeError, re.error) as error:
        print(f"package:wave4-silo-evidence: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
