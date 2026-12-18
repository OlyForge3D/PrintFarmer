using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Queue;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Exact backend observation that caused a terminal callback. The identity is captured
/// before a poller overwrites its previous active-job state.
/// </summary>
public sealed record PrinterTerminalObservation(
    string? BackendIdentity,
    Guid? DispatchAttemptId = null)
{
    /// <summary>A cancellation state, distinct from a generic backend failure.</summary>
    public bool IsCancellation { get; init; }

    /// <summary>History UIDs must match exactly, never by file name.</summary>
    public bool IsHistoryJobId { get; init; }

    /// <summary>Bind a terminal poll to its source revision and cache generation.</summary>
    public static PrinterTerminalObservation FromPoll(Printer printer, string? identity, Func<bool> isCurrent) =>
        new(identity)
        {
            PollSource = ControlPrinterSnapshot.FromPrinter(printer),
            IsCurrentPoll = isCurrent,
        };

    /// <summary>Carry the preceding poll's interruption evidence into the callback before cache publication.</summary>
    public static PrinterTerminalObservation FromPoll(
        Printer printer, string? identity, Func<bool> isCurrent, PrinterStatusCacheSnapshot? previous) =>
        FromPoll(printer, identity, isCurrent) with { PreviousPoll = previous };

    internal PrinterStatusCacheSnapshot? PreviousPoll { get; private init; }

    internal ControlPrinterSnapshot? PollSource { get; private init; }

    /// <summary>Start of the original terminal read, including when retrying a lost stop write.</summary>
    public DateTime? PollStartedAtUtc { get; init; }

    internal ControlPrinterSnapshot? ProbeSource { get; init; }

    internal double? HistoryStart { get; init; }

    internal Func<bool>? IsCurrentPoll { get; private init; }

    /// <summary>The poller must refresh instead of consuming a transition from an obsolete row.</summary>
    public bool PollSourceChanged { get; internal set; }

    /// <summary>Includes a retained cancellation even when the print itself has not yet ended.</summary>
    public bool PollCommitted { get; internal set; }

    /// <summary>Exact owner of a staged STOPPED receipt. Staging alone does not prove cancellation.</summary>
    public Guid? StagedCancellationAttemptId { get; internal set; }

    // Restoring a retained callback is not authoritative history, even when matched by exact UID.
    internal RetiringAbort? CancellationFallback { get; init; }

    // Exact terminal history can disprove a durable Abort while that command still owns the barrier.
    internal DurableAbortRejection? DurableAbort { get; init; }
}

internal sealed record RetiringAbort(Guid Id, long Revision, DateTime NowUtc);

internal sealed record DurableAbortRejection(Guid Id, long Revision, TimeProvider Clock);

/// <summary>
/// Service for synchronizing print job completion status when printers finish printing.
/// Called by subscription services (e.g., MoonrakerSubscriptionService) when printer state
/// transitions from "printing" to a completed state (standby, complete, idle).
/// </summary>
public interface IPrintJobCompletionService
{
    /// <summary>
    /// Marks the currently printing job for a printer as completed.
    /// This should be called when the printer state transitions from "printing" to "standby", "complete", or "idle".
    /// </summary>
    /// <param name="printerId">The ID of the printer that finished printing.</param>
    /// <param name="completionState">The final state (e.g., "standby", "complete", "idle").</param>
    /// <param name="observation">Exact attempt/backend identity captured by the status producer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if a job was marked as completed; false if no printing job was found.</returns>
    Task<bool> MarkCurrentJobAsCompletedAsync(
        Guid printerId,
        string completionState,
        PrinterTerminalObservation observation,
        CancellationToken ct = default);

    /// <summary>
    /// Marks the currently printing job for a printer as failed.
    /// This should be called when the printer state transitions to an error state or cancellation.
    /// </summary>
    /// <param name="printerId">The ID of the printer that encountered an error.</param>
    /// <param name="failureReason">The reason for the failure.</param>
    /// <param name="observation">Exact attempt/backend identity captured by the status producer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if a job was marked as failed; false if no printing job was found.</returns>
    Task<bool> MarkCurrentJobAsFailedAsync(
        Guid printerId,
        string failureReason,
        PrinterTerminalObservation observation,
        CancellationToken ct = default);

    /// <summary>
    /// Synchronizes orphaned jobs that are stuck in "Printing" status but the printer is now idle.
    /// This can happen if the API was restarted/redeployed while a print was in progress.
    /// Should be called on startup or manually via admin endpoint.
    /// </summary>
    /// <param name="printerStateLookup">
    /// A function that returns the current printer status snapshot for a given printer ID.
    /// Returns null if the printer state is unknown.
    /// </param>
    /// <param name="actorSubject">Authenticated operator or trusted system subject invoking reconciliation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of jobs that were synchronized.</returns>
    Task<int> SyncOrphanedPrintingJobsAsync(
        Func<Guid, PrinterStatusCacheSnapshot?> printerStateLookup,
        string actorSubject,
        CancellationToken ct = default);

    /// <summary>
    /// Ensures a print job record exists for a printer that has transitioned to "Printing" state.
    /// If no active job (Starting/Printing) exists for the printer, creates a synthetic external
    /// print job to track the externally-started print (e.g., via OrcaSlicer "Upload and Print").
    /// External jobs are passive tracking records — they do not trigger auto-dispatch.
    /// </summary>
    /// <param name="printerId">The ID of the printer that started printing.</param>
    /// <param name="fileName">The filename from the printer status, if available.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if a new external print job was created; false if an active job already exists.</returns>
    Task<bool> EnsureExternalPrintJobExistsAsync(Guid printerId, string? fileName, CancellationToken ct = default);
}
