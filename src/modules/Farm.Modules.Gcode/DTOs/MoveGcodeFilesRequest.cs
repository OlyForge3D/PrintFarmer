using System.Text.Json.Serialization;

namespace Farm.Modules.Gcode.DTOs;

// ---------------- Additional DTOs for move & settings ----------------
public record MoveGcodeFilesRequest(
    [property: JsonPropertyName("modelIds")] List<string> ModelIds,
    [property: JsonPropertyName("targetDirectoryId")] string TargetDirectoryId);
