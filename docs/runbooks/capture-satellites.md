# Retained capture satellite predictions

Issue #1641 connects the [capture recipe](../contracts/capture-orbital-prediction-v1.md)
to the ordinary CameraAgent standard lane. It is an explicit software opt-in.
No shipped profile enables it. Capture admission, base image pixels, detector
inputs, Observatory full-pass planning and provider refresh schedules are unchanged.
Configured predictions establish neither detections nor physical visibility,
brightness, accepted calibration or physical accuracy. #1395 owns the integrated
cadence/accuracy gate; #530 owns measured satellite association.

## Opt-in graph

Use the existing version 2 layered graph. It supports one
`CaptureSatelliteTracks` producer. Set `catalogNumbers` to the exact bounded
population intended for this camera.

```json
{
  "type": "CaptureSatelliteTracks",
  "id": "capture-satellites",
  "dependsOn": ["$raw"],
  "required": false,
  "options": {
    "outputVariant": "capture-satellites-v1",
    "catalogNumbers": ["25544"],
    "allowStaleDiagnostics": false
  },
  "publication": { "persistence": "durable-local" }
}
```

Add a durable `CaptureSatelliteLayer` node with id `capture-satellite-layer`,
dependency `["capture-satellites"]` and default options (or `inputVariant`
matching the producer's base output variant). The analyzer and presentation
transform use separate graph nodes, preserving the shared graph operation
contracts. Add both node IDs to the existing `OverlayManifest` dependencies
and set its options `satelliteVariant` to `capture-satellites-v1-layer` and
`satelliteStatusVariant` to `capture-satellites-v1-status`. Preserve its existing
scene, environment and base-image dependencies. Existing `Storage` dependencies
may include both new nodes. Durable-local publication writes their canonical
versions to the installed Silo bucket. Current Sky and the archive view consume
the retained products. When a Silo archive is configured, the Silo catalog
tracks its retained copies and capture references for
[capture and product retention](cameraagent-retention.md#capture-and-product-retention) decisions.

Installed orbital storage and the existing local time source supply the inputs.
Capture and replay accept normalized CelesTrak CSV/OMM snapshots and retained
GP JSON snapshots. The manifest carries the source format and credits the
US Space Force / Space-Track for public GP data distributed by CelesTrak.
Software & Catalog displays the source credit for the installed snapshot.
Observatory & location shows that credit alongside the retained pass provenance.
Current Sky includes the credit in Diagnostics for ordinary and centered
predictions. The capture input retains its own manifest independently of the
currently installed source.
The refresh client requests `FORMAT=CSV` and publishes `celestrak-gp-csv-v1`
snapshots. Previously retained `celestrak-gp-json-v1` snapshots remain available
for byte-identical replay. Prediction uses local snapshots. See the
[#527 source and update policy](../planning/orbital-data-decision-527.md#decision-ledger)
for terms, attribution and the optional per-site Space-Track decision, and the
[refresh runbook](orbital-elements-refresh.md#provider-policy) for CelesTrak operation.

The source/time loader's ordinary startup/refresh warmup remains authoritative.
This node performs any remaining local work after raw admission, on the existing
standard lane. It never fetches a provider or starts a scheduler. Refresh may be
disabled while an installed snapshot remains readable.

Enable the existing local `CameraAgent:SatellitePlanning:Enabled` seam. Its
time-source settings choose the
verified bundled/refreshed pair or an explicit pinned override. An override also
requires this node's `overrideTimeDataAvailableUtc`, an explicit UTC attestation
of when those exact bytes were available. A bundled/refreshed pair uses the
later of its two retained retrieval times. Neither a later snapshot nor later
time data is relabelled as originally available: original knowledge is cut off
at this raw capture's recorded durable-ingress UTC. No retrospective
reassessment is silently substituted.

A capture whose automatic exposure and gain are not host-metered records no
solar regime and no metering sample. Those omitted facts stay null. They are
not treated as measured night, day, or a zero level, and they do not fail the
prediction input. Without a pin, a missing active orbital snapshot produces
an unavailable status and empty geometry.

If a processing failure still quarantines the required standard lane, the raw
capture stays committed and is absent from raw-evidence recovery. Acknowledge
that lane quarantine from **Quarantine → Processing lane quarantine**
(`/operations/quarantine?kind=ProcessingLane`). The
[deployment installer runbook](deployment-installer.md) describes the procedure.
Acknowledgement abandons the lane row and records the owner, reason and time.
It preserves the raw bytes and the failed execution history.

The capture must retain its actual readout and protected deployment-location
identity. The capture-time location history and frozen rig/optics determine
observer/projection; current settings never supply replacement coordinates.
The projection uses readout-view coordinates and the identity image transform,
so crop/bin/flip are not applied twice. Prediction uses optional camera-supplied
exposure, readout and clock provenance. When exposure or readout evidence is
absent, the millisecond-rounded command/status observations supply the fallback
where they establish the required timing. The clock bound stays unknown without
a synchronized maximum error.
[Capture timing contract](../contracts/capture-orbital-prediction-v1.md)

### Named VirtualSky pass inputs

Build a [named VirtualSky pass package](../validation/virtualsky-named-pass-1927.md)
from the exact snapshot this CameraAgent retrieved through its configured
CelesTrak refresh and still retains. The package's snapshot and time files feed
the virtual renderer. After admission, `CaptureSatelliteTracks` resolves the
snapshot from CameraAgent's orbital store and the time pair from its local time
source. Any explicit graph `pinnedInputs` must agree with the package.

Open the capture's satellite Diagnostics status in Current Sky or the archive
view and read the retained reason. An unavailable prediction has zero renderable
tracks. A no-candidate result from the independent trail detector describes the
image assessment.

- **`PinnedSnapshotUnavailable`** means the exact pinned manifest could not be
  read from the local orbital store. Compare the `manifestSha256` field inside
  the manifest file named by `snapshotManifest.path` (also retained on the
  capture as `namedPassPredictionV1.inputs.snapshotManifestSha256`), or any
  explicit `pinnedInputs.snapshotManifestSha256`, with `currentManifestSha256`
  from the [orbital status](orbital-elements-refresh.md#status-refresh-and-resume)
  response.
  `currentManifestSha256` identifies only the currently active snapshot, so a
  mismatch does not by itself indicate failure: an older manifest remains usable
  while retained in the local store, whereas a missing, retired, or unreadable
  manifest produces `PinnedSnapshotUnavailable`. Follow the reported
  `recoveryAction` for store or provider problems. If the pin is missing or
  retired, prepare a new package from a snapshot retained on this instance. If
  you need a new retrieval, use **Software & Catalog → Refresh now** after
  `nextPermittedAttemptUtc` and after resolving any provider halt. Verify the
  activated identity before rebuilding the package.
- **`PinnedTimeInputsUnavailable`** means CameraAgent resolved time data but the
  Earth-orientation or leap-second hash differs from the pin. In
  **Observatory & location → Orbital refresh & satellite setup**, expand
  **Read-only time-data configuration and resolved status**. Compare both hashes
  to the package and check coverage for the observed shutter interval. To
  restore the exact approved pair, configure the
  [four `CameraAgent:SatellitePlanning` time override settings](../astronomy/satellite-planning-v1.md#local-time-inputs)
  and set `overrideTimeDataAvailableUtc` in the `CaptureSatelliteTracks` node's
  `options` to the explicit UTC (`Z` / `+00:00`) timestamp when those exact
  bytes were available, at or before raw admission (omitting it or setting a
  later timestamp yields `TimeAvailabilityUnknown` or
  `TimeNotOriginallyAvailable`). You can also prepare a new package from the
  verified pair that covers the planned exposure.

When you rebuild the package, update `namedOrbitalPass.packageSha256` and any
explicit graph pins together. These settings apply to future captures. Archived
replay preserves the original decision and its inputs.

## Products and presentation

The two enabled nodes publish ordinary typed Metadata V3 artifacts:

- `*-inputs`: `hvo-capture-satellite-evidence-v1`, containing the exact raw
  descriptor, rig/optics, observer, complete canonical recipe plan, snapshot
  manifest/reference, actual EOP/leap bytes and time provenance. Normalized
  records stay in the existing pinned orbital store, avoiding a full snapshot
  copy per capture. The shared helper also accepts an embedded bounded snapshot
  for portable callers; compact carriers require an explicitly resolved exact
  `OrbitalSnapshotReadResult` for reconstruction.
- The base variant: unmodified `hvo-capture-orbital-prediction-v1` result and
  canonical `hvo-orbital-exposure-track-v1` children, when a valid plan exists.
- `*-status`: independent availability/computational status, reason, population
  coverage, source retrieval, epoch age, geometry basis and renderability.
- `*-source`: exact `OrbitalTrackPresentation.CreatePayloadAndSourceFacts`
  source bytes for nonempty renderable results, with immediate result/status lineage.
- `*-layer`: the existing typed presentation payload. Unavailable/no-result
  products carry empty geometry and their separate status, never invented tracks.

Current Sky and the archived capture view use the existing Diagnostics toggle,
disabled when no geometry can be rendered, and initially off for retained tracks.
The status describes missing/expired time, missing/retired sources, selection
withholding, partial computation, no exposure segments and presentation limits.
Population completeness is independent of computational completion. A no-result
does not establish absence outside the requested population/exposure. Source
retrieval/epoch age and configured geometry remain visible. Exports use the
existing immutable manifest and selected layer identities.

In **Capture satellite predictions**, turn on **Hide satellite object labels**
and activate a new graph revision to omit optional names and catalog numbers
from future captures. The geometry and required diagnostic caption are kept.
Replay uses the recorded label setting from the original capture.

Only samples inside each declared exposure segment are connected. The existing
1px stroke, 2px endpoints, bounded labels and prediction/unknown/partial/stale
captions remain. A partial query qualifies even a prefix containing complete
child tracks. Centered views retain one segment per eligible contributing
exposure with its direct-to-reference transform, highlight the reference and
leave temporal gaps. The full planning arc lives in Observatory & location.

## Restart, replay and retention

The bounded intent at `journal/capture-satellites/<capture-node-key>/` records
the frozen inputs before acquiring the orbital reference. The reference is
acquired before publication. A publication-input decision and the first
completed canonical result are flushed and atomically published before the
ordinary processing artifacts. A restart reuses these bytes; it never replaces
a deadline's useful prefix under the same recipe identity. An interrupted
pre-intent input write is adopted by the next attempt. Repeated reference
acquisition/removal is idempotent.

Archived replay submission pins the original committed input/result artifacts
in the existing replay transaction. Replay reconstructs the products from those
bytes, without a current-pointer/time/site lookup. CameraAgent runs archived
replay in-process with Silo.
Missing/corrupt/ambiguous original evidence fails closed. A changed assessment
requires an explicit future reassessment path; replay preserves original inputs.

Silo retention holds satellite support products while another canonical node or
a retained Silo archive reference needs them. Raw is held while prediction
products remain or the Silo archive references the capture. The consumer check
excludes independent projected-scene support, which already waits for raw.
After the other consumers release their holds, the satellite support products
and then raw can become eligible under Silo policy. Reconciliation releases the
orbital reference and removes the intent only after checking that raw and all
canonical and archive consumers are absent. The orbital store protects the
original provider bytes, normalized records and manifest while referenced.
Uncertain Silo catalog history, unsafe evidence, storage faults or discovery
bounds postpone reclamation.
All deletion runs through the existing maintenance/lifecycle barriers; a pause
keeps reconstruction inputs. Do not manually remove the intent or its reference.

This adds versioned immutable files and typed products under current roots and
requires no SQLite schema conversion. The node follows the recovery approach
recorded in [#1607](../validation/cameraagent-filesystem-decision-1607.md#decision)
and [#1615](../validation/upgrade-recovery-cost-1615.md#recommendation-and-accepted-tradeoffs).
#1607 kept the then-current filesystem layout and selected-SQLite checkpoint
machinery. #1615 recommended simplifying recovery on those primitives.
Supported inputs are current manifest v2
capture evidence and the #1640 recipe contract. Unsupported
or corrupt evidence is refused; prior binaries are not promised to understand
this explicitly selected new graph node.

## Declared bounds and signals

The default numerical budget allows 64 explicitly requested objects, a 120s
exposure, 100,000 propagation evaluations, 64 tracks, 8,192 samples, 200ms engine
work, a 1s sample step and 0.1px chord tolerance. Explicit bounds in saved graphs
continue to apply. The [capture contract](../contracts/capture-orbital-prediction-v1.md#bounds-replay-and-consumer-responsibilities)
defines the hard maxima.
The compact producer uses the installed snapshot's existing bounds, a 4MiB
plan and a 40MiB serialized input carrier; EOP/leap bytes retain their existing
8MiB/64KiB limits. Portable callers may embed up to 16MiB of normalized snapshot
bytes instead of resolving its exact reference. Selection-candidate bounds,
missing readout/location or unsupported time coverage produce an unavailable
status. The renderer separately enforces 1,024 samples per track,
8,192 total samples and existing primitive/geometry budgets. A rendering refusal
preserves canonical numerical output and marks presentation withheld.

New work is admitted under the storage lifecycle barrier only while fewer than
262,144 intent directories exist, including interrupted preparations. This is
45.51 days at one capture every 15 seconds with one satellite node per capture.
Faster captures or longer retention leave fewer free slots.
At capacity, the ordinary durable lane retries new work without creating another
directory or acquiring a source reference. Existing intent/input retries still run.
Retention reclaims slots; no operator journal deletion is needed.

Hold discovery streams the complete inventory, including an oversized inventory
created before admission was bounded. It never returns a truncated hold set or
uses the admission limit to stop retention. Header reads are bounded to 16 KiB,
and discovery is limited to 4,096 processing outputs per capture. Archive checks
use Silo catalog references. An exceeded bound or unavailable evidence postpones
reclamation. A large inventory can take longer to scan and remains cancellable.

Reconciliation removes empty interrupted directories and reclaims completed
intents only after proving raw and every canonical/archive consumer absent.
Nonempty headerless inputs are checked after one day, at most 16 inputs and
64MiB per sweep. A durable cursor resumes after previously checked candidates,
including live inputs that must remain; byte-budget exhaustion postpones the
next input to a fresh sweep. A restarted sweep rechecks absence rather than
trusting the cursor. Source acquisition/removal remains idempotent.

The node reuses `camera_agent.processing.nodes`, `.outcomes`, `.outputs`,
`.output.bytes`, `.recipe.duration` and `.persistence.duration`, plus
`processing-artifact.persist` spans and ordinary graph/node logs. Units are
counts, bytes and seconds; configured step/recipe/outcome labels remain bounded
by the graph. Capture IDs/source hashes are evidence, not new metric labels.
No new provider request, health check or background queue is added. Availability
degradation is retained metadata, independently of lane failure/retry signals.

Run the focused capture tests and the manual measurement in
`CaptureSatelliteIntegrationTests`, `CaptureSatelliteProductTests` and
`CaptureSatelliteResourceTests`. Set `HVO_CAPTURE_SATELLITE_EVIDENCE_DIR` to a
registered issue scratch/evidence directory for the resource JSON. That harness
measures actual admission, producer+persistence, retained-consumer rendering
composition and export boundaries at 640x640, alongside disabled, unavailable
and missed-deadline outcomes; it provides no full-resolution or physical claim.

The [#1641 validation record](../validation/capture-satellites-1641.md#reproduction-and-measured-scope)
documents the shared worker setup, measured results and acceptance mapping. After
a Release build, set `HVO_HEAVY_GATE_LOCK` to the shared lock file shown there
and export `HVO_CAPTURE_SATELLITE_EVIDENCE_DIR` before running the resource test.

```bash
flock -o "${HVO_HEAVY_GATE_LOCK:?set the shared heavy-gate lock file}" timeout 900 \
  dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
  --no-build --configuration Release \
  --filter FullyQualifiedName~CaptureSatelliteResourceTests \
  -nodeReuse:false -p:UseSharedCompilation=false
```

## Causal transient association

CameraAgent can compare retained predictions against ordinary causal transient
candidates when the capture also has accepted measured astrometry and a
qualified clock. The measured producer requires `CaptureStride >= 60`. At the
default of 60 and a five-second capture interval, it attempts a fit every five
minutes. The association worker finishes cadence-skipped captures immediately
with missing measured geometry. The current astrometry estimator qualifies
pose covariance only for exposures of one second or less. See the
[association contract](../contracts/causal-satellite-association-v1.md)
for opt-in settings, evidence interpretation, resource limits and correction
history.
