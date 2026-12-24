using Farm.Slicer.Module.Dtos;

namespace Farm.Slicer.Module.Services;

/// <summary>
/// Service contract for managing slicer profiles (process, machine, and filament profiles).
/// Provides orchestration logic for profile import/export, synchronization with external workers,
/// and administrative operations on slicer profile configurations.
/// </summary>
public interface IProfilesService
{
    /// <summary>Imports a process profile from raw slicer configuration JSON with deduplication.</summary>
    /// <param name="req">Import request containing raw profile JSON, slicer type, and optional metadata overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Tuple of (profile DTO, bool indicating if profile was newly created).</returns>
    Task<(ProcessProfileExtendedDto Dto, bool Created)> ImportProfileAsync(ImportProcessProfileDto req, CancellationToken ct);

    /// <summary>Exports a profile to a storable format including raw JSON and metadata.</summary>
    /// <param name="id">ID of the profile to export.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProcessProfileExportDto?> ExportProfileAsync(Guid id, CancellationToken ct);

    /// <summary>Sets a profile as the default for its slicer type and scope.</summary>
    /// <param name="id">ID of the profile to set as default.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<bool> SetDefaultProfileAsync(Guid id, CancellationToken ct);

    /// <summary>Lists all profiles organized by type with basic properties.</summary>
    /// <param name="viewer">Caller whose visibility scope filters private process, filament, and machine profiles (issues #3174, #3180).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ExtendedProfilesResponseDto> ListExtendedAsync(ProfileViewer viewer, CancellationToken ct);

    /// <summary>Lists profiles organized in a hierarchical structure by manufacturer and machine model.</summary>
    /// <param name="manufacturer">Optional manufacturer name filter.</param>
    /// <param name="machineProfileId">Optional machine profile ID filter.</param>
    /// <param name="viewer">Caller whose visibility scope filters private process, filament, and machine profiles (issues #3174, #3180).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<HierarchicalProfilesResponseDto> ListHierarchyAsync(string? manufacturer, Guid? machineProfileId, ProfileViewer viewer, CancellationToken ct);

    /// <summary>Lists system OrcaSlicer profiles available for import.</summary>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<SlicerProfileListItemDto>> ListSystemOrcaProfilesAsync(CancellationToken ct);

    /// <summary>Seeds the database with system OrcaSlicer profiles from the worker.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<object> SeedSystemProfilesFromWorkerAsync(HttpClient httpClient, CancellationToken ct);

    /// <summary>Force-reseeds the database, deleting old system profiles first.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<object> ForceReseedSystemProfilesFromWorkerAsync(HttpClient httpClient, CancellationToken ct);

    /// <summary>Deletes all system profiles (IsSystem=true) from the database.</summary>
    /// <param name="ct">Cancellation token.</param>
    Task<object> DeleteAllSystemProfilesAsync(CancellationToken ct);

    /// <summary>Fetches available OrcaSlicer profiles directly from the worker service.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ProcessProfileDto>> GetAvailableProfilesFromWorkerAsync(HttpClient httpClient, CancellationToken ct);

    /// <summary>Fetches the full profile hierarchy from OrcaSlicer worker.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="engineVersion">Optional exact engine version to query.</param>
    Task<AllProfilesResponseDto?> GetWorkerProfilesHierarchyAsync(HttpClient httpClient, CancellationToken ct, string? engineVersion = null);

    /// <summary>Fetches matching machine model metadata from the selected OrcaSlicer worker.</summary>
    Task<IReadOnlyList<MachineModelProfileDto>> GetWorkerMachineModelsAsync(
        HttpClient httpClient, string manufacturer, string model, string? engineVersion, CancellationToken ct);

    /// <summary>
    /// Fetches profile hierarchy from OrcaSlicer worker filtered to only include
    /// manufacturers and models present in the PrintFarmer catalog.
    /// </summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AllProfilesResponseDto?> GetCatalogFilteredWorkerHierarchyAsync(HttpClient httpClient, CancellationToken ct);

    /// <summary>
    /// Fetches worker profiles and attributes machine models to catalog manufacturers.
    /// </summary>
    Task<AllProfilesResponseDto?> GetCatalogAttributedWorkerHierarchyAsync(
        HttpClient httpClient,
        string scope,
        CancellationToken ct);

