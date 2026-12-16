# Registered scripts on a new Silo installation

This optional beta.5 path is for isolated qualification under #1767. Installed
service qualification and production approval are outstanding. A standard
installation omits `scriptCompanionSha256`, adds no mounts or service, and
leaves scripts disabled. It needs none of the following host preparation.

## Trust boundary

CameraAgent retains the [custom-script contract](cameraagent-custom-scripts.md),
including operator authorization, antiforgery, scheduling, consent, revisions,
one off-sweep slot, exact-attempt Stop, SQLite claims, history and restart
reconciliation. The companion runs the existing sandbox under its own non-login
Linux identity. It has no Docker, camera, Silo, operator, web or database role.
Neither CameraAgent nor scripts receive a manager socket, host runtime directory,
cgroup mount or additional capability. No privileged container is involved.

The release installer has two fixed modes for this feature. An administrator
prepares one instance offline. The installed copy starts only in execution mode
as the dedicated user. No mode creates accounts, enables lingering, contacts a
service manager on behalf of the installer, installs system packages, changes a
kernel setting or adjusts trust policy. A qualified host and an authorized
administrator are prerequisites. Never run a CI provisioning script on a host
to enable this extension.

## Admission

Use a disposable native Debian 13 system with a private systemd user manager
and a local Docker daemon with direct UID/GID mapping. The two native profiles
are linux/amd64 and linux/arm64. Require the platform manifest digest from the
verified release archive metadata even when selecting registry delivery.
Verify the installer provenance, release image and revision independently of
the staging directory. Verify Debian archive signatures, package checksums,
loader and distribution dependencies against the trusted host image. Keep
the required libraries current within the approved OS profile, including
libsystemd-shared-257, libsmartcols, libselinux, libcap and glibc. Record the
exact installed versions in the qualification receipt.

| Private file | Debian package for the native architecture |
| --- | --- |
| `bwrap` | `bubblewrap 0.12.0-1~deb13u1` |
| `busybox` | `busybox-static 1.37.0-6+b9` |
| `prlimit` | `util-linux 2.41.5-0+deb13u1` |
| `systemd-run` | `systemd 257.13-1~deb13u1` |

Only the four file payloads enter the package. Their native SHA-256 values are
pinned in `ScriptPackage.Tools`. The installer also checks the interpreter's ELF
machine and static layout. No package scripts, sysctls, Dockerfile changes or
replacements under `/usr/bin` are needed. A different binary requires a reviewed
package update and requalification. Do not bypass a namespace or LSM refusal.

Use a fresh nonempty instance GUID. Below, `ID` is its 32 lowercase hex digits.
Create a fresh, locked **system account** named `hvo-sc-` followed by the first
24 digits of `ID`. On Debian use `useradd --system` with `--user-group` and
`--no-create-home`. Let the distribution allocate the system UID and GID.
Set the account's home field to `/var/lib/hvo-script/ID/home` and its shell to
`/usr/sbin/nologin`. Permit no interactive login or login keys. Staging creates
`/var/lib/hvo-script/ID` and the home. Do not create either directory in
advance. Keep the account and its dedicated user manager offline during staging.

The client and service need distinct nonzero UIDs and distinct nonzero primary
GIDs. Give each account a private primary group of the same name. No other
account may belong to it or use its GID as primary. Give the service no
supplementary groups, device ACLs, delegation over other users or write access
to application material.

Require rootless namespaces, cgroup v2 with nsdelegate,
and effective cpu, memory and pids delegation through the dedicated manager's
app.slice. The service verifies the effective 192 MiB memory limit, zero swap,
64 tasks and at most half a CPU in its own unit. Each script still has a separate
scope with 64 MiB, zero swap, 16 tasks, half a CPU and its time limit plus the
10-second watchdog. Include both budgets when measuring capacity.

The administrator supplies the following protected layout, with no links, ACLs,
file capabilities or writable ancestors. All inputs are root-owned, group root.
The parent `/var/lib/hvo-script` must allow traversal. Keep `admission` and
`admission/ID` at mode 0700. Under `admission/ID` provide the following.

| Entry | Mode | Contents |
| --- | --- | --- |
| `hvo-sky-install` | 0550 | Attested native single-file installer, copied byte for byte |
| `tools/` and its four named files | 0550 | Approved payloads above |
| `registrations.json` | 0440 | Protected owner approval and exact registration inventory |
| `approval.json` | 0440 | Independent administrator approval of machine, package, image, identities and inventory |

A registration document is strict UTF-8 JSON up to 8 MiB. All fields are
required. The [existing bounds, typed values and policy digest](cameraagent-custom-scripts.md)
apply. Use non-secret examples only. Both switches must be true.

