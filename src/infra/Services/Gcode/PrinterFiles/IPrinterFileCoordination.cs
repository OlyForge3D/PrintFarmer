using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Gcode.PrinterFiles;

/// <summary>Current database-backed authority for catalog and deferred actions.</summary>
public interface IPrinterFileAccessService
{
    Task<bool> CanReadAsync(Guid actorId, Guid printerId, CancellationToken ct = default);

    Task<bool> CanAccessLocalAsync(
        Guid actorId,
        Guid gcodeFileId,
        PrinterGroupAccessLevel minimumAccess = PrinterGroupAccessLevel.View,
        CancellationToken ct = default);

    Task<bool> CanActAsync(
        Guid actorId,
        Guid printerId,
        PrinterFileAction action,
        Guid? destinationPrinterId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Set-based catalog authority over candidate printers, equal per printer to
    /// <see cref="CanReadAsync"/>, Manage group access on readable printers, and
    /// <see cref="CanActAsync"/> for Copy and Delete. Uses a bounded number of queries
    /// independent of the candidate count and never caches authority across calls.
    /// </summary>
    Task<PrinterFileCatalogAuthority> GetCatalogAuthorityAsync(
        Guid actorId,
        IReadOnlyCollection<Guid> printerIds,
        CancellationToken ct = default);

    /// <summary>Set-based equivalent of <see cref="CanAccessLocalAsync"/>.</summary>
    Task<IReadOnlySet<Guid>> FilterAccessibleLocalAsync(
        Guid actorId,
        IReadOnlyCollection<Guid> gcodeFileIds,
        PrinterGroupAccessLevel minimumAccess = PrinterGroupAccessLevel.View,
        CancellationToken ct = default);

    /// <summary>
    /// Set-based operation-history authority. For each candidate,
    /// <see cref="PrinterFileHistoryAuthority.Allows"/> equals <see cref="CanReadAsync"/> (Copy) or
    /// <see cref="CanActAsync"/> (Queue) on its printers, and, when it names a local asset,
    /// <see cref="CanAccessLocalAsync"/> at View (Copy) or Submit (Queue). Uses a bounded number of
    /// queries independent of the candidate count and never caches authority across calls.
    /// </summary>
    Task<PrinterFileHistoryAuthority> GetHistoryAuthorityAsync(
        Guid actorId,
        IReadOnlyCollection<PrinterFileHistoryCandidate> candidates,
        CancellationToken ct = default);
}

/// <summary>The authorization-relevant shape of one Copy or Queue history row.</summary>
public sealed record PrinterFileHistoryCandidate(
    PrinterFileAction Action,
    Guid SourcePrinterId,
    Guid? DestinationPrinterId,
    Guid? GcodeFileId);

/// <summary>Operation-history authority for one actor at one point in time.</summary>
public sealed record PrinterFileHistoryAuthority(
    IReadOnlySet<Guid> Readable,
    IReadOnlySet<Guid> QueueDestinations,
    IReadOnlySet<Guid> ViewableLocal,
    IReadOnlySet<Guid> SubmittableLocal)
{
    public static PrinterFileHistoryAuthority None { get; } =
        new(new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>());

    public bool Allows(PrinterFileHistoryCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return candidate.Action switch
        {
            PrinterFileAction.Copy => Readable.Contains(candidate.SourcePrinterId) &&
                (candidate.GcodeFileId is not Guid copied || ViewableLocal.Contains(copied)),
            PrinterFileAction.Queue => Readable.Contains(candidate.SourcePrinterId) &&
                candidate.DestinationPrinterId is Guid destination &&
                QueueDestinations.Contains(destination) &&
                (candidate.GcodeFileId is not Guid queued || SubmittableLocal.Contains(queued)),
            _ => false,
        };
    }
}

/// <summary>Per-printer catalog authority for one actor at one point in time.</summary>
public sealed record PrinterFileCatalogAuthority(
    IReadOnlySet<Guid> Readable,
    IReadOnlySet<Guid> Manageable,
    IReadOnlySet<Guid> Copyable,
    IReadOnlySet<Guid> Deletable)
{
    public static PrinterFileCatalogAuthority None { get; } =
        new(new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>());
}

/// <summary>Shared finite I/O slots and one exclusive feature owner per printer.</summary>
public interface IPrinterFileLeaseCoordinator
{
    Task<IPrinterFileLease?> TryAcquireAsync(
        Guid printerId,
        bool interactive,
        CancellationToken ct = default);

    /// <summary>Bypasses discovery scheduling but requires confirmed idle throughout ownership.</summary>
    Task<IPrinterFileLease?> TryAcquireForRefreshAsync(Guid printerId, CancellationToken ct = default);

    /// <summary>
    /// Interactive acquisition that waits up to <paramref name="capacityWait"/> while other printer-file work
    /// (typically a short background enrichment pass) holds the printer's lease or every I/O slot.
    /// Other refusals, such as a missing or disabled printer, return immediately. The bound is checked between
    /// polls, so one in-flight acquisition (including its serialization retries) may finish shortly after it.
    /// </summary>
    Task<IPrinterFileLease?> TryAcquireInteractiveAsync(
        Guid printerId,
        TimeSpan capacityWait,
        CancellationToken ct = default);
}

/// <summary>
/// Renewable ownership. Lease loss cancels Token; callers must also validate
/// current ownership immediately before committing publication or mutation.
/// </summary>
public interface IPrinterFileLease : IAsyncDisposable
{
    Guid PrinterId { get; }

    Guid OwnerId { get; }

    long Fence { get; }

    long ConfigurationGeneration { get; }

    long MutationGeneration { get; }

    CancellationToken Token { get; }

    Task<bool> IsCurrentAsync(CancellationToken ct = default);

    /// <summary>
    /// Takes database write barriers for current configuration and ownership in
    /// the caller's transaction. Publication must commit in that same transaction.
    /// </summary>
    Task<bool> FencePublicationAsync(AppDbContext db, CancellationToken ct = default);
}
