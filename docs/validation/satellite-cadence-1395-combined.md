# Combined installed stock-Silo, full-population, crowded-sky, degraded-input, and contention satellite cadence qualification for #1395

Refs #1395

This report records the integrated Linux x64 software qualification that combines:

1. Installed standalone CameraAgent with versioned stock Silo (`MINIO_FS_OSYNC=on`, `DOTNET_gcServer=1`).
2. The full 16,754-object active orbital population (SGP4 initialization template cache and deferred interior projection from `#2354`) with batched 128-object full-catalog orbital surveys alongside the live 64-object / 64-track capture prediction step.
3. Crowded-sky `EdgeCrowdedV1` installed CameraAgent limits from `#2358` (64 tracks, 48 candidates, 3,072 alternatives, 2 MiB SQLite assessment cap).
4. Six deliberately degraded exposures (time inputs disabled, stale snapshot, missing snapshot, unqualified clock, unqualified astrometry, and causal read cancellation at the 2.0 s execution budget).
5. Concurrent ordinary storage/retention, space-weather notice lifecycle, HTTP 429 orbital-refresh halt, and 6-hour pass-planning contention against the 16,754-object snapshot.

The combined run exposed a deterministic O(K × raw-size) bottleneck on crowded exposures in `TransientWorkerService.PersistCausalBatchAsync`, where each candidate reservation re-downloaded and re-SHA-256-hashed all three immutable raw source frames from stock Silo. This document reports paired before/after measurements on the same host and compiled Release binaries, with all emitted manifests and `results.json` files verified via `sha256sum -c SHA256SUMS`.

## Workload manifest and hardware declaration

- **Hardware and OS:** Intel Core Ultra 9 285H (12 visible logical CPUs), 19.5 GiB RAM, Ubuntu 24.04.5 LTS, Linux 6.8 x64, ext4 filesystem.
- **Runtime and toolchain:** .NET SDK `10.0.402`, .NET runtime `10.0.15`, Release configuration, Server GC (`DOTNET_gcServer=1`).
- **Installed storage:** Disposable Docker stock Silo container (`docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329`) with `MINIO_FS_OSYNC=on`. Each arm runs in an isolated test process with fresh SQLite journals, fresh stock Silo bucket, and independent kernel `VmHWM` peak tracking.
- **Merge base (Before):** `development/v1` at `95edbac409ad540daa93d2773e90aecf3f486562` (compiled test assembly SHA-256 `06CDB20988DC...`).
- **Candidate (After):** `95edbac` plus bounded batch-scoped raw source verification in `SqliteTransientCandidateJournal` and single pre-serialized extraction payload persistence in `TransientWorkerService` (compiled test assembly SHA-256 `FA467063AF17...`).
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
- **Scored exposure schedule (ordinals 3–27):** 19 healthy exposures including 4 crowded scenes (`Crowded40` at ordinals 5, 17; `Crowded48` at ordinals 6, 18), trains, meteor crossings, aircraft, zenith, clipping, faint, and empty scenes, plus 6 deliberately degraded exposures (ordinals 10, 11, 12, 14, 15, 16). Under the December 2 deadline ruling, any incomplete assessment—including deliberately degraded exposures—counts as a deadline miss in `missesInstalled`. Both total misses (`missesInstalled`) and healthy-exposure misses (`healthyMissesInstalled`) are reported below.

## Production bottleneck identified and bounded fix

On unmodified `development/v1` (`95edbac`), crowded exposures under `#2358`'s 48-candidate profile produced 24–37 transient candidates per frame. In `TransientWorkerService.PersistCausalBatchAsync`:

1. `SqliteTransientCandidateJournal.ReserveAsync` was invoked once per candidate in the batch, and each call ran `VerifySourcePairAsync` -> `SiloArtifactStorage.VerifyLiveRawPairAsync`, re-downloading and re-SHA-256-hashing all three immutable raw frames plus sidecars from stock Silo `K` separate times per frame (for a 37-candidate W2 frame, `37 × 3 × 12.88 MiB ≈ 1.43 GiB` of redundant Silo reads and hashing).
2. `SqliteTransientRuntimeStore.PersistCausalExtractionAsync` re-serialized and re-hashed the multi-candidate `extraction` JSON `K` times per frame.

