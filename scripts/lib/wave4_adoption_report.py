"""Build a clean-start adoption dossier from a quiescent Wave 4 evidence bundle."""

import argparse
from contextlib import ExitStack, contextmanager
from decimal import Context, Decimal, MAX_EMAX, MIN_EMIN
import hashlib
import html
from io import BytesIO
import json
import os
from pathlib import Path
import re
import secrets
import stat
import sys
import unicodedata

if __name__ == "__main__":
    # The shell wrapper uses Python isolated mode.
    sys.path.insert(0, str(Path(__file__).resolve().parent))
import wave4_silo_evidence_verifier as verifier
from wave4_release import add_release_arguments, check_release_selection, is_commit_release, select_release


_TRACKS = ("populated", "powerLoss", "canary")
_CASE_CLASSES = ("blocking", "deferred-post-cutover", "held")
_CASE_FIELDS = ("id", "title", "classification", "owner", "rationale")
_GATE_LABELS = {
    "schema": "Wave 4 evidence schema",
    "verdict": "Bundle verdict",
    "decision1": "Decision 1 — disposable targets and power-cut",
    "decision2": "Decision 2 — exact-release assets",
    "populated": "Track 1 #1974 — populated qualification",
    "powerLoss": "Track 2 #2126 — power loss",
    "canary": "Track 3 #1975 — canary",
    "baseline": "Baseline budgets",
    "openCases": "Open pipeline cases",
}
_REVIEW_DECISION = "ready-for-cutover-review"
_REVIEW_NOTICE = "Human sign-off is required for cutover."
# Update with the committed qualification schema when its contract changes.
_CANONICAL_SCHEMA_SHA256 = "3917bb563342263142dda5246bc64f9369393351194847d68638c68be9a11762"


class InputError(ValueError):
    """An optional input or report destination is invalid."""


def _metric_comparators():
    """Index numeric observations by track and path relative to its results."""
    metrics = {}
    for platform in ("linux/amd64", "linux/arm64"):
        prefix = f"platforms.{platform}."
        for comparator, names in (
            ("<=", (
                "cadenceSeconds", "budgets.admissionMisses", "budgets.publicationP95Seconds",
                "budgets.publicationP99Seconds", "budgets.spoolBacklogP99", "budgets.spoolDrainBudgetFraction",
                "budgets.startupSeconds", "budgets.archiveReceiptP99Seconds", "budgets.archiveCatchUpSeconds",
                "budgets.archiveBacklogRemaining", "budgets.sealedBackupIntervalSeconds", "budgets.catalogRtoSeconds",
                "budgets.primaryArchiveRtoSeconds", "budgets.primaryLocalRtoSeconds", "budgets.replacementSeconds",
                "budgets.drainSeconds", "budgets.switchoverReadySeconds", "budgets.resumeSeconds",
                "budgets.switchoverSeconds", "budgets.attendedSwitchoverSeconds", "budgets.reclaimPendingBudgetFraction",
            )),
            (">=", (
                "fixtureDays", "capturesPerCamera.monoLocal", "capturesPerCamera.bayerLocal",
                "capturesPerCamera.monoArchive", "capturesPerCamera.bayerArchive", "budgets.spoolBoundSeconds",
                "budgets.restoreHourMbps", "budgets.restoreDayMbps", "budgets.restoreWeekMbps",
                "budgets.restoreToTcpFraction", "budgets.reclaimedFractionWithin600Seconds", "budgets.headroomReserveBytes",
            )),
        ):
            metrics.update({("populated", prefix + name): comparator for name in names})
    for window in ("admission", "staging", "object-write", "group-commit"):
        for comparator, names in (
            ("<=", (
                "verificationSeconds", "elapsedFromCutSeconds", "interruptedGroups", "partialGroupsExposed",
                "sha256Mismatches", "silentDataCorruption", "silentCatalogCorruption",
            )),
            (">=", ("verificationMbps", "verifiedBytes", "verifiedAdmissions", "verifiedPublications")),
        ):
            metrics.update({("powerLoss", f"faultWindows.{window}.{name}"): comparator for name in names})
    for stage in ("rehearsal", "site"):
        for comparator, names in (
            ("<=", ("interruptionSeconds", "peakWriters", "centralRequests")),
            (">=", ("minimumFreeBytes", "observationSeconds", "verifiedCaptures")),
        ):
            metrics.update({("canary", f"{stage}.{name}"): comparator for name in names})
    return metrics


