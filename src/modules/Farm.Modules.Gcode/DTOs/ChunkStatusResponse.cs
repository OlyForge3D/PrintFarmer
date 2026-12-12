using System.Text.Json.Serialization;

namespace Farm.Modules.Gcode.DTOs;

public sealed record ChunkStatusResponse(
    [property: JsonPropertyName("uploadId")] string UploadId,
    [property: JsonPropertyName("finalFileName")] string FinalFileName,
    [property: JsonPropertyName("uploadedBytes")] long UploadedBytes,
    [property: JsonPropertyName("totalSize")] long TotalSize,
    [property: JsonPropertyName("completed")] bool Completed,
    [property: JsonPropertyName("finalHash")] string? FinalHash = null,
    [property: JsonPropertyName("paused")] bool Paused = false,
    [property: JsonPropertyName("thumbnailPath")] string? ThumbnailPath = null,
    [property: JsonPropertyName("gcodeFileId")] Guid? GcodeFileId = null);
