namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>Outcome of listing the cameras associated with a Prusa Connect Local device.</summary>
public enum PrusaConnectLocalCameraListStatus
{
    /// <summary>The server answered; the list may be empty when no camera is associated or visible to the caller.</summary>
    Available,

    /// <summary>The server does not serve the camera API (HTTP 404), for example a build without the media plane.</summary>
    ModuleUnavailable,

    /// <summary>The server rejected the credential.</summary>
    Unauthorized,

    /// <summary>The server was unreachable, timed out or returned a server error.</summary>
    Unreachable,

    /// <summary>The server returned an unexpected status or a malformed body.</summary>
    Failed,
}

/// <summary>Outcome of fetching a camera snapshot through Prusa Connect Local.</summary>
public enum PrusaConnectLocalCameraSnapshotStatus
{
    /// <summary>A validated JPEG image was returned.</summary>
    Image,

    /// <summary>The camera has not produced a frame yet (HTTP 204).</summary>
    NoFrameYet,

    /// <summary>The camera is not associated with this device, or its name is invalid.</summary>
    NotFound,

    /// <summary>The camera does not offer snapshots, or the server refused the snapshot request (HTTP 422).</summary>
    Unsupported,

    /// <summary>The server does not serve the camera API.</summary>
    ModuleUnavailable,

    /// <summary>The server rejected the credential.</summary>
    Unauthorized,

    /// <summary>The server or the device did not answer (including HTTP 502), or the request timed out.</summary>
    Unreachable,

    /// <summary>The server returned an unexpected status, content type or image.</summary>
    Failed,
}

/// <summary>A camera associated with a Prusa Connect Local device.</summary>
/// <remarks>Carries no URL, address or credential; snapshots are fetched by name through the device URL.</remarks>
/// <param name="Name">The camera name assigned on the server.</param>
/// <param name="Type">The camera type identifier reported by the server.</param>
/// <param name="SupportsSnapshot">Whether the camera offers still snapshots.</param>
/// <param name="SupportsStream">Whether the server offers an MJPEG stream (not used by PrintFarmer).</param>
/// <param name="SupportsWebRtc">Whether the camera offers WebRTC live view (not supported by PrintFarmer).</param>
/// <param name="Serving">Whether the camera is currently serving frames.</param>
/// <param name="MinIntervalMs">The minimum snapshot interval advertised by the server, if any.</param>
public sealed record PrusaConnectLocalCameraSummary(
    string Name,
    string? Type,
    bool SupportsSnapshot,
    bool SupportsStream,
    bool SupportsWebRtc,
    bool Serving,
    int? MinIntervalMs);

/// <summary>The cameras associated with a device, with the outcome of the request.</summary>
/// <param name="Status">The request outcome.</param>
/// <param name="Cameras">The cameras; empty unless <paramref name="Status"/> is <see cref="PrusaConnectLocalCameraListStatus.Available"/>.</param>
public sealed record PrusaConnectLocalCameraListResult(
    PrusaConnectLocalCameraListStatus Status,
    IReadOnlyList<PrusaConnectLocalCameraSummary> Cameras);

/// <summary>A camera snapshot fetch outcome.</summary>
/// <param name="Status">The fetch outcome.</param>
/// <param name="Content">The JPEG bytes when <paramref name="Status"/> is <see cref="PrusaConnectLocalCameraSnapshotStatus.Image"/>.</param>
public sealed record PrusaConnectLocalCameraSnapshotResult(
    PrusaConnectLocalCameraSnapshotStatus Status,
    byte[]? Content = null);
