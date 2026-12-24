namespace Farm.Slicer.Module.Dtos;

/// <summary>
/// Machine-only summary of one manufacturer in the worker profile hierarchy.
/// </summary>
public class ManufacturerMachineSummaryDto
{
    /// <summary>
    /// Gets or sets the manufacturer name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the models for this manufacturer, keyed exactly as in the full hierarchy.
    /// </summary>
    public Dictionary<string, PrinterModelMachineSummaryDto> Models { get; set; } = new();
}
