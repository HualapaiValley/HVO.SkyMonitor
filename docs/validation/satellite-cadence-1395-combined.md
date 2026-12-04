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
- **Candidate (After):** `agent/1395-combined-installed-full-pop-qual` (`src/` tree `61512715e2617d873e9760f1c2b95428cbfa338f`, `tests/` tree `ab4c83dc07f0401bdbddf9bfd32e933d9014335a`, built on top of `db1520ed9bdb559b7b9569f419b0d6436e86e6cf` with atomic single-transaction `ReserveBatchAsync`, pre-write whole-batch capacity validation, non-retriable impossible-to-fit batch overflow handling without head-of-line stalling, non-spinning unreadable-snapshot replay handling, single pre-serialized extraction payload persistence, and pinned 16,754-object survey scoring):
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `70D3E243CEBD09D51F4C0D8D6FE402A565D13019D09320D1EF3C3930F0FFB69F`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `E02D1C37BF6F4831D307CD2AADAFFA99F06C8EDBA610E4963E1FB1D873D382F7`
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
- Distinguished impossible-to-fit batch capacity rejections (`TransientCandidateJournalCapacityException.ExceedsConfiguredLimit == true`, where the batch's own candidate count or distinct held-source bytes exceed the configured lane limit even on an empty queue) from retriable temporary backpressure caused by existing active items. In `TransientWorkerService.ProcessFrameAsync`, impossible-to-fit batches advance cleanly to an explicit non-retriable incomplete causal outcome (`transient-runtime.batch-capacity-exceeded`, `causal_succeeded = 0`, zero journal/worker candidate rows retained) so subsequent exposures proceed without head-of-line stalling, while temporary backpressure leaves the exposure queued for atomic retry once active reservations drain or expire.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs` and `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientWorkerRuntimeTests.cs` verifying single-read Silo byte accounting across a 16-candidate atomic batch, existing-reservation replay with zero extra reads, atomic rollback and physical re-verification on `BeforeReservationCommit` failure, pre-cancelled token rejection, unreadable durable source row handling on both deferred and immediate paths, SQLite `BEFORE INSERT`/`UPDATE`/`DELETE` write-sentinel trigger enforcement (with positive controls) proving zero write statements are attempted on count-capacity, byte-capacity, temporary-backpressure, or event-agent conflict rejections, worker-level impossible-to-fit count/byte overflow advancement without stalling subsequent exposures alongside retriable temporary backpressure, and all four physical-integrity regressions (published payload deleted/corrupted and staged sidecar deleted/corrupted — rejecting both new and mixed `[existing, new]` batches).

## Four-arm Before vs. After measurements

All four paired Before arms (`95edbac` + 8-file harness overlay) and all After arms (a full four-arm Run 1 plus an independent second `W2 satellite` Run 2 for variance confirmation) passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, `28/28` capture-bound overlay readback verifications on satellite arms, and `sha256sum -c SHA256SUMS` passing on every emitted local directory. Latencies use nearest-rank percentiles across the 25 scored exposures; `Crowded max` is the maximum latency across the 4 crowded exposures (`Crowded40`/`Crowded48`).

### Installed-only causal scores (all arms)

| Arm | Revision | Complete | Healthy misses | Total misses | Installed terminal p50 / p95 / max (ms) | Crowded installed max (ms) | `causal/candidate` p95 / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | GC (0/1/2) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 1,135.0 / 4,228.8 / 4,327.8 | 4,327.8 | 3,876.8 / 3,969.7 | 1,068.3 | 126.64 | 15.92 | 1,477/175/172 | 0.875 | 3,986 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 1,062.6 / 1,515.0 / 1,676.6 | 1,676.6 | 1,241.9 / 1,390.0 | 966.5 | 109.99 | 22.00 | 882/199/196 | 0.960 | 3,055 |
| W1 satellite | Before | 17/25 | 2/19 | 8/25 | 1,832.2 / 4,049.9 / 4,203.9 | 4,203.9 | 3,541.4 / 3,683.4 | 2,036.5 | 191.95 | 46.89 | 1,690/373/259 | 1.023 | 5,127 |
| W1 satellite | After | 19/25 | 0/19 | 6/25 | 1,532.2 / 1,941.1 / 3,108.6 | 1,941.1 | 1,282.1 / 1,285.8 | 1,575.6 | 148.39 | 50.09 | 1,704/309/205 | 1.019 | 4,153 |
| W2 baseline | Before | 25/25 | 3/25 | 3/25 | 1,440.4 / 6,129.6 / 6,870.1 | 6,870.1 | 5,743.0 / 6,214.6 | 1,648.0 | 205.99 | 54.86 | 1,312/364/341 | 1.360 | 4,112 |
| W2 baseline | After | 25/25 | 0/25 | 0/25 | 1,358.5 / 1,598.5 / 1,660.9 | 1,660.9 | 1,188.0 / 1,249.6 | 1,407.1 | 140.72 | 40.64 | 1,748/200/172 | 1.374 | 3,061 |
| W2 satellite | Before | 19/25 | 3/19 | 9/25 | 2,055.7 / 5,929.5 / 6,667.3 | 6,667.3 | 5,278.8 / 5,892.5 | 2,270.3 | 257.42 | 87.05 | 1,986/513/434 | 1.446 | 5,271 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 2,134.3 / 2,444.6 / 3,422.5 | 2,444.6 | 1,206.5 / 1,214.1 | 2,417.0 | 240.26 | 76.99 | 1,772/478/409 | 1.436 | 4,182 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 2,131.3 / 2,752.4 / 3,338.9 | 2,604.2 | 1,321.5 / 1,347.6 | 2,403.8 | 234.92 | 77.53 | 1,602/462/398 | 1.480 | 4,224 |

### Strict combined-with-survey scores (satellite arms)

Baseline arms do not run orbital surveys and are not scored here. For satellite arms, `Complete (with survey)` requires installed-only completion **and** a complete 16,754-object survey (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`).

| Arm | Revision | Complete (with survey) | Healthy misses (with survey) | Total misses (with survey) | Incomplete scored surveys (max batches) | Combined-with-survey p50 / p95 / max (ms) | Crowded combined max (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 satellite | Before | 16/25 | 3/19 | 9/25 | 1 (max 1) | 1,836.2 / 3,694.2 / 4,049.9 (n=21) | 4,049.9 |
| W1 satellite | After | 18/25 | 1/19 | 7/25 | 1 (max 1) | 1,602.7 / 1,941.1 / 3,108.6 (n=21) | 1,941.1 |
| W2 satellite | Before | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,057.9 / 5,929.5 / 6,667.3 (n=22) | 6,667.3 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,134.8 / 2,444.6 / 3,422.5 (n=22) | 2,444.6 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,133.5 / 2,752.4 / 3,338.9 (n=22) | 2,604.2 |

### Key Before vs. After takeaways, W2 satellite variance disposition, and allocation accounting

- **W2 satellite combined arm (two independent After runs):** Healthy installed misses dropped from `3/19` to `0/19` in both Run 1 and Run 2 (and strict combined-with-survey healthy misses also dropped from `3/19` to `0/19`, with `0` incomplete survey batches across all `24` surveys in both runs); total misses dropped from `9/25` to `6/25` (only the 6 deliberately degraded exposures). Installed terminal p95 dropped by `58.8%` / `53.6%` (`5,929.5 -> 2,444.6` / `2,752.4 ms`), installed terminal max dropped by `48.7%` / `49.9%` (`6,667.3 -> 3,422.5` / `3,338.9 ms`), crowded-sky max dropped by `63.3%` / `60.9%` (`6,667.3 -> 2,444.6` / `2,604.2 ms`), `hvo.transient.worker.duration/causal/candidate` p95/max dropped by `77.1%` / `79.4%` in Run 1 (`5,278.8 / 5,892.5 -> 1,206.5 / 1,214.1 ms`) and `75.0%` / `77.1%` in Run 2 (`-> 1,321.5 / 1,347.6 ms`), exact Silo GETs dropped by `1,089` / `1,047` (`5,271 -> 4,182` / `4,224`), process CPU dropped by `17.16 s` (-6.7%) in Run 1 and `22.50 s` (-8.7%) in Run 2 (`257.42 -> 240.26` / `234.92 s`), and managed allocations dropped by `10.06 GiB` (-11.6%) and `9.52 GiB` (-10.9%) (`87.05 -> 76.99` / `77.53 GiB`) with fewer GC collections across Gen0, Gen1, and Gen2 in both runs.
- **W2 satellite performance disposition (`docs/planning/performance-validation.md`):** Across both clean independent delta3 After runs, W2 satellite improves CPU (-6.7% / -8.7%), managed allocations (-11.6% / -10.9%), GC collections in all generations, exact Silo GETs (-20.7% / -19.9%), crowded-sky max (-63.3% / -60.9%), `causal/candidate` p95/max (-75.0% to -79.4%), terminal p95 (-53.6% to -58.8%), terminal max (-48.7% to -49.9%), and centered closure-to-layer latency (`2,859.7 -> 2,393.3` / `2,613.1 ms`). Median installed latency (`2,055.7 -> 2,134.3` / `2,131.3 ms`, +3.7–3.8% / ~76 ms) and drain (`2,270.3 -> 2,417.0` / `2,403.8 ms`, +5.9–6.5% / ~140 ms) are tightly repeatable across both runs, well within the 5,000 ms cadence budget, and fall within normal synchronous ext4+Silo / Server GC scheduling jitter. By contrast, an earlier single-run delta2 observation (`343.87 s` CPU, `2,985.9 ms` median, `3,542.1 ms` drain) exhibited uniform ~1.4× inflation across untouched stages (such as `fullSurveyDurationMs` p50 `1,062.3 ms` vs. `704.2` / `698.7 ms` here and `durableSiloRawMs` p50 `841.3 ms` vs. `613.6` / `615.1 ms` here) from transient host contention, and did not reproduce in either clean delta3 run. Disposition: **no material regression**.
- **W2 baseline arm:** Healthy misses dropped from `3/25` to `0/25`, terminal max dropped by `75.8%` (`6,870.1 -> 1,660.9 ms`), `causal/candidate` p95/max dropped by `79.3%` / `79.9%` (`5,743.0 / 6,214.6 -> 1,188.0 / 1,249.6 ms`), exact Silo GETs dropped by `1,051` (`4,112 -> 3,061`), CPU dropped by `65.27 s` (`205.99 -> 140.72 s`), and managed allocations dropped by `14.22 GiB` (`54.86 -> 40.64 GiB`).
- **W1 baseline and satellite arms:** Crowded-sky installed max dropped by `61.3%` (`4,327.8 -> 1,676.6 ms`) in W1 baseline and `53.8%` (`4,203.9 -> 1,941.1 ms`) in W1 satellite, with `0/25` baseline misses and `0/19` healthy installed satellite misses (Before W1 satellite also recorded `ClippedTrack` on clipping ordinals 13 and 26, resulting in `2/19` healthy installed misses). Exact Silo GETs dropped by `931` (`3,986 -> 3,055`) in W1 baseline and `974` (`5,127 -> 4,153`) in W1 satellite, and CPU dropped by `16.65 s` (`126.64 -> 109.99 s`) and `43.56 s` (`191.95 -> 148.39 s`) respectively. Under strict combined-with-survey scoring, W1 satellite recorded `1/19` healthy exposures affected by `1` `IncompleteInterval` survey batch across `22` scored surveys in both Before (ordinal 18) and After (ordinal 20, `MeteorCrossing`); that exposure is excluded from combined-with-survey credit (`18/25` complete, `1/19` healthy combined-with-survey misses After) while remaining `19/25` complete (`0/19` healthy misses) on the installed-only score.
- **Process-wide managed allocation and GC accounting (Before -> After):** Measured process-wide managed allocations (`GC.GetTotalAllocatedBytes(precise: true)`) and GC collection counts (`Gen0/Gen1/Gen2`) were: `W1 baseline` `15.92 -> 22.00 GiB` (`1,477/175/172 -> 882/199/196`), `W1 satellite` `46.89 -> 50.09 GiB` (`1,690/373/259 -> 1,704/309/205`), `W2 baseline` `54.86 -> 40.64 GiB` (`1,312/364/341 -> 1,748/200/172`), and `W2 satellite` `87.05 -> 76.99 GiB` (Run 1: `1,772/478/409`) / `77.53 GiB` (Run 2: `1,602/462/398`, vs. Before `1,986/513/434`). Total managed allocations decreased substantially on both W2 arms and varied upward on both W1 arms (where 16-heap Server GC ran fewer Gen0/Gen1/Gen2 cycles across the shorter run); per-subsystem allocation attribution was not instrumented separately.
- **OS `VmHWM` note on 16-CPU Server GC:** On this 16-logical-CPU host with `DOTNET_gcServer=1`, `W2 satellite` peak `VmHWM` reached `1.446 GiB` (Before) and `1.436 GiB` (After Run 1) / `1.480 GiB` (After Run 2); memory headroom on constrained target hardware remains gated on actual Raspberry Pi 5 ARM64 measurements (`#1171`).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `p50 / p95 / max (ms)` from Run 1 (`W2 satellite` Run 2 tracked closely across all stages, e.g., `durableSiloRawMs` `615.1 / 758.7 / 830.9`, `fullSurveyDurationMs` `698.7 / 824.4 / 835.7`, `publicationLayerMs` `2,128.5 / 2,751.7 / 3,338.8`). `publicationLayerMs` measures elapsed time through capture-bound overlay artifact readback and strict canonical validation.

| Stage | W1 baseline (After) | W1 satellite (After) | W2 baseline (After) | W2 satellite (After, Run 1) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`) | 17.7 / 28.3 / 31.1 | 20.8 / 47.3 / 52.5 | 24.6 / 33.0 / 43.6 | 31.7 / 55.3 / 62.2 |
| Durable Silo raw visibility (`durableSiloRawMs`) | 382.6 / 459.3 / 466.3 | 382.0 / 458.6 / 459.3 | 532.5 / 607.6 / 608.0 | 613.6 / 753.0 / 755.3 |
| Retained projected scene (`projectedSceneMs`) | 914.8 / 1,060.5 / 1,063.3 | 909.4 / 989.4 / 1,135.7 | 1,358.5 / 1,583.5 / 1,660.9 | 1,439.2 / 1,747.5 / 1,884.4 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`) | 1,062.6 / 1,515.0 / 1,676.6 | 1,060.0 / 1,524.7 / 1,667.5 | 1,060.0 / 1,516.8 / 1,598.5 | 1,210.7 / 1,593.3 / 1,676.2 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`) | — | 154.4 / 172.4 / 175.2 | — | 150.5 / 225.7 / 301.5 |
| Durable orbital prediction visibility (`orbitalPredictionMs`) | — | 1,289.8 / 1,444.2 / 1,593.1 | — | 1,823.4 / 2,200.0 / 2,269.0 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 712.8 / 771.1 / 875.9 | — | 704.2 / 780.4 / 851.5 |
| Capture-bound satellite overlay readback (`publicationLayerMs`) | — | 1,530.9 / 1,933.7 / 3,108.6 | — | 2,133.5 / 2,437.1 / 3,422.5 |
| Causal satellite association (`causalAssociationMs`, n=22) | — | 1,512.9 / 1,914.2 / 3,096.9 | — | 2,052.7 / 2,366.2 / 3,400.5 |
| Causal association worker (`causal_satellite.latency`, p50/p95/max*) | — | 56.0 / 118.9 / 2,006.0 | — | 59.5 / 105.7 / 2,004.7 |

*\*`causal_satellite.latency` max (`2,004.7–2,006.0 ms`) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Each satellite arm ran `24` full-population surveys in total (`2` warm-up exposures at ordinals `1–2` plus `22` scored exposures; the trailing sentinel at ordinal `28` and the `3` unavailable-snapshot/time-disabled degraded exposures at ordinals `10–12` do not run surveys). The `22` scored surveys comprise all `19` healthy scored exposures plus the `3` degraded exposures that retain an active snapshot and enabled time inputs (ordinals `14` `DegradedPoorClock`, `15` `DegradedPoorGeometry`, and `16` `DegradedCausalCancellation`). Every survey requested and visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`p50 = 712.8 ms` W1 / `704.2 ms` W2 Run 1 / `698.7 ms` W2 Run 2). Under the strict combined-with-survey completeness rule, W1 satellite After had `1/19` healthy exposures (`1/22` scored surveys, ordinal `20` `MeteorCrossing`, affected by `1` `IncompleteInterval` batch) excluded from combined-with-survey credit, while W2 satellite After recorded `0` incomplete survey batches across all `24` surveys (`22` scored plus `2` warm-up) in both Run 1 and Run 2.

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.04 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), every capture reopened and validated its capture-bound overlay artifact (`39.3–41.4 KiB` on crowded/degraded rendered exposures; `342 B` canonical empty overlay bound to status hash on unavailable exposures), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody (Run 1 values shown):

| Ordinal | Scene | W1 satellite outcome (After) | W2 satellite outcome (After, Run 1) | Installed terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`886 KiB`), `Compared`, overlay `40.9 KiB` | `34` cand × `52` trk = `1,768` alts (`983 KiB`), `Compared`, overlay `41.0 KiB` | 1,863.6 / 2,379.5 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`991 KiB`), `Compared`, overlay `40.9 KiB` | `37` cand × `52` trk = `1,924` alts (`1,065 KiB`), `Compared`, overlay `41.4 KiB` | 1,941.1 / 2,444.6 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | 1,290.8 / 1,675.5 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | 1,372.9 / 1,819.3 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | 1,218.1 / 1,824.7 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified`, overlay `39.7 KiB` | `Complete/None`, `ClockUnqualified`, overlay `40.2 KiB` | 1,526.9 / 2,134.8 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry`, overlay `39.7 KiB` | `Complete/None`, `UnqualifiedAstrometry`, overlay `40.2 KiB` | 1,615.9 / 2,132.5 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `2,000.6 ms`), overlay `39.8 KiB` | `Complete/None`, `Deadline` (cancelled read `2,000.1 ms`), overlay `39.7 KiB` | 3,108.6 / 3,422.5 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`689 KiB`), `Compared`, overlay `39.3 KiB` | `27` cand × `51` trk = `1,377` alts (`777 KiB`), `Compared`, overlay `39.7 KiB` | 1,705.8 / 2,242.5 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,035 KiB`), `Compared`, overlay `39.3 KiB` | `32` cand × `51` trk = `1,632` alts (`912 KiB`), `Compared`, overlay `39.7 KiB` | 1,790.8 / 2,441.5 |

