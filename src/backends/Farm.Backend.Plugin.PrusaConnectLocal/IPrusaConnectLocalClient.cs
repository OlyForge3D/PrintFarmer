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

/// <summary>
/// Read-only client for printers exposed through a Prusa Connect Local server.
/// </summary>
/// <remarks>
/// Deliberately implements no upload, start, control, G-code, temperature, movement or delete
/// capability. All control capabilities are reported as unsupported.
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
    IDisposable
{
    /// <summary>
    /// Enumerates devices on a Prusa Connect Local server (bounded offset pagination).
    /// </summary>
    /// <param name="serverUrl">The server origin (any path is ignored).</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The printer devices reported by the server.</returns>
    Task<IReadOnlyList<PrusaConnectLocalDeviceSummary>> ListDevicesAsync(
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
}
