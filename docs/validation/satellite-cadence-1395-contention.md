# Satellite cadence under contention for #1395

Slice 3 exercises AC 8 on Linux x64 through the VirtualSky camera, durable CameraAgent raw admission, the live standard and Edge transient lanes, and the local presentation reader. The required five-second result is specific to the capture that just completed. The centered result has its own later deadline under #1918. [Original acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) · [Orbital refresh handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-6301178038) · [Slice 3 assignment](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7285260336)

AC 8, verbatim:

> Exercise refresh, pass planning, notices and ordinary storage/retention contention alongside capture. Network acquisition, future-pass searches and full calibration fitting are not synchronous frame dependencies, but their resource contention still counts. Test startup, cancellation, restart and overload; preserve raw evidence and bound queues. A missed/unavailable/incomplete result is explicit, not a fabricated complete overlay or a changed cadence hidden in the benchmark.

“Notices” means the [#1398 local space-weather product](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1398), as specified in the [#1391 index](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391) and the [#1398 handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-6280346367) and [preparation manifest](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-6289420943), not an orbital-status read.

## Workload manifest

- The original report and measured delta are in `72a315f31c1318df2cf51fb729c8df20cf1ba120`, a direct child of `7c7e6c33cde382dd681e28c499ab294040e36d0e` (merge base `90b8136163a5ea0b80aeb75af94a949cc95dfed1`). All arms use identical code; baseline disables the satellite nodes and association. The JSON assembly `source` identifies the parent because measurement precedes the single code-and-evidence commit. The exact measured C# inputs are pinned independently: the sorted base-to-candidate `sha256sum` listing has SHA-256 `47a406e9dba0e601665fce5336e86d43b4b61ed7cc27df71606da960f8eeffc7` (command below).
- Ubuntu 24.04.5 LTS, Linux 6.8.0-151-generic, x64, Intel Core i9-14900K with 16 visible logical CPUs and 23 GiB RAM. .NET SDK 10.0.402, runtime 10.0.15, Release, workstation GC. Native in-process CameraAgent services use SQLite and raw/Silo staging on ext4 and a versioned local object-store fixture.
- W1 uses the canonical Virtual ASI174 full-frame sensor in `virtual-asi174.full.json` (1936 × 1216 Mono16, 12 meaningful bits, right-aligned little-endian samples, 3,872-byte stride, 4,708,352 bytes per frame). Its source profile SHA-256 is `970a1bafacd4f5cb1c1c554e38b2b2d1bef6acc512397ebdab3a7ab079dffa24`. W0 uses a 64 × 48 Mono16 synthetic variant (128-byte stride, 6,144 bytes, explicit stored-container black/white levels 0/65,535), with a 180° equidistant fisheye and a 23-pixel image-circle radius. Both use the captured rig's configured optics and calibration pass-through, and a one-frame trailing combine for preview lineage. The scene has seed 2025, gain 1, controlled night, a fixed celestial epoch, and a 16-star limit. The synthetic ISS brightness track uses magnitude −6, a 0.3° width, and 32 time draws. Its fixed scene sequence begins on 2026-10-20 at 13:03:40 UTC. The live prediction uses the real reported shutter time and capture-time rig.
- Initial storage and lane backlog are empty. The warmed local orbital snapshot derives from the retained six-record #529 fixture. The live query selects one catalog object (ISS), one record and one track, with a 256-sample, 4,096-evaluation, 500 ms engine budget. The six-hour planning searches request all six fixture objects through the stock planner and its bounded search engine. The Edge detector uses the shipped causal extraction and 32-candidate limit. The causal association journal holds at most 16 pending jobs with a 15-second lifetime and a two-second execution budget. This fixture gives the star mask a magnitude cutoff of −30 so the background sources share compatible masks.
- One camera starts ten real 750 ms simulated exposures at fixed, monotonic five-second targets. Scheduling remains anchored to the start of the run even if work falls behind. The first two exposures warm prior-frame context. Exposures 3–9 are scored against the earlier of their next completed buffer and the nominal five-second deadline. Exposure 10 supplies the last real cutoff. The observer samples active durable lane counts, reference bytes, oldest age and RSS every 200 ms. Guard limits are 30 s of drain after the final buffer and 2.5 GiB absolute sampled RSS. The sample count supports nearest-rank p50/p95 and maximum reporting. With seven samples p95 equals the observed maximum.
- W1 contention starts an orbital refresh before the first completed buffer; after buffer 4 the gated HTTP call returns 429. After each of buffers 1–9, the stock planner, orbital status reader and Silo retention worker run. One independent full alignment fit starts after buffer 3 (three archived centroid sets and one held-out set; proposal only). The timed orbital path does **not** parse, validate or install a new snapshot. The successful cold-activation Unit test installs the fixture between two sequential captures.
- The same in-process CameraAgent service provider resolves the production SWPC HTTP client, refresh job, SQLite store, parser and notice operations. Only the HTTP transport serves fixture bytes: the original watch in `s08-watch-replacement-and-escalation.json` step 1 and the four core bodies from `swpc-v1/capture-20261019T1857Z`. No external network or per-frame poller. The scheduled job runs after buffers 1 and 3, acknowledgement after 4, expiry readback after 6. Only these async calls replay fixture UTC (23:56, 23:59, 23:59:30 on October 20, then 00:00 on October 21, 2026); elapsed time, capture UTC, provider spacing and jitter policy are not shortened. The two ticks are 180 fixture seconds apart: alerts are due twice; scales, Kp and 3-day forecast are due only on the first tick. Expiry is a real time-dependent local projection, not a deletion or a fabricated write.
- W0 caps optional dispatch at two and holds its consumer through buffer 6; raw and standard processing continue. Releasing at 6 rather than the parent’s 8 leaves three consecutive post-gap frames and a real next arrival against which to score detector recovery. W1 caps optional dispatch at 128.
- The release test uses durable local processing nodes for projected scene, preview, scene and environment layers, overlay manifest, prediction and satellite layer. The readiness readback includes exact raw checksum, the committed local presentation, causal extraction, and a capture-bound assessment when there is a candidate. Raw evidence read and SQLite commit latencies are inside the measured interval. W1 satellite arms supply the retained-pose service with 32 synthetic centroids per exact capture, a one-millisecond clock bound and a fitted uncertainty envelope. The real detector and association consume the production raw and prediction artifacts. This capture-bound pose is separate from the background multi-frame fit, which prepares a proposal for an independent synthetic archived rig.

## Reproduce

Run from the repository root at the pinned measurement revision. The focus tests use a compact graph with the same capture, custody, satellite output and replay services. The performance profile keeps the graph, fixture, and settings used at the pinned measurement revision. Run each performance arm in a fresh test process so its sampled RSS starts from its own fixture. Each arm writes JSON with the UTC lineage, exact raw checksums, timestamps, resource deltas, and contention intervals.

```bash
export TMPDIR=/tmp/h1
export MSBUILDDISABLENODEREUSE=1
unset DOCKER_HOST  # Set only on Unit invocations.
mkdir -p "$TMPDIR"
chmod 0700 "$TMPDIR"
export HVO_SATELLITE_CADENCE_EVIDENCE_DIR="$PWD/TestResults/satellite-1395-contention"
mkdir -p "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR"
test "$(dotnet --version)" = 10.0.402
project=tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj

flock --close /tmp/hvo-heavy-gate.lock dotnet build HVO.SkyMonitor.v9.slnx -c Release -p:TreatWarningsAsErrors=true
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock flock --close /tmp/hvo-heavy-gate.lock dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Unit&(FullyQualifiedName~SatelliteCadenceContentionTests|FullyQualifiedName~TransientLanePressureTests)' \
  --results-directory "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR" --logger 'trx;LogFileName=unit.trx'
for arm in W1Baseline W1Satellite W1Contention W0Overload; do
  flock --close /tmp/hvo-heavy-gate.lock dotnet test "$project" -c Release --no-build \
    --filter "TestCategory=Performance&FullyQualifiedName~SatelliteCadenceContentionPerformanceTests.$arm" \
    --results-directory "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR" --logger "trx;LogFileName=$arm.trx"
done
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock flock --close /tmp/hvo-heavy-gate.lock dotnet test "$project" -c Release --no-build \
  --filter 'TestCategory=Unit&FullyQualifiedName~ConnectionPoolClearContractTests' \
  --results-directory "$HVO_SATELLITE_CADENCE_EVIDENCE_DIR" --logger 'trx;LogFileName=pool-contract.trx'
flock --close /tmp/hvo-heavy-gate.lock dotnet run \
  --project scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj -c Release
mapfile -t sources < <(git diff --name-only 90b8136163a5ea0b80aeb75af94a949cc95dfed1 HEAD -- '*.cs')
flock --close /tmp/hvo-heavy-gate.lock dotnet format HVO.SkyMonitor.v9.slnx \
  --no-restore --verify-no-changes --include "${sources[@]}"
printf '%s\n' "${sources[@]}" | LC_ALL=C sort | xargs -d '\n' sha256sum | sha256sum
git diff --check 90b8136163a5ea0b80aeb75af94a949cc95dfed1 HEAD
```

## Fault and recovery evidence

| AC 8 case | Assertion and observed outcome |
| --- | --- |
| Cold startup and activation | The real refresh client was held mid-request. The first capture still published `Unavailable / NoActiveSnapshot` with zero tracks and zero satellite segments. The held response then supplied the retained CSV fixture with SHA-256 `c19cbac50c2885ab87c50456d6597dd55a6a7efc1bd8ec98bfa21e1c586b6d5b`. The next frame used the newly installed manifest and returned one predicted track. Its 64 × 48 raster cannot fit the mandatory legend, so the status was `Complete / PresentationWithheld:None` with an empty drawable payload. The earlier capture retained its original unavailable status and both raw checksums matched. |
| Dependency isolation and contention | The tests held refresh transport, a real planner's search entry, or the optical alignment workflow's archive read until a live result had published. The timed arm also ran the real pass searches and full fit and checked that each contention activity overlapped a live publication interval. A recorded response at the HTTP transport boundary kept the workload independent of the external provider. HTTP 429 left the last known good orbital manifest installed and became visible in the operator read model. The retention sweep reclaimed a seeded, two-day-old interrupted satellite work directory. |
| Cancellation and runtime restart | A shared cancellation token stopped a shutter, the interrupted frame's satellite snapshot read, a future-pass search and the full fit's pending archive read. The shutter timer count reached zero. The interrupted prediction published no outputs or overlay and the raw staging file remained. The planner accepted a new search. A fresh runtime reopened the SQLite and staged raw evidence and an independently restored exact-version object-store fixture. It reclaimed the original execution as attempt 2 after 121 logical seconds, admitted the next sequence, and reopened 3/3 raw artifacts with unchanged SHA-256 identities. Archived replay reproduced the first frame's satellite output checksums and read the retained snapshot identity. |
| Sustained overload | In the deterministic case two of seven captures queued; the other five retained exact raw evidence and `abandoned / optional-pressure` without assessments. After the queue drained, the eighth capture staged without re-latching pressure; the ninth was admitted **before** processing the eighth. Both dispatched, and all nine raw artifacts reopened. The wall-clock arm measures an independent overload and detector recovery below. |
| Pressure and custody | With two processed frames retained, the optional lane admits, stages and reserves two candidates for the next capture after 25 idle hours. The required lane does the same after 169 idle hours. The most recent two history frames contribute to required count and to held bytes in either lane. Their timestamps remain in durable custody. Lane pressure uses the age of dispatches, waiting stages and unreleased candidates, and still charges history beyond those two frames. Unit tests also enforce a 200-byte cap with two 100-byte sources and charge a dispatch only once when the same capture has been staged. |
| Optional dispatch quarantine | A quarantined transient dispatch causes new optional transient work to be recorded as `abandoned / optional-pressure`, even when count, bytes and age are below their limits. Raw capture and standard processing continue. This applies even before the transient worker tables exist. |

The restart case recreates the runtime and the exact-version adapter over disk evidence. The stock Silo service and physical power-loss evidence use their own qualification routes.

The cold and overload cases observed `RawCaptureIngress` event `2057` with reason `optional-pressure` when the optional lane degraded. The overload assertions read that reason from the durable dispatch row and check the raw artifacts and the absence of a causal assessment for each abandoned capture. Restart checks the re-leased execution, its attempt count, the original persisted status, and the exact replay output checksums. The performance rows use capture IDs to link the local stages and report aggregate queue counts, bytes, and age through local readback.

### Parent fault controls

The parent recorded these four controls. To reproduce, make one substitution at a time, rebuild and select the named Unit method with `FullyQualifiedName~SatelliteCadenceContentionTests.<method>` and `TestCategory=Unit`. Require one failing TRX row with the stated assertion, then restore the source before the next build. Use the same SDK, environment, and heavy-gate lock as above.

| Scratch change | Focused method | Expected failure |
| --- | --- | --- |
| In `SqliteRawCaptureJournal.IsOptionalAtHardLimitAsync`, replace `count + 1 > _distributionOptions.OptionalMaximumPendingCount` with `false`. | `SlowTransientConsumerBoundsBacklogAndPreservesEveryRawAndExplicitMiss` | The third dispatch is pending where the test requires `optional-pressure`. |
| In `CaptureSatelliteProducts`, change `status.Status` to `Complete` when its reason is `NoActiveSnapshot`, before building the layer payload. | `ColdFramePublishesUnavailableWhileRefreshIsHeldAndFreshFrameUsesInstalledSnapshot` | The cold capture reports `Complete` where the test requires `Unavailable`. |
| In the `context.IsReplayExecution` branch of `CaptureSatelliteTracksProcessingStep`, insert `await snapshots.ReadCurrentAsync(cancellationToken).ConfigureAwait(false)` before reading the frozen inputs. | `CancelledShutterPredictionAndPlanningLeaveRawAndFrozenStatusRestartReadable` | The snapshot probe rejects a current-snapshot read during archived replay. |
| Inject `OrbitalElementsRefreshJob` into `CaptureSatelliteTracksProcessingStep` and await its `ExecuteAsync` with `OrbitalAttemptTrigger.Scheduled` and the exposure start before reading the current snapshot. | `ColdFramePublishesUnavailableWhileRefreshIsHeldAndFreshFrameUsesInstalledSnapshot` | The held refresh prevents publishing a cold result and the test cancels. |

## Measured x64 results

Measured on Linux x64 on 2026-11-30. Ten completed raw buffers per fresh Release process; seven scored intervals, each ending at the earlier of the next actual buffer and five seconds. Required latency includes admission, exact raw readback, committed local presentation, causal extraction and any required association. A late or incomplete result is a miss. At this sample size nearest-rank p95 equals the maximum.

| Arm | Completed-image gap (ms) | Overlay p50 / p95=max (ms) | Complete (n) | Required p50 / p95=max (ms) | Misses | Drain (ms) |
| --- | --- | --- | --- | --- | --- | --- |
| w1-baseline | 4,883.8–5,011.6 | 1,443.5 / 1,505.0 | 7 | 1,443.5 / 1,505.0 | 0/7 | 1,454.3 |
| w1-satellite | 4,885.8–5,010.3 | 1,777.6 / 1,878.8 | 7 | 1,824.8 / 1,921.5 | 0/7 | 1,765.2 |
| w1-contention | 4,888.2–5,013.7 | 1,771.1 / 2,301.7 | 7 | 1,771.1 / 2,308.1 | 0/7 | 1,753.9 |
| w0-overload | 4,885.2–5,006.1 | 1,192.8 / 1,450.6 | 0 | — / — | 7/7 | 15,275.5 |

| Arm | Shutter (ms) | Readout (ms) | Maximum start slip (ms) | Arrivals/s |
| --- | --- | --- | --- | --- |
| w1-baseline | 750.0–750.0 | 53.2–187.2 | 11.8 | 0.201 |
| w1-satellite | 750.0–750.0 | 50.6–182.8 | 8.3 | 0.201 |
| w1-contention | 750.0–750.0 | 50.7–190.9 | 10.1 | 0.201 |
| w0-overload | 750.0–750.0 | 2.1–66.5 | 8.1 | 0.201 |

Scored per-exposure milliseconds from module return, except standard queue wait (from admission). An em dash means the stage was unavailable or not required.

| Arm | Exposure | Next buffer | Raw admission | Exact raw | Std queue | Overlay | Detector | Association | Required result | Miss |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| w1-baseline | 3 | 4,996.8 | 38.2 | 314.7 | 178.2 | 1,505.0 | 1,224.4 | — | 1,505.0 | no |
| w1-baseline | 4 | 5,011.6 | 41.5 | 319.7 | 169.5 | 1,414.9 | 1,211.6 | — | 1,414.9 | no |
| w1-baseline | 5 | 4,981.7 | 36.7 | 310.7 | 175.7 | 1,478.4 | 1,259.2 | — | 1,478.4 | no |
| w1-baseline | 6 | 4,998.3 | 42.5 | 313.1 | 165.7 | 1,443.5 | 1,244.6 | — | 1,443.5 | no |
| w1-baseline | 7 | 5,001.5 | 34.4 | 300.2 | 169.8 | 1,424.8 | 1,199.7 | — | 1,424.8 | no |
| w1-baseline | 8 | 4,999.9 | 41.1 | 302.4 | 169.1 | 1,422.6 | 1,127.4 | — | 1,422.6 | no |
| w1-baseline | 9 | 5,000.0 | 39.4 | 323.3 | 183.9 | 1,450.4 | 1,254.9 | — | 1,450.4 | no |
| w1-satellite | 3 | 4,927.3 | 38.0 | 214.4 | 160.6 | 1,878.8 | 1,412.5 | 1,921.5 | 1,921.5 | no |
| w1-satellite | 4 | 5,005.5 | 37.2 | 218.9 | 167.3 | 1,824.8 | 1,056.7 | 1,811.3 | 1,824.8 | no |
| w1-satellite | 5 | 4,991.0 | 43.4 | 235.6 | 174.6 | 1,825.8 | 1,092.6 | 1,797.0 | 1,825.8 | no |
| w1-satellite | 6 | 5,010.3 | 39.4 | 213.5 | 156.9 | 1,764.6 | 1,037.9 | 1,890.1 | 1,890.1 | no |
| w1-satellite | 7 | 5,000.5 | 38.4 | 219.3 | 167.2 | 1,777.6 | 1,047.3 | 1,753.8 | 1,777.6 | no |
| w1-satellite | 8 | 4,990.5 | 38.0 | 215.2 | 163.2 | 1,719.6 | 978.5 | 1,730.1 | 1,730.1 | no |
| w1-satellite | 9 | 4,995.5 | 38.2 | 228.8 | 170.0 | 1,745.1 | 1,005.1 | 1,711.9 | 1,745.1 | no |
| w1-contention | 3 | 4,922.6 | 41.0 | 318.6 | 262.3 | 2,301.7 | 1,242.0 | 2,308.1 | 2,308.1 | no |
| w1-contention | 4 | 5,013.7 | 43.4 | 243.3 | 182.5 | 1,737.3 | 1,044.4 | 1,547.4 | 1,737.3 | no |
| w1-contention | 5 | 4,988.0 | 35.2 | 234.3 | 182.7 | 1,810.2 | 1,047.2 | 1,803.1 | 1,810.2 | no |
| w1-contention | 6 | 4,996.8 | 42.9 | 261.0 | 189.1 | 1,759.2 | 1,056.8 | 1,762.0 | 1,762.0 | no |
| w1-contention | 7 | 5,013.1 | 37.3 | 233.7 | 183.0 | 1,718.6 | 998.3 | 1,704.0 | 1,718.6 | no |
| w1-contention | 8 | 4,988.1 | 38.9 | 251.4 | 198.6 | 1,821.5 | 1,082.9 | 1,940.1 | 1,940.1 | no |
| w1-contention | 9 | 5,005.8 | 38.4 | 238.0 | 185.8 | 1,771.1 | 1,012.0 | 1,768.1 | 1,771.1 | no |
| w0-overload | 3 | 5,006.1 | 30.5 | 138.2 | 102.8 | 1,169.8 | — | — | optional-pressure | yes |
| w0-overload | 4 | 5,001.7 | 33.4 | 138.1 | 101.3 | 1,186.2 | — | — | optional-pressure | yes |
| w0-overload | 5 | 4,992.8 | 33.4 | 142.6 | 104.8 | 1,212.0 | — | — | optional-pressure | yes |
| w0-overload | 6 | 5,001.3 | 35.0 | 146.0 | 110.6 | 1,206.2 | — | — | optional-pressure | yes |
| w0-overload | 7 | 5,000.8 | 29.9 | 129.9 | 95.7 | 1,184.1 | 149.5 | — | detector-incomplete | yes |
| w0-overload | 8 | 4,996.4 | 34.3 | 133.2 | 96.2 | 1,192.8 | 155.4 | — | detector-incomplete | yes |
| w0-overload | 9 | 5,000.5 | 30.6 | 139.2 | 102.8 | 1,450.6 | 457.0 | 15,885.7 | MissingMeasuredGeometry | yes |

### Resources and backlog

Process CPU, cumulative managed allocations, sampled RSS, versioned local-store traffic and Linux process I/O counters (not whole-device write amplification):

| Arm | CPU (s) | Allocated (GiB) | RSS start → peak (MiB) | Versions / MiB | Disk read / write (MiB) | Read / write syscalls | Queue samples |
| --- | --- | --- | --- | --- | --- | --- | --- |
| w1-baseline | 18.62 | 3.408 | 251.6 → 666.9 | 467 / 69.4 | 0.0 / 740.0 | 156,927 / 108,532 | 233 |
| w1-satellite | 21.65 | 3.896 | 236.4 → 825.8 | 607 / 70.3 | 0.0 / 841.4 | 198,032 / 139,062 | 233 |
| w1-contention | 25.45 | 4.782 | 259.6 → 713.9 | 607 / 70.3 | 0.0 / 852.1 | 206,797 / 142,318 | 234 |
| w0-overload | 12.17 | 0.518 | 252.1 → 337.1 | 539 / 2.7 | 0.0 / 388.8 | 166,949 / 116,456 | 299 |

Maximum sampled count / bytes / oldest age (ms), not necessarily in the same sample. The operations view excludes up to two optional history frames from count/age, not bytes; the last column is the separate durable candidate journal count at readback.

| Arm | Raw ingress | Standard | Transient dispatch | Transient operations | Causal association | Durable transient custody at drain |
| --- | --- | --- | --- | --- | --- | --- |
| w1-baseline | 1 / 4,731,152 / 376.3 | 1 / 4,708,352 / 1,605.6 | 1 / 4,708,352 / 318.3 | 10 / 47,083,520 / 35,227.4 | 0 / 0 / 0.0 | 8 |
| w1-satellite | 1 / 4,731,153 / 179.3 | 1 / 4,708,352 / 2,026.6 | 1 / 4,708,352 / 337.3 | 10 / 47,083,520 / 35,146.5 | 1 / 15,729 / 675.2 | 8 |
| w1-contention | 1 / 4,731,152 / 389.0 | 1 / 4,708,352 / 2,034.6 | 1 / 4,708,352 / 335.0 | 10 / 47,083,520 / 35,428.7 | 1 / 15,729 / 977.4 | 8 |
| w0-overload | 1 / 28,888 / 306.3 | 1 / 6,144 / 1,737.9 | 2 / 12,288 / 24,909.6 | 4 / 24,576 / 24,909.6 | 2 / 34,282 / 15,374.6 | 2 |

All arms drained standard dispatch, transient dispatch and causal association. The nominal 50 s capture window drives `TransientWorkerService.ProcessFrameAsync` (and the association coordinator), **not** the complete steady-state centered-candidate worker loop. There is no ten-minute candidate deadline expiry, centered backlog clearance or time-to-centered-publication claim here; the post-capture drain is limited to 30 s.

### Concurrent work

| Job | Runs | Overlapped a live result | Wall time (ms) | Verified outcome |
| --- | --- | --- | --- | --- |
| orbital-refresh | 1 | 1 | 15,876.8 | Held HTTP 429 and provider-wide halt; installed pointer unchanged. |
| planning | 9 | 9 | 30.5–195.9 | Six objects and ten passes per search; 22,985–23,013 propagation evaluations. |
| orbital-status | 9 | 9 | 6.5–82.6 | Read-only installed manifest/status; `orbital.definition-missing` with and without the 429 halt. Not space-weather notices. |
| retention | 9 | 9 | 22.7–366.0 | All `expiry-held`; an expired, incomplete local intent directory was reclaimed. No completed Silo version expiry/deletion was demonstrated. |
| full-fit | 1 | 1 | 2,210.6 | Accepted one multi-frame proposal with held-out validation; no capture-time fitting or adoption. |
| space-weather-refresh | 1 | 1 | 326.7 | Four recorded HTTP responses; all four products updated. Read back active WATA20/1130. |
| space-weather-notice-update | 1 | 1 | 83.8 | One alerts response; WATA20/1131 active, WATA20/1130 superseded. Scales, Kp and 3-day forecast not due. |
| space-weather-notice-ack | 1 | 1 | 36.8 | One applied operator acknowledgement, then durable active-group readback. |
| space-weather-notice-expiry | 1 | 1 | 6.3 | Same acknowledged watch read back as recent/expired at its UTC boundary. |

The two scheduled SWPC jobs started 9.775 real seconds apart: **2 ticks, 5 offline HTTP requests and 1 update/ack/expiry sequence** within the 50 s nominal window. This is compressed contention, not a production polling rate. The configured base intervals (alerts/scales/Kp/3-day) remain 120/300/900/1,800 s. These are whole-operation times including the asserted local readback; update time is not a standalone SQL write latency.

### Immutable input identities

| Input | SHA-256 |
| --- | --- |
| Installed orbital manifest | `395FF1326832CC464C15A88CC72636B2C81126F8D041A4EF0903599CF78A0A5D` |
| Earth orientation | `A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B` |
| Leap seconds | `DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433` |
| Virtual transient scene | `7E5E27EF4C76942FA7C8ED65C78F3DED6E4D4E70FAD69E9C7B5F806B4D3665D4` |
| Full alignment fit star catalog | `A4344477EF98AC7555435CBA3DFD05A6A10F7436C325FC8A11C281438FF27C59` |
| SWPC fixture manifest | `bd9462eabee9a18f544e70eba201607cc7b4ab7c5dc35dac1efcfd3e63a64bb8` |
| SWPC scenario S08 | `3e6f9ce9d8e4b152fdfa2a0d6f4c99a4abde6acd1fd68d0c8766e6758fc57f52` |
| w1-baseline configured optics | `B6A43388CD9FEAC8AB46C0299D7E4C26B22BFA01041ED53852DE5A43533E5145` |
| w1-baseline requested profile | `E98C2703978C1BA572194519EFE4ABCE40CDBE1533919EB27C7F84006A62A124` |
| w1-satellite configured optics | `B6A43388CD9FEAC8AB46C0299D7E4C26B22BFA01041ED53852DE5A43533E5145` |
| w1-satellite requested profile | `624216E21E9BBE586CD48B99AFF562C2E276D5CE5D9FF7C8DE2CF435C3FEE59A` |
| w1-contention configured optics | `B6A43388CD9FEAC8AB46C0299D7E4C26B22BFA01041ED53852DE5A43533E5145` |
| w1-contention requested profile | `624216E21E9BBE586CD48B99AFF562C2E276D5CE5D9FF7C8DE2CF435C3FEE59A` |
| w0-overload configured optics | `C902FBDC8C2739406A2A2FFA92A2EEAA37BB0915006722ACB9E3E4B80AF6EE7C` |
| w0-overload requested profile | `F88E62AE8DB2C5AC10DD3653F490D1967A6511AA21FFB69CD9F48D8ADBA69DA6` |

The W1 arms had identical raw SHA-256 values at 10/10 corresponding ordinals. All 40 exact raw artifacts reopened and matched their original payload and descriptor identities. The JSON files retain this lineage per frame. Exact measured report digests (timings and capture IDs will differ on reproduction):

| Raw measurement JSON | SHA-256 |
| --- | --- |
| `satellite-cadence-contention-w1-baseline.json` | `bbfa8722f878594823edbc8327030ff3df124f1c706e6cdb693b75bf5bcb64d0` |
| `satellite-cadence-contention-w1-satellite.json` | `befd1427305f96e9e4b0267671527b850a4a40b787308531a9689b086a8dcaf7` |
| `satellite-cadence-contention-w1-contention.json` | `3f007f9391a49dff1e058ff0f1eff8f6b5f40517b66f290261b31e9acc436e55` |
| `satellite-cadence-contention-w0-overload.json` | `a872656be20a8987ba47166d1b4508348561895450366fcc491fc41df23be8b9` |

The quiet and contended W1 satellite maxima were 1.921 and 2.308 s respectively. These are single runs, not a statistical benefit or penalty.

W0 proves bounded admission, explicit overload misses and **detector** recovery, not complete satellite overlays. Exposures 3–6 were abandoned for `optional-pressure`; 7–10 were admitted. After replenishing two predecessors, exposure 9 completed causal extraction in 457.0 ms before the next buffer (5000.5 ms). Exposure 10 also completed detection but has no next-buffer score. The compact raster withheld the legend/layer, the run supplied no measured pose, and candidate assessments returned `MissingMeasuredGeometry`; the association wait is visible in the drain and all seven **combined** deadlines missed. W1, not W0, exercises drawable prediction and measured association.

## Candidate validation

This HIGH-risk durable-state correction targets `development/v1` (Development v1 / Preflight and Build and Unit). This is local AC 8 correction evidence, not protected CI or production qualification. The exact committed-range classifier, merge-tree and whitespace results are recorded in the #1395 handoff.

| Local gate | Delta1 result |
| --- | --- |
| SDK 10.0.402, tool/package restore, Release and Debug solution builds | Passed; zero warnings and zero errors in both configurations. |
| Docker-disabled affected Unit and pool contracts | **4,103 passed, 0 failed, 0 skipped**, in 14 assemblies. Includes all 10 dedicated contention/pressure cases, both operations-policy rows, and 56 pool contract cases (4 in CameraAgent). |
| Four isolated Performance arms | **4 passed, 0 failed, 0 skipped.** Performance-test success means the workload and its checks ran, not that all combined deadlines were met. |
| TRX integrity | **4,107 passing rows = 4,107 distinct test IDs = 4,107 uniquely matched definitions** across the selected Unit and Performance runs. Inner-loop reruns and deliberate mutant failures are not double-counted. |
| Category audit and fixtures | 18,619 discovered: 17,469 Unit, 813 Integration, 281 Manual, 1 Hardware and 55 Performance. Discovery is not an Integration rerun. SWPC fixture verification: 37 files, 28 scenarios, zero problems. |
| Format and repository checks | Scoped format verification passed on all 12 C# files in the full slice; 58 changelog fragments validated. Shell syntax, CI classification, coordination and PR review tool guards passed. Package audit found no vulnerabilities or exact deprecated occurrences. |

The broad run exposed an older test named “required lane” that actually used the optional default. Both configurations now run through the real operations summary: sequences 6 and 7 remain visible as pending for required history, while optional history contributes no waiting identities. Both retain custody. The separate candidate-journal durable backlog query is unchanged.

The Unit selection above was run once per project in `tests/unit-test-projects.json`, excluding `*LogicHost*.Tests` (none in this solution), with the invalid Docker endpoint set **only** for Unit runs. Use this filter to reproduce the selection:

```text
TestCategory=Unit&(FullyQualifiedName~Transient|FullyQualifiedName~RawIngress|FullyQualifiedName~RawCapture|FullyQualifiedName~Lane|FullyQualifiedName~CaptureDistribution|FullyQualifiedName~Retention|FullyQualifiedName~Cadence|FullyQualifiedName~Centered|FullyQualifiedName~Satellite|FullyQualifiedName~Orbital|FullyQualifiedName~SpaceWeather|FullyQualifiedName~Swpc|Area=Capture.Distribution|Area=RawIngress|Area=Transients|Area=SpaceWeather|FullyQualifiedName~ConnectionPoolClearContractTests)
```

Five separate mutations were built and executed, one at a time; each produced exactly one intended failing Unit row. Sources were restored byte-for-byte, the clean Release solution rebuilt, and all 10 dedicated cases passed again.

| R1 mutation | Observed failure |
| --- | --- |
| Use unfiltered durable oldest age for journal capacity | The second same-frame reservation after 25 idle hours threw `TransientCandidateJournalCapacityException`. |
| Remove retained predecessors from held bytes | Two 100-byte history sources at the 200-byte limit incorrectly produced pressure 0 instead of 2. |
| Disable only the runtime store’s optional exclusion | The first processed optional frame incorrectly left pressure at 2 instead of 0. |
| Remove the required-lane guard | Over-age required history cleared pressure to 0 instead of the Slice 3 expectation of 2. Slot 12 superseded the age expectation and retained the required count charge. |
| Remove `LIMIT 2` | With three retained history frames and a one-frame count limit, the third was wrongly exempted: pressure 0 instead of 2. |

## Scope boundary

This x64 result covers the declared local fixture. The installed stock Silo run missed five of five deadlines in each W1 and W2 satellite arm. The integrated five-second adoption decision and representative orbital coverage remain open under #1395. The deterministic W1/W2/W6 work belongs to Slice 1, the held-out accuracy work to #530, and physical Raspberry Pi 5 qualification to #1171. [Slice 1](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7267285595) · [Installed stock Silo run](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7270971044) · [#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530) · [#1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171)
