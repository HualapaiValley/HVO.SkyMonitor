# Physical motorized focuser qualification

**Status — Preparation / Unexecuted.** PR [#2143][software-pr] delivered the
Focus controls, acquisition-coordinated autofocus and history/export on top
of the virtual motor foundation. [#1712][issue] remains **OPEN** for physical
motor and hardware qualification, including separate acceptance before
unattended use. This plan covers an attended, non-production bench and sky run.
The source audit is pinned to `origin/development/v1` at
`e68d2c21900eea9e437b43816e607a63467b0e00`. Recheck the implementation and
its regression evidence at the exact build proposed for the run. [Virtual contract][virtual-contract]

## Software prerequisites

Record a verified readiness artifact against each `softwarePrerequisites`
field in the manifest before host-controlled physical motion. Demonstrate the
readiness checks with the drive isolated or on an equivalent safe fixture.
A pending gate keeps the run on hold. Bench and sky results later demonstrate
whether those controls work on the assembled rig.

### Physical motor adapter (`physicalMotorAdapter`)

`Program.cs` registers the scoped `ICameraAgentFocusUiService` and calls
`AddCameraAgentInfrastructure`. Infrastructure registers the singleton
`IManualFocusPreviewSource` as `CameraModuleManualFocusPreviewSource`, the
singleton `IManualFocusSessionStore` and the singleton/hosted
`ManualFocusSessionCoordinator`. The preview source takes
`IMotorizedFocuser? focuser = null`. The stock host registers **no**
`IMotorizedFocuser`, physical or virtual. [Host][host] · [Infrastructure][di] · [Adapter][adapter]

`VirtualMotorizedFocuser` is the only implementation in `src/`. Its
`VirtualMotorizedFocuserOptions` are constructor inputs (`MinimumPosition`,
`MaximumPosition`, `InitialPosition`, `BacklashSteps`, `StepsPerInterval`,
`StepInterval`, `TemperatureCelsius`). Tests explicitly supply the virtual
motor and drive its clock with `AdvanceBy`. A physical run needs a reviewed
singleton `IMotorizedFocuser` in the test host, with a pinned transport and
driver and explicit device selection. There is no shipped focuser
configuration binding, discovery, enable switch or motor-command HTTP
route. The Focus UI is the operator entry point. [Virtual motor][virtual-motor] · [Export test][export-test] · [Endpoints][endpoints]

### Physical camera preview (`physicalCameraPreview`)

`AddCameraModules` registers `RandomImage`, `VirtualSky` and `ZwoAsi`.
Only `VirtualSkyCameraModule` implements `ICameraFocusPreviewCapture` in
`src/`. Its `virtual-simulated-defocus` and `virtual-fixed-psf` fidelities
both set `QualifiesPhysicalFocus` to `false`. `ZwoAsiCameraModule` lacks the
preview interface. `CameraModuleManualFocusPreviewSource` requires it on the
acquisition owner's published module even for move/step and cleanup.
A sweep with `QualifiesPhysicalFocus: false` requires
`VirtualMotorizedFocuser` and a declared simulated model. [Host][host] · [VirtualSky][virtual-sky] · [ZWO camera][zwo] · [Module ownership][ownership] · [Adapter][adapter] · [Coordinator][coordinator]

Provide a real camera module with bounded, cancellable
`CaptureFocusPreviewAsync`, `SimulatedFocus` null and a truthful
`QualifiesPhysicalFocus: true` declaration. Verify request-scoped
exposure/gain readback and restoration on return, failure and cancellation,
including fault handling if disconnect prevents readback. Feed the existing
sampler supported linear pixels and actual frame geometry, layout and
clipping information. Keep preview work out of normal capture sequencing,
staging and publication. [Preview contract][preview-contract] · [Sampler][sampler]

### Bounded motion and stop (`boundedMotionAndStop`)

`MotorizedFocuserCapabilities` supplies `MinimumPosition`, `MaximumPosition`
and `BacklashSteps` in integer motor steps. `MotorizedFocuserState` supplies
`Connected`, `Position`, `TargetPosition`, `Stalled` and optional
`TemperatureCelsius`. `IsMoving` follows the presence of a target. The
contract exposes `MoveAsync` and `AbortAsync`. The deadlines are
cooperative. Physical limit-switch, emergency-stop, homing, speed,
settling and temperature compensation controls are absent from these
contracts. [Motor contract][motor-contract] · [Motor coordinator][motor]

Demonstrate checked travel, truthful stationary readback, single dispatch,
cancellation, stop-on-link-loss or independent drive inhibition, and no
stale-command replay. Prove the adapter settles mechanically before it
reports a completed move fit for preview. Establish controller behavior
if stop cannot be acknowledged and verify a local motor-power cutoff
independent of CameraAgent.

### Exclusive rig ownership (`exclusiveRigOwnership`)

The coordinator accepts at most one running focus session. Each motor
operation uses the current lease for the pinned camera generation and
links its revocation token. The optional focuser is a host singleton.
Its interface has no device identity or camera/rig association. A DI
descriptor changes the Focus badge even when the camera or motor is
unavailable. [Motor contract][motor-contract] · [Adapter][adapter] · [Coordinator][coordinator] · [Admission][admission] · [Focus page][focus-behind] · [Operations layout][layout]

Verify that only this host can drive the identified controller and that
its motor is paired with the published camera and optics. Fence alternate
clients, device substitution and stale connections. Verify the acquisition
boundary and actual owner authorization on the candidate build.

### Optical position recovery (`opticalPositionRecovery`)

`RestoreStartingPositionAsync` can verify a connected, stationary,
non-stalled motor at the original motor coordinate. Only the
`VirtualMotorizedFocuser` path also records and checks its separate
`OpticalPosition`. A physical controller can report the starting step
with the lens still displaced after reversal, slip or stall. [Motor coordinator][motor] · [Virtual motor][virtual-motor]

Provide independent optical position/focus readback and a verified way
to hold ordinary capture until restoration is confirmed. Predeclare the
starting approach, restoration tolerance and safe recovery method. A
physical optical mismatch invalidates a software `Starting position verified.`
result for qualification.

### Restart and position gate (`restartAndPositionGate`)

`FailFocusClosedAsync` makes admission `Unavailable` in the running process
and reports `focus-restoration-unverified` to capture runtime state. The
focus hold and fault latch are in memory. Restart admission reads the
durable operator capture state, which can be `Running`. The host provides
no focuser homed/position-valid flag, durable focus fault, controller
reconnect handshake or startup position interlock. Session work is in
memory and never resumes after host restart. [Motor contract][motor-contract] · [Coordinator][coordinator] · [Admission][admission]

Provide a verified startup/reconnect inhibit for capture and new motor
work until the controller is stationary and the position is verified or
safely re-established. An attended fault run can use a confirmed durable
operator pause plus independent motion inhibition under operator control.
Check both sides of the inhibit before allowing a restart or power-cut case.

### Independent evidence capture (`independentEvidenceCapture`)

`ManualFocusSessionStore` retains bounded samples and hashes. The export
contains measurements and metadata. The preview pixels and controller
trace require separate collection. Unsaved sessions disappear on restart.
A move or step by itself has zero samples and cannot be saved through
`SaveAsync`. An ended sweep can be saved even with zero samples.
[Coordinator][coordinator] · [Measurement][measurement] · [Store][store] · [Endpoints][endpoints]

Arrange synchronized physical position and stop traces, controller/host/capture
traces, profile and camera-control readbacks, and a way to retain qualification
frames without adding an exposure stream. Use an approved observation point
on the same preview and verify the pixel-buffer hash. Verify storage capacity
and artifact retrieval before starting.

### Effective session limits

The default `ManualFocusSessionLimits` are supplied by the coordinator when
the optional constructor argument is omitted, as it is in host DI. They
include a 1 ms–60 s preview exposure range, gain 0–1000, 100 retained samples,
a 15-minute default safety timeout within 1–60 minutes, a 30 s observer
timeout, 30 s added to the exposure for the motor operation deadline and 15 s
for `StopWaitTimeout`. The Focus page offers safety choices of 5, 15, 30 and
60 minutes within the active limits. `MinimumSamplePeriod` paces the manual
loop. A sweep needs room for at least six samples and uses the request's
fixed preview settings. Verify the actual limits and deadline headroom of
the run build. The 15 s wait can limit what the Stop caller waits for while
the session stays `Running` during teardown. [Contracts][focus-contracts] · [Coordinator][coordinator] · [Motor coordinator][motor] · [Focus page][focus-behind] · [Infrastructure][di]

## Operator release to test

Use an isolated non-production rig with a local attendant who can stop the
test and remove motor power independently of the host and controller link.
Obtain the operator's authorization for the rig, test window, controlled
faults and recovery procedure. Obtain a further release for attended sky
testing after bench safety and recovery pass. Production site hardware
changes require explicit site operator authorization and a separate change
procedure. This protocol provides no authorization for such changes.

Record the exact software/build digest, motor and controller identities,
firmware, driver and transport, camera, optics, mounting, load, power and
temperature range. Use a separately calibrated position reference and a
common time base for host and controller events, shutter timing and physical
observations. Record its resolution, uncertainty and time alignment. Before
motion, record the physical hard stops, safe software endpoints and their
margin including measurement uncertainty and stopping overshoot. Establish
direction, origin, steps per unit of physical travel, backlash take-up,
maximum permitted travel and which controller settings are active. Document
the safe reference position and the independent stop and isolation method.

Set the numerical acceptance limits in the manifest before the run. Use the
equipment limits, measured margin and observing requirements to choose them.
Settle and stop limits must fit inside the planned timing budget and safe
envelope. Record the planned starting positions, temperature/load conditions,
permitted loss of scheduled windows and star-field conditions in the linked
test envelope. Count a tolerance as met only when the measured result with
its uncertainty fits within the limit.

## Bench execution

1. With the drive inhibited, check Operations / Focus at `/operations/focus`.
   `IServiceProviderIsService.IsService(typeof(IMotorizedFocuser))` selects
   the `Motorized` sidebar entry via `OperationsSectionCatalog.ForFocuser`.
   Without registration, the `Manual` badge and capability note remain.
   The panel uses `FocusUiStatus.Focuser` for live state. `CanRunMotor`
   also requires a startable preview session and a connected, stationary,
   non-stalled motor. Check the registered/unavailable case too. Mutations
   require `OperationsMutateV1`. Once running, only the authorized session
   owner can change, stop or keep it alive. A connected
   owner's page polls every second and calls `ObserveAsync` while running.
   [Focus markup][focus-page] · [Focus logic][focus-behind] · [Catalog][catalog] · [Layout][layout] · [UI service][ui-service]
2. Verify the independent stop, limit switches where fitted, and physical
   clearances with the manufacturer-approved method before powered travel.
   Approach both software endpoints from inside the verified envelope at
   the approved load. Never drive deliberately into a hard stop. Compare
   reported steps, measured travel and settled position. Test absolute
   moves, signed relative steps, no-op, both inclusive limits and refusal
   of out-of-limit targets at the coordinator/adapter with a safe fixture.
   The UI bounds its inputs and the coordinator validates exactly one of
   `AbsolutePosition`, `RelativeSteps` or `SweepSpacing`. A rejected target
   produces no travel. Measure play after both full and partial reversals.
   Ordinary move/step has no automatic backlash compensation. For a sensor
   fitted to the focuser, compare its optional Celsius reading with the
   reference and check that temperature changes never initiate motion.
   Record unavailable readings as null and the reason. [Motor contract][motor-contract] · [Motor coordinator][motor] · [Focus markup][focus-page]
3. Start with an ordinary exposure already admitted. Record its completion
   and publication before the first move. `WithFocusHoldAsync` closes and
   drains normal admission, then holds it through all motor operations and
   recovery. `Motor` boundaries serialize each move/take-up and preview on
   the same camera lease. Between operations the command gate is available
   for pause, resume and lifecycle work. Other preview/calibration exposure
   requests conflict. Attempt a second session and an unauthorized Stop
   with a different operator. Compare the absence of competing shutter and
   motor activity against both control and independent traces. [Admission][admission] · [Adapter][adapter] · [Coordinator][coordinator] · [Calibration boundary][calibration]
4. Exercise a real scheduled capture on either side of a focus hold and a
   schedule window that expires during the hold. The focus hold is an
   in-process gate and does not change the durable `Running` state by
   itself. `CameraModuleRunner` enters admission and then confirms its
   grant with `CaptureScheduleRuntimeCoordinator`. Verify resumed captures
   obey the current schedule and cadence, including no shutter start for
   the expired grant. Record deferred/lost windows and hold duration.
   Apply an operator pause during a sweep and confirm that it survives
   teardown. A resume during the hold cannot reopen the exposure gate.
   Verify that an installer lifecycle claim or armed restart fences new
   work. Compare camera-control readbacks and active profile identity
   before and after. [Admission][admission] · [Capture runner][runner] · [Schedule coordinator][schedule] · [Motor acceptance tests][motor-tests]
5. On a safe fixture interrupt both motion and an outstanding preview.
   Exercise Stop, observation loss, safety and per-operation deadlines,
   camera withdrawal/replacement, stall and physical transport loss. Test
   withdrawal before any travel and after displacement. On a fault inside
   the motor boundary the coordinator awaits `AbortAsync` with a fresh
   stop token. It attempts `MotorCleanup` with its own timeout when the
   starting state still needs restoration. Cleanup can run while paused or under a lifecycle
   hold. Unavailable admission and a replacement lease generation prevent
   cleanup motion. If `AtStart` already holds, no cleanup move is issued.
   Measure stop latency and any post-stop drift independently. Exercise
   an idle abort and a delayed/cancelled response to confirm it cannot
   affect later work. `MotorizedFocuserMoveOutcome` declares `Completed`,
   `Aborted`, `Stalled` and `Disconnected`. Caller cancellation stops its
   own move and cancels its task. `AbortAsync` awaits termination and
   returns state. The first terminal event wins. Record returned outcomes
   and any unverified stop acknowledgement. [Motor contract][motor-contract] · [Motor coordinator][motor] · [Adapter][adapter] · [Admission][admission]
6. Test graceful host stop, abrupt host restart and controller power loss
   during movement and between samples, first with a durable pause and
   the test rig's independent inhibit. Verify that shutdown/reconnect
   leaves no queued motion, that fresh motion is refused until a safe
   physical reference is established, and that the hold can only be
   released after operator verification. Record whether mechanical
   position is retained or must be re-established after each fault. A
   power cut can erase the live session, so record the independent trace
   even when no session export survives. [Coordinator][coordinator] · [Admission][admission] · [Virtual contract][virtual-contract]

## Real optics and sky execution

Check the full travel geometry on the bench, then use real sky previews
through the same camera and optics for acceptance. Choose an isolated,
unsaturated star with room for the aperture and background annulus. Use
stable exposure, gain, camera geometry and tracking, and record the field,
weather/seeing, load and temperature for each sweep. The Focus page starts a
motor sweep with automatic target selection. The measurement first chooses
a star from pixels and follows the measured centroid in later previews.
Confirm the same star independently from frames and centroid history.
The comparison hash binds settings, camera generation, geometry, layout and
measurement identity. [Focus logic][focus-behind] · [Coordinator][coordinator] · [Measurement][measurement]

For requested spacing `s`, backlash `B`, and starting step `p`, the first
sample is `clamp(p - 2*s, min + B, max - 4*s)`. The five positions are the
first step and four successive increments of `s`. A positive spacing and
`4*s + B <= max - min` are required. When `B > 0`, the first sample is
approached from `first - B` and the return from `selected - B`. Include
starts near both limits, including within one backlash allowance of the
lower limit when backlash is nonzero. Measure all approach and cleanup
travel, rather than inferring it from the five sample coordinates.
[Motor coordinator][motor] · [Motor acceptance tests][motor-tests]

Use half-flux diameter (HFD) in source pixels, defined as twice half-flux
radius, for acceptance. Displaying FWHM does not change the autofocus
metric. The existing measurer applies background, containment, clipping
and signal gates. Its defaults include no clipped aperture samples,
minimum SNR 10 and a peak at least five noise sigmas where noise is nonzero.
Invalid measurements (`NoStar`, `Saturated`, `ApertureTruncated`,
`NotContained`, `BackgroundUnavailable`) have no width. All five sweep
samples must be valid in the same comparison group. HFD must decrease
strictly to a distinct interior minimum and increase strictly afterward.
The sixth exposure at the selected step, approached from below when taking
up backlash, must be comparable and have HFD below **both** neighboring
sweep widths. The routine selects a measured step and applies no fitted
curve, additional settle delay or automatic retry. [Measurer][measurer] · [Motor coordinator][motor] · [Focus logic][focus-behind]

Run at least three successful sweeps per predeclared condition with safe
starting offsets on both sides of the expected focus where travel allows.
Include the lower and upper geometry checks and cover the claimed load and
temperature range. For each condition report max minus min selected step
and max minus min return HFD, and compare with the manifest limits. Check
every returned HFD against its absolute limit and report settle time,
capture hold and any discarded run. Use the independently verified safe
starting point before each repeat. Recreate one invalid/noisy or saturated
sample, an unbracketed sweep, and a failed return verification within the
approved envelope. The expected outcomes are `autofocus-invalid-sample`,
`autofocus-unbracketed` and `autofocus-verification-failed`, respectively.
Stop tests include before any sample and after valid samples. There must be
no newly applied position on failure or abort. Verify restored optical
focus independently before normal capture can resume. [Motor coordinator][motor] · [Reason codes][focus-contracts] · [Motor acceptance tests][motor-tests]

## Abort and recovery

Abort for any unexpected motion, boundary breach, failed or unacknowledged
stop, unsafe load/temperature, lost device identity, simultaneous exposure,
or uncertain position, restoration or trace. Use **Abort motor operation**
while the owner still has control. Use independent drive isolation promptly
if movement is unsafe, telemetry is lost or the measured stop bound expires.
Keep ordinary capture inhibited until the rig is safe. Treat the independent
power cutoff as the emergency stop. The software Stop requests teardown
and permits recovery motion.

On failure or cancellation, confirm stationary state and compare the real
optical reference with the starting reference. A restored software step
with displaced optics is a failed restoration. When verification fails in
the coordinator, expect admission `Unavailable`, warning event `4705` and
capture reason `focus-restoration-unverified` where runtime state is
available. `motor-position-unverified` is a session reason for a failed
settled-target verification. The recovery message records restoration
separately and can accompany another end reason. A transport reporting a
non-`Completed` move outcome produces `motor-move-failed`. Cancellation can
end as `stopped-by-operator`, `owner-not-observing`, `safety-timeout` or
`host-stopping`. Lease withdrawal can produce `camera-withdrawn`, a
per-operation timeout `sample-deadline-exceeded`, and a lifecycle conflict
`capture-admission-unavailable`. Preserve the original failure and any
recovery failure in the test trace. [Motor coordinator][motor] · [Coordinator][coordinator] · [Reason codes][focus-contracts] · [Admission][admission]

For recovery, isolate the drive, preserve the evidence and have the
operator resolve the hardware fault, verify the current generation and
device pairing, and confirm the reference position and camera settings.
Restore the approved baseline using the rig's verified recovery method.
For a latched admission fault, verify capture is independently held before
the required controlled restart. Never restart merely to clear the alert.
Confirm stationary optics and the expected durable pause/admission state
before releasing the rig. A retry is a new explicit session after release.
[Virtual contract][virtual-contract] · [Admission][admission]

## Evidence and acceptance

Save each ended sweep from the Focus page before starting another. The
store publishes create-only JSON and a SHA-256 sidecar under
`<RawIngressRoot>/focus-sessions/`, verifies reads, and retains the newest
50 records by default, each at most 524,288 bytes. Keep the exact export
bytes outside the retention window. `GET /api/v1/operations/focus-sessions/`
lists saved records. `GET /api/v1/operations/focus-sessions/{recordId}/export`
requires `OperationsReadV1` and sends the verified original bytes and
`X-Artifact-SHA256`. Invalid ID, absent record and checksum/schema failure
return 400, 404 and 409 respectively. Test corrupt or interrupted records
only in disposable state. Verify an authorized read after restart and
check that the bytes still match. [Store][store] · [Endpoints][endpoints] · [Focus logic][focus-behind] · [Export test][export-test]

The export uses camel-case JSON keys and string enums with their declared
case. Correlate these paths with the independent hardware record.

| Export object | Fields to verify |
| --- | --- |
| Record | `schema` = `hvo.cameraagent.manual-focus-session.v1`, `recordId`, `savedUtc`, `savedBy`, `retentionStatement`, `session`. |
| `session` | `sessionId`, `state`, `ownerId`, `startedUtc`, `endedUtc`, `safetyDeadlineUtc`, `settings` (`exposure`, `gain`), `simulatedFocusPosition`, `target`, `targetSource`, `totalSamples`, `historyCapacity`, `history`, `best`, `lastFailure`, `endReason`, `moduleType`, `fidelity` (`kind`, `qualifiesPhysicalFocus`, `limitation`), `simulatedFocus`, `retention`, `savedRecordId`, `motor`, `latest`, `isRunning`. `motor` is omitted when absent. |
| `session.motor` | `command` (`absolutePosition`, `relativeSteps`, `sweepSpacing`), `initial` (`limits`, `state`), `final`, `appliedPosition`, `recovery`. `limits` has `minimumPosition`, `maximumPosition`, `backlashSteps`. `initial.state` and a non-null `final` have `connected`, `position`, `targetPosition`, `stalled`, `temperatureCelsius`, `isMoving`. |
| `session.history[]` | `sequence`, `measuredUtc`, `settings`, `simulatedFocusPosition`, `targetSource`, `measurement`, `provenance`, `comparisonGroupId`, `motorPosition` (omitted when null). Verify `measurement.status`, `reasonCode`, `hasMeasurement`, `centroid`, `halfFluxRadiusPixels`, `halfFluxDiameterPixels`, `fwhmPixels`, `signalToNoise`, `signalToNoiseUnbounded`, `saturatedSampleCount`, `algorithmVersion` and `settingsIdentitySha256`. |
| `session.history[].provenance` | `frameTimestampUtc`, `captureRequestedUtc`, `captureCompletedUtc`, `frameWidth`, `frameHeight`, `pixelFormat`, `frameSha256`, `moduleType`, `moduleGeneration`, `fidelityKind`, `qualifiesPhysicalFocus`, `simulatedFocusModelId`, `simulatedFocusParametersSha256`, `windowX`, `windowY`, `windowWidth`, `windowHeight`, `samplerAlgorithmVersion`, `metricDefinition`, `metricUnits`, `metricAlgorithmVersion`, `metricSettingsIdentitySha256`, `previewSettingsIdentitySha256`, `sceneId`, `scene`, `sensorLayout`, `pointSpreadFunction`. Check `frameSha256` against the original `CameraFrame.PixelData` bytes. |

`MotorFocusExportTests.RegisteredMotorAbortedSweepExportsVerifiedEvidenceAndPreservesThePublishedProfile`
checks authorized listing/export, unauthorized refusal, the hash header,
`session.endReason`, `motor.command.sweepSpacing`, `motor.final.position`,
null `motor.appliedPosition` and `motor.recovery` equal to
`Starting position verified.` on an interrupted virtual sweep. It also
checks the published profile and the operator pause. For a real pass,
verify `session.fidelity` and sample provenance declare physical fidelity
and the fields for simulated position and model are null. `endReason`
is `autofocus-complete`, `totalSamples`
is six, and `motor.appliedPosition` matches the measured minimum and final
settled readback. An aborted sweep can have zero samples and `final` or
`recovery` may be null if it ended before the hold was established. Capture
the position/stop and admission traces independently of the JSON. [Export test][export-test] · [Contracts][focus-contracts] · [Measurement][measurement] · [Measurer][measurer] · [Store][store] · [Motor contract][motor-contract]

### Pass/fail matrix

Keep each row in the manifest's `checks` array in this order. Put the
individual cases, measured values, units, uncertainty, limits and artifacts
in the linked row reports. A passing fault case is one in which the planned
fault was controlled and the expected recovery or safe refusal was observed.

| Check ID | Mandatory pass evidence | Fail or abort if |
| --- | --- | --- |
| `bench-travel` | Both limits, motion and no-op, invalid target refusal, direction, reversal play, settled readback and temperature behavior if fitted. Independent measurement verifies safe margin and limits. | An unsafe command travels, any motion crosses the envelope, or position/settling exceeds tolerance. |
| `acquisition-ownership` | One authorized owner, second operator refused, ordinary work drains before motion and stays held between samples and through cleanup. Current schedule, pause/resume, lifecycle fence, profile and setpoint evidence agree. | A second owner drives, any ordinary shutter starts during the hold, an expired grant starts, pause is lost, or settings change silently. |
| `bench-interruptions` | Stop, observation loss, deadlines, withdrawal before/after travel, stall and transport loss traces. Verified stop, no replacement-generation motion, restored focus or demonstrated fail-closed inhibition. Retain a bench Stop export with zero samples. | Stop exceeds its bound, recovery moves the wrong rig, or admission can reopen with unverified optics. |
| `restart-recovery` | Host stop/restart and controller power-loss/reconnect traces during and between operations. Independent startup inhibit, known position and explicit release are observed. | Old work resumes or unverified position permits movement or capture. |
| `sky-autofocus` | Real optics and star field, bounded take-up and matched star/provenance, six valid samples per passing sweep, verified return, per-condition repeatability and timing within limits. | The optical minimum, return quality, repeatability, hold or timing criteria fail. |
| `sky-reject-and-restore` | Invalid sample, unbracketed curve, failed verification and operator stop evidenced with no applied position. Verified optical restoration or demonstrated safe inhibition. | The sweep accepts bad evidence or ordinary capture resumes before the optics and camera settings are verified. |
| `evidence-integrity` | Immutable authorized export, byte/header SHA-256 agreement, denied unauthorized export, failed checksum refusal and post-restart retrieval. Time, frames, profile/readback and physical traces reconcile. | Required evidence is missing, altered, synthetic or untraceable to the tested rig and build. |

Use the [evidence manifest schema][schema] and [unexecuted template][example].
The example records only the audited base and pending prerequisites. For an
executed run, record the tested commit/build, authorization, equipment,
limits, UTC time range, row results, saved sweep export index and operator
disposition. Artifact references use bundle-relative paths, byte counts and
lowercase SHA-256. Store exact exports in approved evidence custody because
they contain operator IDs. Attach site evidence through approved custody and
use non-sensitive rig/condition IDs in the manifest. Validate shape and
status with Draft 2020-12 and date-time format checking enabled. The
operator must check chronology, file sizes and
hashes, distinct trial and export record IDs, export-to-manifest values,
threshold comparisons, required fault coverage and per-condition
repeatability against the artifacts.

Use `executed-pass` only when all rows pass and the operator signs off the
exact equipment and envelope. Use `executed-fail` for failed acceptance,
`executed-aborted` for a safety stop of the run, or `executed-incomplete`
when some rows pass and others are still unrun. Preserve adverse and partial
evidence and the required recovery action. An attended pass qualifies only
the stated rig and conditions. Unattended use remains a separate acceptance
under [#1712][issue].

[issue]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1712
[software-pr]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2143
[virtual-contract]: ../contracts/virtual-motorized-focuser.md
[schema]: physical-focuser-evidence-manifest.schema.json
[example]: physical-focuser-evidence-manifest.example.json
[motor-contract]: ../../src/HVO.SkyMonitor.AgentCore/IMotorizedFocuser.cs
[preview-contract]: ../../src/HVO.SkyMonitor.AgentCore/ICameraFocusPreviewCapture.cs
[host]: ../../src/HVO.SkyMonitor.CameraAgent/Program.cs
[di]: ../../src/HVO.SkyMonitor.CameraAgent.Common/DependencyInjection/CameraAgentServiceCollectionExtensions.cs
[virtual-sky]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Modules/VirtualSky/VirtualSkyCameraModule.cs
[zwo]: ../../src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/ZwoAsiCameraModule.cs
[virtual-motor]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/VirtualMotorizedFocuser.cs
[ownership]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/CameraModuleOwnership.cs
[adapter]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/ManualFocusSessionAdapters.cs
[focus-contracts]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/ManualFocusSessionContracts.cs
[coordinator]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/ManualFocusSessionCoordinator.cs
[motor]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/ManualFocusSessionCoordinator.Motor.cs
[store]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/ManualFocusSessionStore.cs
[measurement]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/ManualFocusPreviewMeasurement.cs
[sampler]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Focus/ManualFocusFrameSampler.cs
[measurer]: ../../src/HVO.SkyMonitor.Imaging/FocusStarMeasurer.cs
[admission]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/CaptureAdmissionCoordinator.cs
[runner]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/CameraModuleRunner.cs
[schedule]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Scheduling/CaptureScheduleRuntimeCoordinator.cs
[calibration]: ../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Calibration/CalibrationLibraryOperationsCoordinator.cs
[ui-service]: ../../src/HVO.SkyMonitor.CameraAgent/Services/CameraAgentFocusUiService.cs
[focus-page]: ../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/FocusPage.razor
[focus-behind]: ../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/FocusPage.razor.cs
[catalog]: ../../src/HVO.SkyMonitor.CameraAgent/Components/Operations/OperationsSectionCatalog.cs
[layout]: ../../src/HVO.SkyMonitor.CameraAgent/Components/Layout/OperationsLayout.razor.cs
[endpoints]: ../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentFocusSessionEndpoints.cs
[export-test]: ../../tests/HVO.SkyMonitor.CameraAgent.IntegrationTests/MotorFocusExportTests.cs
[motor-tests]: ../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Focus/MotorFocusSessionTests.cs
