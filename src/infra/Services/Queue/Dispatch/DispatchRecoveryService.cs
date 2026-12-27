using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Farm.Infrastructure.Services.Queue.Dispatch;

/// <summary>Body of <c>POST /api/dispatch/{printerId}/reconciliation/recover</c>.</summary>
public sealed class DispatchRecoveryRequest
{
    public Guid? DispatchAttemptId { get; set; }

    public long? ClaimRevision { get; set; }

    public bool? PhysicalCheckConfirmed { get; set; }

    /// <summary>For a disconnected claim, the check was on the original device, not its replacement.</summary>
    public bool OriginalPrinterCheckConfirmed { get; set; }

    /// <summary>
    /// Required when the server has no evidence that the start sender has settled: the operator
    /// additionally asserts the sending process is stopped or isolated from the printer.
    /// </summary>
    public bool? SenderIsolationConfirmed { get; set; }

    /// <summary>The operator verified that this particular copy physically finished.</summary>
    public bool CompletedPrintConfirmed { get; set; }

    public string? Note { get; set; }

    /// <summary>Client-reported assertion time. Recorded but never trusted.</summary>
    public DateTime? ClientReportedAtUtc { get; set; }
}

/// <summary>Body of <c>POST /api/dispatch/{printerId}/reconciliation/confirm-started</c>.</summary>
public sealed class DispatchConfirmStartedRequest
{
    public Guid? DispatchAttemptId { get; set; }

    public long? ClaimRevision { get; set; }

    /// <summary>Client-reported assertion time. Recorded but never trusted.</summary>
    public DateTime? ClientReportedAtUtc { get; set; }
}

/// <summary>HTTP-shaped result so exact replays return the stored status, ETag, and body.</summary>
public sealed record DispatchRecoveryResult(int StatusCode, string? ETag, string BodyJson);

/// <summary>Redacted immutable recovery-evidence record.</summary>
public sealed class DispatchRecoveryAuditDto
{
    public Guid AuditId { get; set; }

    public Guid PrinterId { get; set; }

    public Guid? JobId { get; set; }

    public Guid DispatchAttemptId { get; set; }

    public long ClaimRevision { get; set; }

    public string PriorOutcome { get; set; } = string.Empty;

    public string ActorId { get; set; } = string.Empty;

    public DateTime ActorRecordedAtUtc { get; set; }

    public DateTime ServerRecordedAtUtc { get; set; }

    public int AssertionVersion { get; set; }

    public bool CompletedPrintConfirmed { get; set; }

    public bool PhysicalCheckConfirmed { get; set; }

    public bool OriginalPrinterCheckConfirmed { get; set; }

    public bool SenderIsolationConfirmed { get; set; }

    /// <summary>The operator confirmed the printer is running this print (not independently verified).</summary>
    public bool ActivePrintConfirmed { get; set; }

    public DateTime? SenderSettledAtUtc { get; set; }

    public string? Note { get; set; }

    public string? CorrelationId { get; set; }

    public string Transition { get; set; } = string.Empty;
}

/// <summary>Operator recovery for indeterminate starts and disconnected active print owners.</summary>
public interface IDispatchRecoveryService
{
    /// <summary>Reads the printer-scoped reconciliation resource.</summary>
    Task<DispatchRecoveryResult> GetReconciliationAsync(
        Guid printerId,
        bool recoveryPermission,
        CancellationToken ct);

    /// <summary>Applies an idempotent, revision-fenced operator recovery assertion.</summary>
    Task<DispatchRecoveryResult> RecoverAsync(
        Guid printerId,
        string actorSubject,
        long expectedStateRevision,
        string ifMatch,
        string idempotencyKey,
        DispatchRecoveryRequest request,
        string? correlationId,
        CancellationToken ct);

    /// <summary>
    /// Records the operator's confirmation that the printer is running this claim's print and,
    /// when a fresh status read shows that file printing, advances the job to Printing.
    /// </summary>
    Task<DispatchRecoveryResult> ConfirmStartedAsync(
        Guid printerId,
        string actorSubject,
        long expectedStateRevision,
        string idempotencyKey,
        DispatchConfirmStartedRequest request,
        string? correlationId,
        CancellationToken ct);

    /// <summary>Returns the redacted journal record, or <see langword="null"/> when absent.</summary>
    Task<DispatchRecoveryAuditDto?> GetAuditAsync(Guid printerId, Guid auditId, CancellationToken ct);

    /// <summary>Clears the post-recovery operator block so the job can dispatch normally.</summary>
    Task<DispatchRecoveryResult> ClearRecoveryBlockAsync(
        Guid jobId,
        string actorSubject,
        long expectedJobRevision,
        CancellationToken ct);
}