_METRIC_COMPARATORS = _metric_comparators()


def _path_stamps(path):
    try:
        manifest = verifier._stamp(path.lstat())
        root = verifier._stamp(path.parent.lstat())
        # Changes to sibling entries may update ancestor metadata.
        ancestors = tuple((info.st_dev, info.st_ino, stat.S_IFMT(info.st_mode))
                          for info in (parent.lstat() for parent in path.parents[1:]))
        return manifest, root, ancestors
    except OSError:
        # Let the verifier diagnose an inaccessible or missing manifest.
        return None


def _read_file(path, label, error_type):
    def nonblocking_open(name, flags):
        return os.open(name, flags | os.O_NONBLOCK)

    try:
        with open(path, "rb", opener=nonblocking_open) as source:
            if not stat.S_ISREG(os.fstat(source.fileno()).st_mode):
                raise error_type(f"{label} {str(path)!r} must be a regular JSON file.")
            return source.read()
    except OSError as error:
        raise error_type(f"Could not read {label} {str(path)!r} ({error.strerror or error}).") from error


def _canonical_contract(schema_rules, schema_digest):
    if schema_digest != _CANONICAL_SCHEMA_SHA256:
        data = _read_file(verifier.DEFAULT_SCHEMA, "Canonical schema", verifier.ConfigurationError)
        if hashlib.sha256(data).hexdigest() != _CANONICAL_SCHEMA_SHA256:
            raise verifier.ConfigurationError("The bundled Wave 4 schema does not match the committed SHA-256.")
        schema_rules = verifier._load_json(BytesIO(data), "Canonical schema", verifier.ConfigurationError)
    return verifier._StdlibValidator(schema_rules)


def _verify_and_read(manifest, schema, require_jsonschema, input_digests):
    manifest = Path(manifest).absolute()
    before = _path_stamps(manifest)
    try:
        input_digests["manifest"] = hashlib.sha256(_read_file(manifest, "Manifest", verifier.BundleError)).hexdigest()
    except verifier.BundleError:
        # The verifier diagnoses the inaccessible manifest.
        pass
    schema_bytes = _read_file(schema, "Schema", verifier.ConfigurationError)
    input_digests["schema"] = hashlib.sha256(schema_bytes).hexdigest()
    verified = verifier.verify_bundle(manifest, schema, require_jsonschema=require_jsonschema)

    # The verifier returns a summary. Bind the report's read to the same file and
    # directory chain so a replacement after verification cannot supply metrics.
    try:
        with verifier._open_bundle_root(manifest.parent) as root:
            info = os.stat(manifest.name, dir_fd=root, follow_symlinks=False)
            verifier._unchanged(
                before is not None
                and before[0] == verifier._stamp(info)
                and before[1] == verifier._stamp(os.fstat(root)),
                manifest.name,
            )
            with verifier._open_bundle_file(root, manifest.name, info, manifest.name) as source:
                manifest_bytes = source.read()
        verifier._unchanged(
            _path_stamps(manifest) == before
            and hashlib.sha256(manifest_bytes).hexdigest() == input_digests["manifest"],
            manifest.name,
        )
    except OSError as error:
        raise verifier.BundleError(f"Could not read the verified manifest ({error})") from error
    bundle = verifier._load_json(BytesIO(manifest_bytes), "verified manifest", verifier.BundleError)
    if not isinstance(bundle.get("release"), dict):
        raise verifier.ConfigurationError("The Wave 4 schema must enforce the release object.")
    if not isinstance(verified.execution_mode, str):
        raise verifier.ConfigurationError("The Wave 4 schema must enforce a string executionMode.")

    if _read_file(schema, "Schema", verifier.ConfigurationError) != schema_bytes:
        raise verifier.ConfigurationError("The Wave 4 schema changed during verification.")
    # Bind the report to the captured rules even if the verifier opened a
    # different file at the same path during its verification.
    rules = verifier._load_json(BytesIO(schema_bytes), f"Schema {schema}", verifier.ConfigurationError)
    verifier._validate_schema(bundle, rules, require_jsonschema)
    return verified, bundle, _canonical_contract(rules, input_digests["schema"])


