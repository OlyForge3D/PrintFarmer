using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Farm.Infrastructure.Annotations;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure;

// Real-time update payload for SignalR
/// <summary>
/// SignalR broadcast payload representing a delta style update for a printer.
/// </summary>
public record PrinterStatusUpdate(
    Guid Id,
    bool IsOnline,
    string? State,
    double? Progress,
    string? JobName,
    [property: JsonIgnore] string? ThumbnailUrl,
    [property: JsonIgnore] string? CameraStreamUrl,
    double? X,
    double? Y,
    double? Z,
    double? HotendTemp,
    double? BedTemp,
    double? HotendTarget,
    double? BedTarget,
    string? HomedAxes,
    PrinterSpoolInfoDto? SpoolInfo,
    MmuStatusDto? MmuStatus = null,
    string? FileName = null,
    PrinterSafetyTelemetryDto? SafetyTelemetry = null,
    [property: JsonIgnore] string? ThumbnailCacheIdentity = null,
    int? CurrentLayer = null,
    int? TotalLayers = null,
    double? FanSpeedPercent = null,
    double? LiveZOffsetMm = null,
    string? ActiveExtruderId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? SpeedFactorPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? FlowFactorPercent = null,
    DateTime? LastDisconnectedUtc = null,
    DateTime? HotendObservedAtUtc = null,
    DateTime? BedObservedAtUtc = null)
{
    /// <summary>
    /// Marks a backend status frame. Cached DTOs (including sensor-change broadcasts) do not set it.
    /// Neither the marker nor the event identifies which heaters were measured.
    /// </summary>
    public bool IsBackendUpdate { get; } = true;

    /// <summary>
    /// Backend-neutral sensors and fans (issue #3406), bounded and deduplicated by
    /// <see cref="Services.Printers.PrinterSensorNormalizer"/> on assignment. A backend that
    /// reports sensors assigns its complete current snapshot on every update, never a delta.
    /// </summary>
    public IReadOnlyList<PrinterSensorDto> Sensors
    {
        get => _sensors ?? PrinterSensorList.Empty;
        init => _sensors = Services.Printers.PrinterSensorNormalizer.ToList(value);
    }

    private readonly PrinterSensorList? _sensors;

    /// <summary>Whether <see cref="Sensors"/> was assigned; see <see cref="PrinterStatusDto.SensorsReported"/>.</summary>
    [JsonIgnore]
    public bool SensorsReported => _sensors is not null;

    /// <summary>
    /// Relative authenticated proxy URL for the active job thumbnail.
    /// </summary>
    public string? CurrentJobThumbnailUrl =>
        PrinterThumbnailUrl.Create(Id, State, JobName, ThumbnailUrl, ThumbnailCacheIdentity);

    /// <summary>
    /// Creates the cache snapshot corresponding to this broadcast, preserving all shared fields.
    /// </summary>
    public PrinterStatusDto ToStatusDto(string? cameraSnapshotUrl = null, double? printTimeLeftSeconds = null)
    {
        PrinterStatusDto status = new(
            Id: Id,
            IsOnline: IsOnline,
            State: State,
            Progress: Progress,
            JobName: JobName,
            FileName: FileName,
            ThumbnailUrl: ThumbnailUrl,
            CameraStreamUrl: CameraStreamUrl,
            CameraSnapshotUrl: cameraSnapshotUrl,
            X: X,
            Y: Y,
            Z: Z,
            HotendTemp: HotendTemp,
            BedTemp: BedTemp,
            HotendTarget: HotendTarget,
            BedTarget: BedTarget,
            SpoolInfo: SpoolInfo,
            MmuStatus: MmuStatus,
            PrintTimeLeftSeconds: printTimeLeftSeconds,
            HomedAxes: HomedAxes,
            SafetyTelemetry: SafetyTelemetry,
            ThumbnailCacheIdentity: ThumbnailCacheIdentity,
            CurrentLayer: CurrentLayer,
            TotalLayers: TotalLayers,
            FanSpeedPercent: FanSpeedPercent,
            LiveZOffsetMm: LiveZOffsetMm,
            ActiveExtruderId: ActiveExtruderId,
            SpeedFactorPercent: SpeedFactorPercent,
            FlowFactorPercent: FlowFactorPercent,
            LastDisconnectedUtc: LastDisconnectedUtc,
            HotendObservedAtUtc: HotendObservedAtUtc,
            BedObservedAtUtc: BedObservedAtUtc);
        return SensorsReported ? status with { Sensors = Sensors } : status;
    }
}
