# Installed CameraAgent sky-context and satellite-track qualification

Use this protocol on the authorized standalone CameraAgent Silo canary after it
has recorded real nights with the new installation. A result applies to the
exact release, physical rig, readout, cadence, site and storage configuration
recorded in the evidence. The protocol and its synthetic example contain no
installed measurements. [Workstream #1391](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391)

## What to verify before a live run

The reference checkout is `origin/development/v1` at
`550c8e59e2c6478b87f9c699f51e0a704f06cbe3`. Verify the following closeouts in
the source commit identified by the deployed release attestation. For each
item, record the accepted merge SHA or superseding merged change, the
software validation receipt and its relationship to that deployed commit in
`artifacts.softwareCloseout`.

| Owner | Present at the reference checkout | Required software closeout before the live run |
| --- | --- | --- |
| #527 | Finalized policy ledger and v1 contracts, with #528 local acquisition and validated snapshot reads. | Use the merged decision and the approved active-group refresh. [Decision ledger](../planning/orbital-data-decision-527.md#decision-ledger) · [Orbital contract](../contracts/orbital-elements-v1.md) |
| #529 | Bounded orbital engine and CameraAgent's retained capture-track and layer products. | Verify the timing-provenance, legacy replay and population qualification slice, including the timing compatibility of the #530 consumer. [#529](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529) |
| #530 | Causal extraction and association, durable review and held-out software evaluation. The merged host consumes a supplied retrospective packet. | Verify Slice 4 production of retrospective packets from selected local evidence and the interrupted-publication retry. [Review runbook](../runbooks/causal-satellite-review.md#record-or-revisit-a-decision) · [#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530) |
| #526 (closed 2026-12-02) | Exposure-source measurement and one-to-one catalog association, with retained measured and expected presentation. The shared vocabulary already includes `no-measured-source`. | Verify the deployed release includes the merged #2283 closeout or its successor for three-way mask disposition, native-raster accuracy and archive/replay byte identity. [#526 closure](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/526#issuecomment-7341967597) · [#2283](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2283) |
| #1395 | Causal and centered cadence measurement contracts, Silo integration and contention fixtures from Slices 1–3. | Verify Slice 4's population/confuser evidence and the W2 coverage/integration correction. In #2285's enabled run, 12 of 26 scored exposures had complete causal results. Roy's ruling counts the incomplete results due to the track and candidate caps as misses, so the run fails the five-second gate. Keep the W2 frozen-slot and drain assertions and all reported late/incomplete results in the record. [#2285](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2285) · [Roy's ruling](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7341962493) · [#1395](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) |

The installed-Silo reference fixture used VirtualSky, eight buffers per arm and
an isolated versioned stock bucket on Linux x64. All 32 exact raw versions
reopened. Both satellite arms missed all five scored causal deadlines. The
withheld-time control returned `TimeInputsUnavailable:Disabled` and zero
tracks. W2's baseline exceeded the provisional RSS growth target. Carry those
observations forward as software evidence. [Installed Silo report](../validation/satellite-cadence-1395-installed.md#qualification-boundary)
· [Installed test](../../tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SiloStockStoreTests.SatelliteCadence.cs)

Before arming the recorder, verify three separately owned physical receipts.
Keep exact digests and protected source references. A receipt must apply to
each rig and window used for the intended claim.

| Prerequisite | Receipt to retain |
| --- | --- |
| #1107 physical optical calibration | `opticalCalibrationReceipt` records the accepted camera/lens/readout/site profile, independent held-out residuals and uncertainty, accepted calibration and catalog identities, and the active calibration revision. Use the actual optical profile and supported shutter range. [#1107](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1107) · [Session calibration](../astronomy/session-optical-calibration-v1.md) |
| #2300 physical GPS/PPS timing | `gpsPpsReceipt` binds the installed receiver and PPS path to independently measured UTC offset, uncertainty and loss/reacquisition, with clock status covering the exposures. Retain the active source as well as the actual PPS measurement. NMEA arrival includes serial delay, and a joined GPS fix and PPS observation has its own uncertainty. [#2300](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2300) · [GPS/PPS contract](../time-sync/gps-preparation.md#pps-receiver-contract) |
| #1975 fresh Silo canary | `siloCanaryReceipt` binds the approved release and SHA256SUMS/provenance to the fresh instance, sole capture owner, versioned stock store, retained first admission, restart/recovery, independent backup read and real-night capture IDs. Verify authenticated readiness and exact raw reopen on the new layout. Keep initial destructive expiry held until cleared by the canary owner. [#1975](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975) · [Canary sequence](../runbooks/cameraagent-silo-canary-cutover.md#disposable-host-and-authorized-site-sequence) |

Use the authorized observing window and the canary's approved recovery plan.
If a receipt, required software closeout or physical observation is missing,
record the gap and preserve what was collected. Use `blocked` for missing
evidence and `fail` for an observed acceptance violation. A failed phase makes
the run `fail` even if other evidence is missing. Preserve failed artifacts and the
capture owner's ability to recover the new installation. Obtain separate
authorization for fault drills and use a single camera writer. Schedule
deliberate input degradation in scored slots within the applicable arm's
continuous capture block and retain the exact raw evidence.

## Set up the recorder and freeze the workload

1. On the installed host verify the exact release with the canary receipt.
   Record baseline and candidate commits, attested CameraAgent and stock Silo
   image digests, architecture, CPU, physical RAM, OS/runtime, and storage and
   backup placement. Export read-only Silo status and verify the exact store,
   versioning and free capacity against the cutover receipt. Keep site
   identifiers and authenticated commands in the private evidence inventory.
   [Installed Silo verification](../runbooks/cameraagent-silo-runtime.md#verify-readiness-health-and-capacity)
2. Seal `workloadPlan` before collecting scored exposures. Freeze the resolved
   graphs and config digests for baseline and enabled arms, physical rig and
   readout, actual exposure and gain, the five-second minimum start interval,
   the per-profile maximum start interval (`budgets.maxStartIntervalSeconds`),
   arrival-jitter tolerance, warm-up, measured duration/count, initial backlog,
   sample intervals, fault durations and resource stop limits. Declare the W1
   and/or W2 profiles and bind each to its physical receipts. Record active
   calibration/clock/horizon and cloud-mask evidence, catalog/time inputs, the
   declared object population and the query, detector and renderer bounds.
   Freeze the degraded-input scenarios and their scored slots within the
   applicable capture blocks. Cover stale or missing data, poor clock or
   geometry, clipped tracks and track or candidate population-cap exhaustion.
   Predeclare the held-out selection, truth sources, thresholds and
   denominators before viewing scored results. [#1395 workload and acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)
   · [Canonical workloads](../planning/performance-validation.md#2-canonical-workloads)
3. Activate a validated explicit v2 graph with the normal capture/processing
   and centered publication paths. Keep calibrated measured association and
   transient extraction in both arms. In the enabled arm add
   `CaptureSatelliteTracks` and its dependent `CaptureSatelliteLayer` with
   durable-local publication and bind both to `OverlayManifest` as documented.
   Enable `CameraAgent:TransientDetection:CausalSatelliteAssociationEnabled`
   with Edge transient detection. Keep the actual accepted fit tied to its own
   exposure. The merged measured producer requires `CaptureStride >= 60` and
   the current estimator withholds frame pose covariance above one second.
   Inspect the deployed release's bounds before choosing the scored workload.
   If its configured required path cannot supply each required fit within the
   budget, retain that result with its reason and fail the affected claim.
   [Satellite graph and options](../runbooks/capture-satellites.md#opt-in-graph)
   · [Causal operation and fit limits](../contracts/causal-satellite-association-v1.md#cameraagent-operation-and-durable-history)
4. On the release under test, bind an approved read-only observation of the
   physical module's completed-buffer return to each durable capture ID and
   raw SHA-256. Use a common host monotonic timebase and record its frequency,
   clock domain and restart boundaries. The installed fixture's module wrapper
   and exact-read observer give the measurement boundary. Require a trace of
   physical acquisition and exact publication. Aggregate host metrics, device
   UTC and admission time alone cannot establish that interval. Exercise the
   recorder on a short rehearsal first. If the release exposes no usable
   observer, keep the cadence result `blocked` until an approved observation
   route exists. [Slice 1 timing](../validation/satellite-cadence-1395.md#timing-and-evidence)
   · [Module runner](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/CameraModuleRunner.cs)

For an operations-read export, point `CAMERAAGENT_URL` at the authorized
installation and `OPS_READ_CONFIG` at a private curl configuration for the
approved read credential. Use a private bundle directory for `EVIDENCE_ROOT`.
The status reads confirm configuration and availability before fault drills.

```bash
curl --fail --silent --show-error --config "$OPS_READ_CONFIG" \
  "$CAMERAAGENT_URL/api/v1/operations/silo/status" > "$EVIDENCE_ROOT/silo-status.json"
curl --fail --silent --show-error --config "$OPS_READ_CONFIG" \
  "$CAMERAAGENT_URL/api/v1/operations/orbital-elements" > "$EVIDENCE_ROOT/orbital-before.json"
```

## Phase 1 — Orbital catalog provenance and refresh (#527)

1. In **Software & Catalog**, enable orbital refresh on the one authorized
   local refresh authority and use the reserved `orbital-elements-refresh`
   definition of kind `OrbitalElementsRefresh`. Use the runbook's six-hour
   starting schedule or the approved site schedule within 2–24 hours. After checking
   `nextPermittedAttemptUtc` and the halt state, let the definition run, or use
   **Refresh now** through the existing operations flow. Observe at least two
   successful real refreshes on the authorized schedule. Capture the attempts,
   retrieval and activation UTCs and the old/new manifest digests, even for an
   unchanged payload. The provider request is CelesTrak GP active-group
   CSV/OMM, `celestrak:gp:active`, from the URL in `CelesTrakGpSource.RequestUri`.
   Record exact decoded byte counts, changed-record counts and digests across
   updates. A new retrieval of old elements does not refresh their epochs.
   [Refresh setup and status](../runbooks/orbital-elements-refresh.md#enable-and-configure)
   · [Provider source](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/CelesTrakGpSource.cs)
2. Confirm one attempt at most per two-hour update window across shared egress,
   including failed and manual attempts. Any non-200 or dispatched request
   with an unknown durable outcome halts the provider and needs operator
   resume. After `5xx`, wait for both the attempt floor and at least
   15 minutes from the recorded response. Use the attempt journal and an
   isolated, controlled HTTP error response or a retained verified receipt to
   exercise halt/backoff. Use the installed client for live acquisition and
   allow zero extra scrapers, mirrors, direct Space-Track or SupGP requests.
   Optional direct Space-Track policy requires the operator's own account and
   at most one randomized poll per hour. Keep any direct downloads, normalized
   data, derived outputs and backups at the account holder's site. Any future
   client requires separate integration and data terms approval. [Provider policy](../runbooks/orbital-elements-refresh.md#provider-policy)
   · [Optional Space-Track](../planning/orbital-data-decision-527.md#optional-space-track)
3. In `orbitalCatalog` retain the sanitized URL/query, requested coverage and
   known exclusions, acquisition history, provider timestamps/validators when
   supplied, parser/normalizer identities, record hashes and epochs, raw
   source and normalized payload hashes and immutable manifest identity.
   Verify **US Space Force / Space-Track public GP data via CelesTrak** in the
   app and manifest. Local calculation, caching and retained replay are
   approved. Keep raw data and derived snapshots in owner-controlled local
   storage. Release redistribution requires a separate decision for the exact
   data and its notice. [Attribution and permitted use](../planning/orbital-data-decision-527.md#attribution-and-permitted-use)
   · [Snapshot provenance](../contracts/orbital-elements-v1.md#snapshot-and-validated-reader)
4. On the approved offline control, disable refresh or isolate its provider
   egress. Verify the last-known-good manifest remains available through
   `OrbitalSnapshotReader.ReadCurrentAsync` and that
   `ReadExactAsync` still reopens a pinned older manifest after activation.
   Confirm an unavailable exact manifest cannot use the active one as a
   substitute. Use pinned intervals/retained records to verify the `-24/+168 h`
   epoch window and `>48 h` absolute age with both exposure endpoints.
   Record stale withholding, expired/future rejection and unknown source
   validity separately. Report refresh overdue and element age independently.
   Restore the original schedule within the provider floor. [Reader](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/OrbitalSnapshotReader.cs)
   · [Record selection](../../src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalRecordSelection.cs)

Use `OrbitalElementsRefreshJob` and the durable store receipts to diagnose a
failed attempt. Retain `skymonitor.cameraagent.orbital_elements.attempts` and
`skymonitor.cameraagent.orbital_elements.newest_element_age` if available.
Compare attempts and digests against the receipt before marking the phase pass.
The first-to-last retrieval span must accommodate at least one recorded
minimum attempt gap between each pair of successive successful fetches.
[Refresh job](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/OrbitalElementsRefreshJob.cs)
· [Orbital telemetry](../../src/HVO.SkyMonitor.CameraAgent.Common/Orbital/OrbitalElementsTelemetry.cs)

## Phase 2 — Propagation and timing provenance (#529 and #1395)

1. For each scored exposure record capture/descriptor/raw identity, actual
   reported or measured shutter start/end, midpoint derived from that interval,
   readout end, timing basis and clock offset/uncertainty. Keep UTC for lineage
   and monotonic ticks for elapsed times. The reference checkout exposes
   `CaptureAcquisitionTiming` and `OrbitalTimingFacts`. Verify the staged
   `CaptureTimingProvenance` binding in the deployed release and check the
   legacy descriptor fallback on a retained control. Require the installed calibration,
   readout and location identity, plus the verified EOP and leap-second hashes,
   coverage and availability at durable ingress. GPS/PPS evidence characterizes
   the host clock. The EOP and leap pair separately supplies the time model.
   `CameraAgentPinnedOrbitalTimeSource.ResolveAsync` resolves that pair for the
   exposure. [Time resolution](../../src/HVO.SkyMonitor.CameraAgent.Common/OrbitalPlanning/CameraAgentOrbitalTimeSource.cs)
   · [Timing facts](../../src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalPredictionFacts.cs)
   · [Timing and prediction contract](../contracts/capture-orbital-prediction-v1.md)
2. Reopen the capture's `hvo-capture-satellite-evidence-v1` inputs, prediction
   and `hvo-capture-satellite-status-v1` status. Pin the selected record epoch
   and snapshot, configured rig/readout and observer, SGP4/WGS72/AFSPC model,
   WGS84 observer datum, time/solar identities where present, and requested
   vs covered intervals. `CaptureOrbitalPredictionRecipe` uses
   `OrbitalPredictionEngine.PredictExposureAsync`. Check ordered topocentric
   samples, their readout transforms and separate drawable segments across
   clipping/discontinuities. Repeat from the retained input packet and verify
   track and product bytes. Store node, queue and rendering measurements.
   A Phase 2 pass requires Phase 5's full arrival-to-publication results and
   zero degraded-input incompletes across all declared arms, regardless of
   the run verdict. Phase 5 applies the full five-second cadence gate. [Capture time binding](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureSatelliteTracksProcessingStep.cs)
   · [Recipe](../../src/HVO.SkyMonitor.Processing/CaptureOrbitalPredictionRecipe.cs)
   · [Numerical engine](../../src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalPredictionEngine.cs)
3. Exercise the declared time-input fault scenarios in the enabled arm's
   scored slots. When testing the loss of a covering time pair, use the
   supported disabled time-source configuration if needed and preserve the
   exact raw version. If the required prediction is withheld, confirm
   `Unavailable`, zero tracks and zero drawable segments in both capture and
   centered presentations. Report these captures in `withheldTimeCaptureCount`
   and in the enabled arm's `degradedInputCaptureCount`,
   `degradedInputIncompleteCount` and `deadlineMissCount`. Record zero for
   `withheldTimeCaptureCount` if no scored exposure had its required
   prediction withheld in this control. Include the reason and the
   readback/recovery fields when the count is positive. Record
   `withheldTimeReason` using an eligible CameraAgent code
   `TimeInputsUnavailable:Disabled`, `TimeInputsUnavailable:OverrideIncomplete`,
   `TimeInputsUnavailable:OverrideInvalid`, `TimeInputsUnavailable:BundledInvalid`,
   `TimeCoverageUnavailable`, `PinnedTimeInputsUnavailable` or
   `TimeNotOriginallyAvailable`. Reopen raw and verify the missing contributor
   cannot borrow another contributor's layer. Restore verified inputs and verify
   a new exact capture recovers. The retained original status must survive
   reopen. A correct fault response still fails the cadence gate if the
   required product is incomplete. [Product reasons](../../src/HVO.SkyMonitor.Processing/CaptureSatelliteProducts.cs)
   · [Installed withheld-time checks](../../tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/Silo/SiloStockStoreTests.SatelliteCadence.cs)
4. Include near-zenith and horizon/sensor-clipped passes, ISS and crowded
   constellation alternatives. `CaptureSatelliteTracksOptions` requires an
   explicit bounded set of NORAD catalog numbers. Pin the population, retain
   the configured sample step and chord limit, and leave `AllowStaleDiagnostics`
   disabled for scored measured association. Compare pre/post-maneuver retained records for
   a maneuver or divergent fit without switching the selected record midway
   through a track. Inspect shadow-transition samples where a verified model
   supplies them. Retain `Unknown` illumination without a bound model and keep
   brightness and optical visibility unknown unless independently measured.
   Use retained software controls for absent maneuver/shadow opportunities and
   state their provenance. For a representative active-group window, record
   requested/visited/evaluated/projected objects, selected records, counts
   clipped by each cap, interval/sample coverage, runtime and memory. Require
   explicit partial/unavailable under exhausted bounds and account for omitted
   catalog populations. Treat track and candidate population-cap exhaustion
   as degraded-input scenarios. Each resulting incomplete required product
   counts as a five-second deadline miss. [Timed prediction products](../contracts/orbital-elements-v1.md#timed-prediction-and-pass-products)
   · [Illumination contract](../../src/HVO.SkyMonitor.Astronomy/Orbital/OrbitalPredictionProducts.cs)
   · [Work accounting](../astronomy/orbital-work-accounting-v1.md)

## Phase 3 — Transient correlation and append-only reassessment (#530)

1. Use the standard Edge detector with the eligible preceding/current raw
   exposures. Open the original result for at least one local candidate in
   **Transients**. Export the exact capture, event, observation and extraction
   IDs, original availability cutoff, snapshot/record/product hashes and
   same-exposure measured fit and clock bounds. V1 requires a synchronized
   clock with a bound of at most 50 ms. Compare the measured trail
   with ranked predicted alternatives and retain path, endpoint and relative
   length residuals and separate uncertainty components. Record zero, one
   and multiple plausible alternatives and reasoned unknowns. Direction and
   angular speed can remain unknown for an integrated streak. `LikelySatellite`
   is a local compatibility assessment. Unmatched means unidentified within
   the available coverage. Keep measured geometry, predicted geometry, local
   candidates, operator decisions and independently confirmed events distinct.
   [Association contract](../contracts/causal-satellite-association-v1.md#capture-and-assessment-identity)
   · [Disposition and evidence types](../../src/HVO.SkyMonitor.Processing/CausalSatelliteAssociationContracts.cs)
2. Retain the original assessment's canonical bytes and SHA, and its exact
   decision IDs, payloads and predecessors before submitting reassessment. In
   the staged Slice 4 workflow, explicitly select a retained snapshot or
   newer accepted fit for the same capture and event. Verify the new packet is
   `RetrospectiveReassessment` and binds both the original knowledge cutoff
   and the later selected availability. Open the appended assessment and the
   original by their individual SHA-256 identities and re-read both decision
   histories. Keep the original decision bytes and references intact.
   `GET .../assessments/{sha256}` returns a re-serialized view model. The
   canonical assessment bytes are the stored payload in
   `journal/causal-satellite-v1.db`. Use an approved read-only export route
   for those bytes when saving `originalRevision`, `reopenedOriginalRevision`
   and `retrospectiveRevision`. Keep this phase `blocked` until that export
   route is available.
   [Operator workflow and API](../runbooks/causal-satellite-review.md#operations-api)
   · [Assessment storage](../../src/HVO.SkyMonitor.CameraAgent.Common/Transients/CausalSatelliteJournal.cs)
3. Interrupt publication at a declared boundary in the authorized fault
   instance, then repeat the same selection after recovery. Verify an exact
   retry returns the same retained revision identity with one new assessment
   for that selection. Verify each previously visible assessment, decision
   and raw version remains readable. Retain attempt/recovery logs, including
   unavailable, busy or conflicting evidence if observed. Check the causal
   worker's 15 s work lifetime and 2 s per-attempt bound separately from the
   image deadline. `ICausalSatelliteAssessmentJournal.ReadAssessmentAsync`
   supplies the exact assessment and `ICausalSatelliteReassessment.AppendAsync`
   supplies the append seam. [Journal](../../src/HVO.SkyMonitor.CameraAgent.Common/Transients/CausalSatelliteJournal.cs)
   · [Coordinator and bounds](../../src/HVO.SkyMonitor.CameraAgent.Common/Transients/CausalSatelliteCoordinator.cs)
4. Keep the held-out accuracy report distinct from performance-only evidence.
   Include ISS, constellation alternatives, inactive objects/rocket bodies if
   covered, faint/clipped or variable streaks, wrong-time crossings, a reliably
   labeled meteor near a prediction, image-supported aircraft-like confusers
   and no-satellite controls. Identify each actually observed or independently
   retained control and keep its truth outside production inputs. Predeclare
   detection recall, correct-track recall, false matches and meteor
   misclassification with cohort denominators, brightness/coverage strata and
   uncertainty intervals. Report unavailable strata and block unsupported
   claims. Retain `causal_satellite.work`, `causal_satellite.latency` and
   `causal_satellite.revisions` alongside capture-bound evidence.
   [Software held-out evidence](../validation/causal-satellite-association-530.md)
   · [Metric definitions](../../src/HVO.SkyMonitor.CameraAgent.Common/Transients/CausalSatelliteCoordinator.cs)

## Phase 4 — Measured source association and replay integrity (#526)

1. Capture clear and masked reference fields in each declared native format.
   `ExposureMeasurement` retains catalog-independent sources from the linear
   Mono16 or CFA-derived luminance. Compare them with
   `ExposureCatalogPrediction` in `ExposureStellarAssociations` for that
   exposure. Verify one-to-one matches, unclaimed centroids and separately
   toggled expected-position diagnostics. Record raw/descriptor/scene
   identities, catalog and fit hashes, algorithm/options, detector and
   readout transforms, expected/measured pixels and labels. Include an
   exposure-time point-source planet case and an ambiguous/absent-source
   control where the released profile qualifies that product. [Exposure measurement](../../src/HVO.SkyMonitor.Processing/ExposureMeasurement.cs)
   · [Exposure association products](../../src/HVO.SkyMonitor.Processing/ExposureAssociationProducts.cs)
   · [Host binding](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/ExposureStellarAssociationCaptureProcessingStep.cs)
2. With the merged #526 mask closeout included in the release, verify a candidate
   covered by a qualified cloud mask reports `cloud-masked`, a projected
   object below the applicable rig horizon obstruction reports
   `horizon-obstructed`, and a clear/aperture-eligible prediction with no
   qualifying extracted source reports `no-measured-source`. Freeze mask
   options and preserve the supporting measured masks and horizon identity.
   Use isolated controls for each disposition and record any ambiguity,
   saturation, trailing or transform-related rejection separately. Inspect
   default labels and unclaimed centroids on the exact capture.
   [Matching implementation](../../src/HVO.SkyMonitor.Processing/MeasuredStellarAssociator.cs)
   · [Base reason and signal contracts](../../src/HVO.SkyMonitor.Processing/MeasuredStellarAssociationContracts.cs)
   · [#526 closeout](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/526#issuecomment-7319782184)
3. For each declared format, score held-out match/miss/false counts, centroid radial
   RMS in pixels against independent references and the measured
   signal-to-noise distribution. Retain sample counts, local background/noise
   estimates, median SNR and SNR error where the reference supports it.
   Compute centroid RMS as the square root of the mean of squared radial
   pixel errors on the declared matched subset and retain misses separately.
   Freeze the physical limits from the approved workload and calibration.
   Report the highest centroid RMS and lowest median SNR across the declared
   formats in the manifest, with the applied thresholds, and retain each
   format's assessment in the artifact.
4. For each declared format retain the published SVG of the same selected layer,
   exact Silo archive reopen of that base/revision and a separate replay of
   immutable inputs. Wait for normal staging reclamation and retain raw
   store/key/version and hash so the archive read comes from the committed
   version. Use the installed Silo in-process replay path. Check original,
   reopened and replayed SVG bytes without normalizing them. Compare the
   association output identity, content identity and payload as well. List the
   three independent SVG reads under the `w1*Svg` or `w2*Svg` artifact keys
   for that format. Altered or missing inputs are a failed replay
   check, and the retained original must still reopen.
   [Silo runtime and replay](../runbooks/cameraagent-silo-runtime.md#install)
   · [Presentation reader](../../src/HVO.SkyMonitor.CameraAgent.Common/Gallery/CenteredViewPresentationReader.cs)

## Phase 5 — Configured cadence, Silo durability and resource budgets (#1395)

Set `phases.configuredCadence.declaredProfiles` to `["w1"]`, `["w2"]` or
both. List every other profile in `unqualifiedProfiles` and use an empty list
there for a dual-profile claim. A #1975 receipt covers one camera and rig.
For a dual-profile claim, retain applicable receipts for both rigs, indexing
the extra receipts in `additionalFiles` and mapping them to their profiles in
`workloadPlan`. Run sequential baseline and satellite-enabled arms within
the run window for every declared profile. Keep sustained, predeclared dark
capture blocks with ordinary storage and background load. Phase 5 passes
when every declared profile meets the gates in both arms. Include both arm
summaries for each declared profile when reporting `results`. If a summary
is unavailable, omit `results`, retain the partial traces and record the gap
and any observed acceptance violation in the phase note. Use `fail` for the
cadence phase and run when a deliberately degraded exposure yields an
incomplete required result. The validator enforces those verdicts when an
arm summary reports the incomplete result.
For Pi 5 ARM64 or a W6 claim use separately observed native hardware and the
declared workload. Record any separately authorized coverage with the exact rig.
[Performance workloads](../planning/performance-validation.md#2-canonical-workloads)

| Profile | Native bin-1 raw | Start schedule |
| --- | --- | --- |
| W1 | ASI174, 1936 × 1216 Mono16, 3,872-byte stride, 4,708,352 bytes | Five-second minimum start interval |
| W2 | ASI178, 3096 × 2080 Bayer RGGB16, 6,192-byte stride, 12,879,360 bytes | Five-second minimum start interval |

1. Start with a known backlog and continuous acquisition on the approved
   schedule. Use at least two warm-up frames for causal context, at least
   30 scored captures per arm and actual successor buffers after the scored
   interval. Keep enough trailing slots to observe N+2 for the last scored
   centered reference. Apply the longer sustained window frozen in the
   workload. Record `observedSeconds` as monotonic elapsed time for that
   arm's capture block, including the counted warm-up and successor captures.
   Run the degraded-input drills in the frozen scored slots within that block
   and include those captures in the same cadence and duration checks.
   Record the drain separately. Use a positive `budgets.maxStartIntervalSeconds`
   at least as large as `targetIntervalSeconds`. CameraAgent schedules each
   start from the previous actual start. In a passing arm the scheduled and
   completed counts are equal and lie within the inclusive bounds
   `floor(observedSeconds / budgets.maxStartIntervalSeconds)` and
   `floor(observedSeconds / targetIntervalSeconds) + 1`.
   Use the per-start trace to verify each actual start interval against the
   frozen bounds and each start's jitter against the frozen tolerance. Require
   `cadenceViolationCount == 0`.
   Record commanded and actual shutter, readout, scheduling jitter,
   completed-buffer gaps, throughput, and every expected, completed and
   reopened capture. Reconcile scheduled minus completed as dropped captures.
   A queue stall, hidden skip, cadence change or scope reduction is a
   violation even when the resulting sample has a good p95.
2. From the actual monotonic buffer return, poll for exact capture-bound raw
   and complete required local products. For the enabled profile include the
   prediction, causal detector outcome and any required current-exposure
   assessment and rendered overlay. A verified zero-candidate detector result
   can be complete. An incomplete, missing or late required result is a
   deadline miss. Incomplete results from deliberately degraded input count
   against the five-second qualification even when the incomplete status
   was published on time. Score every deliberately degraded exposure in the
   arm's capture block. Count each in both `degradedInputCaptureCount` and
   `scoredCaptureCount`, regardless of completeness. Count each degraded-input
   incomplete once in `degradedInputIncompleteCount` and `deadlineMissCount`.
   A cadence pass requires at least one degraded-input capture in each
   declared enabled arm and zero deadline misses and degraded-input
   incompletes in both arms of every declared profile. [Roy's #1395 ruling](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-7341962493)

   Reopen and checksum the exact current artifacts. Include hash,
   admission, queue wait, preparation, compute, render, commit and local
   readback. Retain the last negative and first positive poll and score
   conservatively using the upper latency bound. Reject a deadline-straddling
   observation for a passing claim. Use a real sentinel for the last actual
   arrival cutoff. Require zero misses and `T_complete < min(T_next_buffer,
   T_buffer + 5 s)`. Report per-arm nearest-rank p50, p95 and maximum on
   complete observations with explicit counts for all missing/incomplete
   observations. Retain non-complete status readback times in the trace.
   The manifest's Phase 2 p95 is the highest enabled-arm p95 among declared
   profiles. Its ceiling is `<= 5.0 s`. A result at the exact per-frame
   cutoff is late.
   [Causal timing](../validation/satellite-cadence-1395.md#timing-and-evidence)
   · [Installed scoring](../validation/satellite-cadence-1395-installed.md#measurements)
3. Follow the committed centered closure for each declared reference across
   the five scheduled offsets `N−2…N+2`. Use the frozen +2 slot's capture and
   evidence cutoff when eligible. A missing, rejected or expired slot settles
   with its own reason at the valid disposition/cutoff. Do not substitute the
   next convenient buffer. Record the closure identity, all slot states, actual
   contributing capture IDs and registration/fallback disposition. Record +2
   arrival or applicable cutoff to closure separately from closure to first
   reopenable base and to each required drawable layer. An already-visible
   single can be a settled fallback at zero wait from closure, with its
   original issuance retained. Preserve late layer enrichment on the same
   archive lineage and check it cannot delay the base. Count zero early
   closures or required centered budget misses. Require drawable evidence in
   each enabled arm. Centered refinements contribute zero credit to causal
   deadlines. [Frozen-slot scheduler](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CenteredWindowScheduler.cs)
   · [Silo catalog reopen](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloCatalog.cs)
4. Sample host CPU, managed allocations, initial/peak CameraAgent RSS and
   minimum available RAM, physical free space by mount, exact-version GET/HEAD
   counts and bytes, spool peak and Silo object/version deltas. For admission
   and active lanes retain queue count, logical bytes, oldest age and slope
   across the window. Sample CameraAgent and Silo together for host pressure.
   Run the approved real refresh, planning, notices and ordinary permitted
   retention concurrently and log observed work and contention. Keep network
   refresh and full fit jobs outside synchronous capture. With initial expiry
   held, use the authorized read-only retention inventory and record any
   unexercised production contention. [Contention baseline and fault controls](../validation/satellite-cadence-1395-contention.md)
5. Drain from the final completed buffer until raw admissions, required
   processing, transient frame work and open Silo publication groups have
   settled. Record remaining retained candidate context separately. Use at
   most the installed fixture's **60 s** drain guard and **2 GiB** spool
   limit. Freeze tighter limits if required by the site. The **1.5 GiB RSS
   growth** value is a provisional comparison target from the installed
   fixture. Declare the actual CPU/RSS/RAM/disk and separate closure-to-base
   and closure-to-drawable budgets before capture. Slice 1's **1 s base /
   2 s layer** tests are fixture budgets. Retain explicit capacity/cancellation
   status, exact raw reopen after restart and return to the original
   configuration. The staged W2 correction's 150 s drain allowance is
   specific to Coverlet-instrumented W2. Use the 60 s guard or the tighter
   site budget for this live protocol. [Installed guard and measurements](../validation/satellite-cadence-1395-installed.md#workload)
   · [Centered fixture limits](../validation/satellite-cadence-1395.md#deterministic-faults)
6. Exercise cold startup, overload, cancellation and restart with the
   declared durations and the active storage layout. Schedule cold startup
   before the capture block and restart after it. Exercise the deliberately
   degraded-input drills in scored slots within the applicable arm. Check
   that capacity and incomplete outcomes are explicit, exact raw admissions
   remain readable and pending work resumes or expires within its original
   bound. Reopen one exact raw and centered revision after restart. Run a
   healthy successor control and record its fresh identity and publication
   time. Record the capture owner's recovery signoff in the cadence artifact.

The capture-control meter reports
`camera_agent.capture_control.segment.duration` and
`camera_agent.capture_control.start_jitter`. Processing reports
`camera_agent.processing.recipe.duration` and
`camera_agent.processing.persistence.duration`. Use these to attribute a
miss alongside the per-capture trace. Do not combine histogram buckets with
poll timings to infer an exact frame deadline. [Capture telemetry](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/CaptureControlTelemetry.cs)
· [Processing telemetry](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureProcessingTelemetry.cs)

## Seal and review the evidence

Create one private evidence bundle per claim. Put the release identifiers and
five phase outcomes in the manifest. Set `executionMode` to `live-sky-canary`
for installed observations and `synthetic-example` for a fixture. Use the
schema's fixed `disclaimer` for a synthetic example. Record the actual
`virtualization` as `none` for bare metal, `kvm`, `other` or `unknown`.
Use `window.startedUtc` and `window.endedUtc` to bracket the run in UTC,
including the successful refreshes and all recorded arm blocks.

File paths are slash-separated relative to the bundle root, with ASCII
letters, digits, dots, underscores and hyphens in each segment and an
alphanumeric first character. Use separate paths for each independently
recorded artifact, including equal-byte SVG copies. The manifest is an index.
Retain the exact artifacts it indexes and put representative raw/derived
images, logs and other supporting files under `additionalFiles`. Compute
SHA-256 over bytes as stored, without canonicalizing exported files or
replacing exact Silo versions.

- The three prerequisite roles and `softwareCloseout` identify the exact
  signed or operator-verified receipts. `workloadPlan` holds the sealed plan
  and the observer, commands, budgets and review criteria.
- The five phase-named roles contain their execution traces, timestamps,
  expected and observed outcomes, thresholds and reproduction commands. In
  `configuredCadence` include the per-capture and per-window monotonic traces,
  object-version receipts, resource series, scheduled/observed dispositions and
  the per-arm summaries from which the manifest was calculated. Record the
  degraded input, required-product completeness, cutoff and miss disposition
  for each affected capture. Retain monotonic ticks, frequency and clock
  domain for elapsed times alongside UTC lineage. Compare ticks only within
  the same host and uninterrupted
  clock domain. The sum of the sequential arm durations must fit within
  the run window.
- Match all phase results to the collected artifacts. Record both a phase
  verdict and the run verdict. A passing phase requires `results` that meet
  its gates even when the run is blocked or failed. Where a phase stopped
  before summary measurements could be made, omit `results` and explain the
  gap in that phase's `note`. A passing run requires five passing phases,
  `live-sky-canary`, bare metal, `software` and the full artifact set for
  the declared profiles. The run verdict is `fail` exactly when at least one
  phase fails.
  Summarize missing evidence or the failed gate in the run's `note` for a
  blocked or failed run.
  The authorized operator and independent evidence reviewer record their
  identities, decision, scope and UTC in the private bundle. They verify
  real-hardware identity, attested release, receipt applicability, coverage,
  scientific results, traces and the derived summaries before signing off.

Validate with the [Draft 2020-12 schema](installed-sky-context-evidence.schema.json)
and the following Python 3.9+ validator on Linux. Install
`jsonschema >= 4.0` in the validation environment. Use the inline validator
for full validation. It implements the schema's `x-countOrder` keyword to
enforce `0 <= degradedInputIncompleteCount <= degradedInputCaptureCount <= scoredCaptureCount`.
The checker accepts the CameraAgent RFC 3339 profile with offsets and zero or
1–9 fractional digits.
It checks calendar validity with Python's datetime. Record leap-second
provenance in the time inputs, since the timestamp profile uses ordinary
seconds 00–59. Use finite floating-point values in double range. The validator
keeps their decimal values for exact comparisons. Exit `0` means that the
bundle is structurally valid and internally consistent, and the printed
`verdict` gives its recorded outcome. The synthetic example hashes the schema
file to demonstrate digest verification. Use this directory as the example's
bundle root. [Synthetic example](examples/installed-sky-context-evidence.example.json)

```python
import argparse
from contextlib import ExitStack
from datetime import datetime, timezone
from decimal import Decimal, DecimalException
from fractions import Fraction
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat

from jsonschema import Draft202012Validator, FormatChecker
from jsonschema.exceptions import SchemaError, ValidationError
from jsonschema.validators import extend


def reject_constant(token):
    raise ValueError(f"Invalid JSON numeric constant {token}")


def parse_finite_decimal(token):
    approximate = float(token)
    if not math.isfinite(approximate):
        raise ValueError(f"JSON number exceeds finite double range: {token}")
    value = Decimal(token)
    if approximate == 0 and value != 0:
        raise ValueError(f"JSON number underflows double range: {token}")
    return value


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key {key!r}")
        result[key] = value
    return result


def load_json(path):
    return json.loads(Path(path).read_bytes().decode("utf-8"),
                      parse_constant=reject_constant, object_pairs_hook=unique_object,
                      parse_float=parse_finite_decimal)


def is_integer(checker, value):
    if isinstance(value, Decimal):
        return value == value.to_integral_value()
    return Draft202012Validator.TYPE_CHECKER.is_type(value, "integer")


def validate_count_order(validator, fields, instance, _schema):
    if not validator.is_type(instance, "object"):
        return
    for lower, upper in zip(fields, fields[1:]):
        lower_count, upper_count = instance.get(lower), instance.get(upper)
        if (validator.is_type(lower_count, "integer") and validator.is_type(upper_count, "integer")
                and lower_count > upper_count):
            yield ValidationError(f"{lower} exceeds {upper}", path=(lower,))


ExactValidator = extend(
    Draft202012Validator,
    validators={"x-countOrder": validate_count_order},
    type_checker=Draft202012Validator.TYPE_CHECKER.redefine("integer", is_integer),
)
formats = FormatChecker()
timestamp = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]([0-9]{2}:[0-9]{2}:[0-5][0-9])"
    r"(?:\.([0-9]{1,9}))?([Zz]|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)
epoch = datetime(1970, 1, 1, tzinfo=timezone.utc)


def instant_ns(value):
    match = timestamp.fullmatch(value)
    if match is None:
        raise ValueError("Expected a CameraAgent RFC 3339 timestamp")
    date, clock, fraction, offset = match.groups()
    digits = (fraction or "").ljust(9, "0")
    if offset in ("Z", "z"):
        offset = "+00:00"
    # Python 3.9 accepts six fractional digits. Preserve the remaining ns.
    delta = datetime.fromisoformat(f"{date}T{clock}.{digits[:6]}{offset}") - epoch
    return ((delta.days * 86400 + delta.seconds) * 1_000_000 + delta.microseconds) * 1000 + int(digits[6:])


@formats.checks("date-time", raises=(ValueError, OverflowError))
def check_date_time(value):
    if isinstance(value, str):
        instant_ns(value)
    return True


if formats.conforms("2026-02-30T00:00:00Z", "date-time"):
    raise RuntimeError("The date-time checker accepted an impossible calendar date")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def hash_artifact(root_fd, relative_path):
    parts = relative_path.split("/")
    require(all(part not in ("", ".", "..") for part in parts), "Unsafe artifact path")
    with ExitStack() as opened:
        directory = root_fd
        for part in parts[:-1]:
            directory = os.open(part, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW, dir_fd=directory)
            opened.callback(os.close, directory)
        flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
        fd = os.open(parts[-1], flags, dir_fd=directory)
        with os.fdopen(fd, "rb") as file:
            require(stat.S_ISREG(os.fstat(file.fileno()).st_mode), f"Artifact is not a regular file: {relative_path}")
            digest = hashlib.sha256()
            for block in iter(lambda: file.read(1024 * 1024), b""):
                digest.update(block)
            return digest.hexdigest()


def verify_artifacts(artifacts, bundle_root):
    root_fd = os.open(Path(bundle_root), os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        seen = set()
        for role, value in artifacts.items():
            entries = value if role == "additionalFiles" else (value,)
            for entry in entries:
                path = entry["path"]
                require(path not in seen, f"Duplicate artifact path: {path}")
                seen.add(path)
                require(hash_artifact(root_fd, path) == entry["sha256"].lower(),
                        f"SHA-256 mismatch: {path}")
    finally:
        os.close(root_fd)


def verify_cadence(cadence, profiles, passing, run_seconds):
    drops = 0
    total_observed_seconds = 0
    enabled_p95 = []
    for profile in profiles:
        workload = cadence[profile]
        baseline_config = workload["baselineConfigurationSha256"].lower()
        enabled_config = workload["enabledConfigurationSha256"].lower()
        require(baseline_config != enabled_config, f"Baseline and enabled configurations must differ for {profile}")
        target_interval = Fraction(workload["targetIntervalSeconds"])
        budgets = workload["budgets"]
        max_start_interval = Fraction(budgets["maxStartIntervalSeconds"])
        require(max_start_interval >= target_interval, f"Maximum start interval is below the target for {profile}")
        for name in ("baseline", "enabled"):
            arm = workload[name]
            label = f"{profile} {name}"
            observed_seconds = Fraction(arm["observedSeconds"])
            require(observed_seconds <= run_seconds, f"Observed duration exceeds the run window for {label}")
            total_observed_seconds += observed_seconds
            completed = int(arm["completedCaptureCount"])
            scheduled = int(arm["scheduledCaptureCount"])
            scored = int(arm["scoredCaptureCount"])
            require(arm["exactRawReopenCount"] <= completed <= scheduled,
                    f"Inconsistent capture totals for {label}")
            require(arm["degradedInputIncompleteCount"] <= arm["deadlineMissCount"] <= scored <= completed,
                    f"Inconsistent scored counts for {label}")
            require(arm["scoredCenteredWindowCount"] <= completed,
                    f"Scored centered windows exceed completed captures for {label}")
            require(arm["arrivalToPublicationP50Seconds"] <= arm["arrivalToPublicationP95Seconds"]
                    <= arm["arrivalToPublicationMaxSeconds"], f"Unordered latency statistics for {label}")
            require(arm["initialRssBytes"] <= arm["peakRssBytes"], f"Unordered RSS observations for {label}")
            drops += scheduled - completed
            if not passing:
                continue
            require(arm["exactRawReopenCount"] == completed, f"Missing exact raw readback for {label}")
            minimum_starts = observed_seconds // max_start_interval
            maximum_starts = observed_seconds // target_interval + 1
            require(minimum_starts <= scheduled <= maximum_starts,
                    f"Capture count disagrees with the target cadence for {label}: "
                    f"expected {minimum_starts} to {maximum_starts}, got {scheduled}")
            require(scored >= budgets["minimumMeasuredCaptures"] and completed >= scored + 3
                    and observed_seconds >= budgets["minimumWindowSeconds"],
                    f"Missing scored exposure, warm-up, successor or soak coverage for {label}")
            rss_growth = int(arm["peakRssBytes"]) - int(arm["initialRssBytes"])
            require(rss_growth <= budgets["maxRssGrowthBytes"], f"RSS growth exceeded its budget for {label}")
            for observed, limit in (
                ("drainSeconds", "maxDrainSeconds"),
                ("peakSpoolBytes", "maxSpoolBytes"),
                ("peakHostCpuPercent", "maxHostCpuPercent"),
                ("maxClosureToBaseSeconds", "maxClosureToBaseSeconds"),
                ("maxClosureToDrawableSeconds", "maxClosureToDrawableSeconds"),
            ):
                require(arm[observed] <= budgets[limit], f"{observed} exceeded its budget for {label}")
            for key in ("minAvailableRamBytes", "minFreeDiskBytes"):
                require(arm[key] >= budgets[key], f"{key} fell below its floor for {label}")
        enabled_p95.append(workload["enabled"]["arrivalToPublicationP95Seconds"])
    require(total_observed_seconds <= run_seconds, "Combined arm durations exceed the run window")
    require(drops == cadence["droppedCaptureCount"], "Dropped capture count disagrees with the workload totals")
    require(not passing or drops == 0, "Passing verdict requires zero dropped captures")
    return max(enabled_p95)


def verify_assessment_revisions(transient, artifacts):
    original, reopened, retrospective, retried = (transient[key].lower() for key in (
        "originalRevisionSha256", "reopenedOriginalRevisionSha256",
        "retrospectiveRevisionSha256", "retriedRevisionSha256",
    ))
    require(transient["originalRevisionShaPreserved"] and transient["originalRevisionOverwrittenCount"] == 0
            and original == reopened and original != retrospective and retrospective == retried,
            "Assessment revision or retry identities disagree")
    for role, identity in (("originalRevision", original), ("reopenedOriginalRevision", reopened),
                           ("retrospectiveRevision", retrospective)):
        require(artifacts[role]["sha256"].lower() == identity, f"Assessment digest disagrees with {role}")


def verify_measured_association(association, profiles, artifacts):
    require(association["centroidRmsPixels"] <= association["maxCentroidRmsPixels"]
            and association["medianMeasuredSnr"] >= association["minMedianMeasuredSnr"],
            "Measured centroid RMS or SNR failed its declared limit")
    require(association["replaySvgByteIdentical"] and association["replaySvgMismatchCount"] == 0,
            "SVG replay did not preserve bytes")
    for profile in profiles:
        hashes = {artifacts[f"{profile}{state}Svg"]["sha256"].lower()
                  for state in ("Published", "Reopened", "Replayed")}
        require(len(hashes) == 1, f"Published, reopened and replayed SVG differ for {profile}")


def verify_semantics(manifest):
    phases = manifest["phases"]
    has_failed_phase = any(phase["verdict"] == "fail" for phase in phases.values())
    require((manifest["verdict"] == "fail") == has_failed_phase,
            "The run verdict must be fail exactly when a phase fails")
    start = instant_ns(manifest["window"]["startedUtc"])
    end = instant_ns(manifest["window"]["endedUtc"])
    require(start <= end, "The run window ends before it starts")
    run_seconds = Fraction(end - start, 1_000_000_000)

    orbital = phases["orbitalCatalog"]
    if "results" in orbital:
        results = orbital["results"]
        first, last = (instant_ns(results[key]) for key in ("firstRetrievedUtc", "lastRetrievedUtc"))
        require(first <= last, "The retrieval observations are out of order")
        fetch_gaps = int(results["successfulFetchCount"]) - 1
        require(Fraction(last - first, 1_000_000_000) >= fetch_gaps * Fraction(results["minimumAttemptGapSeconds"]),
                "The refresh span is shorter than the successful fetch count and minimum attempt gap allow")
        if orbital["verdict"] == "pass":
            require(start <= first < last <= end, "Passing refresh evidence requires two acquisitions within the window")

    cadence = phases["configuredCadence"]
    profiles = cadence["declaredProfiles"]
    propagation = phases["propagationTiming"]
    cadence_results = cadence.get("results")
    propagation_passes = propagation["verdict"] == "pass"
    require(not propagation_passes or cadence_results, "Passing Phase 2 requires Phase 5 cadence results")
    if cadence_results:
        worst_p95 = verify_cadence(cadence_results, profiles, cadence["verdict"] == "pass", run_seconds)
        if "results" in propagation:
            withheld_count = propagation["results"]["withheldTimeCaptureCount"]
            enabled_degraded_count = sum(
                cadence_results[profile]["enabled"]["degradedInputIncompleteCount"] for profile in profiles
            )
            require(withheld_count <= enabled_degraded_count,
                    "Withheld-time captures must be included in enabled-arm degraded-input incomplete counts")
        if propagation_passes:
            require(propagation["results"]["arrivalToPublicationP95Seconds"] == worst_p95,
                    "The Phase 2 p95 must equal the highest declared enabled-arm p95")

    artifacts = manifest["artifacts"]
    transient = phases["transientCorrelation"]
    if transient["verdict"] == "pass":
        verify_assessment_revisions(transient["results"], artifacts)
    association = phases["measuredAssociation"]
    if association["verdict"] == "pass":
        verify_measured_association(association["results"], profiles, artifacts)


def validate(schema_path, manifest_path, bundle_root):
    schema = load_json(schema_path)
    Draft202012Validator.check_schema(schema)
    manifest = load_json(manifest_path)
    ExactValidator(schema, format_checker=formats).validate(manifest)
    verify_semantics(manifest)
    verify_artifacts(manifest["artifacts"], bundle_root)
    return manifest


def main():
    parser = argparse.ArgumentParser(description="Validate a sealed installed sky-context evidence bundle.")
    parser.add_argument("schema")
    parser.add_argument("manifest")
    parser.add_argument("bundle_root")
    args = parser.parse_args()
    try:
        manifest = validate(args.schema, args.manifest, args.bundle_root)
    except (OSError, ValueError, DecimalException, SchemaError, ValidationError) as error:
        parser.exit(1, f"Invalid evidence: {error}\n")
    print(f"Valid evidence for {manifest['runId']} ({manifest['executionMode']}, verdict={manifest['verdict']})")


if __name__ == "__main__":
    main()
```

Save the validator as `$VALIDATOR` in a private directory with mode `0700`.
On Python 3.11+, `python3 -P` can also prevent the script directory from
being prepended to the import path. Use `python3 -I` where the isolated
interpreter can import the installed `jsonschema` package. Run the example
from the repository root.

```bash
bundle=docs/satellite-qualification
python3 "$VALIDATOR" "$bundle/installed-sky-context-evidence.schema.json" \
  "$bundle/examples/installed-sky-context-evidence.example.json" "$bundle"
```
