## Summary

<!-- Concise description of the changes in this PR. -->

## Linked issues

<!-- REQUIRED: Use "Closes #N", "Fixes #N", or "Resolves #N" for every GitHub issue this PR resolves. -->
<!-- Parenthetical (#N) in the title and bead-style [closes PFarm1-N] do NOT trigger GitHub auto-close. -->
<!-- One closing reference per line for multiple issues. Example:

Closes #350
Closes #351
-->

## Test plan

<!-- Describe how the changes were tested. Include manual steps, test coverage, or CI validation. -->

## UI visual evidence

<!-- For rendered UI changes, capture locally before opening even a draft PR:
desktop + mobile browser widths, and local native simulator screenshots when available.
The manually dispatched iOS catalog does not replace local captures.
Attach images with source SHA, screen/route, viewport/device, appearance, state and limitations.
If native tooling is unavailable, name the host/toolchain limitation and unverified surfaces.
For policy/tooling-only changes, explain why rendered evidence is not applicable.
Follow .github/copilot-instructions.md#ui-visual-evidence; screenshots are not accessibility certification. -->

## Pre-merge checklist

<!-- Draft PRs may open before review. Complete this checklist before marking ready or merging. -->

- [ ] PR body contains `Closes #N` / `Fixes #N` / `Resolves #N` for every linked issue
- [ ] Squad-authored PR carries the `squad` label
- [ ] Required CI passes at the current head
- [ ] Current-head human approval or verified `squad/pre-pr-verdict` review record exists before merge
      (note: a squad record is self-attested agent review, not independent approval)
- [ ] Risk-routed review follows [canonical scope](copilot-instructions.md#risk-based-review-scope);
      stable findings and per-reviewer checkpoints preserve unresolved or overridden dissent
- [ ] Changes follow project conventions (see CONTRIBUTING.md)
- [ ] New warnings were not introduced (or are acceptable for this scope)
- [ ] Relevant documentation updated
- [ ] Required UI visual evidence attached and reviewed, or explicit policy/tooling-only
      not-applicable reason recorded; local native simulator captures included when
      available, otherwise limitations disclosed
