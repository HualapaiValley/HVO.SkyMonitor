# Satellite cadence with a representative orbital population · #1395 Slice 4

On the M5 Max W1 run, **all 26 terminal statuses in each arm were readable before the next actual completed image**, for zero wall-clock timing misses. The baseline published **24/26 complete causal results**. The enabled arm published **12/26 complete causal results** for named targets, the workload’s completeness ceiling on any hardware with these inputs and caps.

Ten enabled exposures produced the intended explicit incomplete result for deliberately degraded inputs (two each of `Stale`, `Missing`, `PoorClock`, `PoorGeometry` and `Clipping`). The four full-catalog exposures exceeded the capture recipe’s **32-track cap**. Exposures 5 and 18 also exceeded the detector’s **32-candidate cap**. The full survey found 1,379–1,403 visible tracks per active exposure.

## Workload and publication contract

Both arms use the same Release executable, the full W1 ASI174 Mono16 profile (1936 × 1216, 3,872-byte stride, 4,708,352 bytes per frame), gain 1, a one-second shutter and a five-second start interval. Two warm-up captures supply the causal detector with N−2 and N−1. Two cycles of 13 exposures follow. An independently captured sentinel closes the last deadline. The camera renders fixed-sequence charge in the electron-domain sensor, with seed 2025, a controlled night and a local 560-star catalog. The optical and orbital fixture seed is 139504. Each arm schedules 140 seconds from the first warm-up to the sentinel, including 130 seconds of measured arrivals. The synthetic observing site is beneath the retained ISS pass at 13:03:42.287674 UTC, at 47.4527207341° N, 126.1184162231° W and 50 m elevation. [W1 profile](../../src/HVO.SkyMonitor.CameraAgent/virtual-asi174.full.json) · [Original issue and acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)

The catalog contains 16,754 unique objects, the size of the retained #527 active-group scale sample. Six records preserve the orbital fields of the #529 cohort, including ISS (25544), two Starlinks and CELESTIS-02 & TAURUS R/B (25160). The generator adds a 48-member synthetic Starlink train with 0.23° phase spacing, then fills the catalog with deterministic Starlink, polar and mid-inclination LEO, MEO and GEO orbits. The local GP CSV parser and normalizer build the snapshot before acquisition. A separate frozen Vanguard 1 (00005) verification snapshot supplies the inactive, expired-record case. Its 2000 epoch and independent provenance are retained. The synthetic active rows carry no asserted operational status or brightness. [Population generator](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/SatellitePopulationFixture.cs) · [Retained six-object cohort](../../tests/fixtures/orbital-prediction-v1/virtual-camera/snapshots/six-facts/manifest.json) · [Vanguard source](../../tests/fixtures/orbital-prediction-v1/virtual-camera/historical-status-context.json)

On every enabled exposure with active elements, including warm-up, the shutter solver visits the entire catalog in batches of 128. The stale and missing exposures per cycle replace the active input with the historical or missing snapshot. On the four crowded exposures the capture recipe also requests all 48 train members under its 32-track limit. The report records survey visits, propagation evaluations, visible tracks, clipped tracks, incomplete batches and the bounded recipe result separately. The two clipping exposures request ISS and a predeclared descending horizon crossing, first 806824 and then 800924. Only the in-frame part of the crossing contributes charge to the sensor. The other rows use explicitly named targets from the same prepared snapshot, or the specified fault input. The 12-member train tests simultaneous association within the cap. Forty optical train members exercise the detector’s separate 32-candidate cap on the crowded exposures. Acquisition, catalog preparation and all frame processing use local inputs.

Timing starts when VirtualSky returns the completed pixel buffer. Each arm hashes and publishes the exact raw bytes and descriptor through the local atomic file publisher. A separate worker reopens the three checksummed sources, normalizes the target, and runs the causal detector. The baseline endpoint is readback of its extraction and detector receipt. The enabled endpoint also requires the capture-bound prediction, assessment when candidates exist, grouped SVG when complete, and final local status readback. The pose comes from a separate synthetic stellar fit for the exact capture. The worker receives the checksummed raw bytes and descriptors and a reconstruction configuration with the camera’s optical scenario removed. Production detection and association receive no optical labels. The detector uses the empty star-mask catalog from Slice 1. All 560 catalog stars are available to the virtual camera and its rendered stellar background enters the detector as pixels. The independent scorer opens the test-only truth sidecar after both arms finish. [Processing and readback](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/SatellitePopulationProcessing.cs) · [Optics and scoring](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/SatellitePopulationScene.cs)

