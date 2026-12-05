# SkyMonitor Upgrade Recovery: Implementation and Qualification Map

Contract revision [#1606](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1606),
2026-10-23; source baseline `4df5193e5967a7b02d1a31c7faf1a782e050da5d`.
The November 27 [Silo cutover decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964)
established `0.10.0-beta.1` as the first release of the
[CameraAgent Silo state contract](../hvo-install-contract.md#cameraagent-state-contract-baseline).
The installer runbook covers clean installation, same-contract upgrades and
rollbacks, and reinstallation in [CameraAgent Lifecycle](../runbooks/deployment-installer.md#cameraagent-lifecycle).
For recovery after loss, follow the [Silo sealed-backup procedure](../runbooks/cameraagent-silo-runtime.md#verify-and-stage-a-sealed-backup-after-loss).
[#1972](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1972) owns
backup and recovery of the Silo layout.

This map records the earlier #1606 paired-checkpoint design and the #1607 and
#1615 studies.

> The retired LogicHost recovery inputs and #1608 study guidance remain in the
> [pre-retirement implementation map](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/66e6aa237b40c70342815af6e2511122daa56bb6/docs/planning/skymonitor-upgrade-recovery.md).

<a id="current-cost-decision-and-study-history"></a>

## Historical cost decision and studies

On 2026-10-23, #1615 recommended simplifying the pending-upgrade protocol on
the storage primitives available at the time. The
[runtime/recurring-cost comparison](../validation/upgrade-recovery-cost-1615.md)
added lifecycle measurements, a controlled Btrfs test, and a sample of PR,
CI job, step and local-ledger costs. It charged every option for closing gaps in
coverage, fencing, references and checkpoint pairing. It attributed old-reader
and post-commit-toggle removal to policy. The study would reverse the backend
recommendation if a bounded snapshot implementation on one controlled Linux
instance demonstrated fewer recovery-specific paths and tests after including
provisioning and fallback, or if representative database and mutable-file
copying dominated a stated pause budget. The #1607 study below retains its
original evidence and limits.

The proposed next CameraAgent slice would have sealed the recovery inventory
and predecessor identities before restore. The study left the pending
checkpoint and receipt, all-writer fence, and protected or unprotected
transaction for later qualification.

### Baseline and earlier study recommendations

At the study baseline, `CameraAgentStateSnapshot.cs` used SQLite online backup
for selected databases. It verified copy hashes, integrity, schema and row
facts, published a manifest under product operations, staged and verified
restoration, and removed live sidecars. The proposed target called for complete
mutable-state and reference coverage, verified external facts, and an
upgrade-only decision boundary.

**Recommendation at this contract stage:** retain the existing backends/layout
as the study baseline. There is no measured evidence here that changing them
reduces total complexity or elapsed recovery time. No new filesystem, snapshot
framework, general backend matrix or routine CI campaign is justified by this
specification alone. No alternate backend was provisioned or benchmarked here.
At that contract stage, the cost of completing the required coverage/fencing
versus one promising alternative remained for #1607 to assess.

**CameraAgent study decision, #1607 (2026-10-23):**
[keep the current filesystem/layout and selected-SQLite checkpoint baseline](../validation/cameraagent-filesystem-decision-1607.md).
The bounded benefit screen credits #1340's bulk-copy removal and #1369's separate
backup/restore; it found no demonstrated net advantage that justifies adopting
a filesystem backend. At that stage, the decision cleared the study ordering
gate. The selected-store snapshot still needed the #1606 coverage and fencing
evidence documented below.

## Requirement and Implementation Map

The table records the earlier #1606 requirements, repository-relative source
paths, and qualification gaps at that stage.

| Requirement | Referenced implementation and study inputs | Proposed qualification at that stage |
| --- | --- | --- |
| `UPGRADE-RECOVERY-001`: pending-upgrade checkpoint/image pairing and downgrade refusal | `src/HVO.SkyMonitor.Deployment.Cli/CameraAgentStateSnapshot.cs` and `CameraAgentLifecycle*.cs` | Complete exact pending checkpoint/config/catalog/image pairing, qualify supported forward inputs, and qualify recovery against the new layout. |
| `UPGRADE-RECOVERY-002`: complete logical point and non-rewindable facts | `src/HVO.SkyMonitor.Deployment.Cli/CameraAgentStateLayout.cs`, `CameraAgentStateCounters*.cs`; `docs/runbooks/product-instance-layout.md` | Inventory every DB, recovery file, mutable file/config/key and referenced payload, including external roots. Prove coherent DB/file generations and identity/catalog pairing. Replace broad store exclusions/best-effort carry with minimal verified exceptions or proof that the fence prevents new external facts. |
| `UPGRADE-RECOVERY-003`: all-writer fence, candidate health and durable decision before admission | `src/HVO.SkyMonitor.Deployment.Cli/CameraAgentLifecycle*.cs`; current authenticated lifecycle/drain operations and host health endpoints. #1945 reports Docker `/alive` and application `/health` separately and tests a newly settled exposure after pending recovery. | Prove every writer and external acknowledgement is fenced. Qualify semantic health, dependency/auth/read checks and isolated persistence/retrieval probe under a timeout. Commit durably before resuming; interrupted decision never rewinds acknowledged work. |
| `UPGRADE-RECOVERY-004`: durable CameraAgent protected/unprotected path and interruption-safe restore | Snapshot/journal/retention code in `src/HVO.SkyMonitor.Deployment.Cli/`; `tests/HVO.SkyMonitor.Deployment.Cli.Tests/CameraAgentStateSnapshotTests.cs`, `LifecycleContractTests.SnapshotRecovery.cs`, `LifecycleContractTests.RecoveryReads.cs` | Detect actual qualified capability; verify completion or warn and durably record unprotected without demanding backup proof. Missing/partial/damaged/space-exhausted checkpoints never claim protection. Journal/capsule/receipt survive outside reverted roots. Failed unprotected mutation cannot start an old binary. |
| `UPGRADE-RECOVERY-005`: bounded studies and risk-based evidence | `docs/planning/performance-validation.md`; `scripts/ci:classify`; `docs/development-v1.md`; [#1615 cost comparison](../validation/upgrade-recovery-cost-1615.md) | #1607 evidence plus #1615's current-source and recurring-cost reassessment select simpler current primitives first, with a reversible controlled-snapshot alternative. Its exact proposed test replacements/reuse remain subject to subsequent reviewed adoption. |

The current `0.10.0-beta.1` baseline lifecycle tests (#2176) cover the installed
contract and a synthetic next build, including interrupted checkpoint recovery,
reinstall and same-contract rollback.

## Ordering and Forward-Only Conversions

For the earlier lifecycle, the [owner clarification](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1606#issuecomment-6370275612)
allowed #1607 to be scheduled independently. Overlapping persistent-layout or
recovery work and substantial forward migrations required a recorded keep/change
decision before selecting a path. Each affected story was to cite that decision
and its supported forward inputs. A bounded, evidence-backed decision to keep
the existing mechanism satisfied the gate.

The gate covered overlaps in CameraAgent #1059, #1060 and #1300. Unrelated
features, clean-install preparation, release verification and strict
existing-behavior #893 CLI parity remained independent. The #1615 simplify-first
decision cleared the reassessment gate. Overlapping stories were to cite it
alongside #1606 and the applicable #1607 findings, while keeping their own
implementation acceptance criteria. The
[execution protocol](agent-execution.md#skymonitor-recovery-ordering-gate)
records the ordering rule.

The earlier #1606 design allowed forward-only DB, file and schema conversions
with declared inputs, preflight and output validation, interruption and resume,
operator recovery, and data-loss expectations before mutation.
It retained paired-checkpoint restoration for failed protected upgrades within
that lifecycle. The [current state contract](../hvo-install-contract.md#cameraagent-state-contract-baseline)
requires sites moving to `0.10.0-beta.1` from earlier releases to provision a
fresh instance on empty storage.

## Qualification Study Questions

The [CameraAgent study](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1607)
asked whether existing SQLite checkpoints plus pinned files and complete
mutable-state coverage can meet the invariant with less overall work than a
qualified filesystem snapshot on disposable Linux images. It considered the
alternative's provisioning, privilege, mount and crash-recovery costs and
whether one instance can revert independently of a running sibling and shared
catalog selections.

The study time-boxes the initial investigation/probe to roughly 60–90 minutes. Reuse
existing observations and test only the most promising alternative first.
Stop early if no credible net benefit remains. Compare total implementation and
maintenance complexity, dependencies/setup, operator steps, failure modes, test
upkeep, downtime and end-to-end upgrade/recovery time at a named state size;
record bytes/I/O, CPU/RSS and backlog effects when applicable. Faster snapshot
creation alone is not enough. Report a short keep/change recommendation, actual
commands/observations, setup costs and remaining uncertainty. A keep result
needs no manufactured implementation PR. No study result here is production
qualification, a release or permission to format a device.

## Proposed Regression Routing and Evidence Reuse

This proposal accompanied the earlier #1606 lifecycle and required separate
review for adoption. The required risk tiers and `development/v1` Preflight
and Build and Unit checks remain in force.
The [#1615 test-policy delta](../validation/upgrade-recovery-cost-1615.md#proposed-test-policy-delta-with-replacement-proof)
names exact retiring/replacement tests, separates process and backend savings,
and records measured versus unknown recurring cost.
`scripts/ci:classify` still selects affected local scope. This contract creates
no classifier lane or every-PR filesystem matrix.

| Trigger | Proposed recovery evidence |
| --- | --- |
| Lifecycle/admission/health decision, backend, mount/layout, DB-file reference contract, checkpoint/restore/journal/capsule or durability behavior changes | Full affected storage recovery campaign: contract section 6's single-instance/sibling proof, complete DB recovery files/payloads, catalog/key/identity pairing, every-writer fence, durable image pairing, interruption cuts and missing/partial/corrupt/space failures. Include CameraAgent unprotected failures and no downgrade/daily command. Qualify the exact changed topology/candidate; do not infer support for an untested filesystem. |
| Schema or configuration change affecting checkpoint contents or recovery invariants | Treat as a recovery-boundary change above; prove supported forward migration, restored old image on its own checkpoint, reference and capsule correctness. Current old-reader tests remain until replaced by reviewed policy. |
| Other code, UI or documentation changes with unchanged recovery boundaries | Focused affected tests plus existing mandatory gates. Reuse applicable recovery evidence with the original source/image/backend/kernel/mount/tool identities, state scale, checksums, invariant coverage and limits, and explain why the new diff cannot invalidate it. Missing or changed relevant identities require new evidence. |

The adoption PR records selector output, changed paths/boundaries, reused report
links and identities, checks actually run and remaining limitations. No unrun
test is a pass. New mandatory campaigns or any reduction of required checks
need their own reviewed policy/implementation change.
