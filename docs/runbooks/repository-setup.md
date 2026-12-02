# Repository Setup For The HualapaiValley Model

> **Historical record:** This document preserves an older workflow and its
> commands are not current operating instructions. Follow [AGENTS.md](../../AGENTS.md),
> the [SkyMonitor profile](../development/policy/skymonitor.md), and the
> [PR lifecycle skill](../../.agents/skills/pr-lifecycle/SKILL.md). Kepler alone
> operates agent PRs; reviews are not published through head-mutating commits,
> and agents do not manually delete branches.

This was the checklist for bringing a repository into the same shape as
`HVO.SkyMonitor`: an organization-owned repository with a daily integration
branch under a fast required check, a stable branch that moves only by gated
promotion, org-level self-hosted runners, and an independent review identity.
Every step below was performed on `HVO.SkyMonitor` in September 2026; where a
step has a known trap, the trap is recorded next to it.

Coding threads stop at the tested candidate/evidence
handoff and push only when instructed. They never create PRs, even drafts,
mark ready, set `hvo/reviewed-head`, or enqueue. Kepler alone performs those
actions and controls formal review and any direct/auto-merge fallback. The
setup/PR commands below are historical, not operating instructions for either role.

The model in one picture:

```text
feature/<issue>-<name>          PR -> development/v1   fast CI (~7 min), bot-posted review
development/v1  (default)       nightly draft PR       opened by hvo-agentcontrol[bot]
main            (stable)        full qualification     operator merges with a merge commit
```

## 1. Organization prerequisites (once, already done)

| Item | State | Where |
| --- | --- | --- |
| Organization | `HualapaiValley`, Free plan | https://github.com/HualapaiValley |
| Actions policy | all repos, all actions, **SHA pinning required** | org settings |
| Default workflow token | read-only, cannot approve PRs | org settings |
| Runner groups | `hvo-linux-x64` (3), `hvo-arm64` (4), `hvo-macos` (5), all `selected` visibility, public repos allowed | org Actions settings |
| GitHub App | `HVO-AgentControl`, App ID `4858890`, owned by the org | org developer settings |
| App private key | org secret `HVO_AGENTCONTROL_PRIVATE_KEY` (also in `hvo-central-kv` as `HVO-AGENTCONTROL-PRIVATE-KEY`) | org Actions secrets |
| App ID / installation | org variables `HVO_AGENTCONTROL_APP_ID`, `HVO_AGENTCONTROL_INSTALLATION_ID` | org Actions variables |

Two plan facts that shape every decision below:

- **A Free organization cannot protect branches on private repositories.** A
  repository must be public to keep branch protection, or the org must be on
  Team ($4/user/month). `HVO.SkyMonitor`, `HVO.WebSite` and
  `HVO.RoofController` are public for this reason.
- **`workflow_dispatch` and `schedule` only register from the default branch.**
  The nightly promotion and the AgentControl control plane therefore require
  the daily branch to be the default, not `main`.

## 2. Before transferring a repository

Run from the source account while the repo is still there.

```bash
R=RoySalisbury/<repo>
gh api repos/$R --jq '{private,default_branch,open_issues_count}'
gh api repos/$R/branches --jq '.[]|select(.protected)|.name'   # will be DROPPED by transfer; record them
gh api repos/$R/actions/runners --jq '.runners[]|{name,status,labels:[.labels[]|select(.type=="custom")|.name]}'
gh secret list -R $R; gh variable list -R $R
gh api repos/$R/environments --jq '.environments[].name'
gh api repos/$R/keys --jq 'length'; gh api repos/$R/hooks --jq 'length'
gh api repos/HualapaiValley/<repo> 2>&1 | grep -q "Not Found" && echo "no name conflict"
```

What transfers intact: git history, issues, PRs, labels, milestones, secrets,
variables, environments, deploy keys, releases, packages, stars; old URLs
redirect. What does **not**: branch protection (dropped, not suspended), repo
scoped self-hosted runners, and GitHub App installations.

