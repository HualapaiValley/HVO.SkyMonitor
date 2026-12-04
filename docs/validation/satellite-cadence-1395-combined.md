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
  - `W1 baseline`, `W1 satellite`, `W2 baseline` build:
    - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `20D3424C9CD9712D9C17D34A98A7D2ADCD39BD73AE6A42F147BC843894EA466E`
    - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `0861A444CD90413D902D94492253D20EA6A64D53F17C77444639C34F989C0FB8`
  - `W2 satellite` Run 1 and Run 2 quiet-host build (same exact unmodified `src/` and overlaid `tests/` trees):
    - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `97A05E8C0AD92B85F167CDADDD373497B4739FFEDE07C2F78ABE12431627D2B5`
    - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `8A4B7EDBFB538ACA4043493A39D3931A210128BA84277B71187BF2C4CAE8587D`
- **Candidate (After):** `agent/1395-combined-installed-full-pop-qual` (`src/` tree `a17e20714bf460e5beb99c206690facb5c13bdd1`, `tests/` tree `368df678739162641cd63cf67c7bd1fb32320c71`, built on top of `21ae37bae92f15faa78e4e9c31b734aa9d2124d1` with atomic single-transaction `ReserveBatchAsync`, unconditional whole-batch count and held-byte ceiling enforcement, head-of-line non-clearing capacity deadlock settling when zero drainable reservations exist outside the batch, legacy partial-batch restart recovery that preserves existing durable reservations and clears stale satellite-admission markers, non-spinning unreadable-snapshot replay handling, single pre-serialized extraction payload persistence, and pinned 16,754-object survey scoring):
  - `HVO.SkyMonitor.CameraAgent.Common.dll` SHA-256: `DC8DEBC0EDFF0FD795B02BF913552BDFFBDB28E3EA10CAD63ED8E5D7EBCAB771`
  - `HVO.SkyMonitor.CameraAgent.IntegrationTests.dll` SHA-256: `E777C235045F9B3A30D0DC93822E2DD68B4097E18DED9B95F6ABCE8D4EFCBDA7`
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
  - **Predeclared regression tolerance and noise band:** Against the `5,000 ms` nominal cadence budget and strict `IsCausalMiss` deadline, a non-tail median/drain shift is treated as a material regression only if it exceeds both (a) the measured run-to-run noise band established by repeated quiet-host `W2 satellite` runs (2 Before runs + 2 After runs) and (b) `5%` of the cadence budget (`250 ms`), or causes an unexplained increase in causal misses, observed max, CPU, allocations, or Silo GETs.

## Production bottleneck identified and bounded fix

On unmodified `development/v1` (`95edbac`), crowded exposures under `#2358`'s 48-candidate profile produced 24–37 transient candidates per frame. In `TransientWorkerService.PersistCausalBatchAsync`:

1. `SqliteTransientCandidateJournal.ReserveAsync` was invoked once per candidate in the batch, and each call ran `VerifySourcePairAsync` -> `SiloArtifactStorage.VerifyLiveRawPairAsync`, re-downloading and re-SHA-256-hashing all three immutable raw frames plus sidecars from stock Silo `K` separate times per frame (for a 37-candidate W2 frame, `37 × 3 × 12.88 MiB ≈ 1.43 GiB` of redundant Silo reads and hashing) and executing `K` separate SQLite `FULL`-sync commits.
2. `SqliteTransientRuntimeStore.PersistCausalExtractionAsync` re-serialized and re-hashed the multi-candidate `extraction` JSON `K` times per frame.

**Bounded atomic fix:**

