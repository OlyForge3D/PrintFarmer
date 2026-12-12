using System.Text.Json.Serialization;

namespace Farm.Modules.Gcode.DTOs;

/// <summary>Failure detail for an individual file during multi-upload.</summary>
public record MultiUploadFailure(
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("error")] string Error);
