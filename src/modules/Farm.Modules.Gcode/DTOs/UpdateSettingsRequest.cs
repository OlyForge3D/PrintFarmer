using System.Text.Json.Serialization;

namespace Farm.Modules.Gcode.DTOs;

public sealed record UpdateSettingsRequest(
    [property: JsonPropertyName("allowedExtensions")] IReadOnlyCollection<string> AllowedExtensions);
