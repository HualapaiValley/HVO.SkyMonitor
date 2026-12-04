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
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `8B7EC0031A7B327692B234BCFC5B2BD65BA4EB2A604E784061D5CA2F720AF537`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `DA991B55DF8E9ECD5D6E531B183DF9D7CC6DA9BAF273E000F6ADCDCD1EC5C20A`
- **Candidate (After):** `agent/1395-combined-installed-full-pop-qual` (`src/` tree `1348e6a33a377865921c170884684399c8192c9d`, `tests/` tree `6ff6ac016b84ce65eacc0e397d30efe31aee7b50`, built on top of `092cb95e73bc7c44db98caf8d8db5afef13e684f` with atomic single-transaction `ReserveBatchAsync`, unconditional whole-batch count and held-byte ceiling enforcement including already-reserved pre-existing batches on restart across both satellite-admission-enabled `ReserveBatchValidatedAsync` and satellite-admission-disabled `SqliteTransientRuntimeStore.ReconcileAsync`, head-of-line non-clearing capacity deadlock settling when zero drainable reservations exist outside the batch, legacy partial-batch restart recovery that preserves existing durable reservations and clears stale satellite-admission markers, non-spinning unreadable-snapshot replay handling, single pre-serialized extraction payload persistence, and pinned 16,754-object survey scoring) and reused identically across all 6 After runs:
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `CD4853B9FE8259C5947254419438CCDFCFA843FE6535619CD7175336FCE7A42F`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `2272AC5C6B2DE503CA9F3D0FD35AF770ED111904E0DEE8F35195D9DAF7D452A7`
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

1. `SqliteTransientCandidateJournal.ReserveAsync` was invoked once per candidate in the batch, and each call ran `VerifySourcePairAsync` -> `SiloArtifactStorage.VerifyLiveRawPairAsync`, re-downloading and re-SHA-256-hashing all three immutable raw frames plus sidecars from stock Silo `K` separate times per frame (for a 37-candidate W2 frame, `37 × 3 × 12.88 MiB ≈ 1.43 GiB` of redundant Silo reads and hashing) and executing `K` separate SQLite `FULL`-sync commits.
2. `SqliteTransientRuntimeStore.PersistCausalExtractionAsync` re-serialized and re-hashed the multi-candidate `extraction` JSON `K` times per frame.

**Bounded atomic fix:**