```json
{
  "instance": "fa3bfffe-3c4a-4d20-acfe-6b2148b78cd4",
  "enabled": true,
  "ownerAuthorized": true,
  "scripts": [{
    "id": "local-check",
    "interpreter": "PosixShell",
    "content": "echo ok",
    "arguments": [],
    "timeoutSeconds": 3,
    "scratchBytes": 1048576,
    "outputBytes": 4096
  }]
}
```

The corresponding approval schema is shown below with placeholders. Use
uppercase SHA-256 hex for the three file and machine hashes. Hash the 16 bytes
decoded from the trimmed machine ID, never the printable line. Hash the exact
installer and registration file bytes. Use the OCI platform manifest digest
in lowercase and the exact product version plus 40-character Git revision.
The four numbers below are illustrative. Replace them with the actual client
and service UIDs and primary GIDs as unquoted integers. Read each separately.
Never assume a fixed system ID range or that a UID equals its GID.

```json
{
  "instance": "fa3bfffe-3c4a-4d20-acfe-6b2148b78cd4",
  "build": "<version>+<commit>",
  "imageDigest": "sha256:<native manifest digest>",
  "machineSha256": "<machine hash>",
  "packageSha256": "<installer hash>",
  "registrationSha256": "<inventory file hash>",
  "clientUid": 1001,
  "clientGid": 1001,
  "serviceUid": 987,
  "serviceGid": 986
}
```

## Staging and availability

In the approved disposable guest, the administrator invokes the verified
package from the fixed input path
`/var/lib/hvo-script/admission/ID/hvo-sky-install prepare-script-companion ID`.
Keep the process environment, working directory and .NET extraction directory
under administrator control. The command returns one binding SHA-256. It
publishes a fresh, non-replacing instance directory with a user unit, pinned
tools, a random per-generation key, protected inventory and separate client
projection. The service account owns only the socket directory. CameraAgent's
group can traverse it and connect, with no directory write permission.
The two bind sources remain present through service restarts.

Use that SHA-256 as `scriptCompanionSha256` in the normal new-release Silo
install answers for the same instance. The unprivileged installer checks the
release, client identity, machine and binding before changing the instance.
Keep the existing first-boot pause, owner bootstrap and virtual-camera procedure.

After staging, the administrator must inspect and approve the generated
`hvo-script.service` before enabling lingering, starting the dedicated user
manager or activating the service. The unit is linked into `default.target.wants`.
Supervise the manager across reboots without an interactive login.

Check `/proc/PID/status` for the actual service process at startup and after
reboot. All four `Uid` and `Gid` values (real, effective, saved and filesystem)
must match the approved service UID and GID respectively. `Groups` must be
empty or contain only that GID. Require `NoNewPrivs` of 1 and zero in each of
`CapInh`, `CapPrm`, `CapEff` and `CapAmb`.

In the Debian 13 prerequisite check, an inert service under a login user's
manager showed `CAP_WAKE_ALARM` only in `CapInh`. All four masks
were zero under the dedicated system account's manager. The probe did not
run the companion. Installed qualification is still required.

On any mismatch, keep scripts disabled and recheck the account, group and
manager against the approval. Preserve the staged generation and correct the
prerequisites on a fresh fixture. Never relax the checks. The installed service
must pass a full no-op under the existing sandbox before advertising readiness.
Never share manager or control sockets with a container. Never issue Stop by
original occurrence key alone.

The application mounts only `client` and `ipc` from the instance read-only.
A background probe refreshes every five seconds. A failed probe withdraws the
targets and a stale lease expires within 15 seconds. The wizard lists only the
approved IDs, targets, argument counts and budgets. An unhealthy service leaves
capture and predefined work independent. The fixed selector cannot override
the service's inventory. There is no direct-launch fallback.

Each request uses a fresh Unix connection, kernel peer UID and GID, two nonces
and directional HMACs bound to the generation, build, ABI, instance and ordered
targets. Slot zero checks readiness. A nonzero slot selects one predefined
registration. The channel carries no executable, path, script, arguments,
environment, PID, unit name, raw output or durable-state command. Stop
half-closes that connection and continues reading its bounded signed reply.
The runner retains the normal independent result-write deadline. A lost reply
after dispatch leaves the claim unresolved and admission fenced until restart.
The service checks for surviving sibling scopes before any new launch and
after drain. Never replay an ambiguous attempt.

## Reinstall, rollback and replacement

A repeated install must match its saved request, including the selected digest.
Reinstall, upgrade and rollback check the exact retained selector and both
generated mounts before modifying an opted-in instance. An upgrade can
reapply the admitted image from its original release when its native
manifest digest and the installed Docker image identity both match.
An image change is refused before the installer touches the instance,
even when the candidate has the same version and revision. Adopting a newer
release for an opted-in instance requires a fresh, explicitly approved
installation. Rollback can restore configuration for the same image. The
restarted application has to match the admitted build and complete a fresh
authenticated readiness check for the verified generation before scripts
become available.

