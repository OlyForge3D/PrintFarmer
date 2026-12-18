using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Dtos.PrintQueue;

// ============= MAIN RESPONSE DTOs =============

/// <summary>
/// Represents a queued print job with associated G-code file and printer metadata
/// </summary>
public class QueuedPrintJobWithFileMetaDto
{
    public QueuedPrintJobDto Job { get; set; } = null!;

    public QueueGcodeFileMetaDto GcodeFile { get; set; } = null!;

    public QueuePrinterMetaDto? AssignedPrinter { get; set; }

    /// <summary>Base-64 dispatch-state revision displayed with the assigned printer.</summary>
    public string? DispatchStateRowVersion { get; set; }

    /// <summary>A saved bed-clear command is waiting for this job, not a confirmed start.</summary>
    public bool HasPendingBedClear { get; set; }

    public DateTime? EstimatedStartTime { get; set; }

    public DateTime? EstimatedCompletionTime { get; set; }
}

/// <summary>
/// Core print job details for queue display
/// </summary>
public class QueuedPrintJobDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>True when a History rerun retry returned the copy an earlier attempt already queued.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplayedExistingCopy { get; set; }

    /// <summary>Base-64 job revision used as the public ETag.</summary>
    public string? RowVersion { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// G-code file ID. Nullable for history-seeded jobs where the original
    /// file may not exist in PrintFarmer's library.
    /// </summary>
    public string? GcodeFileId { get; set; }

    public string? FileName { get; set; } // Original G-code filename for display

    public string? AssignedPrinterId { get; set; }

    public string JobKind { get; set; } =
        nameof(Farm.Infrastructure.Domain.JobKind.Standard);

    public Guid? CalibrationProjectId { get; set; }

    /// <summary>
    /// Name of the assigned printer (denormalized for display)
    /// </summary>
    public string? PrinterName { get; set; }

    /// <summary>
    /// Model name of the assigned printer (denormalized for display)
    /// </summary>
    public string? PrinterModel { get; set; }

    public string Status { get; set; } = string.Empty;

    public PrintJobPriority Priority { get; set; }

    public int QueuePosition { get; set; }

    public decimal? RequiredNozzleDiameter { get; set; }

    public string? RequiredMaterialType { get; set; }

    /// <summary>
    /// Authoritative per-tool material requirements for multi-material / MMU jobs
    /// (issue #710). Empty for single-material jobs; the legacy scalar
    /// <see cref="RequiredMaterialType"/> is always preserved alongside this array.
    /// </summary>
    public List<PrintJobToolRequirementDto> ToolRequirements { get; set; } = [];

    public string[]? RequiredCapabilities { get; set; }

    public int? EstimatedPrintTimeSeconds { get; set; }

    public double? EstimatedFilamentUsageGrams { get; set; }

    public DateTime? ActualStartTimeUtc { get; set; }

    public DateTime? ActualEndTimeUtc { get; set; }

    public int? ActualPrintTimeSeconds { get; set; }

    public double? ActualFilamentUsageGrams { get; set; }

    public string? FailureReason { get; set; }

    public Farm.Infrastructure.Domain.JobBlockedReasonCode? BlockedReasonCode { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    public DateTime QueuedAtUtc { get; set; }

    /// <summary>
    /// Optional UTC deadline for this job.
    /// </summary>
    public DateTime? DeadlineAtUtc { get; set; }

    /// <summary>
    /// True when the job was imported from a printer history API.
    /// </summary>
    public bool WasSeededFromHistory { get; set; }

    /// <summary>
    /// Notes/comments about this print job
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// Tags assigned to this job for organization
    /// </summary>
    public string[]? Tags { get; set; }

    /// <summary>
    /// Spoolman filament ID (if assigned)
    /// </summary>
    public int? SpoolmanFilamentId { get; set; }

    /// <summary>
    /// Filament name from Spoolman (denormalized for display)
    /// </summary>
    public string? FilamentName { get; set; }

    /// <summary>
    /// Filament vendor from Spoolman (denormalized for display)
    /// </summary>
    public string? FilamentVendor { get; set; }

    /// <summary>
    /// Filament color hex from Spoolman (denormalized for display)
    /// </summary>
    public string? FilamentColor { get; set; }

    /// <summary>
    /// ID of the project this job belongs to (if any)
    /// </summary>
    public Guid? ProjectId { get; set; }

    /// <summary>
    /// Name of the project this job belongs to (denormalized for display)
    /// </summary>
    public string? ProjectName { get; set; }

    /// <summary>
    /// Estimated cost of the print job (from spool price and filament usage)
    /// </summary>
    public decimal? EstimatedCost { get; set; }

    /// <summary>
    /// Actual cost of the print job (calculated on completion)
    /// </summary>
    public decimal? ActualCost { get; set; }

    /// <summary>
    /// Total number of copies to print for this job.
    /// </summary>
    public int Copies { get; set; } = 1;

    /// <summary>
    /// Number of copies successfully completed so far.
    /// </summary>
    public int CompletedCopies { get; set; }

    /// <summary>
    /// Remaining copies to print (Copies - CompletedCopies).
    /// </summary>
    public int RemainingCopies { get; set; }

    /// <summary>
    /// Link to the project file this job was created from (if any).
    /// </summary>
    public Guid? ProjectFileId { get; set; }

    /// <summary>
    /// URL to the G-code file thumbnail image (if available)
    /// </summary>
    public string? ThumbnailUrl { get; set; }

    /// <summary>
    /// Per-toolhead filament usage records for multi-tool/MMU jobs.
    /// Empty for single-extruder jobs.
    /// </summary>
    public List<PrintJobToolheadUsageDto> ToolheadUsages { get; set; } = [];

    /// <summary>
    /// UTC timestamp when this completed job was harvested into printed-part
    /// stock (#714). Null when the job has not been harvested yet. Harvest is
    /// orthogonal to lifecycle: harvested jobs remain <c>Completed</c>, and
    /// this timestamp is the durable discriminator used by mobile clients to
    /// gate the Harvest action and filter already-harvested jobs from the
    /// scan-station picker.
    /// </summary>
    public DateTime? HarvestedAt { get; set; }

    /// <summary>Typed result of the most recent physical dispatch invocation.</summary>
    public DispatchAttemptResultDto? DispatchResult { get; set; }

    /// <summary>
    /// Printer-compatibility summary computed by the dispatcher's eligibility rules
    /// (issue #3280). Present only for unassigned <c>Queued</c> jobs on the queue list and
    /// job-detail endpoints; null otherwise.
    /// </summary>
    public PrinterCompatibilitySummaryDto? Compatibility { get; set; }
}

/// <summary>
/// Authoritative printer-compatibility summary for an unassigned queued job (issue #3280).
/// Every count is derived from the dispatch scorer's hard-requirement factors, so it matches
/// what dispatch would actually accept.
/// </summary>
public sealed class PrinterCompatibilitySummaryDto
{
    /// <summary>Number of enabled printers the dispatcher evaluated.</summary>
    public int EvaluatedPrinterCount { get; set; }

    /// <summary>
    /// Printers that satisfy every hard dispatch constraint except transient availability
    /// (busy, maintenance, awaiting bed-clear). These can run the job once free.
    /// </summary>
    public int CompatiblePrinterCount { get; set; }

    /// <summary>
    /// Compatible printers that auto-dispatch would accept for this job right now: not
    /// eliminated (including availability) and scoring at or above the configured
    /// <c>MinimumScoreThreshold</c>. A point-in-time hint, not a dispatch guarantee.
    /// </summary>
    public int ReadyPrinterCount { get; set; }

    /// <summary>The job constraints the dispatcher evaluated.</summary>
    public PrinterCompatibilityBasisDto Basis { get; set; } = new();

    /// <summary>
    /// Per-constraint count of printers eliminated by that constraint (excluding
    /// availability). A printer failing several constraints is counted under each.
    /// </summary>
    public List<PrinterCompatibilityExclusionDto> ExcludedBy { get; set; } = [];
}

/// <summary>Job constraints evaluated by the dispatcher for a compatibility summary.</summary>
public sealed class PrinterCompatibilityBasisDto
{
    /// <summary>Required material (job override, else G-code metadata); null when unconstrained.</summary>
    public string? RequiredMaterial { get; set; }

    /// <summary>Required nozzle diameter in mm (job override, else G-code metadata).</summary>
    public decimal? RequiredNozzleDiameter { get; set; }

    /// <summary>True when the required material needs an enclosed printer.</summary>
    public bool RequiresEnclosure { get; set; }

    /// <summary>True when the required material is abrasive and needs a hardened nozzle.</summary>
    public bool RequiresHardenedNozzle { get; set; }

    /// <summary>Printer group the G-code is restricted to, when set.</summary>
    public Guid? PrinterGroupId { get; set; }

    /// <summary>
    /// Always false today: the dispatcher scores build-volume fit as a soft preference and
    /// never eliminates a printer on bed size, so it does not affect compatibility.
    /// </summary>
    public bool BuildVolumeEnforced { get; set; }
}

/// <summary>Count of printers eliminated by one dispatch constraint.</summary>
public sealed class PrinterCompatibilityExclusionDto
{
    /// <summary>Dispatch factor name, e.g. <c>MaterialMatch</c> or <c>NozzleDiameter</c>.</summary>
    public string Constraint { get; set; } = string.Empty;

    public int PrinterCount { get; set; }
}

/// <summary>
/// Typed physical dispatch result carried by manual, scored, batch, and automatic callers.
/// </summary>
public sealed class DispatchAttemptResultDto
{
    public Guid? AttemptId { get; set; }

    public int? AttemptNumber { get; set; }

    public DispatchAttemptOutcome Outcome { get; set; }

    public DateTime? BackendAcceptedAtUtc { get; set; }

    public string? ErrorCode { get; set; }

    public string? ErrorDetail { get; set; }

    public bool IsRetryable { get; set; }

    public bool RequiresReconciliation { get; set; }

    public string? JobRevision { get; set; }

    public string? DispatchStateRevision { get; set; }
}

/// <summary>
/// G-code file metadata for queue display
/// </summary>
public class QueueGcodeFileMetaDto
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty; // Original filename for display

    public string FileName { get; set; } = string.Empty; // GUID-based filename on disk

    public long FileSizeBytes { get; set; }

    public string? MaterialType { get; set; }

    public decimal? NozzleDiameter { get; set; }

    public int? EstimatedPrintTimeSeconds { get; set; }

    public int? EstimatedFilamentUsageGrams { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public string? ThumbnailUrl { get; set; }
}

/// <summary>
/// Printer metadata for queue display
/// </summary>
public class QueuePrinterMetaDto
{
    public string Id { get; set; } = string.Empty;

    public string? RowVersion { get; set; }

    public string Name { get; set; } = string.Empty;

    public string ModelName { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public bool IsOnline { get; set; }
}

// ============= REQUEST DTOs =============

/// <summary>
/// Request to enqueue a new print job
/// </summary>
public class EnqueueQueueJobRequest
{
    public string GcodeFileId { get; set; } = null!;

    public PrintJobPriority Priority { get; set; } = PrintJobPriority.Normal;

    public JobKind? JobKind { get; set; }

    public string? AssignedPrinterId { get; set; }

    public decimal? RequiredNozzleDiameter { get; set; }

    public string? RequiredMaterialType { get; set; }

    /// <summary>
    /// Optional UTC deadline for this job.
    /// </summary>
    public DateTime? DeadlineAtUtc { get; set; }
}

/// <summary>
/// Request to update a print job
/// </summary>
public class UpdateQueueJobRequest
{
    public PrintJobPriority? Priority { get; set; }

    public string? AssignedPrinterId { get; set; }

    public string? Status { get; set; }

    public string? FailureReason { get; set; }

    /// <summary>
    /// Optional UTC deadline for this job.
    /// </summary>
    public DateTime? DeadlineAtUtc { get; set; }
}

/// <summary>
/// Request to update job priority
/// </summary>
public class UpdateQueueJobPriorityRequest
{
    public required PrintJobPriority NewPriority { get; set; }
}

/// <summary>
/// Request for bulk cancel operations
/// </summary>
public class BulkCancelQueueJobsRequest
{
    public List<string> JobIds { get; set; } = new();

    public Dictionary<string, string> JobETags { get; set; } = new();
}

/// <summary>
/// Request to seed history from printer APIs.
/// Fetches all available history - no date filtering since the backend
/// ISupportsHistory interface doesn't support it. Deduplication prevents duplicates.
/// </summary>
public class SeedQueueHistoryRequest
{
    /// <summary>
    /// Optional list of printer IDs to seed from. If null/empty, seeds from all enabled printers.
    /// </summary>
    public List<string>? PrinterIds { get; set; }
}

// ============= RESPONSE DTOs =============

/// <summary>
/// Result of a seeded-history duplicate cleanup run. Duplicates are jobs that share
/// the same printer and the same whole-second <c>ActualStartTime</c> (mirroring the
/// harvest-time dedup guard). Only history-seeded rows are removed; native jobs are kept.
/// </summary>
public class DeduplicateHistoryResultDto
{
    /// <summary>
    /// When true, no rows were deleted; the result reports what would have been removed.
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Number of duplicate groups (printer + whole-second start) that had at least one
    /// removable seeded duplicate.
    /// </summary>
    public int DuplicateGroups { get; set; }

    /// <summary>
    /// Number of seeded duplicate jobs removed (or that would be removed in a dry run).
    /// </summary>
    public int JobsRemoved { get; set; }

    /// <summary>
    /// Per-group detail of the retained job and the removed duplicates.
    /// </summary>
    public List<DeduplicateHistoryGroupDto> Groups { get; set; } = new();
}

/// <summary>
/// Detail of a single duplicate group processed by the seeded-history cleanup.
/// </summary>
public class DeduplicateHistoryGroupDto
{
    /// <summary>
    /// Effective printer the duplicate jobs belong to (source printer, else assigned printer).
    /// </summary>
    public Guid PrinterId { get; set; }

    /// <summary>
    /// Whole-second UTC start time shared by the jobs in this group.
    /// </summary>
    public DateTime StartTimeUtc { get; set; }

    /// <summary>
    /// The job retained as the canonical record for this group.
    /// </summary>
    public Guid RetainedJobId { get; set; }

    /// <summary>
    /// The seeded duplicate jobs removed (or that would be removed in a dry run).
    /// </summary>
    public List<Guid> RemovedJobIds { get; set; } = new();
}

/// <summary>
/// Result of bulk queue operations
/// </summary>
public class QueueBulkOperationResultDto
{
    public int TotalRequested { get; set; }

    public int SuccessfulCount { get; set; }

    public int FailedCount { get; set; }

    public List<QueueOperationFailureDto> Failures { get; set; } = new();

    public List<QueueOperationWarningDto>? Warnings { get; set; }

    public DateTime CompletedAtUtc { get; set; }
}

/// <summary>Advisory on an accepted bulk operation, not a failed item.</summary>
public sealed record QueueOperationWarningDto(string ItemId, string WarningCode, string Message);

/// <summary>
/// Details of a single operation failure
/// </summary>
public class QueueOperationFailureDto
{
    public string ItemId { get; set; } = string.Empty;

    public string ErrorCode { get; set; } = string.Empty;

    public string ErrorMessage { get; set; } = string.Empty;
}

/// <summary>
/// Statistics for printer models with queued jobs
/// </summary>
public class QueuePrinterModelStatsDto
{
    public string ModelName { get; set; } = string.Empty;

    public int TotalQueued { get; set; }

    public int CurrentlyPrinting { get; set; }

    public DateTime? OldestQueuedAtUtc { get; set; }

    public int AverageQueueWaitMinutes { get; set; }
}

/// <summary>
/// Compact per-printer queue summary for the printer grid's "X of Y" compact-card label
/// (<c>GET /api/job-queue-analytics/printer-summaries</c>). Printers with no active
/// (Queued or Printing) job are omitted from the response entirely; treat their absence as
/// "no active queue" rather than zero-filling every printer. <see cref="PrintingPosition"/> is
/// the 1-based rank of the printing job among this printer's active jobs (priority desc, then
/// queued time, then job ID) and is <see langword="null"/> when nothing is currently printing.
/// </summary>
public sealed record PrinterQueueSummaryDto(
    Guid PrinterId,
    int QueuedCount,
    int PrintingCount,
    int? PrintingPosition);

/// <summary>
/// Overall queue statistics
/// </summary>
public class QueueStatsDto
{
    public int TotalQueued { get; set; }

    public int TotalPrinting { get; set; }

    public int TotalPaused { get; set; }

    public int AverageWaitTimeMinutes { get; set; }

    public List<QueuePrinterModelStatsDto> ByModel { get; set; } = new();

    public DateTime? EstimatedQueueCompletionUtc { get; set; }

    public DateTime? StaffedCompletionUtc { get; set; }

    public QueuePlanningAssumptionsDto Assumptions { get; set; } = new();
}

public class QueuePlanningAssumptionsDto
{
    public int WorkdayStartHourUtc { get; set; }

    public int WorkdayEndHourUtc { get; set; }

    public int BedClearMinutes { get; set; }

    public int? DefaultDeadlineHours { get; set; }

    public bool RequireDeadline { get; set; }

    public int MinimumLeadHours { get; set; }
}

// ============= HISTORY DTOs (Phase 2) =============

/// <summary>
/// Paginated response for print queue history
/// </summary>
public class QueueHistoryPageDto
{
    public List<QueueHistoryEntryDto> Entries { get; set; } = new();

    public int TotalCount { get; set; }

    public int CurrentPage { get; set; }

    public int PageSize { get; set; }

    /// <summary>
    /// Statistics for the entire filtered result set (not just current page)
    /// </summary>
    public QueueHistoryStatsDto Stats { get; set; } = new();
}

/// <summary>
/// Statistics for filtered history results
/// </summary>
public class QueueHistoryStatsDto
{
    public int TotalCompleted { get; set; }

    public int TotalFailed { get; set; }

    public int TotalCancelled { get; set; }

    public int SuccessRate { get; set; }

    public int AverageDurationMinutes { get; set; }

    public long TotalPrintTimeMinutes { get; set; }
}

/// <summary>
/// Opaque preconditions for one History selection. Neither value authorizes access
/// or supplies the checksum used to verify the stored file.
/// </summary>
public sealed record HistoryRerunIdentity(string FileVersion, string PrinterVersion)
{
    /// <summary>Client-generated identifier for one confirmed rerun, reused for retries.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid IntentId { get; init; }

    /// <summary>Account that confirmed the rerun; the server refuses it under any other account.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid ActorId { get; init; }
}

/// <summary>
/// Single entry in print queue history
/// </summary>
public class QueueHistoryEntryDto
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// File and printer reviewed for a rerun. Null for non-terminal jobs.
    /// </summary>
    public HistoryRerunIdentity? RerunIdentity { get; set; }

    public string JobName { get; set; } = string.Empty;

    public string PrinterName { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public int CompletionPercentage { get; set; }

    public DateTime StartedAtUtc { get; set; }

    public DateTime? CompletedAtUtc { get; set; }

    /// <summary>
    /// Optional UTC deadline for this job.
    /// </summary>
    public DateTime? DeadlineAtUtc { get; set; }

    public int ActualPrintTimeSeconds { get; set; }

    public string? FailureReason { get; set; }

    /// <summary>
    /// Per-toolhead filament usage records for multi-tool/MMU jobs.
    /// Empty for single-extruder jobs.
    /// </summary>
    public List<PrintJobToolheadUsageDto> ToolheadUsages { get; set; } = [];

    /// <summary>
    /// Filament name from Spoolman (denormalized for display, single-extruder).
    /// </summary>
    public string? FilamentName { get; set; }

    /// <summary>
    /// Filament color hex from Spoolman (denormalized for display, single-extruder).
    /// </summary>
    public string? FilamentColor { get; set; }

    /// <summary>
    /// Actual filament consumed in grams.
    /// </summary>
    public double? ActualFilamentUsageGrams { get; set; }

    /// <summary>
    /// Estimated filament weight in grams (from slicer metadata). Display fallback
    /// so the filament basis for an estimated cost is always visible, even when no
    /// actual usage was reported (e.g. history-seeded jobs).
    /// </summary>
    public double? EstimatedFilamentUsageGrams { get; set; }

    /// <summary>
    /// Material type for the job (e.g. "PLA", "PETG"), for the history Material column.
    /// </summary>
    public string? MaterialType { get; set; }

    /// <summary>
    /// Actual cost of the print job (calculated on completion).
    /// </summary>
    public decimal? ActualCost { get; set; }

    /// <summary>
    /// Material cost in USD (filament usage × price per gram). Used as a display
    /// fallback for jobs that have no per-toolhead usage records (e.g. history-seeded jobs).
    /// </summary>
    public decimal? MaterialCostUsd { get; set; }

    /// <summary>
    /// Total cost in USD (material + energy + machine time + labor). Provided for
    /// display context on jobs without per-toolhead usage records.
    /// </summary>
    public decimal? TotalCostUsd { get; set; }

    /// <summary>
    /// True when the cost figures are an estimate rather than backed by real
    /// associated Spoolman spools. Cost is treated as actual only when every
    /// contributing material usage has an associated spool: for jobs with
    /// per-toolhead usages, all usages must be spool-backed; otherwise the job
    /// itself must have an associated spool. Any missing spool means at least
    /// part of the cost was derived from filament-level or default/material
    /// pricing, so the figure is flagged as an estimate. History-seeded jobs
    /// (filament weight only, no spool) are always estimated.
    /// </summary>
    public bool CostIsEstimated { get; set; }

    /// <summary>
    /// Tags associated with the print job (auto-generated and manual).
    /// </summary>
    public List<TagDto> Tags { get; set; } = [];

    /// <summary>
    /// UTC timestamp when the completed print job was harvested into
    /// printed-part stock (#722/#741). Null when the job has not been
    /// harvested. Used by the web UI to gate the Harvest action and
    /// show an "already harvested" indicator without a follow-up call.
    /// </summary>
    public DateTime? HarvestedAt { get; set; }
}

// ============= REQUEST DTOs (Phase 3) =============

/// <summary>
/// Request to update job details (name, priority, notes, tags, etc.)
/// </summary>
public class UpdateJobDetailsRequest
{
    public string? Name { get; set; }

    public PrintJobPriority? Priority { get; set; }

    public string? Notes { get; set; }

    public string[]? Tags { get; set; }

    public string? RequiredMaterialType { get; set; }

    public decimal? RequiredNozzleDiameter { get; set; }

    /// <summary>
    /// Spoolman filament ID. Set to 0 to clear.
    /// </summary>
    public int? SpoolmanFilamentId { get; set; }

    public string? FilamentName { get; set; }

    public string? FilamentVendor { get; set; }

    public string? FilamentColor { get; set; }

    /// <summary>
    /// Number of copies to print. Must be >= CompletedCopies.
    /// </summary>
    public int? Copies { get; set; }

    /// <summary>
    /// Optional UTC deadline for this job.
    /// </summary>
    public DateTime? DeadlineAtUtc { get; set; }
}

/// <summary>
/// Request to update job notes
/// </summary>
public class UpdateJobNotesRequest
{
    public string? Notes { get; set; }
}

// ============= TIMELINE & ANALYTICS DTOs (Phase 3C) =============

/// <summary>
/// Represents a single event on the job timeline
/// </summary>
public class TimelineEventDto
{
    public string JobId { get; set; } = string.Empty;

    public string JobName { get; set; } = string.Empty;

    public string PrinterName { get; set; } = string.Empty;

    public string State { get; set; } = string.Empty; // Queued, Printing, Paused, Completed, Failed, Cancelled

    public DateTime EnteredAtUtc { get; set; }

    public DateTime? ExitedAtUtc { get; set; }

    public int? DurationSeconds { get; set; }

    public int? EstimatedDurationSeconds { get; set; }

    public decimal? VariancePercent { get; set; }
}

/// <summary>
/// Represents a single state transition in a job's history
/// </summary>
public class StateTransitionDto
{
    public string FromState { get; set; } = string.Empty;

    public string ToState { get; set; } = string.Empty;

    public DateTime TransitionedAtUtc { get; set; }

    public int? DurationInStateSeconds { get; set; }

    public string? Notes { get; set; }
}

/// <summary>
/// Complete state history for a single job
/// </summary>
public class JobStateHistoryDto
{
    public string JobId { get; set; } = string.Empty;

    public string JobName { get; set; } = string.Empty;

    public List<StateTransitionDto> Transitions { get; set; } = new();

    public int? TotalDurationSeconds { get; set; }

    public int? EstimatedDurationSeconds { get; set; }

    public decimal? VariancePercent { get; set; }
}

/// <summary>
/// Duration comparison data for a single printer or aggregate
/// </summary>
public class DurationStatsDto
{
    public string? PrinterId { get; set; }

    public string? PrinterName { get; set; }

    public int TotalJobs { get; set; }

    public double AverageEstimatedSeconds { get; set; }

    public double AverageActualSeconds { get; set; }

    public double AccuracyPercent { get; set; } // 0-100

    public double VariancePercent { get; set; } // -100 to +100

    public int MinActualSeconds { get; set; }

    public int MaxActualSeconds { get; set; }
}

/// <summary>
/// Aggregate duration analytics across all jobs or filtered set
/// </summary>
public class DurationAnalyticsDto
{
    public int TotalJobs { get; set; }

    public double AverageEstimatedSeconds { get; set; }

    public double AverageActualSeconds { get; set; }

    public double OverallAccuracyPercent { get; set; } // 0-100

    public double OverallVariancePercent { get; set; } // -100 to +100

    public Dictionary<string, DurationStatsDto> ByPrinter { get; set; } = new();

    public List<DurationStatsDto> TopPerformers { get; set; } = new(); // Most accurate printers

    public List<DurationStatsDto> NeedsAttention { get; set; } = new(); // Least accurate printers
}
