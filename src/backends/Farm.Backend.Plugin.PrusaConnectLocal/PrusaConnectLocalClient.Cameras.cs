using System.Net;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Camera discovery and snapshot access for cameras already associated with a device on the
/// Prusa Connect Local server.
/// </summary>
/// <remarks>
/// <para>
/// Cameras are listed with <c>GET /api/v1/cameras?device={uuid}</c> and snapshots read with
/// <c>GET /api/v1/cameras/{name}/snapshot</c>, both with the printer's bearer credential, so the
/// server's own per-device authorization decides what is visible. Camera addresses are never
/// stored or returned: snapshots go through this client, never through a stored camera URL.
/// </para>
/// <para>
/// Live view (MJPEG stream or WebRTC) is not supported. Camera setup and pairing stay on the server.
/// </para>
/// </remarks>
public sealed partial class PrusaConnectLocalClient
{
    /// <summary>Maximum camera snapshot size accepted.</summary>
    internal const int MaxSnapshotBytes = 8 * 1024 * 1024;

    /// <summary>Maximum camera name length accepted.</summary>
    internal const int MaxCameraNameLength = 128;

    /// <summary>Maximum number of cameras accepted from one list response.</summary>
    internal const int MaxCameras = 32;

    /// <inheritdoc />
    public async Task<PrusaConnectLocalCameraListResult> ListCamerasAsync(
        string baseUrl,
        PrinterCredential? credential,
        CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        return await ListCamerasCoreAsync(origin, deviceId, Bearer(credential), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalCameraSnapshotResult> GetCameraSnapshotAsync(
        string baseUrl,
        string cameraName,
        PrinterCredential? credential,
        CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        if (!IsValidCameraName(cameraName))
        {
            return new PrusaConnectLocalCameraSnapshotResult(PrusaConnectLocalCameraSnapshotStatus.NotFound);
        }

        string? bearer = Bearer(credential);

        // Camera names are server-wide; only read a camera the server associates with this device.
        PrusaConnectLocalCameraListResult list = await ListCamerasCoreAsync(origin, deviceId, bearer, ct).ConfigureAwait(false);
        if (list.Status != PrusaConnectLocalCameraListStatus.Available)
        {
            return new PrusaConnectLocalCameraSnapshotResult(ToSnapshotStatus(list.Status));
        }

        PrusaConnectLocalCameraSummary? camera = list.Cameras.FirstOrDefault(
            c => string.Equals(c.Name, cameraName, StringComparison.Ordinal));
        if (camera is null)
        {
            return new PrusaConnectLocalCameraSnapshotResult(PrusaConnectLocalCameraSnapshotStatus.NotFound);
        }

        if (!camera.SupportsSnapshot)
        {
            return new PrusaConnectLocalCameraSnapshotResult(PrusaConnectLocalCameraSnapshotStatus.Unsupported);
        }

        return await FetchSnapshotAsync(origin, camera.Name, bearer, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Prusa Connect Local cameras have no directly reachable URL to store.</remarks>
    public (string? StreamUrl, string? SnapshotUrl) GetDefaultCameraUrls(Printer printer) => (null, null);

    /// <inheritdoc />
    /// <remarks>
    /// Uses the device's associated cameras only when no camera with a snapshot URL is configured,
    /// so an explicitly configured standalone camera keeps priority.
    /// </remarks>
    public bool ShouldTriggerSnapshot(Printer printer, string? snapshotUrl) => string.IsNullOrWhiteSpace(snapshotUrl);

    /// <inheritdoc />
    /// <remarks>
    /// Returns a snapshot from the device's first snapshot-capable camera, preferring cameras that
    /// are currently serving frames, ordered by name. Returns <c>null</c> when none is available.
    /// </remarks>
    public async Task<byte[]?> GetTriggeredCameraSnapshotAsync(
        string baseUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        if (!PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId))
        {
            return null;
        }

        string? bearer = Bearer(credential);
        PrusaConnectLocalCameraListResult list = await ListCamerasCoreAsync(origin, deviceId, bearer, ct).ConfigureAwait(false);
        PrusaConnectLocalCameraSummary? camera = list.Cameras
            .Where(c => c.SupportsSnapshot)
            .OrderByDescending(c => c.Serving)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        if (camera is null)
        {
            return null;
        }

        PrusaConnectLocalCameraSnapshotResult snapshot = await FetchSnapshotAsync(origin, camera.Name, bearer, ct).ConfigureAwait(false);
        return snapshot.Status == PrusaConnectLocalCameraSnapshotStatus.Image ? snapshot.Content : null;
    }

    /// <summary>Whether a camera name is safe to place in a request path.</summary>
    internal static bool IsValidCameraName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        name.Length <= MaxCameraNameLength &&
        name is not "." and not ".." &&
        name.Trim().Length == name.Length &&
        !name.Any(char.IsControl);

    private async Task<PrusaConnectLocalCameraListResult> ListCamerasCoreAsync(
        Uri origin,
        Guid deviceId,
        string? bearer,
        CancellationToken ct)
    {
        PclCameraList response;
        try
        {
            response = await _api.GetJsonAsync<PclCameraList>(
                PrusaConnectLocalApi.CamerasUri(origin, deviceId), bearer, ct).ConfigureAwait(false);
        }
        catch (PrusaConnectLocalApiException ex)
        {
            _logger.LogDebug("Prusa Connect Local camera list failed ({Kind}, {Status})", ex.Kind, (int?)ex.StatusCode);
            return new PrusaConnectLocalCameraListResult(ToListStatus(ex.Kind), []);
        }

        List<PrusaConnectLocalCameraSummary> cameras = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (PclCamera item in response.Items ?? [])
        {
            // Fail closed: keep only cameras the server explicitly associates with this device.
            if (item is null ||
                !Guid.TryParse(item.DeviceId, out Guid owner) ||
                owner != deviceId ||
                !IsValidCameraName(item.Name) ||
                !seen.Add(item.Name!))
            {
                continue;
            }

            cameras.Add(new PrusaConnectLocalCameraSummary(
                item.Name!,
                item.Type,
                item.Snapshot == true,
                item.Stream == true,
                item.Watch == true,
                item.Serving == true,
                item.MinIntervalMs is >= 0 ? (int)Math.Min(item.MinIntervalMs.Value, int.MaxValue) : null));
            if (cameras.Count == MaxCameras)
            {
                break;
            }
        }

        return new PrusaConnectLocalCameraListResult(PrusaConnectLocalCameraListStatus.Available, cameras);
    }

    private async Task<PrusaConnectLocalCameraSnapshotResult> FetchSnapshotAsync(
        Uri origin,
        string cameraName,
        string? bearer,
        CancellationToken ct)
    {
        try
        {
            return await _api.WithRequestTimeoutAsync(
                token => FetchSnapshotCoreAsync(PrusaConnectLocalApi.CameraSnapshotUri(origin, cameraName), bearer, token),
                ct).ConfigureAwait(false);
        }
        catch (PrusaConnectLocalApiException ex)
        {
            _logger.LogDebug("Prusa Connect Local camera snapshot failed ({Kind}, {Status})", ex.Kind, (int?)ex.StatusCode);
            return new PrusaConnectLocalCameraSnapshotResult(ex.Kind switch
            {
                _ when ex.StatusCode == HttpStatusCode.UnprocessableEntity => PrusaConnectLocalCameraSnapshotStatus.Unsupported,
                PrusaConnectLocalFailureKind.Auth => PrusaConnectLocalCameraSnapshotStatus.Unauthorized,
                PrusaConnectLocalFailureKind.NotFound => PrusaConnectLocalCameraSnapshotStatus.NotFound,
                PrusaConnectLocalFailureKind.Unreachable => PrusaConnectLocalCameraSnapshotStatus.Unreachable,
                _ => PrusaConnectLocalCameraSnapshotStatus.Failed,
            });
        }
        catch (InvalidDataException)
        {
            _logger.LogDebug("Prusa Connect Local camera snapshot was not a valid JPEG image");
            return new PrusaConnectLocalCameraSnapshotResult(PrusaConnectLocalCameraSnapshotStatus.Failed);
        }
    }

    private async Task<PrusaConnectLocalCameraSnapshotResult> FetchSnapshotCoreAsync(Uri uri, string? bearer, CancellationToken ct)
    {
        using HttpResponseMessage response = await _api.SendGetAsync(
            uri, bearer, "image/jpeg", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return new PrusaConnectLocalCameraSnapshotResult(PrusaConnectLocalCameraSnapshotStatus.NoFrameYet);
        }

        await PrusaConnectLocalApi.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidDataException("Prusa Connect Local returned an unexpected snapshot status.");
        }

        string? contentType = response.Content.Headers.ContentType?.MediaType?.Trim().ToLowerInvariant();
        if (contentType != "image/jpeg")
        {
            throw new InvalidDataException("Prusa Connect Local returned an unsupported snapshot content type.");
        }

        byte[] content = await PrusaConnectLocalApi.ReadBoundedAsync(response.Content, MaxSnapshotBytes, ct).ConfigureAwait(false);
        if (!HasImageSignature(content, contentType))
        {
            throw new InvalidDataException("Prusa Connect Local snapshot content is not a JPEG image.");
        }

        return new PrusaConnectLocalCameraSnapshotResult(PrusaConnectLocalCameraSnapshotStatus.Image, content);
    }

    private static PrusaConnectLocalCameraListStatus ToListStatus(PrusaConnectLocalFailureKind kind) => kind switch
    {
        PrusaConnectLocalFailureKind.NotFound => PrusaConnectLocalCameraListStatus.ModuleUnavailable,
        PrusaConnectLocalFailureKind.Auth => PrusaConnectLocalCameraListStatus.Unauthorized,
        PrusaConnectLocalFailureKind.Unreachable => PrusaConnectLocalCameraListStatus.Unreachable,
        _ => PrusaConnectLocalCameraListStatus.Failed,
    };

    private static PrusaConnectLocalCameraSnapshotStatus ToSnapshotStatus(PrusaConnectLocalCameraListStatus status) => status switch
    {
        PrusaConnectLocalCameraListStatus.ModuleUnavailable => PrusaConnectLocalCameraSnapshotStatus.ModuleUnavailable,
        PrusaConnectLocalCameraListStatus.Unauthorized => PrusaConnectLocalCameraSnapshotStatus.Unauthorized,
        PrusaConnectLocalCameraListStatus.Unreachable => PrusaConnectLocalCameraSnapshotStatus.Unreachable,
        _ => PrusaConnectLocalCameraSnapshotStatus.Failed,
    };
}
