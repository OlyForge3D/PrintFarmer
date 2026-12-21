using Farm.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// The single definition of "this printer has a linked camera" for bed-clear evidence paths,
/// so acknowledgement, processing and manual capture classify <c>no_camera_attached</c> alike.
/// </summary>
public static class BedClearCameraLinks
{
    /// <summary>Returns whether any camera is linked to the printer. Lookup failures propagate.</summary>
    public static Task<bool> AnyAsync(AppDbContext db, Guid printerId, CancellationToken ct) =>
        db.Printers
            .AsNoTracking()
            .Where(candidate => candidate.Id == printerId)
            .SelectMany(candidate => candidate.CameraLinks)
            .AnyAsync(ct);

    /// <summary>
    /// Best-effort variant for acknowledgement paths: a failed lookup is logged and treated as
    /// linked, leaving the evidence Pending for the processor to re-check. Cancellation propagates.
    /// </summary>
    public static async Task<bool> AnyOrAssumeLinkedAsync(
        AppDbContext db,
        Guid printerId,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            return await AnyAsync(db, printerId, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(
                exception,
                "Could not determine camera links for printer {PrinterId}; leaving evidence for the processor.",
                printerId);
            return true;
        }
    }
}
