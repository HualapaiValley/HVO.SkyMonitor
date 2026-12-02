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

## Qualification boundary

The five-second cadence remains unqualified. The Linux x64 measurements describe eight frames per arm, and sustained queue and memory behavior needs a longer workload. #1395 still tracks physical cameras, Pi 5 ARM64 cadence, the held-out actual-sensor confuser and meteor cohort, representative orbital coverage and contention, and linkage to the Slice 1 cadence harness. [Slice 1 handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7267285595)
