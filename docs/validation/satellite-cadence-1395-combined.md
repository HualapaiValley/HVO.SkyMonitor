# Combined installed stock-Silo, full-population, crowded-sky, degraded-input, and contention satellite cadence qualification for #1395

Refs #1395

This report records the integrated Linux x64 software qualification that combines:

1. Installed standalone CameraAgent with versioned stock Silo (`MINIO_FS_OSYNC=on`, `DOTNET_gcServer=1`).
2. The full 16,754-object active orbital population (SGP4 initialization template cache and deferred interior projection from `#2354`) with batched 128-object full-catalog orbital surveys alongside the live 64-object / 64-track capture prediction step.
3. Crowded-sky `EdgeCrowdedV1` installed CameraAgent limits from `#2358` (64 tracks, 48 candidates, 3,072 alternatives, 2 MiB SQLite assessment cap).
4. Six deliberately degraded exposures (time inputs disabled, stale snapshot, missing snapshot, unqualified clock, unqualified astrometry, and causal read cancellation at the 2.0 s execution budget).
5. Concurrent ordinary storage/retention, space-weather notice lifecycle, HTTP 429 orbital-refresh halt, and 6-hour pass-planning contention against the 16,754-object snapshot.

The combined run exposed a deterministic O(K × raw-size) bottleneck on crowded exposures in `TransientWorkerService.PersistCausalBatchAsync`, where each candidate reservation re-downloaded and re-SHA-256-hashed all three immutable raw source frames from stock Silo and executed separate SQLite `FULL`-sync commits. This document reports paired before/after measurements on the same Linux x64 host and identical qualification harness (including capture-bound overlay readback inside the timed causal endpoint and separate installed-only vs. strict combined-with-survey completeness scoring), with all emitted manifests and `results.json` files verified via `sha256sum -c SHA256SUMS`.

## Workload manifest and hardware declaration

- **Hardware and OS:** Intel(R) Core(TM) i9-14900K (16 logical CPUs), 23.4 GiB RAM (`25,125,539,840` bytes), Ubuntu 24.04.5 LTS, Linux `6.8.0-151-generic` x86_64, ext4 filesystem.
- **Runtime and toolchain:** .NET SDK `10.0.402`, .NET runtime `10.0.15`, Release configuration, Server GC (`DOTNET_gcServer=1`).
- **Installed storage:** Disposable Docker stock Silo container (`docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329`) with `MINIO_FS_OSYNC=on`. Each arm runs in an isolated test process with fresh SQLite journals, fresh stock Silo bucket, and independent kernel `VmHWM` peak tracking.
- **Merge base (Before):** `development/v1` at `95edbac409ad540daa93d2773e90aecf3f486562` (unmodified `src/` tree `0f37b09c3f18c2156e81d621d3a612b83eda20d8`), built with the identical qualification harness overlaid (`tests/` tree `c4aa72aff3c8750027f3569d27e22ae07db7e92e`; see Reproduction below):
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `57D8804D2CE880FB346D7AB9322956A502D1C4ADA25C60FF73F628B2C07C8D9E`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `2FB815D9511C078E2493E983955A346079D35103AF61079F9181ACEA6E3061C2`
- **Candidate (After):** `agent/1395-combined-installed-full-pop-qual` (`src/` tree `3f779bd3fa1851885c59ba647e4d4114c4832cb5`, `tests/` tree `c4aa72aff3c8750027f3569d27e22ae07db7e92e`, built on top of `f6d856649ef5828aba355d226928c9e49e20876e` with atomic single-transaction `ReserveBatchAsync` in `SqliteTransientCandidateJournal` and single pre-serialized extraction payload persistence in `TransientWorkerService`):
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `0414E0121DC3973979098971CDE20DC3E729B5786466F63B4EC3BD56B5F8099A`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `633AE779464280207FFFF11D184ABE74B6EA120824C66119BC4DB436CEFDACC1`
- **Resolutions and cadence:** W1 (`1936 × 1216` Mono16, `4,708,352` bytes/frame) and W2 (`3096 × 2080` Bayer RGGB16, `12,879,360` bytes/frame), 1.0 s shutter, 5.0 s nominal arrival interval, 28 exposures per arm (2 warm-up, 25 scored, 1 trailing deadline sentinel).
- **Catalog and time-input digests:**
  - Full 16,754-object CSV SHA-256: `443DF54307EFFEBEC65171D0FE2A256282B9E0FF8E1A66337EE4CDD19FB9B102`
  - Active orbital snapshot manifest / payload SHA-256: `67C415BEE9104BBB14393FCC71C65B0B946A94099F9B1800153CD3FD1F594B73` / `027CF91F1ABAB5F4C83AAC7236653E4B3B8B37A66DB6DA2A9B1020BBC4C16535`
  - Stale 64-object snapshot manifest SHA-256: `B0B326F4F8AF848F52787BA839F37E38488912E000ABEEE460DE41BEFA8A90AA`
  - EOP / leap-seconds SHA-256: `A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B` / `DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433`
