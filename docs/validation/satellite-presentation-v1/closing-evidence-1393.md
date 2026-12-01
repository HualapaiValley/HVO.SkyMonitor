# Satellite presentation acceptance for #1393

This is the software and virtual-camera closure record for the selected-site pass planner and capture overlays. Slice 1 supplied the pass-list directions and twilight for AC 1. Slice 2 started at `90b8136163a5ea0b80aeb75af94a949cc95dfed1` and closed #1393 when it merged into `development/v1`. Item 15 of #2237 records the subsequent diagnostic, fullscreen and browser-test refinements. [Original issue and discussion](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1393) · [Slice 1][slice1] · [Slice 2][slice2] · [Item 15][item15]

## Requirements and evidence

| AC | Delivered behavior and implementation | Behavioral evidence |
| --- | --- | --- |
| 1. Bounded local pass list | `CameraAgentSatellitePlanner` and `SatellitePassPlanner` use the selected observer and rig, expose maximum elevation, epoch age and population coverage, and retain UTC with the local time and offset. Slice 1 adds start/peak/end azimuth, altitude and geometric twilight to the list before pass selection. | Seattle ISS rises and sets inside the one-hour search. Both HVO Starlinks start at the window boundary. The browser changes the site and timezone while holding UTC fixed. The repeated DST hour is covered by `TimeDisplay_DistinguishesRepeatedLocalHourWithOffsetTimezoneAndUtc`. Slice 1 checks `Search_ShowsAnchorDirectionsAndSolarContextBeforeSelectionAndAfterTimezoneChange` and `RealEngineClippedIssWindowRetainsExactDirectionsAndReusesThemFromCacheAsync`. [#1427][planner] · [#1726][solar] · [#2144][source] · [Slice 1][slice1] |
| 2. Planning arc and exact shutter segment | Pass selection opens a full angular arc tied to the original search. `CaptureSatelliteTracksProcessingStep` pins capture-time inputs. `CenteredViewLayerProducer` checks each contributor's interval before mapping it to the reference. A committed raw manifest identifies the source capture, including standalone captures projected after acquisition. A named VirtualSky exposure uses the two observed shutter ticks. A capture admitted to a centered run also has to match its recorded camera and run. An interval mismatch has no drawable. | `SatellitePresentationRequiresBothExactShutterTicksAndTheCommittedDescriptor` rejects either endpoint one tick out, a rounded descriptor interval when a more precise shutter exists, a planning interval, a foreign descriptor, camera or run and missing/inconsistent scene evidence. `StandaloneCapturePublishesRestartReadableIndependentlyExportedSatelliteProducts` reopens a standalone capture after restart and verifies the transformed endpoints and independent exports. `SatellitePresentationRequiresAnIntactCommittedRawManifestForStandaloneCaptures` checks the missing, committed, quarantined and corrupt raw-manifest cases. `ArchivedReplayPinsOriginalProductsAndIgnoresChangedCurrentSiteAndSources` and `FailedPublicationRestartReusesTheOriginalInputsAndFirstResult` exercise archive and recovery. The browser reopens the exact earlier pending revision after the late segment arrives. [#1649][capture] · [#1963][centered] · [Capture evidence](../capture-satellites-1641.md) |
| 3. Shared orbital and projection contracts | `CameraAgentSatellitePlanner` consumes the Astronomy pass search and arc engines. The capture graph consumes `CaptureOrbitalPredictionRecipe`. Presentation reads the returned time samples, segments and applied registration. | `RealEngineFrozenIssSearchAndArcRetainSourceShapeAndWorkCountsAsync`, `PassSearchAndArcRemainUnprojectedAndArcCountsOnlyItsOneRequestedObject` and the canonical ISS and Starlink products bind the displayed results to the same models and inputs. [#529 implementation][engine] · [#1427][planner] · [Frozen arcs](../satellite-planning-v1/samples) |
| 4. Independent layers and optional labels | Predicted tracks, measured streaks, centroids and available associations retain independent group identities and toggles. `HideObjectLabels` is frozen with the capture. The centered SVG checks optional names against endpoints, captions, sibling labels and frame bounds after registration and resizing. It admits up to 16 names across the preview. | `RetainedSatellitePredictionAndMeasuredTrailHaveIndependentControlsAndFrozenSaveSelection`, `CenteredCurrentSkyGroupsPreSolveMeasuredAssociationsAndExpectedNotDetectedIndependently`, `HiddenObjectLabelsKeepExposureGeometryAndMandatoryCaption`, `CenteredPreviewSuppressesOverlappingAndOffscreenObjectLabelsAcrossExposureLayers` and `CenteredPreviewLimitsOptionalNamesAcrossContributingExposures`. Chromium toggles the prediction and measured centroids in both directions and verifies the original raw checksum. Dedicated small-body and meteor-radiant adapters are owned by [#1396](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1396) and [#1397](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1397). [#1427][planner] · [#2144][source] · [#2150][ux] |
| 5. Status, source, calibration and visibility | Current Sky shows prediction status, population coverage, source retrieval, epoch age, element freshness, configured-rig confidence, input and rig identities, optical calibration version and the contributor's exact UTC interval. Predictions distinguish positive geometric segments, assessed empty, pending, partial and unavailable. Satellite sunlight and physical optical visibility remain Unknown with the v1 orbital model. Measured layers retain their measurement provenance. | `SatellitePresentationUsesTheContributorsShutterAndCalibrationForPartialAndEmptyPredictions`, `SatellitePresentationEnrichesLegacyEvidenceOnceAndPreservesBothArchiveRevisions`, `RetainedUnavailableAndNoResultStatusesDisableGeometryAndExplainCoverage` and `ArcContentRejectsInventedGeometryPhysicalCertaintyAndBrokenContinuity`. The last case rejects a fabricated Sunlit classification. Source credit is US Space Force / Space-Track public GP data via CelesTrak. [#1649][capture] · [#2144][source] · [#2150][ux] |
| 6. Sun, Moon, twilight and observing conditions | Shared ephemerides supply geometric Sun altitude, twilight and topocentric Moon altitude at the pass anchors. The Moon's illuminated fraction is geocentric. Current Sky gives the source capture, exposure time, quality and coverage confidence for its retained image cloud assessment. Absent, malformed or foreign assessments display Unknown. | `Render_SolarContextUsesEachOriginalAnchorAndRetainsPredictionGeometry`, `Render_SyntheticEquatorialAnchorsDistinguishSolarRegimes`, `Render_UnavailableSolarPositionNeverBecomesTwilightOrHidesTheArc` and the four cases of `SatellitePresentationDescribesCloudOnlyForTheDisplayedExposure`. Chromium shows three separate solar and lunar anchor readings per selected pass. [#1726][solar] · [#2150][ux] · [Slice 1][slice1] |
| 7. Horizon, invalidation, bounds and cancellation | A compatible versioned site-horizon profile can qualify the displayed arc. Geometric-horizon planning works with no profile. The planner bounds the requested window, objects, results and retained sessions. Changes to site, rig, time, source or model invalidate the corresponding search or selection. | `RealPlannerBindsCompatibleRetainedSiteHorizonToClearArcs`, `HorizonToggleRepositionsTimeLabelsWithoutObstructedAnchorsClaimingSpace`, `SearchCacheRecomputesOnlyAfterAnInputChangesAsync`, `ObservedDetailInvalidationCannotResurrectTheOriginalSessionAsync` and `CancelledDetailKeepsSessionAndBusyGateUntilWorkExitsAsync`. Chromium changes the Seattle site/timezone and HVO optical calibration, then checks that the old rows and geometry clear. [#1427][planner] · [#2144][source] · [#2150][ux] |
| 8. Deterministic virtual-camera and browser evidence | Frozen ISS and two-Starlink inputs drive the production planner in authenticated Chromium. A VirtualSky capture drives the archived layer controls. | In addition to the browser cases below, `HorizonApertureAndCropClipsRemainDistinctAndIlluminationUnknown`, `BelowHorizonObjectsHavePointWorkAndNoActualImageProjection`, `WindowCanStartOrEndInPassWithoutInventingCrossings` and `StaleSelectionRequiresExplicitDiagnosticOptionAndExpiredElementsAreNotFreshenedByRetrievalAsync` distinguish clipping, below-horizon work, shadow uncertainty, stale elements and empty results. [Named camera example](../orbital-prediction-v1/virtual-camera.md) · [Source and exposure overlays](README.md) |

## Revisions and test sources

| Merged change | Merge commit |
| --- | --- |
| [Shared orbital products (#2139)][engine] | `dbdaaaeb32e3d343ed70d4a26adcb18fc8f7902d` |
| [Pass planner and full arcs (#1427)][planner] | `cdd42f327e72ee4cca0f52ea107201536d2c3267` |
| [Capture-time prediction and replay (#1649)][capture] | `839e75d4c761f8e467bfdb1e22803f8e7b2f8c57` |
| [Solar context (#1726)][solar] | `a53dd64ab234e763f49d7781661e6ae6d7026ba4` |
| [Per-contributor centered publication (#1963)][centered] | `e62a2da7be4ab38ada7f75af7e59aa6c7b21b5ef` |
| [Source status, label options and horizon profile (#2144)][source] | `5955859c17f583d63af94a8e5e7dd7952bd374bb` |
| [Independent planning controls and lunar context (#2150)][ux] | `126e4c3bd9e614c5e318c94f30e95c2527a20228` |
| [Predicted-track layers and evidence (#2259)][slice2] | `935ba8b6d712ff81ff620ed2191958160d6a6d18` |

The capture regressions cover both retained revision formats, shutter verification, layer readiness and cloud provenance. The real producer tests read the published revision back from SQLite to verify its status or rejection reason. The rendering tests exercise the same SVG writer used by Current Sky. [SQLite publication tests](../../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/SqliteCaptureProcessingSchemaTests.SatellitePresentation.cs) · [Producer tests](../../../tests/HVO.SkyMonitor.CameraAgent.Tests/Gallery/CameraAgentCenteredViewTests.SatellitePresentation.cs) · [Current Sky tests](../../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/CurrentSkyPageTests.SatellitePresentation.cs) · [Label layout tests](../../../tests/HVO.SkyMonitor.Processing.Tests/OrbitalTrackPresentationTests.cs) · [Browser acceptance](../../../tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/CameraAgentBrowserAcceptanceTests.SatellitePresentation.cs)

## Reproduce the browser evidence

Use the repository's .NET 10.0.402 SDK and the Chromium build required by its Playwright package. From the repository root run the following on Linux. These cases inherit the acceptance assembly's browser class category `Manual` and run by explicit filter. Each passing case attaches its PNGs to its TRX. A Chromium installation is required for all three results to be Passed.

```bash
export MSBUILDDISABLENODEREUSE=1 TMPDIR=/tmp/s1393
mkdir -p "$TMPDIR" && chmod 0700 "$TMPDIR"
flock --close /tmp/hvo-heavy-gate.lock dotnet test tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests \
  -c Release --filter 'FullyQualifiedName~SatellitePresentation' \
  --results-directory "$TMPDIR/browser" --logger 'trx;LogFileName=browser.trx'
```

`SatellitePresentationFrozenPassesAsync` uses the real search and projection with frozen site, clock, GP records, Earth orientation and leap seconds. Seattle starts at 12:55 UTC on 2026-10-20 with snapshot `six-facts`. HVO starts at 03:55 UTC with `two-starlinks`. The canonical products have 663, 664 and 624 samples for 25544, 56838 and 65283 respectively. Each click checks the three anchor facts, turns time labels off, turns the path off independently, and restores the identical path coordinates. The cases then reproject at the same UTC after a site/timezone or rig change, check the Seattle hour starting at 13:15 UTC for a complete zero-pass result at a 0° threshold, advance to October 23 with the same elements, and finally remove the snapshot. [Planning inputs](../../../tests/fixtures/orbital-prediction-v1/virtual-camera) · [Canonical planning output](../satellite-planning-v1/samples)

`SatellitePresentationTogglesOnlyTheSelectedArchivedVirtualExposureAsync` acquires five VirtualSky exposures of a fixed star field. Capture #105 has a real Mono16 raster and image-derived centroids. The fixture publishes one controlled line with the committed shutter interval so the test can control when that evidence arrives. Chromium opens the exact revisions before and after publication and checks the original 38,400 raw bytes against SHA-256 `2B36C8DE5DFA6333DE46E0725A149684DEBF5F41395887F95A1621F78BAAD3C6` before and after toggling. Acquisition IDs and operational shutter times are assigned per run. The named ISS and Starlink camera examples retain their separate physical inputs, synthetic photometry, measured outputs and five-second exposures. [Camera and detector fixture](../orbital-prediction-v1/virtual-camera.md) · [Reproduction commands](../../../tools/HVO.SkyMonitor.VirtualSkyPoc/SATELLITE-POC.md#retained-exposure-presentation-example-1393)

The two capture screenshots include a modified HYG 4.4 subset by David Nash (Astronexus), additional synthetic registration stars, simulated camera rendering and the fixture overlay. These derivatives are licensed under CC BY-SA 4.0. [Fixture attribution](../../../tests/fixtures/catalog/SOURCE-v44.md) · [License](https://creativecommons.org/licenses/by-sa/4.0/)

Both offline examples were regenerated at 640 × 640 from the pinned five-second tracks. The input PNG, base/disabled/predicted RGB, source, payload, layer and manifest identities and every track record matched the retained validation files. The source envelope, payload, manifest, SVG and prediction PNG matched byte-for-byte for each example. Disabling the layer reproduced the decoded base pixels in both cases. [ISS validation](iss/validation.json) · [Paired Starlink validation](starlinks/validation.json)

## Retained screenshots

| View | PNG | SHA-256 |
| --- | --- | --- |
| Seattle ISS full-pass planning, NORAD 25544 | [742 × 1408, 188,563 bytes](browser/planning-25544.png) | `D537A5E88238D61F8ACA38E41F39B720925C9C36AC5AF80107B4C138786C0867` |
| HVO Starlink full-pass planning, NORAD 56838 | [742 × 1387, 193,165 bytes](browser/planning-56838.png) | `912A3266AEB78AA2BB90B6A8D62ACDAAD7949DF3B5212BD4D40028199EE7FED0` |
| HVO Starlink full-pass planning, NORAD 65283 | [742 × 1387, 194,333 bytes](browser/planning-65283.png) | `319F81A731EFE54A7E9AF9CBFF2D3565550834882C0C042992463C2E1DD67BC2` |
| Archived VirtualSky capture #105, prediction only | [752 × 565, 48,586 bytes](browser/capture-segment.png) | `D9EEAB585C2E417A9C021AC133F1C8F817708BDE9E81249547A652E636204C11` |
| Same archived capture and revision, measured centroids only | [752 × 565, 59,143 bytes](browser/capture-measurements.png) | `BF4A650EA4610EB8BCD0CBA33C1EE241571BA0079EAD21ED987F91DDDB69054E` |

Four of the five PNGs matched byte-for-byte across two successful Chromium runs. The NORAD 56838 image differed in 40 of 1,029,154 decoded pixels. Both runs passed its 663-point path and solar/lunar anchor checks.

## Focused verification

The initial Slice 2 candidate at `282f1ff35cc798c484420ea3a00cb43689b9143a` produced these results.

| Gate | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| CameraAgent Unit, capture binding, Current Sky, planner and pass arcs | 161 | 0 | 0 |
| Processing Unit, capture products and label layout | 81 | 0 | 0 |
| Astronomy Unit, search, projection, arc contracts and bounded work | 54 | 0 | 0 |
| Authenticated Chromium acceptance cases | 3 | 0 | 0 |
| Standalone capture restart, segment projection and independent exports | 1 | 0 | 0 |
| Connection-pool cleanup contracts across 14 assemblies | 56 | 0 | 0 |

All 356 results had a distinct TRX test ID and a matching definition. The Unit selectors used an invalid Docker endpoint. Release and Debug builds used SDK 10.0.402 and produced zero warnings and errors.

The merged Slice 2 head at `f9c45a1aeea5c0608de0e270b630ae0e74093c68` added real-producer coverage for exact UTC shutter evidence, a one-tick shutter difference and a non-UTC status. Its Seattle browser case retries the assertion for the refreshed UTC timezone and timestamp. That head passed all three Chromium cases and ten consecutive Seattle repeats. [Slice 2 correction](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1393#issuecomment-7297896486) · [Merged PR][slice2]

Item 15 exercises distinct producer reasons and Current Sky messages for a missing committed raw manifest, a mismatched raw descriptor, a foreign camera or run, an unreadable named shutter, a non-UTC interval and a genuine shutter mismatch. The producer also verifies idempotent replay of an archived rejection. The HVO browser case now waits for its refreshed planner and checks the local offset, timezone and UTC timestamp. The archived capture case opens the fullscreen disclosure and checks the interval, colors and placement below its control. [Item 15][item15]

Three deliberate mutations each failed the expected test. Routing the prediction checkbox to the measured group failed the live DOM binding assertion. Comparing only the millisecond of shutter close admitted an interval one tick too long. Preferring the rounded raw descriptor over a recorded VirtualSky shutter also failed. The original code passed all three checks after restoration.

## Centered SVG rendering cost

The comparison used the renderer at `90b8136163a5ea0b80aeb75af94a949cc95dfed1` and the Slice 2 renderer with identical Release dependencies on Linux x64 and .NET SDK 10.0.402. Each render supplied the same 640 × 640 payload five times to `GroupedSvgPresentationRenderer.Render` with five independently keyed `predicted-satellites` layers at Z orders 400–404. The ISS payload contains ten segments, two endpoint markers and a caption. The Starlink payload contains twenty segments, four endpoint markers, a caption and two optional object names. Repeating a payload exercises coincident registered labels. [ISS payload](iss/layer-payload.json) · [Starlink payload](starlinks/layer-payload.json)

Run each arm in its own process with `DOTNET_TieredCompilation=0`, four warmup renders and 25 timed renders. The order was base, candidate, candidate, base. Means include both batches. P95 is the larger batch P95. Allocation is per render on the calling thread. RSS is the mean process working set after each batch.

| Five contributors | Mean ms | P95 ms | CPU ms/render | KiB allocated/render | End RSS MiB | SVG bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| ISS, base | 7.03 | 9.00 | 7.07 | 1,594.6 | 73.99 | 222,055 |
| ISS, candidate | 6.89 | 8.10 | 6.93 | 1,594.8 | 74.08 | 222,055 |
| Starlinks, base | 19.15 | 20.42 | 19.24 | 4,273.8 | 75.39 | 605,320 |
| Starlinks, candidate | 11.28 | 13.46 | 11.62 | 2,277.8 | 77.77 | 306,568 |

The caption-only example used the fast path. Suppressing repeated Starlink names reduced SVG size by 298,752 bytes and increased throughput from 52.2 to 88.6 renders per second in this workload. The timed renderer worked in memory with a concurrency of one. The capture publisher reads the committed raw manifest once by capture ID per satellite source lookup before mapping its evidence to contributors. Live queue depth and camera cadence belong to the separate capture qualification.

## Validation boundary

Each software gate targets `development/v1`. The browser covers geometric projection, independent UI choices and raw identity. Measured physical visibility, hardware cadence and site-specific optical qualification require their own observations. The measured association product is owned by #530, and live cadence qualification by #1395. [Roadmap](../../roadmap.md) · [Cadence qualification](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1395)

[planner]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1427
[solar]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1726
[source]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2144
[ux]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2150
[capture]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1649
[centered]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1963
[engine]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2139
[slice1]: https://github.com/HualapaiValley/HVO.SkyMonitor/commit/b64ef2d0bdc89165bae1fd5e981fc42cb096a427
[slice2]: https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2259
[item15]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2237#issuecomment-7299430691
