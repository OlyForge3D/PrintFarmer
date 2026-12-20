using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Determines how <see cref="IPrintersService"/> spool binding treats a commit-time Spoolman
/// re-resolution that returns <c>null</c> (the spool the validator approved has since become
/// unresolvable). Introduced for GitHub issue OlyForge3D/PrintFarmer#710, C1.
/// </summary>
public enum SpoolBindPolicy
{
    /// <summary>
    /// Legacy direct binding: the spool id is assigned even if the commit-time Spoolman lookup
    /// returns null (denormalized material simply stays unset). Resolution continues to use the
    /// centrally configured <c>ISpoolmanService</c>. Used whenever the guided-swap feature is
    /// disabled, preserving the established direct-control semantics.
    /// </summary>
    Direct,

    /// <summary>
    /// Guided binding: fail closed if the commit-time Spoolman re-resolution returns null — no
    /// spool id, material, gate row, MultiMaterial promotion, or override audit is persisted.
    /// Resolution uses the printer-owned source selected by the shared #709 coverage resolver,
    /// so native Moonraker ids never collide with central Spoolman ids.
    /// </summary>
    Guided,
}

/// <summary>
/// Service interface for printer management and operations.
/// Provides CRUD operations, status retrieval, file management, printer control operations,
/// and integration with multiple printer backend types (Moonraker, PrusaLink, OctoPrint, SDCP).
/// Encapsulates all high-level printer orchestration and business logic.
/// </summary>
public interface IPrintersService
{
    /// <summary>
    /// Retrieves all printers without related entities.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>List of all printers in the database</returns>
    Task<List<Printer>> GetAllAsync(CancellationToken ct);

    /// <summary>
    /// Retrieves the IDs of all printers without loading printer rows or credentials.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>All printer IDs</returns>
    Task<List<Guid>> GetAllIdsAsync(CancellationToken ct);

    /// <summary>
    /// Retrieves all printers with related entities loaded (includes manufacturer, model, etc.).
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>List of printers with eagerly loaded relationships</returns>
    Task<List<Printer>> GetAllWithIncludesAsync(CancellationToken ct);

    /// <summary>
    /// Finds a single printer by ID without loading relationships.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The printer if found, null otherwise</returns>
    Task<Printer?> FindByIdAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Finds a printer by ID with all related entities eagerly loaded.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The printer with relationships loaded, or null if not found</returns>
    Task<Printer?> FindByIdWithIncludesAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Retrieves all printers with Toolheads included, with tracking enabled for template updates.
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>List of all printer entities with Toolheads, suitable for template application</returns>
    Task<List<Printer>> GetAllForTemplateUpdateAsync(CancellationToken ct);

    /// <summary>
    /// Retrieves a single printer with Toolheads included, with tracking enabled for template updates.
    /// </summary>
    /// <param name="id">The printer ID (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Printer entity with Toolheads if found; otherwise null</returns>
    Task<Printer?> FindByIdForTemplateUpdateAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Adds a new printer to the database.
    /// </summary>
    /// <param name="p">The printer entity to add</param>
    /// <param name="ct">Cancellation token</param>
    Task AddAsync(Printer p, CancellationToken ct);

    /// <summary>
    /// Removes a printer from the database.
    /// </summary>
    /// <param name="p">The printer entity to remove</param>
    /// <param name="ct">Cancellation token</param>
    Task RemoveAsync(Printer p, CancellationToken ct);

    /// <summary>
    /// Saves all pending changes to the database.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    Task SaveChangesAsync(CancellationToken ct);

    /// <summary>
    /// Saves pending changes with automatic retry on concurrency conflicts.
    /// On <see cref="Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException"/>,
    /// reloads the entity's original values from the database (accepting the new RowVersion)
    /// while preserving the caller's in-memory changes ("client wins"), then retries
    /// with exponential backoff to avoid colliding with background services.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <param name="maxRetries">Maximum number of retry attempts (default 5)</param>
    Task SaveChangesWithRetryAsync(CancellationToken ct, int maxRetries = 5);

    /// <summary>
    /// Retrieves printers for export operations, optionally filtered by IDs.
    /// </summary>
    /// <param name="ids">Array of printer IDs to export, or null to export all</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>List of printers ready for export</returns>
    Task<List<Printer>> GetPrintersForExportAsync(Guid[]? ids, CancellationToken ct);

    /// <summary>
    /// Checks if a printer exists with the given name or server URL.
    /// Used to prevent duplicate printer configurations.
    /// </summary>
    /// <param name="name">The printer name to check</param>
    /// <param name="serverUrl">The server URL to check</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if a printer exists with this name or URL, false otherwise</returns>
    Task<bool> ExistsByNameOrServerUrlAsync(string name, string serverUrl, CancellationToken ct);

