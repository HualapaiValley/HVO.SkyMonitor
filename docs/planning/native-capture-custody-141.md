# Native capture custody

> **Status: Future backlog design specification (`#141` remains open outside the current Virtual-First milestone; no new proprietary decoder runtime or Silo schema change is authorized by this document).**

Standalone CameraAgent owns admission, native-source custody, canonical decode
and derivative retrieval. All new decode and codec work for this design
belongs to future RM-007. The Silo layout and release lifecycle belong to
#1964. Certification, package lifecycle and bounded extension execution for
third-party installable formats belong to #140.
[#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141) ·
[#1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) ·
[#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140) ·
[Future roadmap](../roadmap.md#future)

## Native custody and canonical decode

```text
immutable camera-native source
  -> versioned built-in or #140-certified decoder
  -> canonical linear processing frame
```

The source and the frame are distinct immutable artifacts. CameraAgent assigns
the capture and source identities and durably admits the exact bytes before
requesting decode. The admission boundary follows `RawCaptureIngress`, which
commits the journal after the durable payload and sidecar. Format candidates
include vendor-proprietary camera-raw formats such as CR3, NEF and ARW and openly
specified formats such as DNG. Support is qualified per camera, container
revision and sensor mode. Choose exactly one built-in or #140-certified decoder
for a validated container and image selection. Treat filename extensions and
declared media types as hints.
[2026-09-16 #141 scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141#issuecomment-5704103685) ·
[2026-10-20 #141 scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141#issuecomment-6298539902) ·
[Acquisition and raw evidence](../project-plan.md#33-acquisition-and-raw-evidence) ·
[Raw ingress](../../src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/RawCaptureIngress.cs) ·
[Silo admission boundary](cameraagent-silo-cutover.md#51-durable-admission-boundary)

| Record | Required immutable facts |
| --- | --- |
| Native source | Instance, rig, module/source, capture, sequence and artifact identity. Original extension, reported media type and validated media type. Native format, version and relevant camera/container variant, with an explicit unknown or ambiguous classification when identification fails. Exact byte length and SHA-256 of the complete camera payload. Capture-time camera make, model, firmware and sensor mode when reported, acquisition times and exposure, gain, offset, temperature and readout metadata. Preserve the original embedded metadata in the payload and distinguish reported facts from parser observations. Record unavailable facts as unknown. |
| Decode request and outcome | Ordered input artifact revisions and digests, with the native source first. Pin the selected image or plane, decoder ID and version, options schema, canonical effective options and their SHA-256, and ordered algorithm IDs and versions. Also pin the built-in decoder's implementation version and host release build digest or the third-party installable decoder's #140 package SHA-256. Record attempt status, stable reason, and the output artifact revision, descriptor hash, byte length and SHA-256 on success. Each result references the exact native artifact and any separately pinned interpretation inputs. |

Materialize option defaults before hashing canonical JSON. Sort object keys,
preserve array order and reject duplicate keys or invalid options. Freeze the
request before execution. A retry of the same request converges on the same
logical result or reports a conflict. A different source revision, plane,
decoder, algorithm or effective option set gets a distinct identity.
CameraAgent retains the pinned built-in release build and its identity or the
#140-certified package and its pinned dependencies for historical work.
Built-in decoders ship directly with the host release. The #140 activation and
revocation policy governs third-party installable decoders. Report an explicit
unavailability outcome if the pinned decoder cannot run.
[Recipe identity](../contracts/processing-recipes-v1.md#identity) ·
[Canonical JSON](../../src/HVO.SkyMonitor.AgentCore/CaptureContractJson.cs) ·
[#140 certification](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140)

## Reconstruction-complete frame

Use `ReconstructionDescriptor` for the frame. It carries capture identity and
timing, requested and effective controls, capture-time rig, sensor, calibration,
mask and processing profile identities, and location provenance when available.
Its `ArtifactDescriptor` binds role, variant, media type, checksum and ordered
immediate lineage.
The raw-evidence role in the existing descriptor requires zero sources.
A lineage-bearing decode needs a derived identity and an explicit compatible
input selector. Reserve raw source evidence for the exact camera-produced
payload. Demosaicing, stretching, correction and lossy conversion produce
derivatives. A camera's already lossy or processed payload can be preserved as
received with its limitations recorded and excluded from lossless raw science.
[Capture manifest descriptor](../contracts/capture-manifest-v2.md#descriptor) ·
[Descriptor validation](../../src/HVO.SkyMonitor.AgentCore/ReconstructionDescriptors.cs) ·
[Processing inputs](../contracts/processing-recipes-v1.md#inputs-and-outcomes)

The `FrameLayoutDescriptor` must pass layout and consumer validation.

| Descriptor facts | Acceptance at the canonical boundary |
| --- | --- |
| Dimensions and payload | Record width, height, row stride, pixel format, byte order, packing, sample and container depths, exact length and SHA-256. Require byte-aligned samples, checked minimum stride and length equal to stride times height. The live layouts support 8 bits per sample in 8-bit containers and 8, 10, 12, 14 or 16 meaningful bits in 16-bit containers. Validate bytes against length and digest before publication. |
| Code and levels | Pin `FrameStoredCodeTransform` and `FrameLevelCodeSpace` together. `IdentityV1` requires equal depths. `RightAlignedV1` can hold lower-depth codes. `LeftShiftedV1` and `FullRangeScaledV1` require lower meaningful depth, and built-in frame validation requires `StoredContainer` levels for those mappings. For `NativeSample` and `StoredContainer` respectively, bound reported black and white levels by meaningful and container depth. Require finite ordered levels where supplied and trustworthy thresholds for recipes that use them. Existing full-depth layouts may omit the pair. Emit it explicitly on new decoded frames. |
| Sensor geometry | Record native dimensions, native-coordinate ROI, exact X/Y bin factors, versioned binning algorithm and CFA origin. ROI bounds and bin divisions must reproduce the output dimensions. The live RGGB layout requires unbinned, phase-aligned readout when geometry is supplied. Record row/column order and any lossless reorder or unpacking in the pinned decode algorithms. Reject unrepresentable CFA or level semantics. |
| Consumer compatibility | Test the descriptor and the exact consuming recipes. The general layout validator also permits big-endian 16-bit layouts and `BayerRggb8`. `BuiltInProcessingRecipes` frame validation accepts `Mono8`, `Rgb24` and little-endian `Mono16` or `BayerRggb16`. A first decode profile targets sample-preserving mono or RGGB data with a supported layout. Format recognition alone gives no recipe eligibility. |

Use the capture-manifest layout and reconstruction checks as the existing frame
boundary. The native container is verified separately and needs no fabricated
pixel description. [Layout validation](../../src/HVO.SkyMonitor.AgentCore/ReconstructionDescriptors.cs) ·
[Frame reconstruction](../../src/HVO.SkyMonitor.AgentCore/FrameReconstructor.cs) ·
[Built-in recipe validation](../../src/HVO.SkyMonitor.Processing/BuiltInProcessingRecipes.cs)

`ZwoAsiCameraModule` reads full-frame, bin-1 RAW16 mono or RGGB with
`OpaqueContainerV1`, `StoredContainer` levels 0 and 65535, and an unknown
ADC-to-container mapping. Those bytes remain valid acquisition evidence.
`BuiltInProcessingRecipes` rejects the opaque transform at its frame-validation
boundary, and `FrameWhiteThreshold` cannot derive a sensor white threshold
from it. Preserve that distinction when evaluating new native formats.
[ZWO RAW16 profile](../../src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/ZwoAsiCameraModule.cs) ·
[White-threshold rules](../../src/HVO.SkyMonitor.AgentCore/FrameWhiteThreshold.cs)

## Quarantine, isolation and retry

Fail closed on unknown, ambiguous, corrupt or unsupported containers, invalid
layouts, unavailable pinned decoders and decoders outside the approved built-in
or #140-certified set. Give operators stable, versioned reason codes that
distinguish these cases from transient storage or capacity failure. Record the
attempt and quarantine disposition against the exact source revision. Keep the
admitted native bytes and their metadata retrievable as protected evidence.
Quarantine suppresses derivative publication and automatic retry for terminal
input errors. Requalification with a newly supported built-in or newly approved
#140-certified decoder is an explicit request against the same immutable source.

Decode is optional work after durable admission, with its own bounded queue,
concurrency, input/output size, memory, scratch, CPU and time budgets. Only
allocate from validated dimensions and lengths. Keep acquisition and unrelated
lanes independent of decoder backlog, timeout, crash and cancellation. Stage
outputs privately and publish only after a complete frame, digest, descriptor
and lineage validate. On interruption, discard incomplete output, preserve
the custody record and resume only the same pinned request under CameraAgent's
durable authority. Require containment and recovery proof before activation.
Use #140's execution boundary for extension code and the project plan's
archived-replay-only rule for the local replay runner. A future external
live-processing topology requires explicit architecture approval.
[Project boundaries and replay](../project-plan.md#32-project-boundaries) ·
[Processing outcomes](../contracts/processing-recipes-v1.md#inputs-and-outcomes) ·
[#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140)

## Silo and release boundaries

In a future implementation, place native and canonical full-fidelity bytes
in the existing Silo full-fidelity class as separately identified members.
Bind logical revisions to exact length, SHA-256 and immutable provenance.
The store, bucket, key and version identify a physical copy. Use the
instance-owned durable spool, SQLite admission and catalog, and authenticated
Silo publication journal. A group becomes visible only after exact-version
verification and persistence qualification. A verified archive copy or remap
keeps logical identity and content digest. Reuse the current storage bindings
and one-writer fence. Version any new typed source evidence through the Silo
owner. The current raw-evidence manifest describes a reconstructable frame.
[Silo placement and identities](cameraagent-silo-cutover.md#4-new-layout-data-model) ·
[Silo publication](cameraagent-silo-cutover.md#5-admission-staging-and-publication-boundaries) ·
[Capture manifest schema](../contracts/capture-manifest-v2.md#supported-schema)

Keep source and output retention independently configurable by role, recipe and
format. Active decode and reprocessing hold their required inputs. Archive and
expiry use Silo policy and verified surviving copies. Quarantine alone conveys
no deletion authority. Track whether a retained derivative can be reopened and
whether its inputs and pinned built-in or #140-certified decoder still allow
recomputation. Serve only authorized content from an eligible exact locator with
bounded streaming, range support and checksum verification. Expose the full
artifact digest for partial reads. [Silo dependency closure](cameraagent-silo-cutover.md#6-dependency-closure-availability-and-reopen) ·
[Silo retention](cameraagent-silo-cutover.md#7-holds-writer-generations-retention-and-recovery) ·
[Artifact retrieval](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentArtifactEndpoints.cs)

`0.10.0-beta.1` starts `cameraagent-silo-state-v1` on a fresh install and empty
storage. The install contract permits editing initial migration and baseline
definitions before that release ships. This future design stays outside that
baseline window. Preserve the shipped EF migration, model snapshot and SQLite
baseline definitions and add forward migrations for any later schema change.
Qualify upgrade, data-preserving reinstall and rollback with populated native,
derived, quarantined and archived state. The retained previous image must read
the resulting state or have a verified compatible-state restoration procedure
that accounts for writes since upgrade. Prove interrupted upgrade recovery with
the small-store checkpoint and prove exact Silo evidence remains reachable or
has an explicit disposition through rollback. The image upgrade path never
copies bulk Silo data. [Install contract §6](../hvo-install-contract.md#6-upgrade-and-rollback)

## Future acceptance evidence

- Use full-resolution licensed DSLR and proprietary fixtures from the chosen
  camera and mode matrix. Compare original, admitted and retrieved length and
  SHA-256. Independently verify sample codes, layout, CFA, levels, readout
  geometry, mapped capture metadata (timing, exposure, gain, offset, temperature,
  camera identity), and complete ordered lineage for each qualified decode.
- Replay the same source revision with the same pinned built-in release build or
  #140 package and effective options across restart and decoder updates. Compare
  output bytes and descriptor identity in the qualified environment. Exercise
  an unavailable pinned build, package loss and #140 revocation, ambiguous
  selection, malformed and unsupported input, size limits, cancellation, worker
  crashes and interruption before and after publication. Verify the native
  evidence is still retrievable and no partial derivative becomes visible.
- Under concurrent live capture, measure memory and RSS, bytes read and written,
  scratch and retained storage, CPU, latency, throughput and backlog. Prove
  decoder load stays within its configured budgets and other lanes keep their
  qualified behavior. Exercise exact-version reads and denied, mismatched and
  expired reads, and the populated-state lifecycle if a schema changes.

Fixture selection, implementation and qualification remain tracked by [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141).
