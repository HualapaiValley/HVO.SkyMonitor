# Versioned scene overlay style

Open **Named graphs → Edit → Scene overlay** (the existing
`/operations/pipeline/graphs/new?section=scene-overlay#scene-overlay` deep link).
Select the `SceneStylePresentationLayerV1` node and its `ProjectedScene` input.
The installer defaults include this node. When adding it to a graph, connect
its outputs to the manifest and materializer and set `useSceneStyle: true`
on both consumers.

Choose marker, label, cardinal and image-circle RGB colours, independent label
and cardinal packaged faces, and Circle or Crosshair point markers. The pinned
faces are DejaVu Sans Mono regular/bold and IBM Plex Sans regular. Face and
weight are a closed choice; Plex bold, downloaded fonts, arbitrary Unicode
markers and unrecognized values fail validation. Font assets and checksums are
unchanged. Existing scales, label budgets, magnitude selection, layer visibility
and decluttering still apply. Larger glyph bounds may admit fewer labels.

**Preview plan**, then **Save immutable draft**. Validate the saved revision
and activate it from Named graphs. Validation is required before activation;
stale registry versions and denied edits cannot activate a graph. Rollback
selects the actual previous revision. Previewing and saving leave the active graph unchanged.

Point glyphs retain their existing projected coordinates and cannot turn
expected positions into measurements. Catalog/expected scientific captions,
dashed predicted geometry, missing facts and source pixels retain their
existing rules. Deep-sky qualification captions keep their fixed palette and
fonts even when object label colours/fonts are edited. Satellites, Frame Facts,
time-lapses and catalog query selection do not adopt these settings.

The producer is `projected-scene-presentation-v15-explicit-style`; its exact
shared descriptor is `scene-style-presentation-options-v1`. New layers use
`presentation-layer-payload-v5-scene-style` and
`typed-presentation-compositor-v8-scene-style`, retaining the style identity,
pinned font-set identity through that hash, scene identity and actual source
lineage. Readers that do not support the new payload reject it. CameraAgent uses shared payload readers, raster materialization and grouped
SVG glyph paths; retained layers do not consult the currently active style.
Retained payloads keep their recorded identities and rendering.

Packed Mono8 composition uses the red channel, matching the existing colour
contract. Display composition promotes a monochrome base to RGB so chosen
colours survive. RGB input remains RGB. Layer selection and opacity continue
through the existing manifest/materializer controls.

## Scene depth and constellation selection

Use **Pipeline → Scene settings** at `/operations/pipeline/scene-settings` for
the Scene layer stellar magnitude cutoff and constellation selection. The
presentation subset filters the active constellation set used by the pipeline
and VirtualSky. Leaving the subset unset allows all active figures. Selecting
a subset with no overlap produces zero figure lines. Scene layer styling and
the layer visibility control remain part of the graph. Observatory shows the
running active set and links to the settings editor.
