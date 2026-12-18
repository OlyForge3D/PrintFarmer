namespace Farm.Infrastructure.Domain;

/// <summary>
/// Tracks state transitions for a print job (Phase 3C)
/// </summary>
public class JobStateHistory
{
    public Guid Id { get; set; }

    public Guid JobId { get; set; }

    public PrintJob PrintJob { get; set; } = null!;

    public string FromState { get; set; } = string.Empty; // Previous state

    public string ToState { get; set; } = string.Empty; // New state

    public DateTime TransitionedAtUtc { get; set; }

    public TimeSpan? DurationInState { get; set; } // How long job stayed in FromState

    public string? Notes { get; set; } // Optional notes about the transition

    /// <summary>Printer-scoped occurrence retired when an Abort or intermediate copy returns a job to the queue.</summary>
    public Guid? RetiredPrinterId { get; set; }

    public string? RetiredBackendJobId { get; set; }

    public string? RetiredEndpointHash { get; set; }

    /// <summary>Upgrade-only fallback for old attempts with no endpoint fingerprint.</summary>
    public long? RetiredLegacyPrinterRevision { get; set; }

    /// <summary>Inclusive Unix-second bounds. Equal when the provider supplied a print start.</summary>
    public long? RetiredStartMin { get; set; }

    public long? RetiredStartMax { get; set; }

    public DateTime CreatedAt { get; set; }
}
