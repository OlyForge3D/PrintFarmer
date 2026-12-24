namespace Farm.Slicer.Module.Dtos;

/// <summary>
/// Machine-only summary of one printer model in the worker profile hierarchy.
/// </summary>
public class PrinterModelMachineSummaryDto
{
    /// <summary>
    /// Gets or sets the human-readable model name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the model identifier (the OrcaSlicer printer_model alias).
    /// </summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the machine profile summaries for this model, in worker order.
    /// </summary>
    public IList<MachineProfileSummaryDto> MachineProfiles { get; set; } = [];
}
