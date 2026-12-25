# CI: Affected .NET Test Selection & Format Gates

This document describes PrintFarmer's CI strategy, the `dotnet-format` CI
job, and the local pre-push formatting hook that gives the same feedback
before a push.

Related:

- Workflow: [`.github/workflows/ci.yml`](../.github/workflows/ci.yml)
- Selector script: [`scripts/ci/select-dotnet-tests.sh`](../scripts/ci/select-dotnet-tests.sh)
- Selector tests: [`scripts/ci/tests/test-select-dotnet-tests.sh`](../scripts/ci/tests/test-select-dotnet-tests.sh)
- Pre-push hook: [`.githooks/pre-push`](../.githooks/pre-push)
- Pre-push hook tests: [`.githooks/tests/test-pre-push.sh`](../.githooks/tests/test-pre-push.sh)
- Hook installer: [`.githooks/setup.sh`](../.githooks/setup.sh)

---

## Overview

```mermaid
flowchart LR
  A[PR opened] --> B[select job]
  B -->|frontend inputs or full-safe| C[frontend job]
  B -->|dotnet inputs or full-safe| D[dotnet-build full sln]
  D -->|project tarballs| E[dotnet-test matrix]
  D -->|project tarballs| F[migration-drift]
  D -->|API test + App migration tarballs| J[dotnet-test-providers]
  B --> G[ci-tools]
  B -->|dotnet, npm-manifest, or compliance inputs or full-safe| I[dependency-compliance]
  B -->|dotnet inputs or full-safe| K[dotnet-format]
  C --> H[summary]
  E --> H
  F --> H
  J --> H
  G --> H
  I --> H
  K --> H
```

Every PR triggers `select` and `ci-tools`. The selector classifies changed
paths and emits outputs consumed by the conditional jobs. This produces a
required, stable check name even when no application build runs, such as a
docs-only PR.

## Squad upgrades

Squad CLI upgrades can overwrite customized automation and install upstream-only
workflows. Reconcile against the committed PrintFarmer versions before opening
a PR targeting `development`:

- Preserve shared `scripts/ci/squad-routing.cjs` routing, per-issue serialization,
  owner rechecks, and Scribe/Ralph dispatch exclusions.
