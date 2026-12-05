# CameraAgent Smoke Tests

## Full-Resolution Standalone CameraAgent

The opt-in #171 fixture is the supported automated full-resolution smoke path.
It starts a standalone CameraAgent in the test process, loads
`cameraagent.standalone-production-smoke.json`, and supplies temporary
application state and an in-memory Silo binding. The fixture rejects outbound
HTTP through the host's HTTP client factory and requires an installed Production
HYG 4.4 catalog.

For a direct launch on Linux, `DOTNET_ENVIRONMENT=StandaloneProductionSmoke`
loads the checked-in `appsettings.StandaloneProductionSmoke.json`. Startup
validates the `CameraAgent:Silo` settings. For storage readiness, use a
dedicated, initialized Silo binding with a versioned bucket, bucket marker,
writer fence, and scoped writer credential. See the
[Silo qualification bootstrap](../../scripts/lib/cameraagent_silo_qualification.py)
for a provisioning example. A fresh application state directory needs a binding
with no existing publication journal. Use an endpoint the host can reach.
Installer-provisioned pairs use the `hvo-silo` alias on an
internal Compose network and publish no Silo port. [Silo runtime topology](cameraagent-silo-runtime.md#supported-topology)

Set `HVO_KEY_PER_FILE_DIRECTORY` to an existing absolute directory readable by
CameraAgent and protected from other users. Set `HVO_SETTINGS_FILE` alongside it
to an absolute file path in an existing directory. The file itself is optional.
The explicit path avoids startup failure when `<contentRoot>/App_Data/` is
missing on a clean checkout and prevents a stray `appsettings.local.json` there
from overriding settings. Use each key below as a filename in the key-per-file
directory and the corresponding value as its contents.

| Filename | Value |
| --- | --- |
| `CameraAgent__Silo__StateContract` | `cameraagent-silo-state-v1` |
| `CameraAgent__Silo__StoreId` | The provisioned `local-silo:` store ID with the instance's dashed UUID |
| `CameraAgent__Silo__Bucket` | The provisioned `hvo-` bucket with the same UUID without dashes |
| `CameraAgent__Silo__StorageBindingId` | The provisioned storage binding ID |
| `CameraAgent__Silo__WriterGeneration` | The active writer generation (`1` for a fresh binding) |
| `CameraAgent__Silo__Endpoint` | The host-reachable HTTP(S) service origin |
| `CameraAgent__Silo__AccessKey` | The binding's writer access key |
| `CameraAgent__Silo__SecretKey` | The binding's writer secret key |

For a recovered binding with writer generation greater than `1`, also supply
the matching `CameraAgent__Silo__WriterAuthoritySha256` file. For generation
`1`, omit that file.

Direct-host startup also requires an initial owner password and writable identity,
provisioning, and Data Protection state. Supply the password through host
configuration or `LocalIdentity__AdminPasswordFile`. The file setting takes an
absolute path to a UTF-8 secret file and trims trailing carriage returns and
newlines. The example sets the identity and provisioning paths. CameraAgent
writes Data Protection keys to `DataProtection-Keys` below its content root,
which must be writable and persistent. Substitute your paths and run the
following command from the repository root.

```bash
(
  cd src/HVO.SkyMonitor.CameraAgent || exit
  state_root=/path/to/smoke-state
  DOTNET_ENVIRONMENT=StandaloneProductionSmoke \
  HVO_KEY_PER_FILE_DIRECTORY=/path/to/smoke-silo-settings \
  HVO_SETTINGS_FILE=/abs/existing-dir/appsettings.local.json \
  CameraAgent__RawIngressRoot="$state_root" \
  Catalog__Root=/var/lib/hvo-sky/catalogs/hyg-v44-production \
  LocalIdentity__AdminPasswordFile=/path/to/smoke-owner-password \
  LocalIdentity__DatabasePath="$state_root/identity/cameraagent_identity.db" \
  DeviceProvisioning__StateDirectory="$state_root/provisioning" \
    dotnet run --no-launch-profile --project HVO.SkyMonitor.CameraAgent.csproj
)
```

Build and install the pinned catalog using the
[production catalog procedure](../catalog/production-install.md).

Run the smoke against the installation root, not a bundle or SQLite file.

`HVO_CATALOG_PERF_ROOT` and the Deployment CLI installer bundle variable take
different levels of the same tree, and this is the part no reader guesses.
`HVO_CATALOG_PERF_ROOT` is the catalog **root**, the directory holding the
`current` pointer beside `versions/`, because that pointer is what the container
resolves. The installer bundle variable is a **version** directory below
`versions/`, and it refuses the `current` entry outright. Both paths exist and
both are readable directories, so passing the version directory here used to
satisfy the scripts' checks and then fail inside the container minutes later. The
three campaign scripts now validate the shape and refuse the version directory by
name at the point of the mistake.

```bash
HVO_CATALOG_PERF_ROOT=/var/lib/hvo-sky/catalogs/hyg-v44-production \
  ./scripts/test:cameraagent-standalone-production-smoke
```

The five-second arrival budget (each module start 4.9-5.5 s after the previous
one under the minimum-start-interval cadence) is a cadence contract measured as
wall-clock module-start intervals, so it is only meaningful on a quiescent host.
The runner's post-deadline work (schedule confirmation, admission, timer wake-up)
competes with every other process on a shared build host, and a single
out-of-budget interval fails the trial. Before each trial the runner therefore
reads the one-minute load average and refuses to start (exit `3`, naming the
load, the limit, and the wait) when it exceeds `HVO_SMOKE_MAX_LOAD1`, which
defaults to half the processor count. `HVO_SMOKE_QUIESCENCE_WAIT_SECONDS` is a
true monotonic elapsed upper bound. The initial immediate observation may admit;
after any sleep, the load comparison and final monotonic observation must finish
at or before the inclusive deadline or the runner refuses, even when that late
observation is below the limit. The runner polls at most every ten seconds.
`HVO_SMOKE_QUIESCENCE_CHECK_ONLY=1` still validates the catalog root, the atomic
publication helper's presence and the full prerequisite tool list (`awk`,
`date`, `dotnet`, `git`, `jq`, `nproc`, `python3`, `sha256sum`, `sleep`, and
`stat`). It then checks quiescence without building or starting a trial. The
check fails closed on unreadable or non-numeric `/proc/loadavg` or
`/proc/uptime` or an error in comparison or clock arithmetic. Evidence is
produced in a staging directory beside
`TestResults/issue-171/production-smoke` (the build runs before the first
quiescence check, so build load never counts against a trial) and is published
in place of the previous run only after every gate passes. On Linux, a probed
`renameat2` operation installs the first result without replacement or atomically
exchanges a staged result with the prior directory. During replacement, the canonical
path names the old or new complete tree if publication fails or the runner is
interrupted. An exchanged old tree is cleaned up only after the new name is
directory-synced. A refused or failed run leaves its staged directory for
inspection. Each trial's admission and monotonic elapsed time are recorded in
`quiescence-log.tsv`.

