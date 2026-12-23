# PrintFarmer

iOS app for managing 3D printer farms.

## About

PrintFarmer is a SwiftUI-based iOS application for monitoring and managing
multiple 3D printers across one or more registered PrintFarmer servers. Features
include printer status monitoring, filament/spool management, job queue viewing,
same-printer and same-priority queue reordering for users with `Queue.Write`,
server switching, and real-time updates via SignalR.

The Queue view model refreshes active printers concurrently every 15 seconds
while the screen is foregrounded, cancelling polling when it leaves the screen
or the app becomes inactive. Queue loading remains available if recent-failure
history cannot load. Partial queue counts respect server pagination metadata.
Active jobs with an assigned printer but a missing or whitespace-only printer
name display "Assigned to printer"; nonempty printer names remain unchanged.
Visual-acceptance fixture images are included only in Debug builds.

## Tech Stack

- **Language:** Swift
- **UI Framework:** SwiftUI
- **Minimum Target:** iOS 17+
- **Concurrency:** Swift Concurrency (async/await)
- **Architecture:** MVVM with repository pattern
- **Backend:** [PrintFarmer API](https://github.com/OlyForge3D) (ASP.NET Core)

## Requirements

- Xcode 27.2 on macOS 27.x for PR tests, live-sensor proofs and snapshots
- iOS 17+ deployment target

## Getting Started

1. Clone the repository:
   ```bash
   git clone https://github.com/OlyForge3D/PFarm-Ios.git
   cd PFarm-Ios
   ```

2. Open `PrintFarmer.xcodeproj` in Xcode.

3. Optional for development: set the `PRINTFARMER_API_URL` environment variable
   in your Xcode scheme to seed the initial server. For local PrintFarmer
   development, use `http://localhost:5245`.

4. Build and run on a simulator or device (iOS 17+).

## NFC spool tags

The app reads the physical NFC UID first and resolves it through the connected
PrintFarmer server and Spoolman. A linked spool opens directly. A tag linked to
a filament opens spool intake for that filament; an unlinked tag can be linked
to an existing spool or to a newly created spool after confirmation. A failed
UID lookup is surfaced as an error, not treated as an unknown tag.

OpenPrintTag writes use the `application/vnd.openprinttag` NDEF MIME record with
CBOR payload on NFC-V/ISO15693 tags. PrintFarmer verifies the written NDEF
message before registering the UID in Spoolman, so a link failure reports
partial success rather than claiming the tag was registered. The app preserves
legacy OpenSpool and prior PrintFarmer tag reads. ISO15693 UIDs use the
uppercase E0-first bytes returned by CoreNFC; UID identity is independent of
NDEF payload data.

## Testing

The iOS CI matrix selects shipping Login, three-tab shell, Scan,
printer/coverage and cached-Farm suites on both device families, with extra
regular-width Queue navigation on iPad. Retired Attention/Tasks grouping and Two-modes/promotion screens have
no shipping entry points, so their selectors (including Attention-only Dynamic
Type assertions) are intentionally removed rather than mapped to empty suites.
`scripts/tests/test_run_tests.py` checks every selected class/method against
Swift sources and rejects selected classes without real test methods.

Use **Xcode 27.2 (27B52)** and the standard **iOS 27.2** runtime
(`com.apple.CoreSimulator.SimRuntime.iOS-27-2`, build **24B8117**) for
authoritative snapshot and simulator test evidence. CI uses GitHub's `xcode-27`
runner, where that runtime is preinstalled; CI never downloads a runtime and
fails closed if it is missing. A same-named iPhone Duo runtime
(`iOS-27-2-iPhone19-4`, 24B91016s) is not approved.
Install iOS 27.2 (24B8117) in Xcode Settings > Components and create an available
iPhone simulator. The shared resolver requires Python 3, rejects beta/unapproved
builds even in fallbacks, and works without `GITHUB_ENV`. The app still targets
iOS 17.0.
Use macOS 27.x; the resolver rejects other hosts before simulator discovery.
For live-sensor tests, set `PRINTFARM_SENSOR_E2E_DEVELOPER_DIR` if your
Xcode bundle differs from `/Applications/Xcode_27.2.app/Contents/Developer`.
From the repository root:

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
  python3 scripts/run-tests.py -- test -scheme PrintFarmer \
    -destination "platform=iOS Simulator,id=$simulator_udid" \
    -only-testing:PrintFarmerTests/PrinterDetailControlsSnapshotTests \
    -only-testing:PrintFarmerTests/PrinterSensorsSnapshotTests \
    -parallel-testing-enabled NO \
    -resultBundlePath "$run_dir/Snapshots.xcresult" \
    2>&1 | tee "$run_dir/test.log"
)
```

### Local exploration on macOS 27

For a clearly marked exploratory run, use the same pinned toolchain but
pass `--local-exploratory-udid` instead of `--udid`. Install the runtime and an
available iPhone simulator in Xcode first. Set `DEVELOPER_DIR` to the installed
Xcode 27.2 bundle; the path below is an example and does not change the
system-wide Xcode selection.

```bash
cd mobile
(
  set -euo pipefail
  export DEVELOPER_DIR="/Applications/Xcode.app/Contents/Developer"
  mkdir -p build
  run_dir="$(mktemp -d "$PWD/build/local-exploratory.XXXXXX")"
  xcodebuild -version | tee "$run_dir/xcode.log"
  sw_vers -productVersion | tee "$run_dir/macos.log"
  git -C .. rev-parse HEAD | tee "$run_dir/commit.log"
  git -C .. status --porcelain > "$run_dir/worktree-status.log"
  simulator_udid="$(../scripts/ci/resolve-ios-simulator.sh --local-exploratory-udid 2>"$run_dir/destination.log")" ||
    { cat "$run_dir/destination.log" >&2; exit 1; }
  cat "$run_dir/destination.log"
  xcrun simctl list runtimes -j > "$run_dir/runtimes.json"
  xcrun simctl list devices available -j > "$run_dir/devices.json"
  python3 scripts/run-tests.py -- test -scheme PrintFarmer \
    -destination "platform=iOS Simulator,id=$simulator_udid" \
    -only-testing:PrintFarmerTests/ModelsTests \
    -parallel-testing-enabled NO \
    -resultBundlePath "$run_dir/LocalExploratory.xcresult" \
    2>&1 | tee "$run_dir/test.log"
)
```

The explicit resolver mode rejects CI and `GITHUB_ENV`; its results are
exploratory, not CI, release, or snapshot-acceptance evidence. Do not re-record
goldens from an exploratory run.

The shared test plan enables XCTest watchdogs. Isolated timeout investigations
use a 60-second allowance without capping longer adjacent tests; see the
[XCUI timeout policy and evidence ledger](docs/xcui-timeout-diagnosis.md).
The shared local/CI runner separately bounds post-test finalization/restart at
120s and disables automatic verbose simulator diagnostics. Preserve the
`.events.jsonl` and `.timing.json` siblings with each result bundle and log;
reported test duration is distinct from collection/teardown overhead.

Use `-only-testing:PrintFarmerTests` for all unit tests, or explicitly select
`PrintFarmerUITests/<Suite>` for XCUI. See [agent testing guidance](AGENTS.md#simulator-testing)
for iPad-host runs; each family needs separate unchanged-reference evidence.
To diagnose environmental drift, compare identical tests/reference blobs under
identical pinned Xcode/runtime/build, family, scale and locale; do not assume
every failure is environmental or conflate XCUI failures with image drift.
The [snapshot policy and complete inventory](PrintFarmerTests/Views/__Snapshots__/README.md)
retains no strict pixel goldens; the last one was removed with the unreachable
eject control (#4318).
Backend/loading/job-state and Tune sensor coverage uses focused assertions;
volatile component screenshots are labeled review-only attachments, not pixel
gates. Prefer state, command, accessibility and bounded-layout contracts over new
whole-screen references. Retained goldens still require strict precision, no
skips and separate approved iPhone/iPad evidence. The guide does not authorize
re-recording to hide runtime drift.

### Connected scan-code intake checks

The two `ScanStationUITests.testFnskuFirstScan…` scenarios can use production
intake/spool clients against an isolated loopback API. Pass
`TEST_RUNNER_PRINTFARMER_ALIAS_API_URL=http://127.0.0.1:<port>` and
`TEST_RUNNER_PRINTFARMER_ALIAS_API_TOKEN` through `xcodebuild` using the runner
above. Never use a production account or farm. This opt-in exists only in DEBUG
UI-test launches; the scanner and unrelated shell services remain fixtures.

