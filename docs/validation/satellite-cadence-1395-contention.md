# Satellite cadence under contention for #1395

Slice 3 exercises AC 8 on Linux x64 through the VirtualSky camera, durable CameraAgent raw admission, the live standard and Edge transient lanes, and the local presentation reader. The required five-second result is specific to the capture that just completed. The centered result has its own later deadline under #1918. [Original acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) · [Orbital refresh handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-6301178038) · [Slice 3 assignment](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7285260336)

The original issue and its discussion were read on 2026-11-30 at 16:47 UTC. AC 8 requires explicit missed, unavailable, and incomplete results under startup, cancellation, restart, and overload. It also requires measuring how refresh, pass planning, full fitting, operator queries, and retention compete with capture.

## Workload manifest

- The work starts at `90b8136163a5ea0b80aeb75af94a949cc95dfed1` on `development/v1`. The measured harness and optional-lane pressure fix are pinned at `5dd61b4a3287e23eca7c9558ec4398b5f566da89`. Both W1 satellite arms and the baseline use that revision. The baseline turns off the satellite graph nodes and candidate association.
- Ubuntu 24.04.5 LTS, Linux 6.8.0-151-generic, x64, Intel Core i9-14900K with 16 visible logical CPUs and 23 GiB RAM. .NET SDK 10.0.402, runtime 10.0.15, Release, workstation GC. Native in-process CameraAgent services use SQLite and raw/Silo staging on ext4 and a versioned local object-store fixture.
- W1 uses the canonical Virtual ASI174 full-frame sensor in `virtual-asi174.full.json` (1936 × 1216 Mono16, 12 meaningful bits, right-aligned little-endian samples, 3,872-byte stride, 4,708,352 bytes per frame). Its source profile SHA-256 is `970a1bafacd4f5cb1c1c554e38b2b2d1bef6acc512397ebdab3a7ab079dffa24`. W0 uses a 64 × 48 Mono16 synthetic variant (128-byte stride, 6,144 bytes), with a 180° equidistant fisheye and a 23-pixel image-circle radius. Both use the captured rig's configured optics and calibration pass-through, and a one-frame trailing combine for preview lineage. The scene has seed 2025, gain 1, controlled night, a fixed celestial epoch, and a 16-star limit. The synthetic ISS brightness track uses magnitude −6, a 0.3° width, and 32 time draws. Its fixed scene sequence begins on 2026-10-20 at 13:03:40 UTC. The live prediction uses the real reported shutter time and capture-time rig.
- Initial storage and lane backlog are empty. The warmed local orbital snapshot derives from the retained six-record #529 fixture. The live query selects one catalog object (ISS), one record and one track, with a 256-sample, 4,096-evaluation, 500 ms engine budget. The six-hour planning searches request all six fixture objects through the stock planner and its bounded search engine. The Edge detector uses the shipped causal extraction and 32-candidate limit. The causal association journal holds at most 16 pending jobs with a 15-second lifetime and a two-second execution budget. This fixture gives the star mask a magnitude cutoff of −30 so the background sources share compatible masks.
- One camera starts ten real 750 ms simulated exposures at fixed, monotonic five-second targets. Scheduling remains anchored to the start of the run even if work falls behind. The first two exposures warm prior-frame context. Exposures 3–9 are scored against the earlier of their next completed buffer and the nominal five-second deadline. Exposure 10 supplies the last real cutoff. The observer samples active durable lane counts, reference bytes, oldest age and RSS every 200 ms. Guard limits are 30 s of drain after the final buffer and 2.5 GiB absolute sampled RSS. The sample count supports nearest-rank p50/p95 and maximum reporting. With seven samples p95 equals the observed maximum.
- The contention arm starts one gated real refresh client call before the first completed buffer and returns HTTP 429 after buffer 4 is admitted. It runs one planning search, one operator notice query and one real Silo retention sweep after each of buffers 1–9. One independent full alignment fit starts after buffer 3. The fit uses three synthetic archived centroid sets plus one held-out set and leaves its proposal in review. The next capture uses the same rig throughout. The W0 overload arm pauses the optional Edge lane consumer until buffer 8 is admitted, with the production optional lane capped at two pending results. The timed fault interval starts at the first raw admission. W1 uses a cap of 128. The standard prediction and raw storage consumers keep running.
- The release test uses durable local processing nodes for projected scene, preview, scene and environment layers, overlay manifest, prediction and satellite layer. The readiness readback includes exact raw checksum, the committed local presentation, causal extraction, and a capture-bound assessment when there is a candidate. Raw evidence read and SQLite commit latencies are inside the measured interval. W1 satellite arms supply the retained-pose service with 32 synthetic centroids per exact capture, a one-millisecond clock bound and a fitted uncertainty envelope. The real detector and association consume the production raw and prediction artifacts. This capture-bound pose is separate from the background multi-frame fit, which prepares a proposal for an independent synthetic archived rig.

