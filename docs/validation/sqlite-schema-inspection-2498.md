# SQLite schema inspection (#2498)

At `e6399c1518b6d03dd89c87430a9bdd6374950239` the three owners read
`sqlite_schema` in type and name order. They disagree on which rows count
and how to compare them. [#2498](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2498)
kept all three production paths unchanged. The 31 cases at `a5354db2d03b59c14f7ff21015ad26f00db5604e`,
six Silo startup cases and 20 replacement cases characterize the original
code on disposable databases. Each versioned fixture starts with its owner's
version 1 schema and application ID (#2179). The installer column refers
only to the raw-ingress finding in preflight.

## Raw-ingress installer and startup comparison (#2515)

The comparison starts from [base `5464234b5`](https://github.com/HualapaiValley/HVO.SkyMonitor/commit/5464234b5ed5ecdd027c185d033966669e9e6db4).
[The issue and approval](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2515#issuecomment-7866608835)
require installer preflight to use the runtime's literal `sqlite_` prefix.
SQL `LIKE 'sqlite_%'` skipped both `sqliteXforeign` and `SQLiteXforeign`.
`GLOB 'sqlite_*'` leaves their schema rows visible to the installer's independent
fingerprint. The beta.6 final rollback check already uses that prefix. Optional
read indexes are accepted only with their recognized definitions.

`SchemaInspection_PreflightThenJournalStartupOnTheSamePath` supplies the same
disposable database path to installer `CameraAgentStatePreflight.Evaluate` and
runtime `SqliteRawCaptureJournal.InitializeAsync`. The test calls the installer
through the existing test-only assembly alias and passes a separate database
view so the raw boundary can be exercised without a live instance. It records
the raw-ingress finding, calls journal startup twice with fresh journal
instances, and closes pooled handles before reopening the committed state.
Separate SQLite connections inspect copies of the main and WAL files. For WAL-only
fixtures a main-only copy proves the foreign table is absent before WAL replay.
The two runtime projects keep independent production references and validators.

| Input | Base preflight | Fixed preflight | Journal startup and fresh reopen |
| --- | --- | --- | --- |
| Empty v0, IDs `0/0`, no objects | Compatible | Compatible | Creates v1 once; reopen retains canonical schema |
| v0 with `application_data` or `sqliteXforeign`, IDs `0/0` | Refuses v0 | Refuses v0 | Unsupported schema 0; row retained |
| Canonical v1, no optional indexes | Compatible | Compatible | Both opens succeed; schema and sequence retained |
| Canonical v1, seven optional indexes | Compatible | Compatible | Both opens succeed; seven definitions and sequence retained |
| v1 with `application_data` | Refuses v1 | Refuses v1 | Noncanonical schema 1; rows retained |
| v1 with `sqliteXforeign` or `SQLiteXforeign`, each closed, WAL without SHM, live WAL+SHM, checkpointed, and stray SHM | Compatible in all ten cases | Refuses v1 in all ten cases | Noncanonical schema 1; rows retained through WAL replay and fresh reopen |

For a v1 refusal the blocking finding is `raw-ingress-schema`, expected and
observed `1`, with the remedy “Restore a verified CameraAgent checkpoint or backup
to repair the raw journal.” Startup raises `InvalidDataException` with
“Raw ingress SQLite schema is not the canonical schema 1 definition; fresh install
required.” The v0 foreign-table control reports the same finding code, observed `0`,
with the remedy “This installation has an unsupported CameraAgent state contract;
fresh install required. Install 0.10.0-beta.1 or later as a new instance on empty
storage.” Startup raises `InvalidOperationException` with “Raw ingress SQLite schema
0 is unsupported (application ID 0); fresh install required.”

The v1 application ID is `0x48565249` (`1213616713`). The observed foreign schema
SQL is `CREATE TABLE application_data(value TEXT)`,
`CREATE TABLE sqliteXforeign(value TEXT)`, or `CREATE TABLE SQLiteXforeign(value TEXT)`,
each holding `keep-foreign`. All v1 inputs also hold `keep-agent:37` in
`raw_capture_sequences`. The comparison hashes the unfiltered JSON array of
`type,name,tbl_name,sql` rows sorted by type and name. Schema hashes and both
sentinels survive each refused open and the fresh reopen. Successful v1 startup
also synchronizes lane state, so its durable bytes can change while its schema,
indexes and sentinel stay the same.

Preflight leaves the main and committed WAL hashes and file set intact for every
fixture. Some read-only opens can update live SHM reader marks. Preflight leaves
the five-byte stray SHM (`stray`) intact. The separate writable runtime probe
can create a WAL index and an empty WAL even when it refuses schema 1. The
original main and committed WAL bytes survive the refusal while the handles
are held. Last close can checkpoint the already-committed foreign table and
sentinel into the main file and remove the WAL and SHM. A fresh open then sees
the same schema and rows. No rollback journal is created by the comparison.

The lifecycle tests exercise upgrade and rollback with a disposable installed
instance and a fake process runner. An incompatible raw boundary stops the
operation at preflight, before capture pause, backup, container stop or image
replacement. This prevents the installer from handing an incompatible file to
a new process during the image change. The operator can preserve the original
and choose a verified checkpoint or backup. No live installation or restart loop
was exercised.

### Hash receipts from disposable runs

The schema column contains full SHA-256 digests of the recovered schema before
startup. Both runs produced the same schema digest for each input.

| Input | Schema SHA-256 |
| --- | --- |
| Empty v0 | `4f53cda18c2baa0c0354bb5f9a3ecbe5ed12ab4d8e11ba873c2f11161202b945` |
| v0 with `application_data` | `711098ea873599a92ec7ab5ab827ec093a723898d92d6b9068e5bc67eeed35ba` |
| v0 with `sqliteXforeign` | `d4ba965c837297ce927a6f656f0dfd20e3cfe7bd809db42f06d5ae5e22b4f258` |
| v1, no read indexes | `d2c413228cbcedfccb59de76cf4b3605c7710e6759f14ea283180889ca3b0070` |
| v1, seven read indexes | `061fcab369f3a16dad67127201e782274992e00e61d37ebe7bae226a33c76d5f` |
| v1 with `application_data` | `772c606e12f10f2125505102d433be5f21ac578f5b9e43c17cb358cee0edd76d` |
| v1 with `sqliteXforeign`, all five layouts | `4551487a2efaf8ddab7dc424afbbfe049254b19313a6af4a6d7832f5691a0be5` |
| v1 with `SQLiteXforeign`, all five layouts | `77cb25cf373036a0a3a197a67b1ae0127c56180ba520d368c6b8ba779cc1b1d7` |

The sample below records the preflight input, which is byte-identical at its
return, and the reopened main after the test deliberately closes the final
SQLite handle. The file digest varies with the fixture's timestamps and WAL
salts. The complete sixteen-case traces at each phase, including owner and
mode on Linux, are retained in `base-replay.trx` and the focused runtime TRX
under the [gate ledger](/srv/dev/work/artifacts/argus-2515-validation/GATE-LEDGER.md).

| Run and example | Main SHA-256 before and after preflight | WAL SHA-256 before and after preflight | Main SHA-256 after last close |
| --- | --- | --- | --- |
| Base, `sqliteXforeign`, WAL without SHM | `700ef24a920037eb2d93e0b32f7c54f7c8cfcfb29ee0529d78561de1b633c621` | `5ef68d0719d795517c8c1dadb0be7eb0b7dd1bb2368795d503c0857549226e89` | `117c4deecac94db50adf767f1946c6e59ad9920c5732f608fb6c26c48b83ff11` |
| Fixed, `sqliteXforeign`, WAL without SHM | `da1441b24a79ad04f9e31005809d6a2e7fa402c18b5c5f3741ca4cfa464f54ff` | `f008448925012fd89156b3e5435864faeeb24b53f208c094f0685bd5ee1958a5` | `b444fb4f0f7e31fddd6cdd3970e04095fd85955b93f4712719dd41f4a55cc82b` |
| Base, `SQLiteXforeign`, live WAL+SHM | `a4d5aa25d09a8167298a03390f7625bdeecd7cde1bf088442d193d25346eb41d` | `859c8a0e27592819d26fc8a7366c15ec63ae52475b23823d56c59914e55ce62c` | `3ff9f5b407f6c1baec9fb433fb25f0bbe206d0dc1e3fe5cfeadd548cb89eea1b` |
| Fixed, `SQLiteXforeign`, live WAL+SHM | `dc63b919ada665678501dbd7c8d22021148a5910fc8467555dca1e1ddc2df313` | `6277d923c0ae0bebd92ca827418870d0a85c24f6d01adcd0a4fa1c7609271b23` | `ccfc592634754ce6d8c5e35afef39a0a58f065ffb991d28dae1b9c0134a2eadc` |
| Fixed, `sqliteXforeign`, checkpointed | `37af3701e8aa190a65026fa23a921522c478b8e9b756a72a6888ce2fd3aa9d63` | `absent` | `37af3701e8aa190a65026fa23a921522c478b8e9b756a72a6888ce2fd3aa9d63` |
| Fixed, `SQLiteXforeign`, stray SHM | `ee68ec606aef4f312b94a12f4d0283de7fb92904d21197462535c30f051a9f94` | `absent` | `ee68ec606aef4f312b94a12f4d0283de7fb92904d21197462535c30f051a9f94` |

The reversal test calls the stopped-journal helper directly with the seven
original indexes. The foreign-table refusal raises “The stopped raw journal
must have canonical Schema 1 before reversing read indexes.” A second
fixture removes a shared processing index so the raw check succeeds and
the beta.6 processing check fails after the drops. Both leave the original
database bytes and seven read indexes intact, and a new transaction can start
on the same connection. A supported indexed upgrade preserves all seven
indexes. A supported rollback verifies the strict raw fingerprint and beta.6
processing definition after removing the seven, before starting the retained
image in the lifecycle fixture.

## Current Silo protection (#2511)

Silo checks the committed schema and binding before startup, rebuild,
replacement and recovery. An ordinary foreign table and `sqliteXforeign`
both cause refusal. An unversioned input reports `unversioned schema objects`.
An extra object in a previously accepted v1 database reports `a drifted schema`.
Neither the version nor a verified replay prefix permits replacing that file.
The [compatibility decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2511#issuecomment-7658499068)
requires [manual preservation of originals](../runbooks/cameraagent-silo-runtime.md#preserve-a-refused-silo-database).
The installer and journal retain their own policies.

The 37 Silo rows below keep the original inputs. Both wildcard rows in the
admission comparison now require the same diagnostic as the ordinary name.
All six startup, twelve rebuild or pending replacement and four split retirement
rows must refuse and retain the input through a fresh open. That includes a
committed WAL whose table and row are invisible in the main file alone.
The four bound, empty and mismatched controls still distinguish installation,
restoration and refusal. A valid rebuild exercises both swap boundaries.

Additional tests check installed readiness and catalog initialization with
a pending replacement, after retirement and after installation while the
retired copy remains. A live reader can advance SQLite WAL read marks.
Paired read-only controls on a one-frame WAL bound that observation to
byte 104 of live shared memory. All other bytes and names must match,
including stale shared memory and every durable sidecar. See the
[recovery cases](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2511#issuecomment-7664129587)
and the [retry observations](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2511#issuecomment-7660994587).

## Historical comparison before #2511

The following tables record the old behavior on disposable files at
[`f59713ebc225737b50f9969a1331f85f2c083e33`](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/f59713ebc225737b50f9969a1331f85f2c083e33/docs/validation/sqlite-schema-inspection-2498.md).
[Linux validation of `9f0b8ca7e1f11704fa7771096da6cf6374dca3fb`](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2498#issuecomment-7663393869)
recorded the original test identities and seven losses before
[the merge](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2510#issuecomment-7665019531).
The preservation requirements above supersede the old Silo adoption and loss outcomes.

| Input | Installer | Silo catalog | Raw journal |
| --- | --- | --- | --- |
| Empty file | Compatible, leaves it empty | Inspect returns false, startup creates v1 | Creates v1 once, restart retains the fingerprint |
| Current baseline | Compatible | Inspect returns true, opens | Restarts without creating schema |
| Unversioned with `application_data` | Fresh install required | Inspection and startup refuse unversioned objects, including both recovery cases below | Unsupported schema 0 |
| Unversioned with `sqliteXforeign` | Fresh install required | Inspection returns false. Startup refuses without sidecars and adopts with stray SHM or committed WAL | Unsupported schema 0 |
| Baseline plus `application_data` | Restore checkpoint or backup | Drifted schema | Noncanonical schema 1 |
| Baseline plus `sqliteXforeign` | Compatible despite the journal startup risk ([#2515](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2515)) | Accepts and keeps the row | Startup refuses noncanonical schema 1 |
| Short non-SQLite bytes (`not a database`) | Unreadable, stop and rerun | Not an SQLite database | SQLite error 26 |
| Main v1, committed v2 only in WAL | Reports v2, fresh install required | Refuses v2 | Refuses v2 |
| Main v2, committed v1 only in WAL | Compatible | Opens v1 | Opens v1 |

The base installer could report compatibility for a v1 schema the journal refuses.
The table summarizes separate disposable tests. The #2515 section above records
the follow-up same-file sequence.

### Historical Silo catalog inspection and writable startup

Each of the six cases calls `SiloSqlite.InspectAsync` on the source and
then starts two fresh `SiloCatalogIndex` instances with `InitializeAsync`.
Both header identifiers start at zero. Each table holds a single `keep` row.

| Table | Sidecar | Private inspection | First startup | Reopen |
| --- | --- | --- | --- | --- |
| `application_data` | None, stray `-shm` or committed `-wal` | Refuses | Refuses | Refuses |
| `sqliteXforeign` | None | False | Refuses | Refuses |
| `sqliteXforeign` | Stray `-shm` | False | Adopts | Opens v1 |
| `sqliteXforeign` | Committed `-wal` | False | Adopts | Opens v1 |

Independent copies show an empty schema in the WAL fixture's main file alone
and the table and row after WAL replay. The stray `-shm` contains only
`stray`, with the table already in the main file. Inspection and every
refusal preserve the source file set and exact bytes. Refusals report
`SiloFormatRefusedException` with `unversioned schema objects`.

On the old adoption path, writable startup changed the main file,
retained the foreign table and row, added the catalog schema, stamped
`0x48534349` and version 1, and wrote the format, storage binding, zero
cursor and genesis authority. Only the WAL-mode main file remained after
close. Inspection then returned true. Both that inspection and a second
startup left the closed file byte-identical.

### Historical Silo catalog rebuild and interrupted replacement

**Release risk under [#2511](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2511#issuecomment-7657364546).**
The original implementation deleted the only copy of the foreign table and
its `keep` row in the target directory. This included a sidecar-free file
that ordinary startup refused.

The twelve comparisons use the same six unversioned inputs as startup.
`SiloCatalog.RebuildAsync` has valid empty writer evidence.
`SiloCatalogFiles.RecoverAsync` starts with a complete, bound
`.replacement` captured from a separate rebuild interrupted at
`AfterReplacementReady`. Both calls ignored a false live inspection result.

| Live table | Sidecar | Rebuild | Recovery with replacement | Fresh catalog open |
| --- | --- | --- | --- | --- |
| `application_data` | None, stray SHM or committed WAL | Refuses | Refuses, keeps replacement | Refuses |
| `sqliteXforeign` | None | Replaces, loses row | Replaces, loses row | Opens empty v1 |
| `sqliteXforeign` | Stray SHM | Removes SHM and replaces, loses row | Same loss | Opens empty v1 |
| `sqliteXforeign` | Committed WAL | Removes retired main and WAL, loses row | Same loss | Opens empty v1 |

- Inspection preserves the source. All ordinary-table refusals report
  `unversioned schema objects`. The exact diagnostic, file names and
  bytes, including sidecars and any pending replacement, survive restart.
- At replacement readiness the original bytes are intact. At retirement
  the same bytes are in `.retired` and, if present, `.retired-wal`.
  Stray SHM is gone. Rebuild returns genesis to tail with no anchor,
  prefix end, unknown interval or unproven publications.
- Direct recovery returns with only the sealed replacement as the catalog,
  still in DELETE mode. First open switches it to WAL. Rebuild already
  opens it before returning. Closed bytes match independent reference
  images at each boundary and across fresh opens. The unfiltered schema
  contains only v1 definitions. The five metadata rows, zero cursor and
  genesis authority match the binding. There are no journal records,
  publications, foreign tables, retired copies or catalog sidecars.
- Four controls move only the main to `.retired`, leaving the committed
  WAL at the live name. With or without a replacement, `application_data`
  in that WAL leads to refusal. For `sqliteXforeign` without a replacement,
  recovery refuses the retired copy as `an empty or unproven catalog`.
  With a bound replacement it discards both files and the row.
- Four further controls verify installation over a valid catalog,
  restoration of a bound retired copy, refusal of an empty replacement
  and `silo.binding-mismatch` for a different instance. Refusals preserve
  all file names and bytes through another open.

The macOS ARM64 cases compare closed files and repeat root acquisition
in one process. Directory sync is a no-op there. The independent Linux
probe in #2511 also found loss on sidecar-free rebuild and pending
replacement recovery. These observations do not establish crash durability.

## Why the checks stay separate

`LIKE 'sqlite_%'` treats the underscore as one arbitrary character.
`GLOB 'sqlite_*'` requires the underscore itself. Changing either filter
changes at least one decision above.

- Deployment.Cli counts objects and selects fingerprint rows with GLOB.
  It hashes length-prefixed fields, excludes selected objects
  and separately requires `silo_raw_admissions`. In the #727 copy barrier
  case, a checkpoint and last close remove the WAL between copies. The
  observed version matches both the committed WAL and the checkpointed
  main file. This leaves retained WAL, generation mismatch, distinct
  outcomes across retries and retry exhaustion untested by that case.
  [#2512](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2512)
  tracks those cases across snapshot readers and valid-header page
  damage at the three admission boundaries.
- The original Silo startup used GLOB for one pre-open check and LIKE
  for private inspection and creation. The versioned comparison also
  skipped null SQL. Under #2511 the same Silo schema check governs
  inspection and transactional validation. It compares the ordered
  definitions, including implicit indexes, with SQLite's output for the
  supported DDL and recognizes specific engine-maintained tables. An
  arbitrary name prefix never hides a user object.
- `SqliteRawCaptureJournal` uses GLOB throughout, normalizes the SQL,
  compares definitions by name and permits specified shared objects.
  The initial read uses one deferred read-only snapshot with checkpoint on
  close disabled (#722). Writable startup owns its own identity recheck,
  WAL configuration and lane policy transactions.

A literal-prefix emptiness check alone cannot verify a v1 schema. Deployment.Cli links selected
source files but has no project reference to CameraAgent.Common. Linking
another file would still require an independent frozen fingerprint and
distinct copy and retry rules.

The two runtime definition scans share a column list, ordering and reader
iteration. They need different predicates, row encoders and collection
semantics, including synchronous canonical reads and cancellable reads on
an existing connection. Sharing the loop would remove no validation step.
Keep admission, diagnostics, connections, locking and recovery local.

## Reproduction

Run from the repository root with the pinned SDK. On Apple silicon append
`-r osx-arm64` to each command to select native SQLite for these focused tests.

```sh
dotnet test tests/HVO.SkyMonitor.Deployment.Cli.Tests -c Release \
  --filter 'FullyQualifiedName~RawIngressSchemaInspectionTests'
dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests -c Release \
  --filter 'FullyQualifiedName~SiloSchemaInspectionTests|FullyQualifiedName~SchemaInspection_'
```

Before #2515 the focused matrix covered 12 installer, 37 Silo and 8 raw
journal cases. The #2515 addition runs the same-path sequence on Linux.
On refusal the tests compare diagnostics and durable main file and WAL
bytes. The raw journal may create an empty WAL or update volatile shared
memory read marks. Installer and Silo private inspection leave no new
sidecars beside the original. WAL fixtures copy committed pages before
closing a writer. This matrix excludes hot rollback journals, damaged
pages behind a valid header and physical power loss.
