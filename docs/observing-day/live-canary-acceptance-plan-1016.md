# Observing Day live canary acceptance (#1016, AC7–AC9)

> **Acceptance pending.** The Nov 27, 2026 scope decision moves live acceptance
> to the new CameraAgent Silo release at the #1975 fresh-install canary under
> #1964. Use a night captured by that installation after it began committing
> exposures. Obsolete installations are outside the rollout. Their data, an
> in-place upgrade, the old #1044 backup path (closed as not planned), production
> fixtures and synthetic VirtualSky evidence are ineligible for AC7 and AC8.
> Keep #1016 open and its acceptance boxes unchecked until AC9. The delivered
> calendar/day work in #988 stays closed. #993 owns product generation and typed
> product automations. #991 owns detector and event evidence authority. Calendar
> page fidelity has its own acceptance. [#1016][issue] · [#1975][canary] ·
> [#1964][silo] · [#1044][backup] · [#988][calendar] · [#993][generation] ·
> [#991][events]

Use the [evidence manifest schema](live-canary-acceptance-evidence.schema.json)
for the packet index. The [synthetic example](examples/live-canary-acceptance-evidence.example.json)
illustrates its structure with invented IDs and digests.

## Preflight and source baseline

1. Obtain the #1975 readiness record from the canary owner. Verify the approved
   fresh Silo installation, sole capture owner, first committed exposures, and
   exact deployed release version, source commit and image digest. Use an
   authenticated operator read session. Bind the record to a packet-safe install
   ID and retain a sanitized qualification/attestation receipt. Record any
   blockers before starting a live manifest. [#1975][canary]
2. Verify the merged AC1–AC6 slice is in the deployed Silo image. Fetch
   `origin/development/v1` and record the tip. With source objects available, run
   `git merge-base --is-ancestor "$slice_merge_sha" "$deployed_sha"` and
   reconcile the release provenance to the deployed digest. Resolve the actual
   merged commit if the sibling head changed during integration. Re-read the
   source anchors below at the fetched tip and deployed SHA. Record changed
   routes, selectors and evidence behavior in the build receipt. Stop before
   capture if provenance, readiness or slice inclusion is unresolved. [AC1–AC6
   handoff][slice] · [follow-up][slice-delta]
3. Identify two authorized views before freezing evidence. The **before** view
   runs the recorded pre-slice Day behavior on a compatible Silo build. The
   **after** view runs the deployed merged slice. Both must serve the same new
   canary records. Use an owner-approved isolated read-only view of a verified
   new-layout snapshot for the before reader, and for repeated reads if needed.
   Verify both source SHAs and that the before reader accepts that snapshot's
   schema and exact media versions. The sibling changes the journal baseline.
   If a compatible before view or stable after view is unavailable, record
   AC7 as blocked. The protocol authorizes observation only. [AC1–AC6
   follow-up][slice-delta] · [Silo decision][silo]

### What the source already does

Baseline inspected at `origin/development/v1` on Dec 1, 2026 at
`d3b50bacf0f06f890b4454466cc2a85bf34a9d05`. It includes the earlier Day work
from #1054 and #1733 and later product integration. Sibling candidate
`67f2992623cf659ede98cb8e67f12494cbe829f5` was reachable on its branch and
outside the inspected tip's ancestry. Use the right column as a deployment
checklist when that slice lands. [#1054][layout-pr] · [#1733][timeline-pr] ·
[AC1–AC6 follow-up][slice-delta]

| Surface | Already at the inspected tip | Verify after the sibling slice lands |
| --- | --- | --- |
| Archive and day | `ArchiveNavigation.Current` selects Calendar on `/archive/day`. `.archive-subnav` sets `aria-current="page"`. `ObservingDayPage` parses `/archive/day/{DateText}` and `calendar`. `DayUrl`, `CalendarUrl` and `DayLead` preserve step/month/calendar context and show resolved civil boundaries. `ArchiveCalendarPage.NavigationUrl` builds inclusive UTC millisecond range links. [Nav markup][nav] · [nav code][nav-code] · [page logic][page-code] · [calendar links][calendar-code] | Day-context return links on capture, candidate and product destinations. Observation-time event filtering and an exact-day product library. [Sibling routes][slice-routes] |
| Hero and facts | `.day-hero__image` and `.day-facts` share `.day-hero`. `RepresentativeCaption` discloses the newest retained capture with a published preview. `ThumbnailUrl` redirects to that capture's own display artifact. The error branch preserves the capture link. `StateLabel` distinguishes `In progress`, `Partial` and `No archived session`. `CameraAgentObservingDayView` carries exposure instants, total integration, schedule and bounded local records. Cloud is explicitly unassessed. [Page markup][page] · [page logic][page-code] · [thumbnail][gallery-api] · [day service][day-service] | Measured usable/cloud facts with denominators or availability, distinct event/review facts, disclosure of missing integration durations, and retry of the exact preview. [AC1–AC6 handoff][slice] |
| Timeline | `ObservingDayTimeline.Percent`, `CaptureSegments` and `HourTicks` use the elapsed half-open window. The `CoverageBin` is one minute and the painted capture band has a two-pixel visibility floor. `.timeline-track--unavailable` holds the unsupported quality lanes. The existing list/markers use `CreatedUtc` and report truncated history. `BuildSchedule` expands the active revision and marks a revision created after the day. [Timeline markup][timeline] · [timeline logic][timeline-code] · [timeline CSS][timeline-css] · [day service][day-service] | Select by observed interval before paging, clip cross-boundary observations, label creation-time fallback, and show only measured quality intervals. [AC1–AC6 follow-up][slice-delta] |
| Products | `Cards`, `.product-slots` and `.product-slot` can show star trail, keogram and Daily Summary stills on the sunrise interpretation. `TimeLapseDayProducts` exists and can occupy a separate job-list slot. `NightlyProductSummary` already carries `SourceCount`, `FirstObservationUtc`, `LastObservationUtc` and `CreatedUtc`. The Day's `ProductFacts` reports composition/admitted counts and span. A configured sample is separately labeled. [Page markup][page] · [page logic][page-code] · [time-lapse component][video] · [nightly contracts][nightly] | Three primary slots for star trail, keogram and time-lapse, with Daily Summary below. Verify retained source count/span/creation time, scoped browse and exact identity. Verify that a newer job leaves the last published video available. [AC1–AC6 follow-up][slice-delta] |
| Lower panels | `.day-columns` contains `.day-events` and `.day-automations`. `GetCoreAsync` reads candidates and filters `LocalAutomationRun.ScheduledForUtc` to the period. The page lists candidate workflow facts and `DefinitionId`. `CameraAgentTransientOperatorDetail` already exposes independent source, centered, assessment and final records. `LocalAutomationDefinition.Name`, `LocalAutomationRevision.RevisionSha256` and `LocalAutomationRun.RunKey` are durable sources for names and runs. [Page markup][page] · [day service][day-service] · [transient contracts][transients] · [automation contracts][automation] | Independent event preview/media/classification/confidence/observed duration/centered/review availability. Run names from the frozen occurrence or matching definition revision, with ID fallback and bounded-history disclosure. [AC1–AC6 handoff][slice] |
| Failure and access | `LoadAsync` cancels the previous load, clears `_view`, resets the viewer and rejects superseded results. It serves the `Try again` button. The page CSS stacks the heading, hero and lower panels at 850px, the product grid at 650px and facts at 430px. Timeline CSS suppresses alternate ticks at 650px. `LargeImageViewer` traps keyboard focus and restores the trigger. [Page logic][page-code] · [page CSS][page-css] · [timeline CSS][timeline-css] · [viewer JS][viewer] | Same-date `Try again` and exact-image retry with focus restoration. Measure enabled controls, verify equivalent list links for glyph-sized timeline markers, and verify no stale day appears during navigation or failure. [AC1–AC6 handoff][slice] |

## AC7 · Freeze the real day and capture all three views

### Freeze one set of records

1. From the authenticated `/archive/calendar`, choose an ended real canary date
   with retained captures and a published representative. Use the **starting
   sunrise** report date for the primary comparison. Record `dayInterpretation`
   as `sunrise` in `frozenSnapshot`, along with the exact `yyyy-MM-dd` and
   resolved site IANA zone. An accepted live-canary manifest requires this
   primary interpretation. Read the resolved period
   with `GET /api/v1/operations/gallery/calendar?from=DATE&to=DATE&calendar=hvo-sunrise-reporting-period-v1`,
   substituting the same selected date for both `DATE` values. Copy `StartUtc`
   and `EndUtc` to `windowStartUtc` and `windowEndUtc` as RFC 3339 UTC instants
   ending in `Z` or `+00:00`. Copy the sunrise period's API `IdentitySha256`
   verbatim into `sourcePeriodIdentitySha256`, preserving its hex case. Record
   that identity, both local boundaries and offsets, and the site/rules
   revision in the receipt.
   Use `[StartUtc, EndUtc)` with actual elapsed duration, including DST. For the
   explicit legacy-noon check, use `?calendar=hvo-noon-observing-day-v1` and
   resolve two consecutive local noons. Record it as a separate state/interaction
   snapshot. Capture any UTC fallback explicitly. An unavailable sunrise period
   stays unavailable. [ObservingDay and calendar][day-contract] ·
   [sunrise version][sunrise] · [calendar endpoint][calendar-api]
2. From the Day header and hero, record the selected `CaptureId`, exposure
   start, exact artifact ID and rendition/version, and the SHA-256 of the bytes
   actually displayed. In the authenticated Network panel record the exact
   thumbnail request, redirect target and final response. Confirm the capture
   and artifact association on `/gallery/{CaptureId:guid}` or its authenticated
   read response. Record the ordered exposure starts, retained count and known
   integration and quality evidence for the selected range, including gaps and
   the last admitted source before the cutoff. [Page markup][page] · [gallery
   endpoints][gallery-api]
3. Read the active schedule from `GET /api/v1/operations/schedule/`. Capture
   `ActiveRevision.RevisionId`, revision number, `CreatedUtc`, `ScheduleSha256`,
   clipped openings and coverage inputs. Preserve the UTC range and ordering.
   Record any active-revision caveat and keep observed admission/pause facts
   distinct from predicted openings. [Schedule endpoint][schedule-api] ·
   [revision contract][schedule] · [day service][day-service]
4. Inventory the period's products and jobs from the authenticated product and
   provenance views. Record `ProductId` (nightly still or time-lapse) or
   `ArtifactId` (generated-artifact library), kind, source-period identity,
   durable state, source count and lineage, observation span, creation time,
   payload/rendition digests and exact destination. Freeze evaluations/jobs
   even when a slot has no artifact. Keep historical products under their own
   immutable source periods. [Nightly contracts][nightly] · [video
   contracts][video-contract] · [generated artifact detail][product-detail]
5. Export the ordered candidate/event IDs and retained source, centered,
   assessment and final/review identities and times. Record available media
   identities and hashes, read cutoff, applied selection and page limit/cursor
   or truncation. Use the observed interval from final evidence or the center
   source when available, with explicitly labeled creation-time fallback. Freeze
   `GET /api/v1/operations/automations/` state with `StoreVersion`, read time,
   bounded history range and retained definition revisions. Record in-range
   `RunKey`, `Sequence`, `RevisionSha256`, `ScheduledForUtc`, outcome and the name
   source for each run. An empty ID list needs its corresponding `productsAbsent`,
   `candidatesAbsent` or `automationRunsAbsent` record with `empty` or
   `unavailable`, a reason and a hashed inventory of what was checked.
   [Transient contracts][transients] · [automation contracts][automation] ·
   [automation endpoint][automation-api]
6. Write these sanitized records to `snapshots/primary.json` at a recorded UTC
   cutoff. Use the same immutable snapshot and media versions in both readers.
   If reads are live, bracket each viewport capture with the same source reads.
   Hash a consistently ordered export of durable values, retaining volatile
   read timestamps separately. Compare the date, zone, calendar, period bounds,
   capture and media identity, revision, product/job versions, and event and
   automation receipts to the frozen values before and after every capture.
   A changed ID, digest, outcome, version or cutoff invalidates that comparison.
   Freeze again and recapture both sides. Changes in what a build *shows* from
   unchanged records belong in `realDataDifferences` when the difference is
   factual. Record the relative Day `route` and store the receipt hash as
   `snapshotSha256` in every production screenshot pair. Use separate, fully
   identified real canary snapshots for supplemental states. Keep one frozen
   receipt per state across its viewports.

### Pin both prototype states

Use the issue's visual authority at `b9da049ed4e1d06f9c73c5652d4ff73e392f067e`.
Extract the whole prototype directory from Git history so relative assets
resolve. Set `reference_dir` to an existing scratch directory and run this
from the repository.

```bash
git archive b9da049ed4e1d06f9c73c5652d4ff73e392f067e docs/prototypes/pipeline-operations \
  | tar -x -C "$reference_dir"
```

Open `day.html?date=2026-08-31` for the illustrated state and
`day.html?date=2026-09-02` for the generic empty state.
`initializeObservingDay` uses `createDailyProductCard` for the first date and
`renderGenericObservingDay` for the second. The generic empty page omits the
hero, timeline and lower panels. Its absence banners are the reference for a
no-session day. Keep the production page's required unavailable slots visible
where applicable. The source prototype files were removed from the inspected
tip. The retained `reference-metrics.json` and PNGs cover the illustrated state
only. Recapture both pinned states with the same browser profile as production.
[Day HTML][prototype] · [base CSS][prototype-style] · [archive CSS][prototype-css]
· [archive JS][prototype-js] · [retained reference metrics][reference-metrics]

| Prototype ID or label | Production mapping to write into `prototypeReference.mapping` |
| --- | --- |
| `capture=84220` | Selected capture ID and exact display artifact ID from the frozen night. |
| `aug31-star-trail`, `aug31-keogram`, `aug31-timelapse` | One row per primary slot. Use the corresponding recorded product ID and source-period identity or an explicit unavailable/not-produced reason. |
| `aug31-summary` | Separate Daily Summary if retained. The illustrated grid filters this item out. |
| `august-fireball / E-1042` | Real candidate and event IDs, if present, plus actual media and review availability. The illustrated confirmation, confidence and duration are sample content. |
| `Hourly Sky Motion Timelapse`, `Nightly Star Trail`, `Nightly Keogram`, `Observing Day Summary` | One row per illustrative label. Map to an actual `RunKey` and revision when backed by the receipt. Mark unmatched jobs as absent. |
| `generic-empty` (`2026-09-02`) | Map to the actual no-session case and its independently recorded range and absence evidence. |

### Required screenshots

| Role and state | 1440 × 900 | 390 × 844 |
| --- | --- | --- |
| `reference` · `illustrated` | Viewport + full page | Viewport + full page |
| `reference` · `generic-empty` | Viewport + full page | Viewport + full page |
| `production-before` · `normal-night` | Viewport + full page | Viewport + full page |
| `production-after` · `normal-night` | Viewport + full page | Viewport + full page |

Use the same Chromium version, dark appearance, OS/fonts, locale, 100% zoom
and device-pixel ratio 1. Record the profile and disable extensions that change
layout. Match the viewport in CSS pixels with `window.innerWidth/innerHeight`.
Set the viewport explicitly (for example `page.set_viewport_size` in Playwright).
At each size load the exact page, wait for the expected heading and settled
panels, then wait for `document.fonts.ready` and image decoding. Retain evidence
of failed decodes for the unavailable cases. Scroll to the top for the viewport
shot and save the entire document as a second PNG. Playwright's equivalent is
`page.screenshot(path=..., full_page=False, animations="disabled", scale="css")`
and a second call with `full_page=True`. Check the bottom of the full-page image
against `scrollHeight`; it must show the entire timeline with its key, the three
primary product positions, event preview and scheduled automations wherever
the page renders them. Keep any missing parts visible as gaps in the before
evidence. Save matched crops of the heading, hero/facts, timeline, product grid
and lower panels when full-page inspection is difficult.

## AC8 · Measure fidelity and exercise real states

### Geometry and comparisons

For each size, retain DOM JSON for reference, before and after. Apply thresholds
to production-after and retain the other measurements for comparison. In
DevTools or Playwright evaluation, measure the visible elements using
`el.getBoundingClientRect()`. Record document coordinates as
`[rect.left + scrollX, rect.top + scrollY, rect.width, rect.height]`, plus the
selector, label, computed style, viewport and `document.documentElement` and
`document.body` scroll widths. Record values before rounding. The selector
pairs below use the pinned sources. Record any verified replacements in the
deployed build receipt. [Prototype CSS][prototype-css] · [page CSS][page-css]
· [timeline CSS][timeline-css]

| Area | Reference → production | Measurement and passing threshold |
| --- | --- | --- |
| Hero and facts | `.day-cover` / `.day-health` → `.day-hero__image` / `.day-facts` | Divide the image box width and height by the corresponding facts dimensions. Absolute after-versus-reference deltas are ≤0.10 for width ratio and ≤0.20 for height ratio. Capture the raw bounds, caption and any image-fit or text-wrap differences. |
| Headings | `.day-nav h1`, `.day-timeline-panel`, `.section-heading`, `.day-detail-grid .archive-panel` → `.day-title h1`, `.night-timeline`, `.daily-products > header`, `.day-events`, `.day-automations` | Compare the title's left offset from the previous control's right edge and its top from the `.day-heading` top. Compare each `h2` offset from the start/top of its own containing section (header for products). Each corresponding offset is within 8 CSS px. |
| Axis and bands | `.day-timeline-panel .night-timeline`, `.timeline-band`, `.timeline-hours`, `.timeline-key` → `.timeline-tracks`, `.timeline-track`, `.timeline-bar`, `.timeline-marker`, `.timeline-hours`, `.timeline-key` | Track edges and axis anchors share a horizontal origin/end within 2 CSS px. Compute expected band endpoints and marker centers independently as `track.left + track.width * clamp((instant - start) / (end - start), 0, 1)` using frozen UTC facts. Compare physical coordinates and also inspect inline percentages for the 2px capture visibility floor. Maximum axis/band error ≤2 CSS px and zero filled gaps, out-of-range marks or retimed observations. Use actual local labels/offsets. Compare alignment and the visual key to the reference with illustrative band lengths and prototype clock hours masked in a derived overlay. |
| Card grid | `.daily-product-grid > .daily-product-card` → `.product-slots > .product-slot` | Compare leading/trailing edges relative to the grid and adjacent column/row gaps (`next.left − prior.right` or `next.top − prior.bottom`). Three primary slots. The largest edge or gap delta versus reference is ≤4 CSS px. The separately labeled Daily Summary and job history do not enter the three-slot count. |
| Mobile stack | `.day-hero`, `.day-timeline-panel`, `.daily-product-grid`, `.day-detail-grid` → `.day-hero`, `.night-timeline`, `.product-slots`, `.day-columns` | At 390 × 844 verify DOM, visual and tab order. Heading/actions → image → facts → timeline/key → the three product slots → any separate summary/history → events → automations. Keep the event panel before automations. Compare `max(root.scrollWidth, body.scrollWidth) − root.clientWidth` (floor at zero). Zero horizontal overflow and no clipped off-screen control or panel pass. |
| Hit targets and focus | Day controls, `.archive-subnav`, and open viewers | Measure actual pointer-hit width and height in CSS px for every enabled control, including links, retry buttons and candidate list links. Use `getClientRects()` for wrapped controls. Scroll each into view and use `elementFromPoint` at the center and just inside the edges to check for interception. Every control included in `minInteractiveTargetPx` must provide a clear hit area of at least 44 × 44 CSS px. Apply the timeline marker rule below. |

Include every enabled primary and equivalent control in `minInteractiveTargetPx`.
The inspected stylesheet sets `.timeline-marker` to `1.1rem`. A glyph-sized
marker may be excluded only if a verified `.candidate-list a` link reaches
the same candidate and return route, is reachable by keyboard, and provides a
clear hit area of at least 44 × 44 CSS px.
In each viewport's `timelineMarkerFallback`, set `markersRendered` to `true`
if any markers rendered. Record the smallest measured marker width and height
as `markerMinPx` and, if applying the exemption, the smallest verified
equivalent link width and height as `candidateListMinPx`. Keep the per-marker
measurements, candidate IDs, link destinations and access checks in the
measurement JSON. Include full-size markers and any markers without a verified
equivalent in the minimum. An undersized marker without a verified equivalent
fails the size check. Set `markersRendered` to `false` only when no markers
rendered across the tested states. [Timeline CSS][timeline-css]

At 851/850/849, 651/650/649 and 431/430/429 CSS px, hold height at 900 and
record `matchMedia` plus computed columns/alignment just above, at and below
each boundary. At 850 the prototype moves hero/lower panels to one column and
the reference product grid to two. The inspected production product grid
auto-fills until 650. At 650 confirm one product column, wrapped actions and
the production timeline's shorter tick list. At 430 confirm one facts column
and the reference event preview's one-column layout. Record the observed
deployed transitions, focus, and any clipping. A missed required transition,
missing content or broken ordering fails the probe. [Prototype CSS][prototype-css]
· [page CSS][page-css] · [timeline CSS][timeline-css]

For each viewport, create side-by-side, 50% alpha overlay and absolute
pixel-difference PNGs for illustrated reference/after and before/after. Compare
the generic empty reference with the real no-session case in the supplemental
state evidence. Align corresponding panels by their upper-left anchors at 1:1
CSS pixel scale and keep an uncropped side-by-side to show page proportions.
Retain the original PNGs, crop origins and any masks in the measurement JSON.
Mask media, illustrative numbers and factual copy in derived images only.
Report measured geometry deviations separately from differences supported by
real captures, observation times, product/run availability or site facts.

### State matrix

Record each row at both viewports using a full-page PNG and state JSON. Record
the exact route, expected and observed behavior, frozen receipt, hashes and
reason for any absent fact. Use another actual day from this installation only
when the condition needs a different day. For in-progress reads, record the
cutoff and recheck identity and mutable receipts before and after the pair.

| Manifest state | How to exercise and what to verify |
| --- | --- |
| `normalNight` | Use the primary ended night. Reconcile the representative caption/bytes and each fact to the receipt. Verify the active-schedule caveat where the night predates it. |
| `inProgress` | Capture a real open period with retained captures before rollover. Verify `In progress`, current bounds and provisional data. Keep recorded gaps and any real queued/running state visible. |
| `partialNight` | Use an ended actual night with measured partial coverage. At the inspected tip, `Partial` means positive coverage below 90% of the scheduled opening. Verify the deployed threshold and show the denominator, gaps and any independent history truncation. |
| `sparseOrEmpty` | Open a valid no-session date in the fresh installation's calendar and confirm the empty range by read. Capture a sparse case too if observed. No image from nearby dates. |
| `noPreview` / `brokenPreview` | Find retained captures without a published preview and verify the specific unavailable wording. On a real positive case use a clean browser context to block only the exact thumbnail/media GET once. Confirm the unavailable state and exact capture link with no replacement. Remove the block, use `Retry preview`, and verify that the identical capture and rendition load with matching bytes and focus returns to the capture link. Keep a network read record. |
| `unassessedQuality` | Inventory missing or mixed measurements. Unknown observations stay unknown. Verify any shown cloud sample includes its actual assessment time and usable counts use the measured population. Gaps alone populate neither lane. |
| `catalogUnavailable` | Use an observed product-catalog error or a controlled read failure of the product catalog in the isolated reader against real canary records. Distinguish the catalog error from zero results. Verify the other Day evidence and the unavailable product UI. |
| `noProducts` | Verify a successful product/evaluation read with no retained artifacts for the period. Verify the primary slots and their recorded absence/reason. A configured sample or another period's output cannot satisfy a slot. |
| `noEvents` / `noAutomations` | Verify empty results from successful bounded reads. The page reports the bound and distinguishes unavailable evidence from zero. Candidate absence does not prove detector success. |
| `invalidDate` | Open `/archive/day/not-a-date?calendar=hvo-sunrise-reporting-period-v1` after a valid page. Expect the invalid notice, calendar return with interpretation and no previous evidence. |
| `availableProducts` | When retained, verify exact-day stills/video, sources, observation span, creation and final/partial/running disclosures against catalog and job records. A concurrent job and the last published video have independent states. |
| `availableEvents` | When retained, verify observation timing, candidate/event ID and independent availability of real media, classification, confidence, duration, centered evidence and authoritative review. Only an authoritative retained record can substantiate confirmation. |

Use `not-applicable` for an available-product or available-event row only when
the checked canary range has no eligible retained item. Include a hashed
inventory with its range, cutoff, query and result. If an item exists, exercise
it on its own real date. Mark an unobserved mandatory state `blocked` and
retain the exact missing condition. Repeat the hit-target, clipping and mobile
overflow/order checks for these states and open viewers. At each size, report
the smallest included hit width and height, the timeline marker evidence and the
largest overflow across all tested states in `geometryChecks`. Preserve
partial packets while evidence is pending.

### Interaction recording

At both sizes, record the clicked/focused control, original href, final
path/query/fragment, data identity, return route and resulting focus. Use
relative application paths in the packet. Follow the links in the browser and
verify the destination data; capture a sanitized step log or trace. The table
distinguishes the inspected baseline from the candidate slice's known additions.
[Calendar links][calendar-code] · [sibling range and return helpers][slice-routes]

| Check | Expected journey |
| --- | --- |
| `previousNext` | Step previous and next across known different real day identities. Verify the same interpretation, a one-date step and exact new UTC bounds. With a slow read pending, inspect the loading DOM for hidden/cleared prior links, images, facts and viewer. In a failure/cancellation sequence, let the older read complete late and verify it never appears on the new date or error page. |
| `calendarReturn` | Click Calendar → `/archive/calendar?month=yyyy-MM` with `calendar` if explicit. Reopen the same cell and verify date, zone and period. Repeat with explicit legacy noon. Check the invalid-date return (no month for an unparseable date) and any observed UTC fallback. |
| `viewCaptures` | Click View captures → `/gallery?from=…&to=…`. `from` is the first stored UTC millisecond at or after start; `to` is the first stored UTC millisecond at or after end minus 1 ms. Compare both values, destination filters, and the linked return to the same date/calendar. Verify exclusion of the next window's first capture. |
| `captureDetail` | Open `/gallery/{CaptureId:guid}` from the hero. Match the frozen capture and artifact, then use the return to the same day and interpretation. |
| `viewEvents` / `eventDetail` | The inspected tip uses the inclusive millisecond range and creation-time query for `/transients`. The sibling `ObservedCandidatesUrl` uses `from=StartUtc`, `to=EndUtc−1 tick` with seven fractional digits and `time=observation`, plus the encoded `returnUrl`. Verify the deployed range, records and an observed interval that crosses a window boundary if one exists. Open `/transients/{CandidateId:guid}` and verify its evidence and exact-day return. If no candidates exist, record the hidden action and hashed absence proof for both journeys. |
| `viewAllProducts` / `artifactDetail` | The inspected tip links to `/archive/products?view=retained`. The sibling's **View all products** uses `/archive/products?day=yyyy-MM-dd` and `returnUrl`. Open the same artifact from the list and record the exact implemented detail route. The generic library uses `/archive/products/{ArtifactId:guid}`. `NightlyProductLinks.Detail` uses `/archive/products/nightly/{ProductId:guid}`, and `TimeLapseLinks.Detail` uses `/archive/products/time-lapse/{ProductId:guid}`. Check the applicable routes for retained types, verify IDs and source period, then return to the day. [Generic detail][product-detail] · [nightly links][nightly-links] · [video links][video-links] |
| `automations` | Open `/operations/automations` and verify the route and recorded definition name, revision, outcome and local scheduled time, or bounded empty history. Use browser Back when the destination has no day-return link. Verify the day/range is preserved. [Automation page][automations-page] |
| `errorRetryRecovery` | Use an observed transient read fault or a one-shot read failure only in an approved isolated reader of real canary records. For example, temporarily withhold that reader's access to the archive dependency used by `GetCoreAsync`, keeping the UI circuit and the canary service up. Open the same valid day. Require the `Observing day unavailable` notice with `Try again` and the actual failed read in the trace. Restore reader access, activate `Try again` without reloading, and match the recovered date, interpretation, capture/artifact and focus to the receipt. A browser disconnect or a permanently invalid query cannot demonstrate this recovery. If no safe real-source fault can be exercised, this check is blocked. [Day service][day-service] · [page logic][page-code] |
| `keyboardFocus` | Start with Tab from Archive navigation. Record `document.activeElement`, accessible name and a visible unclipped focus ring at each enabled control. Reverse with Shift+Tab, activate previous/next and candidate list controls, open a product viewer with Enter, and Tab/Shift+Tab through the dialog edges. Escape must close it and return focus to its trigger (or the heading if the trigger has gone). Verify focus/scroll at the candidate-list anchor, equivalent navigation for overlapping markers, and focus through retry and recovery. [Viewer JS][viewer] |

Use the Day page's read retries for these checks. Job retries, definition edits,
schedule changes, acquisition interruption and writes to the live canary are
outside the acceptance run.

## AC9 · Packet verification and owner sign-off

```text
issue-1016-canary/
  manifest.json
  SHA256SUMS
  snapshots/       primary.json, immutable receipts for supplementary states
  screenshots/     role and viewport PNG pairs, full-page state PNGs
  comparisons/     side-by-side, overlay, pixel-difference PNGs and DOM JSON
  interactions/    sanitized route, focus and state JSON, redacted trace ZIPs
  review/          qualified build receipt, review record and attachment receipt
```

Keep packet paths relative. Inspect pixels, DOM exports, URL/query strings,
JSON, trace entries and metadata before sharing. Remove credentials, cookies,
auth headers, storage locators, site-sensitive identifiers, internal hostnames,
LAN IPs and local paths. Retain route/query semantics, opaque evidence IDs,
CSS coordinates and byte hashes. Prefer a minimal scrubbed read/action log
to a raw authenticated trace. Keep originals under the site's restricted
retention policy. Keep the reviewable, redacted packet under durable access
control through owner review and the issue's evidence retention period. Record
the retention owner and location in the approved attachment record.

Hash the final redacted bytes of every PNG, JSON and trace with SHA-256. Include
each artifact's file and lowercase digest from `sha256sum` in the manifest.
Use `additionalArtifacts` for files without typed slots and a unique path for
each distinct file. After the manifest is final, add it and every artifact to
`SHA256SUMS` (excluding the checksum list itself). From the packet root, verify
`sha256sum -c SHA256SUMS` and compare the results with each manifest digest.
After preflight and freeze, initialize a live manifest with `pending` verdict
and `not-run` case statuses.
Fill `captures` and `geometryChecks` as evidence becomes available. Mark AC7
`pass` before AC8 so the measurements are bound to the complete comparison.
Use Python 3.11 or later with `jsonschema` installed. The `-P` option keeps
the packet root off Python's default import path. The validator checks JSON
syntax, duplicate keys, finite numbers and date/time formats. Set `SCHEMA_FILE`
to the schema's location and run this from the packet root.

```bash
python3 -P - "$SCHEMA_FILE" manifest.json <<'PY'
import json
import math
import re
import sys
from datetime import date, datetime
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker


def reject_constant(value):
    raise ValueError(f"Non-finite JSON number {value}")


def parse_finite_float(value):
    number = float(value)
    if not math.isfinite(number):
        reject_constant(value)
    return number


def reject_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key {key!r}")
        result[key] = value
    return result


def read_json(path):
    with Path(path).open(encoding="utf-8") as handle:
        return json.load(
            handle,
            parse_constant=reject_constant,
            parse_float=parse_finite_float,
            object_pairs_hook=reject_duplicate_keys,
        )


formats = FormatChecker()


@formats.checks("date", raises=ValueError)
def check_date(value):
    return not isinstance(value, str) or date.fromisoformat(value).isoformat() == value


@formats.checks("date-time", raises=ValueError)
def check_utc(value):
    if not isinstance(value, str):
        return True
    match = re.fullmatch(
        r"([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})"
        r"(?:\.[0-9]{1,9})?(?:Z|\+00:00)",
        value,
    )
    if match is None:
        return False
    # Check whole seconds after validating fractional precision and the UTC suffix.
    datetime.fromisoformat(match.group(1))
    return True


if formats.conforms("2026-02-30T00:00:00Z", "date-time"):
    raise RuntimeError("The date-time format checker accepted an impossible date")

schema, manifest = (read_json(path) for path in sys.argv[1:])
Draft202012Validator.check_schema(schema)
Draft202012Validator(schema, format_checker=formats).validate(manifest)
PY
```

The reviewer still verifies byte hashes, decoded PNG dimensions and scroll
extent, actual `windowStartUtc < windowEndUtc`, site/timezone and selected-day
identity, shared snapshot hashes, source membership, case applicability,
recomputed deltas, and the review/attachment records. JSON Schema validates
the manifest's structure and gates. It cannot read the packet files, compare
values across entries or authenticate a reviewer.

- [ ] **AC7** · Verify the live, qualified build and frozen same-night inputs.
  Review both prototype states and both production builds at both viewport
  sizes, with matching source receipts and complete screenshots.
- [ ] **AC8** · Verify the passing geometry and breakpoint probes, real state
  evidence and interaction recordings. Require 0 cross-day image substitutions,
  0 fabricated cloud, usable or confirmed-meteor claims, and 0 horizontal
  overflow at 390 × 844. Verify the 44 × 44 CSS px minimum for primary and
  equivalent hit targets and check the timeline marker measurements. If the
  packet uses the equivalent-control exemption, the owner explicitly approves
  it in the review record or requires enlarging and retesting
  `.timeline-marker` before #1016 closes. Keep missing or failing mandatory
  evidence blocked or failed.
- [ ] **AC9** · The designated owner/reviewer approves the verified evidence
  and records their identity, UTC decision time and hashes of the reviewed
  content. The authorized owner attaches that content or its durable access
  reference to #1016. Record the attachment reference and hashed attachment
  receipt in `reviewerSignOff`, then finish the manifest and checksum list
  alongside the reviewed content. Set `verdict.status` to `accepted` only after
  attachment, passing AC7–AC9 and reviewer approval. Obtain renewed review for
  any substantive evidence change. Leave all acceptance boxes unchecked while
  review or attachment is outstanding. [#1016][issue]

[issue]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016
[canary]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975
[silo]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964
[backup]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1044
[calendar]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/988
[generation]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/993
[events]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/991
[layout-pr]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1054
[timeline-pr]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1733
[slice]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016#issuecomment-7316897070
[slice-delta]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1016#issuecomment-7322572587
[slice-routes]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/67f2992623cf659ede98cb8e67f12494cbe829f5/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ArchiveCalendarPage.razor.cs#L284
[page]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ObservingDayPage.razor
[page-code]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ObservingDayPage.razor.cs
[page-css]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ObservingDayPage.razor.css
[timeline]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ObservingDayTimeline.razor
[timeline-code]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ObservingDayTimeline.razor.cs
[timeline-css]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ObservingDayTimeline.razor.css
[day-service]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Services/CameraAgentObservingDayUiService.cs
[nav]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Layout/ArchiveNavigation.razor
[nav-code]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Layout/ArchiveNavigation.razor.cs
[video]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Presentation/TimeLapseDayProducts.razor
[viewer]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Presentation/LargeImageViewer.razor.js
[calendar-code]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ArchiveCalendarPage.razor.cs#L286
[calendar-api]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentGalleryEndpoints.cs#L123
[day-contract]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent.Common/Gallery/ObservingDay.cs
[sunrise]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.Astronomy/SunriseReportingPeriod.cs#L22
[schedule]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent.Common/Scheduling/SqliteCaptureScheduleStore.cs#L13
[schedule-api]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentScheduleOperationsEndpoints.cs#L18
[automation]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent.Common/Automation/LocalAutomationContracts.cs#L263
[automation-api]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentAutomationOperationsEndpoints.cs#L19
[automations-page]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/AutomationsPage.razor#L1
[transients]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent.Common/Transients/CameraAgentTransientOperatorContracts.cs
[nightly]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent.Common/NightlyProducts/NightlyProductContracts.cs
[nightly-links]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Services/CameraAgentNightlyProductUiService.cs#L215
[video-contract]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent.Common/TimeLapses/CameraAgentTimeLapseContracts.cs#L60
[video-links]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Services/TimeLapseLinks.cs#L3
[gallery-api]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentGalleryEndpoints.cs#L216
[product-detail]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/src/HVO.SkyMonitor.CameraAgent/Components/Pages/ProductDetail.razor#L1
[prototype]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/b9da049ed4e1d06f9c73c5652d4ff73e392f067e/docs/prototypes/pipeline-operations/day.html
[prototype-style]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/b9da049ed4e1d06f9c73c5652d4ff73e392f067e/docs/prototypes/pipeline-operations/styles.css
[prototype-css]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/b9da049ed4e1d06f9c73c5652d4ff73e392f067e/docs/prototypes/pipeline-operations/archive-pages.css
[prototype-js]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/b9da049ed4e1d06f9c73c5652d4ff73e392f067e/docs/prototypes/pipeline-operations/archive-pages.js#L61
[reference-metrics]: https://github.com/HualapaiValley/HVO.SkyMonitor/blob/d3b50bacf0f06f890b4454466cc2a85bf34a9d05/docs/validation/evidence/issue-1016/reference-metrics.json
