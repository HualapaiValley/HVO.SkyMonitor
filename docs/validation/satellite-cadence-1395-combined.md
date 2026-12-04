# Combined installed stock-Silo, full-population, crowded-sky, degraded-input, and contention satellite cadence qualification for #1395

Refs #1395

This report records the integrated Linux x64 software qualification that combines:

1. Installed standalone CameraAgent with versioned stock Silo (`MINIO_FS_OSYNC=on`, `DOTNET_gcServer=1`).
2. The full 16,754-object active orbital population (SGP4 initialization template cache and deferred interior projection from `#2354`) with batched 128-object full-catalog orbital surveys alongside the live 64-object / 64-track capture prediction step.
3. Crowded-sky `EdgeCrowdedV1` installed CameraAgent limits from `#2358` (64 tracks, 48 candidates, 3,072 alternatives, 2 MiB SQLite assessment cap).
4. Six deliberately degraded exposures (time inputs disabled, stale snapshot, missing snapshot, unqualified clock, unqualified astrometry, and causal read cancellation at the 2.0 s execution budget).
5. Concurrent ordinary storage/retention, space-weather notice lifecycle, HTTP 429 orbital-refresh halt, and 6-hour pass-planning contention against the 16,754-object snapshot.

The combined run exposed a deterministic O(K × raw-size) bottleneck on crowded exposures in `TransientWorkerService.PersistCausalBatchAsync`, where each candidate reservation re-downloaded and re-SHA-256-hashed all three immutable raw source frames from stock Silo and executed separate SQLite `FULL`-sync commits. This document reports paired before/after measurements on the same Linux x64 host and identical qualification harness (including capture-bound overlay readback inside the timed causal endpoint and separate installed-only vs. strict combined-with-survey completeness scoring), with all emitted manifests and `results.json` files verified via `sha256sum -c SHA256SUMS` inside the sealed local qualification output directories.

## Workload manifest and hardware declaration

