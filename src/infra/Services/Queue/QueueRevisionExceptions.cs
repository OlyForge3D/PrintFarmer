namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Raised when a caller-supplied <c>If-Match</c> revision no longer matches the persisted
/// row. Maps to HTTP <c>412 Precondition Failed</c> — the request was well-formed but the
/// resource moved on. Distinct from <see cref="QueueSemanticConflictException"/> (409),
/// which means the request conflicts with the resource's current semantics.
/// </summary>
public sealed class QueueRevisionConflictException : InvalidOperationException
{
    /// <summary>Current print-job row version, when the conflicted operation targeted a job.</summary>
    public byte[]? CurrentJobRowVersion { get; }

    /// <summary>Current printer dispatch-state row version, when available.</summary>
    public byte[]? CurrentDispatchStateRowVersion { get; }

    /// <summary>Current neighbour job row version, when available.</summary>
    public byte[]? CurrentNeighborRowVersion { get; }

    /// <summary>Initializes a new instance of the <see cref="QueueRevisionConflictException"/> class.</summary>
    public QueueRevisionConflictException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueueRevisionConflictException"/> class.</summary>
    /// <param name="message">Human-readable detail.</param>
    public QueueRevisionConflictException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a conflict carrying the authoritative revisions clients need to retry.
    /// </summary>
    public QueueRevisionConflictException(
        string message,
        byte[]? currentJobRowVersion,
        byte[]? currentDispatchStateRowVersion,
        byte[]? currentNeighborRowVersion = null)
        : base(message)
    {
        CurrentJobRowVersion = currentJobRowVersion?.ToArray();
        CurrentDispatchStateRowVersion = currentDispatchStateRowVersion?.ToArray();
        CurrentNeighborRowVersion = currentNeighborRowVersion?.ToArray();
    }

    /// <summary>Initializes a new instance of the <see cref="QueueRevisionConflictException"/> class.</summary>
    /// <param name="message">Human-readable detail.</param>
    /// <param name="innerException">Underlying cause.</param>
    public QueueRevisionConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when a required precondition header (<c>If-Match</c>, <c>Idempotency-Key</c>) is
/// absent. Maps to HTTP <c>428 Precondition Required</c>.
/// </summary>
public sealed class QueuePreconditionRequiredException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="QueuePreconditionRequiredException"/> class.</summary>
    public QueuePreconditionRequiredException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueuePreconditionRequiredException"/> class.</summary>
    /// <param name="message">Human-readable detail.</param>
    public QueuePreconditionRequiredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueuePreconditionRequiredException"/> class.</summary>
    /// <param name="message">Human-readable detail.</param>
    /// <param name="innerException">Underlying cause.</param>
    public QueuePreconditionRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when a request conflicts with the resource's current semantics (for example a
/// job that is already printing). Maps to HTTP <c>409 Conflict</c> — re-fetching and
/// retrying with a fresh ETag will NOT help; the caller must change the request.
/// </summary>
public class QueueSemanticConflictException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="QueueSemanticConflictException"/> class.</summary>
    public QueueSemanticConflictException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueueSemanticConflictException"/> class.</summary>
    /// <param name="message">Human-readable detail.</param>
    public QueueSemanticConflictException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueueSemanticConflictException"/> class.</summary>
    /// <param name="message">Human-readable detail.</param>
    /// <param name="innerException">Underlying cause.</param>
    public QueueSemanticConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when a lifecycle command targets a job whose active dispatch claim is indeterminate
/// (the start outcome is unknown and awaiting reconciliation). Queueing the command would only
/// wait behind the start barrier; the operator must check the printer and use the recovery
/// escape hatch instead. Maps to HTTP <c>409 Conflict</c> with
/// <c>error = "dispatch_reconciliation_required"</c>.
/// </summary>
public sealed class QueueDispatchReconciliationRequiredException : QueueSemanticConflictException
{
    /// <summary>Stable error code returned to clients.</summary>
    public const string ErrorCode = "dispatch_reconciliation_required";

    private const string DefaultMessage =
        "PrintFarmer cannot confirm whether the printer started this job. Check the printer, then release it before cancelling.";

    /// <summary>Initializes a new instance of the <see cref="QueueDispatchReconciliationRequiredException"/> class.</summary>
    public QueueDispatchReconciliationRequiredException()
        : base(DefaultMessage)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueueDispatchReconciliationRequiredException"/> class.</summary>
    public QueueDispatchReconciliationRequiredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueueDispatchReconciliationRequiredException"/> class.</summary>
    public QueueDispatchReconciliationRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="QueueDispatchReconciliationRequiredException"/> class.</summary>
    public QueueDispatchReconciliationRequiredException(
        Guid jobId,
        Guid printerId,
        string? printerName,
        Guid dispatchAttemptId)
        : base(BuildMessage(printerName))
    {
        JobId = jobId;
        PrinterId = printerId;
        PrinterName = printerName;
        DispatchAttemptId = dispatchAttemptId;
    }

    // Clients without a native recovery flow (the iOS app) display this detail verbatim.
    private static string BuildMessage(string? printerName)
    {
        string name = string.IsNullOrWhiteSpace(printerName) ? "the printer" : printerName;
        return $"PrintFarmer can't confirm whether {name} started this print. Check {name}. "
            + "If it isn't printing, release it in the PrintFarmer web app, then cancel the job.";
    }

    /// <summary>The job whose dispatch is indeterminate.</summary>
    public Guid JobId { get; }

    /// <summary>The printer holding the indeterminate claim.</summary>
    public Guid PrinterId { get; }

    /// <summary>The printer's display name, when known.</summary>
    public string? PrinterName { get; }

    /// <summary>The indeterminate dispatch attempt.</summary>
    public Guid DispatchAttemptId { get; }
}
