# Installed Silo and full-population satellite cadence gaps

Refs #1395

The causal deadline runs from completed raw buffer availability to retrieval of
the required result for that same exposure, strictly before the next actual
completed image. The installed run also enforced a nominal five-second cutoff.
Centered publication has its own clock starting at committed window closure.
[Issue acceptance][cadence-issue] · [Timing contract][cadence-harness] · [Installed scoring][installed-score]

## Observed gaps

The [installed ServerGC requalification][installed-server-gc] covers the
sustained ISS-only W1/W2 workload after the Silo and centered-stack
remediations. The [combined installed Linux x64 qualification][combined-qual]
now adds 16 interleaved paired W1/W2 measurements (two independent Before and
two independent After repeat runs on all four arms: `W1 baseline`,
`W1 satellite`, `W2 baseline`, and `W2 satellite`) combining installed stock
Silo (`MINIO_FS_OSYNC=on`, `DOTNET_gcServer=1`), the full 16,754-object orbital
survey, crowded-sky 64-track/48-candidate limits, six deliberately degraded
exposures, and ordinary retention/refresh/planning contention—along with the
atomic batch-reservation fix that eliminated crowded-sky deadline misses across
all four arms: reducing `W2 baseline` healthy misses from 7/25 / 3/25 to 0/25
in both After runs (crowded-sky max down from 13.805 s / 7.241 s to 2.528 s /
2.152 s, managed allocations down from 54.19 / 44.68 GiB to 40.07 / 41.92 GiB,
process CPU down from 285.51 s / 180.74 s to 192.26 s / 175.40 s, and `VmHWM`
down from 1.417 / 1.368 GiB to 1.357 / 1.313 GiB), `W2 satellite` healthy
misses (both installed and strict combined-with-survey) from 4/19 / 3/19 to
0/19 in both After runs (`19/25` complete, installed terminal max down from
7.028 s / 6.869 s to 3.491 s / 3.185 s, crowded-sky max down to 2.681 s /
2.384 s, managed allocations down from 86.28 / 80.87 GiB to 76.83 / 76.89 GiB,
process CPU down from 257.67 s / 223.91 s to 243.97 s / 222.33 s, and `0/88`
incomplete scored surveys across all four W2 satellite runs), `W1 baseline`
crowded-sky max from 4.745 s / 4.003 s to 1.374 s / 1.985 s (`0/25` misses in
all runs), and `W1 satellite` crowded-sky max from 3.885 s / 3.854 s to
2.003 s / 1.771 s (`0/19` healthy deadline misses in both After runs; After R1
recorded two sub-1.62 s `ClippedTrack` horizon-crossing assessments on ordinals
`13` and `26`, while survey-specific `IncompleteInterval` dropped from `6/44`
Before to `3/44` After, and centered instrumentation distinguishes two clocks—observer-polled
(`75 ms` `CadencePoll` loop) centered metrics vs. DI-decorator pre-commit
hook-clock intervals (`closureToRegistrationPickupMs`, `registrationWorkMs`, and
`settledJournalToBaseMs`, which do not sum identically to observer-polled
`closureToSettledMs` or `settledToBaseMs` due to poll-observation offsets: e.g.,
`2,065.7 ms` hook-clock sum `closureToRegistrationPickupMs + registrationWorkMs`
vs. `2,056.0 ms` observer-polled `closureToSettledMs` in W2 satellite After R1;
`settledJournalToBaseMs` starts at the pre-commit settlement hook whereas
observer-polled `settledToBaseMs` starts when the `75 ms` `CadencePoll` observer
observes settled state; and observer-polled `arrivalToClosureMs` ends when the
`75 ms` poll observes committed closure, by which time post-closure registration
may already have started)—observing `11.5–30.3 ms` from base-publish start to
durable-commit watcher observation across all eight After runs without isolating
pure publisher CPU work or separating initial `N-2`/`N-1` reads preceding
`RecordRegistrationPickup` (which records the first decorated read matching the
target capture ID after the pre-commit closure hook and identifies only capture
ID—not a specific slot or window—while `CenteredRegisteredStackRecipe` reads
eligible predecessor captures again during stacking so subsequent predecessor
reads remain inside hook-clock `registrationWorkMs`) from worker timer/queue
wait).
Pre-existing W1 batched-survey `IncompleteInterval` occurrences, host-dependent
`VmHWM` headroom, every `> +250 ms` centered pair and arm mean under the
combined report's `250 ms` rule—W1 baseline hook-clock
`settledToBasePublishStartMs` (`+1,110.5` / `+787.5 ms`, `+949.0 ms` arm mean)
driving observer-polled `settledToBaseMs` (`+1,137.2` / `+779.2 ms`,
`+958.2 ms` arm mean), `closureToBaseMs` (`+404.7 ms` R2 / `+311.7 ms` arm
mean), and `arrivalToBaseMs` (`+426.3 ms` R2); W2 satellite composite
hook-clock `closureToRegistrationPickupMs` (`+848.1 ms` R1 / `+453.4 ms` arm
mean) and observer-polled `closureToSettledMs` (`+755.8 ms` R1 / `+411.1 ms`
arm mean); and unattributed W2 baseline R2 observer-polled
`arrivalToClosureMs` (`+271.8 ms`)—and the non-centered unattributed residual
caveats (W1 satellite paired managed-allocation increase `+5.53` / `+3.62 GiB`,
`+4.57 GiB` arm mean; W1 single-pair process-CPU variance `+6.10 s` W1 baseline
R2, `+4.42 s` W1 satellite R1), all observed with `0` healthy deadline
misses, remain tracked. The short installed runs and
code audit below document the earlier baseline gap.