def _read_input(path, label, input_digests, key):
    data = _read_file(path, label, InputError)
    input_digests[key] = hashlib.sha256(data).hexdigest()
    return verifier._load_json(BytesIO(data), label, InputError)


def _nonnegative_number(value):
    return (type(value) is int or isinstance(value, Decimal) and value.is_finite()) and value >= 0


def _read_baseline(path, input_digests):
    document = _read_input(path, "Baseline", input_digests, "baseline")
    if not isinstance(document, dict) or set(document) != {"budgets"}:
        raise InputError("Baseline must be an object containing only budgets.")
    rows = document["budgets"]
    if not isinstance(rows, list) or not rows:
        raise InputError("Baseline budgets must be a non-empty array.")
    required = {"track", "metric", "limit"}
    budgets = {}
    for index, row in enumerate(rows):
        label = f"Baseline budgets[{index}]"
        if not isinstance(row, dict) or not required <= row.keys() <= required | {"baseline"}:
            raise InputError(f"{label} requires track, metric, and limit, with an optional baseline value.")
        track, metric = row["track"], row["metric"]
        key = (track, metric)
        if not isinstance(track, str) or not isinstance(metric, str) or key not in _METRIC_COMPARATORS:
            raise InputError(f"{label} names an unknown budget metric ({track!r}, {metric!r}).")
        if key in budgets:
            raise InputError(f"{label} repeats the budget for {track}.{metric}.")
        for name in ("limit", "baseline"):
            if name in row and not _nonnegative_number(row[name]):
                raise InputError(f"{label}.{name} must be a finite nonnegative JSON number.")
        budgets[key] = row["limit"], row.get("baseline")
    return budgets


_UNSAFE_TEXT = re.compile(r"[\x00-\x1f\x7f-\x9f\ud800-\udfff]")
_INVISIBLE_CASE_TEXT = re.compile(
    r"[\u034f\u115f-\u1160\u17b4-\u17b5\u180b-\u180f\u2800\u3164"
    r"\ufe00-\ufe0f\uffa0\U000e0100-\U000e01ef]"
)


def _nonblank_text(value):
    return isinstance(value, str) and bool(value.strip())


def _read_open_cases(path, input_digests):
    rows = _read_input(path, "Open cases", input_digests, "openCases")
    if not isinstance(rows, list):
        raise InputError("Open cases must be an array.")
    cases = {}
    for index, row in enumerate(rows):
        label = f"Open cases[{index}]"
        if not isinstance(row, dict) or row.keys() != set(_CASE_FIELDS):
            raise InputError(f"{label} requires exactly id, title, classification, owner, and rationale.")
        for name, value in row.items():
            if (not _nonblank_text(value) or _UNSAFE_TEXT.search(value) or _INVISIBLE_CASE_TEXT.search(value)
                    or any(unicodedata.category(char) in {"Cf", "Cn", "Co", "Zl", "Zp"} for char in value)):
                raise InputError(
                    f"{label}.{name} must be non-empty text without invisible, control, format, private-use, "
                    "or unassigned characters and without line or paragraph separators."
                )
        if row["classification"] not in _CASE_CLASSES:
            raise InputError(f"{label}.classification must be one of {', '.join(_CASE_CLASSES)}.")
        case = {name: row[name].strip() for name in _CASE_FIELDS}
        key = case["id"]
        if key in cases:
            raise InputError(f"{label} repeats case ID {key!r}.")
        cases[key] = case
    return sorted(cases.values(), key=lambda row: (_CASE_CLASSES.index(row["classification"]), row["id"]))


def _compare_budgets(tracks, budgets):
    # Comparisons use the exact parsed values. Keep reported deltas bounded even
    # when the input numbers have widely separated decimal exponents.
    arithmetic = Context(prec=28, Emin=MIN_EMIN, Emax=MAX_EMAX)
    comparisons = []
    for (track, metric), (limit, baseline) in sorted(
        budgets.items(), key=lambda item: (_TRACKS.index(item[0][0]), item[0][1])
    ):
        observed = tracks.get(track, {}).get("results", {})
        for part in metric.split("."):
            observed = observed.get(part) if isinstance(observed, dict) else None
        comparator = _METRIC_COMPARATORS[track, metric]
        status, margin, delta = "missing", None, None
        if _nonnegative_number(observed):
            left, right = (limit, observed) if comparator == "<=" else (observed, limit)
            status = "pass" if left >= right else "fail"
            margin = arithmetic.subtract(left, right)
            if baseline is not None:
                delta = arithmetic.subtract(observed, baseline)
        else:
            observed = None
        comparisons.append({
            "track": track, "metric": metric, "observed": observed, "limit": limit,
            "comparator": comparator, "margin": margin, "baseline": baseline,
            "baselineDelta": delta, "status": status,
        })
    return comparisons