The fixture’s on-time complete count requires a complete result retrievable **before the next actual completed image**. Late complete, incomplete, dropped and missing results each miss that criterion. The timing measurement records when the terminal status, including an explicit incomplete result, becomes readable. The bounded dispatch queue holds four descriptors and preserves the raw on overflow. Samples every 100 ms and at admission and completion distinguish work waiting for the worker from all admitted, unsettled work. The drain limit is 45 s, and the sampled process working-set budget is 4 GiB. This fixture publishes causal products only. Centered N−2…N+2 timing and actual contributor counts are measured independently in the earlier slices. [Cadence harness](satellite-cadence-1395.md) · [Installed publication](satellite-cadence-1395-installed.md) · [Contention and recovery](satellite-cadence-1395-contention.md)

## Measured W1 cadence

| Measurement | Satellite work disabled | Satellite work enabled |
| --- | ---: | ---: |
| Terminal statuses read before next arrival | 26 / 26 | 26 / 26 |
| Complete causal results | 24 / 26 | 12 / 26 |
| Explicit incomplete results | 2 / 26 | 14 / 26 |
| Inter-arrival range, ms | 4,957.2–5,022.8 | 4,978.3–5,019.3 |
| Device readout after the 1,000 ms shutter, ms | 53.1–126.0 | 54.5–83.9 |
| Complete result p50 / p95 / max, ms (n) | 315.8 / 394.2 / 422.6 (24) | 837.7 / — / 962.5 (12) |
| Any terminal status p50 / p95 / max, ms (n) | 314.4 / 394.2 / 422.6 (26) | 830.6 / 894.5 / 962.5 (26) |
| Arrivals / complete publications per second during capture | 0.2001 / 0.1847 | 0.2000 / 0.0923 |
| Complete publications/s including drain | 0.1847 | 0.0923 |
| Process CPU, s | 13.34 | 25.54 |
| Managed allocations, GiB | 2.036 | 31.496 |
| Peak sampled working set, MiB | 431.6 | 451.7 |
| Logical read / write operations | 210 / 104 | 298 / 192 |
| Logical read / write, MiB | 364.59 / 126.45 | 367.18 / 129.05 |
| Awaiting raw admission, sampled peak frames / oldest ms | 1 / 0.043 | 1 / 0.029 |
| Queued for worker, sampled peak frames / oldest ms | 1 / 0.0103 | 1 / 0.0067 |
| Admitted and unsettled, including active work, peak frames / oldest ms | 1 / 361.2 | 1 / 903.7 |
| Frame available to raw admission, p50 / max ms | 12.23 / 14.13 | 11.97 / 13.64 |
| Raw admission to worker start, p50 / max ms | 0.052 / 0.073 | 0.043 / 0.062 |
| Drain after sentinel, ms / remaining work | 3.1 / 0 | 0.5 / 0 |

Latency distributions use nearest-rank observations. P95 requires at least 20 observations in that distribution and p99 requires 100. Neither arm has enough observations for p99. A dash denotes insufficient observations. The admission and worker-start stamps capture short waits between backlog samples. The successive shutters share background frames, so the percentiles describe this run. The terminal-status distribution includes the time to read explicit incomplete results. Process totals cover warm-up through drain, with the prepared catalog resident in both arms. The baseline ran first in the same process, so the comparison includes JIT and cache effects. Logical I/O counts fixture payload operations. Physical disk traffic, kernel buffers and native allocations were uninstrumented.

### Per-exposure deadlines

All times are milliseconds from completed-image availability. The gap is the measured interval to the next completed frame in that arm. A dash in a complete-result column means the required product was withheld. The baseline withheld its required result on the two exposures that exceeded the detector candidate cap. The enabled status column includes explicit incomplete readbacks.

