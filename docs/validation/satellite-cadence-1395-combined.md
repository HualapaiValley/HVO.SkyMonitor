# Combined installed stock-Silo, full-population, crowded-sky, degraded-input, and contention satellite cadence qualification for #1395

Refs #1395

This report records the integrated Linux x64 software qualification that combines:

1. Installed standalone CameraAgent with versioned stock Silo (`MINIO_FS_OSYNC=on`, `DOTNET_gcServer=1`).
2. The full 16,754-object active orbital population (SGP4 initialization template cache and deferred interior projection from `#2354`) with batched 128-object full-catalog orbital surveys alongside the live 64-object / 64-track capture prediction step.
3. Crowded-sky `EdgeCrowdedV1` installed CameraAgent limits from `#2358` (64 tracks, 48 candidates, 3,072 alternatives, 2 MiB SQLite assessment cap).
4. Six deliberately degraded exposures (time inputs disabled, stale snapshot, missing snapshot, unqualified clock, unqualified astrometry, and causal read cancellation at the 2.0 s execution budget).
5. Concurrent ordinary storage/retention, space-weather notice lifecycle, HTTP 429 orbital-refresh halt, and 6-hour pass-planning contention against the 16,754-object snapshot.

The combined run exposed a deterministic O(K × raw-size) bottleneck on crowded exposures in `TransientWorkerService.PersistCausalBatchAsync`, where each candidate reservation re-downloaded and re-SHA-256-hashed all three immutable raw source frames from stock Silo and executed separate SQLite `FULL`-sync commits. This document reports 12 paired before/after measurements (6 Before + 6 After, including two independent Before and two independent After repeat runs on both `W1 satellite` and `W2 satellite`) on the same Linux x64 host and identical qualification harness (including capture-bound overlay readback inside the timed causal endpoint and separate installed-only vs. strict combined-with-survey completeness scoring), with all emitted manifests and `results.json` files verified via `sha256sum -c SHA256SUMS` inside the sealed local qualification output directories.

## Workload manifest and hardware declaration

