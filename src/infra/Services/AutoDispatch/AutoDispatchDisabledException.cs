namespace Farm.Infrastructure.Services.AutoDispatch;

/// <summary>
/// Raised when an auto-dispatch ready confirmation targets a printer whose auto-dispatch
/// is turned off, so the confirmation cannot start the next queued job.
/// </summary>
public sealed class AutoDispatchDisabledException : InvalidOperationException
{
    /// <summary>
    /// Stable API error code clients use to recognise this failure.
    /// </summary>
    public const string ErrorCode = "auto_dispatch_disabled";

    /// <summary>
    /// Initializes a new instance of the <see cref="AutoDispatchDisabledException"/> class.
    /// </summary>
    public AutoDispatchDisabledException()
        : base("Auto-dispatch is off for this printer, so no job was started.")
    {
    }

    /// <summary>
    /// Initializes a new instance with a caller-provided message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public AutoDispatchDisabledException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance with a caller-provided message and underlying cause.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this failure.</param>
    public AutoDispatchDisabledException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Creates the exception with an operator-facing message that names the printer.
    /// </summary>
    /// <param name="printerName">The printer's display name.</param>
    /// <returns>The exception to throw.</returns>
    public static AutoDispatchDisabledException ForPrinter(string printerName) =>
        new($"Auto-dispatch is off for {printerName}, so no job was started. Start the next job manually, or turn auto-dispatch on for this printer.");
}
