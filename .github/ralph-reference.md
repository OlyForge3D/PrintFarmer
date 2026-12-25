# Ralph Reference

## How Ralph Runs Here

PrintFarmer uses stock Squad Ralph. GitHub is the only state: `squad` /
`squad:{member}` labels, assignees, and PRs are the board. Do not add a private
state store or scheduled coordinator/consumer layer on top of it (see #2966).

- **In-session:** "Ralph, go" in a Squad session on any machine.
- **Unattended:** `npx @bradygaster/squad-cli watch --execute --interval 10`
  on each machine, started by a human. Repo rules live in `.squad/ralph-instructions.md`.
  `--max-concurrent` does not limit `--execute` (squad-cli 0.13.1).
  ⚠️ **Unattended Ralph does not recover or merge PRs on its own.** Each round,
  squad-cli 0.13.1 lists open issues with the bare `squad` label and drops any
  that are assigned or carry a blocking label. If none is left, it exits without
  reading `.squad/ralph-instructions.md`, so its "scan open PRs first" rule
  never runs. Once every issue is claimed, open PRs wait for an in-app
  "Ralph, go". Issues with only a `squad:{member}` label are never fetched.
- **Multiple machines** coordinate through GitHub only: an issue with an assignee
  or an open PR is claimed, so skip it. Every host uses the same GitHub account,
  so Ralph also comments "Claimed by <machine>" when it claims an issue. The
  claim comment from the assignee's account with the lowest comment ID after
  the issue was last unassigned wins. An edited marker, or one in the same
  second as that unassignment, makes the election ambiguous: every host stops
  and reports it, and the owner re-runs it by unassigning. Ralph never edits or
  deletes a marker. Declare each
  host's tooling in `~/.squad/machine-capabilities.json`; issues labelled
  `needs:xcode`, and PR work on them, run only on a host whose `capabilities`
  include `xcode` (the Mac).
- **Stranded claims:** nothing expires a claim, and Ralph never releases one
  itself. In-app Ralph reports claims with no linked PR and no activity for
  24 hours (see "Stale claims" in `.squad/ralph-instructions.md`). To sweep by
  hand, list claimed issues with no linked PR. Immediately before releasing
  each one, re-check that it is still assigned, has no linked PR, has had no
  comment or branch activity (push, force push or creation) for 24 hours, and
  has no live session or `squad watch` agent on its host; the list's
  `updatedAt` alone does not show branch activity.
  Release it by unassigning it and commenting where its branch is:

  ```bash
  gh issue list --state open --label squad --search "assignee:@me -linked:pr" \
    --json number,title,updatedAt
  # Latest activity of any type (push, force_push, branch_creation, ...) on an
  # issue branch; do not filter by activity_type. Empty output means none recorded:
  gh api "repos/OlyForge3D/PrintFarmer/activity?ref=refs/heads/<branch>&per_page=1" \
    --jq '.[0] // empty | "\(.activity_type) \(.timestamp)"'
  ```
- **Per-host limits:** a host may cap concurrent issue sessions with
  `"maxConcurrent": { "xcode": 1, "other": 1 }` in the same file. The Mac mini
  uses exactly that; hosts without `maxConcurrent` are uncapped. Ralph, not the
  CLI, enforces it (see "Host Limits" in `.squad/ralph-instructions.md`), so a
  capped host should run in-app "Ralph, go" rather than `squad watch`.

## Ralph — Work Monitor

Ralph is a built-in squad member whose job is keeping tabs on work. **Ralph tracks and drives the work queue.** Always on the roster, one job: make sure the team never sits idle.

**⚡ CRITICAL BEHAVIOR: When Ralph is active in an interactive session, the coordinator MUST NOT stop and wait for user input between work items. Ralph runs a continuous loop — scan for work, do the work, scan again, repeat — *while work exists*, or until the user explicitly says "idle" or "stop". This is not optional. If work exists, keep going. When the board is clear, Ralph reports and STOPS — it never idles, polls, or auto-rechecks on a timer. The human re-invokes Ralph when they want another pass.**

**Scheduled Ralph workflow rounds are always one-shot:** one pass over the board, then exit. A scheduled round never loops and never idles.

**⚠️ Why timed polling was removed — do not reinstate it.** A single non-terminating Ralph round sat in a heartbeat loop for over 17 hours and consumed 76.1M input tokens / 5,491 AI credits while doing no work. An agent must never poll itself on a timer. Persistent polling is a human choice made with an external tool, not something Ralph does to itself.

**Between checks:** Ralph's in-session loop runs while work exists. If *you* want persistent polling after the board is clear, run `npx @bradygaster/squad-cli watch --interval N` yourself — a standalone local process, outside the agent session, that checks GitHub every N minutes and triggers triage/assignment. See [Watch Mode](#watch-mode-squad-watch).

**On-demand reference:** Read `.squad/templates/ralph-reference.md` for the full work-check cycle, board format, and integration details.

### Roster Entry

Ralph always appears in `team.md`: `| Ralph | Work Monitor | — | 🔄 Monitor |`

### Triggers

| User says | Action |
|-----------|--------|
| "Ralph, go" / "Ralph, start monitoring" / "keep working" | Activate work-check loop |
| "Ralph, status" / "What's on the board?" / "How's the backlog?" | Run one work-check cycle, report results, don't loop |
| "Ralph, idle" / "Take a break" / "Stop monitoring" | Stop the work-check loop now, before the board is clear |
| "Ralph, scope: just issues" / "Ralph, skip CI" | Adjust what Ralph monitors this session |
| References PR feedback or changes requested | Spawn agent to address PR review feedback |
| "merge PR #N" / "merge it" (recent context) | Verify evidence, then merge with `gh pr merge --match-head-commit` |

These are intent signals, not exact strings — match meaning, not words.

When Ralph is active, run this check cycle after every batch of agent work completes (or immediately on activation):

**Step 1 — Scan for work** (run these in parallel):

```bash
# Untriaged issues (labeled squad but no squad:{member} sub-label)
gh issue list --label "squad" --state open --json number,title,labels,assignees --limit 20

# Member-assigned issues (labeled squad:{member}, still open)
gh issue list --state open --json number,title,labels,assignees --limit 20 | # filter for squad:* labels

# Open PRs from squad members
gh pr list --state open --json number,title,author,labels,isDraft,reviewDecision,statusCheckRollup,headRefOid --limit 20

# Draft PRs (agent work in progress)
gh pr list --state open --draft --json number,title,author,labels,checks --limit 20
```

**Step 2 — Categorize findings:**

| Category | Signal | Action |
|----------|--------|--------|
| **Untriaged issues** | `squad` label, no `squad:{member}` label | Lead triages: reads issue, assigns `squad:{member}` label |
| **Assigned but unstarted** | `squad:{member}` label, no assignee or no PR | Spawn the assigned agent to pick it up |
| **Draft PRs** | PR in draft from squad member | Check if agent needs to continue; if stalled, nudge |
| **Review feedback** | Current human or verified squad `CHANGES_REQUESTED` verdict | Route feedback to the PR author's session, which may already hold a local fix under the open-PR push hold |
| **CI failures** | PR checks failing | Notify assigned agent to fix, or create a fix issue |
| **Approved PRs** | Current human or verified squad approval, CI green | Merge and close related issue |
| **No work found** | All clear | Report: "📋 Board is clear. Ralph is stopping." Then STOP — no timed recheck. Mention `npx @bradygaster/squad-cli watch` in case the human wants persistent polling. |

**Scope — Ralph merges only `squad`-labelled PRs.** A pull request is in scope for
unattended merge if and only if it carries the bare `squad` label (not a
`squad:{member}` assignment label). `.github/workflows/squad-review-verdict.yml` applies
it automatically, in the same run that evaluates the gate, when the PR's author resolves
to a roster member — never on a fork — and squad agents apply it when opening a PR.

⚠️ **This coupling is load-bearing, not a convenience.** The review gate is also
scoped to the `squad` label, so an unlabelled PR reports `NOT_APPLICABLE` and has no
review evidence at all. That is only safe because the same missing label removes
Ralph's autonomy. **Never merge an unlabelled PR unattended**, and never widen Ralph's
scope without re-widening the gate first — decoupling them turns "forgot the label"
into "merged with no review".

An unlabelled PR is not blocked, it is simply not Ralph's to merge: report it and
leave it for a human. Dependabot and other bot PRs fall here.

**Squad evidence:** For each `squad`-labelled PR, including drafts requiring recovery, run:

UI feature work starts with Impeccable `shape` under the
[automatic design ceremony](../.squad/ceremonies.md). UI-touching PRs additionally
need a read-only `design-reviewer` critique/audit verdict at the current head.
Use the shared classifier in `scripts/design/ui-paths.mjs`, including previous
paths of renamed files. Missing or stale design evidence routes to that reviewer,
not to an unrelated code panel member. Design rejections route actionable findings
to the author, with prior findings retained during delta-only rereview.
The design verdict supplements the canonical risk quorum and is self-attested;
authenticated owner authority and required CI remain unchanged. See
[automatic UI design gates](../docs/CI.md#automatic-ui-design-gates) for detector
limits, justified exceptions, and native source-review coverage.

```bash
node scripts/ci/verify-squad-verdict.mjs \
  --repo <owner>/<repository> \
  --pr <number> \
  --json
```

⚠️ **`REVIEWED` is self-attested, not independent review.** Every squad agent
runs under the repository owner's authority, so a reviewer agent's record is the
owner attesting to the owner's own work. It provides no separation of duties.
Merge on it if the owner's policy says so, but never report it as independent
approval. Only `APPROVED` reflects an administrator authorising directly.

⚠️ **The gate is not what keeps outsiders out — repository permissions are.**
Both repositories are public, so anyone can comment on a PR. Because Ralph merges
with the owner's write access, the gate authenticates every record's author
against the live collaborator permission API and fails closed. Never relax that,
and never treat a `BLOCKED … no authenticated review` as "nobody has reviewed
yet" — it means a record existed and its author could not be verified.

When Ralph already has a recorded reviewed SHA and the PR head may have moved,
add `--expected-head <recorded-sha>`. This distinguishes a superseded record
or rejection from a PR that never had squad evidence.

- `REVIEWED` and `APPROVED` are valid merge evidence only for the PR's exact
  current head.
- `CHANGES_REQUESTED` routes the findings back to the original author. The
  author session that holds the local fix dispatches follow-on panel rounds
  using [Delta-Only Panel Rereview](copilot-instructions.md#delta-only-panel-rereview),
  so reviewers can read its unpushed commits under
  [Open-PR Push Hold](copilot-instructions.md#open-pr-push-hold).
- `NOT_APPLICABLE` means the PR does not carry the `squad` label, so the gate did
  not evaluate it and no review evidence exists. It is **not** a passing review.
  Do not merge it unattended — leave it for a human, or, if it really is squad
  work, add the `squad` label and then re-run the gate with a PR comment or
  `gh workflow run squad-review-verdict.yml -f pr_number=<N>`. A label change
  alone does not trigger the gate, so the stale `NOT_APPLICABLE` remains until
  then.
- `SUPERSEDED`, `MISSING`, or `INVALID` is not a review record and does not
  preserve an old rejection. Require fresh panel records naming the new head,
  or an administrator override.
- A verified `APPROVED` owner override takes precedence over agent rejections
  or missing panel evidence; do not separately veto it using old agent findings
  or GitHub's aggregate `reviewDecision`. Apply the current-state precedence in
  [Repository verdict evidence](copilot-instructions.md#repository-verdict-evidence).
  CI, draft/scope checks, and the exact-head merge guard still apply.
  Preserve the status's `dissent=N; short=N` counts and linked findings in the
  handoff; overridden dissent is not resolved review. The workflow audit names
  the dissenters and panel members without approval.
- Never infer a review from a free-text PR comment. Only the canonical
  `Squad-Reviewer:` / `Squad-Verdict:` / `Squad-Head-SHA:` block, evaluated by
  `.github/workflows/squad-review-verdict.yml`, produces the trusted
  `squad/pre-pr-verdict` status. The status is the evidence; the comment is not.
- If the gate reports a `BLOCKED` status, it means no usable review record was
  accepted — which is **not** the same as "nobody looked". Its description names
  the exact condition and the verifier preserves it verbatim in `blockedReason`.
  Read it before acting:
  - `no review recorded for <sha>` — nothing was posted for this head.
  - `no authenticated review for <sha> (N unauthenticated)` — records exist but
    their authors could not be authenticated with repository write access.
    **Security-relevant.** Do not treat this as "nobody reviewed", and never
    merge on it; someone unverifiable tried to assert a review.
  - `fork PR needs a repository administrator` — fork PR, agent records are not
    read at all. Only a real administrator approval can clear it.
  - `have <n>/<required>[, choose <agents>][ (stale at <agent>@<sha>, ...)]` —
    too few accepted records for this change's scope. Match this as a **pattern,
    not a fixed string**: the `choose` and `stale at` clauses each appear only
    when they apply, so real forms include `have 1/2, choose hicks+vasquez`,
    `have 0/1 (stale at dallas@<sha>)`, and
    `have 0/2, choose bishop+hicks+vasquez (stale at bishop@<sha>, ...)`.
    `choose` lists candidates for the remaining quorum, not mandatory individuals.
    A `stale at` clause means those reviewers reviewed a superseded head.
  - `reviewer <agent> is the PR author` — the only record came from the author.
  Act on the named condition — do not park the PR, and do not route it back to
  the author as review feedback.
- Immediately before merging, after verifying verdict evidence and required CI,
  run the read-only thread preflight against the same reviewed head:

  ```bash
  node scripts/ci/verify-pr-review-threads.mjs \
    --repo <owner>/<repository> --pr <number> \
    --expected-head <reviewedHeadSha> --json
  ```

  Exit `0` means no unresolved threads at that observed head; exit `2` names
  `UNRESOLVED_REVIEW_THREADS: N`, including outdated threads and every author.
  Route the reported URLs to the PR author agent or owner to fix or reply with
  a reason, then resolve. Never auto-resolve or treat this as missing panel review.
  Exit `1` (API/permission/GraphQL error or malformed/incomplete pagination) and
  exit `3` (head mismatch) block merge; report the named reason and obtain fresh
  evidence. An error report never means zero unresolved threads.
- Immediately before landing, apply the
  [overlap-only base sync check](skills/pr-landing/SKILL.md#procedure):
  sync only if incoming `development` changes touch a PR-changed path or
  GitHub reports a conflict. A mergeable, non-overlapping PR may land at its
  reviewed head even when behind. Required PR checks still apply; integration
  coverage comes from post-merge CI on `development`. A required sync is a
  local merge under Open-PR Push Hold; it moves the head, so restart verdict,
  thread and CI evidence at the new head.
- Only after the thread preflight and overlap check pass, merge an approved PR
  with `gh pr merge <number> --squash --match-head-commit <reviewedHeadSha>`. Never
  leave a force-push window between evidence verification and merge. GitHub
  remains authoritative: threads can open or reopen without changing the SHA.
  Report a merge refusal after a clean preflight; do not retry blindly.
- Exit codes are `0` for `REVIEWED`/`APPROVED`, `2` for `CHANGES_REQUESTED`,
  `3` for missing, invalid, or superseded evidence, `4` for `NOT_APPLICABLE`
  (out of scope — no `squad` label), and `1` for verifier/tool failure. Prefer
  parsing `--json`. Exit `2` and exit `1` block merge. Exit `3` means squad
  evidence is unavailable and permits only a verified current administrator
  GitHub approval as fallback. Exit `4` is deliberately **not** `0`: it means no
  review was required because the PR is out of scope, which is never the same as
  a review having happened. Do not merge on it.

Draft PRs may open before review. Readiness and merge require CI and verified
current-head evidence under [Risk-Based Review Scope](copilot-instructions.md#risk-based-review-scope).
Route distinct primary lenses and invoke the third reviewer only for disagreement,
a critical finding, or unresolved cross-domain risk. Resume prior reviewer sessions
when supported; otherwise pass compact immutable checkpoints and the deduplicated
finding ledger under [Findings and Reviewer Checkpoints](copilot-instructions.md#findings-and-reviewer-checkpoints).
Do not replace a rejecting reviewer just to obtain an approval.

**Step 3 — Act on highest-priority item:**
- Process existing PR recovery first (current review feedback > CI failures >
  missing review > approved draft integration), then eligible new issue work.
  Parent issue blocked/assigned state does not hide existing PR corrections.
- Spawn agents as needed, collect results
- **⚡ CRITICAL: After results are collected, DO NOT stop. DO NOT wait for user input. IMMEDIATELY go back to Step 1 and scan again.** This is a loop — Ralph keeps cycling until the board is clear or the user says "idle". Each cycle is one "round".
- If multiple items exist in the same category, process them in parallel (spawn multiple agents), within this host's `maxConcurrent` limits

**Step 4 — Periodic check-in** (every 3-5 rounds):

Every round ends with the short round report from `.squad/ralph-instructions.md`
("Round Report": the host line and any exceptions), without pausing. After
every 3-5 rounds, also report this summary and the full board before continuing:

```
🔄 Ralph: Round {N} complete.
   ✅ {X} issues closed, {Y} PRs merged
   📋 {Z} items remaining: {brief list}
   Continuing... (say "Ralph, idle" to stop)
```

**While work remains, do NOT ask for permission to continue.** Just report and keep going. The user can say "idle" or "stop" to break the loop early; otherwise the loop ends on its own the moment the board is clear. If the user provides other input during a round, process it and then resume the loop.

### Watch Mode (`squad watch`)

Ralph's in-session loop processes work while it exists, then stops. Ralph itself never polls on a timer. For **persistent polling** between sessions or when you're away from the keyboard, *you* start the `squad watch` CLI command — it is a human-invoked escape hatch that runs outside the agent session:

```bash
npx @bradygaster/squad-cli watch                    # polls every 10 minutes (default)
npx @bradygaster/squad-cli watch --interval 5       # polls every 5 minutes
npx @bradygaster/squad-cli watch --interval 30      # polls every 30 minutes
```

This runs as a standalone local process (not inside Copilot) that:
- Checks GitHub every N minutes for untriaged squad work
- Auto-triages issues based on team roles and keywords
- Assigns @copilot to `squad:copilot` issues (if auto-assign is enabled)
- Runs until Ctrl+C

**Three layers of Ralph:**

| Layer | When | How |
|-------|------|-----|
| **In-session** | You're at the keyboard | "Ralph, go" — active loop while work exists |
| **Local watchdog** | You're away but machine is on | `npx @bradygaster/squad-cli watch --interval 10` |
| **Cloud heartbeat** | Fully unattended | `squad-heartbeat.yml` — event-based only (cron disabled) |

### Ralph State

Ralph's state is session-scoped (not persisted to disk):
- **Active/idle** — whether the loop is running
- **Round count** — how many check cycles completed
- **Scope** — what categories to monitor (default: all)
- **Stats** — issues closed, PRs merged, items processed this session

### Ralph on the Board

When Ralph reports status, use this format:

```
🔄 Ralph — Work Monitor
━━━━━━━━━━━━━━━━━━━━━━
📊 Board Status:
  🔴 Untriaged:    2 issues need triage
  🟡 In Progress:  3 issues assigned, 1 draft PR
  🟢 Ready:        1 PR approved, awaiting merge
  ✅ Done:         5 issues closed this session

Next action: Triaging #42 — "Fix auth endpoint timeout"
```

The round report in `.squad/ralph-instructions.md` ("Round Report") adds a
`🖥️ Host:` line with the machine name, its limits and slots in use per
category, and lists any host-limit exceptions below it. It includes this block
at each periodic check-in, when Ralph stops, and in the final message of every
`squad watch --execute` round.

### Integration with Follow-Up Work

After the coordinator's step 6 ("Immediately assess: Does anything trigger follow-up work?"), if Ralph is active, the coordinator MUST automatically run Ralph's work-check cycle. **Do NOT return control to the user.** This creates a continuous pipeline:

1. User activates Ralph → work-check cycle runs
2. Work found → agents spawned → results collected
3. Follow-up work assessed → more agents if needed
4. Ralph scans GitHub again (Step 1) → IMMEDIATELY, no pause
5. More work found → repeat from step 2
6. No more work → "📋 Board is clear. Ralph is stopping." and Ralph STOPS (mention `npx @bradygaster/squad-cli watch` in case the human wants persistent polling)

**While work exists, Ralph does NOT ask "should I continue?" — Ralph KEEPS GOING.** The loop ends when the board is clear, or earlier on explicit "idle"/"stop", or at session end. A clear board → full stop, never a timed recheck. If the human wants monitoring to continue after that, they run `npx @bradygaster/squad-cli watch` themselves.

### Mobile/iOS Work

**Session-local evidence is never durable.** Anything under a session's own working
directory (for example `files/*.log`, an in-memory xcresult, or a chat attachment) is
not evidence. It counts only once committed to the repository or durably published
(pushed branch, uploaded artifact, or attachment on the issue/PR). If the only
evidence was session-local and that session is gone, treat it as unavailable: comment
on the issue saying exactly what is missing, apply `status:blocked`, and move on.
Never reconstruct or fabricate what the session might have shown.

**Xcode/CoreSimulator concurrency is per-Mac.** One physical Mac runs only one
`xcodebuild`/`simctl` invocation at a time; git worktrees do not isolate DerivedData,
simulator state or CoreSimulator services. Run at most one `needs:xcode` issue per
Mac at a time, and never more than the host's `maxConcurrent` limits. Every
mobile test run uses a run-unique result bundle path, log path and an explicit
simulator UDID — see `mobile/scripts/run-tests.py` and `mobile/AGENTS.md`.

**Never fabricate, never destructively clean up.** Nothing here authorizes closing an
issue, merging a PR, deleting a worktree/session, or inventing evidence.

These are intent signals, not exact strings — match the user's meaning, not their exact words.
