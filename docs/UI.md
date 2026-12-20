# Frontend (UI) Documentation

## 🎨 Design System & Components

For complete information about styling, themes, colors, and UI components, see:

**[DESIGN_SYSTEM.md](./DESIGN_SYSTEM.md)** - Master guide to:
- Theme system and CSS variables
- Color tokens and accessibility
- React component library
- Quick navigation by task and role

Also see:
- [UI & Styling Index](./UI_STYLING_INDEX.md) - Navigation index for all UI docs

## Overview

PrintFarmer uses a **component-based React architecture** with TypeScript for type safety and Tailwind CSS for responsive design.

## Page Structure

### Dashboard (Home)
`PrinterDashboard.tsx` shows farm statistics and alert strips above six widgets.
At widths of 1024px and up, the grid is Tasks / Active Jobs / Recent Prints, then
Farm Cost / Background Services / Maintenance Alerts. It uses two columns from
768px to 1023px, and one column below 768px.

**Banner dismissal:** maintenance dismissals are saved per
signed-in user in this browser's local storage. They survive refresh, but do not
sync across devices or hide the underlying maintenance views.
New maintenance alerts and a new occurrence or severity change reappear.
Successfully observing the condition resolved also resets its
dismissal, including within the same visit. Failed requests do not reset it.
Anonymous users get session-only dismissal. Storage failures show a warning
and hide only for the current session. Dismiss does not complete maintenance.
The existing maintenance severity selection is unchanged.

**Pending Tasks:** "Import slicer profiles" means the model lacks imported
database machine/model profiles; it does not mean a worker-library profile upgrade
was detected. The scanner checks at startup and every five minutes when slicer
workers are registered. Import-task dismissals retain the existing **farm-wide**
task scope: the same model/printer group is not regenerated, but a newly uncovered
printer can create a task. The widget discloses this scope beside the import-task
explanation and in the dismiss control's accessible description. Import titles
wrap above their actions so the model identity remains readable in narrow cards.
Already-open tasks remain visible until acted on; the
fix does not delete history or silently dismiss old duplicates.

### Catalog update review

The detailed card and printer table show **Update** only when template-managed
values differ from the printer's stored values, excluding saved keep decisions.
A compact card or Focus page shows a **Catalog update available** icon beside
**More actions** only to printer administrators when an update is pending. The
icon and **More actions → Review catalog update** open the same per-field review.
A model timestamp change alone does not flag a printer; manually matching the
template clears the difference.

Open the button to compare **Current** and **Template** values. Choose **Use
template** or **Keep current** for every row, then **Save choices**. These changes
affect only PrintFarmer's saved configuration, never the physical printer,
firmware, or backend settings. An existing nozzle diameter remains
administrator-owned and is not proposed for replacement. Nozzle choices show
model names, and measured fields include their units. The button's focus/hover
tooltip and the dialog's tappable info control explain the saved-record scope.
Users without both `printers:admin` and printer-group Manage access can inspect
the review but cannot choose or save. The review's `canManage` capability reflects
the server's current per-printer group access. If that access disappears during
a save, the dialog closes with an access/unavailable message rather than
suggesting repeated attempts.

Keep decisions are stored for the printer against the exact template value,
not per browser or user. They survive refresh and restart; a later change to
that template value becomes reviewable again. Background notifications and
AutoApply use the same unresolved differences and respect these decisions.
AutoApply fills only null (missing) template-managed values; it never replaces
an existing printer-specific value. False capabilities, zero numeric values,
and empty material lists are not assumed to be missing. Remaining differences
stay reviewable and produce the same deduplicated notifications as manual mode.
For example, a saved maximum bed temperature of 90 remains 90 when the catalog
changes to 110. Repeated scans do not rewrite unchanged printer records.
Resolved or superseded unread catalog notifications are retired; a new template
value gets a fresh notification rather than being hidden by an older alert.
The dashboard's catalog **Apply All** banner has been removed.

`GET /api/printers/{id}/template-differences` returns the review and its printer
row version, model update time, and exact-value `reviewFingerprint`.
`POST /api/printers/{id}/apply-template` requires `acceptedFields`, `keptFields`,
`expectedRowVersion`, `expectedModelUpdatedAt`, and `expectedReviewFingerprint`.
Every current difference must have exactly one decision; incomplete reviews
return HTTP 400. Writes require `printers:admin` and printer-group Manage access.
Stale reviews, including changes to related nozzle values or concurrent keep
decisions, return HTTP 409 and must be loaded again.
The legacy bulk endpoint remains available for existing API clients.

Upgrade all AppDbContext providers with `PersistCatalogUpdateKeptValues`.
Rolling back that migration deletes saved keep decisions; it does not restore
previously accepted printer values.

### Compact fleet and Focus

The compact fleet keeps every card 292 px tall. Select a printer's name and
status to open **Focus**. **Fleet** or browser Back restores the filters, sort,
scroll position and keyboard focus. A link opened in a new tab returns to the
default fleet. The table still opens the details sidebar.

