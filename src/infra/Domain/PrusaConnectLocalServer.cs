namespace Farm.Infrastructure.Domain;

/// <summary>
/// A Prusa Connect Local server registered with PrintFarmer. PrintFarmer enumerates the server's
/// devices and enrols each physical printer exactly once (issue #4242).
/// </summary>
public class PrusaConnectLocalServer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The server origin, for example <c>http://10.0.0.70:8080</c>.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// The bearer API key protected with <c>ISensitiveDataProtector</c>; never stored or returned in plain text.
    /// </summary>
    public string? EncryptedApiKey { get; set; }

    /// <summary>Disabled servers are neither synchronized nor used to enrol printers.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>When false, new devices are recorded as <see cref="PrusaConnectLocalDeviceState.Discovered"/> only.</summary>
    public bool AutoEnrollEnabled { get; set; } = true;

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    public DateTime? LastSyncAttemptAtUtc { get; set; }

    public DateTime? LastSyncSucceededAtUtc { get; set; }

    /// <summary>A sanitized description of the last failed sync; null after a successful sync.</summary>
    public string? LastSyncError { get; set; }

    public ICollection<PrusaConnectLocalDevice> Devices { get; set; } = new List<PrusaConnectLocalDevice>();
}

/// <summary>
/// The enrolment ledger entry for one device reported by a Prusa Connect Local server.
/// </summary>
public class PrusaConnectLocalDevice
{
    public Guid Id { get; set; }

    public Guid ServerId { get; set; }

    public PrusaConnectLocalServer? Server { get; set; }

    /// <summary>The device UUID reported by the server.</summary>
    public Guid DeviceId { get; set; }

    public string? Name { get; set; }

    public string? Model { get; set; }

    public string? Serial { get; set; }

    public string? Firmware { get; set; }

    public bool Connected { get; set; }

    /// <summary>False when the last successful enumeration no longer listed the device. Printers are never deleted.</summary>
    public bool PresentOnServer { get; set; } = true;

    public DateTime FirstSeenAtUtc { get; set; }

    public DateTime LastSeenAtUtc { get; set; }

    public PrusaConnectLocalDeviceState State { get; set; } = PrusaConnectLocalDeviceState.Discovered;

    /// <summary>A short operator-facing explanation of <see cref="State"/>.</summary>
    public string? StateDetail { get; set; }

    /// <summary>The PrintFarmer printer enrolled for this device.</summary>
    public Guid? PrinterId { get; set; }

    public Printer? Printer { get; set; }

    /// <summary>The existing printer that blocked enrolment, for conflict states.</summary>
    public Guid? ConflictPrinterId { get; set; }

    /// <summary>
    /// The linked printer's previous connection (backend, address and credentials) as protected JSON, kept so an
    /// administrator can undo a manual resolution. Null when there is nothing to undo.
    /// </summary>
    public string? RollbackSnapshot { get; set; }

    /// <summary>When an administrator last resolved or undid this device manually.</summary>
    public DateTime? ResolvedAtUtc { get; set; }

    /// <summary>Who last resolved or undid this device manually.</summary>
    public string? ResolvedBy { get; set; }
}

/// <summary>
/// An append-only record of one manual resolution or undo. It has no foreign keys, so it outlives the server,
/// device row and printer it describes.
/// </summary>
public class PrusaConnectLocalResolutionAuditEntry
{
    public Guid Id { get; set; }

    public DateTime OccurredAtUtc { get; set; }

    public string Actor { get; set; } = string.Empty;

    public PrusaConnectLocalResolutionAction Action { get; set; }

    public Guid ServerId { get; set; }

    public string? ServerName { get; set; }

    /// <summary>The device UUID reported by the server.</summary>
    public Guid DeviceId { get; set; }

    public string? DeviceName { get; set; }

    public Guid PrinterId { get; set; }

    public string? PrinterName { get; set; }

    /// <summary>The printer's backend before the action.</summary>
    public PrinterBackend? PreviousBackend { get; set; }

    /// <summary>The printer's backend after the action.</summary>
    public PrinterBackend NewBackend { get; set; }
}

/// <summary>What a manual resolution did.</summary>
public enum PrusaConnectLocalResolutionAction
{
    /// <summary>An existing printer was switched to the device in place.</summary>
    SwitchedInPlace = 0,

    /// <summary>The device was added as a new printer.</summary>
    AddedAsNew = 1,

    /// <summary>A switched printer was restored to its earlier connection.</summary>
    SwitchedBack = 2,
}

/// <summary>Enrolment state of a Prusa Connect Local device.</summary>
public enum PrusaConnectLocalDeviceState
{
    /// <summary>Seen on the server but not enrolled (auto-enrol is off, or awaiting a retry).</summary>
    Discovered = 0,

    /// <summary>Linked to a PrintFarmer printer.</summary>
    Enrolled = 1,

    /// <summary>The serial matches a printer on another backend; an in-place backend switch is a follow-up.</summary>
    MigrationCandidate = 2,

    /// <summary>The device is already enrolled through another server or another Prusa Connect Local printer.</summary>
    AlreadyEnrolledElsewhere = 3,

    /// <summary>Identity could not be verified against existing printers; retried on the next sync.</summary>
    IdentityUnverified = 4,

    /// <summary>The enrolled printer was deleted; the device is not re-added until an administrator retries it.</summary>
    Removed = 5,

    /// <summary>Creating the printer failed; retried on the next sync.</summary>
    EnrollmentFailed = 6,
}