## Reproduce

Run from the repository root at this report's commit. The focus tests here use a compact graph with the same capture, custody, satellite output and replay services. The performance profile keeps the graph, fixture, and settings used at the pinned measurement revision. Run each performance arm in a fresh test process so its sampled RSS starts from its own fixture. Each arm writes JSON with the UTC lineage, exact raw checksums, timestamps, resource deltas, and contention intervals.

```bash
export TMPDIR=/tmp/s1395
export MSBUILDDISABLENODEREUSE=1
export DOCKER_HOST=unix:///tmp/hvo-no-docker.sock
mkdir -p "$TMPDIR"
chmod 0700 "$TMPDIR"
export HVO_SATELLITE_CADENCE_EVIDENCE_DIR="$PWD/TestResults/satellite-1395-contention"
mkdir -p "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR"
test "$(dotnet --version)" = 10.0.402
project=tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj

flock --close /tmp/hvo-heavy-gate.lock dotnet build HVO.SkyMonitor.v9.slnx -c Release -p:TreatWarningsAsErrors=true
flock --close /tmp/hvo-heavy-gate.lock dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Unit&FullyQualifiedName~SatelliteCadenceContentionTests' \
  --results-directory "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR" --logger 'trx;LogFileName=unit.trx'
for arm in W1Baseline W1Satellite W1Contention W0Overload; do
  flock --close /tmp/hvo-heavy-gate.lock dotnet test "$project" -c Release --no-build \
    --filter "TestCategory=Performance&FullyQualifiedName~SatelliteCadenceContentionPerformanceTests.$arm" \
    --results-directory "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR" --logger "trx;LogFileName=$arm.trx"
done
flock --close /tmp/hvo-heavy-gate.lock dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Unit&FullyQualifiedName~ConnectionPoolClearContractTests' \
  --results-directory "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR" --logger 'trx;LogFileName=pool-contract.trx'
flock --close /tmp/hvo-heavy-gate.lock dotnet run \
  --project scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj -c Release
mapfile -t sources < <(git diff --name-only 90b8136163a5ea0b80aeb75af94a949cc95dfed1 HEAD -- '*.cs')
flock --close /tmp/hvo-heavy-gate.lock dotnet format HVO.SkyMonitor.v9.slnx \
  --no-restore --verify-no-changes --include "${sources[@]}"
git diff --check 90b8136163a5ea0b80aeb75af94a949cc95dfed1 HEAD
```

## Fault and recovery evidence

