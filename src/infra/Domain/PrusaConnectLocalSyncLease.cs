namespace Farm.Infrastructure.Domain;

/// <summary>
/// The single database lease that serializes Prusa Connect Local synchronization and ledger edits across
/// API instances (issue #4265). One row, <see cref="SingletonId"/>, always exists.
/// </summary>
public class PrusaConnectLocalSyncLease
{
    /// <summary>The key of the only lease row.</summary>
    public const int SingletonId = 1;

    public int Id { get; set; }

    /// <summary>A new identifier per acquisition; it is the fencing token every fenced write must match.</summary>
    public Guid? OwnerId { get; set; }

    /// <summary>Diagnostic description of the holder, such as host and process.</summary>
    public string? OwnerName { get; set; }

    public DateTime? AcquiredAtUtc { get; set; }

    /// <summary>After this time another instance may take the lease over.</summary>
    public DateTime? ExpiresAtUtc { get; set; }
}