- **Fixed scenario and resolved configuration digests (identical Before and After):**
  - W1 scenario (`920` keyframes, `230` injected sources): `7F38FABFA90B7947CDE3B083C1E9797519FC4CC7201664007C6E1883A730F06D`
  - W2 scenario (`920` keyframes, `230` injected sources): `8AD1DB52F85127E879787440B365150EFA4D6C40693BFC4F8717C8CDC45C8954`
  - W1 baseline / satellite config SHA-256: `6D07FBEC751E0B59AAB7798E1487AD8820D5CC3E94669197C810A2DB3EE0D081` / `65B21715B84C084EB1F1BC7134B73151C1388CE74133B46F131D8173F4C97C2F`
  - W2 baseline / satellite config SHA-256: `0B02F01900D785267F038248AC7C7B5B08CF087FC0318C13FC5BD010DCEF933F` / `C49A7118284D8FBC7AD05B85C94D7B1E7C85F585F7EA1BBDCA1445AC978DED55`
- **Scored exposure schedule (ordinals 3–27):** 19 healthy exposures including 4 crowded scenes (`Crowded40` at ordinals 5, 17; `Crowded48` at ordinals 6, 18), trains, meteor crossings, aircraft, zenith, clipping, faint, and empty scenes, plus 6 deliberately degraded exposures (ordinals 10, 11, 12, 14, 15, 16).
- **Strict causal endpoint and dual completeness rules:**
  - **Installed-only causal completion:** Requires durable raw publication, completed `ProjectedScene`, succeeded causal transient detection, and (for satellite arms) `Complete` prediction status, completed `CadenceSatelliteLayer`, capture-bound overlay artifact readback (`capture-satellites-v1-layer`) from Silo with strict canonical parse and source-identity verification (`capture-satellites-v1-source` or status hash) inside the timed causal endpoint, plus `Compared` causal association when candidates exist. Under the December 2 deadline ruling, any incomplete assessment—including deliberately degraded exposures—counts as a miss in `Total misses`.
  - **Combined-with-survey completion (satellite arms only):** Evaluated independently from installed-only completion. Requires installed-only completion **and** a present full-population survey covering all `16,754` requested objects with `0` incomplete batches (`IncompleteBatches == 0`). Missing surveys never fall back to installed-only timing, and surveys with any incomplete batch are never credited as complete.

## Production bottleneck identified and bounded fix

On unmodified `development/v1` (`95edbac`), crowded exposures under `#2358`'s 48-candidate profile produced 24–37 transient candidates per frame. In `TransientWorkerService.PersistCausalBatchAsync`:

1. `SqliteTransientCandidateJournal.ReserveAsync` was invoked once per candidate in the batch, and each call ran `VerifySourcePairAsync` -> `SiloArtifactStorage.VerifyLiveRawPairAsync`, re-downloading and re-SHA-256-hashing all three immutable raw frames plus sidecars from stock Silo `K` separate times per frame (for a 37-candidate W2 frame, `37 × 3 × 12.88 MiB ≈ 1.43 GiB` of redundant Silo reads and hashing) and executing `K` separate SQLite `FULL`-sync commits.
2. `SqliteTransientRuntimeStore.PersistCausalExtractionAsync` re-serialized and re-hashed the multi-candidate `extraction` JSON `K` times per frame.

