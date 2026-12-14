using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Farm.Infrastructure.Annotations;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure;

/// <summary>
/// Complete printer DTO combining static config with live real-time status from SignalR.
/// </summary>
public record CompletePrinterDto(

    // Static configuration from database
    Guid Id,
    string Name,
    string? Notes,
    Guid? ManufacturerId,
    string? ManufacturerName,
    Guid? ModelId,
    string? ModelName,
    MotionType? MotionType,
    PrinterBackend Backend,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    string? ApiKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    string? OriginalServerUrl,
    int BackendPort,
    int? FrontendPort,
    bool InMaintenance,
    bool IsEnabled,

    // Live status from SignalR cache (merged at API response time)
    bool IsOnline,
    string? State,
    double? Progress,
    string? JobName,
    string? FileName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    string? ThumbnailUrl,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    string? CameraStreamUrl,
    double? X,
    double? Y,
    double? Z,
    double? HotendTemp,
    double? BedTemp,
    double? HotendTarget,
    double? BedTarget,
    string? HomedAxes,
    PrinterSpoolInfoDto? SpoolInfo,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    string? BackendUrl = null,
    string? FrontendUrl = null,
    LocationSummaryDto? Location = null,
    bool ObicoEnabled = false,
    bool HasCatalogUpdate = false,
    DateTime? EstimatedCompletionTimeUtc = null,
    Guid? BedTypeId = null,
    string? BedTypeName = null,
    string? BedTypeColor = null,
    bool UseModelDispatchDefaults = true,

    // Concurrency token for list consumers to guard mutations.
    string? RowVersion = null,
    string? CurrentJobThumbnailUrl = null,
    int? CurrentLayer = null,
    int? TotalLayers = null,
    double? FanSpeedPercent = null,
    double? LiveZOffsetMm = null,

    // Presentation-only: show the filament box external spool slot.
    bool ShowExternalSpool = false,
    string? ActiveExtruderId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? SpeedFactorPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? FlowFactorPercent = null,
    bool PrintGuardEnabled = false,
    string? IpAddress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? LastDisconnectedUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? HotendObservedAtUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? BedObservedAtUtc = null);
