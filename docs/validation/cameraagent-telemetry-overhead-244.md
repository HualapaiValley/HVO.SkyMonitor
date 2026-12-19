# Standalone CameraAgent telemetry overhead and cardinality

## Scope

**Partial Slice 2 (`Refs #244`).** The software contracts and matched W1/W2 campaign establish operating choices for the tested standalone configuration. [#244 stays open for the remaining qualification](#parent-scope-remaining-open).

**Measured operating configurations.** W1 Mono16 passed with `Telemetry:ProductionProfiling=Enabled`, an authenticated Prometheus scrape and OTLP export. Retain `Baseline` for W2 RGGB16. Both W2 Enabled configurations exceeded the 5% exposure-start p95 limit. The accepted W2 Baseline stayed within the same limits against Disabled. Every measured frame drained its durable lane. Installed-device or physical-camera enablement still requires its own canary. [Measured comparisons](#stock-silo-overhead) · [Per-trial results](cameraagent-telemetry-overhead-244-results.json)

This campaign exercises the standalone host, its registered readers and a real OTLP/HTTP receiver. Each virtual acquisition passes through durable raw ingress, SQLite, the standard lane and the configured projected-scene and preview steps. The test reopens the published preview through the Silo artifact service and checks its SHA-256. The campaign ran in a Linux ARM64 VM on Apple Silicon to exercise Silo's Linux directory synchronization. The storage comparison includes both the in-process fixture and an independent stock Silo server. [Issue and exit criteria](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244) · [Qualification budgets](cameraagent-profiling-qualification.md) · [Canonical workloads](../planning/performance-validation.md)

The scope and budget were checked against the original issue, its discussion and the #2161 qualification plan on 2026-11-30. The pre-run manifest specifies the workload, order, repeat count, resource limits and output checks. [Scope assignment](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244#issuecomment-7285358395) · [Workload manifest](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244#issuecomment-7285948532)

## Signals, attribution and actions

| Operator question | Routine evidence | What requires escalation |
| --- | --- | --- |
| Is the process consuming CPU or losing CPU time? | Rate of `dotnet.process.cpu.time` by CPU mode, compared with quota and throttled periods in the CPU panel. | On-CPU stacks identify managed, native or kernel work. Throttle and scheduler pressure come from the host. |
| Is memory growing in managed or native code? | Working set, total allocated bytes, collection count/pause, last-collection generation sizes including LOH and POH, fragmentation, cgroup working set and limit. | RSS includes native allocations, mapped files and resident pages. Retention roots or native attribution require a bounded incident capture. |
| Are workers queued or blocked? | ThreadPool threads/queue length, monitor contentions and total exceptions, ingress/lane SQLite lock waits, graph dependency wait, storage lifecycle wait and capture start jitter. | Async waits outside these boundaries need repeated stacks or a contention/off-CPU profile. |
| Can capture keep up? | Ingress committed rate/bytes and readiness, lane completion/retry/quarantine counts, pending count/bytes/age, leased work and pressure, processing graph/node/output counters and replay age/backlog. | Compare durable receipts, standard-lane acknowledgements and health. A standalone instance has no central upload outbox. |
| Is SQLite causing the delay? | Ingress transactions, checkpoints and SQLite lock-wait duration are available in both collecting modes. The **Enabled-only** `camera_agent.workload.duration` reports durations and outcomes for `sqlite_write` and `sqlite_checkpoint`. `busy`, `locked` and `incomplete` distinguish terminal contention from a partial passive checkpoint. | Retries that eventually succeed contribute elapsed time. SQL text and parameters are excluded. |
| Is Silo or local disk limiting publication? | The **Enabled-only** `camera_agent.workload.duration` reports separate durations and outcomes for `ingress_file_publication`, `silo_readiness` and `silo_publish`. In both collecting modes, headroom, retention/archive/restore transitions, raw and derivative bytes and processing persistence duration distinguish admission from copy cost. | Correlate with process I/O, device latency and I/O PSI. Object key, path and device identity stay out of application labels. Installed storage readiness belongs to [#1973](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1973). |
| Is HTTP or the network slow? | Local server HTTP duration by response status. The optional cAdvisor target supplies scoped RX/TX, filesystem I/O, CPU/memory/I/O pressure, and cgroup OOM/throttle counters when enrolled. The stock campaign exercised the application scrape and OTLP receiver. Host-panel data requires a matching container and supported kernel counters. | Check availability of each cAdvisor/kernel counter at enrollment. Use numeric process/cgroup snapshots or short scoped TCP attribution for unresolved stalls. |
| Is operator or layered-product work material? | The **Enabled-only** signals include active and connected Blazor circuits and circuit duration, plus `camera_agent.workload.*` for Current Sky refresh duration, staged-scene serialization bytes and duration, SVG cache outcomes, SVG render duration and current-thread allocations, compositor/encoder duration and pending materializations. Both collecting modes report staged-scene backlog (`camera_agent.ingress.projected_scene.backlog`). | Faulted circuits use application errors/logs. SVG wall time and caller-thread allocation do not identify native CPU or allocations on other threads. |

The 13 shipped dashboard panels cover CPU/quota, RSS/heap/allocations, GC/locks, ThreadPool/circuits, backlog age, dependency p95, SQLite/Silo outcomes, I/O/network/PSI, throughput, HTTP status and materialization. Its backlog query now includes local replay age. Three alerts page on a failed scrape for 2 minutes, durable ingress refusing work for 2 minutes, and a positive five-minute OOM increment. The p95 and throttle recording rules support investigation. Device-specific latency and capacity pages need a canary baseline. [Dashboard](../../deploy/observability/cameraagent/dashboard.json) · [Prometheus rules](../../deploy/observability/cameraagent/cameraagent.rules.yml) · [Rule fixtures](../../deploy/observability/cameraagent/cameraagent.rules.test.yml) · [Original delivery #2161](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2161)

## Export contract

- `Disabled` leaves local console logging available. `Baseline` collects the ordinary meters. `Enabled` adds the workload and circuit profile. Both collecting modes use the same bounded views for Prometheus and OTLP. The scrape-only deployment also subscribes to the ordinary ingress, lane, replay and capture meters.
- The reader retains only reviewed keys. Runtime GC generation and CPU mode, numeric HTTP status, hosting route-match enums/booleans, configured lane names, required flags, and producer-specific operations/outcomes are useful dimensions. Free-form reasons, stored recipe/node/variant strings, storage caller names, routes and peer addresses lose their tags where their producer permits arbitrary text. Unknown meters default to zero application dimensions. Job, artifact, user and correlation IDs, paths, object keys, SQL, timestamps and payloads are forbidden. Both public deployment-location strings and environmental journal schema/outcome inputs map unknown values to `other`.
- All histograms measured in seconds use 0.001, 0.005, 0.025, 0.1, 0.25, 1, 5, 15, 60 and 300, then +Inf. Millisecond histograms use the same boundaries multiplied by 1,000. Unit and instrument kind select the view, so jitter, interval and latency names are covered and age gauges remain gauges. Prometheus emits 13 series per populated duration label set (11 buckets, count and sum). The two workload byte histograms have seven finite advised boundaries from 1 KiB through 16 MiB. Exemplars are disabled.
- Each reader admits 512 streams and at most 64 labeled combinations per stream, plus SDK unlabelled/overflow points. The conservative push bound is 33,792 metric points before wire encoding. The private Prometheus target has a 16,000-sample guard, a 4 MB body limit and a five-second deadline. The optional host target has a separate 256-sample allowance. Series retained across restarts also depend on instance identity and backend retention. [Per-target calculation](#prometheus-sample-budget)
- Idle Silo readiness is about 0.2 events/s. Capture, ingress, SQLite and publication events scale with acknowledged frames/s. UI and SVG events follow requests. Observable runtime, queue and storage state is read at collection. The default scrape is every 30 seconds. Qualify a 15-second scrape separately. The periodic OTLP reader clamps its configured interval to 15–30 seconds and its network/export deadline to at most five seconds. The default OTLP metric interval is 30 seconds in both collecting modes. The trace exporter batches at most 512 spans with at most 2,048 queued. A full span queue can drop telemetry. Application operations never flush these readers. A parent-based sampler selects 1% of new roots, inherits local parents and drops both sampled and unsampled remote parents. StandaloneW6 retains its explicit baseline trace override. [Host registration](../../src/HVO.SkyMonitor.CameraAgent/Program.cs) · [Shared registration](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorObservabilityExtensions.cs) · [Views](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorMetricViews.cs) · [Scraper](../../deploy/observability/cameraagent/prometheus.yml)

## Instrument census

The contract activates registered producers, enumerates their real instruments and exports a measurement on every synchronous application instrument. It reads observable points when their state exists. A disabled optional worker or an empty journal can legitimately omit its observable values. The table uses a common name prefix within each group where possible. Each application meter starts with `HVO.SkyMonitor.CameraAgent.`.

| Meter | Instruments | Names | Exported dimension keys |
| --- | ---: | --- | --- |
| Automation | 3 | `skymonitor.cameraagent.automation.` followed by `commands`, `run_duration`, `runs` | `trigger`, `outcome` |
| Calibration | 8 | `camera_agent.calibration.` followed by `acquisition.duration`, `acquisitions`, `bundles`, `failures`, `master_build.duration`, `reference.bytes`, `selection.duration`, `selections` | `kind`, `outcome`, `state`, `source`, `boundary`, `reason` |
| Capture | 8 | `camera_agent.capture.` followed by `count`, `exposure_ms`, `frames.stored`, `gain`, `interval_ms`, `loop_ms`, `processing_ms`, `temperature_c` | `mode` |
| CaptureControl | 10 | `camera_agent.capture_control.` followed by `admission.commands`, `cycle.duration`, `cycles`, `decision.duration`, `decisions`, `metering.duration`, `metering.samples`, `metering.scanned`, `segment.duration`, `start_jitter` | `cadence`, `regime`, `reason`, `outcome`, `segment` |
| CaptureLanes | 17 | `camera_agent.lanes.` followed by `abandoned`, `accepting`, `ack.duration`, `claim.duration`, `claims`, `completed`, `leased`, `oldest.age`, `pending`, `pending.bytes`, `pressure`, `processing.duration`, `quarantined`, `retries`, `sqlite.lock_wait.duration`, `wakeups`, `work.created` | `lane`, `required`, `outcome`, `result` |
| CausalSatellite | 5 | `causal_satellite.` followed by `candidates`, `compatibility`, `latency`, `revisions`, `work` | `outcome`, `disposition` |
| DeploymentLocation | 2 | `skymonitor.cameraagent.deployment_location.` followed by `duration`, `operations` | `operation`, `outcome` |
| EnvironmentalAcquisition | 14 | `skymonitor.environment.local.` followed by `acquisition.duration`, `acquisitions`, `associations`, `history.query.duration`, `inflight`, `journal.bytes`, `journal.commit.duration`, `journal.commits`, `journal.oldest.age`, `journal.records`, `payload.size`, `queue.depth`, `sources`, `triggers` | `trigger`, `observation_kind`, `outcome`, `reason`, `association_status`, `schema` |
| Notifications | 6 | `camera_agent.notifications.` followed by `coalesced`, `deliveries`, `delivery.duration`, `dropped`, `published`, `suppressed` | `test`, `outcome` |
| Operator | 11 | `camera_agent.api_key.authentications`, `camera_agent.processing.comparison.duration`, `camera_agent.processing.comparison.output.bytes`, `camera_agent.processing.comparison.requests`, `camera_agent.processing.plan.mutations`, `camera_agent.processing.plan.preview.duration`, `camera_agent.processing.plan.previews`, `camera_agent.scientific_export.failures`, `hvo.transient.operator.queries`, `hvo.transient.operator.query.duration`, `hvo.transient.operator.response.bytes` | `outcome` |
| OrbitalElements | 9 | `skymonitor.cameraagent.orbital_elements.` followed by `activation_age`, `active_objects`, `active_records`, `attempts`, `fetch_duration`, `halted`, `newest_element_age`, `oldest_element_age`, `raw_bytes` | `outcome`, `disposition` |
| ProcessingGraph | 36 | `camera_agent.` followed by `centered_window.input_hold.refused`, `processing.dependency_wait.duration`, `processing.execution.starts`, `processing.graph.duration`, `processing.graphs`, `processing.nodes`, `processing.oldest.age`, `processing.outcomes`, `processing.output.bytes`, `processing.outputs`, `processing.pending`, `processing.persistence.duration`, `processing.postcommit_cleanup.failures`, `processing.projected_scene_staging.outcomes`, `processing.recipe.duration`, `processing.recovered`, `processing.replay.abandoned`, `processing.replay.dispositions`, `processing.replay.oldest.age`, `processing.replay.pending`, `processing.replay.pending.bytes`, `processing.replay.queue_wait.duration`, `processing.replay.retry`, `processing.replay.terminal`, `processing.retry`, `processing.validation.duration`, `silo.archive.exact_version.misses`, `silo.archive.prefix.lag`, `silo.archive.publication_lock.wait.duration`, `silo.archive.read.duration`, `silo.archive.receipt.oldest_due.age`, `silo.archive.transitions`, `silo.headroom`, `silo.restore.batches`, `silo.retention.transitions`, `storage.lifecycle.wait.duration` | `role`, `required`, `outcome`, `state`, `execution.class`, `kind` |
| RawIngress | 17 | `camera_agent.ingress.` followed by `accepting`, `cancellations`, `commit.duration`, `committed`, `committed.bytes`, `failures`, `oldest.age`, `pending`, `pending.bytes`, `projected_scene.backlog`, `quarantine.bytes`, `quarantine.records`, `reconciliation.records`, `sqlite.checkpoints`, `sqlite.lock_wait.duration`, `sqlite.transactions`, `wakeups` | `root`, `result`, `outcome`, `operation`, `phase` |
| ReplayRunner | 6 | `camera_agent.replay_runner.` followed by `dispatch.duration`, `execution.duration`, `heartbeats`, `jobs`, `payload.frames`, `transfer.bytes` | `outcome`, `direction`, `kind` |
| SmallBodies | 2 | `hvo.small_bodies.refresh.attempts`, `hvo.small_bodies.refresh.duration` | `outcome` on attempts |
| SpaceWeather | 10 | `skymonitor.cameraagent.space_weather.` followed by `active_notices`, `attempts`, `attention_raised`, `decoded_bytes`, `fetch_duration`, `halted`, `product_age_seconds`, `retention_deleted`, `runs`, `store_bytes` | `product`, `outcome`, `family`, `kind`, `scope` |
| Transients | 6 | `hvo.transient.worker.` followed by `backlog`, `duration`, `evidence.bytes`, `evidence.files`, `evidence.loads`, `outcomes` | `stage`, `outcome`, `kind` |
| Workload | 8 | `camera_agent.workload.` followed by `duration`, `materialization.pending`, `scene.metadata`, `svg.cache`, `thread_allocated`, `silo_publish.phase.duration`, `silo_publish.object.requests`, `silo_publish.sqlite.opens` | `operation`, `outcome`, `event`, `phase` |

The dimension column gives the union across a meter. The capture policy provides the standard, transient and environment-association lanes and permits up to 16 configured secondary lane names. Each secondary name starts with a lowercase letter, contains only lowercase letters, digits or hyphens and is at most 32 characters long. Capture admission commands export no dimensions. Environmental journal commit/count/size keep only supported schema and commit disposition. Operator query and API-key outcomes retain their bounded result, while other operator streams aggregate without labels. Replay dispositions retain only outcome. The SDK adds its overflow marker when a stream exhausts its label budget.

The #244 measurement covered 175 application instruments across 18 meters. The Silo publication timing and request counters added in #2550 bring the active census to 178. The running causal satellite worker can additionally publish `causal_satellite.journal.degraded` while its loop is active. Storage lifecycle, centered custody and Silo share the ProcessingGraph meter. ReplayRunner's local transport measures explicit archived replay. The operator meter includes API-key outcomes. The shared registration also subscribes to `HVO.SkyMonitor.Authentication`. The application records its API-key counter on the Operator meter. The Enterprise registration includes Kestrel, HTTP connections, routing, diagnostics, rate limiting, HTTP client, DNS and TLS. The default view aggregates these streams without application dimensions, with the HTTP status and route-match exceptions above. Framework/runtime signals include `System.Runtime`, ASP.NET Core hosting/routing/circuits, and HTTP client instrumentation. Only the bounded dimensions above reach the readers. The contract includes positive assertions for LOH generation, legitimate dimensions, the overflow aggregate and its preserved count. [Contract tests](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/CameraAgentTelemetryContractTests.cs)

The registered reader emitted 19 `System.Runtime` instruments in both collecting modes. With the common `dotnet.` prefix, the names below identify the corresponding measurements.

| Signals | Instrument names after the prefix | Observed dimensions |
| --- | --- | --- |
| CPU, memory and exceptions | `process.cpu.count`, `process.cpu.time`, `process.memory.working_set`, `exceptions` | CPU time retains `cpu.mode`. Exceptions aggregate across types. |
| GC and allocation | `gc.collections`, `gc.heap.total_allocated`, `gc.last_collection.heap.fragmentation.size`, `gc.last_collection.heap.size`, `gc.last_collection.memory.committed_size`, `gc.pause.time` | Collection count, heap size and fragmentation retain `gc.heap.generation`. |
| Workers and contention | `thread_pool.queue.length`, `thread_pool.thread.count`, `thread_pool.work_item.count`, `monitor.lock_contentions`, `timer.count` | No measurement labels. |
| Loader and JIT | `assembly.count`, `jit.compilation.time`, `jit.compiled_il.size`, `jit.compiled_methods` | No measurement labels. |

A separate authenticated HTTP scrape returned 211 samples across 56 metric families in 33,196 bytes. It emitted server request duration, routing match attempts, Kestrel active/queued connections, HTTP client active requests/open connections, request duration and time in queue. Its `target_info` identified the service name/version and telemetry SDK name/language/version. Requesting a private-looking missing route with a caller-supplied correlation header exposed neither value. Additional enabled framework instruments start producing points when their features receive work, including Blazor circuits.

## Prometheus sample budget

One populated counter or gauge label set contributes one sample per scrape. A duration histogram contributes 13 (ten finite buckets, `+Inf`, sum and count). An ordinary non-time histogram with the SDK's 15 finite boundaries contributes 18. Each of the two workload byte histograms has seven finite boundaries and contributes 10. Count the emitted samples after metric relabeling, including exporter metadata. Prometheus adds its own scrape health metrics separately.

The table budgets one fully featured Enabled process, including archived replay, secondary lanes, optional workers and failed operations. It sums distinct label sets over the reader's lifetime, so successive outcomes can appear together even after an incident clears. **C = 66** reserves 64 labeled points, an unlabelled point and an overflow point for a stream whose combinations can reach the SDK limit. The figures are upper bounds. Cross-products include outcomes that may occur only on different operations, and a reserve can exceed the number of points observed. The smaller W1/W2 workload scrape above exercises only part of this census.

| Meter or exporter source | Label-set derivation | ×1 | ×13 | ×18 | ×10 | Maximum budgeted samples |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Automation | Six command results, three triggers × seven run outcomes for count and duration | 27 | 21 | 0 | 0 | 300 |
| Calibration | Nine normalized acquisition results, five master kinds × success/failure, 25 selection reasons with a derived result. Reserve C each for failure boundary/reason and both stored inventory gauges. | 232 | 44 | 0 | 0 | 804 |
| Capture | Two capture modes on two counters, four millisecond histograms, gain and temperature | 4 | 8 | 4 | 0 | 180 |
| CaptureControl | Two cadences on cycles, jitter and cycle duration. Eight segments × two cadences, five metering outcomes, 13 decision reasons × four regimes (including none), one admission counter | 65 | 77 | 0 | 0 | 1,066 |
| CaptureLanes | Standard, transient, environment-association and up to 16 secondary names. Required flags, queued/coalesced, claimed/empty and five processing/ack outcomes can accumulate through configuration changes. Reserve C on 12 labeled scalar streams and three labeled durations, one point each for accepting and lock wait. | 793 | 199 | 0 | 0 | 3,380 |
| CausalSatellite | 21 comparison reasons and four queue/journal/work failures, five candidate dispositions, revisions and the optional degraded-journal gauge. Latency and compatibility each have one point. | 32 | 1 | 1 | 0 | 63 |
| DeploymentLocation | Five operations × eight outcomes, including both `other` values, on the counter and duration | 40 | 40 | 0 | 0 | 560 |
| EnvironmentalAcquisition | Six triggers, four association statuses and six scalar state readings. Acquisition trigger/kind/outcome/reason can fill C. Four schemas × three commit outcomes feed the count, duration and payload bytes. History duration has 14 kinds plus All. | 94 | 93 | 12 | 0 | 1,519 |
| Notifications | Four unlabelled counters plus a delivery counter and duration, each with test/live × sent/failed | 8 | 4 | 0 | 0 | 60 |
| Operator | Four unlabelled counters, two API-key outcomes, six transient query outcomes. Two unlabelled durations and one unlabelled byte histogram accompany the transient query duration and bytes. | 12 | 8 | 7 | 0 | 242 |
| OrbitalElements | Eight attempt outcomes and six scalar readings, five fetch dispositions, one raw-byte histogram | 14 | 5 | 1 | 0 | 97 |
| ProcessingGraph, custody and Silo | Three execution classes including ephemeral, five graph outcomes, four node outcomes × two required flags × three classes, six roles. Duration points are 15 graph + 2 dependency + 24 recipe + 12 persistence + 1 validation + 1 replay wait + 1 storage wait + 6 archive verification. Scalar counts are detailed below. | 323 | 62 | 1 | 0 | 1,147 |
| RawIngress | Two committed counters, three failure and two cancellation phases, nine transaction operations × two results, two checkpoint and two wakeup results, six reconciliation outcomes, seven gauges. Two commit outcomes and one lock wait have durations. | 42 | 3 | 0 | 0 | 81 |
| ReplayRunner | Six job outcomes on count and execution time, two directions × two kinds on transfer bytes, two frame-count directions, one heartbeat and one dispatch duration | 13 | 7 | 0 | 0 | 104 |
| SmallBodies | Five refresh outcomes, one unlabelled seed and one duration histogram | 6 | 1 | 0 | 0 | 19 |
| SpaceWeather | Four products × eight attempt outcomes, four attention kinds, seven run outcomes, four retention kinds, four ages, eight families, two halt scopes and one store size. Fetch time and bytes each have four products. | 62 | 4 | 4 | 0 | 186 |
| Transients | Budget ten causal outcomes (six literals including storage failure and four background statuses) and six centered outcomes (five states and storage failure). Each has a count and duration. Add two backlog kinds and three evidence counters. | 21 | 16 | 0 | 0 | 229 |
| Workload | Nine operations × seven outcomes, including failure, cancellation, busy, locked and incomplete. Three cache events, one pending gauge, scene metadata bytes and SVG thread allocation bytes. Seven Silo phases for timings and SQLite opens, and seven phases × four S3 verbs for requests. | 39 | 70 | 0 | 2 | 969 |
| **Application subtotal** | **178 instruments plus the worker's degraded-journal gauge** | **1,827** | **663** | **30** | **2** | **11,006** |
| System.Runtime | 19 scalar families, one extra CPU mode and up to four extra generation values each on collections, heap size and fragmentation | 32 | 0 | 0 | 0 | 32 |
| HTTP response status | C each for the server and client request-duration histograms, covering incident responses and requests without status | 0 | 132 | 0 | 0 | 1,716 |
| Other framework signals | Kestrel (6 scalar, 2 duration), SignalR (1, 1), diagnostics (1, 0), routing (C, 0), rate limiting (3, 2), circuits (2, 1), remaining HTTP client (2, 2), DNS (0, 1), TLS reserve (1, 1) | 82 | 10 | 0 | 0 | 212 |
| Enterprise meter reserve | Three sampling, two operation and five exception instruments. All tags are dropped. Budget all ten at the larger default histogram width. | 0 | 0 | 10 | 0 | 180 |
| Exporter metadata | One target plus a scope allowance for 18 application meters, Authentication, System.Runtime, circuits, nine standard Enterprise-registered meters and the Enterprise meter itself | 32 | 0 | 0 | 0 | 32 |
| **Full-feature incident budget** | **Scalar points + expanded histograms + metadata** | **1,973** | **805** | **40** | **2** | **13,178** |

The ProcessingGraph scalar subtotal is 3 execution starts + 16 graph counts (including validation) + 25 node counts (including validation) + 24 node outcomes + 12 output counts + 12 output byte counters + 6 recovered roles + 2 cleanup-failure flags + 6 replay dispositions + 9 backlog gauges + 1 custody refusal + 4 staging outcomes + 3C Silo retention/archive/restore transition points + 3 exact-version miss kinds + 2 unlabelled archive gauges. Writer-to-prefix lag and oldest due receipt age report values from the latest successful worker poll. Silo headroom adds one default histogram. Publication-lock wait has one duration point, and archive reads budget five kinds. [Processing producer](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureProcessingTelemetry.cs) · [Silo archive producer](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloOperationsTelemetry.cs) · [Bounded metric views](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorMetricViews.cs)

Before the #2413 archive verification instruments, the full-feature Linux review probe emitted **3,873 samples** using conservative enum and literal values. The original 112-sample allowance projects **3,985**. Exporting lag and age as gauges reduces that allowance by 29, giving a revised projection of **3,956**. The Silo publication streams add up to 126 samples to that projection in Enabled mode. Use **about 4,000** as the steady-state operating budget. The shipped **16,000** guard allows 2,822 samples above the incident budget. Trend `scrape_samples_post_metric_relabeling{job="cameraagent"}`, investigate sustained growth above 4,000, unexpected overflow and concentration in duration buckets. Crossing 16,000 rejects the entire scrape, sets `up=0` and fires `CameraAgentMetricsUnavailable` after two minutes. Check Prometheus's last scrape error and compare lane configuration and failure labels with this census before raising the guard. [Scraper](../../deploy/observability/cameraagent/prometheus.yml) · [Alert rules](../../deploy/observability/cameraagent/cameraagent.rules.yml)

A separate Linux x64 check before small-body telemetry activated all 168 application instruments on the small Enabled host and took an authenticated scrape. It seeded the synchronous instruments, then populated the workload operation/outcome matrix, claim/processing/acknowledgement outcomes for 19 lane names, deployment-location outcomes and the capture-control reason/regime matrix. The scrape returned **5,141 samples** across 184 metric families in 851,623 bytes. The workload duration emitted 832 (63 labeled points plus the unlabelled seed, each × 13), the scene metadata byte histogram emitted 10, and the unlabelled capture gain histogram emitted 18. These injected label combinations check the expansion and available headroom independently of the steady-state measurement.

## Stock Silo overhead

Every benchmark arm sets `HVO.SkyMonitor.CameraAgent.Common` logging to `Warning`. The production default is `Information`. Enabled and Baseline use the same logging level and export path, so the setting does not change their matched comparison. The Disabled-to-Baseline delta excludes the volume and cost of exporting Information-level CameraAgent.Common logs. [Workload configuration](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/TelemetryWorkload.cs) · [Production defaults](../../src/HVO.SkyMonitor.CameraAgent/appsettings.json)

Values are medians [minimum–maximum] across five fresh processes per workload and profile with both Prometheus and OTLP configured. Each trial p95 uses 30 measured frames after five warm-ups. The trial file retains per-frame latency, collector deltas, GC counts, durable I/O and output digests. [Trial results](cameraagent-telemetry-overhead-244-results.json)

| Workload | Profile | CPU ms/frame | Allocated MiB/s | Peak RSS MiB | Peak LOH MiB | GC pause ms | Collections Gen 0/1/2¹ |
| --- | --- | --- | --- | --- | --- | --- | --- |
| W1 | Disabled | 341.4 [335.8–368.3] | 236.3 [224.9–245.6] | 417.0 [407.1–418.4] | 81.7 [72.3–81.8] | 171.1 [166.5–173.3] | 361/45/30 |
| W1 | Baseline | 364.1 [333.7–370.0] | 228.7 [213.8–237.2] | 426.0 [412.2–434.8] | 80.2 [71.0–90.5] | 207.9 [206.4–213.9] | 360/31/30 |
| W1 | Enabled | 362.7 [337.0–369.0] | 230.1 [219.1–236.6] | 421.0 [409.2–426.5] | 80.2 [70.8–81.7] | 184.9 [182.3–219.0] | 360/40/30 |
| W1 | Refused | 344.7 [321.4–371.8] | 237.5 [224.1–241.3] | 412.4 [410.3–425.0] | 72.4 [71.0–81.7] | 186.6 [179.7–191.3] | 361/39/30 |
| W2 | Disabled | 941.3 [930.0–951.0] | 372.4 [364.9–380.5] | 1,021.2 [1,014.3–1,027.0] | 480.3 [480.3–487.2] | 434.7 [393.1–468.9] | 1210/79/49 |
| W2 | Baseline | 962.0 [957.0–981.4] | 372.9 [357.9–374.9] | 1,044.8 [1,029.3–1,056.4] | 487.2 [482.8–493.8] | 563.3 [551.9–568.4] | 1213/52/51 |
| W2 | Enabled | 960.9 [958.4–977.4] | 373.4 [354.3–375.0] | 1,027.9 [828.9–1,049.3] | 482.2 [228.8–496.1] | 561.9 [534.7–581.0] | 1218/60/57 |
| W2 | Refused | 965.1 [945.7–971.3] | 371.0 [367.7–374.8] | 1,027.7 [1,012.0–1,050.7] | 482.1 [481.6–486.3] | 539.8 [527.7–561.6] | 1218/58/56 |

¹ Median collection counts during the 30 measured frames, after warm-up and the initial forced collection.

| Workload | Profile | Exposure start p95 µs | Capture p95 ms | Processing p95 ms | Publication p95 ms | Frames/s |
| --- | --- | --- | --- | --- | --- | --- |
| W1 | Disabled | 8.2 [7.8–9.8] | 42.6 [41.2–43.4] | 202.4 [171.3–228.5] | 351.2 [322.0–441.5] | 2.826 [2.692–2.937] |
| W1 | Baseline | 8.9 [7.7–9.4] | 41.7 [40.3–46.6] | 226.2 [180.2–272.8] | 439.6 [330.6–461.2] | 2.732 [2.555–2.831] |
| W1 | Enabled | 8.1 [7.3–9.8] | 42.1 [40.1–42.8] | 218.2 [197.5–232.6] | 387.3 [352.1–464.8] | 2.746 [2.618–2.824] |
| W1 | Refused | 7.9 [7.4–8.8] | 43.2 [40.0–45.0] | 179.8 [175.8–246.7] | 351.3 [327.0–465.5] | 2.835 [2.676–2.877] |
| W2 | Disabled | 8.1 [7.7–8.8] | 290.7 [278.6–304.5] | 576.1 [538.4–632.4] | 833.5 [801.4–939.5] | 0.949 [0.930–0.970] |
| W2 | Baseline | 8.1 [7.4–9.5] | 279.3 [277.7–283.6] | 553.4 [547.1–646.0] | 822.0 [796.9–916.9] | 0.950 [0.912–0.955] |
| W2 | Enabled | 10.5 [8.2–12.2] | 276.0 [269.0–284.1] | 556.2 [544.1–642.3] | 821.5 [798.8–948.4] | 0.951 [0.902–0.955] |
| W2 | Refused | 8.8 [7.9–10.4] | 278.1 [273.5–280.2] | 572.2 [548.4–643.5] | 837.6 [802.4–931.4] | 0.945 [0.936–0.954] |

### Admission decision

| Workload | Comparison | CPU/frame | Allocation rate | RSS | LOH | Start p95 | Publication p95 | Frames/s |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| W1 | Disabled → Baseline | +6.63% | -3.22% | +2.14% | -1.82% | +8.54% | +25.17% | -3.34% |
| W1 | Baseline → Enabled | -0.39% | +0.62% | -1.15% | +0.09% | -8.99% | -11.90% | +0.52% |
| W1 | Enabled → Refused | -4.95% | +3.19% | -2.05% | -9.77% | -2.47% | -9.30% | +3.26% |
| W2 | Disabled → Baseline | +2.21% | +0.13% | +2.31% | +1.44% | +0.00% | -1.38% | +0.08% |
| W2 | Baseline → Enabled | -0.12% | +0.14% | -1.62% | -1.04% | +29.63% | -0.06% | +0.13% |
| W2 | Enabled → Refused | +0.43% | -0.65% | -0.01% | -0.02% | -16.19% | +1.96% | -0.63% |

**W1 passed every Enabled-versus-Baseline limit. W2 failed the exposure-start limit.** W2 exposure-start p95 rose by 2.4 µs, from 8.1 to 10.5 µs. The maximum allowed was 8.505 µs. Its CPU, allocation, RSS, LOH, publication latency and throughput met their limits. A failed start gate rejects the combined W2 Enabled configuration even when capture and publication succeed. The virtual module timestamps exposure start before its wait, image rendering and durable work. The fixture uses the initialized virtual graph without a per-capture graph lookup. The trial data cannot attribute the difference to a particular exporter, scheduler or hardware delay. [Virtual camera clock boundary](../../src/HVO.SkyMonitor.CameraAgent.Common/Modules/VirtualSky/VirtualSkyCameraModule.cs)

The W1 comparison with telemetry disabled also matters for sizing a new installation. Baseline used 6.63% more CPU per frame and had 25.17% higher median publication p95 than Disabled. On W2, Baseline stayed within the same numeric allowances relative to Disabled, with 2.21% more CPU per frame and equal median exposure-start p95. The predeclared decision for the additional profiling signals compares Enabled with Baseline.

The largest observed collector CPU was 0.00032 core. Its highest RSS was 81.0 MiB. This measures the private receiver and no-op backend. A downstream storage and retention deployment needs its own capacity allowance.

| Profile | Scrape samples, min–max | Accepted metric points | Accepted spans | Accepted log records | Receiver refusals/failures |
| --- | --- | --- | --- | --- | --- |
| Disabled | 0–0 | 0 | 0 | 0 | 0 |
| Baseline | 318–318 | 2410 | 42 | 566 | 0 |
| Enabled | 406–406 | 2585 | 71 | 614 | 0 |
| Refused | 406–419 | 0 | 0 | 0 | 0 |

A refused TCP connection delivers zero telemetry to the receiver. Its rejection counter measures only requests that arrive. The stalled-peer contract independently observes pending metric and trace requests, verifies local publication before either response, returns HTTP 503, and verifies a subsequent successful metric and trace request on the same providers. Queue capacity and batch size are exercised by the configuration test. The SDK exposes no application acknowledgement for individual spans dropped from a full queue.

W1 per-frame resource sampling changed median CPU/frame by +2.09%, elapsed time by -1.48% and allocation rate by +1.58%.

W2 per-frame resource sampling changed median CPU/frame by +0.77%, elapsed time by -0.49% and allocation rate by +0.50%. Its Baseline exposure-start p95 was 10.8 µs with per-frame resource sampling omitted and 8.1 µs with sampling. This variation limits attribution at the microsecond scale. The 5% rejection threshold still applies.

Across the stock trials, each frame reached one pending item and finished with zero pending, leased, retry or quarantine work. Each 30-frame trial recorded 60 ingress transactions, zero transaction failures, 60 file flushes and 60 directory syncs.

W1 measured raw-sequence SHA-256 was `E1847EF707E487C2ECEA0BC59D93B67AE7CD4F7FEE7D7B5A6EACDAF3A9605C84`. The reopened final preview SHA-256 was `A41BCA72B340219CC65051E93D4330484DC738A41859D96E24BC05DB3535F44C`.

W2 measured raw-sequence SHA-256 was `0D137506D501CECC16CD650567D57C7E1491F2A8440AECD8C46FF2D7211B5DC4`. The reopened final preview SHA-256 was `02C1C7F90DB6D2064F92FDCA9316ED526CF80DE44D862106315241C6219ED4DC`.

The initial in-memory W1 trial set passed the numerical limits. W2 Baseline and Enabled used 1,761.1 and 2,055.7 MiB of peak LOH respectively, an increase of 16.73%. CPU/frame changed by −0.21%, peak RSS by +3.46% and throughput by −0.18%. The adapter retains frame versions in the measured process. This configuration failed the memory criterion. The independent stock-store campaign removes that retention from CameraAgent accounting. Both configurations produced the same output digests.

### W2 with only the authenticated scrape

The follow-up comparison used the same app, production store and limits. Both profiles produced an authenticated scrape in all five trials. The independent receiver accepted zero OTLP metric points, spans or log records throughout these runs.

| Measure | Baseline median [min–max] | Enabled median [min–max] | Change |
| --- | ---: | ---: | ---: |
| CPU ms/frame | 943.7 [929.8–954.1] | 946.1 [931.3–960.5] | +0.26% |
| Allocation MiB/s | 368.4 [346.9–375.3] | 370.8 [362.3–374.7] | +0.67% |
| Peak RSS MiB | 1,017.7 [808.6–1,025.7] | 1,019.6 [815.3–1,056.8] | +0.19% |
| Peak LOH MiB | 481.2 [229.2–487.5] | 482.3 [479.3–488.0] | +0.22% |
| GC pause ms | 522.4 [517.3–523.3] | 524.0 [498.2–538.9] | +0.31% |
| Exposure start p95 µs | 8.6 [7.9–8.8] | 9.3 [7.4–9.6] | +8.14% |
| Capture p95 ms | 279.7 [270.1–288.5] | 277.1 [275.4–291.6] | -0.96% |
| Processing p95 ms | 645.0 [553.4–679.9] | 579.9 [551.2–638.4] | -10.10% |
| Publication p95 ms | 927.7 [829.9–985.2] | 828.8 [812.6–935.6] | -10.66% |
| Frames/s | 0.938 [0.884–0.956] | 0.945 [0.923–0.955] | +0.68% |

**Scrape-only Enabled also exceeded the W2 start limit.** Its 9.3 µs median was 8.14% above the 8.6 µs Baseline, against a maximum of 9.03 µs. All other admission metrics passed. Removing the OTLP endpoint alone did not resolve the observed start difference. Retain Baseline on W2. Detailed workload histograms, SVG/cache counters and optional circuit signals in Enabled remain available for a separately qualified diagnostic session.

The retained W2 Baseline also ran once against a TCP endpoint reserved without a listener. Probes confirmed connection refusal before and after the run. All 30 measured captures processed and acknowledged, the output digests matched, terminal backlog was zero and the scrape returned 331 samples. The collector received zero metric points, spans and log records. This functional witness recorded 60 transactions, zero failures, 60 file flushes and 60 directory syncs. The five-trial Baseline results above supply the overhead comparison.

## Matched workload and reproduction

The host was an Apple M5 Max with 18 CPU cores and 128 GiB RAM running macOS 27.0.1 (26A434). Apple container 1.7.1 ran the pinned `mcr.microsoft.com/dotnet/sdk:10.0.402` Linux ARM64 image. The SDK image index was `sha256:747cbade5bfd918a175ac32f8f1d931edec2c7d0d5397a3de72eaef1ac1f66d2`. The Ubuntu 24.04 guest used kernel 6.18.56, glibc 2.39, ext4 on local SSD, .NET runtime 10.0.13 and Release testhost defaults (workstation GC). Apple container allocated eight CPUs plus one overhead CPU. Linux exposed CPUs 0–8 and enforced an eight-core quota (`cpu.max = 800000 100000`) and 24 GiB of memory (`memory.max = 25769803776`). SQLite used the pinned 3.53.3 native package. Production Silo admission, SQLite state, local spool, codec and publication code ran against two storage arrangements.

1. The initial characterization used the acceptance suite's private, versioned in-memory object store. It kept payload versions on the application's managed heap. Its W2 LOH result triggered the stock-storage comparison. Those preliminary runs preceded the final exporter bounds and binary identity recording.
2. The repository's Silo qualification fixture provisioned the pinned ARM64 stock image using Docker 29.1.3, with sync writes, compression off, one CPU, 1 GiB and a private network. Each trial started with fresh credentials, a scoped writer, an empty versioned bucket, and a verified marker and fence. The application used its production S3 client. Storage-server CPU and memory belong to that separate process. [Stock fixture](../../scripts/lib/cameraagent_silo_qualification.py) · [Trial runner](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/run_stock_trial.py)

W1 used the shipped ASI174 Mono16 profile at 1936 × 1216 (4,708,352 bytes/frame), configuration file SHA-256 `970a1bafacd4f5cb1c1c554e38b2b2d1bef6acc512397ebdab3a7ab079dffa24`. W2 used the ASI178 RGGB16 profile at 3096 × 2080 (12,879,360 bytes/frame), configuration file SHA-256 `5d53322e1a1cc56210e3c9b2d23cefee63f12ba81d8ac46d1a3f770fc63975bd`. Both used seed 2025, the same subset catalog (`7912c279a5c6fd3fc26fceb35987b6caa72425232e65db991f28d657ba70b682`), fixed scene and sequence epoch 2025-01-15 08:00 UTC, five-millisecond exposures, and gain 1. The standard lane executed the same two shipped steps, ProjectedScene and Preview, each consuming raw input. The harness drives both worker boundaries explicitly. Other background work is idle. W3 queue recovery and W4 concurrent-client contention belong to deployment or storage qualification. The software changes here affect telemetry aggregation and export.

The admission limits were recorded before the first campaign. Compare Enabled with Baseline using the median of five independent trials. CPU/frame, allocation rate, exposure-start p95 and local-publication p95 may rise by at most 5%. Throughput must retain at least 95%. Peak RSS and LOH may rise by at most the greater of 5% or 4 MiB. Require matching output digests, zero terminal backlog and no lost acknowledgement. The independent collector has a 0.05-core and 128-MiB allowance per agent. [Predeclared qualification plan](cameraagent-profiling-qualification.md)

Five independent processes per workload/arm each ran five warm-ups and 30 measured frames. The stock campaign repeated its first round after the final exporter corrections. Its replacement trials interleaved with the remaining rounds under the same exclusive host lock. Startup and finish times in the trial results give the observed order. All admitted stock rows use the same four recorded application, telemetry and test module versions. Each began with empty queues and one in-flight frame. The next frame starts after acknowledgement. Each measurement includes one authenticated scrape and one parallel push, even in short trials, in addition to any periodic export. `Disabled` expects HTTP 404. `Refused` uses the Enabled profile and a closed loopback listener for the entire trial. The separate small-frame test blocks real metric and trace requests, completes a second capture, reads its published preview and checks the same reader can export again. A private HTTP/protobuf OpenTelemetry Collector 0.139.0 with a no-op exporter measured receiver cost separately from the test process. The nominated ARM64 collector archive had SHA-256 `d1f9aedb75dd5bb7fbfa9a9833481b0a8806918a8bfd1a537b5c5af289f2e584`.

The branch started at `90b8136163a5ea0b80aeb75af94a949cc95dfed1` on `development/v1`. The 13 changed application, test and deployment files matched the bytes in the measurement guest. Their sorted SHA-256 manifest has digest `998aa41a5c2a38749d656b6b9acd6b688e9df5b493aece1484044d76267d97f5`. On Linux, check the candidate checkout with the following command.

```bash
git diff --name-only -z 90b8136163a5ea0b80aeb75af94a949cc95dfed1 HEAD -- deploy src tests |
  LC_ALL=C sort -z | xargs -0 sha256sum | sha256sum
```

The following commands run inside a disposable Linux SDK environment from the repository root. Use Bash, a private temporary root, eight vCPUs, 24 GiB, adequate storage and an otherwise idle host. Run the collector and test process under the same non-root user in the same PID namespace. The stock run requires access to a local Linux Docker daemon and the pinned Silo image. The Unit contract and in-memory measurement work with Docker disabled. On the assigned Mac each build, test and format invocation used the host wrapper `/opt/homebrew/bin/flock --close /tmp/hvo-heavy-gate.lock container exec ...`. The local package cache or a configured restore source must provide the pinned dependencies.

```bash
export MSBUILDDISABLENODEREUSE=1 TMPDIR=/tmp/s244
mkdir -p "$TMPDIR" && chmod 0700 "$TMPDIR"
dotnet --version
dotnet build HVO.SkyMonitor.v9.slnx -c Release -p:TreatWarningsAsErrors=true

archive="$TMPDIR/otelcol_0.139.0_linux_arm64.tar.gz"
curl --fail --location --output "$archive" \
  https://github.com/open-telemetry/opentelemetry-collector-releases/releases/download/v0.139.0/otelcol_0.139.0_linux_arm64.tar.gz
printf '%s  %s\n' d1f9aedb75dd5bb7fbfa9a9833481b0a8806918a8bfd1a537b5c5af289f2e584 "$archive" | sha256sum --check || exit 1
tar -xzf "$archive" -C "$TMPDIR" otelcol

cat > "$TMPDIR/collector.yml" <<'YAML'
receivers:
  otlp:
    protocols:
      http:
        endpoint: 127.0.0.1:4318
exporters:
  nop: {}
service:
  pipelines:
    metrics: {receivers: [otlp], exporters: [nop]}
    traces: {receivers: [otlp], exporters: [nop]}
    logs: {receivers: [otlp], exporters: [nop]}
YAML
"$TMPDIR/otelcol" --config="$TMPDIR/collector.yml" > "$TMPDIR/collector.log" 2>&1 &
export HVO_244_COLLECTOR_PID=$!
trap 'kill "$HVO_244_COLLECTOR_PID" 2>/dev/null || true' EXIT
curl -fsS --retry 10 --retry-connrefused http://127.0.0.1:8888/metrics >/dev/null || exit 1
export HVO_244_OTLP_ENDPOINT=http://127.0.0.1:4318
project=tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock dotnet test "$project" -c Release --no-build \
  --filter 'FullyQualifiedName~CameraAgentTelemetryContractTests&TestCategory=Unit' \
  --logger 'trx;LogFileName=contract.trx' --results-directory "$TMPDIR/contracts"

# Use `store=memory` for the in-process control. Begin with a fresh results tree.
store=stock
runner="$project/Telemetry/run_stock_trial.py"
if [[ "$store" == stock ]]; then
  docker pull docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329
fi
orders=('Disabled Baseline Enabled Refused' 'Baseline Refused Disabled Enabled'
        'Enabled Disabled Refused Baseline' 'Refused Enabled Baseline Disabled'
        'Disabled Enabled Baseline Refused')
for round in 1 2 3 4 5; do
  for arm in ${orders[round-1]}; do
    workloads='W1 W2'
    if ((round % 2 == 0)); then workloads='W2 W1'; fi
    for workload in $workloads; do
      row="$workload$arm"
      out="$TMPDIR/$store/$round/$row"
      before=$(mktemp "$TMPDIR/before.XXXXXX")
      curl -fsS http://127.0.0.1:8888/metrics > "$before" || exit 1
      if [[ "$store" == stock ]]; then
        python3 "$runner" "$workload" "$arm" "$out" || exit 1
      else
        mkdir -p "$out"
        DOCKER_HOST=unix:///tmp/hvo-no-docker.sock dotnet test "$project" -c Release --no-build \
          --filter "Name=$row" --logger "trx;LogFileName=$row.trx" --results-directory "$out" || exit 1
      fi
      mv "$before" "$out/before.prom"
      curl -fsS http://127.0.0.1:8888/metrics > "$out/after.prom" || exit 1
    done
  done
  if [[ "$store" == stock ]]; then
    for workload in $workloads; do
      python3 "$runner" "$workload" Baseline "$TMPDIR/controls/$round/$workload" --observer-control || exit 1
    done
  fi
done
```

Run this check against a fresh five-round results tree. It reports the profile medians, verifies the output digests and exits nonzero for an exceeded limit. The combined campaign below reproduced a single W2 start-latency rejection.

```bash
python3 - "${comparison_root:-$TMPDIR/$store}" "${comparison_profile:-combined}" <<'PYTHON'
import hashlib, json, statistics, sys
from pathlib import Path

root = Path(sys.argv[1])
profile = sys.argv[2]
assert profile in ("combined", "pull-only")
workloads = ("W2",) if profile == "pull-only" else ("W1", "W2")
arms = ("Baseline", "Enabled") if profile == "pull-only" else ("Disabled", "Baseline", "Enabled", "Refused")
keys = ("cpuMsPerFrame", "allocatedMiBPerSecond", "peakRss", "peakLoh",
        "startP95Ms", "captureP95Ms", "processingP95Ms", "publicationP95Ms",
        "framesPerSecond", "gcPauseMs")
print("workload profile", *keys)
failures = []
for workload in workloads:
    outputs = set()
    medians = {}
    for arm in arms:
        rows = []
        for run in range(1, 6):
            trial = root / str(run) / (workload + arm)
            attachment, = trial.rglob(f"{workload}-{arm}.json")
            row = json.loads(attachment.read_text())
            assert row["count"] == 30 and row["peakPending"] == 1 and row["finalPending"] == 0
            frames = row["frames"]
            assert [f["Sequence"] for f in frames] == list(range(6, 36))
            digest = hashlib.sha256(b"".join(bytes.fromhex(f["RawSha256"]) for f in frames))
            assert digest.hexdigest().upper() == row["rawSha256"]
            outputs.add((row["rawSha256"], row["previewSha256"]))
            rows.append(row)
        medians[arm] = {k: statistics.median(r[k] for r in rows) for k in keys}
        print(workload, arm, *(round(medians[arm][k], 4) for k in keys))
        for metric, limit in (("collectorCores", 0.05), ("collectorRss", 128 * 1024**2)):
            if max(r[metric] for r in rows) > limit:
                failures.append((workload, arm, metric))
    assert len(outputs) == 1
    baseline, enabled = medians["Baseline"], medians["Enabled"]
    for metric in ("cpuMsPerFrame", "allocatedMiBPerSecond", "startP95Ms", "publicationP95Ms"):
        if enabled[metric] > 1.05 * baseline[metric]:
            failures.append((workload, "Enabled", metric))
    for metric in ("peakRss", "peakLoh"):
        if enabled[metric] - baseline[metric] > max(4 * 1024**2, 0.05 * baseline[metric]):
            failures.append((workload, "Enabled", metric))
    if enabled["framesPerSecond"] < 0.95 * baseline["framesPerSecond"]:
        failures.append((workload, "Enabled", "framesPerSecond"))
if failures:
    sys.exit(f"Outside the declared budget: {failures}")
print("Within all declared resource limits.")
PYTHON
```

Each TRX attaches the JSON report with all 30 frames, SHA-256 values and trial boundaries. CPU is process CPU per frame. Allocation rate is total process allocations divided by elapsed wall time. GC counts and pause duration are deltas after warm-up. RSS is sampled after each frame, and LOH is the largest observed last-GC generation-3 size. The same sampling runs in all arms. The observer-control trials omit the per-frame process, collector and LOH samples and retain the same frame timing and scrape/export. Peaks between frames remain outside the sampling resolution. The ingress transaction, file flush and directory sync counters count the measured frames after warm-up. Application CPU includes testhost and its client, while the stock store and collector run separately. Start latency measures wall time from request construction to the virtual module's reported exposure start. Capture includes the exposure and render. Processing measures the standard handler through acknowledgement. Publication spans completed capture to acknowledgement, including raw ingress, Silo settlement and processing. Collector CPU is the process CPU delta in cores, RSS is its sampled resident set. Receiver counters bracket each complete test invocation, including startup, warm-up and provider disposal. The application CPU, GC and latency columns cover the 30 measured frames. Each trial checks durable backlog, raw length and output lineage, and reopens the last preview bytes for a digest comparison. [Benchmark](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/CameraAgentTelemetryOverheadTests.cs) · [Workload](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/TelemetryWorkload.cs)

### W2 scrape-only comparison

At 20:39 UTC on November 30, the W2 results already placed the combined Prometheus and OTLP profile outside the exposure-start limit. Before running a narrower configuration, we fixed one follow-up comparison. It uses the same binaries, stock store, warm-up, 30 frames and resource sampling. Leave `HVO_244_OTLP_ENDPOINT` empty for both Baseline and Enabled. Run five fresh processes for each, alternate their order by round and apply all the original application thresholds. The existing collector stays idle as a negative control. Require a positive authenticated scrape, matching output hashes, an empty terminal backlog and zero OTLP deliveries.

```bash
for round in 1 2 3 4 5; do
  arms=(Baseline Enabled)
  if ((round % 2 == 0)); then arms=(Enabled Baseline); fi
  for arm in "${arms[@]}"; do
    out="$TMPDIR/pull-only/$round/W2$arm"
    before=$(mktemp "$TMPDIR/before.XXXXXX")
    curl -fsS http://127.0.0.1:8888/metrics > "$before" || exit 1
    HVO_244_OTLP_ENDPOINT='' python3 "$runner" W2 "$arm" "$out" || exit 1
    mv "$before" "$out/before.prom"
    curl -fsS http://127.0.0.1:8888/metrics > "$out/after.prom" || exit 1
  done
done
comparison_profile=pull-only
comparison_root="$TMPDIR/pull-only"
```

Repeat the resource check above with those two variables set. Check that the receiver's accepted metric points, spans and log records are equal in each pair of collector snapshots.

To reproduce the retained W2 Baseline outage witness, use the same stock trial runner and collector. The reserved port prevents another process from taking the port during the test.

```bash
python3 - "$runner" "$TMPDIR/baseline-refused/1/W2Baseline" <<'PYTHON'
import errno, os, socket, subprocess, sys
from pathlib import Path
from urllib.request import urlopen

runner, out = sys.argv[1], Path(sys.argv[2])
def snapshot():
    with urlopen("http://127.0.0.1:8888/metrics", timeout=3) as response:
        return response.read()

with socket.socket() as reserved:
    reserved.bind(("127.0.0.1", 0))
    address = reserved.getsockname()
    def verify_refused():
        with socket.socket() as probe:
            probe.settimeout(2)
            assert probe.connect_ex(address) == errno.ECONNREFUSED

    verify_refused()
    before = snapshot()
    env = dict(os.environ, HVO_244_OTLP_ENDPOINT=f"http://127.0.0.1:{address[1]}")
    subprocess.run([sys.executable, runner, "W2", "Baseline", str(out)], check=True, env=env)
    verify_refused()
    (out / "before.prom").write_bytes(before)
    (out / "after.prom").write_bytes(snapshot())
PYTHON
```

## Stock Silo process failure and recovery

The existing Silo qualification smoke ran a separate standalone CameraAgent process with `Enabled`, a reachable OTLP receiver and the stock store. For each camera, the fixture stopped its own Silo process, witnessed a subsequent durable spool admission, restarted Silo and verified the exact published object versions and checksums. At a three-second cadence, monochrome recorded 1.214 s of outage and a 3.036 s admission gap. Bayer recorded 1.198 s and a 3.021 s gap. Both had zero missed admissions. The Release CameraAgent DLL SHA-256 was `1b6b1816a4e223eb152af59bf42b0796ccb53470541e540569f22fd43ee14ca2` in both runs. The smoke reported `silo-failure: pass` and `qualification-incomplete` for the broader storage campaign, which includes installed-device and power-loss scenarios. [Silo outage witness and recovery assertions](../../scripts/lib/cameraagent_silo_qualification.py)

With the same private collector running, execute this on a disposable Linux Docker host as its non-root runtime user. The private parent directories must reside on local ext4. Both output locations must be fresh.

```bash
Telemetry__ProductionProfiling=Enabled \
  OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4318 OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf \
  ./scripts/qualify:cameraagent-silo --local-build --smoke \
    --root "$TMPDIR/profile-silo-smoke" --output "$TMPDIR/profile-silo-report" --max-seconds 900
```

## Diagnostic access and tool disposition

Use the read-authorized metrics endpoint over private TLS, with a collector-owned read key in a read-only `0600` file. The collector configuration disables redirects. Scope cAdvisor to the installed instance and discard container IDs, image names and unbounded labels. Use private storage and configure the 15-day aggregate metric retention from #2161. This profile sets a seven-day ceiling for sampled traces. Treat logs, trace attributes, stacks, dumps and profiles as sensitive. Slice 1 records target identity, maximum capture duration/size, numeric allowlists, file permissions, digest, abort and cleanup. Raw incident artifacts expire within seven days unless the incident owner records a hold and expiry. [Slice 1 runbook](../runbooks/cameraagent-production-profiling.md) · [Capture helper](../../scripts/profile:cameraagent)

Keep `dotnet-monitor` ephemeral. An operator-approved diagnostic sidecar may use a shared same-UID diagnostic Unix socket, authenticated access and a private quota-limited artifact volume for a time-bounded incident. Deploying a standing diagnostic API would add credential, socket and retention responsibilities. Runtime images need neither an SDK nor diagnostic tools. Keep ptrace, perf and eBPF permissions with the approved diagnostic workload. A continuous profiler trial remains deferred until post-canary soak. Its sampled stacks can expose implementation details, and the existing runs provide no measured allocation-profiler allowance. Trial sampled CPU/wall first and verify architecture/libc support, symbols, privacy, retention and backend failure. Qualify allocation, contention and heap observers separately. Earlier P5 runs could not establish either a retained-memory leak or observer neutrality. [P5 negative findings](issue-1151-p5-rss-diagnostics.md)

## Software verification

The Acceptance suite's Telemetry area has five Docker-disabled Unit cases. Two profile rows check the registered producers, bounded labels and overflow, histogram boundaries and disabled exemplars. Two more profile rows check the shipped scraper guards, authenticated scrape and deterministic root and local/remote parent sampling. The outage case warms the host and both exporters, then starts a 12-second stall budget when the receiver begins withholding responses. The loopback OTLP HTTP client uses a test-only 15-second timeout, and production's `OtlpExporterOptions.TimeoutMilliseconds` remains capped at 5 seconds. Capture and durable publication complete with both HTTP requests still held. The receiver returns 503 to those requests and acknowledges fresh metrics and traces from the same providers. The test verifies the published preview bytes after recovery.

The original Slice 2 delta2 verification used Linux x64 and .NET 10.0.402. All 24 coverage-enabled telemetry runs passed with four concurrent shards and eight CPU burners pinned to the same eight CPUs. Stall-to-publication time ranged from 0.70 to 1.91 seconds with a median of 1.36 seconds. The slowest run left 2.09 seconds before the four-second cutoff used in those runs. No run timed out.

The deployment-location Unit tests cover shutdown while a scrub holds the ledger barrier, while a scrub is between barrier holds before reacquiring the store gate, and while a registered writer is still active. They verify that the retained root can reopen, including the writer's clean checkpoint. Removing the store-level drain in a scratch mutation made shutdown finish before the scrub resumed and failed the new test. With the drain restored, all 178 protected-store cases and ten repeats of the three disposal cases passed.

The telemetry stress, protected-store, disposal, Acceptance and connection-pool runs recorded 837 passing Unit results. Each of the 52 TRX reports matched results, definitions and entries one to one by test ID. The Release solution built with zero warnings or errors. Category discovery found 18,623 cases across 14 assemblies, including 17,469 Unit cases. The eight Telemetry Performance cases run separately.

The original workload campaign passed all 111 Performance invocations with zero skips. The trial ledger distinguishes 40 primary stock runs, 10 observer controls, 10 scrape-only comparisons, the retained Baseline outage witness, 40 in-memory comparisons, eight superseded stock runs and two pilots. Every TRX had a one-to-one mapping of result, definition and entry. Repeating a case across trials preserved its test ID. The case verdict covers capture, publication and data integrity. The separate admission calculation retains both W2 start-latency rejections.

Three scratch mutations on the original candidate tested whether its assertions detect the defects they guard. Raising the per-stream limit allowed 161 points and failed both producer profile rows. Changing the first duration boundary from 0.001 to 0.002 seconds failed both rows. Making the workload wait for the stalled export before its second capture hit the deadline and failed the outage case.

For the original campaign, the 34-project solution built in Release on macOS ARM64 and in Debug and Release on Linux ARM64 with zero warnings or errors. The repository solution is `HVO.SkyMonitor.v9.slnx`. Solution format verification and category discovery passed. Prometheus validated the scrape configuration, all five rules and the rule fixtures. The package audit, shell syntax, CI classification, coordination and PR-tool guards also passed.

For the original candidate (`e9d4942e`), the full Docker-disabled Unit selection passed 17,461 cases on Linux. Its one macOS-only case passed on native macOS, covering all 17,462 distinct test IDs. All 813 Integration cases passed. Of the 610 cases in the CameraAgent test assembly, 576 ran on Linux ARM64 and 34 needed a Linux x64 sandbox. The disjoint shards exactly matched the original selection by test ID and name. The qualified runs supplied the pinned catalog bundles, non-root runtime and delegated sandbox the tests require.

The canonical coverage gate for the original candidate (`e9d4942e`) passed at 91.9700% line (194,351/211,320) and 77.5195% branch (111,501/143,836). An initial coverage merge overflowed a hot-line hit counter in `CameraGeometry`. Recollecting the complete 576-case ARM64 shard with Coverlet's `SingleHit=true` recorded hit presence without counting repeat visits. The same report merger then measured that file at 73/74 lines and 29/32 branches, using all 17 coverage slots and the checked-in floors.

## Exit criteria and ownership

| #244 exit criterion | Evidence delivered by Slices 1 and 2 |
| --- | --- |
| Distinguish CPU, allocation/GC, workers/locks, backlog, dependencies, filesystem/network and container pressure | Signal matrix and the #2161 application/host dashboard. Negative attribution boundaries identify when short profiling is necessary. |
| Select the safe next tool when aggregates stop explaining the symptom | Slice 1 symptom matrix and dry-run/capture helper cover .NET counters, Linux/cgroups, short EventPipe or on-CPU captures, repeated stacks and incident-only dump escalation. [Slice 1 test suite](../../tests/scripts/test_cameraagent_profiling.py) |
| Bounded dashboard/alert dimensions and useful duration buckets | Registered-instrument, scrape, bucket, overflow and sampler tests plus the three #2161 alerts. The replay-age query uses the standalone producer. |
| Diagnostic access, privacy and retention | Authenticated scraper, no exemplars, bounded-source projections, private seven-day incident-artifact policy and verified limits/digests in the Slice 1 helper. |
| Declared resource budget and progress through collector failure | W1 Enabled satisfied all combined-profile limits. On W2 the measured Baseline satisfied the same limits relative to Disabled. Both W2 Enabled options exceeded start p95 and are rejected. The stalled/503 recovery contract, refused connections and both stock Silo process-loss witnesses cover local progress. |
| Record negative product findings and avoid unused profiling infrastructure | Ephemeral authenticated `dotnet-monitor` disposition, post-canary continuous-profiler decision and linked #1151 observer limitation. No runtime-image, sidecar, capability or profiler deployment is part of the candidate. |

### Parent scope remaining open

| Remaining requirement in #244 | Evidence needed |
| --- | --- |
| Physical qualification and installed-device canary | Repeat matched workloads and live Collector and Silo outage trials on qualified physical Linux/ARM64 hardware such as a Raspberry Pi 5 or the approved site device. Use an installed-device canary to set latency and capacity paging thresholds. The current matched runs used virtual cameras in a Linux ARM64 VM. |
| W3 and W4 applicability | Record whether W3M durable-queue recovery, W3P payload recovery and W4 contention at concurrency 1, 4 and 8 apply to the installed topology. Run the applicable cases. [Canonical workloads](../planning/performance-validation.md) |
| `Information`-level log export cost | Measure the production-level log export cost in matched trials. The measured fixture pins CameraAgent.Common logging to `Warning`. [Benchmark log setting](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/TelemetryWorkload.cs#L42) |
| Exporter drops under sustained overload | Observe and quantify runtime drops and recovery in a sustained overload trial. The current software tests verify configured queue limits and stalled-peer recovery. |

Slice 1 covers cancellation and cleanup of diagnostic captures. Capture cancellation semantics and storage power-loss recovery belong to their existing product contracts.
