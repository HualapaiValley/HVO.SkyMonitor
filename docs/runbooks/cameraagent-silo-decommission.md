# Observe the Silo canary and decommission the obsolete installation

Atlas closes the approved observation window for one fresh-install canary. Site authorization for removing its obsolete installation is a separate recorded decision. Keep all completed forms and command output in the private site record. Start from the accepted handoff, the active owner and the qualified new-layout recovery evidence. [Canary handoff](cameraagent-silo-canary-cutover.md) · [Closeout acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1976)

## Observation exit

| Check | Evidence to retain before requesting removal |
| --- | --- |
| Capture and display | UTC window start/end and agreed duration, planned and observed cadence, sequence gaps, settled captures after restart and the only camera owner. Open Current Sky, browse recent and earlier **new** history and trace the displayed revisions to their source captures. Record every interruption or hold. |
| Exact restore | Select a retained capture by ID and a historical time window. Compare store, bucket, key, version, length and SHA-256 with the committed receipt. Reopen the returned bytes. Record which dependencies remain available for display or recomputation. |
| Availability reporting | Inspect a qualification sample with role-scoped, authorized last-copy expiry and compare its `policy-expired` result with a temporarily inaccessible store's `temporarily-unavailable` result. Confirm visible recovery after access returns. A confirmed missing copy is a separate outcome. Use disposable samples while site expiry is held. |
| Pressure and archive | Record physical free/allocated bytes on each filesystem, stop limits, reservations, staging/cache, trash and backlog through the window. Compare actual headroom after recovery with the minimum. Record disabled archive or its verified exact receipts, cutoff and lag. |
| Backup integrity | Independently verify the off-primary sealed backup pair and receipt digest, stage on the authorized recovery target, and record the witnessed admission cutoff, publication frontier, gaps and successful exact-version read. Preserve the active writer fence throughout takeover drills. |
| Retention decision across restart | With expiry held, save the current policy, pins, fixed UTC `asOfUtc`, normal and pressure dry runs, exact candidate versions, protected survivors and last-copy effects. Obtain a named operator's decision to apply the exact policy or keep expiry held. Record policy identity, effective UTC and reason. Restart the active instance under its normal operating procedure and reread the effective policy, hold, pins and dry run. Verify a new settled capture. A lost hold, unexplained policy difference or missing approval keeps closeout open. |

Use the site's local authenticated **Storage & retention** view or `GET /api/v1/operations/silo/retention` and `GET /api/v1/operations/silo/retention/dry-run`. Review the planned case at the same evidence time after restart. A preview has no deletion authority. Complete the agreed observation duration and record Roy/Atlas acceptance or hold, the active UUID and the supporting evidence references. [Retention controls](cameraagent-silo-runtime.md#local-tier-retention) · [Backup integrity](cameraagent-silo-runtime.md#verify-and-stage-a-sealed-backup-after-loss)

## Establish recovery-unit isolation

1. Draw the active recovery boundary from the installed manifest, Compose model and recorded mounts. Include configuration, identity and keys, raw ingress and spool, journals, SQLite state, Silo root/versioned bucket, sealed backups and vault, recovery staging and witness. Include selected and historically referenced catalog packages. For archive-enabled sites also inspect archive configuration, replication/staging mounts, credentials references and recovery dependencies. Follow paths in manifests, restore receipts, service definitions, timers and backup jobs until each dependency has an owner.
2. Enumerate **all** sibling instances, running and stopped Docker containers, service units and activation/restart mechanisms on the same daemon/host. Inspect full container IDs, ownership labels and every bind/volume source and device. Resolve named volumes to their backing storage. Include externally configured state roots and parents that a recursive deletion would reach. Record shared catalogs and other shared dependencies as protected references.
3. Inventory the obsolete installation from its own ownership manifest and the shutdown receipt. List each exact owned path, exclusively owned mount/subtree, full container ID and canonical service unit. Record the instance UUID, service account, owning installer, mount source and filesystem identity. Account for already-removed containers using their retained IDs and observed absence. A shared mount point, parent product directory, daemon-wide volume set or broad name pattern cannot be a removal target.
4. Resolve each location in the **target** namespace. Inspect `realpath -e -- "$PATH_TO_CHECK"`, `findmnt --target "$PATH_TO_CHECK" -o TARGET,SOURCE,UUID,FSROOT` and nested mounts under the candidate boundary. Pair the stable backing filesystem identity with its filesystem-relative source path (mount FSROOT plus the path suffix below TARGET). Inspect the physical target and the typed path for symlinks/reparse points and ambiguous aliases. Stop on an unresolved component, shared ownership or an unaccounted nested mount. For an expected absent path, inspect the existing parent and ownership/absence record. Recheck after any remount. Comparing host path strings alone misses bind aliases.
5. Fill and validate the approved sheet using the actual installed resources. Include every active recovery dependency and reference. The verifier checks ancestry in either direction in both path coordinates and exact container/service collisions. It reads supplied inventory evidence offline. Atlas is accountable for complete enumeration and the independent inspection of the target. Keep the tool's digest with the sheet. [Identity sheet and inventory schema](cameraagent-silo-canary-cutover.md#private-identity-sheet)