A trial observes the persisted cadence without asserting, writes
`issue-171-cadence-diagnostic.json` beside the other evidence (per-capture
index and sequence, observed interval, monotonic start jitter, start reason,
within-budget flag; structural violations; host load at the start and end of the
measured captures, or `null` with `available: false` when the host does not
expose it; GC pause total and mode), and only then asserts the structural
invariants and the budget. A trip fails once naming every out-of-budget interval.
The load average, GC pauses, and start reasons in that message are triage
signals, not proof of cause: corroborate with the diagnostic and a quiet-host
rerun before classifying a failure as host interference or as a runtime
regression. The budget itself is not relaxed for busy hosts.

The gate fails closed on package kind, version, manifest/schema/preprocessing
versions, database SHA-256/length, and 119,613-row identity. It retains a
sanitized full-frame annotated JPEG and JSON manifest for each of five
independent, approximately one-minute trials below
`TestResults/issue-171/production-smoke`, including the
fixed `2026-01-15T08:00:00Z` astronomy scene epoch and run clock anchor,
selected catalog row IDs, deployment location, recipes/lineage, actual
module-start five-second cadence, CPU, RSS/LOH, allocations, download I/O,
local state bytes, throughput, latency, queue/backlog/drain, restart, and
central-traffic evidence. The fixed scene epoch keeps the sky the same across all
five trials. The runner supplies a separate UTC anchor for the host clock, which
advances from that anchor using real monotonic elapsed time in each trial. The
runner also executes the 5-warmup/30-sample
W1 and W2 reference-calibration gates and the representative durable local-graph
gate into the same result root.

## Two Isolated Standalone CameraAgents

