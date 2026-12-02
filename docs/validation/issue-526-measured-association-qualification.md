# Measured source-to-catalog association qualification

This report covers the six software and VirtualSky acceptance criteria for #526
in standalone CameraAgent. The source baseline is `development/v1` at
`9d18311e560bad5c8195ea6476f4c423679736db`. The qualification extends earlier
full-resolution producer results and final-pixel, rejection, and publication
coverage. Issue #1926 owns registered-stack extended deep-sky acceptance.
These measurements apply to the pinned simulated sensor and scene configurations.
[Issue #526](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/526) ·
[Producer results](issue-1541-producer-results.md) ·
[PR #2162](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2162) ·
[Issue #1926](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1926).

The source snapshot includes the issue and its discussion as fetched on
2026-12-01 at 14:49 UTC, including Kepler's standalone CameraAgent claim.
[Standalone scope and claim](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/526#issuecomment-7184963702).

The candidate is HIGH risk and uses Tier C validation. The range classifier
selected `mode=full`, `complete=false`, `shared=true`, `cameraagent=true`,
`delivery=true`, `deployment=false`, and `docs_fast_path=false`. The target
branch uses **Development v1 / Preflight** and **Development v1 / Build and Unit**.
[Target branch checks](../development-v1.md#required-ci).

## Reproduce the native-resolution run

```bash
mkdir -p /tmp/s526
chmod 0700 /tmp/s526
export TMPDIR=/tmp/s526 MSBUILDDISABLENODEREUSE=1
dotnet --version
flock --close /tmp/hvo-heavy-gate.lock dotnet build \
  tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
  --configuration Release -warnaserror
flock --close /tmp/hvo-heavy-gate.lock dotnet test \
  tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
  --configuration Release --no-build \
  --filter 'TestCategory=Manual&FullyQualifiedName~MeasuredAssociationFullResolutionQualificationTests' \
  --results-directory TestResults/issue-526 --logger 'trx;LogFileName=qualification.trx'
```

The TRX contains one JSON trace per format. The SDK is 10.0.402. The run uses
Release on Ubuntu 24.04 x86-64, with an Intel Core i9-14900K KVM guest, 16 logical
CPUs, approximately 23 GiB RAM and ext4. The production CameraAgent graph,
measurements, Silo catalog, replay lease, and presentation reader run in one test
host with an isolated local Silo fixture. The reduced 224 × 224 cases run in Unit.

Set `useQualifiedMaskEvidence` on the centered `MeasuredStellarAssociations`
node to enable these reasons. Use a compatible rig horizon profile for horizon
evidence. For cloud evidence, declare the `CloudAssessment` node as an explicit
dependency, set `includeMask` and `classifyRetainedSolarRegime` on that node,
and configure its clear reference and weather input. Both qualification cases
use these options. The pre-solve replay test exercises the original three-input
association graph and verifies its published and replayed SVG bytes.

The native-resolution cases use the full 1936 × 1216 and 3096 × 2080 sensor areas,
unbinned and uncropped. The fixture pins seed 526, a one-second shutter at gain 1,
an equidistant fisheye, and an explicit 12-bit linear response stored in 16 bits
with a 64-ADU black level.
Each case captures a clear reference at 2026-11-20 08:00:00 UTC and a scored
exposure five seconds later. The catalog contains three clear detections, an
attenuated cloud control that the clear reference detects, a low-altitude
obstruction control that the clear reference detects, and a control absent from
both renders. Simulated obstruction removes its input source before rendering.
The reason comes from the compatible 35° horizon profile in delivered
coordinates. The cloud region comes from a 12 × 12 image-derived assessment
against the retained clear reference, with fresh dry-weather evidence and a
night classification from the retained capture site and shutter. The matcher
uses the admitted linear measurement, the independent catalog prediction, and
the qualified masks. The fixture's render catalog and cloud transmission
values supply scoring truth.

## Acceptance evidence

| Criterion | Verification |
| --- | --- |
| 1 — Compact analytical product and provenance | `ExposureMeasurementTests` and `MeasuredStellarAssociationRecipeTests` verify source, recipe, scene, measurement and canonical serialization. The close-out test binds the qualified mask identities without copying the mask into association metadata. |
| 2 — Linear Mono16 and CFA pixel evidence | The native cases use the retained `ExposureMeasurement` step and the exposure's independent catalog prediction. The fixture scores centroid error against its source coordinates and SNR against a local annulus and aperture on final sensor pixels. |
| 3 — Deterministic one-to-one associations and reason codes | `QualifiedMasksExplainOnlyOtherwiseUndetectedPredictions` verifies stable codes and identity, and holds degraded, maskless, wrong-capture, corrupt-identity and incompatible-horizon evidence to the generic outcome. Both camera formats exercise the three codes using live graph output. Prior rejection coverage remains in `MeasuredStellarAssociationRecipeTests`, `StellarSourceMeasurerTests`, and `PointSourcePlanetAssociationTests`. |
| 4 — Measured labels and opt-in expected diagnostics | The live and reopened views contain the default measured group and the opt-in expected group. Existing CameraAgent coverage checks qualified star and planet labels, unclaimed centroids, and that absent sources receive only diagnostic labels. |
| 5 — Publication, archive and replay | The host reopens the archived view after releasing Silo ownership. A separately leased replay verifies the matching artifact's output and content identities and metadata bytes. It rebuilds both association layer payloads from replayed evidence, maps them into the published preview coordinate space, and compares the grouped SVG byte-for-byte with the original live SVG. |
| 6 — Final-pixel accuracy and resource trace | The same native-resolution inputs provide the accuracy assertions and the per-stage trace below. |

The additional acceptance tests cover successful capture, unavailable or
incompatible evidence, archive reopening and replay. Existing exposure
measurement coverage exercises cancellation and failed settlement. The mask
classifier runs within the existing exposure association step and uses its
durable publication and replay lifecycle.

## Measurement boundaries

The detector and matcher samples start at the live graph's before-node hook and
end at its published-output hook, just before node commit. The detector includes
retained linear reads, decoding, measurement and output publication. The matcher
includes retained measurement and prediction binding, mask qualification, matching,
serialization and output publication. The presentation sample includes centered
preview and layer publication, artifact reads and SVG rendering. Capture-to-overlay
starts before the scored exposure reservation and ends when that SVG is read.
The replay sample runs from replay submission through SVG regeneration and comparison.
Silo file and SQLite operations are included in the timed host stages.

Each row is a single measured exposure after its clear-reference capture, with
concurrency one and an empty initial backlog. The two formats run serially in
one test host, so their working-set baselines include different amounts of
resident data from setup and earlier work. Process CPU comes from
`Process.TotalProcessorTime`, managed allocations from
`GC.GetTotalAllocatedBytes(true)`, elapsed time from `Stopwatch`, and resident
working set from `Process.WorkingSet64` at entry and exit. Working sets are process
snapshots. Stage CPU includes synchronous and asynchronous work in the test host.
Capture-to-overlay includes the Silo settlement and weather association. The
simulated shutter advances the test clock. The single-exposure timings describe
this workload and are unsuitable for estimating latency percentiles.

## Native-resolution results

Both cases passed on 2026-12-01. The two case durations total 19.1808248 s.
The command took 20.96 s wall time. The measured source and test files have
staged Git index-entry SHA-256
`f12a3ba93ab8f916363ea0023a36bf569adf459a623be1897f34ee55db4a1f60`.
The trace TRX SHA-256 is
`1ed558ab4cc9e4ec7b98d237e377717cc52ca74dd1f0ac480e39c79990a72496`.

| Final pixels | Case time (s) | True / false / missed associations | Recall / precision | Centroid RMS / max (px) | Max SNR error | Candidates / detections / exclusions / predictions | Metadata / SVG (bytes) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Mono16 1936 × 1216 | 9.7765745 | 3 / 0 / 0 | 100% / 100% | 0.00599 / 0.00624 | 3.803% | 3 / 3 / 0 / 6 | 3,931 / 1,698 |
| BayerRggb16 3096 × 2080 | 9.4042503 | 3 / 0 / 0 | 100% / 100% | 0.03984 / 0.05672 | 14.177% | 3 / 3 / 0 / 6 | 3,999 / 1,744 |

Both formats emitted `cloud-masked`, `horizon-obstructed`, and
`no-measured-source` for the intended controls. Both clear references yielded
five of five visible matches. Retained-input replay produced the same association
content identity, output identity and payload. Archive reopening and replay each
produced the original SVG bytes.

| Format / source | Centroid error (px) | Reported SNR | Final-pixel reference SNR | Relative error |
| --- | ---: | ---: | ---: | ---: |
| Mono16 / clear-a | 0.00606 | 234.924 | 243.101 | 3.363% |
| Mono16 / clear-b | 0.00565 | 226.981 | 235.955 | 3.803% |
| Mono16 / clear-c | 0.00624 | 197.260 | 198.793 | 0.771% |
| BayerRggb16 / clear-a | 0.02171 | 458.853 | 424.895 | 7.992% |
| BayerRggb16 / clear-b | 0.03277 | 434.688 | 419.185 | 3.698% |
| BayerRggb16 / clear-c | 0.05672 | 389.055 | 340.749 | 14.177% |

| Format / scope | Wall (ms) | CPU (ms) | Managed allocations (bytes) | Working set start → end (bytes) |
| --- | ---: | ---: | ---: | ---: |
| Mono16 / Detector | 663.699 | 1033.800 | 59,890,672 | 373,452,800 → 385,155,072 |
| Mono16 / Matcher | 112.505 | 78.349 | 4,213,016 | 376,012,800 → 376,160,256 |
| Mono16 / Presentation | 1753.371 | 1086.215 | 155,832,744 | 376,315,904 → 398,442,496 |
| Mono16 / Capture to SVG | 4196.685 | 4268.082 | 379,712,864 | 359,567,360 → 398,442,496 |
| Mono16 / Replay to SVG | 1233.175 | 1297.956 | 171,789,952 | 401,985,536 → 444,633,088 |
| BayerRggb16 / Detector | 903.131 | 964.799 | 394,382,448 | 1,197,973,504 → 1,264,844,800 |
| BayerRggb16 / Matcher | 92.183 | 131.686 | 4,178,984 | 1,283,280,896 → 1,283,457,024 |
| BayerRggb16 / Presentation | 1660.458 | 1687.508 | 369,583,776 | 1,283,563,520 → 1,429,012,480 |
| BayerRggb16 / Capture to SVG | 4530.958 | 4404.787 | 1,320,902,648 | 802,312,192 → 1,429,012,480 |
| BayerRggb16 / Replay to SVG | 1688.265 | 1958.978 | 674,552,728 | 1,429,061,632 → 1,207,836,672 |

The matcher comparison uses the same retained raw descriptor, measurement
and prediction from the scored exposure. It alternates five pairs after one
warm call per path. The qualified path additionally authenticates the same
cloud assessment and applies horizon eligibility. Median elapsed time increased
0.547 ms for Mono16 and 0.503 ms for Bayer. The respective increases in managed
allocations were 691,536 and 691,728 bytes per call. The comparison covers
the association call after Silo reads and before SQLite commit. Values are
median [min, max].

| Format / association call | Wall (ms) | CPU (ms) | Managed allocations (bytes) | Working set (bytes) |
| --- | ---: | ---: | ---: | ---: |
| Mono16 / without masks | 0.889 [0.858, 1.011] | 0.891 [0.858, 1.009] | 611,544 [611,544, 615,952] | 444,719,104 |
| Mono16 / with qualified masks | 1.436 [1.396, 1.934] | 1.439 [1.397, 1.936] | 1,303,080 [1,303,080, 1,303,576] | 444,719,104 |
| BayerRggb16 / without masks | 0.757 [0.743, 0.912] | 1.721 [0.860, 1.796] | 608,992 [608,992, 608,992] | 1,207,894,016 |
| BayerRggb16 / with qualified masks | 1.260 [1.251, 2.350] | 2.260 [2.250, 4.389] | 1,300,720 [1,300,720, 1,305,624] | 1,207,877,632 |

### Recorded SHA-256 identities

| Format | Evidence | SHA-256 |
| --- | --- | --- |
| Mono16 | Clear reference pixels | `989E06F76D897CE084580C744E77C6B2719EC07D3825EDB1D112D954B8BDBB0D` |
| Mono16 | Scored pixels | `824DAA5A11C9CFA316E0DF6E8673C1AF38DCC85DA388CC185476DE7B200C7A67` |
| Mono16 | Analytical association | `39A5123EB804650D2E883A4DC27052D98FCAA09D30C835636AA7FE1C95E08E52` |
| Mono16 | Published and replayed SVG | `007ACB4066663766E712E6ACD60D7E89D3B0326EB41C7B456603B4748F8A2858` |
| BayerRggb16 | Clear reference pixels | `CBF24A64C53BB547B268735917A9A0DFEA60F5C4A59A6A8CC5E5B17BA35E5AE1` |
| BayerRggb16 | Scored pixels | `EEA032B05D6A114552432139A2DFDB74519E3B276BC2B21528428643510DBE26` |
| BayerRggb16 | Analytical association | `8F6063E2619008AB701449E635AB374D7BD6807CD38D2D69877C75B1256850BD` |
| BayerRggb16 | Published and replayed SVG | `63EFDE609B10CD77A152DB7C3A007D98C544B5AA069DB330A7CC5E69799BB747` |

The clear and scored raw-pixel SHA-256 values repeated for both formats across
qualification invocations. Association and SVG identities bind the
individual run. Replay and archive checks compare the bytes and identities
from that run.