- **Hardware and OS:** Intel(R) Core(TM) i9-14900K (16 logical CPUs), 23.4 GiB RAM (`25,125,539,840` bytes), Ubuntu 24.04.5 LTS, Linux `6.8.0-151-generic` x86_64, ext4 filesystem.
- **Runtime and toolchain:** .NET SDK `10.0.402`, .NET runtime `10.0.15`, Release configuration, Server GC (`DOTNET_gcServer=1`).
- **Installed storage:** Disposable Docker stock Silo container (`docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329`) with `MINIO_FS_OSYNC=on`. Each arm runs in an isolated test process with fresh SQLite journals, fresh stock Silo bucket, and independent kernel `VmHWM` peak tracking.
- **Merge base (Before):** `development/v1` at `95edbac409ad540daa93d2773e90aecf3f486562` (unmodified `src/` tree `0f37b09c3f18c2156e81d621d3a612b83eda20d8`), built with the 8-file qualification harness overlay (`tests/` tree `19d9c0b0df25a7c49f3cead555a766e85504563b`, which excludes unit-only `TransientCandidateBatchVerificationTests.cs`; see Reproduction below):
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `859F6F6E66ADAAAD022C13972B72E5C81D662841E4BE716173874A01403E0B79`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `D1F8C2962EA84B04AB286CA8F8CED763634E95336B695C2E6389729E7D1A511D`
- **Candidate (After):** `agent/1395-combined-installed-full-pop-qual` (`src/` tree `905b56a7e42434252df6e25c4ff2f9841e033d19`, `tests/` tree `c41175b77ea79d7c18a5cef7c3a7234157e3ca68`, built on top of `14706f49abc6f222e48a3f2b4a53215320b853a2` with atomic single-transaction `ReserveBatchAsync`, pre-write whole-batch capacity validation, non-spinning unreadable-snapshot replay handling, single pre-serialized extraction payload persistence, and pinned 16,754-object survey scoring):
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `3A18B2AD466D6279334CE528BFAA2ABD16DE0900BC1BEC620081B503E9B037FF`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `E255F0B49A419728145EC0A793B65B6E75EAE42BF590022BFB84F41B785D872A`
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
  - **Combined-with-survey completion (satellite arms only):** Evaluated independently from installed-only completion. Requires installed-only completion **and** a present full-population survey enforcing the pinned `16,754`-object population count (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`). Missing surveys never fall back to installed-only timing, short fully visited surveys (e.g., 64-of-64) are rejected, and surveys with any incomplete batch are never credited as complete.

## Production bottleneck identified and bounded fix

On unmodified `development/v1` (`95edbac`), crowded exposures under `#2358`'s 48-candidate profile produced 24–37 transient candidates per frame. In `TransientWorkerService.PersistCausalBatchAsync`:

1. `SqliteTransientCandidateJournal.ReserveAsync` was invoked once per candidate in the batch, and each call ran `VerifySourcePairAsync` -> `SiloArtifactStorage.VerifyLiveRawPairAsync`, re-downloading and re-SHA-256-hashing all three immutable raw frames plus sidecars from stock Silo `K` separate times per frame (for a 37-candidate W2 frame, `37 × 3 × 12.88 MiB ≈ 1.43 GiB` of redundant Silo reads and hashing) and executing `K` separate SQLite `FULL`-sync commits.
2. `SqliteTransientRuntimeStore.PersistCausalExtractionAsync` re-serialized and re-hashed the multi-candidate `extraction` JSON `K` times per frame.

**Bounded atomic fix:**

- Added internal `SqliteTransientCandidateJournal.ReserveBatchAsync(reservations, cancellationToken)` so a single causal batch reads one `DEFERRED` snapshot, physically verifies each unique immutable raw source pair once within that single attempt (never caching verification across calls or retries), validates all snapshot invariants, quarantine/conflict state, intra-batch and stored event-agent ownership, and cumulative projected lane capacity for the entire batch **before** executing the first SQLite write, and commits all `K` new candidate reservations atomically inside one `BEGIN IMMEDIATE` SQLite transaction. Existing reservations resolved on an unreadable durable source row are preserved directly without spin-retrying while holding the raw-ingress lifecycle lock, whereas any new candidate referencing an unreadable durable source row is immediately quarantined and rejected. Standalone `ReserveAsync` behavior is unchanged, and any subsequent or mixed batch call physically re-verifies every source required by a new reservation before committing.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs` verifying single-read Silo byte accounting across a 16-candidate atomic batch, existing-reservation replay with zero extra reads, atomic rollback and physical re-verification on `BeforeReservationCommit` failure, pre-cancelled token rejection, unreadable durable source row handling on both deferred and immediate paths (immediate `Existing` return for existing reservations and immediate rejection without looping for new reservations), pre-write cumulative count/byte capacity rejection with zero SQLite writes, intra-batch and stored-event event-agent conflict rejection with zero writes, and all four physical-integrity regressions (published payload deleted, published payload corrupted, staged sidecar deleted, staged sidecar corrupted after reservation #1 — rejecting both new batches and mixed `[existing, new]` batches).

## Four-arm Before vs. After measurements

All four paired Before arms (`95edbac` + 8-file harness overlay) and all four After arms passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, `28/28` capture-bound overlay readback verifications on satellite arms, and `sha256sum -c SHA256SUMS` passing on every emitted local directory. Latencies use nearest-rank percentiles across the 25 scored exposures; `Crowded max` is the maximum latency across the 4 crowded exposures (`Crowded40`/`Crowded48`).

### Installed-only causal scores (all arms)

| Arm | Revision | Complete | Healthy misses | Total misses | Installed terminal p50 / p95 / max (ms) | Crowded installed max (ms) | `causal/candidate` p95 / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | GC (0/1/2) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 1,135.0 / 4,228.8 / 4,327.8 | 4,327.8 | 3,876.8 / 3,969.7 | 1,068.3 | 126.64 | 15.92 | 1,477/175/172 | 0.875 | 3,986 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 984.3 / 1,290.8 / 1,444.0 | 1,444.0 | 1,073.4 / 1,192.2 | 895.5 | 98.72 | 16.92 | 928/205/200 | 0.874 | 3,095 |
| W1 satellite | Before | 17/25 | 2/19 | 8/25 | 1,832.2 / 4,049.9 / 4,203.9 | 4,203.9 | 3,541.4 / 3,683.4 | 2,036.5 | 191.95 | 46.89 | 1,690/373/259 | 1.023 | 5,127 |
| W1 satellite | After | 19/25 | 0/19 | 6/25 | 1,532.0 / 1,783.6 / 3,110.0 | 1,783.6 | 1,131.0 / 1,160.8 | 1,732.2 | 150.04 | 55.08 | 1,699/330/227 | 1.052 | 4,194 |
| W2 baseline | Before | 25/25 | 3/25 | 3/25 | 1,440.4 / 6,129.6 / 6,870.1 | 6,870.1 | 5,743.0 / 6,214.6 | 1,648.0 | 205.99 | 54.86 | 1,312/364/341 | 1.360 | 4,112 |
| W2 baseline | After | 25/25 | 0/25 | 0/25 | 1,359.1 / 1,595.0 / 1,731.3 | 1,731.3 | 1,223.1 / 1,283.7 | 1,422.0 | 139.87 | 43.43 | 1,772/199/171 | 1.400 | 3,059 |
| W2 satellite | Before | 19/25 | 3/19 | 9/25 | 2,055.7 / 5,929.5 / 6,667.3 | 6,667.3 | 5,278.8 / 5,892.5 | 2,270.3 | 257.42 | 87.05 | 1,986/513/434 | 1.446 | 5,271 |
| W2 satellite | After | 19/25 | 0/19 | 6/25 | 2,985.9 / 3,598.9 / 3,611.9 | 3,611.9 | 2,091.9 / 2,117.2 | 3,542.1 | 343.87 | 75.83 | 1,787/466/398 | 1.536 | 4,130 |

### Strict combined-with-survey scores (satellite arms)

Baseline arms do not run orbital surveys and are not scored here. For satellite arms, `Complete (with survey)` requires installed-only completion **and** a complete 16,754-object survey (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`).

