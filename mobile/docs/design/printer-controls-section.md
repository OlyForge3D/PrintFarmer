# Printer Controls Section — UX Spec

**Status:** Essential concept 1 selected by the owner
**Authority:** [#2593](https://github.com/OlyForge3D/PrintFarmer/issues/2593),
selected in [#2589](https://github.com/OlyForge3D/PrintFarmer/issues/2589)
**Implementation owner:** Hudson (iOS)
**Last updated:** 2026-09-09

The current Controls design is **Essential**, not the original #283
Preheat/Home/Jog stack and not separate per-heater Set/Off rows. The original
subgroup specification is retained only as historical context in numbered
sections 1–7 below; it must not override this contract.

> **No lockout text (#3548).** A gated control is hidden or disabled. It never
> renders a lockout banner, blocked-reason caption, hint text, toast or error for
> printing, paused, pending or offline states; the reason is exposed only as a
> short VoiceOver hint. Blocked taps are refused silently. This overrides every
> lockout banner, "explanatory lockout" and visible blocked-reason requirement
> below, including §3.4 and the lockout rows in the accessibility table. The
> standalone `PrinterControlsSection` and `PrinterSetupControlsContent` views
> were deleted (#3542).

## Approved Essential composition

Printer identity belongs above the shared Overview/Controls selector, not inside
Overview's scroll content. Both destinations retain the same name, model/location
and truthful state. The native selector is leading-aligned, capped at 380 points
at standard text sizes, and has at least 44-point hit bounds.
At widths where scaled normal and selected titles cannot fit, use stacked
full-width choices with the same selection binding rather than truncate titles.
At accessibility text sizes, identity metadata scrolls within one quarter
of the available shell height so it cannot displace the selector and page content.
Compare the complete page shell as well as the controls scroll surface; a matching isolated widget
does not establish that the assembled page matches Essential.

The recovered `printer-ui/index.html` concept 1, including its complete applicable
CSS, `temperatureStrip()`, `heatGroup()`, `motionGroup()`, `filamentControls()`
and `controls(tablet)`, is the exact visual target, not inspiration. Its companion
`concept-1-phone.png` and `concept-1-ipad.png` are local design evidence in
session `acb48fc8-dd7c-4b5d-b579-74ad4aeda4e7`, not application dependencies.

- Phone: paired measured/target strip, **Heat**, **Move & home**, **Filament
  tools**, in one reading column. No repeated Controls/Preheat/Home/Jog headers
  or enclosing diagnostic card.
- iPad: strip and Heat above Filament tools in the leading column, Move & home
  in the trailing column. The same three child identities reflow at narrow
  widths and accessibility sizes without resetting drafts, selected movement
  distance, disclosures or the command owner.
- Heat: side-by-side Hotend/Bed target fields with **one compact Go button**
  on the same row (stacked at accessibility text sizes), compact
  PLA · PETG · ABS · **More** · **Cool down** row (More is a native menu, with
  no section title, listing ASA/TPU/PC/Nylon and "Custom…", which focuses the Nozzle field). Actual/target values appear only in the
  strip above, not repeated around each editor. Accessibility text stacks the
  fields. Use native typography, ThemeColors, inset groups and 44-point minimum
  native controls; do not import the browser wrapper's styling.
- Move & home: reported XYZ/homed context, increment selector, directional XY
  pad with Home XY at its center and Home All at its top-left; Home Z sits
  between the separate Z +/- controls. These three actions use filled house
  glyphs with distinct accessible names, not a repeated row of text buttons.
  This movement-button arrangement follows the owner's web UI reference
  supplied during #2629 and supersedes the prototype's standalone homing row.
  Preserve **Go to XYZ...** disclosure and motor/calibration
  entry points. Accessibility text uses labeled directional pairs instead of
  shrinking the pad. Motor warnings remain in the confirmation and its hint.
- Filament tools: existing truthful material summary, Load/Unload/Change row,
  extrusion length/rate selectors matching the native temperature input height
  at each Dynamic Type size, Extrude/Retract row and a relevant blocked explanation.
  Repeated operation/provenance prose moves under **Details & safety**;
  per-operation disabled hints and read-only refresh remain available there.
  Calibration stays inline after entry so Emergency Stop remains reachable.
  Before entry, its unsupported-operation explanation belongs behind
  **Details & safety**, not a permanent paragraph next to Z-offset. During an
  active calibration workflow, blocked controls are disabled with a VoiceOver hint only (#3548).
  Supported design fixtures must include Disable motors. Unsupported operations
  stay in their original positions but are disabled, including motor release,
  heater targets/presets, the increment selector, all directional/home actions,
  absolute-movement entry, calibration, and material controls.
  Capability changes must not remove groups or rearrange their controls.
  This does not relax authorization, offline access or physical-command gates.
- Command feedback appears beneath the originating **Heat**, **Move & home**,
  or **Filament tools** heading, not below the scrolling page. Pending and
  success are silent (#3496): the tapped control shows a stable-size spinner
  and a VoiceOver "Pending" value, and there is no visible "Stop waiting"
  action. Only actionable notices (rejected, unsupported, error, unknown
  outcome) and their dismissal appear in that card.
  Request acceptance never implies physical completion, and ending observation
  never claims to stop the printer.
  Home, jog and absolute commands settle when their direct HTTP request returns.
  Acceptance explicitly does not confirm physical completion. Pending requests
  retain local single-flight ownership even if observation stops; errors and
  timeouts instruct the operator to inspect the machine before another action.
  No motion journal, receipt, recovery panel or operation-status subscription
  exists. Ordinary telemetry and capability/safety refreshes remain independent,
  and never replay commands.

### Native geometry and visual comparison

Preserve the prototype's anatomy: one divided temperature surface with leading
heater symbols and inline actual/target readings; a plain Heat heading,
external Celsius suffixes, bordered presets and buttons; a single inset increment
selector; 48-point directional buttons separated by 6 points, a 68-point Z column,
and ruled absolute/motor-calibration rows. The two final entry buttons share
one row, rather than becoming separate full-width cards.

Groups use 18-point insets, 16-point corner radii and 14-point vertical separation.
The iPad columns have a 24-point gap and a 1.1:1 thermal-to-motion width ratio,
not equal columns. The scroll surface has 16-point phone / 24-point tablet side
insets. Native system typography follows the reference hierarchy: 24-point
readings, 17-point headings, 16-point actions, 13-point labels and 12-point
secondary status, all scaling with Dynamic Type. ThemeColors supply surfaces,
borders and semantic tint; SF Symbols replace the illustrative SVG strokes.
At accessibility sizes, actual and explicitly labeled target readings stack
instead of wrapping the compact slash notation. Motor release keeps the quiet
entry-button treatment, with its destructive action and warning in confirmation.

`test_essentialPrototype_matchedScrollViewportsAndNativeControlMetrics` retains
native 386x612 phone and 1068x650 tablet scroll viewports, matching the unmodified
browser artifact at a 1320-pixel review viewport. It asserts field alignment,
48-point pad geometry, paired motor/calibration placement, native font sizes and
minimum hit bounds, and emits placement metrics. Compare top, motion and material
captures, not just the first viewport or a stretched phone screenshot. Retain
separate approved iPhone/iPad host results and accessibility captures.

Necessary runtime differences from the illustrative prototype:

- Inputs start **Unchanged**, not prefilled from potentially stale targets.
  Blank omits that heater; zero explicitly switches it off. Go validates
  every entered supported heater before making **one** existing `/temps` request.
  An invalid pair sends neither heater. Missing/unsupported heaters are omitted
  by the UI and rejected if explicitly requested from the owner.
- Real hardware maxima, operation capabilities, measured-temperature freshness,
  geometry/frame/clearance and reviewed If-Match remain authoritative. No
  prototype 300/120 limits, 180-degree threshold, assumed loaded state or
  simulated homing/firmware success is copied.
- Existing relative movement semantics/rates remain unchanged. Reported homing
  text is context, not new safety evidence; backend preflight remains authoritative.
  Calibration separately requires the verified timestamped safety contract.
- Unsupported actions remain disabled in both normal and accessibility layouts
  so independently supported operations retain their spatial positions.
  Explanations remain in accessible hints and Details & safety, rather than
  inserting capability-dependent paragraphs between action rows.
  No macros column or new extrusion/rate controls are added to Move & home.
- The strip says **Target set**, not an unverified **At target** readiness claim.
  Real maxima replace the prototype's illustrative-limit footnote. Native controls
  have a 45-point minimum to avoid fractional layout rounding below 44 points.
- The compact Controls assignment shortcut delegates to the existing detail
  host's picker, not a second inventory owner. Clear/NFC and richer inventory
  information remain under Details & safety; combined Eject keeps its existing
  Overview flow. Assigned material is labeled as assigned, never physically loaded.
  The extra native details disclosure preserves these non-illustrative actions.
  Missing support/read errors remain actionable, not hidden behind fake readiness.

## Embedding contract (#2521)

`Views/PrinterControls/PrinterInstrumentPanelControls.swift` exports
`PrinterInstrumentPanelControls(printer:viewModel:)`; shared rows live in
`PrinterControlsSharedViews.swift`. They observe an externally
owned `PrinterControlsViewModel` and render thermal/motion and
command outcome presentation, with no lockout presentation (#3548). It does not create services/models or subscribe to
SignalR. Production hosts explicitly opt into `observesSafety`, which asks the same
owner to refresh read-only evidence every five seconds while foregrounded; default
embedded content performs no automatic reads. Directional movement reads only
the existing owner's capabilities and dispatches the explicitly chosen axis.

`PrinterDetailView` owns one `PrinterControlsViewModel` per scoped server and
printer and forwards `PrinterControlsUpdateSignal` changes even while controls
are hidden, so hiding them cannot strand an acknowledgement. The standalone
`PrinterControlsSection` and `PrinterSetupControlsContent` wrappers were
deleted (#3542).

**Essential integration (#2594):** `PrinterDetailView` renders
`PrinterInstrumentPanelControls` in an always-discoverable Overview/Controls pager.
`PrinterControlsAccess.isEntryVisible` gates command content and owner
construction, not destination existence. An offline visit retains an existing
owner's supported controls, disabled with no visible lockout banner (#3548).
Unsupported motion stays hidden; its empty-state explanation is also suppressed
offline. Printers without a controls owner use the silent unavailable view.
The host loads
capabilities only for
Moonraker printers (the detail view always builds their owner for durable motion, #2678). There is
no per-server opt-in setting.

For embedding, retain one owner above page visibility, scoped by registered server
and printer UUID. The host supplies the scoped service, loads capabilities once,
and forwards meaningful updates while the Controls page is hidden. Do not use
the test-only wrapper initializer or create an owner per page. Apply
`PrinterControlsAccess` before exposing command content; this observer does not
read feature flags. Replace the owner when the real server/printer target changes.

### Effective native operations and gates

| Task | Existing dispatch | Preserved gate/confirmation |
| --- | --- | --- |
| Preheat PLA/PETG/ABS (+ ASA/TPU/PC/Nylon via More) | `setTemperatures` | Idle-only (blocked while starting, printing or paused, regardless of `supportsTemperatureControlDuringPrint`). Temperature capability and valid reported maxima for every included heater; omit unsupported bed |
| Cool Down | `turnOffHeaters` (`POST /heaters/off`), else `setTemperatures` 0/0 | Always shown; idle-only (disabled while starting, printing or paused). Heater shutdown when `supportsHeaterShutdown`, otherwise 0/0 targets; confirms 0 on each supported heater |
| Home All/XY/Z | `home`, `homeXY`, `homeZ` | Independent capability; fresh requested-axis acknowledgement, or acceptance-only when already homed |
| Jog | `move` | Movement + supported axis explicitly reported homed; unknown/unhomed axes stay disabled. Recheck before dispatch; HTTP response settles the request without claiming physical completion |
| Individual hotend/bed | `setTemperatures` | Specific heater support; other heater omitted; exact setpoint acknowledgement |
| Absolute XYZ | `moveTo` | All XYZ required; verified operation, frame, bounds, homing and clearance; every coordinate must match |
| Disable motors | `disableMotors` | Specific motor-release support + explicit confirmation; acceptance only, no motor telemetry |

All operations retain shared command single-flight and online/idle gating. Printing
and paused printers keep physical controls disabled or hidden, with no explanatory text (#3548). Unrelated telemetry and
other-printer updates do not acknowledge pending commands. Becoming offline or
entering an unsafe state invalidates physical confirmation, not an outstanding
HTTP response. Network/server failures can have uncertain physical outcomes;
inspect the printer before another request. Z-offset, physical filament and
console were not part of #2598; material/calibration extensions are described below.
Earlier design proposals below are not evidence of additional command support
or per-subgroup concurrency.

The detail host supplies `usesColumns` from its actual available width (at least
760 points), not device identity. Thermal work occupies the leading column and
Home/Jog share the supporting column; this leaves a composition seam for later
material tools without introducing a new command owner. Narrow layouts stack.
Accessibility text sizes use a single outer column, including on iPad. Error
dismissal remains a separately accessible button with a minimum 44-point target.
The controls snapshot suite includes hosted observer-remount, wrapper-offline,
retained-owner, preloaded-axis and large-text regressions; model/correlation
suites continue to exercise native dispatch through mock services.

### Guarded physical material and calibration (#2599)

`PrinterMaterialControls` occupies the thermal/material column;
`PrinterZOffsetCalibrationControls` occupies the motion column. Both observe
the existing owner. The detail host passes its existing
`PrinterFilamentPresentation` to the thermal/material column, which reuses
`PrinterFilamentSection` passively, without assignment callbacks. Assign/Clear,
NFC and Eject remain on Overview. Calibration is inline, not a second modal control owner,
so the detail host's independently confirmed Emergency Stop remains reachable.
Narrow and accessibility-text layouts stack. Buttons remain at least 44 points.

The extrusion choices are signed 10/25/50/100 mm and 1/5/10 mm/s. The owner
converts speed to mm/min once before the typed service boundary. Availability
and dispatch both require `verifiedSafety` v1 from `backend-capabilities` and
`safetyTelemetry` from `status` (#2613/#2617). The minimum must be Verified,
finite and sourced; measured hotend temperature must meet it and pass its own
`observedAtUtc` / `staleAfterSeconds` policy. Future dates, absent provenance,
unknown versions and missing/nonfinite samples fail closed. Partial discovery can
authorize individually verified facts. Targets, preheat completion, catalog maxima
and assigned-spool metadata are never substitutes.

Refresh safety checks performs reads only. A native status read expires after
15 seconds; receipt of a new response never renews an old fact's timestamp.
The server independently re-probes and preflights every physical dispatch.
Backgrounding, reconnect/configuration changes and owner/access changes invalidate
client evidence. Static discovery timestamps are provenance, not a heater clock;
configuration revision and the discovered movement frame fence calibration.

Load, Unload and Change filament require their own explicit operation flags,
Supported per-operation discovery, the same measured-temperature guard, and
a native confirmation. The unload path consumes `FilamentUnloadResult`;
its residual weight and spool ID are not physical-loaded state. Successful
results are silent, as are sensor targets, extrusion, motor release, firmware
saves and Z-offset adjustments without readback (#3565). No routine acceptance
or physical-completion disclaimer is rendered. False/failed/uncertain responses
remain actionable failures, never success.
Command transport failures describe the failed request, not the device's global
internet state; a healthy server connection does not confirm a command's outcome.
Errors retain a concise check-before-retry instruction and an icon-only,
VoiceOver-labelled dismissal.
No physical action binds or clears a spool, and no action supplies a toolhead
index. Existing Assign/Change spool, Clear assignment, NFC and combined Eject
remain unchanged under their original owners.

Calibration exposes Introduction → Home → Position → Adjust → Review/Save → Done.
Starting reads the existing stored offset without assuming zero. Fresh
matching homing telemetry, not HTTP acceptance or a cached homed flag,
is necessary to advance Home. Position requires verified origin, travel envelope
and minimum clearance, freshly homed XYZ, fresh matching origin-offset telemetry,
and finite reported XYZ. It lifts vertically first when needed, then centers within
the verified envelope after converting through the actual frame. No guessed bed
size, zero baseline or paper-test height is used. Derived lift/center coordinates
use the transport's 0.001 mm grid: lifts round upward to preserve effective
clearance, and centers stay inside the verified envelope. If no representable
position fits, positioning is blocked with an explanation. Entered coordinates
and reported axes that must remain stationary are never silently rounded.
Adjustments preserve XY and send
all XYZ coordinates, respecting the server's effective-coordinate bounds and
clearance. A reported matching position after dispatch is required before changing
the draft; HTTP acceptance or unrelated legacy telemetry cannot advance it.
Clearance may prevent reaching a useful paper-test height on some hardware; the
app explains this rather than overriding it.

The guarded downstream semantics use 0.01/0.05/0.1 mm increments (negative is
closer), -5…5 mm save bounds, a freshly reviewed `PrinterDetails.rowVersion`,
and `saveToFirmware: true`. A review is consumed on any save attempt, including
412/428 or an uncertain outcome; refresh/review never automatically retries.
Done retains only the first-layer check instruction, without an acceptance
disclaimer or a claim of measured clearance or first-layer quality.
The full conditional flow is exercised with a synthetic shared-contract
fixture; it is not a claim that any current production backend proves every fact.

Cancellation/dismissal, loss of access and server-epoch changes invalidate the
flow's session token. Outstanding physical responses retain the existing
single-flight lease until settled; late replies cannot advance canceled steps.
A workflow lease also prevents other controls owners on the same server/printer
from issuing routine commands between calibration steps. Baseline-offset changes,
frame/configuration changes and observed stale revisions require a new review;
there is no physical-save retry, including after 412/428 or uncertain firmware results.
Unrelated temperature/position changes never acknowledge a filament operation.

**Shared-contract exclusions, verified against source:**

| Operation | Current production availability / missing evidence |
| --- | --- |
| Extrude / retract | Conditional native path complete; current Moonraker discovery deliberately leaves the material-safe minimum Unknown |
| Load / unload | Conditional native paths complete when the corresponding macro is discovered; require fresh measured hotend temperature at or above the higher of 220 °C and any verified minimum. If the minimum is Unknown, the 220 °C policy floor applies without changing that fact to Verified |
| Change | Conditional native path complete; Moonraker probes the installed M600 macro, but this operation still requires a verified material-safe minimum |
| Calibration home | Existing ordinary Home controls remain available by their own flags; the calibration flow additionally requires firmware/movement support |
| Calibration position / adjust | Conditional native path complete; Moonraker now supplies verified geometry and separate G90/G0 support, but its clearance remains Unknown |
| Firmware save | Conditional reviewed native save complete; current Moonraker discovery explicitly reports Unsupported firmware persistence |
| Assign / clear / NFC / combined Eject | Existing paths unchanged; not replaced by these physical controls |

Sources: `src/infra/Services/Printers/PrinterBackendCapabilitiesService.cs`,
`src/infra/Models/PrinterBackendCapabilitiesDto.cs`,
`src/modules/Farm.Modules.Printers/Controllers/PrintersController.cs`
(`extrude`, `filament-*`, `z-offset`), and native
`src/infra/Models/PrinterSafetyContracts.cs`, `PrinterSafetyGuard.cs`, and native
`Models/PrinterBackendCapabilities.swift` / `Models/Models.swift`. Native types
mirror the shared camelCase/string-enum DTOs; no backend routes, schema changes or
production safety values are added by #2599.

Integration evidence lives in `mobile/build/guarded-safety-iPhone/` and
`mobile/build/guarded-safety-iPad/`, including native view attachments at
390/1024/320-point widths, accessibility text, and separate XCUI evidence.
Earlier `guarded-filament-*` evidence predates this integration.
These tests prove native guards and typed synthetic shared-contract behavior,
**not actual hardware support or a completed physical calibration**.

### Individual thermal and motion controls (#2598)

- Heat follows the approved Essential composition above, with one combined
  command owner path. Range guidance is in the field's VoiceOver hint and
  specific validation errors, not repeated permanent range paragraphs.
- Presets (nozzle/bed °C) are PLA **200/60**, PETG **230/80**, ABS
  **245/100**, plus ASA **245/100**, TPU **220/50**, PC **260/110** and Nylon
  **250/80** under More. PC and Nylon are capped for PTFE-lined hotends: they
  are preheat values, not print temperatures. `PreheatPreset.definition` is the
  only place these values live; views and tests read from it. Also
  Cool Down (heater shutdown with `supportsHeaterShutdown`, else a 0/0 idle
  fallback matching the web app). Presets
  require proven hotend support; unsupported or explicitly bed-less hardware
  omits the bed. Heat (presets, More, Custom… and its target fields) is
  idle-only. The app offers no mid-print temperature or sensor edits: Tune is
  Speed, Flow and Z babystep only (#3540). While printing, Move and Heat
  segments are disabled and Tune is auto-selected; it stays selected when the
  print ends. Tune lists Speed % and Flow % steppers (±5%, 1–200%) above
  babystep, hidden unless `supportsSpeedFactorControl` /
  `supportsFlowFactorControl` is true. They are enabled only while printing or
  paused, online and authorised, with no other command pending. A step stays
  pending until changed matching live readback; null readback shows `--`.
  Cool Down is idle-only, with no
  confirmation; Emergency stop covers stopping an active print.
- The paired editors send only entered, supported heaters in one request.
  Zero explicitly turns that heater off; blank is not zero. Both requested
  targets must match before telemetry acknowledgement; measured-temperature
  drift cannot acknowledge either setpoint.
- Targets must be finite, nonnegative **whole degrees Celsius**, and may not exceed a known configured
  `maxHotendTemp`/`maxBedTemp` from the typed details contract. Missing maxima
  remain unknown, not fabricated limits: **positive heating is blocked** when
  the heater's maximum is missing, zero/negative, loading or failed to load.
  A supported zero-off command remains available under the existing online,
  authority and idle gates. Presets dispatch neither heater unless every
  included positive target is within its reported maximum. Capability
  loading also reads these optional hardware details; failed reads add no proof.
  Read results survive normal online/state changes (including initial unknown
  to idle). Deactivation or authority changes fence both successful and failed
  late reads. Missing/failed limits are explained in the shared group with a
  **Retry heater limits** read-only action. Missing fields can also be retried;
  retry never replays a target. Reopening can retry missing hardware with cached capabilities.
- Absolute coordinates require **explicit X, Y and Z**, in signed millimetres,
  with zero preserved and **at most three decimal places**. Blank coordinates
  block both the form and owner; cached position never fills them. **Custom feedrate
  input is disabled** because the shared contract provides no authoritative
  feedrate maximum. Both the editor and VM reject any custom value, including
  otherwise reasonable rates and extreme integers. An omitted custom rate
  selects and explicitly sends **600 mm/min**, the existing rate for a move
  including Z (even Z=0). Partial XY-only absolute requests are not supported.
  These are the established native axis-specific rates, not a newly invented
  custom range or an unbounded server default. No mm/s conversion or relative-move fallback
  occurs. Build-volume dimensions are not firmware travel limits or proof of
  a zero origin. Position and homing labels preserve unknown telemetry.
  The owner requires shared verified absolute-operation support, origin, travel
  envelope and clearance, plus fresh homing and matching coordinate-frame telemetry.
  It checks the effective destination against those bounds and clearance again
  immediately before transport; backend preflight remains authoritative.
  **Position help** provides touch/VoiceOver-accessible coordinate and precision
  guidance instead of a permanent paragraph. Pristine inputs have no error;
  edited invalid targets show one inline validation message. Help remains available
  while motion is locked. Missing Moonraker coordinates are never inferred from
  the bracketed position readouts.
- Precision is checked in both the editor and command owner before dispatch:
  shared Moonraker/FlashForge temperature formatting emits whole degrees, and
  Moonraker movement formatting emits at most three decimal millimetres.
  Excess precision is rejected with explicit inline guidance and native
  VoiceOver hints, not silently rounded. The original valid value is sent
  unchanged, including signed coordinates and zero; no firmware tolerance is
  invented. Decimal validation also rejects tiny entered fractions that would
  otherwise disappear during numeric parsing.
- Relative jog retains **0.1/1/10/100 mm** (default **1 mm**), XY **3000 mm/min**, Z **600 mm/min**.
  Unknown/false specific movement flags hide movement controls. The #2597
  handoff currently proves neither relative nor absolute motion on production
  backends; synthetic UI fixtures are not capability evidence.
- Native input editors and action buttons have measured native hit bounds
  of at least **44 × 44 points**, not just taller outer containers. The numeric
  editor retains standard UIKit text entry, signed/decimal input and Done.
  Axis/step choices stack at accessibility text sizes. Hosted tests measure
  every new control's bounds, enabled state and hit testing (without depending
  on the simulator's global accessibility-service activation), and retain
  full-content phone, regular and narrow-split
  screenshots independently on the approved iPhone and iPad hosts.
- Motor release warns about loss of holding force, gravity, re-homing, and
  heaters remaining on. `success:false` is an error. `success:true` means the
  request was accepted, not that motors are physically released.
- The persistent command owner uses invocation UUIDs and keeps single-flight
  until the request returns even when matching telemetry arrives first.
  Other-axis, measured-temperature and unrelated setpoint noise do not
  acknowledge an individual target or absolute move.
- Pending and success are **silent** (#3496). The app triggers the action as
  the web UI does: the tapped control shows a small spinner and a VoiceOver
  "Pending" value while its command is in flight, then returns to normal. There
  is no "Command pending", acceptance or "Matching telemetry received" text.
  Correlation rules are unchanged: only a matching **post-dispatch** update
  acknowledges telemetry, cached setpoints, coordinates or homed axes end
  waiting on HTTP acceptance, and a fresh update never releases the response's
  single-flight slot early. A server rejection still wins over telemetry
  received before its response.
- Only actionable outcomes show a notice: **rejected**, **unsupported**,
  **error**, or an **unknown outcome** the user must check on the printer.
- The access-lifecycle modifier belongs on the **detail host**, not a pager
  child. It fences server generation, active signed-in user and readiness.
  Live commands, including transient Z adjustment, do not require Queue.Start.
  The persistent calibration workflow separately checks `queue:start` or
  `farm_admin` at entry, review and dispatch. Losing that permission invalidates
  the calibration review without canceling unrelated live commands (#4068).
  Leaving the detail or losing session authority
  invalidates observation and fences late results. Benign printer-state churn does not
  cancel work. Going offline or entering an unsafe state blocks new actions but
  preserves the in-flight response and single-flight slot: a rejection remains
  visible, while acceptance is reported with an unknown physical outcome even
  if the printer reconnects first. With no outstanding response, unsafe state
  ends telemetry waiting with an uncertainty warning.
  Internal cancellation (`cancelPendingCommand()`, caller cancellation),
  access revocation and deactivation never cancel a dispatched transport task or free its unresolved response's
  single-flight slot. Routine actions remain locked even if an owner is
  recreated, reactivated or permission is restored. Matching telemetry cannot release this
  lock early. The eventual response releases its own slot: acceptance after
  stopping observation reports an unknown physical outcome, while rejection
  remains visible when authority is unchanged. After a lifecycle change,
  neither a stale success nor failure becomes a new lifecycle's result; a
  notice instead directs the operator to check the original printer.
  Cancellation proven to precede dispatch releases safely without sending
  anything. After an HTTP response has already returned, internal cancellation
  or deactivation may end telemetry observation, but cannot undo printer
  execution. Nothing is replayed.
- **Leaving the detail screen clears a stuck pending command.** There is no
  visible "Stop waiting" action and no timer. If the HTTP response has returned
  but matching telemetry never arrives, the tapped control stays pending until
  the user leaves the printer detail screen. Leaving deactivates the controls
  owner, which ends observation and releases that command; on return the
  controls are enabled again and an unknown-outcome notice asks the user to
  check the printer. A request whose HTTP response is still outstanding stays
  locked until it returns, as described above.
  Disabled editors expose the readiness/permission reason in the
  shared group for sighted and VoiceOver users. New failures clear stale
  notices. Offline controls remain hidden, with the
  explanation supplied by the detail host.
- Emergency Stop remains shell-owned above both tabs, with its own confirmation
  and no dependency on pending setup commands. It is a full-width, solid red
  (`pfErrorFill`) rectangle with a white icon and label. The shared owner/composition
  seam remains available for #2599; no filament or Z-offset transport is added.

**Owner-lifetime contract:** a MainActor registry in
`PrinterControlsViewModel.swift` owns invocation-token leases keyed by immutable
**registered server UUID + printer UUID**, never by a service object's identity,
the current user, or a transient service generation. The existing
`ServiceContainer.printerControlsComposition` exposes an immutable MainActor
bundle of the **actual composed** registered UUID, generation, transition
revision and exact printer service. It is unavailable during reconciliation or
when eager registry selection differs from the composed server, including
pending demo transitions. The private composition ID, target and worker handle
are observed so read-only availability updates on settlement and restoration
even without a generation change; service initialization and switch ordering
are unchanged.

The detail host captures that bundle alongside its detail-data service after
the existing settlement barrier, checks cancellation/generation, and retains
it for controls-owner construction. A registry change is never used to relabel
an earlier captured service. A captured composition identity change retries
owner creation when a child page mounted before settlement. The retry uses
the same current-composition/access guards and retains any existing owner;
nil or stale contexts do not create owners or refetch capabilities. These
tasks participate in the detail host's existing disappearance cleanup.
The standalone owner also receives the whole
bundle. `PrinterControlsAccessLifecycle` only checks the immutable binding
against current registry/composition and existing user/permission gates; it
never assigns identity. A bare-service model remains unable to dispatch even
if later lifecycle code supplies a UUID. Tests and previews construct explicit
synthetic bundles; production has no permissive missing/mock-context default.

The transition revision additionally fences same-generation service
replacement (`switchToReal`). Neither revision nor generation enters the shared
lease key, so returning to the same registered server cannot bypass an earlier
unresolved request. Delayed-disconnect and delayed-configuration tests exercise
the real container and mock HTTP transport, not separately invented identity
fixtures.

All thermal/motion owners acquire the same lease in the existing command
pipeline. It survives detail dismissal, replacement view models, and service
reconstruction until the original response settles, and remains held while an
active owner subsequently awaits matching telemetry. HTTP acceptance alone
cannot let another owner bypass that pending state. Different servers/printers
remain independent. Every terminal path, including failed validation and proven
pre-dispatch cancellation, releases only its matching invocation token. Old
telemetry cancellation cannot release a replacement's lease. An outstanding call
retains its cleanup owner, but the registry stores only UUIDs and observes views
weakly, so settled owners are not leaked. Owner-held cancellation handles also
release matching command/workflow tokens when a settled observer is destroyed;
an abandoned view cannot strand the process-wide registry. An in-flight call
still retains its cleanup owner until the response returns.

A replacement explains the shared lock and disables preset, home, jog and other routine inputs; it
cannot end another owner's request. Shared-state observation
updates the replacement UI when matching telemetry clears the original pending
command. Internal cancellation/deactivation after HTTP settlement explicitly ends
observation and releases that token with an uncertainty warning; it does not
cancel, reverse or prove completion of the physical action. Before settlement,
neither cancellation nor matching telemetry releases the outstanding request.
Two-owner tests cover all observable thermal/motion command domains, unrelated
and wrong-printer updates, pre-response telemetry/rejection, cancellation and
stale-token cleanup. This is a
**process-local** guarantee, not cross-device/server-side serialization or proof
of physical completion; Emergency Stop remains independent.

---

## 1. Historical #283 visual hierarchy (superseded)

Sections 1–7 retain the original #283 exploration and examples for historical
context only. They do **not** govern current layout, per-group queues or current
availability. Use the approved Essential composition and embedding/safety
contracts above. In particular, do not rebuild the old Preheat/Home/Jog stack.

```
PrinterDetailView (existing)
├── Status header (existing)
├── Camera preview (existing)
├── Controls Section ← NEW (this spec)
│   ├── Section header  "Controls"  .title3 .semibold  pfTextPrimary
│   ├── Mid-print lockout banner (only when state == .printing | .paused)
│   ├── PreheatSubgroup
│   ├── Divider (Color.pfBorder, 1pt)
│   ├── HomeSubgroup
│   ├── Divider (Color.pfBorder, 1pt)
│   └── JogSubgroup
├── Predictive insights (existing)
└── Auto dispatch (existing)
```

**Spacing tokens (reuse existing iOS patterns):**

| Slot | Value | Notes |
| --- | --- | --- |
| Section outer padding | 16pt horizontal, 12pt vertical | Matches existing `PrinterDetailView` cards |
| Inter-subgroup gap | 16pt | `VStack(spacing: 16)` |
| Subgroup header → controls | 8pt | |
| Inter-control gap (within a subgroup) | 8pt | Matches `ActionButtonStyle` stack convention |
| Divider thickness | 1pt | `Color.pfBorder` |

**Typography (existing tokens):**

| Element | Token |
| --- | --- |
| Section header "Controls" | `.title3.weight(.semibold)` `.pfTextPrimary` |
| Subgroup label (Preheat / Home / Jog) | `.headline` `.pfTextPrimary` |
| Helper text (e.g., "Disabled while printing") | `.footnote` `.pfTextSecondary` |
| Button label | `.subheadline.weight(.medium)` |
| Inline values (temps, step) | `.subheadline.monospacedDigit()` |

**Color tokens (from `Color+Pf` in `Theme/ThemeColors.swift`):**

| Purpose | Token |
| --- | --- |
| Subgroup container background | `Color.pfCard` |
| Container border | `Color.pfBorder` |
| Primary CTA fill | `Color.pfButtonPrimary` |
| Primary CTA text | `Color.pfButtonPrimaryText` |
| Secondary action fill | `Color.pfBackgroundTertiary` |
| Secondary action text | `Color.pfTextPrimary` |
| Pending tint | `Color.pfAssigned` (teal) |
| Error banner fill | `Color.pfError.opacity(0.12)` |
| Error banner stroke / icon / text | `Color.pfError` |
| Disabled overlay | `Color.pfTextTertiary.opacity(0.30)` plus pattern (see §2.4) |
| Hot bed/hotend cue (Cool Down) | `Color.pfSecondaryAccent` |

**Iconography (SF Symbols only — no MDI on iOS):**

| Action | SF Symbol |
| --- | --- |
| Preheat / Cool Down | Text labels and temperature pairs (compact thermal row) |
| Home All | `house.fill` |
| Home XY | `move.3d` (fallback `arrow.up.left.and.arrow.down.right`) |
| Home Z | `arrow.up.and.down` |
| Jog + | `plus.circle.fill` |
| Jog − | `minus.circle.fill` |
| Pending | `progressView` (SwiftUI built-in spinner) |
| Error | `exclamationmark.triangle.fill` |
| Capability missing | (no icon — control is hidden, not flagged) |

---

## 2. Component Anatomy

### 2.1 Phone (single column)

```
┌─────────────────────────────────────┐
│ Controls                            │ ← .title3.semibold
├─────────────────────────────────────┤
│ ⓘ Controls disabled while printing. │ ← lockout banner (only when state==printing|paused)
├─────────────────────────────────────┤
│ Preheat                             │
│ [PLA] [PETG] [ABS] [Cool]            │  ← temperature pair under each label
│ Hotend        Target: 215 °C         │
│ Current:192° [New °C] [Set] [Off]    │
│ Bed           Target: 60 °C          │
│ Current:37°  [New °C] [Set] [Off]    │
├─────────────────────────────────────┤
│ Home                                │
│ ┌─────────────────────────────────┐ │
│ │ 🏠 Home All                     │ │  ← full-width prominent
│ └─────────────────────────────────┘ │
│ ┌──────────────┐  ┌──────────────┐ │
│ │ ⤢ Home XY    │  │ ↕ Home Z     │ │  ← 2-column standard
│ └──────────────┘  └──────────────┘ │
├─────────────────────────────────────┤
│ Jog                                 │
│ Axis  [ X ][ Y ][ Z ]               │  ← segmented Picker
│ Step  [0.1][ 1 ][10 ][100] mm       │  ← segmented Picker
│ ┌──────────────┐  ┌──────────────┐ │
│ │     −        │  │      +       │ │  ← 60pt height, side-by-side
│ └──────────────┘  └──────────────┘ │
└─────────────────────────────────────┘
```

### 2.2 iPad (≥ regular width — `horizontalSizeClass == .regular`)

Two columns:

```
┌─────────────────────────────────┬─────────────────────────────────┐
│ Preheat                         │ Home                            │
│ ┌──────┬──────┬──────┬────────┐ │ ┌─────────────────────────────┐ │
│ │ PLA  │ PETG │ ABS  │ Cool   │ │ │   🏠 Home All               │ │
│ └──────┴──────┴──────┴────────┘ │ └─────────────────────────────┘ │
│  (4-up row, all visible)        │ ┌──────────────┬──────────────┐ │
│                                 │ │ Home XY      │ Home Z       │ │
│                                 │ └──────────────┴──────────────┘ │
├─────────────────────────────────┴─────────────────────────────────┤
│ Jog (full width)                                                  │
│ Axis [ X ][ Y ][ Z ]    Step [0.1][1][10][100] mm                 │
│ ┌────────────────────────┬────────────────────────┐               │
│ │           −            │           +            │               │
│ └────────────────────────┴────────────────────────┘               │
└───────────────────────────────────────────────────────────────────┘
```

Use `ViewThatFits` or `horizontalSizeClass` to switch layouts. No new breakpoints introduced.

### 2.3 Subgroup specifications

#### Preheat

- Fixed order: **PLA, PETG, ABS, Cool Down**; Cool Down is always shown.
- Each button shows: icon, material label (`.subheadline.weight(.medium)`), temperatures `H°/B°` (`.caption.monospacedDigit()`).
- Cool Down uses `pfSecondaryAccent` tint for icon + label to differentiate from heat actions.
- Tap → calls `PrinterService.setTemperatures(printerId:hotend:bed:)` with the locked preset values.
- On the Control tab's Heat segment the row is **PLA · PETG · ABS · More ·
  Cool down** (mockup v3). At XX Large and XXX Large it wraps to the three
  materials, then More + Cool down. At accessibility sizes each occupies a
  full-width row, with the material name above its intact temperature pair.
  More, the Cool down snowflake and both target editors scroll above the
  pinned Emergency Stop. The native
  More menu doesn't scroll, so at accessibility sizes each material item is a
  single line ("ASA  245° · 100°") and Custom… moves to the top of the menu. Elsewhere
  presets use a compact four-button row on standard text sizes, two columns at
  XX Large/XXX Large, and one column at accessibility sizes. Labels and
  temperature pairs remain visible; the snowflake keeps the full
  **Cool down** VoiceOver name. Hit targets remain at least 44pt.
- **No custom temp input. No long-press. No swipe.**

#### Home

- Three buttons in fixed order: **Home All, Home XY, Home Z**.
- Home All is `.prominent` (50pt) and full-width — it is the primary action.
- Home XY and Home Z are `.standard` (44pt), 2-up row.
- Tap → `PrinterService.home(printerId:axes:)` with `["X","Y","Z"]`, `["X","Y"]`, or `["Z"]`.

#### Jog

- Axis picker: SwiftUI `Picker(.segmented)` with X / Y / Z. Default selection: `X`.
- Step picker: segmented picker with `0.1`, `1`, `10`, `100` (display label `mm` outside the picker). Default: `1`.
- `−` and `+` buttons: 60pt height (taller than `.prominent`) because they are the most-tapped controls and benefit from generous targets. Side-by-side, equal width, 8pt gap.
- Tap `+` → `move(printerId, axis: selectedAxis, distanceMm: +selectedStep, feedrateMmMin: feedrate)`.
- Tap `−` → same with negated distance.
- Feedrate is selected by axis: 3000 for X/Y, 600 for Z. Caller-side constants — never shown in UI.

### 2.4 State variants per control

Every button supports five states. Visual treatment:

| State | Visual | Interaction |
| --- | --- | --- |
| **Default** | Full-color fill, label and icon at full opacity | Enabled, accepts taps |
| **Disabled (mid-print)** | Greyscale fill (`pfBackgroundTertiary`), label at 50% opacity, **diagonal stripe pattern** at 8% opacity overlay (color-blind cue per #15) | Not tappable; tap is swallowed silently. Lockout banner explains why. |
| **Capability missing** | **Control is removed from the layout entirely.** | n/a — graceful absence, no greyed slot, no tooltip. Surrounding controls reflow. |
| **Pending** | Label hidden, `ProgressView()` (small) centered. Button stays at full size. Tint: `pfAssigned`. Border thickens to 1.5pt. | Not tappable. All sibling buttons in the subgroup also disable for the duration to prevent burst-spam. |
| **Error** | Reverts to default appearance, but a 1.5pt `pfError` border is applied for 4 seconds, plus an inline banner appears below the subgroup. | Tappable (retry by tapping the same control again, or tap "Retry" in the banner). |

The **diagonal stripe pattern** on disabled state is the color-blind cue called out by #15. Implement as a subtle `LinearGradient` or `Canvas` overlay with 8% white-on-charcoal stripes at 45°. Greyscale alone is not enough — printing red/green colorblind users can mistake greyed for active.

---

## 3. Interaction Model

### 3.1 Single-flight queue (per subgroup)

Each subgroup has its own **single-flight in-flight slot**. While one command from a subgroup is pending, all other buttons in *that subgroup* are disabled. Other subgroups remain interactive. This prevents "Preheat PLA + Preheat ABS" stacked commands without freezing the whole panel.

Example: tapping **Preheat PLA** disables PETG/ABS/Cool Down until the command resolves; Home and Jog remain live.

**Why per-subgroup, not global?** Operators commonly preheat while jogging the bed for tramming. Global locking would feel slower than the printer.

### 3.2 Lifecycle (per command)

```
   tap
    │
    ▼
[ debounce 250ms ]   ← swallow accidental double-taps
    │
    ▼
[ optimistic? NO — UI does not show the new temp/position ]
    │
    ▼
[ button → Pending state, sibling buttons in subgroup disabled ]
    │
    ▼
[ POST /api/printers/{id}/{temps|home|move} ]
    │
    ├── 4xx/5xx ────────► [ Error state + banner + auto-clear pending ]
    ├── network failure ─► [ Error state + banner ]
    └── 200 OK
         │
         ▼
   [ wait silently for a matching post-dispatch printerupdated event ]
         │
         ├── matching event arrives ─────► [ Pending → Default, no text ]
         └── no matching event ──────────► [ stays Pending (spinner only) until the
                                            user leaves the detail screen; see
                                            "Embedding contract (#2521)" ]
```

**Debounce window:** 250ms (single trailing-edge debounce). Below 250ms feels sticky on iOS 17 button presses; above 400ms users start re-tapping.

**Pending → Default transition:** crossfade 150ms.

**No pending timeout or toast (#3496).** Pending and success are silent. A command that is accepted but never echoed in telemetry stays pending until the detail screen is left, which ends observation and releases it.

### 3.3 Error banner

Position: **directly below the affected subgroup**, full width, slides down 200ms. Anchored to the subgroup so the operator always sees which command failed.

```
┌─────────────────────────────────────┐
│ Home                                │
│ [Home All] [Home XY] [Home Z]       │
│ ┌───────────────────────────────┐   │
│ │ ⚠ Home Z failed: printer busy │ ← .pfError.opacity(0.12) fill,
│ │   [ Retry ]              [ × ]│    1pt .pfError stroke
│ └───────────────────────────────┘   │
└─────────────────────────────────────┘
```

- Banner shows the user-friendly server error (truncated to 80 chars; full text via VoiceOver).
- `Retry` re-issues the same command with the same payload.
- `×` dismisses the banner without retrying.
- Banner auto-dismisses after **8 seconds** if untouched.
- Only **one banner per subgroup** at a time; a new error replaces the previous.

### 3.4 Mid-print lockout

> Superseded by #3548: no banner renders. Controls are disabled or hidden and carry a VoiceOver hint only.

When `printer.state` is `.printing` or `.paused`:

- A single banner appears at the top of the section (above Preheat):
  ```
  ⓘ Controls disabled while printing. Pause and stop the job to regain control.
  ```
  Tone: `.pfWarning.opacity(0.10)` fill, `.pfWarning` icon, `.pfTextPrimary` body.
- All buttons enter **Disabled** visual state (greyscale + stripe pattern).
- Taps are absorbed silently — no toast spam.
- VoiceOver announces "Controls locked" once on focus entry.

The mid-print state is read from the same `printer.state` already wired into `PrinterDetailView`.

### 3.5 Capability gating

Capability is provided per printer (e.g., FlashForge omits `bedTemp`). When a capability is missing, the control is **removed from the layout**, not disabled. Implementation:

```swift
if printer.capabilities.contains(.bedTemp) {
    PreheatButton(.pla, hotend: 200, bed: 60)
}
```

If the entire **Preheat** subgroup loses all capabilities (no hotend, no bed), the Preheat header and its container are also hidden — surrounding subgroups reflow. The same logic applies to Home and Jog.

If all three subgroups are empty, the whole Controls section hides (same as offline). This is the only case where a printer is online but Controls is invisible — extremely rare and acceptable.

---

## 4. Accessibility

All controls must satisfy:

- **Touch target ≥ 44×44pt.** Already enforced by `ActionButtonStyle.standard` / `.prominent`. Jog `±` use 60pt.
- **Dynamic Type.** All labels use system text styles (`.subheadline`, `.caption`, etc.). Accessibility sizes collapse Preheat to one column and stack each heater's reading, target editor and Set/Off row. `ViewThatFits` also stacks heater editors when the inline row cannot fit.
- **VoiceOver labels and hints** on every control.
- **Color contrast ≥ 4.5:1** for text, ≥ 3:1 for icon-only. The dark theme `pfButtonPrimary` (#047857) on `pfButtonPrimaryText` (#fff) measures 4.6:1 — passes.
- **Reduce Motion** honored: pending crossfade and banner slide become instant when `accessibilityReduceMotion == true`.

### 4.1 VoiceOver script per control

| Control | Label | Hint | Traits | State announcement |
| --- | --- | --- | --- | --- |
| Preheat PLA | "Preheat for PLA" | "Sets hotend to 200 degrees, bed to 60 degrees." | `.button` | "Pending" / "Failed: <reason>. Double-tap to retry." |
| Preheat PETG | "Preheat for PETG" | "Sets hotend to 230 degrees, bed to 80 degrees." | `.button` | (same pattern) |
| Preheat ABS | "Preheat for ABS" | "Sets hotend to 245 degrees, bed to 100 degrees." | `.button` | (same pattern) |
| More (Control tab) | "More materials" | "Shows more preheat materials and a custom nozzle target." (while blocked: the actual reason, e.g. "Controls are locked while a print is active.", "Printer is offline." or "Another printer operation is still pending.") | `.button` (native `Menu`) | Menu items read "<material>" with "<nozzle>° · <bed>°"; "Custom…" focuses the Nozzle field |
| Cool Down | "Cool down" | "Turns off all heaters." with heater shutdown; otherwise "Sets hotend and bed to 0 degrees." (hotend-only: "Sets hotend to 0 degrees.") | `.button` | (same pattern) |
| Home All | "Home all axes" | "Homes X, Y, and Z." | `.button` | (same pattern) |
| Home XY | "Home X and Y" | "Homes X and Y axes only." | `.button` | (same pattern) |
| Home Z | "Home Z" | "Homes Z axis only." | `.button` | (same pattern) |
| Axis picker | "Jog axis" | "Choose X, Y, or Z axis to move." | (segmented `Picker` defaults) | Reads selected value |
| Step picker | "Jog step distance" | "Choose how many millimeters each tap moves." | (segmented `Picker` defaults) | Reads selected value with "millimeters" suffix |
| `+` button | "Jog forward" | "Moves <axis> positive <step> millimeters." (label is dynamic) | `.button` | (same pattern) |
| `−` button | "Jog backward" | "Moves <axis> negative <step> millimeters." | `.button` | (same pattern) |
| Lockout banner | "Controls locked while printing" | "Pause and stop the job to regain control." | `.staticText`, `.updatesFrequently` removed | Read once on focus |
| Error banner | "Error: <full server message>" | "Double-tap Retry to send the command again." | `.staticText` + adjacent `.button` for Retry | Read on appearance |

**Disabled controls** keep their label, append "disabled" trait, and the hint changes to "Disabled while printing."

**Hidden controls** (capability missing) are not in the accessibility tree — they don't read at all.

### 4.2 Focus order

VoiceOver swipe order: section header → lockout banner (if any) → Preheat header → 4 preheat buttons → Home header → 3 home buttons → Jog header → axis picker → step picker → `−` → `+` → error banner (if any).

---

## 5. Edge Cases

| Case | Behavior |
| --- | --- |
| Printer goes offline mid-pending | Pending button reverts to Default. Toast: "Connection lost." Section hides on next render once `isOnline == false`. |
| Printer transitions idle → printing while user is in Jog | All Jog controls flip to Disabled with stripe overlay; lockout banner slides in. Pending Jog command (if any) shows error "Job started — control released." |
| `printerupdated` event arrives but temps don't match request (printer rejected) | Treat as silent success — the operator may have changed presets manually; we don't fight the printer's reality. No banner. |
| Two operators control same printer | Server is single source of truth via `printerupdated`. UI only reflects events; no client-side merge logic. |
| User taps `+` 10 times quickly | First tap → Pending; taps 2–10 are debounced/dropped. After Pending clears, taps resume. **No queueing of jog deltas in v1.** |
| Capability list empty | Subgroup hidden. If all three subgroups empty, whole section hidden. |
| Section opens while command still pending from a previous detail-view visit | Pending state restored from in-memory `ControlsViewModel`. If app was backgrounded > 60s, pending is cleared (assume timed out). |
| Network 401 / token expired | Standard app-wide auth interceptor handles this; banner shows "Sign in again" with deep link to settings. |

---

## 6. SwiftUI Skeleton (for Hudson)

> Historical: the `PrinterControlsSection` skeleton below was deleted in #3542.

This is structure only — no business logic. Use existing services and view models.

```swift
struct PrinterControlsSection: View {
    @ObservedObject var vm: ControlsViewModel
    let printer: Printer

    var body: some View {
        guard printer.isOnline else { return AnyView(EmptyView()) }
        return AnyView(
            VStack(alignment: .leading, spacing: 16) {
                Text("Controls")
                    .font(.title3.weight(.semibold))
                    .foregroundStyle(Color.pfTextPrimary)

                if printer.isLocked {
                    LockoutBanner()
                }

                PreheatSubgroup(vm: vm, capabilities: printer.capabilities)
                Divider().background(Color.pfBorder)
                HomeSubgroup(vm: vm, capabilities: printer.capabilities)
                Divider().background(Color.pfBorder)
                JogSubgroup(vm: vm, capabilities: printer.capabilities)
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 12)
            .background(Color.pfCard)
        )
    }
}

struct PreheatSubgroup: View {
    @ObservedObject var vm: ControlsViewModel
    let capabilities: PrinterCapabilities

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Preheat").font(.headline).foregroundStyle(Color.pfTextPrimary)
            LazyVGrid(columns: [GridItem(.flexible(), spacing: 8),
                                 GridItem(.flexible(), spacing: 8)],
                      spacing: 8) {
                if capabilities.contains(.hotend) || capabilities.contains(.bed) {
                    PreheatButton(preset: .pla, vm: vm)
                    PreheatButton(preset: .petg, vm: vm)
                    PreheatButton(preset: .abs, vm: vm)
                    PreheatButton(preset: .coolDown, vm: vm)
                }
            }
            if let err = vm.preheatError { ErrorBanner(error: err, onRetry: vm.retryPreheat) }
        }
    }
}

struct JogSubgroup: View {
    @ObservedObject var vm: ControlsViewModel
    let capabilities: PrinterCapabilities

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Jog").font(.headline).foregroundStyle(Color.pfTextPrimary)
            Picker("Jog axis", selection: $vm.axis) {
                ForEach(JogAxis.allCases) { Text($0.label).tag($0) }
            }
            .pickerStyle(.segmented)

            Picker("Jog step distance", selection: $vm.step) {
                ForEach(JogStep.allCases) { Text($0.label).tag($0) }
            }
            .pickerStyle(.segmented)

            HStack(spacing: 8) {
                JogButton(direction: .negative, vm: vm)
                JogButton(direction: .positive, vm: vm)
            }
            .frame(minHeight: 60)

            if let err = vm.jogError { ErrorBanner(error: err, onRetry: vm.retryJog) }
        }
    }
}
```

**Helper enums** (Hudson decides exact ownership — model layer or view-local):

```swift
enum PreheatPreset { case pla, petg, abs, asa, tpu, pc, nylon, coolDown
    // Row: pla, petg, abs (rowMaterials) · More · coolDown.
    // More menu: asa, tpu, pc, nylon (menuMaterials), then "Custom…".
    var hotend: Double { ... }   // from `definition`: 200, 230, 245, 245, 220, 260, 250, 0
    var bed: Double { ... }      // 60, 80, 100, 100, 50, 110, 80, 0
    var label: String { ... }
}
enum JogAxis: String, CaseIterable, Identifiable { case x, y, z; var id: String { rawValue } }
enum JogStep: Double, CaseIterable, Identifiable { case p1 = 0.1, one = 1, ten = 10, hundred = 100; var id: Double { rawValue } }
```

---

## 7. Design tokens — quick reference

| Token | Value (dark) | Used for |
| --- | --- | --- |
| `pfCard` | `#0f172a` | Section + subgroup container |
| `pfBackgroundTertiary` | `#111827` | Disabled fill, secondary button fill |
| `pfBorder` | `#243145` | Divider, container border |
| `pfButtonPrimary` | `#047857` | Home All, primary CTAs |
| `pfButtonPrimaryText` | `#ffffff` | Primary CTA text |
| `pfTextPrimary` | `#e5e7eb` | Labels |
| `pfTextSecondary` | `#9ca3af` | Helper text, temp values |
| `pfTextTertiary` | `#6b7280` | Disabled text base |
| `pfAssigned` | `#22d3ee` | Pending tint |
| `pfError` | `#dc2626` | Error border, banner stroke |
| `pfWarning` | `#d97706` | Lockout banner |
| `pfSecondaryAccent` | `#1d4ed8` | Cool Down accent |

All listed tokens already exist in `mobile/PrintFarmer/Theme/ThemeColors.swift` — **no new tokens introduced**.

---

## 8. Open questions for follow-up issues

These are out of scope for v1 but worth filing now:

- Custom temperature input (deferred — see #283 "Out of Scope").
- Hold-to-jog (long-press auto-repeat) — would need feedrate UX and runaway protection.
- Macro buttons (e.g., "Tram bed", "Belt test") — separate epic.
- iPad-specific large-jog gesture controls — separate epic.

---

**Implementation handoff:** Hudson can build #284 (Preheat), #285 (Home), #286 (Jog) directly from §2, §3, §4, and §6. The `ControlsViewModel` shape is implied but Hudson owns its API.
