# Sky-context program closeout for #1391

Snapshot read on **2026-12-02 at 01:10:04 UTC** against `origin/development/v1` at `a7e0401a8a444b69f832c8e9c3c2bbc791211952`. The core verdict is **fail**. The installed W1 and W2 satellite arms for #1395 each met 0 of 5 scored deadlines. Failed core acceptance takes precedence over incomplete evidence. Six issues are closed with verified merge history. Eight required issues are open. The fifteenth, #1396, is separately gated and may remain open at core closeout. [Program issue and discussion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391) · [Target commit](https://github.com/HualapaiValley/HVO.SkyMonitor/commit/a7e0401a8a444b69f832c8e9c3c2bbc791211952)

## Reconciliation matrix

`closed-verified` records closure in the issue tracker and evidence on the target for the issue's accepted scope. Open rows identify the next acceptance work. Merge SHAs in the table are abbreviated and recorded in full in `program-closeout-reconciliation.example.json`.

| Work package | State at target | Accepted scope and remaining gates |
| --- | --- | --- |
| [#1402](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1402) Shared orbital contracts | `closed-verified` | Immutable orbital contracts and conformance fixtures delivered by PR #1408 (`37f52a928`). [Contracts](../contracts/orbital-elements-v1.md) |
| [#528](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/528) Durable acquisition | `closed-verified` | PR #1423 (`bf573720d`) delivered retained snapshots and refresh. PR #1450 (`e20bf848b`) completed off-sweep scheduling and warm handoff before issue closure. [Refresh runbook](../runbooks/orbital-elements-refresh.md) · [Closure record](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/528#issuecomment-6301176293) |
| [#523](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/523) Measured astrometry | `closed-verified` | PR #2171 (`1d50ae6d4`) closed software and virtual acceptance for retained measured solutions, pixel–sky tools and optical review. Physical profile qualification belongs to #1107. [Measured astrometry](../runbooks/measured-astrometry.md) |
| [#1392](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1392) Orbital status and controls | `closed-verified` | PR #1440 (`ae4e2de2f`) delivered readback, manual refresh/recovery and the existing Automations schedule controls. [Closure record](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1392#issuecomment-6290655280) |
| [#1393](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1393) Pass list and predicted layers | `closed-verified` | PR #2255 (`ffc1f9c19`) delivered pass directions and observer twilight. PR #2259 (`935ba8b6d`) closed exposure-bound predicted-layer and browser acceptance. Physical illumination and cadence retain their own gates. [Closing evidence](../validation/satellite-presentation-v1/closing-evidence-1393.md) |
| [#1394](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1394) Obstruction profiles | `closed-verified` | PR #1734 (`12897952a`) closed shared versioned horizon, mask and retained-geometry software acceptance. A surveyed installation needs its own evidence. [Horizon evidence](../validation/horizon-obstruction-1394.md) |
| [#526](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/526) Measured source associations | `open-live-evidence-pending` | Software closeout landed in PR #2283 (`8d8625a26`). Run an authorized installed canary for qualified measured labels, degraded/expected-layer behavior and archive/replay identity on the intended graph and cadence. Qualify the selected physical rig with #1107 and obtain the owner's scope and adoption decision. [Native-resolution VirtualSky evidence](../validation/issue-526-measured-association-qualification.md) |
| [#527](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527) Orbital data policy | `open-live-evidence-pending` | PR #2281 (`550c8e59e`) finalized the v1 policy. From an already authorized schedule, measure live CSV bytes and per-object record changes over consecutive update windows. Resolve added population coverage and supplemental access, terms, precedence and redistribution with the owner before expanding adoption. [Decision ledger](../planning/orbital-data-decision-527.md) |
| [#529](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529) Propagation and projection | `open-live-evidence-pending` | PR #2139 (`dbdaaaeb3`) delivered retained CSV/OMM and legacy JSON replay. PR #2284 (`a7e0401a8`) delivered capture timing provenance and bounded reference-population work. Qualify refreshed active-population load and the #1395 deadline. Bound age/maneuver error and physical shadow with independent references, and record the supported envelope and remaining Unknowns. [Component evidence](../validation/orbital-prediction-v1/component-resources.md) · [Physical evidence boundary](../planning/orbital-data-decision-527.md) |
| [#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530) Measured streak association | `open-software-pending` | PRs #2218, #2253 and #2254 landed causal association, operator review and a held-out synthetic cohort. Land the retrospective producer, prove replay/retry and preservation of the original, and verify exact exposure/clock provenance with #529. Extend held-out evidence to representative actual-sensor confusers and calibrated real-sky cases. Obtain the owner's accuracy and withholding disposition. [Held-out software evidence](../validation/causal-satellite-association-530.md) · [Producer handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530#issuecomment-7319835583) |
| [#1395](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) Integrated cadence | `open-live-evidence-pending` | PRs #2260–#2262 landed the harness, installed Silo and contention slices. Installed W1 and W2 satellite arms each missed all five scored deadlines. Resolve the W2 integration correction and representative population/confuser work on the target, and rerun sustained baseline/enabled installed workloads with #530 accuracy evidence. Record the owner's treatment of degraded inputs before scoring. Pin Pi 5 and selected physical-profile evidence for hardware claims. [Installed measurements](../validation/satellite-cadence-1395-installed.md) · [Contention limits](../validation/satellite-cadence-1395-contention.md) · [Open qualification work](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7323728523) |
| [#1388](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1388) Independent OpenNGC | `open-live-evidence-pending` | PR #1804 (`88f00203e`) delivered independent catalogs, lifecycle and layer controls. HYG 4.4 is the release star catalog. Reconcile the approved HYG 4.4/OpenNGC asset identities and owner-ready installed lifecycle/readback evidence for the release configuration. Obtain owner closure disposition for #1388 and record the closure of #1824, #1895, #1896 and #1899 against the older #1388 comment. [Catalog design and validation boundary](../catalog/openngc-independent.md) · [Older follow-up record](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1388#issuecomment-6847473922) · [Release scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1388#issuecomment-7227356958) |
| [#1107](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1107) Physical calibration | `open-hardware-pending` | Operator selects and schedules camera/lens rigs, stable conditions and an independent reference. Retain raw captures and held-out tolerances for optical distortion, response, stability, uncertainty and systematic floors. Verify explicit acceptance, rejected-candidate retention and rollback on the real rig. [Virtual-to-hardware handoff](../astronomy/virtual-astrometry-qualification-v1.md) |
| [#1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171) Native Pi qualification | `open-hardware-pending` | Reserve an actual Pi 5 and execute pinned ARM64 artifacts against the applicable #1170 W1/W2/W6 workloads. Report ABI and correctness canaries, latency/tails, resource and thermal headroom, backlog and drain. Owner records the supported CPU profile and any separately qualified acceleration. [Workload manifest](../validation/issue-1170-pipeline-manifest.json) |
| [#1396](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1396) Optional sky layers | `optional-deferred` | PR #2164 landed the source/contracts, and #2166/#2167 landed the meteor-shower and small-body fixtures. Production slices M1/S1 await explicit fixture approval. #1396 is always outside the #1391 core blocker set. [Source and delivery plan](../planning/sky-layers-source-decision-1396.md) · [Fixture gate](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1396#issuecomment-7218957602) |

Two historical #1391 index items sit outside the 15 reconciliation rows. #1397 was closed as a duplicate and folded into #1396 on 2026-11-11. #1398 was closed as completed on 2026-10-21. [#1397](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1397) · [#1398](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1398)

## Evidence dependencies

Arrows bind evidence to the scope that consumes it. They represent technical dependencies. Authorization for live or hardware work comes from its owner and operator.

```mermaid
flowchart LR
  Policy["#527 approved policy"] --> Contracts["#1402 contracts"]
  Contracts --> Acquisition["#528 acquisition"]
  Contracts --> Tracks["#529 tracks"]
  Acquisition -->|Retained live data| Tracks
  Acquisition --> CatalogUI["#1392 orbital controls"]
  Tracks --> PassUI["#1393 predicted layers"]
  Tracks --> Match["#530 measured streak association"]
  Acquisition --> Match
  Sources["#526 software association"] --> Astrometry["#523 measured astrometry"]
  Astrometry -->|Accepted geometry| Match
  Astrometry --> Optics["#1107 physical calibration"]
  Horizon["#1394 obstruction"] -.->|Configured site only| Tracks
  Match --> Cadence["#1395 installed cadence"]
  Acquisition --> Cadence
  PassUI --> Cadence
  Optics -.->|Physical rig claims| Cadence
  Pi["#1171 native Pi evidence"] -.->|Pi claims| Cadence
  OpenNGC["#1388 independent catalog"]
  Optional["#1396 optional layers"]
```

The approved #527 checkpoint is enough for the delivered contracts. #529 may use frozen fixtures and configured geometry for nominal work. Live or calibrated claims consume the relevant retained inputs and physical evidence from their owning rows. [Roadmap and activation record](../roadmap.md)

## Collect and verify a closeout bundle

1. Pin the audited `development/v1` SHA, issue states and owner decisions. Retain an issue/PR readback and verify every claimed merge against the audited commit with `git merge-base --is-ancestor`. Credit only delivery present in that history. Record the tested revision for every terminal gate and demonstrate that its evidence still applies to the audited revision.
2. Predeclare the supported hardware, configuration, resolution, population and acceptance thresholds. Inventory the image/build/configuration, workload and reproduction commands, rig/site/clock/calibration, catalog/orbit and raw hashes, and exposure/readout provenance. Preserve the original versus later inputs and their output identities. Retain controls, failures, cancellation/restart, reversible owner actions and raw readback as applicable. Use separate evidence for configured geometry, measured calibration and independent physical truth.
3. For #1395, measure each causal result from frame availability through durable local publication. For a five-second installed claim, use the earlier of the nominal deadline and the next actual completed image. Include admission, queue wait, preparation, detection, matching, rendering and publication. Report the baseline and enabled workload, sample counts, per-frame timing, misses, throughput/tails, CPU, allocation/working set, I/O, backlog/drain, concurrent refresh/planning/storage and overload outcomes. Report completeness separately from timely terminal status. Keep centered N+2 window closure to base/layer publication on its own clock. Seal the held-out accuracy partition and thresholds before tuning. [Cadence protocol](../validation/satellite-cadence-1395.md) · [Installed scoring](../validation/satellite-cadence-1395-installed.md)
4. Put copied, shareable evidence files in a private, quiescent `bundle_root`. Keep the manifest and schema outside that directory. Inventory every file by its slash-separated relative path, SHA-256 of its exact bytes and `sizeBytes`. Use regular files with a link count of one and their parent directories. Use ASCII letters, digits, `_`, `-` and `.` in path components, with an initial letter, digit, `_` or `-`. Keep credentials and restricted provider/raw data in their approved custody and bundle permitted aggregates or redacted receipts. Attach artifacts to the gates and attestations they substantiate.
5. Build the manifest with `program-closeout-reconciliation.schema.json`. Each gate has its own `status`, `criteria` and evidence paths. A `pass` or `fail` requires an assessed commit, completion time, evidence and a verifier's attestation. A closed work package additionally requires its GitHub close time, closing or acceptance commit, all its gates passed and an attestation. For open core rows, use the first outstanding category in software, live evidence, hardware order. An owner-only gap uses `open-live-evidence-pending`. List exactly one `openBlockers` record per non-passing core gate with its accountable owner and next action. `unqualifiedScopes` records unsupported claims and limitations alongside any related blockers. Keep `[1396]` in `optionalDeferredIssues` while #1396 is deferred.
6. Have the operator and accountable program owner independently read the live gate evidence and record approval in their respective `signOff` entries. Each approval artifact names the signer, role, audited target SHA, accepted evidence and claims. Both approvals must be timestamped at or after the latest gate or closure attestation and at or before `auditedAtUtc`. Apply verdict precedence `fail` > `incomplete` > `pass`. Any failed core gate requires `fail`. With no failed core gate, use `incomplete` whenever a pass condition is unmet. A `pass` requires a live audit, all 14 core rows `closed-verified`, an empty `openBlockers` list and both valid approvals. Deferred #1396 work is outside the core verdict. Keep #1391 open until the operator accepts a verified live `pass`.

## Run the inline validator

Run from the repository root on Linux with Python 3.11+ and `jsonschema >= 4.0` installed. The command defaults to the checked-in synthetic example. For a live audit, export `SKY_CONTEXT_MANIFEST` and `SKY_CONTEXT_BUNDLE_ROOT` with the manifest and directory paths before running the same command. Set `SKY_CONTEXT_BUNDLE_ROOT` to an absolute path or a path relative to the current directory, with no `..` or symlinked components. Leave it unset for the synthetic example. Use the schema and validator from a trusted checkout. Timestamps use RFC 3339 civil times with an explicit UTC offset and up to nine fractional digits. Leap-second labels are outside the manifest format.

The schema checks structure and verdict precedence. The inline validator also checks timestamp order across fields, artifact references and local file integrity. The operator verifies issue/merge provenance, evidence content, signer identity and authority before accepting a live audit. The example's `closed-verified` rows are repository references with synthetic attestations. Its program sign-off entries are empty.

```bash
python3 -P -E - docs/sky-context/program-closeout-reconciliation.schema.json \
  "${SKY_CONTEXT_MANIFEST:-docs/sky-context/program-closeout-reconciliation.example.json}" \
  "${SKY_CONTEXT_BUNDLE_ROOT:-}" <<'PY'
import hashlib
import json
import math
import os
import re
import stat
import sys
from contextlib import ExitStack
from datetime import datetime
from importlib.metadata import version
from pathlib import PurePosixPath

DATE_TIME = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]((?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9])"
    r"(?:\.([0-9]{1,9}))?([Zz]|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"duplicate JSON key {key!r}")
        result[key] = value
    return result


def reject_constant(value):
    raise ValueError(f"non-JSON numeric constant {value}")


def finite_float(value):
    number = float(value)
    require(math.isfinite(number), f"non-finite JSON number {value!r}")
    return number


def load_json(path):
    with open(path, encoding="utf-8") as source:
        return json.load(source, object_pairs_hook=unique_object,
                         parse_constant=reject_constant, parse_float=finite_float)


def instant(value):
    match = DATE_TIME.fullmatch(value)
    require(match is not None, f"invalid RFC 3339 timestamp {value!r}")
    day, time, fraction, zone = match.groups()
    wall = datetime.fromisoformat(f"{day}T{time}")
    seconds = wall.toordinal() * 86400 + wall.hour * 3600 + wall.minute * 60 + wall.second
    if zone.upper() != "Z":
        offset = int(zone[1:3]) * 3600 + int(zone[4:6]) * 60
        seconds += offset if zone[0] == "-" else -offset
    return seconds * 1_000_000_000 + int((fraction or "").ljust(9, "0"))


def check_schema(schema, manifest):
    from jsonschema import Draft202012Validator, FormatChecker, exceptions

    formats = FormatChecker()

    @formats.checks("date-time", raises=ValueError)
    def date_time(value):
        if isinstance(value, str):
            instant(value)
        return True

    try:
        Draft202012Validator.check_schema(schema)
        Draft202012Validator(schema, format_checker=formats).validate(manifest)
    except (exceptions.SchemaError, exceptions.ValidationError) as error:
        path = "/".join(map(str, error.absolute_path)) or "$"
        raise ValueError(f"{path}: {error.message[:240]}") from error


def check_records(manifest, artifacts):
    mode = manifest["evidenceMode"]
    audited_at = instant(manifest["auditedAtUtc"])
    checkpoints = []
    expected_blockers = set()

    def check_paths(paths):
        for path in paths:
            require(path in artifacts, f"evidence path {path!r} is absent from artifacts")

    def check_sign_off(sign_off, earliest, subject):
        require(sign_off["evidenceMode"] == mode, f"{subject}: attestation mode differs from audit mode")
        check_paths([sign_off["artifactPath"]])
        signed_at = instant(sign_off["signedAtUtc"])
        require(earliest <= signed_at <= audited_at,
                f"{subject}: sign-off precedes gate completion or closure, or follows auditedAtUtc")
        return signed_at

    for package in manifest["workPackages"]:
        issue = package["issue"]
        gate_attestations = []
        gaps = set()
        for name, gate in package["gates"].items():
            check_paths(gate["evidence"])
            if gate["status"] != "pass":
                gaps.add(name)
            if "completedAtUtc" in gate:
                gate_attestations.append(check_sign_off(
                    gate["signOff"], instant(gate["completedAtUtc"]), f"#{issue}/{name}"
                ))
        checkpoints.extend(gate_attestations)
        closure = package["closure"]
        if closure is not None:
            earliest = max([instant(closure["closedAtUtc"]), *gate_attestations])
            checkpoints.append(check_sign_off(closure["signOff"], earliest, f"#{issue} closure"))
        elif issue != 1396:
            require(gaps, f"#{issue}: open package needs an outstanding gate")
            expected_blockers.update((issue, name) for name in gaps)
            category = next((name for name in ("software", "live-evidence", "hardware") if name in gaps),
                            "live-evidence")
            require(package["status"] == f"open-{category}-pending", f"#{issue}: status disagrees with its gates")

    blockers = [(row["issue"], row["gate"]) for row in manifest["openBlockers"]]
    require(len(blockers) == len(set(blockers)) and set(blockers) == expected_blockers,
            "openBlockers must list each non-passing core gate exactly once")
    program_sign_off = manifest["signOff"]
    latest_checkpoint = max(checkpoints, default=0)
    for role, sign_off in program_sign_off.items():
        if sign_off is not None:
            check_sign_off(sign_off, latest_checkpoint, f"program {role}")

    core_packages = [package for package in manifest["workPackages"] if package["issue"] != 1396]
    if any(
        gate["status"] == "fail"
        for package in core_packages
        for gate in package["gates"].values()
    ):
        expected_verdict = "fail"
    elif (
        mode == "live-program-audit"
        and all(package["status"] == "closed-verified" for package in core_packages)
        and not blockers
        and all(sign_off is not None for sign_off in program_sign_off.values())
    ):
        expected_verdict = "pass"
    else:
        expected_verdict = "incomplete"
    require(manifest["verdict"] == expected_verdict, f"verdict must be {expected_verdict!r}")


def file_stamp(info):
    return (info.st_dev, info.st_ino, info.st_mode, info.st_nlink,
            info.st_size, info.st_mtime_ns, info.st_ctime_ns)


def check_bundle(bundle_root, artifacts):
    def open_directory(name, parent=None):
        return os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=parent)

    seen = set()
    parents = {parent.as_posix() for path in artifacts for parent in PurePosixPath(path).parents}

    def walk(directory, prefix=""):
        start = file_stamp(os.fstat(directory))
        for name in sorted(os.listdir(directory)):
            path = f"{prefix}{name}"
            entry = os.stat(name, dir_fd=directory, follow_symlinks=False)
            require(not stat.S_ISLNK(entry.st_mode), f"symlink in bundle {path!r}")
            if stat.S_ISDIR(entry.st_mode):
                require(path in parents, f"unlisted directory {path!r}")
                child = open_directory(name, directory)
                try:
                    require(file_stamp(os.fstat(child)) == file_stamp(entry), f"changed directory {path!r}")
                    walk(child, f"{path}/")
                finally:
                    os.close(child)
                continue
            require(stat.S_ISREG(entry.st_mode), f"non-regular bundle entry {path!r}")
            require(entry.st_nlink == 1, f"hardlink in bundle {path!r}")
            require(path in artifacts, f"unlisted file {path!r}")
            expected = artifacts[path]
            descriptor = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory)
            with os.fdopen(descriptor, "rb") as artifact:
                require(file_stamp(os.fstat(descriptor)) == file_stamp(entry), f"changed file {path!r}")
                require(entry.st_size == expected["sizeBytes"], f"size mismatch for {path!r}")
                digest = hashlib.sha256()
                size = 0
                for block in iter(lambda: artifact.read(1024 * 1024), b""):
                    size += len(block)
                    require(size <= entry.st_size, f"file grew during verification {path!r}")
                    digest.update(block)
                require(size == entry.st_size and file_stamp(os.fstat(descriptor)) == file_stamp(entry),
                        f"changed file {path!r}")
            require(digest.hexdigest() == expected["sha256"], f"SHA-256 mismatch for {path!r}")
            seen.add(path)
        require(file_stamp(os.fstat(directory)) == start, f"changed bundle directory {prefix or '.'!r}")

    root = PurePosixPath(bundle_root)
    parts = root.parts[1:] if root.is_absolute() else root.parts
    require(".." not in parts, "bundle_root contains path traversal")
    with ExitStack() as opened:
        directory = open_directory("/" if root.is_absolute() else ".")
        opened.callback(os.close, directory)
        for part in parts:
            directory = open_directory(part, directory)
            opened.callback(os.close, directory)
        walk(directory)
    missing = artifacts.keys() - seen
    require(not missing, f"missing bundle files {sorted(missing)!r}")


def main():
    require(sys.version_info >= (3, 11) and getattr(sys.flags, "safe_path", False), "use Python 3.11+ with -P")
    require(int(version("jsonschema").split(".", 1)[0]) >= 4, "install jsonschema >= 4.0")
    schema_path, manifest_path, bundle_root = sys.argv[1:]
    schema, manifest = load_json(schema_path), load_json(manifest_path)
    check_schema(schema, manifest)
    artifacts = {row["path"]: row for row in manifest["artifacts"]}
    require(len(artifacts) == len(manifest["artifacts"]), "duplicate artifact path")
    check_records(manifest, artifacts)
    if manifest["evidenceMode"] == "live-program-audit":
        require(bool(bundle_root), "live audit requires bundle_root")
        check_bundle(bundle_root, artifacts)
    else:
        require(not bundle_root, "SKY_CONTEXT_BUNDLE_ROOT must not be set for synthetic-example manifests")
    print(f"Valid {manifest['evidenceMode']} manifest ({manifest['verdict']}).")


try:
    main()
except (ImportError, OSError, ValueError) as error:
    sys.exit(f"Invalid evidence: {error}")
PY
```