    /// <summary>
    /// Finds a printer by its ServerUrl.
    /// </summary>
    /// <param name="serverUrl">The server URL to search for</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The printer with matching ServerUrl, or null if not found</returns>
    Task<Printer?> FindByServerUrlAsync(string serverUrl, CancellationToken ct);

    /// <summary>
    /// Re-validates and refreshes a registered printer's firmware identity from freshly probed
    /// discovery data, subject to a re-probe cadence guard (<c>Discovery:FirmwareReprobeIntervalHours</c>,
    /// default 6h) so writes are not made on every discovery scan tick. This is the periodic
    /// re-probe/refresh producer for #1618 / #1613 PR-5: it feeds the existing calibration
    /// firmware-staleness gate (<c>Calibration:FirmwareMetadataStaleAfterSeconds</c>) by reusing the
    /// existing discovery/health-check polling cadence rather than a new scheduler.
    /// </summary>
    /// <param name="printerId">The already-registered printer's id.</param>
    /// <param name="discovered">Freshly probed discovery data for that printer.</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if the printer's firmware identity was updated; false if throttled, the printer was not found, or the probe carried no firmware detection.</returns>
    Task<bool> RefreshDetectedFirmwareIdentityAsync(Guid printerId, DiscoveredPrinterDto discovered, CancellationToken ct);

    /// <summary>
    /// Reports whether a firmware re-probe is due for the given printer under the same
    /// <c>Discovery:FirmwareReprobeIntervalHours</c> cadence guard enforced by
    /// <see cref="RefreshDetectedFirmwareIdentityAsync"/>. Callers (notably the read-through
    /// version-info cache, #1656) use this to decide whether to contact the physical printer at
    /// all before probing, so the cadence guard bounds probe frequency, not just DB writes.
    /// </summary>
    /// <param name="printer">The printer to evaluate.</param>
    /// <param name="nowUtc">Optional current time override for testing; defaults to <see cref="DateTime.UtcNow"/>.</param>
    /// <returns>True if no firmware has ever been detected, or the last detection is older than the configured cadence.</returns>
    bool IsFirmwareReprobeDue(Printer printer, DateTime? nowUtc = null);

    /// <summary>
    /// Probes a registered printer's Moonraker endpoint on demand and persists the resulting
    /// firmware identity. This is the operator-initiated counterpart to
    /// <see cref="RefreshDetectedFirmwareIdentityAsync"/>: that one only runs as a side effect of a
    /// discovery scan posting back a printer whose <c>ServerUrl</c> matches, and is throttled to a
    /// multi-hour cadence, so a printer registered before firmware detection existed can otherwise
    /// stay permanently uncalibratable with no way for an operator to fix it.
    /// </summary>
    /// <remarks>
    /// Deliberately not throttled — an explicit operator action should always re-probe. Deliberately
    /// does not set <c>FirmwareIdentityVerified</c>: firmware identity remains confirm-only
    /// (#1613 AC #3), so a probe can populate the detected facts but only a human can attest them.
    /// </remarks>
    /// <param name="printerId">The already-registered printer's id.</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The probe outcome, including the persisted firmware identity when it succeeded.</returns>
    Task<FirmwareDetectionResult> DetectFirmwareIdentityAsync(Guid printerId, CancellationToken ct);

    /// <summary>
    /// Retrieves all printers with current status information (online/offline, printer state).
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Array of printer DTOs with live status</returns>
    Task<PrinterDto[]> GetAllWithStatusDtosAsync(CancellationToken ct);

    /// <summary>
    /// Retrieves the current status of a specific printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Printer status DTO with current state information</returns>
    Task<PrinterStatusDto> GetStatusDtoAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Reads one fresh movement-safety snapshot using the already loaded printer.
    /// </summary>
    Task<PrinterStatusDto> GetMovementStatusAsync(Printer printer, CancellationToken ct);

    /// <summary>
    /// Retrieves a single printer as a DTO for API responses.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Printer DTO with configured properties</returns>
    Task<PrinterDto> GetPrinterDtoAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Retrieves camera URLs for all printers from configured storage.
    /// Does NOT make external API calls - uses cached values.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Array of printer camera URLs</returns>
    Task<PrinterCameraUrlsDto[]> GetCameraUrlsAsync(CancellationToken ct);

    /// <summary>
    /// Retrieves all printers in a fast DTO format for list operations.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Array of fast printer DTOs</returns>
    Task<PrinterFastDto[]> GetAllFastDtosAsync(CancellationToken ct);

    /// <summary>
    /// Retrieves a projected printer summary with cached status for dashboard consumers.
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Array of minimal printer summaries.</returns>
    Task<PrinterSummaryDto[]> GetAllSummaryDtosAsync(CancellationToken ct);

