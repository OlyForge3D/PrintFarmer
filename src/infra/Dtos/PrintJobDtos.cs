using System.Text.Json.Serialization;

namespace Farm.Infrastructure;
#pragma warning disable SA1649 // File name should match first type name
#pragma warning disable SA1402 // File may only contain a single type

/// <summary>
/// Lifecycle status of a print job.
/// </summary>
// Custom permissive converter so tests / workers can deserialize numeric or string forms ("Queued", 0, "0").
[JsonConverter(typeof(Json.PrintJobStatusJsonConverter))]
public enum PrintJobStatus
{
    Queued = 0,
    Assigned = 1,
    Starting = 2,
    Printing = 3,
    Paused = 4,
    Completed = 5,
    Failed = 6,
    Cancelled = 7
}

/// <summary>
/// Priority levels influencing scheduling order.
/// </summary>
public enum PrintJobPriority
{
    Low = 0,
    Normal = 1,
    High = 2,
    Urgent = 3
}

/// <summary>
/// Represents a print job (active or historical) with scheduling and tracking data.
/// </summary>
public record PrintJobDto(
    Guid Id,
    string Name,
    int Priority,
    PrintJobStatus Status,
    DateTime QueuedAt,
    DateTime? StartedAt = null,
    DateTime? CompletedAt = null,
    string? ErrorMessage = null,
    Guid GcodeFileId = default,
    string GcodeFileName = "",
    Guid? AssignedPrinterId = null,
    string? AssignedPrinterName = null,
    double? HotendTemperature = null,
    double? BedTemperature = null,
    int? SpoolId = null,
    double? ProgressPercentage = null,
    string? CurrentState = null,
    string[]? RequiredCapabilities = null,
    bool AutoAssign = true,
    Guid[]? PreferredPrinterIds = null,
    Guid[]? ExcludedPrinterIds = null,
    int? PlateIndex = null,
    string? PlateName = null,
    IReadOnlyList<PrintJobToolRequirementDto>? ToolRequirements = null);

/// <summary>
/// Request payload for creating and queueing a new print job.
/// </summary>
public class CreatePrintJobDto
{
    public string Name { get; set; } = string.Empty;

    public int Priority { get; set; }

    public Guid GcodeFileId { get; set; }

    public double? HotendTemperature { get; set; }

    public double? BedTemperature { get; set; }

    public int? SpoolId { get; set; }

    public string[]? RequiredCapabilities { get; set; }

    public bool AutoAssign { get; set; } = true;

    public Guid[]? PreferredPrinterIds { get; set; }

    public Guid[]? ExcludedPrinterIds { get; set; }
}

/// <summary>
/// Update payload for adjusting job metadata or scheduling parameters.
/// </summary>
public record UpdatePrintJobDto(
    string Name,
    int Priority,
    double? HotendTemperature = null,
    double? BedTemperature = null,
    int? SpoolId = null,
    string[]? RequiredCapabilities = null,
    bool AutoAssign = true,
    Guid[]? PreferredPrinterIds = null,
    Guid[]? ExcludedPrinterIds = null);

/// <summary>
/// DTO for reporting print job status and all available properties.
/// Used by both API controllers and infrastructure services.
/// </summary>
public class PrintJobStatusDto
{
    public string? State { get; set; }

    public double? Progress { get; set; }

    public string? JobName { get; set; }

    [JsonIgnore]
    public string? ThumbnailUrl { get; set; }

    [JsonIgnore]
    public string? ThumbnailCacheIdentity { get; set; }

    public string? CurrentJobThumbnailUrl { get; set; }

    public string? Error { get; set; }
}

/// <summary>
/// A point on the build plate, in printer millimetres.
/// </summary>
public record PrintJobPointDto(double X, double Y);

/// <summary>
/// Represents one object from the active print's object-exclusion metadata.
/// </summary>
/// <param name="Name">Object name exactly as reported by the printer.</param>
/// <param name="IsExcluded">Whether the printer has already skipped the object.</param>
/// <param name="IsCurrent">Whether the printer is printing the object right now.</param>
/// <param name="Center">Object centre on the plate, when the printer reports it.</param>
/// <param name="Polygon">Object outline (3+ points) on the plate, when the printer reports it.</param>
public record PrintJobObjectDto(
    string Name,
    bool IsExcluded = false,
    bool IsCurrent = false,
    PrintJobPointDto? Center = null,
    IReadOnlyList<PrintJobPointDto>? Polygon = null);

/// <summary>
/// Where the plate outline in <see cref="PrintJobPlateAreaDto"/> comes from.
/// </summary>
public enum PrintJobPlateAreaSource
{
    /// <summary>The printer's configured printable-area polygon.</summary>
    PrintableArea,

    /// <summary>The printer's configured build volume and bed origin.</summary>
    BuildVolume,
}

/// <summary>
/// The printable plate outline used to place objects, in printer millimetres.
/// </summary>
public record PrintJobPlateAreaDto(
    PrintJobPlateAreaSource Source,
    IReadOnlyList<PrintJobPointDto> Polygon);

/// <summary>
/// Current print job object-exclusion state for a printer.
/// </summary>
/// <param name="PrinterId">Printer identifier.</param>
/// <param name="JobName">Active job file name, when known.</param>
/// <param name="Objects">Objects in printer report order.</param>
/// <param name="PrintableArea">Trusted plate outline, or null when the map must be fitted to the objects.</param>
/// <param name="JobStartTime">Printer-reported start time identifying this run, when available.</param>
/// <param name="RunId">Active PrintFarmer dispatch identity, when managed by the queue.</param>
public record PrintJobObjectListDto(
    Guid PrinterId,
    string? JobName,
    IReadOnlyList<PrintJobObjectDto> Objects,
    PrintJobPlateAreaDto? PrintableArea = null,
    double? JobStartTime = null,
    Guid? RunId = null);

/// <summary>
/// SignalR <c>printobjectsupdated</c> payload: the live object-exclusion state of the active print.
/// </summary>
/// <param name="PrinterId">Printer identifier.</param>
/// <param name="JobName">Active job file name, when known.</param>
/// <param name="CurrentObject">Object the printer is printing now, or null between objects.</param>
/// <param name="ExcludedObjects">Objects the printer has skipped.</param>
/// <param name="JobStartTime">Printer-reported start time identifying this run, when available.</param>
/// <param name="RunId">Active PrintFarmer dispatch identity, when managed by the queue.</param>
public record PrintJobObjectsUpdate(
    Guid PrinterId,
    string? JobName,
    string? CurrentObject,
    IReadOnlyList<string> ExcludedObjects,
    double? JobStartTime = null,
    Guid? RunId = null);

/// <summary>
/// Request payload for excluding one object from the active print.
/// </summary>
public record ExcludePrintJobObjectRequest(string Name, string? JobName = null, Guid? RunId = null, double? JobStartTime = null);

/// <summary>A mismatched confirmation rejected before any printer command was sent.</summary>
public sealed record PrintJobRunChangedResult() : CommandResult(false, "The print changed. Nothing was skipped.");

#pragma warning restore SA1649 // File name should match first type name
#pragma warning restore SA1402 // File may only contain a single type
