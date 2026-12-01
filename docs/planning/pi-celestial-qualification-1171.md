# Raspberry Pi 5 celestial-pipeline qualification for #1171

**Status: Unactivated hardware-qualification preparation (`#1171` remains open for physical Raspberry Pi 5 execution until hardware window authorization).**

[#1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171) is the
compute campaign under [#1166](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166).
The October 6, 2026 operator acceleration clarification (19:18 UTC) requires a
complete supported CPU-only correctness and performance baseline. GPU/compute
qualification is conditional on the actual target and an available candidate.
Use VirtualSky and immutable raw/reference fixtures throughout. This campaign supplies target
evidence independently of camera/optics qualification, #381 ARM64 CI, and
#520 virtual acceptance. It uses #1170's checked-in workload and evidence
method. #1170 remains open. A supported target claim requires the accepted
comparable workload and reviewed implementation for that claim.

## Authorize and pin the target

Have the operator select the Pi 5, confirm the isolated test window and runner
reservation, and approve workload and cleanup limits before execution. Use the
Pi for bounded native tests. Prepare the application and harness artifacts in
Release on a development host with the [pinned SDK](../../global.json), target
`linux-arm64`, and record the source revision, runtime and artifact or image
digests. Stage the same immutable artifacts for correctness and measurement
in run-specific scratch. Driver, firmware, kernel and live-state changes each
require their own authorization.

Freeze a manifest for each compared profile before measurement. Include:

- Model and board revision, RAM and CPU features, 64-bit OS/kernel/libc,
  deployed runtime or image, storage device/mount/filesystem, cgroup limits,
  power supply, cooling, ambient temperature, governor/frequency and competing
  load. Verify the current envelope using the earlier
  [Pi/NVMe evidence](../validation/cameraagent-arm64.md) as a starting point.
- Application and harness artifact digests, accepted #1170 manifest hash and
  cell names, rig, graph, profile and settings hashes, immutable raw/reference
  payload and calibration hashes, scene UTC/seed and catalog snapshot checksum.
  Include the orbital snapshot and limits when claiming #1395 cadence.
- Recorded backend, implementation and options, numerical contract, arm order,
  cache state, warm-up, sample count, arrival rate, overlap with presentation,
  product and storage work, starting backlog, duration, resource limits and
  stop conditions. Pin thresholds for throughput, tails, I/O, steady memory
  drift, backlog and drain before the first trial. Compare target results with
  host-side evidence for matching profiles, with the target's own CPU run as
  the A/B control.

## Establish the native CPU path

Run with the CPU implementation selected and optional GPU runtimes absent or
unselected. Prove startup and all required CPU workloads without loading a GPU
library. Record the actual loaded dependency or executable, inclusion reason,
version, SHA-256, RID/ELF architecture, libc and transitive dependencies, and
loader/exports/ABI evidence with a working target canary.

| Dependency or facility | On-target canary |
| --- | --- |
| SkiaSharp native asset and codecs | Encode/decode JPEG and PNG and verify real presentation output on the selected Linux ARM64 asset. [JPEG codec](../../src/HVO.SkyMonitor.Imaging/JpegImageCodec.cs) |
| SQLite native runtime (`libe_sqlite3`, SQLitePCLRaw) | Read the pinned catalog and exercise the selected durable SQLite path, including writes and WAL operations where used. Verify outputs and reopen state. |
| FFmpeg/ffprobe, when encoding is in scope | Bounded CPU encode plus probe and decode of the produced video. Record codec support and executable dependency closure. Inventory fixed-function support separately from GPU compute. [#1130 encoder runbook](../runbooks/time-lapse-generation.md) |
| ZWO ASI SDK, only if the profile selects the optional adapter | Verify Linux ARM64 loader/exports and libusb ABI without acquisition. The VirtualSky workload has no SDK prerequisite. [SDK provenance](../runbooks/zwo-asi-sdk.md) |
| Candidate native kernels and GPU runtimes | Record source/version/license, loaded dependencies, exports, size/alignment and stride conventions, precision and supported operations. Exercise a representative kernel and verify the output against the CPU contract before timing it. |

Exercise ARM64 filesystem durability and subprocess cancellation at the
applicable managed/native boundaries. A missing required dependency, failed
ABI check or wrong canary output blocks measurement of that path. Cross-publish
and emulation are packaging evidence. Load, execution and performance claims
require the real Pi 5.

## Workloads and measurements

Use the [#1170 manifest](../validation/issue-1170-pipeline-manifest.json),
[composed graph harness](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Issue1170ComposedPipelineEvidenceTests.cs)
and [canonical workloads](performance-validation.md#2-canonical-workloads).
Exercise `W1` 1936 × 1216 Mono16, `W2` 3096 × 2080 RGGB16, `W6` 3552 × 3552
Bayer12-in-16 and the shipped sample control. Run the accepted S1 numerical
control from #1106, S2 steady state, S3 cold startup and S4 saturation/drain.
Keep the manifest's production runtime defaults and label the tiered-compilation
side cell separately. S2 and S4 use five separate trials per cell with five
warm-up and 30 measured operations per trial. Report per-trial and pooled p95
from operation samples. Report the observed maximum when there are too few
samples for a defensible p99. Keep collector trials separate from timing.

The [#1170 runner](../validation/issue-1170-pipeline.sh) builds from a clean
checkout. Use its declared cells and test invocation with prebuilt artifacts on
Pi. First verify the artifact checksums and `HVO_EVIDENCE_REVISION` binding.
An eligible trial requires exactly one executed passing test and the matching
evidence JSON. Retain exact invocations and all outcomes. Summarize compatible
packs with the [#1170 metrics script](../validation/issue-1170-metrics.sh).
Record any target wrapper or manifest variation by hash and qualify comparisons
only across matching conditions.

The #1170 composed harness uses `AddSiloTestInfrastructure(...)` with an
in-memory Silo object store and `payloadSpool: null`. Its `/proc/self/io` deltas
cover only the test process. The #1395 installed cadence run exercises a real
stock Silo container and its storage path.

- Preserve #1170's `capture`, `publish`, `claim`, `handle` and `complete`
  timing boundaries. Attribute raw checksum/durable ingress, lane wait and
  SQLite claim, raw reopen, calibration, combination, preview/annotation,
  projection and product persistence within the composed path. Record
  per-stage and end-to-end wall and CPU time, throughput, allocations/GC/LOH,
  peak RSS and native/device buffers, full-frame copies and peak simultaneous
  frames, filesystem/SQLite I/O, backlog count/bytes/age and drain. Use
  [dataflow and cost attribution](../performance/celestial-pipeline-dataflow.md#composed-path-and-ownership)
  to check where the cost moved.
- Verify deterministic output, stable checksums and ordered source lineage
  where byte-exact output is required. For a reviewed numerical variant, freeze
  its precision/error contract and verify the coverage, flux and mapping
  invariants as well as product identity. Reopen retained products from the
  timed runs. Run separate bounded cancellation, overload and restart cases
  with raw integrity, explicit disposition, queue recovery and one retained
  logical output per execution identity.
- Separate process start through the first usable result, warm service time,
  logical exposure, real readout/buffer arrivals and durable publication. For
  the [#1395 cadence claim](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395),
  use a real five-second arrival workload with the declared composed satellite
  profile and bounded concurrent product work. Time monotonically from each
  actual completed-image buffer to readable, identity-bound raw, prediction and
  complete causal assessment, through durable admission, queueing and local
  publication. Record per-frame slack and misses. Measure centered base
  publication and drawable layers separately from window closure and record
  the actual contributors. #1395 retains integrated adoption and #530 retains
  held-out association accuracy. [Installed Silo timing boundary](../validation/satellite-cadence-1395-installed.md#measurements)

## Target pass/fail matrix

The five-second deadline comes from #1395. The remaining numeric guardrails
below are proposed for planning and need operator confirmation in the manifest.
Use the narrower of the tested envelope and the resulting supported claim.
For sustained resource and cadence evidence, plan at least 30 minutes after
warm-up and sample the target counters at most five seconds apart. Report
unrun or uninstrumented mandatory rows as incomplete evidence.

| Gate | Pass | Fail or withhold acceptance |
| --- | --- | --- |
| Correctness and native ABI | Required canaries, output/checksum or approved numerical bounds, and lineage pass in the same artifact/profile as the timed runs. | A required dependency, invariant, recovery or identity check fails or is missing. |
| Thermal and power | Temperature stays below the approved ceiling (proposed 80 °C, or lower for the target envelope). Peak temperature in the last five minutes is within 2 °C above the previous five minutes. Loaded frequency stays within the declared sustained range. No active or newly latched undervoltage or throttling. | Exceeded limits, continuing heat rise, unresolved frequency decline, new power/throttle events or missing telemetry invalidate the sustained claim. Record initial and final flags and ambient conditions. |
| Memory and full-frame ownership | Total workload memory at peak, including native and accelerator residency without double counting shared buffers, stays within 80% of the declared workload memory ceiling. Maintain host `MemAvailable` of at least the greater of 512 MiB and 10% of RAM. Last two five-minute memory medians stay within the declared drift limit at comparable backlog. Peak simultaneous full frames stay within the manifest limit. | Breached cap/reserve, new OOM events or swap I/O, excess live frames or memory growth beyond the drift limit fail the profile. Retain cgroup peak/events, process RSS and managed/native/device memory observations. |
| Foreground cadence | At five-second arrivals, every required causal result is readable before both the next actual completed image and five seconds from its own buffer arrival. Minimum slack is positive. Centered results meet their own declared budgets. | Any missed, incomplete or unavailable required causal result fails the five-second claim. Report centered misses on their own timeline. |
| Backlog, drain and I/O | Steady completions sustain the declared arrival rate. Pending count/bytes/oldest age stay within their budgets and drain to the declared starting state within the time bound. Storage and SQLite I/O stay within scope and budgets. | Accumulating backlog, exceeded drain or I/O budget, lost raw data or hidden arrival throttling fail the declared workload. |
| Candidate regression | Like-for-like arms pass the #1170 rule and the declared absolute resource and latency limits. Interleave same-host trials and compare the measured spread. | Investigate median latency increase above the greater of 5% and relative baseline trial-median spread, allocation increase above 1%, any full-frame copy increase, peak RSS growth above the greater of 5% of baseline and 32 MiB, or any S4 drain increase. An unexplained regression blocks adoption. |

Record energy only with a valid measurement method. Report energy as N/A when
instrumentation is unavailable. Treat platform limitations and aborted trials
as evidence about the tested envelope and retain their logs.

## Optional acceleration and fallback

Once the CPU baseline is evidenced, inventory the actual Pi compute, ISP,
scaler and codec facilities relevant to a reviewed candidate. A working
capability canary must use the selected device/runtime and exercise the needed
formats, dispatch and synchronization. Enumeration or a desktop GPU result
establishes no Pi speedup. Run backend-specific gates only for an eligible
candidate and explicitly mark any unrun cells.

Compare adjacent CPU and candidate trials on the same Pi under matched
thermal, power, load, input and runtime conditions. Include cold initialization
or compilation, marshalling, transfer bytes and wall time, shared memory,
synchronization/readback, numerical precision and total CPU/device cost. Require
a repeatable end-to-end benefit beyond the predeclared noise band while meeting
the foreground, memory and thermal gates under contention. Report the measured
scene/cell and selected backend/version/options with the result.

| Optional outcome | Disposition |
| --- | --- |
| `unavailable` | The needed target device is absent or inaccessible. Retain CPU and mark the affected cells unrun. |
| `unsupported` | An incompatible/missing required driver for the selected candidate, a failed canary, or a correctness/fault gate rules out the backend. Retain CPU and record the failing evidence. |
| `deferred` | The candidate, window or measurement is pending. Record what remains unrun and keep CPU selected. |
| `no-benefit` | A working backend lacks a repeatable whole-path improvement or misses an adoption resource budget in the declared A/B. Keep CPU selected and report the measured costs. |

These optional outcomes leave the CPU and virtual gates independent. Before
work, bind each attempt to its actual backend/version/settings, numerical
precision and algorithm/recipe identity. Exercise cancellation and backend loss
where a candidate is selected. Preserve the failed or cancelled attempt and
its lineage. Fallback or retry on CPU uses explicit CPU execution and product
identities. Never relabel a selected GPU result as CPU or rewrite retained
checksums, numerical settings or algorithm provenance.

## Evidence handoff

Return hashed manifests, input/output evidence, exact commands and versions,
canary and fault results, raw timing and resource series, and the pass/fail or
unrun disposition per Pi/profile/backend to the development host. Retain the
supported limits and headroom, failed trials and the next action for each
deferred case. End the reservation and clean only the authorized test scratch
after the evidence is verified. Initial result for every target row is **unrun**.
