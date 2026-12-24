using System.Text.Json.Serialization;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;

namespace Farm.Infrastructure;

// Live status info for a specific printer
/// <summary>
/// Lightweight real-time status snapshot for SignalR / polling scenarios.
/// </summary>
public record PrinterStatusDto(
    Guid Id,
    bool IsOnline,
    string? State,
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
    PrinterSpoolInfoDto? SpoolInfo = null,
    MmuStatusDto? MmuStatus = null,
    IReadOnlyDictionary<int, ExtruderTemperature>? ExtruderTemperatures = null,
    int? DetectedExtruderCount = null,
    double? PrintTimeLeftSeconds = null,
    int? SpeedMultiplier = null,
    string? HomedAxes = null,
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
    /// <summary>Unnormalized backend activity evidence for metadata-scan gating.</summary>
    [JsonIgnore]
    public string? RawActivityState { get; init; }

    [JsonIgnore]
    internal PollEvidence? PollSource { get; private init; }

    internal sealed record PollEvidence(ControlPrinterSnapshot Printer, long StartRevision, DateTime? StartedAtUtc);

    /// <summary>Keep terminal attribution separate from the freshness of a live retry poll.</summary>
    public PrinterStatusDto WithPollSource(Printer printer, long startRevision, DateTime? retryStartedAtUtc) =>
        this with
        {
            PollSource = new PollEvidence(ControlPrinterSnapshot.FromPrinter(printer), startRevision, retryStartedAtUtc ?? ObservationStartedAtUtc),
        };

    /// <summary>Cached idle or STOPPED cannot prove completion of this dispatch attempt.</summary>
    [JsonIgnore]
    public Guid? UncommittedStopAttemptId { get; init; }

    /// <summary>Offline STOPPED makes subsequent idle ambiguous only for work claimed before the poll.</summary>
    [JsonIgnore]
    public DateTime? OfflineStopObservedAtUtc { get; init; }

    /// <summary>Producer evidence captured before a live backend observation, never on cache replay.</summary>
    [JsonIgnore]
    public DateTime? ObservationStartedAtUtc { get; init; }

    /// <summary>
    /// Optional live source for interactive homing evidence on SignalR replay only.
    /// This does not populate <see cref="HomedAxes"/> or verified-safety telemetry in the cache.
    /// Record equality includes this delegate, so do not compare whole statuses to detect changes.
    /// </summary>
    [JsonIgnore]
    private Func<string?>? ReadReplayHomedAxes { get; init; }

    /// <summary>Attaches a reader for interactive homing evidence used only for client replay.</summary>
    public PrinterStatusDto WithReplayHomedAxes(Func<string?> read) => this with { ReadReplayHomedAxes = read };

    /// <summary>Projects client-only evidence without changing the cached observation.</summary>
    public PrinterStatusDto ForClientReplay() => ReadReplayHomedAxes is { } read
        ? this with { HomedAxes = (IsOnline ? read() : null) ?? string.Empty, ReadReplayHomedAxes = null }
        : this;

    /// <summary>
    /// Wall-clock seconds the active job had been running when the backend reported it, including
    /// pauses and pre-print heating, measured as of <see cref="ObservationStartedAtUtc"/> or later.
    /// Adapters populate this only from a backend metric verified to have those semantics; a metric
    /// that excludes pause time would make an older job look newer and must leave this null.
    /// Queue reconciliation uses it to prove an active same-name job started after a dispatch claim.
    /// </summary>
    [JsonIgnore]
    public double? ActiveJobElapsedSeconds { get; init; }

    /// <summary>
    /// True only when a live provider read in this same observation explicitly reported that no
    /// job is current (PrusaLink: <c>/api/v1/job</c> returned HTTP 204). Never set from cache.
    /// Queue reconciliation uses it as one sample of an idle-absence window when the firmware
    /// has no history endpoint.
    /// </summary>
    [JsonIgnore]
    public bool ProviderConfirmedNoCurrentJob { get; init; }

    /// <summary>
    /// Backend identity of the print run reported in this live observation (PrusaLink:
    /// <c>/api/v1/job</c> <c>id</c>), or null when the backend reports none. A retry of the same
    /// file gets a new id, so the status cache attributes activity and stop evidence by run
    /// rather than by file name. Opaque and comparable only within one printer; reusable as a
    /// history occurrence identity (#4186). Producers set it only from a live backend read.
    /// </summary>
    [JsonIgnore]
    public string? ActiveJobRunId { get; init; }

    /// <summary>
    /// Backend-neutral sensors and fans (issue #3406), bounded and deduplicated by
    /// <see cref="PrinterSensorNormalizer"/> on assignment. Empty for backends without sensor telemetry.
    /// </summary>
    public IReadOnlyList<PrinterSensorDto> Sensors
    {
        get => _sensors ?? PrinterSensorList.Empty;
        init => _sensors = PrinterSensorNormalizer.ToList(value);
    }

    private readonly PrinterSensorList? _sensors;

    /// <summary>
    /// Whether <see cref="Sensors"/> was assigned. An assigned list (even empty) is the printer's
    /// complete sensor snapshot; an unassigned list means the producer did not report sensors.
    /// </summary>
    [JsonIgnore]
    public bool SensorsReported => _sensors is not null;

    /// <summary>
    /// Relative authenticated proxy URL for the active job thumbnail.
    /// </summary>
    public string? CurrentJobThumbnailUrl =>
        PrinterThumbnailUrl.Create(Id, State, JobName, ThumbnailUrl, ThumbnailCacheIdentity);

    /// <summary>
    /// Returns a copy with FileName derived from JobName (path stripped) and JobName preserved as-is.
    /// </summary>
    public PrinterStatusDto WithNormalizedFileName() =>
        string.IsNullOrEmpty(JobName)
            ? (FileName != null ? this with { FileName = null } : this)
            : this with { FileName = Path.GetFileName(JobName) };

    /// <summary>
    /// Extract just the file name from a job name path (e.g. ".cache/file.gcode" → "file.gcode").
    /// </summary>
    public static string? ExtractFileName(string? jobName) =>
        string.IsNullOrEmpty(jobName) ? null : Path.GetFileName(jobName);
}
