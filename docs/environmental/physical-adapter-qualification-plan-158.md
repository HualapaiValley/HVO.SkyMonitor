# Physical environmental adapter qualification for CameraAgent

This protocol defines the evidence needed for RM-009, [issue #158](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/158).
The adapter and simulator software shipped in [#1727](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1727).
The November 11 issue disposition carries the remaining station, IR, SQM and
live-provider checks from #1089–#1092 on #158. Physical operation, live-provider
enablement and production hardware/provider selection each require explicit
operator activation. This protocol records the qualification procedure.
[Roadmap](../roadmap.md) · [Project plan](../project-plan.md)

The implementation references below were checked at `development/v1` commit
`d3b50bacf0f06f890b4454466cc2a85bf34a9d05`. Use the source revision of the
build being qualified to confirm any changed settings or contracts. Follow the
configuration and startup procedures in the [source adapter runbook](../runbooks/environmental-source-adapters.md).

## Architecture and ownership

Standalone CameraAgent runs the source schedule or capture trigger in
CameraAgent.Common. `EnvironmentalSourceFactory` resolves each configured
`IEnvironmentalSource`. The adapter normalizes its input into an immutable,
targetless `EnvironmentalObservationFactV1` with source provenance, sample
timing and validity. `EnvironmentalAcquisitionCoordinator` passes the fact to
`IEnvironmentalObservationPublisher`. `EnvironmentalObservationPublisher`
acknowledges a local SQLite commit or exact duplicate. `EnvironmentalAssociationService`
selects retained evidence for the rig and exposure and stores the association
for local history and processing inputs. CameraAgent can operate this entire
path at the edge.
[Factory](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalSourceFactory.cs) · [Acquisition](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAcquisitionCoordinator.cs) · [Publisher](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalObservationPublisher.cs) · [Association](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAssociationService.cs)

- #103 owns storage-neutral facts, units, identity and provenance. Keep drivers,
  wire protocols, provider SDKs and credentials inside the CameraAgent child
  adapter or its edge transport. The hardware seam is `IEnvironmentalDevice`.
  `AgentCore` and `Processing` keep their shared contracts storage- and transport-neutral.
  [Observation contract](../contracts/environmental-observation-v1.md) · [Device seam](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalDevices.cs)
- #157 established CameraAgent publication and durability. #1943 covers atomic
  settlement of a held startup poll through the local publisher and SQLite
  store. A test of ordinary publication alone leaves the held-poll case unproven.
  [#157](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/157) · [#1943](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1943)
- #105 owns host-neutral image assessment and its artifact, recipe and algorithm
  lineage. Use its outputs for downstream processing or a separately approved
  subsequent-capture policy. Preserve the image product, the thermal-sensor
  estimate and the raw physical facts as independently attributable evidence.
  [#105](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/105) · [Cloud assessment contract](../contracts/cloud-assessment-v1.md)

Deliver or enable the outstanding transports and provider integrations as
separately scoped changes. Start from the delivered #103/#157/#209 contracts
and the #1943 journal regression baseline. Validate each transport on a
disposable instance before combining sources and enabling any capture-control
policy. Track the four remaining profile gates on #158, including the interval
policy follow-up [#1735](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1735).

## Prepare the run

1. Record the activation reference, build commit and version, environment and
   rig aliases, adapter and firmware revisions, transport/profile, calibration
   or reference instruments, and start/end UTC. Confirm which profiles and
   transport variants the activation covers. Use a disposable CameraAgent state
   root for faults and restarts. Record the ordinary configuration and how to
   restore it. Use the local Environment page or authorized environmental
   `/sources`, `/attempts`, `/history` and `/captures/{captureId}/associations`
   reads under `/api/v1/operations/environmental`. Use consistent aliases when
   exporting those results. [Operations endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentEnvironmentalOperationsEndpoints.cs)
2. Before starting, agree the session duration, minimum eligible sample and
   exposure counts, reference tolerances, acceptable clock uncertainty and
   recovery deadline for each profile. Record an environmental-disabled
   baseline and an enabled run on the same rig, cadence, exposure workload
   and processing graph. Define permitted p95 and maximum capture-start slip,
   missed slots, read latency and queue/backlog bounds up front. Measure
   durations with a monotonic clock and correlate events with UTC. Set the
   latency budget for the complete decision path, including preparation and
   settlement, when qualifying a pre-exposure gate. Use the existing 2,000 ms
   pre-capture ceiling and a smaller budget when the rig cadence requires it.
3. Record `CameraAgent:EnvironmentalAcquisition` settings including `Enabled`,
   `MaximumConcurrency`, `QueueCapacity`, `SourceTimeoutMilliseconds`,
   `BeforeCaptureWaitMilliseconds`, `RetentionDays`, `RetentionBatchSize`,
   `MaximumHistoryCount` and `MaximumHistoryBytes`. For each source record
   `Type`, `Kind`, `Required`, `Triggers`, `ScheduleEpochUtc`, `PeriodSeconds`,
   `EveryNthCapture`, `ValidForSeconds`, `StaleAfterSeconds`, rig scope and
   redacted `Options`. For online weather, use a nonempty
   `WeatherSourcePriority` to rank the configured source IDs for each kind.
   Exercise configuration rejection for stale duration above validity,
   invalid triggers and missing provider
   confirmation. Record expected retry spacing, terminal/unavailable outcomes
   and which policy, if any, consumes a reading before shutter dispatch.
   `Required` defaults to `true` and contributes to source health. An explicit
   control policy is needed to inhibit the shutter on missing evidence.
   [Configuration](../../src/HVO.SkyMonitor.CameraAgent.Common/Options/CameraAgentHostOptions.cs) · [Health](../../src/HVO.SkyMonitor.CameraAgent/HealthChecks/EnvironmentalAcquisitionHealthCheck.cs) · [Capture runner](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/CameraModuleRunner.cs)

## Adapter qualification profiles

### Local weather station

Use `LocalWeatherStation` (`LocalWeatherStationSource`), with the approved
bridge transport and `Periodic` polling. With an existing Davis gateway, keep
it as the sole console poller. Run an extended station session under the
predeclared plan. Compare live bridge samples, journal facts and `Measured`
display evidence against the reference readings. Check `AirTemperature`,
`RelativeHumidity`, `AtmosphericPressure` (station pressure), `WindSpeed`,
`WindGust`, `WindDirection`, `PrecipitationRate` and `RainState` for the
fields the station claims. Check conversions and uncertainty, including calm
wind with unavailable direction. Treat point fields as instantaneous. Require
the actual bridge `EnvironmentalDeviceSample.ObservedFromUtc` for rain rate
and its sample time as the interval end. Cause or replay a gauge reset on the
qualification transport and verify rain rate stays unavailable until a fresh
valid interval. Disconnect and stall the physical transport while capture
continues. Require explicit unavailable or timeout evidence, no manufactured
scalar and recovery only after a new qualifying sample.
[Station adapter](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/LocalWeatherStationSource.cs) · [Bridge and units](../runbooks/environmental-source-adapters.md#hardware-transport-and-simulation)

### Sky-temperature and IR cloud sensor

Use `InfraredSky` (`InfraredSkySource`) with the sky-facing IR bridge and
`Periodic` polling. Compare raw `Measured` `SkyTemperature` (apparent sky
radiative temperature) and `AirTemperature` (ambient) in `DegreesCelsius`
with separately identified reference readings. Exercise the site-approved
calibration and clear, cloudy and transitional conditions. Show the `Derived`
`CloudCover` fraction recomputed from the two committed input references and
the `sky-ambient-linear-v1` model, `clearDeltaCelsius` and `cloudyDeltaCelsius`.
Verify the input rows carry `readingRole: "lineage-input"` and stay out of
primary selection. Where enabled, check separate `RainState` and
`SkyBrightness` readings. Verify rain and bridge-controlled drying/warm-up,
including rain taking precedence during drying and `wet-sensor-drying` for
false or absent rain while drying. Verify failed input publication leaves the
cloud result unavailable. Capture a same-exposure thermal/image comparison
under Phase D and retain both lineages with the site thresholds and tolerance
results. [IR adapter](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/InfraredSkySource.cs)

### SQM meter

Use `SkyQualityMeter` (`SkyQualityMeterSource`) on each activated LAN or USB
transport. Compare real `rx` responses and journaled `Measured` `SkyQuality`
in `MagnitudesPerSquareArcsecond` with the paired exposures. Record the
meter's integration bounds (`ObservedFromUtc` through `ObservedThroughUtc`)
and keep `SensorTemperatureCelsius` as sample metadata. Verify saturation,
`sqm-frequency-mode`, malformed and out-of-range readings remain unavailable.
Compare `BeforeCapture` (`capture-before`) and `AfterCapture` (`capture-after`)
in separate scenarios so their timing and attribution can be verified. Report
whether the sample precedes, overlaps or follows exposure, and the interval
gap and freshness. The sampled `environment.association.interval` trace uses
`sqm-validity-interval-diagnostics-v1`. Retain the trace with the association
because the current policy label is diagnostic only. In a touching half-open
interval case, the sample precedes exposure with zero gap.
[SQM adapter](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/SkyQualityMeterSource.cs) · [Interval diagnostics](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/SqmAssociationIntervalDiagnostics.cs)

- **Optional association.** With `Required: false`, show shutter dispatch
  continues on missing/timeout within the declared cadence budget. Verify the
  capture-specific unavailable result or bounded pending receipt, and prove
  another successful poll cannot fill the failed capture slot. Show an
  optional successful sample associated by its original interval and identity.
- **Required capture control.** Qualify a build with an explicitly activated
  SQM decision in the actual pre-shutter path. Record the policy version,
  decision, qualified fact reference and decision time for each attempt.
  Demonstrate a fresh qualifying physical sample permits dispatch, and that
  missing, stale, late, contradictory, saturated or timed-out evidence fails
  closed for that attempt. Prove the permit precedes actual shutter start
  after accounting for clock uncertainty, that a late read cannot change the
  decision, and that every decision meets the predeclared wait and cadence
  bounds. Count policy inhibitions separately from unintended missed slots.
  The baseline bridge provides a bounded optional wait and evidence for local
  association. `Required: true` alone supplies health/readiness semantics.
  A build with only that bridge leaves the required control gate blocked.
  [Capture trigger bridge](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalCaptureTriggerBridge.cs) · [Capture runner](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/CameraModuleRunner.cs)

### Online weather provider

Use `OnlineWeather` (`OnlineWeatherSource`, `WeatherProviderClient`) only with
`Periodic`. Qualify each activated `WeatherProvider` profile with its intended
live station. Confirm station/source, terms, attribution, schema, sample
cadence and update age before enabling. `Nws` uses the pinned latest-station
observation resource and descriptive User-Agent. `Hvo` requires the operator's
anonymous HTTPS station confirmation (`HvoStationConfirmed`).
`OnlineWeatherSource` validates a minimum period and exact stale and validity
windows in seconds, with `300/5400/7200` for `Nws` and `60/300/900` for `Hvo`.
Use provider terms and documented limits for the live exercise. NWS does not
specify a fixed public rate limit. Retain the evidence for the request budget
that applies to the run.
[Online source](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/OnlineWeatherSource.cs) · [Provider configuration](../runbooks/environmental-source-adapters.md#online-weather)

Check that `Imported` facts retain provider sample time, attribution and
canonical units, including WMO unit validation for NWS and `SeaLevelPressure`
for HVO's corrected barometer. Absent fields stay missing. Forecasts and
deferred providers remain outside this profile. Run multiple observation kinds
from the same request identity, change exposure cadence and count actual HTTP
requests. Require zero exposure-triggered calls. Check validator reuse
(`ETag`/`If-None-Match` and `Last-Modified`/`If-Modified-Since`), `304` without
time or validity renewal, and unusable cache after failure or cold restart.
Exercise a controlled provider response for header and fault cases that the
live endpoint does not produce. Identify fixture cases in the report and
use the real endpoint for station/schema, ordinary polling and end-to-end
`Imported` evidence. Do not generate traffic to provoke provider throttling.
[Request cache](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/WeatherProviderClient.cs) · [Bounded HTTP transport](../../src/HVO.SkyMonitor.CameraAgent.Common/SpaceWeather/Fetch/BoundedHttpClient.cs)

Both shipped profiles are key-free. Keep any future authorized provider
credential in an edge-only secret store, never in fact provenance, settings
exports, the journal payload, logs, traces, or submitted artifacts. Record
only header presence, status, timing and approved attribution in wire evidence.
Use dummy canaries to detect egress of credential-shaped values across these
surfaces. Check redirects and errors for leakage and restore normal network
access after the controlled test.

## Phase A — Contract and provenance integrity

1. Read committed facts through the local history/association interfaces and
   check identity, unit, quality (`Good`, `Unknown`, `Suspect`) and provenance.
   Compare physical `Measured`, provider `Imported`, thermal `Derived` and
   a `Simulated` fixture. For classes outside the executed profiles, use
   separately qualified facts or labeled software controls. `Manual` is a
   distinct contract class outside these profiles. Raw IR temperature and
   ambient temperature use different kinds. A thermal calculation from
   simulated inputs stays `Simulated`. Verify a simulation-to-transport change
   keeps old simulated history under a separate source identity. Physical IR
   derivation must resolve both input pairs of `SourceIdentitySha256` and
   `ObservationId` to already committed rows.
   [Fact source](../../src/HVO.SkyMonitor.Processing/EnvironmentalObservationContracts.cs) · [Adapter identity](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAdapterSource.cs)
2. The adapter emits `environmental-observation-v3` through the
   `EnvironmentalObservationFactV1` type. V3 adds `SkyTemperature`,
   `SeaLevelPressure` and typed sample metadata while retaining v1/v2
   serialization and identity compatibility. Verify rejection of the new
   kinds/metadata in older envelopes and an unchanged retained legacy hash in
   a software control. Compare `ObservedAtUtc` to the authoritative sample
   time and `Value.Metadata.DeviceReceivedAtUtc` to actual hardware receipt.
   Record the measured clock offset and uncertainty in the report. Qualify
   this separately from numeric `Value.Uncertainty` and the code's 120-second
   future-sample guard. Check that either both interval endpoints are present
   or both absent. Exercise delayed, out-of-order, future, stale, expired and
   missing readings. Test the half-open validity window
   `[ValidFromUtc, ValidThroughUtc)`. A point at `StaleAfterUtc` is stale and
   an exposure ending there can still be `Fresh`. Ordinary association can
   return `Stale` when the validity window still covers or only partly overlaps
   the exposure. With no eligible candidate, the result is `Missing`. For
   kinds using real weather priority, the configured fallback considers only
   fresh coverage. Include a reading whose validity ends at exposure start
   and confirm it is excluded for that exposure.
   [Observation contract](../contracts/environmental-observation-v1.md) · [Weather selection](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalReadingSelection.cs)
3. Introduce disagreeing same-kind inputs. Record each source/content identity
   and the selected and conflicting evidence references before and after a
   priority change. For explicitly ranked weather, verify the first eligible
   `Good` or `Unknown` `Measured` or `Imported` source wins, and an unavailable
   source gives way to the next eligible source. Equally ranked disagreement
   under the ordinary policy yields `Contradictory` when uncertainties do
   not overlap (or rain booleans differ). Keep both history rows and the
   previous completed association unchanged. Reject overwrites, averaging or
   attributing a selection to a source that failed for that capture.
   [Association](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAssociationService.cs)

## Phase B — Acquisition modes and capture cadence

Run the following matrix with applicable sources and the current activation.
Use labeled software controls for scheduler routes beyond a profile's deployed
triggers. Record the expected, observed and inapplicable cases with reasons.

| Mode | Current entry point | Evidence to accept |
| --- | --- | --- |
| disabled | `Enabled: false` with empty `Sources` | No source reads, poll claims or provider wire calls. Capture cadence baseline continues. `disabled` is configuration state. |
| periodic | `Periodic` in `EnvironmentalAcquisitionTrigger`, `ScheduleEpochUtc`, `PeriodSeconds` | Scheduled due/start/completion and actual sample time remain distinct. Changing capture cadence leaves the source schedule independent. Late reads retain source time. Concurrent provider kinds share a request budget. |
| capture-before | `BeforeCapture`, `EnvironmentalCaptureTriggerBridge.BeforeCaptureAsync` | Join the claim and receipt to the raw capture by `acquisitionAttemptId` and record actual dispatch. `BeforeCaptureWaitMilliseconds` accepts 0–2000 ms (default 250 ms). A positive value bounds the optional caller wait and read budget. Zero skips the optional completion wait. Short wait expiry can leave work pending. The shared two-second storage deadline or preparation refusal can fence the affected before-capture sources. |
| capture-after | `AfterCapture` in `EnvironmentalAssociationCaptureLaneHandler`, anchored at readout completion | Record the new attempt against the capture, and retain the actual sample interval. A later sample can inform history or a later exposure, with no forced association to the earlier exposure. An overlap in measured time does not imply a pre-shutter decision. |
| every-Nth-capture | `EveryNthCapture`, `EnvironmentalSourceConfiguration.EveryNthCapture` | Verify positive capture-sequence modulo N, including adjacent unselected captures. Attribution follows the durable lane and exact capture identity. |
| regime-change | `RegimeChange`, `EnvironmentalCaptureTriggerBridge.AfterCaptureAsync` and persisted capture regime | Record a real transition, same-regime control and replay or restart. Verify coalesced work settles within the declared bounds, including with no subsequent trigger. |
| on-demand | `OnDemand`, `EnvironmentalOnDemandAcquisitionService` | Authorized requests are leased, identical idempotent requests replay the receipt, and conflicts are refused. Verify independent operation from capture and rejection for `OnlineWeather`. |

Under concurrent triggers and journal pressure, record peak in-flight reads,
queue depth for each bounded queue, coalesced/refused work and capture outcomes.
Verify one in-flight read per source ID and the global `MaximumConcurrency`
limit. Check that short caller waits do not cancel tracked work that follows
an already in-flight read. Verify preparation, capture acquisition and deferred
work make bounded progress and no provider is polled on exposure. Compare
p95/worst observed exposure-start slip and omitted slots to the disabled
baseline and declared budget, with controls for overlapping acquisition and
readout. In particular, verify the required SQM policy before actual shutter
start and association evidence after dispatch as separate timelines.
[Scheduler](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAcquisitionService.cs) · [After-capture lane](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAssociationCaptureLaneHandler.cs) · [On-demand operation](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalOnDemandAcquisitionService.cs)

## Phase C — Failure, backoff and restart recovery

1. With acquisition and capture steady, disconnect each physical transport,
   stall a read and cancel a read with service shutdown. Compare attempt
   outcomes `Missing`, `Failed`, `TimedOut` and `Coalesced` with successful
   `Produced` and exact `Duplicate` outcomes. Capture the reason, duration,
   sample age, recovery time and retry count. Verify the source honors
   `SourceTimeoutMilliseconds` (100–120,000 ms, default 5,000 ms) and the
   applicable pre-capture limit. Confirm cancellation exits without creating
   a current reading. During a fault a failed source's earlier evidence
   remains in history. Show availability recovers on a completed good read.
   Natural periodic retry follows the source schedule. Record any child
   transport's separate retry policy and prove no unbounded retry loop.
   [Coordinator](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAcquisitionCoordinator.cs)
2. Exercise provider `429`, `503` with and without `Retry-After`, DNS loss and
   an interrupted response with a controlled failure source. Record effective
   request spacing and the persisted `NextPollUtc` while changing capture
   cadence and restarting CameraAgent. `WeatherProviderClient` applies at least
   the provider's minimum wire interval. For 429 or a 5xx with `Retry-After`,
   the shared parser clamps the resolved delay to 60–21,600 s, defaulting to
   1,800 s for an absent/invalid value when invoked. Shared HTTP request and
   connect deadlines are 30 s and 10 s respectively, with the shorter linked
   source cancellation budget still effective. Show that in-memory bodies and
   validators restart cold while the reserved provider schedule persists.
   Restore the network and prove normal recovery without re-dating a cached
   sample or exceeding provider terms. [Provider schedule](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/WeatherProviderClient.cs) · [Retry parser](../../src/HVO.SkyMonitor.CameraAgent.Common/SpaceWeather/Fetch/SwpcRetryAfter.cs) · [Transport bounds](../../src/HVO.SkyMonitor.CameraAgent.Common/SpaceWeather/Fetch/SwpcSource.cs)
3. Test #1943 using the shipping `EnvironmentalObservationPublisher`, its
   `IEnvironmentalHeldPollPublisher` capability and `SqliteEnvironmentalObservationStore`.
   Delay deployment-location readiness across the first due slot. Use a
   location effective at that due time for the successful case. On a
   disposable instance, refuse attempt writes while schedule writes remain
   available, then reconcile location readiness with the fault still active.
   Observe the pending slot and bounded retries. Restart during the hold,
   clear the fault and allow settlement, then restart again before the next
   scheduled poll. Take consistent read-only SQLite
   backup snapshots for inspection (include WAL state via the SQLite backup API
   or a stopped, consistent state snapshot). Use the installed baseline's
   `raw/.environment/environmental-observations.db`, journal schema 1
   (`PRAGMA user_version`, application ID `0x4856454E`), with WAL and full
   synchronous durability on the writer. Compare the scoped reads from
   `environmental_observation_journal`, `environmental_acquisition_attempts`,
   `environmental_source_runtime` and `environmental_location_held_polls`.
   Before recovery, require no partial primary fact or success receipt while
   the slot is pending. Independently committed IR inputs can already exist
   and must retain their own lineage. After a successful recovery, require
   one fact, one matching attempt, updated source state and no pending hold
   (the settled marker can remain). After the next restart, recheck the same
   slot with no second success or changed hash. An explicitly settled failure
   may produce an attempt with no fact.
   If neither success nor failure can settle, verify the slot remains
   recoverable, with the 30-second held retry interval and bounded repeated
   logging. Include `PRAGMA integrity_check` (`ok`), `PRAGMA foreign_key_check`
   (zero rows) and counts of missing, duplicated or mismatched settlements.
   Require zero corruption and no dangling lineage. Separately exercise
   capture receipt recovery and verify `environmentalUnavailable` and its
   `environmentalBeforeCaptureSources` snapshot fence the original sources
   after restart, even if there is a late success or the configuration changes.
   [Installer state baseline](../hvo-install-contract.md#cameraagent-state-contract-baseline) · [SQLite store](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/SqliteEnvironmentalObservationStore.cs) · [Held-poll regression owner](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1943)

During Phases B and C export redacted health and runtime evidence. Capture
bounded source state, due-to-start lag, sample age, attempt outcomes, peak
queue/in-flight and journal records/bytes/oldest age, plus recovery drain
time. Use health `environmental-acquisition`, the
`skymonitor.environment.local.*` instruments and `environment.acquire`,
`environment.local.commit` and `environment.associate` spans. Compute per-run
lag and age from the authorized reads/timeline where these are absent as
instruments. Keep runtime labels bounded to documented categories. Inspect
logs, traces, journal fields and artifacts for credentials, URLs, unexpected
identifiers or physical values in diagnostic labels and public health.
[Telemetry definitions](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAcquisitionTelemetry.cs) · [Health aggregates](../../src/HVO.SkyMonitor.CameraAgent/HealthChecks/EnvironmentalAcquisitionHealthCheck.cs)

## Phase D — Image-derived separation

1. For the same captures, record the physical sensor observation identity and
   intervals beside the image-derived result (use a qualified physical source
   as a control if the active profile differs). Run `cloud-assessment` with
   its qualified linear inputs and reference. Capture current/reference
   artifact IDs and SHA-256, calibration and mask lineage, recipe and ordered
   algorithm identities, and the assessment status, quality and result. Pair
   sky-quality comparisons with the meter's `SkyQuality` and integration
   interval. If the build exposes an image-derived sky-quality product,
   retain its own artifact/recipe lineage. Otherwise retain the physical SQM
   reference for future comparison and report the absence of that product.
   Compare the sensor and image cloud results under Phase A time rules and
   record disagreement, including an insufficient-image-evidence case.
   [Cloud assessment contract](../contracts/cloud-assessment-v1.md) · [CameraAgent processing step](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CloudAssessmentCaptureProcessingStep.cs)
2. Compare physical history rows, capture association and immutable raw image
   digests before/after producing or reprocessing the assessment. Require
   zero overwrite or provenance relabeling. Verify earlier capture decisions
   and completed associations are immutable. Record any downstream consumer
   and show any authorized capture-control use occurs on a later capture with
   the cited assessment available before the decision. Keep VirtualSky
   simulated evidence distinct from the image recipe result and from raw
   physical observations. [VirtualSky observation step](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/VirtualSkyCloudObservationProcessingStep.cs)

## Evidence that already exists

These are software regression controls at the reference revision. Execute
relevant controls on the qualification build and identify their input origin
in the phase reports. A fixture tagged `Measured` by a substituted transport
tests fact construction only.

| Control | What the test source covers | Field evidence still required |
| --- | --- | --- |
| [Hardware adapter tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalHardwareAdapterTests.cs), [adapter pipeline tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalAdapterPipelineTests.cs) | Simulators and scripted device seams exercise unit conversion, provenance, temperature lineage, SQM integration, timeout and failure. Pipeline tests retain fixture outcomes and associations in SQLite. | Extended physical station and display, calibrated site IR/drying and paired images, physical SQM transport and shutter decisions. |
| [Online weather tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/OnlineWeatherSourceTests.cs), [scheduling regressions](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalEvidencePipelineIntegrationTests.Scheduling.cs) | Fake HTTP handlers and clocks check normalization, conditional reuse, stale cache, restart scheduling, and bounded sensor reads. | Live station/endpoint and terms confirmation, real periodic wire timing, monitored age and configured priority under the live run. |
| [Deployment boundary tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalDeploymentBoundaryTests.cs), [capture deadline tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalCaptureFailureTests.Deadline.cs), [SQLite store tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/SqliteEnvironmentalObservationStoreTests.cs) | #1943 forces a held slot with the production publisher and SQLite, reopens it without reacquisition, rejects unsupported publication, and bounds fault-injected rereads and logs. Other cases cover contention, durable unavailability, journal schema, idempotence and conflict. | Evidence on the activated device/provider build and the actual service restart path, linked to physical or live-provider samples where applicable. |

## Evidence bundle and verdict

Attach a `manifest.json` to each run, using the
[Draft 2020-12 evidence schema](physical-adapter-qualification-evidence.schema.json).
The [synthetic example](examples/physical-adapter-qualification-evidence.example.json)
illustrates the data shape with fixture digests. Use the following
bundle-relative files. In each profile and phase record case ID, procedure,
input origin (physical, live provider or controlled fixture), expected
threshold/outcome, observed result and supporting rows or timeline. Record a
reason for each incomplete case.

| Manifest role/path | Required content |
| --- | --- |
| `run-configuration` · `run/configuration.json` | Redacted configuration, activation, revisions/calibration or provider attribution, predeclared workload, limits and clock reference. |
| `runtime-signals` · `run/runtime-signals.jsonl` | Sanitized health snapshots, metric samples, traces and log events over baseline, steady load, overload, outage, restart and recovery. |
| `redaction-report` · `run/redaction-report.json` | Export inventory, redaction and canary check methods, counts and disposition. |
| `weather-station` · `profiles/weather-station.json` | Extended session, normalized/reference comparisons, interval/reset cases, and `Measured` display and outage/recovery evidence. |
| `sky-temperature-sensor` · `profiles/sky-temperature-sensor.json` | Calibrated temperature pairs, source references/model thresholds, cloud comparison links and heater/drying outcomes. |
| `sqm-meter` · `profiles/sqm-meter.json` | Replies and timing with transport variant, exposure links, optional behavior, control decision and cadence evidence. |
| `online-provider` · `profiles/online-provider.json` | Station/schema check and sanitized request timeline (statuses, validator presence, sample times, ages, retry deadlines and counts). |
| `phase-a` · `phases/phase-a-contract.json` | Provenance and time boundary table, canonical facts or safe projections with their hashes, conflict/priority outcomes and immutable association checks. |
| `phase-b` · `phases/phase-b-cadence.json` | Mode matrix, baseline and test counts, capture/attempt UTC and monotonic timing, concurrency, queue and request counts. |
| `phase-c` · `phases/phase-c-recovery.json` | Fault, cancellation and restart timeline, read-only journal checks and counts before/after settlement, stale/missing behavior and recovery limits. |
| `phase-d` · `phases/phase-d-image-lineage.json` | Same-capture sensor/image pairs, immutable raw/durable references, distinct lineages and timestamped consumer/decision evidence. |

Export the smallest evidence needed for verification. Use stable non-sensitive
aliases and preserve relevant canonical identities and content digests. Remove
addresses, internal hostnames, LAN IPs, provider URLs, local paths, serials,
account identifiers, API keys, tokens, passwords and credential-bearing headers
from every exported file and the manifest. Keep a count of any runtime leaks
before sanitizing so redaction cannot turn a failed invariant into a pass.
Retain reports and digests in the operator-controlled evidence archive outside
Git, including failed runs, through issue disposition and the approved
retention period. Avoid exporting raw production state databases or HTTP bodies.

For each executed profile, record measured latency (sample count, p95, max and
declared budget), freshness (configured validity/staleness, age, clock
uncertainty and boundary checks), and retry spacing. Record cache checks for
`onlineProvider` and capture-control checks for `sqmMeter`. Use actual enum
names in `acquisitionModesTested` and report disabled behavior in Phase B.
Populate a SHA-256 of each exact redacted artifact in the common `artifacts`
list or its profile or phase `artifact`. Hash the bytes after sanitizing.
From the bundle root, run the command below with Python 3.11+ and `jsonschema`.
Set `SCHEMA` to the path to the schema and keep the bundle root off `PYTHONPATH`.
Safe-path mode keeps the bundle root out of Python's default import path. The
command checks strict JSON, validates UTC timestamps with up to nine fractional
digits, and recomputes file digests.

```sh
python3 -P - "$SCHEMA" <<'PY'
import hashlib
import json
import math
import re
import sys
from datetime import datetime
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker

def reject_constant(token):
    raise ValueError(f"Invalid JSON constant: {token}")

def finite_float(token):
    number = float(token)
    if not math.isfinite(number):
        raise ValueError(f"Non-finite JSON number: {token}")
    return number

def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key: {key!r}")
        result[key] = value
    return result

def load_json(path):
    try:
        return json.loads(
            path.read_text(encoding="utf-8"),
            parse_constant=reject_constant,
            parse_float=finite_float,
            object_pairs_hook=unique_object,
        )
    except (OSError, ValueError) as error:
        raise SystemExit(f"{path}: {error}") from None

def parse_utc_timestamp(value):
    if not isinstance(value, str):
        raise ValueError("Expected a UTC timestamp string")
    match = re.fullmatch(
        r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.([0-9]{1,9}))?Z",
        value,
    )
    if match is None:
        raise ValueError("Expected a UTC timestamp with up to nine fractional digits")
    seconds, fraction = match.groups()
    # Preserve all fractional digits for ordering runs within the same second.
    return datetime.fromisoformat(seconds + "+00:00"), (fraction or "").ljust(9, "0")

formats = FormatChecker()

@formats.checks("date-time", raises=ValueError)
def utc_timestamp(value):
    parse_utc_timestamp(value)
    return True

if formats.conforms("2026-02-30T00:00:00Z", "date-time"):
    raise SystemExit("The date-time format checker accepted an impossible date")

schema = load_json(Path(sys.argv[1]))
manifest = load_json(Path("manifest.json"))
Draft202012Validator.check_schema(schema)
Draft202012Validator(schema, format_checker=formats).validate(manifest)
started_at = parse_utc_timestamp(manifest["startedAtUtc"])
completed_at = parse_utc_timestamp(manifest["completedAtUtc"])
if completed_at < started_at:
    raise SystemExit("Run end precedes start")
root = Path.cwd().resolve()
reports = (*manifest["adapterProfiles"].values(), *manifest["phases"].values())
artifacts = manifest["artifacts"] + [report["artifact"] for report in reports if "artifact" in report]
for artifact in artifacts:
    path = Path(artifact["path"]).resolve(strict=True)
    if not path.is_relative_to(root) or not path.is_file():
        raise SystemExit(f"Artifact outside the bundle or missing: {artifact['path']}")
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if digest != artifact["sha256"].lower():
        raise SystemExit(f"SHA-256 mismatch: {artifact['path']}")
PY
```

Record `pass` only for `physical-qualification` with at least one executed
profile, all executed profiles and Phases A–D passed, and verified artifacts.
Set `fabricatedFallbackValuesDetected`, `crossSourceOverwriteDetected` or
`secretLeakageDetected` if the run exposes any of those conditions. Count
partial, duplicate or corrupt journal settlements in
`atomicJournalCorruptionCount` and exposure-triggered wire requests in
`perExposureProviderCallViolationCount`. A pass requires false flags and
zero counts. The schema enforces result shape and pass prerequisites.
The operator checks the reported measurements against the approved limits,
verifies times and file bytes, and confirms the origin and completeness of
the supporting evidence. Use `fail` for any violated criterion and `blocked`
for a missing prerequisite or incomplete evidence.
Use profile `not-run` only for an unexecuted scope with a reason. Keep failed
or incomplete evidence and identify the remaining case and owner before retry.

A passing manifest qualifies only its executed profiles and activated
variants. Keep #158 open until the real physical transports, required SQM
control and live-provider integrations have been delivered and have passed
their required qualification with retained evidence. Software regressions,
fake HTTP responses, synthetic manifests and partial passes carry no waiver.
