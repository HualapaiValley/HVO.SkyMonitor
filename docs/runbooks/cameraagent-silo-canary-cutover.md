# Fresh-install CameraAgent Silo canary

Use this procedure twice. Atlas first rehearses on an authorized disposable installation using the approved pinned development build. Roy reviews that evidence and the populated amd64, ARM64 and abrupt power-loss results before authorizing a specific site, camera and window. Atlas then executes the site handoff with the separately approved attested release. Keep filled sheets, device identities, addresses, credentials and receipts in the site's private evidence store. [Wave 4 qualification](cameraagent-silo-runtime.md#wave-4-cameraagent-campaign) · [Canary acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975)

The Nov 27 release decision starts history and retention afresh. Allocate a new instance UUID, empty CameraAgent state and an empty, versioned stock Silo store. Set the site configuration explicitly. The obsolete installation stays fenced through both fault drills and observation. Migration, historical import, rollback to the obsolete release and restoration of its state are outside this handoff. [Release scope decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964)

## Before opening the window

1. Record the signed-off qualification reports for the approved build, architecture, storage and camera profile, including the witnessed physical cut and recovery on the same build. Record the separate lab authorization for rehearsal. Record Roy's site go-ahead and Atlas's named executor before the site handoff.
2. For the disposable rehearsal, verify the pinned commit, local asset checksums and image digests. For site cutover, bind the release to its approved tag and source commit. Verify GitHub provenance for **every** listed asset, `SHA256SUMS` itself and the CameraAgent OCI image at its digest. Pin the release workflow, tag and source commit, and reject self-hosted signers. For either install, match the CameraAgent image digest and stock Silo platform digest to the verified manifest, recheck the hashes after transport and retain the verifier output. [Pinned development commit trials](cameraagent-silo-runtime.md#pinned-development-commit-trials) · [Checking a release](releases.md#checking-a-release)
3. Agree on the UTC window, maximum interruption from the last old capture to the first new durable admission, minimum physical headroom after reserves, expected cadence and observation duration. Record who can stop capture, who holds backup custody and who will sign adoption. Hold destructive expiry through initial observation **and** independent new-layout recovery validation.
4. Prepare an independent witness and an administrator session outside both installations. Confirm how to reconnect after a real host reboot. Identify the owner of the camera mapping, every supervisor/restart path, the held first-boot configuration, and how the fault will be latched at admission. Stop on uncertain identity, missing authorization, insufficient capacity or an unobservable fault boundary.

## Private identity sheet

Create one JSON object per target. Use measured identifiers and owner-record references. A credential field contains only the principal or protected reference. The sheet records the initial plan and the expected binding. Keep the release verification, measured limits, boot IDs, capture receipts and UTC times alongside it.

| JSON fields | What to enter |
| --- | --- |
| `hostId`, `daemonId`, `site`, `owner` | Stable machine identity, local Docker daemon ID, site and accountable capture owner. Verify the local Docker context and `docker info --format '{{.ID}}'` before each host operation. |
| `camera`, `rig`, `endpoint`, `authPrincipal` | Stable camera serial/device identity, selected rig and settings revision, exact listener origin/port and local authenticated principal. Record location, orientation, site timezone, schedule and device mapping in the signed site settings. |
| `release`, `startHistory`, `initialExpiryHeld` | The selected commit SHA or release version without `v`, `"empty"` and `true`. These fields describe first boot. |
| `store`, `bucket`, `storageBindingId`, `profile`, `catalogs` | Instance-bound local store, bucket and binding digest, `local-only` or `local-plus-archive`, and a nonempty array of objects with `id`, `version` and lowercase 64-hex `sha256` for each pinned catalog. Include HYG 4.4 and each configured additional catalog. Record any archive endpoint, bucket, credential reference and custody separately. |
| `releaseProof` | Object with the 40-hex source `commit` and the 64-hex digests `checksumsSha256`, `cameraAgentSha256` and `siloSha256`. Use image digests without the algorithm prefix. Add the verified `tag` including `v` for attested releases. Take these values from verification of the same build. |
| `interruptionSeconds`, `minFreeBytes`, `retentionPolicy` | Positive integer interruption/physical stop limits and the selected retention policy revision or description. Include per-mount reserves and pressure thresholds in the window record. |
| `cutoverAuthorization` | Object with `scope` (`disposable` or `site`), `operator`, `record`, `hostId`, `daemonId`, `camera`, `oldInstance` and `newInstance`. Bind both UUIDs and the exact device to the approved window. Verify the referenced decision with its issuer. |
| `obsolete`, `active`, `siblings` | One inventory for each of the first two and an array of sibling inventories. Use the new installation for `active` even while admission is held. Each contains a canonical `instanceId`, nonempty `roots`, and explicit arrays for `mounts`, `containers` and `services`. Use full lowercase Docker IDs and exact unit names. An empty array records a checked absence. Refresh planned resources with actual installed identities before closeout. |
| `placement` | Object with one location each for `state`, `silo`, independent `backup` custody and read-only `catalog`. |
| `recoveryUnit`, `references` | Each has the same four resource arrays as an inventory. Include at least the active recovery roots. List every dependency outside them, including configured storage, vaults, archive mounts, staged restore targets, witness, shared catalogs and referenced services. |

A **location** looks like the following. Replace all three values from the verified target mount namespace. The first path is the physical host path. The second path is the same object relative to its filesystem root, expressed with a leading slash. Use one canonical, lowercase filesystem UUID or equivalent stable identifier scheme throughout the census. This second coordinate is what exposes a bind alias under another host path. Record exact **owned** mount targets in `mounts`. A shared filesystem can contain disjoint instance directories. Inventory each instance's subtree and list jointly used external dependencies under `references`. [Instance layout and backup unit](product-instance-layout.md#backup-unit)

```json
{"path":"<canonical absolute target path>","filesystem":"<backing filesystem ID>","fsPath":"<absolute path within that filesystem>"}
```

Copy this skeleton to owner-only storage. Fill each blank, set positive limits and replace each `null` with a measured location. Add all resources found in the census, using the same inventory shape for every sibling.

```json
{
  "release": "", "startHistory": "empty", "initialExpiryHeld": true,
  "releaseProof": {"tag": "", "commit": "", "checksumsSha256": "", "cameraAgentSha256": "", "siloSha256": ""},
  "hostId": "", "daemonId": "", "site": "", "owner": "", "camera": "", "rig": "",
  "endpoint": "", "authPrincipal": "", "store": "", "bucket": "", "storageBindingId": "", "profile": "",
  "catalogs": [{"id": "", "version": "", "sha256": ""}],
  "interruptionSeconds": 0, "minFreeBytes": 0, "retentionPolicy": "",
  "cutoverAuthorization": {"scope": "", "operator": "", "record": "", "hostId": "",
                           "daemonId": "", "camera": "", "oldInstance": "", "newInstance": ""},
  "obsolete": {"instanceId": "", "roots": [null], "mounts": [], "containers": [], "services": []},
  "active": {"instanceId": "", "roots": [null], "mounts": [], "containers": [], "services": []},
  "siblings": [],
  "placement": {"state": null, "silo": null, "backup": null, "catalog": null},
  "recoveryUnit": {"roots": [null], "mounts": [], "containers": [], "services": []},
  "references": {"roots": [], "mounts": [], "containers": [], "services": []}
}
```

## Run the rehearsal tooling

On the controller, set `SHEET` to the filled private sheet. Each output directory below must be new, beneath a private existing parent. The plan checks identity and isolation. The simulation exercises the command sequence on disposable bytes. Only a driver run backed by the authorized installed fixture supplies observed host evidence.

Set `RELEASE` to the selected release version or tag, for example `0.10.0-beta.3` or `v0.10.0-beta.3`. The command accepts `X.Y.Z`, `X.Y.Z-beta.N` and `X.Y.Z-rc.N` with an optional `v`. Omitting `--release` uses `scripts/release:version` to read the checkout's `VersionPrefix` from `Directory.Build.props` without a network lookup. Pass the exact tag explicitly for a beta or RC. The sheet's `release` and `releaseProof.tag` must both match the selection before any driver step runs. For an older rehearsal sheet, populate `releaseProof.tag` from its verified release evidence and use the same format in the driver observations.

For the disposable rehearsal on a pinned `development/v1` build, use the full lowercase commit SHA as `RELEASE` or pass it with `--commit`. Set `release` and `releaseProof.commit` to the SHA, omit `releaseProof.tag`, and take `checksumsSha256`, `cameraAgentSha256` and `siloSha256` from the same verified build as both prerequisite tracks. Enter the CameraAgent and Silo digests without the `sha256:` prefix. Every driver step supplies the matching observed `releaseProof`. For this build, `identify-disposable` reports `checksumsVerified=true` and `provenanceVerified=false`.

Site cutover uses the separately approved attested beta release evidence. Decommission closeout (`verify:cameraagent-silo-decommission`) uses its original `0.10.0-beta.1` baseline.

```bash
./scripts/rehearse:cameraagent-silo-canary --release "$RELEASE" --sheet "$SHEET" --dry-run --output "$PLAN"
./scripts/rehearse:cameraagent-silo-canary --release "$RELEASE" --sheet "$LAB_SHEET" --simulate --output "$SIMULATION"
./scripts/rehearse:cameraagent-silo-canary --release "$RELEASE" --sheet "$LAB_SHEET" --driver "$LAB_DRIVER" --output "$REHEARSAL"
```

The driver is an operator-controlled executable on the surviving controller. It authenticates the disposable host independently and uses its lab-specific reboot, camera, fault actuator and installer controls. It receives one step name as an argument and JSON on stdin with `sheet` and the previously accepted `observations`. It writes one JSON observation on stdout and exits zero only for a completed measurement. Keep diagnostics and credentials out of stdout. All observations include the observed `hostId`, `daemonId` and `camera`. Each step after identification also measures `obsoleteRunning=false`. Set `--max-seconds` to the lab campaign deadline if it needs more than the default hour. The runner checks each before dispatching the next step. `--driver` requires disposable authorization. The site's operator follows the sequence below under separate authorization.

Held readiness at `install-held`, `fix-forward-held` and `recover-new-layout` reports the new `instanceId`, `release`, `site`, `rig`, `endpoint`, `authPrincipal`, `catalogs`, `store`, `bucket`, `placement`, `storageBindingId` and `releaseProof`. Set `authenticated`, `bindingVerified`, `expiryHeld`, `admissionHeld` and `obsoleteDisabled` to `true`. Report `anonymousStatus` as `401` or `403`, `freeBytes` at or above the sheet's `minFreeBytes`, empty `writers` and only the new instance in `cameraHolders`.

| Driver step | Required observation in addition to the common identity |
| --- | --- |
| `identify-disposable` | `disposable=true`, authorized `oldInstance`, `newInstance`, `authorizationRecord`, current `bootId` as a canonical nonzero UUID, independently checked inventory `sheetSha256`, measured `releaseProof` and `checksumsVerified=true`. Report `provenanceVerified=true` for the attested release or `false` for the pinned development build. Read `observationMinimumSeconds` from the authorized window as a positive finite number. If the sheet supplies it, the values must agree. The maximum `interruptionSeconds` on the sheet is `1800`. Read machine/daemon/device identities and the lab allocation before any operation. |
| `stop-obsolete`, `reboot-and-check` | Obsolete `instanceId`, observed `bootId` as a canonical nonzero UUID, `restartEnabled=false`, empty `writers` and `cameraHolders`. The first boot ID matches the original and the second must change. |
| `install-held`, `fix-forward-held` | Held readiness with `admissions=0`, `galleryCaptures=0` and `publications=0`. Report `pauseOwnerOperationId` as a canonical nonzero UUID and `pauseVersion` as a positive integer. The `fix-forward-held` observation also reports `route="fix-forward"`. |
| `fault-before-resume` | New `instanceId`, `candidateStopped=true`, `obsoleteDisabled=true`, `journalAndSpoolChecked=true`, empty `cameraHolders` and `writers`, `admissions=0` and independently observed `publications=0`. |
| `resume-and-fault-first-admission` | New `instanceId`, `resumeAccepted=true`, `expiryHeld=true` and `owner` copied verbatim from the sheet. Report `resumeOwnerOperationId` and `resumeExpectedVersion` accepted from the fix-forward pause. Set `witnessArmedBeforeResume=true` and report `writersAtResume` and `holdersAtResume` containing only the new UUID. Latch `faultAt="first-durable-admission"` and report `admissions=1` and its `firstAdmission` receipt with a positive integer journal `sequence`. After fencing, `candidateStopped` and `obsoleteDisabled` are true and `writers` and `cameraHolders` are empty. |
| `recover-new-layout` | Held readiness with `admissions=1`, `route="new-layout-recovery"` and `recoveredAdmission` matching the `firstAdmission` receipt, including `sequence`. Supply `recoveryPause` with `operationId`, optional `ownerOperationId`, `httpStatus` (`200` or reconciled `500`), `cameraFenced=true`, `journal` (`state`, `version`, `latestCommand`) and `captureControl` (the authenticated lifecycle value). Keep the SQL column names on `latestCommand`. Include `pendingJournal` in the same shape if the first fenced read saw `pause_requested`. The completed `journal.version` must be at least three higher than the first `resumeExpectedVersion` and exactly one higher than `pendingJournal.version` when present. |
| `resume-and-verify` | Report the new `instanceId` and `owner` as JSON strings. Copy the accountable `owner` verbatim from the sheet. Set `resumeAccepted`, `obsoleteDisabled` and `expiryHeld` to `true`. Report `resumeOwnerOperationId` and `resumeExpectedVersion` accepted from the recovery pause. Report sole `writers` and `cameraHolders`, `peakWriters=1` over the handoff, measured `cadenceSeconds`, `interruptionSeconds` and `observationSeconds`, `freeBytes` at or above the stop floor, `centralRequests=0` and `archiveState` (`disabled` for `local-only`, `reachable` for `local-plus-archive`). Keep interruption within the sheet's limit and observe for at least `observationMinimumSeconds`. Supply `retained`, a distinct newly `settled` exposure, its `currentSkyCaptureId`, `historyCaptureIds` as a list of nonempty strings containing both verified capture IDs, `recentRead`, `restoredRead`, `backupReceiptSha256`, independent `backupRecoveryDaemonId` and `backupRecoveryRead`. |

`firstAdmission` and `recoveredAdmission` receipts contain `instanceId`, `captureId`, journal `sequence`, `bytes` and `sha256` of the durable raw. A publication/read receipt contains `instanceId`, `captureId`, `bytes`, `sha256` and the exact `store`, `bucket`, `key` and `versionId`. Use the committed raw member of each exposure for byte comparisons. Read receipts record the length and digest computed from bytes actually returned. Obtain the Current Sky capture identity from its issued view's provenance. The installed campaign's journal and publication readers illustrate these boundaries. [Qualification evidence](../../scripts/lib/cameraagent_silo_evidence.py)

Retain `canary-rehearsal-summary.json`, per-step source receipts and timestamps. A successful `--dry-run` records `planned` with zero observations. A successful `--simulate` records `passed` and includes the nine observations and the `rehearsal` row. Both modes write `wave4-silo-qualification-evidence.json` beside the private summary with `executionMode="synthetic-example"`, `verdict="blocked"` and `tracks.canary.verdict="blocked"`. The manifest lists the summary and its SHA-256 in `artifacts`. The simulation also includes `tracks.canary.results.rehearsal`. An installed, exact-release `--driver` run supplies the summary's `rehearsal` row for the operator's live bundle.

On `refused`, interruption or a pending step, leave capture fenced, inspect the last accepted observation and reconcile actual admission and writer state before starting a fresh evidence directory. The #1975 live site cutover and #1976 decommissioning remain on hold.

## Disposable-host and authorized site sequence

Perform these steps first on the disposable fixture, then in the approved site window. The operator owns the fencing and safe state if a probe or controller fails.

1. **Fence the obsolete writer.** Record its last admission, UTC time, owner and pause receipt. Pause and drain. Use the owning version's data-preserving uninstall or the site's scoped stop/disable procedure. Disable Compose/Docker restart, service units, timers and any external supervisor that could recreate it. Remove its camera mapping. Inspect all containers, including stopped containers, and service state. Use `fuser` or `lsof` on the identified device to prove release. Retain the shutdown operation ID.
2. **Prove reboot inactivity.** Record the boot ID, reboot the authorized host, reconnect and verify a different boot ID on the same machine and daemon. Reinspect supervisors, real device holders and all writers. A returned process, mapping, enabled restart path or uncertain owner stops the handoff. Keep the camera withheld until this passes.
3. **Install held.** Verify fresh state, empty bucket and separate backup custody. As the recorded installer account, use the exact-release installer and private answers containing the **new** UUID and approved endpoint, location, camera, owner and storage profile. Review its plan before applying it. After the old owner is gone, allocate the only device mapping to the candidate. Its module can initialize while capture is paused. Inspect its completed manifest/result, `meta/instance.v1.json`, store and versioning, image and mount identities, and installer first-boot pause ID/version. Sign in locally, read the actual site and rig, inspect the pinned catalog digests, reach the intended authenticated endpoint and verify an unauthorized request is refused. Check zero journal admissions, empty gallery, empty publication interval, held expiry, positive headroom and disabled central delivery. [First boot and verification](cameraagent-silo-runtime.md#first-boot-device-allocation-and-the-first-resume)

   ```bash
   "$INSTALLER" cameraagent install --answers "$ANSWERS" --release "$RELEASE_DIR" --catalog-bundle "$CATALOG" --plan
   "$INSTALLER" cameraagent install --answers "$ANSWERS" --release "$RELEASE_DIR" --catalog-bundle "$CATALOG"
   "$INSTALLER" status --instance-id "$NEW_ID" --product-root "$PRODUCT" --json
   "$INSTALLER" cameraagent silo-verify --instance-id "$NEW_ID" --product-root "$PRODUCT" --json
   ```

4. **Fault before resume.** While the seeded pause is in force, stop/fault only the candidate and release its camera. Read the durable admission journal, spool and publication evidence under fence. Proved zero permits repair of the new installation and a fresh held readiness check. Any admission, unreadable journal, missing spool or ambiguous result requires preservation and new-layout recovery. Keep the obsolete installation disabled in either case.
5. **Resume exactly one writer and fault its first admission.** Arm the independent admission witness and fault latch **before** issuing the command below. Check the latest pause owner and usable physical headroom. Record the accepted command, sole writer UUID, camera mapping and elapsed interruption. Fault the candidate immediately after its first durable admission, before a second can be accepted. Keep the witnessed capture ID, sequence, raw length, digest and journal/spool receipt outside the fault domain. If timing or exclusivity is unproved, stop the trial with the admitted data preserved.

   ```bash
   "$INSTALLER" cameraagent first-resume --instance-id "$NEW_ID" --product-root "$PRODUCT"
   ```

6. **Recover the new layout.** Fence candidate restart and camera access. Preserve the acknowledged spool, journals, identity, keys and Silo bytes together. Recover forward on those volumes with admission held. Verify the witnessed capture and digest. Record missing ranges and stop on uncertainty. For primary loss follow the qualified backup/retirement/witness/activation procedure and report the admission cutoff separately from the complete-publication frontier. Never start a second writer to demonstrate recovery. [New-layout recovery](cameraagent-silo-runtime.md#verify-and-stage-a-sealed-backup-after-loss)

   If `POST /api/internal/deployment/lifecycle/pause` returns HTTP 500 during recovery, `pause_requested` may already be committed. Record its `operationId` and any `ownerOperationId`. Keep the obsolete writer disabled and candidate camera access fenced. With the candidate stopped, set `STATE` to its verified State volume path (`placement.state.path`). Keep the SQLite journal and its sidecar files together and inspect the journal read-only.

   ```bash
   sqlite3 -readonly -header -column "$STATE/raw/journal/raw-ingress.db" <<'SQL'
   SELECT state, version FROM capture_control_state WHERE state_key = 1;
   SELECT idempotency_key, actor, target_state, status, result_state, result_version, changed
   FROM capture_control_commands ORDER BY rowid DESC LIMIT 1;
   SQL
   ```

   Match the latest command to `lifecycle:<operationId>:pause`, with `target_state='paused'` and actor `installer-lifecycle:<ownerOperationId>`. The actor uses `operationId` when `ownerOperationId` is absent or the empty UUID. If the journal shows `pause_requested` and the command is `pending`, resolve the fault and restart only the same candidate on the preserved volumes under the camera fence. Startup advances `pause_requested` at version `N` to `paused` at version `N+1` and completes the original command.

   Whether startup completed the pause or the first read already showed `paused`, verify that the journal shows `paused` and the same latest command is `completed` with `result_state='paused'`, `changed=1` and `result_version` equal to the current version. With the candidate running under the fence, use `GET /api/internal/deployment/lifecycle/state` with the instance lifecycle token in `X-HVO-Installation-Token` to confirm `captureControl.value` reports `state="Paused"`, `isInitialized=true` and that same `version`. Verify the journal contains exactly the one witnessed durable admission and that the recovered capture ID, length and SHA-256 match its receipt. Stop with capture fenced if any check fails.

   In a driver rehearsal, reconcile the HTTP 500 before reporting `admissionHeld=true` for `recover-new-layout`. Recheck readiness and sole device allocation, then explicitly resume through the current pause owner's control using the confirmed version. A later operator pause or pressure fence must be resolved by its owner.
7. **Verify useful service.** Watch the recovered first exposure settle, then a subsequent exposure. Open Current Sky and trace its live view to the selected capture. Browse both in new history. Restore the retained exact raw version and compare the bytes and digest with its commitment. Record observed cadence, latency, backlog, actual free bytes and reserves on State and Silo, and absence of unwanted central requests. For local-only record disabled archive verification. For an archive profile record a verified receipt, health, lag and cutoff. [Operator reads and restore](cameraagent-silo-runtime.md#local-operator-workflow)
8. **Seal and prove recovery.** Plan and take a new-layout cold backup. Copy its archive and companion receipt off the primary and retain the receipt digest independently. Verify and stage on the isolated recovery target. Read the retained exact version there and compare its digest and length. Use the documented retirement and activation procedure if live reopening is required. Keep the original writer fenced during any transfer. Record cutoff, gaps, recovery duration and a newly settled exposure under the accountable active owner. [Backup, verification and activation](cameraagent-silo-runtime.md#seal-a-backup-and-retain-its-receipt)

**Signoff.** Atlas records release/digests, targeting, actual interruption, both fault observations, original and recovered receipt identities, remaining headroom, restoration evidence, active owner and UTC retention start. Roy records accept or hold against the agreed limits. A hold preserves new-layout data and fences the unsafe operation. Keep destructive expiry held and the obsolete installation disabled until observation and recovery signoff. Carry the private evidence record into [canary closeout and decommissioning](cameraagent-silo-decommission.md).
