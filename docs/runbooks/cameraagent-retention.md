# CameraAgent retention and recovery

CameraAgent stores captures and products in the installed local Silo bucket.
An optional Silo archive can hold independently verified copies. The CameraAgent
SQLite catalog records searchable history and availability. The Silo journal
records publication and expiry against exact object versions.

## Capture and product retention

Use the [Silo retention runbook](cameraagent-silo-runtime.md#local-tier-retention)
to inspect and set age and pressure policy, review a dry run, and manage pins.
Silo honours required processing, calibration, restore, replay and other
durable holds when deciding whether an exact version is eligible for removal.

Silo evaluates each reference to a local object version. A matching
capture-profile rule replaces the role rule for that reference and becomes due
at the reference's publication time plus the configured maximum age. For an
unheld version with all references due, the planner selects `Expire`
(`expire-role`) if a capture-profile rule matches and all applicable rules
allow last-copy expiry, even when an archive copy exists. Otherwise, it selects
`Evict` (`verify-survivor`) when each reference has another cataloged copy.
Eviction requires a verified, protected archive survivor shared by the
references. If no survivor can be protected, the attempt can proceed as role
expiry when all rules authorize it.

For a due, unheld version with any reference that has only the local copy,
the planner selects `Expire` when all applicable rules authorize last-copy
expiry. Role rules express this through `allowLastCopyExpiry`. If authorization
is missing, the planner retains the version and reports the dry-run decision
`last-copy-policy-or-survivor-required`.

For new removal attempts, the sweep visits confirmed abandoned versions first,
then `Evict` candidates, then `Expire` candidates. The same order applies under
pressure. Within each decision it considers full payloads first, then display
payloads, then the remaining keys. Within each class it sorts by the latest
publication time of each version's references, oldest first, then by key and
version ID in ordinal order.

Admission pauses when Silo cannot make progress within its physical space
budget. Retention can resume pressure-paused admission after it observes
sufficient available space. Installer and operator pause controls still apply.

### Reclaim the oldest products under disk pressure

1. In CameraAgent Operations, check Silo free space and the `disk-pressure`
   alarm. Read the current policy and pins with `GET /` on the
   [retention routes](cameraagent-silo-runtime.md#local-tier-retention).
   Keep the original policy so you can restore it after reclamation.
2. In `POST /preview`, submit the policy you intend to apply, a current UTC
   `asOfUtc` and the observed pressure state as `underPressure`. Keep expiry
   held while reviewing a reclamation policy. To keep an age floor under
   pressure, use `maximumAge` and set `expireUnderPressure: false` for each
   affected role. A true pressure flag can make even a new publication due
   while admission is paused for disk pressure. Age-based expiry can also
   run at normal headroom. For `maximumAge`, Silo uses catalog publication
   time, taking `MAX(published_utc_ticks)` across all publications of each
   artifact revision. A repeated publication can move that revision's cutoff
   later, and every reference to a shared version must be due. Capture time
   and file mtime are unrelated to this age check.
3. Use the exact role names reported in the dry run. For these capture products, use
   `AnnotatedPreview`, `Combined`, `Preview`, `Calibrated` and `raw`.
   Review matching capture profiles because they override role rules. Set
   `allowLastCopyExpiry: true` only for roles whose last usable copy you can
   lose. Confirm that the proposed `expire-role` candidates are expendable
   and that any `verify-survivor` candidates have an available archive.
4. Submit the reviewed policy with `PUT /policy` and `expiryHeld: false`.
   `GET /dry-run` reads the saved policy. Pass the same `asOfUtc` and
   `underPressure` to compare it with your preview. The background sweep
   uses the current UTC time and live admission pressure, then checks for
   new holds, available custody and room in the physical reclamation budget
   before deleting each exact version. Watch the retention state and
   available filesystem space. When headroom recovers, restore the original
   policy or apply the intended ongoing policy.

The sweep emits `CameraAgent Silo retention evaluation` at Information level
on the first evaluation, after a sweep that ended before evaluating versions,
and whenever the result, pressure state, initial eligible count or set of
skip reasons changes. Each entry includes current counts for all active reasons.
Count changes within the same set of reasons alone are suppressed.

Initial plan skips use reasons such as `pin`, `metadata-hold`, `runtime-hold`,
`last-copy`, `role-without-rule`, and `younger-than-maximum-age`. Reasons
prefixed with `fence:` describe versions that were initially eligible and
then skipped while preparing, rechecking or issuing deletion. Examples
include `fence:pin`, `fence:expiry-held`, `fence:maintenance-held`,
`fence:publication-busy`, `fence:storage-lifecycle-busy`,
`fence:catalog-changed`, and `fence:survivor-unavailable`. Those versions
already count toward initial eligibility. A sweep can also stop before it
enumerates versions and report a state such as `expiry-held`.
`awaiting-physical-reclamation` means the sweep needs to see more physical
space reclaimed before issuing another delete.

In #2451, the preview used a one-day `maximumAge` and the applied policy used
`1.14:22:00`. At the same evaluation time, versions aged 24 hours up to
38 hours 22 minutes can become ineligible under the applied policy.
Both paths use the catalog publication time, including the latest recorded
publication of a repeated artifact revision. Every reference to a shared
version must be due. The earlier `no-eligible-versions` message also
covered candidates deferred before deletion, so the result alone did not
identify the blocker. [#2451](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2451)

## Startup and recovery

Configure the installed local binding under `CameraAgent:Silo`. Add
`CameraAgent:SiloArchive` when the site has a verified archive binding.
`CameraAgent:RawIngressRoot` identifies the writable application state
directory. It holds SQLite state and fsynced staging for admissions that have
yet to settle in Silo. Preserve the state and bucket together while recovering
acknowledged captures. Follow the
[Silo runtime runbook](cameraagent-silo-runtime.md) to evaluate the writer
binding, catalog readiness and committed history.

Install this release into fresh state with empty history. CameraAgent refuses
the former filesystem storage settings at startup.

The retired filesystem store used per-directory retention, daily file indexes,
and central delivery acknowledgements to release artifact outbox holds. Silo
retention evaluates configured roles and exact versions from the catalog and
uses the Silo hold and pin records. Existing filesystem captures and their
outbox journals are outside this release's recovery scope.

## Environmental Local History

The authoritative targetless environmental journal is
`<raw-ingress-root>/.environment/environmental-observations.db`. Back up
the database with its WAL and SHM files while CameraAgent is stopped or through
a SQLite-consistent snapshot. Never edit or remove those files while the host is
running.

The journal records observation history, source runtime and attempts, capture associations,
and durable on-demand commands. WAL, full synchronization, integrity checks, and path
confinement protect the store.

Retention applies age, count, byte, and batch limits. Active lineage and associations
for retained raw captures pin their observations. Once a capture is released and its
aged association is pruned, the observation can become eligible for removal.

Owner-authenticated environmental operations are:

- `GET /api/v1/operations/environmental/sources`
- `GET /api/v1/operations/environmental/attempts`
- `GET /api/v1/operations/environmental/history`
- `GET /api/v1/operations/environmental/history/{reference}`
- `GET /api/v1/operations/environmental/captures/{captureId}/associations`
- `POST /api/v1/operations/environmental/sources/{sourceId}/acquisitions`

Reads require operations-read authorization. The mutation additionally requires
owner operations-mutate authorization, antiforgery validation, actor identity,
and an `Idempotency-Key`. References and cursors are protected and bounded;
SQLite IDs, storage roots, hashes, actor IDs, credentials, and operation keys
must not appear in operator URLs or public health output. A full queue or active
same-source command returns `429`; same-key/different-payload conflict returns
`409`.
