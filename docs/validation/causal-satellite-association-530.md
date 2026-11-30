# Held-out causal satellite association (#530 Slice 3)

This cohort exercises Slice 1 from synthetic raw sensor bytes through CameraAgent's
ordinary causal detector and the shipped satellite association. The 12 target
exposures and scoring rules below were fixed before running the cohort. The
orbital lines, target pixels, and truth labels were defined independently of the
detector output. The cases use a generated stellar field and synthetic orbital
records and tracks. The earlier nominal replay was exploratory and contributes
no evaluation images, tracks, or thresholds.
[Nominal replay evidence](satellite-nominal-evaluation-v1/README.md#actual-raw-replay)

## Raw inputs and knowledge cutoff

Each case has a one-second 512 × 512 little-endian Mono16 exposure starting
at 2026-10-22 00:00:00 UTC. Two earlier exposures start five and ten seconds
before it. They share a stationary stellar field and seeded sensor noise.
Streaks are added to the target sensor samples. The hot-pixel case repeats the same bright pixel in
all three frames. The regular CameraAgent input conversion, masks, causal
background, and EdgeV1 extraction produce the evidence to be scored. The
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
| Crossing | Moderate oblique streak and a slightly offset predicted crossing in the same shutter | One `LikelySatellite` with exact capture, exposure, snapshot, track, and record provenance |
| Bright shadow-like fade | Bright streak with a saturated section and a fading tail, paired with a reversed time-ordered track | One `LikelySatellite` with measured saturation, and unknown direction, angular speed and orbital illumination |
| Crossing meteor | Moderate vertical streak intersects the prediction at a different angle | One `Unidentified` with zero plausible tracks |
| Wrong-shutter meteor | Moderate streak lies on the same line as a prediction that crossed it one shutter earlier | One `Unidentified` with zero plausible tracks over the target shutter |
| Aircraft-like streak | Brightness-modulated, parallel streak more than eight pixels from the prediction | One `Unidentified` with zero plausible tracks |
| Persistent hot pixel | A stationary bright pixel inside the prediction corridor | `NoCandidates` with zero candidates from the causal detector |
| Near-parallel pair | Moderate streak with two individually plausible, near-parallel tracks | One `Ambiguous` with both ranked track and record identities |
| Stale elements | Crossing pixels with a 72-hour-old element epoch | One retained `Unknown` with `StaleSnapshot` |
| Missing snapshot | Crossing pixels with an unavailable snapshot | One retained `Unknown` with `MissingSnapshot` |
| Weak geometry | Crossing pixels with too few fitting stars for a qualified uncertainty envelope | One retained `Unknown` with `UnqualifiedAstrometry` |
| Poor clock | Crossing pixels with a reported 200 ms clock error bound | One retained `Unknown` with `ClockUnqualified` |
| Clipped track | Crossing pixels with an orbital path that leaves the image aperture during the shutter | One retained `Unknown` with `ClippedTrack` |

## Scoring and pass criteria

- **Detection recall** counts the 11 injected optical streaks with a measured
  candidate. Require 11/11, or a missed-detection rate of 0/11. The persistent
  sensor artifact is a negative control for detection.
- **Unambiguous association recall** counts correctly matched track identities
  out of the two single-satellite scenes with eligible coverage. Require 2/2
  across the moderate and saturated brightness strata.
- **False-match rate** counts any plausible satellite alternative on any of
  the four confuser exposures, including the no-candidate hot-pixel control.
  Require 0/4, and 0/2 on the meteor subset. Require all three optical confusers
  to be detected so an extraction miss cannot improve this score.
- **Inconclusive handling** requires 5/5 adverse-coverage cases to retain their
  event, candidate and observation identities with the specified `Unknown`
  reason and zero plausible tracks. The ambiguous case is scored independently
  and must retain both plausible alternatives.
- **Repeatability and work bound** require identical canonical extraction and
  assessment bytes on repeat. Each case presents at most two tracks with three
  samples per track. A 30-second timeout bounds the complete Unit cohort and a
  generous two-second guard covers the repeated in-memory association calls.
  The coordinator check verifies that its journal publishes the direct
  association's canonical result for an exact capture.

## Observed results

All 12 cases met the matrix outcomes. The detector found 11/11 optical
streaks, with zero missed detections and zero candidates for the persistent
sensor artifact. The correct-track recall was 2/2 with 0/4 false matches,
including 0/2 on meteors. All five adverse cases remained `Unknown` with
the specified reason. The near-parallel case retained two plausible tracks
with distinct selected records. Both runs of each case produced identical
canonical extraction and assessment bytes.

Run the cohort with the pinned .NET SDK from the repository root. MSTest
writes each case's outcome and the aggregate counts to the TRX.

```sh
dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
  --configuration Release \
  --filter 'TestCategory=Unit&FullyQualifiedName~CausalSatelliteHeldOutQualificationTests' \
  --logger trx
```

## Qualification boundary

`LikelySatellite` indicates geometric compatibility with the pinned track during
the shutter. A predicted crossing alone establishes no optical detection, and
`Unidentified` leaves the transient's origin open. TLE and OMM elements can age
out of the retained selection policy. Freshness and a small geometric residual
give no guarantee of physical orbit accuracy or visibility. The fade is rendered
in the pixels. The shipped capture prediction supplies unknown orbital
illumination, so the association cannot infer a shadow from the fade.

The case counts describe a small deterministic cohort with shared control
pixels. A single outcome moves the two-case recall by 50 percentage points
and the four-case false-match rate by 25 points. These rates do not estimate
real-sky sampling uncertainty or the field false-positive rate.
Both #530 and its umbrella #1391 remain open. Physical-camera and real-sky
qualification and the Slice 2 operator UI remain outside this branch.
[#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530)
[#1391](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391)

#1395 tracks production frame-to-publication cadence and declared-hardware
evidence. [#1395](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)