A replacement Silo machine has no authority to use the old service. During
normal machine rebinding, the installer authenticates the original backup
and verifies the complete attachment against its recorded instance and digest.
It verifies both the current Compose model and any retained rollback model
against their recorded hashes before moving the staged instance. Only the
replacement copies lose the selector and two generated mounts. The installer
clears the replacement manifest's companion selection, updates the model
hashes and uses the existing capture admission pause. The original backup
and owner configuration are unchanged. Each file can be retried only from
its original bytes or its exact rebound form. Partial, conflicting and foreign
declarations fail before attachment changes. The service key, tools and
registration inventory live outside the instance and never travel in its backup.

If the backup contains the automation database, recovery restores the
script definitions and run history from that backup. When the retirement
record shows a newer version, recovery advances the restored definition’s
version number beyond it. If a definition appears in the retirement record
but is missing from the backup, recovery records it as removed.

If the backup contains no automation database and retirement provides a
verified copy, recovery uses that entire copy. Its definitions and run
history can include changes made after the backup.

After confirmed primary loss, there is no retirement record. Recovery
cannot carry forward later script versions or mark later definitions as
removed. Review the recovered definitions before enabling a companion.

An unavailable target cannot run, including from writable owner settings.
Previously queued work is skipped when evaluated and ambiguous prior work
is reconciled as interrupted. Predefined work stays independent. A fresh
explicit, approved installation is required to enable a companion. Use
`silo-verify` to verify the replacement. The original request hash is
retained for history and cannot reauthorize an old attachment. No in-place
attachment, credential migration, or automatic script replay is supported.

## Qualification

Use the following local evidence alongside installed tests. The focused
`ScriptCompanionTests` exercise the schema, authentication, client loss,
cancellation, runtime status, numeric budgets and simulated Docker inspection.
`CustomScriptPreStartCancellationTests` covers the durable unconfirmed-attempt
case. `InstalledScriptAvailabilityTests` checks a detached queue and unrelated
scheduled work against a temporary SQLite store. The scripted Silo recovery
fixture verifies the admission pause, history cutoff and recovery retry.
Recheck `CustomScriptTaskAdapterTests`, `LocalAutomationScriptCommandsTests`,
the Stop worker and audit suites, `AutomationScriptControlsTests`,
`AutomationsPageCustomScriptReconciliationTests`, `AutomationWizardIntegrationTests`
and `CameraAgentAutomationAntiforgeryIntegrationTests` on the same candidate.
The underlying native sandbox tests and earlier CI receipts leave real installed
service, boot and load behavior to the following checks.

Retain separate records for a disposable x64 guest and a **native 64-bit Pi**
with its own disposable system image, user manager, daemon, VirtualSky source
and fresh Silo state. Do not use a live site or change host policy. Record
revision, installer and native image digests, tool hashes, OS, kernel, page size,
unit and manager identity, effective controller ancestry and timestamps. Keep
keys, machine IDs, content, arguments and credentials out of evidence.

| Exercise | Evidence required on each native architecture |
| --- | --- |
| Default and disabled | Unchanged Compose and first boot, no script option, normal predefined schedule, virtual capture and authenticated history |
| Admission failures | Reject unknown ABI, wrong machine, stale revision, altered tool or registration, foreign user, duplicate fields, links, writable inputs, missing consent, manager or controller |
| Isolation and limits | Actual static ELF, filter and cgroup barrier, private mounts and namespaces, no network, inherited descriptor, state or secret access, effective CPU, memory, swap, task, scratch, output and timeout behavior |
| UI and authorization | Owner save and repair, exact revision, authenticated Run now replay, session antiforgery, non-owner and read-only refusal, history with counts only |
| Drain and restart | Withdraw queued work, cancel the exact retry, kill descendants, interrupt either peer, retain an unresolved claim on missing reply, verify empty scopes and one interrupted record after restart, no duplicate effect |
| Capacity | Coordinated baseline and after CPU, memory, I/O, latency, capture cadence, backlog, durable frame and archive identity, telemetry and health at rest and under bounded load |
| Rollback and cleanup | Refuse a second staging operation, preserve unrelated files and owner inputs, restore previous independent history, observe no running scope or automatic replay before removing an abandoned isolated fixture |

There is no live replacement or migration of an existing service in this
slice. A failed preparation cleans only its private staging tree. A published
generation is immutable. On an interrupted publication retain it for inspection.
To withdraw, stop new admissions and confirm the journal, child scopes and
service have drained before disposing of that isolated fixture. Keep the
instance's state and protected owner inputs separate. Never recursively delete
an instance tree, rotate the binding in place, or restore a host credential
from a Silo backup. Service-qualified receipts, candidate checks and both
formal reviews remain required before supporting deployment.