| Exposure | Scene | Off gap | Off complete | On gap | On complete | On status | Enabled disposition |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | --- |
| 3 | Zenith | 4,957.2 | 394.2 | 4,978.3 | 962.5 | 962.5 | `complete` |
| 4 | Population | 4,985.1 | 341.9 | 5,004.6 | — | 893.6 | `population-incomplete` |
| 5 | Population | 5,018.9 | — | 5,007.9 | — | 831.1 | `transient-extraction.candidate-limit` |
| 6 | Train | 4,986.2 | 304.9 | 4,998.6 | 894.5 | 894.5 | `complete` |
| 7 | MeteorCrossing | 5,003.8 | 303.2 | 5,001.6 | 837.7 | 837.7 | `complete` |
| 8 | Aircraft | 4,993.6 | 300.0 | 4,996.9 | 840.3 | 840.3 | `complete` |
| 9 | Empty | 4,997.3 | 422.6 | 4,998.7 | 816.2 | 816.2 | `complete` |
| 10 | Stale | 5,002.9 | 332.7 | 4,994.3 | — | 341.2 | `StaleSnapshot` |
| 11 | Missing | 5,005.6 | 318.9 | 4,989.2 | — | 340.8 | `NoActiveSnapshot` |
| 12 | PoorClock | 4,990.7 | 317.9 | 5,019.3 | — | 834.2 | `ClockUnqualified` |
| 13 | Clipping | 4,985.2 | 323.3 | 4,998.6 | — | 834.5 | `ClippedTrack` |
| 14 | PoorGeometry | 5,022.8 | 330.2 | 5,001.6 | — | 824.2 | `UnqualifiedAstrometry` |
| 15 | Faint | 4,999.5 | 311.3 | 4,998.7 | 830.6 | 830.6 | `complete` |
| 16 | Zenith | 4,991.1 | 316.3 | 5,001.3 | 840.8 | 840.8 | `complete` |
| 17 | Population | 5,002.7 | 324.4 | 5,000.3 | — | 876.8 | `population-incomplete` |
| 18 | Population | 5,002.2 | — | 4,982.5 | — | 811.7 | `transient-extraction.candidate-limit` |
| 19 | Train | 4,994.5 | 316.5 | 5,014.6 | 857.9 | 857.9 | `complete` |
| 20 | MeteorCrossing | 4,998.3 | 313.1 | 4,997.8 | 826.2 | 826.2 | `complete` |
| 21 | Aircraft | 4,999.7 | 312.0 | 5,002.1 | 835.3 | 835.3 | `complete` |
| 22 | Empty | 5,008.2 | 311.3 | 4,993.4 | 853.7 | 853.7 | `complete` |
| 23 | Stale | 5,000.8 | 316.0 | 4,997.7 | — | 338.1 | `StaleSnapshot` |
| 24 | Missing | 4,982.2 | 311.4 | 5,008.9 | — | 341.1 | `NoActiveSnapshot` |
| 25 | PoorClock | 5,010.0 | 309.6 | 5,000.0 | — | 818.5 | `ClockUnqualified` |
| 26 | Clipping | 5,006.4 | 315.8 | 4,996.4 | — | 822.7 | `ClippedTrack` |
| 27 | PoorGeometry | 5,000.9 | 314.4 | 5,002.1 | — | 822.1 | `UnqualifiedAstrometry` |
| 28 | Faint | 4,978.9 | 305.8 | 4,992.9 | 807.4 | 807.4 | `complete` |

### Full population and fault behavior

All 22 measured exposures with active elements visited 16,754 distinct objects apiece, for 368,588 object visits. On measured exposure 5, one batch reported `IncompleteInterval`, and its full-catalog result was withheld. Two batches also reported that reason during the second warm-up. The historical and missing exposures each supply their own input. Successful named-target overlays cover the objects in their capture plan.

| Exposure | Survey probes | Visible / clipped tracks | Capture objects evaluated / requested | Returned tracks | Extracted candidates |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 4 | 320,885 | 1,394 / 5 | 33 / 48 | 32 | 31 |
| 5 | 319,584 | 1,389 / 2 | 33 / 48 | 32 | 0 (cap exceeded) |
| 13 | 320,058 | 1,401 / 3 | 2 / 2 | 2 | 2 |
| 17 | 318,452 | 1,394 / 0 | 33 / 48 | 32 | 24 |
| 18 | 322,714 | 1,392 / 2 | 33 / 48 | 32 | 0 (cap exceeded) |
| 26 | 318,994 | 1,382 / 1 | 2 / 2 | 2 | 2 |