| AC 8 case | Assertion and observed outcome |
| --- | --- |
| Cold startup and activation | The real refresh client was held mid-request. The first capture still published `Unavailable / NoActiveSnapshot` with zero tracks and zero satellite segments. The held response then supplied the retained CSV fixture with SHA-256 `c19cbac50c2885ab87c50456d6597dd55a6a7efc1bd8ec98bfa21e1c586b6d5b`. The next frame used the newly installed manifest and returned one predicted track. Its 64 × 48 raster cannot fit the mandatory legend, so the status was `Complete / PresentationWithheld:None` with an empty drawable payload. The earlier capture retained its original unavailable status and both raw checksums matched. |
| Dependency isolation and contention | The tests held refresh transport, a real planner's search entry, or the optical alignment workflow's archive read until a live result had published. The timed arm also ran the real pass searches and full fit and checked that each contention activity overlapped a live publication interval. A recorded response at the HTTP transport boundary kept the workload independent of the external provider. HTTP 429 left the last known good orbital manifest installed and became visible in the operator read model. The retention sweep reclaimed a seeded, two-day-old interrupted satellite work directory. |
| Cancellation and runtime restart | A shared cancellation token stopped a shutter, the interrupted frame's satellite snapshot read, a future-pass search and the full fit's pending archive read. The shutter timer count reached zero. The interrupted prediction published no outputs or overlay and the raw staging file remained. The planner accepted a new search. A fresh runtime reopened the SQLite and staged raw evidence and an independently restored exact-version object-store fixture. It reclaimed the original execution as attempt 2 after 121 logical seconds, admitted the next sequence, and reopened 3/3 raw artifacts with unchanged SHA-256 identities. Archived replay reproduced the first frame's satellite output checksums and read the retained snapshot identity. |
| Sustained overload | The fast case admitted seven captures with the optional consumer paused. Two queued and five recorded `abandoned / optional-pressure`, each with no causal assessment. The resumed eighth capture was admitted and dispatched. All eight raw artifacts reopened. The wall-clock arm held dispatch from the first through the eighth arrival, then exercised normal dispatch and detection as capture continued. |
| Pressure recovery defect | The regression first failed on the unchanged production base. After the worker processed both queued captures, the eighth capture still recorded `optional-pressure`. The pressure check treated the two completed predecessor frames as outstanding work. The guard now excludes at most two finished history frames from optional count and age while counting their bytes, older history, candidate holds and quarantined work. Startup before the worker creates its schema still applies the ordinary admission limits. |

The restart case recreates the runtime and the exact-version adapter over disk evidence. The stock Silo service and physical power-loss evidence use their own qualification routes.

The cold and overload cases observed `RawCaptureIngress` event `2057` with reason `optional-pressure` when the optional lane degraded. The overload assertions read that reason from the durable dispatch row and check the raw artifacts and the absence of a causal assessment for each abandoned capture. Restart checks the re-leased execution, its attempt count, the original persisted status, and the exact replay output checksums. The performance rows use capture IDs to link the local stages and report aggregate queue counts, bytes, and age through local readback.

### Fault mutations

In a scratch checkout, make one substitution at a time, rebuild and select the named Unit method with `FullyQualifiedName~SatelliteCadenceContentionTests.<method>` and `TestCategory=Unit`. Require one failing TRX row with the stated assertion, then restore the source before the next build. Use the same SDK, environment, and heavy-gate lock as above.

| Scratch change | Focused method | Expected failure |
| --- | --- | --- |
| In `SqliteRawCaptureJournal.IsOptionalAtHardLimitAsync`, replace `count + 1 > _distributionOptions.OptionalMaximumPendingCount` with `false`. | `SlowTransientConsumerBoundsBacklogAndPreservesEveryRawAndExplicitMiss` | The third dispatch is pending where the test requires `optional-pressure`. |
| In `CaptureSatelliteProducts`, change `status.Status` to `Complete` when its reason is `NoActiveSnapshot`, before building the layer payload. | `ColdFramePublishesUnavailableWhileRefreshIsHeldAndFreshFrameUsesInstalledSnapshot` | The cold capture reports `Complete` where the test requires `Unavailable`. |
| In the `context.IsReplayExecution` branch of `CaptureSatelliteTracksProcessingStep`, insert `await snapshots.ReadCurrentAsync(cancellationToken).ConfigureAwait(false)` before reading the frozen inputs. | `CancelledShutterPredictionAndPlanningLeaveRawAndFrozenStatusRestartReadable` | The snapshot probe rejects a current-snapshot read during archived replay. |
| Inject `OrbitalElementsRefreshJob` into `CaptureSatelliteTracksProcessingStep` and await its `ExecuteAsync` with `OrbitalAttemptTrigger.Scheduled` and the exposure start before reading the current snapshot. | `ColdFramePublishesUnavailableWhileRefreshIsHeldAndFreshFrameUsesInstalledSnapshot` | The held refresh prevents publishing a cold result and the test cancels. |

