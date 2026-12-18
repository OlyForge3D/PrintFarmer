using Farm.Infrastructure.Dtos.PrintQueue;

namespace Farm.Infrastructure.Services.Queue.Dispatch;

/// <summary>
/// Orchestrates dispatch operations: finding candidates and assigning jobs to printers.
/// </summary>
public interface IJobDispatchService
{
    /// <summary>
    /// Finds and scores candidate printers for the specified job.
    /// </summary>
    /// <param name="jobId">The print job to find candidates for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Scored candidates as DTOs ready for API response.</returns>
    Task<List<DispatchCandidateDto>> FindCandidatesAsync(Guid jobId, CancellationToken ct = default);

    /// <summary>
    /// Assigns a job to the specified printer and triggers print start.
    /// Records the dispatch in the audit log with the printer's score.
    /// Scores the printer on-demand if no pre-computed score is provided.
    /// </summary>
    /// <param name="jobId">The print job to dispatch.</param>
    /// <param name="printerId">The target printer.</param>
    /// <param name="userId">The user initiating the dispatch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated job DTO.</returns>
    Task<QueuedPrintJobDto> DispatchJobAsync(Guid jobId, Guid printerId, string userId, CancellationToken ct = default);

    /// <summary>Dispatches a scored job after enforcing its public job ETag.</summary>
    Task<QueuedPrintJobDto> DispatchJobAsync(
        Guid jobId,
        Guid printerId,
        string userId,
        string? ifMatchJobRowVersion,
        CancellationToken ct = default);

    /// <summary>
    /// Dispatches the exact job reviewed by the ready gate, enforcing both job and
    /// dispatch-state revisions. A filament override, when supplied, bypasses only
    /// the material-match gate.
    /// </summary>
    Task<QueuedPrintJobDto> DispatchReviewedJobAsync(
        Guid jobId,
        Guid printerId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization? filamentOverride,
        CancellationToken ct = default);

    /// <summary>
    /// Dispatches the exact job reviewed by the ready gate after the operator confirmed the
    /// bed is clear. Identical to <see cref="DispatchReviewedJobAsync"/> except that this
    /// printer's own PendingReady state is not treated as unavailable: the confirmation being
    /// handed off is what releases that gate. Job and dispatch-state revisions, authorization,
    /// offline/maintenance/disabled, occupancy, and compatibility gates remain enforced, and a
    /// filament override still bypasses only the material-match gate.
    /// </summary>
    Task<QueuedPrintJobDto> DispatchBedClearConfirmedJobAsync(
        Guid jobId,
        Guid printerId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization? filamentOverride,
        CancellationToken ct = default);

    /// <summary>
    /// Dispatches the exact reviewed job while bypassing only the filament gate under an
    /// explicit operator authorization. All other claim-time safety gates remain enforced.
    /// </summary>
    Task<QueuedPrintJobDto> DispatchJobWithFilamentOverrideAsync(
        Guid jobId,
        Guid printerId,
        string userId,
        string ifMatchJobRowVersion,
        byte[] expectedDispatchStateRowVersion,
        FilamentOverrideAuthorization filamentOverride,
        CancellationToken ct = default);

    /// <summary>Dispatches a scored Ready selection only if both observed revisions still match.</summary>
    /// <exception cref="StaleAutoDispatchSelectionException">The job or Ready revision demonstrably changed before claim.</exception>
    Task<QueuedPrintJobDto> DispatchAutoJobAsync(
        Guid jobId,
        Guid printerId,
        DispatchScore score,
        long jobRevision,
        long dispatchStateRevision,
        CancellationToken ct = default);

    /// <summary>
    /// Assigns a job to the specified printer using a pre-computed dispatch score,
    /// skipping the redundant scoring pass for a batch dispatch.
    /// </summary>
    /// <param name="jobId">The print job to dispatch.</param>
    /// <param name="printerId">The target printer.</param>
    /// <param name="userId">The user initiating the dispatch.</param>
    /// <param name="preComputedScore">Score from a prior scoring pass.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated job DTO.</returns>
    Task<QueuedPrintJobDto> DispatchJobAsync(Guid jobId, Guid printerId, string userId, DispatchScore preComputedScore, CancellationToken ct = default);
}

internal sealed class StaleAutoDispatchSelectionException : InvalidOperationException
{
    public StaleAutoDispatchSelectionException()
    {
    }

    public StaleAutoDispatchSelectionException(string message)
        : base(message)
    {
    }

    public StaleAutoDispatchSelectionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
