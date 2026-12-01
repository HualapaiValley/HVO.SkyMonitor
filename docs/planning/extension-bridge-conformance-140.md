# CameraAgent external processing bridge and conformance

> **Status: Future backlog design specification (`#140` remains open outside the current Virtual-First milestone; no runtime extension loading or marketplace activation is authorized by this document).**

## Execution and publication authority

The future certified built-in tee is one operation inside an already authorized
CameraAgent graph. It reads an immutable artifact, streams it to a bounded
external implementation, and returns a candidate typed outcome to the owning
host. Source admission and the original artifact remain independent of the
tee. When the bridge produces a derivative, CameraAgent validates and settles
it through the existing durable path. Standalone operation needs no central
service, remote credentials, marketplace, or external endpoint. See [#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140)
and the [package certification specification](extension-package-certification-140.md).

| Delivered boundary | Binding for the future bridge |
| --- | --- |
| RM-004 product contract, [#431](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/431) and [#436](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/436) | Carry the canonical product, scene, layer and materialization identities into the frozen request and through validation. Preserve the immutable base artifact, typed roles and ordered lineage. |
| RM-005 durable runner contract | Consume the host-owned claim, attempt, lease, cancellation, deadline and publication semantics. [Processing Runner v1](../contracts/processing-runner-v1.md#boundary), delivered by [#428](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/428), records the retired central contract. Standalone CameraAgent's replay contract governs current local work. |
| CameraAgent archived replay, [#424](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/424) ([PR #519](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/519)) | Use the host's existing replay admission, lease renewal, fencing, recovery and completion. [`ProcessingReplayWorker`](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/ProcessingReplayWorker.cs) drives the store methods [`ClaimReplayAsync`](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/SqliteCaptureProcessingReplayStore.cs#L923), [`RenewReplayAsync`](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/SqliteCaptureProcessingReplayStore.cs#L1096) and [`CompleteReplayAsync`](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/SqliteCaptureProcessingReplayStore.cs#L1204). |
| CameraAgent Silo | Submit validated bytes through the existing host persistence and publication boundary. Only CameraAgent can commit, make a product discoverable, or apply current-view, archive or expiry policy. Use [Silo catalog publication](../design/cameraagent-silo-catalog.md#publication), [`CaptureProcessingPersistence`](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureProcessingPersistence.cs) and [`SiloPublisher`](../../src/HVO.SkyMonitor.CameraAgent.Common/Silo/SiloPublisher.cs). |

The bridge consumes the running attempt. Its request correlates one invocation
to that attempt under host control. It grants the external implementation only
the ability to receive declared bytes and return a response before the deadline.
It carries no transferable host lease credential. Queueing, renewal, retry,
quarantine disposition and publication stay with the CameraAgent owner. A
process, service, cache, or transport cannot claim jobs, create a durable queue,
settle an attempt, or publish products on the host's behalf. Staging bytes never
constitutes an accepted product. At-least-once execution uses the delivered
idempotent publication and recovery semantics. Compare and fence the exact
attempt again at publication so lease loss, cancellation, revocation or expiry
cannot race a late commit.

### Archived replay eligibility

`REPLAY-LOCAL-001` reserves any replay runner use for **explicitly requested
archived replay** and keeps newly acquired and live graph work in CameraAgent's
ordered in-process lane. See the [project plan](../project-plan.md#32-project-boundaries)
and [`CameraAgentRecipeExecutionAdapter.ExecuteAsync`](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CameraAgentRecipeExecutionAdapter.cs#L65).

Under [#2177](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2177)
([PR #2200](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2200)), standalone
Silo CameraAgent runs [archived replay](../runbooks/deployment-installer.md#archived-replay)
strictly `InProcess`, as recorded in the
[replay runbook](../runbooks/processing-runner.md#cameraagent-archived-replay-runner).
The installer refuses `--replay-profile local-runner` in [request validation](../../src/HVO.SkyMonitor.Deployment.Cli/InstallRequest.cs#L156-L159)
and [Silo Compose validation](../../src/HVO.SkyMonitor.Deployment.Cli/ComposeDeployment.cs#L372-L373),
as documented in the [Silo runtime runbook](../runbooks/cameraagent-silo-runtime.md#install).
CameraAgent unconditionally refuses `ReplayProfile=LocalRunner` at
[startup](../../src/HVO.SkyMonitor.CameraAgent.Common/DependencyInjection/CameraAgentServiceCollectionExtensions.cs#L68-L70).
[`ReplayProtocol`](../../src/HVO.SkyMonitor.CameraAgent.Replay/ReplayProtocol.cs),
[`ReplayProjection`](../../src/HVO.SkyMonitor.CameraAgent.Replay/ReplayProjection.cs),
and [`HVO.SkyMonitor.CameraAgent.ReplayRunner`](../../HVO.SkyMonitor.v9.slnx#L7)
remain in the solution as reference and protocol code. `LocalRunner` is
unavailable in the Silo-only release. Any future `#140` bridge slice must keep
`LocalRunner` disabled and exclude it from the slice's dependencies and changes.

The first future bridge slice may run only in an explicitly authorized archived
graph that CameraAgent owns under the `InProcess` replay profile. CameraAgent
checks the durable host-selected execution class and profile before dispatch.
Request metadata, an old timestamp, and an automatic replay or repair of live
work cannot establish eligibility. CameraAgent orchestrates the graph and the
qualified sandbox executes the single external operation. Unsupported placement
is refused before execution. If the future bridge worker is absent, cold,
saturated, or disconnected, follow the
[bounded pending and attempt dispositions below](#invocation-validation-and-recovery)
without fallback. Any future external topology for newly acquired or live
processing, including live-triggered secondary work, requires an **explicit
project-plan architecture amendment** and evidence of acquisition and lane
independence.

## Invocation, validation and recovery

1. Resolve one exact certified bridge version, implementation ID and version,
   executable or deployment digest, protocol version, canonical processor
   configuration and its SHA-256, and the approved route and sandbox policy.
   Freeze the semantic inputs, route and policy at admission and preserve them
   on retries. Bind bridge, implementation and processor configuration
   identities to the recipe. Record route and policy in attempt provenance.
   Transport alone must leave the product identity stable for equivalent
   requests under the same semantic pins.
2. Pass a versioned metadata envelope with opaque attempt correlation, deadline,
   recipe and expected product contract, input identities and ordered lineage,
   media types, reconstruction descriptors, lengths and SHA-256. Use bounded
   binary streaming for immutable content. Verify input length and digest while
   reading the authorized host artifact. Use reusable bounded buffers and apply
   backpressure in both directions without base64, pixel JSON, or a duplicate
   full-frame buffer for transport.
3. Accept one complete, bounded response for the current invocation. Check the
   protocol, correlation, response status, product count, declared and measured
   lengths, checksums and media type. Inspect the format and its decoded size
   within a host limit. Verify role, schema, dimensions, sample layout and other
   reconstruction descriptors against the graph. Derive recipe and output
   identity on the host, and verify algorithms and ordered lineage against the
   frozen inputs. Reject undeclared products, extra bytes, and ambiguous or
   partial output before it can become discoverable. Apply existing
   [processing contracts](../../src/HVO.SkyMonitor.Processing/ProcessingContracts.cs)
   and [identity rules](../../src/HVO.SkyMonitor.Processing/ProcessingIdentity.cs).
4. Stage validated products in bounded host-owned storage. Publish through the
   existing durable writer, checking the current lease, deadline, cancellation,
   trust and host compatibility. A replay of equivalent committed output is
   idempotent.
   Conflicting content for the same identity is quarantined. Restarts reconcile
   staging against committed state and reclaim abandoned scratch without
   losing the source or a product already accepted by CameraAgent.

| Observed outcome | Host disposition |
| --- | --- |
| Capacity or configured prerequisite unavailable before claim | Refuse an unqualified route or defer within the existing bounded queue with a stable reason. Capacity deferral spends no attempt. |
| External crash, disconnect, execution or idle timeout | Record the attempt and bounded quarantine diagnostics, drain the process or stream, and apply the existing bounded retry policy before the absolute deadline. Exhaustion settles terminally with the same frozen inputs and pins. |
| Cancellation, loss of lease, expired deadline, host stop or live preemption | Fence completion. Cancel I/O and drain under the host's bounded shutdown policy. Let the existing host owner determine cancellation or requeue and attempt accounting. Late or orphaned work cannot publish. |
| Malformed, conflicting or policy-violating response, trust denial or incompatible identity | Reject and retain a bounded quarantine record with a stable reason. Treat deterministic rejection as non-retryable under the same pins. Preserve source evidence and accepted products. |

Diagnostics record the frozen policy, transport, external implementation
identity, version and configuration digest, timestamps, exit code when a process
actually ran, structured outcome, and host disposition. Keep a bounded,
redacted attempt record and expose health, latency, bytes, resource use,
backlog count, bytes and oldest age through CameraAgent. Raw stdout, stderr,
credentials, host paths and unrestricted response contents stay out of logs
and API results. Quarantine is bounded and host-local.

## Sandbox and isolation profile

The delivered custom-script adapter demonstrates owner-authorized digest
pinning, native Linux prerequisite probes, closed inherited descriptors, an
empty starting environment, private namespaces, syscall filtering, externally
enforced resource ceilings, and process-tree drain. Its architecture-specific
policy is pinned to the registration. Its integration evidence covers the
registered script profile. Use this precedent to qualify each future bridge
transport, including its larger input and product surface. See the
[custom-script execution boundary](../runbooks/cameraagent-custom-scripts.md#execution-boundary),
[`CustomScriptRegistration`](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/CustomScriptOptions.cs#L33),
and [`LinuxCustomScriptSandbox`](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/LinuxCustomScriptSandbox.cs#L16).
[PR #1738](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1738) and the
[#1767 ARM64 delivery](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2263)
record the two execution profiles. [#1767](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1767)
tracks installer provisioning and production qualification.

| Boundary | Required control |
| --- | --- |
| Process and identity | Use a dedicated non-root identity with scoped privileges and an exact interpreter, executable or image. Start with a cleared environment and only the brokered handles. Enforce namespace, capability and syscall restrictions appropriate to the supported ABI. Verify effective controls before starting untrusted code and make child-tree termination bounded, including host loss. |
| Filesystem and credentials | Use a read-only execution root and per-attempt scratch with byte and file limits. Use brokered read-only input bytes and a bounded write-only response stream. Deny access to host raw and Silo storage, catalog or database connections, device controls, object-store credentials, identity material, host sockets, and general path lookup. CameraAgent holds the only persistent handles. |
| Local transport | Approve a pinned local executable or script over stdin/stdout, an authenticated private Unix socket or named pipe, or a container with equivalent isolation. Restrict peers and handles to the invocation. Cap diagnostic streams independently. Unsupported OS, tool, identity or sandbox configurations fail closed before execution. |
| Network transport | Deny network by default. An explicitly approved HTTP or gRPC route uses a host broker with a fixed endpoint allowlist, authenticated encrypted transport, per-attempt audience-bound authorization, and strict egress and size limits. Bind service identity to an attested implementation deployment. The remote sandbox must independently enforce isolation, quotas, and the invocation deadline even if the host disconnects. |
| Resources and lane independence | Reserve lower-priority, separate concurrency and CPU, memory/swap, process, open-handle, scratch, I/O and transfer budgets. Cap metadata size and depth, input and decoded/output bytes, wall time and idle time. Keep bounded durable backlog under the existing owner with explicit saturation behavior. No waiting for bridge capacity or response may hold raw-admission resources or slots of unrelated lanes. |

Apply verified OS resource controls or an equivalent qualified container
boundary. Mere process separation provides fault isolation only. A profile
whose prerequisites cannot enforce the limits stays unavailable. Admission
must reject unsafe configurations before transfer and bound the lifetime of
every handle and buffer after cancellation or restart. Keep host paths and
credentials out of argv, the environment, diagnostics, and projected status.

## Conformance matrix

Before authorizing any implementation slice, review the applicable rows below
and freeze the fixture bytes and SHA-256, signing keys and revocation timeline,
scope and graph pins, fake clock, fault barriers, expected reason and durable
state transitions, and numeric budgets. Use disposable CameraAgent state and
synthetic endpoints. Assert exact identities, bytes, ordered lineage, and host
state from durable reads. Reopen the same state after each restart fault. Test
the same frozen requests against every transport the proposed slice enables.

| Case | Reproducible fixture and fault | Required assertions |
| --- | --- | --- |
| Certified sample and scope | Validate signed bounded in-process sample, then install and activate at rig A. Submit identical inputs to rig A, rig B and a second instance. Restart each. | Validation produces zero invocations and state mutations. Rig A uses the sample without rebuild or redeploy. Other scopes retain their selections and outputs. Recovery exposes one complete revision. |
| Trust and compatibility | With a fixed clock, exercise unsigned, altered, expired, revoked, blocked, duplicate and wrong SDK/family/ABI variants. Race revocation after claim and before commit. Replay an older trust snapshot. | Use stable distinct reason codes. No refused package executes or becomes selectable. The late product is fenced. Existing accepted bytes and immutable audit retain their identity. |
| Canonical configuration and lifecycle | Reorder JSON keys and vary permitted equivalent numeric encodings. Change one semantic value. Hold one old job at claim across package upgrade, rollback, disable, remove and restart. Race two writes from the same policy revision. | Equivalent configurations hash identically. A changed value changes the pin. Exactly one revision wins the race. Every admitted job and product keeps its original exact pins. A retained historical job reproduces its checksum. Referenced packages remain held until eligible for reclamation. |
| Host image lifecycle | Populate extension state with trust, active and staged selections, admitted pins and Silo holds. Retain immutable package archives. Upgrade to CameraAgent images with compatible and incompatible host tuples. Roll back and perform a data-preserving uninstall and reinstall. Attempt a new admission, a queued claim and a historical replay after each transition. | Re-evaluate every selection and pin before admission or claim. On an incompatible tuple, selections and pins are unavailable with a stable host incompatibility reason and zero extension invocations. Package custody and Silo holds survive reinstall. Historical reproduction matches the retained checksum on a compatible tuple and fails closed with the same reason outside it. Upgrade checkpoints exclude bulk package bytes. The preceding image reads compatible state directly or after verified restoration per the [install contract](../hvo-install-contract.md#cameraagent-state-contract-baseline). |
| Typed products | Exercise every selected family with normal and incompatible inputs. Include ordered multi-source/window input and layered composition. For decoder qualification include a native fixture and its expected canonical linear descriptor. | Verify schemas, truthfully typed roles, layouts, declared versions and source lineage. Base/native digests remain byte-identical. Reordering or changing a bound semantic identity gives a different result identity. |
| Replay placement | Submit newly acquired/live work, an automatic archive-like retry, and explicit archived replay with and without bridge authorization. Select `LocalRunner` at install and configure it directly at startup. Observe actual dispatch counts. | Archived Silo replay remains `InProcess`. Installation and startup refuse `LocalRunner` with zero bridge dispatch. External dispatch occurs only for explicitly authorized archived work under `InProcess`. CameraAgent retains publication authority and follows the defined outcomes without fallback. |
| Equivalent transports | Run one pinned sample and frozen input through a local executable and an authenticated service fixture. Repeat with a wrong service identity or implementation digest. | Valid requests yield equal output identity, descriptors, checksum and ordered sources, with accurate transport provenance. Unauthorized or mismatched routes fail before input disclosure. |
| Malformed and oversized response | Vary lengths, digests, media type, decoded size, descriptor, recipe, source order, schema, extra bytes and a second response using the same invocation. | Zero new discoverable products from invalid responses. A bounded quarantine record carries the expected reason and disposition. Raw evidence and previously accepted products keep their identities. |
| Cancellation and deadlines | With a fake clock and phase barriers, cancel during input, execution and output. Cross idle and absolute timeouts. Lose the lease or preempt immediately before publication and submit the late response. | No publication or successful completion for a fenced attempt. Drain and release all buffers, handles and child processes within the declared bound. Attempt accounting and retry classification match durable state. |
| Crash and restart | Kill the worker or host after claim, during transfer, after staging, and after durable publication but before acknowledgement. Retry under the new attempt. | Recover under existing leases with no lost acknowledged evidence. Adopt an identical committed product once. Quarantine conflicts, fence stale responses and reclaim orphan staging. |
| Boundary refusal | Try benign reads and connections to undeclared fixture resources under the sandbox. Exhaust declared scratch, output, process and memory caps with bounded fixture programs. Remove one required control before launch. | Fixture resources stay inaccessible, unauthorized network attempts produce no egress, and limit failures settle only the affected job. No unqualified launch, secret disclosure, leaked child or stale writable handle. |
| Full-frame and lane isolation | Run canonical `W1` Mono16 and `W2` RGGB16 through admitted transports, then saturate and fault bridge work concurrently with canonical `W6` live cadence and an unrelated lane. Repeat with the bridge disabled as the baseline. | Count full-frame copies, CPU, allocation/RSS, I/O, latency, throughput, queue count/bytes/age and drain. Backlog stays within declared bounds. Raw admission, cadence and unrelated-lane progress meet predeclared budgets. Outputs satisfy the same identity and evidence assertions. |

Use `W0` deterministic fixtures for focused fault ordering and the workload and
measurement rules in [performance validation](performance-validation.md#2-canonical-workloads)
for full frames. Record exact kernel/runtime, architecture, limits, volume,
concurrency, warm-up, duration and tolerated variance in the fixture manifest.
Use native Linux x64 and ARM64 evidence for any profile claiming both. Capture
the nearest built-in baseline and measure the host and external stages under
concurrent live pressure. A saturated bridge must produce bounded backlog and
visible reasons while live and unrelated work meet their independent budgets.

Future authorization requires an explicit scope decision outside the current
release, a reviewed conformance matrix with budgets for the chosen combination,
and ownership acceptance for every affected host boundary. Providing execution
evidence against these cases is a separate gate before activation. Plans that
change placement or storage semantics require the governing architecture or
install-contract decision first. Signing, package management, codecs, external
execution, installer changes and marketplace activation remain future work.