The dual-agent runner's Compose setup starts CameraAgent, an OTLP collector and a
central-traffic deny sink in each project. Current CameraAgent images require a
Silo binding at startup. The Compose setup lacks both a Silo service and that
binding, so the runner requires a Silo-aware setup to exercise the current image.

The original #197 harness extends the standalone proof to concurrent Hualapai
and explicitly synthetic Siding Spring CameraAgents. The opt-in runner builds
CameraAgent once by default, uses that content-addressed image ID for both containers, and invokes
`deploy/acceptance/cameraagent-dual-standalone-smoke/compose.yml` under two
project names. Each project
owns a separate bridge, runtime root, catalog copy, owner secret, local Identity
database, Data Protection directory, provisioning state, cookie, AgentId, and
OTLP file collector. The shared SQL Server, Redis, and
Mailpit services must be absent.

The checked-in invocation is shown for reference. `HVO_CATALOG_PERF_ROOT` points
to the installed Production HYG catalog **root**.

```bash
HVO_CATALOG_PERF_ROOT=/var/lib/hvo-sky/catalogs/hyg-v44-production \
HVO_OTEL_COLLECTOR_IMAGE=otel/opentelemetry-collector-contrib@sha256:f2f01157055a9b2aab9df7118e1f1c9abf345e99b23bc7a2bc791db374a7d0f6 \
  ./scripts/test:cameraagent-dual-standalone-smoke
```

On a direct Docker host, bind roots and published endpoints default to the
primary checkout and loopback. In a devcontainer, the runner discovers the repository bind
as seen by both the control container and Docker daemon, stages runtime state
below the primary checkout's ignored `data/agent/issue-197`, and defaults to
publishing on the Docker bridge gateway used by the control container. The explicit
`HVO_CAMERAAGENT_DUAL_STANDALONE_BIND_LOCAL_ROOT`
and `HVO_CAMERAAGENT_DUAL_STANDALONE_BIND_HOST_ROOT` overrides must be set together.
That branch requires `DOCKER_HOST_ADDRESS` from the caller and provides no
default. The automatic discovery branch accepts
`HVO_CAMERAAGENT_DUAL_STANDALONE_DOCKER_HOST_ADDRESS` as an address
override. Bind roots are constrained to the dedicated repository
`data/agent/issue-197` subtree. The runner takes a nonblocking `flock` on the
parent's `.issue-197.lock` file and checks the ownership marker before deleting
an existing bind root.

The default workload runs five independent trials with five warm-up and 30
measured W1 captures per agent at five-second cadence. Each trial verifies
authenticated operations/gallery access, exact configuration/recipe/retention
identity, artifact hashes and lineage, distinct catalog and mutable-state
inodes, both independent SIGKILL recoveries during known pending durable work,
bidirectional 20-second pause isolation, deny-sink central-attempt counts,
health, Prometheus runtime allocation/LOH metrics, OTLP logs/metrics/traces,
fixed-period CameraAgent process and collector container resource evidence, and
final durable drain.
Transient evidence is written to
`TestResults/issue-197/dual-agent`; only sanitized annotated images and reviewed
summary evidence belong in `docs/validation`.

Only the default 5-trial, 5-warm-up, 30-measured workload emits
`five-trial-summary.json`; overrides emit a non-citable
`diagnostic-summary.json` and suppress p95 below 30 samples. CameraAgent process
CPU, RSS, and storage I/O use two-second Linux `/proc/1` counters. Cumulative
CPU and I/O include each PID 1 lifetime through a final pre-stop sample and use
process start ticks to separate deliberate restarts. Docker runtime samples
separately report collector CPU estimates, container memory, block I/O, and
network I/O. Managed allocation is a measured-window counter delta; LOH/POH size
and fragmentation are explicitly last-GC before/after observations, not
continuous heap peaks.
Final mode also runs the #171 standalone gate and blocks citation if normalized
retained bytes per capture or cadence p95 increases by more than 20 percent over
its baseline. CPU/capture and peak RSS are retained as
non-blocking observations with an explicit boundary warning because #171
combines VSTest and its in-process host while #197 measures each container PID 1
without the harness or collectors. Completion latency is also non-blocking
because #171 waits for retention-visible gallery completion while #197 records
processing-node completion. Full-lifecycle throughput remains non-blocking
because #197 includes two crashes and two 20-second isolation pauses that are
not part of #171's single-agent workload.
