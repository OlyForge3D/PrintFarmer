#pragma warning disable S1006, CS1998, S1939 // Default parameters, async methods, and explicit interface inheritance are intentional

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Farm.Infrastructure;

namespace Farm.Backend.Plugin.PrusaLink;

public record PrusaCompositeStatus(
    bool IsOnline,
    string? State,
    double? Progress,
    string? JobName,
    [property: SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "Transport model for JSON/UI; keep string and provide Uri accessors in shared DTOs")] string? ThumbnailUrl,
    [property: SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "Transport model for JSON/UI; keep string and provide Uri accessors in shared DTOs")] string? CameraStreamUrl,
    [property: SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "Transport model for JSON/UI; keep string and provide Uri accessors in shared DTOs")] string? CameraSnapshotUrl,
    double? HotendTemp = null,
    double? BedTemp = null,
    double? HotendTarget = null,
    double? BedTarget = null,
    double? AxisX = null,
    double? AxisY = null,
    double? AxisZ = null,
    int? TimeRemainingSeconds = null,
    int? SpeedMultiplier = null,
    string? ThumbnailCacheIdentity = null)
{
    /// <summary>
    /// Complete backend-neutral sensor snapshot mapped from the status response, or null when
    /// no status was read (the printer is unreachable).
    /// </summary>
    public IReadOnlyList<PrinterSensorDto>? Sensors { get; init; }

    /// <summary>True only when this observation's <c>/api/v1/job</c> read returned HTTP 204.</summary>
    public bool NoCurrentJobConfirmed { get; init; }

    /// <summary>
    /// Positive <c>/api/v1/job</c> <c>id</c> read in this observation, or null when no job was
    /// reported. The id identifies one print run, so a retry of the same file gets a new id.
    /// </summary>
    public int? JobId { get; init; }

    /// <summary>Run identity for <see cref="PrinterStatusDto.ActiveJobRunId"/>; null while offline.</summary>
    public string? JobRunId => IsOnline && JobId is int id ? id.ToString(CultureInfo.InvariantCulture) : null;
}

#pragma warning restore CS1066
