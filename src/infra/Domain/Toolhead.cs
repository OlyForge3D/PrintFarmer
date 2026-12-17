namespace Farm.Infrastructure.Domain;

/// <summary>
/// Represents a single hotend/nozzle configuration.
/// Supports multi-toolhead printers (Prusa XL, Bambu Lab X1, etc.).
///
/// For single-toolhead printers, there will be one Toolhead per Printer.
/// For multi-toolhead printers (Prusa XL, Bambu Lab X1, etc.), there will be multiple Toolheads, one for each hotend.
/// </summary>
public class Toolhead
{
    /// <summary>
    /// Unique identifier for this toolhead.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Reference to the printer this toolhead belongs to.
    /// </summary>
    public Guid PrinterId { get; set; }

    /// <summary>
    /// Friendly name for this toolhead (e.g., "Extruder 1", "Left Tool", "Primary").
    /// Default is typically "Extruder 1", "Extruder 2", etc.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Zero-based index of this toolhead (0 = first, 1 = second, etc.).
    /// Important for distinguishing multiple toolheads in APIs.
    /// </summary>
    public int Index { get; set; }

    #region Component Model References (database-backed, extensible)

    /// <summary>
    /// Reference to a hotend model definition (e.g., Phaetus Dragon, Slice Engineering Mosquito).
    /// Nullable for stock hotends or when not specified.
    /// </summary>
    public Guid? HotendModelId { get; set; }

    /// <summary>
    /// Reference to an extruder model definition (e.g., Bondtech BMG, LGX).
    /// Nullable for stock extruders or when not specified.
    /// </summary>
    public Guid? ExtruderModelId { get; set; }

    /// <summary>
    /// Reference to a toolhead model definition (e.g., StealthBurner, DragonBurner).
    /// Nullable for stock toolheads or when not specified.
    /// </summary>
    public Guid? ToolheadModelDefId { get; set; }

    /// <summary>
    /// Reference to a nozzle model definition (e.g., West3D Undertaker, Slice Vanadium).
    /// Nullable for generic/stock nozzles or when not specified.
    /// </summary>
    public Guid? NozzleModelId { get; set; }

    #endregion

    /// <summary>
    /// Materials this toolhead is rated for (e.g., ["PLA", "PETG", "ABS"]).
    /// Stored as JSON array in database.
    /// </summary>
    public string[]? SupportedMaterials { get; set; }

    /// <summary>
    /// Indicates if this is the primary/default toolhead for single-tool operations.
    /// For single-toolhead printers, this should be true.
    /// For multi-toolhead printers, typically only the first toolhead is primary.
    /// </summary>
    public bool IsPrimary { get; set; }

    /// <summary>
    /// Classifies this toolhead as a physical tool dock or a virtual MMU/AMS gate.
    /// Defaults to <see cref="ToolheadType.Physical"/> for traditional toolchanger printers.
    /// </summary>
    public ToolheadType ToolheadType { get; set; } = ToolheadType.Physical;

    /// <summary>Tool offset on the X axis in millimeters.</summary>
    public double? OffsetX { get; set; }

    /// <summary>Tool offset on the Y axis in millimeters.</summary>
    public double? OffsetY { get; set; }

    /// <summary>Tool offset on the Z axis in millimeters.</summary>
    public double? OffsetZ { get; set; }

    /// <summary>Explicit installed nozzle diameter in millimeters.</summary>
    public double? NozzleDiameter { get; set; }

    /// <summary>Explicit installed nozzle type.</summary>
    public NozzleType? NozzleType { get; set; }

    /// <summary>Explicit installed nozzle material.</summary>
    public string? NozzleMaterial { get; set; }

    /// <summary>Maximum temperature rating of the installed nozzle.</summary>
    public int? NozzleMaxTemperature { get; set; }

    /// <summary>Whether the installed nozzle is hardened.</summary>
    public bool? NozzleIsHardened { get; set; }

    /// <summary>Maximum temperature rating of the installed hotend.</summary>
    public int? HotendMaxTemperature { get; set; }

    /// <summary>Maximum volumetric flow in cubic millimeters per second.</summary>
    public double? MaxVolumetricFlow { get; set; }

    /// <summary>Explicit extruder drive type, such as direct or Bowden.</summary>
    public string? DriveType { get; set; }

    /// <summary>Whether the installed extruder is direct drive.</summary>
    public bool? IsDirectDrive { get; set; }

    /// <summary>Explicit extruder gear ratio.</summary>
    public string? ExtruderGearRatio { get; set; }

    /// <summary>
    /// Spoolman spool ID currently loaded on this toolhead or MMU gate.
    /// Null when no spool is assigned or Spoolman integration is not configured.
    /// </summary>
    public int? CurrentSpoolId { get; set; }

    /// <summary>
    /// Normalized central Spoolman base URL that <see cref="CurrentSpoolId"/> was resolved against
    /// (issue #3952). Null for native/Moonraker bindings and for bindings written before provenance
    /// was recorded; deleted-spool cleanup never clears a binding whose source is null. Compared
    /// ordinally (case-sensitive) on every provider.
    /// </summary>
    public string? CurrentSpoolSource { get; set; }

    /// <summary>
    /// Denormalized material type currently loaded (e.g., "PLA", "PETG", "ABS").
    /// Kept in sync with Spoolman spool data for quick display without an external API call.
    /// </summary>
    public string? CurrentMaterial { get; set; }

    /// <summary>
    /// Cumulative print-hours attributed to this specific toolhead, used for per-toolhead
    /// maintenance interval accrual (issue #711, F6). Printer-wide accrual continues to use
    /// <see cref="PrinterStatistics.TotalPrintHours"/>; this counter lets a per-tool schedule
    /// accrue wear only while its own toolhead is the active/primary spool source. The stats
    /// sync background service increments this by the printer-wide hour delta observed each
    /// poll, attributed to the active/primary physical toolhead. Per-toolhead tracking starts
    /// at 0 at migration time (no historical per-tool attribution exists), so existing
    /// per-tool schedules effectively begin a fresh baseline from their next maintenance log.
    /// </summary>
    public double CumulativePrintHours { get; set; }

    /// <summary>
    /// Denormalized hex color of the filament currently loaded (e.g., "#FF0000").
    /// Kept in sync with Spoolman spool data for quick display without an external API call.
    /// </summary>
    public string? CurrentFilamentColor { get; set; }

    /// <summary>
    /// When this toolhead configuration was last updated.
    /// </summary>
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    #region Navigation Properties

    public Printer? Printer { get; set; }

    public HotendModelDefinition? HotendModel { get; set; }

    public ExtruderModelDefinition? ExtruderModel { get; set; }

    public ToolheadModelDefinition? ToolheadModelDef { get; set; }

    public NozzleModelDefinition? NozzleModel { get; set; }

    #endregion
}
