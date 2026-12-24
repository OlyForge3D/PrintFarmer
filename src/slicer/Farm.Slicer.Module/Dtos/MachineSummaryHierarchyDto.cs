namespace Farm.Slicer.Module.Dtos;

/// <summary>
/// Machine-only summary of the worker profile hierarchy (issue #4334).
/// Same manufacturer and model keys as <see cref="AllProfilesResponseDto.ByHierarchy"/>,
/// without filament, process, or full machine settings payloads.
/// </summary>
public class MachineSummaryHierarchyDto
{
    /// <summary>
    /// Gets or sets the machine summaries organized by manufacturer and model.
    /// </summary>
    public Dictionary<string, ManufacturerMachineSummaryDto> ByHierarchy { get; set; } = new();
}
