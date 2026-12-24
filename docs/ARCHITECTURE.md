# PrintFarmer Architecture

## System Overview

PrintFarmer uses a **two-tier client-server architecture** with real-time communication via SignalR.

```
┌────────────────────────────────────────┐
│     React TypeScript Frontend          │
│   (Vite @ localhost:3000)              │
│  - Dashboard UI                        │
│  - Printer management                  │
│  - Location organization               │
│  - CSV import/export                   │
├────────────────────────────────────────┤
│  HTTP/REST + WebSocket (SignalR)       │
├────────────────────────────────────────┤
│   ASP.NET Core 10 API Backend          │
│ (Kestrel @ localhost:5245)             │
│  - REST API endpoints                  │
│  - Backend Plugin Architecture:        │
│    • Moonraker (Klipper)               │
│    • PrusaLink (Prusa)                 │
│    • OctoPrint                         │
│    • SDCP (Generic printers)           │
│    • FlashForge (FlashForge printers)  │
│    • Prusa Connect Local (monitoring)  │
│    • Core (base interfaces)            │
│  - Background services                 │
│  - Job queue management                │
│  - Profile/catalog management          │
│  - Real-time hub (SignalR)             │
├────────────────────────────────────────┤
│    Entity Framework Core ORM           │
├────────────────────────────────────────┤
│      Multi-Database Support            │
│  SQLite • PostgreSQL                   │
│  SQL Server                            │
└────────────────────────────────────────┘
```

## Backend Architecture

### Layered Design

```
Controllers (REST API entry points)
     ↓
Services (Business logic, orchestration)
     ↓
Repositories (Data access)
     ↓
Entity Framework Core (ORM)
     ↓
Database (SQLite/PostgreSQL/SQL Server)
```

### Printer control ownership

Backend plugins are the authority for translating semantic printer actions into
their backend protocol. Shared services pass the configured `Printer.BackendUrl`
and credentials through capability interfaces; they must not select Moonraker
ports, build firmware commands, or infer supported controls from backend names.
The redundant `PrinterBackendEndpointResolver` is removed.

`PrintersService` coordinates lookup and application results.
`OperatorPrintControlService` checks printer visibility, sends interactive
print controls without waiting for dispatch or physical-actuation locks,
and reconciles only a matching job and attempt. Manual motion and new starts
retain database fencing. Plugins provide command translation,
transport, supported-operation facts, and fresh backend safety evidence.
Manual motion uses one ordinary authenticated HTTP send and returns backend
acceptance, not proof of physical completion. There is no tracked-motion worker,
command channel, receipt, or recovery workflow; uncertain sends are never
automatically replayed. Attempt-bound print lifecycle safeguards remain separate.
A broad legacy interface is not evidence that every method is implemented.

API and frontend addresses remain separate. Moonraker camera discovery queries
the backend API while the plugin resolves relative webcam URLs against the
configured frontend port. Model-specific camera defaults and triggered snapshot
selection also belong to the plugin; camera persistence remains shared.

This boundary applies to control execution and capability projection. Existing
catalog/onboarding inference and legacy import/export normalization are separate
responsibilities and are not redesigned by this control-path refactor.

### Key Components

#### Controllers
REST API endpoints organized by feature:
- `PrintersController` - Printer CRUD and management
- `LocationsController` - Location organization
- `CatalogController` - Printer models and manufacturers
- `DiscoveryController` - Network printer discovery
- `JobQueueController` - Job queue management
- `TagsController` - Job tagging and categorization
- `MaintenanceController` - Maintenance tracking
- `JobSchedulingController` - Job scheduling and automation
- `RetriesController` - Job retry management

Maintenance analytics read paths use no-tracking scalar projections.
Cost analysis groups positive costs by numeric year/month in the database
(decimal sums), and uptime projects one row per printer with scoped log counts
and downtime sums. Lifespan retains database component grouping and ordered
date/hour history, but does not materialize maintenance entities or interval
lists. Its transfer still scales with qualifying history; cost transfers only
populated monthly buckets and uptime only printer summaries. Existing indexes
are unchanged. Toolhead gating, rolling cost cutoff (including future records),
eight-hours-per-day fallback, rounding, response contracts, and the separate
per-log trends query are preserved.

`MaintenanceAnalyticsProviderTests` covers SQLite execution, query shape,
entity materialization, and parity for both toolhead feature states. Its
Docker-category PostgreSQL/SQL Server tests require `PFARM_TEST_POSTGRES_CONN`
and `PFARM_TEST_SQLSERVER_CONN`, respectively, plus permission to create a
uniquely named disposable database. They migrate and remove only that database,
never the database named in the supplied connection string. Missing connections
fail explicitly rather than imply provider verification.
The provisioned CI provider lane explicitly selects both Docker-category
analytics cases from the infrastructure assembly and archives
`maintenance-provider-tests.trx`. It verifies both exact fixture/method names
passed, so an unrelated green provider suite cannot substitute for execution.

#### Services
Business logic layer:
- `PrinterService` - Printer management, state tracking
- `LocationService` - Location CRUD and organization
- `DiscoveryService` - Moonraker/PrusaLink discovery
- `JobQueueService` - Job management and monitoring
- `BackendClientService` - Abstracts different printer APIs
- `CatalogService` - Model and manufacturer management

#### Clients
External API integration (typed HTTP clients via Refit):
- `IMoonrakerClient` - Moonraker API (Klipper firmware)
- `IPrusaLinkClient` - PrusaLink API (Prusa 3D printers)
- `IOctoPrintClient` - OctoPrint API
- `ISdcpClient` - SDCP protocol (generic printers)
- `IFlashForgeClient` - FlashForge printer API
- `IPrusaConnectLocalClient` - Prusa Connect Local API (GET reads; pause/resume/stop commands; per-device home, jog, extrude, heater, speed and flow commands; chamber sensor and target; upload-and-start dispatch)
- `ISpoolmanClient` - Spoolman integration (filament tracking)

#### Repositories
Data access abstraction:
- `PrinterRepository` - Printer persistence
- `LocationRepository` - Location persistence
- `JobRepository` - Job tracking
- `CatalogRepository` - Model/manufacturer data

#### Hubs (SignalR)
Real-time communication:
- `PrinterHub` - Live printer status updates
  - `printerUpdated` - Status change event
  - `printerConnected` - Printer comes online
  - `printerDisconnected` - Printer goes offline
  - `jobProgressUpdated` - Job progress events
  - `jobAutoDispatched` - Auto-dispatch event (when job auto-assigned)
  - `dispatchSuggestion` - Dispatch suggestion event (Suggest mode)
  - `dispatchFailed` - Dispatch failure event

### Database Schema

#### Core Entities

