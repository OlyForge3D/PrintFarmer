# API Reference

Complete REST API and SignalR WebSocket documentation for PrintFarmer.

## Base URL

```
http://localhost:5245/api
```

## Authentication

All API requests require a Bearer token in the Authorization header:

```
Authorization: Bearer <token>
```

Tokens are obtained via login and typically stored in secure HttpOnly cookies.

Passkey login requires a currently active account; disabled accounts receive
neither an access token nor a refresh token. The main API checks persisted account
status on every bearer authentication, including SignalR connection requests.
Previously issued access tokens are rejected once the account is deactivated.
Recognized database/store failures are logged with their original exception and
fail authentication closed. Unrecognized or untyped infrastructure failures
propagate as server errors and never authorize the token. Caller cancellation
and unrelated programming errors also propagate rather than becoming
account-rejection responses.

Controller actions fail closed through a global authorization fallback policy.
Only explicitly reviewed actions opt out, including authentication and first-run
setup flows, health and capability probes, browser thumbnail resources, and
compatibility routes secured by service-specific API keys.

`GET /api/setup/bootstrap` is available without authentication only while no
administrator exists. Its response is limited to `{ "baseUrl": "..." }`, the
credential-free HTTP(S) deployment default used to pre-populate Spoolman in the
first-run wizard. URLs containing user information, query parameters, or
fragments are not returned. Once setup is complete it returns `404`; the full
Spoolman settings section remains authenticated at all times.