    /// <summary>
    /// Fetches the worker's machine-only hierarchy summary and applies the same catalog
    /// attribution as <see cref="GetCatalogAttributedWorkerHierarchyAsync"/> (issue #4334).
    /// </summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="scope">Either <c>catalog</c> to keep catalog manufacturers or <c>all</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<MachineSummaryHierarchyDto?> GetCatalogAttributedMachineSummaryAsync(
        HttpClient httpClient,
        string scope,
        CancellationToken ct);

    /// <summary>Fetches machine profiles for a specific manufacturer and model from the worker.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="manufacturer">Manufacturer name.</param>
    /// <param name="model">Model name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="engineVersion">Optional OrcaSlicer engine version to route to (issue #578).</param>
    Task<IReadOnlyList<MachineProfileDto>> GetMachineProfilesForModelAsync(HttpClient httpClient, string manufacturer, string model, CancellationToken ct, string? engineVersion = null);

    /// <summary>Gets names of profiles already imported for a specific printer model.</summary>
    /// <param name="printerModelId">The printer model ID.</param>
    /// <param name="viewer">Caller whose visibility scope filters private process, filament, and machine profile names (issues #3174, #3180).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ImportedProfileNamesDto> GetImportedProfileNamesForModelAsync(Guid printerModelId, ProfileViewer viewer, CancellationToken ct);

    /// <summary>Fetches machine profiles by OrcaSlicer alias from the worker.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="printerModel">The OrcaSlicer alias (printer_model value).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="engineVersion">Optional OrcaSlicer engine version to route to (issue #578).</param>
    Task<IReadOnlyList<MachineProfileDto>> GetMachineProfilesByAliasAsync(HttpClient httpClient, string printerModel, CancellationToken ct, string? engineVersion = null);

    /// <summary>Fetches machine profiles for a catalog model by matching configured OrcaSlicer aliases.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="orcaAliases">OrcaSlicer aliases configured for the catalog model.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="engineVersion">Optional OrcaSlicer engine version to route to (issue #578).</param>
    Task<IReadOnlyList<MachineProfileDto>> GetMachineProfilesForCatalogModelAsync(
        HttpClient httpClient,
        IEnumerable<string> orcaAliases,
        CancellationToken ct,
        string? engineVersion = null);

    /// <summary>Fetches process profiles compatible with specific machines from the worker.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="machineNames">Machine profile names to find compatible processes for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="engineVersion">Optional OrcaSlicer engine version to route to (issue #578).</param>
    Task<IReadOnlyList<ProcessProfileDto>> GetProcessProfilesForMachinesAsync(HttpClient httpClient, IEnumerable<string> machineNames, CancellationToken ct, string? engineVersion = null);

    /// <summary>Fetches filament profiles compatible with specific machines from the worker.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="machineNames">Machine profile names to find compatible filaments for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="engineVersion">Optional OrcaSlicer engine version to route to (issue #578).</param>
    Task<IReadOnlyList<FilamentProfileDto>> GetFilamentProfilesForMachinesAsync(HttpClient httpClient, IEnumerable<string> machineNames, CancellationToken ct, string? engineVersion = null);

    /// <summary>Fetches template filament profiles from the OrcaFilamentLibrary.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<FilamentProfileDto>> GetFilamentTemplatesAsync(HttpClient httpClient, CancellationToken ct);

    /// <summary>Gets system OrcaSlicer profiles available for import to a specific printer.</summary>
    /// <param name="printerId">ID of the registered printer.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<SlicerProfileListItemDto>> GetAvailableProfilesForPrinterAsync(Guid printerId, CancellationToken ct);

    /// <summary>Bulk imports system OrcaSlicer profiles by ID for a specific printer.</summary>
    /// <param name="printerId">ID of the registered printer.</param>
    /// <param name="request">Request containing list of system profile IDs to import.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<BulkProfileImportResultDto> BulkImportProfilesForPrinterAsync(Guid printerId, BulkProfileImportRequest request, CancellationToken ct);

    /// <summary>Clones process profiles from a template machine to a custom printer instance.</summary>
    /// <param name="request">Request containing source machine profile ID and target printer ID.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<CloneProfilesResponseDto> CloneFromTemplateAsync(CloneProfilesRequestDto request, CancellationToken ct);

    /// <summary>Bulk imports profiles directly from the OrcaSlicer worker.</summary>
    /// <param name="printerId">ID of the registered printer.</param>
    /// <param name="request">Request containing profiles from worker and import options.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<BulkImportFromWorkerResultDto> BulkImportFromWorkerAsync(Guid printerId, BulkImportFromWorkerRequest request, CancellationToken ct);

    /// <summary>Imports selected profiles from the OrcaSlicer worker for a specific printer model.</summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="printerModelId">The catalog PrinterModel ID.</param>
    /// <param name="request">Request containing selected profile names for each type.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<SelectiveProfileImportResultDto> ImportSelectedProfilesForModelAsync(
        HttpClient httpClient,
        Guid printerModelId,
        SelectiveProfileImportRequest request,
        CancellationToken ct);

    /// <summary>
    /// Resolves a catalog profile's identity for a printer model, auto-importing it from the
    /// OrcaSlicer worker catalog if it has never been imported into PrintFarmer's database (#2004).
    /// Unlike <see cref="ImportSelectedProfilesForModelAsync"/>, this does not require admin
    /// authority: a caller holding only calibration scopes can obtain a usable profile Guid for a
    /// catalog model without any prior admin action.
    /// </summary>
    /// <param name="httpClient">HTTP client for worker communication.</param>
    /// <param name="printerModelId">The catalog PrinterModel ID.</param>
    /// <param name="profileType">The kind of profile to resolve.</param>
    /// <param name="profileName">The profile name as reported by the catalog read endpoints.</param>
    /// <param name="viewer">Caller whose visibility scope limits which already-imported profiles can match by name, so another user's private profile id is never returned (issue #3180).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ResolveProfileForModelResultDto> ResolveOrImportProfileForModelAsync(
        HttpClient httpClient,
        Guid printerModelId,
        ProfileResolutionType profileType,
        string profileName,
        ProfileViewer viewer,
        CancellationToken ct);

    /// <summary>Creates a new process profile.</summary>
    /// <param name="req">Create request with profile properties.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProcessProfileResponseDto> CreateProfileAsync(CreateProcessProfileDto req, CancellationToken ct);

    /// <summary>Retrieves a single profile by ID.</summary>
    /// <param name="id">The profile identifier.</param>
    /// <param name="viewer">Caller whose visibility scope applies; a profile the caller cannot see is reported as not found (issue #3174).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProcessProfileResponseDto?> GetProfileAsync(Guid id, ProfileViewer viewer, CancellationToken ct);

    /// <summary>Retrieves all profiles visible to the caller with basic properties.</summary>
    /// <param name="viewer">Caller whose visibility scope filters private process profiles (issue #3174).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<SlicerProfileDto>> GetProfilesAsync(ProfileViewer viewer, CancellationToken ct);

    /// <summary>Deletes a profile by ID.</summary>
    /// <param name="id">The profile identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    Task DeleteProfileAsync(Guid id, CancellationToken ct);

    /// <summary>Deletes multiple profiles by ID.</summary>
    /// <param name="profileIds">Collection of profile IDs to delete.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<BulkDeleteResultDto> BulkDeleteProfilesAsync(IEnumerable<Guid> profileIds, CancellationToken ct);

    /// <summary>Clones a single profile to create a user-owned custom copy.</summary>
    /// <param name="request">Clone request with source profile ID, type, and optional custom name.</param>
    /// <param name="userId">ID of the user creating the clone.</param>
    /// <param name="viewer">Caller whose visibility scope applies to the source profile of any type; an invisible source is reported as not found (issues #3174, #3180).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ProfileNameConflictException">The caller already owns a profile of the same type with this name (for process profiles, for the same printer model) (#3192, #3198).</exception>
    Task<CloneSingleProfileResponseDto> CloneSingleProfileAsync(CloneSingleProfileRequestDto request, Guid userId, ProfileViewer viewer, CancellationToken ct);

    /// <summary>Uploads a custom profile from raw JSON content.</summary>
    /// <param name="request">Upload request with raw JSON, profile type, and optional name.</param>
    /// <param name="userId">ID of the user uploading the profile.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ProfileNameConflictException">The caller already owns a profile of the same type with this name (for process profiles, for the same printer model) (#3192, #3198).</exception>
    Task<CustomProfileDto> UploadCustomProfileAsync(UploadProfileRequestDto request, Guid userId, CancellationToken ct);

    /// <summary>
    /// Promotes a calibration project's draft profile to a real, owner-visible custom filament
    /// profile (#2180, gap 1), idempotently keyed on <paramref name="sourceDraftProfileId"/> so a
    /// retried/replayed call after a reclaimed promotion claim returns the SAME profile instead of
    /// minting a duplicate. The key is scoped per owner (#3189): a draft id another user already
    /// promoted is treated exactly like an unknown id, so the response never reveals that row.
    /// Names are unique per owner (#3192): when the caller already owns a filament profile with the
    /// promoted name, the new profile gets the first free <c>"{name} (N)"</c> suffix instead.
    /// </summary>
    /// <param name="request">Promotion request with raw JSON content and optional name.</param>
    /// <param name="userId">ID of the calibration project's owner.</param>
    /// <param name="sourceDraftProfileId">
    /// The calibration draft profile's own stable identifier - the idempotency key.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The promoted (or, on replay, the already-promoted) profile, and whether this call created
    /// it (<c>true</c>) or found and returned an existing one (<c>false</c>).
    /// </returns>
    /// <exception cref="ProfileNameConflictException">No free suffixed name remains for the caller (#3192).</exception>
    Task<(CustomProfileDto Profile, bool WasCreated)> PromoteCalibrationDraftProfileAsync(
        UploadProfileRequestDto request, Guid userId, Guid sourceDraftProfileId, CancellationToken ct);

    /// <summary>Lists all custom profiles owned by a specific user.</summary>
    /// <param name="userId">ID of the user.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="machineNames">
    /// Optional list of machine profile names to filter applicability by. When supplied,
    /// custom process and filament profiles are included only when their stored
    /// <c>CompatiblePrinters</c> list contains one of the given machine names (case-insensitive);
    /// process/filament profiles with no <c>CompatiblePrinters</c> recorded are excluded, matching
    /// the applicability rule already used when browsing built-in profiles for a selected machine.
    /// Custom machine profiles are never filtered by this parameter — they represent the machine
    /// itself rather than something that can be compatible with one. When null or empty, no
    /// filtering is applied and all of the user's custom profiles are returned (existing behavior).
    /// </param>
    Task<CustomProfilesListResponseDto> ListCustomProfilesAsync(Guid userId, CancellationToken ct, IReadOnlyList<string>? machineNames = null);

    /// <summary>Updates a custom profile's properties.</summary>
    /// <param name="profileId">ID of the profile to update.</param>
    /// <param name="request">Update request with optional new name, rawJson, or description.</param>
    /// <param name="caller">
    /// The caller: <see cref="ProfileViewer.UserId"/> is the identity that must own the profile, and
    /// <see cref="ProfileViewer.IsAdmin"/> widens only what the caller can <i>see</i>, never what it
    /// may mutate.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Issue #3185: a profile the caller cannot view (another user's private profile) is reported as
    /// <see cref="KeyNotFoundException"/> with the same message as a missing id, so the endpoint's
    /// 404 does not disclose that the row exists. A row the caller can view but does not own (a
    /// public/farm-wide row, or any row for an administrator) still throws
    /// <see cref="UnauthorizedAccessException"/> (403). System rows throw
    /// <see cref="InvalidOperationException"/>.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No profile with this ID exists, or the caller may not view it.</exception>
    /// <exception cref="InvalidOperationException">The profile is a system profile.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller can view the profile but does not own it.</exception>
    /// <exception cref="ProfileNameConflictException">The caller already owns a profile of the same type with this name (for process profiles, for the same printer model) (#3192, #3198).</exception>
    Task<CustomProfileDto> UpdateCustomProfileAsync(Guid profileId, UpdateCustomProfileRequestDto request, ProfileViewer caller, CancellationToken ct);

    /// <summary>
    /// Deletes a custom (non-system) <b>filament</b> profile owned by the calling user (issue #2203).
    /// </summary>
    /// <param name="profileId">ID of the filament profile to delete.</param>
    /// <param name="caller">
    /// The caller: <see cref="ProfileViewer.UserId"/> is the identity that must own the profile, and
    /// <see cref="ProfileViewer.IsAdmin"/> widens only what the caller can see, never what it may delete.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Deliberately narrowed to filament profiles only, the same way
    /// <see cref="PromoteCalibrationDraftProfileAsync"/> hardcodes <c>ProfileType = "filament"</c>
    /// server-side: this path is reachable by a Desktop API-key exchange token (unlike
    /// <c>UpdateCustomProfileAsync</c>, which requires an interactive session), so its destructive
    /// blast radius must stay limited to what PrintFarmerDesktop's calibration wizard actually needs
    /// to clean up (filament clones) rather than spanning process/machine profiles too. A process or
    /// machine profile ID is treated as not-found by this method (<see cref="KeyNotFoundException"/>),
    /// not silently ignored.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">
    /// No filament profile with this ID exists, the ID belongs to a process/machine profile, or the
    /// caller may not view it (another user's private profile, issue #3185). All three share one message.
    /// </exception>
    /// <exception cref="InvalidOperationException">The profile is a system profile (<c>IsSystem == true</c>) and cannot be targeted by this owner-scoped path.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller can view the profile (public/farm-wide, or any row for an administrator) but does not own it.</exception>
    Task DeleteCustomProfileAsync(Guid profileId, ProfileViewer caller, CancellationToken ct);
}
