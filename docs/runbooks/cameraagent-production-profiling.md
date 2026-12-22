# Standalone CameraAgent production profiling

Start with the protected scrape and local capture readiness. Use a short
diagnostic only when those signals leave a specific question unanswered.
This runbook covers standalone CameraAgent on Linux. Storage capacity,
retention, and restore workflows belong to the
[Silo runtime runbook](cameraagent-silo-runtime.md) and
[#1973](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1973).

## Configure and read the signals

Set `Telemetry__ProductionProfiling` before starting the instance. The default,
`Baseline`, collects ordinary CameraAgent and runtime metrics with bounded views
and uses 1% parent-based root trace sampling. `Enabled` adds the workload and
Blazor circuit instruments. Both modes apply the same limits to their Prometheus
and configured OTLP readers. In the stock-Silo comparison at Warning verbosity,
W1 Mono16 met the limits with Enabled and W2 RGGB16 with Baseline. W1 Baseline
exceeded the latency budget at the shipped `Information` logging default in the
separate in-memory comparison. Qualify the logging level on each installed
device with a canary. `Disabled` leaves console logging and health available
and turns off metrics, traces and OTLP export. Keep console verbosity identical
when comparing modes. [Stock Silo measurements](../validation/cameraagent-telemetry-overhead-244.md#stock-silo-overhead) ·
[Information-level measurements and trace-queue recovery](../validation/cameraagent-profiling-closeout-244.md)

Load [prometheus.yml](../../deploy/observability/cameraagent/prometheus.yml) and
the [rules](../../deploy/observability/cameraagent/cameraagent.rules.yml) into
a private Prometheus instance. Replace the sample target with the instance's
trusted HTTPS address and provision an owner-created **Read** key in a
collector-owned credentials file with mode `0600`. Mount it read-only when
containerized. Configure trust for the instance CA and keep redirects disabled.
Import the [dashboard](../../deploy/observability/cameraagent/dashboard.json)
into Grafana and select that Prometheus data source. Use a private endpoint for
optional cAdvisor monitoring. Scope the example to the actual container name
and confirm the enabled cAdvisor metrics on the deployed version and kernel.
Its privileged observation, if needed, belongs on the host side. Match the
application and host panels by configured instance, not by joining container IDs.
An unauthorized scrape returns 401 or 403. A healthy `/alive` only confirms that
the process responds. Check `/health` and actual capture and publication outcomes
before declaring recovery.

| Operational question | Signal and interpretation | Attribution gap |
| --- | --- | --- |
| Is CameraAgent CPU-bound? | `dotnet.process.cpu.time` rate gives CPU cores used. Compare with quota and cgroup throttled periods. | A high value identifies pressure. Use on-CPU stacks to locate work. |
| Is memory managed, native, or cache pressure? | Process working set, allocations, GC collections and pause time, heap generation sizes including LOH/POH, and cgroup memory/current limit and OOM events. | RSS includes native memory and mapped pages. Compare trends before asking for a managed heap or native profile. |
| Are workers blocked or starving? | ThreadPool queue/workers, monitor contentions and exceptions, plus ingress/lane SQLite lock waits, processing dependency waits, and storage lifecycle waits. | These are selected waits and aggregate signals. Compare repeated stacks or an approved contention capture. |
| Is work piling up? | Ingress, lane, graph and local replay pending counts and oldest age. Use pending bytes where exposed, retry/quarantine counters and commit or completion rates. `camera_agent.ingress.projected_scene.backlog` covers staged scenes. The **Enabled-only** `camera_agent.workload.materialization.pending` counts on-demand saves waiting for storage. | Graph pending is aggregate. Attribute sustained growth with accepted/processed rates and the configured dependency graph. |
| Is SQLite slow or contended? | Use ingress transaction, checkpoint and lane lock metrics in both collecting modes. The **Enabled-only** `camera_agent.workload.duration` reports `sqlite_write` and `sqlite_checkpoint` outcomes. `busy` and `locked` are terminal SQLite return codes. `incomplete` on a passive checkpoint means some WAL frames stayed uncheckpointed. | Provider-internal retries that ultimately succeed are only reflected in elapsed time. No SQL text or statements are collected. |
| Is the filesystem, Silo, HTTP or network delaying work? | Compare local HTTP status/duration, process I/O, block-device stalls, cgroup I/O PSI and network counters. The **Enabled-only** `camera_agent.workload.duration` adds `ingress_file_publication`, `silo_readiness` and `silo_publish` duration and outcome. For Silo publication, compare `camera_agent.workload.silo_publish.phase.duration`, `camera_agent.workload.silo_publish.object.requests`, and `camera_agent.workload.silo_publish.sqlite.opens`. Phase labels are `stage`, `p1`, `p2`, `p3`, `p4`, `release`, and `open`. Object request counts identify the S3 operation and omit object keys. | Host signals can aggregate unrelated work. Match the device and interval, then use host attribution. |
| Is UI or layered-product work material? | The **Enabled-only** `camera_agent.workload.*` signals cover Current Sky refresh latency, staged scene serialization duration/bytes, SVG cache hit/miss/eviction, SVG render wall latency and current-thread allocations, and compositor/encoder latency. Refresh `observed` describes duration and `incomplete` records a deadline. Enabled also collects active and connected Blazor circuits. | Circuit errors use operational logs and process error signals. SVG CPU stacks require a short profile. Current-thread allocation excludes native allocations and other threads. |

### Capture-lane pressure

The `capture-lanes` health check reports early warnings while Live processing can
still drain. Required quarantine, hard pressure, and worker or state failures
can still make the check Unhealthy.

| Degraded reason | Trigger and recovery | Health data |
| --- | --- | --- |
| `live-queue-age-pressure` | `ProcessingGraphs:LiveQueueAgeWarningFraction` (default 0.5, range 0.05–0.95) sets the fraction of `LiveMaximumQueueAgeSeconds` (default 900 s) at which new exposures pause. Admission resumes below 75% of the warning threshold. Already admitted captures can finish. | `LiveOldestQueueAgeSeconds`, `LiveAdmissionThrottled` |
| `live-cadence-warning` | `ProcessingGraphs:LiveCadenceWarningFraction` (default 0.8, range 0.05–1.0) warns after three consecutive successful Live executions each use at least that fraction of the capture interval. Three samples below 75% of the threshold clear the warning. Gaps between executions longer than the greater of 60 s and five capture intervals clear the sample history. Cancellation or failure interrupts the streak. Continuous capture and nonpositive intervals use the queue-age and gate signals. Replay leaves the sample history alone. | `LiveCadenceWarning`, `LiveExecutionCadenceRatio` (present after a paced Live sample) |
| `projected-scene-gate-pressure` | A current projected-scene lifecycle gate hold reaches the lesser of 30 s and the queue-age warning threshold. Check projected-scene reconciliation and storage latency. Releasing the gate clears this signal. | `ProjectedSceneGateActiveHoldSeconds` for the current hold, `ProjectedSceneGateSeconds` for cumulative wait plus hold time from completed gate operations |

### Projected-scene stage cleanup

The `raw-ingress` health check is Degraded with this description when an invalid
retained capture manifest prevents CameraAgent from proving which staged scenes
are still needed:

> Raw ingress is accepting captures. An invalid retained capture manifest blocks projected-scene stage cleanup.

The health data does not name the cause. The exception in one of two log events
names the capture:

- Event 2106, from startup, periodic initialization and background cleanup.
- Event 2087, from the frame processing worker, when the cleanup right after a
  processing commit finds the invalid manifest. Event 2106 follows only if the
  manifest is still invalid at the next attempt.

No stage is deleted while cleanup is blocked. CameraAgent retries after 5
seconds and doubles the delay up to 5 minutes. Startup, periodic initialization
and background cleanup share this delay. Log event 2107 reports that background
cleanup resumed.

This description appears only when raw ingress has no other finding. Another
Degraded finding, such as a preserved quarantine, replaces it, and capture
continues. An Unhealthy finding, such as missing or mismatched evidence, also
replaces it, and capture stays paused. Events 2106 and 2087 do not depend on the
health description. Raw evidence is still checked on every attempt.

Compare the named capture's raw evidence with a backup before you change it, and
leave the staged files in place. What ends the block depends on when CameraAgent
found the invalid manifest:

| Found | Recovery |
| --- | --- |
| While running, in a capture that still has work | Cleanup resumes at the next attempt after the original manifest is restored. |
| At startup | CameraAgent keeps the refusal it recorded at startup. Stop CameraAgent, restore the original manifest from the backup, and start it again. |
| Either, when the evidence cannot be restored | Write off the capture under raw evidence on the Quarantine page, if it is listed there. The next attempt runs at once. |

Log event 2109 warns that more captures than expected depend on their retained
manifest for stage ownership. Ownership stays exact, but each cleanup pass reads
those captures from the journal until they settle. Event 2110 reports the
return to normal. If 2109 repeats, check that the `standard` lane is enabled and
that no newer CameraAgent version wrote the captures.

### Collection policy

- Scrape every 30 seconds with a 5-second timeout. Qualify a 15-second cadence
  separately. Plan for about 4,000 samples per CameraAgent scrape in steady
  state. The [producer census](../validation/cameraagent-telemetry-overhead-244.md#prometheus-sample-budget)
  estimates 13,178 samples for a full-feature incident, leaving 2,822 below
  the 16,000-sample limit. The optional host target has its own 256-sample
  limit. Trend `scrape_samples_post_metric_relabeling{job="cameraagent"}`
  and investigate sustained growth above 4,000 or unexpected `otel_metric_overflow`.
- The [private target](../../deploy/observability/cameraagent/prometheus.yml#L10-L19)
  sets `sample_limit: 16000` and `body_size_limit: 4MB`. In upstream
  **Prometheus 2.45.3**, the [sample check](https://github.com/prometheus/prometheus/blob/v2.45.3/scrape/target.go#L330-L336)
  fails when `samples > 16000` [after metric relabeling](https://github.com/prometheus/prometheus/blob/v2.45.3/scrape/scrape.go#L757-L762).
  The [body setting](https://github.com/prometheus/prometheus/blob/v2.45.3/config/config.go#L496-L501)
  uses a [base-2 parser](https://github.com/alecthomas/units/blob/b94a6e3cc137/bytes.go#L23-L53)
  [pinned by that release](https://github.com/prometheus/prometheus/blob/v2.45.3/go.mod#L12).
  The [plain and gzip read paths](https://github.com/prometheus/prometheus/blob/v2.45.3/scrape/scrape.go#L832-L868)
  fail when `uncompressed bytes >= 4194304` (4 × 1024²). Verify the deployed
  version separately. The [offline worksheet](../../scripts/lib/installed_profiling.py#L261-L266)
  uses a more conservative [4,000,000-byte limit](../../scripts/lib/installed_profiling.py#L32)
  and flags `scrapeBytes > 4000000`.
- A limit failure rejects the whole scrape and sets `up=0`. An absent `up`
  series cannot trigger [`CameraAgentMetricsUnavailable`](../../deploy/observability/cameraagent/cameraagent.rules.yml#L8-L13).
  Its two-minute hold starts at the first rule evaluation that sees `up=0`.
  The alert fires on an evaluation after the condition has held for at
  least two minutes. Scrapes and evaluations can run at different offsets.
  With a late first evaluation, the alert can fire **after** access is
  restored, before the rule sees the next successful scrape. Confirm target
  enrollment and fresh samples. Check the last scrape error, busiest metric
  families, lane changes and failure outcomes before changing the limit.
- Baseline and Enabled limit each reader to 512 streams and 64 labeled points
  per stream, plus the SDK's unlabelled and overflow points. The push bound
  is 33,792 points per reader (512 × 66) before wire encoding. For an Enabled
  scrape, nine workload operations × seven outcomes give 63 labeled duration
  points. Each contributes 13 samples (11 buckets, sum and count), for 819
  labeled samples. The earlier synthetic scrape included one unlabelled
  seed, bringing the duration total to 832 (64 × 13).
- Explicit duration buckets in seconds are `0.001, 0.005, 0.025, 0.1, 0.25, 1,
  5, 15, 60, 300` (scaled by 1,000 for millisecond instruments). The top
  bucket groups longer operations. Compare counts and rates before interpreting
  p95, and use median and range in controlled reports with fewer than 30 samples.
- Workload labels are fixed operation, outcome and cache-event names. The
  shared HTTP duration view keeps only the numeric response status. Routing
  metrics keep only match status and fallback status. Circuit views remove
  all dimensions. Keep existing configuration and enum labels bounded.
  Never add job, artifact, user or correlation IDs, paths, object keys, SQL,
  timestamps, query strings or payloads as metric labels. Exemplars are off.
- If OTLP is configured, use TLS and private credentials. Baseline and Enabled
  sample 1% of new root traces, inherit local parent decisions and drop spans
  with remote parents, including sampled remote parents. The StandaloneW6
  qualification environment has an explicit Baseline trace override. The OTLP
  metric reader defaults to 30 seconds and clamps the interval to 15–30 seconds.
  Metric and trace export deadlines are at most five seconds. The batch trace
  exporter queues up to 2,048 spans, sends up to 512 per batch and drops excess
  spans when the queue is full. The pinned Serilog sink batches up to 1,000 log
  records and queues up to 100,000 independently. During rollout check
  the collector's accepted/refused telemetry, queue size/capacity and failed sends.
  Collector receipts cannot account for spans dropped before transmission.
  The [local trace overload contract](../validation/cameraagent-profiling-closeout-244.md#trace-queue-overload-and-recovery)
  reads those drops from the SDK.
  Measure collector resource use separately.
- Retain aggregate metrics for 15 days initially and sampled traces for at most
  seven days. Restrict dashboard and collector access to operations. Explicit alerts cover missing scrape,
  nonaccepting ingress and OOM. These use availability or invariant thresholds.
  Select resource, throttling, backlog and duration thresholds from an approved
  workload baseline before enabling paging for them.

## Escalation and private diagnostic capture

Record the incident, approving operator, UTC interval, workload, instance
build identity, and specific question in the private incident record. Keep one
diagnostic active at a time, in the foreground. Follow capture cadence, local
publication, pending age, disk headroom, pressure and OOM signals throughout
the window. Stop collection if they degrade. Keep diagnostic I/O on its own
quota-controlled volume outside ingress and Silo. Run diagnostic tools out of
process in an approved same-UID context with matching architecture/libc.
Keep attachment and upload out of the capture and publication paths. Keep the
SDK, diagnostic tools, elevated capabilities, scheduled dumps and continuous
profiler sessions out of the application deployment.

| Symptom | Start with these Tier 1 signals | Collect when aggregate signals leave a question |
| --- | --- | --- |
| Slow exposure start, capture, or processing | Compare stage latency and throughput with ingress and lane pending age, CPU and quota. | Use `linux` for throttling and I/O pressure or `counters` for CPU/GC pressure. Use a sampled managed thread trace when sustained CPU or wait costs need attribution. |
| SQLite locks or WAL pressure | Compare `sqlite_write` and `sqlite_checkpoint` latency, busy/locked outcomes, incomplete checkpoints, ingress age and selected lock waits. | Use `linux` for I/O pressure to distinguish slow storage from contention. If storage is quiet and waits recur, use a short threading/contention trace. Diagnose with timings and outcomes, with SQL text, parameters and database files excluded. |
| Silo fsync or filesystem latency | Compare publication/readiness latency with ingress atomic writes, write throughput, oldest pending age and I/O PSI. | Use `linux` for PID I/O and cgroup stall deltas, then correlate with device latency from `iostat`. For syscall attribution use the separately approved Tier 4 summary. |
| Sustained working set or cgroup memory growth | Compare RSS, cgroup usage/OOM events, allocation rate, GC pause and post-collection heap/LOH/POH. | Pair two `linux` snapshots with a separate `counters` window. If managed allocation spikes, use a short GC trace. If the post-collection managed heap keeps growing, evaluate an isolated GC dump. |
| ThreadPool starvation or lock pressure | Compare queue depth and worker count from the protected scrape with monitor contention, selected application waits, CPU saturation and cgroup throttling. | Use `counters` to spot queue growth or drain bursts and monitor contention. Use `linux` for CPU pressure in a separate window. Confirm repeated wait stacks with the Tier 3 procedure if the cause remains unclear. |

### Tier 2. Bounded helper

Use [`scripts/profile:cameraagent`](../../scripts/profile:cameraagent) from
the repository on an authorized Linux diagnostic host. It needs Python 3.9
or newer. Run with the CameraAgent process UID and verify the exact service
or container identity before collecting. A dry run works off-host. It prints
the planned mode, target kind, limits and artifact name without probing the
PID, contacting Docker, attaching a tool or writing a bundle.

```bash
./scripts/profile:cameraagent --dry-run --mode linux --pid 1234 --duration 30
./scripts/profile:cameraagent --mode linux --pid "$pid" --duration 30 --output-dir "$diagnostic_root"
./scripts/profile:cameraagent --mode linux --container "$container" --duration 30 --output-dir "$diagnostic_root"
./scripts/profile:cameraagent --mode counters --pid "$pid" --duration 30 --output-dir "$diagnostic_root"
```

- `--pid` takes the PID visible to the helper. It accepts the standalone
  apphost or `dotnet HVO.SkyMonitor.CameraAgent.dll`. The helper checks the
  executable, UID, process start time and cgroup identity around collection.
  `--container` uses Docker and `prlimit` on the Linux host, inspects only
  the ID and initial PID through the local Unix socket, and verifies the
  container ID against the PID's cgroup v2 membership. For a wrapper or init
  process use the CameraAgent PID after verifying it from the local process
  list. Use Docker access already granted by the host policy.
- `linux` reads two samples separated by the configured window. It records
  process CPU ticks, RSS in KiB, threads, and I/O counters. On a readable
  cgroup v2 mount at `/sys/fs/cgroup` it adds CPU quota and throttling,
  current/maximum memory and OOM events, aggregate device I/O and cumulative
  pressure totals in microseconds. Compare the start/end deltas with the
  elapsed time and host PSI. Missing readings appear as omitted fields, empty
  objects, or a null cgroup or `cpu.max`. A null `memory.max` or
  `cpu.max.quota_usec` denotes an unlimited controller. Check access and
  cgroup mount visibility before drawing conclusions.
- `counters` requires `prlimit` from util-linux and a verified .NET 10
  `dotnet-counters` in the diagnostic tool path. The helper was exercised
  with `dotnet-counters` 10.0.750501. Run in the same PID and mount
  namespaces as the process, with the same diagnostic socket directory
  (`TMPDIR` if configured). In Docker, plan that access separately and
  use `--pid` from the approved diagnostic context. The tool polls a fixed
  `System.Runtime` instrument list every two seconds and records that window
  as `refresh_interval_seconds` in `runtime.json`. Compare CPU time, working
  set, allocation, GC collections and pauses, last-collection heap by
  generation, and monitor contention with the workload.
  `dotnet.thread_pool.thread.count` and `dotnet.thread_pool.queue.length`
  are signed `Rate` deltas per two-second interval. Positive values show
  growth. Negative values show a shrinking pool or a draining queue. Use
  the protected `/metrics` scrape for instantaneous ThreadPool worker count
  and queue depth, and for exception rates.
- Set `--duration` to 5–60 seconds (default 30) and `--max-bytes` to
  16,384–1,048,576 bytes including the manifest (default 1 MiB). The helper
  allows up to ten extra seconds for target checks, collector setup and
  finalization. The helper watches the temporary counter export during
  collection and checks its size again before reading it. A write can cross
  the requested budget between checks, so enforce a hard quota on the private
  diagnostic volume for staging. Published bundles have a hard size cap.
  Ctrl-C or SIGTERM cancels the helper, terminates its collector group and
  discards staging. If any limit is hit, review pressure and headroom before
  choosing a new capture.
- Use a pre-existing mode 0700 directory owned by the operator. A successful
  capture publishes a new mode 0700 `cameraagent-*` directory with two mode
  0600 files, `profile-manifest.json` and `linux.json` or `runtime.json`.
  The manifest records the capture mode, numeric PID and start ticks, UTC
  interval, limits, artifact length and SHA-256. Verify length and digest
  before analysis. Keep the incident-to-bundle association in the private
  incident record.
- The bundle contains a fixed schema of numbers, timestamps and known
  instrument names and values. The helper drops all runtime dimensions
  except the allowlisted CPU modes and GC generations. It excludes tool
  logs, raw counters, credentials, cookies, SQL, process arguments and
  environment, filesystem paths and container names/IDs. Staging holds the
  temporary tool export and is cleaned on success, ordinary failure and
  handled cancellation. After a forced kill or host crash, check for and
  remove stale private `.cameraagent-*` staging after confirming its
  collector has exited.

### Tier 2. Additional Linux triage

Sample for up to 60 seconds in the private diagnostic shell. The 65-second
timeouts give `pidstat` and `sar` time to print their final samples and
`Average:` lines. Compare the target's CPU and context switches with device
and network activity. Keep raw terminal output out of the helper bundle.

```bash
timeout --kill-after=2s 65s pidstat -u -r -d -w -t -p "$pid" 2 30
timeout --kill-after=2s 60s iostat -xz 2 30
timeout --kill-after=2s 60s vmstat 2 30
timeout --kill-after=2s 65s sar -n DEV,TCP,ETCP 2 30
```

Check `/proc/$pid/io` before and after the interval. On cgroup v2, inspect
`/proc/$pid/cgroup` and map its `0::` entry to the matching host cgroup-v2
mount. Read `cpu.max`, `cpu.stat`, `memory.current`, `memory.max`,
`memory.events`, `io.stat`, and `cpu.pressure`, `memory.pressure` and
`io.pressure` from the confirmed group. Compare with host
`/proc/pressure/{cpu,memory,io}`. Throttle and OOM counters are cumulative.
Rising wait/stall time without high process CPU points toward scheduling or
I/O pressure. Capture only the relevant numeric counters. Exclude cmdline,
environment, mount listings and full container inspection from the bundle.

When investigating missing sampled spans, use a separate counters window in
the same diagnostic context. The pinned OpenTelemetry SDK reports
`error.type=queue_full` on the span processor metric. Compare this delta with
collector refusals to distinguish local queue pressure from downstream loss.
Keep the terminal output private. The helper's runtime bundle uses its fixed
`System.Runtime` list.

```bash
timeout --signal=INT --kill-after=2s 30s dotnet-counters monitor \
  --process-id "$pid" --refresh-interval 2 \
  --counters 'otel.sdk.experimental[otel.sdk.processor.span.processed]'
```

### Tier 3. Short attribution

Check the process start time and cgroup again before each manual attach. For
a PID-based EventPipe tool, use the target UID with access to the target PID
and its Unix diagnostic socket. For a preapproved ephemeral diagnostic
workload with a shared socket, configure the runtime port as
`connect,nosuspend` and follow the installed tool's `--diagnostic-port`
procedure. Keep diagnostics sockets off the network and out of routine
collectors.

Collect one 30–60 second trace per question. Use a second private directory on
the quota-controlled diagnostic volume for raw artifacts, separate from the
helper's output. Check that volume has headroom and enforce a 64 MiB
filesystem quota for the Tier 3 collection. The manual tools can record
paths, symbols and event payloads. Restrict raw artifacts to the incident
team and share only reviewed, redacted derived observations. An EventPipe
sample represents managed thread wall time, which includes waits. Compare
with true on-CPU samples before attributing CPU use. Select one EventPipe
command below.

```bash
umask 077
raw_bundle=$(mktemp -d "$raw_diagnostic_root/cameraagent.XXXXXXXX")
timeout --signal=INT --kill-after=5s 55s \
  dotnet-trace collect --process-id "$pid" --profile dotnet-sampled-thread-time \
  --duration 00:00:40 --buffersize 32 --output "$raw_bundle/threads.nettrace"
timeout --signal=INT --kill-after=5s 55s \
  dotnet-trace collect --process-id "$pid" --profile gc-verbose \
  --duration 00:00:40 --buffersize 32 --output "$raw_bundle/alloc.nettrace"
timeout --signal=INT --kill-after=5s 55s \
  dotnet-trace collect --process-id "$pid" \
  --providers Microsoft-Windows-DotNETRuntime:0x14000:4 --duration 00:00:40 \
  --buffersize 32 --output "$raw_bundle/locks.nettrace"
```

Use the fixed threading/contention provider for lock and starvation questions.
Add dependency providers only after reviewing event schemas for paths, URL
queries, SQL and credentials. Leave the database profile off. For hangs, take
three reports several seconds apart with
`timeout --signal=INT --kill-after=2s 5s dotnet-stack report --process-id "$pid"`
and write each to a separate private file. Repeated identical blocked stacks
and a growing queue justify looking at the waiting boundary.

For native/kernel CPU attribution, on a Linux host where the operator already
allows performance events, use
`prlimit --fsize=67108864:67108864 -- timeout --signal=INT --kill-after=5s 55s perf record -F 49 -g -p "$pid" -o "$raw_bundle/cpu.data" -- sleep 40`.
Alternative on supported .NET 10/Linux x64 or ARM64 glibc hosts with
tracefs, kernel 6.4+, `CONFIG_USER_EVENTS`, and approved root access:
`timeout --signal=INT --kill-after=5s 55s dotnet-trace collect-linux --process-id "$pid" --duration 00:00:40 --output "$raw_bundle/linux.nettrace"`.
Check managed symbolization in the qualification environment before trusting
missing frames. When host policy allows BCC, use a PID-scoped aggregate such as
`offcputime -p "$pid" 40`, `runqlat -p "$pid" 10 4`, or
`tcprtt -i 10 -d 40` on a disposable host where that workload owns the observed
traffic. On ext4, use `ext4dist -p "$pid" 10 4` for filesystem operation latency
without filenames. Use `biolatency 10 4` for device-level latency, then correlate
it with PID I/O. BCC tool names/flags can vary by distro. Confirm scoping via the
installed tool's help. Keep histograms and stack counts private and avoid
filename, command-line, or per-packet tracing.

### Tier 4. Intrusive escalation

Use a GC dump only after heap trends support retained managed memory and a
pause is tolerable. It induces a full collection. The collector deadline
limits the tool and the target GC may continue independently. Obtain a
separate decision for a process dump, LLDB/SOS, native allocation profiling
or `strace` and for any required ptrace/perf/BPF permissions. Record the
expected pause, heap/RSS and headroom, disk quota, permission scope, OOM
impact and sensitive-data risk. Prefer an isolated reproduction. Run one
approved command at a time, with a maximum of 60 seconds for the collector
including its shutdown grace and a hard per-incident volume quota chosen
before attachment. Skip collection if the expected output exceeds that
quota or available headroom.

On Linux, CameraAgent resolves the `dotnet-dump --output` path in its own
mount namespace. Before attaching, verify that the exact `$raw_bundle` path in
the target container or process resolves to the same directory on the private,
quota-controlled artifact volume seen by the diagnostic shell. Verify write
access there with a create-and-remove probe in the target mount namespace as
the CameraAgent process UID. Skip the dump if either check fails. After
collection, verify that `$raw_bundle/process.dmp` resolves to a file on that same
private volume and is accessible to the authorized retention and cleanup process.

Attaching `strace` only to the leader PID misses `fsync` and `fdatasync` calls
made by background capture and storage workers. Use `-p "$worker_tid"` without
`-f` only when you have verified the worker TID under `/proc/$pid/task` and
can attribute the sync work to it. Otherwise obtain approval for a strictly
time-bounded all-thread attach with `-f -p "$pid"`. It can also follow child
processes and add substantial overhead even with a syscall filter. Stop
the trace immediately if capture cadence or liveness degrades, backlog grows,
or disk headroom drops below the incident limit.

Examples:

```bash
timeout --signal=INT --kill-after=5s 55s \
  dotnet-gcdump collect --process-id "$pid" --output "$raw_bundle/heap.gcdump"
timeout --signal=INT --kill-after=5s 55s dotnet-dump collect --process-id "$pid" \
  --type Heap --output "$raw_bundle/process.dmp"
prlimit --fsize=67108864:67108864 -- timeout --signal=INT --kill-after=5s 40s \
  strace -f -c -e trace=fsync,fdatasync -p "$pid" 2> "$raw_bundle/sync-summary.txt"
```

A dump can contain credentials, image buffers and user data even with narrow
tool settings. Analyze it offline with a restricted debugger account. Keep
raw artifacts in the private volume. Keep them out of helper bundles, routine
telemetry, tickets and chat. Share derived counts and redacted attribution
only. Retain incident files and bundles for at most seven days unless a
documented incident hold requires an expiry extension. Record collection end
and artifact hashes in the private incident record. Remove every retained copy
and confirm deletion at expiry. On closeout, stop the diagnostic workload and
remove temporary mounts, sockets and grants. Revoke any time-limited keys and
verify application liveness, current capture and local publication.

### Product disposition

Use the existing same-UID Unix socket or a controlled ephemeral diagnostic
workload for this slice. `dotnet-monitor` could automate authenticated capture,
but would create a diagnostic API, separate identity, socket access, and an
artifact-retention control plane. It is deferred until an operator requires
automation and the exact image, TLS/authentication, volume and deny-by-default
collection route can be verified. No diagnostic workload is installed by
CameraAgent. For a later continuous-profiler trial, start with sampled CPU/wall
profiles in an isolated soak. Verify architecture, libc, symbols, retention,
privacy and backend failure behavior. Qualify allocation, contention,
exceptions and live-heap observers independently. The historical
[#1151 P5 evidence](../validation/issue-1151-p5-rss-diagnostics.md) established
neither a leak nor observer neutrality.