**Bounded fix:**

- Added `SqliteTransientCandidateJournal.VerifiedTransientSource` and internal `ReserveWithBatchVerificationAsync(reservation, verifiedSources, token)` so consecutive candidate reservations within one `PersistCausalBatchAsync` batch verify each immutable `(RawCaptureRowId, PayloadSha256, ManifestSha256, PayloadLength)` source pair from Silo/staging once. A source is added to `verifiedSources` only after `ReserveValidatedAsync` commits `Disposition == Created` (non-quarantined). All SQLite identity, manifest, capacity, retention-hold, quarantine, and fault-injection checks run on every reservation, and standalone `ReserveAsync` behavior is unchanged.
- Added an internal overload `SqliteTransientRuntimeStore.PersistCausalExtractionAsync(Guid, byte[], string, CancellationToken)` so `PersistCausalBatchAsync` serializes and hashes the immutable `extraction` JSON once per frame.
- Covered with unit tests in `tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientCandidateBatchVerificationTests.cs` verifying exact single-read Silo byte accounting across a 16-candidate batch, full verification on standalone `ReserveAsync`, and no caching when `BeforeReservationCommit` fails.

## Four-arm Before vs. After measurements

All four Before arms (`95edbac`) and all four After arms passed with `28/28` exact SHA-256 raw version reopens after staging reclamation, `0/0` SQLite busy reads, and `sha256sum -c SHA256SUMS` passing on every emitted directory. Latencies use nearest-rank percentiles across the 25 scored exposures; `Cwd max` is the maximum terminal latency across the 4 crowded exposures (`Crowded40`/`Crowded48`).

| Arm | Revision | Complete | Healthy misses | Total misses | Terminal p50 / p95 / max (ms) | Crowded max (ms) | `causal/candidate` p95 / max (ms) | Drain (ms) | CPU (s) | Alloc (GiB) | OS `VmHWM` (GiB) | Exact Silo GETs |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 baseline | Before | 25/25 | 0/25 | 0/25 | 1,297.0 / 3,826.4 / 4,060.8 | 4,060.8 | 3,415.7 / 3,683.9 | 1,352.3 | 112.94 | 12.64 | 0.880 | 4,012 |
| W1 baseline | After | 25/25 | 0/25 | 0/25 | 1,295.1 / 1,840.3 / 1,960.4 | 1,960.4 | 1,440.0 / 1,557.9 | 1,452.9 | 102.12 | 22.61 | 0.909 | 3,106 |
| W1 satellite | Before | 19/25 | 0/19 | 6/25 | 2,508.5 / 4,390.7 / 4,687.4 | 4,687.4 | 3,700.7 / 4,015.8 | 2,870.7 | 169.48 | 35.82 | 1.015 | 5,058 |
| W1 satellite | After | 19/25 | 0/19 | 6/25 | 2,367.1 / 2,666.7 / 3,357.5 | 2,624.9 | 1,462.6 / 1,599.6 | 2,803.0 | 158.04 | 44.31 | 1.030 | 4,133 |
| W2 baseline | Before | 25/25 | 3/25 | 3/25 | 2,035.2 / 6,300.6 / 7,697.8 | 7,697.8 | 5,726.6 / 6,467.0 | 2,422.6 | 206.21 | 54.89 | 1.347 | 4,120 |
| W2 baseline | After (run 1) | 25/25 | 2/25 | 2/25 | 1,972.4 / 7,097.1 / 7,259.0 | 2,202.8 | 1,393.4 / 1,502.1 | 2,183.9 | 174.84 | 35.85 | 1.357 | 3,026 |
| W2 baseline | After (confirm) | 25/25 | 3/25 | 3/25 | 2,039.8 / 7,873.1 / 8,496.1 | 7,873.1 | 1,556.2 / 5,161.0 | 2,712.7 | 174.12 | 36.48 | 1.289 | 3,009 |
| W2 satellite | Before | 19/25 | 5/19 | 11/25 | 3,195.3 / 7,096.0 / 9,472.6 | 9,472.6 | 6,164.1 / 7,056.7 | 3,117.0 | 266.34 | 87.32 | 1.559 | 5,243 |
| W2 satellite | After | 19/25 | 0/19 | 6/25 | 3,038.3 / 3,639.0 / 3,640.1 | 3,438.5 | 1,485.7 / 1,545.5 | 3,485.6 | 245.22 | 77.65 | 1.457 | 4,163 |

