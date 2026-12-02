# Epic #1110 closeout verification matrix

**Open.** Six of the seven original groups shipped. Observing Day live acceptance is the only open original child. Epic closeout also needs a real-data acceptance or operator disposition for each of the eight prototype mapping rows. This audit binds shipped code and fresh targeted Unit results to `development/v1` at `7f88927b2bc1f53e05d141be351f6b955a58ae9a`. Issue and branch records were checked on 2026-12-02 UTC. [Epic #1110](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1110) · [Audited commit](https://github.com/HualapaiValley/HVO.SkyMonitor/commit/7f88927b2bc1f53e05d141be351f6b955a58ae9a)

For each prototype mapping row below, capture the pinned reference and production before/after views at 1440×900 and 390×844. Use the same real data for both production views. Record the build, data identities, expected and observed behavior, and permissions, empty, unavailable and retry states where the page supports them. Compare layout and interactions in `hvo-dark`, including keyboard focus, and retain the measurements and images in the evidence packet. [Prototype mapping #987](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/987) · [Pinned prototype](https://github.com/HualapaiValley/HVO.SkyMonitor/tree/b9da049ed4e1d06f9c73c5652d4ff73e392f067e/docs/prototypes/pipeline-operations)

## Delivery matrix

Merged PRs in this table are in the audited commit's ancestry. The Unit counts refer to the Linux run below.

| Group or page | Delivery record | Shipped Razor pages, endpoints and contracts | Unit passes |
| --- | --- | --- | ---: |
| Archive Captures and Events | **Complete.** Issues #991, #1013, #1023 and #1024 via [PR #1114](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1114) (`de18e41c0`). Archive fit and catalog stars #1117 via [PR #1121](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1121) (`91d912f35`). | `GalleryPage` and `GalleryDetail` at `/gallery` and `/gallery/{CaptureId:guid}`. `TransientPage` and `TransientDetail` at `/transients` and `/transients/{CandidateId:guid}`. Protected gallery reads resolve exact capture, thumbnail and presentation IDs. The archive-card and transient projections carry retained run and source evidence, bounded range/calendar and local assessment authority. [Archive behavior](../validation/issue-991-archive-events.md#behavior-and-authority) | 86 |
| Current Sky fidelity | **Complete.** Issue #1035 via [PR #1119](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1119) (`6bcf4c940`). | `CurrentSkyPage` at `/`. `GET /api/v1/operations/gallery/current` and `/api/v1/operations/gallery/{captureId:guid}/presentation` support retained frame facts, captured location, and the layer overlay. UI handles historical capture selection, unavailable layers and fullscreen focus return. [Current Sky evidence](../validation/issue-1035-current-sky.md#captured-location-and-live-history-verification) | 226 |
| Pipeline Run fidelity | **Complete.** Issue #1036 via [PR #1125](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1125) (`cb5d7e3f6`). | `ProcessingExecutionDetailPage` at `/operations/pipeline/executions/{ExecutionId:guid}`. Protected reads at `/api/v1/operations/processing-graphs/executions/{executionId:guid}` and its `/manifest` suffix expose the frozen execution. The run graph and inspector present admitted schedule, attempts, dependencies and artifacts with explicit unavailable facts. [Pipeline Run evidence](../validation/issue-1036-pipeline-run.md#honest-facts-and-missing-capabilities) | 40 |
| Nightly products and product pages | **Complete.** Still producers #993 via [PR #1128](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1128) (`e41336069`), detail #1022 via [PR #1132](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1132) (`67ab128df`), library #1021 via [PR #1150](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1150) (`7cc97ec39`), calendar/day adoption #1138 via [PR #1147](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1147) (`cf309114d`), compact viewer #1148 via [PR #1149](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1149) (`171d6b573`), and hourly/daily FFmpeg time-lapse #1130 via [PR #1158](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1158) (`3243c3327`). | `ProductsPage` at `/archive/products`, `ProductDetail` at `/archive/products/{ArtifactId:guid}`, `NightlyProductDetailPage` at `/archive/products/nightly/{ProductId:guid}`, `TimeLapseDetailPage` at `/archive/products/time-lapse/{ProductId:guid}`, and product displays on Calendar and Day. Protected `/api/v1/operations/still-products` and `/api/v1/operations/time-lapses` reads expose dates or days, exact product IDs, preview or video, and provenance. `INightlyProductCatalog` and `ICameraAgentTimeLapseCatalog` own durable state and lineage. [Detail](../validation/issue-1022-product-detail.md#implementation) · [Adoption](../validation/issue-1138-nightly-product-adoption.md#implementation) · [Thumbnails](../validation/issue-1148-nightly-product-thumbnails.md#implementation) | 221 + 20 recipes |
| Site time zone throughout the operator UI | **Complete.** Issue #1053 via [PR #1155](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1155) (`694513473`). | `CameraAgentSiteTime` supplies the clock and page formatting, including Current Sky, Archive, Events and Operations. The civil display follows the configured site IANA zone with a labeled UTC fallback. Schedule and automation edits handle DST folds and gaps. API, storage and calculation values retain UTC instants. [Issue #1053](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1053) | 111 |
| Observing Day live acceptance | **Open.** Earlier Day layout [PR #1054](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1054) (`04057729d`) and partial timeline/navigation [PR #1733](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1733) (`7307afab8`) are merged. See [the remaining acceptance](#remaining-observing-day-acceptance). | `ObservingDayPage` at `/archive/day/{DateText}`, `ObservingDayTimeline`, and the authenticated `/api/v1/operations/gallery/calendar` read. The page resolves the selected reporting period and projects the retained representative, schedule, coverage and product/candidate/run state. [Merged reconciliation](../validation/issue-1016-observing-day.md#criterion-audit) | 55 baseline |
| Focus manual sessions, part B | **Complete.** Issue #1017 part A via [PR #1080](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1080) (`03b582c83`) and part B via [PR #1129](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1129) (`f1dd30e4e`). | `FocusPage` at `/operations/focus` uses `ICameraAgentFocusUiService` and `ManualFocusSessionCoordinator` for bounded authorized preview, measurement, stop and save. The audited base also exposes protected history and export at `/api/v1/operations/focus-sessions` and `/{recordId}/export`. Physical motor and unattended qualification have their own scope. [Focus acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1017#issuecomment-5964010204) · [Part B completion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1017#issuecomment-5967298440) | 82 |
| Operations Overview | **Shipped.** Issue #992 via [PR #1075](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1075) (`57769528c`). The historical browser evidence was collected in-process pending operator visual feedback. Record real-data fidelity at desktop and phone widths or a signed disposition for this page. [Issue #992](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/992) | `operations.html` maps to `OperationsPage.razor` at `/operations`. The authenticated overview shows capture health, attention, active configuration, durable work lanes, operating facts and recent changes, with read-only navigation to the corresponding records. | 42 |
| Archive Calendar | **Shipped.** Issue #988 via [PR #994](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/994) (`deaa89fd2`). The #1016 protocol covers Day and Calendar return links. Record Calendar's own real-data fidelity at desktop and phone widths or a signed disposition. [Issue #988](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/988) | `calendar.html` maps to `ArchiveCalendarPage.razor` at `/archive/calendar`. The authenticated month grid shows retained day sessions and representatives, coverage, products, local candidates and navigation under the selected calendar version. | 33 |

Nightly prerequisites also shipped. Solar illumination #1131 went through [PR #1139](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1139), full-day samples #1134 through [PR #1140](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1140), versioned sunrise windows #1135 through [PR #1144](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1144), and typed windows and durable schedules #1136 through [PR #1145](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1145). A sunrise report date owns the period through the next sunrise. Legacy noon attribution remains available under its own version. The production time-lapse presets ship disabled by default. Wizard #1133 and the optional script adapter #1137 have separate scope. [Epic delivery record](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1110)

The Products Library delivery is closed with the heading and full screenshot, overlay and pixel-evidence boxes still unchecked in #1021. Carry those limits into owner review. The Unit results below establish behavior on the audited source. Release, installed-instance, historical visual and hardware evidence retain their original attribution. [Issue #1021](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1021) · [Library evidence](../validation/issue-1021-products-library.md#scope-and-acceptance-boundary)

## Remaining Observing Day acceptance

The Nov 27 decision moves #1016 to a **real night captured by the fresh Silo installation of release `0.10.0-beta.1` after the #1975 live canary**. #1964 withdrew the live-upgrade path for obsolete installs. The former backup blocker #1044 is closed `NOT_PLANNED`, and #998 and #1041 are closed. The #1975 record covers a disposable rehearsal with a locally built CameraAgent. Exact-release installed rehearsal and the authorized live canary remain pending. [#1016 scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016) · [#1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) · [#1044](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1044) · [#998](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/998) · [#1041](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1041) · [#1975 rehearsal](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975#issuecomment-7314506452)

| Source | Evidence boundary |
| --- | --- |
| Audited `7f88927` | Ships the #1054 layout whose preview was accepted, the #1733 timeline fragment fix, and subsequent Daily Summary and viewer work. The accuracy and return-link gaps in the merged reconciliation still inform the live check. [Merged Day reconciliation](../validation/issue-1016-observing-day.md) |
| Staged `agent/1016-observing-day-fidelity-data-and-ui` at `67f2992623cf659ede98cb8e67f12494cbe829f5` | AC1–AC6 software slice adds exact-day return links, evidence-based facts and observation-time queries, three primary product slots with separate Daily Summary, historical run names and retry behavior. The branch is outside the audited ancestry. Its owner evidence belongs to that branch. [Software handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016#issuecomment-7316897070) · [Staged correction](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016#issuecomment-7322572587) |
| Staged `agent/1016-observing-day-live-acceptance-protocol` at `69d13f4a5a663dbc49d6c7851fa0275dcea51c06` | AC7–AC9 procedure for the real-night freeze, comparisons, interactions and sign-off. This branch is also outside the audited ancestry. [Pinned protocol](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/69d13f4a5a663dbc49d6c7851fa0275dcea51c06/docs/observing-day/live-canary-acceptance-plan-1016.md) |

1. Obtain the authorized #1975 readiness receipt for a fresh `cameraagent-silo-state-v1` installation with one capture owner, authenticated readiness and committed new history. Verify `SHA256SUMS`, release provenance and the deployed `sha256` image digest. Resolve the actual merged AC1–AC6 commit and verify ancestry in the deployed source. Use approved compatible before and after readers on the same frozen new-layout snapshot. A missing reader or unmet prerequisite blocks the comparison. [#1975](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975) · [State contract](../hvo-install-contract.md#cameraagent-state-contract-baseline)
2. Freeze the same actual night, starting sunrise date, site zone, calendar version and half-open UTC window for both views. Retain the period identity, exact hero capture and artifact version/hash, schedule revision, product and job lineage, candidate/event/review records and bounded automation definitions and runs. Exercise explicit legacy noon with the configured site zone and use the isolated site-time harness below for UTC fallback. Record the prototype date/state and illustrative-ID mapping in the packet. [AC7 freeze](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/69d13f4a5a663dbc49d6c7851fa0275dcea51c06/docs/observing-day/live-canary-acceptance-plan-1016.md#ac7--freeze-the-real-day-and-capture-all-three-views)
3. Capture reference, production-before and production-after with viewport and full-page images at **1440×900** and **390×844**. Compare side-by-side, 50% alpha overlays and pixel differences. Apply the protocol's geometry limits (hero width ratio delta ≤0.10 and height ratio delta ≤0.20, headings ≤8 CSS px, timeline ≤2 CSS px, card edges/gaps ≤4 CSS px). Check the three primary slots and mobile order. Exercise real in-progress, partial, sparse/empty, unavailable and available states, evidence timing, exact navigation/return, retry/recovery and keyboard interaction. Record why a conditional state is unavailable with a hashed inventory. Qualify any small timeline marker through the equivalent 44×44 px candidate link. [AC8 measurements and interactions](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/69d13f4a5a663dbc49d6c7851fa0275dcea51c06/docs/observing-day/live-canary-acceptance-plan-1016.md#ac8--measure-fidelity-and-exercise-real-states)
4. Verify the #1016 packet with its own protocol and obtain the owner's AC9 decision. Keep #1016 and Epic #1110 open while live acceptance is outstanding. Epic closeout requires every original child and the desktop/phone prototype acceptance against real data to be evidenced or explicitly dispositioned by the operator. [AC9 sign-off](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/69d13f4a5a663dbc49d6c7851fa0275dcea51c06/docs/observing-day/live-canary-acceptance-plan-1016.md#ac9--packet-verification-and-owner-sign-off) · [Epic closeout](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1110)

## Fresh targeted Unit verification

On 2026-12-02 UTC, the Linux x64 Release run with SDK `10.0.402` produced **896 CameraAgent passes and 20 Processing passes**, with zero failures or skips across all ten selections. Both builds reported zero warnings and errors. The Day result applies to the audited merged baseline.

Run from the repository root on Linux with SDK `10.0.402`. The recipe verifies that the tracked test and build inputs match the audited SHA, uses a private `TMPDIR` of at most 12 characters, and removes the scratch tree on subshell exit. It selects Unit cases from CameraAgent and Processing only. The nightly selection includes Silo-backed publication and retrieval, SQLite state, source lineage and time-lapse generation.

```bash
(
  set -euo pipefail
  test "$(uname -s)" = Linux
  test "$(dotnet --version)" = 10.0.402
  git diff --quiet 7f88927b2bc1f53e05d141be351f6b955a58ae9a -- . ':(exclude)docs/ui-acceptance'
  scratch=$(mktemp -d /tmp/uXXXXXX)
  trap 'python3 -I -c "import shutil, sys; shutil.rmtree(sys.argv[1])" "$scratch"' EXIT
  chmod 0700 "$scratch"
  export TMPDIR="$scratch" MSBUILDDISABLENODEREUSE=1 DOCKER_HOST=unix:///tmp/hvo-no-docker.sock
  trx_dir="$scratch/results"
  camera=tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj
  processing=tests/HVO.SkyMonitor.Processing.Tests/HVO.SkyMonitor.Processing.Tests.csproj
  for project in "$camera" "$processing"; do
    flock --close /tmp/hvo-heavy-gate.lock \
      dotnet build "$project" --configuration Release --disable-build-servers -warnaserror
  done

  run_unit() {
    local label="$1" project="$2" test_class selection='' filter
    shift 2
    for test_class in "$@"; do
      selection="${selection:+$selection|}FullyQualifiedName~.$test_class."
    done
    filter="TestCategory=Unit&TestCategory!=Performance&($selection)"
    flock --close /tmp/hvo-heavy-gate.lock \
      dotnet test "$project" --configuration Release --no-build --no-restore --filter "$filter" \
      --logger "trx;LogFileName=$label.trx" --results-directory "$trx_dir"
  }

  run_unit archive-captures-events "$camera" GalleryPageTests GalleryDetailTests \
    TransientPageTests CameraAgentArchiveCardUiServiceTests
  run_unit current-sky "$camera" CurrentSkyPageTests CurrentSkyLayerSwatchTests CameraAgentCurrentSkyFactsProjectorTests
  run_unit pipeline-run "$camera" ProcessingExecutionPagesTests OperatorRouteTests
  run_unit nightly-products "$camera" GeneratedProductsLibraryTests ProductDetailTests \
    NightlyProductDetailPageTests GeneratedTimeLapsePagesTests TimeLapsePlayerTests AutomationRunProductsTests \
    CameraAgentStillProductEndpointsTests CameraAgentTimeLapseSampleEndpointsTests CameraAgentNightlyProductLibraryReadTests \
    NightlyProductPlanningTests NightlyProductAutomationTaskRegistryTests NightlyProductProjectionTests \
    NightlyProductGeneratorTests JournalNightlyProductSourceReaderTests SqliteNightlyProductStoreTests \
    TimeLapseAccessTests TimeLapseGenerationTests SqliteTimeLapseStoreTests
  run_unit site-time-zone "$camera" CameraAgentSiteTimeTests SchedulePageTests AutomationsPageTests
  run_unit observing-day-live "$camera" ObservingDayEvidenceTests ObservingDayDailySummaryViewerTests \
    ObservingDayTimeLapseStateTests CameraAgentObservingDayUiServiceTests ObservingDayCalendarTests \
    SunriseReportingCalendarTests
  run_unit focus-manual-sessions "$camera" FocusPageTests CameraAgentFocusUiServiceTests \
    CameraAgentFocusSessionEndpointsTests ManualFocusSessionCoordinatorTests ManualFocusFrameSamplerTests
  run_unit operations-overview "$camera" OperationsPageTests OperationsLayoutTests CameraAgentOperationsSummaryTests
  run_unit archive-calendar "$camera" ArchivePagesTests ObservingDayCalendarProviderTests
  run_unit nightly-recipes "$processing" NightlyProductRecipeTests
)
```

## Evidence manifest

Record the run in the evidence manifest. For `live-canary`, copy the #1975 receipt's `release` value `0.10.0-beta.1` verbatim and record a packet-safe install alias, deployed source commit and image digest. The synthetic example illustrates a blocked run with no live artifacts. Synthetic verdicts exclude `pass` at both levels. [Canary receipt contract](../runbooks/cameraagent-silo-canary-cutover.md) · [Draft 2020-12 schema](operator-ui-part2-closeout-evidence.schema.json) · [Synthetic example](examples/operator-ui-part2-closeout-evidence.example.json)

For each group passing on observed results, record every named check as `true`, attach supporting `artifactPaths`, and fill all three viewport results. Measure maximum horizontal overflow as zero and require visible keyboard focus at each width. At 390×844 and 320 px, measure the smaller dimension of the smallest enabled coarse-pointer target and require at least 44 CSS px, using the protocol's equivalent-control rule where applicable. Where a group covers multiple prototype pages, document each page and record the worst measurements for the group. Failed or blocked groups can preserve partial results. Give a reason in `note` when omitting `results`.

For Operations Overview or Archive Calendar, an operator can sign a written disposition for the page in place of the observed results. The decision identifies the page, release build, desktop and phone coverage gaps, and the reason the operator accepts the disposition. Enter `approvedBy`, `approvedAt`, `reason` and the inventoried `signedDecisionPath` in `signedDisposition` with a group verdict of `pass`. Use `blocked` when evidence and operator disposition are both pending.

The run passes when all nine groups pass, fails when any group fails, and is blocked when at least one group is blocked and none failed. Each passing group meets its own evidence requirements in a partial run.

| Group key | #987 prototype mapping | What the named checks establish |
| --- | --- | --- |
| `archive-captures-events` | `gallery.html` → `GalleryPage`. `events.html` / `event.html` → `TransientPage` / `TransientDetail`. | `exactCaptureAndRunLinks` matches retained thumbnails, capture and run identities. `boundedEventsAndCalendar` reconciles filtered cards with the bounded day/calendar. `independentEventEvidence` verifies available source, measurement and review authority separately. `honestUnavailableStates` covers unsupported actions and missing media. |
| `current-sky` | `dashboard.html` → `CurrentSkyPage`. | `retainedFrameAndLayers` identifies the selected capture and actual overlay layers. `truthfulQualityStates` checks unavailable and stale facts. `overlayAndFullscreen` checks toggles, placement and fullscreen. `historyAndFocusReturn` checks exact historical selection and return to the activating control. |
| `pipeline-run` | `index.html` → `ProcessingExecutionDetailPage`. | `frozenGraphAndAdmission` identifies the original revision, nodes and schedule decision. `attemptsAndArtifacts` reconciles exact inspector tabs and routes. `unsupportedEvidenceStates` checks absent cloud, central and transient facts. `graphAndInspectorInteractions` exercises zoom, fit, stage selection, keyboard tabs and focus return. |
| `nightly-products` | `products.html` / `product.html` → `ProductsPage` and the product detail pages. | `generatedAndRetainedLibrary` checks cards, legacy filters, bounded paging and empty results. `durableProductStateAndLineage` verifies IDs, counts, versions, actual source spans and generation status. `retainedMediaAndDownloads` verifies exact preview/content and provenance. `calendarAndDayAttribution` verifies sunrise and retained legacy attribution. `timeLapsePlaybackAndFailures` records authenticated playback/download and unavailable, corrupt or unproduced states. |
| `site-time-zone` | Shared across pages. | In live read-only observation, `siteZoneAcrossPages` reconciles the shared clock, timestamps and edit labels, and `utcContractPreserved` compares API/storage instants with the displayed times. In the isolated harness, `labeledUtcFallback` checks missing or invalid zone behavior and `dstFoldAndGap` verifies ambiguous and nonexistent inputs. |
| `observing-day-live` | `day.html` → `ObservingDayPage`. | `frozenNewHistory` binds the new-install snapshot and compatible readers. `referenceAndBeforeAfter` records both required image sizes. `statesGeometryAndInteractions` verifies AC8. `protocolManifestVerified` records the validated #1016 packet. `ownerSignoff` records AC9. In `canary.frozenNight`, reference both the sanitized snapshot and the #1016 evidence manifest. |
| `focus-manual-sessions` | Separate manual session acceptance. | `authorizedOwnerAndExclusion` verifies access and the exclusive owner. `boundedPreviewAndMeasurement` checks real supported samples and limits. `stopTimeoutAndRecovery` verifies lease release, timeout and that acquisition returns to the expected state. `savedEvidenceAndUnsupportedStates` verifies saved identity/provenance and unavailable controls. |
| `operations-overview` | `operations.html` → `OperationsPage.razor` at `/operations`. | `prototypeFidelityWithRealData` compares the overview layout and sidebar/drawer at both widths. `captureHealthAndLatestRun` ties the shown health, capture facts and latest-run link to current records. `durableAttentionAndLanes` verifies attention counts, destinations, queue and storage facts. `configurationAndRecentChanges` reconciles revisions, operating facts and history. `readOnlyNavigationAndUnavailableStates` checks scope, focus and read-only links, including loading, disabled, stale, unavailable and retry states. |
| `archive-calendar` | `calendar.html` → `ArchiveCalendarPage.razor` at `/archive/calendar`. | `prototypeFidelityWithRealData` compares the month grid, legend and summary at both widths. `boundedMonthAndPeriodNavigation` checks previous/next month, Today, latest day and the exact Day return under the selected sunrise or legacy calendar. `retainedSessionAndRepresentative` ties counts, coverage and thumbnails to retained days. `productAndCandidateAttribution` reconciles badges and candidate markers with source records. `honestEmptyUnavailableAndRetry` covers empty days, missing thumbnails, denied or failed reads and retry. |

### Live observation and isolated checks

Use authenticated read-only observation on the live canary with its valid `America/Phoenix` configuration and normal acquisition. Follow read-only Operations links and inspect states from actual records. Exercise induced read faults in an approved isolated reader of real records and use non-production fixtures for actions that require mutations, including capture controls, configuration edits, review changes and product generation. The #1016 freeze and evidence collection are observation-only. [#1016 observation boundary](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/69d13f4a5a663dbc49d6c7851fa0275dcea51c06/docs/observing-day/live-canary-acceptance-plan-1016.md#preflight-and-source-baseline)

- Put the read-only time-zone artifact in `canary.siteTimeZoneVerification.liveObservation` with `evidenceSource` set to `live-canary-read-only` and `siteTimeZone` set to `America/Phoenix`. The site has no DST. Test the labeled UTC fallback with missing and invalid zone fixtures, and the DST fold and gap with the `America/New_York` fixture, in a deterministic non-production harness built from the exact `canary.sourceCommit`. Record its `sourceCommit`, `dstFixtureTimeZone` and result `artifactPath` under `isolatedHarness` with `evidenceSource` set to `isolated-harness`. The canary configuration stays valid throughout.
- Manual focus takes consecutive camera previews and saves an immutable record. In an isolated non-production camera or simulator harness, run the same release image and record `evidenceSource` as `isolated-harness` in `canary.focusVerification`, with matching `sourceCommit` and `imageDigest` and a result `artifactPath`.
- For manual focus on the canary, obtain separate operator authorization and schedule maintenance outside the entire frozen observing window and outside #1016 observation and evidence collection. In `canary.focusVerification`, record `evidenceSource` as `authorized-maintenance`, the operator and authorization time in `authorizedBy` and `authorizedAtUtc`, and the signed authorization in `authorizationPath`. Record the half-open UTC maintenance window and actual session start/end. The validator checks the interval against `canary.frozenNight` and requires the session to fit inside the authorized window after authorization.

Use portable packet-relative paths in `artifacts`, with the SHA-256 of the final redacted bytes. Keep the manifest and schema beside the live artifact directory so every file beneath that directory is listed and hashable. Sanitize URLs, screenshots, traces and receipt metadata before bundling. Keep credentials, private endpoints and user paths in restricted source records. Seal the bundle before validation. The validator checks the manifest, references and bytes. The owner verifies the evidence content, build provenance, operator authorizations and signed decisions, including the #1016 packet and sign-off.

### Validate the bundle

Use Python 3.11+ on a POSIX host with `jsonschema >= 4.0`. `python3 -P -` uses safe-path mode, and the command clears `PYTHONPATH` to keep the current directory off the import path. The standard-library format checker accepts RFC 3339 calendar instants with zero to nine fractional digits, hours 00–23 and seconds 00–59. Set `MANIFEST` and `BUNDLE_ROOT` to the manifest and its artifact directory. Set `SCHEMA` when running outside the repository root. The validator pins the schema identifier and the SHA-256 of the schema file, so use the schema from the same revision as this plan. For the synthetic example, use its file as `MANIFEST` and the `examples` directory as `BUNDLE_ROOT`.

```bash
schema=${SCHEMA:-docs/ui-acceptance/operator-ui-part2-closeout-evidence.schema.json}
env -u PYTHONPATH python3 -P - "$schema" "${MANIFEST:?Set the manifest path}" "${BUNDLE_ROOT:?Set the artifact directory}" <<'PY'
import sys

if sys.version_info < (3, 11) or not sys.flags.safe_path:
    raise SystemExit("Evidence rejected: Python 3.11+ safe-path mode is required")

import hashlib
import json
import math
import os
import re
import stat
from datetime import date, datetime
from decimal import Decimal, InvalidOperation
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker
from jsonschema.exceptions import SchemaError, ValidationError

SCHEMA_ID = "https://github.com/HualapaiValley/HVO.SkyMonitor/blob/development/v1/docs/ui-acceptance/operator-ui-part2-closeout-evidence.schema.json"
SCHEMA_SHA256 = "db2e05c59e3de33045275399f3dbdf0648a465e44a2616aa8058dc8cb5e9ab6d"
formats = FormatChecker()
rfc3339_date = r"[0-9]{4}-[0-9]{2}-[0-9]{2}"
rfc3339_time = re.compile(
    rf"{rfc3339_date}[Tt](?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]"
    r"(?:\.[0-9]{1,9})?(?:[Zz]|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)


@formats.checks("date-time", raises=ValueError)
def valid_date_time(value):
    if not isinstance(value, str):
        return True
    if not rfc3339_time.fullmatch(value):
        return False
    datetime.fromisoformat(value[:19])
    return True


@formats.checks("date", raises=ValueError)
def valid_date(value):
    if not isinstance(value, str):
        return True
    if not re.fullmatch(rfc3339_date, value):
        return False
    date.fromisoformat(value)
    return True


def check_formats(validator):
    time_validator = validator.evolve(schema={"type": "string", "format": "date-time"})
    for digits in range(10):
        fraction = "." + "1" * digits if digits else ""
        if not time_validator.is_valid(f"2028-02-29T00:00:00{fraction}Z"):
            raise ValueError("date-time format self-test failed on a valid instant")
    for invalid in (
        "2026-02-30T00:00:00Z",
        "2026-02-28T00:00:00.1234567890Z",
        "2026-02-28T00:00:00+24:00",
        "2026-01-15T24:00:00Z",
        "2026-01-15T24:00:00.5Z",
    ):
        if time_validator.is_valid(invalid):
            raise ValueError("date-time format self-test accepted an invalid instant")
    date_validator = validator.evolve(schema={"type": "string", "format": "date"})
    if date_validator.is_valid("2026-02-30") or not date_validator.is_valid("2028-02-29"):
        raise ValueError("date format self-test failed")


def reject_constant(token):
    raise ValueError(f"non-finite JSON constant: {token}")


def finite_float(token):
    if not math.isfinite(float(token)):
        raise ValueError(f"non-finite JSON number: {token}")
    try:
        return Decimal(token)
    except InvalidOperation:
        raise ValueError(f"out-of-range JSON number: {token}") from None


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key}")
        result[key] = value
    return result


def parse_json(content):
    return json.loads(content, parse_constant=reject_constant, parse_float=finite_float, object_pairs_hook=unique_object)


def utc_key(value):
    timestamp = value[:-1] if value.endswith("Z") else value[:-6]
    whole_seconds, _, fraction = timestamp.partition(".")
    return datetime.fromisoformat(whole_seconds), fraction.ljust(9, "0")


def verify_maintenance(focus, night):
    start = utc_key(focus["windowStartUtc"])
    end = utc_key(focus["windowEndUtc"])
    session_start = utc_key(focus["sessionStartedAtUtc"])
    session_end = utc_key(focus["sessionEndedAtUtc"])
    if not start <= session_start < session_end <= end:
        raise ValueError("focus session must fit within the authorized maintenance window")
    if utc_key(focus["authorizedAtUtc"]) > session_start:
        raise ValueError("focus session started before operator authorization")
    if start < utc_key(night["windowEndUtc"]) and utc_key(night["windowStartUtc"]) < end:
        raise ValueError("focus maintenance window overlaps the frozen observing window")


def verify_harness(harness, canary):
    if harness["sourceCommit"] != canary["sourceCommit"]:
        raise ValueError("isolated harness sourceCommit must match canary.sourceCommit")
    if "imageDigest" in harness and harness["imageDigest"] != canary["imageDigest"]:
        raise ValueError("isolated focus harness imageDigest must match canary.imageDigest")


def canary_paths(canary):
    references = {canary["readinessPath"]}
    night = canary.get("frozenNight")
    if night:
        if utc_key(night["windowStartUtc"]) >= utc_key(night["windowEndUtc"]):
            raise ValueError("frozen observing window must have positive duration")
        references.update((night["snapshotPath"], night["observingDayEvidencePath"]))
    site_time = canary.get("siteTimeZoneVerification")
    if site_time:
        harness = site_time["isolatedHarness"]
        verify_harness(harness, canary)
        references.update((site_time["liveObservation"]["artifactPath"], harness["artifactPath"]))
    focus = canary.get("focusVerification")
    if focus:
        if focus["evidenceSource"] == "isolated-harness":
            verify_harness(focus, canary)
            references.add(focus["artifactPath"])
        else:
            verify_maintenance(focus, night)
            references.add(focus["authorizationPath"])
    return references


def referenced_paths(manifest):
    references = set()
    for group in manifest["groups"].values():
        references.update(group.get("artifactPaths", []))
        if "signedDisposition" in group:
            references.add(group["signedDisposition"]["signedDecisionPath"])
    if "canary" in manifest:
        references.update(canary_paths(manifest["canary"]))
    return references


def raise_walk_error(error):
    raise error


def verify_bundle(manifest, bundle_root):
    expected = {}
    for artifact in manifest["artifacts"]:
        relative = artifact["path"]
        if relative in expected:
            raise ValueError(f"duplicate artifact path: {relative}")
        expected[relative] = artifact["sha256"]
    unlisted = referenced_paths(manifest) - expected.keys()
    if unlisted:
        raise ValueError(f"unlisted artifact reference: {', '.join(sorted(unlisted))}")
    if not stat.S_ISDIR(bundle_root.lstat().st_mode):
        raise ValueError("bundle root must be a real directory")
    root = bundle_root.resolve(strict=True)
    require_inventory = manifest["executionMode"] == "live-canary"
    if not require_inventory and not expected:
        return 0

    verified = set()
    identities = set()
    # Walk from the root without following linked directories. Open each listed file relative to its directory descriptor.
    for directory, folders, files, directory_fd in os.fwalk(root, onerror=raise_walk_error, follow_symlinks=False):
        prefix = Path(directory).relative_to(root)
        if require_inventory:
            for folder in folders:
                info = os.stat(folder, dir_fd=directory_fd, follow_symlinks=False)
                if not stat.S_ISDIR(info.st_mode):
                    raise ValueError(f"linked or non-directory bundle entry: {(prefix / folder).as_posix()}")
        for name in files:
            relative = (prefix / name).as_posix()
            if relative not in expected:
                if require_inventory:
                    raise ValueError(f"unlisted bundle file: {relative}")
                continue
            info = os.stat(name, dir_fd=directory_fd, follow_symlinks=False)
            if not stat.S_ISREG(info.st_mode):
                raise ValueError(f"artifact must be a regular non-symlink file: {relative}")
            descriptor = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory_fd)
            with os.fdopen(descriptor, "rb") as stream:
                opened = os.fstat(stream.fileno())
                identity = (opened.st_dev, opened.st_ino)
                if not stat.S_ISREG(opened.st_mode) or not os.path.samestat(info, opened):
                    raise ValueError(f"artifact changed while opening: {relative}")
                if opened.st_nlink != 1 or identity in identities:
                    raise ValueError(f"aliased artifact target: {relative}")
                if hashlib.file_digest(stream, "sha256").hexdigest() != expected[relative]:
                    raise ValueError(f"SHA-256 mismatch: {relative}")
            identities.add(identity)
            verified.add(relative)

    missing = expected.keys() - verified
    if missing:
        raise ValueError(f"missing artifact: {', '.join(sorted(missing))}")
    return len(verified)


try:
    schema_path, manifest_path, bundle_root = map(Path, sys.argv[1:])
    schema_bytes = schema_path.read_bytes()
    schema = parse_json(schema_bytes.decode("utf-8"))
    if not isinstance(schema, dict) or schema.get("$schema") != "https://json-schema.org/draft/2020-12/schema":
        raise ValueError("evidence schema must declare JSON Schema Draft 2020-12")
    if schema.get("$id") != SCHEMA_ID or hashlib.sha256(schema_bytes).hexdigest() != SCHEMA_SHA256:
        raise ValueError("evidence schema must match the pinned closeout contract")
    Draft202012Validator.check_schema(schema)
    validator = Draft202012Validator(schema, format_checker=formats)
    check_formats(validator)
    manifest = parse_json(manifest_path.read_text(encoding="utf-8"))
    validator.validate(manifest)
    artifact_count = verify_bundle(manifest, bundle_root)
except SchemaError as error:
    raise SystemExit(f"Invalid evidence schema: {error.message}") from None
except ValidationError as error:
    location = "/".join(map(str, error.absolute_path)) or "root"
    raise SystemExit(f"Schema violation at {location}: {error.message}") from None
except (OSError, ValueError) as error:
    raise SystemExit(f"Evidence rejected: {error}") from None

print(f"Verified {manifest['executionMode']} manifest ({manifest['verdict']}). Artifacts verified: {artifact_count}.")
PY
```
