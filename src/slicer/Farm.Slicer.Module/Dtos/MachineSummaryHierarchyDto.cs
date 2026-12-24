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

    /// <summary>
    /// Groups machine profiles exactly as the worker's full hierarchy does: by manufacturer
    /// (or <c>Unknown</c>), then by printer model (or profile name), preserving input order.
    /// </summary>
    /// <param name="machines">Machine profiles in worker order.</param>
    /// <returns>The machine summary hierarchy.</returns>
    public static MachineSummaryHierarchyDto FromMachines(IEnumerable<MachineProfileDto> machines)
    {
        MachineSummaryHierarchyDto summary = new();
        foreach (IGrouping<string, MachineProfileDto> manufacturerGroup in machines.GroupBy(p => p.Manufacturer ?? "Unknown"))
        {
            ManufacturerMachineSummaryDto manufacturer = new() { Name = manufacturerGroup.Key };
            foreach (IGrouping<string, MachineProfileDto> modelGroup in manufacturerGroup.GroupBy(m => m.PrinterModel ?? m.Name ?? "Unknown"))
            {
                manufacturer.Models[modelGroup.Key] = new PrinterModelMachineSummaryDto
                {
                    Name = modelGroup.Key,
                    ModelId = modelGroup.Key,
                    MachineProfiles = modelGroup.Select(MachineProfileSummaryDto.From).ToList()
                };
            }

            summary.ByHierarchy[manufacturerGroup.Key] = manufacturer;
        }

        return summary;
    }
}