def _gate(name, status, detail):
    return {"gate": name, "label": _GATE_LABELS[name], "status": status, "detail": detail}


def _matches_canonical(canonical, value, rule, path):
    try:
        return canonical._matches(value, rule, path)
    except (verifier.BundleError, RecursionError):
        return False


def _evidence_gates(verified, bundle, canonical):
    if verified is None:
        return [_gate(name, "not-evaluated", "Verified evidence is required.")
                for name in ("decision1", "decision2", *_TRACKS)]

    tracks, release = bundle["tracks"], bundle["release"]
    dev = is_commit_release(release)
    verdicts = {name: tracks.get(name, {}).get("verdict", "missing") for name in _TRACKS}
    populated = tracks.get("populated", {}).get("results", {})
    power_loss = tracks.get("powerLoss", {}).get("results", {})
    live = verified.execution_mode == "live"
    target_approvals = (
        live and verdicts["populated"] == verdicts["powerLoss"] == "pass"
        and _nonblank_text(populated.get("ownerTargetAuthorizationRef"))
        and _nonblank_text(power_loss.get("ownerAuthorizationRef"))
        and power_loss.get("disposableNonProduction") is True
    )
    release_verified = (
        live
        and _matches_canonical(canonical, release, canonical.definitions["release"], ("release",))
        and _matches_canonical(canonical, release, canonical.definitions["wave4Selector"], ("release",))
        and _matches_canonical(canonical, release, canonical.definitions["verifiedCandidate"], ("release",))
    )
    if not live:
        release_detail = f"executionMode is {verified.execution_mode}. A live installed exact-release run is required."
    elif dev:
        release_detail = ("The live evidence records the approved source commit, image digests and checked local assets."
                          if release_verified else "Decision 2 requires the pinned commit and verified local build assets.")
    elif release_verified:
        release_detail = "The live evidence records release authorization, checked assets, and provenance."
    else:
        release_detail = "Decision 2 requires the exact release contract, release authorization, checked assets, and provenance."

    gates = [
        _gate("decision1", "pass" if target_approvals else "blocked",
              "Passing populated and power-loss results record the target and power-cut approvals."
              if target_approvals else "Decision 1 requires passing live results with target and power-cut approvals."),
        _gate("decision2", "pass" if release_verified else "blocked", release_detail),
    ]
    coverage = {
        "populated": ("populatedPass", "platforms", "linux/amd64 and linux/arm64 platforms"),
        "powerLoss": (
            "powerLossPass", "faultWindows", "admission, staging, object-write, and group-commit windows",
        ),
        "canary": (("rehearsalPass", None, "the disposable rehearsal and its approval records") if dev else
                   ("canaryPass", None, "the disposable rehearsal and site canary with required approval records")),
    }
    for name, verdict in verdicts.items():
        if dev and name == "canary" and verdict == "missing":
            gates.append(_gate(name, "not-evaluated", "Disposable rehearsal follows qualification."))
            continue
        passed = verdict == "pass"
        detail = f"{name} track verdict is {verdict}."
        if passed:
            definition, key, required = coverage[name]
            rule = canonical.definitions[definition]
            observed = tracks[name].get("results", {})
            path = ("tracks", name, "results")
            if key is not None:
                rule = rule["properties"][key]
                observed = observed.get(key)
                path += (key,)
            passed = isinstance(observed, dict) and _matches_canonical(canonical, observed, rule, path)
            if not passed:
                detail = f"{name} requires passing results for {required}."
        gates.append(_gate(name, "pass" if passed else "blocked", detail))
    if verified.verdict != "pass":
        gates.append(_gate("verdict", "blocked", f"Run verdict is {verified.verdict}. A passing run is required."))
    return gates