- Added internal `SqliteTransientCandidateJournal.ReserveBatchAsync(reservations, cancellationToken)` so a single causal batch reads one `DEFERRED` snapshot, physically verifies each unique immutable raw source pair once within that single attempt (never caching verification across calls or retries), validates all snapshot invariants, quarantine/conflict state, intra-batch and stored event-agent ownership, and cumulative projected lane capacity for the entire batch **before** executing the first SQLite write, and commits all `K` new candidate reservations atomically inside one `BEGIN IMMEDIATE` SQLite transaction. Existing reservations resolved on an unreadable durable source row are preserved directly without spin-retrying while holding the raw-ingress lifecycle lock, whereas any new candidate referencing an unreadable durable source row is immediately quarantined and rejected. Standalone `ReserveAsync` behavior is unchanged, and any subsequent or mixed batch call physically re-verifies every source required by a new reservation before committing.
- Enforced batch count and distinct held-source byte limits unconditionally (including when `candidateCount <= distinctSourceCount` or all context sources are already held) across both `ExceedsConfiguredBatchLimit` and `EnsureBatchCapacityAsync`, and distinguished drainable temporary backpressure (`capacity-backpressure`, where active drainable candidate reservations outside the current batch or quarantined work exist) from non-clearing capacity deadlocks (`ExceedsConfiguredLimit || CannotClearWhileWaiting`, including head-of-line queued frames or hard pressure latched solely by held context with zero drainable candidate reservations, and legacy partial batches whose `existing + missing` count exceeds the lane limit). In `TransientWorkerService.ProcessFrameAsync`, non-clearing capacity overflows settle cleanly to `transient-runtime.batch-capacity-exceeded` (`capacity-exceeded`, `causal_succeeded = 0`), deleting only unreserved `transient_worker_candidates` slots while preserving and completing drainability metadata (`causal_extraction_json`, `candidate_payload`) for any pre-existing durable reservations from a legacy partial batch and clearing `causal-satellite-admission-pending` so preserved reservations drain cleanly on timeout and subsequent exposures proceed without stalling.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs` and `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientWorkerRuntimeTests.cs` verifying single-read Silo byte accounting across a 16-candidate atomic batch, existing-reservation replay with zero extra reads, atomic rollback and physical re-verification on `BeforeReservationCommit` failure, pre-cancelled token rejection, unreadable durable source row handling on both deferred and immediate paths, SQLite `BEFORE INSERT`/`UPDATE`/`DELETE` write-sentinel trigger enforcement (with positive controls) proving zero write statements are attempted on count-capacity, byte-capacity (including single-candidate byte overflow with all 3 sources already held), temporary-backpressure, or event-agent conflict rejections, worker-level count/byte overflow advancement, boundary count deadlock avoidance with queued later frames, exact `614,400`-byte ceiling held-context hard-pressure advancement, legacy `7/9` partial-batch restart recovery with `causal-satellite-admission-pending` without losing durable evidence, and all four physical-integrity regressions (published payload deleted/corrupted and staged sidecar deleted/corrupted — rejecting both new and mixed `[existing, new]` batches).

## Four-arm Before vs. After measurements

All five paired Before runs (`95edbac` + 8-file harness overlay, including two independent `W2 satellite` runs for direct Before-to-Before noise measurement) and all five After runs (four arms plus a second independent `W2 satellite` run for direct After-to-After noise measurement) passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, `28/28` capture-bound overlay readback verifications on satellite arms, and `sha256sum -c SHA256SUMS` passing on every emitted local directory.

> **Note on `n < 30` order statistics:** Because each arm has `n = 25` scored exposures (`n = 20–23` for scored surveys and candidate worker events), **no `performance-validation.md` p95 gate is claimed**. The primary latency gates below are **median (`p50`)** and **observed maximum (`max`)**; the middle value (`obs. ⌈0.95n⌉/n`) is reported strictly as an observational nearest-rank order statistic (`24/25` for terminal latency, `22/23` or `21/22` for `causal/candidate`).

### Installed-only causal scores (all arms)

| Arm | Revision | Complete | Healthy misses | Total misses | Installed terminal median / obs. 24/25* / max (ms) | Crowded installed max (ms) | `causal/candidate` obs. ⌈0.95n⌉/n* / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | GC (0/1/2) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 985.5 / 3,283.9 / 3,376.9 | 3,376.9 | 3,029.3 / 3,148.4 (n=22) | 960.4 | 106.46 | 27.06 | 1,411/191/188 | 0.969 | 4,023 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 983.9 / 1,367.6 / 1,520.1 | 1,520.1 | 1,132.4 / 1,225.3 (n=22) | 945.2 | 96.36 | 17.03 | 941/174/172 | 0.906 | 3,092 |
| W1 satellite | Before | 19/25 | 0/19 | 6/25 | 1,599.1 / 3,698.7 / 3,787.5 | 3,787.5 | 3,231.7 / 3,249.2 (n=22) | 1,618.6 | 159.69 | 56.33 | 1,981/331/224 | 1.005 | 5,082 |
| W1 satellite | After | 19/25 | 0/19 | 6/25 | 1,690.2 / 2,074.6 / 3,114.2 | 2,049.9 | 1,459.4 / 1,480.6 (n=22) | 1,648.1 | 173.65 | 50.33 | 1,729/318/227 | 1.039 | 4,127 |
| W2 baseline | Before | 25/25 | 2/25 | 2/25 | 1,436.3 / 5,360.2 / 7,662.3 | 7,662.3 | 5,019.2 / 6,195.6 (n=23) | 2,018.9 | 172.42 | 44.32 | 2,279/206/177 | 1.425 | 4,138 |
| W2 baseline | After | 25/25 | 0/25 | 0/25 | 1,440.3 / 1,891.7 / 2,013.0 | 2,013.0 | 1,407.4 / 1,626.7 (n=23) | 1,263.5 | 155.35 | 26.01 | 1,650/206/177 | 1.323 | 3,053 |
| W2 satellite | Before (Run 1) | 19/25 | 3/19 | 9/25 | 1,990.0 / 6,317.2 / 7,349.3 | 7,349.3 | 5,684.5 / 6,129.3 (n=23) | 2,382.7 | 254.01 | 86.08 | 2,010/465/403 | 1.559 | 5,185 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 2,059.7 / 6,156.4 / 7,133.7 | 7,133.7 | 5,608.2 / 5,884.8 (n=23) | 2,341.7 | 257.38 | 74.26 | 1,951/491/423 | 1.512 | 5,227 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 2,055.7 / 2,524.2 / 3,414.6 | 2,524.2 | 1,250.9 / 1,256.1 (n=23) | 1,894.0 | 226.41 | 59.20 | 1,562/441/382 | 1.504 | 4,165 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 2,061.4 / 2,740.6 / 3,419.1 | 2,479.9 | 1,206.3 / 1,229.6 (n=23) | 2,336.5 | 219.46 | 68.45 | 2,076/427/337 | 1.467 | 4,171 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate.*

### Strict combined-with-survey scores (satellite arms)

Baseline arms do not run orbital surveys and are not scored here. For satellite arms, `Complete (with survey)` requires installed-only completion **and** a complete 16,754-object survey (`Requested == 16,754 && Visited == 16,754`) with `0` incomplete batches (`IncompleteBatches == 0`).

| Arm | Revision | Complete (with survey) | Healthy misses (with survey) | Total misses (with survey) | Incomplete scored surveys (max batches) | Combined-with-survey median / obs. ⌈0.95n⌉/n* / max (ms) | Crowded combined max (ms) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 satellite | Before | 17/25 | 2/19 | 8/25 | 2 (max 1) | 1,608.4 / 3,698.7 / 3,787.5 (n=20) | 3,787.5 |
| W1 satellite | After | 17/25 | 2/19 | 8/25 | 2 (max 1) | 1,712.6 / 2,074.6 / 3,114.2 (n=20) | 2,049.9 |
| W2 satellite | Before (Run 1) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,054.1 / 6,317.2 / 7,349.3 (n=22) | 7,349.3 |
| W2 satellite | Before (Run 2) | 19/25 | 3/19 | 9/25 | 0 (max 0) | 2,066.1 / 6,156.4 / 7,133.7 (n=22) | 7,133.7 |
| W2 satellite | After (Run 1) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,065.0 / 2,524.2 / 3,414.6 (n=22) | 2,524.2 |
| W2 satellite | After (Run 2) | 19/25 | 0/19 | 6/25 | 0 (max 0) | 2,065.0 / 2,740.6 / 3,419.1 (n=22) | 2,479.9 |

*\*Observational nearest-rank order statistic (`n < 30`), not a `performance-validation.md` p95 gate.*

### Key Before vs. After takeaways, W2 satellite noise-band disposition, and allocation/GC accounting

- **W2 satellite combined arm (2 Before runs vs. 2 After runs):**
  - **Measured run-to-run noise bands:** Across the two quiet-host Before runs, median installed latency spanned `1,990.0–2,059.7 ms` (spread `69.7 ms` / `3.5%`), drain spanned `2,341.7–2,382.7 ms` (spread `41.0 ms` / `1.8%`), CPU spanned `254.01–257.38 s` (spread `3.37 s` / `1.3%`), and managed allocations spanned `74.26–86.08 GiB` (spread `11.82 GiB` / `15.9%`). Across the two After runs, median installed latency spanned `2,055.7–2,061.4 ms` (spread `5.7 ms` / `0.3%`), drain spanned `1,894.0–2,336.5 ms` (spread `442.5 ms` / `23.4%`), CPU spanned `219.46–226.41 s` (spread `6.95 s` / `3.2%`), and managed allocations spanned `59.20–68.45 GiB` (spread `9.25 GiB` / `15.6%`).
  - **Before vs. After comparison and disposition (`docs/planning/performance-validation.md`):** Healthy installed misses dropped from `3/19` in both Before runs to `0/19` in both After runs (and strict combined-with-survey healthy misses likewise dropped from `3/19` to `0/19`, with `0` incomplete survey batches across all `24` surveys in all four runs); total misses dropped from `9/25` to `6/25` (only the 6 deliberately degraded exposures). Observed installed terminal max dropped by `-53.5%` / `-52.1%` (`7,349.3` / `7,133.7 -> 3,414.6` / `3,419.1 ms`), crowded-sky installed max dropped by `-65.7%` / `-65.2%` (`7,349.3` / `7,133.7 -> 2,524.2` / `2,479.9 ms`), `hvo.transient.worker.duration/causal/candidate` observed max dropped by `-79.5%` / `-79.1%` (`6,129.3` / `5,884.8 -> 1,256.1` / `1,229.6 ms`), exact Silo GETs dropped by `1,020` / `1,056` (`5,185` / `5,227 -> 4,165` / `4,171`, `-19.7%` / `-20.2%`), process CPU dropped by `-10.9%` / `-14.7%` (`254.01` / `257.38 -> 226.41` / `219.46 s`), managed allocations dropped by `-31.2%` / `-7.8%` (`86.08` / `74.26 -> 59.20` / `68.45 GiB`), `VmHWM` dropped in both runs (`1.559` / `1.512 -> 1.504` / `1.467 GiB`), and drain **improved** in both After runs (`1,894.0` / `2,336.5 ms` vs. Before `2,382.7` / `2,341.7 ms`, `-20.5%` / `-0.2%`). Median installed latency (`2,055.7` / `2,061.4 ms`, `+30.9` / `+36.6 ms` or `+1.5%` / `+1.8%` vs. the Before mean `2,024.8 ms`) overlaps the measured `69.7 ms` Before-to-Before noise band (`1,990.0–2,059.7 ms`, with Run 1 inside the band and Run 2 within `1.7 ms` of its upper edge) and is well inside the predeclared `250 ms` (`5%` of cadence) tolerance. Disposition: **no material regression**.
- **W2 baseline arm:** Healthy misses dropped from `2/25` to `0/25`, observed terminal max dropped by `-73.7%` (`7,662.3 -> 2,013.0 ms`), `causal/candidate` observed max dropped by `-73.7%` (`6,195.6 -> 1,626.7 ms`), drain dropped by `-37.4%` (`2,018.9 -> 1,263.5 ms`), exact Silo GETs dropped by `1,085` (`4,138 -> 3,053`, `-26.2%`), CPU dropped by `17.07 s` (`172.42 -> 155.35 s`, `-9.9%`), and managed allocations dropped by `18.31 GiB` (`44.32 -> 26.01 GiB`, `-41.3%`).
- **W1 baseline and satellite arms:**
  - `W1 baseline`: Crowded-sky installed max dropped by `-55.0%` (`3,376.9 -> 1,520.1 ms`), `causal/candidate` max dropped by `-61.1%` (`3,148.4 -> 1,225.3 ms`), exact Silo GETs dropped by `931` (`4,023 -> 3,092`, `-23.1%`), CPU dropped by `10.10 s` (`106.46 -> 96.36 s`, `-9.5%`), drain dropped (`960.4 -> 945.2 ms`), managed allocations dropped by `10.03 GiB` (`27.06 -> 17.03 GiB`, `-37.1%`), and `0/25` misses were recorded.
  - `W1 satellite`: Crowded-sky installed max dropped by `-45.9%` (`3,787.5 -> 2,049.9 ms`), observed terminal max dropped by `-17.8%` (`3,787.5 -> 3,114.2 ms`), `causal/candidate` max dropped by `-54.4%` (`3,249.2 -> 1,480.6 ms`), exact Silo GETs dropped by `955` (`5,082 -> 4,127`, `-18.8%`), managed allocations dropped by `6.00 GiB` (`56.33 -> 50.33 GiB`, `-10.7%`), and healthy installed misses stayed `0/19`. During the `W1 satellite` After run, untouched stages `durableSiloRawMs` (`388.0 -> 456.1 ms` median) and `fullSurveyDurationMs` (`694.9 -> 840.8 ms` median) ran slower under host I/O scheduling variance, yielding median terminal latency `1,599.1 -> 1,690.2 ms` (`+91.1 ms`, within the `250 ms` tolerance), drain `1,618.6 -> 1,648.1 ms` (`+29.5 ms`), and process CPU `159.69 -> 173.65 s` (`+13.96 s` / `+8.7%`). Under strict combined-with-survey scoring, both Before (ordinals `19` `Train12`, `22` `Empty`) and After (ordinals `8` `Aircraft`, `24` `Zenith`) recorded `2/19` healthy exposures affected by `1` `IncompleteInterval` survey batch across `22` scored surveys (`17/25` complete with survey, `2/19` healthy combined-with-survey misses vs. `19/25` installed-only complete and `0/19` healthy installed misses).
- **Process-wide managed allocation and GC accounting (exact Before -> After per arm):**
  - `W1 baseline`: managed allocations decreased `27.06 -> 17.03 GiB` (`-37.1%`), and GC collections decreased across all three generations (`1,411/191/188 -> 941/174/172`).
  - `W1 satellite`: managed allocations decreased `56.33 -> 50.33 GiB` (`-10.7%`); GC collections decreased in Gen0 (`1,981 -> 1,729`) and Gen1 (`331 -> 318`), while Gen2 increased slightly (`224 -> 227`).
  - `W2 baseline`: managed allocations decreased `44.32 -> 26.01 GiB` (`-41.3%`); Gen0 collections decreased (`2,279 -> 1,650`), while Gen1 (`206 -> 206`) and Gen2 (`177 -> 177`) were unchanged.
  - `W2 satellite`: managed allocations decreased relative to both Before runs (`86.08` Run 1 / `74.26` Run 2 -> `59.20` After Run 1 / `68.45 GiB` After Run 2); After Run 1 recorded fewer GC collections in all three generations (`1,562/441/382` vs. Before `2,010/465/403` and `1,951/491/423`), while After Run 2 recorded fewer Gen1/Gen2 collections (`427/337`) and more Gen0 collections (`2,076`) than both Before runs. Per-subsystem allocation attribution was not instrumented separately.
- **OS `VmHWM` note on 16-CPU Server GC:** On this 16-logical-CPU host with `DOTNET_gcServer=1`, `W2 satellite` peak `VmHWM` was `1.559` / `1.512 GiB` (Before Run 1 / Run 2) and `1.504` / `1.467 GiB` (After Run 1 / Run 2); memory headroom on constrained target hardware remains gated on actual Raspberry Pi 5 ARM64 measurements (`#1171`).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `median / obs. ⌈0.95n⌉/n* / max (ms)` from Run 1 (`W2 satellite` Run 2 tracked closely across all stages, e.g., `durableSiloRawMs` `611.2 / 756.8 / 909.8`, `fullSurveyDurationMs` `680.1 / 771.8 / 870.7`, `publicationLayerMs` `2,059.6 / 2,739.9 / 3,419.0`). `publicationLayerMs` measures elapsed time through capture-bound overlay artifact readback and strict canonical validation. All stage sample counts are `n <= 25` (`< 30`), so middle values are observational nearest-rank order statistics rather than `performance-validation.md` p95 gates.