**Installed stock Silo on Linux x64.** The W1 Mono16 and W2 RGGB16 arms
used the standalone CameraAgent and the versioned stock writer with
`MINIO_FS_OSYNC=on`. Satellite work requested only ISS from a six-fact
snapshot, with one object, one record, one track, 256 samples, 4,096
evaluations and a 500 ms query limit. The timings include local reader
and polling overhead. GET and HEAD are whole-arm counts at the installed
read seam. [Workload][installed-fixture] · [Measurements][installed] · [Slice 2 handoff][installed-handoff]

| Arm | Buffer to durable Silo raw (s) | Exact GET / HEAD | Causal misses | Late comparison readback (s) |
| --- | ---: | ---: | ---: | ---: |
| W1 baseline | 3.328–12.072 | 788 / 218 | — | — |
| W1 satellite | 3.457–16.453 | 951 / 269 | 5/5 | 15.991 |
| W2 baseline | 2.735–20.607 | 745 / 206 | — | — |
| W2 satellite | 3.004–16.341 | 1042 / 279 | 5/5 | 13.188 |

Both baselines crossed five seconds at raw visibility alone. Each
satellite arm had four incomplete assessments and one late comparison.
Reported satellite node durations were 418.0–2599.5 ms for W1 and
192.4–5173.8 ms for W2.
Satellite drain was 26.694 s for W1 and 36.991 s for W2. All 32 exact raw
versions reopened after stage reclamation. Withheld time input produced
`TimeInputsUnavailable:Disabled` with zero tracks, and the held causal
read observed cancellation at 2.001 s and 2.000 s respectively. The
reported buffer-to-raw interval includes custody, publication and reader
observation. Individual contributions from queueing, S3 service, disk and
readback remain unmeasured. [Measurements][installed]

**Full active-population scale on M5 Max.** Slice 4 used a W1 local-file
fixture with a synthetic 16,754-object catalog and a batched orbital survey
alongside the bounded capture recipe. Baseline published 24/26 exposures
before the next image. Satellite-enabled published 12/26, with explicit
incomplete results for all 14 misses. The synthetic cohort recorded zero
false satellite matches, 110 missed detections among 204 injected signals,
and 8 correct IDs among 200 satellite signals. The workload exercises stale or
missing inputs and crowded result caps alongside the full survey. In that
earlier M5 Max Slice 4 run, per-stage costs and the combined installed-Silo
plus full-population workload were not yet measured; the Linux x64 combined
qualification linked above now supplies those measurements on one x64 host.
[Slice 4 handoff][population-handoff]

Slice 3's local versioned-store fixture requested one satellite for the live
recipe. All three W1 arms met 7/7 deadlines, with a 2.308 s maximum in the
contended arm. The fixtures have different storage, hosts and endpoints, so
their elapsed times cannot quantify the incremental cost of stock Silo or
the full population. [Contention fixture][contention] · [Slice 3 handoff][contention-handoff]

## Where the current code spends the budget

Source links pin the audited `development/v1` revision `c578a9a5e1477ad77df4a86b8652fab2b5dddd5e`.

- **Admission and dispatch.** Raw ingress stages payload and sidecar, commits
  the SQLite journal, and signals accepted live graph work. The live raw reader
  can use staging. Installed visibility advances separately in `SiloStorageWorker`.
  It verifies readiness with a 10 s timeout, then awaits resume, raw admissions
  (batch 16) and centered changes (batch 8). When no more work is reported it
  sleeps 5 s. Raw admissions within a batch advance sequentially. A frame arriving
  during idle sleep can therefore use much of its cadence window before installed
  publication starts. [Admission][raw-admission] · [Live raw][live-raw-reader] · [Worker][silo-worker] · [Raw publisher dispatch][raw-publication]
