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
now adds 16 AB/BA counterbalanced interleaved paired W1/W2 measurements (two
independent Before and two independent After repeat runs on all four arms:
`W1 baseline`, `W1 satellite`, `W2 baseline`, and `W2 satellite`; R1 ran
`After -> Before` and R2 ran `Before -> After` across all four arms; measured
at candidate `candidateCommit` `4c3dc97d68f08f8425c7c50b72ef0236b0d38c68`
with `src/` tree `6692f85c4846ae5a2464174d77c19dbbe7570710` and `tests/` tree
`e4a2ecdc2c206980e45000d9bf24b12824265cd9`—subsequent documentation-only commits
leave both `src/` and `tests/` byte-identical—against merge-base
`95edbac409ad540daa93d2773e90aecf3f486562` with unmodified `src/` tree
`0f37b09c3f18c2156e81d621d3a612b83eda20d8` and 8-file integration-test overlay
`tests/` tree `1977acdbad5599ec0cddce6aa350dfbbba58efa3`) running
**in-process** `CameraAgent` (`CameraAgentIntegrationFixture` + synthetic
`VirtualSkyCameraModule`, `DOTNET_gcServer=1`) against a disposable **stock
Docker Silo** container (`MINIO_FS_OSYNC=on`), a **seeded synthetic
`16,754`-object orbital population** expanded from the retained 6-object
fixture (`tests/fixtures/orbital-prediction-v1/virtual-camera/snapshots/six-facts`,
`PopulationSeed = 139504`, `TrainSize = 48`), crowded-sky
64-track/48-candidate limits, six deliberately degraded exposures, and ordinary
retention/refresh/planning contention—along with the atomic batch-reservation
fix that eliminated crowded-sky timing overruns and healthy strict misses
across all four arms:
- `W1 baseline`: timing overruns and installed strict misses dropped from
  `0/25` / `2/25` Before (crowded-sky max `4.794 s` / `6.006 s`) to `0/25`
  timing overruns and `0/25` strict misses in both After runs (crowded-sky max
  `1.830 s` / `1.750 s`, process CPU down from `153.04 s` / `157.53 s` to
  `114.30 s` / `114.59 s`, mean allocations down from `23.53` to `22.12 GiB`).
- `W1 satellite`: Before R1 had `0/19` healthy timing overruns and `0/19`
  installed-only healthy misses, but `2/19` strict combined-with-survey healthy
  misses (`8/25` total strict combined misses) from `2/22` **scored surveys**
  each recording `1/131` `IncompleteInterval` batch (ordinals `6` and `20`,
  `fullSurveyCompleteMs` `738.1 ms` and `882.7 ms` from buffer arrival, well
  inside the deadline; `combinedWithSurveyMs` left `null` and scored as strict
  completeness misses rather than timing overruns; R2 Before had `0/19` across
  all three); **both After runs recorded `0/19` healthy timing overruns, `0/19`
  installed-only healthy misses, and `0/19` strict combined-with-survey healthy
  misses** (`19/25` complete installed and with survey; `6/25` total strict
  misses solely from the `6` deliberately degraded exposures, which had `0/6`
  timing overruns; `0/44` incomplete **scored** surveys After vs. `2/44` Before,
  with `1` unscored warm-up survey at R2 ordinal `2` also recording `1/131`
  `IncompleteInterval` on each side; crowded-sky max down from `4.244 s` /
  `4.487 s` to `2.178 s` / `2.029 s`, managed allocations down from `50.85` /
  `59.49 GiB` to `29.94` / `54.65 GiB`, process CPU down from `188.67 s` /
  `181.34 s` to `181.70 s` / `160.18 s`, and `VmHWM` down from `1.048` /
  `1.060 GiB` to `1.026` / `1.026 GiB`).
- `W2 baseline`: timing overruns and installed strict misses dropped from
  `2/25` / `3/25` Before (crowded-sky max `6.427 s` / `5.999 s`) to `0/25`
  timing overruns and `0/25` strict misses in both After runs (crowded-sky max
  down to `1.756 s` / `1.735 s`, managed allocations down from `48.35` /
  `48.13 GiB` to `39.46` / `44.17 GiB`, process CPU down from `161.00 s` /
  `161.34 s` to `150.12 s` / `146.84 s`).
