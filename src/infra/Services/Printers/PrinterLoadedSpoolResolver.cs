using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Resolves the printer's single "active" loaded spool for consumers that think in terms of one
/// spool per printer (printer summary, start-print validation, single-spool deduction, Spoolman
/// sync). <see cref="Toolhead.CurrentSpoolId"/> is the only source of truth for loaded spools;
/// the active spool is the one on the <see cref="ResolveActiveSpoolToolhead"/> toolhead.
/// </summary>
public static class PrinterLoadedSpoolResolver
{
    /// <summary>
    /// The toolhead that carries the printer's active spool: the sole filament-source toolhead when
    /// exactly one exists, otherwise the primary toolhead, otherwise the lowest-index toolhead.
    /// Returns <c>null</c> when the printer has no toolheads.
    /// </summary>
    public static Toolhead? ResolveActiveSpoolToolhead(IEnumerable<Toolhead>? toolheads)
    {
        if (toolheads is null)
        {
            return null;
        }

        List<Toolhead> allToolheads = toolheads.ToList();
        List<Toolhead> sources = allToolheads
            .Where(t => ToolheadIndexMapper.IsFilamentSource(t, allToolheads))
            .ToList();

        return sources.Count == 1
            ? sources[0]
            : allToolheads
                .OrderByDescending(t => t.IsPrimary)
                .ThenBy(t => t.Index)
                .FirstOrDefault();
    }

    /// <summary>
    /// The spool loaded on the printer's active spool toolhead, or <c>null</c> when none is loaded.
    /// When the active toolhead is not the primary toolhead and holds no spool, the primary
    /// toolhead's spool is used instead: legacy printer-level spools were migrated onto the
    /// primary toolhead, which on single-gate MMU printers is not the filament source.
    /// </summary>
    public static int? ResolvePrinterSpoolId(IEnumerable<Toolhead>? toolheads)
    {
        if (toolheads is null)
        {
            return null;
        }

        List<Toolhead> allToolheads = toolheads.ToList();
        Toolhead? active = ResolveActiveSpoolToolhead(allToolheads);
        if (active?.CurrentSpoolId is int activeSpoolId)
        {
            return activeSpoolId;
        }

        return allToolheads
            .Where(t => t.IsPrimary)
            .OrderBy(t => t.Index)
            .FirstOrDefault()?
            .CurrentSpoolId;
    }

    /// <summary>
    /// Convenience overload using the printer's loaded <see cref="Printer.Toolheads"/>.
    /// </summary>
    public static int? ResolvePrinterSpoolId(Printer printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        return ResolvePrinterSpoolId(printer.Toolheads);
    }
}