**Bounded atomic fix:**

- Added internal `SqliteTransientCandidateJournal.ReserveBatchAsync(reservations, cancellationToken)` so a single causal batch reads one `DEFERRED` snapshot, physically verifies each unique immutable raw source pair once within that single attempt (never caching verification across calls or retries), and commits all `K` new candidate reservations atomically inside one `BEGIN IMMEDIATE` SQLite transaction after re-verifying snapshot invariants, quarantine/conflict state, event-agent ownership, and lane capacity. Standalone `ReserveAsync` behavior is unchanged, and any subsequent or mixed batch call physically re-verifies every source required by a new reservation before committing.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs` verifying single-read Silo byte accounting across a 16-candidate atomic batch, existing-reservation replay with zero extra reads, atomic rollback and physical re-verification on `BeforeReservationCommit` failure, pre-cancelled token rejection, and all four physical-integrity regressions (published payload deleted, published payload corrupted, staged sidecar deleted, staged sidecar corrupted after reservation #1 — rejecting both new batches and mixed `[existing, new]` batches).

## Four-arm Before vs. After measurements

All four Before arms (`95edbac`), all four After arms, and two W1 After confirmation arms passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, `28/28` capture-bound overlay readback verifications on satellite arms, and `sha256sum -c SHA256SUMS` passing on every emitted directory. Latencies use nearest-rank percentiles across the 25 scored exposures; `Crowded max` is the maximum latency across the 4 crowded exposures (`Crowded40`/`Crowded48`).

### Installed-only causal scores (all arms)

| Arm | Revision | Complete | Healthy misses | Total misses | Installed terminal p50 / p95 / max (ms) | Crowded installed max (ms) | `causal/candidate` p95 / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | GC (0/1/2) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 982.2 / 3,297.0 / 3,392.2 | 3,392.2 | 3,017.4 / 3,129.0 | 945.8 | 102.99 | 16.87 | 1,252/198/189 | 0.872 | 3,960 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 983.7 / 1,442.3 / 1,443.9 | 1,443.9 | 1,176.1 / 1,189.8 | 944.2 | 95.47 | 16.45 | 1,073/166/162 | 0.924 | 3,092 |
| W1 baseline | After (confirm) | 25/25 | 0/25 | 0/25 | 984.8 / 1,366.4 / 1,444.7 | 1,444.7 | 1,112.0 / 1,168.6 | 948.7 | 95.91 | 14.19 | 940/179/176 | 0.938 | 3,092 |
| W1 satellite | Before | 19/25 | 0/19 | 6/25 | 1,603.4 / 3,483.1 / 3,949.7 | 3,949.7 | 2,977.4 / 3,355.6 | 1,718.3 | 159.93 | 54.36 | 1,938/338/226 | 1.048 | 5,115 |
| W1 satellite | After | 19/25 | 0/19 | 6/25 | 1,529.4 / 1,846.7 / 3,114.4 | 1,846.7 | 1,246.3 / 1,248.4 | 1,708.0 | 152.41 | 30.51 | 1,673/336/240 | 1.122 | 4,158 |
| W1 satellite | After (confirm) | 19/25 | 0/19 | 6/25 | 1,538.3 / 1,839.3 / 3,101.3 | 1,782.1 | 1,226.3 / 1,230.8 | 1,469.9 | 154.11 | 43.32 | 1,491/321/236 | 1.002 | 4,159 |
| W2 baseline | Before | 25/25 | 3/25 | 3/25 | 1,358.7 / 5,354.4 / 6,371.3 | 6,371.3 | 4,946.7 / 5,950.4 | 1,405.5 | 186.31 | 53.52 | 1,540/349/318 | 1.344 | 4,107 |
| W2 baseline | After | 25/25 | 0/25 | 0/25 | 1,358.0 / 1,663.4 / 1,733.2 | 1,733.2 | 1,195.8 / 1,206.2 | 1,412.3 | 143.72 | 42.33 | 1,714/221/192 | 1.404 | 3,095 |
| W2 satellite | Before | 19/25 | 3/19 | 9/25 | 2,125.0 / 6,541.4 / 7,594.5 | 7,594.5 | 5,780.0 / 6,244.1 | 2,006.8 | 260.07 | 72.08 | 2,016/500/427 | 1.572 | 5,124 |
| W2 satellite | After | 19/25 | 0/19 | 6/25 | 2,131.4 / 2,698.1 / 3,413.0 | 2,698.1 | 1,351.5 / 1,375.3 | 2,265.3 | 226.63 | 56.65 | 1,487/422/358 | 1.729 | 4,171 |

### Strict combined-with-survey scores (satellite arms)

Baseline arms do not run orbital surveys and are not scored here. For satellite arms, `Complete (with survey)` requires installed-only completion **and** a complete 16,754-object survey with `0` incomplete batches (`IncompleteBatches == 0`).

| Arm | Revision | Complete (with survey) | Healthy misses (with survey) | Total misses (with survey) | Incomplete scored surveys (max batches) | Combined-with-survey p50 / p95 / max (ms) | Crowded combined max (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 satellite | Before | 16/25 | 3/19 | 9/25 | 3 (max 1) | 1,619.3 / — / 3,949.7 (n=19) | 3,949.7 |
| W1 satellite | After | 17/25 | 2/19 | 8/25 | 2 (max 1) | 1,553.6 / 1,846.7 / 3,114.4 (n=20) | 1,846.7 |
| W1 satellite | After (confirm) | 18/25 | 1/19 | 7/25 | 1 (max 1) | 1,602.9 / 1,839.3 / 3,101.3 (n=21) | 1,782.1 |
| W2 satellite | Before | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,127.0 / 6,541.4 / 7,594.5 (n=22) | 7,594.5 |
| W2 satellite | After | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,132.5 / 2,698.1 / 3,413.0 (n=22) | 2,698.1 |

### Key Before vs. After takeaways and allocation accounting

- **W2 satellite combined arm:** Healthy installed misses dropped from `3/19` to `0/19` (and strict combined-with-survey healthy misses also dropped from `3/19` to `0/19`, with `0` incomplete survey batches); total misses dropped from `9/25` to `6/25` (only the 6 deliberately degraded exposures). Installed terminal max dropped by `55.1%` (`7,594.5 -> 3,413.0 ms`), crowded-sky max dropped by `64.5%` (`7,594.5 -> 2,698.1 ms`), `hvo.transient.worker.duration/causal/candidate` p95/max dropped by `76.6%` / `78.0%` (`5,780.0 / 6,244.1 -> 1,351.5 / 1,375.3 ms`), exact Silo GETs dropped by `953` (`5,124 -> 4,171`), CPU dropped by `33.44 s` (`260.07 -> 226.63 s`), and managed allocations dropped by `15.43 GiB` (`72.08 -> 56.65 GiB`).
- **W2 baseline arm:** Healthy misses dropped from `3/25` to `0/25`, terminal max dropped by `72.8%` (`6,371.3 -> 1,733.2 ms`), `causal/candidate` p95/max dropped by `75.8%` / `79.7%` (`4,946.7 / 5,950.4 -> 1,195.8 / 1,206.2 ms`), exact Silo GETs dropped by `1,012` (`4,107 -> 3,095`), CPU dropped by `42.59 s` (`186.31 -> 143.72 s`), and managed allocations dropped by `11.19 GiB` (`53.52 -> 42.33 GiB`).
- **W1 baseline and satellite arms:** Crowded-sky installed max dropped by `57.4%` (`3,392.2 -> 1,443.9 ms`) in W1 baseline and `53.2%` (`3,949.7 -> 1,846.7 ms`) in W1 satellite, with `0/25` baseline misses and `0/19` healthy installed satellite misses. Exact Silo GETs dropped by `868` (baseline) and `957` (satellite). Under strict combined-with-survey scoring, W1 satellite recorded `1–2` scored frames (ordinals 3 and 26 in After run 1; 3 scored frames in Before) with `1` `IncompleteInterval` survey batch each; those frames are honestly excluded from combined-with-survey credit (`17–18/25` complete, `1–2/19` healthy combined-with-survey misses) while remaining `19/25` complete (`0/19` healthy misses) on the installed-only score.
- **W1 managed allocation accounting (confirming multi-run data):** In these paired runs on the 16-CPU host, total managed allocations (`GC.GetTotalAllocatedBytes(precise: true)`) **decreased** from Before to After on all four arms (`W1 baseline`: `16.87 -> 16.45 / 14.19 GiB`; `W1 satellite`: `54.36 -> 30.51 / 43.32 GiB`; `W2 baseline`: `53.52 -> 42.33 GiB`; `W2 satellite`: `72.08 -> 56.65 GiB`). Comparing the two identical `W1 satellite After` runs (`30.51 GiB` vs. `43.32 GiB`, a `12.81 GiB` / `+42.0%` swing on the exact same compiled binaries and identical `manifest.json` SHA-256 `3423B720...` with identical `169` candidates, `8,391` compared alternatives, `7,685,918` vs. `7,687,972` survey probes, `458` vs. `458` Silo publishes, `4,158` vs. `4,159` exact Silo GETs, `152.41 s` vs. `154.11 s` CPU, fewer Gen0/1/2 collections `1,491/321/236` vs. `1,673/336/240`, and lower `VmHWM` `1.002` vs. `1.122 GiB`)—alongside `W1 baseline After` (`16.45` vs. `14.19 GiB` on identical `3,092` GETs)—demonstrates that single-run process-wide `GC.GetTotalAllocatedBytes(precise: true)` under `.NET 10` Server GC (16 heaps with DATAS dynamic heap/budget adaptation and multi-threaded S3/HTTP/survey buffer churn) exhibits multi-GiB run-to-run variance independent of the production fix, explaining the earlier single-run W1 allocation swing.
- **OS `VmHWM` note on 16-CPU Server GC:** On this 16-logical-CPU host with `DOTNET_gcServer=1`, `W2 satellite` peak `VmHWM` reached `1.572 GiB` (Before) and `1.729 GiB` (After) due to 16 Server GC heaps rather than the 12-CPU host's `1.457 GiB` ceiling; memory headroom on constrained target hardware remains gated on actual Raspberry Pi 5 ARM64 measurements (`#1171`).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `p50 / p95 / max (ms)`. `publicationLayerMs` measures elapsed time through capture-bound overlay artifact readback and strict canonical validation.

