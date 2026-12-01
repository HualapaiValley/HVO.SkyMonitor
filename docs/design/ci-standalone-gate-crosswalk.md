# Standalone CI and deployment gate crosswalk

Refs [#876](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/876).
The October 23 remaining-work section governs the standalone scope. The
November 27 reconciliation ties it to the clean-start Silo release.
[#876 reconciliation](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/876#issuecomment-7227358895)

Executable sources were checked at `development/v1`
`6c5a723c7c676ae1c06fa3abc5b8b78a027f0d79`. [Source snapshot](https://github.com/HualapaiValley/HVO.SkyMonitor/tree/6c5a723c7c676ae1c06fa3abc5b8b78a027f0d79)

## Standalone gate crosswalk

A branch-required check is a named GitHub protection context. A qualification
job contributes a required result when its workflow selects it. A publication
gate controls progression from a tag to a release. Advisory jobs provide
separate evidence. [Integration policy](../development/policy/skymonitor.md#repository-and-integration)
· [Required checks](../runbooks/ci-pipeline.md#required-checks)

### Development v1 and merge queue

`.github/workflows/development-v1.yml` handles `pull_request` targeting
`development/v1` (`opened`, `synchronize`, `reopened`, `ready_for_review`,
`converted_to_draft`), `push` to that branch, and `merge_group`
(`checks_requested`) for that branch. The two Development v1 contexts are
required from GitHub Actions. `hvo/reviewed-head` is also required and currently
accepts any source at the GitHub protection layer. Kepler publishes the PR-head
commit status after review and successful required CI. The queue workflow
checks that approval on each constituent PR and supplies the same context on
the group commit. [Development v1 workflow](../../.github/workflows/development-v1.yml)
· [Queue workflow](../../.github/workflows/merge-queue-reviewed-head.yml)
· [Merge queue](../development-v1.md#merge-queue)

| Workflow file and exact check | Workload and local entry points | Produced evidence |
| --- | --- | --- |
| `development-v1.yml` · `Development v1 / Preflight` (`preflight`) | All three events, including draft PRs. Checks the exact checkout and whitespace range, verifies PR merge parents for `scripts/release:changelog --check --base <first-parent>`, and runs `scripts/test:changelog`. Runs actionlint and installs the pinned PyYAML parser. Runs `scripts/ci:base-images`, `scripts/test:skiasharp-pins`, `scripts/ci:classify --check-docs-inventory HEAD`, `scripts/ci:shell-syntax`, `scripts/test:ci-classification`, `scripts/test:coordination-guard`, `scripts/test:pr-review-tools`, `scripts/test:development-v1-ci`, `scripts/test:development-v1-unit`, `scripts/coverage:policy <event> <base-ref>` and Python `unittest` discovery in `tests/cli`. Runs `scripts/ci:secret-scan` on full history. Classifies the PR base or push-before SHA and the checkout SHA. Only a successful explicit `secret_scan_contract=false` skips `scripts/test:ci-secret-scan`. The equivalent flag for `scripts/test:release-scripts` is `release_scripts=false`. | Check result and step diagnostics. On a queue-bot push, `scripts/ci:merge-group-success <repository> <sha>` supplies `merge_group_run_id` only for a verified successful exact-SHA group run. |
| `development-v1.yml` · `Development v1 / Build and Unit` (`build-unit`) | After successful Preflight, on a ready PR, push or merge group. A PR uses the first merge parent's `scripts/ci:classify` on the PR head and checked-out merge commit. A safe docs decision on both endpoints, with certified restore replay if requested, skips the workload. A verified same-SHA queue-bot push uses a hosted proof job. Other pushes and merge groups run the full workload. The full workload restores and builds Release warning-clean, then runs `scripts/coverage:development-v1 --settings`, `scripts/ci:development-v1-unit`, `scripts/test:coverage-development-v1`, `scripts/coverage:development-v1 --cameraagent-shards` and `scripts/docs:terminal-screenshots --draw`. The three selection/collection/enforcement invocations share the PR-only `--skip-deployment-cli` decision. | `development-v1-<run-id>-<attempt>` even on failure where evidence exists. It carries `classification.md` and `manifest.json` (`hvo-development-v1-ci-v6`). The full workload records stage timings and largest-process RSS, shard plan, TRX, generated settings, original and merged Cobertura, and terminal renders where produced. A reuse record carries `mergeGroupRunUrl`. |
| `merge-queue-reviewed-head.yml` · `hvo/reviewed-head` (`reviewed-head`) | Only `merge_group/checks_requested` for `development/v1`. Runs `scripts/ci:queue-reviewed-head` from the trusted branch checkout with `REPOSITORY`, `HEAD_REF`, `GROUP_SHA`, `BASE_REF`, checkout `BASE_SHA` and `ALLOWED_SETTERS=RoySalisbury`. Refreshes the actual destination tip, verifies the group ref and first-parent chain, resolves each PR's current head, and verifies authorized status, approved diff and reconstructed merge trees. | Required group check and per-entry verifier diagnostics. The exact PR-head status and reviewed-diff binding are API inputs. Local replay uses real Git and simulated API pages. |

The full Build and Unit workload runs on self-hosted Linux x64 with a
1,080-second cumulative workload budget and 22-minute hard timeout. Preflight
has six minutes. A PR that reaches the Unit workload can omit
`HVO.SkyMonitor.Deployment.Cli.Tests` only if `complete`, `delivery` and
`deployment` are explicitly `false` at both bound endpoints and the base
coverage-policy check finds no dependent active canonical floor. A missing,
malformed or uncertain selection retains the applicable workload. Preflight validates `scripts/ci:docs-inventory` and
`scripts/ci:restore-import-certificate.json` without the SDK. Failure blocks
the dependent job. The ready-job restore proof runs the first parent's
classifier as `--verify-docs-restore <base>`. The queue job uses a trusted
script checkout while the queued commit supplies its workflow file. [Build and Unit source](../../.github/workflows/development-v1.yml)
· [Post-merge pushes](../runbooks/ci-pipeline.md#development-v1-post-merge-pushes)
· [Queue verifier](../../scripts/ci:queue-reviewed-head)
· [Queue fixture tests](../../scripts/test:ci-queue-reviewed-head)

### Main and release qualification

`.github/workflows/ci.yml` runs on `pull_request` targeting `main` or
`release/**` (the same five PR activity types as Development v1), `push` to
either branch pattern, `workflow_dispatch`, and `workflow_call` from the
release workflow. A tagged release call is classified as a non-PR event. The
ready-PR classification uses the event base and head SHAs. Draft PRs run the
failing `Required CI` placeholder and skip the classification and workloads.
The observed `main` protection requires `Required CI` from GitHub Actions.
The jobs above that rollup are dependencies with planned success or skip
results, except the advisory badge job. An ordinary `development/v1` PR uses
its own branch profile even when the classifier emits `complete=true`.
[Full workflow](../../.github/workflows/ci.yml)
· [Short checks and full qualification](../development-v1.md#short-checks-and-full-qualification)

| Exact job name and ID in `ci.yml` | Selector and local entry points | Produced evidence |
| --- | --- | --- |
| `Change Classification` (`changes`) | Non-PR or ready PR. `scripts/ci:classify <event> <base-sha> <head-sha>` uses the PR merge-base diff, path status, tree modes, project ownership and linked inputs. Non-PR selects the complete matrix and both deployment suites. | `mode`, `complete`, `shared`, `cameraagent`, `delivery`, `deployment`, `deployment_catalog`, `deployment_installer`, `catalog_recipe` and classification summary. |
| `Catalog Contracts` (`catalog-contracts`) | `mode=full`. `scripts/catalog/prepare-hyg-v44-contracts.sh` prepares the production HYG 4.4 inputs. `scripts/catalog/test-hyg-v44-reproducibility.sh` checks the already-fetched input offline. | `hyg-v44-contracts` contains the archived contracts and `ci-artifact-provenance.json`. |
| `Catalog Reproducibility` (`catalog-reproducibility`) | `mode=full` and `catalog_recipe=true`. `scripts/catalog/test-sqlite-identity.sh`, `scripts/catalog/test-fixture-reproducibility.sh`, `scripts/catalog/fetch-hyg-v44-openngc-inputs.sh`, `scripts/catalog/test-fetch-hyg-v44-openngc-inputs.sh` and `scripts/catalog/test-hyg-v44-reproducibility.sh` cover pinned source bytes and both SQLite `secure_delete` defaults. | SQLite identity, fixture and HYG 4.4/OpenNGC reproduction results in logs. |
| `Quality` (`quality`) | After successful classification in either mode. Runs the controls below. Full mode also restores with the pinned SDK, verifies formatting, runs the restore-import and assembly fixtures, checks SkiaSharp and audits packages. | Check and control diagnostics. Full mode uploads `package-audit` JSON and provenance. |
| `Deployment Contracts` (`deployment-contracts`) | `deployment=true`, needs `catalog-contracts`. Requires the restored HYG 4.4 bundle. Runs `scripts/ci:shell-syntax` on the selected installer/Silo scripts and `scripts/test:deployment-installer-qualification`. Runs `scripts/test:silo-runtime-qualification` and `scripts/test:cameraagent-silo-qualification`. `deployment_catalog=true` runs Docker-disabled `Deployment.Cli.Tests` Unit cases selected by `CatalogInstallerTests` or `LifecycleContractTests.Catalog`. `deployment_installer=true` runs `scripts/test:deployment-installer` for the disposable offline installer. | `deployment-contract-logs` contains the two qualifier fixture logs and provenance when produced. Catalog and installer results also appear in job logs. |
| `Build` (`build`) | `mode=full`. Warning-clean Debug and Release solution builds, exhaustive discovery and category audit via `scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj` and `scripts/test:test-category-audit`. | Build diagnostics and discovered category totals in the job summary. |
| `Unit Tests` (`unit`) | `complete=true`, needs `catalog-contracts`. Uses the exact HYG 4.4 bundle, positive Unit filter with the YAML's category exclusions and an invalid Docker endpoint. Explicit project invocations produce 12 coverage-bearing reports and two supplemental TRX-only selections. | `unit-test-evidence` with TRX, Cobertura and provenance. |
| `Integration Tests` (`integration`) | `complete=true`. `scripts/ci:script-sandbox --provision`, pinned Playwright Chromium, and the four project slots selected by the YAML's Integration filter. | `integration-test-evidence` with TRX, Cobertura and provenance. Available test results survive individual invocation failures. |
| `Architecture & Publish` (`architecture`) | `mode=full`. Architecture Unit and Integration selections, CameraAgent publish exercised through `ArchitectureBoundaryTests`, installer and ReplayRunner publish checks on both Linux RIDs, and embedded installer identity derived with `scripts/release:version --dev`. | `architecture-unit-evidence`, `architecture-test-evidence` and `publish-evidence`. The latter retains hashes, a size/count summary, the native ReplayRunner capabilities receipt and provenance. |
| `CameraAgent Migrations` (`migrations-cameraagent`) | `mode=full`. `scripts/ci:canonical-migration cameraagent` and the EF pending-model-change check on the CameraAgent project and context. | Canonical migration and model-check results in logs. |
| `Coverage Policy` (`coverage-policy`) | `mode=full`. `scripts/coverage:policy <event> <base-ref>` checks the aggregate and component baseline policy, including risk-file floors and exclusions. | Policy check result and diagnostics. |
| `Shared Libraries` (`shared-libraries`) | `complete=false` and `shared=true`. `scripts/ci:component-build shared`, selected Unit and Astronomy Integration, supplemental Catalog.Sqlite.PerformanceTests Unit TRX, then `scripts/coverage:component shared`. | `shared-component-evidence` with Unit and Integration results and merged component coverage. |
| `CameraAgent Component` (`cameraagent-component`) | `complete=false` and `cameraagent=true`. `scripts/ci:component-build cameraagent`, selected Unit and Integration, supplemental CameraAgent.IntegrationTests Unit TRX, sandbox and Chromium provisioning, `scripts/ci:component-publish cameraagent` and `scripts/coverage:component cameraagent`. | `cameraagent-component-evidence` with results, component publish evidence and merged coverage. |
| `Delivery Component` (`delivery-component`) | `complete=false` and `delivery=true`, needs `catalog-contracts`. Restored production catalog bundle, `scripts/ci:component-build delivery`, Deployment.Cli and Deployment.Distribution test projects filtered to Unit, `scripts/ci:component-publish delivery` and `scripts/coverage:component delivery`. | `delivery-component-evidence` with results, component publish evidence and merged coverage. |
| `Coverage` (`coverage`) | `complete=true`, needs Unit, Integration and Architecture & Publish. One report per explicit slot (12 Unit, four Integration, one architecture Integration). ReportGenerator merges those inputs. `scripts/coverage:enforce --merged coverage-report/Cobertura.xml` checks the canonical aggregate and per-file floors. | `coverage-report` with merged Cobertura, HTML, summaries, badges and provenance. Successful step outputs `line` and `branch`. |
| `Coverage Badges` (`badges`) | Advisory, successful Coverage on a `main` ref. Uses Coverage outputs and configured Gist credentials. | Badge JSON in the Gist or publication warning in the run summary. |
| `Required CI` (`required`) | Branch-required on `main` and the qualification rollup for the other `ci.yml` routes. `scripts/ci:require <event> <plan> <results>` requires a closed set of classifier outputs and 15 job results. Requires `success` for each selected job and `skipped` for each unselected job. | Required status and expected/observed result diagnostics. Missing, unknown, duplicate, failed, cancelled or misselected results are rejected. |

Full qualification uses these exact category predicates in the relevant test
jobs and component lanes.

- `UNIT_FILTER` is `TestCategory=Unit&TestCategory!=Integration&TestCategory!=Manual&TestCategory!=Soak&TestCategory!=External&TestCategory!=Hardware&TestCategory!=Performance`.
- `INTEGRATION_FILTER` is `TestCategory=Integration&TestCategory!=Soak&TestCategory!=Manual&TestCategory!=External&TestCategory!=Hardware`.

Quality maps the following local checks to the same commands in the workflow.
Most controls report through exit status and logs. Packages also produce the
JSON above. [Quality job](../../.github/workflows/ci.yml)
· [Local validation](../runbooks/ci-pipeline.md#local-validation)

| Quality scope | Local scripts and inputs |
| --- | --- |
| History, workflow and shell | `scripts/ci:secret-scan` and `scripts/test:ci-secret-scan` on the scanner/history contract. Pinned actionlint on the workflow files, `scripts/ci:shell-syntax` and `scripts/ci:shellcheck` with the pinned ShellCheck binary, with `scripts/test:ci-shell-syntax` and `scripts/test:ci-shellcheck`. |
| Documentation, selection and workflow control | `scripts/release:changelog --check`, `scripts/test:changelog`, `scripts/docs:audit-operations`, `scripts/ci:classify --check-docs-inventory HEAD`, `scripts/ci:unit-selection`, `scripts/test:ci-unit-selection`, `scripts/test:ci-classification`, `scripts/test:coordination-guard`, `scripts/test:pr-review-tools`, `scripts/test:promotion-behind-check` and `scripts/test:ci-runner-capacity`. Inputs include the worktree, Unit inventory, workflow and classifier fixtures. |
| Evidence and disposable environment | `scripts/test:trx-evidence-contract`, `scripts/test:ci-artifact-provenance`, `scripts/test:issue-211-w6-identity`, `scripts/test:cameraagent-final-head-535`, `scripts/test:record-cameraagent-final-head-535`, `scripts/test:cameraagent-final-head-ci-import-535`, `scripts/test:infra`, `scripts/test:devcontainer` and `scripts/test:release-scripts`. Quality also validates Compose configuration. |
| Full-mode SDK and package inputs | `scripts/test:assemble-cameraagent-final-head-535`, `scripts/test:ci-docs-restore-import`, `scripts/ci:classify --verify-docs-restore HEAD`, `scripts/test:skiasharp-pins` and `scripts/package:audit`. Uses the pinned SDK, restore certificate, restored imports and package policies. |

For a local candidate, record `scripts/ci:classify` output for the review
range and choose the matching local gates. `mode` governs the qualification
profile's broad jobs, `complete` chooses the complete test matrix versus the
selected components, and `deployment_catalog` and `deployment_installer`
select steps within `Deployment Contracts`. `catalog_recipe` is an independent
input to the full-mode reproduction job. For exact workflow parity,
reproduce the workflow's revision, argument and environment bindings.
`scripts/ci:artifact-provenance` writes the run ID, attempt, head SHA, job key
and workflow path for its named producers. `scripts/ci:require` checks the
current workflow's results and plan, while artifact paths and report
inventories are checked at their respective producers or consumers.
[Classifier](../../scripts/ci:classify)
· [Aggregator](../../scripts/ci:require)
· [Artifact provenance](../../scripts/ci:artifact-provenance)
· [Affected-gate selection](../runbooks/ci-pipeline.md#exact-affected-gate-selection)

For timing evidence, `scripts/ci:timing-report` accepts a run ID or offline
fixture and computes job and dependency-ready timing. `scripts/ci:runner-capacity`
collects and reports queue/runner observations. Quality runs its fixture through
`scripts/test:ci-runner-capacity`. These reports support budget decisions.
[Timing report](../../scripts/ci:timing-report)
· [Runner capacity](../runbooks/ci-runner-capacity.md)

### Release publication and promotion

`.github/workflows/release.yml` starts on `push` of final, beta or RC tag
patterns and admits an annotated tag whose commit is on `main`.
`.github/workflows/prerelease.yml` starts on `push` of `v*-dev.*` and admits
an annotated `vX.Y.Z-dev.N` tag whose commit is on `development/v1`.
The reusable image workflow runs only on `workflow_call`. The release and
pre-release jobs below are publication gates. Both paths use checked draft
bytes for installation tests and recheck them at publication.
[Release](../../.github/workflows/release.yml)
· [Integration pre-release](../../.github/workflows/prerelease.yml)
· [Native image workflow](../../.github/workflows/release-image.yml)

| Workflow file and exact job name | Dependency, selector and local script | Produced evidence |
| --- | --- | --- |
| `release.yml` · `Release / Gate` (`gate`) | Tag and exact commit through `scripts/release:gate`. Uses `scripts/release:version --tag`, `scripts/release:notes --check` and `scripts/release:check-environment production-release`, plus strict GitHub ancestry and release reads. | `version`, `tag`, `commit`, `created`, `prerelease`. |
| `release.yml` · `Release / CI` (`ci`) | After Gate, calls `ci.yml` for complete qualification on the tagged commit. | The `ci.yml` checks and artifacts above. |
| `prerelease.yml` · `Pre-release / Gate` (`gate`) | Tag and exact commit through `scripts/release:prerelease-gate`. Requires the latest matching `development/v1` push run to be complete and green with both named v1 jobs successful. | `version`, `tag`, `commit`, `created`. |
| `release.yml` · `Release / Image (amd64)` (`build-amd64`), `Release / Image (arm64)` (`build-arm64`) | After Gate and CI, calls `release-image.yml` with architecture, version, commit and creation time. | Per-platform outputs and artifacts from `Build image`. |
| `prerelease.yml` · `Pre-release / Image (amd64)` (`build-amd64`), `Pre-release / Image (arm64)` (`build-arm64`) | After Pre-release / Gate, calls `release-image.yml` with the same input fields. | Per-platform outputs and artifacts from `Build image`. |
| `release-image.yml` · `Build image` (`image`) | Native hosted runner for the caller's architecture. Two clean ReadyToRun publish trials checked with `scripts/release:check-cameraagent-publish`, then a native OCI build. | `cameraagent-publish-<architecture>-<run-id>` with both trials and hash records, `release-platform-<architecture>-<run-id>` with the archive, and `sha256` output. |
| `release.yml` · `Release / Build` (`build`), `prerelease.yml` · `Pre-release / Build` (`build`) | After both images and Gate. `scripts/release:combine-images` verifies archive hashes and joins platforms. `scripts/release:assets` packages files from the admitted commit and the combined OCI image. | `release-files-<run-id>` and `release-image-<run-id>`, or `prerelease-files-<run-id>` and `prerelease-image-<run-id>`. Includes `release.json` and `SHA256SUMS`. |
| `release.yml` · `Release / Draft` (`draft`), `prerelease.yml` · `Pre-release / Draft` (`draft`) | After Gate and Build. Verify checksums, manifest and image labels with `scripts/release:check-image-labels` and the unused tag with `scripts/release:prerelease-check unreleased`. `scripts/release:push-image` pushes the versioned image. Attest and verify the image, attest every release file, create and read back the draft. `Release / Draft` uses `scripts/release:notes --body`. | Registry image digest, build provenance attestations and `release-draft-<run-id>` or `prerelease-draft-<run-id>` with downloaded draft bytes. |
| `release.yml` · `Release / Install and Upgrade` (`install-test`, matrix `linux-x64` and `linux-arm64`), `prerelease.yml` · `Pre-release / Install and Upgrade (arm64)` (`install-test`) | Tag push after Gate and Draft. `scripts/test:release-install --release <draft> --upgrade-source registry` exercises offline archive install and same-release registry upgrade on the selected native host. In the release matrix the checks are `Release / Install and Upgrade (linux-x64)` and `Release / Install and Upgrade (linux-arm64)`. | Installer identity, readiness, digest, upgrade and scoped cleanup checks in job logs. |
| `release.yml` · `Release / Publish` (`publish`) | After Gate, Draft and both installed tests, with approval in `production-release`. `scripts/release:check-environment` and `scripts/release:prerelease-check` guard the environment, draft and image attestation. The job rechecks byte equality, checksums and file attestations, then calls `scripts/release:publish`. | Published release and `moved` output for the newest final release. |
| `release.yml` · `Release / Latest Image` (`latest`) | After Gate, Draft and Publish, only when `moved=true`. `scripts/release:tag-latest` uses the published version and digest. | Registry `latest` update and job result. |
| `prerelease.yml` · `Pre-release / Publish` (`publish`) | After Gate, Draft and ARM64 installed test. Same draft byte, checksum and attestation checks, then `scripts/release:publish-prerelease` with `latest` preserved. | Published integration pre-release. |
| `promote-main.yml` · `Open or refresh the promotion pull request` (`promote`) | Promotion preparation on `schedule` or `workflow_dispatch`. Checks development/v1 and main ancestry, tolerating verified promotion merges, and requires a green v1 push run on the source SHA. | Draft promotion PR or refreshed PR metadata and run summary. The promotion PR's required result comes from `ci.yml`. |

Local packaging uses the same `scripts/release:assets`, a verified catalog and
the selected native platform. The reproducibility route uses
`scripts/build:cameraagent-image` and `scripts/release:check-cameraagent-image`
with the same build inputs, plus `scripts/release:cameraagent-publish` and
`scripts/release:check-cameraagent-publish` for the publish layer. Local
`scripts/test:release-scripts` supplies simulated GitHub/registry and workflow
contract checks, including `scripts/test:release-images`,
`scripts/test:cameraagent-r2r`, `scripts/test:cameraagent-image-reproducibility`
and `scripts/test:install-sh`. Use `scripts/test:release-install` with a
disposable daemon for installed-path logs. [Release runbook](../runbooks/releases.md#building-a-release-locally)
· [Image reproduction](../runbooks/releases.md#reproducing-a-cameraagent-image)
· [Promotion workflow](../../.github/workflows/promote-main.yml)

### Advisory evidence and review tooling

| Workflow file and exact job name | Trigger, selection and local entry points | Produced evidence |
| --- | --- | --- |
| `cameraagent-arm64.yml` · `Canonical Catalog Contract` (`catalog-contracts`) | `push` to `main`, `schedule`, `repository_dispatch` type `cameraagent-arm64`, or `workflow_dispatch` with `reviewed_head` equal to the run SHA. `scripts/catalog/prepare-hyg-v44-contracts.sh`, `scripts/catalog/fetch-openngc-inputs.sh`, `scripts/catalog/build-openngc.sh`, `scripts/test:cameraagent-arm64-restore` and `scripts/test:openngc-contracts`. | `arm64-catalog-contracts-<run-id>` and `hosted-openngc-contracts-<run-id>-<attempt>`. |
| `cameraagent-arm64.yml` · `Native CameraAgent Evidence` (`cameraagent-arm64`) | Same events after catalog contracts. `scripts/test:cameraagent-arm64-ci` with the restored catalog on a native runner. | `cameraagent-arm64-<run-id>-<attempt>` with workflow start, build, Unit, publish and runtime smoke evidence where produced. |
| `performance-pi5.yml` · `Pi 5 Performance` (`performance`) | `push` to `development/v1`, `schedule` or `workflow_dispatch` on the `development/v1` ref, with optional `reset_baseline`. Native Pi 5 and SDK verification precede `scripts/ci/pi5_performance.py` with the accepted rolling baseline or reset input. | `pi5-performance-<run-id>-<attempt>` with `comparison.json` and cache of the accepted baseline on success. |
| `cameraagent-soak.yml` · `Accelerated Soak` (`accelerated`), `soak` (`soak`) | `workflow_dispatch` with `duration`. First runs CameraAgent Soak-category tests, then `scripts/run:cameraagent-soak <duration>` on the soak runner. | `accelerated-soak-<run-id>` with TRX, then `cameraagent-soak-<run-id>` with `report.json` and `cameraagent.log`. |
| `ci-v2-baseline.yml` · `Hosted restore, build, and Unit baseline` (`hosted-baseline`) | `workflow_dispatch` experiment, pinned SDK, solution restore and Release build, Docker-disabled solution Unit selection excluding Performance. | `ci-v2-baseline-<run-id>-<attempt>` with timings, manifest and TRX. |
| `stellarium.yml` · `Pinned headless validation` (`validate`) | `workflow_dispatch` or `schedule`. `scripts/test:stellarium` and `scripts/validate:stellarium-container`. | `stellarium-oracle-<run-id>` diagnostics. |
| `agentcontrol.yml` · `Verify identity` (`verify-identity`), `Post review` (`post-review`) | Review tooling on `workflow_dispatch`, selected by `operation`. Posting reads `body_file` at the current PR head using `pr`. | Identity summary or GitHub review comment URL. The separate `hvo/reviewed-head` status is the queue input. |

[ARM64 advisory](../../.github/workflows/cameraagent-arm64.yml)
· [Pi 5 performance](../../.github/workflows/performance-pi5.yml)
· [Soak](../../.github/workflows/cameraagent-soak.yml)
· [CI v2 baseline](../../.github/workflows/ci-v2-baseline.yml)
· [Stellarium](../../.github/workflows/stellarium.yml)
· [AgentControl](../../.github/workflows/agentcontrol.yml)

## Standalone lifecycle and coverage reconciliation

### Retired and retained lifecycle protection

- #893's split-host phase port and #541's combined bundle are retired. The
  extraction, measured ShellCheck improvement, and phase parity records in the
  migration ledger describe the former harness. Reuse applicable catalog and
  bootstrap assertions, interrupted-operation recovery, and confinement and
  cleanup controls for the standalone instance.
  [October 23 disposition](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/876)
  · [Migration ledger](deployment-shard-migration.md)
  · [#893](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/893)
  · [#541](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/541)
- #1310 retired the `Deployment.Distribution` production layer and custom
  key-signed release trains and bootstrap. The live
  `HVO.SkyMonitor.Deployment.Distribution.Tests` project remains in the Unit
  inventory and delivery lane. The product release trust contract binds the
  exact version and commit in `release.json`, asset hashes in `SHA256SUMS`,
  the selected image by digest, and GitHub build provenance attestations for
  each release asset and the image. Verify file hashes and attestations, and the
  OCI attestation against the admitted workflow, tag and source commit. The
  stock Silo pin is recorded as upstream `images.silo` with index, platform
  manifest and config digests. The offline operator stages that upstream
  archive for verification. [#1310](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1310)
  · [Release assets and trust](../hvo-install-contract.md#4-release-assets)
  · [Silo installation contract](../hvo-install-contract.md#skymonitor-silo-layout-1966)
- #2180's merged sweep removed pre-baseline legacy-format, old-schema and
  old-release upgrade test cases and fixtures, including the replaced
  state-compatibility inputs, and dropped floors for removed sources. The
  merged sweep retains the active Unit project inventory. The release starts
  a fresh `cameraagent-silo-state-v1` instance on empty storage. Install and
  lifecycle preflight refuse pre-baseline images and records. The retained tests
  cover the new baseline, new-format compatibility, same-contract upgrade,
  reinstall and rollback, and generic durability and fault cases. Later releases qualify schema changes from this
  forward base. [#2180](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2180)
  · [Merged #2212](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2212)
  · [State contract baseline](../hvo-install-contract.md#cameraagent-state-contract-baseline)
- #1966 owns the stock Silo install and isolation contract. #1974 owns the
  populated exact-release qualification on supported amd64 and ARM64 NVMe
  profiles. For each profile retain the selected CameraAgent and stock Silo
  image digests, installer and HYG 4.4 catalog digests, source and attestation
  proof, scoped topology and admission, restart and recovery receipts, and
  cleanup evidence. #1975 consumes that release proof for the disposable
  installed rehearsal and site canary. [#1966](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1966)
  · [#1974](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974)
  · [#1975](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975)
  · [Clean-start epic #1964](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964)

| Standalone local gate | Inputs and evidence | Workflow relationship |
| --- | --- | --- |
| `scripts/test:deployment-installer-qualification`, `scripts/test:silo-runtime-qualification`, `scripts/test:cameraagent-silo-qualification` | Installer helper and qualifier fixtures, including simulated daemon containment. Exit results and fixture diagnostics. | Exact commands in `Deployment Contracts`. `scripts/lib/deployment-installer-qualification.sh` supplies the ownership-aware installer helpers. |
| `scripts/test:deployment-installer` and the catalog-filtered `Deployment.Cli.Tests` cases | Disposable offline install contract and catalog lifecycle Unit tests with the approved bundle. Installer and lifecycle test diagnostics. | The exhaustive steps selected by `deployment_installer` and `deployment_catalog`. |
| `scripts/qualify:silo-runtime` | Disposable fresh ext4 root, local Docker daemon and pinned stock Silo. Evidence JSONL records platform, versioned I/O, isolation, kill recovery, retained-volume replacement, credentials and scoped cleanup. | Local runtime qualification. `Deployment Contracts` exercises the qualifier's fixture. |
| `scripts/qualify:cameraagent-silo --release-dir <release>` | Exact-release package, catalog, image and attestation inputs with disposable Linux roots. Local-only, archive, pressure and replacement/restore trials record `report.json`, `events.jsonl` and fixture evidence where applicable. `--local-build --smoke` is the local development pre-qualification mode. | #1974 installed campaign. The CI fixture checks the harness and release publication exercises its own disposable installer path. |
| `scripts/rehearse:cameraagent-silo-canary`, `scripts/test:cameraagent-silo-canary` | Identity sheet and dry-run, simulated or disposable driver observations. Installed rehearsal validates held readiness, sole-writer handoff, pre-resume fix-forward, first-admission recovery, exact-version restore and independent backup read. | #1975 evidence under the canary runbook. The authorized site sequence follows installed rehearsal. |

[Deployment Contracts](../../.github/workflows/ci.yml)
· [Silo runtime qualification](../runbooks/cameraagent-silo-runtime.md#qualification)
· [Wave 4 campaign](../runbooks/cameraagent-silo-runtime.md#wave-4-cameraagent-campaign)
· [Canary rehearsal](../runbooks/cameraagent-silo-canary-cutover.md#run-the-rehearsal-tooling)

### Exact coverage floors and report inventories

The #2180 reset set canonical aggregate line/branch floors to **91.8% / 77.3%**.
Component aggregate floors are **90.7% / 74.4%** shared, **91.1% / 78.2%**
CameraAgent and **89.2% / 71.6%** delivery, each with the baseline's
0.01-percentage-point aggregate tolerance. The CameraAgent component restored
the exact `SqliteCalibrationLibraryStore.cs` **89% / 69%**,
`SqliteCaptureProcessingStore.cs` **90% / 79%**, and
`SqliteTransientCandidateJournal.cs` **87% / 75%** per-file floors. The
canonical per-file floors below are in force at the source snapshot. Required
check names and job budgets stayed in place through the reset.
[#2180 merge](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2212)
· [Canonical baseline](../../scripts/coverage/baseline.json)
· [Shared baseline](../../scripts/coverage/baseline.shared.json)
· [CameraAgent baseline](../../scripts/coverage/baseline.cameraagent.json)
· [Delivery baseline](../../scripts/coverage/baseline.delivery.json)

| Canonical source paths (assembly names prefixed with `HVO.SkyMonitor.` under `src/`) | Line | Branch |
| --- | ---: | ---: |
| `AgentCore/ArtifactManifestV2.cs`, `AgentCore/CameraControlPolicyExtensions.cs`, `AgentCore/CaptureContractJson.cs`, `AgentCore/CaptureContractValidation.cs`, `AgentCore/FrameReconstructor.cs`, `AgentCore/ReconstructionDescriptors.cs` | 95% | 90% |
| `Astronomy/CameraGeometry.cs`, `Astronomy/Projection.cs`, `Astronomy/VisibleScene.cs` | 95% | 90% |
| `Imaging/ImageLayout.cs`, `Imaging/BayerRggb16Demosaicer.cs`, `Imaging/ImageStatisticsCalculator.cs`, `Imaging/Linear16ArithmeticMean.cs` | 95% | 90% |
| `Imaging/JpegImageCodec.cs` | 95% | 80% |
| `Imaging/SceneRenderers.cs` | 90% | 85% |
| `Processing/BuiltInProcessingRecipes.cs`, `Processing/EnvironmentalObservationFactJson.cs`, `Processing/EnvironmentalObservationJson.cs`, `Processing/ProcessingIdentity.cs`, `Processing/ProcessingRecipeExecutor.cs` | 95% | 90% |
| `Catalog.Sqlite/SqliteCelestialCatalog.cs` | 90% | 85% |
| `LocalFiles/AtomicPublisher.cs` | 85% | 90% |
| `LocalFiles/DurableSync.cs` | 75% | 90% |
| `LocalFiles/HardLinkPublisher.cs` | 55% | 40% |
| `LocalFiles/FileSystemFault.cs`, `LocalFiles/LinuxOpenFlags.cs`, `LocalFiles/PhysicalRoot.cs` | 95% | 90% |
| `tools/HVO.SkyMonitor.Deployment.ReleaseTool/Program.cs` (canonical local/full qualification with production catalog) | 50% | 35% |

- **Development v1 Unit inventory.** The **14** Unit-bearing projects include
  the supplemental `CameraAgent.IntegrationTests` and
  `Catalog.Sqlite.PerformanceTests`. `scripts/ci:development-v1-unit` applies
  `TestCategory=Unit&TestCategory!=Performance` with Docker disabled.
  It runs one solution-filtered host for the other projects and **four**
  `CameraAgent.Tests` hosts with independent Release outputs. The shard map
  uses Area traits and moves six named `Capture.Processing` methods and
  their data rows to shard 2. The driver checks the discovered case IDs,
  assembly identity and execution receipts in each shard TRX, including
  accounted runner-reported skips. [Unit inventory](../../tests/unit-test-projects.json)
  · [Unit driver](../../scripts/ci:development-v1-unit)
  · [Shard map](../../scripts/ci/cameraagent-unit-shards.json)
- **Development v1 report slots.** A full Unit workload requires **17** fresh
  Cobertura reports (13 other projects plus four shards). An eligible PR
  workload using `--skip-deployment-cli` requires **16** (12 plus four).
  Both enforce **27** measurable canonical floors. Generated settings retain
  canonical exclusions, instrument floor-owning assemblies and use
  `SingleHit=true`. The wrapper verifies shard TRX and report membership
  against the selected inventory, assembly/PDB inventory, the pinned
  `scripts/coverage/development-v1-lines.json` and TRX attachments. It checks
  `merge.log` for ReportGenerator read receipts and enforces the merged floors.
  The current report counts follow the live shard map. The recorded #2212 short
  coverage run used 15 reports. Use
  `scripts/coverage:development-v1 --settings`, the Unit driver, and
  `scripts/coverage:development-v1 --cameraagent-shards` with the same
  selection in a fresh result root. The local maintenance command
  `scripts/coverage:line-inventory` regenerates the pin from a reviewed, fresh
  unsharded collection. [Coverage wrapper](../../scripts/coverage:development-v1)
  · [Coverage input verifier](../../scripts/coverage/UnitCoverageInputs.cs)
  · [Per-file gate](../runbooks/ci-pipeline.md#development-v1-per-file-coverage)
- **Qualification report slots.** Full `ci.yml` Coverage also expects **17**
  reports, from 12 explicit Unit, four Integration and one architecture
  Integration slot. The supplemental Unit selections are TRX-only in this
  profile. Component plans use `scripts/coverage:component` and their own
  closed slot lists. The catalog-dependent ReleaseTool floor belongs to
  canonical local/full qualification. Preflight and full-mode Coverage Policy
  apply `scripts/coverage:policy` to enforce the reviewed floors and permitted
  exceptions. [Full Coverage job](../../.github/workflows/ci.yml)
  · [Coverage policy](../../scripts/coverage:policy)
  · [Component coverage](../../scripts/coverage:component)

## Machine-readable gate graph decision

The original requirement calls for one versioned graph to drive local selection,
protected workflow invocations and required-result aggregation. Today the
classifier, local scripts, checked-in workflow conditions and `scripts/ci:require`
jointly define the contract. The workflows own event, dependency, runner,
permission, artifact and approval bindings. This Markdown crosswalk is a
decision record. The graph implementation remains open. The example JSON and
architecture proposal describe the earlier design.
[#876 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/876)
· [Target architecture](ci-deployment-target-architecture.md#31-versioned-gate-graph)
· [Example graph](ci-gate-graph.example.json)

Roy can authorize a staged implementation with the acceptance below, or
record an explicit scope disposition in #876 keeping the tested script and
workflow contract as the authority. The disposition should identify the
protected profiles, where selection and aggregation live, and the accepted
maintenance obligation to test parity when those interfaces change. Record
which option Roy approves and the evidence that satisfies it before closing the
graph requirement.

### Offline shadow cases

For the implementation option, build fixtures from a pinned source revision.
Use real Git trees for exact endpoint comparisons and synthetic event payloads,
read-only API fixtures, and recorded report/commands or stubs for costly
workloads. On one side run the existing local entry points. On the other,
resolve the actual YAML step conditions, dependencies, inputs and
invocations, then compare both with the proposed graph's plan and result.
Record event, base/head/merge SHAs, trusted script revision, flags, expected
job and step outcomes, argument vectors, required check identities, artifact
slots and observed diagnostics. Exercise current fixture tests where available.
These are proposed acceptance cases for a future shadow run.

| Fixture | Local and workflow comparisons | Required result |
| --- | --- | --- |
| Draft and ready PR adding `docs/runbooks/ci-fast-path-canary-1989.md` | Run `scripts/ci:classify pull_request <base> <head>` and run the first-parent classifier with `docs-fast-only` against both endpoints. Resolve v1 Preflight and Build and Unit, then resolve the same change for a main-target `ci.yml` run. | Draft v1 runs Preflight only. Ready v1 reports both checks with evidence for the docs shortcut after the certificate and any required restore replay pass. Draft full CI fails its placeholder. Ready full CI is reduced and expects Classification and Quality success, qualification lane skips and a passing rollup. |
| Uncertain docs proof and linked input | Use an unavailable base, disagreeing endpoint decisions, a symlink or a change to the linked `docs/runbooks/cameraagent-silo-runtime.md`. Replay a bad certificate in hosted Preflight and a failed or timed-out restore proof in the ready-job selector. | Missing required certificate evidence fails Preflight. With Preflight successful, uncertain ready-job classification or restore proof selects the full v1 workload. The linked input retains Deployment.Cli.Tests. A missing or unclassifiable PR range fails closed to full qualification selection. |
| Component selection and exhaustive suite selection | Compare changes to `src/HVO.SkyMonitor.CameraAgent/Program.cs`, `src/HVO.SkyMonitor.Imaging/ImageLayout.cs`, `scripts/catalog/build-hyg-v44.sh` and `src/HVO.SkyMonitor.Deployment.Cli/InstallerProgram.cs`. Include a change to `.github/workflows/ci.yml`, a deleted path, and the allowlisted `tests/fixtures/catalog/SOURCE-v44.md` source note. | CameraAgent-only selects the CameraAgent lane. Shared claims all consumer lanes. Catalog recipe selects Catalog Reproducibility and the catalog suite. Delivery source selects Delivery and the installer suite. The workflow edit selects the complete plan and both suites. Deletion selects the complete plan with path-derived suite flags. The source note sets `catalog_recipe=true` in reduced mode and still skips Catalog Reproducibility. |
| Ready v1 filtered Unit and full push/group Unit | Feed both PR endpoints with `complete=false delivery=false deployment=false`, then set a dependent floor or change one flag. Compare the workflow args with local settings generation, Unit driver plan and `--cameraagent-shards` enforcement. Replay the same paths as a merge group and a direct push. | Filtered PR has 16 reports. The floor, selected change or uncertain input retains Deployment.Cli.Tests and 17 reports. Merge groups and full pushes have 17. Both current report inventories enforce the 27 v1 floors. A floor added by the fixture remains required. |
| Queue review and push reuse | Use single- and multi-entry Git fixtures, exact PR-head approvals, clean base advance and approved merge-only sync. Mutate the group ref, merge tree, status setter and status freshness, and include an unreadable API page. Compare `scripts/test:ci-queue-reviewed-head` with the workflow invocation. Replay push lookup with the correct SHA, a different SHA, failed or missing run and non-queue actor. | Only verified group trees with authorized current-head evidence pass the queue check. Only the queue-bot push with a valid exact-SHA group run records reuse. Other pushes execute the full workload. |
| Shard and coverage evidence | Use `scripts/test:development-v1-unit` and `scripts/test:coverage-development-v1` with duplicate/missing case IDs, foreign shard assemblies, missing or extra reports, malformed counters, wrong attachments and a per-file line or branch miss. Compare the v1 coverage workflow order and outputs. | Valid reports and exact expected TRX membership pass. Bad evidence or a floor miss fails the check and leaves diagnostics. Verify separate full-qualification slots and reject loss of a selected report there too. |
| Aggregate result mutations | Run `scripts/ci:require` with the workflow's full/reduced/component `PLAN` and `RESULTS` fixtures. Replace a selected success with failure, cancelled, missing or skipped. Replace an expected skip with success. Repeat with duplicate/unknown fields and invalid non-PR plan. | Good plans match every result. Every mutated plan or result is rejected with its diagnostic. Pair with wrong-SHA/run/attempt evidence at artifact boundaries and compare each existing producer/consumer's response. The rollup receives job results rather than artifact contents. |
| Release routes and draft integrity | Replay `scripts/test:release-scripts` with annotated versus lightweight and wrong-branch tags, an unfinished/failed v1 push, a missing environment approval rule, mismatched native OCI archive hash or draft bytes, invalid checksum or provenance and an installed-test failure. Resolve both release workflow DAGs and their permissions. | The final/beta/RC route calls full CI before native images, requires both installed tests and approval before publishing. The dev tag requires its green v1 push and ARM64 installed test. Rejected evidence cannot yield publication. Only a qualifying final release moves `latest`. |

[Classification fixtures](../../scripts/test:ci-classification)
· [Workflow and queue contract](../../scripts/test:development-v1-ci)
· [Reviewed-head fixtures](../../scripts/test:ci-queue-reviewed-head)
· [Unit shard fixtures](../../scripts/test:development-v1-unit)
· [Coverage fixtures](../../scripts/test:coverage-development-v1)
· [Release fixtures](../../scripts/test:release-scripts)

### Cutover and rollback criteria

1. **Shadow.** Record the reviewed baseline and graph schema revision. Compare
   local and YAML-derived selections, expected success/skip results, producer
   identity and proof-slot membership for the fixtures above. Require agreement
   on all supported routes and the intended fail-closed outcome for every
   negative. Record differences, their owners and any explicitly approved
   behavior change. Keep live workflow results authoritative through shadow.
2. **Cutover.** After Roy approves the staged work, start with local graph
   consumption and compare protected shadow results on the same candidate
   revisions. Before switching authority, require same-input selection and
   evidence, successful exercised branch and tag routes, deliberate failure
   evidence, and measured controlling-path, runner wait, wall time, RSS and
   artifact costs within the applicable budgets. Preserve required names,
   trusted revisions, approval boundaries, coverage floors, and diagnostics.
   Switch selection and aggregation together for each protected profile and
   leave one authoritative result producer per check. For the reviewed-head
   caller, roll out a compatible trusted-base script before changing its
   workflow interface and let old groups drain.
3. **Rollback.** Treat drift in selections, check names, trust or permissions,
   lost or wrongly accepted evidence, or a budget regression as a stop for the
   affected profile. Return its local and protected callers to the last
   reviewed script/workflow contract, preserving the existing required
   contexts. Retain both plans and failing evidence, and re-run the affected
   checks on the exact candidate before resuming queue or publication. Test
   that recovery in shadow with an injected mismatch. This rollback concerns
   CI authority. Installed CameraAgent recovery follows the new-layout
   contract.

[Migration plan](ci-deployment-target-architecture.md#4-migration-plan)
· [Trusted queue caller contract](../development-v1.md#diff-bound-review-approval)
· [State contract baseline](../hvo-install-contract.md#cameraagent-state-contract-baseline)

## Open closure gates

1. **Roy's graph disposition.** Record either acceptance of the implemented
   graph with shadow, cutover and rollback evidence, or the explicit scope
   disposition retaining the live script and workflow contract.
   [#876 remaining work](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/876)
2. **Wave 4 exact-release qualification and dependent canary.** #1974 must
   retain installed `0.10.0-beta.1` evidence for independent amd64 and ARM64
   operation with verified release/installer/image/catalog identities, local
   and archive-enabled capture and restore, capacity and pressure, one-writer
   restart, approved physical power-loss and replacement-host recovery, and
   scoped cleanup. Record the measured limits and adoption decision. #1975
   then needs the exact-release disposable rehearsal and authorized fresh-install
   canary with the prior writer fenced through restart, admission held until
   readiness, observed new capture/history, exact-version restore and verified
   backup. Its prerequisites include #1974, #2126 and #2176. Local-build smoke,
   harness fixtures and release install logs are preparatory evidence. The
   exact-release campaign and canary are open.
   [#1974 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1974)
   · [#1975 acceptance](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1975)
   · [Power-loss qualification #2126](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2126)
   · [Clean-release installer #2176](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2176)
