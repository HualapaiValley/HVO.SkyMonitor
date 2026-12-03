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

Both arms use production revision `b32087f29c078ac9ab2475f06832e59b99336603`, including #1170 Slices 1–8. Launch each Manual case in a separate test process with a fresh installed host, SQLite state, and versioned stock bucket. The SDK, runtime, CPU model, stock image, synchronous writes, full-frame rigs, orbital carrier and time inputs match the historical workload above. The workload uses the same capture-bound synthetic fit, no production calibration correction, the same one-object prediction bounds, and only the ordinary installed capture, standard, Edge and centered workers.

Each arm runs 28 buffers at a five-second minimum start interval and a one-second shutter. Exposures 1–2 establish causal history, 3–27 supply 25 scored samples, and 28 supplies the final next-buffer deadline. Both resolutions use the same 180-second ISS scene. This pair measures sustained ordinary inputs without the Nov 30 fault injections. The full-population, fault and contention cases are separate workloads. The drain target is 60 seconds and the growth target is 1.5 GiB above the pre-resume RSS sample. The installed spool retains its configured 2 GiB bound. The harness gives acquisition three minutes and allows four further minutes to observe outcomes and drain. These observation limits leave the five-second score and 60-second drain target intact.

The clock starts before host initialization. Each raw availability timestamp precedes camera admission, and wall-clock exposure and readout identities accompany the monotonic measurements. The common endpoint requires cleared installed raw admission, a durable projected scene and the causal detector receipt for the same capture. The satellite endpoint includes the durable prediction and layer nodes, an exact prediction or explicit prediction status read, and the exact causal assessment when the detector has candidates. A successful detector receipt with zero candidates represents a completed no-detection outcome. Any incomplete result, or one observed at or after the next actual buffer or the nominal five-second cutoff, counts as a miss. Terminal latency includes explicit incomplete outcomes. Complete-only latency reports its own sample count. Percentiles use nearest rank.

A separate observer follows exposure 4 through the centered window closure, the published base and, in the satellite arms, its reference exposure's settled layer. Raw bytes are reopened from exact Silo versions and hashed after the timed run, before the fixture is disposed. The post-drain read also verifies that staging has been reclaimed and that the centered revisions render from the installed store.

The observer samples the raw admission queue, capture lanes, transient frames, open Silo groups and process memory every 250 ms. Drain measures the first observed zero across the raw admission, capture lane, transient-frame and open-group counts after the final capture. Centered candidate contexts can remain pending future exposures. The test also records production workload durations and HTTP spans for the isolated stock bucket. An HTTP span measures the request through response headers. The raw PUT span identifies the first successful full-payload request by the captured payload checksum. The local phase table includes poll overhead and earlier required work where a stage has dependencies.

```bash
set -e
TMPDIR="$(mktemp -d /tmp/scXXXX)"
chmod 0700 "$TMPDIR"
trap 'python3 -c "import shutil, sys; shutil.rmtree(sys.argv[1])" "$TMPDIR"' EXIT
export TMPDIR MSBUILDDISABLENODEREUSE=1
export HVO_RUN_SILO_SUSTAINED_CADENCE_1395=1
project=tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/HVO.SkyMonitor.CameraAgent.IntegrationTests.csproj
flock --close /tmp/hvo-heavy-gate.lock dotnet build "$project" -c Release -warnaserror
for arm in W1Baseline W1Satellite W2Baseline W2Satellite; do
  flock --close /tmp/hvo-heavy-gate.lock dotnet test "$project" -c Release --no-build \
    --filter "TestCategory=Manual&FullyQualifiedName~SiloStockStoreTests.SatelliteCadenceSustained1395${arm}" \
    --logger 'console;verbosity=detailed'
done
```

### Sustained measurements on 2026-12-03

The four measured arms returned 28 buffers each. All 112 raw payloads reopened from exact stock Silo versions with matching SHA-256 values after staging reclamation. The first W2 satellite trial also exposed a production `storage-unavailable` raw refusal during a SQLite busy error. Capture restarted and reused a stream ordinal. The harness now reports an ordinal discontinuity outside the camera callback. The complete W2 satellite run below is a fresh trial, and the refusal remains a separate observed failure. The other three arms completed within the original observation limit without a stream restart. Their measurement boundaries are the same.

The resolved camera configuration SHA-256 values are below. Every arm used scenario `FF64A2C5EF454F91870C03835E489B7A6585E2818F86BF2F7BCA82A19E1EA74D` and the installed carrier manifest above.