    /// <summary>
    /// Retrieves all printers with complete status and configuration data.
    /// Replaces GetAllFastDtosAsync for comprehensive printer data in new API endpoints.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Array of complete printer DTOs with live status merged in</returns>
    Task<CompletePrinterDto[]> GetAllCompleteDtosAsync(CancellationToken ct);

    /// <summary>
    /// Builds a CSV export of printer data.
    /// </summary>
    /// <param name="ids">Array of printer IDs to export, or null to export all</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CSV data as byte array</returns>
    Task<byte[]> BuildExportCsvAsync(Guid[]? ids, CancellationToken ct);

    /// <summary>
    /// Builds a JSON export of printer data.
    /// </summary>
    /// <param name="ids">Array of printer IDs to export, or null to export all</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>JSON data as byte array</returns>
    Task<byte[]> BuildExportJsonAsync(Guid[]? ids, CancellationToken ct);

    /// <summary>
    /// Retrieves printers with their supported capabilities grouped by backend type.
    /// </summary>
    /// <param name="ids">Array of printer IDs, or null to include all</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Array of printers with capability information</returns>
    Task<PrinterWithCapabilitiesDto[]> GetPrintersWithCapabilitiesDtosAsync(Guid[]? ids, CancellationToken ct);

    /// <summary>
    /// Creates a new printer from a DTO, resolving manufacturer/model and persisting to database.
    /// </summary>
    /// <param name="dto">The printer creation DTO with configuration</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The created printer as a DTO</returns>
    Task<PrinterDto> CreatePrinterFromDtoAsync(CreatePrinterFromDiscoveryDto dto, CancellationToken ct);

    /// <summary>
    /// Applies template defaults from the PrinterModel to an existing printer.
    /// Copies hardware specifications (build volume, max temps, supported materials, etc.)
    /// from the associated PrinterModel to the printer.
    /// </summary>
    /// <param name="printer">The printer entity to update (must include Toolheads if updating toolhead properties)</param>
    /// <param name="forceOverwrite">If true, overwrites all values from template. If false, only fills in null/unset values.</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if any values were updated, false if no changes were made</returns>
    Task<bool> ApplyModelTemplateAsync(Printer printer, bool forceOverwrite, CancellationToken ct);

    /// <summary>
    /// Fills only null template-managed values, respecting saved keep decisions.
    /// Existing values, including false, zero and empty collections, require explicit review.
    /// </summary>
    /// <param name="printer">Tracked printer with its model, toolheads and service state loaded.</param>
    /// <returns>True when a missing value was filled; false leaves the entity unchanged.</returns>
    bool ApplyMissingModelTemplateValues(Printer printer);

    /// <summary>
    /// Applies or keeps the currently differing catalog values selected by the operator.
    /// </summary>
    /// <param name="printer">Tracked printer with its model and toolheads loaded.</param>
    /// <param name="acceptedFields">Field keys whose template values should be applied.</param>
    /// <param name="keptFields">Field keys whose current printer values should be retained.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a printer hardware value was changed.</returns>
    Task<bool> ApplyModelTemplateReviewAsync(
        Printer printer,
        IReadOnlyCollection<string> acceptedFields,
        IReadOnlyCollection<string> keptFields,
        CancellationToken ct);

    /// <summary>
    /// Resolves a printer hostname to its base URL and IP address.
    /// </summary>
    /// <param name="serverUrl">The server URL or hostname to resolve</param>
    /// <param name="backend">The printer backend type</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Response containing normalized URL and resolved IP</returns>
    Task<ResolveHostnameResponse> ResolveHostnameAsync(string serverUrl, PrinterBackend backend, CancellationToken ct);

    /// <summary>
    /// Extracts a thumbnail URL from printer metadata.
    /// </summary>
    /// <param name="metadata">Metadata dictionary from printer backend</param>
    /// <param name="printerServerUrl">The printer server URL for constructing absolute paths</param>
    /// <returns>Thumbnail URL if available, null otherwise</returns>
    string? ExtractThumbnailUrl(Dictionary<string, object> metadata, string printerServerUrl);

