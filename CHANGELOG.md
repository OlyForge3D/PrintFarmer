## [Unreleased]

### Fixed

- Update the ASP.NET Core, Microsoft.Extensions and EF Core NuGet packages to
  10.0.16, now set once per package family in `Directory.Build.props`, and
  drop the legacy `Microsoft.AspNetCore.WebSockets` 2.3.x package that every
  project referenced; WebSockets come from the ASP.NET Core shared framework
  (#3864).

- When two printers go idle at the same time, auto-dispatch no longer picks a
  job the other printer just started. Before, the second printer skipped that
  dispatch round and waited for the next one while other jobs were still
  queued (#4398).

- Drop the unused `System.Security.Cryptography.Xml` and
  `System.Net.WebSockets.WebSocketProtocol` version pins, and fix the
  standalone API, monolith and printer-discovery Dockerfiles, which no longer
  restored: they now copy every project file and the shared version
  properties before `dotnet restore` (#4397).

- Show a **Take a tour** label on web page help and enlarge the touch targets
  for tour help and **Retry loading objects** (#4022, #4088).

- Limit Queue History pages and totals to jobs the caller can view (#4122).

- Restore **Mark Ready** after Abort returns a calibration job to the queue
  and fresh printer and job reads confirm it needs clearance again. Dashboard
  **Skip** and **Cancel** now say when queue cancel permission is missing
  instead of failing after a click, and the dashboard says which permissions
  a hidden calibration **Mark Ready** needs. Switching auto-dispatch off
  closes an open filament warning, and closing one on a printer card returns
  keyboard focus to its bed-clear action while that action is still shown.
  Printer cards show that action instead of a stale calibration status; a
  late answer no longer shows auto-dispatch back on, and a filament override
  refused because auto-dispatch is off now says so and shows it off instead
  of closing silently. After an observed print, missing dispatch evidence
  keeps the calibration read-only. Late dispatch replies no longer reset
  newer printer progress to zero, show an older auto-dispatch status or
  bring back a removed printer. A filament warning closes when its queued
  job is replaced, revised or requeued, or its dispatch state changes.
  Returning to an earlier revision cannot revive a pending warning.
  The dashboard now distinguishes **Dispatch off** from printer
  connectivity and keeps the pending status,
  diagnostics and disabled **Mark Ready** legible (#4163).

- Require authentication by default for OctoPrint-compatible slicer uploads
  and queue submissions (#4004). Saved operator overrides are preserved; see
  [slicer authentication and upgrade guidance](docs/SLICER_CONFIGURATION.md#1-choose-the-authentication-mode).

- Keep cancelled Moonraker and SDCP status checks from making a healthy
  printer appear offline and changing an accepted ad-hoc print to an unknown
  outcome, while status checks that timed out before the caller cancelled
  still count as printer failures (#4158). For every backend, including
  OctoPrint and PrusaLink, the shared printer circuit breaker now counts an
  operation that ends in a cancellation as a timeout when the breaker deadline
  fired before the caller cancelled and before the operation finished, even if
  the caller cancels before the error is handled. A caller that cancelled first
  is still not counted, other outcomes keep their existing classification, and
  task cancellations and marked timeouts still count as before. An SDCP status
  read that exceeds its own deadline while waiting for a reply now always
  counts as a failure.

- Keep cancelled OctoPrint status checks from making a healthy printer appear
  offline and changing an accepted ad-hoc print to an unknown outcome (#4156).

- Prevent a disconnected Moonraker emulator subscriber from causing an HTTP
  500 during scenario changes and resets (#4153).

- Keep the printer card from asking for bed clearance twice when a History
  rerun is queued after confirmation. The rerun waits for Start (#4139).

- Requeue the same print when Abort overlaps Pause or a Moonraker or
  PrusaLink cancellation arrives before exact Abort history. Preserve that
  outcome across history sync without hiding later prints. Don't count an
  offline PrusaLink stop as success or reuse bed clearance or automatic
  start approval after an Abort or a completed copy, even when a job
  is waiting for a dispatch slot. Don't overwrite a previous print with
  undated or new history under a reused ID while Abort is pending.
  Keep active prints leased after a rejected Abort,
  bound status and history waits, keep Abort exclusions on the original
  endpoint after printer edits and retain PrusaLink stop
  and completion reports through nozzle or MMU updates (#4100).

- Keep camera previews available across RTSP edits and failed saves. Saving
  the same Buddy host restores the preview after go2rtc recovers without
  re-enabling a disabled camera. Concurrent camera edits no longer fail or
  undo each other's printer links, and clearing a stream that leaves no
  usable source now explains the fix on both URL fields (#4112).

- Recheck printer access when queued camera edits run. The editor now sends
  only changed fields, adding a printer preserves concurrent links in
  order, and choosing a primary printer moves only that printer. Deleting a
  camera still attempts relay cleanup if the client disconnects (#4132).

- Pin Fido2's System.Formats.Cbor dependency to 10.0.16 instead of the
  unsupported 9.0.24 release. The API uses ASP.NET Core's copy, so keep
  the [runtime](docs/DEPLOYMENT.md#docker-deployment) at 10.0.16 or a
  later 10.0 patch (#4110).

- Pin Microsoft.Bcl.Cryptography to 10.0.16 for every project that uses the
  shared infrastructure, replacing the 10.0.15 that Microsoft.Data.SqlClient
  pulled in. This clears the NU1903 audit warning for GHSA-jhxf-6qff-p2jg
  (CVE-2026-128145). The same advisory covers the .NET runtime, so the
  deployment guide now names ASP.NET Core runtime 10.0.16 as the minimum for
  every PrintFarmer .NET service (#4106).

- Keep the slicer thumbnail visible in Focus and compact printer cards when
  Moonraker sends progress or duration updates without a print state (#4062).

- Send Pause, Resume, Cancel and Emergency Stop to the selected printer
  without waiting for a queue lease or another control. Report backend
  acceptance, rejection or an unknown outcome instead of "queued" (#4065).

- Bound start confirmation to one status poll timeout per attempt so a stalled
  PrusaLink history read or OctoPrint status, job or history read no longer delays
  other printers until the file transfer timeout. Unconfirmed starts keep their
  claims for reconciliation (#4142).

- Keep steady Moonraker heaters current in printer gauges and Focus history
  while the live subscription advances. Replayed readings still age out (#4063).

- PrusaLink no longer sends a delayed print after storage discovery times
  out. A stalled upload-and-start now uses the configured upload timeout
  and retains the claim for reconciliation (#4143).

- Let signed-in users operate visible printers without print-start or Submit
  privileges. Read-only API keys, saved settings and print dispatch keep their
  existing restrictions (#4068).

- Web bed-clear, Start and Resolve actions return control after ten seconds.
  Check again reads saved state without sending another print. The queue
  restores Resolve after reload for an indeterminate start. G-code Queue &
  Start Now finds its own queued job after a lost reply and never starts it
  automatically. If Resolve releases the printer but its cancel doesn't land,
  the dialog says the job is still queued and on hold and offers a confirmed,
  queue-only cancel. Upgrade all AppDbContext providers with
  `AddPrintJobRequestIdIndex` (#4144).

- Correct the Prusa CORE One L catalog build volume to Prusa's published
  300 × 300 × 330 mm (previously 300 mm in Z). Existing printers that
  still store 300 mm appear in per-printer catalog review instead of being
  overwritten (#4041).

- Clarify Edit Printer's **Printer file index** with a compact auto-index/status
  row, relative scan times, and a printer-filtered file-count link. Hide empty
  reasons and keep explanations in on-demand help in Expert mode. Exact scan
  timestamps support hover, keyboard focus, and touch (#4032).
- Reject release and deployment images missing a stable 10.0.16 or later
  patch of either .NET 10 shared framework before replacing services. This
  includes stale cached ASP.NET bases (#4109).
- Check the images existing containers run before `./printfarmer.sh restart`
  on every Compose v2 release and restart only the checked services, accept
  the go2rtc camera relay in standalone overrides without weakening
  application checks, build the upgraded Ubuntu, Node and nginx bases from
  their configured tags, and publish the configured upgraded bases from
  `push-upgraded-to-registry.sh`. The publisher refuses a base not verifiably
  built from its tag and reports any image not published. Deployment builds,
  registry builds of missing services and offline bundles use only the checked
  upgraded bases. Reused bundles drop rejected archives. Debian Node bases are
  supported; nginx bases must be Alpine. `--use-registry` stops before pulling
  when Docker Compose keeps the registry services' build definitions, as
  releases before 2.19.0 do. The installer and its helper check and restart
  the Compose files Compose selects, including `COMPOSE_FILE`, and the
  upgrade and a fresh install stop before changing anything when Compose
  would use a base file other than the installer's `docker-compose.yml`; a
  fresh install records the Compose file selection it checked in `.env`.
  Generation validates overrides before replacing files, including on dry
  runs. Service `env_file: .env` uses the proposed configuration. Alternate
  Compose environment sources are refused. Install, upgrade and helper
  updates resolve files before pulling and pipe the interpolated configuration
  to the parser instead of writing a temporary copy on Bash 3.2. Offline
  loads verify every indexed platform of an upgraded base, including Docker
  Hub aliases, and skip uncheckable archives regardless of filename. Builds
  use upgraded images only when Node matches the builder platform, nginx
  matches the frontend target and Ubuntu matches the amd64 OrcaSlicer stage.
  The relay is exempt only when its configured and container images are both
  go2rtc, and a local build rejects a non-Alpine nginx before preparing
  OrcaSlicer. Verified bases
  with long tags are pinned, and `build-base-images.sh` saves the image names
  deployment uses. Reinstalls preserve colon-delimited Compose settings and
  refuse empty file selections or directories in place of generated files.
  Installation no longer hides a selected `docker-compose.yaml` by creating
  `docker-compose.yml`.
  Snap Docker can read staged home installs. Registry preflight rejects
  incompatible missing frontends before building other images. Offline
  preparation honors `--env` tags and checks archived .NET SDK, Node, Ubuntu,
  ASP.NET, PostgreSQL and nginx platforms, including standard fallbacks.
  Bundles include the standard database and proxy names even with upgraded
  build bases. ARM64 bundles exclude amd64-only local slicing. The SDK, Node
  and Dockerfile frontend follow the native builder even for cross-target
  bundles. Archive warnings distinguish missing platforms, rejected bases
  and unreadable compressed data, with recovery advice on load. Compose
  builds override stale upgraded SDK tags. Optional `--prepull` uses the
  same runtime and builder platforms. Online builds can resolve a target
  ASP.NET base when the cached standard tag is for another platform.
  The preliminary OrcaSlicer build
  honors the configured Ubuntu base. Equivalent ARM64 platform names now
  select the same checked images and archives. Offline preparation rejects
  incomplete bundles; a partial save reports
  only current archives, and an empty save fails. Generated SDK tags keep
  exactly one upgrade suffix. Helpers generated by earlier installers keep their
  unchecked `restart` (#4125).

### Features

- Choose a labelled part on a Moonraker plate map or by name before confirming
  a skip. Focus, detailed cards and the sidebar show the same live current
  object, paused state and already-skipped parts (#4070).

- Scan fixed-height compact printer cards with model previews, temperature
  gauges and contextual actions. Select a printer's name for a full-page Focus
  view; return to the same filtered fleet position on desktop or phone (#4059).

- Review catalog differences per printer with **Use template** / **Keep current**
  choices. Flags compare stored values and respect persisted keeps; background
  AutoApply fills only missing values and leaves existing settings for explicit
  review. Remove the dashboard **Apply All** action. Apply
  `PersistCatalogUpdateKeptValues` for saved decisions (#4031).

- Hide printer cost hints in Expert mode, along with Edit Printer explanations
  for file scans, camera location, dispatch defaults, the external spool holder,
  and enabled failure detection. Keep permission notices, prerequisites, and errors (#4015).

- Configure PrintGuard in Admin → Failure Detection, including its masked API
  token and timeouts. Existing deployments keep their configuration until an
  administrator saves the section; per-printer opt-ins are unchanged (#3995).

- Regroup admin settings into Failure Detection, Costs & Energy, Planning,
  Operator Features and a single System page (#3745). Move browser slicer modes
  into Slicing, auto-tagging/custom fields into Data, and global maintenance
  policy into Maintenance Settings. Combine NFC readers and bindings on one
  Hardware page. Remove duplicate farm-rate editors while retaining per-record
  overrides, persisted setting keys/API contracts and bounded legacy-link/pin migration.

- Route Obico monitoring per print instead of permanently pinning printers
  (#3693). Reserve healthy pool capacity through warmup, pauses, and API
  restarts; release it when prints end. Unavailable monitoring never blocks
  printing or automatically pauses printers. Apply `AddObicoPrintRouting`;
  configured pools no longer silently overflow to the legacy global URL.

- Add rich printer-file settings and durable thumbnails through one bounded,
  confirmed-idle background pipeline for Moonraker, OctoPrint, and PrusaLink
  (#3570, #3571). Native metadata takes precedence over bounded G-code/BGCode
  fallback; tool colors, materials, and weights retain their source slots and
  unknown values. Browsing and preview/image GETs perform no printer I/O.
  The shared store defaults to 512 MiB and never evicts healthy previews to
  admit another file. Upgrade with the `AddPrinterFileEnrichment` migration
  for SQLite, PostgreSQL, or SQL Server; API replicas must share the database
  and persistent Gcode volume.

- Measure bounded printer-file fallback frequency and elapsed time by backend
  through the existing OpenTelemetry/Prometheus pipeline (#3571). Acquisition,
  fallback-start and skipped counters plus a duration histogram distinguish
  metadata/image triggers, timeouts, cancellations and failures without
  exporting file paths, printer IDs or credentials.

- Persist PrusaLink native file details in the database, including full display
  names, sizes, and all 41 supported print-metadata fields. Show saved details
  independently of thumbnail availability; reuse unchanged observations during
  scheduled scans and refetch on Force Refresh. Remove the inventory HTTP
  request-count cap while retaining time, entry, depth, and response bounds.
  Slow or failed optional detail reads no longer discard completed listings;
  saved details remain available when source evidence is unchanged.

- Add independent Moonraker runtime speed/flow API controls with bounded
  percentages, semantic capabilities and nullable authoritative status/SignalR
  readback. Other backends explicitly reject unsupported writes (#3474).

- Make cameras a first-class feature at `/cameras` with all, by-location and
  by-printer views. Cameras link to many printers (one primary per printer),
  are auto-discovered from printer backends on connect, create and every
  `CameraSync.intervalMinutes` (default 15), and are managed from Add/Edit
  Printer. Existing printers are backfilled on the first sync after upgrade.
  The admin settings Cameras entry is removed (#3335).

- Add dry-run-first Mac mini Ralph setup with private unverified staging and
  explicit native-app cutover instructions, discovered policy approval and
  receipt reuse/renewal without manually copying IDs or commit pins (#2935).
- Stage a sole mini coordinator with centralized triage and native Mac/Windows
  consumers using an explicitly supplied private GitHub control repository.
  Durable reserve-before-publish transitions, role gates, opaque receipts and
  local native-session journals retain capacity through uncertainty. Setup
  never initializes the queue, enables schedules or migrates live authority.

### Breaking changes

- Interactive printer controls now defer motion, homing, and temperature
  readiness to native firmware/macros instead of PrintFarmer preflight.
  Filament actions no longer automatically heat or wait. Relative jogging
  reflects backend transport support independently of absolute movement;
  missing telemetry does not revoke native API control support.
  Permissions, typed inputs, no-replay handling and automated/calibration
  protections remain (#3512).

- Ralph shared host profiles no longer pin deployment workflow UUIDs. IDs remain
  in private configuration; filesystem preflight is non-authorizing and every
  round requires fresh current-execution native identity reconciliation. Existing
  deployments need an owner-approved merged policy pin and updated bootstrap;
  no live workflow, schedule or host configuration is changed automatically.
- Ralph macOS eligibility now includes all issues with hard 1-mobile + 4-general
  work quotas (5 total); Windows permits only 5 general. New Windows mobile SSH
  dispatch is disabled while legacy reconciliation remains available. Mac
  general admission remains blocked on the legacy dispatcher. The new native
  role path requires approved policy, attested cutover and pinned private queue
  genesis before its four general slots become operational.

### Fixes

- Edit Printer now allows Obico and PrintGuard opt-in when a linked, enabled
  camera has a configured snapshot URL. Stream-only cameras cannot supply the
  required frames. Existing opt-ins can still be disabled without a camera (#3997).

- The web slicer's settings-view control now sits beside the profile menu in
  the Process header for all levels. Its pill shows Orca-style dots, and it no
  longer takes space beside the Print Settings heading or the settings tabs (#3886).
- The web slicer uses one right-aligned control for Simple, Basic and Advanced
  settings. Filament selection no longer shows nozzle or bed temperature text,
  and modifying a setting no longer changes its row height (#3880).
- Restore compatible process presets for renamed Orca machine profiles, hide
  Bed Type for single-bed machines, and remove vertical overflow from the web
  slicer's settings tabs.

- Keep Printer Dashboard maintenance/configuration banner dismissals across
  refresh without hiding newer catalog revisions; respect dismissed
  profile-import tasks on periodic scans. Clarify missing-import tasks and use a
  consistent responsive three-column widget grid (#3837).

- Gate web jog and coordinate entry on affirmative per-axis homing telemetry.
  Discover PrusaLink motion support per printer without sending motion, disable
  unsupported CORE One L/Buddy Home and jog controls, and distinguish explicit
  endpoint rejection from unknown outcomes without duplicating safety warnings
  (#3566). Preserve API-key-only authentication for supported legacy movement.

- Reject passkey login for inactive accounts without issuing access or refresh
  tokens. Main-API bearer authentication now checks current account status so
  previously issued tokens stop working after deactivation (#3652). Recognized
  account-store failures are logged and fail closed without masking cancellation
  or unrelated programming errors.

- Preserve native filament setting types when saving editor changes, including
  boolean vectors, percent suffixes and unedited extruder entries (#3643).

- Preserve saved filament settings in named stock/custom profile selections by
  unwrapping stock profile settings before creating native job snapshots.
  Mixed saved/worker-library selections fetch missing stock settings from the
  selected engine version without importing presets; an unavailable worker
  returns a retryable 503 instead of queuing an incomplete snapshot (#3643).

- Keep the slicer filament picker inside the viewport, flipping above low
  triggers and scrolling profile results so newly saved presets remain selectable.

- Keep the slicer profile editor's Simple/Advanced toggle stable under React
  StrictMode while preserving synchronization between mounted editors (#3643).

- Align the Prometheus exporter with the OpenTelemetry 1.18 SDK so `/metrics`
  exports samples instead of returning an empty HTTP 200 response after a
  serializer type-load failure (#3571).

- Preserve acquired printer-file metadata and thumbnails when optional G-code
  fallback times out. Native thumbnail acquisition now precedes fallback, and
  the service lets the adapter report partial results before its safety timeout
  (#3571).

- Retry printer-file lease allocation conflicts as whole transactions instead
  of failing scans on wrapped PostgreSQL serialization errors. Bulk Force
  Refresh now uses the configured I/O capacity rather than scanning printers
  serially, with bounded retries only when no scan started. Both refresh
  controls are icon-only and remain inactive through refresh, cache reload,
  and navigation between control surfaces. Background enrichment no longer
  disables Force Refresh; requests wait safely for exclusive I/O capacity
  instead of being blocked by a polled lease status (#3571).

- Update System.Security.Cryptography.Xml and its transitive Pkcs dependency
  from 10.0.10 to 10.0.14 across .NET projects, resolving high- and
  moderate-severity NuGet security advisories (#3568).

- iOS: remove the Heat **Go** button. Nozzle, Bed, Chamber, Heater Box and
  other settable heaters now share one row: name, current reading, a tappable
  target and ±. Steppers apply that heater after a short pause; typed targets
  apply on **Set** and **Cancel** reverts. Pending commands no longer show
  caption text on heater rows. Presets now sit above the rows, cool down is a
  ❄ button, and queued targets that can no longer be sent (for example once a
  print starts) are dropped with a Heat notice (#3547).

- Align the detailed printer card and sidebar with working **Materials** and
  **Tuning** disclosures. Group filament slots and single-spool details under
  Materials and retain pending control state while collapsed (#3489).

- Replace web speed/flow inputs with print-only **Tuning** sliders that send once
  when an adjustment ends, without Apply buttons or redundant help text. Hide
  all filament sensor rows and empty sensor messages while retaining live
  readback and authentication no-replay safeguards (#3487).

- Remove generated Sensor/Heater type subtitles from web sensor names and show
  HeaterBox humidity as an indented child with a water-percent glyph and its
  reading in the Current column (#3467).

- Correct Moonraker active-tool temperature identity, individually bounded
  extruder/bed targets, safe-off zero values and explicit all-heater cooldown.
  Preserve sensor telemetry through authenticated fallback polling, clear invalid
  readings without refreshing unrelated safety evidence, and expose filament
  monitoring switches and gas resistance. Keep measured temperature extrema in
  the API without cluttering the web sensor rows (#3462).

- Fix the slicer 3D text tool producing empty geometry (and empty STLs) for
  every font family since #2901, and upgrade `three` to 0.186.1. The Droid
  serif, sans and mono typefaces that three no longer publishes are now bundled
  under Apache-2.0 with their upstream NOTICE (supersedes #3178).

- Update the frontend test environment to jsdom 30 and exercise filament-slot
  focus restoration through a visible rail. Frontend development now requires
  Node.js 24.15+ within 24.x, or Node.js 26+.

- Align EF Core, Microsoft.Data.Sqlite, and EF health checks on 10.0.12,
  including coupled logging and dependency injection pins in backend plugins,
  discovery, shared workers, and the profile parser tool to prevent NuGet
  downgrades and dependency-submission failures (#3357).

- Honor **OctoPrint/Slicer API → Require API key** for slicer uploads: allow
  anonymous uploads and queue submission when disabled, while preserving
  authenticated users' queue and printer-group permissions (#2779).

## [0.2.3]

### Features

- Release publication emits a signed complete immutable release set.

### Fixes

- Request the owner-approved `workflows: write` permission explicitly for the
  canonical reusable publisher while retaining its existing pinned action and
  least-privilege read/write permissions. The consumed tag diagnostic workflow
  file is removed from `development`, retiring future dispatches from that ref;
  no GitHub API operation disables or deletes the remote workflow record, and
  existing run history is unaltered.
- Record the source-only assessment for the unsigned sequence-1 reservation:
  the permanent tag is not a release or recovery, the original discarded HTTP
  422 remains unknown, and no safe recovery operation fits the current
  signed-authority invariants without a new owner decision.
- Release GitHub failures preserve bounded, sanitized validation and permission
  diagnostics without changing request or recovery behavior (#2734).
- Publication keeps the release draft until its signed manifest is verified.
- Automatic release qualification runs after read-only admission, with genuine
  same-transaction checks and exact-tree reviewed-PR evidence before publication.
- Release review verification reads individual commit statuses so genuine
  GitHub Actions creator provenance is retained through collection and authorization.

### Breaking changes

- None.