The first ISS exposure reached 89.9997° altitude and 0.983°/s. Both clipped targets crossed the geometric horizon during the one-second shutter. Their optical segments ended 0.589 s and 0.923 s into the two exposures. The predictor retained the segment boundaries and the association reported `ClippedTrack`. The Unit crop independently cuts the near-zenith ISS track at a sensor boundary.

The 0.5 s clock-error bound exceeds the association limit of 0.05 s and produced `ClockUnqualified`. Withholding centroid covariance from an otherwise fitted pose produced `centroid-covariance-missing` and `UnqualifiedAstrometry`. The expired Vanguard elements produced `StaleSnapshot`. The missing current snapshot produced `NoActiveSnapshot` at prediction and `MissingSnapshot` at association. Both orbital-input faults returned zero tracks. Every incomplete exposure preserved its raw buffer and withheld the complete overlay.

## Synthetic confuser and detection results

| Two exposures per scene except four crowded | Injected | Detected | Missed detections | True satellites | Correct ID | Missed satellite matches | False satellite matches | Unassigned extractions |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Zenith | 2 | 2 | 0 | 2 | 0 | 2 | 0 | 0 |
| Population | 160 | 52 | 108 | 160 | 0 | 160 | 0 | 3 |
| Train | 24 | 24 | 0 | 24 | 8 | 16 | 0 | 0 |
| MeteorCrossing | 2 | 2 | 0 | 0 | 0 | 0 | 0 | 0 |
| Aircraft | 2 | 2 | 0 | 0 | 0 | 0 | 0 | 0 |
| Empty | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 |
| Stale | 2 | 2 | 0 | 2 | 0 | 2 | 0 | 0 |
| Missing | 2 | 2 | 0 | 2 | 0 | 2 | 0 | 0 |
| PoorClock | 2 | 2 | 0 | 2 | 0 | 2 | 0 | 0 |
| Clipping | 4 | 4 | 0 | 4 | 0 | 4 | 0 | 0 |
| PoorGeometry | 2 | 2 | 0 | 2 | 0 | 2 | 0 | 0 |
| Faint | 2 | 0 | 2 | 2 | 0 | 2 | 0 | 0 |
| **Total** | 204 | 94 | 110 | 200 | 8 | 192 | 0 | 3 |

Both meteors and both aircraft-like streaks produced measured candidates classified as `Unidentified`. Neither empty control produced a candidate. The bright ISS and train cases expose missed associations even where the pixel detector found the streak. The short W1 ISS streak failed the existing 25% length-mismatch check and remains a #530 follow-up. Of the 110 missed detections, 108 came from crowded exposures and two from the faint control. The count includes signals withheld by the detector cap.

The noise-free synthetic pose fit had about `3.4e-13 px` of error, which pinned the association tolerance at its `1 px` minimum. The zero false matches were measured at that strictest tolerance.

## Run artifacts

The measured run directory is `population-fc3124616ab8453bb5972f04d2067d25`. The two arms reopened 56 raw buffers. All 28 paired raw SHA-256 values agreed across warm-up and measured exposures. The inventory contains 305 verified files. In the first meteor exposure (7), the two single-layer SVGs and combined overlay use the same projection and pixel dimensions as the raw PGM.

| Artifact | SHA-256 |
| --- | --- |
| `manifest.json` | `C5770373BFB00DE9F152EE7E3850FB71A72DF861BFA643C5770AA4A6F55873B9` |
| `results.json` | `B3D207A9C69AF79F318DCA37E121677376611EF896267DED63B5B1D6BF41EF4D` |
| `SHA256SUMS` | `8227BD74AE0C5A0D4363E36689D7B439EE74807EE0B37CE6A61A70F987E42908` |
| `crossing-raw.pgm` | `EED9773BA186DCA9515542FD3266EAB178C1931A6DF7F6569A12629AE66B352B` |
| `crossing-MeasuredTransientTrails.svg` | `C00BC337184272E15BEE855AFD6B11C793BCF350D0E25B5616095C42471FFC1A` |
| `crossing-predicted-satellites.svg` | `35BB07F684AB0A5FCDA67A6A485AB3AA0C8F3AF592865D27B8D1930769D916DB` |
| `enabled/frame-06-combined.svg` | `8328ED31D11AF6E54E5120497034AB78556FC0BCAC47751D02D8CC6CDFDB7FCD` |

