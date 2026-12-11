# Priority 1 Epic #1964 Wave 4 exact-release Silo qualification

**Planning only.** #1974, #2126, #1975 and #1964 remain **OPEN** pending execution
on the build and targets approved by Roy under Decisions 1 and 2. **#1976 is
ON HOLD and outside this protocol.** This handoff authorizes documentation and
synthetic validation only. In the epic’s sequence, #1974 and #2126 are Wave 4
hardware qualification and #1975 is its dependent Wave 5 adoption gate.
The initial Wave 4 qualification baseline was `v0.10.0-beta.1`.
[Epic scope and sequencing](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964)

## Decision gates

| Gate | Required record before proceeding |
| --- | --- |
| **Decision 1 — disposable targets and power interruption** | Roy approves the exact non-production ARM64 NVMe target and the disposable ext4/NVMe power-cut device, physical cut method, named physical operator and UTC window. Bind the amd64 rig, daemons, mount identities, fixture profiles, archive/controller and independent witness/backup storage to the lab allocation. Keep real identities and credentials in the private evidence store. |
| **Decision 2 — pinned build** | For qualification and disposable rehearsal, record Roy's approved `development/v1` SHA and verify the full local asset set and image digests. An attested beta uses its own release approval, exact tag, source commit, published assets and GitHub attestations. |
| **Canary rehearsal and site** | The installed disposable rehearsal requires its own lab authorization and accepted #1974 and #2126 results on the same pinned build. Site cutover uses a separately approved attested release. Roy signs the exact site, host, daemon, camera, operator, UTC window and containment/recovery plan. Atlas executes the approved handoff. Roy records the site result after observation and independent recovery verification. |