## Measured x64 results

Each arm delivered ten raw buffers and supplied seven scored deadlines. The cutoff is the earlier of five seconds and the next actual arrival. Required-result time runs through the exact raw read, local overlay, causal extraction and, when needed, causal association. The displayed overlay time includes its local read. A late or incomplete outcome counts as a miss.

| Arm | Completed-image gaps (ms) | Overlay p50 / p95 / max (ms) | Complete results (n) | Required p50 / p95 / max (ms) | Deadline misses | Drain (ms) |
| --- | --- | --- | ---: | --- | ---: | ---: |
| w1-baseline | 4,769.1–5,007.1 | 2,335.1 / 2,588.9 / 2,588.9 | 7 | 2,335.1 / 2,588.9 / 2,588.9 | 0/7 | 1,886.8 |
| w1-satellite | 4,836.6–5,023.5 | 2,100.6 / 2,307.2 / 2,307.2 | 7 | 2,100.6 / 2,309.4 / 2,309.4 | 0/7 | 2,079.4 |
| w1-contention | 4,868.3–5,015.9 | 2,086.0 / 2,617.2 / 2,617.2 | 7 | 2,086.0 / 2,635.3 / 2,635.3 | 0/7 | 1,983.6 |
| w0-overload | 4,857.3–5,002.1 | 1,284.8 / 1,450.3 / 1,450.3 | 0 | — / — / — | 7/7 | 1,295.4 |

| Arm | Shutter (ms) | Reported readout (ms) | Max start slip (ms) | Arrivals/s |
| --- | --- | --- | ---: | ---: |
| w1-baseline | 750.0–750.0 | 66.7–324.4 | 24.9 | 0.202 |
| w1-satellite | 750.0–750.0 | 60.4–239.6 | 17.6 | 0.201 |
| w1-contention | 750.0–750.0 | 60.3–218.3 | 16.4 | 0.201 |
| w0-overload | 750.0–750.0 | 1.3–80.0 | 16.1 | 0.201 |

Times below are milliseconds after the module returned the current frame, except the queue column, which starts after admission. An em dash denotes an unavailable product or a stage the configuration omitted.