The shield opens advisory failure detection. **More actions** holds files,
history (when supported), edit, tags, printer web UI and service status.
The footer keeps the camera and auto-dispatch controls separate from the
current action: resolve an unconfirmed start, return to service, troubleshoot,
review detection, or mark the bed clear. Check the physical bed before marking
it clear: a queued job can start. A command under the pointer or keyboard
focus is disabled rather than replaced while the operator is using it.
Offline and out-of-service printers retain their auto-dispatch setting, but
the toggle is unavailable. A bed-clear request does not imply a successful
print: a cancelled job keeps its reported progress.

When a job is active, the card shows its authenticated model preview if
available, reported layers and progress, remaining time and ETA. After an
observed restart, missing details stay unknown rather than coming back from a
fleet read that began during the previous run, even for the same filename. The camera
replaces the body, not the card, and can be maximized and restored. Gauges show
the bed, any reported chamber, and the active nozzle when identified. Other
reported nozzles appear below the gauges, not over the camera. An unknown
setpoint is not zero; stale measurements are not live temperatures. Offline
and out-of-service cards do not show live gauges. **Offline since** appears
only when the backend reports a timestamp for the current outage.

Focus shows the camera, job, filament, precise temperatures and up to 30 minutes
of readings observed while the fleet page was open. Gaps are not measurements.
**View recorded readings** lists the observations and reported targets by
sensor and time. **Emergency Stop** is separate from **Cancel print**.
It is hidden on Focus, cards and printer details when the backend reports no
native emergency stop, and a note says the printer has none. It stays visible
while that capability is unknown, loading or its request has failed.
Signed-in users can send supported print controls to visible printers.
Cancel still asks for confirmation. Cancel and Stop do not wait for Pause
or Resume to return. A fresh action targets the printer's current print,
even if the job shown on an older page has been replaced.
Acceptance is not physical confirmation. If a response is lost, check the
printer before retrying; PrintFarmer does not replay the request.

### Printer service status

Administrators can change service status from **More actions** on compact cards
and in Focus, from the action area of detailed cards and the table, or beside
identity in the details sidebar.
Other users see a read-only status. It is the existing `IsEnabled` setting,
not a second monitoring flag.
Detailed cards and table actions show a green filled power plug for In Service and a neutral
outline plug for Out of Service. The plug is first in the table's **Actions** column;
there is no separate Service column. Authorized users can toggle the glyph; other users see status only.
The operational **Status** column is unchanged; the former **Last Updated**
column has been removed.

Detailed cards keep **Open in Browser** in the header and service status,
camera, auto-dispatch, files, history and edit in the action grid.
Out of Service preserves the existing disabled-printer behavior: the printer is
excluded from monitoring and dispatch, and is not commanded to power off.
Offline Out of Service printers do not show the yellow troubleshooting action;
unexpectedly offline In Service printers retain it. Maintenance remains a separate setting.
Sorting does not hide printers. The default order in all three views is active
(printing or paused), pending, error, ready/other, maintenance, then offline.
Within each group, names sort A-Z ignoring case, with printer ID breaking ties.
An offline printer stays in the offline group regardless of service status.
Pending takes precedence over active, and maintenance over error, matching mobile.
Explicit saved sort choices remain in effect.
Pause, Resume, Cancel and Emergency Stop remain available on Out of Service
printers when applicable. Service status is not a physical
safety interlock, and a sent stop command does not prove the printer has stopped.

A printer with an assigned or active job cannot be moved Out of Service. The
operator must review and resolve that work first; PrintFarmer does not pause or
cancel it. Concurrent job assignments and service changes use a shared revision
barrier so neither can silently bypass this check. Externally observed active
jobs remain recorded even on an Out of Service printer and require operator
review; this does not authorize dispatch. If an older expected-offline record is migrated while a job is still
active, the printer is not disabled and the job appears under **Operational
issues** with a link to the printer. That issue clears when the job is no longer
active, is unassigned, or is reassigned to another printer. Older expected-offline records without active work migrate to Out of
Service; printers without such a record retain their existing status.

The conversion is one-way: down-migration leaves `IsEnabled` unchanged and
restores an empty expected-offline column, not historical suppression or
timestamps. Restore a pre-upgrade backup to recover the original intent.
SQLite conversion is exercised locally; PostgreSQL and SQL Server migrations
require provider-backed validation before deployment.

The Admin Control Center presents **Operational issues** as compact, grouped
type/severity disclosures rather than repeated warning cards. Totals and
severity stay visible; critical errors start expanded. Expand a group for
per-printer links. The backends health tile reflects only printers In Service;
missing data and failed refreshes are not an all-clear.

### Files Page
`/files` separates owned local assets from files observed on printers.

- **Local library** (`/files`): upload and organize models and G-code, search,
  tag, preview, slice models, and queue local G-code. Use `?type=models` or
  `?type=gcode` to filter by file type. Prusa binary G-code (`.bgcode`) uploads
  show slicer metadata and an embedded PNG or JPEG thumbnail. QOI-only
  thumbnails and unsupported block compression are omitted; malformed or
  oversized files (over 1 MiB per metadata block, 2 MiB per thumbnail block,
  64 header blocks, or 16 MiB of header data) show no metadata.
