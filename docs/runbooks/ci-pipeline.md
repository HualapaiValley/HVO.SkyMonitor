# CI Pipeline Runbook

## CI tiers

| Tier | When it runs | Evidence |
| --- | --- | --- |
| Development v1 gate | PRs, merge groups and pushes on `development/v1` | Preflight, one Release build and the Docker-disabled Unit workload with canonical per-file floors. Ready PRs can use the documented docs-only fast path or Distribution-only Unit pilot. |
| Development v1 PR advisory | Matching paths on PRs targeting `development/v1`, including draft opens | Installer, catalog or full Unit and Integration shard evidence on clean hosted runners. |
| Development v1 nightly advisory | `0 7 * * *` UTC on the default branch and manual dispatch on `development/v1` | Full promotion job graph, production catalog bundle and merged Coverage. Pi 5 Performance runs in parallel on its own ARM64 runner. |
| Promotion and release qualification | `main` and `release/**` PRs and pushes, the Release fallback workflow call, and explicit full CI dispatch | The existing `ci.yml` classifier and `Required CI` gate. Whole-repository ShellCheck runs in Quality and exhaustive category discovery runs in Build. |

See the [development v1 gate and review policy](../development-v1.md).

### Development v1 advisory qualification

The **Development v1 Advisory** workflow uses the existing `ci.yml` job graph.
For a PR it selects the union of the affected families. GitHub applies its
native PR path filter before starting the workflow, and `scripts/ci:advisory-paths`
then classifies the complete merge-base-to-head diff, including deletions and
both sides of renames. GitHub evaluates at most 300 changed files for the initial
trigger, so use the nightly result as a backstop for large changes.

| Family | PR paths | Workload |
| --- | --- | --- |
| Installer | `src/HVO.SkyMonitor.Deployment.*` projects, `scripts/test:deployment-installer*`, `scripts/test:release-install`, `deploy/**`, `docker/**` | Deployment Contracts with the production catalog dependency, lifecycle checks and the exhaustive disposable installer suite. |
| Catalog | `scripts/catalog/**`, `src/HVO.SkyMonitor.Catalog*` projects | Catalog Contracts and the HYG 4.4, OpenNGC and fixture reproducibility regressions. |
| CI definitions | `ci.yml`, `release.yml`, `prerelease.yml` in `.github/workflows`, `scripts/ci:full-unit`, `scripts/ci:classify`, `scripts/ci/*.json`, `tests/unit-test-projects.json`, `scripts/ci:development-v1-unit` | All Unit and Integration shards, the Architecture and Publish shard, the production catalog dependency, and both evidence assemblers. |

At 07:00 UTC (11 PM PST, midnight PDT), the same workflow runs the complete
qualification plan on `development/v1`. To start it manually, select
**Development v1 Advisory** and the `development/v1` ref. The nightly group
keeps its running attempt and is independent of push and PR groups. Advisory
PR runs supersede older advisory attempts for the same PR. There is one x64
qualification workflow in that schedule slot. Pi 5 Performance uses its
separate ARM64 pool.

Open **Advisory Summary** on the run before promotion at 09:00 UTC (1 AM PST).
It identifies the event, ref, SHA and run attempt, lists failed or cancelled
jobs by job ID or matrix family, and fails when any such result is present.
Open the named matrix family to find the affected shard and its evidence.
For an entirely cancelled run, use the Actions run status if the summary job
could not start. Advisory check names are prefixed with **Advisory Qualification**
and are outside the required contexts. Triage takes place in Actions without
automated issue or PR comments.

## Development v1 reviewed diff

