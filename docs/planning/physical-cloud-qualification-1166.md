# Physical cloud qualification for #1166

**Status: Unactivated hardware-qualification preparation (`#1166` remains open and unclaimed for physical hardware execution until operator rig, clear/partly-cloudy sky window, and reference-method authorization).**

The November 11, 2026 triage moved the installed-rig remainder of #1004 to
#1166 after the software merged in PR #1722 (`4708bbc3`). This protocol covers
the full-frame ASI174 clear-reference and input calibration, fractional accuracy,
authenticated Current Sky and gallery acceptance, and owner validation of the
candidate graph on an existing installation. Optical calibration and astrometric
qualification remain with #1107. [Triage decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166#issuecomment-6806470658)

## Authorization and manifest

Before capture, have the operator approve the sensor and optics pair, clear and
partly-cloudy windows, independent sky reference method, signed-off tolerances,
and isolated qualification state. Record separate approval for any activation on
the existing installation. Defer a window if clock alignment, power, cooling,
or the reference instrument is unstable.

Freeze a versioned campaign manifest with the following inputs.

- Pin the physical ASI174 unit, lens, focus, mounting/orientation, dome, location
  identity, and optical/calibration and mask revisions. Record the clock source
  and measured UTC offset for both the camera and reference instrument.
- Pin full-frame 1936 × 1216 linear Mono16 readout, including ROI, binning, stride,
  byte order, ADC and container depths, packing, stored-code transform, and
  `levelCodeSpace`.
  Verify effective gain, exposure, offset, temperature regime, and integer black
  and white/saturation levels in the declared code space against the installed
  readout and its calibration evidence. The sample's virtual levels describe its
  fixture.
- Pin the CameraAgent revision, active capture-profile and graph revisions,
  image circle, horizon and exclusions for the independent sky footprint, and
  the effective assessment options and processing identities.
  Record the effective rather than requested settings for each capture, plus UTC
  exposure bounds, temperature, sky/precipitation context and raw SHA-256.

## Qualify and bind the clear reference

`ZwoAsiCameraModule` currently admits only `OpaqueContainerV1` with
`StoredContainer`, `BlackLevel == 0`, and `WhiteLevel == 65535`. It requires
`useUnvalidatedCameraAtOwnRisk: true` for models other than `ASI676MC` and
`ASI178MC`. `CloudAssessmentRecipe` rejects opaque input with `InvalidLayout`.
Before physical ASI174 captures can pass `CloudAssessment`, establish a decoded
linear stored-code transform from controlled ASI174 packing evidence and update
`ZwoAsiCameraModule` to admit it with calibrated integer black and white levels
in the declared `levelCodeSpace`. For the model gate, validate and add ASI174 to
the validated list or record explicit owner risk acknowledgement.
[ZWO ASI SDK runbook](../runbooks/zwo-asi-sdk.md)

1. Collect clear candidates with the fixed readout and calibration. Qualify a
   clear exposure independently using the approved reference method, including
   evidence of usable unsaturated signal and spatial support across the declared
   footprint. Hold out separate clear captures and partly-cloudy windows for
   validation. The selected reference must come from a different capture and
   must exclude the assessed artifact from its source lineage.
