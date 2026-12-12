# Local rolling measurement (#2499)

This measures the live, same-gain, trailing `$raw → RollingCombination` path.
It answers two separate questions. Does a second verified read fetch the
primary bytes again? How much of fresh admission goes to collecting candidate
manifests before deciding the window?

Run from the clean repository root on Linux with the pinned SDK, Python 3,
Git, tar and util-linux. Use a quiet local filesystem with room for the export,
build and temporary journals. Each invocation requires a fresh output name.

```sh
python3 docs/validation/issue-2499/measure.py TestResults/rolling
python3 docs/validation/issue-2499/summarize.py TestResults/rolling
```

For a quick check append `--trials 1 --cells W1-raw-5 W2-sparse-512` to the
first command. To compare a later local commit against HEAD, add
`--against <commit> --trials 5`. The same harness builds both exports and
alternates AB/BA within each cell. Use one host and unchanged runtime settings.
The summary refuses missing trials or mismatches in inputs, ordered sources,
raw and output manifest hashes, graph, recipe, output identity or pixels.
Recheck measurement sites if a future edit breaks an anchor.

## Method

* `measure.py` exports the selected Git tree into a new temporary directory.
  Only that copy receives the manual MSTest, the in-process counter and
  `probes.py`'s observation sites. Each edit requires exactly one source match.
  The script builds Release with warnings as errors and verifies the assembly
  revision in each testhost. No product binary in the checkout is instrumented.
* Each cell uses a fresh process and durable root, five warmups and 30 measured
  operations at concurrency one. Trials reverse cell order. The #93 pixel
  formulas use seed 2025, Mono16 1936 × 1216 (W1) and RGGB16 3096 × 2080
  (W2), 20 s logical exposures from 2026-02-01 03:00 UTC every 25 s. Five
  distinct payloads cycle through offsets 0, 113, 226, 339 and 452. Capture
  times determine source IDs. A fixed UTC clock stabilizes persisted timestamps.
  Timing uses the monotonic stopwatch. No renderer, camera, network, exposure
  sleep, external queue, outage or dropped work is involved.
* **Publication** starts at `AcceptAsync`, settles raw admission, claims the
  standard lane and includes actual handler execution, product publication and
  lane completion. SQLite, file staging and the Silo spool use local files.
  The repository's versioned `SiloTestStore` holds objects in memory.
  Its full-frame copies and hashing are explicitly separated. This is a
  warm, content-addressed fixture. Repeated content exercises existing object
  verification. These timings include the fixture and cannot estimate installed
  S3 latency. Outside the timer we compare every published byte against the
  original frame or a scalar truncating mean, verify journal input positions,
  descriptor and payload hashes, integration, ordered contributor IDs, algorithm,
  recipe and output identities, and compare Silo evidence with journal bytes.
* **History** restores a pristine SQLite snapshot before each admission.
  The 5, 512 or 10,000 committed records include the new capture. Older
  rows are W3M-style metadata with valid manifests and unique identities.
  Every fourth predecessor matches gain in sparse cells. The immediately
  previous gain differs, so trailing selection stops there even though older
  matches exist. Only the new payload is staged. The operation ends when
  `AcceptAsync` returns after held totals and lane refresh. No synthetic
  history is submitted for processing or recovery. Setup, snapshot restoration,
  verification and the final same-identity retry are outside that interval.
  Startup initialization includes reconciliation on the empty root.
* Reader time covers executing, stepping and materializing the real query.
  Queried rows are successful reader steps, not SQLite internal visits.
  Selection includes the reader, parsing, compatibility and projection.
  Binding includes the separate artifact-key lookup. Lock time sums the
  journal's existing immediate transaction acquisition samples. Acceptance
  and lifecycle semaphore waits are separate. The retry and initialization
  records expose which branches ran without charging them to fresh selection.
* Report the median and range of per-process medians, pooled nearest-rank
  p95, operations per summed timed second, mean process CPU and allocated
  bytes per operation, timed Gen2 collections and maximum process peak RSS.
  Process-wide allocation and CPU deltas span async continuations. RSS includes
  setup and verification. The workload is serial and closed-loop. Publication
  drains each standard item before the next admission. History isolates one
  admission from an empty queue per restored database.