### Key Before vs. After takeaways

- **W2 satellite combined arm:** Healthy misses dropped from `5/19` (4 crowded exposures plus 1 cascade miss into ordinal 7) to `0/19`; total misses dropped from `11/25` to `6/25` (only the 6 deliberately degraded exposures). Terminal max dropped by `61.6%` (`9,472.6 -> 3,640.1 ms`), crowded-sky max dropped by `63.7%` (`9,472.6 -> 3,438.5 ms`), `hvo.transient.worker.duration/causal/candidate` p95/max dropped by `75.9%` / `78.1%` (`6,164.1 / 7,056.7 -> 1,485.7 / 1,545.5 ms`), exact Silo GETs dropped by `1,080` (`5,243 -> 4,163`), and Linux OS `VmHWM` dropped from `1.559 GiB` (over the `1.500 GiB` ceiling) to `1.457 GiB`.
- **W1 baseline and satellite arms:** Crowded-sky max dropped from `4,060.8 -> 1,960.4 ms` (`-51.7%`) in W1 baseline and `4,687.4 -> 2,624.9 ms` (`-44.0%`) in W1 satellite, with `0/25` baseline misses and `0/19` healthy satellite misses. Exact Silo GETs dropped by `906` (baseline) and `925` (satellite).
- **W2 baseline `MINIO_FS_OSYNC=on` fsync tail sensitivity (open finding):** The batch-verification fix cut `W2 baseline` crowded-sky persistence latency from `7,697.8 ms` to `2,202.8 ms` and `causal/candidate` p95 from `5,726.6 ms` to `1,393.4 ms` in After run 1 (`-1,094` Silo GETs). However, both After run 1 (ordinals 20–21, `2/25` misses) and a follow-up confirmation pass (ordinals 18–20, `3/25` misses) hit a ~15 s ext4/`MINIO_FS_OSYNC=on` synchronous writeback stall around `85–105 s` into the W2 run: local `ingress_file_publication` jumped 5× (`~30 ms -> 166.8–235.3 ms`), `silo_publish` jumped 4× (`665 ms -> 2,448.9–2,643.2 ms`), `durableSiloRawMs` spiked to `3.48–3.87 s`, and `projectedSceneMs` spilled to `7.10–8.50 s`. This tail stall occurs without satellite processing enabled and reflects synchronous-I/O sensitivity on ext4 at W2 payload volume (~362 MiB/run of versioned Silo objects plus concurrent centered-stack writes and retention sweeps).

## Per-stage cost attribution (After)

Stage timings are cumulative from raw buffer availability unless marked as isolated run durations (`orbitalPredictionRunMs`, `fullSurveyDurationMs`), reported as `p50 / p95 / max (ms)`.

