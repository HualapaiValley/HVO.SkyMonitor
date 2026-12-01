# CameraAgent custom-script service qualification on Linux ARM64 and x64

This protocol covers fresh-install provisioning, sandbox service-manager acceptance, and
installed wizard verification for #1767 and its parent #1137. Run it once per proposed
hardware, OS, kernel, and deployment profile on **physical Linux ARM64 and x64**. Use
the approved release topology and CameraAgent's real non-root execution identity. An
ARM64 profile could use a Raspberry Pi 5 with 64-bit Debian Bookworm or later, subject
to the same prerequisite checks as x64. Use a dedicated qualification instance with
empty state, one capture owner, and an approved maintenance window for the fault and
restart cases. Record one evidence manifest per host profile and exact release.
[Remaining scope #1767](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1767) ·
[Parent acceptance #1137](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1137)

## Completed baseline and remaining acceptance

The source reference for the values below is `development/v1` at
`d3b50bacf0f06f890b4454466cc2a85bf34a9d05`. Bind subsequent evidence to the commit
and verified release actually installed.

- **Linux x64.** #1738 delivered non-root execution of digest-pinned POSIX registrations
  under `hvo-custom-script-linux-x64-v4`, with bounded execution and durable controls.
  The protected `main` run on 2026-11-18 at
  `da4d1bb703695ae4945ea3b1c839dc697708a08b` successfully provisioned runner prerequisites.
  Its receipt records 33 `CustomScriptSandboxIntegrationTests` cases and one
  `CustomScriptMissedOccurrencesIntegrationTests` case passed with zero skips.
  [Adapter PR #1738](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1738) ·
  [Protected Integration job](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/44393493376/job/135117298366) ·
  [TRX receipt on #1767](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1767#issuecomment-7320555626)
- **Linux ARM64.** Merged Slice 2 introduced `hvo-custom-script-linux-arm64-v1` with
  88 unconditional Linux UAPI syscall entries, plus the argument-filtered `clone`,
  `mmap` and `mprotect` rules. Native ARM64 Docker verification recorded 87 script
  Unit cases and 37 Integration cases passed with zero failures or skips. This
  exercised the real kernel, non-root interpreter, and delegated scopes in the
  container. The installed service phases below supply the hardware and release
  acceptance evidence. [ARM64 PR #2263](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2263)
- **Wizard.** #1133 has landed. Merged Slice 1 reconciled the custom step with the
  completed wizard and supplied harness evidence for #1137 AC5. Phase E rechecks that
  behavior on the qualification release.
  [Wizard #1133](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1133) ·
  [Reconciliation PR #2257](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2257)

| Remaining deliverable | Required evidence |
| --- | --- |
| New-release installer/runtime provisioning (AC2–3) | Phase A starts after explicit approval for sandbox provisioning changes on the #2176 lifecycle baseline. The approved release path must provision Bubblewrap, static architecture-matched BusyBox, `prlimit`, and the non-root, delegated cgroup v2 service context with immutable script budgets. The installer contract establishes `0.10.0-beta.1` / `cameraagent-silo-state-v1` and fresh state under #1964. Obsolete installations are replaced by a clean install. |
| Native ARM64 and x64 qualification (AC1–3, AC6) | Separate Phase A–D records under the installed service's identity with an architecture-matched process, interpreter, policy digest and scope. |
| Production lifecycle, isolation and resource budgets (AC2–4, AC6) | Phases B–D show launch, isolation, bounded resource faults, exact-run stop, restart and crash recovery, missed-run handling, and capacity alongside active capture. |
| Post-#1133 compatibility and closure (AC5–6) | Phase E shows installed wizard and authorization behavior, followed by independent review and the merge-queue closure gate. |

Production deployment topology is an open owner prerequisite. #1137 requires the
sandbox execution boundary to be designed before any process or container topology
is selected. Phase A stays blocked until Roy approves the production topology and
its delegated sandbox execution boundary under #1137 and #1767. The current Silo
cutover contract specifies one CameraAgent container and one stock Silo container
on the same Linux host and Docker daemon. The installer contract uses retained
Compose and image identities for upgrade and rollback.
[Parent scope #1137](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1137) ·
[Silo cutover topology](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/docs/planning/cameraagent-silo-cutover.md#L61-L67) ·
[Install lifecycle contract](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/docs/hvo-install-contract.md#L345-L347)

Use `targetHost.deploymentProfile` to record `native-systemd` when the approved
release uses a CameraAgent system unit, or `approved-container-topology` when it
uses the cutover-contract containers with the approved delegated sandbox boundary.
Record Roy's approval as `targetHost.topologyApprovalRef` using an owner decision,
issue comment, or PR reference that identifies the approved topology and boundary.
Record the exact new-release installation and verification commands. A hardware
pass requires `targetHost.adHocDevContainerOnly: false`. Ad hoc development and
CI-only Docker runs leave both issues open. CI's `scripts/ci:script-sandbox --provision`
provisions disposable CI runners.
[Clean-install epic #1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) ·
[Lifecycle reset #2176](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2176)

The #1738 Low disclosures outside this acceptance gate cover host-wide `/proc`
information and host argv visibility, the fixed five-second result-save grace period,
cancellation versus natural-exit classification at the race boundary, and stop
attribution. Capture actual terminal results and run identities. A stop audit records
the request and its actor independently of which event won the race. Keep credentials
out of script content and arguments, including on hosts that journal crash command
lines. [Adapter runbook](../runbooks/cameraagent-custom-scripts.md#execution-boundary) ·
[Low follow-ups #1768](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1768)

## Pre-flight and evidence capture

Use `QUAL_UNIT` for the installed CameraAgent systemd unit when the profile has one,
`QUAL_SCOPE` for the exact transient script scope, `QUAL_URL` for the instance's
authenticated operator origin, and `QUAL_FROM_UTC` / `QUAL_TO_UTC` for capture
boundaries. Set `QUAL_RESULTS` to the absolute test results directory outside the
installed durable state. Record command, execution identity, UTC time, output,
and exit status. Save raw logs in a restricted evidence directory and prepare the
redacted copies described below.

1. Record the physical hardware model, architecture, OS release, kernel, page size,
   systemd version, release asset SHA-256, signature/checksum verification, and fresh
   state-contract verification. Require `uname -s` = `Linux`, an architecture from
   the table below, a matching native CameraAgent build, a 4,096, 16,384 or
   65,536-byte page size, and physical host provenance. Run `systemd-detect-virt` on
   the Linux host running CameraAgent or its Docker daemon and save the output in
   `targetHost.virtualization`. Bare metal reports `none` with a nonzero exit
   status. Capture `stat -fc %T /sys/fs/cgroup` (`cgroup2fs`) and the cgroup2 mount's
   `nsdelegate` option. Verify `nsdelegate` in the actual launcher's mount view.
2. For `native-systemd`, record `targetHost.systemdUnit` and inspect the unit and
   approved drop-ins privately with `systemctl cat "$QUAL_UNIT"`. For
   `approved-container-topology`, record the Compose project and service, image
   identities, and effective launcher configuration from the approved deployment.
   When no CameraAgent systemd unit exists, omit `systemdUnit` or set it to `null`.
   In both profiles, capture effective settings, shutdown and restart behavior,
   and verified file ownership/modes. Require an explicit non-root service user
   with matching nonzero real and effective UIDs in `/proc/<MainPID>/status`.
   Verify that the service user cannot modify effective deployment files or their
   enclosing directories.

   From the service user's actual execution context, verify a working user bus
   with `XDG_RUNTIME_DIR=/run/user/<UID>` and
   `systemctl --user show-environment >/dev/null`. The adapter's
   `systemd-run --user --scope` creates the transient scope under the service
   account's `user@<UID>.service`. Record the CameraAgent and user-manager cgroup
   paths and the user manager's effective delegation and shutdown settings.
   Verify scope membership and delegation of `cpu`, `memory` and `pids` along the
   scope's actual ancestry. Use this evidence for `targetHost.userManagerDelegated`
   and `targetHost.delegatedCgroupPath`. `CheckPrerequisites` checks the mount in
   the running process, and `HasVerifiedBudget` checks the scope's actual
   membership and kernel budgets.
   [Launcher and budget verification](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/LinuxCustomScriptSandbox.cs)
3. Capture versions, trusted package or signed-release provenance, ownership and
   SHA-256 for the four fixed executable paths in the command block. Verify
   `bwrap --help` lists `--disable-userns` and `--assert-userns-disabled`. Require
   BusyBox ELF64, little-endian, the matching machine, and a file-backed executable
   `LOAD` segment containing its entry point. `readelf -h -lW` must show no
   `INTERP` or `DYNAMIC` segment. On a known-provenance package, retain the
   `LC_ALL=C ldd /usr/bin/busybox` diagnostic `not a dynamic executable` or
   `statically linked` and its exit status. Use `readelf` for the negative ELF
   specimens. The Integration fixtures need `/usr/bin/gcc`, which the preflight
   helper also checks on PATH. The adapter's runtime executable prerequisites are
   the four paths below.
4. Collect CameraAgent readiness from the operator origin using
   `curl -fsS "${QUAL_URL%/}/health"`. For **sandbox** readiness also use
   the authenticated `GET /api/v1/operations/automations`. Inspect
   `registry` for the `CustomScript` descriptor, `available=true`, and a matching
   `scriptInvocations` target. Alternatively, select the registration on
   `/operations/automations` and record its **Version identity**. Both reflect
   `CustomScriptTaskAdapter.Describe`, which publishes targets only after the
   three-second startup launch probe succeeds. On a negative test, collect the
   descriptor's `unavailableReason` and matching `ScriptUnavailable` event 7430.
   [Health registration](../../src/HVO.SkyMonitor.CameraAgent/Program.cs) ·
   [Automation API](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentAutomationOperationsEndpoints.cs) ·
   [Probe and launch](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/LinuxCustomScriptSandbox.cs) ·
   [Adapter](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/CustomScriptTaskAdapter.cs)

Run the host inventory on the physical Linux host.

```bash
uname -srm
cat /etc/os-release
getconf PAGESIZE
systemd --version
systemd-detect-virt
stat -fc %T /sys/fs/cgroup
findmnt -n -t cgroup2 -o TARGET,FS-OPTIONS --target /sys/fs/cgroup
cat /sys/fs/cgroup/cgroup.controllers
```

For `native-systemd`, capture the CameraAgent unit and obtain its main PID.
Use the approved lifecycle to identify the CameraAgent main PID for
`approved-container-topology`.

```bash
systemctl show "$QUAL_UNIT" -p User -p MainPID -p ControlGroup \
  -p KillMode -p KillSignal -p Restart -p TimeoutStopUSec -p NRestarts \
  -p ActiveState -p SubState -p FragmentPath -p DropInPaths
qual_pid=$(systemctl show "$QUAL_UNIT" -p MainPID --value)
```

Inspect that process from the corresponding PID namespace. Capture the
`user@<UID>.service` properties on the systemd manager that owns it.

```bash
awk '/^Uid:/' "/proc/$qual_pid/status"
awk '$5 == "/sys/fs/cgroup"' "/proc/$qual_pid/mountinfo"
cat "/proc/$qual_pid/cgroup"
qual_uid=$(awk '/^Uid:/ { print $2 }' "/proc/$qual_pid/status")
systemctl show "user@$qual_uid.service" -p ControlGroup -p Delegate \
  -p KillMode -p KillSignal -p TimeoutStopUSec
```

Run the executable checks in the launcher's execution environment.

```bash
sha256sum /usr/bin/bwrap /usr/bin/busybox /usr/bin/prlimit /usr/bin/systemd-run
readelf -h -lW /usr/bin/busybox
```

Use the qualifying release's protected startup configuration for the positive
readiness fixture. Set `CameraAgent:CustomScripts:Enabled` and `OwnerAuthorized` to
`true`. Both default to false. Use the following entry in `Scripts`. The target hash
is the uppercase SHA-256 of ordinally sorted, compact UTF-8 JSON with camel-case
keys and named enums. Its inputs are `id`, `interpreter`, `content`, `arguments`,
`timeoutSeconds`, `scratchBytes`, `outputBytes` and `policy`, where `policy` is
the native policy ID. Compare the full reported target against the table.
[Registration validation and identity](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/CustomScriptOptions.cs) ·
[Canonical hash writer](../../src/HVO.SkyMonitor.AgentCore/CaptureContractJson.cs) ·
[Syscall policies](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/CustomScriptSyscallPolicy.cs)

```json
{
  "Id": "qual-readiness",
  "Interpreter": "PosixShell",
  "Content": "printf ok",
  "Arguments": [],
  "TimeoutSeconds": 30,
  "ScratchBytes": 1048576,
  "OutputBytes": 65536
}
```

| Kernel machine | ELF machine | Policy ID | Expected target for the fixture |
| --- | --- | --- | --- |
| `aarch64` | `EM_AARCH64` (183) | `hvo-custom-script-linux-arm64-v1` | `qual-readiness.EE9DAB526FECB68C51B895F31786135D4CA69E37E1F1ABC3A20B3B3C69E6FB8D` |
| `x86_64` | `EM_X86_64` (62) | `hvo-custom-script-linux-x64-v4` | `qual-readiness.2354104F5E1BB3407A9A4B8F56E5FC94539388DE1057AC3960EE4FC7C5290A0D` |

Before administering fault cases, run the focused regressions on each physical
host as the service UID using a separate test checkout/results directory and a
Release build from the exact source SHA. Use the SDK pinned by that source
(`10.0.402` at the reference above). Capture the prerequisite output, test command,
TRX and log. Match expected test identities to that source with zero skips or
failures. Keep the isolated test store apart from the installed durable state.

```bash
./scripts/ci:script-sandbox --verify
dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
  --no-build --configuration Release \
  --filter 'TestCategory=Integration&(FullyQualifiedName~CustomScriptSandboxIntegrationTests|FullyQualifiedName~CustomScriptMissedOccurrencesIntegrationTests)' \
  --results-directory "$QUAL_RESULTS" --logger 'trx;LogFileName=script-sandbox.trx'
```

## Qualification matrix

Start with the approved deployment and release binaries. Run the marked fault
variants on the dedicated instance with reversible, approved fixtures. Restore
and reverify the clean release settings before the next phase. Use registered
content with inert markers, typed arguments and explicit time/byte limits. The
adapter accepts up to 16 registrations per startup, each with a 48-character ID
limit, up to 64 KiB of UTF-8 content and up to 16 arguments of 256 characters
each. Stage fixtures as needed and keep registrations frozen across each
lifecycle case. The supported argument kinds are `Text`, canonical Int64
`WholeNumber` and lowercase `Boolean`. Keep fixture definitions and hashes with
the release evidence. For installed tests,
correlate authenticated operator requests to durable run records and the exact
transient scope. Keep the supplemental test results alongside the installed
observations.

### Phase A — Provisioning and prerequisite probe

| Manifest case | Procedure and required result |
| --- | --- |
| `freshInstall` | Run the approved installer from verified new-release assets onto empty state. Retain the installer verification output, state contract, package/binary identities, protected deployment-file permissions and non-root delegated-context snapshots. Record the approved service identity and the sandbox scope's user manager. |
| `missingPrerequisite` | Start an otherwise equivalent controlled install with `/usr/bin/bwrap` absent. Use an isolated fixture variant so the signed normal installation remains intact. Require `script.sandbox-tools-required`, no selectable invocation, and no payload launch or unbudgeted fallback. Saving a periodic script definition must return `automation.unregisteredCombination` while the descriptor is unavailable. Verify normal availability after restoring the valid variant. |
| `foreignElfRefusal` | In a separate fault variant at the BusyBox path use a known static ELF specimen of the other machine. Capture its header and digest. Require `script.sandbox-static-shell-required` before launch, with no selectable script or scope. |
| `dynamicElfRefusal` | Repeat with a known same-architecture dynamic executable. Record its `INTERP` or `DYNAMIC` segment. Require the same fixed refusal before launch. |
| `nativeReadiness` | With release artifacts restored, match the probe's published target to the native row above. Submit the other row's opaque target in an otherwise valid periodic definition. Require `automation.unregisteredTarget` from the save boundary, no saved revision and no execution. A retained foreign target must remain unavailable until repaired. Run the native fixture and require `Succeeded`, `script.completed`, exit 0, stdout count 2 and stderr count 0. |

The two ELF refusals follow `LinuxCustomScriptSandbox.IsStaticElf` and
`CustomScriptInterpreterTests.OnlyTheMatchingNativeStaticExecutableIsAccepted`.
The target check follows
`CustomScriptSandboxIntegrationTests.ForeignRegistrationAndSyscallAbiCannotRunTheSameScript`.
The registry checks published targets before invoking `CustomScriptTaskAdapter.Validate`.
If the service launch prerequisites fail, retain the actual reason. A missing
`nsdelegate` flag produces `script.sandbox-nsdelegate-required`. A valid
prerequisite set with a failed end-to-end probe produces `script.sandbox-probe-failed`.
[Interpreter regression](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptInterpreterTests.cs) ·
[Boundary regressions](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptSandboxIntegrationTests.Boundary.cs) ·
[Registry validation](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/LocalAutomationWindowTaskRegistry.cs)

### Phase B — Namespace, filesystem and seccomp isolation

| Manifest case | Procedure and required result |
| --- | --- |
| `privateNamespaces` | Run a time-bounded script with a child waiting in its exact scope. Compare `readlink /proc/<pid>/ns/<kind>` for the host service and sandbox shell. Require distinct user, mount, PID, IPC, network, UTS and cgroup namespace IDs. Verify the namespace has no host interfaces or sockets available to the script. Retain selected namespace observations and the service run identity. |
| `clearedEnvironment` | Supply a nonsecret environment marker to the test service and verify its presence there. Within the script require its absence and the absence of `XDG_RUNTIME_DIR`. Verify the launcher-provided values `PATH=/bin`, `HOME=/work`, `TMPDIR=/work` and `LC_ALL=C`, and stdin at `/dev/null`. The shell can create its own variables. |
| `closedDescriptors` | Use a qualification-only startup wrapper for the same service executable and UID to open harmless file and directory descriptors above 64 before `exec` (for example Bash redirections `80<"$QUAL_SENTINEL_FILE"` and `81<"$QUAL_SENTINEL_DIR"`). First prove both descriptors are present and non-CLOEXEC in the service's `fd` / `fdinfo`. Use the descriptor regression's assertions in a registered script to verify both are closed and unusable. Verify fixture file hashes and the parent's descriptors stay intact. Restore the normal service configuration afterwards. |
| `readOnlyFilesystem` | Inspect the shell's mount view. Require read-only root, private read-only proc, read-only BusyBox binds at `/bin/sh` and `/bin/sleep`, and writable `/work` with `/tmp` pointing to it. Make an inert test write in `/work` and check that an attempted new file on the root is refused. The registered script body is a literal shell argument. Verify host state, device/SDK and secret paths are absent. |
| `nativeSeccomp` | In a registered invocation use the bounded native denial fixture from `NativePayloadCannotBypassResourceOrNamespacePolicies` on the shipped policy. Require `EPERM` for the tested native denials and a successful control marker. Verify `Seccomp: 2` while the shell is active. The filter returns `ENOSYS` for `clone3` to allow fallback to filtered `clone`. |
| `foreignAbiSigsys` | On the same physical host and service UID, retain the deliberately wrong-filter control from `ForeignRegistrationAndSyscallAbiCannotRunTheSameScript`. This separate fixture feeds the other architecture's filter to Bubblewrap with a valid native shell. Require exit `159` (128 + SIGSYS 31) and zero stdout before any shell marker. Normal CameraAgent launches use the native audit-architecture filter. |

Use the literals and assertions in `NativeShellHasPrivateNamespacesAndTheRegisteredHardLimits`,
`InheritedHostFileAndDirectoryDescriptorsCannotCrossTheLaunchBoundary` and
`HostEnvironmentFilesystemDevicesAndNetworkAreAbsent` for the installed cases.
For the native denial control, build the checked-in C fixture with `CompileAsync(false)`'s
flags and use `WritePayload`'s bounded encoding for the registration. Keep any
temporary descriptor/environment setup scoped to the fixture instance.
[Boundary regressions](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptSandboxIntegrationTests.Boundary.cs) ·
[Sandbox regressions](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptSandboxIntegrationTests.cs) ·
[Native fixture builder](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptNativeFixture.cs)

### Phase C — Resource budgets in the real delegated scope

Observe the active scope before, during, and after each case. From the service
UID with its user bus, use `systemctl --user list-units --type=scope --all
'hvo-custom-script-*.scope'` to identify the run's scope. Correlate its creation
with the run key, launcher PID and UTC window. The scope has the fixed
description `HVO bounded custom script`. Use the exact
`ControlGroup` from that scope for cgroup v2 reads. Match `/proc/<pid>/cgroup`
line `0::` to the scope, and capture `cgroup.controllers` and
`cgroup.subtree_control` along its ancestry. Track observed descendant PIDs with
their process start times. At settlement require the scope to be empty/collected
and every tracked descendant gone, including any that moved to a nested cgroup.

```bash
systemctl --user show "$QUAL_SCOPE" -p Id -p Description -p ActiveState \
  -p ControlGroup -p MemoryMax -p MemorySwapMax -p TasksMax \
  -p CPUQuotaPerSecUSec -p CPUQuotaPeriodUSec -p RuntimeMaxUSec -p KillSignal
qual_group=$(systemctl --user show "$QUAL_SCOPE" -p ControlGroup --value)
if [[ "$qual_group" == /*/"$QUAL_SCOPE" ]]; then
  for key in memory.max memory.swap.max memory.events pids.max pids.current \
    pids.events cpu.max cpu.stat cgroup.procs cgroup.events; do
    printf '%s\n' "$key"
    cat "/sys/fs/cgroup$qual_group/$key"
  done
fi
```

`BuildStartInfo` configures a transient scope with `MemoryMax=67108864` bytes,
`MemorySwapMax=0`, `TasksMax=16` processes/threads, `CPUQuota=50%` of one
CPU, `KillSignal=SIGKILL`, and `RuntimeMaxSec=TimeoutSeconds+10`.
`HasVerifiedBudget` checks membership and the first three kernel limits exactly.
It accepts a numeric `cpu.max` quota greater than zero and at most half its
positive period. The filter is sent only after the per-launch budget check.
Verify the script cannot change the budgets from its private cgroup namespace.
`prlimit` sets core bytes 0, address space 33,554,432 bytes per process, 64
descriptors, file size `ScratchBytes`, and CPU seconds `TimeoutSeconds`.
[Launch arguments and kernel budget gate](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/LinuxCustomScriptSandbox.cs)

| Manifest case | Procedure and required result |
| --- | --- |
| `memoryContainment` | First replay the bounded memory-pressure control and the next successful run from `MemoryPressureIsTerminatedWithinTheSandboxBudget`. For aggregate OOM, use a fixed-size fixture with up to four workers committing up to 20 MiB each, under the 32 MiB per-process address-space limit. Touch pages and hold allocations briefly within the registered wall timeout. Require an increase in the scope's `memory.events` `oom_kill` counter, zero swap allowance, no CameraAgent OOM or restart, and a subsequent success. Record the counter while the scope exists or retain a kernel OOM event tied to that exact cgroup. A per-process allocation refusal alone leaves the aggregate case incomplete. |
| `pidContainment` | Use bounded process fanout as in `ProcessFanoutFailsInsideItsOwnBudgetAndTheNextTaskSucceeds`. Require `pids.max=16`, `pids.events` `max` increase, refused additional children, and cleanup before the next successful run. Use finite fanout and child lifetimes. |
| `cpuThrottling` | Run a finite CPU-bound loop inside the transient scope across several quota periods. Record `cpu.max` and before/after `cpu.stat` (`usage_usec`, `nr_throttled`, `throttled_usec`). Require the verified quota and a positive throttling delta with continued host and capture progress. |
| `timeoutTreeDrain` | Run a bounded fixture whose background child outlives its registered wall timeout, as in `TimeoutKillsAndAwaitsEvenBackgroundChildren`. Require `Failed` with `script.timeout`, real exit and byte counts, and zero remaining descendants before the next script can start. Record elapsed time through drain, the independent scope runtime ceiling and the kernel scope's final state. `script.kill-failed` fails this case. |
| `scratchLimit` | Choose `ScratchBytes=2*PAGESIZE+1` within the supported range. Use the two-page write and third-file refusal from `OddScratchLimitCannotAllocateAnExtraPageAndSubpageLimitCannotLaunch`. Require two full pages fit, the extra page is refused, and a fresh run sees no files. Check an otherwise valid registration below one host page is refused. Require zero products/artifacts published from scratch. |
| `outputLimit` | With `OutputBytes=256`, use finite stdout, stderr and combined bursts with each stream below 256 in the combined case and their sum above 256. Require `Failed` with `script.output-limit`, numeric counts, zero raw output retained, and a drained scope. Verify an under-threshold control succeeds. |

`TimeoutSeconds` is 1–300 (default 30). `ScratchBytes` is 4,096–8,388,608
(default 1,048,576) and at least one host page. Effective tmpfs size rounds down
to whole pages. `OutputBytes` is a combined termination threshold from 256 to
1,048,576 (default 65,536). Pipe drain continues after crossing it, so counts can
exceed the threshold. Two 4,096-byte drain buffers discard payload output. Record
the measured aggregate scratch capacity and the combined-case stream counts in
the manifest. Keep the detailed counter and timing series in the artifacts.
[Registration bounds](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/Scripts/CustomScriptOptions.cs) ·
[Resource regressions](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptSandboxIntegrationTests.cs)

### Phase D — Durable controls, restart and capture capacity

For each lifecycle test capture the authenticated request outcome, definition
revision and target digest, run key, occurrence identity, scheduled/start/end
times, outcome, and available exit/output counts before and after restart.
For orderly cancellation, require the drained result on writable storage. The
five-second cancellation-independent result save is a fixed cooperative grace
period after drain. It is distinct from the wall timeout and SQLite busy timeout.
For `approved-container-topology`, use the approved lifecycle operations for
orderly restart, abrupt termination of the exact CameraAgent main process, and
stop/start. Capture the effective operation and observations in each case.

| Manifest case | Procedure and required result |
| --- | --- |
| `durableRunNow` | Use an enabled periodic script. Confirm Run now in the wizard, or send the authenticated `script-run-now` command with `expectedVersion` and a fresh `Idempotency-Key`. Replay the same request with the same key and verify one attempt/receipt, one execution and an unchanged periodic schedule. While that run-now is pending, a fresh key must be refused with `automation.run-now-pending`. |
| `exactRunStop` | Start a separate long-lived run and observe its child and durable Running row. Use **Stop this run**, or post `runKey` and `expectedDefinitionVersion` to its `script-stop` command. Require the matching attempt to settle as `Interrupted` / `script.cancelled` once drained, with actual exit and counts. Repeating the old stop must leave a different attempt and the schedule intact. Retain the request audit and test a stale revision, which must leave the live attempt untouched. |
| `orderlyRestart` | During a confirmed active script with a child, use the approved restart operation with the existing operator authority for this qualification instance. For `native-systemd`, run `systemctl restart "$QUAL_UNIT"`. Record old and new main PIDs, elapsed time until readiness, and exact script tree drain. On writable storage the original run retains its drained `Interrupted` entry and actual exit/count/completion evidence. Recheck after the next poll for duplicate attempts or orphaned descendants. |
| `crashRecovery` | Start a new active run, capture its scope, then simulate abrupt main-process death on the same dedicated instance. For `native-systemd`, use `systemctl kill --signal=SIGKILL --kill-who=main "$QUAL_UNIT"` (`--kill-whom=main` on systems using that spelling). Let the approved restart policy recover it, or start the same service in the maintenance window if the policy requires operator start. Require zero surviving script descendants, a single reconciled `Interrupted` result for the claimed run, and no automatic replay. Record the reconciliation timestamp/detail and any unavailable exit metadata. |
| `missedRuns` | Stop this qualification service over five due boundaries of a 60 s periodic test definition and resume before the next boundary, allowing for the actual poll interval. Record the schedule cursor and clock observations. Require one newest due execution and one `Missed` row accounting for the four earlier occurrences, with zero catch-up executions after another restart. Use only scheduled triggers in this case. |
| `captureSoak` | Measure a baseline and then repeated script admissions/timeouts under the same active capture profile. Make at least two script definitions due together with an eligible reserved refresh. Require peak concurrent script executions of one, queued work waiting without an extra claim, and refresh and capture progress with no unbounded backlog or health regression. Record baseline and soak duration, camera workload, captures completed, missed/dropped frames, capture latency, queue depth, refresh completions, CPU and working set. Set duration, sampling and acceptable capture/queue envelopes before running, using the site workload and existing capture objectives. |

Scripts support only fixed-period triggers (60–86,400 seconds). The runner uses
one off-sweep reservation shared with other off-sweep tasks, keeps it through
journal settlement, and rotates admissions. `CameraAgent:Automation:Enabled`
defaults to true and `PollIntervalSeconds` defaults to 30 (range 5–3,600). The
abrupt-startup reconciliation marks the old claim `Interrupted` with the detail
`The CameraAgent stopped while this run was claimed.` and a new completion time.
An orderly completion already written keeps its original time. A scheduled
occurrence or explicit retry is a separate attempt. The tests use inert scripts
because no execution policy promises exactly-once external effects.
[Runner and result save](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/LocalAutomationRunnerService.cs) ·
[Runner options](../../src/HVO.SkyMonitor.CameraAgent.Common/Options/CameraAgentHostOptions.cs) ·
[Off-sweep worker](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/LocalAutomationOffSweepWorker.cs) ·
[Restart settlement](../../src/HVO.SkyMonitor.CameraAgent.Common/Automation/SqliteLocalAutomationStore.cs) ·
[Capacity evidence guidance](../planning/performance-validation.md#3-evidence-record)

The run-now and stop commands are
`POST /api/v1/operations/automations/definitions/{definitionId}/script-run-now`
and `POST /api/v1/operations/automations/definitions/{definitionId}/script-stop`.
Use the local authenticated operator projection and, when needed, a read-only
view of the dedicated qualification store to compare the exact retained rows.
[Automation command routes](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentAutomationOperationsEndpoints.cs)

Regression anchors are
`CustomScriptSandboxIntegrationTests.OwnerRunNowAndExactRunStopDrainTheRealSandboxAndPreserveTheResultAfterRestart`,
`OrderlyCancellationPersistsTerminalEvidenceBeforeDelayedRestart`,
`ContinuouslyDueTimeoutsCannotStarveAReservedRefreshTask` and
`CustomScriptMissedOccurrencesIntegrationTests.FiveElapsedScriptPeriodsProduceOneExecutionOneMissedRowAndNoReplayAfterRestart`.
[Sandbox lifecycle tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptSandboxIntegrationTests.cs) ·
[Missed-occurrence test](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Automation/CustomScriptMissedOccurrencesIntegrationTests.cs)

### Phase E — Installed wizard and closure sign-off

| Manifest case | Procedure and required result |
| --- | --- |
| `taskListAndSourcePeriods` | As the authenticated owner, open the wizard. Verify qualified scripts appear with safe registration metadata and unavailable scripts are excluded. Switch between script and predefined source-window tasks. Verify hourly/daily source-period choices remain with predefined tasks and scripts use only the periodic trigger. |
| `triggerAndNextRunPreview` | Preview a valid source-window task and a periodic script against the same installed clock. Check the exact next-run instants and task-specific selections. Reject unregistered targets, invalid script intervals, and script source-window inputs. |
| `saveAndRepair` | Save a script definition. Retire its test registration, reload, and explicitly repair with a current target. Check the new definition revision and the old pinned target in history. Verify unavailable/failure text excludes content, arguments and protected paths. |
| `durableRunNowAndStop` | Confirm Run now, observe its durable row, replay the action with the same key through the API, and use history to stop the exact attempt. Verify no extra execution, schedule movement or change to a different retained revision. |
| `antiforgery` | For session save, removal, backfill, retry, script run-now and script stop, send valid-shaped requests with missing and invalid tokens. Require HTTP 400 and `automation.antiforgery-invalid` before any durable transaction or worker cancellation. Use separate valid-session and owner ReadWrite API-key controls. Verify read-only or non-owner credentials cannot mutate. Retain sanitized response codes and before/after journal evidence. |

Use `AutomationsPageCustomScriptReconciliationTests`,
`CameraAgentCustomScriptWizardEndpointTests.ScriptSaveRequiresValidatedAntiforgeryBeforeWritingARevision`
and `CameraAgentAutomationAntiforgeryIntegrationTests.SessionTokensAreEnforcedBeforeQueueOrStop`
to cross-check the installed observations.
[Wizard tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/AutomationsPageCustomScriptReconciliationTests.cs) ·
[Save antiforgery](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Endpoints/CameraAgentCustomScriptWizardEndpointTests.cs) ·
[Real middleware tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Endpoints/CameraAgentAutomationAntiforgeryIntegrationTests.cs)

## Evidence bundle and disposition

Supply each case's outcome, expected versus observed result, and paths to its
redacted evidence in the manifest. A negative control passes when the expected
refusal occurs and the positive control still works. With missing prerequisites,
authority or evidence, record `blocked` or `not-run` at the case level. Record
`failed` for an observed violation. Preserve artifacts from failed attempts.

| Artifact role | Required content for a hardware pass |
| --- | --- |
| `install-verification` | Topology approval reference, approved installer invocation/result, signed release provenance, asset SHA-256, fresh state and state contract. |
| `host-preflight` | Hardware and OS inventory, architecture, kernel/cgroup and static ELF checks, executable versions/digests, sandbox readiness and native/foreign targets. |
| `systemd-snapshot` | Effective deployment settings and ownership/modes, service identity, the user manager's cgroup and delegation, exact active scope properties and before/after service states. |
| `journal-excerpt` | UTC slices for the exact service and script scopes around launch, refusal, resource faults, stop and restart. Use the approved deployment's service log source. For `native-systemd`, use `journalctl --utc --no-pager --since "$QUAL_FROM_UTC" --until "$QUAL_TO_UTC" -u "$QUAL_UNIT"`. Collect scope evidence with `journalctl --user --user-unit "$QUAL_SCOPE" --utc --no-pager --since "$QUAL_FROM_UTC" --until "$QUAL_TO_UTC"` in the service user's context. |
| `integration-trx`, `integration-log` | Focused native test inventory/identity, exit status, results by case and service-UID prerequisite log. |
| `kernel-observation` | Namespace and descriptor observations, scope membership/limits, resource event deltas and process-tree drain with timestamps. |
| `durable-run-history` | Sanitized definition, occurrence, run and stop evidence, including duplicate, restart and missed-run outcomes. |
| `capture-soak` | Time series for baseline and loaded capture/refresh with predeclared acceptance envelopes and measured peaks. |
| `wizard-evidence` | Redacted interaction and antiforgery evidence when Phase E passes. |

Keep the manifest and evidence under one bundle root, with bundle-relative
artifact paths. Redact hostnames, LAN addresses, operator account identities,
operator-local paths, credentials, tokens, request headers, script bodies and
argument values before calculating hashes or sharing the bundle. Preserve the
non-root UID, effective properties, reason codes, times, counts, and consistent
run/occurrence and cgroup identifiers. Hash the exact retained bytes with
`sha256sum`. Record each SHA-256 in `artifacts` and verify it against the
corresponding regular file. Produce a detached `SHA256SUMS` for the finalized
manifest and artifacts and verify it with `sha256sum -c SHA256SUMS` from the
bundle root. Keep raw evidence access-restricted.

Set `QUAL_SCHEMA` and `QUAL_MANIFEST` to the schema and manifest file paths. Run
the following with Python 3.9 or later and `jsonschema`. It validates the schema,
UTC timestamps, passed-phase targets and budgets, and artifact references.
File and digest checks apply to target-hardware evidence. The synthetic example
uses an illustrative artifact path.
[Draft 2020-12 schema](arm64-custom-script-service-qualification-evidence.schema.json) ·
[Synthetic example](examples/arm64-custom-script-service-qualification-evidence.example.json)

```bash
python3 - "$QUAL_SCHEMA" "$QUAL_MANIFEST" <<'PY'
from datetime import datetime
from hashlib import sha256
import json
from pathlib import Path
import sys

from jsonschema import Draft202012Validator, FormatChecker

def reject_constant(value):
    raise ValueError(f"Non-finite JSON constant: {value}")

def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key: {key!r}")
        result[key] = value
    return result

def read_json(path):
    return json.loads(
        path.read_text(encoding="utf-8"),
        parse_constant=reject_constant,
        object_pairs_hook=unique_object,
    )

def utc(value):
    seconds, _, fraction = value.removesuffix("Z").partition(".")
    # Parse whole seconds for Python 3.9 and keep all nine digits for ordering.
    return datetime.fromisoformat(seconds + "+00:00"), int(fraction.ljust(9, "0"))

schema_path, manifest_path = map(Path, sys.argv[1:])
schema = read_json(schema_path)
manifest = read_json(manifest_path)
formats = FormatChecker()

@formats.checks("date-time", raises=ValueError)
def valid_utc(value):
    if not isinstance(value, str) or not value.endswith("Z"):
        return False
    utc(value)
    return True

Draft202012Validator.check_schema(schema)
Draft202012Validator(schema, format_checker=formats).validate(manifest)
if utc(manifest["completedAtUtc"]) < utc(manifest["startedAtUtc"]):
    sys.exit("Completion precedes start.")

phase_c = manifest["phases"]["phaseC"]
if phase_c["status"] == "passed":
    limits = phase_c["measurements"]
    if 2 * limits["cpuQuotaMicros"] > limits["cpuPeriodMicros"]:
        sys.exit("CPU quota exceeds half the period.")
    if limits["runtimeMaxSeconds"] != limits["timeoutSeconds"] + 10:
        sys.exit("Scope runtime ceiling must equal the script timeout plus 10 seconds.")
    page_size = manifest["targetHost"]["pageSizeBytes"]
    configured_scratch = limits["scratchConfiguredBytes"]
    if limits["scratchEffectiveBytes"] != configured_scratch - configured_scratch % page_size:
        sys.exit("Effective scratch must equal the configured bytes rounded down to a host page.")
    threshold = limits["outputThresholdBytes"]
    stdout_bytes = limits["stdoutBytes"]
    stderr_bytes = limits["stderrBytes"]
    if max(stdout_bytes, stderr_bytes) >= threshold or stdout_bytes + stderr_bytes <= threshold:
        sys.exit("Combined output must exceed the threshold with each stream below it.")

listed_paths = set()
bundle = manifest_path.parent.resolve()
for artifact in manifest["artifacts"]:
    relative_path = artifact["path"]
    if relative_path in listed_paths:
        sys.exit(f"Duplicate artifact path: {relative_path}")
    listed_paths.add(relative_path)
    if manifest["executionMode"] == "target-hardware":
        path = bundle / relative_path
        if path.resolve() != path or not path.is_file():
            sys.exit(f"Artifact must be a regular file beneath the bundle: {relative_path}")
        with path.open("rb") as stream:
            digest = sha256()
            for chunk in iter(lambda: stream.read(65536), b""):
                digest.update(chunk)
        if digest.hexdigest() != artifact["sha256"]:
            sys.exit(f"Digest mismatch: {relative_path}")
for phase in manifest["phases"].values():
    for case in phase["cases"].values():
        if set(case["artifactPaths"]) - listed_paths:
            sys.exit("A case references an unlisted artifact.")
print("Evidence manifest validation passed.")
PY
```

Verify that `topologyApprovalRef` identifies Roy's approval for the recorded
topology and execution boundary. Compare service identity and release provenance
to the original install record. Verify the readiness targets and resource
measurements against the captured artifacts.

Use `verdict: "pass"` for one approved target-hardware profile with
`virtualization: "none"` after every Phase A–D case passes with complete evidence
and Phase E is recorded as `passed` or `pending-1133`. The latter status applies
when the installed candidate awaits the completed wizard changes. Phase E
`passed` records installed AC5 evidence.
Closure requires both physical architectures, approved provisioning on the
new-release lifecycle, Phase E passed on each qualifying release profile, and
the protected x64 Integration receipt plus any selected candidate qualification.
Missing evidence, an ad hoc or CI-only Docker result, a skipped required test, or
`pending-1133` leaves #1767 and #1137 **OPEN**.

For eventual closure, give Kepler the mapping from every #1137 acceptance
criterion to exact-candidate evidence. After draft checks pass, require independent Sol and Opus
`CLEAN` results with complete scope on the same candidate. On the ready head,
require `Development v1 / Preflight` and `Development v1 / Build and Unit` and
resolved conversations. Kepler verifies the current head, publishes
`hvo/reviewed-head`, and submits it to the development/v1 merge queue.
Require successful queue integration and merge before recording issue closure.
There is no waiver for incomplete hardware, provisioning or installed wizard
acceptance. [Development v1 checks](../development-v1.md) ·
[Review and queue policy](../development/policy/skymonitor.md#ci-and-merge-route)