## Interpreting the detector counts

A detected optical source needs a one-to-one match to the extracted polyline in raw-pixel coordinates. The larger of the two endpoint distances must be at most six pixels in either orientation. The scorer assigns the lowest-error pair first, with deterministic index tie-breaking. A missed detection is an injected signal with no assigned extraction, including a signal on an exposure that exceeded the candidate cap. A correct satellite match requires both a `LikelySatellite` disposition and the injected catalog number. Every other `LikelySatellite` counts as a false match, including duplicates, wrong identities, and associations with a meteor, aircraft or an unassigned extraction. Unidentified or withheld associations can coexist with successful pixel detections. [Scorer and tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/SatellitePopulationTests.cs)

The meteor crosses the predicted ISS path transversely while ISS is optically dark. The aircraft-like signal is an independent 47 × 15-pixel displacement with no flight input. The empty control contains the normal star field and sensor noise and receives an ISS prediction. The faint signal emits 15 electrons/s, compared with 180,000 electrons/s for bright satellites. Catalog membership supplies no brightness. The synthetic optical paths and the predictor share an SGP4 model, so this cohort measures pipeline behavior on known scenes. The held-out accuracy campaign remains with #530.

## Fixture correction

An initial trial projected the stellar detector mask at successive shutter times while the camera rendered a fixed stellar scene. That mismatch produced `transient-background.incompatible-mask` on all 26 measured baseline frames. Both reported arms use the same fixed stellar pixels with the Slice 1 empty detector-mask catalog. A populated detector mask moving with the star field requires its own measurement.

## Input provenance

| Input | SHA-256 |
| --- | --- |
| Full generated GP CSV | `443DF54307EFFEBEC65171D0FE2A256282B9E0FF8E1A66337EE4CDD19FB9B102` |
| Active snapshot manifest | `67C415BEE9104BBB14393FCC71C65B0B946A94099F9B1800153CD3FD1F594B73` |
| Normalized active records, 21,140,967 bytes | `027CF91F1ABAB5F4C83AAC7236653E4B3B8B37A66DB6DA2A9B1020BBC4C16535` |
| Historical inactive snapshot manifest | `90D420457F5438D0007170DF25D6C5A6B9052BACC4A5BC3B3B9129EAE3D8D351` |
| W1 source profile | `970A1BAFACD4F5CB1C1C554E38B2B2D1BEF6ACC512397EBDAB3A7AB079DFFA24` |
| Effective configuration | `D124B6B6E6D73DA472F62B3C95DE82E41A426961D4D27D81B1C10F3C7BACD7ED` |
| Optical scene, 40 anonymous primitives and 816 keyframes | `0F469D04A71308436EE601D26E73CA8F77A0E1DD390C3AFE4BFC26DE2D25AFCB` |
| Scoring sidecar | `F38C3D23AFC86E034B9EF77A9C5B391A1A7EA0AFB06AABD660DF6419CA4C418D` |
| Synthetic stellar catalog | `A89EB030D2AE45158CE841505AAC8B47662D3E5AEB9D75D4A34986E6B5797EA8` |
| Earth orientation | `A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B` |
| Leap seconds | `DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433` |

The manifest was written before acquisition. Both arms used commit `53dc8fdef3155613ce453a4dbe6aa8f3ac941010` on merge base `6c5a723c7c676ae1c06fa3abc5b8b78a027f0d79`. The Release test assembly SHA-256 was `AFB0C32461BCA1D898609754CBE8087512DB01DEFABDF8F99960278195F72C28`. The validation-report commit adds documentation to that measured source.

## Reproduction

Run from the repository root with the pinned SDK and `flock` on `PATH`. Set `TMPDIR` to a short private temporary directory and `HVO_1395_BUILD_LOCK` to the host’s shared build lock file. The measured host used native macOS 27.0.1 (26A434), Darwin 27.0.0, an Apple M5 Max with 18 logical CPUs, 128 GiB RAM, internal APFS SSD storage, and .NET 10.0.15 ARM64. The benchmark takes about five minutes plus setup. It writes into a new run directory on every invocation. The `Manual` category and environment opt-in follow Slice 1. Check out the measurement commit above to reproduce the recorded code and merge base. Both operating modes share the same binary, raw inputs and camera settings.

