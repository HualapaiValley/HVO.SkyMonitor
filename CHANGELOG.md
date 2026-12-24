# Changelog

This file records the changes to HVO.SkyMonitor that operators and users notice. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

Each operator-visible pull request adds one [changelog fragment](changelog.d/README.md).
The release PR assembles the fragments and remaining Unreleased entries into the
new version section and adds `docs/upgrade-notes/X.Y.Z.md`. 0.9.0, the first release,
starts with the work merged from 2026-10-16 onward. Pull requests record earlier development.

## [Unreleased]

### Added

- `hvo-sky-install cameraagent install --storage-layout silo` installs a new CameraAgent instance with a pinned stock Silo store on local ext4. The store is private to the instance and bound to it, and capture starts paused until `hvo-sky-install cameraagent first-resume` releases it once the install has completed. The interactive wizard does not ask for the Silo layout; give its options on the command line. `cameraagent silo-verify` checks the store, data-root headroom and the optional archive read-only and reports `ready`, `degraded` or `not-ready`. Other lifecycle commands refuse such an instance. `release.json` names the pinned upstream Silo image as `images.silo`. An offline host stages it with `--silo-image-archive`, verified before loading, and `--silo-archive-*` verifies an optional archive store over HTTPS. See `docs/runbooks/cameraagent-silo-runtime.md`. #1966

- The centered registration recipe aligns calibrated monochrome and linear RGB exposures on the center capture and records which exposures contributed to each pixel. #1169

- Centered CameraAgent pipeline runs show per-exposure brightness, stellar centroids, and half-flux diameter in Operations. #1920

- Opt-in VirtualSky profiles can render a checksum-pinned orbital pass through ordinary Mono16 or Bayer RGGB16 acquisition, with synthetic brightness controls and separate predicted and measured trail evidence. #1927

- CameraAgent Current Sky shows the latest accepted retained measured pointing, rotation, local pixel scale and capture time, with previous-capture results kept separate from selected-image diagnostics. Virtual Sky can measure astrometry alongside its existing scene overlays. #1901

- CameraAgent owners can configure a pinned measured-astrometry reference depth with `hvo-sky astrometry configure` and set the independent `virtualSky.rendererCandidateCap` renderer limit. New VirtualSky astrometry presets default to magnitude 3.25. #1901

