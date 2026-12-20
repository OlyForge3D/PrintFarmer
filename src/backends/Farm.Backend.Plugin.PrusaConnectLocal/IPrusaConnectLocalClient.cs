using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>A device enumerated from a Prusa Connect Local server, for mapping to a printer.</summary>
/// <param name="DeviceId">The device UUID.</param>
/// <param name="DeviceUrl">The canonical device URL to store as the printer server URL.</param>
/// <param name="Name">The device name.</param>
/// <param name="Model">The printer model.</param>
/// <param name="Serial">The printer serial number, used to detect printers already managed elsewhere.</param>
/// <param name="Firmware">The firmware version.</param>
/// <param name="Connected">Whether the server currently reports the device as connected.</param>
public sealed record PrusaConnectLocalDeviceSummary(
    Guid DeviceId,
    string DeviceUrl,
    string? Name,
    string? Model,
    string? Serial,
    string? Firmware,
    bool Connected);

/// <summary>The devices enumerated from a server, with the listing's known coverage.</summary>
/// <param name="Devices">The printer devices read.</param>
/// <param name="Completeness">Whether every device on the server was read, or why that is not known.</param>
public sealed record PrusaConnectLocalDeviceList(
    IReadOnlyList<PrusaConnectLocalDeviceSummary> Devices,
    Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalListingCompleteness Completeness);

/// <summary>
/// Read-only client for printers exposed through a Prusa Connect Local server.
/// </summary>
/// <remarks>
/// Deliberately implements no upload, start, control, G-code, temperature, movement or delete
/// capability. All control capabilities are reported as unsupported. Camera access is limited to
/// listing the device's associated cameras and reading their snapshots; there is no live view.
/// </remarks>
public interface IPrusaConnectLocalClient :
    IBackendClient,
    ISupportsStatus,
    ISupportsCompositeStatus,
    ISupportsPrinterInformation,
    ISupportsJobControl,
    ISupportsHistory,
    ISupportsHistoryThumbnail,
    ISupportsCurrentJobThumbnail,
    ISupportsFileList,
    ISupportsConnectionTest,
    ISupportsPrinterControlCapabilities,
    ISupportsPrinterCameraProfile,
    ISupportsTriggeredCameraSnapshot,
    IDisposable
{
    /// <summary>
    /// Enumerates devices on a Prusa Connect Local server (bounded offset pagination).
    /// </summary>
    /// <param name="serverUrl">The server origin (any path is ignored).</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The printer devices reported by the server, and whether the listing is known to be complete.
    /// A listing is complete only when every page reported the same total and it was reached
    /// without hitting the page cap or seeing a device twice.
    /// </returns>
    Task<PrusaConnectLocalDeviceList> ListDevicesAsync(
        Uri serverUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default);

    /// <summary>
    /// Reads the composite status of the device with an optional credential.
    /// </summary>
    /// <param name="baseUrl">The device URL.</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The composite status; offline when the server or device is unavailable.</returns>
    Task<PrinterCompositeStatus> GetCompositeStatusAsync(
        string baseUrl,
        PrinterCredential? credential,
        CancellationToken ct);

    /// <summary>
    /// Lists the cameras the server associates with the device and exposes to the credential.
    /// </summary>
    /// <param name="baseUrl">The device URL.</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The cameras, or a non-available status when the camera API is missing, the credential is
    /// rejected or the server fails. An empty available list also covers a credential without
    /// read access to the device, which the server does not distinguish.
    /// </returns>
    Task<PrusaConnectLocalCameraListResult> ListCamerasAsync(
        string baseUrl,
        PrinterCredential? credential,
        CancellationToken ct = default);

    /// <summary>
    /// Reads a JPEG snapshot from a named camera associated with the device.
    /// </summary>
    /// <param name="baseUrl">The device URL.</param>
    /// <param name="cameraName">The camera name, as returned by <see cref="ListCamerasAsync"/>.</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The snapshot outcome; the image is present only for a validated JPEG.</returns>
    Task<PrusaConnectLocalCameraSnapshotResult> GetCameraSnapshotAsync(
        string baseUrl,
        string cameraName,
        PrinterCredential? credential,
        CancellationToken ct = default);
}
