# Satellite cadence qualification harness · #1395 Slice 1

The harness measures two CameraAgent products on separate clocks. The causal
result belongs to the exposure that just completed. The centered view
intentionally waits for its two later exposures and has its own budget after
the window closes. The Unit cases exercise the measurement and fault contracts
with a deterministic clock. The opt-in workloads exercise full-format VirtualSky
acquisition and the causal processing components with wall-clock pacing.

## Timing and evidence

| Product | Start | Finish and scoring |
| --- | --- | --- |
| Per-exposure causal result | The monotonic timestamp immediately after the module returns completed raw bytes, before hashing, metering or admission | Reopen the durable detector outcome for the exact capture and raw checksum. A successful zero-candidate detector outcome is complete. When association is enabled and candidates exist, reopen the original association for the same extraction and its rendered SVG before recording completion. A publication must occur strictly before the next actual completed-image arrival. |
| First centered base | The point or interval in which the frozen closure became committed and readable | Reopen the exact base revision and preview. Measure a settled, already-visible reference single as a zero-wait fallback and retain its original availability and the fallback settlement time. |
| Each drawable centered layer | The same committed closure | Reopen the first revision with drawable evidence for the exact run, reference capture, closure, base, and layer key. Keep the first live issuance and later archive enrichment separately. A layer deadline inside its observation interval is uncertain. |

Exposure and readout durations come from the module's reported device UTC.
Arrival intervals, elapsed queue wait and publication times come from monotonic
ticks. The report retains UTC alongside each observation. The evidence cutoff
inside a centered closure records which slot inputs were available. The harness
uses the committed closure observation as the timing origin. For polled data it
reports the lower and upper latency bounds from the last negative and first
positive observations.

An exact-cutoff publication is late. An earlier capture's publication and a
centered view cannot complete a causal result. The report distinguishes
missing, dropped, failed and incomplete outcomes and scores the last measured
exposure against an actual sentinel image. A run that ends without a successor
marks its last frame unscored. A complete comparison may record an unidentified
candidate. Stale, missing or unqualified evidence produces an explicit
incomplete result when the declared association is required.

The report retains each measured frame and window, the registered contributor
capture IDs, slot and registration dispositions, first base and layer revisions,
and live issuance. Acquisition head minus live reference is measured in both
actual arrivals and monotonic time. The deliberate two-exposure display lag
is visible independently of processing backlog. The sampling series records
completed images awaiting durable admission, acquisition channel occupancy,
active pending count, bytes and oldest age for the observed lanes, process CPU,
allocations and working set, and logical SQLite payload I/O. Byte metrics are
scoped to the named lane and may reference the same raw input. The runner
reports counts, maxima, arrivals and publications per second, raw input
throughput and bounded drain. Consecutive overlapping windows and detector
inputs are correlated, so these runs report sample counts and maxima without
percentiles. Physical disk, kernel, GPU and network counters are outside the
fixture's instrumented I/O.

## Deterministic faults

Run the Unit cases with the pinned .NET SDK. Linux is the default host because
`Directory.Build.props` defaults `RuntimeIdentifier` to `linux-<arch>`. On
macOS, pass the matching RID (for example, `-r osx-arm64`) when building and
testing, or set `DYLD_FALLBACK_LIBRARY_PATH` to both native asset directories
in the NuGet cache. On Apple silicon, use `runtimes/osx-arm64/native` in
`sqlitepclraw.lib.e_sqlite3` and `runtimes/osx/native` in
`skiasharp.nativeassets.macos`. The opt-in cases below use the same native assets.

The Unit cases use the production SQLite centered closure and view index,
causal association journal and coordinator, the ordinary detector recipe,
and test raw/preview storage.
The registerable inputs and stack registration receipts in the centered
timeline are scripted fixtures. The publication evidence comes from reopening
the committed index and the checksum-verified payloads. The fixtures exercise
identity, ordering and recovery without a dependency on directory fsync.
Set `HVO_1395_UNIT_EVIDENCE_ROOT` to retain the JSON traces and their window,
layer and queue observations.

```bash
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock \
  dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
    -c Release --no-build --filter 'FullyQualifiedName~SatelliteCadenceHarnessTests&TestCategory=Unit'
```

| Case | Expected observation |
| --- | --- |
| Completed exposures 101–106 and sentinel 107 | Singles 101, 102 and 103, hold 103 as 104 arrives, first centered stack for reference 103 after 105, then advance to reference 104 after 106. The first 103 revision is reopenable with the 105 layer still waiting. |
| 105 layer delayed on the 103 base | The base meets the 1 s fixture budget. The 105 layer misses its 2 s budget and enriches the archive while 104 stays live. A second run straddles the 2 s bound and reports interval uncertainty while recording live issuance. |
| Missing 102, rejected 104, absent center, settled single | The partial stack names only 101, 103 and 105. The missing center has no base. An already-visible single keeps its identity when settled as fallback. |
| Exact causal cutoff, missing and invalid results | Score the 103 result at the 104 arrival as late. Durable no-candidate, missing, failed and explicitly incomplete outcomes remain distinguishable. A matching centered stack grants zero causal credit. |
| Journal pressure and recovery | Exercise the 16-capture association queue, durable drop, cancellation before assessment commit, reopen at the original expiration, missing and stale prediction facts, checksum-preserved raw bytes, and bounded drain. |

## Full-format variants