- **On printers** (`/files?source=printers`): browse remote file metadata,
  availability and freshness, and act on one or several selected files. Add
  `&printer=<printerId>` to scope the catalog to one printer. Filters appear
  directly without a duplicate source heading and description. **Printer** and
  **Path search** share a responsive toolbar with the view buttons and refresh.
  Availability and freshness remain file metadata, not filter dropdowns;
  old `availability` and `freshness` URL parameters do not filter this view.

**Local library** and **On printers** use the shared themed tabs. The selected
source stays URL-driven, and only its content is mounted.
Both sources share the same compact card grid and 12px table, with the same
file, status, and action glyphs. Selecting a card or file name opens a details
panel (docked on wide screens, an overlay on narrow ones; <kbd>Esc</kbd> closes
it and returns focus). The panel shows a larger preview, type, size, path,
source, print time, and layer height. Values the source cannot provide are shown
as **Unknown** (or an accessible dash). File dates display as dates only; hover for the full
timestamp. Details-panel actions are icon-only buttons; hover or focus them to
see their names.

Tables share their border, header, row spacing, selection styling, and dense
action buttons. Local library omits **Type** and On printers omits **Status**
from the table; these values remain in file details (and on cards).

#### Local-library folders

The folder-glyph **Folders** toolbar button reveals a compact row with the
**Folder** dropdown and folder actions in both list and grid views. It starts
collapsed; the button is glyph-only with an accessible **Folders** name.
An active folder highlights the button, and its tooltip shows the selected path.
Control labels sit above their inputs, matching **On printers**.
Collapsing preserves the filter. The **Type** dropdown replaces the All, 3D Models, G-Code, and Other
buttons. **All folders** shows the whole library; **Root** shows only files
assigned to `/`. Choosing another folder shows its direct files, not descendants,
with filtering applied before server pagination and totals. The dropdown combines
model and G-code folders; the inline breadcrumb appears when a folder is selected
and links back to ancestors or All folders.
Changing folder resets the page and clears the selection and details panel.

**New folder** creates a child of the current folder (Root when All folders is
selected) in both libraries. Select files and use **Move to folder...** to choose
their destination. These controls require create permission for the affected
libraries. Model and G-code operations are separate requests: partial failures are
reported, not rolled back. After an incomplete move, review the refreshed library
and reselect remaining files before retrying. Folder-load errors also offer retry.

#### Print settings

The **Print settings** section presents time, layer height/count, nozzle size,
temperatures, infill, supports, filament weight, and slicer identity. A
**Filament by tool** table keeps each reported tool's color, material, and weight
aligned; missing values stay unknown rather than borrowing another tool's data.
Additional supplied native fields appear under **Other reported fields**.
Moonraker, OctoPrint, and PrusaLink use one native-first background pipeline with
bounded G-code/BGCode fallback. No missing settings or material values are guessed.
Saved database metadata remains visible independently of thumbnail availability.
The panel distinguishes collecting, retained earlier details, and failed reads.
Explicit zero and false remain visible where valid. Full display names do not
replace the short filename used by file actions.

On-printer files offer two distinct actions:

- **Copy to local library** (folder-arrow glyph) creates or reuses an owned
  local asset. It never queues a print.
- **Download** (tray-arrow glyph) saves the bytes to your browser only. It does
  not create a library asset or a queue entry.

#### Selecting multiple printer files

Cards and table rows have checkboxes, and the table header selects every
eligible file on the current page. Selection is limited to the current page and
filters; changing either clears it. Files with no permitted action cannot be
selected. The selection toolbar shows how many selected files each action
applies to (for example, `Copy 2 of 3 selected`).

- **Copy to local library** sends one request per file, each bound to the
  observed revision with its own intent key. Retrying reuses the original key
  for failed files only; stale files must be refreshed instead.
- **Download** saves files one after another. Your browser may ask permission
  to download multiple files.
- **Delete from printer** shows every exact path in one confirmation, with the
  irreversible-deletion and path-race acknowledgements asked once for the
  batch. The server still checks each file. Results are reported per file; a
  delete whose outcome is unknown is never resent automatically.