| Arm | Exposure | Next buffer | Raw admission | Exact raw | Std queue | Overlay | Detector | Association | Required result | Miss |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |
| w1-baseline | 3 | 4,894.6 | 60.0 | 526.3 | 279.5 | 2,588.9 | 2,201.9 | — | 2,588.9 | no |
| w1-baseline | 4 | 5,007.1 | 57.8 | 522.7 | 302.8 | 2,453.3 | 1,948.6 | — | 2,453.3 | no |
| w1-baseline | 5 | 4,991.4 | 69.9 | 495.2 | 261.8 | 2,350.9 | 1,845.1 | — | 2,350.9 | no |
| w1-baseline | 6 | 5,001.0 | 62.8 | 512.2 | 286.9 | 2,335.1 | 1,988.5 | — | 2,335.1 | no |
| w1-baseline | 7 | 4,986.7 | 54.1 | 464.8 | 261.1 | 2,303.1 | 1,954.0 | — | 2,303.1 | no |
| w1-baseline | 8 | 4,981.9 | 53.9 | 485.8 | 258.3 | 2,313.5 | 1,953.6 | — | 2,313.5 | no |
| w1-baseline | 9 | 4,985.2 | 49.0 | 401.1 | 225.7 | 1,799.2 | 1,515.7 | — | 1,799.2 | no |
| w1-satellite | 3 | 4,932.9 | 43.8 | 288.9 | 213.2 | 2,277.9 | 1,719.7 | 2,081.9 | 2,277.9 | no |
| w1-satellite | 4 | 5,023.5 | 42.1 | 263.6 | 201.8 | 2,204.6 | 1,314.0 | 2,175.2 | 2,204.6 | no |
| w1-satellite | 5 | 4,947.7 | 47.3 | 297.0 | 220.3 | 2,307.2 | 1,298.9 | 2,309.4 | 2,309.4 | no |
| w1-satellite | 6 | 4,996.0 | 45.1 | 250.2 | 184.9 | 2,100.6 | 1,220.6 | 2,077.9 | 2,100.6 | no |
| w1-satellite | 7 | 4,991.0 | 46.9 | 277.0 | 206.1 | 2,057.4 | 1,088.0 | 2,046.5 | 2,057.4 | no |
| w1-satellite | 8 | 5,008.9 | 45.5 | 254.8 | 191.5 | 1,938.7 | 1,094.1 | 1,749.4 | 1,938.7 | no |
| w1-satellite | 9 | 4,990.7 | 45.0 | 270.3 | 201.4 | 2,056.6 | 1,194.6 | 2,051.0 | 2,056.6 | no |
| w1-contention | 3 | 4,932.8 | 54.2 | 395.7 | 291.7 | 2,617.2 | 1,559.4 | 2,635.3 | 2,635.3 | no |
| w1-contention | 4 | 5,008.1 | 44.6 | 297.8 | 232.3 | 2,105.7 | 1,209.6 | 2,065.2 | 2,105.7 | no |
| w1-contention | 5 | 4,985.6 | 51.8 | 301.6 | 225.4 | 2,086.0 | 1,201.5 | 2,058.7 | 2,086.0 | no |
| w1-contention | 6 | 5,003.7 | 40.2 | 261.2 | 198.3 | 1,905.3 | 1,115.7 | 1,873.1 | 1,905.3 | no |
| w1-contention | 7 | 4,995.9 | 36.3 | 281.7 | 222.1 | 1,899.7 | 1,091.5 | 1,898.6 | 1,899.7 | no |
| w1-contention | 8 | 5,002.5 | 43.9 | 298.8 | 237.6 | 2,027.9 | 1,060.3 | 2,016.7 | 2,027.9 | no |
| w1-contention | 9 | 5,015.9 | 56.9 | 367.3 | 286.6 | 2,408.7 | 1,439.9 | 2,350.8 | 2,408.7 | no |
| w0-overload | 3 | 5,002.1 | 43.9 | 166.0 | 119.5 | 1,392.2 | — | — | optional-pressure | yes |
| w0-overload | 4 | 4,999.4 | 56.0 | 188.0 | 129.0 | 1,450.3 | — | — | optional-pressure | yes |
| w0-overload | 5 | 4,991.1 | 31.1 | 180.1 | 143.2 | 1,295.7 | — | — | optional-pressure | yes |
| w0-overload | 6 | 4,999.1 | 31.0 | 140.7 | 105.0 | 1,254.4 | — | — | optional-pressure | yes |
| w0-overload | 7 | 4,999.7 | 30.7 | 143.4 | 108.0 | 1,260.6 | — | — | optional-pressure | yes |
| w0-overload | 8 | 4,999.9 | 32.1 | 152.0 | 114.8 | 1,284.8 | — | — | optional-pressure | yes |
| w0-overload | 9 | 5,001.0 | 29.6 | 143.4 | 107.1 | 1,276.3 | 162.9 | — | detector-incomplete | yes |

### Resource measurements

RSS is sampled within each test process. Allocations are cumulative managed allocation deltas. Disk and syscall columns come from the test process's Linux I/O counters. The local-store totals include versioned data and journal objects. Lane bytes describe logical references, except raw ingress staging and the association journal's actual payload and pin bytes.

| Arm | CPU (s) | Managed allocations (GiB) | RSS start → peak (MiB) | Versions / MiB | Disk read / write (MiB) | Read / write syscalls | Queue samples |
| --- | ---: | ---: | --- | --- | --- | --- | ---: |
| w1-baseline | 31.95 | 3.399 | 238.0 → 707.2 | 467 / 69.4 | 0.0 / 739.8 | 154,962 / 108,484 | 232 |
| w1-satellite | 29.44 | 3.933 | 255.7 → 756.6 | 607 / 70.3 | 0.0 / 840.5 | 196,113 / 138,742 | 234 |
| w1-contention | 31.29 | 4.744 | 260.4 → 879.4 | 607 / 70.3 | 0.0 / 848.4 | 200,488 / 140,967 | 234 |
| w0-overload | 13.23 | 0.453 | 247.6 → 338.1 | 523 / 2.7 | 0.0 / 369.7 | 147,461 / 110,599 | 231 |

