# CameraAgent environmental source adapters

CameraAgent owns RM-009 adapter acquisition and commits readings to its local
environmental journal. Acquisition defaults to disabled. Keep `Sources` empty
when acquisition is disabled. Use `CameraAgent:EnvironmentalAcquisition` in the
operator settings to enable it and configure at least one source.
[Software delivery (#1727)](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1727)
· [Open qualification (#158)](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/158#issuecomment-6806471048)

## Timing and freshness

`PeriodSeconds` applies to `Periodic` triggers. The three hardware adapters
share source defaults of 30 s for polling, 45 s before a sample is stale, and
120 s of validity. Each setting allows 1–86,400 s, with `StaleAfterSeconds`
at or below `ValidForSeconds`. Use the device's native update cadence for
qualification. All profiles use the shared source timeout and queue bounds.
[Source and acquisition settings](../../src/HVO.SkyMonitor.CameraAgent.Common/Options/CameraAgentHostOptions.cs)
· [Shared timeout and queues](#queues-capture-wait-and-journal-retries)

| Adapter | Polling and triggers | Stale after / valid for | Read deadline | Next attempt after source failure |
| --- | --- | --- | --- | --- |
| Local weather station (#1089) | Configured period for bridge samples. `OnDemand` is also supported when configured. | Configurable, 45 s / 120 s by default | Source timeout and any applicable before-capture budget. | Next configured trigger. No adapter-specific retries. |
| Sky-facing IR (#1090) | Configured period for bridge samples. The bridge owns heater and drying timing. | Configurable, 45 s / 120 s by default | Source timeout and any applicable before-capture budget. | Next configured trigger. No adapter-specific retries. |
| SQM (#1091) | Configured period and/or `BeforeCapture`. Retains the reported integration of more than 0 s and at most 3,600 s. | Configurable, 45 s / 120 s by default | Source timeout and any applicable before-capture budget. | Next configured trigger. No adapter-specific retries. |
| HVO (`OnlineWeather`, #1092) | `Periodic` only. Set `periodSeconds` to at least 60. Minimum request spacing is 60 s per endpoint. | Set exactly 300 s / 900 s | Source timeout and the HTTP limits below. | Minimum spacing, extended by the provider backoff below. |
| NWS (`OnlineWeather`) | `Periodic` only. Set `periodSeconds` to at least 300. Minimum request spacing is 300 s per station. | Set exactly 5,400 s / 7,200 s | Source timeout and the HTTP limits below. | Same provider backoff rule, with the 300 s spacing floor. |

- **Schedules.** Hardware periodic sources use `ScheduleEpochUtc` (Unix epoch by
  default) and advance to the next future period boundary after each poll. A
  due poll is held during startup if the active deployment location is still
  being resolved. A due slot outside the effective location interval
  records `deployment-location-not-effective` and later slots keep their normal
  cadence. The schedule-store recovery loop waits 1 s after errors. Retrying
  unresolved held-poll settlement uses a 30 s interval. Online reading schedules
  also respect the persisted due time and the last completion plus the
  configured period. [Periodic scheduler](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAcquisitionService.cs)
- **Sample clocks.** Validity and staleness are calculated from the sample time.
  Hardware checks sample age against actual device receipt UTC. Simulated
  devices use the trigger clock as receipt time. Online weather checks age
  against the current clock using the provider's observation time. Samples are
  unavailable at or past the stale age. Timestamps more than 120 s ahead of the
  applicable device receipt or provider request start are rejected. A
  `304 Not Modified` keeps the original observation time.
  [Hardware freshness](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAdapterSource.cs)
  · [Provider freshness](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/OnlineWeatherSource.cs)
- **Exposure association.** Validity is half-open. A reading whose validity
  ends at or before exposure start is ineligible. An exposure ending at
  `StaleAfterUtc` can still be Fresh. At that instant a current-reading query
  treats the reading as stale. Overlapping validity can produce Stale evidence.
  Configured real-weather priority requires fresh coverage for kinds served by
  an online source. Failed or missing reads can make a source unavailable for
  selection without removing its history. [Association rules](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAssociationService.cs)
  · [Reading selection](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalReadingSelection.cs)
- **Capture-relative triggers.** The association lane processes `AfterCapture`
  and `EveryNthCapture` at the admitted capture's readout-completion time. The
  latter only reads on sequences divisible by `EveryNthCapture`. Samples still
  have to meet the exposure's association rules. A recorded change in the
  capture's solar regime requests `RegimeChange` work. Image-derived assessment
  uses image lineage and runs separately from these source reads.
  [Capture lane](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAssociationCaptureLaneHandler.cs)

### Provider HTTP deadlines and backoff

`SourceTimeoutMilliseconds` (default 5,000 ms) covers the entire provider read,
including the shared gate, schedule lookup and HTTP fetch through body decoding,
so a slow provider records `TimedOut` (counting toward the `Required` Unhealthy
rule) before the 10 s connect or 30 s request deadline can report `Missing` with
`provider-timeout`.

Cache and backoff state is serialized by HVO endpoint or NWS station across
reading kinds. On `429`, or `5xx` with a retained `Retry-After` header, the next
request attempt is scheduled from the start of the previous attempt using the
greater of the minimum spacing and the resolved retry delay. A usable delay is
clamped to 60–21,600 s. This rule uses 1,800 s for a missing or invalid delay.
Other failures keep minimum spacing. The wire schedule is persisted separately
from each reading's cadence, including before a request starts. A changed
backoff is saved independently of the request cancellation token. The body and
validators restart cold. A failed fetch clears the cached body, so the next poll
of a reading during backoff sees the failure.
[Provider client](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/WeatherProviderClient.cs)
· [HTTP limits](../../src/HVO.SkyMonitor.CameraAgent.Common/SpaceWeather/Fetch/SwpcSource.cs)
· [Retry-After parser](../../src/HVO.SkyMonitor.CameraAgent.Common/SpaceWeather/Fetch/SwpcRetryAfter.cs)

### Queues, capture wait and journal retries

| Boundary | Default and limit | Behavior on delay or refusal |
| --- | --- | --- |
| Acquisition concurrency | `MaximumConcurrency` defaults to 4 (1–16), with one active read per source ID | A capture request can follow the exact in-flight read for that source. Coalesced attempts preserve the last completed source state. |
| Hosted queues | Capture preparation, trigger acquisition and deferred work each use `QueueCapacity`, default 256 (16–10,000), with one reader each | Full queues refuse new work explicitly. Trigger-queue refusal after capture claim admission settles the claims as `capture-queue-capacity`. |
| Source read | `SourceTimeoutMilliseconds` defaults to 5,000 (100–120,000 ms) | Starts after admission to the global concurrency gate. A source timeout records `TimedOut`, distinct from host cancellation. |
| Optional before-capture wait | `BeforeCaptureWaitMilliseconds` defaults to 250 (0–2,000 ms) | Positive values budget the caller's whole wait and independently budget a new acquisition once the worker starts it, including its wait for concurrency. Zero skips the optional completion wait. A shorter caller wait can expire with work Pending. |
| Shared before-capture storage deadline | 2 s from the start of the hook, including durable claim admission even at zero optional wait | Storage deadline expiry or a full preparation queue yields a capture-specific unavailable marker. An in-flight read can finish after the caller stops waiting. |
| SQLite busy/locked writes | Before-capture claims get up to 4 attempts. Ordinary attempt recording and atomic held-poll settlement get up to 3 attempts. All use 100 ms between attempts. | Claim retry keeps the same acquisition identity and respects the preparation deadline. Exhaustion before deadline, other write errors and identity conflicts can refuse the capture cycle. |
| Known capture receipt settlement | Independent 15 s grace window, up to 3 attempts with 50 ms between retryable writes | Retries cover I/O failures and SQLite busy, locked or I/O errors. A known result can settle after the caller timeout or during shutdown. Interrupted or expired receipt leases become unavailable. |

In the raw capture manifest, non-centered captures use
`cycleEvidence.acquisitionAttemptId` and
`cycleEvidence.environmentalBeforeCaptureSources`. Centered-exposure captures use
`centeredAcquisition.acquisitionAttemptId` and
`centeredAcquisition.environmentalBeforeCaptureSources`. When preparation is
refused or the shared storage deadline expires while the caller waits for
storage, raw admission commits `cycleEvidence.environmentalUnavailable` or
`centeredAcquisition.environmentalUnavailable` as `true` atomically with the
capture and its lanes. The marker fences those before-capture sources for that
capture, including after a late success or restart. Legacy markers use the
configured before-capture source IDs. Other eligible periodic sources can still
associate. Pending receipts defer the association lane without repeating
after-capture reads. If an early caller return precedes any durable claim, the
association waits through the preparation deadline before fencing the missing
sources. A failed, missing or timed-out capture receipt prevents reuse of that
source's older readings.
The hosted workers await native claim and receipt writes on dedicated threads.
The caller deadline bounds the wait on that work. Native SQLite work and
receipt recovery can outlast it.
[Capture trigger bridge](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalCaptureTriggerBridge.cs)
· [Acquisition coordinator](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/EnvironmentalAcquisitionCoordinator.cs)
· [Journal and receipt store](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/SqliteEnvironmentalObservationStore.cs)

## What Required controls

`Sources[].Required` defaults to `true`. The startup log and health data report
the required-source count. The journal stores the flag on source state and
attempts. Operations data exposes it, and the Environment page labels configured
sources Required or Optional.

- **Environmental health.** The check is Unhealthy if the required set is
  nonempty and **every** required source has a last disposition of `Failed`
  or `TimedOut`. Uninitialized, stale, missing, failed or overdue sources
  otherwise produce Degraded. An empty required set cannot trigger the
  all-required failure rule. Journal unavailability or exhausted history
  count/byte limits can independently make the check Unhealthy. Disabled
  acquisition reports Healthy with availability `Disabled`.
  [Health check](../../src/HVO.SkyMonitor.CameraAgent/HealthChecks/EnvironmentalAcquisitionHealthCheck.cs)
- **Readiness and startup.** The dependency check contributes to `/health`.
  Unhealthy gives HTTP 503 and can fail container or installer readiness.
  Degraded alone leaves HTTP 200. The `/alive` probe is independent. At startup
  configuration and adapter construction are validated for every source.
  Startup proceeds without waiting for a successful required reading.
  [Health endpoints](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorObservabilityExtensions.cs)
  · [Installer readiness](deployment-installer.md#cameraagent-lifecycle)
- **Capture.** Scheduling, trigger selection, timeouts, receipt availability,
  capture admission and association are independent of `Required`. A required
  before-capture source uses the same optional wait and capture-specific failure
  evidence as any other source. The exposure has no required-reading gate.

## Hardware transport and simulation

`LocalWeatherStation`, `InfraredSky` and `SkyQualityMeter` implement
`IEnvironmentalSource` in CameraAgent.Common. `EnvironmentalDeviceOptions`
includes a non-sensitive `deviceId`, optional `simulation` and the infrared
model settings. With `simulation` absent, the adapter uses the
injected `IEnvironmentalDevice`. Without that transport it reports
`device-unconfigured`. Stable settings and simulated/measured nature select an
immutable source-version digest. Switching to a physical transport can retain
the source alias and leave prior readings attributed to the simulator.

A physical transport returns at most 16 KiB and supplies the device sample time
and actual CameraAgent receipt time separately (`SampledAtUtc` and
`ReceivedAtUtc`, both UTC). It must honor cancellation and report missing,
disconnected, faulted and out-of-range states explicitly.

The stateless simulator returns reproducible configured bytes, sample age and
fault states. `mode` is `Normal`, `Missing`, `Disconnected`, `Faulted`, `Stale`,
`ClockSkewed`, `OutOfRange` or `Timeout`. `sampleAgeSeconds` is configurable.
Configure clear/cloudy, rain/drying, saturation, slow integration and malformed
scenarios through `payload`. Recreation after restart reproduces the same
scenario. Simulated inputs produce `Simulated` readings and cloud cover.
Physical inputs produce `Measured` readings and `Derived` cloud cover. Both
cloud cover sources retain the two input facts and model lineage.

### Local weather station

The chosen protocol is local bridge JSON v1. The adapter consumes the
bridge's sample. An existing Davis gateway remains the sole console poller.

Example simulated source entry. Repeat with a distinct `id` and `kind` for
each configured field.

```json
{
  "id": "station-temperature",
  "type": "LocalWeatherStation",
  "kind": "AirTemperature",
  "required": false,
  "triggers": ["Periodic", "OnDemand"],
  "periodSeconds": 60,
  "validForSeconds": 900,
  "staleAfterSeconds": 300,
  "options": {
    "deviceId": "station",
    "simulation": {
      "mode": "Normal",
      "sampleAgeSeconds": 2,
      "payload": "{\"temperature\":{\"value\":68,\"unit\":\"F\",\"uncertainty\":0.9}}"
    }
  }
}
```

| Station field | Kind | Bridge units → canonical units |
| --- | --- | --- |
| `temperature` | AirTemperature | C or F → °C |
| `humidity` | RelativeHumidity | % → % |
| `pressure` | AtmosphericPressure | Pa or hPa → Pa (station pressure only) |
| `windSpeed`, `windGust` | WindSpeed, WindGust | m/s or mph → m/s |
| `windDirection` | WindDirection | deg → degrees true, [0,360) |
| `rainRate` | PrecipitationRate | mm/h or in/h → mm/h |
| `rain` | RainState | bool → boolean |

Each field includes `value` and `unit`. Optional `uncertainty` scales by
the unit conversion factor. `fault: true` suppresses the field and
`suspect: true` preserves Suspect quality. Calm or missing wind speed makes
direction unavailable. `counterReset: true` suppresses that station field as
`device-sensor-fault`. After a rain-gauge reset or rollover, keep the flag true
until the bridge obtains a fresh valid interval. Other station values
are instantaneous samples. Rain rate requires the bridge's native interval in
`EnvironmentalDeviceSample.ObservedFromUtc`. Simulation supplies a configurable
`intervalSeconds` (default 60). A physical rain-rate sample without the interval
is unavailable.

### Sky-facing IR and rain

`InfraredSky` consumes JSON such as
`{"skyCelsius":-20,"ambientCelsius":10,"rain":false,"drying":false,"brightness":20.5}`.
It supports SkyTemperature, AirTemperature, CloudCover, RainState and
SkyBrightness (mag/arcsec²). Sky-facing thermopile/rain bridge v1 was selected;
proprietary cloud-watcher commands and direct I2C require physical qualification.
The `sky-ambient-linear-v1` model maps sky minus ambient between
`clearDeltaCelsius` (default -25) and `cloudyDeltaCelsius` (default -5), clamps to
[0,1], and retains both thresholds and version in provenance. Thresholds require
site qualification. Temperature input facts are durably published before the
derived cloud fact. Repeated publication with the same identity is idempotent.
Synthetic temperature inputs carry
`readingRole: "lineage-input"` in provenance. The local journal keeps them for
lineage and excludes them when choosing the current reading or capture context.
Sensor and image cloud-cover facts keep separate source identities. The bridge
owns heater control and asserts `drying` throughout heater-driven drying and
warm-up until it can report a valid dry reading. Active `rain: true` takes
precedence and reports RainState true. When drying is true and rain is false
or absent, RainState is unavailable with `wet-sensor-drying`.

Hardware source parameters include `protocol`, `deviceGroup`,
`acquisitionSourceId` and `readingRole`. IR also records `modelVersion`,
`clearDeltaCelsius` and `cloudyDeltaCelsius`. The acquisition owner is explicit
in provenance, so aliases that share a prefix remain independent.

IR input publication failures report `journal-unavailable`. The CameraAgent
journal keeps the committed inputs and the references from the derived fact.

### Sky quality meter

`SkyQualityMeter` issues Unihedron-compatible `rx` through the transport seam and
parses the six-field `r,<mag>m,<frequency>Hz,<counts>c,<integration>s,<temperature>C`
response. It retains the reported integration interval ending at the sample
time, with sensor temperature in per-reading metadata. A zero or negative
magnitude is saturated. Invalid ranges, malformed values and out-of-bound
integrations produce unavailable outcomes. A bright frequency-mode response
below 9.5 mag/arcsec² with a zero period reports `sqm-frequency-mode`.
[SQM parser](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/SkyQualityMeterSource.cs)

Configure `BeforeCapture` (optional, `required: false`) and/or `Periodic`.
SQM selection uses validity and freshness, including for an integration ending
just before exposure start. A sampled `environment.association.interval`
event reports `sqm-validity-interval-diagnostics-v1` as `policy_version`. For
selected SQM evidence with a retained interval, it gives the sample and exposure
times, the integration duration and a maximum preceding gap of one existing
per-reading validity window. Touching half-open intervals are `preceding` with
a zero gap. Intersecting intervals are `overlapping`, intervals starting at or
after exposure end are `following`, and a zero-duration sample inside the
exposure is `instantaneous`. Older selected evidence without an interval is
`interval-unknown`. When no reading is selected, the event is `unavailable`.
[SQM interval diagnostics](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/SqmAssociationIntervalDiagnostics.cs)

Roy bounded #1735 to in-code and sampled diagnostic versioning. The sample
interval is retained with the reading, while the diagnostic policy version lives
only in the activity event. Selection uses the existing windows and completed
associations retain their original evidence without diagnostic backfill.
Persisting a diagnostic policy version was outside the approved software scope.
Physical timing qualification remains on #158. [#1735 scope and evidence](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1735#issuecomment-6861032438)

## Online weather

`OnlineWeather` imports current conditions from a pinned NWS station or the
confirmed HVO station. Set `options.stationId` and all three timing fields on
each source entry. For HVO, set `periodSeconds` to at least 60,
`staleAfterSeconds` to exactly 300, and `validForSeconds` to exactly 900. For NWS,
set `periodSeconds` to at least 300, `staleAfterSeconds` to exactly 5400, and
`validForSeconds` to exactly 7200. The shared source defaults of 30 s, 45 s, and
120 s fail startup with `Online weather source configuration is invalid.`
[Provider timing](#timing-and-freshness)

NWS uses `/stations/{station}/observations/latest`, expects explicit WMO unit
codes and retains NOAA/NWS attribution for its public-domain data.
[NWS API documentation](https://www.weather.gov/documentation/services-web-api)

This `CameraAgent:EnvironmentalAcquisition` example configures NWS air temperature.

```json
{
  "enabled": true,
  "sources": [
    {
      "id": "nws-temperature",
      "type": "OnlineWeather",
      "kind": "AirTemperature",
      "required": false,
      "triggers": ["Periodic"],
      "periodSeconds": 300,
      "staleAfterSeconds": 5400,
      "validForSeconds": 7200,
      "options": {
        "provider": "Nws",
        "stationId": "KIGM"
      }
    }
  ],
  "weatherSourcePriority": ["nws-temperature"]
}
```

HVO uses `provider: "Hvo"` and retains Hualapai Valley Observatory attribution.
Set `hvoStationConfirmed: true` only after the operator confirms the absolute
anonymous HTTPS `hvoEndpoint` identifies the single intended station. The URL
must omit user info, query and fragment. The WeeWX/Davis profile reads Unix
seconds in `dateTime`, `outTemp` (°F), `outHumidity` (%), `windSpeed` (mph),
`windDir` (degrees true) and `barometer` (inHg). Corrected `barometer` maps to
`SeaLevelPressure` at 3386.37526 Pa per inHg. HVO wind gust, rain rate and cloud
cover are always missing.
[Provider source and schema](../../src/HVO.SkyMonitor.CameraAgent.Common/Environmental/OnlineWeatherSource.cs)

For HVO air temperature, use these `CameraAgent:EnvironmentalAcquisition`
settings with the confirmed station ID and endpoint in place of the example
values.

```json
{
  "enabled": true,
  "sources": [
    {
      "id": "hvo-temperature",
      "type": "OnlineWeather",
      "kind": "AirTemperature",
      "required": false,
      "triggers": ["Periodic"],
      "periodSeconds": 60,
      "staleAfterSeconds": 300,
      "validForSeconds": 900,
      "options": {
        "provider": "Hvo",
        "stationId": "hvo-station",
        "hvoEndpoint": "https://weather.example/current.json",
        "hvoStationConfirmed": true
      }
    }
  ],
  "weatherSourcePriority": ["hvo-temperature"]
}
```

Both profiles use key-free HTTPS with a User-Agent and bounded conditional
requests with ETag or Last-Modified validators. Redirects are disabled.
The shared transport accepts gzip and limits decoded
bodies to 64 KiB. Parsing requires a JSON object with unique keys and a maximum
depth of 12. Provider facts use `Imported`. Endpoint URLs and transport
exception messages stay out of facts and outcome strings. Forecasts, including
Open-Meteo, and Weather Underground remain deferred under the accepted design.
Weather Underground requires written rights for normalization, retention and
redistribution. [Provider decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1092#issuecomment-6298962571)
· [Weather Underground terms](https://www.wunderground.com/company/legal)

When online weather is configured, list the configured per-kind `Sources[].id`
values in `weatherSourcePriority` in fallback order. For `AirTemperature`, a
typical order is `station-temperature`, `hvo-temperature`, then `nws-temperature`.
For each kind with an online source, the first listed source with an available,
fresh Good or Unknown `Measured` or `Imported` reading wins. For those kinds,
omitting a source ID disables fallback to it without a validation error as long
as the remaining list is valid and nonempty.
Completed same-kind capture associations preserve the original selection when
the order changes. The Environment history retains separate readings with their
source and sample age.

Optional `stationDistanceKilometers` and `stationElevationMeters` describe the
explicitly pinned station. The Environment page shows the source, age, distance
and elevation on each imported reading, with unknown station metadata labeled
as such. Frame Facts retain source and age and label mixed groups.
Overlay lines reserve space for source class, `SRC` identity and `AGE`; compact
units keep them within 64 characters. Long source identifiers are shortened only
for display; retained identities stay complete. `?` marks non-Good quality.
Mixed-source markers distinguish local measured/derived evidence, simulations,
and imported provider/station origins. Per-kind virtual sources describe one
simulated environment; co-located local devices describe one local environment.
Full per-reading identities remain visible and retained.
The `ENVIRONMENT MIXED SOURCES` header marks differing origins without using a
reading row, so seven readings still fit the eight-line block and retain their age.
History retains all sources; the latest grid shows
the selected current reading for each kind. Failed slots say `Unavailable`.

## Contract and evidence

`environmental-observation-v3` adds SkyTemperature and SeaLevelPressure and
optional typed sample metadata for device receipt time and SQM sensor temperature.
V1/V2 keep their serialization and hash domains; null metadata is omitted. New
kinds and metadata are rejected in older envelopes. CameraAgent stores local facts
with their original metadata and lineage.

Capture receipts bind to the raw capture by acquisition attempt ID. Legacy
receipts use the explicit capture ID. Capture receipt sets expire together
after the last member is eligible under `RetentionDays` (default 31 days).
An unassociated capture that has lost its receipt set reports unavailable
evidence. Completed associations and their retained observation references
preserve the original evidence. The current clean-install baseline uses
schema 1 for both the environmental observation journal and raw ingress.
[Environmental fact contract](../contracts/environmental-observation-v1.md)
· [CameraAgent state contract baseline](../hvo-install-contract.md#cameraagent-state-contract-baseline)

Software evidence uses simulated devices, fake HTTP and the local journal.
It covers conversion and provenance, missing and stale outcomes, provider
validators and backoff, association boundaries, and held-poll recovery. The
#209 acceptance fixture documents the virtual baseline and its exclusions.

- [Hardware adapter tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalHardwareAdapterTests.cs)
- [Online weather tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/OnlineWeatherSourceTests.cs)
- [Association tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalAssociationServiceTests.cs)
- [Deployment boundary tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalDeploymentBoundaryTests.cs)
- [Environmental health tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalAcquisitionHealthCheckTests.cs)
- [SQM timing tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/SqmAssociationIntervalTests.cs)
- [Before-capture contention tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Environmental/EnvironmentalCaptureFailureTests.Deadline.cs)
- [Virtual acquisition acceptance (#209)](../validation/cameraagent-environmental-acquisition-209.md)

## Outstanding qualification

Record each session on #158 after the operator approves the device, transport
or live provider access. Use sanitized source aliases and evidence references.
Keep endpoints, addresses, serial numbers and credentials out of the record.
Software and simulated-device evidence leaves all four gates below open.
[#158 transferred acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/158#issuecomment-6806471048)

### Weather station (#1089)

**Open. Physical qualification held.**

| Record field | Evidence to retain |
| --- | --- |
| Session and setup | Operator approval, CameraAgent revision, approved station model and bridge version, source alias, native update interval, configured poll and freshness settings, UTC start and end. |
| Transport and outcomes | Sample and receipt UTC, observed poll spacing, normalized fields and units, available/failure/recovery outcomes, evidence references. |
| Operator display | Capture reference and Environment page and overlay evidence attributable to the physical station. |

- [ ] Run an extended physical session through the approved bridge. Verify the
  existing Davis gateway remains the sole console poller where present.
- [ ] Check native sample timing and receipt time, canonical units and fault
  flags. Record calm-wind direction and rain-gauge reset/recovery behavior
  when observed, including the rain-rate sample interval.
- [ ] Confirm an outage or missing sample becomes unavailable and a new valid
  sample restores availability. Verify actual `Measured` station readings on
  the Environment page and the environment overlay.
  [#1089 transfer](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1089#issuecomment-6806471379)

### Sky-facing IR and rain sensor (#1090)

**Open. Physical qualification held.**

| Record field | Evidence to retain |
| --- | --- |
| Session and calibration | Operator approval, CameraAgent revision, sensor and bridge versions, UTC window, site conditions, model version and clear/cloudy thresholds. |
| Same-capture comparison | Capture reference and exposure UTC, sensor sample/receipt UTC, `SkyTemperature`, ambient input, derived cloud cover with lineage, image assessment reference and disagreements. |
| Rain and heater | Timestamped rain, heater and drying transitions, adapter outcome or `RainState`, and evidence of the first qualified dry reading. |

- [ ] Qualify the site thresholds with physical samples. Check separate
  `SkyTemperature` and ambient inputs and both lineage references on the
  `Derived` cloud reading.
- [ ] Record sensor-derived cloud cover next to the image-derived assessment
  for the same captures. Keep both source identities and record disagreement.
- [ ] Verify the bridge keeps drying asserted until a dry reading is
  qualified. Check `wet-sensor-drying` when rain is false or absent and the
  true RainState when rain is active during drying.
  [#1090 transfer](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1090#issuecomment-6806472048)

### Sky quality meter (#1091)

**Open. Physical qualification held.**

| Record field | Evidence to retain |
| --- | --- |
| Session and transport | Operator approval, CameraAgent revision, meter model/firmware, LAN and USB qualification results or pending status for each, trigger mode and effective timing settings, UTC window. |
| Capture comparison | Capture reference and exposure UTC, actual SQM integration start/end, device receipt UTC, `SkyQuality` in mag/arcsec², sensor temperature, retained association status and evidence reference. |
| Timing diagnostics | Sampled interval event and `policy_version` when available, preceding gap or actual overlap, slow/failed read outcomes and restart comparison. |

- [ ] Verify the physical `rx` path for each approved LAN/USB transport and
  record the status of both transports.
- [ ] Compare the retained `Measured` `SkyQuality` and integration interval
  to the captures associated with the meter. Verify the actual relationship
  to the exposure, including a preceding sample where observed.
- [ ] Record slow integration, timeout and unavailable cases. Verify receipt
  and interval retention and compare completed associations across restart.
  Use the sampled diagnostic version within the owner-approved #1735 scope.
  [#1091 transfer](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1091#issuecomment-6806472771)
  · [#1735 owner-bounded scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1735#issuecomment-6861032438)

### HVO station provider (#1092)

**Open. Live endpoint and schema confirmation held.**

| Record field | Evidence to retain |
| --- | --- |
| Approval and station | Operator confirmation reference, intended station alias, permission to use the feed, CameraAgent revision and UTC verification window. |
| Endpoint and schema | Anonymous HTTPS and single-station result, response media type, UTC timestamp age, field/unit checks and sanitized evidence reference. |
| Reading behavior | Configured period, observed request spacing, cache/backoff outcomes if observed, `Imported` display provenance and subsequent enablement decision. |

- [ ] Obtain operator confirmation of the anonymous HTTPS endpoint, the one
  intended station and the allowed use before setting `hvoStationConfirmed`.
- [ ] In an approved check, verify the WeeWX/Davis fields, units and Unix
  timestamp against the live schema. Confirm `barometer` means sea-level
  pressure and the feed returns usable current observations.
- [ ] Record `Imported` provenance and availability with the configured
  periodic cadence. Forecasts and Weather Underground remain deferred.
  [#1092 transfer](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1092#issuecomment-6806473444)
