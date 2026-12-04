# Causal satellite association V1

## Frozen qualification criteria

The independent regression population uses synthetic, production-neutral measured
polylines with fixed expected labels. These controls are separate from #1435's
nominal replay and its stimuli. The fixture definitions and gates below are frozen
before evaluating the implementation.

| Control | Expected result |
| --- | --- |
| Exact straight, curved and reversed trails | Three eligible single matches, with identical score and motion availability for reversal |
| Crossing and near-parallel competitors spanning the same shutter | Two ambiguous controls, both competing records retained |
| Wrong-time crossing, orthogonal and short meteor near a satellite, and spatial near miss | Zero likely satellite matches; retain the measured candidates and applicable adverse diagnostics |
| Stale or missing snapshot, missing or rejected astrometry, poor clock, clipped or incomplete track | Non-assertive result and the corresponding reason |

Recall is correctly identified single matches divided by eligible positive controls
(3/3 required). The false-match and meteor-misclassification rates are incorrectly
asserted matches divided by eligible negative controls (0/3 and 0/2 required,
respectively; wrong-time coverage is assessed separately). Ambiguous cases require
both alternatives (2/2). Each count is an exact deterministic regression result.
The small, balanced synthetic strata have no population confidence or physical
sensitivity interpretation. They do not qualify a deployed camera or replace #1395.

## Capture and assessment identity

CameraAgent admits association work after committing ordinary causal detector
candidates. The detector uses the current raw exposure and the two preceding
eligible contiguous exposures. Startup, gaps, and insufficient context remain
ordinary detector outcomes. Centered refinement has its own extraction identity.

The batch binds the exact raw capture, artifact, payload and descriptor hashes,
readout, UTC shutter interval, and causal extraction receipt. Each result binds
its candidate, event and reserved observation IDs. The prediction pin binds the
original availability cutoff, snapshot manifest identity, exact product checksum
and propagation model. Each evaluated hypothesis retains its selected record
checksum, epoch ages, track identity, covered interval and uncertainty components.
The measured pin identifies the accepted solution, calibration, covariance
evidence and reported clock. Explicit local replay can supply a newer retained
prediction or measured solution and append a separately identified assessment.
The capture's original result and corrections remain available.

#530 uses the millisecond-rounded command/status capture window for exact
exposure comparison. An orbital prediction whose camera-supplied timing differs
from that window by sub-millisecond ticks returns `ExposureNotCovered`, even
when both prediction bounds fall within the observed window. Association fails
closed and withholds satellite matches until a #530 follow-up aligns it with
`CaptureTimingProvenance`.
[Capture timing contract](capture-orbital-prediction-v1.md)

The shared comparison maps the measured detector polyline to the raw pixel grid
using its validated transform. It projects retained topocentric samples through
the accepted capture-specific astrometry. It compares bidirectional path
distance, unordered endpoint error and relative length. Direction and angular
speed remain unknown for single-exposure evidence. Saturation and modeled
illumination changes are retained separately from numeric geometry. Brightness
and optical visibility remain unqualified.

V1 requires a synchronized clock bound of at most 50 ms for the exact reported
exposure. The compatibility envelope combines detector-cell resolution,
independent fit verification residuals, available pose covariance, the clock
bound applied to projected sample speed, and the estimated numerical sampling
residual. Roll and focal-scale uncertainty grow with distance from the optical
axis. If shared calibration covariance is withheld, the envelope uses the
conditional fit and systematic components. Compatibility version 2 multiplies the
pixel radius by the fractional focal-scale standard error, using the scale of
the covariance estimate. Earlier assessments retain their version and identity.
A withheld frame pose covariance,
including for exposures longer than one second under the current estimator
policy, produces an unqualified astrometry result. The existing SGP4 track
contract retains physical orbit error as
unknown. A calibrated probability, optical detection, and meteor classification
are outside this score's meaning. A compatible alternative requires at most one
envelope of path distance, two envelopes of endpoint error, 25% relative length
error, and an envelope no larger than eight pixels. V1 reports ambiguity when the
two leading compatible tracks differ by at most 125,000 on its millionths scale.
Ranking uses plausibility, score and track checksum. An unidentified result
applies to the retained coverage. Stale elements, including records outside the
accepted epoch window, partial timing coverage, clipping or uncertain
obstruction withhold an assertion. All results preserve
the original transient.

A measured streak shortened by a shadow transition or a brief flare can fail
the geometric limits against an otherwise qualified full-shutter track. With no
plausible alternative, the result is `Unidentified / NoPlausibleTrack` and the
ranked alternative retains the predicted `IlluminationChanges` flag. Withholding
as `Unknown` on an endpoint or length failure solely because of that flag
requires a separate policy decision. `causal-satellite-polyline-v2` retains this
boundary.

## CameraAgent operation and durable history

Set `CameraAgent:TransientDetection:CausalSatelliteAssociationEnabled=true`
with `Mode=Edge`, the [retained capture satellite graph](../runbooks/capture-satellites.md),
and a capture-bound measured astrometry producer with a qualified clock.
The measured producer requires `CaptureStride >= 60` and defaults to 60. At
five-second capture cadence, it attempts a solve once per five minutes at that
default. Association uses only a fit for the same capture. A cadence skip
finishes immediately with missing measured geometry.
The worker uses locally retained input products and never requests orbital
data from a provider. Original work waits at most 15 seconds for those products
and allows two seconds per execution attempt. A temporary exact-snapshot storage
failure can retry within that deadline. An absent or unusable snapshot ends the
wait as `MissingSnapshot`. A pending job resumes after
restart within its original deadline. Pending capacity is 16 captures. A full
queue records a durable drop for the new extraction and leaves its raw/candidate
evidence in the existing journals. Unreadable jobs are durably marked failed so
later captures can proceed. An assessment evaluates at most 48 candidates,
64 tracks, 256 samples per track and 64 measured points per candidate.
`causal-satellite-polyline-v2` retains every compared track as a ranked alternative,
up to 64 per candidate and 3,072 per assessment. The canonical UTF-8 JSON limit
is 2 MiB for the producer, parser, journal and review reads. Historical
`causal-satellite-polyline-v1` records retain their limits of 32 candidates,
32 tracks, four ranked alternatives per candidate and 512 KiB per assessment.

The separate `journal/causal-satellite-v1.db` uses full SQLite synchronization
and the CameraAgent install-contract SQLite baseline.
An original assessment and the queue completion commit together. The assessment
is content-addressed by SHA-256 of canonical UTF-8 JSON. Corrections have
caller-supplied IDs and bind the immutable assessment and exact candidate, with
an optional alternative reference and previously recorded correction. Identical
retries are idempotent. Differing bytes under a correction ID fail closed.
Rolling back to a pre-polyline-v2 build makes newly written polyline-v2
assessments unverifiable (`association-assessment-binding` within the old byte
limit, `association-byte-bound` above it). The assessments remain in the journal
and become readable again after roll-forward. A build with the earlier v2 bounds
can also refuse assessments that exceed its 32-candidate, 32-track or 1 MiB
limits. Raw evidence is preserved.
The service exposes local read, correction and explicit reassessment contracts.
The caller supplies the authenticated operator identity. The
`HVO.SkyMonitor.CameraAgent.CausalSatellite` meter covers queue drops, completion
reasons, disposition, score, processing latency and replay. Journal retries
back off from half a second to four seconds. The
`causal_satellite.journal.degraded` gauge rises to 1 after three consecutive
journal failures and returns to 0 after recovery.
