# Installed stock Silo satellite cadence for #1395

This slice exercises the standalone CameraAgent host with its ordinary capture, processing, transient, and centered-view workers and an isolated, versioned stock Silo bucket. The W1/W2 variants measure the separate causal per-exposure and centered-window publication paths on Linux x64. [#1395 acceptance and preparation manifest](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-6289420943) · [#1918 centered live pipeline](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1918)

## Workload

The following manifest describes the 2026-11-30 measurements.

- Production code is pinned at `bcdf7890fcc0042f941c00a6128e39786f0fe059`. Both arms use the production code at that revision and the test in this document's commit. The baseline runs generic Edge extraction, durable normalization, retained projected scene, and centered publication. The satellite arm adds the durable `CaptureSatelliteTracks` and `CaptureSatelliteLayer` nodes and enables causal satellite association.
- Ubuntu 24.04.5 LTS, Linux 6.8, x64, Intel Core Ultra 9 285H with 12 visible logical CPUs and 19.5 GiB RAM, .NET SDK 10.0.402 and runtime 10.0.15, Release. The in-process standalone application uses SQLite and a versioned Docker Silo bucket on the same machine. Docker 29.9.3, containerd snapshotter, host ext4, the installer-pinned stock image index `sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329`, and `MINIO_FS_OSYNC=on`.
- The two variants use ASI174 1936 × 1216 Mono16 (3,872-byte stride and 4,708,352 bytes per exposure) and ASI178 3096 × 2080 Bayer RGGB16 (6,192-byte stride and 12,879,360 bytes). The source profiles are the canonical full-frame rigs and native virtual sensor models, with overrides for the schedule, controlled night, the scene cap (16), the orbital scene, and the test graph. Both deliver little-endian, full-frame, bin-1 samples. The source SHA-256 values are `970a1bafacd4f5cb1c1c554e38b2b2d1bef6acc512397ebdab3a7ab079dffa24` and `5d53322e1a1cc56210e3c9b2d23cefee63f12ba81d8ac46d1a3f770fc63975bd`. [W1/W2 workload definitions](../planning/performance-validation.md#2-canonical-workloads)
- One camera with 2025 seed, gain 1, one-second commanded shutter, and five-second minimum start interval. VirtualSky waits for the shutter and renders before returning the completed buffer. The clock starts from 2026-10-20 13:03:20 UTC and advances at wall-clock speed. The stellar scene is fixed at the same epoch, and the detector catalog mask selects zero stars to keep its temporal masks compatible in this fixture. The orbital source is the retained six-fact snapshot (`93394726FB5E5320162A97AE5AC2BC16EACBE683624C348D243C25E0E96E711F`), installed through the ordinary orbital store using its normalized bytes as the source carrier. The requested population is limited to ISS (25544). The rendered track uses a separately prepared 75-second interval, magnitude −6, angular width 0.3°, and 32 temporal draws. The scenario SHA-256 is `1E7105847D1EEE365C4E651BD69A6E19325F64FC72DDFCCAB25733EDCE174B70`. The installed carrier manifest is `5107A707E9B4FB64E66DDDF414A2FB708146077A1B8DDC34249A23BD4918CF78`. The EOP and leap-second SHA-256 values are `A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B` and `DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433`. Independent frame processing consumes retained raw pixels and a capture-bound fit from 32 synthetic reference centroids. The one-second exposure stays within the measured-astrometry covariance release limit. The optical settings and supplied fit describe this fixture.
- The prediction query allows one object, one record, one track, 256 samples, 4,096 evaluations, and 500 ms. Eight completed buffers per arm include two causal warm-up captures and a final buffer that supplies the last observed deadline. Capture 5 in the satellite arm withholds the pinned orbital time inputs for that exposure. Capture 6 holds the causal input read until the production two-second execution budget cancels it. Capture 7 restores ordinary inputs and checks its own result. If the standard lane has fallen behind, its assessment can still expire before the prediction arrives. The centered measurement follows capture 4 through its own five slots and later publication.
- The run starts with empty durable work, a five-second minimum start interval, and concurrent standard, Edge, and centered publication workers. The integration assembly also starts its ordinary shared fixture in the test process. Process CPU, allocations and memory include that host and the observers. The test uses the installed harness's three-minute case timeout for startup and execution. It asserts a 60-second drain guard and the installed Silo spool's 2 GiB byte limit. It reports process RSS against a provisional 1.5 GiB growth target. In earlier trials, W2 grew by 2.04 GiB and reached 4.90 GiB absolute RSS in a process shared across arms. Orbital refresh, pass planning, notices, and retention contention belong to the broader workload.

### W2 update, 2026-12-01

W2 now renders a 180 s track with scenario SHA-256 `FF64A2C5EF454F91870C03835E489B7A6585E2818F86BF2F7BCA82A19E1EA74D`. Its resolved configuration SHA-256 values are `347A2A3DB9431EBB37CA16593E2C3CD11F6462B42305313E42BF2EBCAE9D2B18` for baseline and `B5FAE78D41C58EE60FACAB17E2408FFAC3F2B9DDB0D5F8DE6DA72204EC22A03D` for the satellite arm. W1 retains its 75 s track and both original configurations.

W2 allows three minutes for eight buffers and measures the drain from the eighth return. The drain limit is 60 s for both workloads, with a 150 s allowance only for Coverlet-instrumented W2. The overall W2 deadline adds one minute to those budgets for readback. When the frozen +2 slot expires without an exposure, `N+2 buffer to closure` is blank. The November 30 satellite-arm GET counts include repeated opens of the same revision. The layer poll now opens each observed immutable revision once. The updated uncovered W2 runs recorded 816 exact GETs for baseline and 1,124 for the satellite arm.

## Measurements

The test timestamps the actual buffer return at the camera module boundary before admission work. It reports the shutter, readout, next buffer arrival, Silo visibility and staging reclamation, a local raw open and checksum read, and durable prediction readback. The timing uses monotonic observations at the local readers, which include reader and poll overhead. Causal completion requires the current raw, prediction and assessment to be readable and identity-bound. An unavailable or deadline assessment counts as a miss. A complete assessment must precede both the next actual buffer and the nominal five-second target. After the timed drain, the test also reopens exposure 3 and requests an explicit reassessment from the same retained raw extraction and prediction. That readback checks the comparison and preserves the original assessment and its deadline outcome.

The centered measurement follows committed window closure, the Silo-visible initial base and each drawable satellite layer on that base. The local presentation reader must render the satellite layer identities of the retained revision. The test identifies the actual contributors separately from the five scheduled slots and records a single-exposure fallback when the window settles without a registered stack. The local assessment journal stores the causal result, and Silo serves its retained raw and prediction inputs. The centered presentation uses a distinct Silo base and revision.

Build the integration project first, then run the filter from the checkout against a disposable Linux Docker daemon.

```bash
dotnet build tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/HVO.SkyMonitor.CameraAgent.IntegrationTests.csproj \
  --configuration Release -warnaserror
dotnet test tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/HVO.SkyMonitor.CameraAgent.IntegrationTests.csproj \
  --configuration Release --no-build \
  --filter 'FullyQualifiedName~SiloStockStoreTests.SatelliteCadence&TestCategory=Integration' \
  --logger 'console;verbosity=detailed'
```

## Observed Linux x64 Docker run

All four Integration cases passed on 2026-11-30. All 32 captures reopened from exact Silo versions after their staging files were reclaimed. The post-drain check used the retained raw extraction and prediction to produce an exact capture-bound comparison in both satellite arms. Each arm contributes eight captures and seven arrival gaps. The tables report observed ranges and maxima.

| Arm | Arrival gaps (s) | Shutter (ms) | Reported readout (ms) | Buffer to durable Silo raw (s) | Raw open and checksum (ms) | Satellite node (ms) | Buffer to prediction or explicit status (s) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 4.971–5.193 | 1,000.0 | 50.1–154.0 | 3.328–12.072 | 249.4–1524.6 | — | — |
| W1 satellite | 4.715–5.326 | 1,000.0 | 49.7–110.6 | 3.457–16.453 | 544.7–3733.1 | 418.0–2599.5 | 5.117–26.634 |
| W2 baseline | 4.969–5.127 | 1,000.0 | 686.9–754.5 | 2.735–20.607 | 221.2–3457.6 | — | — |
| W2 satellite | 4.997–5.069 | 1,000.0 | 669.7–805.6 | 3.004–16.341 | 553.9–5990.6 | 192.4–5173.8 | 5.804–36.982 |

The satellite decision time includes exact raw and prediction readback and the assessment journal read. Ordinals 1 and 2 establish causal history. Ordinal 8 supplies the last actual cutoff. An incomplete assessment counts as a miss even when read back before that cutoff. The five-second nominal cutoff also applies when the next buffer is late.

| Exposure | W1 next gap (s) | W1 result and readback (s) | W2 next gap (s) | W2 result and readback (s) |
| --- | ---: | --- | ---: | --- |
| 3 | 5.027 | `Compared` in 15.991 | 5.030 | `Compared` in 13.188 |
| 4 | 5.326 | `MissingSnapshot` in 25.046 | 5.024 | `Deadline` in 17.017 |
| 5 | 4.715 | `MissingSnapshot` in 26.443 | 5.069 | `MissingSnapshot` in 33.504 |
| 6 | 5.106 | `Deadline` in 26.429 | 5.048 | `Deadline` in 35.700 |
| 7 | 4.913 | `MissingSnapshot` in 26.634 | 4.997 | `MissingSnapshot` in 36.333 |
| 8 | — | `Deadline` in 25.865 | — | `MissingSnapshot` in 36.982 |

Both satellite arms missed all five scored deadlines. Each produced four incomplete assessments and one comparison after the next buffer. The complete readbacks took 15.991 s on W1 and 13.188 s on W2. The withheld time inputs returned `TimeInputsUnavailable:Disabled` with zero tracks. The held causal read observed cancellation after 2.001 s on W1 and 2.000 s on W2, producing a `Deadline` assessment in both arms. The raw versions remained readable through both faults.

Each row follows exposure 4 through its five scheduled slots. The timings use the first poll that could read the committed closure and each Silo-visible revision. Satellite layers were disabled in the baseline arms.

| Arm | Presentation | Contributors | N+2 buffer to closure (s) | Closure to base (s) | Closure to drawable satellite layer (s) |
| --- | --- | ---: | ---: | ---: | ---: |
| W1 baseline | Single-exposure fallback | 1 | 3.128 | 10.742 | — |
| W1 satellite | Single-exposure fallback | 1 | 4.929 | 18.991 | 19.937 |
| W2 baseline | Single-exposure fallback | 1 | 4.320 | 25.123 | — |
| W2 satellite | Single-exposure fallback | 1 | 4.303 | 25.646 | 27.277 |

Storage counts are the increase in versioned objects and their payload bytes. The exact GET and HEAD counts cover the installed read seam. Lane bytes are logical bytes held by work references. RSS and cumulative managed allocations are process-level samples. Steady-state memory needs an isolated, longer run.

| Arm | Arrival rate (frames/s) | New object versions / bytes | Exact GET / HEAD | Raw queue peak (count / MiB) | Lane peak (count / MiB) | Oldest work (s) | Peak Silo spool (MiB) | Drain (s) | CPU (s) | Managed allocations (GiB) | RSS start → peak (GiB) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 0.197 | 339 / 39,940,571 | 788 / 218 | 3 / 13.47 | 2 / 8.98 | 11.497 | 4.58 | 9.726 | 55.437 | 4.77 | 0.35 → 1.03 |
| W1 satellite | 0.198 | 470 / 40,734,451 | 951 / 269 | 4 / 17.96 | 5 / 22.45 | 26.227 | 9.03 | 26.694 | 51.840 | 5.43 | 0.74 → 1.23 |
| W2 baseline | 0.198 | 325 / 106,449,561 | 745 / 206 | 3 / 36.85 | 3 / 36.85 | 20.541 | 12.37 | 20.797 | 57.636 | 13.88 | 1.16 → 3.25 |
| W2 satellite | 0.198 | 482 / 107,539,459 | 1042 / 279 | 3 / 36.85 | 4 / 49.13 | 36.681 | 12.46 | 36.991 | 71.681 | 15.45 | 3.10 → 4.18 |

RSS exceeded the growth target in W2 baseline (2.09 GiB growth).

Raw admissions, active capture lanes, causal frame processing and open Silo groups drained. The transient journal still retained candidate contexts for later centered work. The test stops after eight buffers, which bounds this run and leaves trailing windows without future frames.

The resolved W1 baseline and satellite configuration SHA-256 values were `5322DA3BF6D1524C190865D3FFE8B23AA4D084A709B84F5534CC99A66D58FC2A` and `3A1F9B645921E263D108E900B5186503CB5179603786F98C2EF72D8326CAC3DD`. The resolved W2 values were `2E435CC6457276C71E55F2C1F271472A3EC3B1414E2DF57325B4E627F517D06D` and `FE6185B3E114809C7BAEA59C243EE046D58C820382D2B7412529F84A33BDBBD7`.

## Sustained Linux x64 workload after #1170

All four arms use production revision `b32087f29c078ac9ab2475f06832e59b99336603`, including #1170 Slices 1–8. The sustained results below supersede the R1 measurements, whose test process also ran the integration assembly's default capture host. Launch each Manual case in a separate test process. The opt-in skips the shared assembly host and each process starts one measured CameraAgent, fresh SQLite state, and its own versioned stock Silo bucket. The SDK, runtime, CPU, stock image, synchronous writes, full-frame rigs, orbital carrier and time inputs match the historical workload above. The camera uses the same capture-bound synthetic fit and one-object prediction bounds. Its ordinary installed capture, standard, Edge and centered workers run together.

The testhost ran Workstation GC (`server_gc=False`). The installed CameraAgent runtime configures `System.GC.Server: true`. CPU, managed allocations and RSS reported here cover the measured host and its in-process harness under Workstation GC.

Each arm runs 28 buffers at a five-second minimum start interval and a one-second shutter. Exposures 1–2 establish causal history, 3–27 supply 25 scored samples, and 28 supplies the final next-buffer deadline. Both resolutions use the same 180-second ISS scene. This pair measures sustained ordinary inputs without the Nov 30 fault injections. The full-population, fault and contention cases are separate workloads. The drain target is 60 seconds and the growth target is 1.5 GiB above the pre-resume RSS sample. The installed spool retains its configured 2 GiB bound. The harness gives acquisition three minutes and allows four further minutes to observe outcomes and drain. These observation limits leave the five-second score and 60-second drain target intact.

The clock starts before host initialization. Each raw availability timestamp precedes camera admission, and wall-clock exposure and readout identities accompany the monotonic measurements. The common endpoint requires cleared installed raw admission, a durable projected scene and the causal detector receipt for the same capture. The satellite endpoint includes the durable prediction and layer nodes, an exact prediction or explicit prediction status read, and the exact causal assessment when the detector has candidates. A successful detector receipt with zero candidates represents a completed no-detection outcome. An incomplete result, a missing buffer or deadline boundary, or a result at or after the next actual buffer or the nominal five-second cutoff counts as a miss. The scored denominator stays fixed when an ordinal is missing. Frame observers make a final read at drain for abandoned work or missing results. Terminal percentiles include explicit incomplete outcomes with observed terminal timestamps. Complete-only latency uses the complete count. Percentiles use nearest rank.

A separate observer follows exposure 4 through the centered window closure, the published base and, in the satellite arms, its reference exposure's settled layer. Raw bytes are reopened from exact Silo versions and hashed after the timed run, before the fixture is disposed. The post-drain read also verifies that staging has been reclaimed and that the centered revisions render from the installed store.

The queue sampler runs every 250 ms and the drain observer polls every 75 ms. Both use private-cache, read-only SQLite connections for aggregate counts of pending raw admissions, active capture lane references, transient frames, open Silo groups and, if its journal exists, pending causal satellite work (`work.state = 0`). A busy or locked read increments `queue_busy_reads` and the next poll resamples. Drain measures the first observed zero across those active counts after acquisition stops. Candidate contexts waiting for future frames have their own count. Per-frame observers continue to poll through production stores, with negligible measured impact. The raw settlement observer queries the admission journal directly and retries busy or locked reads at the same poll interval, counting them separately as `raw_busy_reads`. The centered observer can record its base and reference layer through one cadence interval after drain and labels a timeout at either stage.

The test records production workload durations and HTTP spans for the isolated stock bucket. An HTTP span measures the request through response headers. `first_content_address_put_start_ms` and `first_content_address_put_duration_ms` identify the first successful full-payload PUT at the captured checksum, across any group. `raw_manifest_put_start_ms` and `raw_manifest_put_status` identify the first PUT of the capture's own `raw-1` manifest that received a response. Its start is the harness's capture-specific HTTP marker for raw publication and follows the raw group's payload requests. Local phase timings include observation overhead and earlier work where stages have dependencies.

```bash
set -e
TMPDIR="$(mktemp -d /tmp/scXXXX)"
chmod 0700 "$TMPDIR"
trap 'python3 -c "import shutil, sys; shutil.rmtree(sys.argv[1])" "$TMPDIR"' EXIT
export TMPDIR MSBUILDDISABLENODEREUSE=1
test "$(dotnet --version)" = 10.0.402
project=tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/HVO.SkyMonitor.CameraAgent.IntegrationTests.csproj
flock --close /tmp/hvo-heavy-gate.lock dotnet build "$project" -c Release -warnaserror
for arm in W1Baseline W1Satellite W2Baseline W2Satellite; do
  flock --close /tmp/hvo-heavy-gate.lock env HVO_RUN_SILO_SUSTAINED_CADENCE_1395=1 \
    dotnet test "$project" -c Release --no-build \
    --filter "TestCategory=Manual&FullyQualifiedName~SiloStockStoreTests.SatelliteCadenceSustained1395${arm}" \
    --logger 'console;verbosity=detailed'
done
```

### Sustained measurements on 2026-12-03

Each arm returned 28 buffers and all 112 exact raw payloads reopened from stock Silo versions with matching SHA-256 values after staging reclamation. Each run recorded one hosted telemetry startup and one configuration root. All four runs completed without a SQLite busy crash or a raw admission refusal. The read-only sampler and drain observer recorded 0 busy or locked reads across all arms. The W2 satellite production transient worker logged one caught `SQLITE_BUSY` during reconciliation and processed later frames. Test containers, volumes and networks returned to their pre-run inventory.

Every arm used scenario `FF64A2C5EF454F91870C03835E489B7A6585E2818F86BF2F7BCA82A19E1EA74D` with the installed carrier manifest and time data above.

| Arm | Configuration SHA-256 |
| --- | ---: |
| W1 baseline | `B5E15EA375668DB7DB73F50E4A668D287158618964E6B6E50EC8526126C2044C` |
| W1 satellite | `BE57BFE7292BB3348C154B6B8DF299B12F0789552B470D5F86127610F1F049A5` |
| W2 baseline | `347A2A3DB9431EBB37CA16593E2C3CD11F6462B42305313E42BF2EBCAE9D2B18` |
| W2 satellite | `B5FAE78D41C58EE60FACAB17E2408FFAC3F2B9DDB0D5F8DE6DA72204EC22A03D` |

The commanded shutter was 1 s in every arm. Arrival rate uses all 27 gaps. Gap ranges, reported readout p95 and latency statistics use exposures 3–27. Each arm recorded 25 terminal observations.

| Arm | Arrival (fps) | Gap range (s) | Readout p95 (ms) | Terminal p50 / p95 / max (s) | Complete p50 / p95 / max (s) | Complete / scored | Misses | Drain (s) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 0.1993 | 4.9686–5.1818 | 102.4 | 4.5972 / 7.3952 / 7.5452 | 4.5972 / 7.3952 / 7.5452 | 25 / 25 | 10 | 4.2734 |
| W1 satellite | 0.1995 | 4.9696–5.0631 | 95.5 | 4.9050 / 7.5445 / 7.8426 | 4.9050 / 7.5445 / 7.8426 | 25 / 25 | 11 | 5.6099 |
| W2 baseline | 0.1998 | 4.9289–5.1911 | 747.8 | 5.8821 / 7.9861 / 8.0708 | 5.8821 / 7.9861 / 8.0708 | 25 / 25 | 14 | 4.4002 |
| W2 satellite | 0.1967 | 4.9403–7.0967 | 773.3 | 7.2944 / 13.9681 / 15.5292 | 7.2944 / 13.9681 / 15.5292 | 25 / 25 | 21 | 15.5920 |

Both satellite arms returned 25 `Compared` assessments and 25 `Complete` predictions.

| Arm | Raw peak (count / MiB) | Lane peak (count / MiB) | Transient frames / pending candidates | Silo groups / spool MiB | Oldest (s) | RSS start / peak / end (GiB) | RSS growth (GiB) | Busy reads |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 2 / 8.98 | 2 / 8.98 | 1 / 26 | 2 / 4.54 | 7.4462 | 0.296 / 1.285 / 0.975 | 0.989 | 0 |
| W1 satellite | 2 / 8.98 | 2 / 8.98 | 1 / 26 | 2 / 4.58 | 7.5218 | 0.297 / 1.327 / 1.210 | 1.030 | 0 |
| W2 baseline | 2 / 24.57 | 2 / 24.57 | 1 / 26 | 2 / 43.03 | 7.7547 | 0.295 / 4.664 / 3.064 | 4.370 | 0 |
| W2 satellite | 2 / 24.57 | 3 / 36.85 | 1 / 26 | 2 / 43.03 | 15.1729 | 0.296 / 4.039 / 3.920 | 3.743 | 0 |

Raw and lane bytes are the logical payload bytes held by their queue references. Peaks are independent sampled maxima. The RSS growth column subtracts the original byte samples before converting to GiB. The end sample is the last periodic sample before the observers stop.

| Arm | CPU (s) | Allocated (GiB) | New versions / bytes | Exact read seam GET / HEAD | HTTP PUT p50 / p95 / max (s) |
| --- | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 84.1511 | 20.009 | 1261 / 140,258,102 | 3051 / 803 | 0.0067 / 0.0103 / 0.0359 |
| W1 satellite | 100.6833 | 22.379 | 1817 / 144,294,263 | 4080 / 1030 | 0.0066 / 0.0101 / 0.0415 |
| W2 baseline | 158.2019 | 58.157 | 1324 / 464,208,582 | 3177 / 842 | 0.0069 / 0.0116 / 0.0766 |
| W2 satellite | 182.7736 | 62.972 | 1897 / 429,624,218 | 4320 / 1077 | 0.0066 / 0.0110 / 0.0646 |

Exact GET and HEAD counts cover the decorated catalog read seam. HTTP PUT durations cover all timed PUTs to the measured bucket. The content-address PUT columns below match each capture payload's checksum across groups. In the request-logging check, the first successful PUT belonged to the standard lane's inline `processing-products` group. Object bytes count the increase in retained object versions. The exact raw checksum reopens happened after the timed interval.

### Publication phase profile

Times are seconds from buffer return to the named event, with the three duration columns measuring execution or request time. Each cell is p50 / p95 / max over the applicable scored exposures.

| Arm | Durable admission | First content-address PUT start (any group) | First content-address PUT duration | Installed raw settled | Scene node start | Scene node duration | Detection receipt | Prediction node start | Prediction node duration |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 0.0153 / 0.0382 / 0.0803 | 0.2780 / 0.5674 / 0.6343 | 0.0213 / 0.0342 / 0.0359 | 4.5972 / 7.3952 / 7.5452 | 0.9454 / 1.5568 / 1.6848 | 0.0366 / 0.0581 / 0.0817 | 1.3635 / 1.9678 / 2.3419 | — | — |
| W1 satellite | 0.0166 / 0.0257 / 0.1166 | 0.3152 / 0.5109 / 0.6158 | 0.0224 / 0.0348 / 0.0415 | 4.9050 / 7.5445 / 7.8426 | 1.0309 / 1.5756 / 1.6899 | 0.0366 / 0.0833 / 0.1071 | 1.4425 / 1.8967 / 1.9650 | 1.4888 / 2.1086 / 2.2439 | 0.1276 / 0.4875 / 0.5976 |
| W2 baseline | 0.0257 / 0.2884 / 0.3389 | 0.6249 / 2.0549 / 2.2020 | 0.0390 / 0.0477 / 0.0766 | 4.6790 / 7.9861 / 8.0708 | 2.2974 / 4.4394 / 5.1332 | 0.0364 / 0.0386 / 0.0817 | 1.6017 / 2.9470 / 3.8566 | — | — |
| W2 satellite | 0.0284 / 0.3064 / 0.3442 | 2.2835 / 4.6999 / 6.1413 | 0.0380 / 0.0460 / 0.0646 | 4.7512 / 8.8129 / 12.1381 | 4.7526 / 8.3585 / 12.8459 | 0.0144 / 0.0574 / 0.0580 | 1.9804 / 3.7981 / 8.5575 | 5.4106 / 8.8475 / 13.9919 | 0.3664 / 0.6680 / 1.3007 |

Raw settlement was the last required observation on 10/10, 11/11, 12/14 and 6/21 misses in arm order. Median first content-address PUT starts were 0.2780–2.2835 s after buffer return, with median request durations of 0.0213–0.0390 s. The p95 gaps between that shared object's response and observed raw settlement were 6.8872, 7.1570, 7.1850 and 6.8411 s. Those gaps include the wait for the raw admission's own publication. `SiloStorageWorker` publishes raw admissions on serial worker passes and sleeps for five seconds when idle, with no wake-up on a new admission. Review logging observed passes about 6.2 s apart. The standard lane PUT the shared bytes at 0.259–0.867 s and the raw admission attempted the same payload at 1.06–12.2 s. The latter received HTTP 412 because the bytes already existed. The capture-specific `raw-1` manifest PUT followed about 50 ms later and observed settlement followed about 270 ms after the manifest. The original four arms did not record that manifest timestamp separately. Successful `silo_publish` spans peaked at 0.4206–5.1788 s across the arms and time individual publish operations. [Worker idle delay](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloStorageWorker.cs#L32) · [Worker publication order](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloStorageWorker.cs#L74) · [Standard-lane publication](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloArtifactStorage.cs#L56)

Scene start p95 ranged from 1.5568 to 8.3585 s and scene execution p95 ranged from 0.0386 to 0.0833 s. The scene receipt was last on two W2 baseline misses. The satellite endpoint was last on the other 15 W2 satellite misses. In that arm, prediction start p95 reached 8.8475 s and prediction execution p95 was 0.6680 s. W2 also saw storage lifecycle-lock contention between `capture-storage` and `centered-view-publication`, and the transient worker recovered from a `SQLITE_BUSY` in `ReconcileAsync`. Terminal timing includes poll overhead and the harness's exact satellite product read and validation. The updated harness reports the latest first observation of the durable prediction, layer and required assessment as `satellite_durable_observed_ms`, and the subsequent read completion as `satellite_product_read_done_ms`. Active lane references peaked at two or three and each arm drained inside 60 s.

W2 baseline and satellite RSS grew by 4.370 and 3.743 GiB under Workstation GC. The peak RSS samples had 4.333 and 2.931 GiB of GC-committed memory, with 4.017 and 2.224 GiB in the large-object heap. Both W2 arms exceeded the provisional 1.5 GiB growth target. GC counters describe the most recent collection. Review measurements with Server GC (`DOTNET_gcServer=1`) materially reduced W2 baseline RSS growth.

The centered observer followed exposure 4 through the frozen future slot, then timed the base and reference layer separately from window closure.

| Arm | Window / contributors | Future slot | Future buffer to closure (s) | Closure to base (s) | Closure to reference layer (s) |
| --- | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Single / 1 | Eligible | 0.9342 | 2.9686 | — |
| W1 satellite | Single / 1 | Eligible | 1.1606 | 2.5039 | 2.5495 |
| W2 baseline | Single / 1 | Eligible | 2.0944 | 3.1047 | — |
| W2 satellite | Single / 1 | Eligible | 2.3211 | 7.0897 | 7.1534 |

### Per-exposure terminal latency

Each cell shows terminal latency / next actual buffer gap in seconds. † marks an incomplete miss. ‡ marks a complete result that missed the earlier of five seconds and the next buffer. Unmarked results met both limits.

| Exposure | W1 baseline | W1 satellite | W2 baseline | W2 satellite |
| --- | ---: | ---: | ---: | ---: |
| 3 | 5.0509 / 4.9686 ‡ | 5.1273 / 4.9696 ‡ | 4.6072 / 4.9553 | 6.6336 / 4.9605 ‡ |
| 4 | 6.7909 / 4.9886 ‡ | 7.3037 / 5.0185 ‡ | 6.8565 / 4.9680 ‡ | 6.0335 / 5.0966 ‡ |
| 5 | 2.1167 / 5.0283 | 2.7895 / 5.0116 | 2.8653 / 5.1036 | 5.0243 / 4.9811 ‡ |
| 6 | 3.2416 / 5.0295 | 4.7486 / 5.0201 | 4.6790 / 4.9559 | 4.5126 / 5.0130 |
| 7 | 4.2170 / 4.9870 | 6.6311 / 5.0156 ‡ | 7.9861 / 5.0016 ‡ | 6.9326 / 5.0234 ‡ |
| 8 | 5.2044 / 5.0479 ‡ | 3.9681 / 5.0398 | 5.2061 / 5.0416 ‡ | 4.9867 / 5.0080 |
| 9 | 6.6346 / 5.0250 ‡ | 4.9050 / 5.0238 | 7.3936 / 5.0608 ‡ | 4.9876 / 5.0879 |
| 10 | 2.0340 / 5.0055 | 6.7823 / 5.0285 ‡ | 7.2401 / 4.9803 ‡ | 4.5969 / 4.9403 |
| 11 | 3.6893 / 5.0274 | 2.9514 / 4.9942 | 6.1139 / 4.9968 ‡ | 12.1381 / 5.1605 ‡ |
| 12 | 4.6817 / 5.0253 | 4.9802 / 5.0301 | 6.8622 / 5.1911 ‡ | 10.5108 / 7.0967 ‡ |
| 13 | 5.8827 / 5.0220 ‡ | 6.7870 / 5.0631 ‡ | 4.1492 / 5.0098 | 9.2657 / 4.9603 ‡ |
| 14 | 2.0415 / 5.0140 | 3.5312 / 4.9765 | 4.3763 / 5.0899 | 9.6111 / 5.0823 ‡ |
| 15 | 2.9431 / 5.0244 | 4.3738 / 5.0412 | 4.6690 / 4.9289 | 9.1189 / 4.9519 ‡ |
| 16 | 4.5972 / 5.0245 | 5.9500 / 5.0295 ‡ | 7.0771 / 5.0174 ‡ | 8.1062 / 5.1655 ‡ |
| 17 | 5.9588 / 5.0046 ‡ | 3.6614 / 5.0345 | 3.3211 / 5.0798 | 7.9794 / 4.9411 ‡ |
| 18 | 7.5452 / 5.0192 ‡ | 3.8456 / 4.9965 | 6.5622 / 5.0365 ‡ | 7.7281 / 4.9717 ‡ |
| 19 | 3.0113 / 5.0052 | 5.7310 / 5.0205 ‡ | 3.6216 / 5.0618 | 7.0116 / 5.0908 ‡ |
| 20 | 4.4498 / 5.0225 | 7.5445 / 5.0352 ‡ | 3.7000 / 4.9638 | 7.2944 / 4.9698 ‡ |
| 21 | 5.8000 / 5.0163 ‡ | 3.0907 / 5.0184 | 5.8821 / 4.9644 ‡ | 6.7224 / 5.0002 ‡ |
| 22 | 7.3952 / 5.0306 ‡ | 5.8834 / 5.0026 ‡ | 7.7636 / 5.0132 ‡ | 5.8170 / 5.0129 ‡ |
| 23 | 2.8680 / 5.0468 | 4.1065 / 5.0264 | 4.1564 / 5.0501 | 6.5896 / 5.0357 ‡ |
| 24 | 4.6798 / 4.9750 | 4.0679 / 5.0068 | 6.3363 / 5.0097 ‡ | 8.8129 / 5.0588 ‡ |
| 25 | 6.0321 / 5.0491 ‡ | 5.9522 / 5.0451 ‡ | 8.0708 / 5.0220 ‡ | 10.9638 / 4.9949 ‡ |
| 26 | 1.9651 / 5.1818 | 7.8426 / 5.0273 ‡ | 3.8459 / 5.0686 | 13.9681 / 5.0055 ‡ |
| 27 | 2.9419 / 4.9864 | 3.4817 / 4.9972 | 6.8649 / 4.9609 ‡ | 15.5292 / 4.9933 ‡ |

### W1 satellite instrumentation probe

Two separate isolated W1 satellite probes on 2026-12-03 verified the new fields under Workstation GC. Each recorded an HTTP 200 `raw-1` manifest PUT after the first content-address PUT and before observed raw settlement on 28/28 captures. The durable satellite observation preceded product-read completion on 28/28 captures, and the harness reopened and verified all 28 exact raw payloads in each run. The first probe took 116.416 s to drain after a production `SQLITE_BUSY` in `ReconcileAsync`. Two of its 25 scored assessments ended with `MissingSnapshot`.

The final probe observed the `raw-1` manifest PUT at 834.2–7,010.0 ms from buffer return. Product-read completion followed the durable satellite observation by 10.0–524.7 ms. All 25 scored exposures completed, 11 missed their cadence deadline, and the run drained in 3.707 s. The centered observer reported a drawable reference layer and the pending causal satellite queue peaked at one. Docker container, volume and network inventories returned to their pre-probe state after cleanup in both runs.

## Installed ServerGC requalification

The comparison uses the sustained workload above in four fresh Release
testhosts with `DOTNET_gcServer=1`. Each used the same Linux x64 environment,
pinned stock image, versioned bucket, `MINIO_FS_OSYNC=on`, W1/W2 fixture,
and 28-buffer schedule described above. The pre-fix production revision is
`3e90048d5af78970e64ccd66a4d215aba655bb14`. The candidate uses the centered
stack changes in this revision. The SHA-256 of `git diff --binary` from
that parent over `src` and `tests` is
`12c4a405c5c8541b481fbc0c0d20e75ae8a0154c46211771294107e2d6c591dd`.
Expiry stayed held during the sustained arms.
The run gate requires 25 on-time results and 28 exact raw reopens per arm,
drain within 60 s, and both absolute RSS measures strictly below 1.500 GiB.
The harness samples its own process working set at 250 ms intervals. A separate
Linux process monitor reads the testhost's `VmHWM` to include bursts between
samples and verifies the loaded 10.0.15 runtime. Compare integer byte counts
against the limit before rounding.

To reproduce, build Release, use a disposable Docker instance, and run each
arm in a separate process. Record container, network and volume IDs before
the runs and reconcile them after teardown.

```bash
project=tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/HVO.SkyMonitor.CameraAgent.IntegrationTests.csproj
for arm in W1Baseline W1Satellite W2Baseline W2Satellite; do
  env -u DOCKER_HOST DOTNET_gcServer=1 HVO_RUN_SILO_SUSTAINED_CADENCE_1395=1 \
    dotnet test "$project" -c Release --no-build \
    --filter "TestCategory=Manual&FullyQualifiedName~SiloStockStoreTests.SatelliteCadenceSustained1395${arm}" \
    --logger 'console;verbosity=detailed'
done
```

### Four-arm result, 2026-12-04

All four candidate arms recorded 0/25 misses and verified 28/28 exact raw
SHA-256 reopens after staging was reclaimed, for 112/112 overall. Every arm
met the 1.450 GiB target on both RSS measurements. The separate kernel and
process working-set measurements differed by about 1 MiB in W2 baseline.
Latency ranges are from the 25 scored captures and include reader
observation. Drain is measured from the final completed buffer.

| Arm | Revision | Sampled / OS peak RSS (GiB) | Misses | Terminal (s) | Durable raw (s) | Drain (s) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 0.679176 / 0.698334 | 0/25 | 1.1308–1.2853 | 0.5262–0.6066 | 1.2384 |
| W1 baseline | After | 0.666199 / 0.676170 | 0/25 | 1.0567–1.2888 | 0.4563–0.6079 | 1.4623 |
| W1 satellite | Before | 0.730038 / 0.734699 | 0/25 | 1.8190–2.3630 | 0.5276–0.6795 | 2.6721 |
| W1 satellite | After | 0.732311 / 0.735367 | 0/25 | 1.7449–2.2003 | 0.4530–0.6064 | 2.7526 |
| W2 baseline | Before | 1.358135 / 1.378941 | 0/25 | 1.6617–2.1138 | 0.7513–1.1315 | 1.8485 |
| W2 baseline | After | 1.297630 / 1.296635 | 0/25 | 1.5857–2.1916 | 0.7528–1.1313 | 2.2860 |
| W2 satellite | Before | 1.475811 / 1.504341 | 0/25 | 2.4217–3.1068 | 0.7572–0.9863 | 3.2689 |
| W2 satellite | After | 1.311424 / 1.336891 | 0/25 | 2.4970–3.2885 | 0.7548–1.2086 | 2.6711 |

The W2 satellite OS peak fell by 171.5 MiB, leaving 167.0 MiB to the
strict gate. Actual arrivals were 0.1994–0.1998 frames/s. All scored
satellite assessments were `Compared` with a complete prediction. The
centered observer followed a separate single-contributor base in each
arm. W1/W2 satellite reached drawable reference layers 0.860/3.692 s
after closure. The raw queue peaked at one exposure per arm, the standard
lane at two, and causal satellite work at one. The queue and raw observers
recorded zero busy reads. All Docker container, network and volume inventories
reconciled after each arm.

| Arm | CPU before → after (s) | Managed allocation before → after (GiB) | After Silo HTTP GET / HEAD / PUT | After versioned payload (bytes) | After oldest work (s) |
| --- | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 83.464 → 82.379 | 13.39 → 9.43 | 5758 / 886 / 1277 | 140,233,099 | 1.781 |
| W1 satellite | 100.120 → 99.055 | 9.49 → 16.17 | 8034 / 1124 / 1854 | 144,417,510 | 2.783 |
| W2 baseline | 140.545 → 142.857 | 24.37 → 27.50 | 6338 / 960 / 1404 | 477,519,982 | 3.097 |
| W2 satellite | 156.708 → 173.924 | 35.11 → 32.30 | 9027 / 1280 / 2066 | 482,467,153 | 3.626 |

W2 satellite completed 541 Silo publications versus 487 before. CPU and
worst-case terminal latency rose in that run alongside the higher publication
count, while median terminal latency fell from 2.719 to 2.660 s and drain
fell by 0.598 s. Cumulative allocation changed in both directions despite
the lower scratch bound. A separate alternating full-resolution
reconstruction and registration comparison produced identical codes and
support in six pairs at each resolution. With preallocated planes, both
paths allocated zero managed bytes per warmed W1 pair and at most 248
bytes per warmed W2 pair during reconstruction and accumulation. These
process totals describe one run per arm on the declared machine.

### Peak allocation

The pre-fix W2 satellite run sampled 1.475811 GiB and reached 1.504341 GiB
in Linux, 4.45 MiB over the gate. W2 baseline reached 1.378941 GiB. The
1.498295 GiB satellite peak in a separate allocation-traced reproduction
was 133.9 MiB above its traced baseline. At their respective peaks,
anonymous RSS accounted for about 125 MiB of that delta. The trace recorded
a 147.4 MiB RGB sum, four 49.1 MiB double planes and two 6.1 MiB masks
within 6 ms. Roughly 600 ms later, the kernel recorded the peak with
full-frame output, preview and raw-sized buffers allocated in the interim.
LOH size was 919 MiB near the peak and 617 MiB after the overlapping
background gen-2 collection. The historic high-water reading has
one-second sampling of the kernel counter. The finer timing comes from the
separate traced reproduction, which sampled Linux process status every
40 ms and used .NET EventPipe allocation ticks and GC heap events alongside
`System.Runtime` counters.

Both modes build centered products, and both W2 traces recorded 25 RGB
sum allocations. At W2 resolution the centered Bayer decoder alone
allocated 208.8 MiB per window. The W2 satellite deadline lasts longer,
so extra association and layer work changes when this allocation burst
overlaps live processing, exact readback and GC. Silo's publication
verification streams exact data, and centered inputs and subsequent product
readers can materialize exact payloads. The dominant burst matches
`LinearRegisteredMean` and `CenteredStackLinearInput.Decoder` by the
distinctive sizes and order. Orbital prediction and SVG overlays produce
small track and vector payloads. W1 stacks a single plane of 2.35 million
mono samples.

Centered decoding now keeps the source codes in a ushort plane and
reconstructs Bayer RGB into three float planes. Every bilinear CFA value
has at most two fractional bits and fits exactly in a float across the
unsigned 16-bit range. Registration weights, sums and final rounding use
double precision. The decoder reuses its own scratch across contributors
and the accumulator consumes it synchronously. The W2 decoder footprint
drops from 34 to 16 bytes per pixel, saving 110.5 MiB per window. Focused
tests check this allocation bound, byte-for-byte codes and support after
registration, reuse with changing masks across all four CFA phases, and
cancellation. A separate deterministic Silo test pauses an issued expiry
delete, verifies an independent raw admission reopens, and checks that
centered publication resumes after the fence settles.

### Short fault cases

All four eight-buffer Docker integration cases passed with ServerGC. In
both satellite cases, exposure 5 returned
`Unavailable/TimeInputsUnavailable:Disabled` and `PredictionUnavailable`.
Exposure 6 cancelled the held read after 2.0008 s on W1 and 2.0000 s on W2
and recorded `Deadline`. Exposure 7 returned `Compared` on both arms.
Every raw buffer remained readable through the fault cases. These explicit
incomplete outcomes count as misses under the degraded-input scoring rule.

## Qualification boundary

The historical Workstation GC arms establish exact raw custody and bounded
drain at 0.1967–0.1998 frames/s for this virtual ISS workload. All four arms
missed the five-second publication gate and both W2 arms exceeded their RSS
growth target. The installed ServerGC comparison above uses its own
absolute peak gate. #1395 remains open.

The sustained run addresses one virtual configuration family. The original
criteria and the December 2 ruling still apply. An incomplete result from
deliberately degraded input counts as a deadline miss. [Issue acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) · [Deadline ruling](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7341962493)

| Criterion | Evidence and remaining scope |
| --- | --- |
| AC1 · Workload manifest | The isolated installed W1/W2 comparison pins both source revisions, fixture identities, workload, environment and scoring. Full-population, deployed hardware and active-retention workloads require their own manifests. |
| AC2 · End-to-end timing | The installed fixture measures actual buffer return and the next buffer separately from shutter and readout. It follows durable admission, scene and detection through verified raw readback and the required capture-bound satellite result, with centered closure and drawability timed separately. |
| AC3 · Five-second gate | The installed ordinary-input result applies to these 25 scored arrivals per arm, with exact custody, bounded drain and measured resource peaks. Broader degraded, full-population and contention coverage remains open. |
| AC4 · Representative population | Installed baseline and ISS-enabled arms are measured. The separate crowded-sky run still has misses, including incomplete coverage. Installed full-population runs with dense and degraded geometry and inputs remain open. |
| AC5 · Sensor cases and artifacts | The merged virtual sensor study publishes reproducible illustrative artifacts and checksums. Broader immutable actual-sensor cases and representative raw, prediction, detection and combined evidence remain separate. |
| AC6 · Held-out accuracy | The fixed-threshold held-out VirtualSky cohort supplies software evidence. Broader held-out actual-sensor and supported-camera accuracy, including physical sensitivity and optics, retain their own evidence requirements. |

The centered and causal clocks remain independent. Broader contention and
recovery, cross-host provenance and review, and Pi 5 ARM64 qualification
remain tracked by #1395 and its dependencies. [Population comparison](satellite-cadence-1395-population.md) · [Virtual accuracy cohort](satellite-cadence-1395-accuracy.md) · [Slice 1 handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7267285595)
