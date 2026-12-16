# Agent Instructions

Use GitHub issues for all task tracking. Create and manage issues via:

```bash
gh issue create --title "Your issue title" --body "Details"
gh issue list
gh issue view <number>
```

For more information, see GitHub CLI documentation: https://cli.github.com/manual/gh_issue

## Native Design Authority

For native UI work, use [PRODUCT.md](PRODUCT.md) and [DESIGN.md](DESIGN.md)
with the SwiftUI source as the platform-specific product and design authority.
The design document captures incumbent components rather than authorizing a
redesign. Follow the UI shape and review ceremony in
[`../.squad/ceremonies.md`](../.squad/ceremonies.md) and
[`../.squad/ralph-instructions.md`](../.squad/ralph-instructions.md).
Source-only review does not replace simulator, accessibility or device evidence.

## Simulator Testing

Use the shared resolver, not a name-only destination. The approved default is
**iOS 26.5 (23F77)** under **Xcode 26.6 build 17F113**; runtime preferences
cannot approve another build. Install that runtime in Xcode Settings >
Components and create a matching available simulator in Window > Devices and
Simulators. The default resolver mode rejects other Xcode versions and builds. Xcode
26.6 build 17F113 is unsupported on macOS 27 or later; use macOS 26.2-26.x
for pinned test evidence. The resolver checks this before simulator discovery.
For explicitly local exploration on macOS 27, see the separate
[Xcode 27.2 workflow](README.md#local-exploration-on-macos-27); it cannot
replace CI, release, or snapshot-acceptance evidence. `xcrun` and Python 3 are
required. `GITHUB_ENV` is optional; `--udid` emits only the local destination
on stdout and diagnostics on stderr.

From the repository root, run the focused snapshot class with retained evidence:

```bash
cd mobile
(
  set -euo pipefail
  mkdir -p build
  run_dir="$(mktemp -d "$PWD/build/snapshots.XXXXXX")"
  xcodebuild -version | tee "$run_dir/xcode.log"
  git rev-parse HEAD | tee "$run_dir/commit.log"
  simulator_udid="$(../scripts/ci/resolve-ios-simulator.sh --udid 2>"$run_dir/destination.log")" ||
    { cat "$run_dir/destination.log" >&2; exit 1; }
  cat "$run_dir/destination.log"
  xcrun simctl list runtimes -j > "$run_dir/runtimes.json"
  xcrun simctl list devices available -j > "$run_dir/devices.json"
  python3 scripts/run-tests.py -- test -project PrintFarmer.xcodeproj -scheme PrintFarmer \
    -destination "platform=iOS Simulator,id=$simulator_udid" \
    -only-testing:PrintFarmerTests/PrinterDetailControlsSnapshotTests \
    -only-testing:PrintFarmerTests/PrinterSensorsSnapshotTests \
    -parallel-testing-enabled NO \
    -resultBundlePath "$run_dir/Snapshots.xcresult" \
    2>&1 | tee "$run_dir/test.log"
)
```

For all unit tests use `-only-testing:PrintFarmerTests`; select
`PrintFarmerUITests/<Suite>` explicitly for XCUI. Run the same snapshot command
with `export IOS_SIMULATOR_DEVICE_FAMILY=iPad` inside the subshell for separate
iPad-host evidence; never reuse iPhone results as iPad certification.

PR CI preserves the full iPhone unit suite and adds a focused
`Filament accessibility (iPad)` unit leg using the same approved toolchain.
Its `ios-filament-ipad-results` artifact retains the result bundle, runner logs,
events/timing and ten AX1–AX5 card attachments at 320/700pt with destination
metadata. The eight XCUI shards run after both unit legs succeed.

For environmental drift, compare identical test/reference blobs with the same
pinned Xcode, runtime/build, host family, scale and locale. Not every failure is
environmental; investigate XCUI failures separately. Preserve strictness,
zero-skip expectations and existing PNGs. The
[snapshot guide](PrintFarmerTests/Views/__Snapshots__/README.md) describes
intentional baseline changes, not permission to re-record for #2536/#2572.

Use `scripts/run-tests.py` for local/CI simulator invocations. It preserves the
XCTest watchdog and exit status, disables only automatic verbose simulator
diagnostics, and gives post-test finalization/restart 120s including a 10s
interrupt/flush window. The separate invocation ceiling is 1440s, including
in the unit CI job. Retain the sibling `.events.jsonl` and `.timing.json` along with
the `.xcresult` and text log. A forced stop returns 124 and may leave a partial
bundle; the log/event stream remain usable. See the
[timeout policy](docs/xcui-timeout-diagnosis.md#runner-finalization-policy-2583).
For each `xcodebuild` child process, the runner appends
`safe.bareRepository=all` to that process's Git-config environment. SwiftPM
resolves packages from bare Git repository caches, which Git otherwise rejects
when the caller's `safe.bareRepository` setting is `explicit`. Existing
`GIT_CONFIG_*` entries are preserved, and the runner's own environment is not
changed.

## Session Completion

**When ending a work session**, ensure all work is pushed to remote:

1. **File issues for remaining work** - Create issues for anything that needs follow-up
2. **Run quality gates** (if code changed) - Tests, linters, builds
3. **Update issue status** - Close finished work via `Closes #N` in PR body
4. **PUSH TO REMOTE** - Commit and push your changes. If the branch has an open
   PR, skip the rebase below and push only after every required reviewer approves
   the exact local head, per
   [Open-PR Push Hold](../.github/copilot-instructions.md#open-pr-push-hold);
   until then, keep the session active rather than ending it. Without an open PR:
   ```bash
   git pull --rebase
   git push
   git status  # MUST show "up to date with origin"
   ```
5. **Verify** - All changes committed AND pushed to remote

**CRITICAL RULES:**
- Work is NOT complete until `git push` succeeds
- NEVER stop before pushing—that leaves work stranded locally
- On an open PR, "pushing" means pushing after unanimous required-reviewer
  approval; never push unapproved commits to finish a session
- If push fails on a branch without an open PR, resolve and retry until it succeeds.
  On an open PR, retry only the unchanged approved SHA; a resolution that changes
  the SHA goes back through the review loop