- Preserve the canonical review and merge policies in
  [Copilot instructions](../.github/copilot-instructions.md#readiness-and-merge-review-gate).
- Keep Copilot assignment in `squad-issue-assign.yml`; triage and heartbeat
  dispatch that workflow instead of assigning the bot directly. API acceptance
  is not proof that a coding session started.
- Exclude upstream `squad-ci`, `squad-docs`, `squad-insider-release`,
  `squad-preview`, `squad-promote`, and `squad-release` workflows. PrintFarmer
  already owns its application CI, Pages deployment, and releases.
- Keep `*.local-backup` upgrade artifacts out of commits; workflow backups are
  ignored alongside agent backups.

Run the focused routing, reviewer-dispatch, verdict-gate, and verdict-verifier
tests under `scripts/ci/tests/`, plus yamllint on changed workflow YAML.

## Automatic UI design gates

UI work gets complementary checks rather than a user-prompted cleanup:

- Before a UI feature is built, Ralph requires Impeccable `shape` against the
  issue and the relevant product/design authority. Material unresolved choices
  go to the owner; agents must not invent confirmation.
- The committed Copilot edit hook reports deterministic findings after relevant
  edits. Copilot loads repository hooks from the default branch, so opening a PR
  alone does not activate the hook for every developer.
- PR CI scans changed UI files, and UI-touching Squad PRs additionally require a
  current-head `design-reviewer` verdict after Impeccable critique and audit.
  Design approval supplements, never replaces, the risk-routed code reviewers.
- Before opening a rendered-UI PR, including a draft, the author starts the app
  locally and attaches desktop/mobile browser screenshots and available local
  native simulator captures under the canonical
  [UI visual evidence](../.github/copilot-instructions.md#ui-visual-evidence)
  requirement. Record source SHA and capture context, disclose unavailable native
  tooling, and refresh captures when their UI changes. Policy/tooling-only work
  records why images are not applicable. The reviewer evaluates supplied evidence;
  the scanner does not authenticate screenshots or certify accessibility.

Web authority is the root `PRODUCT.md` / `DESIGN.md` and existing component
tokens. Native authority is `mobile/PRODUCT.md` / `mobile/DESIGN.md` and SwiftUI
components. The shared classifier in `scripts/design/ui-paths.mjs` owns UI path
scope; renames must consider both the old and new paths.
User-visible public assets are in review scope, but unsupported binary formats
are scope-only: the detector does not claim to inspect their rendered contents.
Product/design authority and the shaping/review ceremonies also require design
review so editing the gate's own instructions cannot silently bypass it.

The standalone detector workflow filters inside the job so non-UI PRs still
receive a completed check. The same detector is wired into the existing required
**CI tooling tests** job, which also gates **CI summary**. No new branch-protection
permission or local Copilot app installation is required. Detector changes,
shared design configuration, and design authority need review too.
The detector reads the immutable PR head; afterward the tooling job restores
the CI integration source so existing checks still validate the merge result.

### Detection is not design judgment

Run the same changed-file check locally from the repository root:

```bash
node scripts/design/check-ui-design.mjs --base <base-sha> --head <head-sha>
node --test scripts/design/tests/*.test.mjs scripts/ci/tests/test-design-ci-integration.mjs
```

Pass immutable commits, not filenames interpolated into a shell command.
Check the requested head out before scanning; changed-file enumeration compares
the feature contribution against its merge base.

The wrapper resolves changed source, shared config, discovered `DESIGN.md` and
sidecar files before vendor reads; real paths must remain inside the checkout.
For HTML inputs, parser modules are required to contain linked stylesheet reads
and recursively check local CSS `@import` paths that the wrapper inspects.
This import-graph check is deliberately stricter than the vendored detector,
which reads linked stylesheets but does not follow CSS imports. Excessive or
oversized stylesheets fail explicitly: no more than 256 unique local stylesheets
are inspected across links and recursive imports, and their aggregate size is
capped at 1 MiB. If parser modules are
missing or expose an invalid API, the wrapper fails the scan before the vendored
text-engine fallback can run. The root tooling lockfile includes the parser
modules, and CI installs them before the changed-file scan so parser-enabled
boundary checks cannot silently fall through to regex parsing.

The vendored Impeccable detector is integrity-pinned and retains its upstream
license and notice. Its web rules are deterministic source checks, not a browser
render or an accessibility certification. Upstream does not understand SwiftUI:
the native companion checks only direct, same-line `Button` / `NavigationLink`
fixed frames below 44 points. It cannot infer helper-built controls, multiline
layouts, effective hit regions, or rendered contrast.
VoiceOver behavior, Dynamic Type, hierarchy, state handling, and real device
usability still require the native design review and appropriate author evidence.

### Whole-source observational baseline (Layer 2)

From the repository root, generate the reusable full-source report:

```powershell
node scripts\design\baseline-ui-design.mjs --output docs\design\ui-source-baseline.json
node scripts\design\baseline-ui-design.mjs --commit <full-sha> --output <report.json>
node --test scripts\design\tests\baseline-ui-design.test.mjs scripts\design\tests\check-ui-design.test.mjs scripts\design\tests\post-edit-hook.test.mjs scripts\design\tests\ui-paths.test.mjs
```

`--commit` defaults to `HEAD`. The command enumerates an immutable Git tree and
reads its blobs, not working-tree application edits or untracked files. It
requires Git and Node.js 20+, with no additional detector dependencies. Run from
the repository root; create the output directory first. The checked-in
[`ui-source-baseline.json`](design/ui-source-baseline.json) is an observed-debt
snapshot, not an approved golden or a promise to keep these findings forever.

| Platform | Enumerated tracked scope | Supported inspection | Excluded / unsupported |
| --- | --- | --- | --- |
| Web application | `src/Web/ReactApp/**` | Full contents of supported text extensions under `src/`, `public/`, plus `index.html` | Tests, fixtures, vendored/build directories excluded; other tooling/configuration, assets and unsupported formats listed without inspection |
| Native iOS | `mobile/PrintFarmer/**` | All production `.swift`, including helpers outside Views; only the existing same-line `Button`/`NavigationLink` fixed-frame-below-44-points regex | Asset catalogs, images, JSON and other formats unsupported; no native design-token or rendered checks |
| Public website | `site/**` | Full supported text source, including nested privacy pages, HTML and CSS | Images/SVG and other unsupported formats explicitly listed |

Supported web/site extensions are `.astro`, `.css`, `.htm`, `.html`, `.js`,
`.jsx`, `.less`, `.sass`, `.scss`, `.svelte`, `.ts`, `.tsx` and `.vue`. These are
regex inspections, not AST/type analysis. Unlike the changed-file command's
HTML path, Layer 2 deliberately uses the existing **regex** engine for HTML:
the upstream static-HTML wrapper silently falls back when optional parser
dependencies are unavailable. This baseline therefore makes no static cascade,
linked stylesheet/resource, browser, axe, screenshot or visual claim. External
and generated sources, nested submodules, and files outside the three roots are
not inspected. Source-local test/fixture/build directory exclusions use the
enumerated reasons in the report; iOS test targets outside the app root are not
application source.

The deterministic JSON contains the inspected commit, all enumerated paths and
their dispositions, Git blob IDs, inspected-input SHA-256 hashes, effective
shared config, selected design contexts, upstream registry and integrity pin,
executing tooling hashes, per-platform counts and concrete findings. The
executing tooling is the working-tree version and may differ from the inspected
source commit; this distinction is explicit. There are no timestamps, local
absolute paths or filesystem-mtime decisions in the report. Unchanged inputs
and tooling produce identical bytes, including on repeated runs.

Findings distinguish `design-system` token rules from `generic-static`
heuristics, and `blocker`, `advisory` and `suppressed` dispositions. A blocker is
a **detector classification, not a new blocking gate**. Layer 2 treats either
upstream `advisory: true` or `severity: "advisory"` as advisory; changed-file CI
retains its existing `advisory: true`-only partitioning. Inline ignores and
shared justified, scoped value waivers remain concrete suppressed observations;
hook output limits never truncate this baseline.

Design constraints come from the nearest committed `DESIGN.md` (including the
upstream case variants and fallback directories) and optional JSON sidecar.
Mapping-only frontmatter is validated before the upstream normalizer runs;
unsupported YAML constructs, malformed input and malformed consumed sidecar
structures fail explicitly. The report does not implement arbitrary YAML or
validate every narrative sidecar field. Only literal web fonts, colors, radii
and font-size tokens that the normalizer understands can become checks;
spacing, prose, semantic/adaptive tokens, native `pt` radii and human design
intent are not executable constraints.

**Current design-config limitation:** the React `package.json` boundary has no
local `DESIGN.md`, so the upstream nearest-project semantics abstain from
parent design-token rules there. The website inherits root `DESIGN.md`;
native design artifacts are recorded but native token rules are unsupported.
These are limitations, not repaired artifacts or confirmation that the
incumbent design docs accurately describe all themes. Each file records its
actual enabled design-system checks.

Exit `0` means an observational report was produced even with debt. Invalid
config, unreadable/invalid UTF-8 or symlink source, incomplete platform scope,
Git/vendor/scanner failure and output-write failure exit nonzero. A report is
replaced only after a complete successful scan; a previous report left behind
after failure is **stale**, not the result of that failed run.

This report is Layer 2; the separate count ratchet below is Layer 4, which is
currently dormant and not enforced (see its dormant notice).
Changed-file CI remains unchanged. There is no remediation,
human-approved visual/a11y baseline or weekly automation here.
Missing source roots/files, unexpected exclusions or a detector missing a
known fixture falsify coverage claims. False-green interpretation can harm
keyboard, low-vision and assistive-technology users and farm operators by
letting usability defects ship; it can also mislead maintainers into trusting
an audit that never happened. Regenerating or replacing this observational
report is reversible; shipping inaccessible or misleading operational UI can
have downstream effects that replacing JSON does not undo.

### Total-count non-regression ceiling (Layer 4)

> **Not enforced while dormant.** The ratchet workflow currently never runs on
> PRs (see the dormant notice below and issue #4046), so no PR is checked
> against this ceiling. The policy below describes how a run behaves once a
> working trigger is restored.

[`ui-count-ceiling.json`](../.impeccable/ui-count-ceiling.json) pins the
observational snapshot above by SHA-256 and explicitly allows **51 supported,
unsuppressed findings: 17 blockers plus 34 advisories**. These are static
observations, not 51 independently confirmed defects. The ceiling compares
`blockers + advisories`; suppressed findings and unsupported/excluded files do
not count. All severities and per-platform counts remain visible in evidence.

The only debt rejection is **total > ceiling**. Equal and lower totals pass;
the blocker/advisory split has no independent ceiling. **Same-total swaps are
allowed**, even across files, rules, platforms or severity. Removing one
advisory and adding one blocker can therefore pass this policy. This is
intentionally not a per-file, per-rule or per-occurrence ratchet; source and
design review still matter. An unrelated PR with unchanged supported source
and policy passes despite the incumbent observations. After a deliberate
ceiling reduction, stale PR heads may need synchronization rather than an
automatic waiver.

Before freezing the ceiling, the repository-owned
[`source-adapter.mjs`](../scripts/design/source-adapter.mjs) corrected two
demonstrated source-context false positives. Comment bodies are blanked without
changing UTF-16 offsets or newlines; original source still supplies inline
waivers. Only empty, explicitly `animate-spin`/`pf-animate-spin`, square
`h-N`/`w-N`, `rounded-full` div/span loading rings have their top/bottom border
utility tokens masked before upstream deduplication. Actual rounded card
accents, image elements missing/empty `src`, and strings/templates remain
detectable. This does not infer runtime/dynamic image validity or broadly
ignore border rules. Vendored Impeccable remains unchanged and integrity-pinned;
the adapter is separately included in tooling provenance.

The loading-ring correction covers both paired empty tags and self-closing
div/span tags. An additional per-site exception covers **only the exact
`BlobImage` function in `FileThumbnail.tsx`**: its React 19 ref callback assigns
the created object URL to `image.src`, removes the attribute and revokes the
same URL in cleanup, and depends on `[blob]`. The adapter matches that complete
source block once and removes only its image's `broken-image` observation.
Changing the callback, ref binding or dependency list invalidates the match.
Other images in the same file and all other ref images remain checked.
This is conservative source evidence, not a general ref exemption or proof
that the browser supports object URLs. An unchanged source block rendered
without that callback behavior would falsify the exception's reasoning.
If wrong, missing previews could mislead farm operators; the tooling correction
is reversible, but operational decisions made from a misleading preview are not.

The initial corrected scan removed **25 observations** from the original 88:
**7 `broken-image` comment examples** and **18 loading-ring
`border-accent-on-rounded` matches**, lowering the ceiling to 63. The complete
audit of the remaining 12 rounded-border observations found **11 self-closing
loading rings**; the non-ring `MetadataProfileRenderer.tsx` tab observation is
retained. Together with the source-proven `BlobImage` correction, this removes
**12 more observations**, deliberately lowering the ceiling **63 -> 51**
(29 -> 17 blockers, 34 advisories unchanged). No product source or vendor
files changed; the immutable inspected commit and web/iOS/website scope are
unchanged. Remaining
observations are still provisional, including runtime-built image sources and
multiline/conditional loading indicators the narrow source adapter cannot infer.
The changed-file non-HTML detector uses these same authorized bug fixes;
its static-HTML engine and other gate behavior remain unchanged.

The new [`ui-count-ratchet.yml`](../.github/workflows/ui-count-ratchet.yml)
follows the repository's trusted-default-branch execution pattern.

> **Dormant (issue #4039; restoration tracked in #4046).** Every
> `pull_request_target` run of this workflow
> ended in `startup_failure`, so that trigger was removed. Nothing starts the
> workflow automatically and `ui/full-source-count` is not posted on PRs. It is
> not a required status, so merges are unaffected. The only remaining trigger is
> a manual `workflow_dispatch`, which the job-level
> `if: github.event.pull_request != null` guard skips. The design below
> describes how a PR-payload run behaves if a working trigger is restored
> through its own security review.

- The workflow was designed for `pull_request_target`, which loads trusted
  workflow logic; the checkout explicitly
  selects the default branch, never the PR head, with no persisted credentials.
- The workflow fetches `refs/pull/<number>/head` as Git objects and verifies the
  fetched SHA matches the event head. It never checks out, imports or installs
  PR code. The public repository fetch needs no scanner token or secret.
- Node runs trusted tooling with no `npm install`/`npm ci`. Only the separate
  trusted status-writing action receives its standard GitHub action token.
- The allowance and pinned baseline are read from the immutable trusted
  checkout commit, not from the PR. The runner verifies executing tool bytes
  against that commit, checks vendor integrity and report/tool provenance,
  and reproduces the pinned baseline exactly from its inspected Git commit
  before scanning the target.
- The target scan uses trusted-base shared config, design contexts and package
  boundaries. PR edits to tooling, allowance, `DESIGN.md`, sidecars or config
  cannot raise the effective allowance or weaken the checks judging that PR.
  Their proposed behavior only takes effect after trusted-base delivery and a
  deliberate compatible baseline refresh.

Inline waivers also come from the trusted base: existing whole-file waivers
remain effective, while line/next-line waivers require the same source text at
the same line. PR-added directives do not suppress findings. This prevents
self-approval through new inline suppressions; moving a waived line can expose
an observation until its waiver is deliberately reviewed/refreshed. It does
not add an occurrence-level debt gate.

Local parity requires a trusted checkout whose `HEAD` and tooling bytes match
the supplied trusted-base SHA, with both source commits available:

```powershell
node scripts\design\ui-count-ratchet.mjs --trusted-base <trusted-checkout-sha> --head <immutable-target-sha> --output <new-result.json>
node --test scripts\design\tests\ui-count-ratchet.test.mjs scripts\design\tests\baseline-ui-design.test.mjs scripts\design\tests\check-ui-design.test.mjs scripts\design\tests\post-edit-hook.test.mjs scripts\design\tests\ui-paths.test.mjs
```

The result includes the full enumerated scan, exact target/trusted SHAs,
approved snapshot, observed severity counts, ceiling and delta. Exit `0` means
the total is within the ceiling; an increase exits `1` **with full evidence**.
Missing/incompatible policy or baseline, incorrect counts/hashes, unavailable
source objects, broken scanning, lost platform capability and invalid
provenance fail explicitly, without manufacturing a passing report.
`ui/full-source-count` is posted on the PR head when a PR-payload run occurs
(none do while the workflow is dormant), with pending/failure states
and a 14-day artifact for completed scans. Infrastructure/provenance errors
fail even though they are not increases in observed debt.

The workflow, tooling, baseline and allowance have landed on the trusted
default branch, but the ratchet is **not operational while dormant**: no
trigger starts it on PRs. It cannot securely judge its own first deployment
from PR-head tooling. **Do not make `ui/full-source-count` a required status
while the workflow is dormant**: the status is never posted, so requiring it
would block every PR. Only after a working trigger is restored through its own
security review (#4046) may repository administrators choose to require it;
this implementation does not modify repository rulesets. The existing
changed-file design checks are neither removed nor relaxed.

### Deliberately refreshing or lowering the ceiling

No scan automatically updates its allowed count. A maintainer first inspects
the observations, scope/provenance and policy changes, then prepares a new
source snapshot and explicitly refreshes the two files:

```powershell
node scripts\design\baseline-ui-design.mjs --commit <reviewed-source-sha> --output docs\design\ui-source-baseline.json
node scripts\design\ui-count-ratchet.mjs --approve-baseline --ceiling <observed-blockers-plus-advisories>
```

The second command verifies exact snapshot reproducibility and requires the
explicit ceiling to equal the observed unsuppressed total. It permits an
equal-count refresh or a decrease, never an increase over the existing
allowance. Review and deliver **both** the report and allowance with any
detector changes; stale tooling pins deliberately block rather than silently
discarding history. A failed paired refresh leaves incompatible files that
fail verification, not a success-shaped allowance. The command is a deliberate
local policy edit, not evidence of human approval or permission to merge.

A prose-only edit to a design-context markdown file (`DESIGN.md`) is not a
scanner-input change and needs no baseline refresh. It still needs the normal
design review for UI-classified paths. The scanner reads only that file's
frontmatter. When the frontmatter bytes are identical and both blobs match
their recorded hashes, the ratchet accepts the drifted input and lists it in
the result's `toleratedInputDrift`. A change to the frontmatter (including
line endings, comments or a byte-order mark), a sidecar,
`.impeccable/config.json` or any other compared provenance still fails as
incompatible. The requirement that a `development` baseline pin is already
on `development` is unchanged.

Approval writers use an exclusive sibling `.lock` file and replace the
allowance atomically, so concurrent refreshes cannot race the no-increase
check. A competing writer fails explicitly. After an interrupted process,
verify no approval writer is running before removing its stale lock and
retrying; do not remove another writer's lock.

The approved Layer 2 scope and limitations still apply: regex-only web/HTML,
no web token policy across its missing local `DESIGN.md` boundary, only the
narrow native target rule, and no binary/rendered/WCAG completeness claims.
Missed known fixtures, mismatched source SHAs or demonstrable bypass by PR
tool/config/waiver edits would falsify the gate's reasoning. Aggregate trades
can hide an important new defect, harming assistive-technology users or farm
operators despite a passing count. Lowering/restoring policy is reviewable
and reversible; shipping those defects or treating the status as approval can
have downstream harm that a restored ceiling does not undo.

CI uses shared detector exceptions, not a developer's local overrides. Shared
config accepts `detector.ignoreValues` with a file glob and a nonempty reason;
project-wide `ignoreRules` and whole-file `ignoreFiles` fail with guidance.
The existing inline `impeccable-disable`, `-line`, and `-next-line` syntax remains
supported for web and native scans, including upstream's optional reason syntax.
For new waivers, use the narrowest scope, record why it is intentional, and
obtain owner confirmation. An exception is reviewed policy, not an agent's way to
make a red check disappear. Malformed configuration or incomplete changed-file
enumeration must fail, not report a clean scan.

Agent critique/audit and verdicts are **self-attested judgment** under the owner's
account, not independent approval. Existing authenticated owner overrides,
exact-head code review rules, fork handling, and the bare `squad` scope remain
unchanged. The design review itself requires fresh current-head evidence rather
than carrying an old design approval across a sync.

The privileged verdict job executes only trusted default-branch tooling.
During the first deployment, an older trusted module cannot use the new shared
classifier. The compatibility path conservatively requires current-head code
and design evidence for every in-scope non-fork PR and disables sync carry.
It does not load PR code to obtain the missing helper. The verifier still
rejects a PR-sourced review workflow that differs from the trusted definition;
initial rollout therefore requires authenticated owner authorization and
operator-reviewed design evidence, not a claim that the new gate is already
active. After the approved workflow reaches the default branch, normal shared
classification applies.

False positives can delay useful fixes; false negatives can leave farm operators
with inaccessible or ambiguous controls. A known-bad fixture producing a clean
result, or a covered UI change merging without required evidence, falsifies the
gate's claimed coverage. Correct the rule or scope rather than widening waivers.
Removing the gate is reversible; confusion caused by a shipped printer control
may not be. These checks reduce omissions, not guarantee good design.

## iOS toolchain

The iOS PR unit and XCUI jobs, both live-sensor proofs and the manually
dispatched visual and accessibility catalog use GitHub's
[`xcode-27` arm64 image](https://github.com/actions/runner-images/blob/main/images/macos/xcode-27-arm64-Readme.md).
They select `/Applications/Xcode_27.2.app` explicitly, then run the shared
resolver with `--verify-toolchain` to require macOS 27.x and Xcode 27.2
(27B52) before building. The label does not freeze the installed Xcode: the
image default is Xcode 27.1, and later images can add release candidates such
as Xcode 27.3 (27C47). Neither is approved.
[Hosted inventory](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49456630536)
confirmed image `20261123.0387.2`, macOS 27.0.1 and that exact Xcode. Retained
`runtimes.json` evidence from live-sensor run
[49532300322](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49532300322)
records the preinstalled iOS 27.2 runtimes described below.

The catalog reporting contract and iPhone/iPad capture jobs run outside PR CI.
Dispatch them only when needed:

```bash
gh workflow run ios-ui-coverage.yml -R OlyForge3D/PrintFarmer --ref development
```

The catalog run does not replace local simulator screenshots for rendered iOS
changes. Required iOS PR checks are unchanged.

Use `resolve-ios-simulator.sh --udid` locally for the same test policy.
Passing a UDID directly to `run-tests.py` bypasses that preflight.
The App Store screenshot script uses the same `--udid` policy and still
requires the exact iPhone 17 Pro Max and iPad Pro 13-inch (M5) device types
and native dimensions. The catalog render profile in
`mobile/ui-coverage/catalog.json` names the same Xcode and runtime builds.
Device archives use the independent [distribution SDK guard](#release-eligibility).

Both live-sensor proofs boot a fresh simulator before `build-for-testing`,
as in PR CI. The native build separates first boot from service startup.
Only then do the emulator and API start, each with its own 90-second readiness
check. This keeps SQLite writes out of boot and compilation. `ios-boot.log`
and `ios-build.log` separate those failures from login and sensor assertions
in `test.log`. Boot, build and the named `test-without-building` share the
1,440-second budget.
The backend UI proof advances the frozen Moonraker emulator clock one second
before each live temperature or fan write. Equal event times are stale, even
when the control request succeeded. For TestEmulator, each poll can refresh
the nozzle and bed measurement times; the proof checks them against the
corresponding readings and rejects time regressions or unrelated field changes.

The simulator jobs use the shared resolver's approved standard iOS 27.2
runtime: identifier `com.apple.CoreSimulator.SimRuntime.iOS-27-2`, version
27.2, build 24B8117. The `xcode-27` image preinstalls it together with
iPhone 17 and iPad Pro 13-inch (M5) devices, the default destinations. It also
carries `com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4` (24B91016s),
an iPhone Duo runtime with the same display name and version, plus iOS 27.0
and 27.1. Only the identifier-and-build tuple approves a runtime.

Each simulator job checks that exact preinstalled runtime before creating a
missing preferred device, with a 10-minute bound. It never downloads a runtime:
if 24B8117 is missing or unavailable, the job fails closed and prints the
installed runtime list. Do not substitute another 27.x runtime, a downloaded
image or the retired iOS 26.5 (23F77) runtime; changing the approved build
needs fresh hosted inventory and review. The resolver validates the tuple
again before selecting a destination. The iOS 17.0 deployment target is
unchanged.

For a missing destination or runtime bundle, compare the `simctl runtime list`
entries after setup and on failure in unit, XCUI and live-sensor job logs. A
`Ready` state alone does not prove the mount stayed available. Record the
image version, mount paths, device UDID and last completed test before
classifying a failure. Earlier iOS 26.5 qualification lost the downloaded
23F77 runtime mid-run; see [the hosted runtime investigation](https://github.com/actions/runner-images/issues/15374).

### Release eligibility

Apple's ITMS-90725 notice after TestFlight build 466 announces an iOS/iPadOS
SDK 27 minimum for uploads starting April 2027, including TestFlight. The
month-only notice does not establish a precise effective day.

`testflight-beta.yml`, the PR device archive in `ios-pr-ci.yml`, and the
secret-free `canonical-ios-build` job in `ci.yml`
select `/Applications/Xcode_27.2.app` on the hosted `xcode-27` arm64 image.
They require exactly Xcode 27.2 build 27B52, without fallback, and reject a
missing, malformed or pre-27 selected `iphoneos` SDK. The archive guard checks
the actual `PrintFarmer.app`, required bundled `PrintFarmerScanWidgets.appex`
and any additional bundled extensions: `DTSDKName`/`DTPlatformName` must name
a device SDK >=27, and every binary architecture's `LC_BUILD_VERSION` must
report platform IOS with SDK >=27. Missing bundles, plists, executables or
build metadata fail closed before export/upload. iOS 17.0 deployment targets
and `SDKROOT=iphoneos` remain unchanged; building with SDK 27 does not require
users to run iOS 27.

For nonpublishing qualification of a pushed branch, run
`gh workflow run ios-pr-ci.yml --ref <branch>`.
This manual dispatch runs only selection and the unsigned Release device archive,
under distinct qualification-only job names; simulator jobs are skipped under
noncanonical names. It does not replace
the full canonical release matrix or PR checks. The ordinary `ci.yml` release
qualification still runs the same guarded archive alongside the other gates.
The `ios-distribution-qualification` artifact retains source SHA, host/Xcode/
selected SDK, archive log, bundle plists and binary SDK verification output.
In canonical CI, the verifier and its tests come from the immutable workflow
revision (also recorded), not the selected application revision, so eligible
historical release sources that predate the guard remain qualifiable. Manual
PR-workflow qualification uses the guard and application from the same checkout;
its recorded source SHA identifies both. Manual archive concurrency is
isolated from PR CI; qualifying a branch does not cancel its PR matrix. Main CI
selection, tooling/design enforcement and protected check names are unchanged.
It uses no signing secrets, creates no release tags, exports no IPA and never
uploads to Apple. Signed packaging and App Store acceptance remain separate
release evidence; distribution triggers, signing and versioning are unchanged.

Any future [strict snapshot comparison](../mobile/PrintFarmerTests/Views/__Snapshots__/README.md)
must cover both host families; none exists today. A toolchain change alone does not authorize new PNGs.

## Jobs

| Job                     | Runs when                                                    | Notes                                                                 |
| ----------------------- | ------------------------------------------------------------ | --------------------------------------------------------------------- |
| `select`                | always                                                       | Classifies changed paths; emits `want_*`, `matrix`, `mig_matrix`.     |
| `ci-tools`              | always                                                       | Runs `bash -n` + selector + hook tests + `node --test` compliance/squad-tooling suites + restore-free `validate-compliance.mjs --skip-nuget`; no .NET restore. |
| `dependency-compliance` | `want_dependency_compliance`: any .NET input, npm manifest/lockfile, or `compliance` bucket changed OR full-safe | `dotnet restore` + `node scripts/compliance/validate-compliance.mjs` — NuGet and npm dependency-license/provenance inventory, including stale npm license-text fallbacks (`LICENSE_POLICY_STALE`). See #1395, #3150. |
| `dotnet-format`         | any .NET input changed OR full-safe (same as `want_dotnet_build`) | Asserts SDK >= 10.0.200, restores, then runs `dotnet format ./farm-web.sln --verify-no-changes --no-restore`. Runs in parallel with `dotnet-build`. See #2978. |
| `nuget-vulnerabilities` | any .NET input changed OR full-safe (same as `want_dotnet_build`) | Restores `farm-web.sln` and `Farm.Web.IntegrationTests`, then fails on any vulnerable direct or transitive NuGet package. Required through `summary`; does not block `dotnet-build`. See [NuGet vulnerability scan](#nuget-vulnerability-scan) and #4407. |
| `frontend`              | React, `site/`, or `compliance` inputs changed OR full-safe   | `npm ci`, lint, build, `npm run test:coverage` in `src/Web/ReactApp/`; coverage first runs the zero-diagnostic test gate, application typecheck, and source-coverage guards through `pretest:coverage`. |
| `dotnet-build`          | any .NET input changed OR full-safe                          | Restores/builds once, explicitly builds IntegrationTests when selected, and uploads one compressed tarball per selected project. |
| `migration-drift`       | App or Slicer schema-relevant inputs changed OR full-safe    | Restores runner-local project metadata, downloads its compiled project, then runs `has-pending-model-changes --no-build`. |
| `dotnet-test`           | .NET test-relevant inputs changed OR full-safe               | **Matrix** — one leg per project/shard; downloads the archive keyed by `matrix.project`, then executes the test DLL directly. |
| `dotnet-test-providers` | .NET test-relevant inputs changed OR full-safe               | Restores locally for EF metadata, downloads API-test and App-migration outputs, applies both providers, and executes the API test DLL. |
| `summary`               | always (`if: always()`)                                      | Aggregates gates; hard-fails on required check regression.            |

### `dependency-compliance` gating (#1395)

`ci-tools` used to unconditionally run a full `dotnet restore` +
`validate-compliance.mjs` on every event — including mobile-only and
docs-only PRs — solely to keep dependency-license/provenance validation
fail-closed. That restore is real network/CPU cost with nothing to validate
when no `.NET`-relevant bucket changed: the restore only ever covers
`farm-web.sln`'s project graph, and any edit to a `.csproj` already
referenced by that graph lands in a `src/**` bucket (`api`, `infra`,
`backends`, `slicer`, `tools`, etc.) that already forces
`want_dotnet_build=true`; adding a new project to the graph requires
editing `farm-web.sln` itself, which is `shared_config` and always forces
full-safe.

`dependency-compliance` now runs the restore-then-validate pair in its own
job, originally gated by the exact same `want_dotnet_build` output the
`dotnet-build` job uses (now `want_dependency_compliance`, see below), so
mobile-only/docs-only PRs skip it entirely. Coverage does not
regress: `want_dotnet_build` is forced `true` (full-safe) on every trusted
push to `main`/`development`, on `workflow_dispatch`, and on any
`shared_config` bucket change (`Directory.Packages.props`, `NuGet.Config`,
any `*.sln`, `Directory.Build.*`) — see "Full-safe (`full_matrix=1`)
triggers" above — so dependency/license drift is still caught fail-closed
on the branches that matter. `ci-tools` itself stays restore-free and fast
on every PR.

The gate is the selector's `want_dependency_compliance` output (#3150), a
strict superset of `want_dotnet_build`. The NuGet graph argument above does
not cover the npm graph: `src/Web/ReactApp/package-lock.json` can change
without any .NET bucket changing, and the compliance policy/evidence files
under `compliance/**` and `scripts/compliance/**` belong to no .NET bucket at
all. `want_dependency_compliance` is therefore also `true` when:

- a `package.json` or `package-lock.json` listed in the policy's
  `npmLockFiles` changes (`src/Web/ReactApp/`, `tests/ui-validation/`,
  `tools/`) — the selector test suite asserts the selector's list matches
  the policy; or
- any path in the `compliance` bucket changes.

A `compliance` bucket change also forces `want_frontend=true`, so the
`frontend` job's `create-npm-notices.mjs` step (which needs `npm ci`
`node_modules`) runs against a policy-only change instead of first failing in
the Docker build. `validate-compliance.mjs` itself checks the npm bundle
inventory — including stale fallback hashes and missing evidence files — and
does not need `node_modules`.

The selector cannot track every path the licensing policy reads (`LICENSE`,
`THIRD-PARTY-NOTICES.md`, policy-listed docs, Dockerfiles, release workflows,
first-party package manifests). `ci-tools` therefore runs
`node scripts/compliance/validate-compliance.mjs --skip-nuget` on every PR:
every check except the NuGet inventory, which needs a restore. The full run
in `dependency-compliance` adds the NuGet inventory.

## Selection logic (selector script)

`scripts/ci/select-dotnet-tests.sh` reads either:

- `CHANGED_FILES_FROM_Z`: path to a NUL-terminated file list (preferred), or
- `CHANGED_FILES`: newline-separated list (used by the workflow's fallback path).

It classifies each path into one of the buckets below and emits selection
outputs on `$GITHUB_OUTPUT`. `--no-renames` is passed on every `git diff`
invocation so that renames decompose to add+delete pairs — both endpoints
classify.

### Bucket → downstream mapping

| Bucket and exact path selector | Frontend | .NET build | .NET tests | Migration drift | Full-safe |
| --- | :---: | :---: | --- | --- | :---: |
| `frontend`: `src/Web/**`, `site/**` | ✓ | | | | |
| `wire_contract`: `fixtures/wire-contracts/manifest.json`, `fixtures/wire-contracts/api/**/*.json` | | ✓ | `Farm.Web.Api.Tests` | | |
| `api`: `src/api/**` | | ✓ | `Farm.Web.Api.Tests`, `Farm.Slicer.Module.Tests`, `Farm.Web.IntegrationTests`, `Farm.Infrastructure.Tests` (validates linked `src/api/Data/seed/**`), `Farm.Modules.Identity.Tests`, `Farm.Modules.Inventory.Tests`, `Farm.Modules.Administration.Tests` | `AppPg`, `AppSqlServer` | |
| `infra`: `src/infra/**` | | ✓ | `Farm.Infrastructure.Tests`, `Farm.Slicer.Module.Tests`, `Farm.OrcaSlicer.Worker.Tests`, `Farm.Modules.SmartPlug.Tests`, `Farm.Modules.PrintQueue.Tests`, `Farm.Modules.Maintenance.Tests`, `Farm.Modules.Calibration.Tests`, `Farm.Modules.Devices.Tests`, `Farm.Modules.Gcode.Tests`, `Farm.Modules.Identity.Tests`, `Farm.Modules.Inventory.Tests`, `Farm.Modules.Administration.Tests`, `Farm.Modules.Observability.Tests`, `Farm.Modules.Printers.Tests`, `Farm.Backend.Plugins.Tests` | `AppPg`, `AppSqlServer` | |
| `backend_core`: `src/backends/Farm.Backend.Plugin.Core/**` | | ✓ | `Farm.Web.Api.Tests`, `Farm.Slicer.Module.Tests`, `Farm.OrcaSlicer.Worker.Tests`, `Farm.Web.IntegrationTests`, `Farm.Infrastructure.Tests`, `Farm.Backend.Plugins.Tests`, `Farm.Modules.Printers.Tests` | | |
| `backend_plugin`: every other `src/backends/**` path (concrete plugin projects) | | ✓ | `Farm.Web.Api.Tests`, `Farm.Web.IntegrationTests`, `Farm.Infrastructure.Tests`, `Farm.Modules.PrintQueue.Tests`, `Farm.Backend.Plugins.Tests` | | |
| `slicer`: `src/slicer/**`, `src/Slicers/**`, `src/worker-shared/**` | | ✓ | `Farm.Web.Api.Tests`, `Farm.Slicer.Module.Tests`, `Farm.OrcaSlicer.Worker.Tests`, `Farm.Web.IntegrationTests`, `Farm.Infrastructure.Tests`, `Farm.Modules.PrintQueue.Tests`, `Farm.Modules.Calibration.Tests`, `Farm.Modules.Gcode.Tests` | `SlicerPg`, `SlicerSqlServer` | |
| `orca_worker`: `src/orcaslicer-worker/**` | | ✓ | `Farm.OrcaSlicer.Worker.Tests` | | |
| `smartplug`: `src/modules/Farm.Modules.SmartPlug/**` | | ✓ | `Farm.Modules.SmartPlug.Tests`, `Farm.Web.Api.Tests` | | |
| `printqueue`: `src/modules/Farm.Modules.PrintQueue/**` | | ✓ | `Farm.Modules.PrintQueue.Tests`, `Farm.Modules.Printers.Tests`, `Farm.Web.Api.Tests` | | |
| `maintenance`: `src/modules/Farm.Modules.Maintenance/**` | | ✓ | `Farm.Modules.Maintenance.Tests`, `Farm.Web.Api.Tests` | | |
| `calibration`: `src/modules/Farm.Modules.Calibration/**` | | ✓ | `Farm.Modules.Calibration.Tests`, `Farm.Modules.Gcode.Tests`, `Farm.Modules.Printers.Tests`, `Farm.Web.Api.Tests` | | |
| `gcode`: `src/modules/Farm.Modules.Gcode/**` | | ✓ | `Farm.Modules.Gcode.Tests`, `Farm.Web.Api.Tests` | | |
| `identity`: `src/modules/Farm.Modules.Identity/**` | | ✓ | `Farm.Modules.Identity.Tests`, `Farm.Web.Api.Tests` | | |
| `inventory`: `src/modules/Farm.Modules.Inventory/**` | | ✓ | `Farm.Modules.Inventory.Tests`, `Farm.Web.Api.Tests` | | |
| `administration`: `src/modules/Farm.Modules.Administration/**` | | ✓ | `Farm.Modules.Administration.Tests`, `Farm.Web.Api.Tests` | | |
| `observability`: `src/modules/Farm.Modules.Observability/**` | | ✓ | `Farm.Modules.Observability.Tests`, `Farm.Web.Api.Tests` | | |
| `printers`: `src/modules/Farm.Modules.Printers/**` | | ✓ | `Farm.Modules.Printers.Tests`, `Farm.Web.Api.Tests` | | |
| `migrations_app`: `src/migrations/Farm.Migrations.*/**` | | ✓ | `Farm.Web.Api.Tests`, `Farm.Web.IntegrationTests`, `Farm.Infrastructure.Tests` | `AppPg`, `AppSqlServer` | |
| `migrations_slcr`: `src/migrations/Farm.Slicer.Migrations.*/**` | | ✓ | `Farm.Web.Api.Tests`, `Farm.Slicer.Module.Tests`, `Farm.Web.IntegrationTests`, `Farm.Infrastructure.Tests` | `SlicerPg`, `SlicerSqlServer` | |
| `tests_api`: `src/tests/Farm.Web.Api.Tests/**` | | ✓ | `Farm.Web.Api.Tests`, `Farm.Modules.Identity.Tests`, `Farm.Modules.Inventory.Tests`, `Farm.Modules.Administration.Tests` | | |
| `tests_infra`: `src/tests/Farm.Infrastructure.Tests/**` | | ✓ | `Farm.Infrastructure.Tests` | | |
| `tests_backend_plugins`: `src/tests/Farm.Backend.Plugins.Tests/**` | | ✓ | `Farm.Backend.Plugins.Tests` | | |
| `tests_slicer`: `src/tests/Farm.Slicer.Module.Tests/**` | | ✓ | `Farm.Slicer.Module.Tests` | | |
| `tests_orca`: `src/tests/Farm.OrcaSlicer.Worker.Tests/**` | | ✓ | `Farm.OrcaSlicer.Worker.Tests` | | |
| `tests_smartplug`: `src/tests/Farm.Modules.SmartPlug.Tests/**` | | ✓ | `Farm.Modules.SmartPlug.Tests` | | |
| `tests_printqueue`: `src/tests/Farm.Modules.PrintQueue.Tests/**` | | ✓ | `Farm.Modules.PrintQueue.Tests` | | |
| `tests_maintenance`: `src/tests/Farm.Modules.Maintenance.Tests/**` | | ✓ | `Farm.Modules.Maintenance.Tests` | | |
| `tests_calibration`: `src/tests/Farm.Modules.Calibration.Tests/**` | | ✓ | `Farm.Modules.Calibration.Tests` | | |
| `tests_gcode`: `src/tests/Farm.Modules.Gcode.Tests/**` | | ✓ | `Farm.Modules.Gcode.Tests` | | |
| `tests_identity`: `src/tests/Farm.Modules.Identity.Tests/**` | | ✓ | `Farm.Modules.Identity.Tests` | | |
| `tests_inventory`: `src/tests/Farm.Modules.Inventory.Tests/**` | | ✓ | `Farm.Modules.Inventory.Tests` | | |
| `tests_administration`: `src/tests/Farm.Modules.Administration.Tests/**` | | ✓ | `Farm.Modules.Administration.Tests` | | |
| `tests_observability`: `src/tests/Farm.Modules.Observability.Tests/**` | | ✓ | `Farm.Modules.Observability.Tests` | | |
| `tests_printers`: `src/tests/Farm.Modules.Printers.Tests/**` | | ✓ | `Farm.Modules.Printers.Tests` | | |
| `tests_integration`: `src/tests/Farm.Web.IntegrationTests/**` | | ✓ | `Farm.Web.IntegrationTests` | | |
| `tests_shared`: `src/tests/Farm.Testing.Shared/**` | ✓ | ✓ | all | all | ✓ |
| `tests_other`: every other `src/tests/**` path | ✓ | ✓ | all | all | ✓ |
| `discovery`: `src/discovery/**`, `src/printer-discovery/**` | ✓ | ✓ | all | all | ✓ |
| `settings`: `src/settings/**` | ✓ | ✓ | all | all | ✓ |
| `shared_config`: `global.json`, any `*.sln`, `Directory.Build.*`, `Directory.Packages.props`, `NuGet.Config`, `src/.editorconfig` | ✓ | ✓ | all | all | ✓ |
| `ci_selector`: `.github/workflows/**`, `scripts/ci/**`, `.githooks/**`, `.devcontainer/**` | ✓ | ✓ | all | all | ✓ |
| `unknown_src`: every other `src/**` path | ✓ | ✓ | all | all | ✓ |
| `tools`: `src/tools/**` | | ✓ | | | |
| `docs`: `docs/**`, root `*.md`, `LICENSE*`, root `.editorconfig`, `.gitignore`, `.gitattributes` | | | | | |
| `mobile`: `mobile/**` | | | | | |
| `compliance`: `compliance/**`, `scripts/compliance/**` (dependency-compliance too) | ✓ | | | | |
| `unclassified`: every other repository path | | | | | |

Canonical API corpus inputs also drive the iOS selector. Changes to
`fixtures/wire-contracts/manifest.json` or API fixture JSON run the real iOS
unit-test job so `WireContractCorpusTests` exercises the payloads through
`APIClient`. Corpus documentation and lock files remain inert.

Backend API-shape sources (`src/api/Program.cs`,
`src/api/Startup/{Controller,SignalR}Startup.cs`, serialization-source C# under
`src/infra/{Contracts,Domain,Dtos,Json,Models,Serialization}`, the canonical
parts-inventory `ProblemDetails` producer, and any `src/infra/**/*Contract.cs`)
do **not** run Xcode (issue #4226). The iOS jobs never build or run the backend;
they only decode the committed corpus, which a backend-only PR leaves unchanged,
so an Xcode run there adds no signal. Those paths are instead gated on Linux:
they select `Farm.Web.Api.Tests` (see the issue #2033 `infra` paragraph below), whose producer
assertions compare real backend serialization against the committed fixtures.
`test-select-ios-build.sh` checks representative paths from each pattern: each
must skip iOS and still be a dotnet-selector wire-contract input. The two path
lists are maintained by hand, so keep them in step when editing either selector.
The limit is the corpus itself: a DTO that no fixture exercises is unguarded by
either gate, exactly as it was when Xcode ran on these paths.

The required `Build (iOS)` check posts on every PR. When the selector succeeds
and explicitly reports `should_run=false` (for example a web-frontend-only PR),
the job runs on `ubuntu-latest` and only reports the skip reason, so it never
waits for the limited `xcode-27` pool. Any other outcome — iOS-relevant paths,
a failed or skipped selector (even with a stale `false` output), empty or
unexpected output, or manual dispatch — requests `xcode-27` and runs the real
archive, and the simulator jobs still run (#4225). A cancelled run does not start
the build on any runner. Root `.nvmrc`,
`package.json` and `package-lock.json` are iOS-relevant because the archive job
uses them, as is `scripts/ci/boot-ios-simulator.sh` for the simulator jobs.
`scripts/ci/tests/test-ios-pr-ci-routing.mjs` evaluates this routing in CI
tooling. `pull_request` runs read the workflow from the PR's merge ref,
so an open PR picks up a workflow change on its next `synchronize` or
`reopened` event after the change lands on its base branch (a new push, or a
close and reopen); re-running an existing run reuses that run's merge commit and
workflow.

**Affected iOS XCUI.** The Ubuntu **Select iOS XCUI** job maps the PR's
merge-base change set to test classes using
[`ios-xcui-coverage.json`](../scripts/ci/ios-xcui-coverage.json). It reports the
selected classes and runner count in the job summary. Unused matrix jobs are
never created. Focused changes pack the selected classes separately for iPhone
and iPad, retaining dedicated invocations for known slow suites. New or edited
test files select their classes; files with shared harness code run the full
matrix. The manifest maps feature view directories and exact paths for
feature-owned models, view models, and components. Shared app code such as
root navigation and services, shared simulator tooling, test plans, unmapped
mobile paths, and unavailable diffs run the full matrix. Diagnostic collection
changes run smoke suites on both families to exercise setup and cleanup.
Docs-only, web-only, backend-only, iOS unit/snapshot-only, and archive-only
tooling changes allocate no XCUI runners. Unit Tests (iOS),
Filament accessibility (iPad), and the required Build (iOS) check keep their
existing PR routing.

The full XCUI matrix runs nightly at 10:37 UTC on `development`, not on pushes.
It runs all four shards per device family without repeating the PR archive or
unit jobs. To request the same matrix manually, use
`gh workflow run ios-pr-ci.yml --ref development -f full_xcui=true`.
Manual dispatch without that option still qualifies only the unsigned device
archive. XCUI is not a required check. The hosted matrix does
not run dedicated screenshot capture, live-backend, or opt-in failure-probe
suites; those have separate workflows or local entry points.

When adding an XCTest class or a directory under `Views/`, update its coverage
entry in the manifest. Use an explicit full-run mapping for views that cannot
be isolated safely. Required CI tooling tests check the source inventory against
the manifest. To preview a selection from the repository root, run
`node scripts/ci/select-ios-xcui.mjs --paths mobile/PrintFarmer/Views/Scan/ScanFlowView.swift`.

**`infra` and the `Farm.Web.Api` test legs (issue #2033):** an `src/infra/**`-only
change no longer selects the `Farm.Web.Api.Tests`/`Farm.Web.IntegrationTests` matrix
legs. Those legs restore/build/test `Farm.Web.Api.csproj` (or its `Farm.Web.Api`
production reference) as part of their own step, so re-running them on an
infra-only change would pay for a full `Farm.Web.Api` build inside a test leg. The
separate `dotnet-build` job — still forced by `want_dotnet_build=true` for `infra` —
already compiles `Farm.Web.Api` against the change, so compile coverage is not lost;
only the (slower) web-host test suite is skipped. `Farm.Infrastructure.Tests` itself
has no `ProjectReference` to `Farm.Web.Api`, so selecting it satisfies "a change
touching only `src/infra/**` selects this leg without building `Farm.Web.Api`."
The narrow exception is an API serialization-source change under
`src/infra/{Contracts,Domain,Dtos,Json,Models,Serialization}` or any
`src/infra/**/*Contract.cs`, plus
`src/infra/Infrastructure/PartsInventory/PartsInventoryProblemDetails.cs`;
those paths additionally select `Farm.Web.Api.Tests` so the producer
wire-contract assertions execute.

`ci-tools` is unconditional and therefore runs for every bucket, including
`docs`, `mobile`, and `unclassified`. `dependency-compliance` is gated on
`want_dependency_compliance`: it runs for every bucket that sets the
".NET build" ✓ column above, plus the `compliance` bucket and the npm
manifests described in [`dependency-compliance` gating](#dependency-compliance-gating-1395).
It does NOT run for `docs`- or `mobile`-only buckets, or for React source
changes that leave `package.json`/`package-lock.json` untouched, but DOES run
for a `tools`-only bucket, since `src/tools/**` sets `.NET build` to ✓ (a
tools-only change still needs the restored `project.assets.json` the
validator reads).

Unlike `orca_worker` (a pure-service module with no owned controller),
`smartplug` also selects `Farm.Web.Api.Tests`: `AdminPowerMonitorsController`
moved into `Farm.Modules.SmartPlug`, but its own coverage
(`RouteTableSnapshotTests`, the `CustomWebApplicationFactory`-based
`AdminPowerMonitorsControllerTests`) intentionally stayed behind in
`Farm.Web.Api.Tests` — see `docs/MODULE_MIGRATION_PATTERN.md`. Any future
`Farm.Modules.*` phase (9-18) that owns a controller, minimal-API endpoint, or
SignalR hub (all of which `RouteTableSnapshotTests` snapshots) must add its
API-tests project the same way; a phase that moves only services (no routed
endpoint) can stay as narrow as `orca_worker`.

`printqueue` (issue #2040, Phase 12) follows the same controller-owning
pattern as `smartplug`: `PrintJobManagementService` and its 8 dependent
controllers (including `SlicePrintBridgeController`) moved into
`Farm.Modules.PrintQueue`, but the `Dispatch/` `CustomWebApplicationFactory`
integration suite and `RouteTableSnapshotTests` intentionally stayed behind
in `Farm.Web.Api.Tests`, so `printqueue` also selects it. Unlike
`smartplug`, `Farm.Modules.PrintQueue` also references `Farm.Slicer.Module`
directly (`SlicePrintBridgeController` consumes `IArtifactsService`/
`ISliceJobRepository`) and its test project references
`Farm.Backend.Plugin.OctoPrint` directly (`PrintJobManagementService`
`History`-seeding tests), so the `slicer` and `backend_plugin` rows above
also list `Farm.Modules.PrintQueue.Tests` as a dependent.

Similarly, `maintenance` selects `Farm.Web.Api.Tests`: five controllers plus
`MaintenanceHub` (the first SignalR hub extracted into a module) moved into
`Farm.Modules.Maintenance`, but `RouteTableSnapshotTests`,
`MaintenanceHubAuthorizationIntegrationTests`, and
`MaintenanceScheduleDeploymentToolheadScopeTests` intentionally stayed behind
in `Farm.Web.Api.Tests`.

`calibration` follows the same controller-owning pattern: its two moved
controllers' own coverage (`RouteTableSnapshotTests`, the calibration
contract-negotiation and health-check tests) intentionally stayed behind in
`Farm.Web.Api.Tests`, so the bucket selects both `Farm.Modules.Calibration.Tests`
and `Farm.Web.Api.Tests`. Because `Farm.Modules.Calibration` depends on both
`Farm.Infrastructure` and `Farm.Slicer.Module`, the `infra` and `slicer` buckets
also select `Farm.Modules.Calibration.Tests`. `Farm.Modules.Gcode` project-references
`Farm.Modules.Calibration` directly (`GcodeArtifactPromoter` implements
`IGcodeArtifactPromoter`, which moved into Calibration in Phase 10), so the
`calibration` bucket also selects `Farm.Modules.Gcode.Tests` -- a Calibration-only
change must re-run Gcode's tests too.

`gcode` follows the same controller-owning pattern: its five moved
controllers' own coverage (`RouteTableSnapshotTests`) intentionally stayed
behind in `Farm.Web.Api.Tests`, so the bucket selects both
`Farm.Modules.Gcode.Tests` and `Farm.Web.Api.Tests`. Because
`Farm.Modules.Gcode` depends on `Farm.Infrastructure`,
`Farm.Slicer.Module`/`Farm.Slicer.Module.Api` (this module requires
`AddSlicerModule` on), and `Farm.Modules.Calibration` (`GcodeArtifactPromoter`
implements `IGcodeArtifactPromoter`, which moved into Calibration in Phase 10),
the `infra`, `slicer`, and `calibration` buckets also select
`Farm.Modules.Gcode.Tests`.

`identity` follows the same controller-owning pattern: its nine moved
controllers' own coverage (the 4 reflection-based architecture tests,
`RouteTableSnapshotTests`, and the genuine `CustomWebApplicationFactory`
integration tests exercising the assembled host) intentionally stayed behind in
`Farm.Web.Api.Tests`, so the bucket selects both `Farm.Modules.Identity.Tests`
and `Farm.Web.Api.Tests`. Unlike the other modules, one relocated test
(`SecurityAuditControllerTests`) *did* move into `Farm.Modules.Identity.Tests`
even though it depends on the host's `CustomWebApplicationFactory<Program>` —
resolved via a `ProjectReference` from `Farm.Modules.Identity.Tests` to
`Farm.Web.Api.Tests` plus a matching `InternalsVisibleTo`. That reverse
dependency is why the `api` and `tests_api` buckets also select
`Farm.Modules.Identity.Tests`: an api-only or `Farm.Web.Api.Tests`-only change
can alter `CustomWebApplicationFactory`'s runtime behavior without touching any
identity-owned path, and would otherwise silently escape re-selection.

`inventory` follows the same controller-owning pattern: its eleven moved
controllers' own retained route coverage (`RouteTableSnapshotTests`) still stays
behind in `Farm.Web.Api.Tests`, so the bucket selects both
`Farm.Modules.Inventory.Tests` and `Farm.Web.Api.Tests`. Like `identity`, some
relocated tests in `Farm.Modules.Inventory.Tests` also reuse
`CustomWebApplicationFactory` and shared `TestInfrastructure` helpers from
`Farm.Web.Api.Tests` via a direct project reference, which is why the `api`,
`infra`, and `tests_api` rows above also include `Farm.Modules.Inventory.Tests`.

`administration` (issue #2042, Phase 14) follows the same controller-owning,
reverse-dependency pattern as `identity`: the Admin Control Center overview
aggregation, admin data export/import, Home Assistant, and Telegram admin
controllers, plus the settings and unified-settings controllers, moved into
`Farm.Modules.Administration`, but `RouteTableSnapshotTests` intentionally
stayed behind in `Farm.Web.Api.Tests`, so the bucket selects both
`Farm.Modules.Administration.Tests` and `Farm.Web.Api.Tests`. Three relocated
tests (`AdminDataControllerTests`, `UnifiedSettingsPerKeyPostTests`,
`UnifiedSettingsAnonymousAccessTests`) moved into
`Farm.Modules.Administration.Tests` even though they depend on the host's
`CustomWebApplicationFactory<Program>` — resolved via a `ProjectReference`
from `Farm.Modules.Administration.Tests` to `Farm.Web.Api.Tests` plus a
matching `InternalsVisibleTo`. That reverse dependency is why the `api` and
`tests_api` buckets also select `Farm.Modules.Administration.Tests`: an
api-only or `Farm.Web.Api.Tests`-only change can alter
`CustomWebApplicationFactory`'s runtime behavior without touching any
administration-owned path, and would otherwise silently escape re-selection.
`Farm.Modules.Administration` also depends on `Farm.Settings.Abstractions`
directly (for `SettingsController`/`UnifiedSettingsController`'s
`IAppSetting`/`IValidatableSetting` types), in addition to `Farm.Infrastructure`,
which is why the `infra` bucket also selects `Farm.Modules.Administration.Tests`.

### Full-safe (`full_matrix=1`) triggers

- Any of: `shared_config`, `ci_selector`, `unknown_src`, `discovery`, `settings`, `tests_other`, `devcontainer`.
- `workflow_dispatch` event.
- `push` to `main` or `development`.
- Caller sets `FORCE_FULL_SAFE=1`.
- NUL-parse failure of the `_Z` file.
- Git-quoted path detected in newline-form input (non-ASCII name → forces full-safe).

The workflow intentionally has no `push.paths` filter. Every push to `main` or
`development` dispatches CI, and the selector forces full-safe before reading
the changed-path set.

`Farm.Web.IntegrationTests` is invoked as a project-scoped matrix leg, not via
`farm-web.sln`. The selector emits `run_integration=true` for that leg. When it
is selected, `dotnet-build` restores and builds it explicitly with
`-p:RunIntegrationTests=true` after the solution build. Its consumer then runs
the compiled DLL in assembly mode, where project-evaluation properties no
longer apply.

Each matrix leg also carries a `filter` field. The default PR gate uses
`Category!=DbHeavy&Category!=Docker`, and `dotnet-test` passes that value through
to assembly-mode `dotnet test <test.dll> --filter`, so the selector and workflow
stay aligned without re-encoding the same category rule in one branch only.
VSTest applies the same `=`, `!=`, `~`, `|`, and `&` filter grammar in assembly
mode. This keeps the ordinary PR path narrow while leaving provider-heavy
`DbHeavy` / `Docker` runs to the separate provider job and the fail-closed
full-safe matrix.

Projects with manifest `shards` expand into one leg per shard. Leg names use
`<leg>-<shard>` (for example, `Farm.Web.Api.Tests-core`), which is readable in
the checks UI and safe for the leg's TRX filename and artifact name. Every
shard keeps the same project path and `run_integration` value. Its effective
filter is:

```text
(<shard FullyQualifiedName filter>)&(<project defaultFilter>)
```

The parentheses are required because shard namespace clauses use `|`, while
the category exclusions use `&`. Thus `Farm.Web.Api.Tests` runs as `core`,
`infra`, and `services` in parallel without reintroducing provider-heavy tests.
Projects whose `shards` list is empty retain their previous single matrix leg
unchanged.

### Shared build artifacts

The workflow compiles the solution once in `dotnet-build`. It packages only
each selected runnable project's `bin/Debug/net10.0` directory as a
pre-compressed `.tgz`, then uploads that single file with
`actions/upload-artifact@v7` and `archive: false`. Consumers use
`actions/download-artifact@v8` and fetch only the project archives they need.
Artifacts are keyed by `matrix.project`, not `matrix.name`: multiple matrix
shards can execute the same assembly without rebuilding or publishing duplicate
outputs.

The workflow deliberately does **not** transport `obj/`. Generated
`project.assets.json` and `*.nuget.g.props` files embed absolute workspace,
package-cache, and source-root paths. Those paths commonly match between two
GitHub-hosted Ubuntu runners, but they are not contractual even with an exact
SDK selected from `global.json`. Tests avoid project
evaluation entirely by executing the compiled DLL. EF consumers still need
project metadata, so each migration leg performs a measured 7–9 second local
restore before running `dotnet ef --no-build`; the provider job similarly
restores locally before consuming the API-test and App-migration binaries.

Per-project archives are also an economic constraint, not just organization.
A measured build produced about 4 GiB under all `bin/Debug` trees; even the 11
relevant output directories were about 1.8 GiB raw. One 714 MiB compressed
monolith downloaded by every consumer would transfer roughly 8.4 GiB per
full-safe run. Project archives preserve dependency closures but prevent each
leg from downloading unrelated test and migration outputs. Tar also turns
hundreds of filesystem entries into one transfer object and preserves
permissions without paying for a second artifact compression pass.

### Exclusions

- Ordinary `dotnet-test` matrix legs exclude `DbHeavy` and `Docker` categories
  through their `--filter`. The `dotnet-test-providers` job executes those
  categories on the same ordinary .NET PR runs whenever
  `want_dotnet_test=true`.
- When the infrastructure test project is selected, the provider job separately
  runs the catalog's two populated upgrade cases against PostgreSQL and SQL
  Server, using newly named isolated databases. Its TRX guard requires both
  cases to pass with no skips; the API
  assembly's generic provider results do not substitute for this evidence.
  The configured CI accounts need create/drop database rights for these tests.

## `dotnet-format` CI gate (#2978)

CI originally dropped its `dotnet format` step and relied on the pre-push
hook below. Because that hook is local and opt-in, it never ran in agent
worktrees or in host checkouts that skipped `.githooks/setup.sh`. As a
result, 140 real diagnostics (missing BOMs, whitespace, import ordering, and
braces) accumulated on `development`. The `dotnet-format` job now enforces
the documented command on the server. It is gated on `want_dotnet_build`
(like `dotnet-build`) and needs only a restore, so it runs in
parallel with `dotnet-build`. It adds runner minutes but no wall-clock time
before the test fan-out.

### Formatter SDK requirement

Run format verification with **the exact SDK in root `global.json`**, which
must be **10.0.200 or newer**. In the 10.0.1xx
feature band, `dotnet format` ignores
`DiagnosticSuppressor`s. `xunit.analyzers` suppresses `VSTHRD200` (the
`Async` suffix rule) on test methods, and the build honors that suppressor,
so the build is clean. The old formatter does not honor it and reports
thousands of false `VSTHRD200` errors on xUnit test methods. That produced
the roughly 6,353-line output reported in #2978. Upstream fixed this in
[dotnet/sdk#48512](https://github.com/dotnet/sdk/pull/48512) and backported
it to 10.0.2xx only. The 10.0.1xx backport,
[dotnet/sdk#51997](https://github.com/dotnet/sdk/pull/51997), is still
unmerged. The CI job fails closed on a 10.0.1xx SDK.

`global.json` is the single approved SDK selector, with `rollForward: disable`
and prereleases disabled. CI setup, bootstrap installers, devcontainers and
Docker SDK build arguments consume it; target frameworks (`net10.0`) and
ASP.NET runtime image tags remain separate. If `dotnet format`
reports `VSTHRD200` on `[Fact]`/`[Theory]` methods, check
`dotnet --version` from `src/` before renaming anything.

### SDK consistency gate

The unconditional `ci-tools` job runs
`node scripts/ci/check-dotnet-sdk.mjs` and
`node --test scripts/ci/tests/test-dotnet-sdk.mjs`.
The gate rejects nested `global.json` selectors, independent CI/bootstrap/Docker
SDK pins, floating installer channels, and setup steps that do not immediately
verify and log `dotnet --version`. Negative fixtures exercise each failure.
`actions/setup-dotnet` uses `global-json-file: global.json`; the following
`python3 scripts/dotnet-sdk.py verify` fails if the selected version differs.
The release build instead reads `source/global.json` and verifies with
`--root source`, binding host restore and Docker builds to the selected application
revision rather than the separate release-tooling checkout. Release entry points
read the SDK policy without requiring the CI YAML checker's npm dependencies.

Dependabot's `dotnet-sdk` ecosystem proposes weekly root `global.json` patch
updates, including feature-band changes. Major/minor framework transitions remain
manual. Approve SDK updates only after the ordinary CI/build/formatter checks;
there is no separate SDK number to synchronize in a workflow or Dockerfile.
See [SDK installation and Docker arguments](./DOTNET_SDK_INSTALLATION.md).

## NuGet vulnerability scan

The `nuget-vulnerabilities` job (#4407) restores `farm-web.sln` and
`Farm.Web.IntegrationTests`, then runs
`dotnet list package --vulnerable --include-transitive --format json` for both.
`dotnet list` exits 0 even when it reports advisories, so
`scripts/ci/check-nuget-vulnerabilities.mjs` reads the JSON.

- **Any severity blocks.** A Low, Moderate, High or Critical advisory on any
  direct or transitive package fails the job, and `CI summary` then fails.
- **The scan fails closed.** A `problems` entry (for example an unreachable
  vulnerability source), an unreadable report, an unexpected schema version or
  an empty project list fails the job.
- **Build and tests still report.** The scan is a separate job, so
  `dotnet-build` and the test jobs still run and report when an advisory is
  published.
- **Local builds only warn.** The MSBuild audit warnings NU1901–NU1904 remain
  non-fatal (#2094), so a new advisory never breaks local builds. It blocks
  merging only.

Because advisories come from an external database, the job can turn red on a
PR that changes no packages. To clear it:

1. Read the `::error::` annotation. It names the package, version, whether it
   is direct or transitive, the project and the advisory URL.
2. Upgrade the package, or the package that pulls it in, to a patched version.
   Shared Microsoft package families are versioned once in the root
   `Directory.Build.props`.
3. If no patched version exists yet, open a tracking issue. Then add a
   temporary entry to `scripts/ci/nuget-vulnerability-exceptions.json`:

   ```json
   {
     "package": "Example.Package",
     "advisory": "https://github.com/advisories/GHSA-xxxx-xxxx-xxxx",
     "expires": "2027-03-01",
     "issue": "#1234",
     "reason": "No patched version published yet"
   }
   ```

   An entry waives only that advisory for that package. It may last at most
   90 days, and it fails the scan once it expires. While it is active, the
   finding still appears as a warning, and an entry that matches nothing also
   warns so it gets removed. A change to the exceptions file or the checker
   selects the full .NET graph, so the PR runs the scan against the live report.

## Pre-push format gate

`.githooks/pre-push` runs the same check locally before a push. It runs
`dotnet format ./farm-web.sln --verify-no-changes` against the **exact
outgoing Git tree** — not your working directory — so local dirty state cannot
poison the check.

### Contract

- Reads Git's push list from stdin (`<local_ref> <local_sha> <remote_ref>
  <remote_sha>\n`).
- For each non-delete ref, computes `.NET`-relevant paths in the outgoing diff:
  - `src/**/*.cs`, `src/**/*.csproj`
  - `src/farm-web.sln`, `src/.editorconfig`, `src/Directory.Build.props|targets`
- If none affected → skip the format run and pass immediately.
- Otherwise, extracts the tip's tree via `git archive | tar -x` into a
  detached temporary directory and runs `dotnet format --verify-no-changes`.
- Successful verifications are cached; subsequent pushes of the same tree
  under the same SDK & formatter version skip the run.

### C# encoding and generated migrations

- `src/.editorconfig` requires UTF-8 with a BOM for C# files. Preserve the BOM
  when creating or rewriting a `.cs` file; otherwise the unfiltered gate reports
  `CHARSET` even when the source text is unchanged.
- EF Core scaffolds migration history with block-scoped namespaces. The
  migration-only `IDE0161` override keeps the file-scoped namespace preference
  for handwritten code while avoiding mass indentation churn in generated
  migration bodies. Do not manually reformat generated migrations solely to
  satisfy that style rule.
- Intentional analyzer exceptions in handwritten code remain local to the
  behavior that requires them; do not add those diagnostics to the solution-wide
  suppression list.

### Cache

Successful verifications are stamped at:

```
$(git rev-parse --git-common-dir)/pre-push-fmt-cache/<key>
```

where `<key>` is:

```
sha256(
  "pre-push-format-v2" ||
  sha256(hook_script) ||
  <tree_sha> ||
  <dotnet --version> ||
  <dotnet format --version>
)
```

Any of these changing invalidates the cache. All five fields must produce a
64-hex digest — empty SDK or formatter version fails the push closed.

### Fail-closed behaviour

- Missing `dotnet` binary → push rejected (`rc=1`).
- Missing `sha256sum`/equivalent → push rejected.
- Missing `src/farm-web.sln` in the outgoing tree → push rejected.
- Empty `dotnet --version` or `dotnet format --version` → push rejected.
- Git-diff failure → push rejected.

### Standard bypass

The hook is enforced by `git push`. The documented Git bypass is:

```bash
git push --no-verify
# or
git push -n
```

This skips all local pre-push hooks (including this one) exactly once, per
Git's design. Use it in genuine emergencies only.

**Local hooks are not server-enforceable.** Anyone can bypass or delete their
copy. The `dotnet-format` CI job is the server-side enforcement; the hook
exists to give the same feedback before a push.

## Install the hooks

From the repo root:

```bash
.githooks/setup.sh
```

This points `core.hooksPath` at `.githooks/` and marks the hooks executable.
Devcontainer setup calls this on first attach; you only need to run it
manually on host-native checkouts.

## Timing (order-of-magnitude)

Baselines depend on runner load, artifact-service throughput, and PR size.
Run 32928133031 measured the duplicated restore/build work that this topology
removes:

| Full-safe duplicated work | Measured before | Shared-build shape |
| --- | ---: | ---: |
| Seven ordinary test legs | 1,081 runner-seconds | One project archive download/extract per leg |
| Four migration legs | 577 runner-seconds | 7–9 second local restore per leg plus one project archive |
| Provider job | 242 runner-seconds | Local restore plus three project archives |
| Total restore/build duplication | about 1,900 runner-seconds | One roughly 296-second solution build plus packaging and consumers |

The pre-change experiment projected about **1,640 runner-seconds (27
runner-minutes) saved per full-safe run even with a monolithic archive**.
Per-project archives reduce transfer below that conservative model, although
API sharding downloads the same API-project archive once per shard. This is a
billing optimization: the central build becomes a fan-out barrier, so expect a
roughly **60–90 second fan-out delay** before test execution. In exchange, API
test sharding targets the measured 26-minute long tail at roughly **12 minutes
wall-clock** by running its three partitions concurrently. Narrow .NET
selections can see a smaller version of the shared-build tradeoff. React-only
and docs-only runs are unchanged because `dotnet-build` remains selector-gated.

The pre-push hook gives local `dotnet format` feedback before a push. It is
cached after the first successful verification of each tree. The
`dotnet-format` CI job re-runs the check in parallel with `dotnet-build`.

## Failure diagnosis

- `select` failed → inspect the "changed paths" section printed to the job
  summary; treat any surprise as a bug in the selector and add a test case in
  `scripts/ci/tests/test-select-dotnet-tests.sh`.
- `ci-tools` failed → the selector or hook tests regressed. Reproduce with
  `bash scripts/ci/tests/test-select-dotnet-tests.sh` and
  `bash .githooks/tests/test-pre-push.sh` locally.
- `dependency-compliance` failed → a NuGet or npm package license/provenance
  check regressed (including a stale npm fallback hash or a missing evidence
  file), or the solution failed to restore. Reproduce with
  `cd src && dotnet restore ./farm-web.sln && cd .. && node scripts/compliance/validate-compliance.mjs`.
  If it unexpectedly ran (or was skipped) for a given PR, check
  `want_dependency_compliance` in the `select` job summary — it is
  `want_dotnet_build` plus npm-manifest and `compliance` bucket changes.
- `dotnet-format` failed → the job log lists each file, line, and diagnostic
  ID. Reproduce with `cd src && dotnet restore ./farm-web.sln && dotnet format
  ./farm-web.sln --verify-no-changes --no-restore`. Fix with the same command
  without `--verify-no-changes`, using SDK >= 10.0.200 (see
  [Formatter SDK requirement](#formatter-sdk-requirement)). If the SDK
  assertion step failed, the runner resolved a 10.0.1xx SDK.
- `dotnet-test` matrix leg failed → per-leg `TestResults/*.trx` is uploaded
  as `dotnet-test-results-<leg>` artifact. Download and inspect. The
  workflow also asserts that the TRX reports non-zero executed tests, so an
  empty test run is a hard failure rather than a silent pass.
- `migration-drift` failed → `dotnet ef migrations has-pending-model-changes`
  exited non-zero for one or more `context × provider` matrix legs. That exit
  code does **not** uniquely mean "the model drifted"; the same non-zero
  status is also returned for EF Core tooling, design-time context, provider
  loading, or restore/build failures. Inspect the failing leg's `dotnet ef`
  output in the job log: if it reports pending model changes, regenerate the
  affected migration by running (from `src/`, one invocation per affected
  `context × provider` pair):

  ```bash
  DB_PROVIDER=<postgres|sqlserver> dotnet ef migrations add <PascalCaseName> \
    --project ./migrations/<MigrationsProject> \
    --startup-project ./migrations/<MigrationsProject> \
    --context <AppDbContext|SlicerDbContext>
  ```

  where `<MigrationsProject>` is one of `Farm.Migrations.PostgreSQL`,
  `Farm.Migrations.SqlServer`, `Farm.Slicer.Migrations.PostgreSQL`, or
  `Farm.Slicer.Migrations.SqlServer` — the matrix leg's `MATRIX_PROJECT`
  value in the failing job log identifies which one. `AppDbContext` pairs
  with the two `Farm.Migrations.*` projects; `SlicerDbContext` pairs with
  the two `Farm.Slicer.Migrations.*` projects. Commit the generated files
  under `src/migrations/<MigrationsProject>/Migrations/` alongside the
  model change. If instead the log reports a tool / design-time / provider
  / build error, fix that — no new migration is needed.

## Extending

- **New test project**: add an entry to the checked manifest
  `scripts/ci/dotnet-test-manifest.json` (`name`, `productionProject`,
  `testProject`, `pathPrefixes`, `dependsOnProjects`, `defaultFilter`,
  `shards`, `requiresProviders`, `runIntegration`, `leg`) and (as needed)
  the classification map in `select-dotnet-tests.sh`, then add a matching
  test case in the selector suite. Add the project's direct-upload step to
  `dotnet-build`; consumers derive the matching archive name from
  `matrix.project`. Add the project to `farm-web.sln` when appropriate, but
  CI also supports required projects that intentionally live outside the
  solution. Run
  `bash scripts/ci/tests/test-dotnet-test-manifest.sh` to confirm the
  manifest still registers every `*.Tests.csproj` on disk exactly once (and,
  for `Farm.Web.Api.Tests`, that its `shards` remain exhaustive, mutually
  exclusive, non-empty, and that each xUnit test source is covered by its
  owning shard's `FullyQualifiedName` filter) before opening a PR — the same
  check also runs in the `ci-tools` job. `bash
  scripts/ci/tests/test-select-dotnet-tests.sh` also fails closed
  (`case_manifest_upload_artifact_sync`) if the new project's
  `dotnet-build` upload step is missing, misspelled, or never added — see
  "Upload-artifact/manifest sync guard" below — so a forgotten upload step
  is caught locally and in `ci-tools` instead of silently drifting.
- **New bucket**: extend `classify_path()` and add a case in the selector suite.
- **New full-safe trigger**: extend the trigger switch in `main()` of the
  selector and add a case.
- **Docker/external-service opt-in**: consider a separate workflow triggered
  by `workflow_dispatch` rather than expanding this one.

### Test-project manifest

`scripts/ci/select-dotnet-tests.sh` loads its `ALL_TEST_PROJECTS` list from
`scripts/ci/dotnet-test-manifest.json` at startup (via a `python3`/`python`
loader; override the path with `TEST_MANIFEST_PATH` for testing) instead of a
hardcoded array, so there is exactly one checked source of truth per test
project. The manifest is fail-closed: a missing file, invalid JSON, or an
empty `testProjects` list all exit non-zero (rc=3) rather than silently
producing an empty test matrix.

Per-entry fields:

| Field | Meaning |
| --- | --- |
| `name` | Test-project identifier used to select a manifest entry; emitted shard legs derive unique names from it. |
| `productionProject` | The `.csproj` under `src/` whose changes this test project primarily covers. Documentation only. |
| `testProject` | Path to the test `.csproj`, relative to `src/`. Consumed by the selector and the CI matrix. |
| `pathPrefixes` | Repo paths whose changes should select this project. Documents the existing `classify_path()` bucket mapping; not re-interpreted at runtime — see the bucket table above for the authoritative mapping. |
| `dependsOnProjects` | Additional production paths this test project's coverage depends on (declarative documentation, validated by eye, not enforced). |
| `defaultFilter` | The `dotnet test --filter` expression used by the ordinary PR gate. |
| `shards` | Optional `{name, namespacePrefixes, filter}` partitions. Each shard becomes a unique matrix leg while retaining the same `matrix.project`, so all shards consume one compiled project artifact. |
| `requiresProviders` | Non-empty only for projects with `DbHeavy`/`Docker`-tagged tests exercised by the separate `dotnet-test-providers` job (e.g. `["postgres", "sqlserver"]`). |
| `runIntegration` | `true` only for `Farm.Web.IntegrationTests`; passed through as `-p:RunIntegrationTests=true`. |
| `leg` | Base CI matrix-leg name. Shards add a unique suffix while `matrix.project` remains the stable build-artifact identity. `CI summary` remains the only aggregate required check. |

`Farm.Moonraker.Emulator.Tests` and `Farm.Slicer.ProfileParsing.Tests` are
registered in the manifest (see #2022) but have no dedicated bucket in
`classify_path()` — a change to either project's own directory only
currently reaches them via the `tests_other` full-safe fallback, and a
change to their production dependencies does not scope-select them. This is
intentionally unchanged by the manifest; giving them a dedicated bucket is a
possible future improvement, not part of this file's job.

Validate the manifest itself with:

```bash
bash scripts/ci/tests/test-dotnet-test-manifest.sh
```

The validator's own logic (duplicate-`testProject`-path detection, full
schema enforcement, fail-closed behavior on a crashed reader) has its own
regression suite, run against mutated copies of the real manifest:

```bash
bash scripts/ci/tests/test-dotnet-test-manifest-checks.sh
```

### Upload-artifact/manifest sync guard

The `dotnet-build` job's per-project `actions/upload-artifact@v7` steps are
hardcoded (see "Extending" above) while the `select` job's `TEST_MATRIX`/
`MIG_MATRIX` outputs are generated at runtime from
`scripts/ci/dotnet-test-manifest.json` and `select-dotnet-tests.sh`'s
`ALL_MIG_ENTRIES` migration list. Nothing enforced these two halves stay in
sync until the manifest-upload-artifact guard was added (#2091): a test
project added to the manifest with no matching upload step would silently
fail every consuming test job with a missing-artifact error, and a stale
upload step left behind after removing a project would silently upload
nothing useful.

`scripts/ci/tests/test-select-dotnet-tests.sh` now asserts, in both
directions, that the set of `Upload <name> build` steps in the
`dotnet-build` job of `.github/workflows/ci.yml` matches exactly the set of
manifest `testProjects[].name` values plus the four migration project names
parsed out of `select-dotnet-tests.sh`'s own `ALL_MIG_ENTRIES` array (so the
guard cannot itself drift from the selector's canonical migration list):

- `case_manifest_upload_artifact_sync` — the real `ci.yml` and the real
  manifest/selector must currently agree.
- `case_upload_artifact_guard_rejects_missing_upload_step` — a manifest/
  migration project with no matching upload step in `dotnet-build` (e.g. a
  new test project registered in the manifest but never wired into
  `dotnet-build`) is rejected, naming both the project and
  `.github/workflows/ci.yml`.
- `case_upload_artifact_guard_rejects_orphaned_upload_step` — an upload
  step naming a project that no longer exists in the manifest or migration
  list is rejected, naming both the project and
  `scripts/ci/dotnet-test-manifest.json`.

This runs as part of `bash scripts/ci/tests/test-select-dotnet-tests.sh`,
which the `ci-tools` job already runs on every PR — no separate opt-in step
is required.
