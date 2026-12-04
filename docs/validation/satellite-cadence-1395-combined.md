# Combined installed stock-Silo, full-population, crowded-sky, degraded-input, and contention satellite cadence qualification for #1395

Refs #1395

This report records the integrated Linux x64 software qualification that combines:

1. Installed standalone CameraAgent with versioned stock Silo (`MINIO_FS_OSYNC=on`, `DOTNET_gcServer=1`).
2. The full 16,754-object active orbital population (SGP4 initialization template cache and deferred interior projection from `#2354`) with batched 128-object full-catalog orbital surveys alongside the live 64-object / 64-track capture prediction step.
3. Crowded-sky `EdgeCrowdedV1` installed CameraAgent limits from `#2358` (64 tracks, 48 candidates, 3,072 alternatives, 2 MiB SQLite assessment cap).
4. Six deliberately degraded exposures (time inputs disabled, stale snapshot, missing snapshot, unqualified clock, unqualified astrometry, and causal read cancellation at the 2.0 s execution budget).
5. Concurrent ordinary storage/retention, space-weather notice lifecycle, HTTP 429 orbital-refresh halt, and 6-hour pass-planning contention against the 16,754-object snapshot.

The combined run exposed a deterministic O(K × raw-size) bottleneck on crowded exposures in `TransientWorkerService.PersistCausalBatchAsync`, where each candidate reservation re-downloaded and re-SHA-256-hashed all three immutable raw source frames from stock Silo and executed separate SQLite `FULL`-sync commits. This document reports 12 paired before/after measurements (6 Before + 6 After, including two independent Before and two independent After repeat runs on both `W1 satellite` and `W2 satellite`) on the same Linux x64 host and identical qualification harness (including capture-bound overlay readback inside the timed causal endpoint, exact per-survey `OrbitalPredictionReason` recording, and separate installed-only vs. strict combined-with-survey completeness scoring), with all emitted manifests and `results.json` files verified via `sha256sum -c SHA256SUMS` inside the sealed local qualification output directories.

## Workload manifest and hardware declaration

- **Hardware and OS:** Intel(R) Core(TM) i9-14900K (16 logical CPUs), 23.4 GiB RAM (`25,125,539,840` bytes), Ubuntu 24.04.5 LTS, Linux `6.8.0-151-generic` x86_64, ext4 filesystem.
- **Runtime and toolchain:** .NET SDK `10.0.402`, .NET runtime `10.0.15`, Release configuration, Server GC (`DOTNET_gcServer=1`).
- **Installed storage:** Disposable Docker stock Silo container (`docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329`) with `MINIO_FS_OSYNC=on`. Each arm runs in an isolated test process with fresh SQLite journals, fresh stock Silo bucket, and independent kernel `VmHWM` peak tracking.
- **Merge base (Before):** `development/v1` at `95edbac409ad540daa93d2773e90aecf3f486562` (unmodified `src/` tree `0f37b09c3f18c2156e81d621d3a612b83eda20d8`), built once with the 8-file qualification harness overlay (`tests/` tree `940e7441e00d93f2356e8267bfd2f014bcc4f481`, which excludes unit-only `TransientCandidateBatchVerificationTests.cs`; see Reproduction below) and reused identically across all 6 Before runs:
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `AF3CFE3D961419BA7DE7A77EAA8B16F9A21C0E2CFB60F8ABAF40DF5A00A6232E`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `A6BEC62E130BCF2CF03641E575750FC193BF2020AE94AD25E61809521C592692`
- **Candidate (After):** `agent/1395-combined-installed-full-pop-qual` (`src/` tree `e12ac15a6b9cb0222da9b908fc858f1be9da8aa3`, `tests/` tree `479941e81c714e302edc9c725eb741d4f1bece42`, built on top of `280aa73a950a497c5ce3863499c2d0ad0c4ea900` with atomic single-transaction `ReserveBatchAsync`, unconditional whole-batch count and held-byte ceiling enforcement including already-reserved pre-existing batches on restart across both satellite-admission-enabled `ReserveBatchValidatedAsync` and satellite-admission-disabled `SqliteTransientRuntimeStore.ReconcileAsync`, head-of-line non-clearing capacity deadlock settling when zero drainable reservations exist outside the batch, legacy partial-batch restart recovery preserving existing durable reservations and clearing stale satellite-admission markers, shared `TransientLanePressure.ComputeNextPressureState` / `IsRecovered` / `RetireHistoryFrameAsync` pressure and retirement helpers, pre-retirement admission/age/recovery-threshold gating so rejected captures such as aged orphan recoveries never release predecessor custody, durable `causal-history-retired` stage events plus post-commit structured logging (`EventId 2252`) when oversized idle history is retired, exclusion of pressure-retired predecessors in `LoadWindowAsync` and `IsCausalWindowCompleteAsync` so Silo expiry of unheld retired history cannot quarantine a fresh contiguous target or re-latch hard pressure, non-spinning unreadable-snapshot replay handling, single pre-serialized extraction payload persistence, and pinned 16,754-object survey scoring with per-survey incomplete-reason reporting) and reused identically across all 6 After runs:
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `0CACE3978C018BB91E02E84D0940398C88DCA716D2958BBB57F29FDA4DFFFFB9`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `6E3375E0C471E807D61B8D92899BD9DFE7AEF1149A04204C2EEDBDFA96EFD8F4`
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
  - **Sample unit and tail reporting (`n < 30`):** Each arm measures `n = 25` scored exposures (`n = 22` scored surveys, `n = 22–23` causal associations and candidate-bearing worker events, and `n = 18–22` complete-with-survey latency samples across the eight satellite runs, including `n = 18` and `n = 19` on W1 runs with incomplete survey batches). Per `docs/planning/performance-validation.md`, because `n < 30`, **no statistically supported `p95` gate is claimed**; the primary latency summary metrics are **median (`p50`)** and **observed maximum (`max`)**. Where an additional order statistic is shown alongside median and max for continuity with `results.json` (`obs. ⌈0.95n⌉/n`, i.e., rank `24/25`, `22/23`, `21/22`, or `20/21` when `n >= 20`, and `—` when `results.json` omits `p95Ms` for `n < 20`), it is labeled strictly as an **observational nearest-rank summary (`n < 30`)**, not a `performance-validation.md` p95 gate.
  - **Predeclared regression tolerance and paired noise bands:** Against the `5,000 ms` nominal cadence budget and strict `IsCausalMiss` deadline, a non-tail median/drain/CPU/allocation shift is treated as a material regression only if it exceeds both (a) the measured run-to-run noise band established by paired repeat runs on that same workload (`2` Before + `2` After `W1 satellite` runs for W1; `2` Before + `2` After `W2 satellite` runs for W2) and (b) `5%` of the cadence budget (`250 ms`) for latency/drain, or causes an unexplained increase in causal misses, observed max, CPU, allocations, or Silo GETs.

