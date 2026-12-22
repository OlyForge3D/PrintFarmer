namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Basic printer status information.
/// </summary>
public record PrinterStatus(bool IsOnline, string? State);

/// <summary>
/// Current print job information.
/// </summary>
public record PrinterJob(
    string? PrintState,
    double? Progress,
    string? JobName,
    string? ThumbnailUrl,
    double? PrintDurationSeconds = null,
    string? ThumbnailCacheIdentity = null,
    int? CurrentLayer = null,
    int? TotalLayers = null)
{
    /// <summary>
    /// Wall-clock seconds since the active job started, including pauses; see
    /// <see cref="Farm.Infrastructure.PrinterStatusDto.ActiveJobElapsedSeconds"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double? ActiveJobElapsedSeconds { get; init; }
}

/// <summary>
/// Temperature reading for a single extruder (Tn index).
/// </summary>
public record ExtruderTemperature(double Current, double Target);

/// <summary>
/// Composite printer status combining state, job progress, position, and temperatures.
/// </summary>
#pragma warning disable CA1056 // URI-like properties should not be strings
public record PrinterCompositeStatus(
    bool IsOnline,
    string? State,
    double? Progress,
    string? JobName,
    string? ThumbnailUrl,
    string? CameraStreamUrl,
    string? CameraSnapshotUrl,
    double? X = null,
    double? Y = null,
    double? Z = null,
    double? HotendTemp = null,
    double? BedTemp = null,
    double? HotendTarget = null,
    double? BedTarget = null,
    IReadOnlyDictionary<int, ExtruderTemperature>? ExtruderTemperatures = null,
    int? DetectedExtruderCount = null,
    double? PrintTimeLeftSeconds = null,
    string? HomedAxes = null,
    DateTime? HomedAxesObservedAtUtc = null,
    string? ThumbnailCacheIdentity = null,
    int? CurrentLayer = null,
    int? TotalLayers = null,
    double? FanSpeedPercent = null,
    double? LiveZOffsetMm = null,
    string? ActiveExtruderId = null,
    double? SpeedFactorPercent = null,
    double? FlowFactorPercent = null)
{
    /// <summary>Explicit backend print activity, never a system-readiness fallback.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RawActivityState { get; init; }

    /// <summary>
    /// Wall-clock seconds since the active job started, including pauses; see
    /// <see cref="Farm.Infrastructure.PrinterStatusDto.ActiveJobElapsedSeconds"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double? ActiveJobElapsedSeconds { get; init; }

    /// <summary>
    /// The active job's file name on printer storage, when the backend reports a display name
    /// that differs from it. Queue reconciliation matches dispatch identity against this.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? JobFileName { get; init; }

    /// <summary>
    /// Backend-reported sensor entries, or null when not reported. Adapters must merge
    /// partial reports before assigning a complete snapshot to cached status or hub updates.
    /// </summary>
    public IReadOnlyList<PrinterSensorDto>? Sensors { get; init; }
}
#pragma warning restore CA1056 // URI-like properties should not be strings