Preview records and images load lazily from PrintFarmer's local database and
storage for visible items. Browsing or opening details never contacts a
printer. Metadata and thumbnails are acquired in bounded background slices only
when the printer is confirmed idle. Saved images survive restarts and remain
readable while the printer is busy or offline. API replicas must share the
database and Gcode storage volume; the default thumbnail capacity is 512 MiB.
At capacity, healthy images are retained and metadata collection continues.
See [storage setup and limits](PRINTER_FILE_CATALOG_API.md#shared-thumbnail-storage-and-upgrade-requirements).

Per-printer automatic discovery, scan status, and **Force refresh** live in the
**Files** section of the printer's Edit dialog. Those changes apply immediately
and are not part of the form save. Guided mode explains this in the existing
paragraph; Expert mode provides an info tooltip beside **Automatic file
discovery**: "Applies immediately; not saved with this form." This help control
has a larger touch target on coarse-pointer devices; desktop appearance is
unchanged. On those devices, including touchscreen laptops used with a mouse,
focused help stays open when the pointer leaves; blur and Escape still dismiss it.
Global discovery cadence and budgets remain under Admin Settings > Files.

The icon-only **Force refresh** control, to the right of the table/card view
toggle on **On printers**, scans every online printer you can manage with bounded
parallelism. The catalog's `maxConcurrentIo` sets the client pool size: two by
default, configurable from one to 16 under Admin Settings > Files. The database
still enforces the shared I/O budget across API replicas and background work.
Both refresh controls retain accessible names and tooltips, show a busy
indicator, and cannot be activated again until refresh and cache reload finish.
An observed server scan also keeps the affected control inactive.

Both controls bypass automatic-discovery switches, schedule, and backoff for
inventory, and mark background enrichment due. They still require a
confirmed-idle printer and a free I/O slot; idle status is checked again during
the scan and before publication. The client retries only a confirmed
`source_busy` response, within a two-minute capacity-wait window. This is separate
from the scan's own two-minute budget. Other failures, including timeouts with an
unknown outcome, are not automatically replayed. Success means a complete
listing was published, not merely scheduled; failures name the printer and
reason without stopping the remaining printers.

Images are reacquired later by the background pipeline, not by opening the
panel or waiting for force refresh. A complete listing does not guarantee every
image is ready. Same-source images remain visible while revalidation is pending.
Files pinned by unfinished operations retain their action revision; enrichment
does not change that revision. Automatic discovery must be enabled for the
background enrichment pass.

The recent Copy or Queue selector updates the selected operation when its
progress panel receives a newer state. Other recent operations refresh every two
seconds while a listed or selected operation has background work, and every
30 seconds otherwise. If the selected operation leaves the recent list, its
progress panel keeps the latest state it has received.

The printer-file dialog links to the printer-scoped catalog. The React G-code harvest
wizard, management page, progress UI, and harvest-filtered library view are
retired, and the legacy harvest backend, its history tables, and the
`gcode_harvest` permission were permanently removed (#3531). Library files
imported by earlier harvests remain. Printed-parts inventory harvesting is a
separate workflow and is unchanged, as is the mobile app.

### Slice Page
Standalone browser-based 3D slicer application for converting models to G-code.

**Location:** `/slice`

**Features:**
- Full-featured slicer UI (OrcaSlicer/PrusaSlicer-like)
- 3D model preview and manipulation
- Slicer profile selection
- Real-time parameter adjustment
- Print preview and analysis
- Direct output to print queue

**Importing from a URL:** In **Add Model → Enter URL**, use a direct download
link to an STL, PLY, or 3MF model. The response is validated before an object is
added to the plate. Web pages, JSON responses, empty files, and invalid meshes
show an error notification without changing the plate; retry with a model link.

**Note:** This is a dedicated application interface separate from Files management. It provides an immersive slicing experience as a first-class application feature.

### Admin Control Center And Settings

Configuration uses a shared URL-driven SettingsShell, separate from operational tools.
Farm & Admin Settings now uses grouped direct-leaf navigation, while personal
settings keeps its smaller profile category/sub-tab workspace.

| Route | Scope | Access |
|---|---|---|
| `/settings` | Personal | Any authenticated user |
| `/admin/settings` | Farm & Admin configuration | Resource-specific grants; Slicer Profiles requires farm_admin |
| `/admin` | Control Center hub | Authenticated, permission-filtered destinations |
| `/admin/status`, `/admin/login-audit` | Operations | system_settings:admin |
| `/admin/workers` | Operations | dispatch-settings:manage |
| `/admin/data-management` | Operations | data_management:admin |
| `/admin/power-monitors` | Standalone configuration | power_monitors:admin |

The `/admin` Control Center is intentionally attention-first. Authorized
overview users see the server-ranked **Needs attention** list first, followed by
a compact **System health checks** band that preserves the server's overall status,
subsystem statuses, unknown values, and `checkedAt` timestamp. An empty
attention list only receives the all-clear message when every reported
subsystem is healthy; an empty or degraded/unknown overview remains explicitly
non-reassuring. Loading and network-error states include accessible feedback and
a retry action without hiding the dashboard's usable links.

**Needs attention is bounded, not truncated.** The hub previously rendered every
attention item, so a farm with a realistic alert volume saw the list take over the
console and push health and the operational tools below the fold. It now shows a
preview — 3 items at `sm` and wider, 1 below — with a "Show all N" / "Show fewer"
disclosure button (`aria-expanded` + `aria-controls`). The bound comes from the item
count, not a fixed height, so content still reflows at 200% zoom instead of being
clipped. Expanding reveals every item inside a labelled, focusable scroll region
capped at `min(560px, 70dvh)`; the collapse button sits outside that region so it can
never be scrolled away, and collapsing returns focus to it. Collapsing never implies
resolution: the summary always states the total and severity mix and explicitly calls
out any **Errors** the preview is hiding. Server ranking (Error > Warning > Info) is
sliced, never re-sorted.

**Two health summaries, two domains.** The hub's health band reports *subsystem
health checks* from `/api/admin/overview` (its badge reads "Health checks: …"),
while the **System pill** in the top bar reports *service health* — versions and host
load — from `/api/system/info`. These are different feeds and can legitimately
disagree, so each states what it measures and points at the other. A "Critical"
service pill alongside "nothing needs your attention" is a domain difference, not a
contradiction.

### System Status

`/admin/status` uses `GET /api/system/info` for application version, uptime, hostname,
CPU, memory, disk, database engine/version and migration heads, and service health.
The endpoint requires `system_settings:admin`, including custom roles with that
permission, and returns `no-store` responses. Ordinary users cannot read these details.

The response retains its root `app`, `services`, `cpu`, `memory`, `disk`, and `database`
fields; the obsolete `inventory` property and verified-release readiness/discovery
pipeline were removed in #3289. The frontend must stop consuming that property in
the same integrated change. Background monitor versions remain `Unknown`: monitor
names are not installed application versions.

Worker rows in `services` report their application build as `version` and their
separate slicer engine version as optional `engineVersion`. Legacy worker builds
remain `Unknown`. Health uses registry status and heartbeat freshness, with offline,
stale, unknown, or unavailable sources marked degraded and explicit worker errors
critical. Disabled workers are omitted. Empty optional registries add no rows;
unavailable registries are logged and shown as degraded, not a healthy empty set.
Worker endpoints, credentials, replica IDs, and raw capabilities are never returned.
No worker endpoint requests are needed to assemble system status.

The simple farm-admin release notification at `/api/admin/release-updates` is
independent of system status and remains unchanged. It checks the installed channel
and provides manual upgrade guidance, without applying updates.

**A failed refresh keeps the last-known snapshot.** React Query retains the last
successful overview when a background refetch fails, so the hub distinguishes two
failures. With no snapshot at all it shows the error state and a retry. With a
snapshot already on screen it keeps the attention items and subsystem tiles,
labels the band "Last checked at …", and renders a warning notice naming the
time the data is from plus a "Try again" retry. A stale healthy snapshot never
renders as a live all-clear — the reassuring "nothing needs your attention"
message requires a *current* healthy overview, so a failed refresh downgrades it
to an explicitly non-reassuring message instead. The overall status badge itself
also carries the caveat ("Health checks: Healthy (cached)"), so a user who
navigates straight to the badge cannot read a cached status as a live one.

**Collapsing never strands keyboard focus.** Rows unmount both when the user
collapses the list and when a background poll shrinks the feed below the cap
(which unmounts the toggle too). If focus was inside those rows it would
otherwise fall to the document body. The panel restores it — to the toggle when
that still exists, otherwise to the named panel container. Recovery is
conditional on focus having been inside the panel *and* on the element that held
it having actually left the document, so a poll can never pull focus away from
whatever the operator was actually doing, nor from a spot they deliberately
clicked.

The final band contains only permission-filtered destinations. **Operations**
lists the day-to-day shortcuts: System Status, Workers & Jobs (opened on the
Jobs tab), Login Audit, Data Management, Maintenance, Analytics, and
Auto-Dispatch. **Configuration** lists any permitted configuration destination
that lives outside the settings shell — Catalog (`/catalog`), Locations
(`/locations`), and Power Monitors (`/admin/power-monitors`) — so a delegate
whose only grant is one of those still has somewhere to go. A separate
**Farm & Admin Settings** entry is shown only when the destination registry
exposes an accessible destination under `/admin/settings`, so it is never a
dead-end link. The "no operational tools" empty state appears only when the
whole band is empty. The former “Everything you can manage” directory is not
rendered.
Delegated users retain their permitted destinations even when they cannot fetch
the system overview.

The configuration shell is driven by URL parameters:

- `?scope=<user|system>` — which shell you are in (defaults from the route).
- `?tab=<categoryId>` — category within the scope.
- `?sub=<subPageId>` — sub-page within the tab.
- `?q=<query>` — search the current sub-page's metadata.
- `?field=<Section.Property>` — deep-link to one property row.

Exactly ONE settings page mounts at a time. `/admin/settings` also renders a
persistent **Search all settings** box that searches across permitted
destinations and exact section-qualified fields without auto-navigating while
the user types; explicit Enter/click selection is what changes route and it
uses the same dirty-draft guard as sidebar and palette navigation.

The metadata-driven pages
(`<SettingsPage>`) filter by group and render fields from the backend metadata
API — no hand-written forms per property. Bespoke sub-pages (Bed Types,
Users, Roles, Tags, Quotas, Slicer Profiles, Webhooks) render existing embedded
components. Operations use standalone framed pages. Power Monitors, Locations and
Catalog remain standalone configuration links, reachable from the Control Center
only — the settings sidebar does not list them (see below).

Cameras are not a settings sub-page; they live at `/cameras` in the main
navigation (see [Cameras](./FEATURES.md#cameras)). Camera editing there uses the
fine-grained `cameras:admin` permission and loads
configuration before enabling fields or saving; the playback proxy paths are not
editable camera targets. Stored URL credentials
are hidden. Leaving a URL unchanged preserves its saved credentials, while
replacing it overwrites the saved URL and credentials. If configuration cannot
load, close and reopen the dialog to retry; saving remains disabled.

For the full architecture, tab-to-group map, save model, Essential mode, and
palette details, see [SETTINGS_ARCHITECTURE.md](./SETTINGS_ARCHITECTURE.md).

#### One Default Home Per Admin Destination

Every admin destination is reachable from exactly one default surface, and the
Admin Control Center is that surface for the admin area.

- The main navigation rail has a single `Admin` entry pointing at `/admin`. It
  carries **no** default entries for Maintenance, Locations, Analytics,
  Auto-Dispatch, Catalog, or Printed Parts — those are Control Center
  destinations. Users can pin any authorized destination to the rail.
- The `Admin` entry is shown to anyone who can reach at least one hub tile, so
  a delegate holding only, say, `queue:read` or `catalog:admin` still reaches
  their destination — nothing is stranded by the removals.
- The Control Center does not link to itself. Child pages linking *back* to the
  hub, breadcrumbs, and contextual object actions are different surfaces and are
  unaffected.
- The Farm & Admin Settings sidebar lists only settings categories that render
  inside the shell. The `Standalone configuration` link strip appears solely as a
  recovery affordance, for a delegate who can open the shell but has no category
  in it.

Opt-in pinning of an admin destination onto the rail is tracked separately
(#2527); a user-chosen pin is not a default home.

#### Canonical Admin Routes

Admin navigation links directly to the current settings or management shell URL.
When a route changes, update its internal callers and tests in the same change;
do not add bookmark-compatibility aliases.

### Command Palette (Ctrl+K)

`GlobalCommandPaletteProvider` is mounted globally in `Layout.tsx`, so
`Ctrl+K` (or `Cmd+K` on macOS) works on every authenticated route — not just
settings pages.

Items come from four sources:

1. **Places** — every registered admin destination.
2. **User settings sections** — user-scope settings-nav entries.
3. **Individual settings properties** — one row per property (farm_admin only),
   each linking to a `?field=Section.Property` deep-link on the appropriate
   sub-page.
4. **Actions** — Sign out, Refresh admin overview (farm_admin), Switch theme.

The palette is only mounted for authenticated users. Its metadata query is
disabled until first open so signed-out users never trigger a background
`401` on the metadata endpoint.

## Component Library

### Layout Components

**PageHeader**
```tsx
<PageHeader 
  title="Printers" 
  subtitle="Manage your 3D printers"
/>
```

**Card**
```tsx
<Card className="bg-white shadow-md">
  <CardHeader>Title</CardHeader>
  <CardBody>Content</CardBody>
</Card>
```

**Grid**
```tsx
<Grid cols={3} gap={4}>
  {items.map(item => <GridItem key={item.id}>{item}</GridItem>)}
</Grid>
```

### Form Components

**Form Input**
```tsx
<Input
  label="Printer Name"
  value={name}
  onChange={(e) => setName(e.target.value)}
  required
  placeholder="e.g., Printer 1"
/>
```

**Select Dropdown**
```tsx
<Select
  label="Select Location"
  value={locationId}
  onChange={(e) => setLocationId(e.target.value)}
  options={locations.map(l => ({ value: l.id, label: l.name }))}
/>
```

**Form Buttons**
```tsx
<FormButtons>
  <Button type="submit" variant="primary">Save</Button>
  <Button type="button" variant="secondary" onClick={onCancel}>Cancel</Button>
</FormButtons>
```

### Data Display

**Table**
```tsx
<Table>
  <TableHeader>
    <TableRow>
      <TableCell>Name</TableCell>
      <TableCell>Status</TableCell>
      <TableCell>Actions</TableCell>
    </TableRow>
  </TableHeader>
  <TableBody>
    {items.map(item => (
      <TableRow key={item.id}>
        <TableCell>{item.name}</TableCell>
        <TableCell><StatusBadge status={item.status} /></TableCell>
        <TableCell>
          <Button variant="small">Edit</Button>
        </TableCell>
      </TableRow>
    ))}
  </TableBody>
</Table>
```

**Badge**
```tsx
<Badge color="success">Online</Badge>
<Badge color="error">Offline</Badge>
<Badge color="warning">Idle</Badge>
```

## Printer Card Component

Displays individual printer status with real-time updates.

### Features

- **Printer Name** - Bold heading
- **Server URL** - Connection address
- **Status Indicator** - Online/offline badge
- **Temperature Display** - Current hotend/bed temps
- **Progress Bar** - Current job progress
- **Quick Actions** - Pause/resume/cancel buttons
- **Location Badge** - Current assigned location

### Usage

```tsx
import { PrinterCard } from '@/components/PrinterCard';

<PrinterCard 
  printer={printerData}
  onSelect={() => navigateToPrinter(printer.id)}
  onAction={(action) => handlePrinterAction(printer.id, action)}
/>
```

## Location Components

### LocationManagement
Administrative UI for managing locations.

**Capabilities:**
- List all active locations with printer counts
- Create new location with name/description
- Edit location details
- Delete location (soft delete)
- Export location list

**Usage:**
```tsx
<LocationManagement />
```

### LocationSelector
Reusable dropdown for selecting a location (used in printer forms).

**Features:**
- Auto-load locations from API
- Show printer count per location
- Optional "unassigned" option
- Disabled state support

**Usage:**
```tsx
<LocationSelector
  value={selectedLocationId}
  onChange={(locationId) => setLocation(locationId)}
  includeUnassigned={true}
/>
```

### PrinterLocationDragDrop
Interactive drag-and-drop interface for assigning printers to locations.

**Location:** `src/Web/ReactApp/src/components/PrinterLocationDragDrop.tsx`

**Layout:**
```
┌─────────────────────────────────────────┐
│ Unassigned  │ Location 1  │ Location 2  │
│ (4 items)   │(2 items)    │(3 items)    │
├─────────────┼────────────┼────────────┤
│[Printer A]  │[Printer C] │[Printer E] │
│[Printer B]  │[Printer D] │[Printer F] │
│[Printer G]  │            │            │
│[Printer H]  │            │            │
└─────────────┴────────────┴────────────┘
```

**Features:**
- Drag printers from "Unassigned" to assign
- Drag between locations to move
- Drag back to "Unassigned" to unassign
- Visual feedback: opacity 50% while dragging
- Drop zone highlighting (blue dashed border)
- Location cards show printer counts
- Error messages for failed operations
- Responsive grid (1 col mobile, 3 cols desktop)
- Automatic API updates on drop

**Sub-component - PrinterCard:**
- Printer name and server URL
- Draggable with visual feedback
- Hover effects

**API Integration:**
- `GET /api/printers` - Load all printers
- `POST /api/printers/{id}/location` - Assign to location
- `DELETE /api/printers/{id}/location` - Unassign

**Usage:**
```tsx
<PrinterLocationDragDrop />
```

## Drag and Drop Component

### PrinterLocationDragDrop
Interactive drag-and-drop interface for assigning printers to locations.

**Layout:**
```
┌─────────────────────────────────────────────────────────────┐
│  Unassigned    │  Location 1    │  Location 2    │  Location 3
│  (drag printers here)  (drop zone)    (drop zone)    (drop zone)
│                │                │                │
│  [Printer A]   │  [Printer D]   │  [Printer F]   │  [Printer H]
│  [Printer B]   │  [Printer E]   │  [Printer G]   │
│  [Printer C]   │                │                │
└─────────────────────────────────────────────────────────────┘
```

**Features:**
- Drag from unassigned to assign
- Drag from location to unassigned
- Visual feedback (opacity, border color)
- Hover effects on drop zones
- Error messages on failure
- Printer count display

**Usage:**
```tsx
<PrinterLocationDragDrop />
```

## Styling System

### Color Palette

```css
/* Primary */
--color-primary: #3b82f6;      /* Blue */

/* Status Colors */
--color-success: #10b981;      /* Green */
--color-warning: #f59e0b;      /* Amber */
--color-error: #ef4444;        /* Red */

/* Neutral */
--color-neutral-50: #f9fafb;
--color-neutral-100: #f3f4f6;
--color-neutral-200: #e5e7eb;
--color-neutral-900: #111827;
```

### Responsive Breakpoints

- **xs**: 0px and up
- **sm**: 640px and up
- **md**: 768px and up
- **lg**: 1024px and up
- **xl**: 1280px and up
- **2xl**: 1536px and up

### Example Responsive Design

```tsx
<div className="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4 gap-4">
  {/* 1 column mobile, 2 tablet, 3 desktop, 4 large desktop */}
</div>
```

## Error Handling

### Error Boundary

```tsx
<ErrorBoundary fallback={<ErrorFallback />}>
  <YourComponent />
</ErrorBoundary>
```

### Error Messages

- **Toast Notifications** - Temporary messages (success, error, warning)
- **Form Errors** - Inline validation messages
- **Page Errors** - Full-page error display with recovery options

### Example

```tsx
const [error, setError] = useState(null);

try {
  const result = await locationService.createLocation(data);
  showToast('Location created successfully', 'success');
} catch (err) {
  setError(err.message);
  showToast('Failed to create location', 'error');
}
```

## Forms and Validation

### Form Pattern

```tsx
import { useForm } from 'react-hook-form';
import { zodResolver } from '@hookform/resolvers/zod';
import { z } from 'zod';

const schema = z.object({
  name: z.string().min(1, 'Name is required'),
  description: z.string().optional(),
});

export function MyForm() {
  const { register, handleSubmit, formState: { errors } } = useForm({
    resolver: zodResolver(schema),
  });

  const onSubmit = async (data) => {
    // Handle submission
  };

  return (
    <form onSubmit={handleSubmit(onSubmit)}>
      <Input {...register('name')} error={errors.name?.message} />
      <Button type="submit">Submit</Button>
    </form>
  );
}
```

## Real-time Updates

### Using SignalR Context

```tsx
import { useSignalR } from '@/contexts/SignalRContext';

export function PrinterStatus() {
  const { printers, isConnected } = useSignalR();

  return (
    <div>
      <ConnectionStatus connected={isConnected} />
      {printers.map(p => (
        <PrinterCard key={p.id} printer={p} />
      ))}
    </div>
  );
}
```

### Manual Event Listening

```tsx
import { useEffect } from 'react';
import { signalRConnection } from '@/services/printerSignalR';

export function JobMonitor() {
  useEffect(() => {
    const handler = (jobData) => {
      console.log('Job updated:', jobData);
      // Update UI
    };

    signalRConnection.on('jobProgressUpdated', handler);

    return () => {
      signalRConnection.off('jobProgressUpdated', handler);
    };
  }, []);

  return <div>Job Monitor</div>;
}
```

## Loading States

### Skeleton Loading

```tsx
import { Skeleton } from '@/components/Skeleton';

{isLoading ? (
  <Skeleton className="h-64 w-full" />
) : (
  <PrinterGrid printers={printers} />
)}
```

### Loading Spinner

```tsx
import { Spinner } from '@/components/Spinner';

{isLoading && <Spinner />}
```

## Modal Dialogs

```tsx
import { Modal, ModalHeader, ModalBody, ModalFooter } from '@/components/Modal';

<Modal isOpen={isOpen} onClose={onClose}>
  <ModalHeader>Create New Location</ModalHeader>
  <ModalBody>
    <Form onSubmit={onSubmit} />
  </ModalBody>
  <ModalFooter>
    <Button onClick={onClose}>Cancel</Button>
    <Button variant="primary">Create</Button>
  </ModalFooter>
</Modal>
```

## Accessibility

### ARIA Labels

```tsx
<button aria-label="Delete printer" onClick={handleDelete}>
  <TrashIcon />
</button>
```

### Keyboard Navigation

- **Tab** - Navigate between elements
- **Enter** - Activate button/link
- **Escape** - Close modal/menu
- **Arrow Keys** - Navigate menu items

## Performance Tips

### Code Splitting

```tsx
import { lazy, Suspense } from 'react';

const AdminPage = lazy(() => import('@/pages/AdminPage'));

<Suspense fallback={<Spinner />}>
  <AdminPage />
</Suspense>
```

### Memoization

```tsx
import { memo } from 'react';

export const PrinterCard = memo(function PrinterCard({ printer }) {
  return <Card>{printer.name}</Card>;
});
```

### Query Optimization

```tsx
import { useQuery } from '@tanstack/react-query';

const { data: printers } = useQuery({
  queryKey: ['printers'],
  queryFn: () => printerService.getAllPrinters(),
  staleTime: 1000 * 60, // 1 minute
});
```

## Development Guidelines

### Component Naming
- Use PascalCase for component filenames and exports
- Use descriptive names (e.g., `PrinterCard` not `Card`)
- Group related components in subdirectories

### Props Typing
```tsx
interface PrinterCardProps {
  printer: Printer;
  isSelected?: boolean;
  onSelect?: (printer: Printer) => void;
}

export function PrinterCard({ printer, isSelected, onSelect }: PrinterCardProps) {
  // ...
}
```

### Hook Usage
- Use custom hooks to share component logic
- Hook names start with `use` (e.g., `usePrinter`)
- Keep hooks focused on single concern

### TypeScript Type Organization

All TypeScript types are organized in feature-based files in `src/types/`:

| File | Purpose | Key Types |
|------|---------|-----------|
| `api.ts` | Backend API DTOs | Printer, GcodeFile, QueueJob, PrinterBackend |
| `models.ts` | 3D model management | Model, ModelTag, ModelListItem |
| `queue.ts` | Print queue management | JobStatus, JobAction, HistoryJob, ModelStats |
| `gcode.ts` | G-code file management | GCodeFile, FileEntry |
| `slicer.ts` | Slicer configuration | MaterialType, SlicerSettingsDto, MaterialPreset |
| `admin.ts` | Admin interface | User, Role, SystemLog, TagOption |
| `components.ts` | Component props | 77+ component prop interfaces |

**Import patterns:**
```tsx
// Feature types
import type { Model, ModelTag } from '@/types/models';
import type { JobStatus, HistoryJob } from '@/types/queue';

// Component props
import type { ModelListViewProps } from '@/types/components';

// API types
import type { Printer, GcodeFile } from '@/types/api';
```

**Guidelines:**
- Add new types to the appropriate feature file
- Use named exports for all types
- Add JSDoc comments explaining the purpose
- Avoid circular imports between type files

## Testing Components

```tsx
import { render, screen } from '@testing-library/react';
import { PrinterCard } from '@/components/PrinterCard';

describe('PrinterCard', () => {
  it('displays printer name', () => {
    render(<PrinterCard printer={{ name: 'Test' }} />);
    expect(screen.getByText('Test')).toBeInTheDocument();
  });
});
```
