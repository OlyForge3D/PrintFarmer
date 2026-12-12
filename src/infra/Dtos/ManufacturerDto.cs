namespace Farm.Infrastructure;

// Catalog (Manufacturers / Models)
/// <summary>
/// Printer manufacturer catalog entry.
/// </summary>
public record ManufacturerDto(Guid Id, string Name, string? Url = null, string? Description = null);
