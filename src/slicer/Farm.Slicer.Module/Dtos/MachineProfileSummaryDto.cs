namespace Farm.Slicer.Module.Dtos;

/// <summary>
/// The display fields of a <see cref="MachineProfileDto"/> used by profile library browsing.
/// </summary>
public class MachineProfileSummaryDto
{
    /// <summary>
    /// Gets or sets the machine profile name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the machine profile manufacturer.
    /// </summary>
    public string Manufacturer { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the nozzle diameter in millimetres, when known.
    /// </summary>
    public double? NozzleDiameter { get; set; }

    /// <summary>Creates a summary from a full machine profile.</summary>
    /// <param name="profile">The full machine profile.</param>
    /// <returns>The summary projection.</returns>
    public static MachineProfileSummaryDto From(MachineProfileDto profile) => new()
    {
        Name = profile.Name,
        Manufacturer = profile.Manufacturer,
        NozzleDiameter = profile.NozzleDiameter
    };
}
