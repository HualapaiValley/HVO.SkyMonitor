# Local rolling measurement (#2499)

This opt-in comparison supports two independent follow-ups. The
[frozen window](#primary-reads) fetched the reconstructed primary again in
every publication. The [trailing query](#trailing-selection) materialized
512 manifests to parse five or two. Neither finding estimates a speedup.
The [corrected measurements](#corrected-local-results-2026-12-12) include
noise and adverse results. No shipping binary or CI gate changed.

## Reproduction and quiet-host protocol

Use a clean Linux checkout at the measured revision, pinned SDK 10.0.402,
Python 3.12.3, Git, tar and util-linux. Use fresh output names on local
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
Follow [#1170](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1170)
for fixed inputs, separate startup, data movement and end-to-end cost.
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

## Corrected local results, 2026-12-12

Measured `be8da63f25bea719ce2a1f6836a3ee7bd07d36d1` with product tree
unchanged from `e6399c1518b6d03dd89c87430a9bdd6374950239`. The commands
above ran on home-dev-01, Ubuntu 24.04.5, kernel 6.8.0-151-generic, KVM
x86-64, 16 vCPUs (i9-14900K), 24,536,660 KiB RAM, local ext4, Python
3.12.3, SDK 10.0.402, C# 14, Release, .NET 10.0.15, workstation GC.
Non-idle CPU was 0.07% before timing and 7.58–8.67% across individual test
process intervals. All 48 processes passed (1,440 timed operations).
No partial or R0 sample entered these results.

### Primary reads

**Go for a separate duplicate-read investigation.** Every one of the
360 publications consumed the same primary in worker reconstruction and
again as a frozen input. The latter read transferred an extra 4,708,352 B
on W1 or 12,879,360 B on W2 and incurred two verification hashes. The
rolling step then copied the primary once. Every one of the 180 five-input
windows had four distinct priors with one frozen GET each (720 in total).
The one-input product shares its primary's pixel digest with a different
artifact ID. All order, provenance and exact-pixel checks passed. Any
future reuse would need separate pin, revision, lifetime and failure checks.

These are full-frame events per payload in the timed interval. Multiply
each count by the workload size for bytes. GETs include publication
readbacks. Copies exclude reading into destinations, mean computation,
stream growth, metadata and kernel copies. Neither physical disk traffic
nor installed object-store performance is established.

| Payload and stage | Verified GETs | Product hashes | Rolling copies | Stage / spool writes | Fixture PUTs | Fixture hashes | Fixture copies |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Primary, ingress + admission | 3 | 5 | 0 | 2 | 1 | 1 | 5 |
| Primary, worker | 1 | 2 | 0 | 0 | 0 | 0 | 1 |
| Primary, frozen | 1 | 2 | 0 | 0 | 0 | 0 | 1 |
| Each prior, frozen | 1 | 2 | 0 | 0 | 0 | 0 | 1 |
| Primary, rolling step | 0 | 0 | 1 | 0 | 0 | 0 | 0 |
| Output, mean + publication | 3 | 5 | 0 | 1 | 1 | 1 | 5 |

| SHA-256 | Raw slot 0 and one-input at index 5 | Five-input output |
| --- | ---: | ---: |
| W1 | `620361B4ACB9844971CE499D9054F1CC3CC2BBF52848AF1E55F0B6EF2228C7D8` | `FF6FE42038B8FA7A2EC5BA50B4B3D703C7035ACBCFD5F1E9797FC3CDF2FB29B8` |
| W2 | `E830DFEE9D58741376B8021874C06071D41524E3BBF29ECB90C47E9085A4B0EF` | `A53B13601926BD3168D68C2086D48FDD260F2E6285A2DE51F96E12685E735C74` |

| Cell | Ingress ms | Standard lane ms | Frozen primary read + verify ms | Trial median range ms |
| --- | ---: | ---: | ---: | ---: |
| W1 × 1 | 16.84 | 158.19 | 6.02 | 5.63–6.02 |
| W1 × 5 | 16.99 | 182.41 | 5.80 | 5.67–5.89 |
| W2 × 1 | 25.04 | 298.82 | 13.74 | 13.53–14.06 |
| W2 × 5 | 24.54 | 356.83 | 13.35 | 13.11–13.50 |

All 420 publication snapshots (including warmups) satisfied the ownership
bound. One-input storage grew from one through five versions. Five-input
storage grew through 1, 3, 5, 7 and 9 versions including the intermediate
means. Each plateau held through admission 35. Processing, GET clones,
fixture, verification and store terms are defined above. The two PUT
capacities are summed. The final columns are conservative upper bounds on
simultaneously owned buffers and bytes, including the fixture.

| Cell | Store V | Processing | GET clones | PUT capacity B | Buffers ≤ | Bytes ≤ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 × 1 | 5 | 4 | 8 | 16777216 | 29 | 143902720 |
| W1 × 5 | 9 | 8 | 12 | 16777216 | 41 | 200402944 |
| W2 × 1 | 5 | 4 | 8 | 33554432 | 29 | 381297152 |
| W2 × 5 | 9 | 8 | 12 | 33554432 | 41 | 535849472 |

### Trailing selection

**Go for a separate bounded materialization experiment.** At 512 entries
the query materialized about 1.18 MB, leaving 507 dense or 510 sparse
manifests unparsed. Relative to five entries, allocation rose by
1.57–1.58 MB per admission. Selection ranges separated for all four
comparisons. Selection accounted for about 6–10% of the 512-entry median
wall time (ratio of the displayed stage and wall statistics). Total wall
ranges overlapped for W1 sparse and W2 dense. At 10,000 entries, rows
remained capped at 512 and selection medians were lower than at 512,
yet wall medians rose by 3.29–5.56 ms. The selector alone cannot explain
that increase. This supports investigating materialization within the
existing candidate horizon. A shorter horizon or a latency gain is unproven.

D is dense and S is sparse. Rows are both queried and materialized. Bytes
are the combined manifest lengths. Times are in ms. The final column
covers the complete post-commit interval defined above.

| Cell | Rows | Bytes | Parsed | Used | SQLite wait | Accept wait | Lifecycle wait | Binding | Read | Select | Select range | Post-commit through lane refresh |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 D 5 | 5 | 11572 | 5 | 5 | 0.019 | 0.001 | 0.000 | 1.87 | 0.06 | 0.58 | 0.57–0.60 | 0.65 |
| W1 D 512 | 512 | 1176560 | 5 | 5 | 0.020 | 0.001 | 0.000 | 1.86 | 1.92 | 2.47 | 2.37–2.60 | 0.67 |
| W1 D 10000 | 512 | 1177181 | 5 | 5 | 0.020 | 0.001 | 0.000 | 1.76 | 1.82 | 2.02 | 1.91–2.46 | 1.27 |
| W1 S 5 | 5 | 11572 | 2 | 1 | 0.019 | 0.001 | 0.000 | 1.85 | 0.06 | 0.34 | 0.31–0.37 | 0.66 |
| W1 S 512 | 512 | 1176560 | 2 | 1 | 0.019 | 0.001 | 0.000 | 1.85 | 1.86 | 2.13 | 2.10–2.14 | 0.66 |
| W1 S 10000 | 512 | 1177181 | 2 | 1 | 0.019 | 0.001 | 0.000 | 1.77 | 1.63 | 1.81 | 1.79–1.85 | 1.28 |
| W2 D 5 | 5 | 11637 | 5 | 5 | 0.022 | 0.001 | 0.000 | 1.84 | 0.06 | 0.67 | 0.50–0.77 | 0.65 |
| W2 D 512 | 512 | 1183216 | 5 | 5 | 0.026 | 0.001 | 0.000 | 1.89 | 2.04 | 2.62 | 2.47–3.93 | 0.68 |
| W2 D 10000 | 512 | 1183837 | 5 | 5 | 0.021 | 0.001 | 0.000 | 1.75 | 1.71 | 1.96 | 1.75–2.70 | 1.29 |
| W2 S 5 | 5 | 11637 | 2 | 1 | 0.021 | 0.001 | 0.000 | 1.83 | 0.06 | 0.32 | 0.31–0.42 | 0.64 |
| W2 S 512 | 512 | 1183216 | 2 | 1 | 0.022 | 0.001 | 0.000 | 1.90 | 1.86 | 2.13 | 2.04–2.38 | 0.69 |
| W2 S 10000 | 512 | 1183837 | 2 | 1 | 0.021 | 0.001 | 0.000 | 1.73 | 1.71 | 1.87 | 1.71–2.51 | 1.26 |

### Restore observations

The 1,260 observations include warmups. Ranges span all 105 admissions
per cell. Pending is frames minus backfilled **per restore** before the
explicit truncate. Pending count is the number of restores with a positive
difference. All 420 restores at 10,000 entries had large files with zero
pending frames. All 420 at five entries and 408 at 512 had pending frames.
The guarded truncate returned three zeros every time. Immediately before
timing, frames, backfilled frames and WAL length were all zero. Post-timer
frames and bytes agree with 4,096-byte pages throughout. No backfill was
visible at the end of any admission.

| Cell | Resets | Restored frames | Backfilled | Pending | Restored B | Pending count | Pre frames max | Post frames | Post B | Post backfilled max |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 D 5 | 105 | 360–466 | 0–0 | 360–466 | 1483232–1919952 | 105 | 0 | 49–49 | 201912–201912 | 0 |
| W1 D 512 | 105 | 962–1068 | 0–1068 | 0–968 | 3963472–4400192 | 102 | 0 | 49–55 | 201912–226632 | 0 |
| W1 D 10000 | 105 | 12381–12485 | 12381–12485 | 0–0 | 51009752–51438232 | 0 | 0 | 51–61 | 210152–251352 | 0 |
| W1 S 5 | 105 | 356–466 | 0–0 | 356–466 | 1466752–1919952 | 105 | 0 | 45–45 | 185432–185432 | 0 |
| W1 S 512 | 105 | 958–1068 | 0–1068 | 0–961 | 3946992–4400192 | 102 | 0 | 45–48 | 185432–197792 | 0 |
| W1 S 10000 | 105 | 12378–12486 | 12378–12486 | 0–0 | 50997392–51442352 | 0 | 0 | 47–57 | 193672–234872 | 0 |
| W2 D 5 | 105 | 360–466 | 0–0 | 360–466 | 1483232–1919952 | 105 | 0 | 49–49 | 201912–201912 | 0 |
| W2 D 512 | 105 | 963–1069 | 0–1069 | 0–966 | 3967592–4404312 | 102 | 0 | 49–52 | 201912–214272 | 0 |
| W2 D 10000 | 105 | 12380–12484 | 12380–12484 | 0–0 | 51005632–51434112 | 0 | 0 | 51–65 | 210152–267832 | 0 |
| W2 S 5 | 105 | 356–466 | 0–0 | 356–466 | 1466752–1919952 | 105 | 0 | 45–45 | 185432–185432 | 0 |
| W2 S 512 | 105 | 958–1068 | 0–1068 | 0–965 | 3946992–4400192 | 102 | 0 | 45–52 | 185432–214272 | 0 |
| W2 S 10000 | 105 | 12379–12487 | 12379–12487 | 0–0 | 51001512–51446472 | 0 | 0 | 47–57 | 193672–234872 | 0 |

The R0 10,000-entry wall medians (66–75 ms) did not recur here (30–39 ms).
The two campaigns were unpaired and R0's checkpoint state was unobserved.
The results cannot assign that difference to a checkpoint or physical I/O.
Even with a clean WAL, five-entry dense admission remained slower than
five-input publication's admission by 6.34 ms on W1 and 7.31 ms on W2
(pooled medians). Binding itself took 1.87/1.84 ms versus 0.36/0.33 ms.
These are different histories. Publication accumulates 6–35 real records,
settles each item and reuses the live database. History restores four
synthetic predecessors for each fresh capture, with an idle observer.
The remaining gap is unresolved. Neither cache effects nor other statement
costs were isolated, so absolute admission times are fixture-specific.

### Controls and observation costs

Each fresh admission recorded two lock samples, two file flushes, two
directory syncs, zero keyed hits, zero conditional retries and zero
reconciliations. The 36 separate repeats each hit the key and checked
retry once without a trailing query. Initialization included one empty-root
reconciliation per process. Displayed 0.000 waits round to three decimals.
Admission medians are pooled, with ranges of trial medians. Initialization
and retry binding are medians of the three separate observations per cell.
Callback columns are means per timed operation and cover only the probe
bodies described above.

| Cell | Admission ms | Range ms | Initialize ms | Retry binding ms | Calls | Callback ms | Callback B |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 × 1 | 16.84 | 16.32–17.35 | 69.56 | — | 127 | 0.0498 | 9552 |
| W1 × 5 | 16.99 | 15.85–17.33 | 69.37 | — | 147 | 0.0643 | 12144 |
| W1 D 5 | 23.33 | 22.65–24.43 | 70.60 | 1.92 | 8 | 0.0149 | 536 |
| W1 D 512 | 25.62 | 24.85–28.33 | 65.81 | 1.86 | 8 | 0.0174 | 536 |
| W1 D 10000 | 30.82 | 29.96–31.81 | 69.01 | 1.60 | 8 | 0.0151 | 536 |
| W1 S 5 | 23.29 | 22.48–24.75 | 68.81 | 1.65 | 8 | 0.0135 | 536 |
| W1 S 512 | 25.45 | 24.20–26.17 | 66.37 | 1.82 | 8 | 0.0168 | 536 |
| W1 S 10000 | 30.25 | 28.52–31.69 | 66.65 | 1.64 | 8 | 0.0153 | 536 |
| W2 × 1 | 25.04 | 24.04–27.45 | 72.32 | — | 127 | 0.0588 | 9552 |
| W2 × 5 | 24.54 | 23.48–25.90 | 65.02 | — | 147 | 0.0702 | 12144 |
| W2 D 5 | 31.85 | 30.84–34.65 | 64.67 | 1.92 | 8 | 0.0149 | 536 |
| W2 D 512 | 35.95 | 33.54–38.58 | 65.92 | 1.75 | 8 | 0.0197 | 536 |
| W2 D 10000 | 38.99 | 37.99–39.74 | 69.76 | 1.71 | 8 | 0.0160 | 536 |
| W2 S 5 | 30.51 | 29.74–31.95 | 73.19 | 1.78 | 8 | 0.0155 | 536 |
| W2 S 512 | 34.64 | 33.84–35.61 | 65.68 | 1.86 | 8 | 0.0184 | 536 |
| W2 S 10000 | 39.36 | 38.04–41.09 | 65.78 | 1.59 | 8 | 0.0153 | 536 |

### End-to-end comparison and noise

Publication ends at lane completion. History ends after admission through
refresh. The extra interval between the admission reading and the wall
reading includes sampling lock telemetry. CPU shows ms per operation and
summed seconds. RSS and peak use MiB. Gen2 is the sum of timed collections.

| Cell | Median ms | Range ms | p95 ms | Ops/s | CPU ms | CPU s | Allocated B/op | Gen2 | RSS | Peak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 × 1 | 334.55 | 329.13–347.02 | 374.28 | 2.96 | 267.84 | 24.11 | 102989865 | 93 | 581 | 643 |
| W1 × 5 | 360.41 | 342.83–368.42 | 406.18 | 2.77 | 285.35 | 25.68 | 141127710 | 75 | 678 | 764 |
| W1 D 5 | 23.03 | 22.65–24.43 | 31.04 | 40.78 | 19.71 | 1.77 | 787027 | 2 | 267 | 272 |
| W1 D 512 | 25.02 | 24.85–28.33 | 31.12 | 37.84 | 21.67 | 1.95 | 2361061 | 1 | 277 | 287 |
| W1 D 10000 | 30.58 | 29.96–31.81 | 35.80 | 32.01 | 31.94 | 2.87 | 2322828 | 1 | 334 | 348 |
| W1 S 5 | 23.14 | 22.48–24.75 | 31.66 | 40.79 | 18.90 | 1.70 | 726662 | 2 | 267 | 273 |
| W1 S 512 | 26.17 | 24.20–26.17 | 32.76 | 38.01 | 21.08 | 1.90 | 2299487 | 2 | 276 | 281 |
| W1 S 10000 | 29.72 | 28.52–31.69 | 39.74 | 32.36 | 30.25 | 2.72 | 2261292 | 3 | 335 | 344 |
| W2 × 1 | 608.19 | 589.20–616.90 | 674.73 | 1.63 | 380.01 | 34.20 | 250898123 | 91 | 1011 | 1249 |
| W2 × 5 | 643.67 | 635.56–700.81 | 731.51 | 1.52 | 439.74 | 39.58 | 354394025 | 63 | 1500 | 1688 |
| W2 D 5 | 31.34 | 30.84–34.65 | 41.99 | 29.95 | 26.78 | 2.41 | 787180 | 3 | 312 | 317 |
| W2 D 512 | 36.13 | 33.54–38.58 | 43.80 | 27.38 | 31.58 | 2.84 | 2365037 | 3 | 325 | 328 |
| W2 D 10000 | 39.43 | 37.99–39.74 | 45.79 | 25.44 | 37.52 | 3.38 | 2323876 | 1 | 384 | 391 |
| W2 S 5 | 30.96 | 29.75–31.95 | 40.31 | 31.53 | 25.80 | 2.32 | 726504 | 2 | 301 | 315 |
| W2 S 512 | 34.00 | 33.84–35.61 | 46.16 | 28.08 | 30.82 | 2.77 | 2304359 | 3 | 326 | 331 |
| W2 S 10000 | 39.08 | 38.04–41.09 | 49.59 | 24.55 | 37.58 | 3.38 | 2258917 | 3 | 385 | 396 |

Moving from one to five inputs increased publication allocation and p95
and reduced throughput on both workloads. W1 wall median ranges overlapped.
W2 ranges separated. Input count changes the work. These are no basis for
a speedup claim. The original single-trial pair matched identities on
W1 dense 5 and W1 raw 1, with other-minus-base wall medians of −10.38
and −25.20 ms respectively. It exercised the comparator only.

### Evidence and adverse attempts

The [current receipt](evidence.jsonl) and [superseded R0 receipt](legacy-evidence.jsonl)
are compact outputs of the same reducer. For retained files use a fresh
detail path, then compare its receipt byte for byte. For example, after
running the reduction commands with the retained inputs use

```sh
cmp "$d/evidence.jsonl" "$out-detail/receipt.jsonl"
cmp "$d/legacy-evidence.jsonl" "$out-r0-detail/receipt.jsonl"
sha256sum "$d/evidence.jsonl" "$d/legacy-evidence.jsonl"
```

The R0 check reproduced all 40 original rows, including the interval then
labeled Refresh. The corrected report has 72 generated rows. A separate
standard-library calculation checked the 48 files per campaign, 2,208
R0 and 3,312 current summary values, all 20,160 timed transfer events
per campaign and identical source, output, graph and manifest fingerprints
between campaigns. All 14 current rejection controls fired, including
missing stage times, malformed WAL state, lost ownership evidence and the
duplicated prior. Raw process files and logs remain local.

The first R0 export failed with MSB4166 before measurement. The first
correction build on `7d5d24d3a5b0ce4a0a00dab1a140fe860dd71dae` failed
the CA1861 analyzer before any sample. Moving the expected zero triplet to
a private static readonly field kept the assertion intact. The successful
campaign used a fresh export and output directory. The
[original validation record](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2499#issuecomment-7653199065)
retains the two Unit and seven Integration first-pass failures, bounded
isolated reruns, timer risk and separate coverage-profile limitation.
This opt-in evidence makes no installed, Pi or protected-CI qualification
claim.