## Production bottleneck identified and bounded fix

On unmodified `development/v1` (`95edbac`), crowded exposures under `#2358`'s 48-candidate profile produced 24–37 transient candidates per frame. In `TransientWorkerService.PersistCausalBatchAsync`:

1. `SqliteTransientCandidateJournal.ReserveAsync` was invoked once per candidate in the batch, and each call ran `VerifySourcePairAsync` -> `SiloArtifactStorage.VerifyLiveRawPairAsync`, re-downloading and re-SHA-256-hashing all three immutable raw frames plus sidecars from stock Silo `K` separate times per frame (for a 37-candidate W2 frame, `37 × 3 × 12,879,360` bytes = `37 × 3 × 12.28 MiB ≈ 1.33 GiB` of redundant Silo reads and hashing) and executing `K` separate SQLite `FULL`-sync commits.
2. `SqliteTransientRuntimeStore.PersistCausalExtractionAsync` re-serialized and re-hashed the multi-candidate `extraction` JSON `K` times per frame.

**Bounded atomic fix (`src/` diff restricted strictly to `RawIngress` + `Transients` — zero changes to `HVO.SkyMonitor.Astronomy` or orbital code):**

- Added internal `SqliteTransientCandidateJournal.ReserveBatchAsync(reservations, cancellationToken)` so a single causal batch reads one `DEFERRED` snapshot, physically verifies each unique immutable raw source pair once within that single attempt (never caching verification across calls or retries), validates all snapshot invariants, quarantine/conflict state, intra-batch and stored event-agent ownership, and cumulative projected lane capacity for the entire batch **before** executing the first SQLite write, and commits all `K` new candidate reservations atomically inside one `BEGIN IMMEDIATE` SQLite transaction. Existing reservations resolved on an unreadable durable source row are preserved directly without spin-retrying while holding the raw-ingress lifecycle lock, whereas any new candidate referencing an unreadable durable source row is immediately quarantined and rejected. Standalone `ReserveAsync` behavior is unchanged, and any subsequent or mixed batch call physically re-verifies every source required by a new reservation before committing.
- Enforced batch count and distinct held-source byte limits unconditionally (including when `candidateCount <= distinctSourceCount`, when all context sources are already held, and when `newCandidateCount == 0` for a fully reserved pre-existing batch replayed after restart under tightened ceilings) across `ExceedsConfiguredBatchLimit`, `EnsureBatchCapacityAsync`, `EnsureExistingBatchWithinConfiguredLimitsAsync` (covering every all-existing exit path in `ReserveBatchCoreAsync` and `ReserveBatchValidatedAsync`), and `SqliteTransientRuntimeStore.ReconcileAsync` (checking batch count and distinct source bytes BEFORE writing `causal_succeeded = 1` on satellite-admission-disabled restart reconciliation). Distinguished drainable temporary backpressure (`capacity-backpressure`, where active drainable candidate reservations outside the current batch or quarantined work exist) from non-clearing capacity deadlocks (`ExceedsConfiguredLimit || CannotClearWhileWaiting`, including head-of-line queued frames or hard pressure latched solely by held context with zero drainable candidate reservations, and legacy partial batches whose `existing + missing` count exceeds the lane limit). Both `TransientWorkerService.ProcessFrameAsync` and `SqliteTransientRuntimeStore.ReconcileAsync` settle non-clearing capacity overflows to `transient-runtime.batch-capacity-exceeded` (`causal_succeeded = 0`), deleting only unreserved `transient_worker_candidates` slots while preserving and completing drainability metadata (`causal_extraction_json`, `candidate_payload`) for any pre-existing durable reservations and clearing `causal-satellite-admission-pending` so preserved reservations drain cleanly on timeout and subsequent exposures proceed without stalling.
- Centralized optional transient lane pressure state computation (`TransientLanePressure.ComputeNextPressureState`), hysteresis recovery (`TransientLanePressure.IsRecovered`), and history-retirement SQL (`TransientLanePressure.GetExecutionPinHoldClauseAsync` + `RetireHistoryFrameAsync`) across `SqliteRawCaptureJournal`, `SqliteTransientRuntimeStore` (including startup reconciliation `ReconcileRecoveredPressureOnStartupAsync`), and `SqliteTransientCandidateJournal` so idle causal history bytes alone—when zero active dispatches, waiting stages, candidate reservations, or quarantined rows remain—never permanently latch out fresh fitting captures as `optional-pressure` after ceiling tightening and drain. Evaluated all incoming capture eligibility, count, age, and recovery-threshold checks **before** retiring any idle history (and verified in memory that retiring eligible idle history actually makes the incoming capture fit before executing any SQLite update) so rejected captures (such as aged orphan recoveries in `RawIngressReconciler` / `SqliteRawCaptureJournal.RecoverAsync`) never release predecessor `retention_hold` custody. Recorded a durable `raw_capture_stage_events` receipt (`stage_key = 'causal-history-retired'`, `state = 'optional-pressure'`) in the same atomic transaction plus post-commit structured logging (`EventId 2252`), and excluded pressure-retired rows in `SqliteTransientRuntimeStore.LoadWindowAsync` and `IsCausalWindowCompleteAsync` so the worker treats pressure-retired predecessors as a clean context gap rather than attempting to open Silo files that Silo may have expired after `retention_hold` dropped to `0`.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs`, `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientLanePressureTests.cs`, and `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientWorkerRuntimeTests.cs` verifying single-read Silo byte accounting across a 16-candidate atomic batch, existing-reservation replay with zero extra reads, atomic rollback and physical re-verification on `BeforeReservationCommit` failure, pre-cancelled token rejection, unreadable durable source row handling on both deferred and immediate paths, SQLite `BEFORE INSERT`/`UPDATE`/`DELETE` write-sentinel trigger enforcement (with positive controls) proving zero SQLite writes are attempted on count-capacity, byte-capacity (including single-candidate byte overflow with all 3 sources already held and already-reserved pre-existing batches reopened under tightened byte or count ceilings), or temporary-backpressure rejections—and zero reservation writes (`transient_event_identities`, `transient_candidates`, `transient_candidate_sources`, `raw_captures.retention_hold`) on intra-batch and stored event-agent conflict rejections while expecting the durable `transient_candidate_conflicts` audit row (`TransientCandidateBatchVerificationTests.cs:634`)—worker-level count/byte overflow advancement, boundary count deadlock avoidance with queued later frames, exact `614,400`-byte ceiling held-context hard-pressure advancement, legacy `7/9` partial-batch restart recovery with `causal-satellite-admission-pending` without losing durable evidence, fully reserved pre-existing batch restart recovery under tightened byte (`614,400 > 500,000`) and count (`2 > 1`) ceilings in both satellite-admission-enabled and satellite-admission-disabled modes, post-tightening and post-drain fresh raw ingress admission under `500,000`-byte, `350,000`-byte, and `1`-candidate count ceilings, contiguous-predecessor fresh ingress in both `causalSatellites = true/false` where unheld pressure-retired predecessor files are actually deleted before the worker's first read (proving clean context-gap handling without quarantine or hard-pressure re-latch plus durable `causal-history-retired` stage receipts), aged orphan recovery rejection (both past `OptionalMaximumOldestAgeMinutes` and inside the recovery-threshold band while `pressure_state = 2`) preserving predecessor `retention_hold` custody untouched, startup hard-latch recovery on idle history, and all four physical-integrity regressions (published payload deleted/corrupted and staged sidecar deleted/corrupted — rejecting both new and mixed `[existing, new]` batches).

## Twelve-run Before vs. After paired measurements

All six paired Before runs (`95edbac` + 8-file harness overlay, including two independent `W1 satellite` runs and two independent `W2 satellite` runs for direct Before-to-Before noise measurement on both workloads) and all six After runs (all four arms plus second independent runs on both `W1 satellite` and `W2 satellite` for direct After-to-After noise measurement) passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, `28/28` capture-bound overlay readback verifications on all eight satellite runs, and `sha256sum -c SHA256SUMS` passing on every emitted local directory.

> **Note on `n < 30` order statistics:** Because each arm has `n = 25` scored exposures (`n = 22` scored surveys, `n = 22–23` causal associations and candidate-bearing worker events, and `n = 18–22` complete-with-survey samples across the eight satellite runs), **no `performance-validation.md` p95 gate is claimed**. The primary latency gates below are **median (`p50`)** and **observed maximum (`max`)**; where `n >= 20`, the middle value (`obs. ⌈0.95n⌉/n`) is reported strictly as an observational nearest-rank order statistic (`24/25` for terminal latency, `22/23`, `21/22`, or `20/21` for `causal/candidate` and `combined-with-survey`), and is shown as `—` when `results.json` omits `p95Ms` for `n < 20`.

### Installed-only causal scores (all 12 paired runs)

| Arm | Revision | Complete | Healthy misses | Total misses | Installed terminal median / obs. 24/25* / max (ms) | Healthy installed max (ms) | Crowded installed max (ms) | `causal/candidate` obs. ⌈0.95n⌉/n* / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | GC (0/1/2) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 1,290.8 / 3,206.6 / 3,689.0 | 3,689.0 | 3,689.0 | 2,944.5 / 3,409.3 (n=22) | 1,295.0 | 125.75 | 20.01 | 1,143/209/206 | 0.917 | 3,983 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 1,368.5 / 1,992.5 / 2,047.8 | 2,047.8 | 2,047.8 | 1,661.9 / 1,744.6 (n=22) | 1,191.2 | 139.66 | 21.65 | 1,102/171/168 | 0.899 | 3,076 |
| W1 satellite | Before (Run 1) | 19/25 | 3/19 | 9/25 | 2,303.8 / 5,666.3 / 6,419.8 | 6,419.8 | 6,419.8 | 5,048.2 / 5,610.1 (n=22) | 2,355.1 | 251.33 | 59.73 | 1,442/321/252 | 1.186 | 5,116 |
| W1 satellite | Before (Run 2) | 19/25 | 0/19 | 6/25 | 1,994.2 / 4,697.5 / 4,832.2 | 4,832.2 | 4,832.2 | 4,054.5 / 4,292.5 (n=22) | 1,643.5 | 214.62 | 49.35 | 1,492/337/251 | 1.082 | 5,053 |
| W1 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 1,765.1 / 2,298.6 / 3,433.9 | 2,298.6 | 2,229.5 | 1,475.4 / 1,555.0 (n=22) | 1,628.3 | 187.36 | 54.68 | 1,578/306/233 | 1.041 | 4,145 |
| W1 satellite | After (Run 2)† | 17/25 | 2/19† | 8/25† | 1,694.1 / 1,995.6 / 3,334.0 | 1,995.6 | 1,995.6 | 1,371.1 / 1,393.7 (n=22) | 1,473.9 | 171.75 | 37.08 | 1,435/316/232 | 1.160 | 4,109 |
| W2 baseline | Before | 25/25 | 3/25 | 3/25 | 1,512.0 / 6,074.2 / 7,222.3 | 7,222.3 | 7,222.3 | 5,689.8 / 6,126.9 (n=23) | 1,478.2 | 192.38 | 52.47 | 2,061/261/237 | 1.401 | 4,063 |
| W2 baseline | After | 25/25 | 0/25 | 0/25 | 1,434.6 / 1,592.0 / 1,746.9 | 1,746.9 | 1,746.9 | 1,246.5 / 1,387.9 (n=23) | 1,407.4 | 177.76 | 44.16 | 919/355/336 | 1.308 | 3,095 |
| W2 satellite | Before (Run 1) | 19/25 | 3/19 | 9/25 | 2,299.6 / 6,630.2 / 8,360.7 | 8,360.7 | 8,360.7 | 6,009.6 / 6,620.8 (n=23) | 2,338.9 | 277.42 | 86.21 | 2,009/527/428 | 1.501 | 5,211 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 2,147.9 / 6,109.7 / 7,312.3 | 7,312.3 | 7,312.3 | 5,593.4 / 6,336.8 (n=23) | 2,317.1 | 261.16 | 87.27 | 2,054/509/430 | 1.497 | 5,230 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 2,058.7 / 2,433.5 / 3,179.1 | 2,433.5 | 2,433.5 | 1,299.7 / 1,333.7 (n=23) | 2,318.7 | 223.87 | 60.85 | 1,628/432/372 | 1.481 | 4,214 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 2,055.0 / 2,469.5 / 3,329.2 | 2,469.5 | 2,469.5 | 1,276.2 / 1,322.1 (n=23) | 2,386.1 | 230.81 | 76.91 | 1,671/452/392 | 1.502 | 4,214 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate.*
*†In `W1 satellite` After Run 2, all `19/19` healthy exposures reached a terminal state well before the `5,000 ms` nominal cutoff and next exposure arrival (`healthy installed max = 1,995.6 ms`, `crowded installed max = 1,995.6 ms`), so **`0/19` healthy exposures missed on latency deadline** across all four After satellite runs (`W1 satellite` Runs 1–2 and `W2 satellite` Runs 1–2); however, `17/19` healthy exposures in W1 After Run 2 reached a completed outcome (`17/25` complete, `2/19` healthy misses, `8/25` total misses) because the two horizon-crossing `Clipping` scenes at ordinals `13` (terminal `1,752.6 ms`) and `26` (terminal `1,764.1 ms`) recorded `assessmentReason = ClippedTrack` (`outcome = incomplete`, unmodified orbital/association horizon-clipping outcome), which counts as a miss under `IsCausalMiss`. By contrast, `W1 satellite` Before Run 1 missed `3/19` crowded exposures on the `5,000 ms` latency deadline (`Crowded40` ordinal `5` at `5,227.3 ms`, `Crowded48` ordinal `6` at `5,666.3 ms`, and `Crowded48` ordinal `18` at `6,419.8 ms`), and both `W2 satellite` Before runs missed `3/19` crowded exposures on latency (`5,543.4–8,360.7 ms`).*

### Strict combined-with-survey scores (satellite arms)

Baseline arms do not run orbital surveys and are not scored here. For satellite arms, `Complete (with survey)` requires installed-only completion **and** a complete 16,754-object survey (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`).

