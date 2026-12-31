# PrintFarmer Job Queue System Architecture

**Document Date:** January 16, 2026
**Version:** 1.0
**Status:** NEEDS CONSOLIDATION

---

## Table of Contents

1. [Executive Summary](#executive-summary)
2. [System Overview](#system-overview)
3. [Components Overview](#components-overview)
4. [Data Flow](#data-flow)
5. [Current Implementation Analysis](#current-implementation-analysis)
6. [Issues & Findings](#issues--findings)
7. [Recommendations](#recommendations)
8. [Migration Plan](#migration-plan)

---

## Executive Summary

PrintFarmer's job queue system is **over-engineered with redundant components** that create maintainability and performance concerns. The system consists of four separate controllers handling overlapping responsibilities:

| Component | Route | Purpose | Status |
|-----------|-------|---------|--------|
| **JobQueueController** | `/api/job-queue` | Simple queue management | ✅ Active, in use |
| **JobQueueAnalyticsController** | `/api/job-queue-analytics` | Rich analytics & history | ✅ Active, in use |
| **PrintJobQueueController** | `/api/print-job-queue` | Duplicate basic queue | ⚠️ **UNUSED** (no DI registration) |
| **JobSchedulingController** | `/api/jobscheduling` | Future job scheduling | ✅ Active, in use |

**Key Finding:** `PrintJobQueueController` is **dead code** - it has no dependency injection registration and its frontend service (`printJobQueueService`) is only used in one legacy component (`QueueGcodeModal.tsx`).

---

## System Overview

### Purpose

The job queue system manages the lifecycle of print jobs in PrintFarmer:

```
┌─────────────────────────────────────────────────────────────┐
│                    USER INTERACTION                          │
│ (Select file to print, schedule print, view queue status)   │
└────────────────────────┬────────────────────────────────────┘
                         │
         ┌───────────────┼───────────────┐
         │               │               │
    ┌────▼────────┐  ┌──▼────────────┐  ┌─▼──────────────┐
    │  Schedule?  │  │  Print Now?   │  │ View Progress? │
    └─────┬──────┘  └────┬─────────┘  └────┬───────────┘
          │              │                  │
      YES│              │NO                │
          │              │                  │
    ┌─────▼──────┐  ┌────▼────────┐   ┌───▼──────────────┐
    │ Job        │  │ Job         │   │ Job Queue        │
    │ Scheduling │  │ Queue       │   │ Analytics        │
    │ Controller │  │ Controller  │   │ Controller       │
    └────────────┘  └─────────────┘   └──────────────────┘
          │              │                  │
          └──────┬───────┴──────────────────┘
                 │
         ┌───────▼────────┐
         │   Database     │
         │  (Jobs Table)  │
         └────────────────┘
```

### Key Concepts

- **Job States:** Queued → Printing → Completed (or Paused, Error, Cancelled)
- **Printer Assignment:** Jobs can be assigned to specific printers or auto-assigned
- **Job Filtering:** By model, material, status, priority
- **Analytics:** Historical data, duration trends, queue statistics
- **Scheduling:** Deferred execution with recurrence patterns

### Average wait-time inputs

Queue statistics average the nonnegative elapsed minutes between `QueuedAt` and
`ActualStartTime` for completed jobs queued within the inclusive 30-day lookback.
The repository streams only these two timestamp columns without tracking jobs or
loading assigned printers; an optional model filter remains a database predicate.
The calculation stays in .NET for provider consistency and returns zero for no
matches. Provider retry strategies may still buffer results internally.

### Print Queue dashboard workspace

The four tabs share one workspace with compact, tab-local metrics: live queued,
printing, paused and wait-time metrics in **Print Queue**; active printers and
completion planning in **Timeline**; selected-period statistics in **History**;
and the filtered event count in **Dispatch Log**.

Toolbars put scope/date controls first, followed by filters and sorting, then view
and refresh controls. On a first phone visit, Print Queue defaults to List and
History to Cards. An explicitly saved view always wins; switching views remains
available on phones. These presentation defaults do not change operations,
permissions, confirmation gates, or queue order.

Timeline opens on a day centered on the current time, independently of History's
and Dispatch Log's selected period, and scrolls the current time into view when it
lies inside the selected range. Day/Week, Today, and previous/next navigation update the date
controls to match the chart window. Timeline offers finite presets and requires
both custom dates; incomplete or reversed edits show an error and leave the last
valid chart window in place. History and Dispatch Log retain the **All** preset
and open-ended date filters. Completion-estimate and success-rate details are
available from keyboard- and touch-operable information buttons.
Changing the grouping preserves horizontal position. History retains all existing
sort modes; Dispatch Log sorts its whole
filtered result before pagination (see [dispatch history](AUTO_DISPATCH.md#dispatch-dashboard)).
Dispatch keeps its current rows and controls mounted during page/sort requests,
with a busy indicator so keyboard focus and the event count do not disappear.

History → **Rerun** queues one new copy of the stored G-code on the same printer,
without re-slicing or editing the original job. Notes and harvesting do not
invalidate the selection. Changing to another in-service printer requires fresh
confirmation. A temporarily offline printer can still receive a queued job.
Rerun never picks a replacement printer automatically. Calibration jobs require
a new calibration attempt, even if the printer is also unavailable.

Printer history can link a record to an existing local job only when the job has
a recorded start and is the sole plausible match. Queue time is not evidence
that a rerun printed, and a matching clock second cannot break a tie between
competing runs. Replaying a record does not move an established link between
local jobs or apply an old completion to a requeued job. OctoPrint reuses
filename-based IDs, so a later run of the same file is stored under an ID
qualified with its start second instead of overwriting or discarding the stored
occurrence. When competing local runs make a record ambiguous, sync keeps the
provider record as its own history row instead of linking or dropping it.

History sync logs and skips records with unrepresentable timestamps without
dropping valid neighbors. When the start is valid but the end is not, full sync
keeps its watermark before that start so a corrected record can be picked up;
during recovery it keeps the recovery checkpoint until the record imports.
Future starts do not advance the watermark. Full sync conditionally replaces a
future watermark with a recovery checkpoint before fetching, so an empty page
does not end recovery. Linking during recovery or replacing a seeded record
requires a matching start second as well as a unique candidate. An unverified
delayed completion can remain separate from the local dispatch row.

When the original printer is missing or unassigned, nothing is queued. The alert
reads: “Original printer unavailable. Choose a file in the G-code library to queue a new print.”
For an accessible printer marked **Out of Service**, the alert names the printer:
“Printer Alpha is out of service. Return it to service or queue a new print from the G-code library.”

If the original checksum is missing (including on older jobs), the file is
unreadable, or its contents have changed, nothing is queued. The alert reads:
“Original G-code unavailable or changed. Choose a file in the G-code library to queue a new print.”

The dialog captures the file and printer when it opens. Changing the assigned
printer's backend, address or port requires fresh confirmation, even if its
display name stays the same. A change in online status alone does not.
The client waits for verification without its usual 30-second cutoff and never
retries automatically. Switching tabs does not allow another request for that
job while the first is pending.
A successful rerun clears only the alert visible when the dialog opened. Newer
warnings, including dispatch warnings and repeated messages, stay visible.

### Priority contract

`PrintJobPriority` is the canonical queue-priority scale at every API and UI
boundary:

| Name | Stored value |
|---|---:|
| `Low` | 0 |
| `Normal` | 1 |
| `High` | 2 |
| `Urgent` | 3 |

REST and SignalR payloads use the enum names as strings. The database stores
their integer values with `Normal` as the default and constrains rows to
`0..3`.

The `CanonicalizePrintJobPriority` deployment migrations preserve existing
defined values. Legacy values below `0`, including the former web value `-1`,
map to `Low`; values above `3` map to `Urgent`. This clamps malformed rows to
the nearest conservative boundary without promoting an old low-priority job
or demoting an old high-priority job.

### Queue ordering and drag-to-reorder

`QueuePosition` is comparable only within one assigned-printer queue or the
unassigned queue. General job reporting and cross-scope eligible-head comparison
retain `Priority desc → QueuedAt asc → Id asc`; single-scope lists and
ready-head consumers use `Priority desc → QueuePosition asc → QueuedAt asc →
Id asc`. Mixed-scope dispatch evaluates
each scope independently, skips ineligible jobs until it finds that scope's
eligible head, then compares the two heads using the cross-scope ordering.

The active queue client API (`GET /api/job-queue-analytics`, default
`sortBy=priority`) is distinct from general reporting: it returns a flat array
grouped by `job.assignedPrinterId`, unassigned first then printer ID, with queued
rows in each group in scope-local order. The repository's internal `queue`
sort applies the scope key before priority/position and before pagination;
its general `priority` sort stays cross-scope FIFO. No cross-scope position
comparison or client sorting is involved. Groups can span pages; clients
append pages, preserve response order within groups, and restrict drag to one
group. Printing and other active rows may also appear; clients filter queued
rows without reordering them. Deadline and terminal-status views are reporting
views, not drag order. The per-printer endpoint returns flat job DTOs in three
active bands: Starting/Printing/Paused occupying rows, then Assigned
committed-handoff rows, then Queued rows. The first two bands use priority/time/ID
order, never queue position; only the Queued band uses scope-local position.
The limit applies across all bands and no terminal rows are included.
This coordinator-authorized PLAN clarification preserves queued/in-progress
visibility rather than treating the original Printing/Queued wording as
permission to hide active states. It changes read membership only: Assigned,
Starting, Printing and Paused remain ineligible for reorder or new dispatch.

`PUT /api/job-queue/jobs/{id}/position` requires `Queue.Write`, the moved job's
`If-Match` ETag, and exactly one neighbor ID plus its matching body ETag. The
moved job adopts the neighbor's priority. In one transaction, only queued
positions in the moved job's scope are permuted among their existing values;
assigned rows remain fixed and the allocator's `NextPosition` watermark is not
changed. Updated rows receive new row versions. A successful reorder broadcasts
the existing lowercase `jobqueueupdate` event.

In the active queue's table and card views, use the play button to start an
assigned print, the calendar to schedule it, or the circled X to cancel it.
Hover or focus a button to see its action. The list view retains text labels.

The table also uses two bars for Pause, a play triangle for Resume, and a stop
square for Abort. Abort stops the current print attempt but keeps the job in
the queue; the red circled-X Cancel removes it. These actions retain their
text labels in List and Cards.

### Checking a manual start

The web app waits up to ten seconds **per action** for bed clearance, Start
or Resolve. This limits the browser wait, not the upload. **Checking**
followed by the printer name means the app is reading saved state. If the
read fails, **Check again** only reads; it never repeats a command. A
timeout alone doesn't mean a print started or failed. Abort and Cancel
remain available for active jobs.

On reload the queue uses the latest `job.dispatchResult` and the
`hasPendingBedClear` hint on each queue entry. The hint is tied to the
acknowledged job revision: a requeue after Abort or an intermediate copy
does not inherit a pending start from the previous run. `GET /api/job-queue/{id}`
checks the exact job, current command validity and latest dispatch attempt.
An in-progress attempt stays pending. Only an unknown start requiring
reconciliation offers **Resolve**. Check the printer in person before
releasing it or marking a copy finished. If the saved row is still queued
and no command is pending, starting it requires another explicit action
against the reviewed revision.

If **Release printer and cancel job** releases the printer but the cancel
doesn't land, the dialog stays open on that exact job: the printer is
released and the job is still queued and on hold. **Check again** only
reads. **Cancel queued job** (requires `queue:cancel`) asks for confirmation,
then sends one queue-only cancel against the reviewed revision and reads the
job back. A stale or refused cancel is reported, not retried. Nothing is sent
to the printer.

**Queue & Start Now** on a G-code file sends a new request ID with its create
call. If no reply arrives within ten seconds, the dialog never starts the job
and stays locked against a second submission. It reads back only the job that
request created, through `GET /api/job-queue/requests?requestId=`. A late
reply is ignored. Finding the job shows it as queued; starting it is a
separate click.

### Reordering jobs

The React active-queue dashboard offers Move up/Move down buttons and native
pointer drag in table, list, and card views. Reordering is available only to
users with `Queue.Write` while the dashboard shows the unfiltered priority
queue. Each interaction moves a queued job within its assigned-printer or Any
printer group; printing, starting, paused, and assigned rows stay pinned.
Keyboard button moves announce the resulting position. The client preserves
the analytics response order, applies a temporary optimistic move, then
refreshes from the server. A stale revision or semantic conflict rolls back to
the refreshed queue with a queue-changed message; other failures remain
visible.

The endpoint returns 428 only when the moved-job `If-Match` header is missing,
412 with current moved-job and neighbor ETags for stale revisions or row-version
conflicts, 409 for semantic conflicts (including a missing neighbor), 404 when
the moved job is missing, and 400 for malformed neighbor fields or invalid
ETags. See [Queue Position API](API.md#queue-position-api) for the wire shape.

### Calibration dispatch safety contract

Generated calibration G-code has one execution path: immutable artifact
promotion followed by `POST /api/job-queue`. Direct slice send/import and the
analytics enqueue endpoint reject calibration output. The server derives the
job kind, project/attempt/snapshot/orchestration lineage, exact
printer/model/toolhead/spool, physical spool SKU and lot, capabilities, slicer
tuple, hashes, and byte count from persisted resources. Client replacements and
same-material spool substitutions are rejected.

Every physical start uses the database dispatch claim. Fresh explicit-idle
telemetry, database busy state, exact stored-byte SHA-256, compatibility,
filament sufficiency, current revisions, and exact urgent-first bed-clear
acknowledgement are fail-closed gates. Unknown backend outcomes retain the
exclusive lease until reconciliation. [Live controls](PERMISSION_MODEL.md#live-printer-controls)
require sign-in and printer visibility rather than print-start privileges.
Raw G-code, file uploads, saved settings and waiting-job edits retain their
separate checks. [Active print controls](API.md#active-print-controls) bypass
the queue and physical lease; only matching work is reconciled. For those
controls, desktop exchange tokens retain route scopes and the owner's Submit
or farm-admin access check. Idle manual controls acquire a database
physical-I/O barrier. No later dispatch may
claim the printer while that barrier is held. Direct manual-motion uncertainty
uses the release rules below, not print-start reconciliation.

A queue claim also accepts telemetry state `Complete` (for example Prusa
`FINISHED`) only while a valid printer-level operator bed-clear confirmation
exists (`PrinterBedClearConfirmation`). Confirmations are `BedClearEvaluation`
rows flagged `ConfirmsPrinterBedClear`, recorded by the job-bound ready/
acknowledgement flows or by the printer-level `POST
/api/auto-dispatch/{printerId}/bed-clear` ("Mark bed clear" on printer cards,
which requires `queue:acknowledge-bed-clear` and `queue:start`). A confirmation
is not tied to the requesting operator or a specific job and has no time limit.
It stays valid only while all of these hold: an operator (never a system actor)
recorded it; telemetry is online, reports `Complete`, and its uninterrupted
state epoch (`StateEpochStartedAtUtc`) began at or before the confirmation; and
it names the printer's current latest terminal print (or none, when the printer
has no terminal print) and post-dates that print's end. Going offline, a
state/file change, or a newer terminal print invalidates it. Accepted dispatch
recovery, an applied Abort and a completed intermediate copy also require
fresh clearance, even if the job returns to the queue between two `Complete`
polls. Abort and intermediate copies also clear pre-confirmation and reset
`Ready` to `None` so idle auto-dispatch cannot reuse an earlier approval.
Even an unleased copy creates the printer's clearance cutoff if needed,
without releasing another job's lease. An Abort honored after Start is
rejected or proven absent also retires the earlier approval. Ready rechecks
the dispatch revision after preflight. Automatic selection carries the job
and dispatch revisions across the capacity wait, checks both at assignment
and passes the resulting revisions to claim. Dispatch compares
the original acknowledgement time, not the time the camera sample was saved,
to the printer's last clearance invalidation. Removing the requeued job does
not restore clearance.

When printer auto-dispatch is off, the print-complete overlay's confirm action
uses the same printer-level bed-clear endpoint as "Mark bed clear". It records
the confirmation, dismisses any leftover ready prompt, and starts no job; a
later manual Start can use that confirmation. Skip and Cancel auto-dispatch
are hidden while auto-dispatch is off. If the displayed status is stale, a
typed `auto_dispatch_disabled` response redirects an ordinary confirmation to
the same printer-level action. With auto-dispatch on, the ready workflow is
unchanged.

Diagnostics only (issue #4437): every "Mark bed clear" request that reaches
the service (after permission and printer-access checks) logs one
`BedClearMarkRequest` line with its outcome (`recorded`; `rejected` with
`printer_not_found`, `not_operator`, `job_occupies_printer` or
`telemetry_not_fresh_complete`; `cancelled` when the caller disconnects; or
`failed` with the exception type, which includes revision conflicts returned
as HTTP 409) plus the printer's backend, model and the telemetry that decided
the outcome. An accepted per-job bed-clear acknowledgement while a valid
printer-level confirmation already existed logs `BedClearRedundantPrompt`
(`redundant_prompt`) with the existing confirmation, its source
(`mark_bed_clear` or an earlier `job_acknowledgement`), printer, backend and
model. The check runs at acknowledgement time, because the acknowledgement's
own sample then becomes the newest valid confirmation that a later claim sees.
It is best effort: a confirmation committed while the acknowledgement is being
validated is not reported. These logs never change outcomes.
Calibration confirmations set `requireAutoDispatchEnabled: true` on the
exact-job acknowledgement request. The server checks the current flag and
fences its revision in the same transaction as the start command. Explicit
manual Start omits this constraint, so the auto-dispatch flag does not restrict
it. All existing calibration eligibility checks still apply.

Without a valid printer-level confirmation, a queue claim may still consume the
job's own bed-clear acknowledgement while telemetry reports `Complete`. The
acknowledgement flow accepts `Complete` (in addition to explicit idle) only for
an operator subject; system actors cannot acknowledge a finished print. The
claim requires the matching acknowledgement key, the acknowledgement to name
this job and an operator, and `AcknowledgedAtUtc` at or after the current
`StateEpochStartedAtUtc`. The normal acknowledgement fences (expiry, queue,
printer-config, and job revisions, queue head, and durable command) still apply.
A raw `Stopped` state, which is displayed as `Complete`, is never accepted as a
finished print. A `Complete` printer with no valid confirmation or
acknowledgement keeps the existing `printer_busy_telemetry` response. Ad-hoc
starts still reject `Complete`; freshness, online, and database-busy gates are
unchanged.

### Printer materials and spool assignment

Detailed printer cards and the sidebar share one `FilamentSlots` presentation,
with spool-shaped icons, for MMUs (QidiBox, AFC, Happy Hare), multi-toolhead
(U1), AD5X, and single-toolhead printers. At rest it shows one line for the
active feed: slot (multi-feed only), material, and remaining grams when known.
Unknown grams are never shown as zero. Multi-feed devices add a slot disclosure
that expands to a rail of spools; an amber marker flags an empty slot. Without a
known active feed, the line shows the slot spools rather than inventing one.
Single-toolhead printers show no Tool or T0 label.

- **No Spoolman binding** shows a neutral spool with **+**. Device-reported
  filament can still be loaded.
- **Empty** requires the matching Spoolman record to report exactly zero
  remaining grams. Missing weights, failed reads, and coverage estimates never
  establish depletion.
- **In use** marks the feed that live telemetry confirms is loaded, not the
  slot selected for inspection.

Selecting a slot opens one panel of icon-only 44px buttons with accessible
names and tooltips. **Assign**, **Change spool**, and **Unassign** use the
existing picker and revision-checked endpoints, require `queue:write`, and keep
offline bookkeeping; errors leave assignment information visible with Retry.
After a divider, **Load**, **Unload**, and **Eject** appear only where
supported: Eject is QidiBox-only, Happy Hare unload needs a loaded gate, and
macro-driven U1/AD5X buttons act only on the active slot, otherwise disabled
with a tooltip reason. Physical filament commands require an online, visible
printer and keep existing confirmations and heat-then-unload.

The slot panel replaces the generic Load/Unload macro group. There is no
separate printer-level Change Filament (M600) button; all filament and spool
handling lives in the Materials group.

The QidiBox **Rack** (external spool) is hidden by default. Edit Printer offers
a per-printer **Show external spool** toggle (`showExternalSpool`, persisted
server-side, default false). Hiding Rack keeps its spool binding and never
unassigns or actuates; when it is the active feed, the line reads
`Rack · <material>`. QidiBox gates keep persisted API indices; Rack uses its
physical toolhead binding. Coverage remains demand-driven and is not encoded in
spool rings.

### QidiBox filament controls

QidiBox Load, Unload, and Eject use the MMU gate-action endpoint with the
zero-based box gate index (for example, gate 1 is 1B). QidiBox, AFC, and
Happy Hare interactive actions send the typed native command once, without
PrintFarmer temperature preflight, automatic heating, or warm-up polling.
Native firmware/macros own any required heating and readiness sequence.
No firmware macros or printer configuration are modified.

The MMU panel preserves server errors. Request timeouts and lost responses are
uncertain outcomes, never permission to replay a command. Access control,
lease revalidation, and active print-attempt ownership still apply.

### Direct manual-motion control

React and iOS submit `HomeAll`, `HomeXY`, `HomeZ`, relative jog, and absolute
movement through the existing `POST /api/printers/{id}/home`, `/homexy`,
`/homez`, `/move`, and `/moveto` routes. Authorization and printer-resource
checks still precede backend I/O. The result is the ordinary `CommandResult`:
success means backend acceptance, **not physical completion or a drained motion
queue**. The direct-command timeout is five minutes.

Pending UI is bounded by the request. Errors, cancellation, and timeouts remain
visible, and a lost response is not proof that no motion occurred. Neither
clients nor plugins automatically replay an uncertain write. Another movement
requires a new explicit operator request. Guided/Expert web presentation
remains independent of permissions, native firmware rules, and command semantics.

There is no tracked-motion admission service, worker, command channel, journal,
receipt, operation ID, result polling, or recovery workflow. All
`/control-operations` admission, receipt, current-state, and recovery endpoints
are removed (`404`). Printer DTOs omit `physicalControl`, and the
`printercontroloperationupdated` SignalR event is removed.

**Moonraker transport and protection:** the plugin sends each command once over
ordinary HTTP using the configured credentials. Jog and absolute movement save
and restore G-code state without a restore move. No position, homing, geometry,
clearance, or temperature snapshot precedes an interactive command. Klipper
decides whether motion is executable against its current state and configuration.
The API retains native motion semantics, but web jog and coordinate entry
require explicit homing telemetry for the selected axis. Home acceptance is
not homing evidence; unknown axes stay disabled. Relative jogging does not
require absolute movement support. This is not a claim of collision-free motion or correct
firmware configuration. Automated and calibration workflows retain their
separate evidence requirements and attempt-bound lifecycle safeguards.

**Database coordination remains:** the generic physical-actuation barrier
serializes manual motion against other fenced controls and print dispatch. An
uncertain direct interactive outcome releases only after backend I/O settles and remains
`Unknown` in the audit; release never implies successful motion or physical
stopping. A new explicit direct admission can reclaim a crashed direct interactive
barrier after its five-minute deadline plus a 45-second grace. It never replays
the abandoned command. Exact-owner fencing prevents late settlement from
releasing a successor's barrier. Print-job and attempt-bound dispatch ownership
are not cleared by manual cleanup.

Calibration still requires fresh homing telemetry from the existing
`GET /api/printers/{id}/status` endpoint; accepting a home command alone is not
proof that the axes are homed. Static backend capabilities are not live homing
evidence.

**Emergency Stop targets the selected printer**, even if manual motion finishes
and new work starts before the stop arrives. It checks printer access and
sends once with a 20-second bound, without clearing another sender's fence.
Acceptance is not proof of
stationarity; after failure or timeout, inspect the printer. Never automatically
retry.

**Upgrade requirement:** stop every old API instance and worker before applying
the `RetireTrackedPrinterMotion` migration for PostgreSQL, SQL Server, or SQLite.
Take a pre-upgrade backup with writers stopped. Do not run mixed old/new writers.
Upgrade React and iOS alongside the API because the old motion contract no
longer exists. One-time retirement is a deployment migration, not an ongoing
motion worker.

The migration renames the tracking tables to unmapped
`RetiredPrinterControlOperations` and `RetiredPrinterEmergencyStopAttempts`,
preserving their original states, evidence, and foreign key. Historical audits
remain intact; archived rows are not live receipts or queued work.

Barrier cleanup clears only `PhysicalControl*` metadata and increments the state
revision for an existing manual command (`async_motion`, `home`, `home_xy`,
`home_z`, `move`, or `move_to`) when all of these conditions hold:

- `PhysicalControlAttemptId`, `ActiveJobId`, and `ActiveDispatchAttemptId` are null.
- No assigned print job is `Starting`, `Printing`, or `Paused`.
- No dispatch attempt requires reconciliation, has outcome `InProgress` or
  `Unknown`, or is `Accepted` without a terminal timestamp.

Other state, queue, and acknowledgement fields are unchanged. Cleanup never
replays a command or declares physical success.

Only pending/processing `PrintFarmer.Printer.ControlOperationUpdated.v1` outbox
entries are dead-lettered, with UTC completion recorded, retry scheduling
cleared, and revision incremented. Payloads, previous errors, and attempt counts
are preserved. Already published/dead-lettered tracking events and unrelated
events are untouched.

**Rollback is not a down migration:** `Down` is intentionally unsupported because
restoring queued motion intents is unsafe. Restore the pre-upgrade backup with
all writers stopped and reconcile the physical printer state with an operator
before restarting old software.

### Dispatch lifecycle and reconciliation

Dispatch attempts persist `PreCall`, `BackendCall`, `AwaitingReconciliation`,
`Accepted`, `PostAccept`, and `Terminal` phases. Pre-call exceptions re-arm the
job as `FailedBeforeStart`; backend-call exceptions require reconciliation.
Acceptance is monotonic: notification, analytics, or other post-accept failures
cannot turn an accepted physical print into `Unknown`. Persisted and client
failure details are typed and redacted.

PrusaLink starts use the backend **Command timeout** to find writable storage.
Only an unsupported storage endpoint (HTTP 404 or 405) permits the legacy USB
fallback. Discovery timeout or cancellation never starts a transfer. Once
discovery succeeds, an upload-and-start uses the **File upload timeout** for
the whole PUT, including its response. Before the start request, it reads the
stored file back within the **Command timeout** and compares its size with the
uploaded bytes. A missing file, a folder, a size mismatch, or a failed check is
`FailedBeforeStart`. This narrows, but does not close, the window in which a
same-name upload that replaced the file could print under this job: a
replacement landing between the check and the start request, a same-size
replacement, and firmware that omits the size (the check is then skipped) remain
undetected. The check is one small metadata request; it never downloads the
file. Starting an existing file instead uses
the **Print control timeout**. A lost acknowledgement after a possible start
means `Unknown`, not permission to retry.

Each reconciliation attempt shares one `BackendTimeouts:StatusPollTimeoutSeconds`
budget (default 10 seconds) across status, history detail and all history pages.
A timeout is inconclusive: the worker retains the claim, moves on to other
printers and checks again on a later scan. It does not resend the start or
change file transfer timeouts. The two-minute delay between scans is unchanged.
Timed-out accepted ad-hoc claims rotate to the back of their 20-claim batch.
Attempts skipped because a physical control is still outstanding do not rotate, so
20 or more of them in one group can hold back the rest of that group until their
controls are resolved.

Attempts are still checked one at a time, and each result is saved before the next
check. A scan covers at most 20 attempts in each of its five groups, so a scan where
every printer stalls can take about 100 times the budget (about 17 minutes at the
default) before the next scan.

### Indeterminate pre-start claim escape hatch (#2859)

An indeterminate pre-start claim is the narrow state in which the dispatch claim
was acquired, the backend request may have been sent, and no authoritative
backend job ID or exact terminal history proves either outcome. It is not a
failed start and it is not evidence of printer absence. The dispatch claim,
physical-control barrier, and job ownership remain held; reconciliation must
never release them merely because a response, log entry, or backend lookup is
missing.

The only supported escape hatch is an explicit, server-authorized operator
assertion after a physical check. It is a recovery decision, not a cancel,
retry, stale-lease cleanup, or alternative dispatch path:

1. The UI exposes a distinct `DispatchReconciliationRequired` condition for the
   exact printer and dispatch attempt. It shows the possible-start warning,
   claim age, job/attempt identity, and last reconciliation evidence. It does
   not present an ordinary cancel or retry action as a substitute.
2. The operator must hold the existing `queue:reconcile` permission and submit
   a current printer/dispatch revision. This is intentionally the existing
   farm-wide, administrator-grantable reconciliation permission; no new
   printer-resource permission or role bypass is implied. The confirmation
   is bound to the exact printer, job, and attempt. The operator must verify
   the printer is idle. If the sender is not known to have settled, the operator
   must also verify it can no longer deliver the original start. Closing the
   browser or observing idle telemetry is not sufficient.
3. The API re-reads the claim under its database fence immediately before
   accepting the assertion. It accepts only the still-indeterminate attempt
   identified by the submitted revision. A changed, terminal, or already
   overridden attempt returns a conflict and leaves all ownership unchanged.
4. On success, one database transaction atomically appends the assertion
   audit record and performs the single explicit recovery transition: close the
   indeterminate claim and release its printer/job ownership without replaying,
   cancelling, or declaring a successful physical start. If either write fails,
   neither is committed. Any subsequent dispatch is a new claim and must pass
   the normal fresh-idle and compatibility gates.

The recovery endpoint is deliberately narrower than general queue mutation:
clients cannot clear `ActiveDispatchAttemptId`, `PhysicalControlCommandId`, or
related ownership fields directly, and a successful HTTP response means only
that the operator recovery transition was durably accepted. The UI must keep
the warning and audit link visible until refreshed state proves that the
specific claim was closed.

Each assertion is an immutable recovery-evidence record, stored in the
protected dispatch/recovery journal rather than the ordinary
`QueueOperationAudits` stream that may be pruned under system-log retention.
It is retained for the deployment's incident/audit retention period and may
only be archived through an explicit, audited retention operation; it is never
deleted as ordinary queue cleanup. The record contains at least the printer ID,
job ID, dispatch-attempt ID, claim revision, prior outcome/state, actor identity,
authorization result, actor UTC time, server-recorded UTC time, assertion text
version, optional operator note, correlation/request ID, and resulting
transition. The record identifies whether the transition was accepted, rejected
as stale, or rejected because the claim was no longer indeterminate. Audit
records are append-only and hash-/identity-linked to the attempt; later
reconciliation cannot rewrite or delete the physical-check evidence.

The durable read and write contract is a printer-scoped reconciliation resource:

- `GET /api/dispatch/{printerId}/reconciliation` returns the current
  indeterminate claim (or an explicit empty result) with `printerId`,
  `printerName`, `jobId`, `jobName`, `canMarkFinished`, `dispatchAttemptId`, `claimRevision`, `claimAgeSeconds`,
  `claimedAtUtc`, `lastReconciledAtUtc`, redacted `lastEvidence`, string
  `outcome`, string `escalationLevel`, `recoveryPermission`, and
  `recoveryAuditId` when recovery has settled. It emits the opaque current claim
  ETag in the `ETag` response header; an empty result emits the printer
  reconciliation revision ETag.
- `POST /api/dispatch/{printerId}/reconciliation/recover` accepts
  a mandatory `If-Match: <claim ETag>` and mandatory
  `Idempotency-Key: <opaque key>` with this
  camelCase body:
  `{"dispatchAttemptId":"...","claimRevision":42,"physicalCheckConfirmed":true,"note":"..."}`.
  The server authenticates and authorizes `queue:reconcile`, validates the
  request shape and exact printer/attempt binding, and then requires
  `physicalCheckConfirmed: true`. Missing headers return `428`; malformed
  headers/body return `400`; missing permission returns `403` without exposing
  claim data; a stale ETag returns `412`; and a no-longer-indeterminate attempt
  returns `409`. The idempotency key is scoped to the authenticated actor,
  route, printer, and request fingerprint, stored with the original status,
  headers, and body for the documented audit-retention period. An exact replay
  is resolved after authentication but before current-state and ETag checks,
  returning the original result without another release or audit row. Reusing
  the key with a different body or scope returns `409`; a new key must pass
  the `If-Match` check. A successful new request returns `200` with the
  resulting reconciliation resource and `recoveryAuditId`.
  When the operator verifies this particular copy physically finished, the UI
  submits `completedPrintConfirmed: true` and, if required, `senderIsolationConfirmed: true`.
  This credits exactly one copy; any remaining copies stay queued and blocked.
  The attempt is `OperatorRecovered`, not backend-accepted. Completion emits no
  hardware command. Bed clearance is still required. If a new start opened
  this dialog, it targets only the older claim and never retries the new start.
- `POST /api/dispatch/{printerId}/reconciliation/confirm-started` is the
  inverse operator decision: the printer is running the claimed print. It takes
  the same `If-Match`, `Idempotency-Key`, `queue:reconcile`, and printer-scope
  fences with body `{"dispatchAttemptId":"...","claimRevision":42}`. The GET
  resource offers it through `printingMatchFileName`, set only when the cached
  status shows the printer online, active, and printing a file that matches the
  attempt's persisted identity, and the claim is a queued job still `Starting`
  on this printer, whose start sender has settled, at the endpoint recorded at
  claim time. On submit the server reads the printer status again (bounded to
  5 seconds, inside the browser's per-request budget) and rejects with
  `409 rejected_not_printing_match` unless the same match holds. It returns
  `409 rejected_printer_changed` when the printer's endpoint differs from the
  claim or changed during the read, and `409 rejected_sender_live` while a start
  or control sender, a direct Cancel/Abort, or an unsettled start sender could
  still reach the printer: a late start could otherwise begin another copy
  after this print finishes, without a bed-clear check. On success the attempt is `Accepted` (`PostAccept`), the start
  barrier clears, the job moves `Starting` → `Printing` with a history note that
  the operator confirmed it (not independently verified), pending start commands
  are finalized so they are never replayed, and the queue audit records
  `operator_confirmed_active`. The journal entry uses assertion version 5
  (`activePrintConfirmed: true` in the audit DTO). The automatic reconciler
  still credits a same-name active job only with elapsed-time proof. Prusa
  Connect Local publishes no elapsed time: its job `started` may record when
  the server first saw the print rather than when it began, so it can't prove
  an uncertain start. Operators resolve those starts with this confirmation.
- `GET /api/dispatch/{printerId}/reconciliation/audit/{auditId}` returns the
  authorized, redacted immutable recovery-evidence record, including
  `auditId`, `printerId`, `jobId`, `dispatchAttemptId`, `claimRevision`,
  `priorOutcome`, `actorId`, `actorRecordedAtUtc`, `serverRecordedAtUtc`,
  `assertionVersion`, `note`, `correlationId`, and string `transition`. The
  endpoint requires `queue:reconcile` and the same printer-resource scope used
  for reconciliation. It returns `404` for a missing record or any caller who
  lacks that permission/scope, so existence is not disclosed. Authorized
  responses expose only the listed identifiers, timestamps, enum, bounded
  assertion version, bounded operator note, and correlation ID; backend
  payloads, credentials, free-form exception text, and unrelated user data are
  always redacted.

All payloads use camelCase and string enum values. SignalR may notify clients
that this resource changed, but refresh of the GET endpoint is authoritative
after reconnect. Contract tests must pin these paths, shapes, status codes,
ETag/idempotency behavior, redaction, and authorized audit retrieval.

Time-to-live is an escalation policy, never an automatic release policy. The
default warning begins immediately, an operational escalation notification is
emitted at 15 minutes, and an overdue critical alert is emitted at 1 hour
(deployment policy may tune these thresholds, but they must be positive,
strictly increasing, and versioned). A 24-hour maximum age is a hard
escalation boundary for dashboards and incident handling, but it still retains
the claim and blocks automatic dispatch. Each threshold is a durable,
idempotent outbox event keyed by dispatch-attempt ID, escalation-policy
revision, and threshold; a unique key prevents duplicate delivery across
instances. On restart, the escalation worker scans unresolved claims and
re-enqueues every due threshold whose event is absent, then records delivery
outcomes. No timer, background repair, missing telemetry, or failed lookup may
synthesize the physical-check assertion. Only a currently authorized operator
can close the claim, and the claim remains eligible for the same explicit
recovery after escalation.

The safety invariants for this boundary are:

- No release occurs for `Unknown`/indeterminate outcome without one matching,
  durable operator assertion for the exact claim.
- Missing backend job IDs, empty history, request cancellation, timeout,
  process restart, reconciliation error, and TTL expiry all retain ownership.
- The assertion is one-use and revision-fenced; it cannot be replayed for a
  successor attempt or used after the claim has changed.
- A late backend callback cannot release a successor claim or erase the
  operator audit record.
- Automatic reconciliation and stale-lease recovery continue to exclude the
  indeterminate outcome.
- The recovery audit and ownership release commit atomically, while escalation
  notifications are independently durable and idempotent.
- UI, API, and persistence tests prove both the positive recovery path and the
  negative path: unproven absence never releases the printer automatically.

#### Implemented recovery disposition

The implementation (`DispatchRecoveryService`, `DispatchRecoveryController`)
resolves the open points of the contract above as follows:

- **Disconnected print.** The same recovery API also accepts a matching
  `Accepted` owner of a `Printing` or `Paused` job when its stored printer
  source no longer matches. It leaves the recorded outcome visible as
  `Accepted` on the reconciliation read, with `hasIndeterminateClaim: false`
  and `requiresOriginalPrinterCheck: true`. The displayed printer name may
  identify a replacement. Check the **original device** and isolate it from
  all senders. In addition to `physicalCheckConfirmed`, submit both
  `originalPrinterCheckConfirmed: true` and `senderIsolationConfirmed: true`.
  A generic confirmation returns `409 rejected_original_printer_check_required`.
  There must be no physical command barrier or live sender. The service
  rechecks the printer under lock and journals the prior state and assertions.
  Use the API above: read requires `queue:read` and printer View access;
  recovery requires `queue:reconcile` and printer Manage access. The web
  printer card probes `Starting` only, not `Printing` or `Paused`.
  Recovery releases the old import link and invalidates bed clearance. Unless
  the operator confirms a finished final copy, the job is queued and blocked
  exactly as for an indeterminate start. A confirmed final copy retains its
  timestamps but cannot link to replacement history by filename and time.
  Retirement uses the original claim fingerprint, never the replacement's.
  Without that fingerprint, returning to an old endpoint can import an
  old occurrence as a separate record. A connected owner is not eligible.
- **Distinct disposition.** An accepted recovery sets the attempt to the
  terminal, non-retryable `DispatchAttemptOutcome.OperatorRecovered`
  (`errorCode: "operator_recovery"`). It never records backend rejection,
  cancellation, completion, or acceptance. Pending start-command outbox rows
  for the attempt are dead-lettered (`operator_recovery`), pending control rows
  are superseded (`superseded_by_operator_recovery`), and the attempt's
  bed-clear record is invalidated. Successor barriers are untouched.
- **Deliberate next action.** A job that was `Starting` returns to `Queued`
  with `blockedReasonCode: "OperatorRecoveryRequired"`; `AssignedPrinterId` and
  queue position are unchanged. The dispatch claim gate and every automatic
  dispatch path (auto, batch, idle-window, startup requeue) skip such jobs
  until an operator calls
  `POST /api/dispatch/jobs/{jobId}/recovery/clear` with `If-Match: <job ETag>`
  and `queue:reconcile`. Clearing is audited and emits
  `PrintFarmer.Queue.DispatchRecoveryCleared.v1`.
- **Sender cessation (fail closed).** Recovery is refused with `409
  rejected_sender_live` while any sender for the attempt may still be live: a
  foreign physical barrier, a `Processing` start command that has not recorded
  `backend_outcome_unknown`, or a `Processing` control command. The start
  sender records `BackendSenderSettledAtUtc` when its backend I/O ends; without
  that evidence the request must also carry `"senderIsolationConfirmed": true`
  (the operator attests the printer is isolated from the backend), otherwise it
  returns `409 rejected_sender_isolation_required`. Unknown cessation never
  releases.
- **Disconnected direct controls.** A disconnected owner also retains its
  claim during a direct Pause, Resume, Cancel, Abort or emergency stop.
  A timeout or disconnected caller can end the request before the provider
  task returns. The sending host tracks that task through completion. Other
  hosts can see recent in-flight observations for five minutes, including
  when Start becomes accepted during the control request. Superseding a
  Starting receipt or advancing an interrupted Abort to manual review does
  not end this short warning. Failure-card Pause, Resume and Cancel share
  the sender checks, but recheck the original incident job and printer after
  lookup and before resolving the incident. They require the incident
  coordinator and a detection time at or after the current claim (the
  actual start for an unleased print). The feed hides older incidents
  without marking them resolved. A history sync can move the
  displayed start without moving the claim. If a callback records `Failed`
  before a Cancel reply, only explicit cancellation evidence for that
  job revision, printer and attempt can resolve the card. An ordinary
  error cannot. An uncertain response is not a refusal. The incident
  stays unresolved and HTTP 409 includes the same guidance in `error`
  and `detail`: check the printer before retrying a disputed delivery.
  Emergency stop starts without waiting for registration. A missing,
  failed or expired registration is not proof of cessation: explicit sender
  isolation is required even if the original Start sender settled. A neutral
  marker never triggers delivery or supplies a terminal outcome.
- **Request body.** Beyond the fields above, the body accepts optional
  `senderIsolationConfirmed` and `clientReportedAtUtc`. Actor identity and
  `actorRecordedAtUtc`/`serverRecordedAtUtc` are always server-derived; the
  client time is stored only as client-reported. Notes are limited to 1000
  characters.
- **Protected journal.** Evidence lives in the append-only
  `DispatchRecoveryJournalEntries` table (PostgreSQL and SQL Server
  migrations), not `QueueOperationAudits` or the generic idempotency store. It
  has no cascading relationships, is excluded from retention pruning, and
  `AppDbContext` rejects any update or delete. Accepted and denied decisions
  (`rejected_not_indeterminate` 409, `rejected_stale` 412, sender-live and
  isolation or original-device check 409) are journaled with their exact
  response for replay; changing an assertion requires a new key or returns
  `409 idempotency_key_reused`.
- **Revision churn.** The ETag is the printer dispatch-state revision. The
  reconciliation scanner advances it on every pass, so clients must refetch
  the resource and send a new `Idempotency-Key` after a `412`.
- **Escalation.** `DispatchEscalationService` scans unresolved claims every
  `Queue:DispatchEscalation:ScanInterval` (default 1 minute) and, for each due
  threshold (`Warning` immediately, `Operational` 15 minutes, `Critical`
  1 hour, `HardLimit` 24 hours, configurable and validated as positive and
  strictly increasing, versioned by `PolicyRevision`), inserts one
  `DispatchEscalationMarkers` row — unique per attempt, policy revision, and
  threshold — plus a `PrintFarmer.Queue.DispatchIndeterminateEscalated.v1`
  outbox event in the same transaction. Escalation never modifies the claim.
- **Authorization scope.** Reads require printer `View` scope; recover requires
  printer `Manage` scope and clear requires job `Manage` scope. Out-of-scope
  resources return `404`.

#### Operator escape hatch from cancel and abort

An owning `start` barrier with no persisted outcome is eligible after ten
minutes **from backend-call entry**, on the next two-minute scan. The scanner
marks it indeterminate before probing the printer. Age, an offline/idle
transition, or a filename match does not prove that the sender stopped.
Without that proof the start stays fenced until the original sender records its
outcome or an authorized operator confirms isolation. Recovery clears old
bed-clear consent; it does not dispatch the next job.

An indeterminate claim no longer prevents an operator from sending Cancel
or Abort. The backend may accept a cancellation before an in-flight start
takes effect. Keep that start fenced until its sender settles and reconcile
against the matching backend identity. A lost response is not permission to
retry. If evidence remains inconclusive, use the separate recovery workflow
after checking the printer. Recovery permissions have not changed.

The minimum validation matrix covers authorization denial, wrong-printer and
stale-revision conflicts, duplicate/replayed assertions, concurrent
reconciliation, atomic rollback when audit or release persistence fails,
restart before and after audit persistence, protected retention/archive
behavior, read-contract redaction and reconnect refresh, escalation threshold
validation, durable outbox catch-up and multi-instance deduplication, late
backend success/failure, and a database assertion that the ownership fields
remain set for every indeterminate attempt until the explicit recovery
transition commits.

The generic `/api/printers/{id}/gcode` surface is retired and always returns
`410 Gone`. Macros, multiline scripts, case variants, and firmware-specific
aliases cannot be proven non-starting. Operators and clients must use typed
home, move, temperature, filament, MMU, lifecycle, or queue-dispatch routes.

Edits to existing jobs and ordinary reruns require the current job `ETag` in
`If-Match`. Web History creates a new copy using the [reviewed file and printer](#history-rerun)
instead. Bed-clear
also requires `X-Dispatch-State-If-Match`. Missing and stale preconditions
return `428` and `412`, respectively. Auto-dispatch mutations use the dispatch
state `If-Match`; skip also uses `X-Job-If-Match`, and enablement uses
`X-Printer-If-Match`. Printer mutations and dispatch-settings updates also
require their current `ETag`. These tokens are bound to EF's update predicate,
not checked only by a prior read. Event envelopes retain compatibility ETags
and include provider-independent job/dispatch revisions, attempt number and
outcome, bed-clear command/expiry/state, and typed failure retry/reconciliation
flags.

Mutable queue resources use an application-managed `long Revision` as the EF
concurrency token on SQLite, PostgreSQL, and SQL Server. Each tracked update
increments the revision in the same write; direct atomic SQL updates increment
it explicitly. API and SignalR contracts continue to expose opaque ETags by
encoding a version byte followed by the eight-byte big-endian revision in
base64. Unversioned legacy tokens, including eight-byte SQL Server rowversions,
are treated as stale so they cannot overwrite a migrated row.
Persisted pre-upgrade acknowledgement and dispatch snapshots therefore fail
closed after migration and require the operator to acknowledge the current
queue state again.

SignalR queue events require explicit authorized printer/project/job
subscriptions. Clients proactively drain the change feed on initial connection
and reconnect, detect later sequence gaps, and refetch
`GET /api/job-queue/changes?afterSequence={n}` as REST authority.
An empty page can advance `nextSequence` past internal control observations.
Continue from that cursor while `hasMore` is true.
`GET /api/job-queue/subscription-resources` returns the complete, unpaginated
authorized current job/printer/project snapshot used to restore groups. Queue
events invalidate both the production `queue-jobs` list and `queue-stats`.
Upload progress is fenced by attempt ID, attempt number, sequence, and resource
revision; authoritative REST hydration prevents a delayed attempt from
overwriting a newer attempt.

Interactive [print controls](./API.md#active-print-controls) send once,
without queue admission. The job snapshot limits bookkeeping, not delivery.
Record accepted transitions only for matching ownership; a rejection leaves
the job unchanged. On an unknown response or unsettled start, persist an
observation, not a sendable command. The consumer checks status or exact
history without replay. An accepted Cancel or Abort overlapping Start returns
`start_in_progress` as a warning, even if Start settles during the request.
An active print keeps its ownership; only matching cancellation evidence can
apply the requested cancellation or requeue. If recovery or a newer attempt ends ownership, the
observation closes as `observation_superseded`, not a printer rejection.
While Abort delivery is pending, the Start reconciler defers cancellation
and absence for the same attempt, not a proven completion or failure.
It checks the receipt under the printer lock after the provider probe.
For a pending Abort it rejects a changed endpoint before probing and
discards all results (including provisional list UIDs) if the printer
revision changed during the probe. The original Start lease stays
available for reconciliation rather than crediting another printer.
If delivery loses its endpoint, the superseded receipt still protects
the uncertain Start from replacement probes and history import. Retention
keeps it while that attempt owns the printer. A fresh probe of the original
endpoint can settle Start, but the retired Abort cannot request a requeue.
An abandoned registration stops deferring after five minutes and is not
evidence of delivery. Known Start rejection ignores unconfirmed and
rejected registrations. While the provider UID is unknown, file/time
matching by history import cannot overwrite the pending owner.
Once an uncertain Start sender has settled, the Start reconciler also
honors direct Abort on proven cancellation. The provider must return the
claimed UID or, if none was known, a unique matching history entry with
a UID that started more than 30 seconds after claim. A mismatched detail
or ambiguous list retains ownership. Cancel still ends in Cancelled.

Legacy commands already queued retain their original fences; the public job
management service no longer exposes those enqueue methods. Unleased active
jobs can receive synthetic ownership after delivery. An overlapping Abort
can follow that ownership only when the synthetic claim captured the same
job revision, printer configuration, backend endpoint and print identity
as the original snapshot. Read the job and owner together. Dispatched
and synthetic job claims store an endpoint fingerprint, not the URL. A replacement attempt
is not eligible. A fresh operator action may pin an already-owned
pre-upgrade attempt to the endpoint verified for that request. Recovery
alone never pins an endpoint; a missing or changed Abort endpoint
requires manual review. Endpoint continuity before upgrade is unknown.
Direct Abort settlement and recovery discard evidence if the printer row
revision changes during delivery or between the start of the Abort
provider probe and the final check under the printer lock, even
when a temporary URL or port edit was reverted. An unrelated printer
edit can also prevent automatic attribution.
If an orphan check
already completed the job, uncertain delivery cannot reclaim it.

For a Starting attempt or a confirmed attempt with a history UID, Abort first tries to register
a non-sendable observation so it can retain a matching Moonraker cancellation
or PrusaLink `STOPPED` notification
even before the reply. Registration failure does not veto delivery. Neither
the observation nor its recovery acquires a physical control barrier.
On SQL Server the transaction holds an update lock on the printer row.
This serializes competing receipts and edits while allowing a queue
assignment that holds the outbox sequence to check printer availability.
Registration alone never authorizes requeue, including after a disconnect
before delivery. An interrupted printer lookup ends the request without
invoking the provider, even if the lookup later finishes. Only a lost
reply after provider invocation counts as uncertain delivery.
If an overlapping Abort is rejected, interrupted during lookup, or exits
without recording a result, a matching cancellation stays with another
request awaiting its reply or reconciling uncertain delivery. Without
one, an abandoned registration restores the
ordinary cancellation failure only for an idle or offline printer with a
retained callback; otherwise it goes to manual review.
Without a UID, ordinary callback handling applies; the Start reconciler
can still learn a UID from attributable history.

After a lost response, requeue requires an inactive printer and explicit
cancellation for the exact history UID. Each stale control's status and
history reads share one backend status-poll timeout. A timeout leaves
ownership intact for another observation or manual review, never another
send. A late reply cannot settle the receipt. All stale controls, including
legacy Cancel commands, check the printer source between reads and under
the settlement lock. This prevents mixing status and history from different
printers in one pass. A stored claim fingerprint also detects a replacement
before the next pass. Legacy claims without a fingerprint cannot establish
the original endpoint across passes. For Abort, a missing start time is
allowed on this lookup, but a timestamp before the claim second rules
out the entry. Moonraker's online `error` state permits that lookup but is
not evidence of cancellation or of an absent Start. For a seeded print,
a supplied start must match its original UTC second. A filename-based
ID such as OctoPrint's requires that positive match, not just a name.
Cached idle states and background history imports must not decide the
pending Abort. Explicit completion and failure still use normal terminal
processing. A retained cancellation falls back to ordinary failure after
rejection or 24 hours of inconclusive history only if the printer is idle,
terminal or offline. A rejected Abort while printing or paused keeps the
lease and retries the status check, not the command. Time alone never
requeues or fails a print; the receipt expires
for manual review. While it still identifies the active attempt, cached
orphan checks and history imports cannot override that decision. Retention
keeps the manual receipt and its dispatch attempt until ownership ends,
even when dispatch acceptance predates the retention window. Explicit terminal callbacks
and new operator controls remain available.

Idle notifications (`standby`, `idle`, `ready`, `operational`, regardless
of case) cannot credit a copy while Abort is unresolved. Moonraker and PrusaLink can
report failure or cancellation from paused, but paused to idle is not
completion. PrusaLink uses the configured backend port for status and
printer information. Both observations must share the endpoint and row
revision, even after an edit is reverted. Only the poller's own committed
nozzle or MMU update carries the active state or a pending `STOPPED`
retry to the new revision. The terminal writer rechecks
that source and the poll generation under the printer lock. A rolled-back
STOPPED receipt can retry only on another matching STOPPED poll from
that revision. The poller does not interpret a subsequent READY or IDLE
as completion. If the failed transaction staged an Abort cancellation
marker, the poller remembers the exact attempt even when invalidation
prevents publication. Its cached STOPPED and idle updates cannot give
that attempt orphan completion credit after a rejected or unsent Abort.
This in-memory evidence does not survive poller teardown, authorize a
requeue, or block explicit terminal results or a replacement attempt.
An offline poll cannot prove completion. If PrusaLink reports `STOPPED`
while offline, the poller retains the latest such poll's start time. Cached
`STOPPED` and subsequent idle readings cannot credit work already claimed
then. Idle readings do not advance that time or block a later claim.
An online `PRINTING` restores the active baseline. A fresh online `FINISHED`
can still settle an aged print through orphan recovery after an offline gap.
Without an Abort marker, a lost online failure write can be recovered as
`Failed` from the raw terminal state retained after observed print activity
(#4140). A later READY/IDLE does not turn that stop into a completed copy.
The PrusaLink cache carries activity and failure only across the same
endpoint and row revision, including the poller's own metadata update.
The orphan sweep rechecks that source under the printer lock. A raw
`STOPPED` without attributable activity cannot itself credit a copy.
An operator edit, even a rename, breaks that chain. If a stop was
retained, or an active print lost its next observation during the edit,
the cache keeps the original endpoint, observation time and known file
name only to prevent a later READY/IDLE from crediting that print.
This guard cannot fail a job or release a lease. It applies to dispatches
and external prints already active at that time, not a later claim or a
known different file. Repointing the same printer row from A to B and
editing B cannot replace A's guard. For work without an endpoint pin,
the first interruption that fits the start time and file rules out
other endpoints in both poll callbacks and orphan recovery. B cannot
complete or fail A's external print, even with the same file name.
The completion service checks the shared cache even for filename-only
callbacks from another backend, including before its first cache update.
A named BUSY for another file can establish new activity while the
previous stop remains cached. An edit before or after the next STOPPED
preserves each applicable observation with its own file and original
time. Editing the row alone does not refresh a guard's time.
A fresh raw active state or FINISHED/COMPLETE on A clears A's idle veto;
BUSY, offline and idle polls do not. If B also has an outstanding guard,
the cache remembers the earlier source boundary so B cannot block A's
recovery or take over its print. Resolved boundaries are discarded when
no later guards need them. Even a change of address for the same device
can require restoring the original endpoint or operator resolution.
A cold cache with no such evidence retains
the existing idle recovery behavior.
Both callbacks and orphan recovery use the original poll start, not the
later publication or retry time, to exclude a replacement claim. They
also check the current owner and print identity when comparable.
Cache evidence alone never authorizes a requeue.
A committed receipt cannot replay. If a broadcast
is invalidated in flight, the next current status
is sent even if it matches the last confirmed frame.
After provider and filament I/O, terminal writers check the
original job and attempt against fresh ownership before releasing a lease.
Cancellation fallback checks for another live Abort in the same transaction,
transferring the observation instead of failing that peer's print.
Filament measurements and spool lookups precede this check. Only the
terminal writer that saved the transition sends the best-effort Spoolman
debit, after commit. A crash after commit can leave a debit unapplied.
Completion allocates the outbox sequence before auto-tagging can save
the job, matching the lock order used by Pause and Resume.

Registration, terminal fallback and the final history-import check serialize
on the printer row, not a farm-wide sequence lock for a history batch.
The import transaction holds that lock through the skipped-ID recheck
and watermark write, including pages with no new rows.
SQLite still serializes writers. The outbox indexes observations by attempt
and event type. A committed Abort stores the printer, endpoint fingerprint,
provider ID and print start in job state history, separately from expiring
receipts and audits. An exclusion does not follow the printer row to a new
backend. A printer edit during import discards the page and its watermark,
even if reverted before commit. Where only the claim and Abort times are known,
they bound the start in UTC seconds. A seeded Unix epoch means unknown,
not an exact start; both new markers and migration backfills cover
the interval through Abort. A skewed earlier provider timestamp
is not proof. An absent or nonpositive start cannot establish a separate run of the same
UID. While Abort is pending, both initial import and the locked write
check defer a startless report or a start at or after the claim rather
than overwrite an older print with that UID. A positive start before
the claim can still update the older print. A known applied exclusion
with a valid start counts toward the
history watermark even on an otherwise empty page. Pending exclusions,
including unresolved manual reviews, and
concurrently released import keys keep the page eligible for another
sync. The shared watermark can stall until manual review is resolved.
If history already linked an active job whose Start returned no UID, both
guards protect that link against duplicate repair. A committed Abort retires
the linked occurrence without treating the link or a synthetic tracking key
as a provider lookup ID. Without a UID the queued job is not linked by
filename and queue time.
Publishing a receipt alone does not
exclude genuine completed or failed history. The aborted print releases
its external import key so a later run, including an OctoPrint filename
reuse, can be imported without changing the queued job.
OctoPrint can report the same filename for multiple runs. Both import
checks consider the provider ID and the local `providerId@startSecond`
key, even if the earlier row using the bare name was removed. A distinct
positive start can distinguish an older OctoPrint run; an unknown start
cannot. For a missing or nonpositive start, both checks compare the
incoming name against the qualified link using its stored start second.
This protects only that name, not neighboring rows or a later dated run.
The qualified key is never decoded into a provider lookup ID.
An uncertain control on a seeded row with only that key still needs
independent evidence or operator review.

#### History after redispatch

Retirement clears both import fields for a native job so a later dispatch
can link to its own history. While that dispatch owns the printer, the
importer checks its accepted provider ID and claim time before relinking,
including when repairing duplicates. If Start returned no provider ID,
only an active report can link by filename and time. Matching reports
before acceptance and terminal reports before that first link keep the
page eligible for another sync instead of creating a second job.
Only printing or paused reports during Start can supply active import
evidence. Ready and standby reports neither supply nor invalidate it.
The hidden observation is not a command or a Start UID.
If Start returns no UID and Abort succeeds before linking, only a
single unambiguous observation from that attempt and endpoint, within
the claim-to-Abort interval, can retire the exact import occurrence.
A completed report deferred before the first link is recorded separately.
The importer reads the owner and saves the bounded completion evidence
under the same printer lock before staging job changes or advancing the
watermark. It does not hold that lock while fetching printer history.
If a callback credits the copy before the page write, another host can
already see the retired occurrence and will not seed it as another job.
After a genuine completion callback, a single matching report can identify
the credited copy by printer, endpoint, key and start second, even when
the uploaded filename was shortened. Completion allows up to two seconds
of forward clock skew; Abort does not. The retired key is not a writable
external link. Replaying that page after requeue or final credit cannot
count the copy again. A native final copy linked while active also releases
its writable link when credited. If the callback commits before the importer
can save a deferred report, the importer can attach the exact occurrence
only to that attempt's confirmed completion transition on the same endpoint.
The transition immediately protects the credited final job from being
relinked to another same-name print. It does not itself exclude a history
row, and adding the report does not change the job, its credit or the
current lease.

If Start returned a provider UID but the callback won before any
observation, the credit stores that UID without start bounds. This
alone excludes nothing. While the accepted attempt is retained, the
locked import can fill both bounds with one exact provider second.
The UID, printer, endpoint and confirmed credit must match uniquely.
The start must be between claim and completion (including the two-second
skew allowance) and before the current claim or any later retained
accepted claim. This includes ad-hoc starts without a queue job, even
after reconciliation releases the lease. Ambiguous matches and later
reuse stay separate; the importer never grants completion credit.
The locked check includes completed reports skipped by start-time
deduplication, even if the callback releases the observed attempt
during the page's retirement lookup. A uniquely matching printing or
paused report after credit is ignored for that page only, so it cannot create a phantom
occupant. Only a completed report can set the stored start bounds.

Without a Start UID, active link or qualified observation before the
callback, a delayed provider start remains a separate history row, even
if it is only two seconds after the claim. A fetched page alone is not
an observation of the owner. A filename plus the server's claim time
cannot distinguish the credited copy from another run of the same file.
This can increase completed-job statistics but never adds copy credit
or restores a writable link to the completed job.

Initial and incremental seeding do not create a new native link from a
Moonraker, OctoPrint, or PrusaLink terminal report with a different start
second, even when the filename identifies a single candidate in the
comparison window. This does not change active tracking or refreshes of
existing links. An exact second remains a legacy matching guard, not a
provider-issued occurrence ID.

Duplicate repair cannot reassign an already linked
job within a page. A later print can reuse its ID.
A positive provider start before the
claim's UTC second is treated as an
earlier occurrence, even if the printer clock runs slow. Even with the exact
ID, history import leaves terminal settlement to the completion path so
copy credit and lease release stay atomic. External jobs retain their source printer.
If another waiting job now occupies the old queue position, Abort,
disconnected recovery and intermediate completion with history evidence reserve
a free position in the same transaction without moving the waiting job.
The `PreserveAbortedPrintIdentity` migration backfills older transitions
when the matching attempt, terminal timestamp and success audit remain.
`ScopeAbortedHistoryToEndpoint` copies the matching claim fingerprint.
For older claims without one, a matching configuration at upgrade protects
only that printer row revision. For outstanding durable controls without a
fingerprint, the migration pins the active printer/job/attempt owner unless
its backend phase is terminal. A dispatch acceptance timestamp does not
end the physical print. A durable Abort requires matching configuration
and the pinned upgrade or legacy claim revision, even without a provider
ID. A fresh direct action cannot renew a queued command's revision.
The sender checks the resolved printer against preflight before delivery.
A changed or unverifiable revision prevents a pending send; after
possible delivery it requires manual review instead of replay. With a
known ID, settlement copies the revision to the history exclusion.
Any printer row save can retire a legacy revision pin. A successfully
settled queued Pause or Resume with a still-valid pin captures the endpoint
fingerprint, so subsequent firmware refreshes do not block completion.
Clearing an unsent command does not let a replacement printer's callbacks,
cached status or history close the retained job. While that owner is
disconnected, its linked key can stall the watermark until operator recovery.
A fresh direct Abort can settle exact history against its own verified
endpoint without reviving the older queued send.
Endpoint changes before upgrade cannot be reconstructed from a legacy
claim without a fingerprint.

Pending, processing and manual-review Aborts protect the active owner
during both history reads and the final import write. Online `error`
permits an exact history lookup but does not prove cancellation. After a
lost response, only matching cancellation history requeues the job.
Exact failure or completion instead rejects the durable Abort and records
the actual outcome in one transaction. An intermediate copy completed
through this check retires that occurrence for import without recording
an Abort. It earns one copy credit, and a later distinct run is eligible
for import. A filename-based history ID without a matching seeded print
start cannot settle a lost response; unresolved queued delivery needs
manual review, not another send. Retrying after a failed write rechecks
the evidence without sending another command.
`RetainAppliedAbortForBedClearance` seeds the dispatch state's clearance
cutoff from each printer's latest recorded Abort, independently of job
retention. It retires unversioned pre-clear and Ready permissions on
those printers without resetting pending or dismissed prompts.
New intermediate-copy completions also advance the cutoff.
Already-pruned evidence and prior copy boundaries are not reconstructed.

Provider history UIDs and provider file identities are stored separately; file
paths are matched through current state or history lists and are never sent to
UID-only history endpoints.

Outbox sequence allocation and event insertion share one database transaction,
so the change-feed cursor cannot advance past a sequence whose event has not
committed. Printer subscribers receive only a redacted state-change hint; full
job, attempt, project, revision, and failure details are delivered only to
authorized job or project subscriptions. Service-boundary authorization checks
both source G-code and destination printer groups.

Timed schedules authorize the initiating actor against the job, printer, and
calibration project when created and again when executed. Due schedules use the
same deterministic `Urgent > High > Normal > Low`, scheduled time, queue
position, queued time, and ID ordering as the queue. Concurrent external-print
observers use a nullable unique active-printer key, so only one transaction can
create the active external job.

Schedule requests use an offset-free `scheduledLocalTime` paired with
`timeZone`. Recurrence preserves wall time across daylight-saving changes;
invalid or ambiguous initial times are rejected. Legacy schedules are never
assigned a trusted system actor. Missing or revoked provenance disables the
schedule for operator reauthorization before dispatch, and list/detail/history
reads are scoped by job, printer, and calibration-project access.

Only an `Accepted` dispatch consumes a scheduled occurrence. `Rejected` and
`FailedBeforeStart` remain due and retryable, while `Unknown` stores the exact
dispatch attempt and blocks duplicate starts until reconciliation. Accepted
recurring standard schedules create a fresh dispatchable `PrintJob`; recurring
calibration schedules fail closed because reviewed calibration provenance is
immutable. The scheduling table and calendar render `scheduledLocalTime` in the
reviewed schedule zone, and expose occurrence/attempt execution history.

Printer file list/download require queue-read plus printer-view access. Delete
requires queue-write plus printer-submit access and a durable physical barrier;
known rejection releases the barrier, while cancellation or an indeterminate
backend response retains it for reconciliation. Delete audit events use the
typed `printer.file_delete` operation and never persist or return backend
exception text.

---

### Recurring idle-window queue observations

Maintenance shift-plan compilation reads fresh immutable job facts for all
candidate printers in sequential batches of at most 500 distinct printer IDs.
The SQL projection includes only printer-occupying states from the shared
occupancy policy, plus `Queued` and `Assigned`; it does not materialize tracked
job entities, G-code navigations, or terminal history. Generic queue-history
queries are unchanged.

Batching does not relax maintenance eligibility. Occupying jobs exclude their
printer; queued/assigned jobs close its window immediately, even without an
ETA. Ready/preconfirmed gates, scorer ordering and failures, operator-recovery
exclusions, and original-input watermarks retain their existing semantics.
Batch failures propagate before any windows are returned, so the compiler
does not receive authoritative absence evidence from a failed maintenance
source. With no applicable alerts, that source still skips idle evaluation.

## Components Overview

### 1. JobQueueController (`/api/job-queue`)

**Purpose:** Basic queue operations and printer management
**Status:** ✅ **ACTIVE & USED**
**Used By:** PrinterDashboard (simple queue view)

#### Endpoints

| Method | Endpoint | Purpose |
|--------|----------|---------|
| GET | `/` | Get all queued jobs (lightweight) |
| POST | `/` | Queue a new print job |
| POST | `/{id}/rerun` | Rerun with the original job's `If-Match` precondition |
| POST | `/{id}/rerun-from-history` | Queue one verified copy using the History selection |
| GET | `/{id}` | Get single job details |
| PUT | `/{id}` | Update job (status/priority/printer assignment) |
| PUT | `/jobs/{id}/position` | Move a queued job before or after a neighbor in the same queue |
| DELETE | `/{id}` | Remove job from queue |

#### History rerun

Send the selected terminal entry's `rerunIdentity`, a client-generated UUID and the
confirming account's user ID as the JSON body of
`POST /api/job-queue/{id}/rerun-from-history`, for example
`{"fileVersion":"<opaque file selection>","printerVersion":"<opaque printer selection>","intentId":"1ad6970d-0370-4b6a-9b41-4f7097199cd2","actorId":"6f1c1f4e-3a52-4c1e-9a43-0d6c3bb0e8a1"}`.
Persist the intent and original selection until the outcome is known. A retry
with the same actor, source job, intent and selection returns the existing copy
with `replayedExistingCopy: true`; the web client then tells the operator that no
new copy was added, so an intent that could not be cleared never passes silently
for a new rerun.
Each intent has exactly one outcome: a `400` or `412` is recorded under the intent,
so a retry replays it and an earlier attempt still in flight cannot queue a copy
afterwards. Clear the intent only after `200`, `400` or `412`; any other result may
still have queued a copy. If the copy was removed or the operator can no longer
access it, replay returns `400` without the copy's details instead of re-creating
it. Reusing an intent with different selection data also returns `400`.
A separate confirmation uses a new UUID. If `actorId` does not match the
authenticated account (for example, after another tab switched accounts), the server
returns `409` before doing any work and records nothing; the confirming operator can
finish the same intent later. The web client stores unresolved confirmations in
IndexedDB so a reload or another tab can resend the same intent, and refuses to send
if that storage is unavailable. A settled intent is kept and marked rather than
deleted. Each tab keeps its IndexedDB connection open so a confirmation creates its
readwrite transaction as it starts; IndexedDB runs those transactions in creation order
across tabs, so a confirmation that started before the answer reuses the intent, however
long it waited, and a later one creates a new intent. Neither clocks nor counters are
involved. If the connection is still opening, the order is unknown: a settled intent is
then resent, the server replays it as `replayedExistingCopy`, and the next confirmation
is new. History's compact receipts are
retained independently of the seven-day generic response cache.
These values bind the selection to the job, not to its editable notes or harvest
state. They are not credentials or a client-supplied checksum. The printer
selection uses ASP.NET Core Data Protection so History does not expose a
guessable digest of the destination. Verification and both dispatch paths use
the same library resolver for virtual folders and contained absolute directories
from chunked uploads.

The server requires `queue:write` and submit access to the job, file and assigned
printer. It rejects calibration jobs and artifacts. It verifies the stored bytes
against the original job's `GcodeContentSha256` and rechecks the selection.
History reserves a position and inserts the copy and receipt, then reopens
and hashes the file, keeping the verified handle through commit. PostgreSQL
and SQL Server leave the printer and outbox sequence free during verification
so a direct Abort can register before sending. SQLite allows only one writer
from transaction start; it cannot offer the same concurrency.

Abort and completion may need a queue position while holding the printer.
To avoid a cycle, History requests the server printer update lock with
`NOWAIT` after hashing, before taking the sequence. On refusal it rolls back
the entire write, waits 100 ms without locks, and retries once from the
same intent lookup, repeating verification for a new write. After a second
refusal it rolls back, checks once more for a settled receipt, and otherwise
returns `409` without consuming the intent. Only the History write retries,
never a printer command. An automatic bed-clear confirmation that writes
the enabled-state fence also locks the printer before taking the shared
outbox sequence. Like accepted controls, History acquires the sequence before
accessing printer dispatch state. The copy, receipt, event and any dispatch
revision advance commit together under read-committed isolation. Serializable range
locks from the queue-position scan would deadlock with an accepted control on SQL
Server; the receipt's unique key, not isolation, gives each intent one outcome. After
taking the sequence, History also locks the source job and its file until
commit and rechecks the selection, so a job or printer edit committed after the earlier
check returns `412` and a file change returns `400`. A retry of a settled intent is
answered from its receipt before source access is checked, so revoking access to the
History job cannot leave the intent unresolved; the copy itself must still be accessible. The library and database are not one atomic store.
Dispatch still checks the pinned digest and byte count to catch later replacements.
Success returns `200` with the queued copy.
An unverifiable file or a missing, unassigned or out-of-service printer returns
`400` without a stale-selection prompt. An unresolved actor returns `403`; a
missing job or inaccessible resource returns `404`. A changed in-service printer or
a job that is no longer terminal returns `412` and requires fresh review. If a
transaction conflict aborts the write and a concurrent result is not yet available,
the server returns `409`; retry with the same intent. Unexpected server failures
return `500`.

#### Authoritative Job Read

`GET /api/job-queue/{id}` returns the persisted job identity and lineage through
`JobQueuePrintJobDto`. Calibration jobs include `jobKind`,
`calibrationProjectId`, `calibrationAttemptId`,
`calibrationOrchestrationId`, `pinnedPrinterConfigRevision`,
`assignedPrinterId`, and `status`.

The same representation exposes both concurrency domains:

- `rowVersion` and `revision` identify the job; the opaque row version is also
  returned in `ETag`.
- `dispatchStateRowVersion` and `dispatchStateRevision` identify the assigned
  printer's dispatch state; the opaque row version is also returned in
  `X-Dispatch-State-ETag`.

For filament-calibration jobs, `bedClearState` is always explicit and
server-derived from the exact persisted command and dispatch fences:

| State | Meaning |
|-------|---------|
| `None` | No bed-clear command exists for this job. |
| `Acknowledged` | The pending command still matches the job, assigned printer, urgent-first queue head, job and queue revisions, printer configuration revision, and unexpired acknowledgement. |
| `Consumed` | The command was claimed by dispatch or reached an accepted/unknown backend outcome requiring that exact attempt to complete or reconcile. |
| `Invalidated` | The command is terminal or any exact-job fence no longer matches, including expiry, reorder, cancellation, reassignment, or configuration drift. |

When a command exists, `bedClearCommandId`, `bedClearExpiresAtUtc`, and
`bedClearIdempotencyKeySha256` identify it without exposing the raw key. The
hash is lower-case SHA-256 over the exact case-sensitive UTF-8 idempotency key,
allowing a client to correlate lost-response recovery with its operation ID.
Accepted and replayed acknowledgement responses return the same command ID and
key hash. Replaying the exact key is safe; a different key is rejected while
that exact command remains pending. Actor identity, raw idempotency keys,
backend details, and failure
text are never exposed. `bedClearState` is null only for standard or legacy
non-calibration jobs. Clients must treat a missing or null state on a
calibration job as unavailable, not as `None`; the acknowledgement POST
revalidates every fence authoritatively.

**Use Case:** "Show active jobs on the Printer Dashboard"

---

### 2. JobQueueAnalyticsController (`/api/job-queue-analytics`)

**Purpose:** Rich dashboard analytics, history, and advanced job management
**Status:** ✅ **ACTIVE & USED**
**Used By:** PrintQueueDashboard (advanced queue analytics)
**Previously Known As:** `PrintQueueController`

#### Endpoints

**Query Endpoints (Read-Only Analytics)**

| Method | Endpoint | Purpose |
|--------|----------|---------|
| GET | `/` | All queued jobs with metadata + filtering (status, model, material) |
| GET | `/printer/{printerId}` | Jobs for specific printer with full details |
| GET | `/stats` | Overall queue statistics (pending, printing, completed counts) |
| GET | `/stats/models` | Stats grouped by printer model |
| GET | `/history` | Jobs the caller can view, with visibility applied before pagination and statistics. `rerunIdentity` identifies the reviewed file and printer for terminal jobs (Completed, Failed, Cancelled), `null` otherwise. |
| GET | `/jobs/{jobId}` | Full job details with metadata, notes, tags |
| GET | `/timeline` | Timeline events for visualization |
| GET | `/jobs/{jobId}/state-history` | Complete state transition history |
| GET | `/duration-analytics` | Estimated vs actual time analysis |

**Command Endpoints (Write Operations)**

| Method | Endpoint | Purpose |
|--------|----------|---------|
| POST | `/` | Rejected; create through primary `/api/job-queue` |
| PUT | `/jobs/{jobId}/priority` | Update queue priority |
| POST | `/jobs/{jobId}/pause` | Pause printing job |
| POST | `/jobs/{jobId}/resume` | Resume paused job |
| DELETE | `/jobs/{jobId}` | Cancel job |
| POST | `/jobs/{jobId}/rerun` | Rerun completed job |
| PUT | `/jobs/{jobId}` | Update details (notes, material, nozzle) |
| PUT | `/jobs/{jobId}/notes` | Update job notes only |
| POST | `/bulk/cancel` | Cancel multiple jobs |
| POST | `/history/seed` | Load historical jobs from printers |

#### Data Models

```csharp
// Rich job view with file metadata
public record QueuedPrintJobWithFileMetaDto(
    string Id,
    string GcodeFileName,
    QueueGcodeFileMetaDto FileMetadata,
    QueuePrinterMetaDto? PrinterMetadata,
    string Status,
    int Priority,
    string? Notes,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt
);

// Statistics
public record QueueStatsDto(
    int TotalQueued,
    int CurrentlyPrinting,
    int Completed,
    int Failed,
    TimeSpan AverageQueueWaitTime,
    TimeSpan AveragePrintDuration
);

// Duration analytics
public record DurationAnalyticsDto(
    int TotalJobs,
    TimeSpan AverageEstimatedDuration,
    TimeSpan AverageActualDuration,
    double AccuracyPercentage,
    Dictionary<string, MaterialStats> ByMaterial
);
```

**Use Case:** "Show queue analytics, historical trends, and allow advanced job management"

#### Printer compatibility summary

`GET /` and `GET /jobs/{jobId}` add an optional `compatibility` object to each
unassigned `Queued` job (issue #3280). It is `null` for assigned or non-queued jobs.
Counts come from the same `DispatchScorer` evaluation that dispatch uses, not a heuristic:

| Field | Meaning |
|-------|---------|
| `evaluatedPrinterCount` | Enabled printers the dispatcher scored |
| `compatiblePrinterCount` | Printers passing every hard constraint except transient availability |
| `readyPrinterCount` | Printers auto-dispatch would accept now: not eliminated and at or above `MinimumScoreThreshold` |
| `basis` | Evaluated constraints: material, nozzle diameter, enclosure, hardened nozzle, printer group, `buildVolumeEnforced` |
| `excludedBy` | Per-constraint elimination counts, e.g. `MaterialMatch` |

`readyPrinterCount` is a point-in-time hint, not a dispatch guarantee. Build volume is a soft
score today, so `buildVolumeEnforced` is always `false`.

Counts reflect the dispatcher's farm-wide scope, so a group-restricted caller can infer the
number of enabled printers outside their groups. No printer IDs or names are returned. If the
summary cannot be computed, the endpoints still return `200` with `compatibility: null`.

---

### 3. PrintJobQueueController (`/api/print-job-queue`)

**Purpose:** Unknown (appears to be experimental or legacy)
**Status:** 🔴 **DEAD CODE - NOT REGISTERED**
**Used By:** `QueueGcodeModal.tsx` (only component using `printJobQueueService`)

#### Endpoints

| Method | Endpoint | Purpose |
|--------|----------|---------|
| GET | `/` | Get all jobs |
| POST | `/` | Enqueue job |
| GET | `/{id}` | Get job by ID |
| DELETE | `/{id}` | Delete job |

#### Issues

❌ **Not Registered in Dependency Injection**
- `IPrintJobQueueService` not in `Program.cs`
- Even if called, would fail at runtime with "No service registered"

❌ **Only One Component References It**
- `src/Web/ReactApp/src/features/gcode/components/QueueGcodeModal.tsx` uses `printJobQueueService`
- This component is for "quick queue" of G-code files
- Could easily use `apiClient.enqueueJob()` instead

❌ **Duplicates JobQueueController**
- Same 4 basic operations: GET all, POST, GET one, DELETE
- Different implementation for no clear reason

❌ **Suggests Incomplete Refactoring**
- Named "(New)" in Tags attribute - appears to be work-in-progress
- Service implementation exists but was never integrated

---

### 4. JobSchedulingController (`/api/jobscheduling`)

**Purpose:** Schedule jobs for deferred/future execution with recurrence support
**Status:** ✅ **ACTIVE & USED**
**Used By:** Schedule features, recurring print jobs

#### Endpoints

| Method | Endpoint | Purpose |
|--------|----------|---------|
| POST | `/{jobId}/schedule` | Schedule job for specific date/time |
| PUT | `/{jobId}/reschedule` | Change scheduled time |
| DELETE | `/{jobId}/schedule` | Cancel scheduling |
| POST | `/{jobId}/pause` | Pause scheduler |
| POST | `/{jobId}/resume` | Resume scheduler |
| GET | `/{jobId}` | Get scheduling info |
| GET | `/scheduled` | List all scheduled jobs |
| GET | `/{jobId}/executions` | Execution history |
| GET | `/timezones` | Available timezones |

#### Data Models

```csharp
public record ScheduledJobDto(
    Guid Id,
    DateTime ScheduledStartTime,
    string TimeZone,
    string? RecurrencePattern,
    DateTime? RecurrenceEndDate,
    int TimesExecuted,
    DateTime? LastExecutedAt,
    DateTime? NextExecutionTime
);
```

**Use Case:** "Schedule a print to run at 2 AM nightly"

---

## Data Flow

### Scenario 1: Immediate Print (JobQueueController)

```
User selects G-code file
    ↓
QueueGcodeModal.tsx calls printJobQueueService.enqueue()
    ↓
❌ FAILS: Service endpoint not registered (prints to `/api/print-job-queue`)
    ↓
Workaround: Should call apiClient.enqueueJob() instead
    ↓
POST /api/job-queue-analytics
    ↓
JobQueueAnalyticsController.EnqueueJobAsync()
    ↓
IPrintQueueService.EnqueueJobAsync()
    ↓
Database: INSERT INTO Jobs (...)
    ↓
PrinterDashboard receives update via SignalR
    ↓
Job displays in "Active Jobs" widget
```

### Scenario 2: Scheduled Print (JobSchedulingController)

```
User selects G-code and schedule time
    ↓
POST /api/jobscheduling/{jobId}/schedule
    ↓
JobSchedulingController.ScheduleJobAsync()
    ↓
JobSchedulingService stores schedule
    ↓
Background job waits until scheduled time
    ↓
At scheduled time → automatically call /api/job-queue-analytics
    ↓
Job enters queue and proceeds as Scenario 1
```

### Scenario 3: Analytics Query (JobQueueAnalyticsController)

```
User views PrintQueueDashboard
    ↓
Component calls apiClient.getAnalyticsQueueStats()
    ↓
GET /api/job-queue-analytics/stats
    ↓
JobQueueAnalyticsController.GetQueueStatsAsync()
    ↓
IPrintQueueService.GetQueueStatsAsync()
    ↓
Database: SELECT COUNT(*) FROM Jobs WHERE Status = ...
    ↓
Returns { TotalQueued: 5, Printing: 2, Completed: 145, ... }
    ↓
Dashboard displays statistics chart
```

---

## Current Implementation Analysis

### Architecture Audit Results

#### Positive Findings ✅

1. **Clear separation of concerns**
   - `/job-queue` = operational
   - `/job-queue-analytics` = insights + advanced management
   - `/jobscheduling` = deferred execution

2. **Rich data models**
   - Analytics DTOs include metadata, file info, printer info
   - Support complex filtering and aggregation

3. **Good API design**
   - RESTful endpoints
   - Proper HTTP status codes
   - Pagination support

#### Negative Findings ❌

1. **Dead Code Burden**
   - `PrintJobQueueController` + `IPrintJobQueueService` add ~150 lines of unused code
   - Creates confusion about which endpoint to use
   - Increases surface area for bugs and maintenance

2. **Unclear Frontend Strategy**
   - `printJobQueueService.ts` file exists but isn't properly integrated
   - `QueueGcodeModal.tsx` imports from it but endpoint isn't registered
   - Forces workaround of calling unregistered service

3. **Mixed Responsibilities**
   - `JobQueueAnalyticsController` does both reads (analytics) AND writes (enqueue, pause, cancel)
   - This is actually fine, but naming is misleading

4. **Semantic Confusion**
   - Three different "queue" endpoints: `/job-queue`, `/job-queue-analytics`, `/print-job-queue`
   - Users must know which to call for different operations

5. **No Controller Documentation**
   - No comments explaining architectural rationale
   - No decision log about why three queue endpoints exist

### Code Quality Metrics

| Metric | Value | Assessment |
|--------|-------|-----------|
| Controllers | 4 total queue-related | ⚠️ Should be 2-3 |
| Duplicate endpoints | 4 (CRUD overlap) | ❌ Bad |
| Dead code lines | ~150 | ❌ Technical debt |
| Service registration compliance | 75% | ⚠️ Missing 1/4 |
| Test coverage for queue | ~60% | ⚠️ Needs improvement |
| API endpoint stability | High | ✅ Good |

---

## Issues & Findings

### Issue #1: PrintJobQueueController is Dead Code

**Severity:** Medium
**Impact:** Maintenance burden, confusion, wasted developer time

**Evidence:**
- `IPrintJobQueueService` not registered in `Program.cs`
- No tests for the controller
- Only `QueueGcodeModal.tsx` imports the frontend service
- If called, endpoint returns 503 Service Unavailable

**Cost of Inaction:**
- Future developers might waste time trying to debug or integrate it
- Code reviews include unnecessary lines to maintain
- Increases perceived complexity of the queue system

---

### Issue #2: Frontend Service Disconnect

**Severity:** Medium
**Impact:** Frontend can't use the "new" PrintJobQueueController

**Evidence:**
- `printJobQueueService.ts` exists and is properly implemented
- But `IPrintJobQueueService` isn't registered on backend
- `QueueGcodeModal.tsx` imports the service but it would fail at runtime
- No error handling for this scenario

**Current Workaround:**
- Service endpoints are never actually called (mystery why it works)
- OR they're failing silently somewhere in error handling

---

### Issue #3: API Naming Ambiguity

**Severity:** Low
**Impact:** Developer confusion, slow API integration, wrong endpoint selection

**Current Confusion:**
```
New developers see three endpoints:
- /api/job-queue
- /api/job-queue-analytics
- /api/print-job-queue

Which should I use?
- For basic queue? All three look relevant!
- For analytics? Only job-queue-analytics
- For scheduling? Completely different endpoint

No clear guidance exists.
```

---

### Issue #4: No Documentation

**Severity:** Medium
**Impact:** Architectural knowledge only in developers' heads

**Current State:**
- No comments in controllers explaining the role of each
- No API documentation on the queue architecture
- No decision log about design choices
- New team members must reverse-engineer the system

---

## Recommendations

### Recommendation #1: Delete PrintJobQueueController (HIGH PRIORITY)

**Action:** Remove dead code and consolidate onto JobQueueController

**Why:**
- Not registered in DI
- Only one component tries to use it
- Duplicates JobQueueController functionality
- Creates maintenance burden

**Implementation:**
1. Delete `/src/api/Controllers/PrintJobQueueController.cs`
2. Delete `/src/api/Services/PrintJobQueue/` directory
3. Delete `/src/Web/ReactApp/src/services/printJobQueueService.ts`
4. Update `QueueGcodeModal.tsx` to use `apiClient.enqueueJob()` instead
5. Verify in tests that QueueGcodeModal still works
6. Update `Program.cs` to remove any references (if any)

**Effort:** 30 minutes
**Risk:** LOW (only QueueGcodeModal affected, easily testable)
**Benefit:** Reduced codebase complexity, clearer queue API

---

### Recommendation #2: Consolidate Queue Endpoints (MEDIUM PRIORITY)

**Action:** Merge `/api/job-queue` and `/api/job-queue-analytics` into single coherent API

**Why:**
- Same domain (print jobs)
- Artificial split creates confusion
- Users must know which endpoint to call
- Real-world systems use single `/api/jobs` with query parameters

**Options:**

**Option A: Keep Both (Current Approach - Document It)**
```
/api/job-queue                    # Lightweight: basic CRUD
/api/job-queue-analytics          # Rich: analytics + advanced operations
```
Pros: Separation of concerns
Cons: Confusion about which to use

**Option B: Single Unified Endpoint (Recommended)**
```
/api/jobs                         # All operations
├─ GET /                          # Query with optional params
├─ POST /                         # Enqueue
├─ GET /{id}                      # Details
├─ PUT /{id}                      # Update
├─ DELETE /{id}                   # Cancel
├─ GET /{id}/history             # State history
├─ GET /stats                     # Statistics
├─ GET /timeline                  # Timeline events
└─ ... (other operations)
```
Pros: Single source of truth, clear semantics
Cons: One controller gets large (manageable with regions)

**Effort:** 4-6 hours
**Risk:** MEDIUM (API contract change, need frontend updates)
**Benefit:** Simpler architecture, less confusion, easier to document

---

### Recommendation #3: Separate Query & Command Operations (BEST PRACTICE)

**Action:** Use CQRS pattern for better performance and scalability

**Why:**
- Queries (analytics, stats, history) are read-heavy
- Commands (enqueue, pause, cancel) need transaction safety
- Can optimize database queries vs writes separately
- Easier to scale reads independently from writes

**Architecture:**

```
/api/jobs/commands                # Write operations
├─ POST /                         # Enqueue
├─ PATCH /{id}/pause             # Pause
├─ PATCH /{id}/resume            # Resume
├─ DELETE /{id}                  # Cancel
├─ POST /{id}/rerun              # Rerun
└─ POST /bulk/cancel             # Bulk

/api/jobs/queries                 # Read operations
├─ GET /                          # List with filtering
├─ GET /{id}                      # Details
├─ GET /stats                     # Statistics
├─ GET /timeline                  # Timeline
├─ GET /{id}/history             # State history
└─ GET /analytics/duration       # Analytics
```

**Benefits:**
- Clear intent: client knows operation type
- Can cache query endpoints
- Can implement read replicas for analytics
- Easier to monitor and debug
- Better for API versioning

**Effort:** 6-8 hours
**Risk:** MEDIUM (significant API restructuring)
**Benefit:** Production-grade architecture, better scalability

---

### Recommendation #4: Implement Caching Layer (PERFORMANCE)

**Action:** Add caching for analytics queries and stats

**Why:**
- Stats queries are expensive (COUNT, GROUP BY, JOIN operations)
- Same stats queried repeatedly every few seconds
- Analytics data is non-critical (can be seconds stale)

**Approach:**

```csharp
// Cache stats for 30 seconds
[HttpGet("stats")]
[OutputCache(Duration = 30)]
public async Task<IActionResult> GetQueueStatsAsync()
{
    var stats = await _service.GetQueueStatsAsync();
    return Ok(stats);
}

// Cache timeline for 60 seconds
[HttpGet("timeline")]
[OutputCache(Duration = 60)]
public async Task<IActionResult> GetTimelineAsync(...)
{
    var timeline = await _service.GetTimelineAsync(...);
    return Ok(timeline);
}

// Don't cache real-time operations
[HttpPost]
[InvalidateCache] // Custom attribute to clear cache on mutation
public async Task<IActionResult> EnqueueJobAsync(...)
{
    var job = await _service.EnqueueJobAsync(...);
    return Created(...);
}
```

**Effort:** 2 hours
**Risk:** LOW (output caching is safe with proper tags)
**Benefit:** 10-50x faster analytics queries, reduced database load

---

### Recommendation #5: Optimize Database Queries (SCALABILITY)

**Action:** Add strategic indexes and optimize N+1 queries

**Current Issues:**
- Stats queries likely doing full table scans
- Timeline queries probably joining multiple tables
- History queries not paginated efficiently

**Improvements:**

```sql
-- Add indexes for common queries
CREATE INDEX idx_jobs_status ON Jobs(Status);
CREATE INDEX idx_jobs_printer ON Jobs(AssignedPrinterId);
CREATE INDEX idx_jobs_created ON Jobs(CreatedAt DESC);
CREATE INDEX idx_jobs_status_created ON Jobs(Status, CreatedAt DESC);

-- Composite for common analytics query
CREATE INDEX idx_jobs_analytics
    ON Jobs(Status, AssignedPrinterId, CreatedAt DESC);
```

**Query Optimization:**

```csharp
// ❌ BAD: N+1 query problem
var jobs = await _context.Jobs.ToListAsync();
foreach (var job in jobs)
{
    var printer = await _context.Printers
        .FirstOrDefaultAsync(p => p.Id == job.AssignedPrinterId);
    // Executed N+1 times!
}

// ✅ GOOD: Single query with join
var jobs = await _context.Jobs
    .Include(j => j.AssignedPrinter)
    .ToListAsync();

// ✅ BETTER: Only select needed columns
var stats = await _context.Jobs
    .Where(j => j.CreatedAt > cutoffDate)
    .GroupBy(j => j.Status)
    .Select(g => new { Status = g.Key, Count = g.Count() })
    .ToListAsync();
```

**Effort:** 4 hours
**Risk:** LOW (indexes are non-breaking)
**Benefit:** 50-100x faster complex queries, reduced CPU/memory

---

### Recommendation #6: Add Comprehensive Documentation (MAINTAINABILITY)

**Action:** Create architecture documentation and API guide

**Create:**
1. **JOB_QUEUE_ARCHITECTURE.md** (this document - but finalized)
2. **JOB_QUEUE_API_GUIDE.md** (developer integration guide)
3. **JOB_QUEUE_PERFORMANCE_GUIDE.md** (optimization tips)
4. **Controller XML comments** (for OpenAPI/Swagger)

**Example Documentation Structure:**

```markdown
# Job Queue API Guide

## Which Endpoint Should I Use?

| Scenario | Endpoint | Example |
|----------|----------|---------|
| Queue a print job | POST /api/jobs/commands | `{ gcodeFileId, printerId }` |
| Get all queued jobs | GET /api/jobs/queries | Query params: `?status=Queued` |
| Get statistics | GET /api/jobs/queries/stats | Returns: `{ pending: 5, printing: 2 }` |
| Schedule future print | POST /api/jobscheduling/{id}/schedule | `{ scheduledTime, timezone }` |
```

**Effort:** 3 hours
**Risk:** NONE (documentation only)
**Benefit:** Faster onboarding, fewer API misuses

---

## Migration Plan

### Phase 1: Remove Dead Code (Week 1)

**Priority:** HIGH
**Effort:** 2-4 hours

```
1. Create feature branch: `refactor/remove-print-job-queue`
2. Delete PrintJobQueueController.cs
3. Delete Services/PrintJobQueue/ directory
4. Delete printJobQueueService.ts
5. Update QueueGcodeModal.tsx: use apiClient.enqueueJob()
6. Run tests: verify QueueGcodeModal still works
7. Code review + merge
```

**Testing Checklist:**
- [ ] QueueGcodeModal.tsx renders without errors
- [ ] "Queue File" button works in G-code browser
- [ ] Job appears in PrinterDashboard immediately
- [ ] All tests pass

---

### Phase 2: Document Current Architecture (Week 1-2)

**Priority:** MEDIUM
**Effort:** 3-4 hours

```
1. Create docs/JOB_QUEUE_API_GUIDE.md
2. Add XML comments to all queue controllers
3. Create decision log explaining why split exists
4. Document which endpoint for which scenario
5. Add to README's Architecture section
```

---

### Phase 3: Add Caching & Optimize (Week 2-3)

**Priority:** MEDIUM
**Effort:** 4-6 hours

```
1. Add [OutputCache] attributes to query endpoints
2. Implement cache invalidation on mutations
3. Add database indexes for common queries
4. Optimize N+1 query patterns
5. Benchmark before/after with artillery or k6
```

**Success Metrics:**
- [ ] Stats queries < 100ms (was: ~2000ms)
- [ ] Timeline queries < 500ms (was: ~5000ms)
- [ ] DB CPU usage reduced by 30%
- [ ] No regression in functionality

---

### Phase 4: Consolidate Endpoints (Month 2)

**Priority:** LOW (can wait)
**Effort:** 6-8 hours
**Breaking Change:** YES

```
If doing Option B (Single /api/jobs endpoint):

1. Create new unified JobController
2. Implement all operations in single controller
3. Update frontend to use new routes
4. Maintain backwards compatibility with redirects
5. Deprecate old endpoints (6 month notice)
6. Remove old endpoints after deprecation period
```

---

## Implementation Priorities

### Critical (Do First)
1. ✅ Delete PrintJobQueueController (dead code)
2. ✅ Update QueueGcodeModal.tsx to use apiClient

### Important (Do Before Production)
3. ✅ Document the queue architecture
4. ✅ Add caching to analytics queries
5. ✅ Optimize database queries

### Nice to Have (Future)
6. Consolidate endpoints
7. Implement CQRS pattern
8. Add comprehensive API documentation

---

## Conclusion

PrintFarmer's job queue system is functionally complete but needs architectural cleanup:

- **Immediate Action:** Remove PrintJobQueueController and update QueueGcodeModal (2-4 hours)
- **Short Term:** Add documentation and caching (6-8 hours)
- **Long Term:** Consider consolidating endpoints (optional, beneficial)

These changes will:
- ✅ Reduce codebase complexity
- ✅ Improve query performance by 10-50x
- ✅ Make the API easier to understand
- ✅ Reduce future maintenance burden
- ✅ Support better scalability

---

## References

- [CQRS Pattern](https://martinfowler.com/bliki/CQRS.html)
- [REST API Best Practices](https://restfulapi.net/)
- [Database Indexing Strategies](https://use-the-index-luke.com/)
- [Output Caching in ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/output)

---

**Document Version:** 1.0
**Last Updated:** January 16, 2026
**Next Review:** February 16, 2026
