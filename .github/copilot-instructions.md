## PrintFarmer Agent Instructions

PrintFarmer is a two-tier 3D printer farm management system:

- Backend: C#/.NET API and services in `src/`.
- Frontend: React TypeScript app in `src/Web/ReactApp/`.
- Mobile: SwiftUI iOS app in `mobile/` (Xcode project, shares the API with the React frontend).
- Database: EF Core with SQLite for local development and PostgreSQL/SQL Server support for deployments.
- Real-time updates: SignalR hubs for printer and slicer events.
- Slicing: OrcaSlicer and PrusaSlicer worker services plus slicer-host APIs.

Use these instructions for durable repo conventions only. Prefer the specialized skills for detailed workflows:

- API/container debugging: `.github/skills/api-debugging/SKILL.md`
- Build and test validation: `.github/skills/testing/SKILL.md`
- OrcaSlicer profile lookup issues: `.github/skills/orcaslicer-profiles/SKILL.md`
- OrcaSlicer upgrades: `.github/skills/orcaslicer-upgrade/SKILL.md`
- PR issue-linkage: `.squad/skills/pr-issue-linkage/SKILL.md`

## Working Directories

Always run commands from the directory expected by the tool:

| Work | Directory |
|---|---|
| Git commands | repo root |
| .NET restore/build/test/format | `src/` |
| React npm commands | `src/Web/ReactApp/` |
| Xcode / swift / fastlane (iOS app) | `mobile/` |
| Docker deploy scripts and compose | repo root |

Do not rely on the terminal's current directory. `cd` explicitly before running commands.

## Validation Commands

Use the smallest validation that covers the change. For broad or cross-layer changes, run both backend and frontend checks.

Backend:

```bash
cd src
dotnet restore ./farm-web.sln
dotnet build ./farm-web.sln -c Debug
dotnet test ./farm-web.sln -c Debug --no-build --settings ./vstest.runsettings --blame-hang --blame-hang-timeout 10m --blame-hang-dump-type mini 2>&1 | tee /tmp/printfarmer-dotnet-test.log
dotnet format ./farm-web.sln --verify-no-changes
```

The full-solution `dotnet test` run is bounded by `src/vstest.runsettings`
(overall session timeout) plus `--blame-hang-timeout` (per-testhost hang
detection with a diagnostic dump) so a stalled test project fails loudly in
minutes instead of hanging indefinitely — see issue #2013 and
`docs/TESTING_PATTERNS.md#bounded-test-execution`. Some `Farm.Web.Api.Tests`
failures on a local macOS host are environment-only (unsupported artifact
leases, unprovisioned PostgreSQL/SQL Server env vars, a SQLite collation
quirk); do not try to force those to pass locally, see the same doc section
for the rationale.

The CI `dotnet-format` job enforces `dotnet format --verify-no-changes`. Run it
locally with .NET SDK 10.0.200 or newer: 10.0.1xx formatters ignore diagnostic
suppressors and report false `VSTHRD200` errors on xUnit test methods. See
`docs/CI.md#formatter-sdk-requirement`.

Frontend:

```bash
cd src/Web/ReactApp
npm install
npm run build
npm run test:coverage 2>&1 | tee /tmp/printfarmer-react-coverage.log
npm run lint
```

Rules:

- Do not cancel long-running restore/build/test/format commands; use generous timeouts.
- Capture long test output with `tee` and inspect the log instead of rerunning tests just to see failures.
- New warnings introduced by the current change are blockers. Existing warnings in untouched code are not a reason to widen the task unless the user asks for warning cleanup.
- If a build, test, or deployment fails, fix the failing step and rerun only the relevant failed validation.

## Local Development

Run local development natively, not in Docker:

- API: `cd src && dotnet run --project ./api/Farm.Web.Api.csproj`
- React: `cd src/Web/ReactApp && npm run dev`
- API URL: `http://localhost:5245`
- React URL: `http://localhost:3000`
- Health checks: `http://localhost:5245/healthz` and `http://localhost:5245/health`

Keep API servers and test commands in separate terminals or background processes. Verify the API is running before endpoint testing.

## Mobile App

The SwiftUI iOS app lives in `mobile/` and was merged in from `OlyForge3D/PFarm-Ios`. It targets iOS 17+ (Swift 5.9+). Architecture is MVVM + repository pattern.

API integration:

- The app supports multiple registered servers. `PRINTFARMER_API_URL` seeds/overrides
  the initial development server; for local PrintFarmer dev, use
  `http://localhost:5245` so it matches the .NET API. Legacy `pf_server_url`
  installs migrate into the registry on first launch.
- The mobile app consumes the same `/api/*` JSON contract as the React frontend — camelCase property names, string enums (see Serialization Rules below). Do not introduce mobile-only DTOs unless absolutely required; extend the shared API instead.