| Stage | W1 baseline (After) | W1 satellite (After) | W2 baseline (After) | W2 satellite (After, Run 1) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`, n=25) | 17.1 / 26.3 / 38.3 | 21.0 / 45.4 / 49.5 | 26.4 / 39.6 / 47.3 | 32.1 / 59.4 / 69.9 |
| Durable Silo raw visibility (`durableSiloRawMs`, n=25) | 379.7 / 455.1 / 678.9 | 456.1 / 533.2 / 535.6 | 606.5 / 678.6 / 755.4 | 609.4 / 753.8 / 760.4 |
| Retained projected scene (`projectedSceneMs`, n=25) | 905.0 / 1,057.0 / 1,205.4 | 988.5 / 1,139.7 / 1,288.8 | 1,435.9 / 1,891.0 / 1,891.7 | 1,442.7 / 1,740.1 / 1,811.6 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`, n=25) | 983.9 / 1,367.6 / 1,520.1 | 1,139.6 / 1,753.8 / 1,781.5 | 1,137.7 / 1,834.4 / 2,013.0 | 1,211.1 / 1,671.4 / 1,678.5 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`, n=25) | — | 168.6 / 233.8 / 261.8 | — | 149.1 / 189.9 / 201.5 |
| Durable orbital prediction visibility (`orbitalPredictionMs`, n=25) | — | 1,439.5 / 1,669.6 / 1,743.4 | — | 1,816.6 / 2,133.3 / 2,205.5 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 840.8 / 928.0 / 991.2 | — | 714.1 / 818.4 / 982.1 |
| Capture-bound satellite overlay readback (`publicationLayerMs`, n=25) | — | 1,690.2 / 2,073.8 / 3,114.1 | — | 2,055.7 / 2,517.3 / 3,414.6 |
| Causal satellite association (`causalAssociationMs`, n=22) | — | 1,606.1 / 2,052.2 / 3,101.2 | — | 2,044.2 / 2,359.9 / 3,403.4 |
| Causal association worker (`causal_satellite.latency`, n=22/23†) | — | 66.0 / 136.3 / 2,003.0 | — | 55.3 / 89.3 / 2,006.1 |

*†`causal_satellite.latency` max (`2,003.0–2,006.5 ms`) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Each satellite arm ran `24` full-population surveys in total (`2` warm-up exposures at ordinals `1–2` plus `22` scored exposures; the trailing sentinel at ordinal `28` and the `3` unavailable-snapshot/time-disabled degraded exposures at ordinals `10–12` do not run surveys). The `22` scored surveys comprise all `19` healthy scored exposures plus the `3` degraded exposures that retain an active snapshot and enabled time inputs (ordinals `14` `DegradedPoorClock`, `15` `DegradedPoorGeometry`, and `16` `DegradedCausalCancellation`). Every survey requested and visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`median = 840.8 ms` W1 / `714.1 ms` W2 Run 1 / `680.1 ms` W2 Run 2). Under the strict combined-with-survey completeness rule, W1 satellite After had `2/19` healthy exposures (`2/22` scored surveys, ordinals `8` `Aircraft` and `24` `Zenith`, each affected by `1` `IncompleteInterval` batch) excluded from combined-with-survey credit, while W2 satellite After recorded `0` incomplete survey batches across all `24` surveys (`22` scored plus `2` warm-up) in both Run 1 and Run 2.

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.04 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), every capture reopened and validated its capture-bound overlay artifact (`39.2–41.0 KiB` on crowded/degraded rendered exposures; `342 B` canonical empty overlay bound to status hash on unavailable exposures), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody (Run 1 values shown):

| Ordinal | Scene | W1 satellite outcome (After) | W2 satellite outcome (After, Run 1) | Installed terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`884 KiB`), `Compared`, overlay `40.9 KiB` | `34` cand × `52` trk = `1,768` alts (`983 KiB`), `Compared`, overlay `41.0 KiB` | 1,916.3 / 2,524.2 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`991 KiB`), `Compared`, overlay `40.9 KiB` | `37` cand × `52` trk = `1,924` alts (`1,066 KiB`), `Compared`, overlay `41.0 KiB` | 2,003.0 / 2,368.5 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable`, overlay `342 B` | 1,290.1 / 1,665.3 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | `Unavailable/SelectionWithheld`, `StaleSnapshot`, overlay `342 B` | 1,373.0 / 1,902.1 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot`, overlay `342 B` | 1,443.5 / 1,819.2 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified`, overlay `39.8 KiB` | `Complete/None`, `ClockUnqualified`, overlay `40.2 KiB` | 1,677.0 / 2,065.0 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry`, overlay `39.7 KiB` | `Complete/None`, `UnqualifiedAstrometry`, overlay `40.2 KiB` | 1,614.0 / 2,136.1 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `1,999.9 ms`), overlay `39.7 KiB` | `Complete/None`, `Deadline` (cancelled read `2,000.2 ms`), overlay `39.7 KiB` | 3,114.2 / 3,414.6 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`687 KiB`), `Compared`, overlay `39.3 KiB` | `27` cand × `51` trk = `1,377` alts (`778 KiB`), `Compared`, overlay `39.7 KiB` | 1,712.6 / 2,299.8 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,034 KiB`), `Compared`, overlay `39.2 KiB` | `32` cand × `51` trk = `1,632` alts (`911 KiB`), `Compared`, overlay `39.7 KiB` | 2,049.9 / 2,294.2 |