```
Printers
├── Id (GUID)
├── Name (string)
├── Url (string)
├── ApiKey (encrypted)
├── BackendType (enum: Moonraker, PrusaLink, SDCP)
├── LocationId (FK → Locations)
├── IsActive (soft delete)
├── CreatedAt, ModifiedAt
└── Location (navigation)

Locations
├── Id (GUID)
├── Name (string, unique)
├── Description (string, optional)
├── PrinterCount (int, denormalized)
├── IsActive (soft delete)
├── CreatedAt, ModifiedAt
└── Printers (navigation collection)

Jobs
├── Id (GUID)
├── PrinterId (FK)
├── Filename (string)
├── Status (enum: Queued, Printing, Completed, Error)
├── Progress (decimal)
├── StartedAt, CompletedAt
└── Printer (navigation)

Catalog (Manufacturers & Models)
├── Manufacturer
│  ├── Id
│  ├── Name (unique)
│  └── Models (navigation)
└── PrinterModel
   ├── Id
   ├── Name
   ├── ManufacturerId (FK)
   └── Specifications (JSON)

ModelCollection
├── Id (GUID)
├── Name (string)
├── Description (string, optional)
├── OwnerUserId (GUID, cross-context reference — no FK)
├── IsShared (bool)
├── Revision (long, per-entity, app-incremented — sync base revision)
├── ConcurrencyToken (GUID, optimistic-concurrency ETag)
├── CreatedAt, UpdatedAt
└── Memberships (navigation collection)

ModelCollectionMembership
├── Id (GUID)
├── CollectionId (FK → ModelCollections, cascade)
├── ModelId (GUID, cross-context reference to Model3D — no FK)
├── Revision (long, per-entity)
├── CreatedAt, UpdatedAt
└── Collection (navigation)

LibrarySyncChange (append-only sync journal + tombstones)
├── Revision (long, store-generated identity PK — global monotonic cursor)
├── EntityType (string enum: ModelCollection | ModelCollectionMembership | Tag)
├── EntityId (GUID, soft reference — no FK, survives hard delete)
├── Operation (string enum: Create | Update | Delete)
├── OwnerUserId (GUID?, owner at time of change)
├── Visibility (string enum: Private | Shared)
├── ActorUserId (GUID, who made the change)
└── Timestamp (UTC)
```

#### Features

**Soft Deletes**: All major entities have `IsActive` boolean flag for soft deletion  
**Timestamps**: All entities track `CreatedAt` and `ModifiedAt` in UTC  
**Normalization**: Printer counts denormalized on Location for performance  
**Encryption**: Printer API keys and passwords and webhook secrets are encrypted at rest in the database. At startup, legacy plaintext values are protected once; values that cannot be decrypted or stored are left unchanged, counted in the startup log, and flagged (without values or counts) by the `credential-encryption` health check. The check reflects the latest startup run: after re-entering flagged credentials, restart PrintFarmer to clear it. The run has a two-minute budget and never blocks startup; an unfinished run is reported as degraded. Docker deployments must set `DATAPROTECTION_KEYS_PATH` to the persistent key volume so protected values survive container recreation  
**Cross-Context References**: Some entities (e.g. `ModelCollectionMembership.ModelId`, `OwnerUserId`) reference records owned by another bounded context/DbContext. These are stored as plain GUIDs with **no EF foreign key**; existence is validated at the service layer through the model query abstraction, following the tag/context-boundary precedent.

#### Library Sync Journal (issue #844)

