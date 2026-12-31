## XCUI timeout diagnosis (#2573)

### First-server introduction at largest text (#4099)

In [iPad run 49514993709](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49514993709/job/152439400382),
the introduction was visible and already in the accessibility tree. The
[app and runner logs](https://github.com/OlyForge3D/PrintFarmer/issues/4099#issuecomment-7746523875)
show that XCTest's lazy `firstMatch` walk was still evaluating the title
when the 20-second main-run-loop watchdog aborted the test app. The 10-second
wait had expired without an answer, not with evidence of a missing label.

`testFirstServerAtLargestText` uses `.element` for the single form and both
unique text predicates. It checks that the introduction is hittable between
the form's top and Save, then exercises Reachability and URL entry. The
separate `34-first-server` audit runs at Large, not maximum text size.

The [iPhone control](https://github.com/OlyForge3D/PrintFarmer/issues/4099#issuecomment-7750266504)
failed **after** finding the label. From identical frames, an 85.2 pt drag
with no hold scrolled the introduction anywhere from 281 to 344 pt, sometimes
past the top of the form. A slow drag with a brief hold before release limits
momentum. The test stops dragging once the label clears Save and still checks
both edges and hittability.

### Scan shard invocation capacity (#3730)

Run `49326573887` exhausted the unchanged 1440-second invocation budget on
both scan shards while tests were still progressing: iPhone completed 23
tests and iPad completed 19 before interruption. The iPad timing receipt
records 1175 seconds of completed tests plus 265 seconds of other invocation
time. These are aggregate-budget failures, not evidence that the interrupted
test hung.

The seven Add Spool/NFC lifecycle cases now live in
`ScanSpoolLifecycleUITests` and run in a separate invocation before the
remaining 17 `ScanStationUITests` cases, on each existing shard-2 runner.
Both steps retain the original 25-minute step limit, 1440-second invocation
budget, XCTest watchdogs, finalization limit and failed-test retry policy.
The second step still executes if the lifecycle step fails; each invocation
retains its own result, log, events, timing and retry artifacts. Matrix and
shell-contract tests guard selection of both classes without duplication.
Barcode Intake's new-filament measurement cases (#4289) live in
`BarcodeIntakeMeasurementUITests` and run in a dedicated shard-1 step,
`barcode-intake-xcui`, after Login. CI run 50726472111 showed the class taking
about 735 seconds, which left the shared shard-1 invocation only about 41
seconds of its 1440-second budget for retries. The step therefore keeps its own
budget, 25-minute limit and retry, result, log, events and timing artifacts.
The shard step omits the class and still runs if the step fails. Adding the
class to shard 2 would push `ScanStationUITests` toward the limit.

The same run's iPad shard-4 preview-retry failure is separate. Its first and
retry attempts never left Farm after tapping a partially visible printer
card at the largest text size. The test now uses the existing dock-aware
Farm-card helper and asserts the exact printer destination before checking
preview recovery. The retry behavior and minimum 44pt controls remain
required; geometry comparisons allow only 1e-9pt floating-point noise.

PR #4286 first added its iOS 27 toolbar contrast and fit cases to
`ScanStationUITests`. In run `50663829973` they reported 451 seconds on iPad
and 381 on iPhone, and the iPad shard-2 invocation exhausted its 1440-second
budget (1397 seconds of completed tests; iPhone finished at 1307). Those
cases now live in `ToolbarContrastUITests` and run in shard 3, whose
invocation used the least time in that run: 494 seconds on iPad and 454 on
iPhone, including 458 and 380 seconds of tests. Adding the moved cases
projects invocations of about 945 and 835 seconds, leaving about 495 and 605
seconds of the 1440-second invocation budget.

PR #4277 selected `ContentUnavailableDynamicTypeUITests` in shard 3. In run
`51194183404` its 19 cases reported 699 seconds on iPad, and the shared iPad
shard-3 invocation exhausted its 1440-second budget (1377 seconds of completed
tests, all passing) partway through `ToolbarContrastUITests`, so no retry ran.
The class now runs in a dedicated shard-3 step, `content-unavailable-xcui`,
before the shard step, which omits it and still runs if the step fails. The
step keeps its own budget, 25-minute limit and retry, result, log, events and
timing artifacts; the shard step returns to its earlier, roughly 1000-second
load. The same PR's nine `EmptyContentDynamicTypeUITests` and
`FailedContentDynamicTypeUITests` cases, at a similar per-case cost of about
37 seconds, run in shard 1's shard step rather than shard 4. That step's
`OperatorShellUITests` load of about 575-660 seconds leaves room for them, while
shard 4 already reported 860-1006 seconds. Shard 4 keeps the single
`QueueRecentFailuresAccessibilityUITests` case.

PR #4330 (#4319) extends the Remember Code contrast case in
`ToolbarContrastUITests`. In run `51255365556` (#4277's head) that case took
44 seconds on iPhone and 53 on iPad. In the PR's own runs, the whole class took
649-874 seconds per family without a retry (790 on iPhone and 1050 on iPad with
one), and the rest of shard 3's shard step took 642-812 seconds. Together they
would have exhausted the earlier 1440-second shard-step budget, so the PR first
ran the class in a dedicated step. #4328 then raised the shard-step budget to
3240 seconds with a 55-minute limit, so the class stays in shard 3's shard
step: about 1700 seconds on iPad, or about 1900 with a Remember Code retry.

Rendered-contrast checks settle on four consecutive identical full-screen
frames within 20 seconds. In run `51375629874` each iPad poll took about
4 seconds, and the status-bar minute tick reset the count at the poll that
would have settled, so the Remember Code case passed only on retry. The XCUI
boot step therefore freezes the status bar at 9:41, as catalog and App Store
captures already do.

### Farm card disappearance invalidation (#3620)

The unsearched control-idle Farm scroll in run `40986691357` aborted app
PID `35087` after a 21-second main-thread stall. Its crash was attached under
a later Filament test, but launch/capture times and the app console correlate
it with the first Farm swipe. The main thread was committing SwiftUI lazy
subview placements; the earlier retained control crash was placing them.

Controlled local checks on iOS 26.5 (23F77), using **Xcode 27.2 (27B52) for
exploration only**, reproduced the stall with the original card lifecycle.
Removing the redundant accessibility representation did not prevent it.
Disabling media loading, or keeping loading but removing disappearance-time
media clearing, allowed the same unsearched Prusa MK4 #1 control to reach detail.

`PrinterCardMediaModel.cancel()` now invalidates only its non-observed request
revision. A disappearing lazy card must not clear the image, request or ETA
that its layout is still using. A new load clears those rendered values, and
revision/task-cancellation guards continue to reject late thumbnail and ETA
responses. The `.task` remains responsible for cancelling its async children.
Media loading, card appearance, search/return behavior and watchdog enforcement
are unchanged.

Both thumbnail and ETA presentation are qualified by the current request, so
retained media cannot accompany a changed job or service before its new load.
Focused lifecycle tests prove cancellation does not invalidate observed media,
including a non-nil ETA, late responses cannot publish, and a replacement load
clears retained media while its thumbnail and ETA responses are still blocked.
The existing same-card scroll control remains the runtime regression. Xcode
27.2 results do not certify pinned Xcode 26.6 CI or golden snapshots; the local
pinned toolchain cannot connect XCTest on macOS 27.2 (see #3627).

The iPad control failure was separate: the OR/`firstMatch` scroll query selected
the horizontal filter row (`farm.root`, frame `(0,94,1032,44)`), while the
same target card was hittable at `(685,640,331,80)` and Scan began at `y=1304`.
Its 16 responsive swipes followed by tap-point rejection were not watchdog
evidence. Qualifying the scroll query by its target-card descendant selects the
printer viewport; the existing viewport containment and Scan/keyboard clearance
guards remain unchanged. Failure attachments retain scalar geometry for diagnosis.
The control always synthesizes at least one swipe on either device family and
records its count, stopping immediately when the same card is reachable, within
the original 16-swipe bound. A visible initial card can no longer bypass the
scroll gesture.

Later, #4340 removed the inherited `farm.root` identifier. Both device families
now expose the printer list as `farm.printerList` and the filter row as
`farm.filters`, so Farm scroll queries no longer need a fallback.

### First Filament render pipeline compile (#4105)

`FilamentCoverageUITests.testMultiToolheadFilamentPageOmitsCoverageDetailsAndKeepsStableActionIDs`
failed its first attempt at `FilamentCoverageUITests.swift:143` on two shard-3
jobs. Both used Xcode 26.6 (17F113), iOS 26.5 (23F77) and hosted macOS 26.7.3
(`VirtualMac2,1`). Times are offsets from the test start in `XCUIShard.log` and
the app console:

| Job | App process | Filament tap | App idle wait | Watchdog abort | Same-simulator retry |
| --- | --- | --- | --- | --- | --- |
| Run `49476948453`, iPhone job `152378288218`, head `2caa6a36` | PID `33056`; stalled thread 0 (`90113`); watchdog thread 1 (`90312`) | 19.28s; event synthesized 19.52s | 20.00s to 40.42s (20.42s) | 40.33s (08:54:47.341412Z) | Passed, 33.668s, 0.77s post-tap idle |
| Run `49625175780`, iPad job `152885475055`, head `cbcb84d0` | PID `36333`; stalled thread 0 (`98952`); watchdog thread 11 (`99050`) | 24.40s; event synthesized 25.14s | 25.57s to 45.44s (19.87s) | 45.41s (21:54:32.113602Z) | Passed, 37.661s, 1.06s post-tap idle |

Each idle wait ended when XCTest logged `Unable to monitor event loop` or
`Unable to monitor animations` after the abort. `UITestMainThreadWatchdog`
in `UITestBootstrap.swift` samples a main-run-loop heartbeat once per
second and aborts after contiguous samples totalling 20 seconds
(`UITestMainThreadHeartbeat.stallLimit`) in which the heartbeat has not advanced.
These intervals reflect that threshold; they are not a measured compile. Thread
0 logged `fopen failed for data file: errno = 2` at 20.89s and 26.06s and was
waiting for the Metal compiler when each crash report was captured. Neither
process logged a build completion, so the compile time in the failed processes
is unknown. The assertion failed only after the abort; no missing panel was
observed.

**Signature.** Both crash reports show the same thread pair:

- Thread 0, queue `com.apple.RenderBox.Encoder`, is inside
  `CA::Transaction::commit` → `-[RBLayer display]` →
  `RB::RenderFrame::flush_pass` → `RB::Device::render_pipeline_state` →
  `-[_MTLLibrary newFunctionWithDescriptor:destinationArchive:error:]` →
  `MTLCompilerScheduler::buildRequest`, waiting in `_dispatch_sync_f_slow`.
- The `com.apple.MTLCompilerConnectionQueue` thread is in
  `MTLXPCCompilerConnection::checkConnectionAlive` →
  `xpc_connection_send_message_with_reply_sync`, waiting for the Metal compiler
  service to reply.

`MTLSimDriver` is loaded, so the compile takes the Simulator's Metal path. The
only PrintFarmer frames on thread 0 are the app entry point; the only other
PrintFarmer frames belong to the watchdog thread that triggered the abort.

**Pipeline.** A failed process aborts before RenderBox logs a completed build,
so its pipeline is inferred, not logged. The next process on each simulator
opened another printer's Filament page and logged
`building pipeline primitive_color-fia6ca8feba4 took 12.306491 seconds`
(iPhone PID `36005`) and `2.738559 seconds` (iPad PID `38130`).

The retained shard-3 and shard-4 artifacts of nine normal CI runs on
2026-12-15 contain 36 jobs that opened a Filament page. No job logged this build
more than once. Each logged build followed the job's first completed Filament
render, whichever printer it showed: coverage-scenario Voron, Bambu or duplicate
printer, the default Prusa MK4 #1 at the largest text size, or a QR/picker flow.
In the two failed jobs the first render attempt aborted, so this was the second
render. The 155 later Filament renders had 0.46–3.06s of post-tap idle.

| Jobs | First-render build |
| --- | --- |
| 33 completed | Median 1.17s, range 0.54–15.49s |
| 2 aborted | No completion logged; aborted by the 20s watchdog (the two failures) |
| 1 | No build logged |

The 15.49s build (run `49583576541`, iPhone shard 3) passed with a 17.19s
post-tap idle. The only other pipeline logged as slow,
`path_exterior-jba6la8feba4`, is first built in Farm list or search tests and
took 0.62–3.40s in 30 jobs. `fopen failed for data file: errno = 2` appears
before these cold builds. The log does not name the file, so the line is only a
correlate, consistent with a missing on-disk cache, and not a cause.

**Classification.** Within this sample, the evidence shows:

- When each abort was captured, thread 0 was in a RenderBox pipeline compile
  inside the main-thread Core Animation commit, through the Simulator Metal
  driver. That stack had no PrintFarmer frame, fixture load or XCTest query.
- In the 36 sampled jobs, the logged build followed the first completed Filament
  render for every printer and scenario observed. The sample does not exclude a
  view or fixture influence on which pipeline the page needs or how long it
  takes to compile.
- 33 of the 36 jobs logged the build at their first completed Filament
  render, and the two failures aborted at that point. So CI simulators usually
  start without it cached. One job logged no build, and the evidence does not
  show why. The hosted compiler service's latency has a long tail.

No user-facing regression is established, and none is ruled out. All retained
evidence is from Simulator on hosted virtual Macs. Apple documents that
Simulator translates Metal calls to the host Mac's GPU and does not reproduce
device performance, so these times say nothing about device hardware, and no
device evidence exists. The evidence does not identify which SwiftUI element
needs this RenderBox state, so no product rendering change is justified.

The product, test, watchdog, timeout, retry policy and baselines are
unchanged. A longer wait at line 143 cannot help because the app has already
aborted. Warming the pipeline before the test would hide the first render that
the test exercises. First attempts can still fail this way, so report them
separately from retries.

**Hosted attribution options.** These were checked against Apple's
documentation and the existing artifacts; none was run:

- GPU performance tools such as Metal System Trace: Apple's
  [Simulator Metal guide](https://developer.apple.com/documentation/metal/developing-metal-apps-that-run-in-simulator)
  states that Xcode cannot measure performance when running in Simulator, so
  they are not a supported route on the hosted Simulator profile.
- Stack sampling (crash reports, `sample` or an Instruments Time Profiler
  recording) shows where thread 0 waits but not which pipeline it requests. The
  two crash reports already provide that.
- RenderBox's console line names a pipeline only when its build completes. A
  diagnostic probe that lets a stalled compile finish, on a branch that never
  merges (for example with a longer watchdog limit), could log the stalled
  pipeline in the same process. It needs a reproduction, which occurred in 2 of
  36 sampled jobs, and coordinator approval.
- An element-by-element bisect of the Filament page on a non-merging diagnostic
  branch can use the same console line to attribute a pipeline to a view on the
  hosted profile. No logged build in the sample was under 0.54s, so a fast build
  may leave no line.

**Proof required before changing code:**

- Stalled pipeline identity: a reproduction on the approved hosted profile
  names the pipeline being compiled while thread 0 waits in
  `MTLCompilerScheduler::buildRequest`. Until then,
  `primitive_color-fia6ca8feba4` remains an inference.
- Element attribution: only after that, attribute the verified pipeline to a
  specific view, for example with the bisect above.
- User impact: first-launch Filament render timing on device hardware after a
  fresh install. The approved CI profile has no device, so this needs separately
  approved hardware.
- Upstream remedy: none was found. No public API was found that lets an app
  precompile or asynchronously create the pipelines SwiftUI's renderer builds.
  Metal binary archives attach to pipeline descriptors the app creates, and
  RenderBox creates its own. Any future Apple-supported remedy must be
  validated by an A/B run on the approved host.

**Recognizing the signature.** Look for thread 0 on `com.apple.RenderBox.Encoder`
in `RB::Device::render_pipeline_state` → `MTLCompilerScheduler::buildRequest`,
`MTLCompilerConnectionQueue` in `checkConnectionAlive`, and an app console
`fopen failed for data file` line with no `building pipeline … took` line before
the watchdog. This differs from #3035 (AttributeGraph layout starvation), the
nested first-match query stall below, and #4102. The #4102 crash report (PID
`40525`, same iPhone job) shows `XCTAutomationSupport` frames on the main
thread instead.

### Filament detail query stall (iPhone shard 3)

Run `39143583699`, job `117727392869`, failed at
`FilamentCoverageUITests.testTappingDuplicateNameCardNavigatesByStableIDToCorrectDetail`.
The retained `ios-xcui-iphone-3` artifact reports 15 passing tests and one
failure, with no runner-budget termination. The apparent helper disconnection
at `FilamentCoverageUITests.swift:135` followed an app abort, not an assertion
that the Filament button was missing.

The crash report for app PID `22164` records `UITestMainThreadWatchdog.check()`
aborting after a 20-second main-run-loop stall. The main thread was inside
`XCTElementQuery._firstMatchingSnapshotForInput`, sending automation logs through
`_os_log_impl_stream` / `_xpc_pipe_simpleroutine`. The query attachment identifies
the nested first-match printer root and panel selector followed by the Filament
button lookup.

The Filament helper now resolves its unique containers with `.element`
instead of nested `.firstMatch` queries to target the observed lazy traversal.
Coverage summaries and disclosure labels retain first-result selection through
indexed lookup because those leaf IDs can repeat in the accessibility tree.
Exact printer-ID scoping and all coverage assertions remain unchanged. The
existing three detail-navigation cases remain the regression tests on both
iPhone and iPad; no watchdog, timeout, skip, or retry policy changes.
Simulator confirmation requires the approved Xcode/macOS host; Linux syntax
validation alone cannot establish that the stall is resolved.

### Farm search first-match stall (#4102)

Two iPhone shard-3 first attempts of `PrinterListUITests.testSearchFieldExists`
lost the app to the 20-second main-run-loop watchdog. Both used test blob
`fe5a0af969378b098d1f6e6c41faec4056e4647b` and unchanged search source. Each
passed the runner's single failed-test retry:

| Run (artifact) | Failure | First attempt | Retry |
| --- | --- | --- | --- |
| `49476948453` (`16861196771`) | line 111, existence wait | 82.320s | 29.199s |
| `49625175780` (`16929564442`) | line 116, `typeText` lookup | 71.373s | 81.216s |

The app logs show XCTest's in-app automation evaluating
`Descendants matching type SearchField (First Match)` in one
`XCTPerformOnMainRunLoop` block. It fetched element types and children one
element at a time, logging each step on the main thread. The search bar's
`UISearchBarTextField` is last in that traversal. A successful revealed lookup
computed 77 element types, ending with the field. Once the keyboard was up, the
walk also crossed the keyboard windows. The collapsed check has no match, so it
walks the whole tree; PID 40525 took 5.87s for it.

While search and the keyboard were presenting, single fetches or log writes took
0.3-9.5s. PID 42944 entered the block at 21:12:25.398848, crossed the keyboard
windows, computed 46 element types and was aborted at 21:12:47.118442. PID 40525
entered at 08:58:03.226604 and was aborted at 08:58:26.687335 after only three
element types. Its App children, Window type and Window children fetches took
4.2s, 5.8s and 9.5s, so per-call latency, not walk length, dominated that abort.

Bulk hierarchy captures in those processes took 0.01-0.79s. Each spends one
main-thread block on the capture and a few log writes; matching and per-element
logging run off the main thread. In the passing retries, keyboard-up First Match
lookups took 2.73s and 3.61s; bulk captures after the keyboard appeared took
0.06-0.60s.

The test now checks that no search field exists while collapsed, waits the same
5s for `app.searchFields.element`, and asserts exactly one field before the real
tap, `typeText("Prusa")` and stable-card check. `.element` resolution fails on
duplicates instead of choosing one. Watchdog, timeouts, retries, selection and
product UI are unchanged.

Limits: the change removes the per-element walk in which PID 42944's abort
accumulated, but only reduces PID 40525's exposure. No bulk capture was
observed during the slowest fetches. Accessibility or log-write latency like
PID 40525's can still slow the main-thread capture. The flake is intermittent;
passing hosted runs cannot prove it is gone, and the corrected test still needs
confirmation on the approved hosted toolchain. The shared `searchFarm` helper
and `FarmScrollControlUITests` keep `searchFields.firstMatch`; these artifacts
attribute no failure to them.

### Harvest queue failures (#3265)

The retained iPad shard 2 bundle from run `37296414762`, original job
`111727827057` (Xcode 26.6, iOS 26.5 build 23F77), records two distinct failures:

- Eligibility navigation: the helper terminated the launch already checked in
  setup, then launched the reorder scenario without refreshing heartbeat identity
  or waiting for authenticated-shell readiness. Its first collapsed-sidebar
  snapshot took 9.607621s, exhausting the existing 8s navigation budget before
  the observed Show Sidebar toggle could be used.
- Native drag: app stderr records an uncaught `NSInternalInconsistencyException`
  in `_UIDragSnappingFeedbackGenerator`, cancelling an interaction through
  `UICollectionView.reloadData` and SwiftUI List batch updates. This is an app
  process abort, not the UI-test main-run-loop watchdog. During persistence,
  `canReorderQueue` becomes false; previously this both disabled List editing and
  switched every queued row's conditional accessibility-content branch.

Scenario relaunches now use the original test allowance, refresh heartbeat
identity, and run the same launch-readiness check before starting navigation.
Queue rows retain their content identity while accessibility actions change,
and an accepted move keeps the native editing session active until persistence
finishes. New mutations still require authorization, connectivity, fresh
revisions, and no move in flight. No assertion or timeout is relaxed.

The diagnostic PR's host sampler ran only for `matrix.key == ipad-4`; original
shards 2 and 4 used separate Actions runners (`1000171803` and `1000171804`).
Its app run-loop observer was present in shard 2, so a timing influence cannot
be excluded. An uninstrumented development baseline on an isolated iPad Pro
13-inch (M5), iOS 26.5 (23F77), **Xcode 27.0**, passed both focused cases; it does
not establish Xcode 26.6 parity or explain away the retained crash. Keep #3260
blocked until corrected-head CI evidence is available. #3263 remains unresolved;
the diagnostic PR is not a watchdog fix.

Local corrected-head validation passed all 31 `JobListViewModelTests`, all 10
`HarvestUITests` (including the two failing cases), and all 66 `UIWaitBudgetTests`
with zero failures/skips on the isolated approved iPad. Both the original and
corrected local cases passed, so local results alone do not prove which List
invalidation triggered the CI-only UIKit exception. The fix removes the observed
editing/content-identity hazards without replacing native drag or relaxing its
ordering and cross-group assertions.

### Queue reorder query scope (#3455)

Run `39524467911`, iPad shard 2 job `118983751495`, failed both Harvest
reorder cases at the alpha-handle lookup, on the first attempt and retry.
The retained retry tree shows the Queue `CollectionView` identified as
`jobList.root`, not `jobList.combined.list`. It also shows native
`Reorder Thumbnail for Queue reorder alpha.gcode` (frame
`986.5, 471.5, 27, 44`), beta, and gamma buttons. The controls are present;
the test's collection-identifier scope excludes them.

SwiftUI promotes the outer Queue root identifier onto the native collection
in the iPad split view. Queue handle and scroll queries now target
`app.descendants(matching: .any)["jobList.root"]`, which also works when
iPhone exposes a separate root container. Adjacent History and retry queries
use the same root rather than the overridden nested identifier. Product code,
eligibility, drag ordering, group boundaries, timeouts, and skips are unchanged.
The existing Harvest reorder cases remain the behavioral regression coverage;
simulator success must be established separately on both device families.

### Historical evidence

The retained `/tmp/gorman-2519-test.log` lines 4740-4742 recover the exact
duration-to-test mapping reported in [#2535](https://github.com/OlyForge3D/PrintFarmer/pull/2535)
and the [corrected breakdown](https://github.com/OlyForge3D/PrintFarmer/issues/2536#issuecomment-5573669887).
The original result bundle named at line 4667 is no longer present. That log
contains test summaries, not the failing XCUI activity, source location, or
diagnostic stacks. None of those missing details is inferred below.

| Duration | Full test identity (`PrintFarmerUITests/`) | Historical failure site/message | Runtime/toolchain | Evidence | Classification | Disposition |
| --- | --- | --- | --- | --- | --- | --- |
| 339.100s | `ShiftTasksUITests/testP7DismissClearsOnlyCurrentErrorWithoutTaskMutation` | Unavailable; reported query timeout | iPhone 17 clone 3, iOS 27 beta, Xcode 26.6 per source PR | [Retained excerpt](#retained-historical-excerpt) | Unresolved | [Owned follow-up #2577](https://github.com/OlyForge3D/PrintFarmer/issues/2577) |
| 337.731s | `ShiftTasksFailedRefreshUITests/testFailedStateHostsRefreshableScrollContainerAndRecoversCanonically` | Unavailable; reported query timeout | iPhone 17 clone 5, same source run | [Retained excerpt](#retained-historical-excerpt) | Unresolved | [Owned follow-up #2578](https://github.com/OlyForge3D/PrintFarmer/issues/2578) |
| 314.184s | `OperatorShellUITests/testAdvancedControlsGatedBehindPrinterDetail` | Unavailable; reported query timeout | iPhone 17 clone 1, same source run | [Retained excerpt](#retained-historical-excerpt) | Unresolved | [Owned follow-up #2579](https://github.com/OlyForge3D/PrintFarmer/issues/2579) |

Neighboring *passing* tests took 277-323 seconds in the same parallel run. This is
consistent with shared runner/runtime trouble, but neither establishes contention
nor rules out an app main-thread stall. Without the missing activities/stacks,
the historical cases cannot be classified as infrastructure defects.

### Retained historical excerpt

Verbatim summaries from `/tmp/gorman-2519-test.log`, preserved as
`historical-gorman-2519-test.log` in the artifact directory below:

```text
Test case 'ShiftTasksUITests.testP7DismissClearsOnlyCurrentErrorWithoutTaskMutation()' failed on 'Clone 3 of iPhone 17 - PrintFarmerUITests-Runner (80495)' (339.100 seconds)
Test case 'ShiftTasksFailedRefreshUITests.testFailedStateHostsRefreshableScrollContainerAndRecoversCanonically()' failed on 'Clone 5 of iPhone 17 - PrintFarmerUITests-Runner (82525)' (337.731 seconds)
Test case 'OperatorShellUITests.testAdvancedControlsGatedBehindPrinterDetail()' failed on 'Clone 1 of iPhone 17 - PrintFarmerUITests-Runner (79404)' (314.184 seconds)
```

SHA-256 of the complete retained log:
`24c081539c8dcbebc18c0ebc1fb1ffa573b51b54b07e96092208b783fc7b2f0d`.

### Pinned reproduction

Baseline app/harness: `325f0814b8d190bd3fb332e7b07f90adf76592a1`.
Xcode 26.6 (17F113), iOS 26.5 (23F77), arm64 iPhone 17 simulator
`0C090C35-D689-404B-926C-6C1B5CCE2429`. The device was created for this investigation,
with parallel testing disabled and deterministic `--uitesting` bootstrap unchanged.
The shared timeout plan was added before the successful run; harness logic was unchanged.

| Case | Before harness correction | Interpretation |
| --- | --- | --- |
| P7 dismiss | 13.312s, passed | Historical timeout not reproduced; cause unresolved |
| Failed refresh | 10.690s, passed | Historical timeout not reproduced; cause unresolved |
| Advanced controls | 11.334s, passed | Final safety assertions reached; not an early-return pass; cause unresolved |

All three passed without skips. `before-recovery-2573.log` and
`before-recovery-2573.xcresult` retain the run. The first attempt stopped during
SwiftPM resolution (`safe.bareRepository=explicit`), before tests ran; the recovery
used a process-scoped Git setting only, not a global configuration change.

### Timeout policy

#### One failed-test retry in normal XCUI CI

The owner-authorized normal iPhone/iPad XCUI jobs (both login and the remaining
shard tests) opt into `scripts/run-tests.py --retry-failed-tests -- ...`.
The runner does not use Xcode's native `-retry-tests-on-failure` repetition
flags. Although pinned Xcode 26.6 help describes the flag as retrying failures,
retained iOS PR CI run `39440494545` showed it re-executing every test in two
12-test shards, including tests whose first and second results were both `Success`.
Those observed successful repeats are a policy violation, not harmless duplicate
finish events, and are not accepted.

Instead, a retry is started as a second `xcodebuild` invocation with explicit
`-only-testing` selectors for just the failed test identifiers. The runner only
constructs those selectors when the first invocation has exit code 65, a complete
and well-formed invocation/action/test event sequence, one result per selected
test, and `testFailure` issue events that map exactly to its failed test IDs.
Setup/runner errors, missing or malformed event evidence, unknown test statuses,
unattributed issues, unsupported IDs or selection mismatches are not retried.
The retry must report each selected ID exactly once; any passing test, extra
identifier or repeated result in that invocation fails closed. The existing
assertions, watchdog, test timeout settings and raw repetition-option guard are
unchanged. Unit tests, local commands and diagnostic captures remain
single-attempt unless explicitly opted in.

The first and retry attempts have separate `.xcresult` and `.events.jsonl`
artifacts, plus `<stem>-first.timing.json` and `<stem>-retry.timing.json`.
The combined `<stem>.timing.json` report groups every recorded result by test
identifier and lists `flaky_tests` separately. A failed
test that succeeds on its sole retry can pass the job, but emits a **passed on
retry (flaky)** warning and CI step-summary count; it is not reported as clean
first-pass success. A second failure remains failed. The shared 1440-second
wall-clock budget, 120-second post-test/idle window and 10-second interrupt/
flush window cover both invocations; restarting xcodebuild does not reset an
open idle window. A new test start ends that idle window, and its later finish
starts the next normal post-test window.
Only a complete first-attempt test failure can be cleared by its successful,
explicitly selected retry; native retry/setup errors, cancellation, timeout and
incomplete evidence remain nonzero.

Retries share the existing 1440-second invocation and 120-second
finalization/restart budgets, including interrupt/flush time. XCTest timeouts,
assertions and the app's 20-second watchdog are unchanged. This policy improves
failure recovery cost; a green retry does not diagnose or fix an intermittent AX
stall, and it grants no extra diagnostic-capture executions.

The shared `PrintFarmer.xctestplan` enables genuine XCTest test timeouts for both
Xcode and CI, while retaining Apple's 600-second general allowance. The three
isolated cases use `executionTimeAllowance = 60` at method entry. Other tests are
not blindly capped at 60 seconds. For isolated diagnosis, the CLI default and
maximum are also 60 seconds, bounding setup as well as the test body.

[Apple's allowance semantics](https://developer.apple.com/documentation/xctest/xctestcase/executiontimeallowance)
round upward to a whole minute. A polling deadline cannot interrupt an in-flight
remote accessibility operation; XCTest's watchdog is the separate backstop.
Destination discovery timeouts and Actions step ceilings serve different purposes.

From `mobile/`, use an explicit stable simulator UDID approved through the
shared resolver. Invoking `run-tests.py` directly does not run the resolver or
check host compatibility. The [explicit exploratory mode](../README.md#local-exploration-on-macos-27)
uses the same Xcode build but does not qualify as pinned evidence:

```bash
set -o pipefail
python3 scripts/run-tests.py -- test -project PrintFarmer.xcodeproj -scheme PrintFarmer \
  -destination "platform=iOS Simulator,id=$SIMULATOR_UDID" \
  -parallel-testing-enabled NO \
  -test-timeouts-enabled YES \
  -default-test-execution-time-allowance 60 \
  -maximum-test-execution-time-allowance 60 \
  -only-testing:PrintFarmerUITests/ShiftTasksUITests/testP7DismissClearsOnlyCurrentErrorWithoutTaskMutation \
  -resultBundlePath "$RESULTS/P7.xcresult" 2>&1 | tee "$RESULTS/P7.log"
```

Create `$RESULTS` first; result-bundle paths must not already exist. CI uploads
the text logs and `.xcresult` bundles together, including failed runs.

### Diagnostic probes

`QueryTimeoutDiagnosticUITests` is compiled only with
`SWIFT_ACTIVE_COMPILATION_CONDITIONS='$(inherited) PFARM_TIMEOUT_DIAGNOSTICS'`.
Select that class explicitly in a diagnostic build. Both probes intentionally
fail, and a zero exit code is **not** a successful watchdog demonstration.
Normal builds contain neither deliberately failing test; no test is skipped.

The stall probe blocks the runner for 300 seconds and requests a 60-second
allowance. The missing-destination probe exercises the ordinary short query
failure path. It is not an app-hang reproduction.

`diagnostic-before-2573.xcresult` records exactly **60.000 seconds** for the
deliberate stall and the failure text **Test exceeded execution time allowance
of 1 minute**; `xcodebuild` exited 65. This run relied on the shared plan to
enable timeouts, without a CLI enable override. XCTest restarted its runner
after the timeout; that is recovery, not a hidden rerun of the failed test.

The missing-destination case failed normally in 8.239s including app setup.
Its requested composite query allowance was only 2s: the original helper spent
additional time in initial/tab/sidebar waits, then started a fresh polling
deadline and queried again after that deadline. This is a demonstrated harness
budget defect, **not proof that it caused any historical 314-339s stall**.
Combined testing/runner time was 101.334s for 68.239s of reported tests:
33.095s of startup, diagnostic, restart, and teardown overhead. The bundle's
whole invocation (including build) was 124.018s.

The correction shares one monotonic deadline across initial lookup, sidebar
reveal, fallback gesture, and polling. It stops initiating remote operations
after that deadline, including final fallback and failure-description queries.
Diagnostics attach only locally held operation/timing/identifier strings.
Fake-clock regressions cover aggregate budget consumption, in-flight overrun,
and zero-budget behavior. The XCTest watchdog, not this polling logic, bounds
an operation that has already entered a blocking remote accessibility call.

The authenticated Operator Shell, Feature Visibility, Printer List, Parts
Inventory, Filament Coverage, Harvest, Scan Station, Shift Tasks (including
Grouped), Task Action Routing and Shift Tasks Failed Refresh suites
establish navigation readiness in setup before starting an action's existing
five-, eight- or ten-second budget. Readiness requires a rendered,
enabled tab/sidebar button and rejects the launch/navigation loading markers.
A positively observed collapsed-sidebar toggle authorizes the existing bounded
chrome reveal, but setup completes only after navigation buttons appear. Setup
never selects a destination. Launch, chrome reveal and readiness consume the
existing setup-time XCTest allowance; destination
resolution is capped by that same absolute deadline and cannot renew it. XCTest
also enforces any tighter allowance assigned in a test body. No XCTest
allowance or action timeout is increased, and unauthenticated/loading-scenario
suites do not opt into this precondition.

Login navigation explicitly dismisses an observed "Save Password?" prompt
(an alert, or on iPhone a sheet as described below) using "Not Now". The
password prompt can arrive after the sidebar opens; snapshot-only polling
otherwise cannot trigger XCTest's implicit interruption handler. The login-only
allowlist checks the public alert and sheet roots before taking a shell snapshot
or revealing its sidebar. Only an existing interruption is then snapshotted;
the query stays in the target application's public accessibility context.
An observed interruption takes precedence over navigation behind it, even when
the application's snapshot omits the interruption. Other suites do not perform
that extra query. The same original action deadline covers dismissal and
navigation. Only this named title/button pair is allowed. Login permits one
conditional repeat of this idempotent dismissal only if a new snapshot still
shows the same interruption identity and frame and its Not Now button remains
enabled and hittable. Disappearance, changed interruptions and expired budgets
never authorize another tap. Other suites
do not opt into that repeat. No credentials are saved, no physical command is
retried, and no product behavior changes.

On iOS 26.5 iPhone the system presents the same prompt as a `Sheet` titled
"Save Password?" in the app's own accessibility tree, not as an `Alert`; iPad
still presents an `Alert` (#3032). The login query therefore checks the
allowlisted title as an alert and then as a sheet, still in the target
application's context. A sheet blocks navigation
only when its title is allowlisted, so app action sheets and suites without an
allowlist resolve as before. Not-ready diagnostics list any alert or sheet
titles in the snapshot, and each dismissal prints a
`note: dismissed live navigation interruption` line.

### Compact lookup before sidebar observation (#4129)

On 2026-12-16 UTC two iPad first attempts spent the entire eight-second
destination budget checking a compact button before observing the shell.
Both used Xcode 26.6 (17F113), iOS 26.5 (23F77) and test source blob
`56531bd2ca2648b0d61bb73ec17deff7b74e0b61`.

- [Cold offline, shard 4](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49653965747/job/153120152753):
  `testReadOnlyShellMountsNoMutationAffordances` failed before the Farm tap.
  PID 30065 spent 10.8334s on `tab.farm` (06:46:32.489–06:46:43.323);
  the hierarchy included selected `sidebar.farm`.
  [First attempt: failed in 63.760s; focused retry: passed in 25.623s](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49653965747/artifacts/16971299801).
- [Operator, shard 1](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49708816087/job/153188457621):
  `testScanAndAccountAreAvailableOnEveryRoot` failed before the Queue tap.
  PID 40373 (runner 38854) spent 8.21262s on `tab.queue`
  (07:37:53.793–07:38:02.006); app logs showed `sidebar.queue`.
  [First attempt: failed in 26.008s; focused retry: passed in 31.956s](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49708816087/artifacts/16973024573).

`last operation=none` and `last snapshot: not observed` reflect the
untracked `.exists` preflight, not evidence of a missing sidebar. The
locator now uses the same bounded observation as readiness, including
Login's interruption policy, loading checks and positive reveal evidence.
It resolves stable IDs or compatible compact titles locally before building
the live query. No device assumption or second hit test is needed. This
removes the wrong-surface probe; it does not explain the remote latency or
guarantee a fast snapshot. A late snapshot is diagnostic only.

On the first correction head (`d53087339a4204630fda5350f6695e0005f2ad3c`),
the [iPhone catalog first attempt](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49749168107/job/153256130236)
regressed `testShellDestinationsAtLargestText`. After the real Queue and
Filament taps, about 32 snapshots from t33.30 to t43.19 reported only
`roots=["tab.queue", "tab.filament"]` until the 10.0267s deadline
([artifact](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49749168107/artifacts/16982350298)).
At accessibility sizes the custom `navigation.tabBar` scrolls horizontally
and centers the selected tab, so Farm sat beside the visible row. The
snapshot correctly withheld it. The old helper's raw `.exists` found it,
and XCTest then scrolled it into view during the tap
([control job; this method passed in 26.174s](https://github.com/OlyForge3D/PrintFarmer/actions/runs/49719764836/job/153160695064)).
The artifact has no hierarchy dump; this cause rests on the product layout,
the final roots and that control.

The lookup now scrolls only that custom bar's row, at most twice, toward an
enabled stable-ID tab that lies wholly beside it. A fresh in-budget snapshot
must then show the tab before the caller taps it. Hidden tabs never
authorize navigation, and disabled, title-only, off-row, loading and system
tab bar nodes never scroll. Compact diagnostics list `hidden=` nodes with
their frames.

Since #4435 the accessibility-size bar shows three fixed icon tabs and no
longer scrolls, so this reveal should not trigger. It remains as a bounded
guard for any custom bar row that hides a tab.

### Login and cold-offline readiness (#2829)

Navigation readiness has a 60-second child budget, bounded by the existing
absolute test deadline. This is separate from XCTest's watchdog: it prevents
repeated unready snapshots from consuming the general 600-second allowance,
but cannot cancel an in-flight synchronous XCUI call. Cold-offline shell tests
establish this readiness (including a positively observed sidebar reveal)
before starting the unchanged eight-second Attention destination lookup.

After a permitted alert or allowlisted-sheet dismissal, disappearance has a
three-second grace within that same navigation budget. Login's single
unchanged-interruption retry does not restart the grace. Unknown, changed,
non-hittable, and persistent interruptions fail closed with the last observation, dismissal count, and reason.
Late application snapshots are retained for diagnostics without authorizing
navigation or starting another query.

`LoginFlowUITests/testNavigationAdapterUsesLoginDismissalPolicy` runs the
base navigation adapter with the login suite's actual allowlist and retry
configuration, injecting only the remote XCUI boundary. It covers absent,
separate-root, application-only, late, unknown, non-hittable, persistent,
changed, and retry-success interruptions. Live login and cold-offline suites
still require separate approved iPhone and iPad evidence.

The skips investigated in #2829 were intentional iOS path-selection results,
not a broken matrix expansion. Shared API contract changes also select iOS
coverage. A green build alone is not proof that XCUI executed; check the
selected jobs and their retained test results.

### Launch-readiness heartbeat (#3013)

Two iPad CI failures stalled before the first shell observation. On PR #3011
shard 2, the first `app.snapshot()` returned
`XCTPerformOnMainRunLoop work timed out after 60.0s` after a normal launch. On
PR #3015 shard 3, `Launch` spent about 100s in `Terminate <previous pid>` and
then reported that the app did not have a process ID. Neither artifact can
tell a blocked app main thread from XCTest or simulator starvation. The
harness therefore makes the next occurrence fail fast and name its cause.

- **Heartbeat.** In UI-test mode only, `UITestMainThreadHeartbeat` publishes
  `pid << 42 | uptime-ms` as Darwin notification state
  (`com.olyforge3d.printfarmer.uitesting.main-heartbeat`) from a
  main-run-loop timer in `.common` mode. The timer first fires on the first
  run-loop turn and then every 0.5s; nothing is published before a callback.
  The runner reads the state with `notify_get_state`, which performs no
  accessibility query. Both processes share the host uptime clock.
- **Watchdog.** Armed in the first timer callback, before that callback
  publishes, so any beat the runner accepts is guarded. A background timer
  then aborts the app once the main run loop has not turned for 20s of
  contiguous one-second ticks. The test then fails in about 25-30s instead of
  waiting for the 60s snapshot timeout, and the crash keeps the blocked
  main-thread backtrace. A gap of more than 3s between ticks, which means the
  whole process was suspended, restarts the count.
- **Launch gate.** `waitForAuthenticatedShell` requires a beat from this
  launch that is at most 5s old before its first snapshot. Beats from the pid
  that was publishing before `app.launch()` never count, because a terminating
  instance can keep beating. It polls for at most 5s, bounded by the
  navigation budget, and otherwise fails with `App launch is not ready`.
- **Snapshot attribution.** A failed shell snapshot reports either that the app
  main run loop kept turning, or that it stopped at a stated offset from the
  snapshot start, so the app main thread was blocked or the app exited; the
  watchdog crash report, if any, separates the two. A live app is attributed
  to an XCTest automation stall only when the snapshot ran for more than 5s.
- **Launch attribution.** Issues that XCTest records inside `app.launch()` are
  annotated with the newest beat's pid and timing. A pid that beats after the
  launch began shows that an app main thread was running, and matches the
  `Terminate …:<pid>` line when the old instance survived termination. Silence
  longer than 5s attributes the stall to XCTest or the simulator. Only the
  `setUp()` launch is bracketed; relaunches inside a test body keep XCTest's
  unannotated failure.

### Synchronous setUp and tearDown (#3021)

Under Xcode 27, a failure recorded in `setUp()` with
`continueAfterFailure = false` makes XCTest run the tear-down sequence inside
the failing call, from a nested run loop on the main thread. When
`PrintFarmerUITestCase` used an async `@MainActor` setUp, that nested wait ran
inside the setUp job on the main queue. The async `@MainActor` tearDown could
never start, and the runner idled at 0% CPU until the invocation ceiling.
Xcode 26.6 kept executing after the failure, so CI did not show the hang.

The base class now uses **synchronous** `setUp()` and `tearDown()`:

- XCTest calls them on the main thread. They inherit its nonisolated
  signature, so the main-actor work runs inside `MainActor.assumeIsolated`,
  which traps if that ever changes.
- The async `setUp()` and `tearDown()` are `nonisolated override final` and
  only call `super`. A subclass that adds an async override fails to compile,
  so the deadlock cannot come back through a subclass. Subclasses override
  the synchronous methods, as `ShiftTasksFailedRefreshUITests` does.
- Failures are still recorded where they happen. The #3013 heartbeat gate,
  snapshot attribution and launch-window annotation are unchanged. On
  Xcode 27, a failing setUp stops the test before its body runs (the probes
  below). Xcode 26.6 was not available locally. With the earlier async setUp
  it ran the body after a setUp failure (#3015 shard 3), and whether it still
  does with synchronous setUp is unverified.

Deferring readiness failures to the test body was rejected. XCTest also
records failures inside `app.launch()`, which the harness cannot defer. A
deferred failure would also let setUp continue against an app that is not
ready, which defeats fail-fast.

Evidence on Xcode 27.0 (27A266a), iOS 26.5 (23F77), iPhone 17. The probes
were temporary and are not committed:

| Scenario | Before | After |
|---|---|---|
| Readiness assertion fails in setUp (zero navigation budget) | Failed at 3.56s, then hung after `Tear Down` until the 240s invocation ceiling (exit 124) | Failed at 1.99s; tearDown finished; test ended at 2.00s |
| App main thread blocked 45s from +2s (#3013 path) | Hang reported in #3021 | Failed at 23.07s with `app main thread was blocked or the app exited`; tearDown finished |
| `XCTFail` inside the launch window | n/a | Annotated with the heartbeat; tearDown finished at 0.05s |
| Failure in a test body | Tear-down completed | Tear-down completed |

Pass path: `HarvestUITests`, `LoginFlowUITests`,
`ShiftTasksFailedRefreshUITests` and `UIWaitBudgetTests` passed 69/69 on
iPhone 17. `JobDetailIPadNavigationUITests` passed 3/3 on iPad Pro 13-inch
(M5); the iPad `ShiftTasksFailedRefreshUITests` skip is the existing #2624
quarantine.

### Launch-time render livelock (#3035)

After #3013 made launch stalls fail fast, CI kept producing launch-class
failures on iOS 26.5: `kAXErrorCannotComplete` on the first shell snapshot,
`does not have a process ID`, `Lost connection to the application`, and the
20s heartbeat watchdog abort. About 9 of 86 iPad jobs and 1 of 86 iPhone jobs
failed this way between 2026-09-24 22:30Z and 2026-09-25 15:00Z.

**Mechanism.** On iOS 26, AttributeGraph builds the type layout descriptors it
uses to compare old and new attribute values **asynchronously** by default
(runtime switch `AG_ASYNC_LAYOUTS`):

- `TypeDescriptorCache::fetch` queues a missing layout on a low-priority
  (utility QoS) global queue, `drain_queue`, and returns no layout.
- Until the layout exists, comparisons report **not equal**.
- During `render`, SwiftUI's `NavigationSplitRepresentable` →
  `NavigationStackCoordinator.updateNavigationController` and
  `UIHostingController.sizingOptionsDidChange` re-invalidate the root
  `_UIHostingView`. That cycle converges only through value equality.
- While layouts are pending, every pass looks changed, so Core Animation
  re-lays out the root hosting view inside the **same**
  `CA::Transaction::commit`. The main thread never returns to the run loop.
- On a 3-vCPU CI runner already busy with XCTest, accessibility, SpringBoard
  and the simulator, the utility thread is starved. The spinning main thread,
  at user-interactive QoS, occupies a core itself, so the starvation sustains
  itself.

Apple does not document the switch. The reverse-engineered AttributeGraph
source at [jcmosc/Compute](https://github.com/jcmosc/Compute)
(`Sources/ComputeCxx/Comparison/LayoutDescriptor.cpp`) shows the fetch and
comparison behavior. The iOS 26.5 runtime's `AttributeGraph` binary contains
the `AG_ASYNC_LAYOUTS` string alongside `AG_PRINT_LAYOUTS` and
`AG_PREFETCH_LAYOUTS`.

**Evidence.**

- All four CI iPad crash reports (pids 31622, 32420, 38340 and 39981) show the
  main thread inside one CA commit → `_UIHostingView.layoutSubviews` →
  `ViewGraphRootValueUpdater.render`. They are sampled in different render
  phases: `GraphHost.flushTransactions`, `NavigationStackCoordinator.updateNavigationController`,
  `_wrappedProcessTraitChanges` recursion and `DisplayList.ViewUpdater.render`.
  In every report, a utility-QoS thread is still in
  `AG::TypeDescriptorCache::drain_queue` → `make_layout` →
  `swift_conformsToProtocol` 20s into the stall.
- A local A/B on iPad Pro 13-inch (M5), iOS 26.5 (23F77), Debug build, used a
  temporary probe that saturated the utility-QoS pool at launch while a
  background thread measured main-queue latency:

  | `AG_ASYNC_LAYOUTS` | 8s utility starvation | AttributeGraph cache hits |
  | --- | --- | --- |
  | default (on) | Main thread stalled 6.26s and 6.31s from the splash-to-shell transition until starvation ended; 10s starvation gave 8.28s | 2.56M and 2.78M in one run (a normal launch is about 2.5k) |
  | `0` | No stall; one 0.25s blip at process start | Layouts built synchronously |

- `sample` of the stalled local app put 1419 of 1419 samples in the same CA
  commit and render stack as CI. Temporary body-evaluation logs stayed at 3–4
  per view, so this is not an app-state or `onChange` storm. The loop is inside
  the SwiftUI↔UIKit bridge.

**Harness fix.** Every UI-test launch sets `AG_ASYNC_LAYOUTS=0`, so layouts
are built synchronously and comparisons never report a pending layout as
changed. In the local starvation A/B this removed the stall; CI shard results
on the fix PR are the field evidence. There are no retries, skips, timeout
changes or loosened assertions.

- `UITestLaunchEnvironment.values` holds the harness environment
  (`PFARM_UI_TESTING=1`, `AG_ASYNC_LAYOUTS=0`).
- `XCUIApplication.printFarmerUITest(arguments:)` builds every app, and
  `launchForPrintFarmerUITest()` is the only launch entry point. It fails the
  test rather than launching without the harness environment, and it opens
  the #3013 launch window only after that check passes. The base
  `setUp()` launch, the `PrinterDetailPanelsUITests` accessibility-text
  relaunch and both `LoginFlowUITests` preserve-state relaunches use it.
- `activateForPrintFarmerUITest()` is the only activation entry point, because
  `activate()` launches an app that is not running. It applies the same
  check, and fails rather than relaunching a terminated app outside the
  launch path. The `ContentUnavailableDynamicTypeUITests` background-and-return
  refresh uses it (#4331).
- `UIWaitBudgetTests` asserts the factory's environment and the guard's
  mismatch detection. It also scans every Swift source under
  `PrintFarmerUITests/` so that a raw `XCUIApplication()`, `.launch()` or
  `.activate()` fails CI. The scan is lexical: it strips comments and tolerates
  whitespace and line breaks, but it does not parse string literals. Other
  apps, such as SpringBoard, are built by bundle identifier and never
  launched, so they are out of scope.

**Why test-only.** The livelock needs the AttributeGraph queue to be starved
while the `NavigationSplitView` root mounts. Release builds on real devices
are far less exposed: there is no accessibility bundle-load storm, the
conformance scan is smaller and XCTest does not compete for cores. The switch
is undocumented, so the production app does not set it. Production exposure,
an Apple Feedback report and any app-side mitigation are tracked in
[#3067](https://github.com/OlyForge3D/PrintFarmer/issues/3067).

**Recognizing the signature.** In a watchdog crash report or a `sample`:

- the main thread is in one `CA::Transaction::commit` →
  `_UIHostingView.layoutSubviews` → `ViewGraphRootValueUpdater.render`, often
  under `NavigationSplitRepresentable` or `NavigationStackCoordinator`;
- another thread is in `AG::TypeDescriptorCache::drain_queue` or
  `TypeDescriptorCache::fetch` → `make_layout`.

That pair is the #3035 signature. If it appears, check whether the launch
carried `AG_ASYNC_LAYOUTS=0`. A launch without it is still exposed to this
cause. A signature that recurs with it present means the switch did not take
effect or the livelock has another trigger. A launch-class failure without the
signature has a different cause.

### After-correction evidence

`diagnostic-after-2573.xcresult` again records the deliberately stalled test
failing at **60.000s**. The missing-destination probe fails with the actual
identifier and a local attachment at **2.0038s helper elapsed / 4.078s total**,
without starting another helper query after expiry. The compact full-root
regression passes in 33.271s.

**Process-level timing is not 60s.** This second invocation subsequently logs
`Failure collecting diagnostics from simulator: Timed out after 600.0 seconds
while waiting for a response from the invoked process`. Total testing/runner
time is **731.991s**, versus 97.349s of reported test durations: 634.642s of
startup, diagnostics, restart, and teardown overhead. Whole invocation time
including build is 749.138s. Exit status remains 65. The independent collector
tail is owned by [#2583](https://github.com/OlyForge3D/PrintFarmer/issues/2583);
the 25-minute CI step ceiling remains a separate process backstop.

### Runner finalization policy (#2583)

The delayed activity is Xcode's `IDETestOperationsObserverDebug` **automatic
simulator diagnostic collection**, not another 600s test body. The prior
bundle's exported diagnostics contain `simctl_diagnostics`; the last test
finished at 09:06:29.123 and the collector timeout arrived at 09:16:29.411.
The retained evidence identifies that activity, not the particular descendant
inside the collector that failed to respond.

Xcode 26.6 `xcodebuild -help` documents `-collect-test-diagnostics never` as
disabling verbose failure diagnostics (such as sysdiagnose). It does **not**
disable assertions, test timeouts, XCTest activities, local attachments or
result bundles. There is no documented `xcodebuild` switch to shorten that
collector's internal 600s timeout. We use the supported `never` policy rather
than private defaults or running a second collector.

`mobile/scripts/run-tests.py` wraps the existing serial `xcodebuild test` or
`test-without-building` command in both local instructions and iOS PR CI:

- Automatic verbose simulator collection has a **zero budget** (`never`).
- After a live `testFinished` event, while no test is active, allow **120s**
  for finalization or starting the next test/runner. A new `testStarted`
  ends the current idle window; it does not constrain an active test body.
  Restarting xcodebuild between explicit retry attempts does not reset an
  already-open idle window. Test-suite/log chatter cannot extend the deadline.
- The 120s includes a **10s graceful interrupt/flush window**: interrupt
  xcodebuild at 110s and kill its invocation-owned process group at 120s if it
  has not exited. Shared simulator services are not swept. A runner timeout
  always returns **124**, even if interrupted Xcode reports success.
  Normally Xcode's original exit (including **65**) is preserved.
- A separate **1440s invocation ceiling** covers build, startup and missing
  events in both the unit and XCUI CI jobs. It includes the same flush window
  and leaves a minute before the 25-minute Actions step ceilings. The unit job
  previously used 840s/15 minutes; on the `xcode-27` runner, first launch on
  the downloaded iOS 26.5 runtime took ~8 minutes and tests ran ~2x slower, so
  that budget expired mid-suite (#3286).
  CI now runs on `xcode-27` with the preinstalled iOS 27.2 (24B8117) runtime
  and retains these ceilings unchanged; the measurements above describe the
  earlier downloaded-runtime runs.
  Local overrides are explicit `--invocation-timeout` and
  `--finalization-timeout` arguments before `--`, both greater than 10s.
- The runner forces enabled XCTest timeouts and serial execution; it rejects
  raw repetition/retry switches. Normal XCUI CI explicitly opts into the
  runner-managed one-failed-test-retry policy above; other invocations stay
  single-attempt by default. The shared plan's general 600s allowance and
  individual 60s watchdogs remain unchanged.

The supported `-resultStreamPath` output is retained as `.events.jsonl`.
Sibling `.timing.json` reports every test's original XCTest duration/status,
the whole invocation, non-test overhead, and the observed post-last-test tail.
XCTest-reported durations include setup/teardown inside each case; they are
**not a pure method-body profiler**. Non-test overhead includes build/startup,
runner restarts, collection and process teardown. Stream observation has
approximately 100ms polling resolution. A malformed/missing successful stream
fails visibly rather than implying measured success.

The wrapper never deletes artifacts. Normal failures retain complete `.xcresult`
bundles and text logs. An exceptional forced stop can leave a partial bundle;
raw logs, stream and timing JSON are still retained/uploaded with `if: always()`.
This does not promise Xcode can finish a valid bundle after a hard kill.
Each attempt's timing records `result_bundle_finalized` (whether `Info.plist`
exists) and prints a distinct `IOS_RUNNER` infrastructure line when a failed
attempt leaves no finalized bundle: xcodebuild can exit on its interrupt
without writing one (#4227). On Darwin, signalling a process group that holds
only zombies fails with `EPERM`; the runner treats that like `ESRCH`, so a
timed-out invocation still writes its timing report.

#### Host load and crash-report retention (#4248)

Timing JSON includes `host_load`: 1/5/15-minute load samples every 30s, plus
the CPU count. XCUI shards and the catalog job also run
`scripts/collect-ios-diagnostics.py` before and after their tests. The
`diagnostics/` artifact folder keeps `host-before.txt` / `host-after.txt`
(`uptime`, `sysctl`, `vm_stat`, `top`) and copies `PrintFarmer*` `.ips`,
`.crash` and `.hang` reports written meanwhile from the host's
`~/Library/Logs/DiagnosticReports`. Collection runs even when the job passes,
because a watchdog abort can pass on retry. It never fails the step.

The watchdog's abort message reports main-thread CPU time over the stalled
window and host load. Near 0% CPU means the main thread was blocked; near
100% means it was busy. A low share with load above the CPU count means it was
runnable but starved.

#### Post-boot host starvation (#4248, #4268)

The diagnostics above identified the cause of both the watchdog aborts
(#4248) and XCTest losing a relaunched app's process ID while its heartbeat
was alive (#4268). Hosted xcode-27 VMs start XCUI about 10 minutes after
boot. In run 50544686632 the first XCUI step began at load 327 (iPhone) and
512 (iPad) on 3 CPUs, with 0% idle, Spotlight (`mds`, `mds_stores`) stuck in
I/O, 97 GB read since boot, swap-outs, and the new simulator's first-boot
daemons running. Load peaked at 619 and decayed to about 12 within 15
minutes. Both failures fell in that window: in #4248 the aborts came 4 and 8
minutes into the first test step, and in #4268 the app's first heartbeat
arrived 185s into the launch.

Two harness changes keep tests out of the storm:

- `scripts/wait-for-host-quiescence.py --spotlight-only` turns off Spotlight
  indexing (`sudo -n mdutil -a -i off`) right after checkout, before the
  build writes DerivedData.
- `scripts/wait-for-host-quiescence.py` (without `--spotlight-only`, so it
  never changes indexing) runs after the build.
  It holds the first XCUI or catalog test until the one-minute load stays at
  or below 6 per CPU for two 15s samples, or 15 minutes pass. That leaves
  margin above the roughly 4 per CPU a settled host reaches, well below the
  100+ per CPU of the storm. The threshold is provisional: retune it from
  `diagnostics/quiescence.json`, which records every sample and the wait. The
  gate never fails the job. On timeout, or if load cannot be read, it warns
  and the tests run.

On this change's first catalog run (iPhone, run 50650484975) load was still
333 after the build with Spotlight off, so indexing is not the whole storm.
The gate held capture for 377s until load1 reached 12.6. Peak load during
capture then fell from 436 to 131, and test time from 2096s to 1915s.

Job ceilings grew by the full 18 minutes of the two new steps (XCUI 120 to
138 minutes, catalog 151 to 169 minutes), so existing slack is unchanged.

The watchdog keeps its 20s limit and defers a stall to 45s only when host load
explains it: load1 at least twice the CPU count, and a main thread that kept
at least a quarter of its fair share of the CPUs (CPUs / load1), and never
less than 0.3% of a CPU, but less than half a CPU. The share must hold both over
the whole stall and over the last 5 seconds, so a thread that burst early and
then blocked aborts at 20s. #4248 measured XCTest's own
accessibility traversal on the app's main thread running 100-800x slower than
elsewhere in the shard. At load 300-600 on 3 CPUs that is about 0.5-1% of a
CPU, its fair share. A blocked thread (deadlock or wait) accumulates almost no
CPU and still aborts at 20s, as does a thread holding half a CPU or more, or
any stall on a host below twice its CPU count. Under heavy load a busy main
thread cannot be told apart from a starved one, so it is deferred too. Every
stall still aborts by 45s, before XCTest's 60s snapshot timeout, with a
backtrace, and the abort text says when a stall was deferred. A starved
watchdog can itself tick late. A gap longer than 3s still counts toward the
stall when the main thread kept at least 0.3% of a CPU across it, whether or
not the stall was already deferred, so late ticks cannot push the 20s or 45s
abort past XCTest's timeout. The usual checks then run on that tick: if the
host recovered or the thread turned busy across the gap, the stall aborts
then. A gap with less main-thread CPU than that means the whole process was
suspended for at least part of it, and the stall restarts as before. The share
is averaged over the gap, so a long main-thread pass followed by a suspension
(the app backgrounded, or a debugger pausing it) can still be counted and
abort on resume. No UI test backgrounds the app or attaches a debugger to it,
and this mistake only ever aborts, so it cannot hide a hang.

#### Runner self-test shutdown scheduling

CI runs the Python subprocess contract suite before building Swift tests. In
PR #3533, the graceful-flush fixture exceeded its test-only 100ms shutdown window
and was killed instead of exiting 0. A controlled 200ms teardown reproduces
that failure without Xcode or a simulator.

The graceful-timeout and cancellation cases now exercise that delayed teardown
with a test-only 2s flush window, 2.5s finalization budget and 5s invocation
ceiling. They still require native exit 0, the exact flushed artifact, and
nonzero wrapper exits 124/143. The unresponsive-process/descendant test retains
its short hard-stop bound. Production 120s/10s/1440s budgets, XCTest settings,
pixel precision and reference images are unchanged.

#### Finalization validation

Validated runner code at `2edca220baaf6957df62dc3807bc3ffce833dc2e` after
fetching and integrating `origin/development`
(`d0330781cbb4d1cd28934b7494a83cdd90d0dd19`, already an ancestor).
Xcode 26.6 (17F113), iOS 26.5 (23F77), isolated iPhone 17:

| Measurement | Result |
| --- | --- |
| Deliberate stall | **60.000s**, genuine execution-allowance failure |
| Missing destination | **2.004s helper / 4.154s test**, both identifiers and `remaining=0.0s` retained |
| Compact shell / fake-clock budget regressions | **4 passed**, no skips |
| Whole invocation / reported tests | **116.349s / 99.238s** |
| Non-test overhead / observed post-last-test tail | **17.110s / 1.254s** |
| Native / wrapper exit | **65 / 65**, no forced termination or repeated tests |

`verified.xcresult` is readable and contains all six selected tests exactly
once. The missing-query log proceeds from the local `Bounded query diagnostic`
attachment to failure and teardown without another custom remote query.
The three fake-clock budget tests also pass, including the in-flight overrun
and zero-budget cases. No `Failure collecting diagnostics from simulator`
occurs. This proves the policy on the deliberate probes, not a resolution of
the historical app/query issues.

The focused standard-library suite
`python3 -m unittest discover -s scripts/tests -p 'test_run_tests.py' -v`
passes **17 tests**, including actual CI shell snippets, original exit-code
propagation through `tee`, active-body separation, graceful/hard finalization,
descendant cleanup, cancellation, malformed streams and artifact retention.
An initial real invocation caught duplicate Xcode flags before tests started;
that defect was corrected and regression-tested, not retried around.

Evidence is local under `mobile/build/issue-2583/`: `verified.log`,
`verified.xcresult`, `verified.events.jsonl`, `verified.timing.json`,
`verified-summary.json`, `verified-tests.json`, and `runner-tests-final.log`.
Preserve these before removing the worktree; they were not uploaded to GitHub.

### Synchronized-head adjacent validation

After committing, fetched and merged `origin/development` at
`0e4a41702302431623cdcb837b2f1a05781d59f0`, producing implementation-validation
head `e5959d0873879fb676ff01e440dff1bd159bfc67`. Both destinations were checked by
the merged shared resolver against iOS 26.5 build 23F77.

| Destination / bundle | Passed | Failed | Skipped | Evidence |
| --- | --- | --- | --- | --- |
| iPhone 17 / `final-iphone-2573.xcresult` | 13 | 0 | 0 | All ShiftTasks cases, original timeout selectors, adjacent account/Attention/root chrome, and all three budget regressions |
| iPad Pro 11-inch (M5) / `final-ipad-2573.xcresult` | 12 | 1 | 0 | Same original timeout/ShiftTasks and budget coverage, sidebar/root chrome; leading-edge gesture assertion fails |
| Unchanged development / `baseline-ipad-gesture-2573.xcresult` | 0 | 1 | 0 | Same leading-edge assertion reproduces without any branch helper changes |

The iPad is `014FF738-9D3B-4261-B00E-D7A1E5B16E33`. Its full SimpleShellChrome
case passed in **63.862s**, demonstrating why a blanket 60-second suite limit
would be incorrect. The isolated three cases retain their scoped 60s allowances.

The iPad failure is
`JobDetailIPadNavigationUITests/testIPadLeadingEdgeRevealKeepsVisibleSidebarOpen`,
line 45: `The leading-edge gesture must reveal the collapsed iPad sidebar`.
Changed source fails in 20.554s; a clean `git archive` export of the unchanged
development commit on the **same device/runtime** fails in 21.212s with the
same assertion. Show Sidebar was present, unlike #2576's startup-splash failure.
Gesture coordinates are unchanged. This separate baseline issue remains owned
and open in [#2582](https://github.com/OlyForge3D/PrintFarmer/issues/2582); the iPad
run is **not green**.

The first after-harness attempt had 9 passes and a new cold-compact enumeration
failure: waiting for a nonexistent iPad toggle consumed the entire shared
budget before rechecking the tab bar. The corrected helper reserves a short
toggle probe within the same deadline. This was fixed, not skipped.
The initial fake-clock class was accidentally nested and undiscovered; it was
moved to top level. Final `.xcresult` trees explicitly contain each case once,
with Passed and a positive execution duration on **both devices**:

- `UIWaitBudgetTests/testCompositeOperationsShareOneDeadline`
- `UIWaitBudgetTests/testInFlightOverrunDoesNotStartAnotherQueryOrDiagnostic`
- `UIWaitBudgetTests/testZeroBudgetNeverStartsRemoteWork`

Shared scheme/plan resolution, both test targets, enabled timeouts, and unchanged
general 600s allowance were also checked from the XML/JSON and with
`xcodebuild -showTestPlans`. No snapshot references, skips, assertions, or
service-retry behavior were relaxed.

The existing `ShiftTasksUITests` CI matrix invocations also select
`UIWaitBudgetTests`, so the new regression class is executed persistently on
both device families rather than merely compiled. No extra matrix jobs were
added. The actual workflow shell body was exercised with a stubbed `xcodebuild`
for ShiftTasks and OperatorShell: suite selection remains intact, only ShiftTasks
gets the budget selector, logs are retained, and exit codes 0 and 42 propagate
through `tee` unchanged.

Subsequent CI failures in #2619 exposed the opposite cold-layout problem:
missing compact-tab child queries spent the iPad budget before opening its
sidebar. Destination lookup and root enumeration check the compact tab-bar root
first, then the sidebar's own navigation bar, before querying either surface's
children under the same monotonic deadline. Fake-clock cases protect this order
from an absent-sidebar overrun and forbid further probes after a root overrun.
The matrix also selects the current `OperatorFeatureVisibilityUITests` rather
than the retired `AttentionDisabledFallbackUITests`; zero executed tests still
fail with exit 70. Runner regressions check matrix class names against source.
Filament XCUI assertions find the Overview panel by its identifier regardless of
accessibility element type, open its details disclosure and retain stable
printer/slot IDs; the disclosure label's identifier must not overwrite its
coverage rows, summary, Clear assignment or NFC action identifiers.

### Retained artifacts

Local artifacts live outside the worktree, in the Copilot session
`370ca864-1fd0-48e7-87da-c53c9d2938b4/files` under `~/.copilot/session-state/`.
Each named run retains both `.log` and `.xcresult`; this is local evidence, not
a claim that bundles were uploaded to GitHub:

- `before-recovery-2573`: unchanged-harness focused reproduction.
- `diagnostic-before-2573`: original composite helper and watchdog probes.
- `after-fixed-2573`: the disclosed 9-pass / 1-failure intermediate run.
- `diagnostic-after-2573`: corrected missing query, stall, and compact readiness.
- `final-iphone-2573`, `final-ipad-2573`: synchronized-head adjacent runs.
- `baseline-ipad-gesture-2573`: unchanged-source comparison.

Original SwiftPM/build-failure logs and JSON test trees are retained too.
CI publishes text logs alongside result bundles for future diagnosable failures.

### Scope exclusions

No product navigation, snapshot references, service/bootstrap behavior, or
mutation retry safeguards are changed. The separate
`testTabBarShowsFourOperatorDestinations` assertion belongs to #2571.
