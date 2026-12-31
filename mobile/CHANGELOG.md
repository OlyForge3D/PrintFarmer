# Changelog

All notable changes to PrintFarmer iOS will be documented in this file.

## [Unreleased]

### Added

- **Remembered scan codes (#3754)** — Scanning a non-GTIN code such as an
  Amazon FNSKU sticker (e.g. `X0022Z40I1`) now opens barcode intake instead of
  dead-ending. The first scan lets you pick an existing filament or create a
  new one; PrintFarmer remembers the exact code for that filament and adds a
  spool. Later scans of the same code offer to add another spool of that
  filament. Remembered codes are stored in PrintFarmer, separately from the
  Spoolman GTIN mapping, and digit-only codes are never remembered.

### Removed

- **Unreachable Eject code (#4318)** — Removed the combined assignment-clear
  and physical-unload Eject operation and its button style. No screen ever
  showed them; Clear assignment and the physical Unload filament control are
  unchanged.

### Fixed

- **Tab bar at accessibility sizes (#4435)** — At accessibility text sizes
  (AX1 and larger) the iPhone tab bar shows Farm, Queue and Filament as icons,
  each a third of the bar, so all three stay on screen instead of scrolling and
  cutting off Filament. The selected tab has an outlined highlight, and a long
  press shows the tab's name in the Large Content Viewer. VoiceOver still reads
  each tab's name. Smaller text sizes are unchanged.

- **Farm card ETA while loading (#4435)** — A printing Farm card now says
  "Loading ETA…" until its first status arrives, instead of "ETA unavailable".
  "ETA unavailable" is now shown only when PrintFarmer can't get an estimate. A
  card that scrolls well out of view also drops its old ETA, so it never shows
  an out-of-date time when you scroll back to it.

- **Filament filter row (#4418)** — On an iPhone held upright, the Filament
  filter row now shows one material chip (PLA), so More fits on screen at the
  default text size instead of being cut off at the edge. PETG moves into More
  with the other materials. iPhone landscape and full-width iPad keep both the
  PLA and PETG chips.

- **Filament More filter (#4257)** — At accessibility text sizes (AX1 and
  larger), More opens a scrolling list instead of a menu, so every extra
  material and No NFC can be reached in portrait, in landscape and on iPad.
  Rows toggle in place and say in text when they're selected, No NFC sits in
  its own group, and Done stays pinned at the bottom. The list is a sheet on
  iPhone (full screen in landscape) and a popover on iPad. Text sizes up to
  XXXL keep the menu.

- **QR scanner unavailable message (#3729)** — On devices without barcode
  scanning, the "Scanner Unavailable" message now follows every text size,
  keeps its camera icon at the largest sizes and scrolls instead of being cut
  off.

- **Job History Done (#4166)** — Done now stays in one place at the top of
  Job History at every text size, with its full 44-point target. It used to
  sit in the navigation bar at standard text sizes and move to a row above
  the list at accessibility sizes.

- **Scan and server editor (#4160)** — Done in Scan and Cancel in the server
  editor sit on their own opaque, outlined adaptive background with a
  44-point target, so they stay readable in the navigation bar in light and
  dark mode.

- **Certificate Trust (#4224)** — The warning heading uses higher-contrast
  text on iOS 27 and keeps its amber warning icon.

- **iOS 27 contrast (#4224, #4251, #4218)** — Scan, Barcode Intake, Offline
  Queue and Certificate Trust keep an inline title when text size changes, so their
  content no longer shifts under the navigation bar. Certificate Trust's
  optional warning text uses higher-contrast text on iOS 27. Done, Skip,
  Cancel, Retry as New and Create spool in the scan result, barcode mapping,
  NFC link and Review & Retry sheets sit on the same opaque, outlined
  background as Scan Done, in light and dark mode; their labels stop growing
  at accessibility sizes and show in the Large Content Viewer. Disabled
  labels are dimmed. Retry as New can no longer queue a reviewed write twice
  on a double tap.

- **Accessibility text sizes (#4165, #4256)** — At the largest text sizes,
  the empty and error states in Farm, Queue, job detail, printer detail,
  notifications, inventory, the spool picker, the QR scanner and
  Unrecognized Code scroll instead of clipping.
  Remember Code shows Skip as a full-width button at the top of the sheet.
  Unrecognized Code puts Add Spool under the title and keeps one
  full-width Done pinned at the bottom while the explanation scrolls.
  Remember Code's section headers use darker text in light mode, inventory
  filter chips say whether they are selected, and Filament's More menu
  lists its extra materials without a Material heading so each stays
  addressable on iOS 27.2.

- **Job Detail (#4138)** — Printing shows one Abort button beside Pause,
  without a second full-width Abort below the row.

- **Retained tabs (#4089)** — Late swipes no longer discard a link waiting
  for assignment acknowledgement. Job controls wait for refreshed status
  on return, and Filament holds offscreen NFC results until visible.
  After Pause, Resume or Abort, Abort stays disabled until the job's status
  refreshes. Links opened while Scan is showing wait until you close it,
  even when Scan reopens for a queued request, and a scan that finishes
  after a newer link no longer replaces it.

- **Demo print progress (#4116)** — Farm and printer details now show the
  advancing demo percentage instead of dropping to 1% or 0% on the first update.

- **Active print controls (#4065)** — An unrelated request no longer blocks
  cancellation. Printer and job details distinguish backend acceptance,
  rejection and unknown outcomes without replaying commands. Emergency Stop
  reports the named printer's response. Abort feedback no longer describes
  requeueing a job as cancellation. Accepted Cancel and Abort requests warn
  when a print may still start.

- **Delayed Ready links (#4119)** — If the server reports a job starting,
  printing or paused, the app now asks you to wait instead of offering
  to mark the printer ready.

- **Mark Ready (#3945)** — Status and Queue now follow a pending start for
  up to a minute. They show the job's latest failure or explain when the
  outcome is uncertain. Start next job waits for fresh printer and queue
  data. Retrying a failed refresh never resends the start.

- **Live printer controls (#4068)** — Active users signed in to the same
  server can use supported live controls on visible printers without
  `queue:start` or administrator access. Saving Z-offset calibration and
  starting queued jobs still require their existing permissions.

- **Text size and visibility (#4075, #4076, #4077)** — Printer controls
  and account screens respond to text-size changes without relaunching.
  Heat presets stack at accessibility sizes to keep material names and
  temperature pairs together.
  On iPhone, the camera header, queue and spool rows use less vertical
  space at standard text sizes. On iPad, the queued count and Settings
  caption use larger type. Offline Farm cards now keep their last confirmed
  values until the live fleet loads.

- **Unknown scan filament selection (#3783)** — Choose an existing filament
  through alphabetically sorted material, matching vendor, and matching
  filament name, rather than a flat list. Changing an earlier selection clears
  later selections; the exact filament ID is retained.

- **Scan / Add Spool saving (#3768)** — Choose an exact existing filament or
  create one from confirmed required data before saving a spool. Save no longer
  sends a missing filament ID or silently picks the first material/vendor match.
  Successful creation IDs survive retry; uncertain writes require checking
  inventory rather than blindly creating duplicates.

- **Live queue and camera updates (#3684)** — Reordering the queue no longer
  breaks live queue updates: `jobqueueupdate` now decodes the reorder payload
  (`queuedAtUtc` timestamps, null `printerId` for unassigned jobs) as well as
  the legacy shape. The queue list also refreshes on `queueevent`, and printer
  detail reloads camera metadata on `camerasupdated` for that printer.
  Undecodable queue events still trigger a refresh instead of being dropped.

- **Disabled Scan spool pill (#3561, N3552-02)** — A disabled "Scan spool" pill
  now uses the same dimmed, striped disabled chrome as other printer controls,
  with its label still readable and without adding lockout text.

- **Filament Dynamic Type (#3535, #3536)** — Remaining amount and job demand
  stack without a separator when space is limited. Spool names scale through
  accessibility text sizes, with the reel above the text and actions below it
  so names and controls do not compete for horizontal space.

- **Filament loading flash (#3565)** — Opening the Filament tab no longer
  briefly reports unknown spool amounts before the inventory lookup finishes.
  Completed missing-data and lookup-failure states remain visible.

- **Stable control panel (#3565)** — Loaded controls no longer disappear and
  reappear on printer offline/online updates; offline commands stay disabled.
  Homing and readiness changes update buttons immediately rather than waiting
  for another refresh. The global banner now says "Server connected", and the
  redundant offline safety-switch footer is removed.

- **Native printer web link (#3565)** — "Open in web" opens the printer's
  configured frontend URL rather than PrintFarmer's printer page. The link is
  hidden if there is no valid HTTP(S) frontend address. Canonical detail
  responses preserve the sanitized URL without credentials, queries or fragments.

- **Request-scoped connection errors (#3565)** — A failed control request no
  longer claims "No internet connection" while the server banner is Connected.
  Failures retain a short check-before-retry instruction and an accessible
  close icon instead of the visible "Dismiss" label.

- **Jog homing gate (#3565)** — Jog buttons enable only for supported axes
  reported homed. Unknown or unhomed axes stay disabled without lockout text;
  the same rule is checked again before dispatch. OctoPrint and PrusaLink
  lack homing telemetry, so Home acceptance cannot enable their jog buttons.
  VoiceOver distinguishes unknown homing from explicitly unhomed axes.
  Accepted motor release invalidates cached homing until subsequent telemetry.

### Removed

- **Printed parts (#714)** — The iOS app no longer shows printed-parts
  inventory, even when the server enables `printedPartsInventoryEnabled`. The
  Filament **⋯ › Printed parts** menu item, the parts list and lookup, the
  selected part details and stock-adjustment sheet, Job detail's **Harvest to
  Inventory** action and harvested date, and the shift-task harvest handoff are
  gone. Harvest-ready shift tasks still offer complete, skip and dismiss.
  Printed-parts inventory stays available on the web. Part adjustments and
  harvests already waiting in the offline queue from an earlier version still
  sync, and they can still be reviewed, retried or discarded.

- **Remaining control acceptance disclaimers (#3565)** — Sensor targets,
  extrusion, filament operations, motor release, firmware saves and Z-offset
  adjustments without readback are now silent on success, like other controls.
  Actual errors and interrupted-request warnings remain visible.

- **Leftover lockout text (#3548, #3542)** — Printer detail, the Control tab
  (Move, Heat, Tune) and the filament section no longer render lockout banners,
  blocked-reason captions, tap-to-reveal hints or errors such as "Controls are
  locked while a print is active." or "Another printer operation is in
  progress." Gated controls stay hidden or disabled exactly as before and keep a
  short VoiceOver hint; blocked taps are refused silently. The dead
  `PrinterControlsSection` and `PrinterSetupControlsContent` views were deleted.

- **Tune trimmed to Speed, Flow and babystep (#3540)** — The Control › Tune
  segment no longer shows hotend/bed target steppers or writable sensor rows
  while printing, even when the backend supports temperature control during a
  print. Writable sensors and heater targets remain on Heat while idle.

- **Printer detail clutter (#3496)** — Removed the visible "Speed/Flow can be
  tuned only while printing or paused." lines under the disabled Tune
  steppers (VoiceOver hints keep the reason), the Filament tab's
  "Assignment does not verify physical loading." and unsupported
  filament-command captions, the Filament tab's **Coverage details**
  disclosure, and the four page-indicator dots under the
  Status/Control/Filament/Queue picker. The X/Y/Z position readout now
  appears only on the Move panel, and is hidden when the printer does not
  report any position (unhomed or unknown axes read "—"). Control commands on
  Move, Heat and Tune are now silent on success: the "Command pending" label and the
  "Matching telemetry received…" / "Command accepted…" / "Request
  accepted…" notices are gone, and only actionable failures or unknown
  outcomes are shown; the tapped control shows a spinner and a VoiceOver
  "Pending" value instead, and the "Stop waiting for command" button is
  gone. The Control › Tune segment is disabled (VoiceOver hint
  "Available while printing") unless the printer is printing or paused (not
  starting), and falls back to Move when a print ends; writable sensor
  controls moved to Heat so they stay reachable while idle. Tune shows only
  Speed, Flow and Z babystep (#3540), and Heat/Move no longer show
  "Unavailable while printing" text. The
  iPad jog pad is capped at 480 pt and centred. The camera card now puts the
  "Camera" title and rotate/refresh buttons in a header row above
  full-width, aspect-preserving media whose height is capped relative to the
  screen (including quarter-turn rotation and the MJPEG livestream). The card
  is titled "Print preview" when it shows the sliced-model preview, and
  collapses to a one-line "No camera available" header when there is no
  media. The Layer cell is omitted when the printer reports no layers, the
  state chip reads "Idle" for ready printers, and the Filament tab states the
  remaining weight once with a full-width meter. Idle printers that still report the
  last file name (Moonraker) now show "No active print" instead of a stale
  job heading with "Layer --". Follow-up polish: the Move/Heat/Tune picker,
  steppers and Filament Load/Unload stack vertically at accessibility text
  sizes; the X/Y/Z readout and jog-distance selector share the jog pad's width;
  Control content clears the emergency-stop bar; the "Not homed" sentence and
  SNAPSHOT/LIVE badges are gone; every camera mode keeps "Camera" with
  Rotate and Refresh in the header (the live/snapshot toggle sits on the
  media), MJPEG streams size to the stream's own aspect with a loading
  placeholder; Status uses the same page background as Control with "No active
  print" in a card; a disconnected Control tab shows "Reconnect to control"
  with a Reconnect button; filament shortfall reads "84 g / needs 140 g"; and
  the Queue tab drops "Reorder in the Queue tab." Leaving the detail screen
  clears a stuck pending command, and a starting printer shows a "Starting…"
  label. Final alignment pass: Raise/Lower nozzle labels stay centred after a
  command, the Queue tab uses the navy page background, "No active print"
  aligns with the Camera card, every Tune stepper shares one value-column width
  and spans the full row, and the Filament shortfall warning replaces the
  remaining-weight line while Swap/Scan spool stack at equal height.
- **Advanced Printer Controls opt-in and legacy screen** — Removed the
  unreachable Advanced printer controls screen and its navigation destination,
  the per-server **Settings → Printer Safety → Advanced printer controls**
  toggle, and the onboarding prompt that offered it. The Control tab stays
  visible; its controls are blocked with a reason when the printer is offline
  or lacks control support. Stored opt-in values from older installs are ignored.
- **APNs registration from the v1 mobile client** — Removed remote-notification
  registration callbacks, device-token persistence/upload, the in-app push
  toggle, APNs entitlement/build setting, and unreachable actionable
  `JOB_ATTENTION` category/deep-link handling. SignalR remains available for
  live in-app updates; v1 system notifications are limited to the on-device
  `PendingReady` bed-clear reminder.
- Remove tracked manual-motion receipts, operation polling, journals, SignalR
  listeners and recovery/admission UI. Home, jog and absolute positioning use
  ordinary direct commands with capability, authorization and safety checks.
  Success means command accepted, not physical completion; uncertain outcomes
  require checking the printer and are never automatically replayed (#2713).

### Fixed

- **Printer detail no longer blocks on offline printers** — Opening a printer
  from the farm list renders its last-known details immediately instead of a
  multi-second "Loading printer…" spinner. The canonical printer, status and
  job details then fill in progressively in the background, and a failed
  background refresh keeps the shown content. Camera metadata and snapshot
  fetches are skipped while the printer is offline and resume once it reports
  online. The full-screen spinner appears only when no cached printer is
  available. While only cached details are shown, printer controls, filament
  actions and Start Next Job stay disabled until the server confirms the
  printer, except Emergency Stop. NFC "ready" and guided spool-swap deep links
  opened during that window wait and run once the printer is confirmed,
  including after a failed first load succeeds on Retry. A
  connectivity-only live update during a refresh no longer lets the cached
  printer state override the server's current state.
  A failed refresh shows a compact "Showing last known status" note with
  Retry. Switching servers never leaves the previous server's printer on
  screen, and a printer that comes online during a refresh keeps its live
  status and loads its camera. NFC "ready" deep links now show the Mark
  Printer Ready confirmation from the printer page; previously the request
  was dropped. A refresh that restarts mid-load no longer lets an older live
  state override the newer server state (#3507).

- Stop the offline farm snapshot from silently keeping an older fleet after the
  device clock steps backward or two writes land in the same millisecond. Farm
  snapshot writes now use the same launch-scoped logical order as the feature
  caches, and refused dashboard commits are logged (#3074).
- Stop the Attention and filament-coverage offline caches from silently
  keeping an older snapshot when two refreshes land in the same millisecond or
  the device clock steps backward. Cache writes are now ordered by a
  launch-scoped logical sequence instead of the wall clock, and refused writes
  are logged (#3007).
- Keep full Overview/Controls titles readable at accessibility sizes using
  stacked choices when needed; bound scrolling identity metadata so the page
  retains usable space beneath the shared header.
- Use a compact Go action beside the heater targets, stacking for accessibility
  text. Match extrusion length/rate selector heights to the temperature inputs.
- Remove Heat's redundant header caption; current/target hotend and bed
  temperatures remain in the reading strip above it.
- Keep unsupported Controls actions visible and disabled instead of hiding
  them or rearranging Heat, Move & home, and Filament tools.
- Remove the obsolete Details & safety entry points from material and Z-offset
  calibration controls while retaining their operational controls and active
  workflow warnings.
- Replace the Controls page's Home All/XY/Z text row with accessible house
  glyphs in the web UI movement arrangement, including centered XY homing and
  Z homing between Z+ and Z-. Preserve independent capability gating.
- Keep printer identity above both Overview and Controls instead of hiding it
  when Controls is selected. Restore Essential's compact leading-aligned iPad
  selector and native minimum hit height; retain maintenance, failure-detection
  and homing information without the old bordered identity card.

### Added

- **Speed and Flow steppers in Tune** — Control → Tune shows Speed % and
  Flow % steppers (±5%) above babystep while a job is printing or paused
  (#3476). Rows appear only when the backend reports
  `supportsSpeedFactorControl` / `supportsFlowFactorControl`; missing or false
  capabilities hide them. Each step posts `{"percent":N}` (1–200%) to
  `/api/printers/{id}/speed-factor` or `/flow-factor` and stays pending until
  live status reports the new value. Unreported readback shows `--` (VoiceOver
  "not reported") and is never assumed to be 100%. 501 explains that no command
  was sent; 503 warns that the outcome may be unknown. Nothing is retried
  automatically.

- **Essential Controls alignment** — Restore owner-selected concept 1: one
  Heat group with paired inputs and Set targets, compact presets and Cool down,
  grouped directional Move & home, and compact Filament tools. Paired readings
  stay above Heat; iPad separates thermal/material and motion work. Preserve
  atomic validation, omitted/zero targets, lifecycle locks, native accessibility
  and genuine safety evidence rather than illustrative prototype readiness.
  Match the original CSS geometry and typography hierarchy: divided temperature
  strip, bordered controls, ruled motion rows, paired motor/calibration entries,
  and 1.1:1 iPad columns. Compact assignment delegates to the existing host;
  compact assignment retains Clear/NFC and truthful inventory information.

- **Guarded native material controls** — Separate physical filament requests
  from spool assignment and preserve NFC. Add signed extrusion choices,
  explicit unavailable reasons and an interruptible inline calibration review.
  Integrate shared verified-safety v1 discovery and timestamped telemetry for
  conditional extrusion, physical filament operations and the full calibration
  flow. Missing temperature, geometry, macro or firmware-persistence evidence
  still fails closed. Reviews are one-use, movement respects verified frames and
  clearance, and interrupted/uncertain work never becomes fake completion.

- **Typed Essential control transport** — Added absolute XYZ movement, signed
  extrusion/retraction, motor release and reviewed-revision Z-offset requests,
  plus detailed filament-unload inventory responses and calibration read data.
  New-operation UI is delivered separately. Existing controls now gate Home
  All/XY/Z independently, show a read-only Retry after capability-read failures,
  and hide/block Preheat and Cool Down without confirmed support. Cool Down
  omits an unconfirmed bed rather than sending speculative zero targets.
  Demo controls no longer advertise support based on no-op command methods.

- **Adaptive compact navigation** — iPhone operators can use a focused Simple
  shell (Attention · Farm · Inventory · Oversight) or a Floor/Oversight
  two-mode shell (Floor: Attention · Farm · Tasks · Inventory; Oversight:
  Overview · Fleet · Jobs · Upkeep · Reports), with stable destination
  identities, per-server preference persistence, and a real farm-wide
  Filament Coverage report. The shell is derived from `GET /api/system/farm-shape`
  (accounts, bays, printers) and the resolved `shiftPlanEnabled` capability —
  `shiftPlanEnabled` acts only as a negative signal, and fleet size is not a
  derivation signal. **Settings → Navigation** exposes an **Automatic / Simple
  / Two modes** override, stored per server, with a plain-language explanation
  of why Automatic chose what it did.
- **In-context Oversight upgrade offer** — When a farm crosses a new threshold
  (second account, second bay, or shift planning turned on after having been
  off), the Oversight tab root shows a one-time, dismissible offer card to
  switch to the two-mode shell. The card never appears at onboarding, never
  auto-switches shells, is per-server, and is suppressed permanently when the
  user picks an explicit override.
- **Per-server advanced-controls safety interlock** — Jog, preheat, home,
  z-offset, and disable-motors controls are now hidden by default until enabled
  from **Settings** → **Printer Safety** for the active server. Turning the
  setting off revokes open access immediately, and changing a registered
  server's URL resets the opt-in.
- **Post-login backend readiness check** — The app now checks every enabled
  mobile feature service and SignalR before showing the main interface. If part
  of the backend is unavailable, the app names the affected services and lets
  you continue with cached data and available features.
- **Explicit trust confirmation for self-signed LAN servers** — The first HTTPS
  connection to a private server with a self-signed certificate now requires
  confirming its SHA-256 public-key fingerprint. Confirmed fingerprints are
  pinned in the device Keychain; an unexpected certificate change is blocked
  until the old certificate is explicitly forgotten in **Manage Servers**.
- **Actionable Attention cards** — Server-provided actions now run in place
  with item-scoped progress, retry, and canonical refresh. Failure cards load
  camera snapshots independently, and every card links to its printer and
  related job by stable identity with complete VoiceOver and Dynamic Type
  support on iPhone and iPad.

### Changed

- Control tab follows the #3460 heater contract: **Cool down** is always shown
  and is idle-only (disabled while a job is starting, printing or paused;
  Emergency stop covers that case). It calls `POST /heaters/off` when the
  backend reports `supportsHeaterShutdown`, otherwise it sets hotend/bed
  targets to 0. No confirmation is needed. Heat is idle-only: presets, the
  More menu, Custom… and the Heat target fields are blocked while a job is
  starting, printing or paused, even with
  `supportsTemperatureControlDuringPrint`. The app offers no mid-print
  temperature changes: Tune is only Speed, Flow and Z babystep (#3540).
  Writable sensor rows on Heat omit the `enabled` quantity, and `allowZero`
  targets step to/from 0. Missing thermal values show "--"
  (VoiceOver "not reported").
- Heat presets: PLA · PETG · ABS · **More** · Cool down in one row (wrapping
  to presets, then More + Cool down at xxLarge and above, including every
  accessibility text size, so More stays reachable). Each material preset
  shows its nozzle/bed targets; More and Cool down show none. More's disabled
  VoiceOver hint names the actual reason (printing, offline, a pending command
  or unconfirmed access). More is a native menu (no section title) with ASA, TPU, PC and Nylon, then
  "Custom…", which focuses the Nozzle target field. Preset temperatures
  (°C, nozzle/bed): PLA 200/60, PETG 230/80, ABS 245/100, ASA 245/100,
  TPU 220/50, PC 260/110, Nylon 250/80. PETG and ABS change from 240/80 and
  240/100. PC and Nylon are capped for PTFE-lined hotends (preheat values, not
  print temperatures). All values live in the single `PreheatPreset.definition` table.
- At accessibility text sizes the More menu lists each material on one line
  and puts "Custom…" at the top, because the native menu doesn't scroll and
  Custom… was clipped below its bottom edge.
- Printer detail polish: the pager's page dots use a compact 16 pt indicator,
  the Move empty state shows an SF Symbol like the other empty states, and
  Emergency Stop is a full-width, solid red button with a white icon and label
  (accessibility label and confirmation unchanged).
- Tune shows editable hotend and bed targets while a job is printing or paused,
  disabled with a short reason only when the backend cannot apply them.
- **Removed:** all fan controls from Tune (part-fan stepper and fan or
  temperature-fan sensor rows).
- Move & home X/Y/Z readouts show "--" for a missing position (VoiceOver
  "not reported").
- Instrument panel: while printing, Move and Heat are disabled and Tune is
  the only enabled segment. Tune is selected on entering Control and when a
  print starts; when the print ends Move and Heat re-enable and Tune stays
  selected. Disabled segments use standard VoiceOver "dimmed" semantics (the
  extra "Unavailable while printing" hint is gone). Other instrument panel changes: jog distance defaults to 1 mm, the X/Y/Z readout is
  centred with hairline dividers, the babystep readout sits on the "Z babystep"
  header row in medium-weight monospaced text (shows "--", VoiceOver "Z offset
  not reported", when missing), and temperature steppers show the target as
  centred primary monospaced text with no fill chip.
- Idle Status no longer shows an empty progress bar and duplicate "0%"; the
  progress block appears only while actively printing.
- Native control capability fallback no longer infers physical-command support
  from a backend name. Explicit per-operation server evidence is required;
  older servers without that evidence leave commands unavailable. Heater,
  homing and relative-move responses now surface rejected command results.

- **BREAKING: Scan is no longer a top-level tab.** Scanning is an input method,
  and every scan entry point has been re-homed deliberately:
  - Harvest attention items get a full-width **Scan bin** primary action inside
    the task itself.
  - The Inventory tab exposes a single **Scan** icon in the nav bar (one scan
    affordance per screen — no duplicated buttons).
  - The **Offline Queue** now lives in the account/You area reachable from the
    nav-bar account button.
- **BREAKING: The Attention `⋯` overflow menu is gone.** Every destination it
  used to hide — Dashboard, Dispatch, Filament Coverage, Maintenance,
  Maintenance Analytics, Predictive Insights, Job History, Job Timeline,
  Uptime & Reliability, Locations, Notifications, Advanced Printer Controls,
  Settings, and the settings sub-screens — is now reachable from either the
  Oversight tab (Simple shell) or the Oversight mode tabs (Two modes), with
  no dead ends and no destinations that resolve only from inside a sheet.
- **Nav chrome rule enforced across every tab root.** The server chip sits
  leading; the account button sits trailing and is always the last control;
  screen actions (filter, search, scan) sit between them; the mode control is
  pinned to every root of both modes so no screen is a dead end.

### Fixed

- **Three WCAG contrast defects in `ThemeColors`** — `pfError`, `pfWarning`, and
  `pfButtonPrimary` fills and text-on-fill contrasts have been adjusted to meet
  WCAG AA (`≥ 4.5:1` for body text, `≥ 3:1` for large text and UI components)
  in both light and dark modes.
- **Database-backed print-job timestamps** — Print-job responses whose UTC
  timestamps are serialized without an explicit zone suffix now decode
  correctly instead of failing the entire API response.
- **Backend-disabled operator features** — The app now reads canonical nested
  operator capability flags and removes disabled Attention, Tasks, filament
  coverage, and printed-parts inventory surfaces while keeping spool inventory
  available. Legacy top-level capability payloads remain supported.

## [v1.0-beta.78] — 2026-07-05

### Fixed
- **Login on multi-server builds** — Signing in with valid credentials no longer bounces straight back to the login screen. The access token is now applied to the API client immediately on login (previously it was only wired up when switching to a *different* server, so logging into the already-selected server left the client unauthenticated). The token-expiry check is also now scoped to the specific server you logged into.

## [v1.0-beta.76] — 2026-07-05

### Added
- **Barcode scan-intake for filament spools** — Scan a spool's 1D retail barcode (UPC/EAN/Code128) to import it into Spoolman. A recognized barcode imports the spool instantly in a rapid "scan next" loop; an unrecognized barcode prompts you to pick or create the matching filament, then remembers the barcode so future scans import automatically. The barcode↔filament mapping is stored in Spoolman's article number.
- **Multi-server support** — Register, edit, switch between, and delete multiple PrintFarmer servers from the app. Credentials are stored per server in the Keychain, a quick server switcher is available in the app chrome (and the iPad sidebar), and switching servers rebuilds services at runtime. Existing single-server installs migrate automatically on first launch.

### Notes
- Consolidates the beta.69–beta.75 internal builds.

## [v1.0-beta.68] — 2026-04-03

### Fixed
- **Printer status mismatch between list and detail** — The printer detail screen now applies data from `/api/printers/{id}/status` to the displayed printer state, preventing cases where a printer appears "Ready" in the list but "Offline" after opening details.

## [v1.0-beta.67] — 2026-04-03

### Fixed
- **NFC filament data now shows correct values** — Diameter, print temp, and bed temp in the Write NFC Tag preview were showing "—" or placeholder text. Filament lookup now uses the spool's filament ID (not material/vendor name matching), so the correct filament record is always found.
- **NFC preview no longer blank on first open** — Spool and filament data are now bundled together atomically before the sheet is presented, eliminating a race condition that caused the three filament fields to show "—" on first open and only populate after closing and reopening.
- **OpenPrintTag payload now includes filament data** — The actual NFC tag written in OpenPrintTag format now correctly encodes `filament_diameter`, `print_temp`, and `bed_temp` from Spoolman filament settings.

### Changed
- **NFC field label column widened** — Increased label width from 100 to 130 pt so `filament_diameter` no longer wraps.

## [v1.0-beta.66] — 2026-04-03

### Added
- **OpenPrintTag write support** — New writable NFC format alongside OpenSpool and OpenTag3D. Writes JSON with `filament_type`, `color`, `manufacturer`, `net_weight`, and `spool_id` fields.
- **NFC field preview** — Write NFC Tag view now shows all fields that will be written, with format-specific field names (OpenSpool JSON keys, OpenPrintTag JSON keys, or OpenTag3D binary fields).
- **NFC format descriptions** — Settings picker now shows a dynamic description for each format explaining compatibility and encoding.

### Changed
- **Default NFC format** — New installs default to OpenPrintTag instead of OpenSpool.

## [v1.0-beta.65] — 2026-04-03

### Fixed
- **Notification entitlement error** — Removed `registerForRemoteNotifications()` call that caused "no valid aps-environment entitlement" error when enabling notifications. Local notifications via `UNUserNotificationCenter` require no entitlement.

### Added
- **NFC write format indicator** — The Write NFC Tag view now shows the selected tag format (OpenSpool or OpenTag3D) as a pill badge so users can confirm the format before writing.

## [v1.0-beta.64] — 2026-04-03

### Added
- **OpenTag3D NFC tag format** — New binary NFC tag format (opentag3d.info/spec) as a user-selectable alternative to OpenSpool JSON. Core fields (version, material, manufacturer, color, diameter, density, temperatures, target weight) fit NTAG213. Extended fields (batch/serial number, empty spool weight, measured weight/length) written on NTAG215+ when data is available.
- **NFC format picker** — Settings UI now includes an NFC Tags section with OpenSpool/OpenTag3D format picker, persisted via AppStorage.

## [v1.0-beta.12] — 2026-03-12

### Added
- **Local notifications for PendingReady** — App now sends local "Bed Clear Required" notifications when printers enter PendingReady state. Tracks per-printer to avoid spam; re-notifies if printer re-enters PendingReady.

### Fixed
- **Entitlements build failure** — Removed hardcoded `aps-environment` from entitlements file. The build system injects it automatically from the provisioning profile, fixing the "entitlements modified during build" Xcode Cloud error.

### Changed
- **Switched from APNs to local notifications** — PrintFarmer's self-hosted architecture means each installation can't hold centralized Apple credentials. Notifications now use `UNUserNotificationCenter` local notifications instead of APNs push.

## [v1.0-beta.11] — 2026-03-11

### Added
- **Real-time SignalR updates** — Temperatures, state, progress, and job info now update live via WebSocket. No more manual pull-to-refresh needed.
- **Custom nozzle & radiator icons** — Hotend and bed temperature displays now use 3D printer nozzle and radiator icons matching the web UI (replaces generic flame and stack icons).
- **`bedClearRequired` notification type** — Prepares for push notifications when a printer needs its bed cleared.
- **`fileName` field** — Dashboard, printer cards, and printer detail now show the gcode file name (e.g. `benchy.gcode`) instead of the full job path.

### Fixed
- **Bed clear UI not updating** — Tapping "Confirm Bed Clear" now immediately clears the warning banner and buttons (optimistic update with delayed reload).
- **Push notification entitlements** — Added missing `aps-environment` entitlement so push notifications can be enabled.
- **SignalR log noise** — Silenced `toolheadUpdate`, `extruderUpdate`, and `heaterBedUpdate` events that were flooding the debug log.

## [v1.0-beta.10] — 2026-03-11

### Added
- **PendingReady indicator badge** — Orange badge on the Printers tab (iPhone) and sidebar (iPad) shows count of printers waiting for bed clear, matching the web UI's pulsing alert icon.

## [v1.0-beta.9] — 2026-03-11

### Added
- **Job thumbnails** — Gcode file thumbnails now display in job detail pages and job queue list rows.

### Fixed
- **Dispatch dashboard** — Redesigned to show real metrics: pending printers, busy printers, and dispatched jobs in last 24 hours.
- **Job analytics decoding** — Fixed JSON decoding error ("data couldn't be read because it's missing").
- **Predictive insights** — Risk factor percentages now display correctly (was showing 8000%, 10000%).

## [v0.1.0-beta.7] — 2025-07-21

### Added
- **Per-printer camera rotation** — Rotate button next to camera refresh in PrinterDetailView cycles through 0°→90°→180°→270° with per-printer UserDefaults persistence. Fixes upside-down camera feeds on printers like Phrozen Arco. (`c849000`)

### Changed
- **Compact button layouts & shorter labels** — Simultaneous action buttons now grouped side-by-side (Pause+Abort, Resume+Abort, Retry+Cancel, Set+Scan Tag). Labels shortened for clarity: Change Filament→Change, Write NFC Tag→Write Tag, Acknowledge→Accept, Clear Filters→Reset, Scan NFC Tag→Scan Tag. Fixed NFCWriteView error state layout (VStack→HStack). All touch targets remain ≥44pt HIG compliant. (`9f5fe50`)
