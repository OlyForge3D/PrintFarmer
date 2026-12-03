using Farm.Infrastructure.Dtos;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Services.Queue.Dispatch;

namespace Farm.Infrastructure.Services.Interfaces;

/// <summary>
/// Service for managing print jobs including CRUD operations, queue management,
/// analytics, timeline visualization, and history tracking.
/// </summary>
public interface IPrintJobManagementService
{
    // ============= QUERY OPERATIONS =============

    /// <summary>
    /// Get all queued and printing jobs with file metadata
    /// </summary>
    /// <param name="filterStatus">Optional status filter for jobs.</param>
    /// <param name="filterModel">Optional model filter for jobs.</param>
    /// <param name="filterMaterial">Optional material filter for jobs.</param>
    /// <param name="deadlineStart">Optional inclusive minimum deadline timestamp (UTC).</param>
    /// <param name="deadlineEnd">Optional inclusive maximum deadline timestamp (UTC).</param>
    /// <param name="sortBy">Sort mode for queued jobs (for example: priority, deadline, deadline_desc).</param>
    /// <param name="limit">Maximum number of jobs to return.</param>
    /// <param name="offset">Number of jobs to skip for pagination.</param>
    /// <param name="queuedFrom">Optional inclusive lower bound for when the job was queued (UTC). Only honored for terminal (History-style) views; ignored for the active queue.</param>
    /// <param name="queuedTo">Optional inclusive upper bound for when the job was queued (UTC). Only honored for terminal (History-style) views; ignored for the active queue.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<List<QueuedPrintJobWithFileMetaDto>> GetAllQueuedJobsAsync(
        string? filterStatus = null,
        string? filterModel = null,
        string? filterMaterial = null,
        DateTime? deadlineStart = null,
        DateTime? deadlineEnd = null,
        string sortBy = "priority",
        int limit = 100,
        int offset = 0,
        DateTime? queuedFrom = null,
        DateTime? queuedTo = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get print jobs for a specific printer
    /// </summary>
    /// <param name="printerId">The unique identifier of the printer.</param>
    /// <param name="limit">Maximum number of jobs to return.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<List<QueuedPrintJobDto>> GetPrinterQueueAsync(
        string printerId,
        int limit = 50,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get compact per-printer queue summaries used to derive the compact-card "X of Y" label
    /// for every printer in one call. See <see cref="Farm.Infrastructure.Repositories.Queue.IPrintJobManagementRepository.GetPrinterQueueSummariesAsync"/>
    /// for the exact semantics (active-job scope, ordering, and omission of idle printers).
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<List<PrinterQueueSummaryDto>> GetPrinterQueueSummariesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get aggregated queue statistics
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueueStatsDto> GetQueueStatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get printer model statistics with queue counts
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<List<QueuePrinterModelStatsDto>> GetModelStatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get print job history (Phase 2)
    /// </summary>
    /// <param name="limit">Maximum number of history records to return.</param>
    /// <param name="offset">Number of records to skip for pagination.</param>
    /// <param name="sortBy">Field to sort results by.</param>
    /// <param name="statuses">Optional list of statuses to filter by (completed, failed, cancelled).</param>
    /// <param name="dateStart">Optional start date filter (inclusive).</param>
    /// <param name="dateEnd">Optional end date filter (inclusive).</param>
    /// <param name="deadlineStart">Optional inclusive minimum deadline timestamp (UTC).</param>
    /// <param name="deadlineEnd">Optional inclusive maximum deadline timestamp (UTC).</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueueHistoryPageDto> GetQueueHistoryAsync(
        int limit = 50,
        int offset = 0,
        string sortBy = "completedAt",
        List<string>? statuses = null,
        DateTime? dateStart = null,
        DateTime? dateEnd = null,
        DateTime? deadlineStart = null,
        DateTime? deadlineEnd = null,
        CancellationToken cancellationToken = default);

    // ============= COMMAND OPERATIONS =============

    /// <summary>
    /// Enqueue a print job
    /// </summary>
    /// <param name="request">The request containing job details to enqueue.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto> EnqueueJobAsync(
        EnqueueQueueJobRequest request,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update print job (status, priority, printer assignment)
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="request">The request containing update details.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto> UpdateJobAsync(
        string jobId,
        UpdateQueueJobRequest request,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update job priority (for reordering queue)
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="newPriority">The new priority value for the job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto> UpdateJobPriorityAsync(
        string jobId,
        PrintJobPriority newPriority,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Updates priority after enforcing a caller-supplied job ETag.</summary>
    Task<QueuedPrintJobDto> UpdateJobPriorityAsync(
        string jobId,
        PrintJobPriority newPriority,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a queued job immediately before or after another queued job in the same queue.
    /// </summary>
    /// <param name="jobId">The job to move.</param>
    /// <param name="beforeJobId">The job to place the moved job before, when set.</param>
    /// <param name="afterJobId">The job to place the moved job after, when set.</param>
    /// <param name="ifMatchJobRowVersion">The moved job's expected row-version ETag.</param>
    /// <param name="neighborRowVersion">The selected neighbor's expected row-version ETag.</param>
    /// <param name="userId">The unique identifier of the user performing the update.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto> MoveQueuedJobAsync(
        Guid jobId,
        Guid? beforeJobId,
        Guid? afterJobId,
        string ifMatchJobRowVersion,
        string neighborRowVersion,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pause a printing job
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto> PauseJobAsync(
        string jobId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Queues a durable pause command after enforcing the public job ETag.</summary>
    Task<QueuedPrintJobDto> PauseJobAsync(
        string jobId,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resume a paused job
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto> ResumeJobAsync(
        string jobId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Queues a durable resume command after enforcing the public job ETag.</summary>
    Task<QueuedPrintJobDto> ResumeJobAsync(
        string jobId,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Dispatch a queued/assigned job to its printer to start printing
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <returns>Updated job with Starting/Printing status.</returns>
    Task<QueuedPrintJobDto> DispatchJobAsync(
        string jobId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Dispatch a queued/assigned job, enforcing a caller-supplied <c>If-Match</c> revision.
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="ifMatchJobRowVersion">Base-64 job ETag; <see langword="null"/> for trusted internal callers.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <returns>Updated job with Starting/Printing status.</returns>
    Task<QueuedPrintJobDto> DispatchJobAsync(
        string jobId,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Dispatches an exact ready-gate-reviewed job while enforcing the reviewed
    /// dispatch-state revision and an optional one-use filament override.
    /// </summary>
    Task<QueuedPrintJobDto> DispatchReviewedJobAsync(
        string jobId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization? filamentOverride,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Dispatches the exact job an operator released through the bed-clear ready gate.
    /// Identical to <see cref="DispatchReviewedJobAsync"/> except the claim may accept a
    /// printer still reporting the finished-print <c>Complete</c> state, because the
    /// operator has confirmed the previous print was removed.
    /// </summary>
    Task<QueuedPrintJobDto> DispatchBedClearConfirmedJobAsync(
        string jobId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization? filamentOverride,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Dispatches an exact reviewed job with an explicit one-use filament override.
    /// </summary>
    Task<QueuedPrintJobDto> DispatchJobWithFilamentOverrideAsync(
        string jobId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization filamentOverride,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancel a job (remove from queue or stop printing)
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task CancelJobAsync(
        string jobId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancel a job, enforcing a caller-supplied <c>If-Match</c> revision.
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="ifMatchJobRowVersion">Base-64 job ETag; <see langword="null"/> for trusted internal callers.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task CancelJobAsync(
        string jobId,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Abort the current print attempt but keep the job in the queue.
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task AbortPrintAsync(
        string jobId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Abort the current print attempt, enforcing a caller-supplied <c>If-Match</c> revision.
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="ifMatchJobRowVersion">Base-64 job ETag; <see langword="null"/> for trusted internal callers.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task AbortPrintAsync(
        string jobId,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancel multiple jobs at once
    /// </summary>
    /// <param name="jobIds">List of job identifiers to cancel.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueueBulkOperationResultDto> BulkCancelJobsAsync(
        List<string> jobIds,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Cancels multiple jobs after enforcing each supplied job ETag.</summary>
    Task<QueueBulkOperationResultDto> BulkCancelJobsAsync(
        List<string> jobIds,
        string userId,
        IReadOnlyDictionary<string, string>? jobEtags,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rerun a completed job (add it back to queue)
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto> RerunJobAsync(
        string jobId,
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>Reruns a terminal job after enforcing its public ETag.</summary>
    Task<QueuedPrintJobDto> RerunJobAsync(
        string jobId,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    // ============= JOB DETAILS OPERATIONS (Phase 3) =============

    /// <summary>
    /// Get detailed information about a specific job
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto?> GetJobByIdAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update job details (name, priority, notes, tags, material, nozzle)
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="updates">The request containing updated job details.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<QueuedPrintJobDto?> UpdateJobDetailsAsync(
        string jobId,
        UpdateJobDetailsRequest updates,
        CancellationToken cancellationToken = default);

    /// <summary>Updates job details after resource authorization and an exact public ETag check.</summary>
    Task<QueuedPrintJobDto?> UpdateJobDetailsAsync(
        string jobId,
        UpdateJobDetailsRequest updates,
        string actorSubject,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update job notes
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="notes">The notes to set for the job.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<bool> UpdateJobNotesAsync(
        string jobId,
        string? notes,
        CancellationToken cancellationToken = default);

    /// <summary>Updates job notes after resource authorization and an exact public ETag check.</summary>
    Task<bool> UpdateJobNotesAsync(
        string jobId,
        string? notes,
        string actorSubject,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    // ============= TIMELINE & ANALYTICS OPERATIONS (Phase 3C) =============

    /// <summary>
    /// Get timeline events for visualization with optional filtering
    /// </summary>
    /// <param name="dateFrom">Optional start date for filtering events.</param>
    /// <param name="dateTo">Optional end date for filtering events.</param>
    /// <param name="printerId">Optional printer identifier to filter by.</param>
    /// <param name="filterStatus">Optional status filter for events.</param>
    /// <param name="limit">Maximum number of events to return.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<IEnumerable<TimelineEventDto>> GetTimelineAsync(
        DateTime? dateFrom = null,
        DateTime? dateTo = null,
        string? printerId = null,
        string? filterStatus = null,
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get complete state history for a specific job
    /// </summary>
    /// <param name="jobId">The unique identifier of the print job.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<JobStateHistoryDto> GetJobStateHistoryAsync(
        string jobId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get duration analytics comparing estimated vs actual durations
    /// </summary>
    /// <param name="printerId">Optional printer identifier to filter by.</param>
    /// <param name="dateFrom">Optional start date for filtering analytics.</param>
    /// <param name="dateTo">Optional end date for filtering analytics.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task<DurationAnalyticsDto> GetDurationAnalyticsAsync(
        string? printerId = null,
        DateTime? dateFrom = null,
        DateTime? dateTo = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get detailed cost breakdown for a specific job.
    /// </summary>
    /// <param name="jobId">Job ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<JobCostBreakdownDto?> GetJobCostBreakdownAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Update job cost with manual overrides.
    /// </summary>
    /// <param name="jobId">Job ID.</param>
    /// <param name="materialCost">Manual material cost override.</param>
    /// <param name="energyCost">Manual energy cost override.</param>
    /// <param name="machineTimeCost">Manual machine time cost override.</param>
    /// <param name="laborCost">Manual labor cost override.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<JobCostBreakdownDto?> UpdateJobCostAsync(
        Guid jobId,
        decimal? materialCost,
        decimal? energyCost,
        decimal? machineTimeCost,
        decimal? laborCost,
        CancellationToken cancellationToken = default);

    /// <summary>Updates job cost after resource authorization and an exact public ETag check.</summary>
    Task<JobCostBreakdownDto?> UpdateJobCostAsync(
        Guid jobId,
        decimal? materialCost,
        decimal? energyCost,
        decimal? machineTimeCost,
        decimal? laborCost,
        string actorSubject,
        string? ifMatchJobRowVersion,
        CancellationToken cancellationToken = default);

    // ============= HISTORY OPERATIONS (Phase 2) =============

    /// <summary>
    /// Seed print job history from printer history APIs.
    /// Fetches all available history (up to 10,000 jobs per printer) and uses
    /// (ExternalJobId, SourcePrinterId) plus same-printer/same-start-time checks to prevent duplicates.
    /// Existing jobs are updated, new jobs are inserted (AddOrUpdate semantics).
    /// </summary>
    /// <param name="printerIds">Optional list of printer identifiers to seed from. If null, seeds from all enabled printers.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task SeedHistoryFromPrintersAsync(
        List<string>? printerIds = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Remove existing duplicate history jobs that were created before the harvest-time
    /// dedup guard existed. Duplicates are jobs sharing the same printer
    /// (<c>SourcePrinterId</c> or <c>AssignedPrinterId</c>) and the
    /// same whole-second <c>ActualStartTime</c> (post-epoch only). Only
    /// history-seeded rows are removed; a native (non-seeded) job in a group is always retained.
    /// </summary>
    /// <param name="dryRun">When true, no rows are deleted; the result reports what would be removed.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    /// <returns>A summary of the duplicate groups found and jobs removed.</returns>
    Task<DeduplicateHistoryResultDto> DeduplicateSeededHistoryAsync(
        bool dryRun = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sync active external jobs (non-terminal states) from printer history APIs.
    /// Uses the same dedupe and history-to-existing-job linking behavior as history seeding,
    /// but focuses on ingesting and refreshing externally-started active jobs on a faster cadence.
    /// </summary>
    /// <param name="printerIds">Optional list of printer identifiers to sync from. If null, syncs from all enabled printers.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation.</param>
    Task SyncActiveExternalJobsFromPrintersAsync(
        List<string>? printerIds = null,
        CancellationToken cancellationToken = default);

    // ============= CALIBRATION DISPATCH =============

    /// <summary>
    /// Dispatches a job to its assigned printer using an explicit bed-clear acknowledgement key.
    /// This is the entry point for the durable bed-clear start path: the outbox publisher calls
    /// this method when it processes a <c>BackendStartCommand.v1</c> event. The method acquires
    /// the shared dispatch claim (validating the persisted ack against <paramref name="ackKey"/>)
    /// and drives the backend upload/start. Standard jobs may also call this path when an
    /// acknowledgement key is available.
    /// </summary>
    /// <param name="jobId">The print job identifier.</param>
    /// <param name="actorSubject">The actor subject (user or system identity) that initiated dispatch.</param>
    /// <param name="ackKey">The bed-clear acknowledgement idempotency key to validate against the persisted ack.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// A typed outcome. The durable command consumer marks the outbox row
    /// <c>Published</c> only for <see cref="BackendStartStatus.Accepted"/> or
    /// <see cref="BackendStartStatus.AlreadyStarted"/>; every other status keeps the
    /// command leased or schedules a bounded retry.
    /// </returns>
    Task<BackendStartOutcome> DispatchJobWithAckAsync(
        string jobId,
        string actorSubject,
        string ackKey,
        CancellationToken cancellationToken = default);
}