/// <summary>
/// Implements the documented escape hatch: an explicit, authorized operator assertion (recorded
/// as an unverified attestation, not as proof of a physical check) is the only way to close an indeterminate claim. The journal row and the single
/// recovery transition commit atomically; denied decisions are journaled and replayable.
/// </summary>
public sealed class DispatchRecoveryService(
    AppDbContext db,
    IDbOutboxSequenceAllocator sequenceAllocator,
    IOptions<DispatchEscalationOptions> escalationOptions,
    TimeProvider timeProvider,
    ILogger<DispatchRecoveryService> logger,
    IPrintersService? printersService = null,
    IPrinterStatusCacheReader? statusCache = null) : IDispatchRecoveryService
{
    /// <summary>Version of the operator assertion text accepted by this server.</summary>
    public const int AssertionVersion = 1;
    private const int FinishedCopyAssertionVersion = 2;
    private const int OriginalPrinterAssertionVersion = 3;
    private const int OriginalPrinterFinishedCopyAssertionVersion = 4;
    private const int ActivePrintAssertionVersion = 5;

    /// <summary>
    /// Upper bound for the fresh status read behind an operator start confirmation. Kept well under
    /// the browser's per-request budget so the snapshot and commit finish before the UI gives up.
    /// </summary>
    internal static readonly TimeSpan ConfirmStatusTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Maximum operator note length.</summary>
    public const int MaxNoteLength = 1000;

    public const string TransitionAccepted = "accepted";
    public const string TransitionRejectedStale = "rejected_stale";
    public const string TransitionRejectedNotIndeterminate = "rejected_not_indeterminate";
    public const string TransitionRejectedSenderLive = "rejected_sender_live";
    private const string OriginalPrinterCheckRequired = "rejected_original_printer_check_required";
    public const string TransitionRejectedSenderIsolationRequired =
        "rejected_sender_isolation_required";

    public const string TransitionRejectedNotPrintingMatch = "rejected_not_printing_match";
    public const string TransitionRejectedPrinterChanged = "rejected_printer_changed";

    private const string RecoverRoute = "POST /api/dispatch/{printerId}/reconciliation/recover";
    private const string ConfirmStartedRoute = "POST /api/dispatch/{printerId}/reconciliation/confirm-started";
    private const string StartBarrierOperation = "start";
    private const string OutcomeUnknownFailureCode = "backend_outcome_unknown";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly QueueOutboxEventStatus[] PendingOutboxStatuses =
        [QueueOutboxEventStatus.Pending, QueueOutboxEventStatus.Processing];

    /// <inheritdoc />
    public async Task<DispatchRecoveryResult> GetReconciliationAsync(
        Guid printerId,
        bool recoveryPermission,
        CancellationToken ct)
    {
        Printer? printer = await db.Printers
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == printerId, ct);
        if (printer is null)
        {
            return Error(404, "printer_not_found");
        }

        PrinterDispatchState? state = await db.PrinterDispatchStates
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.PrinterId == printerId, ct);
        QueueDispatchAttempt? attempt = state?.ActiveDispatchAttemptId is Guid attemptId
            ? await db.QueueDispatchAttempts
                .AsNoTracking()
                .Include(candidate => candidate.PrintJob)
                .FirstOrDefaultAsync(candidate => candidate.Id == attemptId, ct)
            : null;
        Guid? lastAuditId = await LatestAcceptedAuditIdAsync(printerId, ct);
        bool recoverable = IsIndeterminate(state, attempt) || IsDisconnectedOwner(printer, state, attempt);
        string? printingMatch = CanOfferConfirmStarted(printer, state, attempt)
            ? PrintingMatchFileName(statusCache?.GetStatus(printerId), attempt!)
            : null;
        object body = BuildResource(printer, state, recoverable ? attempt : null, recoveryPermission, lastAuditId, printingMatch);
        return new DispatchRecoveryResult(200, StateETag(state), Serialize(body));
    }

    /// <inheritdoc />
    public async Task<DispatchRecoveryResult> RecoverAsync(
        Guid printerId,
        string actorSubject,
        long expectedStateRevision,
        string ifMatch,
        string idempotencyKey,
        DispatchRecoveryRequest request,
        string? correlationId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorSubject);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        if (request.DispatchAttemptId is not Guid attemptId || attemptId == Guid.Empty ||
            request.ClaimRevision is not long claimRevision || claimRevision < 1 ||
            request.PhysicalCheckConfirmed is null)
        {
            return Error(400, "invalid_request", "dispatchAttemptId, claimRevision, and physicalCheckConfirmed are required.");
        }

        if (request.PhysicalCheckConfirmed != true)
        {
            return Error(400, "physical_check_required", "The operator must confirm the physical check.");
        }

        string? note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > MaxNoteLength })
        {
            return Error(400, "note_too_long", $"note must be at most {MaxNoteLength} characters.");
        }

        bool senderIsolationConfirmed = request.SenderIsolationConfirmed == true;
        DateTime? clientReportedAtUtc = NormalizeUtc(request.ClientReportedAtUtc);

        // The fingerprint covers the request body only. If-Match is a precondition header: an
        // exact replay resolves before ETag checks, so it must not change the fingerprint.
        string scopeHash = Sha256Hex(string.Join('\n', actorSubject, RecoverRoute, printerId.ToString("D"), idempotencyKey));
        string reportedToken = clientReportedAtUtc is DateTime reportedAt
            ? reportedAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        string assertions = (request.CompletedPrintConfirmed ? "\ncompleted=true" : string.Empty) +
            (request.OriginalPrinterCheckConfirmed ? "\noriginalPrinter=true" : string.Empty);
        string fingerprint = Sha256Hex(string.Join(
            '\n',
            attemptId.ToString("D"),
            claimRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "physical=true",
            senderIsolationConfirmed ? "isolation=true" : "isolation=false",
            note ?? string.Empty,
            "reported=" + reportedToken + assertions));

        DispatchRecoveryResult? replay = await TryReplayAsync(scopeHash, fingerprint, ct);
        if (replay is not null)
        {
            return replay;
        }

        try
        {
            return await DecideAsync(
                printerId,
                actorSubject,
                expectedStateRevision,
                attemptId,
                claimRevision,
                senderIsolationConfirmed,
                request.CompletedPrintConfirmed,
                request.OriginalPrinterCheckConfirmed,
                note,
                clientReportedAtUtc,
                correlationId,
                scopeHash,
                fingerprint,
                ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // A concurrent writer (reconciler, consumer, or another operator) changed the fenced
            // rows between our read and commit. Nothing was committed; ownership is unchanged.
            logger.LogInformation(ex, "dispatch_recovery_concurrency_conflict printer={PrinterId} attempt={AttemptId}", printerId, attemptId);
            db.ChangeTracker.Clear();
            return Error(412, TransitionRejectedStale, "The claim changed; refresh and retry with a new Idempotency-Key.");
        }
        catch (DbUpdateException ex)
        {
            // Most likely a concurrent request with the same idempotency scope won the unique
            // index race. Resolve by replaying the committed decision.
            db.ChangeTracker.Clear();
            DispatchRecoveryResult? raced = await TryReplayAsync(scopeHash, fingerprint, ct);
            if (raced is not null)
            {
                return raced;
            }

            logger.LogError(ex, "dispatch_recovery_persist_failed printer={PrinterId} attempt={AttemptId}", printerId, attemptId);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<DispatchRecoveryResult> ConfirmStartedAsync(
        Guid printerId,
        string actorSubject,
        long expectedStateRevision,
        string idempotencyKey,
        DispatchConfirmStartedRequest request,
        string? correlationId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorSubject);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        if (request.DispatchAttemptId is not Guid attemptId || attemptId == Guid.Empty ||
            request.ClaimRevision is not long claimRevision || claimRevision < 1)
        {
            return Error(400, "invalid_request", "dispatchAttemptId and claimRevision are required.");
        }

        DateTime? clientReportedAtUtc = NormalizeUtc(request.ClientReportedAtUtc);
        string scopeHash = Sha256Hex(string.Join('\n', actorSubject, ConfirmStartedRoute, printerId.ToString("D"), idempotencyKey));
        string fingerprint = Sha256Hex(string.Join(
            '\n',
            attemptId.ToString("D"),
            claimRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "active=true",
            "reported=" + (clientReportedAtUtc?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)));

        DispatchRecoveryResult? replay = await TryReplayAsync(scopeHash, fingerprint, ct);
        if (replay is not null)
        {
            return replay;
        }

        // Read the printer outside the lock; the decision below re-checks every fence. The endpoint
        // is captured first so the decision can prove this read reached the claimed printer.
        ControlPrinterSnapshot? probe = await ControlPrinterSnapshot.ReadAsync(db, printerId, ct);
        PrinterStatusDto? status = null;
        if (printersService is not null)
        {
            using var timeout = new CancellationTokenSource(ConfirmStatusTimeout, timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                status = await printersService.GetStatusDtoAsync(printerId, linked.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                status = null;
            }
            catch (KeyNotFoundException)
            {
                status = null;
            }
        }

        try
        {
            return await DecideConfirmStartedAsync(
                printerId, actorSubject, expectedStateRevision, attemptId, claimRevision, status, probe,
                clientReportedAtUtc, correlationId, scopeHash, fingerprint, ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            logger.LogInformation(ex, "dispatch_confirm_started_concurrency_conflict printer={PrinterId} attempt={AttemptId}", printerId, attemptId);
            db.ChangeTracker.Clear();
            return Error(412, TransitionRejectedStale, "The claim changed; refresh and retry with a new Idempotency-Key.");
        }
        catch (DbUpdateException ex)
        {
            db.ChangeTracker.Clear();
            DispatchRecoveryResult? raced = await TryReplayAsync(scopeHash, fingerprint, ct);
            if (raced is not null)
            {
                return raced;
            }

            logger.LogError(ex, "dispatch_confirm_started_persist_failed printer={PrinterId} attempt={AttemptId}", printerId, attemptId);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<DispatchRecoveryAuditDto?> GetAuditAsync(Guid printerId, Guid auditId, CancellationToken ct)
    {
        DispatchRecoveryJournalEntry? entry = await db.DispatchRecoveryJournalEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == auditId && candidate.PrinterId == printerId, ct);
        return entry is null ? null : ToAuditDto(entry);
    }

    /// <inheritdoc />
    public async Task<DispatchRecoveryResult> ClearRecoveryBlockAsync(
        Guid jobId,
        string actorSubject,
        long expectedJobRevision,
        CancellationToken ct)
    {
        PrintJob? job = await db.PrintJobs.FirstOrDefaultAsync(candidate => candidate.Id == jobId, ct);
        if (job is null)
        {
            return Error(404, "job_not_found");
        }

        if (job.Status != PrintJobStatus.Queued ||
            job.BlockedReasonCode != JobBlockedReasonCode.OperatorRecoveryRequired)
        {
            return Error(409, "job_not_recovery_blocked", "The job is not blocked by an operator recovery.");
        }

        if (job.Revision != expectedJobRevision)
        {
            return Error(412, "job_revision_conflict", "The job changed; refresh and retry.");
        }

        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        string? priorDetail = job.BlockedReasonJson;
        job.BlockedReasonCode = null;
        job.BlockedReasonJson = null;
        job.UpdatedAt = now;
        _ = QueueAuditWriter.Add(
            db,
            actorSubject,
            QueueAuditOperations.Reconciliation,
            QueueAuditOutcomes.Success,
            nameof(PrintJob),
            resourceId: job.Id,
            printerId: job.AssignedPrinterId,
            printJobId: job.Id,
            reasonCode: "operator_recovery_cleared");
        await DispatchClaimService.AddLifecycleOutboxEventAsync(
            db,
            sequenceAllocator,
            DispatchClaimService.EventTypeDispatchRecoveryCleared,
            aggregateId: job.Id,
            printerId: job.AssignedPrinterId,
            attemptId: null,
            aggregateRowVersion: job.RowVersion,
            failureCode: null,
            payloadJson: JsonSerializer.Serialize(new { jobId = job.Id, printerId = job.AssignedPrinterId, priorDetail }, JsonOptions),
            ct,
            timeProvider: timeProvider);
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return Error(412, "job_revision_conflict", "The job changed; refresh and retry.");
        }

        return new DispatchRecoveryResult(
            200,
            RevisionETag.EncodeQuoted(job.Revision),
            Serialize(new { jobId = job.Id, status = job.Status, blockedReasonCode = (string?)null, revision = job.Revision }));
    }

    private async Task<DispatchRecoveryResult> DecideAsync(
        Guid printerId,
        string actorSubject,
        long expectedStateRevision,
        Guid attemptId,
        long claimRevision,
        bool senderIsolationConfirmed,
        bool completedPrintConfirmed,
        bool originalPrinterCheckConfirmed,
        string? note,
        DateTime? clientReportedAtUtc,
        string? correlationId,
        string scopeHash,
        string fingerprint,
        CancellationToken ct)
    {
        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        await BackendControlCommandConsumerService.LockPrinterAsync(db, printerId, ct);
        Printer? printer = await db.Printers
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == printerId, ct);
        PrinterDispatchState? state = await db.PrinterDispatchStates
            .FirstOrDefaultAsync(candidate => candidate.PrinterId == printerId, ct);
        QueueDispatchAttempt? attempt = await db.QueueDispatchAttempts
            .Include(candidate => candidate.PrintJob)
            .FirstOrDefaultAsync(candidate => candidate.Id == attemptId, ct);

        var journal = new DispatchRecoveryJournalEntry
        {
            Id = Guid.NewGuid(),
            PrinterId = printerId,
            PrintJobId = attempt?.PrinterId == printerId ? attempt.PrintJobId : null,
            DispatchAttemptId = attemptId,
            ClaimRevision = claimRevision,
            PriorOutcome = attempt?.PrinterId == printerId ? attempt.Outcome.ToString() : "NotFound",
            ActorSubject = Truncate(actorSubject, 256),
            ActorRecordedAtUtc = now,
            ClientReportedAtUtc = clientReportedAtUtc,
            AssertionVersion = (originalPrinterCheckConfirmed, completedPrintConfirmed) switch
            {
                (true, true) => OriginalPrinterFinishedCopyAssertionVersion,
                (true, false) => OriginalPrinterAssertionVersion,
                (false, true) => FinishedCopyAssertionVersion,
                _ => AssertionVersion,
            },
            PhysicalCheckConfirmed = true,
            SenderIsolationConfirmed = senderIsolationConfirmed,
            SenderSettledAtUtc = attempt?.PrinterId == printerId ? attempt.BackendSenderSettledAtUtc : null,
            Note = note,
            CorrelationId = correlationId is null ? null : Truncate(correlationId, 128),
            ReplayScopeHash = scopeHash,
            RequestFingerprint = fingerprint,
        };

        bool disconnected = IsDisconnectedOwner(printer, state, attempt);
        if (printer is null || state is null || attempt is null ||
            attempt.PrinterId != printerId || (!disconnected && !IsIndeterminate(state, attempt)))
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedNotIndeterminate,
                409,
                StateETag(state),
                new { error = TransitionRejectedNotIndeterminate, detail = "The dispatch attempt is not the printer's current indeterminate claim.", recoveryAuditId = journal.Id },
                evidence: null,
                ct);
        }

        if (state.Revision != expectedStateRevision || attempt.Revision != claimRevision)
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedStale,
                412,
                StateETag(state),
                new { error = TransitionRejectedStale, detail = "The claim revision is stale; refresh and retry with a new Idempotency-Key.", recoveryAuditId = journal.Id },
                evidence: null,
                ct);
        }

        string? liveSender = await FindLiveSenderAsync(state, attempt, ct);
        if (disconnected && (PrinterDirectControl.HasLiveSender(printerId) ||
            await BackendControlCommandConsumerService.HasRecentSenderAsync(db, attempt, now, ct)))
        {
            liveSender = "direct_control_in_flight";
        }

        if (liveSender is not null)
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedSenderLive,
                409,
                StateETag(state),
                new { error = TransitionRejectedSenderLive, detail = "A start or control sender for this attempt may still be live.", liveSender, recoveryAuditId = journal.Id },
                evidence: new { liveSender },
                ct);
        }

        if (disconnected && !originalPrinterCheckConfirmed)
        {
            return await CommitDecisionAsync(transaction, journal, OriginalPrinterCheckRequired, 409, StateETag(state),
                new { error = OriginalPrinterCheckRequired, detail = "Check the original printer, not its replacement.", recoveryAuditId = journal.Id },
                evidence: null, ct);
        }

        if ((disconnected || attempt.BackendSenderSettledAtUtc is null) && !senderIsolationConfirmed)
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedSenderIsolationRequired,
                409,
                StateETag(state),
                new { error = TransitionRejectedSenderIsolationRequired, detail = "Confirm all senders are stopped or isolated from the original printer.", recoveryAuditId = journal.Id },
                evidence: null,
                ct);
        }

        PrintJob? job = attempt.PrintJob;
        if (completedPrintConfirmed && !CanMarkFinished(job, printerId, disconnected))
        {
            return await CommitDecisionAsync(transaction, journal, TransitionRejectedStale, 412, StateETag(state),
                new { error = TransitionRejectedStale, detail = "This copy is no longer waiting for completion.", recoveryAuditId = journal.Id },
                evidence: null, ct);
        }

        object evidence = completedPrintConfirmed
            ? new { operatorConfirmedCompleted = true, prior = BuildEvidence(attempt) }
            : BuildEvidence(attempt);
        int deadLetteredStart = await DeadLetterStartCommandsAsync(attempt, now, ct);
        int supersededControl = await SupersedeControlCommandsAsync(attempt, now, ct);
        await RejectBedClearCommandAsync(attempt.Id, now, ct);

        attempt.Outcome = DispatchAttemptOutcome.OperatorRecovered;
        attempt.RequiresReconciliation = false;
        attempt.IsRetryable = false;
        attempt.BackendCallPhase = DispatchBackendCallPhase.Terminal;
        attempt.TerminalAtUtc = now;
        attempt.ErrorCode = "operator_recovery";
        attempt.ErrorDetail = completedPrintConfirmed
            ? "Operator confirmed this copy finished; PrintFarmer did not independently verify completion."
            : "Operator asserted the job is not printing; PrintFarmer did not independently verify printer state.";
        attempt.UpdatedAtUtc = now;

        if (job is not null && (job.Status == PrintJobStatus.Starting || disconnected))
        {
            PrintJobStatus priorStatus = job.Status;
            DateTime? priorStart = job.ActualStartTime;

            // Keep the immutable assignment and any still-available queue position.
            if (completedPrintConfirmed)
            {
                job.CompletedCopies++;
            }

            if (completedPrintConfirmed && job.CompletedCopies == job.Copies)
            {
                job.Status = PrintJobStatus.Completed;
                job.ActualEndTime = now;
                job.ActiveExternalPrinterId = null;
                job.FailureReason = null;
                job.BlockedReasonCode = null;
                job.BlockedReasonJson = null;
            }
            else
            {
                if (disconnected)
                {
                    await QueuePositionAllocator.EnsureAvailableAsync(db, job, printerId, ct);
                }

                job.Status = PrintJobStatus.Queued;
                job.ActualStartTime = null;
                job.BlockedReasonCode = JobBlockedReasonCode.OperatorRecoveryRequired;
                job.BlockedReasonJson = JsonSerializer.Serialize(
                    new { dispatchAttemptId = attempt.Id, recoveryAuditId = journal.Id },
                    JsonOptions);
            }

            job.UpdatedAt = now;
            var transition = new JobStateHistory
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                FromState = priorStatus.ToString(),
                ToState = job.Status.ToString(),
                TransitionedAtUtc = now,
                CreatedAt = now,
                Notes = $"Operator recovery {journal.Id:D}: {(completedPrintConfirmed ? "copy confirmed finished" : "job reported not printing")} (not independently verified).",
            };
            if (disconnected)
            {
                AbortHistoryProtection.RetireOccurrence(transition, job, attempt, priorStart, null, attempt.PrinterEndpointHashAtClaim);
            }

            db.JobStateHistories.Add(transition);
        }

        state.ActiveJobId = null;
        state.ActiveDispatchAttemptId = null;
        ClearStartBarrier(state, attempt.Id);

        // The physical check closes this claim; it is not clearance to start the next job.
        ClearAcknowledgement(state);
        state.BedPreConfirmed = false;
        if (disconnected)
        {
            state.InvalidateBedClearance(now);
        }

        state.AutoDispatchState = AutoDispatchState.PendingReady;
        state.QueueRevision++;

        _ = QueueAuditWriter.Add(
            db,
            actorSubject,
            QueueAuditOperations.Reconciliation,
            QueueAuditOutcomes.Success,
            attempt.PrintJobId is null ? nameof(Printer) : nameof(PrintJob),
            resourceId: attempt.PrintJobId ?? (Guid?)attempt.PrinterId,
            printerId: attempt.PrinterId,
            printJobId: attempt.PrintJobId,
            dispatchAttemptId: attempt.Id,
            reasonCode: "operator_recovery",
            detail: new { recoveryAuditId = journal.Id });

        if (job is not null)
        {
            if (completedPrintConfirmed)
            {
                string eventType = job.Status == PrintJobStatus.Completed
                    ? DispatchClaimService.EventTypeJobCompleted
                    : DispatchClaimService.EventTypeJobCopyCompleted;
                await DispatchClaimService.AddLifecycleOutboxEventAsync(
                    db, sequenceAllocator, eventType, job.Id, attempt.PrinterId, attempt.Id, job.RowVersion,
                    failureCode: null,
                    payloadJson: QueueLifecycleEventWriter.BuildTerminalPayload(
                        job.Id, attempt.PrinterId, attempt.Id, job.Status.ToString(),
                        job.JobKind?.ToString() ?? nameof(JobKind.Standard), failureCode: null),
                    ct, timeProvider: timeProvider);
            }

            await DispatchClaimService.AddLifecycleOutboxEventAsync(
                db,
                sequenceAllocator,
                DispatchClaimService.EventTypeDispatchOperatorRecovered,
                aggregateId: job.Id,
                printerId: attempt.PrinterId,
                attemptId: attempt.Id,
                aggregateRowVersion: job.RowVersion,
                failureCode: "operator_recovery",
                payloadJson: JsonSerializer.Serialize(
                    new { jobId = job.Id, printerId = attempt.PrinterId, attemptId = attempt.Id, recoveryAuditId = journal.Id },
                    JsonOptions),
                ct,
                timeProvider: timeProvider);
        }

        long nextStateRevision = state.Revision + 1;
        object resource = BuildResource(printer, state, indeterminate: null, recoveryPermission: true, lastAuditId: journal.Id);
        logger.LogWarning(
            "dispatch_operator_recovery_accepted printer={PrinterId} attempt={AttemptId} job={JobId} audit={AuditId} deadLetteredStart={DeadLetteredStart} supersededControl={SupersededControl}",
            printerId,
            attempt.Id,
            attempt.PrintJobId,
            journal.Id,
            deadLetteredStart,
            supersededControl);
        return await CommitDecisionAsync(
            transaction,
            journal,
            TransitionAccepted,
            200,
            RevisionETag.EncodeQuoted(nextStateRevision),
            resource,
            evidence,
            ct);
    }

    private async Task<DispatchRecoveryResult> DecideConfirmStartedAsync(
        Guid printerId,
        string actorSubject,
        long expectedStateRevision,
        Guid attemptId,
        long claimRevision,
        PrinterStatusDto? status,
        ControlPrinterSnapshot? probe,
        DateTime? clientReportedAtUtc,
        string? correlationId,
        string scopeHash,
        string fingerprint,
        CancellationToken ct)
    {
        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        await BackendControlCommandConsumerService.LockPrinterAsync(db, printerId, ct);
        Printer? printer = await db.Printers
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == printerId, ct);
        PrinterDispatchState? state = await db.PrinterDispatchStates
            .FirstOrDefaultAsync(candidate => candidate.PrinterId == printerId, ct);
        QueueDispatchAttempt? attempt = await db.QueueDispatchAttempts
            .Include(candidate => candidate.PrintJob)
            .FirstOrDefaultAsync(candidate => candidate.Id == attemptId, ct);

        bool owned = attempt?.PrinterId == printerId;
        var journal = new DispatchRecoveryJournalEntry
        {
            Id = Guid.NewGuid(),
            PrinterId = printerId,
            PrintJobId = owned ? attempt!.PrintJobId : null,
            DispatchAttemptId = attemptId,
            ClaimRevision = claimRevision,
            PriorOutcome = owned ? attempt!.Outcome.ToString() : "NotFound",
            ActorSubject = Truncate(actorSubject, 256),
            ActorRecordedAtUtc = now,
            ClientReportedAtUtc = clientReportedAtUtc,
            AssertionVersion = ActivePrintAssertionVersion,
            PhysicalCheckConfirmed = false,
            SenderIsolationConfirmed = false,
            SenderSettledAtUtc = owned ? attempt!.BackendSenderSettledAtUtc : null,
            CorrelationId = correlationId is null ? null : Truncate(correlationId, 128),
            ReplayScopeHash = scopeHash,
            RequestFingerprint = fingerprint,
        };

        PrintJob? job = attempt?.PrintJob;
        if (printer is null || state is null || attempt is null || !owned ||
            !IsConfirmableStart(printer, state, attempt) || job is null)
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedNotIndeterminate,
                409,
                StateETag(state),
                new { error = TransitionRejectedNotIndeterminate, detail = "The dispatch attempt is not the printer's current unconfirmed start.", recoveryAuditId = journal.Id },
                evidence: null,
                ct);
        }

        if (state.Revision != expectedStateRevision || attempt.Revision != claimRevision)
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedStale,
                412,
                StateETag(state),
                new { error = TransitionRejectedStale, detail = "The claim revision is stale; refresh and retry with a new Idempotency-Key.", recoveryAuditId = journal.Id },
                evidence: null,
                ct);
        }

        // The status read must have reached the printer this start was sent to. A replacement printing
        // the same filename is not evidence about the original. The row revision also catches an
        // endpoint that changed and changed back while the read was in flight.
        ControlPrinterSnapshot current = ControlPrinterSnapshot.FromPrinter(printer);
        string currentEndpointHash = current.EndpointHash;
        if (attempt.PrinterEndpointHashAtClaim is null ||
            !string.Equals(attempt.PrinterEndpointHashAtClaim, currentEndpointHash, StringComparison.Ordinal) ||
            probe is null || probe.Revision != current.Revision ||
            !string.Equals(probe.EndpointHash, currentEndpointHash, StringComparison.Ordinal))
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedPrinterChanged,
                409,
                StateETag(state),
                new { error = TransitionRejectedPrinterChanged, detail = "The printer's connection changed since this start was sent.", recoveryAuditId = journal.Id },
                evidence: new { endpointChanged = true },
                ct);
        }

        // A start that has not settled could still arrive after the matching print finishes and begin
        // another copy without a bed-clear check, so its fence stays until settlement. Direct
        // Cancel/Abort senders are checked as disconnected-owner recovery does.
        string? liveSender = await FindLiveSenderAsync(state, attempt, ct);
        if (liveSender is null &&
            (PrinterDirectControl.HasLiveSender(printerId) ||
             await BackendControlCommandConsumerService.HasRecentSenderAsync(db, attempt, now, ct)))
        {
            liveSender = "direct_control_in_flight";
        }

        if (liveSender is null && attempt.BackendSenderSettledAtUtc is null)
        {
            liveSender = "start_sender_unsettled";
        }

        if (liveSender is not null)
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedSenderLive,
                409,
                StateETag(state),
                new { error = TransitionRejectedSenderLive, detail = "A start or control sender for this attempt may still be live.", liveSender, recoveryAuditId = journal.Id },
                evidence: new { liveSender },
                ct);
        }

        string? printingFile = PrintingMatchFileName(status, attempt);
        object statusEvidence = new
        {
            online = status?.IsOnline,
            state = status?.State,
            observedAtUtc = status?.ObservationStartedAtUtc,
            fileMatches = printingFile is not null,
        };
        if (printingFile is null)
        {
            return await CommitDecisionAsync(
                transaction,
                journal,
                TransitionRejectedNotPrintingMatch,
                409,
                StateETag(state),
                new { error = TransitionRejectedNotPrintingMatch, detail = "The printer is not printing this file now.", recoveryAuditId = journal.Id },
                evidence: statusEvidence,
                ct);
        }

        object priorEvidence = BuildEvidence(attempt);
        attempt.Outcome = DispatchAttemptOutcome.Accepted;
        attempt.BackendAcceptedAtUtc ??= now;
        attempt.RequiresReconciliation = false;
        attempt.ErrorCode = null;
        attempt.ErrorDetail = null;
        attempt.BackendCallPhase = DispatchBackendCallPhase.PostAccept;
        attempt.UpdatedAtUtc = now;
        ClearStartBarrier(state, attempt.Id);

        // Closing the claim always changes the state, even when no start barrier was set, so the returned ETag matches the saved revision.
        long nextStateRevision = state.Revision + 1;
        state.Revision = nextStateRevision;

        job.Status = PrintJobStatus.Printing;
        job.UpdatedAt = now;
        db.JobStateHistories.Add(new JobStateHistory
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            FromState = nameof(PrintJobStatus.Starting),
            ToState = nameof(PrintJobStatus.Printing),
            TransitionedAtUtc = now,
            CreatedAt = now,
            Notes = $"Operator recovery {journal.Id:D}: operator confirmed the printer is running this print (not independently verified).",
        });

        BedClearCommandRecord? bedClear = await db.BedClearCommandRecords
            .FirstOrDefaultAsync(record => record.DispatchAttemptId == attempt.Id, ct);
        if (bedClear is not null)
        {
            bedClear.Status = BedClearCommandStatus.Accepted;
            bedClear.UpdatedAtUtc = now;
        }

        List<QueueDispatchOutbox> startCommands = await db.QueueDispatchOutbox
            .Where(command =>
                command.EventType == BedClearAcknowledgementService.BackendStartCommandEventType &&
                PendingOutboxStatuses.Contains(command.Status) &&
                (command.AttemptId == attempt.Id ||
                 (command.AttemptId == null && command.AggregateId == job.Id)))
            .ToListAsync(ct);
        foreach (QueueDispatchOutbox command in startCommands)
        {
            command.AttemptId = attempt.Id;
            command.Status = QueueOutboxEventStatus.Published;
            command.FailureCode = null;
            command.LastError = null;
            command.CompletedAtUtc = now;
            command.RetryAfterUtc = null;
        }

        _ = QueueAuditWriter.Add(
            db,
            actorSubject,
            QueueAuditOperations.Reconciliation,
            QueueAuditOutcomes.Success,
            nameof(PrintJob),
            resourceId: job.Id,
            printerId: printerId,
            printJobId: job.Id,
            dispatchAttemptId: attempt.Id,
            reasonCode: "operator_confirmed_active",
            detail: new { recoveryAuditId = journal.Id, startPathKind = attempt.StartPathKind });

        await DispatchClaimService.AddLifecycleOutboxEventAsync(
            db,
            sequenceAllocator,
            DispatchClaimService.EventTypeReconciliationAccepted,
            aggregateId: job.Id,
            printerId: printerId,
            attemptId: attempt.Id,
            aggregateRowVersion: job.RowVersion,
            failureCode: null,
            payloadJson: JsonSerializer.Serialize(
                new { jobId = job.Id, printerId, attemptId = attempt.Id, startPathKind = attempt.StartPathKind, recoveryAuditId = journal.Id, operatorConfirmed = true },
                JsonOptions),
            ct,
            timeProvider: timeProvider);

        object resource = BuildResource(printer, state, indeterminate: null, recoveryPermission: true, lastAuditId: journal.Id);
        logger.LogWarning(
            "dispatch_operator_confirmed_started printer={PrinterId} attempt={AttemptId} job={JobId} audit={AuditId} senderSettled={SenderSettled}",
            printerId,
            attempt.Id,
            job.Id,
            journal.Id,
            attempt.BackendSenderSettledAtUtc is not null);
        return await CommitDecisionAsync(
            transaction,
            journal,
            TransitionAccepted,
            200,
            RevisionETag.EncodeQuoted(nextStateRevision),
            resource,
            new { operatorConfirmedActive = true, status = statusEvidence, prior = priorEvidence },
            ct);
    }

    private async Task<DispatchRecoveryResult> CommitDecisionAsync(
        QueueOutboxTransactionScope transaction,
        DispatchRecoveryJournalEntry journal,
        string transition,
        int statusCode,
        string? etag,
        object body,
        object? evidence,
        CancellationToken ct)
    {
        string bodyJson = Serialize(body);
        journal.Transition = transition;
        journal.ServerRecordedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        journal.ResponseStatusCode = statusCode;
        journal.ResponseETag = etag;
        journal.ResponseBodyJson = bodyJson;
        journal.EvidenceJson = evidence is null ? null : Truncate(JsonSerializer.Serialize(evidence, JsonOptions), 4000);
        db.DispatchRecoveryJournalEntries.Add(journal);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new DispatchRecoveryResult(statusCode, etag, bodyJson);
    }

    private async Task<DispatchRecoveryResult?> TryReplayAsync(string scopeHash, string fingerprint, CancellationToken ct)
    {
        DispatchRecoveryJournalEntry? prior = await db.DispatchRecoveryJournalEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.ReplayScopeHash == scopeHash, ct);
        if (prior is null)
        {
            return null;
        }

        return string.Equals(prior.RequestFingerprint, fingerprint, StringComparison.Ordinal)
            ? new DispatchRecoveryResult(prior.ResponseStatusCode, prior.ResponseETag, prior.ResponseBodyJson)
            : Error(409, "idempotency_key_reused", "The Idempotency-Key was already used with a different request.");
    }

    /// <summary>
    /// Fail closed: returns a reason when any start or control sender for this attempt may still
    /// be live. Absence of evidence is never treated as cessation.
    /// </summary>
    private async Task<string?> FindLiveSenderAsync(
        PrinterDispatchState state,
        QueueDispatchAttempt attempt,
        CancellationToken ct)
    {
        if (state.PhysicalControlCommandId.HasValue &&
            !(state.PhysicalControlCommandId == attempt.Id &&
              state.PhysicalControlAttemptId == attempt.Id &&
              string.Equals(state.PhysicalControlOperation, StartBarrierOperation, StringComparison.Ordinal)))
        {
            return "physical_control_barrier";
        }

        Guid? jobId = attempt.PrintJobId;
        bool startSenderLive = await db.QueueDispatchOutbox
            .AsNoTracking()
            .AnyAsync(
                command =>
                    command.EventType == BedClearAcknowledgementService.BackendStartCommandEventType &&
                    command.Status == QueueOutboxEventStatus.Processing &&
                    (command.FailureCode == null || command.FailureCode != OutcomeUnknownFailureCode) &&
                    (command.AttemptId == attempt.Id ||
                     (jobId != null && command.AttemptId == null && command.AggregateId == jobId)),
                ct);
        if (startSenderLive)
        {
            return "start_command_processing";
        }

        // Processing observations are receipts, not live hardware senders.
        bool controlSenderLive = await db.QueueDispatchOutbox
            .AsNoTracking()
            .AnyAsync(
                command =>
                    command.EventType == BackendControlCommandConsumerService.EventType &&
                    command.Status == QueueOutboxEventStatus.Processing &&
                    command.AttemptId == attempt.Id,
                ct);
        return controlSenderLive ? "control_command_processing" : null;
    }

    private async Task<int> DeadLetterStartCommandsAsync(QueueDispatchAttempt attempt, DateTime now, CancellationToken ct)
    {
        Guid? jobId = attempt.PrintJobId;
        List<QueueDispatchOutbox> commands = await db.QueueDispatchOutbox
            .Where(command =>
                command.EventType == BedClearAcknowledgementService.BackendStartCommandEventType &&
                PendingOutboxStatuses.Contains(command.Status) &&
                (command.AttemptId == attempt.Id ||
                 (jobId != null && command.AttemptId == null && command.AggregateId == jobId)))
            .ToListAsync(ct);
        foreach (QueueDispatchOutbox command in commands)
        {
            command.AttemptId = attempt.Id;
            command.Status = QueueOutboxEventStatus.DeadLettered;
            command.FailureCode = "operator_recovery";
            command.LastError = "Closed by operator recovery; the start must not be replayed.";
            command.CompletedAtUtc = now;
            command.RetryAfterUtc = null;
        }

        return commands.Count;
    }

    private async Task<int> SupersedeControlCommandsAsync(QueueDispatchAttempt attempt, DateTime now, CancellationToken ct)
    {
        // Pending cancel/abort intents are superseded, never honored: recovery is not a cancel.
        List<QueueDispatchOutbox> commands = await db.QueueDispatchOutbox
            .Where(command => command.AttemptId == attempt.Id)
            .Where(command =>
                (command.EventType == BackendControlCommandConsumerService.EventType &&
                 command.Status == QueueOutboxEventStatus.Pending) ||
                (command.EventType == BackendControlCommandConsumerService.ObservationEventType &&
                 PendingOutboxStatuses.Contains(command.Status)))
            .ToListAsync(ct);
        foreach (QueueDispatchOutbox command in commands)
        {
            if (command.EventType == BackendControlCommandConsumerService.ObservationEventType)
            {
                BackendControlCommandConsumerService.SupersedeObservation(command, now);
                continue;
            }

            command.Status = QueueOutboxEventStatus.DeadLettered;
            command.FailureCode = "superseded_by_operator_recovery";
            command.LastError = "Superseded by operator recovery of the indeterminate claim.";
            command.CompletedAtUtc = now;
            command.RetryAfterUtc = null;
        }

        return commands.Count;
    }

    private async Task RejectBedClearCommandAsync(Guid attemptId, DateTime now, CancellationToken ct)
    {
        BedClearCommandRecord? command = await db.BedClearCommandRecords
            .FirstOrDefaultAsync(record => record.DispatchAttemptId == attemptId, ct);
        if (command is not null &&
            command.Status is not (BedClearCommandStatus.Accepted or BedClearCommandStatus.Rejected or BedClearCommandStatus.Expired))
        {
            command.Status = BedClearCommandStatus.Rejected;
            command.UpdatedAtUtc = now;
        }
    }

    private async Task<Guid?> LatestAcceptedAuditIdAsync(Guid printerId, CancellationToken ct) =>
        await db.DispatchRecoveryJournalEntries
            .AsNoTracking()
            .Where(entry => entry.PrinterId == printerId && entry.Transition == TransitionAccepted)
            .OrderByDescending(entry => entry.ServerRecordedAtUtc)
            .Select(entry => (Guid?)entry.Id)
            .FirstOrDefaultAsync(ct);

    private static bool CanMarkFinished(PrintJob? job, Guid printerId, bool disconnected) =>
        job is not null && (job.Status == PrintJobStatus.Starting || disconnected) && job.AssignedPrinterId == printerId &&
        job.CompletedCopies < job.Copies;

    private static bool IsDisconnectedOwner(Printer? printer, PrinterDispatchState? state, QueueDispatchAttempt? attempt) =>
        printer is not null && state is { PhysicalControlCommandId: null } &&
        attempt is { Outcome: DispatchAttemptOutcome.Accepted, PrintJob.Status: PrintJobStatus.Printing or PrintJobStatus.Paused } &&
        attempt.BackendCallPhase != DispatchBackendCallPhase.Terminal &&
        attempt.PrinterId == printer.Id && state.PrinterId == printer.Id && attempt.PrintJob.AssignedPrinterId == printer.Id &&
        state.ActiveDispatchAttemptId == attempt.Id && state.ActiveJobId == attempt.PrintJobId &&
        !new ControlPrinterSnapshot(printer.Name, printer.ConfigurationRevision,
            ControlPrinterSnapshot.Fingerprint(printer.Backend, printer.BackendPort, printer.ServerUrl), printer.Revision)
            .MatchesTerminalSource(attempt);

    /// <summary>The claim is an unconfirmed start of a queued job on this printer, the only case an operator may confirm.</summary>
    private static bool IsConfirmableStart(Printer printer, PrinterDispatchState state, QueueDispatchAttempt attempt) =>
        IsIndeterminate(state, attempt) && !IsDisconnectedOwner(printer, state, attempt) &&
        attempt.PrintJob is { Status: PrintJobStatus.Starting } job && job.AssignedPrinterId == printer.Id;

    /// <summary>Offers confirmation only when the POST's static fences would pass, so the UI never shows a dead action.</summary>
    private static bool CanOfferConfirmStarted(Printer printer, PrinterDispatchState? state, QueueDispatchAttempt? attempt) =>
        state is not null && attempt is not null && attempt.PrinterId == printer.Id &&
        IsConfirmableStart(printer, state, attempt) && attempt.BackendSenderSettledAtUtc is not null &&
        string.Equals(attempt.PrinterEndpointHashAtClaim, ControlPrinterSnapshot.FromPrinter(printer).EndpointHash, StringComparison.Ordinal);

    internal static bool IsIndeterminate(PrinterDispatchState? state, QueueDispatchAttempt? attempt) =>
        state is not null &&
        attempt is not null &&
        state.PrinterId == attempt.PrinterId &&
        state.ActiveDispatchAttemptId == attempt.Id &&
        state.ActiveJobId == attempt.PrintJobId &&
        attempt.Outcome == DispatchAttemptOutcome.Unknown &&
        attempt.RequiresReconciliation;

    private object BuildResource(
        Printer? printer,
        PrinterDispatchState? state,
        QueueDispatchAttempt? indeterminate,
        bool recoveryPermission,
        Guid? lastAuditId,
        string? printingMatchFileName = null)
    {
        if (indeterminate is null)
        {
            return new
            {
                printerId = printer?.Id ?? state?.PrinterId,
                printerName = printer?.Name,
                hasIndeterminateClaim = false,
                jobId = (Guid?)null,
                dispatchAttemptId = (Guid?)null,
                claimRevision = (long?)null,
                claimAgeSeconds = (long?)null,
                claimedAtUtc = (DateTime?)null,
                lastReconciledAtUtc = (DateTime?)null,
                lastEvidence = (object?)null,
                outcome = (string?)null,
                escalationLevel = nameof(DispatchEscalationLevel.None),
                senderSettled = (bool?)null,
                printingMatchFileName = (string?)null,
                recoveryPermission,
                recoveryAuditId = lastAuditId,
            };
        }

        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        TimeSpan age = now - indeterminate.ClaimedAtUtc;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        bool disconnected = IsDisconnectedOwner(printer, state, indeterminate);
        return new
        {
            printerId = printer?.Id ?? indeterminate.PrinterId,
            printerName = printer?.Name,
            hasIndeterminateClaim = !disconnected,
            requiresOriginalPrinterCheck = disconnected,
            jobId = indeterminate.PrintJobId,
            jobName = indeterminate.PrintJob?.AssignedPrinterId == indeterminate.PrinterId ? indeterminate.PrintJob.Name : null,
            canMarkFinished = CanMarkFinished(indeterminate.PrintJob, indeterminate.PrinterId, disconnected),
            dispatchAttemptId = indeterminate.Id,
            claimRevision = indeterminate.Revision,
            claimAgeSeconds = (long)age.TotalSeconds,
            claimedAtUtc = indeterminate.ClaimedAtUtc,
            lastReconciledAtUtc = indeterminate.LastReconciledAtUtc,
            lastEvidence = BuildEvidence(indeterminate),
            outcome = indeterminate.Outcome.ToString(),
            escalationLevel = escalationOptions.Value.Resolve(age).ToString(),
            senderSettled = indeterminate.BackendSenderSettledAtUtc is not null,
            printingMatchFileName = disconnected ? null : printingMatchFileName,
            recoveryPermission,
            recoveryAuditId = (Guid?)null,
        };
    }

    /// <summary>
    /// The file the printer reports printing when it matches the claim's persisted identity;
    /// otherwise <see langword="null"/>. A name match is a hint for the operator, never proof.
    /// </summary>
    internal static string? PrintingMatchFileName(PrinterStatusDto? status, QueueDispatchAttempt attempt)
    {
        if (status is not { IsOnline: true } || !QueueReconciliationService.IsActiveState(status.State))
        {
            return null;
        }

        string? currentFile = status.FileName ?? status.JobName;
        return currentFile is not null && QueueReconciliationService.MatchesPersistedIdentity(attempt, currentFile)
            ? Path.GetFileName(currentFile.Trim().Replace('\\', '/'))
            : null;
    }

    /// <summary>Redacted evidence: typed codes and timestamps only, never backend payloads or exception text.</summary>
    private static object BuildEvidence(QueueDispatchAttempt attempt) =>
        new
        {
            backendCallPhase = attempt.BackendCallPhase.ToString(),
            errorCode = attempt.ErrorCode,
            startPathKind = attempt.StartPathKind,
            reconciliationCount = attempt.ReconciliationCount,
            backendCallStartedAtUtc = attempt.BackendCallStartedAtUtc,
            backendResponseAtUtc = attempt.BackendResponseAtUtc,
            senderSettledAtUtc = attempt.BackendSenderSettledAtUtc,
            hasBackendJobId = !string.IsNullOrEmpty(attempt.BackendJobId),
        };

    internal static DispatchRecoveryAuditDto ToAuditDto(DispatchRecoveryJournalEntry entry) =>
        new()
        {
            AuditId = entry.Id,
            PrinterId = entry.PrinterId,
            JobId = entry.PrintJobId,
            DispatchAttemptId = entry.DispatchAttemptId,
            ClaimRevision = entry.ClaimRevision,
            PriorOutcome = entry.PriorOutcome,
            ActorId = entry.ActorSubject,
            ActorRecordedAtUtc = entry.ActorRecordedAtUtc,
            ServerRecordedAtUtc = entry.ServerRecordedAtUtc,
            AssertionVersion = entry.AssertionVersion,
            CompletedPrintConfirmed = entry.AssertionVersion is FinishedCopyAssertionVersion or OriginalPrinterFinishedCopyAssertionVersion,
            OriginalPrinterCheckConfirmed = entry.AssertionVersion is OriginalPrinterAssertionVersion or OriginalPrinterFinishedCopyAssertionVersion,
            PhysicalCheckConfirmed = entry.PhysicalCheckConfirmed,
            SenderIsolationConfirmed = entry.SenderIsolationConfirmed,
            ActivePrintConfirmed = entry.AssertionVersion == ActivePrintAssertionVersion,
            SenderSettledAtUtc = entry.SenderSettledAtUtc,
            Note = entry.Note,
            CorrelationId = entry.CorrelationId,
            Transition = entry.Transition,
        };

    private static void ClearStartBarrier(PrinterDispatchState state, Guid attemptId)
    {
        if (state.PhysicalControlCommandId != attemptId ||
            !string.Equals(state.PhysicalControlOperation, StartBarrierOperation, StringComparison.Ordinal))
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

    private static string StateETag(PrinterDispatchState? state) =>
        RevisionETag.EncodeQuoted(Math.Max(1, state?.Revision ?? 1));

    private static DispatchRecoveryResult Error(int statusCode, string error, string? detail = null) =>
        new(statusCode, null, Serialize(new { error, detail }));

    private static string Serialize(object body) => JsonSerializer.Serialize(body, JsonOptions);

    private static DateTime? NormalizeUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } unspecified => DateTime.SpecifyKind(unspecified, DateTimeKind.Utc),
        DateTime other => other.ToUniversalTime(),
    };

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
