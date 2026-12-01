# Built-in export options and future encoder contracts

> **Status: Future backlog design specification (`#141` remains open outside the current Virtual-First milestone; no new proprietary decoder runtime or Silo schema change is authorized by this document).**

Standalone CameraAgent owns export selection, execution, publication and
retrieval. Additions to the codec and encoder set described here belong to
future RM-007. Use the delivered layered product contracts for composition,
the Silo contract for durable products, and #140 for installable format
certification and package lifecycle. [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141) ·
[#433](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/433) ·
[#436](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/436) ·
[#1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) ·
[#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140)

## Delivered CameraAgent surfaces

### Display and Gallery

`JpegImageCodec` inspects, decodes and encodes JPEG. The on-demand Gallery
preview emits display-adjusted JPEG, and the download menu also offers the
artifact's original bytes. `PngImageCodec` inspects and decodes supported static
PNG. The artifact endpoint can serve retained JPEG, PNG and WebP inline on
request, and the product detail uses the retained image.
[JPEG codec](../../src/HVO.SkyMonitor.Imaging/JpegImageCodec.cs) ·
[PNG codec](../../src/HVO.SkyMonitor.Imaging/PngImageCodec.cs) ·
[Artifact endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentArtifactEndpoints.cs) ·
[Gallery download menu](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/GalleryDetail.razor.cs) ·
[Product detail](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/ProductDetail.razor.cs)

### Scientific capture downloads

The Gallery export introduced by PR #2146 takes a verified retained raw
`Mono8`, `Mono16`, `BayerRggb8` or `BayerRggb16` artifact from the named capture.
The writers preserve stored sample values and CFA phase. The route offers
these three encodings. [PR #2146](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2146) ·
[Supported inputs and encoding identities](../../src/HVO.SkyMonitor.Imaging/Scientific/ScientificCaptureExport.cs)

| Format | Delivered representation |
| --- | --- |
| `.fits` · `image/fits` | Uncompressed primary image HDU. For unsigned 16-bit data the writer uses FITS big-endian storage with `BSCALE=1` and `BZERO=32768`. [FITS writer](../../src/HVO.SkyMonitor.Imaging/Scientific/FitsScientificWriter.cs) |
| `.fits.fz` · `application/fits` | Lossless tiled FITS binary-table extension using `GZIP_1` with an empty primary HDU. Rice compression is outside the delivered format set. [FITS writer](../../src/HVO.SkyMonitor.Imaging/Scientific/FitsScientificWriter.cs) |
| `.xisf` · `application/xisf` | XISF 1.0 with an uncompressed UInt8 or UInt16 image attachment and a SHA-256 attachment checksum. `XISF:CreationTime` comes from artifact creation time. [XISF writer](../../src/HVO.SkyMonitor.Imaging/Scientific/XisfScientificWriter.cs) |

The current export receipt identifies the encoder (`hvo-fits` or `hvo-xisf`)
and its version and options, the source capture and artifact, and the output
length and digest. Metadata carries exposure UTC,
effective exposure and camera control gain, row order, CFA and source
identity. Capture location comes from captured provenance when available.
Descriptive site and observer names come from the export-time profile.
Include WCS only for a retained measured mapping matching source artifact ID,
payload SHA-256 and descriptor SHA-256, and whose geometry is representable.
`CelestialWcs` represents undistorted perspective optics with `TAN` and
undistorted equidistant, equisolid, orthographic or stereographic fisheye optics
with `ARC`, `ZEA`, `SIN` or `STG`, respectively. An equidistant fisheye with a
nonzero cubic radial distortion term within ±0.5 uses `ZPN`. Any other radial
distortion, or an absent, mismatched or invalid solve, yields no WCS.
[Scientific metadata](../../src/HVO.SkyMonitor.Imaging/Scientific/ScientificExportMetadata.cs) ·
[Source and solve verification](../../src/HVO.SkyMonitor.CameraAgent.Common/Gallery/CameraAgentScientificExports.cs) ·
[WCS projection](../../src/HVO.SkyMonitor.Astronomy/Astrometry/CelestialWcs.cs#L8-L31)

Gallery offers explicit unavailable reasons, including missing, quarantined,
unverified, unsupported, oversize, expired and non-raw selections. The host
limits the source to 512 MiB and two concurrent downloads, stages the encoding
in bounded private disk scratch, and checks exact source length and SHA-256
before serving. The route requires `OperationsReadV1` and supports GET, HEAD,
byte ranges and checksum ETags. [Gallery download menu](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/GalleryDetail.razor.cs) ·
[Export staging](../../src/HVO.SkyMonitor.CameraAgent.Common/Gallery/CameraAgentScientificExports.cs) ·
[Gallery authorization](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentGalleryEndpoints.cs) ·
[Scientific downloads](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentScientificExportEndpoints.cs)

### Nightly still products

CameraAgent publishes keograms, star trails and daily summaries as immutable
Silo products with a full-fidelity payload cataloged as `.bin`, a JPEG
rendition and JSON provenance. The still-product API serves JPEG renditions
and JSON provenance through authenticated GET and HEAD with SHA-256 checksums,
strong ETags and byte ranges. CameraAgent verifies the full-fidelity payload's
checksum when reopening it for processing. Future exports of these
multi-exposure products must pin contributing integration and how it was counted.
[Nightly product storage](../../src/HVO.SkyMonitor.CameraAgent.Common/NightlyProducts/SqliteNightlyProductStore.cs) ·
[Still product endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentStillProductEndpoints.cs#L45-L90) ·
[Future encoder provenance](#future-versioned-output-encoders)

### Time-lapse and animation

The shipped CameraAgent generator uses `FFmpegTimeLapseEncoder` with its
software H.264/libx264 profile to produce hourly MP4. The daily assembler
stream-copies compatible hourly packets and verifies their order and timing.
Jobs freeze the source plan, timing and renderer version. The encoding evidence
pins the FFmpeg and ffprobe identities and records prepared-image and packet
proofs. Silo retains the resulting videos and the time-lapse API serves video
and provenance. The player recognizes GIF and WebP animated images.
[Generator](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeLapses/TimeLapseGenerator.cs) ·
[FFmpeg encoder](../../src/HVO.SkyMonitor.Video.FFmpeg/FFmpegTimeLapseEncoder.cs) ·
[Daily assembly](../../src/HVO.SkyMonitor.Video.FFmpeg/FFmpegTimeLapseEncoder.Assembly.cs) ·
[Time-lapse endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentTimeLapseEndpoints.cs) ·
[Player](../../src/HVO.SkyMonitor.CameraAgent/Components/Presentation/TimeLapsePlayer.razor.cs) ·
[Time-lapse execution](../runbooks/time-lapse-generation.md#execution-boundary)

### Archive and evidence delivery

CameraAgent serves retained originals as checksum-bound content with
authenticated range reads. Its lifecycle endpoints can stream an optional Silo
archive member by publication receipt and artifact revision. Focus-session
export is a scoped example of an authenticated, verified JSON evidence download.
These reads preserve stored bytes. A future portable archive product must have
its own manifest and encoding identity. The Silo archive remains the owner of
replica custody and recovery. [Artifact endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentArtifactEndpoints.cs) ·
[Silo archive read contract](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/ICameraAgentSiloArchive.cs) ·
[Lifecycle endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentLifecycleEndpoints.cs) ·
[Focus-session export](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentFocusSessionEndpoints.cs)

## Future versioned output encoders

Bind each request to an exact base artifact revision, zero or more compatible
ordered structured layers, a composition profile and compositor version, and
one encoder. Pin the presentation manifest, layout and coordinate identities,
layer schemas, renderer and styles, order, blend and opacity where applicable.
Use a profile with an explicit identity operation for outputs requiring zero
layers. Mark the result as flattened, layered with a manifest, or metadata-only.
Keep scientific exchanges unannotated by default. An incompatible layer,
missing base or unsupported profile fails selection before encoding.
[Layered contracts](../../src/HVO.SkyMonitor.Processing/LayeredPresentationContracts.cs) ·
[Materialization](../../src/HVO.SkyMonitor.Processing/PresentationProcessingProducts.cs)

| Product | Planned selection and limits |
| --- | --- |
| Display | JPEG for compact previews. Qualify a lossless PNG encoder profile for previews or overlays, including its color and alpha rules. Select WebP explicitly if added, including its loss policy. Record any stretch, resize, flattening or lossy compression as derivative provenance. |
| Scientific exchange | Reuse the shipped FITS, GZIP_1 and XISF 1.0 profiles. Consider high-bit-depth lossless TIFF and separately versioned compression profiles, including compressed XISF. Use XISF as the format name and confirm the intended compression variants under #141. Qualify proprietary output through #140. Make bit depth, sample representation, metadata and projection support explicit per format. |
| Archive | Choose a manifest-bearing export that can stream versioned native evidence and its approved derivatives with their roles, lineage and digests. Define canonical entry order and preserve the exact bytes of every evidence member. |
| Animation and time-lapse | Consider bounded short GIF and other animation profiles with explicit timing, dimensions, palette/loss policy and frame limits. Reuse the shipped hourly/daily MP4 pipeline. A new video profile or nightly window needs pinned container, codec, timing, gap behavior and ordered input selection. |

In-repo built-ins have a versioned implementation identity tied to their
release build. An installable encoder consumes #140's approved package,
signature, compatibility and revocation decisions. Pin encoder ID, version
and exact package or build digest and relevant dependency or binary digests.
Materialize defaults, validate the options schema and SHA-256 hash the
canonical options JSON with sorted object keys and preserved array order.
Bind the logical output identity to those facts, the composition request and
its ordered input identities. Retain the pinned package and options needed for
authorized historical work. An unavailable or blocked version yields an
explicit outcome for that request. [Recipe identity](../contracts/processing-recipes-v1.md#identity) ·
[#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140)

The published record carries media type, extension, role, output length and
SHA-256, recipe and encoder identities, canonical options and their hash,
profile compatibility, ordered immediate source revisions and digests, and
loss or flattening disposition. Preserve links back to native custody where
applicable. For multi-exposure products pin contributing integration and how
it was counted, and for sequences pin the UTC source window and output
timeline. Freeze all byte-affecting metadata, including descriptive site
fields and creation time, in the request. Carry WCS only when the verified
solve applies to the exact output pixel grid or a proven geometry transform.
Record the solve and descriptor digests when used and an omission reason when
the projection is absent, mismatched or unrepresentable.

CameraAgent opens approved inputs under retention holds and grants the
encoder bounded streams without provider credentials. It verifies output
length, digest, media, provenance and format conformance in private staging
before publication. Durable products use Silo roles, exact-version reads and
configured archive and expiry. Serving requires authorization, streaming and
range support for large artifacts, checksum verification and a digest for the
full representation. Cancelled or failed encodes release scratch and publish
no partial result. [Silo publication](cameraagent-silo-cutover.md#5-admission-staging-and-publication-boundaries) ·
[Silo retention](cameraagent-silo-cutover.md#7-holds-writer-generations-retention-and-recovery)

## Future conformance evidence

- Compare repeat output bytes and SHA-256 for identical pinned inputs,
  metadata, options and runtime, including after restart and after activating
  a newer encoder. Show that changed defaults, package, selected layers or
  source order produce distinct identities. Where platforms differ, qualify
  each byte-deterministic profile independently and compare decoded semantics.
- Use independent readers to compare every stored sample for lossless
  scientific output, including representative 8-bit and 16-bit mono and CFA
  fixtures. Check precision, orientation, levels, provenance and WCS against
  pinned references, including edge points and absent or invalid solves.
  Check lossy renditions against declared numerical tolerances. For animation
  and time-lapse compare frame order, packet or frame timing, gaps, duration
  and declared dimensions.
- Verify content, HEAD, range and conditional requests against the published
  digest. Test unauthorized, corrupt, missing, expired and incompatible input,
  cancellation, retry and restart. Verify the originals stay intact and a
  failed export never yields a published representation.
- Measure full-resolution concurrent workloads for peak memory, CPU, I/O,
  scratch, output storage, throughput, latency and backlog, including concurrent
  acquisition. Demonstrate the configured limits and stable overload outcomes.

Format selection and implementation acceptance remain tracked by [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141).