If the repo is private and needs protection, decide **public** or **Team**
before transferring, not after.

## 3. Move the runners first

Re-registering the repo's runners at org level before the transfer means CI
never loses them. Runner hosts and their SSH names are in
`~/.ssh/config` on the operator host (`github-runner`, `github-runner-pi`,
`m5-macbook`). The runner user is `actions` on Linux and per-repo on the Mac.

```bash
O=HualapaiValley
REG=$(gh api -X POST orgs/$O/actions/runners/registration-token --jq .token)   # expires in 1h
# on the runner host, in the runner's install directory, as root:
./svc.sh stop; ./svc.sh uninstall
sudo -u actions rm -f .runner .credentials .credentials_rsaparams .runner_migrated .service
sudo -u actions ./config.sh --url https://github.com/$O --token $REG \
  --runnergroup hvo-linux-x64 --name <runner-name> --labels <existing labels> --unattended
./svc.sh install actions; ./svc.sh start
```

Then delete the stale server-side record and re-attach any systemd drop-ins:

```bash
gh api -X DELETE repos/$R/actions/runners/<old-id>
# the unit is renamed actions.runner.HualapaiValley.<name>.service; drop-ins under the
# OLD unit name (NoNewPrivileges, cache paths) do not follow it. Move them:
mv /etc/systemd/system/actions.runner.RoySalisbury-*.service.d/* \
   /etc/systemd/system/actions.runner.HualapaiValley.<name>.service.d/
systemctl daemon-reload && systemctl restart actions.runner.HualapaiValley.<name>.service
```

Traps recorded on SkyMonitor:

- `config.sh remove` fails after a transfer (the old repo URL 404s). Skip it;
  delete the record via the API and clear the dot-files instead.
- A leftover `.runner_migrated` file blocks reconfiguration with "already
  configured". Delete it.
- On macOS, `svc.sh install` run as the runner user writes a per-user
  LaunchAgent that only runs while that user is logged in. Use a root-owned
  LaunchDaemon in `/Library/LaunchDaemons` with `UserName` set, as the two
  SkyMonitor Mac runners now do.
- The ARM64 harness asserts `NoNewPrivileges` from `/proc/self/status`; if the
  drop-in did not move, the first ARM64 run fails at that gate.

Keep the existing labels so no `runs-on` line needs to change. On the x64 pool,
some runners also carry `hvo-qualification` and at least `gh-runner-06` must
not: `gh-runner-01` .. `gh-runner-04` during the two-reserve trial, or
`gh-runner-01` .. `gh-runner-05` after its recorded step-down. Re-register with
the split currently in force, as tabulated in section 4 of
`docs/runbooks/ci-runner-capacity.md`, and verify it with
`scripts/ci:runner-capacity verify-labels`.

## 4. Transfer and re-establish

```bash
gh api -X POST repos/RoySalisbury/<repo>/transfer -f new_owner=HualapaiValley
rid=$(gh api repos/HualapaiValley/<repo> --jq .id)
gh api -X PUT orgs/HualapaiValley/actions/runner-groups/3/repositories/$rid   # and 4/5 as needed
gh api -X PATCH repos/HualapaiValley/<repo> -F private=false                  # if going public
git remote set-url origin https://github.com/HualapaiValley/<repo>.git         # on every clone
```

Install the App on the repo: https://github.com/organizations/HualapaiValley/settings/installations
-> `HVO-AgentControl` -> Configure -> add the repository. Then grant the org
variables and secret to it:

```bash
for v in HVO_AGENTCONTROL_APP_ID HVO_AGENTCONTROL_INSTALLATION_ID; do
  gh variable set $v --org HualapaiValley --body "$(gh variable get $v --org HualapaiValley)" --visibility selected --repos <existing>,<repo>
done
# the secret's repo list is edited in the org UI (Actions secrets -> HVO_AGENTCONTROL_PRIVATE_KEY -> repository access)
```

