# Auto-Dispatch System Documentation

## Table of Contents

- [Overview](#overview)
- [Architecture](#architecture)
- [Concepts](#concepts)
- [System Components](#system-components)
- [Trigger Flow](#trigger-flow)
- [Dispatch Cycle](#dispatch-cycle)
- [Ready Gate Flow](#ready-gate-flow)
- [Camera Bed-Clear Evidence](#camera-bed-clear-evidence-shadow-only)
- [Scoring System](#scoring-system)
- [Dispatch Modes](#dispatch-modes)
- [Configuration](#configuration)
- [API Endpoints](#api-endpoints)
- [SignalR Events](#signalr-events)
- [Frontend UI](#frontend-ui)
- [Design Decisions](#design-decisions)

---

## Overview

The Auto-Dispatch system automatically assigns print jobs to available printers based on multi-factor compatibility scoring. It enables lights-out printing by continuously distributing work across your printer farm while ensuring the right job reaches the right printer.

**Key Benefits:**
- Maximizes printer utilization by eliminating idle time
- Ensures material and hardware compatibility through weighted scoring
- Provides audit trails for all dispatch decisions
- Supports both fully automatic and suggestion-based workflows
- Implements safety gates for bed clearing between consecutive prints

## Camera Bed-Clear Evidence (Shadow Only)

The camera detector records `Clear`, `Occupied`, or `Unknown` plus a similarity
score for evaluation. **It never acknowledges readiness, blocks dispatch, or
bypasses the human bed-clear gate.** Scores are not probabilities or confidence.
There is no automatic printer movement, homing, or hosted model service.

Open **Admin Control Center → Bed-clear evidence** (`/admin/bed-clear-evidence`)
and choose a printer. Only enabled printers with an enabled linked camera are
listed; evidence for other printers remains available through the
`/api/bed-clear-detector/printers/{printerId}/evaluations` API.
Queue-read permission and printer-group access are required. Operators with
bed-clear-acknowledgement permission can request **Capture shadow sample (no
dispatch)**; use this for occupied examples, not a Ready click. Another operator
must visually label each image. The UI hides the detector result until labeling
to reduce confirmation bias. Only usable images independently labeled `Clear`
become active references. Queue-write permission permits deletion of an image
and its evidence/reference record, after confirmation.

### Capture and Reference Scope

After a bed-clear acknowledgement commits, a best-effort write creates a durable
pending evaluation. Printers without a linked camera skip capture: the
confirmation is recorded with reason `no_camera_attached` and excluded from
evidence listings and metrics. Evidence-storage failures are logged and do not reject the
acknowledgement or prevent dispatch. A bounded background worker captures within
five seconds or records `Unknown`, without waiting on the dispatch path. If
dispatch has already started, the sample becomes
`Unknown`; capturing a useful image never takes precedence over existing
dispatch behavior. A separate shadow capture has no readiness or dispatch effect.

Configure a bed type and an enabled **Bed** camera with a healthy, fresh snapshot
endpoint. Frame the bed within the central 80% of the image; that rectangle is
the initial ROI mask, not a configurable polygon. Position the toolhead and bed
consistently yourself before requesting capture. The worker requires recent
online idle telemetry and finite XYZ, and rejects observed motion or active
jobs. References must match printer, camera, camera configuration timestamp, bed
type, and XYZ within 0.5 mm. Updating camera configuration invalidates previous
reference matching. After physically moving a camera or swapping a plate, update
the configuration/bed type and remove obsolete references before collecting more.
An unrecorded physical camera/plate change cannot be reliably detected.

The initial comparison uses the median 64-bit perceptual-hash similarity against
three matching reviewed references. Similarity at least 0.92 yields `Clear`, at
most 0.78 yields `Occupied`, and the intervening range yields `Unknown`. These
are experimental thresholds, not farm-validated safety limits. Too few usable
references, invalid/dark/saturated/low-detail images, stale telemetry/camera
health or advertised frame timestamps, timeouts, and capture errors yield
`Unknown` with a reason. No-cache snapshot requests cannot prove frame freshness
when a camera serves an old frame without identifying it.

Evidence includes capture/review operator subjects, timestamps, acknowledgement
identity (null for explicit shadow capture), camera/bed type, XYZ, verdict, score,
and reason. Images stay in managed snapshot storage under `bed-clear/`, not a
third-party training service. The UI lists the latest 100 samples. Evidence is
retained until deleted; monitor snapshot-storage capacity and remove unwanted
samples. Deleting evidence is irreversible and changes the evaluation denominator.
After printer deletion, a background sweep removes its managed evidence images on
the next cleanup pass (at worker startup and hourly thereafter); failed file
deletions are logged and retried.

### Evaluation and Promotion

Agreement is matching verdicts divided by independently labeled image samples;
`Unknown` counts as disagreement, not a correct classification. False-clear rate
is `Clear` verdicts on independently labeled occupied images divided by all
independently labeled occupied images. Both rates are nullable when their
denominator is missing; positive-only Ready acknowledgements cannot establish a
false-clear rate.

Before any separate promotion decision, collect held-out farm-camera examples of
finished parts, thin same-colour first layers, tools/scrapers, purge blobs, plate
swaps, lighting changes, and occlusion. Small or visually indistinguishable
objects can produce false Clears even when the image passes quality checks.
An occupied example classified `Clear` falsifies the assumption that similarity
establishes clearance. Trusting that result for dispatch could harm operators
and damage printers; shadow mode deliberately gives it no such authority.

### Detector API

All routes are under `/api/bed-clear-detector`, use existing authentication and
printer-group authorization, and serialize verdict/label/state names as strings.

| Method and suffix | Purpose | Queue permission |
| --- | --- | --- |
| `GET printers/{printerId}/evaluations` | Latest 100 evidence records | `read` |
| `POST printers/{printerId}/evaluations` | Request shadow capture; `202` with sample ID | `acknowledge-bed-clear` |
| `GET printers/{printerId}/metrics` | Independent-label counts and nullable rates | `read` |
| `GET evaluations/{evaluationId}/image` | Authorized stored image | `read` |
| `PUT evaluations/{evaluationId}/label` | Body `{"groundTruth":"Clear"}` or `Occupied` | `acknowledge-bed-clear` |
| `DELETE evaluations/{evaluationId}` | Remove evidence and reference/image | `write` |

Self-labeling and labeling incomplete/imageless samples return `409`; inaccessible
printers/samples return `404`. Deletion while capture is processing returns `409`.
PostgreSQL, SQL Server, and SQLite migrations add the evidence table; no slicer
schema changes are required.

## ~~KNOWN ISSUES~~ (All Resolved)

**Status:** All previously identified issues have been resolved.

### ~~Issue 1: Toggle Alone Does Not Enable Auto-Dispatch~~ ✅ RESOLVED
**Fixed:** The global toggle now sets **both** `AutoDispatchEnabled` and `AutoDispatchMode` together. Enabling the toggle sets mode to `"Auto"`; disabling sets mode to `"Manual"`. No manual API workaround needed.

### ~~Issue 2: PendingReady Gate Blocks First Upload~~ ✅ RESOLVED
**Fixed:** The ready gate logic now correctly handles the first upload to an idle printer without requiring a prior print completion.

### ~~Issue 3: Frontend Naming Mismatch~~ ✅ RESOLVED
**Fixed:** Frontend naming has been fully transitioned. The API endpoints and properties use consistent naming conventions.

---

---

## Architecture

### Component Diagram

```mermaid
graph TB
    subgraph "Frontend (React)"
        UI[Print Queue Dashboard]
        PC[Printer Cards]
        BCC[Bed Clear Banner]
    end
    
    subgraph "API Controllers"
        DC[DispatchController]
        DSC[DispatchSettingsController]
        ADC[AutoDispatchController]
    end
    
    subgraph "Background Services"
        ADBS[AutoDispatchBackgroundService]
        ADT[AutoDispatchTrigger Channel]
    end
    
    subgraph "Core Services"
        JQS[JobQueueService]
        APS[AutoDispatchService]
        JDS[JobDispatchService]
        DS[DispatchScorer]
    end
    
    subgraph "Data Layer"
        DB[(PrintFarmer DB)]
        DL[DispatchLogs]
        DSE[DispatchSettings]
    end
    
    subgraph "Real-time"
        SH[SignalR Hubs]
    end
    
    UI --> DC
    UI --> DSC
    PC --> ADC
    BCC --> ADC
    
    DC --> JDS
    DSC --> DSE
    ADC --> APS
    
    JQS --> ADT
    ADBS --> ADT
    ADBS --> JDS
    ADBS --> APS
    
    JDS --> DS
    APS --> DB
    DS --> DB
    
    ADBS --> SH
    APS --> SH
    JDS --> DL
    
    style ADBS fill:#e1f5ff
    style ADT fill:#fff3cd
    style DS fill:#d4edda
    style SH fill:#f8d7da
```

---

## Concepts

The Auto-Dispatch system comprises three distinct but related concepts:

### 1. Auto-Dispatch (Core System)
The system that automatically assigns queued print jobs to available printers based on compatibility scoring. This is the primary focus of this document.

**How it works:**
- Background service monitors printer idle events via a channel-based trigger
- When a printer becomes idle, the system scores all queued jobs against that printer
- Best match is either suggested (Suggest mode) or automatically dispatched (Auto mode)

### 2. Ready Gate (Between-Print Safety)
A confirmation workflow that ensures operators clear the print bed before the next job starts. This prevents print-on-print collisions and ensures quality.

**Workflow:**
1. Print completes on auto-dispatch-enabled printer
2. Printer transitions to `PendingReady` state
3. UI displays "Bed Clear Banner" with Confirm/Skip/Cancel buttons
4. Operator confirms the reviewed bed-clear state
5. Standard jobs use the printer-ready endpoint; calibration jobs use the
   exact-job acknowledgement endpoint with stable idempotency, job, dispatch,
   and printer revisions
6. A `412` or `428` refreshes client state and requires a new confirmation
7. The reviewed job is dispatched

If **Abort** returns the same calibration job to the queue, the dashboard
and printer cards check the printer and job again before restoring bed-clear
confirmation. Both revisions must have changed, and no acknowledgement can be
pending. If the app saw **Printing** or **Paused**, the job must also identify
a settled dispatch attempt matching both revisions, with no reconciliation
pending. A missing result is not proof that the attempt ended. If the reads
fail or disagree, **Check again** only refreshes status.
These calibration checks read only while the operator has bed-clear and start
permissions. Losing either one ignores any check already in flight, including
the first one after a confirmation, and stops polling and **Check again**; the
status stays visible, read-only, and names the permissions it needs.
Regaining them starts a fresh read, or waits for the requeue of a print the
check already saw. A printer that is only hidden, for example because it is
printing, keeps its check. Leaving the page, for example by signing out or
switching account, ignores its checks still in flight and starts none for a
confirmation that answers later. This applies to calibration checks, not to the
bed-clear record made while auto-dispatch is off.
While auto-dispatch is off, a calibration check is set aside: the dashboard and
printer cards drop its stale **Printing** or **Paused** status, and printer
cards offer that bed-clear record instead. Switching auto-dispatch back on
restores the check, so a print it already saw still needs fresh printer and
job reads before bed-clear confirmation returns.
A new confirmation requires both bed-clear and start permissions and does not
bypass calibration eligibility checks. When a permission is missing, printer
cards keep the action focusable but unavailable and name the permission it
needs; the dashboard hides calibration **Mark Ready** instead and says it needs
both permissions. **Skip** and
**Cancel** need queue cancel permission; without it they stay focusable but
unavailable, and the dashboard card says why.

**Dispatch off** describes the printer's auto-dispatch setting, not its
connection. The dashboard counts it under **Dispatch off**, even if the printer
still reports **Awaiting Bed Clear**. That card keeps its amber status and
diagnostics visible, with **Mark Ready** and **Skip** disabled. The farm switch
shows **Auto-dispatch on** when at least one printer has it enabled.

For standard jobs, the dashboard and printer cards apply the server's answer
to auto-dispatch status, and printer cards show **Starting...**, only if the
printer's list, detail and auto-dispatch records have not changed since
confirmation, and its live reports show no change in connection, state, job,
progress or run in between. Temperature-only reports and the server's own
status for the dispatch don't count as changes. A late reply cannot restore
a printer removed from the shared list. Only when no shared status is loaded
does the app use the printer's individual record instead. A late response
leaves the newer status in place until auto-dispatch status is read again,
and reports the earlier request without resetting newer job progress.

With an empty queue, a stale confirmation leaves the dispatch state
unchanged. A valid confirmation resets readiness and notifies clients
even if optional camera evidence cannot be saved.

If the queue is empty when you confirm, a job added later (including a
History rerun) waits for **Start**. The card keeps showing **Complete**
without asking again while fresh, online telemetry still identifies the
same uninterrupted completion. A new print, offline period, stale telemetry
or state/file change invalidates that clearance. An accepted dispatch recovery,
an applied Abort or a completed copy with more copies queued requires fresh
clearance before **Start**, even between two **Complete** polls. Abort and
intermediate copies also retire earlier pre-clear and Ready permissions,
even if the printer reports **Idle**. A job already waiting for a dispatch
slot cannot start on the old approval. A delayed Ready check cannot
confirm the bed for a later print. A clearance does not
grant auto-start permission or bypass other dispatch checks.

**History after a retry or another copy.** A printer job ID returned at
Start lets PrintFarmer match a delayed completion to the retained
dispatch when the printer, ID and start time identify one run. If a
printer returns no job ID and the copy finishes before PrintFarmer can link it or
record its completion report, a delayed report can appear separately
in History and increase the completed-job count. That does not mean
another copy was sent or credited. PrintFarmer keeps the separate row
because the same file can be printed again. See
[history reconciliation](JOB_QUEUE_ARCHITECTURE.md#history-after-redispatch).

### 3. Auto-Print (Future Hardware Feature — Bed Clearing)
**Status:** Not yet implemented. Planned for future releases.

A hardware-level feature where printers with automated bed-clearing mechanisms (e.g., self-ejecting beds, conveyor belts) can accept consecutive jobs without human intervention. Ready Gate would be bypassed for these printers.

---

## System Components

### AutoDispatchTrigger.cs
**Purpose:** Channel-based event queue for notifying the background service when dispatch should occur.

**Key Features:**
- Uses bounded channel with capacity of 64 events (drops oldest on overflow)
- Two trigger types:
  - `NotifyPrinterIdle(printerId)` — Printer finished a job (applies idle threshold delay)
  - `NotifyJobQueued(printerId)` — New job uploaded-and-assigned (skips idle delay for immediate dispatch)
- Per-printer cancellation tokens for aborting pending idle waits

**Event Payload:**
```csharp
public readonly record struct DispatchTriggerEvent(
    Guid PrinterId, 
    bool SkipIdleThreshold
);
```

### AutoDispatchBackgroundService.cs
**Purpose:** Event-driven background service that orchestrates the dispatch cycle.

**Key Features:**
- Consumes trigger events from the channel (non-blocking, event-driven — no polling)
- Runs each printer's dispatch cycle on its own `Task` for concurrent processing
- Uses `SemaphoreSlim` to serialize job-to-printer assignment (prevents two printers from grabbing the same job)
- Respects `MaxConcurrentDispatches` limit to prevent thundering herd
- Tracks in-flight dispatch count with `Interlocked` operations
- Runs a durable reconciliation scan at startup and every 30 seconds to re-notify eligible printers;
  trigger traffic, including a backlog of queued triggers, does not postpone the 30-second scan
  deadline, and a trigger already read when the scan becomes due is still dispatched

**Transient database contention:** The durable reconciliation scan only reads state and re-notifies
printers, so skipping one scan is dispatch-safe. When a scan fails with transient lock contention,
the service logs it and retries on the next 30-second scan instead of letting the exception stop the
API host. Transient contention means SQLite `SQLITE_BUSY`/`SQLITE_LOCKED` (5/6), PostgreSQL
serialization failure, deadlock or lock-not-available, or SQL Server deadlock/lock timeout
(1205/1222). Each failure logs a `Warning`. From the third consecutive failure onward each failure
logs an `Error`, and the first successful scan afterwards logs recovery at `Information`.
Contention seen after shutdown was requested ends the service as normal cancellation. Any other
exception, including a wrapped one, still propagates and stops the host as before.

**Thread Safety:**
```csharp
private readonly SemaphoreSlim _dispatchLock = new(1, 1); // Serializes assignment
private int _inFlightCount; // Concurrent dispatch limiter
```

### DispatchScorer.cs
**Purpose:** Multi-factor weighted scoring engine for printer-job compatibility.

**Scoring Algorithm:**
1. Pre-filter printers (enabled, not in maintenance, available)
2. Evaluate 10 scoring factors (see [Scoring System](#scoring-system))
3. Calculate weighted average: `Σ(score × weight) / Σ(weights)`
4. Hard requirements eliminate printers when violated
5. Sort by score descending, eliminated printers at end

**Batch Optimization:**
- Loads queue depths for all printers in one query
- Resolves filament types for enclosure/abrasive checks
- Uses split queries and `AsNoTracking()` for performance

### AutoDispatchService.cs
**Purpose:** Manages the Ready Gate workflow for bed-clear confirmation.

**State Machine:**
```
None → PendingReady → (exact-job dispatch) → None
         ↓     ↓
      (Cancel) (Skip)
         ↓     ↓
       None   PendingReady (if more jobs) or None
```

**Responsibilities:**
- Transitions printer to `PendingReady` after job completion (called by `PrintJobCompletionService`)
- Performs tri-state filament pre-flight checks: `Compatible`, `Incompatible`, or `Unknown`
- Dispatches the exact reviewed queue-head job after bed-clear confirmation
- Requires explicit operator confirmation for incompatible or unknown filament data
- Binds overrides to the reviewed job, dispatch state, and filament-check result
- Records the operator and mismatch or unknown reason in the dispatch audit
- Skips next queued job (cancels it) if operator requests
- Cancels auto-dispatch workflow (returns to `None` state)

### JobQueueService.cs
**Purpose:** Manages print job queue operations and triggers auto-dispatch.

**Auto-Dispatch Integration:**
- After queuing a job assigned to a specific printer: calls `NotifyJobQueued(printerId)` (skips idle threshold)
- This enables upload-and-print workflows to dispatch immediately

### JobDispatchService.cs
**Purpose:** Orchestrates dispatch operations — scoring candidates and assigning jobs to printers.

**Key Methods:**
- `FindCandidatesAsync(jobId)` — Scores all printers for a job, returns ranked list
- `DispatchJobAsync(jobId, printerId, userId)` — Assigns job to printer, logs dispatch, triggers print start
- `DispatchAutoJobAsync(jobId, printerId, score, jobRevision, dispatchStateRevision)` — Checks that the scored job and Ready approval still match before automatic dispatch.

**Audit Trail:**
- Logs all dispatch decisions to `DispatchLogs` table
- Stores score breakdown as JSON for post-mortem analysis
- Records dispatch mode (Manual, Suggested, Auto)

---

## Trigger Flow

Two distinct trigger paths feed the dispatch cycle:

```mermaid
sequenceDiagram
    participant JC as Job Completion
    participant UQ as Upload-and-Queue
    participant ADT as AutoDispatchTrigger
    participant ADBS as AutoDispatchBackgroundService
    
    Note over JC,ADBS: Path 1: Printer Becomes Idle
    JC->>ADT: NotifyPrinterIdle(printerId)
    Note right of ADT: SkipIdleThreshold = false
    ADT->>ADBS: Channel.Write(event)
    ADBS->>ADBS: Wait IdleThresholdSeconds
    ADBS->>ADBS: Execute Dispatch Cycle
    
    Note over UQ,ADBS: Path 2: New Job Queued (Upload-and-Print)
    UQ->>ADT: NotifyJobQueued(printerId)
    Note right of ADT: SkipIdleThreshold = true
    ADT->>ADBS: Channel.Write(event)
    ADBS->>ADBS: SKIP idle delay
    ADBS->>ADBS: Execute Dispatch Cycle Immediately
```

**Path 1: Printer Becomes Idle**
1. Print job completes
2. `PrintJobCompletionService` calls `AutoDispatchTrigger.NotifyPrinterIdle(printerId)`
3. Trigger writes event to channel with `SkipIdleThreshold = false`
4. Background service waits `IdleThresholdSeconds` (configurable delay, default 10s)
5. After delay, executes dispatch cycle

**Why the delay?** Allows time for:
- Printer status to stabilize
- Operator to inspect the finished print
- Cooling/post-processing before next job

**Path 2: New Job Queued (Upload-and-Print)**
1. User uploads G-code file with printer pre-assigned
2. `JobQueueService.QueueJob()` calls `AutoDispatchTrigger.NotifyJobQueued(printerId)`
3. Trigger writes event with `SkipIdleThreshold = true`
4. Background service SKIPS idle threshold delay
5. Executes dispatch cycle immediately

**Why skip the delay?** User explicitly chose a printer and expects immediate dispatch. No need to wait — job should start ASAP.

**Cancellation Support:**
If a printer goes offline before the idle threshold elapses, the pending wait is cancelled via `CancelPendingDispatch(printerId)`.

---

## Dispatch Cycle

Step-by-step process when a printer triggers a dispatch cycle:

```mermaid
flowchart TD
    Start([Dispatch Trigger Received]) --> CheckSettings{Auto-Dispatch<br/>Enabled?}
    CheckSettings -->|No| End([Exit])
    CheckSettings -->|Yes| CheckMode{Mode =<br/>Manual?}
    CheckMode -->|Yes| End
    CheckMode -->|No| WaitIdle{Skip Idle<br/>Threshold?}
    
    WaitIdle -->|No| WaitDelay[Wait IdleThresholdSeconds]
    WaitDelay --> CheckCancelled{Wait<br/>Cancelled?}
    CheckCancelled -->|Yes| End
    CheckCancelled -->|No| CheckConcurrent
    WaitIdle -->|Yes| CheckConcurrent
    
    CheckConcurrent{In-flight count <<br/>MaxConcurrent?}
    CheckConcurrent -->|No| WaitLimit[Wait for slot]
    CheckConcurrent -->|Yes| AcquireLock[Acquire Dispatch Lock]
    WaitLimit --> AcquireLock
    
    AcquireLock --> VerifyPrinter{Printer<br/>enabled &amp;<br/>no active job?}
    VerifyPrinter -->|No| ReleaseLock[Release Lock]
    ReleaseLock --> End
    VerifyPrinter -->|Yes| QueryJobs[Query Candidate Jobs:<br/>Unassigned OR assigned to this printer]
    
    QueryJobs --> HasJobs{Jobs<br/>found?}
    HasJobs -->|No| LogNoJobs[Log: No queued jobs]
    LogNoJobs --> ReleaseLock
    HasJobs -->|Yes| ScoreJobs[Score Each Job<br/>via DispatchScorer]
    
    ScoreJobs --> FindBest[Find First Qualifying Match:<br/>Not eliminated &amp;<br/>Score >= MinimumThreshold]
    FindBest --> HasMatch{Match<br/>found?}
    
    HasMatch -->|No| NotifyFailed[SignalR: dispatchfailed]
    NotifyFailed --> ReleaseLock
    HasMatch -->|Yes| CheckMode2{Dispatch<br/>Mode?}
    
    CheckMode2 -->|Suggest| LogSuggestion[Log Suggestion]
    LogSuggestion --> NotifySuggest[SignalR: dispatchsuggestion]
    NotifySuggest --> ReleaseLock
    
    CheckMode2 -->|Auto| DispatchJob[Dispatch Job via<br/>JobDispatchService]
    DispatchJob --> Stale{Selection superseded?}
    Stale -->|Yes| Skip[Log and skip]
    Skip --> ReleaseLock
    Stale -->|No| Success{Success?}
    Success -->|Yes| LogSuccess[Log Auto Dispatch]
    LogSuccess --> NotifySuccess[SignalR: jobautodispatched]
    NotifySuccess --> ReleaseLock
    Success -->|No| LogFailure[Log Failure]
    LogFailure --> NotifyFailure[SignalR: dispatchfailed]
    NotifyFailure --> ReleaseLock
    
    style CheckSettings fill:#fff3cd
    style CheckMode fill:#fff3cd
    style CheckMode2 fill:#fff3cd
    style DispatchJob fill:#d4edda
    style NotifySuccess fill:#d4edda
    style NotifyFailed fill:#f8d7da
    style NotifyFailure fill:#f8d7da
```

**Step Details:**

1. **Check Settings** — Read `DispatchSettings` singleton. Exit if disabled or mode is Manual.

2. **Idle Threshold** — If trigger is from job completion (not upload-and-queue), wait the configured delay. Cancellable if printer goes offline.

3. **Concurrency Limit** — Check `MaxConcurrentDispatches` limit. If reached, log warning and exit (prevents thundering herd).

4. **Acquire Lock** — Enter `SemaphoreSlim` critical section. This serializes the query-score-assign window so two printers can't grab the same job.

5. **Verify Printer** — Re-check printer is still enabled, online, and has no active job. Status may have changed during the idle wait.

6. **Query Candidates** — Find jobs with `Status = Queued` and `(AssignedPrinterId = null OR AssignedPrinterId = thisId)`. Ordered by `Priority → QueuePosition → QueuedAt`. Limit to 20 jobs to keep scoring fast.

7. **Score Jobs** — For each candidate, call `DispatchScorer.ScorePrintersForJobAsync()` and find this printer's score.

8. **Find Best Match** — Select the first job where:
   - This printer is not eliminated (hard requirements pass)
   - Score >= `MinimumScoreThreshold` (configurable, default 50)

9. **Mode: Suggest** — Log the suggestion to `DispatchLogs`. Send `dispatchsuggestion` SignalR event. Operator must manually dispatch via UI.

10. **Mode: Auto** — Call `JobDispatchService.DispatchAutoJobAsync()` with the selected revisions. A stale selection is logged and skipped, not reported as a failed start. Otherwise send `jobautodispatched` on acceptance or `dispatchfailed` on failure.

11. **Release Lock** — Exit the critical section. Another printer's dispatch cycle can now proceed.

---

## Ready Gate Flow

State machine for the bed-clear confirmation workflow:

```mermaid
stateDiagram-v2
    [*] --> None: Printer idle,<br/>no queued jobs
    
    None --> PendingReady: Print completes,<br/>jobs queued
    PendingReady --> None: Compatible check;<br/>exact job dispatched
    PendingReady --> PendingReady: Incompatible or unknown;<br/>confirmation required
    PendingReady --> None: Operator confirms warning;<br/>exact job dispatched
    
    PendingReady --> None: Skip pressed<br/>(no more jobs after cancellation)
    PendingReady --> PendingReady: Skip pressed<br/>(more jobs remain)
    PendingReady --> None: Cancel pressed
    
    None --> None: Print completes,<br/>no jobs queued
```

**State Descriptions:**

- **None** — Default state. Printer is idle and not awaiting bed confirmation.
- **PendingReady** — Print completed on auto-dispatch-enabled printer with queued jobs. Awaiting operator confirmation that bed is clear.
- **Ready** — Transitional state used by the pre-cleared background path.

**Actions:**

- **Confirm** — The operator confirms a clear bed on the banner or selects **Mark Ready** on the dashboard.
  1. For a standard job, the server checks the exact queue-head job. Filament mismatches are advisory; the current server does not require a filament override to dispatch it.
  2. The web app does not prompt for a filament override. If the server reports that filament conditions changed after review, the app shows a warning and asks the operator to review and confirm again. If the server answered without starting the job, the app shows its reason and claims no dispatch. A legacy override challenge from an older server is reported as a conflict without dispatching; review the printer and confirm again. An unconfirmed start is shown as pending, not successful. The [server rechecks filament at claim time](#auto-dispatch-ready-gate).

- **Skip** — Operator presses Skip button:
  1. Cancels next queued job (`Status = Cancelled`)
  2. If more jobs remain, stays in `PendingReady`
  3. If no jobs remain, transitions to `None`

- **Cancel** — Operator presses Cancel button:
  1. Transitions to `None` immediately
  2. Queued jobs remain queued but auto-dispatch is paused for this printer

**UI Integration:**
The `BedClearBanner` component appears on printer cards when the printer's auto-dispatch state is `PendingReady` (database schema: `AutoPrintState`). It displays three action buttons with loading states and disabled states when another action is in progress.

---

## Scoring System

The `DispatchScorer` evaluates printer-job compatibility using 10 weighted factors:

### Scoring Factors

| Factor | Weight | Type | Description |
|--------|--------|------|-------------|
| **Material Match** | 100 | Hard | Printer must support the required material type. Exact loaded match = 100, supported but not loaded = 50, model-level support = 40, no data = 30, unsupported = eliminated |
| **Nozzle Diameter** | 100 | Hard | Nozzle diameter must match required diameter (±0.01mm tolerance). Exact match = 100, no nozzle data = 50, mismatch = eliminated |
| **Nozzle Hardness** | 80 | Hard* | If material is abrasive, printer must have hardened nozzle. Has hardened = 100, no nozzle data = 30, lacks hardened = eliminated |
| **Enclosure** | 80 | Hard* | If material requires enclosure (e.g., ABS, ASA), printer must have one. Has enclosure = 100, lacks = eliminated |
| **Printer Model Match** | 60 | Soft | Exact model match = 100, same manufacturer = 50, different manufacturer = 30 |
| **Build Volume** | 50 | Soft | Printer's build volume must fit the job. Fits comfortably = 100, tight fit = 20, no gcode size data = 70 |
| **Preferred Printer** | 40 | Hard* | If job has preferred printer list, printer must be in it. In list = 100, not in list = 30, explicitly excluded = eliminated |
| **Queue Depth** | 30 | Soft | Favor printers with shorter queues. Depth 0 = 100, 1-2 = 70, 3-5 = 40, 6+ = 10 |
| **Printer Group** | 0 | Hard* | If gcode has `PrinterGroupId`, printer must be in that group. Eliminates if mismatch. Zero weight (gate, not scoring factor) |
| **Availability** | 0 | Hard | Printer must be available, not in maintenance, enabled, and not in `PendingReady`. Zero weight (pre-filter) |

**Hard vs Soft Requirements:**
- **Hard Requirements** (marked with `IsHardRequirement: true`) — A score of 0 eliminates the printer. It cannot be assigned this job.
- **Soft Requirements** — Low scores reduce the weighted average but don't eliminate. Printer remains eligible.

(*) Some factors are conditionally hard. For example, Enclosure is only a hard requirement if the material needs an enclosure.

### Scoring Algorithm

```
1. For each printer:
   a. Evaluate all 10 factors → FactorScore{Score, Weight, IsHardRequirement}
   b. If any hard requirement = 0, eliminate printer
   c. Calculate weighted average: Σ(score × weight) / Σ(weights)

2. Sort results:
   a. Non-eliminated printers sorted by score descending
   b. Eliminated printers at the end
```

### Example Score Breakdown

**Job Requirements:**
- Material: PLA
- Nozzle: 0.4mm
- Printer Model: Prusa MK4
- Preferred: None

**Candidate Printer (Prusa MK4S):**
```json
{
  "printerId": "abc-123",
  "printerName": "MK4S-01",
  "totalScore": 87.25,
  "eliminated": false,
  "scoreBreakdown": {
    "Availability": { "score": 100, "weight": 0 },
    "MaterialMatch": { "score": 100, "weight": 100 },  // PLA loaded
    "NozzleDiameter": { "score": 100, "weight": 100 }, // 0.4mm exact match
    "BuildVolume": { "score": 100, "weight": 50 },     // Fits comfortably
    "Enclosure": { "score": 100, "weight": 80 },       // PLA doesn't need one
    "NozzleHardness": { "score": 100, "weight": 80 },  // PLA isn't abrasive
    "ModelMatch": { "score": 50, "weight": 60 },       // Same manufacturer (Prusa)
    "QueueDepth": { "score": 70, "weight": 30 },       // 1 job queued
    "Preferred": { "score": 70, "weight": 40 },        // No preference set
    "PrinterGroup": { "score": 100, "weight": 0 }      // No group restriction
  }
}
```

**Weighted Average Calculation:**
```
Score = (100×100 + 100×100 + 100×50 + 100×80 + 100×80 + 50×60 + 70×30 + 70×40) / (100+100+50+80+80+60+30+40)
      = 46,900 / 540
      = 86.85 (rounded to 87.25 in actual implementation)
```

---

## Dispatch Modes

The system supports three operational modes:

### Manual
**Behavior:** Auto-dispatch is disabled. All job assignments must be done manually by operators.

**Use Case:** Full operator control. Useful during testing, commissioning new printers, or when manual job routing is preferred.

**Trigger Response:** Background service exits immediately when it reads the trigger event.

### Suggest
**Behavior:** System scores jobs and sends suggestions via SignalR, but does NOT automatically dispatch.

**Use Case:** Operator approval workflow. Farm manager reviews scored candidates and decides which assignments to accept.

**Trigger Response:**
1. Score candidate jobs for the idle printer
2. Find best match above minimum threshold
3. Log suggestion to `DispatchLogs`
4. Send `dispatchsuggestion` SignalR event to UI
5. Operator manually dispatches via "Dispatch" button in UI

**UI Notification Example:**
```
Job "Benchy-v2.gcode" suggested for Printer MK4-02 (Score: 92.4)
[View] [Dispatch] [Dismiss]
```

### Auto
**Behavior:** System scores jobs and automatically dispatches the best match without operator intervention.

**Use Case:** Lights-out printing. Maximizes throughput by eliminating human delay in job assignment.

**Trigger Response:**
1. Score candidate jobs for the idle printer
2. Find best match above minimum threshold
3. Call `JobDispatchService.DispatchAutoJobAsync()` with the score and both revisions
4. Log assignment to `DispatchLogs` and recheck the resulting revisions at claim
5. Send `jobautodispatched` only after the backend accepts the start

The automatic claim records `ReadyConfirmation` with actor `system:auto-dispatch`
and consumes the approval before upload. An upload failure, rejected Start
or unknown outcome does not restore Ready. Resolve any uncertain outcome
before confirming the bed again. A stale selection cannot start a print.
An existing `Dispatched` log records the assignment, not proof that a
print started. A skipped claim does not add a `Failed` row.

---

## Configuration

Auto-dispatch operates on **3 independent layers** that must all be enabled for full automation:

### Layer 1: System-Level Toggle (AutoDispatchEnabled)
**What it does:** Master on/off for the entire auto-dispatch system.
**How to enable:** Print Queue Dashboard → Settings icon → toggle "Auto-Dispatch" on

### Layer 2: System-Level Mode (AutoDispatchMode)
**What it does:** Decides what the system does when it finds a compatible printer.
**Options:**
- `Manual` — System does nothing. You manually dispatch jobs. (Default seed value)
- `Suggest` — System scores jobs and shows suggestions on printer cards. You click to approve.
- `Auto` — System automatically dispatches best match. Lights-out printing.

**⚠️ Critical:** The toggle alone sets `enabled=true` but leaves mode at `Manual`. **You must ALSO set the mode** via API or via a backend configuration change.

### Layer 3: Per-Printer Opt-In (Auto-Dispatch Enabled)
**What it does:** Each printer decides if it participates in auto-dispatch. (Database schema field: `AutoPrintEnabled`)
**How to enable:** Click the Zap (⚡) icon on individual printer cards, OR use bulk toggle to enable all at once.

---

## How to Properly Enable Auto-Dispatch

**Step 1: Set System Mode via API**
```bash
curl -X PUT http://localhost:5245/api/dispatch-settings \
  -H "Content-Type: application/json" \
  -d '{
    "autoDispatchEnabled": true,
    "autoDispatchMode": "Auto",
    "idleThresholdSeconds": 10,
    "minimumScoreThreshold": 50.0,
    "maxConcurrentDispatches": 5,
    "loadBalancingStrategy": "BestFit"
  }'
```

**Step 2: Enable Printers**
- UI: Toggle Zap (⚡) icon on each printer card
- OR API: `PUT /api/auto-dispatch/{printerId}/enabled` with `{ "enabled": true }`
- OR Bulk: Use global toggle on Print Queue Dashboard

**Step 3: Verify Settings**
```bash
curl http://localhost:5245/api/dispatch-settings
```

Response should show:
```json
{
  "autoDispatchEnabled": true,
  "autoDispatchMode": "Auto",  // NOT "Manual"
  "idleThresholdSeconds": 10,
  "minimumScoreThreshold": 50.0,
  "maxConcurrentDispatches": 5,
  "loadBalancingStrategy": "BestFit"
}
```

---

## Configuration Reference

### System-Level Settings (Singleton Entity)

Stored in `DispatchSettings` table (single row):

| Setting | Type | Default | Description |
|---------|------|---------|-------------|
| `AutoDispatchEnabled` | `bool` | `false` | Master on/off switch. Requires mode ≠ Manual to activate. |
| `AutoDispatchMode` | `enum` | `Manual` | **⚠️ CRITICAL:** Mode must be "Suggest" or "Auto" for dispatch to work. Defaults to "Manual" (disabled). |
| `IdleThresholdSeconds` | `int` | `10` | Delay after print completion before dispatch cycle runs (seconds). Skipped for upload-and-print triggers. |
| `MinimumScoreThreshold` | `double` | `50.0` | Minimum compatibility score required (0–100). Jobs below this are not dispatched/suggested. |
| `MaxConcurrentDispatches` | `int` | `5` | Maximum number of simultaneous dispatch cycles allowed (prevents thundering herd). |
| `LoadBalancingStrategy` | `enum` | `BestFit` | Strategy for batch dispatch: `BestFit`, `RoundRobin`, or `LeastBusy` (future feature). |

**Access:**
- GET `/api/dispatch-settings` — Returns current settings
- PUT `/api/dispatch-settings` — Updates settings (requires authentication)

### Per-Printer Opt-In

Each printer has two auto-dispatch properties:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `AutoDispatchEnabled` | `bool` | `false` | Whether this printer participates in auto-dispatch. Must be enabled for that printer to receive dispatched jobs. |
| `AutoDispatchState` | `enum` | `None` | Current ready-gate state: `None` (idle), `PendingReady` (awaiting bed clear), or `Ready` (cleared, ready for next job). |

**How to Enable:**
- **UI:** Toggle the Zap (⚡) icon on the printer card in the Printers Dashboard
- **API:** PUT `/api/auto-dispatch/{printerId}/enabled` with `{ "enabled": true }`

**Bulk Operations:**
- PUT `/api/auto-dispatch/enabled` — Enable/disable for ALL printers at once (requires `farm_admin` role)

**UI Indicator:**
Global toggle appears on Print Queue Dashboard showing `X/Y printers` enabled. Clicking toggles all printers on/off.

---

## API Endpoints

### Dispatch Settings

#### GET `/api/dispatch-settings`
Returns current system-wide auto-dispatch settings.

**Response:**
```json
{
  "autoDispatchEnabled": true,
  "autoDispatchMode": "Auto",
  "idleThresholdSeconds": 10,
  "minimumScoreThreshold": 50.0,
  "maxConcurrentDispatches": 5,
  "loadBalancingStrategy": "BestFit",
  "updatedAt": "2025-01-15T10:30:00Z"
}
```

#### PUT `/api/dispatch-settings`
Updates auto-dispatch settings. **⚠️ Remember to set both `autoDispatchEnabled: true` AND `autoDispatchMode: "Auto"` (or "Suggest").**

**Request:**
```json
{
  "autoDispatchEnabled": true,
  "autoDispatchMode": "Auto",
  "idleThresholdSeconds": 15,
  "minimumScoreThreshold": 60.0,
  "maxConcurrentDispatches": 10,
  "loadBalancingStrategy": "BestFit"
}
```

**Validation:**
- `idleThresholdSeconds` >= 0
- `minimumScoreThreshold` between 0 and 100
- `maxConcurrentDispatches` >= 1
- `autoDispatchMode` must be `Manual`, `Suggest`, or `Auto`

### Auto-Dispatch (Ready Gate)

These ready-gate endpoints use the `/api/auto-dispatch/` route.

#### GET `/api/auto-dispatch/{printerId}/status`

Returns auto-dispatch status for a specific printer.

**Response:**
```json
{
  "printerId": "abc-123",
  "enabled": true,
  "state": "PendingReady",
  "queueDepth": 3,
  "dispatchStateETag": "AQIDBA==",
  "nextJobETag": "BQYHCA=="
}
```

#### POST `/api/auto-dispatch/{printerId}/ready`

Confirms the bed is clear and attempts to dispatch the exact reviewed queue-head
job. The request requires the current dispatch-state revision:

```http
POST /api/auto-dispatch/{printerId}/ready
If-Match: AQIDBA==
```

**Compatible response (`200`):**

```json
{
  "status": {
    "printerId": "abc-123",
    "enabled": true,
    "queueDepth": 2
  },
  "nextJob": {
    "id": "job-456",
    "name": "Benchy-v2.gcode",
    "estimatedFilamentUsageG": 15.2,
    "requiredMaterialType": "PLA",
    "estimatedPrintTime": "00:45:00"
  },
  "filamentCheck": {
    "outcome": "Compatible",
    "sufficient": true,
    "remainingWeightG": 850.0,
    "requiredWeightG": 15.2,
    "loadedMaterial": "PLA",
    "requiredMaterial": "PLA",
    "materialMismatch": false,
    "message": "Filament OK: 850.0g remaining, 15.2g required"
  },
  "dispatchInitiated": true,
  "requiresFilamentOverride": false,
  "filamentOverrideApplied": false
}
```

**Legacy confirmation challenge (`409`):**

The current server does not issue this challenge: filament mismatches are
advisory, so `requiresFilamentOverride` and `filamentOverrideApplied` are
always `false`. The fields and the override request below remain in the API
contract for compatibility with existing clients. The web app neither prompts
for nor sends a filament override.

```json
{
  "status": {
    "printerId": "abc-123",
    "enabled": true,
    "state": "PendingReady",
    "queueDepth": 3,
    "dispatchStateETag": "AQIDBA=="
  },
  "nextJob": {
    "id": "job-456",
    "name": "Benchy-v2.gcode",
    "jobETag": "BQYHCA==",
    "jobKind": "Standard"
  },
  "filamentCheck": {
    "outcome": "Incompatible",
    "sufficient": false,
    "loadedMaterial": "ABS",
    "requiredMaterial": "PLA",
    "materialMismatch": true,
    "message": "Material mismatch: loaded ABS, job requires PLA"
  },
  "dispatchInitiated": false,
  "requiresFilamentOverride": true,
  "filamentCheckETag": "CRITDA=="
}
```

`Unknown` is returned when filament data cannot be verified, including when no
spool is assigned, required data is missing, Spoolman is unavailable, or the
check throws. Unknown data is never reported as compatible.

To confirm the displayed warning, repeat the request with all reviewed
revisions:

```http
POST /api/auto-dispatch/{printerId}/ready?confirmFilamentOverride=true
If-Match: AQIDBA==
X-Job-If-Match: BQYHCA==
X-Filament-Check-If-Match: CRITDA==
```

The server reruns the filament check when accepting the request and again in the
authoritative dispatch claim. It also uses the reviewed printer revision to
fence concurrent spool-assignment changes. A changed job or dispatch state
returns `412`; changed filament evidence returns a fresh `409` challenge.
Missing confirmation revisions return `428`, and malformed revision values
return `400`.

If the physical printer request has an unknown outcome, the endpoint returns
HTTP `202` with `dispatchInitiated: true`,
`dispatchReconciliationPending: true`, and `dispatchOutcome: "Unknown"`. The
job may have started, so clients must show reconciliation-pending status rather
than retrying or reporting that dispatch was rejected.

The endpoint also returns HTTP `202` when the upload to the printer is still in
progress after a short hand-off window (about 10 seconds). That response has
`dispatchInitiated: true`, `dispatchReconciliationPending: true`, and
`dispatchOutcome: null`. The dispatch keeps running in the background and is
not cancelled if the client disconnects; only application shutdown stops it
(see [design decision 9](#9-shutdown-cancels-in-flight-ready-dispatches-and-reconciles)).
`nextJob` details are redacted until the background dispatch has claimed the
job for this printer. The final state arrives through the
`autodispatchstatechanged` SignalR event or the status endpoint. Clients must
not retry while reconciliation is pending.

#### POST `/api/auto-dispatch/{printerId}/skip`
Skips the next queued job (cancels it). If more jobs remain, stays in `PendingReady`; otherwise transitions to `None`.

**Response:**
```json
{
  "printerId": "abc-123",
  "enabled": true,
  "state": "PendingReady",
  "queueDepth": 2
}
```

#### POST `/api/auto-dispatch/{printerId}/cancel`
Cancels the auto-dispatch workflow. Returns printer to `None` state without affecting queued jobs.

**Response:**
```json
{
  "printerId": "abc-123",
  "enabled": true,
  "state": "None",
  "queueDepth": 3
}
```

#### PUT `/api/auto-dispatch/{printerId}/enabled`
Enables or disables auto-dispatch for a specific printer.

**Request:**
```json
{
  "enabled": true
}
```

**Response:** Same as GET `/api/auto-dispatch/{printerId}/status`

#### PUT `/api/auto-dispatch/enabled`
Enables or disables auto-dispatch for ALL printers at once. Requires `farm_admin` role.

**Request:**
```json
{
  "enabled": true
}
```

**Response:**
```json
[
  {
    "printerId": "abc-123",
    "autoPrintEnabled": true,
    "state": "None",
    "queuedJobCount": 3
  },
  {
    "printerId": "def-456",
    "autoPrintEnabled": true,
    "state": "PendingReady",
    "queuedJobCount": 1
  }
]
```

### Dispatch Dashboard

#### GET `/api/dispatch/queue-status`
Returns current queue status: pending unassigned jobs, per-printer queue depth, idle/busy printer counts, and 24-hour dispatch statistics.

**Response:**
```json
{
  "pendingUnassignedJobs": 8,
  "totalQueuedJobs": 25,
  "idlePrinters": 3,
  "busyPrinters": 7,
  "printerQueueDepths": [
    {
      "printerId": "abc-123",
      "printerName": "MK4-01",
      "queueDepth": 2,
      "isPrinting": true,
      "isAvailable": true
    }
  ],
  "stats": {
    "dispatchesLast24Hours": 142,
    "averageScoreLast24Hours": 87.3,
    "autoDispatchesLast24Hours": 120,
    "failedDispatchesLast24Hours": 3
  }
}
```

#### GET `/api/dispatch/history?page=1&pageSize=20`
Returns paginated dispatch history log entries, most recent first by default.
Optional inclusive UTC `dateFrom` / `dateTo` bounds filter the result before sorting
and pagination. `sortBy` accepts `time`, `job`, `printer`, `action`, or `score`;
`sortDirection` accepts `asc` or `desc` (default). Invalid sort values return 400.
Job and printer names use the database's configured collation, so case and locale
ordering can differ between deployments. Actions sort by their stored string names; missing scores sort last in both
directions. Equal values use newest timestamp, then ascending log ID as stable
tie-breakers. The response shape is unchanged.

The Dispatch Log headers use these server sorts across the entire filtered result,
not just the visible page. Changing a sort returns to page 1; clearing it restores
newest-first. Reason is intentionally not sortable.

**Response:**
```json
{
  "items": [
    {
      "id": "log-789",
      "printJobId": "job-456",
      "jobName": "Benchy-v2.gcode",
      "printerId": "abc-123",
      "printerName": "MK4-01",
      "action": "Dispatched",
      "score": 92.4,
      "reason": "Dispatched by system:auto-dispatch",
      "createdAtUtc": "2025-01-15T10:30:00Z"
    }
  ],
  "totalCount": 523,
  "page": 1,
  "pageSize": 20
}
```

---

## SignalR Events

Real-time notifications sent to all connected clients via the `PrinterHub`:

### `jobautodispatched`
Fired when a job is automatically dispatched in Auto mode.

**Payload:**
```json
{
  "jobId": "job-456",
  "jobName": "Benchy-v2.gcode",
  "printerId": "abc-123",
  "printerName": "MK4-01",
  "score": 92.4,
  "mode": "Auto"
}
```

**Frontend Handling:**
- Invalidates printer queries and queue queries
- Shows success toast: "Job 'Benchy-v2.gcode' auto-dispatched to MK4-01"
- Updates printer card status in real-time

### `dispatchsuggestion`
Fired when a job is suggested in Suggest mode (operator must manually dispatch).

**Payload:**
```json
{
  "jobId": "job-456",
  "jobName": "Benchy-v2.gcode",
  "printerId": "abc-123",
  "printerName": "MK4-01",
  "score": 92.4
}
```

**Frontend Handling:**
- Shows info toast with action button: "Job 'Benchy-v2.gcode' suggested for MK4-01 (Score: 92.4) [Dispatch]"
- Clicking [Dispatch] button calls POST `/api/dispatch/{jobId}/dispatch-to` with `{ "printerId": "abc-123" }`

### `dispatchfailed`
Fired when auto-dispatch attempts fail (no compatible printers, assignment error, etc.).
The worker skips a superseded selection without this event only when both
current revisions are known and at least one differs from the expected
job and Ready revisions. After assignment, it uses the revisions saved
by that assignment. A claim write failure with unchanged or missing
revision evidence still produces a failure record and notification.
For these failures, check the queue and printer status. The worker
cannot establish that another operation changed the selection.

**Payload:**
```json
{
  "jobId": "job-456",
  "printerId": "abc-123",
  "printerName": "MK4-01",
  "reason": "No compatible queued jobs found above minimum score threshold"
}
```

**Frontend Handling:**
- Shows error toast: "Auto-dispatch failed for MK4-01: No compatible jobs found"
- Logs error to console for debugging

### `autoprintstatechanged`
Fired when a printer's `AutoDispatchState` changes (e.g., `None` → `PendingReady` → `Ready`).

**Payload:**
```json
{
  "printerId": "abc-123",
  "autoPrintEnabled": true,
  "state": "PendingReady",
  "queuedJobCount": 3
}
```

**Frontend Handling:**
- Invalidates auto-dispatch status queries
- Shows/hides Bed Clear Banner based on state
- Updates printer card UI

---

## Frontend UI

### Global Auto-Dispatch Toggle (Print Queue Dashboard)

**Location:** Print Queue Dashboard page header

**Component:** `AutoDispatchGlobalToggle`

**Behavior:**
- Displays toggle switch with label "Auto-dispatch (X/Y printers)"
- Shows total printers and how many have auto-dispatch enabled
- **Indeterminate state** — Toggle appears partially filled if some (but not all) printers are enabled
- Clicking toggle enables/disables auto-dispatch for ALL printers at once
- Requires `farm_admin` role for bulk operations
- Shows loading state while mutation is in progress

**Visual States:**
```
☐ Auto-dispatch (0/10 printers)        — All disabled
▣ Auto-dispatch (partial) (5/10)       — Indeterminate (some enabled)
☑ Auto-dispatch (10/10 printers)       — All enabled
```

### Per-Printer Zap Icon (Printer Cards)

**Location:** Printer card in Printers Dashboard (both collapsed and expanded views)

**Icon:** ⚡ (Zap/lightning bolt)

**Behavior:**
- Icon appears in top-right corner of printer card
- **Disabled state** (⚡ grayed out) — Printer is NOT opted into auto-dispatch
- **Enabled state** (⚡ bright yellow/accent color) — Printer IS opted into auto-dispatch
- Clicking icon toggles auto-dispatch for that printer only
- Shows loading spinner while mutation is in progress
- Toast notification confirms enable/disable action

**Visual States:**
```
⚡ (gray)    — Auto-dispatch disabled for this printer
⚡ (yellow)  — Auto-dispatch enabled for this printer
🔄 (spinner) — Toggle in progress
```

### Bed Clear Banner (Printer Cards)

**Location:** Appears on printer card when `AutoDispatchState = PendingReady`

**Component:** `BedClearBanner`

**Layout:**
```
┌────────────────────────────────────────────────────┐
│ ⚠️ Print complete — confirm bed is clear           │
│   (3 jobs queued)                                  │
│                                                    │
│ [✓ Confirm] [⏭ Skip] [✕ Cancel]                   │
└────────────────────────────────────────────────────┘
```

**Action Buttons:**

1. **Confirm** (green, success variant)
   - Label: "Confirm"
   - Icon: CheckCircle
   - Action: POST `/api/auto-dispatch/{printerId}/ready` for standard jobs with
     auto-dispatch enabled. When disabled, POST `/api/auto-dispatch/{printerId}/bed-clear`
     records clearance only; a start still requires a separate action.
   - Behavior:
     - Compatible filament dispatches the exact reviewed job.
     - Incompatible or unknown filament opens a confirmation modal showing the server-provided warning; the job is not dispatched.
     - Confirming retries with the reviewed job, dispatch-state, and filament-check revisions.
     - If conditions changed, the modal shows the new warning and requires confirmation again.
     - Success messaging appears only when the server reports `dispatchInitiated: true`.
   - After ten seconds without a reply the control checks the printer's saved
     status or bed-clear record. **Check again** is read-only, not another
     confirmation. See [Checking a manual start](./JOB_QUEUE_ARCHITECTURE.md#checking-a-manual-start).

2. **Skip** (secondary variant)
   - Label: "Skip"
   - Icon: SkipForward
   - Action: POST `/api/auto-dispatch/{printerId}/skip`
   - On Success: Cancels next queued job, shows info toast

3. **Cancel** (ghost variant)
   - Label: "Cancel"
   - Icon: Close
   - Action: POST `/api/auto-dispatch/{printerId}/cancel`
   - On Success: Exits auto-dispatch workflow, shows info toast

**Visual Styling:**
- Border: `border-pf-warning/30`
- Background: `bg-pf-warning/10`
- Text: `text-pf-warning` (yellow/warning color)
- All buttons disabled when any action is in progress

---

## Design Decisions

### 1. Upload-and-Print Dispatches Immediately (No Idle Delay)

**Decision:** When a user uploads a G-code file with a printer pre-assigned, the trigger calls `NotifyJobQueued()` with `SkipIdleThreshold = true`, bypassing the idle threshold delay.

**Rationale:**
- User explicitly chose a printer and expects immediate dispatch
- No benefit to waiting — printer is already idle and ready
- Faster user feedback ("job started" toast within seconds, not after 10s delay)
- Upload-and-print is a manual action, not an automated trigger

**Alternative Rejected:** Apply idle threshold to all triggers uniformly. This would frustrate users who upload files and wait unnecessarily for the delay to elapse.

### 2. No Compatible Printer? File Uploaded, NOT Queued

**Decision:** When auto-dispatch is enabled and a user uploads a G-code file without pre-assigning a printer, the system scores all printers. If no printer scores above the minimum threshold, the file is uploaded to storage but NOT queued.

**Rationale:**
- Prevents jobs from getting stuck in the queue with no path to dispatch
- Forces user to manually review compatibility and assign a printer
- Avoids "orphaned jobs" that auto-dispatch will never pick up

**Alternative Rejected:** Queue the job anyway and hope a compatible printer becomes available later. This clutters the queue with undispatchable jobs and confuses operators.

**User Experience:**
- Upload succeeds (file saved to storage)
- Toast notification: "File uploaded, but no compatible printers found. Assign manually to queue."
- User can assign later via "Assign to Printer" dropdown in Files view

### 3. Ready Gate Between Consecutive Prints

**Decision:** After a print completes on an auto-dispatch-enabled printer, the operator must explicitly confirm the bed is clear before the next job starts.

**Rationale:**
- **Safety:** Prevents print-on-print collisions (printing on top of previous print still on bed)
- **Quality:** Allows operator to inspect finished print and ensure bed adhesion is clean
- **Flexibility:** Operator can skip or cancel the workflow if they need to perform maintenance
- **Human-in-the-loop:** Even in Auto mode, requires human confirmation for physical state changes

**Alternative Rejected:** Fully lights-out operation with zero human interaction. This is unsafe for printers without automated bed clearing mechanisms (e.g., self-ejecting beds, conveyor belts).

**Future:** When Auto-Print hardware (bed clearing) is implemented, Ready Gate can be disabled for those printers.

### 4. SemaphoreSlim Prevents Job-Stealing Race Conditions

**Decision:** The `AutoDispatchBackgroundService` uses a `SemaphoreSlim(1,1)` to serialize the query-score-assign window. Only one printer can enter the critical section at a time.

**Rationale:**
- **Race Condition:** Without locking, two printers going idle simultaneously could both query the same job, both find it's the best match, and both try to assign it. The second would fail with a constraint violation.
- **Database Contention:** Serializing dispatch cycles eliminates concurrent writes to the same job row.
- **Performance:** Lock is held only during DB query + scoring (~100-300ms), not during the entire dispatch cycle. Other printers can process their events in parallel outside the lock.

**Alternative Rejected:** Optimistic concurrency with retry logic. This adds complexity, requires versioning the job entity, and doesn't eliminate the race — just retries after failure.

### 5. Channel Uses BoundedChannelOptions(64) with DropOldest

**Decision:** The `AutoDispatchTrigger` uses a bounded channel with capacity 64 and `FullMode.DropOldest`.

**Rationale:**
- **Backpressure:** If the background service falls behind (e.g., slow scoring, database contention), the channel prevents unbounded memory growth.
- **Drop Policy:** Dropping the oldest event is safer than dropping the newest. Recent events reflect current printer state; old events may be stale (printer could have gone offline since the event was queued).
- **Capacity:** 64 is generous for most farms. Even with 50 printers all going idle simultaneously, the channel can buffer all events.

**Alternative Rejected:** Unbounded channel. This could lead to memory exhaustion if the background service hangs or becomes very slow.

### 6. Dispatch Cycle Runs on Fire-and-Forget Tasks

**Decision:** When the background service reads a trigger event, it spawns a new `Task.Run(() => HandlePrinterIdleAsync(...))` for that printer. The main loop immediately continues reading the next event.

**Rationale:**
- **Concurrency:** Multiple printers can process dispatch cycles in parallel, maximizing throughput.
- **Non-Blocking:** Main loop never blocks waiting for a slow dispatch cycle to complete.
- **Isolation:** Each printer's dispatch cycle is independent. If one hangs or throws an exception, others are unaffected.

**Alternative Rejected:** Process events sequentially on the main loop. This would serialize all dispatch cycles, significantly reducing throughput for farms with many printers.

### 7. Minimum Score Threshold Prevents Bad Matches

**Decision:** The system only dispatches/suggests jobs where the printer's score >= `MinimumScoreThreshold` (configurable, default 50).

**Rationale:**
- **Quality Gate:** Prevents assigning jobs to barely-compatible printers where the print is likely to fail (e.g., wrong material, wrong nozzle, too large build volume).
- **Operator Intent:** Farm operators can tune the threshold based on their quality standards. High-precision jobs may require `MinScore = 80`, while prototyping jobs may accept `MinScore = 30`.
- **Audit Trail:** Logs show why a job was NOT dispatched (below threshold), helping operators understand system decisions.

**Alternative Rejected:** Dispatch to the highest-scoring printer regardless of absolute score. This could assign a job to a printer with a score of 10 (terrible match) if it's the only option.

### 8. All Dispatch Decisions Logged for Audit and ML

**Decision:** Every dispatch, suggestion, and rejection is logged to the `DispatchLogs` table with full score breakdown serialized as JSON.

**Rationale:**
- **Audit Trail:** Operators can review why the system chose (or rejected) a printer for a job.
- **Debugging:** Logs help diagnose scoring issues or unexpected dispatch behavior.
- **Future ML:** Score breakdowns provide training data for future machine learning improvements to the scoring algorithm.
- **Compliance:** Some industries require audit trails for all automated decisions affecting production.

**Log Entry Example:**
```json
{
  "id": "log-789",
  "printJobId": "job-456",
  "printerId": "abc-123",
  "action": "Dispatched",
  "score": 92.4,
  "scoreBreakdown": "{\"MaterialMatch\": {\"score\": 100, \"weight\": 100}, ...}",
  "reason": "Auto-dispatched by system (Auto mode)",
  "createdAtUtc": "2025-01-15T10:30:00Z"
}
```

### 9. Shutdown Cancels In-Flight Ready Dispatches and Reconciles

**Decision:** When the API stops, `ApplicationStopping` cancels any operator-confirmed ready dispatch that is still uploading. `DetachedReadyDispatchRunner` is a hosted service: its `StopAsync` waits up to 5 seconds for cancelled dispatches to record their claim cleanup before the process exits. Uploads are not drained to completion.

**What a shutdown leaves behind:**

| Cancelled during | Persisted state | Recovery |
|---|---|---|
| Before the claim | Job still assigned, no attempt | Operator confirms the bed again |
| Pre-call phase | Claim released | Immediately dispatchable again |
| Backend call (upload/start) | Attempt `Unknown`, reconciliation required, printer lease retained | Queue reconciliation (about every 2 minutes) uses printer evidence: active print → `Printing`; absent → job back to `Assigned` and lease released; indeterminate → lease kept |
| Cleanup cut off (process killed) | Attempt left `InProgress`, job `Starting`, lease held | Stale-attempt scan after 10 minutes, then the same reconciliation |

A shutdown can therefore neither lose a dispatch nor send it twice: the retained printer lease blocks a second claim until backend evidence resolves the first attempt.

**Printers without a history endpoint (#4208):** Some PrusaLink firmware, such as the
Prusa Core One, answers `GET /api/history` with HTTP 404. Reconciliation classifies that
as history *unsupported*, not as a transport failure. Absence then needs an uninterrupted
idle window instead of a history lookup. Every reconciliation pass must observe the
printer online, in a strictly idle state (`IDLE`, `READY` or `OPERATIONAL`), with
`/api/v1/job` returning HTTP 204. A `200` response with an empty body does not count.
Each observation must also start after the start sender durably settled. Coverage starts
when the sender settles (or at the claim, if that is later). The first qualifying
observation must come within 5 minutes of that point, and each later one within
5 minutes of the previous one. The lease is released only after at least 3 such
observations spanning 10 minutes from settlement. Only a 404 on the first history page
counts as unsupported; a 404 on a later page is a failed scan.

After the sender settles, any other observation permanently blocks idle-absence proof
for that attempt: an active or finished print, a reported job, an offline or unknown
state, a coverage gap (including an API outage), an outstanding physical control, or an
endpoint or configuration change. The window and the block are stored on the dispatch
attempt, so they survive restarts. A blocked attempt keeps its lease until the operator
resolves it through operator recovery (#4012). A proven absence takes the existing absent
path: the job returns to `Assigned` for an explicit Start, with no automatic redispatch.
Ad-hoc starts never use idle-absence proof.

This is time-bounded evidence, not provider proof. A print that both starts and ends
between two samples would go unseen. The 5-minute maximum gap keeps that interval short.
Excluding finished and stopped states also catches a recent print for as long as the
printer keeps reporting it. The window is measured with the reconciling host's clock and
assumes clocks between hosts stay roughly in sync. A sample that appears to precede
settlement blocks proof rather than counting.

**Rationale:**
- **Fits the container stop window:** Docker's default stop grace period is 10 seconds and the compose templates do not raise it. A longer drain would be killed mid-upload with no cleanup at all. The 5-second bound covers only the runner's own wait, which starts after later-registered hosted services stop. Dispatches are cancelled at `ApplicationStopping`, so cleanup starts earlier. If slow shutdown elsewhere uses up the grace period, reconciliation remains the backstop.
- **Faster recovery:** Waiting for the cleanup (bounded by its own 4-second deadline) moves an interrupted dispatch from the 10-minute stale scan to the next reconciliation pass.
- **Known cost:** An upload interrupted by a restart usually reconciles as absent, so the operator confirms the bed again. A partial file may remain on printer storage.

**Alternative Rejected:** Drain uploads for a longer bounded period. It slows every restart and requires raising the deployment stop grace period. Large G-code uploads would still not finish (#3942).

---

## Summary

The Auto-Dispatch system is a sophisticated job routing engine that maximizes printer utilization while ensuring compatibility and safety. Key strengths:

- **Event-Driven Architecture** — No polling, instant response to printer state changes
- **Multi-Factor Scoring** — 10 weighted factors ensure the right job reaches the right printer
- **Flexible Modes** — Manual, Suggest, and Auto modes support different operational styles
- **Safety Gates** — Ready Gate prevents print-on-print collisions
- **Audit Trail** — Complete logging of all dispatch decisions for compliance and debugging
- **Real-Time UI** — SignalR events keep frontend synchronized with backend state
- **Thread-Safe** — Semaphore prevents race conditions, channel provides backpressure

**Next Steps for Farm Operators:**
1. Enable auto-dispatch globally: PUT `/api/dispatch-settings` with `autoDispatchEnabled: true`
2. Choose a mode: `Suggest` for operator approval, `Auto` for lights-out
3. Opt in printers: Toggle ⚡ icon on printer cards or bulk enable via global toggle
4. Tune scoring: Adjust `MinimumScoreThreshold` based on your quality standards
5. Monitor: Review dispatch history and statistics on the dashboard

**Future Enhancements:**
- Auto-Print hardware (bed clearing) to bypass Ready Gate for equipped printers
- Batch dispatch with load-balancing strategies (RoundRobin, LeastBusy)
- Machine learning to improve scoring based on historical success/failure rates
- Per-job dispatch constraints (e.g., "only use printers in Building A")