| Arm | Configuration SHA-256 |
| --- | --- |
| W1 baseline | `B5E15EA375668DB7DB73F50E4A668D287158618964E6B6E50EC8526126C2044C` |
| W1 satellite | `BE57BFE7292BB3348C154B6B8DF299B12F0789552B470D5F86127610F1F049A5` |
| W2 baseline | `347A2A3DB9431EBB37CA16593E2C3CD11F6462B42305313E42BF2EBCAE9D2B18` |
| W2 satellite | `B5FAE78D41C58EE60FACAB17E2408FFAC3F2B9DDB0D5F8DE6DA72204EC22A03D` |

For the 25 scored exposures, actual buffer gaps were 4.995–6.448 s, 4.940–5.189 s, 4.694–5.242 s and 4.627–7.344 s in table order. The commanded shutter was 1 s in every arm. Reported readout p95 was 73.7, 140.0, 1,043.8 and 1,161.8 ms respectively. Arrival rate uses all 27 gaps.

| Arm | Arrival rate (fps) | Terminal p50 / p95 / max (s) | Complete p50 / p95 / max (s) | Complete / scored | Misses | Drain (s) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 0.1941 | 11.138 / 21.410 / 21.474 | 11.138 / 21.410 / 21.474 | 25 / 25 | 23 | 19.420 |
| W1 satellite | 0.1983 | 49.270 / 94.080 / 95.352 | 13.285 / 18.229 / 18.229 | 5 / 25 | 25 | 97.789 |
| W2 baseline | 0.1990 | 39.296 / 45.611 / 45.815 | 39.296 / 45.611 / 45.815 | 25 / 25 | 25 | 37.058 |
| W2 satellite | 0.1928 | 86.768 / 89.599 / 89.644 | — | 0 / 25 | 25 | 89.008 |

W1 satellite returned five comparisons, each late, and 20 `MissingSnapshot` assessments. W2 satellite returned 21 `MissingSnapshot` and four `Deadline` assessments. All 50 scored satellite predictions eventually read back as `Complete`. The assessment reader needs the capture's retained input and prediction products before it can compare. With ordinary pinned time inputs and the same orbital carrier, the earlier `MissingSnapshot` assessment represents an input that was still pending at assessment time. Both satellite arms exceeded the 60 s drain target.

| Arm | Raw peak (count / MiB) | Lane peak (count / MiB) | Transient frame peak | Silo groups / spool MiB | Oldest (s) | RSS start / peak / end (GiB) | RSS growth (GiB) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 3 / 13.47 | 3 / 13.47 | 1 | 2 / 4.58 | 22.011 | 0.339 / 1.361 / 1.086 | 1.022 |
| W1 satellite | 3 / 13.47 | 12 / 53.88 | 1 | 2 / 9.03 | 97.406 | 0.341 / 1.525 / 1.102 | 1.183 |
| W2 baseline | 5 / 61.41 | 10 / 122.83 | 1 | 2 / 24.61 | 46.694 | 0.342 / 3.748 / 2.938 | 3.406 |
| W2 satellite | 4 / 49.13 | 16 / 196.52 | 1 | 2 / 24.61 | 89.102 | 0.345 / 3.254 / 2.257 | 2.909 |

Lane and raw bytes are logical held bytes. The spool column reports sampled groups and staged bytes. RSS covers the test process, including its shared assembly fixture and observers. The last sample is taken near the drain poll and can precede it by a sampling interval.

| Arm | CPU (s) | Allocated (GiB) | New versions / bytes | Exact read seam GET / HEAD | HTTP PUT p50 / p95 / max (s) |
| --- | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 138.841 | 18.720 | 1231 / 139,905,646 | 2771 / 770 | 0.008 / 0.013 / 0.098 |
| W1 satellite | 255.938 | 26.697 | 1731 / 143,632,822 | 3354 / 977 | 0.009 / 0.022 / 0.192 |
| W2 baseline | 227.273 | 37.621 | 1171 / 372,767,105 | 2285 / 739 | 0.008 / 0.024 / 0.149 |
| W2 satellite | 284.047 | 41.721 | 1717 / 376,729,194 | 3166 / 966 | 0.008 / 0.014 / 0.345 |

