using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Logging;
using Farm.Infrastructure.Normalization;
using Farm.Infrastructure.Parsing;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Catalog;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Services.StorageManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Core service for managing 3D printers across multiple backend protocols with real-time status monitoring and control operations.
/// </summary>
/// <remarks>
/// This service provides comprehensive printer management capabilities including:
/// - Multi-backend support (Moonraker, PrusaLink, OctoPrint, SDCP) via plugin architecture
/// - Real-time status monitoring with SignalR broadcasting
/// - Printer control operations (home, move, temperature, print management)
/// - History tracking and job management via backend-specific capabilities
/// - CSV/JSON export for printer configurations
/// - Bulk import with duplicate handling (skip, overwrite, error)
/// - Camera integration with URL discovery and snapshot capture
/// - Circuit breaker pattern for fault tolerance
/// - Status caching and fallback for improved reliability
/// Uses BackendClientFactory and BackendCapabilityFactory for polymorphic backend access.
/// Coordinates with MultiPrinterStatusCoordinator for efficient status updates.
/// </remarks>
/// <remarks>
/// Initializes a new instance of the PrintersService with all required dependencies.
/// </remarks>
/// <param name="unitOfWork">Unit of Work for database operations</param>
/// <param name="db">Application DbContext used for snapshot pre-deletion</param>
/// <param name="backendFactory">Factory for creating backend clients</param>
/// <param name="capabilityFactory">Factory for checking backend capabilities</param>
/// <param name="catalogService">Service for manufacturer/model lookups</param>
/// <param name="httpClientFactory">Factory for HTTP clients</param>
/// <param name="logger">Logging service for diagnostics</param>
/// <param name="broadcaster">SignalR broadcaster for real-time updates</param>
/// <param name="coordinator">Coordinator for parallel status queries</param>
/// <param name="statusClientFactory">Factory for backend-specific status clients</param>
/// <param name="statusCache">Cache reader for SignalR-updated status</param>
/// <param name="locationService">Service for location management</param>
/// <param name="sensitiveDataProtector">Service for encrypting sensitive data</param>
/// <param name="spoolmanService">Service for Spoolman spool data retrieval</param>
/// <param name="go2RtcService">Service for go2rtc RTSP stream registration</param>
/// <param name="storagePathService">Resolves snapshot storage root for file-level cleanup</param>
/// <param name="spoolResolver">Resolves guided spool ids from each printer's owning source</param>
/// <param name="coverageBroadcaster">Broadcasts filament coverage invalidations after printer mutations</param>
/// <param name="activityAccumulator">Optional per-tool active-time accumulator (issue #711, round-14) consulted when wiring the per-tool attribution capability flag and reset on printer removal</param>
/// <param name="configuration">Optional configuration accessor</param>
/// <param name="membershipNotifier">Optional notifier for queue subscription membership changes (issue #1731); null in contexts that don't need it</param>
/// <param name="spoolmanStatusCache">Optional shared status-path spool cache (issue #2338) used by <see cref="GetAllCompleteDtosAsync"/>'s DB fallback to coalesce repeated spool lookups and bound their concurrency/timeout; null falls back to direct (uncached) <see cref="Farm.Infrastructure.Services.Interfaces.ISpoolmanService"/> reads</param>
/// <param name="cameraSyncTrigger">Optional trigger that queues plugin camera discovery for newly created printers (issue #3328)</param>
/// <param name="spoolBindingMutationGate">Optional coordination with central spool deletion.</param>
/// <param name="egressGuard">Vets configured camera snapshot destinations; snapshot fetches fail closed without it.</param>
/// <exception cref="ArgumentNullException">Thrown if any dependency is null</exception>
public class PrintersService(
    IUnitOfWork unitOfWork,
    AppDbContext db,
    IBackendClientFactory backendFactory,
    IBackendCapabilityFactory capabilityFactory,
    Catalog.ICatalogService catalogService,
    IHttpClientFactory httpClientFactory,
    ILogger<PrintersService> logger,
    IPrinterStatusBroadcaster broadcaster,
    IMultiPrinterStatusCoordinator coordinator,
    IPrinterStatusClientFactory statusClientFactory,
    Farm.Infrastructure.Services.Printers.IPrinterStatusCacheReader statusCache,
    Farm.Infrastructure.Services.Locations.ILocationService locationService,
    Farm.Infrastructure.Services.Security.ISensitiveDataProtector sensitiveDataProtector,
    Farm.Infrastructure.Services.Interfaces.ISpoolmanService spoolmanService,
    Farm.Infrastructure.Services.Cameras.IGo2RtcService go2RtcService,
    IStoragePathService storagePathService,
    IFilamentCoverageSpoolResolver spoolResolver,
    Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster? coverageBroadcaster = null,
    Farm.Infrastructure.Services.Maintenance.IToolheadActivityAccumulator? activityAccumulator = null,
    IConfiguration? configuration = null,
    Farm.Infrastructure.Services.Queue.IQueueSubscriptionMembershipNotifier? membershipNotifier = null,
    Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache? spoolmanStatusCache = null,
    Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger? cameraSyncTrigger = null,
    SpoolBindingMutationGate? spoolBindingMutationGate = null,
    Farm.Infrastructure.Network.IEgressGuard? egressGuard = null) : IPrintersService
{
    private readonly IUnitOfWork _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
    private readonly AppDbContext _db = db ?? throw new ArgumentNullException(nameof(db));
    private readonly Catalog.ICatalogService _catalogService = catalogService ?? throw new ArgumentNullException(nameof(catalogService));
    private readonly IBackendClientFactory _backendFactory = backendFactory ?? throw new ArgumentNullException(nameof(backendFactory));
    private readonly IBackendCapabilityFactory _capabilityFactory = capabilityFactory ?? throw new ArgumentNullException(nameof(capabilityFactory));
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    private readonly ILogger<PrintersService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly IPrinterStatusBroadcaster _broadcaster = broadcaster ?? throw new ArgumentNullException(nameof(broadcaster));
    private readonly IMultiPrinterStatusCoordinator _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    private readonly IPrinterStatusClientFactory _statusClientFactory = statusClientFactory ?? throw new ArgumentNullException(nameof(statusClientFactory));
    private readonly Farm.Infrastructure.Services.Printers.IPrinterStatusCacheReader _statusCache = statusCache ?? throw new ArgumentNullException(nameof(statusCache));
    private readonly Farm.Infrastructure.Services.Locations.ILocationService _locationService = locationService ?? throw new ArgumentNullException(nameof(locationService));
    private readonly Farm.Infrastructure.Services.Security.ISensitiveDataProtector _sensitiveDataProtector = sensitiveDataProtector ?? throw new ArgumentNullException(nameof(sensitiveDataProtector));
    private readonly Farm.Infrastructure.Services.Interfaces.ISpoolmanService _spoolmanService = spoolmanService ?? throw new ArgumentNullException(nameof(spoolmanService));
    private readonly Farm.Infrastructure.Services.Cameras.IGo2RtcService _go2RtcService = go2RtcService ?? throw new ArgumentNullException(nameof(go2RtcService));
    private readonly IStoragePathService _storagePathService = storagePathService ?? throw new ArgumentNullException(nameof(storagePathService));

    // Optional: #709 filament coverage broadcaster. Nullable so unit tests
    // that build PrintersService directly do not need to supply a mock.
    private readonly IFilamentCoverageSpoolResolver _spoolResolver = spoolResolver ?? throw new ArgumentNullException(nameof(spoolResolver));
    private readonly Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster? _coverageBroadcaster = coverageBroadcaster;

    // Optional (issue #711, round-14): shared in-memory per-tool activity accumulator. Nullable so
    // unit tests that build PrintersService directly need not supply it. Used to discard a printer's
    // accumulated telemetry when it is deleted.
    private readonly Farm.Infrastructure.Services.Maintenance.IToolheadActivityAccumulator? _activityAccumulator = activityAccumulator;

    // Optional (#1731): direct membership-change SignalR hint, notified after RemoveAsync
    // deletes a printer (changes queue-reader subscription eligibility). Nullable so unit
    // tests that build PrintersService directly need not supply it.
    private readonly Farm.Infrastructure.Services.Queue.IQueueSubscriptionMembershipNotifier? _membershipNotifier = membershipNotifier;

    // Optional (issue #2338): shared status-path spool cache used by GetAllCompleteDtosAsync's
    // DB fallback so repeated spool lookups (across printers and across requests within the
    // cache TTL) are coalesced instead of hitting Spoolman uncached and sequentially. Nullable
    // so unit tests that build PrintersService directly need not supply it -- the fallback then
    // degrades to a direct (uncached) ISpoolmanService read, still bounded by
    // FallbackSpoolLookupTimeout.
    private readonly Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache? _spoolmanStatusCache = spoolmanStatusCache;

    // Optional (#3328): queues plugin camera discovery for newly created printers.
    private readonly Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger? _cameraSyncTrigger = cameraSyncTrigger;

    /// <summary>
    /// Maximum number of concurrent Spoolman spool lookups performed by
    /// <see cref="PrefetchFallbackSpoolsAsync"/> for a single <see cref="GetAllCompleteDtosAsync"/>
    /// call (issue #2338). Bounds fan-out so a large fleet with many distinct spool IDs doesn't
    /// open unbounded concurrent HTTP requests to Spoolman.
    /// </summary>
    private const int MaxConcurrentSpoolLookups = 8;

    /// <summary>
    /// Per-lookup timeout for the <see cref="GetAllCompleteDtosAsync"/> spool fallback path
    /// (issue #2338), deliberately shorter than the 30s <c>HttpClient.Timeout</c> configured for
    /// the <see cref="Farm.Infrastructure.Services.Interfaces.ISpoolmanService"/> typed client
    /// (<c>ServiceCollectionExtensions.cs</c>). An unreachable Spoolman then degrades a single
    /// lookup instead of multiplying N x 30s across every printer needing the fallback.
    /// </summary>
    private static readonly TimeSpan FallbackSpoolLookupTimeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Re-probe cadence (hours) for <see cref="RefreshDetectedFirmwareIdentityAsync"/>, configurable via
    /// <c>Discovery:FirmwareReprobeIntervalHours</c>. Defaults to 6h — the bottom of the 6-12h range
    /// disposed for #1618 / #1613 §10.2 — decoupling the (possibly much more frequent) network scan
    /// tick from the desired firmware-refresh cadence.
    /// </summary>
    private readonly int _firmwareReprobeIntervalHours =
        configuration?.GetValue<int?>("Discovery:FirmwareReprobeIntervalHours") ?? 6;

    /// <summary>
    /// Maximum supported toolhead index to prevent runaway gate creation.
    /// Most MMU printers support 4-8 toolheads; 16 is a generous upper bound.
    /// </summary>
    private const int MaxToolheadIndex = 16;
    private const string ToolheadPrinterIndexUniqueIndexName = "UX_Toolheads_PrinterId_Index";

    /// <summary>
    /// Gets the appropriate backend client for a printer based on its backend type.
    /// Returns the generic IBackendClient which should be cast to capability interfaces as needed.
    /// </summary>
    private IBackendClient GetBackendClient(PrinterBackend backend)
    {
        return _backendFactory.GetClient(backend);
    }

    /// <summary>
    /// Resolves Snapmaker U1-style Moonraker port and catalog hints during manual onboarding.
    /// </summary>
    private async Task ApplyMoonrakerOnboardingHintsAsync(CreatePrinterFromDiscoveryDto dto, CancellationToken ct)
    {
        if (dto.Backend != PrinterBackend.Moonraker ||
            !Uri.TryCreate(dto.ServerUrl, UriKind.Absolute, out Uri? serverUri))
        {
            return;
        }

        using HttpClient client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);

        MoonrakerEndpointResolution? resolution = await MoonrakerOnboardingResolver.ResolveAsync(
            client,
            serverUri,
            dto.BackendPort,
            ct);

        if (resolution is null)
        {
            return;
        }

        dto.BackendPort = resolution.BackendPort;
        if (resolution.BackendPort == MoonrakerOnboardingResolver.SnapmakerU1MoonrakerPort)
        {
            dto.FrontendPort = MoonrakerOnboardingResolver.SnapmakerU1MoonrakerPort;
        }

        if (resolution.IsSnapmakerU1)
        {
            if (string.IsNullOrWhiteSpace(dto.Manufacturer))
            {
                dto.Manufacturer = resolution.Manufacturer;
            }

            if (string.IsNullOrWhiteSpace(dto.Model))
            {
                dto.Model = resolution.Model;
            }

            if (string.IsNullOrWhiteSpace(dto.NewManufacturerName))
            {
                dto.NewManufacturerName = resolution.Manufacturer;
            }

            if (string.IsNullOrWhiteSpace(dto.NewModelName))
            {
                dto.NewModelName = resolution.Model;
            }

            if (string.IsNullOrWhiteSpace(dto.Name) && !string.IsNullOrWhiteSpace(resolution.DeviceName))
            {
                dto.Name = resolution.DeviceName;
            }
        }

        // Manual "add printer" resolution is still a live Klipper/Moonraker probe (stock or
        // Snapmaker U1); persist the same firmware identity fields the network-scan discovery
        // probe records, so both onboarding paths feed calibration context resolution identically
        // (#1618 / #1613 §4.5.1, §10.2).
        dto.FirmwareFamily = PrinterFirmwareFamily.Klipper;
        dto.GcodeDialect = PrinterGcodeDialect.Klipper;
        dto.FirmwareDetectionSource = FirmwareDetectionSource.Printer;
        dto.FirmwareDetectionConfidence = MoonrakerOnboardingResolver.MapConfidenceScore(resolution.ConfidenceScore);
        dto.FirmwareDetectionVersion = MoonrakerOnboardingResolver.FirmwareProbeVersion;
        dto.FirmwareDetectedAtUtc = DateTime.UtcNow;
        dto.FirmwareVersion = MoonrakerOnboardingResolver.ExtractSoftwareVersion(resolution.ResponseContent);
    }

    private static string? FirstNonWhiteSpace(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
    }

    /// <summary>
    /// Retrieves print job history for a printer from its backend API.
    /// </summary>
    /// <param name="printerId">Unique printer identifier (GUID)</param>
    /// <param name="limit">Maximum number of history entries to return</param>
    /// <param name="start">Starting index for pagination</param>
    /// <param name="since">Filter jobs since this timestamp</param>
    /// <param name="before">Filter jobs before this timestamp</param>
    /// <param name="order">Sort order ("asc" or "desc")</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>History list response with jobs and pagination metadata</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <exception cref="NotSupportedException">Thrown when backend does not support history capability</exception>
    /// <remarks>
    /// Requires backend to implement IHistoryCapability interface.
    /// Currently supported by Moonraker and PrusaLink backends.
    /// Uses circuit breaker for fault tolerance against unavailable backends.
    /// The 'since' parameter enables incremental seeding - Moonraker supports server-side filtering,
    /// while OctoPrint requires client-side filtering.
    /// </remarks>
    public async Task<HistoryListResponse> GetHistoryListAsync(Guid printerId, int? limit, int? start, DateTime? since, DateTime? before, string? order, CancellationToken ct)
    {
        HistoryListProbeResult probe = await ProbeHistoryListAsync(
            printerId,
            limit,
            start,
            since,
            before,
            order,
            ct);
        if (probe.Status == HistoryProbeStatus.Authoritative &&
            probe.History is not null)
        {
            return probe.History;
        }

        throw probe.Status switch
        {
            HistoryProbeStatus.Unsupported =>
                new NotSupportedException("The printer backend does not support history."),
            HistoryProbeStatus.Unavailable
                when probe.FailureCode == HistoryProbeFailureCodes.Timeout =>
                new TimeoutException("Printer history request timed out."),
            HistoryProbeStatus.Unavailable
                when probe.FailureCode == HistoryProbeFailureCodes.TransportUnavailable =>
                new HttpRequestException("Printer history transport is unavailable."),
            HistoryProbeStatus.Unavailable =>
                new InvalidOperationException("Printer history is currently unavailable."),
            _ when probe.FailureCode == "printer_not_found" =>
                new KeyNotFoundException($"Printer {printerId} was not found."),
            _ when probe.FailureCode == "history_completeness_unproven" =>
                new HistoryAuthorityException(
                    "The printer backend could not prove the requested history range."),
            _ => new InvalidOperationException("Printer history could not be queried."),
        };
    }

    /// <inheritdoc />
    public async Task<HistoryListProbeResult> ProbeHistoryListAsync(
        Guid printerId,
        int? limit,
        int? start,
        DateTime? since,
        DateTime? before,
        string? order,
        CancellationToken ct)
    {
        Printer? printer = await FindByIdAsync(printerId, ct).ConfigureAwait(false);
        if (printer is null)
        {
            return HistoryListProbeResult.Error("printer_not_found");
        }

        var backend = (PrinterBackend)printer.Backend;
        if (!_capabilityFactory.TryGetHistoryClientTyped(
                backend,
                out ISupportsHistory? historyClient))
        {
            _logger.LogWarning(
                "[History] Printer {PrinterId} backend {PrinterBackend} does not support history",
                printerId,
                backend);
            return HistoryListProbeResult.Unsupported();
        }

        try
        {
            HistoryListResponse? response = await historyClient!.GetHistoryListAsync(
                printer.BackendUrl,
                limit,
                start,
                since,
                before,
                order,
                printer.Credential,
                ct).ConfigureAwait(false);
            if (response is null)
            {
                _logger.LogWarning(
                    "[History] Backend {Backend} returned no history response for printer {PrinterId}",
                    backend,
                    printerId);
                return HistoryListProbeResult.Unavailable();
            }

            if (response.AuthorityEvidence?.ProvesRequestedRange != true)
            {
                _logger.LogWarning(
                    "[History] Backend {Backend} did not prove complete history coverage for printer {PrinterId}",
                    backend,
                    printerId);
                return HistoryListProbeResult.Error(
                    "history_completeness_unproven");
            }

            _logger.LogInformation(
                "[History] Got {Count} authoritative jobs from {Backend}",
                response.Count,
                backend);
            foreach (HistoryJob job in response.Jobs)
            {
                // Some backends (e.g. PrusaLink) already populate ThumbnailUrl from
                // backend-specific data (file refs). GetHistoryThumbnailUrl keeps that value
                // (routing PrusaLink through the authenticated proxy endpoint) and only falls
                // back to metadata-derived extraction when nothing was set.
                job.ThumbnailUrl = GetHistoryThumbnailUrl(
                    printer,
                    backend,
                    job);
            }

            return HistoryListProbeResult.Authoritative(response);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(
                ex,
                "[History] Backend history timed out for printer {PrinterId}",
                printerId);
            return HistoryListProbeResult.Unavailable(
                HistoryProbeFailureCodes.Timeout);
        }
        catch (HistoryUnsupportedException ex)
        {
            _logger.LogWarning(
                ex,
                "[History] Backend history endpoint is unsupported by firmware for printer {PrinterId}",
                printerId);
            return HistoryListProbeResult.Unsupported(
                HistoryProbeFailureCodes.EndpointUnsupported);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "[History] Backend history transport unavailable for printer {PrinterId}",
                printerId);
            return HistoryListProbeResult.Unavailable(
                HistoryProbeFailureCodes.TransportUnavailable);
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(
                ex,
                "[History] Backend history socket unavailable for printer {PrinterId}",
                printerId);
            return HistoryListProbeResult.Unavailable(
                HistoryProbeFailureCodes.TransportUnavailable);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(
                ex,
                "[History] Backend history timed out for printer {PrinterId}",
                printerId);
            return HistoryListProbeResult.Unavailable(
                HistoryProbeFailureCodes.Timeout);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(
                ex,
                "[History] Backend history could not prove the requested range for printer {PrinterId}",
                printerId);
            return HistoryListProbeResult.Error(
                "history_completeness_unproven");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[History] Backend history failed for printer {PrinterId}",
                printerId);
            return HistoryListProbeResult.Error();
        }
    }

    /// <summary>
    /// Retrieves detailed information for a specific print job from history.
    /// </summary>
    /// <param name="printerId">Unique printer identifier (GUID)</param>
    /// <param name="jobId">Backend-specific job identifier</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Detailed job information including status, timestamps, filament usage</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <exception cref="NotSupportedException">Thrown when backend does not support history capability</exception>
    public async Task<HistoryJob> GetHistoryJobAsync(Guid printerId, string jobId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new ArgumentException("Job ID is required", nameof(jobId));
        }

        HistoryJobProbeResult probe = await ProbeHistoryJobAsync(
            printerId,
            jobId,
            ct);
        if (probe.Status == HistoryDetailProbeStatus.Found &&
            probe.Job is not null)
        {
            return probe.Job;
        }

        throw probe.Status switch
        {
            HistoryDetailProbeStatus.NotFound =>
                new KeyNotFoundException($"History job {jobId} was not found."),
            HistoryDetailProbeStatus.Unsupported =>
                new NotSupportedException("The printer backend does not support history."),
            HistoryDetailProbeStatus.Unavailable
                when probe.FailureCode == HistoryProbeFailureCodes.Timeout =>
                new TimeoutException("Printer history detail request timed out."),
            HistoryDetailProbeStatus.Unavailable
                when probe.FailureCode == HistoryProbeFailureCodes.TransportUnavailable =>
                new HttpRequestException("Printer history detail transport is unavailable."),
            HistoryDetailProbeStatus.Unavailable =>
                new InvalidOperationException("Printer history detail is currently unavailable."),
            _ when probe.FailureCode == "printer_not_found" =>
                new KeyNotFoundException($"Printer {printerId} was not found."),
            _ => new InvalidOperationException("Printer history detail could not be queried."),
        };
    }

    /// <inheritdoc />
    public async Task<HistoryJobProbeResult> ProbeHistoryJobAsync(
        Guid printerId,
        string jobId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return HistoryJobProbeResult.Error("history_job_id_required");
        }

        Printer? printer = await FindByIdAsync(printerId, ct).ConfigureAwait(false);
        if (printer is null)
        {
            return HistoryJobProbeResult.Error("printer_not_found");
        }

        var backend = (PrinterBackend)printer.Backend;
        if (!_capabilityFactory.TryGetHistoryClientTyped(
                backend,
                out ISupportsHistory? historyClient))
        {
            return HistoryJobProbeResult.Unsupported();
        }

        try
        {
            HistoryJob? job = await historyClient!.GetHistoryJobAsync(
                printer.BackendUrl,
                jobId,
                printer.Credential,
                ct).ConfigureAwait(false);
            if (job is null)
            {
                _logger.LogWarning(
                    "[History] Backend detail returned null for printer {PrinterId}, job {JobId}; treating as unavailable",
                    printerId,
                    LogSanitizer.Sanitize(jobId));
                return HistoryJobProbeResult.Unavailable();
            }

            if (string.IsNullOrWhiteSpace(job.JobId))
            {
                return HistoryJobProbeResult.Error("history_job_id_missing");
            }

            if (!string.Equals(job.JobId, jobId, StringComparison.Ordinal))
            {
                return HistoryJobProbeResult.Error("history_job_id_mismatch");
            }

            job.ThumbnailUrl = GetHistoryThumbnailUrl(
                printer,
                backend,
                job);
            return HistoryJobProbeResult.Found(job);
        }
        catch (HistoryJobNotFoundException)
        {
            return HistoryJobProbeResult.NotFound();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "[History] Detail timed out for printer {PrinterId}", printerId);
            return HistoryJobProbeResult.Unavailable(
                HistoryProbeFailureCodes.Timeout);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[History] Detail transport unavailable for printer {PrinterId}", printerId);
            return HistoryJobProbeResult.Unavailable(
                HistoryProbeFailureCodes.TransportUnavailable);
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(ex, "[History] Detail socket unavailable for printer {PrinterId}", printerId);
            return HistoryJobProbeResult.Unavailable(
                HistoryProbeFailureCodes.TransportUnavailable);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "[History] Detail timed out for printer {PrinterId}", printerId);
            return HistoryJobProbeResult.Unavailable(
                HistoryProbeFailureCodes.Timeout);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[History] Invalid detail for printer {PrinterId}", printerId);
            return HistoryJobProbeResult.Error();
        }
    }

    /// <inheritdoc />
    public async Task<HistoryThumbnailContent> GetHistoryThumbnailAsync(
        Guid printerId,
        string jobId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new ArgumentException("Job ID is required", nameof(jobId));
        }

        Printer? printer = await FindByIdAsync(printerId, ct).ConfigureAwait(false);
        if (printer is null)
        {
            throw new KeyNotFoundException($"Printer {printerId} was not found.");
        }

        IBackendClient client = GetBackendClient((PrinterBackend)printer.Backend);
        if (client is not ISupportsHistoryThumbnail thumbnailClient)
        {
            throw new NotSupportedException(
                "The printer backend does not support history thumbnails.");
        }

        return await thumbnailClient.GetHistoryThumbnailAsync(
            printer.BackendUrl,
            jobId,
            printer.Credential,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<HistoryThumbnailContent?> GetCurrentJobThumbnailAsync(
        Guid printerId,
        string? cacheToken,
        CancellationToken ct)
    {
        Printer? printer = await FindByIdAsync(printerId, ct).ConfigureAwait(false);
        if (printer is null)
        {
            throw new KeyNotFoundException($"Printer {printerId} was not found.");
        }

        IBackendClient client = GetBackendClient((PrinterBackend)printer.Backend);
        if (client is not ISupportsCurrentJobThumbnail thumbnailClient)
        {
            return null;
        }

        PrinterJob? job = await thumbnailClient.GetCurrentJobAsync(
            printer.BackendUrl,
            printer.Credential,
            ct).ConfigureAwait(false);
        if (job is null ||
            (job.PrintState is null ||
             (!job.PrintState.Equals("printing", StringComparison.OrdinalIgnoreCase) &&
              !job.PrintState.Equals("paused", StringComparison.OrdinalIgnoreCase))) ||
            string.IsNullOrWhiteSpace(job.JobName) ||
            string.IsNullOrWhiteSpace(job.ThumbnailUrl))
        {
            return null;
        }

        if (cacheToken is not null &&
            !string.Equals(
                cacheToken,
                PrinterThumbnailUrl.GetCacheToken(job.JobName, job.ThumbnailUrl, job.ThumbnailCacheIdentity),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return await thumbnailClient.GetCurrentJobThumbnailAsync(
            printer.BackendUrl,
            job.ThumbnailUrl,
            printer.Credential,
            ct).ConfigureAwait(false);
    }

    private string? GetHistoryThumbnailUrl(
        Printer printer,
        PrinterBackend backend,
        HistoryJob job)
    {
        if (!string.IsNullOrWhiteSpace(job.ThumbnailUrl))
        {
            return backend is PrinterBackend.PrusaLink or PrinterBackend.PrusaConnectLocal
                ? $"/api/printers/{printer.Id:D}/history/{Uri.EscapeDataString(job.JobId)}/thumbnail"
                : job.ThumbnailUrl;
        }

        return ExtractThumbnailUrl(
            job.Metadata ?? new Dictionary<string, object>(),
            printer.ServerUrl);
    }

    /// <summary>
    /// Builds a same-origin, authenticated proxy URL for a printer file's thumbnail from its
    /// backend-relative path, or null if no thumbnail path is available.
    /// </summary>
    /// <remarks>
    /// Never returns a backend-internal URL directly - browsers may not be able to resolve the
    /// backend's base URL (e.g. an internal Docker Compose hostname). See issue #1650.
    /// </remarks>
    private static string? BuildFileThumbnailProxyUrl(Guid printerId, string? thumbnailPath) =>
        string.IsNullOrWhiteSpace(thumbnailPath)
            ? null
            : $"/api/printers/{printerId:D}/files/thumbnail?filename={Uri.EscapeDataString(thumbnailPath)}";

    /// <summary>
    /// Retrieves aggregate statistics for all print jobs in printer history.
    /// </summary>
    /// <param name="printerId">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Job totals including total count, time spent printing, filament used</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <remarks>
    /// Calculates aggregate job statistics across all history entries.
    /// Falls back to calculating totals from full history if backend doesn't provide aggregates.
    /// Handles backends that don't support history gracefully (returns empty totals).
    /// </remarks>
    public async Task<HistoryTotals> GetHistoryTotalsAsync(Guid printerId, CancellationToken ct)
    {
        Printer? printer = await FindByIdAsync(printerId, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException();

        var backend = (PrinterBackend)printer.Backend;

        if (_capabilityFactory.TryGetHistoryClientTyped(backend, out ISupportsHistory? historyClient))
        {
            HistoryTotals? totals = await historyClient!.GetHistoryTotalsAsync(printer!.BackendUrl, printer.Credential, ct).ConfigureAwait(false);
            if (totals != null)
            {
                return totals;
            }

            // Fallback: get full history and calculate totals
            HistoryListResponse? response = await historyClient.GetHistoryListAsync(
                printer.BackendUrl,
                limit: 10000,
                start: 0,
                since: null,
                before: null,
                order: null,
                credential: printer.Credential,
                ct: ct).ConfigureAwait(false);
            if (response != null)
            {
                return CalculateOctoPrintHistoryTotals(response.Jobs);
            }
        }

        return new HistoryTotals { JobTotals = new JobTotals() };
    }

    /// <summary>
    /// Deletes a specific print job from the printer's history.
    /// </summary>
    /// <param name="printerId">Unique printer identifier (GUID)</param>
    /// <param name="jobId">Backend-specific job identifier to delete</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if deletion succeeded, false if job not found or deletion failed</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <exception cref="InvalidOperationException">Thrown when backend does not support history deletion</exception>
    /// <remarks>
    /// Permanently removes a job from the printer's history.
    /// Operation is immediate and non-reversible.
    /// Requires backend to support history capability.
    /// </remarks>
    public async Task<bool> DeleteHistoryJobAsync(Guid printerId, string jobId, CancellationToken ct)
    {
        Printer? printer = await FindByIdAsync(printerId, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException();

        var backend = (PrinterBackend)printer.Backend;

        return !_capabilityFactory.TryGetHistoryClientTyped(backend, out ISupportsHistory? historyClient)
            ? throw new InvalidOperationException("History deletion is only available for backends that support it")
            : await historyClient!.DeleteHistoryJobAsync(printer!.BackendUrl, jobId, printer.Credential, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Retrieves all printers in the database.
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>List of all printer entities</returns>
    /// <remarks>
    /// Returns basic printer entities without related navigation properties.
    /// Use GetAllWithIncludesAsync for scenarios requiring manufacturer, model, or location information.
    /// </remarks>
    public async Task<List<Printer>> GetAllAsync(CancellationToken ct)
    {
        // Repository already populates Credential property
        return await _unitOfWork.Printers.GetAllAsync(ct);
    }

    public Task<List<Guid>> GetAllIdsAsync(CancellationToken ct) =>
        _unitOfWork.Printers.GetAllIdsAsync(ct);

    /// <summary>
    /// Retrieves all printers with related entities (Manufacturer, Model, Location).
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>List of all printer entities with eager-loaded relationships</returns>
    /// <remarks>
    /// Includes Manufacturer, Model, and Location navigation properties.
    /// Use for display scenarios requiring complete printer information.
    /// </remarks>
    public async Task<List<Printer>> GetAllWithIncludesAsync(CancellationToken ct)
    {
        // Repository already populates Credential property
        return await _unitOfWork.Printers.GetAllWithIncludesAsync(ct);
    }

    /// <summary>
    /// Retrieves all printers with Toolheads included, with tracking enabled for template updates.
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>List of all printer entities with Toolheads, suitable for template application</returns>
    public async Task<List<Printer>> GetAllForTemplateUpdateAsync(CancellationToken ct)
    {
        // Repository already populates Credential property
        return await _unitOfWork.Printers.GetAllForTemplateUpdateAsync(ct);
    }

    /// <summary>
    /// Retrieves a single printer with Toolheads included, with tracking enabled for template updates.
    /// </summary>
    /// <param name="id">The printer ID (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Printer entity with Toolheads if found; otherwise null</returns>
    public async Task<Printer?> FindByIdForTemplateUpdateAsync(Guid id, CancellationToken ct)
    {
        return await _unitOfWork.Printers.FindByIdForTemplateUpdateAsync(id, ct);
    }

    /// <summary>
    /// Retrieves a single printer by its unique identifier.
    /// </summary>
    /// <param name="id">The printer ID (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Printer entity if found; otherwise null</returns>
    /// <remarks>
    /// Returns basic printer entity without related navigation properties.
    /// Use FindByIdWithIncludesAsync for scenarios requiring manufacturer or model information.
    /// </remarks>
    public async Task<Printer?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        // Repository already populates Credential property
        return await _unitOfWork.Printers.FindByIdAsync(id, ct);
    }

    /// <summary>
    /// Retrieves a single printer with related entities (Manufacturer, Model, Location).
    /// </summary>
    /// <param name="id">The printer ID (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Printer entity with eager-loaded relationships if found; otherwise null</returns>
    /// <remarks>
    /// Includes Manufacturer, Model, and Location navigation properties.
    /// Use for display scenarios requiring complete printer information.
    /// </remarks>
    public async Task<Printer?> FindByIdWithIncludesAsync(Guid id, CancellationToken ct)
    {
        return await _unitOfWork.Printers.FindByIdWithIncludesAsync(id, ct);
    }

    /// <summary>
    /// Adds a new printer to the database context (not committed until SaveChangesAsync is called).
    /// </summary>
    /// <param name="p">Printer entity to add</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <remarks>
    /// This method adds the printer to the EF Core context but does not commit the transaction.
    /// Call SaveChangesAsync to persist changes to the database.
    /// </remarks>
    public async Task AddAsync(Printer p, CancellationToken ct)
    {
        // Encrypt sensitive data before saving
        EncryptSensitiveData(p);
        await _unitOfWork.Printers.AddAsync(p, ct);

        // #1731: a newly created printer without an existing group assignment is visible
        // to every non-admin authenticated user (see QueueResourceAuthorizationService),
        // so creation changes the authorized-subscription set for already-connected
        // clients exactly like delete/reassign does. IPrintersRepository.AddAsync above
        // self-commits (see EfPrintersRepository.AddAsync), so the row is durably
        // persisted by this point and it is safe to notify here. Inside a caller-owned
        // transaction the row is not yet visible, so that caller notifies after commit (#4265).
        if (_membershipNotifier is not null && _db.Database.CurrentTransaction is null)
        {
            await _membershipNotifier.NotifyMembershipChangedAsync(ct);
        }
    }

    /// <summary>
    /// Removes a printer from the database context (not committed until SaveChangesAsync is called).
    /// </summary>
    /// <param name="p">Printer entity to remove</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <remarks>
    /// This method marks the printer for deletion in the EF Core context but does not commit the transaction.
    /// Call SaveChangesAsync to persist the deletion to the database.
    /// </remarks>
    public async Task RemoveAsync(Printer p, CancellationToken ct)
    {
        await _unitOfWork.Printers.RemoveAsync(p, ct);

        // Discard any accumulated per-tool activity so a deleted printer's buckets do not linger
        // (issue #711, round-14). Best-effort: the accumulator is a shared in-memory singleton.
        _activityAccumulator?.Reset(p.Id);

        // #1656 / PR #1660 review round 7 (Vasquez, blocking): round 6 only evicted a
        // FirmwareIdentityWriteLocks entry when a refresh/detect call *itself* discovered
        // mid-flight that the printer had vanished -- a printer deleted by a wholly separate
        // request, at any later time, with no refresh/detect racing it, left that entry
        // retained in the static process-lifetime dictionary forever, since nothing tied
        // eviction to the printer's actual lifecycle. IPrintersRepository.RemoveAsync above
        // owns and commits its own transaction (see EfPrintersRepository.RemoveAsync), so by
        // this point the row is genuinely, durably gone -- reclaim this printer's lock-table
        // entry unconditionally here, regardless of whether any refresh/detect call is, or
        // ever was, holding or waiting on it. This is safe for a concurrently in-flight
        // refresh/detect for this same printer: that caller already holds its own direct
        // object reference to the semaphore (obtained via GetFirmwareIdentityWriteLock before
        // this eviction could possibly run), so removing the dictionary entry here does not
        // disturb its wait/hold/release -- it will independently discover the deletion via
        // the SaveChangesAsync-time DbUpdateConcurrencyException check (see the round-7
        // remarks on RefreshDetectedFirmwareIdentityAsync/DetectFirmwareIdentityAsync), which
        // is the structural fix for the write-side of this same round-7 finding.
        FirmwareIdentityWriteLocks.TryRemove(p.Id, out _);

        // #1731: a deleted printer changes which printers a queue-reader client is
        // authorized to subscribe to. RemoveAsync above already committed (see remarks
        // above), so it is safe to notify here.
        if (_membershipNotifier is not null)
        {
            await _membershipNotifier.NotifyMembershipChangedAsync(ct);
        }
    }

    /// <summary>
    /// Persists all pending changes to the database.
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <remarks>
    /// Commits any pending changes made via AddAsync, RemoveAsync, or direct entity modifications.
    /// This is the only method that actually writes changes to the database.
    /// </remarks>
    public async Task SaveChangesAsync(CancellationToken ct)
    {
        await _unitOfWork.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Saves changes with automatic retry on concurrency conflicts (client-wins strategy).
    /// On conflict, waits with exponential backoff, then reloads the current RowVersion
    /// immediately before retrying to minimize the window for another conflict.
    /// </summary>
    public async Task SaveChangesWithRetryAsync(CancellationToken ct, int maxRetries = 5)
    {
        int attempt = 0;
        while (true)
        {
            try
            {
                await _unitOfWork.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (attempt < maxRetries)
            {
                attempt++;
                _logger.LogWarning(
                    "Concurrency conflict on save attempt {Attempt}/{MaxRetries}, refreshing entity values and retrying",
                    attempt, maxRetries);

                // Delay FIRST to let the conflicting write complete, then reload
                // the freshest possible RowVersion immediately before retrying.
                // Previously the delay was AFTER the reload, creating a window where
                // another writer could bump RowVersion between reload and save.
                int delayMs = (int)(Math.Pow(2, attempt) * 50) + RandomNumberGenerator.GetInt32(0, 50);
                await Task.Delay(delayMs, ct);

                foreach (var entry in ex.Entries)
                {
                    var databaseValues = await entry.GetDatabaseValuesAsync(ct);
                    if (databaseValues is null)
                    {
                        throw; // Entity was deleted — cannot retry
                    }

                    // Preserve explicit caller changes, but merge every untouched property
                    // from the concurrent database row so retrying does not erase background
                    // telemetry/configuration updates.
                    HashSet<string> callerModified = entry.Properties
                        .Where(property => property.IsModified)
                        .Select(property => property.Metadata.Name)
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (var property in entry.Properties.Where(property => !property.IsModified))
                    {
                        property.CurrentValue = databaseValues[property.Metadata];
                    }

                    entry.OriginalValues.SetValues(databaseValues);
                    KeepMergedSecretsDecrypted(entry, databaseValues, callerModified);
                }
            }
        }
    }

    /// <summary>
    /// The merge above copies stored values into untouched printer secrets and flags them modified.
    /// An untouched secret must not be rewritten: decrypt real ciphertext and treat the plaintext as
    /// original, exactly like a repository load, and leave any other stored value (legacy plaintext,
    /// ciphertext from another key ring) unmodified rather than re-encrypting it (issue #4426).
    /// Secrets the caller modified stay modified, even when equal to the stored value, so they are encrypted.
    /// </summary>
    private void KeepMergedSecretsDecrypted(
        Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry,
        Microsoft.EntityFrameworkCore.ChangeTracking.PropertyValues databaseValues,
        HashSet<string> callerModified)
    {
        if (entry.Entity is not Printer printer)
        {
            return;
        }

        foreach (string name in new[] { nameof(Printer.ApiKey), nameof(Printer.Password) })
        {
            Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry secret = entry.Property(name);
            string? stored = secret.CurrentValue as string;
            if (callerModified.Contains(name)
                || !string.Equals(stored, databaseValues[name] as string, StringComparison.Ordinal))
            {
                continue;
            }

            string? value = PlaintextOf(stored);
            secret.CurrentValue = value;
            secret.OriginalValue = value;
            secret.IsModified = false;
        }

        // A repository load builds Credential from the decrypted secrets; rebuild it so a merged
        // rotation (or username change) does not leave backend calls authenticating with stale values.
        if (printer.Credential is not null)
        {
            printer.Credential = PrinterCredential.FromAll(
                PlaintextOf(printer.ApiKey), printer.Username, PlaintextOf(printer.Password));
        }
    }

    private string? PlaintextOf(string? value) =>
        value is not null
        && Farm.Infrastructure.Data.Interceptors.SensitiveDataEncryptionInterceptor.IsProtected(value, _sensitiveDataProtector)
            ? _sensitiveDataProtector.Unprotect(value)
            : value;

    public async Task<PrinterDto[]> GetAllWithStatusDtosAsync(CancellationToken ct)
    {
        List<Printer> items = await _unitOfWork.Printers.GetAllWithIncludesAsync(ct);

        // Use coordinator to execute status retrieval in parallel with per-printer timeout
        PrinterDto?[] dtos = await _coordinator.ExecuteParallelWithTimeoutAsync<PrinterDto>(
            items,
            async (printer, timeoutCt) =>
            {
                try
                {
                    return await GetStatusDtoInternalAsync(printer, timeoutCt);
                }
                catch (Exception ex)
                {
                    _logger.LogError("Error getting status for printer {PrinterName} ({PrinterId}): {Message}", printer.Name, printer.Id, ex.Message);
                    return CreateOfflinePrinterDto(printer);
                }
            },
            TimeSpan.FromSeconds(2),
            printer =>
            {
                // Timeout handler
                _logger.LogWarning("Fast timeout occurred for printer {PrinterName} ({PrinterId})", printer.Name, printer.Id);
            },
            (printer, ex) =>
            {
                // Error handler
                _logger.LogError("Error getting status for printer {PrinterName} ({PrinterId}): {Message}", printer.Name, printer.Id, ex.Message);
            },
            ct);

        // All returned DTOs should be non-null due to fallback, but filter just in case
        return dtos.Where(d => d != null).Cast<PrinterDto>().ToArray();
    }

    /// <summary>
    /// Internal method to get status DTO for a single printer.
    /// Handles backend-specific status retrieval and DTO construction.
    /// Never returns null - always returns PrinterDto (offline on error).
    /// </summary>
#pragma warning disable CS8603
    private async Task<PrinterDto> GetStatusDtoInternalAsync(Printer p, CancellationToken ct)
    {
        PrinterDto dto;
        try
        {
            IPrinterStatusClient statusClient = _statusClientFactory.GetStatusClient(p.Backend);
            dto = await statusClient.GetPrinterDtoAsync(p, ct);
        }
        catch (ArgumentException)
        {
            _logger.LogWarning("Unsupported printer backend {PBackend} for printer {PId}", p.Backend, p.Id);
            dto = CreateOfflinePrinterDto(p);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to get DTO for printer {PId}: {Message}", p.Id, ex.Message);
            dto = CreateOfflinePrinterDto(p);
        }

        return dto with
        {
            RowVersion = p.RowVersion is { Length: > 0 }
                ? Convert.ToBase64String(p.RowVersion)
                : null,
            ConfigurationRevision = p.ConfigurationRevision,
            ShowExternalSpool = p.ShowExternalSpool,
            HasCatalogUpdate = PrinterModelTemplateDiff.GetDifferences(p).Count > 0,
        };
    }
#pragma warning restore CS8603

#pragma warning disable CS8603
    /// <summary>
    /// Retrieves real-time status for a printer including temperatures, position, and job progress.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID).</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Comprehensive status DTO with real-time printer state</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <remarks>
    /// Status includes:
    /// - Online/offline state
    /// - Current temperatures (hotend, bed)
    /// - Position (X, Y, Z coordinates)
    /// - Print job progress and time estimates
    /// - Firmware state (printing, idle, error)
    /// Uses status cache for improved performance; falls back to live backend query if cache miss.
    /// Returns offline status if backend unreachable or circuit breaker open.
    /// </remarks>
    public async Task<PrinterStatusDto> GetStatusDtoAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await _unitOfWork.Printers.FindByIdAsync(id, ct) ?? throw new KeyNotFoundException();

        // The loaded spool lives on the toolheads; managed-spool status clients resolve it from them.
        await _db.Entry(p).Collection(x => x.Toolheads).LoadAsync(ct).ConfigureAwait(false);

        try
        {
            // Delegate to the appropriate backend status client
            // Each backend client is responsible for creating the PrinterStatusDto
            _logger.LogDebug("GetStatusDtoAsync: Getting status for printer {PId} ({PName}) with backend {PBackend}", p.Id, p.Name, p.Backend);
            IPrinterStatusClient statusClient = _statusClientFactory.GetStatusClient(p.Backend);
            _logger.LogDebug("GetStatusDtoAsync: Obtained status client {Name} for printer {PId}", statusClient.GetType().Name, p.Id);
            PrinterStatusDto result = await statusClient.GetPrinterStatusAsync(p, ct);
            _logger.LogDebug("GetStatusDtoAsync: Got status for printer {PId}: IsOnline={IsOnline}, State={State}", p.Id, result.IsOnline, result.State);
            return PrinterSafetyTelemetryNormalizer.Normalize(
                result,
                existing: null,
                DateTime.UtcNow);
        }
        catch (ArgumentException ex)
        {
            // Unsupported backend type
            _logger.LogWarning("✗ Unsupported printer backend {PBackend} for printer {PId} ({PName}): {Message}", p.Backend, p.Id, p.Name, ex.Message);
            return PrinterSafetyTelemetryNormalizer.Normalize(
                new PrinterStatusDto(
                    Id: p.Id,
                    IsOnline: false,
                    State: "Unsupported",
                    Progress: null),
                existing: null,
                DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("✗ Failed to get status for printer {PId} ({PName}): {Name}: {Message}", p.Id, p.Name, ex.GetType().Name, ex.Message);
            return PrinterSafetyTelemetryNormalizer.Normalize(
                new PrinterStatusDto(
                    Id: p.Id,
                    IsOnline: false,
                    State: "Offline",
                    Progress: null),
                existing: null,
                DateTime.UtcNow);
        }
    }
#pragma warning restore CS8603

    /// <inheritdoc />
    public async Task<PrinterStatusDto> GetMovementStatusAsync(Printer printer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        PrinterStatusDto status = await _statusClientFactory.GetStatusClient(printer.Backend)
            .GetMovementStatusAsync(printer, ct).ConfigureAwait(false);
        return PrinterSafetyTelemetryNormalizer.Normalize(status, existing: null, DateTime.UtcNow);
    }

    /// <summary>
    /// Retrieves a printer DTO with full details including current real-time status.
    /// </summary>
    /// <param name="id">The printer ID (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Complete printer DTO with status information</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <remarks>
    /// Delegates status retrieval to the appropriate backend status client based on printer backend type.
    /// Uses cached status when available for improved performance.
    /// </remarks>
    public async Task<PrinterDto> GetPrinterDtoAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await _unitOfWork.Printers.FindByIdWithIncludesAsync(id, ct) ?? throw new KeyNotFoundException();

        // Resolve camera URLs from Cameras table
        (string? camStream, string? camSnapshot) = await ResolveCameraUrlsFromTableAsync(id, ct);

        // Delegate to the appropriate backend status client
        // Each status client is responsible for retrieving typed status from its backend
        // and building the complete PrinterDto (including spool info via IManagedSpoolProvider)
        try
        {
            IPrinterStatusClient statusClient = _statusClientFactory.GetStatusClient(p.Backend);
            PrinterDto dto = await statusClient.GetPrinterDtoAsync(p, ct);

            // Override camera URLs from Cameras table when available
            if (!string.IsNullOrEmpty(camStream) || !string.IsNullOrEmpty(camSnapshot))
            {
                dto = dto with
                {
                    CameraStreamUrl = camStream ?? dto.CameraStreamUrl,
                    CameraSnapshotUrl = camSnapshot ?? dto.CameraSnapshotUrl,
                };
            }

            dto = dto with
            {
                RowVersion = p.RowVersion is { Length: > 0 }
                    ? Convert.ToBase64String(p.RowVersion)
                    : null,
                ConfigurationRevision = p.ConfigurationRevision,
                ShowExternalSpool = p.ShowExternalSpool,
                HasCatalogUpdate = PrinterModelTemplateDiff.GetDifferences(p).Count > 0,
                CurrentJobThumbnailUrl = PrinterThumbnailUrl.Create(
                    dto.Id,
                    dto.State,
                    dto.JobName,
                    dto.ThumbnailUrl,
                    dto.ThumbnailCacheIdentity),
            };
            return ApplyCameraContract(dto);
        }
        catch (Exception ex)
        {
            // Log and return an offline/fallback DTO so that write operations (assign/unassign)
            // don't surface transient backend errors as 500 to the client.
            _logger.LogWarning(ex, "Failed to retrieve status for printer {PId}", p.Id);
            PrinterDto offline = CreateOfflinePrinterDto(p, camStream, camSnapshot);
            return PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(p) is { } offlineSpoolId
                ? offline with { SpoolInfo = new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: offlineSpoolId) }
                : offline;
        }
    }

    /// <summary>
    /// Retrieves camera URLs (stream and snapshot) for all printers from the Cameras table.
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Array of DTOs containing printer camera URLs (may be null if no cameras configured)</returns>
    /// <remarks>
    /// Resolves camera URLs from the Cameras table (first enabled camera per printer).
    /// This avoids network calls to each backend and uses the persisted camera data.
    /// </remarks>
    public async Task<PrinterCameraUrlsDto[]> GetCameraUrlsAsync(CancellationToken ct)
    {
        List<Printer> items = await _unitOfWork.Printers.GetAllAsync(ct);
        Dictionary<Guid, (string? StreamUrl, string? SnapshotUrl)> cameraUrls =
            await BatchResolveCameraUrlsAsync(ct).ConfigureAwait(false);

        return items
            .Where(p => p.IsEnabled)
            .Select(p =>
            {
                cameraUrls.TryGetValue(
                    p.Id,
                    out (string? StreamUrl, string? SnapshotUrl) camera);
                return PrinterCameraUrlsDto.FromUrls(
                    p.Id,
                    p.Name,
                    camera.StreamUrl,
                    camera.SnapshotUrl);
            })
            .ToArray();
    }

    /// <summary>
    /// Retrieves printers for bulk export operations.
    /// </summary>
    /// <param name="ids">Optional array of printer IDs to export; if null, exports all printers</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>List of printer entities for export with related data</returns>
    /// <remarks>
    /// Returns printers suitable for CSV or JSON export with all necessary related information.
    /// If ids array is provided, returns only those printers; otherwise returns all printers.
    /// </remarks>
    public async Task<List<Printer>> GetPrintersForExportAsync(Guid[]? ids, CancellationToken ct)
    {
        return await _unitOfWork.Printers.GetPrintersForExportAsync(ids, ct);
    }

    /// <summary>
    /// Checks if a printer with the given name or server URL already exists.
    /// </summary>
    /// <param name="name">The printer name to check</param>
    /// <param name="serverUrl">The server URL to check</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if a printer with the name or URL exists; otherwise false</returns>
    /// <remarks>
    /// Used during printer creation to prevent duplicate printer registrations.
    /// Checks for exact matches on either name or server URL.
    /// </remarks>
    public async Task<bool> ExistsByNameOrServerUrlAsync(string name, string serverUrl, CancellationToken ct)
    {
        return await _unitOfWork.Printers.ExistsByNameOrServerUrlAsync(name, serverUrl, ct);
    }

    /// <summary>
    /// Finds a printer by its ServerUrl.
    /// </summary>
    /// <param name="serverUrl">The server URL to search for</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Printer with matching ServerUrl if found; otherwise null</returns>
    /// <remarks>
    /// Uses efficient direct database query instead of loading all printers.
    /// Useful for discovering existing printers during network scanning.
    /// </remarks>
    public async Task<Printer?> FindByServerUrlAsync(string serverUrl, CancellationToken ct)
    {
        // Use the repository's efficient direct database query instead of loading all printers
        return await _unitOfWork.Printers.FindByServerUrlAsync(serverUrl, ct);
    }

    // #1656 / PR #1660 review round 3 (Bishop, Vasquez): a per-printer mutual-exclusion gate
    // over the *entire* read-modify-write critical section of every code path that writes the
    // authoritative firmware-identity columns on Printer (RefreshDetectedFirmwareIdentityAsync
    // and DetectFirmwareIdentityAsync below). A single explicit reload after the fact (added in
    // review round 2) only fixes the case where the racing writer had *already committed* before
    // this call's own return — it does nothing to order two writers that are both mid-flight at
    // the same time: both can pass the cadence guard, both call SaveChangesAsync successfully,
    // and whichever one's own post-write reload happens to run last "wins" the in-memory/cache
    // view even if the database's actual last-write-wins outcome (governed only by transaction
    // commit order, which is not the same thing) disagrees. Serializing the whole section per
    // printer removes that interleaving entirely: at most one writer for a given printer id can
    // be inside the critical section at a time in this process, so the *next* writer's own
    // Printers.FindByIdAsync call (in its own DbContext scope, so genuinely untracked and
    // guaranteed to hit the database) always observes the fully-committed result of the previous
    // writer before making its own cadence decision — there is no window left for two writers to
    // disagree about which identity is current.
    //
    // This is a single-process (not cluster-wide) guarantee, matching the existing scope of the
    // per-printer coordination tables already used elsewhere in this codebase for the same
    // reason (see PrinterVersionCache.ForceRefreshWindows and
    // PrintJobManagementService.PrinterHistorySyncLocks) — the main API is not currently deployed
    // with multiple concurrently-writing replicas, and a lock scoped to one process is the
    // lightest fix that fully closes the race described by Bishop/Vasquez for that deployment
    // shape.
    //
    // #1656 / PR #1660 review round 5 (Vasquez, blocking): the set of distinct printer ids was
    // *intended* to be bounded by real, already-registered printers, but that invariant was never
    // actually enforced — both writers below allocated (via GetOrAdd) a permanent dictionary entry
    // for whatever id was passed in *before* confirming the printer exists. DetectFirmwareIdentityAsync
    // is reachable from POST /printers/{id}/firmware/detect with the raw, caller-supplied route id,
    // so any authenticated caller holding Calibration.Update could grow this table without bound by
    // repeatedly requesting detection for nonexistent GUIDs — an unbounded process-memory sink,
    // which is exactly the class of problem this single-process lock was supposed to avoid
    // introducing. The fix restores the intended invariant explicitly: callers must confirm the
    // printer id is real (via the repository's existence check, which does not track/load the full
    // entity) before a lock entry for it is ever allocated. This does not reopen the round-3 race
    // for a *real* id — the entire read-modify-write critical section for a confirmed-existing
    // printer is still fully serialized behind the same per-printer semaphore as before; only the
    // point at which a nonexistent id gets discarded moves earlier, before any table growth.
    //
    // #1656 / PR #1660 review round 6 (Vasquez, blocking): the round-5 fix above only closes the
    // window *before* lock acquisition — a printer can still be deleted by a different
    // scope/request between that pre-lock check and this call actually acquiring the semaphore
    // (or even while waiting on it), and the deleted id's semaphore would then be retained in this
    // dictionary forever, since nothing ever removes an entry once allocated. Worse, the two
    // writers below used to re-confirm existence *after* acquiring the lock purely by checking
    // whether FindByIdAsync (backed by DbSet.FindAsync) returned null — but FindAsync returns an
    // already-tracked instance straight from this scope's change-tracker identity map without ever
    // re-querying the database (see the concurrency remarks on
    // RefreshDetectedFirmwareIdentityAsync). If this scope already tracked the printer earlier
    // (e.g. PrinterVersionCache.GetAsync's own FindByIdAsync call that produced printerId before
    // ever calling in here), that stale identity-map hit would look non-null even though the row
    // was deleted moments before — silently proceeding to write a now-nonexistent row and leaving
    // the lock-table entry allocated forever. Both writers now re-check existence immediately after
    // acquiring the lock via ExistsAsync (Printers.AnyAsync — a fresh SQL query that always hits
    // the database regardless of tracking state, so it cannot be fooled by the identity map), and
    // evict the lock-table entry for that id the moment it is found gone, so a deleted printer's
    // semaphore is not retained indefinitely.
    //
    // #1656 / PR #1660 review round 7 (Bishop + Vasquez, blocking): round 6 was still just
    // another check-then-act layer — a delete landing after the post-lock existence check but
    // before/during the write itself was not caught by anything, and eviction only ever fired
    // when a refresh/detect call *itself* discovered the printer gone mid-flight, so a printer
    // deleted at any other time (no in-flight refresh/detect racing it) leaked its entry forever.
    // Both gaps are now closed structurally rather than narrowed further: the write
    // (SaveChangesAsync) itself is the atomic existence check (see
    // WasFirmwareIdentityPrinterDeletedAsync — a delete racing the write surfaces as
    // DbUpdateConcurrencyException, since EF's generated UPDATE is scoped by primary key and EF
    // always verifies affected-row counts even without an explicit concurrency token), and
    // RemoveAsync(Printer, CancellationToken) unconditionally evicts this table's entry for a
    // printer the moment its row is actually, durably deleted, regardless of what else is or
    // isn't racing it at the time.
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> FirmwareIdentityWriteLocks = new();

    private static SemaphoreSlim GetFirmwareIdentityWriteLock(Guid printerId) =>
        FirmwareIdentityWriteLocks.GetOrAdd(printerId, static _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Test-only seam (gated by <c>InternalsVisibleTo("Farm.Web.Api.Tests")</c>) exposing whether
    /// <see cref="FirmwareIdentityWriteLocks"/> currently retains an entry for
    /// <paramref name="printerId"/>. Used to assert the round-6 eviction fix actually removes a
    /// deleted printer's lock-table entry instead of leaking it — production code never needs to
    /// inspect the table's contents.
    /// </summary>
    internal static bool HasFirmwareIdentityWriteLockForTests(Guid printerId) =>
        FirmwareIdentityWriteLocks.ContainsKey(printerId);

    /// <summary>
    /// Confirms <paramref name="printerId"/> refers to a real, already-registered printer before
    /// any caller acquires a per-printer firmware-identity write lock for it. See the round-5
    /// remarks on <see cref="FirmwareIdentityWriteLocks"/>: without this guard, a caller could grow
    /// that dictionary without bound just by requesting firmware detection for ids that were never
    /// real. <see cref="Farm.Infrastructure.Repositories.Printers.IPrintersRepository.ExistsAsync(Guid, CancellationToken)"/> is a lightweight existence check — it
    /// does not load or track the full entity, so a caller supplying a nonexistent id costs one
    /// cheap query and nothing else.
    /// </summary>
    private async Task<bool> FirmwarePrinterExistsAsync(Guid printerId, CancellationToken ct) =>
        await _unitOfWork.Printers.ExistsAsync(printerId, ct);

    /// <summary>
    /// Removes <paramref name="printerId"/>'s entry from <see cref="FirmwareIdentityWriteLocks"/>,
    /// but only if it still maps to <paramref name="gate"/> — the exact semaphore instance the
    /// caller acquired. See the round-6 remarks on <see cref="FirmwareIdentityWriteLocks"/>: this
    /// is called once a caller holding the lock has confirmed (via a genuine, untracked database
    /// query) that the printer no longer exists, so its lock-table entry does not sit there
    /// forever. Matching on the exact instance (rather than just the key) avoids evicting a
    /// different semaphore that a racing caller may have already installed for the same id in the
    /// (practically unreachable, since printer ids are never reused) event of a concurrent
    /// replacement. The removed semaphore is never disposed here: another caller may already be
    /// waiting on it via a reference obtained before this removal, and simply dropping it from the
    /// dictionary is sufficient to stop it from being handed out to *new* callers.
    /// </summary>
    private static void EvictFirmwareIdentityWriteLock(Guid printerId, SemaphoreSlim gate) =>
        FirmwareIdentityWriteLocks.TryRemove(new KeyValuePair<Guid, SemaphoreSlim>(printerId, gate));

    /// <summary>
    /// #1656 / PR #1660 review round 7 (Bishop, Vasquez, blocking): every existence check added
    /// in rounds 5 and 6 is still a check-then-act pair with an inherent gap between "confirmed
    /// exists" and "wrote" -- a delete landing in that remaining gap (including during the
    /// <c>SaveChangesAsync</c> call itself) could not be caught by any of them, and adding yet
    /// another pre-write check would only narrow the window again rather than close it.
    /// <para>
    /// <see cref="Printer"/> has no application-level concurrency token configured (see
    /// <c>PrinterConfiguration</c>), but EF Core's generated <c>UPDATE</c> statement is still
    /// scoped by the primary key (<c>WHERE Id = @id</c>), and EF Core always checks the number of
    /// rows a data-modification command actually affected against how many it expected. If the
    /// row was deleted by any other request at any point up to and including this exact
    /// <c>SaveChangesAsync</c> call -- regardless of how the caller's own tracked
    /// <see cref="Printer"/> instance got there, and regardless of how many prior
    /// existence-check layers ran -- the <c>UPDATE</c> affects zero rows, and EF Core surfaces
    /// that as <see cref="DbUpdateConcurrencyException"/> here. This makes the write itself the
    /// single atomic boundary for "does this printer still exist": there is no longer a
    /// meaningful gap to close, because nothing this method does between loading the entity and
    /// calling <c>SaveChangesAsync</c> can make that exception any less reliable a signal.
    /// </para>
    /// <para>
    /// This helper inspects a caught <see cref="DbUpdateConcurrencyException"/> and confirms the
    /// row is genuinely gone (as opposed to some other concurrency conflict) via
    /// <see cref="Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry.GetDatabaseValuesAsync(CancellationToken)"/>
    /// returning <see langword="null"/> -- the same idiom <see cref="SaveChangesWithRetryAsync"/>
    /// already uses to distinguish "row deleted" from "row updated concurrently". Since neither
    /// <see cref="RefreshDetectedFirmwareIdentityAsync"/> nor <see cref="DetectFirmwareIdentityAsync"/>
    /// modifies any other tracked entity, a non-null result here would indicate an unexpected
    /// concurrency conflict on a token this entity does not have configured; callers still treat
    /// that case defensively (reload and rethrow) rather than assuming it can only mean deletion.
    /// </para>
    /// <para>
    /// #1656 / PR #1660 review round 8 (Bishop, blocking): confirming deletion is not enough on
    /// its own -- the caught exception's tracked entity (<paramref name="ex"/>'s
    /// <see cref="DbUpdateException.Entries"/>) remains attached to its
    /// <see cref="Microsoft.EntityFrameworkCore.DbContext"/>'s identity map after this method
    /// returns. <see cref="Farm.Infrastructure.Repositories.Printers.EfPrintersRepository.FindByIdAsync(Guid, CancellationToken)"/> is backed by
    /// <see cref="Microsoft.EntityFrameworkCore.DbSet{TEntity}.FindAsync(object[])"/>, which satisfies a
    /// lookup by key from a same-scope tracked instance without ever re-querying the database.
    /// <see cref="PrinterVersionCache.GetAsync"/> does exactly this kind of same-scope re-read
    /// immediately after <see cref="RefreshDetectedFirmwareIdentityAsync"/> returns, so a deleted
    /// printer's stale tracked entity would otherwise still be handed back to that caller instead
    /// of the caller observing the deletion. Detaching each confirmed-deleted entry here, in the
    /// one place that already proves the row is gone, closes that for every caller uniformly
    /// rather than requiring each call site to remember to do it.
    /// </para>
    /// </summary>
    private static async Task<bool> WasFirmwareIdentityPrinterDeletedAsync(DbUpdateConcurrencyException ex, CancellationToken ct)
    {
        bool anyDeleted = false;
        foreach (Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry in ex.Entries)
        {
            Microsoft.EntityFrameworkCore.ChangeTracking.PropertyValues? databaseValues =
                await entry.GetDatabaseValuesAsync(ct);
            if (databaseValues is null)
            {
                entry.State = EntityState.Detached;
                anyDeleted = true;
            }
        }

        return anyDeleted;
    }

    /// <summary>
    /// Re-validates and refreshes a registered printer's firmware identity from freshly probed
    /// discovery data, subject to the <see cref="_firmwareReprobeIntervalHours"/> cadence guard.
    /// See #1618 / #1613 PR-5.
    /// </summary>
    /// <remarks>
    /// #1656: this is now also reachable from the hot <c>GET /printers/{id}/version</c> read
    /// path (<see cref="PrinterVersionCache"/>), which re-reads the same tracked
    /// <see cref="Printer"/> entity after this call returns to build its response.
    /// <para>
    /// Concurrency (Vasquez, PR #1660 review round 2): <c>Printer</c> has no concurrency
    /// token, and EF Core's <see cref="Microsoft.EntityFrameworkCore.DbSet{TEntity}.FindAsync(object[])"/>
    /// (used by the repository) returns the already-tracked instance for a given key straight
    /// from the change tracker's identity map without ever re-querying the database. That means
    /// a caller's subsequent "re-read" of the same entity in the same scope is a no-op: it can
    /// never observe a competing write committed by a different request/DbContext, even one that
    /// committed a moment after this one.
    /// </para>
    /// <para>
    /// Concurrency, continued (Bishop + Vasquez, PR #1660 review round 3): the round-2 fix
    /// (explicit reload on every return path, see <see cref="ReloadTrackedPrinterBestEffortAsync"/>)
    /// only resolves the case where a competing write had already committed by the time this call
    /// returns — it does not order two writers that are simultaneously mid-flight, since neither
    /// one's reload can observe a save the other hasn't performed yet. This method (and
    /// <see cref="DetectFirmwareIdentityAsync"/>, the other writer of these same columns) now
    /// additionally holds a per-printer <see cref="SemaphoreSlim"/> (<see cref="FirmwareIdentityWriteLocks"/>)
    /// across the *entire* body, not just the save. That guarantees at most one in-flight writer
    /// per printer at a time in this process: the next writer's own load of the printer always
    /// happens after the previous writer fully released the lock (having already committed and
    /// reloaded), so it is guaranteed to observe a fully up-to-date row before making its own
    /// cadence decision. This closes the two-concurrent-successful-writers race the earlier fix
    /// left open.
    /// </para>
    /// <para>
    /// To close the same-scope staleness window described above, every return path below still
    /// performs an explicit
    /// <see cref="Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry.ReloadAsync"/> —a real
    /// database round-trip that overwrites the tracked entity's current property values in
    /// place— immediately before returning, whether this call declined to reprobe (cadence guard
    /// not due) or completed its own write. The tracked <see cref="Printer"/> instance a caller
    /// already holds a reference to (via the identity map) is therefore refreshed in place to
    /// reflect whatever is actually persisted at that moment, not merely what this call itself
    /// last wrote.
    /// </para>
    /// <para>
    /// Concurrency, continued (Vasquez, PR #1660 review round 6): the round-5 pre-lock existence
    /// check only closes the window *before* this call acquires the lock — a printer can still be
    /// deleted, by a different scope/request, between that check and the point the lock is
    /// actually acquired (or while this call is waiting on it). Once the lock is held, this method
    /// re-confirms existence with <see cref="FirmwarePrinterExistsAsync"/> again (a fresh
    /// <c>Printers.AnyAsync</c> query that always hits the database, never the identity map) rather
    /// than relying solely on the immediately-following <c>FindByIdAsync</c> null-check: that call
    /// is backed by <see cref="Microsoft.EntityFrameworkCore.DbSet{TEntity}.FindAsync(object[])"/>, which
    /// would silently return the already-tracked instance from this scope's identity map — without
    /// re-querying the database at all — if the printer was already tracked earlier in this same
    /// scope (as it typically is here: see <see cref="PrinterVersionCache"/>'s own
    /// <c>FindByIdAsync</c> call before it ever reaches this method), masking a concurrent delete
    /// entirely. If the post-lock existence check finds the printer gone, the lock-table entry for
    /// it is evicted (<see cref="EvictFirmwareIdentityWriteLock"/>) so a deleted printer's
    /// semaphore is not retained in <see cref="FirmwareIdentityWriteLocks"/> forever.
    /// </para>
    /// <para>
    /// If <c>SaveChangesAsync</c> throws, the in-memory property mutations above have already
    /// been applied to that shared tracked entity even though nothing was persisted — reporting
    /// them to a caller would be exactly the same split-brain. On failure the original field
    /// values are restored on the tracked entity first (so a caller sees pre-mutation state even
    /// if the subsequent best-effort reload from the database also fails, e.g. because the DB is
    /// unreachable), then a reload is attempted to fully resync with whatever is actually
    /// persisted, before propagating the exception.
    /// </para>
    /// <para>
    /// Concurrency, continued (Bishop + Vasquez, PR #1660 review round 7): rounds 5 and 6 kept
    /// adding pre-write existence checks, but each one is itself a check-then-act pair with its
    /// own gap between "confirmed exists" and "wrote" — a delete landing in whatever gap remains
    /// (including during the <c>SaveChangesAsync</c> call itself) could not be caught by any of
    /// them, and the lock-table entry for a printer deleted at any point <em>other than</em>
    /// inside an in-flight call to this method or <see cref="DetectFirmwareIdentityAsync"/> was
    /// never reclaimed at all. This closes both gaps structurally instead of narrowing them
    /// further:
    /// <list type="bullet">
    /// <item>The <c>SaveChangesAsync</c> call itself is now the single atomic existence check —
    /// see <see cref="WasFirmwareIdentityPrinterDeletedAsync"/>. A delete at any point up to and
    /// including the write is caught here via <see cref="DbUpdateConcurrencyException"/>, so no
    /// further pre-write check is load-bearing for correctness (the pre-lock and post-lock
    /// <see cref="FirmwarePrinterExistsAsync"/> checks above remain purely as fast-path
    /// optimizations that avoid a wasted probe/mutation for an id that is already known-gone).
    /// </item>
    /// <item>Lock-table eviction is now also tied to the printer's actual delete lifecycle: see
    /// <see cref="RemoveAsync(Printer, CancellationToken)"/>, which unconditionally reclaims the
    /// <see cref="FirmwareIdentityWriteLocks"/> entry for a printer the moment its row is
    /// actually, durably deleted — regardless of whether any refresh/detect call ever raced it.
    /// </item>
    /// </list>
    /// </para>
    /// </remarks>
    public async Task<bool> RefreshDetectedFirmwareIdentityAsync(Guid printerId, DiscoveredPrinterDto discovered, CancellationToken ct)
    {
        if (discovered is null || discovered.FirmwareFamily is null)
        {
            return false;
        }

        // #1656 / PR #1660 review round 5 (Vasquez): confirm the printer is real before ever
        // allocating a lock-table entry for it. See the round-5 remarks on
        // FirmwareIdentityWriteLocks above.
        if (!await FirmwarePrinterExistsAsync(printerId, ct))
        {
            return false;
        }

        SemaphoreSlim gate = GetFirmwareIdentityWriteLock(printerId);
        await gate.WaitAsync(ct);
        try
        {
            // #1656 / PR #1660 review round 6 (Vasquez): re-confirm existence with a genuine,
            // untracked database query now that the lock is held — see the round-6 remarks on
            // FirmwareIdentityWriteLocks. FindByIdAsync's own null-check below is not sufficient
            // on its own: it is backed by DbSet.FindAsync, which can return an already-tracked
            // instance from this scope's identity map without ever re-querying the database if
            // this scope loaded the printer earlier (e.g. PrinterVersionCache.GetAsync's own
            // FindByIdAsync call before it ever reaches here), silently masking a delete that
            // happened between the pre-lock existence check above and this point.
            if (!await FirmwarePrinterExistsAsync(printerId, ct))
            {
                EvictFirmwareIdentityWriteLock(printerId, gate);
                return false;
            }

            Printer? printer = await _unitOfWork.Printers.FindByIdAsync(printerId, ct);
            if (printer is null)
            {
                EvictFirmwareIdentityWriteLock(printerId, gate);
                return false;
            }

            DateTime nowUtc = DateTime.UtcNow;
            if (!IsFirmwareReprobeDue(printer, nowUtc))
            {
                // #1656: a concurrent request/scope may already have written a newer firmware
                // identity for this printer between when it was first loaded in this scope and
                // this cadence check (e.g. this scope's own object was loaded before the previous
                // writer released the lock above). Reload before returning so this shared tracked
                // entity reflects that newer row rather than whatever (possibly stale) values it
                // was loaded with.
                await ReloadTrackedPrinterBestEffortAsync(printer, ct);
                return false;
            }

            PrinterFirmwareFamily originalFirmwareFamily = printer.FirmwareFamily;
            PrinterGcodeDialect originalGcodeDialect = printer.GcodeDialect;
            FirmwareDetectionSource originalFirmwareDetectionSource = printer.FirmwareDetectionSource;
            string? originalFirmwareVersion = printer.FirmwareVersion;
            string? originalFirmwareDetectionVersion = printer.FirmwareDetectionVersion;
            decimal? originalFirmwareDetectionConfidence = printer.FirmwareDetectionConfidence;
            DateTime? originalFirmwareDetectedAtUtc = printer.FirmwareDetectedAtUtc;

            void RestoreOriginalFirmwareValues()
            {
                // Restore the pre-mutation values on the tracked entity first: this guarantees no
                // caller can observe unsaved mutations even if a subsequent best-effort reload
                // also fails (e.g. the database is unreachable, which is exactly the scenario
                // SaveChangesAsync just hit).
                printer.FirmwareFamily = originalFirmwareFamily;
                printer.GcodeDialect = originalGcodeDialect;
                printer.FirmwareDetectionSource = originalFirmwareDetectionSource;
                printer.FirmwareVersion = originalFirmwareVersion;
                printer.FirmwareDetectionVersion = originalFirmwareDetectionVersion;
                printer.FirmwareDetectionConfidence = originalFirmwareDetectionConfidence;
                printer.FirmwareDetectedAtUtc = originalFirmwareDetectedAtUtc;
            }

            printer.FirmwareFamily = discovered.FirmwareFamily.Value;
            printer.GcodeDialect = discovered.GcodeDialect ?? printer.GcodeDialect;
            printer.FirmwareDetectionSource = discovered.FirmwareDetectionSource ?? FirmwareDetectionSource.Printer;
            printer.FirmwareVersion = discovered.FirmwareVersion ?? printer.FirmwareVersion;
            printer.FirmwareDetectionVersion = discovered.FirmwareDetectionVersion ?? printer.FirmwareDetectionVersion;
            printer.FirmwareDetectionConfidence = discovered.FirmwareDetectionConfidence ?? printer.FirmwareDetectionConfidence;
            printer.FirmwareDetectedAtUtc = discovered.FirmwareDetectedAtUtc ?? nowUtc;

            try
            {
                await _unitOfWork.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException ex) when (!ct.IsCancellationRequested)
            {
                RestoreOriginalFirmwareValues();

                // #1656 / PR #1660 review round 7 (Bishop + Vasquez, blocking): the write itself
                // is the atomic boundary now — see the round-7 remarks on
                // WasFirmwareIdentityPrinterDeletedAsync. If this exception fired because the
                // row is genuinely gone, that closes the remaining gap Bishop identified (no
                // pre-write check, however late, can substitute for this): treat it exactly like
                // any other "printer not found" outcome, evict the lock-table entry, and return
                // without rethrowing.
                //
                // #1656 / PR #1660 review round 8 (Bishop, blocking): confirming deletion alone
                // was not enough — WasFirmwareIdentityPrinterDeletedAsync now also detaches the
                // tracked entity on a confirmed delete, so this method's own `printer` local (the
                // same instance, since EF's identity map only ever tracks one instance per key)
                // is no longer attached to this DbContext. That closes the exact bug Bishop
                // found: PrinterVersionCache.GetAsync's post-refresh FindByIdAsync re-read in
                // this same scope can no longer be satisfied from the identity map with this
                // stale, since-deleted instance — it now genuinely re-queries the database and
                // correctly observes the deletion (returning null).
                if (await WasFirmwareIdentityPrinterDeletedAsync(ex, CancellationToken.None))
                {
                    EvictFirmwareIdentityWriteLock(printerId, gate);
                    return false;
                }

                // Printer has no configured concurrency token today, so reaching here would mean
                // some other, currently-unforeseen conflict — handled defensively rather than
                // assumed impossible: resync the tracked entity and propagate.
                try
                {
                    await _db.Entry(printer).ReloadAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // Best-effort only — see the general-failure remarks below.
                }

                throw;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                RestoreOriginalFirmwareValues();

                try
                {
                    await _db.Entry(printer).ReloadAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // Best-effort only: the manual restore above already guarantees the tracked
                    // entity's firmware fields reflect the pre-mutation (last known persisted)
                    // state, so a failed reload here does not reintroduce the split-brain risk.
                }

                throw;
            }

            // #1656: our own SaveChangesAsync just succeeded. With the per-printer lock held
            // across this entire method, no other writer of these columns can be concurrently
            // mid-flight, so this reload is now purely a same-scope staleness fix (see the
            // "declined" branch above) rather than a race-closing mechanism — the race itself is
            // closed by the lock. Reload anyway so the tracked entity reflects the row exactly as
            // persisted (e.g. any database-computed/normalized values), not merely the in-memory
            // values this call assigned.
            await ReloadTrackedPrinterBestEffortAsync(printer, ct);

            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Best-effort <see cref="Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry.ReloadAsync"/>
    /// of a tracked <see cref="Printer"/> so it reflects the current database row in place. See
    /// the concurrency remarks on <see cref="RefreshDetectedFirmwareIdentityAsync"/>. Swallows
    /// failures deliberately: a failed reload here never leaves the tracked entity worse off than
    /// it already was (callers already hold whatever values it had before this call), so it must
    /// not turn an otherwise-successful read/write path into a hard failure. A failure here is
    /// logged (Vasquez, PR #1660 review round 3: silently swallowing it made a stale reload
    /// indistinguishable from a fresh one) so it remains diagnosable — it does not, by itself,
    /// mean stale data is being served, since the per-printer write lock already guarantees no
    /// other writer of these columns can be concurrently mid-flight while this call holds it.
    /// </summary>
    private async Task ReloadTrackedPrinterBestEffortAsync(Printer printer, CancellationToken ct)
    {
        try
        {
            await _db.Entry(printer).ReloadAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Best-effort only — see summary above. Logged, not swallowed silently, so a
            // persistently failing reload (e.g. sustained DB connectivity issues) is observable.
            const string reloadFailedMessage =
                "Best-effort reload of Printer {PrinterId} after a firmware-identity refresh failed; " +
                "the tracked entity may not reflect the current database row until the next successful read.";

            _logger.LogWarning(ex, reloadFailedMessage, printer.Id);
        }
    }

    /// <inheritdoc />
    public bool IsFirmwareReprobeDue(Printer printer, DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(printer);

        DateTime now = nowUtc ?? DateTime.UtcNow;
        return !printer.FirmwareDetectedAtUtc.HasValue ||
            now - printer.FirmwareDetectedAtUtc.Value >= TimeSpan.FromHours(_firmwareReprobeIntervalHours);
    }

    /// <summary>
    /// Probes a registered printer's Moonraker endpoint on demand and persists the firmware
    /// identity, bypassing the discovery-scan dependency and cadence guard that
    /// <see cref="RefreshDetectedFirmwareIdentityAsync"/> is subject to. See #1618 / #1613 §4.5.1.
    /// </summary>
    /// <remarks>
    /// #1656 / PR #1660 review round 3 (Bishop, Vasquez): holds the same per-printer
    /// <see cref="FirmwareIdentityWriteLocks"/> gate as <see cref="RefreshDetectedFirmwareIdentityAsync"/>
    /// across its entire body, since both methods write the same authoritative firmware-identity
    /// columns on <see cref="Printer"/>. Without a shared gate, this on-demand path and the
    /// cadence-gated automatic path could still race each other even though each is individually
    /// serialized against concurrent calls to itself.
    /// <para>
    /// #1656 / PR #1660 review round 5 (Vasquez, blocking): this method is reachable from
    /// <c>POST /printers/{id}/firmware/detect</c> with the caller-supplied route id verbatim, so it
    /// must confirm the printer actually exists *before* ever allocating a
    /// <see cref="FirmwareIdentityWriteLocks"/> entry for it — otherwise any authenticated caller
    /// with <c>Calibration.Update</c> could grow that table without bound simply by requesting
    /// detection for ids that were never real. See the round-5 remarks on
    /// <see cref="FirmwareIdentityWriteLocks"/>.
    /// </para>
    /// <para>
    /// #1656 / PR #1660 review round 6 (Vasquez, blocking): the pre-lock existence check above
    /// only closes the window before this call acquires the lock. Once it is held, this method
    /// re-confirms existence a second time with a fresh, untracked <c>Printers.AnyAsync</c> query
    /// rather than trusting the following <c>FindByIdAsync</c> call's null-check alone — that call
    /// can return an already-tracked (and therefore possibly stale-but-non-null) instance straight
    /// from this scope's identity map without ever re-querying the database, masking a concurrent
    /// delete. If the printer is found gone at that point, its lock-table entry is evicted so it is
    /// not retained forever. See the matching round-6 remarks on
    /// <see cref="RefreshDetectedFirmwareIdentityAsync"/> and <see cref="FirmwareIdentityWriteLocks"/>.
    /// </para>
    /// <para>
    /// #1656 / PR #1660 review round 7 (Bishop + Vasquez, blocking): see the full round-7 remarks
    /// on <see cref="RefreshDetectedFirmwareIdentityAsync"/> — the same structural fix applies
    /// here. The <c>SaveChangesAsync</c> call is now the single atomic existence check (a delete
    /// racing the write itself surfaces as <see cref="DbUpdateConcurrencyException"/>, see
    /// <see cref="WasFirmwareIdentityPrinterDeletedAsync"/>), and lock-table eviction for a
    /// printer deleted at any other time is handled unconditionally by
    /// <see cref="RemoveAsync(Printer, CancellationToken)"/> rather than only from inside this
    /// method's own in-call race window.
    /// </para>
    /// </remarks>
    public async Task<FirmwareDetectionResult> DetectFirmwareIdentityAsync(Guid printerId, CancellationToken ct)
    {
        if (!await FirmwarePrinterExistsAsync(printerId, ct))
        {
            return FirmwareDetectionResult.Failed(FirmwareDetectionFailure.PrinterNotFound);
        }

        SemaphoreSlim gate = GetFirmwareIdentityWriteLock(printerId);
        await gate.WaitAsync(ct);
        try
        {
            // #1656 / PR #1660 review round 6 (Vasquez): see the matching remarks in
            // RefreshDetectedFirmwareIdentityAsync — re-confirm existence with a genuine,
            // untracked database query now that the lock is held, rather than trusting
            // FindByIdAsync's null-check alone, which can be fooled by this scope's own identity
            // map if the printer was already tracked here before this call.
            if (!await FirmwarePrinterExistsAsync(printerId, ct))
            {
                EvictFirmwareIdentityWriteLock(printerId, gate);
                return FirmwareDetectionResult.Failed(FirmwareDetectionFailure.PrinterNotFound);
            }

            Printer? printer = await _unitOfWork.Printers.FindByIdAsync(printerId, ct);
            if (printer is null)
            {
                EvictFirmwareIdentityWriteLock(printerId, gate);
                return FirmwareDetectionResult.Failed(FirmwareDetectionFailure.PrinterNotFound);
            }

            if ((PrinterBackend)printer.Backend != PrinterBackend.Moonraker)
            {
                return FirmwareDetectionResult.Failed(FirmwareDetectionFailure.BackendNotSupported);
            }

            if (!Uri.TryCreate(printer.ServerUrl, UriKind.Absolute, out Uri? serverUri))
            {
                return FirmwareDetectionResult.Failed(FirmwareDetectionFailure.ServerUrlInvalid);
            }

            using HttpClient client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(5);

            MoonrakerEndpointResolution? resolution = await MoonrakerOnboardingResolver.ResolveAsync(
                client,
                serverUri,
                printer.BackendPort,
                ct);

            if (resolution is null)
            {
                return FirmwareDetectionResult.Failed(FirmwareDetectionFailure.ProbeFailed);
            }

            DateTime nowUtc = DateTime.UtcNow;
            decimal confidence = MoonrakerOnboardingResolver.MapConfidenceScore(resolution.ConfidenceScore);
            string? version = MoonrakerOnboardingResolver.ExtractSoftwareVersion(resolution.ResponseContent);

            PrinterFirmwareFamily originalFirmwareFamily = printer.FirmwareFamily;
            PrinterGcodeDialect originalGcodeDialect = printer.GcodeDialect;
            FirmwareDetectionSource originalFirmwareDetectionSource = printer.FirmwareDetectionSource;
            string? originalFirmwareVersion = printer.FirmwareVersion;
            string? originalFirmwareDetectionVersion = printer.FirmwareDetectionVersion;
            decimal? originalFirmwareDetectionConfidence = printer.FirmwareDetectionConfidence;
            DateTime? originalFirmwareDetectedAtUtc = printer.FirmwareDetectedAtUtc;

            void RestoreOriginalFirmwareValues()
            {
                // See the matching remarks on RefreshDetectedFirmwareIdentityAsync: restore the
                // pre-mutation values on the tracked entity first, so no caller can observe
                // unsaved mutations even if a subsequent best-effort reload also fails.
                printer.FirmwareFamily = originalFirmwareFamily;
                printer.GcodeDialect = originalGcodeDialect;
                printer.FirmwareDetectionSource = originalFirmwareDetectionSource;
                printer.FirmwareVersion = originalFirmwareVersion;
                printer.FirmwareDetectionVersion = originalFirmwareDetectionVersion;
                printer.FirmwareDetectionConfidence = originalFirmwareDetectionConfidence;
                printer.FirmwareDetectedAtUtc = originalFirmwareDetectedAtUtc;
            }

            printer.FirmwareFamily = PrinterFirmwareFamily.Klipper;
            printer.GcodeDialect = PrinterGcodeDialect.Klipper;
            printer.FirmwareDetectionSource = FirmwareDetectionSource.Printer;
            printer.FirmwareDetectionConfidence = confidence;
            printer.FirmwareDetectionVersion = MoonrakerOnboardingResolver.FirmwareProbeVersion;
            printer.FirmwareDetectedAtUtc = nowUtc;

            // A probe that cannot read software_version must not erase a version recorded earlier.
            printer.FirmwareVersion = version ?? printer.FirmwareVersion;

            // FirmwareIdentityVerified is intentionally left alone: detection populates facts, a
            // human attests them (#1613 AC #3).
            try
            {
                await _unitOfWork.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException ex) when (!ct.IsCancellationRequested)
            {
                RestoreOriginalFirmwareValues();

                // #1656 / PR #1660 review round 7 (Bishop + Vasquez, blocking): see the matching
                // remarks on RefreshDetectedFirmwareIdentityAsync and
                // WasFirmwareIdentityPrinterDeletedAsync — the write itself is now the atomic
                // existence check that closes the remaining gap after any number of pre-write
                // checks.
                //
                // #1656 / PR #1660 review round 8 (Bishop, blocking): WasFirmwareIdentityPrinterDeletedAsync
                // also detaches the tracked entity on a confirmed delete now, so this method's own
                // `printer` local is no longer attached once we reach here — closing the same
                // stale-identity-map-reread bug Bishop found via PrinterVersionCache's
                // post-refresh re-read (see the matching remarks in RefreshDetectedFirmwareIdentityAsync).
                if (await WasFirmwareIdentityPrinterDeletedAsync(ex, CancellationToken.None))
                {
                    EvictFirmwareIdentityWriteLock(printerId, gate);
                    return FirmwareDetectionResult.Failed(FirmwareDetectionFailure.PrinterNotFound);
                }

                try
                {
                    await _db.Entry(printer).ReloadAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // Best-effort only — see the general-failure remarks below.
                }

                throw;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                RestoreOriginalFirmwareValues();

                try
                {
                    await _db.Entry(printer).ReloadAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // Best-effort only: the manual restore above already guarantees the tracked
                    // entity's firmware fields reflect the pre-mutation (last known persisted)
                    // state, so a failed reload here does not reintroduce the split-brain risk.
                }

                throw;
            }

            return new FirmwareDetectionResult(
                Succeeded: true,
                Failure: FirmwareDetectionFailure.None,
                Family: printer.FirmwareFamily,
                Version: printer.FirmwareVersion,
                DetectionConfidence: confidence,
                DetectedAtUtc: nowUtc,
                IdentityVerified: printer.FirmwareIdentityVerified);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Retrieves all printers with their current status as fast DTOs (minimal payload).
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Array of fast DTOs containing printer info and current real-time status</returns>
    /// <remarks>
    /// Fast DTOs provide essential printer information and real-time status with minimal payload size.
    /// Used for dashboard and list views where full detail is not needed.
    /// Includes fallback to offline status if status retrieval fails for a printer.
    /// Camera URLs are retrieved from database (discovered at registration with frontend port).
    /// </remarks>
    public async Task<PrinterFastDto[]> GetAllFastDtosAsync(CancellationToken ct)
    {
        List<Printer> items = await _unitOfWork.Printers.GetAllWithIncludesAsync(ct);
        Dictionary<Guid, (string? StreamUrl, string? SnapshotUrl)> cameraUrls = await BatchResolveCameraUrlsAsync(ct);
        List<PrinterFastDto> dtos = [];

        foreach (Printer p in items)
        {
            cameraUrls.TryGetValue(p.Id, out (string? StreamUrl, string? SnapshotUrl) cam);

            try
            {
                // Get real-time status for each printer
                PrinterStatusDto status = await GetStatusDtoAsync(p.Id, ct);
                dtos.Add(new PrinterFastDto(
                    Id: p.Id,
                    Name: p.Name,
                    BackendUrl: p.BackendUrl,
                    FrontendUrl: PrinterClientUrl.Create(p.FrontendUrl),
                    Notes: p.Notes,
                    IsOnline: status.IsOnline,
                    State: status.State,
                    ManufacturerName: p.Manufacturer?.Name,
                    ModelName: p.Model?.Name,
                    Backend: MapBackendEnum(p.Backend),
                    ApiKey: p.ApiKey,
                    OriginalServerUrl: p.OriginalServerUrl,

                    BackendPort: p.BackendPort,
                    FrontendPort: p.FrontendPort,
                    InMaintenance: p.InMaintenance,
                    IsEnabled: p.IsEnabled,

                    CameraStreamUrl: cam.StreamUrl,
                    CameraSnapshotUrl: cam.SnapshotUrl,
                    CurrentLayer: status.CurrentLayer,
                    TotalLayers: status.TotalLayers,
                    FanSpeedPercent: status.FanSpeedPercent,
                    LiveZOffsetMm: status.LiveZOffsetMm,
                    SpeedFactorPercent: status.SpeedFactorPercent,
                    FlowFactorPercent: status.FlowFactorPercent));
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to get status for printer {PId}: {Message}. Using offline status.", p.Id, ex.Message);

                // Fallback to offline status if retrieval fails
                dtos.Add(new PrinterFastDto(
                    Id: p.Id,
                    Name: p.Name,
                    BackendUrl: p.BackendUrl,
                    FrontendUrl: PrinterClientUrl.Create(p.FrontendUrl),
                    Notes: p.Notes,
                    IsOnline: false,
                    State: null,
                    ManufacturerName: p.Manufacturer?.Name,
                    ModelName: p.Model?.Name,
                    Backend: MapBackendEnum(p.Backend),
                    ApiKey: p.ApiKey,
                    OriginalServerUrl: p.OriginalServerUrl,

                    BackendPort: p.BackendPort,
                    FrontendPort: p.FrontendPort,
                    InMaintenance: p.InMaintenance,
                    IsEnabled: p.IsEnabled,

                    CameraStreamUrl: cam.StreamUrl,
                    CameraSnapshotUrl: cam.SnapshotUrl));
            }
        }

        return dtos.ToArray();
    }

    /// <summary>
    /// Retrieves a minimal projected printer summary for dashboard consumers.
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Array of summaries with status from the shared cache.</returns>
    public async Task<PrinterSummaryDto[]> GetAllSummaryDtosAsync(CancellationToken ct)
    {
        List<Printer> printers = await _db.Printers
            .AsNoTracking()
            .Include(p => p.Model).ThenInclude(m => m!.SupportedFilamentTypes)
            .Include(p => p.Model).ThenInclude(m => m!.Toolheads).ThenInclude(t => t.NozzleModel)
            .Include(p => p.Toolheads)
            .Include(p => p.ServiceState)
            .AsSplitQuery()
            .ToListAsync(ct);

        IReadOnlyDictionary<Guid, PrinterStatusDto> cachedStatuses = _statusCache.GetAllStatuses();
        return printers
            .Select(printer =>
            {
                cachedStatuses.TryGetValue(printer.Id, out PrinterStatusDto? status);
                return new PrinterSummaryDto(
                    printer.Id,
                    printer.Name,
                    status?.IsOnline ?? false,
                    status?.State,
                    printer.InMaintenance,
                    printer.IsEnabled,
                    PrinterModelTemplateDiff.GetDifferences(printer).Count > 0,
                    printer.Model?.UpdatedAt);
            })
            .ToArray();
    }

    /// <summary>
    /// Retrieves all printers with complete status and hardware information (full detail DTOs).
    /// </summary>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Array of complete DTOs with all printer and status information</returns>
    /// <remarks>
    /// Returns comprehensive printer details including real-time status, hardware specs,
    /// build volume, capabilities, and live temperature/position data.
    /// Uses cached status from SignalR updates for performance when available.
    /// Falls back to placeholder "Loading" status if not cached yet.
    /// Camera URLs prioritize database values (with correct frontend port) over status values.
    /// Includes fallback to offline status if DTO building fails for a printer.
    /// Used for detailed printer views and full-featured dashboards.
    /// </remarks>
    public async Task<CompletePrinterDto[]> GetAllCompleteDtosAsync(CancellationToken ct)
    {
        List<Printer> items = await _unitOfWork.Printers.GetAllWithIncludesAsync(ct);
        Dictionary<Guid, (string? StreamUrl, string? SnapshotUrl)> cameraUrls = await BatchResolveCameraUrlsAsync(ct);
        List<CompletePrinterDto> dtos = [];
        IReadOnlyDictionary<Guid, PrinterStatusDto> cachedStatuses = _statusCache.GetAllStatuses();

        // #2338: resolve every distinct spool ID this call's DB fallback will need up front,
        // with bounded concurrency through the shared status cache, instead of letting each
        // printer in the loop below make its own uncached, sequential Spoolman call.
        IReadOnlyDictionary<int, SpoolmanSpoolDto?> prefetchedSpools =
            await PrefetchFallbackSpoolsAsync(items, cachedStatuses, ct).ConfigureAwait(false);

        foreach (Printer p in items)
        {
            cameraUrls.TryGetValue(p.Id, out (string? StreamUrl, string? SnapshotUrl) cam);

            try
            {
                // Try to get cached status first (from SignalR updates)
                // If not cached, create an offline placeholder
                PrinterStatusDto status = cachedStatuses.TryGetValue(p.Id, out PrinterStatusDto? cachedStatus)
                    ? cachedStatus
                    : new PrinterStatusDto(
                        Id: p.Id,
                        IsOnline: false,
                        State: "Loading",
                        Progress: null,
                        JobName: null,
                        ThumbnailUrl: null,
                        CameraStreamUrl: null,
                        CameraSnapshotUrl: null,
                        SpoolInfo: null);

                // Use camera URLs from Cameras table, fall back to status camera URLs
                string? cameraStreamUrl = !string.IsNullOrEmpty(cam.StreamUrl)
                    ? cam.StreamUrl
                    : status.CameraStreamUrl;

                // A backend status reporting "no active spool" (e.g. Moonraker without a Spoolman
                // spool) must not mask the managed toolhead spool (HICKS-3948-03).
                PrinterSpoolInfoDto? spoolInfo = status.SpoolInfo is { HasActiveSpool: true } backendSpool
                    ? backendSpool
                    : await BuildSpoolInfoFromCacheAsync(p, prefetchedSpools, ct).ConfigureAwait(false) ?? status.SpoolInfo;

                // Static configuration from database
                dtos.Add(new CompletePrinterDto(
                    Id: p.Id,
                    Name: p.Name,
                    Notes: p.Notes,
                    ManufacturerId: p.ManufacturerId,
                    ManufacturerName: p.Manufacturer?.Name,
                    ModelId: p.ModelId,
                    ModelName: p.Model?.Name,
                    MotionType: p.Model?.MotionType.HasValue == true ? (MotionType)p.Model.MotionType.Value : null,
                    Backend: MapBackendEnum(p.Backend),
                    ApiKey: p.ApiKey,
                    OriginalServerUrl: p.OriginalServerUrl,

                    BackendPort: p.BackendPort,
                    FrontendPort: p.FrontendPort,
                    InMaintenance: p.InMaintenance,
                    IsEnabled: p.IsEnabled,

                    // Live status from cache (or placeholder if not cached yet)
                    IsOnline: status.IsOnline,
                    State: status.State,
                    Progress: status.Progress,
                    JobName: status.JobName,
                    FileName: status.FileName ?? PrinterStatusDto.ExtractFileName(status.JobName),
                    ThumbnailUrl: status.ThumbnailUrl,

                    // Camera URL from database (correct frontend port) or fallback to status
                    CameraStreamUrl: cameraStreamUrl,
                    X: status.X,
                    Y: status.Y,
                    Z: status.Z,
                    HotendTemp: status.HotendTemp,
                    BedTemp: status.BedTemp,
                    HotendObservedAtUtc: status.HotendObservedAtUtc,
                    BedObservedAtUtc: status.BedObservedAtUtc,
                    HotendTarget: status.HotendTarget,
                    BedTarget: status.BedTarget,
                    HomedAxes: null, // Will be filled by PrinterStatusUpdate via SignalR
                    SpoolInfo: spoolInfo,
                    BackendUrl: p.BackendUrl,
                    FrontendUrl: PrinterClientUrl.Create(p.FrontendUrl),
                    Location: p.Location == null ? null : new LocationSummaryDto(p.Location.Id, p.Location.Name, p.Location.Description),
                    ObicoEnabled: p.ObicoEnabled,
                    HasCatalogUpdate: PrinterModelTemplateDiff.GetDifferences(p).Count > 0,
                    EstimatedCompletionTimeUtc: status.PrintTimeLeftSeconds is { } timeLeft ? DateTime.UtcNow.AddSeconds(timeLeft) : null,
                    CurrentLayer: status.CurrentLayer,
                    TotalLayers: status.TotalLayers,
                    FanSpeedPercent: status.FanSpeedPercent,
                    LiveZOffsetMm: status.LiveZOffsetMm,
                    BedTypeId: p.BedTypeId,
                    BedTypeName: p.BedType?.Name,
                    BedTypeColor: p.BedType?.Color,
                    UseModelDispatchDefaults: p.UseModelDispatchDefaults,
                    RowVersion: p.RowVersion is { Length: > 0 } ? Convert.ToBase64String(p.RowVersion) : null,
                    CurrentJobThumbnailUrl: status.CurrentJobThumbnailUrl,
                    PrintGuardEnabled: p.PrintGuardEnabled,
                    ShowExternalSpool: p.ShowExternalSpool,
                    ActiveExtruderId: status.ActiveExtruderId,
                    SpeedFactorPercent: status.SpeedFactorPercent,
                    FlowFactorPercent: status.FlowFactorPercent,
                    IpAddress: PrinterClientUrl.ExtractIpAddress(p.ServerUrl)));
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Failed to build complete DTO for printer {PId}: {Message}. Using offline status.", p.Id, ex.Message);

                // Fallback to offline status if DTO building fails
                dtos.Add(new CompletePrinterDto(
                    Id: p.Id,
                    Name: p.Name,
                    Notes: p.Notes,
                    ManufacturerId: p.ManufacturerId,
                    ManufacturerName: p.Manufacturer?.Name,
                    ModelId: p.ModelId,
                    ModelName: p.Model?.Name,
                    MotionType: p.Model?.MotionType.HasValue == true ? (MotionType)p.Model.MotionType.Value : null,
                    Backend: MapBackendEnum(p.Backend),
                    ApiKey: p.ApiKey,
                    OriginalServerUrl: p.OriginalServerUrl,

                    BackendPort: p.BackendPort,
                    FrontendPort: p.FrontendPort,
                    InMaintenance: p.InMaintenance,
                    IsEnabled: p.IsEnabled,

                    // Offline status - but still include camera URL from database
                    IsOnline: false,
                    State: null,
                    Progress: null,
                    JobName: null,
                    FileName: null,
                    ThumbnailUrl: null,
                    CameraStreamUrl: cam.StreamUrl, // From Cameras table
                    X: null,
                    Y: null,
                    Z: null,
                    HotendTemp: null,
                    BedTemp: null,
                    HotendTarget: null,
                    BedTarget: null,
                    HomedAxes: null,
                    SpoolInfo: await BuildSpoolInfoFromCacheAsync(p, prefetchedSpools, ct).ConfigureAwait(false),
                    BackendUrl: p.BackendUrl,
                    FrontendUrl: PrinterClientUrl.Create(p.FrontendUrl),
                    Location: p.Location == null ? null : new LocationSummaryDto(p.Location.Id, p.Location.Name, p.Location.Description),
                    ObicoEnabled: p.ObicoEnabled,
                    HasCatalogUpdate: PrinterModelTemplateDiff.GetDifferences(p).Count > 0,
                    BedTypeId: p.BedTypeId,
                    BedTypeName: p.BedType?.Name,
                    BedTypeColor: p.BedType?.Color,
                    UseModelDispatchDefaults: p.UseModelDispatchDefaults,
                    RowVersion: p.RowVersion is { Length: > 0 } ? Convert.ToBase64String(p.RowVersion) : null,
                    ShowExternalSpool: p.ShowExternalSpool,
                    PrintGuardEnabled: p.PrintGuardEnabled,
                    IpAddress: PrinterClientUrl.ExtractIpAddress(p.ServerUrl)));
            }
        }

        return dtos.ToArray();
    }

    /// <summary>
    /// Maps an integer backend value to the PrinterBackend enum.
    /// </summary>
    private static PrinterBackend MapBackendEnum(int backendValue) => (PrinterBackend)backendValue;

    /// <summary>
    /// Encrypts sensitive data on a printer entity before saving to the database.
    /// Only encrypts ApiKey and Password fields if they are not already encrypted.
    /// </summary>
    private void EncryptSensitiveData(Printer p)
    {
        // Encrypt ApiKey if present and not already encrypted
        if (!string.IsNullOrEmpty(p.ApiKey) && !IsAlreadyEncrypted(p.ApiKey))
        {
            p.ApiKey = _sensitiveDataProtector.Protect(p.ApiKey);
        }

        // Encrypt Password if present and not already encrypted
        if (!string.IsNullOrEmpty(p.Password) && !IsAlreadyEncrypted(p.Password))
        {
            p.Password = _sensitiveDataProtector.Protect(p.Password);
        }
    }

    /// <summary>
    /// Simple heuristic to check if data is already encrypted.
    /// Data Protection produces Base64-encoded strings that are typically longer than plain text credentials.
    /// </summary>
    private static bool IsAlreadyEncrypted(string value)
    {
        // Data Protection output is Base64 and typically starts with "CfDJ8" for default configuration
        // It's also significantly longer than typical plaintext passwords/API keys
        return value.Length > 100 && value.StartsWith("CfDJ", StringComparison.Ordinal);
    }

    private static readonly JsonSerializerOptions _exportJsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new Serialization.ImportExportTypeInfoResolver(),
        WriteIndented = true,
    };

    /// <summary>
    /// Builds a CSV export of printer configurations.
    /// </summary>
    /// <param name="ids">Optional array of printer IDs to export; if null, exports all printers</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>CSV content as UTF-8 encoded byte array</returns>
    /// <remarks>
    /// CSV format includes: Name, ServerUrl, Backend, BackendPort, FrontendPort, ManufacturerName, ModelName, Notes, ApiKey, Username, Password, IsEnabled, CameraStreamUrl, CameraSnapshotUrl, DateAcquired, LocationName.
    /// Format matches AdminCli CSV format for consistency across tools.
    /// Properly escapes CSV values to handle commas and quotes in string fields.
    /// </remarks>
    public async Task<byte[]> BuildExportCsvAsync(Guid[]? ids, CancellationToken ct)
    {
        // Delegate to StreamExportToResponseAsync using a memory stream wrapper
        using MemoryStream ms = new MemoryStream();
        using StreamWriter writer = new StreamWriter(ms, Encoding.UTF8, leaveOpen: true);

        List<Printer> printers = await GetPrintersForExportAsync(ids, ct);
        Dictionary<Guid, (string? StreamUrl, string? SnapshotUrl)> cameraBatch = await BatchResolveCameraUrlsAsync(ct);
        IQueryable<Printer> query = printers.AsQueryable();

        // Export fields matching discovery DTO format for consistency
        // Use IpAddress (not ServerUrl) to match discovery DTOs and be more user-friendly
        List<string> headerParts = new()
        {
            "Name",
            "IpAddress",
            "Backend",
            "BackendPort",
            "FrontendPort",
            "ManufacturerName",
            "ModelName",
            "Notes",
            "ApiKey",
            "Username",
            "Password",
            "IsEnabled",
            "CameraStreamUrl",
            "CameraSnapshotUrl",
            "DateAcquired",
            "LocationName"
        };

        await writer.WriteLineAsync(string.Join(',', headerParts));

        foreach (Printer p in query)
        {
            PrinterBackend backend = (PrinterBackend)p.Backend;
            string backendName = backend.ToString();

            // Extract IP address from ServerUrl (remove http:// prefix)
            string ipAddress = p.ServerUrl.Replace("http://", string.Empty).Replace("https://", string.Empty).TrimEnd('/');

            string backendPort = p.BackendPort.ToString();
            string frontendPort = p.FrontendPort?.ToString() ?? string.Empty;

            string apiKeyProtected = p.ApiKey ?? string.Empty;
            string apiKey = apiKeyProtected;
            string username = p.Username ?? string.Empty;
            string password = p.Password ?? string.Empty;

            // Decrypt for export (GetPrintersForExportAsync should already have decrypted,
            // but this is a safe extra pass to avoid exporting protected blobs).
            apiKey = string.IsNullOrWhiteSpace(apiKey) ? string.Empty : (_sensitiveDataProtector.Unprotect(apiKey) ?? apiKey);
            password = string.IsNullOrWhiteSpace(password) ? string.Empty : (_sensitiveDataProtector.Unprotect(password) ?? password);

            // PrusaLink uses digest auth (username/password). Older CSV imports sometimes placed the
            // password into ApiKey; normalize for export so re-import works.
            if (backend == PrinterBackend.PrusaLink)
            {
                // Legacy: password stored in ApiKey.
                // Only treat ApiKey as password when it looks like a protected blob, or when a username
                // is present (digest auth expected).
                if (string.IsNullOrWhiteSpace(password)
                    && !string.IsNullOrWhiteSpace(apiKey)
                    && (!string.IsNullOrWhiteSpace(username) || IsAlreadyEncrypted(apiKeyProtected)))
                {
                    password = apiKey;
                    apiKey = string.Empty;
                }

                bool hasDigestCreds = !string.IsNullOrWhiteSpace(username) || !string.IsNullOrWhiteSpace(password);
                if (hasDigestCreds)
                {
                    if (string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
                    {
                        username = "maker";
                    }

                    // Export digest auth only for PrusaLink (do not duplicate secrets across columns).
                    apiKey = string.Empty;
                }
            }

            cameraBatch.TryGetValue(p.Id, out (string? StreamUrl, string? SnapshotUrl) cam);
            string cameraStreamUrl = cam.StreamUrl ?? string.Empty;
            string cameraSnapshotUrl = cam.SnapshotUrl ?? string.Empty;
            string dateAcquired = p.DateAcquired?.ToString("O") ?? string.Empty;
            string locationName = p.Location?.Name ?? string.Empty;
            string csvLine = $"{EscapeCsvValue(p.Name)},{EscapeCsvValue(ipAddress)},{backendName},{backendPort},{frontendPort},{EscapeCsvValue(p.Manufacturer?.Name)},{EscapeCsvValue(p.Model?.Name)},{EscapeCsvValue(p.Notes)},{EscapeCsvValue(apiKey)},{EscapeCsvValue(username)},{EscapeCsvValue(password)},{p.IsEnabled},{EscapeCsvValue(cameraStreamUrl)},{EscapeCsvValue(cameraSnapshotUrl)},{dateAcquired},{EscapeCsvValue(locationName)}";
            await writer.WriteLineAsync(csvLine);
        }

        await writer.FlushAsync();
        return ms.ToArray();
    }

    /// <summary>
    /// Builds a JSON export of printer configurations.
    /// </summary>
    /// <param name="ids">Optional array of printer IDs to export; if null, exports all printers</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>JSON content as UTF-8 encoded byte array</returns>
    /// <remarks>
    /// Exports printers with all configuration details including toolhead information.
    /// Output is formatted as a JSON array suitable for re-import or documentation.
    /// Each printer includes: configuration, manufacturer/model info, camera URLs, locations.
    /// </remarks>
    /// <exception cref="JsonException">Thrown if JSON serialization fails</exception>
    public async Task<byte[]> BuildExportJsonAsync(Guid[]? ids, CancellationToken ct)
    {
        List<Printer> printers = await GetPrintersForExportAsync(ids, ct);

        using MemoryStream ms = new MemoryStream();
        await using StreamWriter writer = new StreamWriter(ms, Encoding.UTF8, leaveOpen: true);

        await writer.WriteLineAsync("[");
        bool first = true;

        // Process each printer and include toolheads data
        foreach (Printer? p in printers)
        {
            if (!first)
            {
                await writer.WriteLineAsync(",");
            }

            first = false;
            Dictionary<string, object?> dtoDict = BuildExportPrinterDictionary(p);
            string json = JsonSerializer.Serialize(dtoDict, _exportJsonOptions);

            // Indent each printer object by 2 spaces
            string indentedJson = string.Join(Environment.NewLine, json.Split(Environment.NewLine).Select(line => "  " + line));
            await writer.WriteAsync(indentedJson);
            await writer.FlushAsync();
        }

        await writer.WriteLineAsync();
        await writer.WriteLineAsync("]");
        await writer.FlushAsync();

        return ms.ToArray();
    }

    /// <summary>
    /// Retrieves printers with complete capability information for capability-aware operations.
    /// </summary>
    /// <param name="ids">Optional array of printer IDs; if null, returns all printers with capabilities</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Array of DTOs containing printer configuration and capabilities</returns>
    /// <remarks>
    /// Includes hardware specifications (build volume, heated bed, enclosure, multi-material support).
    /// Includes material and spool tracking information.
    /// Used by UI components to show printer capabilities and supported operations.
    /// Toolhead information is populated from the printer model at creation time.
    /// </remarks>
    public async Task<PrinterWithCapabilitiesDto[]> GetPrintersWithCapabilitiesDtosAsync(Guid[]? ids, CancellationToken ct)
    {
        List<Printer> printers = await GetPrintersForExportAsync(ids, ct);
        PrinterWithCapabilitiesDto[] results = printers.Select(p =>
        {
            return new PrinterWithCapabilitiesDto
            {
                // Identity (standard naming)
                Id = p.Id,
                Name = p.Name,
                Backend = MapBackendEnum(p.Backend),

                // Metadata (standard naming)
                ModelName = p.Model != null ? p.Model.Name ?? string.Empty : string.Empty,
                ManufacturerName = p.Manufacturer != null ? p.Manufacturer.Name : null,
                Notes = p.Notes,

                // Connection (IpAddress extracted from ServerUrl if needed)
                ServerUrl = p.ServerUrl,
                BackendPort = p.BackendPort,
                FrontendPort = p.FrontendPort,

                // Credentials
                ApiKey = p.ApiKey,
                Username = p.Username,
                Password = p.Password,

                // Export hardware specs from Printer instance (populated at creation time from PrinterModel)
                // NozzleDiameter and MaxHotendTemp are derived from the primary toolhead's component models
                Capabilities = new PrinterCapabilitiesExportDto
                {
                    Id = p.Id, // Use printer ID as capabilities ID
                    NozzleDiameter = p.Toolheads?.FirstOrDefault(t => t.IsPrimary)?.NozzleDiameter ?? 0.4,
                    SupportedMaterials = p.Toolheads?.FirstOrDefault(t => t.IsPrimary)?.SupportedMaterials,
                    MaxBuildVolumeX = p.MaxBuildVolumeX,
                    MaxBuildVolumeY = p.MaxBuildVolumeY,
                    MaxBuildVolumeZ = p.MaxBuildVolumeZ,
                    HasHeatedBed = p.HasHeatedBed,
                    HasEnclosure = p.HasEnclosure,
                    MultiMaterial = p.MultiMaterial,
                    SupportsAutoLeveling = p.SupportsAutoLeveling,
                    MaxHotendTemp = p.Toolheads?.FirstOrDefault(t => t.IsPrimary)?.HotendModel?.MaxTemp,
                    MaxBedTemp = p.MaxBedTemp,
                    CurrentMaterial = p.CurrentMaterial,
                    CurrentSpoolId = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(p),
                    IsAvailable = p.IsAvailable,
                    LastUpdated = p.ServiceState?.LastCapabilityUpdate ?? DateTime.UtcNow
                }
            };
        }).ToArray();

        return results;
    }

    private static string EscapeCsvValue(string? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        string raw = value.Replace("\r", string.Empty).Replace("\n", " ");
        return raw.Contains(',') || raw.Contains('"') || raw.Contains('\n') ? '"' + raw.Replace("\"", "\"\"") + '"' : raw;
    }

    private Dictionary<string, object?> BuildExportPrinterDictionary(Printer p)
    {
        var backend = (PrinterBackend)p.Backend;

        string? apiKeyProtected = p.ApiKey;
        string? apiKey = p.ApiKey;
        string? username = p.Username;
        string? password = p.Password;

        // Decrypt for export (GetPrintersForExportAsync should already have decrypted,
        // but this is a safe extra pass to avoid exporting protected blobs).
        apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : (_sensitiveDataProtector.Unprotect(apiKey) ?? apiKey);
        password = string.IsNullOrWhiteSpace(password) ? null : (_sensitiveDataProtector.Unprotect(password) ?? password);

        // Normalize legacy PrusaLink auth where password was stored in ApiKey.
        if (backend == PrinterBackend.PrusaLink)
        {
            if (string.IsNullOrWhiteSpace(password)
                && !string.IsNullOrWhiteSpace(apiKey)
                && (!string.IsNullOrWhiteSpace(username) || (!string.IsNullOrWhiteSpace(apiKeyProtected) && IsAlreadyEncrypted(apiKeyProtected))))
            {
                password = apiKey;
                apiKey = null;
            }

            bool hasDigestCreds = !string.IsNullOrWhiteSpace(username) || !string.IsNullOrWhiteSpace(password);
            if (hasDigestCreds)
            {
                if (string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
                {
                    username = "maker";
                }

                // Export digest auth only for PrusaLink (do not duplicate secrets across fields).
                apiKey = null;
            }
        }

        Dictionary<string, object?> dict = new Dictionary<string, object?>
        {
            // Core configuration (always present)
            ["id"] = p.Id,
            ["name"] = p.Name,

            // ipAddress removed - use serverUrl
            ["serverUrl"] = p.ServerUrl,
            ["originalServerUrl"] = p.OriginalServerUrl,
            ["notes"] = p.Notes,
            ["manufacturer"] = p.Manufacturer?.Name,
            ["model"] = p.Model?.Name,
            ["locationName"] = p.Location?.Name,
            ["backend"] = p.Backend,
            ["backendPort"] = p.BackendPort,
            ["frontendPort"] = p.FrontendPort,
            ["apiKey"] = apiKey,
            ["username"] = username,
            ["password"] = password,
            ["dateAcquired"] = p.DateAcquired,

            // Hardware specs from Printer instance (populated at creation time from PrinterModel)
            ["maxBuildVolumeX"] = p.MaxBuildVolumeX,
            ["maxBuildVolumeY"] = p.MaxBuildVolumeY,
            ["maxBuildVolumeZ"] = p.MaxBuildVolumeZ,
            ["hasHeatedBed"] = p.HasHeatedBed,
            ["hasEnclosure"] = p.HasEnclosure,
            ["multiMaterial"] = p.MultiMaterial,
            ["supportsAutoLeveling"] = p.SupportsAutoLeveling,

            // Material and job tracking
            ["currentMaterial"] = p.CurrentMaterial,
            ["currentSpoolId"] = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(p),
            ["isAvailable"] = p.IsAvailable,
            ["lastUpdated"] = p.ServiceState?.LastCapabilityUpdate ?? DateTime.UtcNow,
            ["maxBedTemp"] = p.MaxBedTemp,

            // Z-offset calibration
            ["zOffsetMm"] = p.ZOffsetMm,
            ["lastZOffsetCalibrationAt"] = p.LastZOffsetCalibrationAt,

            // All toolheads as array (supports multi-toolhead printers)
            ["toolheads"] = p.Toolheads?.Select(t => new Dictionary<string, object?>
            {
                ["id"] = t.Id,
                ["name"] = t.Name,
                ["index"] = t.Index,
                ["nozzleDiameter"] = t.NozzleDiameter ?? 0.4,

                // Component model references - nozzle type comes from NozzleModel.NozzleMaterial.Name
                ["hotendModelId"] = t.HotendModelId,
                ["hotendModelName"] = t.HotendModel?.Name,
                ["extruderModelId"] = t.ExtruderModelId,
                ["extruderModelName"] = t.ExtruderModel?.Name,
                ["toolheadModelDefId"] = t.ToolheadModelDefId,
                ["toolheadModelDefName"] = t.ToolheadModelDef?.Name,
                ["nozzleModelId"] = t.NozzleModelId,
                ["nozzleModelName"] = t.NozzleModel?.Name,

                // Include nozzle type from the nozzle model for API compatibility
                // (open string set — the NozzleMaterial catalog name, not a closed enum;
                // epic #1823 / issue #1826)
                ["nozzleType"] = t.NozzleModel?.NozzleMaterial?.Name ?? t.NozzleModel?.NozzleType.ToString(),
                ["supportedMaterials"] = t.SupportedMaterials,
                ["isPrimary"] = t.IsPrimary
            }).ToList() ?? new List<Dictionary<string, object?>>()
        };

        return dict;
    }

    private static PrinterDto CreateOfflinePrinterDto(Printer p, string? cameraStreamUrl = null, string? cameraSnapshotUrl = null)
    {
        string? rowVersion = p.RowVersion is { Length: > 0 }
            ? Convert.ToBase64String(p.RowVersion)
            : null;
        return ApplyCameraContract(new PrinterDto(
            Id: p.Id,
            Name: p.Name,
            Notes: p.Notes,
            IsOnline: false,
            State: null,
            ManufacturerName: p.Manufacturer?.Name,
            ModelName: p.Model?.Name,
            Progress: null,
            JobName: null,
            FileName: null,
            ThumbnailUrl: null,
            CameraStreamUrl: cameraStreamUrl,
            CameraSnapshotUrl: cameraSnapshotUrl,
            X: null,
            Y: null,
            Z: null,
            HotendTemp: null,
            BedTemp: null,
            HotendTarget: null,
            BedTarget: null,
            Backend: MapBackendEnum(p.Backend),
            OriginalServerUrl: p.OriginalServerUrl,

            BackendPort: p.BackendPort,
            FrontendPort: p.FrontendPort,
            SpoolInfo: null,
            BackendUrl: p.BackendUrl,
            FrontendUrl: PrinterClientUrl.Create(p.FrontendUrl),
            Location: p.Location == null ? null : new LocationSummaryDto(p.Location.Id, p.Location.Name, p.Location.Description),
            ObicoEnabled: p.ObicoEnabled,
            HasCatalogUpdate: PrinterModelTemplateDiff.GetDifferences(p).Count > 0,
            UseModelDispatchDefaults: p.UseModelDispatchDefaults,
            RowVersion: rowVersion,
            ConfigurationRevision: p.ConfigurationRevision,
            ShowExternalSpool: p.ShowExternalSpool,
            PrintGuardEnabled: p.PrintGuardEnabled));
    }

    private static PrinterDto ApplyCameraContract(PrinterDto dto)
    {
        return dto with
        {
            CameraAccessMode = CameraContractClassifier.GetAccessMode(dto.CameraStreamUrl, dto.CameraSnapshotUrl),
            CameraStreamFormat = CameraContractClassifier.GetStreamFormat(dto.CameraStreamUrl),
            CameraSnapshotStrategy = CameraContractClassifier.GetSnapshotStrategy(dto.CameraSnapshotUrl)
        };
    }

    /// <summary>
    /// Builds a PrinterSpoolInfoDto for the given toolhead-assigned spool by fetching spool details
    /// from Spoolman. Returns null if no spool is assigned or the fetch fails.
    /// Always reads directly through <see cref="Farm.Infrastructure.Services.Interfaces.ISpoolmanService"/>
    /// (no caching) — used by mutation paths such as <see cref="SetActiveSpoolAsync"/> that need a
    /// fresh read after just changing the assignment. <see cref="GetAllCompleteDtosAsync"/>'s list-view
    /// fallback uses <see cref="BuildSpoolInfoFromCacheAsync"/> instead (issue #2338).
    /// </summary>
    private async Task<PrinterSpoolInfoDto?> BuildDbSpoolInfoAsync(Printer printer, int? activeSpoolId, CancellationToken ct)
    {
        if (activeSpoolId is not { } spoolId)
        {
            return null;
        }

        try
        {
            SpoolmanSpoolDto? spool = await _spoolmanService.GetSpoolByIdAsync(spoolId, ct).ConfigureAwait(false);
            if (spool is null)
            {
                return new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: spoolId);
            }

            return new PrinterSpoolInfoDto(
                HasActiveSpool: true,
                ActiveSpoolId: spoolId,
                SpoolName: spool.FilamentName,
                Material: spool.Material,
                ColorHex: spool.ColorHex != null ? (spool.ColorHex.StartsWith('#') ? spool.ColorHex : $"#{spool.ColorHex}") : null,
                FilamentName: spool.FilamentName,
                Vendor: spool.Vendor,
                RemainingWeightG: spool.RemainingWeightG);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to build spool info for printer {PId}, spool {SpoolId}", printer.Id, spoolId);
            return new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: spoolId);
        }
    }

    /// <summary>
    /// Resolves the distinct spool IDs that <see cref="GetAllCompleteDtosAsync"/>'s DB fallback will
    /// need for this call -- printers whose cached status has no <c>SpoolInfo</c> yet -- with bounded
    /// concurrency through <see cref="ISpoolmanStatusCache"/>. This fixes issue #2338: previously each
    /// such printer triggered its own uncached, sequential Spoolman HTTP call, so an offline printer
    /// fleet with distinct spool IDs (cache reuse alone doesn't help there) could block
    /// <c>GET /api/printers</c> for N x 30s when Spoolman was unreachable.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, SpoolmanSpoolDto?>> PrefetchFallbackSpoolsAsync(
        IEnumerable<Printer> printers,
        IReadOnlyDictionary<Guid, PrinterStatusDto> cachedStatuses,
        CancellationToken ct)
    {
        int[] spoolIds = printers
            .Where(p => !cachedStatuses.TryGetValue(p.Id, out PrinterStatusDto? status)
                || status.SpoolInfo is not { HasActiveSpool: true })
            .Select(p => PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(p))
            .OfType<int>()
            .Distinct()
            .ToArray();

        if (spoolIds.Length == 0)
        {
            return new Dictionary<int, SpoolmanSpoolDto?>();
        }

        var results = new ConcurrentDictionary<int, SpoolmanSpoolDto?>();
        using var throttle = new SemaphoreSlim(MaxConcurrentSpoolLookups);
        IEnumerable<Task> lookups = spoolIds.Select(async spoolId =>
        {
            await throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                results[spoolId] = await GetSpoolWithBoundedTimeoutAsync(spoolId, ct).ConfigureAwait(false);
            }
            finally
            {
                _ = throttle.Release();
            }
        });

        await Task.WhenAll(lookups).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Looks up a single spool with a timeout bounded by <see cref="FallbackSpoolLookupTimeout"/>,
    /// shorter than the 30s <c>HttpClient.Timeout</c> the underlying typed client uses (issue #2338).
    /// Prefers the shared <see cref="ISpoolmanStatusCache"/> (coalesces concurrent/duplicate lookups
    /// across printers and requests); falls back to a direct, uncached
    /// <see cref="Farm.Infrastructure.Services.Interfaces.ISpoolmanService"/> read when no cache was
    /// supplied (e.g. unit tests constructing <see cref="PrintersService"/> directly). The timeout only
    /// abandons *this* caller's wait -- the underlying cache fetch (if any) is not cancelled by it, so
    /// other/future callers still benefit once it completes.
    /// </summary>
    private async Task<SpoolmanSpoolDto?> GetSpoolWithBoundedTimeoutAsync(int spoolId, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(FallbackSpoolLookupTimeout);
        try
        {
            return _spoolmanStatusCache is not null
                ? await _spoolmanStatusCache.GetSpoolAsync(spoolId, timeoutCts.Token).ConfigureAwait(false)
                : await _spoolmanService.GetSpoolByIdAsync(spoolId, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(
                "Spool {SpoolId} lookup timed out after {Timeout}",
                spoolId,
                FallbackSpoolLookupTimeout);
            return null;
        }
    }

    /// <summary>
    /// Builds a PrinterSpoolInfoDto for <see cref="GetAllCompleteDtosAsync"/>'s DB fallback path,
    /// preferring spools already resolved by <see cref="PrefetchFallbackSpoolsAsync"/> and falling
    /// back to a single bounded-timeout lookup for any printer that wasn't pre-resolved (e.g. the
    /// exception-fallback branch, which unconditionally needs spool info regardless of what the
    /// prefetch predicted). Returns null if no spool is assigned; returns a degraded
    /// (name/material-less) DTO if the lookup fails or times out, mirroring
    /// <see cref="BuildDbSpoolInfoAsync"/>'s failure behavior (issue #2338).
    /// </summary>
    private async Task<PrinterSpoolInfoDto?> BuildSpoolInfoFromCacheAsync(
        Printer printer,
        IReadOnlyDictionary<int, SpoolmanSpoolDto?> prefetchedSpools,
        CancellationToken ct)
    {
        if (PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(printer) is not { } spoolId)
        {
            return null;
        }

        try
        {
            SpoolmanSpoolDto? spool = prefetchedSpools.TryGetValue(spoolId, out SpoolmanSpoolDto? cached)
                ? cached
                : await GetSpoolWithBoundedTimeoutAsync(spoolId, ct).ConfigureAwait(false);

            if (spool is null)
            {
                return new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: spoolId);
            }

            return new PrinterSpoolInfoDto(
                HasActiveSpool: true,
                ActiveSpoolId: spoolId,
                SpoolName: spool.FilamentName,
                Material: spool.Material,
                ColorHex: spool.ColorHex != null ? (spool.ColorHex.StartsWith('#') ? spool.ColorHex : $"#{spool.ColorHex}") : null,
                FilamentName: spool.FilamentName,
                Vendor: spool.Vendor,
                RemainingWeightG: spool.RemainingWeightG);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to build spool info for printer {PId}, spool {SpoolId}", printer.Id, spoolId);
            return new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: spoolId);
        }
    }

    /// <summary>
    /// Creates a new printer from DTO with automatic URL normalization, validation, and camera discovery.
    /// </summary>
    /// <param name="dto">Printer creation DTO with URLs, backend type, and configuration</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Created printer DTO with assigned ID and normalized URLs</returns>
    /// <exception cref="ArgumentNullException">Thrown when dto is null</exception>
    /// <exception cref="ArgumentException">Thrown when required fields (Name, Backend, ServerUrl) are missing</exception>
    /// <exception cref="InvalidOperationException">Thrown when printer with same name or IP already exists</exception>
    /// <remarks>
    /// Creation process:
    /// 1. Validates required fields and backend enum value
    /// 2. Normalizes ServerUrl (resolves hostname to IP, extracts ports)
    /// 3. Checks for duplicates by name and IP address
    /// 4. Resolves Manufacturer and Model from catalog (creates if not found)
    /// 5. Creates printer entity with normalized URLs
    /// 6. Initiates background camera discovery (non-blocking)
    /// 7. Broadcasts printer creation via SignalR
    /// Camera URLs discovered asynchronously and updated after initial creation.
    /// </remarks>
    public async Task<PrinterDto> CreatePrinterFromDtoAsync(CreatePrinterFromDiscoveryDto dto, CancellationToken ct)
    {
        // Check for duplicate printer by IP address
        Printer? duplicate = await FindByServerUrlAsync(dto.ServerUrl, ct);

        if (duplicate != null)
        {
            _logger.LogWarning(
                "Duplicate printer detected for {DtoName}; existing printer: {DuplicateName} ({DuplicateId})",
                dto.Name,
                duplicate.Name,
                duplicate.Id);
            throw new InvalidOperationException($"A printer already exists at this address: {duplicate.Name}");
        }

        await ApplyMoonrakerOnboardingHintsAsync(dto, ct);

        // resolve manufacturer/model - use Unknown if not found
        // NOTE: We use CatalogService for all catalog lookups, which provides caching
        // to avoid repeated database queries during bulk operations like CSV import.
        // We don't create new manufacturers/models - if not found, we default to "Unknown" instead.
        Guid manufacturerId = dto.ManufacturerId ?? Guid.Empty;
        string? manufacturerName = FirstNonWhiteSpace(dto.NewManufacturerName, dto.Manufacturer);
        if (manufacturerId == Guid.Empty && !string.IsNullOrWhiteSpace(manufacturerName))
        {
            string name = manufacturerName.Trim();

            // Try to find existing manufacturer from catalog service (with caching), but don't create - use Unknown if not found
            ManufacturerDto? existingMfg = await _catalogService.FindManufacturerByNameAsync(name, ct);
            if (existingMfg != null)
            {
                manufacturerId = existingMfg.Id;
                _logger.LogInformation("[Import] Found existing manufacturer '{Name}' with ID {ManufacturerId}", LogSanitizer.Sanitize(name), manufacturerId);
            }
            else
            {
                _logger.LogInformation("[Import] Manufacturer '{Name}' not found - will use Unknown manufacturer", LogSanitizer.Sanitize(name));

                // Fall through to default catalog logic below
            }
        }

        Guid modelId = dto.ModelId ?? Guid.Empty;
        string? modelName = FirstNonWhiteSpace(dto.NewModelName, dto.Model);
        if (modelId == Guid.Empty && !string.IsNullOrWhiteSpace(modelName) && manufacturerId != Guid.Empty)
        {
            string mname = modelName.Trim();

            // Try to find existing model from catalog service (with caching), but don't create - use Unknown if not found
            PrinterModelDto? existingModel = await _catalogService.FindModelByNameAsync(mname, manufacturerId, ct);
            if (existingModel != null)
            {
                modelId = existingModel.Id;
                _logger.LogInformation("[Import] Found existing model '{Mname}' with ID {ModelId}", LogSanitizer.Sanitize(mname), modelId);
            }
            else
            {
                _logger.LogInformation("[Import] Model '{Mname}' not found - will use Unknown model", LogSanitizer.Sanitize(mname));

                // Fall through to default catalog logic below
            }
        }

        // Use Unknown manufacturer/model as fallback
        if (manufacturerId == Guid.Empty || modelId == Guid.Empty)
        {
            (Guid unknownMfgId, Guid unknownModelId) = await _catalogService.GetDefaultCatalogIdsAsync(ct);

            if (manufacturerId == Guid.Empty)
            {
                manufacturerId = unknownMfgId;
                _logger.LogInformation("[Import] Using Unknown manufacturer (ID {ManufacturerId})", manufacturerId);
            }

            if (modelId == Guid.Empty)
            {
                modelId = unknownModelId;
                _logger.LogInformation("[Import] Using Unknown model (ID {ModelId})", modelId);
            }
        }

        // Use ServerUrl directly - it should already be in http://host format
        string inputUrl = dto.ServerUrl;
        string resolvedBase = inputUrl;
        try
        {
            Uri uri = new(inputUrl);
            if (!IPAddress.TryParse(uri.Host, out _))
            {
                string hostToResolve = EnsureLocalSuffix(uri.Host);
                IPAddress[] addresses = await System.Net.Dns.GetHostAddressesAsync(hostToResolve, ct).ConfigureAwait(false);
                IPAddress? firstIp = Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork) ?? (addresses.Length > 0 ? addresses[0] : null);
                if (firstIp is not null)
                {
                    UriBuilder ub = new(uri) { Host = firstIp.ToString() };
                    resolvedBase = ub.Uri.ToString().TrimEnd('/');
                }
            }
        }
        catch
        {
        }

        // Port is managed separately via BackendPort field
        string serverUrlForStorage = resolvedBase;
        string originalUrlForStorage = inputUrl;

        // Load the PrinterModel template to copy default values from
        PrinterModelDto? modelTemplate = await _catalogService.GetModelByIdAsync(modelId, ct);
        _logger.LogDebug("[CreatePrinterFromDto] Loaded PrinterModel template: {ModelTemplateName} for model ID {ModelId}", modelTemplate?.Name ?? "null", modelId);

        Guid printerId = Guid.NewGuid();
        Printer p = new()
        {
            Id = printerId,
            DispatchState = new PrinterDispatchState { PrinterId = printerId },
            Name = dto.Name,
            ServerUrl = serverUrlForStorage,
            OriginalServerUrl = originalUrlForStorage,
            Notes = dto.Notes,
            ManufacturerId = manufacturerId,
            ModelId = modelId,
            DateAcquired = dto.DateAcquired?.Kind switch
            {
                DateTimeKind.Utc => dto.DateAcquired,
                DateTimeKind.Unspecified => DateTime.SpecifyKind(dto.DateAcquired.Value, DateTimeKind.Utc),
                DateTimeKind.Local => dto.DateAcquired.Value.ToUniversalTime(),
                _ => null
            },
            Backend = (int)dto.Backend,
            ApiKey = dto.ApiKey,

            // Digest authentication credentials (primarily for PrusaLink)
            // Default username to "maker" for PrusaLink if password is provided but username is not
            Username = dto.Username ?? (dto.Backend == PrinterBackend.PrusaLink && !string.IsNullOrEmpty(dto.Password) ? "maker" : null),
            Password = dto.Password,

            // BackendPort MUST be set by discovery probes (always includes actual port, even if standard)
            BackendPort = dto.BackendPort ?? throw new InvalidOperationException($"BackendPort is required - discovery probes must always set it for backend {dto.Backend}"),
            FrontendPort = dto.FrontendPort,

            IsEnabled = dto.IsEnabled,

            // Copy hardware specifications from PrinterModel template
            MaxBuildVolumeX = modelTemplate?.MaxX,
            MaxBuildVolumeY = modelTemplate?.MaxY,
            MaxBuildVolumeZ = modelTemplate?.MaxZ,
            HasHeatedBed = modelTemplate?.HasHeatedBed ?? true,
            HasEnclosure = modelTemplate?.HasEnclosure ?? false,
            MultiMaterial = modelTemplate?.MultiMaterial ?? false,
            SupportsAutoLeveling = modelTemplate?.SupportsAutoLeveling ?? false,

            // SupportsPerToolAttribution is derived after the toolheads are built (see
            // PerToolAttributionCapability.Refresh before AddAsync below): it is true only for a
            // Moonraker printer with two or more physical hotends, the case where interval-aware
            // active-tool telemetry can genuinely differentiate per-head wear (issue #711, round-14).
            MaxPrintSpeed = modelTemplate?.MaxPrintSpeed,
            MaxBedTemp = modelTemplate?.MaxBedTemp,
            Wattage = dto.Wattage,
            MachineHourlyRate = dto.MachineHourlyRate,

            // Firmware identity detected during discovery/onboarding (#1618 / PR-5); left at
            // enum/property defaults (Unknown/null) when the backend has no live-probe detection.
            FirmwareFamily = dto.FirmwareFamily ?? PrinterFirmwareFamily.Unknown,
            GcodeDialect = dto.GcodeDialect ?? PrinterGcodeDialect.Unknown,
            FirmwareDetectionSource = dto.FirmwareDetectionSource ?? FirmwareDetectionSource.Unknown,
            FirmwareVersion = dto.FirmwareVersion,
            FirmwareDetectionVersion = dto.FirmwareDetectionVersion,
            FirmwareDetectionConfidence = dto.FirmwareDetectionConfidence,
            FirmwareDetectedAtUtc = dto.FirmwareDetectedAtUtc,

            // Inherit auto-dispatch defaults from model template
            AutoDispatchEnabled = !dto.DisableAutoDispatch
                && modelTemplate?.DefaultAutoDispatchState != null
                && modelTemplate.DefaultAutoDispatchState != AutoDispatchState.None,
            UseModelDispatchDefaults = !dto.DisableAutoDispatch
        };

        // Get default toolhead values from model's toolhead templates (nozzle diameter, max hotend temp, etc.)
        PrinterModelToolheadDto? primaryModelToolhead = modelTemplate?.Toolheads?.FirstOrDefault(t => t.IsPrimary) ?? modelTemplate?.Toolheads?.FirstOrDefault();

        // Create toolheads from import data or use defaults from template
        if (dto.Toolheads != null && dto.Toolheads.Count > 0)
        {
            // Import toolheads from JSON export
            foreach (CreateToolheadDto? toolheadDto in dto.Toolheads.OrderBy(t => t.Index))
            {
                Toolhead toolhead = new()
                {
                    Id = toolheadDto.Id ?? Guid.NewGuid(),
                    PrinterId = p.Id,
                    Name = toolheadDto.Name ?? $"Extruder {toolheadDto.Index + 1}",
                    Index = toolheadDto.Index,

                    // Component model references - nozzle type is derived from NozzleModelId
                    HotendModelId = toolheadDto.HotendModelId ?? primaryModelToolhead?.HotendModelId,
                    ExtruderModelId = toolheadDto.ExtruderModelId ?? primaryModelToolhead?.ExtruderModelId,
                    ToolheadModelDefId = toolheadDto.ToolheadModelDefId ?? primaryModelToolhead?.ToolheadModelDefId,
                    NozzleModelId = toolheadDto.NozzleModelId ?? primaryModelToolhead?.NozzleModelId,
                    NozzleDiameter = toolheadDto.NozzleDiameter is > 0 ? toolheadDto.NozzleDiameter : null,
                    SupportedMaterials = toolheadDto.SupportedMaterials ?? modelTemplate?.SupportedFilamentTypes,
                    IsPrimary = toolheadDto.IsPrimary
                };
                p.Toolheads.Add(toolhead);
            }

            _logger.LogInformation("[CreatePrinterFromDto] Imported {Count} toolhead(s) for printer {PName}", dto.Toolheads.Count, p.Name);
        }
        else
        {
            // Create toolheads based on model template or defaults
            int numExtruders = modelTemplate?.Toolheads?.Length ?? 1;
            if (numExtruders < 1)
            {
                numExtruders = 1;
            }

            for (int i = 0; i < numExtruders; i++)
            {
                // Try to find a matching toolhead template by index, otherwise use primary
                PrinterModelToolheadDto? templateToolhead = modelTemplate?.Toolheads?.FirstOrDefault(t => t.Index == i) ?? primaryModelToolhead;

                Toolhead toolhead = new()
                {
                    Id = Guid.NewGuid(),
                    PrinterId = p.Id,
                    Name = templateToolhead?.Name ?? $"Extruder {i + 1}",
                    Index = i,
                    IsPrimary = templateToolhead?.IsPrimary ?? (i == 0),

                    // Component model references - nozzle type is derived from NozzleModelId
                    HotendModelId = templateToolhead?.HotendModelId,
                    ExtruderModelId = templateToolhead?.ExtruderModelId,
                    ToolheadModelDefId = templateToolhead?.ToolheadModelDefId,
                    NozzleModelId = templateToolhead?.NozzleModelId,
                    SupportedMaterials = templateToolhead?.SupportedMaterials ?? modelTemplate?.SupportedFilamentTypes
                };
                p.Toolheads.Add(toolhead);
            }

            _logger.LogInformation("[CreatePrinterFromDto] Created {NumExtruders} toolhead(s) from template for printer {PName}", numExtruders, p.Name);

            // Auto-create MMU virtual toolheads if MultiMaterial is enabled
            if (p.MultiMaterial)
            {
                // Seed the physical toolheads first: gates are added straight to the context
                // (not p.Toolheads) and copy the primary's stored NozzleDiameter.
                _ = await SeedToolheadNozzleDiametersAsync(p.Toolheads, ct);
                await SyncMmuVirtualToolheadsAsync(p, mmuGateCount: 4, ct);
            }
        }

        // Assign location if provided
        if (!string.IsNullOrWhiteSpace(dto.LocationName))
        {
            Location? location = await _locationService.FindByNameAsync(dto.LocationName.Trim(), ct);
            if (location != null)
            {
                p.LocationId = location.Id;
                _logger.LogInformation("[CreatePrinterFromDto] Assigned printer {PName} to location {LocationName}", p.Name, location.Name);
            }
            else
            {
                _logger.LogWarning("[CreatePrinterFromDto] Location '{DtoLocationName}' not found for printer {PName} - printer will have no location", LogSanitizer.Sanitize(dto.LocationName), LogSanitizer.Sanitize(p.Name));
            }
        }

        // Derive per-tool attribution capability now that the physical toolheads exist (issue #711,
        // round-14). True only for a Moonraker printer with ≥2 physical hotends, where interval-aware
        // active-tool telemetry can genuinely differentiate per-head wear.
        _ = PerToolAttributionCapability.Refresh(p);

        _ = await SeedToolheadNozzleDiametersAsync(p.Toolheads, ct);

        await AddAsync(p, ct);

        // Create Camera entity if camera URLs were provided during discovery
        if (!string.IsNullOrEmpty(dto.CameraStreamUrl) || !string.IsNullOrEmpty(dto.CameraSnapshotUrl))
        {
            CameraSource source = Farm.Infrastructure.Services.Cameras.PrinterCameraSynchronizer.MapBackendToCameraSource(dto.Backend);
            var camera = new Domain.Camera
            {
                Id = Guid.NewGuid(),
                Name = $"{p.Name} Camera",
                StreamUrl = CameraContractClassifier.NormalizeTarget(dto.CameraStreamUrl),
                SnapshotUrl = CameraContractClassifier.NormalizeTarget(dto.CameraSnapshotUrl),
                IsEnabled = true,
                SortOrder = 0,
                Source = source,
                CameraType = CameraType.General,
                HealthStatus = CameraHealthStatus.Healthy,
                LastHealthCheck = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
            };

            camera.LinkToPrinter(p.Id, isPrimary: true);
            _unitOfWork.Cameras.Add(camera);
            await SaveChangesAsync(ct);
            _logger.LogInformation("[CreatePrinterFromDto] Created Camera {CameraId} for new printer {PrinterName}", camera.Id, p.Name);
        }

        // Discover plugin-reported cameras in the background (#3328); covers single and bulk create.
        // A caller-owned transaction requests it after commit instead, once the printer is visible (#4265).
        if (_db.Database.CurrentTransaction is null)
        {
            _cameraSyncTrigger?.RequestSync(p.Id);
        }

        // Return offline DTO for newly imported printer (hasn't fetched status yet)
        return CreateOfflinePrinterDto(p);
    }

    /// <summary>
    /// Applies only the template differences explicitly accepted by the operator and persists
    /// template values they chose to keep.
    /// </summary>
    public async Task<bool> ApplyModelTemplateReviewAsync(
        Printer printer,
        IReadOnlyCollection<string> acceptedFields,
        IReadOnlyCollection<string> keptFields,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(acceptedFields);
        ArgumentNullException.ThrowIfNull(keptFields);

        IReadOnlyList<PrinterModelTemplateDifferenceDto> differences = PrinterModelTemplateDiff.GetDifferences(printer);
        Dictionary<string, PrinterModelTemplateDifferenceDto> differencesByField =
            differences.ToDictionary(difference => difference.Field, StringComparer.Ordinal);
        var accepted = new HashSet<string>(acceptedFields, StringComparer.Ordinal);
        var kept = new HashSet<string>(keptFields, StringComparer.Ordinal);

        if (accepted.Count != acceptedFields.Count || kept.Count != keptFields.Count || accepted.Overlaps(kept))
        {
            throw new ArgumentException("Each differing field must have exactly one review decision.");
        }

        if (accepted.Concat(kept).Any(field => !differencesByField.ContainsKey(field)))
        {
            throw new ArgumentException("The review contains a field that is no longer different.");
        }

        if (accepted.Count + kept.Count != differences.Count)
        {
            throw new ArgumentException("Choose accept or keep for every differing field.");
        }

        if (accepted.Count == 0 && kept.Count == 0)
        {
            return false;
        }

        Dictionary<string, string> savedKeptValues =
            PrinterModelTemplateDiff.ReadKeptValues(printer.ServiceState?.CatalogUpdateKeptValuesJson);
        bool updated = false;
        bool wasMultiMaterial = printer.MultiMaterial;

        foreach (string field in accepted)
        {
            PrinterModelTemplateDifferenceDto difference = differencesByField[field];
            savedKeptValues.Remove(field);
            ApplyReviewDifference(printer, difference);
            updated = true;
        }

        foreach (string field in kept)
        {
            savedKeptValues[field] = PrinterModelTemplateDiff.SerializeTemplateValue(differencesByField[field].TemplateValue);
        }

        PrinterServiceState serviceState = EnsureServiceState(printer);
        serviceState.CatalogUpdateKeptValuesJson = savedKeptValues.Count == 0
            ? null
            : JsonSerializer.Serialize(savedKeptValues);
        serviceState.LastModelSyncAt = DateTime.UtcNow;

        if (updated)
        {
            serviceState.LastCapabilityUpdate = DateTime.UtcNow;
        }

        // Keep-only decisions also participate in the printer's optimistic concurrency check.
        if (_db.Entry(printer).State != EntityState.Detached)
        {
            _db.Entry(printer).Property(p => p.Revision).IsModified = true;
        }

        await SyncMmuToolheadsOnEntityAsync(printer, wasMultiMaterial, ct: ct).ConfigureAwait(false);
        await CatalogUpdateNotifications.ReconcileAsync(_db, [printer], _logger, ct).ConfigureAwait(false);

        return updated;
    }

    public bool ApplyMissingModelTemplateValues(Printer printer)
    {
        IReadOnlyList<PrinterModelTemplateDifferenceDto> differences = PrinterModelTemplateDiff.GetDifferences(printer);
        bool updated = false;
        foreach (PrinterModelTemplateDifferenceDto difference in differences)
        {
            // Only null is unambiguously absent. False, zero and [] may be intentional overrides.
            if (difference.CurrentValue is null)
            {
                ApplyReviewDifference(printer, difference);
                updated = true;
            }
        }

        if (updated)
        {
            PrinterServiceState state = EnsureServiceState(printer);
            state.LastModelSyncAt = state.LastCapabilityUpdate = DateTime.UtcNow;
        }

        return updated;
    }

    private static void ApplyReviewDifference(Printer printer, PrinterModelTemplateDifferenceDto difference)
    {
        switch (difference.Field)
        {
            case "maxBuildVolumeX":
                printer.MaxBuildVolumeX = (double)difference.TemplateValue!;
                return;
            case "maxBuildVolumeY":
                printer.MaxBuildVolumeY = (double)difference.TemplateValue!;
                return;
            case "maxBuildVolumeZ":
                printer.MaxBuildVolumeZ = (double)difference.TemplateValue!;
                return;
            case "maxPrintSpeed":
                printer.MaxPrintSpeed = (int)difference.TemplateValue!;
                return;
            case "maxBedTemp":
                printer.MaxBedTemp = (int)difference.TemplateValue!;
                return;
            case "hasHeatedBed":
                printer.HasHeatedBed = (bool)difference.TemplateValue!;
                return;
            case "hasEnclosure":
                printer.HasEnclosure = (bool)difference.TemplateValue!;
                return;
            case "multiMaterial":
                printer.MultiMaterial = (bool)difference.TemplateValue!;
                return;
            case "supportsAutoLeveling":
                printer.SupportsAutoLeveling = (bool)difference.TemplateValue!;
                return;
        }

        string[] fieldParts = difference.Field.Split('.', 3);
        if (fieldParts.Length == 3
            && int.TryParse(fieldParts[1], out int toolheadIndex)
            && printer.Toolheads.FirstOrDefault(toolhead => toolhead.Index == toolheadIndex) is { } toolhead)
        {
            switch (fieldParts[2])
            {
                case "nozzleModelId":
                    toolhead.NozzleModelId = (Guid)difference.TemplateValue!;
                    toolhead.UpdatedAt = DateTime.UtcNow;
                    return;
                case "nozzleDiameter":
                    toolhead.NozzleDiameter = (double)difference.TemplateValue!;
                    toolhead.UpdatedAt = DateTime.UtcNow;
                    return;
                case "supportedMaterials":
                    toolhead.SupportedMaterials = ((string[])difference.TemplateValue!).ToArray();
                    toolhead.UpdatedAt = DateTime.UtcNow;
                    return;
            }
        }

        throw new ArgumentException($"Unsupported catalog template field '{difference.Field}'.", nameof(difference));
    }

    /// <summary>
    /// Applies template defaults from the PrinterModel to an existing printer.
    /// Copies hardware specifications (build volume, max temps, supported materials, etc.)
    /// from the associated PrinterModel to the printer.
    /// </summary>
    /// <param name="printer">The printer entity to update (must include Toolheads if updating toolhead properties)</param>
    /// <param name="forceOverwrite">If true, overwrites all values from template. If false, only fills in null/unset values.</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if any values were updated, false if no changes were made</returns>
    public async Task<bool> ApplyModelTemplateAsync(Printer printer, bool forceOverwrite, CancellationToken ct)
    {
        if (printer.ModelId == Guid.Empty)
        {
            _logger.LogDebug("[ApplyModelTemplate] Printer {PrinterName} has no model assigned - skipping template application", LogSanitizer.Sanitize(printer.Name));
            return false;
        }

        PrinterModelDto? modelTemplate = await _catalogService.GetModelByIdAsync(printer.ModelId, ct);
        if (modelTemplate == null)
        {
            _logger.LogWarning("[ApplyModelTemplate] PrinterModel {PrinterModelId} not found for printer {PrinterName}", printer.ModelId, LogSanitizer.Sanitize(printer.Name));
            return false;
        }

        bool updated = false;
        Dictionary<string, string> keptValues =
            PrinterModelTemplateDiff.ReadKeptValues(printer.ServiceState?.CatalogUpdateKeptValuesJson);

        // Apply hardware specifications from template
        if (modelTemplate.MaxX != null
            && !IsKeptTemplateValue(keptValues, "maxBuildVolumeX", modelTemplate.MaxX)
            && (forceOverwrite || printer.MaxBuildVolumeX is null))
        {
            printer.MaxBuildVolumeX = modelTemplate.MaxX;
            updated = true;
        }

        if (modelTemplate.MaxY != null
            && !IsKeptTemplateValue(keptValues, "maxBuildVolumeY", modelTemplate.MaxY)
            && (forceOverwrite || printer.MaxBuildVolumeY is null))
        {
            printer.MaxBuildVolumeY = modelTemplate.MaxY;
            updated = true;
        }

        if (modelTemplate.MaxZ != null
            && !IsKeptTemplateValue(keptValues, "maxBuildVolumeZ", modelTemplate.MaxZ)
            && (forceOverwrite || printer.MaxBuildVolumeZ is null))
        {
            printer.MaxBuildVolumeZ = modelTemplate.MaxZ;
            updated = true;
        }

        if (modelTemplate.MaxPrintSpeed != null
            && !IsKeptTemplateValue(keptValues, "maxPrintSpeed", modelTemplate.MaxPrintSpeed)
            && (forceOverwrite || printer.MaxPrintSpeed is null))
        {
            printer.MaxPrintSpeed = modelTemplate.MaxPrintSpeed;
            updated = true;
        }

        if (modelTemplate.MaxBedTemp != null
            && !IsKeptTemplateValue(keptValues, "maxBedTemp", modelTemplate.MaxBedTemp)
            && (forceOverwrite || printer.MaxBedTemp is null))
        {
            printer.MaxBedTemp = modelTemplate.MaxBedTemp;
            updated = true;
        }

        // Apply boolean capabilities
        if (!IsKeptTemplateValue(keptValues, "hasEnclosure", modelTemplate.HasEnclosure)
            && (forceOverwrite || (!printer.HasEnclosure && modelTemplate.HasEnclosure)))
        {
            printer.HasEnclosure = modelTemplate.HasEnclosure;
            updated = true;
        }

        bool wasMultiMaterial = printer.MultiMaterial;
        if (!IsKeptTemplateValue(keptValues, "multiMaterial", modelTemplate.MultiMaterial)
            && (forceOverwrite || (!printer.MultiMaterial && modelTemplate.MultiMaterial)))
        {
            printer.MultiMaterial = modelTemplate.MultiMaterial;
            updated = true;
        }

        if (!IsKeptTemplateValue(keptValues, "supportsAutoLeveling", modelTemplate.SupportsAutoLeveling)
            && (forceOverwrite || (!printer.SupportsAutoLeveling && modelTemplate.SupportsAutoLeveling)))
        {
            printer.SupportsAutoLeveling = modelTemplate.SupportsAutoLeveling;
            updated = true;
        }

        if (!IsKeptTemplateValue(keptValues, "hasHeatedBed", modelTemplate.HasHeatedBed)
            && (forceOverwrite || (!printer.HasHeatedBed && modelTemplate.HasHeatedBed)))
        {
            printer.HasHeatedBed = modelTemplate.HasHeatedBed;
            updated = true;
        }

        // Get default toolhead values from model's toolhead templates
        PrinterModelToolheadDto? defaultModelToolhead = modelTemplate.Toolheads?.FirstOrDefault(t => t.IsPrimary) ?? modelTemplate.Toolheads?.FirstOrDefault();
        var keptNozzleDiameters = new HashSet<Guid>();

        // Apply toolhead defaults from model template
        if (printer.Toolheads?.Count > 0)
        {
            foreach (Toolhead toolhead in printer.Toolheads)
            {
                // Find matching toolhead template by index, otherwise use default
                PrinterModelToolheadDto? matchingTemplate = modelTemplate.Toolheads?.FirstOrDefault(t => t.Index == toolhead.Index) ?? defaultModelToolhead;
                if (matchingTemplate?.NozzleDiameter is > 0
                    && IsKeptTemplateValue(keptValues, $"toolhead.{toolhead.Index}.nozzleDiameter", matchingTemplate.NozzleDiameter))
                {
                    keptNozzleDiameters.Add(toolhead.Id);
                }

                // Apply NozzleModelId from template
                if (matchingTemplate?.NozzleModelId != null
                    && !IsKeptTemplateValue(keptValues, $"toolhead.{toolhead.Index}.nozzleModelId", matchingTemplate.NozzleModelId)
                    && (forceOverwrite || toolhead.NozzleModelId is null))
                {
                    toolhead.NozzleModelId = matchingTemplate.NozzleModelId;
                    toolhead.UpdatedAt = DateTime.UtcNow;
                    updated = true;
                }

                // The stored nozzle diameter is per-printer and admin-owned: the template only
                // fills a missing value, even when forceOverwrite is set.
                if (matchingTemplate?.NozzleDiameter is > 0
                    && !IsKeptTemplateValue(keptValues, $"toolhead.{toolhead.Index}.nozzleDiameter", matchingTemplate.NozzleDiameter)
                    && toolhead.NozzleDiameter is null)
                {
                    toolhead.NozzleDiameter = matchingTemplate.NozzleDiameter;
                    toolhead.UpdatedAt = DateTime.UtcNow;
                    updated = true;
                }

                if (modelTemplate.SupportedFilamentTypes?.Length > 0
                    && !IsKeptTemplateValue(keptValues, $"toolhead.{toolhead.Index}.supportedMaterials", modelTemplate.SupportedFilamentTypes)
                    && (forceOverwrite || toolhead.SupportedMaterials is null || toolhead.SupportedMaterials.Length == 0))
                {
                    toolhead.SupportedMaterials = modelTemplate.SupportedFilamentTypes;
                    toolhead.UpdatedAt = DateTime.UtcNow;
                    updated = true;
                }
            }

            if (await SeedToolheadNozzleDiametersAsync(printer.Toolheads, ct, keptNozzleDiameters).ConfigureAwait(false) > 0)
            {
                updated = true;
            }
        }

        await SyncMmuToolheadsOnEntityAsync(printer, wasMultiMaterial, ct: ct).ConfigureAwait(false);

        if (wasMultiMaterial && printer.MultiMaterial)
        {
            await SyncMmuVirtualToolheadsAsync(printer, mmuGateCount: 4, ct).ConfigureAwait(false);
        }

        updated = PerToolAttributionCapability.Refresh(printer) || updated;

        // Record when the template was last synced for auditing; the pending catalog-update
        // flag is derived from remaining value differences, not from this timestamp.
        EnsureServiceState(printer).LastModelSyncAt = DateTime.UtcNow;
        await CatalogUpdateNotifications.ReconcileAsync(_db, [printer], _logger, ct).ConfigureAwait(false);

        if (updated)
        {
            EnsureServiceState(printer).LastCapabilityUpdate = DateTime.UtcNow;
            _logger.LogInformation("[ApplyModelTemplate] Applied template defaults from model '{ModelTemplateName}' to printer '{PrinterName}'", LogSanitizer.Sanitize(modelTemplate.Name), LogSanitizer.Sanitize(printer.Name));
        }
        else
        {
            _logger.LogDebug("[ApplyModelTemplate] Printer '{PrinterName}' already has all values set - synced without changes", LogSanitizer.Sanitize(printer.Name));
        }

        return updated;
    }

    /// <summary>
    /// Ensures the printer has a ServiceState entity, creating one if needed.
    /// </summary>
    private static PrinterServiceState EnsureServiceState(Printer printer)
    {
        if (printer.ServiceState is not null)
        {
            return printer.ServiceState;
        }

        printer.ServiceState = new PrinterServiceState { PrinterId = printer.Id };
        return printer.ServiceState;
    }

    private static bool IsKeptTemplateValue(
        Dictionary<string, string> keptValues,
        string field,
        object? templateValue)
    {
        return keptValues.TryGetValue(field, out string? keptValue)
            && string.Equals(
                keptValue,
                PrinterModelTemplateDiff.SerializeTemplateValue(templateValue),
                StringComparison.Ordinal);
    }

    /// <summary>
    /// Retrieves a camera snapshot image from the printer.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Snapshot image as byte array (JPEG format), or null if camera unavailable or snapshot fails</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <remarks>
    /// Resolves the snapshot URL from the Cameras table (first enabled camera with a SnapshotUrl).
    /// Falls back to querying the backend if no camera record exists.
    /// Image format typically JPEG; client responsible for rendering.
    /// </remarks>
    public async Task<byte[]?> GetCameraSnapshotAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdWithIncludesAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return null;
        }

        try
        {
            // Resolve snapshot URL from Cameras table (source of truth)
            (_, string? snapshotUrl) = await ResolveCameraUrlsFromTableAsync(id, ct).ConfigureAwait(false);

            // Fallback to backend query if no camera record
            if (string.IsNullOrWhiteSpace(snapshotUrl))
            {
                var backendEnum = (PrinterBackend)p.Backend;
                if (_capabilityFactory.TryGetCameraClientTyped(backendEnum, out ISupportsCamera? cameraClient) && cameraClient != null)
                {
                    snapshotUrl = await cameraClient.GetCameraSnapshotUrlAsync(p.BackendUrl, p.FrontendPort, p.Credential, ct).ConfigureAwait(false);
                }
            }

            byte[]? image = await TryGetTriggeredCameraSnapshotAsync(p, snapshotUrl, ct).ConfigureAwait(false);
            if (image is { Length: > 0 })
            {
                return image;
            }

            if (!string.IsNullOrWhiteSpace(snapshotUrl))
            {
                // A Prusa Connect Local API key is a server bearer token; never send it to a configured camera.
                // Other backend keys are only sent to the printer backend's own origin (scheme, host, port).
                string? apiKey = (PrinterBackend)p.Backend != PrinterBackend.PrusaConnectLocal ? p.ApiKey : null;
                return await FetchBytesFromUrlAsync(snapshotUrl, apiKey, p, ct).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Failed to get camera snapshot for printer {Id}: {Message}", id, ex.Message);
            return null;
        }
    }

    private async Task<byte[]?> TryGetTriggeredCameraSnapshotAsync(Printer printer, string? snapshotUrl, CancellationToken ct)
    {
        try
        {
            IBackendClient client = GetBackendClient((PrinterBackend)printer.Backend);
            if (client is ISupportsPrinterCameraProfile profile &&
                profile.ShouldTriggerSnapshot(printer, snapshotUrl) &&
                client is ISupportsTriggeredCameraSnapshot triggeredSnapshot)
            {
                return await triggeredSnapshot.GetTriggeredCameraSnapshotAsync(printer.BackendUrl, printer.Credential, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Backend-triggered camera snapshot unavailable for printer {PrinterId}", printer.Id);
        }

        return null;
    }

    private const int MaximumConfiguredSnapshotBytes = 32 * 1024 * 1024;

    private static readonly TimeSpan ConfiguredSnapshotTimeout = TimeSpan.FromSeconds(15);

    private async Task<byte[]?> FetchBytesFromUrlAsync(string url, string? apiKey, Printer printer, CancellationToken ct)
    {
        if (egressGuard is null)
        {
            // Without destination vetting the fetch fails closed.
            return null;
        }

        // The deadline covers destination vetting (DNS resolution) as well as the HTTP exchange.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConfiguredSnapshotTimeout);
        try
        {
            Farm.Infrastructure.Network.EgressCheckResult egress = await egressGuard.CheckAsync(url, timeout.Token).ConfigureAwait(false);
            if (!egress.IsAllowed || egress.Uri is null || egress.ResolvedAddress is null)
            {
                _logger.LogDebug("Configured camera snapshot destination was not allowed");
                return null;
            }

            HttpClient client = _httpClientFactory.CreateClient("VettedEgress");
            using HttpRequestMessage req = new(
                HttpMethod.Get,
                Farm.Infrastructure.Network.EgressGuard.CreatePinnedUri(egress.Uri, egress.ResolvedAddress));
            req.Headers.Host = egress.Uri.Authority;
            if (!string.IsNullOrWhiteSpace(apiKey) && IsBackendOrigin(url, egress.ResolvedAddress, printer))
            {
                // Typical servers expect the API key in X-Api-Key header
                _ = req.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
            }

            using HttpResponseMessage resp = await client
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            return !resp.IsSuccessStatusCode
                ? null
                : await Farm.Infrastructure.Services.FailureDetection.BoundedHttpContentReader
                    .ReadAsByteArrayAsync(resp.Content, MaximumConfiguredSnapshotBytes, timeout.Token)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Failed to fetch configured camera snapshot: {ExceptionType}", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="url"/> targets the printer backend: the stored backend origin, or the
    /// originally entered hostname at the backend port when it resolved to the stored backend address.
    /// </summary>
    internal static bool IsBackendOrigin(string url, IPAddress resolvedAddress, Printer printer)
    {
        if (IsSameOrigin(url, printer.BackendUrl))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(printer.OriginalServerUrl) ||
            !Uri.TryCreate(printer.BackendUrl, UriKind.Absolute, out Uri? backend) ||
            !IPAddress.TryParse(backend.Host.Trim('[', ']'), out IPAddress? backendAddress) ||
            !Uri.TryCreate(printer.OriginalServerUrl, UriKind.Absolute, out Uri? original) ||
            !string.Equals(original.Scheme, backend.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string originalBackendUrl = new UriBuilder(original) { Port = printer.BackendPort, UserName = string.Empty, Password = string.Empty }.Uri.ToString();
        return IsSameOrigin(url, originalBackendUrl) && Normalize(resolvedAddress).Equals(Normalize(backendAddress));

        static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    internal static bool IsSameOrigin(string url, string? backendUrl)
    {
        if (string.IsNullOrWhiteSpace(backendUrl) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? target) ||
            !Uri.TryCreate(backendUrl, UriKind.Absolute, out Uri? backend))
        {
            return false;
        }

        return string.Equals(target.Scheme, backend.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(target.IdnHost, backend.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            target.Port == backend.Port;
    }

    public async Task<(string? StreamUrl, string? SnapshotUrl)> GetCameraUrlsForPrinterAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null || !p.IsEnabled)
        {
            return (null, null);
        }

        // Resolve from Cameras table (source of truth)
        return await ResolveCameraUrlsFromTableAsync(id, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends printer to home position for all axes (X, Y, Z).
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if command succeeded, false if backend unavailable or command failed</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <exception cref="NotSupportedException">Thrown when backend does not support movement capability</exception>
    /// <remarks>
    /// Requires backend to implement IMovementCapability interface.
    /// Command execution depends on printer firmware state (must be idle or ready).
    /// Uses circuit breaker for fault tolerance.
    /// </remarks>
    public async Task<bool> SendHomeAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is not ISupportsMovement movement)
            {
                return false;
            }

            return await movement.HomeAsync(p.BackendUrl, p.Credential, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not PrinterBackendUnsupportedException and not PrinterBackendRejectedException)
        {
            _logger.LogWarning(ex, "Failed to send home command to printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Sends a home command for X and Y axes only (horizontal movement).
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if command sent successfully, false if operation not supported or printer not found</returns>
    /// <remarks>
    /// Homes the X and Y axes while leaving Z axis in current position.
    /// Useful for nozzle centering without raising the bed.
    /// Requires backend to implement ISupportsMovement capability.
    /// Returns false if printer not found or backend doesn't support movement.
    /// </remarks>
    public async Task<bool> HomeXYAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is not ISupportsMovement movement)
            {
                return false;
            }

            return await movement.HomeXYAsync(p.BackendUrl, p.Credential, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not PrinterBackendUnsupportedException and not PrinterBackendRejectedException)
        {
            _logger.LogWarning(ex, "Failed to home XY on printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Sends a home command for Z axis only (vertical movement).
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if command sent successfully, false if operation not supported or printer not found</returns>
    /// <remarks>
    /// Homes the Z axis independently, useful for bed leveling or nozzle adjustment.
    /// Does not affect X/Y axis position.
    /// Requires backend to implement ISupportsMovement capability.
    /// Returns false if printer not found or backend doesn't support movement.
    /// </remarks>
    public async Task<bool> HomeZAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsMovement movement)
            {
                return await movement.HomeZAsync(p.BackendUrl, p.Credential, ct).ConfigureAwait(false);
            }

            return false;
        }
        catch (Exception ex) when (ex is not PrinterBackendUnsupportedException and not PrinterBackendRejectedException)
        {
            _logger.LogWarning(ex, "Failed to home Z on printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Sets target temperatures for hotend and/or bed heaters.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="hotend">Target hotend temperature in Celsius, or null to leave unchanged</param>
    /// <param name="bed">Target bed temperature in Celsius, or null to leave unchanged</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if command succeeded, false if backend unavailable or command failed</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <exception cref="NotSupportedException">Thrown when backend does not support temperature capability</exception>
    /// <remarks>
    /// Requires backend to implement ITemperatureCapability interface.
    /// Pass null for heater to skip temperature change (e.g., hotend=210, bed=null sets only hotend).
    /// Backend adapters validate known configured limits; firmware remains responsible for its own heater protections.
    /// </remarks>
    public async Task<PrinterControlOutcome> SetTempsAsync(Guid id, double? hotend, double? bed, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return PrinterControlOutcome.NotFound;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsTemperatureControl tempControl)
            {
                bool ok = await tempControl.SetTemperaturesAsync(p.BackendUrl, hotend, bed, p.Credential, ct).ConfigureAwait(false);
                return ok ? PrinterControlOutcome.Ok : PrinterControlOutcome.BackendUnreachable;
            }

            return PrinterControlOutcome.BackendUnsupported;
        }
        catch (PrinterBackendBusyException)
        {
            _logger.LogInformation("Printer {Id} refused temperature command (backend busy)", id);
            return PrinterControlOutcome.BackendBusy;
        }
        catch (Exception ex) when (ex is not PrinterBackendRejectedException)
        {
            _logger.LogWarning(ex, "Failed to set temperatures on printer {Id}", id);
            return PrinterControlOutcome.BackendUnreachable;
        }
    }

    /// <summary>
    /// Moves the print head by specified offsets from current position.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="x">X-axis offset in millimeters, or null to skip X movement</param>
    /// <param name="y">Y-axis offset in millimeters, or null to skip Y movement</param>
    /// <param name="z">Z-axis offset in millimeters, or null to skip Z movement</param>
    /// <param name="f">Feedrate in mm/min, or null to use backend default</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if movement command succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// This is a relative movement command (moves from current position by specified amount).
    /// Requires backend to implement ISupportsMovement capability.
    /// At least one axis parameter should be provided; null values are ignored.
    /// Movement is queued and executed immediately by the printer.
    /// </remarks>
    public async Task<PrinterControlOutcome> MoveAsync(Guid id, double? x, double? y, double? z, double? f, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return PrinterControlOutcome.NotFound;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsMovement movement)
            {
                bool ok = await movement.MoveAsync(p.BackendUrl, x, y, z, f, p.Credential, ct).ConfigureAwait(false);
                return ok ? PrinterControlOutcome.Ok : PrinterControlOutcome.BackendUnreachable;
            }

            return PrinterControlOutcome.BackendUnsupported;
        }
        catch (PrinterBackendUnsupportedException)
        {
            _logger.LogInformation("Printer {Id} does not expose a native movement endpoint", id);
            return PrinterControlOutcome.BackendUnsupported;
        }
        catch (PrinterBackendBusyException)
        {
            _logger.LogInformation("Printer {Id} refused move command (backend busy)", id);
            return PrinterControlOutcome.BackendBusy;
        }
        catch (Exception ex) when (ex is not PrinterBackendRejectedException)
        {
            _logger.LogWarning(ex, "Failed to move printer {Id}", id);
            return PrinterControlOutcome.BackendUnreachable;
        }
    }

    /// <summary>
    /// Moves the print head to specified absolute position coordinates.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="x">Target X-axis position in millimeters, or null to skip X movement</param>
    /// <param name="y">Target Y-axis position in millimeters, or null to skip Y movement</param>
    /// <param name="z">Target Z-axis position in millimeters, or null to skip Z movement</param>
    /// <param name="f">Feedrate in mm/min, or null to use backend default</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if positioning command succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// This is an absolute movement command (moves to exact coordinate, unlike MoveAsync which is relative).
    /// Requires backend to implement ISupportsMovement capability.
    /// At least one axis parameter should be provided; null values are ignored.
    /// Coordinates are typically limited to printer build volume (e.g., 0-250mm for Prusa).
    /// Movement is queued and executed immediately by the printer.
    /// </remarks>
    public async Task<PrinterControlOutcome> MoveToAsync(Guid id, double? x, double? y, double? z, double? f, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return PrinterControlOutcome.NotFound;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsMovement movement &&
                client is ISupportsPrinterControlCapabilities { ControlCapabilities.SupportsAbsoluteMovement: true })
            {
                bool ok = await movement.MoveToAsync(p.BackendUrl, x, y, z, f, p.Credential, ct).ConfigureAwait(false);
                return ok ? PrinterControlOutcome.Ok : PrinterControlOutcome.BackendUnreachable;
            }

            return PrinterControlOutcome.BackendUnsupported;
        }
        catch (PrinterBackendBusyException)
        {
            _logger.LogInformation("Printer {Id} refused moveto command (backend busy)", id);
            return PrinterControlOutcome.BackendBusy;
        }
        catch (Exception ex) when (ex is not PrinterBackendRejectedException)
        {
            _logger.LogWarning(ex, "Failed to move to position on printer {Id}", id);
            return PrinterControlOutcome.BackendUnreachable;
        }
    }

    /// <summary>
    /// Pauses the currently running print job.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if pause command succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// Pauses the current print job without canceling it.
    /// The job can be resumed with ResumeAsync.
    /// Requires backend to support print control capability.
    /// Print head and heaters remain active during pause.
    /// Useful for inspecting part quality, clearing jams, or adjusting nozzle height.
    /// </remarks>
    public async Task<bool> PauseAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;

            // Try print job control capability
            return _capabilityFactory.TryGetControlOperationsClientTyped(backend, out ISupportsControlOperations? controlClient)
                && await controlClient!.PauseAsync(p!.BackendUrl, p.Credential, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to pause print on printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Resumes a paused print job.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if resume command succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// Continues a print that was previously paused.
    /// Only works if print is in paused state (use GetStatusAsync to verify state).
    /// Resumes from the exact point where print was paused.
    /// Print head positions and temperatures are maintained during pause/resume cycle.
    /// </remarks>
    public async Task<bool> ResumeAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;

            // Try print job control capability
            return _capabilityFactory.TryGetControlOperationsClientTyped(backend, out ISupportsControlOperations? controlClient)
                && await controlClient!.ResumeAsync(p.BackendUrl, p.Credential, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resume print on printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Immediately stops and cancels the currently running print job.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if stop command succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// Gracefully cancels the current print job (cannot be resumed).
    /// Uses CANCEL_PRINT macro on Moonraker, stop endpoint on PrusaLink, cancel command on OctoPrint.
    /// Print head stays at current position; heaters cool down after cancel.
    /// Use PauseAsync if you want to resume later.
    /// Requires backend to support print control capability.
    /// </remarks>
    public async Task<bool> CancelPrintAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;

            // Try print job control capability - calls CancelAsync which routes to backend-specific cancel
            return _capabilityFactory.TryGetControlOperationsClientTyped(backend, out ISupportsControlOperations? controlClient)
                && await controlClient!.CancelAsync(p.BackendUrl, p.Credential, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cancel print on printer {Id}", id);
            return false;
        }
    }

    /// <inheritdoc />
    public Task<BackendControlOutcome> ExecuteControlAsync(
        Guid id,
        BackendControlOperation operation,
        CancellationToken ct) => ExecuteControlCoreAsync(id, operation, null, ct);

    /// <inheritdoc />
    public Task<BackendControlOutcome> ExecuteQueuedAbortAsync(Guid id, long expectedPrinterRevision, CancellationToken ct) =>
        ExecuteControlCoreAsync(id, BackendControlOperation.Abort, expectedPrinterRevision, ct);

    /// <inheritdoc />
    public Task<BackendControlOutcome> ExecuteIncidentControlAsync(
        Guid id, BackendControlOperation operation, Func<Printer, Task<bool>> isCurrent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(isCurrent);
        if (operation is not (BackendControlOperation.Pause or BackendControlOperation.Resume or BackendControlOperation.Cancel))
        {
            throw new ArgumentOutOfRangeException(nameof(operation));
        }

        return ExecuteControlCoreAsync(id, operation, null, ct, isCurrent);
    }

    private async Task<BackendControlOutcome> ExecuteControlCoreAsync(
        Guid id,
        BackendControlOperation operation,
        long? expectedPrinterRevision,
        CancellationToken ct,
        Func<Printer, Task<bool>>? isCurrent = null)
    {
        // Bound lookup separately from delivery: a late read must never continue into CancelAsync.
        Printer? printer;
        ISupportsControlOperations? controlClient;
        try
        {
            Task<Printer?> lookup = FindByIdAsync(id, ct);
            printer = await (operation == BackendControlOperation.Abort ? lookup.WaitAsync(ct) : lookup).ConfigureAwait(false);
            if (printer is null)
            {
                return BackendControlOutcome.Rejected(
                    "printer_not_found",
                    "The printer was not found.");
            }

            if (expectedPrinterRevision is { } revision && (revision <= 0 || printer.Revision != revision))
            {
                return BackendControlOutcome.Rejected("abort_not_sent", "Printer changed before queued Abort delivery.");
            }

            if (!_capabilityFactory.TryGetControlOperationsClientTyped((PrinterBackend)printer.Backend, out controlClient))
            {
                return BackendControlOutcome.Rejected(
                    "control_unsupported",
                    "The printer backend does not support lifecycle control.");
            }
        }
        catch (Exception ex) when (operation == BackendControlOperation.Abort &&
            ex is OperationCanceledException or TimeoutException or System.Data.Common.DbException or IOException or HttpRequestException
                or PrinterControlException or PrinterBackendBusyException)
        {
            _logger.LogWarning(ex, "Printer lookup failed before Abort on {PrinterId}", id);
            return BackendControlOutcome.Rejected("abort_not_sent", "Printer lookup failed before delivery.");
        }

        if (operation == BackendControlOperation.Abort && ct.IsCancellationRequested)
        {
            return BackendControlOutcome.Rejected("abort_not_sent", "Abort cancelled before delivery.");
        }

        if (isCurrent is not null && !await isCurrent(printer).ConfigureAwait(false))
        {
            return BackendControlOutcome.Rejected("incident_changed", "The incident's active print changed before delivery.");
        }

        if (operation != BackendControlOperation.Abort)
        {
            ct.ThrowIfCancellationRequested();
        }

        try
        {
            if (controlClient is ISupportsControlOutcomes typedClient && operation != BackendControlOperation.EmergencyStop)
            {
                return operation switch
                {
                    BackendControlOperation.Pause =>
                        await typedClient.PauseWithOutcomeAsync(printer.BackendUrl, printer.Credential, ct).ConfigureAwait(false),
                    BackendControlOperation.Resume =>
                        await typedClient.ResumeWithOutcomeAsync(printer.BackendUrl, printer.Credential, ct).ConfigureAwait(false),
                    BackendControlOperation.Abort =>
                        await PrinterDirectControl.TrackSenderAsync(id, () => typedClient.CancelWithOutcomeAsync(printer.BackendUrl, printer.Credential, ct))
                            .WaitAsync(ct).ConfigureAwait(false),
                    BackendControlOperation.Cancel =>
                        await typedClient.CancelWithOutcomeAsync(printer.BackendUrl, printer.Credential, ct).ConfigureAwait(false),
                    _ => BackendControlOutcome.Rejected("control_unsupported", "The lifecycle operation is not supported."),
                };
            }

            bool accepted = operation switch
            {
                BackendControlOperation.Pause =>
                    await controlClient!.PauseAsync(
                        printer.BackendUrl,
                        printer.Credential,
                        ct).ConfigureAwait(false),
                BackendControlOperation.Resume =>
                    await controlClient!.ResumeAsync(
                        printer.BackendUrl,
                        printer.Credential,
                        ct).ConfigureAwait(false),
                BackendControlOperation.Abort =>
                    await PrinterDirectControl.TrackSenderAsync(id, () => controlClient!.CancelAsync(printer.BackendUrl, printer.Credential, ct))
                        .WaitAsync(ct).ConfigureAwait(false),
                BackendControlOperation.Cancel =>
                    await controlClient!.CancelAsync(
                        printer.BackendUrl,
                        printer.Credential,
                        ct).ConfigureAwait(false),
                BackendControlOperation.EmergencyStop =>
                    await EmergencyStopAsync(id, ct).ConfigureAwait(false),
                _ => false,
            };

            return accepted
                ? BackendControlOutcome.Accepted()
                : BackendControlOutcome.Unknown(
                    "The provider did not prove whether the lifecycle command was accepted.");
        }
        catch (PrinterBackendBusyException) when (isCurrent is not null)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Lifecycle command {Operation} produced an unknown outcome on printer {PrinterId}",
                operation,
                id);
            return BackendControlOutcome.Unknown(
                "The provider response was lost; backend reconciliation is required.");
        }
    }

    /// <summary>
    /// Immediately stops the printer through its backend's emergency capability.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if emergency stop succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// This is more aggressive than CancelPrintAsync.
    /// Use only in emergencies when normal cancel is insufficient.
    /// May require firmware restart after use.
    /// </remarks>
    public async Task<bool> EmergencyStopAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            ct.ThrowIfCancellationRequested();
            return client is ISupportsEmergencyStop emergency &&
                await emergency.EmergencyStopAsync(p.BackendUrl, p.Credential, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to emergency stop printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Reboots the printer's microcontroller (MCU).
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if restart command succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// Restarts the printer's main microcontroller (MCU).
    /// Requires backend to support control capability.
    /// Useful after firmware updates or to clear MCU errors.
    /// Connection may be temporarily lost during restart.
    /// API will be unavailable for a few seconds while MCU reboots.
    /// </remarks>
    public async Task<bool> FirmwareRestartAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsControlRestart controlRestart)
            {
                return await controlRestart.FirmwareRestartAsync(p.BackendUrl, ct).ConfigureAwait(false);
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to firmware restart printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Disables all stepper motors on the printer.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if disable command succeeded, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// Delegates motor control to the backend's semantic capability.
    /// Useful for manual bed leveling, nozzle cleaning, or manual adjustment when print is complete.
    /// Motors will be re-engaged with next movement command.
    /// Requires backend to support motor control.
    /// </remarks>
    public async Task<bool> DisableMotorsAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsMotorControl motors)
            {
                return await motors.DisableMotorsAsync(p.BackendUrl, p.Credential, ct).ConfigureAwait(false);
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to disable motors on printer {Id}", id);
            return false;
        }
    }

    /// <inheritdoc />
    public Task<bool> ExtrudeFilamentAsync(Guid id, double distanceMm, int feedrateMmPerMinute, CancellationToken ct) =>
        ExecuteBackendControlAsync<ISupportsExtrusionControl>(
            id,
            (client, printer, token) => client.ExtrudeAsync(printer.BackendUrl, distanceMm, feedrateMmPerMinute, printer.Credential, token),
            ct);

    /// <inheritdoc />
    public Task<bool> SaveZOffsetToFirmwareAsync(Guid id, decimal offsetMm, CancellationToken ct) =>
        ExecuteBackendControlAsync<ISupportsZOffsetCalibration>(
            id,
            (client, printer, token) => client.SaveZOffsetAsync(printer.BackendUrl, offsetMm, printer.Credential, token),
            ct);

    /// <inheritdoc />
    public Task<bool> SetFanSpeedAsync(Guid id, int speedPercent, CancellationToken ct) =>
        ExecuteBackendControlAsync<ISupportsFanControl>(
            id,
            (client, printer, token) => client.SetFanSpeedAsync(printer.BackendUrl, speedPercent, printer.Credential, token),
            ct);

    /// <inheritdoc />
    public Task<bool> SetSpeedFactorAsync(Guid id, double percent, CancellationToken ct)
    {
        if (!PrinterRuntimeFactorLimits.IsValid(percent))
        {
            throw new ArgumentOutOfRangeException(nameof(percent));
        }

        return ExecuteBackendControlAsync<ISupportsRuntimeFactorControl>(
            id,
            (client, printer, token) => client.SetSpeedFactorAsync(printer.BackendUrl, percent, printer.Credential, token),
            ct);
    }

    /// <inheritdoc />
    public Task<bool> SetFlowFactorAsync(Guid id, double percent, CancellationToken ct)
    {
        if (!PrinterRuntimeFactorLimits.IsValid(percent))
        {
            throw new ArgumentOutOfRangeException(nameof(percent));
        }

        return ExecuteBackendControlAsync<ISupportsRuntimeFactorControl>(
            id,
            (client, printer, token) => client.SetFlowFactorAsync(printer.BackendUrl, percent, printer.Credential, token),
            ct);
    }

    /// <inheritdoc />
    public IReadOnlyList<PrinterSensorDto> GetLiveSensors(Guid id)
    {
        // Control descriptors describe native targets, not proof of a fresh measured value.
        return _statusCache.GetSnapshot(id)?.Status.Sensors ?? [];
    }

    /// <inheritdoc />
    public Task<bool> SetSensorValueAsync(Guid id, string sensorId, PrinterSensorQuantity quantity, double value, CancellationToken ct) =>
        ExecuteBackendControlAsync<ISupportsSensorControl>(
            id,
            (client, printer, token) => client.SetSensorValueAsync(printer.BackendUrl, sensorId, quantity, value, printer.Credential, token),
            ct);

    /// <inheritdoc />
    public async Task<PrinterTemperatureHistoryDto?> GetTemperatureHistoryAsync(Guid id, CancellationToken ct)
    {
        Printer? printer = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (printer is null)
        {
            return null;
        }

        if (GetBackendClient((PrinterBackend)printer.Backend) is not ISupportsTemperatureHistory history)
        {
            return PrinterTemperatureHistoryDto.Empty;
        }

        try
        {
            return await history.GetTemperatureHistoryAsync(printer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // An unreachable or slow printer simply has no stored history to offer (the client's own timeout surfaces as a
            // cancellation); the chart keeps collecting live readings. Cancellation requested by the caller still propagates.
            _logger.LogWarning(ex, "Reading stored temperature history failed for printer {PrinterId}", id);
            return PrinterTemperatureHistoryDto.Empty;
        }
    }

    /// <inheritdoc />
    public Task<bool> TurnOffHeatersAsync(Guid id, CancellationToken ct) =>
        ExecuteBackendControlAsync<ISupportsHeaterShutdown>(
            id,
            (client, printer, token) => client.TurnOffHeatersAsync(printer.BackendUrl, printer.Credential, token),
            ct);

    /// <inheritdoc />
    public Task<bool> AdjustZOffsetAsync(Guid id, decimal offsetMm, CancellationToken ct) =>
        ExecuteBackendControlAsync<ISupportsZOffsetAdjustment>(
            id,
            (client, printer, token) => client.AdjustZOffsetAsync(printer.BackendUrl, offsetMm, printer.Credential, token),
            ct);

    /// <inheritdoc />
    public Task<bool> ExecuteMmuAsync(Guid id, MmuControlRequest request, CancellationToken ct) =>
        ExecuteBackendControlAsync<ISupportsMmuControl>(
            id,
            (client, printer, token) => client.ExecuteMmuAsync(printer.BackendUrl, request, printer.Credential, token),
            ct);

    private async Task<bool> ExecuteBackendControlAsync<TCapability>(
        Guid id,
        Func<TCapability, Printer, CancellationToken, Task<bool>> execute,
        CancellationToken ct)
        where TCapability : class
    {
        Printer? printer = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (printer is null)
        {
            _logger.LogWarning("Cannot execute printer control: printer {PrinterId} was not found", id);
            return false;
        }

        try
        {
            if (GetBackendClient((PrinterBackend)printer.Backend) is not TCapability capability)
            {
                _logger.LogWarning("Printer {PrinterId} backend does not implement {Capability}", id, typeof(TCapability).Name);
                return false;
            }

            return await execute(capability, printer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PrinterBackendRejectedException)
        {
            _logger.LogWarning(ex, "Backend control {Capability} failed for printer {PrinterId}", typeof(TCapability).Name, id);
            return false;
        }
    }

    /// <summary>
    /// Sends an arbitrary G-code command to the printer firmware.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="gcode">The G-code command string to execute (e.g., "LOAD_FILAMENT", "M600")</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if command sent successfully, false if printer not found or backend unavailable</returns>
    /// <remarks>
    /// Sends raw G-code to the printer via the backend's gcode execution capability.
    /// Used for Klipper macros (LOAD_FILAMENT, UNLOAD_FILAMENT) and standard G-code commands (M600).
    /// Requires backend to support ISupportsGcodeExecution capability.
    /// </remarks>
    public async Task<bool> SendGcodeAsync(Guid id, string gcode, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsGcodeExecution gcodeClient)
            {
                return await gcodeClient.SendGcodeAsync(p.BackendUrl, gcode, ct).ConfigureAwait(false);
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send G-code '{Gcode}' to printer {Id}", LogSanitizer.Sanitize(gcode), id);
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<PrintJobObjectListDto?> GetPrintJobObjectsAsync(Guid id, CancellationToken ct)
    {
        Printer? printer = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (printer == null)
        {
            return null;
        }

        var backend = (PrinterBackend)printer.Backend;
        IBackendClient client = GetBackendClient(backend);
        if (client is not ISupportsObjectExclusion objectExclusionClient)
        {
            return new PrintJobObjectListDto(id, null, Array.Empty<PrintJobObjectDto>());
        }

        Guid? runId = await GetActivePrintRunIdAsync(id, ct).ConfigureAwait(false);
        PrintJobObjectListDto? objects = await objectExclusionClient.GetCurrentJobObjectsAsync(printer.BackendUrl, printer.Credential, ct).ConfigureAwait(false);
        return objects is null
            ? new PrintJobObjectListDto(id, null, Array.Empty<PrintJobObjectDto>())
            : objects with
            {
                PrinterId = id,
                RunId = runId,
                PrintableArea = objects.Objects.Count == 0 ? null : PrintJobPlateAreaResolver.Resolve(printer, objects.Objects),
            };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Legacy jobs acquire a synthetic attempt on the first control command. Their job ID
    /// stays stable across that transition; a dispatched retry has its own attempt ID.
    /// </remarks>
    public Task<Guid?> GetActivePrintRunIdAsync(Guid id, CancellationToken ct) =>
        (from state in _db.PrinterDispatchStates.AsNoTracking()
         where state.PrinterId == id && state.ActiveJobId != null
         join attempt in _db.QueueDispatchAttempts on state.ActiveDispatchAttemptId equals attempt.Id into attempts
         from attempt in attempts.DefaultIfEmpty()
         select attempt != null && attempt.PrinterId == state.PrinterId && attempt.PrintJobId == state.ActiveJobId
             && attempt.StartPathKind != "ExternalControlOwnership" && attempt.StartPathKind != "LegacyControlOwnership"
             ? state.ActiveDispatchAttemptId
             : state.ActiveJobId).SingleOrDefaultAsync(ct);

    /// <inheritdoc/>
    public Task<CommandResult> ExcludePrintJobObjectAsync(Guid id, string objectName, CancellationToken ct) =>
        ExcludePrintJobObjectAsync(id, new ExcludePrintJobObjectRequest(objectName), ct);

    /// <inheritdoc/>
    public async Task<CommandResult> ExcludePrintJobObjectAsync(Guid id, ExcludePrintJobObjectRequest request, CancellationToken ct)
    {
        string objectName = request.Name;
        if (string.IsNullOrWhiteSpace(objectName))
        {
            return new CommandResult(false, "Object name is required.");
        }

        Printer? printer = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (printer == null)
        {
            return new CommandResult(false, $"Printer {id} not found");
        }

        try
        {
            var backend = (PrinterBackend)printer.Backend;
            IBackendClient client = GetBackendClient(backend);
            if (client is not ISupportsObjectExclusion objectExclusionClient)
            {
                return new CommandResult(false, $"Backend '{backend}' does not support object exclusion");
            }

            string url = printer.BackendUrl;

            PrintJobObjectListDto? currentObjects = await objectExclusionClient.GetJobObjectsForValidationAsync(url, printer.Credential, ct).ConfigureAwait(false);
            bool hasRunIdentity = request.JobName is not null || request.RunId.HasValue || request.JobStartTime.HasValue;
            if (hasRunIdentity &&
                (currentObjects is null || string.IsNullOrWhiteSpace(request.JobName) ||
                 !string.Equals(request.JobName, currentObjects.JobName, StringComparison.Ordinal) ||
                 !Nullable.Equals(request.JobStartTime, currentObjects.JobStartTime) ||
                 (!request.RunId.HasValue && !request.JobStartTime.HasValue) ||
                 request.RunId != await GetActivePrintRunIdAsync(id, ct).ConfigureAwait(false)))
            {
                return new PrintJobRunChangedResult();
            }

            if (currentObjects is null || string.IsNullOrWhiteSpace(currentObjects.JobName))
            {
                return new CommandResult(false, "No active printing job is available for object exclusion.");
            }

            PrintJobObjectDto? objectToExclude = currentObjects.Objects.FirstOrDefault(o => string.Equals(o.Name, objectName, StringComparison.Ordinal));
            if (objectToExclude is null)
            {
                return new CommandResult(false, $"Object '{objectName}' was not found in the current print job.");
            }

            if (objectToExclude.IsExcluded)
            {
                return new CommandResult(false, $"Object '{objectName}' is already excluded.");
            }

            bool result = await objectExclusionClient.ExcludeObjectAsync(url, objectName, ct).ConfigureAwait(false);
            return result
                ? new CommandResult(true, $"Object '{objectName}' skipped")
                : new CommandResult(false, "Printer rejected the object exclusion command");
        }
        catch (ArgumentException ex)
        {
            return new CommandResult(false, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to exclude object on printer {PName} ({Id})", printer.Name, id);
            return new CommandResult(false, $"Failed to exclude object: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public async Task<CommandResult> LoadFilamentAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return new CommandResult(false, $"Printer {id} not found");
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is not ISupportsFilamentControl filamentClient)
            {
                return new CommandResult(false, $"Backend '{backend}' does not support filament control");
            }

            bool result = await filamentClient.LoadFilamentAsync(p.BackendUrl, ct).ConfigureAwait(false);
            return result
                ? new CommandResult(true, "Filament load initiated")
                : new CommandResult(false, "Printer rejected the filament load command");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load filament on printer {PName} ({Id})", p.Name, id);
            return new CommandResult(false, $"Failed to load filament: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<double> GetMmuUnloadTemperatureAsync(Guid id, MmuControlRequest request, double minimumTemperatureC, CancellationToken ct)
    {
        Printer printer = await _unitOfWork.Printers.FindByIdWithToolheadsAsync(id, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Printer not found.");
        if (!double.IsFinite(minimumTemperatureC) || minimumTemperatureC <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumTemperatureC));
        }

        // QidiBox firmware gates are zero-based; persisted virtual toolheads are gate + 1.
        Toolhead? lane = request.Protocol switch
        {
            MmuControlProtocol.Qidibox when request.GateIndex is >= 0 and < 16 =>
                printer.Toolheads.FirstOrDefault(toolhead => toolhead.ToolheadType == ToolheadType.MmuGate && toolhead.Index == request.GateIndex + 1),
            MmuControlProtocol.Afc => printer.Toolheads.FirstOrDefault(toolhead =>
                toolhead.ToolheadType == ToolheadType.MmuGate && toolhead.Name == request.LaneName),
            _ => null,
        };
        int? spoolId = lane?.CurrentSpoolId;
        string? material = lane?.CurrentMaterial;

        // Never substitute the physical primary's spool for a different box gate.
        if (request.Protocol == MmuControlProtocol.Qidibox && request.GateIndex == 16)
        {
            Toolhead? rack = printer.Toolheads.FirstOrDefault(toolhead => toolhead.ToolheadType == ToolheadType.Physical);
            spoolId = rack?.CurrentSpoolId;
            material = rack?.CurrentMaterial ?? printer.CurrentMaterial;
        }

        double? temperature = null;
        try
        {
            using var lookupTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookupTimeout.CancelAfter(FallbackSpoolLookupTimeout);
            if (spoolId is int assignedSpool)
            {
                SpoolmanSpoolDto? spool = await _spoolmanService.GetSpoolByIdAsync(assignedSpool, lookupTimeout.Token).ConfigureAwait(false);
                material = spool?.Material ?? material;
                if (spool?.FilamentId is int filamentId)
                {
                    SpoolmanFilamentDto? filament = await _spoolmanService.GetFilamentByIdAsync(filamentId, lookupTimeout.Token).ConfigureAwait(false);
                    temperature = filament?.SettingsExtruderTemp;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to resolve MMU spool temperature for printer {PrinterId}; using material or safety minimum", id);
        }

        if (temperature is not > 0 || !double.IsFinite(temperature.Value))
        {
            var materials = await _db.FilamentTypes.AsNoTracking().Where(filament => filament.IsActive)
                .Select(filament => new { filament.Name, filament.DefaultHotendTemp }).ToListAsync(ct).ConfigureAwait(false);
            temperature = materials.FirstOrDefault(filament => string.Equals(filament.Name, material, StringComparison.OrdinalIgnoreCase))?.DefaultHotendTemp;
        }

        double target = temperature is > 0 && double.IsFinite(temperature.Value)
            ? Math.Max(minimumTemperatureC, temperature.Value) : minimumTemperatureC;
        Toolhead? physical = printer.Toolheads.FirstOrDefault(toolhead => toolhead.IsPrimary && toolhead.ToolheadType == ToolheadType.Physical)
            ?? printer.Toolheads.FirstOrDefault(toolhead => toolhead.ToolheadType == ToolheadType.Physical);
        int? hotendModelLimit = physical?.HotendModel?.MaxTemp;
        if (hotendModelLimit is null && physical?.HotendModelId is Guid hotendId)
        {
            hotendModelLimit = await _db.HotendModelDefinitions.AsNoTracking().Where(model => model.Id == hotendId)
                .Select(model => model.MaxTemp).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }

        int? nozzleModelLimit = physical?.NozzleModel?.MaxTemp;
        if (nozzleModelLimit is null && physical?.NozzleModelId is Guid nozzleId)
        {
            nozzleModelLimit = await _db.NozzleModelDefinitions.AsNoTracking().Where(model => model.Id == nozzleId)
                .Select(model => model.MaxTemp).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }

        int[] limits = new int?[]
        {
            physical?.HotendMaxTemperature, hotendModelLimit,
            physical?.NozzleMaxTemperature, nozzleModelLimit,
        }.Where(limit => limit is > 0).Select(limit => limit!.Value).ToArray();
        double maximum = limits.Length > 0 ? limits.Min() : 300;
        if (target > maximum)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumTemperatureC), "The filament unload temperature exceeds the installed hotend/nozzle temperature limit.");
        }

        return target;
    }

    /// <inheritdoc/>
    public async Task<FilamentUnloadResult> UnloadFilamentAsync(Guid id, int? toolheadIndex, CancellationToken ct)
    {
        Printer? p = await _unitOfWork.Printers.FindByIdWithToolheadsAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return new FilamentUnloadResult(
                false,
                $"Printer {id} not found",
                FailureKind: FilamentUnloadFailureKind.PrinterNotFound);
        }

        // Capture outgoing spool details BEFORE unload so we can return residual weight
        // even if the printer command later fails partway.
        //
        // Source of truth for the outgoing spool (in order):
        //   1. Explicit toolheadIndex → that lane's CurrentSpoolId (guided swap on
        //      multi-slot / MMU printers targets a specific gate; do NOT infer from
        //      the physical primary).
        //   2. Otherwise: the printer's active spool toolhead (PrinterLoadedSpoolResolver),
        //      falling back to the primary-first toolhead when it holds no spool.
        int? outgoingSpoolId;
        string? outgoingMaterial;

        if (toolheadIndex.HasValue)
        {
            Toolhead? targetLane = p.Toolheads?.FirstOrDefault(t => t.Index == toolheadIndex.Value);
            if (targetLane is null)
            {
                // B3: legacy single-tool T0 with no materialized Toolhead row carries no spool;
                // never resolve from a fabricated gate.
                if (toolheadIndex.Value == 0)
                {
                    outgoingSpoolId = null;
                    outgoingMaterial = p.CurrentMaterial;
                }
                else
                {
                    // An explicit, non-zero lane that does not exist is an invalid toolhead
                    // request → documented HTTP 400 (not a 404 "printer not found").
                    return new FilamentUnloadResult(
                        false,
                        $"Toolhead index {toolheadIndex.Value} not found on printer {p.Name}",
                        SpoolId: null,
                        Material: null,
                        ResidualWeightG: null,
                        FailureKind: FilamentUnloadFailureKind.InvalidToolhead);
                }
            }
            else
            {
                outgoingSpoolId = targetLane.CurrentSpoolId;
                outgoingMaterial = targetLane.CurrentMaterial;
            }
        }
        else
        {
            Toolhead? active = PrinterLoadedSpoolResolver.ResolveActiveSpoolToolhead(p.Toolheads);
            if (active?.CurrentSpoolId is null)
            {
                active = p.Toolheads?
                    .OrderByDescending(t => t.IsPrimary)
                    .ThenBy(t => t.Index)
                    .FirstOrDefault();
            }

            outgoingSpoolId = active?.CurrentSpoolId;
            outgoingMaterial = active?.CurrentMaterial;
        }

        double? residualWeightG = null;

        if (outgoingSpoolId is int spoolId)
        {
            try
            {
                SpoolmanSpoolDto? spool = await _spoolmanService.GetSpoolByIdAsync(spoolId, ct).ConfigureAwait(false);
                if (spool is not null)
                {
                    residualWeightG = spool.RemainingWeightG;
                    outgoingMaterial ??= spool.Material;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "UnloadFilamentAsync: Spoolman lookup for outgoing spool {SpoolId} on printer {PName} ({Id}) failed",
                    spoolId,
                    p.Name,
                    id);
            }
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is not ISupportsFilamentControl filamentClient)
            {
                return new FilamentUnloadResult(
                    false,
                    $"Backend '{backend}' does not support filament control",
                    outgoingSpoolId,
                    outgoingMaterial,
                    residualWeightG);
            }

            bool result = await filamentClient.UnloadFilamentAsync(p.BackendUrl, ct).ConfigureAwait(false);
            return new FilamentUnloadResult(
                result,
                result ? "Filament unload initiated" : "Printer rejected the filament unload command",
                outgoingSpoolId,
                outgoingMaterial,
                residualWeightG);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to unload filament on printer {PName} ({Id})", p.Name, id);
            return new FilamentUnloadResult(
                false,
                $"Failed to unload filament: {ex.Message}",
                outgoingSpoolId,
                outgoingMaterial,
                residualWeightG,
                FilamentUnloadFailureKind.OutcomeUnknown);
        }
    }

    /// <inheritdoc/>
    public async Task<CommandResult> ChangeFilamentAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return new CommandResult(false, $"Printer {id} not found");
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is not ISupportsFilamentControl filamentClient)
            {
                return new CommandResult(false, $"Backend '{backend}' does not support filament control");
            }

            bool result = await filamentClient.ChangeFilamentAsync(p.BackendUrl, ct).ConfigureAwait(false);
            return result
                ? new CommandResult(true, "Filament change initiated")
                : new CommandResult(false, "Printer rejected the filament change command");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to change filament on printer {PName} ({Id})", p.Name, id);
            return new CommandResult(false, $"Failed to change filament: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public async Task<CommandResult> SetActiveSpoolAsync(Guid id, int? spoolId, CancellationToken ct)
    {
        using SpoolBindingMutationGate.Lease? bindingLease = await EnterSpoolBindingAsync(spoolId, ct).ConfigureAwait(false);
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p is null)
        {
            return new CommandResult(false, $"Printer {id} not found");
        }

        string? bindingSource = IdentifyCentralBindingSource(bindingLease, p, spoolId);
        if (bindingLease?.DeletedWhileWaiting == true)
        {
            return new CommandResult(false, $"Spool {spoolId} was deleted while waiting to assign it");
        }

        // Toolheads are the single source of truth for the loaded spool; load them before any
        // mutation so the target toolhead is resolved from the persisted topology.
        await _db.Entry(p).Collection(x => x.Toolheads).LoadAsync(ct).ConfigureAwait(false);

        // Spool exclusivity: a spool may only be loaded on one printer farm-wide. Toolheads on
        // this printer are not considered conflicts (MMU topologies can mirror a gate's spool).
        if (spoolId.HasValue)
        {
            IReadOnlyList<Toolhead> holders = await _unitOfWork.Printers
                .FindToolheadsByCurrentSpoolIdAsync(spoolId.Value, ct)
                .ConfigureAwait(false);

            // Issue #3952: a holder must refer to the same spool, i.e. the same (source, id).
            // A binding stamped with another central source is a different spool. Legacy rows
            // with no recorded source keep the baseline numeric-ID exclusivity for central
            // operations (conservative: never let two printers silently share a spool), while a
            // native operation only conflicts with other unsourced (native/legacy) holders.
            Toolhead? conflicting = holders.FirstOrDefault(t =>
                t.PrinterId != id
                && (t.CurrentSpoolSource is null
                    || string.Equals(t.CurrentSpoolSource, bindingSource, StringComparison.Ordinal)));
            if (conflicting is not null)
            {
                string conflictName = conflicting.Printer?.Name ?? conflicting.PrinterId.ToString();
                _logger.LogWarning(
                    "SetActiveSpoolAsync: Spool {SpoolId} is already assigned to printer {ConflictName} ({ConflictId})",
                    spoolId, conflictName, conflicting.PrinterId);
                return new CommandResult(
                    false,
                    $"Spool {spoolId} is already loaded on printer \"{conflictName}\". Unload it there first.");
            }
        }

        try
        {
            PrinterSpoolInfoDto? spoolInfo = spoolId.HasValue
                ? await BuildDbSpoolInfoAsync(p, spoolId, ct).ConfigureAwait(false)
                : null;

            // Write the assignment to the printer's active spool toolhead (the sole filament
            // source, else the primary). A printer without toolheads gets its default primary
            // toolhead materialized so the spool has somewhere to live.
            Toolhead? toolhead = PrinterLoadedSpoolResolver.ResolveActiveSpoolToolhead(p.Toolheads);
            if (toolhead is null && spoolId.HasValue)
            {
                toolhead = StagePrimaryToolhead(p);
            }

            if (toolhead is not null)
            {
                toolhead.CurrentSpoolId = spoolId;
                toolhead.CurrentSpoolSource = bindingSource;
                toolhead.CurrentMaterial = spoolInfo?.Material;
                toolhead.CurrentFilamentColor = spoolInfo?.ColorHex;
                toolhead.UpdatedAt = DateTime.UtcNow;
                MarkSpoolBindingForWrite(toolhead);

                // Spool bind/clear is operational state, not hardware configuration: it must not
                // bump ConfigurationRevision, which fences bed-clear acknowledgements.
                _ = ClearSupersededPrimarySpool(p, toolhead);
            }

            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            // If backend supports native Spoolman, also sync to the printer
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is ISupportsSpoolman spoolmanClient)
            {
                try
                {
                    bool synced = await spoolmanClient.SetSpoolmanActiveSpoolAsync(p.ServerUrl, spoolId, ct)
                        .ConfigureAwait(false);

                    if (!synced)
                    {
                        _logger.LogWarning(
                            "SetActiveSpoolAsync: Backend sync failed for printer {PName} ({Id}), but DB assignment succeeded",
                            p.Name, id);
                    }
                }
                catch (Exception ex)
                {
                    // Non-fatal: DB assignment is the source of truth
                    _logger.LogWarning(
                        ex,
                        "SetActiveSpoolAsync: Failed to sync spool to backend for printer {PName} ({Id})",
                        p.Name, id);
                }
            }

            // Broadcast spool change to connected clients immediately
            await _broadcaster.BroadcastSpoolChangeAsync(id, spoolInfo, ct).ConfigureAwait(false);

            // #709 item 5: coverage may have changed (bound spool differs, so
            // remaining / classification changes).
            if (_coverageBroadcaster is not null)
            {
                await _coverageBroadcaster.BroadcastPrinterChangedAsync(
                    id,
                    Farm.Infrastructure.Services.Spoolman.FilamentCoverageChangeReasons.SpoolBinding,
                    ct).ConfigureAwait(false);
            }

            return new CommandResult(true, spoolId.HasValue ? $"Active spool set to {spoolId}" : "Active spool cleared");
        }
        catch (Exception ex)
        {
            string action = spoolId.HasValue ? $"set active spool to {spoolId}" : "clear active spool";
            _logger.LogError(ex, "SetActiveSpoolAsync: Exception while attempting to {Action} on printer {PName} ({Id})", action, p.Name, id);
            return new CommandResult(false, $"Failed to {action}: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SpoolmanSpoolDto>?> ListPrinterSpoolsAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p is null)
        {
            return null;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is not ISupportsSpoolman spoolmanClient)
            {
                return null;
            }

            string? json = await spoolmanClient.GetSpoolmanSpoolsAsync(p.ServerUrl, ct).ConfigureAwait(false);
            return SpoolmanJsonParser.ParseSpools(json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ListPrinterSpoolsAsync: Exception fetching spools for printer {PName} ({Id})", p.Name, id);
            return null;
        }
    }

    /// <inheritdoc/>
    public Task<CommandResult> SetToolheadSpoolAsync(Guid id, int toolheadIndex, int spoolId, CancellationToken ct) =>
        SetToolheadSpoolAsync(id, toolheadIndex, spoolId, null, SpoolBindPolicy.Direct, ct);

    /// <inheritdoc/>
    public async Task<CommandResult> SetToolheadSpoolAsync(
        Guid id,
        int toolheadIndex,
        int spoolId,
        FilamentSwapOverrideContext? overrideAudit,
        SpoolBindPolicy policy,
        CancellationToken ct)
    {
        using SpoolBindingMutationGate.Lease? bindingLease = await EnterSpoolBindingAsync(spoolId, ct).ConfigureAwait(false);

        // Load printer with toolheads collection
        Printer? p = await _unitOfWork.Printers
            .FindByIdWithToolheadsAsync(id, ct)
            .ConfigureAwait(false);

        if (p is null)
        {
            return new CommandResult(false, $"Printer {id} not found");
        }

        // Bounds check: reject toolhead indices outside safe range
        if (toolheadIndex < 0 || toolheadIndex > MaxToolheadIndex)
        {
            _logger.LogWarning(
                "SetToolheadSpoolAsync: Toolhead index {Index} out of bounds [0, {Max}] for printer {PName} ({Id})",
                toolheadIndex, MaxToolheadIndex, p.Name, id);
            return new CommandResult(false, $"Toolhead index {toolheadIndex} is out of bounds (max: {MaxToolheadIndex})");
        }

        // Defence-in-depth: spoolId 0 (and negatives) mean "release this slot" to
        // callers, never "bind spool 0". Reject here so a stray zero can't slip
        // through and persist as a bogus CurrentSpoolId = 0 binding; callers must
        // use ClearToolheadSpoolAsync to release a slot.
        if (spoolId <= 0)
        {
            _logger.LogWarning(
                "SetToolheadSpoolAsync: rejected non-positive spoolId {SpoolId} for toolhead T{Index} on printer {PName} ({Id}); use clear-spool to release a slot",
                spoolId, toolheadIndex, p.Name, id);
            return new CommandResult(false, $"Spool id {spoolId} is invalid; use the clear-spool endpoint to release toolhead T{toolheadIndex}");
        }

        string? bindingSource = IdentifyCentralBindingSource(bindingLease, p, spoolId);
        if (bindingLease?.DeletedWhileWaiting == true)
        {
            return new CommandResult(false, $"Spool {spoolId} was deleted while waiting to assign it");
        }

        // Find the toolhead by index
        Toolhead? toolhead = p.Toolheads.FirstOrDefault(t => t.Index == toolheadIndex);

        // H-3: natural idempotency backstop. Re-binding the SAME spool to the SAME
        // (printer, toolhead) slot is a no-op, so short-circuit BEFORE any spool
        // re-resolution, UpdatedAt churn, override-audit staging, SaveChanges, or
        // coverage broadcast. This gives spool-bind the same durable natural-idempotency
        // backstop that adjust (OperationKey) and harvest (HarvestedAt + snapshot) already
        // own, so a re-delivered bind — an Idempotency-Key retry while the replay flag is
        // off or transitioning, or a staleness-reclaimed retry — cannot produce a duplicate
        // FilamentSwapOverride audit row or a spurious state change. Returns 200
        // (CommandResult success) with the existing binding unchanged.
        // Issue #3952: "same spool" means the same (source, id) pair. A numeric ID from a
        // different central server, or a legacy row with no recorded source, is a real bind.
        bool alreadyBoundToRequestedSpool = toolhead is not null
            && toolhead.CurrentSpoolId == spoolId
            && string.Equals(toolhead.CurrentSpoolSource, bindingSource, StringComparison.Ordinal);

        if (alreadyBoundToRequestedSpool)
        {
            _logger.LogInformation(
                "SetToolheadSpoolAsync: spool {SpoolId} already bound to toolhead T{Index} on printer {PName} ({Id}); returning existing binding unchanged (idempotent no-op re-bind)",
                spoolId, toolheadIndex, p.Name, id);
            return new CommandResult(true, $"Spool {spoolId} already assigned to toolhead T{toolheadIndex}");
        }

        bool previousMultiMaterial = p.MultiMaterial;
        List<Toolhead> stagedGates = [];
        Toolhead? existingToolhead = toolhead;
        int? previousToolheadSpoolId = existingToolhead?.CurrentSpoolId;
        string? previousToolheadSource = existingToolhead?.CurrentSpoolSource;
        string? previousToolheadMaterial = existingToolhead?.CurrentMaterial;
        string? previousToolheadColor = existingToolhead?.CurrentFilamentColor;
        DateTime? previousToolheadUpdatedAt = existingToolhead?.UpdatedAt;
        FilamentSwapOverride? stagedOverride = null;
        SupersededPrimarySpool? clearedPrimary = null;
        try
        {
            // C1/C3: resolve before mutating tracked topology. A guided null or lookup
            // exception therefore cannot leave a promotion or newly tracked gates behind.
            SpoolBindingResolution resolution = await ResolveToolheadSpoolAsync(
                p,
                spoolId,
                policy,
                ct).ConfigureAwait(false);
            SpoolmanSpoolDto? spool = resolution.Spool;

            if (policy == SpoolBindPolicy.Guided && spool is null)
            {
                _logger.LogWarning(
                    "SetToolheadSpoolAsync: guided bind aborted — spool {SpoolId} unresolved at commit time for toolhead T{Index} on printer {PName} ({Id}); no gate/bind/audit persisted",
                    spoolId, toolheadIndex, p.Name, id);
                return new CommandResult(
                    false,
                    BuildGuidedResolutionFailureMessage(spoolId, resolution.FailureReason));
            }

            if (toolhead is null && toolheadIndex == 0)
            {
                // B3: legacy single-tool T0 with no materialized Toolhead row → materialize the
                // physical primary toolhead (never a fake MMU gate) and bind the spool to it.
                Toolhead primary = StagePrimaryToolhead(p);
                stagedGates = [primary];
                toolhead = primary;
            }
            else if (toolhead is null)
            {
                if (!p.MultiMaterial && toolheadIndex > 0 && HasConfirmedMmuSignal(p))
                {
                    _logger.LogInformation(
                        "SetToolheadSpoolAsync: Promoting printer {PName} ({Id}) to MultiMaterial=true (requested toolhead T{Index})",
                        p.Name, id, toolheadIndex);
                    p.MultiMaterial = true;
                    _ = PerToolAttributionCapability.Refresh(p);
                }

                if (p.MultiMaterial)
                {
                    int gateCount = Math.Max(4, toolheadIndex);
                    stagedGates = await CreateMmuVirtualToolheadsAsync(p, gateCount, ct).ConfigureAwait(false);
                    if (stagedGates.Count > 0)
                    {
                        _unitOfWork.Printers.AddToolheads(stagedGates);
                    }

                    toolhead = stagedGates.FirstOrDefault(t => t.Index == toolheadIndex)
                               ?? p.Toolheads.FirstOrDefault(t => t.Index == toolheadIndex);
                }
            }

            if (toolhead is null)
            {
                RestoreStagedToolheadBinding(
                    p,
                    previousMultiMaterial,
                    stagedGates,
                    existingToolhead,
                    previousToolheadSpoolId,
                    previousToolheadSource,
                    previousToolheadMaterial,
                    previousToolheadColor,
                    previousToolheadUpdatedAt,
                    stagedOverride);
                return new CommandResult(false, $"Toolhead with index {toolheadIndex} not found on printer \"{p.Name}\"");
            }

            toolhead.CurrentSpoolId = spoolId;
            toolhead.CurrentSpoolSource = bindingSource;
            toolhead.CurrentMaterial = spool?.Material ?? null;
            toolhead.CurrentFilamentColor = spool?.ColorHex ?? null;
            toolhead.UpdatedAt = DateTime.UtcNow;
            MarkSpoolBindingForWrite(toolhead);
            clearedPrimary = ClearSupersededPrimarySpool(p, toolhead);

            // Spool binding is operational state; topology changes (staged gates) still bump
            // ConfigurationRevision via AppDbContext, but a bind must not fence bed-clear acks.
            stagedOverride = StageOverrideAudit(
                overrideAudit,
                id,
                toolheadIndex,
                spoolId,
                spool?.Material);
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException ex) when (stagedGates.Count > 0)
        {
            // A concurrent request already won the race to create the same gate and advanced
            // the printer's RowVersion. Treat this as a topology conflict identical to a
            // unique-constraint violation: the losing request must retry.
            RestoreStagedToolheadBinding(
                p,
                previousMultiMaterial,
                stagedGates,
                existingToolhead,
                previousToolheadSpoolId,
                previousToolheadSource,
                previousToolheadMaterial,
                previousToolheadColor,
                previousToolheadUpdatedAt,
                stagedOverride);
            RestoreSupersededPrimarySpool(clearedPrimary);
            _logger.LogWarning(
                ex,
                "SetToolheadSpoolAsync: concurrent gate materialization conflict (concurrency) for printer {Id} toolhead T{Index}",
                id,
                toolheadIndex);
            return new ToolheadSpoolBindResult(
                false,
                $"Toolhead T{toolheadIndex} was created by another request; retry the spool assignment",
                ToolheadSpoolBindFailureKind.TopologyConflict);
        }
        catch (DbUpdateException ex) when (
            stagedGates.Count > 0
            && IsToolheadPrinterIndexUniqueViolation(ex))
        {
            RestoreStagedToolheadBinding(
                p,
                previousMultiMaterial,
                stagedGates,
                existingToolhead,
                previousToolheadSpoolId,
                previousToolheadSource,
                previousToolheadMaterial,
                previousToolheadColor,
                previousToolheadUpdatedAt,
                stagedOverride);
            RestoreSupersededPrimarySpool(clearedPrimary);
            _logger.LogWarning(
                ex,
                "SetToolheadSpoolAsync: concurrent gate materialization conflict for printer {Id} toolhead T{Index}",
                id,
                toolheadIndex);
            return new ToolheadSpoolBindResult(
                false,
                $"Toolhead T{toolheadIndex} was created by another request; retry the spool assignment",
                ToolheadSpoolBindFailureKind.TopologyConflict);
        }
        catch (Exception ex)
        {
            RestoreStagedToolheadBinding(
                p,
                previousMultiMaterial,
                stagedGates,
                existingToolhead,
                previousToolheadSpoolId,
                previousToolheadSource,
                previousToolheadMaterial,
                previousToolheadColor,
                previousToolheadUpdatedAt,
                stagedOverride);
            RestoreSupersededPrimarySpool(clearedPrimary);
            _logger.LogError(
                ex,
                "SetToolheadSpoolAsync: Exception assigning spool {SpoolId} to toolhead T{Index} on printer {PName} ({Id})",
                spoolId, toolheadIndex, p.Name, id);
            return new CommandResult(false, $"Failed to assign spool: {ex.Message}");
        }

        _logger.LogInformation(
            "SetToolheadSpoolAsync: Assigned spool {SpoolId} to toolhead T{Index} on printer {PName} ({Id})",
            spoolId, toolheadIndex, p.Name, id);

        await BroadcastSpoolBindingCoverageAsync(id, ct).ConfigureAwait(false);
        return new CommandResult(true, $"Spool {spoolId} assigned to toolhead T{toolheadIndex}");
    }

    /// <summary>
    /// Stages a durable guided-swap override audit record on the shared unit of work so it
    /// commits atomically with the pending spool binding. No-op when no override context is
    /// supplied (issue #710, B6).
    /// </summary>
    private FilamentSwapOverride? StageOverrideAudit(
        FilamentSwapOverrideContext? ctx,
        Guid printerId,
        int toolheadIndex,
        int spoolId,
        string? commitTimeScannedMaterial)
    {
        if (ctx is null)
        {
            return null;
        }

        var audit = new FilamentSwapOverride
        {
            Id = Guid.NewGuid(),
            PrinterId = printerId,
            ToolheadIndex = toolheadIndex,
            SpoolId = spoolId,
            UserId = ctx.UserId,
            UserName = ctx.UserName,
            Reason = ctx.Reason,
            ExpectedMaterial = ctx.ExpectedMaterial,
            ScannedMaterial = commitTimeScannedMaterial,
            AffectedJobIdsJson = JsonSerializer.Serialize(ctx.AffectedJobIds ?? Array.Empty<Guid>()),
            CreatedAtUtc = DateTime.UtcNow,
        };
        _unitOfWork.FilamentSwapOverrides.Add(audit);
        return audit;
    }

    /// <summary>
    /// Stages the default physical primary toolhead (T0, "Extruder 1") for a printer that has no
    /// materialized T0 row, so a loaded spool always has a toolhead to live on. Mirrors the
    /// default toolhead created for new printers.
    /// </summary>
    private Toolhead StagePrimaryToolhead(Printer printer)
    {
        Toolhead primary = new()
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder 1",
            Index = 0,
            IsPrimary = !printer.Toolheads.Any(t => t.IsPrimary),
            ToolheadType = ToolheadType.Physical,
            UpdatedAt = DateTime.UtcNow,
        };
        printer.Toolheads.Add(primary);
        _unitOfWork.Printers.AddToolheads([primary]);
        return primary;
    }

    private async Task<SpoolBindingMutationGate.Lease?> EnterSpoolBindingAsync(int? spoolId, CancellationToken ct)
    {
        return spoolBindingMutationGate is not null && spoolId is > 0
            ? await spoolBindingMutationGate.EnterAsync(null, spoolId.Value, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Captures, once per bind operation, the normalized central Spoolman source the spool ID is
    /// resolved against (issue #3952). Native/Moonraker binds and clears have no central source.
    /// The same value keys the mutation-gate lease and is stamped on the toolhead binding.
    /// </summary>
    private string? IdentifyCentralBindingSource(SpoolBindingMutationGate.Lease? lease, Printer printer, int? spoolId)
    {
        string? source = null;
        if (spoolId is > 0 && printer.Backend != (int)PrinterBackend.Moonraker)
        {
            try
            {
                source = SpoolBindingMutationGate.NormalizeSource(_spoolmanService.GetConfig()?.BaseUrl);
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException)
            {
                // An unusable central URL leaves the binding unsourced, so it is never auto-cleared.
                source = null;
            }
        }

        if (lease is not null)
        {
            lease.Source = source;
        }

        return source;
    }

    private void MarkSpoolBindingForWrite(Toolhead toolhead)
    {
        var entry = _db.Entry(toolhead);
        if (entry.State is EntityState.Unchanged or EntityState.Modified)
        {
            // A concurrent cleanup may have cleared the binding since this row was read, so
            // write the full tuple even when it looks unchanged to the change tracker.
            entry.Property(t => t.CurrentSpoolId).IsModified = true;
            entry.Property(t => t.CurrentSpoolSource).IsModified = true;
            entry.Property(t => t.CurrentMaterial).IsModified = true;
            entry.Property(t => t.CurrentFilamentColor).IsModified = true;
        }
    }

    private void RestoreStagedToolheadBinding(
        Printer printer,
        bool previousMultiMaterial,
        IReadOnlyCollection<Toolhead> stagedGates,
        Toolhead? existingToolhead,
        int? previousSpoolId,
        string? previousSource,
        string? previousMaterial,
        string? previousColor,
        DateTime? previousUpdatedAt,
        FilamentSwapOverride? stagedAudit)
    {
        foreach (Toolhead gate in stagedGates)
        {
            printer.Toolheads.Remove(gate);
            _db.Entry(gate).State = EntityState.Detached;
        }

        printer.MultiMaterial = previousMultiMaterial;
        _ = PerToolAttributionCapability.Refresh(printer);
        _db.Entry(printer).Property(p => p.MultiMaterial).IsModified = false;

        if (existingToolhead is not null && previousUpdatedAt.HasValue)
        {
            existingToolhead.CurrentSpoolId = previousSpoolId;
            existingToolhead.CurrentSpoolSource = previousSource;
            existingToolhead.CurrentMaterial = previousMaterial;
            existingToolhead.CurrentFilamentColor = previousColor;
            existingToolhead.UpdatedAt = previousUpdatedAt.Value;

            _db.Entry(existingToolhead).Property(t => t.CurrentSpoolId).IsModified = false;
            _db.Entry(existingToolhead).Property(t => t.CurrentSpoolSource).IsModified = false;
            _db.Entry(existingToolhead).Property(t => t.CurrentMaterial).IsModified = false;
            _db.Entry(existingToolhead).Property(t => t.CurrentFilamentColor).IsModified = false;
            _db.Entry(existingToolhead).Property(t => t.UpdatedAt).IsModified = false;
        }

        DetachStagedAudit(stagedAudit);
    }

    private sealed record SupersededPrimarySpool(Toolhead Primary, int SpoolId, string? Source, DateTime UpdatedAt);

    /// <summary>
    /// On a printer whose sole filament source is not the primary toolhead (e.g. a single-gate MMU),
    /// the non-source primary may still hold a migrated legacy printer spool that
    /// <see cref="PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(IEnumerable{Toolhead})"/> falls back
    /// to. Any bind, clear, unload, or swap on that sole source supersedes it, so it is cleared to keep
    /// it from resurfacing (#3947). When several sources exist the primary is itself the active spool
    /// toolhead and its binding is kept. Material/color are kept because their provenance cannot be
    /// distinguished from the spool's.
    /// </summary>
    private static SupersededPrimarySpool? ClearSupersededPrimarySpool(Printer printer, Toolhead mutated)
    {
        if (printer.Toolheads is not { Count: > 0 } toolheads
            || !ReferenceEquals(PrinterLoadedSpoolResolver.ResolveActiveSpoolToolhead(toolheads), mutated))
        {
            return null;
        }

        Toolhead? stalePrimary = toolheads
            .FirstOrDefault(t => t.IsPrimary && !ReferenceEquals(t, mutated) && t.CurrentSpoolId is not null);
        if (stalePrimary is null || ToolheadIndexMapper.IsFilamentSource(stalePrimary, toolheads))
        {
            return null;
        }

        SupersededPrimarySpool previous = new(
            stalePrimary, stalePrimary.CurrentSpoolId!.Value, stalePrimary.CurrentSpoolSource, stalePrimary.UpdatedAt);
        stalePrimary.CurrentSpoolId = null;
        stalePrimary.CurrentSpoolSource = null;
        stalePrimary.UpdatedAt = mutated.UpdatedAt;
        return previous;
    }

    private void RestoreSupersededPrimarySpool(SupersededPrimarySpool? previous)
    {
        if (previous is null)
        {
            return;
        }

        previous.Primary.CurrentSpoolId = previous.SpoolId;
        previous.Primary.CurrentSpoolSource = previous.Source;
        previous.Primary.UpdatedAt = previous.UpdatedAt;
        _db.Entry(previous.Primary).Property(t => t.CurrentSpoolId).IsModified = false;
        _db.Entry(previous.Primary).Property(t => t.CurrentSpoolSource).IsModified = false;
        _db.Entry(previous.Primary).Property(t => t.UpdatedAt).IsModified = false;
    }

    private void DetachStagedAudit(FilamentSwapOverride? stagedAudit)
    {
        if (stagedAudit is not null)
        {
            _db.Entry(stagedAudit).State = EntityState.Detached;
        }
    }

    private async Task BroadcastSpoolBindingCoverageAsync(Guid printerId, CancellationToken ct)
    {
        if (_coverageBroadcaster is null)
        {
            return;
        }

        try
        {
            await _coverageBroadcaster.BroadcastPrinterChangedAsync(
                printerId,
                Farm.Infrastructure.Services.Spoolman.FilamentCoverageChangeReasons.SpoolBinding,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "SetToolheadSpoolAsync: spool binding committed for printer {PrinterId}, but coverage notification failed",
                printerId);
        }
    }

    private async Task<SpoolBindingResolution> ResolveToolheadSpoolAsync(
        Printer printer,
        int spoolId,
        SpoolBindPolicy policy,
        CancellationToken ct)
    {
        if (policy == SpoolBindPolicy.Direct)
        {
            SpoolmanSpoolDto? directSpool = await _spoolmanService
                .GetSpoolByIdAsync(spoolId, ct)
                .ConfigureAwait(false);
            return new SpoolBindingResolution(directSpool, null);
        }

        FilamentCoverageSpoolSnapshot snapshot = await _spoolResolver
            .ResolveSpoolAsync(printer, spoolId, ct)
            .ConfigureAwait(false);
        return new SpoolBindingResolution(snapshot.Spool, snapshot.ErrorReason);
    }

    private static string BuildGuidedResolutionFailureMessage(int spoolId, string? failureReason) =>
        failureReason is null
            ? $"Spool {spoolId} could not be resolved at commit time"
            : $"Spool {spoolId} could not be resolved at commit time ({failureReason})";

    private sealed record SpoolBindingResolution(
        SpoolmanSpoolDto? Spool,
        string? FailureReason);

    private static bool IsToolheadPrinterIndexUniqueViolation(DbUpdateException ex)
    {
        string fullMessage = ex.ToString();
        bool identifiesCanonicalIndex =
            fullMessage.Contains(ToolheadPrinterIndexUniqueIndexName, StringComparison.OrdinalIgnoreCase)
            || (fullMessage.Contains("Toolheads.PrinterId", StringComparison.OrdinalIgnoreCase)
                && fullMessage.Contains("Toolheads.Index", StringComparison.OrdinalIgnoreCase));
        if (!identifiesCanonicalIndex)
        {
            return false;
        }

        return fullMessage.Contains("unique", StringComparison.OrdinalIgnoreCase)
            || fullMessage.Contains("duplicate", StringComparison.OrdinalIgnoreCase)
            || fullMessage.Contains("23505", StringComparison.Ordinal)
            || fullMessage.Contains("2601", StringComparison.Ordinal)
            || fullMessage.Contains("2627", StringComparison.Ordinal)
            || fullMessage.Contains("SQLite Error 19", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public async Task<CommandResult> ClearToolheadSpoolAsync(Guid id, int toolheadIndex, CancellationToken ct)
    {
        // Load printer with toolheads collection
        Printer? p = await _unitOfWork.Printers
            .FindByIdWithToolheadsAsync(id, ct)
            .ConfigureAwait(false);

        if (p is null)
        {
            return new CommandResult(false, $"Printer {id} not found");
        }

        // Bounds check: reject toolhead indices outside safe range
        if (toolheadIndex < 0 || toolheadIndex > MaxToolheadIndex)
        {
            _logger.LogWarning(
                "ClearToolheadSpoolAsync: Toolhead index {Index} out of bounds [0, {Max}] for printer {PName} ({Id})",
                toolheadIndex, MaxToolheadIndex, p.Name, id);
            return new CommandResult(false, $"Toolhead index {toolheadIndex} is out of bounds (max: {MaxToolheadIndex})");
        }

        // Find the toolhead by index
        Toolhead? toolhead = p.Toolheads.FirstOrDefault(t => t.Index == toolheadIndex);

        bool previousMultiMaterial = p.MultiMaterial;

        // Auto-create MMU gates when the toolhead doesn't exist.
        if (toolhead is null)
        {
            if (!p.MultiMaterial && toolheadIndex > 0 && HasConfirmedMmuSignal(p))
            {
                _logger.LogInformation(
                    "ClearToolheadSpoolAsync: Promoting printer {PName} ({Id}) to MultiMaterial=true (requested toolhead T{Index})",
                    p.Name, id, toolheadIndex);
                p.MultiMaterial = true;
                _ = PerToolAttributionCapability.Refresh(p);
            }

            if (p.MultiMaterial)
            {
                int gateCount = Math.Max(4, toolheadIndex);
                List<Toolhead> stagedGates = await CreateMmuVirtualToolheadsAsync(p, gateCount, ct).ConfigureAwait(false);
                if (stagedGates.Count > 0)
                {
                    try
                    {
                        _unitOfWork.Printers.AddToolheads(stagedGates);
                        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
                    }
                    catch (DbUpdateConcurrencyException ex)
                    {
                        // A concurrent request already won the race to create the same gate(s)
                        // and advanced the printer's RowVersion — identical topology conflict to
                        // a unique-constraint violation below; the losing request must retry.
                        RestoreStagedToolheadBinding(
                            p, previousMultiMaterial, stagedGates, null, null, null, null, null, null, null);
                        _logger.LogWarning(
                            ex,
                            "ClearToolheadSpoolAsync: concurrent gate materialization conflict (concurrency) for printer {Id} toolhead T{Index}",
                            id, toolheadIndex);
                        return new CommandResult(
                            false,
                            $"Toolhead T{toolheadIndex} was created by another request; retry clearing the spool");
                    }
                    catch (DbUpdateException ex) when (IsToolheadPrinterIndexUniqueViolation(ex))
                    {
                        RestoreStagedToolheadBinding(
                            p, previousMultiMaterial, stagedGates, null, null, null, null, null, null, null);
                        _logger.LogWarning(
                            ex,
                            "ClearToolheadSpoolAsync: concurrent gate materialization conflict for printer {Id} toolhead T{Index}",
                            id, toolheadIndex);
                        return new CommandResult(
                            false,
                            $"Toolhead T{toolheadIndex} was created by another request; retry clearing the spool");
                    }
                }

                toolhead = stagedGates.FirstOrDefault(t => t.Index == toolheadIndex)
                           ?? p.Toolheads.FirstOrDefault(t => t.Index == toolheadIndex);
            }
        }

        if (toolhead is null)
        {
            if (p.MultiMaterial != previousMultiMaterial)
            {
                // Gate creation was declined (e.g. the printer already carries >1 persisted
                // physical toolheads, which is the residual toolchanger defense inside
                // CreateMmuVirtualToolheads) after this call already flipped MultiMaterial to
                // true in memory. Revert it so the promotion cannot leak into a later
                // SaveChangesAsync on the shared scoped DbContext (issue #1600).
                p.MultiMaterial = previousMultiMaterial;
                _ = PerToolAttributionCapability.Refresh(p);
                _db.Entry(p).Property(pr => pr.MultiMaterial).IsModified = false;
            }

            return new CommandResult(false, $"Toolhead with index {toolheadIndex} not found on printer \"{p.Name}\"");
        }

        try
        {
            // Clear spool assignment
            toolhead.CurrentSpoolId = null;
            toolhead.CurrentSpoolSource = null;
            toolhead.CurrentMaterial = null;
            toolhead.CurrentFilamentColor = null;
            toolhead.UpdatedAt = DateTime.UtcNow;
            _ = ClearSupersededPrimarySpool(p, toolhead);

            // Clearing a spool is operational state and must not fence bed-clear acks.
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            _logger.LogInformation(
                "ClearToolheadSpoolAsync: Cleared spool from toolhead T{Index} on printer {PName} ({Id})",
                toolheadIndex, p.Name, id);

            // #709 item 5: clearing a toolhead spool changes coverage
            // (previously covered slot may now be Unknown/no-spool-assigned).
            if (_coverageBroadcaster is not null)
            {
                await _coverageBroadcaster.BroadcastPrinterChangedAsync(
                    id,
                    Farm.Infrastructure.Services.Spoolman.FilamentCoverageChangeReasons.SpoolBinding,
                    ct).ConfigureAwait(false);
            }

            return new CommandResult(true, $"Spool cleared from toolhead T{toolheadIndex}");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "ClearToolheadSpoolAsync: Exception clearing spool from toolhead T{Index} on printer {PName} ({Id})",
                toolheadIndex, p.Name, id);
            return new CommandResult(false, $"Failed to clear spool: {ex.Message}");
        }
    }

    private const int MaxMmuGateCount = 16;

    /// <inheritdoc/>
    public Task<CommandResult> EnsureMmuToolheadsAsync(Guid id, CancellationToken ct) =>
        EnsureMmuToolheadsAsync(id, 0, ct);

    /// <inheritdoc/>
    public async Task<CommandResult> EnsureMmuToolheadsAsync(Guid id, int minGateCount, CancellationToken ct)
    {
        Printer? p = await _unitOfWork.Printers
            .FindByIdWithToolheadsAsync(id, ct)
            .ConfigureAwait(false);

        if (p is null)
        {
            return new CommandResult(false, $"Printer {id} not found");
        }

        if (!p.MultiMaterial)
        {
            return new CommandResult(true, "Printer is not multi-material; no MMU gates needed");
        }

        const int maxAttempts = 2;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            int existingGates = p.Toolheads.Count(t => t.ToolheadType == ToolheadType.MmuGate);
            int targetGateCount = Math.Max(Math.Max(4, existingGates), Math.Min(minGateCount, MaxMmuGateCount));
            List<Toolhead> gates = await CreateMmuVirtualToolheadsAsync(p, targetGateCount, ct).ConfigureAwait(false);
            if (gates.Count == 0)
            {
                return new CommandResult(true, $"Printer already has {existingGates} MMU gate(s)");
            }

            _unitOfWork.Printers.AddToolheads(gates);
            try
            {
                await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
                return new CommandResult(true, $"Created {gates.Count} MMU gate(s) for printer \"{p.Name}\"");
            }
            catch (DbUpdateException ex) when (
                ex is DbUpdateConcurrencyException ||
                Repositories.Tasks.EfUserTaskRepository.IsUniqueConstraintViolation(ex))
            {
                // A concurrent repair (startup backfill vs. an explicit ensure request, or two API
                // replicas) can commit the same (PrinterId, Index) gate between our read and our
                // save. Depending on statement order that surfaces either as a unique violation or
                // as a Printer revision conflict (adding a toolhead advances the parent revision).
                // The failed save rolled back, so stop tracking the stale printer graph (including
                // our losing inserts) and let the database decide whether the repair is already done.
                Guid printerId = p.Id;
                string printerName = p.Name;
                DetachPrinterGraph(p, gates);

                List<int> persistedGateIndexList = await _db.Toolheads
                    .AsNoTracking()
                    .Where(t => t.PrinterId == printerId && t.ToolheadType == ToolheadType.MmuGate)
                    .Select(t => t.Index)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                HashSet<int> persistedGateIndexes = [.. persistedGateIndexList];
                bool repairedConcurrently = gates.All(gate => persistedGateIndexes.Contains(gate.Index));
                if (repairedConcurrently)
                {
                    _logger.LogInformation(
                        "EnsureMmuToolheads: MMU gates for printer {PName} ({Id}) were created concurrently; skipping duplicate insert",
                        LogSanitizer.Sanitize(printerName),
                        printerId);
                    return new CommandResult(true, $"MMU gates for printer \"{printerName}\" were already repaired concurrently");
                }

                if (attempt >= maxAttempts)
                {
                    throw;
                }

                // An unrelated printer edit won the revision race; retry against fresh state.
                _logger.LogInformation(
                    ex,
                    "EnsureMmuToolheads: save conflict for printer {PName} ({Id}) left gates missing; retrying",
                    LogSanitizer.Sanitize(printerName),
                    printerId);

                Printer? refreshed = await _unitOfWork.Printers
                    .FindByIdWithToolheadsAsync(printerId, ct)
                    .ConfigureAwait(false);
                if (refreshed is null)
                {
                    return new CommandResult(false, $"Printer {printerId} not found");
                }

                p = refreshed;
            }
        }

        throw new InvalidOperationException("EnsureMmuToolheads retry loop exited without a result");
    }

    private void DetachPrinterGraph(Printer printer, IEnumerable<Toolhead> losingGates)
    {
        foreach (Toolhead gate in losingGates)
        {
            _db.Entry(gate).State = EntityState.Detached;
        }

        foreach (Toolhead toolhead in printer.Toolheads.ToList())
        {
            _db.Entry(toolhead).State = EntityState.Detached;
        }

        _db.Entry(printer).State = EntityState.Detached;
    }

    /// <inheritdoc/>
    public async Task<int> RepairMissingMmuGatesAsync(CancellationToken ct)
    {
        List<Guid> printerIds = await _db.Printers
            .AsNoTracking()
            .Where(p => p.MultiMaterial)
            .Select(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        int repaired = 0;
        foreach (Guid printerId in printerIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                CommandResult result = await EnsureMmuToolheadsAsync(printerId, ct).ConfigureAwait(false);
                if (result.Success)
                {
                    repaired++;
                }
                else
                {
                    _logger.LogWarning(
                        "RepairMissingMmuGates: repair for printer {Id} reported failure: {Message}",
                        printerId,
                        LogSanitizer.Sanitize(result.Message));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Drop this printer's unsaved inserts so they are not replayed by the next save.
                _db.ChangeTracker.Clear();
                _logger.LogError(ex, "RepairMissingMmuGates: repair failed for printer {Id}", printerId);
            }
        }

        return repaired;
    }

    /// <inheritdoc />
    public async Task SyncMmuToolheadsOnEntityAsync(
        Printer printer,
        bool wasMultiMaterial,
        int mmuGateCount = 4,
        CancellationToken ct = default)
    {
        if (!wasMultiMaterial && printer.MultiMaterial)
        {
            // MultiMaterial enabled → create MmuGate toolheads
            await SyncMmuVirtualToolheadsAsync(printer, mmuGateCount, ct).ConfigureAwait(false);
        }
        else if (wasMultiMaterial && !printer.MultiMaterial)
        {
            // MultiMaterial disabled → remove MmuGate toolheads
            List<Toolhead> gatesToRemove = printer.Toolheads
                .Where(t => t.ToolheadType == ToolheadType.MmuGate)
                .ToList();

            HashSet<Guid> gateIds = [.. gatesToRemove.Select(gate => gate.Id)];
            List<FilamentFallbackGroup> affectedGroups = gateIds.Count == 0
                ? []
                : await _db.FilamentFallbackGroups
                    .Include(group => group.Members)
                    .Where(group => group.Members.Any(member => gateIds.Contains(member.ToolheadId)))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

            int removedMemberships = 0;
            int removedGroups = 0;
            foreach (FilamentFallbackGroup group in affectedGroups)
            {
                List<FilamentFallbackGroupMember> membershipsToRemove = group.Members
                    .Where(member => gateIds.Contains(member.ToolheadId))
                    .ToList();

                _db.FilamentFallbackGroupMembers.RemoveRange(membershipsToRemove);
                foreach (FilamentFallbackGroupMember membership in membershipsToRemove)
                {
                    _ = group.Members.Remove(membership);
                }

                removedMemberships += membershipsToRemove.Count;
                if (group.Members.Count < 2)
                {
                    _ = _db.FilamentFallbackGroups.Remove(group);
                    removedGroups++;
                }
            }

            foreach (Toolhead gate in gatesToRemove)
            {
                _ = printer.Toolheads.Remove(gate);
            }

            if (removedMemberships > 0)
            {
                _logger.LogInformation(
                    "SyncMmuToolheadsOnEntityAsync: Removed {MembershipCount} fallback membership(s) and {GroupCount} under-populated group(s) for printer {PName} ({Id})",
                    removedMemberships,
                    removedGroups,
                    LogSanitizer.Sanitize(printer.Name),
                    printer.Id);
            }

            if (gatesToRemove.Count > 0)
            {
                _logger.LogInformation(
                    "SyncMmuToolheadsOnEntityAsync: Removed {GateCount} MMU gate(s) from printer {PName} ({Id})",
                    gatesToRemove.Count, LogSanitizer.Sanitize(printer.Name), printer.Id);
            }
        }

        _ = PerToolAttributionCapability.Refresh(printer);
    }

    /// <summary>
    /// Synchronizes MMU virtual toolheads by creating gates and adding them directly to the
    /// DbContext via the repository (not the navigation collection) to avoid unnecessarily
    /// marking the parent Printer as Modified.
    /// </summary>
    private async Task SyncMmuVirtualToolheadsAsync(Printer printer, int mmuGateCount, CancellationToken ct)
    {
        List<Toolhead> gates = await CreateMmuVirtualToolheadsAsync(printer, mmuGateCount, ct).ConfigureAwait(false);
        if (gates.Count > 0)
        {
            _unitOfWork.Printers.AddToolheads(gates);
        }
    }

    /// <summary>
    /// True when there is a positive, explicit signal that this printer actually has genuine
    /// MMU/AMS hardware — as opposed to merely lacking evidence that it is a toolchanger.
    /// </summary>
    /// <remarks>
    /// Toolchangers (e.g. Snapmaker U1, Prusa XL) must never be promoted to
    /// <see cref="Printer.MultiMaterial"/> purely because one of their real physical toolhead
    /// indices has not yet been materialized as a <see cref="Toolhead"/> row: an absent T1 row
    /// is not evidence of an AMS, it is just discovery/sync that hasn't caught up yet. Gating on
    /// the *absence* of &gt;1 persisted physical toolheads (the old defense inside
    /// <see cref="CreateMmuVirtualToolheadsAsync"/>) is order-dependent — it only catches a
    /// toolchanger once a second physical toolhead has already been persisted — so callers must
    /// require one of these confirmed-positive signals before treating an unmaterialized
    /// toolhead index &gt; 0 as an MMU gate request (issue #1600).
    /// </remarks>
    private static bool HasConfirmedMmuSignal(Printer printer) =>
        printer.HasMmu == true
        || printer.Toolheads.Any(t => t.ToolheadType == ToolheadType.MmuGate);

    /// <summary>
    /// Creates MMU virtual toolhead entities for a multi-material printer.
    /// Returns the created gates WITHOUT adding them to the printer's navigation collection.
    /// </summary>
    /// <remarks>
    /// When the Printer was loaded from DB (Unchanged state), adding children via the navigation
    /// collection triggers a RowVersion concurrency check on the Printer UPDATE. To avoid this,
    /// callers for existing printers should use the repository's AddToolheads method
    /// to add gates directly to the DbContext instead.
    /// </remarks>
    private async Task<List<Toolhead>> CreateMmuVirtualToolheadsAsync(Printer printer, int mmuGateCount, CancellationToken ct)
    {
        if (!printer.MultiMaterial)
        {
            return [];
        }

        int physicalToolheadCount = printer.Toolheads.Count(t => t.ToolheadType == ToolheadType.Physical);
        if (physicalToolheadCount > 1)
        {
            return [];
        }

        // Additive gap-fill: only create indices that don't already have a persisted gate.
        // A partial gate set (e.g. 3 persisted gates while the printer's live hardware
        // reports 4) must be able to grow to cover the requested/live count without
        // renumbering or re-binding gates that already exist.
        HashSet<int> existingGateIndices = [.. printer.Toolheads
            .Where(t => t.ToolheadType == ToolheadType.MmuGate)
            .Select(t => t.Index)];

        Toolhead? primaryToolhead = printer.Toolheads.FirstOrDefault(t => t.ToolheadType == ToolheadType.Physical && t.IsPrimary)
                                    ?? printer.Toolheads.FirstOrDefault(t => t.ToolheadType == ToolheadType.Physical);

        var gates = new List<Toolhead>();

        // Indices 1..mmuGateCount: T0 is the physical hotend, T1..Tn are AMS gates.
        for (int i = 1; i <= mmuGateCount; i++)
        {
            if (existingGateIndices.Contains(i))
            {
                continue;
            }

            gates.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = $"Gate {i}",
                Index = i,
                ToolheadType = ToolheadType.MmuGate,
                IsPrimary = false,
                HotendModelId = primaryToolhead?.HotendModelId,
                ExtruderModelId = primaryToolhead?.ExtruderModelId,
                ToolheadModelDefId = primaryToolhead?.ToolheadModelDefId,
                NozzleModelId = primaryToolhead?.NozzleModelId,
                NozzleDiameter = primaryToolhead?.NozzleDiameter,
                SupportedMaterials = primaryToolhead?.SupportedMaterials,
                UpdatedAt = DateTime.UtcNow
            });
        }

        if (gates.Count > 0)
        {
            // Gates copy the primary's stored diameter; when that is unset, fall back to the
            // copied nozzle model so a new gate never starts without a diameter.
            _ = await SeedToolheadNozzleDiametersAsync(gates, ct).ConfigureAwait(false);

            _logger.LogInformation(
                "CreateMmuVirtualToolheads: Created {GateCount} MMU gate(s) (indices {Indices}) for printer {PName} ({Id})",
                gates.Count,
                string.Join(",", gates.Select(g => g.Index)),
                LogSanitizer.Sanitize(printer.Name),
                printer.Id);
        }

        return gates;
    }

    /// <summary>
    /// Seeds each new toolhead's stored nozzle diameter from its nozzle model when no explicit
    /// value was provided. Model values are creation-time defaults only; afterwards the stored
    /// per-printer value is authoritative and is never re-derived from the model.
    /// </summary>
    private async Task<int> SeedToolheadNozzleDiametersAsync(
        IEnumerable<Toolhead> toolheads,
        CancellationToken ct,
        HashSet<Guid>? excludedToolheadIds = null)
    {
        List<Toolhead> unseeded = [.. toolheads.Where(t =>
            t.NozzleDiameter is null
            && t.NozzleModelId is not null
            && excludedToolheadIds?.Contains(t.Id) is not true)];
        if (unseeded.Count == 0)
        {
            return 0;
        }

        List<Guid> modelIds = [.. unseeded.Select(t => t.NozzleModelId!.Value).Distinct()];
        Dictionary<Guid, double> diameters = await _db.NozzleModelDefinitions
            .AsNoTracking()
            .Where(n => modelIds.Contains(n.Id) && n.Diameter > 0)
            .ToDictionaryAsync(n => n.Id, n => n.Diameter, ct);

        int seeded = 0;
        foreach (Toolhead toolhead in unseeded.Where(t => diameters.ContainsKey(t.NozzleModelId!.Value)))
        {
            toolhead.NozzleDiameter = diameters[toolhead.NozzleModelId!.Value];
            toolhead.UpdatedAt = DateTime.UtcNow;
            seeded++;
        }

        return seeded;
    }

    /// <summary>
    /// Starts printing a gcode file that exists on the printer's storage.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="filename">Filename of gcode file on printer (backend-specific path format)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if print started successfully, false if backend unavailable or file not found</returns>
    /// <exception cref="KeyNotFoundException">Thrown when printer not found</exception>
    /// <exception cref="NotSupportedException">Thrown when backend does not support print management capability</exception>
    /// <remarks>
    /// Requires backend to implement IPrintManagementCapability interface.
    /// File must already exist on printer's storage (uploaded via backend or SD card).
    /// Filename format varies by backend (Moonraker: "gcodes/file.gcode", PrusaLink: "file.gcode").
    /// </remarks>
    public async Task<bool> StartPrintFromFileAsync(Guid id, string filename, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;

            // Try start print capability
            return _capabilityFactory.TryGetStartPrintClientTyped(backend, out ISupportsStartPrint? startPrintClient)
                && await startPrintClient!.StartPrintAsync(p.BackendUrl, filename, p.Credential, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start print from file {Filename} on printer {Id}", LogSanitizer.Sanitize(filename), id);
            return false;
        }
    }

    /// <summary>
    /// Deletes a gcode file from the printer's storage.
    /// </summary>
    /// <remarks>Legacy backend seam only; catalog and HTTP deletion must use
    /// IPrinterFileDeleteService so they cannot bypass consent or the send boundary.</remarks>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="filename">Filename of gcode file to delete (backend-specific path format)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if file deletion succeeded, false if not currently supported</returns>
    public async Task<bool> DeletePrinterFileAsync(Guid id, string filename, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        var backend = (PrinterBackend)p.Backend;
        return _capabilityFactory.TryGetFileDeleteClientTyped(
            backend,
            out ISupportsFileDelete? deleteClient)
                && await deleteClient!.DeleteFileAsync(
                    p.BackendUrl,
                    filename,
                    p.Credential,
                    ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Enables camera for a printer.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if camera was enabled, false if not currently supported</returns>
    /// <remarks>
    /// Camera enable/disable is not supported by printer firmware APIs (Moonraker, PrusaLink,
    /// OctoPrint, SDCP). These firmwares provide camera stream URLs and snapshots but have no
    /// concept of toggling cameras on/off at runtime. Most users run cameras via external
    /// systems (mjpg-streamer, crowsnest) that are outside PrintFarmer's control.
    /// See .squad/decisions/inbox/ for full architecture analysis.
    /// </remarks>
    public async Task<bool> EnableCameraAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        // Camera enable/disable is not supported by printer firmware APIs
        return false;
    }

    /// <summary>
    /// Disables camera for a printer.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if camera was disabled, false if not currently supported</returns>
    /// <remarks>
    /// Camera enable/disable is not supported by printer firmware APIs.
    /// Delegates to EnableCameraAsync (both return false). See EnableCameraAsync remarks.
    /// </remarks>
    public Task<bool> DisableCameraAsync(Guid id, CancellationToken ct)
    {
        // Delegate to EnableCameraAsync as they have identical implementation
        // Both are placeholder methods pending capability interface implementation
        return EnableCameraAsync(id, ct);
    }

    /// <summary>
    /// Uploads a gcode file to the printer's storage.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="filename">Desired filename on printer storage (backend-specific path format)</param>
    /// <param name="stream">File stream to upload</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>True if upload succeeded, false if backend unavailable or unsupported</returns>
    /// <remarks>
    /// Requires backend to support file upload capability.
    /// Filename format varies by backend (Moonraker: "gcodes/file.gcode", PrusaLink: "file.gcode").
    /// Stream should be open and readable; method will not close the stream.
    /// Large files may take several seconds to upload depending on network speed.
    /// </remarks>
    public async Task<bool> UploadGcodeAsync(Guid id, string filename, Stream stream, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return false;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            return _capabilityFactory.TryGetFileUploadClientTyped(backend, out ISupportsFileUpload? uploadClient)
                && await uploadClient!.UploadGcodeAsync(p.BackendUrl, filename, stream, p.Credential, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to upload file to printer {Id}", id);
            return false;
        }
    }

    /// <summary>
    /// Uploads a gcode file to the printer and starts printing it in a single backend operation.
    /// </summary>
    public async Task<UploadAndPrintResult> UploadAndStartPrintAsync(Guid id, string filename, Stream stream, IProgress<UploadAndPrintStage>? progress = null, CancellationToken ct = default)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p is null)
        {
            return UploadAndPrintResult.FailedBeforeStart(
                UploadAndPrintStage.Uploading,
                "Printer not found");
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            if (!_capabilityFactory.TryGetUploadAndPrintClientTyped(backend, out ISupportsUploadAndPrint? client))
            {
                return UploadAndPrintResult.FailedBeforeStart(
                    UploadAndPrintStage.Uploading,
                    "Backend does not support upload and print");
            }

            return await client!.UploadAndStartPrintAsync(p.BackendUrl, filename, stream, p.Credential, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Failed to upload and start print on printer {Id}; exception type {ExceptionType}",
                id,
                ex.GetType().Name);
            return UploadAndPrintResult.Unknown(
                UploadAndPrintStage.Uploading,
                "The printer could not start the dispatched job.");
        }
    }

    /// <summary>
    /// Retrieves the list of gcode files stored on the printer.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Array of PrinterFileDto objects representing files on printer storage, or empty array if none found</returns>
    /// <remarks>
    /// Requires backend to support file list capability.
    /// Returns empty array if printer not found, backend unavailable, or no files present.
    /// File paths and formats vary by backend (Moonraker: "gcodes/", PrusaLink: flat structure).
    /// File information includes name, size, modification timestamp, and thumbnail URL (if available).
    /// Backend implementations are responsible for retrieving complete metadata including thumbnails.
    /// </remarks>
    public async Task<PrinterFileDto[]> GetFileListAsync(Guid id, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return Array.Empty<PrinterFileDto>();
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            // Check if backend supports file list
            if (client is not ISupportsFileList fileListClient)
            {
                return Array.Empty<PrinterFileDto>();
            }

            string baseUrl = p.BackendUrl;

            // Get file list with standardized PrinterFileInfo objects
            // Backend clients are responsible for retrieving thumbnails and converting timestamps to Unix format
            List<PrinterFileInfo> fileInfos = await fileListClient.GetFileListAsync(baseUrl, p.Credential, ct).ConfigureAwait(false);

            if (fileInfos.Count == 0)
            {
                return Array.Empty<PrinterFileDto>();
            }

            // Simply convert PrinterFileInfo to PrinterFileDto - backend has already provided all metadata.
            // ThumbnailUrl is rewritten to a same-origin, authenticated proxy URL rather than
            // forwarding the backend's (potentially internal-only) ThumbnailUrl/base URL directly
            // to the browser. See issue #1650.
            return fileInfos
                .Select(f => new PrinterFileDto(
                    f.Name,
                    BuildFileThumbnailProxyUrl(p.Id, f.ThumbnailPath),
                    f.Modified,
                    f.Size))
                .ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get file list for printer {Id}", id);
            return Array.Empty<PrinterFileDto>();
        }
    }

    /// <summary>
    /// Downloads a gcode file from the printer's storage.
    /// </summary>
    /// <param name="id">Unique printer identifier (GUID)</param>
    /// <param name="filename">Filename of gcode file to download (backend-specific path format)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Byte array containing file contents, or null if download failed or not supported</returns>
    /// <remarks>
    /// Requires backend to support file download capability.
    /// Returns null if printer not found, backend unavailable, or file not found.
    /// File path format varies by backend (Moonraker: "gcodes/file.gcode", PrusaLink: "file.gcode").
    /// Downloaded file contents are returned as byte array in memory.
    /// Suitable for small to medium files; large files may consume significant memory.
    /// </remarks>
    public async Task<byte[]?> DownloadPrinterFileAsync(Guid id, string filename, CancellationToken ct)
    {
        Printer? p = await FindByIdAsync(id, ct).ConfigureAwait(false);
        if (p == null)
        {
            return null;
        }

        try
        {
            var backend = (PrinterBackend)p.Backend;
            IBackendClient client = GetBackendClient(backend);

            // Check if backend supports file download
            if (client is not ISupportsFileDownload downloadClient)
            {
                _logger.LogWarning("Backend {Backend} does not support file downloads", backend);
                return null;
            }

            string baseUrl = p.BackendUrl;

            // Download the file
            byte[]? fileContent = await downloadClient.DownloadFileAsync(baseUrl, filename, ct).ConfigureAwait(false);
            return fileContent;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to download file {Filename} from printer {Id}", LogSanitizer.Sanitize(filename), id);
            return null;
        }
    }

    /// <summary>
    /// Resolves printer hostname to IP address and normalizes URLs for API access.
    /// </summary>
    /// <param name="serverUrl">Server URL with hostname (e.g., "http://printername.local:7125")</param>
    /// <param name="backend">Backend type (Moonraker, PrusaLink, OctoPrint, or SDCP)</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>ResolveHostnameResponse containing normalized URL, resolved IP, and base URL with IP</returns>
    /// <remarks>
    /// Performs DNS resolution of hostname to IPv4 address.
    /// Adds ".local" suffix if hostname is not an IP (mDNS/Bonjour support).
    /// Returns both URL variants: original hostname-based and IP-based.
    /// Gracefully handles resolution failures; returns original URL if DNS fails.
    /// Port information should be handled separately via BackendPort field.
    /// </remarks>
    public async Task<ResolveHostnameResponse> ResolveHostnameAsync(string serverUrl, PrinterBackend backend, CancellationToken ct)
    {
        // Normalize the input: ensure scheme and remove port (port is stored separately in BackendPort)
        Uri uri = new(serverUrl);

        // Prusa Connect Local addresses a single device by path (/api/v1/devices/{uuid}); keep it.
        string preservedPath = backend == PrinterBackend.PrusaConnectLocal
            ? uri.AbsolutePath.TrimEnd('/')
            : string.Empty;
        string normalizedInputUrl = $"{uri.Scheme}://{uri.Host}{preservedPath}";

        // Parse ServerUrl to resolve hostname and extract IP
        string? resolvedIp = null;
        string resolvedBase = normalizedInputUrl;
        try
        {
            if (!IPAddress.TryParse(uri.Host, out _))
            {
                string hostToResolve = EnsureLocalSuffix(uri.Host);
                IPAddress[] addresses = await System.Net.Dns.GetHostAddressesAsync(hostToResolve, ct).ConfigureAwait(false);
                IPAddress? firstIp = Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork) ?? (addresses.Length > 0 ? addresses[0] : null);
                if (firstIp is not null)
                {
                    UriBuilder ub = new(uri) { Host = firstIp.ToString() };
                    if (backend == PrinterBackend.PrusaConnectLocal)
                    {
                        ub.Path = preservedPath;
                        ub.Query = string.Empty;
                        ub.Fragment = string.Empty;
                    }

                    resolvedBase = ub.Uri.ToString().TrimEnd('/');
                    resolvedIp = firstIp.ToString();
                }
            }
            else
            {
                resolvedIp = uri.Host;
            }
        }
        catch
        {
        }

        // Port is managed separately via BackendPort field
        return new ResolveHostnameResponse(normalizedInputUrl, resolvedIp, resolvedBase);
    }

    /// <summary>
    /// Extracts thumbnail URL from gcode file metadata.
    /// </summary>
    /// <param name="metadata">Metadata dictionary from gcode file (contains thumbnail paths)</param>
    /// <param name="printerServerUrl">Base server URL for constructing absolute thumbnail URL</param>
    /// <returns>Absolute thumbnail URL if found, or null if no thumbnail available</returns>
    /// <remarks>
    /// Searches metadata for common thumbnail keys: "thumbnail", "thumbnails", "gcode_thumbnail".
    /// Supports both string and JSON array thumbnail formats.
    /// For arrays, selects the largest thumbnail by resolution (width × height).
    /// Combines relative path with server base URL to create absolute URL.
    /// Returns null if metadata is null, no thumbnail found, or all thumbnails empty.
    /// </remarks>
    public string? ExtractThumbnailUrl(Dictionary<string, object> metadata, string printerServerUrl)
    {
        if (metadata == null)
        {
            return null;
        }

        string[] thumbnailKeys = new[] { "thumbnail", "thumbnails", "gcode_thumbnail" };

        foreach (string? key in thumbnailKeys)
        {
            if (metadata.TryGetValue(key, out object? thumbnailValue))
            {
                if (thumbnailValue is string thumbnailStr && !string.IsNullOrEmpty(thumbnailStr))
                {
                    return UrlNormalizer.CombineUrlSmart(printerServerUrl, $"/server/files/gcodes/{thumbnailStr}");
                }

                if (thumbnailValue is JsonElement jsonElement && jsonElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    List<JsonElement> array = jsonElement.EnumerateArray().ToList();
                    if (array.Count > 0)
                    {
                        if (array[0].ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            string? thumbnailPath = array[0].GetString();
                            if (!string.IsNullOrEmpty(thumbnailPath))
                            {
                                return UrlNormalizer.CombineUrlSmart(printerServerUrl, $"/server/files/gcodes/{thumbnailPath}");
                            }
                        }
                        else if (array[0].ValueKind == System.Text.Json.JsonValueKind.Object)
                        {
                            JsonElement thumbnailObj = array
                                .Where(t => t.TryGetProperty("relative_path", out _))
                                .OrderByDescending(t =>
                                {
                                    int width = t.TryGetProperty("width", out JsonElement w) ? w.GetInt32() : 0;
                                    int height = t.TryGetProperty("height", out JsonElement h) ? h.GetInt32() : 0;
                                    return width * height;
                                })
                                .FirstOrDefault();

                            if (thumbnailObj.ValueKind == System.Text.Json.JsonValueKind.Object && thumbnailObj.TryGetProperty("relative_path", out JsonElement relativePathProp))
                            {
                                string? relativePath = relativePathProp.GetString();
                                if (!string.IsNullOrEmpty(relativePath))
                                {
                                    return UrlNormalizer.CombineUrlSmart(printerServerUrl, $"/server/files/gcodes/{relativePath}");
                                }
                            }
                        }
                    }
                }
            }
        }

        return null;
    }

    private static string EnsureLocalSuffix(string host)
    {
        return string.IsNullOrWhiteSpace(host)
            ? host
            : IPAddress.TryParse(host, out _) ?
            host :
            host.Contains('.', StringComparison.Ordinal) ? host : host + ".local";
    }

    /// <summary>
    /// Creates multiple printers in bulk with configurable duplicate handling.
    /// </summary>
    /// <param name="printers">Array of printer DTOs to create</param>
    /// <param name="duplicateHandling">Duplicate handling strategy: "skip" (default), "overwrite", or "error"</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Object containing counts (imported, skipped, failures) and detailed result array with status per printer</returns>
    /// <remarks>
    /// Processes printers sequentially to avoid DbContext concurrency issues.
    /// Duplicate detection is based on IP address extracted from ServerUrl.
    /// Duplicate handling modes:
    /// - "skip": Skips duplicate printers and continues with next
    /// - "overwrite": Removes existing printer with same IP and creates new one
    /// - "error": Treats duplicates as errors and stops processing that printer
    /// Broadcasts progress updates via SignalR for each printer.
    /// Camera discovery deferred to next status poll to avoid threading issues.
    /// Returns comprehensive error details for failed printers.
    /// </remarks>
    public async Task<object> BulkCreatePrintersAsync(CreatePrinterFromDiscoveryDto[] printers, string duplicateHandling = "skip", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(printers);

        List<PrinterDto> createdPrinters = [];
        Dictionary<int, string> errorResults = new Dictionary<int, string>();
        int skippedCount = 0;
        List<dynamic> results = [];

        // Process each printer sequentially to avoid DbContext concurrency issues
        for (int i = 0; i < printers.Length; i++)
        {
            try
            {
                CreatePrinterFromDiscoveryDto printerDto = printers[i];
                if (!PrinterClientUrl.IsSafeInput(printerDto.ServerUrl))
                {
                    throw new ArgumentException("Server URL must be an HTTP/HTTPS URL without embedded credentials.");
                }

                string status = "Imported";
                string? reason = null;
                PrinterDto? createdDto = null;

                // Check for duplicates by IP address
                Printer? existingByIp = await FindByServerUrlAsync(printerDto.ServerUrl, ct);
                if (existingByIp != null)
                {
                    if ((duplicateHandling ?? "skip") == "skip")
                    {
                        _logger.LogInformation(
                            "[BulkCreate] Skipping duplicate printer: {PrinterDtoName} ({ExistingPrinterId})",
                            printerDto.Name,
                            existingByIp.Id);
                        skippedCount++;
                        status = "Skipped";
                        reason = $"Printer with ServerUrl {existingByIp.ServerUrl} already exists";
                    }
                    else if ((duplicateHandling ?? "skip") == "overwrite")
                    {
                        _logger.LogInformation(
                            "[BulkCreate] Removing duplicate printer: {ExistingByIpName} ({ExistingPrinterId})",
                            existingByIp.Name,
                            existingByIp.Id);
                        await RemoveAsync(existingByIp, ct);
                        await SaveChangesAsync(ct);

                        // Load a fresh copy of the CSV printer data (not the one we're removing)
                        // This avoids EF Core tracking conflicts when creating the new printer
                        createdDto = await CreatePrinterFromDtoAsync(printerDto, ct);
                        await SaveChangesAsync(ct);
                        createdPrinters.Add(createdDto);
                        _logger.LogInformation("[BulkCreate] Successfully created printer: {CreatedDtoName}", createdDto.Name);
                    }
                    else if ((duplicateHandling ?? "skip") == "error")
                    {
                        status = "Failed";
                        reason = $"Printer with ServerUrl {existingByIp.ServerUrl} already exists";
                        errorResults[i] = reason;
                    }
                }
                else
                {
                    // Create the printer
                    createdDto = await CreatePrinterFromDtoAsync(printerDto, ct);
                    await SaveChangesAsync(ct);
                    createdPrinters.Add(createdDto);
                    _logger.LogInformation("[BulkCreate] Successfully created printer: {CreatedDtoName}", createdDto.Name);
                }

                // Build result with status info
                var result = new
                {
                    index = i,
                    name = printerDto.Name,
                    status = status,
                    id = createdDto?.Id,
                    reason = reason
                };
                results.Add(result);

                // Broadcast import progress update to all connected clients
                await _broadcaster.BroadcastPrinterImportProgressAsync(result, ct);

                // Camera discovery for imported printers is queued by CreatePrinterFromDtoAsync via
                // IPrinterCameraSyncTrigger (#3328) and runs on the camera sync service's own scope.
            }
            catch (Exception ex)
            {
                string errorMessage;

                // Try to extract meaningful error from database exceptions
                if (ex.Message.Contains("constraint failed", StringComparison.OrdinalIgnoreCase) ||
                    ex.InnerException?.Message.Contains("constraint", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var dbEx = Exceptions.DatabaseConstraintException.FromEfException(ex, "Printer");
                    errorMessage = dbEx.Message;
                    if (dbEx.ConstraintName != null)
                    {
                        errorMessage += $" ({dbEx.ConstraintName} on {dbEx.PropertyName})";
                    }
                }
                else if (ex.InnerException != null)
                {
                    // Show inner exception if outer is generic EF message
                    errorMessage = $"Failed to create printer: {ex.InnerException.Message}";
                }
                else
                {
                    errorMessage = $"Failed to create printer: {ex.Message}";
                }

                errorResults[i] = errorMessage;
                _logger.LogWarning(ex, "[BulkCreate] Error creating printer {Value0} at index {I}: {ErrorMessage}", printers[i].Name, i, errorMessage);

                var result = new
                {
                    index = i,
                    name = printers[i].Name,
                    status = "Failed",
                    id = (string?)null,
                    reason = errorMessage
                };
                results.Add(result);

                // Broadcast import progress update for failure
                await _broadcaster.BroadcastPrinterImportProgressAsync(result, ct);
            }
            finally
            {
                // DbContext is automatically managed by Entity Framework
            }
        }

        return new
        {
            importedCount = createdPrinters.Count,
            skippedCount = skippedCount,
            failureCount = errorResults.Count,
            results = results,
            errors = errorResults.Count > 0 ? errorResults : null
        };
    }

    /// <summary>
    /// Retrieves the current print job status for a printer.
    /// Supports multiple printer backends: Moonraker, PrusaLink (OctoPrint), and SDCP.
    /// Returns null if no active job or if status cannot be retrieved.
    /// </summary>
    /// <param name="id">The unique identifier of the printer.</param>
    /// <param name="ct">Cancellation token for the async operation.</param>
    public async Task<PrintJobStatusDto?> GetPrintJobStatusAsync(Guid id, CancellationToken ct)
    {
        try
        {
            // Verify printer exists
            Printer? printer = await FindByIdAsync(id, ct).ConfigureAwait(false);
            if (printer == null)
            {
                _logger.LogWarning("[PrintJobStatus] Printer {Id} not found", id);
                return null;
            }

            _logger.LogInformation("[PrintJobStatus] Getting print job status for printer {PrinterName} (Backend: {PrinterBackend})", printer.Name, printer.Backend);

            var backend = (PrinterBackend)printer.Backend;
            IBackendClient client = GetBackendClient(backend);

            if (client is not ISupportsJobControl jobClient)
            {
                _logger.LogWarning("[PrintJobStatus] Backend {Backend} does not support job control", backend);
                return null;
            }

            string url = printer.BackendUrl;

            PrinterJob? job = await jobClient.GetJobAsync(url, printer.Credential, ct).ConfigureAwait(false);

            return job != null
                ? new PrintJobStatusDto
                {
                    State = job.PrintState,
                    Progress = job.Progress,
                    JobName = job.JobName,
                    ThumbnailUrl = job.ThumbnailUrl,
                    ThumbnailCacheIdentity = job.ThumbnailCacheIdentity,
                    CurrentJobThumbnailUrl = PrinterThumbnailUrl.Create(
                        id,
                        job.PrintState,
                        job.JobName,
                        job.ThumbnailUrl,
                        job.ThumbnailCacheIdentity)
                }
                : null;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("[PrintJobStatus] Timeout retrieving print job status for printer {Id}", id);
            return null; // Return null on timeout
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PrintJobStatus] Error getting print job status for printer {Id}: {Message}", id, ex.Message);
            return null; // Return null if unable to retrieve
        }
    }

    /// <summary>
    /// Imports printers from a CSV or JSON file stream.
    /// </summary>
    /// <param name="stream">The file stream containing printer data (CSV or JSON format)</param>
    /// <param name="fileName">The file name with extension (.csv or .json) for format detection</param>
    /// <param name="duplicateHandling">Duplicate handling strategy: "skip" (default), "overwrite", or "error"</param>
    /// <param name="ct">Cancellation token for async operation</param>
    /// <returns>Object containing import results with counts and detailed per-printer status</returns>
    /// <remarks>
    /// Supports CSV and JSON import formats.
    /// CSV format requires columns: Name, ServerUrl, Backend (plus optional columns for other fields).
    /// JSON format requires array of printer objects matching CreatePrinterDto schema.
    /// IDs are not portable between systems; import uses names and IP addresses for matching.
    /// Delegates to BulkCreatePrintersAsync for actual printer creation and duplicate handling.
    /// Broadcasts progress updates via SignalR during import.
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown if file extension is not .csv or .json, or stream is empty</exception>
    /// <exception cref="InvalidOperationException">Thrown if file contains no valid printer entries</exception>
    public async Task<object> ImportFromStreamAsync(Stream stream, string fileName, string duplicateHandling = "skip", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(fileName);

        if (stream.Length == 0)
        {
            throw new ArgumentException("Stream cannot be empty");
        }

        string fileExtension = Path.GetExtension(fileName).ToLowerInvariant();
        if (fileExtension is not ".csv" and not ".json")
        {
            throw new ArgumentException("File must be CSV or JSON format");
        }

        try
        {
            CreatePrinterFromDiscoveryDto[] printers;

            printers = fileExtension == ".csv"
                ? await ParseCsvStreamAsync(stream, ct)
                : await ParseJsonStreamAsync(stream, ct);

            if (printers == null || printers.Length == 0)
            {
                throw new InvalidOperationException("No valid printer entries found in file");
            }

            _logger.LogInformation("[Import] Parsed {PrintersLength} printers from {FileExtension} file", printers.Length, fileExtension);

            // Use existing BulkCreatePrintersAsync for actual creation
            object result = await BulkCreatePrintersAsync(printers, duplicateHandling, ct);
            _logger.LogInformation($"[Import] Successfully imported printers from file");
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Import] Failed to import printers from stream: {Message}", ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Parses a CSV stream into printer DTOs.
    /// Required columns: Name, ServerUrl, Backend
    /// Optional columns: Notes, ManufacturerName, ModelName, ApiKey, IsEnabled, BackendPort, FrontendPort, CameraStreamUrl, CameraSnapshotUrl
    /// IDs are not portable between systems; use names instead.
    /// </summary>
    private async Task<CreatePrinterFromDiscoveryDto[]> ParseCsvStreamAsync(Stream stream, CancellationToken ct)
    {
        List<CreatePrinterFromDiscoveryDto> printers = [];
        List<string> errors = [];

        try
        {
            using (StreamReader reader = new StreamReader(stream))
            {
                string? headerLine = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(headerLine))
                {
                    throw new InvalidOperationException("CSV file is empty or has no header");
                }

                // Parse header
                string[] headers = CsvImportParser.SplitCsvLine(headerLine).Select(h => h.Trim().ToLowerInvariant()).ToArray();
                int nameIdx = Array.IndexOf(headers, "name");
                int ipAddressIdx = Array.IndexOf(headers, "ipaddress");
                int backendIdx = Array.IndexOf(headers, "backend");
                int notesIdx = Array.IndexOf(headers, "notes");
                int manufacturerNameIdx = Array.IndexOf(headers, "manufacturername");
                int modelNameIdx = Array.IndexOf(headers, "modelname");
                int apiKeyIdx = Array.IndexOf(headers, "apikey");
                int usernameIdx = Array.IndexOf(headers, "username");
                int passwordIdx = Array.IndexOf(headers, "password");
                int isEnabledIdx = Array.IndexOf(headers, "isenabled");
                int backendPortIdx = Array.IndexOf(headers, "backendport");
                int frontendPortIdx = Array.IndexOf(headers, "frontendport");
                int cameraStreamIdx = Array.IndexOf(headers, "camerastreamurl");
                int cameraSnapshotIdx = Array.IndexOf(headers, "camerasnapshoturl");
                int dateAcquiredIdx = Array.IndexOf(headers, "dateacquired");
                int locationNameIdx = Array.IndexOf(headers, "locationname");

                // Validate required columns
                if (nameIdx < 0 || ipAddressIdx < 0 || backendIdx < 0)
                {
                    throw new InvalidOperationException("CSV must have required columns: 'Name', 'IpAddress', 'Backend'");
                }

                int lineNumber = 1;
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) != null)
                {
                    lineNumber++;

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue; // Skip empty lines
                    }

                    try
                    {
                        string[] values = CsvImportParser.SplitCsvLine(line).Select(v => v.Trim()).ToArray();

                        if (values.Length < 3)
                        {
                            errors.Add($"Line {lineNumber}: Insufficient columns (need at least Name, ServerUrl, Backend)");
                            continue;
                        }

                        // Validate backend
                        if (!Enum.TryParse(values[backendIdx], true, out PrinterBackend backendEnum))
                        {
                            errors.Add($"Line {lineNumber}: Invalid backend '{values[backendIdx]}' (must be Moonraker, PrusaLink, or SDCP)");
                            continue;
                        }

                        // IpAddress is the required column for CSV import
                        string ipAddress = values[ipAddressIdx];

                        // Get BackendPort from CSV - use default if not provided
                        int backendPort;
                        if (backendPortIdx >= 0 && backendPortIdx < values.Length && !string.IsNullOrWhiteSpace(values[backendPortIdx]) && int.TryParse(values[backendPortIdx], out int providedPort))
                        {
                            backendPort = providedPort;
                        }
                        else
                        {
                            // Use default port based on backend type
                            backendPort = backendEnum == PrinterBackend.Moonraker ? 7125 : 80;
                        }

                        string serverUrl = $"http://{ipAddress}";

                        CreatePrinterFromDiscoveryDto printer = new()
                        {
                            Name = values[nameIdx],
                            ServerUrl = serverUrl,
                            Backend = backendEnum,
                            NewManufacturerName = manufacturerNameIdx >= 0 && manufacturerNameIdx < values.Length && !string.IsNullOrWhiteSpace(values[manufacturerNameIdx]) ? values[manufacturerNameIdx] : null,
                            NewModelName = modelNameIdx >= 0 && modelNameIdx < values.Length && !string.IsNullOrWhiteSpace(values[modelNameIdx]) ? values[modelNameIdx] : null,
                            ApiKey = apiKeyIdx >= 0 && apiKeyIdx < values.Length ? values[apiKeyIdx] : null,
                            Username = usernameIdx >= 0 && usernameIdx < values.Length ? values[usernameIdx] : null,
                            Password = passwordIdx >= 0 && passwordIdx < values.Length ? values[passwordIdx] : null,
                            Notes = notesIdx >= 0 && notesIdx < values.Length ? values[notesIdx] : null,
                            IsEnabled = isEnabledIdx >= 0 && isEnabledIdx < values.Length && bool.TryParse(values[isEnabledIdx], out bool ie) ? ie : true,
                            BackendPort = backendPort,
                            FrontendPort = frontendPortIdx >= 0 && frontendPortIdx < values.Length && int.TryParse(values[frontendPortIdx], out int fp) ? fp : null,
                            CameraStreamUrl = cameraStreamIdx >= 0 && cameraStreamIdx < values.Length ? values[cameraStreamIdx] : null,
                            CameraSnapshotUrl = cameraSnapshotIdx >= 0 && cameraSnapshotIdx < values.Length ? values[cameraSnapshotIdx] : null,
#pragma warning disable S6580 // SonarSource: format provider is already specified (InvariantCulture)
                            DateAcquired = dateAcquiredIdx >= 0 && dateAcquiredIdx < values.Length && DateTime.TryParse(values[dateAcquiredIdx], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime da) ? da : null,
#pragma warning restore S6580
                            LocationName = locationNameIdx >= 0 && locationNameIdx < values.Length && !string.IsNullOrWhiteSpace(values[locationNameIdx]) ? values[locationNameIdx] : null
                        };

                        // Backward compatibility: older CSV exports/imports used ApiKey for PrusaLink password.
                        if (printer.Backend == PrinterBackend.PrusaLink)
                        {
                            if (string.IsNullOrWhiteSpace(printer.Password) && !string.IsNullOrWhiteSpace(printer.ApiKey))
                            {
                                printer.Password = printer.ApiKey;
                                printer.ApiKey = null;
                            }

                            if (string.IsNullOrWhiteSpace(printer.Username) && !string.IsNullOrWhiteSpace(printer.Password))
                            {
                                printer.Username = "maker";
                            }
                        }

                        if (string.IsNullOrWhiteSpace(printer.Name))
                        {
                            errors.Add($"Line {lineNumber}: Name is required");
                            continue;
                        }

                        printers.Add(printer);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Line {lineNumber}: {ex.Message}");
                    }
                }
            }

            if (errors.Count > 0)
            {
                _logger.LogWarning("[Import-CSV] Encountered {ErrorsCount} parsing errors while importing {PrintersCount} valid printers", errors.Count, printers.Count);
            }

            return printers.ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Import-CSV] Failed to parse CSV file");
            throw;
        }
    }

    /// <summary>
    /// Parses a JSON stream into printer DTOs.
    /// Expected format: Array of printer objects with Name, ServerUrl, Backend, etc.
    /// </summary>
    private async Task<CreatePrinterFromDiscoveryDto[]> ParseJsonStreamAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            using (StreamReader reader = new StreamReader(stream))
            {
                string content = await reader.ReadToEndAsync(ct);

                if (string.IsNullOrWhiteSpace(content))
                {
                    throw new InvalidOperationException("JSON file is empty");
                }

                JsonSerializerOptions options = new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    WriteIndented = false,
                    TypeInfoResolver = new Serialization.ImportExportTypeInfoResolver()
                };

                CreatePrinterFromDiscoveryDto[]? printers = JsonSerializer.Deserialize<CreatePrinterFromDiscoveryDto[]>(content, options);

                return printers == null || printers.Length == 0
                    ? throw new InvalidOperationException("JSON file contains no valid printer entries")
                    : printers;
            }
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "[Import-JSON] JSON parsing error");
            throw new InvalidOperationException($"Invalid JSON format: {ex.Message}", ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Import-JSON] Failed to parse JSON file");
            throw;
        }
    }

    /// <summary>
    /// Calculates aggregate statistics from OctoPrint history jobs.
    /// </summary>
    private static HistoryTotals CalculateOctoPrintHistoryTotals(HistoryJob[] jobs)
    {
        var totals = new HistoryTotals
        {
            JobTotals = new JobTotals()
        };

        if (jobs == null || jobs.Length == 0)
        {
            return totals;
        }

        totals.JobTotals.TotalJobs = jobs.Length;
        totals.JobTotals.TotalTime = jobs.Sum(j => j.TotalDuration);
        totals.JobTotals.TotalPrintTime = jobs.Sum(j => j.PrintDuration);
        totals.JobTotals.TotalFilamentUsed = jobs.Sum(j => j.FilamentUsed);
        totals.JobTotals.LongestJob = jobs.Max(j => j.TotalDuration);
        totals.JobTotals.LongestPrint = jobs.Max(j => j.PrintDuration);

        return totals;
    }

    /// <inheritdoc/>
    public async Task SaveWithBuddyCameraAsync(Printer printer, string buddyCameraIp, CancellationToken ct)
    {
        string trimmedIp = buddyCameraIp.Trim();
        Domain.Camera? existing = printer.Cameras.FirstOrDefault(PrinterCameraSynchronizer.IsBuddyCamera);
        using IDisposable? write = existing is null ? null : await CameraRelayWrites.Gate.AcquireAsync(existing.Id, ct);

        // Even a same-host retry can change only the camera. Include the bound printer
        // revision in the same database save so a stale split-query read cannot win.
        var revision = _db.Entry(printer).Property(p => p.Revision);
        revision.IsModified = true;
        if (existing is not null)
        {
            // The printer edit loaded its cameras before taking the relay gate.
            string? loadedStream = existing.StreamUrl;
            var entry = _db.Entry(existing);
            await entry.ReloadAsync(ct);
            if (entry.State == EntityState.Detached || existing.StreamUrl != loadedStream ||
                !PrinterCameraSynchronizer.IsBuddyCamera(existing) ||
                !await _db.Set<CameraPrinter>().AnyAsync(
                    link => link.CameraId == existing.Id && link.PrinterId == printer.Id && link.Printer.Revision == revision.OriginalValue,
                    ct))
            {
                throw new DbUpdateConcurrencyException("The Buddy camera changed during the printer edit.");
            }
        }

        if (string.IsNullOrEmpty(trimmedIp))
        {
            printer.BuddyCameraIp = null;
            if (existing is not null)
            {
                await SnapshotCleanupHelper.DeleteSnapshotsForCameraAsync(existing.Id, _db, _storagePathService, _logger, ct);
                _unitOfWork.Cameras.Remove(existing);
            }

            await SaveChangesAsync(ct);
            if (existing is not null)
            {
                await _go2RtcService.RemoveAfterDeleteAsync(existing.Id, _logger);
            }

            return;
        }

        string rtspUrl = BuildBuddyRtspUrl(trimmedIp);
        string? previousHost = printer.BuddyCameraIp?.Trim();
        printer.BuddyCameraIp = trimmedIp;

        string? previousStream = existing?.StreamUrl;
        Domain.Camera camera = existing ?? new Domain.Camera
        {
            Id = Guid.NewGuid(),
            Name = $"{printer.Name} Buddy Camera",
            Source = CameraSource.PrusaLink,
        };
        if (existing is null)
        {
            bool hasPrimary = printer.CameraLinks.Any(l => l.IsPrimary)
                || await _unitOfWork.Cameras.HasPrimaryCameraAsync(printer.Id, ct);
            camera.LinkToPrinter(printer.Id, isPrimary: !hasPrimary);
            _unitOfWork.Cameras.Add(camera);
        }

        // Only a different configured host overrides an operator disable, not a repair of /live/,
        // even when the camera editor already moved the stream to that host.
        if (existing is not null && !camera.IsEnabled && !IsSameBuddyHost(previousHost, previousStream, trimmedIp))
        {
            camera.IsEnabled = true;
        }

        bool changed = previousStream != rtspUrl;
        if (changed)
        {
            camera.StreamUrl = rtspUrl;
            camera.HealthStatus = CameraHealthStatus.Unknown;
            camera.ConsecutiveFailures = 0;
            camera.HealthMessage = null;
        }

        // A stored frame URL does not prove that the relay still has its in-memory registration.
        RelayRegistration registration = await _go2RtcService.AddStreamAsync(camera.Id, rtspUrl, ct);
        string? snapshot = registration.SnapshotUrl;
        if ((snapshot is not null || changed) &&
            (!camera.HasConfiguredSnapshot() || Go2RtcService.IsRelaySnapshotUrl(camera.SnapshotUrl, camera.Id)))
        {
            // Do not serve the old host under the new name if registration failed.
            camera.SnapshotUrl = snapshot;
        }

        RelayUndo? undo = changed && registration.Attempted ? new RelayUndo(_go2RtcService, camera.Id, previousStream) : null;
        await _unitOfWork.SaveWithRelayUndoAsync(undo, _logger, ct);
        _logger.LogInformation("[BuddyCamera] Saved Buddy camera {CameraId} for printer {PrinterId}", camera.Id, printer.Id);
    }

    /// <summary>
    /// Resolves camera URLs from the Cameras table for a given printer.
    /// Returns the first enabled camera ordered by SortOrder, preferring General type.
    /// This is the compatibility layer that allows printer DTOs to expose camera fields
    /// without reading from the deprecated Printer.CameraStreamUrl/CameraSnapshotUrl columns.
    /// </summary>
    /// <param name="printerId">The printer ID.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<(string? StreamUrl, string? SnapshotUrl)> ResolveCameraUrlsFromTableAsync(Guid printerId, CancellationToken ct)
    {
        List<Domain.Camera> cameras = await _unitOfWork.Cameras.GetByPrinterIdAsync(printerId, ct).ConfigureAwait(false);

        // Repository order is primary link first, then link/camera sort order.
        Domain.Camera? camera = PrinterCameraSelector.OrderCamerasForPrinter(cameras, printerId)
            .FirstOrDefault(c => c.IsEnabled);

        return camera is not null
            ? (camera.StreamUrl, camera.SnapshotUrl)
            : (null, null);
    }

    private static bool IsSameBuddyHost(string? previousHost, string? previousStream, string host)
    {
        if (string.IsNullOrEmpty(previousHost) && Uri.TryCreate(previousStream, UriKind.Absolute, out Uri? stream))
        {
            previousHost = stream.Host;
        }

        return IPAddress.TryParse(previousHost, out IPAddress? previousIp) && IPAddress.TryParse(host, out IPAddress? ip)
            ? previousIp.Equals(ip)
            : string.Equals(previousHost?.TrimEnd('.'), host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds the Buddy camera stream URL. The path is exactly <c>/live</c>: the firmware serves
    /// the stream there and does not answer <c>/live/</c>.
    /// </summary>
    internal static string BuildBuddyRtspUrl(string host) => $"rtsp://{FormatRtspHost(host)}:554/live";

    /// <summary>
    /// Formats a host string for use in an RTSP URL, bracketing bare IPv6 addresses
    /// as required by RFC 2732 / RFC 3986 (e.g. <c>2001:db8::1</c> → <c>[2001:db8::1]</c>).
    /// Already-bracketed values and IPv4/hostname values are returned unchanged.
    /// </summary>
    internal static string FormatRtspHost(string host)
    {
        // Already bracketed — pass through as-is (bracketed IPv4 is rejected at the controller level).
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            return host;
        }

        // Bare IPv6 must be wrapped in brackets for URL construction.
        if (IPAddress.TryParse(host, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return $"[{host}]";
        }

        return host;
    }

    /// <summary>
    /// Batch-loads camera URLs from the Cameras table for all printers.
    /// Returns a dictionary keyed by printer ID with the first enabled camera's URLs.
    /// Used by bulk DTO methods to avoid N+1 queries.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    private async Task<Dictionary<Guid, (string? StreamUrl, string? SnapshotUrl)>> BatchResolveCameraUrlsAsync(CancellationToken ct)
    {
        List<Domain.Camera> allCameras = await _unitOfWork.Cameras.GetEnabledAsync(ct).ConfigureAwait(false);

        return allCameras
            .SelectMany(c => c.PrinterLinks.Select(l => l.PrinterId))
            .Distinct()
            .ToDictionary(
                printerId => printerId,
                printerId =>
                {
                    IReadOnlyList<Domain.Camera> ordered = PrinterCameraSelector.OrderCamerasForPrinter(allCameras, printerId);
                    return ordered.Count > 0 ? (ordered[0].StreamUrl, ordered[0].SnapshotUrl) : (null, null);
                });
    }
}
