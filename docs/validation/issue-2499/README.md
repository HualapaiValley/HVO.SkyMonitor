# Local rolling measurement (#2499)

Two questions guide this opt-in baseline. Does the frozen window fetch an
already reconstructed primary again? How much of fresh admission goes to
collecting candidate manifests before choosing the window? No change to a
shipping binary, qualification workload or CI gate is involved.

## Reproduction and quiet-host protocol

Use a clean Linux checkout at the measured revision, pinned SDK 10.0.402,
Python 3.10+, Git, tar and util-linux. Use fresh output names on local
storage. Reserve the host for this work first. Exclude other builds, tests,
containers under load and competing benchmarks for the entire invocation.
The commands below use the two shared locks on the measurement host.

```sh
d=docs/validation/issue-2499
out=TestResults/rolling
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
flock -w 3 -o /tmp/hvo-1170-heavy.lock flock -w 3 -o /tmp/hvo-heavy-gate.lock \
  python3 -B "$d/measure.py" "$out" --trials 3
python3 -B "$d/summarize.py" "$out" --details "$out-detail" > "$out-summary.json"
python3 -B "$d/controls.py" "$out"
```

* The runner exports the selected commit, instruments that temporary copy
  only and builds the CameraAgent tests in Release with warnings as errors.
  Each anchor must match exactly once. The Manual test checks the assembly
  revision and configuration. The original product code, SQLite settings
  and read horizon stay in place.
* After building, measure aggregate non-idle CPU over ten seconds. Abort
  before timing above 15%. Keep the same measure over each complete test
  process, including its children, startup and teardown. It includes I/O
  wait, steal and unrelated load. This is a guard against an already busy
  host, without CPU pinning or a guarantee of isolation from the hypervisor.
  Record all attempts, interruptions and completed cells. Do not drop slow
  samples or combine partial campaigns. Use a new root after a failed run.
* Use one process per cell and trial, one serial operation, five warmups and
  30 timed samples. Reverse cell order on trial two. Retain all three trials
  across both workloads and both publication sizes and all history cells.
  No cache flush, exposure delay, physical camera, network store or outage.
  A smoke subset needs `--trials 1 --cells W1-raw-5 W2-sparse-512` on
  measurement and `--partial` on reduction. Controls need the full matrix.
* For a future comparison add `--against <other-commit>` to measurement
  and use at least five trials. Both exports use the same harness. Odd
  trials run base then other per cell, even trials the reverse. The
  summary's `paired` array gives the signed other-minus-base difference
  for every metric per cell and trial. Require identical verified inputs,
  output and provenance. A change in expected operations requires a reviewed
  update to the trace specification. Treat overlapping trial ranges or
  unexplained tail or memory regressions as inconclusive for timing. Neither
  observed stage time nor a removed byte count predicts a speedup.

### Reading and checking the evidence

The JSON summary includes every trial, raw-file SHA-256 index, ranges,
operational checks and measured bounds. The detail directory contains
`rows.md`, a compact `receipt.jsonl` and one file per process. Each
window lists artifact, digest, stage, frozen position, count per operation
and bytes per event. Use `count × bytesEach` for the corresponding traffic.
Each position is checked separately before reducing to common roles.
A five-source window must read four distinct priors and its primary once
each, in order. `controls.py` mutates only in-memory copies, including a
duplicate prior replacing a different prior with aggregate counts unchanged.

Receipt hashes use SHA-256 on raw files or, for structured data, UTF-8
Python JSON with sorted keys, no whitespace and default ASCII escaping.
The header binds the file index and published rows. Cell records bind
the trial metrics, window traces, ordered provenance, ownership or WAL
observations and individual process files. A retained run can be checked
with `--check <report.md>` on the summary command and a fresh detail path.
New runs should reproduce identities and invariants. Timing and file digests
vary. To check the original tables against the retained R0 inputs use

```sh
r0=3d0add523189b90b7b081abad049bd2407bd0e96
git show "$r0:$d/README.md" > "$out-r0.md"
python3 -B "$d/summarize.py" TestResults/issue-2499/trials --legacy \
  --details "$out-r0-detail" --check "$out-r0.md" > "$out-r0-summary.json"
python3 -B "$d/controls.py" TestResults/issue-2499/trials --legacy
python3 -B "$d/summarize.py" TestResults/issue-2499/pair-check --partial --legacy \
  --details "$out-pair-detail" > "$out-pair-summary.json"
```

