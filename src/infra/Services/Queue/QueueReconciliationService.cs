using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Background reconciliation service for dispatch attempts with unknown outcomes.
/// When a process crashes between a successful claim write and the backend API call,
/// the job remains in <see cref="PrintJobStatus.Starting"/> with a
/// <see cref="QueueDispatchAttempt.RequiresReconciliation"/> flag. This service
/// periodically probes the authoritative printer backend to distinguish:
/// <list type="bullet">
///   <item><c>Accepted/Active</c>: the backend is actively printing the job → advance to Printing.</item>
///   <item><c>Absent/Rejected</c>: the backend does not know the job → clear the lease, re-queue.</item>
///   <item><c>Unknown</c>: the backend is unreachable → leave in Starting, retry later.</item>
/// </list>
/// The service never blindly retries an uncertain attempt without first confirming the
/// backend state, and never re-sends a start command without clearing the stale lease.
/// </summary>
public sealed class QueueReconciliationService(
    IServiceScopeFactory scopeFactory,
    ILogger<QueueReconciliationService> logger,
    TimeProvider? timeProvider = null,
    IOptions<BackendTimeoutSettings>? backendTimeoutSettings = null) : BackgroundService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _probeTimeout =
        (backendTimeoutSettings?.Value ?? new BackendTimeoutSettings()).StatusPollTimeout;

    /// <summary>How often to scan for attempts requiring reconciliation.</summary>
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromMinutes(2);

    /// <summary>Attempts older than this are considered stale and eligible for forced reconciliation.</summary>
    private static readonly TimeSpan StaleAttemptAge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Minimum gap between an attempt's claim and a same-name job's start before reconciliation
    /// credits that job to an attempt whose start outcome is uncertain. Dispatch file names are
    /// not unique per attempt, so a job is only attributable when it provably started after the
    /// claim. Unknown outcomes normally come from upload/start timeouts, so a genuine start lands
    /// well after claim + 30s; a genuine start inside the margin falls back to manual
    /// reconciliation (the lease is retained), which is safe. The margin also absorbs clock skew
    /// between the host that wrote the claim and the host polling the printer, telemetry rounding,
    /// and poll lag.
    /// </summary>
    internal static readonly TimeSpan UncertainStartCreditMargin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Minimum span of the uninterrupted idle-absence window that proves a start absent on a
    /// provider without history (issue #4208). Measured between the first and last qualifying
    /// observations, all taken after the start sender settled.
    /// </summary>
    internal static readonly TimeSpan IdleAbsenceMinimumWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Largest permitted gap between consecutive qualifying observations. A longer gap (missed
    /// scans, restarts, batching) is a coverage hole, so the window restarts.
    /// </summary>
    internal static readonly TimeSpan IdleAbsenceMaximumSampleGap = TimeSpan.FromMinutes(5);

    /// <summary>Minimum number of qualifying observations in the window.</summary>
    internal const int IdleAbsenceMinimumObservations = 3;

    /// <summary>Outbox command statuses that are still awaiting completion and can be finalized.</summary>
    private static readonly QueueOutboxEventStatus[] PendingOutboxStatuses =
        [QueueOutboxEventStatus.Pending, QueueOutboxEventStatus.Processing];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("[Reconciliation] Queue reconciliation service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileStaleAttemptsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Reconciliation] Error during reconciliation scan");
            }

            await Task.Delay(ReconciliationInterval, _timeProvider, stoppingToken).ConfigureAwait(false);
        }

        logger.LogInformation("[Reconciliation] Queue reconciliation service stopped");
    }

    internal async Task ReconcileStaleAttemptsAsync(CancellationToken ct)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        IDbOutboxSequenceAllocator? sequenceAllocator = scope.ServiceProvider.GetService<IDbOutboxSequenceAllocator>();

        DateTime staleCutoff = _timeProvider.GetUtcNow().UtcDateTime - StaleAttemptAge;
        bool recoveredNullAttemptCommands =
            await RecoverNullAttemptCommandsAsync(db, ct);

        // Find InProgress attempts older than the stale threshold — these are candidates
        // for authoritative backend reconciliation.
        List<QueueDispatchAttempt> staleAttempts = await db.QueueDispatchAttempts
            .Include(a => a.PrintJob)
            .Where(a =>
                a.Outcome == DispatchAttemptOutcome.InProgress &&
                a.ClaimedAtUtc < staleCutoff &&
                (a.BackendCallPhase != DispatchBackendCallPhase.BackendCall || a.BackendCallStartedAtUtc < staleCutoff) &&
                a.PrintJob != null &&
                a.PrintJob.Status == PrintJobStatus.Starting)
            .OrderBy(a => a.ClaimedAtUtc)
            .Take(20)
            .ToListAsync(ct);

        // Also reconcile attempts already marked RequiresReconciliation.
        List<QueueDispatchAttempt> flaggedAttempts = await db.QueueDispatchAttempts
            .Include(a => a.PrintJob)
            .Where(a =>
                a.Outcome == DispatchAttemptOutcome.Unknown &&
                a.RequiresReconciliation &&
                a.PrintJob != null &&
                a.PrintJob.Status == PrintJobStatus.Starting)
            .OrderBy(a => a.LastReconciledAtUtc ?? a.ClaimedAtUtc)
            .Take(20)
            .ToListAsync(ct);

        // Ad-hoc attempts (PrintJobId == null) that are stale InProgress — these pin the
        // printer lease forever if never reconciled. Reconcile through adapter identity/state.
        List<QueueDispatchAttempt> staleAdHocAttempts = await db.QueueDispatchAttempts
            .Where(a =>
                a.PrintJobId == null &&
                a.Outcome == DispatchAttemptOutcome.InProgress &&
                a.ClaimedAtUtc < staleCutoff &&
                (a.BackendCallPhase != DispatchBackendCallPhase.BackendCall || a.BackendCallStartedAtUtc < staleCutoff))
            .Take(20)
            .ToListAsync(ct);

        // Ad-hoc attempts already flagged for reconciliation.
        List<QueueDispatchAttempt> flaggedAdHocAttempts = await db.QueueDispatchAttempts
            .Where(a =>
                a.PrintJobId == null &&
                a.Outcome == DispatchAttemptOutcome.Unknown &&
                a.RequiresReconciliation)
            .OrderBy(a => a.LastReconciledAtUtc ?? a.ClaimedAtUtc)
            .ThenBy(a => a.Id)
            .Take(20)
            .ToListAsync(ct);

        // Confirmed ad-hoc starts retain their exclusive lease until the backend is no
        // longer active. This periodic scan releases them only after terminal evidence.
        List<QueueDispatchAttempt> acceptedAdHocAttempts = await db.QueueDispatchAttempts
            .Where(a =>
                a.PrintJobId == null &&
                a.Outcome == DispatchAttemptOutcome.Accepted &&
                a.UpdatedAtUtc < staleCutoff)
            .OrderBy(a => a.LastReconciledAtUtc ?? a.UpdatedAtUtc)
            .ThenBy(a => a.Id)
            .Take(20)
            .ToListAsync(ct);

        List<QueueDispatchAttempt> toReconcile = staleAttempts
            .Concat(flaggedAttempts)
            .Concat(staleAdHocAttempts)
            .Concat(flaggedAdHocAttempts)
            .Concat(acceptedAdHocAttempts)
            .GroupBy(a => a.Id)
            .Select(g => g.First())
            .ToList();

        if (toReconcile.Count == 0)
        {
            if (recoveredNullAttemptCommands)
            {
                await db.SaveChangesAsync(ct);
            }

            return;
        }

        logger.LogWarning(
            "[Reconciliation] Found {Count} dispatch attempt(s) requiring backend reconciliation",
            toReconcile.Count);

        // Try to get IPrintersService for backend queries. May be unavailable in test environments.
        IPrintersService? printersSvc = scope.ServiceProvider.GetService<IPrintersService>();

        foreach (QueueDispatchAttempt attempt in toReconcile)
        {
            await ReconcileSingleAttemptAsync(db, printersSvc, sequenceAllocator, attempt, ct);
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> RecoverNullAttemptCommandsAsync(
        AppDbContext db,
        CancellationToken ct)
    {
        List<QueueDispatchOutbox> commands = await db.QueueDispatchOutbox
            .Where(command =>
                command.EventType == BedClearAcknowledgementService.BackendStartCommandEventType &&
                command.Status == QueueOutboxEventStatus.Processing &&
                command.FailureCode == "backend_outcome_unknown" &&
                command.AttemptId == null)
            .Take(20)
            .ToListAsync(ct);
        bool changed = false;
        foreach (QueueDispatchOutbox command in commands)
        {
            if (!command.PrinterId.HasValue)
            {
                continue;
            }

            PrinterDispatchState? state = await db.PrinterDispatchStates
                .FirstOrDefaultAsync(
                    candidate => candidate.PrinterId == command.PrinterId.Value,
                    ct);
            PrintJob? job = await db.PrintJobs
                .FirstOrDefaultAsync(candidate => candidate.Id == command.AggregateId, ct);
            if (state?.ActiveJobId == command.AggregateId &&
                state.ActiveDispatchAttemptId.HasValue)
            {
                command.AttemptId = state.ActiveDispatchAttemptId;
                BedClearCommandRecord? record = await db.BedClearCommandRecords
                    .FirstOrDefaultAsync(
                        candidate => candidate.OutboxEventId == command.Id,
                        ct);
                if (record is not null)
                {
                    record.DispatchAttemptId = state.ActiveDispatchAttemptId;
                    record.UpdatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
                }

                changed = true;
                continue;
            }

            if (state is not null &&
                !state.ActiveDispatchAttemptId.HasValue &&
                !state.ActiveJobId.HasValue &&
                job?.Status is PrintJobStatus.Queued or PrintJobStatus.Assigned)
            {
                // A claim is committed before any start-capable network call. With no active
                // attempt and a still-dispatchable job, the exception occurred pre-claim and
                // this command is safe to retry.
                command.Status = QueueOutboxEventStatus.Pending;
                command.FailureCode = null;
                command.LastError = "Recovered a pre-claim command with no persisted attempt.";
                DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
                command.RetryAfterUtc = now;
                BedClearCommandRecord? record = await db.BedClearCommandRecords
                    .FirstOrDefaultAsync(
                        candidate => candidate.OutboxEventId == command.Id,
                        ct);
                if (record is not null)
                {
                    record.Status = BedClearCommandStatus.Pending;
                    record.UpdatedAtUtc = now;
                }

                changed = true;
            }
        }

        return changed;
    }

    private async Task ReconcileSingleAttemptAsync(
        AppDbContext db,
        IPrintersService? printersSvc,
        IDbOutboxSequenceAllocator? sequenceAllocator,
        QueueDispatchAttempt attempt,
        CancellationToken ct)
    {
        logger.LogWarning(
            "[Reconciliation] Reconciling attempt {AttemptId} Job={JobId} Printer={PrinterId} " +
            "BackendJobId={BackendJobId} StartPath={Path} ClaimedAt={ClaimedAt:u}",
            attempt.Id,
            attempt.PrintJobId,
            attempt.PrinterId,
            attempt.BackendJobId ?? "(none)",
            attempt.StartPathKind,
            attempt.ClaimedAtUtc);

        PrinterDispatchState? activeState = await db.PrinterDispatchStates
            .FirstOrDefaultAsync(
                state => state.PrinterId == attempt.PrinterId,
                ct);
        if (activeState is null ||
            activeState.ActiveDispatchAttemptId != attempt.Id ||
            activeState.ActiveJobId != attempt.PrintJobId)
        {
            attempt.Outcome = DispatchAttemptOutcome.FailedBeforeStart;
            attempt.ErrorCode = "attempt_superseded";
            attempt.ErrorDetail = "A newer dispatch attempt owns the printer.";
            attempt.IsRetryable = false;
            attempt.RequiresReconciliation = false;
            attempt.BackendCallPhase = DispatchBackendCallPhase.Terminal;
            DateTime supersededAt = _timeProvider.GetUtcNow().UtcDateTime;
            attempt.TerminalAtUtc = supersededAt;
            attempt.UpdatedAtUtc = supersededAt;
            return;
        }

        bool ownsStartBarrier = activeState.PhysicalControlCommandId == attempt.Id &&
            activeState.PhysicalControlAttemptId == attempt.Id &&
            string.Equals(activeState.PhysicalControlOperation, "start", StringComparison.Ordinal);
        if (ownsStartBarrier &&
            attempt.Outcome == DispatchAttemptOutcome.InProgress &&
            attempt.BackendCallPhase == DispatchBackendCallPhase.BackendCall &&
            attempt.BackendCallStartedAtUtc < _timeProvider.GetUtcNow().UtcDateTime - StaleAttemptAge)
        {
            // Age proves only that no response was persisted. Make the claim recoverable
            // before a possibly slow probe, without asserting sender cessation or replaying I/O.
            MarkRequiresReconciliation(attempt, "No start response was recorded before the reconciliation deadline.");
            activeState.PhysicalControlRequiresReconciliation = true;
            await db.SaveChangesAsync(ct);
        }

        bool unresolvedStartMayReconcile = ownsStartBarrier &&
            attempt.BackendCallPhase == DispatchBackendCallPhase.AwaitingReconciliation;
        bool hasOutstandingControl =
            (activeState.PhysicalControlCommandId.HasValue &&
             !unresolvedStartMayReconcile) ||
            await db.QueueDispatchOutbox
                .AsNoTracking()
                .AnyAsync(
                    command =>
                        command.EventType == BackendControlCommandConsumerService.EventType &&
                        command.AttemptId == attempt.Id &&
                        (command.Status == QueueOutboxEventStatus.Processing ||
                         (command.Status == QueueOutboxEventStatus.DeadLettered &&
                          command.FailureCode == "manual_control_reconciliation_required")),
                    ct);
        if (hasOutstandingControl)
        {
            if (attempt.BackendSenderSettledAtUtc is not null && !attempt.IdleAbsenceProofBlocked)
            {
                // Save now: a later attempt in this scan can fail before the final save.
                BlockIdleAbsenceProof(attempt);
                await db.SaveChangesAsync(ct);
            }

            logger.LogDebug(
                "[Reconciliation] Attempt {AttemptId} has an outstanding physical control; lease retained",
                attempt.Id);
            return;
        }

        // If no backend service is available, flag for manual reconciliation.
        if (printersSvc is null)
        {
            MarkRequiresReconciliation(
                attempt,
                "IPrintersService unavailable — manual reconciliation required.");
            return;
        }

        // The Start worker owns recovery even after a direct Abort settles. Provider
        // identities are local to the endpoint, including UIDs learned from a list.
        ControlPrinterSnapshot? probeEndpoint = attempt.PrintJobId.HasValue
            ? await ControlPrinterSnapshot.ReadAsync(db, attempt.PrinterId, ct) : null;
        bool abortFence = attempt.PrintJobId.HasValue &&
            await BackendControlCommandConsumerService.HasAbortFenceAsync(db, attempt, ct);
        bool matchesClaim = probeEndpoint?.MatchesClaim(attempt) == true;

        // Status, detail and all history pages share one budget. Persist with the
        // scan token, never the expired probe token.
        BackendReconciliationOutcome outcome = BackendReconciliationOutcome.BackendIndeterminate;
        double? historyStart = null;
        DateTime? idleSampleAtUtc = null;
        if (!abortFence || matchesClaim)
        {
            using var timeout = new CancellationTokenSource(_probeTimeout, _timeProvider);
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                (outcome, historyStart, idleSampleAtUtc) = await QueryBackendOutcomeAsync(printersSvc, attempt, probe.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                logger.LogWarning(
                    "[Reconciliation] Backend probe for attempt {AttemptId} on printer {PrinterId} timed out after {Timeout}; lease retained",
                    attempt.Id, attempt.PrinterId, _probeTimeout);

                // Rotate the bounded batch without undoing acceptance or resetting the stale-age clock.
                if (attempt.Outcome == DispatchAttemptOutcome.Accepted)
                {
                    attempt.ReconciliationCount++;
                    attempt.LastReconciledAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
                    await db.SaveChangesAsync(ct);
                    return;
                }
            }
        }

        if (unresolvedStartMayReconcile && activeState.PhysicalControlRequiresReconciliation &&
            attempt.BackendSenderSettledAtUtc is null)
        {
            // A live sender could still submit after this observation, even if the
            // backend is currently idle or has a matching file from another submission.
            outcome = BackendReconciliationOutcome.BackendIndeterminate;
        }

        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        if (attempt.PrintJobId.HasValue)
        {
            await BackendControlCommandConsumerService.LockPrinterAsync(db, attempt.PrinterId, ct);

            // An Abort can register during the probe. Check the full revision again
            // under the printer lock, even for completion, failure and active results.
            bool changed = !matchesClaim || probeEndpoint != await ControlPrinterSnapshot.ReadAsync(db, attempt.PrinterId, ct);
            if (changed && (abortFence || await BackendControlCommandConsumerService.HasAbortFenceAsync(db, attempt, ct)))
            {
                logger.LogWarning(
                    "[Reconciliation] Endpoint changed for attempt {AttemptId} with an Abort observation; discarding provider evidence",
                    attempt.Id);
                attempt.BackendJobId = db.Entry(attempt).Property(a => a.BackendJobId).OriginalValue;
                attempt.BackendFileIdentity = db.Entry(attempt).Property(a => a.BackendFileIdentity).OriginalValue;
                outcome = BackendReconciliationOutcome.BackendIndeterminate;
            }

            // Idle samples count only while the printer still matches the claimed endpoint
            // and configuration, both before the probe and under the printer lock.
            BackendReconciliationOutcome boundOutcome =
                changed && outcome == BackendReconciliationOutcome.IdleAbsenceObserved
                    ? BackendReconciliationOutcome.BackendIndeterminate
                    : outcome;
            outcome = ApplyIdleAbsenceWindow(attempt, boundOutcome, idleSampleAtUtc);

            // Serialize with registration and settlement after the probe. An in-flight
            // request can defer cancellation, but cannot authorize a requeue.
            if (outcome is BackendReconciliationOutcome.CancelledOnBackend or BackendReconciliationOutcome.AbsentFromBackend &&
                await BackendControlCommandConsumerService.HasLiveAbortAsync(db, attempt, _timeProvider.GetUtcNow().UtcDateTime, ct))
            {
                // Discard provisional identity learned from a list; retry with fresh evidence.
                await db.Entry(attempt).ReloadAsync(ct);
                return;
            }
        }
        else
        {
            // Ad-hoc attempts have no claimed endpoint snapshot, so idle samples never count.
            BackendReconciliationOutcome boundOutcome =
                outcome == BackendReconciliationOutcome.IdleAbsenceObserved
                    ? BackendReconciliationOutcome.BackendIndeterminate
                    : outcome;
            outcome = ApplyIdleAbsenceWindow(attempt, boundOutcome, idleSampleAtUtc);
        }

        activeState.Revision = Math.Max(1, activeState.Revision) + 1;
        attempt.ReconciliationCount++;
        DateTime reconciledAt = _timeProvider.GetUtcNow().UtcDateTime;
        attempt.LastReconciledAtUtc = reconciledAt;

        switch (outcome)
        {
            case BackendReconciliationOutcome.ActiveOnBackend:
                // The backend is actively printing — advance to Printing for queue jobs.
                // Accepted ad-hoc starts retain the lease while the backend is active.
                attempt.Outcome = DispatchAttemptOutcome.Accepted;
                attempt.BackendAcceptedAtUtc ??= reconciledAt;
                attempt.RequiresReconciliation = false;
                attempt.UpdatedAtUtc = reconciledAt;
                attempt.BackendCallPhase = DispatchBackendCallPhase.PostAccept;
                ClearStartBarrier(activeState, attempt.Id);

                if (attempt.PrintJob is not null && attempt.PrintJob.Status == PrintJobStatus.Starting)
                {
                    attempt.PrintJob.Status = PrintJobStatus.Printing;
                    attempt.PrintJob.UpdatedAt = reconciledAt;
                    AddHistory(
                        db,
                        attempt.PrintJob.Id,
                        PrintJobStatus.Starting,
                        PrintJobStatus.Printing,
                        "Backend reconciliation proved acceptance.");
                }

                await SetBedClearCommandStatusAsync(
                    db,
                    attempt.Id,
                    BedClearCommandStatus.Accepted,
                    ct);
                _ = QueueAuditWriter.Add(
                    db,
                    attempt.ActorSubject,
                    QueueAuditOperations.Reconciliation,
                    QueueAuditOutcomes.Success,
                    attempt.PrintJobId is null ? nameof(Printer) : nameof(PrintJob),
                    resourceId: attempt.PrintJobId ?? (Guid?)attempt.PrinterId,
                    printerId: attempt.PrinterId,
                    printJobId: attempt.PrintJobId,
                    dispatchAttemptId: attempt.Id,
                    reasonCode: "reconciliation_active",
                    detail: new { startPathKind = attempt.StartPathKind },
                    timeProvider: _timeProvider);

                // Emit a durable lifecycle event so the outbox publisher broadcasts the
                // reconciliation result to authorized groups.
                if (attempt.PrintJobId is not null && sequenceAllocator is not null)
                {
                    await DispatchClaimService.AddLifecycleOutboxEventAsync(
                        db,
                        sequenceAllocator,
                        DispatchClaimService.EventTypeReconciliationAccepted,
                        aggregateId: attempt.PrintJobId.Value,
                        printerId: attempt.PrinterId,
                        attemptId: attempt.Id,
                        aggregateRowVersion: attempt.PrintJob?.RowVersion,
                        failureCode: null,
                        payloadJson: JsonSerializer.Serialize(new
                        {
                            jobId = attempt.PrintJobId,
                            printerId = attempt.PrinterId,
                            attemptId = attempt.Id,
                            startPathKind = attempt.StartPathKind,
                        }),
                        ct,
                        timeProvider: _timeProvider);
                }

                await FinalizeBackendStartCommandAsync(
                    db,
                    attempt,
                    QueueOutboxEventStatus.Published,
                    failureCode: null,
                    lastError: null,
                    ct);

                logger.LogInformation(
                    "[Reconciliation] Attempt {AttemptId} confirmed active on backend → advanced to Printing",
                    attempt.Id);
                break;
            case BackendReconciliationOutcome.CompletedOnBackend:
            case BackendReconciliationOutcome.FailedOnBackend:
            case BackendReconciliationOutcome.CancelledOnBackend:
                PrintJobStatus terminalStatus = outcome switch
                {
                    BackendReconciliationOutcome.FailedOnBackend =>
                        PrintJobStatus.Failed,
                    BackendReconciliationOutcome.CancelledOnBackend =>
                        PrintJobStatus.Cancelled,
                    _ => PrintJobStatus.Completed,
                };
                string reconciliationReason = terminalStatus switch
                {
                    PrintJobStatus.Failed => "reconciliation_failed",
                    PrintJobStatus.Cancelled => "reconciliation_cancelled",
                    _ => "reconciliation_completed",
                };

                // Multi-copy support (#1742): stays true unless the block below finds
                // a multi-copy job with CompletedCopies < Copies remaining.
                bool allCopiesDone = true;
                attempt.Outcome = DispatchAttemptOutcome.Accepted;
                attempt.BackendAcceptedAtUtc ??= reconciledAt;
                attempt.ErrorCode = terminalStatus == PrintJobStatus.Completed
                    ? null
                    : reconciliationReason;
                attempt.ErrorDetail = terminalStatus switch
                {
                    PrintJobStatus.Failed =>
                        "Backend history proved the accepted print failed.",
                    PrintJobStatus.Cancelled =>
                        "Backend history proved the accepted print was cancelled.",
                    _ => null,
                };
                attempt.RequiresReconciliation = false;
                attempt.UpdatedAtUtc = reconciledAt;
                attempt.BackendCallPhase = DispatchBackendCallPhase.Terminal;
                attempt.TerminalAtUtc = reconciledAt;
                ClearStartBarrier(activeState, attempt.Id);

                await SetBedClearCommandStatusAsync(db, attempt.Id, BedClearCommandStatus.Accepted, ct);
                await FinalizeBackendStartCommandAsync(
                    db, attempt, QueueOutboxEventStatus.Published, failureCode: null, lastError: null, ct);
                FinalizedBackendControlIntent? terminalIntent =
                    await FinalizePendingBackendControlCommandsAsync(db, attempt, ct);
                if (terminalStatus == PrintJobStatus.Cancelled &&
                    terminalIntent is { Operation: "abort", Command: var abort } &&
                    abort.EventType == BackendControlCommandConsumerService.ObservationEventType &&
                    abort.PrinterId == attempt.PrinterId && !string.IsNullOrWhiteSpace(attempt.BackendJobId) &&
                    attempt.PrintJob is { } job && job.AssignedPrinterId == attempt.PrinterId && job.Status.OccupiesPrinter() &&
                    BackendControlCommandConsumerService.ReadAbort(abort.PayloadJson, attempt) is { } payload &&
                    !string.IsNullOrWhiteSpace(payload.ActorSubject))
                {
                    // The sender settled and history proves this print ran and was cancelled.
                    // Use the same transition (including actor and lifecycle) as direct Abort.
                    attempt.ErrorCode = null;
                    attempt.ErrorDetail = null;
                    job.FailureReason = null;
                    await BackendControlCommandConsumerService.ApplyTransitionAsync(
                        db, sequenceAllocator ?? throw new InvalidOperationException("Abort requires an outbox allocator."),
                        abort, job, activeState, payload, _timeProvider, ct, historyStart);
                    break;
                }

                if (attempt.PrintJob is not null &&
                    attempt.PrintJob.Status.OccupiesPrinter())
                {
                    PrintJobStatus fromStatus = attempt.PrintJob.Status;
                    PrintJobStatus appliedStatus = terminalStatus;

                    // Multi-copy support (#1742): a CompletedOnBackend outcome only
                    // finishes the *current* copy. Increment CompletedCopies and only
                    // transition to Completed once all copies are done; otherwise
                    // requeue for the next copy, same as
                    // MarkCurrentJobAsCompletedAsync's primary completion loop and
                    // SyncOrphanedPrintingJobsAsync's orphan-sync path. Failed/Cancelled
                    // outcomes are genuinely terminal regardless of copy count, so they
                    // are left untouched.
                    if (terminalStatus == PrintJobStatus.Completed)
                    {
                        attempt.PrintJob.CompletedCopies++;
                        allCopiesDone =
                            attempt.PrintJob.CompletedCopies >= attempt.PrintJob.Copies;
                        appliedStatus = allCopiesDone
                            ? PrintJobStatus.Completed
                            : PrintJobStatus.Queued;
                    }

                    attempt.PrintJob.Status = appliedStatus;

                    if (appliedStatus == PrintJobStatus.Queued)
                    {
                        activeState.InvalidateBedClearance(reconciledAt);
                        attempt.PrintJob.ActualStartTime = null;
                    }
                    else
                    {
                        attempt.PrintJob.ActualEndTime ??= reconciledAt;
                    }

                    attempt.PrintJob.FailureReason =
                        appliedStatus is PrintJobStatus.Completed or PrintJobStatus.Queued
                            ? null
                            : attempt.ErrorDetail;
                    attempt.PrintJob.UpdatedAt = reconciledAt;
                    string historyMessage = allCopiesDone
                        ? $"Backend history proved {terminalStatus.ToString().ToLowerInvariant()}."
                        : "Backend history proved completed; more copies remaining, requeued for next copy.";
                    AddHistory(db, attempt.PrintJob.Id, fromStatus, appliedStatus, historyMessage);
                }

                if (activeState.ActiveDispatchAttemptId == attempt.Id)
                {
                    activeState.ActiveJobId = null;
                    activeState.ActiveDispatchAttemptId = null;
                    activeState.QueueRevision++;
                }

                string auditOutcome = terminalStatus == PrintJobStatus.Completed
                    ? QueueAuditOutcomes.Success
                    : QueueAuditOutcomes.Failed;
                string auditReasonCode = allCopiesDone
                    ? reconciliationReason
                    : "reconciliation_copy_completed";
                _ = QueueAuditWriter.Add(
                    db,
                    attempt.ActorSubject,
                    QueueAuditOperations.Reconciliation,
                    auditOutcome,
                    attempt.PrintJobId is null ? nameof(Printer) : nameof(PrintJob),
                    resourceId: attempt.PrintJobId ?? (Guid?)attempt.PrinterId,
                    printerId: attempt.PrinterId,
                    printJobId: attempt.PrintJobId,
                    dispatchAttemptId: attempt.Id,
                    reasonCode: auditReasonCode,
                    detail: new
                    {
                        startPathKind = attempt.StartPathKind,
                        terminalStatus = terminalStatus.ToString(),
                        allCopiesDone,
                    },
                    timeProvider: _timeProvider);

                if (attempt.PrintJobId is not null && sequenceAllocator is not null)
                {
                    string eventType = terminalStatus switch
                    {
                        PrintJobStatus.Failed =>
                            DispatchClaimService.EventTypeJobFailed,
                        PrintJobStatus.Cancelled =>
                            DispatchClaimService.EventTypeJobCancelled,

                        // Multi-copy support (#1742): requeued for the next copy is an
                        // in-set transition (occupied -> Queued), not a genuine exit from
                        // the active set, so use the non-membership-changing event type --
                        // same convention as MarkCurrentJobAsCompletedAsync and
                        // SyncOrphanedPrintingJobsAsync.
                        _ when !allCopiesDone => DispatchClaimService.EventTypeJobCopyCompleted,
                        _ => DispatchClaimService.EventTypeJobCompleted,
                    };
                    string? failureCode = terminalStatus == PrintJobStatus.Completed
                        ? null
                        : reconciliationReason;
                    await DispatchClaimService.AddLifecycleOutboxEventAsync(
                        db,
                        sequenceAllocator,
                        eventType,
                        aggregateId: attempt.PrintJobId.Value,
                        printerId: attempt.PrinterId,
                        attemptId: attempt.Id,
                        aggregateRowVersion: attempt.PrintJob?.RowVersion,
                        failureCode: failureCode,
                        payloadJson: QueueLifecycleEventWriter.BuildTerminalPayload(
                            attempt.PrintJobId.Value,
                            attempt.PrinterId,
                            attempt.Id,
                            (allCopiesDone ? terminalStatus : PrintJobStatus.Queued).ToString(),
                            attempt.PrintJob?.JobKind?.ToString() ?? nameof(JobKind.Standard),
                            failureCode: failureCode),
                        ct,
                        timeProvider: _timeProvider);
                }

                logger.LogInformation(
                    "[Reconciliation] Attempt {AttemptId} found in backend history as {TerminalStatus} after idle → terminal lease released",
                    attempt.Id,
                    terminalStatus);
                break;

            case BackendReconciliationOutcome.AbsentFromBackend:
                // The backend has no record of this job/start — it failed or was never accepted.
                // Release the lease so the job can be re-dispatched (queue) or the printer is freed (ad-hoc).
                attempt.Outcome = DispatchAttemptOutcome.FailedBeforeStart;
                attempt.ErrorCode = "reconciliation_absent";
                attempt.ErrorDetail = "Backend reconciliation found no active or historical record of this job.";
                attempt.IsRetryable = attempt.PrintJobId is not null; // queue jobs are retryable; ad-hoc are not
                attempt.RequiresReconciliation = false;
                attempt.UpdatedAtUtc = reconciledAt;
                attempt.BackendCallPhase = DispatchBackendCallPhase.Terminal;
                attempt.TerminalAtUtc = reconciledAt;
                FinalizedBackendControlIntent? pendingIntent =
                    await FinalizePendingBackendControlCommandsAsync(
                        db,
                        attempt,
                        ct);
                attempt.IsRetryable =
                    attempt.PrintJobId is not null &&
                    (pendingIntent is null ||
                     string.Equals(
                         pendingIntent.Operation,
                         "abort",
                         StringComparison.Ordinal));
                ClearStartBarrier(activeState, attempt.Id);
                if (pendingIntent is not null &&
                    activeState.PhysicalControlCommandId == pendingIntent.Command.Id)
                {
                    activeState.PhysicalControlCommandId = null;
                    activeState.PhysicalControlAttemptId = null;
                    activeState.PhysicalControlOperation = null;
                    activeState.PhysicalControlActorSubject = null;
                    activeState.PhysicalControlStartedAtUtc = null;
                    activeState.PhysicalControlRequiresReconciliation = false;
                }

                if (attempt.PrintJob is not null && attempt.PrintJob.Status == PrintJobStatus.Starting)
                {
                    PrintJobStatus targetStatus = pendingIntent?.Operation switch
                    {
                        "cancel" => PrintJobStatus.Cancelled,
                        "abort" => PrintJobStatus.Queued,
                        _ => PrintJobStatus.Assigned,
                    };
                    attempt.PrintJob.Status = targetStatus;
                    attempt.PrintJob.ActualStartTime = null;
                    attempt.PrintJob.ActualEndTime =
                        targetStatus == PrintJobStatus.Cancelled
                            ? reconciledAt
                            : null;
                    attempt.PrintJob.FailureReason = null;
                    attempt.PrintJob.UpdatedAt = reconciledAt;
                    string historyNote = pendingIntent is null
                        ? "Backend reconciliation proved the start absent."
                        : $"Pending {pendingIntent.Operation} honored after backend absence.";
                    AddHistory(
                        db,
                        attempt.PrintJob.Id,
                        PrintJobStatus.Starting,
                        targetStatus,
                        historyNote);
                }

                // Clear the active lease on the printer dispatch state (queue and ad-hoc).
                if (activeState.ActiveDispatchAttemptId == attempt.Id)
                {
                    activeState.ActiveJobId = null;
                    activeState.ActiveDispatchAttemptId = null;
                    activeState.QueueRevision++;
                    if (pendingIntent is not null)
                    {
                        ClearAcknowledgement(activeState);
                        if (pendingIntent.Operation == "abort")
                        {
                            activeState.InvalidateBedClearance(reconciledAt);
                        }
                    }
                }

                await SetBedClearCommandStatusAsync(
                    db,
                    attempt.Id,
                    BedClearCommandStatus.Rejected,
                    ct);

                _ = QueueAuditWriter.Add(
                    db,
                    attempt.ActorSubject,
                    QueueAuditOperations.Reconciliation,
                    QueueAuditOutcomes.Failed,
                    attempt.PrintJobId is null ? nameof(Printer) : nameof(PrintJob),
                    resourceId: attempt.PrintJobId ?? (Guid?)attempt.PrinterId,
                    printerId: attempt.PrinterId,
                    printJobId: attempt.PrintJobId,
                    dispatchAttemptId: attempt.Id,
                    reasonCode: "reconciliation_absent",
                    detail: new { startPathKind = attempt.StartPathKind },
                    timeProvider: _timeProvider);

                // Emit the resolved local intent, or the absent reconciliation when no
                // terminal intent was queued.
                if (attempt.PrintJobId is not null && sequenceAllocator is not null)
                {
                    string eventType = pendingIntent?.Operation switch
                    {
                        "cancel" => QueueLifecycleEventWriter.EventTypeJobCancelled,
                        "abort" => QueueLifecycleEventWriter.EventTypeJobAborted,
                        _ => DispatchClaimService.EventTypeReconciliationAbsent,
                    };
                    string? failureCode = pendingIntent is null
                        ? "reconciliation_absent"
                        : null;
                    string absentTerminalStatus =
                        attempt.PrintJob?.Status.ToString() ??
                        PrintJobStatus.Cancelled.ToString();
                    string absentTerminalJobKind =
                        attempt.PrintJob?.JobKind?.ToString() ??
                        nameof(JobKind.Standard);
                    string payloadJson = pendingIntent is null
                        ? JsonSerializer.Serialize(new
                        {
                            jobId = attempt.PrintJobId,
                            printerId = attempt.PrinterId,
                            attemptId = attempt.Id,
                            startPathKind = attempt.StartPathKind,
                        })
                        : QueueLifecycleEventWriter.BuildTerminalPayload(
                            attempt.PrintJobId.Value,
                            attempt.PrinterId,
                            attempt.Id,
                            absentTerminalStatus,
                            absentTerminalJobKind,
                            failureCode: null);
                    await DispatchClaimService.AddLifecycleOutboxEventAsync(
                        db,
                        sequenceAllocator,
                        eventType,
                        aggregateId: attempt.PrintJobId.Value,
                        printerId: attempt.PrinterId,
                        attemptId: attempt.Id,
                        aggregateRowVersion: attempt.PrintJob?.RowVersion,
                        failureCode: failureCode,
                        payloadJson: payloadJson,
                        ct,
                        timeProvider: _timeProvider);
                }

                await FinalizeBackendStartCommandAsync(
                    db,
                    attempt,
                    QueueOutboxEventStatus.DeadLettered,
                    failureCode: "reconciliation_absent",
                    lastError: "Backend reconciliation proved that the start command was not accepted.",
                    ct);

                logger.LogWarning(
                    "[Reconciliation] Attempt {AttemptId} absent from backend → lease released and local intent resolved",
                    attempt.Id);
                break;
            default:
                // Backend is unreachable OR is printing something we cannot positively
                // match. Either way the state is INDETERMINATE — leave the lease intact
                // and retry. An unmatched printing backend must never be treated as absent.
                MarkRequiresReconciliation(
                    attempt,
                    "Backend state indeterminate during reconciliation — lease retained, will retry.");

                _ = QueueAuditWriter.Add(
                    db,
                    attempt.ActorSubject,
                    QueueAuditOperations.Reconciliation,
                    QueueAuditOutcomes.Unknown,
                    attempt.PrintJobId is null ? nameof(Printer) : nameof(PrintJob),
                    resourceId: attempt.PrintJobId ?? (Guid?)attempt.PrinterId,
                    printerId: attempt.PrinterId,
                    printJobId: attempt.PrintJobId,
                    dispatchAttemptId: attempt.Id,
                    reasonCode: "reconciliation_indeterminate",
                    detail: new { startPathKind = attempt.StartPathKind },
                    timeProvider: _timeProvider);

                // Emit a durable lifecycle event for the indeterminate reconciliation state.
                if (attempt.PrintJobId is not null && sequenceAllocator is not null)
                {
                    await DispatchClaimService.AddLifecycleOutboxEventAsync(
                        db,
                        sequenceAllocator,
                        DispatchClaimService.EventTypeReconciliationIndeterminate,
                        aggregateId: attempt.PrintJobId.Value,
                        printerId: attempt.PrinterId,
                        attemptId: attempt.Id,
                        aggregateRowVersion: null,
                        failureCode: "reconciliation_indeterminate",
                        payloadJson: JsonSerializer.Serialize(new
                        {
                            jobId = attempt.PrintJobId,
                            printerId = attempt.PrinterId,
                            attemptId = attempt.Id,
                            startPathKind = attempt.StartPathKind,
                            requiresReconciliation = true,
                        }),
                        ct,
                        timeProvider: _timeProvider);
                }

                break;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Folds one reconciliation pass into the persisted idle-absence window. Coverage is anchored
    /// at the later of the claim and the moment the start sender settled: the first qualifying
    /// sample must arrive within <see cref="IdleAbsenceMaximumSampleGap"/> of that anchor, and
    /// every later sample within the same gap of the previous one. Any post-settle observation
    /// that is not a qualifying sample, or any gap, blocks idle-absence proof for good.
    /// Before the sender settles nothing is recorded.
    /// </summary>
    internal static BackendReconciliationOutcome ApplyIdleAbsenceWindow(
        QueueDispatchAttempt attempt,
        BackendReconciliationOutcome outcome,
        DateTime? sampleAtUtc)
    {
        BackendReconciliationOutcome notProven = outcome == BackendReconciliationOutcome.IdleAbsenceObserved
            ? BackendReconciliationOutcome.BackendIndeterminate
            : outcome;
        if (attempt.BackendSenderSettledAtUtc is not DateTime settled)
        {
            return notProven;
        }

        if (outcome != BackendReconciliationOutcome.IdleAbsenceObserved ||
            sampleAtUtc is not DateTime sampleRaw ||
            attempt.IdleAbsenceProofBlocked)
        {
            BlockIdleAbsenceProof(attempt);
            return notProven;
        }

        DateTime sample = NormalizeUtc(sampleRaw);
        DateTime anchor = NormalizeUtc(settled) > NormalizeUtc(attempt.ClaimedAtUtc)
            ? NormalizeUtc(settled)
            : NormalizeUtc(attempt.ClaimedAtUtc);
        DateTime previous = attempt.IdleAbsenceLastObservedAtUtc is DateTime last
            ? NormalizeUtc(last)
            : anchor;
        if (sample <= previous || sample - previous > IdleAbsenceMaximumSampleGap)
        {
            BlockIdleAbsenceProof(attempt);
            return BackendReconciliationOutcome.BackendIndeterminate;
        }

        attempt.IdleAbsenceWindowStartedAtUtc ??= anchor;
        attempt.IdleAbsenceObservationCount++;
        attempt.IdleAbsenceLastObservedAtUtc = sample;
        return attempt.IdleAbsenceObservationCount >= IdleAbsenceMinimumObservations &&
            sample - anchor >= IdleAbsenceMinimumWindow
                ? BackendReconciliationOutcome.AbsentFromBackend
                : BackendReconciliationOutcome.BackendIndeterminate;
    }

    /// <summary>Permanently disqualifies idle-absence proof once the sender has settled.</summary>
    private static void BlockIdleAbsenceProof(QueueDispatchAttempt attempt)
    {
        if (attempt.BackendSenderSettledAtUtc is null)
        {
            return;
        }

        attempt.IdleAbsenceProofBlocked = true;
        attempt.IdleAbsenceWindowStartedAtUtc = null;
        attempt.IdleAbsenceLastObservedAtUtc = null;
        attempt.IdleAbsenceObservationCount = 0;
    }

    /// <summary>
    /// A sample counts only when the live provider explicitly reports idle with no current job,
    /// and the observation began after the start sender durably settled, so no in-flight
    /// submission from this attempt can land after it.
    /// </summary>
    private static bool QualifiesAsIdleAbsenceSample(
        QueueDispatchAttempt attempt,
        PrinterStatusDto status,
        DateTime observationStartedAtUtc) =>
        status.IsOnline &&
        status.ProviderConfirmedNoCurrentJob &&
        IsStrictlyIdleState(status.State) &&
        attempt.BackendSenderSettledAtUtc is DateTime settled &&
        NormalizeUtc(observationStartedAtUtc) > NormalizeUtc(settled) &&
        NormalizeUtc(observationStartedAtUtc) > NormalizeUtc(attempt.ClaimedAtUtc);

    /// <summary>
    /// Idle states that cannot follow a just-run print. Finished/stopped/failed are excluded:
    /// they may be the residue of the very start being reconciled.
    /// </summary>
    internal static bool IsStrictlyIdleState(string? state) =>
        !string.IsNullOrWhiteSpace(state) &&
        state.Trim() is var normalized &&
        (normalized.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("ready", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("operational", StringComparison.OrdinalIgnoreCase));

    private void MarkRequiresReconciliation(QueueDispatchAttempt attempt, string reason)
    {
        attempt.Outcome = DispatchAttemptOutcome.Unknown;
        attempt.RequiresReconciliation = true;
        attempt.IsRetryable = false;
        attempt.ErrorDetail = reason;
        attempt.UpdatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        attempt.BackendCallPhase = DispatchBackendCallPhase.AwaitingReconciliation;
    }

    private static void ClearStartBarrier(
        PrinterDispatchState state,
        Guid attemptId)
    {
        if (state.PhysicalControlCommandId != attemptId ||
            !string.Equals(
                state.PhysicalControlOperation,
                "start",
                StringComparison.Ordinal))
        {
            return;
        }

        state.PhysicalControlCommandId = null;
        state.PhysicalControlAttemptId = null;
        state.PhysicalControlOperation = null;
        state.PhysicalControlActorSubject = null;
        state.PhysicalControlStartedAtUtc = null;
        state.PhysicalControlRequiresReconciliation = false;
    }

    private static void ClearAcknowledgement(PrinterDispatchState state)
    {
        state.AcknowledgedJobId = null;
        state.AcknowledgedAtUtc = null;
        state.AcknowledgedBySubject = null;
        state.AcknowledgementIdempotencyKey = null;
        state.AcknowledgementExpiresAtUtc = null;
        state.AcknowledgedJobRowVersion = null;
        state.AcknowledgedQueueRevision = null;
        state.AcknowledgedPrinterConfigRevision = null;
    }

    private void AddHistory(
        AppDbContext db,
        Guid jobId,
        PrintJobStatus fromState,
        PrintJobStatus toState,
        string notes)
    {
        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        db.JobStateHistories.Add(new JobStateHistory
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            FromState = fromState.ToString(),
            ToState = toState.ToString(),
            TransitionedAtUtc = now,
            CreatedAt = now,
            Notes = notes,
        });
    }

    private async Task SetBedClearCommandStatusAsync(
        AppDbContext db,
        Guid attemptId,
        BedClearCommandStatus status,
        CancellationToken ct)
    {
        BedClearCommandRecord? command = await db.BedClearCommandRecords
            .FirstOrDefaultAsync(record => record.DispatchAttemptId == attemptId, ct);
        if (command is not null)
        {
            command.Status = status;
            command.UpdatedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        }
    }

    private async Task FinalizeBackendStartCommandAsync(
        AppDbContext db,
        QueueDispatchAttempt attempt,
        QueueOutboxEventStatus status,
        string? failureCode,
        string? lastError,
        CancellationToken ct)
    {
        if (attempt.PrintJobId is null)
        {
            return;
        }

        List<QueueDispatchOutbox> commands = await db.QueueDispatchOutbox
            .Where(command =>
                command.EventType == BedClearAcknowledgementService.BackendStartCommandEventType &&
                PendingOutboxStatuses.Contains(command.Status) &&
                (command.AttemptId == attempt.Id ||
                 (command.AttemptId == null && command.AggregateId == attempt.PrintJobId.Value)))
            .ToListAsync(ct);

        foreach (QueueDispatchOutbox command in commands)
        {
            command.AttemptId = attempt.Id;
            command.Status = status;
            command.FailureCode = failureCode;
            command.LastError = lastError;
            command.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
            command.RetryAfterUtc = null;
        }
    }

    private async Task<FinalizedBackendControlIntent?>
        FinalizePendingBackendControlCommandsAsync(
        AppDbContext db,
        QueueDispatchAttempt attempt,
        CancellationToken ct)
    {
        if (attempt.PrintJobId is null)
        {
            return null;
        }

        List<QueueDispatchOutbox> commands = await db.QueueDispatchOutbox
            .Where(command =>
                ((command.EventType == BackendControlCommandConsumerService.EventType &&
                  command.Status == QueueOutboxEventStatus.Pending) ||
                 (command.EventType == BackendControlCommandConsumerService.ObservationEventType &&
                  command.Status == QueueOutboxEventStatus.Processing)) &&
                command.AttemptId == attempt.Id &&
                command.AggregateId == attempt.PrintJobId.Value)
            .OrderByDescending(command => command.Sequence)
            .ToListAsync(ct);
        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        FinalizedBackendControlIntent? intent = null;
        foreach (QueueDispatchOutbox command in commands)
        {
            if (intent is null && BackendControlCommandConsumerService.CanSupplyTerminalIntent(command))
            {
                try
                {
                    using JsonDocument document =
                        JsonDocument.Parse(command.PayloadJson);
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty(
                            "operation",
                            out JsonElement operationElement) &&
                        operationElement.ValueKind == JsonValueKind.String &&
                        operationElement.GetString() is "cancel" or "abort" or "emergencystop")
                    {
                        intent = new FinalizedBackendControlIntent(
                            command,
                            operationElement.GetString() == "abort" ? "abort" : "cancel");
                    }
                }
                catch (JsonException)
                {
                    // Finalize malformed commands without letting them drive job semantics.
                }
            }

            command.Status = QueueOutboxEventStatus.Published;
            command.FailureCode = null;
            command.LastError = null;
            command.CompletedAtUtc = now;
            command.RetryAfterUtc = null;
        }

        return intent;
    }

    private async Task<(BackendReconciliationOutcome Outcome, double? HistoryStart, DateTime? IdleSampleAtUtc)> QueryBackendOutcomeAsync(
        IPrintersService printersSvc,
        QueueDispatchAttempt attempt,
        CancellationToken ct)
    {
        try
        {
            DateTime observationStartedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;

            // Some adapters translate cancellation into a normal response.
            PrinterStatusDto status = await printersSvc.GetStatusDtoAsync(attempt.PrinterId, ct);
            ct.ThrowIfCancellationRequested();

            if (!status.IsOnline)
            {
                logger.LogDebug(
                    "[Reconciliation] Printer {PrinterId} is offline — cannot reconcile attempt {AttemptId}",
                    attempt.PrinterId, attempt.Id);
                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            string? currentFile = status.FileName ?? status.JobName;

            // If the backend is printing, try to positively match it against the identity
            // persisted BEFORE the network call. Dispatch file names are not unique per attempt
            // (a same-name file can be re-uploaded or started manually), so a name match alone is
            // never proof: the backend must also report reliable job-start telemetry showing the
            // active job started after this attempt was claimed.
            if (IsActiveState(status.State))
            {
                if (currentFile is not null && MatchesPersistedIdentity(attempt, currentFile))
                {
                    if (ActiveJobProvablyStartedAfterClaim(attempt, status, out DateTime? estimatedStartUtc))
                    {
                        return (BackendReconciliationOutcome.ActiveOnBackend, null, null);
                    }

                    logger.LogWarning(
                        "[Reconciliation] Printer {PrinterId} is printing '{CurrentFile}', which matches attempt {AttemptId} by name, " +
                        "but its start ({EstimatedStartUtc}) cannot be proven later than the claim ({ClaimedAtUtc}) plus a {MarginSeconds}s margin — " +
                        "treating as INDETERMINATE; the lease is retained for manual reconciliation",
                        attempt.PrinterId,
                        currentFile,
                        attempt.Id,
                        estimatedStartUtc,
                        NormalizeUtc(attempt.ClaimedAtUtc),
                        UncertainStartCreditMargin.TotalSeconds);
                    return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
                }

                // CRITICAL: a physically printing backend that we cannot positively match
                // is INDETERMINATE, never absent. Clearing the lease here would allow a
                // duplicate start on a printer that is already running a job.
                logger.LogWarning(
                    "[Reconciliation] Printer {PrinterId} is printing '{CurrentFile}' which does not match " +
                    "attempt {AttemptId} (backendJobId='{BackendJobId}', commandId='{CommandId}', file='{File}') — " +
                    "treating as INDETERMINATE; the lease is retained to prevent a duplicate start",
                    attempt.PrinterId,
                    currentFile ?? "(unknown)",
                    attempt.Id,
                    attempt.BackendJobId ?? "(none)",
                    attempt.BackendCommandId ?? "(none)",
                    attempt.BackendFileName ?? "(none)");

                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            if (!IsExplicitlyIdleOrTerminalState(status.State))
            {
                logger.LogWarning(
                    "[Reconciliation] Printer {PrinterId} reported unknown online state '{State}' for attempt {AttemptId}; " +
                    "absence cannot be proven and every dispatch fence is retained",
                    attempt.PrinterId,
                    status.State ?? "(null)",
                    attempt.Id);
                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            // The backend is explicitly idle/terminal. Both the exact provider-id probe and
            // the list probe must complete authoritatively before absence is destructive.
            logger.LogDebug(
                "[Reconciliation] Printer {PrinterId} is quiescent (state='{State}') — probing history for attempt {AttemptId}",
                attempt.PrinterId, status.State, attempt.Id);

            string? backendJobId = attempt.BackendJobId;
            bool hasBackendJobId = !string.IsNullOrWhiteSpace(backendJobId);
            if (hasBackendJobId)
            {
                string authoritativeBackendJobId = backendJobId!;
                HistoryJobProbeResult? detailProbe =
                    await printersSvc.ProbeHistoryJobAsync(
                        attempt.PrinterId,
                        authoritativeBackendJobId,
                        ct);
                ct.ThrowIfCancellationRequested();
                if (detailProbe?.Status == HistoryDetailProbeStatus.Found &&
                    detailProbe.Job is not null)
                {
                    BackendReconciliationOutcome historyOutcome =
                        ClassifyHistoryOutcome(attempt, detailProbe.Job);
                    if (!string.Equals(detailProbe.Job.JobId, authoritativeBackendJobId, StringComparison.Ordinal) ||
                        historyOutcome == BackendReconciliationOutcome.BackendIndeterminate)
                    {
                        logger.LogWarning(
                            "[Reconciliation] Provider history id '{Identity}' mismatched, predates attempt {AttemptId} or has an unknown terminal status; retaining every fence",
                            authoritativeBackendJobId,
                            attempt.Id);
                        return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
                    }

                    attempt.BackendFileIdentity = detailProbe.Job.Filename;
                    logger.LogInformation(
                        "[Reconciliation] Attempt {AttemptId} found by provider history id '{Identity}'",
                        attempt.Id,
                        authoritativeBackendJobId);
                    return (historyOutcome, detailProbe.Job.StartTime, null);
                }

                if (detailProbe?.Status != HistoryDetailProbeStatus.NotFound)
                {
                    logger.LogWarning(
                        "[Reconciliation] Provider-id probe for '{Identity}' on printer {PrinterId} was {Status}; " +
                        "absence cannot be proven and every dispatch fence is retained",
                        authoritativeBackendJobId,
                        attempt.PrinterId,
                        detailProbe?.Status.ToString() ?? "null");
                    return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
                }

                logger.LogDebug(
                    "[Reconciliation] Provider history id '{Identity}' is authoritatively absent on printer {PrinterId}",
                    authoritativeBackendJobId,
                    attempt.PrinterId);
            }

            HistoryListProbeResult? historyProbe =
                await printersSvc.ProbeHistoryListAsync(
                    attempt.PrinterId,
                    limit: 100,
                    start: null,
                    since: attempt.ClaimedAtUtc.AddMinutes(-5),
                    before: null,
                    order: "desc",
                    ct);
            ct.ThrowIfCancellationRequested();
            if (historyProbe?.Status == HistoryProbeStatus.Unsupported &&
                QualifiesAsIdleAbsenceSample(attempt, status, observationStartedAtUtc))
            {
                // No history endpoint exists, so absence can only be established by an
                // uninterrupted, persisted run of live idle + no-current-job observations taken
                // after the start sender settled (issue #4208). One sample proves nothing.
                logger.LogInformation(
                    "[Reconciliation] History is unsupported for printer {PrinterId}; recorded an idle-absence sample for attempt {AttemptId}",
                    attempt.PrinterId,
                    attempt.Id);
                return (BackendReconciliationOutcome.IdleAbsenceObserved, null, observationStartedAtUtc);
            }

            if (historyProbe?.Status != HistoryProbeStatus.Authoritative ||
                historyProbe.History is null)
            {
                logger.LogWarning(
                    "[Reconciliation] History-list probe for attempt {AttemptId} was {Status}; " +
                    "absence cannot be proven and every dispatch fence is retained",
                    attempt.Id,
                    historyProbe?.Status.ToString() ?? "null");
                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            if (!TrySelectHistoryMatch(attempt, historyProbe.History.Jobs, out HistoryJob? exactFileMatch))
            {
                logger.LogWarning(
                    "[Reconciliation] History for attempt {AttemptId} has same-name entries that cannot be uniquely attributed " +
                    "to it (started within {MarginSeconds}s of the claim, without a start time, or more than one after it); retaining every fence",
                    attempt.Id,
                    UncertainStartCreditMargin.TotalSeconds);
                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            if (exactFileMatch is not null &&
                string.IsNullOrWhiteSpace(attempt.BackendJobId) &&
                historyProbe.History.ExcludedEntries.FirstOrDefault(
                    candidate => MatchesExcludedHistoryIdentity(attempt, candidate)) is { } ambiguousExcluded)
            {
                // A filename-only match is attributable only when it is the sole post-claim
                // same-name evidence; a malformed same-name entry could be this attempt instead.
                logger.LogWarning(
                    "[Reconciliation] Attempt {AttemptId} has a same-name history match and malformed same-name evidence " +
                    "(file='{FileName}', reason='{Reason}'); attribution is ambiguous and every fence is retained",
                    attempt.Id,
                    ambiguousExcluded.Filename ?? "(none)",
                    ambiguousExcluded.Reason);
                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            if (exactFileMatch is not null)
            {
                BackendReconciliationOutcome historyOutcome =
                    ClassifyHistoryOutcome(attempt, exactFileMatch);
                if (historyOutcome == BackendReconciliationOutcome.BackendIndeterminate)
                {
                    logger.LogWarning(
                        "[Reconciliation] History identity for attempt {AttemptId} predates its claim or has an unknown terminal status; retaining every fence",
                        attempt.Id);
                    return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
                }

                if (!string.IsNullOrWhiteSpace(exactFileMatch.JobId))
                {
                    attempt.BackendJobId = exactFileMatch.JobId;
                }

                attempt.BackendFileIdentity = exactFileMatch.Filename;
                logger.LogInformation(
                    "[Reconciliation] Attempt {AttemptId} matched provider history file '{FileName}' as id '{HistoryId}'",
                    attempt.Id,
                    exactFileMatch.Filename,
                    exactFileMatch.JobId);
                return (historyOutcome, exactFileMatch.StartTime, null);
            }

            HistoryExcludedEntryEvidence? excludedMatch =
                historyProbe.History.ExcludedEntries.FirstOrDefault(
                    candidate => MatchesExcludedHistoryIdentity(attempt, candidate));
            if (excludedMatch is not null)
            {
                logger.LogWarning(
                    "[Reconciliation] Malformed history evidence may represent attempt {AttemptId} " +
                    "(backendJobId='{BackendJobId}', file='{FileName}', reason='{Reason}'); retaining every fence",
                    attempt.Id,
                    excludedMatch.BackendJobId ?? "(none)",
                    excludedMatch.Filename ?? "(none)",
                    excludedMatch.Reason);
                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            if (!hasBackendJobId)
            {
                logger.LogWarning(
                    "[Reconciliation] Attempt {AttemptId} has no authoritative backend job id and no exact history match; " +
                    "absence cannot be proven and every dispatch fence is retained",
                    attempt.Id);
                return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
            }

            // Idle backend, every exact identity was authoritatively absent.
            return (BackendReconciliationOutcome.AbsentFromBackend, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(
                ex,
                "[Reconciliation] Backend query failed for printer {PrinterId} during reconciliation of attempt {AttemptId}",
                attempt.PrinterId, attempt.Id);
            return (BackendReconciliationOutcome.BackendIndeterminate, null, null);
        }
    }

    /// <summary>
    /// Positively matches a printing backend against the identity persisted for this attempt
    /// BEFORE the network call. Any of the backend job id, backend command id or the exact
    /// backend file name is sufficient.
    /// </summary>
    internal static bool MatchesPersistedIdentity(QueueDispatchAttempt attempt, string? currentFile)
    {
        if (string.IsNullOrWhiteSpace(currentFile))
        {
            return false;
        }

        string normalizedCurrent = NormalizeBackendIdentity(currentFile);
        string currentName = Path.GetFileName(normalizedCurrent);
        foreach (string identity in EnumerateBackendFileIdentities(attempt))
        {
            string normalizedIdentity = NormalizeBackendIdentity(identity);
            if (string.Equals(normalizedCurrent, normalizedIdentity, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(currentName, Path.GetFileName(normalizedIdentity), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsActiveState(string? state) =>
        !string.IsNullOrWhiteSpace(state) &&
        state.Trim() is var normalized &&
        (normalized.Equals("printing", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("starting", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("paused", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("heating", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("pausing", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("resuming", StringComparison.OrdinalIgnoreCase));

    internal static bool IsExplicitlyIdleOrTerminalState(string? state) =>
        !string.IsNullOrWhiteSpace(state) &&
        state.Trim() is var normalized &&
        (normalized.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("ready", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("standby", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("operational", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("complete", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("finished", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("stopped", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("cancelled", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("canceled", StringComparison.OrdinalIgnoreCase) ||
         normalized.Equals("failed", StringComparison.OrdinalIgnoreCase));

    private static string NormalizeBackendIdentity(string value) =>
        value.Trim().Replace('\\', '/').TrimStart('/');

    private static bool MatchesHistoryIdentity(
        QueueDispatchAttempt attempt,
        HistoryJob history)
    {
        if (!string.IsNullOrWhiteSpace(attempt.BackendJobId))
        {
            return string.Equals(
                history.JobId,
                attempt.BackendJobId,
                StringComparison.Ordinal);
        }

        return EnumerateBackendFileIdentities(attempt).Any(identity =>
            string.Equals(
                Path.GetFileName(NormalizeBackendIdentity(history.Filename)),
                Path.GetFileName(NormalizeBackendIdentity(identity)),
                StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Selects the history entry attributable to <paramref name="attempt"/>. Exact backend job
    /// ids match as before. Without one, same-name entries that clearly predate the claim (by more
    /// than <see cref="UncertainStartCreditMargin"/>) are ignored; any remaining entry without a
    /// start time or within the margin of the claim, or more than one remaining entry, makes the
    /// attribution ambiguous and returns <see langword="false"/>.
    /// </summary>
    private static bool TrySelectHistoryMatch(
        QueueDispatchAttempt attempt,
        IEnumerable<HistoryJob> jobs,
        out HistoryJob? match)
    {
        if (!string.IsNullOrWhiteSpace(attempt.BackendJobId))
        {
            match = jobs.FirstOrDefault(candidate => MatchesHistoryIdentity(attempt, candidate));
            return true;
        }

        double claimedAtSeconds = ClaimedAtUnixSeconds(attempt);
        double marginSeconds = UncertainStartCreditMargin.TotalSeconds;
        List<HistoryJob> candidates = jobs
            .Where(candidate => MatchesHistoryIdentity(attempt, candidate))
            .Where(candidate => !(candidate.StartTime > 0 && candidate.StartTime < claimedAtSeconds - marginSeconds))
            .ToList();

        match = null;
        if (candidates.Any(candidate =>
                candidate.StartTime <= 0 ||
                double.IsNaN(candidate.StartTime) ||
                candidate.StartTime <= claimedAtSeconds + marginSeconds) ||
            candidates.Count > 1)
        {
            return false;
        }

        match = candidates.SingleOrDefault();
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> only when the backend reports reliable wall-clock job
    /// elapsed telemetry (<see cref="PrinterStatusDto.ActiveJobElapsedSeconds"/>) paired with the
    /// observation time, and the implied job start is later than the claim plus
    /// <see cref="UncertainStartCreditMargin"/>.
    /// </summary>
    private static bool ActiveJobProvablyStartedAfterClaim(
        QueueDispatchAttempt attempt,
        PrinterStatusDto status,
        out DateTime? estimatedStartUtc)
    {
        estimatedStartUtc = null;
        if (status.ObservationStartedAtUtc is not DateTime observedAt ||
            status.ActiveJobElapsedSeconds is not double elapsedSeconds ||
            !double.IsFinite(elapsedSeconds) ||
            elapsedSeconds < 0 ||
            elapsedSeconds > TimeSpan.MaxValue.TotalSeconds / 2)
        {
            return false;
        }

        DateTime observedAtUtc = NormalizeUtc(observedAt);
        DateTime estimate;
        try
        {
            estimate = observedAtUtc - TimeSpan.FromSeconds(elapsedSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        estimatedStartUtc = estimate;
        return estimate <= observedAtUtc &&
            estimate > NormalizeUtc(attempt.ClaimedAtUtc) + UncertainStartCreditMargin;
    }

    private static double ClaimedAtUnixSeconds(QueueDispatchAttempt attempt) =>
        new DateTimeOffset(NormalizeUtc(attempt.ClaimedAtUtc)).ToUnixTimeMilliseconds() / 1000d;

    private static bool MatchesExcludedHistoryIdentity(
        QueueDispatchAttempt attempt,
        HistoryExcludedEntryEvidence evidence)
    {
        if (!string.IsNullOrWhiteSpace(attempt.BackendJobId) &&
            !string.IsNullOrWhiteSpace(evidence.BackendJobId))
        {
            return string.Equals(
                evidence.BackendJobId,
                attempt.BackendJobId,
                StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(evidence.Filename))
        {
            return false;
        }

        if (evidence.StartTime is > 0 &&
            evidence.StartTime.Value < ClaimedAtUnixSeconds(attempt) - UncertainStartCreditMargin.TotalSeconds)
        {
            // Clearly pre-claim: a same-name file from an earlier print is not this attempt.
            return false;
        }

        return EnumerateBackendFileIdentities(attempt).Any(identity =>
            string.Equals(
                Path.GetFileName(NormalizeBackendIdentity(evidence.Filename)),
                Path.GetFileName(NormalizeBackendIdentity(identity)),
                StringComparison.OrdinalIgnoreCase));
    }

    internal static BackendReconciliationOutcome ClassifyHistoryOutcome(
        QueueDispatchAttempt attempt,
        HistoryJob history,
        bool allowMissingStartTime = false)
    {
        double claimSecond = Math.Floor(ClaimedAtUnixSeconds(attempt));
        bool missingStart = history.StartTime.Equals(0d);
        if (!double.IsFinite(history.StartTime) ||
            (missingStart ? !allowMissingStartTime : history.StartTime < claimSecond) ||
            (history.EndTime is > 0 && history.EndTime < claimSecond))
        {
            return BackendReconciliationOutcome.BackendIndeterminate;
        }

        string status = history.Status.Trim()
            .Replace("-", "_", StringComparison.Ordinal)
            .Replace(" ", "_", StringComparison.Ordinal)
            .ToLowerInvariant();
        return status switch
        {
            "completed" or "complete" or "finished" or "success" or "succeeded" =>
                BackendReconciliationOutcome.CompletedOnBackend,
            "cancelled" or "canceled" or "cancel" or "aborted" or "stopped" =>
                BackendReconciliationOutcome.CancelledOnBackend,
            "failed" or "error" or "klippy_shutdown" or "shutdown" or
                "klippy_disconnect" or "server_exit" or "interrupted" =>
                BackendReconciliationOutcome.FailedOnBackend,
            _ => BackendReconciliationOutcome.BackendIndeterminate,
        };
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    private static IEnumerable<string> EnumerateBackendFileIdentities(
        QueueDispatchAttempt attempt)
    {
        if (!string.IsNullOrWhiteSpace(attempt.BackendFileIdentity))
        {
            yield return attempt.BackendFileIdentity;
        }

        if (!string.IsNullOrWhiteSpace(attempt.BackendFileName))
        {
            yield return attempt.BackendFileName;
        }

        if (!string.IsNullOrWhiteSpace(attempt.BackendCorrelationId))
        {
            yield return attempt.BackendCorrelationId;
        }
    }

    private sealed record FinalizedBackendControlIntent(
        QueueDispatchOutbox Command,
        string Operation);

    internal enum BackendReconciliationOutcome
    {
        /// <summary>The backend is actively printing (or historically ran) the reconciled job.</summary>
        ActiveOnBackend,

        /// <summary>The backend is idle and exact history proves the job ran.</summary>
        CompletedOnBackend,

        /// <summary>The backend is idle and exact history proves the job failed.</summary>
        FailedOnBackend,

        /// <summary>The backend is idle and exact history proves the job was cancelled.</summary>
        CancelledOnBackend,

        /// <summary>The backend is idle and has no record of the job across all known identities.</summary>
        AbsentFromBackend,

        /// <summary>
        /// One qualifying idle + no-current-job observation on a provider without history.
        /// Never acted on directly; folded into the persisted idle-absence window.
        /// </summary>
        IdleAbsenceObserved,

        /// <summary>
        /// The backend is unreachable, errored, or is printing something that cannot be
        /// positively matched. The lease MUST be retained.
        /// </summary>
        BackendIndeterminate,
    }
}
