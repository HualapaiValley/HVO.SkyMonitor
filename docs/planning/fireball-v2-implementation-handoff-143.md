# Stream-native Fireball V2 implementation handoff

Drafts for Roy's review under `RM-008`. The ten titles and work order come from
the standalone CameraAgent design. Runtime work starts after Part 1 approval,
filing and linking the implementation issues, and explicit roadmap promotion.
[Research issue #143](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/143) ·
[Architecture §8](../projects/fireball-detection-v2-architecture.md#8-proposed-implementation-issues-and-dependency-order) ·
[Research and license review](../projects/fireball-detection-v2-research.md) ·
[RM-008 roadmap status](../roadmap.md#research)

## Dependencies shared by the drafts

- Use the November 27, 2026 fresh-install Silo baseline. Qualify with generated
  fixtures and history admitted on the supported layout. Reuse the delivered V1
  contracts and identities. The clean-start decision superseded upgrade,
  reinstall, migration and rollback acceptance for pre-baseline installations.
  [#1964 release decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964#release-scope-decisions-nov-27-2026) ·
  [Silo clean-start contract](cameraagent-silo-cutover.md#2-clean-start-and-release-boundary) ·
  [Architecture §4.6](../projects/fireball-detection-v2-architecture.md#46-v1-contract-reuse-on-the-fresh-silo-baseline)

  From 0.10.0-beta.1 onward, V2 schema changes add forward migrations from the
  baseline and qualify upgrade, reinstall and rollback with populated new-layout
  state ([install contract §6](../hvo-install-contract.md#6-upgrade-and-rollback)).
- The built-in raw and RTSP paths, delivered scientific writers, and first-party
  CPU ONNX path can proceed with their listed inputs. Installable detectors,
  third-party models, GPU/NPU execution-provider plugins and external AI
  bridges require #140 certification. Certified proprietary stream decoders
  and scientific exporters require both #140 and #141.
  [#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140) ·
  [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141) ·
  [Architecture §1.2](../projects/fireball-detection-v2-architecture.md#12-conditional-seams-140-and-141)
- The satellite issues retain their separate bounded activation under #1391.
  The #527 source/model/policy checkpoint fed the #1402 contracts and
  fixtures. #1402, #528, #523 and #1187 were delivered and closed as completed.
  #529, #530 and #1395 remain open. #529 uses #1402 fixtures for offline
  propagation and #528 acquisition for live integration. #530 needs real
  snapshot and track inputs and applicable measured-geometry acceptance
  (#523, #526, #1187). The core V2 drafts can start independently of these
  issues and use synthetic satellite confusers for qualification.
  [#1391](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391) ·
  [Bounded satellite activation](../roadmap.md#bounded-satellite-and-sky-context-activation--2026-10-19)

Section 8 orders V2-2 before V2-3 and V2-4 before V2-5 and V2-6. The other
cross-draft inputs below identify what must be available for integration and
acceptance. Each implementation issue carries a **HIGH** review gate with Sol
and Opus CLEAN on the same candidate SHA after successful draft Preflight.
Attach reproducible evidence to each issue or its PR. Include the candidate SHA,
commands, configuration and fixture identities, applicable test results, and
sanitized logs or artifact links with hashes. Use the workload and measurement
record for performance evidence.
[Review tiers](../../AGENTS.md#review-tiers-and-findings) ·
[Architecture §7](../projects/fireball-detection-v2-architecture.md#7-reproducible-prototype-fixture-and-benchmark-qualification-plan) ·
[Performance evidence record](performance-validation.md#3-evidence-record)

## Issue drafts

### V2-1 — AgentCore & Processing V2 Contracts

Define the proposed session and timing, temporal locator and feature, producer
and provider, and event promotion and product contracts in architecture §4.

- **Dependencies** include the delivered V1 still-frame contracts.
  [#65](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/65)
- **Acceptance** requires stable caller-owned event IDs across packaging,
  exact temporal and artifact references, separate linear ADU and encoded
  luma domains, and append-only producer provenance. Up-project V1 producers
  in memory with unknown `optionsSha256` and the original recipe identity.
- **Evidence** includes byte and hash comparisons against V1 goldens, V2
  canonical fixtures, rejection cases for unknown schema/locator/producer
  and invalid timing or domain combinations. Prove the V1 still-frame path is
  unchanged on a fresh Silo install.

### V2-2 — VirtualSky Stream Fixture Generator & Harness

Extend deterministic VirtualSky fixtures with raw streams and scripted loopback
RTSP for W7–W11. Keep labeled truth available only to the test harness.

- **Dependencies** include the delivered `VirtualTransientScenario`. Use
  V2-1 session and timing contracts at the fixture integration boundary.
- **Acceptance** covers seeded raw 5 fps and encoded 25 fps input, known GOP
  and PTS/DTS, injected drops and reconnects, timed events, quiet sky and
  false-trigger bursts. Repeated runs preserve fixture and oracle identities.
- **Evidence** includes the reproduction commands, seed and fixture hashes,
  gap and event schedules, and a check that detector inputs exclude the oracle.

### V2-3 — Imaging Stream Screening & Multi-Frame Track Core

Implement deterministic CPU Stage 1 screening with one-second
maxpixel/maxframe/mean/MAD summaries and full-rate Stage 1b extraction and
track linking.

- **Dependencies** are V2-2 workloads and V2-1 input, feature and lineage contracts.
- **Acceptance** covers gap-aware linking, saturation bridging and geometry
  across frames. Preserve raw 8-bit ADU when widening for a 16-bit extractor.
  Encoded luma yields geometry and relative luma with photometry unavailable.
- **Evidence** includes W7/W8 track and geometry comparisons against the hidden
  oracle, repeated x64/ARM64 Stage 1 hashes, synthetic recall and false positives,
  and frame/chunk throughput, drops and resource use on declared hardware.

### V2-4 — CameraAgent Volatile Ring Buffer & Event Promotion Coordinator

Build the bounded RAM ring and optional NVMe spill, trigger pinning, incremental
staging, and Silo segment/final event publication. Add stream session,
promotion and segment-publication tables alongside still-frame state.

- **Dependencies** include the #1964 Silo contract and delivered durable
  admission/publication through #1968. Integrate V2-1 contracts, V2-3 trigger
  output and V2-2 fixtures.
  [#1968](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1968) ·
  [Silo publication](cameraagent-silo-cutover.md#53-group-publication)
- **Acceptance** requires zero Silo writes from unpromoted quiet samples,
  bounded pin/spool use under cooldown, coalescing and pressure, and final P4
  as the first browse/replay boundary. Retry interrupted publication
  idempotently and hold exact referenced segment revisions.
- **Evidence** includes W9/W11 byte and file-slot exhaustion after a segment
  reaches P4, a sweep before `PendingFinalization`, and restart while full.
  Prove the four-state hold rule and persistence with zero free spool capacity.
  After drain, show truncated final P4 with the verified segment and missing
  range. For cold rebuild, show that after operator confirmation an eligible
  unrelated segment can expire, an event missing its promotion JSON stays
  closed and protected with its segments, and unknown-ownership segments stay
  protected. Include state transitions, exact member hashes and P3/P4 visibility
  probes. [Architecture §6.2](../projects/fireball-detection-v2-architecture.md#62-silo-storage-cumulative-spool-ceiling-and-retention-alignment)

  On a fresh Silo install with stream mode `Off`, admit and reopen V1
  still-frame evidence and verify that the new stream tables stay empty.
  Upgrade a populated baseline Silo install and prove existing V1 still-frame
  rows reopen without backfill. With populated new-layout state, qualify
  reinstall and verify rollback to the previous image on the same state
  contract.

### V2-5 — Raw Stream Acquisition Adapter

Add the proposed opt-in `IStreamCameraModule` seam, ZWO ASI video mode, and
TimeSync clock anchoring for raw linear acquisition.

- **Dependencies** are V2-4 coordination, V2-1 timing and layout contracts, and
  the delivered `ZwoAsiCameraModule` and CameraAgent TimeSync.
- **Acceptance** covers Mono8/Mono16 and BayerRggb8/BayerRggb16 stream layouts,
  bounded start/stop and cancellation, reported drops, and separation of
  arrival and exposure timing. Cross-epoch gaps retain unknown quantities
  where hardware evidence is absent. The still-frame default remains usable.
- **Evidence** includes W7/W9 virtual and ASI174-class bench results with SDK
  and camera configuration, timestamp/gap ledger, and stop/reconnect traces.

### V2-6 — Hardened RTSP/H.264/H.265 Stream Ingestion & Event Clip Encoder

Extend the FFmpeg subprocess boundary for network demux/decode, IDR-aligned
native bitstream copy, and separately encoded display clips.

- **Dependencies** are V2-4 coordination, V2-1 timing and encoded-domain
  contracts, V2-2 loopback fixtures and the delivered FFmpeg seam.
  [PR #1158](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1158)
- **Acceptance** requires bounded decode and export, restricted subprocess
  privileges and egress, credential redaction, and an accurate gap/reconnect
  ledger. Preserve native encoded bytes and retain the preceding IDR across
  ring wrap. Uncalibrated exposure timing stays unknown.
- **Evidence** includes W8 timing and reconnect traces, W9 wrap and pre-roll
  results, native packet hashes, playable display exports, bounded worker
  fault results, and the qualified FFmpeg build and codec license record.

### V2-7 — Standalone CameraAgent V2 UI, Layered Overlays (#436), Scientific Still Exports (#2129), & Archived Replay Integration

Expose promoted events, pending and truncated status, review, composed
overlays, scientific stills, and explicitly requested local archived replay.

- **Dependencies** include V2-4 final publication and the applicable V2-5/V2-6
  media products. Reuse delivered layered presentation and built-in
  scientific still exports.
  [#436](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/436) ·
  [#2129](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2129)
- **Acceptance** requires final P4 and verified exact dependencies for
  reopening and replay. Keep live triggers in CameraAgent. Layer composition
  preserves immutable native evidence. Export scientific stills from linear
  sources and label encoded inspection stills as non-photometric.
- **Evidence** includes UI/API and export checks, overlay composition and
  artifact hashes, a replay trace with pinned source and producer identities,
  and checks that live work stays on its own path and incomplete or
  unavailable events stay closed to replay.

### V2-8 — Optional Stage 2 Local ONNX Runtime Assessment Provider

Add an opt-in, first-party ONNX CPU execution provider outside core Imaging and
Processing.

- **Dependencies** are the V2-1 provider and provenance contracts and V2-3/V2-4
  outputs for qualification. The built-in CPU path can proceed ahead of #140.
- **Acceptance** requires a bounded static ONNX loader with pinned model and
  preprocessing identity and no custom native operators. Stage 2 appends
  independent assessments while Stage 1 geometry and promotion stay authoritative.
- **Evidence** includes W12 CPU runs on x64 and ARM64, model and runtime digests,
  rejected loader inputs, repeatability results, timeouts, and unchanged
  Stage 1 event and geometry hashes.

### V2-9 — Optional GPU/NPU Execution Providers & External AI Bridge

Add optional certified accelerator and external assessment providers.

- **Dependencies** are #140 certification and the V2-8 CPU baseline for
  parity and fallback.
- **Acceptance** requires pinned, signed and revocable packages with bounded,
  validated inputs and results. In-process extensions require explicit operator
  trust and acceptance of CameraAgent's full privileges. Proprietary runtimes,
  external bridges and providers needing confinement use OS isolation. External
  requests require operator opt-in and restricted, authenticated egress.
- **Evidence** includes W12 provider provenance and parity, accelerator loss
  with CPU fallback or Stage 1 alone, revocation and confinement checks, and
  runtime, model and license records for each provider exercised.

### V2-10 — Full Virtual & Target-Hardware Qualification Campaign

Run W7–W12 on x64 and ARM64 Raspberry Pi 5 with a distinct record for synthetic
detection, bench hardware behavior, and any separately authorized sky campaign.

- **Dependencies** include the integrated V2-1 through V2-7 paths and the V2-8
  CPU baseline. Run V2-9 variants when qualified and available.
- **Acceptance** requires reproducible runs for both target profiles and
  documented outcomes for optional providers. Report synthetic timing and
  geometry error, recall and false positives, recovery and retention results,
  and hardware-specific throughput and budgets. Field sensitivity and false
  positives require separate physical sky evidence.
- **Evidence** includes the §7 workload manifests and raw measurement records
  for latency through P3/P4, pre-roll completeness, drops, backlog, memory,
  storage I/O, CPU and available accelerator utilization, power and temperature.
  Record hardware/software versions, commands, digests, trials and verdicts.

## Closure conditions

The authoritative live status tracker for this handoff is
[#143](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/143).

- #143 records Roy's approval of the Part 1 research, license review,
  architecture decisions, and the scope and dependencies of the ten drafts.
- #143 records filing authorization and links the ten V2 implementation issues.
  Each V2 ID has a GitHub issue number, confirmed dependencies, and HIGH review
  and evidence gates. The satellite issues stay under their activation record.
- #143 and the roadmap record the `RM-008` promotion disposition. If deferred,
  #143 stays in research with the remaining gate recorded.
- #143 closes after approval, issue linkage and explicit promotion are
  recorded. The V2 issues track runtime delivery and qualification.
