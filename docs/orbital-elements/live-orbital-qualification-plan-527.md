# #527 live orbital-element qualification protocol

[Issue #527](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527) stays
**OPEN** until an operator records real live CSV change and volume measurements,
the owner resolves the wider population and supplemental integration decisions,
and both sign off on the evidence. This protocol documents how to reach that
decision. The committed example is synthetic. The implementation references
below are from `7f88927b2bc1f53e05d141be351f6b955a58ae9a`.
[Remaining research and qualification](../planning/orbital-data-decision-527.md#remaining-research-and-qualification)

## Phase 1 · Live CelesTrak GP CSV measurements

Use one already authorized standalone CameraAgent with its existing schedule.
Capture a proposed minimum of **three successive successful snapshot
publications from distinct update windows**, yielding at least two adjacent
comparisons. Record the actual windows, scheduled and manual attempts,
skipped occurrences, gaps and reasons. Extend the observation if necessary.
The installed source is `celestrak:gp:active`, profile `celestrak-gp-csv-v1`,
at `https://celestrak.org/NORAD/elements/gp.php?GROUP=active&FORMAT=CSV`.
It is disabled by default. The reserved schedule accepts 2–24 hours, suggests
six hours and uses a stable per-installation phase offset of less than 30 minutes.
[CelesTrakGpSource](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpSource.cs) ·
[Schedule setup](../runbooks/orbital-elements-refresh.md#create-the-reserved-definition)

1. **Prove request compliance.** Record durable attempt starts, terminal
   outcomes and the request-log interval you used to reconcile them. Include
   scheduled and manual requests across the shared NAT or outbound proxy.
   `SqliteOrbitalElementsStore.TryBeginAttemptAsync` commits admission before
   dispatch, enforces one local attempt in flight, and counts failed or
   interrupted attempts toward the **7,200-second start-to-start floor**.
   Apply that same floor to the combined active-group ledger per egress.
   `CelesTrakGpClient` sends one full HTTPS GET without redirects, conditional
   headers or HTTP retries. Retain bounded `ETag` and `Last-Modified` when
   present as provenance. Record zero `If-None-Match` and `If-Modified-Since`
   requests. A `304` is an ordinary non-200 halt.
   [Provider policy](../runbooks/orbital-elements-refresh.md#provider-policy) ·
   [Admission store](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/SqliteOrbitalElementsStore.cs) ·
   [Fetch client](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpClient.cs)
2. **Observe stop and recovery behavior.** Stop on any non-200, including
   `403` and `429` on the shared egress. Stop also when the status is invalid
   or a possibly dispatched request has no durable outcome. For an
   `Interrupted` attempt without a recorded HTTP status, set `providerHalted`
   to `true`. Use `providerHalted: false` on an `Interrupted` attempt only
   after durably recording a valid HTTP 200. Record the status when known,
   halt, investigation and explicit operator resume.
   Respect the two-hour floor after resume. For `5xx`, also wait at least
   **900 seconds from the recorded response**. Both time limits survive
   restart and apply to manual attempts. A durably recorded transport failure
   or timeout keeps the last-known-good and waits for the next eligible
   scheduled occurrence. Use the committed controlled cases for responses
   absent from the campaign. Keep fault injection off the provider.
   [Halt and transport cases](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalElementsRefreshJobTests.cs) ·
   [Cooldown across resume and restart](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalCsvRefreshIntegrationTests.cs)
3. **Measure each published snapshot.** Record UTC retrieval and activation,
   media type, content coding and measured wire body bytes when captured
   (`OrbitalFetchResult.WireLengthBytes` and `ContentEncoding`), decoded CSV
   bytes, normalized bytes, manifest bytes, row/record and distinct NORAD
   object counts, epoch range and raw, normalized and manifest hashes.
   Preserve parser and normalizer identity, sanitized source metadata, and
   the credit **US Space Force / Space-Track public GP data via CelesTrak**.
   Leave an unavailable provider generation time unknown. Mark unavailable
   wire sizes with `null` and explain instrumentation gaps. When a completed
   HTTP 200 response has no `Content-Encoding` header,
   `OrbitalFetchResult.ContentEncoding` is `null`. Record `"identity"` in the
   manifest's `contentCoding` field. Use JSON `null` for unobserved coding,
   such as on a transport failure or a `5xx` halt. Report sample counts and
   ranges by coding. The client allows up to 30 seconds and 32 MiB each for
   wire and decoded body, with identity or one checked gzip member. A snapshot
   is bounded to 100,000 records, 128 MiB of normalized payload and 1 MiB of
   manifest.
   [Fetch evidence](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/OrbitalFetchResult.cs) ·
   [Candidate construction](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpNormalizer.cs) ·
   [Snapshot and reader contract](../contracts/orbital-elements-v1.md#snapshot-and-validated-reader)
4. **Measure parsing and validation on the retained bytes.** Use a monotonic
   clock around `CelesTrakGpParser.Parse` and separately around the full
   `CelesTrakGpNormalizer.CreateCandidate` call, which includes its own parse,
   normalization and snapshot validation. Record milliseconds, build/host
   and repeat counts, and report cold and warm timing separately. These
   timings are observations. The client deadline governs fetch and decode.
   Invalid candidates are quarantined without replacing last-known-good.
   The shipped telemetry exposes fetch duration and decoded size. Use the
   stage boundaries in the offline test for parser and candidate timings.
   [Parser](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpParser.cs) ·
   [Telemetry](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/OrbitalElementsTelemetry.cs) ·
   [Stage-by-stage workload](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalElementsRefreshPerformanceTests.cs)
5. **Compute change, storage and traffic.** Key by canonical NORAD catalog
   text and compare sorted record-hash sets per object. Report added and
   removed objects, changed surviving sets and the unchanged count with
   denominators. Preserve distinct records for the same object. Report distinct
   retained bytes by raw and normalized hash plus the manifest and storage
   overhead. `UnchangedPayload` still publishes a new manifest and advances
   successful retrieval. It leaves the last changed-payload activation time
   and element epochs intact. Estimate observed daily traffic and fleet
   scenarios per independent egress. One six-hour schedule permits up to four
   scheduled attempts/day and the floor permits up to twelve total
   attempts/day per egress. At 32 MiB per accepted wire body, the corresponding
   ceilings are 128 and 384 MiB/day, excluding protocol overhead. Account
   separately for unmeasured wire sizes and unsuccessful attempts.
   [Volume and retention baseline](../planning/orbital-data-decision-527.md#csv-change-volume-and-storage) ·
   [Fleet budget](../planning/orbital-data-decision-527.md#site-and-fleet-fetch-budget) ·
   [Publication and deduplication](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/SqliteOrbitalElementsStore.Publication.cs)
6. **Verify offline fallback on an isolated local copy.** Disable outbound
   refresh and verify `OrbitalSnapshotReader.ReadCurrentAsync` and
   `ReadExactAsync` against the expected last-known-good manifest, including
   after restart. Check an absent or damaged snapshot yields the corresponding
   unavailable reason and that exact reads preserve identity. Use the
   store's retention rules to protect active, previous-active, loading and
   referenced inputs. While enabled, the default retrieval-overdue threshold
   is over 12 hours since the last valid provider retrieval. Element health
   is stale when the newest epoch is missing or more than 48 hours old.
   Retrieval age, activation age and per-record prediction age are tracked
   independently. A provider halt can coexist with a readable snapshot.
   [Reader fallback and integrity cases](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalSnapshotReaderTests.cs) ·
   [Health thresholds](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/OrbitalElementsHealthEvaluator.cs) ·
   [Retention implementation](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/SqliteOrbitalElementsStore.Retention.cs)

**Pass** `liveCsv` after the three valid publications, recorded parse and
candidate timings and size/count checks, a reconciled egress ledger with
zero conditional requests or retries, and the offline check. In the manifest,
`attempts` orders the combined egress ledger by durable start. Use the
recorded HTTP response time for a halt's `settledAt`. For an `Interrupted`
attempt halted without a recorded response, use the UTC timestamp when the
attempt was durably settled with the provider halted. Include
`operatorResumedAt` if the operator resumed. Attach `csv` only to measured
publications from the chosen installation.
`minimumAttemptGapSeconds` is the smallest adjacent start gap rounded down to
whole seconds. Keep supporting windows, change tables, load/size measurements,
request evidence and the offline result in `live-csv.json`.

## Phase 2 · Wider coverage and population audit

Use retained, terms-cleared inputs and a common UTC comparison cutoff. Record
each reference's dataset or derivation, revision, time coverage, access and
terms. A fresh comparative fetch needs separate operator authorization and a
provider-compliant request budget. Keep the installed scope on `active`.
[Source, terms and coverage evidence](../planning/orbital-data-decision-527.md#source-terms-and-coverage-evidence) ·
[Provider GP group listing](https://celestrak.org/NORAD/elements/)

| Comparison | Evidence to retain |
| --- | --- |
| `active` | Distinct-object denominator, record count, ISS and Starlink representation, and known population exclusions |
| `visualBright` and `starlink` | The provider's `visual` “100 (or so) Brightest” list and its Starlink group. Retain intersection and missing-from-active counts. The brightness listing is a population reference only. |
| `leo`, `meo`, `geo` and `heo` | LEO, MEO, GEO and highly elliptical orbit breakdowns of `active`. Cite the retained catalog's classification or the versioned derivation and its thresholds. Identify any overlap and unclassified objects. |
| `celestrakGeoGroup` (optional) | CelesTrak's Active Geosynchronous provider group (`GROUP=geo`). Record its coverage and missing-from-active count at the common cutoff. |
| `inactivePayloads`, `rocketBodies`, `debris` and `analyst` | Assess access, terms, identifiers, overlap and gaps, including named debris groups and the Analyst Satellites list where eligible. Track attached and unattached rocket bodies. Account for analyst number reuse and missing aliases before equating identities. |

For each cohort report unique objects, records, intersection and both set
differences against `active`, with denominators and the reference cutoff.
Use `null` counts plus a reason for inaccessible or indeterminate comparisons.
Record missing-object cases, stale epochs, coverage around decay and
maneuvers, and what corroborates each case. A disappearance from the list
alone leaves the cause unknown. Keep type/status unknown when the source
omits them. [Normalized identity and coverage](../contracts/orbital-elements-v1.md#identity-units-and-source-normalization) ·
[Active-group exclusions](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpNormalizer.cs)

Replay representative records at both signed exposure endpoints with
`OrbitalRecordSelector.Select`. Test equality and just outside the
**−24/+168 hour** GP envelope and the **48-hour absolute** staleness threshold.
Enforce known source validity and explicitly record unknown validity. Withhold
stale records by default. The opt-in `AllowStaleDiagnostics` applies inside the
envelope to diagnostics only. Expired, too-far-future, ineligible or missing
records get explicit reasons. Use one record for the whole interval. A no-match
is scoped to surveyed coverage. Preserve original-availability inputs for replay
and append later reassessments as separate evidence.
[Selection code](../../src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalRecordSelection.cs) ·
[Boundary and precedence cases](../../tests/HVO.SkyMonitor.Astronomy.Tests/OrbitalSelectionTests.cs)

Record measured angular/time residuals by age, orbit class and maneuver/decay
cohort only where independent reference or on-sky evidence exists. Keep physical
orbit, clock/shutter, calibration and sampling uncertainties explicit and retain
EOP, leap-table and model lineage. The software age envelope defines
eligibility. Physical age/maneuver error and satellite solar/shadow
qualification remain with #529. Unknown illumination and optical visibility
stay unknown. #530 owns held-out association, #1395 owns integrated cadence
and resources, and #1166 owns on-sky and target-hardware qualification,
including architecture/publish-mode claims such as Native AOT on the intended
target. [Qualification owners and evidence](../planning/orbital-data-decision-527.md#remaining-research-and-qualification)

**Pass** `populationAudit` when each required cohort has evidence or a
documented access or coverage gap, at least one external comparison has
measured counts, and there are zero GP boundary violations. The eligible
external cohorts are `visualBright`, `starlink`, `celestrakGeoGroup`,
`inactivePayloads`, `rocketBodies`, `debris` and `analyst`. Record the owner's
resolved **Additional population coverage** decision, with approved
scope/exclusions, actor, date and evidence reference. Put source tables,
set differences and replay results in `population-audit.json`. The decision
may decline broader adoption.

## Phase 3 · Supplemental source and policy approval gate

For Space-Track, qualify the exact datasets and access, including whether
current GP, historical GP or catalog metadata is eligible. Record data origin,
format/model, freshness, auth, outage behavior, rate limits, exact dated
terms and attribution. Use only each site's operator-owned account and
keep its credentials local. If separately enabled after approval, poll at
most once per hour at a randomized minute away from the top and bottom of the
hour (:00 and :30).
Shared HVO credentials are prohibited. As a conservative application of
the Space-Track User Agreement, keep direct downloads, normalized data,
derived outputs and backups at the account holder's site. **Redistribution
of those materials is prohibited.** Credit US Space Force / Space-Track
and identify the actual dataset. Direct GP shares upstream lineage with
the primary feed.
[Optional Space-Track policy and agreement references](../planning/orbital-data-decision-527.md#optional-space-track)

Qualify SupGP and any other candidate separately. Record exact upstream
terms, access and attribution, interval validity, multi-record handling,
and a deterministic overlap and fallback rule against primary GP. Current
selection requires approved source rank, then closest epoch to interval
midpoint, newest epoch on a tie, then ordinal record SHA-256. An unranked
source is ineligible. Test overlap, missing/stale primary data and an
out-of-validity candidate offline. Keep a supplemental source unranked
until the owner explicitly approves its precedence and dataset-specific
eligibility. The shipped client accepts only active GP CSV.
[Pure record selection](../contracts/orbital-elements-v1.md#pure-record-selection) ·
[Host refresh read model](../contracts/orbital-elements-v1.md#host-refresh-read-model)

**Pass** `supplementalPolicy` when the owner has explicitly approved dataset
disposition, terms, precedence and redistribution for Space-Track, SupGP
and any other evaluated candidate. Record `qualified` or an owner-approved
`declined` with actor, date and exact decision reference. Include `prohibited`
for Space-Track redistribution. Keep `clientEnabled` false in this campaign.
A later client enablement requires the documented owner approvals first and
separate implementation authorization. Keep the dated terms and decision matrix
in `supplemental-policy.md`. A separate terms approval also applies to any
release-bundled CelesTrak data.
[Supplemental integration ledger](../planning/orbital-data-decision-527.md#decision-ledger) ·
[CelesTrak bundle terms](../planning/orbital-data-decision-527.md#attribution-and-permitted-use)

## Phase 4 · Evidence integrity and decision record

Use a sealed private directory at the operator's site. Keep provider bodies,
normalized records, quarantines and backups in the approved local store.
Reference exact retained inputs by identity and hash. Keep credentials,
cookies, authorization headers, secret-bearing URLs and local infrastructure
identifiers out of the evidence. Share only approved aggregate findings.
[Durable retention and replay policy](../planning/orbital-data-decision-527.md#durable-acquisition-state-and-retention)

| Bundle member | Contents |
| --- | --- |
| `manifest.json` | Run, software commit, phase verdicts and summaries, and the SHA-256 inventory of every other file |
| `live-csv.json` | Phase 1 measurement and request ledger evidence |
| `population-audit.json` | Phase 2 references, comparisons and selection evidence |
| `supplemental-policy.md` | Phase 3 dated terms, precedence and redistribution decisions |
| `decision-record.md` | Ledger entries with evidence references, disposition, operator and owner sign-offs, and issue closure decision |

Keep members as flat, lowercase filenames. Each artifact entry carries
`path` and the exact file's lowercase hex `sha256`. The manifest itself
has no inventory entry. Use the schema from the trusted checkout. Record
the evidence hashes reviewed and the signers' identities, UTC dates and
approval references in the decision record before sealing it.

**Pass** `integrity` when the inventory validates, `artifactCount` matches,
and both operator and owner sign-offs are recorded. A passing phase requires
its named bundle member. Enter a non-blank `note` for a phase without `results`.
Use `fail` for a measured violation and `blocked` for missing evidence or approval.
Set the run verdict to `fail` if any phase fails, `blocked` if no phase fails
and at least one is blocked, and `pass` if all phases pass.
The [Draft 2020-12 schema](live-orbital-qualification-evidence.schema.json)
enforces the phase gates even in partial runs. The [synthetic example](examples/live-orbital-qualification-evidence.example.json)
illustrates a blocked manifest with an empty inventory. Keep #527 open
until the live evidence and signed decision are recorded.

### Validate the evidence bundle

Run on macOS or Linux with a trusted **Python 3.11+** environment and
**`jsonschema >= 4.0`**. The `-P` flag enables safe-path mode. The command
also clears `PYTHONPATH` and disables the user site directory. The stdlib
checker accepts RFC 3339 timestamps with a timezone and zero to nine
fractional digits. It uses ordinary Gregorian dates and rejects leap-second
spellings, consistent with the host's time convention. Use a stable,
owner-controlled bundle with writes stopped. Set `BUNDLE_ROOT` to the sealed
directory and run from the repository root, or set `EVIDENCE_SCHEMA` to a
trusted schema file. For the synthetic example, copy it as `manifest.json`
into an otherwise empty private directory and use that directory as the root.
Validator success confirms structure, timing arithmetic and byte integrity.
The operator and owner substantiate the measurements and approvals.

```bash
schema=${EVIDENCE_SCHEMA:-docs/orbital-elements/live-orbital-qualification-evidence.schema.json}
PYTHONPATH= PYTHONNOUSERSITE=1 python3 -P - "$schema" "${BUNDLE_ROOT:?Set BUNDLE_ROOT to the sealed bundle directory}" <<'PY'
import hashlib
import json
import math
import os
import re
import stat
import sys
from contextlib import contextmanager
from datetime import date
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker
from jsonschema.exceptions import SchemaError, ValidationError

NS = 1_000_000_000
STAMP = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]"
    r"([01][0-9]|2[0-3]):([0-5][0-9]):([0-5][0-9])"
    r"(?:\.([0-9]{1,9}))?"
    r"(?:[Zz]|([+-])([01][0-9]|2[0-3]):([0-5][0-9]))"
)
MEMBER = re.compile(r"[a-z0-9][a-z0-9._-]{0,126}")
PHASE_FILES = {
    "liveCsv": "live-csv.json",
    "populationAudit": "population-audit.json",
    "supplementalPolicy": "supplemental-policy.md",
    "integrity": "decision-record.md",
}


def reject_constant(token):
    raise ValueError(f"non-finite JSON token {token}")


def finite_float(token):
    value = float(token)
    if not math.isfinite(value):
        raise ValueError("non-finite JSON number")
    return value


def unique_members(pairs):
    result = {}
    for name, value in pairs:
        if name in result:
            raise ValueError(f"duplicate JSON member {name!r}")
        result[name] = value
    return result


def load_json(stream):
    return json.load(stream, parse_constant=reject_constant,
                     parse_float=finite_float, object_pairs_hook=unique_members)


def instant_ns(value):
    match = STAMP.fullmatch(value)
    if match is None:
        raise ValueError("invalid RFC 3339 timestamp")
    day, hour, minute, second, fraction, sign, offset_hour, offset_minute = match.groups()
    seconds = date.fromisoformat(day).toordinal() * 86400
    seconds += int(hour) * 3600 + int(minute) * 60 + int(second)
    if sign:
        offset = (int(offset_hour) * 60 + int(offset_minute)) * 60
        seconds += offset if sign == "-" else -offset
    return seconds * NS + int((fraction or "").ljust(9, "0"))


formats = FormatChecker()


@formats.checks("date-time", raises=ValueError)
def check_timestamp(value):
    if isinstance(value, str):
        instant_ns(value)
    return True


def check_clock():
    validator = Draft202012Validator({"type": "string", "format": "date-time"},
                                     format_checker=formats)
    valid = ("2024-02-29T00:00:00Z", "2026-01-01T00:00:00.123456789+00:30")
    invalid = ("2026-02-30T00:00:00Z", "2026-01-01T00:00:00.1234567890Z",
               "2026-01-01T00:00:00", "2026-01-01T00:00:00+24:00")
    if not all(map(validator.is_valid, valid)) or any(map(validator.is_valid, invalid)):
        raise ValueError("date-time format self-test failed")


@contextmanager
def open_member(root_fd, name, seen, mode, encoding=None):
    if MEMBER.fullmatch(name) is None:
        raise ValueError(f"non-canonical bundle member {name!r}")
    info = os.stat(name, dir_fd=root_fd, follow_symlinks=False)
    if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise ValueError(f"{name}: expected a regular file with one link")
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=root_fd)
    try:
        opened = os.fstat(fd)
        identity = (opened.st_dev, opened.st_ino)
        if (not stat.S_ISREG(opened.st_mode) or opened.st_nlink != 1
                or identity != (info.st_dev, info.st_ino) or identity in seen):
            raise ValueError(f"{name}: changed or aliased bundle member")
        seen.add(identity)
        with os.fdopen(fd, mode, encoding=encoding, closefd=False) as stream:
            yield stream
    finally:
        os.close(fd)


def check_attempts(results):
    shortest = None
    previous = None
    for attempt in results["attempts"]:
        started = instant_ns(attempt["startedAt"])
        settled = instant_ns(attempt["settledAt"])
        resume = attempt.get("operatorResumedAt")
        resumed = instant_ns(resume) if resume is not None else None
        if settled < started or (resumed is not None and resumed < settled):
            raise ValueError("attempt settlement or operator resume is out of order")
        if previous is not None:
            last_start, last_settled, last_resume, last_attempt = previous
            gap = started - last_start
            if gap < 7200 * NS or started < last_settled:
                raise ValueError("egress attempt gap below 7200 seconds or overlapping attempts")
            if last_attempt["providerHalted"] and (last_resume is None or last_resume > started):
                raise ValueError("attempt dispatched before operator resume")
            status = last_attempt["httpStatus"]
            if status is not None and 500 <= status <= 599 and started < last_settled + 900 * NS:
                raise ValueError("5xx backoff below 900 seconds")
            shortest = gap if shortest is None else min(shortest, gap)
        csv = attempt.get("csv")
        if csv is not None and csv["objectCount"] > csv["recordCount"]:
            raise ValueError("object count exceeds record count")
        previous = started, settled, resumed, attempt
    if shortest is None or shortest // NS != results["minimumAttemptGapSeconds"]:
        raise ValueError("minimumAttemptGapSeconds disagrees with the egress ledger")


def validate(schema_file, bundle_root):
    check_clock()
    with open(schema_file, encoding="utf-8") as stream:
        schema = load_json(stream)
    Draft202012Validator.check_schema(schema)
    validator = Draft202012Validator(schema, format_checker=formats)
    root_fd = os.open(Path(bundle_root), os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        seen = set()
        with open_member(root_fd, "manifest.json", seen, "r", encoding="utf-8") as stream:
            manifest = load_json(stream)
        validator.validate(manifest)
        artifacts = manifest["artifacts"]
        paths = {entry["path"] for entry in artifacts}
        if len(paths) != len(artifacts):
            raise ValueError("duplicate artifact path")
        inventory = set(os.listdir(root_fd))
        expected = paths | {"manifest.json"}
        if inventory != expected:
            raise ValueError(f"bundle inventory differs: missing={sorted(expected - inventory)!r}, "
                             f"unlisted={sorted(inventory - expected)!r}")
        phases = manifest["phases"]
        for phase, filename in PHASE_FILES.items():
            if phases[phase]["verdict"] == "pass" and filename not in paths:
                raise ValueError(f"{phase} requires {filename}")
        for entry in artifacts:
            name = entry["path"]
            with open_member(root_fd, name, seen, "rb") as stream:
                digest = hashlib.file_digest(stream, "sha256").hexdigest()
            if digest != entry["sha256"]:
                raise ValueError(f"{name}: SHA-256 mismatch")
        if phases["liveCsv"]["verdict"] == "pass":
            check_attempts(phases["liveCsv"]["results"])
        if phases["populationAudit"]["verdict"] == "pass":
            for audit in phases["populationAudit"]["results"]["coverage"].values():
                if audit["objects"] is not None and audit["missingFromActive"] > audit["objects"]:
                    raise ValueError("missing-from-active count exceeds cohort object count")
        artifact_count = phases["integrity"].get("results", {}).get("artifactCount")
        if artifact_count is not None and artifact_count != len(artifacts):
            raise ValueError("artifactCount disagrees with the inventory")
        return manifest
    finally:
        os.close(root_fd)


try:
    manifest = validate(*sys.argv[1:])
except (SchemaError, ValidationError) as error:
    location = "/".join(map(str, error.absolute_path))
    raise SystemExit(f"Evidence rejected at /{location}: {error.message}") from None
except (OSError, ValueError) as error:
    raise SystemExit(f"Evidence rejected: {error}") from None

print(f"Evidence verified ({manifest['executionMode']}, {manifest['verdict']})")
PY
```