| Stage | W1 baseline (After) | W1 satellite (After) | W2 baseline (After) | W2 satellite (After) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`) | 15.2 / 24.2 / 31.2 | 22.7 / 46.7 / 55.0 | 24.1 / 41.4 / 54.9 | 32.7 / 53.9 / 55.1 |
| Durable Silo raw visibility (`durableSiloRawMs`) | 379.7 / 455.6 / 457.1 | 454.6 / 459.1 / 472.2 | 602.4 / 607.5 / 607.8 | 609.5 / 756.6 / 763.4 |
| Retained projected scene (`projectedSceneMs`) | 906.4 / 987.9 / 1,135.5 | 911.7 / 991.9 / 998.3 | 1,358.0 / 1,663.4 / 1,733.2 | 1,440.5 / 1,738.6 / 1,890.3 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`) | 983.7 / 1,442.3 / 1,443.9 | 1,060.3 / 1,530.2 / 1,592.7 | 1,061.0 / 1,591.0 / 1,596.2 | 1,145.2 / 1,745.4 / 1,750.4 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`) | — | 148.5 / 193.7 / 233.8 | — | 159.6 / 232.5 / 272.4 |
| Durable orbital prediction visibility (`orbitalPredictionMs`) | — | 1,294.7 / 1,518.4 / 1,589.8 | — | 1,825.1 / 2,195.5 / 2,341.7 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 722.6 / 816.3 / 897.1 | — | 713.0 / 811.5 / 814.1 |
| Capture-bound satellite overlay readback (`publicationLayerMs`) | — | 1,528.7 / 1,838.2 / 3,114.3 | — | 2,130.7 / 2,689.1 / 3,413.0 |
| Causal satellite association (`causalAssociationMs`, n=22/23) | — | 1,515.9 / 1,828.2 / 3,102.6 | — | 2,044.9 / 2,499.2 / 3,401.9 |
| Causal association worker (`causal_satellite.latency`, p50/p95/max*) | — | 52.3 / 186.2 / 2,006.8 | — | 56.3 / 104.4 / 2,007.6 |

*\*`causal_satellite.latency` max (`~2,006.8–2,007.6 ms`) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Every non-degraded full-population survey (`22` scored frames per satellite arm, `24` total including warm-up/sentinel) visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`p50 = 713–723 ms`). Under the strict combined-with-survey completeness rule, W1 satellite After run 1 had `2/22` scored survey frames (ordinals 3 and 26, `1` `IncompleteInterval` batch each; `1/22` in confirm) excluded from combined-with-survey credit, while W2 satellite recorded `0/24` incomplete survey batches.

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.09 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), every capture reopened and validated its capture-bound overlay artifact (`40.2–42.5 KB` on rendered exposures; `342 B` canonical empty overlay bound to status hash on unavailable exposures), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody:

| Ordinal | Scene | W1 satellite outcome (After) | W2 satellite outcome (After) | Installed terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`907 KB`), `Compared`, overlay `41.9 KB` | `34` cand × `52` trk = `1,768` alts (`1,006 KB`), `Compared`, overlay `42.5 KB` | 1,773.8 / 2,308.2 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`1,015 KB`), `Compared`, overlay `41.9 KB` | `37` cand × `52` trk = `1,924` alts (`1,090 KB`), `Compared`, overlay `42.5 KB` | 1,846.7 / 2,698.1 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | 1,295.5 / 1,666.9 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | 1,367.6 / 1,973.6 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | 1,445.2 / 1,822.1 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified`, overlay `40.7 KB` | `Complete/None`, `ClockUnqualified`, overlay `41.2 KB` | 1,596.2 / 2,132.5 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry`, overlay `40.7 KB` | `Complete/None`, `UnqualifiedAstrometry`, overlay `41.1 KB` | 1,600.9 / 1,979.6 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `1,999.8 ms`), overlay `40.7 KB` | `Complete/None`, `Deadline` (cancelled read `2,001.1 ms`), overlay `40.7 KB` | 3,114.4 / 3,413.0 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`705 KB`), `Compared`, overlay `40.2 KB` | `27` cand × `51` trk = `1,377` alts (`795 KB`), `Compared`, overlay `40.7 KB` | 1,696.9 / 2,285.8 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,058 KB`), `Compared`, overlay `40.2 KB` | `32` cand × `51` trk = `1,632` alts (`932 KB`), `Compared`, overlay `40.7 KB` | 1,763.6 / 2,391.1 |

