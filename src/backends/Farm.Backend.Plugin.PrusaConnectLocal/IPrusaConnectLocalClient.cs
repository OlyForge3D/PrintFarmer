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

/// <summary>The delivery outcome of one lifecycle command submission.</summary>
/// <param name="Outcome">Accepted, Rejected (proven not sent or refused by the printer) or Unknown (never replay).</param>
/// <param name="CommandId">The server's command id, used to read physical completion; null when not issued.</param>
/// <param name="Pending">Whether the printer reported it is still carrying the command out.</param>
public sealed record PrusaConnectLocalCommandSubmission(BackendControlOutcome Outcome, string? CommandId, bool Pending);

/// <summary>Physical completion of an accepted command, read from its durable server record.</summary>
public enum PrusaConnectLocalCommandCompletion
{
    /// <summary>The command is still running.</summary>
    Open,

    /// <summary>The printer completed the command.</summary>
    Succeeded,

    /// <summary>The command failed, was refused or was unauthorized.</summary>
    Failed,

    /// <summary>The result is unknown (timed out, abandoned, server restarted, unrecognized or unreadable).</summary>
    Unknown,
}

/// <summary>The devices enumerated from a server, with the listing's known coverage.</summary>
/// <param name="Devices">The printer devices read.</param>
/// <param name="Completeness">Whether every device on the server was read, or why that is not known.</param>
public sealed record PrusaConnectLocalDeviceList(
    IReadOnlyList<PrusaConnectLocalDeviceSummary> Devices,
    Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalListingCompleteness Completeness);

/// <summary>
/// Client for printers exposed through a Prusa Connect Local server.
/// </summary>
/// <remarks>
/// Reads are GET-only. The writes are the pause, resume and stop lifecycle verbs, the printer-control
/// verbs of <see cref="PrusaConnectLocalControlVerb"/> (home, relative XY/Z moves, extrusion, nozzle and
/// bed targets, speed and flow, and the chamber target through <see cref="ISupportsSensorControl"/>) and dispatch (<see cref="ISupportsUploadAndPrint"/>: an upload to
/// printer storage then one start command), each submitted once with no retry. Each printer control is
/// advertised only when the device record lists its verb (<see cref="ISupportsControlCapabilityDiscovery"/>).
/// It implements no standalone upload, G-code, absolute-move, emergency-stop or delete capability.
/// Camera access is limited to listing the device's associated cameras and reading their snapshots.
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
    ISupportsControlCapabilityDiscovery,
    ISupportsControlOutcomes,
    ISupportsMovement,
    ISupportsTemperatureControl,
    ISupportsExtrusionControl,
    ISupportsRuntimeFactorControl,
    ISupportsSensorControl,
    ISupportsPrinterCameraProfile,
    ISupportsTriggeredCameraSnapshot,
    ISupportsUploadAndPrint,
    IDisposable
{
    /// <summary>Submits one printer-control command exactly once and reports its typed delivery outcome.</summary>
    /// <param name="baseUrl">The device URL.</param>
    /// <param name="verb">The control verb.</param>
    /// <param name="args">The verb's arguments as invariant text; null when it takes none.</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The submission outcome; transport failures are Unknown, never retried.</returns>
    Task<PrusaConnectLocalCommandSubmission> SendControlCommandAsync(
        string baseUrl,
        PrusaConnectLocalControlVerb verb,
        IReadOnlyDictionary<string, string>? args,
        PrinterCredential? credential = null,
        CancellationToken ct = default);

    /// <summary>Submits one lifecycle command exactly once and reports its typed delivery outcome.</summary>
    /// <param name="baseUrl">The device URL.</param>
    /// <param name="verb">The lifecycle verb.</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The submission outcome; transport failures are Unknown, never retried.</returns>
    Task<PrusaConnectLocalCommandSubmission> SendLifecycleCommandAsync(
        string baseUrl,
        PrusaConnectLocalLifecycleVerb verb,
        PrinterCredential? credential = null,
        CancellationToken ct = default);

    /// <summary>Reads the physical completion of a submitted command once (no polling).</summary>
    /// <param name="baseUrl">The device URL (its server origin is used).</param>
    /// <param name="commandId">The command id returned on submission.</param>
    /// <param name="credential">Optional credential; the API key is sent as a bearer token.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The completion; Unknown when the record cannot be read.</returns>
    Task<PrusaConnectLocalCommandCompletion> GetCommandCompletionAsync(
        string baseUrl,
        string commandId,
        PrinterCredential? credential = null,
        CancellationToken ct = default);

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