- Added internal `SqliteTransientCandidateJournal.ReserveBatchAsync(reservations, cancellationToken)` so a single causal batch reads one `DEFERRED` snapshot, physically verifies each unique immutable raw source pair once within that single attempt (never caching verification across calls or retries), validates all snapshot invariants, quarantine/conflict state, intra-batch and stored event-agent ownership, and cumulative projected lane capacity for the entire batch **before** executing the first SQLite write, and commits all `K` new candidate reservations atomically inside one `BEGIN IMMEDIATE` SQLite transaction. Existing reservations resolved on an unreadable durable source row are preserved directly without spin-retrying while holding the raw-ingress lifecycle lock, whereas any new candidate referencing an unreadable durable source row is immediately quarantined and rejected. Standalone `ReserveAsync` behavior is unchanged, and any subsequent or mixed batch call physically re-verifies every source required by a new reservation before committing.
- Enforced batch count and distinct held-source byte limits unconditionally (including when `candidateCount <= distinctSourceCount`, when all context sources are already held, and when `newCandidateCount == 0` for a fully reserved pre-existing batch replayed after restart under tightened ceilings) across `ExceedsConfiguredBatchLimit`, `EnsureBatchCapacityAsync`, `EnsureExistingBatchWithinConfiguredLimitsAsync` (covering every all-existing exit path in `ReserveBatchCoreAsync` and `ReserveBatchValidatedAsync`), and `SqliteTransientRuntimeStore.ReconcileAsync` (checking batch count and distinct source bytes BEFORE writing `causal_succeeded = 1` on satellite-admission-disabled restart reconciliation). Distinguished drainable temporary backpressure (`capacity-backpressure`, where active drainable candidate reservations outside the current batch or quarantined work exist) from non-clearing capacity deadlocks (`ExceedsConfiguredLimit || CannotClearWhileWaiting`, including head-of-line queued frames or hard pressure latched solely by held context with zero drainable candidate reservations, and legacy partial batches whose `existing + missing` count exceeds the lane limit). Both `TransientWorkerService.ProcessFrameAsync` and `SqliteTransientRuntimeStore.ReconcileAsync` settle non-clearing capacity overflows to `transient-runtime.batch-capacity-exceeded` (`causal_succeeded = 0`), deleting only unreserved `transient_worker_candidates` slots while preserving and completing drainability metadata (`causal_extraction_json`, `candidate_payload`) for any pre-existing durable reservations and clearing `causal-satellite-admission-pending` so preserved reservations drain cleanly on timeout and subsequent exposures proceed without stalling.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs` and `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientWorkerRuntimeTests.cs` verifying single-read Silo byte accounting across a 16-candidate atomic batch, existing-reservation replay with zero extra reads, atomic rollback and physical re-verification on `BeforeReservationCommit` failure, pre-cancelled token rejection, unreadable durable source row handling on both deferred and immediate paths, SQLite `BEFORE INSERT`/`UPDATE`/`DELETE` write-sentinel trigger enforcement (with positive controls) proving zero write statements are attempted on count-capacity, byte-capacity (including single-candidate byte overflow with all 3 sources already held and already-reserved pre-existing batches reopened under tightened byte or count ceilings), temporary-backpressure, or event-agent conflict rejections, worker-level count/byte overflow advancement, boundary count deadlock avoidance with queued later frames, exact `614,400`-byte ceiling held-context hard-pressure advancement, legacy `7/9` partial-batch restart recovery with `causal-satellite-admission-pending` without losing durable evidence, fully reserved pre-existing batch restart recovery under tightened byte (`614,400 > 500,000`) and count (`2 > 1`) ceilings in both satellite-admission-enabled and satellite-admission-disabled modes, and all four physical-integrity regressions (published payload deleted/corrupted and staged sidecar deleted/corrupted — rejecting both new and mixed `[existing, new]` batches).

## Twelve-run Before vs. After paired measurements

All six paired Before runs (`95edbac` + 8-file harness overlay, including two independent `W1 satellite` runs and two independent `W2 satellite` runs for direct Before-to-Before noise measurement on both workloads) and all six After runs (all four arms plus second independent runs on both `W1 satellite` and `W2 satellite` for direct After-to-After noise measurement) passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, `28/28` capture-bound overlay readback verifications on all eight satellite runs, and `sha256sum -c SHA256SUMS` passing on every emitted local directory.

> **Note on `n < 30` order statistics:** Because each arm has `n = 25` scored exposures (`n = 20–23` for scored surveys and candidate worker events), **no `performance-validation.md` p95 gate is claimed**. The primary latency gates below are **median (`p50`)** and **observed maximum (`max`)**; the middle value (`obs. ⌈0.95n⌉/n`) is reported strictly as an observational nearest-rank order statistic (`24/25` for terminal latency, `22/23` or `21/22` for `causal/candidate`).

### Installed-only causal scores (all 12 paired runs)

| Arm | Revision | Complete | Healthy misses | Total misses | Installed terminal median / obs. 24/25* / max (ms) | Crowded installed max (ms) | `causal/candidate` obs. ⌈0.95n⌉/n* / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | GC (0/1/2) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 984.9 / 3,210.2 / 3,443.9 | 3,443.9 | 2,930.7 / 3,138.9 (n=22) | 948.8 | 102.24 | 23.81 | 1,290/185/182 | 0.908 | 3,983 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 987.3 / 1,441.3 / 1,519.8 | 1,519.8 | 1,144.6 / 1,248.6 (n=22) | 877.7 | 95.86 | 19.39 | 1,004/189/187 | 0.952 | 3,092 |
| W1 satellite | Before (Run 1) | 19/25 | 1/19 | 7/25 | 2,330.3 / 4,750.9 / 5,254.9 | 5,254.9 | 4,195.9 / 4,431.9 (n=22) | 2,901.5 | 230.38 | 51.77 | 1,727/360/248 | 1.102 | 5,147 |
| W1 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 2,143.5 / 5,160.9 / 5,383.7 | 5,383.7 | 4,481.4 / 4,706.6 (n=22) | 2,284.4 | 241.48 | 59.53 | 1,574/348/257 | 1.055 | 5,133 |
| W1 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 2,058.4 / 2,677.4 / 3,663.9 | 2,677.4 | 1,482.2 / 1,951.7 (n=22) | 2,734.5 | 213.23 | 55.08 | 1,441/325/253 | 1.062 | 4,217 |
| W1 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 2,209.6 / 3,283.3 / 3,562.7 | 2,691.1 | 1,824.7 / 1,851.4 (n=22) | 1,901.7 | 228.91 | 54.81 | 1,843/308/212 | 1.035 | 4,142 |
| W2 baseline | Before | 25/25 | 4/25 | 4/25 | 1,523.3 / 7,163.6 / 9,156.3 | 9,156.3 | 6,747.2 / 7,228.5 (n=23) | 1,511.7 | 233.00 | 53.66 | 1,175/406/375 | 1.449 | 4,019 |
| W2 baseline | After | 25/25 | 0/25 | 0/25 | 1,592.6 / 2,055.2 / 2,113.7 | 2,113.7 | 1,590.2 / 1,629.2 (n=23) | 1,595.6 | 202.88 | 43.63 | 1,037/322/301 | 1.259 | 3,062 |
| W2 satellite | Before (Run 1) | 19/25 | 4/19 | 10/25 | 2,305.0 / 6,991.3 / 8,290.2 | 8,290.2 | 6,125.2 / 6,505.7 (n=23) | 2,495.5 | 293.12 | 68.73 | 2,024/509/444 | 1.547 | 5,252 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 2,062.9 / 6,686.0 / 7,968.8 | 7,968.8 | 6,061.8 / 6,403.7 (n=23) | 1,930.5 | 257.44 | 86.71 | 1,963/483/420 | 1.483 | 5,163 |
| W2 satellite | After (Run 1)† | 17/25 | 2/19† | 8/25† | 2,304.0 / 2,738.7 / 3,408.8 | 2,706.0 | 1,400.5 / 1,445.0 (n=23) | 2,103.7 | 267.81 | 76.70 | 1,677/478/417 | 1.506 | 4,168 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 2,137.6 / 2,911.7 / 3,338.6 | 2,911.7 | 1,372.1 / 1,438.9 (n=23) | 2,389.2 | 236.64 | 75.82 | 1,524/435/370 | 1.480 | 4,153 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate.*
*†In `W2 satellite` After Run 1, all `19/19` healthy exposures completed well inside the `5,000 ms` deadline (`max = 2,706.0 ms` healthy, `3,408.8 ms` overall including the 2 s cancellation test), recording `0/19` latency-deadline misses; `2` healthy `Clipping` exposures (ordinals `13` at `2,377.7 ms` and `26` at `2,228.5 ms`) returned `assessmentReason = ClippedTrack` from wall-clock orbital geometry alignment on the clipping boundary, which counts as incomplete under `IsCausalMiss` (`17/25` complete, `8/25` total misses). `W2 satellite` After Run 2 recorded `19/25` complete, `0/19` healthy misses, and `6/25` total misses (only the 6 deliberately degraded exposures).*

### Strict combined-with-survey scores (satellite arms)

Baseline arms do not run orbital surveys and are not scored here. For satellite arms, `Complete (with survey)` requires installed-only completion **and** a complete 16,754-object survey (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`).

