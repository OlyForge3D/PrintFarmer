using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Repositories.Queue;

/// <summary>
/// Repository for print job management operations including CRUD, filtering,
/// analytics, and history queries.
/// </summary>
public interface IPrintJobManagementRepository
{
    // ============= BASIC CRUD OPERATIONS =============

    /// <summary>
    /// Get a print job by ID (simple lookup, no related entities).
    /// </summary>
    Task<PrintJob?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Get a print job by ID with all related entities (GcodeFile, AssignedPrinter, Model).
    /// </summary>
    Task<PrintJob?> GetByIdWithRelationsAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Get a print job by ID with GcodeFile relation loaded.
    /// </summary>
    Task<PrintJob?> GetByIdWithGcodeFileAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Add a new print job to the database.
    /// </summary>
    Task<PrintJob> AddAsync(PrintJob job, CancellationToken ct = default);

    /// <summary>
    /// Add a print job to the change tracker without saving.
    /// Call SaveChangesAsync() separately to persist.
    /// </summary>
    void Add(PrintJob job);

    /// <summary>Adds a print job asynchronously without saving.</summary>
    Task AddWithoutSaveAsync(PrintJob job, CancellationToken ct = default);

    /// <summary>Adds a dispatch audit row without saving.</summary>
    void AddDispatchLog(DispatchLog log);

    /// <summary>
    /// Remove a print job from the change tracker without saving.
    /// Call SaveChangesAsync() separately to persist.
    /// </summary>
    void Remove(PrintJob job);

    /// <summary>
    /// Update an existing print job.
    /// </summary>
    Task<PrintJob> UpdateAsync(PrintJob job, CancellationToken ct = default);

    /// <summary>
    /// Delete a print job by ID.
    /// </summary>
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Save pending changes to the database.
    /// </summary>
    Task SaveChangesAsync(CancellationToken ct = default);

    /// <summary>
    /// Clears currently tracked entities from the underlying change tracker.
    /// </summary>
    void ClearTrackedChanges();

    // ============= FILTERED QUERIES =============