| Stage | W1 baseline (After) | W1 satellite (After) | W2 baseline (After run 1) | W2 satellite (After) |
| --- | ---: | ---: | ---: | ---: |
| Admission / staging (`admissionMs`) | 21.8 / 52.8 / 53.9 | 26.7 / 69.2 / 91.5 | 30.9 / 133.4 / 150.7 | 39.2 / 76.1 / 83.2 |
| Durable Silo raw visibility (`durableSiloRawMs`) | 607.4 / 679.6 / 683.4 | 620.4 / 692.6 / 992.2 | 910.1 / 3,481.0 / 3,711.1 | 981.1 / 1,059.9 / 1,296.7 |
| Retained projected scene (`projectedSceneMs`) | 1,289.5 / 1,442.1 / 1,591.8 | 1,431.9 / 1,592.3 / 1,598.6 | 1,972.4 / 7,097.1 / 7,259.0 | 2,045.9 / 2,419.7 / 2,424.6 |
| Raw-pixel extraction + candidate persistence (`rawPixelExtractionMs`) | 1,068.5 / 1,840.3 / 1,960.4 | 1,164.4 / 1,907.9 / 2,072.8 | 1,369.0 / 3,333.3 / 3,597.7 | 1,374.2 / 2,114.8 / 2,218.0 |
| Live 64-object orbital prediction run (`orbitalPredictionRunMs`) | — | 211.1 / 368.1 / 410.5 | — | 209.3 / 325.4 / 382.3 |
| Durable orbital prediction visibility (`orbitalPredictionMs`) | — | 2,053.5 / 2,278.7 / 2,432.8 | — | 2,723.1 / 3,034.4 / 3,176.9 |
| Full 16,754-object batched survey (`fullSurveyDurationMs`, n=22) | — | 660.0 / 753.1 / 774.2 | — | 640.0 / 732.8 / 1,236.4 |
| Satellite overlay publication (`publicationLayerMs`) | — | 2,346.7 / 2,648.6 / 2,658.5 | — | 3,029.1 / 3,410.0 / 3,625.3 |
| Causal satellite association (`causalAssociationMs`, n=22) | — | 2,274.2 / 2,655.1 / 3,338.5 | — | 2,809.3 / 3,341.5 / 3,629.9 |
| Causal association worker (`causal_satellite.latency`, p50/p95/max*) | — | 61.3 / 126.7 / 2,008.9 | — | 70.1 / 113.6 / 2,011.1 |

*\*`causal_satellite.latency` max (`~2,009–2,011 ms`) is the deliberate 2.0 s cancellation test on ordinal 16 (`DegradedCausalCancellation`).*

Every non-degraded full-population survey (`22` scored frames per satellite arm, `24` total including warm-up/sentinel) visited all `16,754` objects via the `#2354` SGP4 initialization template cache and deferred interior projection (`p50 = 640–660 ms`). Consistent with the prior population report, W1 satellite recorded `1/24` survey frames with `1` `IncompleteInterval` batch (max `1` batch) while W2 satellite recorded `0/24`.

## Crowded-sky and degraded-input outcomes (After)

All crowded exposures stayed within the `#2358` `EdgeCrowdedV1` limits (up to `37` candidates, `52` tracks, `1,924` compared alternatives, and `1.09 MiB` SQLite assessment payloads, well within the `48` candidate / `64` track / `3,072` alternative / `2 MiB` bounds), and all six degraded exposures preserved explicit non-complete statuses and exact raw custody:

