namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// An attempted registration without a confirmed snapshot may still have changed the relay.
/// Disabled or blocked registrations are not attempted and need no rollback.
/// </summary>
public readonly record struct RelayRegistration(bool Attempted, string? SnapshotUrl);

/// <summary>
/// Manages go2rtc stream registration for RTSP cameras.
/// When go2rtc is enabled, syncs Camera entities with go2rtc streams
/// and derives snapshot URLs from the go2rtc API.
/// </summary>
public interface IGo2RtcService
{
    /// <summary>
    /// Registers or updates an RTSP stream in go2rtc for the given camera.
    /// No-op when go2rtc is disabled or the target is blocked.
    /// </summary>
    /// <param name="cameraId">The camera entity ID (used as stream name).</param>
    /// <param name="rtspUrl">The RTSP stream URL to register.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether registration was attempted and the frame URL if confirmed.</returns>
    Task<RelayRegistration> AddStreamAsync(Guid cameraId, string rtspUrl, CancellationToken ct);

    /// <summary>
    /// Attempts to remove a stream from go2rtc for the given camera, even when integration
    /// is disabled, if the relay address is configured.
    /// </summary>
    /// <param name="cameraId">The camera entity ID (used as stream name).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when go2rtc confirmed removal; <see langword="false"/> when the address
    /// is missing, go2rtc could not be reached, or it refused the request. The stream and any
    /// credentials in its source may still be registered when removal is unconfirmed.
    /// </returns>
    Task<bool> RemoveStreamAsync(Guid cameraId, CancellationToken ct);

    /// <summary>
    /// Returns whether go2rtc integration is currently enabled and configured.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Gets the snapshot URL for a camera via go2rtc.
    /// </summary>
    /// <param name="cameraId">The camera entity ID.</param>
    /// <returns>The snapshot URL, or null if go2rtc is disabled.</returns>
    string? GetSnapshotUrl(Guid cameraId);
}