Exact GET and HEAD counts cover the decorated catalog read seam. The HTTP PUT statistic covers all timed requests to the bucket, including journal and metadata, while the raw PUT column below isolates each captured payload. Object bytes count new retained versions. Post-drain exact raw reads are outside these totals.

### Publication phase profile

Times are seconds from buffer return to the named event, except the raw PUT and prediction node duration columns, which show elapsed service time. Each cell is p50 / p95 / max over 25 scored exposures.

| Arm | Durable admission | First raw PUT start | Raw PUT | Installed raw settled | Scene node start | Detection receipt | Prediction node start | Prediction node duration |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | 0.030 / 0.440 / 1.101 | 4.487 / 9.839 / 12.059 | 0.022 / 0.033 / 0.098 | 7.102 / 15.496 / 15.508 | 9.534 / 20.696 / 20.826 | 2.496 / 7.043 / 8.707 | — | — |
| W1 satellite | 0.033 / 0.714 / 1.396 | 6.155 / 13.160 / 13.745 | 0.023 / 0.074 / 0.081 | 7.258 / 14.128 / 14.780 | 44.072 / 90.644 / 90.966 | 2.274 / 3.928 / 6.784 | 45.410 / 91.874 / 92.469 | 0.859 / 1.427 / 2.099 |
| W2 baseline | 0.046 / 1.553 / 2.514 | 8.796 / 16.489 / 20.465 | 0.043 / 0.144 / 0.149 | 9.704 / 17.065 / 21.003 | 38.947 / 44.477 / 45.422 | 2.495 / 7.660 / 9.915 | — | — |
| W2 satellite | 0.046 / 0.717 / 0.840 | 10.479 / 15.830 / 17.902 | 0.045 / 0.135 / 0.138 | 10.913 / 16.670 / 18.805 | 84.421 / 86.579 / 87.112 | 2.200 / 7.900 / 9.487 | 85.044 / 87.519 / 87.836 | 0.531 / 0.997 / 7.833 |

The common bottleneck was waiting for the installed standard graph and its storage work. Median durable admission took 30–46 ms. The first raw PUT started 4.487–10.479 s after buffer return across the four arms, while a raw PUT took 22–45 ms at the median. Raw admission settled at a median of 7.102–10.913 s. The storage worker polls at a five-second idle interval and checks readiness, resumes groups and advances raw and centered work serially within each sweep. Individual capture-storage lifecycle lock waits reached 1.915–3.949 s across the measured arms. Centered publication waits reached 3.159–6.341 s. The measured pre-PUT wait includes time ahead of the request in those phases. Small spool peaks and short PUT times show that spool capacity and payload transfer throughput had headroom.

The standard graph falls further behind than raw admission. The scene node began at p95 20.696 s and 44.477 s in the W1 and W2 baselines. Its recorded p95 execution was 38.8 and 57.1 ms. In the satellite arms scene start p95 rose to 90.644 and 86.579 s as the lane peaked at 12 and 16 references. In W1 satellite the sampled lane count climbed from one at exposure 6 to ten at exposure 26. In W2 satellite it climbed from three to fifteen. Group publication spans, which include the serialized publisher gate, had p95 of 0.651–0.980 s across the four arms. The Edge detector still had individual slow receipts, but the active transient-frame count peaked at one in every arm. Median prediction node execution was below 0.9 s in both satellite arms. W2 had one 7.833 s node outlier. Most of the satellite delay was already present before those nodes started.

W2 baseline grew by 3.406 GiB RSS. Its peak RSS sample coincided with 3.488 GiB of GC-committed memory and a 3.397 GiB large-object heap. W2 satellite grew by 2.909 GiB. Its peak RSS sample had 2.221 GiB committed and a 1.719 GiB large-object heap. Both W2 arms exceeded the 1.5 GiB growth target. RSS fell from both peaks as the queues drained, and stayed above the pre-resume sample. The stored lane references and Silo spool held far fewer bytes than the process RSS growth. GC values describe the most recent collection.

A separate traced W2 baseline repeat sampled 976 large-object allocation ticks, totaling 4.937 GiB in 40 seconds. The largest allocation site was exact Silo reads in `SiloVerifier.ProbeBoundedAsync` at 1.659 GiB. Other sources included full-frame exposure measurement arrays (1.032 GiB), VirtualSky rendering and Bayer output (0.480 GiB), and the centered stack decoder and accumulators (0.672 GiB). The detector's three-frame input loads accounted for another 0.288 GiB. The trace used `dotnet-trace` 10.0.750501 with `gc-verbose,dotnet-sampled-thread-time`, starting about 45 seconds after the installed fixture loaded. The byte totals describe sampled allocations. They give no retained-object ownership proof at the RSS peak.

