# Local satellite planning

Satellite planning consumes the shared [orbital producer](orbital-pass-arc-qualification-v1.md)
and [orbital contracts](../contracts/orbital-elements-v1.md). Acquisition and its
schedule remain the orbital snapshot adapter's responsibility. Planning performs
no network access and runs separately from capture and detection.

## Observer, time and selection

The Observatory page supplies its selected UTC instant and displayed observer/rig
identities. The planner reads the authoritative deployment location and active
rig again and rejects a changed context. It uses the existing rig projection
factory. There is no second satellite geometry setup or assumed measured
calibration. The observer's existing height is explicitly treated as an assumed
ellipsoidal height when a stronger datum is unavailable.

An explicit name or NORAD-number filter selects a bounded population from one
immutable local snapshot. Matching and selected counts remain separate from the
snapshot's requested-population completeness. No matching record does not mean
that the sky contains no satellites. A missing result, a search-window boundary,
and a resolved threshold crossing have different meanings.

All query and product instants are UTC. Local displays retain the site timezone
and UTC reference. Retrieval age describes the snapshot source; signed element
age describes the selected orbital record at the original search endpoints.
Neither establishes physical orbit accuracy, sunlight, brightness or visibility.

The planner and Current Sky satellite diagnostics show the credit
**US Space Force / Space-Track public GP data via CelesTrak**. Search provenance
identifies the retained snapshot and its format. Selected-pass provenance names
the source dataset, retrieval instant and provider payload checksum. The display
expands older CelesTrak credit while preserving the retained manifest and its
hash. Any bundled CelesTrak GP snapshot requires approval for the exact data and
carries the same credit in its manifest and notice. See
[attribution and permitted use](../planning/orbital-data-decision-527.md#attribution-and-permitted-use).

The separate refresh job fetches CelesTrak GP CSV with OMM fields at most once
per two-hour window. A non-200 response halts refresh until operator resume.
An HTTP `5xx` also imposes a minimum 15-minute backoff. Direct Space-Track
GP refresh is an optional supplement for local planning and defaults off.
An opted-in site uses the operator's own account and polls at most once
per hour at a seeded minute away from the hour and half-hour.
[Orbital source decisions](../planning/orbital-data-decision-527.md#optional-space-track)
· [Space-Track setup](../runbooks/orbital-elements-refresh.md#optional-space-track-credentials-and-private-storage)

A valid filter with zero matching records has the explicit `NoMatches` outcome.
Its fixed UI description states matching zero and selected zero in this snapshot,
without treating the request as invalid or claiming global absence.

## Sun and Moon context in selected pass details

Each resolved start, peak and end anchor shows the Sun's geometric altitude at
the original pass observer and exact anchor UTC. The display reuses the installed
`IPlanetEphemeris` and shared `SolarAltitudeClassifier`, and names the ephemeris
model version. Day means Sun altitude at or above 0°, night means at or below
−18°, and twilight is the interval between. These are display conventions, not
capture-policy thresholds or satellite-visibility decisions. Refraction,
observer-height horizon dip and custom obstructions are not applied.

The offline disk ephemeris gives the Moon's topocentric geometric altitude for
the original observer, including the recorded elevation. The illuminated disk
fraction comes from Astronomy Engine's Earth-centered (geocentric) illumination
calculation at the same anchor time. Satellite sunlight comes from the orbital
prediction.

Only declared anchors inside the retained arc's connected segments are evaluated.
Missing ephemerides or invalid/unavailable positions display Unknown; unresolved
anchors retain their existing unresolved status. Each body is evaluated at most
three times when the selected arc/context changes. The display toggles reuse
those results.

Sky darkness does not show whether a satellite is sunlit, bright, detected or
optically visible. Cloud observations are unknown on this panel. Earth-shadow
modelling, measured association and complete cadence/physical qualification remain
separately retained work. The bounded software evidence and
issue disposition are in [the solar-context validation note](../validation/satellite-planning-solar-context.md).

## Site horizon in selected pass arcs

When the active rig carries a versioned installation horizon profile, the arc of
a selected pass is evaluated against it. The planner binds the profile to the
pass observer, the retained deployment location and the rig's geometry and
calibration, and applies the angular test that star overlays and capture
satellite tracks use. Samples, and the segments joining them, that are
obstructed, lie over unknown terrain or cannot be matched to that geometry are
omitted by default, so the drawn path splits there. The planner displays the
profile revision and identity. Clear **Apply site horizon to angular view** to
inspect the entire geometric arc, including obstructed or unknown portions.
The configured-rig preview continues to apply the site horizon.

This is display eligibility, not a visibility or detection claim. The retained
orbital product keeps every original sample. Unknown terrain is never treated as
clear sky. A rig without an active profile keeps the geometric-horizon behaviour
and asserts nothing about obstructions. The solar altitudes above stay geometric
and do not use the profile.

Profiles are entered, previewed and explicitly activated on Camera & Rig. The
angular model, its bounds and the eligibility rules are in
[the rig installation horizon contract](../contracts/horizon-obstruction-v1.md),
and the virtual acceptance evidence is in
[the horizon-obstruction validation note](../validation/horizon-obstruction-1394.md).

## Local time inputs

`AddCameraAgentSatellitePlanning(configuration)` provides the consumer seam in
`CameraAgent.Common.OrbitalPlanning`. Host UI registration is separate. The
CameraAgent host composes the planner and authenticated UI adapter after
`AddCameraAgentInfrastructure`. That infrastructure supplies the singleton
`IOrbitalSnapshotReader` from the local verified orbital store; it supplies
neither EOP nor leap-second data. The planning registration resolves those from
the pair bundled with each release, a newer pair adopted by the optional managed
refresh, or an explicit override (see
[Bundled and refreshed time data](bundled-time-data-v1.md)). Refresh and planning have independent enabled
options: disabled or halted refresh still leaves the same validated
last-known-good snapshot usable for explicitly enabled planning.

The `CameraAgent:SatellitePlanning` options are deliberately unconfigured by
default:

| Option | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Permit explicit local planning requests. |
| `AllowStaleDiagnostics` | `false` | Allow explicitly qualified stale diagnostic records under the selection policy. |
| `EarthOrientationPath` | absent | Override: fully qualified path to retained, approved finals2000A bytes. |
| `EarthOrientationSha256` | absent | Override: expected SHA-256 of those exact bytes. |
| `LeapSecondsPath` | absent | Override: fully qualified path to retained leap-second bytes. |
| `LeapSecondsSha256` | absent | Override: expected SHA-256 of those exact bytes. |
| `TimeDataRefreshEnabled` | `false` | Allow the reserved daily automation to download and adopt a newer pair. |

With none of the four override settings present, planning uses the pair bundled
with the release in `time-data/` beside the application (`/app/time-data/` in the
image): `finals2000A.daily.extended`, `leap-seconds.list` and their
`provenance.json`, or a managed pair under `<RawIngressRoot>/.time-data/` when
the refresh has adopted one. Of the verified pairs that continuously cover the
planning window, the one whose planning coverage ends later is used (the bundled
pair wins a tie), so the pair a refresh replaced stays in use until the new one
covers the window. Each resolution verifies the files against the SHA-256 values in
their provenance record and parses them; a mismatch or malformed record leaves
that pair unavailable. Setting any of the four selects the override, which must
then be complete and valid. An incomplete or invalid override makes planning
unavailable with a reason; it never falls back to another pair, and CameraAgent
never writes the configured files. Only an options change, a new release, a
refresh adoption or a later planning window makes another pair active.

The file source reads at most 8 MiB of EOP and 64 KiB of leap data. An embedding
host may instead provide `ICameraAgentOrbitalTimeSource` to return an already
resolved immutable `OrbitalTimeData` and its source. No planning or capture route
downloads time data; only the reserved `time-data-refresh` automation does, at
most once a day, when **Time-data refresh** is on. Repository test fixtures are
never default installed runtime inputs.

Absent, malformed, mismatched, expired or uncovered inputs remain unavailable.
The original query interval is checked before loading the orbital snapshot or
projecting the sky; selected element epochs are checked after record selection.
The existing time model rejects unsupported leap crossings and missing daily
EOP brackets. Bulletin A rapid observed-only rows are gaps, so the weeks between
the last final (Bulletin B) value and the first prediction are unsupported.
Planning is supported up to the earlier of the last EOP row and the leap-second
list's expiry; past it, the planner returns `TimeInputsUnavailable` with that
coverage end rather than an approximation. Geometry-free pass arcs require actual retained EOP; nominal-zero
diagnostics are not a fallback. Final/predicted EOP quality, coverage and hashes
remain in the producer's model facts. Returned messages omit local paths.

### Enable local planning

**Observatory & location → Orbital refresh & satellite setup** offers independent
**Orbital refresh**, **Satellite planning** and **Time-data refresh** switches from
the settings catalogue. The equivalent CLI commands are:

```bash
hvo-sky config get satellitePlanning.enabled
hvo-sky config set satellitePlanning.enabled=true
hvo-sky config set timeDataRefresh.enabled=true   # optional: keep time data current between releases
hvo-sky time-data                                 # active source, coverage, last refresh and adoption
```

Planning and the time-data refresh use the existing live options monitor: saving
either switch applies immediately. Orbital refresh needs a CameraAgent restart. The catalogue exposes
both switches as the existing v1 enum choices `false`/`true` (Off/On), and writes
JSON Booleans to `state/identity/appsettings.local.json`. Environment variables
and `config/secrets` override the file; the web UI and CLI show the source and
refuse ineffective writes. Use `satellitePlanning.enabled=false` to turn planning
off without changing retained snapshots or capture.

Turning planning on is enough: the bundled time data needs no hand-placed files.
To use other approved files, configure all four override paths/hashes in the
options table, using absolute paths readable inside CameraAgent. The setup panel
displays the active source (bundled, refreshed or override), each file's status,
path, SHA-256 and provenance, the final and predicted EOP spans, whether the
checked window uses final or predicted values, and the exclusive leap-second
expiry. Its refresh facts show the planning coverage end (and plainly when it has
expired or no verified pair covers the current time), the refresh switch and whether the daily automation exists, the last
attempt with its outcome and reason, and the last adoption; a failed refresh is
shown there and never as expiry. The panel makes no download request and never
substitutes nominal zero EOP. Without the refresh, the bundled pair ages with the
release and an upgrade brings a newer one. To keep it current between releases,
turn **Time-data refresh** on and create the reserved daily automation from
`/operations/automations?setup=time-data` (see
[Managed refresh](bundled-time-data-v1.md#managed-refresh)). The panel checks the default six-hour window from the selected scene
instant; an explicit search still validates its actual window and selected
element epochs. Read-only paths are visible only through the authenticated setup
surface; planner responses continue to omit local paths.

The panel explains disabled planning, no validated orbital snapshot, missing or
invalid time data (an incomplete or invalid override, or neither the bundled nor a
refreshed pair verifying), a configured SHA-256 mismatch, and expired/outside time coverage.
Expired coverage names the source and the date coverage ends. Each reason links to the switch, Software & Catalog refresh setup, or
the read-only time-data setup instructions. A hash match by itself does not mean
the file parsed or its coverage is usable. After replacing hand-configured bytes,
update their pinned hashes to adopt the pair explicitly, then reload setup status.

Capture-time **Predicted satellite tracks** use the separate
[opt-in capture graph](../runbooks/capture-satellites.md#opt-in-graph).

## Bounded planning and detail

Searches run outside the UI circuit through a single active-work gate. A busy
planner returns promptly instead of building a queue. The policy caps a search
at 24 hours, 32 selected objects and 128 pass results. Search and selected-arc
producer work each have a 1,500 ms bound. Caller cancellation propagates.
These bounds cover numerical work, not loading local data. The first request
after activation, cache eviction or relevant retention changes can load and
validate a snapshot on the background work path. The #528 synthetic workload
measured a cold read near 0.97 seconds with 2.1 GB allocated; #1425 and #1422 own
reader and canonical-serialization improvements. This is not a 1.5-second
end-to-end or five-second capture guarantee. The two-snapshot cache avoids I/O
only while its identity and retention-generation checks remain valid.

At most four original-query sessions are retained for ten minutes, with a
128 MiB aggregate source-byte/product allowance. That allowance counts retained
source payload and canonical product bytes; it is not a claim about exact
managed working set. Expired, evicted or incompatible details require a new
search. Identical validated requests can reuse complete numerical results from
a retained session and receive a new search handle. Partial or unavailable
results are recomputed on retry. The cache key binds site, rig and obstruction
profile, snapshot, time window and input/model identities, search filter and
policy, and work bounds. UI generations discard superseded completions.

The list displays eight rows per page. Each row shows object identity, start and
end boundary types and times, peak time and maximum elevation, element ages,
and computation status. The selected-pass detail shows the full arc, including
available anchor directions and geometric twilight. Adding that context to
the rows is tracked in [#1393](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1393#issuecomment-7269355758).

Selecting a row uses its original search identity and exact canonical parent
pass hash. It never creates a narrower search, reselects an element epoch or
substitutes a newer snapshot. Site, rig, snapshot, model and time-input changes
invalidate incompatible detail requests. Numerical Complete/Partial/Unavailable
status remains independent of population completeness and facade availability.

## Presentation

The angular planning diagram includes off-rig portions and can show the full
geometric pass. A separate configured-rig preview uses the existing projection. Both
respect declared segments and exact available anchors. Missing or clipped
boundaries are labeled accordingly; no gap is joined or extrapolated.
An isolated accepted sample remains a distinct prediction point with a UTC title,
including when a narrow rig admits only one non-anchor sample.

`OrbitalTrackPresentation` converts already-resolved exposure tracks into the
existing typed presentation payload. Its `PredictedSatelliteTracks` layer is
independent from measured transient trails. Orange dashed paths, endpoint
circles and bounded optional labels identify predictions without implying a
detection. The capture graph can hide object labels while keeping its required
caption, exact trajectory, and canonical source facts.
Image-layer strokes default to one pixel, with two-pixel-radius endpoint rings.
Planning paths also use a one-pixel stroke; pass-event and isolated-point radii
are three and two SVG units, with one-unit outlines. Per-overlay line width,
marker size and marker visibility settings remain future configuration work.
Mandatory caption text also retains applicable stale-element, source-validity,
configured-geometry and nominal-zero-EOP diagnostic warnings. These qualifications
remain visible when every optional object label is omitted; a raster unable to
carry the complete required caption is rejected explicitly.

`CreatePayloadAndSourceFacts` also returns the exact producer-versioned source
envelope bytes. Their SHA-256 equals the payload's source identity. An artifact
adapter can retain that envelope and its referenced canonical tracks through
the existing metadata/layer-product lineage. The converter never reads base
pixels, reapplies readout transforms, propagates an orbit or silently truncates
geometry that exceeds its explicit presentation bounds.

Current Sky shows a retained compatible prediction as a separate control.
Without one, it reports that no compatible prediction was retained for the
capture. A planner result is not substituted for historical capture evidence.
Saved stacks retain only selected layer identities through the existing frozen
manifest/materialization path. Raw and calibrated detector inputs receive none
of these annotations.

## Acceptance boundaries

Orbital refresh and managed time-data adoption are available as separate opt-ins.
The capture graph can publish exposure-specific predictions bound to the exact
snapshot and capture geometry. Component and frozen-input examples cover
software behavior with known inputs. Live refresh and adoption, measured
calibration, physical orbit and illumination accuracy, and optical visibility
require separate evidence. #530 tracks measured streak association. #1395 tracks
the five-second frame-available-to-local-publication qualification by hardware
and resolution.