Common commands (start at the repository root). Use Xcode 27.2 build 27B52 on macOS 27.x;
the shared resolver approves only the standard iOS 27.2 runtime
(`com.apple.CoreSimulator.SimRuntime.iOS-27-2`, build 24B8117). Install that runtime in
Xcode Settings > Components and create an available matching simulator. It fails
before tests if no approved destination exists. The visual catalog and App Store
captures use the same toolchain. Distribution archives use
`xcode-27` with Xcode 27.2 (27B52) and the iPhoneOS SDK 27+ guard. Python 3 is
required; no GitHub Actions state is needed locally. The
[exploratory mode](../mobile/README.md#local-exploration-on-macos-27)
uses the same test toolchain but marks the run as ineligible for acceptance.

```bash
cd mobile
(
  set -euo pipefail
  mkdir -p build
  run_dir="$(mktemp -d "$PWD/build/unit-tests.XXXXXX")"
  xcodebuild -version | tee "$run_dir/xcode.log"
  git rev-parse HEAD | tee "$run_dir/commit.log"
  simulator_udid="$(../scripts/ci/resolve-ios-simulator.sh --udid 2>"$run_dir/destination.log")" ||
    { cat "$run_dir/destination.log" >&2; exit 1; }
  cat "$run_dir/destination.log"
  xcrun simctl list runtimes -j > "$run_dir/runtimes.json"
  xcrun simctl list devices available -j > "$run_dir/devices.json"
  python3 scripts/run-tests.py -- test -scheme PrintFarmer \
    -destination "platform=iOS Simulator,id=$simulator_udid" \
    -only-testing:PrintFarmerTests -parallel-testing-enabled NO \
    -resultBundlePath "$run_dir/UnitTests.xcresult" \
    2>&1 | tee "$run_dir/test.log"
)
```

For release packaging, separately run:

```bash
cd mobile
fastlane beta   # release pipeline
```

For focused snapshots select
`-only-testing:PrintFarmerTests/PrinterDetailControlsSnapshotTests`; for XCUI
select `-only-testing:PrintFarmerUITests/<Suite>`. See
[mobile testing guidance](../mobile/AGENTS.md#simulator-testing) for separate
iPhone/iPad evidence and environmental-drift diagnosis. Do not re-record PNGs,
loosen strictness or add skips to compensate for runtime drift.

Test suites: `PrintFarmerTests` (unit) and `PrintFarmerUITests` (UI). The app has its own `mobile/squad.config.ts` and `mobile/AGENTS.md` for agent guidance, and shares the consolidated release pipeline with the main app. See `mobile/README.md` for full setup details.

## Architecture Invariants

- The React app talks to the API at port 5245 in local development.
- The iOS app in `mobile/` consumes the same `/api/*` contract as the React frontend; both must remain compatible with the backend's camelCase + string-enum serialization.
- In microservices deployments, slicer routes are handled by slicer-host on port 5246 and routed by nginx.
- Docker is for deployment, not normal local development.
- Backend plugins contain backend-specific clients, validators, and discovery probes.
- The discovery framework interfaces live under `src/discovery/`; concrete probes live in backend plugin projects.

Route ownership in microservices mode:

| Service | Routes |
|---|---|
| Main API | Most `/api/*` endpoints |
| Slicer host | `/api/workers`, `/api/slicers`, `/api/slicer`, `/api/slice`, `/api/3d-models`, `/api/artifacts`, `/api/admin/slicer`, `/hubs/slicer` |

## Admin And Settings Surface

The admin and settings UI is a single URL-driven React shell that reads its layout from
the current `?scope`, `?tab`, and `?sub` search params. See
`docs/SETTINGS_ARCHITECTURE.md` for full detail; the rules that most often bite agents:

- **Three routes, three scopes.** `/settings` renders the `user` scope (any authenticated
  user). `/admin/settings` renders the `system` scope and `/admin/manage` renders the
  `admin` scope (both `farm_admin` only). `/admin` itself is the Admin Control Center hub
  and is not a shell route.
- **URL contract.** `?scope`, `?tab`, `?sub`, `?q`, and `?field` fully describe the
  current page. Exactly ONE `<SettingsPage>` mounts at a time.
- **Save is per-group.** `POST /api/settings/{keyName}` saves one settings section. There
  is no "Save All" button in the UI; the batch `POST /api/settings` endpoint and its API
  wrapper `saveAllSettings` are dead code from a UX perspective (tests explicitly assert
  the wrapper is not called on save). Do not add a Save-All button.
- **Navigation is canonical-only.** When a React route changes, update every internal
  caller and affected test in the same change. Do not add bookmark-compatibility aliases
  or a redirect registry.
- **Palette is global.** `GlobalCommandPaletteProvider` is mounted in `Layout.tsx`, so
  `Ctrl+K` (or `Cmd+K`) works on every authenticated route, not just settings.
- **Palette deep-links are section-qualified.** `?field=Section.Property` (e.g.
  `?field=SystemLog.Enabled`) — `Enabled` alone appears on 13 settings classes so a bare
  property name resolves to the wrong row.
- **⚠️ Essential-manifest gotcha.** `src/Web/ReactApp/src/features/admin/settings/essential-manifest.ts`
  keys off the backend `SectionName` and `JsonPropertyName`. **Renaming either silently
  demotes the property from Essential to Advanced** without any build error or warning.
  If you rename a settings section or property, update `essential-manifest.ts` in the
  same PR.
- **Admin overview.** `GET /api/admin/overview` aggregates existing `HealthCheckService`
  results into subsystem tiles plus a ranked attention list. It is `farm_admin`-only,
  has an 8s timeout, never returns 500, and serializes `SubsystemStatus` and
  `AttentionSeverity` as string enums via `JsonStringEnumConverter`. To add a new tile
  or attention item, register the probe with the existing `comprehensive` health check
  and update `AdminOverviewService`.

## Epic Dependency Definition Of Done

Any agent creating or revising a `type:epic` issue must declare exactly one
`epic-child-plan` HTML comment: `draft`, `empty`, or `finalized #123 #124`
(with the actual implementation children). Finalize the list before treating the
epic as ready, link every child as a GitHub sub-issue, and create every blocking
relationship as a machine-readable dependency API edge, then read both back.
Contextual issue references are not child declarations. Missing markers or native
links for finalized children fail verification, including zero linked children.
Draft status does not waive checks on existing links. Use
`.github/skills/epic-dependencies/SKILL.md` for exact marker syntax, migration of
unmarked epics, flat-graph opt-out, first-wave declaration, and verifier.
The verifier supplies issue-level feedback, not a PR merge gate.

## Issue Dispatch Protocol

Before any coordinator or Ralph session selects, claims, or dispatches issue work, it
must read and follow `.squad/ralph-instructions.md`, including "Claim before
starting", Host Limits, and the round report. Only `squad watch --execute` loads that
file today, so in-app sessions otherwise skip it (bradygaster/squad#2233). Remove this
section once upstream loads the file for every coordinator session.

## Readiness and Merge Review Gate

**Draft PRs may open early; review gates readiness and merge, not PR creation.**
Before marking ready or merging, satisfy [Risk-Based Review Scope](#risk-based-review-scope),
required CI, and verified current-head evidence. The historical status context
`squad/pre-pr-verdict` remains unchanged for branch-protection compatibility.

### Scope: the gate applies to `squad`-labelled PRs only

The `squad/pre-pr-verdict` status is evaluated **only** for pull requests carrying the
bare `squad` label. Everything else — Dependabot bumps, hand-written maintainer PRs,
fork contributions — reports `NOT_APPLICABLE @ <sha12>: not a squad PR (no 'squad'
label)`, a green, non-blocking status.

**Squad agents MUST apply the `squad` label when opening a PR.** `.github/workflows/squad-review-verdict.yml`
also applies it automatically, in the same run that evaluates the gate, when the PR
author resolves to a roster member — but identity resolution fails on roughly a third of
PRs, so do not rely on it. Automatic labelling never applies to a fork, and never trusts a
`Squad-Author:` line naming someone outside the roster: both the PR body and the branch
name are attacker-controlled on a fork, so neither may move a PR into scope. Applying the
label by hand needs write access. See § "PR creation: tool preference" below for exactly
how to apply it depending on which creation path is used.

An administrator's override does not apply to an out-of-scope PR and does not need to:
the override exists to clear a `BLOCKED` status, and `NOT_APPLICABLE` is green, so an
administrator can merge such a PR directly at any time. What it cannot do is authorise
the *unattended* merger — to hand a PR to Ralph, label it.

> **⚠️ Opt-in scoping is only safe because of one coupling: no `squad` label means no
> gate *and* no unattended merge.** Ralph merges only `squad`-labelled PRs, so a
> forgotten label costs a manual merge — it can never produce an unreviewed
> auto-merge. **If Ralph's merge scope is ever widened beyond the `squad` label without
> widening the gate first, this scope check becomes a security hole.** The coupling is
> restated at each implementation site: `squadScopeLabel` in
> `scripts/ci/squad-verdict-gate.mjs`, the scope check in
> `.github/workflows/squad-review-verdict.yml`, the exit-4 comment in
> `scripts/ci/verify-squad-verdict.mjs`, and `.github/ralph-reference.md`.

Note the bare `squad` label is the scope marker. A `squad:{member}` label is an
*assignment* label and does not put a PR in scope.

> **⚠️ This is a quality gate, not an independence gate.** Every squad agent — reviewers
> and authors alike — runs under the repository owner's authority and acts through the
> owner's token. Bishop reviewing Lambert's work is therefore the owner reviewing the
> owner's own work. It is genuinely useful (a second agent with fresh context catches
> what the author re-reading its own output misses), but it is **self-attested review**:
> it provides **no separation of duties**, satisfies **no four-eyes requirement**, and
> must never be presented as independent approval. The owner has accepted this trade
> deliberately for single-maintainer operation — see issue #1310 and § "Repository
> verdict evidence".

**Push early and often until a PR is open.** While a branch has no open PR, publish
it with `git push -u origin <branch>` after the first meaningful commit, and push
again after each meaningful chunk of work, including the push that opens the draft
PR. **Pushing is not merging**: it does not open or authorize a PR,
request review, apply labels, authorize a merge, or bypass the readiness/merge
review gate.

**Once a PR is open, hold every push until every required reviewer approves.**
Review fixes, CI fixes, conflict resolutions, base-branch syncs, and further
implementation are committed locally and pushed only after unanimous approval of
that exact local head. See [Open-PR Push Hold](#open-pr-push-hold).

A session's worktree is destroyed when it is archived. Before ending a session or
archiving it, verify every intended commit is reachable from the remote branch
and report that remote branch/ref. No push is required before a commit exists.
A session holding unpushed commits for an open PR must stay active until they are
approved and pushed; see [Open-PR Push Hold](#open-pr-push-hold).

Early publication does not relax the review-SHA rules in § "Repository verdict
evidence"; rebases and force-pushes still supersede recorded reviews.

Flow:

1. Commit code to a feature branch. While no PR is open, push the branch for
   recovery. A draft PR may open immediately with the `squad` label and
   `Closes #N` references; after that, follow [Open-PR Push Hold](#open-pr-push-hold).
2. Classify the change using the risk-based review scope below. For a standard change,
   dispatch one qualified, non-author reviewer using a different model family from the
   implementation agent. For a high-risk change, select two of Bishop, Hicks, and
   Vasquez with distinct primary lenses as defined below.
3. The required reviewer or panel examines the branch. Agent review is self-attested,
   not independent approval.
4. If the required reviews approve without unresolved dissent, proceed to step 5.
   If REJECT or BLOCK, fix the code on the branch and re-request — subject to
   § "Post-Rejection Revision Ownership" below, which governs whether the original
   author may make that fix themselves. Once a PR is open, commit the fix locally
   and push only after every required reviewer approves the new local head, per
   [Open-PR Push Hold](#open-pr-push-hold).
5. Open a PR if none exists — see § "PR creation: tool preference" immediately below.
   Keep it draft until review, required CI, and current-head evidence pass.
6. Each required reviewer records their review as a PR comment in the
   canonical format below. The `squad-review-verdict.yml` workflow re-evaluates
   automatically on every PR comment and review; a push or label change does not
   trigger it (issue #4039). After moving the head, re-run it with a comment or
   `gh workflow run squad-review-verdict.yml -f pr_number=<N>`; until then the
   required status is missing for the new head, which blocks merge. Verify before marking ready
   and again before merge; merge with `--match-head-commit <reviewedHeadSha>`.

An authenticated exact-head owner override can authorize readiness/merge without
the review quorum; it does not waive required CI or erase dissent.

### PR creation: tool preference

**When running as a Copilot CLI session-backed agent, prefer the app's
`create_pull_request` tool over `gh pr create` to open the PR.** The app tool links the
new PR to the current session so it appears in the app's UI (sidebar, PR status, etc.); a
PR opened via `gh pr create` is invisible to that tracking and — confirmed on PR #1621 —
cannot be retroactively linked once created outside the app's own creation flow.

- `create_pull_request` has no label parameter, so immediately follow it with
  `gh pr edit <num> --add-label squad` to apply the required label — do not skip this
  step just because the tool doesn't expose it directly.
- Fall back to `gh pr create --label squad` directly only when the app tool is
  unavailable (non-session environments) or fails outright, or for the cross-account /
  fork scenarios covered by `.copilot/skills/gh-auth-isolation/SKILL.md` (targeting an
  upstream repo from a personal fork under a different `gh` identity — the app tool only
  targets the current session's own branch/repo).
- Either path still requires `Closes #N` in the PR body per § "Pull Request Issue
  Linkage" below — the tool choice doesn't change the issue-linkage rules.

Reviewer count is determined by the risk-based review scope below.

### Post-Rejection Revision Ownership

**This section is the canonical definition of who may revise an artifact after a
reviewer rejects it. Every other mention of revision ownership in this repository —
including `.github/skills/reviewer-protocol/SKILL.md` — must link here rather than
restate the rule, so the two cannot drift apart again.**

**Self-revision is permitted by default.** When a reviewer rejects work (REQUEST_CHANGES
or BLOCK), the original author fixes the code on the same branch and re-requests review,
per step 4 above (on an open PR, as local commits held under
[Open-PR Push Hold](#open-pr-push-hold)). This is the normal path and requires no special invocation — it is how
most rejections in this repository are resolved, and it is faster and keeps context with
the agent that already has it.

**Strict lockout is reviewer-invoked, not default-on.** A reviewer who judges that
self-revision would perpetuate a defensive feedback loop — rather than genuinely fix the
issue — may explicitly invoke lockout instead of a plain rejection, for example by stating
"a different agent must revise this" or "escalate to someone else." Only that explicit
invocation triggers the rules below; a bare REQUEST_CHANGES/BLOCK does not. This is what
happened in PR #1619's round 5: five earlier rounds ran as ordinary self-revision, and
lockout activated only when a reviewer chose to invoke it.

Once invoked, the following apply to that artifact:

1. **The original author is locked out.** They may not produce the next version of that
   artifact, and may not contribute to the revision as co-author, advisor, or pair — the
   revision must be independently produced by a different agent.
2. **The Coordinator enforces this mechanically.** Before spawning a revision agent, it
   verifies the selected agent is not the locked-out author, and refuses (asking the
   reviewer to name someone else) if it is.
3. **Lockout scope is per-artifact.** The original author may continue unrelated work; the
   lockout does not follow them elsewhere.
4. **Lockout compounds on repeated rejection.** If the revision produced by the new agent
   is also rejected, that agent becomes locked out too, and a further different agent must
   take the next revision. Each rejection can add one more locked-out agent to the set for
   that artifact — this is what carried PR #1619 from round 5 (original author locked out)
   through round 6 (second agent rejected and locked out) to round 7 (third agent, clean).
5. **Roster exhaustion escalates to the user.** If every eligible agent has been locked out
   of an artifact, the Coordinator must escalate to the user rather than re-admitting a
   locked-out author. This is the natural end state of compounding lockout on a small
   roster, so a long adversarial cycle can reach it — whether it has depends on whether
   lockout was ever invoked for that artifact, per the default-on/reviewer-invoked
   distinction above.

See `.github/skills/reviewer-protocol/SKILL.md` for the Coordinator-facing mechanics,
examples, and anti-patterns that operationalize these rules once lockout is invoked.

### Delta-Only Panel Rereview

This is the canonical scope for follow-on panel rounds after REQUEST_CHANGES or
BLOCK, both before PR creation and on an open PR. The initial round reviews the
full proposed change. Subsequent rounds review **only the revision delta**, not
the entire original change set again.

- Dispatch each reviewer with their last reviewed/rejected full head SHA, the
  new full head SHA, prior findings, and the author's correction summary. Reuse
  the previous `Squad-Head-SHA` (or the pre-PR review output); do not invent a new
  verdict field. A reviewer who missed a round uses their own last reviewed SHA,
  not another reviewer's newer baseline.
- **Continuation first:** resume the same reviewer session when it supports
  follow-up. Otherwise supply its compact immutable checkpoint, not the entire
  transcript or repeated full personas/checklists. A one-shot reviewer receives
  a new task with that checkpoint and the applicable read-only contract.
- Inspect `git diff <last-reviewed-sha> <new-head-sha>` (two endpoint trees, not
  a merge-base/three-dot diff), plus enough surrounding code, callers, and tests
  to assess the correction and regressions it introduces. Account for **every**
  change in that range, including incidental edits, reverts, conflict resolutions,
  and rewritten history; do not limit the diff to the author's claimed fixes.
  Do not reopen unchanged portions of the original change as a new full review.
- Preserve unresolved prior findings until the correction addresses them. A
  replacement reviewer uses the prior review and its baseline as handoff context.
  If that evidence or either commit is unavailable, report the missing baseline
  and recover it before proceeding; do not silently substitute a full rereview
  or an empty diff.
- Each required reviewer posts a fresh verdict with `Squad-Head-SHA` equal to the
  **new current head**, describing the compared SHAs and finding dispositions in
  ordinary prose after the canonical record. A delta-only review is still a
  current-head verdict, not permission to reuse a stale approval. On an open PR
  the new head is a local commit until every required reviewer approves it;
  record verdicts as described in [Open-PR Push Hold](#open-pr-push-hold).

Reviewer count is determined from the full PR change by
[Risk-Based Review Scope](#risk-based-review-scope), never from the smaller delta.
The pure-sync carry-forward exception remains available for code reviews only;
the additional design-reviewer verdict must always name the exact current head. Owner approval
precedence is defined in [Repository verdict evidence](#repository-verdict-evidence).

### Open-PR Push Hold

This is the canonical rule for pushing to a branch that has an open PR, draft or
ready. Every push restarts CI, including iOS runs that can take hours, and
supersedes exact-head verdicts; pushing fixes before reviewers agree multiplies
CI runs and rereviews.

**Nothing is pushed to an open PR's branch until every required reviewer approves
the exact commit being pushed.** Every head movement counts: review fixes, CI
fixes, conflict resolutions, syncs from the base branch, and implementation
commits made after the draft PR opened. The push that first opens the draft PR is
not held, and the readiness and merge gates (required CI, exact-head verdicts,
resolved threads) are unchanged. An owner override for readiness or merge does
not authorize a push before unanimous approval.

1. Make the change and commit it locally. Do not push. Add commits rather than
   amending, rebasing, or squashing during the loop, so every SHA a reviewer
   examined stays an ancestor of the pushed commit and remains a usable delta
   baseline.
2. Ask every required reviewer for a [delta-only rereview](#delta-only-panel-rereview)
   from that reviewer's own last reviewed SHA to the new local head. Required
   reviewers are the quorum for the full PR change at the new local head under
   [Risk-Based Review Scope](#risk-based-review-scope), plus the design reviewer
   when that full change is UI scope (`isUiPath`). The author session that holds
   the commits dispatches the round, so reviewers can read them (for example,
   `task` reviewers in the author's worktree); a reviewer that cannot read them
   reports a blocker, and the author does not push to give access. A newly
   required reviewer who has never reviewed this PR starts with the full change.
   For a base-branch sync, review the complete delta, including the merge
   commit, conflict resolutions and interactions with incoming changes.
3. If any reviewer requests changes, return to step 1. Repeat until every
   required reviewer approves the same local head with no unresolved dissent. An
   approval of an earlier local SHA does not cover later local commits.
4. Only then push that exact commit, never a force push. Use
   `git push origin <approved-sha>:refs/heads/<branch>` and confirm
   `git ls-remote origin refs/heads/<branch>` reports the approved
   SHA. Retry a failed push only with that unchanged SHA. If the push is rejected
   because the remote moved, or the remote head differs, the approvals do not
   cover the result: fetch, and bring the remote change through this loop as a
   new delta.

**Recording verdicts.** Each verdict names the full SHA its reviewer examined;
never post a verdict for another SHA or move one to a new SHA without a fresh
review. Keep each local decision and full SHA in the reviewer's checkpoint.
Post a canonical `<!-- squad-verdict -->` approval only after step 4
confirms that exact SHA is the remote head, never before the push. Post a
canonical rejection as soon as it is given, including one for a local-only SHA:
it does not count while that SHA is not the live head, but it binds if that
exact commit ever becomes the live head, so dissent is never hidden. Record the
finding in the ledger and the reviewer's checkpoint as usual. Posting a comment
triggers `squad-review-verdict.yml`; a push does not, so if no verdict comment
follows the push, re-run it with
`gh workflow run squad-review-verdict.yml -f pr_number=<N>`. SHA binding is
unchanged: apart from the existing pure-sync carry-forward (code-review records
only; design evidence never carries), a record counts only
while its SHA equals the live head, and any later head movement supersedes it.
The carry-forward is not permission to push an unapproved sync.

**Automation pushes are pushes.** A sync or fix pushed by a Ralph-dispatched
session, Agent merge, GitHub's update-branch (the **Update branch** button,
`gh pr update-branch`, or the REST `pulls/{number}/update-branch` endpoint), or any
other automation follows the same rule. Do not use update-branch on an open PR:
it creates an unreviewed commit directly on the remote. When the
[overlap-only landing check](skills/pr-landing/SKILL.md#procedure) requires a
sync, do it locally and bring the merge commit through the loop. Do not use
Agent merge or any other automation in a mode that can push fixes or syncs
without unanimous approval of the exact local commit.

**Evidence that exists only after a push.** Required CI, iOS captures and other
workflow artifacts, and the verdict status exist only for pushed commits. Before
requesting review, run the closest local validation, including refreshed local
[UI visual evidence](#ui-visual-evidence) for the new local head when it changes
rendered UI. Do not push speculative or "try CI" commits to an open PR. When
anyone finds a defect in the already-pushed head (a reviewer, CI, the author's
local validation, an automated review, or a human comment), first make the live
head fail closed: return a ready PR to draft (`gh pr ready --undo`) and have a
required reviewer confirm the defect and post a canonical `REQUEST_CHANGES` naming
the live SHA. That record may be skipped only while a red required check on the
live SHA blocks merge; post it if that check turns green with the defect still
present. Draft alone is insufficient because automation can mark a PR ready. Fix
it through the same loop: commit locally, obtain delta-only rereview, and push
after unanimous approval.

**Unpushed work is not durable.** Held commits exist only in the session's
worktree. A session must not end, be archived or released, or sit idle with
unpushed commits; it stays active until they are approved and pushed. If it must
pause (for example under a host limit), it keeps its worktree and its report names
the branch, the unpushed local SHAs, and the pending reviews. Resume it only by
messaging that same session; do not start a replacement from the remote branch
unless the previous session is confirmed gone with no unpushed commits. If the
hold cannot complete, escalate to the owner instead of pushing unapproved commits
or discarding the worktree.

### Findings and Reviewer Checkpoints

The coordinator maintains one deduplicated finding ledger in the issue/PR thread.
Assign a stable ID (for example `R2886-01`) to each distinct failure scenario;
reuse that ID across reviewers and rounds. Each entry contains severity
(Critical/Major/Minor/Nit), evidence/location, failure scenario, fix owner,
closure criteria, status (open/fixed/verified/overridden), and the reviewer
responsible for verifying closure. Merge duplicates by linking IDs, not by
discarding evidence. Style-only nits do not block.

After each round, append a compact immutable per-reviewer checkpoint after the
canonical verdict in ordinary prose: reviewer and primary lens; reviewed full
SHA and comparison baseline; inspected scope; unresolved finding IDs with their
failure scenarios and closure criteria; finding dispositions and evidence;
relevant test evidence; remaining risks; and continuation/session handle when
available. Store it in the issue/PR thread (pre-PR output may be attached there).
Never edit a prior checkpoint to advance its baseline; append a new one. The
coordinator copies all unresolved findings into every follow-on packet.

A checkpoint is handoff context, not merge evidence. Every follow-on reviewer
still accounts for the complete per-reviewer prior-SHA -> new-head delta and
issues fresh current-head evidence. If a replacement cannot recover its
predecessor's checkpoint/commits, report the blocker and recover them first.
An owner override marks dissent overridden, never verified or withdrawn; retain
the original finding, rejecting reviewer, and authorization SHA in the ledger.

### Risk-Based Review Scope

**This section is the canonical definition of reviewer count. Every other mention of reviewer
count in this repository must link here rather than restate it, so the definition cannot drift.**

**Standard and documentation-only changes require ONE reviewer. High-risk changes require TWO
qualified reviewers from Bishop, Hicks, and Vasquez, with distinct primary lenses.**
Standard review must be performed by a qualified non-author reviewer
using a model from a different family than the implementation agent. Model diversity is a
dispatch requirement, not GitHub-verdict evidence: canonical records do not contain a
trustworthy model attestation. This changes reviewer **count**, not review **rigour** — a single
reviewer still performs a real review and can still REJECT.

**Additive UI design review.** A UI-touching squad PR also requires an
`APPROVE` from the dedicated `design-reviewer`, in addition to the code-review
quorum above. Code approvals alone or design approval alone never suffice.
The shared `scripts/design/ui-paths.mjs` `isUiPath(path)` policy determines UI
scope; evaluate both `filename` and `previous_filename` for renames. Design
artifacts, configuration, and path-policy changes are scoped by that same
policy, not a duplicate allowlist. Incomplete, truncated, or failed PR-file
lookups cannot prove scope and block the gate.

The design reviewer records the same visible canonical `<!-- squad-verdict -->`
comment with `Squad-Reviewer: design-reviewer`, `Squad-Verdict: APPROVE` or
`REQUEST_CHANGES`, and `Squad-Head-SHA` equal to the **exact live head**.
Missing, stale, unauthenticated, or rejected design evidence blocks readiness
and merge. Design evidence **never carries across sync**, even when code review
can. The design reviewer must be a rostered identity and cannot review its own
UI PR; creating a label alone is not a substitute for team/label synchronization.
This is self-attested agent design judgment, not deterministic UI quality,
independent approval, or separation of duties.

Authenticated exact-head owner overrides retain their authority, including
over design dissent and missing design approval; preserve those in `dissent`
and `short` counts rather than claiming they were verified. Forks still accept
only native administrator approval. Non-UI quorum rules and the non-squad
`NOT_APPLICABLE`/no-unattended-merge coupling remain unchanged. The privileged
verdict workflow loads both the gate and shared UI policy from the trusted
default branch, never executes PR code, and uses the existing live write-access
authentication for design comments with no bot-identity exceptions.

**Deployment bootstrap.** If a new verdict workflow runs before its trusted
default-branch module exposes `designEvidenceVersion: 1`, it validates PR-file
completeness inline and conservatively requires additional exact-head design
evidence for **every** in-scope non-fork PR. It never imports PR-head code,
claims shared UI classification, or carries bootstrap reviews across sync.
Existing code quorum and authenticated owner overrides remain; owner audit
counts retain design dissent/shortfall. Operator premerge source-review evidence
is still required; rendered screenshots are not invented for policy-only work.
Once the module and shared policy land together on the trusted default branch,
normal UI-only scope resumes without a separate permissive status.

### UI visual evidence

Before opening a PR (including a draft) that changes rendered UI, the author
must start the affected app locally and capture the changed surfaces. Web
evidence requires browser screenshots at desktop and mobile widths. Native
iOS evidence requires local simulator screenshots when a simulator is available;
otherwise record the unavailable host/toolchain and the unverified surfaces,
not a substitute web screenshot. The manual iOS visual and accessibility catalog
is separate from PR evidence. A missing required web capture blocks opening
the UI PR. Attach the screenshots to the PR and identify the full source SHA,
route or screen, viewport or device, appearance, relevant state and observed
limitations. Use safe local test data; omit credentials and identifying farm
information, and do not operate real heaters or motion merely to stage a capture.

Refresh evidence when a later change affects the captured UI. Before ready/merge,
the design reviewer evaluates the supplied images alongside source, platform
authorities and the author's validation results. Missing required evidence or
a visible unresolved defect blocks approval. Reviewers remain source/evidence-only:
they do not launch apps, browsers, simulators, builds or tests. Supplied screenshots
are author evidence, not independent review, interaction proof or accessibility
certification. Report native unavailability explicitly in the verdict.

Shared UI classification also covers design policy, tooling and assets. A
policy/tooling-only change with no rendered product change must record visual
evidence as **not applicable**, with the reason; do not invent app screenshots
or waive its required source design review. A changed visual asset is not
policy-only just because the source detector cannot parse it. This is a required
author/reviewer workflow, not a claim that the deterministic scanner or commit
status can authenticate screenshot content.

**High-risk routing:** choose the two lenses most relevant to the full change:
Bishop owns integration/architecture (boundaries, persistence, cross-layer fit);
Hicks owns behavior/contracts/tests (observable behavior, compatibility, regression
evidence); Vasquez owns trust/failure/concurrency (authorization, fail-closed paths,
races and recovery). Each reviewer covers the complete assigned diff, emphasizing
their lens without ignoring critical findings outside it. Do not dispatch all three
for routine work or repeat identical reconnaissance.

Invoke the third reviewer only for disagreement, a critical finding, or unresolved
cross-domain risk. Record the escalation reason and adjudication in the ledger.
Escalation is process-level, not a new label or verdict field. The machine gate
accepts any two eligible panel approvals and **no accepted current-head rejection**,
including a rejection from the third reviewer or another qualified roster member.
Two or three approvals never erase active dissent: the rejecting reviewer must
update their verdict after closure, or the owner must explicitly override.

**Definition (allowlist).** A change is documentation-only when **every** changed path is prose,
unless a high-risk condition below applies:

- `**/*.md`
- `docs/**`
- `LICENSE` and similar top-level prose files

**Standard scope.** Non-prose changes are standard only for these vetted, known-low-risk
paths: `mobile/PrintFarmer/Views/PrinterView.swift`,
`src/Web/ReactApp/e2e/emulator/cameras.spec.ts`, and
`src/Web/ReactApp/src/components/PrinterCard.tsx`, unless they meet a high-risk condition
below. The enforced list lives in `scripts/ci/squad-verdict-gate.mjs`; do not infer
directory-wide allowlists from these examples. Mixed code/documentation changes use standard
review only when every non-prose path is one of those exact paths. Any unrecognized non-prose
path is high-risk.

**High-risk scope — always requires the elevated quorum.** This includes authentication,
authorization, identity, permissions or roles; security/privacy; EF migrations and persistent
data schema; deployment, Docker, Compose and infrastructure; CI/workflows and release scripts;
public API or serialization contracts; and all Squad/Ralph/governance or agent-instruction
changes. This includes the API wire models
`mobile/PrintFarmer/Models/FarmShape.swift` and
`src/Web/ReactApp/src/types/api.ts`; and security, threat-model, licensing, notice, copying,
code-of-conduct, or published API-contract prose. Dependency manifests and lockfiles are also
high-risk. The existing conservative author guard remains: if any of the three
eligible panel members authored a high-risk PR, block agent-only approval rather
than substituting another roster member; an exact-head owner override is available.

**Be conservative — when in doubt, use the high-risk panel.**

**How the gate automates this.** `scripts/ci/squad-verdict-gate.mjs` implements the allowlist
and the denylist, and takes the conservative reading of the safety-boundary carve-out. The
following **always** take the full gate, even when the only change is markdown:

- `.github/**` (in full — process configuration, not product documentation; it holds the
  merge-evidence rules the unattended merger itself obeys)
- `.squad/**`
- `.copilot/**`
- `.claude/**`
- `.cursor/**`
- `.agents/**`
- root-level agent-instruction, governance, or release files: `AGENTS.md`, `CLAUDE.md`,
  `GEMINI.md`, `COPILOT.md`, `.cursorrules`, `squad.config.ts`, `agentrc.config.json`,
  `skills-lock.json`, `VERSION`, `cliff.toml`, `.mcp.json`, and `.gitattributes`

Whether a given edit moves an agent's safety boundary cannot be judged from the path, so a
single review record must never be able to rewrite these. Prose is matched by extension
(`.md`, `.markdown`, `.rst`, `.adoc`, `.txt`). Static HTML design mockups under `docs/**`
and `mobile/docs/**` are also documentation; product workflows do not execute them. Other
non-prose assets under `docs/`, such as binary or image files, correctly take the full gate.
If a change is misclassified as full-gate, the cost is one extra review record; the reverse
would be a real review gap.

This list is exported from the module as `fullGatePrefixes` / `fullGateFiles`, and a test
asserts that this section enumerates exactly it — the code and this documentation drifted apart
once, which is how an agent-instruction file could have taken the one-reviewer path unnoticed.

**Who the single reviewer is.** Route to the reviewer whose domain the document actually
concerns — for example, Bishop for storage/integration docs, Hicks for testing and contract
docs, Vasquez for security and concurrency docs. **Default to the squad Lead (Dallas) when the
domain is unclear.** Everything else in this section — the verdict evidence rules, supersession
on head movement, and the reviewer session contract below — applies unchanged to the single
reviewer's verdict.

### Repository verdict evidence

> **⚠️ What a green `squad/pre-pr-verdict` actually means.** It means *a reviewer agent
> examined this exact commit and recorded its findings*. It is **self-attested**. It does
> **not** mean a second party approved the change, and it is **not** separation of duties,
> four-eyes, or an independent audit control. Every squad agent runs under the repository
> owner's authority through the owner's token, so agent review is the owner reviewing the
> owner's work. Do not cite this status as independent approval in a release note, audit
> response, or compliance artefact. The only status form that reflects a real
> authorisation by a distinct principal is `APPROVE (owner)`.
>
> This was a deliberate decision. The previous gate demanded a non-author administrator
> who does not exist, so it never once passed. Parker's analysis on issue #1310 showed
> that every alternative preserving genuine separation of duties needs a second human, a
> machine identity controlled by someone other than the owner, or a real independent CI
> adjudicator. None exists here, and manufacturing the *appearance* of independence
> (e.g. bot-hopping the dispatch so `github.actor` becomes `github-actions[bot]`) would
> be worse than no gate: false assurance. The owner chose the honest option — keep the
> controls that are real, and say plainly that independence is not one of them.

#### What keeps outsiders out — and why author authentication is mandatory

**Repository permissions are the control that prevents an outsider merging.** Only
`jpapiez` has write access to `OlyForge3D/PrintFarmer` and `OlyForge3D/PrintFarmerDesktop`.
The verdict gate is **not** that control and must never be described as if it were. Its job
is to establish that a review actually happened at the current head before Ralph merges.

But both repositories are **public**, and on a public repository **any GitHub user can
comment on a pull request** — no write access, no collaborator status, no permission at
all. Because Ralph merges autonomously using the *owner's* write access, a forgeable
record would effectively lend the owner's privileges to whoever forged it. The attack
chain that closes:

1. An outsider forks the repository and opens a PR containing malicious code.
2. The outsider posts a comment in the canonical record format: `APPROVE` at the PR's
   current head SHA.
3. Ralph sees "record present at current head, CI green" and merges it, unattended,
   into `development`.

That is an unauthenticated path from a stranger to the default branch. Author
authentication is therefore mandatory, not optional:

- **Write or better, verified live.** Every record's author is resolved through
  `GET /repos/{owner}/{repo}/collaborators/{login}/permission` at evaluation time.
  Only `admin`, `maintain`, `write`/`push` are accepted. `read` — which is what a
  non-collaborator returns on a public repository — and `triage` are rejected.
- **`author_association` is a pre-filter only.** `NONE`, `FIRST_TIME_CONTRIBUTOR`,
  `FIRST_TIMER`, `CONTRIBUTOR` and `MANNEQUIN` are rejected outright, but a permitted
  association is never sufficient on its own, because its meaning varies with
  organisation configuration.
- **Fail closed.** A failed, rate-limited, or unexpectedly shaped permission lookup
  yields `unresolved`, which is not write access. An unverifiable author is never
  acceptable, and the block reason says `no authenticated review` so the failure is not
  mistaken for "nobody reviewed".
- **Identity comes from the account, never the text.** The owner-override path requires
  the API-supplied comment author to *be* an administrator whose login matches the named
  reviewer. A comment merely claiming to be from `jpapiez` proves nothing.
- **Fork PRs get no agent record at all.** The gate reads no record from a fork — anyone
  can open one on a public repository, so a record there could only be self-asserted by an
  unauthenticated party. It posts
  `BLOCKED @ <sha12>: fork PR needs a repository administrator`. An administrator's native
  GitHub approval at the current head is still honoured on that path and is evaluated by
  the same code, because it reads only API-supplied logins and the live head SHA — never
  fork-controlled input.
- **No bot identity is allowlisted.** Allowlisting one would re-create the bot-hop
  laundering pattern rejected above.

Reviewers record reviews as PR comments. `.github/workflows/squad-review-verdict.yml`
re-evaluates on every PR comment and review, or on manual dispatch
(`gh workflow run squad-review-verdict.yml -f pr_number=<N>`), and publishes the
`squad/pre-pr-verdict` commit status on the PR's live head SHA. Pushes and label
changes do not trigger it, so a new head carries no status until the next
evaluation. The canonical
comment format is:

```text
<!-- squad-verdict -->
Squad-Reviewer: bishop
Squad-Verdict: APPROVE
Squad-Head-SHA: 0123456789abcdef0123456789abcdef01234567
```

- `Squad-Reviewer` is a squad identity, validated against the repository's
  `squad:{member}` labels. It should differ from the squad member who authored the
  PR — a **quality heuristic**, since fresh context catches more than self-review,
  and explicitly *not* an independence guarantee. Authorship is resolved from
  `Squad-Author:` in the PR body, then the `squad:{member}` label on the issues the
  PR closes, then the head branch name. GitHub-account authorship is deliberately
  *not* used: every agent acts through the same owner token, which is exactly what
  made the previous gate unsatisfiable.
- `Squad-Verdict` is `APPROVE` (the reviewer agent found nothing blocking) or
  `REQUEST_CHANGES` (it did). It records that agent's conclusion; it authorises
  nothing.
- `Squad-Head-SHA` must equal the PR's live head SHA when the gate runs. A
  record naming any other SHA is stale and does not count, and can never
  displace a reviewer's record on the current head.
- The `<!-- squad-verdict -->` marker is required. Fenced code blocks (including
  an unterminated fence, which GitHub renders as code to the end of the comment),
  quoted (`>`) lines, and every other HTML comment are stripped before parsing.
  Prose that illustrates, quotes, or hides the format is therefore not a binding
  record — what the gate counts is what a human reading the thread can see, which
  is what makes the audit trail meaningful. Each field must appear exactly once in
  what remains. **Put the record block first in the comment:** sanitisation fails
  closed, so an unterminated `<!--` or code fence earlier in the comment hides
  everything after it — exactly as GitHub renders it — and would drop your record.
- The commenting account must be authenticated as holding real repository write access,
  resolved live through the collaborator permission API. Both repositories are public,
  so anyone can comment on a PR; `author_association` is a pre-filter only and is never
  sufficient on its own. Lookups fail closed. See "What keeps outsiders out" above.
- A repository administrator satisfies the gate unconditionally **on an in-scope
  PR**, either by
  approving through GitHub's native review UI at the current head, or by posting
  a record whose `Squad-Reviewer` is their own GitHub login. The owner
  is never locked out by agent REQUEST_CHANGES or BLOCKED decisions.
  For each API-authenticated administrator, use their **most recent decisive
  action across native reviews and explicit own-login comments** at the current
  head. Native `APPROVED` / `CHANGES_REQUESTED` / `DISMISSED` are decisive;
  `COMMENTED` and agent-named records are not owner decisions. Compare native
  submission times and comment update times, except that native dismissals use
  the matching `review_dismissed` issue event's `created_at`, joined by
  `dismissed_review.review_id`. GitHub retains the original review `submitted_at`
  after dismissal; it is not dismissal chronology. See GitHub's
  [review dismissal event contract](https://docs.github.com/en/rest/using-the-rest-api/issue-event-types#review_dismissed).
  Use IDs only within the same resource; a cross-resource timestamp tie cannot
  clear a rejection, and no timestamp tie can clear a dismissal using review IDs
  assigned at submission. If a current-head dismissal lacks exactly one matching
  event with a valid timestamp at or after the original submission (including
  failed event lookups), suppress **all approvals from that account** as owner
  overrides for that head. Do not guess recency from submission time, event
  delivery, or the evaluation clock. Another authenticated administrator's
  approval remains eligible; otherwise normal agent-review requirements apply
  unless an administrator's effective decision is REQUEST_CHANGES. A later
  approval from the affected account can restore its override only when dismissal
  chronology is proven.
  A later own-login approval clears that account's earlier native rejection,
  and a later rejection or dismissal revokes its earlier approval across either
  channel. Any remaining current administrator approval wins over agent decisions,
  missing panel records, and other accounts' rejections, yielding
  `APPROVE (owner)` / verifier `APPROVED` (exit 0). This retains the existing
  administrator authority, including the repository owner; no text-declared
  identity or bot allowlist grants it. Owner approvals never carry across a head
  change. Forks still accept only native administrator review, not comments.
  Owner status includes `dissent=N; short=N`: accepted agent rejections and
  missing approvals for the quorum. The workflow audit retains reviewer names
  and panel members without approval; the verifier preserves both counts.
  The authorizing login is never listed as a self-attested review record.
  These bounded counts keep the status within GitHub's 140-character limit;
  full findings remain in the ledger. Legacy owner statuses remain recognizable.

**What this record genuinely buys you**, despite being self-attested:

- **SHA binding** — a record is valid only for the exact commit it names. Push again
  and the new head has no `squad/pre-pr-verdict` status, which blocks merge, until the
  next comment, review or dispatch reports the record as stale. This really does
  prevent review-then-push-more, and it is the strongest control here.
- **Presence** — the gate fails when nothing reviewed the change at all, catching the
  real failure mode of a PR merging with zero examination.
- **Audit trail** — which reviewer agent ran, which SHA it examined, what it concluded.
- **Legible failure** — the status names the exact failing condition.

The workflow job always succeeds; the gate outcome is the commit status, which
takes exactly one of six forms:

| Status | Description | Verifier classification |
| --- | --- | --- |
| `success` | `NOT_APPLICABLE @ <sha12>: not a squad PR (no 'squad' label)` | `NOT_APPLICABLE` (exit 4) |
| `success` | `REVIEWED (self-attested) @ <sha12> by <agents>` | `REVIEWED` (exit 0) |
| `success` | `REVIEWED (self-attested, carried across sync) @ <sha12> by <agents>` | `REVIEWED` (exit 0) |
| `success` | `APPROVE (owner) @ <sha12> by <login>; dissent=N; short=N` | `APPROVED` (exit 0) |
| `failure` | `REQUEST_CHANGES @ <sha12> by <reviewer>` | `CHANGES_REQUESTED` (exit 2) |
| `failure` | `BLOCKED @ <sha12>: <reason>` | `MISSING` (exit 3) |

`NOT_APPLICABLE` means the PR is out of scope and was never evaluated — it is green so
that an unrelated PR is not decorated with a red status nobody can clear, but it is
deliberately **not** exit 0: "no review was required" must never read as "reviewed".
Ralph does not merge on it. Scope is evaluated first, before fork handling and before
any record is collected, so an out-of-scope PR can never accumulate merge evidence.

`REVIEWED` and `APPROVED` are kept distinct on purpose: only the latter is an
authorisation by a distinct principal. `REQUEST_CHANGES` is a reviewer decision and
routes back to the author. `BLOCKED` means **no usable review record was accepted**,
which is not the same as "nobody looked". Its reason names the exact condition and the
verifier preserves that reason verbatim, because the subcases differ materially:

| `BLOCKED` reason | What it means |
| --- | --- |
| `no review recorded for <sha12>` | Nothing was posted for this head. |
| `no authenticated review for <sha12> (N unauthenticated)` | Records exist, but their authors could not be authenticated with repository write access. **Security-relevant — do not read this as "nobody reviewed".** |
| `fork PR needs a repository administrator` | Fork PR; agent records are not read at all. |
| `have <n>/<required>[, choose <agents>][ (stale at <agent>@<sha12>, …)]` | Too few accepted approvals. `choose` lists remaining eligible panel members, not individually required reviewers. For example, `have 1/2, choose hicks+vasquez` needs either approval. `stale at` names superseded records. |
| `reviewer <agent> is the PR author` | The only record came from the authoring agent. |
| `missing exact-head design-reviewer approval` | UI scope requires additional design evidence, regardless of the code quorum. |
| `design-reviewer stale at <sha12>; exact-head approval required` | UI design evidence is stale and cannot carry across sync. |
| `design-reviewer has no authenticated exact-head approval` | Design comments exist but do not meet live write-access authentication. |

A session reading the failure therefore knows what to do instead of parking indefinitely.
The verifier preserves this text verbatim in `blockedReason`, so it is safe to branch on —
but match the `have …` case as a pattern, not as a fixed string.

Run the verifier before treating the squad record as merge evidence:

```bash
node scripts/ci/verify-squad-verdict.mjs \
  --repo OlyForge3D/PrintFarmer \
  --pr <number> \
  --json
```

Pass `--expected-head <recorded-sha>` when auditing a previously recorded
review after the PR head may have moved. The verifier then reports
`SUPERSEDED` for either an old review record or an old rejection.

**Green checks and `squad/pre-pr-verdict` do not imply mergeability.** Review-thread
resolution is a separate ruleset requirement. Immediately before merge, also run
`node scripts/ci/verify-pr-review-threads.mjs --repo OlyForge3D/PrintFarmer --pr <number> --expected-head <reviewedHeadSha> --json`.
Require exit `0`; `2` names unresolved threads (including outdated ones), `3`
means head mismatch, and `1` means API/permission/GraphQL or incomplete-data
failure. Route threads to the author agent or owner for a fix or explained reply
and resolution, never automatic resolution or missing-panel routing. Keep
`--match-head-commit`: GitHub remains authoritative because threads can change
without a new commit. See [Ralph's merge-evidence procedure](ralph-reference.md).

Any head movement supersedes the recorded review — **with one narrow exception**.
A record pinned to an old head SHA `SHA_r` is carried forward, unchanged in meaning
but relabelled, to a new head `SHA_h` only when **all three** hold: (1) `SHA_r` is a
strict ancestor of `SHA_h` (GitHub's compare API reports `status: 'ahead'` for
`compare(SHA_r...SHA_h)`, never `'behind'`/`'diverged'`/`'identical'` — a rebase or
force-push always fails this), (2) the PR's own diff against the base branch — not
its raw commit list — is unchanged between `SHA_r` and `SHA_h`: every compare entry
is identical, except base-overlapping files content-verified as a clean three-way
merge (see the issue #2801 paragraph below), and
(3) every commit introduced since review that isn't already reachable from base is
a clean two-parent merge introducing nothing beyond its own two parents (see below —
NOT "content-empty against its own first parent", which is a real, verified-wrong
assumption for this case). Condition 2 is deliberately a
diff comparison rather than "every new commit is reachable from the base tip": a
plain `git merge development` sync always creates a fresh merge commit that is
itself not an ancestor of base (base has no idea it exists), so a commit-membership
check rejects the exact sync it exists to allow — an earlier revision of this
exemption shipped exactly that bug and was caught in review before merge. Comparing
the PR's diff sidesteps it: three-dot compare pivots on the merge base, so
`compare(<base>...SHA_r)` still recovers the PR's diff as reviewed and
`compare(<base>...SHA_h)` recovers its current diff, and the two are compared file by
file (path, status, resulting blob SHA, and patch text). Both compares run purely
against the compare API (`GET /repos/{owner}/{repo}/compare/{base}`), matching the
workflow's existing default-branch-only checkout — no repository fetch is needed.
This repo is squash-only onto `development`, so in practice this exemption only
fires when an author syncs with `git merge` (not `git rebase`); rebasing or
force-pushing always supersedes normally, by design, since it fails condition (1).
The compare endpoint silently caps its file list with no in-band truncation signal,
so a diff at or beyond that cap can never be proven unchanged and is treated as not
carried, same as a compare-API failure.

Condition 3 exists because (1)+(2) alone are not enough: an author could push a
commit that changes the PR's contribution and a later commit that reverts it,
landing back on the exact same final diff while still having authored real changes
in the range — this "revert-then-readd" trick would satisfy diff-equality while
still being exactly the review-then-push-more case the SHA-binding exists to catch.
Condition 3 closes it by checking every commit introduced since review that is not
already reachable from base and requiring each to be a **clean merge introducing
nothing beyond its own two parents**. This is deliberately NOT "the commit's own
diff against its first parent is empty" — an earlier revision of this exemption
tried exactly that and it is wrong in practice: GitHub's single-commit endpoint
diffs a merge commit against its first parent only, and for a real sync merge that
diff is naturally non-empty, because it necessarily includes everything the merge
pulled in from the base side (verified against this repo's own history: a known
clean, conflict-free `git merge development` sync commit reports a non-empty `files`
list via `GET /repos/{owner}/{repo}/commits/{sha}`). Rejecting on that basis would
reject essentially every legitimate sync, defeating the whole feature — this was
caught in review before merge. The correct test instead compares a two-parent merge
commit's own diff to what merging its two parents *alone* would produce: for parents
`[p1, p2]`, `compare(p1...p2)` is a three-dot compare pivoting on p1/p2's own merge
base, so its `files` are exactly "what p2 contributes beyond its common history with
p1" — what a clean, no-conflict merge of p2 into p1 would add. If the merge commit's
own diff matches that fingerprint, it added nothing beyond a clean merge; if it
differs (a conflict resolved by changing logic, most obviously), it fails condition 3
regardless of what the final PR diff looks like. Any commit with anything other than
exactly two parents (an ordinary single-parent commit, i.e. real author work, or a
rare octopus merge this check doesn't attempt to validate) always fails condition 3.
This reintroduces some per-commit inspection, so it carries the same truncation risk
as the diff comparison at two separate levels: the workflow checks the bulk commit
lists' `total_commits` against the returned `commits` array length (identifying which
SHAs are non-base in the first place), and separately proves both `singleCommit.files`
and `parentsCompare.files` complete before trusting their fingerprint comparison. For
`singleCommit`, GitHub's single-commit endpoint exposes `stats.total` (additions plus
deletions summed across the *whole* commit, independent of the 300-file cap on
`files` — verified empirically against a real commit with over 300 changed files,
which still reports its true total there); summing the returned `files` and comparing
to `stats.total` catches most truncation, but is not sufficient alone — a truncated
page whose missing files happen to be pure renames (0 additions, 0 deletions) would
still sum-match. The workflow therefore checks the `stats.total` mismatch AND the
length-vs-`compareFilesCap` heuristic together for `singleCommit.files`, disqualifying
if either fires. `compare(parent1...parent2)` exposes no equivalent total, so
`parentsCompare.files` uses only the length-vs-cap heuristic used for the top-level
diffs. Either signal
fails condition 3 closed (treats it as unproven) rather than guessing.

Overlapping files (issue #2801) need one more step. When the base advance and the
PR both modify the same file, a clean sync legitimately changes that file's merged
blob, so its fingerprint can match neither `compare(parent1...parent2)` (condition 3)
nor the reviewed PR diff (condition 2). Exact matching would reject every such sync.
For each file whose merge-commit entry differs from `compare(parent1...parent2)`, the
workflow therefore requires a plain in-place text modification on both sides (no
add, delete, rename, or binary file; at most 20 such files per merge). It fetches
the file at the reported merge base, both parents, and the merge commit through the
contents API. It cross-checks the parent-two and merge blob SHAs against the listed
entries, then proves with `isCleanThreeWayMerge` that the merged bytes equal a
conflict-free three-way merge. Two independent proofs must agree. The gate's own
line merge is stricter than git: overlapping or merely adjacent hunks conflict
unless both sides made the identical change. Because its single line alignment can
be ambiguous when lines repeat, real `git merge-file`
(`scripts/ci/git-merge-file.mjs`) must also exit cleanly with exactly the merged
bytes; any Git conflict or error fails closed. A
hand-resolved conflict, a dropped side, or any extra edit therefore never passes.
Inputs too large to diff, or files the contents API will not inline (over 1 MB),
also fail closed. Condition 2 then allows a mismatch only on those content-verified
paths. The set of changed paths and the status of each path must remain identical.
Every other condition above is unchanged.

When a record is carried forward this way, the status and audit trail say so
explicitly — `REVIEWED (self-attested, carried across sync)`, never a bare
`REVIEWED` — so nobody mistakes "the reviewed diff is provably unchanged" for "this
exact commit was freshly reviewed". Any author-authored commit anywhere in the range
still supersedes the record exactly as before: this exemption narrows *when* a stale
SHA is discarded, it does not weaken the review-then-push-more threat model the
SHA-binding exists to close. A compare-API failure (rate limit, unresolvable SHA,
etc.) fails closed — the record supersedes normally rather than being carried on
unproven grounds.

The exemption applies only to code-review records, never `design-reviewer`.
Outside this one exemption, any head movement supersedes the recorded review. This
rule applies equally to `REVIEWED`, `APPROVED` and `REQUEST_CHANGES`, including
rebases and force pushes. The panel records fresh reviews naming the new head;
follow-on corrections use [Delta-Only Panel Rereview](#delta-only-panel-rereview),
not a repeated review of the entire original change set.

Missing, invalid, or superseded squad evidence never becomes a review record.
After verification, merge with
`gh pr merge <number> --match-head-commit <reviewedHeadSha> ...` so a
force-push between verification and merge cannot substitute unreviewed code.

### Reviewer Session Contract

Bishop, Hicks, and Vasquez are read-only reviewers. **They are always dispatched with the
`task` tool, never with `create_session`** — a review produces a verdict, not commits, so a
sub-session would only consume one of Ralph's limited dispatch slots and leave a stale
worktree behind. This holds even when all three review concurrently. Their review dispatch
takes precedence over the generic Copilot process-tracking instruction: reviewers MUST NOT
create, edit, or delete `Copilot-Processing.md` or any other tracking file, and MUST NOT modify
implementation files. They should inspect the branch with the read-only tools exposed by
their session and must not assume tool names from another host or prompt. If a required
read-only capability is genuinely unavailable, the reviewer reports an explicit
environment blocker naming that capability and the blocked review step.

This exemption is limited to read-only review sessions. Implementation agents continue to
create and maintain `Copilot-Processing.md` under the process-tracking instruction.

## Pull Request Issue Linkage

When opening a PR, the body **MUST** include `Closes #N` (or `Fixes #N` / `Resolves #N`) for every GitHub issue the PR resolves. GitHub will auto-close the issue when the PR merges.

**What works (GitHub auto-closes on merge):**

```
Closes #350
Closes #351
```

**What does NOT work (no auto-close):**

- Parenthetical in title: `feat(x): thing (#350)` — GitHub ignores this.
- Bead-style syntax: `[closes PFarm1-350]` — legacy, GitHub does not recognize.
- `relates to #350` — informational only, no auto-close.
- Issue number only in commit message, not in PR body.

**Verification:** After creating a PR, run `gh pr view <number> --json closingIssuesReferences` to confirm the issues are detected. If empty, update the PR body.

See `.squad/skills/pr-issue-linkage/SKILL.md` for full details and recovery procedures.

## Serialization Rules

- All API and SignalR JSON payloads must use camelCase property names.
- Configure SignalR JSON serialization the same way as controllers.
- Frontend TypeScript interfaces must match backend JSON casing.
- Backend enums are serialized as strings through `JsonStringEnumConverter`.
- Do not parse enum API values as integers in the frontend; use string enum names such as `Brass` or `HardenedSteel`.

SignalR rules:

- SignalR event names are lowercase, such as `printerupdated` and `discoveryprogress`.
- Do not add duplicate PascalCase listeners or senders.
- Payloads such as printer status updates, discovery progress, and slicer job updates must preserve camelCase JSON.

## Data And Migrations

- Create EF Core migrations for schema changes that affect deployment databases.
- Create migrations for every affected context/provider pair.
- Main app schema changes use `Farm.Migrations.PostgreSQL` and `Farm.Migrations.SqlServer` with `AppDbContext`.
- Slicer schema changes use `Farm.Slicer.Migrations.PostgreSQL` and `Farm.Slicer.Migrations.SqlServer` with `SlicerDbContext`.
- Use descriptive PascalCase migration names.
- SQLite local development may use `EnsureCreated`; production deployments use migrations.
- Every PR is gated in CI by `dotnet ef migrations has-pending-model-changes` for all four main app and slicer context/provider migration projects.
- Verify generated migration files exist under the affected `src/migrations/*/Migrations/` project directories.

Common main app migration commands, from `src/`:

```bash
DB_PROVIDER=postgres dotnet ef migrations add <MigrationName> \
  --project ./migrations/Farm.Migrations.PostgreSQL \
  --startup-project ./migrations/Farm.Migrations.PostgreSQL \
  --context AppDbContext

DB_PROVIDER=sqlserver dotnet ef migrations add <MigrationName> \
  --project ./migrations/Farm.Migrations.SqlServer \
  --startup-project ./migrations/Farm.Migrations.SqlServer \
  --context AppDbContext
```

Common slicer migration commands, from `src/`:

```bash
DB_PROVIDER=postgres dotnet ef migrations add <MigrationName> \
  --project ./migrations/Farm.Slicer.Migrations.PostgreSQL \
  --startup-project ./migrations/Farm.Slicer.Migrations.PostgreSQL \
  --context SlicerDbContext

DB_PROVIDER=sqlserver dotnet ef migrations add <MigrationName> \
  --project ./migrations/Farm.Slicer.Migrations.SqlServer \
  --startup-project ./migrations/Farm.Slicer.Migrations.SqlServer \
  --context SlicerDbContext
```

## Slicer Profiles

Keep these data sources distinct:

- New slice job profile selection reads worker profiles from OrcaSlicer resources.
- Slicer Profiles management pages operate on user-owned database profiles.
- Do not merge worker-library browsing with user-owned profile management unless the user explicitly asks for that architecture change.

OrcaSlicer profile loading relies on:

- `machine_model_list`, `machine_list`, `process_list`, and `filament_list` bundles.
- `compatible_printers_condition` expressions evaluated against loaded machine profiles.
- resolved `compatible_printers` arrays for matching filament and process profiles to machine variants.

Use the OrcaSlicer profile skill for profile hierarchy, alias, and empty-profile debugging.

## Documentation And Markdown

- Update existing documentation when code changes alter user-visible behavior, setup, deployment, or architecture.
- Do not create one-off implementation markdown files unless the user asks or the content truly does not fit existing docs.
- Keep markdown concise and structured with H2/H3 headings, fenced code blocks with language identifiers, and descriptive links.

## Docker And Deployment

- Deployment scripts must run from the repo root.
- Docker file changes should respect the template hierarchy documented in `.github/instructions/docker-file-hierarchy.instructions.md`.
- When changing deployment scripts or compose templates, run the deployment script test suite described in `docs/DEPLOYMENT_TESTING_CHECKLIST.md`.
- The deployment tooling depends on Python `ruamel.yaml` for compose generation.

## Code Style

- C#: PascalCase for types/members, camelCase for locals/parameters, conventional ASP.NET Core and EF Core patterns.
- TypeScript: camelCase for variables/functions, PascalCase for components/types.
- Prefer existing local helpers, services, DTOs, query conventions, and component patterns over new abstractions.
- Keep changes focused on the user request; do not refactor unrelated code.

## Security And Secrets

- Never print or commit credentials, API keys, JWT signing keys, printer passwords, or deployment secrets.
- Read generated deployment credentials from local config only when needed for debugging, and avoid echoing secret values in final responses.
- Keep printer credentials and tokens out of tracked configuration.

## Squad Integration Precedence

PrintFarmer's [Readiness and Merge Review Gate](#readiness-and-merge-review-gate),
[Post-Rejection Revision Ownership](#post-rejection-revision-ownership), and
`.squad/ralph-instructions.md` take precedence over generic Squad templates.
Target `development` and apply the `squad` label to Squad PRs.

<!-- squad:copilot-instructions:start -->
# Copilot Coding Agent — Squad Instructions

You are working on a project that uses **Squad**, an AI team framework. When picking up issues autonomously, follow these guidelines.

## Coordinator Canary Check

**IMPORTANT — run this check on EVERY session start, before doing any work:**

Inspect your `agent_instructions` for the coordinator canaries. This is a **two-state payload-integrity check within a known Squad coordinator session**; it verifies whether the coordinator payload loaded fully or was visibly truncated. It is **not** proof that an agent with no canaries is safely non-Squad — wholly absent payloads and proven non-Squad agents require a host-level identity beacon before custom-agent instruction ingestion.

1. If the HEAD canary `SQUAD_COORDINATOR_CANARY_HEAD_b7d2` is **absent**, the Squad coordinator payload is not observable from inside this prompt. Treat non-Squad discrimination as an **OPEN host-level concern**; do not claim this check proved the current agent is non-Squad.
2. If the HEAD canary `SQUAD_COORDINATOR_CANARY_HEAD_b7d2` is **present** and the EOF canary `SQUAD_COORDINATOR_CANARY_a8f3` is **present**, the coordinator prompt loaded fully. Proceed with normal Squad behavior.
3. If the HEAD canary `SQUAD_COORDINATOR_CANARY_HEAD_b7d2` is **present** but the EOF canary `SQUAD_COORDINATOR_CANARY_a8f3` is **absent**, the coordinator prompt loaded but was **truncated** before the end.

**When the coordinator prompt is truncated, you MUST:**
1. **STOP** — do not proceed with standard Squad behavior.
2. **WARN the user** with this exact message:
   ```
   ⚠️ Squad coordinator (squad.agent.md) loaded but appears to be truncated before the EOF canary. Do NOT proceed with standard Squad behavior — Squad's safety rails are incomplete. Please restart your session.
   ```
3. Do not continue with normal Squad routing, spawning, PR, or branch-protection behavior after emitting the warning.

## Team Context

Before starting work on any issue:

1. Read `.squad/team.md` for the team roster, member roles, and your capability profile.
2. Read `.squad/routing.md` for work routing rules.
3. If the issue has a `squad:{member}` label, read that member's charter at `.squad/agents/{member}/charter.md` to understand their domain expertise and coding style — work in their voice.

## Capability Self-Check

Before starting work, check your capability profile in `.squad/team.md` under the **Coding Agent → Capabilities** section.

- **🟢 Good fit** — proceed autonomously.
- **🟡 Needs review** — proceed, but note in the PR description that a squad member should review.
- **🔴 Not suitable** — do NOT start work. Instead, comment on the issue:
  ```
  🤖 This issue doesn't match my capability profile (reason: {why}). Suggesting reassignment to a squad member.
  ```

## Branch Naming

Use the squad branch convention:
```
squad/{issue-number}-{kebab-case-slug}
```
Example: `squad/42-fix-login-validation`

## PR Guidelines

When opening a PR:
- Reference the issue: `Closes #{issue-number}`
- If the issue had a `squad:{member}` label, mention the member: `Working as {member} ({role})`
- If this is a 🟡 needs-review task, add to the PR description: `⚠️ This task was flagged as "needs review" — please have a squad member review before merging.`
- Follow any project conventions in `.squad/decisions.md`

## Decisions

If you make a decision that affects other team members, write it to:
```
.squad/decisions/inbox/copilot-{brief-slug}.md
```
The Scribe will merge it into the shared decisions file.
<!-- squad:copilot-instructions:end -->
