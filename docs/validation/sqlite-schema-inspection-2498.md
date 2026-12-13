# SQLite schema inspection (#2498)

At `e6399c1518b6d03dd89c87430a9bdd6374950239` the three owners read
`sqlite_schema` in type and name order. They disagree on which rows count
and how to compare them. The candidate keeps all three production paths
unchanged. The 31 cases at `a5354db2d03b59c14f7ff21015ad26f00db5604e`,
six Silo startup cases and 20 replacement cases characterize the original
code on disposable databases. Each versioned fixture starts with its owner's
version 1 schema and application ID (#2179). The installer column refers
only to the raw-ingress finding in preflight.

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

The installer can report compatibility for a v1 schema the journal refuses.
These are separate disposable tests. A same-file sequence and operator
impact remain with #2515. No installed restart loop was observed.

## Silo catalog inspection and writable startup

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

Adoption is an existing hazard. Writable startup changes the main file,
retains the foreign table and row, adds the catalog schema, stamps
`0x48534349` and version 1, and writes the format, storage binding, zero
cursor and genesis authority. Only the WAL-mode main file remains after
close. Inspection then returns true. Both that inspection and a second
startup leave the closed file byte-identical. This records existing behavior
without endorsing adoption or changing #2179.

## Silo catalog rebuild and interrupted replacement

**Release risk under [#2511](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2511#issuecomment-7657364546).**
The existing code can delete the only copy of the foreign table and its
`keep` row in the target directory. This includes a sidecar-free file
that ordinary startup refuses. The tests record this hazard on disposable
inputs. The preservation contract, compatibility decision and operator
recovery for existing files remain open before release sign-off.

The twelve comparisons use the same six unversioned inputs as startup.
`SiloCatalog.RebuildAsync` has valid empty writer evidence.
`SiloCatalogFiles.RecoverAsync` starts with a complete, bound
`.replacement` captured from a separate rebuild interrupted at
`AfterReplacementReady`. Both calls ignore a false live inspection result.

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

- Deployment.Cli counts objects with GLOB, then uses LIKE for the frozen
  fingerprint. It hashes length-prefixed fields, excludes selected objects
  and separately requires `silo_raw_admissions`. In the #727 copy barrier
  case, a checkpoint and last close remove the WAL between copies. The
  observed version matches both the committed WAL and the checkpointed
  main file. This leaves retained WAL, generation mismatch, distinct
  outcomes across retries and retry exhaustion untested by that case.
  [#2512](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2512)
  tracks those cases across snapshot readers and valid-header page
  damage at the three admission boundaries.
- Silo's pre-open probe for a sidecar-free zero header uses GLOB.
  A recovery sidecar routes startup through `SiloSqlite.InspectAsync`
  on a private copy. Both that check and the writable creation transaction
  use LIKE and overlook `sqliteXforeign`. A false result means the copy
  looks empty to that check. Versioned comparisons skip null SQL, compare
  exact delimited definitions in order and verify the metadata binding.
- `SqliteRawCaptureJournal` uses GLOB throughout, normalizes the SQL,
  compares definitions by name and permits specified shared objects.
  The initial read uses one deferred read-only snapshot with checkpoint on
  close disabled (#722). Writable startup owns its own identity recheck,
  WAL configuration and lane policy transactions.

Silo already uses `SqliteSchemaBaseline.CheckBeforeOpen` for the
sidecar-free probe. Reusing its literal-prefix emptiness test for private
inspection would change the decisions above. Deployment.Cli links selected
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

The 57 cases cover 12 installer, 37 Silo and 8 raw journal inputs.
On refusal the tests compare diagnostics and durable main file and WAL
bytes. The raw journal may create an empty WAL or update volatile shared
memory read marks. Installer and Silo private inspection leave no new
sidecars beside the original. WAL fixtures copy committed pages before
closing a writer. This matrix excludes hot rollback journals, damaged
pages behind a valid header and physical power loss.
