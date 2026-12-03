# Reproducible VirtualSky orbital cases for #529

The CameraAgent Unit suite captures frozen orbital cases with the real
`VirtualSkyCameraModule` and its ASI676 Bayer sensor model. Each run captures
two history frames followed by the scored five-second exposure. The
640×640 RGGB16 readout, optics, orientation, and observer come from the
retained rig settings. A test clock advances the real capture API through
each shutter interval. A fixed celestial time, an empty in-memory star catalog,
and a uniform background of 7 electrons per second give the causal detector a
controlled background while retaining sensor response and noise. The frozen
settings retain gain 0, base sensor seed 1131, and a magnitude-zero reference of
1,000 electrons per second.

## Frozen cases

| Case | Site and scored exposure start UTC | Retained track inputs | Synthetic light and expected extraction |
| --- | --- | --- | --- |
| ISS | Seattle, `2026-10-20T13:03:42.287674Z` | ISS 25544, `six-facts` | Magnitude −3, peaking at −4 midway. One measured trail. |
| Constellation | Hualapai, `2026-10-20T04:00:10Z` | Starlink 56838 and 65283, `two-starlinks` | Magnitudes −3 to −3.8 and −3.8 to −3 respectively. Two distinct measured trails in the same frame. |
| Inactive | Sydney, `2000-06-28T12:08:31Z` | Vanguard 1 / NORAD 5, Vallado verification case 00005 | Magnitude −3.5, peaking at −4.5 midway. One measured trail. |
| No pass | Same Seattle shutter and rig | Empty sky and sensor primitive lists | Zero injected satellite signal. Zero candidates. |
| Optically invisible | Same Seattle shutter and rig | Same ISS track and light curve | Transmission 0. Zero injected satellite signal and zero candidates, with a drawable prediction. |

Every predicted path is the canonical `track-03.json` for its object. The
suite checks file hashes against the retained fixture manifest and validates
the canonical track documents. The active-group cases use the existing
checksum-pinned named-pass loader, including its snapshot, time model,
projection and readout checks. The approved historical Vanguard case retains
its original verification snapshot, selection policy and 2000 time data. It
uses the ordinary anonymous `transientScenario` sky-track option because the
named loader selects the active CelesTrak dataset. Vanguard's inactive status
comes from the retained NASA contact-loss context. The historical element
record retains unknown source-asserted status. The modern orbital facts
credit US Space Force / Space-Track via CelesTrak.
[Frozen inputs](../../tests/fixtures/orbital-prediction-v1/virtual-camera/fixture-manifest.json) · [Source context](orbital-prediction-v1/virtual-camera.md)

All optical profiles use 0.05° angular width, unit RGB weights and optical
seed 0. Magnitude varies piecewise linearly over the stated knots. ISS and
Vanguard use a symmetric peak at 2.5 seconds into the scored shutter.
Constellation members brighten and fade in opposite directions over five
seconds. The zero-transmission ISS reuses the bright-case prediction and
optics. Both controls produce identical raw bytes and detector receipts,
while only the invisible control has a gold prediction.

## Detector boundary and evidence

The test builds detector sources from the sensor buffers, raw layout, and
observed shutter times. The ordinary `TransientDetectorRuntime` prepares the
linear Bayer cell averages and independently derived rig masks, then
extracts with `EdgeV1` against the causal N−2/N−1 background. Camera frame
scene metadata and simulator configuration stay on the capture side. The
tests verify raw source lineage and check that the detector receipt contains
none of the satellite names or canonical snapshot names, catalog IDs, record
or package identities, or optical and expected-track fields. The name checks
ignore case. After extraction, every candidate matches a different predicted
path within four raw pixels at both endpoints, in either order. Vanguard's
predicted trail spans only 4.66 raw pixels, so a point near the midpoint could
meet the endpoint tolerance. The measured endpoints must also be distinct and
their axis must have an absolute cosine of at least 0.9 with the predicted axis.

Each scenario runs twice with fresh camera instances and independent output
directories below a private test temp directory (mode `0700` on Unix).
`manifest.json` uses schema `virtualsky-orbital-poc-manifest-v1` and records
the raw layout, exposure starts and duration, scored frame number, and a
`files` array with relative `path`, `role`, `byteLength`, and uppercase
SHA-256 `sha256` for each payload.

| File | Contents |
| --- | --- |
| `raw-1.raw` through `raw-3.raw` | Exact little-endian sensor bytes. The manifest layout describes the Bayer mosaic. |
| `raw.png` | Scored raw mosaic display. Grayscale is the stored code minus black level, clamped to 0–255. |
| `predicted.png` | Frozen projected paths drawn in gold on black. |
| `diagnostic.png` | Raw display with gold predictions and magenta measured paths. |
| `detection.json` | Canonical unlabelled extraction receipt. |
| `truth.json` | Test-only object identities, source and status context, pinned track hashes, optical parameters, and expected pixel paths. |

The test reads back every file, recomputes the hashes, decodes each PNG, and
checks the expected prediction and measurement colors. It compares both
runs byte for byte, including the manifest and private truth sidecar. Teardown
deletes the temp tree by default.

## Run the AC #5 checks

```bash
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock \
dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests --configuration Release \
  --filter 'FullyQualifiedName~VirtualSkyCameraModuleTests.OrbitalPoc529' \
  --logger 'console;verbosity=detailed'
```

`OrbitalPoc529_FrozenPassReproducesSensorMeasurementsAndFiles` covers the
three object cases, explicit synthetic light curves, and post-extraction path
matching. `OrbitalPoc529_EmptyAndOpticallyDarkPassesProduceNoCandidate`
exercises both negative controls. Both tests check the detector boundary and
artifact hashes and print each scenario's manifest digest.
`OrbitalPoc529_NamedPassRejectsUnrecognizedCalibrationIdentity` verifies that
an otherwise valid named-pass package is rejected when its calibration identity
matches neither the canonical calibration hash nor the rig optics hash.

To retain the generated images and manifests, set
`HVO_VIRTUALSKY_ORBITAL_POC_EVIDENCE` to a fresh output directory when running
the command above. Each scenario keeps both runs. For example, the ISS outputs
are under `iss/a/evidence` and `iss/b/evidence`, and the controls are under
`controls/no-pass` and `controls/invisible`.

This POC qualifies frozen virtual sensor and detector behavior. On-sky
detectability requires physical observations. Measured orbital association
belongs to #530, and #1395 owns the full five-second arrival-to-publication
qualification on declared hardware and resolution. AC 1 and 2 remain with
their separately assigned #529 slice.