    /// <summary>
    /// Retrieves a camera snapshot image from a printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Image data as byte array, or null if no camera or retrieval fails</returns>
    Task<byte[]?> GetCameraSnapshotAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Retrieves camera stream and snapshot URLs for a printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Tuple of (streamUrl, snapshotUrl), either or both may be null</returns>
    Task<(string? StreamUrl, string? SnapshotUrl)> GetCameraUrlsForPrinterAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Retrieves the history of print jobs for a printer.
    /// </summary>
    /// <param name="printerId">The printer ID</param>
    /// <param name="limit">Maximum number of jobs to return, or null for no limit</param>
    /// <param name="start">Starting index for pagination, or null to start from beginning</param>
    /// <param name="since">Return jobs after this date, or null for no date filter</param>
    /// <param name="before">Return jobs before this date, or null for no date filter</param>
    /// <param name="order">Sort order for results (asc/desc), or null for default</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Paginated history list with job records and total count</returns>
    Task<HistoryListResponse> GetHistoryListAsync(Guid printerId, int? limit, int? start, DateTime? since, DateTime? before, string? order, CancellationToken ct);

    /// <summary>
    /// Probes backend history without collapsing unsupported, unavailable, and
    /// failed queries into an authoritative empty history.
    /// </summary>
    /// <param name="printerId">The printer ID.</param>
    /// <param name="limit">Maximum number of jobs to return.</param>
    /// <param name="start">Starting pagination index.</param>
    /// <param name="since">Inclusive lower timestamp bound.</param>
    /// <param name="before">Exclusive upper timestamp bound.</param>
    /// <param name="order">Sort order.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A typed result whose authoritative value may validly contain zero jobs.</returns>
    Task<HistoryListProbeResult> ProbeHistoryListAsync(
        Guid printerId,
        int? limit,
        int? start,
        DateTime? since,
        DateTime? before,
        string? order,
        CancellationToken ct);

    /// <summary>
    /// Retrieves details for a specific print job from printer history.
    /// </summary>
    /// <param name="printerId">The printer ID</param>
    /// <param name="jobId">The backend-specific job identifier</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Complete job details including print time, filament used, and outcome</returns>
    Task<HistoryJob> GetHistoryJobAsync(Guid printerId, string jobId, CancellationToken ct);

    /// <summary>
    /// Retrieves validated thumbnail image content for a historical print job.
    /// </summary>
    /// <param name="printerId">The printer ID.</param>
    /// <param name="jobId">The backend-specific history job identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Validated image bytes and media type.</returns>
    Task<HistoryThumbnailContent> GetHistoryThumbnailAsync(
        Guid printerId,
        string jobId,
        CancellationToken ct);

    /// <summary>
    /// Retrieves the active print job thumbnail when the supplied cache token matches the current image.
    /// </summary>
    Task<HistoryThumbnailContent?> GetCurrentJobThumbnailAsync(
        Guid printerId,
        string? cacheToken,
        CancellationToken ct);

    /// <summary>
    /// Probes one exact backend history ID without treating malformed, unavailable,
    /// or unsupported responses as authoritative absence.
    /// </summary>
    /// <param name="printerId">The printer ID.</param>
    /// <param name="jobId">Backend-specific history identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A typed exact-detail authority result.</returns>
    Task<HistoryJobProbeResult> ProbeHistoryJobAsync(
        Guid printerId,
        string jobId,
        CancellationToken ct);

    /// <summary>
    /// Retrieves aggregate statistics for all print jobs in printer history.
    /// </summary>
    /// <param name="printerId">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Aggregated totals including total jobs, time, filament, and longest job</returns>
    Task<HistoryTotals> GetHistoryTotalsAsync(Guid printerId, CancellationToken ct);

    /// <summary>
    /// Deletes a specific print job from the printer's history.
    /// </summary>
    /// <param name="printerId">The printer ID</param>
    /// <param name="jobId">The backend-specific job identifier to delete</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if deletion succeeded, false if job not found or deletion failed</returns>
    Task<bool> DeleteHistoryJobAsync(Guid printerId, string jobId, CancellationToken ct);

    /// <summary>
    /// Enables the camera for a printer (if supported by backend).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if camera enabled successfully, false if not supported or failed</returns>
    Task<bool> EnableCameraAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Disables the camera for a printer (if supported by backend).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if camera disabled successfully, false if not supported or failed</returns>
    Task<bool> DisableCameraAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Sends a home command for all axes (X, Y, Z).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if home command sent successfully, false if operation not supported</returns>
    Task<bool> SendHomeAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Sends a home command for X and Y axes only (horizontal movement).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if home command sent successfully, false if operation not supported</returns>
    Task<bool> HomeXYAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Sends a home command for Z axis only (vertical movement).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if home command sent successfully, false if operation not supported</returns>
    Task<bool> HomeZAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Sets target temperatures for hotend and/or bed heaters.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="hotend">Target hotend temperature in Celsius, or null to leave unchanged</param>
    /// <param name="bed">Target bed temperature in Celsius, or null to leave unchanged</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Outcome distinguishing success, missing printer, unsupported backend, busy upstream, or unreachable backend.</returns>
    Task<PrinterControlOutcome> SetTempsAsync(Guid id, double? hotend, double? bed, CancellationToken ct);