## 5. Branches and protection

Create the daily branch from `main`, make it the default, protect both.

```bash
R=HualapaiValley/<repo>
gh api -X POST repos/$R/git/refs -f ref=refs/heads/development/v1 -f sha=$(gh api repos/$R/branches/main --jq .commit.sha)
gh api -X PATCH repos/$R -f default_branch=development/v1
```

`development/v1` protection (the two check names must match the workflow's job
`name:` values exactly):

```bash
gh api -X PUT "repos/$R/branches/development%2Fv1/protection" --input - <<'EOF'
{"required_status_checks":{"strict":true,"contexts":["Development v1 / Preflight","Development v1 / Build and Unit"]},
 "enforce_admins":true,
 "required_pull_request_reviews":{"required_approving_review_count":0,"dismiss_stale_reviews":false},
 "restrictions":null,"required_conversation_resolution":true,
 "allow_force_pushes":false,"allow_deletions":false,"required_linear_history":false}
EOF
```

`main` protection: the same, with `contexts` set to the repo's full-pipeline
aggregate check (`Required CI` on SkyMonitor). `required_linear_history` must
stay `false` on `main` so promotion can use a merge commit.

`required_approving_review_count` is 0 on purpose: GitHub refuses self-approval
when the reviewer and implementer share an account, and the review record lives
in the bot-posted comment and the resolved threads, which `required_conversation_resolution`
enforces. GitHub may also reject native `request_changes` from the PR author.
Record an independent reviewer's actual verdict honestly; do not manufacture a
native approval or rejection. Issue completeness and the associated
`CHANGES REQUESTED` state are enforced by agent/Kepler policy, not by a claimed
GitHub-native completeness check. The protection example above does not
establish completeness or configure a new gate.

## 6. Workflows to copy

Copy these from `HVO.SkyMonitor` and adjust the marked lines.

| File | Purpose | Adjust |
| --- | --- | --- |
| `.github/workflows/development-v1.yml` | hosted Wave 4 Contracts + hosted Preflight (whitespace, actionlint, cheap CI-control checks) + self-hosted Build and Unit under a 1080s workload budget (600s target, 1320s hard timeout) with a timing manifest | build/test commands and `runs-on` labels; keep exhaustive lint/category checks in full qualification |
| `.github/workflows/agentcontrol.yml` | `verify-identity`, `post-review` as the App | nothing; it reads owner/repo from context |
| `.github/workflows/promote-main.yml` | nightly draft promotion PR, 02:00 America/Phoenix; reviewed promotion becomes ready for planned full qualification | the aggregate check name if the green-run check is extended to `main`'s pipeline |
| `.github/ISSUE_TEMPLATE/development-v1.yml`, `.github/PULL_REQUEST_TEMPLATE/development-v1.md` | issue form and PR template | project-specific fields |
| `.github/dependabot.yml` | no `target-branch`, so it follows the default | ecosystems |
| `scripts/review:v1` | emits review request / correction / converged skeletons with exact ranges | nothing |
| `.agentcontrol/reviews/README.md` | where bot-posted review bodies are staged | nothing |
| `docs/runbooks/development-v1-review.md` | the review process | nothing |
| `docs/development-v1.md` | landing page with the native workflow badge | badge URL |

Every `uses:` must be pinned by full commit SHA; the org enforces it and
Preflight's actionlint checks it.

Labels the process uses (create with `gh label create`): `review:mechanical`,
`review:standard`, `review:deep`, `review:requested`, `review:changes-required`,
`review:converged`, `risk:security`, `risk:durability`, `risk:concurrency`,
`risk:ci-control`, `risk:deployment`, `workflow:in-progress`, `workflow:blocked`.

### Owner and reviewer completeness contract