R0 measured `5762dd63e27b18e5b68bff2cfae7b2d240f11a00`. It had no
per-restore WAL evidence, ownership snapshots or callback counters. Its
history totals are superseded. The two-cell pair only exercises the
comparator. R0 files lack embedded trial and arm fields. Their names and
environment supply those fields. Never pool them with a new run.

## Fixtures and scope

Use the [#93 pixel formulas](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/93#issuecomment-4965627232)
and [correction](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/93#issuecomment-4966523875).
W1 is 1936 × 1216 Mono16 (4,708,352 B), W2 is 3096 × 2080 RGGB16
(12,879,360 B, black 64, 14-bit wrap). Both are packed little-endian,
seed 2025, 20 s exposures. Five payloads cycle through offsets 0, 113, 226,
339 and 452 before masking. Fixture generation is outside the timers.

* #93's recipe workload used fixed source IDs, one-second timestamp
  offsets from 2025-01-15 08:00 UTC, a synthetic compatibility identity
  and variant `mean-5`. Its manifest specifies gain 150, SDK 10.0.100
  and server GC. Here the Test module uses gain 1, −10 °C, 25 s cadence
  from 2026-02-01 03:00 UTC, capture-derived IDs, actual graph identity
  and variant `rolling-mean`. Persisted time uses a fixed clock one hour
  later. W1/W2 use 5.86/2.4 μm pitch and keep the 64 × 48 lineage fixture's
  equidistant optics (center 32,24, radius 23, zero orientation). No
  projection or rendering is executed. These metadata differences do not
  enter pixel generation.
* This is a warm comparison on workstation GC. It includes one-input
  publication, rotating five-input windows and W3M-style metadata histories
  in addition to the five-input arithmetic. It covers no cold-start recipe
  campaign, installer, #244 profiling or #1171 hardware qualification.
* Publication is measured only on settled live same-gain trailing
  `$raw → RollingCombination`. Calibrated predecessors resolve derived
  outputs in the attempt. Centered raw windows can share the primary and
  frozen-input paths while requiring both sides. Replay uses archived
  evidence without live staging fallback and can also share those reads
  (`FrameProcessingWorker.cs:418–431,776`). Mixed gain can add a first-freeze
  read and calibration masters (`NormalizationPlanFreezer.cs:68`). None
  of those paths has a measured count here.

## Timing and verification

**Publication** starts at `AcceptAsync`, settles raw admission, claims the
standard lane, executes the handler, publishes and completes the lease
before another admission. Local SQLite, staging and Silo spool files feed
the in-memory versioned `SiloTestStore`. Repeated content exercises existing
object verification. Apart from the timer, check committed input positions,
descriptor and payload hashes, algorithm, integration, ordered source IDs,
graph, recipe and output identities. For every timed output compare all
bytes against the current raw or an independent scalar truncating mean,
and Silo evidence against journal bytes. Index 5 uses offsets 113, 226, 339,
452, 0 at positions −4 through 0. Each later capture rotates that order.

**History** measures one fresh `AcceptAsync` through return, including
post-commit work, with an empty initial queue. The 5, 512 or 10,000 entries
include the incoming capture. Older rows have valid manifests and unique
IDs, without objects. Dense predecessors match. In sparse histories every
fourth predecessor matches, the rest have gain 2. Selection stops at the
first mismatch. Only the new payload is staged. No synthetic history goes
through a lane or startup recovery. The last identity is repeated separately
to exercise keyed binding and conditional retry. Startup includes one
empty-root reconciliation. Neither control is in fresh admission timing.

**WAL isolation.** A pristine in-memory snapshot is copied to the same
journal before each history operation. Keep a non-pooled observer open
and idle during admission to avoid a last-close checkpoint. Outside timing
record frames, backfilled frames and WAL bytes using SQLite 3.53.3
`wal_checkpoint(NOOP)` after restore, after `wal_checkpoint(TRUNCATE)`
and immediately after the timed measurements before verification. Require
a successful truncate result (busy, frames, backfilled all zero) and zero
frames, backfill and bytes at timer entry, including warmups. After admission
require 1–999 frames, zero backfilled and exactly 32 + frames × (page size
+ 24) WAL bytes. The product uses pooled WAL connections, FULL sync and
a 1,000-page auto-checkpoint threshold (`SqliteRawCaptureJournal.cs:2013–2074`).

This excludes outstanding restore frames from timed work. The postcondition
observes net checkpoint progress. It cannot count every checkpoint attempt
or rule out a transient reset. Restore, truncate and verification can affect
cache warmth. Product pools and OS caches persist within each process and
page residency is unknown. The measurement cannot identify a cause for R0
timing differences or isolate all transaction costs.

**Stage boundaries.** Reader time includes executing, stepping and
materializing the actual trailing query. Queried rows count successful
steps, each materializing one manifest. SQLite internal visits are unknown.
Selection includes that interval, parsing, compatibility and projection.
Binding includes the separate keyed lookup. SQLite wait sums the journal's
immediate transaction acquisition samples. Acceptance and lifecycle
semaphore waits are separate. The `refresh` key covers **post-commit
through lane refresh** from immediately before the commit success log to
the return of `RefreshLaneStateAsync` (`RawCaptureIngress.cs:779–796`).
It includes held totals, state and pressure updates, receipt creation,
the fault hook and commit telemetry. Nested intervals must not be added.

**Reduction.** Report the median and range of process wall medians, pooled
nearest-rank p95, operations per summed timed second, mean process CPU and
allocated bytes per operation, total CPU seconds and timed Gen2 collections.
Stage and working-set values are pooled medians except explicit trial
ranges. Peak is the largest process high-water mark. RSS includes setup
and prior verification. Process-wide deltas span async continuations.
The timer includes observation costs in both arms. Counters measure the
synchronous bodies of `Record` and `End` using elapsed time and current-thread
allocated bytes. These partial costs include list and dictionary work.
They omit argument construction, direct field updates, some stopwatch and
accounting costs, and indirect GC and scheduling effects. No subtraction
or claim about uninstrumented performance. Missing stage keys fail validation.

## Full-frame ownership bound

For this serial publication fixture, count logically owned full-frame arrays
of at least F bytes (one payload). Sum even mutually exclusive transients
within one admission, including verification. A new version is conservatively
reserved in both the persistent and temporary terms. This bounds simultaneous
ownership. It does not measure heap residency, collection delay or native RSS.

* **Fixture and store.** Five generated arrays and one scalar oracle live
  for the process. Submissions alias their slot. The history list retains
  descriptors only. Every admission including warmups snapshots all full-size
  versions in the bucket and checks the multiset against cumulative distinct
  raw and mean digests. Both use the Full class and content-addressed key
  (`SiloPublisher.cs:435–436,464`). A new key retains its exact PUT array
  until teardown. Existing keys discard the new array. Warmup means count.
* **Processing.** For g frozen inputs, one primary and g frozen Silo reads
  allocate destinations. Reconstruction and processing artifacts alias them
  (`SiloObjectStore.cs:268–345`, `FrameReconstructor.cs:52–57`,
  `CaptureProcessingPersistence.cs:479–514`). The rolling step copies the
  current frame once and excludes its frozen duplicate by ID. Durable
  history is nonempty, so no window is retained between operations
  (`RollingCombinationCaptureProcessingStep.cs:91,116–140`). The mean adds
  one array plus a row accumulator. The product, derivative and publishing
  stream alias that array (`Linear16ArithmeticMean.cs:58`,
  `BuiltInProcessingRecipes.cs:762–782`, `CameraAgentRecipeExecutionAdapter.cs:226`,
  `SiloArtifactStorage.cs:43,107–112`). Reserve g + 3 until lane completion.
* **Transfers.** Count all 7 + g GET stream clones even though each is
  released on consumption. Each PUT also uses a growing memory stream and
  one exact array (`SiloTestStore.cs:122–140,176`). Count both streams
  at their observed maximum backing capacities C1 and C2. Any replaced
  backing array was smaller than F. File staging, spooling and readback
  verification otherwise use chunks. Outside timing the output check adds
  one GET clone and one destination until comparison, aliasing the oracle
  or slot. Evidence and counters keep only metadata.
* With V retained versions, reserve E = 6 + V + (g + 3) + (7 + g) + 2 + 2
  exact arrays and two stream backings. The bound is E + 2 buffers and
  E × F + C1 + C2 bytes. `validate.py` checks the counters, identities,
  capacities and version set across all 35 admissions before computing it.
  The detail JSON preserves those snapshots. The bound excludes sub-frame
  buffers, metadata, runtime pools, dead arrays awaiting GC and filesystem
  caches. It applies to these successful fixture operations only.
