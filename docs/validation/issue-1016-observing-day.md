# Observing Day acceptance reconciliation (#1016)

The AC1–6 software slice targets `development/v1`. Issue #1016 stays open for
the same-night Playwright comparison and owner review on the fresh Silo canary
in [#1975](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975).
The earlier implementation and reference captures below started at
`7d5ec63b09a67ab4b675ba6a29641013df1247d8`.

The exact design authority is `docs/prototypes/pipeline-operations/day.html`
at `b9da049ed4e1d06f9c73c5652d4ff73e392f067e`, with its styles and scripts.
Those four reference files are unchanged in the starting target. The issue's
[2026-10-20 handoff](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016#issuecomment-6298546478)
retains the delivered #1054 page and requires current real-state acceptance.
The former #1044 tar-upgrade blocker is superseded; it is not a current blocker.

Pinned illustrated reference (`?date=2026-08-31`):
[desktop viewport](evidence/issue-1016/reference-1440x900.png),
[desktop full page](evidence/issue-1016/reference-1440-full.png),
[phone viewport](evidence/issue-1016/reference-390x844.png), and
[phone full page](evidence/issue-1016/reference-390-full.png).
[Reference geometry](evidence/issue-1016/reference-metrics.json) records viewport,
device scale, panel coordinates and provenance. Native browser images were
normalized to CSS-pixel dimensions; overlapping viewport captures were stitched
without changing document geometry. These are prototype images only, with
illustrative IDs/facts and **no production-ID mapping or production comparison**.
At 1440px the reference image/facts widths are 929.40/433.72px (ratio 2.143),
the three cards are 448.11px wide with 10.40px gaps, and the timeline begins at
y=864.18px. At 390px the image/facts stack before the timeline; the three cards
are 369.20px wide and appear in one column before events and automations.

## Measured gaps corrected

- A one-minute bin on a 24-hour period is 0.069444% of the axis. The previous
  0.15% minimum represented 2.16 minutes, and the final bin could extend past
  100%. Bands now keep their calculated widths, reject out-of-period starts,
  and clip to the half-open period. Overlapping bins merge; retained gaps stay
  empty. No display minimum is interpreted as observed time.
- Clear/usable and cloudier intervals now retain unavailable rows in the
  timeline. Absence of retained captures is explicitly distinct from cloudy
  or unusable sky. Candidate truncation has a visible range link.
- Candidate marker links hit-test their visible circles and retain focus outlines.
  A nearby link leads to equivalent 44px candidate-list controls for every record,
  including coincident or visually overlapping markers. Transparent enlarged
  targets no longer intercept clicks on a neighbouring circle. Partial history
  names the most recent records shown and states that earlier records are absent.
  The list link qualifies the selected date and calendar so the app's root
  `<base>` cannot route it home. A real-host browser test activates the link
  with Enter at desktop and narrow viewports, then verifies the selected
  date/calendar, destination fragment, unchanged heading, equivalent candidate
  link, and minimum target height. With JavaScript disabled it also verifies the
  qualified native fragment link. Focus transfer, viewport visibility/scroll,
  and Tab continuation are not asserted by this test.
  The period's ticks use actual elapsed time, including 23/25-hour DST periods,
  with offsets when the period crosses a clock change.
- A failed representative preview retains its exact capture link and a visible
  unavailable statement. Another capture is never substituted. Its factual
  selection caption overlays the hero, and product cards stack at 650px.

## Software evidence for the current slice

| Criterion | Delivered behavior | Behavioral evidence |
| --- | --- | --- |
| AC1 · Navigation | Direct and ranged capture/event links carry the selected date and calendar back to the day. The product library filters the exact report date. | `ArchivePagesTests`, `ObservedRangeSelectsFinalBoundsAcrossCreationDaysBeforePagingAndBindsItsCursor`, and the authenticated capture round trip in `ObservingDayEvidenceIntegrationTests`. |
| AC2 · Night facts | Committed captures retain their exposure instants when duration is missing. The sum discloses its denominator. Usability means usable for source detection in a retained exposure measurement. Cloud reports the latest available assessment and its time. Event and review counts name the number of distinct events with final evidence. | `ObservingDayGalleryFactsTests` checks legacy/malformed durations, zero, and the next period boundary. `ObservingDayFidelityTests` exercises mixed quality, incomplete integration and independent review availability. |
| AC3 · Timeline | Selection precedes pagination. A final event's observation bounds take precedence, then the candidate's center source, then creation time. Intervals crossing a boundary appear on both affected days. The marker clips to the visible period. Usability and cloud marks show only measured exposures. | SQLite `ObservedRange*` cases cover cross-day creation, overlap, sub-millisecond boundaries, paging and cursor provenance. Component tests verify positions, missing lanes, clipped sparse capture bins, DST and record-time labels. |
| AC4 · Products | The primary grid has star trail, keogram and time-lapse slots. Each displays retained source count, observation span and creation time or an explicit unavailable state. The Daily Summary tile is visible directly below the grid. Time-lapse job history has its own disclosure when jobs exist. Available videos and hourly segments belong to the selected source-period identity. | `ThreePrimarySlotsCarryLineageAndDayFilteredBrowseWithSeparateSummary`, `ArchivePagesTests`, daily-summary viewer and time-lapse state tests cover lineage, partial/missing records, viewer links, retry and alternate periods. |
| AC5 · Events and automation | Source preview, detector classification and confidence, observed duration, centered status, and final review records have independent availability. Automation names come from the frozen occurrence or a matching definition revision, with the definition ID as fallback. | `CandidateMediaAssessmentFinalReviewAndCenteredEvidenceCanArriveSeparately` and `AutomationRowsPreferFrozenNamesThenMatchingRevisionsAndFinallyTheId` exercise independent sources, absent receipts, and renamed definitions. |
| AC6 · Recovery and access | The page retries a failed day read at the same date and interpretation. A failed representative image retries that exact capture, and requests keyboard focus on its link. The long list provides a full-size alternative to overlapping timeline glyphs. | The bUnit retry test verifies same-day recovery, the exact preview URL and both focus calls. The stale-navigation tests exercise cancellation. Playwright verifies marker hit targets, keyboard focus styling and navigation to the candidate list on desktop and phone. |

The gallery tests read an actual processed exposure measurement and a quantified
cloud assessment from retained Silo artifacts. At 32 completed cloud outputs
the day reports complete quality history. At 33 it reports partial history and
returns precisely the newest 32. A strict day-service test checks the observation
range, the total across pages and an evidence request for each returned candidate.
The events navigation test follows the rendered link for both calendars and
checks the receiving page's time basis and UTC bounds down to the last tick.
The automation store test renames a definition, reopens SQLite and checks the
original name on both sides of the half-open day boundary. A queued generation
request keeps the last published daily video and its lineage available.

Six control cases passed in a mutation check. The tests then detected all
eight independent changes. Three switched the day query to creation time,
substituted page length for the total or skipped event evidence. The gallery
cases caught a missing truncation flag and inverted usability. The timeline
case caught a dropped cross-day marker. Both calendars detected the wrong
time basis in the events link and a receiving page that ignored that basis.

The SQL quality read checks the newest 32 completed outputs of each measurement
type per day and discloses truncation. Cloud coverage and exposure usability
are independent. A zero-cloud sample does not establish conditions between
exposures. A local classifier score does not establish human review.

## Observation range query

The clean-start raw journal stores nullable first and last observation ticks on
each candidate. SQLite maintains both in the transaction that inserts or changes
a candidate, its receipt or its center-source evidence. Each bound prefers the
final receipt, then the normalized center source, then the center in a legacy
candidate payload. A missing start uses creation time and keeps the record-time
label. The installer fingerprint and fresh-journal checks cover the new schema.
An on-disk journal with the parent fingerprint requires a fresh install under
the existing raw-ingress schema contract.

One index seeks starts in the requested window and the preceding 24 hours.
A second index covers intervals longer than 24 hours that started before that
seek. Both branches apply exact tick bounds before counting and pagination.

The benchmark uses each revision's compiled journal DDL and query factory.
It inserts one deterministic candidate per hour in an in-memory database.
Reserved, payload-only, normalized center-source and finalized records occur
equally often. Each read must return the same 24 ordered IDs and exact total for
the middle day. The table gives median warm-cache command time over 21 reads
after three warm-ups, on Linux x64 with SQLite 3.53.3 and .NET SDK 10.0.402.
It measures the SQL read including result consumption and identity checks.

| Lifetime candidates | Parent `f25f4c85b` | delta1 |
| ---: | ---: | ---: |
| 1,000 | 2.2631 ms | 0.0900 ms |
| 5,000 | 11.1022 ms | 0.0800 ms |
| 20,000 | 37.0723 ms | 0.0894 ms |

At 20,000 candidates, seeding the same mix in one transaction took 8.95 µs
per candidate on the parent and 77.97 µs with the index. The database grew
from 15,654,912 to 17,932,288 bytes. These costs include maintaining the
two index trees and deriving the observation bounds when evidence changes.
The fixture uses synthetic payloads and measures in-memory SQLite.

All three sizes produced these exact `EXPLAIN QUERY PLAN` details.

**Parent**

```text
CO-ROUTINE matches
CO-ROUTINE (subquery-7)
MATERIALIZE bounds
SCAN transient_candidates
SEARCH s USING INDEX sqlite_autoindex_transient_candidate_sources_2 (candidate_id=? AND evidence_id=?) LEFT-JOIN
CORRELATED SCALAR SUBQUERY 2
SCAN src VIRTUAL TABLE INDEX 3:
CORRELATED SCALAR SUBQUERY 3
SCAN src VIRTUAL TABLE INDEX 3:
SCAN bounds
SCAN (subquery-7)
SCAN b
SEARCH j USING INDEX sqlite_autoindex_transient_candidates_1 (candidate_id=?)
SEARCH w USING INDEX sqlite_autoindex_transient_worker_candidates_1 (candidate_id=?) LEFT-JOIN
USE TEMP B-TREE FOR ORDER BY
```

**delta1**

```text
CO-ROUTINE matches
CO-ROUTINE (subquery-5)
CO-ROUTINE hits
COMPOUND QUERY
LEFT-MOST SUBQUERY
SEARCH transient_candidates USING INDEX ix_transient_observation_position (<expr>>? AND <expr><?)
UNION ALL
SEARCH transient_candidates USING INDEX ix_transient_observation_long_end (last_observed_utc_ticks>?)
SCAN hits
SCAN (subquery-5)
SCAN b
SEARCH j USING INDEX sqlite_autoindex_transient_candidates_1 (candidate_id=?)
SEARCH w USING INDEX sqlite_autoindex_transient_worker_candidates_1 (candidate_id=?) LEFT-JOIN
USE TEMP B-TREE FOR ORDER BY
```

To reproduce, build the Release CameraAgent test project at each revision.
From the candidate, run the following command once per Release binary directory.
The harness checks the selected IDs, total and indexed range plan. [Benchmark source](evidence/issue-1016/observation-query.cs)

```bash
dotnet run --file docs/validation/evidence/issue-1016/observation-query.cs -- "$release_binary_directory"
```

## Required real-state evidence packet

Before any owner acceptance, retain a manifest with the observing date, calendar
version and resolved UTC boundaries, site/timezone and fallback state,
representative capture and artifact IDs/checksums, schedule revision and creation
time, selected retained product IDs and source-period identities, candidate/event
IDs and evidence/review snapshot, and automation definitions/runs/history bounds.
Record the prototype's `date` query/state and any illustrative-ID mapping.

Capture reference, production-before and production-after at **1440x900** and
**390x844** with hero, full timeline, products and both lower panels. Keep the
same real snapshot for before/after. Cover in-progress/partial, sparse/empty,
unavailable and actually available evidence. Keep viewport and full-page images,
side-by-side, alpha overlays and pixel differences, and measure hero/facts ratio,
heading positions, timeline bounds, card gaps and mobile order. Record keyboard
and pointer previous/next, exact capture/event/product/automation destinations,
range preservation, retry and return-focus behavior. Explain data differences
separately from layout differences. Never populate production with test fixtures.

The production comparison uses a real night captured after the #1975 fresh
installation. The retained prototype captures and automated fixtures cover
different evidence. All issue acceptance checkboxes await owner review of the
real packet.

## Reproduction

Use SDK 10.0.402. Run the CameraAgent Unit project with Docker disabled, the
`ObservingDayEvidenceIntegrationTests` class with the supported Linux Silo, and
the category and connection-pool contract checks. The branch handoff on #1016
records counts, timings, candidate SHA and merge base.

## Browser execution and qualification limitation (review O1)

The three Playwright classes run against pinned Chromium in CameraAgent.AcceptanceTests.
`ObservingDayTimelineBrowserTests` uses synthetic candidates to check marker hit
targets and keyboard focus styling. Its authenticated host cases check the
qualified candidate-list link at 1440×900 and 390×844, including native
fragment navigation with JavaScript disabled. `DailySummaryCalendarBrowserTests`
follows the actual calendar link to the visible Daily Summary and verifies the
published preview. `DailySummaryCalendarPreviewEvidenceTests` exercises the
calendar preview's failure-evidence reporting. On Linux, all 5 timeline, 4
calendar and 18 preview-evidence browser cases passed, along with the 3
`ObservingDayEvidenceIntegrationTests` cases. The production comparison still
requires the same frozen canary night.

The development-v1 protected profile executes Unit, so it does not execute these
browser cases. The full `ci.yml` Integration and CameraAgent Component selections
include the AcceptanceTests project, and both provision pinned Chromium before
running its Integration rows. `LaunchAsync` requires Chromium; a missing browser
or required system library fails the test. A green development-v1 run therefore
does not establish that these browser cases executed; retain explicit execution
evidence from an Integration selection.

## Historical review-status correction

The historical description on PR #1733 says independent local rereviews were
its next step. PR #1733 has since been merged at `7307afab`; its follow-up
checklist was folded into #1764, where the current correction work and evidence
are tracked. The old PR-description sentence does not describe the current
status. No PR description is changed here. Refs #1733; Refs #1764.