| Arm | Revision | Complete (with survey) | Healthy misses (with survey) | Total misses (with survey) | Incomplete scored surveys (max batches, exact reason) | Combined-with-survey median / obs. ⌈0.95n⌉/n* / max (ms) | Healthy combined max (ms) | Crowded combined max (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 satellite | Before (Run 1) | 17/25 | 5/19 | 11/25 | 3 (max 1, `IncompleteInterval`) | 2,365.3 / — / 6,419.8 (n=19) | 6,419.8 | 6,419.8 |
| W1 satellite | Before (Run 2) | 18/25 | 1/19 | 7/25 | 1 (max 1, `IncompleteInterval`) | 2,067.5 / 4,697.5 / 4,832.2 (n=21) | 4,832.2 | 4,832.2 |
| W1 satellite | After (Run 1) | 15/25 | 4/19 | 10/25 | 4 (max 1, `IncompleteInterval`) | 1,765.1 / — / 3,433.9 (n=18) | 2,229.5 | 2,229.5 |
| W1 satellite | After (Run 2)† | 17/25 | 2/19† | 8/25† | 0 (max 0) | 1,703.8 / 1,995.6 / 3,334.0 (n=22) | 1,995.6 | 1,995.6 |
| W2 satellite | Before (Run 1) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,301.9 / 6,630.2 / 8,360.7 (n=22) | 8,360.7 | 8,360.7 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,153.4 / 6,109.7 / 7,312.3 (n=22) | 7,312.3 | 7,312.3 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,074.1 / 2,433.5 / 3,179.1 (n=22) | 2,433.5 | 2,433.5 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,055.2 / 2,469.5 / 3,329.2 (n=22) | 2,469.5 | 2,469.5 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate; `—` denotes `n < 20` where `results.json` omits `p95Ms`.*
*†`W1 satellite` After Run 2 recorded `0` incomplete scored surveys (`n = 22` complete scored surveys; `1` unscored warm-up survey at ordinal `1` recorded `1` `IncompleteInterval` batch); its `2/19` healthy misses are solely the two `ClippedTrack` horizon-crossing outcomes noted above.*

### Key Before vs. After takeaways, regression-rule dispositions, and allocation/GC accounting

- **W1 satellite combined arm (2 Before runs vs. 2 After runs — paired W1 empirical noise controls):**
  - **Measured run-to-run noise bands:** Across the two Before runs, median installed latency spanned `1,994.2–2,303.8 ms` (spread `309.6 ms` / `15.5%`, mean `2,149.0 ms`), drain spanned `1,643.5–2,355.1 ms` (spread `711.6 ms` / `43.3%`, mean `1,999.3 ms`), process CPU (`resources.cpuMs`) spanned `214.62–251.33 s` (spread `36.71 s` / `17.1%`, mean `232.97 s`), and managed allocations spanned `49.35–59.73 GiB` (spread `10.38 GiB` / `21.0%`, mean `54.54 GiB`). Across the two After runs, median installed latency spanned `1,694.1–1,765.1 ms` (spread `70.9 ms` / `4.2%`, mean `1,729.6 ms`), drain spanned `1,473.9–1,628.3 ms` (spread `154.4 ms` / `10.5%`, mean `1,551.1 ms`), process CPU spanned `171.75–187.36 s` (spread `15.61 s` / `9.1%`, mean `179.55 s`), and managed allocations spanned `37.08–54.68 GiB` (spread `17.60 GiB` / `47.5%`, mean `45.88 GiB`).
  - **Before vs. After comparison and regression-rule disposition (`docs/planning/performance-validation.md`):** Latency-deadline misses on healthy exposures dropped from `3/19` in Before Run 1 (`Crowded40` `5,227.3 ms`, `Crowded48` `5,666.3 ms`, `Crowded48` `6,419.8 ms`) and `0/19` in Before Run 2 to **`0/19` latency-deadline misses in both After runs**. Observed installed terminal max dropped by `-46.5%` / `-31.0%` (`6,419.8` / `4,832.2 -> 3,433.9` / `3,334.0 ms`), healthy installed max dropped by `-64.2%` / `-58.7%` (`6,419.8` / `4,832.2 -> 2,298.6` / `1,995.6 ms`; Run 1's healthy max was ordinal `3` `Zenith` at `2,298.6 ms`, distinct from its crowded-sky max of `2,229.5 ms`), crowded-sky installed max dropped by `-65.3%` / `-58.7%` (`6,419.8` / `4,832.2 -> 2,229.5` / `1,995.6 ms`), `hvo.transient.worker.duration/causal/candidate` observed max dropped by `-72.3%` / `-67.5%` (`5,610.1` / `4,292.5 -> 1,555.0` / `1,393.7 ms`), median installed latency improved by `-19.5%` (`-419.4 ms` on mean), drain improved by `-22.4%` (`-448.2 ms` on mean), process CPU dropped in both After runs (`251.33` / `214.62 -> 187.36` / `171.75 s`, `-25.5%` / `-20.0%`, mean `-22.9%`), managed allocations dropped by `-15.9%` on mean (`54.54 -> 45.88 GiB`), and exact Silo GETs dropped by `971` / `944` (`5,116` / `5,053 -> 4,145` / `4,109`, `-19.0%` / `-18.7%`).
  - **Strict combined-with-survey `IncompleteInterval` attribution (regression rule):** Across all four W1 satellite runs, strict combined-with-survey healthy misses averaged `3.0/19` Before (`5/19` in Run 1, `1/19` in Run 2; Before-to-Before repeat spread `4/19`) and `3.0/19` After (`4/19` in Run 1, `2/19` in Run 2; `0` incomplete scored surveys in After Run 2). Per-survey reason instrumentation in `results.json` confirms that **100% of incomplete W1 survey batches across both Before (`3` in Run 1 on ordinals `4`, `14`, `22`; `1` in Run 2 on ordinal `19`) and After (`4` in Run 1 on ordinals `3`, `5`, `6`, `19`; `0` scored + `1` warm-up ordinal `1` in Run 2) reported `OrbitalPredictionReason.IncompleteInterval` on `1` of `131` batches while visiting all `16,754/16,754` objects in `732.2–1,135.5 ms` total** (~`5.6–8.7 ms` per 128-object batch vs. the `10,000 ms` per-batch deadline — never a latency or transient-pipeline failure). Confirming via `git diff 95edbac409ad540daa93d2773e90aecf3f486562..HEAD -- src/`, **zero lines of `HVO.SkyMonitor.Astronomy` or orbital prediction/sampling code changed** (only `RawIngress` and `Transients` changed); the sporadic W1 `IncompleteInterval` outcomes arise in unmodified `OrbitalExposureSampler` when wall-clock exposure timestamps from `CombinedClock` place one of the 16,754 synthetic objects on a grazing boundary of the narrower W1 (`1936 × 1216`) sensor FOV (and never occur on W2 across all `96` W2 surveys). Likewise, the two `ClippedTrack` incomplete outcomes on W1 After Run 2 ordinals `13` (`1,752.6 ms`) and `26` (`1,764.1 ms`) are unmodified horizon-clipping association outcomes occurring well inside the `5,000 ms` cadence budget. Disposition under the predeclared regression rule: **not a branch regression (zero Astronomy/orbital code modified; mean strict misses identical at `3.0/19` Before vs. After within the `4/19` Before repeat band; all installed-path crowded max, median, drain, CPU, allocation, and Silo GET metrics improved)**; pre-existing W1 `OrbitalExposureSampler` `IncompleteInterval` and horizon-crossing `ClippedTrack` edge cases remain tracked under remaining open items below.
- **W2 satellite combined arm (2 Before runs vs. 2 After runs — paired W2 empirical noise controls):**
  - **Measured run-to-run noise bands:** Across the two Before runs, median installed latency spanned `2,147.9–2,299.6 ms` (spread `151.6 ms` / `7.1%`, mean `2,223.7 ms`), drain spanned `2,317.1–2,338.9 ms` (spread `21.8 ms` / `0.9%`, mean `2,328.0 ms`), process CPU spanned `261.16–277.42 s` (spread `16.26 s` / `6.2%`, mean `269.29 s`), and managed allocations spanned `86.21–87.27 GiB` (spread `1.06 GiB` / `1.2%`, mean `86.74 GiB`). Across the two After runs, median installed latency spanned `2,055.0–2,058.7 ms` (spread `3.8 ms` / `0.2%`, mean `2,056.8 ms`), drain spanned `2,318.7–2,386.1 ms` (spread `67.4 ms` / `2.9%`, mean `2,352.4 ms`), process CPU spanned `223.87–230.81 s` (spread `6.95 s` / `3.1%`, mean `227.34 s`), and managed allocations spanned `60.85–76.91 GiB` (spread `16.07 GiB` / `26.4%`, mean `68.88 GiB`).
  - **Before vs. After comparison and regression-rule disposition (`docs/planning/performance-validation.md`):** Both installed-only and strict combined-with-survey healthy misses dropped from `3/19` / `3/19` in Before Runs 1 / 2 (`3` crowded-sky latency misses `5,543.4–8,360.7 ms` in each Before run) to **`0/19` in both After runs** (`19/25` complete installed and with survey, `6/25` total misses — only the 6 deliberately degraded exposures — and **`0` incomplete survey batches across all `96` W2 satellite surveys**). Observed installed terminal max dropped by `-62.0%` / `-54.5%` (`8,360.7` / `7,312.3 -> 3,179.1` / `3,329.2 ms`), healthy and crowded-sky installed max dropped by `-70.9%` / `-66.2%` (`8,360.7` / `7,312.3 -> 2,433.5` / `2,469.5 ms`), `hvo.transient.worker.duration/causal/candidate` observed max dropped by `-79.9%` / `-79.1%` (`6,620.8` / `6,336.8 -> 1,333.7` / `1,322.1 ms`), median installed latency improved by `-7.5%` (`2,223.7 -> 2,056.8 ms`, `-166.9 ms`), process CPU dropped by `-15.6%` (`269.29 -> 227.34 s`, `-19.3%` / `-11.6%`), managed allocations dropped by **`-20.6%` (`86.74 -> 68.88 GiB`, `-17.86 GiB`, with both After runs strictly below both Before runs)**, GC collections decreased across all three generations in both After runs (`2,009/527/428` and `2,054/509/430 -> 1,628/432/372` and `1,671/452/392`), exact Silo GETs dropped by `997` / `1,016` (`5,211` / `5,230 -> 4,214` / `4,214`, `-19.1%` / `-19.4%`), and drain remained flat (`+24.4 ms` / `+1.0%`, well inside both the `250 ms` cadence tolerance and the `67.4 ms` After spread). Disposition: **verified end-to-end improvement with zero regressions under the predeclared rule — eliminated all `3/19` crowded-sky healthy misses and reduced crowded-sky max by `66.2%–70.9%`, CPU by `15.6%`, allocations by `20.6%`, GC collections across all generations, and Silo GETs by `19.1%–19.4%`**.
- **W1 baseline arm:** Observed terminal, healthy, and crowded-sky max dropped by `-44.5%` (`3,689.0 -> 2,047.8 ms`), `causal/candidate` max dropped by `-48.8%` (`3,409.3 -> 1,744.6 ms`), exact Silo GETs dropped by `907` (`3,983 -> 3,076`, `-22.8%`), drain improved by `-8.0%` (`1,295.0 -> 1,191.2 ms`), peak `VmHWM` dropped (`0.917 -> 0.899 GiB`), GC collections decreased across all three generations (`1,143/209/206 -> 1,102/171/168`), and `0/25` misses were recorded. Single-run median (`+77.7 ms`), CPU (`+13.91 s`), and allocation (`+1.64 GiB`) shifts all sit well within the `250 ms` cadence tolerance and the measured W1 paired repeat noise bands (`309.6 ms` median, `36.71 s` CPU, `10.38–17.60 GiB` allocations).
- **W2 baseline arm:** Healthy/total misses dropped from `3/25` (`Crowded40` `6,074.2 ms`, `Crowded48` `7,222.3 ms`, `Crowded48` `5,905.1 ms`) to **`0/25`**, observed terminal, healthy, and crowded-sky max dropped by `-75.8%` (`7,222.3 -> 1,746.9 ms`), `causal/candidate` observed max dropped by `-77.3%` (`6,126.9 -> 1,387.9 ms`), exact Silo GETs dropped by `968` (`4,063 -> 3,095`, `-23.8%`), CPU dropped by `14.62 s` (`192.38 -> 177.76 s`, `-7.6%`), managed allocations dropped by `8.31 GiB` (`52.47 -> 44.16 GiB`, `-15.8%`), peak `VmHWM` dropped (`1.401 -> 1.308 GiB`), median improved (`1,512.0 -> 1,434.6 ms`, `-77.4 ms` / `-5.1%`), and drain improved (`1,478.2 -> 1,407.4 ms`, `-70.8 ms` / `-4.8%`).
- **Process-wide managed allocation and GC accounting (exact Before -> After per arm and variance attribution):**
  - **Code-path audit:** Line-by-line review of `git diff 95edbac409ad540daa93d2773e90aecf3f486562..HEAD -- src/` confirms zero large-buffer or raw-frame hot-path allocations were added; the branch replaces `K` redundant Silo raw downloads and `K` JSON serializations per frame with a single verification and single serialization (`-907` to `-1,016` exact Silo GETs per arm), and `SqliteRawCaptureJournal.IsOptionalAtHardLimitAsync` now reads `pressure_state` in the same query as lane totals.
  - `W1 baseline`: `20.01 -> 21.65 GiB` (`+1.64 GiB`, inside W1's `10.38–17.60 GiB` repeat spread), while GC collections decreased across all three generations (`1,143/209/206 -> 1,102/171/168`).
  - `W1 satellite`: `59.73` Run 1 / `49.35` Run 2 -> `54.68` After Run 1 / `37.08 GiB` After Run 2 (mean `-15.9%`, with `10.38 GiB` Before spread and `17.60 GiB` After spread on identical `169`-candidate / `7.69M`-probe workloads); Gen1 (`321` / `337 -> 306` / `316`) and Gen2 (`252` / `251 -> 233` / `232`) decreased in both After runs.
  - `W2 baseline`: `52.47 -> 44.16 GiB` (`-15.8%`, `-8.31 GiB`) directly exercising the changed `RawIngress` + `Transients` path on all `174` candidates; Gen0 dropped `-55.4%` (`2,061 -> 919`, with Gen1/Gen2 `261/237 -> 355/336`).
  - `W2 satellite`: `86.21` Run 1 / `87.27` Run 2 -> `60.85` After Run 1 / `76.91 GiB` After Run 2 (mean **`-20.6%` / `-17.86 GiB`**, with both After runs below both Before runs and a `16.07 GiB` After-to-After repeat spread on identical `174`-candidate / `7.67M`-probe work), and GC collections decreased across all three generations in both After runs (`2,009/527/428` and `2,054/509/430 -> 1,628/432/372` and `1,671/452/392`). Note that 16-heap Server GC `GC.GetTotalAllocatedBytes(precise: true)` exhibits intrinsic `10–18 GiB` run-to-run variance on satellite arms across identical binaries and workloads (accounting for why earlier single-pair runs saw W2 satellite Before cluster at the low end around `68.5 GiB` while the refreshed paired runs show Before at `86.21–87.27 GiB` and After at `60.85–76.91 GiB`).
- **OS `VmHWM` note on 16-CPU Server GC:** On this 16-logical-CPU host with `DOTNET_gcServer=1`, `W2 satellite` peak `VmHWM` was `1.501` / `1.497 GiB` (Before Run 1 / Run 2) and `1.481` / `1.502 GiB` (After Run 1 / Run 2); memory headroom on constrained target hardware remains gated on actual Raspberry Pi 5 ARM64 measurements (`#1171`).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `median / obs. ⌈0.95n⌉/n* / max (ms)` from Run 1 (`W1 satellite` Run 2 tracked closely across stages, e.g., `durableSiloRawMs` `456.4 / 460.7 / 462.1`, `fullSurveyDurationMs` `810.1 / 965.6 / 990.8`, `publicationLayerMs` `1,693.3 / 1,988.1 / 3,333.9`; `W2 satellite` Run 2 recorded `durableSiloRawMs` `609.0 / 760.4 / 765.6`, `fullSurveyDurationMs` `701.7 / 771.2 / 793.9`, `publicationLayerMs` `2,054.3 / 2,464.1 / 3,329.1`). `publicationLayerMs` measures elapsed time through capture-bound overlay artifact readback and strict canonical validation. All stage sample counts are `n <= 25` (`< 30`), so middle values are observational nearest-rank order statistics rather than `performance-validation.md` p95 gates.

| Stage | W1 baseline (After) | W1 satellite (After, Run 1) | W2 baseline (After) | W2 satellite (After, Run 1) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`, n=25) | 22.1 / 44.7 / 54.7 | 23.5 / 53.3 / 55.2 | 23.9 / 36.3 / 46.4 | 29.2 / 59.5 / 79.8 |
| Durable Silo raw visibility (`durableSiloRawMs`, n=25) | 531.1 / 607.3 / 907.3 | 459.6 / 608.2 / 620.8 | 605.5 / 679.4 / 681.3 | 608.9 / 762.9 / 835.5 |
| Retained projected scene (`projectedSceneMs`, n=25) | 1,137.1 / 1,361.1 / 1,901.8 | 1,063.0 / 1,213.1 / 1,451.6 | 1,433.2 / 1,587.4 / 1,592.0 | 1,436.4 / 1,583.6 / 1,740.4 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`, n=25) | 1,368.5 / 1,992.5 / 2,047.8 | 1,220.2 / 1,778.4 / 1,911.8 | 1,206.8 / 1,527.7 / 1,746.9 | 1,210.2 / 1,672.9 / 1,817.3 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`, n=25) | — | 169.6 / 234.0 / 234.4 | — | 147.8 / 244.7 / 345.1 |
| Durable orbital prediction visibility (`orbitalPredictionMs`, n=25) | — | 1,511.4 / 1,934.9 / 1,979.0 | — | 1,818.4 / 2,119.3 / 2,188.9 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 866.4 / 1,081.6 / 1,123.9 | — | 704.1 / 763.7 / 834.1 |
| Capture-bound satellite overlay readback (`publicationLayerMs`, n=25) | — | 1,764.5 / 2,297.9 / 3,433.8 | — | 2,058.2 / 2,423.7 / 3,179.0 |
| Causal satellite association (`causalAssociationMs`, n=22) | — | 1,671.9 / 2,091.5 / 3,421.6 | — | 1,965.6 / 2,363.3 / 3,165.3 |
| Causal association worker (`causal_satellite.latency`, n=22/23†) | — | 67.2 / 224.2 / 2,003.3 | — | 55.0 / 87.9 / 2,005.3 |

*†`causal_satellite.latency` max (`2,003.2–2,021.0 ms` across all four After satellite runs) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Each satellite arm ran `24` full-population surveys in total (`2` warm-up exposures at ordinals `1–2` plus `22` scored exposures; the trailing sentinel at ordinal `28` and the `3` unavailable-snapshot/time-disabled degraded exposures at ordinals `10–12` do not run surveys). The `22` scored surveys comprise all `19` healthy scored exposures plus the `3` degraded exposures that retain an active snapshot and enabled time inputs (ordinals `14` `DegradedPoorClock`, `15` `DegradedPoorGeometry`, and `16` `DegradedCausalCancellation`). Every survey requested and visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`median = 866.4 ms` W1 Run 1 / `810.1 ms` W1 Run 2 / `704.1 ms` W2 Run 1 / `701.7 ms` W2 Run 2). Across all four W2 satellite runs (`96` surveys total), `0` incomplete survey batches were recorded (`19/25` complete with survey on both After W2 runs); on W1 satellite, sporadic 128-object survey batches hit `OrbitalPredictionReason.IncompleteInterval` (`1` out of `131` batches) in both Before (`3` / `1` scored surveys) and After (`4` / `0` scored surveys).

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.04 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), every capture reopened and validated its capture-bound overlay artifact (`37.1–47.9 KiB` on rendered exposures across all four After satellite runs; `342 B` canonical empty overlay bound to status hash on unavailable exposures), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody (Run 1 values shown):

| Ordinal | Scene | W1 satellite outcome (After, Run 1) | W2 satellite outcome (After, Run 1) | Installed terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`885 KiB`), `Compared`, overlay `40.9 KiB` | `34` cand × `52` trk = `1,768` alts (`985 KiB`), `Compared`, overlay `41.0 KiB` | 1,995.2 / 2,304.5 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`991 KiB`), `Compared`, overlay `40.9 KiB` | `37` cand × `52` trk = `1,924` alts (`1,065 KiB`), `Compared`, overlay `41.0 KiB` | 1,996.7 / 2,433.5 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | 1,525.6 / 1,819.6 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | 1,616.9 / 1,966.6 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | 1,668.3 / 1,904.5 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified`, overlay `39.7 KiB` | `Complete/None`, `ClockUnqualified`, overlay `40.2 KiB` | 1,765.1 / 2,074.1 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry`, overlay `39.8 KiB` | `Complete/None`, `UnqualifiedAstrometry`, overlay `40.2 KiB` | 1,988.2 / 2,058.7 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `1,999.5 ms`), overlay `39.7 KiB` | `Complete/None`, `Deadline` (cancelled read `1,999.9 ms`), overlay `39.7 KiB` | 3,433.9 / 3,179.1 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`688 KiB`), `Compared`, overlay `39.3 KiB` | `27` cand × `51` trk = `1,377` alts (`775 KiB`), `Compared`, overlay `39.7 KiB` | 1,854.0 / 2,135.5 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,033 KiB`), `Compared`, overlay `39.3 KiB` | `32` cand × `51` trk = `1,632` alts (`911 KiB`), `Compared`, overlay `39.7 KiB` | 2,229.5 / 2,144.2 |

Post-drain retained reassessment on exposure `6` (`Crowded48`) also succeeded on all four After satellite runs without mutating the original causal assessment or deadline record (`W1` Run 1: `7FA4549A234E839EFC24C0CD88261511FDED5CD4D67F6F6FCF45F56AA44EA1F8`; `W1` Run 2: `3CAFF124FE114E3C18654D33ADD8425FB13FDB1EAEAABA28C7A1D510781E4567`; `W2` Run 1: `970F8C9FA295690FE0BFCC6D5FCE131B291DB758034B1248C963283B3337CF95`; `W2` Run 2: `ACEA73830DF34C8E9CD29F4CFAD16153A86B05DF20F44C4AACEBBC7FFFB39359`).

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 757.2 → 1,059.7 | 2,115.1 → 3,075.5 | — | 1 / 2 / 1 / 0 | 1,394.9 → 2,288.0 | 1,233 / 139.4 |
| W1 satellite | Before (Run 1) → After (Run 1) | 1,280.0 → 980.7 | 3,141.3 → 1,493.1 | 3,192.4 → 1,527.6 | 1 / 2 / 1 / 1 | 2,649.5 → 2,765.3 | 1,772 / 162.8 |
| W1 satellite | Before (Run 2) → After (Run 2) | 1,186.4 → 909.1 | 890.2 → 978.7 | 925.8 → 1,021.9 | 1 / 2 / 1 / 1 | 2,922.3 → 2,302.3 | 1,772 / 162.9 |
| W2 baseline | Before → After | 1,601.5 → 1,317.3 | 2,505.8 → 2,951.5 | — | 1 / 2 / 1 / 0 | 2,162.5 → 2,217.3 | 1,236 / 361.9 |
| W2 satellite | Before (Run 1) → After (Run 1) | 1,668.2 → 1,436.6 | 2,433.3 → 2,789.1 | 2,484.5 → 2,845.4 | 1 / 2 / 1 / 1 | 3,110.3 → 2,618.9 | 1,793 / 385.5 |
| W2 satellite | Before (Run 2) → After (Run 2) | 1,421.5 → 1,348.9 | 2,418.9 → 2,796.3 | 2,471.8 → 2,851.7 | 1 / 2 / 1 / 1 | 3,247.3 → 3,155.2 | 1,793 / 385.5 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (`20.2–67.2 ms` in W2 satellite Run 1; `29.2–43.4 ms` in Run 2) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`51.7–136.9 ms` in W2 satellite Run 1, `45.5–138.2 ms` in Run 2; `29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

The `SHA256SUMS` digests below are recorded directly from the sealed local qualification output directories (ephemeral per repository policy and not committed to git); all six Before runs and all six After runs passed `sha256sum -c SHA256SUMS`:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `88BFA3DF65CC3A9F1E9EACBE8BCD122AE3846AAD9CF08926D795D4FAC19336E8` | `9175174D44642BE7CFE424B0F9EB54EF706DB7D4C4A5AFA74DC011858A817FB9` |
| W1 baseline | After | `7DBC0FE75C3D74D11C70D2D4A8145429F019A99F4481597B9E6614800322B59B` | `F2B0F65C2754FF0724EC4D35721826557AC79EF5335DA1C0EDB86B82C0F5BE41` |
| W1 satellite | Before (Run 1) | `4195321BC7D42E58A7693302978B0A24C4651DF7666338B1D099507206C371E2` | `72A9D196B6FF36BE4C8FA5E3266662B45992B290F2B7854ABD62DCEAF3959D7B` |
| W1 satellite | Before (Run 2) | `4195321BC7D42E58A7693302978B0A24C4651DF7666338B1D099507206C371E2` | `D99BA6DB2433E08B884310DFD6CD2F781843D1CDBB986CBDFD5C494F94B99660` |
| W1 satellite | After (Run 1) | `F7EADEBA967993BDED5A2D509CEF4B6AC2D478655FBFF634229D70BB734FDDCA` | `47488AED4FE47B4E7FA4BDFB86A1C9B451B2EF8DFC6E229AA26CC7C5010FA109` |
| W1 satellite | After (Run 2) | `F7EADEBA967993BDED5A2D509CEF4B6AC2D478655FBFF634229D70BB734FDDCA` | `73E1BDC11497DFCDC0AE059096B276876107705E80F359A7E6A219BF332BBC65` |
| W2 baseline | Before | `1B79B03B00C0BDDF0E9CDD64BD45DEA28867759FF3E581D6E076B61555229837` | `4C363827A02650612E888536402D4B3919D275BAC8B4EFF2439FE500BB33E36C` |
| W2 baseline | After | `3E5F81AEB7650C49DF6B68B1AFCB77602750A828E191E3AE3DE53774FE7641BC` | `2920C17B58802D6D4028F0054CB74FC29A09D2BEB0A713A330E5D46C55655821` |
| W2 satellite | Before (Run 1) | `E17749543D425D8AFDC6A366ED95D2575C9616D64EC039ADF0057E0CEF5B142F` | `9EE30297F01B69DA3C50B35B6F3EA01737040D6176B5476C75F44FA123C0F0A6` |
| W2 satellite | Before (Run 2) | `E17749543D425D8AFDC6A366ED95D2575C9616D64EC039ADF0057E0CEF5B142F` | `71025F4D80C77F2551F9478CA8313BCA09E2BE0E7C8B4FB53797506D4B14FD4D` |
| W2 satellite | After (Run 1) | `41746C20AB41EDEFAFC5ACB8A9F674380721534BE1C8107039A9C757E46B951C` | `D9957568BF66B68003D81103C2BB7A58F1CD0940E20A0E555CD5AE51DF668E24` |
| W2 satellite | After (Run 2) | `41746C20AB41EDEFAFC5ACB8A9F674380721534BE1C8107039A9C757E46B951C` | `8503490A78D856FED8DEEC127AB74A5A0BBD967752CC678F5031B614F7CB675D` |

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

1. **Live full-population selection contract and sporadic survey/clipping edge cases:** While all `96` W2 satellite surveys across Before and After completed with `0` incomplete batches (`19/25` complete with survey on both After W2 runs), sporadic 128-object batched-survey `OrbitalPredictionReason.IncompleteInterval` outcomes (`1` out of `131` batches, unmodified `OrbitalExposureSampler`) were observed on W1 satellite in both Before (`3` / `1` scored surveys) and After (`4` / `0` scored surveys), and W1 After Run 2 observed `2` `Clipping` exposures (ordinals `13` at `1,752.6 ms` and `26` at `1,764.1 ms`) recording `assessmentReason = ClippedTrack` (`outcome = incomplete`, unmodified horizon-clipping outcome). In addition, the live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
2. **Synchronous-write and memory headroom across target hosts:** While the 16-CPU ext4 host recorded `0/25` W2 baseline misses and `0/19` healthy latency-deadline misses across all four After W1/W2 satellite runs (`19/25` complete installed and with survey on both After W2 runs), earlier 12-CPU measurements observed sporadic ~15 s ext4/`MINIO_FS_OSYNC=on` writeback stalls, and 16-heap Server GC reached `1.481–1.502 GiB` `VmHWM` on `W2 satellite`. Storage flush-pacing and memory budgets require target-hardware qualification.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
