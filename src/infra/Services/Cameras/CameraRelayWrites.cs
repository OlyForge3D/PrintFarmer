using Farm.Infrastructure.Repositories.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Cameras;

internal sealed record RelayUndo(IGo2RtcService Relay, Guid CameraId, string? PreviousRtspUrl)
{
    internal async Task RestoreAsync(ILogger logger)
    {
        // A lost response or cancelled request can leave the new stream registered.
        try
        {
            if (PreviousRtspUrl is null)
            {
                if (!await Relay.RemoveStreamAsync(CameraId, CancellationToken.None))
                {
                    logger.LogWarning("go2rtc did not confirm rollback removal of camera {CameraId}; its source may remain registered until go2rtc restarts", CameraId);
                }
            }
            else if ((await Relay.AddStreamAsync(CameraId, PreviousRtspUrl, CancellationToken.None)).SnapshotUrl is null)
            {
                logger.LogWarning("go2rtc could not restore the previous stream for camera {CameraId}", CameraId);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(ex, "go2rtc rollback failed for camera {CameraId}", CameraId);
        }
    }
}

/// <summary>Coordinates the camera editor and Buddy printer saves that share a go2rtc stream name.</summary>
internal static class CameraRelayWrites
{
    // Separate from discovery's per-printer gate. Hold the camera ID across read, relay, save and undo.
    internal static PrinterCameraSyncGate Gate { get; } = new();

    internal static async Task RemoveAfterDeleteAsync(this IGo2RtcService relay, Guid cameraId, ILogger logger)
    {
        // The deletion is durable. A client disconnect must not cancel the last chance to remove this stream.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            if (!await relay.RemoveStreamAsync(cameraId, timeout.Token))
            {
                logger.LogWarning("go2rtc did not confirm removal of the stream for deleted camera {CameraId}; its source may remain registered until go2rtc restarts", cameraId);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(ex, "go2rtc removal failed for deleted camera {CameraId}", cameraId);
        }
    }

    internal static async Task SaveWithRelayUndoAsync(
        this IUnitOfWork unitOfWork, RelayUndo? undo, ILogger logger, CancellationToken ct)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(ct);
        }
        catch when (undo is not null)
        {
            await undo.RestoreAsync(logger);
            throw;
        }
    }
}
