# Native Linux ARM64 advisory qualification for #381

This protocol prepares the standalone CameraAgent campaign under roadmap `RM-013`.
The campaign remains advisory and issue #381 remains open. The campaign owner
and runner operator agree on an evidence window before counting runs. The
branch handoff provides this protocol, its evidence schema and a synthetic
fixture. [Roadmap](../roadmap.md#deferred) · [Issue #381][issue]

## Scope and ownership

- PR #495 delivered the advisory runner, workflow and runbook. Fixes #496–#498
  corrected the Linux no-follow ABI, apphost readiness signal and deployment
  location assertion. Run `33281814128` was the first complete green native
  baseline, triggered by a push to `main`. Issue #333 and PR #382 delivered
  deployment-contract sharding separately. [#495][pr495] · [#496][pr496] ·
  [#497][pr497] · [#498][pr498] · [Baseline run][baseline-run] · [#333][issue333] ·
  [#382][pr382]
- The 2026-09-16 checkpoint calls for diagnosing workflow failures, completing
  **20 successful scheduled runs spanning at least 14 days**, recording stability,
  thermal, resource, queue and capacity headroom, and deciding whether the
  workflow stays advisory or a bounded subset becomes required. The 2026-10-20
  triage permits reconciling a historical cohort if its immutable evidence
  survives and applies to the baseline under evaluation. An Actions success
  alone is insufficient. [September checkpoint][checkpoint] ·
  [October triage][triage]
- The 2026-10-06 Pi clarification reserves Pis for tests and gates on the
  intended ARM/Pi runtime. Keep editing and iterative builds on development
  machines. The existing bounded native build, test, publish and smoke workload
  is in scope. [Pi clarification][issue]
- Issue #1974 under epic #1964 owns the populated amd64/ARM64 Silo release
  profile. Reuse verified runtime, thermal and isolation evidence only when the
  tested artifact matches the exact release under evaluation. An advisory image
  carries a development build identity, so establish that match before reusing
  its evidence. Issue #1171 under #1166, prepared by #1170, owns the workload-specific
  ARM64 external-library, ABI, capability and celestial-performance evidence.
  Reuse applicable exact-artifact evidence under each owner's acceptance
  criteria and keep the existing protected CI routing. [#1964][issue1964] ·
  [#1974][issue1974] · [#1166][issue1166] · [#1170][issue1170] · [#1171][issue1171]

Keep x64 jobs, SQL Server and Testcontainers Integration, full deployment
contracts, physical camera tests and long soaks outside this campaign. Any
required check is a separate owner decision following stable native evidence.
[Runner runbook](../runbooks/cameraagent-arm64-ci.md#promotion-decision)

## Pre-campaign readiness gate

The source snapshot is `0621d67232443cc6d44d1a69a6e075f2128a948f` on
`origin/development/v1`, with GitHub run metadata checked on 2026-12-01 UTC.
On that date the repository default was `development/v1`. Verify the default
branch, workflow and harness at the intended start and after material changes.
[Pinned source][source]

### Workflow and changes since the first green baseline

| Contract | Verified at the source snapshot |
| --- | --- |
| Workflow events | `CameraAgent ARM64 Advisory` schedules `30 6 * * *` daily at 06:30 UTC from the default branch. It also runs on pushes to `main`, `repository_dispatch` type `cameraagent-arm64` on the default branch, and `workflow_dispatch` on an explicitly reviewed ref. Manual dispatch requires lowercase 40-hex `reviewed_head` equal to `GITHUB_SHA`, checked by the hosted job before native execution. There is no pull-request trigger. The workflow has read-only contents permission, exact-SHA checkout with credentials persistence disabled, and one concurrency group `cameraagent-arm64-advisory` with `cancel-in-progress: false`. [Workflow][workflow] |
| Hosted producer | `catalog-contracts` (`Canonical Catalog Contract`) uses `ubuntu-24.04` with a 10-minute timeout. It invokes `./scripts/catalog/prepare-hyg-v44-contracts.sh "$catalog_root"`, `./scripts/catalog/fetch-openngc-inputs.sh "$RUNNER_TEMP/openngc-inputs"` and `./scripts/catalog/build-openngc.sh --openngc-source "$RUNNER_TEMP/openngc-inputs" "$catalog_root/openngc"`. It builds `hyg-v4.4-p4-s3-r1.bundle` and `openngc-v20260501-p6-s5-r1.bundle`. These replace the historical HYG 4.2-only handoff. [Workflow][workflow] |
| Hosted checks | The job installs PyYAML using `scripts/ci/pyyaml-requirements.txt` with hashes, binary-only and no dependencies, then runs `./scripts/test:cameraagent-arm64-restore --pinned-bundles "$HVO_PRODUCTION_CATALOG_BUNDLE" "$HVO_OPENNGC_CATALOG_BUNDLE"` and `./scripts/test:openngc-contracts "$evidence"`. Validate the restore replay and all 12 expected reader, installer and lifecycle results with Docker disabled. Both jobs use the SDK from `global.json` (`10.0.402` at this snapshot). [Restore replay][restore] · [Hosted test selection][hosted-tests] · [SDK pin][sdk] |
| Hosted artifacts and transfer | `hosted-openngc-contracts-<run-id>-<attempt>` retains the restore log, TRX, `openngc-fixture.json` and `openngc.sha256` for 30 days. `arm64-catalog-contracts-<run-id>` holds `catalog-contracts.tar.gz` for one day and is overwritten on a producer rerun. The native restore requires both bundles, checks producer run and head, runs `sha256sum --check --strict openngc.sha256` and checks the regular OpenNGC database against the checked-out approved SHA-256 and byte length. Same-run, same-head producer reuse is possible on a native-only retry. Record both attempts. [Workflow][workflow] · [Approved catalog specifications][catalog-spec] |
| Native consumer | `cameraagent-arm64` (`Native CameraAgent Evidence`) depends on `catalog-contracts`, requires `[self-hosted, linux, ARM64, hvo-skymonitor-arm64]` and times out at 90 minutes. It invokes `./scripts/test:cameraagent-arm64-ci "$HVO_PRODUCTION_CATALOG_BUNDLE"` with `HVO_OPENNGC_CATALOG_BUNDLE` also exported. It always attempts to upload `cameraagent-arm64-<run-id>-<attempt>` for 30 days from `TestResults/issue-381/<run-id>-<attempt>/` and pre-checkout evidence including `workflow-start.json`. It always attempts to remove the run-scoped workflow inputs. [Workflow][workflow] · [Native harness][harness] |
| Native runtime drift | The current harness publishes CameraAgent and ReplayRunner, runs four native Unit projects, and opens the HYG 4.4 runtime catalog. Following the Silo-only cutover, PR #2274 added a pinned, disposable native Silo dependency and exact-version capture checks. The apphost and container use separate versioned buckets and fenced writers. The current container path checks an internal bridge with no published ports and records the three-capture smoke. [Native harness][harness] · [Silo verifier][smoke] · [#2274][pr2274] |

### Resolve the current readiness gaps

1. **Verify the fix on the native route.** The validation history attributes
   November 24–29 failures to Silo test fixture and headroom assumptions.
   The November 30 scheduled run `46497064212` passed the hosted checks and
   all four native Unit selections with zero skips. Its retained
   `publish-smoke.log` shows the fresh apphost exiting because it required
   `CameraAgent:Silo` settings. Cleanup reported
   `published-process-cleanup-failed` with zero remaining owned containers
   and images. Actions recorded workflow creation at 19:36 UTC and a native
   queue wait of two seconds. That head predates #2274, which is merged and
   present in the source snapshot. The read-only inventory had no advisory
   result on the exact snapshot SHA. Obtain a clean native diagnostic result
   from a reviewed `development/v1` head containing the fix, or use an
   evidenced scheduled result as a readiness diagnostic before opening the
   window. Verify both jobs, artifact provenance, both smoke paths and
   cleanup. Diagnose any remaining failed phase and verify its correction
   before starting the window. [November validation](../validation/cameraagent-arm64.md#2026-11-arm64-advisory-campaign-status) ·
   [November 30 run][latest-run] · [#2274][pr2274]
2. **Qualify the host and its route.** Use a dedicated native Linux ARM64
   self-hosted runner. Verify `uname -m` and the Docker server architecture as
   ARM64, at least 8 GB installed and 7.5 GB usable RAM, active cooling and
   stable power, and SSD/NVMe for runner work, temp and Docker root with at
   least 20 GiB and 100,000 free inodes on each filesystem. Prefer a wired
   link. The runbook permits recording a stable physical WiFi fallback when
   Ethernet has no carrier. A dedicated Linux ARM64 VM on Apple Silicon is
   eligible only if its guest passes the harness's storage and network
   preflight and the operator can retain host temperature and throttle
   telemetry tied to the guest run. Bare macOS is outside the route. Check
   Bash 5.1+, SQLite CLI 3.45.1 and the pinned SDK, a usable service-account
   runtime directory, non-root execution with `NoNewPrivileges=true`, and no
   privileged groups or passwordless sudo. Follow the runbook's isolation
   and credential procedure. [Host qualification](../runbooks/cameraagent-arm64-ci.md#host-qualification) ·
   [Native preflight][harness]
3. **Prove isolation.** Inspect the eligible runner inventory and actual job
   assignments. Require the four workflow labels together and no generic
   `hvo-skymonitor`, `hvo-skymonitor-build`, `hvo-qualification` or x64
   labels on the ARM64 runner. The runbook lists `dotnet`, `docker` and
   `pi5` as capability labels. Review other workflow selectors for accidental
   compatibility. `Development v1 / Preflight` is hosted on `ubuntu-24.04`.
   `Development v1 / Build and Unit` uses
   `[self-hosted, linux, x64, hvo-skymonitor-build]` except for the hosted
   proof path on a push with verified queue evidence. Self-hosted full
   qualification selects `[self-hosted, linux, x64, hvo-skymonitor, hvo-qualification]`.
   Require zero x64 and unauthorized workload assignments during the window.
   Reconcile each assignment against the authorized ARM64 routes below.
   [Development v1 workflow][dev-workflow] ·
   [Full CI workflow][full-workflow] · [Runner capacity](../runbooks/ci-runner-capacity.md#build-and-unit-allocation)

   In addition to the advisory job, three workflows deliberately use
   `hvo-skymonitor-arm64` at the source snapshot.

   - `performance-pi5.yml` runs the Pi 5 Performance job on every
     `development/v1` push, daily at 09:00 UTC, and on manual dispatch from
     `development/v1`. It requires `[self-hosted, linux, arm64, pi5, hvo-skymonitor-arm64]`
     and has a 30-minute timeout. [Pi 5 performance workflow][pi5-workflow]
   - `prerelease.yml` runs the ARM64 pre-release install and upgrade job on
     matching tag pushes. It requires `[self-hosted, linux, ARM64, hvo-skymonitor-arm64]`
     and has a 45-minute timeout. [Pre-release workflow][prerelease-workflow]
   - `release.yml` runs the ARM64 leg of the release install and upgrade
     job on matching tag pushes. It requires `[self-hosted, linux, ARM64, hvo-skymonitor-arm64]`
     and has a 45-minute timeout. [Release workflow][release-workflow]

4. **Verify evidence collection before accepting a run.** The native sampler
   writes temperature, throttle, available memory, load, temp and Docker
   free KiB, and aggregate disk sectors at five-second intervals. It lacks
   swap, per-device I/O utilization, continuous workspace/inode headroom and
   a final volume inventory. The script emits per-file publish ledgers and
   an image config digest, then deletes the publish and image bytes. Set up
   the supplemental checks below, including byte verification during the
   run or retention of the same verified bytes, and dry-run their collection
   with the readiness diagnostic. Also confirm calibration and logs for
   kernel throttling if `vcgencmd` is unavailable. If the existing workflow
   and approved runner observation cannot supply a check, track the missing
   evidence for a separate owner-approved change before opening the window.
   [Native harness][harness] · [Runner operation](../runbooks/cameraagent-arm64-ci.md#routine-operation)

Record the accepted baseline SHA, workflow and harness identities, runner
configuration and maintenance responsibility, verified readiness run and
first intended UTC slot in the evidence archive. Confirm that the current
owner and operator have reserved the runner window. Keep the advisory workflow
on its existing triggers and resolve dispatch conflicts before the first slot.

## Scheduled campaign

1. Inventory every expected 06:30 UTC slot in one continuous, declared
   window. Associate the GitHub event with its intended slot using the Actions
   timeline and recorded delays. Record missing, ambiguous, cancelled, failed
   and superseded slots with their evidence and disposition. A workflow can
   be delayed before it is created, and the shared concurrency group can
   replace a pending run. Leave an ambiguous slot unqualified until resolved.
2. Count at most one first-attempt success per scheduled slot and per run ID.
   Require GitHub's `event=schedule`, `head_branch=development/v1`, a successful
   workflow and both successful jobs, with all checks below evidenced.
   Keep retry evidence under its original run ID and new attempt number.
   A successful retry, push, `workflow_dispatch` or `repository_dispatch` can
   diagnose a problem. Give each zero quota credit. The schema records
   `repository_dispatch` failures in the incident ledger and successful
   diagnostics in the referenced readiness or investigation evidence.
3. Bind each result to the GitHub run ID, attempt, job ID and exact `head_sha`.
   Track purpose, workflow and harness revisions, relevant inputs and runner
   configuration at each SHA. An unrelated branch change can continue the
   window if its effect on the workload is reviewed and recorded. Use the
   continuity rules for a material change. Archive evidence as each slot
   finishes, while the transfer artifact is still available.
4. Record the exact, unrounded `campaignSpanHours` from the earliest to the
   latest **native job start** among the qualifying runs, in UTC. Require at
   least 20 such runs and at least 336 hours. The slot ledger establishes
   separate days and makes the denominator, gaps and excluded attempts
   auditable. A historical campaign can be admitted only with the same
   accounting and evidence checks.

These read-only API examples use one UTC date range at a time. Set
`UTC_DATE_RANGE` to an ISO date or range, and set `RUN_ID`, `ATTEMPT`,
`ARTIFACT_ID` and `ARCHIVE_FILE` from the enumerated metadata. Include adjacent
dates when delayed creation crosses UTC midnight. Check pagination and split
the query further if any listing is incomplete or reaches the API cap.

```bash
repo=HualapaiValley/HVO.SkyMonitor
gh api "repos/$repo" --jq .default_branch
gh api --method GET --paginate "repos/$repo/actions/workflows/cameraagent-arm64.yml/runs" \
  -f event=schedule -f branch=development/v1 -f per_page=100 -f created="$UTC_DATE_RANGE"
gh api --paginate "repos/$repo/actions/runs/$RUN_ID/attempts/$ATTEMPT/jobs"
gh api --paginate "repos/$repo/actions/runs/$RUN_ID/artifacts"
gh api "repos/$repo/actions/artifacts/$ARTIFACT_ID/zip" > "$ARCHIVE_FILE"
sha256sum "$ARCHIVE_FILE"
```

### Runner history and queue attribution

For each eligible runner, reconcile its service assignment log with paginated
Actions job records from the first nominal slot through the last slot's
completion or disposition. Include jobs already running when the window opens
and retain the last preceding assignment for each advisory start. Inspect all
events and attempts for the advisory and three co-tenant workflows. Resolve
other assignments against their job records too. Use the registered runner ID
to select Actions jobs, and pair each service assignment with one job record
using the available IDs, job name and UTC interval. Record workflow path and job
at the exact head SHA, ref, event, run ID, attempt, job ID, requested labels,
runner ID, queue/start/end times and conclusion in the restricted archive.
Verify that each co-tenant assignment matches the job, routing and trigger of
its workflow at that revision.

Record authorized ARM64 co-tenants as expected occupancy. An x64 assignment
sets `x64JobLeakageDetected` to `true` and is an isolation incident, as is any
other verified unauthorized assignment. Treat unmatched assignments or missing
history as evidence gaps. Record `x64JobLeakageDetected: false` only after
reconciliation establishes zero x64 assignments for the run or window.
Qualifying runs and a decision-ready window both require `false`.

For each advisory native job, intersect its `created_at`–`started_at` queue
interval with the execution intervals of co-tenants on the same runner. Record
the workflow and job IDs, overlapping UTC intervals and seconds, including for
a preceding Pi 5 Performance job. Attribute overlap to co-tenant occupancy
for the seconds when availability records show that no other eligible runner
was free to take the job. Record the cause of the remaining wait when evidenced
and mark unverified attribution as unresolved. Use the full
native queue wait for the promotion budgets, including any attributed seconds.
Keep the reconciliation and attribution with the supplemental evidence.
[Capacity measurement method](../runbooks/ci-runner-capacity.md#2-baseline-observed)

### Per-run evidence

| Check | Evidence and acceptance |
| --- | --- |
| Routing and timing | Verify the native job labels against the approved inventory and its selected runner. Store labels as spelled in the workflow, with capability labels if present. Use native job `created_at`, `started_at` and `completed_at` as the queue and execution authority. Native queue is start minus job creation, native duration is completion minus start, and workflow wall time is last job completion minus workflow run creation. Report cron-to-workflow creation separately. Keep `workflow-start.json` and `phase-durations.csv` for phase diagnosis. [Capacity measurement method](../runbooks/ci-runner-capacity.md#2-baseline-observed) · [Workflow][workflow] |
| Release build and Unit | Require the Linux build RID contract from `./scripts/test:linux-build-rids --output "$RESULTS/build-rid-contract.json"`, then Release `--runtime linux-arm64 -warnaserror` builds and passing native TRX for CameraAgent, CameraAgent Acceptance, Catalog SQLite and Deployment CLI. The harness runs positive `TestCategory=Unit` selection with both catalog bundles and an invalid Docker endpoint. Inspect `unit-filter.txt` for the category exclusions and the single named macOS-only exclusion `HVO.SkyMonitor.CameraAgent.Tests.ZwoAsiCameraModuleTests.InitializeOnMacOsRejectsBeforeRuntimeAccess`. Require a nonempty selection per project and zero skipped, inconclusive or failed selected cases. [Native harness][harness] |
| Publish, image and provenance | The apphost publish uses `--configuration Release --runtime linux-arm64 --self-contained false -p:UseAppHost=true`. Retain the AArch64 ELF evidence for both apphosts, SkiaSharp and SQLite, and the ReplayRunner protocol v1 capability result. Require no test assemblies in the CameraAgent publish. Verify `cameraagent-linux-arm64.sha256` and `replay-runner-linux-arm64.sha256` with `sha256sum --check --strict` against the exact output trees before cleanup or from the immutable archived outputs. Check the built image's `linux/arm64` platform, resolved base-image digests, embedded revision and OCI source revision against `source-revision.txt` and `head_sha`. Require `image-id.txt`, `image-inspect.json[0].Id` and `container-inspect.json[0].Image` to match. With the containerd image store, as on the Pi 5 runner with Docker 29.10.0, Docker uses the OCI image manifest digest as the image ID. Use `image-config-digest.txt` solely as the reproducibility SHA-256 of the config blob extracted from `image.tar`. The harness records that digest, loads the image and deletes `image.tar`. Retain image history and capability results. [Native harness][harness] · [Image reproduction runbook](../runbooks/releases.md#reproducing-a-cameraagent-image) |
| Artifact integrity | Download and hash the original API ZIP for each retained artifact. Record the native artifact ID and digest in `artifactId` and `artifactSha256` (64 hex digits without the `sha256:` prefix). Compare the digest to Actions metadata and preserve producer and consumer identifiers, hosted evidence and transfer ledger. Verify the native runtime HYG database SHA-256 and bytes against its approved specification and the installed manifest. Store the image config hash without its prefix in `imageConfigSha256`. Set `checksumVerified` only after each check passes. [Workflow][workflow] · [Approved catalog specifications][catalog-spec] |
| Runtime smoke | Require the published apphost to emit both the VirtualSky module-initialized and Silo-ready signals within 120 seconds, remain live and exit cleanly. Require the read-only container built from that run's image to reach healthy within 180 seconds, report native `aarch64`, and meet the detailed health checks including catalog, capture, ingress and Silo. Check the installation report for the deployed HYG 4.4 catalog `hyg-v44-production` (`hyg-v4.4-p4-s3-r1`, 119,613 rows) and its digest, size, schema, configuration and deployment identity. Verify module discovery and initialization from the VirtualSky log markers and absence of ZWO creation. Reject `ERR`, `FTL` or unhandled exceptions in either smoke log. [Native harness][harness] |
| Durable capture and integrity | Require at least three committed raw captures and three container telemetry samples within the 120-second observation bound. Verify the first three capture sequences are consecutive with 1.5–5 s between exposure starts. Check exact Silo object versions, manifest and journal agreement, lengths and SHA-256, and the presence of committed Raw, Preview and AnnotatedPreview roles. Require graceful zero-exit shutdown, completed-only capture-lane drain and `PRAGMA quick_check` returning `ok` on the deployed catalog and each smoke SQLite database. Retain `capture-evidence.json`, `capture-cadence.json`, `artifact-role-counts.json`, `silo-runtime.json`, `capture-lane-backlog.json` and the integrity results. [Native harness][harness] · [Silo verifier][smoke] |
| Host headroom and cleanup | Correlate `preflight.json`, `host-samples.csv`, `postflight.json`, container samples, host supplement and Actions timings by run and attempt. Require zero throttle or power flags across the window, zero I/O or SQLite corruption, and zero run-owned containers, images, networks and volumes remaining after job exit. `cleanup.json` must record exit 0 and `cleanupFailed: false`. Its native inventory covers containers, images and networks. Retain the before/after volume comparison as supplemental evidence. [Native harness][harness] · [Runner runbook](../runbooks/cameraagent-arm64-ci.md#routine-operation) |

Sample the host at five-second intervals before, during and after the native
job, covering any co-tenant handoff. Use the relevant CPU thermal zone and
calibrated throttle limit. For each start, retain the last sample at or before
the native job's `started_at`, within five seconds and at or after any
preceding job's completion. When a handoff falls between samples, use the first
sample after `started_at` within five seconds and before the native harness
workload starts. Record the sample's UTC timestamp, CPU thermal zone,
temperature, throttle limit, headroom (limit minus temperature) and
throttle/power flags with the run and attempt. For a preceding co-tenant,
including Pi 5 Performance, record the job ID, its completion time, its last
thermal reading and flags at or before completion, and the elapsed seconds
from completion to the advisory start. Keep this evidence even when there is
no queue overlap. Include the pre-run sample in `peakTempC` and in the
minimum `thermalHeadroomC` used for the promotion margin.

On a Pi record `vcgencmd get_throttled` before, during and after, with
`0x0` throughout including historical flags. On other hosts retain a working
kernel throttle counter or event record and thermal samples from the Linux
kernel log or host telemetry. Treat an unavailable source, data gap or
unexpected reboot as an evidence gap until verified.

Derive peak used RAM in MiB from `MemTotal - MemAvailable` and peak used swap
from `SwapTotal - SwapFree` in `/proc/meminfo`. Record minimum available RAM,
swap-in and swap-out activity, and any OOM events. Use `iostat -dx -y 5` or
equivalent per-device counters on the backing devices to retain read/write
MiB and p95 utilization, avoiding double-counted partitions. Use the highest
device p95 for `diskP95UtilizationPercent`. Sample
`df -Pk` and `df -Pi` on the runner workspace, temp and Docker root and
record the minima across those filesystems. Compare the before/after Docker
inventory by run ownership, including anonymous volume IDs from run-owned
mounts or Docker events. Confirm zero new owned volumes, bridge networks,
images or containers and account for any shared base-image cache. Record
filesystem and I/O errors from the kernel log over the same interval.

Store the raw originals in an access-controlled evidence archive with a digest
ledger. Keep sanitized summaries and opaque evidence references in the manifest.
Remove machine identifiers, local account paths, network addresses, tokens and
credentials before sharing. Archive promptly and preserve failed evidence,
approval and recovery results for decision review.

### Failure triage and continuity

- Record the slot, run and attempt, exact revision, failed phase, expected and
  observed result, supporting artifact/log, classification and disposition.
  Start with workflow creation and routing, then hosted bundle provenance,
  runner preflight, test TRX, publish and image identity, runtime smoke, and
  postflight. Missing or expired evidence stays unqualified.
- A confirmed GitHub-side transient (for example delayed or lost scheduling
  during a documented service incident) can retain the window if evidence
  rules out a runner, workload or isolation fault. Record it as a missed
  first-attempt success in the denominator, with the provider evidence.
  Obtain a bounded diagnostic only after explaining the failure. Keep the
  first failure and resulting retry as distinct records.
- A product or harness failure, unexplained flake, material runtime/catalog/
  toolchain change, loss of telemetry, runner disconnect, unexplained reboot,
  throttle/power flag, storage fault, leak or routing violation breaks
  continuity. Quarantine the runner for host, integrity or isolation faults
  per the runbook. Preserve the interrupted window and its evidence, fix or
  explain the cause, verify a clean readiness diagnostic, and open a new
  window from the next eligible slot. A planned, verified update or reboot
  outside the measured window supplies recovery evidence. Within the measured
  window, apply the material-change rule and retain the earlier window in the
  archive. [Runner recovery](../runbooks/cameraagent-arm64-ci.md#recovery)
- For promotion, require at least five consecutive qualifying first attempts
  in the last five scheduled slots of the accepted window, after its last
  retained transient. A material fix starts a new full 20-run/336-hour window.

## Decision rubric and record

The numeric promotion budgets below are proposed campaign criteria. The
owner confirms and records them with the baseline before measuring. The
runbook already requires zero flakes, throttle or power flags, SQLite
integrity failure, leaked resources, disconnects and unexplained reboots,
stable timing and demonstrated update/reboot recovery. Calculate p50 and p95
by sorting observations and taking rank `ceil(p × n)` (one-based). Report
sample count, maximum and the raw timings as well.
[Promotion runbook](../runbooks/cameraagent-arm64-ci.md#promotion-decision)

| Dimension | Evidence for promoting a bounded subset |
| --- | --- |
| Reliability | At least 20 qualifying first-attempt scheduled successes spanning at least 336 hours, plus the five-slot streak. Require a first-attempt qualified pass rate of at least 95% over **all** expected slots, including attributable provider outages. Require zero unexplained flakes, throttle/power events, corruption, leaks, runner instability and unauthorized assignments, with `x64JobLeakageDetected: false` supported by reconciled history. |
| Queue and capacity | Native queue p95 ≤ 5 minutes and max ≤ 15 minutes, including waits attributable to authorized ARM64 co-tenants. Native duration p95 ≤ 75 minutes leaves 15 minutes before the 90-minute timeout. Workflow wall time p95 ≤ 90 minutes. Require p95 from nominal slot to workflow completion ≤ 18 hours and no spill into the next slot. Compare same-period hosted and x64 queue and execution distributions against a comparable baseline, with sample sizes and attribution for waits over 60 seconds. Require zero contention imposed by the ARM64 lane on hosted or x64 jobs. [Runner history](#runner-history-and-queue-attribution) · [Runner capacity](../runbooks/ci-runner-capacity.md#2-baseline-observed) |
| Resource headroom | Keep at least 10 °C below the host throttle limit, at least 1,536 MiB available RAM, at most 256 MiB used swap and no sustained paging or OOM events. Retain at least 20 GiB and 100,000 free inodes on each runner filesystem throughout. Require p95 utilization ≤ 80% for each backing device and explain any I/O or filesystem error before using the window. |
| Maintenance and recovery | Record the owner, routine and incident effort, updates, credentials, isolation, recovery and decommissioning. Demonstrate safe update/reboot recovery, native readiness and clean teardown on the intended runner configuration. Budget ≤ 2 operator-hours and ≤ 1 unplanned intervention per week. Require at least two independently provisioned eligible native runners, a demonstrated failover with the proposed subset routed to the remaining runner, and evidence that it still meets queue and execution budgets. [Runner runbook](../runbooks/cameraagent-arm64-ci.md#registration) |

Use the manifest's `decision` object as the decision record. Set `outcome`,
`rationale`, `approver`, `approvedAtUtc` and `evidenceReviewRef`. The evidence
reference identifies the reviewed cohort, incident dispositions, native artifact
digests, measured budgets, maintenance costs and recovery proof. For promotion,
record approval at or after the final scheduled slot in the window.

| Outcome | Record and follow-through |
| --- | --- |
| `keep-advisory` | Use `decision-ready` after the complete, stable cohort and evidence review. State why the measured results support staying advisory, for example insufficient redundant capacity or disproportionate maintenance cost. |
| `promote-bounded-subset-required` | Use `decision-ready` only after the promotion rubric passes. Record the target branch, exact required check context, bounded workload steps, eligible runner count and failover evidence in `promotion`. The current native job is one check with a hosted dependency. If the proposed subset is smaller, name which of the Release build, native Unit, publish, catalog, image and VirtualSky smoke steps it contains and identify the check that would report them. Any enforcement rollout requires separate approval and must preserve trusted routing. |
| `extend-campaign` | Use `extension-needed` if evidence is incomplete, failures remain unresolved, the window needs to reset, or more stability data is needed. State the missing prerequisite, named owner and next checkpoint in the rationale. |

Before closing #381, the campaign owner signs the reviewed evidence and
records one of the two final outcomes with the operator. An extension keeps
#381 open. [Issue acceptance][issue] · [September checkpoint][checkpoint]

## Manifest validation

Use the [Draft 2020-12 schema](advisory-campaign-evidence.schema.json) and
[synthetic fixture](examples/advisory-campaign-evidence.example.json).
`scheduledRuns` holds scheduled attempts and push/manual diagnostic rows
with retained native artifact identity, timestamps, routing and observed
ARM64 binary and image identities. Use `incidents` for attempts that ended
before those fields could be verified, routing faults and missing slots.
Correlate incidents to a run and attempt where they exist. Use null for
unavailable measurements or an unobserved check, and zero or false only when
supported by evidence. A quota row requires complete measurements and passed
checks. The campaign hazard flags must include every hazard observed in the run
rows, and `leakedContainerCount` must cover the largest observed per-run leak
count when any run leaked containers. Window evidence can show additional
hazards, including in slots with no run row. Archive interrupted windows
separately from the active cohort.

Use Python 3.11 or later with `jsonschema` installed. From the repository root,
set `MANIFEST` to the ledger or linked fixture path and run the command below.
The `-P` safe-path flag keeps Python from adding the working directory to its
default import path, preventing local `hashlib.py` or `jsonschema.py` files
from shadowing imports while keeping virtual environment packages available.
The validator checks UTC calendar dates and rejects non-finite floats,
non-JSON numeric constants and duplicate object keys. It also checks the quota,
timing, hazard rollups, promotion streak and approval time. Verify GitHub
provenance against the primary evidence before signing.

```bash
python3 -P - docs/arm64-campaign/advisory-campaign-evidence.schema.json "$MANIFEST" <<'PY'
from datetime import datetime, timedelta
import json
import math
from pathlib import Path
import sys

from jsonschema import Draft202012Validator, FormatChecker

def reject_constant(token):
    raise ValueError(f"invalid JSON numeric constant: {token}")

def finite_float(token):
    value = float(token)
    if not math.isfinite(value):
        raise ValueError(f"non-finite JSON float: {token}")
    return value

def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key!r}")
        result[key] = value
    return result

def utc(value):
    if not value.endswith("Z"):
        raise ValueError("expected a UTC timestamp ending in Z")
    timestamp = datetime.fromisoformat(value[:-1] + "+00:00")
    if timestamp.isoformat(timespec="seconds").replace("+00:00", "Z") != value:
        raise ValueError("expected a whole-second UTC timestamp")
    return timestamp

def require(condition, message):
    if not condition:
        raise SystemExit(message)

checker = FormatChecker()

@checker.checks("date-time", raises=ValueError)
def check_utc(value):
    if isinstance(value, str):
        utc(value)
    return True

require("date-time" in checker.checkers, "date-time format checker unavailable")
schema, evidence = (
    json.loads(Path(path).read_text(encoding="utf-8"),
               parse_float=finite_float, parse_constant=reject_constant,
               object_pairs_hook=unique_object)
    for path in sys.argv[1:]
)
Draft202012Validator.check_schema(schema)
Draft202012Validator(schema, format_checker=checker).validate(evidence)

runs = evidence["scheduledRuns"]
keys = {(r["runId"], r["runAttempt"]) for r in runs}
require(len(keys) == len(runs), "duplicate run attempt")
for run in runs:
    created, queued, started, completed = (utc(run[key]) for key in (
        "workflowCreatedAtUtc", "queuedAtUtc", "startedAtUtc", "completedAtUtc"))
    require(created <= queued <= started <= completed, "timestamps out of order")
    require((started - queued).total_seconds() == run["queueWaitSeconds"],
            "native queue wait differs from timestamps")
    require((completed - started).total_seconds() == run["durationSeconds"],
            "native duration differs from timestamps")

for summary_key, run_key in (
    ("thermalThrottlingDetected", "throttled"),
    ("storageCorruptionDetected", "storageCorruptionDetected"),
    ("x64JobLeakageDetected", "x64JobLeakageDetected"),
):
    if any(run[run_key] is True for run in runs):
        require(evidence[summary_key] is True,
                f"{summary_key} omits a hazard observed in a run")
max_leaks = max((run["leakedContainers"] or 0 for run in runs), default=0)
if max_leaks:
    reported_leaks = evidence["leakedContainerCount"]
    require(reported_leaks is not None and reported_leaks >= max_leaks,
            "leakedContainerCount is below the largest observed run count")

qualified = [run for run in runs if run["countsTowardQuota"]]
require(len(qualified) == len({run["runId"] for run in qualified}),
        "duplicate qualifying run ID")
require(len(qualified) == evidence["qualifyingScheduledSuccessCount"],
        "reported quota differs from qualifying rows")
slots = {utc(run["scheduledSlotUtc"]) for run in qualified}
require(len(slots) == len(qualified), "duplicate qualifying slot")
for run in qualified:
    require(utc(run["scheduledSlotUtc"]) <= utc(run["workflowCreatedAtUtc"]),
            "workflow creation precedes its nominal slot")
starts = sorted(utc(run["startedAtUtc"]) for run in qualified)
span = (starts[-1] - starts[0]).total_seconds() / 3600 if starts else 0
require(abs(span - evidence["campaignSpanHours"]) < 1e-9, "reported span differs")
window = evidence["window"]
if window is not None:
    first, last = (utc(window[key]) for key in ("firstSlotUtc", "lastSlotUtc"))
    require(first <= last, "window.firstSlotUtc is later than window.lastSlotUtc")

if evidence["campaignStatus"] == "decision-ready":
    require(span >= 336, "qualifying starts span fewer than 336 hours")
    require(all(
        dt.hour == 6 and dt.minute == 30 and dt.second == dt.microsecond == 0
        for dt in (first, last)), "invalid scheduled window")
    expected = {first + timedelta(days=day) for day in range((last - first).days + 1)}
    missed = [utc(row["scheduledSlotUtc"]) for row in evidence["incidents"]]
    require(len(set(missed)) == len(missed) and slots.isdisjoint(missed) and
            slots.union(missed) == expected, "scheduled slot ledger is incomplete")
    decision = evidence["decision"]
    if decision["outcome"] == "promote-bounded-subset-required":
        trailing = {last - timedelta(days=day) for day in range(5)}
        require(trailing.issubset(slots),
                "promotion requires qualifying runs in the last five scheduled slots")
        require(utc(decision["approvedAtUtc"]) >= last,
                "promotion approval precedes the last scheduled slot")
print("Manifest structure, quota, timing, hazard, and decision checks passed")
PY
```

Before signing, independently compare the manifest with the paginated Actions
inventory, exact-SHA artifacts and supplemental measurements. Verify every
counted first attempt, attribute every missed slot, and check that each
reported absence of throttle, corruption, leaks and routing violations is
supported across the full window. Record the recomputed pass rate and
percentiles, the maintenance and redundancy evidence and the sign-off in
the decision review reference.

[issue]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/381
[checkpoint]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/381#issuecomment-5704103438
[triage]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/381#issuecomment-6298540326
[issue333]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/333
[issue1964]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964
[issue1974]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974
[issue1166]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166
[issue1170]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1170
[issue1171]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171
[pr382]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/382
[pr495]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/495
[pr496]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/496
[pr497]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/497
[pr498]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/498
[pr2274]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2274
[baseline-run]: https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/33281814128
[latest-run]: https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/46497064212
[source]: https://github.com/HualapaiValley/HVO.SkyMonitor/tree/0621d67232443cc6d44d1a69a6e075f2128a948f
[workflow]: ../../.github/workflows/cameraagent-arm64.yml
[dev-workflow]: ../../.github/workflows/development-v1.yml
[full-workflow]: ../../.github/workflows/ci.yml
[pi5-workflow]: ../../.github/workflows/performance-pi5.yml
[prerelease-workflow]: ../../.github/workflows/prerelease.yml
[release-workflow]: ../../.github/workflows/release.yml
[harness]: ../../scripts/test:cameraagent-arm64-ci
[restore]: ../../scripts/test:cameraagent-arm64-restore
[hosted-tests]: ../../scripts/test:openngc-contracts
[smoke]: ../../scripts/lib/cameraagent_arm64_smoke.py
[catalog-spec]: ../../src/HVO.SkyMonitor.Catalog.Sqlite/ApprovedCatalogSpecifications.json
[sdk]: ../../global.json
