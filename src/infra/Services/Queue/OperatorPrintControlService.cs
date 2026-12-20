using System.Security.Claims;
using System.Text.Json;
using Farm.Infrastructure.Authorization;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using BackendControlPayload = Farm.Infrastructure.Services.Queue.BackendControlCommandConsumerService.BackendControlPayload;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>A backend acknowledgement describes delivery, not physical completion.</summary>
/// <param name="StatusCode">HTTP status describing delivery of the command.</param>
/// <param name="Message">Operator-facing result message.</param>
/// <param name="WarningCode">Optional advisory independent of backend acceptance.</param>
/// <param name="PrinterName">The target printer name for advisories.</param>
/// <param name="Completion">
/// Handle for a single later physical-completion read, when the provider accepted a command it can report on.
/// </param>
public sealed record OperatorControlResult(
    int StatusCode, string Message, string? WarningCode = null, string? PrinterName = null, ControlCompletionHandle? Completion = null)
{
    public bool Accepted => StatusCode == 200;
}

/// <summary>
/// Sends interactive controls to the selected printer. Dispatch identity bounds bookkeeping,
/// not delivery. Only uncertain results need a worker, and that worker must never resend.
/// </summary>
public sealed class OperatorPrintControlService(
    IDbContextFactory<AppDbContext> contexts,
    IPrintersService printers,
    IQueueResourceAuthorizationService access,
    IDbOutboxSequenceAllocator allocator,
    ILogger<OperatorPrintControlService> logger,
    TimeProvider? timeProvider = null,
    ControlCompletionReferences? completionReferences = null,
    PrintControlVerifier? verifier = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Null means the caller may use the existing revision-protected queue cancellation.</summary>
    public async Task<OperatorControlResult?> TryExecuteJobAsync(
        ClaimsPrincipal user, Guid jobId, BackendControlOperation operation, string queuePermission, CancellationToken ct)
    {
        Guid? printerId = await ResolveJobPrinterAsync(jobId, ct);
        if (printerId is null)
        {
            if (!await CanEditWaitingJobAsync(user, jobId, operation, queuePermission, ct))
            {
                return new(403, "Queue permission required.");
            }

            return operation == BackendControlOperation.Cancel
                ? null
                : new OperatorControlResult(409, "No active print. Refresh the queue.");
        }

        return await ExecuteAsync(user, printerId.Value, operation, ct, jobId);
    }

    public async Task<bool> CanEditWaitingJobAsync(
        ClaimsPrincipal user, Guid jobId, BackendControlOperation operation, string queuePermission, CancellationToken ct)
    {
        if (PrintFarmerPermissions.HasPermission(user, queuePermission))
        {
            return true;
        }

        await AuditDenialAsync(user, null, jobId, operation, "permission_denied", ct);
        return false;
    }

    public async Task<bool> CanControlPrinterAsync(
        ClaimsPrincipal user, Guid printerId, Guid? requestedJobId, BackendControlOperation operation, CancellationToken ct)
    {
        bool allowed = await CanReachPrinterAsync(user, printerId, ct);
        if (!allowed)
        {
            await AuditDenialAsync(user, printerId, requestedJobId, operation, "printer_not_found", ct);
        }

        return allowed;
    }

    /// <summary>
    /// Whether <paramref name="user"/> may control, and read control results for, the printer.
    /// Exchange tokens have scoped grants but not the owner's role claims.
    /// </summary>
    public Task<bool> CanReachPrinterAsync(ClaimsPrincipal user, Guid printerId, CancellationToken ct) =>
        user.HasClaim(DesktopScopeClaims.TokenUse, DesktopScopeClaims.DesktopExchangeTokenUse)
            ? access.CanActorAccessPrinterAsync(QueueActorIdentity.Resolve(user), printerId, PrinterGroupAccessLevel.Submit, ct)
            : access.CanAccessPrinterAsync(user, printerId, PrinterGroupAccessLevel.View, ct);

    private async Task AuditDenialAsync(
        ClaimsPrincipal user, Guid? printerId, Guid? jobId, BackendControlOperation operation, string reason, CancellationToken ct)
    {
        await using AppDbContext db = await contexts.CreateDbContextAsync(ct);
        QueueAuditWriter.Add(db, QueueActorIdentity.Resolve(user), QueueAuditOperations.PhysicalControl,
            QueueAuditOutcomes.Denied, printerId.HasValue ? nameof(Printer) : nameof(PrintJob),
            resourceId: printerId ?? jobId, printerId: printerId, printJobId: jobId, reasonCode: reason,
            detail: new { operation = operation.ToString().ToLowerInvariant() }, timeProvider: _clock);
        await db.SaveChangesAsync(ct);
    }

    public async Task<Guid?> ResolveJobPrinterAsync(Guid jobId, CancellationToken ct)
    {
        await using AppDbContext db = await contexts.CreateDbContextAsync(ct);
        var requested = await db.PrintJobs.AsNoTracking().Where(job => job.Id == jobId)
            .Select(job => new { job.AssignedPrinterId, job.Status }).SingleOrDefaultAsync(ct);
        if (requested?.AssignedPrinterId is not Guid printerId ||
            requested.Status is PrintJobStatus.Queued or PrintJobStatus.Assigned)
        {
            return null;
        }

        // A fresh action from an old print card targets the printer, unlike an old durable command.
        return requested.Status.OccupiesPrinter() || await db.PrintJobs.AsNoTracking().WhereOccupiesPrinter()
            .AnyAsync(job => job.AssignedPrinterId == printerId, ct) ? printerId : null;
    }

    /// <summary>Send once, without a dispatch lease, database transaction or pending command across I/O.</summary>
    public async Task<OperatorControlResult> ExecuteAsync(
        ClaimsPrincipal user, Guid printerId, BackendControlOperation operation, CancellationToken ct, Guid? requestedJobId = null)
    {
        if (!await CanControlPrinterAsync(user, printerId, requestedJobId, operation, ct))
        {
            return new(404, "Printer not found.");
        }

        string actor = QueueActorIdentity.Resolve(user);
        await using AppDbContext db = await contexts.CreateDbContextAsync(ct);
        ControlPrinterSnapshot? printer = await ControlPrinterSnapshot.ReadAsync(db, printerId, ct);
        if (printer is null)
        {
            return new(404, "Printer not found.");
        }

        Target? target = null;
        bool startInProgress = false;
        try
        {
            // Start can settle and release its barrier before Cancel/Abort returns.
            PrinterDispatchState? startSnapshot = null;
            if (operation is BackendControlOperation.Cancel or BackendControlOperation.Abort)
            {
                startSnapshot = await db.PrinterDispatchStates.AsNoTracking()
                    .SingleOrDefaultAsync(s => s.PrinterId == printerId, ct);
                startInProgress = IsStarting(startSnapshot);
            }

            // Pause can claim an external print and advance its revision in one commit.
            // Never pair the earlier start-barrier read with that newer job revision.
            target = await ReadTargetAsync(db, printerId, ct, startSnapshot);
        }
        catch (System.Data.Common.DbException ex)
        {
            logger.LogWarning(ex, "No queue snapshot for {Operation} on {PrinterId}; sending without a job transition", operation, printerId);
        }

        // Fallback boundary for services that do not report one; the printers service captures a tighter one
        // after its lookup and preflight checks, immediately before calling the provider client.
        PrintControlEvidenceBaseline fallbackBaseline = default;
        async Task<BackendControlOutcome> SendWithBaselineAsync()
        {
            fallbackBaseline = verifier?.CaptureBaseline(printerId, printer.EndpointHash) ?? default;
            return await SendAsync(printerId, operation, ct);
        }

        // An emergency stop must not queue behind the observation writer.
        Task<BackendControlOutcome>? stop = operation == BackendControlOperation.EmergencyStop ? SendWithBaselineAsync() : null;
        Guid? receiptId = target is { AttemptId: not null }
            ? await RegisterSenderAsync(db, printerId, printer, target, operation, actor, requestedJobId, ct)
            : null;
        BackendControlOutcome outcome = await (stop ?? SendWithBaselineAsync());

        // The printer recorded this id even if bookkeeping below downgrades the result to unknown.
        // The server verifies it from provider evidence; the handle lets callers read that verdict.
        ControlCompletionHandle? completion = outcome.Status is BackendControlStatus.Accepted or BackendControlStatus.Unknown
            ? TryIssueCompletion(printerId, printer.EndpointHash, operation, outcome.ProviderCommandId, outcome.EvidenceBaseline ?? fallbackBaseline)
            : null;

        try
        {
            // A lost HTTP response must not cancel bookkeeping after the command was sent.
            using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                startInProgress = await RecordAsync(printerId, printer, operation, actor,
                    requestedJobId, target, outcome, startInProgress, receiptId, settlement.Token);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Re-read ownership in a fresh context. Retry only bookkeeping, never the backend call.
                startInProgress = await RecordAsync(printerId, printer, operation, actor,
                    requestedJobId, target, outcome, startInProgress, receiptId, settlement.Token);
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException or OperationCanceledException or InvalidOperationException)
        {
            logger.LogError(ex, "Failed to reconcile {Operation} on printer {PrinterId} after {Status}; do not resend",
                operation, printerId, outcome.Status);
            if (outcome.Status == BackendControlStatus.Accepted)
            {
                outcome = BackendControlOutcome.Unknown("Could not reconcile the backend response.");
            }
        }

        if (outcome.ErrorCode == "abort_not_sent" && requestedJobId.HasValue)
        {
            return new(503, $"Could not send Abort to {printer.Name}.", PrinterName: printer.Name);
        }

        if (requestedJobId.HasValue && ct.IsCancellationRequested)
        {
            outcome = BackendControlOutcome.Unknown("Client disconnected during print control.");
        }
        else
        {
            ct.ThrowIfCancellationRequested();
        }

        string action = operation switch
        {
            BackendControlOperation.EmergencyStop => "emergency stop",
            BackendControlOperation.Cancel => "cancellation",
            _ => operation.ToString().ToLowerInvariant(),
        };

        // A job's assignment on the client may predate the target resolved for this request.
        string? jobPrinterName = requestedJobId.HasValue ? printer.Name : null;
        return outcome.Status switch
        {
            BackendControlStatus.Accepted when startInProgress => new(
                200, $"{printer.Name} accepted {operation}, but a print may still start. Check the printer.",
                "start_in_progress", printer.Name, completion),
            BackendControlStatus.Accepted => new(
                200,
                $"{printer.Name}: {action} accepted; physical completion is not confirmed.", PrinterName: jobPrinterName,
                Completion: completion),
            BackendControlStatus.Rejected when outcome.ErrorCode == "printer_not_found" => new(404, "Printer not found."),
            BackendControlStatus.Rejected => new(
                502,
                $"{printer.Name} rejected {action}. Check the printer's status and supported controls.", PrinterName: jobPrinterName),
            _ => new(503, $"Couldn't confirm {action} on {printer.Name}. Check the printer before retrying.", PrinterName: jobPrinterName,
                Completion: completion),
        };
    }

    /// <summary>A sent command must still report its delivery result if a reference cannot be issued.</summary>
    private ControlCompletionHandle? TryIssueCompletion(
        Guid printerId, string endpointFingerprint, BackendControlOperation operation, string? providerCommandId, PrintControlEvidenceBaseline baseline)
    {
        if (completionReferences is null || string.IsNullOrWhiteSpace(providerCommandId))
        {
            return null;
        }

        // The printer was repointed between the snapshot and the send: its evidence cannot be bound to this handle.
        if (baseline.Endpoint is { } sentTo && !string.Equals(sentTo, endpointFingerprint, StringComparison.Ordinal))
        {
            logger.LogWarning("Printer {PrinterId} changed endpoint before {Operation} was sent; completion is not tracked", printerId, operation);
            return null;
        }

        PrintControlVerification? verification =
            verifier?.Begin(printerId, endpointFingerprint, operation, providerCommandId, baseline);

        try
        {
            return new ControlCompletionHandle(
                printerId, completionReferences.Protect(printerId, endpointFingerprint, providerCommandId), verification?.Id);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidOperationException or IOException)
        {
            logger.LogWarning(ex, "Could not issue a completion reference for printer {PrinterId}", printerId);
            return null;
        }
    }

    private async Task<BackendControlOutcome> SendAsync(Guid printerId, BackendControlOperation operation, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), _clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        if (operation == BackendControlOperation.Abort && deadline.IsCancellationRequested)
        {
            return BackendControlOutcome.Rejected("abort_not_sent", "Abort cancelled before delivery.");
        }

        try
        {
            if (operation != BackendControlOperation.Abort)
            {
                deadline.Token.ThrowIfCancellationRequested();
            }

            if (operation == BackendControlOperation.EmergencyStop)
            {
                // Emergency stop is a separate capability, including on providers without ordinary controls.
                bool accepted = await PrinterDirectControl.TrackSenderAsync(printerId, () => printers.EmergencyStopAsync(printerId, deadline.Token))
                    .WaitAsync(deadline.Token);
                return accepted ? BackendControlOutcome.Accepted() : BackendControlOutcome.Unknown("Stop not confirmed.");
            }

            // Abort bounds both stages inside the service. Racing its lookup with another
            // WaitAsync here would turn a known unsent result into an uncertain delivery.
            Task<BackendControlOutcome> send = PrinterDirectControl.TrackSenderAsync(
                printerId, () => printers.ExecuteControlAsync(printerId, operation, deadline.Token));
            return await (operation == BackendControlOperation.Abort ? send : send.WaitAsync(deadline.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or HttpRequestException
            or IOException or System.Data.Common.DbException or PrinterControlException or PrinterBackendBusyException)
        {
            logger.LogWarning(ex, "Unknown {Operation} response for printer {PrinterId}", operation, printerId);
            return BackendControlOutcome.Unknown("Backend response lost.");
        }
    }

    private static bool IsStarting(PrinterDispatchState? state) =>
        state?.ActiveDispatchAttemptId is Guid attemptId &&
        state.PhysicalControlCommandId == attemptId && state.PhysicalControlOperation == "start";

    private static async Task<PrintJob?> FindMatchingJobAsync(
        AppDbContext db, Target target, PrinterDispatchState? state, Guid printerId, ControlPrinterSnapshot printer,
        BackendControlOperation operation, CancellationToken ct)
    {
        if (state?.ActiveJobId is Guid currentId && currentId != target.JobId)
        {
            return null;
        }

        // A concurrent Pause can acquire synthetic ownership after Abort took its snapshot.
        // The claim must originate at that exact job revision, not a later run of the same row.
        bool adopted = state?.ActiveDispatchAttemptId != target.AttemptId;
        if (adopted)
        {
            if (operation != BackendControlOperation.Abort || target.AttemptId.HasValue ||
                state?.ActiveJobId != target.JobId || state.ActiveDispatchAttemptId is not Guid attemptId ||
                target.WasStarting)
            {
                return null;
            }

            byte[]? claimedVersion = await db.QueueDispatchAttempts
                .Where(a => a.Id == attemptId && a.PrintJobId == target.JobId && a.PrinterId == printerId &&
                    a.StartPathKind == "ExternalControlOwnership" && a.PrinterConfigRevision == printer.ConfigurationRevision &&
                    a.PrinterEndpointHashAtClaim == printer.EndpointHash &&
                    a.Outcome == DispatchAttemptOutcome.Accepted && a.BackendCallPhase == DispatchBackendCallPhase.PostAccept)
                .Select(a => a.JobRowVersionAtClaim).SingleOrDefaultAsync(ct);
            if (claimedVersion is null || !claimedVersion.SequenceEqual(RevisionETag.EncodeBytes(target.Revision)))
            {
                return null;
            }
        }

        bool terminal = operation is BackendControlOperation.Cancel or BackendControlOperation.Abort or BackendControlOperation.EmergencyStop;
        IQueryable<PrintJob> jobs = db.PrintJobs.WhereOccupiesPrinter()
            .Where(j => j.Id == target.JobId && j.AssignedPrinterId == printerId);
        if (adopted)
        {
            jobs = jobs.Where(j => j.ActualStartTime == target.StartedAt && j.ExternalJobId == target.ExternalJobId);
        }
        else if (!terminal || target.AttemptId is null)
        {
            jobs = jobs.Where(j => j.Revision == target.Revision);
        }

        PrintJob? job = await jobs.SingleOrDefaultAsync(
            j => db.Printers.Any(p => p.Id == printerId && p.ConfigurationRevision == printer.ConfigurationRevision), ct);
        if (job is null && operation == BackendControlOperation.Abort && target.AttemptId is null &&
            state?.ActiveDispatchAttemptId is null && await db.PrinterDispatchStates.AsNoTracking().AnyAsync(
                s => s.PrinterId == printerId && s.ActiveJobId == target.JobId && s.ActiveDispatchAttemptId != null, ct))
        {
            // Pause committed between the ownership and revision reads. Retry bookkeeping only.
            throw new DbUpdateConcurrencyException("Synthetic ownership changed during Abort settlement.");
        }

        return job;
    }

    private static async Task<Target?> ReadTargetAsync(
        AppDbContext db, Guid printerId, CancellationToken ct, PrinterDispatchState? hint = null)
    {
        var targets =
            from job in db.PrintJobs.AsNoTracking().WhereOccupiesPrinter()
            join owner in db.PrinterDispatchStates on job.AssignedPrinterId equals owner.PrinterId into owners
            from state in owners.DefaultIfEmpty()
            where job.AssignedPrinterId == printerId &&
                (state == null || state.ActiveJobId == null || state.ActiveJobId == job.Id)
            select new
            {
                job.Id,
                Owner = state,
                Target = new Target(job.Id, job.Revision, state == null ? null : state.ActiveDispatchAttemptId,
                    job.Status == PrintJobStatus.Starting, job.ActualStartTime, job.ExternalJobId),
            };

        // A locking SQL Server scan can wait on the uncommitted History copy before
        // Abort even registers. Seek the current owner, falling back on any change.
        if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.SqlServer" &&
            hint is { ActiveJobId: Guid jobId, ActiveDispatchAttemptId: Guid attemptId } &&
            await targets.Where(t => t.Id == jobId && t.Owner != null && t.Owner.ActiveJobId == jobId &&
                t.Owner.ActiveDispatchAttemptId == attemptId).Select(t => t.Target).SingleOrDefaultAsync(ct) is { } leased)
        {
            return leased;
        }

        List<Target> candidates = await targets.Select(t => t.Target).Take(2).ToListAsync(ct);
        return candidates.Count == 1 ? candidates[0] : null;
    }

    // Unlike direct printer controls, an incident action is specific to the observed
    // job. A provider acknowledgement resolves the incident, not a queue intent.
    internal async Task<bool?> ExecuteIncidentAsync(
        Guid printerId, PrintJob incident, DateTime occurredAt, BackendControlOperation operation, string actor, CancellationToken ct)
    {
        await using AppDbContext db = await contexts.CreateDbContextAsync(ct);
        ControlPrinterSnapshot? printer = await ControlPrinterSnapshot.ReadAsync(db, printerId, ct);
        Target? target = await ReadTargetAsync(db, printerId, ct);
        if (printer is null || target is null || target.JobId != incident.Id || target.Revision != incident.Revision)
        {
            return null;
        }

        // History may replace ActualStartTime with the printer's clock. A
        // leased job keeps its server-side occurrence boundary at the claim.
        if (target.AttemptId is Guid attemptId)
        {
            QueueDispatchAttempt? attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleOrDefaultAsync(
                a => a.Id == attemptId && a.PrinterId == printerId && a.PrintJobId == incident.Id, ct);
            if (attempt is null || occurredAt < attempt.ClaimedAtUtc || !printer.MatchesTerminalSource(attempt))
            {
                return null;
            }
        }
        else if (target.StartedAt is not { } startedAt || occurredAt < startedAt)
        {
            return null;
        }

        Guid? receiptId = target.AttemptId.HasValue
            ? await RegisterSenderAsync(db, printerId, printer, target, operation, actor, incident.Id, ct)
            : null;
        try
        {
            async Task<bool> IsCurrentAsync(Printer resolved) =>
                resolved.Id == printerId && resolved.Revision == printer.Revision &&
                ControlPrinterSnapshot.Fingerprint(resolved.Backend, resolved.BackendPort, resolved.ServerUrl) == printer.EndpointHash &&
                printer == await ControlPrinterSnapshot.ReadAsync(db, printerId, ct) &&
                target == await ReadTargetAsync(db, printerId, ct);

            ct.ThrowIfCancellationRequested();
            var outcome = await PrinterDirectControl.TrackSenderAsync(
                printerId, () => printers.ExecuteIncidentControlAsync(printerId, operation, IsCurrentAsync, ct));
            if (outcome.Status == BackendControlStatus.Unknown || outcome.ErrorCode is "incident_changed" or "printer_not_found")
            {
                return null;
            }

            bool accepted = outcome.Status == BackendControlStatus.Accepted;
            if (accepted && (printer != await ControlPrinterSnapshot.ReadAsync(db, printerId, ct) ||
                !await IsIncidentCurrentAsync(db, printerId, target, operation, ct)))
            {
                return null;
            }

            return accepted;
        }
        finally
        {
            if (receiptId.HasValue)
            {
                await EndIncidentObservationAsync(receiptId.Value);
            }
        }
    }

    private static async Task<bool> IsIncidentCurrentAsync(
        AppDbContext db, Guid printerId, Target target, BackendControlOperation operation, CancellationToken ct)
    {
        // A successful Cancel can finish before the provider responds. Require
        // the same assignment and no replacement even when no lease exists.
        var active = db.PrintJobs.WhereOccupiesPrinter();
        var current = await db.PrintJobs.AsNoTracking()
            .Where(j => j.Id == target.JobId && j.AssignedPrinterId == printerId &&
                (j.ActualStartTime == target.StartedAt || (target.AttemptId != null && j.Status == PrintJobStatus.Failed)) &&
                !active.Any(other => other.AssignedPrinterId == printerId && other.Id != j.Id) &&
                !db.PrinterDispatchStates.Any(s => s.PrinterId == printerId && s.ActiveJobId != null &&
                    (s.ActiveJobId != j.Id || s.ActiveDispatchAttemptId != target.AttemptId)))
            .Select(j => new
            {
                j.Status,
                CancellationEvent = j.Status == PrintJobStatus.Failed && operation == BackendControlOperation.Cancel
                    ? db.QueueDispatchOutbox.Where(e => e.AggregateId == j.Id && e.PrinterId == printerId &&
                        e.AttemptId == target.AttemptId && e.EventType == DispatchClaimService.EventTypeJobFailed &&
                        e.JobRevision == j.Revision).Select(e => e.PayloadJson).FirstOrDefault()
                    : null,
            })
            .SingleOrDefaultAsync(ct);
        if (current is null)
        {
            return false;
        }

        if (current.CancellationEvent is null)
        {
            return current.Status.OccupiesPrinter() ||
                (operation == BackendControlOperation.Cancel && current.Status == PrintJobStatus.Cancelled);
        }

        // Moonraker cancelled and PrusaLink STOPPED both persist Failed. Require
        // the callback's typed evidence at this revision, never its reason text.
        using var document = JsonDocument.Parse(current.CancellationEvent);
        return document.RootElement.TryGetProperty("details", out var details) &&
            details.TryGetProperty("cancellationObserved", out var observed) && observed.ValueKind == JsonValueKind.True;
    }

    private async Task EndIncidentObservationAsync(Guid receiptId)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await using AppDbContext db = await contexts.CreateDbContextAsync(deadline.Token);
            db.Database.SetCommandTimeout(1);
            QueueDispatchOutbox? receipt = await db.QueueDispatchOutbox.SingleOrDefaultAsync(
                c => c.Id == receiptId && c.Status == QueueOutboxEventStatus.Processing &&
                    c.FailureCode == BackendControlCommandConsumerService.DirectControlInFlight, deadline.Token);
            if (receipt is not null)
            {
                BackendControlCommandConsumerService.SupersedeObservation(receipt, _clock.GetUtcNow().UtcDateTime);
                await db.SaveChangesAsync(deadline.Token);
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Incident observation {ReceiptId} will expire without replay", receiptId);
        }
    }

    private async Task<Guid?> RegisterSenderAsync(
        AppDbContext db, Guid printerId, ControlPrinterSnapshot printer, Target target, BackendControlOperation operation, string actor,
        Guid? requestedJobId, CancellationToken ct)
    {
        // SQLite's synchronous BEGIN IMMEDIATE busy loop does not observe cancellation.
        SqliteConnection? sqlite = db.Database.IsSqlite() ? (SqliteConnection)db.Database.GetDbConnection() : null;
        int originalTimeout = sqlite?.DefaultTimeout ?? 0;

        // Commit can succeed even if its acknowledgement times out. Settle only this receipt.
        Guid receiptId = Guid.NewGuid();
        try
        {
            if (sqlite is not null)
            {
                sqlite.DefaultTimeout = 1;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            if (!await ObserveSenderAsync(db, printerId, printer, target, operation, actor, requestedJobId, receiptId, deadline.Token))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException or OperationCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not register in-flight {Operation} on {PrinterId}; sending directly", operation, printerId);
        }
        finally
        {
            if (sqlite is not null)
            {
                sqlite.DefaultTimeout = originalTimeout;
            }
        }

        return receiptId;
    }

    private async Task<bool> ObserveSenderAsync(
        AppDbContext db, Guid printerId, ControlPrinterSnapshot printer, Target target, BackendControlOperation operation, string actor, Guid? requestedJobId,
        Guid receiptId, CancellationToken ct)
    {
        await using QueueOutboxTransactionScope transaction = await QueueOutboxTransactionScope.BeginAsync(db, ct);
        await BackendControlCommandConsumerService.LockPrinterAsync(db, printerId, ct);
        QueueDispatchAttempt? attempt = await db.QueueDispatchAttempts.AsTracking()
            .Include(a => a.PrintJob)
            .SingleOrDefaultAsync(
                a => a.Id == target.AttemptId && a.PrinterId == printerId &&
                a.PrintJobId == target.JobId &&
                a.BackendCallPhase != DispatchBackendCallPhase.Terminal &&
                db.PrinterDispatchStates.Any(s => s.PrinterId == printerId &&
                    s.ActiveJobId == target.JobId && s.ActiveDispatchAttemptId == a.Id), ct);
        if (attempt?.PrintJob is not { } job || job.AssignedPrinterId != printerId || !job.Status.OccupiesPrinter() ||
            job.ActualStartTime != target.StartedAt || job.ExternalJobId != target.ExternalJobId ||
            printer != await ControlPrinterSnapshot.ReadAsync(db, printerId, ct))
        {
            return false;
        }

        bool starting = target.WasStarting && job.Status == PrintJobStatus.Starting &&
            attempt.Outcome is DispatchAttemptOutcome.InProgress or DispatchAttemptOutcome.Unknown;
        bool confirmed = attempt.Outcome == DispatchAttemptOutcome.Accepted && !string.IsNullOrWhiteSpace(attempt.BackendJobId);

        // An unattributable send is visible to operator recovery, never a cancellation
        // intent. Only the existing bound Abort receipt may participate in callbacks.
        bool boundAbort = operation == BackendControlOperation.Abort && (starting || confirmed) && BindAbortEndpoint(attempt, target, printer);
        var payload = new BackendControlPayload(job.Id, printerId, attempt.Id, attempt.BackendJobId,
            attempt.BackendFileIdentity ?? attempt.BackendFileName, null, boundAbort ? "abort" : "sending", actor, requestedJobId);
        QueueDispatchOutbox receipt = await AddObservationAsync(db, job, payload, null, ct, receiptId);
        receipt.FailureCode = boundAbort ? "abort_in_flight" : BackendControlCommandConsumerService.DirectControlInFlight;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static bool BindAbortEndpoint(QueueDispatchAttempt attempt, Target target, ControlPrinterSnapshot printer)
    {
        // A fresh action can pin an upgraded, already-owned print to its verified request
        // endpoint. Never bootstrap identity for a claim acquired after the snapshot.
        if (attempt.Id == target.AttemptId && attempt.PrinterConfigRevision == printer.ConfigurationRevision)
        {
            attempt.PrinterEndpointHashAtClaim ??= printer.EndpointHash;
        }

        return printer.MatchesClaim(attempt);
    }

    private async Task<bool> RecordAsync(
        Guid printerId, ControlPrinterSnapshot printer, BackendControlOperation operation, string actor, Guid? requestedJobId,
        Target? target, BackendControlOutcome outcome, bool startInProgress, Guid? receiptId, CancellationToken ct)
    {
        await using AppDbContext db = await contexts.CreateDbContextAsync(ct);
        Guid? jobId = target?.JobId;
        Guid? attemptId = target?.AttemptId;
        string name = operation.ToString().ToLowerInvariant();
        bool accepted = outcome.Status == BackendControlStatus.Accepted;
        bool checkStart = operation is BackendControlOperation.Cancel or BackendControlOperation.Abort;
        bool wasStarting = target is { WasStarting: true, AttemptId: not null };
        PrinterDispatchState? state = jobId is null && !checkStart ? null :
            await db.PrinterDispatchStates.SingleOrDefaultAsync(s => s.PrinterId == printerId, ct);
        startInProgress |= checkStart && IsStarting(state);
        PrintJob? job = target is null || outcome.Status == BackendControlStatus.Rejected ? null :
            await FindMatchingJobAsync(db, target, state, printerId, printer, operation, ct);

        await using QueueOutboxTransactionScope transaction = await QueueOutboxTransactionScope.BeginAsync(db, ct);
        if (operation == BackendControlOperation.Abort || attemptId.HasValue)
        {
            await BackendControlCommandConsumerService.LockPrinterAsync(db, printerId, ct);
        }

        if (job is not null)
        {
            // The provider lookup resolves by ID after the snapshot. A reverted
            // port or URL change advances Revision but not ConfigurationRevision.
            ControlPrinterSnapshot? current = await ControlPrinterSnapshot.ReadAsync(db, printerId, ct);
            bool requireSameRevision = operation == BackendControlOperation.Abort || attemptId.HasValue;
            if (requireSameRevision ? printer != current : !printer.Matches(current))
            {
                job = null;
            }
        }

        QueueDispatchOutbox? receipt = receiptId.HasValue
            ? await db.QueueDispatchOutbox.SingleOrDefaultAsync(c => c.Id == receiptId, ct)
            : null;
        if (job is null || receipt is { Status: not QueueOutboxEventStatus.Processing })
        {
            if (receipt is { Status: QueueOutboxEventStatus.Processing })
            {
                // Start may have been accepted between target selection and registration.
                bool protectsStart = receipt.JobStatus == nameof(PrintJobStatus.Starting) && receipt.FailureCode == "abort_in_flight";
                if (outcome.Status == BackendControlStatus.Unknown && target is not null &&
                    !protectsStart && PrinterDirectControl.HasLiveSender(printerId))
                {
                    // The caller stopped waiting and the source changed. Keep a bounded
                    // warning for other API hosts, without attributing a control to a job.
                    var neutral = new BackendControlPayload(target.JobId, printerId, target.AttemptId,
                        null, null, null, "sending", actor, requestedJobId);
                    receipt.PayloadJson = JsonSerializer.Serialize(neutral, PayloadOptions);
                    receipt.FailureCode = BackendControlCommandConsumerService.DirectControlInFlight;
                }
                else if (outcome.Status == BackendControlStatus.Rejected &&
                    JsonSerializer.Deserialize<BackendControlPayload>(receipt.PayloadJson, PayloadOptions)?.CancellationObserved == true)
                {
                    // Let the worker restore ordinary failure handling, never infer Abort from a rejection.
                    receipt.FailureCode = outcome.ErrorCode == "abort_not_sent" ? "abort_in_flight" : "abort_rejected_cancelled";
                    receipt.LastAttemptedAtUtc = DateTime.UnixEpoch;
                }
                else
                {
                    BackendControlCommandConsumerService.SupersedeObservation(receipt, _clock.GetUtcNow().UtcDateTime);
                    if (outcome.Status == BackendControlStatus.Rejected)
                    {
                        receipt.FailureCode = outcome.ErrorCode ?? "control_rejected";
                        receipt.LastError = outcome.ErrorCode == "abort_not_sent" ? "Abort not sent." : $"Backend rejected {operation}.";
                    }
                }
            }

            string audit = outcome.Status switch
            {
                BackendControlStatus.Accepted => QueueAuditOutcomes.Success,
                BackendControlStatus.Rejected => QueueAuditOutcomes.Denied,
                _ => QueueAuditOutcomes.Unknown,
            };
            QueueAuditWriter.Add(db, actor, QueueAuditOperations.PhysicalControl, audit, nameof(Printer),
                resourceId: printerId, printerId: printerId, printJobId: jobId, dispatchAttemptId: attemptId,
                reasonCode: outcome.ErrorCode,
                detail: new { operation = name, requestedJobId, providerCommandId = outcome.ProviderCommandId }, timeProvider: _clock);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return startInProgress;
        }

        DateTime now = _clock.GetUtcNow().UtcDateTime;
        if (operation == BackendControlOperation.Abort && state?.ActiveDispatchAttemptId is null)
        {
            // Unknown delivery creates ownership without updating the job, so EF won't
            // check its revision. Recheck after serializing with orphan and history writers.
            await BackendControlCommandConsumerService.LockObservationWritesAsync(db, ct);
            if (!await db.PrintJobs.WhereOccupiesPrinter().AnyAsync(
                j => j.Id == job.Id && j.AssignedPrinterId == printerId && j.Revision == job.Revision, ct))
            {
                throw new DbUpdateConcurrencyException("Active job changed during Abort settlement.");
            }
        }

        if (state is null)
        {
            state = new PrinterDispatchState { PrinterId = printerId, Revision = 1 };
            db.PrinterDispatchStates.Add(state);
        }

        QueueDispatchAttempt? attempt = state.ActiveDispatchAttemptId is Guid activeAttemptId
            ? await db.QueueDispatchAttempts.SingleOrDefaultAsync(
                a => a.Id == activeAttemptId && a.PrinterId == printerId && a.PrintJobId == job.Id, ct)
            : await PrinterPhysicalActuationService.CreateLegacyAttemptAsync(db, job, state, actor, now, ct, printer);
        if (attempt is null || attempt.BackendCallPhase == DispatchBackendCallPhase.Terminal ||
            (operation == BackendControlOperation.Abort ? !BindAbortEndpoint(attempt, target!, printer) :
                !printer.MatchesTerminalSource(attempt)))
        {
            logger.LogWarning("Skipping {Operation} bookkeeping: attempt changed on {PrinterId}", operation, printerId);
            if (receipt?.FailureCode == BackendControlCommandConsumerService.DirectControlInFlight &&
                !(outcome.Status == BackendControlStatus.Unknown && PrinterDirectControl.HasLiveSender(printerId)))
            {
                BackendControlCommandConsumerService.SupersedeObservation(receipt, now);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }

            return startInProgress;
        }

        // A pre-call claim can both start and settle entirely during the control request.
        startInProgress |= checkStart && wasStarting &&
            attempt.BackendCallPhase is DispatchBackendCallPhase.Accepted or DispatchBackendCallPhase.PostAccept;
        var payload = new BackendControlPayload(
            job.Id, printerId, attempt.Id, attempt.BackendJobId,
            attempt.BackendFileIdentity ?? attempt.BackendFileName, null, name, actor, requestedJobId);
        QueueDispatchOutbox command = receipt ?? await AddObservationAsync(db, job, payload, state.RowVersion, ct);
        if (command.FailureCode == BackendControlCommandConsumerService.DirectControlInFlight)
        {
            command.PayloadJson = JsonSerializer.Serialize(payload, PayloadOptions);
            command.DispatchStateRowVersion = state.RowVersion;
        }

        if (accepted && !startInProgress && !IsStarting(state))
        {
            await BackendControlCommandConsumerService.ApplyTransitionAsync(
                db, allocator, command, job, state, payload, _clock, ct);
        }
        else
        {
            // A start sender can still be in flight. Only observed status/history can settle this race.
            command.FailureCode = "backend_control_unknown";
            if (receipt is not null &&
                JsonSerializer.Deserialize<BackendControlPayload>(receipt.PayloadJson, PayloadOptions)?.CancellationObserved == true)
            {
                command.LastAttemptedAtUtc = DateTime.UnixEpoch;
            }

            command.LastError = "Verify backend status before applying the requested transition.";
            QueueAuditWriter.Add(db, actor, QueueAuditOperations.PhysicalControl,
                accepted ? QueueAuditOutcomes.Success : QueueAuditOutcomes.Unknown, nameof(PrintJob),
                resourceId: job.Id, printerId: printerId, printJobId: job.Id, dispatchAttemptId: attempt.Id,
                detail: new { operation = name, requestedJobId, providerCommandId = outcome.ProviderCommandId }, timeProvider: _clock);
            await QueueLifecycleEventWriter.AddEventAsync(db, allocator, QueueLifecycleEventWriter.EventTypeControlUnknown,
                job.Id, printerId, attempt.Id, job.RowVersion, command.FailureCode,
                JsonSerializer.Serialize(new { jobId = job.Id, printerId, attemptId = attempt.Id, operation = name }),
                failureRetryable: false, failureRequiresReconciliation: true, timeProvider: _clock, ct: ct);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return startInProgress;
    }

    private async Task<QueueDispatchOutbox> AddObservationAsync(
        AppDbContext db, PrintJob job, BackendControlPayload payload, byte[]? stateVersion, CancellationToken ct, Guid? receiptId = null)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        var command = new QueueDispatchOutbox
        {
            Id = receiptId ?? Guid.NewGuid(),
            Sequence = await allocator.AllocateAsync(db, ct),
            AggregateType = nameof(PrintJob),
            AggregateId = job.Id,
            AggregateRowVersion = job.RowVersion,
            PrinterId = payload.PrinterId,
            ProjectId = job.CalibrationProjectId ?? job.ProjectId,
            CalibrationAttemptId = job.CalibrationAttemptId,
            JobStatus = job.Status.ToString(),
            JobKind = job.JobKind?.ToString() ?? nameof(JobKind.Standard),
            DispatchStateRowVersion = stateVersion,
            AttemptId = payload.AttemptId,
            EventType = BackendControlCommandConsumerService.ObservationEventType,
            SchemaVersion = QueueEventSchemaVersions.Current,
            PayloadJson = JsonSerializer.Serialize(payload, PayloadOptions),
            Status = QueueOutboxEventStatus.Processing,
            LastAttemptedAtUtc = now,
            CreatedAtUtc = now,
        };
        db.QueueDispatchOutbox.Add(command);
        return command;
    }

    private sealed record Target(
        Guid JobId, long Revision, Guid? AttemptId, bool WasStarting, DateTime? StartedAt, string? ExternalJobId);
}
