# Backlog selection closeout for #1848

Live GitHub state checked on 2026-12-01 UTC against `development/v1` at
[`4148843`](https://github.com/HualapaiValley/HVO.SkyMonitor/commit/4148843ea70af9a9d37c7386c15399eb1a7ca8bb).
Of the 67 issues in the 2026-11-15 selection snapshot, 37 are now closed and 30 are still open.
All five native children are closed. The selection epic remains open for Roy's decision below.
[#1848](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1848)

## Completed selections

The issues below are **CLOSED** as completed and the PRs are **MERGED** into `development/v1`.
The closure and merge dates fall on the same UTC day in each row.

| Delivered work | Date (UTC) | Closed issue | Merged PR |
| --- | --- | --- | --- |
| Folded daily-summary maintenance wording into the existing changelog entry | 2026-11-16 | [#1833](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1833) | [#1852](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1852) |
| Updated the Manual browser corruption fixture to the then-current count ledger | 2026-11-16 | [#1835](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1835) | [#1851](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1851) |
| Documented daily-summary terminal skips and evidence limits | 2026-11-16 | [#1844](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1844) | [#1849](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1849) |
| Strengthened daily-summary isolation and history regression tests | 2026-11-16 | [#1843](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1843) | [#1854](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1854) |
| Clarified installer-busy diagnostics | 2026-11-16 | [#1846](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1846) | [#1855](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1855) |
| Preserved skipped-refresh diagnostics and prior still-run notes | 2026-11-18 | [#1832](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1832) | [#1891](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1891) |
| Isolated malformed stored window JSON during daily-summary maintenance | 2026-11-18 | [#1842](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1842) | [#1892](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1892) |
| Named listener mismatches in restart-required guidance | 2026-11-20 | [#1887](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1887) | [#1903](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1903) |
| Clarified v1 review publication and promotion-app instructions | 2026-11-20 | [#1888](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1888) | [#1904](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1904) |
| Preserved the original later-summary store failure in the Integration test | 2026-11-20 | [#1889](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1889) | [#1906](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1906) |
| Documented the OpenNGC license excerpt and preserved bundle identity | 2026-11-20 | [#1895](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1895) | [#1908](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1908) |
| Required a star catalog in the then-active LogicHost candidate verifier | 2026-11-20 | [#1896](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1896) | [#1905](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1905) |
| Verified restored OpenNGC fixtures against the approved catalog | 2026-11-20 | [#1899](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1899) | [#1907](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1907) |
| Showed the latest accepted measured plate solution on Current Sky | 2026-11-21 | [#1901](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1901) | [#1902](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1902) |
| Clarified GPS reader lifecycle and simultaneous cancellation | 2026-11-23 | [#1836](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1836) | [#1994](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1994) |
| Replaced real-time waits in installer health tests with a fake clock | 2026-11-24 | [#2070](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2070) | [#2076](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2076) |
| Introduced two CameraAgent Unit shards in Development v1 | 2026-11-25 | [#2072](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2072) | [#2092](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2092) |
| Aligned virtual focuser cancellation and added stale-callback coverage | 2026-11-25 | [#1837](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1837) | [#2102](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2102) |
| Delivered measured astrometry, pixel-to-sky mapping and optical alignment | 2026-11-27 | [#523](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/523) | [#2171](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2171) |
| Delivered Silo sky-condition storage profiles, compressed previews and retention holds | 2026-11-28 | [#1300](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1300) | [#2203](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2203) |
| Verified the shipped CameraAgent satellite step's exposure bounds and identity | 2026-11-30 | [#1839](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1839) | [#2246](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2246) |
| Bound separate satellite predicted-track layers to contributor exposures | 2026-12-01 | [#1393](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1393) | [#2259](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2259) |

The earlier satellite evidence-provenance and request-builder change merged on
2026-11-25. The precursor backlog audit closed on 2026-11-26.
[PR #2113](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2113) · [#1831](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1831)

### Closed native children of #1848

| Delivered work | Date (UTC) | Closed child | Merged PR |
| --- | --- | --- | --- |
| Skipped retired LogicHost suites in CI and local validation | 2026-11-24 | [#2048](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2048) | [#2051](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2051) |
| Removed retired CI jobs and classifier lanes | 2026-11-24 | [#2049](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2049) | [#2057](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2057) |
| Removed five retired LogicHost test projects | 2026-11-24 | [#2050](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2050) | [#2058](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2058) |
| Separated the Unit gates from Pi 5 performance work | 2026-11-24 | [#2060](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2060) | [#2066](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2066) |
| Removed the LogicHost application and delivery tooling | 2026-11-25 | [#2061](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2061) | [#2083](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2083) |

### Centered CameraAgent pipeline

The linked pipeline epic closed on 2026-11-26 with all eight native children closed. CameraAgent admits raw
exposures locally, closes windows over five planned slots and publishes a ready base with independently
published layer revisions. Current Sky advances on the base and the archive can reopen the exact revision.
Operations can read acquisition evidence independently of the displayed view, including the latest committed
exposure, buffer occupancy and journal holds for pending measurements and consumers.
[#1918](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1918) · [CenteredExposureRuntime.cs](../../src/HVO.SkyMonitor.CameraAgent.Common/RawIngress/CenteredExposureRuntime.cs)

| Delivered input | Date (UTC) | Closed issue | Merged PR |
| --- | --- | --- | --- |
| Single-exposure and centered stack views with retained layer revisions | 2026-11-22 | [#1922](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1922) | [#1963](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1963) |
| Base-first Current Sky and exact archive reopen | 2026-11-25 | [#1923](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1923) | [#2114](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2114) |
| End-to-end mono and color pipeline qualification | 2026-11-26 | [#1928](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1928) | [#2121](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2121) |

The cutover contract's parked-source table describes an earlier checkout. The three inputs above are now merged.
The Silo contract keeps local raw admission separate from publication, which verifies the exact stored versions
before a revision becomes visible. Holds protect dependencies, and the contract distinguishes the inputs needed
to reopen a revision from the inputs needed to recompute it. Qualification still has to verify the centered
inputs at the exact release source. [Silo cutover contract](cameraagent-silo-cutover.md) · [#1974](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974)

## Superseded directions

- **LogicHost and split-host delivery.** Standalone CameraAgent superseded the Step 100 network transfer and
  remote regeneration handoff. The host and its delivery tooling were removed on 2026-11-25 as recorded in the
  native-child table. The remaining source, contract, CI and docs references were removed on 2026-11-28.
  Earlier LogicHost verification is historical. [#1848](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1848) · [Closed #2178](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2178) · [Merged PR #2186](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2186)
- **Legacy upgrades and migration.** Roy's 2026-11-27 decision retired compatibility with earlier CameraAgent
  and LogicHost installs. The signed-upgrade and prior offline recovery follow-ups closed as not planned on
  2026-11-27. The legacy schema-8 surrogate test had merged and closed its issue on 2026-11-18, before the
  schema and test baselines were replaced. [#1964 decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964#release-scope-decisions-nov-27-2026) · [#1955](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1955) · [#1818](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1818) · [Closed #1845](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1845) · [Merged PR #1856](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1856)
- **Clean Silo cutover.** `0.10.0-beta.1` establishes `cameraagent-silo-state-v1`. Sites start with empty storage
  and a fresh instance. Silo is the sole capture and product storage backend, with an optional independent Silo archive.
  The filesystem backend, old retention service and one-time history import were removed. The optional import
  described in the earlier contract was delivered on 2026-11-27 and superseded by the clean-start decision.
  Lifecycle support for upgrades, reinstall and rollback begins with the new baseline.
  [#1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) · [Closed #1977](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1977) · [Merged PR #2168](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2168) · [Install contract baseline](../hvo-install-contract.md#cameraagent-state-contract-baseline)

| Delivered removal or baseline | Date (UTC) | Closed issue | Merged PR |
| --- | --- | --- | --- |
| Removed pre-baseline upgrade, reinstall, migration and rollback paths from installer and CLI | 2026-11-27 | [#2176](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2176) | [#2185](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2185) |
| Removed legacy filesystem storage, retention and import paths | 2026-11-28 | [#2177](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2177) | [#2200](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2200) |
| Baselined the CameraAgent database schemas | 2026-11-28 | [#2179](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2179) | [#2204](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2204) |
| Removed obsolete compatibility fixtures and reset coverage baselines | 2026-11-29 | [#2180](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2180) | [#2212](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2212) |

## Current owning issues

The release-tooling change for the beta tag merged on 2026-11-27. The power-loss qualifier correction merged on
2026-12-01. The open issues below still own their respective release, qualification, hardware and site evidence.
[Closed #2183](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2183) · [Merged PR #2184](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2184) · [Merged PR #2275](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2275)

| Remaining work | Open owning issues |
| --- | --- |
| Standalone Silo release scope and cutover | [#1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) |
| Populated, installed amd64 and ARM64 qualification of the exact beta artifacts | [#1974](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974) |
| Abrupt physical power-loss durability on an authorized disposable rig | [#2126](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126) |
| Canary rehearsal and separately authorized site installation and camera handoff | [#1975](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975) |
| Canary observation and site-authorized decommissioning of the obsolete installation | [#1976](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1976) |
| Operator UI and live Observing Day acceptance after the canary | [#1110](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1110) · [#1016](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016) |
| CI and standalone deployment validation, queue guard follow-ups and rolling review Lows | [#876](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/876) · [#1747](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1747) · [#2237](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2237) |
| ARM64 advisory qualification, physical camera soak and USB isolation, and physical celestial imaging acceptance | [#381](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/381) · [#288](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/288) · [#1166](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166) · [#1107](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1107) · [#1171](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1171) |
| GPS/PPS, motorized focus and physical environmental sources | [#1710](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1710) · [#1712](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1712) · [#158](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/158) |
| Whole-pipeline optimization and standalone profiling | [#1170](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1170) · [#244](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/244) |
| Measured source association, orbital inputs and propagation, transient correlation and satellite cadence qualification | [#526](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/526) · [#1391](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391) · [#527](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527) · [#529](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529) · [#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530) · [#1395](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395) |
| Optional sky layers, deep-sky presentation, catalog separation and independent catalog releases | [#1396](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1396) · [#1192](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1192) · [#1388](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1388) · [#1368](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1368) |
| Operator scripts, provisioning and platform qualification | [#1137](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1137) · [#1767](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1767) |
| Detection-gated raw retention and active-profile storage UI outside the beta scope | [#2182](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2182) |
| Runtime servicing, fireball V2 research, artifact formats and the extension platform | [#1208](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1208) · [#143](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/143) · [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141) · [#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140) |

## Owner decision for Roy

**Pending.** Record one of these choices on [#1848](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1848).

- **Archive the dated selection snapshot.** Preserve the November 15 inventory and this reconciliation as
  historical records. Once the reconciliation lands, close the epic as a planning record and use the owning
  issues above for implementation and acceptance.
- **Keep #1848 as a maintained index.** Leave it open and name who will refresh the selections, dependencies
  and owner links as they change. Keep the original inventory dated so readers can identify its historical scope.

Release approval and site authorization follow the owning issues under either choice.