def build_report(
    manifest=verifier.DEFAULT_MANIFEST,
    *,
    schema=verifier.DEFAULT_SCHEMA,
    baseline=None,
    open_cases=None,
    require_jsonschema=False,
    selection=None,
):
    """Return a report dictionary. Check verification.valid and inputErrors before using its decision."""
    verification_errors = []
    input_digests = dict.fromkeys(("manifest", "schema", "baseline", "openCases"))
    verified, bundle, canonical = None, {}, None
    try:
        verified, bundle, canonical = _verify_and_read(manifest, schema, require_jsonschema, input_digests)
        check_release_selection(bundle["release"], selection)
    except ValueError as error:
        verified, bundle = None, {}
        verification_errors.append(str(error))

    uses_canonical_schema = input_digests["schema"] == _CANONICAL_SCHEMA_SHA256
    gates = _evidence_gates(verified, bundle, canonical)
    if input_digests["schema"] is not None and not uses_canonical_schema:
        gates.append(_gate("schema", "blocked", "Non-canonical schema override"))
    reasons = ["Evidence verification failed."] if verification_errors else []
    reasons.extend(gate["detail"] for gate in gates if gate["status"] == "blocked")
    input_errors, comparisons, cases = [], [], []

    if baseline is None:
        gates.append(_gate("baseline", "not-provided", "No baseline file was supplied."))
    else:
        try:
            budgets = _read_baseline(baseline, input_digests)
        except InputError as error:
            input_errors.append(str(error))
            reasons.append("Baseline input is invalid.")
            gates.append(_gate("baseline", "blocked", reasons[-1]))
        else:
            if verified is None:
                gates.append(_gate("baseline", "not-evaluated", "Verified observations are required."))
            else:
                comparisons = _compare_budgets(bundle["tracks"], budgets)
                failed = [row for row in comparisons if row["status"] != "pass"]
                reasons.extend(f"{row['track']}.{row['metric']} budget comparison is {row['status']}." for row in failed)
                gates.append(_gate("baseline", "blocked" if failed else "pass",
                                   f"{len(comparisons) - len(failed)} of {len(comparisons)} budget comparisons passed."))

    if open_cases is None:
        gates.append(_gate("openCases", "not-provided", "No open pipeline cases file was supplied."))
    else:
        try:
            cases = _read_open_cases(open_cases, input_digests)
        except InputError as error:
            input_errors.append(str(error))
            reasons.append("Open pipeline cases input is invalid.")
            gates.append(_gate("openCases", "blocked", reasons[-1]))
        else:
            blocking = [row["id"] for row in cases if row["classification"] == "blocking"]
            reasons.extend(f"Open case {case_id} is blocking." for case_id in blocking)
            gates.append(_gate("openCases", "blocked" if blocking else "pass",
                               f"{len(blocking)} of {len(cases)} supplied cases are blocking."))

    release = bundle.get("release", {})
    release_tag, source_commit = release.get("tag"), release.get("sourceCommit")
    dev = is_commit_release(release)
    return {
        "adoptionDecision": "blocked" if reasons else "ready-for-disposable-rehearsal" if dev else _REVIEW_DECISION,
        "reviewNotice": "Human sign-off is required for disposable rehearsal." if dev else _REVIEW_NOTICE,
        "inputDigests": input_digests,
        "usesCanonicalSchema": uses_canonical_schema,
        "baselineProvided": baseline is not None,
        "openCasesProvided": open_cases is not None,
        "verification": {
            "valid": verified is not None,
            "schemaBackend": verified.schema_backend if verified else None,
            "artifactCount": verified.artifact_count if verified else None,
            "errors": verification_errors,
        },
        "executionMode": verified.execution_mode if verified else None,
        "verdict": verified.verdict if verified else None,
        "releaseTag": release_tag if isinstance(release_tag, str) else None,
        "sourceCommit": source_commit if isinstance(source_commit, str) else None,
        "recordedAt": bundle.get("recordedAt"),
        "blockingReasons": reasons,
        "inputErrors": input_errors,
        "decisionGates": gates,
        "budgetComparisons": comparisons,
        "openCases": cases,
    }


