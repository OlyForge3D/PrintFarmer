using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos;
using Farm.Infrastructure.Logging;
using Farm.Infrastructure.PrinterCalibration;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Catalog;
using Farm.Infrastructure.Services.Gcode;
using Farm.Slicer.Module.Api.Hubs;
using Farm.Slicer.Module.Data.Repositories;
using Farm.Slicer.Module.Domain;
using Farm.Slicer.Module.Dtos;
using Farm.Slicer.Module.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Slicer.Module.Api.Services;

/// <summary>
/// Service for managing slicer profiles with consolidated mapping, validation, and orchestration logic.
/// Implements IProfilesService to handle CRUD operations for process, machine, and filament profiles
/// across multiple slicer types (OrcaSlicer, PrusaSlicer, SuperSlicer, etc.) with proper error handling,
/// deduplication, and external worker integration.
/// </summary>
/// <remarks>
/// This service is responsible for:
/// - Profile import/export with hash-based deduplication
/// - Hierarchical profile organization by manufacturer and machine model
/// - System profile seeding and reseeding from OrcaSlicer worker
/// - Bulk import operations (from database or worker)
/// - Profile cloning for custom printer configurations
/// - Default profile management per slicer type
/// - Worker HTTP communication abstraction
/// - Profile metadata parsing and validation
/// - Database transaction coordination
///
/// All operations maintain data integrity through validation, error handling,
/// and proper logging. External worker communication uses HttpClient with
/// error handling for offline scenarios.
/// </remarks>
/// <remarks>
/// Initializes a new instance of the ProfilesService with required dependencies.
/// </remarks>
/// <param name="repo">Repository for SlicerProfile CRUD operations</param>
/// <param name="logger">Unified logging service for diagnostic and error logs</param>
/// <param name="processProfileRepo">Repository for process profile operations</param>
/// <param name="machineProfileRepo">Repository for machine profile operations</param>
/// <param name="filamentProfileRepo">Repository for filament profile operations</param>
/// <param name="unitOfWork">Unit of work for coordinating database transactions</param>
/// <param name="catalogService">Service for manufacturer and printer model catalog lookups</param>
/// <param name="parsingService">Service for parsing and validating raw profile JSON</param>
/// <param name="slicerHubContext">SignalR hub context used to publish slicer-related notifications</param>
/// <param name="slicersService">Service for querying registered slicer workers</param>
/// <param name="aliasService">Service for resolving slicer profile model names to catalog PrinterModel IDs via aliases</param>
/// <exception cref="ArgumentNullException">Thrown if any required dependency is null</exception>
public class ProfilesService(
    IProfilesRepository repo,
    ILogger<ProfilesService> logger,
    IProcessProfileRepository processProfileRepo,
    IMachineProfileRepository machineProfileRepo,
    IFilamentProfileRepository filamentProfileRepo,
    IUnitOfWork unitOfWork,
    ICatalogService catalogService,
    IProfileParsingService parsingService,
    IHubContext<SlicerHub> slicerHubContext,
    ISlicersService slicersService,
    IPrinterModelAliasService aliasService) : IProfilesService
{
    private readonly IProfilesRepository _repo = repo ?? throw new ArgumentNullException(nameof(repo));
    private readonly ILogger<ProfilesService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly IHubContext<SlicerHub> _slicerHubContext = slicerHubContext ?? throw new ArgumentNullException(nameof(slicerHubContext));

    private readonly IProcessProfileRepository _processProfileRepo = processProfileRepo ?? throw new ArgumentNullException(nameof(processProfileRepo));
    private readonly IMachineProfileRepository _machineProfileRepo = machineProfileRepo ?? throw new ArgumentNullException(nameof(machineProfileRepo));
    private readonly IFilamentProfileRepository _filamentProfileRepo = filamentProfileRepo ?? throw new ArgumentNullException(nameof(filamentProfileRepo));
    private readonly IUnitOfWork _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
    private readonly ICatalogService _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
    private readonly ISlicersService _slicersService = slicersService ?? throw new ArgumentNullException(nameof(slicersService));
    private readonly IProfileParsingService _parsingService = parsingService ?? throw new ArgumentNullException(nameof(parsingService));
    private readonly IPrinterModelAliasService _aliasService = aliasService ?? throw new ArgumentNullException(nameof(aliasService));

    /// <summary>Shared options for case-insensitive JSON deserialization of worker responses.</summary>
    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Shared options for compact, case-insensitive JSON (re)serialization used for hashing/storage.</summary>
    private static readonly JsonSerializerOptions CaseInsensitiveCompactJsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = false };

    /// <summary>Insert attempts when a concurrent same-owner request takes the chosen promotion name (#3192).</summary>
    private const int MaxPromotionNameAttempts = 3;

    /// <summary>Highest <c>" (N)"</c> suffix tried when de-duplicating a promoted filament name (#3192).</summary>
    private const int MaxOwnedFilamentNameSuffix = 100;

    /// <summary>Matches the <c>FilamentProfile.Name</c> column length.</summary>
    private const int FilamentNameMaxLength = 255;

    /// <summary>
    /// Imports a process profile from raw slicer configuration JSON with deduplication and validation.
    /// </summary>
    /// <param name="req">The import request containing raw profile JSON, slicer type, and optional metadata</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A tuple containing:
    /// - dto: The imported ProcessProfileExtendedDto with full profile details and metadata
    /// - created: True if the profile is new; false if an existing profile was updated
    /// </returns>
    /// <remarks>
    /// This method performs comprehensive profile management:
    /// - Parses and validates raw JSON profile configuration
    /// - Extracts metadata (layer height, infill percentage, material type, quality)
    /// - Generates content hash for deduplication detection
    /// - Checks for existing profiles with same hash to prevent duplicates
    /// - Supports optional system profile override by administrators
    /// - Returns 201 Created for new profiles, 200 OK for updated existing profiles
    ///
    /// The method is idempotent: importing the same profile multiple times will update the existing one
    /// rather than creating duplicates (based on content hash).
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if request is null</exception>
    /// <exception cref="ArgumentException">Thrown if rawJson is missing or slicerType is invalid</exception>
    public async Task<(ProcessProfileExtendedDto Dto, bool Created)> ImportProfileAsync(ImportProcessProfileDto req, CancellationToken ct)
    {
        _logger.LogInformation("[ImportProfileAsync] Starting profile import with name: {ReqName}, slicerType: {ReqSlicerType}, allowSystemOverride: {ReqAllowSystemOverride}", LogSanitizer.Sanitize(req.Name), LogSanitizer.Sanitize(req.SlicerType), req.AllowSystemOverride);

        ArgumentNullException.ThrowIfNull(req);
        if (string.IsNullOrWhiteSpace(req.RawJson))
        {
            _logger.LogError("[ImportProfileAsync] Failed: rawJson is required");
            throw new ArgumentException("rawJson is required", nameof(req));
        }

        if (string.IsNullOrWhiteSpace(req.SlicerType) || !Enum.TryParse(req.SlicerType, true, out SlicerType slicerType))
        {
            _logger.LogError("[ImportProfileAsync] Failed: Invalid slicerType '{ReqSlicerType}'", LogSanitizer.Sanitize(req.SlicerType));
            throw new ArgumentException("Invalid slicerType", nameof(req));
        }

        (string? sanitizedRaw, string? settingsJson, string? hash) = _parsingService.ParseAndPrepare(req.RawJson);
        int settingsLength = settingsJson?.Length ?? 0;
        _logger.LogDebug("[ImportProfileAsync] Profile parsed successfully. Hash: {Hash}, SettingsJson length: {SettingsLength}", hash, settingsLength);

        // Attempt to derive basic fields from metadata
        double layerHeight = 0.2;
        int infillPct = 20;
        string material = "PLA";
        string quality = "Standard";
        int nozzleTemperature = 210;
        int bedTemperature = 60;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(settingsJson ?? "{}");
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("layerHeight", out JsonElement lh) && lh.TryGetDouble(out double lhVal))
            {
                layerHeight = lhVal;
            }

            if (root.TryGetProperty("infillPercentage", out JsonElement inf) && inf.TryGetInt32(out int infVal))
            {
                infillPct = infVal;
            }

            if (root.TryGetProperty("material", out JsonElement mat) && mat.ValueKind == JsonValueKind.String)
            {
                material = mat.GetString() ?? material;
            }

            if (root.TryGetProperty("quality", out JsonElement q) && q.ValueKind == JsonValueKind.String)
            {
                quality = q.GetString() ?? quality;
            }

            if (root.TryGetProperty("nozzleTemperature", out JsonElement nozzleTemp) && nozzleTemp.TryGetInt32(out int nozzleTempVal))
            {
                nozzleTemperature = nozzleTempVal;
            }

            if (root.TryGetProperty("bedTemperature", out JsonElement bedTemp) && bedTemp.TryGetInt32(out int bedTempVal))
            {
                bedTemperature = bedTempVal;
            }

            _logger.LogDebug("[ImportProfileAsync] Metadata extracted: layerHeight={LayerHeight}, infillPct={InfillPct}, material={Material}, quality={Quality}", layerHeight, infillPct, material, quality);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[ImportProfileAsync] Failed to extract metadata: {ExMessage}. Using defaults.", ex.Message);
        }

        // Map quality
        ProfileQuality qualEnum = Enum.TryParse(quality, true, out ProfileQuality qParsed) ? qParsed : ProfileQuality.Standard;

        ProcessProfile imported = new ProcessProfile
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(req.Name) ? $"{material} - {qualEnum} ({layerHeight}mm)" : req.Name.Trim(),
            Description = req.Description,
            SlicerType = slicerType,
            RawJson = sanitizedRaw,
            SettingsJson = settingsJson,
            Hash = hash,
            Material = material,
            NozzleTemperature = nozzleTemperature,
            BedTemperature = bedTemperature,
            IsSystem = false,
            IsDefault = req.SetDefault,
            IsPublic = req.IsPublic,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _logger.LogDebug("[ImportProfileAsync] Attempting to persist profile: {ImportedName} (ID: {ImportedId})", LogSanitizer.Sanitize(imported.Name), imported.Id);
        ProcessProfile saved = await _processProfileRepo.AddOrUpdateFromImportAsync(imported, allowSystemOverride: req.AllowSystemOverride, ct);
        bool created = saved.Id == imported.Id;

        if (created)
        {
            _logger.LogInformation("[ImportProfileAsync] New profile created successfully: {SavedName} (ID: {SavedId})", LogSanitizer.Sanitize(saved.Name), saved.Id);
        }
        else
        {
            _logger.LogInformation("[ImportProfileAsync] Existing profile updated: {SavedName} (ID: {SavedId})", LogSanitizer.Sanitize(saved.Name), saved.Id);
        }

        Dictionary<string, object?> metadata = new(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(saved.SettingsJson))
        {
            try
            {
                Dictionary<string, object?>? parsed = JsonSerializer.Deserialize<Dictionary<string, object?>>(saved.SettingsJson);
                if (parsed != null)
                {
                    foreach ((string key, object? value) in parsed)
                    {
                        metadata[key] = value;
                    }
                }
            }
            catch
            {
            }
        }

        ProcessProfileExtendedDto dto = new ProcessProfileExtendedDto
        {
            Id = saved.Id,
            Name = saved.Name,
            Description = saved.Description,
            SlicerType = saved.SlicerType.ToString(),
            LayerHeight = saved.LayerHeight,
            InfillPercentage = saved.InfillPercentage,
            PrintSpeed = saved.PrintSpeed,
            EnableSupports = saved.EnableSupports,
            Quality = saved.Quality.ToString(),
            IsDefault = saved.IsDefault,
            IsPublic = saved.IsPublic,
            IsSystem = saved.IsSystem,
            Hash = saved.Hash ?? string.Empty,
            CreatedAt = saved.CreatedAt,
            UpdatedAt = saved.UpdatedAt,
            Metadata = metadata
        };

        return (dto, created);
    }

    /// <summary>
    /// Exports the raw slicer configuration JSON for a stored profile with full metadata.
    /// </summary>
    /// <param name="id">The unique identifier of the process profile to export</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A ProcessProfileExportDto containing the raw JSON and all metadata fields for reimport,
    /// or null if the profile does not exist.
    /// </returns>
    /// <remarks>
    /// This method retrieves a profile and returns its complete configuration including:
    /// - Raw slicer JSON for reimport to other farm instances
    /// - Extracted metadata (layer height, infill, material, quality)
    /// - Profile creation timestamp and version information
    /// - Hash for integrity verification
    ///
    /// The exported profile can be reimported into another PrintFarmer instance using ImportProfileAsync.
    /// Exports include all data necessary to recreate the profile in another installation.
    /// </remarks>
    public async Task<ProcessProfileExportDto?> ExportProfileAsync(Guid id, CancellationToken ct)
    {
        _logger.LogInformation("[ExportProfileAsync] Exporting profile with ID: {Id}", id);
        ProcessProfile? profile = await _processProfileRepo.GetByIdAsync(id, ct);
        if (profile is null)
        {
            _logger.LogWarning("[ExportProfileAsync] Profile not found for export with ID: {Id}", id);
            return null;
        }

        _logger.LogDebug("[ExportProfileAsync] Found profile: {ProfileName}, parsing settings...", profile.Name);
        Dictionary<string, object?> settingsDict = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(profile.SettingsJson ?? "{}");
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                settingsDict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number => prop.Value.TryGetInt64(out long l) ? l : (prop.Value.TryGetDouble(out double d) ? d : null),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
            }

            string keysJoined = string.Join(", ", settingsDict.Keys);
            _logger.LogDebug("[ExportProfileAsync] Settings parsed successfully. Keys: {Keys}", keysJoined);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[ExportProfileAsync] Failed to parse metadata: {ExMessage}", ex.Message);
        }

        _logger.LogInformation("[ExportProfileAsync] Successfully exported profile: {ProfileName}", profile.Name);
        return new ProcessProfileExportDto
        {
            Id = profile.Id,
            Name = profile.Name,
            SlicerType = profile.SlicerType.ToString(),
            Hash = profile.Hash ?? string.Empty,
            RawJson = profile.RawJson ?? string.Empty,
            Metadata = settingsDict
        };
    }

    /// <summary>
    /// Sets a process profile as the default for system-wide usage in slicing jobs.
    /// </summary>
    /// <param name="id">The unique identifier of the profile to set as default</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>True if the operation was successful; false if the profile does not exist</returns>
    /// <remarks>
    /// This method marks a profile as the default choice for new slicing jobs.
    /// When no specific profile is selected, the default profile is automatically used.
    /// Only one profile per slicer type can be marked as default at a time.
    ///
    /// Setting a new default automatically unsets the previous default for the same slicer type.
    /// Default profile changes are logged for audit trails and change tracking.
    /// </remarks>
    public async Task<bool> SetDefaultProfileAsync(Guid id, CancellationToken ct)
    {
        _logger.LogInformation("[SetDefaultProfileAsync] Setting default profile with ID: {Id}", id);
        ProcessProfile? profile = await _processProfileRepo.GetByIdAsync(id, ct);
        if (profile is null)
        {
            _logger.LogError("[SetDefaultProfileAsync] Profile not found with ID: {Id}", id);
            return false;
        }

        _logger.LogDebug("[SetDefaultProfileAsync] Found profile: {ProfileName}, SlicerType: {ProfileSlicerType}", profile.Name, profile.SlicerType);
        await _processProfileRepo.SetDefaultAsync(profile, profile.CreatedByUserId, ct);
        _logger.LogInformation("[SetDefaultProfileAsync] Successfully set default profile: {ProfileName}", profile.Name);
        return true;
    }

    /// <summary>
    /// Retrieves all available profiles organized by type with full extended details.
    /// </summary>
    /// <param name="viewer">Caller whose visibility scope filters private process, filament, and machine profiles (issues #3174, #3180)</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// An ExtendedProfilesResponseDto containing:
    /// - ProcessProfiles: All process/quality profiles grouped by manufacturer
    /// - FilamentProfiles: All filament/material profiles grouped by manufacturer
    /// - MachineProfiles: All machine/hardware profiles grouped by manufacturer
    /// </returns>
    /// <remarks>
    /// This method provides the most comprehensive view of available profiles, organized by type.
    /// It includes both system-provided and user-created profiles, with manufacturer-based grouping.
    ///
    /// This is primarily used for UI components that need to display all available profile options
    /// organized by category and manufacturer.
    /// </remarks>
    public async Task<ExtendedProfilesResponseDto> ListExtendedAsync(ProfileViewer viewer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        _logger.LogInformation("[ListExtendedAsync] Retrieving all extended profiles");
        List<ProcessProfileListItemDto> processProfiles = new();
        List<FilamentProfileListItemDto> filamentProfiles = new();
        List<MachineProfileListItemDto> machineProfiles = new();

        List<ProcessProfile> processProfileEntities = (await _processProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct))
            .Where(viewer.CanView)
            .ToList();
        _logger.LogDebug("[ListExtendedAsync] Found {ProcessProfileEntitiesCount} visible process profiles for OrcaSlicer", processProfileEntities.Count);
        foreach (ProcessProfile p in processProfileEntities)
        {
            processProfiles.Add(new ProcessProfileListItemDto
            {
                Id = p.Id,
                Name = p.Name,
                SlicerType = p.SlicerType.ToString(),
                Quality = p.Quality.ToString(),
                LayerHeight = p.LayerHeight,
                InfillPercentage = p.InfillPercentage,
                IsDefault = p.IsDefault,
                IsSystem = p.IsSystem,
                IsPublic = p.IsPublic,
                Hash = p.Hash ?? string.Empty
            });
        }

        IEnumerable<FilamentProfile> filamentProfileEntities = (await _filamentProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct))
            .Where(viewer.CanView);
        foreach (FilamentProfile p in filamentProfileEntities)
        {
            filamentProfiles.Add(new FilamentProfileListItemDto
            {
                Id = p.Id,
                Name = p.Name,
                SlicerType = p.SlicerType.ToString(),
                Material = p.Material ?? string.Empty,
                NozzleTemperature = p.NozzleTemperature,
                BedTemperature = p.BedTemperature,
                PrintSpeed = p.PrintSpeed,
                IsDefault = p.IsDefault,
                IsSystem = p.IsSystem,
                IsPublic = p.IsPublic,
                Hash = p.Hash ?? string.Empty
            });
        }

        IEnumerable<MachineProfile> machineProfileEntities = (await _machineProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct))
            .Where(viewer.CanView);
        foreach (MachineProfile p in machineProfileEntities)
        {
            (double? nozzleDiameter, string? printerVariant) = ExtractNozzleDiameterAndVariant(p.SettingsJson, p.RawJson);
            machineProfiles.Add(new MachineProfileListItemDto
            {
                Id = p.Id,
                Name = p.Name,
                SlicerType = p.SlicerType.ToString(),
                Manufacturer = p.Manufacturer ?? string.Empty,
                NozzleDiameter = nozzleDiameter,
                PrinterVariant = printerVariant,
                IsDefault = p.IsDefault,
                IsSystem = p.IsSystem,
                IsPublic = p.IsPublic,
                Hash = p.Hash ?? string.Empty
            });
        }

        return new ExtendedProfilesResponseDto
        {
            ProcessProfiles = processProfiles,
            FilamentProfiles = filamentProfiles,
            MachineProfiles = machineProfiles
        };
    }

    /// <summary>
    /// Recovers the <c>NozzleDiameter</c> and <c>PrinterVariant</c> values (#1779) for a machine
    /// profile from its stored settings JSON. These fields are not dedicated <see cref="MachineProfile"/>
    /// columns, but are already preserved verbatim (PascalCase, per <see cref="MachineProfileDto"/>)
    /// inside <see cref="MachineProfile.SettingsJson"/> (falling back to <see cref="MachineProfile.RawJson"/>)
    /// by <see cref="IProfileParsingService.ParseAndPrepare"/>, so no schema migration is required.
    /// Property lookup is case-insensitive; malformed/missing JSON yields (null, null) rather than throwing.
    /// </summary>
    private static (double? NozzleDiameter, string? PrinterVariant) ExtractNozzleDiameterAndVariant(string? settingsJson, string? rawJson)
    {
        string? json = !string.IsNullOrWhiteSpace(settingsJson) ? settingsJson : rawJson;
        if (string.IsNullOrWhiteSpace(json))
        {
            return (null, null);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            double? nozzleDiameter = null;
            string? printerVariant = null;

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (nozzleDiameter is null && string.Equals(prop.Name, "NozzleDiameter", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out double numeric))
                    {
                        nozzleDiameter = numeric;
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String &&
                        double.TryParse(prop.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    {
                        nozzleDiameter = parsed;
                    }
                }
                else if (printerVariant is null && string.Equals(prop.Name, "PrinterVariant", StringComparison.OrdinalIgnoreCase))
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        printerVariant = prop.Value.GetString();
                    }
                }
            }

            return (nozzleDiameter, printerVariant);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Retrieves profiles organized in a hierarchical structure by manufacturer and machine model.
    /// </summary>
    /// <param name="manufacturer">Optional filter to retrieve only profiles for a specific manufacturer</param>
    /// <param name="machineProfileId">Optional filter to retrieve only profiles compatible with a specific machine</param>
    /// <param name="viewer">Caller whose visibility scope filters private process, filament, and machine profiles (issues #3174, #3180)</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A HierarchicalProfilesResponseDto containing profiles organized as:
    /// Manufacturer → Machine Model → (Machine Profile + Compatible Filament/Process Profiles)
    /// </returns>
    /// <remarks>
    /// This method provides a hierarchical view of profiles that reflects the real-world organization:
    /// - Top level: Manufacturer (e.g., "Prusa", "MK4")
    /// - Second level: Model (e.g., "Prusa CORE One", "Prusa Mk4S")
    /// - Third level: Individual profiles with compatibility information
    ///
    /// Both filters are optional and work together with AND logic:
    /// - If manufacturer is specified: Returns only that manufacturer's profiles
    /// - If machineProfileId is specified: Returns only compatible profiles for that machine
    /// - If both are specified: Both filters apply
    /// - If neither is specified: Returns all profiles in hierarchy
    /// </remarks>
    public async Task<HierarchicalProfilesResponseDto> ListHierarchyAsync(string? manufacturer, Guid? machineProfileId, ProfileViewer viewer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        string? manufacturerFilter = string.IsNullOrWhiteSpace(manufacturer) ? null : manufacturer.Trim();

        // Return all profiles (system + custom) the caller may see from database for browsing
        List<MachineProfile> machineProfilesAll = (await _machineProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct))
            .Where(viewer.CanView)
            .ToList();

        MachineProfile? selectedMachine = null;
        if (machineProfileId.HasValue)
        {
            selectedMachine = machineProfilesAll.FirstOrDefault(m => m.Id == machineProfileId.Value)
                ?? await _machineProfileRepo.GetByIdAsync(machineProfileId.Value, ct);

            // Another user's private machine is reported exactly like a missing one so its existence is not disclosed (#3180).
            if (selectedMachine is null || !viewer.CanView(selectedMachine))
            {
                throw new KeyNotFoundException($"Machine profile {machineProfileId.Value} not found");
            }

            if (string.IsNullOrWhiteSpace(manufacturerFilter))
            {
                manufacturerFilter = selectedMachine.Manufacturer;
            }
            else if (!string.Equals(selectedMachine.Manufacturer, manufacturerFilter, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("machineProfileId does not belong to the specified manufacturer");
            }
        }

        IEnumerable<MachineProfile> machineProfilesFiltered = machineProfilesAll;
        if (!string.IsNullOrWhiteSpace(manufacturerFilter))
        {
            machineProfilesFiltered = machineProfilesFiltered.Where(m => string.Equals(m.Manufacturer, manufacturerFilter, StringComparison.OrdinalIgnoreCase));
        }

        Guid? modelFilter = selectedMachine?.PrinterModelId;
        if (modelFilter.HasValue)
        {
            machineProfilesFiltered = machineProfilesFiltered.Where(m => m.PrinterModelId == modelFilter);
        }

        List<MachineProfile> machineProfiles = machineProfilesFiltered
            .OrderBy(m => m.Manufacturer)
            .ThenBy(m => m.Name)
            .ToList();

        // Return all profiles (system + custom) from database for browsing
        IReadOnlyList<ProcessProfile> processProfilesAll = await _processProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);
        IEnumerable<ProcessProfile> processProfilesFiltered = processProfilesAll.Where(viewer.CanView);

        // If a specific machine profile is selected, filter by CompatiblePrinters field
        // This ensures "Qidi X-Plus 4 0.4 nozzle" only shows profiles with compatible_printers containing that exact machine name
        // Profiles without CompatiblePrinters are excluded - only show explicitly compatible profiles
        if (selectedMachine != null && !string.IsNullOrWhiteSpace(selectedMachine.Name))
        {
            processProfilesFiltered = processProfilesFiltered.Where(p =>
                !string.IsNullOrWhiteSpace(p.CompatiblePrinters) &&
                p.CompatiblePrinters.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Any(cp => string.Equals(cp.Trim(), selectedMachine.Name, StringComparison.OrdinalIgnoreCase)));
        }
        else if (modelFilter.HasValue)
        {
            processProfilesFiltered = processProfilesFiltered.Where(p => p.PrinterModelId == modelFilter || p.PrinterModelId == null);
        }
        else if (machineProfiles.Count > 0)
        {
            HashSet<Guid> modelIds = machineProfiles.Where(m => m.PrinterModelId.HasValue).Select(m => m.PrinterModelId!.Value).ToHashSet();
            if (modelIds.Count > 0)
            {
                processProfilesFiltered = processProfilesFiltered.Where(p => p.PrinterModelId == null || (p.PrinterModelId.HasValue && modelIds.Contains(p.PrinterModelId.Value)));
            }
        }

        List<ProcessProfile> processProfiles = processProfilesFiltered.OrderBy(p => p.Name).ToList();

        // Return all profiles (system + custom) from database for browsing
        IReadOnlyList<FilamentProfile> filamentProfilesAll = await _filamentProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);
        IEnumerable<FilamentProfile> filamentProfilesFiltered = filamentProfilesAll.Where(viewer.CanView);

        // Filter filaments by CompatiblePrinters if a specific machine is selected
        // Profiles without CompatiblePrinters are excluded - only show explicitly compatible profiles
        if (selectedMachine != null && !string.IsNullOrWhiteSpace(selectedMachine.Name))
        {
            filamentProfilesFiltered = filamentProfilesFiltered.Where(f =>
                !string.IsNullOrWhiteSpace(f.CompatiblePrinters) &&
                f.CompatiblePrinters.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Any(cp => string.Equals(cp.Trim(), selectedMachine.Name, StringComparison.OrdinalIgnoreCase)));
        }
        else if (!string.IsNullOrWhiteSpace(manufacturerFilter))
        {
            filamentProfilesFiltered = filamentProfilesFiltered.Where(f => string.Equals(f.Manufacturer, manufacturerFilter, StringComparison.OrdinalIgnoreCase));
        }

        List<FilamentProfile> filamentProfiles = filamentProfilesFiltered
            .OrderBy(f => f.Material)
            .ThenBy(f => f.Name)
            .ToList();

        // Catalog lookups for model display names
        Dictionary<Guid, string> manufacturerNameById = new();
        Dictionary<Guid, Guid> manufacturerIdByModelId = new();
        Dictionary<Guid, string> modelNameById = new();

        try
        {
            (IReadOnlyList<ManufacturerDto> list, _) = await _catalogService.GetManufacturersAsync(ct);
            foreach (ManufacturerDto m in list)
            {
                manufacturerNameById[m.Id] = m.Name;
            }

            if (!string.IsNullOrWhiteSpace(manufacturerFilter))
            {
                ManufacturerDto? match = list.FirstOrDefault(m => string.Equals(m.Name, manufacturerFilter, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    (IReadOnlyList<PrinterModelDto> models, _) = await _catalogService.GetModelsAsync(match.Id, ct);
                    foreach (PrinterModelDto model in models)
                    {
                        modelNameById[model.Id] = model.Name;
                        manufacturerIdByModelId[model.Id] = match.Id;
                    }
                }
            }
            else
            {
                HashSet<Guid> neededModelIds = machineProfiles.Where(m => m.PrinterModelId.HasValue).Select(m => m.PrinterModelId!.Value).ToHashSet();
                foreach (Guid modelId in neededModelIds)
                {
                    PrinterModelDto? model = await _catalogService.GetModelByIdAsync(modelId, ct);
                    if (model != null)
                    {
                        modelNameById[model.Id] = model.Name;
                        manufacturerIdByModelId[model.Id] = model.ManufacturerId;
                    }
                }
            }
        }
        catch
        {
        }

        HierarchicalProfilesResponseDto response = new();

        List<MachineProfileListItemDto> machineDtos = machineProfiles.Select(p => new MachineProfileListItemDto
        {
            Id = p.Id,
            Name = p.Name,
            SlicerType = p.SlicerType.ToString(),
            Manufacturer = p.Manufacturer ?? string.Empty,
            IsDefault = p.IsDefault,
            IsSystem = p.IsSystem,
            IsPublic = p.IsPublic,
            Hash = p.Hash ?? string.Empty
        }).ToList();

        List<ProcessProfileListItemDto> processDtos = processProfiles.Select(p => new ProcessProfileListItemDto
        {
            Id = p.Id,
            Name = p.Name,
            SlicerType = p.SlicerType.ToString(),
            Quality = p.Quality.ToString(),
            LayerHeight = p.LayerHeight,
            InfillPercentage = p.InfillPercentage,
            IsDefault = p.IsDefault,
            IsSystem = p.IsSystem,
            IsPublic = p.IsPublic,
            Hash = p.Hash ?? string.Empty
        }).ToList();

        List<FilamentProfileListItemDto> filamentDtos = filamentProfiles.Select(p => new FilamentProfileListItemDto
        {
            Id = p.Id,
            Name = p.Name,
            SlicerType = p.SlicerType.ToString(),
            Material = p.Material ?? string.Empty,
            NozzleTemperature = p.NozzleTemperature,
            BedTemperature = p.BedTemperature,
            PrintSpeed = p.PrintSpeed,
            IsDefault = p.IsDefault,
            IsSystem = p.IsSystem,
            IsPublic = p.IsPublic,
            Hash = p.Hash ?? string.Empty
        }).ToList();

        Dictionary<Guid, List<MachineProfileListItemDto>> machinesByModelId = new();
        HashSet<Guid> linkedProfileIds = new();
        foreach (MachineProfileListItemDto m in machineDtos)
        {
            MachineProfile? entity = machineProfiles.FirstOrDefault(x => x.Id == m.Id);
            if (entity?.PrinterModelId is not Guid pmid)
            {
                continue;
            }

            linkedProfileIds.Add(m.Id);

            if (!machinesByModelId.TryGetValue(pmid, out List<MachineProfileListItemDto>? list))
            {
                list = [];
                machinesByModelId[pmid] = list;
            }

            list.Add(m);
        }

        foreach ((Guid modelId, List<MachineProfileListItemDto> modelMachines) in machinesByModelId)
        {
            string manufacturerName = manufacturerFilter ?? modelMachines[0].Manufacturer;
            if (string.IsNullOrWhiteSpace(manufacturerName) && manufacturerIdByModelId.TryGetValue(modelId, out Guid mid) && manufacturerNameById.TryGetValue(mid, out string? mName) && !string.IsNullOrWhiteSpace(mName))
            {
                manufacturerName = mName;
            }

            if (string.IsNullOrWhiteSpace(manufacturerName))
            {
                manufacturerName = "Unknown";
            }

            if (!response.ByHierarchy.TryGetValue(manufacturerName, out HierarchicalManufacturerProfilesDto? mfgDto))
            {
                mfgDto = new HierarchicalManufacturerProfilesDto
                {
                    Name = manufacturerName,
                    Models = new Dictionary<string, HierarchicalPrinterModelProfilesDto>()
                };
                response.ByHierarchy[manufacturerName] = mfgDto;
            }

            string modelName = modelNameById.TryGetValue(modelId, out string? n) ? n : modelMachines[0].Name;

            List<ProcessProfileListItemDto> modelProcesses = processDtos
                .Where(p =>
                {
                    ProcessProfile? ent = processProfiles.FirstOrDefault(x => x.Id == p.Id);
                    return ent?.PrinterModelId == modelId;
                })
                .ToList();

            List<FilamentProfileListItemDto> modelFilaments = filamentDtos;

            string modelKey = modelId.ToString();
            mfgDto.Models[modelKey] = new HierarchicalPrinterModelProfilesDto
            {
                Name = modelName,
                ModelId = modelKey,
                MachineProfiles = modelMachines,
                ProcessProfiles = modelProcesses,
                FilamentProfiles = modelFilaments
            };
        }

        // Second pass: profiles WITHOUT PrinterModelId, grouped by Manufacturer string
        List<MachineProfileListItemDto> unlinkedDtos = machineDtos.Where(m => !linkedProfileIds.Contains(m.Id)).ToList();
        foreach (IGrouping<string, MachineProfileListItemDto> mfgGroup in unlinkedDtos.GroupBy(m => m.Manufacturer ?? string.Empty))
        {
            string manufacturerName = string.IsNullOrWhiteSpace(mfgGroup.Key) ? "Unknown" : mfgGroup.Key;

            if (!response.ByHierarchy.TryGetValue(manufacturerName, out HierarchicalManufacturerProfilesDto? mfgDto))
            {
                mfgDto = new HierarchicalManufacturerProfilesDto
                {
                    Name = manufacturerName,
                    Models = new Dictionary<string, HierarchicalPrinterModelProfilesDto>()
                };
                response.ByHierarchy[manufacturerName] = mfgDto;
            }

            // Each unlinked profile becomes its own model entry keyed by profile ID
            foreach (MachineProfileListItemDto mp in mfgGroup)
            {
                string profileKey = mp.Id.ToString();
                mfgDto.Models[profileKey] = new HierarchicalPrinterModelProfilesDto
                {
                    Name = mp.Name,
                    ModelId = profileKey,
                    MachineProfiles = [mp],
                    ProcessProfiles = processDtos
                        .Where(p =>
                        {
                            ProcessProfile? ent = processProfiles.FirstOrDefault(x => x.Id == p.Id);
                            return ent?.PrinterModelId is null;
                        })
                        .ToList(),
                    FilamentProfiles = filamentDtos
                };
            }
        }

        foreach (IGrouping<string, MachineProfileListItemDto> g in machineDtos.GroupBy(m => m.Manufacturer ?? string.Empty))
        {
            string key = string.IsNullOrWhiteSpace(g.Key) ? "Unknown" : g.Key;
            response.MachineProfiles[key] = g.ToList();
        }

        foreach (IGrouping<string, FilamentProfileListItemDto> g in filamentDtos.GroupBy(_ => manufacturerFilter ?? "All"))
        {
            response.FilamentProfiles[g.Key] = g.ToList();
        }

        foreach (IGrouping<string, ProcessProfileListItemDto> g in processDtos.GroupBy(_ => manufacturerFilter ?? "All"))
        {
            response.ProcessProfiles[g.Key] = g.ToList();
        }

        return response;
    }

    /// <summary>
    /// Retrieves all system-provided OrcaSlicer profiles from the database.
    /// </summary>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A read-only list of SlicerProfileListItemDto containing all system OrcaSlicer profiles
    /// with their IDs, names, slicer type, and quality level.
    /// </returns>
    /// <remarks>
    /// System profiles are pre-configured profiles provided by PrintFarmer for OrcaSlicer.
    /// These are typically optimized profiles for common printer models and materials.
    ///
    /// This method is used for:
    /// - Listing available profiles to users for printer assignment
    /// - Bulk import operations
    /// - Default profile selection
    /// - Profile availability checking
    ///
    /// Results are typically cached and refreshed via SeedSystemProfilesFromWorkerAsync.
    /// </remarks>
    public async Task<IReadOnlyList<SlicerProfileListItemDto>> ListSystemOrcaProfilesAsync(CancellationToken ct)
    {
        _logger.LogInformation("[ListSystemOrcaProfilesAsync] Listing all system OrcaSlicer profiles");
        IReadOnlyList<ProcessProfile> profiles = await _processProfileRepo.GetSystemOrcaProfilesAsync(ct);
        _logger.LogDebug("[ListSystemOrcaProfilesAsync] Found {ProfilesCount} system OrcaSlicer profiles", profiles.Count);
        var result = profiles.Select(p => new SlicerProfileListItemDto
        {
            Id = p.Id,
            Name = p.Name,
            SlicerType = p.SlicerType.ToString(),
            Quality = p.Quality.ToString(),
            LayerHeight = p.LayerHeight,
            InfillPercentage = p.InfillPercentage,
            IsSystem = p.IsSystem,
            IsDefault = p.IsDefault,
            IsPublic = p.IsPublic,
            Hash = p.Hash ?? string.Empty,
        }).ToList();
        _logger.LogInformation("[ListSystemOrcaProfilesAsync] Returning {ResultCount} system profiles", result.Count);
        return result;
    }

    #region Profile Import Helpers

    /// <summary>
    /// Fetches all profiles from the OrcaSlicer worker service.
    /// </summary>
    private async Task<(AllProfilesResponseDto? Profiles, string? OrcaVersion, string WorkerUrl)> FetchProfilesFromWorkerAsync(HttpClient httpClient, CancellationToken ct)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync();
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string? orcaVersion = await TryGetOrcaVersionAsync(httpClient, workerUrl, ct);

        HttpResponseMessage response = await httpClient.GetAsync($"{workerUrl}/api/profiles", ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}");
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        AllProfilesResponseDto? allProfiles = JsonSerializer.Deserialize<AllProfilesResponseDto>(json, CaseInsensitiveJsonOptions);

        return (allProfiles, orcaVersion, workerUrl);
    }

    /// <summary>
    /// Persists a machine profile to the database and reports whether it was created, linked, or skipped.
    /// </summary>
    private async Task<SelectiveProfileImportOutcome> PersistMachineProfileAsync(
        MachineProfileDto machineProfile,
        string manufacturerName,
        string modelDisplayName,
        Guid? printerModelId,
        string? orcaVersion,
        bool checkDuplicates,
        CancellationToken ct,
        bool attributeToCatalogManufacturer = false)
    {
        string profileJson = JsonSerializer.Serialize(machineProfile, CaseInsensitiveCompactJsonOptions);
        (string sanitizedRaw, string settingsJson, string profileHash) = _parsingService.ParseAndPrepare(profileJson);

        // A lost conditional link means another writer changed the row after we read it; re-read
        // and reclassify once so the outcome reflects the committed state (#4377).
        const int maxDuplicateCheckAttempts = 2;
        for (int attempt = 1; checkDuplicates && attempt <= maxDuplicateCheckAttempts; attempt++)
        {
            MachineProfile? existingProfile = await _machineProfileRepo.GetByHashAsync(profileHash, ct);
            if (existingProfile is null || !existingProfile.IsSystem || existingProfile.SlicerType != SlicerType.OrcaSlicer)
            {
                // System machine names are unique too, and the same worker profile can be stored
                // with a different hash (e.g. seeded from another serialization). Treat that row as
                // the duplicate instead of letting the insert violate the unowned name index (#3839),
                // but only when its settings are equivalent; a same-named row with different settings
                // is a conflict and is left untouched.
                existingProfile = string.IsNullOrEmpty(machineProfile.Name)
                    ? null
                    : await _machineProfileRepo.GetUnownedByNameAsync(machineProfile.Name, SlicerType.OrcaSlicer, ct);
                if (existingProfile != null &&
                    existingProfile.IsSystem &&
                    existingProfile.SlicerType == SlicerType.OrcaSlicer &&
                    !IsEquivalentMachineProfile(existingProfile, sanitizedRaw))
                {
                    _logger.LogWarning(
                        "Not importing machine profile '{MachineProfileName}': stored profile {ExistingProfileId} has the same name but different settings",
                        machineProfile.Name,
                        existingProfile.Id);
                    return SelectiveProfileImportOutcome.ConflictsWithExistingProfile;
                }
            }

            if (existingProfile != null && existingProfile.IsSystem && existingProfile.SlicerType == SlicerType.OrcaSlicer)
            {
                // If the existing profile doesn't have a PrinterModelId but we have one, update it
                // This links the profile to the printer model the user is importing for
                if (printerModelId.HasValue && !existingProfile.PrinterModelId.HasValue)
                {
                    bool linked = await _machineProfileRepo.TryLinkToPrinterModelAsync(
                        existingProfile.Id,
                        existingProfile.Hash,
                        printerModelId.Value,
                        DateTime.UtcNow,
                        ct);
                    if (linked)
                    {
                        _logger.LogDebug("Updated existing machine profile '{ExistingProfileName}' with PrinterModelId {PrinterModelId}", existingProfile.Name, printerModelId);
                        return SelectiveProfileImportOutcome.LinkedToModel;
                    }

                    if (attempt == maxDuplicateCheckAttempts)
                    {
                        _logger.LogWarning(
                            "Not importing machine profile '{MachineProfileName}': stored profile {ExistingProfileId} kept changing while linking it to PrinterModelId {PrinterModelId}",
                            machineProfile.Name,
                            existingProfile.Id,
                            printerModelId);
                        return SelectiveProfileImportOutcome.ConflictsWithExistingProfile;
                    }

                    _logger.LogInformation(
                        "Machine profile {ExistingProfileId} changed while linking it to PrinterModelId {PrinterModelId}; re-reading",
                        existingProfile.Id,
                        printerModelId);
                    continue;
                }

                return printerModelId.HasValue && existingProfile.PrinterModelId != printerModelId
                    ? SelectiveProfileImportOutcome.OwnedByOtherModel
                    : SelectiveProfileImportOutcome.AlreadyImported;
            }

            break;
        }

        MachineProfile systemProfile = new MachineProfile
        {
            Id = Guid.NewGuid(),
            Name = machineProfile.Name ?? string.Empty,
            Manufacturer = attributeToCatalogManufacturer ? manufacturerName : machineProfile.Manufacturer ?? manufacturerName,
            Description = $"OrcaSlicer machine profile for {modelDisplayName}",
            SlicerType = SlicerType.OrcaSlicer,
            SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
            ProfileFormat = CalibrationContractConstants.ProfileFormat,
            PrinterModelId = printerModelId,
            IsSystem = true,
            IsPublic = true,
            Hash = profileHash,
            RawJson = sanitizedRaw,
            SettingsJson = settingsJson,
            SlicerVersion = orcaVersion,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _machineProfileRepo.AddAsync(systemProfile, ct);
        return SelectiveProfileImportOutcome.Created;
    }

    /// <summary>
    /// True when a stored machine profile carries the same settings as an incoming worker profile.
    /// The stored raw JSON is re-serialized through <see cref="MachineProfileDto"/> and the import
    /// canonicalization, then both sides are compared with object keys sorted recursively (array
    /// order preserved), so rows seeded with another serialization of the same profile, including
    /// reordered nested settings, still match (VSQ-4350-05).
    /// Unreadable or missing raw JSON is never treated as equivalent, and neither is JSON that
    /// repeats a property name: deserializing it keeps only one of the repeated values, so the
    /// comparison would not see the settings that were actually stored.
    /// </summary>
    private bool IsEquivalentMachineProfile(MachineProfile storedProfile, string incomingSanitizedJson)
    {
        if (string.IsNullOrWhiteSpace(storedProfile.RawJson) ||
            HasDuplicatePropertyNames(storedProfile.RawJson) ||
            HasDuplicatePropertyNames(incomingSanitizedJson))
        {
            return false;
        }

        MachineProfileDto? storedDto;
        try
        {
            storedDto = JsonSerializer.Deserialize<MachineProfileDto>(storedProfile.RawJson, CaseInsensitiveCompactJsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (storedDto is null)
        {
            return false;
        }

        string storedSanitizedJson = _parsingService.ParseAndPrepare(
            JsonSerializer.Serialize(storedDto, CaseInsensitiveCompactJsonOptions)).SanitizedRawJson;
        string? storedCanonical = ToKeySortedJson(storedSanitizedJson);
        string? incomingCanonical = ToKeySortedJson(incomingSanitizedJson);
        return storedCanonical is not null &&
            string.Equals(storedCanonical, incomingCanonical, StringComparison.Ordinal);
    }

    /// <summary>
    /// True when any object in <paramref name="json"/> repeats a property name, or when the JSON
    /// can't be read. Root names are compared case-insensitively because
    /// <see cref="MachineProfileDto"/> binds them that way; nested names, including settings
    /// keys, are compared ordinally.
    /// </summary>
    private static bool HasDuplicatePropertyNames(string json)
    {
        Utf8JsonReader reader = new(Encoding.UTF8.GetBytes(json));
        Stack<HashSet<string>> openObjects = new();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        openObjects.Push(new HashSet<string>(
                            reader.CurrentDepth == 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        openObjects.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        if (!openObjects.Peek().Add(reader.GetString()!))
                        {
                            return true;
                        }

                        break;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // GetString throws InvalidOperationException for names with invalid UTF-16 escapes.
            return true;
        }

        return false;
    }

    /// <summary>
    /// Re-serializes JSON with every object's keys sorted ordinally at all depths; array element
    /// order is significant and kept. Returns <c>null</c> for unparseable input.
    /// </summary>
    private static string? ToKeySortedJson(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        return SortObjectKeys(root)?.ToJsonString() ?? "null";
    }

    private static JsonNode? SortObjectKeys(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => new KeyValuePair<string, JsonNode?>(kvp.Key, SortObjectKeys(kvp.Value)))),
        JsonArray arr => new JsonArray(arr.Select(SortObjectKeys).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    /// <summary>
    /// Persists a filament profile to the database and reports whether it was created or skipped.
    /// </summary>
    private async Task<SelectiveProfileImportOutcome> PersistFilamentProfileAsync(
        FilamentProfileDto filamentProfile,
        string manufacturerName,
        string modelDisplayName,
        string? orcaVersion,
        bool checkDuplicates,
        CancellationToken ct)
    {
        string profileJson = JsonSerializer.Serialize(filamentProfile, CaseInsensitiveCompactJsonOptions);
        (string sanitizedRaw, string settingsJson, string profileHash) = _parsingService.ParseAndPrepare(profileJson);

        if (checkDuplicates)
        {
            FilamentProfile? existingProfile = await _filamentProfileRepo.GetByHashAsync(profileHash, ct);
            if (existingProfile != null && existingProfile.IsSystem && existingProfile.SlicerType == SlicerType.OrcaSlicer)
            {
                return SelectiveProfileImportOutcome.AlreadyImported;
            }
        }

        FilamentProfile systemProfile = new FilamentProfile
        {
            Id = Guid.NewGuid(),
            Name = filamentProfile.Name ?? $"{filamentProfile.Material}",
            Material = filamentProfile.Material ?? "PLA",
            Manufacturer = filamentProfile.Manufacturer ?? manufacturerName,
            Description = $"OrcaSlicer filament profile for {modelDisplayName} - {filamentProfile.Material}",
            SlicerType = SlicerType.OrcaSlicer,
            SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
            ProfileFormat = CalibrationContractConstants.ProfileFormat,
            PrintSpeed = filamentProfile.PrintSpeed,
            NozzleTemperature = filamentProfile.NozzleTemperature,
            BedTemperature = filamentProfile.BedTemperature,
            IsSystem = true,
            IsPublic = true,
            Hash = profileHash,
            RawJson = sanitizedRaw,
            SettingsJson = settingsJson,
            SlicerVersion = orcaVersion,

            // Persist the catalog's compatible-machine list so later name-based resolution
            // (ResolveOrImportProfileForModelAsync) can disambiguate same-named filaments by
            // model instead of treating every freshly imported row as model-agnostic (#2004).
            CompatiblePrinters = NormalizeCompatiblePrintersList((IReadOnlyList<string>?)filamentProfile.CompatiblePrinters),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _filamentProfileRepo.AddAsync(systemProfile, ct);
        return SelectiveProfileImportOutcome.Created;
    }

    /// <summary>
    /// Persists a process profile to the database and reports whether it was created or skipped.
    /// </summary>
    private async Task<SelectiveProfileImportOutcome> PersistProcessProfileAsync(
        ProcessProfileDto processProfile,
        string modelDisplayName,
        Guid? printerModelId,
        string? orcaVersion,
        bool checkDuplicates,
        CancellationToken ct)
    {
        string profileJson = JsonSerializer.Serialize(processProfile, CaseInsensitiveCompactJsonOptions);
        string profileHash = ComputeSha256Hash(profileJson);

        if (checkDuplicates)
        {
            ProcessProfile? existingProfile = await _processProfileRepo.GetByHashAsync(profileHash, ct);
            if (existingProfile != null && existingProfile.IsSystem && existingProfile.SlicerType == SlicerType.OrcaSlicer)
            {
                return printerModelId.HasValue && existingProfile.PrinterModelId.HasValue && existingProfile.PrinterModelId != printerModelId
                    ? SelectiveProfileImportOutcome.OwnedByOtherModel
                    : SelectiveProfileImportOutcome.AlreadyImported;
            }
        }

        ProcessProfile systemProfile = new ProcessProfile
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrEmpty(processProfile.Name) ? $"{processProfile.Quality} ({processProfile.LayerHeight}mm)" : processProfile.Name,
            Description = $"OrcaSlicer process profile for {modelDisplayName}: {processProfile.Quality} quality at {processProfile.LayerHeight}mm layer height",
            SlicerType = SlicerType.OrcaSlicer,
            SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
            ProfileFormat = CalibrationContractConstants.ProfileFormat,
            PrinterModelId = printerModelId,
            Quality = Enum.TryParse(processProfile.Quality ?? "standard", true, out ProfileQuality q) ? q : ProfileQuality.Standard,
            LayerHeight = processProfile.LayerHeight,
            InfillPercentage = processProfile.InfillPercentage,
            PrintSpeed = processProfile.PrintSpeed,
            EnableSupports = processProfile.Supports,
            IsSystem = true,
            IsPublic = true,
            IsDefault = false,
            Hash = profileHash,
            RawJson = profileJson,
            SlicerVersion = orcaVersion,

            // See PersistFilamentProfileAsync — persist the catalog's compatible-machine list too,
            // as an additional disambiguation signal alongside PrinterModelId (#2004).
            CompatiblePrinters = NormalizeCompatiblePrintersList((IReadOnlyList<string>?)processProfile.CompatiblePrinters),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _processProfileRepo.AddAsync(systemProfile, ct);
        return SelectiveProfileImportOutcome.Created;
    }

    /// <summary>
    /// Loads the identities of already-persisted OrcaSlicer profiles of one type into a
    /// case-insensitive set, used as the seed's stable idempotency key (#1779).
    /// </summary>
    /// <remarks>
    /// The identity must mirror the table's declared UNIQUE index, not merely the name: filament is
    /// unique on <c>(Name, Material, SlicerType)</c> and process on <c>(Name, SlicerType,
    /// PrinterModelId)</c>, so a name-only key would silently discard legitimate rows such as the
    /// same process name under two printer models. Callers load only unowned rows, because name
    /// uniqueness is per owner for every profile type and system rows only collide with other
    /// unowned rows (#3192, #3198); a user's private profile must not suppress a stock import.
    /// Failures propagate rather than degrading to an empty set, since an empty set is
    /// indistinguishable from "nothing imported yet" and would drive straight into a collision.
    /// </remarks>
    private static async Task<HashSet<string>> LoadExistingProfileIdentitiesAsync(
        Func<CancellationToken, Task<IEnumerable<string>>> load,
        CancellationToken ct)
    {
        IEnumerable<string> identities = await load(ct);
        return new HashSet<string>(
            identities.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Builds the filament identity matching its UNIQUE (Name, Material, SlicerType) index.</summary>
    private static string FilamentIdentity(string? name, string? material) =>
        $"{(name ?? string.Empty).Trim()}\u001F{(material ?? string.Empty).Trim()}";

    /// <summary>Builds the process identity matching its UNIQUE (Name, SlicerType, PrinterModelId) index.</summary>
    private static string ProcessIdentity(string? name, Guid? printerModelId) =>
        $"{(name ?? string.Empty).Trim()}\u001F{printerModelId?.ToString() ?? string.Empty}";

    /// <summary>
    /// Stages a batch of profile DTOs into entities and commits them in a single
    /// <c>SaveChangesAsync</c> call instead of one per profile, while preserving today's
    /// per-profile error isolation.
    /// </summary>
    /// <remarks>
    /// Staging (parse/hash/build) failures for individual DTOs only exclude that profile from
    /// the batch (counted as skipped) and never abort the rest. If the batched
    /// <paramref name="addRangeAsync"/> commit itself fails (e.g. a duplicate-hash unique
    /// constraint violation that the pre-check missed), the batch falls back to inserting each
    /// staged entity individually via <paramref name="addSingleAsync"/>, so one bad row in a
    /// batch never drops the other already-valid rows in that same batch.
    /// </remarks>
    /// <remarks>
    /// De-duplicates on BOTH the content hash and the profile name (#1779). Hash alone is not
    /// sufficient: it is computed over the serialized worker DTO, so any DTO shape change between
    /// releases shifts every hash and makes previously-imported profiles look new. Since profile
    /// tables carry a UNIQUE index on (Name, SlicerType), re-inserting one throws rather than merely
    /// duplicating. <paramref name="existingNames"/> is mutated as rows are staged so that a name
    /// appearing in several hierarchy groups — routine for filament profiles — is staged only once.
    /// </remarks>
    private static async Task<(List<TEntity> Added, int Skipped, int Errors)> StageAndCommitBatchAsync<TDto, TEntity>(
        IEnumerable<TDto> dtos,
        Func<TDto, (string Hash, TEntity Entity)> buildEntity,
        bool checkDuplicates,
        Func<IEnumerable<string>, CancellationToken, Task<HashSet<string>>> getExistingHashesAsync,
        Func<IEnumerable<TEntity>, CancellationToken, Task<int>> addRangeAsync,
        Func<TEntity, CancellationToken, Task> addSingleAsync,
        Func<TEntity, string?> nameSelector,
        HashSet<string> existingNames,
        CancellationToken ct)
    {
        List<(string Hash, TEntity Entity)> candidates = new();
        int skipped = 0;
        int errors = 0;

        foreach (TDto dto in dtos)
        {
            try
            {
                candidates.Add(buildEntity(dto));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A malformed profile is a real failure, not a duplicate: count it separately so a
                // caller can tell "nothing to do" apart from "something did not import" (#1779).
                errors++;
            }
        }

        if (candidates.Count == 0)
        {
            return (new List<TEntity>(), skipped, errors);
        }

        HashSet<string> existingHashes = checkDuplicates
            ? await getExistingHashesAsync(candidates.Select(c => c.Hash), ct)
            : new HashSet<string>();

        HashSet<string> stagedHashes = new(StringComparer.Ordinal);

        // Staged identities are tracked separately and merged into existingNames only once the row
        // is actually persisted. Merging at staging time would mark a row as present even when its
        // insert later failed, hiding it from every subsequent batch and from any retry.
        HashSet<string> stagedNames = new(StringComparer.OrdinalIgnoreCase);
        List<(TEntity Entity, string Name)> staged = new();
        foreach ((string hash, TEntity entity) in candidates)
        {
            if (existingHashes.Contains(hash) || !stagedHashes.Add(hash))
            {
                skipped++;
                continue;
            }

            string name = (nameSelector(entity) ?? string.Empty).Trim();
            if (name.Length > 0 && (existingNames.Contains(name) || !stagedNames.Add(name)))
            {
                skipped++;
                continue;
            }

            staged.Add((entity, name));
        }

        if (staged.Count == 0)
        {
            return (new List<TEntity>(), skipped, errors);
        }

        List<TEntity> stagedEntities = staged.Select(s => s.Entity).ToList();

        try
        {
            _ = await addRangeAsync(stagedEntities, ct);
            foreach ((TEntity _, string name) in staged)
            {
                if (name.Length > 0)
                {
                    _ = existingNames.Add(name);
                }
            }

            return (stagedEntities, skipped, errors);
        }
        catch (DbUpdateException)
        {
            // A batch-level commit failure (e.g. a same-hash collision the pre-check missed)
            // must not drop the other valid profiles in this batch: retry per-row.
            List<TEntity> actuallyAdded = new();
            foreach ((TEntity entity, string name) in staged)
            {
                try
                {
                    await addSingleAsync(entity, ct);
                    actuallyAdded.Add(entity);
                    if (name.Length > 0)
                    {
                        _ = existingNames.Add(name);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors++;
                }
            }

            return (actuallyAdded, skipped, errors);
        }
    }

    #endregion

    /// <inheritdoc />
    public async Task<SelectiveProfileImportResultDto> ImportSelectedProfilesForModelAsync(
        HttpClient httpClient,
        Guid printerModelId,
        SelectiveProfileImportRequest request,
        CancellationToken ct)
    {
        _logger.LogInformation("[ImportSelectedProfilesForModel] Importing selected profiles for model {PrinterModelId}", printerModelId);
        _logger.LogDebug("[ImportSelectedProfilesForModel] Selected: {SelectedMachineProfilesCount} machines, {SelectedProcessProfilesCount} processes, {SelectedFilamentProfilesCount} filaments", request.SelectedMachineProfiles.Count, request.SelectedProcessProfiles.Count, request.SelectedFilamentProfiles.Count);

        SelectiveProfileImportResultDto result = new()
        {
            PrinterModelId = printerModelId
        };

        if (request.SelectedMachineProfiles.Count == 0 &&
            request.SelectedProcessProfiles.Count == 0 &&
            request.SelectedFilamentProfiles.Count == 0)
        {
            result.Error = "No profiles selected for import";
            return result;
        }

        try
        {
            PrinterModelDto? catalogModel = await _catalogService.GetModelByIdAsync(printerModelId, ct);
            if (catalogModel is null)
            {
                result.Error = $"Printer model with ID {printerModelId} not found in catalog";

                return result;
            }

            IEnumerable<SlicerModelAliasDto> modelAliases = await _catalogService.GetModelAliasesAsync(printerModelId, ct);
            List<string> orcaAliases = modelAliases
                .Where(a => string.Equals(a.SlicerType, "OrcaSlicer", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.SlicerModelName)
                .Where(alias => !string.IsNullOrWhiteSpace(alias))
                .Select(alias => alias.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (orcaAliases.Count == 0)
            {
                result.Error = $"No OrcaSlicer aliases configured for model '{catalogModel.Name}'";

                return result;
            }

            IReadOnlyList<MachineProfileDto> aliasMachines = await GetMachineProfilesForCatalogModelAsync(httpClient, orcaAliases, ct);
            if (aliasMachines.Count == 0)
            {
                result.Error = $"No OrcaSlicer machine profiles found for aliases configured for model '{catalogModel.Name}'";

                return result;
            }

            HashSet<string> aliasMatchedMachineNames = new(
                aliasMachines.Select(m => m.Name).Where(name => !string.IsNullOrWhiteSpace(name)),
                StringComparer.OrdinalIgnoreCase);

            // Fetch all profiles from worker
            (AllProfilesResponseDto? allProfiles, string? orcaVersion, string _) = await FetchProfilesFromWorkerAsync(httpClient, ct);

            if (allProfiles?.ByHierarchy == null || allProfiles.ByHierarchy.Count == 0)
            {
                result.Error = "No profiles available from OrcaSlicer worker";
                return result;
            }

            // The worker keys its hierarchy by OrcaSlicer vendor directory, which need not equal the
            // catalog manufacturer name: rendered custom profile families live under
            // "PrintFarmer-{familyId}" bundles (e.g. Micron 180 for catalog manufacturer
            // "PrintersForAnts"). Select every vendor bucket that holds an alias-matched machine,
            // plus the bucket named after the catalog manufacturer, rather than requiring the
            // catalog name to be a raw worker key. The alias and compatible_printers guards below
            // still decide which profiles may be imported.
            List<(string Key, ManufacturerProfilesDto Profiles)> manufacturerBuckets = allProfiles.ByHierarchy
                .Where(entry => entry.Value?.Models != null &&
                    (string.Equals(entry.Key, request.ManufacturerName, StringComparison.OrdinalIgnoreCase) ||
                     entry.Value.Models.Values.Any(model => model?.MachineProfiles?.Any(machine =>
                         aliasMatchedMachineNames.Contains(machine.Name ?? string.Empty)) == true)))
                .Select(entry => (entry.Key, entry.Value))

                // Prefer the exact catalog bucket; when multiple alias buckets qualify, use a
                // stable ordinal order so duplicate profile names resolve consistently.
                .OrderBy(bucket => string.Equals(bucket.Key, request.ManufacturerName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(bucket => bucket.Key, StringComparer.OrdinalIgnoreCase)
                .ThenBy(bucket => bucket.Key, StringComparer.Ordinal)
                .ToList();

            if (manufacturerBuckets.Count == 0)
            {
                result.Error = $"Manufacturer '{request.ManufacturerName}' not found in worker profiles";
                return result;
            }

            // Build sets for fast lookup
            HashSet<string> selectedMachines = new(request.SelectedMachineProfiles, StringComparer.OrdinalIgnoreCase);
            HashSet<string> selectedProcesses = new(request.SelectedProcessProfiles, StringComparer.OrdinalIgnoreCase);
            HashSet<string> selectedFilaments = new(request.SelectedFilamentProfiles, StringComparer.OrdinalIgnoreCase);
            HashSet<string> importedMachineNames = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> importedProcessIdentities = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> importedFilamentIdentities = new(StringComparer.OrdinalIgnoreCase);

            static bool IsCompatibleWithAliasMatchedMachine(IEnumerable<string> compatiblePrinters, HashSet<string> aliasMatchedMachineNames)
            {
                return compatiblePrinters.Any(aliasMatchedMachineNames.Contains);
            }

            void Record(string profileType, string? profileName, SelectiveProfileImportOutcome outcome)
            {
                SelectiveProfileImportOutcomeDto entry = new()
                {
                    ProfileType = profileType,
                    ProfileName = profileName ?? string.Empty,
                    Outcome = outcome,
                };
                result.Outcomes.Add(entry);
                if (!entry.Imported)
                {
                    result.Skipped++;
                }
                else if (profileType == "machine")
                {
                    result.MachineProfilesImported++;
                }
                else if (profileType == "process")
                {
                    result.ProcessProfilesImported++;
                }
                else
                {
                    result.FilamentProfilesImported++;
                }
            }

            // Sort model groups too: worker dictionary enumeration order must not decide which
            // conflicting profile wins inside a manufacturer bucket.
            foreach ((string bucketKey, PrinterModelProfilesDto? modelProfiles) in manufacturerBuckets
                         .SelectMany(bucket => bucket.Profiles.Models
                             .OrderBy(model => model.Key, StringComparer.OrdinalIgnoreCase)
                             .ThenBy(model => model.Key, StringComparer.Ordinal)
                             .Select(model => (bucket.Key, model.Value))))
            {
                if (modelProfiles == null)
                {
                    continue;
                }

                // Rows from a vendor bucket other than the catalog manufacturer (e.g. a rendered
                // custom family) are attributed to the catalog manufacturer, as
                // ProfileManufacturerMaintenanceService does for family variants.
                bool attributeToCatalogManufacturer =
                    !string.Equals(bucketKey, request.ManufacturerName, StringComparison.OrdinalIgnoreCase);
                string modelDisplayName = modelProfiles.Name ?? "Unknown";

                // Import selected machine profiles
                if (modelProfiles.MachineProfiles != null)
                {
                    foreach (MachineProfileDto machineProfile in modelProfiles.MachineProfiles)
                    {
                        if (!selectedMachines.Contains(machineProfile.Name ?? string.Empty))
                        {
                            continue;
                        }

                        if (!aliasMatchedMachineNames.Contains(machineProfile.Name ?? string.Empty))
                        {
                            _logger.LogDebug("[ImportSelectedProfilesForModel] Skipping selected machine profile '{MachineProfileName}' because it does not match a configured OrcaSlicer alias", machineProfile.Name);
                            Record("machine", machineProfile.Name, SelectiveProfileImportOutcome.NotAliasMatched);

                            continue;
                        }

                        string machineIdentity = machineProfile.Name ?? string.Empty;
                        if (importedMachineNames.Contains(machineIdentity))
                        {
                            _logger.LogDebug("[ImportSelectedProfilesForModel] Skipping duplicate machine profile '{MachineProfileName}' from bucket '{BucketKey}' and model '{ModelDisplayName}'", machineProfile.Name, bucketKey, modelDisplayName);
                            Record("machine", machineProfile.Name, SelectiveProfileImportOutcome.DuplicateInRequest);
                            continue;
                        }

                        try
                        {
                            SelectiveProfileImportOutcome outcome = await PersistMachineProfileAsync(
                                machineProfile, request.ManufacturerName, modelDisplayName,
                                printerModelId, orcaVersion, checkDuplicates: true, ct,
                                attributeToCatalogManufacturer);

                            importedMachineNames.Add(machineIdentity);
                            Record("machine", machineProfile.Name, outcome);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning("[ImportSelectedProfilesForModel] Failed to import machine profile '{MachineProfileName}': {ExMessage}", machineProfile.Name, ex.Message);
                            Record("machine", machineProfile.Name, SelectiveProfileImportOutcome.PersistenceFailed);
                        }
                    }
                }

                // Import selected filament profiles
                if (modelProfiles.FilamentProfiles != null)
                {
                    foreach (FilamentProfileDto filamentProfile in modelProfiles.FilamentProfiles)
                    {
                        if (!selectedFilaments.Contains(filamentProfile.Name ?? string.Empty))
                        {
                            continue;
                        }

                        if (!IsCompatibleWithAliasMatchedMachine(filamentProfile.CompatiblePrinters, aliasMatchedMachineNames))
                        {
                            _logger.LogDebug("[ImportSelectedProfilesForModel] Skipping selected filament profile '{FilamentProfileName}' because it is not compatible with an alias-matched machine", filamentProfile.Name);
                            Record("filament", filamentProfile.Name, SelectiveProfileImportOutcome.IncompatibleWithModel);

                            continue;
                        }

                        string filamentIdentity = FilamentIdentity(filamentProfile.Name, filamentProfile.Material);
                        if (importedFilamentIdentities.Contains(filamentIdentity))
                        {
                            _logger.LogDebug("[ImportSelectedProfilesForModel] Skipping duplicate filament profile '{FilamentProfileName}' with material '{Material}' from bucket '{BucketKey}' and model '{ModelDisplayName}'", filamentProfile.Name, filamentProfile.Material, bucketKey, modelDisplayName);
                            Record("filament", filamentProfile.Name, SelectiveProfileImportOutcome.DuplicateInRequest);
                            continue;
                        }

                        try
                        {
                            SelectiveProfileImportOutcome outcome = await PersistFilamentProfileAsync(
                                filamentProfile, request.ManufacturerName, modelDisplayName,
                                orcaVersion, checkDuplicates: true, ct);

                            importedFilamentIdentities.Add(filamentIdentity);
                            Record("filament", filamentProfile.Name, outcome);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning("[ImportSelectedProfilesForModel] Failed to import filament profile '{FilamentProfileName}': {ExMessage}", filamentProfile.Name, ex.Message);
                            Record("filament", filamentProfile.Name, SelectiveProfileImportOutcome.PersistenceFailed);
                        }
                    }
                }

                // Import selected process profiles
                if (modelProfiles.ProcessProfiles != null)
                {
                    foreach (ProcessProfileDto processProfile in modelProfiles.ProcessProfiles)
                    {
                        if (!selectedProcesses.Contains(processProfile.Name ?? string.Empty))
                        {
                            continue;
                        }

                        if (!IsCompatibleWithAliasMatchedMachine(processProfile.CompatiblePrinters, aliasMatchedMachineNames))
                        {
                            _logger.LogDebug("[ImportSelectedProfilesForModel] Skipping selected process profile '{ProcessProfileName}' because it is not compatible with an alias-matched machine", processProfile.Name);
                            Record("process", processProfile.Name, SelectiveProfileImportOutcome.IncompatibleWithModel);

                            continue;
                        }

                        string processIdentity = ProcessIdentity(processProfile.Name, printerModelId);
                        if (importedProcessIdentities.Contains(processIdentity))
                        {
                            _logger.LogDebug("[ImportSelectedProfilesForModel] Skipping duplicate process profile '{ProcessProfileName}' from bucket '{BucketKey}' and model '{ModelDisplayName}'", processProfile.Name, bucketKey, modelDisplayName);
                            Record("process", processProfile.Name, SelectiveProfileImportOutcome.DuplicateInRequest);
                            continue;
                        }

                        try
                        {
                            SelectiveProfileImportOutcome outcome = await PersistProcessProfileAsync(
                                processProfile, modelDisplayName, printerModelId,
                                orcaVersion, checkDuplicates: true, ct);

                            if (outcome == SelectiveProfileImportOutcome.Created)
                            {
                                // A matching hash can belong to another printer model; only claim
                                // this model-scoped identity after this candidate is imported.
                                importedProcessIdentities.Add(processIdentity);
                            }

                            Record("process", processProfile.Name, outcome);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning("[ImportSelectedProfilesForModel] Failed to import process profile '{ProcessProfileName}': {ExMessage}", processProfile.Name, ex.Message);
                            Record("process", processProfile.Name, SelectiveProfileImportOutcome.PersistenceFailed);
                        }
                    }
                }
            }

            // A conflicting machine profile is neither linked nor overwritten. When that leaves the
            // model without any usable machine profile, the import did not achieve its purpose even if
            // secondary process/filament rows were stored, so report it as a failure (VSQ-4350-08).
            List<string> conflictingMachineNames = result.Outcomes
                .Where(o => o.ProfileType == "machine" && o.Outcome == SelectiveProfileImportOutcome.ConflictsWithExistingProfile)
                .Select(o => o.ProfileName)
                .ToList();
            bool machineProfileSecured = result.Outcomes.Any(o =>
                o.ProfileType == "machine" &&
                o.Outcome is SelectiveProfileImportOutcome.Created
                    or SelectiveProfileImportOutcome.LinkedToModel
                    or SelectiveProfileImportOutcome.AlreadyImported);
            if (conflictingMachineNames.Count > 0 && !machineProfileSecured)
            {
                // Coverage counts only OrcaSlicer machine profiles: this import feeds the OrcaSlicer
                // workflow, so a machine for another slicer engine cannot satisfy it (VSQ-4350-08).
                // MachineModelProfile coverage is not consulted here, so a model covered only by one
                // reports the conflict (fails closed).
                HashSet<Guid> coveredModels = await _machineProfileRepo.GetPrinterModelIdsWithProfilesAsync(
                    [printerModelId], SlicerType.OrcaSlicer, ct);
                if (!coveredModels.Contains(printerModelId))
                {
                    result.Error =
                        $"Machine profile '{string.Join("', '", conflictingMachineNames)}' conflicts with an existing profile " +
                        $"that has different settings; no machine profile is available for model '{catalogModel.Name}'";
                    _logger.LogWarning(
                        "[ImportSelectedProfilesForModel] No usable machine profile for model {PrinterModelId}: conflicting machine profiles {ConflictingMachineProfiles}",
                        printerModelId,
                        conflictingMachineNames);
                }
            }

            _logger.LogInformation("[ImportSelectedProfilesForModel] Completed: imported {ResultTotalImported} profiles ({ResultMachineProfilesImported} machine, {ResultProcessProfilesImported} process, {ResultFilamentProfilesImported} filament), skipped {ResultSkipped}", result.TotalImported, result.MachineProfilesImported, result.ProcessProfilesImported, result.FilamentProfilesImported, result.Skipped);

            return result;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "[ImportSelectedProfilesForModel] Worker communication failed");
            result.Error = "Failed to communicate with OrcaSlicer worker";
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ImportSelectedProfilesForModel] Import failed");
            result.Error = "Import failed";
            return result;
        }
    }

    /// <summary>
    /// Looks up an already-imported OrcaSlicer profile of the given type by name (case-insensitive),
    /// disambiguating same-named candidates against <paramref name="printerModelId"/> using the same
    /// compatibility rules <see cref="Farm.Slicer.Module.Api.Controllers.Slicing.SliceJobController.SelectCompatibleProfile{T}(System.Collections.Generic.List{T}, Farm.Slicer.Module.Domain.MachineProfile?, System.Func{T, string?}, System.Func{T, System.Guid?}?)"/> applies (#2004
    /// review finding: <c>Name</c> alone is not a unique key for <see cref="ProcessProfile"/> or
    /// <see cref="FilamentProfile"/> — OrcaSlicer ships same-named profiles scoped to different
    /// printer models via <c>PrinterModelId</c>/<c>CompatiblePrinters</c>). Returns <see langword="null"/>
    /// both when no candidate matches by name and when multiple same-named candidates exist and none
    /// can be confidently tied to <paramref name="printerModelId"/> — the caller treats either case as
    /// "not yet imported for this model" and falls through to worker-backed resolution rather than
    /// risking a false match.
    /// </summary>
    private async Task<Guid?> FindExistingProfileIdByNameAsync(ProfileResolutionType profileType, string profileName, Guid printerModelId, ProfileViewer viewer, CancellationToken ct)
    {
        // Only profiles the caller may see are candidates, so a name can never resolve to another
        // user's private profile id (#3180).
        switch (profileType)
        {
            case ProfileResolutionType.Machine:
                return (await FindExistingMachineByNameAsync(profileName, printerModelId, viewer, ct))?.Id;

            case ProfileResolutionType.Process:
            {
                IReadOnlyList<ProcessProfile> processes = await _processProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);
                List<ProcessProfile> candidates = processes
                    .Where(p => viewer.CanView(p) && string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                IReadOnlyList<string> modelMachineNames = await GetMachineNamesForModelAsync(printerModelId, viewer, ct);

                // Process names are unique per owner, not globally (#3198); see the filament case.
                List<ProcessProfile> tier = SelectOwnershipCandidateTier(
                    candidates,
                    viewer,
                    p => p.CreatedByUserId,
                    p => DeclaresModelMachine(p.CompatiblePrinters, modelMachineNames) || p.PrinterModelId == printerModelId,
                    p => string.IsNullOrWhiteSpace(p.CompatiblePrinters) && p.PrinterModelId is null);
                return SelectCompatibleProfileCandidate(
                    tier, printerModelId, modelMachineNames, p => p.PrinterModelId, p => p.CompatiblePrinters)?.Id;
            }

            case ProfileResolutionType.Filament:
            {
                IReadOnlyList<FilamentProfile> filaments = await _filamentProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);
                List<FilamentProfile> candidates = filaments
                    .Where(f => viewer.CanView(f) && string.Equals(f.Name, profileName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                IReadOnlyList<string> modelMachineNames = await GetMachineNamesForModelAsync(printerModelId, viewer, ct);

                // Filament names are unique per owner, not globally (#3192), so an owned row may share
                // a stock row's name. Compatibility narrows first and ownership only breaks ties (the
                // caller's own rows, then unowned stock rows, then any other visible row), so neither
                // the caller's own copy nor another user's private row (visible to administrators)
                // can make a compatible stock row ambiguous or shadow it. Ambiguity within the chosen
                // tier still returns null rather than guessing across tiers.
                List<FilamentProfile> tier = SelectOwnershipCandidateTier(
                    candidates,
                    viewer,
                    f => f.CreatedByUserId,
                    f => DeclaresModelMachine(f.CompatiblePrinters, modelMachineNames),
                    f => string.IsNullOrWhiteSpace(f.CompatiblePrinters));
                return SelectCompatibleProfileCandidate(
                    tier, printerModelId, modelMachineNames, _ => null, f => f.CompatiblePrinters)?.Id;
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// Chooses the same-name ownership tier to resolve against (#3192, #3198). Tiers are the
    /// caller's own rows, unowned stock rows, then every other row the caller may see. The first
    /// tier holding a row that <paramref name="matchesModel"/> wins; failing that, the first tier
    /// holding a model-agnostic row; failing that, the first non-empty tier. Compatibility narrows
    /// first and ownership only breaks ties, so neither the caller's own copy nor another user's
    /// private row (visible to administrators) can make a compatible stock row ambiguous or shadow it.
    /// </summary>
    private static List<T> SelectOwnershipCandidateTier<T>(
        List<T> candidates,
        ProfileViewer viewer,
        Func<T, Guid?> ownerSelector,
        Func<T, bool> matchesModel,
        Func<T, bool> isModelAgnostic)
    {
        List<T> own = viewer.UserId.HasValue
            ? candidates.Where(c => ownerSelector(c) == viewer.UserId).ToList()
            : [];
        List<T> unowned = candidates.Where(c => ownerSelector(c) is null).ToList();
        List<T> others = candidates.Except(own).Except(unowned).ToList();
        List<T>[] tiers = [own, unowned, others];

        return tiers.FirstOrDefault(t => t.Any(matchesModel))
            ?? tiers.FirstOrDefault(t => t.Any(isModelAgnostic))
            ?? tiers.FirstOrDefault(t => t.Count > 0)
            ?? [];
    }

    private static bool DeclaresModelMachine(string? compatiblePrinters, IReadOnlyList<string> modelMachineNames) =>
        !string.IsNullOrWhiteSpace(compatiblePrinters) &&
        compatiblePrinters.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Any(cp => modelMachineNames.Any(n => string.Equals(cp.Trim(), n, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Machine profile names imported for <paramref name="printerModelId"/>, used to disambiguate
    /// same-named process/filament candidates via their <c>CompatiblePrinters</c> lists (which store
    /// machine profile names, not catalog model names/aliases).
    /// </summary>
    private async Task<IReadOnlyList<string>> GetMachineNamesForModelAsync(Guid printerModelId, ProfileViewer viewer, CancellationToken ct)
    {
        IReadOnlyList<MachineProfile> machines = await _machineProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);
        return machines
            .Where(m => m.PrinterModelId == printerModelId && viewer.CanView(m))
            .Select(m => m.Name)
            .ToList();
    }

    private static MachineProfile? SelectCompatibleMachineCandidate(List<MachineProfile> candidates, Guid printerModelId)
    {
        if (candidates.Count <= 1)
        {
            return candidates.Count == 1 ? candidates[0] : null;
        }

        List<MachineProfile> byModel = candidates.Where(m => m.PrinterModelId == printerModelId).ToList();
        if (byModel.Count > 0)
        {
            // More than one row explicitly scoped to this exact model with the same name would be a
            // data-integrity problem, not something safe to guess at — treat as ambiguous rather than
            // silently picking one.
            return byModel.Count == 1 ? byModel[0] : null;
        }

        // No candidate is explicitly scoped to this model; a single candidate with no model scoping
        // at all is model-agnostic by construction and safe to use. Multiple such candidates (or none)
        // are ambiguous.
        List<MachineProfile> modelAgnostic = candidates.Where(m => m.PrinterModelId is null).ToList();
        return modelAgnostic.Count == 1 ? modelAgnostic[0] : null;
    }

    private static T? SelectCompatibleProfileCandidate<T>(
        List<T> candidates,
        Guid printerModelId,
        IReadOnlyList<string> modelMachineNames,
        Func<T, Guid?> printerModelIdSelector,
        Func<T, string?> compatiblePrintersSelector)
        where T : class
    {
        if (candidates.Count <= 1)
        {
            return candidates.Count == 1 ? candidates[0] : null;
        }

        if (modelMachineNames.Count > 0)
        {
            List<T> byCompatiblePrinters = candidates.Where(c =>
            {
                string? compatiblePrinters = compatiblePrintersSelector(c);
                return !string.IsNullOrWhiteSpace(compatiblePrinters) &&
                    compatiblePrinters.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Any(cp => modelMachineNames.Any(n => string.Equals(cp.Trim(), n, StringComparison.OrdinalIgnoreCase)));
            }).ToList();
            if (byCompatiblePrinters.Count > 0)
            {
                // Two same-named profiles both declaring compatibility with this model's machines
                // (e.g. same-named filaments differing only by Material, which OrcaSlicer legally
                // allows — see ProfilesServiceRealRepositorySeedTests
                // .SeedSystemProfiles_BundleHasSameFilamentNameInTwoMaterials_ImportsBoth) cannot be
                // told apart from name + CompatiblePrinters alone. Treat as ambiguous rather than
                // guessing which one the caller meant.
                return byCompatiblePrinters.Count == 1 ? byCompatiblePrinters[0] : null;
            }
        }

        List<T> byModel = candidates.Where(c => printerModelIdSelector(c) == printerModelId).ToList();
        if (byModel.Count > 0)
        {
            return byModel.Count == 1 ? byModel[0] : null;
        }

        // No candidate declares itself compatible/scoped to this model. A single candidate with no
        // scoping at all (no CompatiblePrinters, no PrinterModelId) is model-agnostic by construction
        // and safe to use. Multiple such candidates, or none, are ambiguous — return null so the
        // caller treats it as "not yet imported for this model" rather than guessing.
        List<T> modelAgnostic = candidates.Where(c =>
            string.IsNullOrWhiteSpace(compatiblePrintersSelector(c)) &&
            printerModelIdSelector(c) is null).ToList();
        return modelAgnostic.Count == 1 ? modelAgnostic[0] : null;
    }

    private async Task<MachineProfile?> FindExistingMachineByNameAsync(string profileName, Guid printerModelId, ProfileViewer viewer, CancellationToken ct)
    {
        IReadOnlyList<MachineProfile> machines = await _machineProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);
        List<MachineProfile> candidates = machines
            .Where(m => viewer.CanView(m) && string.Equals(m.Name, profileName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Machine names are unique per owner, not globally (#3198); see the filament case.
        List<MachineProfile> tier = SelectOwnershipCandidateTier(
            candidates,
            viewer,
            m => m.CreatedByUserId,
            m => m.PrinterModelId == printerModelId,
            m => m.PrinterModelId is null);
        return SelectCompatibleMachineCandidate(tier, printerModelId);
    }

    /// <summary>
    /// Runs the selective machine import for <paramref name="profileName"/> and reports the outcome
    /// recorded for that exact profile. Outcome is null when the import could not evaluate it (for
    /// example an unreachable worker or missing catalog data), so resolution keeps its previous
    /// behaviour.
    /// </summary>
    private async Task<(SelectiveProfileImportOutcome? Outcome, string? ImportError, string? ModelName)> CheckUnscopedMachineAsync(
        HttpClient httpClient, Guid printerModelId, string profileName, CancellationToken ct)
    {
        PrinterModelDto? catalogModel = await _catalogService.GetModelByIdAsync(printerModelId, ct);
        ManufacturerDto? manufacturer = catalogModel is null
            ? null
            : await _catalogService.GetManufacturerByIdAsync(catalogModel.ManufacturerId, ct);
        if (manufacturer is null)
        {
            return (null, null, catalogModel?.Name);
        }

        SelectiveProfileImportRequest importRequest = new() { ManufacturerName = manufacturer.Name };
        importRequest.SelectedMachineProfiles.Add(profileName);
        SelectiveProfileImportResultDto importResult = await ImportSelectedProfilesForModelAsync(httpClient, printerModelId, importRequest, ct);

        // Decide on the requested profile's own outcomes, not the aggregate error: another machine
        // covering the model suppresses that error even though this profile conflicts (VSQ-4350-09).
        List<SelectiveProfileImportOutcome> own = importResult.Outcomes
            .Where(o => o.ProfileType == "machine" &&
                        string.Equals(o.ProfileName, profileName, StringComparison.OrdinalIgnoreCase))
            .Select(o => o.Outcome)
            .ToList();
        return (DecideUnscopedMachineOutcome(own), importResult.Error, catalogModel!.Name);
    }

    /// <summary>
    /// Folds every outcome recorded for one machine name into a single decision. Several same-name
    /// candidates can be recorded (one per model group), and a failed earlier candidate must not
    /// hide a later one that proves a conflict or a link to another model (VSQ-4350-09).
    /// </summary>
    private static SelectiveProfileImportOutcome? DecideUnscopedMachineOutcome(
        List<SelectiveProfileImportOutcome> outcomes)
    {
        if (outcomes.Contains(SelectiveProfileImportOutcome.ConflictsWithExistingProfile))
        {
            return SelectiveProfileImportOutcome.ConflictsWithExistingProfile;
        }

        if (outcomes.Contains(SelectiveProfileImportOutcome.OwnedByOtherModel))
        {
            return SelectiveProfileImportOutcome.OwnedByOtherModel;
        }

        foreach (SelectiveProfileImportOutcome outcome in outcomes)
        {
            if (outcome is SelectiveProfileImportOutcome.Created
                or SelectiveProfileImportOutcome.LinkedToModel
                or SelectiveProfileImportOutcome.AlreadyImported)
            {
                return outcome;
            }
        }

        return outcomes.Count == 0 ? null : outcomes[0];
    }

    /// <inheritdoc />
    public async Task<ResolveProfileForModelResultDto> ResolveOrImportProfileForModelAsync(
        HttpClient httpClient,
        Guid printerModelId,
        ProfileResolutionType profileType,
        string profileName,
        ProfileViewer viewer,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        ResolveProfileForModelResultDto result = new()
        {
            PrinterModelId = printerModelId,
            ProfileType = profileType,
            ProfileName = profileName
        };

        if (string.IsNullOrWhiteSpace(profileName))
        {
            result.Error = "ProfileName is required";
            return result;
        }

        try
        {
            // Already-imported case: no admin action needed — this is the common path once a model
            // has been used at least once (#2004). Model-scoped and user-owned rows resolve without a
            // worker call; only a model-agnostic system machine takes the worker check below.
            MachineProfile? existingMachine = profileType == ProfileResolutionType.Machine
                ? await FindExistingMachineByNameAsync(profileName, printerModelId, viewer, ct)
                : null;
            Guid? existingId = profileType == ProfileResolutionType.Machine
                ? existingMachine?.Id
                : await FindExistingProfileIdByNameAsync(profileType, profileName, printerModelId, viewer, ct);
            if (existingId.HasValue)
            {
                if (existingMachine is { IsSystem: true, SlicerType: SlicerType.OrcaSlicer, PrinterModelId: null })
                {
                    // A model-agnostic system machine with this name may carry different settings
                    // than the worker profile the model expects; run the conflict-aware import so a
                    // proven conflict is surfaced instead of silently resolving it (VSQ-4350-08).
                    // Side effects: this calls the worker on every such resolve until the row is
                    // linked, and an equivalent row is linked to this model exactly as the wizard
                    // import would. Rows already scoped to another model are not re-checked.
                    (SelectiveProfileImportOutcome? outcome, string? importError, string? modelName) =
                        await CheckUnscopedMachineAsync(httpClient, printerModelId, profileName, ct);
                    string notCompatible = $"Profile '{profileName}' was not found or is not compatible with printer model '{modelName}'";
                    switch (outcome)
                    {
                        case SelectiveProfileImportOutcome.ConflictsWithExistingProfile:
                            // The aggregate error is only set when nothing else covers the model;
                            // either way this specific row is proven unusable (VSQ-4350-09).
                            result.Error = string.IsNullOrEmpty(importError) ? notCompatible : importError;
                            return result;

                        case SelectiveProfileImportOutcome.OwnedByOtherModel:
                            // A competing import linked the row to a different model first.
                            result.Error = notCompatible;
                            return result;

                        case SelectiveProfileImportOutcome.Created:
                        case SelectiveProfileImportOutcome.LinkedToModel:
                        case SelectiveProfileImportOutcome.AlreadyImported:
                        {
                            // Re-read and accept only a row this model may use; a competing link
                            // can still move the row to another model after the outcome was taken.
                            MachineProfile? committed = await FindExistingMachineByNameAsync(profileName, printerModelId, viewer, ct);
                            if (committed is null ||
                                (committed.PrinterModelId.HasValue && committed.PrinterModelId != printerModelId))
                            {
                                result.Error = notCompatible;
                                return result;
                            }

                            existingId = committed.Id;
                            break;
                        }
                    }
                }

                result.ProfileId = existingId;
                result.Imported = false;
                return result;
            }

            PrinterModelDto? catalogModel = await _catalogService.GetModelByIdAsync(printerModelId, ct);
            if (catalogModel is null)
            {
                result.Error = $"Printer model with ID {printerModelId} not found in catalog";
                return result;
            }

            ManufacturerDto? manufacturer = await _catalogService.GetManufacturerByIdAsync(catalogModel.ManufacturerId, ct);
            if (manufacturer is null)
            {
                result.Error = $"Manufacturer for printer model '{catalogModel.Name}' not found in catalog";
                return result;
            }

            SelectiveProfileImportRequest importRequest = new()
            {
                ManufacturerName = manufacturer.Name
            };

            switch (profileType)
            {
                case ProfileResolutionType.Machine:
                    importRequest.SelectedMachineProfiles.Add(profileName);
                    break;
                case ProfileResolutionType.Process:
                    importRequest.SelectedProcessProfiles.Add(profileName);
                    break;
                case ProfileResolutionType.Filament:
                    importRequest.SelectedFilamentProfiles.Add(profileName);
                    break;
            }

            SelectiveProfileImportResultDto importResult = await ImportSelectedProfilesForModelAsync(httpClient, printerModelId, importRequest, ct);

            if (!string.IsNullOrEmpty(importResult.Error))
            {
                result.Error = importResult.Error;
                return result;
            }

            if (importResult.TotalImported == 0)
            {
                // A concurrent caller may have imported (or be importing) the same profile between
                // our initial lookup and this point — Persist*ProfileAsync's duplicate check would
                // then report Skipped rather than Imported for what is actually a successful,
                // already-visible row. Re-check the DB before declaring failure so a genuine race
                // resolves as success rather than a false "not found or incompatible" error (#2004
                // review finding).
                Guid? wonByConcurrentImport = await FindExistingProfileIdByNameAsync(profileType, profileName, printerModelId, viewer, ct);
                if (wonByConcurrentImport.HasValue)
                {
                    result.ProfileId = wonByConcurrentImport;
                    result.Imported = false;
                    return result;
                }

                result.Error = $"Profile '{profileName}' was not found or is not compatible with printer model '{catalogModel.Name}'";
                return result;
            }

            Guid? importedId = await FindExistingProfileIdByNameAsync(profileType, profileName, printerModelId, viewer, ct);
            if (!importedId.HasValue)
            {
                result.Error = $"Profile '{profileName}' was imported but could not be located afterward";
                return result;
            }

            result.ProfileId = importedId;
            result.Imported = true;
            return result;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "[ResolveOrImportProfileForModel] Worker communication failed");
            result.Error = "Failed to communicate with OrcaSlicer worker";
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ResolveOrImportProfileForModel] Resolution failed");
            result.Error = "Profile resolution failed";
            return result;
        }
    }

    /// <summary>
    /// Builds the set of OrcaSlicer worker hierarchy model-group keys ("printer_model" values) that
    /// should be imported for a given catalog. Delegates to <see cref="OrcaSlicerCatalogModelNames"/>
    /// so that every seeding path — including the registration-triggered seed in
    /// <c>SlicersService.SeedProfilesFromWorkerAsync</c> — resolves aliases identically (#1779).
    /// </summary>
    private Task<HashSet<string>> GetOrcaSlicerCatalogModelNamesAsync(IReadOnlyList<PrinterModelDto> catalogModels, CancellationToken ct)
        => OrcaSlicerCatalogModelNames.BuildAsync(_catalogService, catalogModels, ct);

    /// <summary>
    /// Seeds the database with system OrcaSlicer profiles downloaded from the worker service.
    /// </summary>
    /// <param name="httpClient">The HttpClient to use for communicating with the OrcaSlicer worker service</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A dynamic object containing the seeding operation results, typically including:
    /// - count: Number of profiles imported
    /// - duplicates: Number of profiles skipped as duplicates
    /// - errors: Any profiles that failed to import
    /// </returns>
    /// <remarks>
    /// This method downloads the latest OrcaSlicer profiles from the configured worker service
    /// and imports them into the database as system profiles. It handles:
    /// - Discovering the worker URL from the database
    /// - Downloading profile bundles from the worker
    /// - Parsing and validating profile data
    /// - Detecting duplicates based on content hash
    /// - Updating existing profiles with new versions
    ///
    /// This operation is typically run:
    /// - During system initialization
    /// - Periodically to refresh profiles (hourly/daily)
    /// - On-demand by administrators
    ///
    /// If no worker is configured, returns an empty result.
    /// </remarks>
    public async Task<object> SeedSystemProfilesFromWorkerAsync(HttpClient httpClient, CancellationToken ct)
    {
        _logger.LogInformation("[SeedSystemProfilesFromWorkerAsync] Starting system profiles seed from OrcaSlicer worker");
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync();
        if (string.IsNullOrEmpty(workerUrl))
        {
            _logger.LogError("[SeedSystemProfilesFromWorkerAsync] No OrcaSlicer worker URL found");

            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string? orcaVersion = await TryGetOrcaVersionAsync(httpClient, workerUrl, ct);

        HttpResponseMessage response = await httpClient.GetAsync($"{workerUrl}/api/profiles", ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}");
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        AllProfilesResponseDto? allProfiles = JsonSerializer.Deserialize<AllProfilesResponseDto>(json, CaseInsensitiveJsonOptions);
        if (allProfiles?.ByHierarchy == null || allProfiles.ByHierarchy.Count == 0)
        {
            // #1779: report this as a failure, not a clean no-op. A worker that answers 200 with an
            // empty or unparseable hierarchy has told us nothing about the catalog, and treating it
            // as "complete" would let reconciliation stop with the profiles still missing.
            return new { imported = 0, skipped = 0, errors = 1, message = "No profiles available from worker or invalid hierarchy structure" };
        }

        int imported = 0;
        int skipped = 0;
        int errors = 0;

        (IReadOnlyList<ManufacturerDto> catalogManufacturers, _) = await _catalogService.GetManufacturersAsync(ct);
        (IReadOnlyList<PrinterModelDto> catalogModels, _) = await _catalogService.GetModelsAsync(null, ct);

        HashSet<string> catalogManufacturerNames = new HashSet<string>(catalogManufacturers.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        HashSet<string> catalogModelNames = await GetOrcaSlicerCatalogModelNamesAsync(catalogModels, ct);

        // #1779: identity-keyed idempotency so a re-run of this non-destructive seed backfills only
        // the genuinely missing profiles instead of colliding with the tables' UNIQUE indexes. Each
        // identity mirrors its table's declared index, and ALL rows are loaded (not just system
        // ones) because those indexes are global.
        HashSet<string> existingMachineNames = await LoadExistingProfileIdentitiesAsync(
            async token => (await _machineProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, token)).Where(p => p.CreatedByUserId == null).Select(p => (p.Name ?? string.Empty).Trim()), ct);
        HashSet<string> existingFilamentNames = await LoadExistingProfileIdentitiesAsync(
            async token => (await _filamentProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, token)).Where(p => p.CreatedByUserId == null).Select(p => FilamentIdentity(p.Name, p.Material)), ct);
        HashSet<string> existingProcessNames = await LoadExistingProfileIdentitiesAsync(
            async token => (await _processProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, token)).Where(p => p.CreatedByUserId == null).Select(p => ProcessIdentity(p.Name, p.PrinterModelId)), ct);

        foreach ((string? manufacturerKey, ManufacturerProfilesDto? manufacturerProfiles) in allProfiles.ByHierarchy)
        {
            if (!catalogManufacturerNames.Contains(manufacturerKey ?? string.Empty))
            {
                continue;
            }

            if (manufacturerProfiles?.Models == null)
            {
                continue;
            }

            foreach ((string? _, PrinterModelProfilesDto? modelProfiles) in manufacturerProfiles.Models)
            {
                if (!catalogModelNames.Contains(modelProfiles?.Name ?? string.Empty))
                {
                    continue;
                }

                if (modelProfiles == null)
                {
                    continue;
                }

                if (modelProfiles.MachineProfiles != null)
                {
                    (List<MachineProfile> added, int batchSkipped, int batchErrors) = await StageAndCommitBatchAsync(
                        modelProfiles.MachineProfiles,
                        machineProfile =>
                        {
                            string profileJson = JsonSerializer.Serialize(machineProfile, CaseInsensitiveCompactJsonOptions);
                            (string sanitizedRaw, string settingsJson, string profileHash) = _parsingService.ParseAndPrepare(profileJson);

                            MachineProfile systemProfile = new MachineProfile
                            {
                                Id = Guid.NewGuid(),
                                Name = machineProfile.Name ?? string.Empty,
                                Manufacturer = machineProfile.Manufacturer ?? manufacturerKey ?? string.Empty,
                                Description = $"OrcaSlicer machine profile for {modelProfiles.Name}",
                                SlicerType = SlicerType.OrcaSlicer,
                                SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
                                ProfileFormat = CalibrationContractConstants.ProfileFormat,
                                IsSystem = true,
                                IsPublic = true,
                                Hash = profileHash,
                                RawJson = sanitizedRaw,
                                SettingsJson = settingsJson,
                                SlicerVersion = orcaVersion,
                                CreatedAt = DateTime.UtcNow,
                                UpdatedAt = DateTime.UtcNow
                            };

                            return (profileHash, systemProfile);
                        },
                        checkDuplicates: true,
                        (hashes, hCt) => _machineProfileRepo.GetExistingSystemHashesAsync(hashes, SlicerType.OrcaSlicer, hCt),
                        _machineProfileRepo.AddRangeAsync,
                        _machineProfileRepo.AddAsync,
                        p => p.Name,
                        existingMachineNames,
                        ct);

                    imported += added.Count;
                    skipped += batchSkipped;
                    errors += batchErrors;
                }

                if (modelProfiles.FilamentProfiles != null)
                {
                    (List<FilamentProfile> added, int batchSkipped, int batchErrors) = await StageAndCommitBatchAsync(
                        modelProfiles.FilamentProfiles,
                        filamentProfile =>
                        {
                            string profileJson = JsonSerializer.Serialize(filamentProfile, CaseInsensitiveCompactJsonOptions);
                            (string sanitizedRaw, string settingsJson, string profileHash) = _parsingService.ParseAndPrepare(profileJson);

                            FilamentProfile systemProfile = new FilamentProfile
                            {
                                Id = Guid.NewGuid(),
                                Name = filamentProfile.Name ?? $"{filamentProfile.Material}",
                                Material = filamentProfile.Material ?? "PLA",
                                Manufacturer = filamentProfile.Manufacturer,
                                Description = $"OrcaSlicer filament profile for {modelProfiles.Name} - {filamentProfile.Material}",
                                SlicerType = SlicerType.OrcaSlicer,
                                SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
                                ProfileFormat = CalibrationContractConstants.ProfileFormat,
                                PrintSpeed = filamentProfile.PrintSpeed,
                                NozzleTemperature = filamentProfile.NozzleTemperature,
                                BedTemperature = filamentProfile.BedTemperature,
                                IsSystem = true,
                                IsPublic = true,
                                Hash = profileHash,
                                RawJson = sanitizedRaw,
                                SettingsJson = settingsJson,
                                SlicerVersion = orcaVersion,
                                CreatedAt = DateTime.UtcNow,
                                UpdatedAt = DateTime.UtcNow
                            };

                            return (profileHash, systemProfile);
                        },
                        checkDuplicates: true,
                        (hashes, hCt) => _filamentProfileRepo.GetExistingSystemHashesAsync(hashes, SlicerType.OrcaSlicer, hCt),
                        _filamentProfileRepo.AddRangeAsync,
                        _filamentProfileRepo.AddAsync,
                        p => FilamentIdentity(p.Name, p.Material), existingFilamentNames,
                        ct);

                    imported += added.Count;
                    skipped += batchSkipped;
                    errors += batchErrors;
                }

                if (modelProfiles.ProcessProfiles != null)
                {
                    (List<ProcessProfile> added, int batchSkipped, int batchErrors) = await StageAndCommitBatchAsync(
                        modelProfiles.ProcessProfiles,
                        processProfile =>
                        {
                            string profileJson = JsonSerializer.Serialize(processProfile, CaseInsensitiveCompactJsonOptions);
                            string profileHash = ComputeSha256Hash(profileJson);

                            ProcessProfile systemProfile = new ProcessProfile
                            {
                                Id = Guid.NewGuid(),
                                Name = string.IsNullOrEmpty(processProfile.Name) ? $"{processProfile.Quality} ({processProfile.LayerHeight}mm)" : processProfile.Name,
                                Description = $"OrcaSlicer process profile for {modelProfiles.Name}: {processProfile.Quality} quality at {processProfile.LayerHeight}mm layer height",
                                SlicerType = SlicerType.OrcaSlicer,
                                SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
                                ProfileFormat = CalibrationContractConstants.ProfileFormat,
                                Quality = Enum.TryParse(processProfile.Quality ?? "standard", true, out ProfileQuality q) ? q : ProfileQuality.Standard,
                                LayerHeight = processProfile.LayerHeight,
                                InfillPercentage = processProfile.InfillPercentage,
                                PrintSpeed = processProfile.PrintSpeed,
                                EnableSupports = processProfile.Supports,
                                IsSystem = true,
                                IsPublic = true,
                                IsDefault = false,
                                Hash = profileHash,
                                RawJson = profileJson,
                                SlicerVersion = orcaVersion,
                                CreatedAt = DateTime.UtcNow,
                                UpdatedAt = DateTime.UtcNow
                            };

                            return (profileHash, systemProfile);
                        },
                        checkDuplicates: true,
                        (hashes, hCt) => _processProfileRepo.GetExistingSystemHashesAsync(hashes, SlicerType.OrcaSlicer, hCt),
                        _processProfileRepo.AddRangeAsync,
                        _processProfileRepo.AddAsync,
                        p => ProcessIdentity(p.Name, p.PrinterModelId), existingProcessNames,
                        ct);

                    imported += added.Count;
                    skipped += batchSkipped;
                    errors += batchErrors;
                }
            }
        }

        return new
        {
            imported,
            skipped,

            // #1779: surfaced so a caller can distinguish "nothing left to import" from "something
            // failed to import". Reconciliation retries while this is non-zero rather than
            // reporting the catalog complete just because the row count did not move.
            errors,
            manufacturersProcessed = catalogManufacturerNames.Count,
            modelsProcessed = catalogModelNames.Count,
            orcaslicerVersion = orcaVersion,
            message = $"Seeded {imported} OrcaSlicer profiles for catalog manufacturers/models (OrcaSlicer v{orcaVersion ?? "unknown"}), {errors} failed"
        };
    }

    /// <summary>
    /// Forces a complete reseed of system OrcaSlicer profiles by clearing existing profiles
    /// and downloading fresh ones from the worker service.
    /// </summary>
    /// <param name="httpClient">The HttpClient to use for communicating with the OrcaSlicer worker service</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A dynamic object containing the reseed operation results with import and error counts.
    /// </returns>
    /// <remarks>
    /// This is a more aggressive version of SeedSystemProfilesFromWorkerAsync that:
    /// - Removes all existing system profiles from the database
    /// - Downloads all profiles fresh from the worker
    /// - Rebuilds the entire system profile catalog
    ///
    /// Use this when:
    /// - The profile database is corrupted or inconsistent
    /// - Profiles have accumulated unwanted duplicates
    /// - A major system profile update needs to be forced
    /// - Administrative reset is required
    ///
    /// WARNING: This operation is destructive and should only be run by administrators.
    /// It will remove all user-created system profiles.
    /// </remarks>
    public async Task<object> ForceReseedSystemProfilesFromWorkerAsync(HttpClient httpClient, CancellationToken ct)
    {
        int deletedProcessCount = await _processProfileRepo.DeleteSystemProfilesAsync(SlicerType.OrcaSlicer, ct);
        int deletedFilamentCount = await _filamentProfileRepo.DeleteSystemProfilesAsync(SlicerType.OrcaSlicer, ct);
        int deletedMachineCount = await _machineProfileRepo.DeleteSystemProfilesAsync(SlicerType.OrcaSlicer, ct);
        int deletedCount = deletedProcessCount + deletedFilamentCount + deletedMachineCount;

        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync();
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string? orcaVersion = await TryGetOrcaVersionAsync(httpClient, workerUrl, ct);

        HttpResponseMessage response = await httpClient.GetAsync($"{workerUrl}/api/profiles", ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}");
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        AllProfilesResponseDto? allProfiles = JsonSerializer.Deserialize<AllProfilesResponseDto>(json, CaseInsensitiveJsonOptions);
        if (allProfiles?.ByHierarchy == null || allProfiles.ByHierarchy.Count == 0)
        {
            return new { imported = 0, deleted = deletedCount, errors = 1, message = "No profiles available from worker or invalid hierarchy structure", orcaslicerVersion = orcaVersion };
        }

        // Emit start event
        await _slicerHubContext.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Administrators).SendAsync("profileimportstarted", new
        {
            message = $"Starting profile import from OrcaSlicer worker (v{orcaVersion ?? "unknown"})..."
        }, cancellationToken: ct);

        int imported = 0;
        int skipped = 0;
        int errors = 0;

        (IReadOnlyList<ManufacturerDto> catalogManufacturers, _) = await _catalogService.GetManufacturersAsync(ct);
        (IReadOnlyList<PrinterModelDto> catalogModels, _) = await _catalogService.GetModelsAsync(null, ct);

        HashSet<string> catalogManufacturerNames = new HashSet<string>(catalogManufacturers.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        HashSet<string> catalogModelNames = await GetOrcaSlicerCatalogModelNamesAsync(catalogModels, ct);

        // Force-reseed deletes SYSTEM profiles only, so user-created rows survive — and the UNIQUE
        // indexes are global, so a user profile sharing an identity would still collide. Load what
        // actually remains rather than starting empty. These sets also prevent an identity that
        // appears under several hierarchy groups — routine for filament profiles shared across
        // models — from being staged twice.
        HashSet<string> reseedMachineNames = await LoadExistingProfileIdentitiesAsync(
            async token => (await _machineProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, token)).Where(p => p.CreatedByUserId == null).Select(p => (p.Name ?? string.Empty).Trim()), ct);
        HashSet<string> reseedFilamentNames = await LoadExistingProfileIdentitiesAsync(
            async token => (await _filamentProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, token)).Where(p => p.CreatedByUserId == null).Select(p => FilamentIdentity(p.Name, p.Material)), ct);
        HashSet<string> reseedProcessNames = await LoadExistingProfileIdentitiesAsync(
            async token => (await _processProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, token)).Where(p => p.CreatedByUserId == null).Select(p => ProcessIdentity(p.Name, p.PrinterModelId)), ct);

        foreach ((string? manufacturerKey, ManufacturerProfilesDto? manufacturerProfiles) in allProfiles.ByHierarchy)
        {
            if (!catalogManufacturerNames.Contains(manufacturerKey ?? string.Empty))
            {
                continue;
            }

            if (manufacturerProfiles?.Models == null)
            {
                continue;
            }

            foreach ((string? _, PrinterModelProfilesDto? modelProfiles) in manufacturerProfiles.Models)
            {
                if (!catalogModelNames.Contains(modelProfiles?.Name ?? string.Empty))
                {
                    continue;
                }

                if (modelProfiles == null)
                {
                    continue;
                }

                if (modelProfiles.MachineProfiles != null)
                {
                    (List<MachineProfile> added, int batchSkipped, int batchErrors) = await StageAndCommitBatchAsync(
                        modelProfiles.MachineProfiles,
                        machineProfile =>
                        {
                            string profileJson = JsonSerializer.Serialize(machineProfile, CaseInsensitiveCompactJsonOptions);
                            (string sanitizedRaw, string settingsJson, string profileHash) = _parsingService.ParseAndPrepare(profileJson);

                            MachineProfile systemProfile = new MachineProfile
                            {
                                Id = Guid.NewGuid(),
                                Name = machineProfile.Name ?? string.Empty,
                                Manufacturer = machineProfile.Manufacturer ?? string.Empty,
                                Description = "OrcaSlicer machine profile",
                                SlicerType = SlicerType.OrcaSlicer,
                                SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
                                ProfileFormat = CalibrationContractConstants.ProfileFormat,
                                IsSystem = true,
                                Hash = profileHash,
                                RawJson = sanitizedRaw,
                                SettingsJson = settingsJson,
                                SlicerVersion = orcaVersion,
                                CreatedAt = DateTime.UtcNow,
                                UpdatedAt = DateTime.UtcNow
                            };

                            return (profileHash, systemProfile);
                        },
                        checkDuplicates: false,
                        (hashes, hCt) => _machineProfileRepo.GetExistingSystemHashesAsync(hashes, SlicerType.OrcaSlicer, hCt),
                        _machineProfileRepo.AddRangeAsync,
                        _machineProfileRepo.AddAsync,
                        p => p.Name, reseedMachineNames,
                        ct);

                    foreach (MachineProfile addedProfile in added)
                    {
                        imported++;

                        // Emit progress event
                        await _slicerHubContext.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Administrators).SendAsync("profileimported", new
                        {
                            profileName = addedProfile.Name ?? "Unknown",
                            profileType = "Machine",
                            count = imported
                        }, cancellationToken: ct);
                    }

                    skipped += batchSkipped;
                    errors += batchErrors;
                }

                if (modelProfiles.FilamentProfiles != null)
                {
                    (List<FilamentProfile> added, int batchSkipped, int batchErrors) = await StageAndCommitBatchAsync(
                        modelProfiles.FilamentProfiles,
                        filamentProfile =>
                        {
                            string profileJson = JsonSerializer.Serialize(filamentProfile, CaseInsensitiveCompactJsonOptions);
                            (string sanitizedRaw, string settingsJson, string profileHash) = _parsingService.ParseAndPrepare(profileJson);

                            FilamentProfile systemProfile = new FilamentProfile
                            {
                                Id = Guid.NewGuid(),
                                Name = filamentProfile.Name ?? $"{filamentProfile.Material}",
                                Material = filamentProfile.Material ?? "PLA",
                                Manufacturer = filamentProfile.Manufacturer,
                                Description = $"OrcaSlicer filament profile for {modelProfiles.Name} - {filamentProfile.Material}",
                                SlicerType = SlicerType.OrcaSlicer,
                                SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
                                ProfileFormat = CalibrationContractConstants.ProfileFormat,
                                PrintSpeed = filamentProfile.PrintSpeed,
                                NozzleTemperature = filamentProfile.NozzleTemperature,
                                BedTemperature = filamentProfile.BedTemperature,
                                IsSystem = true,
                                Hash = profileHash,
                                RawJson = sanitizedRaw,
                                SettingsJson = settingsJson,
                                SlicerVersion = orcaVersion,
                                CreatedAt = DateTime.UtcNow,
                                UpdatedAt = DateTime.UtcNow
                            };

                            return (profileHash, systemProfile);
                        },
                        checkDuplicates: true,
                        (hashes, hCt) => _filamentProfileRepo.GetExistingSystemHashesAsync(hashes, SlicerType.OrcaSlicer, hCt),
                        _filamentProfileRepo.AddRangeAsync,
                        _filamentProfileRepo.AddAsync,
                        p => FilamentIdentity(p.Name, p.Material), reseedFilamentNames,
                        ct);

                    foreach (FilamentProfile addedProfile in added)
                    {
                        imported++;

                        // Emit progress event
                        await _slicerHubContext.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Administrators).SendAsync("profileimported", new
                        {
                            profileName = addedProfile.Name ?? addedProfile.Material ?? "Unknown",
                            profileType = "Filament",
                            count = imported
                        }, cancellationToken: ct);
                    }

                    skipped += batchSkipped;
                    errors += batchErrors;
                }

                if (modelProfiles.ProcessProfiles != null)
                {
                    (List<ProcessProfile> added, int batchSkipped, int batchErrors) = await StageAndCommitBatchAsync(
                        modelProfiles.ProcessProfiles,
                        processProfile =>
                        {
                            string profileJson = JsonSerializer.Serialize(processProfile, CaseInsensitiveCompactJsonOptions);
                            string profileHash = ComputeSha256Hash(profileJson);

                            ProcessProfile systemProfile = new ProcessProfile
                            {
                                Id = Guid.NewGuid(),
                                Name = string.IsNullOrEmpty(processProfile.Name) ? $"{processProfile.Quality} ({processProfile.LayerHeight}mm)" : processProfile.Name,
                                Description = $"OrcaSlicer process profile for {modelProfiles.Name} - {processProfile.Quality} quality at {processProfile.LayerHeight}mm layer height",
                                SlicerType = SlicerType.OrcaSlicer,
                                SlicerDistribution = CalibrationContractConstants.SlicerDistribution,
                                ProfileFormat = CalibrationContractConstants.ProfileFormat,
                                Quality = Enum.TryParse(processProfile.Quality ?? "standard", true, out ProfileQuality q) ? q : ProfileQuality.Standard,
                                LayerHeight = processProfile.LayerHeight,
                                InfillPercentage = processProfile.InfillPercentage,
                                PrintSpeed = processProfile.PrintSpeed,
                                EnableSupports = processProfile.Supports,
                                IsSystem = true,
                                IsPublic = true,
                                IsDefault = false,
                                Hash = profileHash,
                                RawJson = profileJson,
                                SlicerVersion = orcaVersion,
                                CreatedAt = DateTime.UtcNow,
                                UpdatedAt = DateTime.UtcNow
                            };

                            return (profileHash, systemProfile);
                        },
                        checkDuplicates: true,
                        (hashes, hCt) => _processProfileRepo.GetExistingSystemHashesAsync(hashes, SlicerType.OrcaSlicer, hCt),
                        _processProfileRepo.AddRangeAsync,
                        _processProfileRepo.AddAsync,
                        p => ProcessIdentity(p.Name, p.PrinterModelId), reseedProcessNames,
                        ct);

                    foreach (ProcessProfile addedProfile in added)
                    {
                        imported++;

                        // Emit progress event
                        await _slicerHubContext.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Administrators).SendAsync("profileimported", new
                        {
                            profileName = string.IsNullOrEmpty(addedProfile.Name) ? $"{addedProfile.Quality} ({addedProfile.LayerHeight}mm)" : addedProfile.Name,
                            profileType = "Process",
                            count = imported
                        }, cancellationToken: ct);
                    }

                    skipped += batchSkipped;
                    errors += batchErrors;
                }
            }
        }

        // Emit completion event
        await _slicerHubContext.Clients.Group(Farm.Infrastructure.Security.AuthorizedHubGroups.Administrators).SendAsync("profileimportcompleted", new
        {
            imported,
            skipped,
            errors,
            deleted = deletedCount,
            message = $"Successfully imported {imported} OrcaSlicer profiles (deleted {deletedCount} old, skipped {skipped} duplicates, {errors} failed)"
        }, cancellationToken: ct);

        return new
        {
            imported,
            deleted = deletedCount,
            skipped,
            errors,
            manufacturersProcessed = catalogManufacturerNames.Count,
            modelsProcessed = catalogModelNames.Count,
            orcaslicerVersion = orcaVersion,
            message = $"Force-reseeded {imported} system OrcaSlicer profiles from {catalogManufacturerNames.Count} catalog manufacturers and {catalogModelNames.Count} printer models (deleted {deletedCount} old, skipped {skipped} duplicates, {errors} failed)"
        };
    }

    /// <summary>
    /// Deletes all system profiles (IsSystem=true) from the database.
    /// This is used for Phase 3 cleanup to remove duplicated system profiles.
    /// After this operation, system profiles should only be fetched from OrcaSlicer worker.
    /// </summary>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>Object containing counts of deleted machine, process, and filament profiles</returns>
    /// <remarks>
    /// Custom profiles (IsSystem=false) are preserved. This operation is idempotent.
    /// </remarks>
    public async Task<object> DeleteAllSystemProfilesAsync(CancellationToken ct)
    {
        _logger.LogInformation("[Phase3Cleanup] Starting deletion of all system profiles from database");

        int deletedMachineCount = await _machineProfileRepo.DeleteSystemProfilesAsync(SlicerType.OrcaSlicer, ct);
        int deletedProcessCount = await _processProfileRepo.DeleteSystemProfilesAsync(SlicerType.OrcaSlicer, ct);
        int deletedFilamentCount = await _filamentProfileRepo.DeleteSystemProfilesAsync(SlicerType.OrcaSlicer, ct);

        int totalDeleted = deletedMachineCount + deletedProcessCount + deletedFilamentCount;

        _logger.LogInformation(
            "[Phase3Cleanup] Completed deletion: {DeletedMachineCount} machine, {DeletedProcessCount} process, {DeletedFilamentCount} filament profiles (total: {TotalDeleted})", deletedMachineCount, deletedProcessCount, deletedFilamentCount, totalDeleted);

        return new
        {
            machineProfilesDeleted = deletedMachineCount,
            processProfilesDeleted = deletedProcessCount,
            filamentProfilesDeleted = deletedFilamentCount,
            totalDeleted,
            message = $"Deleted {totalDeleted} system profiles ({deletedMachineCount} machine, {deletedProcessCount} process, {deletedFilamentCount} filament). System profiles will now be served from OrcaSlicer worker."
        };
    }

    /// <summary>
    /// Retrieves the list of currently available profiles from the OrcaSlicer worker service.
    /// </summary>
    /// <param name="httpClient">The HttpClient to use for communicating with the OrcaSlicer worker service</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A read-only list of ProcessProfileDto containing profiles currently available on the worker.
    /// Returns an empty list if the worker is unreachable or has no profiles.
    /// </returns>
    /// <remarks>
    /// This method queries the worker service for its current profile inventory without importing
    /// them into the database. It's useful for:
    /// - Checking what profiles are available on a worker
    /// - Comparing worker inventory with database inventory
    /// - Validating worker connectivity
    /// - Pre-import validation
    ///
    /// The profiles returned are not persisted to the database; use ImportProfileAsync
    /// or SeedSystemProfilesFromWorkerAsync to persist them.
    /// </remarks>
    public async Task<IReadOnlyList<ProcessProfileDto>> GetAvailableProfilesFromWorkerAsync(HttpClient httpClient, CancellationToken ct)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync();
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        HttpResponseMessage response = await httpClient.GetAsync($"{workerUrl}/api/profiles", ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        AllProfilesResponseDto? allProfiles = JsonSerializer.Deserialize<AllProfilesResponseDto>(json, CaseInsensitiveJsonOptions);
        return allProfiles?.ProcessProfiles?.SelectMany(kvp => kvp.Value).ToList() ?? new List<ProcessProfileDto>();
    }

    /// <summary>
    /// Fetches the full profile hierarchy from OrcaSlicer worker organized by manufacturer and model.
    /// </summary>
    /// <param name="httpClient">HTTP client for worker communication</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <param name="engineVersion">Optional exact engine version to query.</param>
    /// <returns>AllProfilesResponseDto with profiles organized by manufacturer hierarchy, or null if worker unavailable</returns>
    public async Task<AllProfilesResponseDto?> GetWorkerProfilesHierarchyAsync(HttpClient httpClient, CancellationToken ct, string? engineVersion = null)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync(engineVersion, ct);
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        HttpResponseMessage response = await httpClient.GetAsync($"{workerUrl}/api/profiles", ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<AllProfilesResponseDto>(json, CaseInsensitiveJsonOptions);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MachineModelProfileDto>> GetWorkerMachineModelsAsync(
        HttpClient httpClient, string manufacturer, string model, string? engineVersion, CancellationToken ct)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync(engineVersion, ct);
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string url = $"{workerUrl}/api/profiles/machine-models?manufacturer={Uri.EscapeDataString(manufacturer)}&model={Uri.EscapeDataString(model)}";
        using HttpResponseMessage response = await httpClient.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<List<MachineModelProfileDto>>(json, CaseInsensitiveJsonOptions)
            ?? throw new JsonException("Worker returned empty machine model metadata");
    }

    /// <inheritdoc />
    public async Task<AllProfilesResponseDto?> GetCatalogFilteredWorkerHierarchyAsync(HttpClient httpClient, CancellationToken ct)
    {
        AllProfilesResponseDto? workerHierarchy = await GetWorkerProfilesHierarchyAsync(httpClient, ct);
        if (workerHierarchy is null)
        {
            return null;
        }

        // Build a set of catalog manufacturer names (case-insensitive) for fast lookup
        (IReadOnlyList<ManufacturerDto> catalogManufacturers, _) = await _catalogService.GetManufacturersAsync(ct);
        HashSet<string> catalogManufacturerNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (ManufacturerDto m in catalogManufacturers)
        {
            catalogManufacturerNames.Add(m.Name);
        }

        // Filter ByHierarchy to only include manufacturers in the catalog
        AllProfilesResponseDto filtered = new();

        foreach ((string manufacturerKey, ManufacturerProfilesDto mfgProfiles) in workerHierarchy.ByHierarchy)
        {
            if (!catalogManufacturerNames.Contains(manufacturerKey) && !catalogManufacturerNames.Contains(mfgProfiles.Name))
            {
                continue;
            }

            filtered.ByHierarchy[manufacturerKey] = mfgProfiles;
        }

        // Filter flat profile dictionaries the same way
        foreach ((string key, IList<MachineProfileDto> profiles) in workerHierarchy.MachineProfiles)
        {
            if (catalogManufacturerNames.Contains(key))
            {
                filtered.MachineProfiles[key] = profiles;
            }
        }

        foreach ((string key, IList<FilamentProfileDto> profiles) in workerHierarchy.FilamentProfiles)
        {
            if (catalogManufacturerNames.Contains(key))
            {
                filtered.FilamentProfiles[key] = profiles;
            }
        }

        foreach ((string key, IList<ProcessProfileDto> profiles) in workerHierarchy.ProcessProfiles)
        {
            if (catalogManufacturerNames.Contains(key))
            {
                filtered.ProcessProfiles[key] = profiles;
            }
        }

        // Also include MachineModelProfiles that match catalog manufacturers
        foreach ((string key, IList<MachineModelProfileDto> profiles) in workerHierarchy.MachineModelProfiles)
        {
            if (catalogManufacturerNames.Contains(key))
            {
                filtered.MachineModelProfiles[key] = profiles;
            }
        }

        return filtered;
    }

    /// <inheritdoc />
    public async Task<AllProfilesResponseDto?> GetCatalogAttributedWorkerHierarchyAsync(
        HttpClient httpClient,
        string scope,
        CancellationToken ct)
    {
        AllProfilesResponseDto? workerHierarchy =
            await GetWorkerProfilesHierarchyAsync(httpClient, ct);
        if (workerHierarchy is null)
        {
            return null;
        }

        (Dictionary<string, string> manufacturerByAlias, HashSet<string> catalogManufacturerNames) =
            await LoadCatalogAttributionAsync(ct);
        AllProfilesResponseDto attributed = new()
        {
            ByHierarchy = new Dictionary<string, ManufacturerProfilesDto>(
                StringComparer.OrdinalIgnoreCase),
            MachineModelProfiles = new Dictionary<string, IList<MachineModelProfileDto>>(
                StringComparer.OrdinalIgnoreCase),
            MachineProfiles = new Dictionary<string, IList<MachineProfileDto>>(
                StringComparer.OrdinalIgnoreCase),
            FilamentProfiles = new Dictionary<string, IList<FilamentProfileDto>>(
                StringComparer.OrdinalIgnoreCase),
            ProcessProfiles = new Dictionary<string, IList<ProcessProfileDto>>(
                StringComparer.OrdinalIgnoreCase)
        };
        Dictionary<string, HashSet<string>> resolvedByWorkerManufacturer =
            AttributeHierarchy(
                workerHierarchy.ByHierarchy,
                attributed.ByHierarchy,
                manufacturerByAlias,
                catalogManufacturerNames,
                scope);

        foreach ((string workerManufacturer, IList<MachineProfileDto> profiles)
                 in workerHierarchy.MachineProfiles)
        {
            foreach (MachineProfileDto profile in profiles)
            {
                string resolvedManufacturer = profile.PrinterModel is not null
                    && manufacturerByAlias.TryGetValue(profile.PrinterModel, out string? profileManufacturer)
                        ? profileManufacturer
                        : ResolveFlatManufacturer(workerManufacturer, resolvedByWorkerManufacturer);
                profile.Manufacturer = resolvedManufacturer;
                AddFlat(attributed.MachineProfiles, resolvedManufacturer, profile, scope, catalogManufacturerNames);
            }
        }

        foreach ((string workerManufacturer, IList<MachineModelProfileDto> profiles)
                 in workerHierarchy.MachineModelProfiles)
        {
            foreach (MachineModelProfileDto profile in profiles)
            {
                string resolvedManufacturer = manufacturerByAlias.GetValueOrDefault(
                    profile.Name,
                    ResolveFlatManufacturer(workerManufacturer, resolvedByWorkerManufacturer));
                profile.Manufacturer = resolvedManufacturer;
                AddFlat(attributed.MachineModelProfiles, resolvedManufacturer, profile, scope, catalogManufacturerNames);
            }
        }

        RekeyFlat(
            workerHierarchy.FilamentProfiles,
            attributed.FilamentProfiles,
            resolvedByWorkerManufacturer,
            scope,
            catalogManufacturerNames);
        RekeyFlat(
            workerHierarchy.ProcessProfiles,
            attributed.ProcessProfiles,
            resolvedByWorkerManufacturer,
            scope,
            catalogManufacturerNames);

        return attributed;
    }

    /// <inheritdoc />
    public async Task<MachineSummaryHierarchyDto?> GetCatalogAttributedMachineSummaryAsync(
        HttpClient httpClient,
        string scope,
        CancellationToken ct)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync(null, ct);
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        MachineSummaryHierarchyDto? workerSummary;
        try
        {
            workerSummary = await FetchWorkerMachineSummaryAsync(httpClient, workerUrl, ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // HttpClient.Timeout elapsed while the worker was sending headers or body.
            throw new HttpRequestException("OrcaSlicer worker timed out returning machine profiles", ex);
        }

        if (workerSummary is null)
        {
            return null;
        }

        // Reuse the full-hierarchy attribution so both views produce identical keys and manufacturers.
        Dictionary<string, ManufacturerProfilesDto> workerHierarchy = new();
        foreach ((string manufacturerKey, ManufacturerMachineSummaryDto manufacturer) in workerSummary.ByHierarchy)
        {
            ManufacturerProfilesDto profiles = new() { Name = manufacturer.Name };
            foreach ((string modelKey, PrinterModelMachineSummaryDto model) in manufacturer.Models)
            {
                profiles.Models[modelKey] = new PrinterModelProfilesDto
                {
                    Name = model.Name,
                    ModelId = model.ModelId,
                    MachineProfiles = model.MachineProfiles
                        .Select(machine => new MachineProfileDto
                        {
                            Name = machine.Name,
                            Manufacturer = machine.Manufacturer,
                            NozzleDiameter = machine.NozzleDiameter
                        })
                        .ToList()
                };
            }

            workerHierarchy[manufacturerKey] = profiles;
        }

        (Dictionary<string, string> manufacturerByAlias, HashSet<string> catalogManufacturerNames) =
            await LoadCatalogAttributionAsync(ct);
        Dictionary<string, ManufacturerProfilesDto> attributed = new(StringComparer.OrdinalIgnoreCase);
        _ = AttributeHierarchy(workerHierarchy, attributed, manufacturerByAlias, catalogManufacturerNames, scope);

        MachineSummaryHierarchyDto summary = new()
        {
            ByHierarchy = new Dictionary<string, ManufacturerMachineSummaryDto>(StringComparer.OrdinalIgnoreCase)
        };
        foreach ((string manufacturerKey, ManufacturerProfilesDto manufacturer) in attributed)
        {
            ManufacturerMachineSummaryDto manufacturerSummary = new()
            {
                Name = manufacturer.Name,
                Models = new Dictionary<string, PrinterModelMachineSummaryDto>(StringComparer.OrdinalIgnoreCase)
            };
            foreach ((string modelKey, PrinterModelProfilesDto model) in manufacturer.Models)
            {
                manufacturerSummary.Models[modelKey] = new PrinterModelMachineSummaryDto
                {
                    Name = model.Name,
                    ModelId = model.ModelId,
                    MachineProfiles = model.MachineProfiles.Select(MachineProfileSummaryDto.From).ToList()
                };
            }

            summary.ByHierarchy[manufacturerKey] = manufacturerSummary;
        }

        return summary;
    }

    private static async Task<MachineSummaryHierarchyDto?> FetchWorkerMachineSummaryAsync(
        HttpClient httpClient,
        string workerUrl,
        CancellationToken ct)
    {
        // Both responses are small and fully buffered, so HttpClient.Timeout bounds headers and body.
        using HttpResponseMessage response = await httpClient.GetAsync($"{workerUrl}/api/profiles/machine-summary", ct);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            await EnsureWorkerSuccessAsync(response, ct);
            return await response.Content.ReadFromJsonAsync<MachineSummaryHierarchyDto>(CaseInsensitiveJsonOptions, ct);
        }

        // Workers predating issue #4334 lack the summary route; their flat machine list is grouped
        // identically to their hierarchy and avoids transferring filament and process profiles.
        using HttpResponseMessage legacy = await httpClient.GetAsync($"{workerUrl}/api/profiles/machine", ct);
        await EnsureWorkerSuccessAsync(legacy, ct);
        Dictionary<string, List<MachineProfileDto>>? machinesByManufacturer =
            await legacy.Content.ReadFromJsonAsync<Dictionary<string, List<MachineProfileDto>>>(CaseInsensitiveJsonOptions, ct);
        return machinesByManufacturer is null
            ? null
            : MachineSummaryHierarchyDto.FromMachines(machinesByManufacturer.Values.SelectMany(machines => machines));
    }

    private static async Task EnsureWorkerSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }
    }

    private async Task<(Dictionary<string, string> ManufacturerByAlias, HashSet<string> CatalogManufacturerNames)>
        LoadCatalogAttributionAsync(CancellationToken ct)
    {
        IReadOnlyList<SlicerModelAliasEntry> aliases =
            await _aliasService.ListAliasesAsync("OrcaSlicer", ct);
        (IReadOnlyList<PrinterModelDto> models, _) =
            await _catalogService.GetModelsAsync(null, ct);
        (IReadOnlyList<ManufacturerDto> manufacturers, _) =
            await _catalogService.GetManufacturersAsync(ct);

        Dictionary<Guid, Guid> manufacturerIdByModelId =
            models.ToDictionary(model => model.Id, model => model.ManufacturerId);
        Dictionary<Guid, string> manufacturerNameById =
            manufacturers.ToDictionary(manufacturer => manufacturer.Id, manufacturer => manufacturer.Name);
        Dictionary<string, string> manufacturerByAlias =
            new(StringComparer.OrdinalIgnoreCase);

        foreach (SlicerModelAliasEntry alias in aliases)
        {
            if (manufacturerIdByModelId.TryGetValue(alias.PrinterModelId, out Guid manufacturerId)
                && manufacturerNameById.TryGetValue(manufacturerId, out string? manufacturerName))
            {
                manufacturerByAlias[alias.SlicerModelName] = manufacturerName;
            }
        }

        HashSet<string> catalogManufacturerNames =
            manufacturers.Select(manufacturer => manufacturer.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (manufacturerByAlias, catalogManufacturerNames);
    }

    /// <summary>
    /// Re-keys worker hierarchy models under catalog manufacturers, mutating each machine's
    /// manufacturer, and returns the catalog manufacturers each worker manufacturer resolved to.
    /// </summary>
    private Dictionary<string, HashSet<string>> AttributeHierarchy(
        Dictionary<string, ManufacturerProfilesDto> workerHierarchy,
        Dictionary<string, ManufacturerProfilesDto> destination,
        Dictionary<string, string> manufacturerByAlias,
        HashSet<string> catalogManufacturerNames,
        string scope)
    {
        Dictionary<string, HashSet<string>> resolvedByWorkerManufacturer =
            new(StringComparer.OrdinalIgnoreCase);

        foreach ((string workerManufacturer, ManufacturerProfilesDto workerProfiles)
                 in workerHierarchy)
        {
            foreach ((string modelKey, PrinterModelProfilesDto modelProfiles)
                     in workerProfiles.Models)
            {
                string alias = string.IsNullOrWhiteSpace(modelProfiles.ModelId)
                    ? modelKey
                    : modelProfiles.ModelId;
                string resolvedManufacturer = manufacturerByAlias.GetValueOrDefault(
                    alias,
                    workerManufacturer);

                if (!resolvedByWorkerManufacturer.TryGetValue(
                        workerManufacturer,
                        out HashSet<string>? resolvedManufacturers))
                {
                    resolvedManufacturers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    resolvedByWorkerManufacturer[workerManufacturer] = resolvedManufacturers;
                }

                _ = resolvedManufacturers.Add(resolvedManufacturer);
                if (resolvedManufacturer == workerManufacturer
                    && workerManufacturer.StartsWith("PrintFarmer-", StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Worker profile model alias {Alias} could not be attributed; keeping manufacturer {Manufacturer}",
                        LogSanitizer.Sanitize(alias),
                        LogSanitizer.Sanitize(workerManufacturer));
                }

                foreach (MachineProfileDto machineProfile in modelProfiles.MachineProfiles)
                {
                    machineProfile.Manufacturer = resolvedManufacturer;
                }

                if (scope == "catalog"
                    && !catalogManufacturerNames.Contains(resolvedManufacturer))
                {
                    continue;
                }

                if (!destination.TryGetValue(
                        resolvedManufacturer,
                        out ManufacturerProfilesDto? targetManufacturer))
                {
                    targetManufacturer = new ManufacturerProfilesDto
                    {
                        Name = resolvedManufacturer,
                        Models = new Dictionary<string, PrinterModelProfilesDto>(
                            StringComparer.OrdinalIgnoreCase)
                    };
                    destination[resolvedManufacturer] = targetManufacturer;
                }

                if (targetManufacturer.Models.ContainsKey(modelKey))
                {
                    _logger.LogWarning(
                        "Catalog-attributed worker hierarchy model {Model} collides under manufacturer {Manufacturer}; using the last worker entry",
                        LogSanitizer.Sanitize(modelKey),
                        LogSanitizer.Sanitize(resolvedManufacturer));
                }

                targetManufacturer.Models[modelKey] = modelProfiles;
            }
        }

        return resolvedByWorkerManufacturer;
    }

    private static string ResolveFlatManufacturer(
        string workerManufacturer,
        IReadOnlyDictionary<string, HashSet<string>> resolvedByWorkerManufacturer) =>
        resolvedByWorkerManufacturer.TryGetValue(workerManufacturer, out HashSet<string>? resolved)
        && resolved.Count == 1
            ? resolved.Single()
            : workerManufacturer;

    private static void RekeyFlat<T>(
        IReadOnlyDictionary<string, IList<T>> source,
        IDictionary<string, IList<T>> destination,
        IReadOnlyDictionary<string, HashSet<string>> resolvedByWorkerManufacturer,
        string scope,
        IReadOnlySet<string> catalogManufacturerNames)
    {
        foreach ((string workerManufacturer, IList<T> profiles) in source)
        {
            string resolvedManufacturer =
                ResolveFlatManufacturer(workerManufacturer, resolvedByWorkerManufacturer);
            foreach (T profile in profiles)
            {
                AddFlat(destination, resolvedManufacturer, profile, scope, catalogManufacturerNames);
            }
        }
    }

    private static void AddFlat<T>(
        IDictionary<string, IList<T>> destination,
        string manufacturer,
        T profile,
        string scope,
        IReadOnlySet<string> catalogManufacturerNames)
    {
        if (scope == "catalog" && !catalogManufacturerNames.Contains(manufacturer))
        {
            return;
        }

        if (!destination.TryGetValue(manufacturer, out IList<T>? profiles))
        {
            profiles = new List<T>();
            destination[manufacturer] = profiles;
        }

        profiles.Add(profile);
    }

    /// <summary>
    /// Fetches machine profiles for a specific manufacturer and model from the OrcaSlicer worker.
    /// </summary>
    public async Task<IReadOnlyList<MachineProfileDto>> GetMachineProfilesForModelAsync(
        HttpClient httpClient,
        string manufacturer,
        string model,
        CancellationToken ct,
        string? engineVersion = null)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync(engineVersion);
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string url = $"{workerUrl}/api/profiles/machine/{Uri.EscapeDataString(manufacturer)}/{Uri.EscapeDataString(model)}";
        _logger.LogInformation("Fetching machine profiles from worker: {Url}", LogSanitizer.Sanitize(url));

        HttpResponseMessage response = await httpClient.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        List<MachineProfileDto>? profiles = JsonSerializer.Deserialize<List<MachineProfileDto>>(json, CaseInsensitiveJsonOptions);
        return profiles ?? new List<MachineProfileDto>();
    }

    /// <summary>
    /// Fetches machine profiles by OrcaSlicer alias (printer_model) from the worker.
    /// The alias is the exact printer_model value (e.g., "Thinker X400", "RatRig V-Core 4 HYBRID 400").
    /// </summary>
    public async Task<IReadOnlyList<MachineProfileDto>> GetMachineProfilesByAliasAsync(
        HttpClient httpClient,
        string printerModel,
        CancellationToken ct,
        string? engineVersion = null)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync(engineVersion);
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string url = $"{workerUrl}/api/profiles/machine/{Uri.EscapeDataString(printerModel)}";
        _logger.LogInformation("Fetching machine profiles by alias from worker: {Url}", url);

        HttpResponseMessage response = await httpClient.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        List<MachineProfileDto>? profiles = JsonSerializer.Deserialize<List<MachineProfileDto>>(json, CaseInsensitiveJsonOptions);
        return profiles ?? new List<MachineProfileDto>();
    }

    /// <summary>
    /// Fetches machine profiles for a catalog model by aggregating configured OrcaSlicer aliases.
    /// </summary>
    public async Task<IReadOnlyList<MachineProfileDto>> GetMachineProfilesForCatalogModelAsync(
        HttpClient httpClient,
        IEnumerable<string> orcaAliases,
        CancellationToken ct,
        string? engineVersion = null)
    {
        List<string> aliases = orcaAliases
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => alias.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Dictionary<string, MachineProfileDto> profilesByKey = new(StringComparer.OrdinalIgnoreCase);

        foreach (string alias in aliases)
        {
            IReadOnlyList<MachineProfileDto> profiles = await GetMachineProfilesByAliasAsync(httpClient, alias, ct, engineVersion);
            if (profiles.Count == 0)
            {
                _logger.LogDebug("No machine profiles found for OrcaSlicer alias '{Alias}'", alias);
                continue;
            }

            foreach (MachineProfileDto profile in profiles)
            {
                string key = $"{profile.Manufacturer}|{profile.Name}";
                profilesByKey.TryAdd(key, profile);
            }
        }

        return profilesByKey.Values.ToList();
    }

    /// <summary>
    /// Fetches process profiles compatible with specific machines from the OrcaSlicer worker.
    /// </summary>
    public async Task<IReadOnlyList<ProcessProfileDto>> GetProcessProfilesForMachinesAsync(
        HttpClient httpClient,
        IEnumerable<string> machineNames,
        CancellationToken ct,
        string? engineVersion = null)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync(engineVersion);
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string url = $"{workerUrl}/api/profiles/process/for-machines";
        _logger.LogInformation("Fetching process profiles for machines from worker: {Url}", url);

        var request = new { machineNames = machineNames.ToList() };
        string requestJson = JsonSerializer.Serialize(request);
        using var content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json");

        HttpResponseMessage response = await httpClient.PostAsync(url, content, ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        List<ProcessProfileDto>? profiles = JsonSerializer.Deserialize<List<ProcessProfileDto>>(json, CaseInsensitiveJsonOptions);
        return profiles ?? new List<ProcessProfileDto>();
    }

    /// <summary>
    /// Fetches filament profiles compatible with specific machines from the OrcaSlicer worker.
    /// </summary>
    public async Task<IReadOnlyList<FilamentProfileDto>> GetFilamentProfilesForMachinesAsync(
        HttpClient httpClient,
        IEnumerable<string> machineNames,
        CancellationToken ct,
        string? engineVersion = null)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync(engineVersion);
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string url = $"{workerUrl}/api/profiles/filament/for-machines";
        _logger.LogInformation("Fetching filament profiles for machines from worker: {Url}", url);

        var request = new { machineNames = machineNames.ToList() };
        string requestJson = JsonSerializer.Serialize(request);
        using var content = new StringContent(requestJson, System.Text.Encoding.UTF8, "application/json");

        HttpResponseMessage response = await httpClient.PostAsync(url, content, ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        List<FilamentProfileDto>? profiles = JsonSerializer.Deserialize<List<FilamentProfileDto>>(json, CaseInsensitiveJsonOptions);
        return profiles ?? new List<FilamentProfileDto>();
    }

    /// <summary>
    /// Fetches template filament profiles from OrcaFilamentLibrary (universal profiles).
    /// </summary>
    public async Task<IReadOnlyList<FilamentProfileDto>> GetFilamentTemplatesAsync(
        HttpClient httpClient,
        CancellationToken ct)
    {
        string? workerUrl = await GetOrcaSlicerWorkerUrlAsync();
        if (string.IsNullOrEmpty(workerUrl))
        {
            throw new HttpRequestException("OrcaSlicer worker not found in registry");
        }

        string url = $"{workerUrl}/api/profiles/filament/templates";
        _logger.LogInformation("Fetching filament templates from worker: {Url}", url);

        HttpResponseMessage response = await httpClient.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Worker returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
        }

        string json = await response.Content.ReadAsStringAsync(ct);
        List<FilamentProfileDto>? profiles = JsonSerializer.Deserialize<List<FilamentProfileDto>>(json, CaseInsensitiveJsonOptions);
        return profiles ?? new List<FilamentProfileDto>();
    }

    /// <inheritdoc />
    public async Task<ImportedProfileNamesDto> GetImportedProfileNamesForModelAsync(
        Guid printerModelId,
        ProfileViewer viewer,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        _logger.LogInformation("[GetImportedProfileNamesForModel] Getting imported profile names for model: {PrinterModelId}", printerModelId);

        // Get all OrcaSlicer machine profiles for this model
        IReadOnlyList<MachineProfile> machineProfiles = await _machineProfileRepo.GetByEngineAsync(
            SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);

        List<string> machineNames = machineProfiles
            .Where(p => p.PrinterModelId == printerModelId && !string.IsNullOrEmpty(p.Name) && viewer.CanView(p))
            .Select(p => p.Name!)
            .ToList();

        // Get all OrcaSlicer process profiles for this model
        IReadOnlyList<ProcessProfile> processProfiles = await _processProfileRepo.GetByEngineAsync(
            SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);

        List<string> processNames = processProfiles
            .Where(p => p.PrinterModelId == printerModelId && !string.IsNullOrEmpty(p.Name) && viewer.CanView(p))
            .Select(p => p.Name!)
            .ToList();

        // Get all OrcaSlicer filament profiles (filaments are global, not tied to model)
        // We return all imported filament profile names since they're shared across models
        IReadOnlyList<FilamentProfile> filamentProfiles = await _filamentProfileRepo.GetByEngineAsync(
            SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);

        List<string> filamentNames = filamentProfiles
            .Where(p => !string.IsNullOrEmpty(p.Name) && viewer.CanView(p))
            .Select(p => p.Name!)
            .ToList();

        _logger.LogDebug("[GetImportedProfileNamesForModel] Found {MachineNamesCount} machines, {ProcessNamesCount} processes, {FilamentNamesCount} filaments for model {PrinterModelId}", machineNames.Count, processNames.Count, filamentNames.Count, printerModelId);

        return new ImportedProfileNamesDto
        {
            MachineProfileNames = machineNames,
            ProcessProfileNames = processNames,
            FilamentProfileNames = filamentNames
        };
    }

    /// <summary>
    /// Retrieves profiles that are compatible with a specific printer.
    /// </summary>
    /// <param name="printerId">The unique identifier of the printer</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A read-only list of SlicerProfileListItemDto containing profiles compatible with the printer.
    /// </returns>
    /// <remarks>
    /// This method determines which profiles are suitable for a given printer by:
    /// - Looking up the printer in the database
    /// - Finding profiles that are compatible with the printer's capabilities
    /// - Returning system OrcaSlicer profiles that match the printer type
    ///
    /// This is typically used to populate profile selection dropdowns in the UI
    /// when a specific printer is selected.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">Thrown if the printer with the specified ID is not found</exception>
    public async Task<IReadOnlyList<SlicerProfileListItemDto>> GetAvailableProfilesForPrinterAsync(Guid printerId, CancellationToken ct)
    {
        _logger.LogInformation("[GetAvailableProfilesForPrinterAsync] Getting available profiles for printer: {PrinterId}", printerId);
        Printer? printer = await _unitOfWork.Printers.FindByIdAsync(printerId, ct);
        if (printer is null)
        {
            _logger.LogError("[GetAvailableProfilesForPrinterAsync] Printer not found with ID: {PrinterId}", printerId);
            throw new KeyNotFoundException($"Printer with ID {printerId} not found");
        }

        _logger.LogDebug("[GetAvailableProfilesForPrinterAsync] Found printer: {PrinterName} (ModelId: {ModelId})", printer.Name, printer.ModelId);

        // Resolve the OrcaSlicer aliases for this printer's model. Catalog aliases are the source of truth.
        IEnumerable<SlicerModelAliasDto> aliases = await _catalogService.GetModelAliasesAsync(printer.ModelId, ct);
        List<string> orcaAliases = aliases
            .Where(a => string.Equals(a.SlicerType, "OrcaSlicer", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.SlicerModelName)
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => alias.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (orcaAliases.Count == 0)
        {
            PrinterModelDto? catalogModel = await _catalogService.GetModelByIdAsync(
                printer.ModelId,
                ct);
            string modelName = catalogModel?.Name ?? printer.ModelId.ToString();
            _logger.LogWarning("[GetAvailableProfilesForPrinterAsync] No OrcaSlicer aliases for model {ModelId}", printer.ModelId);
            throw new ProfileLookupNotFoundException(
                "no_profiles_for_model",
                $"OrcaSlicer ships no machine profiles for model '{modelName}', and no custom profile family exists for it.");
        }

        _logger.LogInformation("[GetAvailableProfilesForPrinterAsync] Using {AliasCount} OrcaSlicer aliases for printer {PrinterName}", orcaAliases.Count, printer.Name);

        try
        {
            using HttpClient httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };

            // Get machine profiles matching this printer's aliases from the worker
            IReadOnlyList<MachineProfileDto> machines = await GetMachineProfilesForCatalogModelAsync(httpClient, orcaAliases, ct);
            if (machines.Count == 0)
            {
                _logger.LogWarning("[GetAvailableProfilesForPrinterAsync] No machine profiles found for OrcaSlicer aliases {Aliases}", string.Join(", ", orcaAliases));
                string attemptedAliases = string.Join(
                    ", ",
                    orcaAliases.Select(alias => $"'{alias}'"));
                throw new ProfileLookupNotFoundException(
                    "alias_matched_no_profiles",
                    $"Tried OrcaSlicer model name(s) {attemptedAliases}; the slicer worker has no matching profiles.");
            }

            List<string> machineNames = machines.Select(m => m.Name).ToList();
            _logger.LogDebug("[GetAvailableProfilesForPrinterAsync] Found {Count} machine profiles, fetching compatible process profiles", machines.Count);

            // Get process profiles compatible with those machines
            IReadOnlyList<ProcessProfileDto> processProfiles = await GetProcessProfilesForMachinesAsync(httpClient, machineNames, ct);
            _logger.LogInformation("[GetAvailableProfilesForPrinterAsync] Found {Count} process profiles for printer {PrinterName}", processProfiles.Count, printer.Name);

            return processProfiles.Select(p => new SlicerProfileListItemDto
            {
                Id = Guid.NewGuid(),
                Name = p.Name,
                SlicerType = "OrcaSlicer",
                Quality = p.Quality,
                LayerHeight = p.LayerHeight,
                InfillPercentage = p.InfillPercentage,
                IsSystem = true,
                IsPublic = false,
                Hash = string.Empty
            }).ToList();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[GetAvailableProfilesForPrinterAsync] Worker unavailable");
            throw;
        }
    }

    /// <summary>
    /// Performs a bulk import of multiple profiles for a specific printer from existing system profiles.
    /// </summary>
    /// <param name="printerId">The unique identifier of the target printer</param>
    /// <param name="request">The bulk import request containing profile IDs to import</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A BulkProfileImportResultDto containing:
    /// - PrinterId: The ID of the target printer
    /// - PrinterName: The name of the target printer
    /// - Imported: List of successfully imported profiles
    /// - Duplicated: List of profiles that were skipped as duplicates
    /// </returns>
    /// <remarks>
    /// This method enables quick profile assignment to a printer by selecting multiple profiles
    /// at once. It handles:
    /// - Validating the printer exists
    /// - Checking for duplicate profiles
    /// - Recording profile assignments
    /// - Returning detailed import results
    ///
    /// Use this for bulk-assigning profiles to newly configured printers or updating a printer's
    /// available profiles all at once.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if request is null</exception>
    /// <exception cref="ArgumentException">Thrown if profileIds list is null or empty</exception>
    /// <exception cref="KeyNotFoundException">Thrown if the printer is not found</exception>
    public async Task<BulkProfileImportResultDto> BulkImportProfilesForPrinterAsync(Guid printerId, BulkProfileImportRequest request, CancellationToken ct)
    {
        int profileCount = request.ProfileIds?.Count ?? 0;
        _logger.LogInformation("[BulkImportProfilesForPrinterAsync] Bulk importing {ProfileCount} profiles for printer: {PrinterId}", profileCount, printerId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.ProfileIds == null || request.ProfileIds.Count == 0)
        {
            _logger.LogError("[BulkImportProfilesForPrinterAsync] profileIds list is required and must not be empty");
            throw new ArgumentException("profileIds list is required and must not be empty", nameof(request));
        }

        Printer? printer = await _unitOfWork.Printers.FindByIdAsync(printerId, ct);
        if (printer is null)
        {
            _logger.LogError("[BulkImportProfilesForPrinterAsync] Printer not found with ID: {PrinterId}", printerId);
            throw new KeyNotFoundException($"Printer with ID {printerId} not found");
        }

        _logger.LogDebug("[BulkImportProfilesForPrinterAsync] Found printer: {PrinterName}, retrieving system profiles", printer.Name);
        IReadOnlyList<ProcessProfile> allSystemProfiles = await _processProfileRepo.GetByEngineAsync(SlicerType.OrcaSlicer, includeSystem: true, userId: null, ct);
        List<ProcessProfile> profilesToImport = allSystemProfiles
            .Where(p => p.IsSystem && request.ProfileIds.Contains(p.Id))
            .ToList();

        if (profilesToImport.Count == 0)
        {
            throw new ArgumentException("No valid system profiles found for import", nameof(request));
        }

        int imported = 0;
        int duplicated = 0;

        foreach (ProcessProfile systemProfile in profilesToImport)
        {
            try
            {
                ProcessProfile userProfile = new ProcessProfile
                {
                    Id = Guid.NewGuid(),
                    Name = systemProfile.Name,
                    Description = $"Imported from system profile for {printer.Name}",
                    SlicerType = systemProfile.SlicerType,
                    RawJson = systemProfile.RawJson,
                    SettingsJson = systemProfile.SettingsJson,
                    Hash = systemProfile.Hash,
                    Material = systemProfile.Material,
                    NozzleTemperature = systemProfile.NozzleTemperature,
                    BedTemperature = systemProfile.BedTemperature,
                    IsSystem = false,
                    IsDefault = false,
                    IsPublic = request.MakePublic ?? false,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                _ = await _processProfileRepo.AddOrUpdateFromImportAsync(userProfile, allowSystemOverride: false, ct);
                imported++;
            }
            catch (Exception ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException ||
                                       ex.InnerException?.Message?.Contains("UNIQUE constraint failed") == true)
            {
                duplicated++;
            }
        }

        return new BulkProfileImportResultDto
        {
            PrinterId = printerId,
            PrinterName = printer.Name,
            TotalRequested = request.ProfileIds.Count,
            TotalFound = profilesToImport.Count,
            Imported = imported,
            Duplicated = duplicated
        };
    }

    /// <summary>
    /// Clones profiles from a template printer to another printer or creates a new custom profile set.
    /// </summary>
    /// <param name="request">The clone request containing source printer ID, profile selections, and customization options</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A CloneProfilesResponseDto containing:
    /// - ClonedCount: Number of profiles successfully cloned
    /// - NewProfiles: List of newly created custom profiles from cloning
    /// - SkippedCount: Number of profiles skipped during cloning
    /// </returns>
    /// <remarks>
    /// This method enables quick profile setup for new printers by cloning from existing configurations.
    /// It can:
    /// - Copy profiles from one printer to another
    /// - Customize cloned profiles with new settings (layer height, infill, etc.)
    /// - Create new profiles based on templates
    /// - Preserve relationships between machine, process, and filament profiles
    ///
    /// This is particularly useful for:
    /// - Setting up identical printer configurations
    /// - Creating custom profile variants based on templates
    /// - Bulk customization of profile sets
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if request is null</exception>
    public async Task<CloneProfilesResponseDto> CloneFromTemplateAsync(CloneProfilesRequestDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SourceMachineProfileId == Guid.Empty || request.TargetPrinterId == Guid.Empty)
        {
            throw new ArgumentException("sourceMachineProfileId and targetPrinterId required", nameof(request));
        }

        MachineProfile? sourceMachine = await _machineProfileRepo.GetByIdAsync(request.SourceMachineProfileId, ct);
        if (sourceMachine == null)
        {
            throw new KeyNotFoundException("Machine profile not found");
        }

        Printer? targetPrinter = await _unitOfWork.Printers.FindByIdAsync(request.TargetPrinterId, ct);
        if (targetPrinter == null)
        {
            throw new KeyNotFoundException("Printer not found");
        }

        int cloned = 0;
        IReadOnlyList<ProcessProfile> profiles = await _processProfileRepo.GetSystemOrcaProfilesAsync(ct);
        foreach (ProcessProfile profile in profiles)
        {
            try
            {
                ProcessProfile clone = new ProcessProfile
                {
                    Id = Guid.NewGuid(),
                    Name = profile.Name,
                    Description = $"Cloned for {targetPrinter.Name}",
                    SlicerType = profile.SlicerType,
                    RawJson = profile.RawJson,
                    SettingsJson = profile.SettingsJson,
                    Hash = (profile.Hash ?? string.Empty) + "_clone",
                    Material = profile.Material,
                    NozzleTemperature = profile.NozzleTemperature,
                    BedTemperature = profile.BedTemperature,
                    IsSystem = false,
                    IsDefault = false,
                    IsPublic = false,
                    SpecificPrinterId = request.TargetPrinterId,
                    PrinterModelId = targetPrinter.ModelId,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                await _processProfileRepo.AddAsync(clone, ct);
                cloned++;
            }
            catch
            {
            }
        }

        targetPrinter.TemplateMachineProfileId = request.SourceMachineProfileId;
        await _unitOfWork.SaveChangesAsync(ct);

        return new CloneProfilesResponseDto
        {
            SourceMachineProfileId = request.SourceMachineProfileId,
            SourceMachineName = sourceMachine.Name,
            TargetPrinterId = request.TargetPrinterId,
            TargetPrinterName = targetPrinter.Name,
            ProcessProfilesCloned = cloned,
            FilamentProfilesCloned = 0,
            TotalProfilesCloned = cloned
        };
    }

    /// <summary>
    /// Performs a bulk import of profiles directly from the OrcaSlicer worker service to a printer.
    /// </summary>
    /// <param name="printerId">The unique identifier of the target printer</param>
    /// <param name="request">The bulk import request containing worker URL and profile selection criteria</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A BulkImportFromWorkerResultDto containing:
    /// - PrinterId: The ID of the target printer
    /// - PrinterName: The name of the target printer
    /// - Imported: List of successfully imported profiles
    /// - Duplicated: List of profiles that were skipped as duplicates
    /// </returns>
    /// <remarks>
    /// This method enables direct profile import from the worker service without requiring
    /// profiles to be pre-downloaded into the database. It:
    /// - Communicates with the worker service for current profile inventory
    /// - Downloads selected profiles from the worker
    /// - Imports them into the database
    /// - Assigns them to the specified printer
    /// - Handles duplicate detection
    ///
    /// This is useful for:
    /// - Initial printer setup with latest worker profiles
    /// - Adding new profiles from the worker to an existing printer
    /// - Comparing and syncing worker inventory with database
    ///
    /// The worker URL is typically stored in the database or can be passed in the request.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if request is null</exception>
    /// <exception cref="KeyNotFoundException">Thrown if the printer is not found</exception>
    public async Task<BulkImportFromWorkerResultDto> BulkImportFromWorkerAsync(Guid printerId, BulkImportFromWorkerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Profiles == null || request.Profiles.Count == 0)
        {
            throw new ArgumentException("profiles list is required and must not be empty", nameof(request));
        }

        Printer? printer = await _unitOfWork.Printers.FindByIdAsync(printerId, ct);
        if (printer is null)
        {
            throw new KeyNotFoundException($"Printer with ID {printerId} not found");
        }

        int imported = 0;
        int duplicated = 0;

        foreach (SlicerProfileDto workerProfile in request.Profiles)
        {
            try
            {
                ProcessProfileDto? processProfile = workerProfile.ProcessProfile;
                FilamentProfileDto? filamentProfile = workerProfile.FilamentProfile;
                if (processProfile == null)
                {
                    continue;
                }

                string layerHeight = processProfile.LayerHeight.ToString();
                string infill = processProfile.InfillPercentage.ToString();
                string material = filamentProfile?.Material ?? "Unknown";
                string quality = processProfile.Quality ?? "Standard";

                string profileHash = $"{material}:{quality}:{layerHeight}:{infill}";

                ProcessProfile? existingProfile = await _processProfileRepo.GetByHashAsync(profileHash, ct);
                if (existingProfile != null && existingProfile.SlicerType == SlicerType.OrcaSlicer)
                {
                    duplicated++;
                    continue;
                }

                ProcessProfile userProfile = new ProcessProfile
                {
                    Id = Guid.NewGuid(),
                    Name = $"{material} - {quality} ({layerHeight}mm)",
                    Description = $"Official OrcaSlicer profile imported for {printer.Name}",
                    SlicerType = SlicerType.OrcaSlicer,
                    LayerHeight = processProfile.LayerHeight,
                    InfillPercentage = processProfile.InfillPercentage,
                    PrintSpeed = processProfile.PrintSpeed,
                    EnableSupports = processProfile.Supports,
                    Quality = Enum.TryParse(quality, true, out ProfileQuality q) ? q : ProfileQuality.Standard,
                    Material = material,
                    NozzleTemperature = processProfile.NozzleTemp ?? 210,
                    BedTemperature = processProfile.BedTemp ?? 60,
                    IsSystem = false,
                    IsDefault = false,
                    IsPublic = request.MakePublic ?? false,
                    Hash = profileHash,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                _ = await _processProfileRepo.AddOrUpdateFromImportAsync(userProfile, allowSystemOverride: false, ct);
                imported++;
            }
            catch (Exception ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException ||
                                       ex.InnerException?.Message?.Contains("UNIQUE constraint failed") == true)
            {
                duplicated++;
            }
        }

        return new BulkImportFromWorkerResultDto
        {
            PrinterId = printerId,
            PrinterName = printer.Name,
            Imported = imported,
            Duplicated = duplicated
        };
    }

    /// <summary>
    /// Creates a new process profile with the specified configuration.
    /// </summary>
    /// <param name="req">The profile creation request containing name, slicer type, quality level, and settings</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A ProcessProfileResponseDto containing the created profile's details including ID, name,
    /// configuration parameters, and metadata.
    /// </returns>
    /// <remarks>
    /// This method creates a new custom profile from scratch with:
    /// - User-specified name and description
    /// - Slicer type (OrcaSlicer, PrusaSlicer, etc.)
    /// - Quality preset (Draft, Standard, Fine)
    /// - Detailed settings (layer height, infill, speed, temperature, supports)
    /// - Optional advanced JSON settings
    /// - Public/private visibility settings
    /// - Default profile option
    ///
    /// The created profile is immediately available for use and can be:
    /// - Assigned to printers
    /// - Exported for sharing
    /// - Set as default for the slicer type
    /// - Modified or deleted later
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown if request is null</exception>
    public async Task<ProcessProfileResponseDto> CreateProfileAsync(CreateProcessProfileDto req, CancellationToken ct)
    {
        _logger.LogInformation("[CreateProfileAsync] Creating new profile: {ReqName}, slicerType: {ReqSlicerType}, quality: {ReqQuality}", LogSanitizer.Sanitize(req.Name), LogSanitizer.Sanitize(req.SlicerType), LogSanitizer.Sanitize(req.Quality));
        ArgumentNullException.ThrowIfNull(req);

        (SlicerType slicerType, ProfileQuality quality) = ValidateAndParseEnums(req.SlicerType, req.Quality);

        ProcessProfile profile = new ProcessProfile
        {
            Id = Guid.NewGuid(),
            Name = NormalizeString(req.Name, "Untitled Profile"),
            Description = req.Description,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            RawJson = req.AdvancedSettings ?? "{}",
            SlicerType = slicerType,
            LayerHeight = req.LayerHeight,
            InfillPercentage = req.InfillPercentage,
            PrintSpeed = req.PrintSpeed,
            NozzleTemperature = req.NozzleTemperature,
            BedTemperature = req.BedTemperature,
            EnableSupports = req.EnableSupports,
            Material = NormalizeString(req.Material, "PLA"),
            Quality = quality,
            AdvancedSettings = req.AdvancedSettings,
            IsDefault = req.IsDefault,
            IsPublic = req.IsPublic
        };

        await _repo.AddAsync(profile, ct);

        _logger.LogInformation("Profile created: {ProfileId} - {ProfileName} ({ProfileSlicerType})", profile.Id, LogSanitizer.Sanitize(profile.Name), profile.SlicerType);

        return ToResponseDto(profile);
    }

    /// <summary>
    /// Retrieves a single profile by its unique identifier with full details.
    /// </summary>
    /// <param name="id">The unique identifier of the profile to retrieve</param>
    /// <param name="viewer">Caller whose visibility scope filters private process profiles (issue #3174)</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A ProcessProfileResponseDto containing full profile details including configuration,
    /// metadata, and status information, or null if the profile does not exist.
    /// </returns>
    /// <remarks>
    /// This method retrieves a single profile with all its configuration details.
    /// It's typically used for:
    /// - Editing existing profiles
    /// - Viewing profile details in the UI
    /// - Validating profile existence
    /// - Getting profile metadata for export/import operations
    ///
    /// Returns null if the profile ID does not exist or the profile is another user's private
    /// profile that <paramref name="viewer"/> may not see; no exception is thrown.
    /// </remarks>
    public async Task<ProcessProfileResponseDto?> GetProfileAsync(Guid id, ProfileViewer viewer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        _logger.LogInformation("[GetProfileAsync] Retrieving profile with ID: {Id}", id);
        ProcessProfile? profile = await _repo.FindByIdAsync(id, ct);
        if (profile is null)
        {
            _logger.LogWarning("[GetProfileAsync] Profile not found with ID: {Id}", id);
            return null;
        }

        // Another user's private profile is reported exactly like a missing one so its existence is not disclosed (#3174).
        if (!viewer.CanView(profile))
        {
            _logger.LogWarning("[GetProfileAsync] Profile {Id} is not visible to the caller; reporting not found", id);
            return null;
        }

        _logger.LogDebug("[GetProfileAsync] Retrieved profile: {ProfileName}", profile.Name);
        return ToResponseDto(profile);
    }

    /// <summary>
    /// Retrieves all available profiles in a lightweight summary format.
    /// </summary>
    /// <param name="viewer">Caller whose visibility scope filters private process profiles (issue #3174)</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <returns>
    /// A read-only list of SlicerProfileDto containing all available profiles with summary information
    /// including machine, process, and filament profile associations.
    /// </returns>
    /// <remarks>
    /// This method returns all profiles in a lightweight, associated format that includes:
    /// - Machine profile (hardware configuration)
    /// - Process profile (print quality and speed settings)
    /// - Filament profile (material properties)
    ///
    /// This is typically used for:
    /// - UI profile selectors and lists
    /// - API endpoints that need to return all available profiles
    /// - Profile searching and filtering operations
    /// - Dashboard and overview displays
    ///
    /// Results are sorted by profile name for consistent ordering.
    /// </remarks>
    public async Task<IReadOnlyList<SlicerProfileDto>> GetProfilesAsync(ProfileViewer viewer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        _logger.LogInformation("[GetProfilesAsync] Retrieving all slicer profiles");
        List<ProcessProfile> profiles = (await _repo.GetAllAsync(ct)).Where(viewer.CanView).ToList();
        _logger.LogDebug("[GetProfilesAsync] Retrieved {ProfilesCount} visible profiles, sorting by name", profiles.Count);
        var result = profiles.OrderBy(p => p.Name).Select(ToSummaryDto).ToList();
        _logger.LogDebug("[GetProfilesAsync] Returning {ResultCount} profiles", result.Count);
        return result;
    }

    /// <summary>
    /// Deletes a profile from the database.
    /// </summary>
    /// <param name="id">The unique identifier of the profile to delete</param>
    /// <param name="ct">Cancellation token for the async operation</param>
    /// <remarks>
    /// This method permanently removes a profile from the database. The deletion:
    /// - Removes the profile record from the database
    /// - Removes any associations with printers
    /// - Cannot be undone
    /// - Is logged for audit purposes
    ///
    /// After deletion:
    /// - The profile ID cannot be used to retrieve the profile
    /// - Any printers that used this profile will no longer have it available
    /// - The space is freed in the database
    ///
    /// Note: System profiles should typically not be deleted, only custom/user-created profiles.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">Thrown if the profile with the specified ID is not found</exception>
    public async Task DeleteProfileAsync(Guid id, CancellationToken ct)
    {
        _logger.LogInformation("[DeleteProfileAsync] Deleting profile with ID: {Id}", id);
        ProcessProfile? profile = await _repo.FindByIdAsync(id, ct);
        if (profile is null)
        {
            _logger.LogError("[DeleteProfileAsync] Profile not found with ID: {Id}", id);
            throw new KeyNotFoundException($"Profile with ID {id} not found");
        }

        _logger.LogDebug("[DeleteProfileAsync] Found profile: {ProfileName}, removing from repository", profile.Name);
        await _repo.RemoveAsync(profile, ct);
        _logger.LogInformation("[DeleteProfileAsync] Successfully deleted profile: {ProfileName}", profile.Name);

        _logger.LogInformation("Profile deleted: {Id} - {ProfileName}", id, profile.Name);
    }

    /// <summary>
    /// Deletes multiple profiles by ID, supporting all profile types (machine, process, filament).
    /// </summary>
    /// <param name="profileIds">Collection of profile IDs to delete</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>BulkDeleteResultDto with counts of deleted profiles by type</returns>
    /// <remarks>
    /// Profiles are looked up in machine, process, and filament tables.
    /// Invalid or non-existent IDs are skipped (not treated as errors).
    /// Returns counts of successfully deleted profiles by type.
    /// </remarks>
    public async Task<BulkDeleteResultDto> BulkDeleteProfilesAsync(IEnumerable<Guid> profileIds, CancellationToken ct)
    {
        var result = new BulkDeleteResultDto();
        var idList = profileIds.ToList();
        _logger.LogInformation("[BulkDeleteProfilesAsync] Deleting {IdListCount} profiles", idList.Count);

        foreach (var id in idList)
        {
            // Try machine profiles first
            var machineProfile = await _machineProfileRepo.GetByIdAsync(id, ct);
            if (machineProfile != null)
            {
                await _machineProfileRepo.DeleteAsync(machineProfile, ct);
                result.MachineProfilesDeleted++;
                _logger.LogDebug("[BulkDeleteProfilesAsync] Deleted machine profile: {MachineProfileName}", machineProfile.Name);
                continue;
            }

            // Try process profiles
            var processProfile = await _repo.FindByIdAsync(id, ct);
            if (processProfile != null)
            {
                await _repo.RemoveAsync(processProfile, ct);
                result.ProcessProfilesDeleted++;
                _logger.LogDebug("[BulkDeleteProfilesAsync] Deleted process profile: {ProcessProfileName}", processProfile.Name);
                continue;
            }

            // Try filament profiles
            var filamentProfile = await _filamentProfileRepo.GetByIdAsync(id, ct);
            if (filamentProfile != null)
            {
                await _filamentProfileRepo.DeleteAsync(filamentProfile, ct);
                result.FilamentProfilesDeleted++;
                _logger.LogDebug("[BulkDeleteProfilesAsync] Deleted filament profile: {FilamentProfileName}", filamentProfile.Name);
                continue;
            }

            // Not found in any table
            result.NotFound++;
            _logger.LogWarning("[BulkDeleteProfilesAsync] Profile not found: {Id}", id);
        }

        _logger.LogInformation("[BulkDeleteProfilesAsync] Deleted {ResultTotalDeleted} profiles (machine: {ResultMachineProfilesDeleted}, process: {ResultProcessProfilesDeleted}, filament: {ResultFilamentProfilesDeleted}, not found: {ResultNotFound})", result.TotalDeleted, result.MachineProfilesDeleted, result.ProcessProfilesDeleted, result.FilamentProfilesDeleted, result.NotFound);
        return result;
    }

    /// <summary>
    /// Maps ProcessProfile to ProcessProfileResponseDto with full details including timestamps.
    /// </summary>
    private static ProcessProfileResponseDto ToResponseDto(ProcessProfile profile)
    {
        return new ProcessProfileResponseDto
        {
            Id = profile.Id,
            Name = profile.Name,
            Description = profile.Description,
            SlicerType = profile.SlicerType.ToString(),
            LayerHeight = profile.LayerHeight,
            InfillPercentage = profile.InfillPercentage,
            PrintSpeed = (int)profile.PrintSpeed,
            NozzleTemperature = profile.NozzleTemperature,
            BedTemperature = profile.BedTemperature,
            EnableSupports = profile.EnableSupports,
            Material = profile.Material ?? string.Empty,
            Quality = profile.Quality.ToString(),
            AdvancedSettings = profile.AdvancedSettings,
            IsDefault = profile.IsDefault,
            IsPublic = profile.IsPublic,
            CreatedAt = profile.CreatedAt,
            UpdatedAt = profile.UpdatedAt
        };
    }

    /// <summary>
    /// Maps ProcessProfile to SlicerProfileDto (summary view without timestamps).
    /// Used for list operations where minimal data is needed.
    /// </summary>
    private static SlicerProfileDto ToSummaryDto(ProcessProfile profile)
    {
        return new SlicerProfileDto
        {
            ProcessProfile = new ProcessProfileDto
            {
                Name = profile.Name,
                LayerHeight = profile.LayerHeight,
                InfillPercentage = profile.InfillPercentage,
                PrintSpeed = (int)profile.PrintSpeed,
                Supports = profile.EnableSupports,
                Quality = profile.Quality.ToString(),
                Description = profile.Description,
                Settings = string.IsNullOrEmpty(profile.AdvancedSettings)
                    ? new Dictionary<string, object>()
                    : JsonSerializer.Deserialize<Dictionary<string, object>>(profile.AdvancedSettings) ?? new Dictionary<string, object>()
            }
        };
    }

    /// <summary>
    /// Validates and safely parses SlicerType and ProfileQuality enums.
    /// Returns sensible defaults (PrusaSlicer, Standard) on parse failure.
    /// </summary>
    /// <returns>Tuple of (SlicerType, ProfileQuality)</returns>
    private static (SlicerType SlicerType, ProfileQuality Quality) ValidateAndParseEnums(
        string? slicerTypeStr,
        string? qualityStr)
    {
        SlicerType slicerType = Enum.TryParse(slicerTypeStr, ignoreCase: true, out SlicerType st)
            ? st
            : SlicerType.PrusaSlicer;

        ProfileQuality quality = Enum.TryParse(qualityStr, ignoreCase: true, out ProfileQuality q)
            ? q
            : ProfileQuality.Standard;

        return (slicerType, quality);
    }

    /// <summary>
    /// Normalizes string input: trims whitespace and returns fallback if null or empty.
    /// </summary>
    private static string NormalizeString(string? input, string fallback = "")
    {
        return string.IsNullOrWhiteSpace(input) ? fallback : input.Trim();
    }

    /// <summary>
    /// Selects an OrcaSlicer worker URL for profile browsing / metadata queries.
    /// Issue #578: when <paramref name="engineVersion"/> is supplied, prefer a
    /// worker whose registered <c>SlicerService.Version</c> matches — otherwise
    /// a UI pinned to 2.3.1 could read profile metadata from a 2.4.1 worker
    /// (or vice versa) and hand version-exclusive profile names off to a
    /// worker that has never seen them, producing a "profile not found"
    /// slicing failure at the moment the job is claimed.
    /// </summary>
    /// <param name="engineVersion">
    /// Optional exact engine version string (e.g. "2.4.1"). When null/empty the
    /// caller does not care which version answers the query and any Online
    /// OrcaSlicer worker is acceptable.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for the registry lookup.</param>
    private async Task<string?> GetOrcaSlicerWorkerUrlAsync(
        string? engineVersion = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Query SlicerService entities via ISlicersService (not the old Worker table)
            IReadOnlyList<SlicerService> allSlicers =
                await _slicersService.ListAsync(cancellationToken);

            // SlicerType 1 = OrcaSlicer (per SlicerType enum). Materialize once
            // to avoid multi-enumeration warnings when we probe four times.
            List<SlicerService> orcaCandidates = allSlicers.Where(s =>
                s.SlicerType == 1 &&
                OrcaSlicerProfileCompatibility.IsSupportedVersion(s.Version) &&
                CalibrationContractConstants.AttestsUpstreamSlicer(s.CapabilitiesJson) &&
                !string.IsNullOrEmpty(s.Host)).ToList();

            // Freshness cutoff mirrors SlicersController.ListEnginesAsync
            // (issue #578, Hicks R4 #1). A row can linger with Status="Online"
            // after a worker is killed abruptly — worse, the host it advertised
            // can be reused by a NEW worker running a DIFFERENT engine version
            // before the old row is reaped. Requiring a recent heartbeat before
            // trusting either the Status or the (host, version) mapping closes
            // that wrong-version data-serving gap.
            DateTime freshnessCutoff = DateTime.UtcNow.AddSeconds(-WorkerStatus.OnlineFreshnessSeconds);

            string? trimmedVersion = string.IsNullOrWhiteSpace(engineVersion) ? null : engineVersion.Trim();

            // Preference 1: Fresh, online worker of the requested version.
            SlicerService? orcaWorker = null;
            if (trimmedVersion is not null)
            {
                orcaWorker = orcaCandidates.FirstOrDefault(s =>
                    s.Status == "Online" &&
                    s.LastSeen >= freshnessCutoff &&
                    string.Equals(s.Version?.Trim(), trimmedVersion, StringComparison.OrdinalIgnoreCase));
                if (orcaWorker != null)
                {
                    _logger.LogInformation(
                        "Using OrcaSlicer worker {OrcaWorkerName} (v{Version}) at {OrcaWorkerHost} for version-scoped query",
                        orcaWorker.Name, orcaWorker.Version, orcaWorker.Host);
                    return orcaWorker.Host;
                }

                // Version explicitly requested but no FRESH ONLINE candidate
                // exists. Do NOT fall back to a stale/offline row — the host
                // it advertised may now belong to a different-version worker
                // (Hicks R4 #1). Returning null forces the caller to surface
                // an "engine unavailable" error rather than serving profiles
                // that could mismatch the executing binary.
                _logger.LogWarning(
                    "No fresh online OrcaSlicer worker (v{Version}) found in slicer registry",
                    LogSanitizer.Sanitize(trimmedVersion));
                return null;
            }

            // Preference 2: Any fresh online OrcaSlicer worker (unpinned query).
            orcaWorker = orcaCandidates.FirstOrDefault(s =>
                s.Status == "Online" && s.LastSeen >= freshnessCutoff);
            if (orcaWorker != null)
            {
                _logger.LogInformation(
                    "Using OrcaSlicer worker from registry: {OrcaWorkerName} ({OrcaWorkerId})",
                    orcaWorker.Name,
                    orcaWorker.Id);
                return orcaWorker.Host;
            }

            // Preference 3: any eligible OrcaSlicer worker regardless of status
            // (legacy fallback when no version was requested and nothing is
            // fresh/online). Best-effort browsing only — never used for
            // version-scoped queries.
            orcaWorker = orcaCandidates.FirstOrDefault();
            if (orcaWorker != null)
            {
                _logger.LogWarning(
                    "OrcaSlicer worker {OrcaWorkerName} ({OrcaWorkerId}) is not online, but using its configured endpoint",
                    orcaWorker.Name,
                    orcaWorker.Id);
                return orcaWorker.Host;
            }

            _logger.LogWarning("No OrcaSlicer worker found in slicer registry");
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to query slicer registry: {ExMessage}", ex.Message);
            return null;
        }
    }

    private static string ComputeSha256Hash(string input)
    {
        using SHA256 sha256 = SHA256.Create();
        byte[] hashedBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hashedBytes).ToLower();
    }

    private static async Task<string?> TryGetOrcaVersionAsync(HttpClient httpClient, string workerUrl, CancellationToken ct)
    {
        try
        {
            HttpResponseMessage versionResponse = await httpClient.GetAsync($"{workerUrl}/version", ct);
            if (!versionResponse.IsSuccessStatusCode)
            {
                return null;
            }

            string versionJson = await versionResponse.Content.ReadAsStringAsync(ct);
            using JsonDocument versionDoc = JsonDocument.Parse(versionJson);
            return versionDoc.RootElement.TryGetProperty("orcaslicerVersion", out JsonElement versionElem) && versionElem.ValueKind == JsonValueKind.String
                ? versionElem.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<CloneSingleProfileResponseDto> CloneSingleProfileAsync(CloneSingleProfileRequestDto request, Guid userId, ProfileViewer viewer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(viewer);

        string profileType = request.ProfileType?.ToLowerInvariant() ?? string.Empty;

        return profileType switch
        {
            "process" => await CloneProcessProfileAsync(request, userId, viewer, ct),
            "filament" => await CloneFilamentProfileAsync(request, userId, viewer, ct),
            "machine" => await CloneMachineProfileAsync(request, userId, viewer, ct),
            _ => throw new ArgumentException($"Invalid profile type: '{request.ProfileType}'. Must be 'machine', 'filament', or 'process'.")
        };
    }

    private async Task<CloneSingleProfileResponseDto> CloneProcessProfileAsync(CloneSingleProfileRequestDto request, Guid userId, ProfileViewer viewer, CancellationToken ct)
    {
        ProcessProfile? source = await _processProfileRepo.GetByIdAsync(request.SourceProfileId, ct);

        // Cloning copies the source's full settings, so an invisible source is treated as missing (#3174).
        if (source == null || !viewer.CanView(source))
        {
            throw new KeyNotFoundException($"Process profile with ID {request.SourceProfileId} not found.");
        }

        string newName = !string.IsNullOrWhiteSpace(request.Name) ? request.Name : $"{source.Name} (Custom)";

        ProcessProfile clone = new()
        {
            Id = Guid.NewGuid(),
            Name = newName,
            Description = source.Description,
            SlicerType = source.SlicerType,
            IsSystem = false,
            IsPublic = false,
            CreatedByUserId = userId,
            LayerHeight = source.LayerHeight,
            InfillPercentage = source.InfillPercentage,
            PrintSpeed = source.PrintSpeed,
            NozzleTemperature = source.NozzleTemperature,
            BedTemperature = source.BedTemperature,
            EnableSupports = source.EnableSupports,
            Material = source.Material,
            Quality = source.Quality,
            AdvancedSettings = source.AdvancedSettings,
            SlicerVersion = source.SlicerVersion,
            RawJson = source.RawJson,
            SettingsJson = source.SettingsJson,
            Hash = ComputeSha256Hash($"{userId}{newName}{source.RawJson}{DateTime.UtcNow.Ticks}"),
            CompatiblePrinters = source.CompatiblePrinters,
            PrinterModelId = request.PrinterModelId ?? source.PrinterModelId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await AddOwnedProcessProfileAsync(clone, userId, ct);
        _logger.LogInformation("Cloned process profile '{SourceName}' to '{NewName}' for user {UserId}", LogSanitizer.Sanitize(source.Name), LogSanitizer.Sanitize(newName), userId);

        return new CloneSingleProfileResponseDto
        {
            Id = clone.Id,
            Name = clone.Name,
            ProfileType = "process",
            IsSystem = false
        };
    }

    private async Task<CloneSingleProfileResponseDto> CloneFilamentProfileAsync(CloneSingleProfileRequestDto request, Guid userId, ProfileViewer viewer, CancellationToken ct)
    {
        FilamentProfile? source = await _filamentProfileRepo.GetByIdAsync(request.SourceProfileId, ct);

        // Cloning copies the source's full settings, so an invisible source is treated as missing (#3180).
        if (source == null || !viewer.CanView(source))
        {
            throw new KeyNotFoundException($"Filament profile with ID {request.SourceProfileId} not found.");
        }

        string newName = !string.IsNullOrWhiteSpace(request.Name) ? request.Name : $"{source.Name} (Custom)";

        FilamentProfile clone = new()
        {
            Id = Guid.NewGuid(),
            Name = newName,
            Description = source.Description,
            SlicerType = source.SlicerType,
            IsSystem = false,
            IsPublic = false,
            CreatedByUserId = userId,
            Material = source.Material,
            Manufacturer = source.Manufacturer,
            NozzleTemperature = source.NozzleTemperature,
            BedTemperature = source.BedTemperature,
            PrintSpeed = source.PrintSpeed,
            SlicerVersion = source.SlicerVersion,
            RawJson = source.RawJson,
            SettingsJson = source.SettingsJson,
            Hash = ComputeSha256Hash($"{userId}{newName}{source.RawJson}{DateTime.UtcNow.Ticks}"),
            CompatiblePrinters = NormalizeCompatiblePrintersList(request.CompatiblePrinters) ?? source.CompatiblePrinters,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await AddOwnedFilamentProfileAsync(clone, userId, ct);
        _logger.LogInformation("Cloned filament profile '{SourceName}' to '{NewName}' for user {UserId}", LogSanitizer.Sanitize(source.Name), LogSanitizer.Sanitize(newName), userId);

        return new CloneSingleProfileResponseDto
        {
            Id = clone.Id,
            Name = clone.Name,
            ProfileType = "filament",
            IsSystem = false
        };
    }

    private async Task<CloneSingleProfileResponseDto> CloneMachineProfileAsync(CloneSingleProfileRequestDto request, Guid userId, ProfileViewer viewer, CancellationToken ct)
    {
        MachineProfile? source = await _machineProfileRepo.GetByIdAsync(request.SourceProfileId, ct);

        // Cloning copies the source's full settings, so an invisible source is treated as missing (#3180).
        if (source == null || !viewer.CanView(source))
        {
            throw new KeyNotFoundException($"Machine profile with ID {request.SourceProfileId} not found.");
        }

        string newName = !string.IsNullOrWhiteSpace(request.Name) ? request.Name : $"{source.Name} (Custom)";

        MachineProfile clone = new()
        {
            Id = Guid.NewGuid(),
            Name = newName,
            Description = source.Description,
            SlicerType = source.SlicerType,
            IsSystem = false,
            IsPublic = false,
            CreatedByUserId = userId,
            Manufacturer = source.Manufacturer,
            SlicerVersion = source.SlicerVersion,
            RawJson = source.RawJson,
            SettingsJson = source.SettingsJson,
            Hash = ComputeSha256Hash($"{userId}{newName}{source.RawJson}{DateTime.UtcNow.Ticks}"),
            PrinterModelId = request.PrinterModelId ?? source.PrinterModelId,
            MachineModelProfileId = source.MachineModelProfileId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await AddOwnedMachineProfileAsync(clone, userId, ct);
        _logger.LogInformation("Cloned machine profile '{SourceName}' to '{NewName}' for user {UserId}", LogSanitizer.Sanitize(source.Name), LogSanitizer.Sanitize(newName), userId);

        return new CloneSingleProfileResponseDto
        {
            Id = clone.Id,
            Name = clone.Name,
            ProfileType = "machine",
            IsSystem = false
        };
    }

    /// <inheritdoc />
    public async Task<CustomProfileDto> UploadCustomProfileAsync(UploadProfileRequestDto request, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RawJson))
        {
            throw new ArgumentException("RawJson is required.");
        }

        string profileType = request.ProfileType?.ToLowerInvariant() ?? string.Empty;

        return profileType switch
        {
            "process" => await UploadProcessProfileAsync(request, userId, ct),
            "filament" => await UploadFilamentProfileAsync(request, userId, ct),
            "machine" => await UploadMachineProfileAsync(request, userId, ct),
            _ => throw new ArgumentException($"Invalid profile type: '{request.ProfileType}'. Must be 'machine', 'filament', or 'process'.")
        };
    }

    private async Task<CustomProfileDto> UploadProcessProfileAsync(UploadProfileRequestDto request, Guid userId, CancellationToken ct)
    {
        // Parse the raw JSON to extract profile name if not provided
        string name = request.Name ?? "Uploaded Profile";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(request.RawJson);
            if (string.IsNullOrWhiteSpace(request.Name) && doc.RootElement.TryGetProperty("name", out JsonElement nameElem))
            {
                name = nameElem.GetString() ?? name;
            }
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid JSON: {ex.Message}");
        }

        // Caller may explicitly set the printer-model association; otherwise attempt to
        // resolve it from the raw JSON via the alias service so uploaded profiles land
        // in the correct printer-model bucket instead of as orphans.
        Guid? printerModelId = request.PrinterModelId
            ?? await ResolvePrinterModelIdFromRawJsonAsync(request.RawJson, "process");

        ProcessProfile profile = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            SlicerType = SlicerType.OrcaSlicer,
            IsSystem = false,
            IsPublic = false,
            CreatedByUserId = userId,
            RawJson = request.RawJson,
            Hash = ComputeSha256Hash($"{userId}{name}{request.RawJson}{DateTime.UtcNow.Ticks}"),
            PrinterModelId = printerModelId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await AddOwnedProcessProfileAsync(profile, userId, ct);
        _logger.LogInformation("Uploaded process profile '{Name}' for user {UserId} (PrinterModelId={PrinterModelId})", LogSanitizer.Sanitize(name), userId, LogSanitizer.Sanitize(profile.PrinterModelId?.ToString()));

        return new CustomProfileDto
        {
            Id = profile.Id,
            Name = profile.Name,
            ProfileType = "process",
            IsSystem = false,
            CreatedAt = profile.CreatedAt,
            UpdatedAt = profile.UpdatedAt,
            RawJson = profile.RawJson,
            PrinterModelId = profile.PrinterModelId
        };
    }

    private async Task<CustomProfileDto> UploadFilamentProfileAsync(UploadProfileRequestDto request, Guid userId, CancellationToken ct)
    {
        (string name, string? compatiblePrinters) = ParseFilamentProfileMetadata(request);

        FilamentProfile profile = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            SlicerType = SlicerType.OrcaSlicer,
            IsSystem = false,
            IsPublic = false,
            CreatedByUserId = userId,
            RawJson = request.RawJson,
            Hash = ComputeSha256Hash($"{userId}{name}{request.RawJson}{DateTime.UtcNow.Ticks}"),
            CompatiblePrinters = compatiblePrinters,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await AddOwnedFilamentProfileAsync(profile, userId, ct);
        _logger.LogInformation("Uploaded filament profile '{Name}' for user {UserId} (CompatiblePrinters={CompatiblePrinters})", LogSanitizer.Sanitize(name), userId, LogSanitizer.Sanitize(profile.CompatiblePrinters ?? "<none>"));

        return ToCustomProfileDto(profile);
    }

    /// <summary>
    /// Promotes a calibration project's draft profile to a real, owner-visible custom filament
    /// profile (#2180, gap 1), idempotently keyed on <paramref name="sourceDraftProfileId"/>.
    /// </summary>
    /// <remarks>
    /// Round-4 review fix (issue #2180 - Hicks Blocking #2): the calibration-side promotion claim
    /// is TTL-reclaimable (see <c>CalibrationProjectService.PromotionClaimStaleAfter</c>), so this
    /// endpoint may legitimately be called more than once for the same draft profile - most
    /// plausibly after a process crash or lost response between the original call succeeding here
    /// and the caller recording the result locally. Replaying the call must return the SAME
    /// filament profile rather than minting a visible duplicate in the owner's custom profile
    /// list. The unique index on <c>(CreatedByUserId, PromotedFromCalibrationDraftProfileId)</c>
    /// is the actual source of truth for this guarantee; the check-then-insert below is a fast
    /// path that avoids the round trip to the database's constraint violation on the common,
    /// non-racing case, and the catch handles the narrow window where two concurrent replays both
    /// miss the initial check.
    ///
    /// <paramref name="sourceDraftProfileId"/> is caller-supplied, and any holder of the ordinary
    /// <c>Calibration.Update</c> permission can reach this endpoint. The slicer module cannot
    /// validate the id against the calibration module's database. Both the lookup and the index
    /// are therefore scoped to <paramref name="userId"/> (#3189). A draft id another user already
    /// promoted is handled exactly like an unknown id: the caller gets their own new profile, built
    /// from their own request. The other user's row is never read, returned, or disclosed through
    /// a different status code. The caller also cannot claim the id and block the owner's own
    /// promotion. (Before #3189 the index was global and a foreign hit was rejected with 403.)
    ///
    /// The name is unique per owner, not globally (#3192): another user's profile with the same
    /// name never affects this call. When the caller already owns a profile with the promoted name,
    /// the new profile is named <c>"{name} (N)"</c> with the first free N instead of failing,
    /// because promotion runs unattended on calibration completion.
    /// </remarks>
    public async Task<(CustomProfileDto Profile, bool WasCreated)> PromoteCalibrationDraftProfileAsync(
        UploadProfileRequestDto request, Guid userId, Guid sourceDraftProfileId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RawJson))
        {
            throw new ArgumentException("RawJson is required.");
        }

        if (sourceDraftProfileId == Guid.Empty)
        {
            throw new ArgumentException("sourceDraftProfileId is required.", nameof(sourceDraftProfileId));
        }

        FilamentProfile? existing = await _filamentProfileRepo
            .GetByPromotedFromCalibrationDraftProfileIdAsync(userId, sourceDraftProfileId, ct);
        if (existing is not null)
        {
            return (ToCustomProfileDto(existing), false);
        }

        (string name, string? compatiblePrinters) = ParseFilamentProfileMetadata(request);

        FilamentProfile profile = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            SlicerType = SlicerType.OrcaSlicer,
            IsSystem = false,
            IsPublic = false,
            CreatedByUserId = userId,
            RawJson = request.RawJson,
            CompatiblePrinters = compatiblePrinters,
            PromotedFromCalibrationDraftProfileId = sourceDraftProfileId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        // Promotion runs unattended on calibration completion and names the profile after the
        // project, so there is no user in the loop to pick another name. A name the caller already
        // uses is therefore suffixed rather than rejected (#3192). Only the caller's own rows are
        // consulted, so another user's private profile names never influence the outcome.
        DbUpdateException? lastNameCollision = null;
        for (int attempt = 1; attempt <= MaxPromotionNameAttempts; attempt++)
        {
            profile.Name = await FirstFreeOwnedFilamentNameAsync(userId, name, profile.Material, profile.SlicerType, ct);
            profile.Hash = ComputeSha256Hash($"{userId}{profile.Name}{request.RawJson}{DateTime.UtcNow.Ticks}");

            try
            {
                await _filamentProfileRepo.AddAsync(profile, ct);
            }
            catch (DbUpdateException ex)
            {
                // Lost the race: another concurrent/replayed request from this same caller already
                // promoted this exact draft and won the per-owner unique-index race. Reload and
                // return the winner instead of surfacing a spurious failure to a caller that is
                // itself only retrying the same idempotent completion.
                FilamentProfile? winner = await _filamentProfileRepo
                    .GetByPromotedFromCalibrationDraftProfileIdAsync(userId, sourceDraftProfileId, ct);
                if (winner is not null)
                {
                    return (ToCustomProfileDto(winner), false);
                }

                // A concurrent request from this caller took the chosen name first: pick the next
                // free one. Anything else is not a name collision and still propagates.
                if (!await _filamentProfileRepo.OwnerHasNameAsync(userId, profile.Name, profile.Material, profile.SlicerType, excludeProfileId: null, ct))
                {
                    throw;
                }

                lastNameCollision = ex;
                continue;
            }

            _logger.LogInformation(
                "Promoted calibration draft profile {DraftProfileId} to filament profile '{Name}' for user {UserId}",
                sourceDraftProfileId, LogSanitizer.Sanitize(profile.Name), userId);

            return (ToCustomProfileDto(profile), true);
        }

        throw FilamentNameConflict(profile.Name, lastNameCollision);
    }

    /// <summary>
    /// Returns <paramref name="baseName"/> when the caller does not already own a filament profile
    /// with that identity, otherwise the first free <c>"{baseName} (N)"</c> (#3192).
    /// </summary>
    /// <exception cref="ProfileNameConflictException">Every candidate up to the cap is taken.</exception>
    private async Task<string> FirstFreeOwnedFilamentNameAsync(Guid userId, string baseName, string material, SlicerType slicerType, CancellationToken ct)
    {
        for (int n = 1; n <= MaxOwnedFilamentNameSuffix; n++)
        {
            string candidate = n == 1 ? baseName : SuffixedName(baseName, n);
            if (!await _filamentProfileRepo.OwnerHasNameAsync(userId, candidate, material, slicerType, excludeProfileId: null, ct))
            {
                return candidate;
            }
        }

        throw FilamentNameConflict(baseName);
    }

    private static string SuffixedName(string baseName, int n)
    {
        string suffix = string.Create(CultureInfo.InvariantCulture, $" ({n})");
        int maxBaseLength = FilamentNameMaxLength - suffix.Length;
        if (baseName.Length <= maxBaseLength)
        {
            return baseName + suffix;
        }

        // Never cut between the halves of a UTF-16 surrogate pair.
        int cut = char.IsHighSurrogate(baseName[maxBaseLength - 1]) ? maxBaseLength - 1 : maxBaseLength;
        return baseName[..cut] + suffix;
    }

    /// <summary>
    /// Inserts a caller-owned filament profile, mapping a collision on the per-owner
    /// <c>(CreatedByUserId, Name, Material, SlicerType)</c> unique index to
    /// <see cref="ProfileNameConflictException"/> (409) instead of an unhandled 500 (#3192).
    /// </summary>
    private Task AddOwnedFilamentProfileAsync(FilamentProfile profile, Guid userId, CancellationToken ct) =>
        SaveWithOwnerNameGuardAsync(
            () => _filamentProfileRepo.OwnerHasNameAsync(userId, profile.Name, profile.Material, profile.SlicerType, excludeProfileId: null, ct),
            () => _filamentProfileRepo.AddAsync(profile, ct),
            inner => FilamentNameConflict(profile.Name, inner));

    /// <summary>
    /// Inserts a caller-owned machine profile, mapping a collision on the per-owner
    /// <c>(CreatedByUserId, Name, SlicerType)</c> unique index to
    /// <see cref="ProfileNameConflictException"/> (409) instead of an unhandled 500 (#3198).
    /// </summary>
    private Task AddOwnedMachineProfileAsync(MachineProfile profile, Guid userId, CancellationToken ct) =>
        SaveWithOwnerNameGuardAsync(
            () => _machineProfileRepo.OwnerHasNameAsync(userId, profile.Name, profile.SlicerType, excludeProfileId: null, ct),
            () => _machineProfileRepo.AddAsync(profile, ct),
            inner => MachineNameConflict(profile.Name, inner));

    /// <summary>
    /// Inserts a caller-owned process profile, mapping a collision on the per-owner
    /// <c>(CreatedByUserId, Name, SlicerType, PrinterModelId)</c> unique index to
    /// <see cref="ProfileNameConflictException"/> (409) instead of an unhandled 500 (#3198).
    /// </summary>
    private Task AddOwnedProcessProfileAsync(ProcessProfile profile, Guid userId, CancellationToken ct) =>
        SaveWithOwnerNameGuardAsync(
            () => _processProfileRepo.OwnerHasNameAsync(userId, profile.Name, profile.SlicerType, profile.PrinterModelId, excludeProfileId: null, ct),
            () => _processProfileRepo.AddAsync(profile, ct),
            inner => ProcessNameConflict(profile.Name, inner));

    /// <summary>
    /// Runs <paramref name="save"/> guarded by a caller-scoped name check (#3192, #3198). A name
    /// the caller already owns is rejected up front; a <see cref="DbUpdateException"/> is mapped to
    /// the same conflict only when the recheck shows a concurrent request from this caller took the
    /// name between the check and the write. Any other persistence failure propagates. Only the
    /// caller's own rows are consulted, so another user's names never influence the outcome.
    /// </summary>
    private static async Task SaveWithOwnerNameGuardAsync(
        Func<Task<bool>> ownerHasName,
        Func<Task> save,
        Func<Exception?, ProfileNameConflictException> conflict)
    {
        if (await ownerHasName())
        {
            throw conflict(null);
        }

        try
        {
            await save();
        }
        catch (DbUpdateException ex)
        {
            if (await ownerHasName())
            {
                throw conflict(ex);
            }

            throw;
        }
    }

    private static ProfileNameConflictException FilamentNameConflict(string name, Exception? innerException = null) =>
        ProfileNameConflict($"You already have a filament profile named '{name}'.", innerException);

    private static ProfileNameConflictException MachineNameConflict(string name, Exception? innerException = null) =>
        ProfileNameConflict($"You already have a machine profile named '{name}'.", innerException);

    private static ProfileNameConflictException ProcessNameConflict(string name, Exception? innerException = null) =>
        ProfileNameConflict($"You already have a process profile named '{name}' for this printer model.", innerException);

    private static ProfileNameConflictException ProfileNameConflict(string message, Exception? innerException) =>
        innerException is null
            ? new ProfileNameConflictException(message)
            : new ProfileNameConflictException(message, innerException);

    private static (string Name, string? CompatiblePrinters) ParseFilamentProfileMetadata(UploadProfileRequestDto request)
    {
        string name = request.Name ?? "Uploaded Filament";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(request.RawJson);
            if (string.IsNullOrWhiteSpace(request.Name) && doc.RootElement.TryGetProperty("name", out JsonElement nameElem))
            {
                name = nameElem.GetString() ?? name;
            }
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid JSON: {ex.Message}");
        }

        // Caller may explicitly supply CompatiblePrinters; otherwise attempt to extract
        // them from the raw JSON's compatible_printers array so uploaded filaments are
        // discoverable by the per-machine filtering logic instead of orphaned.
        string? compatiblePrinters = NormalizeCompatiblePrintersList(request.CompatiblePrinters)
            ?? ExtractCompatiblePrintersFromRawJson(request.RawJson);

        return (name, compatiblePrinters);
    }

    // Filament profiles do not carry a PrinterModelId column; they are matched to
    // printers via CompatiblePrinters strings instead. Always emit null PrinterModelId.
    private static CustomProfileDto ToCustomProfileDto(FilamentProfile profile) => new()
    {
        Id = profile.Id,
        Name = profile.Name,
        ProfileType = "filament",
        IsSystem = false,
        CreatedAt = profile.CreatedAt,
        UpdatedAt = profile.UpdatedAt,
        RawJson = profile.RawJson,
        PrinterModelId = null,
        CompatiblePrinters = SplitCompatiblePrinters(profile.CompatiblePrinters)
    };

    private async Task<CustomProfileDto> UploadMachineProfileAsync(UploadProfileRequestDto request, Guid userId, CancellationToken ct)
    {
        string name = request.Name ?? "Uploaded Machine";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(request.RawJson);
            if (string.IsNullOrWhiteSpace(request.Name) && doc.RootElement.TryGetProperty("name", out JsonElement nameElem))
            {
                name = nameElem.GetString() ?? name;
            }
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid JSON: {ex.Message}");
        }

        // Caller may explicitly set the printer-model association; otherwise attempt to
        // resolve it from the raw JSON via the alias service.
        Guid? printerModelId = request.PrinterModelId
            ?? await ResolvePrinterModelIdFromRawJsonAsync(request.RawJson, "machine");

        MachineProfile profile = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            SlicerType = SlicerType.OrcaSlicer,
            IsSystem = false,
            IsPublic = false,
            CreatedByUserId = userId,
            RawJson = request.RawJson,
            Hash = ComputeSha256Hash($"{userId}{name}{request.RawJson}{DateTime.UtcNow.Ticks}"),
            PrinterModelId = printerModelId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await AddOwnedMachineProfileAsync(profile, userId, ct);
        _logger.LogInformation("Uploaded machine profile '{Name}' for user {UserId} (PrinterModelId={PrinterModelId})", LogSanitizer.Sanitize(name), userId, LogSanitizer.Sanitize(profile.PrinterModelId?.ToString()));

        return new CustomProfileDto
        {
            Id = profile.Id,
            Name = profile.Name,
            ProfileType = "machine",
            IsSystem = false,
            CreatedAt = profile.CreatedAt,
            UpdatedAt = profile.UpdatedAt,
            RawJson = profile.RawJson,
            PrinterModelId = profile.PrinterModelId
        };
    }

    /// <inheritdoc />
    public async Task<CustomProfilesListResponseDto> ListCustomProfilesAsync(Guid userId, CancellationToken ct, IReadOnlyList<string>? machineNames = null)
    {
        // When machineNames is supplied, only process/filament profiles whose CompatiblePrinters
        // intersects the set are applicable — mirrors the existing browse-filter rule (see
        // GetBrowsableProfilesAsync above) where profiles without CompatiblePrinters are excluded
        // once a machine filter is active. Machine profiles have no CompatiblePrinters concept
        // (they represent the printer itself) so machineNames never filters them.
        HashSet<string>? machineNameFilter = machineNames is { Count: > 0 }
            ? new HashSet<string>(machineNames, StringComparer.OrdinalIgnoreCase)
            : null;

        List<CustomProfileDto> profiles = [];

        // Get custom process profiles
        IReadOnlyList<ProcessProfile> processProfiles = await _processProfileRepo.GetOwnedNonSystemAsync(userId, ct);
        foreach (ProcessProfile p in processProfiles.Where(p => !p.IsSystem && p.CreatedByUserId == userId))
        {
            string[]? compatiblePrinters = SplitCompatiblePrinters(p.CompatiblePrinters);
            if (machineNameFilter != null && !IsApplicableToMachines(compatiblePrinters, machineNameFilter))
            {
                continue;
            }

            profiles.Add(new CustomProfileDto
            {
                Id = p.Id,
                Name = p.Name,
                ProfileType = "process",
                IsSystem = false,
                CreatedAt = p.CreatedAt,
                UpdatedAt = p.UpdatedAt,
                RawJson = p.RawJson,
                PrinterModelId = p.PrinterModelId,
                CompatiblePrinters = compatiblePrinters
            });
        }

        // Get custom filament profiles
        IReadOnlyList<FilamentProfile> filamentProfiles = await _filamentProfileRepo.GetOwnedNonSystemAsync(SlicerType.OrcaSlicer, userId, ct);
        foreach (FilamentProfile p in filamentProfiles.Where(p => !p.IsSystem && p.CreatedByUserId == userId))
        {
            string[]? compatiblePrinters = SplitCompatiblePrinters(p.CompatiblePrinters);
            if (machineNameFilter != null && !IsApplicableToMachines(compatiblePrinters, machineNameFilter))
            {
                continue;
            }

            profiles.Add(new CustomProfileDto
            {
                Id = p.Id,
                Name = p.Name,
                ProfileType = "filament",
                IsSystem = false,
                CreatedAt = p.CreatedAt,
                UpdatedAt = p.UpdatedAt,
                RawJson = p.RawJson,
                PrinterModelId = null,
                CompatiblePrinters = compatiblePrinters
            });
        }

        // Get custom machine profiles. Never filtered by machineNames — a machine profile IS a
        // printer, not something that can be "compatible with" one.
        IReadOnlyList<MachineProfile> machineProfiles = await _machineProfileRepo.GetOwnedNonSystemAsync(SlicerType.OrcaSlicer, userId, ct);
        foreach (MachineProfile p in machineProfiles.Where(p => !p.IsSystem && p.CreatedByUserId == userId))
        {
            profiles.Add(new CustomProfileDto
            {
                Id = p.Id,
                Name = p.Name,
                ProfileType = "machine",
                IsSystem = false,
                CreatedAt = p.CreatedAt,
                UpdatedAt = p.UpdatedAt,
                RawJson = p.RawJson,
                PrinterModelId = p.PrinterModelId
            });
        }

        return new CustomProfilesListResponseDto
        {
            Profiles = profiles,
            TotalCount = profiles.Count,
            ProcessProfileCount = profiles.Count(p => p.ProfileType == "process"),
            FilamentProfileCount = profiles.Count(p => p.ProfileType == "filament"),
            MachineProfileCount = profiles.Count(p => p.ProfileType == "machine")
        };
    }

    /// <summary>
    /// Determines whether a process/filament profile's <c>CompatiblePrinters</c> list intersects
    /// the requested machine name filter. Profiles without a <c>CompatiblePrinters</c> list are
    /// excluded once a machine filter is active, consistent with the existing browse-filter rule.
    /// </summary>
    private static bool IsApplicableToMachines(string[]? compatiblePrinters, HashSet<string> machineNameFilter)
    {
        return compatiblePrinters != null && compatiblePrinters.Any(machineNameFilter.Contains);
    }

    /// <inheritdoc />
    public async Task<CustomProfileDto> UpdateCustomProfileAsync(Guid profileId, UpdateCustomProfileRequestDto request, ProfileViewer caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);

        // Try to find the profile in each table. A row the caller may not view is reported exactly
        // like a missing id (issue #3185), so a 404 never reveals that another user's private
        // profile exists.
        ProcessProfile? processProfile = await _processProfileRepo.GetByIdAsync(profileId, ct);
        if (processProfile != null)
        {
            return caller.CanView(processProfile)
                ? await UpdateProcessProfileAsync(processProfile, request, caller, ct)
                : throw CustomProfileNotFound(profileId);
        }

        FilamentProfile? filamentProfile = await _filamentProfileRepo.GetByIdAsync(profileId, ct);
        if (filamentProfile != null)
        {
            return caller.CanView(filamentProfile)
                ? await UpdateFilamentProfileAsync(filamentProfile, request, caller, ct)
                : throw CustomProfileNotFound(profileId);
        }

        MachineProfile? machineProfile = await _machineProfileRepo.GetByIdAsync(profileId, ct);
        if (machineProfile != null)
        {
            return caller.CanView(machineProfile)
                ? await UpdateMachineProfileAsync(machineProfile, request, caller, ct)
                : throw CustomProfileNotFound(profileId);
        }

        throw CustomProfileNotFound(profileId);
    }

    private static KeyNotFoundException CustomProfileNotFound(Guid profileId) =>
        new($"Profile with ID {profileId} not found.");

    /// <summary>
    /// Returns the caller's id when they own the profile; otherwise throws
    /// <see cref="UnauthorizedAccessException"/> (403). Only reached for a row the caller can
    /// already view (a public/farm-wide row, or any row for an administrator), so the 403 discloses
    /// nothing the caller could not already list (issue #3185).
    /// </summary>
    private static Guid RequireProfileOwner(ProfileViewer caller, Guid? ownerUserId, string action) =>
        caller.UserId is Guid userId && ownerUserId == userId
            ? userId
            : throw new UnauthorizedAccessException($"You do not have permission to {action} this profile.");

    private async Task<CustomProfileDto> UpdateProcessProfileAsync(ProcessProfile profile, UpdateCustomProfileRequestDto request, ProfileViewer caller, CancellationToken ct)
    {
        if (profile.IsSystem)
        {
            throw new InvalidOperationException("Cannot update a system profile. Clone it first to create a custom version.");
        }

        Guid userId = RequireProfileOwner(caller, profile.CreatedByUserId, "update");

        // The per-owner unique key includes PrinterModelId (#3198), so moving a profile to another
        // printer model can collide just like a rename.
        string originalName = profile.Name;
        Guid? originalPrinterModelId = profile.PrinterModelId;

        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            profile.Name = request.Name;
        }

        if (!string.IsNullOrWhiteSpace(request.RawJson))
        {
            profile.RawJson = request.RawJson;
            profile.Hash = ComputeSha256Hash($"{userId}{profile.Name}{request.RawJson}{DateTime.UtcNow.Ticks}");
        }

        // Apply printer-model association change requested by the user.
        // ClearPrinterModelId takes precedence over PrinterModelId so the UI can detach
        // an existing association without sending a sentinel Guid.
        if (request.ClearPrinterModelId == true)
        {
            profile.PrinterModelId = null;
        }
        else if (request.PrinterModelId.HasValue)
        {
            profile.PrinterModelId = request.PrinterModelId.Value;
        }

        profile.UpdatedAt = DateTime.UtcNow;
        bool keyChanged = !string.Equals(profile.Name, originalName, StringComparison.Ordinal) || profile.PrinterModelId != originalPrinterModelId;
        if (keyChanged)
        {
            await SaveWithOwnerNameGuardAsync(
                () => _processProfileRepo.OwnerHasNameAsync(userId, profile.Name, profile.SlicerType, profile.PrinterModelId, profile.Id, ct),
                () => _processProfileRepo.UpdateAsync(profile, ct),
                inner => ProcessNameConflict(profile.Name, inner));
        }
        else
        {
            await _processProfileRepo.UpdateAsync(profile, ct);
        }

        _logger.LogInformation("Updated process profile '{ProfileName}' for user {UserId}", LogSanitizer.Sanitize(profile.Name), userId);

        return new CustomProfileDto
        {
            Id = profile.Id,
            Name = profile.Name,
            ProfileType = "process",
            IsSystem = false,
            CreatedAt = profile.CreatedAt,
            UpdatedAt = profile.UpdatedAt,
            RawJson = profile.RawJson,
            PrinterModelId = profile.PrinterModelId
        };
    }

    private async Task<CustomProfileDto> UpdateFilamentProfileAsync(FilamentProfile profile, UpdateCustomProfileRequestDto request, ProfileViewer caller, CancellationToken ct)
    {
        if (profile.IsSystem)
        {
            throw new InvalidOperationException("Cannot update a system profile. Clone it first to create a custom version.");
        }

        Guid userId = RequireProfileOwner(caller, profile.CreatedByUserId, "update");

        bool renaming = !string.IsNullOrWhiteSpace(request.Name) && !string.Equals(request.Name, profile.Name, StringComparison.Ordinal);
        if (renaming && await _filamentProfileRepo.OwnerHasNameAsync(userId, request.Name!, profile.Material, profile.SlicerType, profile.Id, ct))
        {
            throw FilamentNameConflict(request.Name!);
        }

        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            profile.Name = request.Name;
        }

        if (!string.IsNullOrWhiteSpace(request.RawJson))
        {
            profile.RawJson = request.RawJson;
            profile.Hash = ComputeSha256Hash($"{userId}{profile.Name}{request.RawJson}{DateTime.UtcNow.Ticks}");
        }

        // Apply CompatiblePrinters change. ClearCompatiblePrinters takes precedence so the
        // UI can detach the list without sending a sentinel empty array.
        if (request.ClearCompatiblePrinters == true)
        {
            profile.CompatiblePrinters = null;
        }
        else if (request.CompatiblePrinters is not null)
        {
            profile.CompatiblePrinters = NormalizeCompatiblePrintersList(request.CompatiblePrinters);
        }

        profile.UpdatedAt = DateTime.UtcNow;
        try
        {
            await _filamentProfileRepo.UpdateAsync(profile, ct);
        }
        catch (DbUpdateException ex) when (renaming)
        {
            // A concurrent request from this caller took the new name after the check above.
            if (await _filamentProfileRepo.OwnerHasNameAsync(userId, profile.Name, profile.Material, profile.SlicerType, profile.Id, ct))
            {
                throw FilamentNameConflict(profile.Name, ex);
            }

            throw;
        }

        _logger.LogInformation("Updated filament profile '{ProfileName}' for user {UserId}", LogSanitizer.Sanitize(profile.Name), userId);

        // Filament profiles do not have a PrinterModelId column; ignore any printer-model
        // fields on the request and always emit null in the response.
        return new CustomProfileDto
        {
            Id = profile.Id,
            Name = profile.Name,
            ProfileType = "filament",
            IsSystem = false,
            CreatedAt = profile.CreatedAt,
            UpdatedAt = profile.UpdatedAt,
            RawJson = profile.RawJson,
            PrinterModelId = null,
            CompatiblePrinters = SplitCompatiblePrinters(profile.CompatiblePrinters)
        };
    }

    private async Task<CustomProfileDto> UpdateMachineProfileAsync(MachineProfile profile, UpdateCustomProfileRequestDto request, ProfileViewer caller, CancellationToken ct)
    {
        if (profile.IsSystem)
        {
            throw new InvalidOperationException("Cannot update a system profile. Clone it first to create a custom version.");
        }

        Guid userId = RequireProfileOwner(caller, profile.CreatedByUserId, "update");

        bool renaming = !string.IsNullOrWhiteSpace(request.Name) && !string.Equals(request.Name, profile.Name, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            profile.Name = request.Name;
        }

        if (!string.IsNullOrWhiteSpace(request.RawJson))
        {
            profile.RawJson = request.RawJson;
            profile.Hash = ComputeSha256Hash($"{userId}{profile.Name}{request.RawJson}{DateTime.UtcNow.Ticks}");
        }

        // Apply printer-model association change requested by the user.
        if (request.ClearPrinterModelId == true)
        {
            profile.PrinterModelId = null;
        }
        else if (request.PrinterModelId.HasValue)
        {
            profile.PrinterModelId = request.PrinterModelId.Value;
        }

        profile.UpdatedAt = DateTime.UtcNow;
        if (renaming)
        {
            // Per-owner name uniqueness (#3198): a same-owner rename collision is a 409, not a 500.
            await SaveWithOwnerNameGuardAsync(
                () => _machineProfileRepo.OwnerHasNameAsync(userId, profile.Name, profile.SlicerType, profile.Id, ct),
                () => _machineProfileRepo.UpdateAsync(profile, ct),
                inner => MachineNameConflict(profile.Name, inner));
        }
        else
        {
            await _machineProfileRepo.UpdateAsync(profile, ct);
        }

        _logger.LogInformation("Updated machine profile '{ProfileName}' for user {UserId}", LogSanitizer.Sanitize(profile.Name), userId);

        return new CustomProfileDto
        {
            Id = profile.Id,
            Name = profile.Name,
            ProfileType = "machine",
            IsSystem = false,
            CreatedAt = profile.CreatedAt,
            UpdatedAt = profile.UpdatedAt,
            RawJson = profile.RawJson,
            PrinterModelId = profile.PrinterModelId
        };
    }

    /// <summary>
    /// Deletes a custom (non-system) <b>filament</b> profile owned by the calling user (issue #2203).
    /// </summary>
    /// <remarks>
    /// Owner-scoped sibling of the admin-only <see cref="DeleteProfileAsync"/>: gated at the
    /// controller by <see cref="Farm.Infrastructure.Security.PrintFarmerPermissions.Calibration.Update"/> rather than
    /// <c>slicer_engines:admin</c>, so it must never be usable to delete another user's profile
    /// or a system profile. Reuses the ownership/system checks from
    /// <see cref="UpdateCustomProfileAsync"/>, but - unlike that endpoint, which requires an
    /// interactive session and can target any custom profile type - this path is reachable by a
    /// Desktop API-key exchange token, so it is deliberately narrowed to filament profiles only,
    /// the same way <see cref="PromoteCalibrationDraftProfileAsync"/> hardcodes
    /// <c>ProfileType = "filament"</c> server-side rather than trusting caller input. That keeps a
    /// short-lived desktop token from being able to irreversibly delete a caller's process or
    /// machine profiles, matching PrintFarmerDesktop's actual need (cleaning up filament clones
    /// created by its calibration wizard). Another user's private filament profile is reported
    /// exactly like a missing id (issue #3185); only a row the caller can view but does not own
    /// is 403.
    /// </remarks>
    public async Task DeleteCustomProfileAsync(Guid profileId, ProfileViewer caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);

        // A row the caller may not view is reported exactly like a missing id (issue #3185).
        FilamentProfile? filamentProfile = await _filamentProfileRepo.GetByIdAsync(profileId, ct);
        if (filamentProfile == null || !caller.CanView(filamentProfile))
        {
            throw new KeyNotFoundException($"Filament profile with ID {profileId} not found.");
        }

        if (filamentProfile.IsSystem)
        {
            throw new InvalidOperationException("Cannot delete a system profile.");
        }

        Guid userId = RequireProfileOwner(caller, filamentProfile.CreatedByUserId, "delete");

        await _filamentProfileRepo.DeleteAsync(filamentProfile, ct);
        _logger.LogInformation("Deleted custom filament profile '{ProfileName}' for user {UserId}", LogSanitizer.Sanitize(filamentProfile.Name), userId);
    }

    /// <summary>
    /// Best-effort resolution of a catalog PrinterModel ID from a raw OrcaSlicer profile JSON.
    /// </summary>
    /// <remarks>
    /// Used by upload paths so that user-uploaded machine and process profiles land in the
    /// correct printer-model bucket without requiring the caller to specify it manually.
    ///
    /// Resolution rules:
    /// <list type="bullet">
    ///   <item>Machine profiles: read <c>printer_model</c> (fallback to <c>name</c> / <c>inherits</c>) and resolve via the alias service.</item>
    ///   <item>Process profiles: read the <c>compatible_printers</c> array and return the first machine name that resolves.</item>
    ///   <item>Filament profiles: not supported (no PrinterModelId column); always returns null.</item>
    ///   <item>Malformed JSON or unrecognised types: returns null and the caller falls back to leaving the association unset.</item>
    /// </list>
    /// </remarks>
    private async Task<Guid?> ResolvePrinterModelIdFromRawJsonAsync(string rawJson, string profileType)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;

            switch (profileType)
            {
                case "machine":
                {
                    // Prefer the explicit printer_model field; fall back to name / inherits when absent.
                    string? candidate = TryGetString(root, "printer_model")
                        ?? TryGetString(root, "name")
                        ?? TryGetString(root, "inherits");
                    if (string.IsNullOrWhiteSpace(candidate))
                    {
                        return null;
                    }

                    return await _aliasService.ResolveModelAliasAsync(candidate, "OrcaSlicer");
                }

                case "process":
                {
                    // Process profiles reference compatible printers (machine variant names).
                    // Return the first one that resolves to a known catalog model.
                    if (!root.TryGetProperty("compatible_printers", out JsonElement compatibleElem)
                        || compatibleElem.ValueKind != JsonValueKind.Array)
                    {
                        return null;
                    }

                    foreach (JsonElement entry in compatibleElem.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        string? name = entry.GetString();
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            continue;
                        }

                        Guid? resolved = await _aliasService.ResolveModelAliasAsync(name, "OrcaSlicer");
                        if (resolved.HasValue)
                        {
                            return resolved;
                        }
                    }

                    return null;
                }

                default:
                    // Filament and unknown types do not carry a PrinterModelId association.
                    return null;
            }
        }
        catch (JsonException ex)
        {
            // The caller already validates JSON for upload, but log defensively for diagnostics.
            _logger.LogDebug(ex, "Failed to parse raw profile JSON while resolving PrinterModelId for {ProfileType}", profileType);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Swallow unexpected resolver errors so that an upload still succeeds with no
            // association rather than failing outright. Cancellation must always propagate.
            _logger.LogWarning(ex, "Unexpected error resolving PrinterModelId from raw JSON for {ProfileType}", profileType);
            return null;
        }
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out JsonElement prop))
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    /// <summary>
    /// Normalises a caller-supplied list of compatible printer names into the
    /// comma-separated storage format. Trims whitespace, drops empties, and dedupes
    /// while preserving order. Returns null when the list is null or contains no
    /// usable entries (so callers can use the null-coalesce fallback chain).
    /// </summary>
    private static string? NormalizeCompatiblePrintersList(IReadOnlyList<string>? entries)
    {
        if (entries is null || entries.Count == 0)
        {
            return null;
        }

        List<string> cleaned = new(entries.Count);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            string trimmed = entry.Trim();
            if (seen.Add(trimmed))
            {
                cleaned.Add(trimmed);
            }
        }

        return cleaned.Count == 0 ? null : string.Join(',', cleaned);
    }

    /// <summary>
    /// Best-effort extraction of the <c>compatible_printers</c> JSON array from a raw
    /// filament profile. Returns the comma-separated storage format or null when no
    /// usable values are found. Malformed JSON yields null without throwing because
    /// the caller has already validated structure for upload.
    /// </summary>
    private static string? ExtractCompatiblePrintersFromRawJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("compatible_printers", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            List<string> values = [];
            foreach (JsonElement entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string? value = entry.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    values.Add(value.Trim());
                }
            }

            return NormalizeCompatiblePrintersList(values);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Splits the comma-separated CompatiblePrinters storage column into a clean list
    /// for response DTOs. Returns null when the column is null or empty so callers can
    /// distinguish "no association" from "explicit empty list".
    /// </summary>
    private static string[]? SplitCompatiblePrinters(string? compatiblePrinters)
    {
        if (string.IsNullOrWhiteSpace(compatiblePrinters))
        {
            return null;
        }

        string[] parts = compatiblePrinters.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : parts;
    }
}