- `W2 satellite`: healthy timing overruns, installed-only healthy misses, and
  strict combined-with-survey healthy misses all dropped from `5/19` / `3/19`
  Before (`11/25` / `9/25` total strict misses) to **`0/19` across all three
  categories in both After runs** (`19/25` complete installed and with survey,
  `6/25` total strict misses solely from the `6` deliberately degraded
  exposures with `0/6` timing overruns, `0/88` incomplete scored surveys across
  all four W2 satellite runs, installed terminal max down from `9.006 s` /
  `6.791 s` to `3.264 s` / `3.259 s`, crowded-sky max down to `2.386 s` /
  `2.524 s`, managed allocations down from `87.05` / `70.22 GiB` to `76.95` /
  `40.30 GiB`, and process CPU down from `314.95 s` / `251.31 s` to `230.12 s`
  / `224.51 s`).

Observed cadence, synthetic readout, throughput, and queue-age summaries are
reported for all 16 runs in the combined report (`0.1991–0.1996 fps` observed
arrival throughput, `4,997.5–5,019.6 ms` median next-arrival gaps,
`61.5–114.9 ms` W1 / `638.7–754.8 ms` W2 synthetic `VirtualSkyCameraModule`
readout medians—ending at the camera's pre-staging `ReadoutCompletedUtc`
timestamp before wrapper buffer-delivery observation, not physical sensor
hardware readout—and `1,341.9–3,225.1 ms` peak active queue-age resource
watermark `oldestWorkMs`).
Across all `16/16` runs, the timed centered window (`center = 4`, ordinals
`2..6`) exported selected base kind **`Single`** (`CenteredViewKind.Single`)
with contributor count **`1`** (`laterSlotState = Eligible`,
`outcome = base-published` on baseline / `reference-layer-drawable` on
satellite; single-exposure fallback base rather than a multi-contributor
`Stack`). Centered instrumentation distinguishes
two clocks—observer-polled (`75 ms` `CadencePoll` loop) centered metrics vs.
DI-decorator pre-commit hook-clock intervals (`closureToRegistrationPickupMs`,
`registrationWorkMs`, `settledToBasePublishStartMs`, and
`settledJournalToBaseMs`, which do not sum identically
to observer-polled `closureToSettledMs` or `settledToBaseMs` due to
poll-observation offsets: e.g., `2,062.7 ms` hook-clock sum
`closureToRegistrationPickupMs + registrationWorkMs` vs. `2,059.4 ms`
observer-polled `closureToSettledMs`, offset `+3.3 ms`, in W2 satellite After
R1; `settledToBasePublishStartMs` and `settledJournalToBaseMs` start at the
pre-commit settlement hook—making `settledToBasePublishStartMs` an aggregate
pre-publish-start interval encompassing at least the settlement commit tail,
the 2 s `CenteredViewWindowPublicationWorker` periodic poll phase, worker queue
wait, the `CenteredPublicationReady` readiness check, and the in-worker
SQLite/raw reads executed before publish start
(`ReadDueWindowPublicationsAsync`, `ReadCenteredWindowDispositionAsync` reading
terminal disposition, and `ReadCenteredRawAsync` reopening retained raw
evidence for the target window)—whereas observer-polled `settledToBaseMs`
starts when the `75 ms`
`CadencePoll` observer observes settled state, e.g., `869.8` vs. `808.8 ms` in
W2 satellite After R1; and observer-polled `arrivalToClosureMs` ends when the
`75 ms` poll observes committed closure, by which time post-closure registration
may already have started)—observing `11.2–21.5 ms` for `basePublishWorkMs`
across all eight After runs (`0/8` After watcher fallback hits; `1/8` Before on
W1 baseline Before R1 at `observerPollWaitMs = 0.0 ms`,
`basePublishWorkMs = 27.6 ms`) without isolating pure publisher CPU work or
separating initial `N-2`/`N-1` reads preceding `RecordRegistrationPickup`
(which records the first decorated read matching the target capture ID after the
pre-commit closure hook and identifies only capture ID—not a specific slot or
window—while `CenteredRegisteredStackRecipe` reads eligible predecessor captures
again during stacking so subsequent predecessor reads remain inside hook-clock
`registrationWorkMs`) from worker timer/queue wait.
Pre-existing W1 batched-survey `IncompleteInterval` occurrences, host-dependent
`VmHWM` headroom, all **13 `(arm, column)` `> +250 ms` centered entries (15
individual pair deltas, 7 arm-mean deltas)** across all 16 centered columns
(explicitly including `settledJournalToBaseMs` and `settledJournalToObserverMs`)
under the combined report's `250 ms` rule—W1 baseline single-pair hook-clock
`closureToRegistrationPickupMs` (`+530.2 ms` R2), aggregate pre-publish-start
`settledToBasePublishStartMs` (`+480.0 ms` R1, largest contributor: `+480.0 ms` +
`basePublishWorkMs` `-15.6 ms` + `durableBaseToObserverMs` `+35.5 ms` ≈
hook-clock `settledJournalToBaseMs` `+500.0 ms` R1 [display-rounded to `0.1 ms`
from the unrounded sum], **minus** the hook-to-observer clock offset
`settledJournalToObserverMs` `+10.0 ms` [`− (+10.0 ms)`] = observer-polled
`settledToBaseMs` `+490.0 ms` R1); W1
satellite composite hook-clock `closureToRegistrationPickupMs` (`+735.9` /
`+904.9 ms`, `+820.42 ms` arm mean) and observer-polled `closureToSettledMs`
(`+759.0` / `+835.8 ms`, `+797.40 ms` arm mean); W2 baseline composite
hook-clock `closureToRegistrationPickupMs` (`+751.9 ms` R2 / `+370.22 ms` arm
mean) and observer-polled `closureToSettledMs` (`+686.5 ms` R2 / `+346.20 ms`
arm mean); and W2 satellite aggregate pre-publish-start hook-clock
`settledToBasePublishStartMs` (`+909.1 ms` R2 / `+511.20 ms` arm mean)—the
largest contributor alongside downstream publish/readback and subtracted
clock-offset stage shifts (on R2, `+909.1 ms` + `basePublishWorkMs` `-38.0 ms` +
`durableBaseToObserverMs` `+65.3 ms` = hook-clock `settledJournalToBaseMs`
`+936.4 ms` [`+531.56 ms` arm mean, display-rounded to `0.01 ms` from the
unrounded arm-mean sum], **minus** the hook-to-observer clock offset
`settledJournalToObserverMs` `+6.3 ms` [`− (+6.3 ms)`; arm mean
`+2.96 ms`, `− (+2.96 ms)`] = observer-polled `settledToBaseMs` `+930.1 ms`
[`+528.60 ms` arm mean], **plus** `closureToSettledMs` `-679.6 ms` =
`closureToBaseMs` `+250.5 ms`, **plus** `baseToReferenceLayerMs` `+3.5 ms` ≈
`closureToReferenceLayerMs` `+254.1 ms` [display-rounded to `0.1 ms` from the
unrounded sum], with those downstream publish/readback and subtracted
clock-offset shifts factoring into net threshold crossings)—and the
non-centered unattributed
residual caveats (W1 baseline R2 managed-allocation variance `+1.75 GiB` while
arm mean improved `-1.41 GiB`; W2 baseline Gen1/Gen2 GC count shift `+16/+19`
R1, `+24/+30` R2 while Gen0/allocations/GC pause/CPU all improved), all observed with `0` healthy
timing overruns and `0` healthy strict misses, remain tracked. The short
installed runs and code audit below document the earlier baseline gap.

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
covers in-process `CameraAgent` against stock Docker Silo, the seeded synthetic
16,754-object batched survey, crowded-sky limits, six degraded-input cases, and
ordinary contention on one x64 host. Remaining gates include W2
`MINIO_FS_OSYNC=on` synchronous-write tail behavior, full-population live
spatial pre-selection, physical camera sensor exposure/readout/arrival timing
and real-sky optical evidence (including meteor and confuser cases beyond
#530's synthetic cohort), and actual Raspberry Pi 5 ARM64 qualification tracked
by #1171.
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