| Arm | Revision | Complete (with survey) | Healthy misses (with survey) | Total misses (with survey) | Incomplete scored surveys (max batches) | Combined-with-survey p50 / p95 / max (ms) | Crowded combined max (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 satellite | Before | 16/25 | 3/19 | 9/25 | 1 (max 1) | 1,836.2 / 3,694.2 / 4,049.9 (n=21) | 4,049.9 |
| W1 satellite | After | 18/25 | 1/19 | 7/25 | 1 (max 1) | 1,599.3 / 1,783.6 / 3,110.0 (n=21) | 1,783.6 |
| W2 satellite | Before | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,057.9 / 5,929.5 / 6,667.3 (n=22) | 6,667.3 |
| W2 satellite | After | 19/25 | 0/19 | 6/25 | 0 (max 0) | 3,003.3 / 3,598.9 / 3,611.9 (n=22) | 3,611.9 |

### Key Before vs. After takeaways and allocation accounting

- **W2 satellite combined arm:** Healthy installed misses dropped from `3/19` to `0/19` (and strict combined-with-survey healthy misses also dropped from `3/19` to `0/19`, with `0` incomplete survey batches); total misses dropped from `9/25` to `6/25` (only the 6 deliberately degraded exposures). Installed terminal max dropped by `45.8%` (`6,667.3 -> 3,611.9 ms`), crowded-sky max dropped by `45.8%` (`6,667.3 -> 3,611.9 ms`), `hvo.transient.worker.duration/causal/candidate` p95/max dropped by `60.4%` / `64.1%` (`5,278.8 / 5,892.5 -> 2,091.9 / 2,117.2 ms`), exact Silo GETs dropped by `1,141` (`5,271 -> 4,130`), and total managed allocations dropped by `11.22 GiB` (`87.05 -> 75.83 GiB`). Process CPU (`257.42 -> 343.87 s`) and median latency (`2,055.7 -> 2,985.9 ms`) were higher in this single After pass while still staying inside the 5.0 s cadence deadline on all 19 healthy frames.
- **W2 baseline arm:** Healthy misses dropped from `3/25` to `0/25`, terminal max dropped by `74.8%` (`6,870.1 -> 1,731.3 ms`), `causal/candidate` p95/max dropped by `78.7%` / `79.3%` (`5,743.0 / 6,214.6 -> 1,223.1 / 1,283.7 ms`), exact Silo GETs dropped by `1,053` (`4,112 -> 3,059`), CPU dropped by `66.12 s` (`205.99 -> 139.87 s`), and managed allocations dropped by `11.43 GiB` (`54.86 -> 43.43 GiB`).
- **W1 baseline and satellite arms:** Crowded-sky installed max dropped by `66.6%` (`4,327.8 -> 1,444.0 ms`) in W1 baseline and `57.6%` (`4,203.9 -> 1,783.6 ms`) in W1 satellite, with `0/25` baseline misses and `0/19` healthy installed satellite misses (Before W1 satellite also recorded `ClippedTrack` on clipping ordinals 13 and 26, resulting in `2/19` healthy installed misses). Exact Silo GETs dropped by `891` (`3,986 -> 3,095`) in W1 baseline and `933` (`5,127 -> 4,194`) in W1 satellite, and CPU dropped by `27.92 s` (`126.64 -> 98.72 s`) and `41.91 s` (`191.95 -> 150.04 s`) respectively. Under strict combined-with-survey scoring, W1 satellite recorded `1` scored frame with `1` `IncompleteInterval` survey batch in both Before (ordinal 18) and After (ordinal 8); that frame is excluded from combined-with-survey credit (`18/25` complete, `1/19` healthy combined-with-survey misses After) while remaining `19/25` complete (`0/19` healthy misses) on the installed-only score.
- **Process-wide managed allocation and GC accounting (Before -> After):** Measured process-wide managed allocations (`GC.GetTotalAllocatedBytes(precise: true)`) and GC collection counts (`Gen0/Gen1/Gen2`) in this paired run were: `W1 baseline` `15.92 -> 16.92 GiB` (`1,477/175/172 -> 928/205/200`), `W1 satellite` `46.89 -> 55.08 GiB` (`1,690/373/259 -> 1,699/330/227`), `W2 baseline` `54.86 -> 43.43 GiB` (`1,312/364/341 -> 1,772/199/171`), and `W2 satellite` `87.05 -> 75.83 GiB` (`1,986/513/434 -> 1,787/466/398`). Total managed allocations decreased on both W2 arms and increased on both W1 arms in this single paired pass; per-subsystem allocation attribution was not instrumented separately.
- **OS `VmHWM` note on 16-CPU Server GC:** On this 16-logical-CPU host with `DOTNET_gcServer=1`, `W2 satellite` peak `VmHWM` reached `1.446 GiB` (Before) and `1.536 GiB` (After); memory headroom on constrained target hardware remains gated on actual Raspberry Pi 5 ARM64 measurements (`#1171`).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `p50 / p95 / max (ms)`. `publicationLayerMs` measures elapsed time through capture-bound overlay artifact readback and strict canonical validation.

| Stage | W1 baseline (After) | W1 satellite (After) | W2 baseline (After) | W2 satellite (After) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`) | 15.1 / 27.0 / 35.0 | 20.3 / 41.5 / 47.4 | 23.9 / 34.5 / 42.8 | 40.4 / 81.8 / 85.4 |
| Durable Silo raw visibility (`durableSiloRawMs`) | 380.0 / 384.3 / 456.3 | 382.2 / 460.1 / 531.3 | 531.4 / 606.9 / 607.1 | 841.3 / 940.1 / 994.4 |
| Retained projected scene (`projectedSceneMs`) | 906.1 / 911.3 / 919.3 | 908.5 / 1,063.4 / 1,133.3 | 1,359.1 / 1,583.0 / 1,731.3 | 1,974.9 / 2,441.8 / 2,652.4 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`) | 984.3 / 1,290.8 / 1,444.0 | 986.4 / 1,367.7 / 1,443.3 | 1,133.3 / 1,593.2 / 1,595.0 | 1,699.0 / 2,675.6 / 2,750.1 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`) | — | 138.4 / 194.9 / 213.7 | — | 246.2 / 362.4 / 418.3 |
| Durable orbital prediction visibility (`orbitalPredictionMs`) | — | 1,290.1 / 1,440.4 / 1,521.1 | — | 2,589.2 / 3,186.5 / 3,203.1 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 688.8 / 761.2 / 867.2 | — | 1,062.3 / 1,710.7 / 1,857.5 |
| Capture-bound satellite overlay readback (`publicationLayerMs`) | — | 1,531.4 / 1,776.7 / 3,110.0 | — | 2,984.7 / 3,595.6 / 3,598.7 |
| Causal satellite association (`causalAssociationMs`, n=22) | — | 1,449.6 / 1,759.5 / 3,096.8 | — | 2,888.8 / 3,457.6 / 3,577.2 |
| Causal association worker (`causal_satellite.latency`, p50/p95/max*) | — | 58.5 / 107.6 / 2,006.9 | — | 89.1 / 190.7 / 2,005.6 |

*\*`causal_satellite.latency` max (`2,005.6–2,006.9 ms`) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Each satellite arm ran `24` full-population surveys in total (`2` warm-up exposures at ordinals `1–2` plus `22` scored exposures; the trailing sentinel at ordinal `28` and the `3` unavailable-snapshot/time-disabled degraded exposures at ordinals `10–12` do not run surveys). The `22` scored surveys comprise all `19` healthy scored exposures plus the `3` degraded exposures that retain an active snapshot and enabled time inputs (ordinals `14` `DegradedPoorClock`, `15` `DegradedPoorGeometry`, and `16` `DegradedCausalCancellation`). Every survey requested and visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`p50 = 688.8 ms` W1 / `1,062.3 ms` W2). Under the strict combined-with-survey completeness rule, W1 satellite After had `1/22` scored survey frames (ordinal `8`, `1` `IncompleteInterval` batch) excluded from combined-with-survey credit, while W2 satellite After recorded `0/24` incomplete survey batches.

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.04 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), every capture reopened and validated its capture-bound overlay artifact (`39.3–41.5 KiB` on rendered exposures; `342 B` canonical empty overlay bound to status hash on unavailable exposures), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody:

| Ordinal | Scene | W1 satellite outcome (After) | W2 satellite outcome (After) | Installed terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`884 KiB`), `Compared`, overlay `41.0 KiB` | `34` cand × `52` trk = `1,768` alts (`983 KiB`), `Compared`, overlay `41.4 KiB` | 1,626.2 / 3,487.1 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`993 KiB`), `Compared`, overlay `40.9 KiB` | `37` cand × `52` trk = `1,924` alts (`1,065 KiB`), `Compared`, overlay `41.5 KiB` | 1,626.5 / 3,611.9 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | 1,289.6 / 2,448.2 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | 1,441.6 / 2,659.1 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | 1,365.9 / 2,589.8 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified`, overlay `39.8 KiB` | `Complete/None`, `ClockUnqualified`, overlay `40.2 KiB` | 1,525.9 / 2,283.6 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry`, overlay `39.7 KiB` | `Complete/None`, `UnqualifiedAstrometry`, overlay `40.2 KiB` | 1,599.3 / 2,447.2 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `2,000.5 ms`), overlay `39.8 KiB` | `Complete/None`, `Deadline` (cancelled read `2,000.3 ms`), overlay `39.7 KiB` | 3,110.0 / 3,598.9 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`690 KiB`), `Compared`, overlay `39.3 KiB` | `27` cand × `51` trk = `1,377` alts (`777 KiB`), `Compared`, overlay `39.7 KiB` | 1,609.6 / 2,929.3 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,034 KiB`), `Compared`, overlay `39.3 KiB` | `32` cand × `51` trk = `1,632` alts (`911 KiB`), `Compared`, overlay `39.7 KiB` | 1,783.6 / 3,370.2 |

