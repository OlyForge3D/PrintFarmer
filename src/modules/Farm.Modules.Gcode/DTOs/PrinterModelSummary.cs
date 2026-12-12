using System.Text.Json.Serialization;

namespace Farm.Modules.Gcode.DTOs;

/// <summary>Summary of printer model info for filtering.</summary>
public record PrinterModelSummary(
    [property: JsonPropertyName("id")] Guid? Id,
    [property: JsonPropertyName("name")] string Name);
