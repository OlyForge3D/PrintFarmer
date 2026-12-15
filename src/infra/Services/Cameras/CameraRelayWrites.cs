using Farm.Infrastructure.Repositories.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Cameras;

internal sealed record RelayUndo(IGo2RtcService Relay, Guid CameraId, string? PreviousRtspUrl);

/// <summary>Coordinates the camera editor and Buddy printer saves that share a go2rtc stream name.</summary>
internal static class CameraRelayWrites
{
    // Separate from discovery's per-printer gate. Hold the camera ID across read, relay, save and undo.
    internal static PrinterCameraSyncGate Gate { get; } = new();

    internal static async Task SaveWithRelayUndoAsync(
        this IUnitOfWork unitOfWork, RelayUndo? undo, ILogger logger, CancellationToken ct)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(ct);
        }
        catch when (undo is not null)
        {
            // The request may already be cancelled, which is often why the save failed.
            if (undo.PreviousRtspUrl is null)
            {
                if (!await undo.Relay.RemoveStreamAsync(undo.CameraId, CancellationToken.None))
                {
                    logger.LogWarning("go2rtc did not confirm rollback removal of camera {CameraId}; its source may remain registered until go2rtc restarts", undo.CameraId);
                }
            }
            else if (await undo.Relay.AddStreamAsync(undo.CameraId, undo.PreviousRtspUrl, CancellationToken.None) is null)
            {
                logger.LogWarning("go2rtc could not restore the previous stream for camera {CameraId} after a failed save", undo.CameraId);
            }

            throw;
        }
    }
}
