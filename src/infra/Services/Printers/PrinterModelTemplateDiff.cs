using System.Security.Cryptography;
using System.Text.Json;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Compares printer-owned hardware values with the values managed by its catalog model.
/// </summary>
public static class PrinterModelTemplateDiff
{
    public static IReadOnlyList<PrinterModelTemplateDifferenceDto> GetDifferences(Printer printer)
    {
        ArgumentNullException.ThrowIfNull(printer);

        if (printer.Model is null)
        {
            return [];
        }

        Dictionary<string, string> keptValues = ReadKeptValues(printer.ServiceState?.CatalogUpdateKeptValuesJson);
        var differences = new List<PrinterModelTemplateDifferenceDto>();

        Add(differences, keptValues, "maxBuildVolumeX", "Build volume X (mm)", printer.MaxBuildVolumeX, printer.Model.MaxX);
        Add(differences, keptValues, "maxBuildVolumeY", "Build volume Y (mm)", printer.MaxBuildVolumeY, printer.Model.MaxY);
        Add(differences, keptValues, "maxBuildVolumeZ", "Build volume Z (mm)", printer.MaxBuildVolumeZ, printer.Model.MaxZ);
        Add(differences, keptValues, "maxPrintSpeed", "Maximum print speed (mm/s)", printer.MaxPrintSpeed, printer.Model.MaxPrintSpeed);
        Add(differences, keptValues, "maxBedTemp", "Maximum bed temperature (\u00b0C)", printer.MaxBedTemp, printer.Model.MaxBedTemp);
        Add(differences, keptValues, "hasHeatedBed", "Heated bed", printer.HasHeatedBed, printer.Model.HasHeatedBed);
        Add(differences, keptValues, "hasEnclosure", "Enclosure", printer.HasEnclosure, printer.Model.HasEnclosure);
        Add(differences, keptValues, "multiMaterial", "Multi-material", printer.MultiMaterial, printer.Model.MultiMaterial);
        Add(differences, keptValues, "supportsAutoLeveling", "Auto-leveling", printer.SupportsAutoLeveling, printer.Model.SupportsAutoLeveling);

        PrinterModelToolhead? defaultTemplate = printer.Model.Toolheads
            .OrderBy(toolhead => toolhead.Index)
            .FirstOrDefault(toolhead => toolhead.IsPrimary)
            ?? printer.Model.Toolheads.OrderBy(toolhead => toolhead.Index).FirstOrDefault();
        string[]? supportedMaterials = printer.Model.SupportedFilamentTypes.Count > 0
            ? printer.Model.SupportedFilamentTypes.Select(type => type.Name).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray()
            : null;

        foreach (Toolhead toolhead in printer.Toolheads)
        {
            PrinterModelToolhead? template = printer.Model.Toolheads.FirstOrDefault(candidate => candidate.Index == toolhead.Index)
                ?? defaultTemplate;
            if (template is null)
            {
                continue;
            }

            if (template.NozzleModelId is not null)
            {
                Add(
                    differences,
                    keptValues,
                    $"toolhead.{toolhead.Index}.nozzleModelId",
                    $"{toolhead.Name} nozzle model",
                    toolhead.NozzleModelId,
                    template.NozzleModelId,
                    toolhead.NozzleModel?.Name ?? (toolhead.NozzleModelId is null ? "Not set" : "Unavailable nozzle model"),
                    template.NozzleModel?.Name ?? "Unavailable nozzle model");
            }

            // The stored nozzle diameter is admin-owned; the catalog only supplies a missing value.
            if (template.NozzleModel?.Diameter is > 0 && toolhead.NozzleDiameter is null)
            {
                Add(
                    differences,
                    keptValues,
                    $"toolhead.{toolhead.Index}.nozzleDiameter",
                    $"{toolhead.Name} nozzle diameter (mm)",
                    toolhead.NozzleDiameter,
                    template.NozzleModel.Diameter);
            }

            if (supportedMaterials is { Length: > 0 })
            {
                string[]? currentMaterials = toolhead.SupportedMaterials?
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Add(
                    differences,
                    keptValues,
                    $"toolhead.{toolhead.Index}.supportedMaterials",
                    $"{toolhead.Name} supported materials",
                    currentMaterials,
                    supportedMaterials);
            }
        }

        return differences;
    }

    /// <summary>
    /// Binds review decisions to the exact displayed values, including related catalog data
    /// whose edits do not advance the printer or model's own concurrency token.
    /// </summary>
    public static string GetReviewFingerprint(Printer printer)
    {
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(new
        {
            printer.Id,
            printer.ModelId,
            Differences = GetDifferences(printer).OrderBy(difference => difference.Field, StringComparer.Ordinal)
                .Select(difference => new
                {
                    difference.Field,
                    CurrentValue = SerializeTemplateValue(difference.CurrentValue),
                    TemplateValue = SerializeTemplateValue(difference.TemplateValue),
                    difference.CurrentDisplayValue,
                    difference.TemplateDisplayValue
                })
        });
        return Convert.ToHexString(SHA256.HashData(snapshot));
    }

    public static Dictionary<string, string> ReadKeptValues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            Dictionary<string, string>? values = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return values is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(values, StringComparer.Ordinal);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Stored catalog keep decisions could not be read; template updates are blocked.", ex);
        }
    }

    public static string SerializeTemplateValue(object? value)
    {
        object? normalized = value is string[] materials
            ? materials.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(name => name.ToUpperInvariant())
                .ToArray()
            : value;
        return JsonSerializer.Serialize(normalized);
    }

    private static void Add(
        List<PrinterModelTemplateDifferenceDto> differences,
        Dictionary<string, string> keptValues,
        string field,
        string label,
        object? currentValue,
        object? templateValue,
        string? currentDisplayValue = null,
        string? templateDisplayValue = null)
    {
        if (templateValue is null || ValuesEqual(currentValue, templateValue))
        {
            return;
        }

        string serializedTemplateValue = SerializeTemplateValue(templateValue);
        if (keptValues.TryGetValue(field, out string? keptTemplateValue)
            && string.Equals(keptTemplateValue, serializedTemplateValue, StringComparison.Ordinal))
        {
            return;
        }

        differences.Add(new PrinterModelTemplateDifferenceDto(
            field, label, currentValue, templateValue, currentDisplayValue, templateDisplayValue));
    }

    private static bool ValuesEqual(object? currentValue, object? templateValue)
    {
        if (currentValue is string[] currentMaterials && templateValue is string[] templateMaterials)
        {
            return currentMaterials.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(
                    templateMaterials.OrderBy(name => name, StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);
        }

        return Equals(currentValue, templateValue);
    }
}