- **Storage round trips.** `PublishAsync` in `SiloPublisher` serializes
  advancement. `AdvanceLockedAsync` qualifies payloads and manifest, records
  the publication and indexes it. Catalog catch-up and confirmation precede
  visible state. The adapter uses `PutObjectAsync`, version-pinned
  `GetObjectAsync` and `GetObjectMetadataAsync`. Prediction output
  publication precedes the durable node write, and `RetainedCausalSatelliteInputReader`
  reads retained metadata for that exact capture. A pending node can surface
  `MissingSnapshot` at association while its capture products are still absent.
  [Publisher lock][publication-lock] · [Phases][publication-phases] · [Visibility][publication-proof] · [S3 calls][silo-s3] · [Node write][node-persistence] · [Association reader][association-reader]
- **Orbital fan-out.** `CaptureSatelliteTracksProcessingStep` prepares and
  pins capture-bound inputs for the post-admission graph. It checks local
  snapshot and time availability against the shutter and durable ingress cutoff.
  `CaptureSatelliteTracksOptions`
  requires explicit unique catalog numbers, capped at the smaller of the configured
  object bound and 256. The graph allows one bounded prediction producer, so
  qualifying full-population coverage needs a separate selection or batch stage.
  Default query bounds are 32 objects, 100,000 evaluations, 32 tracks, 8,192 samples
  and 200 ms. The configured elapsed ceiling is 10,000 ms.
  The capture plan selects records before execution. `PredictExposureAsync`
  visits requested objects serially and initializes an evaluator for each
  selected record. Selection checks source and epoch eligibility over the
  shutter interval. The evaluator charges SGP4 initialization and propagation work and
  caches exact ticks within that query. Adaptive sampling propagates and projects
  probes before geometric exclusion can discard a track. Filling the result cap
  can stop further track sampling even with time left. [Capture step][tracks-step] · [Inputs][capture-inputs] · [Bounds][tracks-options] · [Graph validation][capture-graph] · [Plan][capture-plan] · [Selection][record-selection] · [Engine][orbital-engine] · [Evaluator][orbital-evaluation] · [Sampling][orbital-sampling]
- **Budget boundaries and outcomes.** `OrbitalWorkBudget` checks monotonic
  elapsed time at work checkpoints and returns `Deadline` once elapsed exceeds
  the configured limit. Evaluation, sample and result caps can stop it earlier.
  The engine charges result validation and freezing, while capture input
  preparation, outer recipe serialization and durable publication add wall
  time outside that budget. The engine returns `Partial` with useful output
  on incomplete coverage or `Unavailable` when nothing usable remains.
  Diagnostic presentation can carry a partial path and its status. Causal
  comparison requires `Complete` prediction for matching candidates. The
  prediction status check rejects other statuses as `PredictionIncomplete`.
  `CausalSatelliteCoordinator` uses a 250 ms base poll, gives a job 15 s from
  association admission and limits each attempt
  to the smaller of 2 s and remaining lifetime. These recovery bounds give no
  additional time in the next-image score. [Work budget][orbital-budget] · [Engine][orbital-engine] · [Recipe][prediction-recipe] · [Presentation][satellite-product] · [Association][association-validation] · [Coordinator][assessment-limits] · [Attempt cutoff][assessment-attempt]

## Remediation order and decision criteria

| Rank | Bounded option | Risk and testable decision | Remaining gates |
| --- | --- | --- | --- |
| 1 | Trace matched W1/W2 baseline, ISS-only and full-population arms with fixed inputs, on the same host, using local and installed publication. | Low. Timestamp admission, dispatch, engine entry/exit, S3 requests, node commit and exact readback against each next buffer. Record evaluated objects, cap reasons, queue age and drain. Prioritize stock publication if the installed baseline is late and orbital work if enabled-only misses align with evaluation or coverage limits. | [Integrated cadence][cadence-issue] |
| 2 | Wake the Silo worker on durable admission and test bounded coalescing of proven redundant round trips within an evidence phase. Retain periodic recovery. | High durability risk. Require earlier exact-version visibility and fewer round trips in paired W1/W2 runs. Exercise partial writes, retry, restart and retention races with writer fencing, checksums and visibility intact. | [Installed cadence and recovery][cadence-issue] |
| 3 | Prepare conservative epoch and spatial candidates before the frame hot path, keyed to snapshot, exposure interval and observer geometry. | High coverage risk. Keep uncertain candidates and account for exclusions. Against an unfiltered reference, preserve eligible and clipped tracks through dense passes, near zenith and at horizon boundaries. Run independent association cases for missed matches and meteor confusers. | [Propagation and coverage][propagation-issue] · [Held-out association][association-issue] · [Cadence][cadence-issue] |
| 4 | Batch numerical work or reuse immutable SGP4 initialization across adjacent exposures, with bounded memory and independent mutable state. | Numerical and capacity risk. Key reusable state by record and model identity and time-dependent products by the exact shutter and applicable time/geometry identities. Test parity, invalidation and cancellation on snapshot rollover. Proceed if end-to-end tails improve within CPU and memory limits. | [Numerical and replay parity][propagation-issue] · [Association quality][association-issue] · [Cadence][cadence-issue] |
| 5 | Allocate the remaining five-second budget from the measured storage and compute costs on each target. | Hardware and configuration risk. Qualify any faster storage, compute backend or narrower supported configuration with the same publication endpoint, exact raw custody, bounded backlog and zero scored misses under declared contention. Require real Pi 5 ARM64 measurements for Pi claims. | [Supported configurations][cadence-issue] · [Actual Pi performance and compatibility][pi-issue] |

