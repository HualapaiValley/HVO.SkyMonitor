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
