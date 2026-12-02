# Causal satellite held-out scorecard for #530

## Frozen protocol

Cohort `530-s8-heldout-v2` has 20 declared evaluation rows. The scoring unit is one shutter under one specified forecast. The rows include deliberately shared captures to isolate the effect of changing a forecast. The target is a one-second, 512 × 512 native linear Mono16 frame starting at 2026-10-24 03:00:00 UTC. The two preceding shutters start at −10 and −5 seconds. Camera, exposure, seeded sensor noise, injected signals and independent forecast paths are fixed in the test manifest. Slice 3 and the exploratory Processing fixtures use other acquisitions. They share lens parameters, the compact stellar-field helper and the production extraction profile. All sensitivity and association settings used by production predate this cohort.

The frozen cohort fingerprint is `28DB917836669F174B59567B9614EA82C117AD9C3A4D50602BCF266576078668`. It is the SHA-256 of the UTF-8 output of `OrbitalContract.SerializeCanonical` over the cohort ID, start, exposure, rig, clock, dataset, ordered case specifications (including the private scoring key) and ordered N−2, N−1, N raw payload SHA-256 triples. Results and execution times are outside this identity.

The acquisition uses the 72° altitude, 243° azimuth and 17° roll of the repository's measured-astrometry reference field. The object assignments, 20 challenge geometries and four acceptance thresholds were declared at `fe9c0c71c54eaf0c6b012bd72124079546caf434`. An earlier acquisition, `530-s8-heldout-v1` (SHA-256 `0CDDDB25B2A81FB251FD1163D339B2E8DFDF786CA483E666B22DDD0241A4214A`), stopped at input qualification. Its zenith-pointing measured fit had 26 stellar associations and the production validator returned `processing.invalid-layout` with “Standard errors differ from the pose covariance.” V2 was frozen at `ff3d171cc2e46b01fd9de48ddb4f693ffd1ff0d9`, with a new shutter date and seeds 531801–531810. Every fit is checked before any association is scored. The production detector and association run with their shipped settings.

## From pixels to the private scoring key

1. Render the 26-star reference field, sensor bias and independent 3 ADU RMS Gaussian read noise for each shutter. The dark frames contain bias and read noise. Add the optical stroke only to N. The hot pixel recurs in all three frames. Each frame has its own checksum-bound raw artifact and reconstruction descriptor. The capture, event, candidate and observation slots derive from content and sequence.
2. Create sources through `TransientDetectorRuntime.CreateSourcesAsync`, form a `CausalProvisional` background from the two predecessors, and extract with `TransientDetectorRuntime.Extract` and `EdgeV1`. The receipt must name exactly the three raw hashes in temporal order. All 20 extractions finish before opening orbital evidence.
3. Fit stellar associations measured on the target pixels. A weak-geometry input requests 200 fitting stars, using the same diagnostic as Slice 3. Create the capture-specific snapshot and shutter-sampled tracks, serialize them, reopen them with `CausalSatellitePredictionEvidence.Read`, and call `CausalSatelliteAssociation.Assess`. Each track carries the selected NORAD record and snapshot lineage. The trajectory samples and elements are controlled virtual inputs. Aircraft-like variability comes from the rendered pulse train.
4. Score the measured polyline against the injected pixel centers. Join assessed candidates to measured candidate IDs and ranked track hashes to the retained NORAD records. A separate counterfactual exchanges the nominal ISS record for Vanguard 1 on the same capture and fit. The reported identity must follow the substituted product, the original key must give zero correct matches, and scoring that real identification as a meteor must give one false match and one meteor error. This diagnostic contributes zero rows to the scorecard.

## Predeclared endpoints

Each rate has one opportunity per eligible row. The four acceptance gates apply to the point estimates. The fixed per-stratum counts and individual expected outcomes also gate the evaluation.

| Endpoint | Numerator k | Denominator n | Acceptance |
| --- | --- | --- | --- |
| Detection recall | Rows with a measured candidate whose two endpoints fall within 2 sensor pixels of the two injected endpoints, in either order | All injected optical streaks, including meteors, aircraft and the below-floor injection | ≥ 15/16 |
| End-to-end match recall | Rows with that measured streak assessed as LikelySatellite and the top plausible track pinned to its true catalog identity | All optical satellite injections, including detector misses, ambiguous alternatives, bad geometry and unavailable predictions | ≥ 5/12 |
| False-match rate | Rows with any plausible satellite alternative on any detected candidate | All meteor, aircraft-like and control rows, including empty extractions | 0/8 |
| Meteor-misclassification rate | Rows with any measured candidate classified LikelySatellite | All injected meteors, regardless of extraction success | 0/3 |