    /// <summary>
    /// Get all queued jobs with optional filtering and pagination.
    /// </summary>
    /// <param name="filterStatus">Optional status filter.</param>
    /// <param name="filterModel">Optional printer model name filter.</param>
    /// <param name="filterMaterial">Optional material type filter.</param>
    /// <param name="deadlineStartUtc">Optional inclusive minimum deadline timestamp (UTC).</param>
    /// <param name="deadlineEndUtc">Optional inclusive maximum deadline timestamp (UTC).</param>
    /// <param name="sortBy">Sort mode for queued jobs (for example: priority, deadline, deadline_desc).</param>
    /// <param name="limit">Maximum results to return.</param>
    /// <param name="offset">Number of results to skip.</param>
    /// <param name="queuedFrom">Optional inclusive minimum queued timestamp (UTC).</param>
    /// <param name="queuedTo">Optional inclusive maximum queued timestamp (UTC).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<List<PrintJob>> GetFilteredJobsAsync(
        PrintJobStatus? filterStatus = null,
        string? filterModel = null,
        string? filterMaterial = null,
        DateTime? deadlineStartUtc = null,
        DateTime? deadlineEndUtc = null,
        string sortBy = "priority",
        int limit = 100,
        int offset = 0,
        DateTime? queuedFrom = null,
        DateTime? queuedTo = null,
        CancellationToken ct = default);

    /// <summary>
    /// Get jobs for a specific printer.
    /// </summary>
    Task<List<PrintJob>> GetJobsByPrinterAsync(Guid printerId, int limit = 50, CancellationToken ct = default);

    /// <summary>
    /// Get compact per-printer queue summaries (queued/printing counts and the printing job's
    /// position) for every printer with at least one active job. Computed from a single
    /// projected query — no <c>Include</c> of GcodeFile/AssignedPrinter and no per-printer
    /// round trips — used to derive the compact-card "X of Y" label in bulk. Printers with no
    /// active (Queued or Printing) job are omitted; callers should treat their absence as
    /// "no active queue".
    /// </summary>
    Task<List<PrinterQueueSummary>> GetPrinterQueueSummariesAsync(CancellationToken ct = default);

    /// <summary>
    /// Get jobs by status.
    /// </summary>
    Task<List<PrintJob>> GetJobsByStatusAsync(PrintJobStatus status, CancellationToken ct = default);

    /// <summary>
    /// Get jobs by multiple statuses.
    /// </summary>
    Task<List<PrintJob>> GetJobsByStatusesAsync(IEnumerable<PrintJobStatus> statuses, CancellationToken ct = default);

    // ============= STATISTICS & ANALYTICS =============

    /// <summary>
    /// Get queue statistics (counts by status).
    /// </summary>
    Task<(int queued, int printing, int paused, int completed, int failed)> GetQueueStatsAsync(CancellationToken ct = default);

    /// <summary>
    /// Get average wait time in minutes for recently completed jobs.
    /// Wait time = ActualStartTime - QueuedAt for completed jobs within the lookback period.
    /// </summary>
    Task<double> GetAverageWaitTimeMinutesAsync(Guid? printerModelId = null, int lookbackDays = 30, CancellationToken ct = default);

    /// <summary>
    /// Get statistics grouped by printer model.
    /// </summary>
    Task<List<PrinterModelQueueStats>> GetModelStatsAsync(CancellationToken ct = default);

    /// <summary>
    /// Get completed jobs for history with pagination and filtering.
    /// </summary>
    /// <param name="limit">Maximum number of jobs to return.</param>
    /// <param name="offset">Number of jobs to skip for pagination.</param>
    /// <param name="sortBy">History sort mode: completedAt/newest, oldest, duration (descending),
    /// duration_asc, name, status, printer, model, material, filament, cost, deadline.
    /// Named fields other than duration also accept _desc. ID breaks ties before paging.</param>
    /// <param name="statuses">Optional list of statuses to filter by (completed, failed, cancelled).</param>
    /// <param name="dateStart">Optional start date filter (inclusive).</param>
    /// <param name="dateEnd">Optional end date filter (inclusive).</param>
    /// <param name="deadlineStartUtc">Optional inclusive minimum deadline timestamp (UTC).</param>
    /// <param name="deadlineEndUtc">Optional inclusive maximum deadline timestamp (UTC).</param>
    /// <param name="filterVisibleJobIds">Optional filter over matching job IDs, applied before statistics and paging.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Tuple of paginated jobs, total count, and statistics for the full filtered set.</returns>
    Task<(List<PrintJob> jobs, int totalCount, int completedCount, int failedCount, int cancelledCount, long totalPrintTimeSeconds)> GetHistoryAsync(
        int limit = 50,
        int offset = 0,
        string sortBy = "completedAt",
        List<string>? statuses = null,
        DateTime? dateStart = null,
        DateTime? dateEnd = null,
        DateTime? deadlineStartUtc = null,
        DateTime? deadlineEndUtc = null,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>>? filterVisibleJobIds = null,
        CancellationToken ct = default);

    // ============= TIMELINE & HISTORY =============

    /// <summary>
    /// Get untracked scalar timeline inputs for visualization.
    /// </summary>
    Task<List<PrintJobTimelineRow>> GetTimelineJobsAsync(
        DateTime? dateFrom = null,
        DateTime? dateTo = null,
        Guid? printerId = null,
        PrintJobStatus? filterStatus = null,
        int limit = 100,
        CancellationToken ct = default);

    /// <summary>
    /// Get a job with its state history loaded.
    /// </summary>
    Task<PrintJob?> GetJobWithStateHistoryAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>
    /// Get duration analytics data for completed jobs.
    /// </summary>
    Task<List<PrintJob>> GetCompletedJobsForAnalyticsAsync(
        Guid? printerId = null,
        DateTime? dateFrom = null,
        DateTime? dateTo = null,
        CancellationToken ct = default);

    // ============= RELATED ENTITIES =============

    /// <summary>
    /// Get a GCode file by ID.
    /// </summary>
    Task<GcodeFile?> GetGcodeFileAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Get a printer by ID with model information.
    /// </summary>
    Task<Printer?> GetPrinterWithModelAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Get all available printers for job assignment.
    /// </summary>
    Task<List<Printer>> GetAvailablePrintersAsync(CancellationToken ct = default);

    /// <summary>
    /// Get the next queue position for a printer.
    /// </summary>
    Task<int> GetNextQueuePositionAsync(Guid printerId, CancellationToken ct = default);

    // ============= BULK OPERATIONS =============

    /// <summary>
    /// Get multiple jobs by their IDs.
    /// </summary>
    Task<List<PrintJob>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// Update multiple jobs in a single transaction.
    /// </summary>
    Task UpdateManyAsync(IEnumerable<PrintJob> jobs, CancellationToken ct = default);

    // ============= HISTORY SEEDING OPERATIONS =============

    /// <summary>
    /// Get all enabled printers (for history seeding).
    /// </summary>
    Task<List<Printer>> GetEnabledPrintersAsync(CancellationToken ct = default);

    /// <summary>
    /// Get external job IDs for a specific printer (for duplicate detection during history seeding).
    /// </summary>
    Task<HashSet<string>> GetExternalJobIdsForPrinterAsync(Guid printerId, CancellationToken ct = default);

    /// <summary>
    /// Get external job IDs for a specific printer, scoped to only the candidate IDs supplied.
    /// Use for high-frequency, small-batch callers (e.g. active-job sync) that only ever need to
    /// know whether specific IDs already exist, rather than materializing the printer's entire
    /// history into memory.
    /// </summary>
    /// <param name="printerId">The printer to check.</param>
    /// <param name="candidateExternalJobIds">External job IDs actually present in the caller's fetched batch.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<HashSet<string>> GetExternalJobIdsForPrinterAsync(
        Guid printerId, IReadOnlyCollection<string> candidateExternalJobIds, CancellationToken ct = default);

    /// <summary>
    /// Get known actual start times for a specific printer (for duplicate detection during history seeding).
    /// </summary>
    Task<HashSet<DateTime>> GetActualStartTimesForPrinterAsync(Guid printerId, CancellationToken ct = default);

    /// <summary>
    /// Get known actual start times for a specific printer, scoped to only the candidate whole-second
    /// UTC start times supplied. Use for high-frequency, small-batch callers (e.g. active-job sync)
    /// that only ever need to know whether specific start times already exist, rather than
    /// materializing the printer's entire history into memory.
    /// </summary>
    /// <param name="printerId">The printer to check.</param>
    /// <param name="candidateStartTimesUtc">Whole-second UTC start times actually present in the caller's fetched batch.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<HashSet<DateTime>> GetActualStartTimesForPrinterAsync(
        Guid printerId, IReadOnlyCollection<DateTime> candidateStartTimesUtc, CancellationToken ct = default);

    /// <summary>
    /// Get lightweight candidate rows for detecting existing duplicate history jobs.
    /// Returns every job that has a valid (post-epoch) <see cref="PrintJob.ActualStartTime"/>,
    /// projecting only the fields needed to group duplicates by printer and whole-second start.
    /// </summary>
    Task<List<HistoryDuplicateCandidate>> GetHistoryDuplicateCandidatesAsync(CancellationToken ct = default);

    /// <summary>
    /// Get a job by external job ID and source printer ID (for history seeding updates).
    /// </summary>
    Task<PrintJob?> GetByExternalIdAsync(Guid printerId, string externalJobId, CancellationToken ct = default);

    /// <summary>
    /// Finds an unlinked PrintFarmer-managed job only when it is the sole plausible match.
    /// Used to prevent duplicate history rows when a print is started via PrintFarmer and later
    /// appears in the printer-provided history sync.
    /// </summary>
    Task<PrintJob?> FindExistingJobForHistoryMatchAsync(
        Guid printerId,
        string filename,
        DateTime startTimeUtc,
        DateTime? endTimeUtc,
        CancellationToken ct = default);

    /// <summary>
    /// Returns whether more than one unlinked local job plausibly matches a history record,
    /// so the caller can keep the record without linking or discarding it.
    /// </summary>
    Task<bool> HasCompetingHistoryMatchesAsync(
        Guid printerId,
        string filename,
        DateTime startTimeUtc,
        DateTime? endTimeUtc,
        CancellationToken ct = default);

    /// <summary>
    /// Find a GCode file by filename (for history seeding).
    /// </summary>
    Task<GcodeFile?> FindGcodeFileByFilenameAsync(string filename, CancellationToken ct = default);

    /// <summary>
    /// Advances a printer's incremental history watermark only if it is unset or older.
    /// Equal or stale writes leave the watermark and service-state revision unchanged.
    /// </summary>
    Task UpdatePrinterLastHistorySeedAsync(Guid printerId, DateTime lastSeedUtc, CancellationToken ct = default);

    /// <summary>
    /// Replaces the observed history watermark and increments the service-state revision only
    /// if the watermark is still unchanged. The caller determines whether recovery is needed.
    /// </summary>
    Task<bool> TryReplacePrinterLastHistorySeedAsync(
        Guid printerId, DateTime observedSeedUtc, DateTime replacementSeedUtc, CancellationToken ct = default);

    /// <summary>
    /// Get the maximum queue position across all queued/printing jobs.
    /// </summary>
    Task<int> GetMaxQueuePositionAsync(CancellationToken ct = default);

    /// <summary>
    /// Get toolheads configured for a printer (for slicer estimate snapshotting).
    /// </summary>
    Task<List<Toolhead>> GetToolheadsForPrinterAsync(Guid printerId, CancellationToken ct = default);

    /// <summary>
    /// Add a toolhead usage record without saving (caller must call SaveChangesAsync).
    /// </summary>
    Task AddToolheadUsageAsync(PrintJobToolheadUsage usage, CancellationToken ct = default);
}