    /// <summary>
    /// Moves the print head by specified offsets from current position (relative movement).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="x">X-axis offset in millimeters, or null to skip X movement</param>
    /// <param name="y">Y-axis offset in millimeters, or null to skip Y movement</param>
    /// <param name="z">Z-axis offset in millimeters, or null to skip Z movement</param>
    /// <param name="f">Feedrate in mm/min, or null to use backend default</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Outcome distinguishing success, missing printer, unsupported backend, busy upstream, or unreachable backend.</returns>
    Task<PrinterControlOutcome> MoveAsync(Guid id, double? x, double? y, double? z, double? f, CancellationToken ct);

    /// <summary>
    /// Moves the print head to specified absolute position coordinates.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="x">Target X-axis position in millimeters, or null to skip X movement</param>
    /// <param name="y">Target Y-axis position in millimeters, or null to skip Y movement</param>
    /// <param name="z">Target Z-axis position in millimeters, or null to skip Z movement</param>
    /// <param name="f">Feedrate in mm/min, or null to use backend default</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Outcome distinguishing success, missing printer, unsupported backend, busy upstream, or unreachable backend.</returns>
    Task<PrinterControlOutcome> MoveToAsync(Guid id, double? x, double? y, double? z, double? f, CancellationToken ct);

    /// <summary>
    /// Pauses the currently running print job without canceling it.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if pause succeeded, false if backend unavailable or unsupported</returns>
    Task<bool> PauseAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Resumes a paused print job from where it was paused.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if resume succeeded, false if backend unavailable or unsupported</returns>
    Task<bool> ResumeAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Gracefully cancels the currently running print job.
    /// Uses CANCEL_PRINT macro on Moonraker, stop endpoint on PrusaLink, cancel command on OctoPrint.
    /// Heaters will cool down and the print cannot be resumed after cancellation.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if cancel succeeded, false if backend unavailable or unsupported</returns>
    Task<bool> CancelPrintAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Executes a lifecycle command with a typed result suitable for durable queue control.
    /// A false provider response is unknown unless the command was rejected before I/O.
    /// Abort bounds both lookup and provider waits by <paramref name="ct"/> and rejects
    /// interrupted lookup as unsent, distinct from cancellation after provider invocation.
    /// </summary>
    Task<BackendControlOutcome> ExecuteControlAsync(
        Guid id,
        BackendControlOperation operation,
        CancellationToken ct);

    /// <summary>Reject a queued Abort before delivery if the resolved printer changed since preflight.</summary>
    Task<BackendControlOutcome> ExecuteQueuedAbortAsync(Guid id, long expectedPrinterRevision, CancellationToken ct);

    /// <summary>Recheck the incident against the resolved printer immediately before Pause, Resume or Cancel.</summary>
    Task<BackendControlOutcome> ExecuteIncidentControlAsync(
        Guid id, BackendControlOperation operation, Func<Printer, Task<bool>> isCurrent, CancellationToken ct);

    /// <summary>
    /// Reads the physical completion of a previously accepted lifecycle command once, bounded by a short timeout.
    /// Never polls or resends the command; any failure or unsupported backend is <see cref="BackendControlCompletion.Unknown"/>.
    /// </summary>
    /// <param name="id">The printer that accepted the command.</param>
    /// <param name="providerCommandId">The provider command id recorded when the command was sent.</param>
    /// <param name="endpointFingerprint">
    /// Fingerprint of the backend endpoint the command was sent to. A printer since repointed elsewhere reads as Unknown.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    Task<BackendControlCompletion> ReadControlCompletionAsync(Guid id, string providerCommandId, string endpointFingerprint, CancellationToken ct);

    /// <summary>
    /// Immediately stops and cancels the currently running print job using emergency stop (M112).
    /// This is more aggressive than CancelPrintAsync - use only in emergencies.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if stop succeeded, false if backend unavailable or unsupported</returns>
    Task<bool> EmergencyStopAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Reboots the printer's microcontroller (MCU).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if restart succeeded, false if backend unavailable or unsupported</returns>
    Task<bool> FirmwareRestartAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Disables all stepper motors on the printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if motors disabled successfully, false if backend unavailable or unsupported</returns>
    Task<bool> DisableMotorsAsync(Guid id, CancellationToken ct);

    /// <summary>Performs a bounded relative extrusion through the backend's maintenance capability.</summary>
    Task<bool> ExtrudeFilamentAsync(Guid id, double distanceMm, int feedrateMmPerMinute, CancellationToken ct);

    /// <summary>Saves a calibrated Z-offset through the backend's firmware capability.</summary>
    Task<bool> SaveZOffsetToFirmwareAsync(Guid id, decimal offsetMm, CancellationToken ct);

