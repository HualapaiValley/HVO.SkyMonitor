# Offline orbital reference qualification (#527)

The qualified scope is standalone CameraAgent's shipped CelesTrak GP profile,
retained-record prediction and replay, and offline numerical reference cases.
This report follows the six unchecked items in the 19 October 2026 refinement
of [issue #527](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527),
read with its discussion on 3 December 2026. The first, already checked
decision-ledger item is recorded in the [source and update policy](../planning/orbital-data-decision-527.md#decision-ledger).
The [operator source decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-7185255149)
and [2 December reconciliation](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-7341532330)
govern the provider scope. AC numbers below refer to the six unchecked items.

## Offline conformance

| Issue item | Qualified result and pinned evidence |
| --- | --- |
| AC 1 · Snapshot, track and refresh-status contracts | `OrbitalContractTests` verifies six-digit NORAD keys, multiple epochs per object, separate record and acquisition identities, canonical snapshot and prediction bytes (including source and normalized hashes, parser/model versions and product lineage), and rejection of malformed hashes and noncanonical inputs. `CelesTrakGpClientTests` checks the digest of the original response bytes. `OrbitalSnapshotReaderTests` rejects stored manifest or payload bytes that fail their expected digest. `OrbitalSelectionTests` checks that aliases share the catalog-object identity and verifies interval-wide record choice, source validity and exact age boundaries. `OrbitalPredictionContractTests` checks observer, timing and projection evidence, explicit unknowns, and rejection of invalid measured facts or complete outcomes with unresolved work. `OrbitalRefreshStatusTests` round-trips acquisition status separately, including an unknown HTTP status. `OrbitalElementsHealthTests` checks that a fresh retrieval of unchanged elements preserves their older epoch. [Shared contract](../contracts/orbital-elements-v1.md) · [Canonical fixtures](../../tests/fixtures/orbital/contract-v1/README.md) |
| AC 2 · Population coverage | The offline evidence covers representative records and makes coverage limits explicit. `RetainedPopulationPinsNamesAndPreservesUnknownGpClassification` checks the canonical retained ISS (25544), STARLINK-1008 (44714), CELESTIS-02 & TAURUS R/B (25160), and VANGUARD 1 (5) records. `HistoricalDebrisClassificationComesFromReferenceAnnotation` binds NORAD 6251 to the Vallado DELTA 1 DEB annotation and round-trips the assigned debris type in the shared snapshot parser. The propagation test exercises its orbit at three times. `CelesTrakGpNormalizerTests` and `OrbitalActivePopulationQualificationTests.RetainedActiveCsvSampleCompletesBoundedProjection` verify production CSV parsing and partial sample projection. AC 2 remains open pending the ledger’s **Additional population coverage** decision. [Population and limits](#population-and-source-boundaries) · [Decision ledger](../planning/orbital-data-decision-527.md#decision-ledger) |
| AC 3 · Request and age policy | `OrbitalElementsStoreTests` checks durable two-hour admission for scheduled and manual attempts. `OrbitalElementsOperationsTests` verifies manual admission and status reporting through the runner. `OrbitalElementsEndToEndTests` covers floor enforcement, non-200 halts, last-known-good retention and restart. `OrbitalElementsRefreshJobTests` covers cancellation with recorded or unknown provider outcomes and last-known-good retention on transport failure. `CelesTrakGpClientTests` checks the canonical request, one request per fetch and a halt on non-200, including 304. `OrbitalElementsCompositionTests` verifies the absence of automatic retries and redirects in the configured client. `OrbitalCsvRefreshIntegrationTests.TheServerErrorCooldownSurvivesResumeAndRestart` checks the separate 15-minute floor after a recorded 5xx response. `OrbitalElementsHealthTests` distinguishes retrieval freshness from the newest element’s age. `OrbitalSelectionTests` verifies the signed age window at both exposure endpoints and the separate source-validity gate. `OrbitalReferenceQualification527Tests.UnapprovedSupplementCannotDisplacePrimaryEvenWithCloserEpoch` verifies that an unapproved supplemental record is ineligible even with a closer epoch. [Durable policy, fleet budget and offline recovery](../planning/orbital-data-decision-527.md#durable-acquisition-state-and-retention) · [Optional Space-Track terms](../planning/orbital-data-decision-527.md#optional-space-track) |
| AC 4 · Original reproduction and retrospective reassessment | `CaptureSatelliteIntegrationTests.ArchivedReplayPinsOriginalProductsAndIgnoresChangedCurrentSiteAndSources` and `OrbitalCsvRefreshIntegrationTests.CsvRefreshPreservesLegacyJsonReplayAcrossRestart` exercise original bytes, snapshot, record and model lineage through replacement and restart. `CaptureOrbitalPredictionRecipeTests` covers missing inputs, changed cutoffs and distinct recipe/output identities. `CaptureSatelliteIntegrationTests.CausalSatelliteReview_VerifiesRetainedPacketsProjectsThroughThePinnedFitAndAppendsRetrospectiveHistory` verifies append-only reassessment against a later snapshot, preservation of the original cutoff, rejection of unverified inputs, and deterministic reproduction and idempotence across journal reopen. [Integration test](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/CausalSatelliteReviewServiceTests.cs) · [Retention and replay](../planning/orbital-data-decision-527.md#durable-acquisition-state-and-retention) |
| AC 5 · Conditional parallelization | The 19 October approval activated #528 acquisition and #529 frozen-fixture work independently after #1402's contracts. #528 remains the dependency for live integration. This is the recorded resolution of the proposed start order after the approved checkpoint. [Operator activation](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-6274828321) · [Roadmap record](../roadmap.md#bounded-satellite-and-sky-context-activation--2026-10-19) |
| AC 6 · Numerical qualification | The tables below cover near-Earth SGP4, nonresonant deep-space, half-day and one-day resonance, time scales and EOP, observer transforms and solar position. The analytic finite-disc Earth-shadow radii test is a reference-only geometry check. Production satellite illumination remains unknown. Existing pass and exposure tests cover independent event times, refinement, budget/cancellation and unknown physical uncertainty. [Prediction numerical gates](orbital-prediction-v1/README.md#preimplementation-numerical-gates) |

### Population and source boundaries

| Population | Offline evidence and current product boundary |
| --- | --- |
| Active payloads | Pinned ISS and Starlink records from the public GP active group. The retained CSV sample also exercises Starlink 56838 and 65283, with an explicit eight-object coverage bound. |
| Inactive payloads | Historical Vanguard 1 is independently readable and propagates in the Vallado reference. The active snapshot omits it and reports partial coverage. |
| Rocket bodies | The retained GP sample contains the combined CELESTIS-02 & TAURUS R/B record. Its name is a retained alias and its source-asserted type is unknown. The site policy excludes unattached rocket bodies from the active-group coverage claim. |
| Debris | Historical Delta 1 debris has a Vallado case label separate from the TLE security marking (`CLASSIFICATION_TYPE=U` in GP). A type set on the historical record survives record creation and canonical snapshot parsing. The shipped CelesTrak GP normalizer always sets `SourceAssertedType` to `null`, and the strict GP CSV parser rejects unknown columns such as `OBJECT_TYPE`. The active GP profile lists debris as an exclusion. |
| Analyst objects and unpublicized records | Public CelesTrak lists an Analyst Satellites group and family-specific debris groups. A group covers its named population, with omissions for unpublished data and unavailable records. Reused historical analyst numbers and missing aliases constrain cross-snapshot identity. The product declares these coverage limits. [Provider group listing](https://celestrak.org/NORAD/elements/) · [Adoption ledger](../planning/orbital-data-decision-527.md#source-terms-and-coverage-evidence) |

GP uses US Space Force / Space-Track data via CelesTrak. The tests use
already retained records and synthetic refresh transport. The deployed local
floor is two hours per attempt, including failed attempts. An operator
coordinates the same budget across installations that share egress, including
the stop and resume rules.

The optional Space-Track policy is per operator and site. Polling is limited
to once per hour at a randomized minute away from the top and bottom of the
hour. The policy disallows shared credentials and requires local-only
retention of direct downloads, normalized data, derived outputs and backups.
Redistribution is prohibited by HVO policy. Precedence defaults to the
approved CelesTrak GP dataset. Records with unknown source precedence are
ineligible. An authenticated supplement requires separate approval of
dataset access, terms, precedence and redistribution. Wider feeds and a
Space-Track client are future adoption decisions tracked in the source ledger.
[Operator terms](../planning/orbital-data-decision-527.md#optional-space-track)

## Numerical results

### TEME propagation

The pinned [Vallado AIAA 2006-6753 pack](orbital-reference-v1/README.md) uses
WGS72 gravity and AFSPC mode `a`. The selected cases feed typed transcriptions
of the TLE elements into the shipped propagator via its UTC entry point. The
reference is the pack's printed TEME vectors. Residuals are Euclidean norms of
position and velocity differences. Limits are **1e-6 km** and **1e-8 km/s** for
each row. Five explicit cases across 15 UTC samples complement the full pack's
32 cases, 640 finite vectors and one rejected reference error.
The full pack's worst residuals were **5.58998815e-8 km** (20413 at
1844285 min) and **8.52870737e-10 km/s** (09880 at 840 min).
Tables report measured residuals to nine significant digits.

| Vallado catalog ID | Minutes from epoch | Position (km) | Velocity (km/s) |
| --- | ---: | ---: | ---: |
| `00005` | 0 | 6.81848531e-09 | 6.3803047e-10 |
| `00005` | 360 | 5.92151421e-09 | 3.85027456e-10 |
| `00005` | 4320 | 6.72625714e-09 | 5.28549438e-10 |
| `04632` | 0 | 4.08247179e-09 | 5.58028157e-11 |
| `04632` | -5184 | 5.83011529e-09 | 4.97536963e-10 |
| `04632` | -4896 | 4.64234009e-09 | 3.97164037e-10 |
| `06251` | 0 | 5.59855685e-09 | 3.72843844e-10 |
| `06251` | 120 | 7.26070953e-09 | 6.5970971e-10 |
| `06251` | 2880 | 4.46820263e-09 | 1.83220569e-10 |
| `08195` | 0 | 6.26474317e-09 | 6.70085632e-10 |
| `08195` | 720 | 5.94155931e-09 | 5.17203573e-10 |
| `08195` | 2880 | 5.96887106e-09 | 4.36013788e-10 |
| `24208` | 0 | 6.47363042e-09 | 6.13534817e-10 |
| `24208` | 720 | 3.12365354e-09 | 3.96077508e-10 |
| `24208` | 1440 | 6.41506527e-09 | 5.17578263e-10 |

### Time scales and Earth orientation

The test pins the IERS finals2000A samples and the IANA/IERS leap artifact
by SHA-256. The 2004 and 2016 settings use Bulletin B values and the 2026 row
uses Bulletin A predictions. The midpoint expectations are arithmetic means of
adjacent DUT1 and polar motion rows. UTC is the signed Gregorian instant and
UT1 is UTC plus DUT1. TAI and TT here use the exposed TAI−UTC value and the
defining TT−TAI offset of 32.184 s applied to the split date. The solver
propagates with UTC and rotates with UT1. The test compares seconds relative
to UTC midnight, preserving day rollovers and avoiding a rounded single-double
Julian date. Limits are **3e-11 s** for each split representation and **1e-12**
in seconds and arcseconds for DUT1 and polar motion, respectively.
[Time data and source provenance](../astronomy/bundled-time-data-v1.md)

| UTC instant | UTC residual (s) | UT1 residual (s) | TAI residual (s) | TT residual (s) |
| --- | ---: | ---: | ---: | ---: |
| 2004-04-06T00:00:00Z | 0 | 2.61624056e-13 | 0 | 0 |
| 2016-12-30T12:00:00Z | 0 | 0 | 7.27595761e-12 | 7.27595761e-12 |
| 2017-01-01T00:00:00Z | 0 | 0 | 0 | 0 |
| 2026-10-19T12:00:00Z | 0 | 0 | 0 | 0 |

The leap offset is 36 s at the last representable tick of 2016 and 37 s
at the first tick of 2017. The leap-crossing propagation request and
discontinuous DUT1 bracket fail closed. The pinned leap file expires at
2027-06-28T00:00:00Z. The last predicted EOP row is usable through
2026-10-25T00:00:00Z. One tick later is outside coverage. Tests for gaps,
final and predicted coverage, malformed and hash-mismatched inputs,
managed-pair expiry and last-known-good recovery run in `OrbitalTimeDataTests`,
`CameraAgentBundledTimeDataTests` and `CameraAgentTimeDataRefreshTests`.

### WGS84 observer and Greenwich sidereal time

The independent oracle uses PyERFA 2.0.1.5 (`gd2gc(1, longitude, latitude, height)`
and `gmst82(jd1, jd2)`). For each literal UT1 sample and zero polar motion,
it rotates TEME position (6800, 3200, 2400) km and velocity (−2, 6, 3) km/s
to Earth-fixed coordinates. The velocity reference differentiates GMST with a
one-second centered difference and subtracts the rotating-frame cross product.
It subtracts the WGS84 observer position, resolves the ENU azimuth and elevation,
then applies the inverse sidereal rotation to the observer-relative vector for
the equatorial angles. These angles are in the mean-sidereal convention of the
test, with no stellar frame or J2000 transform applied. Azimuth is clockwise
from north and RA uses degrees in the table.

| Quantity | Limit |
| --- | ---: |
| Observer ECEF norm and satellite ECEF position norm | 1e-8 km each |
| Earth-fixed velocity norm | 1e-8 km/s |
| Orbital GMST82 rotation | 1e-10° |
| Linear mean sidereal time and mean-of-date RA at the fixed epochs below | 4e-5° each |
| Azimuth, elevation and declination | 1e-9° each |

| UT1 date and site | Observer (km) | Position (km) | Velocity (km/s) | GMST82 (°) |
| --- | ---: | ---: | ---: | ---: |
| 2000-01-01 · Equatorial, 0 m | 0 | 3.74994272e-12 | 1.64925098e-12 | 0 |
| 2004-04-06 · High latitude, 24 m | 5.08708902e-12 | 1.34669725e-11 | 1.30799217e-11 | 2.27373675e-13 |
| 2017-01-01 · Below ellipsoid, −430 m | 5.47588324e-12 | 1.34458418e-11 | 2.23118589e-10 | 3.83693077e-13 |
| 2026-10-19 · High elevation, 5100 m | 6.62122137e-12 | 3.03376154e-11 | 1.53848619e-10 | 3.41060513e-13 |

| UT1 date | Linear GMST (°) | Az (°) | El (°) | RA (°) | Dec (°) |
| --- | ---: | ---: | ---: | ---: | ---: |
| 2000-01-01 | 5.00000397e-09 | 4.26325641e-14 | 7.10542736e-15 | 4.9999187e-09 | 0 |
| 2004-04-06 | 6.43893884e-07 | 4.26325641e-13 | 3.55271368e-15 | 6.43894175e-07 | 7.10542736e-15 |
| 2017-01-01 | 1.11939672e-05 | 5.68434189e-14 | 4.26325641e-14 | 1.11939671e-05 | 4.17443857e-14 |
| 2026-10-19 | 2.7827518e-05 | 4.54747351e-13 | 1.70530257e-13 | 2.78275184e-05 | 6.39488462e-14 |

Angular differences use the shortest periodic residual where applicable.
The general sky transform uses `AstronomyTime.GreenwichMeanSiderealDegrees`,
which omits the GMST82 quadratic term in T, the number of Julian centuries
since J2000. The omitted term grows as T² and reaches 4e-5° around 2032.
The linear GMST and right ascension limits apply to the fixed 2000–2026
verification epochs in the table.
Nonzero polar motion, nonzero DUT1, range, rates, antimeridian, and zenith
direction have independent coverage in `OrbitalCoordinateConversionTests` and its
[Appendix C and exact-convention fixture](orbital-prediction-v1/coordinate-reference.md).
The Appendix C run measured maximum component residuals of 4.88671503e-8 km
and 6.63223632e-8 km/s against limits of 5e-8 km and 7e-8 km/s. The
six exact-convention cases reached 7.27950946e-12 km position,
2.22044605e-15 km/s velocity, and 1.71096859e-16 rad direction against
limits of 1e-6 km, 1e-8 km/s, and 1e-8 rad.

### Solar ephemerides and geometric twilight

The [DE441 Horizons fixtures](../../tests/fixtures/horizons/issue-518/manifest.json)
qualify topocentric apparent Sun position and angular diameter at perihelion
and aphelion. The full Astronomy Unit run includes those reference cases.
The sunset series below uses [Astropy](https://docs.astropy.org/en/stable/api/astropy.coordinates.get_sun.html)
7.2.0's ERFA Sun at WGS84 (0°, 0°, 0 m), 20 March 2024 UTC. Its airless
`AltAz` calculation has pressure zero and uses the packaged IERS tables
(`astropy-iers-data` 0.2026.11.30.0.36.9, automatic updates disabled).
The resolved disc's altitude and azimuth each have a **0.01°** gate. The
separate planner classifier has a **0.02°** altitude gate. The test brackets
0°, −6°, −12°, and −18° using the center of the unrefracted Sun. The planner's
configured day/twilight/night policy uses 0° and −18°.

| UTC | Reference El (°) | Night at | Disk El (°) | Disk Az (°) | Classifier El (°) | Regime |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 18:06 | 0.305893 | −18° | 1.5559479e-06 | 6.65068068e-05 | 0.00248874971 | Day |
| 18:08 | −0.194207 | −18° | 8.07576763e-07 | 6.65543598e-05 | 0.00248958988 | Twilight |
| 18:30 | −5.695287 | −6° | 7.40457324e-06 | 6.69728922e-05 | 0.00248616579 | Twilight |
| 18:32 | −6.195384 | −6° | 8.14849406e-06 | 6.70015484e-05 | 0.00248476448 | Night |
| 18:54 | −11.696432 | −12° | 1.62648669e-05 | 6.72138941e-05 | 0.00245674938 | Twilight |
| 18:56 | −12.196526 | −12° | 1.6995844e-05 | 6.72237685e-05 | 0.0024531229 | Night |
| 19:18 | −17.697542 | −18° | 2.49236496e-05 | 6.72251732e-05 | 0.00240083084 | Twilight |
| 19:20 | −18.197633 | −18° | 2.56333157e-05 | 6.72152637e-05 | 0.00239502048 | Night |

### Finite-disc Earth shadow reference

The qualification cross-checks spherical tangent cones against angular
disc overlap at two distances behind Earth. It uses the WGS84 equatorial
radius 6378.137 km, the nominal solar radius 695700 km, and a fixed 1 au
center distance (149597870.7 km).
[WGS84 constants](https://earth-info.nga.mil/index.php?dir=wgs84&action=wgs84)
· [IAU nominal solar constants](https://doi.org/10.3847/0004-6256/152/2/41)

For Earth radius `R`, center distance `D`, Sun radius `S`, and anti-solar
distance `d`, the contact radius in the plane is
`(R*D + d*k) / sqrt(D²-k²)`, with `k=R−S` for the inner contact and
`k=R+S` for the outer contact. The angular check independently measures the
apparent center separation against the difference or sum of apparent angular
radii. The tangency residual limit is **1e-13 rad**. At each distance offsets
of ±1 m bracket total occultation, partial overlap and complete separation.

| Anti-solar distance (km) | Inner radius (km) | Outer radius (km) | Inner residual (rad) | Outer residual (rad) |
| --- | ---: | ---: | ---: | ---: |
| 7000 | 6345.9495449870738 | 6411.0593201692501 | 0 | 0 |
| 42164 | 6183.9180186881154 | 6576.0893929655455 | 2.77555756e-17 | 2.77555756e-17 |

This gives a geometric reference for the future illumination model. The
shipped predictor reports `OrbitalIllumination.Unknown` and rejects an
unsupported solar-shadow model hash, as exercised by
`OrbitalManeuverAndShadowTests.SyntheticFadeBoundaryRetainsUnknownIlluminationThroughTheEntireTrack`.
Installed illumination still requires the #529 ephemeris/frame/shadow model
and model provenance. GP elements alone leave optical brightness and observed
visibility unknown.

### Event sampling and physical error

`OrbitalPassSearchTests` and `OrbitalAdditionalPassTests` tie independent
smooth pass-event samples to the existing 0.02 s event-time gate and preserve
explicit unresolved or clipped intervals.

| Reference pass group | Max crossing (s) | Max peak time (s) | Max peak altitude (°) |
| --- | ---: | ---: | ---: |
| ISS and LES-5 pass pack | 0.0026188 | 0.0008209 | 5.33134425e-10 |
| 08195 half-day resonance | 0.0026448 | 0.0030399 | 8.93729535e-13 |
| 28623 high eccentricity | 0.0039024 | 0.0008037 | 1.71667125e-11 |

`OrbitalExposureSamplerTests` checks
the 1 s sample step, the 0.25 px chord limit and small-budget or cancelled
paths. Those bounds describe numerical sampling. Element selection checks
both endpoints against the −24 to +168 h epoch window and withholds
stale elements (age greater than 48 h) except for explicit diagnostics.
Physical orbit error versus age and maneuvers, capture clock errors and
calibration errors retain independent provenance and may be unknown. Measured association, on-sky
hardware, and full cadence remain with #530, #1166 and #1395, respectively.
[Sampling evidence](orbital-prediction-v1/exposure-sampling.md)
· [Pass evidence](orbital-prediction-v1/pass-search.md)

## Reproduction and remaining live evidence

Use Linux x64, SDK 10.0.402, `MSBUILDDISABLENODEREUSE=1`, an invalid Docker
endpoint and a private short temporary directory. Run the Release build,
test and category-discovery commands under the shared heavy-gate lock. None
of the reference or conformance test commands acquires orbital data.

The Release solution build finished with zero warnings and zero errors.
VSTest TRX records contained 27 distinct test IDs and names for the focused
run, and 930 distinct IDs and names for all Astronomy Unit tests. Every case
passed with zero skips. The CameraAgent and Processing Unit selections
passed 642 and 19 cases. A separate CameraAgent selection passed 13
local Integration cases for HTTP cooldown, restart, archived replay and
reassessment. The connection-pool contract passed 56 cases
across 14 assemblies. Solution discovery verified 19,230 cases, including
18,012 Unit cases and 930 Astronomy Unit cases. The category audit's six
regression cases passed.

```bash
astronomy=tests/HVO.SkyMonitor.Astronomy.Tests
camera=tests/HVO.SkyMonitor.CameraAgent.Tests
processing=tests/HVO.SkyMonitor.Processing.Tests
unit='TestCategory=Unit&TestCategory!=Performance'
suite=HVO.SkyMonitor.v9.slnx

dotnet restore "$suite"
dotnet build "$suite" --no-restore -c Release -warnaserror
dotnet test "$astronomy" --no-build -c Release \
  --filter 'FullyQualifiedName~OrbitalReferenceQualification527Tests' \
  --logger 'trx;LogFileName=qualification.trx'
dotnet test "$astronomy" --no-build -c Release --filter "$unit" \
  --logger 'trx;LogFileName=astronomy-unit.trx'

camera_cases=(
  OrbitalRefreshStatusTests OrbitalElementsStoreTests OrbitalElementsRefreshJobTests
  OrbitalElementsOperationsTests OrbitalElementsEndToEndTests OrbitalElementsHealthTests
  OrbitalElementsCompositionTests CelesTrakGpClientTests CelesTrakGpNormalizerTests
  OrbitalActivePopulationQualificationTests.RetainedActiveCsvSampleCompletesBoundedProjection
  CausalSatelliteReviewServiceTests CameraAgentBundledTimeDataTests CameraAgentTimeDataRefreshTests
)
camera_filter=$(printf '|FullyQualifiedName~%s' "${camera_cases[@]}")
dotnet test "$camera" --no-build -c Release --filter "$unit&(${camera_filter:1})"

integration_cases=(
  OrbitalCsvRefreshIntegrationTests
  ArchivedReplayPinsOriginalProductsAndIgnoresChangedCurrentSiteAndSources
  CausalSatelliteReview_VerifiesRetainedPacketsProjectsThroughThePinnedFitAndAppendsRetrospectiveHistory
)
integration_filter=$(printf '|FullyQualifiedName~%s' "${integration_cases[@]}")
dotnet test "$camera" --no-build -c Release \
  --filter "TestCategory=Integration&(${integration_filter:1})"
dotnet test "$processing" --no-build -c Release \
  --filter "$unit&FullyQualifiedName~CaptureOrbitalPredictionRecipeTests"
dotnet test "$suite" --no-build -c Release \
  --filter "$unit&FullyQualifiedName~ConnectionPoolClearContractTests"
(
  cd "$astronomy"
  dotnet format HVO.SkyMonitor.Astronomy.Tests.csproj --no-restore \
    --verify-no-changes --include OrbitalReferenceQualification527Tests.cs
)
dotnet run --project scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj -c Release
scripts/test:test-category-audit

scripts/ci:classify pull_request origin/development/v1 HEAD
scripts/ci:classify --check-docs-inventory HEAD
scripts/ci:shell-syntax
scripts/test:ci-classification
scripts/test:coordination-guard
scripts/test:pr-review-tools
scripts/release:changelog --check
scripts/docs:audit-operations
git diff --check origin/development/v1..HEAD
```

The target profile is Development v1 / Preflight and Build and Unit. The
results here are local candidate evidence.

#527 stays open until live CelesTrak GP CSV change rates and volumes are measured
across update windows and the ledger’s **Additional population coverage** and
**Supplemental integration** decisions are resolved. For the live measurement,
use consecutive two-hour windows from an already authorized installation.
Report the observed windows and gaps, added and removed objects, changed
record-hash sets per surviving object, raw and normalized byte sizes, distinct
retained storage, and wire size and content coding where recorded. Apply the
aggregate results to the site and fleet request budget.
[Live measurement and closure evidence](../planning/orbital-data-decision-527.md#remaining-research-and-qualification)
