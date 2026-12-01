# Standalone CameraAgent installed profiling canary

This protocol covers the installed evidence for issue #244 (RM-010). Its outcome
is a reviewed evidence packet for an exact CameraAgent build, hardware and
operating profile. Use an isolated canary installation on qualifying physical
Linux hardware. The software reference is `development/v1` at
`0621d67232443cc6d44d1a69a6e075f2128a948f`, including Slice 4.
[Issue and discussion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244) ·
[Roadmap](../roadmap.md#deferred)

## Scope and non-goals

- NO always-on method-level profiling
- NO full-fidelity traces
- NO SQL text export
- NO scheduled heap dumps
- NO diagnostic SDKs added to production application images

This canary qualifies profiling overhead, signal usefulness during physical
Collector and Silo faults, short diagnostic attachment and operational paging.
Issue #1974 owns installed Silo qualification across architectures, storage
profiles, capacity and restore scenarios. Closed issues #241, #243 and #1973
provide the optimization measurements, critical-section and SQLite baseline,
and storage readiness and capacity surfaces, respectively. Physical power-loss
durability belongs to #2126.
[#1974](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974) ·
[#1973](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1973) ·
[#241](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/241) ·
[#243](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/243) ·
[#2126](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126)

### Prior software evidence

The producer inventory, scrape and sampling contracts, and bounded Linux/runtime
helper were verified in software. The Warning-level stock-Silo campaign used
matched W1 ASI174 1936 × 1216 Mono16 and W2 ASI178 3096 × 2080 RGGB16 VirtualSky
trials at seed 2025. Each arm used five warm-ups and 30 acknowledged captures
with one standard lane and the same raw-to-preview recipe. W1 qualified Enabled
in that fixture. W2 stayed at Baseline after Enabled exceeded the exposure-start
p95 allowance with both OTLP and scrape-only collection. The software campaign
also covered a stock-Silo process failure and verified local spool and recovery.
[W1/W2 results and reproduction](../validation/cameraagent-telemetry-overhead-244.md#stock-silo-overhead) ·
[Telemetry workload](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/TelemetryWorkload.cs)

The dual-signal contract proved local durable publication and preview integrity
while the metric and trace HTTP requests were held, then observed both signals
recover on the same providers. Slice 4 also observed 2,048 trace queue-full
drops from 4,096 offers, followed by an acknowledged fresh span with zero
additional drops. It added a PID-scoped ext4 BCC example and measured the cost
of Information logging. W1 Information Baseline exceeded fixture start and
publication latency allowances versus Disabled. W1 Enabled at Information
also exceeded the peak RSS allowance versus Information Baseline. W2 Enabled
at Information exceeded the start-p95 allowance versus Information Baseline.
Installed W3M, W3P, applicable W4, physical faults and paging sign-off still
require site evidence. [Slice 4 results](../validation/cameraagent-profiling-closeout-244.md)

## Preflight

1. Record the exact application commit, platform image digest, Silo image
   digest and effective configuration fingerprint. Record hardware class,
   architecture, OS, kernel, libc, .NET runtime and GC mode. Use the installed
   Docker Compose project and record `serviceManager` as `docker-compose`,
   including when a host unit starts the project. Inspect the running
   `cameraagent` container for the configured non-root `user:`, read-only root
   filesystem, `cap_drop: [ALL]` with zero capability additions, and
   `restart: unless-stopped`. Verify the CameraAgent PID in the container's
   PID namespace and read its effective UID and capabilities from
   `/proc/<pid>/status`. Confirm the UID matches the configured non-root UID
   and the effective capability set is empty. Record the process PID, UID,
   read-only root and dropped capabilities in `targetHost.cameraAgentContainer`.
   Use `systemd` for a separately provisioned native service and verify its
   running PID and non-root UID. Verify the deployed image contents against
   its inventory and record the five non-goal guards.
   [Installer Compose model](../../src/HVO.SkyMonitor.Deployment.Cli/ComposeDeployment.cs)
2. Use the installed stock Silo layout with state and local ext4 Silo data
   roots, a verified writer fence and `MINIO_FS_OSYNC=on`. Record the Silo
   profile, device/media for state and Silo, whether those roots share a device,
   retention and configured admission reserves. Use disposable canary state
   with expiry held for selected evidence. Capture the minimum permitted disk
   free space for each filesystem. Size the raw spool, WAL, derivative, drain
   and diagnostic budgets before faulting either dependency.
   [Silo topology and settings](../runbooks/cameraagent-silo-runtime.md#supported-topology)
3. Measure the actual application and Silo cgroups and block devices. Record
   CPU quota, memory limit, current/peak RSS, post-GC LOH, and free blocks and
   inodes. Confirm readable process I/O and cgroup v2 `cpu.stat`,
   `memory.current`, `memory.max`, `memory.events`, `io.stat` and `io.pressure`.
   Use the same bounded observer and interval across arms. Enforce a quota on
   a private diagnostic volume outside the state and Silo I/O paths.
   [Linux triage](../runbooks/cameraagent-production-profiling.md#tier-2-additional-linux-triage)
4. Use a dedicated external Collector on a separate host or independently
   stoppable container. Configure `OTEL_EXPORTER_OTLP_ENDPOINT` as its trusted
   HTTPS base URI and `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`. Verify
   `/v1/metrics`, `/v1/traces` and `/v1/logs` on that receiver, including fresh
   trace and metric receipts before faulting it. Keep the protected HTTPS
   `/metrics` scrape on a separate path from the OTLP fault. Use an owner-issued
   Read key and verify 200 with the key and 401 or 403 without it. Record the
   independent Collector, Prometheus and observer versions and settings.
   For Compose, enable the commented `cameraagent-host` cAdvisor job in the
   private canary Prometheus configuration. Point it at the private cAdvisor
   endpoint and match the actual installed CameraAgent container in the `name`
   relabel rule. Confirm a fresh `container_oom_events_total` series for that
   container under `job="cameraagent-host"` and record the enrollment.
   [Host registration](../../src/HVO.SkyMonitor.CameraAgent/Program.cs) ·
   [OTLP and health registration](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorObservabilityExtensions.cs) ·
   [Scrape policy](../../deploy/observability/cameraagent/prometheus.yml)
5. Freeze the input manifest, capture schedule, starts/ends in UTC, workload
   topology, application configuration, arm order, warm-ups, rate, starting
   backlog, drain checkpoints, fault deadlines, required signals and abort
   thresholds before starting. Use monotonic time for durations. Abort a
   stimulus or detach the tool as soon as capture misses its deadline,
   publication stalls beyond the declared budget, a reserve is crossed, or
   cgroup OOM, filesystem errors or identity drift appear. Restore the affected
   dependency, preserve the partial packet and record the abort as evidence.

### Signals to verify in a live scrape and at the Collector

Look up the emitted Prometheus series on the target, including units and label
values. The table gives instrument names unless it identifies a Prometheus
selector. `/alive` is process liveness. Use `/health`, actual capture receipts
and versioned local reads for readiness and recovery.
[Endpoint authorization](../../src/HVO.SkyMonitor.CameraAgent/Authorization/CameraAgentMetricsEndpoint.cs) ·
[Producer inventory](../validation/cameraagent-telemetry-overhead-244.md#instrument-census)

| Source | Observe |
| --- | --- |
| `HVO.SkyMonitor.CameraAgent.CaptureControl` meter and activity source | `camera_agent.capture_control.cycle.duration`, `camera_agent.capture_control.start_jitter` and cadence. Keep controller jitter separate from measured request-to-exposure-start latency. |
| `HVO.SkyMonitor.CameraAgent.RawIngress` meter and activity source | `camera_agent.ingress.commit.duration`, `camera_agent.ingress.accepting`, `camera_agent.ingress.pending`, `camera_agent.ingress.pending.bytes`, `camera_agent.ingress.oldest.age`, `camera_agent.ingress.sqlite.transactions`, `camera_agent.ingress.sqlite.checkpoints` and `camera_agent.ingress.sqlite.lock_wait.duration`. |
| `HVO.SkyMonitor.CameraAgent.CaptureLanes` meter and activity source | `camera_agent.lanes.pending`, `camera_agent.lanes.pending.bytes`, `camera_agent.lanes.oldest.age`, `camera_agent.lanes.completed`, `camera_agent.lanes.retries`, `camera_agent.lanes.sqlite.lock_wait.duration` and `camera_agent.lanes.processing.duration`; keep required lanes distinct. |
| `HVO.SkyMonitor.CameraAgent.ProcessingGraph` meter and activity source | `camera_agent.processing.graph.duration`, `camera_agent.processing.dependency_wait.duration`, `camera_agent.processing.pending`, `camera_agent.processing.oldest.age` and `camera_agent.storage.lifecycle.wait.duration`. `camera_agent.silo.headroom` is a sampled histogram on this meter. Use a current filesystem free-byte reading or the storage operations surface for reserve thresholds. |
| `HVO.SkyMonitor.CameraAgent.Workload` meter, Enabled only | `camera_agent.workload.duration` with `operation` values `sqlite_write`, `sqlite_checkpoint`, `ingress_file_publication`, `silo_readiness` and `silo_publish`. Read `busy`, `locked` and `incomplete` separately. A passive checkpoint can leave WAL frames outstanding while the ingress checkpoint counter records success. Successful provider-internal retries contribute elapsed time. |
| `System.Runtime` meter | `dotnet.process.cpu.time`, `dotnet.process.memory.working_set` and `dotnet.gc.last_collection.heap.size` with `gc.heap.generation=loh`. Correlate with cgroup and process I/O to distinguish managed heap from native memory or file cache. |

Keep the 30-second scrape and five-second timeout. Expect about 4,000
steady-state samples, allow the 12,949 full-feature incident budget and
respect the 16,000-sample and 4 MB scrape guards. Both collecting modes cap
each metric reader at 512 streams and 64 labeled points per stream plus
unlabelled/overflow points, with exemplars off. Use the shipped duration
buckets and the existing bounded dimensions. Investigate unexpected
`otel_metric_overflow`. Keep identifiers, paths, SQL, queries and payloads
out of metric labels. Baseline and Enabled use 1% parent-based root sampling
with remote parents dropped. Use the ordinary production environment
without the StandaloneW6 qualification override. [Collection policy](../runbooks/cameraagent-production-profiling.md#collection-policy) ·
[Metric views](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorMetricViews.cs) ·
[Sample budget](../validation/cameraagent-telemetry-overhead-244.md#prometheus-sample-budget)

## Matched installed workloads

Set `Telemetry__ProductionProfiling` before startup. Compare three clean,
counterbalanced arms on the same initial snapshot and build. Set
`Logging:LogLevel:HVO.SkyMonitor.CameraAgent.Common` to `Warning` in the
instance configuration for all three. This is the canary's production
operating default. The shipped application's general log minimum is
`Information`. Keep other log settings unchanged.
[Log configuration and modes](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorObservabilityExtensions.cs) ·
[Qualification arms](../validation/cameraagent-profiling-qualification.md#matched-arms)

| Arm | Configuration and measurement |
| --- | --- |
| Off control | `Disabled` + `Warning`. Keep the same scrape request schedule and independent measurement observer. Expect collection and OTLP to be off while console and health remain available. |
| Baseline | `Baseline` + `Warning`. Collect the default low-overhead signals with the protected scrape and configured OTLP export. |
| Profiling-enabled | `Enabled` + `Warning`. Measure the added workload and Blazor circuit instruments before attaching a tool. On a separate matched active interval, carry out the short external .NET or Linux diagnostic drill below to measure attachment cost and teardown. |
| Information comparison | In the W3P comparison, add a separate `Baseline` + `Information` arm and compare it with the matched Warning Baseline. Record local log cost and Collector log receipts. Restore Warning after the window. Any Information exception requires owner approval, a written reason, a time bound and accepted installed measurements. |

Use five independent trials per arm after warm-up. Keep observer cost,
retention, capture settings, arrival rate and concurrent activity matched.
Retain every attempt and an observer-on/off control. Report median and range
across trials, with each p95 based on at least 30 measured operations in its
population. Measure CPU per acknowledged capture, allocation rate, peak RSS
and LOH, request-to-exposure-start, capture, processing and local publication
latency, throughput, durable count/bytes/age and drain time. Separate the
Collector's CPU and RSS. Use the capture timing and publication boundaries
from `TelemetryWorkload.CaptureAndPublishAsync` for comparability. Account
for filesystem and SQLite I/O, GC and quota pressure in the raw evidence.
[Canonical evidence record](../planning/performance-validation.md#3-evidence-record)

| Workload | Installed run and parameters |
| --- | --- |
| **W3M** | Seed **10,000 metadata-only durable records** through a reproducible canary fixture with no payload duplication. Measure scan, index, claim, recovery and pagination of the applicable records. Run at the declared installed night cadence for at least four measured hours per arm/trial, with active capture alongside the metadata work. Freeze the input hash, record kinds/distribution, query/claim mix, cadence, initial and terminal backlog, warm-up and measured counts, exposure, graph and drain deadline. |
| **W3P** | Run **100 W2 payload-bearing captures** at 3096 × 2080 RGGB16, **1,287,936,000 raw bytes** before derivatives, against the W3M metadata set. Use the installed graph and Silo with a fixed W2 fixture or supported W2 input. Burst processing/derivatives at the predeclared peak rate, then drain. Record seed/fixture digest, arrivals, in-flight limits, enabled derivative steps, bytes written, verification points and drain deadline. |
| **W4** | When concurrent operator/UI requests, independent SQLite readers or Silo retrieval/restore can contend with capture, test concurrency **1, 4 and 8**, each with **20 warm-ups and 200 measured operations** and the same W1 or W2 payload and service topology. Record workload mix, request rate, operation deadlines and capture/publication timing during contention. Include the applicable contention during the separate outage/recovery drills. Record an explicit topology reason if W4 is inapplicable. An applicable level that could not run is missing evidence. |

Use the supported canary capture and read paths against the installed services.
Record the exact fixture producer or harness, commands, input hashes and how
it loads the metadata set before each arm. The canonical W3 metadata scale
describes the seed and adds no duplicate payloads. The active captures are a
separately counted night-cadence stream. W4 specifies contention. Its fault
overlay uses the independent procedure below.
[Canonical workload definitions](../planning/performance-validation.md#2-canonical-workloads) ·
[Installed applicability in Slice 4](../validation/cameraagent-profiling-closeout-244.md#installed-workload-applicability-and-ownership)

## Physical fault and recovery windows

For each window, log the planned capture sequence, exposure starts, durable
raw receipts and final raw and required preview versions. Read the exact
stored objects through authorized local access. Compute SHA-256 from the
reopened bytes and compare with the recorded producer/manifest digest and
lineage. Use the same inputs and expected digests for deterministic arms.
Real sensor captures use their own committed digests. Reconcile every scheduled
capture and output, with zero missed admissions, lost acknowledgements,
unexpected duplicates, digest mismatches or terminal pending/leased/quarantine
work attributable to the run. Keep integrity and observer I/O visible in the
measurements. [Fixture publication verification](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/TelemetryWorkload.cs)

### External Collector outage

1. With capture and the independent scrape active, confirm both push signals
   and schedule at least three captures in each fault window. Run two
   reversible faults against the real external endpoint. First stop its
   dedicated listener or block its route for the canary. Then use a dedicated
   Collector path which accepts connections but withholds acknowledgements.
   Hold each fault for 120–300 seconds. Record readiness, last good receipt,
   fault start, failed attempts and reachability restoration. Verify at least
   three durable capture acknowledgements and one complete preview during
   each outage. Keep the same CameraAgent process and providers throughout.
   Use the Collector service or container's ordinary stop/start controls for
   the first fault, and a dedicated test listener or proxy in its failure
   domain for the second. Verify the withheld requests independently and
   restore the endpoint at the deadline or immediately on abort.
2. The trace batch queue has a maximum of 2,048 spans and sends at most 512
   per batch. Metric and trace deadlines are at most 5,000 ms. The metric
   reader exports periodic snapshots at 15–30 seconds and has no accumulating
   per-point backlog for missed intervals. Count missed/failed metric
   intervals from export timing and the independent receiver timeline.
   Record accepted/refused points, spans and logs and the Collector's own
   queue capacity, occupancy and failed sends from its pinned build. The
   pinned Serilog sink uses a separate 100,000-record queue and 1,000-record
   batches. Record its delivery and process pressure separately.
   [Application exporter](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorObservabilityExtensions.cs) ·
   [Periodic reader](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.20.1/src/OpenTelemetry/Internal/PeriodicExportingMetricReaderThreadWorker.cs) ·
   [Serilog batching limits](https://github.com/serilog/serilog-sinks-opentelemetry/blob/v4.3.0/src/Serilog.Sinks.OpenTelemetry/Sinks/OpenTelemetry/BatchedOpenTelemetrySinkOptions.cs)
3. In short matched windows during the outage and after recovery, observe
   local `otel.sdk.experimental` / `otel.sdk.processor.span.processed`
   with `error.type=queue_full`. The regular scrape and Collector receipts
   do not measure local SDK queue-full drops. Record the observed delta,
   window durations and sampled activity so an absent instrument or idle
   sampler cannot be mistaken for zero drops. Use a 5–60 second window
   for each observation and report gaps. Low-load runs can complete without
   saturating the queue. Use the bounded counters command below and the
   configured limits to interpret the observation.
   [Trace overload witness](../validation/cameraagent-profiling-closeout-244.md#trace-queue-overload-and-recovery)
4. Restore reachability. Require two successful fresh metric exports within
   65 seconds and a fresh sampled span within 300 seconds, without a process
   restart or forced flush. Plan enough ordinary sampled activity in the
   recovery window. Within 300 seconds verify pre-fault levels of export
   activity and downstream queue occupancy, with zero additional local
   queue-full drops in the post-recovery observation. Use those drain
   witnesses and the configured application queue cap. Reconcile any
   telemetry loss from failed sends or missing intervals independently of
   capture integrity. Compare RSS/LOH with the matched reachable arm,
   require zero OOM events and apply the outage memory gates below.

### Installed Silo outage and I/O observation

1. With the Collector healthy and the application in Enabled mode, record
   normal Silo readiness, capture progress, spool depth/bytes/age, SQLite
   waits/checkpoints and the device/cgroup I/O counters. Gracefully stop only
   the disposable instance's Silo service for 30–120 seconds. Confirm the
   degraded storage symptom and at least one durable local raw-spool
   acknowledgement within the declared admission reserves. Restore Silo,
   verify readiness, drain the run's backlog and re-read exact raw and
   preview versions. Leave expiry held until verification is complete.
2. In a separate 30–60 second window, observe a bounded supported restore or
   payload burst on the same local Silo device. Where needed, use an
   operator-controlled I/O workload restricted to separate disposable files
   on that device, with explicit byte, rate and time limits. Correlate
   `iostat`, process I/O and cgroup I/O PSI deltas with Silo publish/readiness
   durations, ingress and required-lane backlog, and SQLite write outcomes and
   lock waits. Record `busy` and `locked` for observed writes. Collect
   `sqlite_checkpoint` durations and their `busy`, `locked` and `incomplete`
   outcomes during raw ingress initialization, when the reconciler runs its
   checkpoints. If needed, schedule a separate graceful canary startup under
   bounded device pressure after fault recovery and drain are proved. Keep startup
   timing separate from steady state. Record max latency when fewer than 30
   checkpoints were seen. Use the timeline to distinguish storage waits from
   SQL lock pressure.
   [Raw ingress reconciliation](../../src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/RawIngressReconciler.cs) ·
   [SQLite checkpoint implementation](../../src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/SqliteRawCaptureJournal.cs) ·
   [Silo signals](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloOperationsTelemetry.cs)
3. Confirm the degraded and restored operator symptoms in local health and
   storage views. Require end-to-end drain within the predeclared budget
   and at most 600 seconds after Silo returns, with no payload or lineage
   errors and no physical headroom breach. Use reversible service
   controls and bounded load only. NO unapproved host power-cuts.
   [Storage operations](../runbooks/cameraagent-silo-runtime.md) ·
   [Power-loss qualification](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126)

## Bounded operator escalation

1. Start with the private scrape and host counters. Identify the affected
   stage and time range using cadence, CPU and quota, RSS/GC, queue age,
   SQLite/Silo timing and cgroup I/O. Choose one question that the
   aggregate measurements leave unresolved. Record the target PID, UID,
   start time and cgroup privately and verify identity again before attaching.
2. Use the existing helper in `linux` mode for timed Linux deltas and
   `counters` mode for `dotnet-counters` in a 30-second window. Run the
   runtime tool as the service UID with the existing Unix diagnostic socket
   in the matching PID and mount namespaces. The helper allows 5–60 seconds
   of collection and has a 1 MiB default and maximum published bundle.
   Use a separate approved counters window for trace queue observations.

   ```bash
   ./scripts/profile:cameraagent --mode counters --pid "$pid" --duration 30 --output-dir "$diagnostic_root"
   timeout --signal=INT --kill-after=2s 30s dotnet-counters monitor \
     --process-id "$pid" --refresh-interval 2 \
     --counters 'otel.sdk.experimental[otel.sdk.processor.span.processed]'
   ```

3. If attribution is still needed, choose one bounded foreground tool.
   Use `dotnet-trace` for managed thread time or GC/contention, or `perf`
   for on-CPU stacks with existing approved host access. For scoped ext4
   latency, first verify installed BCC support and PID scoping, then use
   `timeout --signal=INT --kill-after=2s 45s ext4dist -p "$pid" 10 4`. Use
   a private 64 MiB quota for raw attribution output. Keep tool binaries,
   temporary grants and capabilities in the external diagnostic context.
   Compare with a matched no-tool interval and abort on the preflight limits.
   [Trace, perf and scoped BCC commands](../runbooks/cameraagent-production-profiling.md#tier-3-short-attribution)
4. Stop the tool within its bounded window, verify output length and SHA-256,
   and review the redaction of any retained summary. Remove temporary
   diagnostic processes, socket mounts, grants and credentials. Restore
   Warning Baseline after the drill. Verify readiness, actual capture and
   publication, and the return to the accepted baseline within five minutes
   of restoration. Keep raw diagnostics private on the quota-controlled
   volume. Remove within seven days unless an incident hold records a new
   expiry. [Runbook artifact handling](../runbooks/cameraagent-production-profiling.md#escalation-and-private-diagnostic-capture)

## Paging and alert verification

Start with the shipped `CameraAgentMetricsUnavailable` and
`CameraAgentIngressNotAccepting` (two minutes), and `CameraAgentContainerOom`.
The container OOM rule detects any increase in five minutes and depends on the
`cameraagent-host` cAdvisor job enrolled in preflight. Verify the OOM source and
routing for the deployment and keep the applicable availability and invariant
alerts active. Operate the following proposed rules in shadow first. Resolve
each formula to the site's accepted Warning Baseline and retain both the resolved
numbers and the live input mapping.
[Shipped rules](../../deploy/observability/cameraagent/cameraagent.rules.yml) ·
[cAdvisor scrape configuration](../../deploy/observability/cameraagent/prometheus.yml)

Use a five-minute rolling evaluation window unless the row says otherwise.
Use capture control cycle and processing graph duration for the respective
stage p95. Require at least 30 observations and extend the window when cadence
is slow. Use the measured histogram's supported resolution. Evaluate each
30-second scrape. Warning and page require five and two consecutive minutes
at or above threshold, respectively, except where duration is already the input.
Headroom rules use values at or below their thresholds. Let `C` be the
capture cadence in seconds, `L` the approved p95 for the same stage and load,
and `R` the configured reserve plus the bytes needed for the declared fault
and recovery. Use admitted capacity per required queue and filesystem.

| Rule (`pagingThresholds.rules` key) | Warning | Page | Clear threshold and action |
| --- | --- | --- | --- |
| Durable count / bytes (`durableDepth`, `durableBytes`) | 50% of safe capacity | 80% | Below 40%. Check admit/complete rates, required lane pressure and drain. |
| Durable oldest age (`durableOldestAge`, seconds) | 3 × C | 6 × C | Below 2 × C. Check the oldest required work and progress before escalating. |
| Capture / processing p95 (`captureLatencyP95`, `processingLatencyP95`, seconds) | 1.25 × L | 1.50 × L | Below 1.10 × L. Inspect cadence, graph waits, quota and I/O. |
| OTLP drops (`otlpDropRate`, spans/minute) | 1 | 10 | Zero. Use observed local queue-full deltas when available. Track backend failures separately on the independent Collector. |
| Collector unreachable (`collectorUnreachable`, seconds) | 60 seconds unavailable | 300 seconds unavailable | The reachable probe and push receipts recover. Use the independent receiver probe and last successful expected export. |
| SQLite busy/locked rate (`sqliteBusyRate`, outcomes/minute) | 1 | 3 | Zero. Inspect SQLite lock waits, checkpoint outcomes and the device before attributing SQL contention. |
| SQLite checkpoint p95 (`sqliteCheckpointP95`, seconds) | 1.25 × L | 1.50 × L | Below 1.10 × L. Evaluate across raw ingress startup/reconciler checkpoints. With fewer than 30, record the count and maximum, mark the p95 unavailable, and use `sqliteBusyRate` for steady-state contention. |
| RSS / LOH slope (`rssGrowth`, `lohGrowth`, bytes/hour) | 16 MiB/h | 32 MiB/h | At most 4 MiB/h. Use rolling 30-minute slopes, with comparable post-GC LOH samples. Check cgroup memory and confirm the trend. |
| CPU throttling (`cpuThrottledRatio`, throttled periods / periods) | 0.10 | 0.25 | Below 0.05. Use `cpu.stat` deltas over the window and compare with cadence. |
| Cgroup memory headroom (`memoryHeadroomRatio`) | 0.20 free | 0.10 free | Above 0.25 free. Compute remaining bytes divided by the effective memory limit. |
| Disk/Silo free space (`siloDiskHeadroom`, bytes) | 2 × R | 1.25 × R | Above 2.5 × R. Check state and Silo separately, and page immediately at the hard reserve. |

Require five healthy minutes beyond the clear threshold before resolving.
Group by instance, rule and bounded lane or stage. Suppress the matching
warning while a page is active. Set a 15-minute repeat cooldown per group,
with immediate warning-to-page escalation and immediate hard-reserve/OOM
alerts. Missing, stale or insufficient samples make a threshold evaluation
unavailable. Keep the independent reachability and readiness alerts active.
The SDK queue-full series is a scoped observation. The detailed SQLite
outcomes require Enabled. Sign off on the data source and routing for each
rule. The manifest records one resolved set for the selected operating
profile. Retain every queue, stage and filesystem variant in the paging
verification artifact. For scoped inputs, verify the threshold on retained
or live drill samples and use an independent availability page outside those
windows.
Exercise quiet baseline, warning, paging, sustained clear, missing data and
the cooldown with shadow rules. Use `promtool test rules` for Prometheus
alert state and exercise cooldown and grouping with the actual notification
router. Record the owner's decision before activating site paging.

## Acceptance and evidence

| Gate | Pass criteria |
| --- | --- |
| Matched overhead | For each W3M, W3P and applicable W4 level, compare median trial results. To admit Enabled versus Baseline, allow at most 5% increases in CPU/capture, allocation rate, exposure-start p95 and local publication p95. Require throughput of at least 95% of Baseline. Allow peak RSS and LOH each to rise by at most the greater of 5% of the Baseline peak or 4 MiB. Report Baseline-versus-Disabled deltas alongside the admission decision. Report the Information comparison and verify restoration to Warning. Require zero sustained backlog growth, zero loss of acknowledged output, drain within the predeclared deadline and operation within resource limits. Collector incremental use is at most 0.05 CPU core and 128 MiB RSS per agent. Respect the scrape, stream and label budgets above. |
| Collector faults | Both 120–300 second faults meet the capture and digest gates. At least one metric interval is missed per fault, and local trace drops and receiver gaps are accounted for within the observation coverage and configured bounds. Apply the matched RSS/LOH peak allowance with zero OOM increments. The median RSS of the last fault minute rises by no more than 4 MiB over the previous minute. Metric recovery, fresh trace, drain and post-recovery drop checks meet the stated deadlines. |
| Silo fault and stall | Observe the degraded and restored state, local spool progress, measured I/O stalls and SQLite write/checkpoint signals on the real device. Drain within the deadline, with zero capture loss, digest mismatch or attributable terminal backlog and reserves intact. |
| Escalation | One external tool at a time, 5–60 seconds of collection, at most 1 MiB for the counters helper or 64 MiB for raw attribution. Compare against the matched no-tool control with the same overhead screen. With fewer than 30 outputs during the attach, use repeated matched windows for the p95 population and report the worst observed attach-window latency against the declared per-operation deadline. Require no deadline misses, digest mismatch or sustained queue growth. Verify complete tool/access teardown and an accepted Warning Baseline observation within 300 seconds of restoration. |
| Paging | Record resolved values, timing and routing. Verify warning, page, missing-data behavior, clear and cooldown for each site rule and record owner sign-off. Retain sample windows and the verification results. |

Record `enabledVsBaselineBudgetPassed`, `admission.decision` and
`admission.rationale` for each applicable workload and W4 level. Record the
overall decision and rationale in `workloads.admission`.

- `admitted-enabled` admits Enabled only when it meets the Enabled-versus-Baseline
  budget and the applicable site gates. Overall Enabled admission requires
  Enabled admission for every applicable workload and level.
- `narrowed-to-baseline` retains Warning Baseline for the measured workload or
  overall operating profile when that configuration meets the applicable site
  gates. Record the reason and which Enabled signals to leave off. For example,
  a W3P exposure-start p95 over the Enabled allowance can yield this decision
  and a passing canary if the retained Baseline and all other gates pass.
- `rejected` means the workload or overall operating profile cannot be admitted.
  Record the unmet gates and the evidence. Rejection of any applicable workload
  or level blocks an overall pass.

The profiling qualification plan sets the Enabled-versus-Baseline budgets and
calls for reporting Baseline-versus-Disabled deltas. The installed fault windows,
drain and memory plateau screens, and paging rubric above are predeclared
canary criteria. Record any stricter site limits before trials.
[Source budgets](../validation/cameraagent-profiling-qualification.md#admission-thresholds)

Save a manifest conforming to the [Draft 2020-12 schema](installed-profiling-canary-evidence.schema.json)
and keep its packet in the restricted evidence store. Index one
file or archive per artifact role. The
[example](examples/installed-profiling-canary-evidence.example.json) is a
synthetic fixture. Use pack-relative file paths, a UTC timestamp ending in
`Z`, bare SHA-256 values and an immutable 40-hex build commit. Use `null` for
unobserved nullable summaries. Use zero only for an observed zero. Report arm
values as medians across trials of the stated measurements, including the
median of trial peaks for RSS, LOH and queue peaks. Retain per-trial values
and worst cases in the packet.

| Artifact role | Required contents for a pass |
| --- | --- |
| `build-and-preflight` | Immutable build, profile, installed limits, tool/source versions, signal enrollment, image inventory and guards. |
| `workload-manifest` | Exact inputs/driver, rates, warm-up, trial order, time bounds, baseline and fault budgets and W4 rationale. |
| `workload-measurements` | Per-arm samples, controls, Baseline-versus-Disabled deltas, Enabled-versus-Baseline budget calculations, admission rationales, scrape cardinality and Collector resource/transport counts. |
| `capture-integrity` | Expected versus observed sequence, read-back raw/preview hashes, version lineage and durable-state reconciliation. |
| `collector-outage` | Both fault timelines, independent receive/export evidence, local drop windows, RSS checks and fresh recovery receipts. |
| `silo-pressure` | Outage, device I/O and checkpoint evidence, operator states and drain. |
| `escalation` | Tool scope/timings, redacted derived evidence, artifact hashes, observer cost, teardown and baseline return. |
| `paging-verification` | Resolved rule inputs and threshold/clear/cooldown checks, missing-data routing and owner sign-off. |

Validate with Python 3.11 or newer for `-P` and the `jsonschema` package.
The validator registers its own UTC timestamp checker for whole seconds or
one to nine fractional digits. Set `schema_file`, `manifest_file` and
`packet_dir` to the schema, manifest and packet root respectively. The
synthetic fixture exercises schema validation with illustrative digests.

```bash
python3 -P - "$schema_file" "$manifest_file" "$packet_dir" <<'PY'
import hashlib
import json
import math
import re
import sys
from datetime import datetime
from pathlib import Path
from jsonschema import Draft202012Validator, FormatChecker


def reject_constant(value):
    raise ValueError(f"Invalid JSON constant: {value}")


def finite_float(value):
    number = float(value)
    if not math.isfinite(number):
        raise ValueError(f"Non-finite JSON number: {value}")
    return number


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key: {key!r}")
        result[key] = value
    return result


def load_json(name):
    return json.loads(
        Path(name).read_text(encoding="utf-8"),
        parse_constant=reject_constant,
        parse_float=finite_float,
        object_pairs_hook=unique_object,
    )


format_checker = FormatChecker()


@format_checker.checks("date-time", raises=ValueError)
def valid_utc_timestamp(value):
    if not isinstance(value, str):
        return False
    if not re.fullmatch(
        r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,9})?Z",
        value,
    ):
        return False
    datetime.fromisoformat(value[:19])  # Validate the calendar and clock through whole seconds.
    return True


if format_checker.conforms("2026-02-30T00:00:00Z", "date-time"):
    raise SystemExit("The date-time checker accepted an impossible UTC timestamp")

schema, manifest = (load_json(name) for name in sys.argv[1:3])
Draft202012Validator.check_schema(schema)
Draft202012Validator(schema, format_checker=format_checker).validate(manifest)
if manifest["executionMode"] == "installed-canary":
    root = Path(sys.argv[3]).resolve(strict=True)
    seen = set()
    for item in manifest["artifacts"]:
        path = (root / item["path"]).resolve(strict=True)
        if not path.is_relative_to(root) or not path.is_file() or path in seen:
            raise SystemExit(f"Invalid or duplicate artifact path: {item['path']}")
        seen.add(path)
        digest = hashlib.sha256()
        with path.open("rb") as source:
            for block in iter(lambda: source.read(1024 * 1024), b""):
                digest.update(block)
        if digest.hexdigest() != item["sha256"].lower():
            raise SystemExit(f"SHA-256 mismatch: {item['path']}")
PY
```

Review source timing, aggregate arithmetic, read-back SHA-256 comparisons
and threshold ordering against the retained samples. Schema validation checks
shape and declared invariants. Applied build, hardware events and review
require the packet witnesses. Strip credentials, addresses, sensitive paths,
payloads and identifiers from shared summaries.

Record `fail` for a measured gate failure, including any capture loss or digest
mismatch even when other evidence is missing. Use `incomplete` when required
evidence is missing and there is no measured gate failure. A `pass` requires
all applicable installed gates and the verified evidence packet. Issue #244
stays **OPEN** until the owner accepts a reviewed, passing installed canary
packet or explicitly defers the installed evidence on the issue.
[Installed evidence disposition](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244#issuecomment-7314899472)
