using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Data.Interceptors;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.AutoTagging;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Cost;
using Farm.Infrastructure.Services.Diagnostics;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Notifications;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.Security;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Service for synchronizing print job completion status when printers finish printing.
/// </summary>
public class PrintJobCompletionService : IPrintJobCompletionService
{
    private readonly AppDbContext _db;
    private readonly IHubContext<PrinterHub> _hub;
    private readonly ILogger<PrintJobCompletionService> _logger;
    private readonly INotificationService? _notificationService;
    private readonly IPrintCostCalculator? _costCalculator;
    private readonly IAutoDispatchService? _autoDispatchService;
    private readonly IBackendClientFactory? _backendFactory;
    private readonly ISpoolmanService? _spoolmanService;
    private readonly IAutoDispatchTrigger? _autoDispatchTrigger;
    private readonly IDiagnosticChannelService? _diagnostics;
    private readonly IJobCostCalculationService? _jobCostCalculationService;
    private readonly IAutoTagService? _autoTagService;
    private readonly ICameraSnapshotService? _cameraSnapshotService;
    private readonly IServiceScopeFactory? _serviceScopeFactory;
    private readonly Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster? _coverageBroadcaster;
    private readonly IDbOutboxSequenceAllocator? _sequenceAllocator;
    private readonly IPrinterStatusCacheReader? _statusCache;
    private readonly ISensitiveDataProtector? _sensitiveDataProtector;

    /// <summary>
    /// Printer states that indicate a print has completed successfully.
    /// Covers Moonraker, PrusaLink, OctoPrint, and SDCP backends.
    /// </summary>
    private static readonly string[] CompletionStates =
    [

        // Moonraker
        "standby", "complete", "idle",

        // PrusaLink (case-insensitive)
        "finished", "ready",

        // OctoPrint
        "operational", "finishing"
    ];

    /// <summary>
    /// Minimum time a job must be in Starting/Printing status before it can be
    /// considered orphaned. Prevents false positives when a job has just been
    /// dispatched but the printer hasn't started printing yet (file upload,
    /// heating, etc.).
    /// </summary>
    private static readonly TimeSpan OrphanedJobMinAge = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Printer states that indicate a print has failed.
    /// Covers Moonraker, PrusaLink, OctoPrint, and SDCP backends.
    /// </summary>
    private static readonly string[] FailureStates =
    [

        // Moonraker
        "error", "cancelled",

        // PrusaLink
        "stopped",

        // OctoPrint
        "error", "offline"
    ];

    /// <summary>
    /// Printer states that indicate a print is in progress.
    /// Covers all backends (case-insensitive comparison).
    /// </summary>
    private static readonly string[] PrintingStates = ["printing"];

    public PrintJobCompletionService(
        AppDbContext db,
        IHubContext<PrinterHub> hub,
        ILogger<PrintJobCompletionService> logger,
        INotificationService? notificationService = null,
        IPrintCostCalculator? costCalculator = null,
        IAutoDispatchService? autoDispatchService = null,
        IBackendClientFactory? backendFactory = null,
        ISpoolmanService? spoolmanService = null,
        IAutoDispatchTrigger? autoDispatchTrigger = null,
        IDiagnosticChannelService? diagnostics = null,
        IJobCostCalculationService? jobCostCalculationService = null,
        IAutoTagService? autoTagService = null,
        ICameraSnapshotService? cameraSnapshotService = null,
        IServiceScopeFactory? serviceScopeFactory = null,
        Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster? coverageBroadcaster = null,
        IDbOutboxSequenceAllocator? sequenceAllocator = null,
        IPrinterStatusCacheReader? statusCache = null,
        ISensitiveDataProtector? sensitiveDataProtector = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _notificationService = notificationService;
        _costCalculator = costCalculator;
        _autoDispatchService = autoDispatchService;
        _backendFactory = backendFactory;
        _spoolmanService = spoolmanService;
        _autoDispatchTrigger = autoDispatchTrigger;
        _diagnostics = diagnostics;
        _jobCostCalculationService = jobCostCalculationService;
        _autoTagService = autoTagService;
        _cameraSnapshotService = cameraSnapshotService;
        _serviceScopeFactory = serviceScopeFactory;
        _coverageBroadcaster = coverageBroadcaster;
        _sequenceAllocator = sequenceAllocator;
        _statusCache = statusCache;
        _sensitiveDataProtector = sensitiveDataProtector;
    }

    /// <summary>
    /// Checks if a state represents a completed print.
    /// </summary>
    public static bool IsCompletionState(string? state) =>
        state != null && CompletionStates.Contains(state.ToLowerInvariant());

    /// <summary>
    /// Checks if a state represents a failed print.
    /// </summary>
    public static bool IsFailureState(string? state) =>
        state != null && FailureStates.Contains(state.ToLowerInvariant());

    /// <summary>
    /// Checks if a state represents an active print in progress.
    /// Supports Moonraker, PrusaLink, OctoPrint, and SDCP state names.
    /// </summary>
    public static bool IsPrintingState(string? state) =>
        state != null && PrintingStates.Contains(state.ToLowerInvariant());

    /// <summary>
    /// Returns the cached terminal failure state (for example PrusaLink <c>STOPPED</c>) that the
    /// printer reported after this job became active, when the current cached state would
    /// otherwise be read as a completion or is itself a terminated state the legacy failure set
    /// does not recognise (PrusaLink <c>Canceled</c>). Evidence from before the job started, or
    /// naming a different print than this job's known identities, is ignored so an earlier
    /// stopped print cannot fail a later job.
    /// </summary>
    internal static string? TerminalFailureStateDuringJob(
        PrinterStatusCacheSnapshot? snapshot,
        string? currentPrinterState,
        DateTime jobActiveTimeUtc,
        params string?[] jobIdentities)
    {
        if (snapshot?.TerminalFailureState is not string failureState
            || snapshot.TerminalFailureObservedAtUtc is not DateTime observedAtUtc
            || observedAtUtc < jobActiveTimeUtc
            || !CanApplyTerminalEvidence(currentPrinterState)
            || !PrinterStateClassifier.IsPrintTerminatedState(failureState)
            || !CouldBeSamePrint(snapshot.TerminalFailureJobName, jobIdentities))
        {
            return null;
        }

        return failureState;
    }

    // An absent name or PrusaLink 8.3 alias (CABLE~1.GCO) cannot disprove a time-bounded match.
    private static bool CouldBeSamePrint(string? name, string?[] jobIdentities) =>
        string.IsNullOrWhiteSpace(name) || IsShortFileNameAlias(name) ||
        !jobIdentities.Any(identity => !string.IsNullOrWhiteSpace(identity)) || MatchesIdentity(name, jobIdentities);

    private static bool CanApplyTerminalEvidence(string? currentPrinterState) =>
        IsCompletionState(currentPrinterState)
        || PrinterStateClassifier.IsPrintTerminatedState(currentPrinterState);

