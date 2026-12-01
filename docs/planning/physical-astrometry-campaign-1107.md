# Physical astrometry qualification campaign for #1107

**Status — #1107 remains open and unclaimed for physical execution. Starting the
CameraAgent campaign requires operator authorization and two software prerequisites
under #1107 / #1166. The shipped build still needs supported non-opaque physical
readout and a registered physical optical-alignment qualification authority.**

The operator must select the actual equipment, confirm stable capture conditions,
approve the independent reference method, and authorize access and scheduling
before capture or rig operations. Until then, work is limited to software
planning and offline validation. The live issue, including its 2026-10-06
ownership clarification, places physical acceptance under #1166. The campaign
builds on #523, which consumes #526. The delivered #1104–#1106 virtual
evidence provides the method and handoff. Physical qualification is downstream
of virtual closure. [#1107](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1107)
· [Virtual qualification plan](virtual-astrometry-qualification.md)
· [#1106 physical handoff](../astronomy/virtual-astrometry-qualification-v1.md#physical-hardware-handoff-1107)

This campaign covers the selected camera, lens, readout, site and operating
envelope. FITS/WCS encoding (#141), orbital reconstruction, unrelated deployment,
camera/USB soak (#288), environmental hardware work and unfinished software
acceptance retain their existing ownership.

## Freeze the declaration before acquisition

Use one manifest per profile and run. The synthetic example provides illustrative
numbers. The operator chooses the actual limits from the intended use, reference
precision, environmental envelope and sampling power. Before collecting any
qualification inputs, retain an immutable declaration with the profile and
planned controls, approved UTC window, named session and sky-time blocks, raw
selection and exclusion rules, reference procedure, tolerances, repeat counts,
coverage method and resource budgets. Record the declaration's hash and seal
time. Keep an append-only outcome index, including missed slots, rejected
frames, canceled runs and failed checks. These are the same evidence-freezing
principles used in the virtual manifests.
[Schema](../validation/issue-1107-physical-evidence-manifest.schema.json)
· [Synthetic example](../validation/issue-1107-physical-evidence-manifest.example.json)
· [#1106 manifest](../validation/issue-1106-qualification-manifest.json)
· [#1126 manifest](../validation/issue-1126-qualification-manifest.json)
· [#1167 manifest](../validation/issue-1167-qualification-manifest.json)
· [#1168 manifest](../validation/issue-1168-qualification-manifest.json)

- Assign whole sessions to tuning or held-out before capture. Spread each
  partition across several distinct sky times and changes in stellar field or
  rotation. Distribute sessions across the declared time and temperature range.
  Freeze the radius/azimuth sector boundaries, edge rules and minimum independent
  reference matches per usable sector in each partition. Normalize radius in
  native sensor coordinates against the declared usable aperture. For a
  rectangular aperture, specify the normalization along each ray to the usable
  edge. Declare any horizon, obstruction, vignetting and dead-pixel masks
  before inspection. Retain sector counts including empty expected cells.
- Tune the fit, sensor thresholds and floor using tuning captures alone.
  Assign the physical validation captures and reference material to an evidence
  custodian or withhold access until the tuned model, settings, selected
  candidate and scorer are sealed. Keep near-duplicates, bursts, common
  calibration sessions and any derived frames together. Within a frame retain
  solver fitting and verification membership separately from the campaign's
  held-out captures and independent scoring stars. If support or outcomes fail,
  retain the run. A changed method, envelope or tolerance needs a new sealed
  declaration and fresh held-out data.
- Predeclare tests for native principal point, relative focal scale, `k1`
  where independently identifiable, residuals and aperture probes, sensor
  linearity, saturation, recall and false associations, session drift, clock
  and reference quality, and uncertainty coverage. Specify the units and
  statistic for each limit (native px, readout px, arcsec, ratio or seconds).
  Score valid and adverse cases according to those limits and retain
  underconstrained, ambiguous and withheld outcomes in the denominator relevant
  to each declared test. Round trips are consistency checks. Absolute accuracy
  comes from the external reference.

Offline preparation can validate the manifest and exercise the scoring plan on
synthetic or explicitly supplied archive copies. Use a read-only source pack
and save derivatives in a separate analysis directory. Synthetic trials carry
the `unactivated_template` disposition and never supply a physical gate
result.

## Acquire and pin immutable evidence

1. Bind camera and lens models and unit IDs, sensor and driver/firmware,
   focus/aperture, mount/orientation, named rig/camera/optics/mount revisions,
   schedule/graph, masks and optical and sensor calibration state. Inventory
   pixel format, endianness, packing, stored versus sample depth and code
   mapping, black/white levels and their code space, native size, ROI, binning
   operation, CFA origin and flip. Verify the actual emitted layout before
   treating a nominal profile as compatible. Record requested and applied
   exposure, gain, offset and temperatures. Keep unit or site details in the
   authorized evidence pack using opaque IDs in the manifest.
2. Preserve the untouched raw payload and matching v2 sidecar per capture.
   Hash their exact bytes separately with SHA-256, also retaining the canonical
   source descriptor identity, raw artifact ID, capture ID/sequence, byte
   length and bound graph revision when supplied. Recheck before offline
   reduction and before custody transfer. Derived calibration, demosaicing and
   display are separately identified and keep raw parentage. Use linear
   measurements on the declared compatible basis. Preserve raw even when the
   optional analysis skips or fails. [Capture manifest v2](../contracts/capture-manifest-v2.md)
   · [CaptureTimingDescriptor, CaptureControlDescriptor and FrameLayoutDescriptor](../../src/HVO.SkyMonitor.AgentCore/ReconstructionDescriptors.cs)
3. Record the surveyed observer identity, latitude/longitude/elevation and
   datum in the pack. Pin UTC exposure start/end/midpoint and raw acquisition
   timing, wall-clock discipline and actual sensor timing bounds, especially
   for a rolling shutter. The sidecar records module observation boundaries.
   Verify their relationship to the physical integration using the approved
   reference timing method. At every session keep ambient and optical/sensor
   temperature, pressure, humidity, cloud/transparency, wind, dew and relevant
   lighting or mount changes. Use contemporaneous #1095 clock snapshots.
   `AstrometricClockFactsMapper.FromSnapshot` makes an absent snapshot
   `NotSupplied` and a stale or future sample `Unknown`. Use the synchronized
   host's reported maximum error where available. An SNTP offset sample is a
   diagnostic. Clock rotation is a separate horizontal bound and stays out of
   the covariance total. [AstrometricClockFactsMapper](../../src/HVO.SkyMonitor.CameraAgent.Common/TimeSync/AstrometricClockFactsMapper.cs)
   · [AstrometricFrameContext and conventions](../../src/HVO.SkyMonitor.Astronomy/Astrometry/AstrometryContracts.cs)
4. Keep bias/dark frames, stepped uniform illumination or paired flats and
   unsaturated field exposures across the declared gain, exposure and
   temperature range. Reduce the response from untouched sample codes. Record
   the linear fit and departure near saturation, black/white and clipping
   levels, hot pixels, amp glow, vignetting, spatial PSF, CFA effects and the
   tested SNR cut. Show recall, false association and saturated-star rejection
   against the independent eligible population. Record settings and measure
   the selected detector on physical data, including adverse or low-support
   controls. [StellarSourceMeasurer](../../src/HVO.SkyMonitor.Imaging/StellarSourceMeasurer.cs)

   `ZwoAsiCameraModule.ValidateConfiguredProfile` currently admits only
   `OpaqueContainerV1` for physical RAW16. `TryValidateFrame` rejects that
   layout with `InvalidLayout`. The measured-associations recipe returns that
   failure, and the measured-astrometry recipe reports `astrometry.raw-required`
   for the rejected raw. The UI's `OpticalAlignmentWorkflow` requires verified
   retained associations and readout geometry from the active rig. The opaque
   profile is therefore unsupported for retained measured solutions and UI fits.
   [ZwoAsiCameraModule.ValidateConfiguredProfile](../../src/HVO.SkyMonitor.CameraAgent.Modules.Zwo/ZwoAsiCameraModule.cs#L448-L453)
   · [ProcessingRecipeSupport.TryValidateFrame](../../src/HVO.SkyMonitor.Processing/BuiltInProcessingRecipes.cs#L382-L405)
   · [MeasuredStellarAssociationRecipe](../../src/HVO.SkyMonitor.Processing/MeasuredStellarAssociationRecipe.cs#L57-L63)
   · [MeasuredAstrometryRecipe](../../src/HVO.SkyMonitor.Processing/MeasuredAstrometryRecipe.cs#L111-L115)
   · [OpticalAlignmentWorkflow](../../src/HVO.SkyMonitor.CameraAgent.Common/OpticalCalibration/OpticalAlignmentWorkflow.cs#L77-L85)

   Qualify the selected camera and readout's ADC-to-container mapping with
   controlled RAW8/RAW16 measurements under separately authorized bench
   conditions. Update `ValidateConfiguredProfile` to admit the qualified
   non-opaque readout with its verified code transform, level code space and
   black/white levels. Verify that the emitted layout and untouched raw bytes
   agree with that qualification before the full campaign window.
   [ZWO RAW16 mapping evidence](../runbooks/zwo-asi-sdk.md#configuration)

## Reduce against an independent reference

Pin the external dataset release and source IDs, exact query/selection and
returned bytes, epoch and corrections, reduction software/version/configuration,
time and observer inputs, weights and reported uncertainty. Retain the per-star
and per-frame reference positions and uncertainties, cross-match procedure,
outputs and reproduction instructions. The external reduction needs enough
precision for the declared bounds and a method independent of the candidate fit,
its starting geometry, and its solver/catalog associations. Keep external
scoring inputs out of detection, matching and fitting. Use an independent
native-geometry reduction to compare principal point, focal scale and `k1`
when the same parameterization is identifiable. Score the Euclidean center
offset in native pixels, the largest absolute fractional focal difference
over both axes, and the absolute difference of the dimensionless `k1`.
Document reference uncertainty and correlations from any shared stars,
calibration or time basis.

The delivered solver uses fixed-position J2000 precessed with IAU1976 to mean of
date at exposure midpoint, with geometric horizontal coordinates and no
refraction. The measured recipe requires a predicted, identity-image-transform
scene on the actual raw raster in that convention. Separately compute the
apparent-to-geometric comparison for the external method using measured weather
and its refraction model. Check the angular residuals and model discrepancy by
altitude, including the lowest claimed altitude. Limit the claim to the
predeclared range where uncompensated atmospheric effects fit the error budget.
Withhold any refraction-corrected production claim until a compatible
renderer/solver convention has its own evidence. Any proper-motion or new
epoch/photometric solver claim requires the #521 data contract and its own
qualification even when the independent reference propagates its stars.
[AstrometricConventions](../../src/HVO.SkyMonitor.Astronomy/Astrometry/AstrometryContracts.cs)
· [MeasuredAstrometryRecipe](../../src/HVO.SkyMonitor.Processing/MeasuredAstrometryRecipe.cs)
· [#521](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/521)

Fit one native optical model using `OpticalCalibrationSession.Fit` with
fixed projection family, parity and usable aperture. Derive compatible
readout views through `RigProjectionContextFactory`. Retain fitted values,
limits, standard errors, conditioning, support and rejected alternatives.
Score held-out frames' reference angular errors, readout-pixel residual RMS and
signed bias by radius, azimuth, brightness, altitude, sky time and temperature.
Use `AstrometricMapping` for valid, edge and outside-aperture probes. Verify
forward/inverse agreement and the radial invertibility margin
(`RadialDistortion.MinimumRadialDerivative` is 0.5). Independently repeat
calibration at different times and temperatures with the same locked rig
settings. Bound native-center, relative focal and `k1` drift and check the
unchanged candidate on later held-out sessions. A focus, mount or readout
change needs its own profile or a fresh sealed campaign.
[OpticalCalibrationOptions and result](../../src/HVO.SkyMonitor.Astronomy/Astrometry/OpticalCalibrationContracts.cs)
· [RigProjectionContextFactory](../../src/HVO.SkyMonitor.Astronomy/RigProjectionContextFactory.cs)
· [AstrometricMapping](../../src/HVO.SkyMonitor.Astronomy/Astrometry/AstrometricMapping.cs)
· [RadialDistortion](../../src/HVO.SkyMonitor.Astronomy/RadialDistortion.cs)

### Decide whether one radial term suffices

Predeclare same-family controls with no added distortion and one fitted `k1`,
plus any diagnostic offline higher-term comparisons (`k2`, higher radial,
tangential or decentring). Hold the input frames, reference matches and
exclusions fixed across models. Publish the tuning and held-out vector maps
with occupancy, signed radial/tangential sector means, error bounds and
per-session results. A one-term model is sufficient only when the supported
sectors meet the frozen bias, angular and RMS limits, parameters are
identifiable, and the mapping stays invertible over the declared aperture.

Declare higher terms required only when the one-term model shows coherent
out-of-limit bias across the predeclared number of independent sessions and a
tuning-sealed alternative improves independent held-out RMS by the declared
minimum while removing that pattern within the same limits. Check competing
explanations such as timing, refraction, sampling, saturation, focus drift or
misaligned readout before attributing structure to distortion. Inadequate
support or unresolved causes give an inconclusive determination. The delivered
profile represents `k1` only. A higher-term requirement leaves that profile
unsupported until a representable model and fresh evidence exist.
[OpticalCalibrationSession](../../src/HVO.SkyMonitor.Astronomy/Astrometry/OpticalCalibrationSession.cs)
· [ProjectionContext](../../src/HVO.SkyMonitor.Astronomy/Projection.cs)

For non-equidistant claims, first match the exact family and software boundary
in #1126 and retain its unsupported or limited cells, including stereo
ROI+2×2 ambiguity, orthographic tuning coverage and rectilinear domain limits.
Those lens substitutions are virtual. Collect full independent physical evidence
for the selected lens and readout. For depth beyond the bounded complete
selection, #1167's 5.5 and 6.0 attempts did not qualify. The delivered public
retained path caps the selection at 2,500 rows and 2 MiB of context. A cap miss
or thin field requires its own supported depth/exposure claim. #1168 limits
long-exposure claims to its measured virtual cases and #1179's public estimator
withholds all covariance for exact exposure durations above one second.
Long-exposure mappings, trails and resources have distinct requirements.
Keep these conditional dependencies tied to the selected claim.
[#1126 supported envelope](../astronomy/virtual-astrometry-qualification-v2.md#supported-envelope)
· [#1167 decision](../astronomy/deep-catalog-selection-v1.md#decision)
· [#1168 and #1179](../astronomy/virtual-astrometry-long-exposure-v1.md#1179-disposition)

### Derive and validate a physical uncertainty floor

Never copy the virtual 0.042 px mono unbinned, 0.028 px mono 2×2 or 0.063 px CFA
floors into a physical fit or use them as physical acceptance thresholds.
For each readout/operating envelope, use tuning-only centroid covariance and
independent residuals. Remove bounded, explainable effects through the declared
model or constrain the supported envelope. Estimate independent excess scatter
in each readout axis after accounting for reference and centroid error.
Predeclare the robust fit or quantile, weighting and rounding rule. Retain the
input residuals, variance calculation and uncertainty of the estimate. Bind the
declared `AstrometricUncertaintyOptions.SystematicPixelSigma` and separately
test frame-wide offsets for `CommonModePixelSigma` using independent pointing
reference and repeated samples. An offset absorbed into pose cannot be recovered
from within-frame residuals. Freeze the floor, options identity and tuning
report before opening held-out.

On held-out, compare reference pose and log-focal errors to marginal intervals
and the joint four-parameter ellipsoid at all declared levels. Also test
independent star prediction intervals or normalized residuals, per-sector and
per-session bias, and repeatability. Account for reference covariance in the
comparison and quantify the reference's contribution. Freeze the effective
sample count and a two-sided interval rule with power for each declared profile
and level. Use independent session units or a preregistered clustered analysis
for correlated frames. Require the coverage interval to lie inside the declared
tolerance band and count unexpected withholds separately. Both excess and
insufficient coverage can fail. Propagate the session covariance using
`AstrometricCalibrationCovariance.FromSession` and check the shared
contribution and cross-frame correlation with repeat session chains. The
retained measured recipe can withhold shared and total uncertainty when session
covariance is absent. Keep that outcome and separately retain the physical
offline estimator comparison with its inputs. Fitting RMS and an engineering
quality score cannot substitute for reference coverage or point uncertainty.
[AstrometricUncertaintyOptions and estimator](../../src/HVO.SkyMonitor.Astronomy/Astrometry/AstrometricUncertainty.cs)
· [Virtual uncertainty method and limitations](../astronomy/astrometric-uncertainty-v1.md)
· [Exact exposure release boundary](../validation/issue-1179-qualification.md)

## Use the delivered evidence and application paths

The following operations require both software prerequisites and an
operator-authorized campaign window. The normal retained path is optional and
after durable raw admission. Consult the delivered runbooks for the explicit
v2 graph with `MeasuredAstrometry` and its durable scene and measured-association
dependencies. The independent-prediction variant uses `AstrometryPrediction`.
Keep storage and raw admission independent of
the optional analysis, keep `required: false` and durable-local publication,
and record the exact graph revision. The owner command
`hvo-sky astrometry configure --reference-magnitude MAG` creates, validates
and activates a **processing graph** revision. The magnitude is mandatory for
compatible real camera profiles. The command refuses centered-exposure mode.
Graph configuration does not activate fitted optics. Keep both graph revisions
and restore the prior graph if the temporary analysis setup is removed.
[Retained capture astrometry](../runbooks/retained-astrometry.md)
· [Current Sky measured astrometry](../runbooks/current-sky-measured-astrometry.md)
· [SkyCli.Astrometry](../../src/HVO.SkyMonitor.CameraAgent.Cli/SkyCli.Astrometry.cs)
· [ProcessingGraphOperationsCoordinator](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/ProcessingGraphOperationsCoordinator.cs)

Use the selected archive capture (`/gallery/{captureId}`) and the authenticated
`GET /api/v1/operations/gallery/{captureId}/astrometry` read
(`OperationsReadV1`). Record `CaptureId`, `Availability`, `Reason`, and when
retained `ArtifactId`, `SolutionIdentitySha256`, `Assessment.Status`,
`Assessment.ReasonCode`, residual and uncertainty status and identities.
`CadenceSkipped`, `NotRetained`, `Unavailable` and retained non-accepted
assessments are distinct outcomes. Current Sky can show an older latest-fit
summary with its own exposure timestamp. Verify that measured residual layers
and calculators use the selected compatible capture, its source pixels and its
exact mapping. Retain sampled-out, invalid-source and incompatibility evidence.
[CameraAgentGalleryEndpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentGalleryEndpoints.cs)
· [CameraAgentRetainedAstrometryService](../../src/HVO.SkyMonitor.CameraAgent.Common/Gallery/CameraAgentRetainedAstrometry.cs)

Retain `measured-astrometry-solution-v1` and `measured-astrometry-context-v1`
with their bytes and identities. The solution's ordered parents in the durable
path are raw, measured associations, predicted scene, and context. Pin exact
source descriptor/payload, observer, clock, scene, package manifest/database,
complete selection and requested magnitude; also retain nominal and candidate
calibration/optics, readout, recipe, measurer/detector, solver, fitter and
estimator identities and normalized settings. Record the source Git commit,
release/build bytes, configuration, SDK/runtime and independent reference
reduction. `MeasuredAstrometryJson.ComputeReadoutIdentity` hashes full raw
layout including stored-code and readout declarations. The native readout
identity hashes the readout declaration separately. The canonical context and
solution identities are distinct from artifact IDs and payload/sidecar hashes.
Retain originals and the exact prior source if used. Verify read/restart/replay
lineage and checksums without fitting again. A changed or missing parent fails
closed. [Measured recipe](../runbooks/measured-astrometry.md)
· [MeasuredAstrometryContextV1 and MeasuredAstrometrySolutionV1](../../src/HVO.SkyMonitor.Processing/MeasuredAstrometryContracts.cs)
· [RetainedAstrometryProducts](../../src/HVO.SkyMonitor.Processing/RetainedAstrometryProducts.cs)

### Operator review, activation, rejection and rollback

1. Record the baseline active and pending rig, optics and schedule revisions,
   selection version, graph, horizon compatibility and known-good raw/retained
   captures. Go to **Camera & rig → Optical alignment**
   (`/operations/camera#rig-optical-alignment`). Select three to eight
   distinct training capture IDs and one to four other held-out IDs from the
   agreed partitions for the bounded UI fit. The larger campaign remains in
   the offline evidence pack. Each UI input needs verified associations and
   readout geometry from the active rig, with the same observer, catalog
   selection and solver settings. The **Fit radial distortion** checkbox
   enables the `k1` fit. Review **Fit selected captures** results, coverage,
   before/proposed parameters, residuals, uncertainty evidence and fit
   identity. Capture readback before fit and after review to verify active and
   pending selections and immutable capture-time calibration are unchanged.
   The UI fit keeps the fitter's default 120 s cooperative budget and 15°
   minimum sky rotation. The campaign's independently frozen limits still
   apply.
2. Exercise **Reject proposal** on a separate declared rejection case. Save
   the operator's rejection decision and prior revision/hash readback, verify
   no candidate draft or pending selection was created, and retrieve the prior
   optics and archived fit after rejection. A canceled fit or a stale review
   must also preserve the prior. Recheck after refresh or restart when
   authorized. Record failures or state conflicts before any retry.
3. **Accept as rig draft** is available for a physical fit only when
   `IOpticalAlignmentQualification.IsQualifiedAsync` authorizes the exact
   active rig revision and exact fit identity. The interface has no
   implementation in `src/`, and the shipped host registers
   `VirtualOpticalCalibrationReviewService` without one. For an otherwise
   reviewable physical rig, the service reports `physical-rig` and disables
   acceptance. Retain the blocked outcome if observed. AC4 and the `accepted`
   disposition require a physical implementation, its CameraAgent registration
   and an authority model that binds qualification to the exact rig revision
   and fit identity. Treat the completed manifest as evidence. Keep activation
   and rollback receipts pending until the application authority qualifies the fit.
   [Review authority](../../src/HVO.SkyMonitor.CameraAgent.Common/OpticalCalibration/VirtualOpticalCalibrationReviewService.cs#L36-L74)
   · [Host registration](../../src/HVO.SkyMonitor.CameraAgent/Program.cs#L395-L397)
4. With that authority and window, save an eligible proposal as an immutable
   named-rig draft. Retain the review/decision, exact input and fit identities,
   candidate rig and optics IDs and available source evidence. Re-read the
   selection and verify that only draft retention occurred. Changed selection,
   changed nominal geometry, pending changes or unavailable source evidence
   prevent acceptance. Verify earlier optics, raw descriptors and historical
   mappings remain intact after publication, review and draft retention.
5. In **Compare & stage**, choose the candidate, use **Preview against active
   schedule**, acknowledge the runtime-unvalidated status and select
   **Confirm restart-only stage**. Save the preview, schedule revision/hash,
   stage receipt, and active/pending readback. Before restart the old rig
   remains active. Use the separate supervised **Restart now** control, or the
   documented `hvo-sky rig apply` after staging. Record the new process and
   confirm that camera startup succeeded, the candidate became active and
   pending cleared. Verify fresh captures pin the candidate's rig, optics,
   readout and calibration and that old captures still reconstruct against
   their own evidence. Check horizon compatibility and timing, raw admission
   and worker health. If initialization fails, retain the failure and prior
   state. Reconcile the selection and use **Cancel pending restart** for a
   failed pending selection under the approved recovery procedure.
6. Prove rollback by selecting the original immutable rig revision, previewing
   against the then-active schedule, staging and restarting again. Verify
   selection, camera initialization, a fresh compatible raw and retained
   result on the restored revision, and historical candidate and prior
   evidence. Record the two transitions independently. An HTTP acceptance
   response, stage receipt or process restart alone cannot prove activation or
   rollback.

The named-rig selection and preview routes are
`GET /api/v1/operations/rig-profiles/` and
`GET /api/v1/operations/rig-profiles/preview/{revisionId}`. Revision history
is `GET /api/v1/operations/rig-profiles/profiles/{profileId}/revisions`.
Stage and cancel
are distinct owner mutations at `POST /api/v1/operations/rig-profiles/stage`
and `POST /api/v1/operations/rig-profiles/cancel`. Retain the version from
the selection readback and the schedule revision/hash from the preview with
the acknowledgement and stage receipt. Retry an uncertain mutation only with
its original request and `Idempotency-Key` after checking the selection.
Use the supervised
`POST /api/v1/operations/restart` restart receipt and subsequent readback.
Proposal fitting and decisions run through the UI service. The named-rig
store commits the initialized revision through `CommitInitializedAsync`.
[CameraRigPage](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/CameraRigPage.razor)
· [OpticalAlignmentPanel](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/OpticalAlignmentPanel.razor)
· [Named-rig endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentNamedRigEndpoints.cs)
· [SqliteNamedRigProfileStore](../../src/HVO.SkyMonitor.CameraAgent.Common/Scheduling/SqliteNamedRigProfileStore.cs)
· [System operations endpoints](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentSystemOperationsEndpoints.cs)
· [CLI rig and restart](../runbooks/hvo-sky.md#rig-and-schedule)

## Measure capacity and publish a profile disposition

Freeze the representative host, release, resolution, catalog depth, schedule,
strides and cold/warm mixes, serialization, repetitions, baseline window and
limits. Measure equivalent baseline and analysis workloads at full resolution,
separately timing cold and compatible warm solve, session fit, and end-to-end
worker latency p95. Record CPU, allocations, peak working set, storage reads
and writes, sustainable captures per minute, backlog peak and drain time.
Verify raw continuity, bounded failure/cancellation and restart/rejection
behavior using logs, metrics and verified artifacts. Retain inputs, environment,
commands, sample counts and raw per-trial timings. Require every maximum and
minimum against its preregistered limit. A budget-exceeded result remains a
reported outcome.

The delivered host serializes numerical work. For the ordinary retained graph,
`captureStride` is 60 by default and ranges from 60 to 1,000,000. A live
sequence is selected by `(captureSequence - 1) % captureStride == 0`.
The measured recipe's cooperative budget defaults to 20 s and is capped at
60 s. Its raw layout cap is 16,777,216 samples. The preset requires compatible
linear `Mono16` or `BayerRggb16`, at least 16 pixels per axis, with a stellar
measurement ceiling of 16,000,000 pixels. Reads cap raw at 32 MiB, up to five
artifacts at 44 MiB combined, and the compact solution at 128 KiB.
Keep campaign budgets and observed results separate from those contract limits.
[MeasuredAstrometryCaptureOptions and cadence](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/MeasuredAstrometryCaptureProcessingStep.cs)
· [Measured recipe bounds](../runbooks/measured-astrometry.md#exact-measurement-conversion-and-bounds)
· [Retained read limits](../runbooks/retained-astrometry.md#viewer-handoff-to-1644)

| Disposition | Evidence required for the exact profile |
| --- | --- |
| `unactivated_template` | Synthetic planning inputs alone. Authorization, declaration, actual provenance and execution evidence are empty. |
| `accepted` | All declared gates pass against physical data and independent reference, including the sealed floor and one-term decision, session stability, complete compatible provenance, measured capacity and verified real-rig rejection, activation and rollback. Support covers the pinned envelope only. |
| `provisional` | At least one gate is blocked by missing or inconclusive evidence, with no established failure of a declared gate. Name each unresolved check and the exact work needed. This disposition confers no authority to accept or activate installed optics. |
| `unsupported` | A documented compatibility boundary or measured failure defeats a declared gate. Include the failed gate, reason and report. Examples include a higher-term requirement, unsupported readout/depth/exposure, unacceptable reference/coverage/stability, an exceeded resource limit, or an established AC4 failure such as automatic write-back, loss of prior optics after rejection, or failed activation or rollback. |

The issue's acceptance criteria are indexed in the manifest as follows.

| #1107 criterion | Evidence index entries |
| --- | --- |
| 1. Acquisition and provenance | `profile`, `authorization`, `evidence.captures`, acquisition gate and pack index |
| 2. Predeclared tuning, held-out tolerances and independent validation | `declaration`, `partitions`, `tolerances`, `provenance.externalReference`, optics/sensor/stability/coverage gates |
| 3. Physical floors and distortion sufficiency | `evidence.floor`, `evidence.distortion` and uncertainty coverage gate |
| 4. Real-rig review, rejection, activation and rollback | `evidence.operator`, application gate and original receipts/readbacks |
| 5. Exact provenance, reproduction, limits and disposition | `provenance`, `resourceLimits`, `evidence.resources`, provenance/resource gates and `evidence.decisionReport` |

Validate with a Draft 2020-12 validator with date-time and UUID format checking
enabled. Use the registered physical module identifier `ZwoAsi` for non-template
manifests. An `accepted` readout needs an explicit level code space, with
`StoredContainer` for left-shifted and full-range-scaled values. Artifact
references use pack IDs, SHA-256 and byte lengths. Verify the
actual bytes, identity joins, authorization and seal ordering, capture ID and
partition disjointness, sector support, ordered bounds, measured values against
floors and limits, and transition readbacks independently of schema validity.
Retain the authorization and attributable receipts in the authorized evidence
store. Keep sensitive site and device details out of committed documents.
Descriptive gate reports, including failure and recovery evidence, are pinned
by hash. A valid template or structurally valid outcome cannot establish that
the referenced physical evidence exists.

## Activate the physical campaign

The full CameraAgent campaign window requires operator authorization and
delivery of both software prerequisites under #1107 / #1166.

1. Run the offline/reference campaign with available authorized physical
   evidence. Record `provisional` while the application gate is blocked by
   missing or inconclusive evidence and no declared gate has failed.
2. Deliver the supported non-opaque physical readout and register the physical
   `IOpticalAlignmentQualification` implementation in CameraAgent before
   reserving the campaign window. The authority must qualify the exact active
   rig revision and fit identity before the operator can accept the fit as a draft.
3. In the authorized window, collect the required measured captures, complete the
   independent scoring and exercise CameraAgent's review, rejection, activation
   and rollback path for AC4. Retain the receipts and selection readbacks.
4. Publish `accepted` for the pinned profile after all declared gates pass,
   including AC4, and the issue's Deep/Tier M local, review and
   `development/v1` integration gates are satisfied.
