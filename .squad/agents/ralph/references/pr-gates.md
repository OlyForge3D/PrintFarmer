# Ralph PR gate reference

Use only for a changed or slot-blocking PR. Re-fetch terminal state, head, draft,
base, checks, holds, and mergeability immediately before acting. Never mutate
from the main checkout. For PRs targeting `development`, use the
[overlap-only landing check](../../../../.github/skills/pr-landing/SKILL.md#procedure):
dispatch sync work only for overlapping file paths or a reported conflict.
Being `BEHIND` alone does not block landing or put a PR in the sync queue.
Where the sync planner is installed, run
`npm run plan:behind-sync-order` from the repository. It surveys every open PR
for one global (not per-base) oldest-first sync order. If it reports an
active sync lease, stand down: do not dispatch or start another sync. Otherwise,
skip a PR in that order only when the overlap check completed with no shared
paths and `MERGEABLE`; it needs no sync and takes no lease. `UNKNOWN`, a failed
read, or a missing completion line means refresh that PR's evidence before
deciding, never skip. Dispatch only the first PR that still needs a sync; the
owning author claims the lease with
`npm run plan:behind-sync-order -- --claim` when it starts the local sync merge,
not at push time, and holds it through rereview and the approved push. A base
sync is a change to an open PR: the author commits the merge locally and pushes
only after every required reviewer approves that exact local head, per
[Open-PR Push Hold](../../../../.github/copilot-instructions.md#open-pr-push-hold).
Never sync with GitHub's update-branch, which pushes an unreviewed commit. This
procedure is advisory for scheduling only, never authorization: re-fetch the
selected PR's live state immediately before every action.

Run the exact JSON verdict command in the core. Exit 0 reports current-head
`REVIEWED` or `APPROVED` usable evidence: `REVIEWED` preserves the applicable
reviewer path, including the existing one-reviewer documentation-only rule,
and `APPROVED` preserves direct owner approval. Exit 2 is a change request;
exits 3/4 are missing, invalid, superseded, or not-applicable and refuse
unattended merge. Preserve the existing authentication, current-SHA,
carry-forward, required-check, and hold controls. For conflict resolutions,
review each reviewer's complete local delta, not just the resolved hunks or
the unchanged original PR. See [Delta-Only Panel Rereview](../../../../.github/copilot-instructions.md#delta-only-panel-rereview).

## Verifying a merge landed

Immediately before reporting a PR as merged, treating it as a cleanup candidate,
or taking any action based on its having landed, run:

```bash
npm run check:merge-landed
```

For a specific PR, use `npm run check:merge-landed -- <n>`. This is a fresh
pre-action check: do not reuse a prior result. It fetches the target and checks
the **merge commit** GitHub produced against `origin/development`. This repository
squash-merges, so never substitute the branch head or branch-commit containment:
a squash deliberately leaves the branch commits outside the target.

Exit 0 is the only landed result. Exit 1 means a merge did not land and must be
repaired from a current base; exit 2 is unverifiable and refuses the conclusion.
The checker validates the target with a positive control and treats a failed
fetch or unreadable object as unverifiable. It is a verification procedure, not
authorization for any cache, cleanup, or merge action.

## Re-deriving merge-gate premises

Immediately before gating, holding, routing, reviewing, publishing, or merging
an open PR, run:

```bash
npm run check:gate-premises -- --pr <n> --repo OlyForge3D/PrintFarmerDesktop
```

Never carry a SHA, state, review, or freeze result forward from a prior round.
The procedure prints the remote target, reads terminal state first, then compares
the current API head with a separately obtained `git ls-remote` branch head.
Closed PRs need no gate; for open PRs, a comparison against a remembered value
or against itself is not corroboration. Re-run on every pre-action decision.

Exit 0 means terminal state needs no gate or independently re-derived premises
agree. Exit 1 means the gate remains required because position mismatched;
re-derive rather than act on the mismatch. Exit 2 is unverifiable and is never
permission to proceed. This procedure only re-derives premises; it does not
replace the current-SHA verdict, required-check, draft, hold, or authorization
controls above.
