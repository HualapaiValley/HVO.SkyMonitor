# CameraAgent extension package certification and lifecycle

> **Status: Future backlog design specification (`#140` remains open outside the current Virtual-First milestone; no runtime extension loading or marketplace activation is authorized by this document).**

## Scope and ownership

`RM-006` gives a future standalone CameraAgent a way to install certified
processing capabilities and change their use without rebuilding or redeploying
the application. CameraAgent owns trust, package custody, scope authorization,
execution admission, and publication. Host-neutral processing contracts and
deterministic fixtures belong in Processing. Astronomy and Imaging retain their
algorithm ownership, and AgentCore retains its capture and artifact contracts.
The [roadmap](../roadmap.md#future) and [standalone backlog direction in #1848](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1848)
define the release boundary for [#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140).

`#140` governs third-party extension package execution. Only host-owned
adapters consuming signed definitions and data may run in-process under this
contract. The adapters expose the processing contracts below and enforce
operation, memory, and result limits. Certification must show that each
admitted representation can be interrupted at a bounded checkpoint and cannot
allocate or schedule work outside its budget. A publisher signature
authenticates bytes. A CLR load context separates dependency resolution.
Executable extension code requires fault containment through the separately
qualified [external bridge](extension-bridge-conformance-140.md). Keep package
execution off raw admission, device control, and required live graph paths.

Track reconciliation of the earlier operator-trusted `#140`-certified in-process
code references in the Fireball V2 [architecture](../projects/fireball-detection-v2-architecture.md#51-assets-and-trust-boundaries)
and [research](../projects/fireball-detection-v2-research.md#5-reuse-versus-reimplement-decision-ledger)
as a separate documentation follow-up to [#143](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/143).

## Signed package and certification record

| Required field | Admission rule |
| --- | --- |
| Manifest schema, extension ID, publisher | Version the manifest schema independently. Use a stable, publisher-qualified extension ID. Bind the publisher identity and signing key to local trust policy. An extension ID cannot be reassigned by an install or a key rotation. |
| Package version and capabilities | Require canonical SemVer 2.0.0 without build metadata in the package version. Prereleases require explicit certification. Record the exact capability family version, recipe alias, recipe semantic and implementation versions, typed inputs and outputs, and granted scopes. Reserve built-in aliases. |
| SDK compatibility | Declare a bounded extension SDK SemVer range and certified host runtime, OS, architecture, and capability versions. The installed host must satisfy the range and match a certified compatibility tuple. Resolve only the pinned dependencies bundled for that tuple. |
| Content and license | Record exact archive length and SHA-256, every member's digest and size, the dependency inventory, the package license and terms, and dependency license notices. Verify the staged archive and its members before the package becomes selectable. |
| Signature and attestation chain | Require the approved publisher's detached signature over the canonical manifest and exact archive length and digest, and an independent certification attestation over that signed identity. Chain both to authorized trust roots. Bind certificate and key IDs, validity interval, certified capabilities, compatibility, resource limits, and the conformance evidence digest. |
| Configuration schema | Bind the canonical UTF-8 JSON Schema (Draft 2020-12), its SHA-256, defaults, and canonicalization rules to the same signed manifest. Resolve references within the signed schema bundle. Require explicit types, bounds, and a declared rule for each property. |

Use bounded, inert staging for inspection. Reject unsafe archive members
(including links and ambiguous names), unexpected dependencies, unknown schema
or signature algorithms, missing licenses, and unqualified capabilities before
executing any package content. Preflight rejects unsigned, altered, expired,
revoked, blocked, duplicate, and SDK-incompatible packages. A publisher, version,
or alias collision cannot replace an existing package. Replaying the same
install command with the same identity returns its recorded result. A new
command to install an already registered ID and version is a duplicate, even
when it supplies the same bytes.

Certification covers contract validation, license and dependency review,
repeatable outputs and lineage, bounded resource use, and failure isolation on
each declared compatibility tuple. Authenticated owner operations set trust
policy and select capabilities. A future marketplace may distribute only
certified in-process packages with verifiable attestations. CameraAgent applies
the same local checks to marketplace and offline packages. Use an authenticated,
locally retained trust snapshot with a bounded validity interval so normal
standalone operation needs no registry or marketplace connection.

### Revocation and blocking

Accept authenticated issuer revocations and owner blocks for a publisher,
signing key, certification, or exact package digest. Persist a monotonic trust
revision with issuer, scope, effective time, and safe reason. Refuse stale or
rolled-back trust updates. An unavailable, expired, or unverifiable trust
snapshot denies extension use while built-in work continues. Recheck trust and
match the running host's compatibility tuple against the package certification
at activation, claim, invocation, and final publication. When a block takes
effect, withdraw the selection, fence active attempts against publication, and
signal cancellation at the next bounded checkpoint. Settle affected work through
the existing host-owned disposition path and preserve its pins and source
evidence. Verify the trust revision and compatibility match at the same
publication boundary that verifies the attempt, fencing late results when a
check fails.

Keep previously accepted bytes, lineage, and the certification decision on
record. Surface subsequent trust changes separately in operator history.
Restoring permission requires a fresh valid decision for the exact bytes and
an explicit owner action. A compromised package's replacement has a new identity
and runs only under a new explicit job or configuration revision.

## Configuration and immutable execution identity

Resolve the effective rule in order from **CameraAgent instance → camera → rig
→ profile → lane → local recipe policy**. Each selector is evaluated within its
parent bindings. An unmatched rule cannot affect another rig or CameraAgent.
An unset rule inherits and no matching opt-in defaults to disabled. A narrower
rule can refine permitted values and tighten limits. A denial, trust block, or
capability ceiling at any ancestor constrains every descendant. A recipe must
select the exact registered capability. Validate the whole resolved policy and
candidate graph before changing the active revision.

Resolve signed defaults and permitted overrides into one typed configuration.
Reject duplicate or undeclared keys, unsupported values, external references,
and secrets. Normalize numbers through the declared types and scales using
invariant formatting, then use ordinal property order and preserve array order.
Persist the exact canonical UTF-8 bytes and compute SHA-256 using the behavior of
[`CaptureContractJson.ComputeCanonicalJsonSha256`](../../src/HVO.SkyMonitor.AgentCore/CaptureContractJson.cs#L53).
The canonicalization and schema versions travel with the preimage. Policy and
trust revisions record which scope admitted the configuration. They cannot
reinterpret the saved configuration on a retry.

Before work becomes claimable, pin the extension ID, exact SemVer, package
SHA-256, configuration SHA-256 and preimage, schema and capability versions,
recipe definition and plan identity, and the ordered immutable inputs. Record
certification and publisher identity and applicable composition, renderer,
style, or format identities. Add the package and configuration tuple to the
future versioned recipe provenance that feeds
[`ProcessingIdentity.CreateRecipeIdentity`](../../src/HVO.SkyMonitor.Processing/ProcessingIdentity.cs#L14).
The host derives output identity from role, variant, the resulting recipe
identity, and ordered lineage, and verifies output bytes separately. Retain
these pins with every accepted extension output. Existing built-in and historical
jobs without extension bindings keep their original identities and resolution.
Resolve retries and explicit reproducibility runs from retained pins, even after
activation changes. Missing or currently untrusted exact bytes give an explicit
unavailable disposition. A running host outside the package's certified tuple
gives an unavailable disposition with a distinct, stable host incompatibility
reason, even when the exact bytes are present and trusted. Preserve the original
evidence and perform zero extension invocations in each case.

Hold the package, its exact dependencies, and configuration preimage while a
queued or active job, retained output, or retained historical replay requires
them. Establish the hold with admission and keep it across recovery. Reconcile
holds with the owning durable records after restart before reclamation. A disk
budget denies additional staging or admission before it can evict pinned data.
Extension custody belongs to CameraAgent and must respect the
[Silo cutover boundary in #1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964)
and [Silo dependency holds](cameraagent-silo-cutover.md#71-hold-model).
Package rollback changes an extension selection within that instance. A
CameraAgent image upgrade, rollback, or data-preserving reinstall triggers
re-evaluation of every active and staged selection and every admitted pin
before the next admission or claim. CameraAgent matches the running host's
compatibility tuple against each package's certification and marks incompatible
selections and pins unavailable with the same stable host incompatibility
reason. An incompatible selection or pin yields zero extension invocations.
Package custody and Silo holds survive data-preserving uninstall and reinstall.

Each post-`0.10.0-beta.1` release that introduces extension state must follow the
[CameraAgent state contract baseline](../hvo-install-contract.md#cameraagent-state-contract-baseline).
Declare the extension stores in `stateContracts` and preserve shipped schemas
with forward-only migrations. Keep small SQLite metadata, trust, and hold
stores separate from bulk immutable package archives so upgrade checkpoints
exclude the bulk bytes. Qualify `upgrade`, `reinstall`, and `rollback` with
populated extension state. The preceding image must read the resulting state
or have a verified rollback procedure that restores compatible state and
accounts for writes made after the upgrade.

## Lifecycle operations

| Operation | Atomic effect and recovery |
| --- | --- |
| Validate | Verify the candidate bytes, resolved policy, configuration schema, graph bindings and budgets without invoking package code or changing the active revision. |
| Install | Publish the verified immutable bytes into local custody before registration becomes durable. Interrupted staging stays inert and may be reclaimed after recovery proves it is unreferenced. |
| Activate or upgrade | Validate the exact staged package and compare the expected policy revision. Publish the new revision and selection together. New admissions see the old or new complete configuration. Existing work retains its pins. |
| Roll back | Select a retained exact package and configuration through the same trust, compatibility, and revision checks. Preserve work already pinned to the newer selection. |
| Disable | Atomically stop new admissions and let existing pins drain under the existing host policy. Revocation can fence and cancel already admitted work. |
| Remove | Retire selection and registration from new use. Reclaim bytes only after the last durable dependency is released and no execution is reading them. Reinstalling cannot replace a version's historical digest. |

Owner-authorized backend operations use revision checks and idempotency so a
retry after a lost response cannot perform a second activation. Recovery exposes
only complete verified revisions. Durable APIs show package/version, selected
scopes, trust and availability, recent outcomes, latency, resource use, and
bounded backlog. Return reason codes and redacted diagnostics. Keep package text,
configuration secrets, and host paths out of telemetry. The UI consumes those
APIs after the backend contract is qualified.

## Versioned contract families

The family names and `1.0.0` versions below specify a proposed admission matrix.
Match the declared family version exactly for this profile. Package SemVer, SDK
compatibility, graph schema, recipes, and product schemas each keep their own
version axes. A manifest maps the exact family and recipe to the listed existing
seams. These sources already define the execution and product vocabulary.

| Proposed family | Delivered host-neutral seam and required behavior |
| --- | --- |
| Transform `1.0.0` | [`IProcessingRecipe`, `ProcessingOperationKind.Transform`, `ProcessingProduct`](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs). Consume declared immutable inputs and return a typed derivative with layout and lineage. |
| Analyzer `1.0.0` | [`IProcessingRecipe`, `ProcessingOperationKind.Analyzer`, `ProcessingProductKind.Metadata`](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs). Produce schema-versioned measurements or analytical layers with provenance. |
| Gate `1.0.0` | [`IProcessingRecipe`, `ProcessingOperationKind.Gate`, `ProcessingOutcome`](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs) and the [`Outcome` graph dependency](../../src/HVO.SkyMonitor.Processing/ProcessingGraphContracts.cs#L32). Return typed outcomes and let the host apply required/optional policy. Gates cannot control capture acceptance or devices. |
| Overlay `1.0.0` | [`ProjectedSceneV1`](../../src/HVO.SkyMonitor.Astronomy/ProjectedSceneContracts.cs#L126), [`PresentationLayerV1`, `OverlayManifestV1`, `LayeredPresentationJson`](../../src/HVO.SkyMonitor.Processing/LayeredPresentationContracts.cs), and the recipe product contract. Emit a structured layer with a typed source reference, coordinates, renderer, style, order, and blend. The manifest binds the immutable base and ordered layers. |
| Compositor `1.0.0` | [`PresentationMaterializationRequestV1`](../../src/HVO.SkyMonitor.Processing/LayeredPresentationContracts.cs#L58), [`PresentationMaterializationResultV1`](../../src/HVO.SkyMonitor.Processing/LayeredPresentationContracts.cs#L73). Explicitly select the base and ordered layers. Materialization writes a separate derivative and retains the base and structured products. |
| Multi-source/window recipe `1.0.0` | [`IProcessingRecipe`, `ProcessingOperationKind.Window`, `ProcessingExecutionRequest`](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs), [`ProcessingGraphInputContract`, `ProcessingGraphWindowRequirement`](../../src/HVO.SkyMonitor.Processing/ProcessingGraphContracts.cs), and the bounded input-reader pattern of [`ICenteredStackInputReader`](../../src/HVO.SkyMonitor.Processing/CenteredRegisteredStackRecipe.cs#L10). Consume the host's frozen ordered sources, bindings, compatibility axes and window limits. |
| Native-format decoder `1.0.0` | [`ArtifactManifestV2`](../../src/HVO.SkyMonitor.AgentCore/ArtifactManifestV2.cs), [`ArtifactDescriptor`, `FrameLayoutDescriptor`](../../src/HVO.SkyMonitor.AgentCore/ReconstructionDescriptors.cs), and [`ProcessingArtifact`](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs#L76). Consume [#141's](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141) future native-source contract and return a separate canonical linear frame with reconstruction-complete metadata. Retain native bytes and digest. The host-neutral types are the mapping targets for a future decoder API. |
| Output encoder `1.0.0` | [`IProcessingRecipe`, `ProcessingProduct`](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs) and the host-neutral stream-writing boundary in [`ScientificCaptureExport.WriteAsync`](../../src/HVO.SkyMonitor.Imaging/Scientific/ScientificCaptureExport.cs#L66). Encode only the declared artifact and format with pinned options and encoding identity. Use the materialization contract when composition was requested. |
| Exporter `1.0.0` | [`PresentationProductReference`, `PresentationMaterializationRequestV1`](../../src/HVO.SkyMonitor.Processing/LayeredPresentationContracts.cs) and [`ScientificExportEncoding`, `ScientificExportReceipt`](../../src/HVO.SkyMonitor.Imaging/Scientific/ScientificCaptureExport.cs). Package or describe the authorized export as layered, flattened, unannotated, or metadata-only. CameraAgent owns retrieval, destination policy, and delivery. |
| Optional secondary-lane processor `1.0.0` | [`IProcessingRecipe`, `IProcessingRecipeExecutor`](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs) with a host adapter under [`ICaptureLaneHandler`](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Distribution/CaptureLaneContracts.cs#L110). Use already-durable input references, typed outcomes and its own bounded lane budget. CameraAgent owns retry, backlog and acknowledgement. |

Layer producers, compositors, encoders and exporters consume the delivered
contracts with distinct roles and independently pinned identities. See the
[layered contracts in #431](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/431)
and [RM-004 delivery record in #436](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/436).
Native artifact formats and their built-in codecs remain under #141.
Qualification of a third-party decoder or encoder depends on both its format
contract and this future package contract.

Before any implementation authorization, review the frozen fixtures, expected
outcomes, and isolation budgets in the companion
[conformance matrix](extension-bridge-conformance-140.md#conformance-matrix).