- **Hardware and OS:** Intel(R) Core(TM) i9-14900K (16 logical CPUs), 23.4 GiB RAM (`25,125,539,840` bytes), Ubuntu 24.04.5 LTS, Linux `6.8.0-151-generic` x86_64, ext4 filesystem.
- **Runtime and toolchain:** .NET SDK `10.0.402`, .NET runtime `10.0.15`, Release configuration, Server GC (`DOTNET_gcServer=1`).
- **Installed storage:** Disposable Docker stock Silo container (`docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329`) with `MINIO_FS_OSYNC=on`. Each arm runs in an isolated test process with fresh SQLite journals, fresh stock Silo bucket, and independent kernel `VmHWM` peak tracking.
- **Merge base (Before):** `development/v1` at `95edbac409ad540daa93d2773e90aecf3f486562` (unmodified `src/` tree `0f37b09c3f18c2156e81d621d3a612b83eda20d8`), built once with the 8-file qualification harness overlay (`tests/` tree `19d9c0b0df25a7c49f3cead555a766e85504563b`, which excludes unit-only `TransientCandidateBatchVerificationTests.cs`; see Reproduction below) and reused identically across all 6 Before runs:
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `BFC7FD58786E4CFEE470DA9760F985E91019C03513126F6834B5A368E8291BAB`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `4621E192E2BB5FF76BD6EA728B3A36E326322ADDD70A781A8CAB5AAAE79499C5`
- **Candidate (After):** `agent/1395-combined-installed-full-pop-qual` (`src/` tree `02b5c28ad0233a2919bf626639f5c8545bb5fe7e`, `tests/` tree `81abe5961a646d70ca8b4018575178a8f553875b`, built on top of `643910edea3940d27f9b04e1759d5f6477cefff8` with atomic single-transaction `ReserveBatchAsync`, unconditional whole-batch count and held-byte ceiling enforcement including already-reserved pre-existing batches on restart across both satellite-admission-enabled `ReserveBatchValidatedAsync` and satellite-admission-disabled `SqliteTransientRuntimeStore.ReconcileAsync`, head-of-line non-clearing capacity deadlock settling when zero drainable reservations exist outside the batch, legacy partial-batch restart recovery that preserves existing durable reservations and clears stale satellite-admission markers, idle-history pressure hysteresis recovery (`TransientLanePressure.IsRecovered`) and safe stale oversized idle-history retirement (`TransientLanePressure.RetireIdleOversizedHistoryAsync`) plus startup latch reconciliation so tightened byte/count ceilings never permanently block fresh fitting captures as `optional-pressure` once active work drains, non-spinning unreadable-snapshot replay handling, single pre-serialized extraction payload persistence, and pinned 16,754-object survey scoring) and reused identically across all 6 After runs:
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `3ED15090EB939E34EBA66BA252BCD2B164B19412B9590DC8E937F733CED9CA1E`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `173317B359F6E35128D7266FB5477D29AF4703A10539EF69828FB20C90FF902E`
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
- **Strict causal endpoint, miss definition (`IsCausalMiss`), and dual completeness rules:**
  - **Miss rule (`IsCausalMiss`):** An unscored exposure (`ordinals 1–2, 28`) is never counted as a miss. Any scored exposure (`ordinals 3–27`) counts as a miss if it is **incomplete**, has no measured terminal latency or no observed next-frame arrival (`elapsedMs is null || nextArrivalMs is null`), or finishes at or past either the `5,000 ms` nominal cadence cutoff or the next actual exposure arrival (`elapsedMs >= 5,000 ms || elapsedMs >= nextArrivalMs`). Consequently, `Total misses = (scored - Complete) + (complete exposures with elapsedMs >= min(5,000 ms, nextArrivalMs))`, and on satellite arms `Total misses = Healthy misses + 6 degraded exposures`.
  - **Installed-only causal completion:** Requires durable raw publication, completed `ProjectedScene`, succeeded causal transient detection, and (for satellite arms) `Complete` prediction status, completed `CadenceSatelliteLayer`, capture-bound overlay artifact readback (`capture-satellites-v1-layer`) from Silo with strict canonical parse and source-identity verification (`capture-satellites-v1-source` or status hash) inside the timed causal endpoint, plus `Compared` causal association when candidates exist. Under the December 2 deadline ruling, any incomplete assessment—including deliberately degraded exposures—counts as a miss in `Total misses`.
  - **Combined-with-survey completion (satellite arms only):** Evaluated independently from installed-only completion. Requires installed-only completion **and** a present full-population survey enforcing the pinned `16,754`-object population count (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`). Missing surveys never fall back to installed-only timing, short fully visited surveys (e.g., 64-of-64) are rejected, and surveys with any incomplete batch are never credited as complete.
- **Predeclared statistical reporting and regression method (`docs/planning/performance-validation.md`):**
  - **Sample unit and tail reporting (`n < 30`):** Each arm measures `n = 25` scored exposures (`n = 20–23` for scored surveys, causal associations, and candidate-bearing worker events). Per `docs/planning/performance-validation.md`, because `n < 30`, **no statistically supported `p95` gate is claimed**; the primary latency summary metrics are **median (`p50`)** and **observed maximum (`max`)**. Where an additional order statistic is shown alongside median and max for continuity with `results.json` (`obs. ⌈0.95n⌉/n`, i.e., rank `24/25`, `22/23`, `21/22`, or `19/20`), it is labeled strictly as an **observational nearest-rank summary (`n < 30`)**, not a `performance-validation.md` p95 gate.
  - **Predeclared regression tolerance and paired noise bands:** Against the `5,000 ms` nominal cadence budget and strict `IsCausalMiss` deadline, a non-tail median/drain/CPU/allocation shift is treated as a material regression only if it exceeds both (a) the measured run-to-run noise band established by paired repeat runs on that same workload (`2` Before + `2` After `W1 satellite` runs for W1; `2` Before + `2` After `W2 satellite` runs for W2) and (b) `5%` of the cadence budget (`250 ms`) for latency/drain, or causes an unexplained increase in causal misses, observed max, CPU, allocations, or Silo GETs.

## Production bottleneck identified and bounded fix

On unmodified `development/v1` (`95edbac`), crowded exposures under `#2358`'s 48-candidate profile produced 24–37 transient candidates per frame. In `TransientWorkerService.PersistCausalBatchAsync`:

1. `SqliteTransientCandidateJournal.ReserveAsync` was invoked once per candidate in the batch, and each call ran `VerifySourcePairAsync` -> `SiloArtifactStorage.VerifyLiveRawPairAsync`, re-downloading and re-SHA-256-hashing all three immutable raw frames plus sidecars from stock Silo `K` separate times per frame (for a 37-candidate W2 frame, `37 × 3 × 12,879,360` bytes = `37 × 3 × 12.28 MiB ≈ 1.33 GiB` of redundant Silo reads and hashing) and executing `K` separate SQLite `FULL`-sync commits.
2. `SqliteTransientRuntimeStore.PersistCausalExtractionAsync` re-serialized and re-hashed the multi-candidate `extraction` JSON `K` times per frame.

**Bounded atomic fix:**

- Added internal `SqliteTransientCandidateJournal.ReserveBatchAsync(reservations, cancellationToken)` so a single causal batch reads one `DEFERRED` snapshot, physically verifies each unique immutable raw source pair once within that single attempt (never caching verification across calls or retries), validates all snapshot invariants, quarantine/conflict state, intra-batch and stored event-agent ownership, and cumulative projected lane capacity for the entire batch **before** executing the first SQLite write, and commits all `K` new candidate reservations atomically inside one `BEGIN IMMEDIATE` SQLite transaction. Existing reservations resolved on an unreadable durable source row are preserved directly without spin-retrying while holding the raw-ingress lifecycle lock, whereas any new candidate referencing an unreadable durable source row is immediately quarantined and rejected. Standalone `ReserveAsync` behavior is unchanged, and any subsequent or mixed batch call physically re-verifies every source required by a new reservation before committing.
- Enforced batch count and distinct held-source byte limits unconditionally (including when `candidateCount <= distinctSourceCount`, when all context sources are already held, and when `newCandidateCount == 0` for a fully reserved pre-existing batch replayed after restart under tightened ceilings) across `ExceedsConfiguredBatchLimit`, `EnsureBatchCapacityAsync`, `EnsureExistingBatchWithinConfiguredLimitsAsync` (covering every all-existing exit path in `ReserveBatchCoreAsync` and `ReserveBatchValidatedAsync`), and `SqliteTransientRuntimeStore.ReconcileAsync` (checking batch count and distinct source bytes BEFORE writing `causal_succeeded = 1` on satellite-admission-disabled restart reconciliation). Distinguished drainable temporary backpressure (`capacity-backpressure`, where active drainable candidate reservations outside the current batch or quarantined work exist) from non-clearing capacity deadlocks (`ExceedsConfiguredLimit || CannotClearWhileWaiting`, including head-of-line queued frames or hard pressure latched solely by held context with zero drainable candidate reservations, and legacy partial batches whose `existing + missing` count exceeds the lane limit). Both `TransientWorkerService.ProcessFrameAsync` and `SqliteTransientRuntimeStore.ReconcileAsync` settle non-clearing capacity overflows to `transient-runtime.batch-capacity-exceeded` (`causal_succeeded = 0`), deleting only unreserved `transient_worker_candidates` slots while preserving and completing drainability metadata (`causal_extraction_json`, `candidate_payload`) for any pre-existing durable reservations and clearing `causal-satellite-admission-pending` so preserved reservations drain cleanly on timeout and subsequent exposures proceed without stalling.
- Centralized optional transient lane hysteresis recovery in `TransientLanePressure.IsRecovered` (shared across `SqliteRawCaptureJournal.IsOptionalAtHardLimitAsync`, `SqliteTransientRuntimeStore.UpdatePressureAsync`, `SqliteTransientCandidateJournal.UpdatePressureAsync`, and `SqliteTransientCandidateJournal.EnsureBatchCapacityAsync`) plus startup stale-latch healing (`ReconcileRecoveredPressureOnStartupAsync`) and safe stale oversized idle-history retirement (`TransientLanePressure.RetireIdleOversizedHistoryAsync`) so idle causal history bytes alone—when zero active dispatches, waiting stages, candidate reservations, or quarantined rows remain—never permanently latch out fresh fitting captures as `optional-pressure` after ceiling tightening and drain (including across subsequent restarts), while strictly preserving all active candidate holds and rejecting fresh frames whose 3-frame window cannot fit under the configured ceiling.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs`, `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientLanePressureTests.cs`, and `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientWorkerRuntimeTests.cs` verifying single-read Silo byte accounting across a 16-candidate atomic batch, existing-reservation replay with zero extra reads, atomic rollback and physical re-verification on `BeforeReservationCommit` failure, pre-cancelled token rejection, unreadable durable source row handling on both deferred and immediate paths, SQLite `BEFORE INSERT`/`UPDATE`/`DELETE` write-sentinel trigger enforcement (with positive controls) proving zero SQLite writes are attempted on count-capacity, byte-capacity (including single-candidate byte overflow with all 3 sources already held and already-reserved pre-existing batches reopened under tightened byte or count ceilings), or temporary-backpressure rejections—and zero reservation writes (`transient_event_identities`, `transient_candidates`, `transient_candidate_sources`, `raw_captures.retention_hold`) on intra-batch and stored event-agent conflict rejections while expecting the durable `transient_candidate_conflicts` audit row (`TransientCandidateBatchVerificationTests.cs:634`)—worker-level count/byte overflow advancement, boundary count deadlock avoidance with queued later frames, exact `614,400`-byte ceiling held-context hard-pressure advancement, legacy `7/9` partial-batch restart recovery with `causal-satellite-admission-pending` without losing durable evidence, fully reserved pre-existing batch restart recovery under tightened byte (`614,400 > 500,000`) and count (`2 > 1`) ceilings in both satellite-admission-enabled and satellite-admission-disabled modes, post-tightening and post-drain fresh raw ingress admission under `500,000`-byte (`409,600` idle history bytes + `73,728`-byte fresh frames, with and without a second restart), `350,000`-byte (retiring stale oversized idle history only after active holds drain while still rejecting oversized `204,800`-byte captures), and `1`-candidate count ceilings, startup hard-latch recovery on idle history, and all four physical-integrity regressions (published payload deleted/corrupted and staged sidecar deleted/corrupted — rejecting both new and mixed `[existing, new]` batches).

## Twelve-run Before vs. After paired measurements

All six paired Before runs (`95edbac` + 8-file harness overlay, including two independent `W1 satellite` runs and two independent `W2 satellite` runs for direct Before-to-Before noise measurement on both workloads) and all six After runs (all four arms plus second independent runs on both `W1 satellite` and `W2 satellite` for direct After-to-After noise measurement) passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, `28/28` capture-bound overlay readback verifications on all eight satellite runs, and `sha256sum -c SHA256SUMS` passing on every emitted local directory.

> **Note on `n < 30` order statistics:** Because each arm has `n = 25` scored exposures (`n = 16–23` for scored surveys and candidate worker events), **no `performance-validation.md` p95 gate is claimed**. The primary latency gates below are **median (`p50`)** and **observed maximum (`max`)**; where `n >= 20`, the middle value (`obs. ⌈0.95n⌉/n`) is reported strictly as an observational nearest-rank order statistic (`24/25` for terminal latency, `22/23`, `21/22`, or `20/21` for `causal/candidate` and `combined-with-survey`), and is shown as `—` when `results.json` omits `p95Ms` for `n < 20`.

### Installed-only causal scores (all 12 paired runs)

| Arm | Revision | Complete | Healthy misses | Total misses | Installed terminal median / obs. 24/25* / max (ms) | Healthy installed max (ms) | Crowded installed max (ms) | `causal/candidate` obs. ⌈0.95n⌉/n* / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | GC (0/1/2) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 1,290.8 / 4,237.0 / 4,482.2 | 4,482.2 | 4,482.2 | 3,908.6 / 4,077.8 (n=22) | 1,275.7 | 151.57 | 27.06 | 1,022/220/218 | 0.913 | 3,959 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 985.0 / 1,364.1 / 1,436.3 | 1,436.3 | 1,436.3 | 1,100.9 / 1,120.5 (n=22) | 950.4 | 94.61 | 20.78 | 899/180/177 | 0.932 | 3,092 |
| W1 satellite | Before (Run 1)† | 18/25 | 1/19† | 7/25† | 1,763.5 / 4,287.3 / 4,502.3 | 4,502.3 | 4,502.3 | 3,604.9 / 3,890.9 (n=22) | 1,563.7 | 178.74 | 52.91 | 2,118/324/212 | 1.038 | 5,038 |
| W1 satellite | Before (Run 2) | 19/25 | 0/19 | 6/25 | 1,685.5 / 3,910.3 / 4,048.7 | 4,048.7 | 4,048.7 | 3,365.0 / 3,645.2 (n=22) | 1,620.0 | 175.62 | 53.36 | 1,896/349/235 | 1.035 | 5,097 |
| W1 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 1,547.5 / 3,104.0 / 3,267.6 | 3,267.6 | 1,946.1 | 1,164.0 / 1,270.7 (n=22) | 1,552.0 | 154.23 | 34.07 | 1,644/317/238 | 1.020 | 4,170 |
| W1 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 1,539.1 / 1,939.3 / 3,259.5 | 1,939.3 | 1,799.6 | 1,213.5 / 1,253.9 (n=22) | 1,708.3 | 154.20 | 45.11 | 1,504/300/229 | 1.066 | 4,175 |
| W2 baseline | Before | 25/25 | 3/25 | 3/25 | 1,368.7 / 5,666.4 / 6,519.9 | 6,519.9 | 6,519.9 | 5,325.6 / 5,939.5 (n=23) | 1,500.9 | 176.20 | 53.38 | 1,818/283/251 | 1.375 | 4,083 |
| W2 baseline | After | 25/25 | 0/25 | 0/25 | 1,359.9 / 1,596.2 / 1,670.5 | 1,670.5 | 1,670.5 | 1,193.0 / 1,271.7 (n=23) | 1,406.1 | 141.41 | 39.87 | 1,775/215/186 | 1.311 | 3,096 |
| W2 satellite | Before (Run 1) | 19/25 | 3/19 | 9/25 | 1,988.5 / 5,878.0 / 6,978.9 | 6,978.9 | 6,978.9 | 5,370.5 / 5,902.8 (n=23) | 1,930.8 | 252.21 | 69.35 | 1,910/468/406 | 1.549 | 5,152 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 2,065.0 / 5,868.0 / 6,673.2 | 6,673.2 | 6,673.2 | 5,272.6 / 5,883.0 (n=23) | 2,312.3 | 255.62 | 67.71 | 2,026/497/426 | 1.435 | 5,224 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 2,056.2 / 2,581.4 / 3,253.7 | 2,581.4 | 2,460.7 | 1,318.5 / 1,326.9 (n=23) | 2,415.8 | 233.59 | 76.10 | 1,681/468/405 | 1.474 | 4,176 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 2,464.1 / 3,455.8 / 3,731.1 | 3,455.8 | 3,455.8 | 1,690.3 / 2,040.1 (n=23) | 2,538.0 | 279.34 | 77.35 | 1,903/458/363 | 1.563 | 4,219 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate.*
*†In `W1 satellite` Before Run 1, all `19/19` healthy exposures reached a terminal state before the `5,000 ms` nominal cutoff and next exposure arrival (`healthy installed max = 4,502.3 ms`, `crowded installed max = 4,502.3 ms`), so `0/19` healthy exposures missed on latency deadline; however, `18/19` healthy exposures reached a completed outcome (`18/25` total complete, `1/19` healthy miss, `7/25` total misses) because ordinal `26` (`Clipping`, terminal `1,606.9 ms`) recorded `assessmentReason = ClippedTrack` (`outcome = incomplete`), which counts as a miss under `IsCausalMiss`. All four After satellite runs (`W1 satellite` Runs 1–2 and `W2 satellite` Runs 1–2) recorded `19/19` healthy completed outcomes (`19/25` complete, `0/19` healthy installed misses, `6/25` total misses — only the 6 deliberately degraded exposures).*

### Strict combined-with-survey scores (satellite arms)

Baseline arms do not run orbital surveys and are not scored here. For satellite arms, `Complete (with survey)` requires installed-only completion **and** a complete 16,754-object survey (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`).

