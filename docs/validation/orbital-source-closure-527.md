# Orbital data source qualification for #527

The 2026-12-06 milestone acceptance criteria govern this work. The reference
propagation, observer/time/EOP, illumination model comparisons and immutable
replay evidence are recorded in the merged offline qualification. Those
results remain scoped to the reference models and fixtures.
[Issue and acceptance discussion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-7466340691)
· [Offline reference qualification](orbital-reference-qualification-527.md)
· [Decision ledger](../planning/orbital-data-decision-527.md)

The original closure implementation merged in
[PR #2404](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2404).
It used the issue body and discussion as of 2026-12-06 UTC and started from `development/v1` at
`f5465a4998aa0e72bbaafe6dc44bf79ab863953f`. That implementation used HIGH
review risk and local validation tier C. The protected
profile is Development v1 / Preflight and Build and Unit.
`scripts/ci:classify pull_request` selected
`mode=full complete=false shared=true cameraagent=true delivery=true`
with the deployment lanes and docs fast path off. This classification
selects affected local lanes under the Development v1 profile.

## Live CelesTrak observation

One HTTPS GET of the documented CelesTrak `GROUP=active&FORMAT=CSV` resource
per eligible window, without conditional headers, redirects or retries.
Both observations use the same shared-egress budget. An HTTP status other
than 200 ends the sequence pending provider investigation. Window 1 used
an identity response and a 32 MiB limit. The raw CSV and headers are retained
outside source control.
[Usage policy](https://celestrak.org/usage-policy.php)
· [Fixed GP endpoint](../runbooks/orbital-elements-refresh.md#provider-policy)

| Field | Window 1 | Window 2 |
| --- | --- | --- |
| Local request start UTC | 2026-12-06 22:42:14.123561011 | 2026-12-07 00:42:20.796176416 |
| Local transfer complete UTC | 2026-12-06 22:42:15.605508038 | 2026-12-07 00:42:21.781468997 |
| HTTP | HTTP/2 200, 1.477165 s transfer | HTTP/2 200, 0.977345 s transfer |
| Response headers | `Date: Sun, 06 Dec 2026 22:42:29 GMT`, `Content-Type: text/plain; charset=UTF-8`, `Server: Microsoft-IIS/10.0`, `Content-Disposition: filename="active.csv"`, `Content-Length: 2558977`. | Same type, server and disposition. `Date: Mon, 07 Dec 2026 00:42:36 GMT`, `Content-Length: 2531874`. |
| Body bytes on the wire / decoded | 2,558,977 / 2,558,977 | 2,531,874 / 2,531,874 |
| SHA-256 of the downloaded bytes | `aa97bb56e19ae0bc91e54977627334512a25380b30438212f89443deff9cd69e` | `ae008d3d139dcf833a86a728a806082edd6ea42ceab62ebce350f469b29ba632` |
| Normalized payload bytes and SHA-256 | 21,853,467 bytes, `41F7FC262C7C1B1C926D77A01CD38B93579C080EFD9824FCC08D7FBF4DF4AA0E` | 21,826,420 bytes, `90F7A693825CB15A6A6C542DAFDF39028779DD140C90D66136704399350A8197` |
| Manifest bytes and SHA-256 identity | 1,817 bytes, `32A9C064F81851604618ADAB4711621FE98318985737BA208F2236E01D33DE79` | 1,817 bytes, `01BEFA514634C8300D0A1136DEEF512228F58D37778847BFC5887BB1D6162044` |
| Data rows / distinct NORAD identifiers | 16,930 / 16,930 | 16,930 / 16,930 |
| Six-digit identifiers | 1,132 | 1,132 |
| ISS by NORAD ID / Starlink by name prefix | 1 / 11,176 | 1 / 11,176 |
| Name contains ` R/B` / ` DEB` | 4 / 0 | 4 / 0 |
| Element epoch extrema UTC | 2026-11-19 03:18:24.319872 to 2026-12-07 06:26:48.824160 | Same extrema |

GP CSV omits source-asserted type and status for this group. The name counts
are report-only indicators. Both responses omitted Content-Encoding,
Last-Modified, ETag, Retry-After and provider generation time. The HTTP
Date above is the provider header. The elapsed time from Window 1
completion to Window 2 start was 7,205.191 seconds, so both observations
respected the two-hour floor. Both were whole-body transfers.
The Release CelesTrak normalizer processed the retained raw bytes offline
in 728 ms and allocated 80,028,456 managed bytes in one cold process.
It used transfer completion as retrieval UTC and verified the raw hash.

The two-window mean is 2,545,425.5 body bytes per request. A six-hour
schedule at that size transfers 10,181,702 bytes per day per eligible
egress. The two-hour ceiling transfers 30,545,106 bytes per day at the
mean or 30,707,724 bytes at the larger observed size. For `E` independent
eligible egresses, the maximum-size observed rate is `30,707,724 × E` bytes
per day. Protocol overhead and future response variation add to the site
budget. Local deterministic gzip estimates were 906,850 and 890,274 bytes.
Both observed bodies used identity coding.

Retention keeps at least the newest 12 manifests and those from the past
48 hours, plus protected references. The two distinct raw bodies,
normalized payloads and manifests occupy 48,774,372 bytes together.
At the two-hour ceiling, 24 distinct sets at the mean observed size
would occupy 585,292,464 bytes, including 61,090,212 raw bytes.
Identical whole-file hashes reuse raw and normalized files.
SQLite, quarantine and protected references also consume storage. The
per-snapshot limits are 32 MiB raw, 128 MiB normalized and 1 MiB manifest.
Space-Track keeps its own retention set and writes no rejected response
body. The live poll's decoded body was 18,914,808 bytes, 56.4% of the
32 MiB raw limit (33,554,432 bytes). At the hourly cap, 24 polls at that
size would use 453,955,392 decoded bytes/day (432.9 MiB/day or 454.0 MB/day)
per independently eligible account, against the 768 MiB/day decoded-body
ceiling. Wire transfer size and content coding were not separately recorded.
[Live Space-Track measurement](#live-space-track-verification)

The observed private set used 18,914,808 raw bytes, 42,510,729 normalized
payload bytes and 1,720 manifest bytes, totaling 61,427,257 bytes (61.4 MB
or 58.6 MiB). Default retention keeps the newest 12 sets plus those younger
than 48 hours. If every hourly set differs and has the observed size, 48
ordinary sets would occupy 2,948,508,336 bytes (2.95 GB or 2.75 GiB), before
protected references and SQLite storage.

### Window 2 comparison

Both responses contain the same 16,930 NORAD identifiers. The canonical
record-hash sets changed for 7,453 identifiers (44.0224%) and stayed
identical for 9,477, with zero additions or removals. Comparing raw CSV
values by identifier gave the same counts. This measures one update
interval. Any change in the normalized body creates a new payload file,
even when the snapshot retains many identical individual record hashes.

## Acceptance and test audit

| Criterion | Implementation and evidence | Status |
| --- | --- | --- |
| AC1 consecutive public observation | Two HTTP 200s, 7,205.191 seconds apart from Window 1 completion, same 16,930 identifiers, 7,453 canonical record-set changes and measured wire/retention reconciliation above. | Verified |
| AC2 wider objects, provenance and retention | `WideCsvRetainsAssertionsNumericalLineageAndSixDigitIds` covers explicit active/inactive classifications. The [live wide profile](#live-space-track-verification) published 32,420 objects with source provenance, retained six-digit IDs and excluded reused analyst identities. The live CSV omitted operational status. The fixture audit below covers private SQLite, retention, fallback and the public/private boundary. | Verified by fixtures and live population aggregates |
| AC3 optional per-operator Space-Track | The provider is disabled by default. Fixtures cover login/session handling, credential hygiene, cadence, halt, cancellation, restart and last-known-good selection. After the [CSV media-type fix](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2491), the [authenticated poll](#live-space-track-verification) activated the private snapshot with HTTP 200 and zero credential matches in the checked artifacts. | Verified by fixtures and one isolated authenticated poll |
| AC4 contract and evidence | The [contract](../contracts/orbital-elements-v1.md), [operator runbook](../runbooks/orbital-elements-refresh.md), [transient plan](../projects/fireball-transient-detection.md) and [decision ledger](../planning/orbital-data-decision-527.md) align with this audit of December AC1–AC4. The [October checklist](orbital-reference-qualification-527.md#offline-conformance) and [five issue-body exit criteria](#issue-527-exit-criteria-mapping) complete the evidence mapping. | Reconciled for coordinator review |

The final focused SDK 10.0.402 Release build completed with zero warnings or
errors. The orbital acquisition and planning selection reported 881
passes, zero failures and zero skips. It included 14 new Unit cases in
`SpaceTrackGpTests`, five new Integration cases in
`SpaceTrackRefreshIntegrationTests`, all three new
`PrivateGpPlanningSelectsWidePopulationAndRetainsProviderLineage` cases,
and the updated composition case.
Across 14 TRX reports the Docker-disabled solution Unit gate recorded 18,317 passes,
zero failures, and 251 skips under the catalog-absent local profile.
After validating the pinned HYG 4.4 production bundle, the qualified
delivery rerun recorded 3,573 CLI passes and 124 distribution passes,
with zero failures and 12 allowlisted skips. Replacing those two
initial results gives 18,554 unique Unit passes and 14 skips.
The solution Integration gate recorded 863 passes, zero failures and
zero skips. Included were 626 CameraAgent contract cases, 168 host
Integration cases, 60 acceptance cases, seven architecture cases and
two Astronomy cases.

The solution Debug and Release builds, final formatting verification,
package audit, changelog check, operations documentation audit and all
four CI-control guards passed. Coverage policy accepted the four
unchanged baselines. The first local aggregate merge recorded 91.4186%
line and 77.5480% branch coverage and failed the line gate. It also
reported 67 of 74 covered CameraGeometry lines despite the original
reports recording 73. Several hot CameraGeometry lines had raw
cross-report hit totals above the signed 32-bit range.

As a local diagnostic, copies of the original reports reduced each
nonzero hit count to one before merging, preserving zero hits and all
branch data. Filtering the 14 Unit inputs to the assembly list generated
by `scripts/coverage:development-v1 --settings` passed all 27 measurable
v1 file floors. CameraGeometry measured 73/74 lines and 29/32 branches.
Merging 30 presence-normalized Unit, Integration and catalog-backed
delivery reports passed the aggregate and file floors at 92.1959% line
and 78.0126% branch coverage. The original count-based merge result
remains a recorded local validation limitation.

```bash
DOCKER_HOST="unix://${TMPDIR:?}/hvo-no-docker.sock" \
  dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj \
    --no-build --configuration Release \
    --filter '(TestCategory=Unit|TestCategory=Integration)&(FullyQualifiedName~.Orbital.|FullyQualifiedName~.OrbitalPlanning.)'
```

| Added test | Behavior guarded |
| --- | --- |
| `WideCsvRetainsAssertionsNumericalLineageAndSixDigitIds` | Normalizes active and inactive payloads, rocket bodies, debris, unknown classifications, the original GP row ID, six-digit IDs and canonical source binding. It excludes a reused-range analyst identity. |
| `InvalidOrUnusableWideCsvCannotPublish` | Refuses duplicate metadata, incompatible model metadata and bodies with only analyst, decayed or out-of-window records. |
| `LoginPostsOnlyToFixedOriginAndOnlyItsSessionReachesTheGpQuery` | Confines the form to the login route, binds the cookie to the fixed GP route and omits validators from evidence. |
| `RefusalAtEitherStepHaltsWithoutReadingTheBodyOrRetrying` | A login 429/503 or GP 302/401 ends the poll without another request or error-body read. |
| `MissingSessionAndSensitivePayloadNeverYieldSnapshotBytes` | Missing sessions and an echoed fixture value cannot become snapshot bytes. |
| `LoginFailureInHttp200DoesNotUseAnAnonymousCookie` | A documented JSON login refusal ends the poll even when a 200 response includes a cookie. |
| `SchedulerUsesStableOffBoundarySlotsAndRespectsDurableFloor` | Poll slots stay away from the hour boundary and a durable floor delays or skips a slot. |
| `PrivatePublicationAndHaltSurviveRestartWithoutChangingPublicReads` | Publishes and reloads a private wide catalog, preserves the public source, survives a 429 halt and respects the poll floor and planning staleness. |
| `CancelledAuthenticatedPollHoldsProviderAndDoesNotPublishOrQuarantineBytes` | Cancellation with an unknown provider outcome leaves a durable halt and no bytes in either publication or quarantine. |
| `HostCompositionMakesNoRequestWhenDisabledOrCredentialsAreAbsent` | The production registration performs no provider I/O or private initialization in either configuration and keeps the unkeyed reader on the public store. |
| `HostedResumeRequiresTheExactHaltAndKeepsTheSettlementFloor` | The hosted scheduler ignores an unrelated halt timestamp, resumes the matching halt once, observes the durable floor and halts on a new refusal. |
| `PrivateGpPlanningSelectsWidePopulationAndRetainsProviderLineage` | Planning selects inactive payloads, rocket bodies and debris from the private GP profile and reports the exact provider and dataset for the chosen record. |

`InfrastructureResolvesOneSharedOrbitalGraph` now also checks that the default
private catalog is disabled and that only the planning composition has a
dedicated reader. Existing CelesTrak coverage, parser identity, legacy JSON
replay, SQLite crash and retention cases still exercise the public path.
No existing test was removed. The new fixture scenarios use in-process HTTP
handlers.

### Delta1 regression coverage

Delta1 passed 1,197 CameraAgent Unit cases, 32 CameraAgent Integration cases
including the host tests, and 252 Astronomy orbital cases on SDK 10.0.402.
The 43 focused Space-Track cases are included in the CameraAgent totals.

| Criterion | Deterministic verification |
| --- | --- |
| AC2/AC3 current planning and offline recovery | `PrivatePublicationAndHaltSurviveRestartWithoutChangingPublicReads` checks that a halted catalog can still serve a fresh snapshot, then falls back to a more recent CelesTrak retrieval before the private element epoch is stale. The private manifest remains available by exact identity. `PlanningComparesRetrievalAgeAndElementEpochSeparately` checks the configured retrieval threshold and compares both timestamps against the public snapshot. |
| AC3 private storage and provider isolation | `RefusedPrivateDirectoryStopsTheHostedWorkerWithoutWritingOrHidingPublicData` checks disallowed paths, symlinks, physical capture overlap and permissive mode with a fixture client. `PrivateStoreRefusesCopiedPublicDatabaseBeforeCreatingItsLayout` checks the application ID refusal and compares the original database bytes and directory contents. `PublicStoreRejectsPrivateManifestBeforeCreatingAnyFiles` checks source binding before publication. |
| AC3 poll cadence and admission failure | `EverySeededPhaseKeepsTheWholePollWindowAwayFromProviderBoundaries` checks all 1,800 phase offsets. `HostedAdmissionFailureConsumesTheSlotAndRecoversAtTheNextOne` injects a SQLite admission failure, checks that no request or durable attempt was recorded, and advances the clock to the next slot. |
| AC3 session response handling | `OnlyTokenLengthCookieValuesCanTriggerSensitiveResponseHalt` checks a short auxiliary cookie and an echoed fixture session token. |

## Issue `#527` Exit Criteria Mapping

| Exit criterion from the [#527 issue body](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527) | Decision and qualifying evidence |
| --- | --- |
| 1. Provider/input format and license/redistribution decisions are explicitly approved. | Roy approved the primary CelesTrak GP CSV/OMM source, GP/OMM normalization, GP attribution, CelesTrak local use and redistribution limits, and the optional operator-private Space-Track supplement. Release bundles require approval for the exact data. Direct Space-Track data and derived outputs stay at the account holder's site. [Approved ledger rows](../planning/orbital-data-decision-527.md#decision-ledger) · [Attribution and permitted use](../planning/orbital-data-decision-527.md#attribution-and-permitted-use) · [Space-Track terms](../planning/orbital-data-decision-527.md#optional-space-track) |
| 2. Update/staleness/offline/security policies are explicit and testable. | The CelesTrak refresh policy sets the two-hour floor, halt and resume rules, and offline last-known-good behavior. The validity policy judges element age separately from retrieval age. October AC 3 covers durable admission, refusal, cooldown across restart, offline retention and validity. December AC3 fixtures cover Space-Track credential handling, cadence, halt, cancellation, restart and fallback. One authenticated poll proved private publication and found zero credential matches in the artifacts checked. [Durable refresh policy](../planning/orbital-data-decision-527.md#durable-acquisition-state-and-retention) · [Validity policy](../planning/orbital-data-decision-527.md#time-selection-and-uncertainty-policy) · [October AC 3](orbital-reference-qualification-527.md#offline-conformance) · [December AC3](#acceptance-and-test-audit) · [Live AC3 evidence](#live-space-track-verification) |
| 3. Propagator dependency or implementation direction is approved with reference tolerances. | The approved Production propagator and license row selects the pinned aholinch C# SGP4 core under the Unlicense. October AC 6 covers near-Earth and deep-space references, time/EOP and observer transforms. The Vallado TEME limits are 1e-6 km for position and 1e-8 km/s for velocity. [Propagator ledger row](../planning/orbital-data-decision-527.md#decision-ledger) · [October AC 6](orbital-reference-qualification-527.md#offline-conformance) · [TEME tolerances and results](orbital-reference-qualification-527.md#teme-propagation) |
| 4. Implementation issues have enough resolved inputs to proceed without choosing policy in code review. | The approved checkpoint gave #1402 the inputs for executable contracts and immutable fixtures. #528 used those contracts for durable acquisition and retention, and #529 used them for frozen-fixture propagation and projection. The #1391 backlog tracks the delivered refresh controls and pass layers. [Approved checkpoint](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/527#issuecomment-6275791471) · [#1402 contract handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1402#issuecomment-6278286204) · [#528 acquisition closure](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/528#issuecomment-6301176293) · [#529 propagation](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/529) · [#1391 backlog](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1391) · [#1392 refresh controls](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1392) · [#1393 pass and layer consumers](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1393) |
| 5. #143 and the transient planning document link the decision and dependency order. | #143 records the original #527 → #528 → #529 → #530 order and the later bounded approval for parallel #528 acquisition and #529 frozen-fixture propagation after #1402. #528 is still required for live integration. The transient plan links the approved decision ledger and the roadmap activation sequence. [#143 September decomposition](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/143#issuecomment-5498379975) · [#143 October activation](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/143#issuecomment-6274827692) · [Transient plan](../projects/fireball-transient-detection.md#satellite-software-activation-2026-10-19) · [Roadmap dependency order](../roadmap.md#bounded-satellite-and-sky-context-activation--2026-10-19) |

Two ledger dispositions sit outside #527 source qualification.

- **Physical and integrated qualification** remains **Unresolved**. Separate
  hardware and integration gates govern on-sky, cadence and target-resource
  evidence. [Qualification owners](../planning/orbital-data-decision-527.md#remaining-research-and-qualification)
- **Current planning snapshot precedence** has **separate approval unrecorded**.
  The implemented precedence rule remains gated on separate operator approval
  outside the #527 closure criteria. [Decision ledger](../planning/orbital-data-decision-527.md#decision-ledger)

## Live Space-Track verification

The isolated CameraAgent re-verification passed on `development/v1` at
`101e441c84790b27c5dff201f8de560eaa6e0f40`, the merge commit for
[PR #2491](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2491).
The earlier login succeeded, but the client rejected the GP response's
`application/csv` label. The fix accepts that label case-insensitively with
no charset or with UTF-8. The shared GP request sends
`Accept: text/csv, application/csv, text/plain; q=0.9`. The deterministic
`LoginPostsOnlyToFixedOriginAndOnlyItsSessionReachesTheGpQuery` cases cover
both `application/csv` variants. `UnexpectedGpMediaTypeHaltsAuthenticationWithoutReadingTheBody`
covers the halt on unsupported responses before body read.

The poll ran from `2026-12-11T13:45:00Z` to `2026-12-11T13:45:05Z`
(`4.998 s`) in a fresh, isolated mode-0700 store. The host stopped after
the first terminal poll. The closure query returned:

```text
('space-track', 'Activated', 200, 'orbital.activated', 32420, 32420, 18914808, 42510729, 'B1267F1156F2D85C1BFC07C716B7CD7D7CA5AB250FCDB9DD66DC3ABC21F338C7')
```

| Manifest field | Verified result |
| --- | --- |
| Publication | `published`, attempt 1 `Scheduled` → `Activated`, 0 quarantined |
| Profile and dataset | `space-track-gp-csv-v1`, `space-track:gp:on-orbit` |
| Retrieved UTC | `2026-12-11T13:45:02Z` |
| Sizes | 18,914,808 raw bytes, 42,510,729 normalized payload bytes, 1,720 manifest bytes |
| Hash verification | Raw, payload and manifest SHA-256 hashes verified against the files. `manifest_sha256` is `B1267F1156F2D85C1BFC07C716B7CD7D7CA5AB250FCDB9DD66DC3ABC21F338C7`. |
| Epoch range UTC | `2026-12-01T13:59:05Z` to `2026-12-17T17:36:23Z` |
| Coverage | `Partial`. Known exclusions are `analyst-objects`, `decayed-objects`, `elements-older-than-ten-days`, `missing-records`, `restricted-objects`, `supplemental-gp` and `unpublicized-objects`. |

| Wide-profile population | Raw response rows | Published objects |
| --- | ---: | ---: |
| Payloads | 19,807 | 19,807 |
| Rocket bodies | 2,224 | 2,224 |
| Debris | 10,096 | 10,096 |
| Unknown type | 500 | 293 |
| **Total** | **32,627** | **32,420** |

The raw response had zero decayed rows and every row had security
classification `U`. All 207 excluded rows were unknown type in the analyst
range `80000–89999`. Zero objects in that range were retained. The snapshot
kept 1,635 six-digit catalog identifiers. The returned GP CSV omitted
`OPS_STATUS_CODE`, so the live result could not distinguish active and
inactive payloads. All 32,420 published objects, including all 19,807
payloads, were recorded with unknown operational status.

The credential scan found zero matches across the agent log, monitor log,
SQLite database, raw CSV, normalized payload, manifest and evidence summary.
The isolated store and temporary build artifacts were removed.

### Isolated verification procedure

An operator must provision the process environment with their own
`HVO_SPACE_TRACK_IDENTITY` and `HVO_SPACE_TRACK_PASSWORD` via non-persisting
secret injection. Use the account on one polling authority. Allow the
CameraAgent process to reach the first eligible seeded slot, which can
take up to one hour on a fresh store. A credential should never be
provided or displayed in shell commands, output or the issue.

In an isolated development CameraAgent configuration, set
`SPACE_TRACK_PRIVATE_DIR` to an existing mode-0700 directory outside
capture roots. Run the previously built Release host with the provided
process environment:

```bash
CameraAgent__OrbitalElements__Enabled=false \
CameraAgent__OrbitalElements__SpaceTrack__Enabled=true \
CameraAgent__OrbitalElements__SpaceTrack__PrivateStoreDirectory="$SPACE_TRACK_PRIVATE_DIR" \
  dotnet run --project src/HVO.SkyMonitor.CameraAgent/HVO.SkyMonitor.CameraAgent.csproj \
    --configuration Release --no-build --no-launch-profile
```

After one terminal poll, verify the durable result locally:

```bash
sqlite3 -readonly "$SPACE_TRACK_PRIVATE_DIR/orbital-elements.db" '
SELECT p.provider, a.outcome,
       CASE WHEN a.retrieved_utc_ticks IS NOT NULL THEN 200 ELSE a.http_status END,
       a.reason_code,
       s.record_count, s.object_count, s.raw_length_bytes,
       s.payload_length_bytes, s.manifest_sha256
FROM orbital_provider_state AS p
JOIN orbital_attempts AS a ON a.attempt_sequence = p.attempt_sequence
LEFT JOIN orbital_snapshots AS s ON s.manifest_sha256 = p.active_manifest_sha256;'
```

Require a successful HTTP 200 publication and inspect the manifest and
categorical counts locally for the wide profile. Verify whether the
returned schema includes operational status, and retain unknown counts
where it does not. Record only approved aggregate evidence. A refusal
or authentication failure must leave the provider halted. Stop the
development host after the first terminal poll. Follow the runbook before
resuming any halt. [Space-Track configuration and recovery](../runbooks/orbital-elements-refresh.md#optional-space-track-credentials-and-private-storage)