Run each first-scan selector separately and reset the isolated fixture's
`X0022Z40I1` alias before **each** run. The preflight requires `NotRemembered`
and fails explicitly on stale fixtures or lookup errors. Seed filaments 41 and
42 with material `PLA`, vendor `Fixture Vendor`, and name `PLA explicitly chosen`
for the existing-filament scenario; the duplicate names exercise ID selection.
The test selects 42, relaunches the app and confirms another spool.
The new-filament scenario submits the form only in connected mode because the
standard demo spool service is intentionally read-only. Verify the API database
and distinct upstream spool IDs separately, and identify any fixture upstream
or unavailable physical camera in the evidence.

## Updating App Store screenshots (manual)

From the repository root, run:

```bash
cd mobile
python3 scripts/app-store-screenshots.py
```

Use Xcode 27.2 (27B52) on macOS 27.x, Python 3 and simulators on the approved
**iOS 27.2 (24B8117)** runtime:
**iPhone 17 Pro Max** (1320x2868) and **iPad Pro 13-inch (M5)** (2064x2752).
The `xcode-27` image does not preinstall an iPhone 17 Pro Max; create one with
that exact device type on the iOS 27.2 runtime.
The script captures Farm, printer Status, Queue, Filament, Scan, printer
Control (Tune) and the camera header once per device in dark mode with default
Dynamic Type, using DEBUG-only API fixtures. The camera still is a project-owned
Blender render (`DebugAssets.xcassets/AppStoreCameraFrame`); regenerate it with
`/Applications/Blender.app/Contents/MacOS/Blender -b -P scripts/render-app-store-camera-frame.py`.
Missing device classes are errors; images are never resized.
To use a dedicated simulator, set `APP_STORE_IPHONE_SIMULATOR` or
`APP_STORE_IPAD_SIMULATOR` to its exact name; it must start with the device name
above, and a name that does not match exactly one simulator fails rather than
falling back. Each screen is asserted free of "unknown" status text on the
settled frame that is captured. The status bar shows full signal and battery.
On iPad the script turns Stage Manager and windowed apps off (Full Screen Apps,
via `com.apple.springboard` `SBMedusaMultitaskingEnabled`/`SBChamoisWindowingEnabled`)
and reboots the simulator so no resize handle appears; that setting is left in place.

Review the fourteen PNGs under git-ignored `mobile/build/app-store/<run>/iPhone/`
and `iPad/`, then upload them by hand in **App Store Connect**. Logs and result
bundles stay beside the images. This is a local manual tool, not a release or
CI pipeline: its capture driver is excluded from the default test plan and
CI shards, and selected explicitly by the script's manual test plan.
The command restores simulator appearance/text size and clears its status-bar
override afterward; do not run other tests on those devices concurrently.

