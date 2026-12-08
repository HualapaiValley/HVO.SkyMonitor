# Releases

A final release (`vX.Y.Z`), beta (`vX.Y.Z-beta.N`) or release candidate (`vX.Y.Z-rc.N`) ships one product version from a commit on `main`
([install contract](../hvo-install-contract.md) section 3,
[#1310](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1310)). The installer, the CameraAgent image and the
release's files carry that one version; the approved star catalog keeps its own version and is attached as a file.
Integration pre-releases, `vX.Y.Z-dev.<n>`, follow [prereleases.md](prereleases.md) instead.

For final releases, betas and release candidates, `SHA256SUMS` covers the release files and GitHub build-provenance
attestations cover those files and the CameraAgent image (contract section 4). On 2026-10-16 the owner retired the
key-signed manifests and indexes, their Key Vault signing job and the trust root the installer embedded.

## CameraAgent ReadyToRun trial

The shared native image job (`release-image.yml`), used by releases and integration pre-releases, passes
`HVO_READY_TO_RUN=true` to the CameraAgent Dockerfile. Its default is `false`, so ordinary Docker, Compose,
devcontainer and advisory builds keep IL publishing. The opt-in restores and publishes with the same native RID
(`linux-x64` or `linux-arm64`), framework-dependent and non-composite. Tiered compilation and PGO defaults remain
unchanged. The opt-in requires the existing `HVO_CREATED` release input as a UTC `yyyy-MM-ddTHH:mm:ssZ` value.
`scripts/cameraagent-release.targets` is imported only by that path and only acts on CameraAgent: before the SDK
generates publish manifests, its `UpdateStaticWebAssetEndpoints` task sets `Last-Modified` from that immutable release
time. This avoids wall-clock timestamps from compressed/scoped assets; the generated manifest is hashed intact.
Keep all `[LoggerMessage]` declarations for each type in a single source file across the repository. Split declarations
can produce a different generated method order between builds. `LoggerMessageSourceDeterminismTests` guards this rule.
ReplayRunner and the other executables keep their existing publish settings.

Before producing each image, the native job exports the CameraAgent payload twice with `--no-cache` and identical
source and build arguments. `scripts/release:check-cameraagent-publish` checks the Linux PE machine, CLI
managed-native pointer and ReadyToRun header of every top-level `HVO.*.dll`, along with the RID, framework-dependent
layout, Blazor script, native-library architecture and forbidden files. The job compares every published file's path,
size and SHA-256, separately from OCI metadata. On a mismatch, `scripts/release:check-cameraagent-publish --compare`
also checks `EmbeddedSource` entries in matching Portable PDBs from both trials for each changed assembly or PDB.
When embedded generated source differs, the diagnostic names the first differing generated file and, when present
in both trials, reports the exact first differing line number and excerpts from each trial. Both outputs and their
manifests are retained for seven days, including on failure. Every mismatch blocks image publication, regardless of
what the diagnostic finds. Existing architecture and publish gates remain required by full qualification.

On the next pre-release, compare IL and R2R on the Pi with identical state, catalogs, image inputs and resource limits.
Alternate cold starts; record first Current Sky render/API read, readiness and first useful image, CPU, RSS, compressed
image size and native publish time. Take a separate EventPipe trace to attribute JIT cost. Retain R2R only if the measured
benefit justifies its cost. Hosted arm64 repeatability and Pi performance are release evidence, not a result supplied by
an x64 development run.

## Reproducing a CameraAgent image

Use `scripts/build:cameraagent-image --platform linux/amd64 --tag cameraagent:<commit>` on a native x64 host
(or `linux/arm64` on native ARM64). It stamps `HVO_SOURCE_REVISION` and derives `SOURCE_DATE_EPOCH` with
`git show -s --format=%ct HEAD`, ignoring a caller's environment source date. The checkout must contain the exact
commit's files for a reproducible release; the helper also permits local edits for development.
By default it exports a temporary Docker archive with timestamp rewriting, loads it with `docker load`, and prints
two labelled identities: `image-id: …` is usable with `docker image inspect`, `docker run` and `docker history`;
`config-digest: …` is the SHA-256 of the archive's config blob, used for reproducibility comparisons. These can differ:
the containerd image store uses the manifest digest as its image ID, while the classic store uses the config digest.
Use `--output type=oci,dest=/absolute/path/image.oci.tar` to retain an archive instead.
Timestamp rewriting must use an archive or an exporter with `unpack=false`; a loading/unpacking Docker exporter
fails on the containerd image store and silently ignores rewriting on the classic image store.
BuildKit 0.13 or newer is required: [its source-date contract](https://github.com/moby/buildkit/blob/v0.26.1/docs/build-repro.md)
sets config/history creation times, and `rewrite-timestamp=true` clamps COPY/publish layer mtimes. The release workflow,
`release:assets`, the native ARM64 advisory and both deployment exporters pass the same settings. BuildKit attestations are disabled on these
CameraAgent paths because they contain build-run metadata. Keep the same BuildKit version, platform, pinned base images,
build arguments, file permissions and exporter options when comparing builds.
The Dockerfile sets every published file/directory mtime to the source date before COPY: exporter clamping alone leaves
older checkout mtimes intact, so a reused checkout could otherwise differ from a fresh checkout of the same commit.

The runtime package repository is frozen at the Dockerfile's Ubuntu snapshot (both architectures). The CameraAgent release owner
advances the snapshot date with every base-image digest update and at least monthly to adopt package fixes. The build
fails before apt runs if any configured URI is outside the snapshot repository. Installation logs, apt state/cache, dpkg backup state and ldconfig's
auxiliary cache are removed in the installing layer. These contain wall-clock or machine-specific data that mtime rewriting
cannot change. The image helper also imports the existing asset-date target for IL builds using the source date.
An explicit `HVO_CREATED` still takes precedence for static endpoint dates and remains the release's created label;
`SOURCE_DATE_EPOCH` does not fill an empty development created label or change any installer identity/state labels.
Raw `docker build`, Compose and development smoke harnesses do not select these exporter options automatically; use the
helper for identity comparisons, or supply `--build-arg SOURCE_DATE_EPOCH=$(git show -s --format=%ct HEAD)` and
`--output type=docker,dest=/tmp/cameraagent.tar,rewrite-timestamp=true` explicitly, then `docker load --input /tmp/cameraagent.tar`.
Deployment registry builds require the `docker-container` driver; inventory validation rejects the unpacking `docker`
driver before a registry tag is pushed. Deployment archive builds support both drivers.

Run `scripts/release:check-cameraagent-image --platform linux/amd64 --evidence /tmp/cameraagent-repro` on a native host.
The directory must not exist and should be outside the checkout. The check makes two full `--no-cache` OCI builds with
the same tag/output path and compares the image config and manifest digests, layer descriptors and complete archive
SHA-256. Both archives, inventories and inputs remain available, including on failure. Diagnostics distinguish config fields,
layer bytes and OCI tar layout/metadata; a difference fails the check even when the config digest matches. Add
`--ready-to-run --created <UTC> --version <version>` to check release arguments. A clean IL result does not qualify R2R
or another architecture. No cross-platform equality is expected. Network access to pinned dependencies and the snapshot
service is required; unpinned custom base overrides and local source changes are different build inputs.

## The product version

`VersionPrefix` in `Directory.Build.props` is the only product version: the version the next release carries.
`scripts/release:version` reads it.

- A build given no version is the development build of it, `X.Y.Z-dev`, so a workstation, CI or development image
  build says `X.Y.Z-dev+<commit>`, and a development CameraAgent image's version label is empty.
- A release's builds are given the release's version as `-p:Version` (`scripts/release:assets`, and the image through
  `HVO_VERSION`). The release workflow uses `X.Y.Z`, `X.Y.Z-beta.N` or `X.Y.Z-rc.N`. The integration workflow uses
  `X.Y.Z-dev.<n>`.
- `Directory.Build.targets` refuses a build given any other version, or an informational version other than the
  version (error `HVO1310`). A `VERSION` environment variable sets the version too, because MSBuild reads environment
  variables as properties: unset it if a build is refused for a version you did not pass.
- The release workflow's gate refuses a tag that names another version (`scripts/release:version --tag`).

## Before every promotion

Before marking **any** `development/v1` → `main` promotion pull request ready, including a beta, release candidate or
a promotion without a release tag, merge `main` back into `development/v1` through a **content-free sync PR** if
`main` is not already its ancestor. The previous promotion's merge commit lives on `main` alone.
`promote-main.yml` tolerates that history when preparing a draft, but `main`'s strict up-to-date protection still
blocks merging it. Keep the promotion draft until this prerequisite is complete; do not relax branch protection.

This is an **operator/coordinator runbook step**, using the operator's authenticated `gh` session and Git push
credentials. Do not run it with the workflow's `GITHUB_TOKEN`: its pushes do not trigger downstream push workflows,
and PR workflow runs may be suppressed or require approval. In particular, the sync must produce its own green
Development v1 push run before promotion. See
[GitHub's token event rules](https://docs.github.com/en/actions/concepts/security/github_token#when-github_token-triggers-workflow-runs).
Having `promote-main.yml` create the sync would need contents-write permission (its App currently has contents-read)
and an explicit way to obtain those checks. The manual step needs no new secrets, permissions, or settings.

Use Bash in a clean, disposable **release-preparation worktree**, with no other work in it. Run `gh auth status`
first and use the signed-in operator, without workflow-token environment overrides. The block below captures both
branch tips, merges the captured `main` tip normally, and refuses conflicts or **any file change** before committing
or pushing. Its proof is tree equality with the captured pre-sync `development/v1`, not an empty PR file list.
Choose a new `sync_branch` on each attempt; do not reuse or force-push a prior attempt.

<!-- promotion-sync-prepare -->
```bash
(
  set -euo pipefail
  [[ -z "$(git status --porcelain)" ]] || { echo "Use a clean release-preparation worktree." >&2; exit 1; }
  git fetch origin main development/v1
  development="$(git rev-parse origin/development/v1)"
  stable="$(git rev-parse origin/main)"
  before_tree="$(git rev-parse "$development^{tree}")"
  if git merge-base --is-ancestor "$stable" "$development"; then
    echo "main is already an ancestor of development/v1; no sync PR is needed."
    exit 0
  fi

  sync_branch="chore/sync-main-${stable:0:8}-${development:0:8}"
  git switch -c "$sync_branch" "$development"
  if ! git merge --no-ff --no-commit "$stable"; then
    git merge --abort
    echo "Refusing sync: merge conflict; investigate main-only changes separately." >&2
    exit 1
  fi
  if [[ "$(git write-tree)" != "$before_tree" ]]; then
    git merge --abort
    echo "Refusing sync: the merged tree changes development/v1 files." >&2
    exit 1
  fi
  git commit -m "Merge main into development/v1 before promotion"
  [[ "$(git rev-parse HEAD^1)" == "$development" ]] || {
    echo "Refusing sync: first parent differs from the captured development/v1 head." >&2
    exit 1
  }
  [[ "$(git rev-parse HEAD^2)" == "$stable" ]] || {
    echo "Refusing sync: second parent differs from the captured main head." >&2
    exit 1
  }
  [[ "$(git rev-parse 'HEAD^{tree}')" == "$before_tree" ]] || {
    echo "Refusing sync: committed tree differs from the pre-sync development/v1 tree." >&2
    exit 1
  }

  # Stop if either branch moved while preparing the proof.
  git fetch origin main development/v1
  [[ "$(git rev-parse origin/development/v1)" == "$development" ]] || {
    echo "Refusing sync: development/v1 moved during preparation; restart from fresh tips." >&2
    exit 1
  }
  [[ "$(git rev-parse origin/main)" == "$stable" ]] || {
    echo "Refusing sync: main moved during preparation; restart from fresh tips." >&2
    exit 1
  }
  printf 'Pre-sync development=%s main=%s tree=%s sync=%s\n' \
    "$development" "$stable" "$before_tree" "$(git rev-parse HEAD)"
  git push origin "HEAD:refs/heads/$sync_branch"
  gh pr create --repo HualapaiValley/HVO.SkyMonitor --draft --base development/v1 --head "$sync_branch" \
    --title "Sync main into development/v1 before promotion" \
    --body "History-only sync. Pre-sync development: $development; main: $stable; tree: $before_tree. The sync commit has exactly that development tree. Merge with a merge commit to preserve main ancestry."
)
```
<!-- /promotion-sync-prepare -->

Record the printed SHAs and tree in the sync PR's ledger. If a tree check fails, do not resolve it by taking
`ours`, resetting files, or making an empty commit: that would hide main-only content instead of proving a normal
merge changes nothing. Investigate that content separately. If the branch tips moved, restart from fresh tips and
repeat the proof; an earlier tree proof does not cover a different base.

The sync follows the ordinary draft review and finalization procedure. Before merging, verify its head, its
pre-sync target SHA and `main` SHA still match the recorded proof, both Development v1 required checks are green,
and the sync tree still equals that pre-sync target tree. If either protected branch moved, return to draft and
repeat the procedure against the new tips. **Merge with a merge commit**, never squash or rebase, so `main` becomes
an ancestor of `development/v1`. Confirm the merged development tree equals the recorded pre-sync tree, then wait
for the successful **Development v1 push run on the new development head**.

Fetch again and run the [CI ancestry gate](ci-pipeline.md#promotion-ancestry-prerequisite). Review the promotion's
updated source head, record the current source/target SHAs and the sync proof, and only then mark the promotion
ready for its planned qualification window. Its `Required CI` must pass on that head. If `main` moves again, repeat
the ancestry gate and, when needed, the sync before proceeding.

## Cutting a release

Only the owner pushes `v*` tags; everything after the tag is the workflow's, until the owner approves publishing.

1. **Version.** If `VersionPrefix` is not the version to release, change it first, in its own pull request.
2. **Release pull request (final releases).** Assemble the pending fragments and any remaining Unreleased entries, using
   the release date in ISO format. Preview the result before writing it.

   ```bash
   version="$(./scripts/release:version)"
   release_date="$(date +%F)"
   ./scripts/release:changelog "$version" --date "$release_date" --dry-run
   ./scripts/release:changelog "$version" --date "$release_date"
   ```

   Commit the versioned `CHANGELOG.md` section and the consumed fragment deletions together. Add
   `docs/upgrade-notes/X.Y.Z.md` with the steps an operator needs to upgrade. If fragment cleanup is
   interrupted, compare the remaining fragments with the assembled release section. Remove a remaining
   fragment once its entry is present in that section.

   The release tool copies every release's upgrade notes up to this one's into `release.json`, and the release page
   reads this version's assembled section and notes from the tagged commit. Run
   `./scripts/release:notes --check "$version"` before handing off the release PR. Betas, release candidates and
   integration prereleases leave pending fragments available for the final release.
3. **Promote** the commit to `main`, the release branch, following
   [Before every promotion](#before-every-promotion) before marking its promotion pull request ready.
4. **Tag** the promoted commit on `main` with an annotated tag and push only that tag. For the `0.10.0` final
   release, substitute the promoted commit SHA for `COMMIT` in this example.

   ```bash
   git fetch origin main
   git tag -a v0.10.0 COMMIT -m 'SkyMonitor 0.10.0'
   git push origin v0.10.0
   ```

5. **Follow the Release run** in Actions. Once both install tests are green, review the draft release: its files, its
   notes and its image. Then approve the **Release / Publish** job in the `production-release` environment. GitHub
   holds the job until a required reviewer approves; nothing is published before that.

Betas and release candidates follow these steps with `vX.Y.Z-beta.N` and `vX.Y.Z-rc.N` tags. `N` starts at 1 and
has no leading zeros. Both publish as GitHub pre-releases and leave GitHub's latest release and the image's `latest`
tag where they are.

### What the workflow does

`.github/workflows/release.yml` runs on a pushed `vX.Y.Z`, `vX.Y.Z-beta.N` or `vX.Y.Z-rc.N` tag. The workflow defaults to
`contents: read`; each job asks only for what it needs:

| Job | Runs on | Permissions | What it does |
| --- | --- | --- | --- |
| Gate | GitHub-hosted | `contents: read`, `actions: read` | `scripts/release:gate` admits the tag, read-only. The tag names the product version (`scripts/release:version --tag`), is annotated and names the commit. The commit is `main`'s head or behind it. A final release has its CHANGELOG section and upgrade notes (`scripts/release:notes --check`). No published release has the tag. `scripts/release:check-environment` finds a required reviewer on `production-release`. GitHub reads during tag admission are strict (`scripts/lib/github-api.sh`). A failed, truncated or malformed read stops admission and names the read. Only GitHub's own 404 means a tag or environment does not exist. After admission, `scripts/release:find-main-ci` looks for a verified main-push CI attempt and selects full CI fallback on any miss or read error. |
| CI (fallback) | The CI workflow's runners | `contents: read` | When Gate cannot verify a prior full CI attempt, call the whole `ci.yml` workflow. It sees the tag push and runs in full for the tagged commit |
| CI Qualification | GitHub-hosted | None | Require Gate's verified main-push CI proof with the fallback skipped, or require the full fallback to succeed |
| Image (amd64), Image (arm64) | `ubuntu-24.04`, `ubuntu-24.04-arm` | `contents: read` | Only after CI passed: shared `release-image.yml` builds each image natively and returns its archive SHA-256 |
| Build | GitHub-hosted | `contents: read` | After both image jobs, verify their archive digests and OCI blobs with `scripts/release:combine-images`, then package with `scripts/release:assets --prebuilt-image`. It preserves the pre-release file contract and refuses a final release without its notes |
| Draft | GitHub-hosted | `contents`, `packages`, `id-token` and `attestations: write` | As the pre-release draft job: checks the files name the tagged release (and a final release's `release.json` carries its notes), `scripts/release:check-image-labels`, `scripts/release:prerelease-check unreleased`, pushes the image under its version tag alone (`scripts/release:push-image`), attests the image and every file and verifies the image's attestation, creates a **draft** release with `--latest=false` and `--prerelease` for betas and release candidates, and reads its files back |
| Install and Upgrade (linux-x64, linux-arm64) | `ubuntu-24.04`, and `[self-hosted, linux, ARM64, hvo-skymonitor-arm64]` (`github-runner-pi-01`) | `contents: read`, `packages: read` | Tag pushes only. Each platform has 150 minutes to run the fresh, location-changed, and first-boot-paused scenarios against the draft's files. All scenarios on both platforms must pass before Publish ([local reproduction](prereleases.md#building-a-release-locally)) |
| Publish | GitHub-hosted, in `production-release` | `contents: write`, `actions: read`, `attestations: read` | Held until a required reviewer approves. `scripts/release:check-environment` checks the environment still requires a reviewer. Then, as the pre-release publish job does, it checks the draft still holds exactly the tested files with this workflow's attestations, and the image's attestation on record. `scripts/release:publish` publishes the draft and decides latest (below), in the release-wide `release-promotion` concurrency group |
| Latest Image | GitHub-hosted | `contents: read`, `packages: write` | Only when publishing made the release the latest release, in the `release-promotion` group too: `scripts/release:tag-latest` checks the image's version tag still names the release's digest and copies it to `latest` |

In **Release / Gate**, open **Look for verified full CI on main**. On reuse, the log gives the admitted SHA and a link
to the verified run and attempt. **Release / CI** is skipped and **Release / CI Qualification** logs the same proof.
On a miss, Gate logs the fallback reason and **Release / CI Qualification** waits for **Release / CI** to pass.
The lookup requires every required job to have succeeded in one attempt, with valid UTC timestamps and
`completed_at >= started_at >= run_started_at`. This sends partial reruns with carried-over jobs to fallback.
The [CI runbook](ci-pipeline.md#tagged-release-ci-qualification) details the required evidence.

The native image and packaging jobs retain the 120-minute limit. See [native build timing and first-run validation](prereleases.md#native-build-timing-and-first-run-validation) for the expected duration and next-tag checks.

### latest

Publishing makes a release the latest release, and moves the image's `latest` tag to its image, only when it is the
newest final release: a final `vX.Y.Z` higher, by version number, than every published final release
(`scripts/lib/releases.sh`). Betas, release candidates, integration pre-releases and fixes to older versions leave
both where they are. `scripts/release:publish` always sets GitHub's `--latest` flag explicitly.

Every run's Publish and Latest Image jobs share one release-wide concurrency group, `release-promotion`, so two
releases never decide or move latest at once, whatever order their tags were pushed in. Inside it, each script reads
the releases again immediately before it writes and decides from that read. Afterwards, the latest release must be
this release where it moved and not this release where it did not, and neither the latest release nor the image's
`latest` may be older than the newest published final release, read again: if one is, the job fails, naming the
release that should be latest.

### When a run fails

- **Gate, CI or Build:** nothing was pushed or drafted. Fix the cause on `development/v1`, promote it, and tag the
  fixed commit with the next final, beta or release candidate version. A failed tag names no release. The owner
  decides whether to delete it.
- **Draft, after the image push:** the version tag is in the registry. Do not reuse the version:
  `release:push-image` never moves a tag to another image. Cut the next beta, release candidate or patch version.
- **Install and Upgrade, or Publish:** the draft exists and is unpublished. Retry a transient failure, such as the
  arm64 runner being offline, with **Re-run failed jobs**, which reuses the same files and draft. Otherwise delete the
  failed draft, keeping its tag. Substitute that draft's tag for `TAG` in
  `gh release delete TAG --repo HualapaiValley/HVO.SkyMonitor --yes`, then cut the next version.
- **Latest Image:** the release is published. **Re-run failed jobs** moves `latest` again; it checks the release is
  still the newest final release first.
- **Cancelled while waiting for `release-promotion`:** GitHub keeps only one job waiting in a concurrency group, so a
  Publish or Latest Image job queued behind a waiting one cancels it before it writes anything. Once the other
  release's promotion finishes, **Re-run failed jobs** on the cancelled run.

A full re-run stops at the draft job while the earlier attempt's draft exists: a release is never replaced.

### Owner settings this relies on

The workflow changes no repository or environment setting; these are the owner's to apply:

- **`production-release` environment** (Settings, Environments). As of 2026-10-18 it is set as below: it requires the
  owner's approval, administrators cannot bypass it, and only `v*` tags can use it. The release gate refuses every
  release while it requires no reviewer:
  - **Required reviewers:** the owner (`RoySalisbury`).
  - **Prevent self-review:** off while the owner is the only reviewer, because the owner both pushes the tag and
    approves. Turn it on once another reviewer is added.
  - **Allow administrators to bypass configured protection rules:** off, so an approval is always needed.
  - **Deployment branches and tags:** "Selected branches and tags", with the tag rule `v*`, so only a release tag's run
    can use the environment.
  - No environment secrets or variables are needed. The retired signing job's Azure variables
    (`AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_KEY_VAULT_NAME`, `AZURE_RELEASE_KEY_NAME`,
    `AZURE_RELEASE_KEY_VERSION`), and the federated credential and Key Vault key behind them, are no longer used; the
    owner may retire them.
- **The `release tags` ruleset** (id 25302808) on `refs/tags/v*`: only repository administrators create, update or
  delete a `v*` tag, so only the owner starts a release, and a tag is never moved. It is active.
- **Runners.** The CI workflow's self-hosted `hvo-qualification` runners must accept jobs from the Release workflow's
  runs, which call it, if their runner group limits the workflows it serves. The arm64 install test needs
  `github-runner-pi-01` as [prereleases.md](prereleases.md#owner-settings-this-relies-on) describes: egress to
  `ghcr.io`, memory cgroups, and `docker buildx` 0.8 or later. The x64 install test runs on a GitHub-hosted runner.
- **The `skymonitor-cameraagent` package** must let this repository's workflows write (they push the version and
  `latest` tags with the workflow token) and read it; its visibility is as for pre-releases.

## Checking a release

Set `version` to the downloaded release's tag with the leading `v` removed. Include any `-beta.N` or `-rc.N` suffix
so the attestation check uses the exact tag that built the assets.

```bash
version=0.10.0
sha256sum --check --strict --ignore-missing SHA256SUMS
gh attestation verify hvo-sky-install-linux-arm64 --repo HualapaiValley/HVO.SkyMonitor \
  --cert-identity "https://github.com/HualapaiValley/HVO.SkyMonitor/.github/workflows/release.yml@refs/tags/v$version" \
  --deny-self-hosted-runners
gh attestation verify "oci://ghcr.io/hualapaivalley/skymonitor-cameraagent:$version" --repo HualapaiValley/HVO.SkyMonitor \
  --cert-identity "https://github.com/HualapaiValley/HVO.SkyMonitor/.github/workflows/release.yml@refs/tags/v$version" \
  --deny-self-hosted-runners
```

`install.sh` checks the installer and `SHA256SUMS` against their attestations the same way when `gh` is signed in, and
the installer checks every file it uses against `SHA256SUMS` and `release.json`
([Release Install](deployment-installer.md#release-install)). An upgrade refuses a release older than the installed
one. Use `cameraagent rollback` to run the retained previous image on the same state contract.
Follow [Installing a pre-release](prereleases.md#installing-a-pre-release) for the host installation and upgrade
steps, using the release workflow's identity shown above in the attestation check.

## Building a release locally

`scripts/release:assets` is what the workflow runs, and it builds the same files locally without pushing or
publishing anything, as [prereleases.md](prereleases.md#building-a-release-locally) describes. Its `--version` must be
the product version or a pre-release of it, and a final version needs the release's CHANGELOG section and upgrade
notes:

```bash
version="$(scripts/release:version)-beta.1"
scripts/release:assets --version "$version" --platforms linux/amd64 --builder default \
  --catalog-bundle "$HVO_PRODUCTION_CATALOG_BUNDLE" \
  --output /tmp/hvo-release --image-oci /tmp/hvo-release.oci.tar
scripts/test:release-install --release /tmp/hvo-release --upgrade-source archive
```

`scripts/test:release-scripts` proves the gate's, the environment check's, the publish's and the latest tag's
decisions with fake `gh` and `skopeo` commands, and the workflow's shape: CI before the build, both install tests
before publishing, the environment only on the publish job, the `release-promotion` group on the publish and latest
jobs alone, and write permission only where it is needed.