- CameraAgent can opt into centered exposure capture with recoverable per-camera admission and retained linear-input evidence (#1919).

- Centered capture tracks actual shutter requests in five-slot windows that close on their original deadlines. The capture's window record preserves shutter refusals and remains available when the center arrives after closure. #1921

- The opt-in centered CameraAgent profile retains single and stack previews with their original overlay revisions, so an archived view can be reopened after late evidence arrives. #1922

- Release tooling can check local LogicHost identity candidates against their archive bytes, checksums and central compatibility declarations without loading or installing them. Refs #1242

### Changed

- SkyMonitor CI keeps functional tests on the merge path and reports tight timing and allocation checks in a separate Raspberry Pi 5 workflow. The Pi workflow flags timings more than 20% above a rolling baseline. #2060

- SkyMonitor CI and the standard local validation commands now skip the retired LogicHost and combined CameraAgent–LogicHost test suites. The active CI inventory has 16,583 of 17,819 Unit cases and 916 of 1,540 Integration cases. #2048

- The CameraAgent and LogicHost API reference pages have updated styling for request and response examples. #2032

- Ordinary VirtualSky rendering defaults to 2,000 stellar candidates when the host and camera profile supply no explicit limit. The sky map keeps its own limit. #1901

- CameraAgent capture processing checks the shared journal's integrity and foreign keys once per startup instead of three times, so processing and the Current Sky plate solution become available sooner after a restart with a long retained history. #1914

### Removed

- Full qualification drops the retired LogicHost and combined jobs and stops publishing LogicHost artifacts. Required CI reports the result of the active checks. #2049

- Removed the five retired LogicHost and combined test projects from SkyMonitor's solution. Standalone CameraAgent and shared tests cover the retained contracts. #2050

### Fixed

- Centered CameraAgent half-flux diameter measurements give eligible stars first use of the 32-sample limit. #1954

- CameraAgent clears centered-view history after the reference capture's raw files and view preview expire. It releases the journal and lifecycle locks between batches so capture writers can commit. Open live intervals and saved selections keep their journal records, and retained views keep the true last-live revision. Exact archive links to pruned revisions return HTTP 404. #2000

- CameraAgent rejects capture journal integrity damage committed between schema inspection and writable startup validation, preserving the journal and its write-ahead log on rejection. #2005

- CameraAgent Silo checkpoint retries read an occupied key only up to the configured limit plus one byte. #2001

- CameraAgent Silo rebuild falls back to an earlier trusted checkpoint when the newest checkpoint omits required journal positions. #2002

- CameraAgent Silo rejects invalid metadata read limits before accessing storage. #2003

- New centered CameraAgent graphs retain faint stars in reference-calibrated VirtualSky exposures by subtracting the synthetic bias pedestal once. #1920

- CameraAgent opens retained file-only archive products through the local archive API and rejects incompatible centered profiles before activation. #1919

- CameraAgent can stop its local automation worker repeatedly, including after disposal, while waiting for any active adapter to finish draining. #1932
- CameraAgent shutdown releases its remaining services after a local automation task fails during cancellation. The stop still reports the original failure. #1936
- CameraAgent can upgrade the beta astrometry journal to centered processing while retaining captures and indexed astrometry history. #1922

- CameraAgent identifies the retained input that blocked centered registration, reports unavailable predecessor history on resumed runs, and keeps retention lookups fast as window history grows. #1961

- CameraAgent refuses new legacy reference-astrometry presets while the active camera profile uses centered exposure (#1919).

- Current Sky clears measured overlays and calculator results when a repaired astrometric fit is quarantined again, while retaining the verified historical result. #1901

- Current Sky uses the retained preview named by its layers when it matches. If a mismatch persists, new captures continue advancing with a standard image until the layers match. #1901

- Current Sky briefly keeps the previous layered image and its tools while it checks the incoming capture’s layers against its rendered display base. #1901

- Current Sky rechecks skipped astrometry evidence so repairs published by another store can restore the latest accepted fit. #1901

- Current Sky keeps the previous image visible while it rereads advertised layers for an incoming capture after invalidation. #1901

- Current Sky keeps the initial retained astrometry lookup running across refresh deadlines, resumes the search after an interrupted refresh and keeps selected-image diagnostics available while it checks rejected assessments. A temporary read failure preserves the displayed fit until the reader can verify the latest result again. Current Sky removes any displayed fit whose assessment or required input is quarantined or removed by retention. The selected image's calculator and measured overlays follow the validity of that image's own fit, including after the headline advances. A pending layer or assessment read cannot restore tools for a fit that was invalidated while it ran. Searches keep their progress past confirmed quarantines when a refresh times out. The page can verify an older fit after quarantine while continuing to check the selected image. A manual refresh requested during a history read also checks the latest retained fit once that read finishes. Confirmed invalidation withdraws matching tools immediately and prevents an outstanding history read from showing a rejected incoming fit. #1901

- Configuring the CameraAgent astrometry reference magnitude preserves separate canonical stellar associations. The first preset reuses a solver-free graph’s existing prediction, including on generated compatibility revisions and operator-selected graphs. #1901

- Equatorial-to-horizontal calculations at the zenith and nadir stay finite when floating-point rounding reaches slightly outside the sine range. #1901

- Legacy VirtualSky graphs preserve their canonical scene and keep measured fits independent when annotations share stellar associations. Between fits or after a fit failure, Storage continues archiving images with their retained canonical scene. Dense exposures bound the published scene separately from the renderer and continue admitting raw captures. #1901

- New CameraAgent execution details show the measured fit as optional for Storage and Telemetry, while keeping each run's original graph evidence available for replay. #1901

- Required CameraAgent Telemetry reports skipped or failed optional astrometry fits, including skips caused by an upstream failure, while standard capture and archiving continue. #1901

- VirtualSky continues capturing when a saved graph already uses the default astrometry prediction output name. Migration assigns the prediction a free name and preserves the existing output. #1901

- CameraAgent resumes raw capture and canonical processing after restarting with a saved graph whose astrometry solver and associations use different scenes. Live solves are skipped with a processing warning. #1901

- CameraAgent protects the live VirtualSky compatibility revision from retirement, allows retirement of unused compatibility revisions and unrelated graphs that occupy a compatibility revision name, and creates a replayable successor for an ineligible journal entry. #1901

- CameraAgent keeps the first scheduled environmental reading pending while it recovers the deployment location. It records one reading or explicit outcome for that slot and keeps the outcome across restarts. The environmental schema upgrade takes a paired checkpoint so rollback can restore the older journal. #1938

- CameraAgent spaces out device reads for a held environmental poll while its journal rejects acquisition results and reports the outage once per source. #1943

- The offline LogicHost candidate verifier rejects standalone deep-sky packages such as OpenNGC when declared as the required star catalog. #1896

- Allow runtime control after a backup is settled or fully recovered, while retaining its journal. #1878

- CameraAgent lifecycle workers now report when a changed listener, credential or runtime identity requires a worker restart, including during retained receipt recovery. Refs #1818

- A custom script whose kill fails (for example under a policy that denies the signal) no longer terminates CameraAgent or fails the stop request. The kill is retried once and the run is recorded as failed with `script.kill-failed`, also when an operator or host stop asked for it. A launcher or sandbox setup exit before the budget check is now `script.launch-failed`, even when it printed past the output limit. Refs #1768

- An OpenNGC deep-sky selection refused before anything changed (for example when CameraAgent rejects the lifecycle state read) is now recorded as a refused operation, as a star catalog selection already is, instead of staying "running" and blocking runtime control until another lifecycle command completes. Refs #1824

- A CameraAgent state reset refused by an active OpenNGC deep-sky selection now names the exact recovery commands (`cameraagent uninstall`, `cameraagent reset-state … --confirm-instance-id`, then `cameraagent install` with the same inputs) instead of an ambiguous "reset and reinstall". The installer and catalog guides now describe the current `hvo-approved-catalogs-v3` / manifest-4 contract and the separate OpenNGC archive. Refs #1824

- CameraAgent upgrade preflight names the right remedy for a blocked raw-ingress journal again: drift repair or a healthy backup for a schema-16 journal, migration preconditions for an older schema-13/14/15 journal, and the archive-and-reset procedure only for unsupported journals. Since the schema-16 image, every such finding had advised a reset. #1823

- CameraAgent upgrades the local automation store from schema 3 to 4 for script-stop attribution. A distinct reader boundary requires a paired pre-upgrade checkpoint even from processing-schema-9 images that still use automation schema 3; rollback restores that checkpoint for the previous reader. Refs #1768

- CameraAgent preserves script termination causes during delayed output drain, records the first stop requester against the retained run revision, and explains unavailable script sandboxes in operator language. Refs #1768

- Astrometric mappings from exposures longer than one second now withhold all uncertainty components with an explicit unsupported-exposure reason; retained evidence cannot release previously unqualified covariance. Qualified one-second retained results keep their identities across restart, replay and viewer reads; on upgraded development prereleases, all historical accepted (mapped) retained astrometry products above one second that carry uncertainty, including products that already withheld covariance for another reason, become `Unavailable / retained-evidence-invalid-or-unavailable` with no mapping or calculators, and replay and restore fail closed. Refs #1179

- CameraAgent development lifecycle workers detect interrupted rollback publication explicitly, pick up later installs without restarting, and retain recovery progress across probe transport failures with distinct diagnostics. Refs #1818

- CameraAgent preserves configured environmental waits under a two-second storage cap, retains before-capture source fences through restart, and reports SQM intervals without changing selection. Raw-ingress schema 16 protects this evidence. BeforeCaptureWaitMilliseconds now accepts 0–2000 ms; larger values are refused at startup. Refs #1735

- CameraAgent rollback and reinstall can settle interrupted runtime control after a durably paused replacement process returns before commit; the recovery runbook includes the manual container-stop route. Refs #1813

- CameraAgent processing health prioritizes replacing superseded active graph revisions over historical Storage-skip guidance, and outbox delivery preserves canonical root path casing on Windows. Refs #1809

- CameraAgent run manifests accept slash-containing node IDs, keep ordinary output ordinals dense, and store counts separately. Startup migrates processing schema 8 to 9 using a paired checkpoint; rolling back to an older image requires that checkpoint. Refs #1766

- CameraAgent retries interrupted pre-restart recovery through pending pauses, renews drain leases, and fences manual focus and calibration capture without retaining refused unstarted work. Deployment transitions require settled control evidence, with fresh liveness checks and worker settlement for offline recovery while retaining pending receipts. Refs #1746

- Equivalent CameraAgent Storage root spellings now coordinate capture, retention and upload work consistently, preserve time-lapse/satellite retention holds, and share disk-pressure reporting. Refs #1763

- CameraAgent reports retained Storage-policy skips in processing health, names differing Storage fields without exposing paths, and gives actionable node-option preflight guidance and mixed-gain help. Refs #1763

- Historical database-only restores refuse before planning or replacing stores when surviving authenticated location history requires a missing retained-integrity ledger, or when authority paths are malformed or uninspectable. Genuine unsealed legacy history remains compatible. Refs #1041

- A tamper found by the recent startup check now forces full byte verification before lifecycle readiness can recover. Complete-archive restore discards its staged clean checkpoint so preserved timestamps cannot inherit incremental trust. Refs #1041

- Protected installation verification uses writer-maintained integrity checkpoints. Startup checks a bounded recent capture window before serving health and recovery; full history qualification and capture recovery run in the background. Lifecycle operations refuse pending or invalid history within the existing 120-second budget. Clean restarts reuse authenticated unchanged-file metadata; full scrubs detect out-of-band tampering before the original daily deadline. Deferred configuration failures report unhealthy capture readiness and retry briefly; ordinary polls coalesce work. Managed pruning, missing-ledger refusal and paired upgrade/rollback recovery preserve retained evidence. Refs #1041
- LogicHost rejects invalid uploaded rig horizons with a sanitized HTTP 400 validation response. Refs #1745

- CameraAgent renders metadata corners on previews without a projected scene, image circle, or cardinal overlays instead of failing with a null-reference error. Refs #1789

- CameraAgent preserves each capture’s environmental acquisition result across later polls and shutdown, defers pending associations without stopping capture, and expires complete receipt sets through bounded retention batches while preserving legacy capture failure evidence. It also reports active IR rain during sensor drying and omits irrelevant station-distance placeholders for local devices. The environmental schema upgrade selects a paired recovery checkpoint before startup. Refs #1778

- Observing Day says that no retained preview was admitted, rather than naming segment windows, for a daily summary without sources. Product detail shows a daily summary's recorded event count. The automation wizard names the rejected source period and the period a daily-summary target needs. Adding an item to a graph option list selects an unused choice, and is disabled with its reason once every choice is selected. Refs #1781
- A lone retained capture stays visible on the Observing Day timeline. Products Library shows a still product's recorded result when its run finished while the page was being read, and reports hourly segment progress for a queued daily time-lapse instead of "Not started". A cancelled lifecycle receipt names who cancelled by actor label and shows the time in site time. Refs #1781

- CameraAgent withdraws queued automation attempts when their definition is disabled or edited, and lets owners stop a queued script run without changing its schedule. Explicit historical retries keep their retained execution identity. Refs #1782

- Cancelling a claimed System control drain now ends its receipt Cancelled (`drain.cancelled-paused`) instead of Succeeded when the cancellation is recorded before the drain completes; a drain that reaches its two-minute bound still ends `drain.timeout`. The receipt records who cancelled, when and why, and capture stays paused until explicitly resumed. A completed drain whose final state the installer cannot read or record now ends Failed instead of Succeeded, and when the installer is interrupted or cannot write its journal right after a drain or just before a restart, a restarted worker now settles the receipt instead of having it refused. Refs #1775

- HYG 4.2 catalog builds and catalog fixture recipes reproduce the approved checksums independently of SQLite's secure-deletion default, including the isolated SQLite 3.45.1 CLI. Refs #1773

- The Observing Day viewer of a daily summary now reports its admitted previews out of their candidates and its representative exposure, as Product Detail does, instead of calling them "segment products" and "Total integration". Star-trail and keogram viewers are unchanged. Refs #1780

- System control explains the current reason Drain is unavailable and removes the unavailable description when Drain is enabled. Refs #1776

- Re-running an existing CameraAgent install with a newer installer no longer stops with exit 1 when the installer's configuration defaults changed: the first re-run adopts the cloud assessment steps, lists `camera-module.json` (`pipeline: 11 → 13 steps (adds CloudAssessment, CloudPresentation)`) and the container recreate in its plan, and needs a running image that declares `io.hvo.skymonitor.configuration-defaults` `installer-defaults-2`; otherwise, and for a changed `--illumination-mode` or a hand-edited `camera-module.json`, the re-run is refused with exit 3 and changes nothing. Refs #1779

- Cloud assessment now reports "environment missing" instead of failing when environmental acquisition is enabled with no rain-state source configured. Refs #1777

- Annotated previews with metadata corners, and frame-facts layers, now show a selected environmental reading that has no configured source as MISSING instead of failing on every capture, for example the default corner readings on an NWS-only or sky-quality-meter-only CameraAgent. Refs #1784

- Observing Day keeps sparse capture bands proportional and within the selected period, preserves unavailable quality lanes, identifies the most recent candidate history shown, and shows a failed representative preview without substituting another image. Product cards stack on phones; timeline glyph targets avoid intercepting neighbouring markers and link to equivalent 44px candidate-list controls on the selected day and calendar, with keyboard focus. #1016

- CameraAgent installs can explicitly select VirtualSky illumination with `--illumination-mode` or the `illuminationMode` answers member, including `ControlledNight`, while retaining matching canonical configuration and manifest identities. #1706

- Installer quarantine-readiness refusals now identify required backlog pressure, including captures queued behind a quarantined head and the default seven-day age horizon; recovery guidance preserves fail-closed admission. Backup abort also preserves a partial whose publication record was written before a crash. #1705
- Upgrade notes identify custom cloud/environment-only graphs and early 0.9.1 pre-release scene graphs whose producer plans are superseded, preserve revision/replay recovery steps, and distinguish current host and ProcessingRunner runtime versions. #1697
- Observing Day reports whether time-lapse generation is disabled, no video was requested, or the time-lapse state could not be read, while keeping configured samples clearly separate from the night's products. #1709

- CameraAgent overlay configuration links reach the scene controls when the graph also combines frames, and Observing Day hides the previous day's capture and event links while another date loads. #1389

- VirtualSky waits for each requested exposure before publishing a frame, retains the complete acquisition interval, cancels interrupted exposures cleanly, and excludes exposure time from processing-latency metrics. #1707

- HYG 4.4 and OpenNGC catalog builds reproduce the approved checksums with the pinned SQLite source build as well as Ubuntu's packaged SQLite. #1701

- CameraAgent backup, upgrade and rollback can accept a proven required standard processing-lane quarantine with `--allow-quarantined-readiness`. Per-cause health evidence keeps required pressure, worker/claim/state failures and unrelated terminal outcomes refused; older images lacking that evidence fail closed. Operational failures remain visible across backlog refreshes until the matching operation succeeds. #1700

- Quarantine readiness evaluates required-lane pressure from pending, leased and retry-wait work, excluding quarantined rows and their persisted admission pressure. A quarantined capture's age or a refused capture admission no longer prevents the explicit readiness exception; genuine backlog pressure is still refused. #1700

- Incomplete CameraAgent backups can be resumed or abandoned without restoring instance data. Abort retains restart protection when partial deletion fails, refuses already-published archives even before the journal advances, and keeps the journal until cleanup and restart succeed. Host-limit admission and retained warnings still precede mutation; an archive is committed only when its checksum verifies. #1700

- CameraAgent satellite capture accepts real capture-cycle evidence that omits null solar regime and metering facts, and an owner can acknowledge a processing-lane quarantine of a still-valid raw capture so admission and health recover without rewriting that capture. #1388

### Security

- Move the CameraAgent and LogicHost runtime images to ASP.NET Core 10.0.15, a security release. #2053

- CameraAgent enforces antiforgery validation on session automation save, removal, backfill and retry commands, and reports rejected tokens with a safe reason code and diagnostic log. Refs #1768

- Move the CameraAgent and LogicHost runtime images to ASP.NET Core 10.0.14, a security release addressing CVE-2026-111497, CVE-2026-70197, CVE-2026-102870 and CVE-2026-114148. SDK 10.0.402 and its bundled .NET runtime remain at 10.0.13. #1667

- CameraAgent refuses an anonymous Prometheus scrape at `/metrics`. A scrape requires the ready site owner's session or an operations-read API key sent only in the `Authorization` header. `/alive` and `/health` stay available without signing in.

### Added

- CameraAgent can select and roll back OpenNGC independently of its star catalog, configure NGC/Messier/IC queries, and show a separate expected deep-sky layer with labels, approximate outlines and styling. Releases include the licensed OpenNGC bundle alongside approved HYG 4.2; HYG 4.4 remains an explicit selection pending release approval. An explicit disabled target clears the deep-sky selection independently of rollback history. Reset refuses active deep-sky selections before deleting state and names the reinstall/disable commands; plans and resumed installs validate any retained selection and preserve its mount, settings and installation identity. Deep-sky transitions resume capture after completed owner onboarding, including interrupted-operation recovery. Refs #1388

- Daily summaries refresh immutable keogram and star-trail links after same-period still automation, report refresh results in automation history, and recover interrupted refreshes on retry. Successful sunrise-day still generation now records skipped summary maintenance when listing the date raises `InvalidDataException` or `IOException`, including malformed persisted window exclusions or occurrence JSON; skipped maintenance logs the listing exception with the report date, and a later summary refresh failure retains the still-run note and counts of refreshes already completed in automation history. Daily summary details explain their sunrise-day coverage basis, calendar badges identify excluded sources, same-page links stay on the current route, the video library retains published outputs while generation is off, linked-product verification errors name the report date and product id for a later retry, and CameraAgent preflight points to each incompatible finding's remediation. Refs #1764, #1832, #1842

- Catalog build scripts print the `sqlite3` they are about to use (its path, version, SHA-256 and `secure_delete` default) before building, so release, pre-release and CI logs record which SQLite built each catalog. Refs #1774

- CameraAgent can register digest-pinned operator scripts behind an explicit owner opt-in and a restricted Linux sandbox, with a static interpreter, closed inherited descriptors, content-free scope logging, enforced syscall and CPU/memory/process limits, isolated environments, bounded scratch/output/runtime, fair scheduling, durable cancellation outcomes, an availability-gated registration wizard, confirmed run-now and per-running-script stop/history controls that stop the exact attempt, including retries. Installed hosts need sandbox prerequisites that the installer and runtime images do not yet provision. Unqualified architectures, including ARM64, fail closed. Session automation commands require a valid antiforgery token; authorized owner ReadWrite API keys use their existing credential policy. #1137
- Configure existing mixed-gain rolling-window settings through a validated graph panel while retaining recipe and normalization bindings. #1386
- CameraAgent can generate immutable daily summaries of sunrise-to-sunrise captures, with representative previews, sampled coverage, exclusions and product lineage in Products, Calendar and Observing Day. Opening an existing nightly catalog upgrades schema 2 to 3 in place; installer upgrades checkpoint it for paired rollback. #1713
- Configure measured-analysis and capture-satellite scalars and reconcile graph Storage settings with the active capture profile; divergent Storage policies are rejected. #1386
- CameraAgent System control can request a confirmed, reasoned graceful drain when an independent installer lifecycle worker is registered. Scheduled restarts respect capture windows, restore only the latest owned pause on pre-stop failure or interruption, retry recovery after deployment contention, keep pending stops fenced after cancellation, and retain audited installer-owned verification receipts, including terminal failure when CameraAgent never returns. #1711
- Camera & Rig supports versioned manual site horizons with preview and explicit activation.
  Satellite predictions, star/constellation and curated deep-sky overlays, and transient detection
  share obstruction and unknown-terrain eligibility; archived captures retain their profile.
  Capture-time location history, full footprint edges and reviewed editor state are preserved.
  Rig changes and invalid drafts show per-revision revalidation status without hiding the catalog.
  Central validation requires review for horizon evidence. Identical transient windows reuse bounded detector masks. #1394

- Configure a local weather-station adapter with deterministic simulated devices, explicit sensor/freshness failures and primary station readings retained alongside IR inputs; failed acquisitions cannot reuse an old value. Physical station qualification remains held. #1089
- Configure a sky-facing infrared/rain adapter with versioned cloud-cover lineage, ordered input delivery, recoverable dead letters for undeliverable inputs and drying-state handling; simulated clouds retain Simulated provenance. Journal failures identify storage, and explicit delivery discard survives restart. Physical sensor qualification remains held. #1090
- Configure an SQM adapter with capture association, integration intervals, explicit frequency-mode unavailability and sensor-temperature metadata preserved through LogicHost. Physical meter qualification remains held. #1091
- Configure pinned NWS and confirmed HVO weather profiles with imported provenance, bounded conditional HTTP, rate-limit backoff, source priority and visible age/source labels; mixed-origin headers preserve room for seven readings. #1092
- Products Library shows queued and running star trails, keograms and daily time-lapses from their durable generation records, enables the Running filter, and identifies interrupted or retrying work with its recorded start time and source window. #1714

- New VirtualSky CameraAgent profiles include optional cloud assessment and retained cloud layers, enabled only after compatible clear-reference evidence produces quantified coverage. Missing references keep cloud controls unavailable without blocking capture or preview. #1004

- CameraAgent Automations guides registered product tasks through hourly or sunrise-day source selection, settle allowance and exact next-run previews, supports editing their versioned source-window definitions, and identifies retired targets or unsupported settings with repair guidance. Upcoming runs remain visible when retired definitions fill the stored calendar preview, and source-selection errors identify accepted choices. #1133
- Download bounded, versioned pipeline run manifests with retained plan identities, node attempts, artifact checksums and lineage; retained cloud references, conditional outputs and new failed runs remain downloadable. Older runs show a disabled download when their original output history cannot be proven complete; real metadata deletion and corrupt optional evidence have specific reasons while the journal stays readable. Malformed manifest bookkeeping does not roll back completed work; provably complete older failed runs remain downloadable, while ambiguous retry/skip/failure history is refused. Corrupt auxiliary source descriptors disable only the download with the corrupt-evidence reason. Unstarted or interrupted nodes keep failed, expired and cancelled runs downloadable; outputless nodes refuse downloads if retention removed their frozen historical inputs. Corruption in one optional count ledger no longer prevents the other from recording retained evidence; removing the corrupt member recovers downloads when the history is complete. Provably complete older outputless windows remain downloadable; ambiguous or partially retained historical windows are refused. The empty run-actions menu is removed. #1715

- Satellite pass details show geometric Sun altitude and day, twilight or night context at the original start, peak and end, with explicit unknowns and separate satellite-visibility limits. #1393
- Edit legacy Annotation constellation selections, corner fact lines and environmental kinds in graph drafts, with bounded validation and explicit activation. #1386

- Choose existing retained environmental observation kinds in the Environment graph panel, with truthful defaults, explicit empty selection, association-policy validation, activation and rollback. #1663

- Current and archived sky images show their retained astrometry, compatible measured association and residual layers, and capture-bound pixel/sky calculators without changing rig calibration. (#1644)

- Explicitly upgrade scene-overlay graph drafts to choose RGB colours, packaged label/cardinal fonts and circle/crosshair markers, with validated activation, rollback and retained styling on both hosts. #1660

- Edit existing manifest layer enabled flags, optional ordering and constellation opacity in CameraAgent graph drafts, preserving producer defaults and retained revisions until explicit validation and activation. #1628

- Choose existing materializer layer kinds or restore manifest defaults in CameraAgent graph drafts, preserving aliases and producer bindings until explicit validation and activation. #1627

- CameraAgent's graph editor can add, remove and reorder existing projected-scene constellation and solar-system selections and scene-overlay constellation IDs, preserving retained values and unchanged saves; activation remains explicit (#1626).

- Tune native black/white levels and gamma in existing fixed-transfer preview graph drafts, with bounded validation and explicit activation. (#1625)

- Explicitly enabled, sampled background capture graphs can retain measured astrometric assessments and exact source inputs across restart and replay; an authenticated capture endpoint exposes fit quality, residuals, uncertainty and failure states for Current Sky and archive consumers. #1643
- Configure existing same-gain rolling windows with bounded size, trailing/centered selection and optional age/integration limits in graph drafts, with explicit activation and rollback. #1624

- Explicitly enabled capture graphs can retain satellite predictions for the recorded exposure, including their exact orbital/time inputs, restart-safe products and source limitations, and expose an independently selectable Current Sky/archive overlay and export. Shipped profiles remain opt-in; bounded work admission and resumable interrupted-input cleanup preserve retention progress as captures accumulate. (#1641)

### Changed

- CameraAgent ships the verified November 19, 2026 satellite time-data snapshot. Earth-orientation predictions extend through November 25, 2027, and the bundled leap-second list expires June 28, 2027 at 00:00 UTC. #1474

- Skip Storage-incompatible standard processing while retaining raw and committed capture-time scene evidence for explicit replay; optional scene failures leave capture admission open, configured-basic refreshes without a false health alarm, and divergent Named graph commands return HTTP 409 policy guidance. #1386

- The companion ProcessingRunner update moves its `runtime-deps` base to 10.0.14 as an OS-layer update only. The self-contained runner's .NET runtime remains at 10.0.13 because SDK 10.0.402 is unchanged; adopting the .NET 10.0.14 runtime security fixes requires a coordinated SDK update. #1668

- CameraAgent images declare approved-catalog contract `hvo-approved-catalogs-v2` and catalog manifest version 3. An upgraded instance keeps a verified manifest 2 HYG catalog, and can install and select the verified HYG 4.4 + OpenNGC manifest 3 catalog. Curated deep-sky expected positions stay off until `curatedAnnotations` is enabled. Checksums and manifests stay required. #1388

- Update .NET NuGet package pins to 10.0.14 and keep SkiaSharp image processing on matching managed/native 4.155.0 packages. #1683 #1669; Refs #1750

- Split-host preflight now runs through `hvo-sky-install preflight`, preserving inventory, read-only probes and retained manifest/evidence behavior. The existing deployment script forwards the command. (#1593)

- Set or clear existing scene and environment grayscale overrides (0–255) in the graph editor; clearing restores the current palette after explicit validation and activation. #1623

- Set or clear the optional JPEG maximum dimension in the graph editor, preserving original dimensions and unchanged options until an explicitly validated revision is activated. #1622

- Edit existing cloud layer labels/thickness and environment layer scale/inset/spacing in named graph panels, with Current Sky links and explicit validation, activation and rollback. Retained facts and products stay unchanged. #1621

- Edit existing legacy Annotation visibility, marker/label styling, constellation color and Mono8 intensity, projection guides and metadata corners in the graph editor, then explicitly validate, activate or roll back a revision; retained output stays unchanged. #1620

- Edit physical projected-scene magnitude, result limit and constellation endpoint stars in the processing graph editor, then explicitly validate and activate a revision; VirtualSky module settings and retained scenes keep their existing authority. #1619

- The approved SkyMonitor recovery contract now limits rollback to a pending upgrade's complete checkpoint and matching image/config/catalog, with an operator-managed CameraAgent path when checkpoint protection is unavailable. Runtime adoption and qualification remain separate work. (#1606)

- An optional, off-by-default **Time-data refresh** (`timeDataRefresh.enabled` in the web UI and `hvo-sky config`) keeps satellite planning's Earth-orientation and leap-second pair current between releases. The reserved daily `time-data-refresh` automation downloads the files from IERS/USNO over HTTPS at most once a day, checks the providers' SHA-512 and `#h` checksums, parses the pair and adopts it atomically under `state/raw/.time-data/`; any failure keeps the current pair. Without an override, planning uses whichever verified pair (refreshed, its intact retained predecessor, or bundled) covers the planned time and covers later (the bundled pair on a tie), so a refresh never takes away coverage of the current day. The setup panel, the new read-only `GET /api/v1/operations/time-data` and `hvo-sky time-data` show the active source, coverage and expiry, whether any pair covers the current time, the last refresh attempt and the last adoption. (#1474)

- Satellite planning works without hand-placed time files: each CameraAgent release bundles one hash-verified IERS/USNO finals2000A Earth-orientation file and one IERS `leap-seconds.list` with their provenance, and the satellite setup panel shows the active source, final and predicted Earth-orientation coverage and the leap-second expiry. Hand-configured `EarthOrientationPath`/`LeapSecondsPath` overrides keep precedence; an incomplete or invalid override stops planning instead of falling back, and planning stops with a reason when the bundled coverage runs out. (#1474)

- Current Sky streams neutral loading progress during its first HTTP page load, gives that read up to 30 seconds, identifies later five-second page refresh misses beside the image, retries automatically and logs the slow refresh phase without implying a capture fault. (#1472)

- Regression tests verify bounded CameraAgent snapshot reads reject invalid timeouts and release their gates after projection failures. (#1477)

- Space-weather storage rejects disguised application schema objects and resolves orphan notices correctly when linked groups join. (#1398)

- A dedicated STRICT SQLite store keeps space-weather snapshots, alert revisions and interrupted-attempt state durable, with bounded history and local diagnostics. (#1398)


### Fixed

- Artifact uploads interrupted with HTTP 499 remain queued for retry and recover central acknowledgements instead of quarantining retained payloads. (#1448)

- Select bounded proposal-history keys before loading their payloads so indexed pagination does not read ahead through retained history. (#1448)

- Timed-out transient submissions remain queued for retry when the HTTP handler returns a cancellation response, instead of quarantining retained evidence. (#1448)

- LogicHost Current Sky automatic refresh revalidates the selected item and preserves older-search position, without jumping to latest or substituting another image when the current item is unavailable. (#1545)

- Installer diagnostics suppress ambiguous values after credential indicators hidden in terminal decoration, and replace malformed Unicode with readable replacement characters without losing redaction or failing JSON output. (#1546)

- Capture astrometry withholds measured layers and processed-image calculators for multi-exposure stacks, and retains newer compatible evidence when an older assessment read completes. (#1644)

- Physical captures use one active processing graph revision for projected-scene query, staging and durable live execution, including activation races and interrupted publication recovery. #1639

- Restore catalog star names, qualified as expected positions, in the Sky annotations layer when measured associations are unavailable; clarify queued orbital refresh responses and how to read the completed result (#1633).
- Interrupted existing-services teardown can resume after a CameraAgent has stopped, verifying its pinned Docker state without requiring HTTP from the stopped application. (#1589)
- Weather and cloud overlay labels honor short and zero character budgets, including when labels are hidden, without failing the preview layout. (#1564)

- LogicHost reduces database round trips for derived environmental observations with up to 256 inputs, preserving ordered lineage and atomic rejection of invalid references. (#1558)

- Capture headings in LogicHost Current Sky and camera archive detail now nest coherently for screen-reader navigation, while standalone capture detail retains its page heading. (#1548)


- LogicHost Current Sky avoids a redundant presentation read during immediate revalidation while preserving image, layer, retry and access resets. (#1568)

- Installer diagnostics hide nested quoted credential values after space-only outer keys, and owner recovery length errors retain the complete instruction through redaction. (#1569)

- Installer cleanup verification recognizes Docker Hub images under both full and short repository names, so a retained import cannot be reported as removed. (#1560)

- CameraAgent image builds use the commit time, fixed runtime packages and timestamp rewriting so clean native rebuilds can reproduce the config digest and OCI archive; a repeatability check retains both builds and diagnoses differences. Registry CameraAgent builds require the `docker-container` buildx driver. (#1299)

- Orbital refresh rejects a CelesTrak gzip response that is not exactly one complete member (a truncated member, a second member or trailing bytes) as `orbital.gzip-invalid`, even when its last four bytes equal the decoded length, and checks the member's CRC-32 against the decoded bytes. (#1459)

- CameraAgent starts without reading every stored raw frame: startup checks each committed frame's files and size, so start time and disk reads no longer grow with raw retention, and resuming capture after a paused start (as during an upgrade) no longer repeats the check. A frame whose content changed is still caught before it is used: processing reports it and the frame is quarantined as before, also when CameraAgent restarts before the quarantine runs, and an upload is refused with `payload-checksum-mismatch` before any byte is sent. (#1494)

- Derived-product reconciliation releases the storage lock between products and hashes outside it, keeping capture storage and Current Sky reads moving during retained-product checks; caller wait metrics identify contention. Replay admission rejects outputs awaiting deletion so recovery cannot remove a newly accepted frozen input. (#1471)

- CameraAgent restore warnings identify every omitted counter and its escaped key; carry trials budget for rollback journals while keeping space for the restore. Pure image swaps keep their archive/headroom admission without a snapshot reservation, and carry failure reasons redact and escape all diagnostic text, including keys echoed by SQLite. (#1347)
- `hvo-sky ui` rechecks stale controls before sending reviewed changes, scrolls long reviews and setting descriptions, and marks incomplete save receipts unverified; CLI status uses the production queue vocabulary and the published-terminal check enforces its deadline. (#1376)

- Capture pauses interrupt retention and reconciliation between complete deletions, so a large expired backlog no longer holds an upgrade drain for an entire sweep. Interrupted passes continue after capture resumes. (#1342)

- LogicHost uses stable bounded query ordering for projected-scene checks, diagnostics and transient submission conflicts, and keeps publication event and version identities paired when reading history. (#1444)


### Added

- Explicit post-admission processing can retain measured astrometric solutions with pinned capture/catalog/calibration lineage, fit quality, failure outcomes and uncertainty withhold reasons; applying an accepted mapping is a separate bounded operation. (#1642)

- Explicitly constructed Processing recipes can produce retained satellite predictions for one capture's exact exposure, with pinned source/time/configured geometry, original versus retrospective identities, and truthful unavailable, partial and budget states. Host publication and viewer integration follow separately. (#1640)

- CameraAgent graph drafts expose calibration enablement, output routing and the existing strategy choices, preserving nested models and retained masters with validation and explicit activation or rollback. (#1566)
- CameraAgent graph drafts expose preview recipe labels, output routes, active percentile/asinh controls and JPEG quality, preserving fixed-transfer modes and resize settings through explicit activation and rollback. (#1567)

- CameraAgent graph drafts expose the existing cloud-assessment output route, grid, transmission/support/saturation thresholds and tile mask, with validation and explicit activation or rollback while retaining opaque clear-reference provisioning. (#1565)

- Current Sky links to weather and cloud overlay settings in graph drafts: enablement, artifact/output labels, boundary thickness and label visibility/length, with validation and explicit activation or rollback. (#1564)

- CameraAgent graph drafts expose image-quality routing and enable switches for image quality, capture telemetry and explicitly simulated VirtualSky cloud observations, using the existing validate, activate and rollback flow. (#1563)
- The scene overlay node panel now edits existing marker/label visibility, sizes and limits, constellation/image-circle visibility, and cardinal visibility/scale through immutable graph drafts, validation, activation and rollback. Current Sky links directly to the panel; legacy and unknown options remain intact. (#1562)

- Edit four independent Frame Facts corner templates, packaged fonts, colours, sizes and missing-fact policies; preview frozen retained facts and explicitly convert legacy presets into a new draft before validation and activation. #1553

- Inspect and clean up a failed split-host prepare with `hvo-sky-install partial-prepare-cleanup`, preserving private evidence, retained schema 7 recovery and resumable cleanup without creating containers. (#1588)
- Explicitly selected Frame Facts graphs can retain and reproduce four independent corner templates with packaged fonts, colour, size and bold/italic/underline on either host; existing graphs and historical annotations keep their current version and defaults. #1552

- LogicHost camera workspaces now include bounded central execution, job, graph assignment, delivery-fact and event inspection, including explicit truncation of nested event evidence and review/notification history, with authorized recovery, future-job policy and exact-artifact publication controls. (#1241)
- LogicHost camera workspaces now inspect immutable imported CameraAgent execution evidence, exact input/output lineage and independent receipt and byte observations, with bounded history and comparison to an explicitly selected central execution. (#1240)
- LogicHost exposes authorized, bounded mappings and exact-artifact reconciliation observations for retained imported execution evidence. (#1554)

- Operators can filter and page a logical camera’s retained archive, open an exact capture across installation replacements, and return to the same page and item with explicit unavailable-content and bounded-trace states. #1536

- CameraAgent’s graph editor offers constellation colour and line thickness controls linked from Current Sky, with immutable draft revisions, validation, activation and rollback. (#1533)

- LogicHost Current Sky shows the latest eligible retained capture for an authorized observatory and logical camera, with bounded search, independent capture/receipt times, and content/access revalidation. (#1535)

- LogicHost camera-scoped operations history under `/api/v1.0/observatories/{observatoryId}/cameras/{cameraId}/`: graph assignments (`processing-graph-assignments?targetHost=`), central executions with a node-paged inspector, jobs by capture with an inspector whose attempts, inputs and outputs page separately, delivery proposals with their stored terminal and latest facts and a fact page, and transient-event associations. Every collection is keyset paged (`take` 1–50, opaque `cursor`), covers retired and replaced installations, requires current membership of the camera's observatory, and rejects a continuation reused for another camera, list or filter. "Staged" appears only as a labelled, timestamp-free derivation: an Accepted proposal that was never activated or whose latest lifecycle fact is a rollback. `GET /api/internal/processing-graphs/revision-summaries` pages the global graph catalog beyond its latest 100 revisions without definition documents. (#1237)

- CameraAgent can opt in to calibrated mixed-gain night stacks with VirtualSky simulation responses: stacks retain their depth across automatic gain steps, use a fixed ×16 reference-gain scale and a 4:1 coefficient bound, and retain byte-exact archived replay. Execution details show frozen frame exclusions, saturation and invalid samples, no-coverage sites and low/high output clipping; physical-camera mixed-gain operation remains unavailable. (#1515)

- CameraAgent's new Space weather page lists active, pending, recent and paged SWPC notices with source freshness, drift and halts, and offers Refresh now, Resume and Acknowledge. Each notice keeps SWPC's own activity apart from the relevance at the site's geomagnetic latitude and its daylight limits; relevance is an HVO SkyMonitor estimate, not a NOAA statement, and cloud is not assessed. The Overview adds a compact summary and attention items, Automations offers guided setup of the refresh schedule, the `spaceWeather` settings switch turns the feature on after a restart, and System health lists Space weather. (#1398)

- CameraAgent can refresh NOAA SWPC space-weather alerts, scales, Kp forecast and 3-day forecast locally. Refresh is
  off by default. Turn it on with `CameraAgent:SpaceWeather:Enabled` and a reserved `space-weather-refresh` automation
  definition with a 60 to 120 second tick; per-product cadence, spacing, backoff and halts stay with the provider policy,
  and no credential is needed. Owners can read status and notices, queue a refresh, resume a halt and acknowledge a
  notice at `/api/v1/operations/space-weather` (antiforgery or a read-write API key, plus an `Idempotency-Key`). There
  is a `space-weather` health entry, capped at Degraded, and metrics are on the
  `HVO.SkyMonitor.CameraAgent.SpaceWeather` meter. The image's `io.hvo.skymonitor.state-contracts` label, and so
  `release.json`, now declares the `spaceWeather` store (writes 1, reads 1 to 1); installer snapshots exclude it, so
  provider floors and halts survive a rollback. Operation, recovery and downgrade limits are in
  `docs/runbooks/space-weather-refresh.md`. (#1398)

- Observatory settings and `hvo-sky config` now offer orbital-refresh and satellite-planning switches. Software & Catalog guides refresh-automation setup, and the planner setup explains missing snapshots, pinned time-data/hash problems and expired coverage with links to their fixes; managed time-data downloads remain pending. (#1474)

- Shared space-weather storage contracts define snapshot comparison, atomic completion and bounded local history for the upcoming SWPC refresh service. (#1398)

- Release installs and upgrades put verified `hvo-sky` and `hvo-sky-install` commands on PATH, keep replaced programs
  as `.previous`, restore matching commands on rollback, and report their paths in plans and install records. Resume
  and reinstall hints use the durable installer; uninstall and purge honor shared ownership. Publication refuses
  unsafe folders and changed or unowned recovery copies, and program metadata uses a separate sidecar so released
  installers can still read the install record. Completed legacy install re-runs also place missing commands. (#1385)

- Space-weather fact model (#1398 S1).
- Software & Catalog shows orbital snapshot coverage, element age, refresh status and storage repair guidance, with
  bounded Refresh and Resume commands. Automations edits the same orbital refresh schedule and links to its run
  history. Missing orbital data never implies an empty sky. The Automations UI service applies the 1–128-character
  operator actor bound and logs failures without exception text. The Observatory pass area shows the same orbital
  data notice. (#1392)
- Local satellite pass planning from verified local snapshots and explicitly pinned time data for the selected observatory and rig, with separate full-pass diagrams and retained predicted capture layers, thin dashed paths and small point markers, explicit data availability and source age, and independent presentation controls. (#1393)
- Offline tools evaluate causal streak detections across retained virtual-camera sequences and compare every measured candidate with explicitly supplied satellite predictions, while preserving missing context, competing alternatives and unavailable observer or geometry facts. (#530)
- CameraAgent can acquire orbital elements locally: one bounded CelesTrak GP request for the `active` group, strictly
  parsed into the `orbital-elements-v1` contract, published as an immutable verified snapshot and activated atomically,
  with the last-known-good snapshot kept readable through every failure. Refresh is off by default. Turn it on with
  `CameraAgent:OrbitalElements:Enabled` and a reserved `orbital-elements-refresh` automation definition (at least two
  hours apart). It needs and accepts no credentials. At most one request is made per two hours, with no automatic retry
  and no conditional request. Any non-200 response, a status line outside 100 to 599, or a request whose outcome was
  never recorded halts refresh until an owner resumes it. Owners can read status, queue a refresh and resume a halt at
  `/api/v1/operations/orbital-elements` (antiforgery or a read-write API key, plus an `Idempotency-Key`). There is an
  `orbital-elements` health entry: element freshness comes from the newest element epoch against a 48-hour envelope,
  and an overdue refresh is reported separately. Metrics are on the `HVO.SkyMonitor.CameraAgent.OrbitalElements`
  meter. Raw provider bytes are never sent to LogicHost or any other service; local `cameraagent backup` archives
  include them, so keep those archives owner-only. The image's `io.hvo.skymonitor.state-contracts` label, and so
  `release.json`, now declares the `orbitalElements` store (writes 1, reads 1 to 1). Installer snapshots exclude it, so
  the provider floor and halt survive a rollback. Operation, removal, backup, restore and recovery are in
  `docs/runbooks/orbital-elements-refresh.md`.
  (#528)
- Bounded local satellite exposure tracks, future-pass predictions and complete sky arcs pinned to their original orbital record, with reproducible virtual-camera fixtures, explicit source/time/geometry provenance and unavailable or partial outcomes when inputs or work limits prevent completion. (#529)

### Changed

- Existing-services split-host teardown runs through the typed installer CLI, retaining authenticated drain checks, resumable evidence and private-file cleanup while preserving runtime data and shared services. (#1589)

- CameraAgent configuration reads reuse annual schedule validation within a load when the schedule, rig compatibility inputs and complete effective observer are unchanged, reducing duplicate work while retaining protected-state validation. (#1591)

- Documented explicit rebuilding and validation of saved v12 scene-overlay drafts for the current producer, whose retained outputs identify v13 and suppress unmeasured star labels. (#1541)

- Star labels require an eligible measured stellar association; optional expected-position diagnostics label unmeasured stars explicitly as expected. The opt-in measured-association recipe preserves capture, scene and catalog lineage through durable edge publication and authorized central processing. (#1540)

- A space-weather refresh uses less CPU and memory. Measured on a stress tick with a 1 MiB alerts body, it allocates
  about 14 MiB instead of 115 MiB and takes about a third of the time. A simulated day of refreshes uses about 40% of
  the CPU and a sixth of the allocation. The store keeps its schema, stored formats and fingerprints, and still
  verifies every stored body's checksum on each read. (#1489)
- Release CameraAgent images trial per-architecture, framework-dependent non-composite ReadyToRun; native release jobs verify application headers, layout and identical hashes from two clean publishes. Developer and advisory image builds retain IL defaults. (#1473)

- Orbital refresh prepares the shared snapshot reader at startup and after activation, backs off failed store
  initialization, and runs on one bounded worker so provider waits and normalization let other automations proceed.
  Its journal records the real completion; provider floor, halt and single-flight rules remain in force. (#1425)

- Star markers are the original plain grey (`#909090`) circle outline again, without the crosshair inside them; so is
  the marker of a Sun or Moon too small to outline. Captures already retained keep the markers they were drawn with,
  and time-lapse frames, which draw no star markers, are unchanged. (#1415)
- The pre-release and release **Build** jobs may run for 120 minutes (it was 60): the arm64 image is built under
  emulation, and its publish alone has taken 46 minutes, which cancelled the first `0.9.1` pre-release. (#1410)
- The product version is `0.9.1`, the next release (owner decision 2026-10-19). Integration pre-releases are
  `0.9.1-dev.<n>`, and a build given no version is `0.9.1-dev`. (#1406)
- Sky overlays are drawn in their original colours again, instead of the purple and cyan theme that did not read well on
  the sky image: solid 2 px blue (`#60A0FF`) constellation lines, grey (`#909090`) star markers, white star names,
  cardinal letters and corner text, a 1 px grey (`#606060`) image circle at full opacity and an orange-red (`#FF4020`)
  cloud mask. The dark badge behind N, E, S and W and the dark corner-text panel stay, star markers have no crosshair
  (#1415), and the Current Sky layer swatches match the overlays. Captures already retained keep the overlays they were
  drawn with, and time-lapse frames are unchanged. (#1383)
- Before a durable copy is installed, the installer names itself by the full path it runs from, such as
  `/opt/hvo-sky/hvo-sky-install-linux-arm64`, in its usage and in every command a message tells you to run (a `Resume:`
  line, the rollback an upgrade names), so the command runs as printed. Each command's `--help` says what the command does
  and lists only its own options, each described, and `cameraagent --help`, `catalog --help` and `host --help` list
  that group's commands. An option a command does not take is still a usage error (exit 2). (#1384)
- Current Sky moves to a newer capture only once its overlays are complete, or once its processing has ended without
  them, and keeps showing the current capture until then. It changes image at most once per
  `currentSky.minimumRefreshSeconds` (default 15 seconds, 15 to 3,600), a new operator setting on the Observatory &
  location page under Operator settings, and then shows the newest complete capture, skipping any in between.
  Refresh image skips the wait. (#1382)

### Fixed

- Stopping central graph recovery no longer reports an aborted SQL command as a database outage; faults while recovery is running still degrade health. (#1540)

- Phase 14 fault coverage reads compiled enum metadata, preserving commented and attributed fault points; release-image tests use the installed image inspector. (#1291)

- Install and upgrade accept group-writable PATH folders only after verifying complete local-file account sources, the installing user's private group and no extended access ACL; configurations with unverified NSS providers remain refused; newly created program folders have explicit mode `0755`. (#1469)

- Host policy mount metadata can be repaired under the shared policy lock with `host set-product-root <same-root> --repair`, preserving the existing root and its instances. Privileged helper refusals keep exit 3 and the public refusal diagnostics. (#1292)

- Retained time-lapse jobs keep their released renderer and recipe identity across upgrades; new jobs restore white cardinal and corner text and the grey image circle under a distinct renderer version. (#1401)

- CameraAgent no longer warns about unordered database queries during API-key authentication or local owner recovery;
  ambiguous matches continue to be rejected. (#1437)

- CameraAgent and LogicHost images no longer warn about overriding the runtime image's HTTP port default during
  their intended startup binding; listening addresses and ports are unchanged. (#1436)

- While the newest capture is still processing, Current Sky no longer skips a finished capture it could show when the
  retained history spans two agent identities whose capture sequence numbers overlap, which could leave it showing the
  capture still being processed. (#1409)
- `cameraagent install --plan` and `cameraagent upgrade --plan` name the release's image by the ID the install or
  upgrade then reports: under Docker's containerd image store, the release's image digest rather than its
  configuration digest. (#1384)
- `/etc/hvo-sky/install.json` is written without HTML-safe escaping, so the installer version reads `0.9.0+<commit>`
  rather than `0.9.0\u002B<commit>`. It is the same JSON, read the same way by earlier installers. (#1384)
- `hvo-sky` no longer warns of plain HTTP to another machine when the address is one bound to this machine, such as the
  CameraAgent host's own LAN address, and the request goes to it directly rather than through a proxy. (#1384)
- `hvo-sky status`, the Operations page and `hvo-sky ui` no longer mark capture `(stale)` five minutes after it was
  last paused or resumed: capture control is CameraAgent's live state, and is always current. (#1384)
- Current Sky keeps the overlays an operator turned on or off when a new capture arrives, and the browser remembers
  them across page loads for each CameraAgent. An archived capture's view keeps its own choices. Restore profile
  defaults clears the remembered choice of the view it is used in. (#1382)

### Security

- Deployment CLI errors and warnings hide the value after a quoted value that ends in a key, as in `token="password=" VALUE`, a quoted value after a tab behind a nested key, as in `api_key=db_password` then a tab and `"a VALUE"`, the value of a space-separated key whose words are joined by `__`, such as `ObjectStorage__SecretKey VALUE`, and a `SecretKey` value after colour codes. A message holding one of these values now ends with `<redacted>…` at the first of them, or earlier where the previous redaction would hide more on reading the message again as an embedding error does, and the rest of the line is dropped. Other messages are unchanged, and nothing the previous redaction hid or cut off is shown, including where an error embeds a diagnostic beside another reason and is redacted and cut again. Password-file and owner-recovery errors are reworded so redaction no longer hides one of their words. (#1523)

- Deployment CLI errors and warnings hide the values of `SecretKey`, `ObjectStorage__SecretKey`, `SecretAccessKey` and `secret-access-key`. They also hide the whole of a quoted credential value that follows its key after a tab or other whitespace character rather than a plain space, and text joined to a quoted credential value's closing quote. Restore warnings hide the whole value of a claim whose type already reads as redacted, and the `--password-file`/`--generate-password` usage error is shown in full. (#1509)

- Deployment CLI errors and warnings hide additional credential key forms and nested values, redact space-separated compound keys, and escape controls across raw, helper and report output boundaries. (#1499)

- Deployment CLI backup, restore, snapshot and archive diagnostics redact quoted credentials, plain or ANSI-decorated, including escaped and doubled quotes and unterminated values, before escaping hostile names and terminal controls in human and JSON output; restore warnings redact a revoked claim's type and value as one assignment and preserve explanatory wording, and backup and restore failures format a forwarded installer message once, preserving already escaped identities. (#1476)

- Deployment CLI diagnostics remove ANSI colour and link codes before redacting, and any other escape or C1 control character after it, so colour or link codes around a key no longer expose its value; keys ending in a credential word, such as `db_password`, `client_secret`, `accessToken` and `x-api-key`, have their whole quoted value redacted; restore messages redact a counter key that reads as a credential; already formatted errors keep their fixed wording; and backup folder refusals redact and escape the archive name and folder they echo. (#1491)

- `hvo-sky` reaches a loopback address (`127.0.0.1`, `localhost`, `[::1]`) directly, never through an HTTP proxy.
  With `http_proxy` set and no `no_proxy` entry for it, the owner API key went to the proxy unencrypted, without the
  plain-HTTP warning, and the request reached the proxy's own loopback rather than this machine's CameraAgent. Any
  other address still uses the proxy as before. (#1404)

## [0.10.0-beta.11] - 2026-12-23

### Added

- Grant the HVO Viewer role for read-only CameraAgent browser access and reserve administrative controls and private configuration details for administrators. Silo restore planning (`POST /api/v1/operations/silo/restore/plan`) exposes exact restore target locators and requires `OperationsMutateV1`, allowing Write (`ReadWrite`) API keys and Admin or local owner browser sessions and denying Read API keys and Viewer sessions. Retention preview and dry-run remain non-destructive, read-only policy simulations. (#2603)

### Fixed

- Restore CameraAgent continuity reads for owners before device provisioning and keep Viewer continuity and schedule reads from publishing deployment markers or rollover previews. (#2603)

## [0.9.0] - 2026-10-19

### Added

- `hvo-sky`, the command line of a running CameraAgent, ships with each release as `hvo-sky-linux-arm64` and
  `hvo-sky-linux-x64`. It shows the status and versions (`status [--watch]`, `info`), reads and changes the operator
  settings from CameraAgent's settings catalogue (`config show|get|set|diff|apply`), stages and applies rig and schedule
  revisions, and restarts CameraAgent, with `--json`, the installer's exit codes, and one deadline per command
  (`--timeout`, default 30 s) over every request and wait. It signs in with an owner API key
  that `hvo-sky login` reads from the terminal and keeps in a `0600` file, or from `HVO_SKY_API_KEY`; it never takes a
  key on the command line. CameraAgent's operations API gains `GET info` and `POST restart`, the Camera & rig page's
  restart for API clients. (#1317)
- `hvo-sky ui` opens a full-screen terminal interface over the same API: status (F1), settings (F2), camera and rig
  (F3), schedule (F4) and system (F5), with the commands' changes and checks behind prompts. It fits 80 x 24 and uses
  120 x 32, says in its header whether what shows is current (`[LIVE]`, `[STALE]`, `[OFFLINE]`), and marks values it
  could not read again `LAST KNOWN`. It is drawn in HVO Dark with 16-colour, `NO_COLOR` and ASCII fallbacks. (#1317)
- `hvo-sky-install cameraagent backup` copies an instance, bulk captures and a verified snapshot of its databases
  included, into one owner-only archive in `<product-root>/backups`. The archive is proved whole and recorded before it
  is kept; it is written with capture paused and the container stopped, after a check of the folder and of free space,
  with progress reports and no fixed deadline. A failure or Ctrl+C discards the partial archive and restarts the
  instance. On a host whose Docker cannot enforce every CameraAgent limit, a backup that restarts the instance warns
  first and restarts it as a rollback does. `hvo-sky-install cameraagent restore <archive>` puts an uninstalled or
  absent instance back from a backup, after refusing a partial, unrecorded or damaged archive with nothing changed. It
  never lowers a counter the replaced instance handed out. It revokes again the API keys, passwords and authority
  revoked since the backup, keeps the live instance's owner settings and owner, or warns loudly when there is nothing to
  compare. Both run as the instance's service account, not started with `sudo`, and refuse to run as root or as anyone
  else; like `install`, they ask `sudo` only to create the backup folder or an absent instance root.
  Both support `--plan` and `--resume`, and a completed backup or restore removes the database snapshots nothing refers
  to any more. (#1353)
- On a terminal, `hvo-sky-install cameraagent install` (and `install.sh` with no arguments) opens a wizard for what
  the command line left unanswered: the camera's name, its release and catalog, network, location, container limits
  and the owner's sign-in, each page passed over when the command line answered it. It shows the plan, checked as
  `--plan` checks it, then saves the answers to `~/.config/hvo-sky/install-answers.json` and installs with
  `--answers`, exactly as that command would. Esc or Ctrl+C leaves it with nothing changed (exit 130). It never asks
  for a password, and it is drawn in HVO Dark with 16-colour, `NO_COLOR` and ASCII fallbacks. (#1317)
- Every release ships `THIRD-PARTY-NOTICES.md` as an asset of its own (kind `notices`): the notices of what the
  release bundles, among them Terminal.Gui and the packages it brings into the installer. (#1317)

- `hvo-sky-install` follows the shared install contract's command surface. `--plan` (the new name of `--dry-run`)
  reports what install, a re-run of one, `upgrade`, `rollback`, `reinstall`, `uninstall` and `purge` would create,
  change, leave unchanged or remove, after the same checks the command makes, and writes nothing, not even a temporary
  file or a lock. `cameraagent install --answers FILE` installs from a strict,
  versioned JSON answers file in which an unknown member is an error. Running an install again with the same answers
  prints `Nothing to change`, and writes and restarts nothing. (#1315)
- The installer keeps a machine install record, `/etc/hvo-sky/install.json`: each instance's condition, images, URL
  and container limits, the release version it runs, the one before, and the one a rollback left, and no secret. The
  versions are read from the instance's own release records, which stay their only source. Every completed operation
  updates it, through a narrow `sudo` helper because the file is root-owned. (#1315)
- Re-running an install with new `--cpus` or `--memory` changes an installed instance's container limits: the
  container is recreated with them and must come back healthy, or the recorded limits are restored. The host check
  and the 2 CPU and 4 GiB floor still apply. (#1315)
- Each release carries `install.sh`, the one-line entry point: `curl -fsSL
  https://github.com/HualapaiValley/HVO.SkyMonitor/releases/download/v<version>/install.sh | bash -s -- cameraagent install
  ...`. Before it changes anything it checks the platform (64-bit Linux with glibc), `curl`, `tar` and `sha256sum`,
  free space, the clock, github.com and ghcr.io, and, for an install or an upgrade, Docker 20.10 or later with Compose v2
  that enforces CameraAgent's memory, CPU and PID limits (naming the `cgroup_enable=memory` remedy on a Raspberry Pi)
  and, online, `docker buildx` 0.8 or later. It then downloads that release's `hvo-sky-install`, `SHA256SUMS`,
  `release.json` and catalog, checks each against `SHA256SUMS` (and the attestations when `gh` is signed in) and the
  installer against its `--version`, and runs it as you. `cameraagent install` and `upgrade` are given the release
  (`--release`, with `--image-source registry`, so the image is pulled from ghcr.io by its digest), and `cameraagent
  install` the release's catalog (`--catalog-bundle`, unpacked in `~/.cache/hvo-sky/catalogs`). With no installer
  arguments it runs `cameraagent install`. `--check` stops after the checks. `--from DIR` takes everything from a downloaded release folder, the offline image archive included, and
  never contacts ghcr.io. Exit codes are the install contract's: 3 when it refused and nothing changed, 1 when a
  download failed, 2 for an invalid command line and 130 when interrupted. (#1311)
- CameraAgent serves an operator settings catalogue and versioned group writes through its operations API. The
  site owner can create and revoke Read or ReadWrite API keys for non-browser clients. (#1316)
- `hvo-sky-install --version` prints the installer's version and the commit it was built from, as
  `<version>+<commit>`. A development build prints the product version's development build, such as
  `0.9.0-dev+<commit>`, or `0.9.0-dev+unknown` if built without a checkout. (#1312, #1310)
- **Operations > Camera & rig** offers **Sky lighting** for a VirtualSky camera: uniform daylight (the default),
  realistic daylight, or no daylight. With no daylight, capture control treats every frame as night. (#1304)
- Before an upgrade from a release, `hvo-sky-install cameraagent upgrade` prints the upgrade notes of every release
  after the installed version, up to the target, and refuses a target older than the installed version. With `--json`
  the notes are one `upgrade-notes` event on standard error. Note text follows one terminal-safety rule: CRLF becomes
  LF, and a note holding any other control character except LF and TAB, a format character, a line or paragraph
  separator, a private-use character or a noncharacter is refused, naming its `U+XXXX`. Such a character in a note
  built another way is shown as `<U+XXXX>`. (#1312)
- `hvo-sky-install cameraagent install` and `cameraagent upgrade` take `--release <folder>`, a release's downloaded
  files. Before contacting Docker, the installer checks `release.json` against `SHA256SUMS` and every file it uses
  against both, and refuses a folder whose files disagree. `--image-source archive`, the default, loads the platform's
  offline archive; `--image-source registry` pulls the image by the digest `release.json` names, and needs `docker
  buildx` 0.8 or later. The image must be the release's, carry its version and commit, and declare the contracts the
  instance needs. It is checked before anything is imported or claimed. An archive's image is read from the archive,
  every layer included, and an archive whose entries a loader could read differently (an alias such as
  `metadata/../index.json`, a duplicate, a link, or an entry no OCI layout has) is refused, and so is a JSON field
  Docker would read differently from the installer: a field the release tool does not write, or one spelled two ways
  that Docker's decoder reads as one (`RepoTags` and `repotags`, or a Unicode fold such as `RepoTagſ`). A registry
  image is read from the registry with `docker buildx imagetools inspect` before anything is pulled. A new
  installation then loads or pulls the image before it creates any state, and an import that is refused, fails or is
  cancelled is removed again. JSON in a release that names a property twice is refused. The instance records the
  release it runs, and keeps the previous image's record so a rollback restores it, which is how an upgrade knows the
  installed version and refuses an older one. (#1309)
- Integration pre-releases. An annotated `vX.Y.Z-dev.<n>` tag that the owner pushes on a green `development/v1` commit
  publishes a GitHub pre-release. It carries both installers, the CameraAgent offline archives, the catalog bundle,
  `release.json` and `SHA256SUMS`, and pushes `ghcr.io/hualapaivalley/skymonitor-cameraagent:<version>`. Every file and
  the image have a build-provenance attestation. A dedicated arm64 runner installs and upgrades from the draft before it
  is published, and a pre-release never moves `latest`. (#1309)
- Final releases and release candidates. An annotated `vX.Y.Z` or `vX.Y.Z-rc.<n>` tag that the owner pushes on `main`
  runs the CI workflow on the tagged commit, builds the same files a pre-release carries, and creates a draft release.
  A throwaway instance installs and upgrades from the draft on linux-x64 and on linux-arm64, and the draft is published
  only after the owner approves it in the `production-release` environment; the workflow refuses to publish while that
  environment requires no reviewer. A final release needs its `CHANGELOG.md` section and `docs/upgrade-notes/X.Y.Z.md`,
  whose notes `release.json` carries. Only the newest final release, by version, becomes the latest release and moves
  the image's `latest` tag; a release candidate or a fix to an older version never does. (#1310)

### Changed

- `cameraagent install` no longer asks for a missing `--friendly-name` or `--image-ref` on a line of its input. On a
  terminal the wizard asks; anywhere else nothing is asked, and a missing value is a usage error (exit 2) that names it,
  such as `--release or --image-ref is required.` (#1317)
- `cameraagent upgrade` refuses a host whose Docker cannot enforce CameraAgent's memory, CPU and PID limits, or has
  fewer CPUs than its CPU limit, as `cameraagent install` does: it lists every finding and the remedy
  (`cgroup_enable=memory` and a reboot on a Raspberry Pi) and exits 3 with nothing changed, for its `--plan` and
  `--resume` too. There is no override. A rollback, its `--resume` and `upgrade --restore-only` go ahead there, because
  they are the recovery path: each prints a loud warning naming every limit Docker cannot enforce, writes it to the
  operation's install log (`operations/lifecycle/<operation>/install.log`), and keeps every limit Docker can enforce.
  On a host without CPU quota support, where Docker refuses a container with a CPU limit, every rollback and recovery
  start withholds the CPU limits; the instance keeps them recorded, and the next start on a host that enforces them
  gives them again. (#1357)
- Installer exit codes follow the install contract on every command: `0` done, `1` a step failed, `2` invalid command
  line or answers, `3` refused with nothing changed, `130` interrupted. Refusals that used to exit `1` now exit `3`,
  among them unmet host prerequisites, an incompatible `cameraagent preflight`, running as root, an upgrade to the image
  already active, an untrusted host policy, and every refusal of a `--release` folder or of an image that is not the
  release's, a registry that cannot be read included; an unreadable `--config` file now exits `2`. A refusal says
  `Installation refused: ... Nothing was changed.`, or with `--json` reports `errorCode` `refused`. (#1315)
- A re-run of a completed install is checked against the instance its records describe rather than against the first
  request's exact inputs: anything but the container limits that differs is refused and named. (#1315)
- One product version: `VersionPrefix` in `Directory.Build.props`, now `0.9.0`, the first final release's (owner
  decision 2026-10-18). A release's tag, files, installers and image carry it or a pre-release of it, and a build given
  any other version is refused. A build given no version is its development build, `0.9.0-dev`:
  `hvo-sky-install --version` prints `0.9.0-dev+<commit>` rather than `0.0.0-dev+<commit>`, and a development
  CameraAgent image's version label is empty. (#1310)
- Container builds and local development use .NET SDK 10.0.402, which bundles .NET runtime 10.0.13. (#1336, #1337)
- OpenTelemetry 1.20.0 corrects HTTP 5xx error tags and reduces routine OTLP exporter HTTP log noise. (#1339)
- A CameraAgent image names its version and commit, `<version>+<commit>`, in four places: the System > Software page,
  the startup log line, telemetry `service.version`, and the `org.opencontainers.image.version` image label. That label
  is no longer inherited from the Ubuntu base image. (#1305)
- A release follows install contract draft 4. `release.json` names the CameraAgent image by its component key,
  `images.cameraAgent`, with `skymonitor-cameraagent` in its `repository`, and the installer reads no other key. It
  adds `stateContracts.cameraAgent`: for each SQLite store an instance keeps, the schema the release writes and the
  schemas it reads, as the image's new `io.hvo.skymonitor.state-contracts` label declares them. The image carries
  `org.opencontainers.image.created`, the release's `created` time. The release build, the pre-release workflow and
  the installer refuse an image without that time or with another. (#1359)
- `hvo-sky-install --help`, `-h` and `help` print usage on standard output and exit 0, and so does help for a single
  command (`hvo-sky-install cameraagent install --help`). A command-line mistake prints the reason and usage on standard
  error and exits 2, without the `Installation failed:` prefix. (#1302)
- The installer is `hvo-sky-install` (it was `hvo-skymonitor`), and `hvo-sky` is reserved for the runtime client.
  A release's installers are `hvo-sky-install-linux-x64` and `hvo-sky-install-linux-arm64`. Fixed locations use the
  flat `hvo-sky` style: the host policy is `/etc/hvo-sky/host.json`, the default product root is `/var/lib/hvo-sky`, the
  host-policy lock is `/run/hvo-sky-host-policy.lock`, per-user distribution state and cache are under `~/.local/state/hvo-sky` and
  `~/.cache/hvo-sky`, and the replay runner's default socket is `/run/hvo-sky/replay-runner.sock`. Nothing had been
  released, so there is no alias or migration: reinstall development hosts. (#1313)
- A CameraAgent upgrade or rollback no longer archives the instance's configuration and state with `tar`, so its
  time no longer grows with retained frames. It is a swap: the previous image is kept and restored if the candidate
  fails. Only a candidate that declares a state migration has the small SQLite databases snapshotted and verified
  first; a failed candidate is restored onto them, and a later `rollback` puts them back with a warning that database
  changes since the upgrade are lost. The snapshot covers the outbox of every configured storage root, and a restore
  never rewinds the capture-sequence, capture-control-version or fleet-report counters. An interrupted upgrade
  recovers onto its snapshot with `--resume` or `--restore-only`. Every client-held version token is carried too:
  the schedule, rig-selection, calibration, processing-graph and automation versions, and the row IDs in outbox
  action tokens. A store under a storage root named after the snapshot is removed by the restore, keeping its
  files. Every recovery authenticates its snapshot before it changes a container, and every restored directory is
  synced before the restore is recorded. `--migration-backward-compatible` is no longer needed and changes nothing.
  A candidate that left a store unreadable, or a value in it in a shape the installer does not read (a schedule
  profile stored as text, say), cannot block its own recovery or a rollback: the restore carries what it can and says
  on standard error what it could not read. Counter carrying is best effort: a counter that cannot be carried into the
  restored snapshot is named on standard error, and the restore completes. CameraAgent holds every deletion a restore could depend on while capture
  is paused, including upload cleanup, raw evidence quarantine and post-commit stage removal. A stage removal that a
  restart forgets is reclaimed from the projected-scene node's durable completion once capture runs. CameraAgent
  acknowledges a pause only after every deletion already running has finished. (#1314)
- Successful raw ingress SQLite commits and checkpoints are logged at Debug instead of Warning. A manual location
  override superseded by configuration is logged at Information. Warnings now mean something did not work. (#1303)
- `hvo-sky-install` is one self-contained file. Its native SQLite library is bundled in, rather than published beside
  it, and is extracted when it starts, under `~/.net` or `$DOTNET_BUNDLE_EXTRACT_BASE_DIR`. (#1309)

### Removed

- The signed-release options, which the owner retired on 2026-10-16: `--channel`, `--image-manifest`, `--image-index`,
  `--image-version`, `--catalog-manifest`, `--catalog-index` and `--asset-base-url`, and `--catalog-version` on
  `cameraagent install`. With them go `catalog check`, the installer's download cache and index rollback state, and
  its use of `HVO_GITHUB_TOKEN`. Install from a release folder with `--release` instead. `cameraagent install` and
  `catalog install` require `--catalog-bundle`, and `cameraagent preflight` takes the candidate only as
  `--image-ref`. (#1309)
- The key-signed release path, which the owner retired on 2026-10-16: the `Signed Distribution Release` workflow and
  its Azure Key Vault signing job, the separate installer, catalog and image release trains with their signed manifests,
  indexes, SBOM and provenance files, the embedded P-256 trust root, the bootstrap script
  `scripts/install-hvo-sky-install.sh`, and the release tool's signing and train commands. A release is trusted by
  `SHA256SUMS` and its build-provenance attestations. (#1310)
- The `tar-missing` host prerequisite: `cameraagent install` no longer refuses a host without `tar`, because no
  `hvo-sky-install` command runs it. `install.sh` still checks for `tar`, which it uses to unpack the catalog. (#1353)

### Deprecated

- `--config FILE` is deprecated in favour of `--answers FILE` (the same members, plus `"schemaVersion": 1`, without
  `dryRun`, `resume` and `json`). `--migration-backward-compatible` is deprecated: it has had no effect since #1314 and
  now warns; it stays accepted so an interrupted upgrade begun with it still resumes. (#1315)

### Fixed

- The Archive calendar (`/archive/calendar`) loads its video summaries again. Before this fix, every summary query
  failed with a SQLite syntax error. (#1301)
- The installer's remedy for a Docker daemon that cannot enforce the CameraAgent limits
  (`docker-memory-limit-unsupported` and its CPU and PIDs companions) now says that on a Raspberry Pi the firmware, not
  `/boot/firmware/cmdline.txt`, adds `cgroup_disable=memory`. There is nothing in that file to change: append
  `cgroup_enable=memory` to its single line and reboot. (#1309)

[Unreleased]: https://github.com/HualapaiValley/HVO.SkyMonitor/compare/v0.9.0...development/v1
[0.10.0-beta.11]: https://github.com/HualapaiValley/HVO.SkyMonitor/releases/tag/v0.10.0-beta.11
[0.9.0]: https://github.com/HualapaiValley/HVO.SkyMonitor/releases/tag/v0.9.0