## Server Configuration

The app supports multiple registered PrintFarmer backend servers. Server
registrations are stored locally in UserDefaults on the device, and each server
keeps its own Keychain-stored credentials.

The printer detail **Open in web** link opens that printer's configured native
web interface (`frontendUrl`), not the PrintFarmer web app or backend API.
It is hidden when no valid HTTP(S) frontend URL is available.
Canonical printer detail responses include this sanitized native URL, with
credentials, query parameters and fragments removed.

### Direct Motion Controls

Home All/XY/Z, relative jogs and absolute positioning use ordinary direct
command endpoints. Controls remain gated by authorization, printer readiness,
backend capabilities and movement safety. Absolute positioning allows blank
axes to remain unchanged; current telemetry is used only to validate safety.
Jogging additionally requires the corresponding axis to be reported homed.
Unknown or unhomed axes stay disabled until a printer update reports homing;
the same check applies immediately before dispatch.
OctoPrint and PrusaLink currently provide no homing telemetry, so their jog
buttons remain disabled even after a Home request succeeds. Unknown homing
is not evidence that an axis is unhomed, and Home acceptance does not prove
homing. Accepted motor release clears cached homing until a subsequent printer
update supplies authoritative homing telemetry.

A successful response means the backend accepted the command, not that physical
motion completed. The in-flight request disables conflicting actions.
Canceling observation, closing a screen or disconnecting cannot recall a command.
After a timeout or uncertain outcome, inspect the printer before another action.
Commands are never automatically retried or replayed on reconnect.
Routine accepted commands are silent. Connection errors describe the failed
command request, rather than claiming the device has no internet; they remain
visible until dismissed or replaced by the next command.

Once loaded, the Control panel stays in place through printer connectivity
changes; offline commands remain disabled. The top "Server connected" banner
describes the app's connection to PrintFarmer, not an individual printer's
availability.

There are no motion journals, operation IDs, receipt polling, recovery panels
or admission-resubmission flows. Ordinary printer telemetry and safety refreshes
remain available; calibration still requires fresh safety evidence.

### Managing Servers

- On first launch, register a PrintFarmer server before signing in.
- After setup, open the **Account avatar** → **Manage Servers** to add, edit, or delete servers.
- The server editor normalizes URLs and rejects duplicates.
- Use **Check Connection** to verify reachability. The app checks `/health` and
  `/healthz`; network failures are shown in the editor and saved status appears
  in the server list.