def render_json(report):
    """Render decimals as JSON numbers while preserving their decimal digits."""
    def encode(value, depth):
        indent = "  " * depth
        item_indent = indent + "  "
        if isinstance(value, dict) and value:
            items = [json.dumps(key) + ": " + encode(item, depth + 1) for key, item in value.items()]
            return "{\n" + item_indent + (",\n" + item_indent).join(items) + "\n" + indent + "}"
        if isinstance(value, list) and value:
            items = [encode(item, depth + 1) for item in value]
            return "[\n" + item_indent + (",\n" + item_indent).join(items) + "\n" + indent + "]"
        if isinstance(value, Decimal) and value.is_finite():
            return str(value)
        return json.dumps(value, allow_nan=False)

    return encode(report, 0) + "\n"


_MARKDOWN_PUNCTUATION = str.maketrans({char: f"&#{ord(char)};" for char in r"\|*_[]~`"})


def _markdown_text(value):
    if value is None:
        return "—"
    text = _UNSAFE_TEXT.sub(" ", str(value))
    return html.escape(text, quote=False).translate(_MARKDOWN_PUNCTUATION)


def _table(headers, rows):
    return ["| " + " | ".join(map(_markdown_text, row)) + " |"
            for row in (headers, ("---",) * len(headers), *rows)]


def render_markdown(report):
    """Render the same decision, errors, and observations as the JSON report."""
    lines = [
        "# Wave 4 Clean-Start Adoption Decision and Baseline Comparison Report",
        "",
        f"**Adoption decision** {report['adoptionDecision']}",
        "",
        report["reviewNotice"],
    ]
    verification = report["verification"]
    if verification["valid"]:
        count = verification["artifactCount"]
        artifacts = "artifact" if count == 1 else "artifacts"
        lines += [
            "", f"Verified evidence ({verification['schemaBackend']}, {count} {artifacts}).",
            "",
            *_table(
                ("Execution mode", "Run verdict", "Release", "Source commit", "Recorded at"),
                [(report["executionMode"], report["verdict"], report["releaseTag"],
                  report["sourceCommit"], report["recordedAt"])],
            ),
        ]
    digests = report["inputDigests"]
    canonical = "Yes" if report["usesCanonicalSchema"] else "No"
    lines += ["", "## Input provenance", "", f"**Uses canonical schema** {canonical}", "", *_table(
        ("Input", "SHA-256"),
        [("Manifest", digests["manifest"]), ("Schema", digests["schema"]),
         ("Baseline", digests["baseline"]), ("Open cases", digests["openCases"])],
    )]
    for heading, items in (
        ("Verification errors", verification["errors"]),
        ("Input errors", report["inputErrors"]),
        ("Blocking reasons", report["blockingReasons"]),
    ):
        if items:
            lines += ["", f"## {heading}", "", *(f"- {_markdown_text(item)}" for item in items)]
    lines += ["", "## Decision gates", "", *_table(
        ("Gate", "Status", "Evidence"),
        ((row["label"], row["status"], row["detail"]) for row in report["decisionGates"]),
    )]
    lines += ["", "## Budget comparisons", ""]
    if not report["baselineProvided"]:
        lines.append("Not provided.")
    elif report["budgetComparisons"]:
        lines += _table(
            ("Track", "Metric", "Observed", "Comparator", "Limit", "Margin", "Baseline", "Baseline delta", "Status"),
            ((row["track"], row["metric"], row["observed"], row["comparator"], row["limit"], row["margin"],
              row["baseline"], row["baselineDelta"], row["status"]) for row in report["budgetComparisons"]),
        )
    else:
        lines.append("No budget comparisons available.")
    lines += ["", "## Open pipeline cases", ""]
    if not report["openCasesProvided"]:
        lines.append("Not provided.")
    elif report["openCases"]:
        lines += _table(("ID", "Title", "Classification", "Owner", "Rationale"),
                        (tuple(row[name] for name in _CASE_FIELDS) for row in report["openCases"]))
    else:
        lines.append("No open cases listed.")
    return "\n".join(lines) + "\n"


def _output_stamp(directory, name):
    try:
        info = os.stat(name, dir_fd=directory, follow_symlinks=False)
    except FileNotFoundError:
        return None
    if stat.S_ISLNK(info.st_mode):
        raise InputError(f"Report output {name!r} is a symbolic link.")
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise InputError(f"Report output {name!r} must be a regular file with one link.")
    return verifier._stamp(info)