Post-drain retained reassessment on exposure `6` (`Crowded48`) also succeeded on all satellite runs without mutating the original causal assessment or deadline record (`W1`: `8D6DCFFB767553C99220F9442A1C5385C4A119CCB869CF6468677FDDCE247889`; `W2` Run 1: `AF28ABF28603D05C9A147976E1DDB41B6E3CF93EC90846D2CC8CE99E22F306F5`; `W2` Run 2: `C9B00A294C855B11A41FE6814FEB57C1C18C3AD493297FA97846671EB468948B`).

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 987.2 → 829.3 | 1,433.2 → 1,106.0 | — | 1 / 2 / 1 / 0 | 1,334.1 → 1,566.6 | 1,233 / 139.4 |
| W1 satellite | Before → After | 975.9 → 801.2 | 885.8 → 1,882.6 | 921.1 → 1,921.1 | 1 / 2 / 1 / 1 | 2,290.1 → 2,094.7 | 1,774 / 162.8 |
| W2 baseline | Before → After | 1,451.9 → 1,209.0 | 2,577.3 → 3,103.9 | — | 1 / 2 / 1 / 0 | 2,206.2 → 2,205.5 | 1,232 / 361.8 |
| W2 satellite | Before → After (Run 1) | 1,291.8 → 1,340.7 | 2,808.8 → 2,340.4 | 2,859.7 → 2,393.3 | 1 / 2 / 1 / 1 | 2,768.9 → 3,012.0 | 1,788 / 385.4 |
| W2 satellite | Before → After (Run 2) | 1,291.8 → 1,381.5 | 2,808.8 → 2,566.3 | 2,859.7 → 2,613.1 | 1 / 2 / 1 / 1 | 2,768.9 → 2,999.8 | 1,793 / 385.5 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (`18.9–46.7 ms` in W2 satellite Run 1; `30.8–42.0 ms` in Run 2) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`58.3–139.9 ms` in W2 satellite Run 1, `54.9–151.5 ms` in Run 2; `29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

The `SHA256SUMS` digests below are recorded directly from the sealed local qualification output directories (ephemeral per repository policy and not committed to git); all four Before arms and all five After arm runs passed `sha256sum -c SHA256SUMS`:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `5E3DD80DF7C985D7898C529319E4F0BDD1E665DCA1D28360952E7A7EBE3A2B74` | `98F1EB1B710001B9121A28F7BAF58EACF591454C2E80D3C048A5D3847B1E6428` |
| W1 baseline | After | `DE629A3B3F578FC4F0FC1B039606792947449992EE5A972FFCCC2C6C82A7AB11` | `33691E5114609A299F857F71DA9A6B08D5DF583082A33815915B8914ECFC85AD` |
| W1 satellite | Before | `69A3F49D46C49D7D1301B8829532B1253B116C2B11FBBC3673BB5EA064B212BF` | `80BFDE32C1C9453C9481FEA48B9B1FC3CA930C25EEC61DA2B4FC947CC0F72859` |
| W1 satellite | After | `40146737FFCE7E2DA94CF7F24D7DDC774363B31684BAE863E1AAFC60C94019E4` | `CFA1E353F877E7C6D4705698DDEE08ACF5151180B5D574EEFF48E74A1541CBDD` |
| W2 baseline | Before | `A4F7B464CF60A32164E0435BDAC8B5EA4AB083B5D3948122376AAFBFB1F95C7B` | `D5B5BD5A8F2DD7C872855FA61C95873ECDC3966070AB509BCA02BBBAF67CCC9B` |
| W2 baseline | After | `F6F14EFF811F56ABF5677CD5326B3262307055EF7BADC07C874CA2A0B715D581` | `E0396593E36CCDC897B29A9071DC33F2D7D85076A27B3FD3313EA75705554940` |
| W2 satellite | Before | `29AD029B8B059AAAABE424B315DF2919C19187C36545EC368592A60BF8DE9080` | `16691968B70FD272F6A6803ACCDA316B6CD2175974A82B631DC0DA6F9F3EA4F5` |
| W2 satellite | After (Run 1) | `A9680CC4BC4530FD488A1BE5A1CCBFC74C7C39B2776CD89B57FC56F1BD0B3961` | `D31B0B13264110A2E29F91D9872367065FD1919A9B0CBDE60A327CA682D4F1EC` |
| W2 satellite | After (Run 2) | `A9680CC4BC4530FD488A1BE5A1CCBFC74C7C39B2776CD89B57FC56F1BD0B3961` | `E2560D482837C90075613702D83455213DDC7275596191701C1FB9F41771390A` |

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

1. **Full-population survey `IncompleteInterval` batches and live selection contract:** Under strict combined-with-survey scoring, W1 satellite still observes `1/19` healthy exposures (`1/22` scored surveys) affected by `1` `IncompleteInterval` batch (`18/25` complete with survey vs. `19/25` installed-only). In addition, the live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
2. **Synchronous-write and memory headroom across target hosts:** While the 16-CPU ext4 host recorded `0/25` W2 baseline and `0/19` W2 satellite healthy misses after the fix, earlier 12-CPU measurements observed sporadic ~15 s ext4/`MINIO_FS_OSYNC=on` writeback stalls, and 16-heap Server GC reached `1.436–1.480 GiB` `VmHWM` on `W2 satellite`. Storage flush-pacing and memory budgets require target-hardware qualification.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
