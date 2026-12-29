# CameraAgent ARM64 CI Runner

This runbook owns the dedicated native Linux ARM64 runner used by
`.github/workflows/cameraagent-arm64.yml`. The workflow is advisory: it is not
part of `Required CI`, and a failure must be investigated without moving x64,
SQL Server, Testcontainers, physical-camera, or deployment-contract work onto
the ARM64 host.

## Workload Boundary

The repository-scoped runner advertises these routing labels:

- GitHub system labels: `self-hosted`, `Linux`, and `ARM64`;
- workload label: `hvo-skymonitor-arm64`;
- capability labels: `dotnet`, `docker`, and `pi5`.

The job selector is always
`[self-hosted, linux, ARM64, hvo-skymonitor-arm64]`. Do not add the generic
`hvo-skymonitor` label: required x64 jobs use it, and architecture must remain an
explicit part of every self-hosted selector. `pi5` describes the current
hardware but is not the workload contract.

The workflow runs from protected `main`, a daily schedule, or a
`repository_dispatch` event that GitHub resolves from the default branch.
Users with repository write access may also use `workflow_dispatch` on an
explicitly reviewed branch to verify an advisory fix before merging it into
`development/v1`:

```bash
gh workflow run cameraagent-arm64.yml --ref <reviewed-branch> \
  -f reviewed_head=<full-reviewed-commit-sha> --repo HualapaiValley/HVO.SkyMonitor
```

Record the immutable reviewed head and resulting run URL in the PR ledger, and
verify that the run's `head_sha` equals that head before accepting its evidence.
The hosted catalog job rejects a missing, malformed, or mismatched `reviewed_head`
before the dependent self-hosted job can start. The input binds the dispatch to
the recorded revision; the dispatcher remains responsible for confirming that
review converged on that revision. Manual dispatch requires repository write
access; the workflow has no pull-request trigger. A persistent self-hosted runner
must not execute unreviewed pull-request code or receive repository,
environment, deployment, camera, or application secrets.

During a `snapshot.ubuntu.com` outage, add `-f apt_source=ubuntu-mirror-unpinned`
to the reviewed manual dispatch to use official Ubuntu mirrors. The image carries
`hvo.apt-source=ubuntu-mirror-unpinned`, and `docker-build.log` and `producer.json`
record the fallback. The date-pinned snapshot is the default for all triggers and
is used for release images.

## Host Qualification

Use a dedicated native Linux ARM64 host with:

- at least 8 GB installed memory and 7.5 GB usable memory reported to Linux;
- wired networking when available, with a stable physical WiFi link permitted as
  a recorded fallback while Ethernet has no carrier;
- NVMe or SSD storage for the runner work directory and Docker root, with at
  least 20 GiB and 100,000 inodes available for each runner filesystem;
- active cooling and stable power;
- a native ARM64 Docker daemon;
- the SDK pinned by `global.json`, Git, Bash 5.1 or newer, `curl`, `file`,
  `jq`, `python3`, `readelf`, exactly SQLite 3.45.1, and standard GNU utilities; and
- no production application state, camera access, interactive credentials,
  passwordless sudo, or unrelated workloads.

The systemd runner service must set `NoNewPrivileges=true`; the harness verifies
the inherited kernel flag before using Docker. Keep the service account out of
`sudo`, `wheel`, and `admin` groups and do not grant command-specific sudoers
entries. Docker access remains the runner's only host-root-equivalent boundary.

The runner service account needs access to Docker. Docker-group membership is
host-root-equivalent, so the host is disposable CI infrastructure and must be
network-isolated from observatory, camera, deployment, and administrative
systems. Allow only the outbound endpoints needed for GitHub Actions and
artifact downloads, the pinned .NET SDK, and Docker Hub for the pinned stock
Silo image. Prefer rootless Docker when
it has been proven compatible with the container smoke.

For Raspberry Pi hosts, `vcgencmd get_throttled` must report `0x0` before and
after every claimable run. Docker or runner state on `mmcblk` fails preflight.
The evidence sampler records temperature, throttle state, available memory,
load, and filesystem headroom throughout the job.

The runner installation and `_work` must both be physical directories on the
qualified filesystem; do not redirect either path through a symbolic link. Give
the service account ownership of the installation, `_work`, and dedicated cache
directories without granting access to unrelated host state.

`actions/setup-dotnet` must install the pinned SDK into a service-account-owned
directory. Set `DOTNET_INSTALL_DIR`, `DOTNET_CLI_HOME`, and `NUGET_PACKAGES` to
dedicated paths on the qualified filesystem in the systemd service environment.
Do not duplicate them in the runner installation `.env`, and remove any stale
`DOTNET_ROOT` assignment from that file. The setup action exports the selected
install directory as job-scoped `DOTNET_ROOT`.

