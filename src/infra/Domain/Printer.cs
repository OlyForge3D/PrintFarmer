using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Farm.Infrastructure.Annotations;

namespace Farm.Infrastructure.Domain;

public class Printer : IRevisionedEntity
{
    public Guid Id { get; set; }

    /// <summary>Opaque compatibility token derived from <see cref="Revision"/>.</summary>
    [NotMapped]
    public byte[]? RowVersion => Revision > 0 ? RevisionETag.EncodeBytes(Revision) : null;

    /// <inheritdoc/>
    public long Revision { get; set; } = 1;

    public string Name { get; set; } = string.Empty;

    [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "Persisted as text for EF/DTO; use ServerUri for typed access")]
    [JsonIgnore]
    public string ServerUrl { get; set; } = string.Empty; // e.g., http://printer:7125 or PrusaLink base URL (IP-resolved)

    [SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "Persisted as text for EF/DTO; use OriginalServerUri for typed access")]
    [JsonIgnore]
    public string? OriginalServerUrl { get; set; } // Original URL/host (for re-resolving if IP changes)

    [JsonIgnore]
    public int BackendPort { get; set; } // Port for backend connection: 7125 (Moonraker), 80 (PrusaLink/OctoPrint/SDCP). ALWAYS SET BY DISCOVERY PROBES - NEVER DEFAULT!

    [JsonIgnore]
    public int? FrontendPort { get; set; } // null for non-Moonraker, 80 for Moonraker by default

    [NotMapped]
    [JsonIgnore]
    public Uri? ServerUri
    {
        get => Uri.TryCreate(ServerUrl, UriKind.Absolute, out Uri? u) ? u : null;
        set => ServerUrl = value?.ToString() ?? string.Empty;
    }

    [NotMapped]
    [JsonIgnore]
    public Uri? OriginalServerUri
    {
        get => string.IsNullOrWhiteSpace(OriginalServerUrl) ? null : (Uri.TryCreate(OriginalServerUrl, UriKind.Absolute, out Uri? u) ? u : null);
        set => OriginalServerUrl = value?.ToString();
    }

    /// <summary>
    /// Constructs the backend URL by combining ServerUrl with BackendPort.
    /// Omits port if it's a default port (80 for HTTP, 443 for HTTPS).
    /// </summary>
    [NotMapped]
    [JsonIgnore]
    public string BackendUrl
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ServerUrl))
            {
                return ServerUrl;
            }

            try
            {
                UriBuilder baseUriBuilder = CreateCredentialFreeUriBuilder(ServerUrl);
                Uri baseUri = baseUriBuilder.Uri;
                int defaultPort = baseUri.Scheme == "https" ? 443 : 80;

                // Only include port in URL if it's non-standard
                if (BackendPort == defaultPort)
                {
                    baseUriBuilder.Port = -1;
                    return baseUriBuilder.Uri.ToString().TrimEnd('/');
                }

                baseUriBuilder.Port = BackendPort;
                return baseUriBuilder.Uri.ToString().TrimEnd('/');
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    /// <summary>
    /// Constructs the frontend URL by combining ServerUrl with FrontendPort.
    /// For Moonraker, this typically points to the web UI on port 80.
    /// For Prusa Connect Local it is the server's printer page, <c>{origin}/printers/{device-id}</c>,
    /// on the server's own port. Returns BackendUrl if FrontendPort is not set.
    /// </summary>
    [NotMapped]
    [JsonIgnore]
    public string FrontendUrl
    {
        get
        {
            if (Backend == (int)PrinterBackend.PrusaConnectLocal &&
                Services.Printers.PrusaConnectLocalDeviceUrl.TryParse(BackendUrl, out Uri? origin, out Guid deviceId))
            {
                return new Uri(origin, "printers/" + deviceId.ToString("D")).ToString();
            }

            if (!FrontendPort.HasValue || FrontendPort.Value == 0)
            {
                return BackendUrl; // Fall back to backend URL if no frontend port specified
            }

            if (string.IsNullOrWhiteSpace(ServerUrl))
            {
                return ServerUrl;
            }

            try
            {
                UriBuilder baseUriBuilder = CreateCredentialFreeUriBuilder(ServerUrl);
                Uri baseUri = baseUriBuilder.Uri;
                int defaultPort = baseUri.Scheme == "https" ? 443 : 80;

                // Only include port in URL if it's non-standard
                if (FrontendPort.Value == defaultPort)
                {
                    baseUriBuilder.Port = -1;
                    return baseUriBuilder.Uri.ToString().TrimEnd('/');
                }

                baseUriBuilder.Port = FrontendPort.Value;
                return baseUriBuilder.Uri.ToString().TrimEnd('/');
            }
            catch
            {
                return BackendUrl; // Fall back to backend URL on error
            }
        }
    }

    private static UriBuilder CreateCredentialFreeUriBuilder(string serverUrl)
    {
        return new UriBuilder(serverUrl)
        {
            UserName = string.Empty,
            Password = string.Empty,
        };
    }

    public string? Notes { get; set; }

    public int Backend { get; set; } // Stored as int: cast to PrinterBackend enum (0=Unknown, 1=Moonraker, 2=PrusaLink, 3=SDCP, 4=OctoPrint)

    /// <summary>
    /// Application-managed revision of calibration-relevant configuration.
    /// Transient status updates do not change this value.
    /// </summary>
    public long ConfigurationRevision { get; set; } = 1;

    /// <summary>When calibration-relevant configuration last changed.</summary>
    public DateTime? CalibrationConfigurationUpdatedAtUtc { get; set; }

    /// <summary>Explicit firmware family; never inferred from backend or catalog metadata.</summary>
    public PrinterFirmwareFamily FirmwareFamily { get; set; } = PrinterFirmwareFamily.Unknown;

    /// <summary>Explicit G-code dialect; never inferred from backend or catalog metadata.</summary>
    public PrinterGcodeDialect GcodeDialect { get; set; } = PrinterGcodeDialect.Unknown;

    /// <summary>Authoritative source that supplied the firmware identity.</summary>
    public FirmwareDetectionSource FirmwareDetectionSource { get; set; } = FirmwareDetectionSource.Unknown;

    /// <summary>Observed or configured firmware version.</summary>
    public string? FirmwareVersion { get; set; }

    /// <summary>Version of the detector or configuration contract that asserted firmware identity.</summary>
    public string? FirmwareDetectionVersion { get; set; }

    /// <summary>Detection confidence from zero to one, when supplied by the authoritative source.</summary>
    public decimal? FirmwareDetectionConfidence { get; set; }

    /// <summary>When firmware identity was observed or explicitly configured.</summary>
    public DateTime? FirmwareDetectedAtUtc { get; set; }

    /// <summary>Whether the firmware identity has been explicitly verified.</summary>
    public bool FirmwareIdentityVerified { get; set; }

    /// <summary>Backend implementation version captured without connection details.</summary>
    public string? BackendVersion { get; set; }

    /// <summary>Backend API version captured without connection details.</summary>
    public string? BackendApiVersion { get; set; }

    [JsonIgnore]
    public string? ApiKey { get; set; } // For PrusaLink/OctoPrint

    /// <summary>
    /// Username for HTTP Digest Authentication (used by PrusaLink for privileged API access).
    /// Combined with Password, enables access to additional endpoints not available with API key alone.
    /// </summary>
    [JsonIgnore]
    public string? Username { get; set; }

    /// <summary>
    /// Password for HTTP Digest Authentication (used by PrusaLink for privileged API access).
    /// Stored encrypted in the database. Combined with Username for full API access.
    /// </summary>
    [JsonIgnore]
    public string? Password { get; set; }

    /// <summary>
    /// Transient (non-persisted) credential container for backend API access.
    /// Populated by PrintersService after loading the printer from the database.
    /// Contains ApiKey, Username, and Password - backend clients use whatever they need.
    /// </summary>
    [NotMapped]
    [JsonIgnore]
    public PrinterCredential? Credential { get; set; }

    /// <summary>
    /// IP address of a Prusa Buddy-board camera (separate device from the printer).
    /// When set, a Camera entity is auto-created/updated with RTSP stream URL rtsp://{ip}:554/live.
    /// </summary>
    public string? BuddyCameraIp { get; set; }

    /// <summary>
    /// Cameras attached to this printer.
    /// Cameras are discovered from Moonraker, PrusaLink, OctoPrint, etc. or manually configured.
    /// </summary>
    [JsonIgnore]
    public ICollection<Camera> Cameras { get; set; } = new List<Camera>();

    /// <summary>
    /// Join rows linking cameras to this printer (carries per-printer <see cref="CameraPrinter.IsPrimary"/> and ordering).
    /// <see cref="Cameras"/> is the skip navigation over these rows.
    /// </summary>
    [JsonIgnore]
    public ICollection<CameraPrinter> CameraLinks { get; set; } = new List<CameraPrinter>();

    public Guid ManufacturerId { get; set; } // No longer nullable - uses default "Unknown" manufacturer

    public Manufacturer? Manufacturer { get; set; }

    public Guid ModelId { get; set; } // No longer nullable - uses default "Unknown Model"

    public PrinterModel? Model { get; set; }

    public Guid? TemplateMachineProfileId { get; set; } // Optional: reference machine profile for custom printers (e.g., CORE One L using CORE One profiles)

    // Note: MachineProfile navigation removed — MachineProfile is now in Farm.Slicer.Module.Domain.
    // The relationship is maintained via TemplateMachineProfileId (soft reference).
    public Guid? LocationId { get; set; } // Optional location for organizing printers geographically

    public Location? Location { get; set; }

    public Guid? PrinterGroupId { get; set; } // Optional group of identical printers for dispatch targeting

    public PrinterGroup? PrinterGroup { get; set; }

    public Guid? BedTypeId { get; set; } // Optional bed surface type for matching and filtering

    public BedType? BedType { get; set; }

    public DateTime? DateAcquired { get; set; }

    // Hardware Specifications (previously in PrinterCapabilities)
    public double? MaxBuildVolumeX { get; set; }

    public double? MaxBuildVolumeY { get; set; }

    public double? MaxBuildVolumeZ { get; set; }

    /// <summary>
    /// General heated-bed capability, retained for dispatch capability advertisement and
    /// model/template application (see <c>DispatchSafetyGates</c>, <c>PrintersService</c>).
    /// Deprecated for calibration context purposes: the calibration read path uses
    /// <see cref="CalibrationHasHeatedBed"/> exclusively (issue #1614/PR-1).
    /// </summary>
    public bool HasHeatedBed { get; set; } = true;

    /// <summary>
    /// General enclosure capability, retained for dispatch capability advertisement and
    /// model/template application (see <c>DispatchSafetyGates</c>, <c>PrintersService</c>).
    /// Deprecated for calibration context purposes: the calibration read path uses
    /// <see cref="CalibrationHasEnclosure"/> exclusively (issue #1614/PR-1).
    /// </summary>
    public bool HasEnclosure { get; set; }

    /// <summary>
    /// Nozzle diameter in millimeters (e.g. 0.4). Populated from PrusaLink printer info.
    /// Nullable because non-Prusa backends don't report this.
    /// </summary>
    public double? NozzleDiameter { get; set; }

    /// <summary>
    /// Nozzle diameters this printer can print with: each toolhead's stored per-printer
    /// <see cref="Toolhead.NozzleDiameter"/>, falling back to the backend-reported
    /// <see cref="NozzleDiameter"/> when no toolhead has one. Nozzle model diameters are
    /// deliberately excluded; they only seed the stored value at creation.
    /// </summary>
    public IReadOnlyList<double> GetEffectiveNozzleDiameters()
    {
        List<double> diameters = [.. (Toolheads ?? [])
            .Where(t => t.NozzleDiameter is > 0)
            .Select(t => t.NozzleDiameter!.Value)];

        if (diameters.Count == 0 && NozzleDiameter is > 0)
        {
            diameters.Add(NozzleDiameter.Value);
        }

        return diameters;
    }

    /// <summary>
    /// Whether a Multi-Material Unit is connected. Populated from PrusaLink printer info.
    /// Nullable because non-Prusa backends don't report this.
    /// </summary>
    public bool? HasMmu { get; set; }

    public bool MultiMaterial { get; set; }

    public bool SupportsAutoLeveling { get; set; }

    /// <summary>
    /// Whether this printer's backend can attribute external print-history to specific
    /// toolheads over a sync interval (issue #711, F6, round-10 Finding 1). Set by backend
    /// plugin discovery/init. When false (the default for every backend today), the statistics
    /// sync leaves the per-cycle history delta unattributed for per-toolhead wear instead of
    /// fabricating wear via an equal split across idle heads; printer-wide totals still update.
    /// </summary>
    public bool SupportsPerToolAttribution { get; set; }

    public int? MaxPrintSpeed { get; set; }

    /// <summary>Explicit calibration bed-origin X coordinate in millimeters.</summary>
    public double? BedOriginX { get; set; }

    /// <summary>Explicit calibration bed-origin Y coordinate in millimeters.</summary>
    public double? BedOriginY { get; set; }

    /// <summary>Exact printable polygon JSON supplied by an authoritative configuration source.</summary>
    public string? PrintablePolygonJson { get; set; }

    /// <summary>Exact excluded-region JSON supplied by an authoritative configuration source.</summary>
    public string? ExcludedRegionsJson { get; set; }

    /// <summary>Maximum travel speed in millimeters per second.</summary>
    public int? MaxTravelSpeed { get; set; }

    /// <summary>Maximum print acceleration in millimeters per second squared.</summary>
    public int? MaxAcceleration { get; set; }

    /// <summary>Maximum travel acceleration in millimeters per second squared.</summary>
    public int? MaxTravelAcceleration { get; set; }

    /// <summary>
    /// Marlin (classic) jerk setting in millimeters per second, as set via <c>M205 X/Y</c>.
    /// Recorded only as an explicit, separate admin action (issue #2138) — an operator-maintained
    /// record of the printer's own firmware configuration, not written by any calibration flow
    /// (cornering/jerk calibration is a machine-level firmware calibration, not a filament-profile
    /// calibration — see issue #2162). Mutually meaningful with <see cref="JunctionDeviation"/>/
    /// <see cref="SquareCornerVelocity"/> only in the sense that exactly one of the three
    /// corresponds to the printer's actual firmware flavor; the other two are simply left unset.
    /// </summary>
    public int? MaxJerk { get; set; }

    /// <summary>
    /// Marlin 2 junction deviation setting in millimeters, as set via <c>M205 J</c>. Recorded
    /// only as an explicit, separate admin action (issue #2138) — an operator-maintained record of
    /// the printer's own firmware configuration, not written by any calibration flow (see issue
    /// #2162). See <see cref="MaxJerk"/> remarks.
    /// </summary>
    public double? JunctionDeviation { get; set; }

    /// <summary>
    /// Klipper square corner velocity setting in millimeters per second, as set via
    /// <c>SQUARE_CORNER_VELOCITY</c>. Recorded only as an explicit, separate admin action (issue
    /// #2138) — an operator-maintained record of the printer's own firmware configuration, not
    /// written by any calibration flow (see issue #2162). See <see cref="MaxJerk"/> remarks.
    /// </summary>
    public double? SquareCornerVelocity { get; set; }

    /// <summary>
    /// Explicit heated-bed value for calibration. This is separate from legacy catalog defaults.
    /// </summary>
    public bool? CalibrationHasHeatedBed { get; set; }

    /// <summary>
    /// Explicit enclosure value for calibration. This is separate from legacy catalog defaults.
    /// </summary>
    public bool? CalibrationHasEnclosure { get; set; }

    /// <summary>
    /// Whether the printer has a heated chamber. Unlike bed/enclosure, there was never a
    /// distinct general-purpose column for this fact, so this single nullable column backs
    /// both dispatch capability advertisement and calibration context generation.
    /// </summary>
    public bool? HasHeatedChamber { get; set; }

    /// <summary>Maximum chamber temperature in degrees Celsius.</summary>
    public int? MaxChamberTemp { get; set; }

    /// <summary>Zero-based active physical toolhead index.</summary>
    public int? ActiveToolheadIndex { get; set; }

    /// <summary>Whether Klipper pressure-advance semantics were verified.</summary>
    public bool? SupportsPressureAdvance { get; set; }

    /// <summary>Whether Klipper firmware-retraction semantics were verified.</summary>
    public bool? SupportsFirmwareRetraction { get; set; }

    /// <summary>Explicit slicer engine identity selected for calibration.</summary>
    public string? CalibrationSlicerEngine { get; set; }

    /// <summary>Explicit slicer distribution identity selected for calibration.</summary>
    public string? CalibrationSlicerDistribution { get; set; }

    /// <summary>Explicit pinned slicer version selected for calibration.</summary>
    public string? CalibrationSlicerVersion { get; set; }

    // Bed temperature ranges
    public int? MaxBedTemp { get; set; }

    // Material and job tracking
    [ImportExport(ImportExportTargets.Import)]
    public string? CurrentMaterial { get; set; } // From Spoolman integration

    // The loaded spool lives on Toolhead.CurrentSpoolId only (see PrinterLoadedSpoolResolver).

    // Availability
    [ImportExport(ImportExportTargets.Import)]
    public bool IsAvailable { get; set; } = true; // Can accept new jobs

    /// <summary>
    /// Power consumption in watts. Overrides the model's default wattage when set.
    /// </summary>
    public decimal? Wattage { get; set; }

    /// <summary>
    /// Per-printer machine hourly rate override for cost tracking.
    /// If null, uses the default rate from CostTrackingSettings.
    /// </summary>
    public decimal? MachineHourlyRate { get; set; }

    // Multi-toolhead support (one-to-many with Toolhead)

    /// <summary>
    /// Collection of toolheads (hotends/nozzles) for this printer.
    /// For single-toolhead printers, this will have one entry.
    /// For multi-toolhead printers (Prusa XL, etc.), this will have multiple entries.
    /// </summary>
    public ICollection<Toolhead> Toolheads { get; set; } = new List<Toolhead>();

    /// <summary>
    /// Collection of maintenance logs for this printer.
    /// </summary>
    public ICollection<MaintenanceLog> MaintenanceLogs { get; set; } = new List<MaintenanceLog>();

    /// <summary>
    /// Cumulative statistics for this printer (one-to-one relationship).
    /// </summary>
    public PrinterStatistics? Statistics { get; set; }

    /// <summary>
    /// Whether AI-powered Obico failure detection is enabled for this printer.
    /// The app auto-assigns an Obico server — users just opt in/out.
    /// </summary>
    public bool ObicoEnabled { get; set; }

    /// <summary>
    /// Whether PrintGuard advisory failure detection is enabled for this printer.
    /// This selection is independent of Obico and does not require an Obico server.
    /// </summary>
    public bool PrintGuardEnabled { get; set; }

    /// <summary>
    /// Tags assigned to this printer for categorization and filtering.
    /// Uses EF Core skip-navigation (many-to-many without explicit join entity).
    /// </summary>
    public ICollection<Tag> Tags { get; set; } = new List<Tag>();

    /// <summary>
    /// Calibrated Z-offset in millimeters. Negative values move the nozzle closer to the bed.
    /// Null indicates the printer has not been calibrated via the wizard.
    /// </summary>
    public decimal? ZOffsetMm { get; set; }

    /// <summary>
    /// UTC timestamp of the last Z-offset calibration via the wizard.
    /// </summary>
    public DateTime? LastZOffsetCalibrationAt { get; set; }

    public bool InMaintenance { get; set; } = false;

    public bool IsEnabled { get; set; } = true; // Out of Service printers are hidden from normal listings and excluded from monitoring and dispatch.

    // AutoDispatch Ready-Gate properties

    /// <summary>
    /// When enabled, the printer transitions to PendingReady after a job completes,
    /// waiting for operator confirmation before dispatching the next queued job.
    /// </summary>
    public bool AutoDispatchEnabled { get; set; }

    /// <summary>
    /// When true, dispatch settings are inherited from the printer model defaults.
    /// When false, this printer uses its own custom dispatch configuration.
    /// </summary>
    public bool UseModelDispatchDefaults { get; set; } = true;

    /// <summary>
    /// Presentation-only preference: when true, clients render the filament box's external
    /// spool slot (e.g. the QidiBox external rack/feed). Hidden by default. Toggling it never
    /// changes hardware, telemetry, or any spool assigned to that slot.
    /// </summary>
    public bool ShowExternalSpool { get; set; }

    /// <summary>
    /// Dispatch-related state (AutoDispatchState, BedPreConfirmed) stored in a separate
    /// table to avoid RowVersion contention between user edits and background dispatch writes.
    /// </summary>
    public PrinterDispatchState? DispatchState { get; set; }

    /// <summary>
    /// Background-service-managed state (LastHistorySeedUtc, LastModelSyncAt, LastCapabilityUpdate, ObicoServerId)
    /// stored in a separate table to avoid RowVersion contention when background services write timestamps
    /// while users edit printer config.
    /// </summary>
    public PrinterServiceState? ServiceState { get; set; }
}