| Arm | Raw ingress | Standard lane | Transient dispatch | Transient incl. retained work | Causal association | Retained transient at drain |
| --- | --- | --- | --- | --- | --- | ---: |
| w1-baseline | 1 / 4,731,153 / 582.9 | 1 / 4,708,352 / 2,725.0 | 1 / 4,708,352 / 479.4 | 10 / 47,083,520 / 34,504.1 | 0 / 0 / 0.0 | 10 |
| w1-satellite | 1 / 4,731,152 / 314.9 | 1 / 4,708,352 / 2,583.6 | 1 / 4,708,352 / 462.3 | 10 / 47,083,520 / 35,117.4 | 1 / 15,729 / 895.0 | 10 |
| w1-contention | 1 / 4,731,153 / 336.7 | 1 / 4,708,352 / 2,602.7 | 1 / 4,708,352 / 469.7 | 10 / 47,083,520 / 35,291.0 | 1 / 15,729 / 933.7 | 10 |
| w0-overload | 1 / 28,889 / 305.3 | 1 / 6,144 / 2,157.6 | 2 / 12,288 / 34,720.3 | 3 / 18,432 / 34,720.3 | 0 / 0 / 0.0 | 2 |

Each lane cell is maximum sampled count, bytes and oldest work age in ms. The last column includes causal predecessors and unfinished centered work. The standard lane, transient dispatch queue and causal association queue had drained at the readback boundary.

### Concurrent work

| Job | Runs | Wall time (ms) | Observed result |
| --- | ---: | --- | --- |
| refresh | 1 | 15,888.5–15,888.5 | orbital.provider-http-429: provider returned HTTP 429; refresh is halted provider-wide until an operator resumes it |
| planning | 9 | 34.1–244.6 | Six objects and 10 passes per search. 22985–23013 evaluations per search. |
| notice | 9 | 6.9–73.4 | orbital.definition-missing / orbital.definition-missing/429 |
| retention | 9 | 25.2–389.2 | expiry-held |
| full-fit | 1 | 2,555.9–2,555.9 | Accepted/823798b4fc7e0a7a3029e5a366d800d2f5ac3c3ab5aab8c1b65d31655e9c3efa |

### Immutable input identities

| Input | SHA-256 |
| --- | --- |
| Installed orbital manifest | `395FF1326832CC464C15A88CC72636B2C81126F8D041A4EF0903599CF78A0A5D` |
| Earth orientation | `A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B` |
| Leap seconds | `DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433` |
| Virtual transient scene | `7E5E27EF4C76942FA7C8ED65C78F3DED6E4D4E70FAD69E9C7B5F806B4D3665D4` |
| Full alignment fit star catalog | `A4344477EF98AC7555435CBA3DFD05A6A10F7436C325FC8A11C281438FF27C59` |
| w1-baseline configured optics | `B6A43388CD9FEAC8AB46C0299D7E4C26B22BFA01041ED53852DE5A43533E5145` |
| w1-baseline requested profile | `E98C2703978C1BA572194519EFE4ABCE40CDBE1533919EB27C7F84006A62A124` |
| w1-satellite configured optics | `B6A43388CD9FEAC8AB46C0299D7E4C26B22BFA01041ED53852DE5A43533E5145` |
| w1-satellite requested profile | `624216E21E9BBE586CD48B99AFF562C2E276D5CE5D9FF7C8DE2CF435C3FEE59A` |
| w1-contention configured optics | `B6A43388CD9FEAC8AB46C0299D7E4C26B22BFA01041ED53852DE5A43533E5145` |
| w1-contention requested profile | `624216E21E9BBE586CD48B99AFF562C2E276D5CE5D9FF7C8DE2CF435C3FEE59A` |
| w0-overload configured optics | `C902FBDC8C2739406A2A2FFA92A2EEAA37BB0915006722ACB9E3E4B80AF6EE7C` |
| w0-overload requested profile | `54BEDD5080D8B80F0FF1C3EBDF44EB1A6AFBCB64B7C847D3193171BF15F8BE64` |