The service account must also have a real, writable and searchable absolute
`HOME` directory, for example `/home/actions`. It must be owned by the service
UID, have no group or other write bits (0700 is recommended; 0755 is allowed,
0770 is refused), and have no symlinks anywhere in its path.
.NET runtime 10.0.13 named mutexes use a nonempty `XDG_RUNTIME_DIR` when set,
otherwise `~/.dotnet/corefx/Runtime/SharedMemory`; `DOTNET_CLI_HOME` alone does
not redirect this runtime state
([dotnet/runtime#135726](https://github.com/dotnet/runtime/issues/135726)).

When HOME is selected, the preflight walks `.dotnet`, `.dotnet/corefx`,
`.dotnet/corefx/Runtime` and `.dotnet/corefx/Runtime/SharedMemory`. Every existing
component must be a non-symlink directory owned by the service UID and writable
and searchable. It probes file creation in the deepest existing component,
or in HOME when none exist. Repair any file, symlink, ownership or permissions
blocking this chain before starting the runner.

Alternatively, explicitly set `XDG_RUNTIME_DIR` in the service drop-in to an
existing absolute directory, for example `/srv/runner-data/cache/dotnet-runtime`.
It must be owned by the service UID, writable and searchable, have no symlinks
in its path, and have no group or other write bits (0700 is recommended).
`/tmp`, `/dev/shm` and 0777 directories are refused. Create the directory before
starting the service. A nonempty `XDG_RUNTIME_DIR` takes precedence even when
HOME is valid; the preflight checks and probes that directory directly without
walking HOME's `.dotnet` chain or falling back to HOME. An empty value selects
HOME. The check runs before dotnet and does not repair the account.

On a current Raspberry Pi kernel, grant the service account access only to the
restricted `/dev/vcio_gencmd` interface through a dedicated group such as
`hvo-vcgencmd`. Persist the device group and mode with a udev rule because the
device may be recreated at boot:

```udev
KERNEL=="vcio_gencmd", GROUP="hvo-vcgencmd", MODE="0660"
```

Reload and trigger the rule or reboot, restart the runner service after changing
group membership, then verify `vcgencmd get_throttled` and `vcgencmd
measure_temp` as the service account. Do not grant sudo or the broader
`/dev/vcio` firmware-mailbox interface to work around device permissions. A
legacy host without `/dev/vcio_gencmd` requires a documented security review
before it can become claimable.

## Registration

Create a dedicated service account and place both the runner installation and
its physical `_work` directory on the qualified SSD/NVMe filesystem. Run
`config.sh` as that account. Obtain the current ARM64 runner archive URL and
SHA-256 from the official `actions/runner` release, then verify the archive
before extraction. Never retain a registration or removal token in shell
history, a file, a password manager export, or repository state.

Create a short-lived repository registration token immediately before running.
Read it without adding the value to shell history and unset it immediately after
registration; local administrators may still observe process arguments during
the bounded registration command:

```bash
read -rsp 'Runner registration token: ' RUNNER_TOKEN
printf '\n'
./config.sh \
  --url https://github.com/HualapaiValley/HVO.SkyMonitor \
  --token "$RUNNER_TOKEN" \
  --name github-runner-pi-01 \
  --labels hvo-skymonitor-arm64,dotnet,docker,pi5 \
  --work _work \
  --unattended \
  --replace
unset RUNNER_TOKEN
```

Install the generated service using the host's administrative account and pass
the dedicated account explicitly, for example `sudo ./svc.sh install actions`.
Do not start it yet. The runner service account itself must not have passwordless
sudo.

Create the service-account-owned cache directories and add a systemd drop-in to
the generated service before starting it:

```ini
[Unit]
RequiresMountsFor=/srv/runner-data

[Service]
Environment="HOME=/home/actions"
# If HOME cannot be physical/writable, create a private directory first, then set:
# Environment="XDG_RUNTIME_DIR=/srv/runner-data/cache/dotnet-runtime"
Environment="DOTNET_INSTALL_DIR=/srv/runner-data/cache/dotnet-install"
Environment="DOTNET_CLI_HOME=/srv/runner-data/cache/dotnet-cli"
UnsetEnvironment=DOTNET_ROOT
NoNewPrivileges=true
```

Run `systemctl daemon-reload`, start the service, and verify its account and
inherited hardening using the generated service name:

```bash
service_name=$(<.service)
test "$(systemctl show "$service_name" --property=User --value)" = actions
main_pid=$(systemctl show "$service_name" --property=MainPID --value)
grep -Eq '^NoNewPrivs:[[:space:]]+1$' "/proc/$main_pid/status"
```

Confirm the GitHub runner inventory reports it online, idle, `Linux`, and
`ARM64` with the closed label set above. Remove accidental generic labels and
confirm the effective job environment has no stale `DOTNET_ROOT` before
dispatching work.

Retain automatic runner updates initially. If updates are disabled later, the
operator must own an image-based update process and GitHub's maximum supported
update interval. Subscribe to `actions/runner` security and release notices.

## Advisory Workflow

The hosted x64 catalog job builds the approved HYG 4.4 and standalone OpenNGC
bundles on `ubuntu-24.04` using the pinned public inputs and repository recipes.
Before archiving the catalogs, it replays the restore against synthetic fixtures
and the approved bundles, and runs the OpenNGC reader and eleven bundle-dependent
installer and lifecycle cases in Release with Docker disabled. The same
**Canonical Catalog Contract** job runs the standalone release-asset test in
**Run hosted OpenNGC Distribution contract**, with a two-minute step limit
inside the existing ten-minute job limit. Both steps use the verified bundles
from that job. Every expected case and data row must report Passed.

Download `hosted-openngc-contracts-<run-id>-<attempt>` from that job. It retains
all 13 results, the restore replay log, catalog identity, source URL, checksums,
commit, run, producer architecture, attempt, and build duration. In
`deployment-distribution.trx`, match the sole `UnitTestResult` by `testId` to
`HVO.SkyMonitor.Deployment.Distribution.Tests.ReleaseCatalogBoundaryTests.StandaloneOpenNgcReleaseAssetCarriesItsOwnVersionAndNotices`
and check `outcome="Passed"`. The case checks the standalone archive version,
database and required notices, and refusal when supplied as the star catalog.
The passing test records `The catalog bundle belongs to the other catalog family.`
in its TRX standard error.
The four OpenNGC rollback/uninstall rows run in the broader hosted ARM64 Unit
selection described below.

The `ubuntu-24.04-arm` hosted ARM64 VM verifies the same-run catalog transfer
and checks the OpenNGC database SHA-256 and byte length against the approved
specification in its checkout. It builds CameraAgent, ReplayRunner, and the four
Unit projects in Release with warnings as errors. It runs the CameraAgent,
acceptance, SQLite catalog, and deployment CLI Unit suites with an invalid Docker
endpoint and both verified catalog bundles. The disposable hosted job raises
inotify and process file descriptor limits when needed for configuration watcher
coverage. Deployment CLI tests use a short disk-backed temporary path for
installer free-space and owner socket checks. The job publishes the `linux-arm64`
apphost, ReplayRunner and deployment CLI, records ELF and publish checksums, and
exports the production CameraAgent image with immutable base-image digests.
OpenNGC is a hosted test input. The canonical HYG bundle travels with the
published runtime for the downstream install smoke.

The `cameraagent-arm64-payload-<run-id>-<attempt>` artifact contains a tar
archive with both published apphosts, the installer, the CameraAgent image, the
HYG bundle, and the producer evidence. The native job downloads it by artifact ID
from the same run and fails on a GitHub artifact digest mismatch. Before
extracting the tar, it checks its SHA-256 against the hosted job output and
checks `producer.json` against the exact checkout SHA, workflow run ID, producer
attempt, hosted ARM64 environment, target platform, and image tag. A native-only
retry can reuse the verified artifact from an earlier successful producer attempt
of the same commit and run while the payload is retained for seven days.

On `[self-hosted, linux, ARM64, hvo-skymonitor-arm64]`, the native job:

1. verifies native host and Docker architecture, memory, physical network link
   and transport, SSD/NVMe placement, service-account privilege, temperature,
   and throttle state;
2. restores the verified producer payload and checks the published apphost and
   ReplayRunner ELF architecture and ReplayRunner protocol warmup;
3. runs the prebuilt installer to install and integrity-check the canonical HYG
   SQLite catalog;
4. loads the prebuilt image, verifies Linux/ARM64, source revision and image
   identity, checks the bundled ReplayRunner warmup, and retains image history;
5. starts the pinned native stock Silo with durable sync on, a run-owned
   internal-only bridge, and no published ports. It provisions separate
   versioned buckets and fenced writers for the two smoke paths. Credentials
   use owner-only key files created under umask 077;
6. starts the published apphost with an ephemeral loopback HTTP listener. It
   verifies VirtualSky initialization and Silo binding readiness, then stops the
   apphost gracefully. The small disposable Mono16 graph uses a single-frame
   stack and the supported presentation materializer to produce the annotated
   preview required by the Silo check;
7. starts one read-only, run-scoped VirtualSky container with central and
   environmental delivery disabled. It verifies that CameraAgent and Silo are
   the only members of the internal bridge, that CameraAgent also has no
   published ports, and that module selection and catalog identity are correct;
8. checks three consecutive committed raw captures and their cadence. It verifies
   the exact Silo journal, manifest, and payload versions by length and SHA-256,
   including required preview and annotated artifacts. The gate also checks
   completed-only processing drain, SQLite integrity, throttle state, and
   owned-resource cleanup. Both CameraAgent logs must have zero `ERR` or `FTL`
   lines and no unhandled exception; and
9. uploads sanitized evidence for 30 days even when the native job fails.

The apphost reaches Silo through the local Docker bridge address. CameraAgent in
the container uses the Silo service name on that bridge. `silo-runtime.json`
records Silo's image digests and sync mode. `capture-evidence.json` names the
committed manifest key and exact raw object version. The container smoke provides
the durable-capture evidence.

To replay the transfers locally, run `./scripts/test:cameraagent-arm64-restore`
with PyYAML installed. Pass `--pinned-bundles HYG_BUNDLE OPENNGC_BUNDLE` to also
exercise the approved catalogs. The replay checks altered payloads, mismatched
provenance, and same-run retry.

`producer.json` records `virtualized-arm64` execution and `arm64-on-arm64`
build mode. A cross-built artifact fails this workflow's provenance check.
`preflight.json` identifies the native smoke as `native-arm64-hardware`.
`hosted-arm64-build-<run-id>-<attempt>` retains producer evidence even if a hosted
Unit case fails. The native artifact carries the verified producer evidence at
the existing relative paths, including `unit-*`, with hosted timings in
`producer-phase-durations.csv` and native timings in `phase-durations.csv`.
Use the source SHA and image identity when checking whether the evidence applies
to the exact release under test for #1974.

Trigger a trusted default-branch run manually with:

```bash
gh api --method POST repos/HualapaiValley/HVO.SkyMonitor/dispatches \
  -f event_type=cameraagent-arm64
```

Raw evidence is ignored under `TestResults/issue-381/<run>-<attempt>/`. Workflow
artifacts contain no runner IP address, runner credentials, owner password,
installation token, Silo credentials, coordinates, or application secrets.
GitHub's workflow job timestamps remain the queue-delay authority.

## Routine Operation

Before OS, firmware, Docker, .NET, or runner maintenance, remove
`hvo-skymonitor-arm64` or disable the runner and wait for the active job to
finish. After maintenance or reboot:

1. verify stable power, cooling, the preferred wired link or recorded WiFi
   fallback, storage mounts, free space, Docker, SDK, runner version, and the
   exact label set;
2. inspect the runner service and Docker logs for filesystem, I/O, network,
   thermal, power, or daemon failures;
3. dispatch one bounded advisory workflow; and
4. restore scheduling only after preflight, smoke, postflight, and cleanup pass.

Review disk headroom and Docker image storage monthly. Remove only
inactive cache owned by this runner; never use an unbounded global Docker prune
while a job may be active. Quarantine the runner after any unexplained reboot,
disconnect, throttle bit, undervoltage bit, filesystem error, SQLite integrity
failure, leaked container/network, or source-revision mismatch. Do not blindly
rerun those failures.

The harness rejects any container, image, or network carrying its ownership
label before a run starts. Treat that condition as evidence of an interrupted
cleanup. Disable the workload label, inspect the prior run and daemon logs, and
remove only the verified ARM64 CI resources before returning the runner to service.

## Recovery

Runner state is replaceable and is not backup material. For suspected
corruption or compromise:

1. disable the runner or remove its workload label;
2. retain only sanitized workflow artifacts and external service diagnostics;
3. delete the repository runner registration if compromise is plausible;
4. reimage the host and reinstall from checksum-verified sources;
5. register with a new short-lived token; and
6. repeat host qualification and the bounded advisory workflow.

Do not restore `_work`, `_diag`, `.credentials`, runner caches, Docker writable
layers, or service credentials from the old installation.

## Decommissioning

Remove `hvo-skymonitor-arm64`, drain or cancel active work, stop and disable the
service, and deregister with a fresh short-lived removal token. If the host is
lost, delete the runner through repository administration. Verify the runner is
absent from the API, remove runner credentials and work/cache/container state,
revoke exceptional network rules, and securely wipe or reimage the disk before
reuse.

## Promotion Decision

Keep the workflow advisory for at least 20 successful scheduled runs spanning
14 days. Promotion requires zero test or smoke flakes, throttle/power flags,
SQLite integrity failures, leaked resources, runner disconnects, or unexplained
reboots; stable queue and execution time; documented memory/storage/thermal
headroom; and a demonstrated update/reboot recovery. Even then, promote only
the bounded hosted ARM64 build, Unit and publish, and native catalog, image and
VirtualSky smoke.
SQL Server Integration, full deployment contracts, physical ZWO work, and long
soaks remain separate.