An isolated W2 baseline experiment sized the retained-read buffer to the known bounded length and returned the verified buffer directly. With the same harness and 28 exact raw readbacks, it allocated 34.684 GiB and grew 3.259 GiB RSS. The terminal p95 was 42.068 s, all 25 deadlines were missed, and drain was 32.608 s. The experiment still exceeded the RSS target and the five-second budget. The candidate retains the measurement harness and report.

The centered observer used the frozen future slot for exposure 4. The later slots were eligible in W1 baseline and stalled in the three other arms. All four windows published the single-exposure fallback with one actual contributor.

| Arm | Window / contributors | Future buffer to closure (s) | Closure to base (s) | Closure to reference layer (s) |
| --- | ---: | ---: | ---: | ---: |
| W1 baseline | Single / 1 | 2.392 | 7.858 | — |
| W1 satellite | Single / 1 | 5.197 | 4.909 | 4.997 |
| W2 baseline | Single / 1 | 4.052 | 13.825 | — |
| W2 satellite | Single / 1 | 4.571 | 16.877 | 22.678 |

### Per-exposure terminal latency

Values are seconds. A dagger marks an incomplete result, which counts as a miss regardless of publication time.

| Exposure | W1 baseline | W1 satellite | W2 baseline | W2 satellite |
| ---: | ---: | ---: | ---: | ---: |
| 3 | 8.685 | 10.422 | 8.256 | 18.951 † |
| 4 | 4.539 | 9.051 | 8.693 | 26.538 † |
| 5 | 9.092 | 13.285 | 13.987 | 32.963 † |
| 6 | 4.987 | 15.572 | 14.838 | 38.266 † |
| 7 | 9.431 | 18.229 | 17.363 | 40.578 † |
| 8 | 10.746 | 20.050 † | 17.604 | 44.854 † |
| 9 | 11.348 | 22.172 † | 18.046 | 72.084 † |
| 10 | 11.138 | 23.343 † | 30.048 | 77.676 † |
| 11 | 10.276 | 25.284 † | 36.726 | 79.664 † |
| 12 | 10.377 | 25.848 † | 37.700 | 84.909 † |
| 13 | 15.496 | 27.565 † | 40.099 | 86.033 † |
| 14 | 12.754 | 44.022 † | 39.129 | 87.978 † |
| 15 | 15.353 | 49.270 † | 41.209 | 88.421 † |
| 16 | 13.011 | 59.755 † | 42.566 | 89.644 † |
| 17 | 12.315 | 70.040 † | 41.447 | 89.599 † |
| 18 | 12.468 | 72.284 † | 42.493 | 88.010 † |
| 19 | 12.629 | 74.229 † | 45.611 | 88.683 † |
| 20 | 11.107 | 78.190 † | 45.815 | 88.575 † |
| 21 | 11.638 | 83.218 † | 44.913 | 86.768 † |
| 22 | 12.007 | 83.711 † | 44.879 | 86.664 † |
| 23 | 9.894 | 84.770 † | 43.376 | 87.249 † |
| 24 | 9.450 | 87.773 † | 42.022 | 87.885 † |
| 25 | 10.568 | 92.667 † | 39.931 | 87.628 † |
| 26 | 21.410 | 94.080 † | 39.296 | 88.468 † |
| 27 | 21.474 | 95.352 † | 37.208 | 88.478 † |

## Qualification boundary

This run establishes raw acquisition and exact custody at the measured 0.193–0.199 frames/s for the declared 28-exposure virtual ISS arms. Five-second installed result publication remains unqualified at both resolutions. The evidence supports a measurement-only slice. Moving raw wake-up earlier on its own would still leave the observed standard graph backlog, and the W2 RSS peaks need evidence about retained buffers before a production memory change can be justified.

The November measurements used eight frames, included satellite fault injections and ran the arms in one test process. Their drain and RSS growth provide historical context alongside these longer, process-isolated runs. They do not isolate the effect of #1170. Full-population coverage, broader contention and recovery, Slice 1 linkage, held-out actual-sensor accuracy, physical cameras and Pi 5 ARM64 qualification remain tracked by #1395 and its dependencies. [Slice 1 handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7267285595)