Post-drain retained reassessment on exposure `6` (`Crowded48`) also succeeded on all satellite runs without mutating the original causal assessment or deadline record (`W1`: `A03CFA8549E7BC2CE652EB71C53F69FF9F368EC86338CBB56924808D28D15BAB`; `W2` Run 1: `A748491A8913B5B85A7EFF2943D3D980A6CFFFDFB1F3CF973144FE154F22BA98`; `W2` Run 2: `B115167883A4F26B805124E3DCAEBB75F20D3435BA9253E2DBFDDB342CB07C39`).

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 759.2 → 781.0 | 2,186.0 → 2,172.9 | — | 1 / 2 / 1 / 0 | 1,272.8 → 1,330.2 | 1,237 / 139.4 |
| W1 satellite | Before → After | 773.9 → 958.2 | 1,927.6 → 1,727.7 | 1,960.4 → 1,763.6 | 1 / 2 / 1 / 1 | 2,262.8 → 2,271.9 | 1,772 / 162.8 |
| W2 baseline | Before → After | 2,964.4 → 1,373.6 | 3,286.7 → 2,881.2 | — | 1 / 2 / 1 / 0 | 2,788.4 → 2,543.8 | 1,231 / 361.8 |
| W2 satellite | Before (Run 1) → After (Run 1) | 1,298.1 → 1,299.0 | 2,802.0 → 2,958.4 | 2,857.6 → 3,007.6 | 1 / 2 / 1 / 1 | 3,024.2 → 2,687.1 | 1,777 / 385.4 |
| W2 satellite | Before (Run 2) → After (Run 2) | 1,505.8 → 1,286.5 | 2,645.8 → 3,020.3 | 2,709.2 → 3,070.0 | 1 / 2 / 1 / 1 | 2,883.6 → 3,381.2 | 1,789 / 385.4 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (`17.9–57.6 ms` in W2 satellite Run 1; `23.7–44.9 ms` in Run 2) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`47.4–139.4 ms` in W2 satellite Run 1, `59.0–125.8 ms` in Run 2; `29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

The `SHA256SUMS` digests below are recorded directly from the sealed local qualification output directories (ephemeral per repository policy and not committed to git); all five Before runs and all five After runs passed `sha256sum -c SHA256SUMS`:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `22DF76BE720F77830FCA7E8D4251E516FCCC47725275F5762414EC6DA38D7B30` | `1C96CCC8BCDECB993A2D642D72DFCF37055BE94F2921D5B6E59979A7131240FF` |
| W1 baseline | After | `6EB39A3092E94FDB4DC14764E9940A3D23E4691E1D390A7E7D633D4646FD0A09` | `C87050ECA823417476F838384C131582D3DB3BA191B7A6DDB4D31C347CCAB948` |
| W1 satellite | Before | `9601D0053812826F0A3692DA77CA08E624BB6DA1DFAE175E2130C9430291D918` | `8372E576657A025A2BCA7CECA104AAE1384B9A824A3D5B409FBD8E46C6BDDE56` |
| W1 satellite | After | `8D60E20B18387688E808346A95159C30582775B29C70C87D4845876DC590E97E` | `6E7F32E0A10D7A23086864FD93B1EDA08A3BC0881E5CD6131F83944A5B91AE19` |
| W2 baseline | Before | `9B6506FCD604A9E52DAB1BD8CBBAB54E8184F6BCC665C1383315FAD7B9F2F3D3` | `58D95A5684D1EE86D0C96F77931D282148216A918C0497A18B4E9CF828B74320` |
| W2 baseline | After | `4CC12F526A942F6E361C6C43B484C782757EC8ED13468C3A8B661FD7D90C849A` | `875D682FEBDD990470DA1E9B79DFBB7C4399325D6322B2F9A03AFEF5B201EAF9` |
| W2 satellite | Before (Run 1) | `9FE4E137B34CCF827AC7013CCE1494685EF6E8EE132D91FF01DC47E134D25995` | `8AF21A46E81D0F5E2F389D50DA945C04380FCB804303AAB10AF01AF0CBCDC75D` |
| W2 satellite | Before (Run 2) | `9FE4E137B34CCF827AC7013CCE1494685EF6E8EE132D91FF01DC47E134D25995` | `7C7CDCDC30D278F7B415288F10D7845EE4A8C3ADF8BC3E76F04EA51F82B324EC` |
| W2 satellite | After (Run 1) | `CA5E544B818E240880065A0FFF7C82B31B149344E5B22692CEF5D33967292BCB` | `ADC70972F4F4B3C09972FF2BC36DF77EF61E8B9FE82FC25ABE1ADAFBCDBD3B3D` |
| W2 satellite | After (Run 2) | `CA5E544B818E240880065A0FFF7C82B31B149344E5B22692CEF5D33967292BCB` | `4A9A3C0C6ED13BF32A587041090AF9BD9B5999E09D5C8F996E30E87DCF4C8053` |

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

Create a detached worktree at merge base `95edbac409ad540daa93d2773e90aecf3f486562`, overlay only the eight integration-test harness files from the candidate revision while leaving `src/` completely unmodified, build Release, and run the same four arms (plus a second `CombinedW2Satellite` run to measure Before-to-Before run-to-run noise):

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

1. **Full-population survey `IncompleteInterval` batches and live selection contract:** Under strict combined-with-survey scoring, W1 satellite still observes `2/19` healthy exposures (`2/22` scored surveys) affected by `1` `IncompleteInterval` batch (`17/25` complete with survey vs. `19/25` installed-only). In addition, the live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
2. **Synchronous-write and memory headroom across target hosts:** While the 16-CPU ext4 host recorded `0/25` W2 baseline and `0/19` W2 satellite healthy misses after the fix, earlier 12-CPU measurements observed sporadic ~15 s ext4/`MINIO_FS_OSYNC=on` writeback stalls, and 16-heap Server GC reached `1.467–1.504 GiB` `VmHWM` on `W2 satellite`. Storage flush-pacing and memory budgets require target-hardware qualification.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