Post-drain retained reassessment on exposure `6` (`Crowded48`) also succeeded on both satellite arms without mutating the original causal assessment or deadline record (`W1`: `8F0294F62AA0E3226476D615A2BBAF666286E3E4B24B0481F6C14DFC33AE3575`; `W2`: `1E5173EFD841ACC881778434CF5B918D5AC9B3B59D4EB41E31C86563696FAF3D`).

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 987.2 → 612.8 | 1,433.2 → 2,257.5 | — | 1 / 2 / 1 / 0 | 1,334.1 → 1,190.7 | 1,237 / 139.4 |
| W1 satellite | Before → After | 975.9 → 784.6 | 885.8 → 1,867.2 | 921.1 → 1,907.3 | 1 / 2 / 1 / 1 | 2,290.1 → 2,312.6 | 1,780 / 162.9 |
| W2 baseline | Before → After | 1,451.9 → 1,275.5 | 2,577.3 → 3,103.5 | — | 1 / 2 / 1 / 0 | 2,206.2 → 2,222.6 | 1,232 / 361.8 |
| W2 satellite | Before → After | 1,291.8 → 1,947.2 | 2,808.8 → 4,034.8 | 2,859.7 → 4,134.6 | 1 / 3 / 1 / 1 | 2,768.9 → 4,835.0 | 1,789 / 385.4 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (`16.2–67.7 ms` each in W2 satellite) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`75.7–298.2 ms` each, `29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

The `SHA256SUMS` digests below are recorded directly from the sealed local qualification output directories (ephemeral per repository policy and not committed to git); all four Before arms and all four After arms passed `sha256sum -c SHA256SUMS`:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `5E3DD80DF7C985D7898C529319E4F0BDD1E665DCA1D28360952E7A7EBE3A2B74` | `98F1EB1B710001B9121A28F7BAF58EACF591454C2E80D3C048A5D3847B1E6428` |
| W1 baseline | After | `E998E3DC9CC715458AFBB46D3AF14AF203E8C2EB46BC14E52749DC5DBDA4B37D` | `EDDE403C88350EF71A052BEE49238A9E6D90FE13059DB2FC7455E26FE42CF138` |
| W1 satellite | Before | `69A3F49D46C49D7D1301B8829532B1253B116C2B11FBBC3673BB5EA064B212BF` | `80BFDE32C1C9453C9481FEA48B9B1FC3CA930C25EEC61DA2B4FC947CC0F72859` |
| W1 satellite | After | `79F769EB1A26E7BDC68D410F3D32CDB3206F3BF0C2365426C6B25C3F11C5A620` | `50104C7FA899385DE8BE0C4D185AF7834481C1BA23F97C456C7F46D4A67B309B` |
| W2 baseline | Before | `A4F7B464CF60A32164E0435BDAC8B5EA4AB083B5D3948122376AAFBFB1F95C7B` | `D5B5BD5A8F2DD7C872855FA61C95873ECDC3966070AB509BCA02BBBAF67CCC9B` |
| W2 baseline | After | `EF324CEA8BEE1B6627037F073B856E1D6338BB689D84BC0C9D905409FEF9A668` | `2074506AEFCA60426DE41CAFABBA1895334D013BC8DA4E596F417A5B406587A0` |
| W2 satellite | Before | `29AD029B8B059AAAABE424B315DF2919C19187C36545EC368592A60BF8DE9080` | `16691968B70FD272F6A6803ACCDA316B6CD2175974A82B631DC0DA6F9F3EA4F5` |
| W2 satellite | After | `B3D2223C6F037FA6DADF5A55E205448644D20E6DE7A30CD2EAB28B6F8E27404E` | `78B899F904EEEE7EF9272F0A88D45A7A8064DD952E4703E8E9C6E85ACECF4005` |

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

1. **Full-population survey `IncompleteInterval` batches and live selection contract:** Under strict combined-with-survey scoring, W1 satellite still observes `1` scored survey frame with `1` `IncompleteInterval` batch (`18/25` complete with survey vs. `19/25` installed-only). In addition, the live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
2. **Synchronous-write and memory headroom across target hosts:** While the 16-CPU ext4 host recorded `0/25` W2 baseline and `0/19` W2 satellite healthy misses after the fix, earlier 12-CPU measurements observed sporadic ~15 s ext4/`MINIO_FS_OSYNC=on` writeback stalls, and 16-heap Server GC reached `1.536 GiB` `VmHWM` on `W2 satellite`. Storage flush-pacing and memory budgets require target-hardware qualification.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