| Ordinal | Scene | W1 satellite outcome (After) | W2 satellite outcome (After) | Terminal ms (W1 / W2) |
| ---: | --- | --- | --- | ---: |
| 5 | `Crowded40` | `31` cand × `52` trk = `1,612` alts (`905 KB`), `Compared` | `34` cand × `52` trk = `1,768` alts (`1,006 KB`), `Compared` | 2,393.3 / 3,438.5 |
| 6 | `Crowded48` | `35` cand × `52` trk = `1,820` alts (`1,017 KB`), `Compared` | `37` cand × `52` trk = `1,924` alts (`1,089 KB`), `Compared` | 2,358.8 / 3,272.6 |
| 10 | `DegradedTimeDisabled` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable` | `Unavailable/TimeInputsUnavailable:Disabled`, `PredictionUnavailable` | 2,045.5 / 2,737.8 |
| 11 | `DegradedStaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot` | `Unavailable/SelectionWithheld`, `StaleSnapshot` | 1,981.0 / 2,496.3 |
| 12 | `DegradedMissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot` | `Unavailable/NoActiveSnapshot`, `MissingSnapshot` | 2,147.1 / 2,650.7 |
| 14 | `DegradedPoorClock` | `Complete/None`, `ClockUnqualified` | `Complete/None`, `ClockUnqualified` | 2,346.7 / 3,038.3 |
| 15 | `DegradedPoorGeometry` | `Complete/None`, `UnqualifiedAstrometry` | `Complete/None`, `UnqualifiedAstrometry` | 2,666.7 / 3,274.3 |
| 16 | `DegradedCausalCancellation` | `Complete/None`, `Deadline` (cancelled read `1,999.6 ms`) | `Complete/None`, `Deadline` (cancelled read `2,001.0 ms`) | 3,357.5 / 3,639.0 |
| 17 | `Crowded40` | `24` cand × `51` trk = `1,224` alts (`706 KB`), `Compared` | `27` cand × `51` trk = `1,377` alts (`795 KB`), `Compared` | 2,624.9 / 3,061.5 |
| 18 | `Crowded48` | `37` cand × `51` trk = `1,887` alts (`1,060 KB`), `Compared` | `32` cand × `51` trk = `1,632` alts (`932 KB`), `Compared` | 2,520.8 / 3,318.9 |

Post-drain retained reassessment on exposure 3 also succeeded on both satellite arms without mutating the original causal assessment or deadline record.

## Centered N-2..N+2 refinement and contention jobs (After)

Centered publication uses its own clock from committed window closure. Every arm published its single-exposure fallback base and, in satellite arms, reached a drawable reference satellite layer:

| Arm | Revision | Arrival to closure (ms) | Closure to base (ms) | Closure to drawable layer (ms) | Peak queues (raw / lane / tr / sat) | Oldest work (ms) | New Silo versions / MiB |
| --- | --- | ---: | ---: | ---: | --- | ---: | ---: |
| W1 baseline | Before → After | 1,018.9 → 1,156.2 | 1,727.7 → 1,653.3 | — | 1 / 2 / 1 / 0 | 1,944.4 → 1,852.8 | 1,237 / 139.4 |
| W1 satellite | Before → After | 1,276.2 → 1,119.9 | 1,505.5 → 1,652.1 | 1,544.2 → 1,704.1 | 1 / 2 / 1 / 1 | 2,945.8 → 2,776.6 | 1,790 / 162.9 |
| W2 baseline | Before → After (run 1) | 1,731.5 → 1,903.7 | 2,469.2 → 2,210.0 | — | 1 / 3 / 1 / 0 | 2,753.5 → 7,321.7 | 1,241 / 361.8 |
| W2 satellite | Before → After | 1,957.1 → 2,161.8 | 3,907.1 → 1,981.8 | 4,028.7 → 2,051.5 | 1 / 2 / 1 / 1 | 4,265.5 → 3,932.7 | 1,805 / 385.5 |

Concurrent contention verified inside every arm:

- **Silo retention sweeps (`SiloRetentionWorker`):** 9 sweeps overlapping live captures (14.8–65.5 ms each in W2 satellite) while reclaiming a seeded 2-day-old orphan `capture-satellites` directory and preserving held active objects (`expiry-held`).
- **Space-weather refresh and notice lifecycle (`SpaceWeatherRefreshJob`):** Full 4-endpoint refresh (`WATA20/1130/active`), update (`WATA20/1131/active`), operator acknowledgement, and expiry (`WATA20/1131/recent/expired`) against the offline HTTP fixture.
- **Orbital refresh HTTP 429 halt (`OrbitalElementsRefreshJob`, satellite arms):** Provider returned HTTP 429 (`orbital.provider-http-429`), halting provider-wide refresh cleanly while leaving the active 16,754-object manifest intact.
- **Pass planning (`ICameraAgentSatellitePlanner`, satellite arms):** 6 overlapping 6-hour pass searches against the active 16,754-object snapshot (`45.7–173.1 ms` each, `~29,451–29,555` evaluations, `20–21` passes, `Complete/None`).

## Emitted evidence checksums (`SHA256SUMS`)

All four Before arms, all four After arms, and the W2 baseline confirmation arm passed `sha256sum -c SHA256SUMS` before temporary directories were removed:

| Arm | Revision | `manifest.json` SHA-256 | `results.json` SHA-256 |
| --- | --- | --- | --- |
| W1 baseline | Before | `01D8F28456759D5037637E6C925CA5694BC2DCEAB48D86922E2B42281A9B5742` | `9E38AC886D086AEA424E3C7E7ADA0DE5D573E046BE7894A49785FBF4304A01B1` |
| W1 baseline | After | `C7B78ED18F64ABA2823122DAF792E33C5CB646E004C34A14E8C6513051701C76` | `B774636407CB685032E1EA8CE8AE3585B36FE06DB8A2E58C01E20F2428E95E82` |
| W1 satellite | Before | `D9696BB6E8C633BC97F4DE605E2999BAB7092185A329A552DC7A242E94F5DDAF` | `866FAC91EAF58C2FB00895694BC20B571A487569086ABB15281BDBE003E5EC44` |
| W1 satellite | After | `24446E44A75A00AAB8B370C805909949DF69618B5AA5FF3956F0E83E235445D5` | `A6C961B5BDF70A31DB9AD2B58F1F418A102201D080C7A9804D976C51CA9DD7C9` |
| W2 baseline | Before | `E037F996893C4749FC8EFD11C36696C79F3903F345C2018C21C44CA7C4DC1027` | `D4A996EA59D7B5E90B7973917F0A604FA8DB11D962DC1A7356A9A4E94C512FBD` |
| W2 baseline | After (run 1) | `AA0AB912F9459748822F1916A85A0D902895030050A26814C1F18BCA2BAF0345` | `084B3B222520CDC6E3A5E79574B3996534E253B3F541D585BB949EB271FEB7B7` |
| W2 baseline | After (confirm) | `AA0AB912F9459748822F1916A85A0D902895030050A26814C1F18BCA2BAF0345` | `1990E43B761ED5788BC9FE6907EE0570335A094FF6C259AF7B7B5336B243D388` |
| W2 satellite | Before | `67B947024672A2274A00E4E63343566FDA1C7815F785276988649A80FB1BE30B` | `0FD28D255B40F40462598EDD17183E747E1C0FC3B55B8D1B12328ADE2B63FC7F` |
| W2 satellite | After | `92B1757F0B0FC505FE7D9F63B4A7E1B94857A36F621E26E3A7A482B3079C33D9` | `2F90B1E23F8D840BB7D9A423B8A32BCFD4A318A05E031E6A42B09C2963A3F807` |

## Reproduction

Build the Release integration test project once, then run each Manual arm in an isolated process against a disposable Linux Docker daemon with `DOTNET_gcServer=1`:

```bash
set -euo pipefail
export MSBUILDDISABLENODEREUSE=1
unset DOCKER_HOST
export DOTNET_gcServer=1
export HVO_RUN_SILO_COMBINED_CADENCE_1395=1
export HVO_1395_COMBINED_EVIDENCE_ROOT=/tmp/hvo-1395-combined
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