`POST /api/setup/initial-admin` requires a `bootstrapSecret` JSON property for
new installations. It must match the install-specific `Setup:BootstrapSecret`
configuration (`PFARM__Setup__BootstrapSecret`, at least 32 characters).
Missing or invalid proof returns `400` without creating a user or session.
The secret is not returned by any setup endpoint. A unique database claim and
the admin account commit in one transaction, so only one new account can win;
replay with different credentials returns `400`. Existing administrator
credentials retain idempotent authentication without bootstrap proof.
See [bootstrap configuration](GETTING_STARTED.md#first-administrator-bootstrap-proof).

`Security:DevModeBypassAuth` can bypass authorization for safe HTTP methods only
when the host environment is `Development`. The effective bypass state is logged
at startup, and a configured bypass is ignored in every other environment.

## Spoolman NFC tags

`POST /api/spoolman/tags/scan` resolves an NFC UID against Spoolman's persistent
tag mapping. It accepts `{ "uid": "E0040108662F6FBC" }` and optional
`format`/`payloadB64` fields. Scans are non-mutating: an unknown UID returns
null matches and does not create a tag binding or spool. A known UID resolves
to at most one spool or filament. Tag-link operations use the existing
`spoolman:admin` permission:

| Route | Request | Result |
| --- | --- | --- |
| `POST /api/spoolman/spools/{id}/tag` | `{ "uid": "E0040108662F6FBC" }` | `204` when linked |
| `DELETE /api/spoolman/spools/{id}/tag/{uid}` | — | `204` when unlinked |

CoreNFC UIDs are sent as uppercase hexadecimal in the byte order returned by
the platform. For ISO15693, this is the canonical E0-first UID; readers that
report a different order must normalize at their device boundary. UID identity
is separate from NDEF contents and spool/printer/tray context.

OpenPrintTag scans send only the payload from an
`application/vnd.openprinttag` NDEF MIME record as base64 with
`format: "openprinttag"`. The Scan API never creates a mapping implicitly;
unknown tags require an explicit link or a user-confirmed create-and-link flow.
Filament-linked tags open spool intake for that filament and retain their
filament binding. The iOS writer emits CBOR using the OpenPrintTag
specification source pinned at
[`060e420`](https://github.com/OpenPrintTag/openprinttag-specification/tree/060e420892d66c062c8af440c97701aab96bac79).
The specification has no separate wire-version field. OpenPrintTag writing is
for NFC-V/ISO15693 tags; legacy OpenSpool and prior PrintFarmer tag content
remain readable.

An attached Spoolman instance must provide the tag scan and link endpoints. An
older Spoolman deployment returns an explicit endpoint error; PrintFarmer does
not treat that failure as an unknown UID or silently fall back to embedded
payload identity.

## Response Format

All API responses use camelCase JSON (for TypeScript compatibility):

```json
{
  "id": "uuid",
  "name": "Printer Name",
  "isOnline": true,
  "createdAt": "2025-12-19T10:30:00Z"
}
```

Connection credentials and private service addresses are write-only configuration.
Printer, slicer, worker, queue, artifact, capability, and real-time response
contracts never return API keys, usernames, passwords, worker keys, internal
paths, backend endpoints, or private service URLs.

`GET /api/printers` includes `ipAddress` for each accessible printer when its
stored connection URL has a numeric IPv4 or IPv6 host. The value is only the
normalized address (IPv6 without brackets), never a URL, port, path, query,
fragment or embedded credentials. Hostnames are not resolved during list
requests; hostname-only, missing, invalid and non-HTTP(S) addresses return no IP
value. The field is independent of online status and does not restore the
suppressed `backendUrl`, `originalServerUrl` or credentials.

## User Printer-Control Preference

`GET /api/settings/user` returns the authenticated user's `printerControlMode`:
`"Guided"` (the default) or `"Expert"`. `PUT /api/settings/user` accepts the same
case-sensitive strings and the current concurrency revision (`rowVersion` or
`If-Match`). A request containing only the mode and revision preserves all other
settings; a stale revision returns `409`.

Omitting `printerControlMode`, or sending `null`, preserves the user's saved
choice, so older web/mobile clients can still save unrelated preferences.
Invalid strings and non-string JSON values are rejected. The preference belongs
to the account, not a printer or farm, and is stored on the backend so other
devices retrieve the same choice.

This field controls web guidance presentation only. It does not change motion
admission, permissions, firmware limits, concurrent-command coordination, or
emergency-stop behavior. Existing clients may ignore the additional response
property; no mobile implementation change is required.

## Page Tour Claims

`POST /api/settings/user/tours/{tourId}/claim` (authenticated, no request body)
records that the current account has been presented a page tour. `tourId` must
be one of the case-sensitive values `dashboard`, `printers`, `print-queue` or
`settings`; anything else returns `400` with `{ "message": "Unknown page tour." }`.

The response is `{ "tourId": "printers", "claimed": true }` only for the request
that creates the record. Every later or concurrent request for the same account
and tour returns `claimed: false`, so the first claim wins across devices. The
web client claims before auto-opening a tour in Guided mode and opens it only on
`claimed: true`; replaying a tour never calls this endpoint. The server stores
only the user and tour identifiers, without timestamps, and deletes them with
the account.

## Active print controls

`POST /api/printers/{id}/pause`, `/resume`, `/cancel`, `/emergency-stop`
and its alias `/stop` target the selected printer directly. Sign-in and
printer visibility are required, including for Out of Service printers.
Interactive users need no additional role, queue grant or Submit access.
API keys retain their route scopes. Desktop exchange tokens also require
Submit access for the key owner or an active farm-admin role in the database,
including for bulk cancel. A hidden or missing printer returns `404`.

The backend gets one request with a 20-second deadline. A `200` command
result such as `{ "success": true, "message": "Workshop: cancellation accepted; physical completion is not confirmed." }`
reports acceptance, not a physical observation. `502` indicates rejection;
`503`, a timeout or a lost response means the action may have happened.
This includes a failure to record the result after sending the command.
Check the printer before retrying. Never replay on reconnect.

### Physical completion

When the backend can report physical completion (currently Prusa Connect Local)
and the printer returned a command id, the command result also carries
`completion: { "printerId": "...", "ref": "...", "id": "..." }`. It is present whenever the
printer recorded a command id and delivery was accepted (`200`) or is unknown
(`503`), for example a contradictory response, or a failure to record the
result after sending. It is absent for other backends, for rejections, and for
an acceptance that did not include a command id. Job pause, resume and cancel
controls under `/api/job-queue` include the same `completion` field.

The server verifies the command itself; no browser or operator action is
needed. It treats the command as `pending` (accepted, not yet confirmed) until:

- `completed`: the printer moved into the requested state after the command was
  sent (paused for Pause, printing for Resume, stopped/idle/ready for Cancel).
  It must be seen outside that state first, at or after the send, so a printer
  already in the requested state does not confirm a new command. Only state
  from the endpoint the command was sent to counts; if the printer is repointed
  before the command reaches it, no `completion` is returned.
  The printer acknowledging the command is reported as `printerAccepted: true`
  but is not proof of its effect.
- `failed`: the printer or its host explicitly failed or refused the command.
  An explicit failure overrides any earlier verdict, including `completed`.
- `unknown`: no conclusive evidence within 90 seconds, a newer command was sent
  to the same printer first (`superseded`), or the server no longer holds the
  command, for example after a restart (`not_tracked`). The command may still
  have executed, so never present it as "not executed".

Each change is pushed to the printer's SignalR group as
`printcontrolcompletionchanged` with
`{ "status", "reason", "id", "printerId", "operation", "printerAccepted", "updatedAt" }`;
`id` matches `completion.id`.
`GET /api/printers/{printerId}/control-completions/{ref}` returns the same
object from server memory and contacts no printer. It needs the same printer
access as the control that issued the handle. Nothing resends the command or
polls. The `ref` is opaque, bound to that printer and its backend endpoint, and
expires after 24 hours. A raw provider command id, a reference for another
printer, an expired or tampered reference, or an inaccessible printer returns
`404`. Completion never gates Pause, Resume, Cancel or Stop.

Read `supportsEmergencyStop` from `GET /api/printers/{id}/backend-capabilities`
before offering `/emergency-stop` or `/stop`. It is true only for backends with a
native emergency stop (currently Moonraker and OctoPrint). When false, the route
sends no printer command and returns `503`. The broad `supportsControlOperations`
flag does not imply emergency stop.

If the backend accepts Cancel or Abort while a Start is still in flight,
`200` and `success: true` still acknowledge the request. The additional
`warningCode: "start_in_progress"` distinguishes this race from ordinary
acceptance. Single-control responses include `printerName` on this warning.
Show the named warning, for example: "Workshop accepted Cancel,
but a print may still start. Check the printer." The job remains assigned
until observation resolves the outcome. Bulk cancel counts the acceptance
and includes `itemId`, `warningCode` and `message` in `warnings` for that item.

The same delivery rules apply to active `POST /api/job-queue/{id}/cancel`
and `/abort-print`, `POST /api/job-queue-analytics/jobs/{id}/pause` and
`/resume`, and `DELETE /api/job-queue-analytics/jobs/{id}`. A fresh action
from an old print page can affect the **current print on that printer**.
For job controls, the `200`, `502` and `503` outcomes identify the targeted
printer in `printerName`. Use that name, never a cached assignment. For
missing or unusable names, lost responses and access denials, use "the
printer". A hidden target is not identified.
Single job results include `jobId`, `success`, `message`, `status` and `code`
(`accepted`, `rejected` or `unknown` for a backend response). Bulk cancel
reports per-item failures. Abort returns the matching job to the queue,
including when Pause settles first on the same print; Cancel does not.
After an unknown Abort, a cancellation notification alone is not proof.
The server checks [exact backend history](JOB_QUEUE_ARCHITECTURE.md)
without repeating the command. A matching history ID with a timestamp
before the print attempt does not confirm cancellation. Filename-based
IDs require the same known print start, not a later run of the file.
An endpoint edit during delivery or a recovery probe prevents Abort
from releasing the original print, even if the edit is reverted. After a
`start_in_progress` warning, proven cancellation of that same print
honors Abort (Queued) rather than Cancel (Cancelled). If an endpoint
edit supersedes Abort, only the original printer can resolve the uncertain
Start, and the superseded request no longer counts as Abort intent.
PrusaLink `STOPPED` allows that check but does not prove delivery.
History synchronization preserves the requeued job even after receipt
retention expires; a new run of the same file can still be imported.

For a waiting job, send `X-Queue-Only: true` and the reviewed `If-Match`
with `POST /api/job-queue/{id}/cancel`. This edit cannot send a hardware
command even if the job starts in the meantime. Queue permission, resource
access and revision checks still apply.

## Live printer access

Signed-in sessions need printer-group **View**, not Submit or `queue:start`,
for [live printer controls](PERMISSION_MODEL.md#live-printer-controls).
Hidden printers return `404`. Desktop API-key exchange tokens still need
`QueueStart`; a read-only key receives `403`. Device capabilities, validation
and command coordination still apply. Starting prints and changing settings
retain their existing permissions.

## Direct Manual Motion

Use `POST /api/printers/{id}/home`, `/homexy`, `/homez`, `/move`, or `/moveto`
for homing, relative jogging, and absolute positioning. These routes retain
authorization, printer-resource access checks, and database physical-actuation
coordination with print dispatch.

The response is the existing `CommandResult`, not an operation receipt.
`success: true` means ordinary backend acceptance, **not verified physical
completion**. The direct request has a five-minute timeout. Clients show pending
state only for that request and display errors, cancellation, and timeouts
explicitly. A lost response can mean the command was sent; never automatically
retry, replay after reconnect, or infer that motion stopped.

Interactive motion sends the native command without a preceding position,
homing, geometry, or clearance query. Firmware enforces its own motion rules.
Relative movement reflects native transport support; absolute movement is
advertised separately and is not inferred from verified geometry. PrusaLink
variants are checked with a read-only request to the legacy printhead endpoint:
a `405` identifies the legacy POST-only route, including PoorWSGI responses
without `Allow`; an explicit `Allow` must include POST. Buddy firmware
(including CORE One L) does not expose that endpoint, so Home and movement are
unavailable; legacy Raspberry Pi PrusaLink retains its native controls.
Discovery is bounded to three seconds. Definitive results are cached for one
minute per printer, URL, revision, configuration revision and credential
fingerprint; transient failures remain inconclusive and are not cached.
Definitive `404`/`405` command rejections return an unsupported-command `502`,
not an unknown-motion `503`. Lost responses still mean an unknown outcome and
must never be retried automatically. Automated/calibration protections remain
separate.

The detailed card and sidebar offer Relative and Absolute coordinate entry.
Tab/blur or Enter sends only the changed axis (`/move` for a relative distance,
`/moveto` for an absolute target); omitted axes stay untouched. All coordinate
fields and jog buttons require affirmative homing telemetry for the selected
axis. Unknown, malformed, or missing homing telemetry disables movement; known
X/Y homing does not enable Z. Neither position coordinates nor Home acceptance
prove homing. Home itself remains available when the native endpoint supports
it, even before axes are homed. Offline/disabled printers,
unsupported or unresolved movement capabilities, and a pending
command also disable entry. Escape and mode changes discard drafts.
Enter followed by blur never repeats a move. Submitted fields clear, so another
relative move requires a deliberate new edit; commands are never replayed.

[Emergency Stop](#active-print-controls) targets the selected printer even
if manual motion has finished and new work has started. It does not release
the manual motion owner's fence.

**Removed contract:** every `/api/printers/{id}/control-operations` admission,
receipt, current-state, and recovery route returns `404`. Printer DTOs no longer
include `physicalControl`, and `/hubs/printers` no longer publishes
`printercontroloperationupdated`. There is no motion-operation ID, journal,
receipt polling, or recovery UI. Historical audits are not a live receipt API.

Update React and iOS together with the API. Stop all old API instances and
workers before applying the provider migrations to avoid mixed writers.
See [direct-motion coordination and upgrades](JOB_QUEUE_ARCHITECTURE.md#direct-manual-motion-control).

## Printer Fan and Live Z-Offset Controls

`POST /api/printers/{id}/fan` accepts `{"speedPercent": 0}` through
`{"speedPercent": 100}`. `POST /api/printers/{id}/z-offset/adjust` accepts a
non-zero `offsetMm` from `-0.2` through `0.2`. Both use the existing
`CommandResult` response and require live printer access and backend support.
Adjustment is transient. Saving via `POST /api/printers/{id}/z-offset` still
requires `queue:start` even for a database-only save. Firmware saves also
require printer Submit access.

Check `supportsFanControl` or `supportsZOffsetAdjustment` before enabling each
control. Readback flags describe telemetry, not permission to send a command;
missing values display as unknown. These controls are currently implemented by
Moonraker. Printing and paused states use the active-print lease; other states
use direct coordination. Cached offline/unknown status does not veto a native
command; transport failure and backend rejection remain explicit errors.

Status DTOs and `printerupdated` events may include:

- `fanSpeedPercent`: Moonraker's `fan.speed` output duty (0–1) mapped to
  percent. This is not measured RPM; tachometer readings are not inferred.
- `liveZOffsetMm`: the reported Z component of
  `gcode_move.homing_origin`, in millimeters.
- `currentLayer` and `totalLayers`: actual counters from Moonraker
  `print_stats.info.current_layer` / `total_layer`, when the slicer emitted
  `SET_PRINT_STATS_INFO`, or SDCP's `currentLayer` / `totalLayer` status fields.

Unavailable, malformed, or unsupported readbacks are `null`; the API never
estimates layer counts from progress or position. When Moonraker's authoritative
status endpoint reports the printer offline, the composite status omits all
secondary job and live telemetry readbacks rather than mixing them with an
offline state.

## Runtime Speed and Flow Overrides

Read `GET /api/printers/{id}/backend-capabilities` before enabling controls:
`supportsSpeedFactorControl` and `supportsFlowFactorControl` are independent
operation flags, currently true only for Moonraker. Other backends report false
and reject writes with `501`; raw G-code support is not a substitute.

| Route | Body | Meaning |
| --- | --- | --- |
| `POST /api/printers/{id}/speed-factor` | `{"percent": 125}` | Speed multiplier 1.25, flow unchanged |
| `POST /api/printers/{id}/flow-factor` | `{"percent": 87.5}` | Extrusion multiplier 0.875, speed unchanged |

Both accept finite **1 through 200 percent**, inclusive, with at most two decimal
places; `100` restores the normal multiplier. These are conservative application
write limits, not firmware limits or a guarantee of print quality/safety on every
machine. Klipper accepts positive percentages without an upper bound. Readback
may legitimately exceed the application's write range after an external change;
do not clamp it or infer a default. No profile/configuration is saved.

Writes require live printer access. Non-printing states use the existing
direct actuation barrier; `printing`
and `paused` use the active-print barrier. Existing queue ownership/fence checks
still apply, including rejection of an externally started job without a local
active attempt. The UI retains enabled/non-maintenance affordances.

`200 {"success":true}` means the backend acknowledged **that single command**,
not that the factor was subsequently observed. Never optimistically replace live
values with the requested value. The two routes are intentionally separate:
there is no atomic two-factor update or claim that both succeeded.

| Status | Meaning |
| --- | --- |
| `400` | Missing, malformed, non-finite, out-of-range or over-precision percent; no command |
| `401` / `403` | Not signed in / missing Desktop `QueueStart` scope; no command |
| `404` | Missing printer or insufficient resource access; no command |
| `409` | Ownership/fence conflict; no command |
| `501` | Unsupported operation; no command |
| `503` | Offline/unavailable, or an unconfirmed/failed/timed-out backend command |

Validation/unsupported failures use ProblemDetails; command/state outcomes use
the existing `CommandResult` envelope. A `503` after dispatch can mean an unknown
physical outcome; inspect status and the printer before retrying. Automatic
retries can overwrite another operator's update.
Backend-owned timeouts return the same `503` unknown-outcome envelope without
retrying; actual caller cancellation still propagates as cancellation.

`GET /api/printers/{id}/status`, detail/fast/complete snapshots and the existing
lowercase `printerupdated` event add:

```json
{
  "speedFactorPercent": 125,
  "flowFactorPercent": 87.5
}
```

Both are nullable numbers. New payloads explicitly send `null` when unknown,
malformed, disconnected or unsupported, so clients can clear stale observations.
Older servers can omit either field: treat absence as unknown on an initial
snapshot, not 100. Existing `speedMultiplier` is unchanged and is not this
contract. A client reconnect must re-subscribe with `SubscribeToPrinterAsync` /
`SubscribeToPrintersAsync`, or invoke `RequestPrinterStatus`, to replay cached status.

Moonraker subscribes to all `gcode_move` fields. Partial notifications preserve
each omitted factor independently; invalid reported fields clear only that
factor. Transport loss, Klippy restart and re-subscription invalidate prior
observations until fresh readback. HTTP fallback queries both fields. HTTP
refresh/fallback observations also become the baseline for subsequent
factor-free notifications. Older in-flight HTTP reads cannot overwrite newer
factor observations or invalidations.
Changes from Mainsail, macros, tool changes and other operators use the same authoritative
pipeline; command submission itself never fabricates telemetry.

### Web tuning controls

The detailed printer card and printer sidebar expose independent **Speed %**
and **Flow %** sliders in a collapsible **Tuning** group only when their respective operation capability is
explicitly true for that printer. Older servers and unsupported backends hide
them. Online, enabled/non-maintenance status is required;
printing state and live readback are not prerequisites. The server remains authoritative
for printer visibility and active-print queue ownership/fences.

Each row separates **Observed** readback from the selected slider value.
Unknown or explicitly cleared telemetry displays **Unknown**, never an assumed
100%; external observations outside the write range are shown unchanged.
Sliders show their 1-200% endpoints and accept 0.01% increments. Releasing a mouse,
touch or pen drag sends its final value once; intermediate movements do not send.
Keyboard adjustments commit on key release, or blur for an unfinished keyboard
edit. Escape or pointer cancellation discards the edit. There are no Apply
buttons. Speed and flow remain separate operations.
An acknowledgement does not change the observed value. Reconnects and
printer/server/identity changes discard old observations and drafts until fresh
status arrives. Live external changes update the observation, not an unsent edit.

Writes are not automatically retried or queued for a later connection.
An HTTP `401` never replays a runtime override, including after successful
token renewal or a switch to another signed-in operator. Authentication may
renew for future requests; the failed command still requires a fresh,
deliberate slider adjustment after reviewing the printer and current value.
For failures, especially `503`/timeouts with an unknown physical outcome, inspect
the live readback and printer before deliberately applying another value.
These overrides affect the current runtime, not a saved slicer profile; reverting
the percentage cannot repair print damage already caused by an unsuitable value.

Verified upstream mapping: `M220 S<percent>` controls speed,
`M221 S<percent>` controls extrusion; public `gcode_move.speed_factor` and
`gcode_move.extrude_factor` are unitless multipliers converted by multiplying
by 100. The public speed factor is **not** Klipper's internal minutes/seconds
conversion. Sources: [Klipper gcode_move implementation](https://github.com/Klipper3d/klipper/blob/master/klippy/extras/gcode_move.py)
and [Klipper status reference](https://www.klipper3d.org/Status_Reference.html#gcode_move).
Mocked transport/SignalR regression coverage does not replace real-printer
verification; no hardware verification is claimed.

## Print job objects

`GET /api/printers/{id}/printjob/objects` returns the active print's labelled
parts in report order. It requires printer view access. A missing or inaccessible
printer returns `404`; unavailable metadata yields an empty `objects` list.

```json
{
  "printerId": "6b68328f-6495-4d32-8a2d-784119e59a02",
  "jobName": "benchy.gcode",
  "runId": "49551fba-156e-4d34-bfa0-38fd83fad64e",
  "jobStartTime": 123.5,
  "printableArea": {
    "source": "BuildVolume",
    "polygon": [{"x":0,"y":0},{"x":300,"y":0},{"x":300,"y":300},{"x":0,"y":300}]
  },
  "objects": [
    {
      "name": "benchy_hull", "isCurrent": true, "isExcluded": false,
      "center": {"x":50,"y":50},
      "polygon": [{"x":25,"y":35},{"x":75,"y":35},{"x":75,"y":65},{"x":25,"y":65}]
    }
  ]
}
```

`runId` is the managed dispatch attempt ID, or the active job ID for a
legacy job without a dispatch attempt. `jobStartTime` is the printer's
`print_stats.start_time` when reported. Discard the selection and skipped
state when either changes, even when the file name is unchanged.
`center` and `polygon` are optional XY coordinates in printer millimetres.
Moonraker reports them via `exclude_object` or file metadata. Use a dot if
only the centre is known and keep unpositioned objects in the list.
`printableArea.source` is `PrintableArea` for a configured outline or
`BuildVolume` for a rectangle with a known origin and positive dimensions.
The rectangle is omitted if a point is more than 2 mm outside it. Without
`printableArea`, fit the objects without implying a plate boundary.

The map and list select only. Confirm with the full reported name and the
identity from the original snapshot, not the map number or truncated label:
`POST /api/printers/{id}/printjob/objects/exclude`

```json
{"name":"benchy_hull","jobName":"benchy.gcode","runId":"49551fba-156e-4d34-bfa0-38fd83fad64e","jobStartTime":123.5}
```

An identity mismatch or unverifiable run returns `409` without sending a
skip. Reload the objects and select again. A printer-side print without
an active PrintFarmer job still fails the existing active-print check.
Legacy name-only requests remain supported but cannot detect stale choices.

## Printer Sensors and Fans

Status DTOs (`GET /api/printers/{id}/status`) and every `printerupdated`
SignalR event carry a backend-neutral `sensors` array. It is always present;
backends that do not publish sensors send `[]`. Existing fields such as
`fanSpeedPercent` and the `/fan` endpoint are unchanged.

The React sidebar and detailed printer card share functional disclosures:
**Temperatures** combines the existing Hotend/Bed controls and presets with
additional heater/sensor rows (Power, Actual, Target). Power is shown only when
reported, never inferred from heater state. Mapped primary heater readings appear
once; extra nozzles and independent temperatures are retained. **Miscellaneous**
contains only outputs with a writable descriptor; it is hidden when none exist.
Read-only nonthermal sensors are hidden, while environmental measurements stay
with their thermal sensor row under **Temperatures**. Filament sensors are hidden
from the web UI, including writable monitoring switches; their telemetry and
targeted API contract are unchanged.

Writable sensor numbers apply a valid changed value on Tab/blur or Enter.
Enter followed by blur sends one command; Escape cancels. Invalid, unchanged and
disabled values do not send commands. Errors roll back optimistic values and show
an explicit notification. Sensor writes require live printer access,
sensor-control capability, an enabled online printer and an available sensor with
a writable descriptor. `Enabled` writes use JSON booleans, not numeric 0/1;
other writable quantities use numbers. Empty optional sections are hidden,
including when a telemetry-capable printer reports no sensors; no placeholder
message is rendered.

```json
{
  "id": "fan part",
  "displayName": "Part fan",
  "kind": "Fan",
  "fanRole": "PartCooling",
  "readings": [
    { "quantity": "FanSpeed", "value": 65, "unit": "Percent" }
  ],
  "available": true,
  "lastUpdated": "2026-10-16T20:00:00Z",
  "writable": [
    { "quantity": "FanSpeed", "min": 0, "max": 100, "step": null, "unit": "Percent" }
  ]
}
```

- `kind`: `Other`, `Nozzle`, `Bed`, `Chamber`, `Mcu`, `Host`, `Ambient`,
  `FilamentRunout`, `Fan`. Fans use `kind: "Fan"` plus `fanRole`
  (`Other`, `PartCooling`, `Hotend`, `Controller`, `Chamber`, `Auxiliary`);
  `fanRole` is omitted for non-fan entries.
- `quantity`: `Other`, `Temperature`, `TargetTemperature`, `Humidity`,
  `Pressure`, `Gas`, `FanSpeed`, `FanRpm`, `Power`, `FilamentDetected`, `Enabled`,
  `MeasuredMinTemperature`, `MeasuredMaxTemperature`.
- `unit`: `None`, `Celsius`, `Percent`, `HectoPascal`, `Ohm`, `Rpm`, `Watt`.
- `value` is a bare JSON number or boolean. All enums are strings.
- A target-temperature descriptor can set `allowZero: true`: accepted values are
  exactly zero (heater off) or the advertised inclusive interval and step.
  A positive heating minimum never prevents a safe-off command.

The server normalizes every list: at most 64 sensors, at most 16 readings and
16 writable descriptors per sensor, ids of 1–128 characters, duplicates
removed (last wins, one reading/descriptor per quantity), non-finite values
dropped, and entries ordered by `id`. `Hotend` and `Controller` fans are
firmware-managed and are always read-only, regardless of `kind`.

Each `printerupdated` event carries the complete current list. Internally, a
status update that does not report sensors keeps the cached list, while a
reported list (even `[]`) replaces it. Backends may also deliver partial sensor
updates; omitted sensors and readings keep their last values, and omitted
`displayName`, `fanRole`, `lastUpdated`, and `writable` keep their previous
values. The last advertised writable descriptors remain usable without a fresh
measurement; unavailable readings do not revoke native control support. A
sensor-only or availability-only change still emits
`printerupdated`. When a printer goes offline, all entries are kept with
`available: false`. `SubscribeToPrinter`, `SubscribeToPrinters`, and
`RequestPrinterStatus` replay the cached snapshot (including sensors), so
reconnecting clients never need a separate sensor endpoint.

Capabilities expose `supportsSensorTelemetry` and `supportsSensorControl`.
Both default to `false` and are only `true` for backends that opt in.

### `POST /api/printers/{id}/sensors/{sensorId}`

Sets one writable quantity: `{"quantity": "FanSpeed", "value": 40}`. Requires
live printer access. It uses the same lease rules
as `/fan`: cached offline/unknown status does not block the command. The
request is checked against the sensor's advertised `writable` descriptors
before any command is sent:

| Status | Reason |
|---|---|
| `200` | Backend confirmed the command (`CommandResult`). |
| `400` | Missing body, wrong value type, or a value outside the advertised range/step (including `allowZero`). |
| `404` | Printer not found or not accessible. |
| `409` | Unknown sensor, read-only sensor, or quantity not writable. |
| `501` | Backend does not support targeted sensor control. |

Errors use `application/problem+json`. Sensor ids are matched exactly
(case-sensitive).

The iOS shared controls lease ends when the sensor command request settles.
An acknowledgment does not require matching readback and does not replace
observed values or prove physical completion.

#### Moonraker (Klipper) mapping

Moonraker advertises both sensor capabilities. Sensor ids are the Klipper object
names (for example `temperature_sensor chamber`), so they stay stable across
reconnects. Objects are re-enumerated on reconnect and `notify_klippy_ready`;
removed objects and all objects during a Klippy disconnect are reported with
`available: false`. While the WebSocket subscription is degraded to HTTP polling,
broadcasts report the last known sensors with `available: false` if HTTP
polling cannot obtain a sensor snapshot. Successful fallback polls authenticate
object-list and full status/configuration queries and publish fresh, mapped
sensors; a failed query preserves the previous list as unavailable, not live.
The next WebSocket status update restores its own tracked availability.

Before initial subscription and after object rediscovery, PrintFarmer explicitly
queries `configfile.settings` with the printer's configured authentication and
loads the validated bounds into the live sensor tracker. Subscription responses
may omit these static settings; subsequent temperature/fan deltas retain the
loaded limits rather than replacing HTTP-populated controls with read-only rows.
Disconnect, shutdown and rediscovery invalidate old limits. Configuration reads
are bounded to five seconds; HTTP errors, malformed responses or timeouts are
logged and leave heaters read-only without blocking live readings. A subsequent
connection or rediscovery reads configuration again. Model defaults and another
printer's bounds are never substituted. Writes use the known descriptor for
typed input validation, then send one command without rediscovery; Klipper
validates the current object and configured limits at execution time.

`activeExtruderId` identifies the physical `extruder`/`extruderN` represented by
the primary Hotend readings and controls. It follows `toolhead.extruder`, not
an assumed tool zero. The other extruders remain individually addressed rows.
Unknown active identity clears primary readings, not the native primary control.
Primary writes use `M104`, so Klipper resolves the active extruder at execution.
Omitted fields in Klipper deltas retain their previous values; explicit null or
invalid readings clear that field. Safety timestamps belong to each measured
field; an unrelated fan update does not refresh heater evidence.
The JSON serializer omits null fields: a complete Moonraker `sensors` snapshot is
authoritative for its accompanying primary heater fields, so missing primary
numbers clear the web display rather than restoring older API/sidebar values.
Missing active identity on a Moonraker response means unknown, not tool zero.
Updates without a complete sensor snapshot and other backends retain their
existing partial-update merge behavior.

| Klipper object | Kind / role | Readings | Writable |
|---|---|---|---|
| `extruder*`, `heater_bed` | `Nozzle` / `Bed` | temperature, target, power | named `TargetTemperature` within configured bounds; zero turns off |
| `heater_generic <name>` | name hint, else `Other` | temperature, target, power | `TargetTemperature` within configured `min_temp`/`max_temp` |
| `temperature_sensor <name>` | `Mcu`/`Host` from `sensor_type`, else name hint | temperature, measured min/max, humidity, pressure, gas | — |
| `temperature_fan <name>` | `Fan` / `Chamber` by name hint, else `Auxiliary` | temperature, target, speed, rpm | `TargetTemperature` within configured `min_temp`/`max_temp` |
| `fan` | `Fan` / `PartCooling` | speed, rpm | `FanSpeed` 0–100 (`M106`) |
| `fan_generic <name>` | `Fan` / `Chamber` by name hint, else `Auxiliary` | speed, rpm | `FanSpeed` 0–100 (`SET_FAN_SPEED`) |
| `heater_fan`, `controller_fan` | `Fan` / `Hotend`, `Controller` | speed, rpm | — (firmware-managed) |
| Vendor-specific `*_fan` objects | `Fan` / name hint, else `Auxiliary` | speed, rpm | — |
| `filament_switch_sensor`, `filament_motion_sensor` | `FilamentRunout` | filament detected, `Enabled` (booleans) | `Enabled` via `SET_FILAMENT_SENSOR` |
| Other objects with `temperature`/`humidity`/`pressure`/`gas` | name hint, else `Other` | those fields | — |

Name hints: `chamber`, `enclosure`, or `exhaust` map to `Chamber`; `ambient`
maps to `Ambient`. Writes require a safe Klipper identifier, a known writable
descriptor, and a valid typed value. They do not re-enumerate objects before
sending; Klipper resolves the object and current bounds.
Temperature controls require finite configured sensor limits, exclude negative
targets, and intersect those limits with `target_min_temp`/`target_max_temp`
when a Klipper fork reports separate target limits. Invalid or conflicting
limits make the control read-only.
Gas is raw resistance in ohms, not an air-quality score. Wrapper objects such as
`bme280 <name>` are excluded when their `temperature_sensor <name>` wrapper
already reports the same physical sensor.
Measured temperature extrema remain available in the API but are omitted from
the web sensor rows to keep the controls compact.

Manual target edits and presets are available while printing or paused on
backends with `supportsTemperatureControlDuringPrint`. Permissions, valid
inputs, native capability and command-lease checks still apply; cached
readback/online status is not an additional API admission requirement.

### `POST /api/printers/{id}/heaters/off`

Requires live printer access and `supportsHeaterShutdown`.
Moonraker sends `TURN_OFF_HEATERS`, including all extruders, the bed and generic
chamber heaters. It does not turn off automatic cooling fans or temperature fans.
This operation is available while printing or paused, using the active command
lease. Unsupported backends return `501`; transport failures or unconfirmed
outcomes return `503`, and ownership/fence conflicts return `409`.

This is distinct from `/temps` with zero targets: ordinary zero targets affect
only the addressed primary heater/bed, never every heater. Successful commands
report backend acceptance, not verified cooling or physical completion.

### `GET /api/printers/{id}/temperature-history`

Requires View access to the printer (`404` otherwise). Returns the recent nozzle,
bed and chamber history the printer keeps itself, so the Focus chart is
continuous when it opens. Moonraker supplies `server.temperature_store` (about 20
minutes at one sample per second). Backends that keep no history, or a printer
whose store cannot be read right now, return the empty result below, never an
error. Responses are not cached.

```json
{
  "latestSampleAtUtc": "2026-10-30T14:00:00Z",
  "sampleIntervalMilliseconds": 1000,
  "series": [
    {
      "sensorId": "extruder",
      "displayName": "Extruder",
      "kind": "Nozzle",
      "temperatures": [212.4, 212.9, null],
      "targets": [215, 215, null]
    }
  ]
}
```

Each series is right-aligned on `latestSampleAtUtc`: sample `i` of `n` was taken
`(n - 1 - i) * sampleIntervalMilliseconds` before it. `temperatures` and `targets`
are oldest first; `null` marks a moment the printer recorded no value, and
`targets` is empty for a sensor without one. `sensorId` and `displayName` match
the live `sensors` entries. With no history the result is
`{"latestSampleAtUtc": null, "sampleIntervalMilliseconds": 0, "series": []}`.

## API Contract and Calibration Capabilities

### Contract negotiation

The minimum supported API contract is `1.0`. Capability requests can negotiate
the contract with either:

```http
X-PrintFarmer-Api-Contract-Version: 1.0
```

or:

```http
GET /api/system/capabilities?apiContractVersion=1.0
```

Clients that omit negotiation retain backward-compatible behavior. Capability
responses include:

```http
X-PrintFarmer-Api-Contract-Version: 1.0
X-PrintFarmer-Minimum-Supported-Api-Contract-Version: 1.0
```

`X-PrintFarmer-Minimum-Api-Contract-Version` is retained as a compatibility
alias. An invalid or older requested version returns `426` with the stable
problem code `client_upgrade_required`. `/api/version` remains the
OctoPrint-compatibility contract and is not used for PrintFarmer negotiation.

### Public platform capabilities

`GET /api/system/capabilities` is anonymous and publicly cacheable for 30
seconds. It reports deployment-level configuration and health without
caller-specific permissions:

```json
{
  "serverVersion": "1.0.0",
  "apiContractVersion": "1.0",
  "minimumSupportedApiContractVersion": "1.0",
  "calibrationApiVersion": "1.0",
  "calibrationSchemaVersion": "1.0",
  "slicingConfigured": true,
  "slicingOperational": false,
  "calibrationContextEnabled": true,
  "calibrationPersistenceEnabled": true,
  "calibrationSyncEnabled": true,
  "calibrationPhotosEnabled": true,
  "calibrationProfileHistoryEnabled": true,
  "calibrationSlicingEnabled": false,
  "calibrationArtifactPromotionEnabled": false,
  "calibrationQueueEnabled": false,
  "calibrationJobBoundBedClearEnabled": false,
  "calibrationEventsEnabled": false,
  "supportedFirmwareFamilies": ["Klipper"],
  "supportedGcodeDialects": ["Klipper"],
  "supportedSlicerEngines": [
    {
      "type": "OrcaSlicer",
      "distribution": "upstream",
      "version": "2.4.2",
      "supported": true
    }
  ],
  "calibration": {
    "contextImplemented": true,
    "commandsImplemented": true,
    "queueIntegrationImplemented": true,
    "eventStreamImplemented": true,
    "operational": true
  },
  "routes": {
    "systemCapabilities": "/api/system/capabilities",
    "calibrationCapabilities": "/api/calibration/capabilities",
    "printers": "/api/printers",
    "calibrationProjects": "/api/calibration-projects",
    "calibrationSync": "/api/calibration-sync/changes",
    "calibrationImports": "/api/calibration-imports/legacy-v4",
    "sliceJobs": "/api/slice",
    "sliceJob": "/api/slice/{id}",
    "jobArtifact": "/api/artifacts/job/{jobId}",
    "gcodePromotions": "/api/gcode-promotions",
    "gcodePromotion": "/api/gcode-promotions/{operationId}",
    "printerHub": "/hubs/printers",
    "slicerRegistryHub": "/hubs/slicer-registry",
    "slicerProgressHub": "/hubs/slicers"
  },
  "healthyCompatibleWorker": {
    "available": false,
    "healthyCount": 0,
    "availableSlots": 0,
    "engine": "OrcaSlicer",
    "requiredVersion": "2.4.2",
    "supportedVersions": ["2.4.2", "2.5.0"],
    "observedVersions": ["2.6.0"],
    "versionPolicy": "allow-list",
    "distribution": "upstream"
  },
  "unavailableReasons": [
    {
      "feature": "slicing",
      "code": "slicer_version_unsupported",
      "message": "Observed upstream OrcaSlicer version(s) 2.6.0; configured supported version(s): 2.4.2, 2.5.0."
    }
  ]
}
```

`slicingConfigured` means slicing is enabled in configuration and the worker
registry holds at least one enabled worker with a registry-issued credential.
`slicingOperational` additionally requires reachable slicer persistence,
artifact storage, and a fresh enabled upstream OrcaSlicer worker whose version
appears in the bounded `Calibration:SupportedSlicerVersions` allow-list and
which has available capacity. `requiredVersion` retains the first configured
version for older clients. `supportedVersions` reports the complete policy,
`observedVersions` reports fresh upstream worker versions, and `versionPolicy`
is `allow-list`. Calibration context is operational when the caller can
reach the upstream OrcaSlicer profile resolver. The monolith advertises
and serves that context; a split API without a caller-reachable resolver
advertises it as non-operational. Candidate listing remains available because
it uses API-owned printer metadata and does not resolve profiles. Selecting a
printer for context returns a typed `503 profile_service_*` failure when the
resolver cannot complete the single profile-triple request. Persistence, synchronization, private
photos, and immutable generated-profile history are implemented independently.
`calibrationSlicingEnabled` is computed, never constant: it additionally
requires a healthy worker that attests its pinned OrcaSlicer binary digest and
container digest, plus a resolvable stored-model path. Promotion, queue, and
event-streaming feature flags remain false. Routes are canonical
same-origin paths and never disclose internal service addresses.

### Canonical slice contract

`POST /api/slice` is the single production slice submission contract, with
`/api/slice/{id}`, `/api/slice/claim`, `/api/slice/{id}/progress`,
`/api/slice/{id}/renew-lease`, `/api/slice/{id}/model`,
`/api/slice/{id}/artifacts`, `/api/slice/{id}/complete` and
`/api/slice/{id}/fail` completing the lifecycle.

- `slicerEngine` is a validated string name; the only engine used for
  calibration work is `OrcaSlicer`. An unrecognized value returns `400`
  `invalid_slicer_engine` and is never coerced to a default engine.
- Model bytes are referenced by stored `model3DId` and streamed through
  `GET /api/slice/{id}/model`. A caller-supplied model URL is never
  dereferenced for a job that carries a stored model identity.
- `correlationId` and `checksum` are unique per owner and project. A duplicate
  returns `409 slice_job_duplicate`; jobs without either value are unaffected.
- Worker mutations require `X-Worker-Key`, `X-Worker-Id`, `X-Worker-Lease` and
  `X-Worker-Fence`. A wrong worker or job returns `403`; an expired lease,
  replaced lease token or stale fencing token returns `409` with
  `lease_expired`, `lease_conflict` or `stale_fencing_token`.
- Artifact uploads must declare `kind`, a 64-character hexadecimal `sha256`,
  and `sizeBytes`. A missing or malformed digest returns `400`
  `artifact_hash_invalid`; a content mismatch returns `400`
  `artifact_hash_mismatch` or `artifact_size_mismatch`. No rejected upload
  creates an artifact row.
- Completion returns the canonical authenticated download route
  `/api/artifacts/{artifactId}`. It verifies profile digests against native
  profiles delivered with the claim, or records all three worker-computed
  digests when a legacy named selection is resolved inside the worker.

The optional `/artifacts/*` static-file middleware is disabled by default with
`ArtifactStorage:EnableStaticServing=false`. Keep it disabled to preserve the
authenticated artifact download contract.

The `/api/slicer/slice`, `/api/slicer/slice-model/{modelId}` and
`/api/slicer/jobs` routes are superseded. They keep working for existing
non-calibration callers and return `Deprecation`, `Sunset` and successor `Link`
headers, but they carry no model identity, resolved profile snapshot or lease
fencing and must not be used for calibration work.

### Artifact promotion contract

`POST /api/gcode-promotions` promotes one completed slicer artifact into the
G-code library. It requires `slicing:promote` and an `Idempotency-Key` header
that becomes the durable operation key.

- The request references the artifact by identity only: `sourceArtifactId`,
  `sourceSliceJobId`, `expectedSha256`, `expectedSizeBytes` and optional
  `sourceWorkerId`, `calibrationProjectId`, `calibrationAttemptId` and
  `calibrationOrchestrationId`. Content is never uploaded by the caller.
- The server verifies job ownership, artifact/job/worker lineage, terminal job
  status, artifact kind, media type, size and SHA-256 before copying anything.
  Failures return `403 resource_forbidden`, `409 artifact_job_mismatch`,
  `409 artifact_worker_mismatch`, `409 calibration_lineage_mismatch`,
  `409 slice_job_not_completed`, `409 artifact_hash_mismatch`,
  `409 artifact_size_mismatch`, `422 unsupported_artifact_kind` or
  `422 unsupported_artifact_media_type`.
- Bytes are streamed server side into the library and re-verified while copying.
  The promoted file keeps immutable lineage: source artifact/job/worker,
  project/attempt/orchestration, operation and correlation identifiers,
  specification/model/profile/content digests, engine/distribution/pinned
  version/container digest, firmware family, G-code dialect, generator identity
  and a calibration manifest. No storage path, private URL or credential is
  stored or returned.
- A new promotion returns `201`; an exact replay returns `200` with
  `X-Calibration-Replayed: true` and the same `gcodeFileId`. The same operation
  key with a different payload returns `409 idempotency_payload_mismatch`.
  Promotion is also deduplicated by source artifact and content digest, so a
  second operation key for the same bytes replays the original result.
- The `Idempotency-Key` header is owner-scoped: two owners may use the same key
  without conflicting, because the persisted promotion identity is derived from
  the owner scope and the key. The internal scope is never returned. A promotion
  that loses a durable write race against a concurrent promoter of the same
  identity returns `409 promotion_conflict` rather than a server error.
- `GET /api/gcode-promotions/{operationId}` returns the durable result, or
  `503 promotion_operation_incomplete` while the outcome is not committed yet.
  A farm administrator resolving a key that several owners reused receives
  `409 promotion_operation_ambiguous` instead of an arbitrary owner's promotion.
- When artifact routing, library storage, the promotion checkpoint store or the
  reconciler is unavailable — for example in a split deployment where the slicer
  module does not run in the API process — promotion returns
  `503 promotion_dependency_unavailable` and
  `calibrationArtifactPromotionEnabled` stays `false`.
- Source artifact cleanup skips artifacts whose promotion outcome is not durable
  yet. Promoted G-code is an independent copy and survives artifact cleanup with
  its lineage intact.

### Effective calibration capabilities

`GET /api/calibration/capabilities` requires a PrintFarmer JWT. Unscoped
OctoPrint-compatible API keys cannot authenticate this route. The response has
the platform capability shape plus:

- `effectivePermissions`: only the caller's effective `resource:action`
  permissions;
- `effectiveCapabilities`: permission- and dependency-gated operations;
- model and photo limits, accepted MIME types, and export formats;
- non-secret compatible-worker counts and structured unavailable reasons.

The response uses `Cache-Control: private, max-age=15` and
`Vary: Authorization`. Current foundation versions are API `1.0`, calibration
API `1.0`, and calibration schema `1.0`.

### Calibration foundation permissions

| Resource | Actions |
|---|---|
| `calibration` | `create`, `read`, `update`, `delete`, `generate`, `publish` |
| `queue` | `read`, `write`, `start`, `cancel`, `acknowledge-bed-clear`, `reconcile` |
| `slicing` | `submit`, `read-artifact`, `promote` |
| `dispatch-settings` | `manage` |

Protected routes return `401 authentication_required` without authentication
and `403 permission_denied` when the action is missing. Ownership and farm
scope are checked after permission checks; identifier-based direct and binary
reads cannot bypass them. The `farm_admin` bypass is explicit and audited.
Ordinary users receive no calibration-foundation permissions implicitly.

### Desktop API keys and calibration permissions

A **Desktop**-purpose API key can be issued with explicitly selected calibration,
slicing, and queue scopes. Exchanging it (`POST /api/auth/api-key/exchange`)
yields a short-lived JWT carrying one `permission` claim per selected scope, so
it reaches the routes above through exactly the same permission check as a login
session. The exchange request body is unchanged (`{ "apiKey": "..." }`).

Key properties:

- **Opt-in only.** Each scope maps to exactly one permission. `ModelRead`,
  `ModelWrite`, and `LibrarySync` map to none, so every key issued before these
  scopes existed — including any stored as the frozen aggregate `All` (`7`) —
  yields zero calibration, slicing, and queue permissions. Scopes are immutable
  and rotation preserves them, so **using them requires issuing a new key**.
- **Owner authority follows the same rules as enforcement.** Selected scopes
  are validated at creation against the target owner's live roles and grants,
  and re-intersected on every exchange. An exact permission grant satisfies the
  check, as does a same-resource `{resource}:admin` grant (`calibration:admin`
  implies every `calibration:*` action) — the implication never crosses
  resources. An explicit deny on any active role wins over both, matching
  [`docs/ROLE_PERMISSION_PRECEDENCE.md`](ROLE_PERMISSION_PRECEDENCE.md). Losing
  a permission drops only the affected scopes; unrelated model/library scopes
  are retained.
- **A stock `farm_user` now holds these permissions.** As of
  [#1473](https://github.com/OlyForge3D/PrintFarmer/pull/1473), `DatabaseInitializer`
  seeds `farm_user` with the calibration, queue, and slicing permissions these
  scopes map to, so an ordinary user can own a working Desktop calibration key.
  Two enforced permissions are deliberately **not** reachable through any scope
  defined here, because no scope maps to them: `queue:reconcile` and
  `dispatch-settings:manage`. They are also not seeded to `farm_user`, though an
  administrator can still grant them to a custom role through the role-permission
  API — that grant reaches those routes through a normal session, never through a
  Desktop key. The owner intersection is unconditional either way — a user whose
  role lacks a permission, or who is explicitly denied it, still gets `400` at
  creation and has the scope dropped at exchange — and an admin-owned exchanged
  token still carries no role claim.
- **No role claim.** An exchanged token never carries `farm_admin`, even when its
  owner is an administrator, so the audited admin bypass never applies to it.
- **Not a credential-management token.** Desktop-exchange tokens are rejected
  with `403` on `/api/users/{userId}/apikeys`, `/api/apikeys/settings`, the
  passkey registration and credential-management endpoints
  (`/api/auth/passkey/register/*`, `/api/auth/passkey/credentials*`), and the
  non-admin slicer profile mutations (`/api/slicer/profiles/upload`, `.../clone`,
  `PUT .../custom/{id}`), so a stolen token cannot bootstrap a durable credential
  or alter profile state. The anonymous passkey login ceremony is unaffected.
- **`SlicingSubmit` reaches the profile catalog.** `slicing:submit` class-gates
  the slicer host's `ProfilesController`, so a key with this scope can read and
  enumerate the profile catalog, and can upload the G-code artifact for a slice
  job it owns (`POST /api/artifacts/{jobId}`). That reach is required for
  submission; profile-state mutation is blocked as above.
- `queue:reconcile`, `slicing:promote`, `dispatch-settings:manage`, and
  `obico:manage` are not reachable from any Desktop scope.

Create a key with the canonical `scopeNames` array (preferred over the legacy
`scopes` flags field, which renders the exact value `7` as the misleading single
name `All`):

```http
POST /api/users/{userId}/apikeys
Content-Type: application/json

{
  "name": "Desktop calibration client",
  "purpose": "Desktop",
  "scopeNames": ["ModelRead", "CalibrationRead", "SlicingSubmit"]
}
```

`400` is returned when the owner lacks a requested permission, when a scope's
prerequisites are missing (`CalibrationGenerate` also needs `CalibrationRead`
and `SlicingSubmit`; queue mutations need `QueueRead`;
`QueueAcknowledgeBedClear` also needs `QueueStart`), when an unknown or composite
scope name is supplied, or when both `scopeNames` and `scopes` are set.
`SlicingReadArtifact` is not a generation prerequisite — a generating client polls
orchestration rather than downloading artifact bytes. See[`docs/SLICER_CONFIGURATION.md`](SLICER_CONFIGURATION.md#scopes-and-permissions)
for the full scope-to-permission table.

### Calibration generation (removed)

The deterministic calibration generation pipeline (specification compilation,
Klipper G-code generation, the OrcaSlicer plan compiler, the durable
generation saga, and `POST /api/calibration-projects/{projectId}/attempts/{attemptId}/generate-job`
and `GET /api/calibration-orchestrations/{id}`) was removed in #1979/#1993. The
capabilities response no longer exposes a `generationImplemented` flag, a
`calibrationGeneration` / `feature_removed` entry in `unavailableReasons`, or
an `effectiveCapabilities.canGenerate` field — the whole capability surface
was deleted rather than reported as false (#1983). Calibration persistence,
synchronization, private photos, and immutable generated-profile history
(below) are unaffected and continue to operate independently of generation.

### Calibration persistence and synchronization

All calibration persistence routes require a PrintFarmer JWT, the corresponding
`calibration:*` permission, and owner or farm-resource authorization. The
authoritative resources are available through these route groups:

- projects and drafts: `/api/calibration-projects`;
- attempts, append-only events, observations, and private photos:
  `/api/calibration-attempts` and `/api/calibration-photos`;
- immutable upstream OrcaSlicer profile history:
  `/api/calibration-generated-profiles`;
- cursor pull and ordered mutation apply: `/api/calibration-sync`;
- legacy v4 preview and commit: `/api/calibration-imports/legacy-v4`.

Editable projects, drafts, and photo metadata return a strong `ETag` and body
`revision`. Updates and deletes require both `If-Match` and `baseRevision`.
Missing preconditions return `428 precondition_required`; stale revisions return
`412 revision_conflict` with the current safe representation. Reusing an
operation ID with a different canonical request returns
`409 idempotency_payload_mismatch`. The service never applies a client-wins or
last-write-wins fallback.

The change feed uses an opaque owner-scoped cursor and includes soft-delete
tombstones. Attempt plans, lifecycle events, observations, printer snapshots,
and generated profile revisions are immutable. Profile create/export/publish
routes only persist externally generated exact JSON and operation history; they
do not generate G-code, submit slicing, promote artifacts, or dispatch jobs.

Photo bytes are private and authenticated. Responses never expose storage keys
or paths. Uploads are size-limited, decoded and checked against JPEG, PNG, or
WebP magic, re-encoded without EXIF/GPS metadata, and deleted through a durable
two-phase reconciliation process.

### List All Printers

```http
GET /api/printers
```

**Response:**
```json
[
  {
    "id": "uuid",
    "name": "Printer 1",
    "backendType": "Moonraker",
    "isOnline": true,
    "state": "Idle",
    "locationId": "location-uuid",
    "location": {
      "id": "location-uuid",
      "name": "Workshop"
    },
    "createdAt": "2025-12-19T10:00:00Z"
  }
]
```

### Get Printer Details

```http
GET /api/printers/{printerId}
```

**Parameters:**
- `printerId` (path, required) - UUID of printer

**Response:**
```json
{
  "id": "uuid",
  "name": "Printer 1",
  "backendType": "Moonraker",
  "isOnline": true,
  "state": "Idle",
  "hotendTemp": 25.5,
  "hotendTarget": 0,
  "bedTemp": 25.0,
  "bedTarget": 0,
  "progress": 0,
  "locationId": "location-uuid",
  "createdAt": "2025-12-19T10:00:00Z",
  "modifiedAt": "2025-12-19T11:00:00Z"
}
```

### Create Printer

```http
POST /api/printers
Content-Type: application/json

{
  "name": "Printer 2",
  "url": "http://192.168.1.101:7125",
  "backendType": "Moonraker",
  "apiKey": "api_key_here",
  "locationId": "location-uuid"
}
```

**Response:** 201 Created
```json
{
  "id": "new-printer-uuid",
  "name": "Printer 2",
  "backendType": "Moonraker",
  "isOnline": false,
  "locationId": "location-uuid",
  "createdAt": "2025-12-19T10:30:00Z"
}
```

### Update Printer

```http
PUT /api/printers/{printerId}
Content-Type: application/json

{
  "name": "Printer 1 Updated",
  "url": "http://192.168.1.100:7125",
  "locationId": "new-location-uuid"
}
```

**Response:** 200 OK

### Delete Printer

```http
DELETE /api/printers/{printerId}
```

**Response:** 204 No Content

### Assign Printer to Location

```http
POST /api/printers/{printerId}/location
Content-Type: application/json

{
  "locationId": "location-uuid"
}
```

**Response:** 200 OK

### Remove Printer from Location

```http
DELETE /api/printers/{printerId}/location
```

**Response:** 204 No Content

## Failure Detection History

`GET /api/failure-detection/history?printerId=<guid>&take=<n>` requires
printer-group `View` access when a printer is specified; denied access returns
`404` without revealing incident data. Without `printerId`, only visible
printers' incidents are returned, and filtering occurs before the result limit.
Farm administrators retain access to all incidents.

## Locations API

### Printer Visibility in a Subtree

`GET /api/locations/{locationId}/printers/subtree` returns only printers for
which the authenticated caller has printer-group `View` access, including
printers in descendant locations. Restricted printers and their live state
and job metadata are omitted; a subtree with no visible printers returns an
empty collection. Farm administrators retain access to all printers.

### List All Locations (Flat)

```http
GET /api/locations
```

**Authentication:** Required
**Response:**
```json
[
  {
    "id": "location-uuid",
    "name": "Workshop",
    "parentId": null,
    "depth": 0,
    "path": "/Workshop",
    "sortOrder": 1,
    "printerCount": 3,
    "totalPrinterCount": 3,
    "locationTypeId": "type-uuid",
    "createdAt": "2025-12-19T10:00:00Z"
  }
]
```

### Get Location Tree (Hierarchical)

```http
GET /api/locations/tree?rootId=optional-uuid
```

**Authentication:** Required
**Query Parameters:**
- `rootId` (optional, UUID) - Get subtree from specified node. Omit for full tree.

**Response:** 200 OK
```json
[
  {
    "id": "warehouse-uuid",
    "name": "Warehouse 1",
    "parentId": null,
    "depth": 0,
    "path": "/Warehouse 1",
    "sortOrder": 1,
    "printerCount": 0,
    "totalPrinterCount": 5,
    "locationTypeId": "type-uuid",
    "children": [
      {
        "id": "room-uuid",
        "name": "Room A",
        "parentId": "warehouse-uuid",
        "depth": 1,
        "path": "/Warehouse 1/Room A",
        "sortOrder": 1,
        "printerCount": 2,
        "totalPrinterCount": 2,
        "locationTypeId": "type-uuid",
        "children": []
      }
    ]
  }
]
```

**Status Codes:**
- `200` - Success
- `503` - System initializing

### Get Location Details

```http
GET /api/locations/{locationId}
```

**Authentication:** Required
**Path Parameters:**
- `locationId` (required, UUID) - Location to retrieve

**Response:** 200 OK
```json
{
  "id": "location-uuid",
  "name": "Workshop",
  "parentId": null,
  "depth": 0,
  "path": "/Workshop",
  "sortOrder": 1,
  "printerCount": 3,
  "totalPrinterCount": 3,
  "locationTypeId": "type-uuid",
  "createdAt": "2025-12-19T10:00:00Z",
  "modifiedAt": "2025-12-19T11:00:00Z"
}
```

**Status Codes:**
- `200` - Success
- `404` - Location not found
- `503` - System initializing

### Get Location Ancestors (Breadcrumbs)

```http
GET /api/locations/{locationId}/ancestors
```

**Authentication:** Required
**Path Parameters:**
- `locationId` (required, UUID) - Starting location

**Response:** 200 OK — Returns path from root to specified location (useful for breadcrumbs)
```json
[
  {
    "id": "warehouse-uuid",
    "name": "Warehouse 1",
    "depth": 0,
    "sortOrder": 1
  },
  {
    "id": "room-uuid",
    "name": "Room A",
    "depth": 1,
    "sortOrder": 1
  },
  {
    "id": "location-uuid",
    "name": "Rack 3",
    "depth": 2,
    "sortOrder": 1
  }
]
```

**Status Codes:**
- `200` - Success
- `503` - System initializing

### Get Location Descendants (Subtree)

```http
GET /api/locations/{locationId}/descendants
```

**Authentication:** Required
**Path Parameters:**
- `locationId` (required, UUID) - Root of subtree to retrieve

**Response:** 200 OK — Flat list of all descendants (does not include the root location itself)
```json
[
  {
    "id": "child1-uuid",
    "name": "Child 1",
    "parentId": "location-uuid",
    "depth": 1,
    "path": "/Parent/Child 1",
    "printerCount": 2,
    "totalPrinterCount": 2
  },
  {
    "id": "child2-uuid",
    "name": "Child 2",
    "parentId": "location-uuid",
    "depth": 1,
    "path": "/Parent/Child 2",
    "printerCount": 1,
    "totalPrinterCount": 1
  }
]
```

**Status Codes:**
- `200` - Success
- `503` - System initializing

### Create Location

```http
POST /api/locations
Content-Type: application/json
Authorization: Bearer <token>

{
  "name": "Room A",
  "parentId": "warehouse-uuid",
  "locationTypeId": "type-uuid",
  "sortOrder": 1
}
```

**Authentication:** Required (role: `farm_admin`)  
**Request Body:**
- `name` (string, required) - Location name
- `parentId` (UUID, optional) - Parent location ID (null = root level)
- `locationTypeId` (UUID, optional) - Location type (building, room, rack, etc.)
- `sortOrder` (integer, optional) - Display order (default: 999)

**Response:** 201 Created
```json
{
  "id": "new-location-uuid",
  "name": "Room A",
  "parentId": "warehouse-uuid",
  "depth": 1,
  "path": "/Warehouse 1/Room A",
  "sortOrder": 1,
  "printerCount": 0,
  "totalPrinterCount": 0,
  "locationTypeId": "type-uuid",
  "createdAt": "2025-12-19T10:30:00Z"
}
```

**Status Codes:**
- `201` - Created
- `400` - Invalid request (duplicate name at level, max depth exceeded)
- `503` - System initializing

### Update Location

```http
PUT /api/locations/{locationId}
Content-Type: application/json
Authorization: Bearer <token>

{
  "name": "Room A Updated",
  "sortOrder": 2
}
```

**Authentication:** Required (role: `farm_admin`)  
**Path Parameters:**
- `locationId` (required, UUID) - Location to update

**Request Body:**
- `name` (string, optional) - New location name
- `sortOrder` (integer, optional) - Display order

**Response:** 200 OK
```json
{
  "id": "location-uuid",
  "name": "Room A Updated",
  "parentId": "warehouse-uuid",
  "depth": 1,
  "path": "/Warehouse 1/Room A Updated",
  "sortOrder": 2,
  "printerCount": 0,
  "totalPrinterCount": 0,
  "locationTypeId": "type-uuid",
  "createdAt": "2025-12-19T10:00:00Z",
  "modifiedAt": "2025-12-19T11:00:00Z"
}
```

**Status Codes:**
- `200` - Success
- `400` - Invalid request (duplicate name)
- `404` - Location not found
- `503` - System initializing

### Move Location (Reparent)

```http
POST /api/locations/{locationId}/move
Content-Type: application/json
Authorization: Bearer <token>

{
  "newParentId": "new-parent-uuid"
}
```

**Authentication:** Required (role: `farm_admin`)  
**Path Parameters:**
- `locationId` (required, UUID) - Location to move

**Request Body:**
- `newParentId` (UUID, optional) - New parent location ID (null = move to root)

**Response:** 200 OK — Returns updated location with new path
```json
{
  "id": "location-uuid",
  "name": "Room A",
  "parentId": "new-parent-uuid",
  "depth": 2,
  "path": "/Building 2/Room A",
  "sortOrder": 1,
  "printerCount": 1,
  "totalPrinterCount": 1,
  "locationTypeId": "type-uuid",
  "createdAt": "2025-12-19T10:00:00Z",
  "modifiedAt": "2025-12-19T11:30:00Z"
}
```

**Status Codes:**
- `200` - Success
- `400` - Invalid move (circular reference, max depth exceeded, duplicate name at destination)
- `404` - Location or parent not found
- `503` - System initializing

### Delete Location

```http
DELETE /api/locations/{locationId}
Authorization: Bearer <token>
```

**Authentication:** Required (role: `farm_admin`)  
**Path Parameters:**
- `locationId` (required, UUID) - Location to delete

**Response:** 204 No Content — Location soft-deleted (marked as deleted)

**Status Codes:**
- `204` - Success (no content returned)
- `400` - Invalid delete (has child locations, cannot delete non-empty parent)
- `404` - Location not found
- `503` - System initializing

## Queue Request IDs

`POST /api/job-queue` accepts an optional `Idempotency-Key` header (1–200
printable ASCII characters, such as a UUID) on standard jobs from signed-in
users. The server stores at most one job per user and key:

- A repeat with the same key and body returns that job with `200` and
  `Idempotency-Replayed: true`; it never creates a second job.
- The same key with a different body returns `409 idempotency_payload_mismatch`.
  The order and letter case of `requiredCapabilities` do not count as a
  difference.
- A repeat needs View access to the job's printer group, like the read-back
  below; if that access was revoked it returns `404`.
- Keys are private to the user who sent them. Another user's identical key
  creates a separate job.

If the create reply is lost, read back that job without creating or starting
anything:

```http
GET /api/job-queue/requests?requestId={URL-encoded key}
```

The key is a query parameter, so every accepted key, including `/` and dot
segments, round-trips exactly. It requires `Queue.Read` and View access to the job's printer group. It returns
`200` with the same body and `ETag`/`X-Dispatch-State-ETag` headers as
`GET /api/job-queue/{id}`, `404` when this user has no job for that key, and
`400` for a malformed key. Do not match by file or printer instead: two jobs
can share both. Starting a found job still requires `POST
/api/job-queue/{id}/dispatch` with its reviewed revision. Calibration keys keep
their project-scoped contract, and requests without a user ignore the header.

## Queue Position API

### Move a queued job

`PUT /api/job-queue/jobs/{id}/position` requires the `Queue.Write` permission
and an `If-Match` header containing the moved job's ETag. Supply exactly one
neighbor ID and its ETag to place the queued job immediately before or after
that neighbor:

```http
PUT /api/job-queue/jobs/{id}/position
If-Match: "moved-job-etag"
Content-Type: application/json

{ "beforeJobId": "neighbor-guid", "beforeJobETag": "neighbor-etag" }
```

Use `afterJobId` and `afterJobETag` instead to place the job after the neighbor.
The moved job adopts the neighbor's priority. Reordering is limited to queued
jobs in the same assigned-printer queue (or the unassigned queue), preserves
assigned jobs' positions, and is persisted transactionally. Queue positions are
only compared within a queue scope; cross-scope ordering remains priority then
FIFO by queued time and job ID **when comparing eligible dispatch heads**, not
when flattening queue scope groups for display.

### Refetch the authoritative queue order

`GET /api/job-queue-analytics?sortBy=priority` (the default), with no status filter
or `filterStatus=Queued`, returns a **flat array of scope groups**: unassigned
(`job.assignedPrinterId = null`, "Any printer") first, then assigned-printer
groups by printer ID. Inside each group the queued rows follow
`Priority desc → QueuePosition asc → QueuedAt asc → Id asc`.
Scope grouping and ordering happen **before** `offset`/`limit` pagination.
A group can span pages; append pages in response order, using `X-Has-More`
to continue even when authorization filtering yields a short page.
The header is `true` when the unfiltered page fills the requested limit and
`false` otherwise, on admin, unrestricted, and authorization-filtered responses.
It is a conservative continuation hint, not an exact remaining-row count.

Web and iOS queue clients must preserve the server order, group by
`job.assignedPrinterId`, filter queued rows within those groups, and limit drag
to a single group. Refetch this same endpoint after a successful move or a
409/412. Do not sort by creation time or compare positions across scopes.
`GET /api/job-queue-analytics/printer/{printerId}` remains the authoritative
single-printer view, returning a flat array of `QueuedPrintJobDto` (no `job`
wrapper). It includes exactly these active bands, sharing the requested limit:

- Printer-occupying `Starting`, `Printing`, `Paused` rows first, ordered by
  `Priority desc → QueuedAt asc → Id asc`.
- `Assigned` committed-handoff rows next, with the same priority/time/ID order.
- `Queued` rows last, in scope-local priority/position/time/ID order.

Terminal rows are excluded. This explicitly clarifies PLAN.md's former
Printing/Queued-only wording to preserve queued **and in-progress** visibility.
Only Queued rows are reorderable or candidates for a new dispatch; the active
bands are read-only visibility, not additional dispatch candidates.
Read `name` as the display filename, `queuedAtUtc` as queue time,
`queuePosition` as the scope-local position, and Base64 `rowVersion` as the
job ETag. Clients retain all active rows and filter Queued for next-job/drag
without locally sorting the array.

The general repository priority/FIFO order is retained for job reporting and
cross-scope eligible-head comparison. Terminal-status and deadline-sorted
analytics are reporting views, not reorderable queue order. The first eligible
queued row of each scope, rather than the first group displayed, competes for
dispatch using `Priority desc → QueuedAt asc → Id asc`.

Responses: `200` with the moved job; `428` when `If-Match` is missing; `412`
when either ETag is stale or a concurrent row-version update occurs (the body
includes the current moved-job and neighbor ETags); `409` when either job is no
longer queued, the neighbor is the moved job or is outside the moved job's
queue scope, or the neighbor no longer exists; `404` when the moved job is
missing; and `400` for malformed neighbor fields or invalid ETags.

## Auto-Dispatch API

The auto-dispatch system scores all available printers against job requirements using a 9-factor algorithm (4 hard filters + 5 soft scoring factors). This enables intelligent printer selection and automated job assignment.

### Get Dispatch Candidates

```http
GET /api/job-queue/{jobId}/candidates
Authorization: Bearer <token>
```

**Authentication:** Required  
**Path Parameters:**
- `jobId` (required, UUID) - Print job to find candidates for

**Response:** 200 OK — Returns all printers ranked by compatibility score
```json
[
  {
    "printerId": "printer-1-uuid",
    "printerName": "Prusa MK4 #1",
    "serverUrl": "http://192.168.1.100:7125",
    "backendType": "Moonraker",
    "isOnline": true,
    "state": "Idle",
    "score": 95.5,
    "scoreFactors": {
      "materialMatch": { "score": 100, "reason": "PLA matches job requirement" },
      "nozzleDiameter": { "score": 100, "reason": "0.4mm matches exactly" },
      "buildVolume": { "score": 90, "reason": "Adequate for part dimensions" },
      "enclosure": { "score": 80, "reason": "Enclosure not required but available" },
      "nozzleHardness": { "score": 85, "reason": "Standard nozzle suitable" },
      "modelMatch": { "score": 70, "reason": "Compatible model variant" },
      "queueDepth": { "score": 50, "reason": "3 jobs already queued" },
      "preferred": { "score": 40, "reason": "Marked as preferred for material" },
      "availability": { "eliminated": false, "reason": "Printer is online and idle" }
    },
    "eliminationReason": null
  },
  {
    "printerId": "printer-2-uuid",
    "printerName": "Prusa MK3S+ #2",
    "serverUrl": "http://192.168.1.101:7125",
    "backendType": "Moonraker",
    "isOnline": true,
    "state": "Idle",
    "score": 0.0,
    "scoreFactors": { ... },
    "eliminationReason": "Material PCTG not available on this printer"
  }
]
```

**Status Codes:**
- `200` - Success
- `404` - Job not found
- `500` - Scoring error

**Score Factors Explained:**

| # | Factor | Weight | Type | Description |
|---|--------|--------|------|-------------|
| 1 | Material Match | 100 | HARD | Job material must be available on printer |
| 2 | Nozzle Diameter | 100 | HARD | Must match ±0.01mm tolerance |
| 3 | Build Volume | 50 | SOFT | Printer must fit part dimensions |
| 4 | Enclosure | 80 | COND. | Bonus if available; required for some materials |
| 5 | Nozzle Hardness | 80 | COND. | Bonus for hardened nozzles with abrasive materials |
| 6 | Model Match | 60 | SOFT | Bonus for printer model matching job expectation |
| 7 | Queue Depth | 30 | SOFT | Penalty for printers with many queued jobs |
| 8 | Preferred | 40 | COND. | Bonus if user marked printer as preferred for material |
| 9 | Availability | 0 | HARD | Pre-filter: printer must be online and idle |

Eliminated printers appear at end of list with `eliminationReason` explaining why they cannot accept the job.

### Dispatch Job to Printer

```http
POST /api/job-queue/{jobId}/dispatch-to
Content-Type: application/json
Authorization: Bearer <token>

{
  "printerId": "printer-uuid"
}
```

**Authentication:** Required  
**Path Parameters:**
- `jobId` (required, UUID) - Print job to dispatch

**Request Body:**
- `printerId` (required, UUID) - Target printer (must be from candidates list)

**Response:** 200 OK — Job assigned and print started
```json
{
  "id": "job-uuid",
  "printerId": "printer-uuid",
  "printerName": "Prusa MK4 #1",
  "gcodeFileId": "file-uuid",
  "filename": "calibration.gcode",
  "status": "Printing",
  "progress": 0.0,
  "timeElapsed": 0,
  "estimatedTimeRemaining": 1800,
  "dispatchScore": 95.5,
  "dispatchedBy": "user@example.com",
  "dispatchedAt": "2025-12-19T10:30:00Z",
  "createdAt": "2025-12-19T10:00:00Z"
}
```

**Status Codes:**
- `200` - Successfully dispatched
- `400` - Invalid printer or job not in queue
- `404` - Job not found
- `500` - Dispatch error

---

## Dispatch Settings API

Manage system-wide auto-dispatch configuration (singleton entity).

### Get Dispatch Settings

```http
GET /api/dispatch-settings
Authorization: Bearer <token>
```

**Authentication:** Required  

**Response:** 200 OK
```json
{
  "autoDispatchEnabled": true,
  "autoDispatchMode": "Suggest",
  "idleThresholdSeconds": 30,
  "minimumScoreThreshold": 70,
  "maxConcurrentDispatches": 3,
  "updatedAt": "2025-12-19T10:30:00Z"
}
```

**Fields:**
- `autoDispatchEnabled` (boolean) - Enable/disable auto-dispatch system
- `autoDispatchMode` (string: "Suggest" | "Auto") - Mode of operation:
  - **Suggest**: Notify operator of recommended printer, require manual confirmation
  - **Auto**: Automatically dispatch to highest-scoring printer
- `idleThresholdSeconds` (integer) - Seconds to wait after printer goes idle before triggering dispatch (prevents mid-print triggers)
- `minimumScoreThreshold` (integer, 0-100) - Only dispatch if top candidate scores >= this threshold
- `maxConcurrentDispatches` (integer) - Maximum simultaneous dispatch operations
- `updatedAt` (ISO 8601 timestamp) - Last update time

### Update Dispatch Settings

```http
PUT /api/dispatch-settings
Content-Type: application/json
Authorization: Bearer <token>

{
  "autoDispatchEnabled": true,
  "autoDispatchMode": "Auto",
  "idleThresholdSeconds": 45,
  "minimumScoreThreshold": 75,
  "maxConcurrentDispatches": 5
}
```

**Authentication:** Required  

**Request Body:** — All fields optional; omitted fields retain current values
- `autoDispatchEnabled` (boolean)
- `autoDispatchMode` (string: "Suggest" | "Auto")
- `idleThresholdSeconds` (integer, >= 0)
- `minimumScoreThreshold` (integer, 0-100)
- `maxConcurrentDispatches` (integer, >= 1)

**Response:** 200 OK — Returns updated settings
```json
{
  "autoDispatchEnabled": true,
  "autoDispatchMode": "Auto",
  "idleThresholdSeconds": 45,
  "minimumScoreThreshold": 75,
  "maxConcurrentDispatches": 5,
  "updatedAt": "2025-12-19T10:35:00Z"
}
```

**Status Codes:**
- `200` - Updated successfully
- `400` - Validation error (e.g., idleThresholdSeconds < 0, minimumScoreThreshold out of range)
- `500` - Server error

**Validation Rules:**
- `idleThresholdSeconds` ≥ 0
- `minimumScoreThreshold` 0–100
- `maxConcurrentDispatches` ≥ 1



## Cameras API

Camera routes require a PrintFarmer JWT. You can read a camera if you can view
any printer linked to it; unlinked cameras are readable by any authenticated
user. Linked printers the caller cannot view are redacted from responses.
Raw camera targets stay server-side; clients use the `/api/cameras/{id}/stream`
and `/api/cameras/{id}/snapshot` proxy paths.

| Method | Route | Permission | Description |
|---|---|---|---|
| `GET` | `/api/cameras` | Authenticated | List visible cameras |
| `GET` | `/api/cameras/display` | Authenticated | Cameras with proxy URLs for display |
| `GET` | `/api/cameras/{id}` | Authenticated | Get one camera |
| `GET` | `/api/cameras/by-printer/{printerId}` | Authenticated | Cameras linked to a printer |
| `POST` | `/api/cameras` | `cameras:admin` | Create a camera; accepts `printerIds`, `isPrimary`, `locationId` |
| `PUT` | `/api/cameras/{id}` | `cameras:admin` | Update a camera; accepts `printerIds`, `originalPrinterIds`, `representativePrinterId`, `isPrimary`, `locationId`, `clearLocationId` |
| `POST` | `/api/cameras/{id}/printers/{printerId}` | `cameras:admin` | Link a camera to a printer (idempotent); optional body `{ "isPrimary": true }` |
| `DELETE` | `/api/cameras/{id}/printers/{printerId}` | `cameras:admin` | Unlink; the camera is kept. `204`, or `404` if not linked |
| `DELETE` | `/api/printers/{printerId}/cameras/{cameraId}` | `printers:admin` | Remove from a printer (see below) |
| `POST` | `/api/printers/{id}/cameras/discover` | `printers:admin` | Run plugin camera discovery now; returns the printer's cameras |

**Editing printer links.** Send the desired `printerIds` with the ordered
visible `originalPrinterIds` from when editing began (`[]` if unlinked).
The server merges the changes into the current links. Omitting the opening
list uses the first read during the PUT, so earlier concurrent edits can be lost.
The opening list never grants access.

For example, if you opened an unlinked camera and someone linked A, sending
`originalPrinterIds: []` and `printerIds: [B]` saves `[A,B]`. To save `[B,A]`,
also send `representativePrinterId: B`. This optional ID must be nonempty and
in `printerIds`, or the API returns HTTP 400 with a `RepresentativePrinterId`
validation error. A and B stand for visible printer IDs.

Two link conflicts return HTTP 400 without saving the edit:

- `camera_printer_access_required` (`PrinterIds` validation error): the result
  would link the camera only to printers you cannot view at write time.
  Removing all links is allowed if no hidden links remain.
- `camera_printer_order_conflict`: the requested order cannot fit around
  hidden links. Change the order or ask a farm administrator for help.

See [camera editing rules](./CAMERAS.md#rtsp-relay-go2rtc) for ordering and access examples.

**Camera fields.** `CameraDto` includes `printerIds` (visible representative first),
`printers` (`id`, `name`, `isPrimary`), `locationId`, `effectiveLocationId`,
`effectiveLocationName`, `isLocationDerived`, and `userModified`. The legacy
`printerId`/`printerName` fields remain for compatibility.

**Primary camera.** Each printer has exactly one primary camera. Linking with
`isPrimary: true` demotes the previous primary; when omitted, the camera
becomes primary only if the printer has none.

**Location.** When exactly one printer is linked, the effective location is that
printer's location and `locationId` is ignored and cleared
(`isLocationDerived: true`). Otherwise `locationId` is the effective location.

**Remove from a printer.** `DELETE /api/printers/{printerId}/cameras/{cameraId}`
unlinks the camera and deletes it only when it was auto-discovered and no
printer links remain:

```json
{ "result": "Unlinked" }
```

`result` is `Unlinked` (camera kept) or `Deleted`. Returns `404` when the
printer or camera is not found, not accessible, or not linked.

Removing an auto-discovered (non-`Standalone`) camera records a per-printer
dismissal keyed by camera source, with either result. Background syncs do not
re-create or re-link a dismissed camera. Linking a camera from that source to
the printer again (`POST /api/cameras/{id}/printers/{printerId}` or a
`printerIds` update) clears the dismissal.

**Discovery.** `POST /api/printers/{id}/cameras/discover` performs the same sync
the background service runs on connect, on create, and every
`CameraSync.intervalMinutes` (default 15). User-modified and standalone cameras
are never overwritten; cameras the backend stops reporting are marked offline.
It first clears the printer's dismissals, so discovery brings back cameras the
user removed. Background syncs never clear dismissals.

**Printer camera URL.** `GET /api/printers/{id}/camera/url` returns relative
proxy `streamUrl`/`snapshotUrl` plus optional `accessMode`, `streamFormat`,
and `snapshotStrategy` fields.

## Discovery API

Discovery routes require a PrintFarmer JWT and the `farm_admin` role. Network
targets, camera URLs, credentials, and scanned ranges remain server-side.

### Start Discovery

```http
POST /api/printers/discover/stream
Authorization: Bearer <token>
Content-Type: application/json

{
  "backends": ["Moonraker", "PrusaLink"]
}
```

**Response:** `202 Accepted`

```json
{
  "sessionId": "discovery-session-id",
  "message": "Discovery started"
}
```

Call `JoinDiscoveryGroupAsync(sessionId)` on the authenticated `/hubs/printers`
connection. Only the session owner or an audited farm-administrator bypass may
join. The lowercase events are:

- `discoveryprogress`: counts, percentage, status, and a redacted message;
- `discoveryprinterfound`: safe metadata plus an opaque `discoveryId`;
- `discoverycompleted`: totals, duration, and cancellation state.

No discovery event includes an IP address, URL, network range, camera endpoint,
or credential.

### Register a Discovery Result

```http
POST /api/printers/discover/{sessionId}/register
Authorization: Bearer <token>
Content-Type: application/json

{
  "discoveryId": "opaque-discovery-id",
  "manufacturerId": "optional-manufacturer-id",
  "modelId": "optional-model-id"
}
```

The server resolves the owner-bound target, creates the printer, and consumes
the identifier after success. Unknown, expired, cross-session, or replayed
identifiers return `404 resource_not_found`.

### Cancel Discovery

```http
POST /api/printers/discover/{sessionId}/cancel
Authorization: Bearer <token>
```

## Catalog API

### List Manufacturers

```http
GET /api/catalog/manufacturers
```

**Response:**
```json
[
  {
    "id": "mfg-uuid",
    "name": "Prusa",
    "modelCount": 5
  }
]
```

### List Printer Models

```http
GET /api/catalog/models?manufacturerId=mfg-uuid
```

**Response:**
```json
[
  {
    "id": "model-uuid",
    "name": "Prusa i3 MK3S+",
    "manufacturerId": "mfg-uuid",
    "nozzleSize": 0.4,
    "buildArea": "250 x 210 x 210mm"
  }
]
```

## 3D Model API

### List Models for Slicer Pickers

```http
GET /api/3d-models/picker
Authorization: Bearer <token>
```

Returns only the fields needed by the New Slice Job picker (`id`, `name`,
`fileName`, `fileType`, and `uploadedAt`). It includes valid models from the
shared library, ordered by upload time descending, and uses the same
`LibrarySync` authorization policy as the full model-list endpoint. The dedicated
projection avoids loading model metadata or tags for picker requests; Desktop
exchange tokens must carry `LibrarySync`.

The local in-memory SQLite comparison below measures the service call plus JSON
serialization, after five warmups and across 20 requests per size. Command counts
include only the model and tag queries used by each list; unrelated host background
queries are excluded. Response bytes are uncompressed UTF-8 JSON.

| Models | List | Queries/request | JSON bytes | Latency p50/p95 (ms) | Managed allocation p50/p95 (bytes) |
|---:|---|---:|---:|---:|---:|
| 10 | Full | 21 | 8,781 | 1.754 / 2.377 | 558,568 / 565,536 |
| 10 | Picker | 1 | 1,731 | 0.197 / 0.369 | 86,976 / 91,016 |
| 100 | Full | 201 | 87,801 | 13.712 / 16.200 | 4,638,304 / 4,646,656 |
| 100 | Picker | 1 | 17,301 | 0.447 / 0.473 | 148,936 / 152,064 |
| 1,000 | Full | 2,001 | 878,001 | 117.624 / 201.081 | 44,699,176 / 45,873,072 |
| 1,000 | Picker | 1 | 173,001 | 1.345 / 2.373 | 897,400 / 906,336 |

These are local comparative measurements, not end-to-end HTTP or browser timings.
The database was in-memory SQLite; PostgreSQL, SQL Server, network transfer, and
browser rendering were not measured. Managed allocation deltas use process-wide
GC counters, so background runtime activity can add noise and the values are not
isolated per-request allocation profiles. The harness is
`src/tests/Farm.Slicer.Module.Tests/Integration/Model3DPickerBenchmarkEvidenceTests.cs`.

### Upload a Model

```http
POST /api/3d-models/upload
Content-Type: multipart/form-data
```

The `modelFile` form field is required. The optional `thumbnailFile` field accepts
a decoded PNG up to 10 MiB, 4096 pixels per dimension, and 16 million pixels.
The optional `clientUploadId` GUID makes retries idempotent within the
authenticated user account.

Successful responses include `thumbnailUrl`, `wasExisting`, `clientUploadId`,
and `etag`. The same ETag is returned in the `ETag` response header.

### Download Model Bytes

```http
GET /api/3d-models/file/{id}
Authorization: Bearer <token>
```

The canonical ID-based route requires an authenticated principal with model-read
access. The authenticated React viewer fetches this route through the shared API
client before creating a browser object URL.

The compatibility viewer route is also authenticated:

```http
GET /api/3d-models/download-for-viewer?path=relative/model.stl
Authorization: Bearer <token>
```

`path` must be relative to the configured model upload root. Absolute paths and
lexical traversal return `400 Bad Request`; filesystem links that resolve outside
the storage root return `403 Forbidden`.

### Replace a Model Thumbnail

```http
PUT /api/3d-models/{id}/thumbnail
Content-Type: multipart/form-data
If-Match: "current-etag"
```

The required `thumbnailFile` form field uses the same PNG validation limits as
model upload. Only the model owner or a user with the `farm_admin` role can
replace the thumbnail. `If-Match` is optional; when supplied, a stale ETag
returns `412 Precondition Failed`. The previous thumbnail remains available if
validation, storage, cancellation, or database commit fails.

**Response:**

```json
{
  "id": "model-uuid",
  "thumbnailUrl": "/api/3d-models/thumbnail/model-uuid",
  "etag": "\"updated-etag\""
}
```

The updated ETag is also returned in the `ETag` response header.

### Add Local-Library G-code Files to a Project

The Files page's Add to Project action sends one
`POST /api/projects/{id}/files` with the complete nonempty array of file requests.
All request fields are forwarded, including material, filament, quantity,
notes and plate metadata. Empty client selections return `[]` without a request
(the endpoint itself rejects an empty list with `400 Bad Request`).

The existing endpoint skips missing G-code IDs, files already in the project
and repeated IDs within the batch. Its response is the actual added DTO array,
with no guaranteed ordering; the success notification counts those DTOs, not
selected IDs, including zero when everything was skipped. On success the client
invalidates the `['projects']` and `['project', projectId]` query keys.

Unlike the former serial single-file requests, the batch uses at most one
database save, not independently committed per-file additions. HTTP failures
propagate to the existing error notification, leave the modal open and do not
trigger success invalidations or automatic singleton retries. True single-file
callers retain their singleton helper.

For 50 selections this reduces POST count from 50 to 1 (98% fewer requests),
not a measured wall-clock speedup.

### Bulk Delete Local-Library Files

The Files page sends at most one bulk request per source. It never replays
single deletes after an unknown transport outcome.

```http
DELETE /api/3d-models
Content-Type: application/json

{ "ids": ["model-uuid-1", "model-uuid-2"] }
```

```http
DELETE /api/gcode-files
Content-Type: application/json

{ "fileIds": ["gcode-uuid-1", "gcode-uuid-2"] }
```

| Route | Permission | Empty list |
|---|---|---|
| `DELETE /api/3d-models` | `slicer_engines:admin` | `400 Bad Request` |
| `DELETE /api/gcode-files` | `gcode_library:admin` | `400 Bad Request` |

Both routes return `200 OK` with the existing count fields plus an additive
`results` array. That array contains one entry per distinct requested ID, in
request order:

```json
{
  "deleted": 1,
  "errors": 1,
  "total": 2,
  "results": [
    { "id": "model-uuid-1", "status": "Deleted" },
    { "id": "model-uuid-2", "status": "NotFound" }
  ]
}
```

The G-code route returns `{ "deleted", "totalRequested", "results" }`, where
`totalRequested` is the distinct ID count.

| `status` | Meaning |
|---|---|
| `Deleted` | Record and stored files removed |
| `DeletedCleanupIncomplete` | Record removed; stored-file cleanup did not finish |
| `NotFound` | No deletable record exists |
| `Blocked` | Intentionally not deleted |
| `Failed` | Delete did not take effect; record retained |
| `Unknown` | Server cannot prove whether the delete took effect |

The optional `reason` is one of `ActiveJobs`, `UnsafePath`, `StorageFailed`,
`DatabaseFailed`, `FilesRemovedRecordRetained`, `CommitOutcomeUnknown`,
`FileCleanupFailed`, or `ThumbnailCleanupFailed`. Reasons never contain
storage paths or exception text.

Source-specific semantics:

- **G-code:** The service loads the files, counts active jobs, and clears
  historical job references with set-based queries. It then removes all
  eligible records in one owned transaction and deletes the stored files after
  the commit. A file used by active queue jobs is `Blocked` (`ActiveJobs`)
  without blocking the other files. Direct part-output mappings are removed;
  project-file mappings cascade as before. A failed save rolls back and keeps
  every stored file. An exception from the commit call itself is reported as
  `Unknown` (`CommitOutcomeUnknown`).
- **3D models:** The service loads valid models with one chunked query.
  Missing or invalid IDs are `NotFound`. Each model then keeps the existing
  single-delete order: it removes the stored files first, then removes and
  saves the record. Saves happen one model at a time because file deletion
  cannot join a database transaction. The operation is not cancelled when the
  client disconnects. A storage failure retains the record
  (`Failed`/`StorageFailed`). A database failure after the files are removed
  is `Failed` (`FilesRemovedRecordRetained`). After a save failure the record
  is re-read; if it still cannot be resolved, the result is `Unknown`
  (`CommitOutcomeUnknown`).

Query-count evidence comes from SQLite in-memory tests only: G-code bulk delete
issues 3 SELECTs and 1 commit for 1, 10, or 100 files. That evidence does not
establish production-provider latency.

## Settings API

The settings API is served by `UnifiedSettingsController` under `/api/settings`. It
backs the tabbed Settings Shell in the React frontend (`/settings`, `/admin/settings`). Each backend `[AppSetting]` class is one section, keyed by its
`SectionName`. See [SETTINGS_ARCHITECTURE.md](./SETTINGS_ARCHITECTURE.md) for the
end-to-end model.

Two sections (`HomeAssistant`, `Telegram`) manage encrypted tokens through dedicated
admin controllers and are blocklisted from the generic endpoints below. They return
`404 Not Found` if you address them via `/api/settings/{keyName}`.

### List All Sections With Current Values

```http
GET /api/settings
```

Anonymous. Returns a dictionary keyed by `SectionName`, where each value is the current
settings object for that section (with camelCase properties matching the class's
`[JsonPropertyName]` values).

**Response:**

```json
{
  "SystemLog": {
    "enabled": true,
    "minimumLevel": "Warning",
    "retentionDays": 30,
    "enableExport": true
  },
  "NetworkDiscovery": {
    "enableDiscovery": true,
    "discoverySubnets": ["192.168.1.0/24"],
    "backgroundScanEnabled": false
  }
}
```

### Get Section Values

```http
GET /api/settings/{keyName}
```

Anonymous. Returns the current values for one section. `keyName` is the `SectionName`
constant on the settings class (e.g. `"SystemLog"`, `"NetworkDiscovery"`).

**Status codes:**

- `200 OK` — section object.
- `404 Not Found` — unknown or blocklisted `keyName`.

### Get Metadata For The UI

```http
GET /api/settings/metadata
```

Requires authentication. Returns display metadata for every non-blocklisted section:
class name, section key, group, display name/description/icon, and per-property display
metadata (input type, allowed values, min/max, order, etc.). The frontend uses this to
render the dynamic settings pages without any hand-written form code.

### Get Group Metadata

```http
GET /api/settings/groups
```

Requires authentication. Returns the ordered list of group metadata (declared via
`[SettingGroup]` on settings classes). Used to build sidebar entries within a settings
sub-page.

### Save A Single Section

```http
POST /api/settings/{keyName}
Content-Type: application/json

{
  "enabled": true,
  "retentionDays": 30,
  "minimumLevel": "Warning"
}
```

Requires authentication. This is the canonical save endpoint — the settings UI fires one
call per dirty section when the user presses Save. There is no "Save All" button and no
per-group save button; a single page-level save bar fans out to every section the user
edited, each validated independently so one failure cannot roll back the rest.

**Status codes:**

- `200 OK` — section saved and re-validated.
- `400 Bad Request` — validation failed. Body shape:
  `{ "message": "Validation failed for class '<keyName>'", "errors": { "<property>": "..." } }`.
- `404 Not Found` — unknown or blocklisted `keyName`.

### Save All Sections (Legacy, Do Not Use For UI)

```http
POST /api/settings
```

Kept for test scaffolding and seed scripts. **Not** invoked by the settings UI in
production, and the settings-page tests explicitly assert that `saveAllSettings` is
never called on save. Prefer `POST /api/settings/{keyName}` for anything user-driven.

### Discovery Heartbeat

```http
POST /api/settings/{keyName}/heartbeat
```

Anonymous. Only meaningful for `NetworkDiscovery`. Bumps the `LastHeartbeat` timestamp
so the health check can distinguish a running discovery worker from a stalled one.
Returns `204 No Content` on success.

## Admin Control Center

### Overview Snapshot

```http
GET /api/admin/overview
```

Requires the `farm_admin` role. Returns a single snapshot the `/admin` hub renders in
one call: subsystem health tiles plus a ranked list of items needing operator attention.

Implementation notes that shape client expectations:

- **Aggregates existing health checks.** The endpoint calls
  `HealthCheckService.CheckHealthAsync()` and splits the results into per-subsystem
  tiles. It does not run new probes and does not touch the database directly.
- **8-second timeout.** The health-check aggregation is guarded by an 8s
  `CancellationTokenSource`. If it does not complete in time, non-API subsystems are
  marked `Unknown` and an `Error`-severity attention item is added.
- **Never 500s.** Any unexpected exception is caught and reported the same way as a
  timeout. The endpoint always returns 200 with a valid `AdminOverviewDto`.
- **String enums.** `SubsystemStatus` and `AttentionSeverity` are serialized as strings
  via `JsonStringEnumConverter`. Clients receive `"Healthy" | "Degraded" | "Unhealthy" |
  "Unknown"` and `"Info" | "Warning" | "Error"`, not integers.
- **`overallStatus` reflects the worst subsystem, always.** It is computed server-side as
  the worst (most severe) status across every entry in `subsystems[]` —
  `Unhealthy` > `Unknown` > `Degraded` > `Healthy`. Clients must render this field
  directly and must not independently derive an overall status from the tiles (e.g. by
  assuming Healthy unless told otherwise) — doing so previously let the header show
  "Healthy" while a subsystem tile reported "Degraded" (issue #2222).

**Status codes:**

- `200 OK` — snapshot returned.
- `401 Unauthorized` — no session.
- `403 Forbidden` — authenticated but missing the `farm_admin` role.

**Response:**

```json
{
  "checkedAt": "2025-12-19T10:30:00Z",
  "overallStatus": "Degraded",
  "subsystems": [
    {
      "key": "api",
      "name": "API",
      "status": "Healthy",
      "detail": "Responding"
    },
    {
      "key": "database",
      "name": "Database",
      "status": "Healthy",
      "detail": "PostgreSQL · 4 ms"
    },
    {
      "key": "signalr",
      "name": "SignalR Hub",
      "status": "Healthy",
      "detail": null
    },
    {
      "key": "backends",
      "name": "Printer Backends",
      "status": "Degraded",
      "detail": "1 of 8 unreachable"
    }
  ],
  "attention": [
    {
      "key": "backend-printer-42-offline",
      "severity": "Warning",
      "title": "Printer offline",
      "detail": "\"Voron 2.4\" has not responded to Moonraker probes for 3 minutes.",
      "actionLabel": "Open printer",
      "actionRoute": "/printers/42"
    }
  ]
}
```

Fields:

- `checkedAt` — UTC timestamp when the snapshot was generated.
- `overallStatus` — server-computed worst status across every `subsystems[]` entry
  (`Unhealthy` > `Unknown` > `Degraded` > `Healthy`). Clients render this directly rather
  than deriving their own overall status from the tiles (issue #2222).
- `subsystems[]` — ordered subsystem tiles. Always includes `api`, `database`, `signalr`,
  `backends`. Optional subsystems (e.g. `spoolman`) appear only when configured.
- `subsystems[].key` — stable machine key. Do not localize.
- `subsystems[].detail` — optional one-line status detail, may be `null`.
- `attention[]` — sorted `Error` first, then `Warning`, then `Info`. Empty when
  everything is healthy.
- `attention[].actionLabel` / `actionRoute` — optional call-to-action pair. `actionRoute`
  is always a client-side router path, never a raw URL.

To add a subsystem tile, add a `BuildTileFromEntry` or `BuildTileFromSubcheck` call in
`AdminOverviewService.BuildSubsystems`. To add an attention item, append to
`AppendAttentionForEntry` or `AppendExternalServicesAttention` in the same service. Do
not add probes to the overview endpoint directly — register them under the existing
`comprehensive` health check so the aggregation stays in one place.

## System Source API

### Get License and Corresponding Source

```http
GET /api/system/source
```

This endpoint is intentionally unauthenticated so every network user can
identify the license and exact corresponding source for the running version.
Release builds return the full immutable revision, source tree, source archive,
license, notices, and SPDX SBOM links. Development builds without a full commit
return `sourceAvailable: false` and omit versioned links.

See
[Licensing, Corresponding Source, and Provenance](LICENSING_AND_SOURCE.md) for
operator requirements.

## Health Check API

### System Health

```http
GET /api/health
```

**Response:**
```json
{
  "status": "Healthy",
  "timestamp": "2025-12-19T10:30:00Z",
  "services": {
    "database": "Healthy",
    "signalr": "Healthy",
    "discovery": "Running"
  }
}
```

### Quick Health Check

```http
GET /api/healthz
```

**Response:**
```json
{
  "status": "ok"
}
```

## SignalR Real-time Hub

### Connection

Protected hub routes:

- `/hubs/printers`: authenticated farm and per-user printer events;
- `/hubs/slicers`: authenticated owner-scoped slice-job progress;
- `/hubs/slicer-registry`: farm-administrator-only registry events.
- `/hubs/nfc`: authenticated, printer-view-scoped NFC scan events.

SignalR clients must authenticate with the same PrintFarmer JWT used for REST:

### Listening for Events

```javascript
const connection = new HubConnectionBuilder()
  .withUrl('http://localhost:5245/hubs/printers', {
    accessTokenFactory: () => printFarmerJwt
  })
  .withAutomaticReconnect()
  .build();

// Listen for printer updates
connection.on('printerupdated', (printer) => {
  console.log('Printer updated:', printer);
  // printer: { id, name, isOnline, state, hotendTemp, bedTemp, progress, ... }
});

// Start connection
connection.start().catch(err => console.error(err));
```

The server adds authenticated connections only to authorized farm, user,
printer, slice-job, administrator, and future project/calibration/queue
resource groups. Protected publishers do not broadcast through `Clients.All`.
Job subscriptions on `/hubs/slicers` verify ownership or the audited
farm-administrator bypass before joining the group.
Discovery subscriptions on `/hubs/printers` apply the same owner-or-audited-
administrator rule. Discovery publishers are internal authenticated HTTP
ingestion routes; untrusted clients cannot invoke hub publisher methods.

SignalR messages are hints and progress notifications, not authoritative
state. After reconnect, token refresh, a sequence gap, or process restart,
clients must refetch the relevant REST resources. A successful automatic
reconnect does not imply that events sent during the gap were replayed.

### NFC scan subscriptions

`/hubs/nfc` automatically subscribes each connection to printers allowed by its
printer-group `View` access. Reconnecting reevaluates these permissions.
`SubscribeToPrinterAsync(printerId)` also checks `View` access and rejects an
unauthorized subscription with `resource_forbidden`.

Known scans emit `nfctagread` with `{ tagUid, spoolId, spoolName, printerId,
trayId, readAt }`; unknown scans emit `nfctagunknown` with `{ tagUid, printerId,
readAt }`. Known-scan `printerId` remains the tag binding's printer; unknown-scan
`printerId` comes from the registered reader, not a caller-selected audience.
Farm administrators receive all scans. Scans without a printer scope, or whose
reader and binding refer to different printers, go only to farm administrators.
In particular, a known tag with no binding printer stays admin-only even when
scanned by a reader assigned to a printer.
Holding `nfc_devices:admin` alone does not bypass printer-group view restrictions.

Offline reader queues retain each event's original payload and audience scope.
Reassigning a reader or tag before replay never reroutes an old scan into its new
printer's audience. These queues remain in-memory and are lost on server restart.

### Event Formats

#### printobjectsupdated

The printers hub sends changes to subscribed clients for that printer.
Moonraker WebSocket updates and HTTP fallback use the same payload:

```json
{
  "printerId": "6b68328f-6495-4d32-8a2d-784119e59a02",
  "jobName": "benchy.gcode",
  "currentObject": null,
  "excludedObjects": ["benchy_hull"]
}
```

`currentObject` can be `null` or omitted between objects. `jobStartTime`
and `runId` are omitted when unavailable. The event does not include
geometry. Merge by name for the same printer and job run; refetch the
[object list](#print-job-objects) on reconnect, job changes or unknown names.
Do not move the operator's selection with the head or silently substitute a
different part when the selected one has already been skipped.

#### printerupdated

Backend status broadcasts include `isBackendUpdate: true`. A single-printer
subscription or `RequestPrinterStatus` uses the same event for a **cached** DTO,
without that marker. Bulk subscriptions deliver cached DTOs in
`printerstatusesreplayed`. Sensor-change broadcasts can also send the updated cached
DTO without that marker. Neither the event name nor the marker establishes that a
heater was measured. For a sensor with a `Temperature` reading, `lastUpdated` is
the measurement time; legacy scalars use `hotendObservedAtUtc` and `bedObservedAtUtc`.
Progress, setpoint changes, other heaters, and replay do not refresh these times.
A new measurement can have the same value as the previous one. An absent time
means unknown age, not “just received.”

```json
{
  "id": "printer-uuid",
  "name": "Printer 1",
  "isOnline": true,
  "isBackendUpdate": true,
  "state": "Printing",
  "hotendTemp": 210.5,
  "hotendObservedAtUtc": "2026-01-05T10:00:00Z",
  "hotendTarget": 210,
  "bedTemp": 60,
  "bedObservedAtUtc": "2026-01-05T09:59:58Z",
  "bedTarget": 60,
  "progress": 45.5,
  "timeRemaining": 1800,
  "currentFile": "calibration.gcode",
  "currentLayer": 42,
  "totalLayers": 180,
  "fanSpeedPercent": 65,
  "liveZOffsetMm": 0.025
}
```

#### camerasupdated

Sent when a camera sync changes a printer's cameras. Refetch the printer's
cameras over REST.

```json
{
  "printerId": "printer-uuid",
  "cameraIds": ["camera-uuid"]
}
```

## Error Responses

### 400 Bad Request
```json
{
  "error": "Invalid request",
  "details": "Location name is required"
}
```

### 401 Unauthorized
```json
{
  "status": 401,
  "title": "Authentication required",
  "code": "authentication_required"
}
```

### 403 Forbidden
```json
{
  "status": 403,
  "title": "Permission denied",
  "code": "permission_denied"
}
```

### 404 Not Found
```json
{
  "error": "Not found",
  "details": "Printer with id 'xyz' not found"
}
```

### 409 Conflict
```json
{
  "error": "Conflict",
  "details": "Location name already exists"
}
```

### 426 Upgrade Required
```json
{
  "status": 426,
  "title": "Client upgrade required",
  "code": "client_upgrade_required",
  "apiContractVersion": "1.0",
  "minimumSupportedApiContractVersion": "1.0"
}
```

### 500 Server Error
```json
{
  "error": "Internal server error",
  "details": "An unexpected error occurred"
}
```

## Rate Limiting

API requests are rate limited per IP:
- **Tier 1**: 1000 requests/hour (default)
- **Tier 2**: 5000 requests/hour (authenticated users)

Rate limit headers:
```
X-RateLimit-Limit: 1000
X-RateLimit-Remaining: 999
X-RateLimit-Reset: 1639910400
```

## Pagination

List endpoints support pagination:

```
GET /api/printers?page=1&pageSize=10&sortBy=name&sortDirection=asc
```

**Response:**
```json
{
  "items": [...],
  "totalCount": 42,
  "page": 1,
  "pageSize": 10,
  "totalPages": 5
}
```

## Filtering

Endpoints support filtering:

```
GET /api/printers?backendType=Moonraker&isOnline=true&locationId=xyz
```

## Sorting

Supported sort fields (check specific endpoint documentation):

```
GET /api/printers?sortBy=name&sortDirection=asc
```