Post-drain retained reassessment on exposure `6` (`Crowded48`) also succeeded on both satellite arms without mutating the original causal assessment or deadline record (`W1`: `A362E2EAFDE756E2238E5113A5C666EBAFB496A502D66C52C1ED61C58249AE08`; `W2`: `033E234F1FA6689C0E6AD6F4C49D862972080310B5C6A2A3D32A573E32D1A4BF`).

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 699.8 → 773.2 | 2,032.7 → 1,028.7 | — | 1 / 2 / 1 / 0 | 1,299.5 → 1,284.3 | 1,237 / 139.4 |
| W1 satellite | Before → After | 758.9 → 852.4 | 1,715.2 → 2,027.5 | 1,749.5 → 2,061.0 | 1 / 2 / 1 / 1 | 2,219.3 → 1,863.1 | 1,776 / 162.9 |
| W2 baseline | Before → After | 1,245.5 → 1,208.4 | 2,877.8 → 2,951.4 | — | 1 / 2 / 1 / 0 | 2,299.1 → 2,057.3 | 1,236 / 361.9 |
| W2 satellite | Before → After | 1,523.1 → 1,378.4 | 2,734.5 → 3,032.1 | 2,804.1 → 3,086.8 | 1 / 2 / 1 / 1 | 3,022.0 → 2,868.6 | 1,789 / 385.4 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (`20.1–49.4 ms` each in W2 satellite) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`52.7–130.0 ms` each, `29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

All four Before arms, all four After arms, and both W1 After confirmation arms passed `sha256sum -c SHA256SUMS`:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `73B0BD664EDF23450E9FC2C739E93A56E72601E5F1854D7E55BE368EC0137F74` | `D4DBB5767DA10493414BF8C736476F2E091E6A1583DF5D53DBD4F946F0072BD2` |
| W1 baseline | After | `36F4856A3C74000B5DBD4F61FD20103A96D7D809317C5D535C3388D4C3944A64` | `50B50F9F6A11EA869BB506847635D1EF66B547B2B867DB941EEEFB50B734E355` |
| W1 baseline | After (confirm) | `36F4856A3C74000B5DBD4F61FD20103A96D7D809317C5D535C3388D4C3944A64` | `3F8062FF7AB52DE51D24387357E30B569B54D5D04C23FE2AAE8C274D672B356C` |
| W1 satellite | Before | `7FDB95C3D2519474BE4B3AC2C8C712361DCDF6C445D69E885ACFE98E8832BCFC` | `8D17165EA35D1139CE7BC2478C75CE55433B2E3D78CA833AB0882FFEDA7FACBE` |
| W1 satellite | After | `3423B720543281C75012B15AA9C859C9A12062AE5BF2868C60AE9D62F71457E4` | `13AE7394B79386112A96836F155F8BD8252AEE7DC705C9CD71D7CDA642F5732C` |
| W1 satellite | After (confirm) | `3423B720543281C75012B15AA9C859C9A12062AE5BF2868C60AE9D62F71457E4` | `D5486E35A2A71DE1C65AD5A5F09B2103BE0A1535E95FBBC2384A4D56EABEBF31` |
| W2 baseline | Before | `2BB62939BB0B72D7A7D5DA5D489845330AF89E2F5A4BA0A9506CD484F059B41C` | `1F0062DC01C00F0D194AE8E794072079720EA9448420289436C1DA3E62AF021F` |
| W2 baseline | After | `177B29ED79A21E43AAFA7BF2329C10F6960C1C39B9054B2EC234383C8D55D7BB` | `6E96303979167EB472FCF8780126647BAB38C3B085D9BC48F6EFB3BBB19809CB` |
| W2 satellite | Before | `97DA9C0DAA2A39153AE95BFD35A5B384DCA5E7E57C7C8F0AAA9D22349BB96A88` | `37B106498227B403B141095C0462C32C5AA16CF0CCB2572AD1ACDE169DFA5223` |
| W2 satellite | After | `196A22401DF9D4D11E0E1C6FFAA338E1C67940D4DAA9C27822B02DF7D17F88D4` | `3E58DA9F882AA633A300E7B16560DFD7397BCB9D239CCCF6A52D00E846BBBBB6` |

## Reproduction

### Candidate (After) arms

Build the Release integration test project once, then run each Manual arm in an isolated process against a disposable Linux Docker daemon with `DOTNET_gcServer=1`:

```bash
set -euo pipefail
export MSBUILDDISABLENODEREUSE=1
unset DOCKER_HOST
export DOTNET_gcServer=1
export HVO_RUN_SILO_COMBINED_CADENCE_1395=1
export HVO_1395_BASELINE=95edbac409ad540daa93d2773e90aecf3f486562
export HVO_1395_CANDIDATE="$(git rev-parse HEAD)"
export HVO_1395_COMBINED_EVIDENCE_ROOT=/tmp/hvo-1395-combined/after
mkdir -p "$HVO_1395_COMBINED_EVIDENCE_ROOT" && chmod 0700 "$HVO_1395_COMBINED_EVIDENCE_ROOT"