| Arm | Revision | Complete (with survey) | Healthy misses (with survey) | Total misses (with survey) | Incomplete scored surveys (max batches) | Combined-with-survey median / obs. ⌈0.95n⌉/n* / max (ms) | Crowded combined max (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 satellite | Before (Run 1) | 17/25 | 3/19 | 9/25 | 2 (max 2) | 2,393.4 / 4,750.9 / 5,254.9 (n=20) | 5,254.9 |
| W1 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,146.4 / 5,160.9 / 5,383.7 (n=22) | 5,383.7 |
| W1 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,069.9 / 2,677.4 / 3,663.9 (n=22) | 2,677.4 |
| W1 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,219.3 / 3,283.3 / 3,562.7 (n=22) | 2,691.1 |
| W2 satellite | Before (Run 1) | 19/25 | 4/19 | 10/25 | 0 (max 0) | 2,433.6 / 6,991.3 / 8,290.2 (n=22) | 8,290.2 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,134.9 / 6,686.0 / 7,968.8 (n=22) | 7,968.8 |
| W2 satellite | After (Run 1)† | 17/25 | 2/19† | 8/25† | 0 (max 0) | 2,317.2 / 2,738.7 / 3,408.8 (n=22) | 2,706.0 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,140.2 / 2,911.7 / 3,338.6 (n=22) | 2,911.7 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate.*

### Key Before vs. After takeaways, paired W1 and W2 noise-band dispositions, and allocation/GC accounting

- **W1 satellite combined arm (2 Before runs vs. 2 After runs — paired W1 empirical noise controls):**
  - **Measured run-to-run noise bands:** Across the two Before runs, median installed latency spanned `2,143.5–2,330.3 ms` (spread `186.8 ms` / `8.7%`, mean `2,236.9 ms`), drain spanned `2,284.4–2,901.5 ms` (spread `617.1 ms` / `27.0%`, mean `2,592.9 ms`), process CPU (`resources.cpuMs`) spanned `230.38–241.48 s` (spread `11.10 s` / `4.8%`, mean `235.93 s`), and managed allocations spanned `51.77–59.53 GiB` (spread `7.76 GiB` / `15.0%`, mean `55.65 GiB`). Across the two After runs, median installed latency spanned `2,058.4–2,209.6 ms` (spread `151.2 ms` / `7.3%`, mean `2,134.0 ms`), drain spanned `1,901.7–2,734.5 ms` (spread `832.8 ms` / `43.8%`, mean `2,318.1 ms`), process CPU spanned `213.23–228.91 s` (spread `15.68 s` / `7.4%`, mean `221.07 s`), and managed allocations spanned `54.81–55.08 GiB` (spread `0.27 GiB` / `0.5%`, mean `54.95 GiB`).
  - **Before vs. After comparison and empirical CPU/cadence disposition (`docs/planning/performance-validation.md`):** Healthy installed misses dropped from `1/19` / `3/19` in Before Runs 1 / 2 to **`0/19` in both After runs**, and strict combined-with-survey healthy misses dropped from `3/19` / `3/19` (Before Run 1 also had `2` incomplete surveys: ordinal `3` `Zenith` with `1` incomplete batch and ordinal `22` `Empty` with `2` incomplete batches) to **`0/19` in both After runs** (`0` incomplete survey batches across all `48` surveys in After Runs 1 and 2); total misses dropped from `7/25` / `9/25` (installed) and `9/25` / `9/25` (with survey) to `6/25` (only the 6 deliberately degraded exposures). **Process CPU (`resources.cpuMs`) decreased in both After runs relative to both Before runs** (`213.23` / `228.91 s` vs. `230.38` / `241.48 s`, `-7.4%` Run 1 / `-5.2%` Run 2, mean `-6.3%`, with even the higher After run below the lower Before run), while the paired W1 repeat runs directly measure a `4.8%–7.4%` (`11.10–15.68 s`) run-to-run host CPU noise band. Observed installed terminal max dropped by `-30.3%` / `-33.8%` (`5,254.9` / `5,383.7 -> 3,663.9` / `3,562.7 ms`), crowded-sky installed max dropped by `-49.0%` / `-50.0%` (`5,254.9` / `5,383.7 -> 2,677.4` / `2,691.1 ms`), `hvo.transient.worker.duration/causal/candidate` observed max dropped by `-56.0%` / `-60.7%` (`4,431.9` / `4,706.6 -> 1,951.7` / `1,851.4 ms`), exact Silo GETs dropped by `930` / `991` (`5,147` / `5,133 -> 4,217` / `4,142`, `-18.1%` / `-19.3%`), median installed latency improved (`-102.9 ms` / `-4.6%` on mean, overlapping the measured `186.8 ms` W1 noise band), drain improved (`-10.6%` on mean, overlapping the `617.1 ms` W1 noise band), managed allocations stayed inside the measured Before-to-Before noise band (`54.81–55.08 GiB` vs. `51.77–59.53 GiB`, mean `-1.3%`), and peak `VmHWM` dropped in Run 1 (`1.102 -> 1.062 GiB`) and Run 2 (`1.055 -> 1.035 GiB`). Disposition: **no material regression (verified improvement across misses, crowded max, CPU, and Silo GETs)**.
- **W2 satellite combined arm (2 Before runs vs. 2 After runs — paired W2 empirical noise controls):**
  - **Measured run-to-run noise bands:** Across the two Before runs, median installed latency spanned `2,062.9–2,305.0 ms` (spread `242.1 ms` / `11.7%`, mean `2,183.9 ms`), drain spanned `1,930.5–2,495.5 ms` (spread `565.0 ms` / `29.3%`, mean `2,213.0 ms`), process CPU spanned `257.44–293.12 s` (spread `35.68 s` / `13.9%`, mean `275.28 s`), and managed allocations spanned `68.73–86.71 GiB` (spread `17.98 GiB` / `26.2%`, mean `77.72 GiB`). Across the two After runs, median installed latency spanned `2,137.6–2,304.0 ms` (spread `166.4 ms` / `7.8%`, mean `2,220.8 ms`), drain spanned `2,103.7–2,389.2 ms` (spread `285.5 ms` / `13.6%`, mean `2,246.4 ms`), process CPU spanned `236.64–267.81 s` (spread `31.17 s` / `13.2%`, mean `252.22 s`), and managed allocations spanned `75.82–76.70 GiB` (spread `0.88 GiB` / `1.2%`, mean `76.26 GiB`).
  - **Before vs. After comparison and disposition (`docs/planning/performance-validation.md`):** Latency-deadline misses on healthy exposures dropped from `4/19` / `3/19` in Before Runs 1 / 2 to **`0/19` in both After runs** (with `0` incomplete survey batches across all `96` W2 satellite surveys in all four runs). After Run 2 recorded `19/25` complete (`0/19` healthy misses, `6/25` total misses — only the 6 deliberately degraded exposures); After Run 1 recorded `17/25` complete (`2/19` healthy misses, `8/25` total misses) solely because two `Clipping` exposures (ordinals `13` and `26`, finishing in `2,377.7 ms` and `2,228.5 ms`) hit the `ClippedTrack` boundary condition rather than a latency miss. Observed installed terminal max dropped by `-58.9%` / `-58.1%` (`8,290.2` / `7,968.8 -> 3,408.8` / `3,338.6 ms`), crowded-sky installed max dropped by `-67.4%` / `-63.5%` (`8,290.2` / `7,968.8 -> 2,706.0` / `2,911.7 ms`), `hvo.transient.worker.duration/causal/candidate` observed max dropped by `-77.8%` / `-77.5%` (`6,505.7` / `6,403.7 -> 1,445.0` / `1,438.9 ms`), exact Silo GETs dropped by `1,084` / `1,010` (`5,252` / `5,163 -> 4,168` / `4,153`, `-20.6%` / `-19.6%`), process CPU dropped by `-8.6%` / `-8.1%` (`293.12` / `257.44 -> 267.81` / `236.64 s`, mean `-8.4%`), and peak `VmHWM` dropped in both runs (`1.547` / `1.483 -> 1.506` / `1.480 GiB`). Both After runs lie strictly inside the measured Before-to-Before noise bands for median installed latency (`2,137.6–2,304.0 ms` inside `2,062.9–2,305.0 ms`; mean delta `+36.9 ms` / `+1.7%`, well within the `250 ms` tolerance), drain (`2,103.7–2,389.2 ms` inside `1,930.5–2,495.5 ms`), and managed allocations (`75.82–76.70 GiB` inside `68.73–86.71 GiB`, mean `-1.9%`). Disposition: **no material regression**.
- **W1 baseline arm:** Observed terminal and crowded-sky max dropped by `-55.9%` (`3,443.9 -> 1,519.8 ms`), `causal/candidate` max dropped by `-60.2%` (`3,138.9 -> 1,248.6 ms`), exact Silo GETs dropped by `891` (`3,983 -> 3,092`, `-22.4%`), CPU dropped by `6.38 s` (`102.24 -> 95.86 s`, `-6.2%`), drain dropped (`948.8 -> 877.7 ms`, `-7.5%`), managed allocations dropped by `4.42 GiB` (`23.81 -> 19.39 GiB`, `-18.6%`), median installed latency was unchanged (`984.9 -> 987.3 ms`, `+2.4 ms`), and `0/25` misses were recorded.
- **W2 baseline arm:** Healthy/total misses dropped from `4/25` to **`0/25`**, observed terminal and crowded-sky max dropped by `-76.9%` (`9,156.3 -> 2,113.7 ms`), `causal/candidate` observed max dropped by `-77.5%` (`7,228.5 -> 1,629.2 ms`), exact Silo GETs dropped by `957` (`4,019 -> 3,062`, `-23.8%`), CPU dropped by `30.12 s` (`233.00 -> 202.88 s`, `-12.9%`), managed allocations dropped by `10.03 GiB` (`53.66 -> 43.63 GiB`, `-18.7%`), peak `VmHWM` dropped (`1.449 -> 1.259 GiB`), and median (`1,523.3 -> 1,592.6 ms`, `+69.3 ms`) and drain (`1,511.7 -> 1,595.6 ms`, `+83.9 ms`) stayed well inside both the measured W2 noise bands (`242.1 ms` median / `565.0 ms` drain) and the `250 ms` cadence tolerance.
- **Process-wide managed allocation and GC accounting (exact Before -> After per arm):**
  - `W1 baseline`: managed allocations decreased `23.81 -> 19.39 GiB` (`-18.6%`); Gen0 collections decreased (`1,290 -> 1,004`), while Gen1 (`185 -> 189`) and Gen2 (`182 -> 187`) increased slightly (`+4` / `+5`).
  - `W1 satellite`: managed allocations stayed inside the measured Before-to-Before noise band (`51.77` Run 1 / `59.53` Run 2 -> `55.08` After Run 1 / `54.81 GiB` After Run 2, mean `-1.3%`); Gen1 collections decreased in both After runs (`360` / `348 -> 325` / `308`), Gen0 decreased in Run 1 (`1,727 -> 1,441`) and increased in Run 2 (`1,574 -> 1,843`), and Gen2 increased slightly in Run 1 (`248 -> 253`) and decreased in Run 2 (`257 -> 212`).
  - `W2 baseline`: managed allocations decreased `53.66 -> 43.63 GiB` (`-18.7%`), and GC collections decreased across all three generations (`1,175/406/375 -> 1,037/322/301`).
  - `W2 satellite`: managed allocations stayed inside the measured Before-to-Before noise band (`68.73` Run 1 / `86.71` Run 2 -> `76.70` After Run 1 / `75.82 GiB` After Run 2, mean `-1.9%`), and GC collections decreased across **all three generations in both After runs** (`1,677/478/417` and `1,524/435/370` vs. Before `2,024/509/444` and `1,963/483/420`). Per-subsystem allocation attribution was not instrumented separately.
- **OS `VmHWM` note on 16-CPU Server GC:** On this 16-logical-CPU host with `DOTNET_gcServer=1`, `W2 satellite` peak `VmHWM` was `1.547` / `1.483 GiB` (Before Run 1 / Run 2) and `1.506` / `1.480 GiB` (After Run 1 / Run 2); memory headroom on constrained target hardware remains gated on actual Raspberry Pi 5 ARM64 measurements (`#1171`).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `median / obs. ⌈0.95n⌉/n* / max (ms)` from Run 1 (`W1 satellite` Run 2 tracked closely across stages, e.g., `durableSiloRawMs` `608.3 / 686.2 / 911.0`, `fullSurveyDurationMs` `1,094.0 / 1,334.3 / 2,515.9`, `publicationLayerMs` `2,209.6 / 3,282.3 / 3,562.6`; `W2 satellite` Run 2 similarly tracked `durableSiloRawMs` `681.9 / 689.3 / 692.7`, `fullSurveyDurationMs` `746.7 / 879.5 / 905.6`, `publicationLayerMs` `2,135.5 / 2,898.5 / 3,338.5`). `publicationLayerMs` measures elapsed time through capture-bound overlay artifact readback and strict canonical validation. All stage sample counts are `n <= 25` (`< 30`), so middle values are observational nearest-rank order statistics rather than `performance-validation.md` p95 gates.

| Stage | W1 baseline (After) | W1 satellite (After, Run 1) | W2 baseline (After) | W2 satellite (After, Run 1) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`, n=25) | 16.1 / 26.7 / 28.7 | 27.2 / 67.2 / 67.2 | 28.3 / 39.6 / 47.9 | 32.2 / 61.9 / 68.2 |
| Durable Silo raw visibility (`durableSiloRawMs`, n=25) | 380.9 / 456.3 / 462.4 | 535.6 / 687.0 / 759.4 | 683.5 / 760.6 / 760.9 | 683.7 / 759.9 / 761.6 |
| Retained projected scene (`projectedSceneMs`, n=25) | 904.1 / 982.1 / 985.1 | 1,236.1 / 1,448.4 / 1,449.9 | 1,590.6 / 1,964.7 / 2,113.7 | 1,592.2 / 1,897.7 / 1,962.6 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`, n=25) | 987.3 / 1,441.3 / 1,519.8 | 1,446.3 / 1,847.3 / 2,315.6 | 1,362.5 / 2,048.8 / 2,055.2 | 1,304.5 / 1,828.5 / 1,831.7 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`, n=25) | — | 195.5 / 276.1 / 282.0 | — | 165.9 / 220.0 / 258.7 |
| Durable orbital prediction visibility (`orbitalPredictionMs`, n=25) | — | 1,820.4 / 1,983.2 / 2,054.3 | — | 1,976.9 / 2,420.8 / 2,500.8 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 1,100.9 / 1,197.2 / 1,250.4 | — | 851.4 / 946.2 / 1,057.9 |
| Capture-bound satellite overlay readback (`publicationLayerMs`, n=25) | — | 2,058.4 / 2,659.4 / 3,663.8 | — | 2,302.9 / 2,737.8 / 3,408.7 |
| Causal satellite association (`causalAssociationMs`, n=22) | — | 1,899.7 / 2,641.9 / 3,644.2 | — | 2,274.0 / 2,674.9 / 3,397.3 |
| Causal association worker (`causal_satellite.latency`, n=22/23†) | — | 75.8 / 116.1 / 2,005.5 | — | 67.7 / 130.7 / 2,003.7 |

*†`causal_satellite.latency` max (`2,003.7–2,020.0 ms` across all four After satellite runs) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Each satellite arm ran `24` full-population surveys in total (`2` warm-up exposures at ordinals `1–2` plus `22` scored exposures; the trailing sentinel at ordinal `28` and the `3` unavailable-snapshot/time-disabled degraded exposures at ordinals `10–12` do not run surveys). The `22` scored surveys comprise all `19` healthy scored exposures plus the `3` degraded exposures that retain an active snapshot and enabled time inputs (ordinals `14` `DegradedPoorClock`, `15` `DegradedPoorGeometry`, and `16` `DegradedCausalCancellation`). Every survey requested and visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`median = 1,100.9 ms` W1 Run 1 / `1,094.0 ms` W1 Run 2 / `851.4 ms` W2 Run 1 / `746.7 ms` W2 Run 2). Across all four After satellite runs (`96` surveys total), `0` incomplete survey batches were recorded (`19/25` complete with survey on W1 Run 1, W1 Run 2, and W2 Run 2; `17/25` on W2 Run 1 solely due to the two `ClippedTrack` exposures noted above).

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.04 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), every capture reopened and validated its capture-bound overlay artifact (`37.1–45.2 KiB` on rendered exposures across all four After satellite runs; `342 B` canonical empty overlay bound to status hash on unavailable exposures), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody (Run 1 values shown):

| Ordinal | Scene | W1 satellite outcome (After, Run 1) | W2 satellite outcome (After, Run 1) | Installed terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`885 KiB`), `Compared`, overlay `40.9 KiB` | `34` cand × `52` trk = `1,768` alts (`985 KiB`), `Compared`, overlay `41.0 KiB` | 1,804.5 / 2,551.6 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`991 KiB`), `Compared`, overlay `40.9 KiB` | `37` cand × `52` trk = `1,924` alts (`1,065 KiB`), `Compared`, overlay `41.0 KiB` | 1,709.0 / 2,706.0 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | 1,601.1 / 1,905.1 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | 1,599.2 / 1,902.8 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | 1,678.9 / 2,199.4 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified`, overlay `39.7 KiB` | `Complete/None`, `ClockUnqualified`, overlay `40.2 KiB` | 2,001.1 / 2,295.1 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry`, overlay `39.7 KiB` | `Complete/None`, `UnqualifiedAstrometry`, overlay `40.2 KiB` | 2,228.0 / 2,515.9 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `2,000.4 ms`), overlay `39.8 KiB` | `Complete/None`, `Deadline` (cancelled read `2,000.2 ms`), overlay `39.7 KiB` | 3,663.9 / 3,408.8 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`689 KiB`), `Compared`, overlay `39.2 KiB` | `27` cand × `51` trk = `1,377` alts (`778 KiB`), `Compared`, overlay `39.7 KiB` | 2,242.8 / 2,680.1 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,033 KiB`), `Compared`, overlay `39.3 KiB` | `32` cand × `51` trk = `1,632` alts (`909 KiB`), `Compared`, overlay `39.7 KiB` | 2,677.4 / 2,607.7 |