    /// <summary>Sets the part-cooling fan to a bounded percentage through a semantic backend capability.</summary>
    Task<bool> SetFanSpeedAsync(Guid id, int speedPercent, CancellationToken ct);

    /// <summary>Sets only the runtime speed override percentage through a semantic backend capability.</summary>
    Task<bool> SetSpeedFactorAsync(Guid id, double percent, CancellationToken ct);

    /// <summary>Sets only the runtime flow override percentage through a semantic backend capability.</summary>
    Task<bool> SetFlowFactorAsync(Guid id, double percent, CancellationToken ct);

    /// <summary>Turns off all heaters through an explicitly supported backend operation.</summary>
    Task<bool> TurnOffHeatersAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Gets the backend-neutral sensors from a fresh online cached status, or an empty list when
    /// the printer is offline, stale or uncached. Used to validate targeted sensor writes.
    /// </summary>
    IReadOnlyList<PrinterSensorDto> GetLiveSensors(Guid id);

    /// <summary>
    /// Dispatches a pre-validated targeted sensor write through <see cref="ISupportsSensorControl"/>.
    /// Callers must validate against the advertised writable descriptors first.
    /// </summary>
    Task<bool> SetSensorValueAsync(Guid id, string sensorId, PrinterSensorQuantity quantity, double value, CancellationToken ct);

    /// <summary>
    /// Reads the recent temperature history kept by the printer itself through <see cref="ISupportsTemperatureHistory"/>.
    /// Returns null when the printer does not exist; an empty result when its backend keeps no history
    /// or the history cannot be read right now.
    /// </summary>
    Task<PrinterTemperatureHistoryDto?> GetTemperatureHistoryAsync(Guid id, CancellationToken ct);

    /// <summary>Applies a bounded transient relative Z-offset adjustment through a semantic backend capability.</summary>
    Task<bool> AdjustZOffsetAsync(Guid id, decimal offsetMm, CancellationToken ct);

    /// <summary>Performs a typed multi-material action through the backend capability.</summary>
    Task<bool> ExecuteMmuAsync(Guid id, MmuControlRequest request, CancellationToken ct);

    /// <summary>Resolves the requested MMU lane's unload temperature, floored by verified safety and bounded by installed hardware.</summary>
    Task<double> GetMmuUnloadTemperatureAsync(Guid id, MmuControlRequest request, double minimumTemperatureC, CancellationToken ct);

    /// <summary>
    /// Sends an arbitrary G-code command to the printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="gcode">The G-code command string to execute (e.g., "LOAD_FILAMENT", "M600")</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if command sent successfully, false if backend unavailable or unsupported</returns>
    Task<bool> SendGcodeAsync(Guid id, string gcode, CancellationToken ct);

    /// <summary>
    /// Retrieves object-exclusion state for the active print job.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Current job objects, or null if the printer does not exist.</returns>
    Task<PrintJobObjectListDto?> GetPrintJobObjectsAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Excludes a named object from the active print job.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="objectName">The object name from object-exclusion metadata</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Command result indicating success or validation/backend failure.</returns>
    Task<CommandResult> ExcludePrintJobObjectAsync(Guid id, string objectName, CancellationToken ct);

    /// <summary>Checks the confirmed run against the current dispatch and printer before excluding the object.</summary>
    Task<CommandResult> ExcludePrintJobObjectAsync(Guid id, ExcludePrintJobObjectRequest request, CancellationToken ct);

    /// <summary>Returns the current managed dispatch identity, or null for an unmanaged print.</summary>
    Task<Guid?> GetActivePrintRunIdAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Loads filament into the extruder via the backend's filament control capability.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CommandResult with success/failure and descriptive message</returns>
    Task<CommandResult> LoadFilamentAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Unloads filament from the extruder via the backend's filament control capability.
    /// Returns the residual weight of the outgoing spool so the operator's
    /// "return to shelf" workflow can log inventory in one round-trip.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="toolheadIndex">
    /// Optional zero-based toolhead / lane index whose spool should be treated as the
    /// outgoing spool for residual-weight capture. When <c>null</c>, the source of truth
    /// is the printer's active spool toolhead (<see cref="PrinterLoadedSpoolResolver"/>)
    /// falling back to the primary toolhead's <see cref="Toolhead.CurrentSpoolId"/>. Provided so
    /// the guided swap flow can target a specific MMU gate / U1 lane without breaking
    /// existing callers.
    /// </param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>FilamentUnloadResult with success/failure, message, and residual spool weight.</returns>
    Task<FilamentUnloadResult> UnloadFilamentAsync(Guid id, int? toolheadIndex, CancellationToken ct);