**`#1395` remains open.** This combined run closes the Linux x64 integrated software measurement gap for installed stock Silo + full 16,754-object survey + crowded-sky 64-track/48-candidate + degraded-input + ordinary contention, and eliminates the crowded-sky Silo raw re-verification bottleneck. Remaining open items:

1. **W2 synchronous-write tail sensitivity under `MINIO_FS_OSYNC=on`:** W2 baseline still exhibited 2–3 misses during ~15 s ext4/`fsync` writeback stalls around 85–105 s (`durableSiloRawMs` `3.48–3.87 s`, `projectedSceneMs` `7.10–8.50 s`), warranting dedicated storage/flush-pacing investigation or target-storage qualification for W2 sustained workloads.
2. **Full-population live selection contract:** The live capture prediction step still takes an explicit bounded catalog list (`64` objects), while the full `16,754`-object active population is exercised through the batched 128-object orbital survey alongside the live step. Promoting full-population spatial/epoch pre-selection into the live capture recipe remains a separate tracked step.
3. **Deliberately degraded exposures under the December 2 ruling:** The 6 deliberately degraded exposures preserve explicit non-complete statuses (`PredictionUnavailable`, `StaleSnapshot`, `MissingSnapshot`, `ClockUnqualified`, `UnqualifiedAstrometry`, `Deadline`) and count as misses (`6/25`) under the strict scoring rule.
4. **Target hardware and real-sky optical qualification:** Real Raspberry Pi 5 ARM64 hardware measurements (`#1171`) and physical on-sky camera optical accuracy validation (`#529`, `#530`) remain required before closing `#1395`.