Post-drain retained reassessment on exposure `6` (`Crowded48`) also succeeded on all four After satellite runs without mutating the original causal assessment or deadline record (`W1` Run 1: `2CC4DA507E64E312E5EC9926DC564540131F27BF57B9CCF875BC149E2B31B67E`; `W1` Run 2: `E4A9A9171591A82E054A13047E7AAE064DF9C6EBC5AAA581E598DBE0FBC71199`; `W2` Run 1: `66C42D06A2E632D83059EF891A3825E4EF464717604BB25858F581702F19E924`; `W2` Run 2: `CA664B60917A9C6A96EADFAB2C767BB2ABA7C146C347B875B2636094A05A7871`).

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 742.9 → 705.1 | 1,955.6 → 2,098.1 | — | 1 / 2 / 1 / 0 | 1,280.0 → 1,224.1 | 1,237 / 139.4 |
| W1 satellite | Before (Run 1) → After (Run 1) | 986.5 → 755.0 | 1,809.2 → 2,036.2 | 1,856.0 → 2,070.1 | 1 / 2 / 1 / 1 | 2,659.8 → 2,315.9 | 1,794 / 162.9 |
| W1 satellite | Before (Run 2) → After (Run 2) | 1,262.5 → 1,228.0 | 2,533.2 → 3,389.2 | 2,585.5 → 3,440.0 | 1 / 2 / 1 / 1 | 3,049.1 → 3,415.1 | 1,773 / 162.8 |
| W2 baseline | Before → After | 1,699.7 → 1,425.8 | 3,146.5 → 2,578.2 | — | 1 / 2 / 1 / 0 | 2,429.4 → 2,855.4 | 1,232 / 361.9 |
| W2 satellite | Before (Run 1) → After (Run 1) | 1,582.6 → 1,479.1 | 2,992.1 → 3,661.4 | 3,048.7 → 3,721.2 | 1 / 2 / 1 / 1 | 3,603.1 → 3,117.5 | 1,776 / 385.4 |
| W2 satellite | Before (Run 2) → After (Run 2) | 1,550.6 → 1,454.3 | 2,574.5 → 2,730.2 | 2,630.6 → 2,788.9 | 1 / 2 / 1 / 1 | 2,925.3 → 3,332.4 | 1,789 / 385.4 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (`13.0–53.4 ms` in W2 satellite Run 1; `11.0–39.8 ms` in Run 2) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`55.0–205.1 ms` in W2 satellite Run 1, `58.4–144.7 ms` in Run 2; `29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

The `SHA256SUMS` digests below are recorded directly from the sealed local qualification output directories (ephemeral per repository policy and not committed to git); all six Before runs and all six After runs passed `sha256sum -c SHA256SUMS`:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `717052167205BB55AD45681392B26C41B4B0E957558E6FE6C604A0459AF26F0B` | `79388D53B4FE8A0CDC5C4487B5C789B8D8A1855263C9D5A7469A2F35194C0EB8` |
| W1 baseline | After | `C5661DC3C34D64FBE592E45AE93644470398862148AA82CFB4461D950CADDD8B` | `7C5AB78E01BDFD84ACCF2794F34AD3A70850E60C230B8FF5E05681ACBA9BA7EF` |
| W1 satellite | Before (Run 1) | `AA5C9FD2975196E29EA1167EBFED3CA70247677014B410A6DC3F6DAD95E76691` | `8679D3193A3BE6FF9269D281C79B77F2836EE4171A320E5380275B98BD7D6DB8` |
| W1 satellite | Before (Run 2) | `AA5C9FD2975196E29EA1167EBFED3CA70247677014B410A6DC3F6DAD95E76691` | `168090EF459B296B0017A730DAAB883E66AE2CF08E34B0C6EABC73EFFE8228E3` |
| W1 satellite | After (Run 1) | `21E94FBA71ED4234BCB9514E0C55102F72D95A812AD2D8F68E6F39F5AFC75167` | `673CA509A5CEC501841C71FEAA1F553F64970DA7949247A438924FABF6D377A3` |
| W1 satellite | After (Run 2) | `21E94FBA71ED4234BCB9514E0C55102F72D95A812AD2D8F68E6F39F5AFC75167` | `71E2671284A8AC9E3B19FCB2F502C5615AF88594C623656B1093B45AFD2A7ECB` |
| W2 baseline | Before | `1770A5AF3869A23C875FAFBC68C05EBD1204ADBB942C5B66CF39067D12187CD4` | `8A17D667E72BC1211392A5DCD649D2922B9E70465E1451DC73DC85D547EF6347` |
| W2 baseline | After | `15A72738860616E8D9DB4DEAC371E6A3117E4704119B8EE0AE1BBFCA57314AE1` | `8C89F86A035F74C989627E4DE4FA7AB9C606427459989BA8FC2560CFDCA81BBD` |
| W2 satellite | Before (Run 1) | `FEE514745033EC732A9D4D484E74AADE61B2DAB837B99EC53C8F3286F5A1D24E` | `EB5192AFF3986E235199A97EEC2CF4FB92A026D4FC49B5109A7F8A07C7D0ECE5` |
| W2 satellite | Before (Run 2) | `FEE514745033EC732A9D4D484E74AADE61B2DAB837B99EC53C8F3286F5A1D24E` | `E9DEB5379C2825C20D3BE7B3AC34F642B30E0BF78ED9377A81D131D52C7C03AC` |
| W2 satellite | After (Run 1) | `1D3FF491A418C280D834F0EC8CD1AD6698A44F758080DDE2F565260142ECEEFB` | `A5F631C68BF4881BB61FA5E4584F0823F6E4EE4777DA0B8B509D768301152EAF` |
| W2 satellite | After (Run 2) | `1D3FF491A418C280D834F0EC8CD1AD6698A44F758080DDE2F565260142ECEEFB` | `090F3FA111DDAD36E4F26701BB8D6EF4CE26242CA7BA1E8E460FC55F6329BBC0` |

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

1. **Live full-population selection contract and sporadic survey/clipping edge cases:** While all `96` After satellite surveys across W1 and W2 completed with `0` incomplete batches (`19/25` complete with survey on W1 Runs 1–2 and W2 Run 2), Before W1 Run 1 observed `2` surveys with `IncompleteInterval` batches and After W2 Run 1 observed `2` `Clipping` exposures hitting `ClippedTrack` at `2.23–2.38 s`. In addition, the live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
2. **Synchronous-write and memory headroom across target hosts:** While the 16-CPU ext4 host recorded `0/25` W2 baseline misses and `0/19` latency-deadline misses across all four After W1/W2 satellite runs, earlier 12-CPU measurements observed sporadic ~15 s ext4/`MINIO_FS_OSYNC=on` writeback stalls, and 16-heap Server GC reached `1.480–1.506 GiB` `VmHWM` on `W2 satellite`. Storage flush-pacing and memory budgets require target-hardware qualification.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
