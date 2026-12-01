# Physical GPS/PPS qualification plan

**Status — Preparation / Unexecuted.** PR #2209 shipped the standalone
CameraAgent serial NMEA RMC/GGA reader, rising DCD PPS, receiver monitor, and
System control **Time** panel on `development/v1` at
`0e904b6c9de171d47c2e87d3cd3cc49837abf807`. #1710 remains **OPEN** solely for
physical receiver qualification on real Linux x64 and ARM64 hardware. This
protocol uses the live `origin/development/v1` source inspected at
`e68d2c21900eea9e437b43816e607a63467b0e00`. Use the build under test to recheck
any code differences before applying its results. [#1710 acceptance criteria](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1710) ·
[Merged software and remaining scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1710#issuecomment-7251415944) ·
[PR #2209](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2209) ·
[Physical evidence requirements](gps-preparation.md#cancellation-and-software-validation)

## Bench prerequisites

Run all four phases on isolated, non-production hardware on each architecture.
Use a physical receiver and antenna with an adequate sky view. Choose a receiver
and adapter that can exercise the four baud rates and both RMC output profiles
below. Record the receiver make, model, firmware, antenna and sky conditions,
the USB/UART adapter or native UART controller and chipset, the Linux driver
and kernel, and the exact CameraAgent commit and artifact hash. Verify that
the CameraAgent process runs on the matching native architecture. Results
apply to the recorded receiver, adapter, wiring, deployment and settings.
Keep unsupported or untested combinations open.

1. Record the bench operator's authorization, the test window and the
   rollback baseline. Save the effective GPS and time-server settings, tty
   identity and attributes, deployment/device permissions, and host time
   service state. Use the passing bench evidence and separate, explicit
   operator authorization before changing any site hardware, wiring, device
   permissions, container mapping or clock configuration.
2. Check the receiver/adapter electrical specifications and document the
   interface, signal levels, ground, pin routing, and pulse polarity. Wire
   PPS to the adapter's DCD input and confirm that the intended UTC edge is a
   logical low-to-high transition at the tty. Measure high width and the
   low interval under representative load against the Phase 2 bounds. Both
   states must be observable across the worker's nominal 10 ms PPS polling
   interval and actual scheduling variation.
3. Reserve the tty for CameraAgent. Keep `gpsd`, `chronyd`, serial consoles and
   terminal tools off that tty while the worker is active. CameraAgent owns
   one descriptor for its session and does not request a tty exclusivity
   ioctl. Concurrent readers can consume its bytes or change termios.
   Use passive wire capture or process/kernel observation for timing.
   The host OS time service remains responsible for discipline and can
   use a separate source. CameraAgent measures the clock.
4. Confirm host node ownership/mode and effective runtime UID, GID and
   supplementary group access under the deployment's actual device and
   security policy. If using udev for permissions, verify the result again
   after reconnect. For a native process, record the same resolved physical
   tty node in `transport.hostTty` and `transport.agentTty`. In a container,
   supply a single host-device mapping to an allowed, numbered character
   device name inside CameraAgent. For example, a bench Docker deployment
   can supply `--device=/dev/ttyUSB0:/dev/ttyUSB0:r` and the appropriate
   runtime group access. Configure the **inside** path. Confirm that the
   runtime permits read and the tty ioctls with that mapping. Container
   `transport.hostTty` may be a udev alias under `/dev/serial/by-path/` with
   colons. Record the resolved physical tty and its identity in
   `transport.deviceAccess`. Verify the mapping reaches that tty. The
   installer-generated CameraAgent Compose template supplies no GPS device
   mapping and drops all capabilities. The native adapter expects the
   deployment to provide access.
   [LinuxGpsSerialDevice](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/LinuxGpsSerialDevice.cs) ·
   [ComposeDeployment](../../src/HVO.SkyMonitor.Deployment.Cli/ComposeDeployment.cs)
5. Verify that the mapped node is the intended receiver. The adapter opens
   only the configured path with `O_RDONLY`, `O_NONBLOCK`, `O_CLOEXEC`,
   `O_NOCTTY` and architecture-specific `O_NOFOLLOW`. The final component
   must be the actual tty node for this procedure. A final symlink is
   rejected, including a path with an allowed name that points to a tty.
   The adapter uses `TCGETS` (`0x5401`) and `TCSETS` (`0x5402`) with the
   36-byte Linux termios layout to set raw 8N1, receiver enabled, no
   modem/flow control and `VMIN=1`. It flushes input with `TCIFLUSH` on
   open and attempts to restore the saved termios on close. An unplugged
   device can refuse restoration. Device access uses Linux x64 or ARM64
   **process** architecture and the worker is registered on those
   platforms. [LinuxGpsSerialDevice](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/LinuxGpsSerialDevice.cs) ·
   [LinuxOpenFlags](../../src/HVO.SkyMonitor.LocalFiles/LinuxOpenFlags.cs) ·
   [AddCameraAgentInfrastructure](../../src/HVO.SkyMonitor.CameraAgent.Common/DependencyInjection/CameraAgentServiceCollectionExtensions.cs)

Record these checks as `benchReadiness`. Prepare a UTC-traceable reference
independent of the receiver under test, such as a separate PPS-disciplined
NTP reference, a PTP reference, or an oscilloscope referenced to independently
known UTC. Document calibration, resolution, timebase alignment, and
uncertainty. Keep that reference observable when CameraAgent's network time
queries are isolated.

## Phase 1 — NMEA-only acquisition, diagnostics and settings

1. Start with **Network time servers**, then select **Network and GPS
   receiver** with **Use rising DCD PPS** clear. Set the **Serial device**
   and **Baud rate** and choose **Save receiver**. Match the baud at the
   receiver and CameraAgent. Run acquisition at each of `4800`, `9600`,
   `38400` and `115200`, keeping the receiver output within what the tty can
   deliver. Show `Available` from real RMC and fresh GGA at each rate.
   Record `nmea4800`, `nmea9600`, `nmea38400` and `nmea115200`.
2. Verify the operator file round-trips the four `CameraAgent:TimeSync:Gps`
   keys. Defaults are `Enabled=false`, `Device=""`, `BaudRate=9600`, and
   `UsePps=false`. A nonempty device or an enabled receiver requires a
   decimal-numbered `/dev/ttyS`, `/dev/ttyUSB`, `/dev/ttyACM`,
   `/dev/ttyAMA` or `/dev/pts/` path of at most 255 characters.
   Use a physical tty for qualification. Verify a disallowed path and a
   malformed or unsupported baud or boolean through the form or a controlled
   bench configuration edit as applicable. Invalid settings prevent a device
   open and surface a validation message. Reopen the panel to check the
   effective settings. Verify that a stale file version conflicts without
   overwriting, and that an override of any GPS key blocks saving. Record
   `settingsRoundTrip`. [GpsReceiverSettings](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsReceiverSettings.cs) ·
   [TimeSyncSettings](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/TimeSyncSettings.cs) ·
   [CameraAgentTimeSyncUiService](../../src/HVO.SkyMonitor.CameraAgent/Services/CameraAgentTimeSyncUiService.cs)
3. Compare **Fix**, **Satellites / fix quality**, **Last sentence** and
   **Host offset at NMEA arrival** against the observed stream facts. GPS
   diagnostics appear when the receiver is enabled. **PPS signal** and **Host
   offset at PPS edge** (offset with ± uncertainty) appear when PPS is
   enabled. The host-offset readouts display the inverse of the internal
   reference-minus-host offset, with display rounding. **Last sentence** is
   the host-reported receipt time of the last accepted RMC or GGA, displayed
   in site time with a UTC fallback. The arrival offset includes serial
   latency and ages using monotonic receipt time against the current host
   wall clock. Observe the read-only state for an operator without
   operations-change rights. Editing
   requires a registered reader, operations-change access and a readable
   operator settings file with a current version and no GPS key overrides.
   On both bench architectures verify that the unsupported explanation is
   absent. The panel keeps it for a host without a registered reader. Before
   the initial clock result the fix readout can show **Awaiting measurement**.
   Use **Refresh** on System control to read a new view.
   [TimeSyncPanel markup](../../src/HVO.SkyMonitor.CameraAgent/Components/Operations/TimeSyncPanel.razor) ·
   [TimeSyncPanel logic](../../src/HVO.SkyMonitor.CameraAgent/Components/Operations/TimeSyncPanel.razor.cs) ·
   [ControlPage refresh](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/ControlPage.razor.cs) ·
   [ClockFormat](../../src/HVO.SkyMonitor.CameraAgent/Components/Operations/ClockFormat.cs)
4. Observe the fix transition during acquisition or antenna signal loss.
   Valid time evidence uses checksummed GP/GN RMC with status `A`, measured
   mode `A`, `D`, `P`, `R` or `F` if a mode field is present, and
   receiver UTC from 2026-01-01 through the end of 2035 inclusive. This
   date window is independent of host UTC. GP/GN GGA accepts quality 0–8
   and satellite count 0–99. Fresh quality 0 or a parsed RMC with invalid
   fix yields `NoFix`; a valid RMC with positive, missing or expired GGA
   can show `Available`. GGA alone leaves the RMC state `Missing` on a
   new session. For negative inputs, use the bench receiver's controls
   or an isolated serial fixture on the bench. Confirm recovery after invalid
   checksum, out-of-window date, invalid RMC status/mode and overlong lines.
   Expect a parsed status `V`, unsupported present mode or out-of-window
   date to revoke the fix. Malformed frames such as a bad checksum are
   ignored and do not refresh evidence. The parser accepts seconds 00–59
   with up to seven fractional digits. The 82 ASCII-character limit counts
   terminal CR and excludes LF. A line can span multiple polls, each of
   which reads at most 512 bytes. The worker waits 40 ms between polls
   with PPS off and 10 ms with PPS on, in addition to its work and
   scheduling time. Framing errors discard through LF.
   [GpsTimeReader.Consume and Accept](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsTimeReader.cs) ·
   [GpsReceiverMonitor.PollAsync and ReceiverEra](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsReceiverMonitor.cs)
5. With the tty still open, pause RMC and GGA separately to verify the
   five-second monotonic expiry. At five seconds from the last parsed
   RMC, **Fix** goes `Stale` and its arrival offset clears, even with
   fresh GGA. At five seconds from the last accepted GGA, satellite
   count and quality clear independently. **Last sentence** can retain the
   latest receipt time while evidence ages. If antenna loss still produces
   no-fix sentences, verify `NoFix` and use a controlled pause for the stale
   case. Resume output and show new evidence. Record `nmeaExpiry`.
6. Inspect logs across acquisition, invalid input and loss, and inspect the
   saved GPS section for raw sentence leakage without retaining receiver
   payloads. Record the status transitions and leakage check as
   `nmeaDiagnostics`. Live receiver events are 7650 (open, with device,
   baud and PPS enabled), 7651 (fix state), 7652 (PPS state and qualified
   flag, with PPS enabled) and 7653 (failure, operation `open` or
   `poll`, and exception type). Open/fault messages are separately
   throttled to 30 s. Fix and PPS diagnostics are sampled at the active
   configuration check and report changed states at most every 30 s per
   diagnostic. Use live views and traces for brief transitions.
   [GpsReceiverMonitor.ReportSignals](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsReceiverMonitor.cs)

## Phase 2 — Rising DCD PPS and high-rate RMC

Enable **Use rising DCD PPS**. The Linux adapter calls `ioctl(TIOCMGET)`
(`0x5415`) on the open tty and reads carrier detect from bit `0x40`
(`TIOCM_CAR`, also called `TIOCM_CD`). A nonzero ioctl result yields
unknown carrier, clears PPS evidence and leaves the NMEA read path active.
The reader uses sampled DCD on that descriptor. A receiver or adapter that
exposes PPS on another input or node does not meet this interface. Open or
sample traces should use metadata only and must not add a second tty reader.
[LinuxGpsSerialDevice.CarrierDetect](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/LinuxGpsSerialDevice.cs) ·
[GpsReceiverMonitor.PollAsync](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsReceiverMonitor.cs)

1. Run first at 1 Hz RMC and then at a configured rate greater than 1 Hz
   with actual fractional timestamps. For each profile, predeclare a
   capture window under representative load. Sample at least **60 consecutive
   1 Hz PPS pulses** over **at least 60 s** and require **zero missed
   observations**. Count each reference pulse without a usable worker edge
   and RMC observation as missed. Record `captureDurationS`, `pulsesSampled`
   and `missedObservations`. Record `minDcdHighMs`, `maxDcdHighMs` and
   `minDcdLowMs`. Each must be **≥10 ms and <1000 ms**. Check
   `minDcdHighMs <= maxDcdHighMs` against the trace during evidence review.
   Correlate independent UTC, the electrical DCD edge, UART line start and
   completion, and driver-side availability of the DCD change. Bound the
   worst absolute DCD delivery error at the tty versus UTC to **≤5 ms**,
   including the adapter and measurement uncertainty.
   Electrical PPS at the receiver alone cannot prove this bound. The
   application adds 5 ms to its uncertainty and does not measure or
   enforce that delivery assumption.
2. For each sampled pair, record the worker's bracket from immediately
   before the last low carrier read to immediately after the first high
   carrier read. The bracket must be **≤100 ms**, and that first-high
   poll must return zero serial bytes. A receiver that sends serial bytes
   too soon for the worker to observe high separately can miss pairing.
   Measure or conservatively bound the worker timestamps. A pulse seen on
   a scope or an `Available` **PPS signal** alone cannot establish a
   qualified pair. [Observation method](#observation-method)
3. Verify the first parsed RMC after the edge names that UTC second
   with an integral timestamp, starts after the edge and ends
   **≤800 ms** after the physical rising edge. Separately verify the
   worker consumes the complete LF-terminated line **<800 ms** after
   the first sampled high, and captures that same pending edge at the
   start of the line. The reader checks for an integral timestamp and
   pairs it with the pending edge. Align the named second with the
   independent UTC reference to detect a receiver that labels the wrong
   second. An RMC processed first with a fractional timestamp consumes
   the pending edge without forming a pair. While fresh GGA exists,
   quality 1–5 permits PPS and quality 6–8 withholds it even when
   the diagnostic fix is `Available`. Missing or expired GGA does not
   bar an otherwise qualified pair. [GpsTimeReader.ObserveRisingEdge, Accept and GetStatus](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsTimeReader.cs)
4. Record both profiles in `ppsTiming`, with waveform and timing evidence
   in `ppsOneHz` and `ppsMultiHz`. At multi-Hz, capture status after the
   whole-second pair and after fractional fixes within that same second.
   Correlate decoded RMC UTC with the new NMEA receipt and arrival offset.
   Use the poll trace and Time panel to verify the PPS measurement stays
   anchored to the original edge. Check **Measured** when the headline uses
   PPS. The PPS offset projects from that edge against current host UTC.
   The uncertainty uses the original bracket plus 5 ms and the current
   wall-clock sampling time. Account for that sampling time, any host slew,
   and the Phase 3 display-rounding allowance. After a captured fractional
   fix, suppress subsequent pulses and RMC on the bench while keeping the tty
   open and DCD readable. Use fresh views with sample times bounded just
   before and at or after five seconds from the paired edge, while the later
   RMC is still fresh. Confirm the PPS pair expires from its own edge time.
   Resume pulses and RMC to establish a new pair.
   [GpsTimeReader.GetStatus and PpsPair](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsTimeReader.cs)
5. Use controlled negative inputs on the isolated bench and record
   `ppsRejectsAmbiguity`. Observe startup with DCD already high, carrier
   unreadable with valid NMEA, no dated RMC, an expired edge, queued bytes at
   the first high, a line spanning the edge, a wide bracket, a late or
   fractional first RMC and invalid fix/quality. Show loss or absence of a
   qualified offset for each, including a short-pulse or stuck-carrier
   case with no new observed low-to-high transition. Clear prior evidence
   between trials where needed. Hardware-free boundary tests can support
   fault diagnosis. Keep evidence from an injected signal identified as
   such and use the real receiver for the positive timing profiles.

### Observation method

Use the exact unmodified release identified by `run.cameraAgentCommit`
and `run.cameraAgentArtifactSha256`. At the inspected source revision,
receiver logs expose state changes, and the Time panel shows rounded PPS
values. The worker's edge timestamps, bracket and first-high byte count
require separate observation.

- Passively capture DCD and UART TX against the independent UTC reference
  with an oscilloscope or logic analyzer. Correlate the waveform with the
  driver's carrier-state update to bound the DCD delivery error. Keep
  CameraAgent as the sole tty reader.
- Trace the worker's tty descriptor with read-only kernel or process probes.
  Record monotonic timestamps, the DCD bit returned by `ioctl(TIOCMGET)`,
  and `read` results and counts without serial payloads. The worker treats
  `EAGAIN` and `EINTR` as empty reads. To conservatively bound the worker's
  edge bracket, start at the read return from the poll preceding the last
  low and end at the read entry immediately after the first high. Those
  events enclose both worker timestamps, including time outside the ioctls.
  Correlate decoded frame boundaries with the traced read counts. The
  first-high ioctl return and the next poll's ioctl entry after the read
  containing the RMC's LF bound the elapsed time to acceptance when that
  RMC is identifiable. Read-only probes on the release process can confirm
  reader boundaries and pair identity where the trace alone is ambiguous.
  [GpsReceiverMonitor.PollAsync](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsReceiverMonitor.cs) ·
  [GpsTimeReader.Accept](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsTimeReader.cs)
- Measure probe overhead with tracing off and on under representative load.
  Record the scheduling effect and account for probe overhead, timestamp
  alignment and measurement error in the timing bounds. Inspect reader state
  in dumps only outside timed windows and keep dump contents out of the shared
  evidence. Treat measurements with unresolved timing or pair identity as
  inconclusive.

A separately built diagnostic artifact is permitted on the isolated bench for
supporting observations. If used, record its distinct SHA-256, the probes and
measurement method, and the measured upper bound on added timing overhead in
`run.instrumentation` (`artifactSha256`, `description` and `overheadMs`). Identify
which artifacts came from each build. Every passing case and the final verdict
require confirmation on the exact unmodified release. A read-only endpoint or
EventSource for unrounded values can be a separate follow-up.

## Phase 3 — Clock verification and independent reference

Keep clock checking enabled throughout this phase. Use **Check now** or
wait for a completed scheduled round after changing network or kernel
conditions. **Check now** requires operations-change access, joins an
in-flight round and rate-limits new on-demand checks to one every 30 s.
The latest completed round retains its selected SNTP result and kernel
state until a new round completes, while the read view attaches current
receiver evidence. Isolate SNTP replies to CameraAgent on the bench and
verify that no selected server remains in the completed offline round.
An empty server list uses the default `pool.ntp.org`. The default check
interval is 30 min and the query timeout defaults to 2 s. The clock
tolerance defaults to 500 ms, clamped to 10 ms–60 s.
[ClockSyncMonitor](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/ClockSyncMonitor.cs) ·
[TimeSyncSettings](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/TimeSyncSettings.cs)

Compare the qualified PPS offset with the independent reference at the
same monotonic sample instant. Trace the reader sample or bracket it with
the **Refresh** request and updated Time panel render, then account for
timebase alignment and any offset change across that interval in
`alignmentUncertaintyMs`. Choose a bench tolerance and controlled offsets
that keep both PPS readouts in millisecond format. `ClockFormat` uses
`Math.Round` for whole-millisecond display. Record both offsets as
**reference minus host** in milliseconds. A displayed host offset marked
**ahead** is negative in `gpsPpsOffsetMs`, **behind** is positive, and
**0 ms** is zero. Record the displayed uncertainty in `gpsPpsUncertaintyMs`
and the effective configured tolerance in `toleranceMs`.
[ClockFormat](../../src/HVO.SkyMonitor.CameraAgent/Components/Operations/ClockFormat.cs)

Allow **±0.5 ms per rounded PPS quantity**. The absolute difference
between the recorded PPS and reference offsets must be at most the sum
of the displayed PPS uncertainty, the reference and alignment uncertainties,
and **1.0 ms** total display allowance (0.5 ms for each PPS quantity).
For the table below, use the signed PPS offset and uncertainty ranges
implied by their rounding, respecting the 5 ms uncertainty floor. Each
inequality must hold across those ranges. Repeat a trial with clearer
margins or record it as inconclusive if rounding prevents a determination.
Use independently observed offset intervals wholly within or wholly beyond
the configured tolerance for the corresponding pass and drift trials,
including alignment error. An independent reference too uncertain to
resolve the case is inconclusive. Make deliberate drift or kernel-state
changes only on the authorized isolated bench and confirm the actual
kernel state in the new round. The Linux reader uses read-only
`adjtimex` (`modes=0`). It treats `TIME_ERROR` (5) or `STA_UNSYNC`
(`0x0040`) as unsynchronized on a successful call. A refused or unavailable
read gives `Unknown`, which differs from `Unsynchronized`.
[LinuxKernelClockReader](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/KernelClockReader.cs)

| Manifest case | Setup and acceptance |
| --- | --- |
| `sntpPrecedence` | Make at least one valid SNTP server answer while PPS is paired. If multiple servers answer, confirm the valid reply with the shortest round trip is selected. The clock verdict and headline use SNTP even when PPS diagnostics could support a different verdict. Capture the selected row, its stratum and round trip, and the simultaneous PPS readout. |
| `ppsWithinTolerance` | No successful SNTP result, qualified PPS, and `abs(offset) + uncertainty ≤ tolerance` with kernel `Synchronized` or `Unknown`. Expect `InTolerance` and a healthy clock check that explicitly credits GPS/PPS. |
| `ppsDrift` | No successful SNTP result and `abs(offset) − uncertainty > tolerance`. Expect `Drifting` and a degraded clock check. This branch takes precedence even if the kernel is unsynchronized. |
| `ppsUnsynchronized` | No successful SNTP result, in-tolerance PPS interval, and an explicitly `Unsynchronized` kernel. Expect `Unsynchronized` and a degraded clock check even though the measurement is in tolerance. |
| `ppsInconclusive` | No successful SNTP result, `abs(offset) + uncertainty > tolerance` and `abs(offset) − uncertainty ≤ tolerance`. Expect `HostSynchronized` for a synchronized kernel, otherwise `Unverified`. Confirm that PPS is visible under receiver diagnostics while the headline does not credit GPS/PPS. |

Record synchronized observations and uncertainty for each offline case in
`clockComparisons`, along with the Time panel and **Health** evidence.
The Time panel headline shows **Clock offset**, **Answered by**,
**Round trip**, **Measured**, **Tolerance**, and **Host time service**.
For an offline PPS verdict of `InTolerance`, `Drifting` or `Unsynchronized`,
**Answered by** shows **GPS/PPS**, **Measured** uses the paired edge's
host observation time, and **Round trip** is blank (em dash). **Health**
shows **Clock drift** with GPS/PPS attribution for those measurements.
`HostSynchronized` (rendered **Host synced**) can be healthy without PPS.
Unavailable or unqualified GPS falls back to `HostSynchronized` or
`Unverified` according to kernel evidence when no server answered. Loss of
the tty is a receiver diagnostic. If PPS was the sole evidence, losing it
can degrade the clock check to `Unverified`. The clock check only reports
healthy or degraded, and **Set host clock** stays disabled (**Host only**).
[ClockAssessment](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/ClockAssessment.cs) ·
[ClockHealthCheck](../../src/HVO.SkyMonitor.CameraAgent/HealthChecks/ClockHealthCheck.cs) ·
[TimeSyncView.HeadlineGps](../../src/HVO.SkyMonitor.CameraAgent/Services/CameraAgentTimeSyncUiService.cs) ·
[CameraAgentSystemUiService.ClockFact](../../src/HVO.SkyMonitor.CameraAgent/Services/CameraAgentSystemUiService.cs) ·
[HealthPage.ClockDriftTitle](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/HealthPage.razor.cs)

## Phase 4 — Device faults, reconfiguration and shutdown

1. Test a missing device and a permission-denied dedicated device. Verify
   that **Fix** shows `Unavailable` after a clock round in both cases.
   Restore access, acquire fresh RMC/GGA and PPS, and hot-unplug while
   sampling. Verify that the fault revokes the old session, clears PPS and RMC/GGA
   diagnostics, and closes the descriptor. With SNTP answering, the
   headline stays network-based. Offline, verify the kernel fallback.
   Reconnect to the same mapped node and observe a fresh fix and pulse.
   Record the elapsed time to detection, reopen and new evidence.
   The worker retries after a one-second delay, and it does not discover
   a renumbered device. If the OS changes the tty or the container still
   holds the old mapping, verify its identity and correct the approved
   mapping/settings before retrying. Record `deviceFaultRecovery`.
2. Toggle `UsePps`, change the configured device or baud, and verify
   a new session with no inherited fix, partial sentence or PPS pair.
   Select **Network time servers**, save and verify release of the tty,
   removal of GPS diagnostics and unchanged network checking. Re-enable and
   verify reacquisition. Also exercise `CameraAgent:TimeSync:Enabled=false`.
   It releases the tty and reports **Checking off**. The worker re-reads
   configuration about once per second. Record `configurationRecovery`.
   [GpsReceiverMonitor.ExecuteAsync and PollAsync](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/GpsReceiverMonitor.cs) ·
   [CameraAgent service registration](../../src/HVO.SkyMonitor.CameraAgent.Common/DependencyInjection/CameraAgentServiceCollectionExtensions.cs)
3. Gracefully stop during active NMEA/PPS, then repeat with a quiet tty
   or missing device during the retry delay. Record stop completion and
   descriptor release within the deployment's configured graceful-stop
   window. For a still connected node, verify the original termios after
   the worker exits, then restart and verify a fresh evidence session.
   Use descriptor metadata while the worker is active and inspect termios
   with the worker stopped. Record `gracefulShutdown`. The physical
   worker uses nonblocking native reads: `EAGAIN` and `EINTR` mean no
   bytes, while native EOF or other errors terminate the session.
   [LinuxGpsSerialDevice.Read and Dispose](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/LinuxGpsSerialDevice.cs)

Hardware-free coverage of the separate stream API is documented in
[Cancellation and software validation](gps-preparation.md#cancellation-and-software-validation) ·
[GpsTimeReaderTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/TimeSync/GpsTimeReaderTests.cs)

## Abort, rollback and evidence decision

Abort on an electrical or device identity mismatch, a shared tty,
unexpected access to an unrelated device, lost authorization, loss of
reference integrity, or an unintended impact on another system. Record
when the run stopped, its last reliable observation and the reason.
Record mismatched functional behavior as a failure and keep missing or
inadequately bounded measurements inconclusive. Restore the baseline
after each run, including a failed or aborted run.

1. Disable the test receiver or gracefully stop the bench instance and
   verify that its descriptor is released. Restore the saved CameraAgent
   settings, receiver output and bench wiring, and undo temporary device
   mappings, permission changes, and network isolation.
2. Restore the authorized host time service and verify its state against
   the independent reference. Check the tty attributes where reachable
   and recheck the agent's baseline clock view and operation. Preserve
   the reason and recovery evidence if restoration is incomplete.
   Record `rollback`.

Use one manifest per architecture and tested physical chain. A completed
pass requires every listed case to pass, both measured PPS profiles
within the physical and application bounds, all offline comparisons with
their expected verdicts and supporting measurements, and verified rollback.
Retain separate physical manifests for Linux x64 and ARM64 for #1710.
Any failed, aborted or incomplete required case leaves qualification open.

| Original requirement | Evidence in this protocol | Existing software evidence |
| --- | --- | --- |
| #1710 AC1: bounded configured-device reader and optional PPS | Bench, Phases 1–2, and Phase 4 descriptor and shutdown checks | [GpsReceiverMonitorTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/TimeSync/GpsReceiverMonitorTests.cs) · [ArchitectureBoundaryTests](../../tests/HVO.SkyMonitor.Architecture.Tests/ArchitectureBoundaryTests.cs) |
| #1710 AC2: registered Time panel, diagnostics and device loss | Phases 1 and 4 show status, GGA metadata, receipt, offset, and separation from clock verdict | [TimeSyncPanelTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/TimeSyncPanelTests.cs) · [GpsTimeUiTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/TimeSync/GpsTimeUiTests.cs) |
| #1710 AC3: offline verification and host-owned clock | Phases 2–3 pair evidence and check online, offline, tolerance and kernel interactions | [ClockAssessmentTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/TimeSync/ClockAssessmentTests.cs) · [GpsReceiverMonitorTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/TimeSync/GpsReceiverMonitorTests.cs) |
| #1710 AC4 and GPS preparation: real receiver evidence | Bench hardware and permissions, Phases 1–4, and the two architecture manifests | [Simulated serial and Linux pseudo-terminal tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/TimeSync/GpsReceiverMonitorTests.cs) |
| #1710 AC5: settings validation and persistence | Phase 1 read/write and override checks, Phase 4 reopen and restore | [TimeSyncSettingsTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/TimeSync/TimeSyncSettingsTests.cs) · [CameraAgentTimeSyncUiServiceTests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Services/CameraAgentTimeSyncUiServiceTests.cs) |

## Evidence manifest

Use the [manifest schema](physical-gps-pps-evidence-manifest.schema.json)
and [example template](physical-gps-pps-evidence-manifest.example.json).
The checked-in template has `evidenceStatus=example-template` and a null
`run`. After a real attempt, fill `run` with actual observations and use
`executed-pass`, `executed-fail`, `executed-aborted` or
`executed-incomplete`. Record the reason for stopping in `summary` for
an aborted run, which must have at least one case that did not pass.
Record each case with observed outcomes and artifact references. A measured
case can pass only with its corresponding qualified timing profile or clock
comparison, regardless of the overall run status. Use null for a timing
profile or comparison that could not be measured and explain the gap.
Use `not-run` for a case that did not start and `inconclusive` for a case
that started and lacked sufficient evidence. A correctly observed clock
fallback can pass the
`ppsInconclusive` case. Use the independent recorder's UTC for the run
window and the comparison timestamps. For an authorized site replay, record
the separate authorization reference and the hash of the corresponding
passing bench manifest. Keep deliberate fault and clock-state injection on
the isolated bench. A site replay provides site-readiness evidence and
cannot be `executed-pass`.

Retain a dated trace, sanitized Time/Health captures, a scoped settings
diff or values, device and kernel observations, and the reference
calibration and readings. Include the tested rates, pulse widths,
worst-case timing bounds, probe overhead, before/after state and
recovery timings in the case artifacts. Export only timing and decoded
status facts from NMEA capture. Keep raw receiver payloads, internal
network identifiers, absolute machine paths and secrets out of the
shared packet. List each retained artifact by basename and SHA-256 of
the final sanitized bytes. Record external operator authorization by an
opaque reference. Store the executed manifest, supporting artifacts
and checksum of the manifest together for the #1710 evidence review.

Install `jsonschema` and `rfc3339-validator` in the Python validation
environment. Run the Draft 2020-12 reference command from the repository
root, using the executed manifest path in place of the example when ready.

```bash
python3 - docs/time-sync/physical-gps-pps-evidence-manifest.example.json <<'PY'
import json
import sys
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker

schema_path = Path("docs/time-sync/physical-gps-pps-evidence-manifest.schema.json")
schema = json.loads(schema_path.read_text(encoding="utf-8"))
manifest = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
Draft202012Validator.check_schema(schema)
checker = FormatChecker(formats=["date-time"])
Draft202012Validator(schema, format_checker=checker).validate(manifest)
PY
```

Verify each referenced artifact hash from the retained files and review
the trace against the phase criteria. Confirm start/end order, correct
hardware and build identity, matching native tty paths, coherent timing
extrema, time alignment, offset agreement and tolerance calculations.
A schema pass confirms structure and its encoded bounds. The qualification
verdict requires the actual artifacts and their contents.
