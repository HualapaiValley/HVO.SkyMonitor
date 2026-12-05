# Held-out virtual sensor accuracy for #1395

This evaluation covers AC 5 and AC 6 on the ordinary VirtualSky electron-domain sensor path. It exercises Mono16 acquisition, EdgeV1 extraction, capture-time orbit prediction, causal association and the grouped SVG renderer. It qualifies a small, controlled software cohort. Physical sensitivity, measured optical calibration, installed five-second cadence, centered presentation and full-population coverage retain their own acceptance. [Issue #1395](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) · [Prior population run](satellite-cadence-1395-population.md) · [Prediction #529](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529) · [Association #530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530)

## Frozen inputs and scoring

The cohort has 14 target shutters and 28 preceding star-field captures. Each target has its own UTC shutter and test-only optical sidecar. Its nine-knot orbital paths were authored offline from retained records with Python `sgp4` 2.25 (WGS72, AFSPC mode), an independent TEME-to-observer conversion using pinned UT1−UTC and polar motion, and the declared perspective projection. The positions are geometric and omit light-time and atmospheric refraction. The fixture retains those paths rounded to 0.001 pixel. The optical inputs were authored separately from tuning and performance scenes. Runtime and offline SGP4 share the same physical model and retained elements. The `starlink-separated` shutter at 04:00:03Z falls inside the #529 exploratory POC window of 04:00:00–04:00:25Z and uses the same two Starlink elements with a different observer site and optics. [#529 virtual-camera POC](orbital-prediction-v1/virtual-camera.md)

- The camera receives anonymous charge paths and light curves. A fixed controlled-night star field and enabled shot noise enter the Virtual ASI174MM electron-domain response with each exposure. The 640 × 640 tightly packed little-endian Mono16 readout uses a W1-derived sensor response with 2.5–6° fields, seed 139506, a 1 s shutter, 5 s between starts and gain 1. The deterministic acquisition clock advances the shutter without wall-clock waiting. An empty detector star-mask catalog keeps the temporal mask fixed across the simulated static star field.
- EdgeV1 reads raw captures in order N−2, N−1, N. The predictor receives the target descriptor, rig, time inputs and an explicit one- or two-object search list. Modern scenes use the original availability cutoff. Vanguard replays the historical epoch using elements retained later and a retrospective availability cutoff. Both paths use only prior/current pixels.
- The production association consumes canonical extraction and prediction products and a capture-bound fit from synthetic centroids for the 32 input stars. The test declares 0.20 px centroid sigma, 0.85 px shared offset sigma and a 1 ms clock bound. The fitted data contain no transient positions, object IDs or light-curve labels.
- After both products return, the scorer pairs truth and extraction endpoints one-to-one in raw pixels. It takes the maximum of the two endpoint distances in either orientation and uses the smaller error. Errors at most 6 px qualify. Lowest error wins with stable truth and candidate indices breaking ties. A source without an assigned extraction is a miss. Each wrong ID, duplicate or unassigned `LikelySatellite` is a false match, including an assessment of a confuser as a satellite.
- For the confusion counts, TP means a correct catalog ID with `LikelySatellite`. FN counts every satellite without a correct ID, including a miss or a deliberate abstention. A wrong ID adds both an FN and an FP. Negative opportunities are the four confusers and the two star-only targets. Each with no false satellite ID adds a TN. All four confusers must be detected, so a missed confuser cannot satisfy the rejection gate. Negative false-match rate uses those six opportunities as its denominator. Precision divides TP by TP plus all false matches.

The production estimator withholds astrometric uncertainty for exposures longer than one second. The 1 s shutter and narrow fields let the evaluation exercise causal association on tracks with qualified covariance. The results apply to that setup, and accuracy at 5 s or 20 s exposures requires separate evaluation. [Exposure eligibility](../../src/HVO.SkyMonitor.Astronomy/Astrometry/AstrometricUncertainty.cs#L282-L285)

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

Flux is the nominal injected charge rate in electrons/s. The flare and tumbling profiles use seven flux knots spanning 0.62–2.8 times nominal. The flashing aircraft uses three peaks at three times nominal. The 15 electrons/s faint source is a below-floor control, well below the empirical detection floor for this setup. The two meteor paths cross the ISS prediction, with ISS optically dark in both shutters. The alternate aircraft path is offset from ephemeris and uses no flight input. Named searches establish only the retained local coverage for the listed IDs.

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

The meteor path residuals span roughly 7.5–10 times the association matching tolerance, and the aircraft path residuals span roughly 37–45 times that tolerance. The two Starlink tracks in each paired scene are separated by at least 150 px. Near-boundary confusers are follow-up work for the next held-out cohort (v2).

The mutation checks remove the faint charge from a copy of the frozen manifest and verify that its fingerprint changes. They also assign a false satellite ID to the measured representative meteor after association and verify that the same scoring gate rejects it. A stricter optical threshold likewise fails on the same results.

## Freeze history

| Cohort SHA-256 | Recorded change or result |
| --- | --- |
| `787440BBDFB9A82666F6E266095862AB4493BF50AB0BA4C316CBC01C8C668D72` | Initial holdout frozen before detector and association evaluation. |
| `9A228B09B9C192E7FB32750BAE75841264F73E35CB71FB2B8A82CCC2D803341B` | Orbit-query validation required a sample step of at most 1 s. The fixture adopted that step before the first association result. |
| `8A3F063084FBF7D5C65C183A9A331C57AA89C8B0498E5983C6235F0FBF63F147` | The 24 s exposure setup yielded no associations because it was ineligible for covariance. The freeze moved to 1 s shutters with independently resampled narrow-field paths. |
| `29788C3086AB20D009EAAECB49360DBFC728C80A882BD5C8012827BBB102957B` | Deterministic stellar jitter resolved a blind-fit alias in the regular grid. The first scored replay detected 13/14 signals with 0/8 nominal correct IDs and zero false matches. |
| `0B0F91640CEC1AB71EDF7853532AC5A529C3F2ABE309F578B7188D835B98EE86` | The parity correction was frozen before the final replay reported above. |

The first scored fixture used the opposite horizontal parity in the offline telescope projection. The steady ISS reference began at (277.62, 337.15), while the configured and independently fitted production projections both began at (362.15, 337.10). The correction reflected the orbital and crossing paths about x=320. It preserved every y coordinate, both independent aircraft paths, and all brightness settings and acceptance thresholds. [Freeze and correction discussion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7366633047)

## Reproduce and verify the representative artifacts

The first meteor crossing supplies four artifacts. The PGM keeps every Mono16 code in big-endian P5 format with no contrast stretch. The two SVG layers and the combined SVG share the raw pixel coordinate system. The Unit test checks the view box, exact layer and element counts, canonical layer identities, and identical layer contents in the single-layer and combined SVGs. It checks the measured meteor endpoints against the injected trail within 0.5 px, the ISS prediction endpoints against the reference within 0.01 px, and the crossing in the rendered geometry.

The test captures and renders the exposure twice and compares all four files byte-for-byte on the same host and runtime. It also compares every exported file byte-for-byte with its in-memory source. The PGM has a single cross-platform SHA-256 requirement. The SVG digests below record the observed outputs on each platform.

The two platforms emitted identical SVG element and attribute order, measured geometry, and rounded ISS line and marker coordinates. Native SkiaSharp emitted different caption glyph outlines from the same embedded fonts. That changed the measured SVG even though its extraction and canonical payload bytes matched. The predicted SVG also embeds identities derived from the full-precision orbital product and presentation payload. An ISS sample X coordinate, for example, was `297.08325861845645` px on Linux and `297.08325861849465` px on macOS. The roughly `3.82e-11` px difference changes the hashed payload while both values produce the same printed SVG coordinate. The combined SVG contains both layers and their identities.

| Artifact | Linux x64 SHA-256 | macOS ARM64 SHA-256 |
| --- | --- | --- |
| `raw.pgm` | `dc3264f7c2a315789618f7da6c8106062c91b9dc04343ee2ac34062e88263440` | `dc3264f7c2a315789618f7da6c8106062c91b9dc04343ee2ac34062e88263440` |
| `detection.svg` | `0fa5c5edb156bd54b21a8cadc53822c1bac34649b8a2324047ded14fa7417e98` | `1fc8721117aeac8354f0a7cdab0a265f2537cedf7d98d2fcf0fbab3f214ca87f` |
| `prediction.svg` | `4962c1bb6711de89e02d0351b76c1fa480c2c9514c64c5503220f46d80b822b3` | `f8a55e390777e332d42cfb8033a1f2f7e6291f15b014c002649106e6b5189fc1` |
| `combined.svg` | `707caf13a3ac6e95b30585d9468dfc434ee5b905b48f1c5c3be87e0dcee0e7a1` | `416b3136ff5e87614d7d865c034165da5c0793c797c594b068e01f80b3aff0ce` |

The reference replays used SDK 10.0.402 and .NET runtime 10.0.15 on Ubuntu 24.04.5 LTS x64 and macOS 27.0.1 ARM64. The Release run uses Docker-disabled Unit selection. Run from the checkout root, where the retained historical inputs are available.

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
native=()
if [[ "$(uname -s)" == Darwin && "$(uname -m)" == arm64 ]]; then
  packages="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
  native=(env "DYLD_LIBRARY_PATH=$packages/skiasharp.nativeassets.macos/4.158.0/runtimes/osx/native")
fi
flock --close "$gate" "${native[@]}" dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Unit&Area=Capture.Processing&Qualification=SatelliteCadenceAccuracy' \
  --results-directory "$TMPDIR" --logger 'trx;LogFileName=accuracy.trx'
(
  cd "$HVO_1395_ACCURACY_EXPORT"
  checksum=(sha256sum)
  if ! command -v sha256sum >/dev/null; then
    checksum=(shasum -a 256)
  fi
  "${checksum[@]}" --check <<'SHA256SUMS'
dc3264f7c2a315789618f7da6c8106062c91b9dc04343ee2ac34062e88263440  raw.pgm
SHA256SUMS
  "${checksum[@]}" detection.svg prediction.svg combined.svg
)
```

The four outputs are in `$HVO_1395_ACCURACY_EXPORT`. Open `combined.svg` over the PGM at its native dimensions to inspect the crossing. The same filter runs the full accuracy gate without exporting when the environment variable is omitted.

The astrometric estimator derives the published standard errors from the same pose that evidence validation reconstructs. This keeps common-mode covariance summaries consistent through the pose round trip in the narrow-field `starlink-close` case. [Estimator](../../src/HVO.SkyMonitor.Astronomy/Astrometry/AstrometricUncertainty.cs)

## Local validation

The local selection covers the three accuracy Unit tests and the connection-pool contracts across the active solution, the Release warning-clean build, scoped formatting, the test-category audit and self-tests, all four CI-control guards, docs inventory, operations docs, changelog and whitespace checks. The test writes its TRX outside the worktree. The target uses **Development v1 / Preflight** and **Development v1 / Build and Unit**. The replay checks output identity in memory and via file readback. Installed custody, restart, overload and throughput are covered by the separate cadence work. [Installed Silo measurements](satellite-cadence-1395-installed.md)
