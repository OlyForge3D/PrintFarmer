using System.Text.Json.Serialization;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure;

/// <summary>
/// Full printer representation including current status, coordinates, temperatures and optional spool information.
/// </summary>
/// <param name="Id">Printer identifier.</param>
/// <param name="Name">Friendly printer name assigned by the user.</param>
/// <param name="Notes">Optional free-form notes.</param>
/// <param name="IsOnline">Whether the backend is currently reachable.</param>
/// <param name="State">Backend reported state (e.g. printing, idle).</param>
/// <param name="ManufacturerName">Resolved manufacturer name if catalogued.</param>
/// <param name="ModelName">Resolved model name if catalogued.</param>
/// <param name="Progress">Active job progress percentage (0-100).</param>
/// <param name="JobName">Current job / file name if printing.</param>
/// <param name="FileName">Original filename of the G-code file being printed.</param>
/// <param name="ThumbnailUrl">URL to a job or printer thumbnail (if provided by backend).</param>
/// <param name="CameraStreamUrl">Live camera stream URL.</param>
/// <param name="CameraSnapshotUrl">Snapshot image URL.</param>
/// <param name="X">Current X coordinate (mm).</param>
/// <param name="Y">Current Y coordinate (mm).</param>
/// <param name="Z">Current Z coordinate (mm).</param>
/// <param name="HotendTemp">Current hotend temperature (°C).</param>
/// <param name="BedTemp">Current bed temperature (°C).</param>
/// <param name="HotendTarget">Target hotend temperature (°C) if heating.</param>
/// <param name="BedTarget">Target bed temperature (°C) if heating.</param>
/// <param name="Backend">Printer backend implementation.</param>
/// <param name="ApiKey">API key / token for the backend if required.</param>
/// <param name="Username">Username for HTTP Digest authentication (primarily for PrusaLink).</param>
/// <param name="Password">Password for HTTP Digest authentication (primarily for PrusaLink).</param>
/// <param name="OriginalServerUrl">Original user-entered URL prior to normalization.</param>
/// <param name="BackendPort">Backend port number.</param>
/// <param name="FrontendPort">Frontend port number.</param>
/// <param name="SpoolInfo">Active spool information (Moonraker + Spoolman integration).</param>
/// <param name="BackendUrl">Calculated backend URL with port (7125 for Moonraker, etc).</param>
/// <param name="FrontendUrl">Calculated frontend URL, sanitized for client navigation during serialization.</param>
/// <param name="Location">Location information (farm location assignment).</param>
/// <param name="ObicoEnabled">Whether Obico AI failure detection is enabled for the printer.</param>
/// <param name="PrintGuardEnabled">Whether PrintGuard failure detection is enabled for the printer.</param>
/// <param name="HasCatalogUpdate">True when at least one current catalog template value differs from the printer's stored value.</param>
/// <param name="UseModelDispatchDefaults">Whether this printer inherits dispatch settings from its model.</param>
/// <param name="CameraAccessMode">Client presentation mode for snapshot-only versus stream-capable cameras.</param>
/// <param name="CameraStreamFormat">Transport format for the stream URL, such as MJPEG, WebRTC, or RTSP.</param>
/// <param name="CameraSnapshotStrategy">Snapshot capture strategy required by the backend.</param>
/// <param name="RowVersion">Base-64 public ETag for atomic printer mutations.</param>
/// <param name="ConfigurationRevision">Logical safety-relevant printer configuration revision.</param>
/// <param name="CurrentJobThumbnailUrl">Relative authenticated proxy URL for the active job thumbnail.</param>
/// <param name="ThumbnailCacheIdentity">Internal provider job/file identity used only to rotate the cache token.</param>
/// <param name="CurrentLayer">Current layer reported by the backend, when available.</param>
/// <param name="TotalLayers">Total layers reported by the backend, when available.</param>
/// <param name="FanSpeedPercent">Part-fan output percentage reported by the backend, when available.</param>
/// <param name="LiveZOffsetMm">Live G-code Z offset in millimeters, when available.</param>
/// <param name="SpeedFactorPercent">Observed runtime speed override percentage, or null when unknown.</param>
/// <param name="FlowFactorPercent">Observed runtime extrusion override percentage, or null when unknown.</param>
/// <param name="ShowExternalSpool">Presentation-only preference to show the filament box external spool slot.</param>
/// <param name="ActiveExtruderId">Physical heater represented by primary hotend telemetry, when known.</param>
/// <param name="ApiKeyConfigured">Whether an API key is stored; set by printer mutation responses instead of the key itself, otherwise null and omitted.</param>
/// <param name="PasswordConfigured">Whether a password is stored; set by printer mutation responses instead of the password itself, otherwise null and omitted.</param>
public record PrinterDto(
    Guid Id,
    string Name,
    string? Notes,
    bool IsOnline,
    string? State,
    string? ManufacturerName = null,
    string? ModelName = null,
    double? Progress = null,
    string? JobName = null,
    string? FileName = null,
    [property: JsonIgnore] string? ThumbnailUrl = null,
    [property: JsonIgnore] string? CameraStreamUrl = null,
    [property: JsonIgnore] string? CameraSnapshotUrl = null,
    double? X = null,
    double? Y = null,
    double? Z = null,
    double? HotendTemp = null,
    double? BedTemp = null,
    double? HotendTarget = null,
    double? BedTarget = null,
    PrinterBackend Backend = PrinterBackend.Moonraker,
    [property: JsonIgnore] string? ApiKey = null,
    [property: JsonIgnore] string? Username = null,
    [property: JsonIgnore] string? Password = null,
    [property: JsonIgnore] string? OriginalServerUrl = null,
    [property: JsonIgnore] int BackendPort = 80,  // NOTE: Default 80 is for HTTP. Actual values: 7125 (Moonraker), 80 (PrusaLink/OctoPrint/SDCP). See PrinterBackendHelpers.GetDefaultPort()
    [property: JsonIgnore] int? FrontendPort = null,
    PrinterSpoolInfoDto? SpoolInfo = null,
    [property: JsonIgnore] string? BackendUrl = null,
    [property: JsonIgnore] string? FrontendUrl = null,
    LocationSummaryDto? Location = null,
    bool ObicoEnabled = false,
    bool HasCatalogUpdate = false,
    bool UseModelDispatchDefaults = true,
    CameraAccessMode CameraAccessMode = CameraAccessMode.Unknown,
    CameraStreamFormat CameraStreamFormat = CameraStreamFormat.Unknown,
    CameraSnapshotStrategy CameraSnapshotStrategy = CameraSnapshotStrategy.None,
    string? RowVersion = null,
    long ConfigurationRevision = 0,
    string? CurrentJobThumbnailUrl = null,
    [property: JsonIgnore] string? ThumbnailCacheIdentity = null,
    int? CurrentLayer = null,
    int? TotalLayers = null,
    double? FanSpeedPercent = null,
    double? LiveZOffsetMm = null,
    bool ShowExternalSpool = false,
    string? ActiveExtruderId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? SpeedFactorPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? FlowFactorPercent = null,
    bool PrintGuardEnabled = false,
    bool? ApiKeyConfigured = null,
    bool? PasswordConfigured = null)
{
    /// <summary>
    /// Credential-free native web URL, with query parameters and fragments removed.
    /// </summary>
    [JsonPropertyName("frontendUrl")]
    public string? ClientFrontendUrl => PrinterClientUrl.Create(FrontendUrl);
}