project=tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/HVO.SkyMonitor.CameraAgent.IntegrationTests.csproj
dotnet build "$project" -c Release -warnaserror
for arm in CombinedW1Baseline CombinedW1Satellite CombinedW2Baseline CombinedW2Satellite; do
  dotnet test "$project" --no-build -c Release \
    --filter "FullyQualifiedName~SatelliteCadenceCombinedQualificationTests.${arm}"
done

for dir in "$HVO_1395_COMBINED_EVIDENCE_ROOT"/*/; do
  (cd "$dir" && sha256sum -c SHA256SUMS)
done
```

### Merge-base (Before) arms using the identical harness

Create a detached worktree at merge base `95edbac409ad540daa93d2773e90aecf3f486562`, overlay only the eight integration-test harness files from the candidate revision while leaving `src/` completely unmodified, build Release, and run the same four arms:

```bash
set -euo pipefail
SRC_WT="$(pwd)"
B4_WT="/tmp/hvo-1395-before-wt"
git worktree add --detach "$B4_WT" 95edbac409ad540daa93d2773e90aecf3f486562
trap 'cd "$SRC_WT" && git worktree remove --force "$B4_WT"' EXIT

for rel in \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/AssemblyHooks.cs \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SatelliteCadenceCombinedQualificationSupport.cs \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SatelliteCadenceCombinedQualificationTests.cs \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SatelliteCadenceCombinedQualificationUnitTests.cs \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SiloStockStoreTests.Installed.cs \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SiloStockStoreTests.SatelliteCadence.cs \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SiloStockStoreTests.SatelliteCadenceSustained1395.cs \
  tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SiloStockStoreTests.cs; do
  cp "$SRC_WT/$rel" "$B4_WT/$rel"
done

cd "$B4_WT"
export MSBUILDDISABLENODEREUSE=1
unset DOCKER_HOST
export DOTNET_gcServer=1
export HVO_RUN_SILO_COMBINED_CADENCE_1395=1
export HVO_1395_BASELINE=95edbac409ad540daa93d2773e90aecf3f486562
export HVO_1395_CANDIDATE=95edbac409ad540daa93d2773e90aecf3f486562
export HVO_1395_COMBINED_EVIDENCE_ROOT=/tmp/hvo-1395-combined/before
mkdir -p "$HVO_1395_COMBINED_EVIDENCE_ROOT" && chmod 0700 "$HVO_1395_COMBINED_EVIDENCE_ROOT"

project=tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/HVO.SkyMonitor.CameraAgent.IntegrationTests.csproj
dotnet build "$project" -c Release -warnaserror
for arm in CombinedW1Baseline CombinedW1Satellite CombinedW2Baseline CombinedW2Satellite; do
  dotnet test "$project" --no-build -c Release \
    --filter "FullyQualifiedName~SatelliteCadenceCombinedQualificationTests.${arm}"
done

for dir in "$HVO_1395_COMBINED_EVIDENCE_ROOT"/*/; do
  (cd "$dir" && sha256sum -c SHA256SUMS)
done
```

## Qualification boundary and remaining open items

**`#1395` remains open.** This combined run closes the Linux x64 integrated software measurement gap for installed stock Silo + full 16,754-object survey + crowded-sky 64-track/48-candidate + degraded-input + ordinary contention, and eliminates the crowded-sky Silo raw re-verification bottleneck while preserving atomic physical evidence validation. Remaining open items:

1. **Full-population survey `IncompleteInterval` batches and live selection contract:** Under strict combined-with-survey scoring, W1 satellite still observes `1–2` scored survey frames with `1` `IncompleteInterval` batch each (`17–18/25` complete with survey vs. `19/25` installed-only). In addition, the live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
2. **Synchronous-write and memory headroom across target hosts:** While the 16-CPU ext4 host recorded `0/25` W2 baseline and `0/19` W2 satellite healthy misses after the fix, earlier 12-CPU measurements observed sporadic ~15 s ext4/`MINIO_FS_OSYNC=on` writeback stalls, and 16-heap Server GC reached `1.729 GiB` `VmHWM` on `W2 satellite`. Storage flush-pacing and memory budgets require target-hardware qualification.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