The W1 arms had identical raw SHA-256 values at 10/10 corresponding ordinals. All 40 exact raw artifacts reopened and matched their original payload and descriptor identities. The JSON files retain this lineage per frame.

The contended W1 run added 0.326 s to the observed maximum, 1.85 s of process CPU, 0.811 GiB of allocations and 122.8 MiB of peak RSS relative to quiet W1 satellite processing. All seven results stayed within budget. Each arm is one run, so the differences describe the observed workload rather than a statistical estimate of steady-state overhead.

During W0 overload, exposures 3–8 recorded `optional-pressure` and preserved raw data. Dispatch resumed for exposures 9 and 10. The gap in detector history and the compact raster still left their required live results incomplete. The peak dispatch queue was two frames and 12,288 payload bytes. The additional retained context shown in the resource table is reported separately from waiting dispatches.

## Candidate validation

This durable recovery change is HIGH risk with tier C local validation. `scripts/ci:classify` selected `mode=full`, `cameraagent=true`, `complete=false`, `deployment=false`, and `docs_fast_path=false` for the `development/v1` review range. The target profile uses Development v1 Preflight and Build and Unit. The repository's Release and Debug builds use `HVO.SkyMonitor.v9.slnx` and SDK 10.0.402.

| Local check | Result |
| --- | --- |
| Tool and package restore, solution builds, package audit | Release and Debug passed with zero warnings and zero errors. The package audit found zero vulnerabilities and zero exact deprecated package occurrences. |
| Docker-disabled focused Unit | 3 passed, 0 failed, 0 skipped in 11.18 s. |
| Cadence Performance | 4 passed, 0 failed, 0 skipped. The reported deadline misses describe the workload outcomes checked by these tests. |
| `ConnectionPoolClearContractTests` and TRX | 4 passed, 0 failed, 0 skipped. Each of the combined 11 focused Unit, Performance and connection-pool rows had a distinct `testId` and exactly one definition. |
| Category audit | 18,611 discovered cases, including 17,461 Unit and 813 Integration. The audit exited zero. |
| Mutation controls | Four builds succeeded with one intended assertion failure each. The clean Release build and three focused Unit cases passed after source restoration. |
| Solution Integration with coverage | 813 passed, 0 failed, 0 skipped, including 58 acceptance and seven architecture and publish cases. |
| CameraAgent component coverage | The five selected CameraAgent reports cleared the component floors at 91.33% line and 78.42% branch. `SqliteRawCaptureJournal` reached 97.15% line and 83.77% branch. `SqliteTransientRuntimeStore` reached 93.69% line and 77.85% branch. |
| Development v1 per-file coverage | All 27 floors passed on the local Unit reports merged with the assembly scope selected by `scripts/coverage:development-v1 --settings`. The unrestricted local reports also include the ReleaseTool sources, which are outside the v1 profile's source roots. |
| Format and repository guards | Scoped `dotnet format` passed for all six changed C# files. Whitespace, shell syntax, CI classification, coordination and PR review tool checks passed. The changelog check validated 58 fragments. |

The initial Docker-disabled solution Unit run selected 17,461 cases. It recorded 17,208 passes, 249 skips, and four timing failures. The isolated architecture Unit rerun passed 41 of 41, including both process-cleanup cases. Both centered-registration rows passed on their isolated rerun. The three new cases passed under coverage in 6.02 seconds of summed test execution.

## Scope boundary

This x64 result covers the declared local fixture. The installed stock Silo run missed five of five deadlines in each W1 and W2 satellite arm. The integrated five-second adoption decision and representative orbital coverage remain open under #1395. The deterministic W1/W2/W6 work belongs to Slice 1, the held-out accuracy work to #530, and physical Raspberry Pi 5 qualification to #1171. [Slice 1](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7267285595) · [Installed stock Silo run](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7270971044) · [#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530) · [#1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171)