```bash
: "${TMPDIR:?Set a short private temporary directory}"
export MSBUILDDISABLENODEREUSE=1 TMPDIR
mkdir -p "$TMPDIR" && chmod 0700 "$TMPDIR"
test "$(dotnet --version)" = 10.0.402
unset DOCKER_HOST
solution=HVO.SkyMonitor.v9.slnx
project=tests/HVO.SkyMonitor.CameraAgent.Tests
gate=${HVO_1395_BUILD_LOCK:?Set the shared build lock file}
disabled_docker_host="unix://${TMPDIR%/}/hvo-no-docker.sock"
export HVO_1395_EVIDENCE_ROOT="$PWD/TestResults/1395-population/measured"
export HVO_1395_CANDIDATE="$(git rev-parse HEAD)"
export HVO_1395_BASELINE="$(git merge-base HEAD origin/development/v1)"
export HVO_1395_HARDWARE='Apple M5 Max, 18 logical CPUs, 128 GiB RAM, internal SSD APFS'
mkdir -p "$HVO_1395_EVIDENCE_ROOT"
skia="$HOME/.nuget/packages/skiasharp.nativeassets.macos/4.158.0/runtimes/osx/native"
sqlite="$HOME/.nuget/packages/sqlitepclraw.lib.e_sqlite3/3.53.3/runtimes/osx-arm64/native"

flock --close "$gate" dotnet tool restore
flock --close "$gate" dotnet restore "$solution"
flock --close "$gate" dotnet build "$solution" --no-restore -c Release -warnaserror
DOCKER_HOST="$disabled_docker_host" flock --close "$gate" \
  env DYLD_LIBRARY_PATH="$skia:$sqlite" dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Unit&FullyQualifiedName~SatellitePopulationTests'
flock --close "$gate" env DYLD_LIBRARY_PATH="$skia" \
  dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Manual&FullyQualifiedName~SatellitePopulationPerformanceTests' \
  --results-directory "$HVO_1395_EVIDENCE_ROOT" --logger 'trx;LogFileName=population.trx'
flock --close "$gate" dotnet build \
  scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj -c Release
flock --close "$gate" dotnet \
  scripts/test-categories/bin/Release/net10.0/HVO.SkyMonitor.TestCategoryAudit.dll
flock --close "$gate" dotnet format "$solution" --no-restore --verify-no-changes \
  --include "$project"/Capture/Processing/SatellitePopulation*.cs
flock --close "$gate" dotnet build "$solution" --no-restore -c Debug -warnaserror
flock --close "$gate" env UseAppHost=false ./scripts/package:audit
./scripts/docs:audit-operations
./scripts/release:changelog --check
git diff --check origin/development/v1...HEAD
git merge-tree --write-tree origin/development/v1 HEAD
```

For a later replay of this exact revision, set the manifest’s merge base to the recorded SHA if the target branch has advanced past the measurement commit. Set the hardware description to the machine being measured. The category audit runs as a managed DLL because the repository’s default apphost targets Linux. The macOS native library path supplies the renderer for grouped SVG. SQLite is used by earlier contract tests in the wider Unit selection. Slice 4’s publication fixture uses managed file I/O. The publisher flushes each file and reopens it by checksum. Directory synchronization is implemented on Linux. The macOS measurements establish local retrievability with file flushing.

Each run directory contains `manifest.json`, `results.json`, `population.csv`, private scoring input `truth.json` and `SHA256SUMS`. The two arm directories retain the raw buffers, descriptors, extractions, predictions, assessments, statuses and completed overlays. The first meteor crossing also has a lossless big-endian Mono16 PGM and separate detector and prediction SVGs. Open the combined SVG from the same exposure to inspect both layers in their common W1 coordinates. From the run directory, verify all artifacts with `shasum -a 256 -c SHA256SUMS`. The generation pins reproduce across runs. Capture identifiers, publication stamps, resource samples and the resulting run hashes identify each individual measurement.