The `Merge queue reviewed head` workflow publishes the `hvo/reviewed-head`
check on queue groups. It verifies the review fingerprint and clean merges
using the protected branch checkout. The Ubuntu 24.04 hosted runner
[image 20261122.23.1](https://github.com/actions/runner-images/blob/ubuntu24/20261122.23/images/ubuntu/Ubuntu2404-Readme.md)
includes Git 2.56.1. The verifier reports the runtime Git version and requires
Git 2.43 or newer for `merge-tree --write-tree` with `--attr-source`.

```bash
./scripts/test:ci-queue-reviewed-head
```

The suite uses isolated real Git repositories and simulated GitHub API pages.
It checks the transition from exact-SHA statuses, base advances and clean
syncs, and verifies rejection of changed files, conflicts, extra merge edits,
bad approvals and incomplete history. Development v1 Preflight runs the suite
through `scripts/test:development-v1-ci`, which also checks workflow identity,
triggers and permissions. See the
[queue runbook](development-v1-merge-queue.md#publish-review-approval) for
Kepler's publication commands.

## Development v1 Per-file Coverage

**Development v1 / Build and Unit** enforces the canonical risk-file line and
branch floors from `scripts/coverage/baseline.json`, using the same pinned
ReportGenerator merge and `scripts/coverage/Program.cs` evaluator as the local
canonical gate. V1 collects from the two active
supplemental Unit projects as well as the regular Unit projects. Integration
reports belong to full qualification. Preflight also runs
`scripts/coverage:policy`, which rejects weaker thresholds, wider tolerances, missing
risk-file floors, and unauthorized v1 exclusions. The recalibrated 0.10.0-beta.1
coverage floors apply the same comparison for `development/v1` and `main`.

The Docker-disabled Unit selection runs the [active CameraAgent and shared test projects](#active-test-selection).
`CameraAgent.Tests` runs in four concurrent test hosts with private Release
outputs because Coverlet instruments assemblies in place. One solution-filtered
invocation applies the Unit filter to every other test project in the solution.
The shard map groups class-level Area traits by measured runtime. The
`Capture.Processing` Area includes a serialized graph-operations class whose
runtime exceeded the target for a full shard. The map moves all data rows of six
named methods to shard 2 and leaves the remaining Area cases on shard 1.
VSTest must discover a mapped Area for each CameraAgent case and at least one
Unit case for each named method. The gate matches
each shard's TRX against its planned case IDs and rejects omissions, overlap,
and missing, extra, or malformed evidence. Existing platform and prerequisite skips
remain visible in the TRX. Per-shard wall and CPU measurements are retained in
the `timing/` directory.

On `development/v1` PRs that run the Unit workload, Build and Unit runs the
trusted first-parent copy of `scripts/ci:classify` against the PR head and the
checked-out merge tree. It passes `--skip-deployment-cli` only when both
endpoints report `complete=false`, `delivery=false`, and `deployment=false`
and no active canonical floor depends on `Deployment.Cli.Tests` (#2071).
Deployment, delivery, shared, and complete-matrix changes keep the project
selected. The same applies to linked build or test inputs such as
`hvo-dark.css`, CameraAgent sources, `Dockerfile`, sample and virtual configs,
and `docs/runbooks/cameraagent-silo-runtime.md`. The skip applies only to the
other-projects host, which disables `Deployment.Cli.Tests` through
`SkipDeploymentCliTests` in `Directory.Build.targets` and excludes it in the
VSTest filter. All CameraAgent shards still run.

Merge groups, full pushes, and PRs with any classification failure or endpoint
disagreement select `Deployment.Cli.Tests`. The coverage baseline check also
requires it whenever an active floor belongs to `HVO.SkyMonitor.Deployment.Cli`,
`HVO.SkyMonitor.Deployment.Contracts`, or `HVO.SkyMonitor.TerminalUi`. Settings
generation and the evaluator reject skip mode in those cases. All 27 current
canonical file floors apply to the full Unit profile, including every merge
group. The retained `hvo-development-v1-ci-v7` manifest records
`deploymentCliTestsIncluded`, `deploymentCliTestsReason`, and `distributionUnitOnly`.

The Distribution-only PR pilot runs the Release solution build followed by the
Docker-disabled Unit selection for `HVO.SkyMonitor.Deployment.Distribution.Tests`.
Only added or modified regular, non-executable C# sources directly in that test
project's directory qualify at both the PR head and merge tree under the base
classifier. Linked sources, the shared release fixture and all build, package,
shared library, test support, or CI changes stay on the full Unit profile.
The pilot retains its TRX and raw Cobertura report. The 91.8% line and 77.3%
branch aggregate floors belong to full qualification. The full v1 Unit workload
continues to use the existing per-file evaluator and floor values.

`scripts/coverage:development-v1 --settings [--skip-deployment-cli] OUTPUT` copies
`tests/coverage.runsettings`, derives its assembly Include filter from existing
canonical floor paths, and sets `SingleHit=true`. Floors measure whether each
line/branch was hit; repeated hit counts add no evidence and make hot Unit loops
more expensive. All other collector settings, including canonical test-assembly,
TestSupport, migration, build-output and attribute exclusions remain intact.
This avoids instrumenting host assemblies whose coverage is not measured by this
profile. The generated settings are retained with the raw reports.
`tests/unit-test-projects.json` lists 14 Unit projects. Four CameraAgent shard
reports replace that project's single report, so the full run supplies 17
reports. The path-filtered run omits `Deployment.Cli.Tests` and supplies 16.
The merge reads only GUID-directory originals in the fresh run root and
excludes TRX attachment copies.
Every input is parsed and checked before ReportGenerator runs: that tool can log
a malformed input, omit it and still exit zero. Raw records must occupy the
canonical `coverage/packages/package/classes/class` tree, with one class/method
line container and required method names. Merger-excluded `$` class names,
misplaced records and duplicate containers fail rather than supply completeness.
Class filenames must be plain paths beneath this checkout's `src/`, or genuine
assembly-relative/project-root names; out-of-tree paths and `./`, `//`, `../` or
backslash aliases fail. Each raw report must contain one `sources` container with
roots equal to this checkout's `src/` or `src/<package>/` (an empty source list
is valid only for a classless report); a rewritten
root fails before merging, including on the last parsed report. Unexpected executable sources outside the Release PDB
inventory also fail. After merging, the wrapper requires a successful verbose
parse receipt for every expected input and rejects logged read errors even if
the tool exits zero. This detects a missing parse receipt or logged read error for a redundant contributor; receipts alone do not prove its hits survived merging. Legitimate
classless reports from projects with no included assemblies are accepted. Each report must match its
TRX attachment and project, the included assemblies present in that project's
Release output, and every executable source file in those assemblies' portable
PDBs, plus every ordinary compiled class in each executable source. Portable
PDBs must match their DLL debug identifiers, and excluded method source sections
also exclude nested generated code. PDB checks independently require ordinary
and unambiguous async/iterator statement spans, including continuation lines.

All 27 floored files additionally have a reviewed line and branch inventory in
`scripts/coverage/development-v1-lines.json`. It binds each source SHA-256, the
pinned SDK/collector versions and canonical settings hash to the exact line set
emitted by genuine complete Unit collection, plus each emitted line's branch
denominator and condition IDs. Branch markers and count syntax must also be
accepted by the pinned merger; whitespace markers or unparseable count suffixes
fail before merging. Both class-level **and method-level** line sets
and per-line branch structure must match in every contributing report. Removing
a line, rewriting a measured branch line as `branch=false`, shrinking its branch
total, deleting a condition or omitting its branch marker fails even when both
representations, TRX copies and declared counts are changed consistently.
The reviewed inventory permits genuinely branchless lines and collector-omitted
points, including generated or overlapping lines that PDB checks cannot require
universally. The final evaluator independently compares its actual per-file
line set and per-line branch totals against the same pin after ReportGenerator
normalization and grouping. Missing lines, added padding and branch loss/additions
fail even if raw records passed validation. The pin defines the evaluated
denominator; runtime input cannot enlarge or shrink it. Hit/covered values remain
collector assertions, and no file floor or percentage changes.

Method records contribute to the pinned ReportGenerator merge: it can restore a
class-level line from a surviving method record. They are structurally validated
before merging, and both representations must be complete independently. The
shared evaluator measures the resulting merged class-level lines. Report-level
`lines-valid` is also checked for consistency; it is not the independent source
of completeness. Non-floored sources retain PDB source/ordinary-class checks.
Root `branches-valid` can include branches not mapped to emitted lines in genuine
Coverlet output, so it is not equated with their sum. Per-line branch denominators
and condition identities come from the independent pin. Hit counts and covered
branch values remain trusted collector assertions, not authenticated or
reconstructed from IL; copied TRX attachment hashes bind identity only.

A source, active floor, SDK, collector or settings change that invalidates the
pinned inventory fails with a regeneration remedy. After reviewing a fresh,
complete genuine Unit collection, explicitly regenerate and review the artifact.
The generator expects the unsharded full inventory with one report and TRX per
project. Use a restored Release build to collect that inventory after a stale
pin is found in either the sharded or the path-filtered gate.

```bash
(
set -euo pipefail
unsharded_results="$(mktemp -d /tmp/hvo-v1-unsharded.XXXXXXXX)"
coverage_tmp="$(mktemp -d /tmp/cf.XXXXXX)"
export TMPDIR="$coverage_tmp" MSBUILDDISABLENODEREUSE=1
trap 'python3 -c "import shutil, sys; shutil.rmtree(sys.argv[1], ignore_errors=True)" "$coverage_tmp"' EXIT
./scripts/coverage:development-v1 --settings "$unsharded_results/coverage.runsettings"
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock \
  flock --close /tmp/hvo-heavy-gate.lock dotnet test HVO.SkyMonitor.v9.slnx \
    --no-build --configuration Release -p:SkipDeploymentCliTests=false \
    --filter 'TestCategory=Unit&TestCategory!=Performance' \
    --settings "$unsharded_results/coverage.runsettings" \
    --collect:"XPlat Code Coverage" --results-directory "$unsharded_results" --logger trx
./scripts/coverage:line-inventory "$unsharded_results" scripts/coverage/development-v1-lines.json
git diff -- scripts/coverage/development-v1-lines.json
)
```

This is a maintenance command, never a CI step. CI must not regenerate its
expected inventory from inputs it is about to validate. The generator rejects
missing contributors and differing class/method or per-contributor line sets
or branch structure, including explicit branch markers; review must establish
genuine collection provenance and preserve all thresholds.
Keep generated settings and original reports with that evidence. Unsupported
collector exclusions/options and active `tools/` floors fail explicitly until the
inventory model supports them; ReleaseTool's catalog-dependent skip is unchanged.
Preflight runs the offline shard contract. The full workload verifies live
discovery, execution and coverage.

An enforced file missing from
the reports, present without executable line data, or declaring branches without
their counts **fails**. Explicitly branchless lines remain valid. Both evaluator
profiles reject missing/empty enforced-file data and missing declared branch
counts. TRX/build-inventory binding runs during v1's pre-merge validation.
Failure output names the path, observed line/branch percentages,
floors, and the remedy: restore collection or add tests, then rerun the gate.
For the default canonical profile, signed Int32 hit-count wrap from the pinned
ReportGenerator merger is treated as covered. V1's SingleHit inputs reject
negative counts. Malformed XML and missing/invalid fields fail in both profiles.

The following scope limits leave every numeric floor unchanged:

- Full-suite aggregate floors and additional/higher component file floors remain
  local/full-qualification checks, calibrated to their exact coverage slot sets.
  Shared coverage includes Astronomy Integration tests, and CameraAgent
  coverage includes its own Integration suites. Delivery uses Unit tests with
  the production catalog bundle provisioned. The v1 assembly coverage provides
  per-file evidence from the Docker-disabled Unit selection.
- ReleaseTool `Program.cs` remains local/full-qualification-only because v1 does
  not provision `HVO_PRODUCTION_CATALOG_BUNDLE` for its catalog-gated Unit tests.
  Its `developmentV1LocalOnlyReason` lives beside its unchanged 50% line/35%
  branch floors in the canonical baseline. Every v1 evaluation prints `SKIP`, the
  path, floors and prerequisite. The default canonical gate still enforces it.
  See the reproduced catalog-absent limitation in
  [catalog-f7-1188](../validation/catalog-f7-1188.md) and
  [issue-1644-candidate](../validation/issue-1644-candidate.md).
- Coverage skips absent sources named in `scripts/coverage/policy.json`. The
  policy also requires the surviving local file primitives to keep their original
  floors after their move to `HVO.SkyMonitor.LocalFiles`. Every other missing
  enforced file fails settings generation, the evaluator and coverage policy.
- Roy's [#1739 per-PR exception](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/1739#issuecomment-6734050237)
  is recorded in that PR's discussion, not a repository exception registry.
  `InstallerControlWorker`, `InstallerControlJournal` and
  `CameraAgentSystemUiService` have no canonical per-file floor; this gate adds
  none and creates no general 85% new-file rule or permanent waiver.

Reproduce the short profile with a private, short, owner-only `TMPDIR` (installer
Unix socket fixtures need the short path), and a fresh results directory:

```bash
(
set -euo pipefail
evidence_root="$(mktemp -d /tmp/hvo-coverage-evidence.XXXXXXXX)"
coverage_tmp="$(mktemp -d /tmp/cf.XXXXXX)"
chmod 700 "$evidence_root" "$coverage_tmp"
export evidence_root TMPDIR="$coverage_tmp"
export DOTNET_CLI_USE_MSBUILD_SERVER=0 MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false
trap 'python3 -c "import shutil, sys; shutil.rmtree(sys.argv[1], ignore_errors=True)" "$coverage_tmp"' EXIT
flock -o /tmp/hvo-heavy-gate.lock bash -euo pipefail <<'BASH'
dotnet tool restore
dotnet restore HVO.SkyMonitor.v9.slnx --disable-build-servers
dotnet build HVO.SkyMonitor.v9.slnx --no-restore --configuration Release --disable-build-servers -p:UseSharedCompilation=false -warnaserror
./scripts/coverage:development-v1 --settings "$evidence_root/coverage.runsettings"
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock \
  ./scripts/ci:development-v1-unit "$evidence_root"
./scripts/test:coverage-development-v1
./scripts/coverage:development-v1 --cameraagent-shards "$evidence_root/unit" "$evidence_root/coverage"
BASH
printf 'Retained coverage evidence: %s\n' "$evidence_root"
)
```

`scripts/test:coverage-development-v1` runs behavioral tests against the actual
evaluator and complete merge wrapper, including line/branch violations,
missing branch counters, malformed reports, moved sources, missing/empty data,
and the catalog-dependent path under both profiles. The workflow contract's mutation
controls protect collection, enforcement, evidence, and existing PR/merge-group
triggers. Coverage shares the existing 1080-second workload deadline and appears
as a fourth timed stage in the `hvo-development-v1-ci-v7` evidence manifest;
failed runs retain generated settings, raw/merged XML, report paths and timings.
A coverage failure in the full workload fails Build and Unit on ready PRs,
v1 pushes and `merge_group/checks_requested`. Drafts run hosted planning, selected companion jobs and Preflight.
Verified queue-generated pushes link to the coverage evidence from the successful
merge-group run for their SHA. See [post-merge push validation](#development-v1-post-merge-pushes).

Earlier independent review measured about 44.5 seconds added to Unit collection
with SingleHit, with peak RSS increasing from about 0.8 GB to 2.6 GB and artifacts
growing about 18 MB. More recent local build/Unit/coverage totals were about
628 seconds on 6ac31137 and 662 seconds on its local target merge: above the
600-second target, within the 1080-second workload deadline. The coverage stage
took about 48–51 seconds, including about 38 seconds of regression self-tests
on every applicable event. These supersede the older 20.3-second stage sample.
The self-tests now reuse their already compiled private fixture helper for fault
cases, while still executing the wrapper, validation and pinned merger; the
positive build path and full Unit coverage merge remain uncached. Candidate
handoff evidence records current timings. Separate host samples are not a
controlled incremental comparison and establish no coverage speedup. Observe
hosted timing and memory alongside the existing workload budget.

Read-only hosted evidence for run [42920048484](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/42920048484)
records restore 10 s, build 382 s, Unit 550 s and coverage 50 s: 992 s of the
1,080 s workload budget, leaving 88 s before checkout/setup overhead. This
contended sample is distinct from the local totals above. The 1,080 s budget,
22-minute hard timeout and unconditional coverage regressions are retained;
Roy selected additional self-hosted capacity in t421s2656. Atlas delivered the
initial 8-vCPU pair on 2026-11-12. The full Build and Unit workload selects
`[self-hosted, linux, x64, hvo-skymonitor-build]`. The
[runner capacity runbook](ci-runner-capacity.md#build-and-unit-allocation) records
the current label observation and the runner-side rollback reference.
A later [run 43086895061, attempt 1](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/43086895061/attempts/1)
reached exit 124 during Unit: restore 4 s, build 212 s and Unit 862 s by step
timestamps; coverage never started. This demonstrates workload-budget pressure
outside the coverage self-tests, so making those tests conditional cannot by
itself prevent that timeout. Refs #1747.

In ten consecutive completed `merge_group` runs from November 24–25, 2026 UTC,
seven passed Build and Unit with 41–317 s to spare. This uses GitHub job step
timestamps from the start of `Record workload start` to the end of coverage
and includes checkout and SDK setup. The slowest pass used 1,039 s and the fastest
used 763 s. The three failures reached exit 124, as recorded in the uploaded
timing files. [Sample start](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45460866965)
· [Sample end](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45519472722)
· [Slowest pass](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45506691952)
· [Fastest pass](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45497771619)

| Runner | Stage that reached the deadline | Evidence |
| --- | --- | --- |
| `gh-runner-05` | Coverage | [45460866965](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45460866965) |
| `gh-runner-01` | Unit | [45502793559](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45502793559) |
| `gh-runner-01` | Unit | [45516304735](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45516304735) |

This is an operational sample across different commits and runners. Use the
`development-v1-<run-id>-<attempt>` artifact's `manifest.json` and `timing/*.time`
to identify the stage and exit status when a later run reaches the existing
deadline. Keep coverage regressions required for every full workload.
See the [December 1 workload observation](ci-runner-capacity.md#hosted-workload-observation-2026-12-01-utc)
for timings with four CameraAgent shards.

## Development v1 documentation fast path

A ready PR still runs the required Build and Unit job after successful hosted Preflight. Its full-history checkout verifies the merge parents and runs the first parent's `scripts/ci:classify` against both the PR head and checked-out merge tree. Both endpoints must pass the base-controlled source inventory audit. For SDK or package restore inputs, the job also requires a successful proof against the [reviewed restore-import certificate](development-v1-restore-imports.md). A missing result, mismatch or failed proof selects full validation. The artifact retains the exact path list, decision, reason and Preflight dependency. The narrow allowlist and exclusions are documented in [Development v1](../development-v1.md). Refs #1989 and #1995.

### Reproduce the documentation CI inventory

Use the [combined refresh procedure](development-v1-restore-imports.md#refresh-and-review) for any inventory change. With a current restore certificate, this read-only check reproduces the inventory from the committed tree and compares it byte for byte with the checked-out copy.

```bash
(
  set -o pipefail
  ./scripts/ci:classify --print-docs-inventory HEAD | cmp - scripts/ci:docs-inventory
)
```

The generator follows committed explicit MSBuild imports regardless of suffix. It rejects unknown imports, tracked symlinks and submodules, automatic user and response inputs, repository-root or docs-rooted projects, escaped paths, unsafe globs and references to eligible documentation. Review its output and the build-input diff together. Check that each import resolves to the intended committed file, all implicit inputs are accounted for, and eligible documentation remains outside the build and test inputs. Hosted Preflight and full `CI / Quality` run the SDK-free `./scripts/ci:classify --check-docs-inventory HEAD` mandatory failing gate (validating file modes, audit rules, inventory bytes, certificate schema, `sourceSha256`, the committed `global.json` SDK pin, and the committed restored project set), while full-mode `CI / Quality` also runs `./scripts/test:ci-docs-restore-import` and SDK-backed real replay `./scripts/ci:classify --verify-docs-restore HEAD` under the pinned `.NET` SDK (`Run SDK-dependent contract checks`). A failed audit or stale certificate still selects full validation in `Development v1 / Build and Unit` and never produces a skipped-green required result (Refs #1996).

## Development v1 post-merge pushes

Preflight runs its own controls on every `development/v1` push. For pushes
from `github-merge-queue[bot]`, Validation Plan uses a read-only Actions token
and a bounded, paginated lookup in `development-v1.yml`. Reuse requires a
completed successful `merge_group` run on the `development/v1` queue branch
for the exact push SHA. The attempt-specific jobs response must contain one
completed success each for Wave 4 Contracts, Secret History, Secret Scan
Contract, Release Scripts, Preflight, and Build and Unit on that SHA and attempt.
A missing or malformed response, failed or skipped job, read error, or direct
push selects all four suites and the full Build and Unit workload. Merge groups
always execute those suites and the full workload.

With a match, the same Build and Unit job runs on `ubuntu-24.04` and records
the successful queue run in its summary and `mergeGroupRunUrl` manifest
field. It uploads `development-v1-<run-id>-<attempt>` with the decision and
proof link. The linked queue run contains the restore, build, Unit TRX,
coverage and timing evidence. Promotion still uses a successful push workflow
run. The integration prerelease still requires that run and both named jobs
to succeed. The self-hosted runner capacity report counts full workload jobs
and excludes the hosted proof job. Refs #2060 and #2401.

### D1 timing baseline

The post-Item-C `./scripts/test:release-scripts` run at
`f5465a4998aa0e72bbaafe6dc44bf79ab863953f` completed locally in **73.07 s**
wall time with exit 0 (GNU time, Linux x64). GitHub Actions runs created on
December 6, 2026 UTC through that base supply the pre-D1 sample. Each value
uses nearest-rank p90.

| Metric | Measurement | Sample | Before D1 |
| --- | --- | ---: | ---: |
| PR run time | First Development v1 job start to successful Build and Unit completion | 11 successful ready runs | 19m 36s |
| PR initial runner wait | Workflow creation to first job start | Same 11 runs | 14s |
| Merge-queue wait | GitHub enqueue event to merge-group workflow creation | 9 merged entries with successful runs | 19s |
| Merge-queue residence | GitHub enqueue event to merge | Same 9 entries | 22m 40s |

The sample includes repeated attempts as separate workflow runs when GitHub
created distinct run IDs. It excludes cancelled runs and drafts that had no
successful Build and Unit. PR run time includes gaps between jobs after the
first runner starts. The queue sample uses each merged entry's enqueue time
for its successful merge-group run. Compare after D1 merges using Actions
attempt job timestamps and GitHub PR queue events, retaining the run IDs,
conclusions and runner labels. Report the same metrics for the first 11
successful ready runs and nine merged entries, then track scoped, full, and
docs-fast PRs separately when samples permit. The baseline contains no
post-D1 measurements. [Latest sampled PR run](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/47693821104) · [Latest sampled merge-group run](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/47695647396)

## Workflow concurrency

The heavy PR workflows cancel superseded runs for the same PR number. Their
groups are scoped by workflow and event. Development v1 queue runs use a
unique `github.run_id` and disable in-progress cancellation. A unique group
also prevents GitHub from replacing a pending queue run. The separate
reviewed-head workflow uses no concurrency group. Its runs can proceed
independently. Refs #2060.

Seven consecutive successful queue-generated pushes on November 24–25, 2026 UTC
reused exact-SHA merge-group validation on GitHub-hosted runners. The three
immediately preceding pre-reuse pushes (`45416424061`, `45428390080`, and
`45445955706`) were cancelled manually during Preflight before merge-group reuse
reached `development/v1`, rather than by the concurrency group. Separately, the
push concurrency group still cancels older superseded runs on `development/v1`,
and a push that needs full validation competes for the build pool until
superseded or completed. [First sampled push](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45416424061)
· [Last sampled push](https://github.com/HualapaiValley/HVO.SkyMonitor/actions/runs/45522117380)

| Workflow | Triggers | Concurrency |
| --- | --- | --- |
| `agentcontrol.yml` | Dispatch, with an optional PR input | Group by PR input or identity operation. Keep running work. |
| `cameraagent-arm64.yml` | `main` push, schedule, manual and repository dispatch | One advisory group. Keep running work. |
| `cameraagent-soak.yml` | Dispatch | One soak group. Keep running work. |
| `ci-v2-baseline.yml` | Dispatch | No group. |
| `ci.yml` | `main` and `release/**` PRs and pushes, call, dispatch | Group by workflow, event and PR number or ref. Cancel superseded runs. The queue guard uses run ID and disables cancellation if a queue trigger is added. |
| `development-v1-advisory.yml` | `development/v1` PRs with matching paths, nightly schedule, dispatch | Separate advisory groups for each PR and the nightly. Cancel superseded advisory PR runs only. |
| `development-v1.yml` | `development/v1` PRs, pushes and merge groups | Cancel superseded PR runs by PR number and pushes by ref in separate groups. Each merge-group run has its own non-cancelling group. |
| `merge-queue-reviewed-head.yml` | `development/v1` merge groups | No workflow or job group. |
| `performance-pi5.yml` | Nightly schedule, dispatch on `development/v1` | Separate Pi 5 group by ref. Cancel superseded runs. |
| `prerelease.yml` | Integration prerelease tags | Group by tag ref. Keep running work. |
| `promote-main.yml` | Schedule, dispatch | One promotion group. Keep running work. |
| `release-image.yml` | Reusable workflow called by release and prerelease | No group of its own. |
| `release.yml` | Final and release-candidate tags | Group by tag ref. Publish and Latest Image share a release-wide group. Keep running work. |
| `stellarium.yml` | Schedule, dispatch | One oracle group. Keep running work. |

## Development v1 Preflight Budget

**Development v1 / Preflight** has a six-minute (360-second) job timeout for
all events (Refs #1747). This supersedes the four-minute PR budget from #1365
and retains the six-minute push/queue budget. PR #1811 run 43293828104,
attempt 3, exceeded the four-minute cap: CI control contracts took 118 seconds,
the secret-scanner contract took 86 seconds, and release-script tests were
cancelled after 18 seconds. Six minutes gives that combined workload another
120 seconds to finish with margin. All required checks and selection rules
remain unchanged.

## Promotion ancestry prerequisite

Before **every** promotion from `development/v1` to `main` becomes ready, including promotions without release
tags, follow [Before every promotion](releases.md#before-every-promotion). A merge-commit promotion leaves a commit
on `main` that development lacks. The workflow's behind-check tolerates verified promotion merges, but that does
not satisfy `main`'s strict up-to-date protection; `Required CI` and branch protection stay unchanged.

The operator/coordinator opens the sync PR with authenticated Git/`gh`, proves its normal merge tree equals the
**pre-sync development tree**, and takes it through review, both Development v1 required checks, and a merge-commit
merge. A conflict or changed tree stops the sync. Workflow `GITHUB_TOKEN` pushes do not start downstream push CI,
and PR workflow runs may require approval; the operator step avoids relying on that token or adding secrets or
permissions. Wait for the green Development v1 **push run on the merged development head**, then verify ancestry:

<!-- promotion-sync-ready -->
```bash
(
  set -euo pipefail
  git fetch origin main development/v1
  git merge-base --is-ancestor origin/main origin/development/v1 || {
    echo "Keep the promotion draft: sync main into development/v1 first." >&2
    exit 1
  }
  git rev-parse origin/main origin/development/v1
)
```
<!-- /promotion-sync-ready -->

Record these source/target SHAs and the sync tree proof with the promotion's updated-source review. If `main` was
already an ancestor, record the no-sync result instead. Mark the promotion ready only after this prerequisite;
then full `ci.yml` qualification supplies `Required CI` on the reviewed head. Recheck when either branch moves.
A green sync PR is integration evidence and does not replace promotion qualification.

## Required Checks

| Check | Enforced behavior |
| --- | --- |
| **Change Classification** | Fail-closed selection of the full matrix for pushes and behavior-affecting pull requests or reduced mode for explicitly allowlisted documentation/developer-environment pull requests. |
| **Catalog Contracts** | Full-mode hosted build and smoke validation of the exact HYG 4.4 production catalog contracts, retained as a one-day workflow artifact, followed by the offline HYG 4.4 reproducibility regression on the input that build fetched and verified (see [Catalog Reproducibility](#catalog-reproducibility)). Skipped in classified reduced mode. |
| **Catalog Reproducibility** | Full-mode hosted rebuild of the two catalog test fixtures and of the approved HYG 4.4 and OpenNGC catalogs from their pinned, verified inputs, under both SQLite `secure_delete` connection defaults. Runs when the classifier's `catalog_recipe` output selects it. Other plans require a `skipped` result. |
| **Quality** | The full-history [secret scan](#secret-scan), workflow lint, syntax and documentation audits, the Unit-selection completeness control, lightweight environment/classification contracts, and Compose validation run in every selected Quality job. The classifier selects the [Wave 4 offline contract tests](#wave-4-offline-contract-tests) for affected inputs. Full mode also enforces formatting, package vulnerability and deprecation policy, and pinned .NET tools. The 45-minute qualification job budget covers formatting, the control contracts, and the package audit. |
| **Deployment Contracts** | The installer qualification checks and Silo qualifier containment fixture run whenever the classifier selects deployment. The classifier also selects the exhaustive catalog and disposable offline installer suites for affected paths. Pushes, merge groups and manual full qualification run both suites. |
| **Build** | Warning-clean solution Debug and Release builds plus complete, disjoint behavioral category discovery. The discovery audit checks Unit project membership against `tests/unit-test-projects.json` across the solution, including for component plans. Skipped only in classified reduced mode. |
| **Unit Tests** | Unit cases in the active assemblies with an intentionally invalid Docker endpoint. Two [supplemental Unit selections](#supplemental-unit-selections) write TRX only. The complete plan runs nine parallel Unit shards with 45-minute job budgets. The stable Unit Tests check requires every shard and Architecture & Publish to succeed, verifies their evidence including `architecture-unit-evidence`, and publishes the aggregate artifact. Component plans run the selections in their active lanes. |
| **Integration Tests** | The complete plan runs eight parallel Integration shards with 35-minute job budgets. The stable Integration Tests check requires every shard and publishes their verified aggregate. Architecture & Publish runs the repository graph, provider-boundary and publish cases. |
| **Architecture & Publish** | Supplies `architecture-unit-evidence` to Unit Tests with the architecture Unit case plan and TRX, including the host `Dockerfile` and CameraAgent event-ID uniqueness contracts. Runs the Integration-category repository graph, provider-boundary, MSBuild and publish cases. Retains SHA-256 publish manifests for CameraAgent and for ReplayRunner and the installer on Linux x64 and ARM64. Runs for every full-mode head. |
| **CameraAgent Migrations** | Exactly one canonical initial migration source for CameraAgent Identity plus zero pending CameraAgent EF model changes, built from the CameraAgent project root. Runs for every full-mode head. |
| **Coverage Policy** | Validates every aggregate and component baseline and enforces coverage non-regression against the merge target. Runs for every full-mode head. |
| **Shared Libraries** | Component lane. Project-root restore and build of the shared test projects, the shared Unit and Integration selections, and the shared component coverage baseline over eight slots. |
| **CameraAgent Component** | Component lane. Project-root restore/build of the CameraAgent host, runner, and test project roots, the CameraAgent Unit and Integration selections, CameraAgent and `linux-x64` ReplayRunner publishes with checksum manifests and an opposite-host assembly check, and the CameraAgent component coverage baseline over 5 slots. |
| **Delivery Component** | Component lane. Project-root restore/build of the deployment CLI project root and the deployment CLI/distribution test roots, which also build the deployment contracts and release-tool projects they reference, against the exact production catalog contract; a `linux-x64` installer publish with a checksum manifest; and the delivery component coverage baseline over 2 slots. |
| **Coverage** | Merges exact source paths and branches across the complete solution plan and enforces the aggregate baseline and risk-file floors. The Coverlet 10.0.1 baseline is 91.8000% line and 77.3000% branch coverage. Component plans enforce their own baselines inside their lanes. |
| **Required CI** | Validates the classifier plan and checks each job result on the current head. A missing, unexpected, or mismatched result fails the check. |

Each test invocation owns a category/project-specific result directory and TRX name. Coverage requires exactly one report from each configured slot to detect missing or overwritten evidence.

Change Classification, Catalog Contracts, Catalog Reproducibility, Quality,
Coverage Policy, Unit shards, Unit Tests, the Integration Tests aggregate,
Advisory Summary, and Required CI run on pinned `ubuntu-24.04` hosted runners.
Deployment Contracts, Integration shards, and Architecture & Publish also run on
hosted `ubuntu-24.04` runners for PR advisory runs. For promotion, release, and
nightly qualification, those jobs use the self-hosted `hvo-qualification` pool.
Build, CameraAgent Migrations, active component lanes, Coverage, and Coverage
Badges also use that pool. Two x64 runners stay outside the pool so ready
`development/v1` checks can run independently of qualification fan-out. See the
[CI runner capacity runbook](ci-runner-capacity.md). Quality performs .NET setup,
restore, formatting, and package audit only for full-mode changes.

## Release Script Tests

`scripts/test:release-scripts` proves the integration pre-release scripts with fake `gh`, `skopeo`, `docker` and
`dotnet` commands ([prereleases.md](prereleases.md), #1309). Its fake `gh` answers as `gh api --include` prints, and
can fail after a complete-looking 200, so the tests prove every GitHub read (`scripts/lib/github-api.sh`) refuses a
transport failure, a 404 that is not GitHub's, and an empty, repeated or malformed body, before and after publishing.
It also runs `scripts/test:lib-github-api-releases` with Python 3.11 or newer to test the release libraries offline.
The offline `tests/scripts/test_release_main_ci.py` suite exercises tagged-release CI reuse and fallback against
fixture API responses and checks the job inventory and Release dependencies against their workflow YAML.
It then runs `scripts/test:install-sh`, which pipes the release's `install.sh` into bash as `curl ... | bash` does,
with fake commands (`tests/fixtures/install-sh/`), and proves its checks, `--check`, `--from DIR`, the online
download of the release's small files, the verification of each file, the catalog, the exit codes and the hand-over ([deployment-installer.md](deployment-installer.md#installsh), #1311). Its tests run in
parallel. It always runs in Full Quality. **Development v1 / Release Scripts**
runs alongside the other hosted suites. The trusted PR classification omits it
only when both endpoints successfully report `release_scripts=false`. On a PR that output is `true` when the change touches `scripts/release:assets`,
`scripts/release:check-image-labels`, `scripts/release:push-image`, `scripts/release:prerelease-gate`,
`scripts/release:prerelease-check`, `scripts/release:publish-prerelease`, the final-release scripts
(`scripts/release:version`, `scripts/release:notes`, `scripts/release:changelog`,
`scripts/release:gate`, `scripts/release:find-main-ci`, `scripts/release:check-environment`,
`scripts/release:publish` and `scripts/release:tag-latest`, #1310), `scripts/test:release-install`,
`scripts/test:release-scripts`, `scripts/test:lib-github-api-releases`, `tests/scripts/test_lib_github_api_releases.py`,
the CameraAgent image reproducibility tests, the libraries those scripts source (`scripts/lib/deployment-installer-qualification.sh`,
`scripts/lib/github-api.sh` and `scripts/lib/releases.sh`), `src/HVO.SkyMonitor.Deployment.Cli/install.sh`,
`scripts/test:install-sh`, anything under `tests/fixtures/install-sh/`, `.github/workflows/prerelease.yml`,
`.github/workflows/release.yml`, `.github/workflows/ci.yml`, `scripts/ci/release-main-ci-jobs.json`,
`tests/scripts/test_release_main_ci.py`, the product version (`Directory.Build.props`), anything under
`tools/HVO.SkyMonitor.Deployment.ReleaseTool/`, or the wiring that runs it (`.github/workflows/development-v1.yml`,
`scripts/ci:classify`). Deleting one of those paths selects it too. Merge groups, unverified pushes, missing commits, empty ranges, failed or
malformed diffs, missing or non-regular tree entries, missing outputs and classifier-step failures all run it: only a
successful, explicit `false` skips it.

### Tagged release CI qualification

After admitting the tag, Release Gate looks for a successful, completed push run of `.github/workflows/ci.yml` on
`main` in the same repository for the admitted commit SHA. The lookup checks GitHub's attempt-specific job pages
against `scripts/ci/release-main-ci-jobs.json`. The inventory includes every required full-CI job, all Unit and
Integration shards, and the `Required CI` aggregator. It excludes the component lanes covered by the full matrix,
`Advisory Summary` and the ancillary `Coverage Badges`. Every required job must succeed in the same attempt
with valid UTC timestamps and `completed_at >= started_at >= run_started_at`. GitHub may assign a carried-over
job a new ID and the current attempt number on a partial rerun. Its earlier `started_at` disqualifies it.
The lookup re-reads the run and requires its metadata, including the attempt start time, to match.

Missing or unusable proof selects a fresh call to full `ci.yml` for the tagged commit. This includes partial reruns,
missing or unsuccessful required jobs, a changing attempt, invalid pages, API errors and timeouts. The Release Gate
log records the verified run ID, attempt and URL, or the reason it selected fallback. **Release / CI Qualification**
requires verified reuse with the fallback skipped, or a successful full fallback, before either native image can
build. Downstream jobs explicitly require each direct dependency to succeed so GitHub Actions can continue past
the skipped fallback on reuse. See the [Release runbook](releases.md#what-the-workflow-does) for where to check
this evidence in Actions.

## Wave 4 Offline Contract Tests

The seven `scripts/test:wave4-*` suites cover Silo evidence, release verification,
pinned development-commit evidence, evidence packaging, the restore campaign, plan-verifier parity, and adoption
reporting. `scripts/test:silo-power-loss-windows` checks the power-loss evidence
contract. Both workflows verify that the isolated, hash-pinned Python environment
can import `jsonschema` 4.26.0 before running any suite.

Development v1 runs the suites in the hosted **Wave 4 Contracts** job with a
five-minute budget, including on draft pull requests. Preflight checks the job result
with the other companions. Full qualification runs the same suites in **Quality**. For PRs,
`scripts/ci:classify` selects them for changes to Wave 4 tooling, qualification
documents and schemas, Silo power-loss tooling, or CI wiring. Merge groups, unverified pushes and manual full qualification always select the suites. A
successful classification with an explicit `wave4_contracts=false` omits them.

## Catalog Reproducibility

Two full-qualification jobs hold the approved catalog bytes to their recipes (Refs #1701, Refs #1773, Refs #1774). Neither
regression runs in the `development/v1` profile.

**Catalog Contracts** runs for every full-mode head. After it has built the HYG 4.4 contracts it runs
`scripts/catalog/test-hyg-v44-reproducibility.sh` on `build/hyg_v44.csv.gz`, the compressed input that build fetched
and verified, so the regression downloads nothing. It builds HYG 4.4 four more times, twice with the incoming SQLite
`secure_delete` connection default forced OFF and twice with it forced ON, and requires the approved database hash and
byte-identical bundle files each time. It runs before the contracts are uploaded.

**Catalog Reproducibility** is a separate job, so that the jobs waiting for the contracts artifact do not wait for it
and a failure in it is reported on its own. Its steps run in this order:

1. `scripts/catalog/test-sqlite-identity.sh`, the offline test of the identity line described below.
2. `scripts/catalog/test-fixture-reproducibility.sh`, which runs every `tests/fixtures/catalog/build-fixture*.sh`
   recipe with `secure_delete` forced OFF and then ON. Each recipe must pass its own `sha256sum --check` and rebuild the
   committed database byte for byte. The recipes run in a scratch copy of the fixture directory; the checkout is not
   written.
3. `scripts/catalog/fetch-hyg-v44-openngc-inputs.sh`, the only step that uses the network. It fetches the HYG 4.4
   compressed input from its pinned URL and OpenNGC at its pinned commit, and publishes them only after verifying them:
   the HYG input, `NGC.csv` and `addendum.csv` by length and SHA-256, and the outline directory by its exact set of 379
   regular files and the SHA-256 of each against the committed listing, which is itself checked by length and SHA-256.
   A mismatch fails the step and leaves no input directory behind.
4. `scripts/catalog/test-fetch-hyg-v44-openngc-inputs.sh`, which replays those verified bytes, damaged one way at a
   time, through stand-ins for `curl` and `git`, and requires the fetch to refuse each one and publish nothing.
5. `scripts/catalog/test-hyg-v44-reproducibility.sh` on the fetched inputs: four clean HYG 4.4 and OpenNGC builds, two
   per connection default, each passing the pinned validators and comparing byte for byte with the first.

The two offline steps come first, so an upstream outage cannot hide a fixture result.

The job runs when the plan is full mode and the classifier's `catalog_recipe` output is `true`. On a pull request that
output is `true` when the change adds, modifies, deletes or renames a path under `scripts/catalog/` or
`tests/fixtures/catalog/`, at any depth. Pushes to `main` and `release/**`, manual dispatches and the release
workflow's qualification call always select it, and so do missing commits, empty ranges, failed or malformed
diffs and missing or non-regular tree entries. A change limited to allowlisted documentation, including
`tests/fixtures/catalog/SOURCE-v44.md` or `tests/fixtures/catalog/SOURCE-v44-openngc.md`, stays in reduced mode.
`Required CI` requires `success` when a full-mode plan selects the job and `skipped` for other pull request plans.
It rejects a non-pull-request plan that omits the job.

### SQLite identity line

Every catalog builder (`build-hyg-v44.sh` and `build-hyg-v44-openngc.sh`) prints one line before
it fetches, verifies or builds anything, and before its version gate can reject the tool. The line comes from
`hyg_print_sqlite_identity` in `scripts/catalog/catalog-common.sh`:

```text
catalog sqlite3: path=/usr/bin/sqlite3 version="3.45.1 2024-01-30 16:01:20 e876e51a…alt1 (64-bit)" sha256=<64 hex digits> secure_delete=1
```

It names the resolved `sqlite3` executable, its `--version` line, the SHA-256 of that executable, and the
`PRAGMA secure_delete` value a new connection starts with. When `PATH` reaches the executable through a symbolic link,
as it does for the isolated CLI from `install-sqlite-3.45.1.sh`, the line also carries `via=` with the `PATH` entry. A
`sqlite3` that cannot be identified fails the build.

Because the builders print it, every job that builds a catalog records the tool in its log without wiring of its own:
Catalog Contracts, the ARM64 advisory's catalog job, and the release and pre-release asset builds, which reach
`build-hyg-v44.sh` through `scripts/release:assets`. Both callers send the builder's output to stderr, so the line
survives the `>/dev/null` on the Catalog Contracts build step. A runner-image change that replaces the CLI therefore
shows as a different line rather than having to be inferred.

Two limits apply when reading the line:

- The SHA-256 covers the `sqlite3` executable only. Ubuntu's CLI loads `libsqlite3.so.0`, so a change confined to
  that library shows in the version line's source ID and in the `secure_delete` value, not in the hash.
- The reproducibility regressions run the builders through a wrapper that forces the connection default. Their
  builder lines name the wrapper and the forced value. The HYG 4.4 and fixture regressions print the wrapped tool's
  own line first.

### Runtime

Catalog Contracts has a 10-minute timeout. Catalog Reproducibility has a
20-minute timeout.

## Secret Scan

`scripts/ci:secret-scan` scans the Git history for committed credentials with
[gitleaks](https://github.com/gitleaks/gitleaks) 8.30.1 and its default rules
(#1321). It runs in **Development v1 / Secret History** and in **Quality**.
Preflight requires the history scan on every PR, merge group and unverified
push. A verified queue-generated push reuses the exact SHA's scan.

Run the contract locally with `./scripts/test:ci-secret-scan`. It always runs in
Full Quality, on merge groups and on unverified v1 pushes. A PR runs the separate
**Development v1 / Secret Scan Contract** job unless both trusted classification
endpoints return `secret_scan_contract=false`. Its inputs include the scanner,
its contract test, `.gitleaks.toml`, any `*.gitattributes` or `*.gitleaksignore`,
the scanner workflows, and the classifier. Missing or invalid classifications
run the suite. A failed plan also fails the required Preflight check.

- **Scope.** Every commit reachable from the checked-out commit, which is the
  pull request's merge commit or the pushed head. It reads the lines each commit
  added, so a credential that a later commit deleted is still found.
  - A merge is read as the difference between Git's own re-merge of its two
    parents and the committed result (`git log --diff-merges=remerge`, Git 2.36
    or newer). Whatever a conflict resolution or any other change made in the
    merge added is scanned.
  - A type change, such as a symlink replaced by a regular file, is read like
    any added file. gitleaks does not read deleted or binary files.
  - A file that Git shows as a binary diff gives gitleaks no text, even when
    its new content is text: a binary file turned into text, even by deleting
    the NUL bytes around a line it already held, a binary conflict that a merge
    resolved as text, or a text file that `.gitattributes` marks as binary
    (`-diff`). When the new blob is text by Git's own rule (no NUL byte in its
    first 8000 bytes), the script scans its whole content, not only the lines
    its diff adds.
    - The script writes each such file as a creation diff, from a temporary
      index, under its own commit's header, and gitleaks reads that synthetic
      history in git mode through a stand-in `git`.
    - So each finding carries the real commit and the file's path, and the
      exceptions apply to it exactly as to any other finding. A finding
      reported twice, identical in every field, is counted once.
    - A file that `.gitattributes` marks as binary is therefore read in full at
      every commit that changes it.
  - For paths outside gitleaks' exclusions, a text line is covered when a
    reachable commit added it in a text diff or the script scanned its file in
    full. Binary content is not read. The pinned [gitleaks v8.30.1 default
    path allowlist](https://github.com/gitleaks/gitleaks/blob/v8.30.1/config/gitleaks.toml#L18-L46)
    also excludes these paths, even when their content is text:
    - Any path containing `gitleaks.toml`, including `.gitleaks.toml`.
    - Images (`bmp`, `gif`, `jpg`, `jpeg`, `png`, `svg`, `tif`, `tiff`) and
      fonts (`eot`, `otf`, `ttf`, `woff`, `woff2`), case-insensitively.
    - Document/binary extensions: `doc`, `docx`, `xls`, `xlsx`, `pdf`, `bin`,
      `socket`, `vsidx`, `v2`, `suo`, `wsuo`, `.dll`, `pdb`, `exe`, `gltf`
      (the linked regular expression is authoritative), case-insensitively.
    - Go `go.mod`, `go.sum`, `go.work`, `go.work.sum`, `vendor/modules.txt`,
      and vendor trees for `github.com`, `golang.org/x`, `google.golang.org`,
      `gopkg.in`, `istio.io`, `k8s.io`, and `sigs.k8s.io`.
    - Gradle/Maven wrappers (`gradlew`, `gradlew.bat`, `mvnw`, `mvnw.cmd`,
      `.mvn/wrapper/MavenWrapperDownloader.java`) and `gradle.lockfile`.
    - `node_modules`, `bower_components`, `deno.lock`, `npm-shrinkwrap.json`,
      `package-lock.json`, `pnpm-lock.yaml`, `yarn.lock`, `javascript.json`,
      and the allowlisted Angular, Bootstrap, jQuery/UI, Plotly and Swagger UI
      JavaScript bundles and maps.
    - `Pipfile.lock`, `poetry.lock`, Python environment/library and
      versioned `.dist-info` paths; Ruby `vendor/bundle`, `vendor/ruby`,
      and paths ending in `.gem`.
    - Paths containing `verification-metadata.xml` or `Database.refactorlog`,
      and a final `.git` path component.
  - A credential introduced only in an excluded path is not reported. A pure
    rename from an excluded path to an included path adds no lines, so it does
    not establish coverage of the unchanged content either. A rename with edits
    covers the added lines, not all unchanged lines. Reachable-commit and byte
    counts prove scan delivery, not detection coverage for excluded paths.
  - A merge of more than two parents is refused, because Git shows no diff for
    one.
  - Other branches in the clone are not scanned; their own pull requests scan
    them.
- **Pinning.** The script downloads the release archive for Linux x64 or ARM64
  or macOS ARM64 or x64, checks it against the SHA-256 pinned in the script, and
  checks `gitleaks version`. To update gitleaks, change `GITLEAKS_VERSION` and all
  four checksums from the release's checksums file, then rerun both commands
  below. `HVO_GITLEAKS_CACHE_DIR` keeps the archive between runs and is verified
  on every use. `HVO_GITLEAKS_BIN` names a binary for another platform; only its
  version is checked.
- **Completeness.** Both workflows check out the full history (`fetch-depth: 0`),
  and the script refuses a shallow clone.
  - Before the scan, the script lists every reachable commit from the same
    patches gitleaks reads. It counts the commits that added text, meaning a hunk
    in a file the commit does not delete; that is when gitleaks counts a commit.
  - The other commits added no text: empty commits, deletions, pure renames,
    mode changes, empty or binary files, and merges whose resolution added
    nothing. The result line reports them separately.
  - The scan fails if gitleaks reports a different number of commits or logs any
    error, so a partial, cut-short or empty scan cannot pass. A problem git
    reports while gitleaks reads the history, such as a malformed
    `.gitattributes` line, fails it too.
  - gitleaks scans whatever its `git log` writes and notes a failed or killed
    git only in its debug log, so a reader that stopped part way through a
    commit would still be counted. gitleaks therefore reads through a stand-in
    `git` that appends a completion record, signed with a nonce for this run,
    only after its whole output was written: the real `git log` must exit 0,
    and the files scanned in full are recorded commit by commit with their
    file and byte counts. A record that is missing or differs in any way fails
    the scan, and gitleaks must report reading every byte of the files scanned
    in full.
  - Configuration cannot hide content. `--root` shows the root commit under
    `log.showRoot=false`. The other `git log` options pin textconv and external
    diff drivers, the `a/` and `b/` prefixes, `diff.relative`, colour, rename
    detection, the diff algorithm and the commit header format, and
    `GIT_CONFIG_COUNT` pins `core.bigFileThreshold`, `core.quotePath` and
    `core.commitGraph=false`. Both override every configuration file, the
    repository's `.git/config` included, which `GIT_CONFIG_GLOBAL=/dev/null`
    would not.
  - The history cannot be cut short or swapped.
    - Every inherited `GIT_*` and `GITLEAKS_*` variable is removed, so
      `GIT_DIR`, `GIT_OBJECT_DIRECTORY`, `GIT_GRAFT_FILE`, `GIT_SHALLOW_FILE`
      or `GIT_CONFIG_PARAMETERS` cannot redirect Git.
    - Grafts are off (`GIT_GRAFT_FILE=/dev/null`), and a grafts file in the
      repository is refused outright.
    - Replacement refs are ignored (`GIT_NO_REPLACE_OBJECTS=1`), and commit
      parents are read from the commits, not from the local commit-graph
      cache.
    - Alternates need nothing: objects are named by their content, so an
      alternate can only supply an object, never change one, and a missing
      object fails the scan.
- **Output.** The script prints its own counts and, for a finding, the rule,
  path, line and commit.
  - The matched text is never printed. gitleaks' report holds it, unredacted,
    so the script can check what it prints. The report stays in the script's
    private temporary directory and is removed on exit.
  - A rule ID or path that holds part of a credential is withheld:
    - the finding's whole match, or any run of 8 characters of any finding's
      credential. That is about 48 bits, enough to narrow a search; shorter
      runs are mostly the fixed prefixes that rules match on, such as `ghp_`,
      and ordinary words;
    - or anything gitleaks finds when it reads the rule IDs and paths as text.
      That covers a credential in a file name or a custom rule ID that is not
      itself a finding. It reads them with gitleaks' default rules, which the
      scanned repository cannot change, and always again with
      `.gitleaks.toml`, as gitleaks parses it, for its custom rules, so the
      repository can only add to the check. Inline `gitleaks:allow` comments
      are ignored, and gitleaks runs in the private directory, so no
      `.gitleaksignore` file applies. If either read fails, or does not report
      reading every byte, every rule ID and path is withheld.
    - The check weighs every finding gitleaks reported, before identical ones
      are counted once, so two credentials on one line are both weighed.
  - No tool's diagnostics are shown, because git and gitleaks can quote
    `.gitleaks.toml`, `.gitattributes` or scanned text: a malformed expression
    makes gitleaks panic and print it, and git quotes a malformed attribute
    name. A failure is described in the script's own words.
  - A finding's path is printed only when it is printable ASCII; any other
    path is replaced by a placeholder. The commit is always printed, so a
    withheld finding can still be traced.
  - Exit status 0 means no findings, 1 findings, and 2 that the scan could not
    run.
- **Exceptions.** `.gitleaks.toml` is the only place to record one. Each entry
  gives its reason and names its rules, its paths, and the historical commits it
  covers, so it cannot hide a finding in a later commit. Inline `gitleaks:allow`
  comments are ignored. The history scan refuses a root `.gitleaksignore`;
  the contract also refuses every tracked `*.gitleaksignore` file at any depth.
  Changes to those paths select the contract on PRs, so nested files cannot
  bypass that check. `scripts/test:ci-secret-scan` enforces this refusal and
  exception shape whenever it runs as described above. History is never rewritten:
  revoke or rotate a real credential, then record its historical commit. An entry
  names commits, so it holds only for merge-commit merges; a squash or rebase
  merge lands different commits. gitleaks matches a file in a merge's conflict
  resolution as `b/<path>`, so an entry for one must match that form; the scan
  prints the plain path. A file scanned in full is matched by its plain path,
  and an entry for it names each commit that changes it.

The first full scan, on 2026-10-16 at `43ef6d4a`, reported 28 findings in 1,871
commits. Five reviewed entries cover them. One holds true positives that are
inert: Data Protection key rings from local development runs, committed in
November 2025, expired on 2026-02-12, and removed from the tree. The rest are an
Application Insights connection string (a resource identifier, not a secret,
removed from the tree on 2026-07-12 and now only in history), test-only values,
PEM header literals and synthetic AWS-shaped vectors in the processing-graph
secret filter, and generic-rule matches on ordinary words.

Run both checks directly for local validation, including to force the contract test:

```bash
./scripts/ci:secret-scan
./scripts/test:ci-secret-scan
```

On home-dev-01 at `06cf385b`, the script accounted for all 2,474 reachable
commits. gitleaks scanned the 1,956 that added text (95 MB of patches), 79 of
them merge resolutions, and the script took 5.6 s in total with a cached
archive. Git shows 28 added or changed files in the history as binary diffs;
each one's new blob is binary, so no file was scanned in full. The contract
test's 62 cases took about 45 s.

The contract test runs the real scan against fixture repositories with an
obviously fake credential assembled at run time. It fails if any output shows
that credential or holds a character that is not printable ASCII. Its cases
cover:

- a credential a later commit deleted, an inline `gitleaks:allow` comment, and
  another branch;
- credentials that only a conflict resolution, or a merge to a file neither
  side changed, added;
- a symlink replaced by a file holding a credential;
- text that Git shows as a binary diff: a binary conflict resolved as text, a
  binary file replaced by text (with a file read in both passes reported once),
  a file that `.gitattributes` marks as binary, and clean text that replaced a
  binary file;
- files scanned in full: a credential line a binary file already held, kept as
  it turns to text, before and after a later deletion; a merge resolution that
  keeps a line of the binary side; a binary file renamed as it turns to text;
  and a commit-scoped exception that covers exactly its commit and path;
- a grafts file with Git's warning off, a caller's `GIT_GRAFT_FILE` and
  `GIT_DIR`, and a commit-graph file edited to drop a parent;
- withheld metadata: files named after the credential, part of it, or another
  credential, also beside a `.gitleaksignore` and with `gitleaks:allow` in the
  name; rule IDs that hold a credential; a `.gitleaks.toml` that redefines a
  default rule, and custom credential formats under `[[rules]]`, `[["rules"]]`
  and `[['rules']]`; two credentials on one line; and the check of rule IDs
  and paths failing, or either of its reads getting part of the names;
- readers that do not finish: the history's `git log` exiting or killed part
  way through a commit, and the files scanned in full cut off, killed, short of
  a file, or without this run's completion record;
- a credential only in the root commit under `log.showRoot=false`, and again
  under hostile repository configuration and a replacement ref;
- output: a malformed `.gitattributes` attribute name, git failing before the
  scan, and a revision, each holding the credential, and a finding in a path
  with a control character;
- seven commit shapes that add no text;
- refusals: an octopus merge, a malformed `.gitleaks.toml` expression, a scan
  cut short, git failing under gitleaks, a shallow clone, a `.gitleaksignore`
  file, a wrong gitleaks version, and a tampered archive.

## Base-Image Updates

Update base image pins through reviewed pull requests. Apply a digest refresh
to every occurrence of the same image tag. CameraAgent pins its external images
on the `dotnet-sdk` and `dotnet-aspnet` alias stages. Its build and runtime
stages select those aliases through `DOTNET_SDK_IMAGE` and `DOTNET_ASPNET_IMAGE`. The ARM64
advisory build passes resolved native references through the same arguments.

- Apply patch releases and digest refreshes to `dotnet/aspnet`. A new major
  version requires a target-framework migration.
- `dotnet/sdk` receives digest refreshes of the pinned tag only. `global.json`
  requires that SDK exactly (`rollForward: disable`), so a new SDK is a manual
  change to `global.json`, every SDK-bearing Dockerfile, and the other SDK pins
  together.
- `devcontainers/base` receives reviewed stable patch/minor tag updates within
  major `3` and digest refreshes, staying on Ubuntu `24.04`.
  `ci:base-images` checks the complete `3.x.y-ubuntu24.04` tag, including the
  distribution suffix.
  Major-version or Ubuntu-release upgrades require a deliberate, reviewed
  change to this policy and its regression tests. This policy does not upgrade
  the currently pinned image or authorize deployment.

Every Development v1 Preflight, including drafts, runs
`./scripts/ci:base-images`. This offline check enumerates tracked and non-ignored
new files named `dockerfile` or `containerfile`, case-insensitively, including
`X.*` and `*.X` variants, while excluding `*.dockerignore`. The check requires
SDK FROM tags to equal `global.json`, requires identical image tags to share one digest, and
requires every external FROM to carry a full `sha256` digest. Earlier stage
aliases inherit their checked base; global ARG defaults are resolved before
checking FROMs. UTF-8 BOMs are decoded before checking parser directives and
instructions. Unknown instructions, unresolved arguments and unsupported FROM
forms fail closed.
Quoted or escaped global ARG defaults used by FROM are explicitly unsupported; use an
unquoted default or a literal pinned FROM instead. Equivalent numeric HTTPS
default-port spellings are normalized before image identity/policy checks.
There are no pinning exceptions. Build-time argument overrides are outside this
source check; the ARM64 harness separately resolves its native references.
`./scripts/test:development-v1-ci` includes offline discovery and mismatch/alignment fixtures.
No Docker daemon, image pull, SDK invocation, or registry access is needed.

#### Base-image heredoc grammar

The guard recognizes a bounded subset of BuildKit heredoc syntax, without
evaluating shell expressions. Shell-form `RUN`, `COPY`, `ADD` and a single
`ONBUILD` wrapper consume bodies in declaration order. A raw shell word must
start with optional decimal file-descriptor digits followed by `<<` or `<<-`;
`cat<<EOF`, a quoted `"<<EOF"` word and an escaped `\<<EOF` word do not open a
body. Whitespace after `<<` is allowed. A delimiter must be nonempty after
POSIX quote/escape removal and resolve to one word; single/double quotes,
mixed quoted segments, escapes and quoted spaces are supported subject to the
restrictions below. `<<-` strips leading tabs from body/terminator lines.
Terminators match the entire LF/CRLF line exactly; leading spaces and trailing
whitespace do not match. Dockerfile backslash continuations are joined before
header parsing, retaining the first physical opener line. JSON argument arrays
of strings never introduce bodies.

Compatibility limits are deliberately conservative:

- If a shell-form eligible instruction contains `<<`, the literal byte sequence
  `${` anywhere in its header is rejected with
  `unsupported expansion in heredoc instruction`. This includes command text,
  single/double quoted or escaped literal brace text, and even a quoted `<<`
  word that would not open a body. For example, `RUN echo ${FOO} <<EOF`,
  `RUN echo '${FOO}' <<EOF` and `RUN echo \${FOO} <<EOF` are rejected.
- Any dollar or backtick character in a raw delimiter is rejected with
  `unsupported heredoc delimiter expansion`, even when quoted or escaped.
  Examples: `RUN <<'$EOF'`, `RUN <<"$EOF"`, `RUN <<\$EOF`, and a delimiter
  consisting of a quoted or escaped backtick followed by `EOF`. A delimiter
  containing `${` hits the preceding header rule first. BuildKit accepts these
  literal delimiters; the guard intentionally does not.
- Plain `{FOO}` command text is allowed. Dollar/backtick characters in command
  words alone do not trigger the delimiter restriction; the `${` header rule
  still applies. This is lexical recognition, not shell expansion support.
  Substitutions with spaces or apparent `<<` words containing `${` are rejected
  as a whole, rather than guessed into delimiter/body boundaries.
- Missing/empty delimiters, a bare `<<-`, any additional raw `<` in a delimiter
  (including `<<<` and quoted/escaped `<`), unmatched quotes, unsupported
  JSON forms, nested `ONBUILD` and unterminated bodies fail explicitly. Errors
  identify the opener's source line; CLI diagnostics escape control characters.

Supported bodies never become instructions; unsupported or malformed headers
reject the file before consuming a body. A later unpinned FROM therefore cannot
pass the check through a rejected header. The offline contracts retain inputs
with separate guard and real BuildKit expectations, including these intentional
differences; see
[`tests/fixtures/ci-base-images-buildkit`](../../tests/fixtures/ci-base-images-buildkit/README.md).

Development v1 CI does not build images; full qualification's Deployment
Contracts job exercises the CameraAgent image. To build an affected image locally:

```bash
docker build -f src/HVO.SkyMonitor.CameraAgent/Dockerfile .
```

## Coverage Badge Publication

The main-branch aggregate Coverage job publishes its line and branch percentages
to the public
[`HVO.SkyMonitor coverage badges`](https://gist.github.com/RoySalisbury/aec5c0f8e0741d964da6859ec4466740)
Gist. The README renders `coverage-line.json` and `coverage-branch.json` through
the Shields endpoint. The Gist must contain only public aggregate metrics; never
publish paths, credentials, test output, or other repository data there.

Badge publication uses two repository-level GitHub Actions settings:

| Setting | Kind | Value and ownership |
| --- | --- | --- |
| `GIST_TOKEN` | Secret | Dedicated token owned by the Gist account. Use either a fine-grained token with only the `Gists: read and write` user permission or an OAuth token whose only scope is `gist`; record its expiry or rotation due date. |
| `COVERAGE_GIST_ID` | Variable | `aec5c0f8e0741d964da6859ec4466740`; this identifier is public and is not a credential. |

The owner recovery copy of `GIST_TOKEN` is
`HVO-SkyMonitor--GitHub--GistToken` in the RBAC-enabled `hvo-central-kv` Azure
Key Vault. The Gist ID is mirrored there as
`HVO-SkyMonitor--GitHub--CoverageGistId`. GitHub Actions does not read either
value directly from Key Vault: the badge job intentionally has no Azure login,
repository permission, or access to the release-signing identity. Use the Azure
and GitHub settings portals to copy the current Key Vault secret version into
the repository Actions secret without placing it in a command argument, shell
history, log, or issue comment. Install the public identifier with:

```bash
gh variable set COVERAGE_GIST_ID \
  --body aec5c0f8e0741d964da6859ec4466740 \
  --repo HualapaiValley/HVO.SkyMonitor
```

The publication step is best-effort because `Required CI` is the protected
code-quality gate. Missing configuration emits a warning and summary. When
configured, the job sends one atomic Gist API request for both files. Connection,
transfer, and retry limits bound that request to less than the job's five-minute
backstop; a request failure is tolerated and followed by a diagnostic warning
and summary. The token is supplied to `curl` through standard input rather than
the process argument list on the shared runner, and the invocation disables
ambient curl configuration before reading that credential. Treat any badge-job
warning or failed publication step as stale-badge evidence and repair it before
relying on the displayed percentages. A runner or workflow cancellation can
still cancel the overall run and is an infrastructure failure, not a
badge-publication result.

Rotate the token make-before-break: create the replacement with the same narrow
permission or scope, create a new Key Vault secret version, update the GitHub
Actions secret from that version, rerun the badge job, verify both Gist files
changed, and only then revoke the old token. Verify the rendered endpoints and
the underlying JSON without exposing the token:

```bash
curl --fail --silent --show-error \
  https://gist.githubusercontent.com/RoySalisbury/aec5c0f8e0741d964da6859ec4466740/raw/coverage-line.json |
  jq --exit-status '.schemaVersion == 1 and (.message | endswith("%"))'
curl --fail --silent --show-error \
  https://gist.githubusercontent.com/RoySalisbury/aec5c0f8e0741d964da6859ec4466740/raw/coverage-branch.json |
  jq --exit-status '.schemaVersion == 1 and (.message | endswith("%"))'
```

## ARM64 Advisory

`.github/workflows/cameraagent-arm64.yml` supplies native Linux ARM64 evidence
on a dedicated runner selected by
`[self-hosted, linux, ARM64, hvo-skymonitor-arm64]`. It runs from protected
`main`, by daily schedule, or by default-branch `repository_dispatch`. Users with
repository write access may explicitly dispatch a reviewed branch before merging
an advisory fix into `development/v1`, passing its full converged commit SHA as
`reviewed_head`. The hosted catalog job rejects malformed or mismatched SHAs
before the dependent Pi job can start. Record the reviewed SHA and run URL, and
accept evidence only when the run's `head_sha` matches. See the command and review
responsibility in [CameraAgent ARM64 CI Runner](cameraagent-arm64-ci.md#workload-boundary).
There is no pull-request trigger; the advisory is not aggregated by `Required CI`.

The hosted x64 job builds the approved HYG 4.4 and standalone OpenNGC bundles
from pinned public inputs. Before archiving the catalog for native transfer, it
replays the native restore with synthetic fixtures and copies of the approved
bundles. The replay checks same-run retry and refusal of changed database bytes
with a regenerated transfer ledger. **Canonical Catalog Contract** also requires
13 focused passing OpenNGC results with Docker disabled, one catalog reader case,
eleven installer and lifecycle cases, and one standalone Distribution case. The
Distribution step uses the same verified bundles and checkout, with its own
two-minute limit inside the ten-minute job. The
`hosted-openngc-contracts-<run-id>-<attempt>` artifact retains the restore replay
log, TRX files, producer metadata and checksum ledger for 30 days. In
`deployment-distribution.trx`, match the sole result by `testId` to the
`Deployment.Distribution.Tests` definition for
`ReleaseCatalogBoundaryTests.StandaloneOpenNgcReleaseAssetCarriesItsOwnVersionAndNotices`
and check `outcome="Passed"`. The broader hosted ARM64 Unit selection continues
to cover the four OpenNGC rollback/uninstall rows.

The native job checks the restored artifact's run ID and commit. The bundled
SHA-256 ledger checks transfer integrity. Before exporting the test bundle
paths, the job verifies the restored OpenNGC database's SHA-256 and byte length
against the approved catalog specification in the checkout. A native-only retry
can reuse a retained artifact from an earlier attempt of the same run at the
same commit.

On ARM64 the workflow performs a CameraAgent Release build, Docker-disabled
Unit subset, `linux-arm64` publish/ELF validation, native container build, HYG 4.4
catalog install, and bounded VirtualSky smoke. It retains checksums, image
identity, host resource and thermal samples, installation verification, capture
evidence, SQLite checks, logs, and cleanup state for 30 days. Provisioning,
isolation, updates, recovery, decommissioning, and promotion criteria are
maintained in [`cameraagent-arm64-ci.md`](cameraagent-arm64-ci.md).

## Categories

The full CI Build summary publishes **Discovered test cases** with counts by
assembly and category and an aggregate row. It reads VSTest discovery from the
Release binaries. The audit requires complete discovery and exactly one known
category per case, including support for `Performance`. It also checks that
test projects are in the solution and that `tests/unit-test-projects.json`
matches the projects that actually discover Unit cases. Use literal category
attributes and `DataRow` for parameterized coverage.

After building the Release solution, generate the report locally.

```bash
dotnet run --project scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj --configuration Release
```

Pass `-- --emit-matrix` for TSV output. For the Development v1 check, use the
Unit TRX in the run's evidence artifact for executed counts. For review,
reference the generated report or the relevant TRX and retain the selected
checks' results. Add or remove a project from the membership file when it gains
or loses its Unit selection.

`External` is implemented by the pinned, networkless Stellarium workflow rather than an empty MSTest check. The accelerated `Soak` case and real-duration soak are independently selectable in `.github/workflows/cameraagent-soak.yml`. Hardware cases remain separately selectable and are not published as CI checks until a suitable device runner exists.

### Performance tests

MSTest uses `[TestCategory("Performance")]` and VSTest selects it with
`dotnet test --filter 'TestCategory=Performance'`. `TestCategory` is the
MSTest filter property for the Performance category. Keep functional outcomes
in Unit, with a generous runaway timeout when the test needs one. Put tight
elapsed-time, allocation, and performance work limits in Performance cases.
Keep deterministic deadlines, early rejection, lock ordering, and configured
operation limits in the correctness cases that exercise those contracts.
Build and Unit and the standard local Unit selection use
`TestCategory=Unit&TestCategory!=Performance`.

### Raspberry Pi 5 performance

`.github/workflows/performance-pi5.yml` runs in the development v1 advisory
nightly slot at 07:00 UTC (11 PM PST, midnight PDT) and when manually dispatched
on `development/v1`. It uses
`[self-hosted, linux, arm64, pi5, hvo-skymonitor-arm64]` and verifies that the runner
is a native ARM64 Raspberry Pi 5 before collecting samples. The advisory job
has a 30-minute budget and runs independently of Required CI, pull-request
checks, and the merge queue.

The job pins .NET SDK `10.0.402` in setup-dotnet and `global.json`. It builds
the Release solution and uses the live category audit matrix to select projects
with Performance cases. It runs three Release trials per project, selecting
only `TestCategory=Performance`, and takes the median TRX duration for each
case. Every trial must pass the discovered number of cases with the same identities.
A failed, skipped, missing, or duplicated case fails the measurement.

The first workflow step records a monotonic start time. Checkout, SDK setup,
cache restore, the host lock wait, build, discovery and trials share the same
cutoff at 29m 15s from that marker. The remaining 45s also allow for runner
startup before the marker (6–9s from job start to the end of runner setup in
five historical successful pushes). Upload took 2s in those pushes. The
accepted tail, including upload, cache and post-steps, took 7–13s. The stopped
tail needs process-group cleanup and upload. Group cleanup allows up to 3s
after TERM and 1s after KILL, and the report measures the time spent in that
cleanup. These are separate tails. The reserve leaves headroom for either
tail and variation in scheduling and artifact upload.

Using the end of runner setup as a proxy for the first-step marker, two of
those five pushes reached measurement completion after the new cutoff, by
4s and 19s. Both completed within the outer job timeout. A cutoff result can
therefore reflect the reserve even when the same work previously fit in
30 minutes. Use the next scheduled native run's phase times and artifact
upload duration to assess the reserve. Record the unfinished trial and
observed shortfall without estimating the finish time of a trial that stopped.

The baseline is the median of the most recent five accepted run medians per
case. A duration **more than 20%** above its previous median fails the Pi job.
Exactly 20% is accepted. An entirely new baseline or a new test case seeds from
the first clean Pi measurement. A failing run leaves the full previous history
in place. The comparison JSON is replaced atomically as trials finish. It
retains completed trial IDs and timings after checking the revision and case
identities, the planned case counts, revision,
current phase, charged time, and the comparison or failure reason for 30 days.
A controlled cutoff has status `deadline` and records when the stop was
requested and how much time had elapsed after process cleanup. A handled
external signal that initiates shutdown records `external_termination`. If
the cutoff initiated shutdown, a later signal does not change the cutoff's
recorded reason and time.

The collector stages the updated baseline and complete report before
its final cancellation and deadline decision. A stop observed by that decision
leaves the prior baseline in place. Once accepted, the collector finishes
publishing the local files and GitHub's success gate still controls the cache
save. GitHub may skip the upload when it cancels a job. If the TRX identifies
a failed case, the summary includes its class, method, test ID, and outcome.
Raw TRX files and full test logs, including build and discovery evidence, are
written under `$RUNNER_TEMP`.

New Pi performance runs cancel older runs on the same ref under
`skymonitor-perf-${{ github.ref }}`. Native CameraAgent Evidence uses its own
concurrency group and queues independently on the Pi. The workflow saves a new immutable GitHub
Actions cache entry under `skymonitor-development-v1-pi5-performance-v1-` for
each accepted run attempt. It restores the newest matching entry on
`development/v1` and verifies each save by exact key. If the cache is empty or
has been evicted, the next clean Pi run seeds it. The report's `baselineCache`
records the matched key and restore step outcome. A successful restore step with
a null key means a cache miss. A skipped restore means a requested reset. A
matched key can accompany seeded cases when new tests are added. To recalibrate
after a runner, SDK, or intentional workload change, dispatch **SkyMonitor Pi 5 Performance**
on `development/v1` with `reset_baseline` enabled. A successful reset becomes
the newest baseline. The next scheduled comparisons use that calibration.
Local runs confirm execution and leave the GitHub cache alone.

To reproduce the category with a warning-clean Release build already available,
choose a fresh private results directory in `scratch` and run:

```bash
flock --close /tmp/hvo-heavy-gate.lock python3 scripts/ci/pi5_performance.py \
  "$scratch/raw" "$scratch/baseline.json" "$scratch/comparison.json" --no-build
python3 -B scripts/ci/test_pi5_performance.py
```

The separate Phase 2 plan would distribute `CameraAgent.Tests` across two or
three Build and Unit jobs on `hvo-skymonitor-build` after Phase 1 merges and the
third runner in that pool returns to service.

## Active test selection

Development v1 and the manually dispatched CI v2 baseline select
`TestCategory=Unit&TestCategory!=Performance` across the solution and disable Docker.
Development v1 collects [one coverage report per CameraAgent shard and per other
selected Unit project](#development-v1-per-file-coverage). The full qualification
workflow selects the active Unit and Integration projects by path and merges the
configured canonical coverage reports.

Architecture & Publish checks the project graph, publishes CameraAgent, and
publishes ReplayRunner and the installer for Linux x64 and ARM64. Deployment
Contracts covers standalone CameraAgent and Silo.

## Local Validation

```bash
dotnet tool restore
dotnet restore HVO.SkyMonitor.v9.slnx
dotnet build HVO.SkyMonitor.v9.slnx --no-restore --no-incremental --configuration Debug -warnaserror
dotnet build HVO.SkyMonitor.v9.slnx --no-restore --no-incremental --configuration Release -warnaserror
dotnet format HVO.SkyMonitor.v9.slnx --no-restore --verify-no-changes
./scripts/package:audit
dotnet run --project scripts/test-categories/HVO.SkyMonitor.TestCategoryAudit.csproj --configuration Release
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock \
  dotnet test HVO.SkyMonitor.v9.slnx --no-build --configuration Release \
    --filter 'TestCategory=Unit&TestCategory!=Performance'
dotnet test HVO.SkyMonitor.v9.slnx --no-build --configuration Release \
  --filter 'TestCategory=Integration'
```

Use the exact per-project commands in `.github/workflows/ci.yml` when producing
coverage evidence; solution-level TRX names are not collision-proof. Run the
per-lane equivalents in [Component Selection](#component-selection) when a
change is component-scoped.

The Deployment Contracts job validates the standalone installer, the stock Silo
runtime qualifier's containment fixture, and the selected catalog and offline
installer contracts. Reproduce the Docker-free Silo and installer qualification
checks with:

```bash
./scripts/test:silo-runtime-qualification
./scripts/test:cameraagent-silo-qualification
./scripts/test:deployment-installer-qualification
```

Use the commands in `.github/workflows/ci.yml` for the exhaustive selections
with the verified catalog bundle and an isolated Docker test environment.

Run the path-classification, component-plan, and aggregate-protection contract
tests when changing CI orchestration, the component map, or the reduced-mode
allowlist. They cover active component diffs, documentation-only and CI changes, and
`Required CI` failures and cancellations.

```bash
bash ./scripts/test:ci-classification
```

That suite, `scripts/test:coordination-guard` and `scripts/test:pr-review-tools`
are the CI-control guards, and they are part of the local candidate gate in
`AGENTS.md` rather than protected-CI-only checks. They are Docker-free and need
no build. Run them on the base-synced head too, before requesting the base-sync
review: a base-sync review verifies that the merge preserved both sides'
behaviour, which is the wrong instrument for a classifier lane that each side
satisfied separately and their union does not.

Use a fresh result root for every collection. Set `GITHUB_RUN_ID`,
`GITHUB_RUN_ATTEMPT`, and `GITHUB_SHA` to the qualification run identity before
replaying evidence locally. The coverage command verifies the Unit, Integration,
and Architecture producer records against that run, requires exactly one report
from each configured coverage slot, and merges the reports with the pinned
ReportGenerator tool. Enforce and publish that same canonical result.

Every Unit and Integration slot must report at least one passing case.
Integration rejects any reported skip. Unit accepts skips only for the
allowlisted macOS and OpenNGC opt-in cases with their expected runner messages.

```bash
./scripts/ci:full-unit coverage TestResults/unit TestResults/integration TestResults/architecture coverage-report
./scripts/coverage:enforce --merged coverage-report/Cobertura.xml
```

### Full-qualification Integration shards

The Integration selector in `scripts/ci:full-unit` retains the full
qualification category filter. It separates the script sandbox classes and the
durable capture processing class from `CameraAgent.Tests` storage. Methods in
the durable class that start with `CurrentSky` have their own shard.
`CameraAgent.IntegrationTests` runs the satellite cadence and listing overflow
methods in a dedicated shard and its remaining cases in a second shard. The
Astronomy and Acceptance assemblies each have a dedicated shard. Each shard reconciles its TRX against
VSTest discovery, and `Integration Tests` checks that the union for each
assembly matches its unpartitioned discovery. The `integration-test-evidence`
artifact contains the original TRX files, Cobertura reports, and producer
records. Each shard also uploads diagnostic evidence when its tests fail.

VSTest uses a per-test hang timer and mini dumps. The first step sets a
30-minute deadline for setup and test execution, including a 30-second
termination grace period. The test command runs for up to 25 minutes within
that deadline and fails before launching if setup uses the available time.
This reserves five minutes of the 35-minute job budget for dump bounding,
provenance, artifact upload, and scratch cleanup.
Logs record individual cases and dumps have a 256 MiB retention budget per
shard. `CameraAgent.IntegrationTests` has a 10-minute per-test hang timer.

Qualification runners provide separate workspaces even when they share a host.
Each Integration job creates a private temporary root and Playwright browser
cache. Kestrel fixtures acquire loopback ports from the OS, and Docker fixtures
use random host ports and per-test resources. The sandbox shard is the sole
full-matrix consumer that prepares sandbox packages. It verifies existing
prerequisites first and uses native package-manager locking during installation.
The verifier launches a rootless Bubblewrap no-op in a systemd user scope and
reports launcher errors before the test run. When AppArmor restricts unprivileged
user namespaces on a disposable GitHub-hosted Ubuntu 24.04 runner, provisioning
loads Ubuntu's packaged `bwrap-userns-restrict` profile from `apparmor-profiles`.
The system-wide restriction stays enabled. Self-hosted qualification runners use
their existing host policy. The Integration tests still exercise the full
sandbox probe and check the kernel-enforced resource and syscall limits.

The CameraAgent pending-model check uses the pinned `dotnet-ef` tool.

```bash
dotnet ef migrations has-pending-model-changes --project src/HVO.SkyMonitor.CameraAgent/HVO.SkyMonitor.CameraAgent.csproj --startup-project src/HVO.SkyMonitor.CameraAgent/HVO.SkyMonitor.CameraAgent.csproj --context HVO.SkyMonitor.CameraAgent.Data.ApplicationDbContext --configuration Release --no-build
```

The CameraAgent migration job first requires exactly one non-designer timestamped
migration source file in its EF context using
`./scripts/ci:canonical-migration cameraagent`. A model change replaces that canonical migration
and snapshot; adding a second migration fails CI during the pre-release period.

## Protection And Review

Protect `main` with the stable `Required CI` check and require branches to be
current before merge. GitHub enforces current-head CI and conversation
resolution; independent review is an additional repository-process requirement,
not an approving-review branch-protection rule. The [SkyMonitor profile](../development/policy/skymonitor.md#repository-and-integration)
records observed merge-method, automatic branch-deletion, and release-tag settings;
live settings remain authoritative. See [Repository Settings](../development-v1.md#repository-settings). The complete review-provider,
correction-cap, finalization-lock, and merge procedure is defined by
`.agents/skills/pr-lifecycle/SKILL.md`.

Open implementation PRs as drafts and keep them draft while review corrections
converge. For `development/v1`, synchronize only to resolve an actual conflict
and obtain the required review on the resulting head. The merge queue validates
the combined tree. After Ready, correct build or test breaks, High or Medium
correctness findings, and missed acceptance criteria. Kepler uses
[rolling Low batches](../planning/agent-execution.md#rolling-low-batches) for
post-Ready follow-ups. For `main` and `release/**`, follow the
protected target branch's synchronization requirements.
Draft PR events skip the expensive CI plan and publish an intentionally failing
`Required CI`, so branch protection remains fail-closed; returning a PR to draft
also cancels its superseded in-progress run. Only the PR holding the
repository-wide finalization lock may perform synchronization when required,
transition to ready, run protected CI, and merge. Marking that final reviewed head ready
triggers the classifier-selected CI plan, and a successful `Required CI` on that
exact head and current target base satisfies the gate. A diagnosed
infrastructure failure may rerun the same unchanged SHA. Stale, canceled,
timed-out, failed, skipped, or absent checks do not satisfy `Required CI`.

The aggregate is fail-closed for classification inputs and job results, but a workflow running from a pull request cannot be an independent trust boundary against an author who maliciously rewrites that workflow or its CI helper scripts. Independent review of `.github/workflows/**` and `scripts/ci:*` remains part of this repository's solo-maintainer protection model. Repositories accepting untrusted workflow changes require a separately trusted required workflow or mandatory reviewer policy.

## Pull Request Selection

The workflow runs the classifier-selected CI plan only for non-draft pull
requests targeting `main` or `release/**`. Draft events run only the fail-closed
`Required CI` result. The
workflow responds to the `ready_for_review` transition so a reviewed draft
receives current-head CI. A lightweight classifier uses the
pull request's base and head commits and selects reduced mode only when every
changed path is an added or modified member of this allowlist:

- `docs/**`, except the production bundle inputs `docs/catalog/hyg-v44-attribution.md` and `docs/catalog/hyg-v44-license.md`
- `.agents/skills/*/SKILL.md`; supporting scripts and other resources fail
  closed to the complete matrix
- `.devcontainer/**`
- `.vscode/**`
- `.github/prompts/**`
- `README.md`, `CONTRIBUTING.md`, `AGENTS.md`, `CLAUDE.md`, `CHANGELOG.md`, and `THIRD-PARTY-NOTICES.md`
- Valid changelog fragment paths and `changelog.d/README.md`
- `.github/copilot-instructions.md` and `.github/pull_request_template.md`
- `tools/asi-capture/README.md`
- one-level `src/*/README.md` and `tests/*/README.md`
- `tests/fixtures/catalog/SOURCE-v44.md`, `tests/fixtures/catalog/SOURCE-v44-openngc.md` and
  `tests/fixtures/stellarium/SIMBAD_ENDPOINTS.md`
- `scripts/test:devcontainer`
Reduced mode still runs lightweight **Quality** and **Required CI**. Quality
resolves the devcontainer definition after unsetting GitHub-token and Git-identity
variables and suppresses the resolved output because future configuration may
contain secrets. It does not set up .NET, restore/format the solution, build
catalog artifacts, or run the package audit for paths excluded from
application/package behavior. It
intentionally skips Catalog Contracts, Catalog Reproducibility, Build, Unit Tests, Integration Tests,
Architecture & Publish, Coverage Policy, CameraAgent Migrations, the active
component lanes, and Coverage. Reduced mode is the only plan in which the never-component-scoped
gates do not run, because no executable contract is affected. Documentation-only reduced pull requests also skip
Deployment Contracts. `Required CI` accepts those skipped results only when
classification and Quality succeeded, the deployment plan is explicitly `false`,
and the plan selects neither the complete matrix nor any component lane.

Deployment selection is independent from full/reduced mode. A full-mode pull
request with ordinary application or test changes runs the existing full build
and test matrix but skips Deployment Contracts. A deployment-relevant pull
request runs the lightweight deployment gate plus the affected exhaustive suite
selected by `deployment_catalog` or `deployment_installer`. Main, `release/**`, and manual runs select both. The
closed deployment path map is:

- `.github/workflows/ci.yml`, `.dockerignore`, `.env.template`, `docker-compose.apps.yml`, and `global.json`
- `scripts/ci:classify`, `scripts/ci:require`, `scripts/test:ci-classification`,
  `scripts/release:*`, and `scripts/lib/**`
- `scripts/qualify:silo-runtime`, `scripts/test:silo-runtime-qualification`, `scripts/qualify:cameraagent-silo`, `scripts/test:cameraagent-silo-qualification`, `scripts/test:deployment-installer`, and `scripts/test:deployment-installer-qualification`
- `tests/scripts/test_cameraagent_silo_qualification.py`
- `scripts/catalog/**` and `scripts/infra:operation-lock`
- `deploy/**`
- `tests/fixtures/catalog/hyg-v44-subset.sqlite`
- `src/HVO.SkyMonitor.CameraAgent/Dockerfile`
- `src/HVO.SkyMonitor.Deployment.Cli/**`, `src/HVO.SkyMonitor.Deployment.Contracts/**`, `tests/HVO.SkyMonitor.Deployment.*.Tests/**`, and `tools/HVO.SkyMonitor.Deployment.ReleaseTool/**`
- `src/HVO.SkyMonitor.TerminalUi/**`, which is compiled into the installer: it selects the installer suite, which runs the published installer on a terminal (`scripts/lib/published-installer-terminal.py`)
- `.github/workflows/release.yml` and `.github/workflows/prerelease.yml`
- `src/HVO.SkyMonitor.CameraAgent/cameraagent.sample.json`
- `src/HVO.SkyMonitor.CameraAgent/virtual-asi174.full.json` and `src/HVO.SkyMonitor.CameraAgent/virtual-asi178mc.full.json`

The classifier emits `mode`, `deployment`, and both exhaustive-suite outputs
with reasons in the step summary. Missing commits, failed or malformed diffs,
and empty change sets fail closed to every suite. Deletions, renames, type
changes, and missing or non-regular entries use the affected path to select a
suite while still forcing `mode=full` and `deployment=true`. `Required CI` requires Deployment
Contracts to be `success` exactly when deployment is `true`, and `skipped`
exactly when it is `false`; failed, canceled, missing, or mismatched results are
rejected in either plan. The same derivation applies to every other gate: a job
that is `success` when the plan expected `skipped` is rejected exactly like a
job that is `skipped` when the plan expected `success`, so neither a stale plan
nor an edited job condition can turn an unselected lane into a silent pass.

Pushes to `main` or `release/**` and manual dispatches always use the complete
solution matrix and exhaustive deployment contracts. The classifier and Required
CI contract apply the same complete plan to merge-group events.

## Component Selection

Full mode uses the classifier's `complete` flag to select the solution-wide
Unit Tests, Integration Tests, and aggregate Coverage jobs. When `complete` is
`false`, the `shared`, `cameraagent`, and `delivery` flags select the
component jobs.

Five gates run for every full-mode head. **Catalog Contracts** builds the
production catalog bundle for Unit Tests and Delivery Component. **Build**
enforces warning-clean solution builds and the category audit. **Architecture &
Publish** checks the project graph, provider boundaries, and active publish
outputs. **Coverage Policy** enforces baseline non-regression. **CameraAgent
Migrations** verifies the CameraAgent migration. **Quality** runs in every mode
and audits packages on every full-mode head.

Classification matches exact project directory names.

| Component | Owned paths |
| --- | --- |
| `shared` | `src/` and `tests/` project directories for `AgentCore`, `Astronomy`, `Catalog.Sqlite`, `Common`, `Imaging`, `Processing`, `LocalFiles`, `TestSupport`, and `Video.FFmpeg` |
| `cameraagent` | `src/HVO.SkyMonitor.CameraAgent`, `CameraAgent.Cli`, `CameraAgent.Common`, `CameraAgent.Modules.Zwo`, `CameraAgent.Replay`, `CameraAgent.ReplayRunner`, and `tests/HVO.SkyMonitor.CameraAgent.{Tests,AcceptanceTests,IntegrationTests}` |
| `delivery` | `src/HVO.SkyMonitor.Deployment.{Cli,Contracts}`, `src/HVO.SkyMonitor.TerminalUi`, `tools/HVO.SkyMonitor.Deployment.ReleaseTool`, and `tests/HVO.SkyMonitor.Deployment.{Cli,Distribution}.Tests` |

A shared change selects all three lanes. CameraAgent and delivery changes
select their own lanes. The complete matrix is the fallback for paths outside
the component map, including unknown projects and CI, package, toolchain, and
architecture inputs. Deployment assets such as
`deploy/**` also use the complete fallback. Their
independent deployment selection keeps exercising the contracts that consume
those files.

A relative MSBuild item that compiles, embeds, or copies a file can widen the
plan to cover its consuming projects. An active but unclassified consumer also
selects the complete matrix. For example, changing
`src/HVO.SkyMonitor.Deployment.Cli/OwnerRecoveryClient.cs` selects the delivery
and CameraAgent lanes because CameraAgent Acceptance Tests also compile it.

An otherwise allowlisted path still leaves reduced mode when a project
includes it. Files outside project directories use the complete matrix because
tests can read repository-root inputs at runtime. The classifier derives
relative item links from the checked-out project files. The classification
contract tests verify that existing links cover their consuming projects and
that wildcard include directories use the complete fallback.

### Exact Affected-Gate Selection

Every full-mode row below additionally runs the five never-component-scoped
gates: Catalog Contracts, Build, Architecture & Publish, Coverage Policy,
and CameraAgent Migrations. Quality runs in every mode.

| Change | Complete | Lanes | Deployment Contracts |
| --- | --- | --- | --- |
| Allowlisted documentation only | no | none | no — and every full-mode gate above is skipped too; only Quality and Required CI run |
| Shared library or shared test | no | shared, cameraagent, delivery | no |
| CameraAgent code or tests | no | cameraagent | no |
| `src/HVO.SkyMonitor.Deployment.*`, `src/HVO.SkyMonitor.TerminalUi`, the release tool, its release-validation shell/JQ helpers, or their tests | no for project paths; yes for repository-root scripts | delivery for project paths; complete for repository-root scripts | yes — release validation selects the installer suite |
| `deploy/**`, `scripts/catalog*`, or the other non-project deployment inputs | yes | every lane claimed by the complete matrix | yes |
| `THIRD-PARTY-NOTICES.md` or a `docs/validation/*.json` a project copies | yes | every lane claimed by the complete matrix | no |
| HYG 4.4 attribution or license input | yes | every lane claimed by the complete matrix | no |
| CameraAgent `Dockerfile` or selected configuration sample | no | cameraagent | yes |
| CI, classifier, coverage, package, toolchain, solution, or architecture-test input | yes | every lane claimed by the complete matrix | yes for the deployment-contract inputs; the rest run every other gate |
| `tests/fixtures/**`, including the shared HYG 4.4 catalog fixture | yes | every lane claimed by the complete matrix | yes for the HYG 4.4 fixture |
| Deleted, renamed, type-changed, missing, empty, or unclassifiable path | yes | every lane claimed by the complete matrix | yes |
| Push to `main`/`release/**` or manual dispatch | yes | every lane claimed by the complete matrix | yes |

The complete matrix additionally runs Unit Tests, Integration Tests, and the
aggregate Coverage rollup. Component plans run the applicable active lanes.

[Catalog Reproducibility](#catalog-reproducibility) is selected independently of
those columns: a change under `scripts/catalog/**` or `tests/fixtures/catalog/**`
runs it, as does every row that fails closed and every push or manual dispatch.
No other row does.

Inspect the exact plan for any two commits without pushing:

```bash
./scripts/ci:classify pull_request <base-sha> <head-sha>
```

Run this on the review range before choosing a local gate set, and use what it
returns rather than a reading of the diff, whenever it classifies the range
successfully. `complete` is not a condition on using it: `complete=false` is the
ordinary result for a change confined to one component's paths, and the lane
flags set in that state are the selection being asked for. `complete` governs
whether the complete solution matrix is required, nothing else.
Record its output next to the gate results; a ledger that lists gates without
naming the selector that chose them cannot distinguish a gate that passed from
one that was never selected. The classifier is the only selector here that is
not bounded by the diff, and on a draft pull request it is the only one
available at all, because the `changes` job carries `draft == false` and every
downstream job is gated on its outputs. Measured on PR #756 at head `7f232172`
it returned `mode=full complete=true deployment=false` over 14 paths and would
have named Unit Tests, which owns the test-category audit, on the first head
instead of the eighth.

`scripts/ci:require` uses `declare -A`; run the Linux gates with Bash 5.1 or
newer and util-linux `flock`. `scripts/ci:shell-syntax` refuses older Bash rather
than reporting a pass it did not perform. The former dispatch-only Mac advisory
workflow has been retired under the Linux-only build contract.

`scripts/ci:shellcheck` enforces ShellCheck 0.9.0 `--severity=warning` over exactly
the set `scripts/ci:shell-syntax --list0` derives, downloading and
checksum-verifying the pinned Linux x86_64 release unless `HVO_SHELLCHECK_BIN`
names a verified 0.9.0 binary. It runs one process per file with `-x`. Info and style diagnostics are deliberately
not enforced (273 info, 3 style at the time #873 raised severity to warning); every
retained `disable` directive states the fact that makes it correct at its site, and
file-scope directives are used only for libraries whose readers are other files.
`scripts/test:ci-shellcheck` is its contract test and proves a new warning fails and
an info-only file passes.

Reproduce one lane locally with the same scripts CI runs:

```bash
dotnet tool restore
./scripts/ci:component-build cameraagent
DOCKER_HOST=unix:///tmp/hvo-no-docker.sock dotnet test tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj --no-build --configuration Release --filter "TestCategory=Unit&TestCategory!=Integration&TestCategory!=Manual&TestCategory!=Soak&TestCategory!=External&TestCategory!=Hardware&TestCategory!=Performance" --settings tests/coverage.runsettings --collect:"XPlat Code Coverage" --results-directory TestResults/unit/cameraagent --logger "trx;LogFileName=unit-cameraagent.trx"
./scripts/ci:component-publish cameraagent
./scripts/coverage:component cameraagent
```

Use the exact per-project `dotnet test` invocations in `.github/workflows/ci.yml`
for the remaining slots of the selected lane; `scripts/coverage:component
--list-slots <component>` prints the exact result directories a lane must
produce, and the lane fails when a slot is missing, duplicated, or borrowed from
an unselected lane. The CameraAgent migration and coverage policy checks have direct local equivalents.

```bash
./scripts/ci:canonical-migration cameraagent
./scripts/coverage:policy pull_request main
```

Component baselines live beside the aggregate baseline as
`scripts/coverage/baseline.<component>.json`. Each one carries its own aggregate
rate over the files its lane measures plus its own critical-file floors, so a
regression in one component cannot be masked by another component's coverage.

The CameraAgent and delivery lanes measure their own assemblies.
`scripts/coverage:component` passes `HVO.SkyMonitor.CameraAgent` and
`HVO.SkyMonitor.CameraAgent.*` for CameraAgent, and `HVO.SkyMonitor.Deployment.*`
and `HVO.SkyMonitor.TerminalUi` for delivery, as ReportGenerator assembly filters.
The Shared Libraries lane and aggregate rollup measure shared code. Coverage
Policy checks the aggregate and the three active component baselines.

A lane merges fewer reports than the aggregate rollup, so its measured rates are
its own. To keep component gating from relaxing risk coverage, `Coverage Policy`
requires that every file floor in `scripts/coverage/baseline.json` is matched or
exceeded by the component baseline that a change to that file selects. A
component floor may sit below the aggregate only when the lane provably cannot
reach it, and only when the entry records a `belowAggregateReason`. One entry
does today: `HVO.SkyMonitor.AgentCore/ArtifactManifestV2.cs` reaches 0.90 branch
coverage only in the union of every report, so the shared lane records 0.85 with
that reason while the aggregate rollup keeps enforcing 0.90 on `main`.

## Supplemental Unit selections

`tests/Directory.Build.props` compile-links `TestSettings/ConnectionPoolClearContract.cs` into every test project, so each assembly checks its own pool-clear usage. The Unit job runs the pool-clear contracts separately in the active assemblies listed below (#1255).

| Project | Results directory |
| --- | --- |
| `HVO.SkyMonitor.CameraAgent.IntegrationTests` | `TestResults/unit/cameraagent-integration` |
| `HVO.SkyMonitor.Catalog.Sqlite.PerformanceTests` | `TestResults/unit/catalog-sqlite-performance` |

The supplemental step uses the positive Unit filter with
`DOCKER_HOST=unix:///tmp/hvo-no-docker.sock`. These two selections write TRX to
`unit-test-evidence` and contribute no reports to the coverage merge.

When `complete=false`, the Shared Libraries and CameraAgent jobs run the
corresponding supplemental selection before uploading their component evidence.

The full-qualification Unit owners are in `scripts/ci/full-unit-shards.json`.
Architecture & Publish owns `Architecture.Tests` and runs its Unit selection
after a full Release solution build. Its `architecture-unit-evidence` artifact
contains the Unit case plan and TRX, with no coverage collection.
CameraAgent.Tests uses the four Area groups and method reassignment in
`scripts/ci/cameraagent-unit-shards.json`, shared with Development v1. Each
shard discovers cases from its own Release assemblies, applies the full
qualification category filter, and compares its expected case IDs with its
TRX results. The delivery shard restores the verified catalog bundle before it
runs. The aggregate waits for the shards and Architecture & Publish, checks
each producer's run provenance and TRX case IDs, and rejects overlap across
Unit inputs. It also checks which slots supply Cobertura. The disjoint
CameraAgent TRX union must match the independently discovered unpartitioned
Unit inventory. The aggregate
publishes `unit-test-evidence` with the per-slot TRX and coverage files and the
producer records. Coverage rebases source paths to its checkout before
merging reports from hosted and self-hosted jobs. Architecture & Publish
supplies its separate Integration coverage through `architecture-test-evidence`.

`./scripts/ci:unit-selection` checks the workflow wiring against
`tests/unit-test-projects.json` and both shard maps. It also checks that each
component supplemental command uses the full Unit filter, Release with
`--no-build`, its dedicated TRX-only slot, and the Docker-disabled endpoint.
Each component also needs the supplemental assembly in its build plan.

Quality runs both checks below. They need Python with PyYAML and run without
Docker or a build.

```bash
./scripts/ci:unit-selection
./scripts/test:ci-unit-selection
```

## Failure Triage

- Formatting or package failures name the command, package, version, project, and reviewed allowlist status.
- Category failures name uncategorized, multiply categorized or unknown tests, incomplete discovery, or invalid Unit project membership.
- Migration failures identify the host context with pending model changes.
- Coverage failures name exact source paths, covered/valid counts, observed rates, and required floors.
- Integration failures retain separate project/category TRX and Cobertura evidence for 30 days.
- Deployment failures identify the failing installer, catalog or Silo check. Inspect the job output and retained installer or qualification logs.

Historical LogicHost qualification remains available at the revisions that
produced it. [CI runbook before application retirement](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/66e6aa237b40c70342815af6e2511122daa56bb6/docs/runbooks/ci-pipeline.md).
