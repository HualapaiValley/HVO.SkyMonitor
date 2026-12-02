# Held-out causal satellite association (#530 Slice 3)

The Slice 6 conformance map covers AC 2, 3 and 6 on the production association path. [Slice 6 conformance](#slice-6-conformance)

This cohort exercises Slice 1 from synthetic raw sensor bytes through CameraAgent's
ordinary causal detector and satellite association. The fixture and its boundary
controls were developed against the production code at `bcdf7890`. The results
below use those fixtures with `causal-satellite-compatibility-v2` from
`development/v1` at `4bc73b7c`. The test generates its own stellar field, sensor
images and orbital tracks, and compares private labels to the results after
extraction and association. The earlier nominal replay serves as exploratory
evidence.
[Nominal replay evidence](satellite-nominal-evaluation-v1/README.md#actual-raw-replay)

## Raw inputs and knowledge cutoff

Each case has a one-second 512 × 512 little-endian Mono16 exposure starting
at 2026-10-22 00:00:00 UTC. Two earlier exposures start five and ten seconds
before it. They share a stationary stellar field and fixed-pattern noise. The
faint-streak pair adds independent Gaussian draws with a standard deviation of
12 ADU and a distinct deterministic seed for each temporal position. Both cases
reuse that same three-frame sequence to isolate the change in predicted path.
Streaks are added to the target sensor samples. The hot-pixel case repeats the
same bright pixel in all three frames. The regular CameraAgent input conversion,
masks, causal background, and EdgeV1 extraction produce the evidence to be scored. The
detector uses an empty star catalog because the fixed stellar pixels cancel
against the background. The astrometry recipe uses the synthetic reference
catalog and the target's own star pixels for the capture-bound fit.

The prediction fixtures use fixed paths projected through the configured rig,
with reported UTC samples over the exact shutter interval. Their canonical
products pin the snapshot, selected records, readout and the repository's
Earth-orientation and leap-second test inputs. The snapshot retrieval and
time-data availability precede the exposure, and the original-availability
cutoff is durable ingress. The scorer compares results
against private truth after extraction and association. A separate check
exercises missing history, rejects a future frame in a causal window, and checks
that association rejects a centered extraction.

## Case matrix

| Case | Raw scene and coverage | Required outcome |
| --- | --- | --- |
| Crossing | Moderate oblique streak, a compatible prediction, and a separate parallel decoy in the same shutter | One `LikelySatellite` for the primary record, with the decoy retained as implausible |
| Bright shadow-like fade | Bright streak with a saturated section and a fading tail, paired with a reversed time-ordered track | One `LikelySatellite` with measured saturation, and unknown direction, angular speed and orbital illumination |
| Faint boundary match | Faint streak with independent frame noise and a parallel prediction just inside the path envelope | One `LikelySatellite` for the primary record |
| Spatial near miss | Same faint streak and noise with the prediction shifted just outside the path envelope | One `Unidentified` with zero plausible tracks |
| Short collinear meteor | A short meteor lies on the predicted path, with the two spatial residuals inside their bounds and a relative length error above 25% | One `Unidentified` with zero plausible tracks |
| Crossing meteor | Moderate vertical streak intersects the prediction at a different angle | One `Unidentified` with zero plausible tracks |
| Wrong-shutter meteor | Moderate streak lies on the same line as the prediction, immediately before the segment predicted during the target shutter | One `Unidentified` with zero plausible tracks over the target shutter |
| Aircraft-like streak | Brightness-modulated, parallel streak more than eight pixels from the prediction | One `Unidentified` with zero plausible tracks |
| Persistent hot pixel | A stationary bright pixel inside the prediction corridor | `NoCandidates` with zero candidates from the causal detector |
| Near-parallel pair | Moderate streak with two individually plausible, near-parallel tracks | One `Ambiguous` with both ranked track and record identities |
| Stale elements | Crossing pixels with a 72-hour-old element epoch | One retained `Unknown` with `StaleSnapshot` |
| Missing snapshot | Crossing pixels with an unavailable snapshot | One retained `Unknown` with `MissingSnapshot` |
| Weak geometry | Crossing pixels with too few fitting stars for a qualified uncertainty envelope | One retained `Unknown` with `UnqualifiedAstrometry` |
| Poor clock | Crossing pixels with a reported 200 ms clock error bound | One retained `Unknown` with `ClockUnqualified` |
| Clipped track | Crossing pixels with an orbital path that leaves the image aperture during the shutter | One retained `Unknown` with `ClippedTrack` |

## Scoring and pass criteria

- **Detection recall** counts the 14 injected optical streaks with a measured
  candidate. Require 14/14, or a missed-detection rate of 0/14. The persistent
  sensor artifact is a negative control for detection.
- **Unambiguous association recall** counts correctly matched track identities
  out of the three single-satellite scenes with eligible coverage. Require 3/3
  across the moderate, saturated and faint brightness strata.
- **False-match rate** counts any plausible satellite alternative on any of
  the six confuser exposures, including the no-candidate hot-pixel control.
  Require 0/6, and 0/3 on the meteor subset. Require all five optical confusers
  to be detected so an extraction miss cannot improve this score.
- **Inconclusive handling** requires 5/5 adverse-coverage cases to retain their
  event, candidate and observation identities with the specified `Unknown`
  reason and zero plausible tracks. The ambiguous case is scored independently
  and must retain both plausible alternatives.
- **Repeatability and work bound** require identical canonical extraction and
  assessment bytes on repeat. Each case presents at most two tracks with three
  samples per track. Each scene group has a 30-second timeout and a share of
  the two-second budget for repeated in-memory association calls, proportional
  to the number of scenes it evaluates.
  The coordinator check verifies that its journal publishes the direct
  association's canonical result for an exact capture.

## Observed results

On Linux x64 with .NET 10.0.402, all 15 cases met the matrix outcomes. The
near-parallel case retained two plausible tracks with distinct `RecordSha256`
values. The poor-clock exposure retained 200 ms astrometry, predicted timing
and track uncertainty facts. Both runs of each case produced identical canonical
extraction and assessment bytes.

The intervals are exact two-sided 95% Clopper–Pearson binomial intervals,
displayed to six decimal places. For these extreme counts, the nontrivial
endpoint is `0.025^(1/n)` for `n/n` and `1 − 0.025^(1/n)` for `0/n`.

| Outcome | Count | 95% interval |
| --- | ---: | --- |
| Optical detection recall | 14/14 | 76.836424%–100% |
| Missed detections | 0/14 | 0%–23.163576% |
| Correct single-track recall | 3/3 | 29.240177%–100% |
| Correct track by brightness stratum (moderate, saturated, faint) | 1/1 each | 2.500000%–100% each |
| False matches, all confusers | 0/6 | 0%–45.925813% |
| False matches, optical confusers | 0/5 | 0%–52.182375% |
| False matches, meteors | 0/3 | 0%–70.759823% |
| Reasoned `Unknown` | 5/5 | 47.817625%–100% |
| Ambiguity retained | 1/1 | 2.500000%–100% |
| Persistent artifact suppressed | 1/1 | 2.500000%–100% |
| Cases meeting their expected outcomes | 15/15 | 78.198064%–100% |

## Measured decision margins

The faint pair declares a 0.75 px per-star systematic error in the astrometry
estimator. The short meteor declares 2.75 px. These inputs exercise the pose
contribution with measured stellar fits above the association's 1 px envelope
floor. The other scenes use a 0.08 px budget. The envelope is the sum of the
detector half-cell, twice the verification RMS, pose, projected clock and
sampling terms, floored at 1 px. The pose term uses the fractional focal-scale
standard error of the measured fit. The orbit-error term is unknown for these
tracks.

For each evaluated alternative, `E = max(path / envelope, endpoint / (2 × envelope), length error / 0.25)`.
The path margin is `envelope − path` in pixels and the decision margin is
`1 − E`. The shipped decision requires `E ≤ 1` and an envelope of at most 8 px.
The retained geometric score is `1,000,000 / (1 + E)` rounded to an integer.
Path and endpoint values are the retained maximum residuals. The length error
is relative to the longer of the measured and predicted paths.

| Scene / catalog record | Path (px) | Endpoint (px) | Relative length error | Envelope (px) | Path margin (px) | Decision margin | Score (millionths) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Crossing / 900000101 | 0.39374122837796993 | 0.39374122837796993 | 0.003085750310614793 | 1 | 0.60625877162203 | 0.60625877162203 | 717493 |
| Crossing decoy / 900000102 | 9.656085194471851 | 9.656085194471851 | 0.0030857559259899743 | 1 | −8.656085194471851 | −8.656085194471851 | 93843 |
| Bright fade / 900000101 | 0.01621765269927494 | 0.01621765269927494 | 1.3552965907463229e-05 | 1 | 0.9837823473007251 | 0.9837823473007251 | 984041 |
| Faint boundary match / 900000101 | 1.6579895578926036 | 1.6579895578926036 | 2.8794878846240047e-06 | 1.8311099136759938 | 0.17312035578339025 | 0.09454394544555067 | 524809 |
| Spatial near miss / 900000101 | 2.0579601147692475 | 2.0579601147692475 | 2.892248303030137e-06 | 1.828317714458129 | −0.22964240031111838 | −0.12560311509051858 | 470455 |
| Short collinear meteor / 900000101 | 4.021523020994664 | 4.021523020994664 | 0.3636450121855056 | 4.873432775852119 | 0.8519097548574548 | −0.4545800487420224 | 407402 |
| Crossing meteor / 900000101 | 21.10219060002986 | 25.49453423470811 | 0.020749138312383942 | 1 | −20.10219060002986 | −20.10219060002986 | 45244 |
| Wrong-shutter meteor / 900000101 | 35.0298168479746 | 35.0298168479746 | 1.3601095962517217e-05 | 1 | −34.0298168479746 | −34.0298168479746 | 27755 |
| Aircraft-like / 900000101 | 8.99026048976919 | 8.99026048976919 | 1.3550549635404226e-05 | 1 | −7.99026048976919 | −7.99026048976919 | 100097 |
| Near-parallel / 900000102 | 0.19908370525749186 | 0.19908370525749186 | 1.3563992806122486e-05 | 1 | 0.8009162947425081 | 0.8009162947425081 | 833970 |
| Near-parallel / 900000101 | 0.22421804681336308 | 0.22421804681336308 | 1.3564274634318035e-05 | 1 | 0.7757819531866369 | 0.7757819531866369 | 816848 |

- The faint match had `E = 0.9054560545544493`, so a 0.5× cutoff would reject
  it. The near miss had `E = 1.1256031150905186`, so cutoffs from 1.5× to 8×
  would accept it. The path residual controls `E` in both cases. Removing the
  faint match's 1.1744797232541186 px pose term would return its envelope to
  the 1 px floor and reject the match.
- The short meteor's path and endpoint terms were `0.8251930837994378` and
  `0.4125965418997189`. Its length term was `1.4545800487420224`. Without the
  length term it would pass the geometric limits.
- The crossing ranked 900000101 first at 717493 and retained the rejected
  decoy 900000102 at 93843. The near-parallel scores differed by 17122, within
  the ambiguity margin of 125000.
- The faint pair measured 15.529049139837893 ADU RMS in a 32 × 32 off-streak
  patch after subtraction, at columns 304–335 and rows 216–247.

These counterfactuals use the measured assessment terms and the shipped
scoring formula.

Run the full test class with the pinned .NET SDK from the repository root.
`FrozenRawCohortHasPredeclaredPopulation` checks the full cohort's scene
membership and sample counts. Each group test checks its contribution to the
cohort outcomes and records per-scene results and group totals in the TRX.

```sh
dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
  --configuration Release \
  --filter 'TestCategory=Unit&FullyQualifiedName~CausalSatelliteHeldOutQualificationTests' \
  --logger 'console;verbosity=detailed' --logger trx
```

## Qualification boundary

`LikelySatellite` indicates geometric compatibility with the pinned track during
the shutter. A predicted crossing alone establishes no optical detection, and
`Unidentified` leaves the transient's origin open. TLE and OMM elements can age
out of the retained selection policy. Freshness and a small geometric residual
give no guarantee of physical orbit accuracy or visibility. The fade is rendered
in the pixels. The shipped capture prediction supplies unknown orbital
illumination, so the association cannot infer a shadow from the fade.

The binomial intervals describe what these counts would imply under independent
sampling. This small, deterministic cohort shares star pixels and uses a paired
boundary control, so field recall and false-match rates require independent
real-sky observations. The case tracks are fixture-authored pixel paths converted
to topocentric samples through the configured rig. They test retained prediction
contracts and measured association. Physical qualification must measure orbit
and calibration errors, and evaluate sensitivity to thresholds, clock bounds,
streak brightness, and residual backgrounds on supported cameras and skies.
#530 and its umbrella #1391 track the remaining physical qualification.
[#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530)
[#1391](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391)

#1395 tracks production frame-to-publication cadence and declared-hardware
evidence. [#1395](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)

## Slice 6 conformance

The table names Unit methods in [CausalSatelliteAssociationContract530Tests.cs][contract-tests].
The public `Assess` cases use a measured astrometric fit and an ordinary causal extraction. Their
synthetic orbital paths exercise the comparison boundary. The separate raw cohort above exercises
the detector and the retained prediction reader end to end. [Issue and acceptance criteria][issue530]

| Clause | Production behavior | Direct evidence |
| --- | --- | --- |
| 2 · Unordered geometry | `Compare` canonicalizes the measured polyline and tries both endpoint pairings. A single exposure leaves direction and angular speed unknown. | `ReversingIntegratedStreakPreservesEveryScoreResidualAndReason` reverses only the measured polyline. The entire candidate serializes identically, including the ranked scores, separation, residuals, disposition and both motion flags. |
| 2 · Brightness | The extraction owns the ADU profile and measured saturation. The prediction owns the illumination samples. The geometric scorer uses neither as a magnitude or score term. | `BrightnessProfileSaturationAndShadowNeverSupplyAMagnitudeOrScoreBonus` varies the measured profile and saturation against both steady unknown illumination and a shadow transition. Only the corresponding flags and track identity change. An absent required profile fails receipt validation. `RetainedElementPredictionRejectsOpticalDetectionAndInventedMagnitude` also checks the canonical prediction reader and writer. |
| 3 · Zero, one or many | Each measured candidate keeps its event and observation IDs. Every compared path keeps its track/record identity, plausibility, score, path, endpoint and relative-length residuals, and detector, fit, pose, clock, sampling and orbital uncertainty. Unknown physical orbit error remains null. | `EveryComparedTrackRetainsItsRankResidualsAndPins` reopens assessments with 0, 1 and 6 plausible tracks plus two decoys each, reconstructs the scores and verifies ranking under reversed track input order. It checks the fit, clock, uncertainty, snapshot, propagator and version pins, and the original extraction bytes. |
| 3 · No-match and optical detection | With qualified coverage, zero plausible tracks gives `Unidentified / NoPlausibleTrack`. Stale or missing snapshot coverage gives a reasoned `Unknown`. An unavailable prediction gives `Unavailable / PredictionUnavailable`. The association produces an interpretation of an existing observation. It has no event rejection, deletion or meteor-classification operation. | `EmptyCoverageAndUnavailableCoverageKeepDifferentOutcomesForTheSameObservation` checks zero tracks, stale elements and a missing snapshot. The existing association tests also check `Unavailable`. `PredictionAloneLeavesTheMeasuredLayerEmpty` supplies a crossing track with no extracted candidates and gets `NoCandidates`, zero optical candidates and a retained prediction pin. `MixedMeasurementQualityRetainsEveryEventAndObservation` preserves matching, unmatched and degenerate siblings and their source bytes. [Association tests][association-tests] |
| 6 · Adversarial cases and rates | The shutter interval, clipping and fit/clock eligibility gate assignment. A compatible alternative beside a clipped track can still be examined under an overall `Unknown`. An integrated streak carries no sub-exposure motion measurement. | `WrongShutterAndClippingWithholdIdentityEvenBesideACompatibleTrack` and `WeakAstrometryAndPoorClockRetainTheMeasurementAndWithholdTheMatch` cover these refusals. The rows above cover reversal, near-parallel ambiguity, stale/missing population, saturation and flare/shadow changes. `FrozenGeometryControlsQuantifyRecallFalseMatchesAndMeteorMisclassifications` scores an intersecting and a short collinear meteor against a predicted path. |
| 6 · Measured and predicted layers | The review reads measured points from the bound extraction. Predicted segments come from the separately pinned track for the same shutter and are projected through the pinned measured fit. | `RankedAmbiguityAndIndependentLayersUseOnlyTheExactExposure` toggles both review polylines independently. `RetainedSatellitePredictionAndMeasuredTrailHaveIndependentControlsAndFrozenSaveSelection` checks the shared capture controls and saved layer selection. [Review component tests][review-tests] · [Capture controls][layer-tests] · [#1393 presentation evidence][layers] |
| 6 · Bounded population | The scorer projects at most 32 tracks once per capture and compares at most 32 measured candidates with those paths. Each path admits up to 256 predicted samples and 64 measured points per comparison. | `MaximumPopulationAccountsForEveryComparisonAndRefusesTheNextTrack` reopens 32 × 32 distinct candidate/track pairs and all 1,024 residual sets. A 33rd track yields `TrackLimit` with zero comparisons and all 32 measured candidate IDs retained. The existing maximum-work Unit exercises both point limits together. [Boundary tests][association-tests] |

The frozen **geometry controls** yielded **3/3 correct single-track matches**, **0/4 confusers with any plausible match** and **0/2 meteors labeled likely satellite**. The separately scored **15-exposure raw cohort** yielded **14/14 optical streaks detected**, **3/3 correct single-track matches**, **0/6 false matches** and **0/3 meteor false matches**. The denominators and sampling limits for the raw cohort appear above. Neither fixture estimates real-sky rates. [Raw cohort tests][raw-tests]

`ShadowShortenedStreakStaysUnidentifiedAndRetainsEvidence` uses an
extracted streak that ends at the predicted shadow transition, at 50%, 80% and
90% of the shutter. The comparison still uses the full-shutter path. Each case
returns `Unidentified / NoPlausibleTrack` and retains the ranked alternative with
`IlluminationChanges` and the original raw and extraction evidence. A flare-only
streak visible for part of the shutter can fail the same geometric limits.

This separate shadow-transition control scores **0/3 correct single-track
associations** with all three measured candidates retained. Each case counts as
an association recall miss when the evaluation includes shortened streaks. The
frozen geometry and raw-cohort recall denominators keep their original
membership. The bright fade in the raw cohort spans the predicted path.

`causal-satellite-polyline-v2` retains the full ranked list within a 1 MiB assessment limit. The geometric thresholds remain `causal-satellite-compatibility-v2`. Historical polyline-v1 assessments retain their original bytes, four-alternative limit and threshold version, including when the recorded plausible count exceeded four. `HistoricalTopFourRemainByteIdenticalAndNewAssessmentsRejectLostPlausibleTracks` covers both historical threshold versions. [Scorer][scorer] · [Canonical contracts][contracts]

Read **likely satellite** as geometric compatibility during the recorded exposure. TLE/OMM element epoch and source validity limit which tracks can be compared. The retained selection policy evaluates both shutter endpoints relative to the element epoch. Offsets earlier than −24 h or later than +168 h fall outside its window, and an absolute age above 48 h is stale. A fresh record can still lack physical orbital uncertainty, and the population can omit objects. Optical visibility remains unknown. Only the pixels supply detected signal, and the operator can review the event independently of the score. Physical accuracy and full frame-to-publication cadence require separate evidence. [Selection policy][selection] · [Capture prediction contract][prediction] · [#1395 cadence qualification][cadence]

[contract-tests]: ../../tests/HVO.SkyMonitor.Processing.Tests/CausalSatelliteAssociationContract530Tests.cs
[association-tests]: ../../tests/HVO.SkyMonitor.Processing.Tests/CausalSatelliteAssociationTests.cs
[scorer]: ../../src/HVO.SkyMonitor.Processing/CausalSatelliteAssociation.cs
[contracts]: ../../src/HVO.SkyMonitor.Processing/CausalSatelliteAssociationContracts.cs
[review-tests]: ../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/TransientSatelliteReviewTests.cs
[layer-tests]: ../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/CurrentSkySatelliteTests.cs
[layers]: satellite-presentation-v1/closing-evidence-1393.md
[raw-tests]: ../../tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/CausalSatelliteHeldOutQualificationTests.cs
[selection]: ../../src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalRecordSelection.cs
[prediction]: ../../src/HVO.SkyMonitor.Processing/CaptureOrbitalPredictionContracts.cs
[issue530]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530
[cadence]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395