* For later comparisons, require identical evidence and stable per-identity
  operations. Compare like cells in pairs. Treat a timing gain as inconclusive
  if the trial median ranges overlap or a slower tail or higher memory cost
  remains unexplained. Directly measured byte counts establish work even
  when end-to-end latency is noisy. Stage duration is not predicted savings.

## Local result, 2026-12-12

Measured `5762dd63e27b18e5b68bff2cfae7b2d240f11a00` with the product tree of
`e6399c1518b6d03dd89c87430a9bdd6374950239`. The only subsequent change is
this report. Host home-dev-01 ran Ubuntu 24.04.5, kernel 6.8.0-151-generic,
KVM x86-64, 16 vCPUs (i9-14900K), 24,536,660 KiB RAM and ext4 on /dev/sda1.
The testhosts ran natively, SDK 10.0.402, C# 14, Release, .NET 10.0.15,
workstation GC. Three trials × 30 timed operations per cell yielded 1,440
samples across 48 processes. Run the following on the measured commit.

```sh
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
flock -o /tmp/hvo-1170-heavy.lock python3 docs/validation/issue-2499/measure.py TestResults/issue-2499/trials
python3 docs/validation/issue-2499/summarize.py TestResults/issue-2499/trials
```

### Raw publication

**Go for a scoped duplicate-read investigation (#2500).** In every timed
publication the same current raw artifact, descriptor and SHA-256 appeared
in both the worker's primary reconstruction and the frozen window. Each
read consumed a full frame and hashed it twice (Silo verification followed
by reconstruction or frozen-input verification). The rolling step then
copied the primary once and filtered the frozen duplicate by artifact ID.
The second read alone transferred 4,708,352 B for W1 or 12,879,360 B for W2,
even with one input. Each prior payload was read only once during processing.
No duplicate rolling copy was observed. Reusing bytes safely would still
require proving pin integrity, storage revision, lifetime and failure parity.

The following counts held for every timed publication. Multiply each entry by the
frame size above for bytes per operation. Each row tracks one payload by
digest and stage. With five inputs there are four distinct prior rows.
The fixture adds its own PUT hash, two PUT copies and a copy for each GET.

| Payload and stage | Verified GETs | Product hash passes | Explicit array copies | Staging / spool writes | Fixture PUTs | Fixture hashes | Fixture copies |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Primary, ingress + admission | 3 | 5 | 0 | 2 | 1 | 1 | 5 |
| Primary, worker | 1 | 2 | 0 | 0 | 0 | 0 | 1 |
| Primary, frozen | 1 | 2 | 0 | 0 | 0 | 0 | 1 |
| Each prior, frozen | 1 | 2 | 0 | 0 | 0 | 0 | 1 |
| Primary, rolling step | 0 | 0 | 1 | 0 | 0 | 0 | 0 |
| Output, mean + publication | 3 | 5 | 0 | 1 | 1 | 1 | 5 |

The raw spool streams from staging and both PUTs stream from their spools.
GET counts include publication readbacks. Copies exclude reads into destination
buffers, computation of new pixels, runtime buffer growth, metadata and kernel
copies. Ingress telemetry recorded two file flushes and two directory syncs
per admission. These are logical operations at observed sites. Physical disk
traffic, LOH retention and S3 request latency remain unmeasured.

| Cell | Ingress ms | Standard lane ms | Frozen primary read + verify ms | Trial median range ms |
| --- | ---: | ---: | ---: | ---: |
| W1 × 1 | 19.20 | 193.46 | 7.81 | 7.07–8.36 |
| W1 × 5 | 18.33 | 206.18 | 6.41 | 5.82–8.27 |
| W2 × 1 | 25.90 | 315.85 | 15.50 | 13.81–17.71 |
| W2 × 5 | 27.68 | 394.53 | 14.42 | 14.06–15.11 |

At measured index 5, the five-source order is offsets 113, 226, 339, 452, 0
(positions −4 through 0). Each subsequent capture rotates the order. One-input
output equals the current raw SHA with a distinct product identity. The
five-input mean stays invariant across rotations.

| SHA-256 | Slot 0 raw / one-input at index 5 | Five-input output |
| --- | --- | --- |
| W1 | `620361B4ACB9844971CE499D9054F1CC3CC2BBF52848AF1E55F0B6EF2228C7D8` | `FF6FE42038B8FA7A2EC5BA50B4B3D703C7035ACBCFD5F1E9797FC3CDF2FB29B8` |
| W2 | `E830DFEE9D58741376B8021874C06071D41524E3BBF29ECB90C47E9085A4B0EF` | `A53B13601926BD3168D68C2086D48FDD260F2E6285A2DE51F96E12685E735C74` |

This observation is specific to settled live raw inputs. Live calibrated
predecessors resolve derived outputs inside the attempt. Mixed-gain processing
freezes a normalization plan and calibration masters. Centered windows seek
both sides and enforce required positions. Replay uses archived evidence
without live staging fallback. These branches were excluded from timing.

### Trailing selection

**Go for a bounded materialization experiment (#2501).** At 512 entries
the reader materialized 1.18 MB, including 507 dense or 510 sparse
manifests never parsed. Compared with five entries, allocations grew by
1.57–1.58 MB per admission. Selection rose from 0.35–0.80 to 2.58–3.12 ms
(about 7–10% of median ingress at 512). Within each workload and density
the selection ranges were disjoint. W2 total ingress ranges also separated.
W1 totals overlapped. At 10,000 entries the query still returned 512 rows.
Selection fell to 2.14–2.59 ms while full ingress grew to 66–75 ms. The
selector cannot explain that additional delay. These histories vary other
work in the transaction too. They do not establish savings from a shorter
reader or justify changing the 512-candidate horizon.

D means dense and S means sparse. Each successful reader step
materialized one manifest. The bytes column gives their combined JSON size. Read and
select are nested, as are select and the total below. All times here are
pooled medians in ms except the range of per-trial selection medians.

| Cell | Rows | Bytes | Parsed | Used | SQLite wait | Accept wait | Lifecycle wait | Binding | Read | Select | Select range | Refresh |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 D 5 | 5 | 11572 | 5 | 5 | 0.032 | 0.003 | 0.001 | 2.28 | 0.09 | 0.80 | 0.60–0.93 | 0.87 |
| W1 D 512 | 512 | 1176560 | 5 | 5 | 0.029 | 0.003 | 0.000 | 2.08 | 2.43 | 3.12 | 2.59–5.02 | 0.90 |
| W1 D 10000 | 512 | 1177181 | 5 | 5 | 0.026 | 0.003 | 0.000 | 2.02 | 2.24 | 2.59 | 2.32–2.70 | 1.49 |
| W1 S 5 | 5 | 11572 | 2 | 1 | 0.025 | 0.002 | 0.000 | 1.99 | 0.07 | 0.39 | 0.31–0.48 | 0.73 |
| W1 S 512 | 512 | 1176560 | 2 | 1 | 0.028 | 0.003 | 0.001 | 2.24 | 2.30 | 2.70 | 2.13–4.09 | 0.87 |
| W1 S 10000 | 512 | 1177181 | 2 | 1 | 0.026 | 0.003 | 0.000 | 1.95 | 2.04 | 2.27 | 2.08–2.56 | 1.46 |
| W2 D 5 | 5 | 11637 | 5 | 5 | 0.028 | 0.002 | 0.000 | 2.04 | 0.07 | 0.61 | 0.53–0.65 | 0.69 |
| W2 D 512 | 512 | 1183216 | 5 | 5 | 0.028 | 0.003 | 0.000 | 2.03 | 2.20 | 2.85 | 2.55–3.08 | 0.76 |
| W2 D 10000 | 512 | 1183837 | 5 | 5 | 0.024 | 0.003 | 0.000 | 1.91 | 1.93 | 2.14 | 1.94–2.46 | 1.35 |
| W2 S 5 | 5 | 11637 | 2 | 1 | 0.026 | 0.002 | 0.000 | 1.95 | 0.07 | 0.35 | 0.30–0.39 | 0.73 |
| W2 S 512 | 512 | 1183216 | 2 | 1 | 0.026 | 0.003 | 0.000 | 2.06 | 2.16 | 2.58 | 2.41–2.78 | 0.76 |
| W2 S 10000 | 512 | 1183837 | 2 | 1 | 0.024 | 0.003 | 0.000 | 1.93 | 2.14 | 2.34 | 2.02–2.76 | 1.46 |

Fresh admissions had two SQLite lock samples, zero keyed hits, zero retry
checks and zero reconciliations. A displayed 0.000 ms rounds a sub-microsecond
wait. In all 36 separate repeats the keyed lookup hit once, the conditional
retry check ran once and the selector did not run. Per-cell medians
of retry binding spanned 1.68–2.32 ms. Initialization included one empty-root
reconciliation (66.69–85.86 ms for initialization overall, same aggregation).
Neither control measures startup across a populated archive.

### End-to-end comparison and noise

Raw rows end after publication and completion. D and S end at admission
through refresh. Range gives the three process medians' extremes. CPU is ms
per operation and summed seconds. RSS is the median sampled working set and
the largest peak, both in MiB. Gen2 counts are totals over timed intervals.

| Cell | Median ms | Range ms | p95 ms | Ops/s | CPU ms | CPU s | Allocated B/op | Gen2 | RSS | Peak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| W1 × 1 | 422.67 | 346.65–431.68 | 505.75 | 2.50 | 337.60 | 30.38 | 102989671 | 94 | 533 | 630 |
| W1 × 5 | 383.01 | 372.47–458.47 | 511.93 | 2.42 | 337.63 | 30.39 | 141113321 | 71 | 694 | 771 |
| W1 D 5 | 27.43 | 25.05–32.98 | 37.18 | 34.18 | 24.96 | 2.25 | 787497 | 3 | 265 | 274 |
| W1 D 512 | 30.07 | 28.92–39.02 | 46.19 | 29.75 | 33.06 | 2.98 | 2361214 | 1 | 273 | 280 |
| W1 D 10000 | 69.57 | 67.31–78.87 | 94.36 | 13.54 | 75.28 | 6.77 | 2322769 | 2 | 332 | 344 |
| W1 S 5 | 25.28 | 22.90–28.85 | 37.65 | 37.27 | 21.62 | 1.95 | 726250 | 3 | 267 | 271 |
| W1 S 512 | 32.38 | 27.78–37.12 | 42.46 | 30.75 | 28.40 | 2.56 | 2300109 | 3 | 276 | 286 |
| W1 S 10000 | 66.22 | 63.13–71.30 | 82.19 | 14.70 | 71.33 | 6.42 | 2262753 | 3 | 335 | 343 |
| W2 × 1 | 627.03 | 615.75–720.89 | 770.92 | 1.53 | 428.65 | 38.58 | 250900632 | 84 | 1101 | 1265 |
| W2 × 5 | 714.35 | 705.97–808.08 | 880.21 | 1.34 | 504.68 | 45.42 | 354389789 | 64 | 1512 | 1711 |
| W2 D 5 | 35.98 | 32.26–36.15 | 42.93 | 27.84 | 30.04 | 2.70 | 787210 | 3 | 313 | 316 |
| W2 D 512 | 40.41 | 39.17–41.09 | 49.36 | 24.60 | 36.32 | 3.27 | 2364826 | 2 | 321 | 328 |
| W2 D 10000 | 71.90 | 71.23–79.09 | 88.05 | 13.24 | 79.19 | 7.13 | 2323216 | 2 | 381 | 394 |
| W2 S 5 | 33.52 | 32.22–34.14 | 40.94 | 29.32 | 28.57 | 2.57 | 726024 | 3 | 312 | 318 |
| W2 S 512 | 39.18 | 38.96–40.40 | 45.94 | 25.37 | 36.85 | 3.32 | 2304939 | 3 | 324 | 329 |
| W2 S 10000 | 75.25 | 71.22–80.74 | 90.88 | 13.02 | 78.76 | 7.09 | 2263941 | 1 | 381 | 395 |

Going from one to five inputs increased allocations by 37% on W1 and 41%
on W2. Publication median ranges overlapped on both workloads. Even W1's
lower five-input median came with a higher p95 and lower throughput.
Consequently these runs establish repeated work by identity and byte count
without resolving an end-to-end latency change.

No optimization was applied. A separate paired smoke run with
`--against e6399c1518b6d03dd89c87430a9bdd6374950239 --trials 1 --cells W1-dense-5 W1-raw-1`
matched every identity against the base. It tests the comparator only. For each
future decision independently, run five or more paired trials with unchanged
fixtures, verify the same evidence and compare within-pair differences against
the baseline ranges, tails and memory costs. Neither decision estimates a
speedup or qualifies installed hardware.