The library sync layer records an append-only change journal that a desktop client can pull to
mirror collection/membership state (epic #835; the pull/apply endpoints are described in the
[Library Sync Pull/Apply Endpoints](#library-sync-pullapply-endpoints-issue-845) section below).

- **`LibrarySyncChange`** is the journal. Its `Revision` is a **store-generated identity** primary
  key, which is provider-safe and strictly monotonic across PostgreSQL (`bigint` identity),
  SQL Server (`IDENTITY`), and SQLite (`AUTOINCREMENT`). Ordering by `Revision` is the pull cursor.
- **Transactional atomicity**: `ILibrarySyncJournal.Record(...)` enlists a journal row into the
  same `AppDbContext` change tracker used by `EfModelCollectionRepository`. The service's single
  `SaveChangesAsync` commits the entity mutation and its journal entry in one transaction, so
  state and journal cannot diverge. Every collection/membership mutation
  (create/update/delete/set-shared/add-member/remove-member/replace-members) journals an entry.
- **Durable tombstones**: a `Delete` journal row has **no foreign key** to the entity it
  references, so it persists after the row is hard-deleted. Deleting a collection first emits a
  membership `Delete` tombstone for each current membership and then a collection `Delete`
  tombstone, letting a puller propagate removals.
- **Optimistic concurrency**: `ModelCollection` and `Tag` carry a `Revision` (base revision) and a
  `ConcurrencyToken` (`IsConcurrencyToken`, regenerated each write). `TagService.UpdateTagAsync`
  guards on an `ExpectedRevision` and throws `TagConcurrencyException` (HTTP 409) on a stale write.
  The token is a plain `Guid` (not `rowversion`/`xmin`) to stay portable across all providers,
  including SQLite. These columns are additive with safe defaults, so the change is
  backward-compatible.

#### Library Sync Pull/Apply Endpoints (issue #845)

`LibrarySyncService` (behind `ILibrarySyncService`) and `LibrarySyncController` expose the journal
to desktop clients as a cursor-based **pull** and a batched, transactional **apply**. Both reuse the
#843 collection repository and the #844 journal, so mutations and their journal rows still commit
under one unit of work (exactly-once journaling).

- **Pull** — `GET /api/library-sync/changes?cursor={opaque}&limit={n}`:
  - Orders strictly by the monotonic `Revision` and pages deterministically. The service fetches
    `pageSize + 1` rows to compute `hasMore` without a second query.
  - `limit` is clamped to `[1, MaxPageSize=500]` (`DefaultPageSize=100`). The `cursor` is an opaque,
    validated token (`SyncCursor`) encoding only the last-seen revision; a malformed cursor yields
    HTTP 400 (`InvalidSyncCursorException`), never a leak.
  - **Visibility is always enforced in-store** via `GetVisibleChangesSinceAsync`: a non-admin sees
    only rows they own, `Shared` rows, or owner-less rows; an admin sees all. Because filtering runs
    in the query — not after paging — a forged cursor can never surface another user's changes.
  - Tombstone (`Delete`) rows flow through so clients propagate removals. The response carries
    `changes`, `nextCursor`, `hasMore`, and `serverRevision` (all camelCase; string enums).
- **Apply** — `POST /api/library-sync/apply`:
  - Accepts up to `MaxBatchSize=500` operations. Each op is authorized with the same
    owner-or-administrator policy as the collection service (`EnsureCanWrite` → HTTP 403 on denial).
  - Collection update/delete require a base revision and/or concurrency token; a stale or missing
    token is rejected (HTTP 409/400) rather than silently overwriting.
  - The batch is processed sequentially **without saving**; conflicts are accumulated. If any
    operation conflicts, the unit of work is abandoned (no `SaveChangesAsync`), rolling the whole
    batch back, and the service throws `SyncConflictException` → **HTTP 409** with a structured body
    of `conflicts` (each carrying the safe **server** version and the **submitted** version) plus the
    current `serverRevision`. A `DbUpdateConcurrencyException` at save time is translated into the
    same 409 shape.
  - **Auto-merge** is limited to genuinely independent collection-membership changes: re-adding an
    existing membership or removing an absent one is idempotent (`merged: true`, no duplicate journal
    row). Idempotent no-ops (deleting an already-gone entity) likewise succeed without journaling.
  - Actor/audit metadata and exactly-once journal semantics are preserved; the endpoints honor
    `CancellationToken` and are backward-compatible (additive routes only).


### Data Flow

#### Printer Status Update
```
External Printer API (Moonraker/PrusaLink)
    ↓
MoonrakerSubscriptionService (background service)
    ↓
PrinterHub.SendAsync("printerUpdated", status)
    ↓
React Client receives real-time update
    ↓
UI re-renders with new state
```

#### Job Assignment
```
React UI: User assigns printer to location
    ↓
POST /api/printers/{id}/location { locationId }
    ↓
PrintersController.AssignLocation()
    ↓
PrinterService.AssignToLocation()
    ↓
LocationService.UpdatePrinterCount()
    ↓
Database updated
    ↓
SignalR broadcast: printerUpdated
    ↓
All connected clients update UI
```

## Location Hierarchy Architecture

The location system organizes printers into a tree structure using the **Adjacency List + Cached Path** approach, enabling hierarchical organization (Warehouse > Floor > Room > Rack) while maintaining query efficiency.

### Schema Design

```
Locations Table
├── Id (GUID, Primary Key)
├── ParentId (FK → Locations, nullable)  — Enables tree structure
├── Name (string)
├── Path (string, indexed)               — Cached materialized path (e.g., "/Warehouse 1/Room A")
├── Depth (int, indexed)                 — Tree depth (0 = root)
├── SortOrder (int)                      — Display order among siblings
├── LocationTypeId (FK → LocationTypes)  — Building, Floor, Room, Rack, etc.
├── PrinterCount (int)                   — Printers directly assigned to this location
├── TotalPrinterCount (int)              — All printers in subtree (denormalized)
├── IsActive (bool)                      — Soft delete flag
├── CreatedAt, ModifiedAt (DateTime)
└── UNIQUE(ParentId, Name)              — No duplicate names at same level
```

### Key Design Decisions

1. **Arbitrary Depth** — No fixed level limit. Customers define their own hierarchy.
2. **User-Defined Types** — LocationType entity allows custom organizational vocabulary (7 seeded types: Building, Floor, Room, Zone, Rack, Shelf, Workstation).
3. **Cached Path** — Single `Path` column (e.g., "/Warehouse 1/Room A/Rack 3") enables:
   - Fast breadcrumb generation without recursion
   - Efficient descendant queries using `Path LIKE '/Warehouse%'`
   - Automatic propagation when moving locations
4. **Printer Assignment** — Printers can attach to ANY level (leaf or intermediate nodes).
5. **Denormalized Counts** — `TotalPrinterCount` avoids expensive recursive counting.

### Tree Operations

**GetTree** (nested hierarchy):
```
Query: SELECT * FROM Locations WHERE IsActive = true
Execution: Build tree in-memory using ParentId as join key
Result: Hierarchical LocationTreeDto with children
```

**GetAncestors** (breadcrumbs):
```
Query: SELECT * FROM Locations WHERE Path LIKE (target Path + '%')
Execution: Path provides direct ancestry chain
Result: Ordered list from root to target node
```

**GetDescendants** (subtree):
```
Query: SELECT * FROM Locations WHERE Path LIKE (parent Path + '%') AND IsActive = true
Execution: Indexed Path lookup eliminates recursion
Result: Flat list of all children/descendants
```

**Move** (reparent with circular reference detection):
```
Checks:
  1. Validate new parent exists
  2. Prevent circular reference (new parent cannot be descendant of node being moved)
  3. Check max depth (prevent trees > 50 levels)
  4. Verify no name duplication at destination level
Operations:
  1. Update Location.ParentId
  2. Recalculate Path and Depth
  3. Cascade Path updates to all descendants
  4. Update TotalPrinterCount for affected nodes
```

### Frontend Components

- **LocationTreePicker** — Tree selector for assignment UI
- **LocationBreadcrumb** — Navigation breadcrumbs using ancestors
- **LocationManagement** — CRUD and drag-drop reorganization
- **LocationSelector** — Dropdown for printer assignment

### API Endpoints

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/locations` | GET | Flat list of all locations |
| `/api/locations/tree` | GET | Full hierarchy (nested) |
| `/api/locations/{id}` | GET | Single location details |
| `/api/locations/{id}/ancestors` | GET | Path to root (breadcrumbs) |
| `/api/locations/{id}/descendants` | GET | All children (subtree) |
| `/api/locations` | POST | Create new location |
| `/api/locations/{id}` | PUT | Update location |
| `/api/locations/{id}/move` | POST | Reparent location |
| `/api/locations/{id}` | DELETE | Soft delete location |

---

## Auto-Dispatch Architecture

The auto-dispatch system scores all available printers against job requirements using a **9-factor multi-criteria algorithm**, enabling intelligent printer selection with full transparency into scoring decisions.

### Scoring Model

**9 Scoring Factors** (4 hard filters + 5 soft scoring):

| # | Factor | Weight | Type | Description |
|---|--------|--------|------|-------------|
| 1 | Material Match | 100 | HARD | Job material must exist on printer |
| 2 | Nozzle Diameter | 100 | HARD | Must match ±0.01mm tolerance |
| 3 | Build Volume | 50 | SOFT | Printer must fit part dimensions |
| 4 | Enclosure | 80 | COND. | Bonus if available; required for some materials |
| 5 | Nozzle Hardness | 80 | COND. | Bonus for hardened nozzles with abrasive materials |
| 6 | Model Match | 60 | SOFT | Bonus for printer model matching job profile |
| 7 | Queue Depth | 30 | SOFT | Penalty: printers with many queued jobs score lower |
| 8 | Preferred | 40 | COND. | Bonus if user marked printer as preferred for material |
| 9 | Availability | 0 | HARD | Pre-filter: must be online, idle, and accepting jobs |

**Hard Filters** eliminate candidates immediately (score = 0, elimination reason logged).  
**Soft Factors** contribute to final score (max 360 points possible).  
**Conditional Factors** apply only in specific scenarios (e.g., enclosure bonus, preferred printer).

### Dispatch Service Architecture

```
JobDispatchService (orchestration)
├── DispatchScorer (algorithm)
│   ├── EvaluateMaterialMatch()
│   ├── EvaluateNozzleDiameter()
│   ├── EvaluateBuildVolume()
│   ├── EvaluateEnclosure()
│   ├── EvaluateNozzleHardness()
│   ├── EvaluateModelMatch()
│   ├── EvaluateQueueDepth()
│   ├── EvaluatePreferred()
│   └── EvaluateAvailability()
├── DispatchLog (audit trail)
│   └── Records every dispatch decision + scores
└── DispatchSettings (configuration)
    └── AutoDispatchEnabled, AutoDispatchMode, IdleThresholdSeconds, MinimumScoreThreshold
```

### Background Service Pattern

The **AutoDispatchBackgroundService** monitors idle printers and queued jobs using an event-driven model:

```
Architecture:
  - Channel<Guid> for fire-and-forget idle notifications
  - SemaphoreSlim(1, 1) to serialize dispatch decisions
  - Per-printer CancellationTokenSource for cancellation
  - DispatchSettings singleton for configuration

Trigger:
  1. Printer goes idle → MoonrakerSubscriptionService publishes idle event
  2. Event queued to Channel<Guid>
  3. Background service dequeues → FindCandidatesAsync(jobId)
  4. Top candidate scored
  5. Based on DispatchSettings.AutoDispatchMode:
     - "Suggest": SignalR notify operator (UI shows recommendation)
     - "Auto": Directly dispatch to top candidate

Safety:
  - Idle threshold (default 30s) prevents mid-print triggers
  - Minimum score threshold prevents low-quality dispatch
  - Max concurrent dispatches limits system load
```

### Dispatch Modes

**Suggest Mode** (Default):
- Operator receives notification: "Recommend Printer X for Job Y (score: 95/100)"
- Operator confirms or selects different printer
- Useful for safety-critical or high-value jobs

**Auto Mode**:
- System automatically dispatches to highest-scoring printer if score ≥ minimumScoreThreshold
- No operator intervention required
- Dispatcher monitors and can manually intervene if needed

### SignalR Events

| Event | Payload | Trigger |
|-------|---------|---------|
| `jobAutoDispatched` | `{ jobId, printerId, score, dispatchedBy, timestamp }` | Job auto-assigned (Auto mode) |
| `dispatchSuggestion` | `{ jobId, topCandidates[], dispatchedBy, timestamp }` | Suggestion sent (Suggest mode) |
| `dispatchFailed` | `{ jobId, reason, timestamp }` | Dispatch error or no eligible printers |

### API Endpoints

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/job-queue/{id}/candidates` | GET | Score all printers for job |
| `/api/job-queue/{id}/dispatch-to` | POST | Assign job to specific printer |
| `/api/dispatch-settings` | GET | Read current settings |
| `/api/dispatch-settings` | PUT | Update settings |

### Dispatch Log

All dispatch decisions recorded for audit, analysis, and machine learning:

```
DispatchLog Table
├── Id (GUID)
├── JobId (FK)
├── PrinterId (FK)
├── DispatchedBy (user email)
├── DispatchScore (decimal)
├── ScoreFactors (JSON: all 9 factors + individual scores)
├── DispatchMode ("Suggest" or "Auto")
├── IsSuccessful (bool)
├── ErrorReason (nullable)
├── CreatedAt (DateTime)
└── Candidates (nullable JSON: all scored printers)
```

---



### Directory Structure

```
src/Web/ReactApp/
├── src/
│   ├── components/        # React components
│   │   ├── Dashboard.tsx
│   │   ├── PrinterCard.tsx
│   │   ├── LocationManagement.tsx
│   │   ├── LocationSelector.tsx
│   │   ├── PrinterLocationDragDrop.tsx
│   │   └── ...
│   ├── pages/            # Page-level components
│   │   ├── PrintersPage.tsx
│   │   ├── AdminControlCenterPage.tsx   # /admin hub of admin destination tiles
│   │   ├── SettingsShell.tsx            # URL-driven admin/settings shell (/settings, /admin/settings; standalone operations)
│   │   └── ...
│   ├── contexts/         # React Context for state
│   │   ├── AuthContext.tsx
│   │   ├── PrinterContext.tsx
│   │   └── ...
│   ├── services/         # API communication
│   │   ├── apiClient.ts
│   │   ├── printerService.ts
│   │   ├── locationService.ts
│   │   ├── jobService.ts
│   │   ├── printerSignalR.ts
│   │   └── ...
│   ├── types/            # TypeScript interfaces
│   │   ├── api.ts
│   │   ├── models.ts
│   │   └── ...
│   ├── utils/            # Utility functions
│   └── App.tsx           # Root component
├── public/               # Static assets
├── vite.config.ts        # Vite configuration
└── tsconfig.json         # TypeScript configuration
```

### Component Architecture

```
App
├── Router (React Router)
│  ├── Dashboard Page
│  │  ├── PrinterGrid
│  │  │  └── PrinterCard[] (real-time via Context)
│  │  ├── JobQueue
│  │  └── LocationFilter
│  ├── Admin Page
│  │  ├── LocationManagement (CRUD)
│  │  ├── PrinterLocationDragDrop (assignment)
│  │  ├── CatalogManagement
│  │  └── DiscoveryTool
│  └── Settings Page
├── AuthContext (user, token)
├── PrinterContext (live status from SignalR)
└── SignalR Connection (auto-reconnect)
```

### State Management

**React Query** for server state:
- Cached API responses
- Automatic refetching
- Optimistic updates

**React Context** for app state:
- Authentication (user, token, roles)
- Real-time printer status
- UI state (modals, notifications)

**SignalR Hubs** for real-time updates:
- Printer status changes
- Job progress
- Discovery events
- Location changes

### Styling

- **Tailwind CSS** - Utility-first CSS framework
- **Color System** - Consistent palette (primary, success, warning, error)
- **Responsive Design** - Mobile-first approach
- **Dark Mode Support** - Theme context for light/dark

## Integration Points

### External Printer APIs

1. **Moonraker** (Klipper-based)
   - WebSocket for real-time updates
   - REST API for commands
   - Temperature, job status, system info

2. **PrusaLink** (Prusa printers)
   - REST API only
   - Polling for status (no WebSocket)
   - Print job management

3. **SDCP** (Some printers)
    - WebSocket + JSON request/response protocol (typically at `/websocket`)
    - Polled for status (no real-time subscription)
    - Connections are short-lived per operation; an idle keepalive/ping is not required in the current implementation
    - File operations are not fully implemented yet (e.g., file listing may be empty)

4. **Prusa Connect Local** (Prusa printers managed by a local Prusa Connect Local server; phases 1–3: monitoring, pause/resume/stop and queue dispatch; plus per-device printer controls)
   - One PrintFarmer printer per PCL device. The printer URL includes the device path:
     `http(s)://<pcl-host>:<port>/api/v1/devices/<device-uuid>`. The URL must name a single,
     non-empty UUID with no query, fragment or credentials; hostname resolution keeps the path.
   - Authentication: when the server requires it, store the bearer token in the printer's
     API key field. It is sent as `Authorization: Bearer <token>` and is never logged.
   - *Open printer* links to the server's printer page, `<origin>/printers/<device-uuid>`, on
     the server's own scheme and port. Switching a printer to PCL clears the earlier backend's
     web UI port; undoing the switch restores it.
   - Reads are GET-only through the vetted egress client. The plugin reads devices, jobs, job
     history, storages, files and thumbnails. It never requests a file-list refresh.
   - Lifecycle controls (pinned to the PCL v0.1.0-beta.4 command contract): Pause, Resume and
     Cancel send `POST /api/v1/devices/<device-uuid>/commands` with only the verb
     `core.command.pause_print`, `core.command.resume_print` or `core.command.stop_print` and a
     fresh idempotency key. Each command is submitted once and never retried or replayed.
     The typed outcome (`ISupportsControlOutcomes`) is:
     - **Accepted**: HTTP 200 with `ok: true`. The printer took the command; physical completion
       is not confirmed.
     - **Rejected**: HTTP 400/401/403/404/409/422 (the problem `code`). PCL validates before it
       sends to the printer, so these prove the command was not delivered. An invalid device URL is
       rejected without a request. HTTP 200 with `ok: false` is Rejected only for the explicit
       fault codes `core.printer/COMMAND_REFUSED`, `core.printer/COMMAND_REFUSED_WITHOUT_REASON`
       or `core.printer/CAPABILITY_NOT_SUPPORTED`, and only when neither `pending` nor `duplicate`
       is true. An absent, unfamiliar or contradictory fault leaves the outcome Unknown.
     - **Unknown**: any other status, an unreadable result, a timeout or a transport failure.
       Check the printer before retrying.

     A single read of `GET /api/v1/commands/<command_id>` reports physical completion as open,
     succeeded, failed (`failed`, `refused`, `unauthorized`) or unknown (`timed_out`,
     `abandoned`, `server_restarted`, `outcome_unknown`, unrecognized or unreadable). The plugin
     does not poll. PrintFarmer adds no locks, leases or extra gates; existing authorization,
     Cancel confirmation and Out of Service eligibility are unchanged.
   - Printer controls (issue #4297, same v0.1.0-beta.4 contract): the existing Home, jog, extrude,
     nozzle/bed target, speed and flow controls send one registered verb each, with arguments as
     invariant text:

     | Control | Verb | Arguments |
     |---|---|---|
     | Home all / XY / Z | `core.command.home` | none / `axis=XY` / `axis=Z` |
     | Relative XY jog | `core.command.move` | `x` and/or `y` (mm), `feedrate` (mm/min, default 3000) |
     | Relative Z jog | `core.command.move_z` | `distance` (mm), `feedrate` (default 600) |
     | Extrude / retract | `core.command.move_e` | `length` (mm, signed), `feedrate` |
     | Nozzle target | `core.command.set_nozzle_temperature` | `nozzle_temperature` (whole °C) |
     | Bed target | `core.command.set_bed_temperature` | `bed_temperature` (whole °C) |
     | Speed / flow | `core.command.set_speed` / `core.command.set_flow` | `speed` / `flow` (whole %) |

     Because speed and flow are whole percents, the plugin reports `runtimeFactorStepPercent: 1`
     on backend capabilities; the web slider and the iOS stepper snap to it. The pinned upstream
     connector refuses speed/flow below 20% (it allows 20–999), so the plugin also reports
     `runtimeFactorMinimumPercent: 20` and PrintFarmer offers whole percents from 20 to 200 (the
     shared maximum). A value below 20 is not sent (`pcl_command_not_sendable`). Other backends
     keep the 1–200 range; an absent minimum means 1.

     Each control is advertised only when the device record's `capabilities` list names its verb
     (`ISupportsControlCapabilityDiscovery`, a GET cached for one minute per printer identity,
     URL, revisions and credential). An unreadable record or one without `capabilities` offers no
     controls and reports movement support as Unknown. Submissions use a fresh key, are sent
     once and never retried, and map to Accepted/Rejected/Unknown exactly like the lifecycle
     verbs; only Accepted reports success. A Rejected control (and a request that cannot be
     expressed, below) raises `PrinterBackendRejectedException`; the API answers HTTP 409 with the
     refusal reason and `errorCode: "backend_control_rejected"` (or
     `"backend_control_partially_applied"`), and closes the actuation attempt as failed, so no
     reconciliation is needed. The web controls show a refusal as final ("Nothing was applied")
     instead of the uncertain-outcome guidance used for 503.
     Unknown still answers 503 and requires checking the printer. A refused bed update after
     an accepted nozzle submission is reported as Unknown, not as partially applied: the nozzle
     G-code settles on firmware acceptance before it runs, and the bed command is held only until
     it finishes or a deadline passes, so whether the nozzle target applied is not established.
     Backends that cannot prove a refusal keep returning `false` (503, outcome unknown).
     Physical completion is not verified and nothing is
     polled. Range checks are left to the server (out-of-range values are Rejected before they
     reach the printer). Requests that cannot be expressed are not sent: a combined XY+Z jog
     (separate verbs could half-complete), absolute moves (no verb), fractional temperatures or
     percentages, and non-finite values. When both heater targets are set, the bed target is sent
     only after the nozzle target is accepted. There is no raw G-code verb, emergency stop or
     motor disable. The chamber (CORE One) is published in REST status and live updates through
     the shared `chamber` sensor carrying `/temperature/chamber` and `/temperature/chamber_target`; its
     target is writable (whole degrees, 0 turns heating off) only when the device lists
     `core.command.set_chamber_target_temp` with its `chamber.target_temp` argument, the caller
     may send that verb, and the device's live descriptor (`GET /api/v1/devices/{id}/capabilities`)
     for the current `capability_epoch` reports a matched profile (`profile_matched: true`) and gives that argument a maximum. The advertised range and
     the send-time check both come from that descriptor, because PCL profiles cap it per model
     (CORE One 55 °C, CORE One L 60 °C); a missing, failed or stale descriptor leaves the target
     read-only and nothing is sent. PCL reports no homed-axes state, so an Accepted `core.command.home`
     sent by PrintFarmer is kept as in-memory homing evidence for that device and the homed axes
     only. Acceptance arrives while G28 is still running, so the axes stay pending until telemetry
     shows the printer busy and then idle, ready, finished or stopped; a home that completes between
     two telemetry samples is never confirmed and leaves jogging disabled until the next home. Sending
     any other motion abandons an unconfirmed home, so a later command's busy cycle cannot confirm it.
     Residual: a busy state re-published from cached device state, or a late quiescent delta read
     before G28 started, can confirm a home early; the firmware queues or refuses a jog sent meanwhile,
     and a failed home drops all evidence. Confirmed
     axes are published as `homedAxes` on live SignalR updates and replay so the jog controls
     enable. Replay checks the evidence generation and expiry at read time, without adding axes to
     cached safety telemetry. Empty `homedAxes` explicitly clears the controls, including when
     offline. A delayed Home response cannot restore invalidated evidence, and a Home the server
     reports as still pending (`pending: true`) is Accepted but clears the evidence instead of
     recording it. The evidence is dropped
     after 10 minutes, on a refused, cancelled, pending or
     lost home, on disconnect, reconnect (any capability-epoch change; a device without an epoch
     never keeps evidence) or unreachability, when the device enters any state other than idle,
     ready, finished or stopped (busy is tolerated while a home or jog PrintFarmer sent is in
     flight, so telemetry arriving before its response does not drop the evidence, and within two
     minutes of an accepted one), and on API restart. The evidence is per API process: with several
     API replicas, only the replica that sent the Home enables jogging from it, and the others keep
     the jog controls disabled; both outcomes fail closed. Known residuals: PCL reports no motors-off or manual-move signal,
     so a stepper disable or move made at the printer is bounded only by the 10-minute lifetime; a
     busy state the printer starts itself within that grace is attributed to the jog; and while the
     event stream is live, a fast power cycle is only seen at the next device read (30 seconds).
     Conversely, the jog buttons stay disabled after an accepted Home on a device that reports no
     capability epoch, with no on-screen reason in Expert help mode (Guided mode keeps showing
     "Not homed"); that fails safe and the shared UI is unchanged.
     Hardware behavior has not been verified on a physical printer.
   - Queue dispatch (phase 3, `ISupportsUploadAndPrint`): PrintFarmer stays the queue owner and
     never uses the server's queue, slicer or `/print` route. The existing dispatch readiness
     gates (online, idle, bed clear, fresh telemetry) run unchanged; the plugin advertises a
     30-second telemetry cadence with a 60-second freshness limit so those gates can pass. One
     dispatch is:
     1. `GET .../storages` picks the printer's writable `usb` storage, else the first other
        writable storage. No writable storage, too little reported free space or a failed read
        fails before start.
     2. `GET .../devices/<id>` reads the printer's capabilities. A printer that declares both
        `core.feature.file_upload` and `core.feature.file_upload_sequential` takes the file
        straight: `PUT .../files/content?path=<storage>/<name>&replace=true` streams the G-code
        with an exact `Content-Length` (non-seekable content is buffered first). Buddy firmware
        never declares the sequential feature (upstream ADR-20261202-jw7), and PCL
        refuses that route for it with 409 `core.printer/CAPABILITY_NOT_SUPPORTED` (issue #4299),
        so for such printers the file is staged like the PCL web UI does:
        `GET /api/v1/storages` picks the first server storage with `write: true` whose
        `allowed_extensions` is empty or contains the file's extension (none fails before start),
        `PUT /api/v1/storages/<storage>/content?path=<name>&temporary=true` uploads a temporary
        copy, and `POST .../files` (`send-device-file`, `{ path, source, storage, replace: true }`)
        asks the server once to send it to the printer. The server deletes the temporary copy
        after the transfer. `replace` matches the
        same-name overwrite of the other backends, so the landed path equals the name the
        dispatch attempt persisted. The upload cannot start a print, so any refusal, timeout or
        transport loss here is **FailedBeforeStart**, and so is a transfer that did not end
        `done` with every byte relayed at the requested path. A `warning` is logged, not failed.
        Refusals are logged at warning level with structured fields: HTTP status and the PCL
        problem `code`, `title`, `detail` and `status` (and `fault_code`/`machine_reason` for a
        refused start); the token is never logged. The client sets a PrintFarmer-authored
        `UploadAndPrintFailureReason` (401 token rejected, 403 not permitted,
        `TRANSFER_REFUSED`/too little space, no printer storage, no staging storage,
        `CAPABILITY_NOT_SUPPORTED`). `IDispatchClaimService.ReleaseClaimOnBackendRejectionAsync`
        records a fixed sentence for it that names the printer and the failed step, for example
        *"Upload to col1 failed: its Prusa Connect Local server did not accept the API token.
        Update the token under Edit server, then start the job again."* No backend text is
        persisted or shown, and the queue and *Queue & Start* errors show that sentence without
        the `backend_rejected` code. A 403 says only that the server refused the upload.
        Refused storage and device reads (`GET /api/v1/storages`, the device GET) are mapped and
        logged the same way.

        **Token permissions.** The PCL API token is configured on the server (*Edit server*).
        Upstream source requires `operate` on the printer plus `write_storage` (uploads) and
        `read_storage` (sending a staged copy) on the storage kind. The cause of the 403
        observed in issue #4299 with an Admin account and an Operate token is **unconfirmed**;
        the logged problem document should identify it. The token travels as
        `Authorization: Bearer`; PCL also accepts its own `pcl_` tokens in `X-Api-Key`, which
        PrintFarmer does not use.
     3. `POST .../commands` with `core.command.start_print`, `args.path` set to the landed path
        and a fresh idempotency key, sent once and never retried. HTTP 200 with `ok: true` is
        **Accepted** and reports the landed path as the backend file identity (the command id is
        not a job id). Only a proven refusal is **Rejected** and releases the claim: HTTP
        400/401/403/404/409/422 (even when the problem body cannot be read in time), or HTTP 200
        `ok: false` whose `fault_code` is present and is `core.printer/COMMAND_REFUSED`,
        `core.printer/COMMAND_REFUSED_WITHOUT_REASON` or `core.printer/CAPABILITY_NOT_SUPPORTED`
        and is not contradicted by `pending` or `duplicate`. Everything else after the request
        may have left (any other status including 504, a timeout, transport loss, cancellation,
        an unreadable or contradictory answer, or any other fault code, since the registry is
        open) is **Unknown**: the claim is kept and queue reconciliation decides from printer
        telemetry. Nothing re-dispatches automatically.

     File names are sanitized for PCL path rules (no leading or trailing white space, no
     trailing dot, no control characters, and `_` for the characters PrusaLink names avoid)
     when the attempt is claimed; the client refuses an invalid name before sending anything.
     Because the upload uses `replace=true`, a file already on the printer storage under the
     same name is overwritten, as with the other backends.

     Reconciliation compares a job's file name with the persisted identity but never adopts on
     a name match alone; it also needs telemetry proving the job started after the claim.
     Buddy firmware reports a long name as an 8.3 alias in the job path, so a `display_name`
     that is itself a print file name is used, otherwise the last path segment; a title-only
     `display_name` is never the identity. Freshness uses the time the device read was issued,
     and SSE deltas do not advance it.
   - Telemetry: `PrusaConnectLocalTelemetryService` opens one SSE stream per server origin
     (`/api/v1/events`) and applies device telemetry deltas. It honours `retry:` and
     `Last-Event-ID`, and seeds and refreshes each device with periodic GETs. When the stream
     fails it falls back to polling. A disconnected device, an unknown state or an unreachable
     server is reported as offline or unknown, never as idle.
   - Job history is mapped from PCL jobs but intentionally not served in phase 1. The backend
     cannot prove history completeness, so the printer history endpoint answers
     `history_completeness_unproven`, and queue fences and completion reconciliation never
     rely on PCL history. Serving it needs completeness evidence (follow-up). History cannot
     be deleted from PrintFarmer.
   - Printer status for the status and detail endpoints is read live with a GET of the device
     resource (`PrusaConnectLocalStatusClient`).
   - Each enabled printer is mapped once per server origin and device UUID. If several
     printers name the same device, the lowest printer id owns it and the others are reported
     offline. Disabled, removed or remapped printers are reported offline.
   - Cameras: the client lists the cameras the server associates with the device
     (`GET /api/v1/cameras?device=<uuid>`) and reads JPEG snapshots by name
     (`GET /api/v1/cameras/<name>/snapshot`) with the printer's bearer token, so the server's
     per-device authorization applies. Cameras owned by another device are ignored. When the
     printer has no configured camera snapshot URL, the printer snapshot endpoint returns a
     snapshot from the first snapshot-capable camera (serving cameras first). Camera addresses
     are never stored or returned and no camera records are created. A server without the
     camera API (404), no camera, a camera without snapshots or no frame yet yields no
     snapshot. Each snapshot reads the camera list and then the frame (two GETs); the list is
     not cached and `min_interval_ms` is not enforced yet. Snapshots use each printer's own
     credential and do not apply the duplicate-device ownership rule above, so a duplicate
     printer can read frames only where the server authorizes its credential. The PCL bearer
     token is never forwarded to a separately configured camera snapshot URL. Live view (MJPEG
     or WebRTC), camera setup and pairing are not supported.
   - Motion, heater, speed and flow controls follow the per-device `capabilities` list (above).
     G-code and live camera view are deferred to later phases. Printers are added by registering their
     server (below) or manually with a device URL.
   - **Server-level discovery (issue #4242).** Register each PCL server once with
     `/api/prusa-connect-local/servers` (`printers:admin`): name, origin URL
     (`http(s)://host[:port]`, no path) and an optional bearer key. The key is stored protected
     and is write-only (responses expose only `hasApiKey`). `PrusaConnectLocalServerDiscoveryService`
     enumerates every enabled server with a read-only `GET /api/v1/devices` one minute after
     start-up and then every five minutes; `POST .../{id}/sync` runs one pass immediately.
     Each listed device gets a ledger row (`GET .../{id}/devices`) with one of these states:
     - `Enrolled`: a printer was created (In Service, auto-dispatch off, detached from model
       dispatch defaults) or an existing printer for the same device UUID and server origin was
       linked. The server's address and key are copied to linked printers on each sync.
     - `MigrationCandidate`: the serial matches a PrusaLink printer. Nothing is added until an
       administrator resolves the device (below).
     - `AlreadyEnrolledElsewhere`: the device or serial is already enrolled through another
       server, another PCL address, or (same serial) another device identifier on the same
       server. Serials are compared trimmed and upper-cased.
     - `IdentityUnverified`: an existing PrusaLink or unlinked PCL printer's serial (or an
       enrolled printer whose ledger row has no serial) could not be read, or the device has no
       serial, so a duplicate cannot be ruled out. Retried each sync. One unreachable printer
       blocks every new device; `stateDetail` names the blocking printers. Fix or delete them.
       PrusaLink and PCL report serials in different formats, so a serial mismatch never rules
       out a PrusaLink printer (issue #4272): a device is also held here while any unlinked
       PrusaLink printer of the same model exists (PCL model codes such as `COREONEL` are mapped
       to catalog models; MK4, MK4S and CORE One count as one family here because they can be
       upgraded in place, so an upgraded PrusaLink printer still holds its device), or while any
       unlinked PrusaLink printer exists when either model is unknown.
       Disabled printers count as possible matches but never block because their serial cannot
       be read. Even a disabled or retired PrusaLink printer therefore holds every device of its
       model until each device is resolved by hand (below) or the printer is deleted.
     - `Discovered` (auto-enrol off), `EnrollmentFailed` (retried), and `Removed` (the enrolled
       printer was deleted; it is not re-added until `POST .../devices/{rowId}/retry`).
     A failed enumeration only records a sanitized `lastSyncError`; the ledger and printers
     are untouched. An unexpected failure during a pass (for example a database error) also
     records `lastSyncError`. A stored key that cannot be decrypted fails the sync and must be
     re-entered. Server origins are limited to 200 characters so device URLs fit the printer
     URL column. Devices missing from a complete enumeration are flagged
     `presentOnServer: false`; printers are never deleted. An enumeration counts as complete
     only when the server reports a non-negative `total`, the pages reach it exactly before the
     page cap, the total stays the same across pages, no device UUID repeats, and every printer
     item has a readable UUID (issue #4264). These checks are consistency evidence, not proof:
     offset paging can still miss a device that moves between pages during a pass, which the
     next sync corrects. Any other listing is partial: listed devices are still updated and enrolled, but unlisted
     rows keep their previous state, the sync still succeeds, and `lastSyncError` records a
     warning that the device list was incomplete. Servers that never report `total` therefore
     never flag devices as missing. Server rows expose `lastSyncStatus` (`Never`, `Succeeded`,
     `Warning` or `Failed`) so this warning is not mistaken for a failure, and device rows expose
     `listedByLastSync`, which is false when the last sync attempt did not list the row, so its
     `connected` value is not current. The admin page shows these as *Warning* and a
     connection of *Unknown*, with details in tooltips (issue #4281).
     Syncs, server deletion and device retries hold one
     cluster-wide database lease (the single `PrusaConnectLocalSyncLeases` row, issue #4265),
     so several API instances sharing a database never enrol a device or serial twice. A
     holder renews the lease every 20 seconds; a crashed holder's lease expires after 60
     seconds and is then taken over (logged as a warning). Every ledger or enrolment write is
     fenced: it first re-checks the lease's per-acquisition owner token inside its own
     transaction, which also locks the lease row until commit, and an enrolment's printer
     insert is rolled back with its ledger update. A pass whose lease was taken over stops
     without writing and returns `Synchronization stopped because another instance took
     over`. Ownership depends only on that token, not on clocks; clock skew between instances
     only changes when an abandoned lease may be taken over, so keep instance clocks
     synchronized (NTP) to well under 60 seconds. One acquisition holds the lease for at most
     15 minutes; a holder that is alive but stuck then stops renewing and its next write is
     refused. A background pass waits 5 seconds per server and skips servers while another
     instance holds the lease. A manual sync waits 30 seconds and then returns `succeeded:
     false` with a busy error; server deletion and device retry return 409 instead. Each claim
     attempt is bounded by a 5-second database timeout, and a claim that times out or fails is
     reported as busy, so a wait can overrun by up to that timeout. An enrolment keeps the lease
     row locked while the printer is created (including hostname resolution for hostname
     origins). On SQLite that also holds the database write lock, delaying other writers until
     the enrolment commits; enrolments are rare, so this is accepted. Queue-client membership
     hints and camera discovery for an enrolled printer are sent only after it commits.
     Upgrade every API instance together: a pre-#4265 instance ignores the lease.
   - **Admin page (issue #4266).** Admin > Settings > Integrations > *Prusa Connect Local
     servers* (`/admin/settings?tab=integrations&sub=prusa-connect-local`, `printers:admin`)
     lists servers and the selected server's device ledger, and adds, edits, syncs and retries
     devices. Device rows include `printerName`, `conflictPrinterName` and
     `conflictServerName` (the other server through which a conflicting printer is enrolled).
     `POST .../servers/test-connection` (`{ serverId?, baseUrl, apiKey? }`) runs one read-only
     enumeration and returns `{ succeeded, error, devicesFound }` without saving anything. A
     blank key uses an existing server's stored key only when the URL equals its saved origin;
     a different URL requires the key to be re-entered, so a stored key is never sent to a new
     origin. `PUT .../servers/{id}` enforces the same rule: changing the URL of a server with a
     stored key returns 400 unless the request carries a new `apiKey` or `clearApiKey: true`.
   - **Manual resolution (issue #4272).** For `IdentityUnverified`, `MigrationCandidate` and
     `AlreadyEnrolledElsewhere` rows, `GET .../devices/{rowId}/resolution-candidates` lists
     same-model PrusaLink and PCL printers with an `unavailableReason` when one cannot be picked
     (busy, or already linked to another device). When both models are known, only an exact
     model can be picked, so a switch never keeps another model's build envelope; a printer of
     another model in the same upgrade family (the kind that holds the device during sync) is
     listed as unavailable with "Different model (…). Update its model to … first." When either
     model is unknown or unmapped it is not ruled out and `modelKnown` is false ("model
     unknown"). `POST .../devices/{rowId}/resolve` with
     `{ printerId }` switches that printer to the device in place, keeping its ID, history,
     stats and settings, or with `{ addAsNew: true }` creates a new printer. Adding as new is
     refused unless the device is `IdentityUnverified`, because the other states are an exact
     serial or device match. Resolving requires the server to be enabled. A printer with an
     active or assigned job, a cached active print or an unresolved dispatch attempt is refused
     by name, as is an address already used by another printer. The switch advances the
     printer's configuration revision, clears its reported backend version and invalidates the
     printer and verified-safety caches; its earlier backend, address and credentials are kept
     as a protected `RollbackSnapshot` on the ledger row. `POST .../devices/{rowId}/undo-resolve`
     restores that connection when `canUndoResolution` is true, and the device needs resolving
     again. Undo is refused if the printer was changed after the switch or another printer now
     uses its earlier address. Each resolve and undo appends a row to
     `PrusaConnectLocalResolutionAuditEntries` (actor, time, action, server, device, printer,
     previous and new backend). Switch and undo write it in the same save as the change. Adding
     as new creates the printer first, then saves the link and audit row together; if that save
     fails, the refusal (409 with `code: "addedButUnlinked"`) names the created printer, and the
     dialog returns to the choice without the add-as-new option so it is resolved rather than
     added twice.
     The table has no foreign keys, so the trail outlives deleted servers and printers. The
     ledger row also keeps `ResolvedAtUtc` and `ResolvedBy`. If the device row is deleted
     concurrently after a committed change, the endpoints return 204 instead of the device.
     Deleting a server discards its rollback snapshots (logged as a warning), so
     switched printers can no longer be switched back. The admin page shows
     *Resolve…* and *Undo* actions, and conflict rows describe the related printer as
     "Blocked by", "Managed by … (PrusaLink)" or "Duplicate of" instead of a mapping link.

### Catalog Integration

- OrcaSlicer profiles bundled with system
- Profile matching via printer model
- Automatic profile recommendation for job slicing

## Real-time Communication (SignalR)

### Connection Flow

```
React App Startup
    ↓
Create SignalR Connection to /hubs/printers
    ↓
On Connected: Request initial printer state
    ↓
Listen for events:
  - printerUpdated (periodic heartbeat or change)
  - printerConnected (new printer online)
  - printerDisconnected (printer offline)
  - jobProgressUpdated (slicing/printing progress)
    ↓
Update Context state on event
    ↓
Components re-render (using Context)
```

### Event Format

All events use **camelCase JSON** for TypeScript compatibility:

```json
{
  "id": "printer-uuid",
  "name": "Printer Name",
  "isOnline": true,
  "state": "Printing",
  "hotendTemp": 210.5,
  "hotendTarget": 210,
  "bedTemp": 60,
  "bedTarget": 60,
  "progress": 45.5,
  "eta": 1800
}
```

## Security Architecture

### Authentication
- JWT token-based
- Secure HttpOnly cookies
- Token refresh mechanism
- Permission-based access control: roles are the assignment/grant vehicle,
  but authorization checks (`[RequirePermission]`) are enforced against
  `resource:action` permission claims, not role names. See
  [Permission Model](./PERMISSION_MODEL.md).

### Data Protection
- API keys encrypted at rest
- HTTPS in production
- CORS validation
- Input validation and sanitization

### Network Security
- Printer discovery limited to local network
- API key masking in logs
- Secrets not hardcoded
- Environment-based configuration

## Scalability Considerations

### Database
- Multi-provider support enables vendor choice
- Connection pooling optimized
- Printer count denormalization for large fleets

### Real-time Updates
- SignalR automatic reconnection
- Heartbeat mechanism prevents client stale state
- Broadcast optimization for large printer counts

### Backend Services
- Background job processing
- Async/await throughout
- Rate limiting on external APIs
- Circuit breaker pattern for resilience

## Development Best Practices

### Backend (.NET)
- Dependency injection for testability
- Async/await for I/O operations
- Structured logging (Serilog)
- Unit and integration tests

### Frontend (React)
- **Feature-based architecture** - Components organized by domain (gcode, printers, models3d, slicer, etc.)
- Component composition and reusability
- Custom hooks for logic sharing
- TypeScript for type safety
- React Testing Library for tests
- Error boundaries for resilience

#### Frontend Directory Structure

```
src/Web/ReactApp/src/
├── features/                    # Feature-based organization
│   ├── gcode/                   # G-code library and management
│   │   ├── pages/               # GcodeLibrary, FilesPage
│   │   ├── components/          # GcodeFileBrowser, queue components
│   │   └── hooks/               # Feature-specific hooks
│   ├── models3d/                # 3D model viewing
│   │   ├── pages/               # ModelsPage, Models3DViewerPage
│   │   ├── components/3d/       # ModelViewer3D, GCodeViewer3D
│   │   └── hooks/               # useStlUpload, etc.
│   ├── printers/                # Printer management
│   │   ├── pages/               # PrintersPage
│   │   ├── components/          # Printer cards, discovery, modals
│   │   └── hooks/               # Printer-specific hooks
│   ├── slicer/                  # Slicing operations
│   │   ├── pages/               # NewSliceJobPage
│   │   ├── components/          # Job components, profile selector
│   │   └── hooks/               # Slicer-specific hooks
│   ├── queue/                   # Print job queue
│   │   ├── pages/               # QueuePage
│   │   └── components/          # Queue components
│   ├── catalog/                 # Manufacturer and materials
│   │   ├── pages/               # CatalogPage, SpoolsPage
│   │   └── components/          # Filament, location, tag components
│   ├── auth/                    # Authentication
│   │   ├── pages/               # LoginPage, ProfilePage
│   │   ├── components/          # Auth forms, setup wizard
│   │   └── hooks/               # useAuth
│   └── admin/                   # Admin tools
│       ├── pages/               # AdminPage, LogsPage, SettingsPage
│       └── components/          # Admin components
├── common/                      # Shared across features
│   ├── components/              # Reusable UI components
│   │   ├── ui/                  # Button, Input, Select, etc.
│   │   ├── nav/                 # Navigation components
│   │   ├── modals/              # Modal dialogs
│   │   ├── skeletons/           # Loading skeletons
│   │   └── icons/               # Icon components
│   ├── hooks/                   # Shared hooks (useApi, useSignalR)
│   ├── contexts/                # React contexts (AuthContext)
│   └── utils/                   # Utility functions
├── services/                    # API clients and services
├── types/                       # TypeScript type definitions
└── App.tsx                      # Main application entry
```

**Design Principles:**
- Features are self-contained with clear boundaries
- Common components are shared via `common/` directory
- Import paths use `@/features/*` and `@/common/*` aliases
- Each feature can have its own pages, components, and hooks

## Deployment Architecture

### Single Machine
```
Docker Container (All services)
├── API (port 5245)
├── React (port 3000, served by Nginx)
├── Database Container (PostgreSQL/SQL Server)
└── Health checks
```

### Microservices
```
Docker Network
├── API Container (port 5245)
├── Frontend Container (Nginx, port 80)
├── Database Container (PostgreSQL/SQL Server)
├── OrcaSlicer Worker Container
└── Health check containers
```

See **[Deployment Guide](./DEPLOYMENT.md)** for detailed deployment options.
