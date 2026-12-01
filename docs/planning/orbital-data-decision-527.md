# Satellite orbital-element source and update policy (#527)

## Status and authority

This source, attribution and refresh policy applies to **standalone CameraAgent**.
CameraAgent runs configured refresh locally and reads its own validated snapshots.

In [PR #1403](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1403), Roy
accepted the 2026-10-19 software checkpoint under the bounded roadmap activation.

The [shared orbital contract](../contracts/orbital-elements-v1.md)
records the #1402 schema and selection rules, the [refresh runbook](../runbooks/orbital-elements-refresh.md)
documents #528 operation, and the [prediction evidence](../validation/orbital-prediction-v1/README.md)
and [association contract](../contracts/causal-satellite-association-v1.md)
record the bounded #529 and #530 deliveries.

## Decision ledger

The [2026-11-26 operator decision on #527](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-7185255149)
records the November approvals.

| Decision | Disposition | Approver | Date | Policy or evidence boundary |
| --- | --- | --- | --- | --- |
| Primary source and format | Approved | Roy | 2026-11-26 | The [source and coverage evidence](#source-terms-and-coverage-evidence) describes public CelesTrak GP in CSV with OMM field definitions. |
| Initial population | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | The shipped `GROUP=active` profile includes ISS and Starlink and provides partial coverage. The [retained scale sample](#retained-scale-sample-one-acquisition-not-a-time-series) documents the original acquisition. |
| GP/OMM normalization | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | Preserve source bytes, use canonical catalog identifiers and apply Earth/TEME/UTC/SGP4 defaults under the approved GP profile. As the [normalization evidence](#source-terms-and-coverage-evidence) explains, retained GP JSON remains readable for exact replay. |
| CelesTrak refresh | Approved | Roy | 2026-11-26 | The 2026-10-19 checkpoint (PR #1403) established explicit opt-in, the two-hour minimum, durable halt and recovery, and last-known-good reads. The November approval confirms at most one fetch per two-hour update window, stopping and reporting non-200 responses, and waiting at least 15 minutes after HTTP `5xx` in addition to observing the two-hour floor and operator resume. The [durable refresh policy](#durable-acquisition-state-and-retention) details the operating rules. |
| GP attribution | Approved | Roy | 2026-11-26 | Under the [attribution and permitted use policy](#attribution-and-permitted-use), credit `US Space Force / Space-Track` and `CelesTrak` in-app and in any approved bundled CelesTrak GP snapshot. |
| CelesTrak GP local use and redistribution | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | Use immutable local snapshots for calculation and replay. The [attribution and permitted use policy](#attribution-and-permitted-use) requires a separate terms decision for CelesTrak GP release bundles. |
| Space-Track supplement | Approved, optional | Roy | 2026-11-26 | The [optional Space-Track policy](#optional-space-track) allows only the site operator's own account, with at most one poll per hour at a randomized minute. Shared HVO logins are prohibited. |
| Production propagator and license | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | Qualify the two-file aholinch C# SGP4 core pinned in the [propagator and software notices](#propagator-and-exact-software-notices) under the Unlicense, with HVO maintenance and #529 reference qualification. |
| Numerical model | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | The [propagator model](#propagator-and-exact-software-notices) uses WGS72 and AFSPC mode `a` for SGP4. The [observer assumptions](#time-selection-and-uncertainty-policy) use WGS84 geodetic coordinates. |
| Time, EOP, and refraction | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | The [time policy](#time-selection-and-uncertainty-policy) uses UTC epochs and UT1 for Earth rotation, binds EOP inputs, and limits declared approximations to diagnostics. The initial convention is unrefracted geometry. |
| Validity window and error policy | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | The [selection and uncertainty policy](#time-selection-and-uncertainty-policy) applies signed epoch offsets of `-24/+168 h` at both requested endpoints and treats absolute offsets above `48 h` as stale. Physical orbital error remains unknown pending qualification. |
| Identity, replay, and retention | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | Keep catalog-object, element-record, normalized-payload, acquisition-manifest and product identities distinct. The [retention and replay policy](#durable-acquisition-state-and-retention) keeps active and referenced snapshots and supporting inputs. Replay pins the original inputs, and retrospective reassessment appends new evidence. |
| Sampling / performance | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | Use explicit query budgets and bound exposure-track sampling to a one-second maximum step and 0.25-pixel maximum chord error. The [acceptance criteria](#acceptance-portable-evidence-and-retained-research) call for #529 numerical qualification and #1395 integrated cadence evidence. |
| Topology | Approved (2026-10-19 checkpoint, PR #1403) | Roy | 2026-10-19 | In the current [standalone CameraAgent scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527), each installation owns one [local refresh authority](#durable-acquisition-state-and-retention) and consumers read its immutable local snapshots. |
| Additional population and acquisition evidence | Unresolved | — | — | Inactive payload, rocket body, debris and analyst coverage, terms and access, plus measured multi-update change and volume. |
| Supplemental integration | Deferred | — | — | A Space-Track client requires qualified dataset selection and explicit approval of terms, precedence and redistribution before enablement. As a conservative application of the [Space-Track User Agreement](https://www.space-track.org/documentation#/user_agree), keep direct downloads, normalized data, derived outputs and backups at the account holder's site and prohibit redistribution. SupGP and operator ephemerides require separate source, terms and validity decisions. |
| Physical and integrated qualification | Unresolved | — | — | The [remaining research](#remaining-research-and-qualification) covers element age and maneuvers, solar/shadow modelling, calibrated real images and declared target hardware, architecture and cadence. |

## Source, terms and coverage evidence

| Candidate | Access / model | Terms and operational evidence | Initial use |
| --- | --- | --- | --- |
| [CelesTrak GP](https://celestrak.org/NORAD/documentation/gp-data-formats.php) | Public HTTPS and CSV/OMM derived from US Space Force / Space-Track GP | [Usage policy](https://celestrak.org/usage-policy.php) governs requests. Local use and credited research facts are approved. | Primary local GP input |
| [CelesTrak SupGP](https://celestrak.org/NORAD/documentation/sup-gp-queries.php) | Supplemental operator or mission ephemerides fitted into mean elements, potentially with multiple records and forward intervals | Source-specific terms, validity and precedence need separate review. | Deferred |
| [Space-Track](https://www.space-track.org/documentation#/api) | Authenticated current and historical GP and catalog metadata | The [User Agreement](https://www.space-track.org/documentation#/user_agree) governs account use and transfer. Direct downloads and their outputs stay local to the account holder's site. | Optional supplement subject to the conditions below |
| [NASA ISS trajectory](https://www.nasa.gov/spot-the-station/#TRAJECTORY) | Public Orbit Ephemeris Message for the ISS | Separate schema and validity. NASA provides the trajectory for public use. | Research comparison |

CelesTrak GP supports one-to-nine-digit catalog identifiers. #2138 switched the
#528 live wire format from JSON to CSV using the same OMM field definitions and
preserved exact legacy JSON replay. The [shared contract](../contracts/orbital-elements-v1.md#identity-units-and-source-normalization)
governs profile-specific Earth/TEME/UTC/SGP4 defaults, object versus record
identity and normalization. Keep the original format and provenance with each
snapshot. `CLASSIFICATION_TYPE=U` describes the security classification.

The `active` provider group includes ISS and Starlink and supplies partial streak
coverage. It can include objects named for attached rocket bodies. Use provider
coverage and asserted object facts for review. Inactive payloads, unattached
rocket bodies, debris, unpublicized objects and missing or analyst records remain
coverage gaps. The GP format documentation identifies a separate analyst group.
Historical analyst support also needs a way to disambiguate reused catalog
numbers. A no-match result means unidentified within the retained coverage.

### Attribution and permitted use

Use the credit **US Space Force / Space-Track public GP data via CelesTrak**
for CelesTrak GP. Show it with in-app source provenance and carry it in the
manifest and accompanying notice for any separately approved bundled GP snapshot.
The shipped [capture and planning surfaces](../runbooks/capture-satellites.md#opt-in-graph)
show the credit in Software & Catalog, Observatory & location and Current Sky
diagnostics. Retain the original bytes and manifest identities of older snapshots
when expanding their displayed credit.

Bind the sanitized source URL, provider, dataset and coverage, source format,
retrieval UTC, provider generation and HTTP validators when supplied, raw and
normalized hashes, parser and normalizer versions, attribution and terms
references. Retain record epochs and source validity with the selected record.
Keep any credentials, authentication headers, cookies and secret-bearing query
values out of manifests, logs, hashes and capture artifacts. The
[snapshot contract](../contracts/orbital-elements-v1.md#snapshot-and-validated-reader)
defines the manifest fields.

Approved CelesTrak use covers local calculation, caching and retained evidence.
The [reference pack](../validation/orbital-reference-v1/README.md#inputs-and-attribution)
contains the attributed small research facts covered by this approval.
Keep feed payloads, derived snapshots, quarantine and store backups in
owner-controlled local storage.
A release bundle requires a separate, documented terms decision for the exact
data. Attribution applies to any such authorized bundle.

### Optional Space-Track

Use only the site operator's own Space-Track account and protect its credentials
locally. Shared HVO logins are prohibited. Poll at most once per hour, choosing a
randomized minute away from the top and bottom of the hour. The
[Space-Track User Agreement](https://www.space-track.org/documentation#/user_agree)
requires prior express approval for transfer. Its [Data Requests guidance](https://www.space-track.org/documentation#/odr)
describes a conditional approval for cited basic SSA data. As a conservative
application of the User Agreement, keep direct Space-Track downloads,
normalized data, derived outputs and backups at the account holder's site.
Redistribution is prohibited. Space-Track terms, precedence and redistribution
require explicit approval before client enablement.

Direct Space-Track GP shares upstream lineage with CelesTrak GP. Record
`US Space Force / Space-Track` and the actual Space-Track dataset for direct data.
Dataset scope, selection and precedence require qualification before integration.
The installed refresh reads CelesTrak GP only.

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
are historical JSON estimates from one sample. Current CSV wire volumes,
compression ratios and changed-record rates need measured multi-update evidence.

## Propagator and exact software notices

| Candidate / exact pin | License / behavior | Decision |
| --- | --- | --- |
| [SGP.NET 1.6.0](https://www.nuget.org/packages/SGP.NET/1.6.0), tag `dd7e08f03f846b7a885a55fe01abba3fff046221` | [MIT](https://github.com/parzivail/SGP.NET/blob/dd7e08f03f846b7a885a55fe01abba3fff046221/LICENSE); supports net10.0 and OMM, but hardcoded WGS84 propagation without public gravity/mode controls | Not selected without a qualified source change; do not confuse WGS84 observer geometry with WGS72 propagation |
| [aholinch/sgp4](https://github.com/aholinch/sgp4/tree/552cb1489a52c3023ae70cb6c7e239e84c5950fe), `552cb1489a52c3023ae70cb6c7e239e84c5950fe` | [Unlicense](https://github.com/aholinch/sgp4/blob/552cb1489a52c3023ae70cb6c7e239e84c5950fe/LICENSE); C# core has explicit WGS72 and mode; C# last changed in 2021 and maintainer declines contributions | Approved by Roy on 2026-10-19 (PR #1403) as the qualification direction, with HVO maintenance ownership and upgrade review. |
| [Vallado/CelesTrak](https://github.com/CelesTrak/fundamentals-of-astrodynamics/tree/49df0479c950917c0a2c5ac31f2db6477bba57f6), `49df0479c950917c0a2c5ac31f2db6477bba57f6` | [NOTICE](https://github.com/CelesTrak/fundamentals-of-astrodynamics/blob/49df0479c950917c0a2c5ac31f2db6477bba57f6/NOTICE) preserves unrestricted terms only for `software/cpp/SGP4/`; current C# and surrounding code are AGPL | Independent C++ oracle, using only the unrestricted directory and an HVO-written harness |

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

The official [verification FAQ](https://celestrak.org/publications/AIAA/2006-6753/faq.php)
recommends AFSPC mode and WGS72. The retained Python comparison found mode `i`
can differ from the published `a` cases by about 0.964 km (case 23599); that
is a model variant, not grounds to loosen tolerances. Preserve the POC's `i`
identity. Published-vector qualification uses `a`; any future `i` engine needs
its own independently generated oracle. Numerical agreement does not establish
physical orbit accuracy.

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
  DateTimeOffset cannot represent leap seconds: explicitly withhold a
  leap-crossing interval until a supported continuous-time representation and
  leap table are approved. No refraction is the initial satellite convention.
- Preserve the CelesTrak numeric `MEAN_MOTION_DOT` / `DDOT` values and their
  GP/TLE-field convention. The SGP4 adapter performs unit conversion only
  (rev/day to rad/min and the corresponding powers for these fields).
  [python-sgp4's OMM initializer](https://github.com/brandon-rhodes/python-sgp4/blob/6e7428df7acc48e8176828289a8c14486a114759/sgp4/omm.py)
  uses the same conversion.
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
scheduled and manual requests. Captures, planning and replay read pinned local
snapshots. The local schedule uses a stable per-installation offset.
Coordinate multiple installations behind a shared egress so their combined
requests respect CelesTrak's update windows and stop rules. The
[time-data policy](../astronomy/bundled-time-data-v1.md#managed-refresh) governs
EOP refresh separately.

| State or observation | Refresh and offline policy |
| --- | --- |
| Disabled or waiting | Refresh defaults to disabled. Enable it explicitly. Allow at most one fetch per two-hour provider update window. Persist the attempt and a floor of two hours from its start before dispatch. Failed attempts count. Manual requests and restarts honor the same floor. |
| HTTP 200 | Within the [request bounds](../runbooks/orbital-elements-refresh.md#provider-policy), validate and normalize the response. Only a fully validated, durable candidate can atomically become active. |
| Non-200, invalid HTTP status or unknown dispatched outcome | Stop and report the provider-wide halt. Investigate and record an operator resume first. For any HTTP `5xx`, the earliest next request is the later of the two-hour attempt floor and **15 minutes after the recorded response**. Manual refresh and restart honor the same halt and floor. Use full requests to the canonical HTTPS endpoint with redirects, conditional requests and automatic HTTP retries disabled. |
| Recorded transport failure or timeout without an HTTP response | Stop the attempt, preserve last-known-good and wait for the next permitted scheduled occurrence. |
| Invalid candidate or publication failure | Keep last-known-good active. Record the quarantine or storage fault and preserve the attempt floor. Reconcile interrupted staging on restart. |
| Offline, halted or refresh disabled | Read the last-known-good snapshot locally if it still verifies. Report unavailable if it is missing or unreadable. Keep coverage, freshness and acquisition state visible. |

Track last successful retrieval, local activation and the record epoch as
separate facts. The default refresh-overdue threshold is 12 hours since the
last valid retrieval. The snapshot is stale in health status when its newest
element epoch is absent or more than 48 hours old. For a prediction, the
[selection policy](#time-selection-and-uncertainty-policy) evaluates signed
epoch offsets at both requested endpoints.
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

The [reference fixture manifest](../validation/orbital-reference-v1/manifest.json)
pins small source facts and numerical inputs. #1402 supplies schema and
selection conformance fixtures. #529 supplies propagation, projection and pass
evidence. The [POC evidence record](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-6273613505)
documents exploratory 640-square, 20-second virtual images that support
software correctness.

#529's numerical gate is maximum position-vector residual 1e-6 km and velocity
residual 1e-8 km/s against the pinned AFSPC/WGS72 oracle. Test all published
near/deep/resonance/error cases, including negative/fractional/reordered times;
assert expected errors instead of requiring every invalid case to propagate.
Test coordinate conversion separately against a frozen EOP-aware independent
reference, declaring tolerances before implementation. Adaptive projected
chord error is at most 0.25 pixels, maximum sample interval one second, with
hard query/cancellation bounds; inability to meet them produces partial/budget
evidence, never a silently complete coarse track. Future-pass event accuracy
and near-tangent search behavior need separate declared qualification.

### Remaining research and qualification

- **Source scale and coverage.** Measure changed-record rates and CSV wire
  volumes across updates and use them to model traffic across installations.
  Wider inactive payload, rocket body, debris and analyst coverage still needs
  evidence of availability, completeness, access and terms. Supplement selection
  and precedence require their own qualification.
- **Physical prediction.** Measure angular and timing error versus element age,
  population and maneuvers. The operational age envelope sets selection
  limits. Physical uncertainty stays unknown pending evidence. Pin and
  qualify solar ephemerides and Earth-shadow assumptions for illumination.
  Geometric tracks and element data alone leave optical brightness and
  visibility unknown. The [#529 validation record](../validation/orbital-prediction-v1/README.md)
  reports the numerical qualification.
- **Measured association and real images.** PR #2218 delivered the bounded
  causal association slice with frozen software controls. Calibrated on-sky
  images with accepted geometry and shutter/clock evidence, held-out coverage
  and confuser cases, and physical match and miss rates remain open. Keep the
  original transient evidence and append reviewable assessments under the
  [#530 association contract](../contracts/causal-satellite-association-v1.md) rules.
- **Integrated cadence and target resources.** #1395 owns qualification from
  frame availability through queueing, preparation, detection, prediction,
  association, rendering and local publication before the next completed image
  at five-second arrivals. Measure the declared workload on the target
  architecture, hardware and full configured resolution, including resource
  limits, AOT where applicable, actual arrivals and background refresh
  contention. Record deadline misses, tail latency and backlog. The
  [#1395 acceptance criteria](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)
  give centered N+2 refinement its own deadline.

#527 remains open for the retained research and its downstream evidence.
