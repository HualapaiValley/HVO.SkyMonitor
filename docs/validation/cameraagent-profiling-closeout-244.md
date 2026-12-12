# Standalone CameraAgent profiling closure audit

This audit covers the original #244 body and all 11 comments as of
2026-12-01 13:51 UTC, including the owner's matched-workload manifest and the latest
list of remaining requirements. The audited `development/v1` revision is
`5c3a843d2836400fa5a95c13fa22e3e0419ea3d0`. The four merge commits below are
ancestors of that revision. [Original issue](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244) ·
[Workload manifest](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244#issuecomment-7285948532) ·
[Remaining scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244#issuecomment-7296585250)

| Delivery | Merged PR head | Merge on `development/v1` | Delivered scope |
| --- | --- | --- | --- |
| [#2161](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2161) | `2a3e1d5fe9f3a37f457db331aac53515cb8994af` | `f28d8a65a343519d840f6a661b59406fd2baac99` | Profiling modes, workload signals, scraper, alerts and dashboard, runbook and qualification budgets. |
| [#2249](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2249) | `c4d0e47cdf759dca9736e1f0fad47d3bc815d903` | `c4e1fbc347a3803b1f789c1486482e68ada06381` | Bounded incident helper, escalation matrix, artifact handling and cleanup. |
| [#2256](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2256) | `b7d517de5395724a0e2ffdf1842be8193c174cf5` | `61856a70fbe5575368139e23435cef5538aaeb73` | Export limits, producer census, matched stock-Silo measurements, collector and Silo fault evidence, retained-store shutdown drain. |
| [#2258](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2258) | `8bcbb233d2302a6c49a4f08a4bed60a5840cab00` | `fe10f84472d3d3ec3e5ebe862048cc15dc385275` | Test-only timing headroom for simultaneous metric and trace outages under CI contention. |

The audited base was incomplete. The benchmark fixed the common CameraAgent
category at `Warning`, so its overhead evidence did not cover ordinary
`Information` verbosity. Options and stalled requests established the trace
queue limit and nonblocking behavior, but supplied no observation of actual
queue overflow. The Tier 3 runbook also lacked a scoped filesystem-level BCC
example. The installed-device qualification boundary is recorded separately
below. [Slice 2 scope](cameraagent-telemetry-overhead-244.md#parent-scope-remaining-open)

The standalone scope uses the historical #241 performance and #243
critical-section work as inputs. #1973 owns storage readiness, capacity and
retention surfaces. #244 supplies a reusable diagnostic method. The issue
excludes the baseline deployment and final evidence gates. [Project plan](../project-plan.md) ·
[RM-010](../roadmap.md) ·
[#1973](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1973)

## Requirement, behavior and evidence

| #244 requirement | Implemented behavior | Evidence and disposition |
| --- | --- | --- |
| Repository-managed collection, dashboards and alerts | Standalone scrape, 13 operational panels, two recording rules and three availability or invariant alerts. Dashboard correlates throughput and durable age with resource pressure, HTTP, dependency durations and storage. | The private HTTPS scraper has a Read key, no redirects, a sample and body cap and a deadline. Alerts cover two minutes of failed scraping, two minutes of nonaccepting ingress and OOM increments over five minutes. Device-specific latency and capacity pages follow the installed canary. [Scrape](../../deploy/observability/cameraagent/prometheus.yml) · [Dashboard](../../deploy/observability/cameraagent/dashboard.json) · [Rules](../../deploy/observability/cameraagent/cameraagent.rules.yml) · [Rule fixtures](../../deploy/observability/cameraagent/cameraagent.rules.test.yml) |
| CPU, managed/native memory, GC, ThreadPool and contention | `System.Runtime` supplies CPU time, working set, allocation, generation sizes including LOH/POH, GC frequency/pause, queue/workers, monitor contention and exceptions. Compare working set with the managed and cgroup counters before escalating to native or retained-heap attribution. | Slice 2 observed 19 runtime instruments and bounded CPU mode and GC generation. The live scrape and exporter tests cover runtime and duration views. [Signal census](cameraagent-telemetry-overhead-244.md#instrument-census) |
| Container and host CPU quota/throttling, memory/OOM, PSI, process I/O, device and network pressure | The optional scoped cAdvisor target exports CPU quota and throttle counters, memory use/limit/OOM, filesystem and network counters, and PSI on supported hosts. The helper supplies process I/O, quota/throttling, memory events and cgroup PSI deltas. Use device and TCP observations for attribution. | The shipped host selectors and bounded helper are delivered. Missing controllers/counters produce omitted observations and require enrollment checks. Device availability and correlation belong to the canary. [Scrape](../../deploy/observability/cameraagent/prometheus.yml) · [Runbook](../runbooks/cameraagent-production-profiling.md#configure-and-read-the-signals) |
| Stage latency, throughput and durable backlog | Capture and processing timings, ingress/lane/replay count, bytes and oldest age where exposed, retry/quarantine and accepted/completion rates distinguish overload and drain. Graph pressure is aggregate. | The producer census and corrected replay-age panel bind to standalone producers. Matched trials assert durable acknowledgement, output identity and zero terminal backlog. [Signals and actions](cameraagent-telemetry-overhead-244.md#signals-attribution-and-actions) |
| Selected semaphore, channel and asynchronous waits | Ingress/lane SQLite lock waits, graph dependency waits, storage lifecycle waits and capture jitter expose selected contention boundaries. Repeated stacks and contention/off-CPU profiles attribute other waits. | Tests cover lock/checkpoint behavior and lane/processing/storage telemetry. Instrumenting every lock or channel would exceed the stated scope. [Signal matrix](../runbooks/cameraagent-production-profiling.md#configure-and-read-the-signals) |
| Bounded HTTP, SQLite, filesystem and configured Silo timings/errors | HTTP duration retains numeric response status. Enabled records SQLite write/checkpoint, file publication, and Silo readiness/publication durations and finite outcomes. SQLite distinguishes busy, locked, failed and incomplete passive checkpoints. | Profiling and exporter tests hit bounded SQLite outcomes and HTTP label filtering. The stock-Silo process fault retained durable spool admission, then verified object versions and checksums after recovery on both profiles. [Stock Silo fault](cameraagent-telemetry-overhead-244.md#stock-silo-process-failure-and-recovery) |
| Conditional UI and layered-product telemetry from #436 | Enabled adds active and connected Blazor circuits, circuit duration and Current Sky refresh latency. Circuit faults use operational errors. Scene serialization time/bytes, SVG elapsed time and current-thread allocations, cache hit/miss/eviction, compositor/encoder durations and pending materializations use finite operation labels. | Producer census and [workload instrumentation](../../src/HVO.SkyMonitor.CameraAgent.Common/Diagnostics/CameraAgentWorkloadTelemetry.cs). Use short CPU profiles for SVG CPU attribution. A site with material UI load needs the W4 canary described below. |
| Explicit views, label privacy, series limit, cadence and sampling | Both collecting profiles use shared views and ten finite duration buckets. Readers allow 512 streams and 64 labeled points per stream, plus the SDK's unlabelled and overflow points on each stream. The historical full-feature incident estimate at the audited revision was 12,949 samples per CameraAgent scrape. The [current producer census](cameraagent-telemetry-overhead-244.md#prometheus-sample-budget) estimates 13,052 for an incident, leaving 2,948 below the 16,000-sample limit. Steady state is about 4,000. The configured body limit is `4MB`. The host scrape has its own 256-sample cap. Scrape cadence defaults to 30 seconds and OTLP metrics clamp to 15–30 seconds. Parent-based traces sample 1% of roots, inherit local parents and drop remote parents. | Tests verify buckets, overflow, disabled exemplars, intended dimensions, dropped route/query/correlation canaries and positive and negative parent and root sampling. Identifiers, SQL, paths, timestamps and payloads are excluded from metric labels. [Views](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorMetricViews.cs) · [Scrape limits and byte accounting](../runbooks/cameraagent-production-profiling.md#collection-policy) |
| Tier 2 low-overhead triage | The runbook gives exact bounded commands and interpretations for `dotnet-counters`, `pidstat`, `/proc`, cgroup v2, PSI, `iostat`, `vmstat` and `sar`. The local helper supports a no-contact dry run and signed numeric deltas. | Helper tests cover wrong and reused PID, private output, partial kernel reads, invalid metrics, size and time limits, rollback, retry, cancellation and digest checks. [Tier 2](../runbooks/cameraagent-production-profiling.md#tier-2-bounded-helper) · [Helper tests](../../tests/scripts/test_cameraagent_profiling.py) |
| Tier 3 CPU stacks, allocations, locks, waits and host attribution | 30–60 second EventPipe commands, Linux `perf` or supported `dotnet-trace collect-linux`, repeated `dotnet-stack`, and aggregate off-CPU, scheduler, ext4, block and TCP latency examples. | Runbook provides preconditions and interpretation. The approved host decides capability availability and symbolization. Escalation is manual and scoped to an incident. [Tier 3](../runbooks/cameraagent-production-profiling.md#tier-3-short-attribution) |
| Tier 4 retained managed memory and intrusive attribution | Heap trends precede a GC dump. A reproduced/active incident and explicit approval precede process dumps, debugger/native allocation work or narrow `strace`. | Runbook calls out pause, heap/RSS, quota, target UID and mount rights, ptrace, OOM and sensitive data. Dump path visibility is checked in the target namespace and syscall tracing has an explicit worker-TID or all-thread scope. [Tier 4](../runbooks/cameraagent-production-profiling.md#tier-4-intrusive-escalation) |
| Diagnostic access, security, retention and cleanup | The private TLS scrape requires Read authorization. Diagnostics use a same-UID Unix socket, quota-controlled storage and a numeric allowlist with a digest. Raw incident artifacts and traces have a seven-day ceiling. Aggregate metrics retain 15 days. An incident hold requires a recorded expiry. | Authorization tests cover missing or wrong privileges and allowed keys. The helper refuses public or symlinked output, atomically publishes mode-0700 bundles with mode-0600 files and removes staging on cancellation or failure. Raw artifacts, logs and profiles remain restricted. [Access and cleanup](../runbooks/cameraagent-production-profiling.md#escalation-and-private-diagnostic-capture) |
| Declared event rates and measured overhead | Timer-driven Silo readiness is about 0.2/s. Stage events follow frame rate and UI events follow requests. Match identity, output digests and scrape schedule across Disabled, Baseline and Enabled. Compare CPU, allocation rate, RSS/LOH, latency, throughput, backlog and collector use. | Stock-Silo Warning-level trials admitted W1 Enabled and W2 Baseline. Both W2 Enabled options exceeded exposure-start p95. The Information-level evidence below exercises the default common category separately. [Budgets](cameraagent-profiling-qualification.md#admission-thresholds) · [Stock measurements](cameraagent-telemetry-overhead-244.md#stock-silo-overhead) |
| Collector loss, overload, recovery and local progress | Capture, durable lane acknowledgement and verified preview publication proceed while both OTLP requests are held. The same providers export again after 503. The real trace batch queue drops excess spans under sustained pressure and recovers. | Refused and stalled receiver witnesses, stock-Silo process recovery, and the trace SDK drop counter in the new overload test. Reader collection and trace export are background work. [Outage contract](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/CameraAgentTelemetryContractTests.cs) |
| `dotnet-monitor`, continuous-profiler trial and negative findings | Evaluate the authenticated same-UID shared Unix socket and private volume as a controlled ephemeral diagnostic route. Defer `dotnet-monitor` automation and any continuous profiler. An approved future soak starts with sampled CPU/wall and assesses ABI/symbols, privacy, retention and failure before separate allocation, exception, contention or heap validation. | No SDK, sidecar or profiling capabilities were added to the runtime image. #1151 establishes neither a retained-memory leak nor a neutral observer. [Tool disposition](../runbooks/cameraagent-production-profiling.md#product-disposition) · [P5 evidence](issue-1151-p5-rss-diagnostics.md) |

## Installed workload applicability and ownership

| Case | Applicability and remaining evidence |
| --- | --- |
| Physical Linux/ARM64 and site qualification | The stock-Silo software trials ran in a Linux ARM64 guest. The installed-release storage, recovery, physical headroom and outage work follows #1974. Native Pi compute/cadence/headroom evidence follows #1171 where the chosen Pi path applies. An exact installed profile also needs paired collector reachable/refused/stalled runs and application/collector resource results before enabling or setting site paging thresholds. [#1974](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974) · [#1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171) |
| W3M and W3P | Applicable to storage qualification with populated durable journals, payloads, backlog and restore or restart. Slice 2 had one in-flight frame and is evidence for steady-state capture and publication. Include W3M scan, claim and drain of 10,000 metadata records and W3P drain of 100 W2 payload-bearing captures under the installed storage profile. [Canonical workloads](../planning/performance-validation.md#2-canonical-workloads) |
| W4 | Applicable when the installed workload has simultaneous operator or UI requests, SQLite reads and writes, or Silo retrieval and restore during capture. Use 1, 4 and 8 concurrent requests, with 20 warm-ups and 200 measured operations per level. Fix arrival rates and measure capture cadence and publication during contention. W4 has no counterpart in the serial W1/W2 runner. [Qualification plan](cameraagent-profiling-qualification.md#matched-arms) |

Availability and OOM alerts can use their shipped thresholds. Latency,
throttling, capacity and backlog paging needs a site baseline. The two
downstream issues describe installed storage and device compute qualification.
The #244 issue record still needs to explicitly assign the installed profiling
canary and its telemetry-specific evidence before treating those rows as a
deferral for closure.

## Trace queue overload and recovery

The Docker-disabled Unit test uses an actual standalone host, the production
trace exporter and an HTTP/protobuf loopback collector. It verifies the
2,048-span queue, 512-span batch limit and five-second configured timeout.
The test HTTP client allows 15 seconds and `ForceFlush` allows 17 seconds for
CI contention. A trusted in-process parent makes the test spans deterministic
under the production sampler. After the collector acknowledges a warm-up span,
the stall deadline starts. The collector holds one request while the test offers
4,096 more spans without sleeps. A local listener counts the SDK's
`otel.sdk.processor.span.processed` points with `error.type=queue_full`.
The collector returns 503 to the held batch and acknowledges later batches
from the same provider. After the queue drains, the collector acknowledges a
fresh span and the drop count stays at 2,048. The existing outage test
published a durable preview in 438.1 ms on Linux ARM64 with
both metric and trace requests still held, then verified collector recovery
and preview bytes. [Contract tests](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/CameraAgentTelemetryContractTests.cs)

The JSON ledger's `harnessSourceSha256` records the exact source hashes captured
during the 50-trial benchmark run. `CameraAgentTelemetryOverheadTests.cs` and
`TelemetryWorkload.cs` still match their recorded hashes.
[Trial ledger](cameraagent-profiling-closeout-244-results.json)

The overload test counts trace queue drops. The matched receiver separately
accounts for accepted and refused metric points, spans and log records. The
configured Serilog sink has an independent queue and uses its pinned defaults.
The installed canary should observe log backlog and process headroom during
its outage window. [Pinned sink limits](https://github.com/serilog/serilog-sinks-opentelemetry/blob/v4.3.0/src/Serilog.Sinks.OpenTelemetry/Sinks/OpenTelemetry/BatchedOpenTelemetrySinkOptions.cs)

## Information-level workload configuration

Set `HVO_244_LOG_LEVEL=Information` for the Performance harness and keep it
fixed across comparison arms. Without the switch the harness uses the
historical `Warning` level. The fixture records the selected level in its
per-trial result. The same `run_stock_trial.py` command inherits it on a
qualified Linux Docker host.

With the original reproduction's private receiver and collector process ID
configured, select one named trial from the Release build.

```bash
HVO_244_LOG_LEVEL=Information dotnet test tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests \
  -c Release --no-build -m:4 --filter 'TestCategory=Performance&Name=W1Baseline'
```

The software comparison uses canonical W1 Mono16 and W2 RGGB16, fixed seed
2025 and scene epoch, one standard lane and the same scene/preview recipe.
Each fresh process warms up five times and measures 30 acknowledged captures.
Compare Disabled, Baseline, Enabled, and Enabled with a refused OTLP connection
in five counterbalanced rounds. Include one Warning-level Baseline control per
workload and round. Use the same observer and no-op Collector 0.139.0, measure
collector CPU/RSS separately, and count accepted/refused records around each
process. Compare the same-level modes with the existing qualification budgets.
The Warning control estimates the effect of changing verbosity with collection
on, including local console writes and the exporter. The in-memory store
supports the software comparison. Its payloads contribute to process memory,
so use the stock-Silo trials and installed canary for operating decisions.
[Original workloads and reproduction](cameraagent-telemetry-overhead-244.md#matched-workload-and-reproduction)

### Measured Information-level results

The Linux ARM64 guest ran .NET SDK 10.0.402 and runtime 10.0.13 with an
eight-core quota, 13 GiB of memory and overlayfs. All 50 trials passed their
capture and publication checks. The 40 Information trials and 10 Warning
controls produced 1,500 measured acknowledgements, including 300 with a
refused connection. Each trial verified raw sizes and sequence, zero
transaction failures, a matching final preview SHA-256 and zero terminal
backlog. Raw sequence and preview checksums matched across all arms for
each workload. The collecting arms scraped 318–419 samples each.
[Trial results, input fingerprints and timings](cameraagent-profiling-closeout-244-results.json)

The table gives the median of five independent trials per row. Log counts
include startup, warm-up and disposal. Process and collector resource values
cover the measured capture window.

| Workload | Profile and common log level | CPU ms/frame | Allocation MiB/s | Peak RSS / LOH MiB | Start p95 µs | Publication p95 ms | Frames/s | Accepted logs, median [range] |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 | Disabled, Information | 355.90 | 228.90 | 830.7 / 433.1 | 10.0 | 424.88 | 2.267 | 0 |
| W1 | Baseline, Information | 371.59 | 219.43 | 789.4 / 420.5 | 12.5 | 531.41 | 2.172 | 98 [94–98] |
| W1 | Enabled, Information | 362.86 | 222.17 | 831.3 / 418.1 | 12.4 | 453.91 | 2.198 | 98 [94–106] |
| W1 | Refused, Information | 363.99 | 229.18 | 796.4 / 420.7 | 12.6 | 434.17 | 2.267 | 0 |
| W1 | Baseline, Warning | 363.23 | 229.21 | 809.9 / 431.6 | 12.5 | 444.63 | 2.269 | 55 [51–55] |
| W2 | Disabled, Information | 872.50 | 386.62 | 3712.5 / 1813.9 | 13.4 | 998.93 | 0.815 | 0 |
| W2 | Baseline, Information | 883.85 | 385.20 | 2851.9 / 1732.4 | 12.4 | 1021.42 | 0.812 | 102 [98–110] |
| W2 | Enabled, Information | 877.77 | 397.24 | 2815.4 / 1530.9 | 13.1 | 974.97 | 0.837 | 106 [102–110] |
| W2 | Refused, Information | 875.72 | 388.55 | 3077.8 / 1757.7 | 15.2 | 992.88 | 0.819 | 0 |
| W2 | Baseline, Warning | 884.02 | 389.75 | 3043.4 / 1509.1 | 14.6 | 1091.79 | 0.821 | 59 [55–63] |

- With Baseline collection, Information increased the median accepted log
  count by 43 on each workload. W1 CPU/frame rose 2.30% and publication p95
  rose 19.52% compared with Warning. W2 CPU/frame changed by −0.02% and
  publication p95 by −6.45%. This comparison includes console and export costs.
- W1 Enabled exceeded the memory allowance against Information Baseline.
  Median peak RSS rose 5.31% (41.9 MiB). Applying the same latency allowances
  to Baseline against Disabled flagged W1 start p95 (+25.00%) and publication
  p95 (+25.07%). W2 Baseline met the limits against Disabled. W2 Enabled
  exceeded the 5% start-p95 limit against Baseline (+5.65%).
- W2 Refused had a median start p95 of 15.2 µs versus 12.4 µs for Information
  Baseline (+22.58%) and a 225.9 MiB higher median peak RSS (+7.92%).
- The private collector peaked at 0.00153 CPU core and 76.2 MiB RSS, within
  its separate 0.05-core and 128-MiB allowances. Disabled and Refused
  delivered zero points, spans and logs. Reachable arms delivered metric
  points and logs. The receiver counted zero refused records.

The in-memory comparison supports Information Baseline on W2 in this fixture.
It rejects Information collection on W1 under these allowances and rejects W2
Enabled. The earlier stock-Silo comparisons provide the measured choices for
their Warning-level configuration. The exact installed configuration still
needs its own canary and paging thresholds.

## Local verification

The candidate targets the standard `development/v1` Preflight and Build and
Unit profile. The change is HIGH for independent review because the runbook
governs diagnostic access. The local gate is Tier B for a focused test and
operational documentation slice. Application source and install configuration
match the audited base. The result ledger records the SHA-256 of each
changed test source and the module identities used for all 50 trials.

The range classifier selected the CameraAgent lane with `mode=full`,
`complete=false`, `deployment=false` and `docs_fast_path=false`. The target
advanced to `9d18311e560bad5c8195ea6476f4c423679736db` through #2270 during
validation. Its deployment changes are outside this candidate's range. The
candidate merge base preserves the source used by the measured trials.

| Gate | Observed result |
| --- | --- |
| Release solution build | `dotnet build HVO.SkyMonitor.v9.slnx -c Release -warnaserror -m:4` passed on both macOS and Linux ARM64 under SDK 10.0.402. Both finished with zero warnings and zero errors. |
| Profiling helper | `./scripts/test:cameraagent-profiling` passed 17 tests. |
| Focused Linux ARM64 Unit | The telemetry contract passed 6 cases. CameraAgent profiling, authorization, telemetry and protected-store selection passed 215. Common observability passed 16. All 237 had zero failures and skips. All Unit commands selected `TestCategory=Unit` with Docker disabled. |
| Connection pool | `ConnectionPoolClearContractTests` passed 56 cases across 14 assemblies on Linux ARM64. |
| Test category audit | The Release audit discovered 18,828 cases in 14 assemblies, including 17,647 Unit and 63 Performance cases. |
| Repository checks | Changelog validation passed 68 fragments. Operations documentation, shell syntax, CI classification, coordination guard and PR review tooling checks passed. |

Native macOS attempts at the CameraAgent Unit selection and solution-wide
pool contracts encountered a missing `e_sqlite3` library and dependent fixture
readiness failures. The supported Linux run supplied the native dependency
and passed both selections.

The local software slice covers the logging fixture and measurement,
trace queue saturation and recovery, and filesystem triage documentation.
The installed canary and its remaining profiling acceptance still need a
recorded disposition before closing #244.