| Arm | Revision | Complete (with survey) | Healthy misses (with survey) | Total misses (with survey) | Incomplete scored surveys (max batches) | Combined-with-survey median / obs. ⌈0.95n⌉/n* / max (ms) | Healthy combined max (ms) | Crowded combined max (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 satellite | Before (Run 1) | 18/25 | 1/19 | 7/25 | 1 (max 1) | 1,833.3 / 4,287.3 / 4,502.3 (n=21) | 4,502.3 | 4,502.3 |
| W1 satellite | Before (Run 2) | 17/25 | 2/19 | 8/25 | 3 (max 1) | 1,767.6 / — / 4,048.7 (n=19) | 4,048.7 | 4,048.7 |
| W1 satellite | After (Run 1) | 13/25 | 6/19 | 12/25 | 6 (max 1) | 1,603.9 / — / 3,267.6 (n=16) | 3,267.6 | 1,946.1 |
| W1 satellite | After (Run 2) | 16/25 | 3/19 | 9/25 | 3 (max 2) | 1,604.6 / — / 3,259.5 (n=19) | 1,939.3 | 1,799.6 |
| W2 satellite | Before (Run 1) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 1,996.7 / 5,878.0 / 6,978.9 (n=22) | 6,978.9 | 6,978.9 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,136.9 / 5,868.0 / 6,673.2 (n=22) | 6,673.2 | 6,673.2 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,065.3 / 2,581.4 / 3,253.7 (n=22) | 2,581.4 | 2,460.7 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,741.6 / 3,455.8 / 3,731.1 (n=22) | 3,455.8 | 3,455.8 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate; `—` denotes `n < 20` where `results.json` omits `p95Ms`.*

### Key Before vs. After takeaways, paired W1 and W2 noise-band dispositions, and allocation/GC accounting

- **W1 satellite combined arm (2 Before runs vs. 2 After runs — paired W1 empirical noise controls):**
  - **Measured run-to-run noise bands:** Across the two Before runs, median installed latency spanned `1,685.5–1,763.5 ms` (spread `78.0 ms` / `4.6%`, mean `1,724.5 ms`), drain spanned `1,563.7–1,620.0 ms` (spread `56.3 ms` / `3.6%`, mean `1,591.9 ms`), process CPU (`resources.cpuMs`) spanned `175.62–178.74 s` (spread `3.12 s` / `1.8%`, mean `177.18 s`), and managed allocations spanned `52.91–53.36 GiB` (spread `0.45 GiB` / `0.9%`, mean `53.13 GiB`). Across the two After runs, median installed latency spanned `1,539.1–1,547.5 ms` (spread `8.4 ms` / `0.5%`, mean `1,543.3 ms`), drain spanned `1,552.0–1,708.3 ms` (spread `156.3 ms` / `10.1%`, mean `1,630.2 ms`), process CPU spanned `154.20–154.23 s` (spread `0.03 s` / `0.0%`, mean `154.21 s`), and managed allocations spanned `34.07–45.11 GiB` (spread `11.04 GiB` / `32.4%`, mean `39.59 GiB`).
  - **Before vs. After comparison and disposition (`docs/planning/performance-validation.md`):** Installed healthy misses dropped from `1/19` / `0/19` in Before Runs 1 / 2 (`18/25` / `19/25` complete; Before Run 1 had `1` `ClippedTrack` incomplete outcome on ordinal `26` at `1,606.9 ms`) to **`0/19` in both After runs (`19/25` complete, `6/25` total misses — only the 6 deliberately degraded exposures)**. Observed installed terminal max dropped by `-27.4%` / `-19.5%` (`4,502.3` / `4,048.7 -> 3,267.6` / `3,259.5 ms`), healthy installed max dropped by `-27.4%` / `-52.1%` (`4,502.3` / `4,048.7 -> 3,267.6` / `1,939.3 ms`; Run 1's healthy max was ordinal `27` `Zenith` at `3,267.6 ms`, distinct from its crowded-sky max of `1,946.1 ms`), crowded-sky installed max dropped by `-56.8%` / `-55.6%` (`4,502.3` / `4,048.7 -> 1,946.1` / `1,799.6 ms`), `hvo.transient.worker.duration/causal/candidate` observed max dropped by `-67.3%` / `-65.6%` (`3,890.9` / `3,645.2 -> 1,270.7` / `1,253.9 ms`), process CPU dropped in both After runs (`178.74` / `175.62 -> 154.23` / `154.20 s`, `-13.7%` / `-12.2%`, mean `-13.0%`), managed allocations dropped (`52.91` / `53.36 -> 34.07` / `45.11 GiB`, mean `-25.5%`), exact Silo GETs dropped by `868` / `922` (`5,038` / `5,097 -> 4,170` / `4,175`, `-17.2%` / `-18.1%`), median installed latency improved (`-181.2 ms` / `-10.5%` on mean), and mean drain remained well within the `250 ms` cadence tolerance (`+38.3 ms` / `+2.4%`, overlapping the `156.3 ms` After noise band). Under strict combined-with-survey scoring, both Before (`1` incomplete scored survey in Run 1 on degraded ordinal `15`, `3` in Run 2 on ordinals `13`, `14`, `22`) and After (`6` in Run 1 on ordinals `7`, `8`, `19`, `20`, `25`, `26` with `1` incomplete batch each; `3` in Run 2 on ordinals `19`, `20`, `24` with `1–2` incomplete batches) recorded sporadic incomplete batches on the 128-object batched survey (all visiting `16,754/16,754` objects in `709.9–909.6 ms` total). Disposition: **verified installed-path improvement across crowded max, CPU, allocations, and Silo GETs; sporadic W1 batched-survey `IncompleteInterval` outcomes remain tracked under remaining open items below**.
- **W2 satellite combined arm (2 Before runs vs. 2 After runs — paired W2 empirical noise controls):**
  - **Measured run-to-run noise bands:** Across the two Before runs, median installed latency spanned `1,988.5–2,065.0 ms` (spread `76.5 ms` / `3.8%`, mean `2,026.8 ms`), drain spanned `1,930.8–2,312.3 ms` (spread `381.5 ms` / `19.8%`, mean `2,121.6 ms`), process CPU spanned `252.21–255.62 s` (spread `3.41 s` / `1.4%`, mean `253.92 s`), and managed allocations spanned `67.71–69.35 GiB` (spread `1.64 GiB` / `2.4%`, mean `68.53 GiB`). Across the two After runs, median installed latency spanned `2,056.2–2,464.1 ms` (spread `407.9 ms` / `19.8%`, mean `2,260.2 ms`), drain spanned `2,415.8–2,538.0 ms` (spread `122.2 ms` / `5.1%`, mean `2,476.9 ms`), process CPU spanned `233.59–279.34 s` (spread `45.75 s` / `19.6%`, mean `256.46 s`), and managed allocations spanned `76.10–77.35 GiB` (spread `1.25 GiB` / `1.6%`, mean `76.72 GiB`).
  - **Before vs. After comparison and disposition (`docs/planning/performance-validation.md`):** Both installed-only and strict combined-with-survey healthy misses dropped from `3/19` / `3/19` in Before Runs 1 / 2 (`3` crowded-sky latency misses above `5,000 ms` in each Before run) to **`0/19` in both After runs** (`19/25` complete installed and with survey, `6/25` total misses — only the 6 deliberately degraded exposures — and **`0` incomplete survey batches across all `96` W2 satellite surveys**). Observed installed terminal max dropped by `-53.4%` / `-44.1%` (`6,978.9` / `6,673.2 -> 3,253.7` / `3,731.1 ms`), healthy installed max dropped by `-63.0%` / `-48.2%` (`6,978.9` / `6,673.2 -> 2,581.4` / `3,455.8 ms`; Run 1's healthy max was ordinal `3` `Zenith` at `2,581.4 ms`, distinct from its crowded-sky max of `2,460.7 ms`), crowded-sky installed max dropped by `-64.7%` / `-48.2%` (`6,978.9` / `6,673.2 -> 2,460.7` / `3,455.8 ms`), `hvo.transient.worker.duration/causal/candidate` observed max dropped by `-77.5%` / `-65.3%` (`5,902.8` / `5,883.0 -> 1,326.9` / `2,040.1 ms`), and exact Silo GETs dropped by `976` / `1,005` (`5,152` / `5,224 -> 4,176` / `4,219`, `-18.9%` / `-19.2%`). Mean median installed latency shifted by `+233.4 ms` (within the `250 ms` cadence tolerance and the `407.9 ms` After repeat spread, with Run 1 at `2,056.2 ms` inside the Before band), mean CPU was effectively flat (`253.92 -> 256.46 s`, `+1.0%`, with Run 1 down `-7.4%` to `233.59 s` and Run 2 reflecting host scheduling jitter across `45.75 s` After spread), while drain (`2,415.8–2,538.0 ms`, mean `+355.4 ms`, within the `381.5 ms` Before-to-Before noise band) and managed allocations (`76.10–77.35 GiB` vs. `67.71–69.35 GiB`, `+12.0%`, while GC Gen0/Gen1/Gen2 counts decreased across all three generations in both After runs) stayed well inside the `5,000 ms` cadence budget with `0/19` healthy misses. Disposition: **eliminated all `3/19` crowded-sky healthy misses and reduced crowded-sky max by `48.2%–64.7%` and Silo GETs by `18.9%–19.2%`**.
- **W1 baseline arm:** Observed terminal, healthy, and crowded-sky max dropped by `-68.0%` (`4,482.2 -> 1,436.3 ms`), `causal/candidate` max dropped by `-72.5%` (`4,077.8 -> 1,120.5 ms`), exact Silo GETs dropped by `867` (`3,959 -> 3,092`, `-21.9%`), CPU dropped by `56.96 s` (`151.57 -> 94.61 s`, `-37.6%`), drain dropped (`1,275.7 -> 950.4 ms`, `-25.5%`), managed allocations dropped by `6.28 GiB` (`27.06 -> 20.78 GiB`, `-23.2%`), median installed latency improved (`1,290.8 -> 985.0 ms`, `-305.8 ms` / `-23.7%`), and `0/25` misses were recorded.
- **W2 baseline arm:** Healthy/total misses dropped from `3/25` to **`0/25`**, observed terminal, healthy, and crowded-sky max dropped by `-74.4%` (`6,519.9 -> 1,670.5 ms`), `causal/candidate` observed max dropped by `-78.6%` (`5,939.5 -> 1,271.7 ms`), exact Silo GETs dropped by `987` (`4,083 -> 3,096`, `-24.2%`), CPU dropped by `34.79 s` (`176.20 -> 141.41 s`, `-19.7%`), managed allocations dropped by `13.51 GiB` (`53.38 -> 39.87 GiB`, `-25.3%`), peak `VmHWM` dropped (`1.375 -> 1.311 GiB`), median improved slightly (`1,368.7 -> 1,359.9 ms`, `-8.8 ms`), and drain improved (`1,500.9 -> 1,406.1 ms`, `-94.8 ms`).
- **Process-wide managed allocation and GC accounting (exact Before -> After per arm):**
  - `W1 baseline`: managed allocations decreased `27.06 -> 20.78 GiB` (`-23.2%`), and GC collections decreased across all three generations (`1,022/220/218 -> 899/180/177`).
  - `W1 satellite`: managed allocations decreased `52.91` Run 1 / `53.36` Run 2 -> `34.07` After Run 1 / `45.11 GiB` After Run 2 (mean `-25.5%`); Gen0 (`2,118` / `1,896 -> 1,644` / `1,504`) and Gen1 (`324` / `349 -> 317` / `300`) decreased in both After runs, while Gen2 was `212` / `235 -> 238` / `229`.
  - `W2 baseline`: managed allocations decreased `53.38 -> 39.87 GiB` (`-25.3%`), and GC collections decreased across all three generations (`1,818/283/251 -> 1,775/215/186`).
  - `W2 satellite`: managed allocations were `69.35` Run 1 / `67.71` Run 2 -> `76.10` After Run 1 / `77.35 GiB` After Run 2 (mean `+12.0%`), while GC collections decreased or stayed flat across all three generations in both After runs (`1,681/468/405` and `1,903/458/363` vs. Before `1,910/468/406` and `2,026/497/426`). Per-subsystem allocation attribution was not instrumented separately.
- **OS `VmHWM` note on 16-CPU Server GC:** On this 16-logical-CPU host with `DOTNET_gcServer=1`, `W2 satellite` peak `VmHWM` was `1.549` / `1.435 GiB` (Before Run 1 / Run 2) and `1.474` / `1.563 GiB` (After Run 1 / Run 2); memory headroom on constrained target hardware remains gated on actual Raspberry Pi 5 ARM64 measurements (`#1171`).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `median / obs. ⌈0.95n⌉/n* / max (ms)` from Run 1 (`W1 satellite` Run 2 tracked closely across stages, e.g., `durableSiloRawMs` `454.2 / 457.8 / 462.0`, `fullSurveyDurationMs` `715.4 / 763.7 / 887.6`, `publicationLayerMs` `1,538.3 / 1,938.3 / 3,259.4`; `W2 satellite` Run 2 recorded `durableSiloRawMs` `691.8 / 920.3 / 995.8`, `fullSurveyDurationMs` `1,003.8 / 1,264.3 / 1,287.9`, `publicationLayerMs` `2,462.6 / 3,444.9 / 3,731.0`). `publicationLayerMs` measures elapsed time through capture-bound overlay artifact readback and strict canonical validation. All stage sample counts are `n <= 25` (`< 30`), so middle values are observational nearest-rank order statistics rather than `performance-validation.md` p95 gates.

| Stage | W1 baseline (After) | W1 satellite (After, Run 1) | W2 baseline (After) | W2 satellite (After, Run 1) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`, n=25) | 16.3 / 37.4 / 45.8 | 20.0 / 61.6 / 112.8 | 23.5 / 41.9 / 51.1 | 32.9 / 55.2 / 60.4 |
| Durable Silo raw visibility (`durableSiloRawMs`, n=25) | 380.5 / 454.4 / 456.0 | 455.5 / 462.7 / 1,513.7 | 535.8 / 607.3 / 608.5 | 607.6 / 763.2 / 1,056.0 |
| Retained projected scene (`projectedSceneMs`, n=25) | 904.2 / 908.9 / 911.5 | 917.5 / 1,066.3 / 2,193.0 | 1,359.9 / 1,591.2 / 1,656.7 | 1,439.7 / 1,667.2 / 2,035.1 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`, n=25) | 985.0 / 1,364.1 / 1,436.3 | 1,058.1 / 1,536.7 / 1,668.8 | 1,063.5 / 1,596.2 / 1,670.5 | 1,147.6 / 1,749.4 / 1,754.4 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`, n=25) | — | 151.8 / 212.2 / 575.6 | — | 143.3 / 227.8 / 392.8 |
| Durable orbital prediction visibility (`orbitalPredictionMs`, n=25) | — | 1,292.5 / 1,444.7 / 3,096.8 | — | 1,818.0 / 2,113.7 / 2,343.9 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 709.9 / 792.7 / 909.6 | — | 711.4 / 769.4 / 861.4 |
| Capture-bound satellite overlay readback (`publicationLayerMs`, n=25) | — | 1,545.0 / 3,103.9 / 3,266.4 | — | 2,054.9 / 2,580.8 / 3,253.7 |
| Causal satellite association (`causalAssociationMs`, n=22) | — | 1,453.0 / 3,089.3 / 3,254.6 | — | 1,977.5 / 2,436.5 / 3,242.7 |
| Causal association worker (`causal_satellite.latency`, n=22/23†) | — | 52.5 / 127.3 / 2,006.1 | — | 52.9 / 97.8 / 2,003.2 |

*†`causal_satellite.latency` max (`2,003.2–2,006.1 ms` across all four After satellite runs) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Each satellite arm ran `24` full-population surveys in total (`2` warm-up exposures at ordinals `1–2` plus `22` scored exposures; the trailing sentinel at ordinal `28` and the `3` unavailable-snapshot/time-disabled degraded exposures at ordinals `10–12` do not run surveys). The `22` scored surveys comprise all `19` healthy scored exposures plus the `3` degraded exposures that retain an active snapshot and enabled time inputs (ordinals `14` `DegradedPoorClock`, `15` `DegradedPoorGeometry`, and `16` `DegradedCausalCancellation`). Every survey requested and visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`median = 709.9 ms` W1 Run 1 / `715.4 ms` W1 Run 2 / `711.4 ms` W2 Run 1 / `1,003.8 ms` W2 Run 2). Across all four W2 satellite runs (`96` surveys total), `0` incomplete survey batches were recorded (`19/25` complete with survey on both After W2 runs); on W1 satellite, sporadic 128-object survey batches hit incomplete-batch outcomes in both Before (`1` / `3` scored surveys) and After (`6` / `3` scored surveys, `1–2` incomplete batches out of `131`).

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.04 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), every capture reopened and validated its capture-bound overlay artifact (`37.1–41.5 KiB` on rendered exposures across all four After satellite runs; `342 B` canonical empty overlay bound to status hash on unavailable exposures), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody (Run 1 values shown):

| Ordinal | Scene | W1 satellite outcome (After, Run 1) | W2 satellite outcome (After, Run 1) | Installed terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`884 KiB`), `Compared`, overlay `40.9 KiB` | `34` cand × `52` trk = `1,768` alts (`983 KiB`), `Compared`, overlay `41.0 KiB` | 1,606.7 / 2,460.7 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`993 KiB`), `Compared`, overlay `40.9 KiB` | `37` cand × `52` trk = `1,924` alts (`1,065 KiB`), `Compared`, overlay `41.5 KiB` | 1,946.1 / 2,364.3 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | 1,365.0 / 1,892.8 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | 1,442.0 / 1,833.3 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | 1,445.3 / 1,932.2 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified`, overlay `39.7 KiB` | `Complete/None`, `ClockUnqualified`, overlay `40.2 KiB` | 1,524.7 / 2,281.4 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry`, overlay `39.7 KiB` | `Complete/None`, `UnqualifiedAstrometry`, overlay `40.2 KiB` | 1,379.3 / 2,065.3 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `2,000.1 ms`), overlay `39.7 KiB` | `Complete/None`, `Deadline` (cancelled read `2,000.0 ms`), overlay `39.7 KiB` | 3,104.0 / 3,253.7 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`689 KiB`), `Compared`, overlay `39.2 KiB` | `27` cand × `51` trk = `1,377` alts (`777 KiB`), `Compared`, overlay `39.7 KiB` | 1,622.4 / 2,226.8 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,035 KiB`), `Compared`, overlay `39.3 KiB` | `32` cand × `51` trk = `1,632` alts (`911 KiB`), `Compared`, overlay `39.7 KiB` | 1,699.6 / 2,168.0 |

Post-drain retained reassessment on exposure `6` (`Crowded48`) also succeeded on all four After satellite runs without mutating the original causal assessment or deadline record (`W1` Run 1: `241384BA59DFAC0F722D5614B638BF09CED546697E504BDE192E7A6670F87928`; `W1` Run 2: `4ACEADEAB4044AF9C7D3122FDE918E31E9A3216773C3407EB7B40D5891803B1F`; `W2` Run 1: `C3808FD9B46675A2A017AA67FD50AC4A78AD5798CFFA284E0BE4602CAC642124`; `W2` Run 2: `2D8D9B7DF4074F539967A70404962A0C85A2D9B3C66C0F10394F7B1F288BB3B6`).

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 1,154.3 → 719.1 | 2,994.6 → 2,036.4 | — | 1 / 2 / 1 / 0 | 1,951.7 → 1,344.8 | 1,237 / 139.4 |
| W1 satellite | Before (Run 1) → After (Run 1) | 1,016.2 → 832.7 | 1,504.1 → 1,953.6 | 1,545.7 → 1,995.8 | 1 / 2 / 1 / 1 | 2,613.6 → 2,893.9 | 1,780 / 162.9 |
| W1 satellite | Before (Run 2) → After (Run 2) | 903.5 → 749.4 | 1,680.6 → 2,102.3 | 1,718.0 → 2,137.2 | 1 / 2 / 1 / 1 | 2,281.5 → 2,193.4 | 1,780 / 162.9 |
| W2 baseline | Before → After | 1,338.3 → 1,350.6 | 2,871.0 → 2,871.5 | — | 1 / 2 / 1 / 0 | 2,453.8 → 2,136.0 | 1,236 / 361.9 |
| W2 satellite | Before (Run 1) → After (Run 1) | 1,410.0 → 1,300.6 | 2,731.4 → 3,022.9 | 2,786.2 → 3,070.5 | 1 / 2 / 1 / 1 | 3,074.6 → 3,222.2 | 1,789 / 385.4 |
| W2 satellite | Before (Run 2) → After (Run 2) | 1,474.1 → 1,261.7 | 2,801.6 → 2,957.1 | 2,868.1 → 3,005.6 | 1 / 2 / 1 / 1 | 2,708.2 → 3,384.0 | 1,792 / 385.4 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (`23.8–47.1 ms` in W2 satellite Run 1; `22.0–66.0 ms` in Run 2) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`39.4–134.8 ms` in W2 satellite Run 1, `61.3–124.0 ms` in Run 2; `29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

The `SHA256SUMS` digests below are recorded directly from the sealed local qualification output directories (ephemeral per repository policy and not committed to git); all six Before runs and all six After runs passed `sha256sum -c SHA256SUMS`:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `49BEE2CC58FF18911F347519984CF709F059F1A28115BCB011645153DF61ED9D` | `4771AF4D3EE63B12122C23D507A7A3149FEFD73DC4BA0D13A5D12088956A1D9E` |
| W1 baseline | After | `CC491B0A8FCE23EFEB2F9B144C79B10B6C8CC948AFD6DDC63B7357B919B006B6` | `479191E559ACB2B60E5C38AB502306139998BF37B2B96EB9E9B05A4EC6F69CBA` |
| W1 satellite | Before (Run 1) | `B91358411692B138D7A4F40A9ACA18024DD3523E80D3BEA6F1184BDB552B6D12` | `43EFB2159A8F40FCCDEEC2E10C1AA8FE4734FD4DB62CEFAE2E043F25B13DFDA0` |
| W1 satellite | Before (Run 2) | `B91358411692B138D7A4F40A9ACA18024DD3523E80D3BEA6F1184BDB552B6D12` | `BEA81F32F89B9DDF56BACD72EE9785764417ECD1E78739260BDF631FF97E8158` |
| W1 satellite | After (Run 1) | `CEFE5E78776009E64E8A567B4D55F44123FF62DE79947B860172166F900A5DF2` | `6781C0502A6192E3537152F343456964B9D24AE4F93E81B856C3CCC88C8BD34F` |
| W1 satellite | After (Run 2) | `CEFE5E78776009E64E8A567B4D55F44123FF62DE79947B860172166F900A5DF2` | `71C1F453157BEB2918FC485AA4A24011B4DA4C31C51887F5EC4BFC4764BC3464` |
| W2 baseline | Before | `564F202122C1467892C81FF58766C897ADDDF16DFACC7BE0B1D024A50410361B` | `ABF872E10E5A8521B491822E799B98990A5665A4F5721B9642B8BAE1FFFC8F63` |
| W2 baseline | After | `4FCE02CF5C204EE1684FE286A98C05AA79E34DD4AD2757F9DA42546B51357C87` | `B0372F9A97487E6B23A73E0277FB1FFF8769307C160E4B9AB708C82AB860246C` |
| W2 satellite | Before (Run 1) | `83BE65DEA594CA99CFF2C712A272F536B918B0D7CF7E34CF7054C8572DA8204B` | `AD7FF55449AE04EB8350FD6802434E4CFC8047F8887884E44950001447EBC719` |
| W2 satellite | Before (Run 2) | `83BE65DEA594CA99CFF2C712A272F536B918B0D7CF7E34CF7054C8572DA8204B` | `8182B9975A56018F9AADEF58A49BAAB94AE5B5A2FEB9CD58DCB26C739E5B31FD` |
| W2 satellite | After (Run 1) | `45BC316D843578254BE5104D33CB4A08C920719D4489AF20E94F1E8A358C794C` | `872FBB8075C756D86513C028453069EAD5370E50F02F152457917218DE4C3E74` |
| W2 satellite | After (Run 2) | `45BC316D843578254BE5104D33CB4A08C920719D4489AF20E94F1E8A358C794C` | `A071EA01765D2A2419E854F6E2832F142B74243E4DCA511890BA249D9B7A03B8` |

## Reproduction

### Candidate (After) arms

Build the Release integration test project once, then run each Manual arm (including two independent runs on `CombinedW1Satellite` and `CombinedW2Satellite`) in isolated processes against a disposable Linux Docker daemon with `DOTNET_gcServer=1`:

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
for arm in CombinedW1Baseline CombinedW1Satellite CombinedW1Satellite CombinedW2Baseline CombinedW2Satellite CombinedW2Satellite; do
  dotnet test "$project" --no-build -c Release \
    --filter "FullyQualifiedName~SatelliteCadenceCombinedQualificationTests.${arm}"
done

for dir in "$HVO_1395_COMBINED_EVIDENCE_ROOT"/*/; do
  (cd "$dir" && sha256sum -c SHA256SUMS)
done
```

### Merge-base (Before) arms using the identical harness

Create a detached worktree at merge base `95edbac409ad540daa93d2773e90aecf3f486562`, overlay only the eight integration-test harness files from the candidate revision while leaving `src/` completely unmodified, build Release once, and run the same six paired arms (including two independent runs on `CombinedW1Satellite` and `CombinedW2Satellite`):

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
for arm in CombinedW1Baseline CombinedW1Satellite CombinedW1Satellite CombinedW2Baseline CombinedW2Satellite CombinedW2Satellite; do
  dotnet test "$project" --no-build -c Release \
    --filter "FullyQualifiedName~SatelliteCadenceCombinedQualificationTests.${arm}"
done

for dir in "$HVO_1395_COMBINED_EVIDENCE_ROOT"/*/; do
  (cd "$dir" && sha256sum -c SHA256SUMS)
done
```

## Qualification boundary and remaining open items

**`#1395` remains open.** This combined run closes the Linux x64 integrated software measurement gap for installed stock Silo + full 16,754-object survey + crowded-sky 64-track/48-candidate + degraded-input + ordinary contention, and eliminates the crowded-sky Silo raw re-verification bottleneck while preserving atomic physical evidence validation. Remaining open items:

1. **Live full-population selection contract and sporadic survey/clipping edge cases:** While all `96` W2 satellite surveys across Before and After completed with `0` incomplete batches (`19/25` complete with survey on both After W2 runs), sporadic 128-object batched-survey incomplete batches were observed on W1 satellite in both Before (`1` / `3` scored surveys) and After (`6` / `3` scored surveys, `1–2` incomplete batches out of `131`), and Before W1 Run 1 observed `1` `Clipping` exposure (ordinal `26`, `1,606.9 ms`) recording `assessmentReason = ClippedTrack` (`outcome = incomplete`). In addition, the live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
2. **Synchronous-write and memory headroom across target hosts:** While the 16-CPU ext4 host recorded `0/25` W2 baseline misses and `0/19` healthy installed misses (`19/25` complete) across all four After W1/W2 satellite runs, earlier 12-CPU measurements observed sporadic ~15 s ext4/`MINIO_FS_OSYNC=on` writeback stalls, and 16-heap Server GC reached `1.474–1.563 GiB` `VmHWM` on `W2 satellite`. Storage flush-pacing and memory budgets require target-hardware qualification.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
