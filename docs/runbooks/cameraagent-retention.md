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