/// <summary>
/// Statistics for a printer model's queue.
/// </summary>
public record PrinterModelQueueStats(
    string ModelName,
    int TotalQueued,
    int CurrentlyPrinting,
    DateTime? OldestQueuedAtUtc);

/// <summary>
/// Lightweight projection of a print job used to detect existing duplicate history rows.
/// The effective printer for grouping is <see cref="SourcePrinterId"/> when set, otherwise
/// <see cref="AssignedPrinterId"/>.
/// </summary>
public record HistoryDuplicateCandidate(
    Guid Id,
    Guid? SourcePrinterId,
    Guid? AssignedPrinterId,
    DateTime ActualStartTime,
    bool WasSeededFromHistory,
    bool IsExternalPrint,
    string? ExternalJobId,
    DateTime CreatedAt);

/// <summary>
/// Compact per-printer queue summary used to derive the compact-card "X of Y" label. Only
/// jobs with <see cref="PrintJobStatus.Queued"/> or <see cref="PrintJobStatus.Printing"/> are
/// counted — the same active-job scope <see cref="IPrintJobManagementRepository.GetJobsByPrinterAsync"/>
/// already uses. <see cref="PrintingPosition"/> is the 1-based rank of the printing job among
/// this printer's active jobs when ordered by <c>QueueOrdering.OrderByPriorityDescending</c>
/// (priority desc, then queued time, then job ID); it is <see langword="null"/> when no job is
/// currently printing on this printer.
/// </summary>
public record PrinterQueueSummary(
    Guid PrinterId,
    int QueuedCount,
    int PrintingCount,
    int? PrintingPosition);