    private static bool IsShortFileNameAlias(string jobName) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            Path.GetFileName(jobName.Replace('\\', '/')),
            @"^[^.~]{1,6}~[0-9]{1,6}(\.[^.]{0,3})?$",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromMilliseconds(100));

    /// <inheritdoc />
    public async Task<bool> MarkCurrentJobAsCompletedAsync(
        Guid printerId,
        string completionState,
        PrinterTerminalObservation observation,
        CancellationToken ct = default)
    {
        _logger.LogInformation(
            "[PrintJobCompletionService] Marking current job as completed for printer {PrinterId} (state: {CompletionState})",
            printerId,
            completionState);

        bool ambiguousIdle = string.Equals(completionState, "standby", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(completionState, "idle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(completionState, "ready", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(completionState, "operational", StringComparison.OrdinalIgnoreCase);
        var target = await LoadFencedTerminalJobsAsync(printerId, observation, ct, ambiguousIdle);
        List<PrintJob> activeJobs = target.Jobs;

        if (activeJobs.Count == 0)
        {
            _logger.LogDebug(
                "[PrintJobCompletionService] No active job found for printer {PrinterId}. Nothing to complete.",
                printerId);
            return false;
        }

        DateTime completedAtUtc = DateTime.UtcNow;

        foreach (PrintJob job in activeJobs)
        {
            // Multi-copy support: increment CompletedCopies instead of immediately completing
            job.CompletedCopies++;

            if (job.CompletedCopies >= job.Copies)
            {
                // All copies done — mark job as completed
                job.Status = PrintJobStatus.Completed;
                job.ActualEndTime = completedAtUtc;
                job.ActiveExternalPrinterId = null;

                if (job.ActualStartTime.HasValue)
                {
                    job.ActualPrintTime = job.ActualEndTime - job.ActualStartTime;
                }
            }
            else
            {
                // More copies remaining — return to queued for next copy
                job.Status = PrintJobStatus.Queued;
                job.ActualStartTime = null;
                job.UpdatedAt = completedAtUtc;
            }
        }

        PrintJob primaryJob = activeJobs[0];

        // Calculate actual cost if cost calculator is available
        if (_costCalculator != null)
        {
            try
            {
                primaryJob.ActualCost = await _costCalculator.CalculateActualCostAsync(
                    primaryJob.SpoolmanFilamentId,
                    primaryJob.ActualFilamentUsage,
                    primaryJob.EstimatedFilamentUsage,
                    ct);

                if (primaryJob.ActualCost.HasValue)
                {
                    _logger.LogInformation(
                        "[PrintJobCompletionService] Calculated actual cost for job {JobId}: {Cost:C2}",
                        primaryJob.Id, primaryJob.ActualCost.Value);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PrintJobCompletionService] Failed to calculate actual cost for job {JobId}", primaryJob.Id);
            }
        }

        var debit = await PrepareFilamentUsageAsync(primaryJob, printerId, ct);

        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(_db, ct);
        if (!await ConfirmTerminalTargetAsync(printerId, observation, primaryJob, target.AttemptId, ambiguousIdle, transaction, ct))
        {
            return false;
        }

        // Atomically release the matching queue lease in the same terminal transaction.
        await ReleaseLeaseForTerminalJobsAsync(printerId, activeJobs, DispatchAttemptOutcome.Accepted, ct);

        // Emit a durable lifecycle event so the outbox publisher broadcasts the completion
        // to authorized groups. Written in the SAME transaction as the status change.
        //
        // #1731 PR #1741 review (Bishop): for a multi-copy job that has not finished all
        // copies, the loop above sets primaryJob.Status back to Queued (not Completed) --
        // the job stays in the active set. Using EventTypeJobCompleted unconditionally here
        // would make QueueOutboxPublisherService re-fire the subscription-membership hint for
        // an in-set transition, since that event type is (correctly) treated as
        // membership-changing for the real terminal-completion case. Use the distinct,
        // non-membership-changing EventTypeJobCopyCompleted for the "requeued for next copy"
        // case so only a genuine exit from the active set re-triggers reconciliation.
        bool allCopiesDone = primaryJob.Status == PrintJobStatus.Completed;
        string completionEventType = allCopiesDone
            ? DispatchClaimService.EventTypeJobCompleted
            : DispatchClaimService.EventTypeJobCopyCompleted;
        await WriteTerminalOutboxEventAsync(
            primaryJob,
            printerId,
            completionEventType,
            failureCode: null,
            extraDetails: new { completionState, allCopiesDone },
            ct);

        // Missing tags can flush the shared context. Like Pause/Resume, take the
        // outbox sequence lock before the first write to the job.
        if (_autoTagService is not null && allCopiesDone)
        {
            try
            {
                await _autoTagService.GenerateTagsAsync(primaryJob, printerId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PrintJobCompletionService] Auto-tagging failed for job {JobId}", primaryJob.Id);
            }
        }

        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        observation.PollCommitted = observation.PollSource is not null && transaction.OwnsTransaction;
        bool spoolWeightChanged = await ConsumeFilamentAsync(primaryJob.Id, debit, ct);

        // Calculate detailed cost breakdown after persistence without blocking the status update.
        ScheduleDetailedCostBreakdown(primaryJob.Id);

        _logger.LogInformation(
            "[PrintJobCompletionService] Job {JobId} ({JobName}) marked as completed. Duration: {Duration}",
            primaryJob.Id,
            primaryJob.Name ?? primaryJob.GcodeFile?.Name ?? "Unknown",
            primaryJob.ActualPrintTime);

        // Broadcast job queue update via SignalR
        await BroadcastJobQueueUpdateAsync(printerId, ct);

        // #709 item 5: job completion changes coverage — the completed job
        // no longer contributes to active/queued demand, and spool weight was
        // reconciled by RecordFilamentUsageAsync above. Broadcast per-printer;
        // the coalescer swallows the case where multiple reasons stack up.
        if (_coverageBroadcaster is not null)
        {
            await _coverageBroadcaster.BroadcastPrinterChangedAsync(
                printerId,
                Farm.Infrastructure.Services.Spoolman.FilamentCoverageChangeReasons.QueueChanged,
                ct).ConfigureAwait(false);
            if (spoolWeightChanged)
            {
                await _coverageBroadcaster.BroadcastPrinterChangedAsync(
                    printerId,
                    Farm.Infrastructure.Services.Spoolman.FilamentCoverageChangeReasons.SpoolWeight,
                    ct).ConfigureAwait(false);
            }
        }

        // Capture camera snapshots (true fire-and-forget — never blocks completion)
        if (_cameraSnapshotService is not null && _serviceScopeFactory is not null)
        {
            Guid captureForPrinter = printerId;
            Guid captureForJob = primaryJob.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    using IServiceScope scope = _serviceScopeFactory.CreateScope();
                    ICameraSnapshotService svc = scope.ServiceProvider.GetRequiredService<ICameraSnapshotService>();
                    await svc.CaptureSnapshotAsync(captureForPrinter, "PrintCompleted", captureForJob, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[PrintJobCompletionService] Background snapshot capture failed for printer {PrinterId}", captureForPrinter);
                }
            });
        }

        // Send notification if configured
        if (_notificationService != null)
        {
            try
            {
                await _notificationService.SendJobCompletedAsync(
                    primaryJob.Id.ToString(),
                    primaryJob.Name ?? primaryJob.GcodeFile?.Name ?? "Print Job",
                    primaryJob.AssignedPrinter?.Name,
                    ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PrintJobCompletionService] Failed to send job completion notification");
            }
        }

        // Trigger the auto-dispatch ready gate if enabled
        if (_autoDispatchService != null)
        {
            try
            {
                await _autoDispatchService.TransitionToPendingReadyAsync(printerId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PrintJobCompletionService] Failed to trigger auto-dispatch transition for printer {PrinterId}", printerId);
            }
        }

        // Trigger auto-dispatch scoring for this printer
        if (_autoDispatchTrigger != null)
        {
            _autoDispatchTrigger.NotifyPrinterIdle(printerId);
            _logger.LogDebug("[PrintJobCompletionService] Auto-dispatch trigger fired for printer {PrinterId}", printerId);
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> MarkCurrentJobAsFailedAsync(
        Guid printerId,
        string failureReason,
        PrinterTerminalObservation observation,
        CancellationToken ct = default)
    {
        _logger.LogWarning(
            "[PrintJobCompletionService] Marking current job as failed for printer {PrinterId} (reason: {FailureReason})",
            printerId,
            failureReason);

        var target = await LoadFencedTerminalJobsAsync(printerId, observation, ct);
        List<PrintJob> activeJobs = target.Jobs;

        if (activeJobs.Count == 0)
        {
            _logger.LogDebug(
                "[PrintJobCompletionService] No active job found for printer {PrinterId}. Nothing to mark as failed.",
                printerId);
            return false;
        }

        DateTime failedAtUtc = DateTime.UtcNow;

        foreach (PrintJob job in activeJobs)
        {
            // Update job status
            job.Status = PrintJobStatus.Failed;
            job.ActualEndTime = failedAtUtc;
            job.FailureReason = failureReason;
            job.ActiveExternalPrinterId = null;

            // Calculate actual duration if start time is set
            if (job.ActualStartTime.HasValue)
            {
                job.ActualPrintTime = job.ActualEndTime - job.ActualStartTime;
            }
        }

        PrintJob primaryJob = activeJobs[0];

        var debit = await PrepareFilamentUsageAsync(primaryJob, printerId, ct);

        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(_db, ct);
        if (!await ConfirmTerminalTargetAsync(printerId, observation, primaryJob, target.AttemptId, ambiguousIdle: false, transaction, ct))
        {
            return false;
        }

        // Atomically release the matching queue lease in the same terminal transaction.
        await ReleaseLeaseForTerminalJobsAsync(printerId, activeJobs, DispatchAttemptOutcome.FailedBeforeStart, ct);

        // Emit a durable lifecycle event so the outbox publisher broadcasts the failure
        // to authorized groups. Written in the SAME transaction as the status change.
        await WriteTerminalOutboxEventAsync(
            primaryJob,
            printerId,
            DispatchClaimService.EventTypeJobFailed,
            failureCode: "backend_failure",
            extraDetails: observation.IsCancellation ? new { failureReason, cancellationObserved = true } : new { failureReason },
            ct);

        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        observation.PollCommitted = observation.PollSource is not null && transaction.OwnsTransaction;
        bool spoolWeightChanged = await ConsumeFilamentAsync(primaryJob.Id, debit, ct);

        _logger.LogInformation(
            "[PrintJobCompletionService] Job {JobId} ({JobName}) marked as failed. Reason: {FailureReason}",
            primaryJob.Id,
            primaryJob.Name ?? primaryJob.GcodeFile?.Name ?? "Unknown",
            failureReason);

        // Broadcast job queue update via SignalR
        await BroadcastJobQueueUpdateAsync(printerId, ct);

        // #709 item 5: job failure removes the job from active/queued demand.
        if (_coverageBroadcaster is not null)
        {
            await _coverageBroadcaster.BroadcastPrinterChangedAsync(
                printerId,
                Farm.Infrastructure.Services.Spoolman.FilamentCoverageChangeReasons.QueueChanged,
                ct).ConfigureAwait(false);
            if (spoolWeightChanged)
            {
                await _coverageBroadcaster.BroadcastPrinterChangedAsync(
                    printerId,
                    Farm.Infrastructure.Services.Spoolman.FilamentCoverageChangeReasons.SpoolWeight,
                    ct).ConfigureAwait(false);
            }
        }

        // Capture camera snapshots on failure (true fire-and-forget)
        if (_cameraSnapshotService is not null && _serviceScopeFactory is not null)
        {
            Guid captureForPrinter = printerId;
            Guid captureForJob = primaryJob.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    using IServiceScope scope = _serviceScopeFactory.CreateScope();
                    ICameraSnapshotService svc = scope.ServiceProvider.GetRequiredService<ICameraSnapshotService>();
                    await svc.CaptureSnapshotAsync(captureForPrinter, "PrintFailed", captureForJob, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[PrintJobCompletionService] Background snapshot capture failed for printer {PrinterId}", captureForPrinter);
                }
            });
        }

        return true;
    }

    // Usage reads may race a new Abort. Only the committed terminal writer can apply an additive debit.
    private async Task<FilamentDebit?> PrepareFilamentUsageAsync(PrintJob job, Guid printerId, CancellationToken ct)
    {
        if (_backendFactory is null || _spoolmanService is null)
        {
            return null;
        }

        try
        {
            Printer? printer = job.AssignedPrinter ?? await _db.Printers.FindAsync([printerId], ct);
            if (printer is null)
            {
                return null;
            }

            // Try to get actual filament usage from the backend
            IBackendClient? client = _backendFactory.GetClient(printer.Backend);

            // AssignedPrinter/FindAsync bypass the repository's decryption, so the stored key may be ciphertext.
            string? apiKey = printer.ApiKey;
            if (!string.IsNullOrEmpty(apiKey) && SensitiveDataEncryptionInterceptor.IsAlreadyEncrypted(apiKey))
            {
                apiKey = _sensitiveDataProtector?.Unprotect(apiKey);
            }

            PrinterCredential? credential = !string.IsNullOrEmpty(apiKey)
                && !SensitiveDataEncryptionInterceptor.IsAlreadyEncrypted(apiKey)
                ? new PrinterCredential { ApiKey = apiKey }
                : null;

            // Try per-extruder usage first (for multi-toolhead printers)
            Dictionary<int, double>? perExtruderUsage = null;
            if (client is ISupportsPerExtruderFilamentUsage perExtruderQuery)
            {
                perExtruderUsage = await perExtruderQuery.GetLastJobFilamentUsagePerExtruderAsync(
                    printer.ServerUrl, credential, ct);
            }

            if (perExtruderUsage is { Count: > 0 })
            {
                // Multi-toolhead path
                double totalGrams = perExtruderUsage.Values.Sum();
                job.ActualFilamentUsage = totalGrams;

                // Load any existing snapshot rows created at dispatch time
                var existingUsages = await _db.Set<PrintJobToolheadUsage>()
                    .Where(u => u.PrintJobId == job.Id)
                    .ToListAsync(ct);
                var existingByIndex = existingUsages.ToDictionary(u => u.ToolheadIndex);

                // Get toolhead spool assignments for this printer (fallback only)
                var toolheads = await _db.Toolheads
                    .Where(t => t.PrinterId == printerId)
                    .OrderBy(t => t.Index)
                    .ToListAsync(ct);

                // Build consumption list for batch operation
                var consumptions = new List<(int spoolId, double grams)>();

                foreach (var (toolIndex, grams) in perExtruderUsage)
                {
                    if (existingByIndex.TryGetValue(toolIndex, out var existing))
                    {
                        CanonicalSpoolIdentity? identity = CreateSpoolIdentity(
                            printer,
                            existing.SpoolmanSpoolId);
                        _ = existing.RecordAuthoritativeUsage(grams, identity);
                    }
                    else
                    {
                        // No snapshot row — create a new one using live toolhead data. Backend
                        // per-extruder usage is keyed by 0-based G-code tool index, so translate
                        // each stored toolhead through the mapper to bind MMU gates (stored 1-based)
                        // to the correct extruder instead of shifting by one gate (issue #711
                        // round-10 Finding 2).
                        var toolhead = toolheads.FirstOrDefault(t =>
                            ToolheadIndexMapper.ToFilamentSourceGcodeToolIndex(
                                t,
                                toolheads) == toolIndex);
                        int? liveSpoolId = toolhead?.CurrentSpoolId is int candidateSpoolId &&
                            await IsKnownSpoolAsync(candidateSpoolId, job.Id, ct)
                                ? candidateSpoolId
                                : null;
                        var usage = new PrintJobToolheadUsage
                        {
                            Id = Guid.NewGuid(),
                            PrintJobId = job.Id,
                            ToolheadIndex = toolIndex,
                            SpoolmanSpoolId = liveSpoolId,
                            FilamentUsageGrams = grams,
                            FilamentName = toolhead?.CurrentMaterial,
                            FilamentColor = toolhead?.CurrentFilamentColor
                        };
                        _ = usage.RecordAuthoritativeUsage(
                            grams,
                            CreateSpoolIdentity(printer, usage.SpoolmanSpoolId));
                        _db.Set<PrintJobToolheadUsage>().Add(usage);
                        existing = usage;
                    }

                    // Add to batch consumption list using the record's spool (snapshotted or live)
                    // New rows were resolved above; dispatch-time snapshot rows are resolved here.
                    if (existing.SpoolmanSpoolId is int consumedSpoolId && grams > 0 &&
                        (!existingByIndex.ContainsKey(toolIndex) ||
                         await IsKnownSpoolAsync(consumedSpoolId, job.Id, ct)))
                    {
                        consumptions.Add((consumedSpoolId, grams));
                    }
                }

                if (consumptions.Count > 0)
                {
                    return new FilamentDebit(consumptions, Batch: true);
                }
            }
            else
            {
                // Single-spool path (existing behavior)
                double? usageGrams = null;
                bool isAuthoritative = false;
                if (client is ISupportsFilamentUsageQuery usageQuery)
                {
                    usageGrams = await usageQuery.GetLastJobFilamentUsageGramsAsync(
                        printer.ServerUrl, credential, ct);
                    isAuthoritative = usageGrams.HasValue;
                }

                // Fallback to slicer estimate if no actual data
                usageGrams ??= job.EstimatedFilamentUsage;

                // Aggregate (non-per-extruder) usage can only be charged to a spool when the
                // printer's loaded spool is unambiguous; otherwise usage is not attributed.
                List<Toolhead> printerToolheads = await _db.Toolheads
                    .Where(t => t.PrinterId == printerId)
                    .ToListAsync(ct);
                Toolhead? attributedToolhead = ResolveAggregateUsageToolhead(printerToolheads);
                if (attributedToolhead?.CurrentSpoolId is int candidateSpoolId &&
                    !await IsKnownSpoolAsync(candidateSpoolId, job.Id, ct))
                {
                    attributedToolhead = null;
                }

                if (usageGrams is > 0)
                {
                    job.ActualFilamentUsage = usageGrams;

                    // Upsert single toolhead usage record (snapshot may already exist)
                    var existingSingle = await _db.Set<PrintJobToolheadUsage>()
                        .FirstOrDefaultAsync(u => u.PrintJobId == job.Id && u.ToolheadIndex == 0, ct);

                    if (existingSingle is not null)
                    {
                        if (isAuthoritative)
                        {
                            _ = existingSingle.RecordAuthoritativeUsage(
                                usageGrams.Value,
                                CreateSpoolIdentity(printer, existingSingle.SpoolmanSpoolId));
                        }
                        else
                        {
                            existingSingle.RecordEstimatedUsage(usageGrams.Value);
                        }
                    }
                    else
                    {
                        var primaryToolhead = attributedToolhead
                            ?? PrinterLoadedSpoolResolver.ResolveActiveSpoolToolhead(printerToolheads);

                        if (primaryToolhead is not null)
                        {
                            var usage = new PrintJobToolheadUsage
                            {
                                Id = Guid.NewGuid(),
                                PrintJobId = job.Id,
                                ToolheadIndex = 0,
                                SpoolmanSpoolId = attributedToolhead?.CurrentSpoolId,
                                FilamentUsageGrams = usageGrams,
                                FilamentName = primaryToolhead.CurrentMaterial,
                                FilamentColor = primaryToolhead.CurrentFilamentColor
                            };
                            if (isAuthoritative)
                            {
                                _ = usage.RecordAuthoritativeUsage(
                                    usageGrams.Value,
                                    CreateSpoolIdentity(printer, usage.SpoolmanSpoolId));
                            }
                            else
                            {
                                usage.RecordEstimatedUsage(usageGrams.Value);
                            }

                            _db.Set<PrintJobToolheadUsage>().Add(usage);
                        }
                    }
                }

                // Record consumption in Spoolman against the unambiguously loaded spool only
                int? activeSpoolId = attributedToolhead?.CurrentSpoolId;
                if (activeSpoolId is null && usageGrams is > 0)
                {
                    _logger.LogDebug(
                        "[PrintJobCompletionService] Skipping spool deduction for job {JobId}: no unambiguous loaded spool on printer {PrinterId}",
                        job.Id,
                        printerId);
                }

                if (activeSpoolId is int consumedSpoolId && usageGrams is > 0)
                {
                    return new FilamentDebit([(consumedSpoolId, usageGrams.Value)], Batch: false);
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[PrintJobCompletionService] Failed to fetch/record filament usage for job {JobId} — continuing completion",
                job.Id);
            return null;
        }
    }

    private sealed record FilamentDebit(List<(int SpoolId, double Grams)> Items, bool Batch);

    private async Task<bool> ConsumeFilamentAsync(Guid jobId, FilamentDebit? debit, CancellationToken ct)
    {
        if (debit is null || _spoolmanService is null)
        {
            return false;
        }

        try
        {
            if (debit.Batch)
            {
                int count = await _spoolmanService.ConsumeMultipleFilamentsAsync(debit.Items, ct);
                _logger.LogInformation("Consumed filament from {Count}/{Total} spools for job {JobId}", count, debit.Items.Count, jobId);
                return count > 0;
            }

            var (spoolId, grams) = debit.Items.Single();
            bool consumed = await _spoolmanService.ConsumeFilamentAsync(spoolId, grams, ct);
            if (consumed)
            {
                _logger.LogInformation("Recorded {Grams:F1}g on spool {SpoolId} for job {JobId}", grams, spoolId, jobId);
            }

            return consumed;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Spoolman consumption failed after terminal commit for job {JobId}", jobId);
            return false;
        }
    }

    /// <summary>
    /// Resolves a spool id before any usage is deducted so an unknown or deleted spool simply
    /// leaves the print untracked (issue #3947) instead of reaching a consumption failure.
    /// </summary>
    private async Task<bool> IsKnownSpoolAsync(int spoolId, Guid jobId, CancellationToken ct)
    {
        if (_spoolmanService is null)
        {
            return false;
        }

        if (await _spoolmanService.GetSpoolByIdAsync(spoolId, ct) is not null)
        {
            return true;
        }

        _logger.LogDebug(
            "[PrintJobCompletionService] Spool {SpoolId} is not known; job {JobId} usage is not tracked",
            spoolId,
            jobId);
        return false;
    }

    /// <summary>
    /// The toolhead whose spool aggregate (non-per-extruder) usage may be charged to. Aggregate
    /// usage cannot say which filament source fed the print, so it is attributed only when the
    /// printer has exactly one filament-source toolhead (counting sources with and without a known
    /// spool) and <see cref="PrinterLoadedSpoolResolver"/> resolves a known active spool. Returns
    /// <c>null</c> otherwise, in which case no usage is deducted.
    /// </summary>
    internal static Toolhead? ResolveAggregateUsageToolhead(IReadOnlyList<Toolhead> toolheads)
    {
        int sourceCount = toolheads.Count(t => ToolheadIndexMapper.IsFilamentSource(t, toolheads));
        if (sourceCount != 1 ||
            PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(toolheads) is not int spoolId)
        {
            return null;
        }

        Toolhead? active = PrinterLoadedSpoolResolver.ResolveActiveSpoolToolhead(toolheads);
        return active?.CurrentSpoolId == spoolId
            ? active
            : toolheads
                .Where(t => t.IsPrimary && t.CurrentSpoolId == spoolId)
                .OrderBy(t => t.Index)
                .FirstOrDefault();
    }

    private CanonicalSpoolIdentity? CreateSpoolIdentity(
        Printer printer,
        int? spoolId)
        => spoolId.HasValue
            ? CanonicalSpoolIdentity.FromPrinter(
                printer,
                spoolId.Value,
                _spoolmanService?.GetConfig()?.BaseUrl)
            : null;

    /// <summary>
    /// Broadcasts a job queue update via SignalR to notify clients of the status change.
    /// </summary>
    private async Task BroadcastJobQueueUpdateAsync(Guid printerId, CancellationToken ct)
    {
        try
        {
            // Get updated job list for this printer
            var jobs = await _db.PrintJobs
                .Include(j => j.GcodeFile)
                .Where(j => j.AssignedPrinterId == printerId)
                .OrderByDescending(j => j.QueuedAt)
                .Take(10)
                .Select(j => new
                {
                    j.Id,
                    Name = j.Name ?? j.GcodeFile!.Name,
                    j.Status,
                    Priority = (PrintJobPriority)j.Priority,
                    j.QueuedAt,
                    j.ActualStartTime,
                    j.ActualEndTime
                })
                .ToListAsync(ct);

            var update = new
            {
                PrinterId = printerId,
                Jobs = jobs
            };

            await _hub.Clients.Group(AuthorizedHubGroups.Farm).SendAsync("jobqueueupdate", update, ct);

            _logger.LogDebug(
                "[PrintJobCompletionService] Broadcasted jobqueueupdate for printer {PrinterId} with {JobCount} jobs",
                printerId,
                jobs.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PrintJobCompletionService] Failed to broadcast job queue update");
        }
    }

    /// <inheritdoc />
    public async Task<int> SyncOrphanedPrintingJobsAsync(
        Func<Guid, PrinterStatusCacheSnapshot?> printerStateLookup,
        string actorSubject,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(printerStateLookup);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorSubject);

        _logger.LogDebug("[PrintJobCompletionService] Running orphaned job reconciliation...");

        // Generic cached-state reconciliation is safe only for jobs whose backend
        // acceptance was already proven. Starting/Paused and uncertain attempts are
        // resolved exclusively by exact backend reconciliation.
        List<PrintJob> orphanedJobs = await _db.PrintJobs
            .Include(j => j.GcodeFile)
            .Include(j => j.AssignedPrinter)
            .Where(j =>
                j.Status == PrintJobStatus.Printing &&
                !_db.QueueDispatchOutbox.Any(command =>
                    command.AggregateId == j.Id &&
                    command.EventType == BackendControlCommandConsumerService.EventType &&
                    (command.Status == QueueOutboxEventStatus.Processing ||
                     (command.Status == QueueOutboxEventStatus.DeadLettered &&
                      command.FailureCode == "manual_control_reconciliation_required"))) &&
                !_db.QueueDispatchAttempts.Any(attempt =>
                    attempt.PrintJobId == j.Id &&
                    (attempt.Outcome == DispatchAttemptOutcome.InProgress ||
                     attempt.Outcome == DispatchAttemptOutcome.Unknown ||
                     attempt.RequiresReconciliation)))
            .ToListAsync(ct);

        if (orphanedJobs.Count == 0)
        {
            _logger.LogDebug("[PrintJobCompletionService] No orphaned jobs found.");
            return 0;
        }

        _logger.LogInformation(
            "[PrintJobCompletionService] Found {Count} potentially orphaned jobs in Starting/Printing status",
            orphanedJobs.Count);

        int syncedCount = 0;
        HashSet<Guid> printersToNotify = [];
        List<Guid> completedJobIds = [];

        // Track which jobs went terminal on each printer so we can release leases atomically.
        // Key = printerId; Value = (list of terminal jobs, outcome to record)
        var terminalJobsByPrinter = new Dictionary<Guid, (List<PrintJob> jobs, DispatchAttemptOutcome outcome)>();
        var candidates = new List<(PrintJob Job, Guid PrinterId, QueueDispatchAttempt? Attempt, bool External,
            string CachedState, string? TerminalFailure, ControlPrinterSnapshot? PollSource)>();

        foreach (PrintJob job in orphanedJobs)
        {
            if (!job.AssignedPrinterId.HasValue)
            {
                _logger.LogWarning(
                    "[PrintJobCompletionService] Job {JobId} has no assigned printer, skipping",
                    job.Id);
                continue;
            }

            // Skip jobs that have only recently entered Starting/Printing status.
            // The printer may still be idle because the file is uploading or the
            // print hasn't physically started yet.
            DateTime jobActiveTime = job.ActualStartTime ?? job.UpdatedAt;
            TimeSpan elapsed = DateTime.UtcNow - jobActiveTime;
            if (elapsed < OrphanedJobMinAge)
            {
                _logger.LogDebug(
                    "[PrintJobCompletionService] Job {JobId} is only {Elapsed} old (min {Min}), skipping orphan check",
                    job.Id,
                    elapsed,
                    OrphanedJobMinAge);
                continue;
            }

            bool verbose = _diagnostics?.IsEnabled(DiagnosticChannels.OrphanedJobSync) == true;

            _logger.Log(
                verbose ? LogLevel.Warning : LogLevel.Debug,
                "[OrphanedJobSync] Evaluating job {JobId} ({JobName}): Status={Status}, ActualStartTime={ActualStartTime}, UpdatedAt={UpdatedAt}, ActiveTime={ActiveTime}, Elapsed={Elapsed}",
                job.Id,
                job.Name ?? job.GcodeFile?.Name ?? "Unknown",
                job.Status,
                job.ActualStartTime?.ToString("o") ?? "(null)",
                job.UpdatedAt.ToString("o"),
                jobActiveTime.ToString("o"),
                elapsed);

            Guid printerId = job.AssignedPrinterId.Value;
            PrinterDispatchState? activeState = await _db.PrinterDispatchStates
                .FirstOrDefaultAsync(
                    state => state.PrinterId == printerId,
                    ct);
            QueueDispatchAttempt? activeAttempt =
                activeState?.ActiveDispatchAttemptId is Guid activeAttemptId
                    ? await _db.QueueDispatchAttempts.FirstOrDefaultAsync(
                        attempt =>
                            attempt.Id == activeAttemptId &&
                            attempt.PrintJobId == job.Id &&
                            attempt.Outcome == DispatchAttemptOutcome.Accepted,
                        ct)
                    : null;
            bool hasAcceptedDispatchLease =
                activeState?.ActiveJobId == job.Id &&
                activeAttempt is not null &&
                !activeState.PhysicalControlCommandId.HasValue;
            bool isExternallyObservedJob = IsExternallyObservedJob(job, printerId);

            if (!hasAcceptedDispatchLease && !isExternallyObservedJob)
            {
                continue;
            }

            PrinterStatusCacheSnapshot? currentPrinterSnapshot = printerStateLookup(printerId);
            string? currentPrinterState = currentPrinterSnapshot?.Status.State;
            DateTime activeSince = activeAttempt?.ClaimedAtUtc ?? jobActiveTime;
            if (currentPrinterSnapshot?.Status.PollSource is { } poll &&
                (poll.StartedAtUtc is not DateTime started || started < activeSince || started > currentPrinterSnapshot.UpdatedAtUtc))
            {
                continue;
            }

            string?[] jobIdentities =
            [
                activeAttempt?.BackendFileName,
                activeAttempt?.BackendFileIdentity,
                activeAttempt?.BackendJobId,
                activeAttempt?.BackendCommandId,
                job.GcodeFile?.Name,
                job.GcodeFile?.FileName,
                job.Name,
                job.ExternalJobId,
            ];
            if (currentPrinterSnapshot is not null &&
                IsForeignInterruption(currentPrinterSnapshot, currentPrinterSnapshot.Status.PollSource?.Printer,
                    activeAttempt, activeSince, jobIdentities))
            {
                _logger.LogDebug("Ignoring foreign printer evidence for interrupted job {JobId}", job.Id);
                continue;
            }

            string? terminalFailureState = TerminalFailureStateDuringJob(
                currentPrinterSnapshot, currentPrinterState, activeSince, jobIdentities);

            _logger.Log(
                verbose ? LogLevel.Warning : LogLevel.Debug,
                "[OrphanedJobSync] Printer {PrinterId} cached state='{CachedState}' terminal failure evidence='{TerminalFailureState}' for job {JobId} (job status={JobStatus})",
                printerId,
                currentPrinterState ?? "(null/offline)",
                terminalFailureState ?? "(none)",
                job.Id,
                job.Status);

            if (currentPrinterSnapshot is null || currentPrinterState is null)
            {
                _logger.LogDebug(
                    "[PrintJobCompletionService] Printer {PrinterId} state unknown/offline, skipping job {JobId}",
                    printerId,
                    job.Id);
                continue;
            }

            if (isExternallyObservedJob &&
                !PrinterStatusFreshness.IsFreshOnline(currentPrinterSnapshot, DateTime.UtcNow))
            {
                _logger.LogDebug(
                    "[PrintJobCompletionService] Printer {PrinterId} state is stale/offline, skipping external job {JobId}",
                    printerId,
                    job.Id);
                continue;
            }

            // A STOPPED poll without attributable preceding activity is not a successful finish.
            if (IsCompletionState(currentPrinterState) &&
                (!CanCreditCachedCompletion(currentPrinterSnapshot, activeAttempt, activeSince, jobIdentities) ||
                 (terminalFailureState is null && currentPrinterSnapshot.Status.PollSource is not null &&
                  PrinterStateClassifier.IsPrintTerminatedState(currentPrinterSnapshot.Status.RawActivityState))))
            {
                _logger.LogDebug(
                    "Ignoring offline or ambiguous cached completion for job {JobId} on printer {PrinterId}",
                    job.Id, printerId);
                continue;
            }

            if (terminalFailureState is not null || IsCompletionState(currentPrinterState) || IsFailureState(currentPrinterState))
            {
                candidates.Add((job, printerId, activeAttempt, isExternallyObservedJob, currentPrinterState, terminalFailureState,
                    currentPrinterSnapshot.Status.PollSource?.Printer));
            }
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        await using QueueOutboxTransactionScope transaction = await QueueOutboxTransactionScope.BeginAsync(_db, ct);

        // As with a terminal callback, freeze the source before taking the sequence lock.
        foreach (Guid id in candidates.Select(c => c.PrinterId).Distinct().Order())
        {
            await BackendControlCommandConsumerService.LockPrinterAsync(_db, id, ct);
        }

        await BackendControlCommandConsumerService.LockObservationWritesAsync(_db, ct);
        foreach (var (job, printerId, activeAttempt, isExternallyObservedJob, cachedPrinterState, terminalFailureState, pollSource) in candidates)
        {
            // An external row may have acquired synthetic ownership without a job revision change.
            var owner = await _db.PrinterDispatchStates.AsNoTracking()
                .Where(s => s.PrinterId == printerId && s.ActiveJobId == job.Id)
                .Select(s => new { s.ActiveDispatchAttemptId, s.PhysicalControlCommandId })
                .SingleOrDefaultAsync(ct);
            if (owner?.PhysicalControlCommandId is not null || owner?.ActiveDispatchAttemptId != activeAttempt?.Id ||
                (pollSource is not null && pollSource != await ControlPrinterSnapshot.ReadAsync(_db, printerId, ct)) ||
                (activeAttempt is null && job.AssignedPrinter is { } original &&
                 !await _db.Printers.AnyAsync(p => p.Id == printerId && p.Revision == original.Revision, ct)) ||
                (activeAttempt is not null &&
                 (!await ControlPrinterSnapshot.MatchesTerminalSourceAsync(_db, activeAttempt, null, ct) ||
                  await HasUnresolvedControlAsync(job.Id, activeAttempt.Id, null, ct))))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(activeAttempt?.BackendJobId) &&
                await BackendControlCommandConsumerService.HasAbortFenceAsync(_db, activeAttempt, ct))
            {
                continue;
            }

            // Apply retained failure evidence only after the cached-state and Abort fences.
            string currentPrinterState = terminalFailureState ?? cachedPrinterState;
            if (IsCompletionState(currentPrinterState))
            {
                _logger.LogInformation(
                    "[PrintJobCompletionService] Syncing orphaned job {JobId} ({JobName}) - printer {PrinterId} is now in state '{State}'",
                    job.Id,
                    job.Name ?? job.GcodeFile?.Name ?? "Unknown",
                    printerId,
                    currentPrinterState);

                // Multi-copy support (#1742): a completion-state observation only
                // finishes the *current* copy. Increment CompletedCopies and only
                // transition to Completed once all copies are done; otherwise
                // requeue for the next copy, same as
                // MarkCurrentJobAsCompletedAsync's primary completion loop.
                DateTime observedCompletedAtUtc = DateTime.UtcNow;
                job.ActiveExternalPrinterId = null;
                job.CompletedCopies++;

                if (job.CompletedCopies >= job.Copies)
                {
                    job.Status = PrintJobStatus.Completed;
                    job.ActualEndTime = observedCompletedAtUtc;

                    if (job.ActualStartTime.HasValue)
                    {
                        job.ActualPrintTime = job.ActualEndTime - job.ActualStartTime;
                    }

                    completedJobIds.Add(job.Id);
                }
                else
                {
                    job.Status = PrintJobStatus.Queued;
                    job.ActualStartTime = null;
                    job.UpdatedAt = observedCompletedAtUtc;
                }

                syncedCount++;
                printersToNotify.Add(printerId);

                if (!terminalJobsByPrinter.TryGetValue(printerId, out var completedEntry))
                {
                    terminalJobsByPrinter[printerId] = ([job], DispatchAttemptOutcome.Accepted);
                }
                else
                {
                    completedEntry.jobs.Add(job);
                }
            }
            else if (terminalFailureState is not null || IsFailureState(currentPrinterState))
            {
                _logger.LogWarning(
                    "[PrintJobCompletionService] Syncing orphaned job {JobId} ({JobName}) as FAILED - printer {PrinterId} is in state '{State}'",
                    job.Id,
                    job.Name ?? job.GcodeFile?.Name ?? "Unknown",
                    printerId,
                    currentPrinterState);

                job.Status = PrintJobStatus.Failed;
                job.ActiveExternalPrinterId = null;
                job.ActualEndTime = DateTime.UtcNow;
                job.FailureReason = terminalFailureState is null
                    ? $"Orphaned job synced - printer was in {currentPrinterState} state after restart"
                    : $"Orphaned job synced - printer reported {terminalFailureState} before cached state {cachedPrinterState}";

                syncedCount++;
                printersToNotify.Add(printerId);

                if (!terminalJobsByPrinter.TryGetValue(printerId, out var failedEntry))
                {
                    terminalJobsByPrinter[printerId] = ([job], DispatchAttemptOutcome.FailedBeforeStart);
                }
                else
                {
                    failedEntry.jobs.Add(job);
                }
            }

            if (job.Status is PrintJobStatus.Completed or PrintJobStatus.Failed or PrintJobStatus.Queued)
            {
                string reasonCode = job.Status switch
                {
                    PrintJobStatus.Completed => "orphan_sync_completed",
                    PrintJobStatus.Queued => "orphan_sync_copy_completed",
                    _ => "orphan_sync_failed",
                };
                _ = QueueAuditWriter.Add(
                    _db,
                    actorSubject,
                    QueueAuditOperations.Reconciliation,
                    QueueAuditOutcomes.Success,
                    nameof(PrintJob),
                    resourceId: job.Id,
                    printerId: printerId,
                    printJobId: job.Id,
                    dispatchAttemptId: activeAttempt?.Id,
                    reasonCode: reasonCode,
                    jobRowVersion: job.RowVersion,
                    detail: new
                    {
                        source = "orphan_sync",
                        jobSource = isExternallyObservedJob ? "external" : "dispatch",
                        observedPrinterState = cachedPrinterState,
                        terminalFailureState,
                        fromState = PrintJobStatus.Printing.ToString(),
                        toState = job.Status.ToString(),
                    });
            }
        }

        if (syncedCount > 0)
        {
            // Release the matching dispatch lease for each terminal printer atomically
            // in the same SaveChangesAsync call as the job status changes.
            foreach (KeyValuePair<Guid, (List<PrintJob> jobs, DispatchAttemptOutcome outcome)> kv in terminalJobsByPrinter)
            {
                await ReleaseLeaseForTerminalJobsAsync(kv.Key, kv.Value.jobs, kv.Value.outcome, ct);

                // Emit one durable lifecycle event per terminal job so the outbox publisher
                // broadcasts the orphan-sync result to authorized groups. All events are
                // committed in the SAME SaveChangesAsync call as the lease releases.
                foreach (PrintJob terminalJob in kv.Value.jobs)
                {
                    string eventType = terminalJob.Status switch
                    {
                        PrintJobStatus.Completed => DispatchClaimService.EventTypeJobCompleted,

                        // Multi-copy support (#1742): requeued for the next copy is an
                        // in-set transition (Printing -> Queued), not a genuine exit from
                        // the active set, so use the non-membership-changing event type --
                        // same convention as MarkCurrentJobAsCompletedAsync.
                        PrintJobStatus.Queued => DispatchClaimService.EventTypeJobCopyCompleted,
                        _ => DispatchClaimService.EventTypeJobOrphanSynced,
                    };

                    await WriteTerminalOutboxEventAsync(
                        terminalJob,
                        kv.Key,
                        eventType,
                        failureCode: terminalJob.Status == PrintJobStatus.Failed ? "orphan_sync_failure" : null,
                        extraDetails: new { outcome = kv.Value.outcome.ToString(), source = "orphan_sync" },
                        ct);
                }
            }

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            _logger.LogInformation(
                "[PrintJobCompletionService] Synced {Count} orphaned jobs",
                syncedCount);

            foreach (Guid completedJobId in completedJobIds)
            {
                ScheduleDetailedCostBreakdown(completedJobId);
            }

            // Broadcast updates for affected printers
            foreach (Guid printerId in printersToNotify)
            {
                await BroadcastJobQueueUpdateAsync(printerId, ct);
            }
        }

        return syncedCount;
    }

    /// <summary>
    /// Adds a durable terminal lifecycle outbox event to the context in preparation for the
    /// next <see cref="AppDbContext.SaveChangesAsync"/> call. Only writes when
    /// <see cref="_sequenceAllocator"/> is available so backward-compatible callers that omit
    /// the allocator are not affected.
    /// </summary>
    private async Task WriteTerminalOutboxEventAsync(
        PrintJob job,
        Guid printerId,
        string eventType,
        string? failureCode,
        object extraDetails,
        CancellationToken ct)
    {
        if (_sequenceAllocator is null)
        {
            return;
        }

        QueueDispatchAttempt? dispatchAttempt = _db.QueueDispatchAttempts.Local
            .Where(attempt => attempt.PrintJobId == job.Id)
            .OrderByDescending(attempt => attempt.AttemptNumber)
            .ThenByDescending(attempt => attempt.ClaimedAtUtc)
            .FirstOrDefault()
            ?? await _db.QueueDispatchAttempts
                .AsNoTracking()
                .Where(attempt => attempt.PrintJobId == job.Id)
                .OrderByDescending(attempt => attempt.AttemptNumber)
                .ThenByDescending(attempt => attempt.ClaimedAtUtc)
                .FirstOrDefaultAsync(ct);
        await DispatchClaimService.AddLifecycleOutboxEventAsync(
            _db,
            _sequenceAllocator,
            eventType,
            aggregateId: job.Id,
            printerId: printerId,
            attemptId: dispatchAttempt?.Id,
            aggregateRowVersion: job.RowVersion,
            failureCode: failureCode,
            payloadJson: System.Text.Json.JsonSerializer.Serialize(new
            {
                jobId = job.Id,
                printerId,
                attemptId = dispatchAttempt?.Id,
                jobStatus = job.Status.ToString(),
                jobKind = job.JobKind?.ToString() ?? "Standard",
                failureReason = job.FailureReason,
                details = extraDetails,
            }),
            ct);
    }

    /// <summary>
    /// Schedules detailed cost breakdown using the JobCostCalculationService if available.
    /// </summary>
    private void ScheduleDetailedCostBreakdown(Guid jobId)
    {
        if (_serviceScopeFactory is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using IServiceScope scope = _serviceScopeFactory.CreateScope();
                    IJobCostCalculationService costService = scope.ServiceProvider.GetRequiredService<IJobCostCalculationService>();
                    await costService.CalculateAndStoreCostsAsync(jobId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[PrintJobCompletionService] Background cost calculation failed for job {JobId}", jobId);
                }
            });

            return;
        }

        if (_jobCostCalculationService is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _jobCostCalculationService.CalculateAndStoreCostsAsync(jobId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PrintJobCompletionService] Background cost calculation failed for job {JobId}", jobId);
            }
        });
    }

    private async Task<bool> ConfirmTerminalTargetAsync(
        Guid printerId, PrinterTerminalObservation observation, PrintJob job, Guid? attemptId,
        bool ambiguousIdle, QueueOutboxTransactionScope transaction, CancellationToken ct)
    {
        await BackendControlCommandConsumerService.LockPrinterAsync(_db, printerId, ct);

        // A caller may already have tracked this printer before the callback began.
        if (_db.PrinterDispatchStates.Local.FirstOrDefault(s => s.PrinterId == printerId) is { } tracked)
        {
            await _db.Entry(tracked).ReloadAsync(ct);
        }

        var current = await LoadFencedTerminalJobsAsync(printerId, observation, ct, ambiguousIdle, (job, attemptId));
        if (current.Jobs.Count != 0)
        {
            return true;
        }

        // A peer may now own the cancellation, or a replacement may reuse the same job.
        // Discard only this callback's staged changes before committing any evidence transfer.
        foreach (var usage in _db.ChangeTracker.Entries<PrintJobToolheadUsage>()
            .Where(e => e.Entity.PrintJobId == job.Id && e.State is EntityState.Modified or EntityState.Added).ToList())
        {
            usage.State = EntityState.Detached;
        }

        _db.Entry(job).State = EntityState.Detached;
        if (observation.CancellationFallback is not null)
        {
            await _db.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        observation.PollCommitted = current.RetainedCancellation && observation.PollSource is not null && transaction.OwnsTransaction;
        return false;
    }

    private readonly record struct TerminalTarget(List<PrintJob> Jobs, Guid? AttemptId, bool RetainedCancellation = false);

    private Task<bool> HasUnresolvedControlAsync(Guid? jobId, Guid attemptId, Guid? except, CancellationToken ct) =>
        _db.QueueDispatchOutbox.AnyAsync(
            command => command.AggregateId == jobId && command.AttemptId == attemptId && command.Id != except &&
                command.EventType == BackendControlCommandConsumerService.EventType &&
                (command.Status == QueueOutboxEventStatus.Pending ||
                 command.Status == QueueOutboxEventStatus.Processing ||
                 (command.Status == QueueOutboxEventStatus.DeadLettered &&
                  command.FailureCode == "manual_control_reconciliation_required")),
            ct);

    private async Task<TerminalTarget> LoadFencedTerminalJobsAsync(
        Guid printerId,
        PrinterTerminalObservation observation,
        CancellationToken ct,
        bool ambiguousIdle = false,
        (PrintJob Job, Guid? AttemptId)? original = null)
    {
        ArgumentNullException.ThrowIfNull(observation);

        // A STOPPED notification may write a receipt on the first read, before
        // filament I/O. Serialize that write too, not only the final job update.
        await using QueueOutboxTransactionScope? receipt = original is null && observation.IsCancellation && observation.PollSource is not null
            ? await QueueOutboxTransactionScope.BeginAsync(_db, ct) : null;
        if (receipt is not null)
        {
            await BackendControlCommandConsumerService.LockPrinterAsync(_db, printerId, ct);
        }

        if (observation.PollSource is { } source &&
            (source != await ControlPrinterSnapshot.ReadAsync(_db, printerId, ct) || observation.IsCurrentPoll?.Invoke() != true))
        {
            observation.PollSourceChanged = true;
            return new([], null);
        }

        if (observation.ProbeSource is { } probe && probe != await ControlPrinterSnapshot.ReadAsync(_db, printerId, ct))
        {
            return new([], null);
        }

        // Capture identity, not a concurrency token that can change during external I/O.
        // Only the final locked read should supply the tracked state used for lease release.
        PrinterDispatchState? state = await (original is null ? _db.PrinterDispatchStates.AsNoTracking() : _db.PrinterDispatchStates)
            .SingleOrDefaultAsync(candidate => candidate.PrinterId == printerId, ct);
        if (original is { } expected &&
            (state?.ActiveDispatchAttemptId != expected.AttemptId ||
             !await _db.PrintJobs.WhereOccupiesPrinter().AnyAsync(
                 j => j.Id == expected.Job.Id && j.AssignedPrinterId == printerId && j.Revision == expected.Job.Revision,
                 ct)))
        {
            return new([], null);
        }

        // Every backend uses this path, including filename-only callbacks after a
        // backend change. Recheck under the printer lock after any filament I/O.
        var snapshot = observation.IsHistoryJobId ? null : _statusCache?.GetSnapshot(printerId);
        if (state?.ActiveDispatchAttemptId is Guid activeAttemptId)
        {
            var rejection = observation.DurableAbort;
            if (state.PhysicalControlCommandId != rejection?.Id ||
                (rejection is not null && (!observation.IsHistoryJobId || observation.ProbeSource is null ||
                 state.PhysicalControlAttemptId != activeAttemptId)) ||
                await HasUnresolvedControlAsync(state.ActiveJobId, activeAttemptId, rejection?.Id, ct))
            {
                _logger.LogInformation(
                    "Deferred terminal callback for printer {PrinterId}; control command for " +
                    "attempt {AttemptId} requires exact reconciliation",
                    printerId,
                    activeAttemptId);
                return new([], null);
            }

            if (observation.DispatchAttemptId.HasValue &&
                observation.DispatchAttemptId.Value != activeAttemptId)
            {
                return new([], null);
            }

            QueueDispatchAttempt? attempt = await _db.QueueDispatchAttempts
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate => candidate.Id == activeAttemptId, ct);
            if (attempt?.PrintJobId is null || attempt.PrinterId != printerId ||
                state.ActiveJobId != attempt.PrintJobId ||
                observation.PollStartedAtUtc < attempt.ClaimedAtUtc ||
                (original is { } captured && captured.Job.Id != attempt.PrintJobId) ||
                (snapshot is not null && IsForeignInterruption(
                    snapshot, observation.PollSource, attempt, attempt.ClaimedAtUtc,
                    [attempt.BackendFileName, attempt.BackendFileIdentity, attempt.BackendJobId, attempt.BackendCommandId])) ||
                !await ControlPrinterSnapshot.MatchesTerminalSourceAsync(_db, attempt, observation, ct) ||
                !MatchesAttemptIdentity(attempt, observation))
            {
                _logger.LogWarning(
                    "Ignored stale terminal callback for printer {PrinterId}; active attempt {AttemptId} " +
                    "did not match backend identity '{BackendIdentity}'",
                    printerId,
                    activeAttemptId,
                    observation.BackendIdentity ?? "(missing)");
                return new([], null);
            }

            if (original is not null && observation.CancellationFallback is { } retiring &&
                await BackendControlCommandConsumerService.DeferCancellationFallbackAsync(
                    _db, attempt, retiring, terminalWrite: true, ct))
            {
                return new([], null);
            }

            if (attempt.Outcome == DispatchAttemptOutcome.Accepted && !string.IsNullOrWhiteSpace(attempt.BackendJobId))
            {
                if (observation.IsCancellation &&
                    await BackendControlCommandConsumerService.TryRecordCancellationAsync(_db, attempt, ct))
                {
                    // Capture the owner before either the initial or final locked commit can fail.
                    observation.StagedCancellationAttemptId = attempt.Id;

                    // A filename can identify the callback, but only exact history proves an Abort.
                    if (receipt is not null)
                    {
                        await receipt.CommitAsync(ct);
                        observation.PollCommitted = receipt.OwnsTransaction;
                    }

                    // On the final locked read the outer transaction still owns the write.
                    return new([], null, RetainedCancellation: true);
                }

                if (ambiguousIdle &&
                    await BackendControlCommandConsumerService.HasAbortFenceAsync(_db, attempt, ct))
                {
                    return new([], null);
                }
            }

            if (original is { } confirmed)
            {
                if (rejection is not null && (_sequenceAllocator is null ||
                    !await BackendControlCommandConsumerService.TryStageTerminalRejectionAsync(
                        _db, _sequenceAllocator, state, attempt, rejection, ct)))
                {
                    return new([], null);
                }

                var job = confirmed.Job;
                if (job.Status is PrintJobStatus.Queued or PrintJobStatus.Completed)
                {
                    await PreserveCompletedOccurrenceAsync(job, attempt, observation, ct);
                }

                return new([confirmed.Job], activeAttemptId);
            }

            List<PrintJob> jobs = await _db.PrintJobs
                .WhereOccupiesPrinter()
                .Include(job => job.GcodeFile)
                .Include(job => job.AssignedPrinter)
                .Where(job =>
                    job.Id == attempt.PrintJobId.Value &&
                    job.AssignedPrinterId == printerId)
                .ToListAsync(ct);
            return new(jobs, activeAttemptId);
        }

        if (observation.DispatchAttemptId.HasValue ||
            string.IsNullOrWhiteSpace(observation.BackendIdentity))
        {
            return new([], null);
        }

        bool IsForeignLegacy(PrintJob job)
        {
            if (snapshot is null)
            {
                return false;
            }

            // An intermediate copy may already have staged a reset of ActualStartTime.
            var entry = _db.Entry(job);
            DateTime activeSince = entry.Property(j => j.ActualStartTime).OriginalValue ??
                entry.Property(j => j.UpdatedAt).OriginalValue;
            return IsForeignInterruption(snapshot, observation.PollSource, null, activeSince,
                [job.GcodeFile?.Name, job.GcodeFile?.FileName, job.Name, job.ExternalJobId]);
        }

        if (original is { } legacy)
        {
            return IsForeignLegacy(legacy.Job) ? new([], null) : new([legacy.Job], null);
        }

        // Backward compatibility for external/pre-upgrade active rows without a lease:
        // identify one exact job by its persisted G-code/name rather than completing every
        // active row on the printer.
        List<PrintJob> legacyCandidates = await _db.PrintJobs
            .WhereOccupiesPrinter()
            .Include(job => job.GcodeFile)
            .Include(job => job.AssignedPrinter)
            .Where(job => job.AssignedPrinterId == printerId)
            .OrderByDescending(job => job.ActualStartTime ?? job.QueuedAt)
            .ToListAsync(ct);
        PrintJob? exactLegacy = legacyCandidates.FirstOrDefault(
            job => MatchesIdentity(
                observation.BackendIdentity,
                job.GcodeFile?.Name,
                job.GcodeFile?.FileName,
                job.Name,
                job.ExternalJobId));
        if (exactLegacy is null || observation.PollStartedAtUtc < (exactLegacy.ActualStartTime ?? exactLegacy.QueuedAt) ||
            IsForeignLegacy(exactLegacy))
        {
            return new([], null);
        }

        return new([exactLegacy], null);
    }

    private static bool MatchesAttemptIdentity(
        QueueDispatchAttempt attempt,
        PrinterTerminalObservation observation)
    {
        if (observation.IsHistoryJobId)
        {
            return observation.DispatchAttemptId == attempt.Id &&
                !string.IsNullOrWhiteSpace(attempt.BackendJobId) &&
                attempt.BackendJobId == observation.BackendIdentity;
        }

        if (attempt.Outcome == DispatchAttemptOutcome.Accepted)
        {
            return MatchesIdentity(
                observation.BackendIdentity,
                attempt.BackendJobId,
                attempt.BackendCommandId,
                attempt.BackendFileIdentity,
                attempt.BackendFileName);
        }

        // The start of this attempt is not confirmed. Dispatch file names are not unique per
        // attempt, so a terminal callback for a same-name file may belong to an earlier print,
        // even when the callback names this attempt; only exact backend job/command ids are
        // attributable. Anything else is left to
        // QueueReconciliationService, which retains the lease until attribution is provable.
        return MatchesIdentity(
            observation.BackendIdentity,
            attempt.BackendJobId,
            attempt.BackendCommandId);
    }

    private static bool MatchesIdentity(string? observedIdentity, params string?[] expected)
    {
        if (string.IsNullOrWhiteSpace(observedIdentity))
        {
            return false;
        }

        string normalizedObserved = NormalizeIdentity(observedIdentity);
        string observedFileName = Path.GetFileName(normalizedObserved);
        return expected
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => NormalizeIdentity(value!))
            .Any(value =>
                string.Equals(value, normalizedObserved, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(
                    Path.GetFileName(value),
                    observedFileName,
                    StringComparison.OrdinalIgnoreCase));
    }

    private async Task PreserveCompletedOccurrenceAsync(
        PrintJob job, QueueDispatchAttempt attempt, PrinterTerminalObservation observation, CancellationToken ct)
    {
        bool intermediate = job.Status == PrintJobStatus.Queued;
        bool historyProbe = observation is { IsHistoryJobId: true, ProbeSource: not null };
        if (!historyProbe && (job.IsExternalPrint || job.WasSeededFromHistory))
        {
            return;
        }

        // The callback, not the history page, credited this copy. Preserve a
        // deferred occurrence before clearing the lease. Allow two seconds of
        // forward printer skew on a short print, never on Abort.
        DateTime completed = intermediate ? job.UpdatedAt : job.ActualEndTime ?? job.UpdatedAt;
        var report = job.ExternalJobId is null && !historyProbe
            ? await BackendControlCommandConsumerService.ConfirmEarlyReportAsync(
                _db, attempt, completed: true, completed.AddSeconds(2), ct)
            : null;
        bool linked = job.SourcePrinterId == attempt.PrinterId && !string.IsNullOrWhiteSpace(job.ExternalJobId);
        bool native = !job.IsExternalPrint && !job.WasSeededFromHistory;
        bool pendingImport = report is null && !linked && !historyProbe && native &&
            await _db.JobStateHistories.AnyAsync(h => h.JobId == job.Id && h.RetiredPrinterId != null, ct);
        if (!pendingImport && report is null && !(linked && native) && !(intermediate && historyProbe))
        {
            return;
        }

        if (intermediate)
        {
            await QueuePositionAllocator.EnsureAvailableAsync(_db, job, attempt.PrinterId, ct);
        }

        var original = _db.Entry(job).OriginalValues;
        var transition = new JobStateHistory
        {
            // At most one confirmed completion per attempt. A deferred importer
            // can supply its exact occurrence after the lease has been released.
            Id = attempt.Id,
            JobId = job.Id,
            FromState = original.GetValue<PrintJobStatus>(nameof(PrintJob.Status)).ToString(),
            ToState = job.Status.ToString(),
            TransitionedAtUtc = completed,
            CreatedAt = completed,
            Notes = intermediate ? "Copy completed on printer; additional copies remain" : "Print completed on printer",
        };
        if (pendingImport)
        {
            // The accepted UID is a lookup hint, not an occurrence. Leave
            // both bounds empty until a unique completed report supplies them.
            transition.RetiredPrinterId = attempt.PrinterId;
            transition.RetiredEndpointHash = attempt.PrinterEndpointHashAtClaim;
            if (attempt.Outcome == DispatchAttemptOutcome.Accepted && attempt.PrinterEndpointHashAtClaim is not null &&
                !string.IsNullOrWhiteSpace(attempt.BackendJobId))
            {
                transition.RetiredBackendJobId = attempt.BackendJobId;
            }
        }
        else
        {
            AbortHistoryProtection.RetireOccurrence(transition, job, attempt,
                original.GetValue<DateTime?>(nameof(PrintJob.ActualStartTime)), observation.HistoryStart,
                observation.ProbeSource?.EndpointHash ?? attempt.PrinterEndpointHashAtClaim);
        }

        // Do not expose the completed row to future writes by external
        // ID: the printer can reuse even an apparently opaque key.
        report?.Retire(transition);
        _db.JobStateHistories.Add(transition);
    }

    private static string NormalizeIdentity(string value) =>
        value.Trim().Replace('\\', '/').TrimStart('/');

    private static bool IsForeignInterruption(
        PrinterStatusCacheSnapshot snapshot, ControlPrinterSnapshot? source, QueueDispatchAttempt? attempt,
        DateTime activeSince, string?[] jobIdentities)
    {
        // Pinned owners use the locked claim check. Without a pin the first applicable
        // interruption vetoes other sources, even if they later print the same file.
        if (attempt?.PrinterEndpointHashAtClaim is not null)
        {
            return false;
        }

        foreach (var fence in snapshot.InterruptedPrints)
        {
            if (fence.ObservedAtUtc >= activeSince && CouldBeSamePrint(fence.JobName, jobIdentities))
            {
                return source?.EndpointHash != fence.EndpointHash;
            }
        }

        // A filename-only callback can precede the first publication from a new backend.
        return source is null && snapshot.Status.PollSource is not null &&
            snapshot.PendingInterruptions().Any(pending =>
                pending.ObservedAtUtc >= activeSince && CouldBeSamePrint(pending.JobName, jobIdentities));
    }

    private static bool CanCreditCachedCompletion(
        PrinterStatusCacheSnapshot snapshot, QueueDispatchAttempt? attempt, DateTime activeSince, string?[] jobIdentities)
    {
        var status = snapshot.Status;
        if (!status.IsOnline || (status.UncommittedStopAttemptId is Guid stopped && attempt?.Id == stopped))
        {
            return false;
        }

        foreach (var fence in snapshot.InterruptedPrints)
        {
            if (!fence.Recovered && status.PollSource?.Printer.EndpointHash == fence.EndpointHash &&
                fence.ObservedAtUtc >= activeSince && CouldBeSamePrint(fence.JobName, jobIdentities))
            {
                return false;
            }
        }

        return status.OfflineStopObservedAtUtc is not DateTime offlineStop || activeSince > offlineStop;
    }

    private static bool IsExternallyObservedJob(PrintJob job, Guid printerId) =>
        job.IsExternalPrint ||
        job.WasSeededFromHistory ||
        job.ActiveExternalPrinterId == printerId;

    /// <summary>
    /// Invalidates clearance for requeued copies and releases the dispatch lease only when
    /// its owner is among the terminal jobs. Runs in the same transaction as the
    /// job-status update so the lease is never left dangling after a completion or failure.
    /// </summary>
    private async Task ReleaseLeaseForTerminalJobsAsync(
        Guid printerId,
        IReadOnlyList<PrintJob> terminalJobs,
        DispatchAttemptOutcome terminalOutcome,
        CancellationToken ct)
    {
        PrinterDispatchState? dispatchState = await _db.PrinterDispatchStates
            .FirstOrDefaultAsync(s => s.PrinterId == printerId, ct);

        // External prints can leave a copy on the bed without owning a dispatch lease.
        foreach (PrintJob copy in terminalJobs.Where(job => job.Status == PrintJobStatus.Queued))
        {
            dispatchState ??= _db.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = printerId }).Entity;
            dispatchState.InvalidateBedClearance(copy.UpdatedAt);
        }

        if (dispatchState is null || !dispatchState.ActiveDispatchAttemptId.HasValue)
        {
            return; // No lease to release.
        }

        // Only release when the active job is one of the jobs going terminal.
        Guid? activeJobId = dispatchState.ActiveJobId;
        if (!terminalJobs.Any(j => j.Id == activeJobId))
        {
            return;
        }

        Guid attemptId = dispatchState.ActiveDispatchAttemptId.Value;

        // Release the exclusive printer lease.
        dispatchState.ActiveJobId = null;
        dispatchState.ActiveDispatchAttemptId = null;

        // A dispatch attempt records whether the backend accepted the start, not the later
        // print lifecycle result. Preserve Accepted when a normally-started print later fails.
        // Only an unresolved InProgress attempt inherits the terminal observation.
        QueueDispatchAttempt? attempt = await _db.QueueDispatchAttempts
            .FirstOrDefaultAsync(a => a.Id == attemptId, ct);

        if (attempt?.Outcome == DispatchAttemptOutcome.InProgress)
        {
            attempt.Outcome = terminalOutcome;
            attempt.UpdatedAtUtc = DateTime.UtcNow;
        }

        string reasonCode = terminalOutcome == DispatchAttemptOutcome.Accepted
            ? "job_completed"
            : "job_failed";

        _ = QueueAuditWriter.Add(
            _db,
            actorSubject: attempt?.ActorSubject ?? "system",
            QueueAuditOperations.DispatchRelease,
            QueueAuditOutcomes.Success,
            nameof(PrintJob),
            resourceId: activeJobId,
            printerId: printerId,
            printJobId: activeJobId,
            dispatchAttemptId: attemptId,
            reasonCode: reasonCode,
            dispatchStateRowVersion: dispatchState.RowVersion,
            detail: new
            {
                dispatchOutcome = attempt?.Outcome.ToString(),
                printTerminalOutcome = terminalOutcome.ToString(),
                leaseReleasedAtTerminal = true,
            });

        _logger.LogInformation(
            "[PrintJobCompletionService] Released dispatch lease for printer {PrinterId} attempt {AttemptId} (outcome={Outcome})",
            printerId, attemptId, terminalOutcome);
    }

    /// <inheritdoc />
    public async Task<bool> EnsureExternalPrintJobExistsAsync(Guid printerId, string? fileName, CancellationToken ct = default)
    {
        string displayName = !string.IsNullOrWhiteSpace(fileName)
            ? Path.GetFileName(fileName)
            : "External Print";

        DateTime now = DateTime.UtcNow;

        var externalJob = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = displayName,
            Status = PrintJobStatus.Printing,
            AssignedPrinterId = printerId,
            SourcePrinterId = printerId,
            ActualStartTime = now,
            CreatedAt = now,
            UpdatedAt = now,
            QueuedAt = now,
            IsExternalPrint = true,
            ActiveExternalPrinterId = printerId,
            ExternalJobId = $"ext-{printerId:N}-{now:yyyyMMddHHmmss}",
        };

        try
        {
            await using IDbContextTransaction? transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(ct)
                : null;
            bool hasOccupyingJob = await _db.PrintJobs
                .WhereOccupiesPrinter()
                .AnyAsync(
                    job => job.AssignedPrinterId == printerId,
                    ct);
            if (hasOccupyingJob)
            {
                return false;
            }

            _db.PrintJobs.Add(externalJob);
            await _db.SaveChangesAsync(ct);
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }
        }
        catch (DbUpdateException)
        {
            _db.ChangeTracker.Clear();
            bool winnerExists = await _db.PrintJobs
                .WhereOccupiesPrinter()
                .AsNoTracking()
                .AnyAsync(
                    job =>
                        job.ActiveExternalPrinterId == printerId &&
                        job.IsExternalPrint,
                    ct);
            if (winnerExists)
            {
                _logger.LogDebug(
                    "[PrintJobCompletionService] Concurrent observer already created the active external print for printer {PrinterId}",
                    printerId);
                return false;
            }

            throw;
        }

        _logger.LogInformation(
            "[PrintJobCompletionService] Created external print job {JobId} for printer {PrinterId} (file: {FileName})",
            externalJob.Id,
            printerId,
            displayName);

        await BroadcastJobQueueUpdateAsync(printerId, ct);

        return true;
    }
}
