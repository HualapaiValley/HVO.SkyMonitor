# Capture Manifest v2

`HVO.SkyMonitor.AgentCore` owns the transport-neutral contracts required to
reconstruct immutable capture evidence. The contracts contain no persistence,
HTTP, image-processing, camera-SDK, or host orchestration behavior.

## Supported Schema

CameraAgent uses `ArtifactManifestV2` for the raw-ingress staging sidecar. In
Silo, the v2 manifest is stored as `raw-evidence-1` for raw captures,
`product-evidence-1` for derived image products with a frame layout, and
`calibration-evidence-1` for calibration-library artifacts. Each v2 manifest sets
`schemaVersion` to `v2` and carries one `ReconstructionDescriptor` and a
`relativeArtifactPath`.
`CaptureContractJson.ParseManifest` rejects unknown versions and malformed
documents with stable validation results.

`captureGraphRevisionId` is an optional 64-character SHA-256 identity for the
immutable local graph bound to the capture. The binding is stored on the manifest
outside `ReconstructionDescriptor` and participates in the manifest checksum when
present. Serialization omits a null binding. A local retry reuses the existing
sidecar binding and staged scene. Local recovery requires the referenced revision
to be present and previously validated.
Absent fields keep the existing unbound-capture recovery behavior. This metadata
extension introduces no database schema, file layout or upgrade protocol.

`descriptor.cycleEvidence` and `descriptor.timing.setpointAppliedUtc` are
additive optional v2 fields. Their absence means the capture did not
record those facts; readers do not infer them from current configuration. Null
optional evidence is omitted during serialization, preserving existing bytes and
descriptor hashes.

`descriptor.timing.provenance` optionally retains camera-supplied timing evidence.
It carries an evidence reference and one or more of exposure, readout and clock
facts. Exposure and readout include a timing basis and exact UTC timestamps when
the basis is known. An explicit `Unknown` exposure basis serializes
`"startedUtc":null,"endedUtc":null`. Absent `readout` and `clock` members serialize
as `null`. Clock facts carry a source, synchronization state and optional maximum
and estimated error in seconds. The descriptor hash includes the serialized
provenance and its `null` values. When provenance is omitted, the
millisecond-precision command/status observations remain available as a
fallback and existing descriptor bytes and hashes are preserved.
[Capture timing contract](capture-orbital-prediction-v1.md)

`descriptor.location` is also additive and optional. It records the stable
deployment-location ID and version plus source, known horizontal accuracy, and
effective interval used for the capture. It omits latitude, longitude,
elevation, timezone, and the coordinate-derived canonical hash because the
complete immutable snapshot is protected in CameraAgent local state. A
coordinate-free hash of ID and version is used only as a processing
compatibility axis. Absence means location is unknown; existing captures are
never assigned the current location.

`descriptor.layout.readout`, `storedCodeTransform`, and `levelCodeSpace` are
additive optional v2 fields. Readout records native dimensions, native-coordinate
ROI, integer bins, a versioned bin algorithm, and CFA origin. The stored-code
transform distinguishes identity, right-aligned, left-shifted, and full-range
scaled samples; level code space states whether black and white levels use
native-sample or stored-container units. A full-depth existing byte-aligned layout
has unambiguous identity/stored-container defaults without changing its JSON.
A lower-depth layout that omits either fact is rejected as ambiguous; readers
must not infer the missing facts from free-form metadata.

All snapshot longitude values use decimal degrees east-positive in `[-180, 180]`;
west longitude is negative. The deployment-location version and canonical hash
freeze that interpretation. Capture provenance remains coordinate-free so the
manifest does not disclose coordinates.

Location intervals are half-open. An open-ended captured snapshot remains
immutable; when a later version is activated, protected CameraAgent history
records the new version's effective start as the prior version's supersession
boundary. This closes the operational interval without changing hashes already
referenced by older captures.

## Descriptor

The reconstruction descriptor records:

- stable agent, rig, module/source, capture, artifact, and ordered
  source-artifact identities;
- a positive per-agent capture sequence whose restart-safe allocation belongs
  to CameraAgent infrastructure;
- requested UTC deadline, module-reported exposure start/end, readout
  completion, optional setpoint application, and durable ingress UTC instants;
- requested and effective exposure, gain, offset, setpoint, and temperature;
- capture-time rig, calibration, mask, sensor, and processing profile
  name/version/SHA-256 identities;
- width, height, row stride, pixel format, byte order, sample/container depth,
  packing, CFA, known levels and their code space, stored-code transform, native
  ROI/binning geometry, and exact payload length;
- artifact role, non-empty variant, creation time, media type, payload SHA-256,
  and ordered lineage;
- descriptive recipe name, semantic version, implementation version, canonical
  options, and options SHA-256;
- optional coordinate-free capture-time deployment-location provenance.