**#1395 remains open.** The [combined Linux x64 software qualification][combined-qual]
covers installed stock Silo, the 16,754-object batched survey, crowded-sky
limits, six degraded-input cases, and ordinary contention on one x64 host.
Remaining gates include W2 `MINIO_FS_OSYNC=on` synchronous-write tail behavior,
full-population live spatial pre-selection, supported-camera real-sky optical
evidence (including meteor and confuser cases beyond #530's synthetic cohort),
and actual Raspberry Pi 5 ARM64 qualification tracked by #1171.
[#1395][cadence-issue] · [#530][association-issue] · [Held-out qualification boundary][held-out] · [#1171][pi-issue]

[cadence-issue]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395
[propagation-issue]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529
[association-issue]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530
[pi-issue]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171
[cadence-harness]: satellite-cadence-1395.md#timing-and-evidence
[installed-fixture]: satellite-cadence-1395-installed.md#workload
[installed]: satellite-cadence-1395-installed.md#observed-linux-x64-docker-run
[installed-server-gc]: satellite-cadence-1395-installed.md#installed-servergc-requalification
[combined-qual]: satellite-cadence-1395-combined.md
[contention]: satellite-cadence-1395-contention.md#measured-x64-results
[held-out]: causal-satellite-association-530.md#qualification-boundary
[installed-handoff]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7270971044
[population-handoff]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7319623112
[contention-handoff]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7291962150
[raw-admission]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/RawCaptureIngress.cs#L658-L762
[silo-worker]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloStorageWorker.cs#L11-L83
[raw-publication]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/RawCaptureIngress.Silo.cs#L167-L194
[live-raw-reader]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloArtifactStorage.cs#L176-L219
[publication-lock]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloPublisher.cs#L159-L188
[publication-phases]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloPublisher.cs#L306-L337
[publication-proof]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloPublisher.cs#L636-L666
[silo-s3]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Silo/S3/SiloS3ObjectStore.cs#L54-L179
[node-persistence]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureProcessingPersistence.cs#L625-L648
[association-reader]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Transients/CausalSatelliteCoordinator.cs#L41-L108
[tracks-step]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureSatelliteTracksProcessingStep.cs#L14-L106
[tracks-options]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureSatelliteTracksProcessingStep.cs#L280-L306
[capture-plan]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Processing/CaptureOrbitalPredictionContracts.cs#L84-L131
[orbital-engine]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalPredictionEngine.cs#L19-L130
[orbital-evaluation]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalObjectEvaluator.cs#L25-L80
[orbital-sampling]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalExposureSampler.cs#L105-L177
[orbital-budget]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalWorkBudget.cs#L13-L95
[prediction-recipe]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Processing/CaptureOrbitalPredictionRecipe.cs#L36-L66
[satellite-product]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Processing/CaptureSatelliteProducts.cs#L204-L300
[association-validation]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Processing/CausalSatelliteAssociation.cs#L184-L207
[assessment-limits]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Transients/CausalSatelliteCoordinator.cs#L126-L154
[assessment-attempt]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Transients/CausalSatelliteCoordinator.cs#L230-L300
[installed-score]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SiloStockStoreTests.SatelliteCadence.cs#L995-L1017
[capture-inputs]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureSatelliteTracksProcessingStep.cs#L138-L189
[record-selection]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalRecordSelection.cs#L54-L87
[capture-graph]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/c578a9a5e1477ad77df4a86b8652fab2b5dddd5e/src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureProcessingPipelineFactory.cs#L316-L330