    /// <summary>
    /// Initiates a filament change procedure via the backend's filament control capability.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CommandResult with success/failure and descriptive message</returns>
    Task<CommandResult> ChangeFilamentAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Sets or clears the active Spoolman spool for a printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="spoolId">The spool ID to activate, or null to clear</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CommandResult with success/failure and descriptive message</returns>
    Task<CommandResult> SetActiveSpoolAsync(Guid id, int? spoolId, CancellationToken ct);

    /// <summary>
    /// Lists available spools from the Spoolman instance connected to a printer's backend.
    /// Routes through the printer's backend proxy so each printer can use its own Spoolman server.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Parsed spool DTOs, or null if the printer is not found or does not support Spoolman</returns>
    Task<IReadOnlyList<SpoolmanSpoolDto>?> ListPrinterSpoolsAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Assigns a Spoolman spool to a specific toolhead (by index) on a printer.
    /// Fetches spool details from Spoolman to populate material and color information.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="toolheadIndex">Zero-based index of the toolhead (T0, T1, T2, etc.)</param>
    /// <param name="spoolId">The Spoolman spool ID to assign</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CommandResult with success/failure and descriptive message</returns>
    Task<CommandResult> SetToolheadSpoolAsync(Guid id, int toolheadIndex, int spoolId, CancellationToken ct);

    /// <summary>
    /// Assigns a Spoolman spool to a specific toolhead, optionally writing a durable
    /// guided-swap override audit record in the SAME transaction as the binding so the two
    /// commit atomically (GitHub issue OlyForge3D/PrintFarmer#710, B6).
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="toolheadIndex">Zero-based index of the toolhead (T0, T1, T2, etc.)</param>
    /// <param name="spoolId">The Spoolman spool ID to assign</param>
    /// <param name="overrideAudit">
    /// When non-null, an override audit record is staged and committed atomically with the
    /// binding. Supplied only for an authorized mismatch override; never persisted on a failed
    /// bind. Pass null for normal (non-override) assignments.
    /// </param>
    /// <param name="policy">
    /// Governs how a null commit-time Spoolman re-resolution is handled.
    /// <see cref="SpoolBindPolicy.Guided"/> fails closed (persists nothing);
    /// <see cref="SpoolBindPolicy.Direct"/> preserves the legacy assign-anyway behavior for
    /// the generic direct control and the disabled-gate path (issue #710, C1).
    /// </param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CommandResult with success/failure and descriptive message</returns>
    Task<CommandResult> SetToolheadSpoolAsync(
        Guid id,
        int toolheadIndex,
        int spoolId,
        FilamentSwapOverrideContext? overrideAudit,
        SpoolBindPolicy policy,
        CancellationToken ct);

    /// <summary>
    /// Clears the spool assignment from a specific toolhead (by index) on a printer.
    /// Removes the spool ID, material, and color information.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="toolheadIndex">Zero-based index of the toolhead (T0, T1, T2, etc.)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CommandResult with success/failure and descriptive message</returns>
    Task<CommandResult> ClearToolheadSpoolAsync(Guid id, int toolheadIndex, CancellationToken ct);

    /// <summary>
    /// Ensures MMU virtual toolhead records exist for a multi-material printer.
    /// For legacy printers created before multi-toolhead tracking, this creates
    /// the missing MmuGate toolhead rows so spool assignment works.
    /// Idempotent — no-op if gates already exist or printer is not MMU.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CommandResult indicating what happened</returns>
    Task<CommandResult> EnsureMmuToolheadsAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Like <see cref="EnsureMmuToolheadsAsync(Guid, CancellationToken)"/> but grows the persisted
    /// MMU gate rows to at least <paramref name="minGateCount"/> (capped at 16) so a live-reported
    /// port count above the default 4 is persisted (issue #3390). Additive and idempotent.
    /// </summary>
    Task<CommandResult> EnsureMmuToolheadsAsync(Guid id, int minGateCount, CancellationToken ct);

    /// <summary>
    /// Runs <see cref="EnsureMmuToolheadsAsync(Guid, CancellationToken)"/> for every multi-material printer so persisted
    /// MMU gate rows that are missing (e.g. a legacy AD5X with only Gate 1-3) are repaired
    /// (issue #3323). Idempotent and safe to race with explicit ensure requests; a failure on
    /// one printer is logged and does not stop the rest. Intended to run in a dedicated DI
    /// scope because it clears the scoped change tracker after a failed printer.
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The number of multi-material printers whose repair reported success.</returns>
    Task<int> RepairMissingMmuGatesAsync(CancellationToken ct);

