# Held-out virtual sensor accuracy for #1395

This evaluation covers AC 5 and AC 6 on the ordinary VirtualSky electron-domain sensor path. It exercises Mono16 acquisition, EdgeV1 extraction, capture-time orbit prediction, causal association and the grouped SVG renderer. It qualifies a small, controlled software cohort. Physical sensitivity, measured optical calibration, installed five-second cadence, centered presentation and full-population coverage retain their own acceptance. [Issue #1395](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) · [Prior population run](satellite-cadence-1395-population.md) · [Prediction #529](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529) · [Association #530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530)

## Frozen inputs and scoring

The cohort has 14 target shutters and 28 preceding star-field captures. Each target has its own UTC shutter and test-only optical sidecar. Its nine-knot orbital paths were authored offline from retained records with Python `sgp4` 2.25 (WGS72, AFSPC mode), independent TEME-to-observer conversion with pinned Earth orientation, and the declared perspective projection. The fixture retains those paths rounded to 0.001 pixel. The earlier exploratory tracks supply model identities only. These exposures, observers, confuser paths and light curves are separate from the earlier POC, tuning and performance cohorts. Runtime SGP4 and offline SGP4 share the same physical model and retained elements.

- The camera receives anonymous charge paths and light curves. A fixed controlled-night star field and enabled shot noise enter the Virtual ASI174MM electron-domain response with each exposure. The 640 × 640 tightly packed little-endian Mono16 readout uses a W1-derived sensor response with 2.5–6° fields, seed 139506, a 1 s shutter, 5 s between starts and gain 1. The deterministic acquisition clock advances the shutter without wall-clock waiting. An empty detector star-mask catalog keeps the temporal mask fixed across the simulated static star field.
- EdgeV1 reads raw captures in order N−2, N−1, N. The predictor receives the target descriptor, rig, time inputs and an explicit one- or two-object search list. Modern scenes use the original availability cutoff. Vanguard replays the historical epoch using elements retained later and a retrospective availability cutoff. Both paths use only prior/current pixels.
- The production association consumes canonical extraction and prediction products and a capture-bound fit from synthetic centroids for the 32 input stars. The test declares 0.20 px centroid sigma, 0.85 px shared offset sigma and a 1 ms clock bound. The fitted data contain no transient positions, object IDs or light-curve labels.
- After both products return, the scorer pairs truth and extraction endpoints one-to-one in raw pixels. It takes the maximum of the two endpoint distances in either orientation and uses the smaller error. Errors at most 6 px qualify. Lowest error wins with stable truth and candidate indices breaking ties. A source without an assigned extraction is a miss. Each wrong ID, duplicate or unassigned `LikelySatellite` is a false match, including an assessment of a confuser as a satellite.
- For the confusion counts, TP means a correct catalog ID with `LikelySatellite`. FN counts every satellite without a correct ID, including a miss or a deliberate abstention. A wrong ID adds both an FN and an FP. Negative opportunities are the four confusers and the two star-only targets. Each with no false satellite ID adds a TN. All four confusers must be detected, so a missed confuser cannot satisfy the rejection gate. Negative false-match rate uses those six opportunities as its denominator. Precision divides TP by TP plus all false matches.

The exact scene parameters and source SHA-256 pins are in the fixture. The cohort hash is `0B0F91640CEC1AB71EDF7853532AC5A529C3F2ABE309F578B7188D835B98EE86`. Tests and thresholds were declared before the first scoring run, with production detection and association settings fixed. [Fixture](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/SatelliteCadenceAccuracy1395Fixture.cs) · [Test and scorer](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/SatelliteCadenceAccuracy1395Tests.cs) · [Predeclared thresholds](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7366476047)

## Acceptance and results

| Metric | Predeclared acceptance | Measured |
| --- | --- | --- |
| Optical-source recall | At least 12/14 (85.7%) | 13/14 (92.9%) |
| Missed optical detections | At most 2/14 | 1/14 (7.1%) |
| Correct-ID recall, nominal brightness and full track | At least 6/8 (75%) | 8/8 (100%) |
| Correct-ID recall, all satellite signals | Report all 10, including the two stress cases | 8/10 (80%) |
| False matches across all outputs | 0 | 0, with zero unassigned candidates |
| Negative false-match rate | 0/6 | 0/6 (0%) |
| Meteor satellite misclassification | 0/2, both crossings detected | 0/2 (0%) |
| Aircraft-like streaks | Both detected and left unidentified | 2/2 detected, both `Unidentified` |
| Horizon crossing | Detected with explicit `ClippedTrack` abstention | 1/1 detected, `Unknown/ClippedTrack` |
| Star-only targets | No candidates in either target | 0 candidates in 2/2 targets |
| Satellite match precision | 100% when a match is emitted | 8/8 (100%) |

Flux is the nominal injected charge rate in electrons/s. The flare and tumbling profiles use seven flux knots spanning 0.62–2.8 times nominal. The flashing aircraft uses three peaks at three times nominal. The two meteor paths cross the ISS prediction, with ISS optically dark in both shutters. The alternate aircraft path is offset from ephemeris and uses no flight input. Named searches establish only the retained local coverage for the listed IDs.

| Target | Satellite search | Optical class and rate | Returned tracks | Optical detections | TP | FP | FN | TN |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `iss-steady` | 25544 | Steady 220,000 | 1 | 1/1 | 1 | 0 | 0 | 0 |
| `iss-flare` | 25544 | Flare 175,000 | 1 | 1/1 | 1 | 0 | 0 | 0 |
| `starlink-close` | 56838, 65283 | Steady 180,000 each | 2 | 2/2 | 2 | 0 | 0 | 0 |
| `starlink-separated` | 56838, 65283 | Steady 235,000 each | 2 | 2/2 | 2 | 0 | 0 | 0 |
| `rocket-body` | 25160 | Tumbling 130,000 | 1 | 1/1 | 1 | 0 | 0 | 0 |
| `vanguard-epoch` | 00005 | Historical steady 155,000 | 1 | 1/1 | 1 | 0 | 0 | 0 |
| `iss-faint` | 25544 | Below-floor 15 | 1 | 0/1 | 0 | 0 | 1 | 0 |
| `iss-horizon` | 25544 | Geometric horizon crossing 150,000 | 1 | 1/1 | 0 | 0 | 1 | 0 |
| `meteor-transverse` | 25544 | Transverse meteor 1,850,000 | 1 | 1/1 | 0 | 0 | 0 | 1 |
| `meteor-oblique` | 25544 | Oblique meteor 1,850,000 | 1 | 1/1 | 0 | 0 | 0 | 1 |
| `aircraft-pulses` | 25544 | Flashing aircraft-like 170,000 | 1 | 1/1 | 0 | 0 | 0 | 1 |
| `aircraft-offset` | 25544 | Off-ephemeris aircraft-like 190,000 | 1 | 1/1 | 0 | 0 | 0 | 1 |
| `stars-with-prediction` | 25544 | Star-only | 1 | 0/0 | 0 | 0 | 0 | 1 |
| `stars-without-track` | 25544 | Star-only, target out of the field | 0 | 0/0 | 0 | 0 | 0 | 1 |
| **Total** | | | **15** | **13/14** | **8** | **0** | **2** | **6** |

Two-sided 95% Wilson intervals are 68.5%–98.7% for optical recall, 67.6%–100.0% for nominal ID recall, 49.0%–94.3% for all-satellite ID recall, 0.0%–39.0% for negative false-match rate and 0.0%–65.8% for meteor misclassification. The nominal precision interval is 67.6%–100.0%. The selected cases and common sensor and orbit models limit inference about field prevalence or physical sensitivity.

The mutation checks remove the faint charge from a copy of the frozen manifest and verify that its fingerprint changes. They also assign a false satellite ID to the measured representative meteor after association and verify that the same scoring gate rejects it. A stricter optical threshold likewise fails on the same results.

## Fixture correction before final qualification

The first scored fixture used the opposite horizontal parity in the offline telescope projection. It found 13/14 signals and gave zero false matches, with 0/8 correct nominal IDs. The steady ISS reference began at (277.62, 337.15), while the configured and independently fitted production projections both began at (362.15, 337.10). The correction reflected the orbital and crossing paths about x=320. It preserved every y coordinate, all brightness/threshold settings and both independent aircraft paths. Earlier setup attempts stopped at the pose eligibility or fit checks. The corrected manifest was frozen before replay, and the table above reports that revision. [Issue discussion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)

## Reproduce and verify the representative artifacts

The first meteor crossing supplies four artifacts. The PGM keeps every Mono16 code in big-endian P5 format with no contrast stretch. The two SVG layers and the combined SVG share the raw pixel coordinate system. The Unit test checks the dimensions, every PGM sample, nonempty layer geometry and identical layer contents in the single-layer and combined SVGs. It captures and renders the exposure twice and compares all bytes with the committed checksum manifest before allowing export.

Measured with SDK 10.0.402, .NET runtime 10.0.15, Ubuntu 24.04.5 LTS, Linux 6.8.0-151-generic x86_64, 16 logical CPUs on an Intel Core i9-14900K, and 23 GiB of RAM available to the host and ext4 worktree storage. The Release run uses Docker-disabled Unit selection. Run from the checkout root, where the retained historical inputs are available.

```bash
set -euo pipefail
export TMPDIR="$(mktemp -d /tmp/aXXXXXX)"
chmod 0700 "$TMPDIR"
export MSBUILDDISABLENODEREUSE=1 DOCKER_HOST=unix:///tmp/hvo-no-docker.sock
test "$(dotnet --version)" = 10.0.402
gate=/tmp/hvo-heavy-gate.lock
project=tests/HVO.SkyMonitor.CameraAgent.Tests
export HVO_1395_ACCURACY_EXPORT="$TMPDIR/artifacts"
mkdir "$HVO_1395_ACCURACY_EXPORT"
flock --close "$gate" dotnet restore HVO.SkyMonitor.v9.slnx
flock --close "$gate" dotnet build HVO.SkyMonitor.v9.slnx --no-restore -c Release -warnaserror
flock --close "$gate" dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Unit&Area=Capture.Processing&Qualification=SatelliteCadenceAccuracy' \
  --results-directory "$TMPDIR" --logger 'trx;LogFileName=accuracy.trx'
(
  cd "$HVO_1395_ACCURACY_EXPORT"
  sha256sum --check <<'SHA256SUMS'
dc3264f7c2a315789618f7da6c8106062c91b9dc04343ee2ac34062e88263440  raw.pgm
0fa5c5edb156bd54b21a8cadc53822c1bac34649b8a2324047ded14fa7417e98  detection.svg
4962c1bb6711de89e02d0351b76c1fa480c2c9514c64c5503220f46d80b822b3  prediction.svg
707caf13a3ac6e95b30585d9468dfc434ee5b905b48f1c5c3be87e0dcee0e7a1  combined.svg
SHA256SUMS
)
```

The four outputs are in `$HVO_1395_ACCURACY_EXPORT`. Open `combined.svg` over the PGM at its native dimensions to inspect the crossing. The same filter runs the full accuracy gate without exporting when the environment variable is omitted.

## Local validation

The local selection covers the three accuracy Unit tests and the connection-pool contracts across the active solution, the Release warning-clean build, scoped formatting, the test-category audit and self-tests, all four CI-control guards, docs inventory, operations docs, changelog and whitespace checks. The test writes its TRX outside the worktree. The target uses **Development v1 / Preflight** and **Development v1 / Build and Unit**. The replay checks output identity in memory and via file readback. Installed custody, restart, overload and throughput are covered by the separate cadence work. [Installed Silo measurements](satellite-cadence-1395-installed.md)
