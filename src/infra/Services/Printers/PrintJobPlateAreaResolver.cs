using System.Text.Json;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Chooses the plate outline the skip-object map can trust for a printer.
/// </summary>
/// <remarks>
/// A configured printable polygon is authoritative and always used. A build-volume rectangle is a
/// weaker guess: it is used only when the bed origin is set explicitly and every reported object
/// point lies on it (within <see cref="BuildVolumeToleranceMm"/>). Otherwise the map is fitted to
/// the objects, so a wrong plate edge is never drawn.
/// </remarks>
public static class PrintJobPlateAreaResolver
{
    /// <summary>How far an object point may sit outside the build-volume rectangle and still trust it.</summary>
    public const double BuildVolumeToleranceMm = 2;

    private const int MaxPolygonPoints = 256;
    private const double MaxPlateCoordinateMm = 10_000;

    /// <summary>Resolves the trusted plate outline, or null when the map must be fitted to the objects.</summary>
    /// <param name="printer">Printer whose configuration supplies the outline.</param>
    /// <param name="objects">Objects whose geometry the build-volume rectangle must contain.</param>
    /// <returns>The plate outline, or null.</returns>
    public static PrintJobPlateAreaDto? Resolve(Printer printer, IReadOnlyList<PrintJobObjectDto> objects)
    {
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(objects);

        IReadOnlyList<PrintJobPointDto>? printable = TryParsePrintablePolygon(printer.PrintablePolygonJson);
        if (printable is not null)
        {
            return new PrintJobPlateAreaDto(PrintJobPlateAreaSource.PrintableArea, printable);
        }

        if (printer.MaxBuildVolumeX is not { } width || printer.MaxBuildVolumeY is not { } depth ||
            printer.BedOriginX is not { } originX || printer.BedOriginY is not { } originY ||
            !IsPositiveSize(width) || !IsPositiveSize(depth) ||
            !IsPlateCoordinate(originX) || !IsPlateCoordinate(originY) ||
            !IsPlateCoordinate(originX + width) || !IsPlateCoordinate(originY + depth))
        {
            return null;
        }

        double minX = originX - BuildVolumeToleranceMm;
        double minY = originY - BuildVolumeToleranceMm;
        double maxX = originX + width + BuildVolumeToleranceMm;
        double maxY = originY + depth + BuildVolumeToleranceMm;
        bool allInside = objects
            .SelectMany(ObjectPoints)
            .All(p => p.X >= minX && p.X <= maxX && p.Y >= minY && p.Y <= maxY);
        if (!allInside)
        {
            return null;
        }

        return new PrintJobPlateAreaDto(
            PrintJobPlateAreaSource.BuildVolume,
            [
                new PrintJobPointDto(originX, originY),
                new PrintJobPointDto(originX + width, originY),
                new PrintJobPointDto(originX + width, originY + depth),
                new PrintJobPointDto(originX, originY + depth),
            ]);
    }

    /// <summary>Parses a stored printable polygon (<c>[{"x":..,"y":..}, ...]</c>); null when unusable.</summary>
    /// <param name="json">Stored polygon JSON.</param>
    /// <returns>The polygon points, or null.</returns>
    internal static IReadOnlyList<PrintJobPointDto>? TryParsePrintablePolygon(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            int count = root.GetArrayLength();
            if (count < 3 || count > MaxPolygonPoints)
            {
                return null;
            }

            List<PrintJobPointDto> points = new(count);
            foreach (JsonElement element in root.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object ||
                    !TryGetCoordinate(element, "x", out double x) ||
                    !TryGetCoordinate(element, "y", out double y))
                {
                    return null;
                }

                points.Add(new PrintJobPointDto(x, y));
            }

            return points;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetCoordinate(JsonElement element, string name, out double value)
    {
        value = 0;
        return element.TryGetProperty(name, out JsonElement property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetDouble(out value) &&
            IsPlateCoordinate(value);
    }

    private static IEnumerable<PrintJobPointDto> ObjectPoints(PrintJobObjectDto item)
    {
        if (item.Center is not null)
        {
            yield return item.Center;
        }

        if (item.Polygon is not null)
        {
            foreach (PrintJobPointDto point in item.Polygon)
            {
                yield return point;
            }
        }
    }

    private static bool IsPositiveSize(double value) => double.IsFinite(value) && value > 0;

    private static bool IsPlateCoordinate(double value) =>
        double.IsFinite(value) && Math.Abs(value) <= MaxPlateCoordinateMm;
}