Before starting, record the approved interruption, observation duration,
recovery time and workspace, physical reserves, thermal/NVMe limits, archive
route/capacity, and stop authority. Verify the local daemon and backing filesystem
identity before any host operation. An unknown target or writer, missing
authorization, unavailable dependency, or unobservable boundary blocks the run.
After a failure or cancellation, preserve receipts and data, fence the affected
writer and reconcile admission and ownership before retrying.
[Qualification decisions](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974#issuecomment-7309357694)
· [Power-cut hold](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126#issuecomment-7309650110)
· [Canary gates](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975#issuecomment-7309358803)

## Verify the exact release

The commands and pins below were checked against `development/v1` at
`7f88927b2bc1f53e05d141be351f6b955a58ae9a` and the issue discussions read on
2026-12-02 UTC. Run the populated campaign after #1972, #1973, #1300 and
#2183 and the #2180 test cleanup. Confirm the #1968 standalone integration
before the cut trials and the #2176 fresh installer before the rehearsal.
Use the pinned tooling or a reviewed revision that preserves its checks.
Record its SHA separately from the release source SHA.
Use native Linux `linux/amd64` and `linux/arm64`, with local ext4 and ARM64 NVMe.
Record hardware, filesystem and mount settings, Docker version, image IDs,
catalog digests, limits and reserve math. The installer supplies the clean
`cameraagent-silo-state-v1` instance, first-boot admission hold and versioned
Silo storage. Verify its binding, scoped writer, read-only Silo root, internal
Silo network, zero published Silo ports and `MINIO_FS_OSYNC=on`.
[Install contract](../hvo-install-contract.md#cameraagent-state-contract-baseline)
· [Compose](../../src/HVO.SkyMonitor.Deployment.Cli/ComposeDeployment.cs)
· [Silo runtime profile](../../src/HVO.SkyMonitor.Deployment.Cli/SiloRuntime.cs)

For the approved development build, follow the
[pinned development commit trials](../runbooks/cameraagent-silo-runtime.md#pinned-development-commit-trials).
Use `--commit "$RELEASE_COMMIT"` wherever the commands below select a beta
tag. Verify the transferred assets against the checksum-list digest retained
by the trusted builder.

For an attested beta, set `RELEASE_TAG` and `RELEASE_COMMIT` from Roy’s
release decision and `RELEASE_DIR` to a new private directory. Wave 4 accepts
`v0.10.0-beta.N` with a positive integer `N` and no leading zeros. Run the block in Bash. Retain the
checksum and attestation transcripts outside the asset directory, with the
SHA-256 of `SHA256SUMS`. Recheck hashes after transfer to each rig. The two
installers, OCI archives, catalog assets and `release.json` come from this same
release. Transfer the attested manifest set intact.
[Release trust contract](../hvo-install-contract.md#4-release-assets)
· [Release verification](../runbooks/releases.md#checking-a-release)

```bash
(
  set -euo pipefail
  umask 077
  repo=HualapaiValley/HVO.SkyMonitor
  tag=${RELEASE_TAG:?set the approved Wave 4 tag}
  [[ $tag =~ ^v0\.10\.0-beta\.[1-9][0-9]*$ ]]
  silo=sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329
  [[ ${RELEASE_COMMIT:?set the approved source SHA} =~ ^[0-9a-f]{40}$ ]]
  mkdir -m 0700 -- "${RELEASE_DIR:?set a new release directory}"
  gh release download "$tag" --repo "$repo" --dir "$RELEASE_DIR"
  cd -- "$RELEASE_DIR"
  [[ -f SHA256SUMS && ! -L SHA256SUMS ]]
  [[ $(tail -c 1 SHA256SUMS | od -An -tu1 | tr -d '[:space:]') == 10 ]]
  declare -A listed=()
  checksum_row='^[0-9a-f]{64}  ([A-Za-z0-9][A-Za-z0-9._-]{0,200})$'
  while IFS= read -r row; do
    [[ $row =~ $checksum_row ]]
    asset=${BASH_REMATCH[1]}
    [[ $asset != SHA256SUMS && -z ${listed[$asset]+present} ]]
    [[ -f $asset && ! -L $asset ]]
    listed[$asset]=1
  done < SHA256SUMS
  shopt -s dotglob nullglob
  for asset in *; do
    [[ $asset == SHA256SUMS || -n ${listed[$asset]+present} ]]
  done
  [[ -n ${listed[release.json]+present} && -n ${listed[hvo-sky-install-linux-x64]+present} ]]
  [[ -n ${listed[hvo-sky-install-linux-arm64]+present} ]]
  sha256sum --check --strict SHA256SUMS
  attest=(--repo "$repo" --cert-identity "https://github.com/$repo/.github/workflows/release.yml@refs/tags/$tag"
    --source-ref "refs/tags/$tag" --source-digest "$RELEASE_COMMIT" --deny-self-hosted-runners)
  for asset in SHA256SUMS "${!listed[@]}"; do
    gh attestation verify "./$asset" "${attest[@]}"
  done
  image_digest=$(jq -er --arg tag "$tag" --arg commit "$RELEASE_COMMIT" --arg silo "$silo" '
    select(.version == ($tag | ltrimstr("v")) and .tag == $tag and .prerelease == true and .commit == $commit
      and (.stateContracts.cameraAgent | type) == "object"
      and .images.silo.repository == "docker.io/pgsty/silo" and .images.silo.digest == $silo
      and .images.cameraAgent.repository == "ghcr.io/hualapaivalley/skymonitor-cameraagent")
    | .images.cameraAgent.digest | select(test("^sha256:[0-9a-f]{64}$"))
  ' release.json) || {
    printf '%s\n' 'Release manifest does not match the approved identity.' >&2
    exit 1
  }
  gh attestation verify "oci://ghcr.io/hualapaivalley/skymonitor-cameraagent@$image_digest" \
    --bundle-from-oci "${attest[@]}"
  sha256sum SHA256SUMS
)
```

To produce the Decision 2 evidence record from the downloaded assets, run
`verify:wave4-release-assets` with the same tag and owner-approved source SHA.
Set `RELEASE_EVIDENCE_PATH` to the bundle-relative path of the receipt and keep
`RELEASE_RECEIPT` outside the asset directory under an owner-only parent.

```bash
./scripts/verify:wave4-release-assets --release-dir "$RELEASE_DIR" --release-tag "$RELEASE_TAG" \
  --release-commit "$RELEASE_COMMIT" --owner-release-cut-ref "$RELEASE_APPROVAL_REF" \
  --verification-evidence "$RELEASE_EVIDENCE_PATH" --output "$RELEASE_RECEIPT"
```

The release verifier, installed qualifier, restore driver and power-loss packager
also accept `--release VERSION-OR-TAG` or `--release-version VERSION`. Omitting
the selector retains the initial baseline for these commands. For
`aggregate` and `export-populated`, omission uses the common release in the
native reports. Supply the approved tag explicitly for installed campaigns.

Match the manifest’s Silo platform and config digests to the platform actually
installed. In the installed CameraAgent image, verify the
`io.hvo.skymonitor.state-contract` label equals `cameraagent-silo-state-v1`.
`release.json` carries the per-store schema inventory. The stock image is
`docker.io/pgsty/silo` at index
`sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329`.
Its manifest children are
`sha256:6f48a60830eb101e19f955124914554d73c4a4721396d3d13d61634e1396eadf`
for amd64 and
`sha256:dad2a4bc279f9095d9835398dda266abd4f2f7486d0cb66a071951f1e4a6791d`
for ARM64. Stop on any release, checksum, attestation or runtime mismatch.
[Source image pin](../../src/HVO.SkyMonitor.Deployment.Cli/SiloImagePin.cs)

## Track 1 — #1974 populated native qualification

Phase 1 recorded an amd64 stock `scripts/qualify:silo-runtime` **PASS** (12/12,
22.27 s) and local-build CameraAgent smoke/harness results. The #381 ARM64
runtime/thermal/isolation evidence is a comparison baseline. Phase 2 needs
fresh exact-release evidence. The stock runtime check covers process recovery,
versioned reads and retained-volume replacement. Closure requires the populated
installed campaigns and supplemental evidence below.
[Phase 1 amd64 checkpoint](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974#issuecomment-7313874263)
· [ARM64 comparison and diagnosis](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974#issuecomment-7309596021)
· [Stock qualifier](../../scripts/qualify:silo-runtime)

On **each** architecture, run the `local` and `archive` commands once with
`Mono16` and once with `BayerRggb16`. Each starts from a new instance ID, empty
State and Silo, and paused admission. Use distinct, accepted centered VirtualSky
fixtures (`cameraagent-centered-exposure-v1`, every interval `00:00:20`). Set
`CAMERA_FIXTURE`, the `SENSOR` label (`mono` or `bayer`) and, for the archive
run, its fresh profile before each invocation. `QUAL_PARENT` is a canonical
owner-only ext4 parent, `EVIDENCE_PARENT` is a private separate evidence parent,
and `DOCKER_SOCKET` is the verified local Unix socket. The stock probe uses a
fresh root on ext4 with at least 2 GiB free. Schedule its explicit host-wide
sync cost on the disposable rig.
[Exact-release trials](../runbooks/cameraagent-silo-runtime.md#exact-release-trials)

Campaigns and `--phase arm` stage a fixture with `SolarDriven` lighting, an
advancing sky, solar-system disk rendering disabled, and a background of 2
electrons per second. The qualifier sets scheduled and pipeline default
exposures to 250 ms and gains to zero. It sets `exposureControl` and
`gainControl` to `Disabled` so those fixed settings are used throughout the
day. `cameraFixtureSha256` hashes the staged fixture file.

```bash
./scripts/qualify:silo-runtime --docker-socket "$DOCKER_SOCKET" \
  --root "$QUAL_PARENT/stock-runtime" --samples 20
./scripts/qualify:cameraagent-silo --docker-socket "$DOCKER_SOCKET" --release-dir "$RELEASE_DIR" \
  --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --replacement-restore \
  --root "$QUAL_PARENT/$SENSOR-local" --output "$EVIDENCE_PARENT/$SENSOR-local"
./scripts/qualify:cameraagent-silo --docker-socket "$DOCKER_SOCKET" --release-dir "$RELEASE_DIR" \
  --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --archive-profile "$ARCHIVE_PROFILE" --same-route-tcp \
  --root "$QUAL_PARENT/$SENSOR-archive" --output "$EVIDENCE_PARENT/$SENSOR-archive"
```

The qualifier’s archive profile names a separate, pinned, empty versioned stock
Silo and a scoped HTTPS reader. Follow the `source.json` / `replication-ready`
and `disconnect-request` / `disconnected` / `reconnect-request` / `reconnected`
handshakes. Enforce one-way replication with both delete options disabled.
Witness CameraAgent cold startup with the configured archive unreachable, local
capture and exact-byte local playback, and the degraded archive indication.
After reconnect, verify archive receipts, exact dependency closure and zero
remaining backlog while capture continues. The qualifier’s `--same-route-tcp`
option runs `iperf3 --reverse --time 15 --json` from CameraAgent's network
namespace against the archive profile's endpoint address within the
qualification window. Run the server on the archive endpoint with the same
network path as HTTPS. Retain the qualifier’s TCP evidence. Archive
credentials, control directories and topology stay in private storage.
[Archive setup and flags](../runbooks/cameraagent-silo-runtime.md#provision-one-way-replication)
· [Campaign control](../../scripts/lib/cameraagent_silo_qualification.py)

Bind the seven-day UTC reference `fixture.jsonl` (30,240 slots per camera at
20 s) to observed admissions/publications and the fixture hash for each run.
Use representative pixels, mixed raw/preview/science roles and shared
dependencies. Verify durable raw identity and digest through retry, holds on
active window/restore dependencies, and exact single, stack and late-layer
reopening with the correct Current Sky and Archive revision. Compare decoded
mono/Bayer previews against known channel and geometry values. Record day,
twilight and night selection, lossless science copies, compressed previews
and explicit policy expiry after holds release. Retain a reconciliation list
of open pipeline cases. Count only committed captures.
[Centered pipeline #1918](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1918)
· [Pipeline qualification #1928](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1928)
· [Silo storage policy #1300](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1300)

Measure **each** hour/day/week restore and replica catch-up while admissions and
publications are active. Repeat with a representative overlapping selection if
the driver reports `insufficient-overlap`. Run the Restore API driver against a
populated, isolated archive-enabled CameraAgent that stays available for the
driver and its restart drill. The native qualifier runs its own probes and
cleans up the instance it creates. Use a separately retained disposable trial
instance for the driver and record its matching release and fixture identities.

Set `BASE_URL` to the approved HTTPS origin and `OWNER_HEADERS` to a `0600`
file containing the read-write owner API key as an `Authorization: Bearer …`
header. Set `RESTORE_TO_UTC` to the exclusive end of the frozen history. For
each window, build `EXPECTED_RESTORE_ITEMS` as a `0600` JSON file from the
independently retained publication and copy records. Its `hour`, `day`, and
`week` arrays contain `{input, bytes, version}` rows in the Restore API shape.
Exercise a mixed-role selection larger than the configured cache. Include
archive-backed bytes that need fetching for each throughput measurement.

```bash
./scripts/run:wave4-restore-campaign --base-url "$BASE_URL" --release-tag "$RELEASE_TAG" \
  --owner-headers "$OWNER_HEADERS" --output "$EVIDENCE_PARENT/$SENSOR-restore" \
  --to-utc "$RESTORE_TO_UTC" --expected-items "$EXPECTED_RESTORE_ITEMS" \
  --same-route-tcp-mbps "$TCP_MBPS" --telemetry-command "$TELEMETRY_COMMAND" \
  --restart-after-batch 1 --restart-command "$RESTART_COMMAND" \
  --interrupt-batch-command "$INTERRUPT_COMMAND" --lease-expiry-command "$LEASE_COMMAND"
./scripts/verify:wave4-silo-evidence \
  --manifest "$EVIDENCE_PARENT/$SENSOR-restore/restore-campaign.json"
```

Use the same-route TCP result for `TCP_MBPS`. The command hooks receive JSON on
stdin and emit the observations described in `run:wave4-restore-campaign --help`.
Choose a restart batch with another page remaining, arm the interruption on the
disposable writer, and witness a pin across expiry while the file stream is
open. Have the telemetry hook record physical cache and staging peaks and actual
overlap with admissions, publications and replica catch-up for each window.
Retain `restore-campaign-evidence.json` and its hashed page checkpoints alongside
the driver manifest. A passing driver run produces a blocked Track 1 manifest
until the wider qualification is complete. The driver records the selected tag.
Match the target installation to the Decision 2 receipt before running it.
For a pinned commit, pass that receipt with `--release-proof "$BUILD_RECEIPT"`.
Supply `--telemetry-command` and have it and any other restore hook report the
observed `sourceCommit`, `cameraAgentImageDigest`, `stockSiloIndexDigest` and
`checksumsSha256` in its JSON reply. The input's `releaseIdentity` records the
expected values for comparison.
Keep this bundle as supplemental evidence beside the native `report.json`
inputs to `aggregate`.
[Restore API and cursor contract](../runbooks/cameraagent-silo-runtime.md#restore-through-the-instance-cache)

On each architecture, use an authorized dedicated capped ext4 mount as
`CAP_PARENT` and the approved filler bound in `FILL_MIB`. Use the appropriate
fresh archive profile and its request/observed handshake for each archive
fault. Verify committed capture continuity, expected last-copy expiry, pinned
dependency survival and the correct history/display/restore states across
restart, simultaneous local/remote faults and retry. Measure allocated bytes
after version and trash cleanup and capture recovery when capacity returns.

```bash
./scripts/qualify:cameraagent-silo --docker-socket "$DOCKER_SOCKET" --release-dir "$RELEASE_DIR" \
  --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --pressure disabled --max-fill-mib "$FILL_MIB" \
  --root "$CAP_PARENT/disabled" --output "$EVIDENCE_PARENT/pressure-disabled"
./scripts/qualify:cameraagent-silo --docker-socket "$DOCKER_SOCKET" --release-dir "$RELEASE_DIR" \
  --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --archive-profile "$UNREACHABLE_PROFILE" \
  --pressure unreachable --max-fill-mib "$FILL_MIB" \
  --root "$CAP_PARENT/unreachable" --output "$EVIDENCE_PARENT/pressure-unreachable"
./scripts/qualify:cameraagent-silo --docker-socket "$DOCKER_SOCKET" --release-dir "$RELEASE_DIR" \
  --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --archive-profile "$FULL_PROFILE" \
  --pressure full --max-fill-mib "$FILL_MIB" \
  --root "$CAP_PARENT/full" --output "$EVIDENCE_PARENT/pressure-full"
```

Prove a fenced switchover and single-writer restart, Silo process failure and
retained-volume replacement, and a bad local binding with `/alive` 200,
`/health` 503 and zero new admissions until repaired. The same-daemon
`--replacement-restore` drill supplies one boundary check. Supplement it with
catalog-loss, primary-loss and recovery on an **independent** replacement host
with empty new-layout storage. Use the verified release installer on the
indicated source/target, the sealed backup pair, independently retained receipt
hash, verified target daemon and shared off-device generation witness.

On the source, inspect the plan, then seal the backup.

```bash
"$INSTALLER" cameraagent backup --instance-id "$ID" --product-root "$SOURCE_PRODUCT" --plan
```

```bash
"$INSTALLER" cameraagent backup --instance-id "$ID" --product-root "$SOURCE_PRODUCT" --json
```

On the replacement, after transfer of the sealed backup pair and verification of target identity, stage it held.

```bash
"$INSTALLER" cameraagent silo-verify-backup --instance-id "$ID" --product-root "$TARGET_PRODUCT" \
  --backup "$BACKUP_NAME" --receipt-sha256 "$RECEIPT_SHA256" --json
"$INSTALLER" cameraagent silo-stage-recovery --instance-id "$ID" --product-root "$TARGET_PRODUCT" \
  --backup "$BACKUP_NAME" --receipt-sha256 "$RECEIPT_SHA256" --target-daemon-id "$TARGET_DAEMON_ID" --json
```

On the source, retire its writer and transfer the retirement record and its independently retained digest.

```bash
"$INSTALLER" cameraagent silo-retire-primary --instance-id "$ID" --product-root "$SOURCE_PRODUCT" \
  --backup "$BACKUP_NAME" --receipt-sha256 "$RECEIPT_SHA256" --target-daemon-id "$TARGET_DAEMON_ID" \
  --witness-directory "$SOURCE_WITNESS" --json
```

On the replacement, verify `resume-ready`, cutoffs and samples before the separate first resume.

```bash
"$INSTALLER" cameraagent silo-activate-recovery --instance-id "$ID" --product-root "$TARGET_PRODUCT" \
  --backup "$BACKUP_NAME" --receipt-sha256 "$RECEIPT_SHA256" --target-daemon-id "$TARGET_DAEMON_ID" \
  --retirement-directory "$RETIREMENT" --retirement-sha256 "$RETIREMENT_SHA256" \
  --witness-directory "$TARGET_WITNESS" --json
"$INSTALLER" cameraagent silo-verify --instance-id "$ID" --product-root "$TARGET_PRODUCT" --json
```

```bash
"$INSTALLER" cameraagent first-resume --instance-id "$ID" --product-root "$TARGET_PRODUCT"
```

For archive-enabled takeover and total-loss flags, use the archive recovery
procedure. Record the proved admission and complete-publication cutoffs, gaps,
authority generation, role transfer and verification times, peak workspace and
the replacement’s new exact capture. Use Track 2’s `group-commit` cut evidence
for the acknowledged-publication physical fault required by #1974. Confirm it
matches the qualified release, filesystem and durability configuration.
[Replacement host and archive recovery](../runbooks/cameraagent-silo-runtime.md#retire-the-writer-and-activate-the-replacement)
· [Total primary loss](../runbooks/cameraagent-silo-runtime.md#recover-after-total-primary-loss)

Apply the agreed [§10.3 budgets](../planning/cameraagent-silo-cutover.md#103-proposed-budget-targets)
and these campaign gates to the least favorable supported run per architecture.

| Measurement | Pass threshold |
| --- | --- |
| Capture under load | 20 s cadence and at least 30,240 committed captures for each sensor/profile. Zero storage-attributed missed admissions. Group-ready-to-visible p95 ≤ 5 s and p99 ≤ 10 s. Record capture-admission p95/p99 and centered stage timing separately. |
| Restore and replica | Each concurrent archive hour/day/week window ≥ 655 Mb/s and ≥ 70% of same-route TCP. Verified nominal receipt lag p99 ≤ 300 s. After reconnect, verified reachable with zero backlog within the qualifier’s 300 s catch-up budget. |
| Pressure and capacity | Each of disabled/unreachable/full fills into the reported soft band above the hard admission floor and reclaims ≥ 95% of unique eligible allocated bytes in 600 s. Require zero missed admissions through warmup, filler allocation, physical trash drain, exact pinned reads and `All`/`Display` expiry verification, and a new admission after filler removal. Then restart installed CameraAgent and Silo in the soft band, verify readiness and a fresh publication, and confirm the persisted reclaim ledger survives. On the same ext4 filesystem, confirm HTTP `503`, the Operations disk-pressure hold, and zero admissions below the hard floor. Verify the hold persists above the hard floor until the release floor is reached, then verify healthy storage and resumed admissions. Record the restart and deliberate hold in separate windows. Reclaim-pending ≤ min(5% of Silo capacity, 1 h of capture). Steady spool p99 ≤ 2, spool capacity ≥ 2 h, drain ≤ max(60 s, 0.1 × outage). Free bytes cover the installer’s max(10 GiB, 5%) Silo floor and the applicable spool, reclaim, 24 h catalog/journal, cache and capture reserves. |
| Recovery and handoff | Startup ≤ 60 s, Silo replacement ≤ 10 s, catalog-loss and primary local/archive recovery to `resume-ready` ≤ 30 min for the reference week. Seal local-only backup at least every 24 h. Automated interruption ≤ 300 s, drain ≤ 120 s, held readiness ≤ 120 s, resume ≤ 15 s, attended interruption ≤ 1,800 s. Report full payload transfer and exact-role read time separately. |
| Integrity and isolation | Exact checksums and identities, no loss of acknowledged data within the claimed cutoff, correct policy expiry, semantic failure detected, one writer and verified independent recovery. Record observed resource, temperature, NVMe and headroom margins against the approved caps. |

Measure local PUT/GET, ingest, remote restore, same-route TCP, and stock
compression on/off with comparable representative data. Report bytes, rates,
limits and bottleneck against the epic POC and Phase 1 baselines. Retain
`events.jsonl`, `fixture.jsonl`, `report.json` and `report.md` plus supplemental
release-format reports and source receipts. Feed their absolute paths (including
Track 2 verification reports for shared coverage) to `RELEASE_REPORTS`.

```bash
./scripts/qualify:cameraagent-silo aggregate --release-tag "$RELEASE_TAG" --output "$EVIDENCE_PARENT/aggregate" "${RELEASE_REPORTS[@]}"
```

An aggregate missing a case, budget observation, architecture or sensor/profile
is incomplete. Include the adoption decision before site work and the open
pipeline reconciliation cases. [#1974 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974)

For the adoption dossier, prepare the release and populated-track JSON objects
and stage sanitized files in `SANITIZED_ARTIFACTS`, outside the fresh bundle
directory. Include the restore report and checkpoints with the other Track 1
proofs. References in the track JSON use their final `artifacts/` paths. Pass
`--power-loss` with the power-loss track JSON when bundling both tracks.

```bash
./scripts/package:wave4-silo-evidence --release "$RELEASE_EVIDENCE_JSON" \
  --populated "$POPULATED_TRACK_JSON" --artifacts-dir "$SANITIZED_ARTIFACTS" \
  --output "$BUNDLE"
./scripts/verify:wave4-silo-evidence --manifest "$BUNDLE/manifest.json"
./scripts/report:wave4-silo-adoption --bundle-dir "$BUNDLE" \
  --baseline "$BASELINE_BUDGET_JSON" --open-cases "$OPEN_CASES_JSON" \
  --output-md "$ADOPTION_MD" --output-json "$ADOPTION_JSON"
```

Write the dossier outside the bundle. The report records blockers and budget
comparisons for the reviewer and Roy's adoption decision.

## Track 2 — #2126 four physical power-loss windows

Before arming, verify Decision 1 against `ownerAuthorizationRef`, the disposable
non-production `deviceId`, `cutMethod` and `cutMethodDetail`, named
`physicalOperator` and UTC authorization interval. Use the authorized physical
method from `ac-cord-unplug`, `pdu-relay-cut`, `dc-supply-switch`, `ups-output-cut`,
`breaker-trip` or `poe-port-power-cut`. Describe the exact physical actuator and
procedure in `cutMethodDetail`. Bind the authorized recovery time limit and exact
installed release to the device used for all four windows. Software reboot,
shutdown, container termination and simulated witnesses invalidate a physical
trial. Use the reviewed qualifier with the two-second latest-checkpoint rule.
It validates 64-character raw-admission SHA-256 hex and normalizes it to
lowercase for comparison. Record the tool SHA and fix lineage.
[#2126 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126)
· [Verifier correction](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126#issuecomment-7314405335)
· [Runbook](../runbooks/cameraagent-silo-runtime.md#abrupt-power-loss-evidence)

Use the same selector for arm and verify. For a pinned commit, the sheet records
the receipt's release object, with `verificationEvidence` expressed as a
`{path, sha256}` reference. Each window receipt and JSON proof carries the
pinned commit and digests. Record the same commit in `identityBefore` and
`identityAfter` alongside the installed runtime digests. The legacy
[`--pre-beta-unattested` mode](../runbooks/cameraagent-silo-runtime.md#pre-beta-unattested-power-loss-qualification)
remains limited to exploratory evidence.

After collecting the four live window receipts and their proof files, package
them with the same selector used for arm and verify.

```bash
./scripts/package:silo-power-loss-evidence --package --release-tag "$RELEASE_TAG" \
  --sheet "$POWER_LOSS_SHEET" --receipts "$POWER_LOSS_RECEIPTS" --output "$POWER_LOSS_BUNDLE"
```

Prepare a fresh root, arm/verify output directories and off-device witness for
each of the four windows. Use an owner-only fresh file on independent durable
storage outside the power domain, with the parent mounted on a different
filesystem from the run root. Alternatively stream `--witness -` without a TTY
to an independent collector that acknowledges only after fsync and retains
the hash chain (`ordinal`, `previous`, `event`, `sha256`). Synchronize the
host and cut recorder to UTC. The named operator uses the approved physical
equipment after confirming the latest durably witnessed boundary. Retain the
independent equipment event and exact UTC cut time.

| `FAULT_WINDOW` | Latest checkpoint evidence |
| --- | --- |
| `admission` | `admission` in `boundaries` and a centered acquisition attempt in `dispatched` state. |
| `staging` | Staged group neither visible nor abandoned, with neither unresolved object PUT nor in-flight journal commit. |
| `object-write` | `manifest_put_unresolved_unix_ms` or a member `put_unresolved_unix_ms` set, with the group at the object-write boundary. |
| `group-commit` | Matching `journal_pending` row with `attempt_in_flight=1`. |

```bash
./scripts/qualify:cameraagent-silo --docker-socket "$DOCKER_SOCKET" --release-dir "$RELEASE_DIR" \
  --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --phase arm --fault-window "$FAULT_WINDOW" \
  --witness "$EXTERNAL_WITNESS" --root "$QUAL_PARENT/$FAULT_WINDOW" \
  --output "$EVIDENCE_PARENT/$FAULT_WINDOW-arm" --max-seconds 1800
```

After restoring power to the same device, preserve the run root, containers,
journal and witness. Confirm the changed `/proc/sys/kernel/random/boot_id` and
matching release checksum list, CameraAgent image ID and Silo pin. Confirm
`MINIO_FS_OSYNC=on` in the original and recovered Silo runtime and record `on`
in `powerLoss.results.osync`.
Use the original witness (or its verified off-device copy) and the independently
recorded `CUT_UTC`. Run verify once per window, with a fresh output directory.

```bash
./scripts/qualify:cameraagent-silo --docker-socket "$DOCKER_SOCKET" --release-dir "$RELEASE_DIR" \
  --release-tag "$RELEASE_TAG" \
  --phase verify --fault-utc "$CUT_UTC" --witness "$EXTERNAL_WITNESS" \
  --root "$QUAL_PARENT/$FAULT_WINDOW" --output "$EVIDENCE_PARENT/$FAULT_WINDOW-verify" --max-seconds 1800
```

Pass requires all four windows. The latest checkpoint must show the requested
boundary and occur at or before the cut, with an age of at most two seconds.
Use the independent cut time for `cutUtc` and the latest witness checkpoint time
for `checkpointUtc`. Use the bundle’s RFC 3339 UTC format, converting `+00:00` to
`Z` and preserving fractional seconds. Post-cut checkpoints, admission commits
and timestamped publication observations fail verification.

Record `bootIdBefore` and `bootIdAfter` as lowercase UUIDs. In chronological
`cutUtc` order, `bootIdBefore` may be new or equal the immediately preceding
window’s `bootIdAfter` when that boot is still current. Each `bootIdAfter` must
differ from `bootIdBefore` in its window and from every boot ID in earlier
windows.

Verify each externally witnessed admission settles to raw with the same capture
ID, sequence, length and SHA-256. For every acknowledged publication, verify the
exact segment, visible catalog row, manifest and required payload versions by
store/bucket/key/version ID, length and SHA-256. Check catalog consistency and
resume service with a newly committed capture. Account for each unacknowledged
interrupted group as complete and verified, or hidden and uncommitted. Report
the last durable witness and any unwitnessed tail as such. Require zero partial
visibility, silent data/catalog corruption, lost acknowledged captures or hash
mismatches. Record verified bytes, throughput, elapsed cut-to-verification and
recovery workspace against the approved limit and the #1964 baseline. Report
the gap in the baseline where physical recovery has no recorded value. A
timeout or witness gap keeps the affected window from passing.
[Witness boundaries](../../scripts/lib/cameraagent_silo_evidence.py)

## Track 3 — #1975 installed rehearsal and live canary

Use the existing private identity sheet and disposable driver contract. The
driver’s real installed run must satisfy all nine stages. Dry run and simulated
driver outputs are planning evidence. After the lab result passes, obtain the
separate Roy site authorization in [Decision gates](#decision-gates). Apply the
site sequence with the approved installer account and keep a site evidence sheet
separate from the lab. Use the selected Silo-only `cameraagent-silo-state-v1`
release, new UUID, empty history and separate backup custody. Verify HYG 4.4 and
all configured catalog pins. [Canary runbook and identity sheet](../runbooks/cameraagent-silo-canary-cutover.md#private-identity-sheet)

For the approved lab build, set `RELEASE` to its full commit SHA. Match the
sheet and every driver's observation to the populated and power-loss tracks
and the Decision 2 receipt. For a beta rehearsal, set `RELEASE` to the approved
version or tag and match `releaseProof.tag`. Dry run and simulation produce
blocked synthetic manifests for either selector.

```bash
./scripts/rehearse:cameraagent-silo-canary --release "$RELEASE" --sheet "$LAB_SHEET" --dry-run --output "$LAB_PLAN"
./scripts/rehearse:cameraagent-silo-canary --release "$RELEASE" --sheet "$LAB_SHEET" --simulate --output "$LAB_SIMULATION"
./scripts/rehearse:cameraagent-silo-canary --release "$RELEASE" --sheet "$LAB_SHEET" --driver "$LAB_DRIVER" --output "$LAB_REHEARSAL"
```

Run the following on only the authorized target. The lab driver performs the
equivalent steps and records their evidence. Quiesce, stop and disable the
obsolete writer and all of its restart paths. Prove device release with
`fuser -v "$CAMERA_DEVICE"` or `lsof -- "$CAMERA_DEVICE"`. The approved
host restart must change the kernel boot ID and leave zero writers and camera
holders. The old owner stays fenced. Use the fresh install’s private answers
and extracted release catalog. Set `productRoot` in `$ANSWERS` to `$PRODUCT` or
verify that host policy resolves to that same root. Inspect the plan before
applying it and allocate the sole camera mapping to the held candidate.

```bash
"$INSTALLER" cameraagent install --answers "$ANSWERS" --release "$RELEASE_DIR" \
  --catalog-bundle "$CATALOG" --plan
```

Apply the approved plan, then check held readiness.

```bash
"$INSTALLER" cameraagent install --answers "$ANSWERS" --release "$RELEASE_DIR" \
  --catalog-bundle "$CATALOG"
"$INSTALLER" status --instance-id "$NEW_ID" --product-root "$PRODUCT" --json
"$INSTALLER" cameraagent silo-verify --instance-id "$NEW_ID" --product-root "$PRODUCT" --json
curl --fail-with-body --silent --show-error "$BASE_URL/alive"
curl --fail-with-body --silent --show-error "$BASE_URL/health"
curl --fail-with-body --silent --show-error --header "@$OWNER_HEADERS" "$BASE_URL/api/v1/operations/silo/status"
curl --silent --show-error --output /dev/null --write-out '%{http_code}\n' "$BASE_URL/api/v1/operations/silo/status"
```

Verify the installed rig, camera, endpoint, principal, catalogs and binding in
the UI and authenticated API. Confirm first-boot admission held, zero durable
admissions, an empty Archive gallery and held expiry. The anonymous operation
must be refused (401/403). Confirm healthy local publication and the expected
archive state in Operations alongside process liveness.

1. **Abort before resume.** Fault only the held candidate. If the journal,
   spool and publication evidence all prove zero admissions, fix forward on
   the selected release, then reverify held readiness. Unknown or positive admission
   requires preservation and new-layout recovery under fence.
2. **First admission fault.** Arm the independent latch before explicitly
   resuming the sole writer. Fault the candidate immediately after the first
   durable admission, before a second. Preserve the first receipt and all
   admitted new-layout data, then recover held. An HTTP 500 from the lifecycle
   pause can follow a committed `pause_requested`. Reconcile the original
   operation and expected pause version under fence before resuming through
   its current owner. The recovery path stays on the new layout throughout.
   [Pause reconciliation](../runbooks/cameraagent-silo-canary-cutover.md#disposable-host-and-authorized-site-sequence)
3. **Observe and sign off.** Verify the recovered and a distinct new exposure,
   Current Sky provenance, new history, an exact-version restore and the
   separate-daemon read of a sealed backup. Require a single active writer,
   measured cadence, zero central requests, correct archive state (disabled or
   verified reachable), positive physical headroom at or above the approved
   floor and interruption within the approved limit (maximum 1,800 s). Keep
   destructive expiry held through the agreed observation interval and
   independent new-layout recovery validation. Record the active owner,
   retention start UTC and Roy’s accept/hold decision. A failed check fences the
   unsafe step and preserves all admitted new data.

```bash
"$INSTALLER" cameraagent first-resume --instance-id "$NEW_ID" --product-root "$PRODUCT"
```

Issue #1975 needs both observed installed lab and live site results. Keep the
lab-only stage `identify-disposable` distinct from the site identity/approval
check. [#1975 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975)

## Evidence bundle

Use the [Draft 2020-12 schema](wave4-silo-qualification-evidence.schema.json)
and the [blocked synthetic example](examples/wave4-silo-qualification-evidence.example.json).
The manifest’s containing directory is the bundle root. Keep live bundles
owner-only and validate a quiescent directory. List each other regular file,
including nested files, by relative path and lowercase SHA-256 in `artifacts`.
Use canonical relative paths with ASCII letters, digits, underscores, dashes
and periods. Keep a
trusted copy of the schema outside the bundle. Use a private evidence store for
credentials, device/site identities, authorization records, and protected
backup/witness originals. Inventory sanitized copies or receipt summaries with
private record references and independently retained hashes.

Declare one or more tracks (`populated`, `powerLoss`, `canary`) and use `live`
for real exact-release evidence. Set the run verdict to `fail` exactly when any
declared track fails, `pass` when every declared track passes, and `blocked`
otherwise. Record the outstanding gate and any observations for a blocked run.
A track with no `results` needs a nonblank `note`. Every passing track needs
complete results, verified build or release identity and listed evidence even in a
`blocked` or `fail` run. Synthetic runs and tracks can carry `blocked` or `fail`
only.

- **`populated`** records the least favorable applicable budget observations on
  each architecture. `capturesPerCamera` counts committed captures for each
  mono/Bayer and local/archive combination. Each platform’s `publicationP95Seconds`
  must be at most its `publicationP99Seconds`. `headroomReserveBytes` is the
  smallest margin above the required reserves, and each budget fraction is the
  observed value divided by its bound (or, for restore, by same-route TCP).
  Attach per-case observations, the pipeline reconciliation list and the
  approved clean-start adoption decision. Point `publicationPowerLossEvidence`
  at the accepted `group-commit` evidence, including for a `populated`-only run.
- **`powerLoss`** records authorizations, the physical `cutMethod` with its
  `cutMethodDetail`, receipt counts, cut/checkpoint UTC, boot IDs and measurements
  for all four windows. Count interrupted groups outside the witnessed publication
  set and classify each as verified visible complete or hidden.
  `elapsedFromCutSeconds` includes restoration and exact verification. Each cut
  must occur at or after the previous window’s recovery completion. Set
  `recordedAt` at or after the last recovery completion. Attach the independent
  equipment/witness proof, preserved identity checks and verification output.
- **`canary`** records the installed lab and, for the approved attested beta,
  live site observations, their
  approved limits, both fault outcomes and the post-observation sign-off.
  Use the driver’s stage IDs for `rehearsal`. Use `identify-site` as the first
  `site` stage and the equivalent eight subsequent IDs. Reference the
  accepted exact-release #1974 and #2126 records in `qualificationEvidence`,
  including for a `canary`-only bundle. A passing `canary` requires any
  co-present `populated` and `powerLoss` tracks to pass. For a pinned build,
  use the live disposable driver summary and supply only the rehearsal,
  lab authorization, operator, active owner and evidence references. Use
  distinct lab authorization, site authorization and site sign-off references
  when including the attested beta site results.
  Attach UI/API/health and capture receipts, independent backup read and
  observation data.

The checker verifies the manifest structure, related measurements and local
file bytes. Put the same approved tag in the root release, any per-track release
claims and each release proof. The CLI cross-checks those claims in the manifest
and its referenced JSON evidence, and checks a structured Decision 2 receipt
for a passing verdict and matching identity. For a pinned build, every
evidence file is a JSON object bound to `sourceCommit`,
`cameraAgentImageDigest`, `stockSiloIndexDigest` and `checksumsSha256`.
Native qualifier reports and canary driver summaries carry those values in
their existing source or release proof objects. Supply the local build
verification receipt with `--release-proof` when packaging and `--commit`
when selecting or checking that identity. The adoption report can return
`ready-for-disposable-rehearsal` after passing populated and power-loss tracks.
The accountable reviewer also verifies issuer, recorded build or release provenance,
fault witnesses and observations against the referenced records. A passing
subset records only its declared track results. Epic acceptance still needs
the complete executed scope, including separately held work.

### Validate a bundle

Run `./scripts/verify:wave4-silo-evidence --manifest /path/to/manifest.json`
from the repository root with Python 3.11 or later. Both the CLI and the inline
reference validate the manifest against the schema and use exact decimal
arithmetic. When using `jsonschema`, both self-test `date-time` and `uniqueItems`
validation. Only the CLI enforces owner-only permissions for live bundles and
checks bundle quiescence and structured release-identity consistency during verification.

The CLI validates with `jsonschema >= 4.2` or uses its built-in standard-library
fallback when the package is absent. Use `--require-jsonschema` to require the
package and `--json` for machine-readable output. Run the CLI without arguments
to check the committed example.

Run the self-contained reference below with `jsonschema >= 4.2` in a trusted
Python environment. Releases 4.0.0 through 4.1.2 check only the first pair
when they sort an array for `uniqueItems`, so they can miss duplicates such as
`["a", "b", "b"]` and `["b", "a", "b"]`. `-P` enables Python’s safe-path mode for
stdin and keeps the current directory off the implicit import path. The command
also clears `PYTHONPATH`. `SCHEMA` and `MANIFEST` default to the committed schema
and example. Set them to the trusted schema path and the selected manifest when
checking a live bundle. Use RFC 3339 UTC timestamps with a `T` or `t` separator,
a `Z` or `z` suffix, hours `00`–`23`, minutes and seconds `00`–`59`, and up to
nine fractional digits. The reference checks calendar dates with the standard
library.

```bash
SCHEMA=${SCHEMA:-docs/silo-qualification/wave4-silo-qualification-evidence.schema.json}
MANIFEST=${MANIFEST:-docs/silo-qualification/examples/wave4-silo-qualification-evidence.example.json}
env -u PYTHONPATH python3 -P - "$SCHEMA" "$MANIFEST" <<'PY'
import datetime as dt
from decimal import Decimal, InvalidOperation
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import sys

from jsonschema import Draft202012Validator, FormatChecker
from jsonschema.exceptions import SchemaError, ValidationError


def require(condition, message):
    if not condition:
        raise ValueError(message)


def reject_constant(token):
    raise ValueError(f"invalid JSON constant: {token}")


def finite_number(token):
    require(math.isfinite(float(token)), f"non-finite JSON number: {token}")
    try:
        value = Decimal(token)
    except InvalidOperation as error:
        raise ValueError(f"JSON number has an unsupported exponent: {token}") from error
    # Keep fractional values exact and use int for the Draft 2020-12 integer type.
    return int(value) if value == value.to_integral_value() else value


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"duplicate JSON key: {key!r}")
        result[key] = value
    return result


def load_json(path):
    with path.open(encoding="utf-8") as source:
        return json.load(source, parse_constant=reject_constant, parse_float=finite_number,
                         object_pairs_hook=unique_keys)


NANOSECOND = 1_000_000_000
SECOND_FRACTION = Decimal("0.000000001")
TIMESTAMP = re.compile(
    r"([0-9]{4}-[0-9]{2}-[0-9]{2})[Tt]((?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9])"
    r"(?:\.([0-9]{1,9}))?([Zz]|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)


def epoch_ns(value):
    match = TIMESTAMP.fullmatch(value)
    require(match is not None, "invalid RFC 3339 date-time syntax")
    day, clock, fraction, zone = match.groups()
    elapsed = dt.datetime.fromisoformat(f"{day}T{clock}") - dt.datetime(1970, 1, 1)
    seconds = elapsed.days * 86400 + elapsed.seconds
    if zone not in ("Z", "z"):
        offset = int(zone[1:3]) * 3600 + int(zone[4:6]) * 60
        seconds += -offset if zone[0] == "+" else offset
    return seconds * NANOSECOND + int((fraction or "").ljust(9, "0"))


def checked_formats():
    formats = FormatChecker(formats=())

    @formats.checks("date-time", raises=ValueError)
    def date_time(value):
        if isinstance(value, str):
            epoch_ns(value)
        return True

    probe = Draft202012Validator({"type": "string", "format": "date-time"}, format_checker=formats)
    valid = ("2024-02-29T00:00:00Z", "2026-12-01T00:00:00.123456789+00:00")
    invalid = (
        "2026-02-30T00:00:00Z", "2026-12-31T24:00:00Z", "2026-12-01T00:60:00Z", "2026-12-01T00:00:60Z",
        "2026-12-01T00:00:00.1234567890Z", "2026-12-01T00:00:00",
    )
    require(all(probe.is_valid(value) for value in valid)
            and not any(probe.is_valid(value) for value in invalid), "date-time format self-test failed")
    unique_probe = Draft202012Validator({"type": "array", "uniqueItems": True})
    # Older jsonschema releases checked only the first pair in sorted order.
    require(
        not unique_probe.is_valid(["a", "b", "a"])
        and not unique_probe.is_valid(["b", "a", "b"])
        and unique_probe.is_valid(["a", "b"]),
        "uniqueItems self-test failed",
    )
    return formats


def walk_error(error):
    raise error


def verify_artifacts(manifest, entries, references):
    root = manifest.parent
    expected = {}
    for entry in entries:
        name = entry["path"]
        require(name != manifest.name and name not in expected, f"duplicate or reserved artifact path: {name!r}")
        expected[name] = entry["sha256"]
    require(references <= expected.keys(), f"unlisted evidence references: {sorted(references - expected.keys())!r}")

    root_stat = root.stat()
    seen = {(root_stat.st_dev, root_stat.st_ino)}
    for directory, subdirs, files in os.walk(root, followlinks=False, onerror=walk_error):
        parent = Path(directory)
        for name in subdirs + files:
            path = parent / name
            relative = path.relative_to(root).as_posix()
            info = path.lstat()
            identity = info.st_dev, info.st_ino
            require(path.resolve(strict=True) == path and info.st_dev == root_stat.st_dev,
                    f"artifact path leaves or aliases the bundle: {relative!r}")
            require(identity not in seen, f"aliased bundle entry: {relative!r}")
            seen.add(identity)
            if stat.S_ISDIR(info.st_mode) and name in subdirs:
                continue
            require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, f"non-regular or linked file: {relative!r}")
            if path == manifest:
                continue
            require(relative in expected, f"unlisted file: {relative!r}")
            with path.open("rb") as source:
                digest = hashlib.file_digest(source, "sha256").hexdigest()
            require(digest == expected.pop(relative), f"SHA-256 mismatch: {relative!r}")
    require(not expected, f"missing files: {sorted(expected)!r}")


def recovery_ns(seconds):
    # Round up without a context-rounded product or a huge denominator for tiny durations.
    if 0 < seconds <= SECOND_FRACTION:
        return 1
    numerator, denominator = seconds.as_integer_ratio()
    return -(-(numerator * NANOSECOND) // denominator)


def verify_power_loss(results, recorded_at):
    start = epoch_ns(results["authorizedFromUtc"])
    end = epoch_ns(results["authorizedUntilUtc"])
    require(start < end, "invalid power-cut authorization interval")
    seen_boots = set()
    previous_after = None
    latest_completion = start
    windows = sorted((epoch_ns(row["cutUtc"]), name, row) for name, row in results["faultWindows"].items())
    for cut, name, row in windows:
        gap = cut - epoch_ns(row["checkpointUtc"])
        require(start <= cut <= end, f"{name}: cut is outside the authorized UTC interval")
        require(gap >= 0, f"{name}: checkpoint is after the cut")
        require(gap <= 2 * NANOSECOND, f"{name}: checkpoint is more than 2 seconds before the cut")
        require(cut >= latest_completion, f"{name}: cut precedes the previous window's recovery completion")
        before, after = row["bootIdBefore"], row["bootIdAfter"]
        require(before == previous_after or before not in seen_boots,
                f"{name}: bootIdBefore reuses a retired boot ID")
        require(after != before, f"{name}: bootIdAfter must differ from bootIdBefore")
        require(after not in seen_boots, f"{name}: bootIdAfter reuses a previously observed boot ID")
        seen_boots.update((before, after))
        previous_after = after
        require(row["witnessedAdmissions"] == row["verifiedAdmissions"]
                and row["witnessedPublications"] == row["verifiedPublications"], f"{name}: missing witness confirmations")
        require(row["interruptedGroups"] == row["visibleCompleteGroups"] + row["hiddenGroups"],
                f"{name}: interrupted groups not reconciled")
        elapsed = row["elapsedFromCutSeconds"]
        require(row["verificationSeconds"] <= elapsed <= results["recoveryLimitSeconds"],
                f"{name}: recovery time outside the approved limit")
        latest_completion = cut + recovery_ns(elapsed)
    require(epoch_ns(recorded_at) >= latest_completion, "recordedAt precedes power-loss recovery completion")


def verify_results(bundle):
    tracks = bundle["tracks"]
    require((bundle["verdict"] == "fail") == any(track["verdict"] == "fail" for track in tracks.values()),
            "run verdict must be fail exactly when a declared track fails")
    references = set()
    if "verificationEvidence" in bundle["release"]:
        references.add(bundle["release"]["verificationEvidence"])
    for name, track in tracks.items():
        results = track.get("results", {})
        references.update(results.get("evidence", []))
        if track["verdict"] != "pass":
            continue
        if name == "populated":
            references.add(results["publicationPowerLossEvidence"])
            for platform, row in results["platforms"].items():
                budgets = row["budgets"]
                require(budgets["publicationP95Seconds"] <= budgets["publicationP99Seconds"],
                        f"{platform}: publication p95 exceeds p99")
        elif name == "powerLoss":
            verify_power_loss(results, bundle["recordedAt"])
        elif name == "canary":
            for prerequisite in ("populated", "powerLoss"):
                if prerequisite in tracks:
                    require(tracks[prerequisite]["verdict"] == "pass", f"canary: declared {prerequisite} prerequisite must pass")
            if "tag" in bundle["release"]:
                authorization_refs = {
                    results[field].strip()
                    for field in ("labAuthorizationRef", "siteAuthorizationRef", "siteSignOffRef")
                }
                require(len(authorization_refs) == 3, "canary: lab authorization, site authorization and sign-off must be distinct")
            references.update(results["qualificationEvidence"].values())
            for stage in (("rehearsal", "site") if "tag" in bundle["release"] else ("rehearsal",)):
                row = results[stage]
                require(row["interruptionSeconds"] <= row["interruptionLimitSeconds"]
                        and row["minimumFreeBytes"] >= row["freeBytesFloor"]
                        and row["observationSeconds"] >= row["observationMinimumSeconds"],
                        f"canary {stage}: outside approved interruption, headroom or observation limits")
    return references


try:
    schema_path, manifest = (Path(argument).absolute() for argument in sys.argv[1:])
    manifest_stat = manifest.lstat()
    require(manifest.resolve(strict=True) == manifest and stat.S_ISREG(manifest_stat.st_mode)
            and manifest_stat.st_nlink == 1, "manifest must be a canonical regular file without links")
    schema, bundle = load_json(schema_path), load_json(manifest)
    Draft202012Validator.check_schema(schema)
    Draft202012Validator(schema, format_checker=checked_formats()).validate(bundle)
    verify_artifacts(manifest, bundle["artifacts"], verify_results(bundle))
except (SchemaError, ValidationError) as error:
    sys.exit(f"invalid evidence bundle at {list(error.absolute_path)!r}: {error.message}")
except (ValueError, OSError, RuntimeError) as error:
    sys.exit(f"invalid evidence bundle: {error}")
print(f"Evidence bundle valid ({bundle['executionMode']}, {bundle['verdict']})")
PY
```
