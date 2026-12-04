using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Resolves which spool is effectively loaded on a printer or toolhead. Spools may be
/// assigned at the printer level (<see cref="Printer.CurrentSpoolId"/>, legacy) or on a
/// toolhead (<see cref="Toolhead.CurrentSpoolId"/>). Every consumer that reports or checks
/// the loaded spool must use these rules so the printer summary, start-print validation,
/// preflight, and coverage agree.
/// </summary>
public static class PrinterLoadedSpoolResolver
{
    /// <summary>
    /// The toolhead's own spool, falling back to the printer-level spool for the primary toolhead.
    /// </summary>
    public static int? ResolveToolheadSpoolId(Toolhead toolhead, int? printerSpoolId)
    {
        ArgumentNullException.ThrowIfNull(toolhead);
        return toolhead.CurrentSpoolId ?? (toolhead.IsPrimary ? printerSpoolId : null);
    }

    /// <summary>
    /// The printer-level summary spool. Uses the printer-level spool when no filament-source
    /// toolheads are loaded; for a single filament source, that toolhead's effective spool; for
    /// multiple sources, the printer-level spool, then the primary source's own spool.
    /// </summary>
    public static int? ResolvePrinterSpoolId(int? printerSpoolId, IEnumerable<Toolhead>? toolheads)
    {
        if (toolheads is null)
        {
            return printerSpoolId;
        }

        List<Toolhead> allToolheads = toolheads.ToList();
        List<Toolhead> sources = allToolheads
            .Where(t => ToolheadIndexMapper.IsFilamentSource(t, allToolheads))
            .OrderBy(t => t.Index)
            .ToList();

        return sources.Count switch
        {
            0 => printerSpoolId,
            1 => ResolveToolheadSpoolId(sources[0], printerSpoolId),
            _ => printerSpoolId ?? sources.FirstOrDefault(t => t.IsPrimary)?.CurrentSpoolId,
        };
    }

    /// <summary>
    /// Convenience overload using the printer's loaded <see cref="Printer.Toolheads"/>.
    /// </summary>
    public static int? ResolvePrinterSpoolId(Printer printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        return ResolvePrinterSpoolId(printer.CurrentSpoolId, printer.Toolheads);
    }
}
