## Stalled Approved PR Merge Fallback

**Pattern:** Finish a clean, already-approved PR when it is blocked only by broken `gh` API auth, or by a base sync that the overlap check requires.

### When to Use

- PR has a current administrator GitHub approval, or a verifier result of
  `APPROVED` or `REVIEWED` from `scripts/ci/verify-squad-verdict.mjs`
  (`REVIEWED` is a self-attested squad record, not independent approval).
- Required CI on the current head is green.
- `gh` cannot submit the merge because the token is invalid, but git HTTPS
  credentials still exist in the keychain, or the overlap check requires a
  base sync that has stalled an otherwise approved PR.

Being `BEHIND` the base is not drift by itself. A mergeable PR with no
overlapping paths lands at its reviewed head; do not rebase or sync it.

### Procedure

1. Inspect the PR head/base and changed files first.
2. Verify squad evidence with
   `node scripts/ci/verify-squad-verdict.mjs --repo <owner>/<repo> --pr <number> --json`.
3. Run the [overlap-only check](../../../.github/skills/pr-landing/SKILL.md#procedure).
   Sync only when it reports overlapping paths or `CONFLICTING`. Sync with a
   local `git merge` of the base, never a rebase, and keep the merge commit
   local under Open-PR Push Hold until every required reviewer approves it.
4. When syncing, resolve only the actual unmerged files from `git diff --name-only --diff-filter=U`.
5. Treat any head movement as superseding prior squad approvals and
   rejections, except the clean-sync carry-forward for code reviews. Obtain
   and record fresh exact-head evidence before merge.
6. Prefer union merges when the base branch added valuable regression coverage and the PR adds orthogonal tests or endpoint wiring.
7. Run the smallest focused validation that covers any synced changes.
8. Before merging, require green required CI, the current-head verdict, and
   `node scripts/ci/verify-pr-review-threads.mjs --repo <owner>/<repo> --pr <number> --expected-head <reviewed-head-sha> --json`
   exit `0`. Merge with
   `gh pr merge <number> --squash --match-head-commit <reviewed-head-sha>`. If
   `gh auth status` reports an invalid token but `git credential fill`
   succeeds for `github.com`, use a one-off GitHub REST merge call with
   `merge_method` set to `squash` and the same SHA in the request body's `sha` field.
9. Verify merged state and linked issue state after the API call.

### One-Off Merge Rule

- Never print the credential helper output.
- Read the username/password into shell variables, call the REST endpoint once, and only print the HTTP status and merge SHA.
- Treat branch deletion and issue closure as separate verification steps after merge.

### Review Constraint

- GitHub will not allow `APPROVE` on a PR authored by the same account performing the review.
- An author-written comment or lookalike status is not review evidence.
- If the trusted verdict recorder is not operational, require human approval;
  do not continue an author-only merge path.
