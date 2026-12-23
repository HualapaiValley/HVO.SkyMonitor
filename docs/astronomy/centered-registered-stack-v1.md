# Centered registered stack

`centered-registered-stack` is an opt-in Processing window recipe, separate
from `rolling-mean` and historical replay. Its caller supplies exactly five
ordered slots (`−2` through `+2`), including reasons for holes and the exact
reference capture and qualified linear artifact at offset zero. The recipe
does not choose a cadence, extend a deadline, find a current calibration, or
replace the reference. Registration does not publish a live view.

## CameraAgent preset

Use the [installer switch](../runbooks/deployment-installer.md#centered-registered-stacking)
or the [physical-camera configuration](../runbooks/zwo-asi-sdk.md#registered-stack-preset).
The opt-in value is `centeredExposure.stackPreset = "centered-registered-stack"`
with execution version `cameraagent-centered-exposure-v1` and a stable local
camera ID. The installer uses `primary`. A centered exposure profile without
the preset retains its existing pipeline.

The preset uses durable, optional raw calibration, fixed exposure measurement,
independent prediction and measured astrometry on every exposure. The installed
catalog selection is pinned through magnitude 5. The prediction uses the same
depth and a 2,500-object bound independent of the presentation label limit.
Missing or incomplete catalogs prevent activation. A rejected solution can still
allow relative registration. The normal measurement and geometric verification
criteria below apply to both paths.

On an installed site, a star catalog select or rollback changes the mounted
catalog. CameraAgent can stage a schedule draft with the new pin while the
active schedule and retained captures keep their original pins. In
**Operations → Health & diagnostics**, check **Registered stack**. In
**Operations → Schedule**, choose **Review apply** for a pending draft that pins
the installed catalog and preserves the selected rig equipment, or
**Review rollback** if it predates the active revision. With no pending draft,
the signed-in health view identifies a compatible revision among the newest 20
shown in **Revision history** and gives the corresponding action.

If the pending draft already pins the installed catalog but its equipment
differs from the selected rig, complete any pending named-rig restart and
check **Registered stack** again. If the equipment can be matched in
**Operations → Schedule**, edit that pending draft to match the selected rig
and save it. The editor preserves the pending draft's opaque options,
including its catalog pin. Use **Review apply** on the saved draft, or
**Review rollback** if it predates the active revision.

If no compatible revision is available and no pending draft pins the installed
catalog, restore the catalog pinned by the active schedule with
`hvo-sky-install catalog select`. Use that same action if the pending draft's
equipment cannot be matched in the editor. The Schedule editor and API restore
opaque options for the existing solver step from the pending basis, or from
the active basis when no draft is pending. Editing that step keeps the basis's pin.
CameraAgent skips re-staging unchanged file profiles, even if the matching
revision has fallen outside the newest 20 rows.

A named graph can retain its own immutable astrometry pin, including a
`configured-basic` revision selected by rollback. After applying the schedule
revision, check **Registered stack** again. If the graph warning persists,
select the refreshed **configured-basic** revision in **Operations → Pipeline**
or activate a matching named graph. Per-exposure astrometry can fall back to
relative registration or a single exposure while a pin differs. See the
[catalog lifecycle runbook](../runbooks/deployment-installer.md#catalog-lifecycle).

For the preset the dispatch calendar allows shutter jitter of at most one
fifth of the interval, capped at one second. Each slot still needs its own
attempt and measured timing. The calendar reserves 15 seconds after forecast
acquisition for the last neighbor's measurements and plate. The registration
worker has the existing 30-second bound after that cutoff. No worker can move
the cutoff after dispatch. Capture continues on its own schedule. A window
can use fewer than five exposures and Current Sky can retain a single reference.
Gallery cards reopen the original retained centered product by base and revision.

## Closure and readback

At close, construct artifact pins with `CenteredStackArtifactPin.FromHeader`
from committed descriptor and journal fields plus the committed payload checksum.
Use `CenteredStackRetainedInputReader.BindCommittedMeasurement` on the exact
cutoff-visible step-three settlement and the pinned rig geometry. Pass the
result and the artifact pins to `CenteredStackExposurePin.FromCommitted`.
This pins the measurement reason, delivered linear layout and complete artifact
header without opening pixel files. A plan missing an envelope digest or its
linear layout requires reconstruction from verified committed metadata.

For exposures with a complete valid lattice, `CenteredStackValidityMask.PinAllValid`
streams the checksum without reading or allocating a pixel plane during closure.
Use `OpenAllValid` against the frozen pin after acquiring the raw and linear
custody. A nonuniform mask must have its own committed payload and checksum.
The same canonical artifact headers must be used at close and reopen.

Reopen the evidence by its committed identity and plan digest. Its reader binds
the base variant, channel order and dimensions to the frozen publication.
The reader also requires every contributor's retained map and verification
report to agree with its registration method. `VerifyPlanes` checks the
recipe, exact layout, payload and lineage of each plane. It counts each
slot's support bits, including pixels with just one bit set.

New execution uses `centered-direct-registration-v2` with
`direct-centroid-similarity-v4` and the reference-aperture footprint policy.
The producer version and normalized values change the execution and output
identities for the same frozen plan. The outer evidence schema and input
validity-mask identity stay the same. The reader reopens valid v1 products by
their original identities and validates the persisted planes. The writer
requires the current recipe identity bound to the request's selector and
plan. Re-executing a plan with the current producer yields v2 identities.

## Alignment and pixels

- Coordinates are delivered-image pixel edges, with the center of pixel
  `(i,j)` at `(i+0.5,j+0.5)`. Use each member's own observation midpoint for
  sky mapping. The center exposure is sampled at identity. For a neighbor,
  evaluate the inverse direct map on each reference pixel center, then use
  only positive-weight bilinear taps. An out-of-range or invalid tap excludes
  that source at that point. The stencil does not extrapolate. All maps are
  restricted to the reference's calibrated geometric footprint, regardless
  of whether the center sample is clipped or masked at an interior pixel.
- With a compatible, verified retained plate solution on each endpoint,
  map through their common sky coordinates and check the pair against
  retained centroids. With an absent or valid rejected solution, a direct
  orientation-preserving similarity fit may be used instead. The fit must
  pass distinct source and reference holdouts, field coverage, residual and
  ambiguity checks. A similarity is not an absolute sky solution. No map is
  borrowed from an adjacent capture. Invalid retained evidence fails closed.
- Only matching, supported Mono16 or Bayer RGGB16 readouts with known stored-code
  mapping and black/white levels are eligible. Geometry, linear response,
  recipe and actual integration, gain and offset must agree within a window.
  The recipe excludes sensor-white and corrected-white values independently.
  Normalization-only and reference-calibrated products retain different
  provenance; they are not mixed. A Bayer sample is reconstructed on its
  declared local CFA phase, at full delivered resolution, before resampling.
  Its 1-pixel border and invalid 3×3 neighborhoods do not contribute.

The relative-map ambiguity check searches every eligible centroid in both
fields after the disjoint training and holdout checks. An alternate must have
at least eight matches, the combined minimum for the fit and holdout sets, and
evidence inconsistent with the selected map. A sufficiently spread subset
that meets the same residual bounds can veto even when a looser search match
falls outside those bounds. The ambiguity pass can only reject
the selected map. A field over 192 eligible centroids on either side, or a
search that uses its 250 million spatial probe budget, yields
`AmbiguityCheckLimitExceeded`. The recipe records a registration rejection
for that neighbor. The verified plate-pair path does not use this relative-fit
limit.

The [registration review](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1956#issuecomment-7068066333)
records x64 measurements from source `8ea3dd1f` for one neighbor comparison.
At 92 points per side the relative fit took 3,760 ms and returned `Verified`.
At 192 points per side it took 6,389 ms and returned
`AmbiguityCheckLimitExceeded`. Four comparisons at the latter observed cost
would take about 25.6 seconds in a five-slot window. Use the readings as
historical scheduling evidence. The review records the machine architecture
and gives no timing guarantee for the current fit or for another machine.

## Result and limits

The result is an arithmetic mean in the qualified input's **stored linear
code units**, with unit contribution weights, one final rounding, no white
balance/stretch, and no pixel-area correction. It preserves neither an
absolute photometric calibration nor guaranteed aperture-integrated flux
under arbitrary projection and clipping. Alignment cannot undo motion blur
inside an exposure.

Reopen the evidence together with its complete set of `mono` or `red`,
`green`, `blue` UInt16 planes and the `support` UInt8 plane. Support bit `i`
identifies slot `i` in plan order. A display-valid pixel has at least two bits
set. Its effective integration is the sum of those slots' actual exposures,
not the window span. Whole-product integration and time range describe all
actual contributors; the reference midpoint describes output geometry. A
qualified center without a publishable stack remains a single exposure. With
no usable center, there is no replacement stack or drawable neighbor.

Inputs are bounded to 6.5 million delivered pixels per exposure, 40 artifacts
and 224 MiB of combined payload for one call. The recipe processes one source's
decoded/reconstructed scratch at a time and keeps one accumulation grid.
Those are hard input limits, not a statement about worker concurrency or an
exposure-duration qualification. A missing pinned Ready input is retryable;
it is not permission to change a frozen window's coverage. Use the evidence
reader to verify layout, checksums and contributor lineage when reopening, and
retain both endpoints' plate dependencies if a published trail will use their
map. Physical-camera accuracy is not qualified by the virtual checks.

## VirtualSky evidence envelope

The actual sensor-pixel comparison uses a verified equidistant VirtualSky
catalog and retained plate pairs. The sampled cells include 1 s native
Mono16 at 60 s spacing with three exposures, 20 s native Mono16 at 120 s
spacing with three exposures, and 1 s native RGGB16 at 30 s spacing with
five exposures. The native Bayer comparison scores red, green and blue
separately. One-second Mono16 mirror and roll use the same three-exposure
comparison. Mono16 ROI with 2×2 digital-average binning uses an independent
delivered-coordinate grid and coverage checks at 120 s spacing.

The 20 s, 60 s spacing controls exercise a partially registered Mono16
window and a Bayer single-exposure fallback. Those controls cover rejection
and independently computed geometry where a verified map is available. The
positive sharpness and aperture-code comparisons use isolated apertures that have
all contributors and at least 3 px between the first and last predicted
placements. A positive 20 s native Bayer stack, 60 s stacked exposures and
physical-camera accuracy are outside the measured envelope. Aperture-code
ratios characterize the selected VirtualSky cells. Integrated flux and
automatic mixing across acquisition settings require a defined product
policy and a separately validated recipe.

The installer keeps the site's existing raw signal model. A dim simulated sky
can yield only single exposures, even when many faint candidates were detected.
To reproduce a high-signal verification on a disposable VirtualSky site, use
the native 1936×1216 ASI174 Mono16 profile, 20 s integrations, gain 150, 25 s
minimum start interval, HYG v4.4 and the following simulation options in the
test module document. Keep the existing ASI174 response enabled. These settings
change the simulated sky and are separate from the installer switch.

```json
{
  "seed": 2025,
  "illuminationMode": "ControlledNight",
  "maximumMagnitude": 5,
  "maximumResults": 2000,
  "magnitudeZeroElectronsPerSecond": 60000,
  "backgroundElectronsPerSecond": 2,
  "psfSigmaPixels": 1,
  "psfRadiusPixels": 4,
  "vignettingStrength": 0.25,
  "shotNoiseEnabled": true,
  "constellationIds": [],
  "includeConstellationEndpointStars": false,
  "solarSystemBodies": []
}
```

In the #2547 disposable run all four neighbors passed the plate-pair check.
Across 223 isolated unsaturated stars with full support and 2.5–5 px of
endpoint motion, median major-to-minor axis ratio was 1.48 in the ordinary
five-image mean, 1.03 after registration and 1.02 in the reference. The
registered centroid offset from the reference was below 0.03 px at the 95th
percentile. This is a simulated-night comparison. Actual signal, geometry,
host load and sky conditions determine which neighbors pass at a site.