For each marginal stratum and populated combination of scenario, brightness and coverage, report the eligible count and two-sided 95% Wilson score interval. With p = k/n and z = 1.959963984540054, the endpoints are (p + z²/(2n) ± z √(p(1−p)/n + z²/(4n²))) / (1 + z²/n). Use the exact endpoint 0 for k = 0 and 1 for k = n. For n = 0, report 0/0 and an undefined interval. Display endpoints as proportions to four decimal places. The intervals describe this designed set of trials. Shared captures and the selected difficulty mix limit inference to field prevalence or physical sensitivity.

The bright stratum uses peak injected streak signal of at least 3000 ADU. The nominal stratum spans 200 through 2999 ADU. Faint-boundary spans 1 through 199 ADU. Controls have no optical streak brightness and form their own stratum. A persistent hot pixel is a sensor artifact. Coverage is declared from the supplied snapshot, track and astrometric support. The private source key and scorecard categories stay with the evaluator. The association receives catalog IDs from retained predicted-track evidence.

The frozen key specifies three successful ISS matches and one below-floor ISS miss, a resolved and an ambiguous Starlink pair, a Vanguard 1 match and near miss, three meteor geometries, one brightness-modulated aircraft-like streak, four matched controls and four reasoned unknowns. The aircraft evidence comes entirely from the image. The orbital identities and controlled trajectories are for virtual qualification. Physical passes and on-sky sensitivity require separate observations.

## Observed counts and 95% Wilson intervals

All 20 rows met their frozen case expectations and every cell below matched the predeclared count and interval. The rows use 15 distinct target payloads. Each group of scenario, brightness or coverage rows partitions the same 20 trials. A dash marks an empty denominator.

| Stratum | Rows | Detection recall | Match recall | False-match rate | Meteor misclassification |
| --- | ---: | --- | --- | --- | --- |
| All | 20 | 15/16 [0.7167, 0.9889] | 5/12 [0.1933, 0.6805] | 0/8 [0.0000, 0.3244] | 0/3 [0.0000, 0.5615] |
| Scenario/ISS | 4 | 3/4 [0.3006, 0.9544] | 3/4 [0.3006, 0.9544] | 0/0 — | 0/0 — |
| Scenario/Starlink | 2 | 2/2 [0.3424, 1.0000] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
| Scenario/Inactive | 2 | 2/2 [0.3424, 1.0000] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
| Scenario/Meteor | 3 | 3/3 [0.4385, 1.0000] | 0/0 — | 0/3 [0.0000, 0.5615] | 0/3 [0.0000, 0.5615] |
| Scenario/Aircraft | 1 | 1/1 [0.2065, 1.0000] | 0/0 — | 0/1 [0.0000, 0.7935] | 0/0 — |
| Scenario/Control | 4 | 0/0 — | 0/0 — | 0/4 [0.0000, 0.4899] | 0/0 — |
| Scenario/Degraded | 4 | 4/4 [0.5101, 1.0000] | 0/4 [0.0000, 0.4899] | 0/0 — | 0/0 — |
| Brightness/Bright | 4 | 4/4 [0.5101, 1.0000] | 1/2 [0.0945, 0.9055] | 0/2 [0.0000, 0.6576] | 0/1 [0.0000, 0.7935] |
| Brightness/Nominal | 8 | 8/8 [0.6756, 1.0000] | 3/6 [0.1876, 0.8124] | 0/2 [0.0000, 0.6576] | 0/2 [0.0000, 0.6576] |
| Brightness/FaintBoundary | 4 | 3/4 [0.3006, 0.9544] | 1/4 [0.0456, 0.6994] | 0/0 — | 0/0 — |
| Brightness/NoStreak | 4 | 0/0 — | 0/0 — | 0/4 [0.0000, 0.4899] | 0/0 — |
| Coverage/Complete | 15 | 11/12 [0.6461, 0.9851] | 5/8 [0.3057, 0.8632] | 0/7 [0.0000, 0.3543] | 0/3 [0.0000, 0.5615] |
| Coverage/Stale | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
| Coverage/Missing | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
| Coverage/Clipped | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
| Coverage/WeakGeometry | 2 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/1 [0.0000, 0.7935] | 0/0 — |