def _bundle_root_ids(manifest):
    manifest = Path(manifest).absolute()
    roots = {manifest.parent}
    if manifest.is_symlink():
        try:
            roots.add(manifest.resolve().parent)
        except RuntimeError as error:
            raise InputError(f"Could not resolve the bundle root ({error}).") from error
    identities = set()
    for root in roots:
        try:
            info = root.stat()
        except (FileNotFoundError, NotADirectoryError):
            continue
        identities.add((info.st_dev, info.st_ino))
    return identities


def _inside_bundle(directory, bundle_roots):
    if not bundle_roots:
        return False
    ancestor = os.dup(directory)
    try:
        info = os.fstat(ancestor)
        identity = (info.st_dev, info.st_ino)
        while identity not in bundle_roots:
            parent = os.open("..", verifier._ANCESTOR_DIRECTORY_FLAGS, dir_fd=ancestor)
            os.close(ancestor)
            ancestor = parent
            info = os.fstat(ancestor)
            parent_identity = (info.st_dev, info.st_ino)
            if identity == parent_identity:
                return False
            identity = parent_identity
        return True
    finally:
        os.close(ancestor)


@contextmanager
def _stage_output(directory, content):
    temporary = ".wave4-report-" + secrets.token_hex(12)
    descriptor = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600,
                         dir_fd=directory)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8") as target:
            os.fchmod(target.fileno(), 0o600)
            target.write(content)
            target.flush()
            os.fsync(target.fileno())
        yield temporary
    finally:
        try:
            os.unlink(temporary, dir_fd=directory)
        except FileNotFoundError:
            pass


def _write_outputs(outputs, manifest, other_inputs):
    if not outputs:
        return
    bundle_roots = _bundle_root_ids(manifest)
    sources = {Path(source).absolute() for source in (manifest, *other_inputs) if source is not None}
    source_ids = set()
    for source in sources:
        try:
            info = source.stat()
        except OSError:
            continue
        source_ids.add((info.st_dev, info.st_ino))

    # Validate both destinations before staging any files. Directory-relative
    # calls keep writes confined to the parents opened without following links.
    with ExitStack() as stack:
        pending, destinations = [], set()
        for path, content in outputs:
            path = Path(path).absolute()
            if path.anchor != "/" or ".." in path.parts or not path.name or "\0" in os.fspath(path):
                raise InputError(f"Report output must name a file on a path without traversal ({str(path)!r}).")
            directory = stack.enter_context(verifier._open_bundle_root(path.parent))
            if _inside_bundle(directory, bundle_roots):
                raise InputError(f"Report output {str(path)!r} is inside the Wave 4 evidence bundle.")
            parent = os.fstat(directory)
            folded_name = unicodedata.normalize("NFD", unicodedata.normalize("NFD", path.name).casefold())
            destination = (parent.st_dev, parent.st_ino, folded_name)
            if destination in destinations:
                raise InputError("Markdown and JSON must use distinct output files.")
            destinations.add(destination)
            original = _output_stamp(directory, path.name)
            if path in sources or (original is not None and original[:2] in source_ids):
                raise InputError("A report output would replace an input file.")
            pending.append((directory, path.name, original, content))

        staged = [(directory, name, original, stack.enter_context(_stage_output(directory, content)))
                  for directory, name, original, content in pending]

        for directory, name, original, temporary in staged:
            if _output_stamp(directory, name) != original:
                raise InputError(f"Report output {name!r} changed while staging the report.")
            os.replace(temporary, name, src_dir_fd=directory, dst_dir_fd=directory)


_HELP = """Baseline JSON
  {"budgets": [
    {"track": "populated", "metric": "platforms.linux/amd64.budgets.publicationP95Seconds", "limit": 5, "baseline": 4.5},
    {"track": "powerLoss", "metric": "faultWindows.admission.elapsedFromCutSeconds", "limit": 90},
    {"track": "canary", "metric": "site.minimumFreeBytes", "limit": 4096}
  ]}
  Use canonical numeric observations under tracks.<track>.results. Each row
  sets a limit and may record a baseline value. The metric sets the comparison
  direction. Positive margins are within budget. Baseline delta is observed
  minus baseline. Deltas and margins use up to 28 significant digits.
  Cache and staging peaks and numeric compression ratios belong to the
  supplemental qualification evidence.

Open cases JSON
  [{"id": "#123", "title": "Review a pipeline case", "classification": "held",
    "owner": "Case owner", "rationale": "Pending review"}]
  Classifications are blocking, deferred-post-cutover, and held. Use unique IDs.

Output paths select formats when --format and --json are omitted. Selected
formats without a path go to stdout (Markdown first if both). Output paths
must be free of symbolic links. Each output file is replaced atomically with
mode 0600. Report files must be outside the bundle. Keep optional inputs
outside the bundle to preserve its inventory.

Exit codes
  0  Valid bundle and report generated. With --fail-on-blocked, review-ready.
  1  Verification or input/output error.
  2  Valid bundle, blocked adoption, and --fail-on-blocked set.
"""


