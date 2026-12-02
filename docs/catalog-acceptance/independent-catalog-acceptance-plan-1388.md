# Independent catalog live-canary acceptance for #1388

Run this protocol on a fresh, installer-managed Silo CameraAgent using an authorized physical camera and
native Linux target hardware. Record evidence for the exact release commit, CameraAgent image digest,
architecture, camera, and active graph revisions. This protocol and its example are preparation for a
live run. [Fresh Silo installation](../runbooks/cameraagent-silo-runtime.md#install)

## Scope and source baseline

The Nov 27, 2026 release decision in #1964 and #2181 dropped HYG 4.2. HYG 4.4 is the sole star catalog
shipped for this release. OpenNGC ships as the separate deep-sky catalog for NGC, Messier (M), and IC.
Qualify the two standalone bundles on the fresh release baseline. The registry also recognizes the
separately documented composed lineage, which is outside this two-slot canary. Catalog revision rollback
here is an operation within that baseline.
[#1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) ·
[#2181](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2181) ·
[Composed catalog](../catalog/hyg-v44-openngc.md)

| Owner | Acceptance boundary |
| --- | --- |
| [#1388](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1388) | Independently ship, install, select, roll back, and collect the star and OpenNGC catalogs. Query NGC, M, and IC and publish a configurable expected-position layer in Current Sky. |
| [#1386](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1386) | Typed option descriptors, saved immutable graph revisions, and their producer-version bindings. Exercise those controls through the #1388 consumer. |
| [#526](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/526) | Associations derived from measured image sources. Current Sky can show the disabled **Deep-sky associations** entry when the registered-stack product is absent, or **Measured deep-sky associations** when it is retained. **Expected, not detected** is a separate diagnostic. |
| [#1192](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1192) | Expanded presentation and sourced irregular contours. The #1386 editor exposes contour controls. Set their selection cap to zero for this canary and assess catalog ellipses and honest class symbols. |

The commands, controls, and evidence fields below were checked on `development/v1` at
`550c8e59e2c6478b87f9c699f51e0a704f06cbe3`. Use the commit of the **tested release** for `sourceCommit`
in the [evidence manifest](independent-catalog-acceptance-evidence.schema.json). Check command help and
component versions on that release before changing state.
[Installer command definitions](../../src/HVO.SkyMonitor.Deployment.Cli/CommandLine.cs) ·
[Approved snapshot registry](../../src/HVO.SkyMonitor.Catalog.Sqlite/ApprovedCatalogSpecifications.json)

## Prepare the canary

1. Use a dedicated canary instance and product root with no shared catalog roots, active deployments, or
   captures that can be lost. Record the original active graph, the star-only graph to restore, and the
   initial status, catalog version pair, and processing backlog. Use the installer as the deployment
   runtime user. A container on a native host is compatible with `virtualization: none`. Record the
   physical module and camera, host CPU and memory, native architecture, storage, image, capture layout,
   cadence, and workload. Keep site identity, endpoints, paths, and credentials in the operator's
   private records. Use a redacted target ID in the manifest.
   [Fresh Silo installation](../runbooks/cameraagent-silo-runtime.md#install)
2. Obtain the approved release assets and their provenance before extraction. Provision a second
   approved same-lineage HYG revision for a real star rollback and a never-selected collectible revision
   for each family. Use authentic verified bundles accepted by the running image. The current HYG and
   OpenNGC build scripts hardcode `r1`. Record `star-transition` and `protected-and-unreferenced-gc` as
   `blocked` in the Phase 1 notes until the required approved revisions are available or the owner records
   a scope decision. Unavailable hardware, absent qualifying sky targets, or unavailable evidence also
   block the affected checks. A refusal on a first-install rollback still earns its own observation.
   [Catalog lifecycle contract](../runbooks/deployment-installer.md#catalog-lifecycle) ·
   [HYG version pin](../../scripts/catalog/hyg-v44-common.sh) ·
   [OpenNGC build](../../scripts/catalog/build-openngc.sh)
3. Before `startedAt`, record the performance workload and per-stage limits described in Phase 4.
   Reserve retention for a committed capture, its raw input, projected scene, presentation, and replay
   plan for the entire run. Use the ordinary archive/retention controls on the canary and keep the
   replay revision eligible. If installation identity, catalog integrity, raw identity, or required
   processing readiness changes unexpectedly, preserve evidence and stop the trial. Resolve any pending
   installer journal first, then return to the recorded healthy selection and graph and verify readiness
   before beginning a new trial. [Performance protocol](../planning/performance-validation.md) ·
   [Archived replay across a lifecycle transition](../runbooks/deployment-installer.md#archived-replay-across-a-lifecycle-transition)

## Phase 1 — independent catalog lifecycle

### Verify the release and the bundle payloads

| Slot | Catalog ID / lineage | Shipped package and archive | Required extracted files |
| --- | --- | --- | --- |
| Star | `hyg-v44-production` / `hyg-v44-production-p4-s3` | `hyg-v4.4-p4-s3-r1` / `hyg-v4.4-p4-s3-r1.bundle.tar.gz` | `manifest.json`, `hyg_v44.sqlite`, `LICENSE-HYG.md`, `ATTRIBUTION-HYG.md` |
| Deep-sky | `openngc-production` / `openngc-production-p6-s5` | `openngc-v20260501-p6-s5-r1` / `openngc-v20260501-p6-s5-r1.bundle.tar.gz` | `manifest.json`, `openngc.sqlite`, `LICENSE-OPENNGC.md`, `ATTRIBUTION-OPENNGC.md` |

Use the tag, full commit, and workflow filename from the authorized release record. Use `release.yml`
for a final release, beta, or RC and `prerelease.yml` for a `-dev.N` prerelease. The release workflow
attests every file and the image. Verify `SHA256SUMS` itself and check the attested source ref and
commit. `release.json` must list exactly the two shipped archives with `kind: catalog`, each with its
own `sha256` and four payload checksums in `files`. Check the downloaded installer and image against
this same release before using them.
[Release assets and trust](../hvo-install-contract.md#4-release-assets) ·
[Release workflow](../../.github/workflows/release.yml) ·
[Integration prerelease workflow](../../.github/workflows/prerelease.yml) ·
[Release asset builder](../../scripts/release:assets)

Run in Bash with `tag`, `commit`, `workflow`, and `release_dir` set to those verified inputs. Download
the full release file set to a new private directory, including `SHA256SUMS` and every file it lists.
The strict checksum check expects all listed assets. `--ignore-missing` would skip absent entries.
Save the output and exit status outside that directory.

```bash
(
  set -euo pipefail
  repo=HualapaiValley/HVO.SkyMonitor
  ref="refs/tags/$tag"
  signer="https://github.com/$repo/.github/workflows/$workflow@$ref"
  cd "$release_dir"
  sha256sum --check --strict SHA256SUMS
  jq -e --arg tag "$tag" --arg commit "$commit" \
    '.tag == $tag and .commit == $commit and
     ([.assets[] | select(.kind == "catalog") | .name] | sort) ==
     ["hyg-v4.4-p4-s3-r1.bundle.tar.gz", "openngc-v20260501-p6-s5-r1.bundle.tar.gz"]' release.json
  for file in *; do
    test -f "$file" && test ! -L "$file" || exit 1
    gh attestation verify "$file" --repo "$repo" --cert-identity "$signer" \
      --source-ref "$ref" --source-digest "$commit" --deny-self-hosted-runners
  done
  image=$(jq -er '.images.cameraAgent.repository + "@" + .images.cameraAgent.digest' release.json)
  gh attestation verify "oci://$image" --bundle-from-oci --repo "$repo" \
    --cert-identity "$signer" --source-ref "$ref" --source-digest "$commit" \
    --deny-self-hosted-runners
)
```

After successful verification, put the artifacts into a new, empty, private `staging` directory. Use
absolute paths for `release_dir` and `staging`. Compare each extracted file's `sha256sum` with its
`files` entry, and check the extracted names against the table. Keep the CC BY-SA 4.0 license and
attribution with each bundle.
[Archive writer](../../tools/HVO.SkyMonitor.Deployment.ReleaseTool/Program.cs)

```bash
for package in hyg-v4.4-p4-s3-r1 openngc-v20260501-p6-s5-r1; do
  archive="$package.bundle.tar.gz"
  tar -tzf "$release_dir/$archive"
  tar -xzf "$release_dir/$archive" -C "$staging"
  jq -e --arg name "$archive" \
    '[.assets[] | select(.name == $name and .kind == "catalog" and .platform == null)] |
     if length == 1 then .[0].files else error("expected one catalog asset") end' \
    "$release_dir/release.json"
  sha256sum "$release_dir/$archive" "$staging/$package.bundle/"*
done
```

Record the archive, manifest, and SQLite SHA-256 separately. For the registry at the source baseline,
HYG has 119,613 rows and database SHA-256
`2cc06890de1d4168f1eb91ca4ef5cde1c4923f275a52a1aedfec002df42a3321`. OpenNGC has 13,371 deep-sky
objects, no star table, and database SHA-256
`f98dee575f92d3684321c575b4526673af6b133a6cb865da5fd4f19c060ece39`. The installer's own bundle
admission must also pass. Mark `release-provenance` only after these checks.
[HYG 4.4 pins](../catalog/hyg-v44.md#pinned-evidence) ·
[OpenNGC package contract](../catalog/openngc-independent.md#package-and-runtime-contracts) ·
[CatalogInstaller](../../src/HVO.SkyMonitor.Deployment.Cli/CatalogInstaller.cs)

### Exercise both slots

Set `id` to the canary instance UUID and `product_root` to its authorized root. Set `star_bundle` and
`deep_bundle` to the absolute paths of the verified `.bundle` directories. Use the documented fresh
install with the star bundle and physical-camera configuration. The release bootstrap selects the star
bundle. Install and select OpenNGC explicitly. Record command output and exit codes, the exact selected
and previous identities and read-only mounts, and fresh `/health` and **Software & catalog**
(`/operations/software`) observations after each transition. The public `/health` `catalog` check
exposes star identity and the deep-sky object count when loaded. Read OpenNGC's full selected version
and SHA-256 from the Software & catalog row (full checksum in the `title`) and compare them to the
installer's record. [Install and activate](../catalog/production-install.md#install-and-activate) ·
[Health response](../../src/HVO.SkyMonitor.Common/Observability/SkyMonitorObservabilityExtensions.cs) ·
[Software & catalog](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/SoftwarePage.razor)

1. Prove a physical star-only capture and healthy startup before OpenNGC is installed. Run the
   unqualified star rollback on the fresh instance and retain its refusal when no previous revision
   exists. Reinstall the same verified HYG revision with `catalog install` to observe idempotent
   publication and stable selection. Install OpenNGC and check that installation alone leaves its
   instance slot disabled. Select its package, then roll it back to the previously disabled selection.
   Verify the star triple (catalog ID, package version, database SHA-256) matches after each step.
   Reselect OpenNGC for the star transition. Mark `deep-sky-transition` on success.

   ```bash
   hvo-sky-install status --instance-id "$id" --product-root "$product_root" --json
   hvo-sky-install catalog install --catalog-bundle "$star_bundle" --product-root "$product_root" --json
   hvo-sky-install catalog install --catalog-bundle "$deep_bundle" --product-root "$product_root" --json
   hvo-sky-install catalog select --instance-id "$id" --catalog-version openngc-v20260501-p6-s5-r1 \
     --product-root "$product_root" --json
   hvo-sky-install catalog rollback --instance-id "$id" --catalog-family deep-sky \
     --product-root "$product_root" --json
   ```

2. With OpenNGC selected, install the other approved HYG revision (`star_alt_bundle`), select its
   `star_alt_version`, and then roll back. Confirm the star selection changes and returns, and the
   OpenNGC triple and mount remain stable. Wait for live capture processing and retries to drain before
   each positive transition. Mark `star-transition` on success.
   [CatalogLifecycleManager](../../src/HVO.SkyMonitor.Deployment.Cli/CatalogLifecycleManager.cs) ·
   [DeepSkyCatalogSelection](../../src/HVO.SkyMonitor.Deployment.Cli/DeepSkyCatalogSelection.cs)

   ```bash
   hvo-sky-install catalog install --catalog-bundle "$star_alt_bundle" --product-root "$product_root" --json
   hvo-sky-install catalog select --instance-id "$id" --catalog-version "$star_alt_version" \
     --product-root "$product_root" --json
   hvo-sky-install catalog rollback --instance-id "$id" --product-root "$product_root" --json
   ```

3. Exercise a refused catalog operation using a private altered copy of a verified bundle. Repeat for
   each family, retaining the checksum or registry rejection, absence of a newly published revision, and
   unchanged selections. Observe a selection or rollback refusal with legitimate pending live processing
   or a retry on the canary. Retain the pending count, refusal, unchanged slot identities, and recovery
   of the prior selection and capture. Retry after draining and verify success. If the installer reports
   an interrupted operation, follow the journal and same-request `--resume` contract before further
   mutation. Mark `refusal-and-recovery` when refusal and recovery are demonstrated.
   [Installer lifecycle and replay boundary](../runbooks/deployment-installer.md#archived-replay-across-a-lifecycle-transition)
4. Exercise collection with one verified never-selected revision from each family. Set `star_gc_bundle`
   and `deep_gc_bundle` to the absolute paths of these `.bundle` directories and `star_gc_version` and
   `deep_gc_version` to their verified package versions. Install both without selecting them before
   planning collection. Compare the global plan to per-version plans for the selected, previous, and
   historical revisions. Verify the protected revisions are absent from candidates and survive. Check
   any retained backup or interrupted-operation references the same way. Collect only the two eligible
   explicit versions. Check the candidate is listed in each completed result, its version directory
   has disappeared, and the other slot and all referenced inputs still resolve. Mark
   `protected-and-unreferenced-gc` only after both actual collections. An exit of zero with an empty
   removal list does not prove collection.
   [Catalog GC and recovery](../runbooks/deployment-installer.md#catalog-lifecycle)

   ```bash
   hvo-sky-install catalog install --catalog-bundle "$star_gc_bundle" --product-root "$product_root" --json
   hvo-sky-install catalog install --catalog-bundle "$deep_gc_bundle" --product-root "$product_root" --json
   hvo-sky-install catalog gc --plan --product-root "$product_root" --json
   for version in "$star_gc_version" "$deep_gc_version"; do
     hvo-sky-install catalog gc --plan --catalog-version "$version" --product-root "$product_root" --json
   done
   ```

   After confirming the exact candidates, collect them. Retain any referenced OpenNGC snapshot. Use the
   initial clean star-only install as the test with no deep-sky data installed.

   ```bash
   for version in "$star_gc_version" "$deep_gc_version"; do
     hvo-sky-install catalog gc --catalog-version "$version" --product-root "$product_root" --json
   done
   ```
5. Before unmounting OpenNGC, activate the known star-only graph and check the deep-sky query, separate
   producer, and retention are off. An enabled query requires its selected dataset, and an enabled slot
   with a missing snapshot must fail closed. Run the disable below, then verify healthy startup after
   the collection, correct star identity, absent OpenNGC mount and Software row, and a new committed
   star-only capture. Mark `star-only-startup` for both the clean baseline and the post-disable run.
   Reselect OpenNGC before Phase 2.
   [Snapshot registration](../../src/HVO.SkyMonitor.Catalog.Sqlite/InstalledCelestialCatalogServiceCollectionExtensions.cs) ·
   [Physical projected-scene staging](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/CaptureProjectedSceneStager.cs)

   ```bash
   hvo-sky-install catalog select --instance-id "$id" --catalog-family deep-sky --catalog-version disabled \
     --product-root "$product_root" --json
   ```

Keep the release files and attestation transcript as `release-manifest`, `release-checksums`,
`release-attestations`, `star-bundle`, and `deep-sky-bundle`. Use the `lifecycle` artifact for the
before/after matrix, refusal and drain evidence, and GC plan and completion results. Record the
provenance of the alternate HYG rollback input and each never-selected GC input in that artifact.
For each revision include the family, catalog ID, lineage, package version, full source commit, release
tag or approved build record, and archive, manifest, and SQLite SHA-256. Retain evidence of bundle
approval, payload verification, and installer admission. Identify the two installed but never-selected
inputs in the GC results by their exact package versions. Strip local paths and other private details
from exported CLI and browser evidence.

## Phase 2 — OpenNGC query and filtering

Use the **Projected scene query** panel of a supported named graph. In non-centered mode, Current Sky
(`/`) shows **Edit deep-sky catalog query**, which opens
`/operations/pipeline/graphs/new?section=projected-scene#projected-scene`. On a centered-profile Silo
canary, open **Operations → Pipeline → Named graphs** (`/operations/pipeline/graphs`).
Use the draft and activation sequence in Phase 3 for every query variation. Leave the star settings
fixed and set **Maximum OpenNGC contours** (`deepSkyMaximumOutlines`) to `0`. Use the actual time,
calibrated field and horizon to choose visible cases. Schedule additional capture windows if the target
field cannot show the required witnesses.
[Query descriptor](../../src/HVO.SkyMonitor.Processing/ProjectedSceneOptionDescriptors.cs) ·
[Designations and query semantics](../../src/HVO.SkyMonitor.Astronomy/DeepSkyCatalog.cs)

| Control | Stored option |
| --- | --- |
| Enable deep-sky annotations | `deepSkyEnabled` |
| NGC designations, Messier designations, IC designations | `deepSkyNgc`, `deepSkyMessier`, `deepSkyIc` |
| Deep-sky maximum V magnitude, Include unknown V magnitude | `deepSkyMaximumMagnitude`, `deepSkyIncludeUnknownMagnitude` |
| Deep-sky minimum size, Deep-sky maximum size, Include unknown size | `deepSkyMinimumSizeArcminutes`, `deepSkyMaximumSizeArcminutes`, `deepSkyIncludeUnknownSize` |

1. Plan a visible NGC member, IC member, a Messier member without an NGC or IC identifier (the approved
   catalog includes M45), and one object shared by two selected families. Use the approved snapshot
   read-only to verify facts. Its `deep_sky_objects` rows include canonical `id`, `messier_number`,
   `v_magnitude`, `major_axis_arcminutes`, `minor_axis_arcminutes`, and `position_angle_degrees`.
   For NGC or IC membership, check canonical IDs and `deep_sky_aliases` rows of kind `designation`,
   `duplicate`, or `cross-reference`. Compare one-family and combined selections using canonical IDs
   and the retained scene for each graph revision. Confirm an overlapping object occurs once, and the
   all-off designation selection yields no deep-sky objects while retaining the OpenNGC identity in the
   scene. A missing off-field or budget-truncated object is an unsuitable filter witness. Mark
   `designation-union`.
   [SQLite catalog reader](../../src/HVO.SkyMonitor.Catalog.Sqlite/SqliteCelestialCatalog.cs) ·
   [Independent OpenNGC artifact test](../../tests/HVO.SkyMonitor.Catalog.Sqlite.Tests/IndependentOpenNgcCatalogTests.cs)
2. Use objects already observed with a wide query. Place the V-magnitude ceiling and each major-axis
   bound at a known value, then tighten past that value. Confirm inclusive limits, use of V magnitude,
   and removal for the tightened case with the object still in view. Preview a reversed size range and
   verify it refuses the options without changing the active revision. Mark `magnitude-and-size`.
   [OpenNgcDeepSkyOptions](../../src/HVO.SkyMonitor.Astronomy/OpenNgcDeepSkyOptions.cs)
3. Toggle each unknown-value policy using witnesses with null V or null major axis. Confirm exclusion
   and inclusion. For an included object with no drawable extent, confirm it uses its class symbol with
   no invented dimension or contour. A known major axis with missing minor axis or orientation may also
   lack a drawable extent. Mark `unknown-source-values`.
   [Projected deep-sky geometry](../../src/HVO.SkyMonitor.Astronomy/DeepSkyScene.cs) ·
   [PresentationDeepSkyLayer](../../src/HVO.SkyMonitor.Processing/PresentationDeepSkyLayer.cs)
4. Use a broad query with all designation options on. Verify that the query remains capped at 128
   candidates before view geometry (the default budget allows 32 footprints). Inspect the retained
   deep-sky section and rendering for finite view-bound geometry, supported approximate extents and
   symbols, and zero sourced contours. Record match/candidate/display counts using the counters actually
   available in the scene. Mark `bounded-approximate-geometry`.
   [OpenNgcSelectionPlan](../../src/HVO.SkyMonitor.Astronomy/OpenNgcSelectionPlan.cs) ·
   [OpenNGC selection and presentation](../catalog/openngc-independent.md#selection-and-presentation)

Keep the query settings, approved row facts, capture timestamps and IDs, scene evidence and the
expected/observed witness matrix in the `query` artifact. Hold the scene inputs constant where possible
and record why each compared witness stayed in view.

## Phase 3 — typed overlay configuration and Current Sky

1. In **Operations → Pipeline → Named graphs** (`/operations/pipeline/graphs`), open the canary revision
   and choose **Draft a new revision from this one**. Use a named graph with a supported editable
   **Projected scene query**, **Scene overlay**, and **Overlay manifest** chain. On a centered-profile
   Silo canary, use this Named graphs route. In non-centered mode, Current Sky also shows **Edit
   deep-sky overlay style and labels**, which opens
   `/operations/pipeline/graphs/new?section=deep-sky#deep-sky`. Keep the saved `CuratedAnnotations`
   value disabled or absent. Leave **Assess measured deep sky on centered stacks** unchanged.
   [Graph editor](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/ProcessingGraphEditorPage.razor)
   · [Current Sky controls](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/CurrentSkyPage.razor)
2. Turn on **Enable deep-sky annotations** in the query, **Separate deep-sky layer** in the Scene
   overlay, and **Retain deep-sky layer** in the Overlay manifest. The last two write
   `includeDeepSkyLayer` to their respective nodes. Change **Deep-sky labels** (`deepSkyLabels`),
   **Deep-sky outlines** (`deepSkyOutlines`), and at least two visible styles. Use **Deep-sky colour**
   (`deepSkyRed`, `deepSkyGreen`, `deepSkyBlue`), **Deep-sky line thickness**
   (`deepSkyLineThickness`), **Deep-sky label scale** (`deepSkyLabelScale`), or **Deep-sky label font**
   (`deepSkyFont`, `MonoRegular` or `MonoBold`). Use **Preview plan** and **Save immutable draft**.
   Open the saved revision and check typed values and the producer bindings survive reopening. Verify
   the active graph was unchanged by saving and **Validate** it in Named graphs. Use **Review activate**
   and confirm the revision. Capture again and verify the new graph controls the next eligible capture.
   An in-flight capture keeps its original revision. Repeat with cloned revisions that independently
   change labels and outlines and verify those differences in the retained layer. Mark `typed-revision`
   and `labels-outlines-style` after the expected appearance and persistence are observed.
   [Deep-sky presentation descriptor](../../src/HVO.SkyMonitor.Processing/DeepSkyOptionDescriptors.cs) ·
   [Overlay manifest descriptor](../../src/HVO.SkyMonitor.Processing/OverlayManifestOptionDescriptors.cs) ·
   [Named graph actions](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/ProcessingGraphsPage.razor)
3. On a capture with both layers retained, use Current Sky **Scene evidence**. If centered live controls
   are present, use **Single exposure** to examine the reference capture without stack contributors.
   Toggle **Deep-sky catalog** under **Sky context** off and on. Expect immediate visibility changes on
   the same displayed capture, with **Sky annotations** and measured layer state preserved. Toggle **Sky
   annotations** independently and reload in the same browser. Verify both choices persist for the same
   compatible live view. Repeat the toggles on the archived capture and verify its choices do not alter
   the live view. For a centered archived view, use **Save personal view selection** and **Open saved
   personal view** to verify persisted choices. Verify `scene-deep-sky` (produced as `scene-deep-sky-v1`)
   is expected OpenNGC geometry. Any measured layer or disabled measured placeholder belongs to
   **Measured**. Mark `visibility-isolation` and record `measuredAssociationLayerConflated: false` when
   confirmed.
   [Layer groups and visibility persistence](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/CurrentSkyPage.razor.cs) ·
   [Centered layer controls](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/CurrentSkyPage.razor) ·
   [Layer variant and manifest binding](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/LayeredPresentationCaptureProcessingSteps.cs)
4. Keep the enabled capture for Phase 4. Change the live revision and use **Review rollback** and
   confirm to select the previous eligible graph. Verify only future captures reflect that graph, and
   the already committed capture retains its graph/scene and presentation checksums. Mark
   `retained-unchanged`. Save revision IDs and definition checksums, settings, screenshots, retained
   layer payload comparisons, and the observed live/archive toggle matrix in the `overlay` artifact.
   [Graph lifecycle](../runbooks/projected-scene-query-options.md)

## Phase 4 — performance and replay integrity

1. Make an A/B run on the same native release host. Use matching graph, camera, resolution, pixel
   format, cadence, concurrency, and observing workload except for the typed deep-sky query, producer,
   and manifest retention switches. Leave the installed catalog pair fixed. Match warm-up and collect at
   least 30 independent captures and first SVG GETs per arm after warm-up. Predeclare each stage's p95,
   worst-case, and allowed p95-increase limits in milliseconds. Base the limits on the capture cadence
   and UI service budget of this target. Retain the values, approval time, raw per-capture timings,
   cold/first SVG request selection, and method.
   [Performance evidence fields](../planning/performance-validation.md) ·
   [Production profiling signals](../runbooks/cameraagent-production-profiling.md#configure-and-read-the-signals)
2. For `projectedScene` measure exposure end through the recorded completion of the corresponding
   committed `ProjectedScene` node. This includes physical staging, queueing, and publication. Use
   capture timing and the actual node timestamps in **Pipeline → Executions**, with a capture ID and
   graph revision for each sample. For `svgOverlay` time the first successful authenticated
   `GET /api/v1/operations/gallery/{captureId}/presentation.svg` for each finalized capture on the same
   network path. Record body size, cache conditions, and status. Compare the same boundary in both arms,
   with SVG render and cache telemetry where available. Keep separate median, nearest-rank p95, and
   maximum for each arm. Mark `bounded-latency` when the enabled p95 and max meet the limits, the p95
   increase meets its limit, and throughput, CPU, memory, retries, and backlog settle within the
   declared workload budget. Keep raw timers and resource evidence in the `performance` artifact and the
   two timing arrays and limits in `performance` in the manifest.
   [Pipeline execution timing](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/ProcessingExecutionDetailPage.razor)
   · [SVG route](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentGalleryEndpoints.cs)
3. For the enabled capture, use `/gallery/{captureId}` and its artifact inventory to get the committed
   projected scene (`projected-scene-v3` schema) through
   `/api/v1/operations/artifacts/{artifactId}/content`. Save the exact bytes as `captured-scene` and
   the capture's `presentation.svg` as `captured-svg`. Record the raw SHA-256, source capture and
   artifact IDs, `sceneIdentitySha256`, graph revision, and both selected catalog identities. Read the
   star ID and database SHA-256 from `catalog.catalogId` and `catalog.checksumSha256`, and read the
   independent deep-sky ID, package version, and digest from `deepSky.catalogIdentity`. The software
   selection and retained frame `SceneProvenance`, where emitted, also record the exact star package
   version. `projected-scene-v1` can be the node's output variant even when the retained document has
   the v3 schema. Verify the physical scene is `Predicted` or `ImageRegistered` and records the enabled
   OpenNGC designation query with a zero contour limit and an empty outline list.
   [Scene and catalog identity contract](../../src/HVO.SkyMonitor.Astronomy/ProjectedSceneContracts.cs)
   · [Frame scene provenance](../../src/HVO.SkyMonitor.AgentCore/FrameMetadata.cs)
4. Activate the star-only graph and disable the OpenNGC slot as in Phase 1. Reopen the old capture from
   Archive and fetch the same finalized `presentation.svg` again as `reopened-svg`. Confirm its bytes
   and selected layer identities match. Mark `archive-reopen`. From the retained capture choose
   **Replay this capture**. In **Submit archived replay** (`/operations/pipeline/replays/new`) choose
   the exact retained input and original **Graph revision**, select **Submit replay request**, and
   **Confirm replay request**. Open `/operations/pipeline/replays/{executionId}` and save the completed
   execution evidence. Use **Inspect output content** for the replayed projected scene
   (`replayed-scene`), which must be byte-identical with both original catalog digests and the same
   scene identity. Verify the replayed deep-sky layer's payload SHA-256 against the original layer for
   the same revision. The retained scene pins the original catalog input even while OpenNGC is
   unmounted. Mark `frozen-replay`.
   [Replay form](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/ReplaySubmitPage.razor) ·
   [Replay output](../../src/HVO.SkyMonitor.CameraAgent/Components/Pages/ReplayExecutionPage.razor) ·
   [Frozen scene selection](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/SqliteCaptureProcessingReplayStore.cs)
5. Read the raw artifact content again and compare its SHA-256 to the pre-transition read. Mark
   `original-raw-unchanged`. If the run encounters missing, ambiguous, or corrupt frozen scene
   evidence, retain the refusal or terminal failure and underlying evidence. A scene generated using
   today's catalog cannot satisfy replay. Use the `replay` artifact for original/reopened/replayed input
   and output IDs and checksums, graph identity, and job state. Restore the authorized final catalog
   selection and graph and record healthy readiness and the first successful subsequent capture.
   [Frozen scene replay regression](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/ProjectedSceneCaptureProcessingStepTests.cs)

## Package and validate the evidence

Write the manifest inside or alongside an owner-controlled, quiescent bundle of regular files. Use
bundle-relative paths and lowercase hex digests without the `sha256:` prefix. List every retained
evidence file except the manifest itself, including supporting files under the `evidence` role. Live
validation compares that list against the full bundle and rejects symlinks and special files. The
release, phase, and capture artifacts named above have one entry per role on a run pass. Use machine
receipts where available and capture the before/after IDs, command outcomes, and reviewable observations
behind each named check.

For each phase use `checks` for successfully observed IDs and `notes` for missing or failed cases.
A phase marked `pass` lists all of its check IDs. Use `fail` for a behavioral failure or exceeded
budget, `blocked` when a prerequisite or required observation is unavailable, and `not-run` with an empty
`checks` array for an unattempted phase. At run level, any failed phase requires `fail` and `not-run`
requires all phases to be unattempted. Use `null` for unavailable catalog, release, timing, or replay
information as permitted by the schema.

Set `hyg42Required` to `false` for the independent HYG 4.4 baseline and `true` if the run depends on
HYG 4.2. Record `captureSource` as `physical` for a hardware camera, `virtual` for a virtual camera,
or `unknown` when no source was observed. Copy `replay.graphRevisionId` as displayed in the UI,
preserving its hex case.

A run pass requires native hardware, physical capture, and every phase passing. The schema pins the
passing run's family identities and SQLite digests to the approved registry above. Whenever Phase 4
passes, include both catalog identities, the timing and replay summaries, and one artifact each for the
captured and replayed scenes and the captured and reopened SVGs. The validator checks retained scene
scope and lineage, raw identity, exact replay and SVG parity, and timing limits for that phase. Any
recorded timing budget must predate or coincide with the run start. Attestation verification and the
operator's review of each observed check remain required. The synthetic example reports `not-run` and
exercises schema validation and file hashing using the schema file itself.
[Synthetic example](examples/independent-catalog-acceptance-evidence.example.json)

Use a trusted Python environment with Python 3.11 or later (for `-P`) and the `jsonschema` package with
Draft 2020-12 support. Clear `PYTHONPATH` and use the trusted checkout's schema, even when running the
command from the evidence directory. The standard-library date-time checker accepts calendar-valid
timestamps with uppercase `T` and `Z` or numeric offsets and zero to nine fractional digits. Use UTC `Z`
for new records. For the checked-in example, run from the repository root and set the variables below.
For live evidence, keep `schema` bound to the trusted checkout and point `manifest` and `bundle_root` at
the canary evidence.

```bash
bundle_root=docs/catalog-acceptance
schema="$bundle_root/independent-catalog-acceptance-evidence.schema.json"
manifest="$bundle_root/examples/independent-catalog-acceptance-evidence.example.json"
unset PYTHONPATH
```

```bash
python3 -P - "$schema" "$manifest" "$bundle_root" <<'PY'
import hashlib
import json
import math
import os
import re
import stat
import sys
from contextlib import ExitStack
from datetime import datetime
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker


def reject_constant(token):
    raise ValueError(f"Nonfinite JSON constant: {token}")


def finite_float(token):
    number = float(token)
    if not math.isfinite(number):
        raise ValueError(f"Nonfinite JSON number: {token}")
    return number


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key: {key!r}")
        result[key] = value
    return result


def strict_json(raw):
    return json.loads(raw.decode("utf-8"), parse_constant=reject_constant,
                      parse_float=finite_float, object_pairs_hook=unique_object)


timestamp = re.compile(
    r"[0-9]{4}-[0-9]{2}-[0-9]{2}T(?:[01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]"
    r"(?:\.([0-9]{1,9}))?(Z|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)


def instant(value):
    match = timestamp.fullmatch(value)
    if match is None:
        raise ValueError("Expected an RFC 3339 timestamp with up to nine fractional digits")
    base = datetime.strptime(value[:19], "%Y-%m-%dT%H:%M:%S")
    fraction, zone = match.groups()
    offset = 0 if zone == "Z" else int(zone[1:3]) * 60 + int(zone[4:6])
    if zone.startswith("-"):
        offset = -offset
    seconds = ((base.toordinal() * 24 + base.hour) * 60 + base.minute - offset) * 60
    return seconds + base.second, int((fraction or "").ljust(9, "0"))


formats = FormatChecker()


@formats.checks("date-time", raises=ValueError)
def check_date_time(value):
    if isinstance(value, str):
        instant(value)
    return True


if (formats.conforms("2026-02-30T00:00:00Z", "date-time")
        or not formats.conforms("2026-02-28T00:00:00.1Z", "date-time")
        or not formats.conforms("2026-02-28T00:00:00.123456789Z", "date-time")):
    raise SystemExit("The calendar date-time checker failed its self-test")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def p95(samples):
    return sorted(samples)[(95 * len(samples) + 99) // 100 - 1]


def bundle_files(directory_fd, manifest_relative, manifest_identity, prefix=""):
    with os.scandir(directory_fd) as entries:
        for entry in entries:
            path = prefix + entry.name
            info = entry.stat(follow_symlinks=False)
            if stat.S_ISDIR(info.st_mode):
                child_fd = os.open(entry.name, dir_flags, dir_fd=directory_fd)
                try:
                    yield from bundle_files(child_fd, manifest_relative, manifest_identity, path + "/")
                finally:
                    os.close(child_fd)
                continue
            require(stat.S_ISREG(info.st_mode), f"Not a regular file or directory: {path}")
            if path == manifest_relative and (info.st_dev, info.st_ino) == manifest_identity:
                continue
            yield path


schema_path, manifest_path, root = map(Path, sys.argv[1:])
schema = strict_json(schema_path.read_bytes())
Draft202012Validator.check_schema(schema)

by_role = {}
documents = {}
seen_paths = set()
folded_paths = set()
dir_flags = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
file_flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
with ExitStack() as bundle:
    manifest_stream = bundle.enter_context(os.fdopen(os.open(manifest_path, file_flags), "rb"))
    info = os.fstat(manifest_stream.fileno())
    require(stat.S_ISREG(info.st_mode), "Manifest is not a regular file")
    manifest_identity = (info.st_dev, info.st_ino)
    manifest = strict_json(manifest_stream.read())
    Draft202012Validator(schema, format_checker=formats).validate(manifest)
    require(instant(manifest["startedAt"]) <= instant(manifest["finishedAt"]),
            "finishedAt precedes startedAt")
    performance = manifest["performance"]
    if performance is not None:
        require(instant(performance["budgetSetAt"]) <= instant(manifest["startedAt"]),
                "Timing budget set after run start")

    passing = manifest["verdict"] == "pass"
    performance_passes = manifest["phases"]["performanceAndReplay"]["verdict"] == "pass"
    document_roles = set()
    if passing:
        document_roles.update(("release-manifest", "release-checksums"))
    if performance_passes:
        document_roles.add("captured-scene")

    root_fd = os.open(root, dir_flags)
    bundle.callback(os.close, root_fd)
    for artifact in manifest["artifacts"]:
        path, role = artifact["path"], artifact["role"]
        folded = path.casefold()
        require(folded not in folded_paths, f"Duplicate artifact path: {path}")
        folded_paths.add(folded)
        seen_paths.add(path)
        *directories, name = path.split("/")
        with ExitStack() as opened:
            directory_fd = root_fd
            for part in directories:
                directory_fd = os.open(part, dir_flags, dir_fd=directory_fd)
                opened.callback(os.close, directory_fd)
            fd = os.open(name, file_flags, dir_fd=directory_fd)
            with os.fdopen(fd, "rb") as stream:
                info = os.fstat(stream.fileno())
                require(stat.S_ISREG(info.st_mode), f"Not a regular file: {path}")
                require((info.st_dev, info.st_ino) != manifest_identity, f"Artifact aliases the manifest: {path}")
                digest = hashlib.sha256()
                if role in document_roles:
                    payload = stream.read()
                    digest.update(payload)
                    documents[role] = payload
                else:
                    for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                        digest.update(chunk)
                require(digest.hexdigest() == artifact["sha256"], f"SHA-256 mismatch: {path}")
        by_role[role] = artifact

    if manifest["executionMode"] == "live-canary":
        manifest_relative = os.path.relpath(manifest_path.resolve(), root.resolve())
        discovered_paths = set(bundle_files(root_fd, manifest_relative, manifest_identity))
        require(discovered_paths == seen_paths,
                f"Bundle inventory mismatch: unlisted={sorted(discovered_paths - seen_paths)}, "
                f"missing={sorted(seen_paths - discovered_paths)}")

star, deep_sky = manifest["catalogs"]["star"], manifest["catalogs"]["deepSky"]
if passing:
    release = strict_json(documents["release-manifest"])
    require((release["tag"], release["commit"], release["images"]["cameraAgent"]["digest"]) ==
            (manifest["releaseTag"], manifest["sourceCommit"], "sha256:" + manifest["imageSha256"]),
            "Release tag, commit, or CameraAgent image digest disagrees with release.json")
    sums = {}
    for line in documents["release-checksums"].decode("utf-8").splitlines():
        sha, name = line.split(maxsplit=1)
        require(name not in sums, f"Duplicate SHA256SUMS entry: {name}")
        sums[name] = sha
    require(Path(by_role["release-manifest"]["path"]).name == "release.json" and
            Path(by_role["release-checksums"]["path"]).name == "SHA256SUMS" and
            sums.get("release.json") == by_role["release-manifest"]["sha256"],
            "Missing or incorrect release.json checksum")

    for field in ("archiveSha256", "manifestSha256"):
        require(star[field] != deep_sky[field], f"Catalogs share {field}")
    assets = [item for item in release["assets"] if item["kind"] == "catalog"]
    require(sorted(item["name"] for item in assets) ==
            sorted(catalog["packageVersion"] + ".bundle.tar.gz" for catalog in (star, deep_sky)),
            "Release must list exactly the HYG 4.4 and OpenNGC catalog archives")
    for catalog, role, database, notice in ((star, "star-bundle", "hyg_v44.sqlite", "HYG"),
                                            (deep_sky, "deep-sky-bundle", "openngc.sqlite", "OPENNGC")):
        name = catalog["packageVersion"] + ".bundle.tar.gz"
        asset = by_role[role]
        require(Path(asset["path"]).name == name and
                asset["sha256"] == catalog["archiveSha256"] == sums.get(name),
                f"Incorrect archive or release checksum: {name}")
        item = next(item for item in assets if item["name"] == name)
        files = item["files"]
        require(item["platform"] is None and item["sha256"] == asset["sha256"] and
                set(files) == {"manifest.json", database, f"LICENSE-{notice}.md", f"ATTRIBUTION-{notice}.md"} and
                files["manifest.json"] == catalog["manifestSha256"] and files[database] == catalog["databaseSha256"],
                f"Incorrect release asset identity: {name}")

if performance_passes:
    replay = manifest["replay"]
    for first, second in (("captured-scene", "replayed-scene"), ("captured-svg", "reopened-svg")):
        require(by_role[first]["sha256"] == by_role[second]["sha256"], f"{second} changed bytes")
    require(replay["rawSha256Before"] == replay["rawSha256After"], "Original raw checksum changed")
    scene = strict_json(documents["captured-scene"])
    require(scene["schemaVersion"] == "projected-scene-v3" and
            scene["sceneIdentitySha256"].lower() == replay["sceneIdentitySha256"] and
            scene["source"]["captureId"].lower() == replay["captureId"], "Incorrect replay source or scene identity")
    require(scene["kind"] in {"Predicted", "ImageRegistered"}, "Captured scene must come from a physical capture")
    selection = scene["selection"]["deepSky"]
    require(selection["presetVersion"] == "openngc-designation-query-v1" and
            selection["query"]["enabled"] is True, "Captured scene must use the enabled OpenNGC designation query")
    section = scene["deepSky"]
    require(section["algorithmVersion"] == "openngc-designation-bounds-preselect-v1",
            "Incorrect OpenNGC query algorithm")
    maximum_outlines = selection["maximumOutlines"]
    require(type(maximum_outlines) is int and maximum_outlines == 0 and section["outlines"] == [],
            "Captured scene must have a zero contour limit and an empty outline list")
    require(scene["catalog"]["catalogId"] == star["catalogId"] and
            scene["catalog"]["checksumSha256"].lower() == star["databaseSha256"], "Incorrect archived star identity")
    identity = section["catalogIdentity"]
    require(identity["catalogId"] == deep_sky["catalogId"] and
            identity["packageVersion"] == deep_sky["packageVersion"] and
            identity["databaseSha256"].lower() == deep_sky["databaseSha256"], "Incorrect archived deep-sky identity")

    for stage in ("projectedScene", "svgOverlay"):
        timing = performance[stage]
        enabled_p95 = p95(timing["enabledMs"])
        require(enabled_p95 <= timing["p95LimitMs"] and max(timing["enabledMs"]) <= timing["maxLimitMs"] and
                enabled_p95 - p95(timing["disabledMs"]) <= timing["p95IncreaseLimitMs"], f"Timing budget exceeded: {stage}")

print(f"Validated {manifest['executionMode']} evidence ({manifest['verdict']}); {len(seen_paths)} artifact hashes verified.")
PY
```

## Source regression references

These source tests identify the contracts the canary exercises. Live acceptance needs the actual
evidence above.

| Contract | Source regression |
| --- | --- |
| Release boundary | `ReleaseCatalogBoundaryTests.StandaloneOpenNgcReleaseAssetCarriesItsOwnVersionAndNotices`. [Test source](../../tests/HVO.SkyMonitor.Deployment.Distribution.Tests/ReleaseCatalogBoundaryTests.cs) |
| Catalog lifecycle and independence | `LifecycleContractTests.OpenNgcSelectionAndRollbackPreserveTheStarSelectionAndIndependentEvidence`, `StarSelectionPreservesTheIndependentDeepSkySelectionAndMount`, `OpenNgcCollectionProtectsSelectedPreviousInterruptedAndHistoricalInputs`. [Test source](../../tests/HVO.SkyMonitor.Deployment.Cli.Tests/LifecycleContractTests.OpenNgc.cs) |
| Bounded query and retained identity | `CuratedDeepSkySceneTests.OpenNgcObjectCapKeepsMessierObjectsAheadOfAlphabeticalIcRows`, `OpenNgcDesignationQueryAndSnapshotIdentitySurviveRetainedSceneRoundTrip`. [Test source](../../tests/HVO.SkyMonitor.Astronomy.Tests/CuratedDeepSkySceneTests.OpenNgc.cs) |
| Typed save, activate, and rollback | `CaptureScalarOptionsEditorTests.OpenNgcControlsSaveANewRevisionWithoutChangingTheSource` and `ProcessingGraphOperationsTests.OpenNgcQueryFollowsValidatedGraphActivationAndRollback`. [Editor test](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/CaptureScalarOptionsEditorTests.ProjectedScene.cs) · [Graph test](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/ProcessingGraphOperationsTests.ProjectedSceneOptions.cs) |
| Layer isolation | `CurrentSkyPageTests.ExpectedAndMeasuredDeepSkyVisibilityAreIndependentOfStarAnnotations`. [Test source](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/CurrentSkyPageTests.Refresh.cs) |
| Catalog lineage and replay | `SceneProvenanceCatalogIdentityTests.IndependentDeepSkyIdentityRoundTripsAndChangesTheFrameManifestDigest`, `ProjectedSceneCaptureProcessingStepTests.ReplayConsumesFrozenProjectedSceneWithoutReadingStaging`. [Provenance test](../../tests/HVO.SkyMonitor.AgentCore.Tests/SceneProvenanceCatalogIdentityTests.cs) · [Replay test](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/ProjectedSceneCaptureProcessingStepTests.cs) |
