# Physical qualification master protocol for #1166

Use this protocol to qualify one revision and its declared physical profiles across
three independently judged campaigns. Schedule capture with the operator and reserve
Pi test capacity before running. Record the exact revision, host, profile, inputs,
commands, resource limits, acceptance thresholds, and applicable software prerequisites
before measurement. Publish the disposition and limits for each tested profile. Use
`blocked` for a missing input or run and `fail` for a measured violation. Record the
reason and the next reproducible action for either outcome. [Epic #1166](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166)

## Core campaigns

### Physical optical calibration and astrometry

Pin the actual camera, lens, readout, site, UTC and clock health, acquisition settings,
temperature, and source/catalog/calibration/algorithm identities. Retain hashed raw
exposures across usable radius, azimuth, and multiple sky times with trusted independent
reference astrometry. Freeze the tuning and disjoint held-out partitions and physical
tolerances before fitting. Use the tuning frames to estimate physical systematic floors
and hold the floor fixed for independent coverage scoring. Virtual floors are ineligible.

Measure center, focal scale, projection and distortion sufficiency, spatial residuals,
sensor response and saturation, uncertainty coverage, and stability over time and
temperature. Record resource limits and profile-specific accepted, provisional, or
unsupported results. Verify operator review, explicit activation, retention of the
prior revision after rejection, and rollback on the selected rig/profile. Disable
automatic calibration write-back. Consume the applicable #523/#526 products and #1098
foundation, and require #1126/#521/#1167/#1168 only for the projection, catalog, depth,
or exposure claims they support. [Issue #1107](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1107) · [Physical-hardware handoff](../astronomy/virtual-astrometry-qualification-v1.md#physical-hardware-handoff-1107)

### Raspberry Pi ARM64 edge qualification

Build the application and harness as an immutable revision-bound `linux-arm64` artifact
on a development host. Verify its SHA-256 on transfer and run it on the reserved Pi
against isolated state with bounded duration, resources, and confined cleanup. Record
Pi model/revision, RAM, CPU features, OS/kernel/runtime, storage/filesystem, power,
cooling, governor, frequency, and competing loads. Use #1170's accepted representative
W1/W2/W6 workload and immutable or VirtualSky frames. Physical camera access is optional.

Run the required native canaries first, then exercise the complete CPU path with no GPU
library/device requirement. Record cold start and warm service separately from exposure
wait and real cadence. Check checksums, numerical tolerances, coverage/flux/mapping,
and retained lineage on the same runs used to measure CPU, managed/native and shared
memory, peak simultaneous frames, storage/SQLite I/O, throughput/tails, foreground
headroom, backlog and drain. Sustain the workload through warm-up and log temperature,
frequency, undervoltage and throttling against predeclared budgets. Mark energy N/A
when instrumentation is absent. Use actual Pi runs for ARM64 load, performance and
resource conclusions, and return the results and cleanup record to the development host.
[Issue #1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171) · [Celestial pipeline baseline](../performance/celestial-pipeline-dataflow.md)

### Physical ASI174 cloud assessment

For the installed full-frame ASI174 sensor/optics pair, independently qualify a clear
reference and input calibration compatible with the rig, readout, geometry, gain,
exposure, temperature/setpoints, and processing profile. Bind immutable reference pixels
to a compatible v2 manifest and select it explicitly. Predeclare physical fractional
cloud-cover tolerances and score clear, partial, and overcast captures against an
independent physical reference. Keep the VirtualSky result (82.123% classified tiles
in a 50% scenario) as software evidence only.

Verify first-frame/no-reference and incompatible/corrupt reference behavior, reason-coded
unavailability, continued raw capture and preview on optional failure, and bounded
processing cost. Use an isolated candidate graph for authenticated Current Sky and gallery
visual acceptance on the installed rig against the `dashboard.html` design named in #1004.
Keep the Current Sky cloud control off and disabled until the rig has a real qualified
retained product.
Require explicit owner validation and opt-in graph activation for existing installations.
Configuration generation prepares a candidate graph for review. [Issue #1004](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1004) · [Cloud profile runbook](../runbooks/cameraagent-cloud-profile.md)

## ARM64 native ABI capability matrix

Record actual loaded version and SHA-256, resolved binary/executable, RID/ELF architecture,
libc, dependency closure, symbol/ABI checks, and the working canary and its output. Test
the filesystem and subprocess seams used by the selected profile. Inventory library
source and license, and record struct layout, size/alignment, and stride where applicable.

| Manifest entry | CPU gate | Required on-target check |
| --- | --- | --- |
| `arm64NativeAbiMatrix.SkiaSharp` | Required | Load the resolved ARM64 native asset and pass JPEG/PNG encode/decode and presentation canaries. |
| `arm64NativeAbiMatrix.SQLite` | Required | Identify `e_sqlite3` and SQLitePCLRaw resolution. Read a real catalog and exercise applicable WAL/persistence in test state. |
| `arm64NativeAbiMatrix.FFmpeg` | Required | Pin `ffmpeg`/`ffprobe` and transitive dependencies, then run a bounded CPU encode, probe, and output check for the supported codecs. |
| `arm64NativeAbiMatrix.ZwoSdk` | Optional | Record `not-applicable` when unselected. When selected, verify the vendor ARM64 loader, exports, version/hash, and `libusb`. Actual discovery, capture, and USB behavior belong to #288/#1107. |
| `nativeCpuCandidates` | Required when selected | Probe the resolved native library and record its ABI canary, numerical correctness, unavailable path, and comparable end-to-end results for the declared profile. |
| `fixedFunctionAccelerators` | Optional | Probe the codec or ISP facility and record the device, resolved library or executable, driver, and working canary output. |
| `optionalGpuBackends` | Optional compute | Record the backend capability, tests, and CPU baseline according to the GPU procedure below. |

Use `pass`, `fail`, or `blocked` for the three required ABI rows. A Pi pass requires all
three to pass before performance qualification. A `fail` in any required row forces
both `piEdge1171.verdict` and the campaign aggregate `verdict` to `fail`. Record optional
ZWO failure or blockage on its own row while evaluating the camera-free CPU path.

Give each native CPU candidate and fixed-function accelerator a stable `id` unique within
its array. Start IDs with a letter, digit, `_`, or `-` and use only ASCII letters, digits,
`_`, `-`, and `.`. Each entry has a `result` with the same fields as the optional ZWO row.
For `result.status: pass`, record `loadedVersion`, `binarySha256`, and an inventoried
`evidencePath` for the qualification report. Give every other result a `reason`.
On a Pi pass, each native candidate marked `selected: true` must have a passing result.
A managed CPU-only run can omit the two arrays or leave them empty. Report fixed-function
results with `kind: codec` or `kind: isp`. They have their own dispositions independently
of CPU and GPU qualification.
[ARM64 CI runbook](../runbooks/cameraagent-arm64-ci.md) · [ZWO SDK provenance](../runbooks/zwo-asi-sdk.md) · [Encoder contract](../runbooks/time-lapse-generation.md)

## Optional GPU acceleration

The operator's 2026-10-06 clarification requires a complete supported CPU path and
same-host CPU-only correctness and performance baseline. Probe `pi-gpu`, `intel-gpu`,
and `nvidia-gpu` where applicable. Pin the actual backend, version, driver, settings,
workload, and numerical/algorithm identity before dispatch. A working canary precedes
conditional GPU-specific correctness and end-to-end tests. Include startup, transfers,
marshalling, synchronization, memory, numerical precision, foreground cadence, and
cancellation/backend loss. Use the same host and workload for CPU and GPU comparisons.
Scope results to the measured device, profile, and workload. [Operator clarification](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166)

A GPU entry is `qualified` only with passing tests and a positive end-to-end gain that
meets the predeclared threshold. Record `no-benefit` when the tests pass and that gain
is absent. Record `unavailable`, `unsupported`, `deferred`, or `unrun` for the applicable
untested or unsuitable path. Record an unsuccessful candidate as `failed`. Set
`testsStatus` to `unrun` when the GPU tests did not execute, including a candidate that
failed before testing. Use `testsStatus: fail` only with `status: failed`. Use
`testsStatus: pass` for `qualified` and `no-benefit`. A passing Pi campaign includes an
explicit `pi-gpu` record even on a CPU-only run. All GPU dispositions affect only their
backend. CPU and virtual gates use their own evidence. `selectedQualifiedGpuBackends`
includes only backends qualified for the measured profile.

Include `cpuBaselineComparison` when the GPU tests ran and omit it when `testsStatus`
is `unrun`. Set `gpuValue` to `null` when a test failure prevented a comparable
measurement. Bind `workloadSha256` to the inventoried workload manifest. Set the metric,
its gain threshold, and the resource and correctness budgets in advance. Greater throughput
and lower values for the other metrics count as improvement. Record the explicit CPU
fallback execution and product identity. Use reserved CPU identities for unrun paths and
actual CPU identities for retries. Record `candidateExecutionIdentity` and the original
disposition whenever GPU tests ran or a candidate failed before testing. Candidate execution
and product IDs must each be unique across GPU records and differ from every CPU fallback
ID of the same kind, including on retry.

## Portfolio boundaries and sign-off

Use #288 for USB/camera soak, #381 for native ARM64 CI, #158 for environmental adapters,
and #141 for FITS/WCS exporters. These are informational sibling references. The three
campaigns may run independently once their own inputs and permissions are ready. The
dependency direction runs from #1166 to applicable software results. #520 and #1170 can
complete their software and virtual gates independently of physical qualification.
[Roadmap](../roadmap.md)

- The **operator** verifies the declared hardware/profile, reservations, raw lineage,
  reference independence, test isolation, bounded runs, measured results against the
  predeclared tolerances, cleanup, and real-rig review and rollback evidence.
- The **owner** verifies reproducibility and the accepted limits against the exact
  revision, checks every campaign and optional backend disposition, and records any
  authorized profile activation. For existing installations, activation is an explicit
  owner opt-in action. System/driver/firmware changes and live deployment require their
  own authorization.
- `pass` requires all three campaigns passing, live physical evidence, and both people
  signing the reviewed evidence bundle at or after the latest campaign completion.
  `fail` applies whenever any core campaign fails. Otherwise a blocked core campaign
  gives `blocked`. In `synthetic-example` mode, campaign, ABI, native CPU, and
  fixed-function results may only record non-passing dispositions. GPU entries also
  exclude `qualified` and `no-benefit`. Leave `selectedQualifiedGpuBackends` empty
  and set `selected: false` on every native CPU entry.
  Document gaps and next actions on the corresponding issue when reporting a real campaign.

## Validate the evidence bundle

Use a trusted checkout of this protocol and its Draft 2020-12 schema. Run from the repo
root with a POSIX host and Python 3.11+ with `jsonschema>=4.0` in the active environment.
The command defaults to the checked-in blocked example. For live evidence set
`HVO_QUAL_BUNDLE_ROOT` to the real bundle directory and, if needed, set `HVO_QUAL_MANIFEST`
to the manifest filename at the root, default `manifest.json`. With no root set,
`HVO_QUAL_MANIFEST` can override the example path. Use relative paths from the working
directory or absolute paths with symlinks resolved.

Stop bundle writers before validating and sign the reviewed bytes. List every file in
`artifacts` except the manifest itself. Use `/`-separated relative paths with ASCII
letters, digits, `_`, `-`, and `.` within names. Each name starts with a letter, digit,
`_`, or `-`. Each passing campaign's immutable artifact and report paths resolve to
listed files. For Pi the immutable artifact is the transferred application/harness.
For camera runs it binds the raw/reference evidence and frozen profile. The live scan
rejects non-regular files, multiple hardlinks, and unlisted files. A zero exit certifies
the manifest's structure, cross-field invariants, and live bundle integrity. Physical
accuracy and acceptance require review of the signed campaign reports.

```bash
PYTHONPATH= PYTHONNOUSERSITE=1 python3 -P - \
  docs/physical-qualification/physical-qualification-master-evidence.schema.json \
  "${HVO_QUAL_MANIFEST-}" "${HVO_QUAL_BUNDLE_ROOT-}" <<'PY'
from contextlib import ExitStack, contextmanager
from datetime import datetime
from fractions import Fraction
import hashlib
import json
import math
import os
import re
import stat
import sys

try:
    from jsonschema import Draft202012Validator, FormatChecker
    from jsonschema.exceptions import SchemaError, ValidationError
except ImportError as error:
    raise SystemExit("Activate a Python 3.11+ environment with jsonschema>=4.0.") from error

CAMPAIGNS = ("astrometry1107", "piEdge1171", "cloud1004")
CPU_LIBRARIES = ("SkiaSharp", "SQLite", "FFmpeg")
GPU_PASS_STATUSES = ("qualified", "no-benefit")
DIRECTORY_FLAGS = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
FILE_FLAGS = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
TIMESTAMP = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2}T(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9])"
    r"(?:\.([0-9]{1,9}))?(Z|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)
FORMAT_CHECKER = FormatChecker()


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"duplicate JSON key {key!r}")
        result[key] = value
    return result


def reject_constant(token):
    raise ValueError(f"invalid JSON constant {token}")


def finite_float(token):
    value = float(token)
    require(math.isfinite(value), f"non-finite JSON number {token}")
    return value


def load_json(stream):
    return json.loads(stream.read().decode("utf-8"), object_pairs_hook=unique_object,
                      parse_constant=reject_constant, parse_float=finite_float)


def timestamp(value):
    match = TIMESTAMP.fullmatch(value)
    require(match is not None, "expected RFC 3339 date-time with explicit offset")
    whole, fraction, zone = match.groups()
    # Compare offset-aware whole seconds, then the full nanosecond component.
    return datetime.fromisoformat(whole + zone), int((fraction or "").ljust(9, "0"))


@FORMAT_CHECKER.checks("date-time", raises=ValueError)
def valid_date_time(value):
    if isinstance(value, str):
        timestamp(value)
    return True


def snapshot(info):
    return (info.st_dev, info.st_ino, info.st_mode, info.st_nlink,
            info.st_size, info.st_mtime_ns, info.st_ctime_ns)


def lstat(parent, name):
    return os.stat(name, dir_fd=parent, follow_symlinks=False)


@contextmanager
def open_directory(path):
    names = [] if path in (".", "/") else path.removeprefix("/").split("/")
    require(all(name not in ("", ".", "..") for name in names), f"unsafe directory path {path!r}")
    anchor = "/" if path.startswith("/") else "."
    with ExitStack() as owned:
        current = os.open(anchor, DIRECTORY_FLAGS)
        owned.callback(os.close, current)
        chain = []
        for name in names:
            child = os.open(name, DIRECTORY_FLAGS, dir_fd=current)
            owned.callback(os.close, child)
            chain.append((current, name, child))
            current = child
        yield current
        for parent, name, child in chain:
            require(snapshot(lstat(parent, name)) == snapshot(os.fstat(child)),
                    f"directory changed during validation: {name!r}")


def require_regular(info, path):
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1,
            f"expected a regular, single-link file: {path!r}")


@contextmanager
def open_file(parent, name):
    before = lstat(parent, name)
    require_regular(before, name)
    with os.fdopen(os.open(name, FILE_FLAGS, dir_fd=parent), "rb") as stream:
        initial = snapshot(before)
        require(initial == snapshot(os.fstat(stream.fileno())), f"file changed before open: {name!r}")
        yield stream, before
        require(initial == snapshot(os.fstat(stream.fileno())) == snapshot(lstat(parent, name)),
                f"file changed during validation: {name!r}")


def read_json_file(path):
    parent, name = os.path.split(path)
    with open_directory(parent or ".") as directory, open_file(directory, name) as (stream, _):
        return load_json(stream)


def verify_file(parent, name, path, record):
    with open_file(parent, name) as (stream, info):
        expected_size = record["sizeBytes"]
        require(info.st_size == expected_size, f"size mismatch: {path!r}")
        digest = hashlib.sha256()
        size = 0
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            size += len(chunk)
            require(size <= expected_size, f"size mismatch: {path!r}")
            digest.update(chunk)
        require(size == expected_size, f"size mismatch: {path!r}")
        require(digest.hexdigest() == record["sha256"], f"SHA-256 mismatch: {path!r}")


def verify_inventory(directory, manifest_name, manifest_info, artifacts):
    remaining = set(artifacts) | {manifest_name}

    def walk(parent, prefix):
        before = snapshot(os.fstat(parent))
        for name in sorted(os.listdir(parent)):
            path = prefix + name
            info = lstat(parent, name)
            if stat.S_ISDIR(info.st_mode):
                child = os.open(name, DIRECTORY_FLAGS, dir_fd=parent)
                try:
                    require(snapshot(info) == snapshot(os.fstat(child)), f"directory changed: {path!r}")
                    walk(child, path + "/")
                    require(snapshot(info) == snapshot(lstat(parent, name)), f"directory changed: {path!r}")
                finally:
                    os.close(child)
                continue
            require_regular(info, path)
            require(path in remaining, f"unlisted file: {path!r}")
            if path == manifest_name:
                require(snapshot(info) == snapshot(manifest_info), f"manifest changed: {path!r}")
            else:
                verify_file(parent, name, path, artifacts[path])
            remaining.remove(path)
        require(before == snapshot(os.fstat(parent)), f"directory changed: {prefix or '.'!r}")

    walk(directory, "")
    require(not remaining, f"missing bundle files: {sorted(remaining)!r}")


def check_rollup(manifest):
    campaigns = [manifest[key] for key in CAMPAIGNS]
    verdicts = {campaign["verdict"] for campaign in campaigns}
    expected = "fail" if "fail" in verdicts else "blocked" if "blocked" in verdicts else "pass"
    require(manifest["verdict"] == expected, f"core verdicts require aggregate {expected!r}")
    live = manifest["evidenceMode"] == "live-physical-campaign"
    require(live or "pass" not in verdicts, "a synthetic example cannot claim a campaign pass")
    sign_off = manifest.get("signOff")
    require(expected != "pass" or sign_off is not None, "a pass requires sign-off")
    if sign_off is not None:
        completions = [timestamp(c["completedAtUtc"]) for c in campaigns if "completedAtUtc" in c]
        require(not completions or timestamp(sign_off["signedAtUtc"]) >= max(completions),
                "sign-off predates the latest campaign completion")


def check_gpu(manifest, artifacts):
    entries = manifest["optionalGpuBackends"]
    selected = manifest["selectedQualifiedGpuBackends"]
    if manifest["evidenceMode"] == "synthetic-example":
        require(not selected, "a synthetic example cannot select a qualified GPU backend")
        require(all(entry["status"] not in GPU_PASS_STATUSES for entry in entries),
                "a synthetic example cannot claim passing GPU tests")
    if manifest["piEdge1171"]["verdict"] == "pass":
        require(any(entry["backend"] == "pi-gpu" for entry in entries),
                "Pi pass requires an explicit pi-gpu record")
    qualified = {entry["backend"] for entry in entries if entry["status"] == "qualified"}
    require(set(selected) <= qualified, "only qualified GPU backends can be selected")
    candidates = [entry["candidateExecutionIdentity"] for entry in entries
                  if "candidateExecutionIdentity" in entry]
    for key in ("executionId", "productId"):
        require(len({identity[key] for identity in candidates}) == len(candidates),
                f"GPU candidate {key} values must be distinct")
    artifact_hashes = {record["sha256"] for record in artifacts.values()}
    for entry in entries:
        backend = entry["backend"]
        status = entry["status"]
        tests = entry["testsStatus"]
        fallback = entry["fallbackExecutionIdentity"]
        candidate = entry.get("candidateExecutionIdentity")
        if status in GPU_PASS_STATUSES:
            require(tests == "pass", f"{backend}: {status} requires passing GPU tests")
        elif tests != "unrun":
            require(status == "failed" and tests == "fail",
                    f"{backend}: status {status!r} is incompatible with testsStatus {tests!r}")
        if status == "failed" or tests != "unrun":
            require(candidate is not None, f"{backend}: missing candidate execution identity")
        require(fallback["backend"] == "cpu", f"{backend}: fallback must use CPU identity")
        require(candidate is None or candidate["backend"] == backend,
                f"{backend}: candidate execution backend mismatch")
        for identity in candidates:
            require(fallback["executionId"] != identity["executionId"]
                    and fallback["productId"] != identity["productId"],
                    f"{backend}: CPU fallback reuses a GPU execution or product identity")
        if tests == "unrun":
            require("cpuBaselineComparison" not in entry,
                    f"{backend}: unrun GPU tests cannot have a CPU baseline comparison")
            continue
        comparison = entry.get("cpuBaselineComparison")
        require(comparison is not None, f"{backend}: GPU tests require a CPU baseline comparison")
        require(comparison["cpuHost"] == comparison["gpuHost"], f"{backend}: CPU and GPU must use the same host")
        require(comparison["workloadSha256"] in artifact_hashes, f"{backend}: workload manifest is unlisted")
        require(comparison["evidencePath"] in artifacts, f"{backend}: comparison report is unlisted")
        if status in GPU_PASS_STATUSES:
            cpu = Fraction(str(comparison["cpuValue"]))
            gpu = Fraction(str(comparison["gpuValue"]))
            gain = gpu - cpu if comparison["metric"] == "throughput-frames-per-second" else cpu - gpu
            threshold = Fraction(str(comparison["minimumGainPercent"]))
            has_benefit = gain > 0 and gain * 100 >= cpu * threshold
            require(has_benefit == (status == "qualified"),
                    f"{backend}: status disagrees with the measured end-to-end gain")


def check_manifest(manifest, validator):
    validator.validate(manifest)
    check_rollup(manifest)
    artifacts = {record["path"]: record for record in manifest["artifacts"]}
    require(len(artifacts) == len(manifest["artifacts"]), "duplicate artifact path")
    for key in CAMPAIGNS:
        campaign = manifest[key]
        if "immutableArtifactPath" in campaign:
            record = artifacts.get(campaign["immutableArtifactPath"])
            require(record is not None and record["sha256"] == campaign["immutableArtifactSha256"],
                    f"{key}: immutable artifact is unlisted or has a mismatched SHA-256")
        for role, path in campaign.get("evidence", {}).items():
            require(path in artifacts, f"{key}: unlisted evidence for {role}")
    matrix = manifest["arm64NativeAbiMatrix"]
    required_statuses = {matrix[key]["status"] for key in CPU_LIBRARIES}
    native = manifest.get("nativeCpuCandidates", [])
    fixed_function = manifest.get("fixedFunctionAccelerators", [])
    pi = manifest["piEdge1171"]
    require("fail" not in required_statuses or pi["verdict"] == "fail",
            "a required ABI failure requires a Pi campaign failure")
    if pi["verdict"] == "pass":
        require(pi["buildHost"] != pi["targetHost"], "Pi artifact must come from a separate development host")
        require(required_statuses == {"pass"},
                "Pi pass requires passing SkiaSharp, SQLite and FFmpeg")
        require(all(not entry["selected"] or entry["result"]["status"] == "pass" for entry in native),
                "Pi pass requires passing results for selected native CPU candidates")
    rows = list(matrix.items())
    for field, entries in (("nativeCpuCandidates", native), ("fixedFunctionAccelerators", fixed_function)):
        require(len({entry["id"] for entry in entries}) == len(entries), f"{field}: duplicate id")
        rows.extend((f"{field}/{entry['id']}", entry["result"]) for entry in entries)
    if manifest["evidenceMode"] == "synthetic-example":
        require(all(row["status"] != "pass" for _, row in rows),
                "a synthetic example cannot claim a passing capability result")
        require(not any(entry["selected"] for entry in native),
                "a synthetic example cannot select a native CPU candidate")
    for name, row in rows:
        if "evidencePath" in row:
            require(row["evidencePath"] in artifacts, f"{name}: unlisted ABI evidence")
    check_gpu(manifest, artifacts)
    return artifacts


def main(schema_path, manifest_path, bundle_root):
    schema = read_json_file(schema_path)
    Draft202012Validator.check_schema(schema)
    validator = Draft202012Validator(schema, format_checker=FORMAT_CHECKER)
    if bundle_root:
        name = manifest_path or "manifest.json"
        require(re.fullmatch(r"[A-Za-z0-9_-][A-Za-z0-9._-]*", name), "use a root-level manifest filename")
        with open_directory(bundle_root) as directory:
            with open_file(directory, name) as (stream, info):
                manifest = load_json(stream)
            artifacts = check_manifest(manifest, validator)
            require(manifest["evidenceMode"] == "live-physical-campaign", "bundle root requires live evidence")
            require(name not in artifacts, "the manifest cannot list itself")
            verify_inventory(directory, name, info, artifacts)
    else:
        path = manifest_path or "docs/physical-qualification/examples/physical-qualification-master-evidence.example.json"
        manifest = read_json_file(path)
        check_manifest(manifest, validator)
        require(manifest["evidenceMode"] == "synthetic-example", "live evidence requires a bundle root")
    print(f"Validated {manifest['evidenceMode']}: verdict={manifest['verdict']}")


try:
    main(*sys.argv[1:])
except ValidationError as error:
    raise SystemExit(f"Validation failed at {error.json_path}: {error.message}") from None
except (OSError, ValueError, RecursionError, SchemaError) as error:
    raise SystemExit(f"Validation failed: {error}") from None
PY
```