class _ArgumentParser(argparse.ArgumentParser):
    def error(self, message):
        self.print_usage(sys.stderr)
        self.exit(1, f"{self.prog}: error: {message}\n")


def main(argv=None):
    parser = _ArgumentParser(
        prog="report:wave4-silo-adoption", description=__doc__, epilog=_HELP,
        formatter_class=argparse.RawDescriptionHelpFormatter, allow_abbrev=False,
    )
    location = parser.add_mutually_exclusive_group()
    location.add_argument("path", type=Path, nargs="?", help="manifest or bundle directory")
    location.add_argument("--manifest", type=Path, help="bundle manifest (default: committed example)")
    location.add_argument("--bundle-dir", type=Path, help="bundle directory containing manifest.json")
    parser.add_argument("--schema", type=Path, default=verifier.DEFAULT_SCHEMA,
                        help="Wave 4 schema (review readiness requires the committed schema bytes)")
    parser.add_argument("--require-jsonschema", action="store_true", help="require a working jsonschema >= 4.2")
    parser.add_argument("--baseline", type=Path, help="baseline and budget JSON file")
    parser.add_argument("--open-cases", type=Path, help="open pipeline cases JSON file")
    output = parser.add_mutually_exclusive_group()
    output.add_argument("--format", choices=("markdown", "json", "both"), help="output format (default: Markdown)")
    output.add_argument("--json", action="store_const", const="json", dest="format", help="alias for --format json")
    parser.add_argument("--output-md", type=Path, help="write Markdown to this file")
    parser.add_argument("--output-json", type=Path, help="write JSON to this file")
    parser.add_argument("--fail-on-blocked", action="store_true", help="exit 2 for a valid but blocked report")
    add_release_arguments(parser, default_help="default: identity in the manifest")
    args = parser.parse_args(argv)

    paths = {"markdown": args.output_md, "json": args.output_json}
    if args.format in paths:
        formats = (args.format,)
        if any(path is not None for name, path in paths.items() if name != args.format):
            parser.error("output path does not match the selected format")
    elif args.format == "both":
        formats = tuple(paths)
    else:
        formats = tuple(name for name, path in paths.items() if path is not None) or ("markdown",)

    manifest = args.manifest or args.path or verifier.DEFAULT_MANIFEST
    if args.bundle_dir is not None:
        manifest = args.bundle_dir / "manifest.json"
    elif args.path is not None:
        try:
            if args.path.is_dir():
                manifest = args.path / "manifest.json"
        except OSError as error:
            print(f"Could not access Wave 4 evidence path {str(args.path)!r} ({error.strerror or error}).",
                  file=sys.stderr)
            return 1

    try:
        selection = select_release(args, default=None)
    except ValueError as error:
        parser.error(str(error))
    report = build_report(manifest, schema=args.schema, baseline=args.baseline, open_cases=args.open_cases,
                          require_jsonschema=args.require_jsonschema, selection=selection)
    renderers = {"markdown": render_markdown, "json": render_json}
    rendered = {name: renderers[name](report) for name in formats}
    errors = report["verification"]["errors"] + report["inputErrors"]
    try:
        _write_outputs([(paths[name], content) for name, content in rendered.items() if paths[name] is not None],
                       manifest, (args.schema, args.baseline, args.open_cases))
        stdout = [content for name, content in rendered.items() if paths[name] is None]
        if stdout:
            sys.stdout.write("\n".join(stdout))
    except (InputError, OSError) as error:
        for message in (*errors, f"Could not write Wave 4 report ({error})"):
            print(message, file=sys.stderr)
        return 1

    if errors:
        return 1
    return 2 if args.fail_on_blocked and report["adoptionDecision"] == "blocked" else 0


if __name__ == "__main__":
    sys.exit(main())