- On iOS 27.2 and later, the Servers title stays inline while the list rows
  reflow for accessibility text sizes. This avoids the 35-point scroll shift
  observed when the navigation title changed modes during a live Dynamic Type
  round trip ([#4223](https://github.com/OlyForge3D/PrintFarmer/issues/4223)).

### Switching Servers

- On iPhone and iPad, open the **Account avatar** → **Manage Servers**.
- Switching servers rebuilds the app's API, authentication, and SignalR services
  for the newly active server.

### Navigation

The phone is for the farm floor; the web is the full console. iPhone has
exactly three tabs: **Farm · Queue · Filament**. Regular-width iPad presents
those same items in a `NavigationSplitView` sidebar, without Floor/Oversight
sections or a duplicate Fleet destination.

Compact tabs retain searches, filters and open details. A link or notification
closes Queue history, including a completed job's details, before presenting
its destination. During editing, including on a printer opened from History,
finish or dismiss the sheet first. Farm also closes History before returning
to the printer list. If you tap Farm or open a link during a spool assignment
(including NFC), navigation waits for the request to finish and for you to
acknowledge the result. A swipe already in progress cannot displace the
waiting link. Only the newest link is kept. A server change discards that
pending destination. If you leave Filament during an inventory NFC lookup,
the result waits for your return unless a newer scan or link replaces it.
A new inventory scan also replaces a spool link still loading or awaiting retry.

On iOS 27.2 and later, at accessibility text sizes in compact width, Farm search
uses an app-owned field above the Scan dock instead of the system floating
search bar. The system bar keeps intercepting taps at its keyboard-up position
after Return ([#4240](https://github.com/OlyForge3D/PrintFarmer/issues/4240)).
Return keeps the query, Clear empties it and keeps editing, and Cancel (or the
VoiceOver escape gesture) clears it and closes search. Dismissing the keyboard
with an empty query also closes search.
The workaround is `FarmInlineSearchWorkaround` in `PrinterListView.swift`. The
`FarmSearchTapUITests` canary turns it off with `--uitesting-native-farm-search`
and fails once iOS stops reproducing the dead band. When it fails, remove the
workaround ([#4255](https://github.com/OlyForge3D/PrintFarmer/issues/4255)).

Queue groups the active print, queued jobs and recent failures. For an eligible
failed job, **Retry** rechecks its current status and row version before
submitting the authenticated rerun; it is unavailable offline and in Demo mode.

Printer-detail Load and Unload stay disabled unless the selected backend
confirms command support. Moonraker currently returns unsupported responses for
these operations; simulator UI coverage does not validate physical printer or
NFC behavior.

A floating **Scan** button is available above the tab bar (or at the bottom of
the iPad detail column). It opens the existing barcode/QR and NFC flows for
printer and spool tags. Filament retains Add spool and continuous barcode
intake. The toolbar avatar opens **Account**, including **Settings**, **Manage
Servers**, notifications and offline activity.

**Add Spool** (including the manual form offered by Scan) requires choosing the
exact existing filament, or enabling **Create New Filament** and confirming its
name, material, color, density and diameter. A material/vendor resemblance is
not a product identity. New filament creation completes first; the returned ID
is used for the spool. Vendor selection uses an existing server vendor or None.
An identified physical spool still opens that spool instead of creating one.

Failed saves keep the form. A successfully created filament is reused if spool
authorization must be retried, and **Retry Link** reuses the already-created
spool. If a creation response is uncertain (including timeout/server failure),
Save stays disabled: check Filament inventory before starting again to avoid
duplicates. This mobile fix uses the existing filament/spool API and needs no
new server migration; it does not add remembered scan-code aliases.

Printed-parts inventory and harvest are web-only. The app does not show them
even when the server enables `printedPartsInventoryEnabled`. Part adjustments
and harvests that an earlier app version queued offline still sync and can be
reviewed from the offline queue.

Analytics, maintenance planning, reporting, locations and history belong on
the web. Retired analytical deep links open Farm; native attention
notifications still parse and apply Farm's **Needs attention** filter.
Server capabilities govern actions/data but do not remove the three tabs.

There is no shell preference or Two-modes upgrade promotion. Existing
`pf_navigation_established_shell*`, layout and promotion defaults are removed
once by `ServerRegistry`, without clearing server registrations or safety
preferences. Farm preserves the exact-owner read-only cached fleet and honest
last-confirmed timestamp when offline.

Farm's authorized offline snapshot is refreshed by the canonical Farm loader,
not by the live list's pull-to-refresh. Its displayed last-confirmed timestamp
is the stale bound; it must not be interpreted as the last live-list refresh.
The snapshot host and live list currently both fetch/subscribe on Farm
appearance. Moving between cached and live content can reset the active Farm
navigation stack. Consolidating that ownership without losing offline safety
is follow-on work in #3235.

### Printer Detail: Status / Control

Printer detail opens on **Status**. While printing or paused, it shows the
current model thumbnail. If a camera is also available, use **Show camera**
and **Show model** to switch. On compact screens with room at standard
text sizes, **Show model** sits in the camera header so the print actions
stay closer to the camera. At larger sizes it has its own row below the
image. Status keeps the camera ready while it is in
the foreground and remembers your selection when you visit another panel
during the same job. Without a usable thumbnail, Status falls back to the
camera; **Retry model preview** loads the thumbnail again without leaving
Status. The hotend and heated bed show measured and target
temperatures; missing, offline or unconfirmed readings are unavailable,
not zero. A printer configured without a heated bed omits the bed reading.
At accessibility text sizes the readings stack vertically.
Navigation remains Farm grid → pushed printer detail.

When you open a bed-clear notification or Ready link, PrintFarmer checks
the printer's current dispatch status. If a job is starting, printing or
paused, the app explains why you need to wait instead of asking you to
clear the bed. It sends no Ready command and does not retry automatically.
Open the link again after the job ends to review the latest status.

After **Mark Ready** from a bed-clear notification or ready link, **Status**
and **Queue** show when the printer has not yet confirmed the start. PrintFarmer
checks that job for up to a minute without sending another start. The server
reports the job's latest attempt, which may have been started by another
operator. If it fails or the outcome is uncertain, check the printer and queue
before trying again. On that same printer detail screen, **Start next job**
stays disabled from submission until fresh printer and queue data arrive,
including when you return from a child screen. PrintFarmer refreshes even
if the request fails, unless the connection has changed. Until fresh data
arrive, Queue does not claim there are no jobs. If the connection changed
or the refresh failed, **Retry** reads the latest state without sending
another command. Leaving printer detail stops the checks, not the print.

Both **Status** and **Control** remain visible, through the segmented selector
or a swipe, even offline or with setup controls disabled. Controls explains the
restriction (for example, the printer is offline or does not support an action).
Selection is retained when access changes; visibility does not grant permission.
The controls model, and with it the capability fetch, is built only when the
printer is online, except for offline Moonraker printers, whose capabilities are
always built so durable motion stays available (#2678). This construction gate
checks connectivity only. Live commands require a signed-in, active account
on the same ready server.

The full-width red **Emergency Stop** on Control requires confirmation and
stays available during unrelated commands. It reports the backend response
for the named printer. Even if accepted, check that the printer has stopped.
On Status, **Pause**, **Resume** and confirmed **Cancel** control a running
print even when the printer is Out of Service. Active job details offer
**Pause**, **Resume** and **Abort**. When you return or pull to refresh,
these controls wait for fresh job status. If the read fails or is interrupted,
pull down to refresh again. Abort remains available during a pending Pause or
Resume and requeues the job rather than cancelling it. If the status
check fails after acceptance, refresh before repeating Pause or Resume.
An interrupted refresh also keeps Start Print and Cancel disabled and
clears any open cancellation prompt until you can review the refreshed job.
Each command waits only for its own
response, so another pending request does not block cancellation. The app
sends these controls directly for signed-in users on visible printers,
without checking queue permissions or replaying a request. Acceptance
does not confirm physical completion. If the server accepts **Cancel** or
**Abort** while a Start request is still unsettled, the app warns that a
print may still start. Check the printer. If the result is unknown, check
the printer before retrying. Waiting-job cancellation sends the reviewed
revision in `If-Match` and `X-Queue-Only: true` so it cannot stop a print
that started after review.

Camera/live view, queue, history, maintenance, Mainsail, auto-dispatch,
failure detection, NFC and spool assignment utilities remain available
under their existing gates.

### Native control transport contract

The typed networking prerequisite for Essential controls is implemented in
`PrinterServiceProtocol` and `PrinterService`, together with safety corrections
to the existing Preheat and Home controls and a visible capability-read retry.
Controls includes absolute movement, motor release, guarded material controls
and an inline calibration review. Availability is limited by the safety
evidence described below. All paths below are relative to `/api/printers/{printerId}`.

Controls follows the owner-selected **Essential concept 1** (#2589/#2593):
paired measured/target readings above one **Heat** group, side-by-side target
inputs, **Set targets**, a compact PLA/PETG/ABS row and **Cool down**.
Blank inputs leave that heater unchanged; zero turns it off. One guarded
request applies entered targets only after every value passes validation.
**Move & home** combines directional XY, independent Z and compact home actions;
absolute movement is disclosed. Phone reads Heat / Move / Filament; iPad places
thermal/material work beside movement. Accessibility sizes stack without
discarding drafts. Runtime safety is real server evidence, never prototype data.
The recovered prototype is the visual target, including its divided temperature
surface, compact bordered controls, ruled motion rows, paired motor/calibration
entries and 1.1:1 iPad columns. The compact assignment shortcut reuses the existing
picker; **Details & safety** retains Clear/NFC, inventory details and safety reads.

| Native method | POST route | Request / response |
| --- | --- | --- |
| `setTemperatures` | `/temps` | Optional `hotend` / `bed` in Celsius; nil omitted, zero means off. Decodes `CommandResult` and throws on rejection. |
| `home`, `homeXY`, `homeZ` | `/home`, `/homexy`, `/homez` | No body. Only All, XY or Z; decodes `CommandResult` and throws on rejection. |
| `move` | `/move` | Single X/Y/Z delta in mm and `f` in mm/min; rejects an invalid axis. |
| `moveTo` | `/moveto` | Optional `x`, `y`, `z`, `f`; zero is a coordinate, nil omits it. Returns `CommandResult`. |
| `extrude` | `/extrude` | Signed `distanceMm` (-100...100, nonzero), `feedrateMmPerMinute` (1...6000); returns `CommandResult`. |
| `disableMotors` | `/disable-motors` | No body; returns `CommandResult`. |
| `loadFilament`, `changeFilament` | `/filament-load`, `/filament-change` | No body; returns `CommandResult`, unrelated to spool assignment. |
| `unloadFilament` | `/filament-unload` | Optional query `toolheadIndex`; detailed overload returns success/message/spoolId/material/residualWeightG. Printer-only overload preserves `CommandResult`. |
| `saveZOffset` | `/z-offset` | Required `offsetMm` (-5...5), `saveToFirmware`; quoted `If-Match` from `reviewedRowVersion`; returns `CommandResult`. |

Callers must check each operation's explicit server capability, current
server/printer identity, applicable opt-in and physical readiness.
Generic control flags and backend-name fallbacks do not enable commands.
Missing fields or a missing capability endpoint fail closed. This is command
availability, not evidence that hardware is absent. Capabilities are fetched
fresh; the former permanent UUID-only cache is removed. APIClient's registered
server generation fence rejects stale in-flight responses.
Homing visibility and dispatch use independent All/XY/Z evidence, not jogging
support. A failed capability read remains unknown and shows a read-only retry
affordance; it is not cached as permanent unsupported state.
Preheat stays hidden and refuses dispatch until hotend support is confirmed.
In **Control → Heat**, XX Large and XXX Large put **More** and **Cool down**
below the three materials. At accessibility sizes all five controls stack
at full width so material names and temperature pairs stay intact. Scroll
to reach the nozzle and bed editors above the pinned Emergency Stop.
**Cool down** is always offered and is idle-only: it is disabled while a job is
starting, printing or paused (Emergency stop covers stopping a print). Idle, it
calls `POST /heaters/off` when the backend reports `supportsHeaterShutdown`,
otherwise it sets 0/0 hotend/bed targets (matching the web app's fallback). Heat
targets and writable sensors are idle-only: the instrument panel's Heat segment
is disabled while a job is printing or paused, and **Tune** offers only Speed,
Flow and Z babystep — no heater targets, sensors or fans (#3540). Above babystep, Tune shows **Speed %** and
**Flow %** steppers (±5%, 1–200%) only when the backend reports
`supportsSpeedFactorControl` / `supportsFlowFactorControl`. They use the shared
`POST /api/printers/{id}/speed-factor` and `/flow-factor` API and stay pending
until live status confirms the new value. Unreported values show `--` and are
never treated as 100%. A 501 response means no command was sent. Heating presets omit an unconfirmed bed; unknown support never permits a
speculative command. Missing bed
support is described as unavailable control, not physically absent hardware.
Demo mode advertises no physical or persistence capabilities: its no-op commands
are not backend support evidence.

Control requests are never replayed automatically. Errors (including 409, 412,
428 and uncertain firmware-save 503) propagate through existing APIClient
semantics. A successful HTTP response must still contain a valid command result;
`success: false` is not physical success. Callers of result-returning methods
must inspect it. Neither acceptance nor inventory residual weight proves final
physical telemetry. After an offset save, refresh details for the next reviewed
rowVersion; never fetch a newer revision merely to retry an old confirmation.

`Printer` already exposes optional measured temperatures, targets, XYZ position
and `homedAxes`. `getDetails` now also projects optional `zOffsetMm`,
`lastZOffsetCalibrationAt`, `rowVersion` and nested `capabilities` with optional
catalog/configuration maxima (`maxBuildVolumeX/Y/Z`, `maxHotendTemp`,
`maxBedTemp`, `hasHeatedBed`). These values stay unknown when absent. Build
volume is not live firmware travel bounds or proof of a zero-based origin;
catalog heater maxima are not a material-specific safe extrusion temperature.
The control owner must not use a target as a measurement or invent limits from web defaults. UI feedrates
expressed in mm/s convert to mm/min once **before** calling the service.
Native presets remain PLA 200/60, PETG 240/80 and ABS 240/100.

The shared operation flags are `supportsRelativeMovement`,
`supportsAbsoluteMovement`, `supportsDisableMotors`, `supportsExtrusion`,
`supportsZOffset`, `supportsZOffsetFirmwareSave`, `supportsHoming`,
`supportsHomingXY`, `supportsHomingZ`, `supportsHotendTemperature`,
`supportsBedTemperature`, and `supportsFilamentLoad/Unload/Change`.
Native `supportsMovement` and `supportsTemperatureControl` are compatibility
aliases for relative movement and hotend targets. `supportedAxes` normalizes
the server's lowercase axes to native uppercase, without implying they are homed.

Current implementation evidence is deliberately narrower than legacy flags:

| Backend | Proven shared commands |
| --- | --- |
| Moonraker | All/XY/Z home, hotend/bed targets, bounded extrusion, motor release, database-only Z-offset. |
| OctoPrint | All/XY home, hotend/bed targets, database-only Z-offset; Z-only home requires matching derived/configured backend ports. |
| PrusaLink | All/XY home, database-only Z-offset; Z-only home and heater targets require matching derived/configured backend ports. |
| FlashForge | Database-only Z-offset; heater targets require matching derived/configured ports and an actual temperature-control client. |
| SDCP / unknown | Database-only Z-offset; no inferred physical-command support. |

These flags also require the concrete typed backend clients; permission and
runtime readiness remain separate. Moonraker now discovers absolute-movement
geometry and uses separate mode/move commands; safe dispatch still requires
verified clearance and fresh homing/frame telemetry. Other unsupported routes
remain disabled. Firmware Z-offset persistence is not proven by
`SET_GCODE_OFFSET` / `SAVE_CONFIG` or generic `M851` / `M500` transport.
Physical-filament macros are not enabled without installed per-printer macro
evidence. These prerequisites are recorded in #2597 / #2593; the typed native
methods do not invent support or silently issue substitute commands.

### Physical Material and Calibration Safety

Controls now shows separate **Extrude / Retract** and **Load / Unload / Change
filament** actions. These are physical printer requests, not Assign/Change
spool or Clear assignment. Existing NFC assignment remains unchanged.
Physical requests are printer-level: no MMU lane or tool is selected. A
successful response means the request was accepted; follow printer prompts
and verify completion yourself.

Extrusion offers signed 10/25/50/100 mm and 1/5/10 mm/s, converted once to the
API's mm/min. It becomes available when shared `verifiedSafety` discovery proves
a material-safe minimum and fresh `safetyTelemetry` proves the measured hotend
meets it. Load/Unload/Change require the same guard plus verified individual
operation support. A hot target, preset, assigned spool or catalog maximum cannot
override it. **Refresh safety checks** reads evidence without retrying a command.
Current Moonraker discovery proves installed macros but deliberately leaves the
material-safe minimum Unknown; those hardware exclusions remain visible.

**Review calibration** opens Introduction/Home/Position/Adjust/Review-Save/Done.
With verified support, geometry and clearance, the flow waits for fresh homing,
lifts before lateral positioning, and adjusts by 0.01/0.05/0.1 mm (negative is
closer) within verified bounds. Firmware save uses the explicitly reviewed
printer revision; conflicts and uncertain results never auto-retry or become Done.
No guessed center, zero offset, paper-test height or database-only calibration is
substituted. Current Moonraker clearance is Unknown and firmware persistence is
Unsupported, so its calibration remains disabled with explanations even though
the conditional native path is fully wired. Use the printer's supported procedure.

Cancel calibration stops the workflow, not an already-issued printer command.
Emergency Stop remains separate and confirmed. After interruption or an
uncertain response, inspect the original printer before another action.
See the [guarded controls design and availability matrix](docs/design/printer-controls-section.md#guarded-physical-material-and-calibration-2599).

### Printer Controls Access

Signed-in, active users can operate printers they can see without `queue:start`
or `farm_admin`. This covers live motion, homing, heaters, fans, motors,
speed, flow, sensors, transient Z adjustments and physical filament controls.
The Control page stays visible and keeps its selection when a printer is
offline or a command is unsupported. There is no separate "Advanced" screen.

Live Z adjustments do not save a setting. The calibration workflow that
writes to PrintFarmer and firmware still requires `queue:start` or `farm_admin`.
Losing that access cancels the review, not unrelated live controls. Queue
dispatch, spool assignment and other settings retain their existing checks.
Misuse may damage a printer or ruin a print.

### Post-Login Connection Check

After sign-in or session restoration, the app checks each enabled mobile backend
feature before opening the main interface. If one or more services are
unavailable, the app names them in an alert and lets you continue with cached
data and any services that remain available. Features disabled by the server's
`operatorFeatures` capability flags are omitted from navigation and views rather
than shown as unavailable placeholders. For up to 30 seconds, promptly completed
canonical checks hand their confirmed-live Attention feed, fleet filament
coverage, and printer list to the first tab activation, avoiding a duplicate
startup fetch and stale-cache banner. Attention's original lightweight readiness
request runs concurrently and solely determines availability; canonical warming
is best-effort and capped at one second. Tabs without a handoff perform their
normal fresh load.

### HTTPS Certificate Trust

Public servers require HTTPS with normal system certificate trust. Cleartext
HTTP remains available only for local-network addresses and names such as
`localhost` and `.local`.

For a private HTTPS server using a self-signed certificate, the app pauses the
first connection and asks you to verify its SHA-256 public-key fingerprint
before sending credentials. Compare the displayed value with one obtained
directly from the server:

```bash
openssl x509 -in cert.pem -pubkey -noout \
  | openssl pkey -pubin -outform der \
  | openssl dgst -sha256
```

The certificate must contain a subject alternative name matching the connected
host; certificates used with an IP address need that address as an IP SAN.
Confirmed pins are device-only. If a certificate key changes, the app blocks
the connection. After independently verifying an intentional replacement, open
**Settings** → **Manage Servers**, edit the server, and choose **Forget Trusted
Certificate** before reconnecting.

### Development URL Seeding

`PRINTFARMER_API_URL` is now a development seed/override for the server registry,
not the only server the app can use. Set it in the Xcode scheme when you want a
simulator or device run to start with a specific backend, such as the local .NET
API:

```bash
PRINTFARMER_API_URL=http://localhost:5245
```

Existing installs that saved a single legacy URL under `pf_server_url` migrate
that URL into the server registry on first launch and make it the initial active
server.

## TestFlight Betas

Distribution archives use hosted `xcode-27` with **Xcode 27.2 (27B52)** and
the **iOS 27+ device SDK**, addressing Apple's ITMS-90725 April 2027 upload
requirement. This is separate from simulator and catalog/render qualification:
it changes neither approved simulator versions nor snapshot baselines.
The app and Scan Widgets still support **iOS 17.0**.

Both TestFlight and canonical unsigned device archives fail if the selected
SDK or archived app/extension SDK metadata is missing, malformed or below 27.
The guard also checks the actual app/extension binaries' device-platform SDK.
To qualify a pushed branch **without signing, tagging or uploading**, use:

```bash
gh workflow run ios-pr-ci.yml --ref <branch>
```

Inspect the `ios-distribution-qualification` artifact for exact source SHA,
toolchain, archive log and app/extension SDK evidence. This unsigned check is
not signed-export or TestFlight acceptance evidence; see
[distribution qualification](../docs/CI.md#release-eligibility).

The iOS beta line is authoritative for TestFlight versions. Use
`ios/v1.0-beta.N` tags for beta releases; the `ios/` namespace prevents mobile
tags from triggering server container publication. The repo-root `VERSION` file
is not used to derive iOS beta marketing versions. Historical unscoped
`v1.0-beta.*` tags remain available, with matching `ios/v1.0-beta.*` aliases at
the same commits; future releases use only the namespaced form.

To cut an on-demand internal beta from GitHub Actions:

```bash
gh workflow run testflight-beta.yml -f environment=internal
```

The workflow creates and pushes the next `ios/v1.0-beta.N` tag from the latest
namespaced beta tag series unless `marketing_version` or `beta_number` inputs
are supplied.

The canonical tag-based method is:

```bash
git tag -a ios/v1.0-beta.<N> -m "PrintFarmer iOS beta ios/v1.0-beta.<N>"
git push origin ios/v1.0-beta.<N>
```

## License

The in-repository mobile client is licensed under the
[GNU Affero General Public License v3.0 only](../LICENSE)
(`AGPL-3.0-only`) beginning with PrintFarmer v0.2.3.

## Catalog visual and accessibility candidates

`ui-coverage/catalog.json` preserves all 37 iOS row IDs from the shared web
inventory. This is **not full state coverage**: 45 capture scenarios target 31
broad rows. The server-switcher and bin-scan rows have no adapter; the bin and
part scan-result scenarios are retained as retired blockers because the scanner
is spool-only since #3739. Printed Parts, part lookup, Selected Part and Harvest
are retired after their iOS removal in #4056. Other fixture, reachability and
state-inventory blockers remain explicit. New adapters are candidates,
not native execution evidence. A captured image and passing audit
do not promote an entire broad row to covered. See each row's `reason`.

The separate `ios-ui-coverage.yml` workflow runs only by
[manual dispatch](../docs/CI.md#ios-toolchain), not on PRs. Native visual evidence
for rendered PR changes still comes from local simulator captures when available.
The catalog runs on `xcode-27` with Xcode 27.2
(27B52), the iOS 27.2 (24B8117) render profile, the shared `--udid` resolver
policy, and the existing isolated UI-test bootstrap. It selects only
`PrintFarmerUITests/CatalogVisualAccessibilityUITests` and
`PrintFarmerUITests/CatalogRootVisualAccessibilityUITests`
in its own test plan, in separate bounded invocations on each device family.
The operator invocation also runs `PrintFarmerTests/UITestBootstrapTests`.
Each invocation retains its own result bundle and log; the reporter merges
distinct receipts and rejects duplicate scenario artifacts across exports.
An export failure cannot hide the other invocation's retained evidence.
The default plan skips all three capture classes; the App Store
plan still selects only the legacy class and receives seven unique store images.
It never contacts real printers or creates screenshot baselines. Captures use synthetic
fixtures, a fixed date, English and stable system chrome on separate iPhone/iPad
hosts. The base profile is portrait, dark appearance and normal Large text.
Explicit `scenarioProfileOverrides` add light, system-with-light-device,
largest accessibility text and landscape captures; they cannot override the
pinned toolchain, runtime or locale. Idle instrument and chamber-sensor captures
inspect synthetic controls without dispatching motion or temperature commands.
The existing App Store
capture selector remains available without the additional accessibility audit.
Root captures follow the production unauthenticated route gates for login,
all three onboarding pages, and the local-network explanation. They do not
sign in, request an OS permission, or change a real server.
The existing cold-offline bootstrap also exercises the cached read-only Farm
and its idle offline-write review destination, without replaying any write.
It keeps the last confirmed fleet fixed by disabling simulated updates in that
fixture. Ordinary Demo mode continues to advance print progress.
DEBUG-only `--uitesting` plus `--uitesting-catalog-root` fixtures hold the
production splash, backend-loading and snapshot-pending surfaces, or leave
the ephemeral server registry empty. A synthetic `.invalid` certificate
request renders the existing trust sheet and is cancelled, never accepted;
it bypasses TLS verification and does not create a certificate pin.
Parts and completed-history captures additionally require
`--uitesting-catalog-read-only` and exactly one parts/history selector under
the existing visual-acceptance and App Store test gates. Only those launches
replace the relevant services with fixed-date, no-network demo data; the
legacy seven-image capture remains unchanged. Harvest and adjustment forms
are inspected, never submitted. After capturing job detail, the collector
scrolls its containing sheet at most four times to reveal the harvest action;
the normal hittability check still fails if it cannot be reached.

Native candidates run XCTest's `.all` accessibility audit against settled
screens, collect **every** finding into the scenario receipt, then require the
original rendering to settle again before a confirming identical frame. The
restored frame may differ from the audited one only by compositor noise: at
most 3/255 per channel on at most 0.05% of pixels (`CatalogFrameComparison`).
Hosted iOS 27 simulators can settle a few levels apart after the audit's
Dynamic Type changes, for example in Liquid Glass chrome (#4166); any visible
text, layout or color change exceeds that tolerance and still fails
restoration. Only 8-bit sRGB frames are compared with tolerance; others must
match exactly. Receipts record `restoration` (`exact` or `withinNoise`), the
audited frame's `auditedSha256` and the measured difference.
Initial settling and post-audit restoration each have a 20-second budget and
require three consecutive identical comparisons; the audit runs once per
candidate, not repeatedly during its temporary Dynamic Type changes.
The animated launch-splash and backend-loading candidates use a separate
strict contract: the accessible spinner must remain visible and labeled, its
pixels must change both before and after the audit, and every pixel outside
the spinner element's exact bounds must match the initial frame byte-for-byte.
Only those spinner bounds are excluded from comparison; the accessibility
audit still records every finding and any finding still fails the candidate.
No other changing region is masked or treated as acceptable, and these
temporary captures do not create screenshot baselines.
Settling failures retain the pre-audit image (when available), final two
frames, accessibility tree and audit findings as diagnostics, not receipts.
They join the test's failure ledger so later scenes are still attempted;
the test fails in teardown and the reporter rejects the missing receipt.
The four held root states run as independent tests: an animated splash cannot
hide first-server, backend-loading or snapshot-activation results.
Findings are handled for reporting, not waived:
each test explicitly fails after collecting its implemented screens, and the
reporter also fails on any failed-audit receipt. This avoids stopping the
whole catalog at the first known defect. Separate navigation groups allow
remaining tests to run if one destination cannot be reached. An audit failure,
unsettled screen (retained as diagnostic frames/tree, not accepted evidence),
missing adapter receipt/image or wrong rendering profile fails the candidate
check. A successful audit is **not VoiceOver
interaction certification**. Dedicated appearance, largest-text and landscape
captures exercise selected axis states, not the full screen/state matrix,
system-dark variants, VoiceOver traversal or physical-keyboard behavior.

The check retains screenshots, hashed JSON receipts, host/Xcode/runtime/device
metadata, `.xcresult`, build/test logs and runner timing/events for three days.
The operator capture invocation has a 3300-second ceiling inside a 56-minute
step. It needs about 2330 seconds on a fast hosted runner, and every test ran
14-18% slower on slow runners, which overran the former 2700-second ceiling
(#4227). Root capture retains the default 1440-second invocation ceiling and
25-minute step. The 151-minute family job reserves at least 20 minutes
beyond the explicit setup/build/capture step budgets for checkout, simulator
startup, exports, reporting and artifact upload. Audit, settling and failure
rules are unchanged. If the operator bundle is never finalized (no
`Candidates.xcresult/Info.plist`), its blocked rows say so as an
infrastructure failure rather than a generic missing receipt. The artifact's
`diagnostics/` folder holds host load before and after capture and any
`PrintFarmer*` crash reports written meanwhile.
`report.json` separates blocked rows, partially exercised rows and native
scenarios with passed or failed audits. Valid temporary image/receipt pairs
with passing audits are `captured-audit-passed`, not visual-regression
certification. This new catalog has no committed PNG baselines or golden-approval
gate; screenshots are temporary evidence only. Existing unrelated screenshot
tests are unchanged. No branch-protection configuration is changed. A green
candidate check cannot establish readiness or completion of the full inventory.

On Windows, reporting contracts can be checked without pretending to run iOS:

```powershell
cd mobile
python -m unittest discover -s scripts/tests -p 'test_ui_coverage.py' -v
python scripts/report-ui-coverage.py --family iPhone --head <full-source-sha> `
  --blocked-reason "No approved macOS simulator available." --output build/report.json
```

Standard hosted runner compute is currently free for this public repository;
larger runners and artifact storage have different billing rules. See
[GitHub Actions billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions).
No billing setting is changed. Runner availability and pinned toolchain support
must be proven by the actual job, not inferred from a green skipped iOS test.

A receipt/image mismatch, inaccessible screen, missing state, or actual runner
failure falsifies a coverage claim. Operators and assistive-technology users
would bear the cost of false confidence; wrong hardware actions can be
irreversible. These tests use isolated synthetic state and do not certify
physical NFC, camera permissions, live printer behavior or operational safety.