### Joint strata

Each row below is one populated intersection. Together they account for all 20 trials. The other 125 of the 140 possible intersections have zero trials, so all four metrics there are 0/0 with undefined intervals.

| Scenario / brightness / coverage | Rows | Detection recall | Match recall | False-match rate | Meteor misclassification |
| --- | ---: | --- | --- | --- | --- |
| Joint/ISS/Bright/Complete | 1 | 1/1 [0.2065, 1.0000] | 1/1 [0.2065, 1.0000] | 0/0 — | 0/0 — |
| Joint/ISS/Nominal/Complete | 1 | 1/1 [0.2065, 1.0000] | 1/1 [0.2065, 1.0000] | 0/0 — | 0/0 — |
| Joint/ISS/FaintBoundary/Complete | 2 | 1/2 [0.0945, 0.9055] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
| Joint/Starlink/Nominal/Complete | 2 | 2/2 [0.3424, 1.0000] | 1/2 [0.0945, 0.9055] | 0/0 — | 0/0 — |
| Joint/Inactive/Nominal/Complete | 1 | 1/1 [0.2065, 1.0000] | 1/1 [0.2065, 1.0000] | 0/0 — | 0/0 — |
| Joint/Inactive/FaintBoundary/Complete | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
| Joint/Meteor/Nominal/Complete | 2 | 2/2 [0.3424, 1.0000] | 0/0 — | 0/2 [0.0000, 0.6576] | 0/2 [0.0000, 0.6576] |
| Joint/Meteor/Bright/Complete | 1 | 1/1 [0.2065, 1.0000] | 0/0 — | 0/1 [0.0000, 0.7935] | 0/1 [0.0000, 0.7935] |
| Joint/Aircraft/Bright/Complete | 1 | 1/1 [0.2065, 1.0000] | 0/0 — | 0/1 [0.0000, 0.7935] | 0/0 — |
| Joint/Control/NoStreak/Complete | 3 | 0/0 — | 0/0 — | 0/3 [0.0000, 0.5615] | 0/0 — |
| Joint/Control/NoStreak/WeakGeometry | 1 | 0/0 — | 0/0 — | 0/1 [0.0000, 0.7935] | 0/0 — |
| Joint/Degraded/Nominal/Stale | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
| Joint/Degraded/Nominal/Missing | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
| Joint/Degraded/Bright/Clipped | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |
| Joint/Degraded/FaintBoundary/WeakGeometry | 1 | 1/1 [0.2065, 1.0000] | 0/1 [0.0000, 0.7935] | 0/0 — | 0/0 — |

## Per-case evidence

The forecast column gives the NORAD numbers in the retained track product. ISS is 25544, the two Starlinks are 56838 and 65283, and inactive Vanguard 1 is 5. The last column lists only plausible alternatives, in the order returned. Both columns of outcomes use the candidate's reason when detected and the assessment's reason for an empty extraction.