2. Retain the settled v2 `ArtifactManifestV2` and its immutable linear pixel
   payload in Silo. Record the artifact ID, manifest and payload SHA-256, and
   source lineage. Designate it explicitly with
   `CloudAssessment.options.clearReferenceManifestPath` using
   `silo/raw/<artifact-id>.json` (32 hexadecimal GUID digits, no hyphens), or a
   manifest name already registered to exactly one eligible calibration-library
   artifact. The loader verifies reconstructability from the retained layout and
   checksum. CameraAgent bundles no clear reference and never selects one
   automatically. [Provisioning runbook](../runbooks/cameraagent-cloud-profile.md#clear-reference-provisioning)
3. Check an actual retained input against the reference under the exact candidate
   binding. The recipe compares layout, including the stored-code transform and
   `levelCodeSpace`, integration, and the recorded rig, orientation, calibration,
   mask, sensor, setpoint, processing-profile and location identities. Ordinary
   capture hashes the active capture profile's processing configuration. Centered
   exposure uses the bound graph's processing configuration. Changing the
   reference setting in the hashed configuration can invalidate a previously
   compatible reference. If the supported capture and provisioning path cannot
   settle a compatible pair, leave the candidate provisional and retain the
   mismatch evidence. Preserve both descriptors unchanged.
   [Compatibility check](../../src/HVO.SkyMonitor.Processing/CloudAssessmentRecipe.cs)

## Compare fractional cloud cover

Use a time-synchronized, independently calibrated sky imager with coverage of
the declared footprint. Two reviewers blinded to CameraAgent's estimates label its
frames as clear, cloud, or unresolvable under predeclared thin-cloud and haze
rules. Align the labels to the ASI174 pointing and projection, mask the frozen
obstructions and horizon, then pair by exposure overlap and corrected UTC
midpoint. Save reference originals, the registration/mask revisions, separate
annotations, disagreements and adjudication with checksums. Include uncertainty
from timing, registration and labels in each reference fraction. Keep these
reference labels outside the processing graph.

`CloudAssessmentRecipe` supports normalized geometry through `ImageCircle`,
`HorizonRadiusMillionths`, and `ExcludedRegions`. The current
`CloudAssessmentCaptureProcessingStep` forwards only the seven scalar recipe
options and leaves all three geometry options `null`. The step-option JSON binder
silently ignores those keys. Adding them to the stored processing configuration
still changes `Profiles.Processing.Sha256`. Implement geometry-mask forwarding in
`CloudAssessmentCaptureProcessingStep` before claiming masked-footprint agreement.
With the current step, reconstruct support using its effective unmasked
`CloudAssessmentOptions`. Use the retained grid and region counts to document
where that support differs from the independently masked sky footprint.

Compute the independent labeled cloud fraction on the same valid tiles and
accepted sample support as `cloud-assessment-v1`. Reconstruct that support from
the paired raw inputs and frozen effective options. Weight each tile's independent
labeled fraction by its accepted sample count and include unknown labels in the
reference uncertainty. Record the excluded and unknown area against the
predeclared footprint. Determine pair eligibility from the reference evidence
before inspecting product results.
Report the independent solid-angle sky fraction over the common footprint.
Declare and test any solid-angle accuracy claim separately because the product
weighs classified tiles by accepted samples. The VirtualSky partial fixture's
82.123% classification with a 50% scenario parameter is software evidence only.
[Assessment contract](../contracts/cloud-assessment-v1.md) · [Virtual evidence](../validation/cloud-profile-1004.md)

### Proposed pass/fail tolerances

Freeze these planning values or operator-approved replacements before opening
the held-out set. Start with nighttime captures. Use separate tuning and
held-out windows, with partly-cloudy pairs spanning thin and opaque clouds and
different radii and azimuths. Retain per-frame product and reference fractions,
signed error (product minus reference), absolute error, support, status and
reasons. Convert `coverageMillionths` to percent by dividing by 10,000. Score
accuracy on supported quantified pairs and availability on all eligible pairs.

| Check | Pass | Fail or withhold acceptance |
| --- | --- | --- |
| Held-out evidence | At least two independent windows and 20 eligible pairs per clear and partly-cloudy stratum. Record attempted, excluded and quantified counts by window. | A missing stratum, too few pairs, or overlap with reference selection or tuning leaves that claim provisional. |
| Reference pair eligibility | Overlapping exposures with corrected midpoints within 2 s. At least 80% of the declared footprint is independently reviewable, with a reference uncertainty half-width of at most 5 percentage points (pp). | Record and exclude only independently ineligible pairs before scoring. If the remaining evidence is too sparse or uncertainty can change the verdict, withhold acceptance. |
| Quantified availability and support | At least 90% of eligible matched frames in each stratum produce quantified coverage with valid tiles covering at least 80% of the declared footprint jointly with the reference. | Count null estimates and inadequate product support against availability. Excess unusable estimates fail the declared scope. |
| Clear accuracy | Every quantified clear pair has absolute error at most 5 pp. | Any larger clear error fails the declared scope. |
| Partly-cloudy accuracy | Mean absolute error at most 10 pp, nearest-rank p90 absolute error at most 15 pp, and absolute mean signed bias at most 5 pp over quantified pairs. Check for systematic errors by window and sky region. | An exceeded tolerance fails the declared scope. Unresolved regional bias or an uncertainty-sensitive result stays provisional. |

Record overcast and contamination separately if observed in an authorized
window. Give unrun conditions an explicit ledger entry. A qualified result
applies only to the measured rig, settings, sky conditions and footprint.

## Owner validation and rollback

- In isolated state, exercise the known clear and partly-cloudy cases alongside
  no-reference, incompatible setpoint or graph, and corrupt reference controls.
  Expect `cloud.missing-clear-reference` or `cloud.incompatible-clear-reference`
  with null coverage in the first two negative cases. Corrupt reference evidence
  fails the optional branch. Confirm raw and preview publication survive, and
  unavailable or contaminated output has no selectable measured cloud layer
  with `requireQuantifiedAssessment: true`.
- With authenticated operator access during the authorized rig window, verify
  Current Sky and the corresponding archived capture against the archived
  `dashboard.html` design.
  Confirm the Diagnostics cloud mask and label use the exact retained capture
  and assessment. Check the disabled control if the layer is absent. Record
  capture, reference and product identities and authenticated screenshots.
  Use `GET /api/v1/operations/gallery/current` and
  `GET /api/v1/operations/gallery/{captureId}` for retained readback evidence. The
  #1722 component/service screenshot is the earlier software fixture.
  [Dashboard reference](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/7719263037a631fad37b4edcbf6aaffb3d7aa2a5/docs/prototypes/pipeline-operations/dashboard.html) · [Gallery endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentGalleryEndpoints.cs)
- Record the active graph, capture-profile binding and registry version before
  changing anything. Retain the prior graph and reference manifest/pixels and
  verify they are readable through the rollback window. Configured references
  receive processing retention holds. Verify the prior reference's retention
  independently of the candidate graph's hold.
- After owner approval for the existing installation, use **Preview plan → Save
  immutable draft → Validate → Review activate** with the candidate's qualified
  reference already bound. Confirm each revision-table action in its modal. Saving
  or generating configuration leaves activation to the owner. A refused candidate
  leaves the prior graph and reference in use. If the activated candidate fails,
  select **Review rollback** on the eligible prior revision in the table and confirm
  with the current registry version. Restore any separately changed capture-profile
  binding through its approved change procedure. Verify the effective identities,
  raw/preview continuity and the prior layer's expected availability after rollback.
  Preserve failed evidence without replacing the prior reference.
  [Graph operations](../runbooks/cloud-assessment-options.md)

## Disposition ledger

Use one row per rig/profile/reference and claimed condition. Record manifest and
evidence hashes, reference uncertainty, counts and error statistics, the gate
result, activation or rollback evidence, reviewer, and next action.

| Disposition | Use |
| --- | --- |
| `accepted` | Compatibility, physical accuracy and applicable owner/presentation gates passed for the exact declared scope. Record the separate activation decision. |
| `provisional` | Authorization or evidence is pending, including an unrun condition or inconclusive comparison. Keep the prior selection while resolving the gap. |
| `unsupported` | A demonstrated compatibility, accuracy or operator acceptance failure rules out the declared configuration. Record the failed gate, prior selection and any narrower scope to evaluate. |

Initial entry: installed ASI174 profile, reference, sky strata, presentation and
rollback are `provisional` and **unrun** pending operator authorization. The
physical acceptance items remain open in [#1166](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1166).