```bash
./scripts/verify:cameraagent-silo-decommission --phase inventory --sheet "$SHEET"
```

## Authorize, recheck and remove

1. Obtain written site authorization addressed to the executor for **purge** of the exact obsolete UUID on the identified host/daemon. Bind it to the `sheetSha256` from the inventory check and the accepted observation record. Agree how long an immediate ownership recheck remains valid. A hold, missing decision, changed scope or mismatched UUID stops removal.
2. Freeze competing lifecycle and mount changes. Immediately before removal independently repeat the census above, including current host/daemon, physical mount/backing identities, runtime owners, active recovery references and all siblings. Save the result as `OBSERVED_SHEET` in the same format. Preserve the original plan fields and array ordering. Reobserve the resource fields. Copying the original sheet provides no recheck. An inventory difference requires a new inventory and approval for the changed digest.
3. Confirm obsolete autostart is still disabled and its runtime is absent. Verify the new UUID alone holds the camera and writes. Save the highest admitted capture sequence, one **retained new-layout** raw commitment for later restoration, filesystem free bytes and the actual allocated bytes under the obsolete inventory. Measure each backing filesystem once. Use `df` in bytes and allocated blocks from `du` or the site's equivalent, avoiding double counts at nested mounts. Account for unrelated traffic and open deleted files that can delay reclamation.
4. Enter the obsolete UUID independently in the confirmation field. Verify the rechecked evidence while it is fresh. Save stdout and require exit zero. Review the supported owning installer's scoped purge plan. Any extra path, shared program/catalog ownership change or change of identity stops execution. Repeat the immediate recheck if the plan or a delay invalidates the observation.

   ```bash
   ./scripts/verify:cameraagent-silo-decommission --phase pre-purge \
     --sheet "$SHEET" --observed-sheet "$OBSERVED_SHEET" --evidence "$EVIDENCE"
   "$OBSOLETE_INSTALLER" cameraagent purge --instance-id "$OLD_ID" --product-root "$OLD_PRODUCT" \
     --confirm-instance-id "$TYPED_OLD_ID" --plan
   ```