Borderline streaks with association scores near the `1.0` cutoff can shift the exact ID count by about ±1 across runs. An independent replay produced 7/200 correct IDs using the same raw pixels and detections as the recorded 8/200 run.

## Validation and remaining acceptance

| Local check | Evidence |
| --- | --- |
| Build and tools | SDK 10.0.402, local tool restore, Debug and Release solution builds with warnings as errors. |
| Camera Unit | 182 passed, including all 10 new cases and the existing SQLite-backed cadence contracts. Zero skipped. |
| Population Manual | 1/1 passed, zero skipped. The paired Release run checked the scene, coverage, raw identity, memory and drain. Both cycles checked the measured meteor and aircraft dispositions against the private scorer and the empty control against its zero detections. |
| Test discovery | The managed `TestCategoryAudit` executable discovered 18,888 cases across 14 assemblies, including 17,706 Unit. CameraAgent.Tests contributed 10,205 Unit and 114 Manual. |
| Repository checks | Scoped format verification passed on all five new C# files. The package audit found zero vulnerabilities and zero deprecated occurrences. The operations-doc audit, validation of 70 changelog fragments, whitespace check and merge-tree check passed. |
| Supplemental Processing Unit | 25 of 28 passed. The ISS, Starlink 56838 and Starlink 65283 cases of `ApprovedTracksRemainByteExactAcrossIndependentExecutors` failed their byte comparisons on this macOS ARM64 host. The same untouched tests failed at byte offsets 3,607, 3,472 and 3,473, respectively, on the original base `29713d1d0197a1cec87cc5dca01d9651f4197748`. The merge base used for measurement carries the same Processing sources and golden fixtures. |

To reproduce the two broader Unit selections, reuse the environment, project and lock variables above.

```bash
camera_filter='TestCategory=Unit&(FullyQualifiedName~SatellitePopulationTests|FullyQualifiedName~SatelliteCadenceHarnessTests|FullyQualifiedName~CelesTrakGpNormalizerTests|FullyQualifiedName~ConnectionPoolClearContractTests)'
processing_filter='TestCategory=Unit&(FullyQualifiedName~CaptureOrbitalPredictionRecipeTests|FullyQualifiedName~CausalSatelliteAssociationTests)'
DOCKER_HOST="$disabled_docker_host" flock --close "$gate" \
  env DYLD_LIBRARY_PATH="$skia:$sqlite" dotnet test "$project" -c Release --no-build --filter "$camera_filter"
DOCKER_HOST="$disabled_docker_host" flock --close "$gate" \
  env DYLD_LIBRARY_PATH="$skia:$sqlite" dotnet test tests/HVO.SkyMonitor.Processing.Tests -c Release --no-build --filter "$processing_filter"
./scripts/ci:classify pull_request origin/development/v1 HEAD
```

The classifier selected `mode=full`, `cameraagent=true`, `complete=false`, `deployment=false` and `docs_fast_path=false`. The target branch uses **Development v1 / Preflight** and **Development v1 / Build and Unit**. Those protected Linux checks are downstream of this local branch handoff.

Slice 4 supplies the AC 4 representative-population comparison and the AC 5 synthetic sensor cases described here. The injected streaks have fixed brightness during their visible segments. Inactive-object and rocket-body records serve only as orbital inputs.

- AC 5 still needs immutable real-sensor cases under #529/#530 with test-only truth. These include ISS, constellation alternatives, inactive objects and rocket bodies where data exists, faint, clipped and variable-brightness streaks, a meteor crossing a prediction, aircraft-like confusers and no-satellite controls. Publication of representative raw, detection, prediction and combined images with checksums and reproduction commands also remains open. The artifact table records hashes for this synthetic run. [Predicted tracks #529](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529) · [Association and held-out accuracy #530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530)
- #1395 still needs a run of this population through installed stock Silo and a supported machine-specific five-second configuration. Should an explicit incomplete result returned on time for a deliberately degraded input count against the supported five-second claim? [Installed Silo measurements](satellite-cadence-1395-installed.md) · [Parent cadence qualification](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)
- #530 tracks the held-out accuracy evaluation, and #1171 tracks physical Pi 5 qualification. Physical on-sky sensitivity requires additional evidence. [Pi 5 qualification](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171)
