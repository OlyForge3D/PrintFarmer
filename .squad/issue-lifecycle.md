# Issue Lifecycle — Repo Connection & PR Flow

Reference for connecting Squad to a repository and managing the issue→branch→PR→merge lifecycle.

## Repo Connection Format

When connecting Squad to an issue tracker, store the connection in `.squad/team.md`:

```markdown
## Issue Source

**Repository:** {owner}/{repo}  
**Connected:** {date}  
**Platform:** {GitHub | Azure DevOps | Planner}  
**Filters:**
- Labels: `{label-filter}`
- Project: `{project-name}` (ADO/Planner only)
- Plan: `{plan-id}` (Planner only)
```

**Detection triggers:**
- User says "connect to {repo}"
- User says "monitor {repo} for issues"
- Ralph is activated without an issue source

## Platform-Specific Issue States

Each platform tracks issue lifecycle differently. Squad normalizes these into a common board state.

### GitHub

| GitHub State | GitHub API Fields | Squad Board State |
|--------------|-------------------|-------------------|
| Open, no assignee | `state: open`, `assignee: null` | `untriaged` |
| Open, assigned, no branch | `state: open`, `assignee: @user`, no linked PR | `assigned` |
| Open, branch exists | `state: open`, linked branch exists | `inProgress` |
| Open, PR opened | `state: open`, PR exists, `reviewDecision: null` | `needsReview` |
| Open, PR approved | `state: open`, PR `reviewDecision: APPROVED` | `readyToMerge` |
| Open, changes requested | `state: open`, PR `reviewDecision: CHANGES_REQUESTED` | `changesRequested` |
| Open, CI failure | `state: open`, PR `statusCheckRollup: FAILURE` | `ciFailure` |
| Closed | `state: closed` | `done` |

**Issue labels used by Squad:**
- `squad` — Issue is in Squad backlog
- `squad:{member}` — Assigned to specific agent
- `squad:untriaged` — Needs triage
- `go:needs-research` — Needs investigation before implementation
- `priority:p{N}` — Priority level (0=critical, 1=high, 2=medium, 3=low)
- `next-up` — Queued for next agent pickup

**Branch naming convention:**
```
squad/{issue-number}-{kebab-case-slug}
```
Example: `squad/42-fix-login-validation`

### Azure DevOps

| ADO State | Squad Board State |
|-----------|-------------------|
| New | `untriaged` |
| Active, no branch | `assigned` |
| Active, branch exists | `inProgress` |
| Active, PR opened | `needsReview` |
| Active, PR approved | `readyToMerge` |
| Resolved | `done` |
| Closed | `done` |

**Work item tags used by Squad:**
- `squad` — Work item is in Squad backlog
- `squad:{member}` — Assigned to specific agent

**Branch naming convention:**
```
squad/{work-item-id}-{kebab-case-slug}
```
Example: `squad/1234-add-auth-module`

### Microsoft Planner

Planner does not have native Git integration. Squad uses Planner for task tracking and GitHub/ADO for code management.

| Planner Status | Squad Board State |
|----------------|-------------------|
| Not Started | `untriaged` |
| In Progress, no PR | `inProgress` |
| In Progress, PR opened | `needsReview` |
| Completed | `done` |

**Planner→Git workflow:**
1. Task created in Planner bucket
2. Agent reads task from Planner
3. Agent creates branch in GitHub/ADO repo
4. Agent opens PR referencing Planner task ID in description
5. Agent marks task as "Completed" when PR merges

## Issue → Branch → PR → Merge Lifecycle

### 1. Issue Assignment (Triage)

**Trigger:** Ralph detects an untriaged issue or user manually assigns work.

**Actions:**
1. Read `.squad/routing.md` to determine which agent should handle the issue
2. Apply `squad:{member}` label (GitHub) or tag (ADO)
3. Transition issue to `assigned` state
4. Optionally spawn agent immediately if issue is high-priority

**Issue read command:**
```bash
# GitHub
gh issue view {number} --json number,title,body,labels,assignees

# Azure DevOps
az boards work-item show --id {id} --output json
```

### 2. Branch Creation (Start Work)

**Trigger:** Agent accepts issue assignment and begins work.