The canonical W1 and W2 source profiles retain their original exposure and
cadence. These independently named derivatives use their full native raster.
Each variant definition is UTF-8 with no trailing newline. The exported
manifest contains that definition, its SHA-256, the base profile hash, the
effective configuration and its digest, the scene options digest, the
snapshot/record and time model identities, and the fixture fit digest when
enabled. The preparation manifest and the delivered workload are distinct
artifacts. [Canonical workload and measurement rules](../planning/performance-validation.md#2-canonical-workloads) ·
[Preparation manifest](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-6289420943)

| Variant | Native input | Definition SHA-256 | Canonical profile SHA-256 |
| --- | --- | --- | --- |
| `W1-Mono16-5s-v1` | 1936 × 1216 Mono16, 3872-byte stride, 4,708,352 bytes | `7AD2FD993DA190F3A322DACE8167F1ECA815A811B45B58017573C987B2C9CBC0` | `970A1BAFACD4F5CB1C1C554E38B2B2D1BEF6ACC512397EBDAB3A7AB079DFFA24` |
| `W2-RGGB16-5s-v1` | 3096 × 2080 RGGB16, 6192-byte stride, 12,879,360 bytes | `D23D7A2212D614DA3A41693A651851EC30307674F9D1BCA40D058AA960A32869` | `5D53322E1A1CC56210E3C9B2D23CEFEE63F12BA81D8AC46D1A3F770FC63975BD` |

The normal run schedules every 5 s, with 750 ms shutter integration, gain 1,
five warm-up captures, thirty measured captures and one sentinel. Actual
completed-image intervals include real render/readout and any buffer delay.
The camera UTC is mapped to the historical fixture epoch
`2026-10-20T13:03:25Z` while the harness records both host UTC and elapsed
monotonic time. Readout is full frame, unbinned, little-endian, with W1
right-aligned 12-in-16 counts and W2's canonical RGGB readout and level
conventions. The manifest retains the input profile and each outcome carries
the module's resolved layout and readout. Both sensor models simulate shot
and read noise with seed 2025, controlled night and an empty stellar catalog.
The test-only scene adds eleven charge trails on every third frame starting
at index 2. The detector consumes reopened raw bytes and the rig, with no
injection truth in its inputs. Both arms run the normalization-only recipe,
raw detector input preparation, and ordinary causal extraction.

Association-on exercises exact-capture comparison using the retained ISS
record from the six-fact snapshot, local EOP/leap inputs, and a **fixture-supplied
measured fit** with uncertainty and a synchronized 1 ms clock bound. The fit
comes from the existing synthetic reference fixture and is bound to the
virtual projection and current capture's raw identity and shutter. It is
supplied to the benchmark to exercise the consumer. No capture-side plate
solve or full orbital population is part of the comparison. An association
requires at most 32 candidates from the production consumer, with one requested
object, one track and at most 256 prediction samples for this trial. The measured
and predicted layers use the production grouped SVG renderer.

Each format runs four fresh roots, crossing association off/on with isolated
and contended execution. The contended arm starts one job of each kind per
5 s tick with a 1 s initial offset. The jobs parse the existing 16,754-record
synthetic GP CSV, search a 15-minute local ISS pass interval, parse the
committed SWPC alerts fixture, and write, delete and checkpoint a 4 MiB SQLite
scratch row on the fixture store. Each actual job records its start, end,
work and input bytes. This is local process, CPU and storage contention
on pinned inputs. Provider I/O, retention, live notice delivery and Silo
publication are tracked by later integrated qualification. [Orbital consumer handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395#issuecomment-6301178038)

The run starts with empty work queues. A two-frame acquisition channel and
four-entry detector dispatch channel bound in-process buffering, with one
producer, one admission worker and one processing worker. Pressure is explicit
when a full buffer delays the producer. Backlog is sampled every 100 ms while
capture continues. The drain budget is 20 s after the sentinel and the test
working-set ceiling is 2 GiB. These are fixture limits. The normal opt-in
workload injects no outages. The Unit cases own the deterministic outage and
restart evidence.

From the built candidate, run the comparison in Release with a dedicated
evidence directory. Set `HVO_1395_BASELINE` to the baseline commit SHA when it
differs from the pinned default `3585a8d9`. Set `HVO_1395_SMOKE=1` for an
execution check with two warm-up and three measured captures per row. The
manifest labels that shorter sample. Keep the `manifest.json` and `results.json`
pair for each row. The result includes the manifest checksum. Compare off/on
within the same format, contention arm and machine. Report every observed cadence
miss and the phase boundaries and backlog when it occurred.

```bash
export HVO_1395_EVIDENCE_ROOT="$PWD/TestResults/1395-cadence"
export HVO_1395_CANDIDATE="$(git rev-parse HEAD)"
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock \
  dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
    -c Release --no-build \
    --filter 'FullyQualifiedName~SatelliteCadencePerformanceTests&TestCategory=Manual'
```

## Qualification boundary

The production association recovery bound is **15 s from association
admission**, with a **2 s per-attempt** limit. Recovery keeps the original
expiration. The recovery bound grants no credit against an earlier
next-image deadline. The supported measured producer requires
`CaptureStride >= 60` and association needs a fit for the same exposure. At
five-second arrivals the default stride attempts a fit once in five minutes.
The current estimator withholds frame pose covariance for exposures longer
than **1 s**. The software performance workload uses a subsecond shutter and
fixture-supplied fit so it can exercise comparison on candidate frames without
interpreting measured-producer stride as per-frame availability. [Causal association contract](../contracts/causal-satellite-association-v1.md)

#1395 stays open for the full composed production graph, storage barriers and
operator retrieval, held-out accuracy,
and supported machine-specific five-second acceptance. Physical Raspberry Pi 5
evidence remains with #1171 and #1395. [Issue and acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) ·
[Workstream #1391](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391) ·
[Centered design #1918](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1918) ·
[Pi 5 qualification #1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171)

Slice 4 measures the representative synthetic orbital population, dense train,
degraded inputs and detector confusers on the W1 managed file fixture.
[Population measurements and scope](satellite-cadence-1395-population.md)