5. On an installer-managed site, the runtime account uses the **owning** installer's supported scoped purge after its uninstall. Confirm the same instance again, hold the lifecycle window and record operation ID, start and finish in UTC. A new-release incompatibility with the obsolete contract is a stop. Use the version and procedure that own that installation. For an unmanaged installation, obtain the site's separately approved, itemized removal procedure for the exact owned units, containers, mounts and paths. Shared storage and items outside the signed inventory stay protected. An interrupted operation requires reconciliation with its ownership and operation journal before any supported resume. [Installer purge and interruption handling](deployment-installer.md#cameraagent-lifecycle)

   ```bash
   "$OBSOLETE_INSTALLER" cameraagent purge --instance-id "$OLD_ID" --product-root "$OLD_PRODUCT" \
     --confirm-instance-id "$TYPED_OLD_ID"
   ```

## Verify the outcome

Reinspect the exact obsolete resources for absence, free/allocated bytes on the same filesystems, intact active bindings, sole writer and all siblings. Measure again after delayed reclamation settles. Require zero remaining obsolete allocation and a measured increase in free space on each filesystem that held obsolete bytes, with concurrent allocations and filesystem activity accounted for. Retain both the ownership and physical-space evidence.

Witness a **newly settled** active exposure after the purge has finished. Record its sequence above the pre-purge watermark, capture ID, settlement time and committed exact raw version. Open the recent exposure and read its bytes. Independently restore/read the pre-purge retained capture from its exact version. Compare instance, store, bucket, key, version, length and digest for each. A successful delete command, list, object HEAD or preview alone cannot supply these receipts. [Exact restore procedure](cameraagent-silo-runtime.md#restore-through-the-instance-cache)

```bash
./scripts/verify:cameraagent-silo-decommission --phase post-purge \
  --sheet "$SHEET" --observed-sheet "$OBSERVED_SHEET" --evidence "$EVIDENCE"
```

### Private evidence JSON

Use UTC RFC 3339 timestamps (`YYYY-MM-DDTHH:MM:SS[.fraction]` with up to 9 fractional digits and a suffix of `Z`, `z`, `+00:00`, or `-00:00`). The verifier rejects basic ISO 8601 forms and non-UTC offsets. Wave 4 manifests use `Z` or `z`. Map each filesystem identity to an integer byte count. Receipt fields are defined in the [rehearsal contract](cameraagent-silo-canary-cutover.md#run-the-rehearsal-tooling). Retain the original target observations as evidence for each field. The verifier never contacts a host or invokes purge.

| Member | Required fields and source |
| --- | --- |
| `authorization` | `action="purge"`, `decision="approved"`, `operator`, authorization `record`, `observationRecord`, `hostId`, `daemonId`, obsolete `instanceId`, approved `sheetSha256`, `atUtc`, and positive `recheckValidSeconds` specified by the issuer. |
| `confirmInstanceId` | Exact obsolete UUID independently entered by the executor. |
| `recheck` | `hostId`, `daemonId`, obsolete `instanceId`, `sheetSha256`, `atUtc`, `obsoleteDisabled=true`, `obsoleteRunning=false`, arrays `cameraHolders` and `writers` each containing only the active UUID. Include `freeBytes`, `ownedAllocatedBytes`, `highestSequence` and the baseline publication receipt `retained`. |
| `purge` (post only) | `hostId`, `daemonId`, obsolete `instanceId`, `sheetSha256`, `operationId`, `startedUtc`, `finishedUtc`, `inventoryRemoved=true`. Verify that the recheck was still valid at removal. |
| `after` (post only) | `hostId`, `daemonId`, active `instanceId`, same `operationId`, `cameraHolders` and `writers` each containing only the active UUID, `siblingInventoryIntact=true`, `freeBytes`, `ownedAllocatedBytes`, `settledUtc`, `settledSequence`, `settled`, `recentRead`, `restoredRead` and final observation `atUtc`. |

An `isolated` result covers the supplied inventory. `pre-purge-verified` covers the authorization and fresh pre-removal observations. `post-purge-verified` also records the physical free-space deltas and verifies both reads. Preserve a refusal and investigate any discrepancy before declaring closeout.

## Operating notes to complete

| Site record | Value or private evidence reference |
| --- | --- |
| Window, release/tag/digests, architecture, profile, Wave 4 qualification and disposable rehearsal | |
| Capture handoff UTC, interrupted duration, fenced obsolete UUID, active UUID/owner, sole device holder and first new admission | |
| New retention start, observation interval, measured cadence, Current Sky, recent/history and exact-version checks | |
| Retention dry-run timestamp, pressure case and policy revision, operator decision, reason, effective setting after restart | |
| Backup receipt/digest custody, recovery target, recovered cutoff, publication frontier, gaps, restore time and sampled version | |
| Physical reserve and stop limits, growth, archive/pressure expectations and accountable responder | |
| Approved inventory digest, site approval, final ownership recheck UTC, exact purge operation and recovered bytes by filesystem | |
| First post-purge settlement, recent and restored reads, sibling check, outstanding holds, Roy/Atlas decision and UTC signoff | |