New captures may also retain `CaptureCycleEvidence`: cadence mode and start
reason, host module-call time, exposure/gain ownership, solar regime, observed
inter-exposure gap, sparse-meter phase and sample/byte counts, the active and
decided setpoints, bounded decision reason, and ingress-handoff start. The
module-call time is a host observation; a deterministic virtual exposure may be
timestamped at its requested simulated deadline before that host observation.
Elapsed scheduling still uses monotonic timestamps rather than these UTC facts.
The optional `cycleEvidence.acquisitionAttemptId` is a non-empty, host-issued
correlation token for acquisition work requested for this capture. Raw publication
retains it unchanged, including when the work settles after exposure starts.
Omitting it preserves the legacy serialized descriptor and hash. CameraAgent owns
the associated leased operations and their recovery; consumers do not infer the
token or its outcome from timestamps. See the
[environmental adapter runbook](../runbooks/environmental-source-adapters.md).
The optional `cycleEvidence.environmentalUnavailable` is omitted when false.
When true, it requires a non-empty `acquisitionAttemptId` and records a terminal
capture-specific fence for before-capture sources after the shared two-second
writer deadline or preparation queue refusal. It is committed atomically with raw
admission, survives restart, and cannot be cleared by a late receipt. Periodic
sources retain their ordinary association behavior. The optional
`cycleEvidence.environmentalBeforeCaptureSources` snapshots the 1–128 distinct,
nonblank source IDs (each at most 128 characters) and requires an attempt ID.
New captures retain this list so later configuration cannot change the fence;
older evidence without the list uses the configured before-capture sources.
`cycleEvidence.monotonicStartJitter` and the observed host-start gap remain
nonnegative when the wall clock is corrected. A requested UTC deadline or a
setpoint applied during the preceding cycle may therefore compare later or
earlier than another wall-clock field without changing monotonic cadence.
`timing.durableIngressUtc` is sampled after the immutable raw payload has been
atomically published, flushed, and directory-synced. The raw-ingress journal's
`committed_unix_ms` is the injected-clock observation made inside the SQLite
transaction immediately before the capture, context, and lane rows are inserted.
Only a successful transaction commit produces a durable-success receipt or
telemetry event; the pre-commit timestamp is not itself a success inference.
Caller cancellation is honored through admission and immediately before capture
sequence reservation. Reservation is the durable publication boundary: after it
begins, payload, sidecar, and journal publication converge without the caller's
cancellation token. This prevents an unpublished canceled capture from silently
consuming a temporal-window position and prevents reuse of a sequence that may
already be visible in immutable evidence. A retry of the stable capture identity
returns that same sequence and evidence.

Raw artifacts have no source artifacts. Derivatives require at least one source;
source order is significant and duplicate or empty identifiers are invalid.
Capture IDs, artifact IDs, and source-artifact IDs occupy distinct identity
roles. `ArtifactDescriptor.SourceId` identifies the module or operation that
produced that artifact and is intentionally separate from both capture identity
and the capture-time sensor profile.
Current byte-layout validation accepts 8-bit Mono8 and RGB24 payloads plus 8-,
10-, 12-, 14-, or 16-bit meaningful Mono16 and RGGB16 samples in 16-bit
containers and either little- or big-endian byte order. Explicit readout geometry
must fit the native sensor, divide exactly by its bins, and produce the declared
output dimensions. RGGB output currently requires an aligned native CFA origin
and unbinned readout; unsupported CFA-preserving binning, packing, or byte order
fails explicitly rather than being silently converted.

## Determinism

Manifest JSON uses camel-case property names and string enum values. Recipe
option object keys are sorted ordinally at every nesting level before hashing or
serialization; array order is preserved. The v2 idempotency key hashes the
canonical reconstruction descriptor, so moving an unchanged payload does not
change logical identity while a variant, recipe, lineage, profile, layout, or
checksum change does. Non-null cycle evidence and location provenance also
participate in descriptor identity. The coordinate-free location identity is a processing
compatibility axis, so a location-version change starts a new rolling or window
history. A retry of legacy evidence remains legacy and never rewrites an old
sidecar merely to add newly available fields.

`FrameReconstructor.TryReconstruct` validates the descriptor and exact payload
length, verifies SHA-256 by default, and wraps the caller's original
`ReadOnlyMemory<byte>`. It does not repack, byte-swap, demosaic, copy, or dispose
the payload. The caller retains ownership and must keep the backing memory valid
and must not mutate it while storage or a reconstructed frame is using it.
Stream checksums use
`PayloadChecksum.ComputeSha256Async` and do not materialize a second frame-sized
buffer.

## Validation

Validation returns a stable reason code and field path. Reason-code families are
`schema.*`, `identity.*`, `capture-sequence.*`, `timing.*`, `controls.*`,
`cadence.*`, `metering.*`,
`layout.*`, `artifact.*`, `lineage.*`, `profile.*`, `recipe.*`, `checksum.*`,
`path.*`, and `payload.*`. Human-readable exception text is not a protocol.

The canonical correctness and performance harnesses are
`ReconstructableCaptureContractTests`, `ReconstructableFrameContractTests`, and
`CaptureContractPerformanceTests`. The performance harness executes W1 and W2
with five warm-ups and 30 measured operations and writes ignored evidence to
`TestResults/issue-92/contracts-performance.json`.
