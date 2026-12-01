# ARM64/x64 camera soak and USB isolation qualification plan

> **Status: Unactivated hardware-qualification preparation (`#288` remains open and deferred under RM-012 until operator authorization of ARM64/x64 hardware, controlled power/cooling/USB topology, and frozen x64 baseline).**

The campaign will determine whether the selected rigs can sustain native still capture through CameraAgent
and local Silo, and whether a restricted container can ignore unmapped cameras without disturbing the
selected session. It also defines the differential evidence needed to locate a reproducible failure. The
scope is physical acquisition, USB isolation, and durability of the captures produced in those runs.
VirtualSky and simulated-data completion have their own acceptance criteria.
[Issue #288](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288) ·
[RM-012](../roadmap.md#deferred)

## Retained diagnostic evidence

- Full CameraAgent on ARM64 with ASI676MC intermittently stopped after 78–101 durable captures.
  Diagnostics preserved `ASI_EXP_FAILED` after 97 and 101 captures. The camera stayed present at
  5 Gbit/s. On the later runs, health stayed Healthy with no reported throttle, container restart, or OOM.
  Camera close/open recycling failed to prevent recurrence. Full SDK reload reached 105 captures,
  disturbed cadence, and was reverted.
  [Issue #288 findings](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288) ·
  [78-capture run](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5180773093) ·
  [97-capture run](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5184740460) ·
  [101-capture run](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5185547685)
- After the failed WiFi connection was replaced with wired Ethernet and the ARM64 host rebooted, three
  no-recycle probes each produced 110 distinct full-frame payloads. The probes ran a directly linked
  native C program on the host, the exact C# `AsiNativeApi` on the host, and that adapter in the
  restricted CameraAgent image with only the selected USB node mapped. These results rule out a general
  100-capture SDK limit and did not reproduce a basic P/Invoke, unsafe-buffer, or container-device defect.
  The network change and reboot occurred together, so the earlier failure remains unattributed.
  [Issue #288 findings](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288) ·
  [Retained #268 diagnosis](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5187685052)
- The restricted container could enumerate three attached cameras through the SDK. `ASIGetCameraProperty`
  returned `CameraRemoved` for inaccessible entries, and the module skipped them and selected the mapped
  ASI676MC. Separately, a bounded native diagnostic traced one successful SDK-initiated `USBDEVFS_RESET`
  per capture on the pinned ARM64 ASI676MC setup. The reset observation and the exposure failures are
  distinct evidence.
  [Inventory diagnosis](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5187685052)
  ·
  [Reset initiator evidence](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5181679194)
- The retained x64 ASI178MC preflight saw `MemTotal` of 25,199,153,152 bytes against 25,199,149,056 bytes
  in the frozen host identity. That mismatch blocked capture before trial creation. The retained
  disposition was restore-only. Any replacement identity requires a new, explicit operator decision for
  #288.
  [Mismatch evidence](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5174737005)
  ·
  [Restore-only disposition](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5174913810)

## Software and storage baseline

The target is a fresh disposable install on the `0.10.0-beta.1` state-contract baseline,
`cameraagent-silo-state-v1`, from an operator-approved immutable build of `development/v1`. Use new
instance state and an empty versioned bucket with one CameraAgent writer and one pinned stock Silo on a
private network on each Linux host, with native execution on the target architecture. Use local ext4 NVMe
and the qualified `MINIO_FS_OSYNC=on` setting. Use local storage only for this campaign. Pre-Silo state
is outside the baseline. Migration and rollback from pre-Silo builds have no supported path. The soak
measures local durability during normal operation and orderly restart. Abrupt power-loss qualification
belongs to #2126.
[#1964 release decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) ·
[Install state contract](../hvo-install-contract.md#cameraagent-state-contract-baseline) ·
[Cutover contract](cameraagent-silo-cutover.md#2-clean-start-and-release-boundary) ·
[Silo topology](../runbooks/cameraagent-silo-runtime.md#supported-topology) ·
[Durability setting](../runbooks/cameraagent-silo-runtime.md#durability-setting) ·
[#2126](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126)

The retained #268 storage falls outside this campaign's Silo baseline. The ARM64 runtime was on XFS
on NVMe, and the frozen x64 identity ran on ext4 `/dev/sda1` in a KVM guest. At activation, pin new
instance-owned state and Silo roots on local ext4 NVMe on each host. Restoring the frozen x64 identity
also requires an explicit storage decision. For a VM, pin the hypervisor, USB passthrough, virtual disk,
and backing device. The operator must explicitly authorize any exception to use local ext4 on storage
other than NVMe for the restored x64 instance. Record the pins and any exception in the campaign manifest.
[Retained #268 storage pins](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5164414201)

`ZwoAsiCameraModule` preflight validates configuration without loading the SDK or touching USB. `ASI676MC`
and `ASI178MC` are the individually validated model presets. Other models require
`useUnvalidatedCameraAtOwnRisk: true` and still have to satisfy runtime validation. On native Linux x64 or
ARM64, `AsiNativeApi` checks the ABI and binds the required exports. The module checks SDK V1.41
major/minor, selects the camera by exact model and private serial, and checks native geometry, pitch, ADC
depth, color/CFA, RAW16/bin capability, writable controls, and ROI/control readback. `SelectCamera` skips
a property probe that throws `AsiException`, including `AsiErrorCode.CameraRemoved`, and requires a
unique accessible match. `GetDataAfterExposure` is synchronous into the frame buffer, whose ownership
stays with the module until the call returns.
[ZWO configuration](../runbooks/zwo-asi-sdk.md#configuration) ·
[Module source](../../src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/ZwoAsiCameraModule.cs) ·
[Native adapter source](../../src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/AsiNativeApi.cs)

Both presets use full-frame bin-1 RGGB RAW16, origin `(0,0)`, byte-aligned little-endian storage,
`OpaqueContainerV1`, and `StoredContainer` levels `0..65535`. Those levels describe the stored
container. #288 verifies controls, cadence, byte-for-byte durability and reconstruction of the recorded
layout and lineage. The ADC-to-container mapping remains unestablished. Controlled RAW8/RAW16 packing and
a validated stored-code mapping are prerequisites for processing that decodes sensor samples. Physical
sensor response, optical calibration, and astrometric uncertainty on specific rigs belong to #1107 under
#1166. [Verified ZWO profiles](../runbooks/zwo-asi-sdk.md#verified-artifacts) ·
[Capture manifest v2](../contracts/capture-manifest-v2.md#supported-schema) ·
[#1107](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1107) ·
[#1166](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166)

## Host and workload to freeze before acquisition

Record the following in the operator-approved campaign manifest before opening a camera. Repeat the
identity check before each trial and after each failure or restart. A mismatched or unknown pin stops the
affected run before it can produce acceptance evidence.

| Boundary | Required pins and preflight |
| --- | --- |
| Host and clock | Private host identity, native architecture, board/CPU and firmware, OS release and exact kernel, `MemTotal`, Docker and .NET versions, CPU governor and resource limits, boot identity, synchronized UTC and monotonic clock correlation. Freeze wired Ethernet on ARM64 and the authorized x64 host identity. Reserve each host and camera exclusively for the trial. |
| USB and power | Controller identity and firmware, driver, root bus and port chain, camera model and USB VID/PID, private serial binding, negotiated link speed, hub model/firmware and power mode, cable model/length, device mapping and access rule, USBFS memory setting, supply and cooling layout, ambient range and safety limits. Verify the selected camera retains the pinned 5 Gbit/s link. Keep the target controller, cabling, power, and cooling fixed between rows on each host. |
| Software and storage | Clean source SHA, harness and analysis hashes, per-platform CameraAgent and Silo image digests, SDK library/header and udev hashes, platform and runtime identity, resolved config/profile/schedule and graph hashes, Silo binding and versioning, filesystem/device/mount options and durability setting, retention freeze until verification, staging limits and free-space/thermal/memory stop limits. Size and reserve space for the full declared payload count, staging, Silo metadata, and the separate retained evidence. |
| Workload | Same 20 s fixed exposure and nominal 25 s start interval on both hosts, with USB bandwidth 40, auto exposure/gain and native flip/mono-bin/hardware-bin disabled. Use a repeatable, nonsaturating scene per rig, the matching physical sample as the readout/control basis, and freeze the effective schedule and values across day/night selection. |

The physical samples declare an empty v2 processing graph. The Silo runbook specifies the centered profile
for the first release. Prove during disposable preflight that the resolved application profile can admit
and publish opaque raw at the fixed controls, with any required graph stages compatible with that layout.
If the pinned path cannot do so, retain the failed preflight and leave the trial provisional. The 100 ms
Hardware smoke is a separate preflight signal.
[ASI676MC sample](../../src/HVO.SkyMonitor.CameraAgent/cameraagent.zwo-asi676mc.sample.json) ·
[ASI178MC sample](../../src/HVO.SkyMonitor.CameraAgent/cameraagent.zwo-asi178mc.sample.json) ·
[Hardware smoke](../runbooks/zwo-asi-sdk.md#hardware-smoke) ·
[Silo runtime](../runbooks/cameraagent-silo-runtime.md)

## Comparative soak and isolation matrix

| Stratum | Selected camera and fixed readout | Attached and accessible devices | Declared runs |
| --- | --- | --- | --- |
| ARM64 single-camera soak | ASI676MC, 3552 × 3552, 12-bit ADC, 7,104-byte stride, 25,233,408-byte payload, gain 82 / offset 1 | Only the selected ASI camera attached to the host and only its USB node mapped | Five full CameraAgent/Silo trials |
| x64 single-camera soak | ASI178MC, 3096 × 2080, 14-bit ADC, 6,192-byte stride, 12,879,360-byte payload, gain 150 / offset 10 | Only the selected ASI camera attached to the host and only its USB node mapped | Five full CameraAgent/Silo trials |
| ARM64 multi-camera isolation | Same ARM64 camera, controls, cable, and port | Add the ASI676MM and ASI120MM Mini from the retained topology on separate buses, each unmapped and idle | Restricted inventory probe, then one full CameraAgent/Silo trial |
| x64 multi-camera isolation (conditional) | Same x64 camera, controls, cable, and port | Add the operator-approved ASI inventory devices on separate buses, each unmapped and idle | Restricted inventory probe, then one full CameraAgent/Silo trial. Required only when the activated x64 topology connects multiple ASI cameras on the same host/controller. |

In each multi-camera probe retain host and SDK inventory, per-index property results, actual container
access, and evidence of the selected session. Require the unmapped entries to be skipped when the property
probe returns `CameraRemoved`, and require the selected camera alone to produce exposures. Include a
separate negative preflight with the selected node withheld. Selection must fail closed with zero
exposures and zero admissions. Restore the declared mapping before the soak. If the multi-camera setup
cannot expose the inaccessible-entry case, retain the observation and leave that coverage provisional. A
shared-bus or hub change is a separately authorized differential run if needed to isolate a symptom. Keep
other factors fixed and retain the resulting topology and power evidence. Confirm controller and power
sharing separately from USB bus numbering.
[Retained restricted-container observation](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5187685052)

Use 10 minutes of camera-closed idle, fresh instance state, and five successful warmups with distinct
payload hashes and correct controls. Then start exactly 288 consecutive measured captures at the 25 s
target. The two-hour nominal workload extends the #268 100-capture measured window well past the
historical failure range. Keep one acquisition session per trial without camera close/open recycling or
SDK reload during acquisition. The proposed bounds reuse #268's interval limits. Each of 287 measured
start intervals must be at least 24.9 s, with median at most 25.5 s, p95 at most 27.5 s, and maximum at
most 30 s. Each measured start must reach durable local admission in under 25 s. Bound measured
acquisition from its first start through final durable admission to 130 minutes. With nearest-rank p95,
the interval limits allow up to 127 min 19.5 s between the first and last starts, plus under 25 s for
final admission. Verify in preflight that the trial controls can pause intake at the declared capture
count, and bound drain to 10 minutes after the pause. Freeze run order, stop limits, timing bounds, and
the approved reset rule before measurement. Readiness, warmups, drain, ordinary restart, and evidence
export have separate timing boundaries. Retain every declared attempt, including aborted and failed trials.
[#268 campaign record](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268) ·
[Warmup variation rationale](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5182903481)
· [Measurement record](performance-validation.md#3-evidence-record)

Compare common cadence and correctness against the same limits in each stratum. Report elapsed time,
throughput and resources per rig, and compare single-camera and multi-camera runs within each host. The
cameras, payload sizes, controllers, storage, and hosts differ between ARM64 and x64, so the absolute
results cannot isolate an architecture effect. Report per-trial median, nearest-rank p95 and maximum from
capture samples, and minimum, median and maximum of the five primary trial summaries per stratum.

## Measurement and fault classification

Record each scheduled and actual start, exposure status, readout, local durable admission and Silo
publication against a shared monotonic timeline with UTC correlation. Collect two-second samples from
before measured capture one through drain, with at least 95% of scheduled samples and no gap over five
seconds. Retain camera, CPU and ambient temperatures, clock and throttle/undervoltage flags,
process/container CPU and RSS, cgroup memory and OOM events, .NET allocations and GC, storage and network
I/O, USB topology/speed and kernel events, capture health, exit status and restart counts for both
CameraAgent and Silo. Sample pending count, bytes, and oldest age for admission, publication, and
configured processing work. Snapshot counters at acquisition start, final measured admission, and final
drain. Account for deltas against their own time windows.
[Runtime readiness and health](../runbooks/cameraagent-silo-runtime.md#verify-readiness-health-and-capacity)
· [Measurement boundaries](performance-validation.md#4-measurement-boundaries)

A clean trial stays within approved resource limits, with no failed or retried exposures, unclassified USB
faults, throttle/undervoltage events, OOM, unplanned restarts, pressure pauses, or terminal errors. Use
the samples and durable records to corroborate the outcome for both CameraAgent and Silo.

- **Exposure failure.** `ASI_EXP_FAILED` is an exposure-status failure (`AsiExposureStatus.Failed`),
  distinct from an SDK call error or a timeout. Record the failing call/status, capture ordinal, timing,
  retries, resource state, and kernel events even if health stays Healthy. On recurrence, compare native C
  on the host, exact `AsiNativeApi` on the host and in the restricted image, exact `ZwoAsiCameraModule` in
  that image, and full CameraAgent/Silo. Hold verified controls, cadence, SDK, selected device,
  power/cooling, and applicable mapping constant. Reproduce the same failure signature in at least two
  independent runs and show the adjacent comparison that isolates the failing layer. A successful shorter
  probe cannot localize a later failure.
  [Adapter source](../../src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/AsiNativeApi.cs) ·
  [#288 diagnostic scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288)
- **USB reset.** Preserve raw kernel events and correlate the selected port, device and speed with capture
  ordinals. For x64 require zero resets. For an ARM64 ASI676MC setup approved for the demonstrated
  SDK-commanded pattern, require independent same-pin initiator evidence from a bounded diagnostic outside
  the timed window, exactly one matching reset per successful warmup and measured capture, and zero
  unmatched or post-acquisition resets. A count alone cannot identify the initiator. A reset without an
  approved classification, disconnect, re-enumeration, speed change, or USB error fails the clean trial.
  The historical classifier fixes the count at 105 and checks phase counts. The longer trial needs its own
  ordinal correlation and totals.
  [#268 reset diagnosis](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5181679194)
  · [Historical reset classifier](../../scripts/issue-268-usb-reset-classify.jq)
- **`CameraRemoved`.** Treat an inventory-property failure for a proven unmapped device during the
  positive isolation probe as the expected skip. Treat `CameraRemoved` for the selected device after
  attachment, or an unexpected enumeration or mapping change, as a fault. Log which operation and which
  device alias produced it.
  [Module selection source](../../src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/ZwoAsiCameraModule.cs)
- **Platform and storage faults.** Record throttle, undervoltage, OOM, unexpected restarts, pressure
  pauses, admission errors, missing stage transitions and checksum failures with their timing and affected
  identities. Stop at the agreed safety or trial limit, pause admission, retain the partial bundle and
  cleanup outcome, and investigate with one changed variable per follow-up. Record any readout still held
  by a synchronous SDK call as an incomplete shutdown until camera ownership is proven released.
  Cadence-preserving evidence and a causal finding are required before considering any session-recycling
  workaround. [#288 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288)

## Durable output and evidence bundle

Reconcile the 293 successful captures in each completed trial one-to-one with contiguous capture sequence,
distinct payload hashes, exact geometry/controls, and the raw-ingress sidecar and admission record. Record
the local admission commit separately from Silo publication. For each admitted capture, preserve the
logical identity, `raw-evidence-1` metadata, bound group/revision, publication journal sequence, catalog
visibility, and the exact Silo locator for each required member. Verify named versions by exact GET,
independently recomputing length and SHA-256 against the acquisition evidence. Require zero unresolved,
missing, damaged, quarantined, duplicate, or unexpectedly expired captures and zero terminal backlog.
After pausing and draining, do a separately timed orderly stop and same-image restart of the disposable
instance with intake fenced. Recheck the journal cutoff, exact payload/version hashes, and unchanged
logical identities without duplicate work, then stop cleanly. Unexpected process or host interruption
stays a failed or incomplete soak attempt with its own retained evidence.
[Admission and publication](cameraagent-silo-cutover.md#5-admission-staging-and-publication-boundaries) ·
[Silo verification limits](../runbooks/cameraagent-silo-runtime.md#cameraagent-payload-and-verification-limits)

Use a create-new private evidence root for the frozen revision and campaign ID. The following are names
within the future evidence bundle. Keep the predeclared trial order and include failures and
cancellations.

| Bundle section | Required members and content |
| --- | --- |
| Campaign | `campaign.json` with approval reference, provenance and all pins, trial order, bounds, expected outcomes, collector/analysis hashes and exact invocations. `summary.json` with per-trial identities, reproducible statistics, diagnosis, and the disposition of every stratum. |
| Trial | `pins.json`, `captures.jsonl`, `resources.jsonl`, `kernel-usb.log`, `runtime.log`, `metrics.jsonl`, `traces.jsonl`, `silo.json`, `cleanup.json`, and `summary.json`. Include warmup and measured rows with milestone timestamps, SDK outcomes, observed controls, payload lengths/hashes and evidence IDs, host/container inventories, health and resource snapshots, SQLite integrity and pending counts, Silo journal/cutoff and exact-version readback results, and orderly shutdown/restart evidence. Keep raw payloads and matching sidecars or exact-version exports in private custody. |
| Diagnostic or incomplete attempt | Same identity and timeline records, actual run boundary, failure/status transitions, available state and USB/initiation evidence, missing fields with reasons, and cleanup proof. Keep preflight refusals and cancellation separate from successful capture totals. |
| Cleanup and sharing | Record process exit and device release, final owned-container/resource inventory and retained state, and the outcome of any failed cleanup. Remove credentials, raw serials, internal network and filesystem identities from shared copies. Seal an independently manifested sanitized bundle when sharing; restrict private originals and raw scene bytes to authorized custody. |

Write a `manifest.json` per trial or diagnostic and one for the campaign. Record `schemaVersion`,
`sourceSha`, `campaignId`, `outcome`, and when applicable `stratum` and `attempt`. Include each
evidence member under a unique root-relative `files[].path`, `files[].bytes` as exact byte count, and
`files[].sha256` as uppercase SHA-256. Use paths without traversal or control characters. `fileCount` is
the number of listed files and `totalBytes` is the sum of their lengths. Sort paths and account for every
required regular file. Exclude each manifest from its own inventory. The campaign inventory includes the
child manifests. With the same compact sorted JSON output and trailing newline as
`jq -cS 'del(.evidenceIdentitySha256)'`, compute the uppercase SHA-256 into `evidenceIdentitySha256`.

Run `./scripts/issue-268-verify-manifest MANIFEST ROOT` on each compatible manifest. It recomputes the
canonical identity, checks declared count/byte totals and unique paths, and resolves each member under the
supplied root before verifying regular-file size and hash. Independently verify expected membership and
coverage, reject symlink members or path components, and anchor the exact final manifest file SHA-256 with
the operator outside the bundle. Re-run verification upon transfer and independently reproduce summaries
from the retained samples. A passing verifier is a byte-integrity result. Trial acceptance also requires
the planned coverage and invariants. The old #268 physical runner and aggregate represent the earlier
workload and durability schema. [Manifest verifier](../../scripts/issue-268-verify-manifest) ·
[Retained #268 manifest anchor](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/268#issuecomment-5188052193)

## Activation and closure conditions

The operator records activation, scheduling and access approval in #288 after selecting the ARM64 and x64
equipment and authorizing the controlled power, cooling and USB setup. The approval identifies the frozen
x64 baseline to restore, with its storage decision, or explicitly authorizes a replacement. Before
capture, approve and freeze the source, host and workload manifests, the safety and resource bounds,
and any conditional reset allowance. Record whether the activated x64 topology requires the isolation row.
Until then this document supplies preparation only and #288 remains open under RM-012.
[Authoritative issue #288](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288) ·
[Operator deferral](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288#issuecomment-5463646632)

**Accepted** requires evidence from the ARM64 restricted-inventory probe and selected-node-withheld
negative preflight, plus the same x64 probes when the conditional x64 isolation row applies. For clean
soak qualification, the required probes and all declared full trials, including applicable isolation
trials, must pass the cadence, fault, resource, durability, and evidence rules. A deterministic reproducer
can also support an accepted diagnostic outcome when it isolates the failing layer and the required
restricted-container behavior is tested and documented. Such a diagnosis leaves the affected configuration
without a clean soak qualification.

**Provisional** applies to unrun, interrupted, incomplete, or incomparable evidence, drift from approved
pins, unresolved intermittent failures, or a required probe that could not exercise its case. Preserve the
missing evidence and the exact condition for reevaluation in #288. **Unsupported** applies to a
configuration excluded by the live contract or shown by reproducible evidence to fail a mandatory
capability or acceptance boundary. Scope that decision to the exact model, settings, software, and
topology demonstrated.

Record the outcome and manifest anchors in #288, the authoritative live status tracker. The operator can
close #288 after accepting either five clean sustained trials on each target rig plus the applicable
full isolation trials or a deterministic failing-layer diagnosis. Both routes require accepted ARM64
isolation evidence and, when the conditional x64 row applies, accepted x64 isolation evidence. Publish
the bounded results as hardware qualification. Pixel decoding and celestial acceptance proceed under
their own evidence requirements.
[Issue #288 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288) ·
[Documentation ownership](../README.md)
