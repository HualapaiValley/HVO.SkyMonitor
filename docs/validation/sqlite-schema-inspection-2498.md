# SQLite schema inspection (#2498)

At `e6399c1518b6d03dd89c87430a9bdd6374950239` the three owners read
`sqlite_schema` in type and name order. They disagree on which rows count
and how to compare them. The candidate keeps all three production paths
unchanged. The tests at `a5354db2d03b59c14f7ff21015ad26f00db5604e`
characterize the original code on disposable databases using the version 1
baseline (#2179). Each versioned fixture starts with its owner's
schema and application ID. The installer column refers only to the
raw-ingress finding in preflight.

| Input | Installer | Silo catalog | Raw journal |
| --- | --- | --- | --- |
| Empty file | Compatible, leaves it empty | Inspect returns false, startup creates v1 | Creates v1 once, restart retains the fingerprint |
| Current baseline | Compatible | Inspect returns true, opens | Restarts without creating schema |
| Unversioned with `application_data` | Fresh install required | Unversioned objects | Unsupported schema 0 |
| Unversioned with `sqliteXforeign` | Fresh install required | Inspect returns false, sidecar-free startup refuses unversioned objects | Unsupported schema 0 |
| Baseline plus `application_data` | Restore checkpoint or backup | Drifted schema | Noncanonical schema 1 |
| Baseline plus `sqliteXforeign` | Compatible | Accepts and keeps the row | Noncanonical schema 1 |
| Malformed bytes | Unreadable, stop and rerun | Not an SQLite database | SQLite error 26 |
| Main v1, committed v2 only in WAL | Reports v2, fresh install required | Refuses v2 | Refuses v2 |
| Main v2, committed v1 only in WAL | Compatible | Opens v1 | Opens v1 |

## Why the checks stay separate

`LIKE 'sqlite_%'` treats the underscore as one arbitrary character.
`GLOB 'sqlite_*'` requires the underscore itself. Changing either filter
changes at least one decision above.

- Deployment.Cli counts objects with GLOB, then uses LIKE for the frozen
  fingerprint. It hashes length-prefixed fields, excludes selected objects
  and separately requires `silo_raw_admissions`. Its private recovery copy
  retries when a writer checkpoints between copying the main file and the
  WAL (#727). It has no project reference to CameraAgent.Common.
- Silo's pre-open probe for a sidecar-free zero header uses GLOB.
  `SiloSqlite.InspectAsync` works on a private copy. Its transaction and
  the creation transaction use LIKE. Versioned comparisons skip null SQL,
  compare exact delimited definitions in order and verify the metadata binding.
  A false inspection result means the copy looks empty to that check.
- `SqliteRawCaptureJournal` uses GLOB throughout, normalizes the SQL,
  compares definitions by name and permits specified shared objects.
  The initial read uses one deferred read-only snapshot with checkpoint on
  close disabled (#722). Writable startup owns its own identity recheck,
  WAL configuration and lane policy transactions.

For definition scans, the two runtime stores share the column list,
ordering and basic reader iteration. A shared reader would still need
separate predicates, row encoders and collection semantics. It would also have to preserve both
synchronous canonical reads and cancellable reads against an existing connection. There is no
shared validation step to remove. Keep admission, diagnostics, connections,
locking and recovery local to each owner.

## Reproduction

Run from the repository root with the pinned SDK. On Apple silicon append
`-r osx-arm64` to each command to select native SQLite for these focused tests.

```sh
dotnet test tests/HVO.SkyMonitor.Deployment.Cli.Tests -c Release \
  --filter 'FullyQualifiedName~RawIngressSchemaInspectionTests'
dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests -c Release \
  --filter 'FullyQualifiedName~SiloSchemaInspectionTests|FullyQualifiedName~SchemaInspection_'
```

The 31 cases compare diagnostics and durable main file and WAL bytes on
refusal. The journal may create an empty WAL or update volatile shared
memory read marks. The installer and Silo private-copy cases require no new
sidecars beside the original. The WAL fixtures copy committed pages before
closing a writer, without simulating physical power loss.