    /// <summary>
    /// Synchronizes MMU virtual toolheads on an already-loaded Printer entity after
    /// the MultiMaterial property changes. Creates MmuGate toolheads when toggled on,
    /// removes them and their fallback memberships when toggled off. Does NOT save changes —
    /// caller must call SaveChangesAsync.
    /// </summary>
    /// <param name="printer">The loaded Printer entity (with Toolheads navigation populated)</param>
    /// <param name="wasMultiMaterial">The previous value of MultiMaterial before the edit</param>
    /// <param name="mmuGateCount">Number of MMU gate slots (default 4)</param>
    /// <param name="ct">Cancellation token.</param>
    Task SyncMmuToolheadsOnEntityAsync(
        Printer printer,
        bool wasMultiMaterial,
        int mmuGateCount = 4,
        CancellationToken ct = default);

    /// <summary>
    /// Saves the pending printer edits and its Buddy camera in one unit of work.
    /// Re-registers the stream even when the host is unchanged. An empty host removes the camera.
    /// </summary>
    Task SaveWithBuddyCameraAsync(Printer printer, string buddyCameraIp, CancellationToken ct);

    /// <summary>
    /// Starts printing a gcode file that exists on the printer's storage.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="filename">Filename of gcode file on printer (backend-specific path format)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if print started successfully, false if backend unavailable or file not found</returns>
    Task<bool> StartPrintFromFileAsync(Guid id, string filename, CancellationToken ct);

    /// <summary>
    /// Deletes a gcode file from the printer's storage.
    /// </summary>
    /// <remarks>Legacy backend seam only. Never use for catalog or HTTP deletion;
    /// use IPrinterFileDeleteService for authority, consent, fencing and durable outcomes.</remarks>
    /// <param name="id">The printer ID</param>
    /// <param name="filename">The filename to delete (backend-specific path format)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if deletion succeeded, false if not supported or file not found</returns>
    Task<bool> DeletePrinterFileAsync(Guid id, string filename, CancellationToken ct);

    /// <summary>
    /// Uploads a gcode file to the printer's storage.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="filename">The desired filename on printer storage (backend-specific path format)</param>
    /// <param name="stream">The file stream to upload (not closed by this method)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if upload succeeded, false if backend unavailable or unsupported</returns>
    Task<bool> UploadGcodeAsync(Guid id, string filename, Stream stream, CancellationToken ct);

    /// <summary>
    /// Uploads a gcode file to the printer and starts printing it in a single backend operation.
    /// Each backend handles any required delays, path resolution, or protocol-specific steps
    /// between upload and print start.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="filename">The desired filename on printer storage</param>
    /// <param name="stream">The file stream to upload (not closed by this method)</param>
    /// <param name="progress">Optional progress reporter for stage transitions (Uploading → Processing → StartingPrint → Completed/Failed)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>An <see cref="UploadAndPrintResult"/> indicating success or which stage failed, or a failure result if the capability is not supported</returns>
    Task<UploadAndPrintResult> UploadAndStartPrintAsync(Guid id, string filename, Stream stream, IProgress<UploadAndPrintStage>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Retrieves the list of gcode files stored on the printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Array of file DTOs representing files on printer storage, or empty array if none found</returns>
    Task<PrinterFileDto[]> GetFileListAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Downloads a gcode file from the printer's storage.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="filename">The filename to download (backend-specific path format)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>File contents as byte array, or null if download failed or not supported</returns>
    Task<byte[]?> DownloadPrinterFileAsync(Guid id, string filename, CancellationToken ct);

    /// <summary>
    /// Retrieves the current print job status for a printer.
    /// </summary>
    /// <param name="id">The printer ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Current print job status DTO, or null if no job running or status unavailable</returns>
    Task<PrintJobStatusDto?> GetPrintJobStatusAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Creates multiple printers in bulk, with configurable handling of duplicates.
    /// </summary>
    /// <param name="printers">Array of printer creation DTOs</param>
    /// <param name="duplicateHandling">How to handle duplicates: "skip", "overwrite", or "error" (default: "skip")</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Object containing creation results and status (successful count, failed items, etc.)</returns>
    Task<object> BulkCreatePrintersAsync(CreatePrinterFromDiscoveryDto[] printers, string duplicateHandling = "skip", CancellationToken ct = default);

    /// <summary>
    /// Imports printers from a file stream (CSV or JSON format).
    /// </summary>
    /// <param name="stream">The file stream to import from (CSV or JSON format)</param>
    /// <param name="fileName">The filename (used to detect format: .csv or .json)</param>
    /// <param name="duplicateHandling">How to handle duplicates: "skip", "overwrite", or "error" (default: "skip")</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Object containing import results and status (successful count, failed items, etc.)</returns>
    Task<object> ImportFromStreamAsync(Stream stream, string fileName, string duplicateHandling = "skip", CancellationToken ct = default);
}
