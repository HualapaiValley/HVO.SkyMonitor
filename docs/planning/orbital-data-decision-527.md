# Satellite orbital-element source and update policy (#527)

## Status and authority

This source, attribution and refresh policy applies to **standalone CameraAgent**.
CameraAgent runs configured refresh locally and reads its own validated snapshots.

Roy approved the bounded software checkpoint on 2026-10-19 (PR #1403). PR #1408
delivered its executable contracts. The 2026-10-20 triage (#527 comment
`6298543068`) retained source scale, wider coverage and qualification research.
On 2026-11-26 Roy approved the primary source, refresh and attribution policies,
along with the account and polling conditions for optional Space-Track use
(#527 comment `7185255149`).
PRs #2221 and #2226 recorded that approval and aligned the operations guidance.
On 2026-12-06 Roy approved wider population coverage, optional authenticated
acquisition and consecutive live CelesTrak observations for 0.10.0-beta.2.
[Closure decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-7466340691)
· [Acceptance evidence](../validation/orbital-source-closure-527.md)
[Shared orbital contract](../contracts/orbital-elements-v1.md)
· [Refresh runbook](../runbooks/orbital-elements-refresh.md)

## Decision ledger

Approval applies to the stated policy and scope. A proposed measurement or an
unresolved qualification has no approver or approval date.

| Decision | Disposition | Approver | Date | Policy or evidence boundary |
| --- | --- | --- | --- | --- |
| Primary source and format | Approved | Roy | 2026-11-26 | Public CelesTrak GP CSV with OMM field definitions. [Source evidence](#source-terms-and-coverage-evidence) |
| Initial population | Approved | Roy | 2026-10-19 | The shipped `GROUP=active` profile includes ISS and Starlink and gives partial global coverage. [Retained scale sample](#retained-scale-sample-one-acquisition-not-a-time-series) |
| GP/OMM normalization | Approved | Roy | 2026-10-19 | Preserve source bytes and canonical catalog identifiers. Apply Earth/TEME/UTC/SGP4 defaults under the GP profiles and retain JSON for exact replay. [Shared normalization contract](../contracts/orbital-elements-v1.md#identity-units-and-source-normalization) |
| CelesTrak refresh | Approved | Roy | 2026-11-26 | Reaffirms the October opt-in and last-known-good rules. Make at most one fetch per two-hour update window, stop and report non-200 responses, and wait at least 15 minutes after any HTTP `5xx` as well as observing the two-hour floor and operator resume. [Durable refresh policy](#durable-acquisition-state-and-retention) |
| GP attribution | Approved | Roy | 2026-11-26 | Credit US Space Force / Space-Track and CelesTrak in-app and in any approved bundled CelesTrak GP snapshot. [Attribution and permitted use](#attribution-and-permitted-use) |
| CelesTrak GP local use and redistribution | Approved | Roy | 2026-10-19 | Local calculation, cache and replay are permitted. Release bundles require a separate terms approval for the exact data. [Attribution and permitted use](#attribution-and-permitted-use) |
| Space-Track supplement | Approved | Roy | 2026-11-26 | Strictly optional per-site use under the operator's own account, at most one poll per hour at a randomized minute. Shared HVO logins are prohibited. [Optional Space-Track policy](#optional-space-track) |
| Production propagator and license | Approved | Roy | 2026-10-19 | Qualify the pinned two-file aholinch C# SGP4 core under the Unlicense, with HVO maintenance and #529 reference qualification. [Exact software notices](#propagator-and-exact-software-notices) |
| Numerical model | Approved | Roy | 2026-10-19 | WGS72 and AFSPC mode `a` for SGP4, WGS84 geodetic coordinates for the observer. [Observer and time assumptions](#time-selection-and-uncertainty-policy) |
| Time, EOP, and refraction | Approved | Roy | 2026-10-19 | Bind UTC epochs, UT1 Earth rotation and EOP inputs. Use unrefracted geometry and limit declared approximations to diagnostics. [Time policy](#time-selection-and-uncertainty-policy) |
| Validity window and error policy | Approved | Roy | 2026-10-19 | Apply signed epoch offsets of `-24/+168 h` at both endpoints and treat absolute offsets above `48 h` as stale. Physical orbit error remains unknown. [Selection and uncertainty policy](#time-selection-and-uncertainty-policy) |
| Identity, replay, and retention | Approved | Roy | 2026-10-19 | Preserve distinct object, record, payload, manifest and product identities. Pin original inputs for replay and append retrospective assessments. [Retention and replay policy](#durable-acquisition-state-and-retention) |
| Sampling / performance | Approved | Roy | 2026-10-19 | Bound exposure-track sampling to a one-second maximum step and 0.25-pixel maximum chord error, with explicit query budgets. #529 owns numerical evidence and #1395 owns integrated cadence. [Software and virtual evidence](#acceptance-portable-evidence-and-retained-research) |
| Topology | Approved | Roy | 2026-10-19 | Each standalone installation has one local refresh authority and reads its immutable snapshots. Installations sharing egress share a request budget. [Site and fleet fetch budget](#site-and-fleet-fetch-budget) |
| Additional population coverage | Approved | Roy | 2026-12-06 | The optional, operator-private on-orbit GP query includes active and inactive payloads, rocket bodies and debris with available records. Analyst identities and inaccessible data are excluded. [Coverage](#source-terms-and-coverage-evidence) |
| Live CSV change rate and volume | Measured | — | 2026-12-07 | Two consecutive HTTP 200 responses contained 2,558,977 and 2,531,874 wire bytes and the same 16,930 identifiers. Canonical record sets changed for 7,453 (44.0224%). [Live observation](../validation/orbital-source-closure-527.md#live-celestrak-observation) |
| Multi-update measurement | Approved | Roy | 2026-12-06 | Compare consecutive observations within one shared-egress budget. Publish aggregate measurements and hashes. [Measurement](../validation/orbital-source-closure-527.md#live-celestrak-observation) |
| Supplemental integration | Approved | Roy | 2026-12-06 | Optional per-operator Space-Track acquisition for local planning. SupGP retains separate decisions. [Source and access policy](#optional-space-track) |
| Live authenticated Space-Track verification | Verified | — | 2026-12-11 | One isolated poll after PR #2491 activated the private on-orbit GP snapshot with HTTP 200, 32,420 objects and partial coverage. The returned CSV omitted `OPS_STATUS_CODE`, so every published object has unknown operational status. [Live verification](../validation/orbital-source-closure-527.md#live-space-track-verification) |
| Current planning snapshot precedence | Implemented; separate approval unrecorded | — | — | CelesTrak remains primary. The private supplement can serve a current planning request only when it passes both freshness checks and a verified public snapshot is no newer by either measure. [Selection and fallback](#optional-space-track) |
| Physical and integrated qualification | Unresolved | — | — | Record age and maneuvers, solar/shadow, real images and target-machine cadence and resources retain their issue-specific evidence gates. [Qualification owners](#remaining-research-and-qualification) |

## Source, terms and coverage evidence

| Candidate | Access / model | Terms and operational evidence | Initial use |
| --- | --- | --- | --- |
| CelesTrak GP | Public HTTPS and CSV/OMM from US Space Force / Space-Track GP | The provider usage policy governs requests. HVO approval covers local use and credited research facts. [Shipped source and terms reference](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpSource.cs) | Primary, `GROUP=active` |
| CelesTrak SupGP | Public operator or mission inputs fitted into mean elements, which can contain multiple records and forward intervals | Provider request limits still apply. Data-origin terms, validity and source priority require separate decisions. | Deferred |
| Space-Track | Account access to current GP, historical GP and catalog metadata, subject to dataset permissions | Individual credentials and local use only. [Optional Space-Track policy](#optional-space-track) | Optional, private current on-orbit GP |
| NASA ISS trajectory | Public ISS Orbit Ephemeris Message | NASA publishes the trajectory for public use. Its schema, validity and use are specific to ISS. | Research comparison |

Provider references reviewed on 2026-12-01 include CelesTrak Usage Policy
(`celestrak.org/usage-policy.php`), GP Data Formats
(`celestrak.org/NORAD/documentation/gp-data-formats.php`), the public GP group
listing (`celestrak.org/NORAD/elements/`) and SupGP Query documentation
(`celestrak.org/NORAD/documentation/sup-gp-queries.php`). NASA lists the ISS
trajectory at `nasa.gov/spot-the-station/#TRAJECTORY`.

CelesTrak GP supports one-to-nine-digit catalog identifiers. CSV uses OMM fields
and preserves identifiers beyond the five-digit TLE limit. PR #2139 added the CSV
profile and pinned replay, and PR #2151 switched #528 live acquisition to CSV.
Retained GP JSON still uses its original bytes, provenance and profile for exact
replay. `CLASSIFICATION_TYPE=U` describes security classification.
[Shared normalization contract](../contracts/orbital-elements-v1.md#identity-units-and-source-normalization)
· [CSV and legacy JSON refresh integration evidence](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalCsvRefreshIntegrationTests.cs)

The public profile fetches `active`. It includes ISS and Starlink and can
include attached rocket bodies. CelesTrak publishes independent analyst and
named debris subsets. The published GP group index offers no single bulk
group for all wanted populations. CameraAgent uses one public GP request
within the shared-egress budget, with broad coverage supplied separately by
the optional Space-Track GP query. That query covers the returned payloads,
rocket bodies and debris with propagable on-orbit elements newer than ten
days, subject to the account's dataset access. It has no operational-status
filter. A record whose status is absent participates with unknown status.
The optional profile excludes analyst numbers 80,000–89,999 because
Space-Track can reuse those numbers. Both profiles have incomplete global
coverage, including restricted and missing records. No match means
unidentified within the retained coverage.
[Coverage, identity and source binding](../contracts/orbital-elements-v1.md#identity-units-and-source-normalization)

CelesTrak SupGP and operator ephemerides remain outside the v1 fetch and
selection profile. Review the upstream source and redistribution terms for
each proposed feed and qualify interval validity, multiple records per object
and precedence against GP before any adoption. The active GP age rule covers
only its approved model and source. [Pure record selection](../contracts/orbital-elements-v1.md#pure-record-selection)

### Attribution and permitted use

Use the credit **US Space Force / Space-Track public GP data via CelesTrak**
for CelesTrak GP. Show it with in-app source provenance and carry it in the
manifest and accompanying notice for any separately approved bundled snapshot.
Software & Catalog, Observatory & location and Current Sky satellite diagnostics
display that credit. Older CelesTrak snapshots can display expanded credit while
preserving their original bytes and manifest hashes.
[In-app source provenance](../runbooks/capture-satellites.md#opt-in-graph)
· [Shipped lineage and legacy display mapping](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpSource.cs)

Bind the sanitized source URL, provider, dataset and coverage, source format,
retrieval UTC, provider generation time and HTTP validators when supplied, raw and
normalized hashes, parser and normalizer versions, attribution and terms
references. Retain record epochs and source validity with the selected record.
Keep any credentials, authentication headers, cookies and secret-bearing query
values out of manifests, logs, hashes and capture artifacts. The
[snapshot contract](../contracts/orbital-elements-v1.md#snapshot-and-validated-reader)
defines the manifest fields.

Approved CelesTrak use covers local calculation, caching and retained evidence.
Keep feed payloads, derived snapshots, quarantine and store backups in
owner-controlled local storage. PR #2139's ISS CSV conformance fixture for the
test project carries the required credit in its source descriptor and
accompanying README.
The reference pack also credits its six retained research records.
[ISS fixture manifest](../../tests/fixtures/orbital/csv-omm-v1/manifest.json)
· [ISS fixture notice](../../tests/fixtures/orbital/csv-omm-v1/README.md)
· [Reference pack attribution](../validation/orbital-reference-v1/README.md#inputs-and-attribution)

A production release bundle needs a separate, documented terms decision for
the exact data and the same credit in its own manifest and notice. The current
product obtains snapshots through its local refresh job. [Operator release-bundle guidance](../../src/HVO.SkyMonitor.CameraAgent/Components/Operations/OrbitalSnapshotPanel.razor)

### Optional Space-Track

Use only the site operator's own Space-Track account and protect its credentials
locally. Shared HVO logins are prohibited. Poll at most once per hour, choosing a
randomized minute away from the top and bottom of the hour. Space-Track's User
Agreement requires individual credentials and prior express approval to transfer
data or analysis. Its Data Requests guidance describes a standing approval for
specified basic SSA data conditioned on citation. As a conservative application
of the Space-Track User Agreement, HVO keeps direct downloads, normalized data,
derived outputs and backups at the account holder's site and prohibits their
redistribution.

Space-Track references reviewed on 2026-12-01 include API Use Guidelines
(`www.space-track.org/documentation#/api`), User Agreement
(`www.space-track.org/documentation#/user_agree`) and Data Requests
(`www.space-track.org/documentation#/odr`).

Direct Space-Track GP shares upstream lineage with CelesTrak GP. Record
`US Space Force / Space-Track` and the actual Space-Track dataset for direct data.
Use the documented GP class with `decay_date/null-val/epoch/%3Enow-10` and
CSV format. One opted-in site process makes at most one login POST and
one bulk GP GET per poll, with its own durable halt and recovery.
The next admission is at least an hour after the last attempt settled.
The seeded UTC minute falls in `:05`–`:24` or `:35`–`:54`. A slot permits
at most one execution attempt, including a failed admission.

The current planning reader may use a verified private snapshot whose
retrieval is within `StaleAfterHours` (12 hours by default) and whose newest
element epoch is at most 48 hours old. If a verified public snapshot exists,
the private one must also be at least as recent in both retrieval time and
newest element epoch. Otherwise planning uses CelesTrak. A halted catalog can
serve its last verified snapshot within these limits. Explicit historical
lookups still use the requested manifest identity. Individual records retain
the same epoch and validity checks. Keep private raw files, records and
derived results within the account holder's site. Public refresh, capture,
replay and standard backups retain the CelesTrak store. The live Space-Track
poll verified account access, CSV normalization and private activation.
[Installed provider and credential boundary](../runbooks/orbital-elements-refresh.md#optional-space-track-credentials-and-private-storage)
· [Observed coverage and publication evidence](../validation/orbital-source-closure-527.md#live-space-track-verification)

### Retained scale sample (one acquisition, not a time series)

The retained active JSON was fetched once on 2026-10-19 at
17:28:18.864260 UTC, HTTP 200. SHA256:
`dfee7c9e5d9d58e1889200a4610f278d3e9809a8a3fa0a5e392040d52c96b62a`.
It contains 16,754 records, 11,151 Starlink-named objects, 826 six-digit IDs
and 7,057,239 bytes. Its epochs include two future records, up to about
22.52 hours ahead, and 25 older than seven days. The initial normalization
must preserve those facts rather than resetting age on retrieval.

Local deterministic gzip of those bytes is 1,015,570 bytes. At twelve full
acquisitions/day that is 84,686,868 raw bytes or a **local compression estimate**
of 12,186,840 bytes/day, excluding HTTP overhead. Ten independently eligible
installations would multiply the raw estimate to 846,868,680 bytes/day. These
are historical JSON estimates from one sample. The consecutive CelesTrak
windows measured CSV wire volumes and changed-record rates. Both used
identity coding, so live compression ratios remain unmeasured.
[CSV change, volume and storage](#csv-change-volume-and-storage)

### CSV change, volume and storage

Every eligible CSV poll requests the entire active-group body, so a one-row
change still costs a full fetch. The store reuses raw and normalized files by
their respective hashes.
Identical normalized content records an `unchanged-payload` success with a new
acquisition manifest and leaves the last changed-payload activation time and
element epochs intact. An individual record keeps its identity when only other
records change. [Fetch client](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpClient.cs)
· [Activation and deduplication](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/SqliteOrbitalElementsStore.Publication.cs)
· [Record identity](../contracts/orbital-elements-v1.md#identity-units-and-source-normalization)

| Evidence | Change or volume it establishes |
| --- | --- |
| Retained October active-group acquisition | The pinned reference pack carries six selected records from the original 16,754-record JSON body. [Acquisition provenance](../validation/orbital-reference-v1/manifest.json) |
| Frozen ISS CSV/OMM fixture, PR #2139 | One historical record transcribed offline, 377 raw CSV bytes, 1,295 normalized bytes and a 1,589-byte manifest. Its timestamp identifies the original JSON retrieval. [CSV fixture and hashes](../../tests/fixtures/orbital/csv-omm-v1/manifest.json) |
| Full-size synthetic CSV refresh sequence, #528 | Three in-process fetches two hours apart exercise first publication, identical content (0 of 16,754 rows changed), then a one-row change (about 0.006%) and retention. [Synthetic generator](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalPerformanceWorkload.cs) · [Refresh workload](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalElementsRefreshPerformanceTests.cs) |
| CelesTrak live consecutive windows, 2026-12-06–07 | HTTP 200 in both windows, 7,205.191 seconds from first completion to next request. Wire bodies were 2,558,977 and 2,531,874 bytes. Of 16,930 objects, 7,453 changed their canonical record sets. Additions and removals were both zero. [Observation record](../validation/orbital-source-closure-527.md#live-celestrak-observation) |

CelesTrak's published guidance estimates GP JSON at about three times the CSV
size. Applying that ratio to the October sample gives about 2.35 MB of decoded
CSV per fetch, or 9.41 MB/day at four polls and 28.23 MB/day at twelve polls,
using decimal MB. The observed mean CSV size corresponds to 10.18 MB/day
at four polls and 30.55 MB/day at twelve. Those rates use the measured
identity-coded wire bodies and exclude protocol overhead. The larger
observed body corresponds to 30.71 MB/day at twelve polls.

The CSV client allows at most 30 seconds, 32 MiB of accepted wire body and
32 MiB decoded. It asks for gzip and accepts a single checked gzip member or
identity. The shared contract caps each snapshot at 100,000 records, 128 MiB
of normalized payload and 1 MiB of manifest. With one source, a distinct
snapshot's raw, normalized and manifest bytes total at most 161 MiB.
[Provider response limits](../runbooks/orbital-elements-refresh.md#provider-policy)
· [Snapshot ceilings](../contracts/orbital-elements-v1.md#snapshot-and-validated-reader)

By default the host keeps the newest 12 snapshots and all snapshots published
in the past 48 hours, plus protected active, previous-active, loading and
referenced snapshots. That is about 12 ordinary manifests at a six-hour interval
or 24 at a two-hour interval with steady successful refresh. The default
quarantine keeps up to four raw bodies of at most 32 MiB each. Disk budgeting
also includes protected snapshots, the database and pending cleanup. Retention
can reuse shared files and does not impose an aggregate storage cap.
At the mean observed public size, 24 distinct raw bodies would occupy
61.09 MB, and their combined raw, normalized and manifest files would
occupy 585.29 MB before protected state. A continuously successful
private hourly refresh can retain about 48 ordinary manifests over 48 hours.
At the per-snapshot ceiling this is 7,728 MiB before protected snapshots,
the database and pending cleanup. Private failures retain no quarantined body.
[Storage, retention and quarantine](../runbooks/orbital-elements-refresh.md#storage-layout-retention-and-quarantine)
· [Retention implementation](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/SqliteOrbitalElementsStore.Retention.cs)

### Site and fleet fetch budget

Refresh starts disabled. A site that enables it creates one local automation.
The setup suggests six hours (`21600` seconds) and accepts 2–24 hours.
The schedule uses a stable per-installation phase offset of less than 30 minutes.
The two-hour attempt floor also applies to manual refresh. Consumers use
locally retained snapshots for capture, planning and replay.
[Reserved definition and initial schedule](../runbooks/orbital-elements-refresh.md#create-the-reserved-definition)

Installations behind the same NAT or outbound proxy share one two-hour egress
budget for the active group. Coordinate scheduled and manual requests together.
Keep surplus refreshes disabled if their combined schedule cannot respect the
budget. The local phase offset helps stagger independent installations. On a
shared egress, coordinate stop, investigation and resume across installations,
including address refusals such as HTTP `403` or `429` and the `5xx` backoff.
The store enforces policy locally. Each operator is responsible for coordinated
egress policy. [Shared-egress policy](../runbooks/orbital-elements-refresh.md#provider-policy)

A single independently eligible six-hour schedule makes up to four scheduled
attempts per 24 hours. The two-hour limit allows up to twelve on one egress,
including manual attempts. At the default wire-body ceiling, those budgets
are 128 MiB/day and 384 MiB/day of
accepted response bodies, excluding protocol overhead. For a fleet of `E`
independently eligible egresses, the aggregate ceiling is `12 × E` attempts per
day and `384 × E` MiB/day of accepted bodies. Each standalone installation owns
its local data and retained snapshots. [Standalone refresh and data use](../runbooks/orbital-elements-refresh.md#provider-policy)

Each Space-Track account has one independent polling authority, with at
most 24 GP response bodies or 768 MiB of accepted bodies per 24 hours at
the wire limit. Share this budget across all clients using that account,
including software outside CameraAgent. Its GP data and retained files
stay within the account holder's site. [Private poll and storage policy](#optional-space-track)

## Propagator and exact software notices

| Candidate / exact pin | License / behavior | Decision |
| --- | --- | --- |
| SGP.NET 1.6.0, `parzivail/SGP.NET` at `dd7e08f03f846b7a885a55fe01abba3fff046221` | MIT (`LICENSE` at that revision). Supports net10.0 and OMM. Propagation fixes WGS84 and lacks public gravity/mode controls. | Requires a qualified source change to use WGS72 propagation. |
| `aholinch/sgp4` at `552cb1489a52c3023ae70cb6c7e239e84c5950fe` | Unlicense. C# has explicit WGS72 and mode controls. The reviewed C# last changed in 2021 and the maintainer declines contributions. [Retained license](../validation/orbital-reference-v1/AHOLINCH-LICENSE.txt) | Roy approved on 2026-10-19 (PR #1403), with HVO maintenance and upgrade review. |
| `CelesTrak/fundamentals-of-astrodynamics` at `49df0479c950917c0a2c5ac31f2db6477bba57f6` | `NOTICE` at that revision preserves unrestricted terms for `software/cpp/SGP4/`. The C# and surrounding code are AGPL. | Independent C++ oracle from the unrestricted directory, with an HVO-written harness. |

#529 adopted `SGP4.cs` and `ElsetRec.cs`. The
[retained SGP4 source notice](../validation/orbital-prediction-v1/SGP4-SOURCE-NOTICE.md)
documents the upstream license and adaptations.
The source baseline is 2,251 lines and 74,661 bytes.
Each calculation uses its own mutable element record. Upgrades require
license and algorithm diffs, reference vectors and measured regressions.

Content pins:

```text
SGP4.cs      fd66e164f17ee23a424e517e131a59dad6f3217dc178ce06165d3b597ab4d419
ElsetRec.cs  ed45d790765fdd131a41e952efa12b38f83bb66cfec69d4b3719e16912c8b1de
LICENSE      88d9b4eb60579c191ec391ca04c16130572d7eedc4a86daa58bf28c6e14c9bcd
AIAA archive 3642043b706c76be87cf012db3f22e04da6b80498d00f515e51879e0ffadc115
SGP4-VER.TLE d246d1d9d768ace445a38a965713fa9ba52d80fd8a41a0502ff83d7acffe2881
```

The official verification FAQ (`celestrak.org/publications/AIAA/2006-6753/faq.php`)
recommends AFSPC mode and WGS72. The retained Python comparison found that mode
`i` can differ from the published `a` cases by about 0.964 km (case 23599).
Preserve the POC's `i` identity and the published-vector tolerances for mode
`a`. A future `i` engine needs its own independent oracle. The comparison
establishes numerical agreement for the tested model. [Pinned reference pack](../validation/orbital-reference-v1/README.md)

## Time, selection and uncertainty policy

- Propagate the source epoch in UTC with the selected SGP4 model; use UT1 for
  Earth rotation and record the TEME/GMST82/polar-motion model. TEME is not
  J2000/ICRS. Stellar midpoint conversion is not a satellite sample transform.
- The observer uses WGS84 geodetic latitude, east-positive longitude and
  ellipsoidal height. Existing rig/location fields remain authoritative;
  label an assumed height datum rather than presenting it as surveyed.
- Bind EOP source/hash, sample coverage and final/predicted/approximated status,
  DUT1 and polar motion. A missing EOP input may use an explicitly requested
  zero-DUT1/zero-polar approximation for configured-rig diagnostics only,
  with a degraded reason. Do not silently extrapolate or provide a measured
  precision bound. Shadow/solar conversion similarly binds its model/input
  identity and may return unknown until qualified.
- Freeze clock facts and actual/reported/estimated/unknown exposure/readout
  timing. Command or status timestamps are not automatically sensor timing.
  Bind the resolved leap table and withhold leap-crossing intervals under
  the current `DateTimeOffset` time convention. Use unrefracted geometry.
- Preserve the CelesTrak numeric `MEAN_MOTION_DOT` / `DDOT` values and their
  GP/TLE-field convention. The SGP4 adapter performs unit conversion only
  (rev/day to rad/min and the corresponding powers for these fields).
  The `brandon-rhodes/python-sgp4` OMM initializer (`sgp4/omm.py` at
  `6e7428df7acc48e8176828289a8c14486a114759`) uses the same conversion.
  Do not apply an extra factor of two or six, relabel the stored coefficients
  as independently measured physical acceleration, or infer track motion from
  them. Motion comes from propagated states.
- For initial GP-only selection, require the approved source/model, requested
  interval within any source validity, and signed epoch offsets at **both**
  endpoints between -24 and +168 hours. Offsets whose absolute value exceeds
  48 hours are stale; >168 hours is expired. Missing source validity stays
  unknown, separately from policy eligibility. This is an operational envelope,
  not a calibrated covariance or a promise that a fresh maneuvering object is
  accurate. Stale data is permitted only for explicitly qualified diagnostics;
  no high-confidence association is inferred from age alone.
- Select one eligible record for the whole continuous interval by approved
  source rank, closest epoch to interval midpoint, newest epoch on equal
  distance, then ordinal record hash. Unknown source precedence is ineligible.
  Record the policy/hash, offsets, tie-break and exclusions. Do not switch
  records mid-track or apply this GP rule to unqualified SupGP records.
- Sampling/chord tolerance, physical orbit uncertainty, clock error, calibration
  covariance, sensor clipping and detection error stay separate. Unknown
  components are nullable/reason-coded, never zero. A single integrated streak
  does not necessarily reveal direction or angular speed. Multiple candidates,
  partial populations and no matches remain explicit.

## Durable acquisition state and retention

Standalone CameraAgent uses one durable, single-flight local refresh task for
scheduled and manual requests. The refresh store commits the attempt before
dispatch. EOP data has a separate refresh policy.
[Durable attempt admission](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/SqliteOrbitalElementsStore.cs)
· [EOP refresh policy](../astronomy/bundled-time-data-v1.md#managed-refresh)

| State or observation | Refresh and offline policy |
| --- | --- |
| Disabled or waiting | Refresh defaults to disabled. Enable it explicitly. Allow at most one fetch per two-hour provider update window. Persist the attempt and a floor of two hours from its start before dispatch. Failed attempts count. Manual requests and restarts honor the same floor. |
| HTTP 200 | Within the [request bounds](../runbooks/orbital-elements-refresh.md#provider-policy), validate and normalize the response. Only a fully validated, durable candidate can atomically become active. |
| Non-200, invalid HTTP status or unknown dispatched outcome | Stop and report the provider-wide halt. Investigate and record an operator resume first. For any HTTP `5xx`, the earliest next request is the later of the two-hour attempt floor and **15 minutes after the recorded response**. Manual refresh and restart honor the same halt and floor. The canonical HTTPS request omits redirects, conditional requests and automatic HTTP retries. |
| Recorded transport failure or timeout | Stop the attempt, preserve last-known-good and wait for the next eligible occurrence. |
| Invalid candidate, cancellation or publication failure | Keep last-known-good active and preserve the attempt floor. Record quarantine, interruption or storage failure as appropriate. A possibly dispatched request without a durable outcome halts on cancellation or restart. Reconcile interrupted staging on restart. [Recovery rules](../runbooks/orbital-elements-refresh.md#crash-recovery) |
| Offline, halted or refresh disabled | Read the last-known-good snapshot locally if it still verifies. Report unavailable if it is missing or unreadable. Keep coverage, freshness and acquisition state visible. |

Track last successful retrieval, local activation and the record epoch as
separate facts. The default refresh-overdue threshold is 12 hours since the
last recorded valid provider retrieval. The snapshot is stale in health status
when its newest element epoch is absent or more than 48 hours old. Predictions
evaluate signed epoch offsets at both endpoints under the
[selection policy](#time-selection-and-uncertainty-policy).
An unchanged download leaves element age intact. Stale records are withheld by
default, with an explicit diagnostics-only opt-in within the allowed age window.
Expired, stale or missing elements withhold an association assertion and retain
the reason. A partial population limits any no-match result to that coverage.
The [refresh runbook](../runbooks/orbital-elements-refresh.md#health-and-metrics)
describes health and status reporting.

Pin the exact materialized snapshot for each calculation. Protect active and
referenced snapshots, including their original bytes, normalized payload,
manifest, selected record and supporting model inputs. Retention checks active
readers and durable references before deletion. Original-availability replay
uses the exact retained inputs available at the original cutoff and reports
missing evidence explicitly. Retrospective use of later historical data or
improved astrometry appends a new assessment with its time and provenance.

## Acceptance, portable evidence and retained research

The portable reference pack pins six source records and 641 numerical rows
across 32 oracle cases. PR #1408 supplies schema and selection conformance
fixtures. The exploratory 640-square, 20-second virtual images in #527 comment
`6273613505` retain their own mode-`i` provenance.
[Reference fixture manifest](../validation/orbital-reference-v1/manifest.json)
· [Executable contract fixtures](../../tests/fixtures/orbital/contract-v1/README.md)

| Merged evidence | Supported claim |
| --- | --- |
| PR #1414, #529 propagation and projection | The frozen mode-`a`/WGS72 suite covers near-Earth, deep-space and resonance cases. Its 640 finite states meet the 1e-6 km position and 1e-8 km/s velocity gates, with one expected error. Independent references cover EOP, the observer transform, exposure sampling and bounded pass events. The one-second/0.25-pixel limits and partial/budget results describe software geometry. [SGP4 results](../validation/orbital-prediction-v1/sgp4-qualification.md#pinned-oracle-and-measured-result) · [Numerical scope](../validation/orbital-prediction-v1/README.md#preimplementation-numerical-gates) · [Pass-event evidence](../validation/orbital-prediction-v1/pass-search.md#component-evidence) |
| PR #1951, #1927 named passes, and PR #2246, #1839 exposure binding | Ordinary VirtualSky captures exercise a predicted pass with zero synthetic transmission, selection against the actual shutter interval, and missing or contradictory timing. The shipped-step regression verifies exact descriptor shutter bounds in time resolution, retained input and the resulting track, including a midpoint sample. [Named-pass evidence](../validation/virtualsky-named-pass-1927.md#reproduce-the-short-sequence) · [Capture-step binding regression](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/CaptureSatelliteBindingTests.cs) |
| PRs #2139 and #2151, retained CSV capture and live refresh | Capture and replay bind exact CSV/OMM snapshot, record and source identities. The archived fixture can be replayed after restart and rig/site replacement. Exact legacy GP JSON reads survive the live CSV transition. [CSV fixture replay](../../tests/fixtures/orbital/csv-omm-v1/README.md) · [CSV refresh integration](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Orbital/OrbitalCsvRefreshIntegrationTests.cs) |
| PR #2218, #530 causal association | A local measured candidate can receive append-only reasoned association evidence against the exact retained prediction. Frozen controls cover wrong-time crossings, confusers and incomplete inputs. [Frozen criteria](../contracts/causal-satellite-association-v1.md#frozen-qualification-criteria) |
| PRs #2260, #2261 and #2262, #1395 cadence slices | The deterministic harness fixes per-exposure and centered deadlines. The Linux x64 installed stock Silo W1 and W2 satellite arms each missed all five scored deadlines. The bounded Linux x64 W1 local contention arm recorded 0/7 misses, and its W0 overload arm recorded 7/7 with detector recovery. [Harness](../validation/satellite-cadence-1395.md#timing-and-evidence) · [Installed Silo](../validation/satellite-cadence-1395-installed.md#observed-linux-x64-docker-run) · [Contention and overload](../validation/satellite-cadence-1395-contention.md#measured-x64-results) |

### Remaining research and qualification

- **SupGP adoption.** Resolve source terms, validity and precedence before
  adopting any supplemental GP feeds. [Source scope](#source-terms-and-coverage-evidence)
- **#529 physical uncertainty and illumination.** The signed epoch envelope
  governs eligibility. Angular and timing error versus record age, population
  and maneuvers remain unqualified. The current producer emits
  `OrbitalIllumination.Unknown` and leaves physical orbit error unknown. The
  planner's Sun altitude and day/twilight context describe the observer's sky.
  A satellite shadow result requires a qualified ephemeris and Earth-shadow
  model with its own provenance. Optical brightness and visibility remain
  unknown from GP elements. [Prediction engine](../../src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalPredictionEngine.cs)
  · [Solar context evidence](../validation/satellite-planning-solar-context.md)
- **#530 association and #1166 on-sky qualification.** Keep sampling, physical
  orbit error, shutter/clock, calibration and extraction uncertainty distinct.
  #530 owns held-out match, miss and confuser measurement and withholding on
  insufficient evidence. #1166 owns calibrated physical camera/lens and
  on-sky sensitivity evidence. Preserve the measured originals and append
  reasoned assessments. [Association criteria](../contracts/causal-satellite-association-v1.md#frozen-qualification-criteria)
- **#1395 cadence and #1166 target hardware.** #1395 owns the declared
  full-resolution workload from frame availability through durable local
  publication before the next completed image at five-second arrivals. Score
  centered N+2 refinement on its separate deadline. Qualification includes
  actual arrival time, deadline misses, CPU, allocations, working set, I/O,
  queue depth/age, backlog and recovery with refresh and storage contention.
  Linux x64 component results establish only the measured configurations.
  Hardware and native runtime claims require on-target evidence under #1166
  (including #1171 for Pi ARM64). The managed SGP4 core and ReadyToRun
  publish trial cover their own configurations. Native AOT support and
  resource limits require evidence from the intended target and publish mode.
  [Cadence qualification boundary](../validation/satellite-cadence-1395-contention.md#scope-boundary)
  · [Component resource evidence](../validation/orbital-prediction-v1/component-resources.md)
  · [ReadyToRun trial](../runbooks/releases.md#cameraagent-readytorun-trial)

The [per-criterion audit](../validation/orbital-source-closure-527.md#acceptance-and-test-audit)
records the consecutive CelesTrak observations, wider population coverage and
live authenticated Space-Track verification for #527 and the source-verification
checkpoint tracked in [#1391](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391).