Install the [AGENTS.md Issue Completeness contract](../../AGENTS.md#issue-completeness)
and the [PR lifecycle skill](../../.agents/skills/pr-lifecycle/SKILL.md#issue-completeness-and-independent-review)
with the process documentation. They govern pre-PR readiness even where an
older walkthrough starts at draft creation. Use the skill's compact owner and
reviewer evidence tables; copying workflows alone does not establish this
process requirement.

| Review tier | Scope | Required CLEAN reports on the same candidate SHA |
| --- | --- | --- |
| LOW | Docs/tests-only, non-gating CI configuration, dependency bump, or small isolated non-safety fix with no HIGH concern | One Sol |
| HIGH | Camera, roof, safety, interlock, durable-state, lifecycle, concurrency, recovery, security, merge-gating, data-migration, or cross-component; when unsure, HIGH | Sol and Opus |

For each change use the stricter tier assigned by common policy and this
table; SkyMonitor's named Sol/Opus reviewers apply to that tier. Common policy
classifies ordinary behavior/API changes, policy text, CI trust and enforcement
as HIGH. HIGH concerns override LOW categories. Apply this at each formal
review stage after draft checks pass on the exact head; profiles and the A/B/C/M validation ladder do not replace reviewers.
Humans/bots, an availability waiver, elapsed time, or the legacy correction cap
cannot substitute for the required named CLEAN reports. Only High/Medium
review findings block; Critical is High. Kepler tracks Lows through follow-ups
and uses [rolling Low batches](../planning/agent-execution.md#rolling-low-batches)
after Ready. Incompleteness or missing required evidence is always at least Medium,
never Low or deferrable. Required tests and CI remain separate gates.

1. The owner reads the original GitHub issue, all discussion and acceptance
   criteria, governing specifications, and approved scope decisions. Roy's
   latest instructions win conflicts. Map every in-scope requirement to
   implemented behavior and local behavioral evidence at the candidate SHA,
   including normal, negative, failure, cancellation, recovery, durable-state,
   and interaction cases, with explicit N/A reasons where inapplicable.
   Tests/criteria derived only from the implemented behavior are
   insufficient. Preserve assigned HIGH/LOW tiers and their validation depth.
2. Prove resolution before requesting independent formal review. The reviewer
   independently reads the original sources as well as the implementation and
   evidence, and reports completeness, supporting evidence, and every uncovered
   requirement. For each requirement the reviewer independently checks normal,
   negative, failure, cancellation, recovery, durable-state, and interaction
   evidence or the explicit N/A reasons. A focused interaction review alone
   cannot establish full issue resolution. A draft requires completed scope,
   local validation and evidence; review follows passing draft checks.
3. Missing in-scope behavior or required evidence means `CHANGES REQUESTED` and
   return to implementation, never a silent Low deferral. Keep or return any
   existing PR to draft through Kepler; do not advance CI/queue.
   The loop is reject -> implementation -> local tests/evidence -> draft checks
   on the new head -> independent formal review. Formal review, green CI, coverage, and
   code-only CLEAN verdicts cannot carry implementation completeness.
4. Distinguish existing bugs, test gaps, fix-introduced regressions, and
   mechanical-only invariants in the evidence. Report missing hardware/state
   and remaining validation to Kepler/Roy; never assert unobserved passes.
   Required acceptance remains blocked until evidenced or explicitly re-scoped
   by Roy. Preserve accepted coverage exceptions.
5. Accurately describe an authorized partial slice and track its remaining
   requirements. Keep the parent issue **OPEN** until its full scope is done;
   avoid automatic parent-closing references. Hand off candidate SHA, changed
   files, evidence, and limitations.
   Stop at that handoff; Kepler alone owns PR/readiness/reviewed-head/queue writes.

For the operated merge queue, eligibility attaches to the **CURRENT PR
HEAD SHA**, not the target-branch tip or temporary group commit. Tip-behind
or age alone does not invalidate head reviews, block submission/resubmission,
or require automatic base-only synchronization or re-testing against latest
`development/v1`. Roy deferred a stricter latest-base pre-submit policy:
monitor merge queue and CI first; adopt stricter policy only if evidence shows
a need and Roy authorizes it. Actual CONFLICTING merges and real product
conflicts still require resolution; resulting head changes need applicable
local tests and independent review. Group CI handles combined integration.
Completeness and required formal reviews remain mandatory. This
documentation does not enable the queue or add executable CI, coverage, or
test-harness enforcement.

### Operated queue and separate fallback

Kepler creates/maintains the draft after the complete local handoff, obtains
required formal reviews after draft checks pass on the exact head, and marks
ready only after convergence. After fresh
required CI, Kepler revalidates the **CURRENT PR HEAD SHA**, completeness,
required formal CLEAN reports (LOW: Sol; HIGH: Sol and Opus on that SHA),
passing required checks, and resolved conversations. An existing diff approval
may carry through a verified clean merge-only sync from `development/v1`.
Kepler alone [publishes the verified status](development-v1-merge-queue.md#publish-review-approval)
on the current head, then calls GraphQL `enqueuePullRequest`
with `expectedHeadOid` bound to it and verifies queue admission. Queue CI tests
combined integration. Actual conflicts or PR edits require the applicable
implementation/tests/reviews before Kepler advances them.

Under the operated queue, `gh pr merge --merge` warns and **does not enqueue**.
The [Kepler queue procedure](../../.agents/skills/pr-lifecycle/SKILL.md#keplers-operated-merge-queue-route)
uses GraphQL. Direct merge or auto-merge is a separate Kepler-only fallback
when the queue is unavailable or an operator explicitly selects it; it retains
the same completeness, named-reviewer, check, and conversation requirements.
Neither fallback nor queue admission imposes the deferred latest-base
submission/resubmission policy. No coding thread performs either route.

## 7. Prove it before calling it done

In this order, because each step depends on the last:

1. For the setup-verification change, first satisfy the completeness contract
   above with candidate evidence. Kepler opens a trivial draft PR to
   `development/v1`. Hosted Preflight passes on its exact head before formal
   review; Build and Unit starts after review and the ready transition.
   Confirm the job's `runner_group_name`.
2. `gh workflow run agentcontrol.yml -f operation=verify-identity`. The summary
   must show the App slug and that the token sees exactly this repository.
3. Commit a review body under `.agentcontrol/reviews/PR-<n>-R0-<head8>.md`,
   dispatch `post-review`, confirm the comment author is `hvo-agentcontrol[bot]`.
   Delete the file before marking ready. These are Kepler's setup-verification
   operations. If staging/deletion changes the candidate SHA, obtain applicable
   local evidence and the required tier's reviews on that new candidate before
   advancement; never carry old CLEAN reports or the gate to a new head.
4. Kepler revalidates, publishes the reviewed-head gate, and enqueues through
   GraphQL using the operated route above. Kepler monitors queue CI/merge and
   the push run on `development/v1`; use direct/auto-merge only as the explicitly
   selected fallback.
5. `gh workflow run promote-main.yml`. Confirm a draft promotion PR opens,
   authored by the bot. After review and operator authorization for the promotion
   window, mark it ready and verify `main`'s full pipeline. Merge only when green,
   using a merge commit. Return deferred or stale promotions to draft.

## 8. Known follow-ups

- After a merge-commit promotion, `main` is one commit "ahead" of
  `development/v1` (the merge commit). The promotion workflow's behind-check
  halts on this until it learns to recognise its own merge commits; tracked on
  SkyMonitor.
- `resolveReviewThread` is refused for App installation tokens even on threads
  the App authored. The reviewer's `VERIFIED_*` comment is posted by the bot;
  the operator resolves the thread.
- Repositories with private data that must stay private need the org on Team
  before transfer, or they lose branch protection on arrival.