**Actions:**
1. Ensure working on latest base branch (usually `main` or `dev`)
2. Create feature branch using Squad naming convention
3. Transition issue to `inProgress` state

**Branch creation commands:**

**Standard (single-agent, no parallelism):**
```bash
git checkout main && git pull && git checkout -b squad/{issue-number}-{slug}
```

**Worktree (parallel multi-agent):**
```bash
git worktree add ../worktrees/{issue-number} -b squad/{issue-number}-{slug}
cd ../worktrees/{issue-number}
```

> **Note:** Worktree support is in progress (#525). Current implementation uses standard checkout.

### 3. Implementation & Commit

**Push early and often until a PR is open.** While the branch has no open PR,
publish it with `git push -u origin <branch>` after the first meaningful commit,
and push again after each meaningful chunk of work. **Pushing is not merging**:
it does not open or authorize a PR, request review, apply labels, authorize a
merge, or bypass the readiness/merge review gate.

**Once a PR is open, hold every push until every required reviewer approves.**
Commit review fixes, CI fixes, conflict resolutions, base-branch syncs, and
further work locally; push only after unanimous approval of that exact local
head, per [Open-PR Push Hold](../.github/copilot-instructions.md#open-pr-push-hold).

A session's worktree is destroyed when it is archived. Before ending a session or
archiving it, verify every intended commit is reachable from the remote branch
and report that remote branch/ref. No push is required before a commit exists.
A session holding unpushed commits for an open PR stays active until they are
approved and pushed.

Early publication does not relax the review-SHA rules in
`.github/copilot-instructions.md` § "Repository verdict evidence"; rebases and
force-pushes still supersede recorded reviews.

**Actions:**
1. Agent makes code changes
2. Commits reference the issue number
3. Pushes meaningful chunks to remote while no PR is open; once a PR is open,
   holds commits locally until every required reviewer approves

**Commit message format:**
```
{type}({scope}): {description} (#{issue-number})

{detailed explanation if needed}

{breaking change notice if applicable}

Closes #{issue-number}

Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>
```

**Commit types:** `feat`, `fix`, `docs`, `refactor`, `test`, `chore`, `perf`, `style`, `build`, `ci`

**Push command (before a PR opens, and after unanimous approval once one is open):**
```bash
git push -u origin squad/{issue-number}-{slug}
```

### 4. PR Creation

**Trigger:** A meaningful branch commit is published. Draft PRs may open before
review under [Readiness and Merge Review Gate](../.github/copilot-instructions.md#readiness-and-merge-review-gate).

**Actions:**
1. Open a draft PR from feature branch to base branch
2. Reference issue in PR description
3. Apply the `squad` label
4. Transition issue to `needsReview` state

**PR creation commands:**

**GitHub (session-backed agent — preferred):** use the app's `create_pull_request` tool
(title + body as below), then apply the label: `gh pr edit <num> --add-label squad`. The
tool links the PR to the session, which plain `gh pr create` does not and cannot be fixed
retroactively.

**GitHub (fallback — tool unavailable, fork/cross-account):**
```bash
gh pr create --draft --title "{title}" \
  --label squad \
  --body "Closes #{issue-number}\n\n{description}" \
  --head squad/{issue-number}-{slug} \
  --base main
```

**Azure DevOps:**
```bash
az repos pr create --title "{title}" \
  --description "Closes #{work-item-id}\n\n{description}" \
  --source-branch squad/{work-item-id}-{slug} \
  --target-branch main
```

**PR description template:**
```markdown
Closes #{issue-number}

## Summary
{what changed}

## Changes
- {change 1}
- {change 2}

## Testing
{how this was tested}

{If working as a squad member:}
Working as {member} ({role})

{If needs human review:}
⚠️ This task was flagged as "needs review" — please have a squad member review before merging.
```

### 5. PR Review & Updates

**Review states:**
- **Approved** → `readyToMerge`
- **Changes requested** → `changesRequested`
- **CI failure** → `ciFailure`

**When changes are requested** (or CI fails, a conflict needs resolving, or the
base branch must be merged in), follow
[Open-PR Push Hold](../.github/copilot-instructions.md#open-pr-push-hold):
1. Agent addresses the feedback or failure
2. Commits the fix locally on the same branch, without pushing
3. Requests delta-only re-review of the local head from every required reviewer
4. Repeats steps 1-3 until every required reviewer approves the same local head
5. Pushes that exact commit, then posts the approvals naming it

**Update workflow:**
```bash
# Make changes
# ⚠️ NEVER use `git add .` or `git add -A` — only stage files you intentionally changed
git add -- {specific files you modified}
git commit -m "fix: address review feedback"
# Do not push yet: request delta-only re-review of the local head.
# Only after every required reviewer approves that exact SHA:
git push
git ls-remote origin refs/heads/squad/{issue-number}-{slug}  # must equal the approved SHA
```

**Follow-on review:** use [Delta-Only Panel Rereview](../.github/copilot-instructions.md#delta-only-panel-rereview)
and immutable per-reviewer checkpoints. Request reviewers without marking the
PR ready prematurely.

**Mark ready only after required review, CI, and current-head evidence pass:**
```bash
gh pr ready {pr-number}
```

### 6. PR Merge

**Trigger:** PR is non-draft, required CI passes, and current-head review evidence
or authenticated owner authorization is verified. Follow
[Risk-Based Review Scope](../.github/copilot-instructions.md#risk-based-review-scope).

**Merge strategies:**

**GitHub (merge commit):**
```bash
gh pr merge {pr-number} --match-head-commit {reviewedHeadSha} --merge --delete-branch
```

**GitHub (squash):**
```bash
gh pr merge {pr-number} --match-head-commit {reviewedHeadSha} --squash --delete-branch
```

**Azure DevOps:**
```bash
az repos pr update --id {pr-id} --status completed --delete-source-branch true
```

**Post-merge actions:**
1. Issue automatically closes (if "Closes #{number}" is in PR description)
2. Feature branch is deleted
3. Squad board state transitions to `done`
4. Worktree cleanup (if worktree was used — #525)

### 7. Cleanup

**Standard workflow cleanup:**
```bash
git checkout main
git pull
git branch -d squad/{issue-number}-{slug}
```

**Worktree cleanup (future, #525):**
```bash
cd {original-cwd}
git worktree remove ../worktrees/{issue-number}
```

## Spawn Prompt Additions for Issue Work

When spawning an agent to work on an issue, include this context block:

```markdown
## ISSUE CONTEXT

**Issue:** #{number} — {title}  
**Platform:** {GitHub | Azure DevOps | Planner}  
**Repository:** {owner}/{repo}  
**Assigned to:** {member}

**Description:**
{issue body}

**Labels/Tags:**
{labels}

**Acceptance Criteria:**
{criteria if present in issue}

**Branch:** `squad/{issue-number}-{slug}`

**Your task:**
{specific directive to the agent}

**While working:**
Until a PR is open, push early and often: run
`git push -u origin squad/{issue-number}-{slug}` after the first meaningful commit
and push again after each meaningful chunk of work. Once a PR is open, commit
every further change locally and push only after every required reviewer
approves that exact local head (`.github/copilot-instructions.md`
§ "Open-PR Push Hold"). Pushing is not merging and does not open
or authorize a PR, request review, apply labels, authorize a merge, or bypass the
readiness/merge review gate. Rebases and force-pushes remain subject to the review-SHA rules
in `.github/copilot-instructions.md` § "Repository verdict evidence".

**After completing work:**
1. Commit any remaining work with a message referencing the issue number
2. Push branch (once a PR is open, only after unanimous required-reviewer
   approval) and verify every intended commit is reachable from the remote
   branch before ending the session or archival
3. Draft PR creation may precede review; before readiness/merge satisfy
   `.github/copilot-instructions.md` § "Readiness and Merge Review Gate"
4. Open a draft PR: prefer the app's `create_pull_request` tool (title/body as above), then
   `gh pr edit <num> --add-label squad`. Fall back to `gh pr create --draft --label squad
   --title "{title}" --body "Closes #{number}\n\n{description}" --head
   squad/{issue-number}-{slug} --base {base-branch}` only if the tool is unavailable.
5. Report PR URL and remote branch/ref to coordinator
```

## Ralph's Role in Issue Lifecycle

Ralph (the work monitor) continuously checks issue and PR state:

1. **Triage:** Detects untriaged issues, assigns `squad:{member}` labels
2. **Spawn:** Launches agents for assigned issues
3. **Monitor:** Tracks PR state transitions (needsReview → changesRequested → readyToMerge)
4. **Merge:** Automatically merges approved PRs
5. **Cleanup:** Marks issues as done when PRs merge

**Ralph's work-check cycle:**
```
Scan → Categorize → Dispatch → Watch → Report → Loop
```

See `.squad/templates/ralph-reference.md` for Ralph's full lifecycle.

## PR Review Handling

### Automated Merge

No human-review assignment does not waive the squad review gate:
1. PR opens
2. CI runs
3. After risk-based review, verified current-head evidence, required CI, and
   non-draft/squad scope checks pass, Ralph merges with `--match-head-commit`
4. Issue closes

### Human Review Required

If the project requires human approval:
1. PR opens
2. Human reviewer is notified (GitHub/ADO notifications)
3. Reviewer approves or requests changes
4. If approved + CI passes, Ralph merges
5. If changes requested, agent addresses feedback

### Squad Member Review

If the issue was assigned to a squad member and they authored the PR:
1. Another squad member reviews (conflict of interest avoidance)
2. If changes are requested, **the original author addresses them by default** — the
   reviewer may instead explicitly invoke rejection lockout (see
   `.github/copilot-instructions.md` § "Post-Rejection Revision Ownership")
3. Reviewer can approve edits or reject outright

## Common Issue Lifecycle Patterns

### Pattern 1: Quick Fix (Risk-Routed Review)
```
Issue created → Assigned to agent → Branch created → Code fixed → 
Draft PR opened → Required review + CI + current-head evidence → Ready → Merged → Issue closed
```

### Pattern 2: Feature Development (Human Review)
```
Issue created → Assigned to agent → Branch created → Feature implemented → 
PR opened → Human reviews → Changes requested → Agent fixes → 
Re-reviewed → Approved → Merged → Issue closed
```

### Pattern 3: Research-Then-Implement
```
Issue created → Labeled `go:needs-research` → Accounted research assignment →
Findings recorded on the issue → Coordinator updates description and clears research gate →
Implementation owner/readiness selected → Implementation dispatched → Fix PR merged
```

Investigation-only research does **not** require a research PR or a separate
implementation issue. Persist full findings in a correlated comment; append the
decision, implementation plan and evidence link to the original description.
Preserve the original problem statement and acceptance criteria.

The coordinator owns `go:needs-research` removal after verifying durable findings,
the worker's final delivery and resolution of research questions. Research
completion does not mean implementation acceptance criteria already pass.
Change the owner to the implementation specialist where necessary; add `go:yes`
only when implementation prerequisites are satisfied. Dependency-blocked
implementation must not cause the same completed research to be dispatched again.

When explicitly scoped research changes repository files, those changes still
need a reviewed, merged PR. Create/link an implementation child only when the
issue actually requires one. Research alone never closes an implementation issue.

### Pattern 4: Parallel Multi-Agent (Future, #525)
```
Epic issue created → Decomposed into sub-issues → Each sub-issue assigned → 
Multiple agents work in parallel worktrees → PRs opened concurrently → 
All PRs reviewed → All PRs merged → Epic closed
```

## Anti-Patterns

- ❌ Creating branches without linking to an issue
- ❌ Committing without issue reference in message
- ❌ Opening PRs without "Closes #{number}" in description
- ❌ Merging PRs before CI passes
- ❌ Leaving feature branches undeleted after merge
- ❌ Using `checkout -b` when parallel agents are active (causes working directory conflicts)
- ❌ Manually transitioning issue states — let the platform and Squad automation handle it
- ❌ Skipping the branch naming convention — breaks Ralph's tracking logic

## Migration Notes

**v0.8.x → v0.9.x (Worktree Support):**
- `checkout -b` → `git worktree add` for parallel agents
- Worktree cleanup added to post-merge flow
- `TEAM_ROOT` passing to agents to support worktree-aware state resolution

This template will be updated as worktree lifecycle support lands in #525.