| Case | Input | Forecast NORAD | Measured candidates | Expected disposition / reason | Observed disposition / reason | Plausible NORAD |
| --- | --- | --- | ---: | --- | --- | --- |
| 01-iss-bright | 3200 ADU line | 25544 | 1 | LikelySatellite / Compared | LikelySatellite / Compared | 25544 |
| 02-iss-nominal | 1050 ADU line | 25544 | 1 | LikelySatellite / Compared | LikelySatellite / Compared | 25544 |
| 03-iss-faint | 112 ADU line, forecast displaced 0.65 px | 25544 | 1 | LikelySatellite / Compared | LikelySatellite / Compared | 25544 |
| 04-iss-below-floor | 12 ADU line, same noise and forecast as 03 | 25544 | 0 | Empty / NoCandidates | Empty / NoCandidates | — |
| 05-starlink-resolved | 1050 ADU line, two parallel tracks 4 px apart | 56838, 65283 | 1 | LikelySatellite / Compared | LikelySatellite / Compared | 65283 |
| 06-starlink-ambiguous | Same pixels as 05, tracks 0.30 px apart | 56838, 65283 | 1 | Ambiguous / CompetingTracks | Ambiguous / CompetingTracks | 65283, 56838 |
| 07-vanguard | 1080 ADU line, inactive Vanguard 1 | 5 | 1 | LikelySatellite / Compared | LikelySatellite / Compared | 5 |
| 08-vanguard-near-miss | 112 ADU line, Vanguard 1 forecast displaced 1.65 px | 5 | 1 | Unidentified / NoPlausibleTrack | Unidentified / NoPlausibleTrack | — |
| 09-collinear-meteor | 14-pixel meteor on a 32-pixel predicted segment | 5 | 1 | Unidentified / NoPlausibleTrack | Unidentified / NoPlausibleTrack | — |
| 10-crossing-meteor | Vertical meteor intersecting a horizontal track | 25544 | 1 | Unidentified / NoPlausibleTrack | Unidentified / NoPlausibleTrack | — |
| 11-wrong-shutter-meteor | Meteor aligned with the preceding shutter’s extrapolated path | 25544 | 1 | Unidentified / NoPlausibleTrack | Unidentified / NoPlausibleTrack | — |
| 12-aircraft-pulses | Five dim samples for every three bright samples, 8 px from forecast | 56838 | 1 | Unidentified / NoPlausibleTrack | Unidentified / NoPlausibleTrack | — |
| 13-quiet-sky | Quiet star field, matched to 02 | 25544 | 0 | Empty / NoCandidates | Empty / NoCandidates | — |
| 14-shutter-dark | Shutter-dark bias and noise at the 02 settings | 25544 | 0 | Empty / NoCandidates | Empty / NoCandidates | — |
| 15-fixed-hot-pixel | Stationary 25,000 ADU hot pixel across all shutters | 25544 | 0 | Empty / NoCandidates | Empty / NoCandidates | — |
| 16-predicted-invisible | Same priors and two predicted paths as 06, zero optical signal | 56838, 65283 | 0 | Empty / NoCandidates | Empty / NoCandidates | — |
| 17-stale | Same pixels as 02, 72-hour element age | — | 1 | Unknown / StaleSnapshot | Unknown / StaleSnapshot | — |
| 18-missing | Same pixels as 02, snapshot unavailable | — | 1 | Unknown / MissingSnapshot | Unknown / MissingSnapshot | — |
| 19-clipped | Same pixels as 01, exit through the aperture | 25544 | 1 | Unknown / ClippedTrack | Unknown / ClippedTrack | — |
| 20-weak-fit | Same pixels as 03, insufficient fitting stars | 25544 | 1 | Unknown / UnqualifiedAstrometry | Unknown / UnqualifiedAstrometry | — |

The seven end-to-end match misses comprise one detector miss, one ambiguous pair, one spatial near miss and four reasoned unknowns. The faint ISS track had a measured maximum path residual of 0.654 px. The faint Vanguard 1 near miss measured 1.655 px. Both envelopes were 1 px. On the ambiguous Starlink exposure both plausible records survived, with scores of 867690 and 854206 millionths. The aircraft-like streak's measured brightness profile ranged from 1433 to 10804 ADU per profile bin. All three meteor strokes were detected.

## Reproduction and retained records

On Linux x64, the production extractor reported `linear16-transient-components-pca-v1`. Association reported `causal-satellite-polyline-v1` with `causal-satellite-compatibility-v2`. The tests use .NET SDK 10.0.402 and the bundled Earth-orientation and leap-second fixtures.

```bash
export TMPDIR="$(mktemp -d /tmp/qXXXXXX)"
export MSBUILDDISABLENODEREUSE=1 DOCKER_HOST=unix:///tmp/hvo-no-docker.sock
flock --close /tmp/hvo-heavy-gate.lock dotnet test \
  tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
  -c Release --filter 'FullyQualifiedName~CausalSatelliteHeldOutScorecard530Tests' \
  --logger trx --results-directory TestResults/530-scorecard
python3 -c 'import os, shutil; shutil.rmtree(os.environ["TMPDIR"])'
```

The TRX attachment `530-s8-heldout-v2-scorecard.json` contains the full-precision Wilson endpoints and all 20 case records. Each record retains its sensor settings, private expectation, raw source hashes and capture IDs, extraction receipt, measured geometry and signal features, full sampled prediction tracks, astrometry and forecast pins, and the assessment with every ranked alternative and component residual. Its SHA-256 on this host was `1A7087A13240FEA06F72F85FC862001C370E97C82385015D0E53A6CA21FB5B49`.

[Executable cohort and scorer](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/CausalSatelliteHeldOutScorecard530Tests.cs) · [Earlier raw-scene qualification](causal-satellite-association-530.md) · [Issue #530, operator refinement AC 1 and 5](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530)
