# Installed profiling worksheet for standalone CameraAgent (#244)

This is preparation. **No slot, site setting or qualification is granted by this sheet.**
Run one authorized block at a time and retain failures. Stop at the first
unmet prerequisite. A short rehearsal can reject a setup but cannot admit a
profile. No new service, application instrumentation or CI job is required.

## What settles the question

| Source | Already delivered | Required on the selected installation |
| --- | --- | --- |
| [#244](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244), [#2161](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2161), [#2353](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2353) | [Signal inventory](../validation/cameraagent-profiling-closeout-244.md#requirement-behavior-and-evidence), protected scrape, dashboard and alert contracts. Run `./scripts/verify:cameraagent-observability --json` and `./scripts/test:cameraagent-observability`. | Confirm actual series, diagnostic value, budgets and routing with the installed graph, device and load. |
| [#2249](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2249) | [Escalation, tool dispositions and private helper](../runbooks/cameraagent-production-profiling.md). Run `./scripts/test:cameraagent-profiling`. | Verify same-UID access, observer cost, teardown, redaction and expiry. Keep dotnet-monitor automation and continuous profiling deferred. |
| [#2256](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2256), [#2258](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2258), [#2280](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2280) | [Stock trials](../validation/cameraagent-telemetry-overhead-244.md#stock-silo-overhead), dual held-request test, 2,048 observed queue-full drops from 4,096 offers and subsequent fresh span. The test's 15 s HTTP override never applies here. | [Matched arms and thresholds](../validation/cameraagent-profiling-qualification.md), actual outages and fresh recovery on the same process, W3M/W3P and applicable W4 under the [canonical protocol](../planning/performance-validation.md#2-canonical-workloads). |
| [#1974 completion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974#issuecomment-7609016121) | Bounded Silo work at `d46dcb61d305` and AC4 at `35e54f6afd57` used mirror builds. Seven-day trials moved to #2490. | Reuse package and exact-read checks. Storage qualification cannot certify telemetry. No power loss, physical camera operation or populated-week campaign here. |

Preserve both numeric ledgers. At Warning, W1 met the stock limits. W2
Enabled start p95 rose **29.63%** with OTLP and **8.14%** scrape-only.
Retain W2 Baseline for that fixture. In the separate
[Information trials](../validation/cameraagent-profiling-closeout-244.md#measured-information-level-results)
W1 Baseline vs Disabled start/publication p95 rose **25.00% / 25.07%**,
W1 Enabled vs Baseline RSS **5.31%**, W2 Enabled start p95 **5.65%**,
and W2 Refused start p95 and RSS **22.58% / 7.92%**. Baseline accepted
43 more logs per trial at Information on both workloads. No pooling across
stores, levels, architectures or builds. Do not erase rejected arms on retry.

[The earlier proposal](https://github.com/HualapaiValley/HVO.SkyMonitor/tree/83f2a9c1491af412164ee2cc2e0a44bb454fe233/docs/profiling)
informs the private packet, strict JSON, reversible drills and shadow paging.
Its four-hour W3M minimum, Warning default, exact outage times, paging
multipliers and schema are **unmerged proposals**. The times below are
limits for this design pending operator sign-off. Keep the merged budgets,
five independent trials, W1/W2 and per-population sample minimums.
The old example is synthetic and cannot be submitted to this checker.

## Phase 1 — offline preparation and Collector reservation

Use Python 3.12+, Bash, a trusted checkout and SDK 10.0.402. Create an
owner-only parent outside the repo. Retain UTC, tooling SHA and hashes of
the plan and its input files separately from the writable packet.

```bash
set -euo pipefail
umask 077
./scripts/test:installed-profiling
./scripts/prepare:cameraagent-profiling rehearse --output "$PRIVATE/worksheet"
python3 -I -B tests/scripts/rehearse_profiling_collector.py --docker-socket "$LOCAL_SOCKET"
```

The offline command needs no package or Docker. The runtime commands
require Linux 5.4 or newer and Python support for `os.pidfd_open`,
`os.P_PIDFD` and `signal.pidfd_send_signal`. The optional transport
check needs OpenSSL with `-addext`, a local Unix socket and the two cached
images pinned in [the probe](../../tests/scripts/rehearse_profiling_collector.py)
and [the planner](../../scripts/lib/installed_profiling.py). It submits
empty protobuf requests over verified loopback TLS, checks refusal and
recovery, then tests the metric projection with synthetic OTLP/JSON.
It removes its isolated non-root containers. These are transport and
filter checks only. No application traffic or performance result.

Reserve **OpenTelemetry Collector Contrib 0.157.0**,
`otel/opentelemetry-collector-contrib@sha256:f2f01157055a9b2aab9df7118e1f1c9abf345e99b23bc7a2bc791db374a7d0f6`,
with [collector.yaml](collector.yaml). Application signals end at `nop`.
Only the nine unlabelled verification gauges are exposed on the private
bridge at port 8889. No debug exporter, packet capture, persistent signal
store or external sink. A downstream backend needs its own qualification.
Keep the dedicated receiver, independent HTTPS scraper and controlled
stall endpoint separately stoppable. App, Silo, Collector, scraper and
observer each have separate accounting. No shared monitoring stack.

## Phase 2 — one bounded installed rehearsal per sensor

Only the reserved native Linux operator runs this section. Use a clean
non-root Docker account with a **local** Unix socket, private ext4 work
parent, at least 16 GiB free for rehearsal plus any larger installer,
image, catalog, spool, WAL, derivative and reserve needs, separate private
evidence storage, no archive and no route to a live site. Stage all assets
from the same approved [development build](../runbooks/cameraagent-silo-runtime.md#pinned-development-commit-trials).
Do not substitute a beta tag, arbitrary DLL, mutable image, or
`--local-build --smoke`. Never invoke the seven-day campaign entry point.
Begin on linux/amd64, then schedule native linux/arm64 separately with
Rigel. Rebuild the worksheet for each platform.

### Independent operator checks for #2514

**Before packaging and again immediately before each use**, the trusted
operator must consult the actual owner decision and original builder
receipt through their separate trusted channels. Check who granted
authority, current scope (operation, target, exact build, architecture,
profile and sensor), validity and revocation. Confirm the trusted builder
used a clean checkout at the approved commit, and independently compare
the builder's SHA-256 of `SHA256SUMS` and the receipt with that decision.
Stop on missing, unclear, expired, withdrawn, superseded or conflicting
evidence. The preparation assignment itself grants no installed permission.

At both checkpoints verify the canonical HualapaiValley/HVO.SkyMonitor
origin, refresh `origin/development/v1` on the trusted tooling checkout
through the approved source channel and confirm the exact commit is an
ancestor. The tools read the local Git history offline. They cannot know
that a remote has advanced, authenticate a person, discover revocation,
verify a clean builder workspace or establish where a supplied file came
from. A matching digest proves consistency only. An operator who invents
all inputs can produce consistent files. Never generate the trusted
inputs from CLI arguments, the kit, a local verification result or the
writable evidence packet.

Use absolute canonical paths. For each checkpoint use a fresh private
0700 directory under operator control outside the checkout, assets, kit, disposable
state and evidence. Supply two private 0600 regular files without links.
Keep both under the operator's control through the check and run.

- `builder.json` is the original, unchanged development receipt from the
  [trusted builder procedure](../runbooks/cameraagent-silo-runtime.md#pinned-development-commit-trials).
  Its approval reference is an identifier. Its asset verdict does not
  authenticate approval. Both attestation and release provenance flags
  stay false. A receipt without `--platform` is supported. The selected
  native archive must still match the separately checked platform.
- `operator.json` is a strict JSON comparison record made by the operator
  only after the external checks. Use exactly the following fields.

| Field | Value verified through the independent channels |
| --- | --- |
| `schema`, `phase`, `status` | `installed-profiling-operator/1`, `package` or `rehearse`, and `approved` only while current |
| `branch`, `developmentTip`, `sourceCommit` | `development/v1`, its freshly fetched full tip and the approved full commit, 40 lowercase hex digits each |
| `ownerBuildRef`, `platform`, `logLevel` | Exact nonsecret decision reference, `amd64` or `arm64`, and `Information` or separately authorized `Warning` |
| `checksumsSha256`, `builderReceiptSha256` | Independent SHA-256 digests of the checksum list and original receipt bytes, 64 lowercase hex digits each |
| `checkedAt`, `expiresAt` | UTC Unix seconds as integers. Record the actual check time and an exclusive cutoff no later than the authority permits. Use a trusted clock. The tools reject future or older-than-900-second checks even if permission lasts longer. |
| `camera`, `planSha256` | **Only for rehearse.** The authorized W1 or W2 and the independently retained digest of the reviewed plan. The new check must postdate preparation. |

Under `set -euo pipefail` with `umask 077` and tracing off, package only
after completing the first check. Pass the nonsecret values independently.

```bash
git merge-base --is-ancestor "$RELEASE_COMMIT" origin/development/v1
./scripts/prepare:cameraagent-profiling package --commit "$RELEASE_COMMIT" \
  --operator-dir "$PACKAGE_CHECKS" --release-dir "$RELEASE_DIR" --platform "$ARCH" --output "$KIT" \
  --expect-checksums-sha256 "$BUILDER_SUMS_SHA256" --owner-build-ref "$APPROVAL"
```

The Wave 4 verifier checks every package file. The kit's `build.json`
records only the comparison time and original receipt digest. Regenerate
older kits. The native installer must still validate the OCI contents.
Check the generated full Mono16 and
RGGB16 profiles, seed 2025, centered acquisition, 20 s MinimumStartInterval,
250 ms exposure, gain zero, advancing sky and identical scene/preview graph.
These full profiles differ from the small smoke profile and fixed-epoch
in-process tests. Use per-capture producer checksums for advancing time.

Review the complete plan, identities, limits and file hashes. Retain
`planSha256` with the operator outside the kit and packet. On the second
check retrieve that trusted value for `PLAN_SHA256` and compare it to
the actual plan. Use the same original receipt and a fresh `rehearse`
comparison in `USE_CHECKS`. Set `CAMERA` to the authorized W1 or W2.
Before creating any network or receiver run

```bash
./scripts/prepare:cameraagent-profiling check-use --operator-dir "$USE_CHECKS" \
  --camera "$CAMERA" --kit "$KIT" --plan-sha256 "$PLAN_SHA256" --release-dir "$RELEASE_DIR"
```

A match leaves qualification incomplete. Stop if inputs or authorization
change, including during staging. Keep the approved input directories
private, dedicated to this run and unchanged. Keep the original check
through first resume. A new decision or receipt requires a fresh attempt
after cleanup and both external checks. Offline worksheet generation and
retrospective arithmetic screening neither require nor grant permission.

The opt-in driver repeats the comparison before creating state, then
rechecks the actual private release copy against the same plan and trusted
receipt after staging. It compares the extracted catalog to the verified
archive. Budget for reading the full assets again within the existing
900 s rehearsal deadline. Immediately before calling the installer, and
again at held setup, start, activation, operator writes, named-rig restart
and first resume, it rereads the operator comparison, receipt and kit,
checks local ancestry and checks the clock. The original exclusive expiry
and 900-second age limit both apply. It checks directory entries and file
identities, sizes, modes and change times against the verified snapshots
to detect intervening changes without rehashing the large archives at
every step.

Fixture setup and activation consume the same verified camera bytes.
After setup the installed file must match those bytes exactly. While
stopped, the driver requires the exact 34 KeyPerFile entries generated
for a fresh, post-bootstrap Silo install with in-process replay. It pins
the files by identity and metadata without recording their contents. Only
eight additions are allowed for profiling and logging, OTLP transport,
export interval and resource identity. Before start, activation, operator
writes, restart and first resume it checks the inventory, the selected
configuration path and all eight values. Extra settings, case aliases,
per-signal endpoints and TLS overrides fail the run. Stop and reconcile a
different installer layout before proceeding.

These are local checks at specific boundaries. They cannot prevent a race
between the last check and a file open or external action, interrupt an
already issued operation on revocation, or detect a change withheld from
the operator. Require exclusive trusted control of the checkout, files,
clock and daemon throughout. Continue monitoring actual authorization and
stop the run if it changes, including after first resume.

### Disposable receiver and installation

Stage a **fresh** isolated Collector for each invocation. The operator supplies a
unique DNS suffix with a chain already trusted by the package, a matching
certificate and owner-only key. The container name is the TLS name on its
own internal bridge. No insecure certificate override. On a reserved host,
with Docker pointed at the same local socket as the qualifier, run in Bash
with `set -euo pipefail` and `umask 077`. The image and config must match
the independently retained plan. Keep the key outside the kit.
Use a reserved unused private IPv4 subnet (`LAB_SUBNET`) and distinct
free addresses in it (`RECEIVER_IP` and `APP_IP`). Keep shell tracing off.
Use a new random probe value on every run.
It correlates the two endpoints within this private network and supplies
no authentication. Neither endpoint should send any instance ID as a label.

```bash
[[ "$LOCAL_SOCKET" = /* && -S "$LOCAL_SOCKET" && ! -L "$LOCAL_SOCKET" ]] || exit 2
unset DOCKER_CONTEXT DOCKER_TLS_VERIFY DOCKER_CERT_PATH
export DOCKER_HOST="unix://$LOCAL_SOCKET"
[[ "$(sha256sum < "$KIT/plan.json" | cut -d' ' -f1)" = "$PLAN_SHA256" ]] || exit 2
[[ "$(sha256sum < "$KIT/collector.yaml" | cut -d' ' -f1)" = "$(jq -er '.files["collector.yaml"]' "$KIT/plan.json")" ]] || exit 2
nonce=$(python3 -c 'import uuid; print(uuid.uuid4().hex)')
name="hvo244-$nonce.$LAB_DNS_SUFFIX"
network=$(docker network create --internal --subnet "$LAB_SUBNET" "hvo244-$nonce")
receiver=
cleanup_collector() {
  if [[ -n "$receiver" ]]; then docker container rm --force "$receiver"; fi
  docker network rm "$network"
}
trap cleanup_collector EXIT
receiver=$(docker run --detach --pull never --name "$name" --network "$network" \
  --ip "$RECEIVER_IP" -e "HVO244_PEER=$APP_IP" -e "HVO244_CAMERA=$CAMERA" \
  -e "HVO244_PROBE=$(python3 -c 'import uuid; print(uuid.uuid4().hex)')" \
  --label io.hvo.profiling=244-disposable --user "$(id -u):$(id -g)" \
  --cap-drop ALL --security-opt no-new-privileges --read-only --pids-limit 64 \
  --cpus 0.5 --memory 192m --log-driver none \
  -v "$TLS_DIR/tls.crt:/run/collector/tls.crt:ro" -v "$TLS_DIR/tls.key:/run/collector/tls.key:ro" \
  -v "$KIT/collector.yaml:/config.yaml:ro" "$(jq -er .collector "$KIT/plan.json")" --config=/config.yaml)
./scripts/rehearse:installed-profiling --disposable-install --camera "$CAMERA" \
  --operator-dir "$USE_CHECKS" \
  --kit "$KIT" --plan-sha256 "$PLAN_SHA256" --release-dir "$RELEASE_DIR" \
  --collector-id "$receiver" --docker-socket "$LOCAL_SOCKET" \
  --root "$WORK/$nonce" --output "$EVIDENCE/$nonce"
```

Use `CAMERA=W1` or `W2`. The [driver](../../scripts/lib/installed_profiling_rehearsal.py)
uses the [installed qualifier](../../scripts/lib/cameraagent_silo_qualification.py)
for a new UUID, private product root, versioned store, writer fence,
loopback port, held first boot, authenticated rig activation and first resume.
It checks the checksum again before install, stages KeyPerFile settings
while stopped, connects only the app to the dedicated receiver network,
and leaves Silo private with `MINIO_FS_OSYNC=on`. Require native image
digests, matching fixture SHA, non-root UID, read-only root and no added
capabilities. Verify ingress and scrape authorization separately.

Before activation, the driver stages the HTTPS endpoint, HTTP/protobuf
protocol, 30 s interval, fixed service name `hvo-camera`, bounded
`hvo.profile` (W1 or W2) and a one-use `x-hvo-probe` header in KeyPerFile.
Require the expected singleton instance on the reserved peer IP and the
same app and Collector start times throughout. The Collector checks
transport peer and probe, service, profile, scope and the two cumulative
integer sums from [RawIngressTelemetry](../../src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/RawIngressTelemetry.cs)
with `root=primary`. It drops identifying fields before deriving values,
timestamps and matching-point counts. Never use the receiver-wide count
at port 8888 to identify an agent or infer log or trace delivery.

Within 65 s, record the first positive export of
`camera_agent.ingress.committed` and `camera_agent.ingress.committed.bytes`
and the matching committed journal cursor, sequence and observation time.
Require a fresh, complete export every 15–35 s, one of each point, unchanged
counter start times, no gaps, and agreement with every journal boundary.
In the next 240 s require **six new contiguous captures** starting after
that observation, six exact raw/preview readbacks, healthy storage and a
counter increase of six and 28,250,112 W1 or 77,276,160 W2 bytes. Reject
loss, restarts, duplicate or conflicting series, clock skew, stale samples
and ambiguous boundaries, including an export overtaking exact reads.
An inconclusive run needs a fresh installation. The observer sees only
this bounded interval. It assumes a trusted local daemon and bridge and
cannot authenticate a hostile host or attest the installed TLS path offline.

The 900 s command deadline covers preflight through observation. SIGINT,
SIGHUP, SIGTERM and the deadline interrupt readiness and health retries.
Each subprocess budget covers launch and communication. A stop during
launch interrupts the exec handshake. The driver signals the process
group and uses the pidfd to signal a live leader directly. It observes the
exit status with `waitid(WNOWAIT)`, which leaves the leader unreaped so
its group can still be signaled safely, even if the leader had already
exited. The driver reaps the leader, records its status and closes the
pidfd before teardown. The main-thread command guard defers stop and
deadline handlers during PID registration and finalization. The exec
handshake and communication can deliver a stop immediately. If a handler
raises, later deliveries wait until child cleanup finishes. Handler
restoration allows up to three interruptions per handler. If a wrapper
remains installed beyond that bound, it forwards later deliveries to the
original handler, and the next command restores that original handler.
While the CLI handlers are installed, a stop during root creation lets
the driver finish binding the directory identity. With a bound identity
the driver attempts teardown once, even if the first stop arrives as
teardown begins. Further stops leave the scrub running. Docker cleanup
has a separate 120 s command budget. An unknown or replaced root must
remain untouched.

Check the exit status, private JSONL and independent resource inventory.
A failed scrub or record write never triggers a second teardown. A late
stop can return failure after the ledger closes, with no abort record.
Earlier observations or a cleanup record alone cannot establish success.
After a kill, ambiguous cleanup, missing record or missing counter,
reconcile by invocation ID before retry.

After **each invocation**, including failures, retire its receiver and
bridge, revoke its grants, discard the probe and remove temporary key
copies and mounts. Confirm no instance resources remain. Keep the test
key under owner control outside the kit and evidence. Destroy it at
the end of the approved disposable lab window or sooner on revocation.
Each invocation still needs independent approval, a fresh receiver, a
matching certificate and normal package trust.
**No overhead percentile, outage clearance or physical approval follows
from these six.**

## Phase 3 — smallest meaningful installed comparisons

This section is a **reserved operator protocol**, separate from the six-pair
driver. No unattended matrix or fault injection. Freeze the operator's driver,
ordered plan, input and graph digests, exact image index/child/config, catalog,
kernel, architecture, runtime/libc/GC, quota, storage media, temperature limits,
time sync, observer and scraper versions, request rates, deadlines, safe
capacities and drain budgets before opening a measurement window. Require
readable cgroup v2, process I/O and pressure counters. Missing controls,
unsupported fixture loading or insufficient timing resolution block the
affected result. Do not change production code to manufacture an observation.

One row of the table is the smallest independently reportable block.
Use five fresh trials each of Disabled, Baseline and Enabled plus five paired
Baseline controls without the extra resource observer. The plan orders
the arms so every arm occupies each position once before the last round.
Use the trial ID for a new installation and isolated state. Reuse the
rehearsal's held configuration and activation procedure per trial. Set
`Telemetry__ProductionProfiling` to the arm (Baseline for ObserverOff)
and keep `Logging__LogLevel__HVO.SkyMonitor.CameraAgent.Common` fixed.
Information is the shipped default. A separately approved `--log-level Warning`
kit is a distinct comparison. Preserve the Information disposition.
Do not reuse the same process, store, cache, credentials or pending work
across trials. Verify identical starting counts and input snapshot semantics.

| Block | Work per trial after five camera warm-ups | Scheduled time for 20 trials | Raw bytes per trial including warm-ups |
| --- | --- | ---: | ---: |
| W1 | 30 Mono16, 1936 × 1216 | 3 h 53 m 20 s | 164,792,320 |
| W2 | 30 Bayer RGGB16, 3096 × 2080 | 3 h 53 m 20 s | 450,777,600 |
| W3MP | 10,000 durable metadata records plus 100 W2 payloads (1,287,936,000 measured raw bytes) | 11 h 40 m | 1,352,332,800 |
| W4-1, W4-4, W4-8 | Per level, 20 warm-up and 200 measured requests alongside 30 measured W2 captures | 3 h 53 m 20 s each | 450,777,600 each |

W1 and W2 together need 40 trials, 1,200 measured captures and 7 h 46 m
40 s scheduled. For the shown topology the full set is 120 trials, 5,600
captures including warm-ups, 66,404,710,400 cumulative raw bytes and 31 h
6 m 40 s per platform. These are **estimates**, excluding preparation,
derivatives, verification, recovery, repeats and all fault windows. Reserve
one trial at a time. Add at least 510 s of stimulus per W1/W2 Enabled
trial plus recovery. Do not schedule a long campaign under this assignment.

- W3M needs an approved, hashed same-build metadata fixture with distinct
  references and no duplicate payloads. Count scan, stable pagination,
  claim, restart rediscovery, completion and drain separately. Hold the same
  fixture for W3P, freeze arrival and recovery rate, verify payloads and
  queue convergence. Use the [durable lane workload](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Distribution/DurableCaptureDistributionPerformanceTests.cs)
  as the scale and invariant reference. Its #257 test inserts rows directly
  and pins an older W2 profile digest. The [#63 transient test](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/TransientWorkerAcceptancePerformanceTests.cs)
  measures discovery of 10,000 pending records with placeholder manifests.
  The [#247 reservation test](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Transients/Issue247TransientCandidateReservationPerformanceTests.cs)
  mixes 100 real payloads with 9,900 missing-evidence rows and has stale
  raw and lane SQL assertions. The [archive seeder](../../scripts/silo-qualification-seed.cs)
  creates 384 payloads. None supplies a supported installed metadata loader.
  Keep W3MP incomplete until an approved loader can reproduce the starting
  state and evidence above. No direct edits to installation databases.
- W4 applies to simultaneous UI, SQLite readers or Silo retrieval.
  Use [restore_selection](../../scripts/lib/cameraagent_silo_qualification.py)
  with the same verified W2 capture, raw role and local-only reads. Count
  a full plan/batch/readback as one request. Fix the mix and schedule 200
  operations in 600 s in bursts of 1, 4 or 8 every 3, 12 or 24 s respectively
  with separate clients. Record overlap, service times, cache hits, misses,
  bytes and deadlines. Supply timings in burst order. Use one maximum per
  burst for tail analysis. At concurrency 8 the 25 bursts support a median
  and worst case only. At 1 and 4 confirm independence of the 200 and 50
  bursts before interpreting p95. If the topology excludes contention, record the
  approved reason and scope. A failed level cannot become inapplicable.
- Sample CPU time, RSS, post-GC LOH, allocations, GC counts/pauses, quota,
  OOM, PSI, disk and network bytes, write/sync counts, capture, ingress,
  processing, required-lane depth/bytes/oldest/retry/quarantine and drain.
  Account for Collector CPU, RSS and receiver transport separately. Use
  monotonic intervals and trusted UTC correlation. Keep equal external
  instrumentation in all primary arms. Use the runbook's 5–60 s bounded
  helper in matched windows with an uninstrumented control. Record gaps.
  A missing LOH or allocation witness is unknown. Never extrapolate across
  gaps or treat an absent counter as an observed zero.
- For each scheduled operation join the request, observed exposure start,
  acquisition completion and durable standard-lane acknowledgement to
  the same sequence and output lineage. Use request to exposure start and
  acquisition completion to acknowledgement as in
  [TelemetryWorkload](../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/Telemetry/TelemetryWorkload.cs).
  Cadence jitter, simulated sky time, histogram buckets and millisecond
  journal timestamps cannot resolve microsecond request latency.
  [RawCaptureDescriptorFactory](../../src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/RawCaptureDescriptorFactory.cs)
  truncates exposure times to milliseconds. VirtualSky can stage a scene
  after readout. [SqliteCaptureLaneStore](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Distribution/SqliteCaptureLaneStore.cs)
  sets completion time before committing. Obtain a validated per-sequence
  observer of actual call, exposure, return and post-commit acknowledgement
  in every arm, including Disabled, before using this screen. Log every
  aborted or invalid attempt. Verify *all* committed raw and preview bytes
  against exact reopened versions and producer SHA-256, with manifest,
  segment, dependencies and sequence checks. Hold expiry through verification.
  No lost, duplicated, mismatched or unaccounted outputs.
- Report median and nearest-rank p95 on each independent post-warm-up population with
  at least 30 observations, then min/median/max across five trials. Report
  worst observed values instead of p99. For short fault or checkpoint
  windows report count, range and worst only. Report noise and observer
  cost. Relative to Baseline, Enabled may add at most 5% CPU/capture,
  allocation rate and start/publication p95, keep at least 95% throughput,
  and add at most max(5%, 4 MiB) each for RSS and LOH. Also report Baseline
  vs Disabled and Baseline vs ObserverOff. No unexplained regression,
  growing backlog, missed schedule, terminal work, headroom breach or OOM.
  Collector per-agent ceiling 0.05 core and 128 MiB RSS, independent of
  container hard limits. Reject or narrow failures. Baseline needs its own
  acceptable evidence before retention on this profile.

## Independent failure windows

At 20 s cadence expect 0.05 captures/s, about 0.2 Silo readiness events/s
at idle, plus per-output file and journal events. Declare retry and UI
rates and count actuals. Use 30 s Read-authorized HTTPS scrapes, 5 s
timeout, no redirects, 401/403 without the key, 404 in Disabled. Check
the [bounded dimensions and buckets](../runbooks/cameraagent-production-profiling.md#collection-policy),
512 streams per reader, 64 labeled points per stream, actual overflow,
redaction and 1% parent-based roots. Record OTLP interval
15–30 s, 5 s timeout, trace queue/batch at most 2,048/512, independent
log sink pressure and failed metric intervals. Never force sampling.

Plan for about 4,000 samples per CameraAgent scrape in steady state. The
[full-feature incident estimate](../validation/cameraagent-telemetry-overhead-244.md#prometheus-sample-budget)
is 13,052 samples, leaving 2,948 below the 16,000-sample limit. Record
actual counts and uncompressed body sizes separately.

The [offline screen](../../scripts/lib/installed_profiling.py#L261-L266)
flags `scrapeSamples > 16000` or `scrapeBytes > 4000000`. A body of exactly
4,000,000 bytes meets the [worksheet limit](../../scripts/lib/installed_profiling.py#L32).
The [scraper configuration](../../deploy/observability/cameraagent/prometheus.yml#L17-L18)
uses `4MB`. In [upstream Prometheus 2.45.3](../runbooks/cameraagent-production-profiling.md#collection-policy)
the scrape fails at **4,194,304 uncompressed bytes or more**, including
gzip responses after decompression. Verify the deployed build separately.

After the reachable measurement in each W1/W2 Enabled trial, run isolated
windows on the same process/providers. Restore to measured steady state
between faults. Record actual monotonic durations including restoration
latency, allowing at most five seconds of actuation margin. Start only
with verified ownership, available reserves and an independent restore
watchdog. Abort and restore immediately on missed admission, publication
deadline, unexpected identity, OOM, thermal, device or reserve violation.
Keep the failed and partial packet. Never use host firewall or power changes.

1. **Collector.** Confirm receipt of real metrics, logs and sampled spans.
   Stop only the dedicated listener for 120 s, restore and independently
   confirm refusal ended. Separately hold HTTP acknowledgements for 120 s
   with a bounded test proxy on the same trusted route. Verify requests
   actually reached the hold. Keep scraping throughout. For each fault
   require at least three durable acknowledgements, one verified preview,
   a missed export, and bounded resource use. Record accepted, refused,
   failed and retried sends. Observe local SDK `otel.sdk.processor.span.processed`
   with `error.type=queue_full` in matched, active 5–60 s windows during and
   after each fault. Backend counts cannot establish local drops.
   Require two fresh metric exports within 65 s, fresh post-recovery
   sampled span and queue recovery within 300 s, zero further local drops.
   Insufficient sampled activity is incomplete. No flush or restart.
2. **Scrape.** Keep the same target enrolled. Confirm an authorized scrape
   (`up=1`) and an inactive [availability alert](../runbooks/cameraagent-production-profiling.md#collection-policy).
   Observe the actual offsets of [scrapes and rule evaluations](../../deploy/observability/cameraagent/prometheus.yml#L1-L4).
   The two-minute hold starts at the first evaluation that sees `up=0`.
   An absent series cannot establish a failed scrape. Choose a start just
   before a scrape that leaves time for the failure to register, the hold
   to elapse and the alert to fire before restoration. If no such window
   is available, mark the drill incomplete.

   Withhold only the private scraper's access for 150 s. Keep OTLP active
   and the independent restore watchdog armed. Restore on schedule with
   at most 5 s total actuation margin including restoration. Never extend
   the outage to wait for an alert. Abort and restore immediately on any
   violation listed above.

   Record timestamps for the denial, first failed scrape, first evaluation
   seeing `up=0`, and actual firing of `CameraAgentMetricsUnavailable`
   **before restoration** for that target.
   Then record when access was restored, when an authorized scrape succeeded
   (`up=1`) and when the alert cleared. Require this full sequence for
   `alertAndRecovery`. Independently record fresh OTLP receipts throughout
   for `pushContinued`. Any missed, late or ambiguous observation, including
   firing after restoration, leaves the drill incomplete. Retain failed
   and partial evidence.
3. **Silo.** With the Collector healthy, verify the disposable Silo ID,
   mounts and writer, then gracefully stop only that service for 60 s.
   Use the qualifier's `last_committed_admission`, `spooled_admission`,
   `verify_capture_continuity` and `verify_publication` witnesses.
   Require a fresh committed unpublished spool item, degraded readiness,
   reserve preservation, restored readiness, fresh publication and complete
   drain within the declared budget (600 s maximum). Separately bound a
   60 s local read burst to 20 verified raw reads from that trial (94,167,040
   W1 or 257,587,200 W2 payload bytes). Correlate device and cgroup I/O, SQLite busy/locked/checkpoint
   outcomes and required-lane pressure. Do not infer readiness from /alive.

## Private evidence and decision

Predeclare immutable inputs, site limits, invalidation rules and identity
checks with the owner. In an owner-only 0700 directory use 0600 files,
no links, 8 MiB per summary. Keep raw diagnostic data on separate private
quota storage with 1 MiB helper and 64 MiB attribution caps. Delete raw
logs, traces and incident bundles within seven days unless an incident
hold specifies a new expiry. Keep aggregate metrics for 15 days. Revoke
temporary access, remove tool processes, sockets and mounts and verify
healthy baseline capture after the drill. Never publish addresses, keys,
paths, SQL, identifiers, raw pixels or credentials.

One block per packet. Seal UTF-8 JSON objects, preserving hashes outside
the packet. `index.json` contains `planSha256`, `block` and `artifacts`,
a map of the following role names to lowercase SHA-256 of `<role>.json`.
The kit supplies the eighth role, the workload manifest.

| Role | Recorded fields and supporting evidence |
| --- | --- |
| preflight | `package` must match the plan, backed by the running image and installer checks. Include host, quotas, fixture, trial and process bindings. |
| measurements | `trials` in plan order. Each has `id, arm, seconds, cpuMs, startMs, publicationMs, verified, misses, lost, duplicates, mismatches, terminalWork, oom, reserveBreaches, drainSeconds, collectorCores, collectorRssBytes, scrapeSamples, scrapeBytes`. Timing arrays contain measured operations only. Use measured interval seconds for throughput, total CPU ms, peak resource and scrape values. Add `allocatedBytes, rssBytes, lohBytes` except ObserverOff, `drainedMetadata` for W3MP and `requestMs` for W4. Keep the backing measurements and excluded attempts. |
| integrity | Sequences, acknowledgement, hash comparisons, version lineage, terminal state and failure reconciliation. |
| collector | W1/W2 `windows` keyed by Enabled trial ID, each with `stopped` and `stalled` containing `seconds, acks, previews, missedExports, freshMetrics65s, freshSpans300s, drainSeconds, observedDrops, dropsAfterRecovery, unchangedProcess, independentScrape`, plus `heldRequests` for the stall. Include `scrapeLost` with `seconds, alertAndRecovery, pushContinued`. Record activity and observation coverage. |
| silo | W1/W2 `windows` keyed by Enabled trial ID with `seconds, spooled, drainSeconds, degradedThenReady, exactReadback, burstSeconds`. Include pressure and checkpoint timelines. For other blocks use both dependency files for their actual healthy observations. |
| escalation | Observer cost, permission boundaries, identity, tool scope, termination, hashes, expiry and return to baseline. |
| paging | Actual signal mapping, baselines, shadow evaluation, owner disposition and routing tests. |

```bash
./scripts/prepare:cameraagent-profiling screen --kit "$KIT" --plan-sha256 "$PLAN_SHA256" \
  --packet "$PACKET" --index-sha256 "$INDEX_SHA256"
```

Exit 2 rejects invalid input, 1 flags a measured screen failure, 0 means
only that the numeric screen found no violation. **No code path grants
qualification.** Review raw witness coverage, actual configuration, timing,
outages, retention and sign-off independently. An observed failure remains
a failure when other evidence is missing. Missing evidence alone stays
incomplete. Keep #244 open pending accepted installed evidence or explicit
owner deferral.

Until site evidence is accepted, keep only the shipped availability,
ingress and OOM rules (enroll the independent OOM source first). Shadow
candidate warning/page thresholds against accepted same-load baselines.
For example test 1.25×/1.5× latency p95 with ≥30 samples, 50%/80% of safe
queue bytes, oldest age 3/6 cadences and immediate hard-reserve action.
Require measured support for each threshold and its bucket resolution.
Test quiet, warning, page, stale or absent input, recovery, five healthy
minutes before clear, grouping and 15-minute repeat cooldown. Check
Prometheus fixtures with `promtool test rules cameraagent.rules.test.yml`
from `deploy/observability/cameraagent` and shadow routing in isolation.
No real notification or paging activation without separate approval.
