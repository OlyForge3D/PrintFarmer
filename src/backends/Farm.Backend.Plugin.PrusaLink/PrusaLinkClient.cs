#pragma warning disable S1006, CS1998, S1939 // Default parameters, async methods, and explicit interface inheritance are intentional

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using Farm.Infrastructure;
using Farm.Infrastructure.Contracts.Printers.PrusaLink;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Logging;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Backend.Plugin.PrusaLink;

#pragma warning disable CS1066 // Default value for optional parameter not enforced for interface members

public partial class PrusaLinkClient : PrinterClientBase, IPrusaLinkClient,
    ISupportsFileList,
    ISupportsFileUpload,
    ISupportsFileDelete,
    ISupportsPrinterFileCopy,
    ISupportsStartPrint,
    ISupportsUploadAndPrint,
    ISupportsCamera,
    ISupportsPrinterInformation,
    ISupportsControlOperations,
    ISupportsMovement,
    ISupportsTemperatureControl,
    ISupportsFilamentUsageQuery,
    ISupportsHistory,
    ISupportsHistoryThumbnail,
    ISupportsCurrentJobThumbnail,
    ISupportsSensorTelemetry
{
    [SuppressMessage(
        "IDisposableAnalyzers.Correctness",
        "IDISP008:Don't assign member with injected and created disposables",
        Justification = "The direct-construction API client borrows HttpClient; DI owns injected API clients.")]
    private readonly IPrusaLinkApiClient _apiClient;
    private readonly ILogger<PrusaLinkClient>? _logger;
    private readonly BackendTimeoutSettings _timeouts;
    private readonly TimeSpan _statusPollTimeout;

    public PrusaLinkClient(HttpClient http, ILogger<PrusaLinkClient>? logger = null)
        : this(new PrusaLinkApiClient(http, NullLogger<PrusaLinkApiClient>.Instance), logger)
    {
    }

    internal PrusaLinkClient(
        IPrusaLinkApiClient apiClient,
        ILogger<PrusaLinkClient>? logger = null,
        BackendTimeoutSettings? timeouts = null)
    {
        _apiClient = apiClient;
        _logger = logger;
        _timeouts = timeouts ?? new BackendTimeoutSettings();
        _statusPollTimeout = _timeouts.StatusPollTimeout;
    }

    public async Task<HistoryListResponse?> GetHistoryListAsync(
        string baseUrl,
        int? limit = null,
        int? start = null,
        DateTime? since = null,
        DateTime? before = null,
        string? order = null,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
        => await _apiClient.GetHistoryListAsync(
            baseUrl,
            limit,
            start,
            since,
            before,
            order,
            credential,
            ct);

    public async Task<HistoryJob?> GetHistoryJobAsync(
        string baseUrl,
        string jobId,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
        => await _apiClient.GetHistoryJobAsync(baseUrl, jobId, credential, ct);

    public async Task<HistoryThumbnailContent> GetHistoryThumbnailAsync(
        string baseUrl,
        string jobId,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
        => await _apiClient.GetHistoryThumbnailAsync(baseUrl, jobId, credential, ct);

    /// <inheritdoc />
    public async Task<HistoryThumbnailContent?> GetCurrentJobThumbnailAsync(
        string baseUrl,
        string thumbnailUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
        => await _apiClient.GetCurrentJobThumbnailAsync(
            baseUrl,
            thumbnailUrl,
            credential,
            ct);

    /// <inheritdoc />
    public async Task<PrinterJob?> GetCurrentJobAsync(
        string baseUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        PrusaJob? job = await GetJobAsync(baseUrl, credential, ct).ConfigureAwait(false);
        return job is null
            ? null
            : new PrinterJob(
                job.PrintState,
                job.Progress,
                job.JobName,
                job.ThumbnailUrl,
                ThumbnailCacheIdentity: job.ThumbnailCacheIdentity);
    }

    public async Task<HistoryTotals?> GetHistoryTotalsAsync(
        string baseUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
        => await _apiClient.GetHistoryTotalsAsync(baseUrl, credential, ct);

    public async Task<bool> DeleteHistoryJobAsync(
        string baseUrl,
        string jobId,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
        => await _apiClient.DeleteHistoryJobAsync(baseUrl, jobId, credential, ct);

    public async Task<PrusaCompositeStatus> GetCompositeStatusAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        // Both requests form one observation. The shared HTTP client also serves long transfers.
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        poll.CancelAfter(_statusPollTimeout);
        try
        {
            StatusInfo? status = await _apiClient.GetStatusAsync(baseUrl, credential, poll.Token);
            IReadOnlyList<PrinterSensorDto>? sensors = status is null ? null : PrusaLinkSensorMapper.Map(status.Printer);
            PrusaLinkJobObservation jobObservation = await _apiClient.GetJobObservationAsync(baseUrl, credential, poll.Token);
            Job? job = jobObservation.Job;

            // Determine if printer is online:
            // - Check StatusPrinter/StatusConnect if available (newer firmware versions that include these fields)
            // - If those fields don't exist (null), just check that we got a valid status response
            bool isOnline = IsPrinterOnline(status);

            // Extract thumbnail URL from job file refs if available
            string? thumbnailUrl = job?.File?.Refs?.Thumbnail;
            if (!string.IsNullOrEmpty(thumbnailUrl) && !thumbnailUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                // Convert relative thumbnail path to absolute URL
                thumbnailUrl = new Uri(new Uri(baseUrl.TrimEnd('/')), thumbnailUrl).ToString();
            }

            return new PrusaCompositeStatus(
                isOnline,
                status?.Printer?.State,
                job?.Progress,
                job?.File?.Name,
                thumbnailUrl,
                null, // Camera stream URL would need camera configuration
                null,  // Camera snapshot URL would need camera configuration
                status?.Printer?.TempNozzle,
                status?.Printer?.TempBed,
                status?.Printer?.TargetNozzle,
                status?.Printer?.TargetBed,
                status?.Printer?.AxisX,
                status?.Printer?.AxisY,
                status?.Printer?.AxisZ,
                job?.TimeRemaining,
                status?.Printer?.Speed,
                ThumbnailCacheIdentity: CreateThumbnailCacheIdentity(job))
            {
                Sensors = sensors,
                NoCurrentJobConfirmed = status is not null && jobObservation.NoCurrentJobConfirmed,
                JobId = status is not null && job is { Id: > 0 } ? job.Id : null,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (poll.IsCancellationRequested)
        {
            _logger?.LogWarning("PrusaLink composite status timed out after {Timeout} for {BaseUrl}", _statusPollTimeout, baseUrl);
            return new PrusaCompositeStatus(false, null, null, null, null, null, null);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to get composite status from {BaseUrl}", baseUrl);
            return new PrusaCompositeStatus(false, null, null, null, null, null, null);
        }
    }

    // Analyzer-friendly overloads that accept Uri and delegate to string versions
    public Task<PrusaCompositeStatus> GetCompositeStatusAsync(Uri baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetCompositeStatusAsync(baseUrl.ToString().TrimEnd('/'), credential, ct);
    }

    public async Task<PrusaStatus> GetStatusAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        try
        {
            StatusInfo? status = await _apiClient.GetStatusAsync(baseUrl, credential, ct);

            // Determine if printer is online:
            // - Check StatusPrinter/StatusConnect if available (newer firmware versions)
            // - If those fields don't exist (null), just check that we got a valid status response
            bool isOnline = IsPrinterOnline(status);

            return new PrusaStatus(isOnline, status?.Printer?.State);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to get status from {BaseUrl}", baseUrl);
            return new PrusaStatus(false, null);
        }
    }

    public Task<PrusaStatus> GetStatusAsync(Uri baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetStatusAsync(baseUrl.ToString().TrimEnd('/'), credential, ct);
    }

    /// <summary>
    /// Determines printer online status from a PrusaLink status response.
    /// Newer firmware reports <c>StatusPrinter</c>/<c>StatusConnect</c> health flags; when both are
    /// present the printer is online only if both report OK. Older firmware omits these fields
    /// entirely (both null), in which case a valid status response alone indicates the printer is
    /// reachable. Any other combination (one present, one missing) is treated as offline.
    /// </summary>
    private static bool IsPrinterOnline(StatusInfo? status)
    {
        if (status is null)
        {
            return false;
        }

        return (status.Printer.StatusPrinter, status.Printer.StatusConnect) switch
        {
            (null, null) => true,
            ({ } printerHealth, { } connectHealth) => printerHealth.Ok && connectHealth.Ok,
            _ => false,
        };
    }

    public async Task<PrusaJob?> GetJobAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        try
        {
            Job? job = await _apiClient.GetJobAsync(baseUrl, credential, ct);
            if (job == null)
            {
                return null;
            }

            // Extract thumbnail URL from job file refs if available
            string? thumbnailUrl = job.File?.Refs?.Thumbnail;
            if (!string.IsNullOrEmpty(thumbnailUrl) && !thumbnailUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                // Convert relative thumbnail path to absolute URL
                thumbnailUrl = new Uri(new Uri(baseUrl.TrimEnd('/')), thumbnailUrl).ToString();
            }

            return new PrusaJob(
                job.State,
                job.Progress,
                job.File?.Name,
                thumbnailUrl,
                null, // Camera stream URL would need camera configuration
                null,  // Camera snapshot URL would need camera configuration
                CreateThumbnailCacheIdentity(job));
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to get job from {BaseUrl}", baseUrl);
            return null;
        }
    }

    public Task<PrusaJob?> GetJobAsync(Uri baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetJobAsync(baseUrl.ToString().TrimEnd('/'), credential, ct);
    }

    public async Task<PrinterDto> CreatePrinterDtoAsync(
        Printer printer,
        PrusaCompositeStatus status,
        CancellationToken ct = default)
    {
        // Get camera URLs from PrusaLink client methods
        string? cameraSnapshotUrl = await GetCameraSnapshotUrlAsync(printer.ServerUrl, printer.FrontendPort, ct).ConfigureAwait(false);
        string? cameraStreamUrl = await GetCameraStreamUrlAsync(printer.ServerUrl, printer.FrontendPort, ct).ConfigureAwait(false);

        // Construct backend-specific PrinterDto
        return new PrinterDto(
            Id: printer.Id,
            Name: printer.Name,
            Notes: printer.Notes,
            IsOnline: status.IsOnline,
            State: status.State,
            ManufacturerName: printer.Manufacturer?.Name,
            ModelName: printer.Model?.Name,
            Progress: status.Progress,
            JobName: status.JobName,
            FileName: PrinterStatusDto.ExtractFileName(status.JobName),
            ThumbnailUrl: status.ThumbnailUrl,
            CameraStreamUrl: cameraStreamUrl,
            CameraSnapshotUrl: cameraSnapshotUrl,
            Backend: PrinterBackend.PrusaLink,
            ApiKey: printer.ApiKey,
            Username: printer.Username,
            Password: printer.Password,
            OriginalServerUrl: printer.OriginalServerUrl,
            BackendPort: printer.BackendPort,
            FrontendPort: printer.FrontendPort,
            BackendUrl: printer.BackendUrl,
            FrontendUrl: printer.FrontendUrl,
            Location: printer.Location == null ? null : new LocationSummaryDto(printer.Location.Id, printer.Location.Name, printer.Location.Description),
            ObicoEnabled: printer.ObicoEnabled,
            PrintGuardEnabled: printer.PrintGuardEnabled,
            ThumbnailCacheIdentity: status.ThumbnailCacheIdentity);
    }

    private static string? CreateThumbnailCacheIdentity(Job? job) =>
        job is null
            ? null
            : $"job:{job.Id}:file:{job.File?.Size}:{job.File?.MTimestamp}";

    public Task<string?> GetCameraSnapshotUrlAsync(string baseUrl, int? frontendPort = null, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return Task.FromResult<string?>(null);
            }

            Uri baseUri = new(baseUrl.TrimEnd('/'));
            int port = frontendPort ?? (baseUri.Scheme == "https" ? 443 : 80);

            UriBuilder builder = new(baseUri)
            {
                Port = port,
                Path = "/webcam/",
                Query = "action=snapshot"
            };

            return Task.FromResult<string?>(builder.Uri.ToString());
        }
        catch
        {
            return Task.FromResult<string?>(null);
        }
    }

    public Task<string?> GetCameraSnapshotUrlAsync(Uri baseUrl, int? frontendPort = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetCameraSnapshotUrlAsync(baseUrl.ToString(), frontendPort, ct);
    }

    public Task<string?> GetCameraStreamUrlAsync(string baseUrl, int? frontendPort = null, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return Task.FromResult<string?>(null);
            }

            Uri baseUri = new(baseUrl.TrimEnd('/'));
            int port = frontendPort ?? (baseUri.Scheme == "https" ? 443 : 80);

            UriBuilder builder = new(baseUri)
            {
                Port = port,
                Path = "/webcam/",
                Query = "action=stream"
            };

            return Task.FromResult<string?>(builder.Uri.ToString());
        }
        catch
        {
            return Task.FromResult<string?>(null);
        }
    }

    public Task<string?> GetCameraStreamUrlAsync(Uri baseUrl, int? frontendPort = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetCameraStreamUrlAsync(baseUrl.ToString(), frontendPort, ct);
    }

    /// <summary>
    /// Queries the printer's storage API and returns the path of the first available,
    /// writable storage. Starts can use the legacy USB default only when the
    /// storage endpoint is explicitly unsupported, never after a failed probe.
    /// </summary>
    private async Task<string> ResolveStoragePathAsync(
        string baseUrl, PrinterCredential? credential, CancellationToken ct, bool forStart = false)
    {
        using var lookup = forStart ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        lookup?.CancelAfter(_timeouts.CommandTimeout);
        CancellationToken token = lookup?.Token ?? ct;
        string path = "/usb";
        try
        {
            token.ThrowIfCancellationRequested();
            StorageListResponse storage = await _apiClient.GetStorageAsync(baseUrl, credential, ct: token);
            Storage? writable = storage.StorageList
                .FirstOrDefault(s => s.Available && !s.ReadOnly);
            if (writable is not null && !string.IsNullOrWhiteSpace(writable.Path?.Trim('/')))
            {
                // Ensure path is in the format "/usb" (no trailing slash) for URL composition
                path = writable.Path.TrimEnd('/');
                if (!path.StartsWith('/'))
                {
                    path = "/" + path;
                }

                _logger?.LogInformation("Resolved PrusaLink storage path: {Path}", path);
            }
            else if (forStart)
            {
                throw new InvalidOperationException("PrusaLink reported no writable storage.");
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            _logger?.LogInformation("PrusaLink storage discovery unsupported (HTTP {StatusCode}); using /usb", ex.StatusCode);
        }
        catch (Exception ex) when (!forStart && ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Failed to query PrusaLink storage, falling back to /usb");
        }

        // Even a valid response or an unsupported-endpoint fallback can race cancellation.
        token.ThrowIfCancellationRequested();
        return path;
    }

    // File upload and management methods - Using comprehensive API client
    public async Task<bool> UploadGcodeAsync(string baseUrl, string fileName, Stream fileContent, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(fileName);
            ArgumentNullException.ThrowIfNull(fileContent);

            // Build a rooted path using Uri to avoid manual separators
            // Note: Uri(Uri, string) requires the baseUri to be absolute
            string filePath = new Uri(new Uri("http://localhost/"), fileName).LocalPath;
            string storagePath = await ResolveStoragePathAsync(baseUrl, credential, ct);
            return await _apiClient.UploadFileAsync(baseUrl, storagePath, filePath, fileContent, credential, printAfterUpload: false, overwrite: true, ct);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to upload G-code file {FileName} to {BaseUrl}", fileName, baseUrl);
            return false;
        }
    }

    public Task<bool> UploadGcodeAsync(Uri baseUrl, string fileName, Stream fileContent, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return UploadGcodeAsync(baseUrl.ToString().TrimEnd('/'), fileName, fileContent, credential, ct);
    }

    public async Task<bool> StartPrintAsync(string baseUrl, string fileName, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(fileName);

            // Build a rooted path using Uri to avoid manual separators
            // Note: Uri(Uri, string) requires the baseUri to be absolute
            string filePath = new Uri(new Uri("http://localhost/"), fileName).LocalPath;
            string storagePath = await ResolveStoragePathAsync(baseUrl, credential, ct, forStart: true);
            using var control = CancellationTokenSource.CreateLinkedTokenSource(ct);
            control.CancelAfter(_timeouts.PrintControlTimeout);
            control.Token.ThrowIfCancellationRequested();
            bool started = await _apiClient.StartPrintAsync(baseUrl, storagePath, filePath, credential, control.Token);
            control.Token.ThrowIfCancellationRequested();
            return started;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            _logger?.LogError(ex, "Failed to start print of {FileName} on {BaseUrl}", LogSanitizer.Sanitize(fileName), LogSanitizer.Sanitize(baseUrl));
            return false;
        }
    }

    public Task<bool> StartPrintAsync(Uri baseUrl, string fileName, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return StartPrintAsync(baseUrl.ToString().TrimEnd('/'), fileName, credential, ct);
    }

    /// <summary>
    /// Uploads a G-code file and then starts printing it on PrusaLink.
    /// The upload always sends <c>Print-After-Upload: ?0</c>, so a failed or interrupted upload is
    /// definitively not started; only an ambiguous start request requires reconciliation.
    /// Just before the start request the stored file is read back and its size compared with the
    /// uploaded bytes. This narrows, but does not close, the window in which a same-name upload
    /// that replaced ours could print under this job.
    /// </summary>
    public async Task<UploadAndPrintResult> UploadAndStartPrintAsync(string baseUrl, string fileName, Stream fileContent, PrinterCredential? credential = null, IProgress<UploadAndPrintStage>? progress = null, CancellationToken ct = default)
    {
        bool startAttempted = false;
        bool storageResolved = false;
        bool verifyingStoredFile = false;
        try
        {
            ArgumentNullException.ThrowIfNull(fileName);
            ArgumentNullException.ThrowIfNull(fileContent);

            long? expectedSize = fileContent.CanSeek ? fileContent.Length - fileContent.Position : null;
            progress?.Report(UploadAndPrintStage.Uploading);

            string filePath = new Uri(new Uri("http://localhost/"), fileName).LocalPath;
            string storagePath = await ResolveStoragePathAsync(baseUrl, credential, ct, forStart: true);
            using (var upload = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                upload.CancelAfter(_timeouts.FileUploadTimeout);
                upload.Token.ThrowIfCancellationRequested();
                storageResolved = true;
                bool uploaded = await UploadForStartAsync(baseUrl, storagePath, filePath, fileContent, credential, upload.Token);
                upload.Token.ThrowIfCancellationRequested();
                if (!uploaded)
                {
                    progress?.Report(UploadAndPrintStage.Failed);
                    return UploadAndPrintResult.FailedBeforeStart(
                        UploadAndPrintStage.Uploading,
                        "PrusaLink did not accept the upload; the print was not started.");
                }
            }

            progress?.Report(UploadAndPrintStage.Processing);
            verifyingStoredFile = true;
            using (var verify = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                verify.CancelAfter(_timeouts.CommandTimeout);
                verify.Token.ThrowIfCancellationRequested();
                string? mismatch = await FindStoredFileMismatchAsync(baseUrl, storagePath, filePath, expectedSize, credential, verify.Token);
                verify.Token.ThrowIfCancellationRequested();
                if (mismatch is not null)
                {
                    _logger?.LogWarning(
                        "PrusaLink stored file {FileName} does not match the upload ({Mismatch}); not starting the print",
                        LogSanitizer.Sanitize(fileName),
                        mismatch);
                    progress?.Report(UploadAndPrintStage.Failed);
                    return UploadAndPrintResult.FailedBeforeStart(
                        UploadAndPrintStage.Processing,
                        $"PrusaLink stored file does not match the upload ({mismatch}); the print was not started.");
                }
            }

            verifyingStoredFile = false;
            progress?.Report(UploadAndPrintStage.StartingPrint);
            using var control = CancellationTokenSource.CreateLinkedTokenSource(ct);
            control.CancelAfter(_timeouts.PrintControlTimeout);
            control.Token.ThrowIfCancellationRequested();

            // From here a lost response may mean the print started.
            startAttempted = true;
            HttpStatusCode status = await _apiClient.SendStartPrintAsync(baseUrl, storagePath, filePath, credential, control.Token);

            // A confirmed start stays confirmed even if the control deadline expired as it arrived.
            if ((int)status is >= 200 and < 300)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(UploadAndPrintStage.Completed);
                return UploadAndPrintResult.Ok();
            }

            control.Token.ThrowIfCancellationRequested();
            progress?.Report(UploadAndPrintStage.Failed);
            if (IsExplicitStartRefusal(status))
            {
                _logger?.LogWarning(
                    "PrusaLink explicitly rejected starting {FileName}: HTTP {StatusCode}",
                    LogSanitizer.Sanitize(fileName),
                    (int)status);
                return UploadAndPrintResult.FailedBeforeStart(
                    UploadAndPrintStage.StartingPrint,
                    $"PrusaLink explicitly rejected the print start with HTTP {(int)status}.");
            }

            return UploadAndPrintResult.Unknown(UploadAndPrintStage.StartingPrint, $"PrusaLink print start outcome is unknown for {fileName}");
        }
        catch (Exception ex) when (!startAttempted)
        {
            ct.ThrowIfCancellationRequested();
            _logger?.LogWarning(ex, "PrusaLink upload failed before the print was started");
            progress?.Report(UploadAndPrintStage.Failed);
            bool timedOut = ex is OperationCanceledException or TimeoutException;
            if (verifyingStoredFile)
            {
                string verifyDetail = timedOut
                    ? "PrusaLink stored-file check timed out; the print was not started."
                    : "PrusaLink could not verify the stored file; the print was not started.";
                return UploadAndPrintResult.FailedBeforeStart(UploadAndPrintStage.Processing, verifyDetail);
            }

            string detail = !storageResolved
                ? timedOut
                    ? "PrusaLink storage discovery timed out before upload."
                    : "PrusaLink could not prepare storage for upload."
                : timedOut
                    ? "PrusaLink upload timed out; the print was not started."
                    : "PrusaLink upload was interrupted; the print was not started.";
            return UploadAndPrintResult.FailedBeforeStart(UploadAndPrintStage.Uploading, detail);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            _logger?.LogError(ex, "PrusaLink print start outcome is unknown; reconciliation required");
            progress?.Report(UploadAndPrintStage.Failed);
            return UploadAndPrintResult.Unknown(
                UploadAndPrintStage.StartingPrint,
                "PrusaLink may have started the print before the start response was lost.");
        }
    }

    // File names are fixed per job, so a same-name upload between our PUT and POST would replace our bytes (#4210).
    // Size is the only identity PrusaLink reports; a same-size replacement or firmware omitting size stays undetected.
    private async Task<string?> FindStoredFileMismatchAsync(string baseUrl, string storagePath, string filePath, long? expectedSize, PrinterCredential? credential, CancellationToken ct)
    {
        FileInfoBase? stored;
        try
        {
            stored = await _apiClient.GetFileInfoAsync(baseUrl, storagePath, filePath, credential, ct: ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return "file not found";
        }

        if (stored is FolderInfo)
        {
            return "path is a folder";
        }

        if (expectedSize is not { } expected || stored?.Size is not { } actual)
        {
            _logger?.LogInformation(
                "PrusaLink stored-file size check skipped: {MissingSize} size unavailable",
                expectedSize is null ? "uploaded" : "stored");
            return null;
        }

        return actual == expected
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"size {actual} bytes, uploaded {expected} bytes");
    }

    // Only statuses the printer itself returns for a refused start; others (408, 429, proxy 4xx) stay Unknown.
    private static bool IsExplicitStartRefusal(HttpStatusCode status) =>
        status is HttpStatusCode.BadRequest
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound
            or HttpStatusCode.Conflict;

    // A non-printing upload is safe to resend with Overwrite, so retry one interrupted transfer
    // when the body can be rewound. Lossy links can stall past Buddy's 10s transfer inactivity abort.
    private async Task<bool> UploadForStartAsync(string baseUrl, string storagePath, string filePath, Stream fileContent, PrinterCredential? credential, CancellationToken ct)
    {
        // The request disposes its content stream and digest replay rewinds to position 0, so
        // upload through a leave-open view whose position 0 is the caller's starting position.
        long origin = fileContent.CanSeek ? fileContent.Position : 0;
        using var body = new LeaveOpenStream(fileContent, origin);
        try
        {
            return await _apiClient.UploadFileAsync(baseUrl, storagePath, filePath, body, credential, printAfterUpload: false, overwrite: true, ct);
        }
        catch (Exception ex) when (fileContent.CanSeek && !ct.IsCancellationRequested && ex is HttpRequestException or IOException)
        {
            _logger?.LogWarning(ex, "PrusaLink upload was interrupted; retrying once");
            fileContent.Position = origin;
            using var retryBody = new LeaveOpenStream(fileContent, origin);
            return await _apiClient.UploadFileAsync(baseUrl, storagePath, filePath, retryBody, credential, printAfterUpload: false, overwrite: true, ct);
        }
    }

    private sealed class LeaveOpenStream(Stream inner, long origin) : Stream
    {
        private readonly long _origin = origin;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length - _origin;

        public override long Position
        {
            get => inner.Position - _origin;
            set => inner.Position = _origin + value;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) =>
            inner.Seek(origin == SeekOrigin.Begin ? _origin + offset : offset, origin) - _origin;

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            inner.CopyToAsync(destination, bufferSize, cancellationToken);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public async Task<string[]> GetFileListAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            // Try the v1 API first (more official, supports metadata)
            string storagePath = await ResolveStoragePathAsync(baseUrl, credential, ct);
            FileInfoBase folderInfo = await _apiClient.GetFileInfoAsync(baseUrl, storagePath, string.Empty, credential, ct: ct);
            if (folderInfo is FolderInfo folder)
            {
                // Return names of non-folder entries; FolderInfo.Children is an array so prefer Length checks
                if (folder.Children != null && folder.Children.Length > 0)
                {
                    // Upstream API encodes file vs folder in the 'Type' property
                    return folder.Children.Where(f => f.Type != FileTypes.Folder).Select(f => f.Name).ToArray();
                }

                return Array.Empty<string>();
            }

            return Array.Empty<string>();
        }
        catch (Exception ex)
        {
            // Fallback to legacy /api/files endpoint (OctoPrint compatibility)
            // This endpoint also requires authentication
            _logger?.LogWarning("Failed to get file list from v1 API, trying legacy endpoint: {Message}", ex.Message);
            try
            {
                List<FileChild> legacyFiles = await _apiClient.GetFilesLegacyAsync(baseUrl, credential, ct);
                return legacyFiles
                    .Where(f => f.Type != "FOLDER" && !string.IsNullOrEmpty(f.Display))
                    .Select(f => f.Display)
                    .ToArray();
            }
            catch (Exception legacyEx)
            {
                _logger?.LogError(legacyEx, "Failed to get file list from legacy endpoint as well");
                return Array.Empty<string>();
            }
        }
    }

    public Task<string[]> GetFileListAsync(Uri baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetFileListAsync(baseUrl.ToString().TrimEnd('/'), credential, ct);
    }

    /// <summary>
    /// Gets a list of file details including names and paths for metadata retrieval.
    /// Used internally for thumbnail extraction.
    /// </summary>
    /// <param name="baseUrl">The base URL of the PrusaLink API.</param>
    /// <param name="credential">Printer credential for digest authentication.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    public async Task<List<(string Name, string Path)>> GetFileDetailsListAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        List<(string, string)> result = [];
        try
        {
            // Try the v1 API first (more official, supports metadata)
            string storagePath = await ResolveStoragePathAsync(baseUrl, credential, ct);
            FileInfoBase folderInfo = await _apiClient.GetFileInfoAsync(baseUrl, storagePath, string.Empty, credential, ct: ct);
            if (folderInfo is FolderInfo folder && folder.Children != null)
            {
                foreach (FileInfoBase child in folder.Children.Where(child => child.Type != FileTypes.Folder))
                {
                    // For v1 API, use the display name or name, and the name as path
                    string displayName = child.DisplayName ?? child.Name;
                    result.Add((displayName, "/" + Uri.EscapeDataString(child.Name)));
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            // Fallback to legacy /api/files endpoint
            _logger?.LogWarning("Failed to get file details from v1 API, trying legacy endpoint: {Message}", ex.Message);
            try
            {
                List<FileChild> legacyFiles = await _apiClient.GetFilesLegacyAsync(baseUrl, credential, ct);
                foreach (FileChild file in legacyFiles.Where(file => file.Type != "FOLDER" && !string.IsNullOrEmpty(file.Display) && !string.IsNullOrEmpty(file.Path)))
                {
                    result.Add((file.Display, file.Path));
                }
            }
            catch (Exception legacyEx)
            {
                _logger?.LogError(legacyEx, "Failed to get file details from legacy endpoint as well");
            }

            return result;
        }
    }

    public Task<List<(string Name, string Path)>> GetFileDetailsListAsync(Uri baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetFileDetailsListAsync(baseUrl.ToString().TrimEnd('/'), credential, ct);
    }

    /// <summary>
    /// Gets detailed file information including metadata and thumbnail URLs.
    /// Used for retrieving thumbnail information for display.
    /// </summary>
    /// <param name="baseUrl">The base URL of the PrusaLink API.</param>
    /// <param name="storagePath">The storage path (e.g., /local).</param>
    /// <param name="filePath">The path to the file within the storage.</param>
    /// <param name="credential">Printer credential for digest authentication.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    public async Task<FileInfoBase> GetFileDetailsAsync(string baseUrl, string storagePath, string filePath, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        return await _apiClient.GetFileInfoAsync(baseUrl, storagePath, filePath, credential, ct: ct);
    }

    public Task<FileInfoBase> GetFileDetailsAsync(Uri baseUrl, string storagePath, string filePath, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetFileDetailsAsync(baseUrl.ToString().TrimEnd('/'), storagePath, filePath, credential, ct);
    }

    // Convenience helpers previously provided as extensions
    public async Task<PrintJobProgress?> GetPrintProgressAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            Job? job = await _apiClient.GetJobAsync(baseUrl, credential, ct);
            return job == null
                ? null
                : new PrintJobProgress
                {
                    JobId = job.Id,
                    State = job.State,
                    Progress = job.Progress,
                    TimePrinting = job.TimePrinting,
                    TimeRemaining = job.TimeRemaining,
                    FileName = job.File?.DisplayName ?? job.File?.Name,
                    InaccurateEstimates = job.InaccurateEstimates
                };
        }
        catch
        {
            return null;
        }
    }

    public async Task<SimplePrinterStatus?> GetPrinterStatusAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            StatusInfo status = await _apiClient.GetStatusAsync(baseUrl, credential, ct);

            return new SimplePrinterStatus
            {
                State = status.Printer.State,
                IsOnline = !string.Equals(status.Printer.State, PrinterStates.Error, StringComparison.OrdinalIgnoreCase),
                NozzleTemp = status.Printer.TempNozzle,
                NozzleTarget = status.Printer.TargetNozzle,
                BedTemp = status.Printer.TempBed,
                BedTarget = status.Printer.TargetBed,
                AxisX = status.Printer.AxisX,
                AxisY = status.Printer.AxisY,
                AxisZ = status.Printer.AxisZ,
                FanSpeed = status.Printer.FanPrint,
                FlowRate = status.Printer.Flow,
                SpeedMultiplier = status.Printer.Speed
            };
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> IsPrintingAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            StatusInfo status = await _apiClient.GetStatusAsync(baseUrl, credential, ct);
            return string.Equals(status.Printer.State, PrinterStates.Printing, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> PausePrintAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            Job? job = await _apiClient.GetJobAsync(baseUrl, credential, ct);
            return job?.Id != null && await _apiClient.PauseJobAsync(baseUrl, job.Id, credential, ct);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ResumePrintAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            Job? job = await _apiClient.GetJobAsync(baseUrl, credential, ct);
            return job?.Id != null && await _apiClient.ResumeJobAsync(baseUrl, job.Id, credential, ct);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> StopPrintAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            Job? job = await _apiClient.GetJobAsync(baseUrl, credential, ct);
            return job?.Id != null && await _apiClient.StopJobAsync(baseUrl, job.Id, credential, ct);
        }
        catch
        {
            return false;
        }
    }

    public Task<bool> StopPrintAsync(Uri baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return StopPrintAsync(baseUrl.ToString(), credential, ct);
    }

    public async Task<PrinterInformation?> GetPrinterInformationAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            Farm.Infrastructure.Contracts.Printers.PrusaLink.PrinterInfo printerInfo = await _apiClient.GetInfoAsync(baseUrl, credential, ct);
            VersionInfo versionInfo = await _apiClient.GetVersionAsync(baseUrl, credential, ct);

            return new PrinterInformation
            {
                Name = printerInfo.Name,
                Location = printerInfo.Location,
                Serial = printerInfo.Serial,
                Hostname = printerInfo.Hostname,
                FirmwareVersion = versionInfo.Firmware,
                PrusaLinkVersion = versionInfo.Version,
                ApiVersion = versionInfo.Api,
                NozzleDiameter = printerInfo.NozzleDiameter,
                MinExtrusionTemp = printerInfo.MinExtrusionTemp,
                HasMmu = printerInfo.Mmu,
                SdCardReady = printerInfo.SdReady,
                HasActiveCamera = printerInfo.ActiveCamera,
                SupportsUploadByPut = versionInfo.Capabilities.TryGetValue("upload-by-put", out object? flagObj)
                    && bool.TryParse(Convert.ToString(flagObj, System.Globalization.CultureInfo.InvariantCulture), out bool flag)
                    && flag
            };
        }
        catch
        {
            return null;
        }
    }

    public Task<PrinterInformation?> GetPrinterInformationAsync(Uri baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return GetPrinterInformationAsync(baseUrl.ToString().TrimEnd('/'), credential, ct);
    }

    public async Task<StorageInformation[]> GetStorageInformationAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            StorageListResponse storageList = await _apiClient.GetStorageAsync(baseUrl, credential, ct: ct);
            return storageList.StorageList.Select(s => new StorageInformation
            {
                Name = s.Name,
                Type = s.Type,
                Path = s.Path,
                Available = s.Available,
                ReadOnly = s.ReadOnly,
                FreeSpace = s.FreeSpace,
                TotalSpace = s.TotalSpace,
                PrintFileSize = s.PrintFiles,
                SystemFileSize = s.SystemFiles
            }).ToArray();
        }
        catch
        {
            return Array.Empty<StorageInformation>();
        }
    }

    /// <summary>
    /// Access the underlying API client for advanced operations
    /// </summary>
    public IPrusaLinkApiClient ApiClient => _apiClient;

    // ========== CAPABILITY INTERFACE IMPLEMENTATIONS ==========
    async Task<List<PrinterFileInfo>> ISupportsFileList.GetFileListAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        // Use the new method that extracts file metadata including size
        return await GetFileListWithMetadataAsync(baseUrl, credential, ct);
    }

    private async Task<List<PrinterFileInfo>> GetFileListWithMetadataAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            // Try the v1 API first (more official, supports metadata)
            string storagePath = await ResolveStoragePathAsync(baseUrl, credential, ct);
            FileInfoBase folderInfo = await _apiClient.GetFileInfoAsync(baseUrl, storagePath, string.Empty, credential, ct: ct);
            if (folderInfo is FolderInfo folder)
            {
                // Return names of non-folder entries with size information
                if (folder.Children != null && folder.Children.Length > 0)
                {
                    // Upstream API encodes file vs folder in the 'Type' property
                    return folder.Children
                        .Where(f => f.Type != FileTypes.Folder)
                        .Select(f => new PrinterFileInfo
                        {
                            Name = f.Name,
                            Path = f.Name,
                            Size = f.Size,
                            Modified = f.MTimestamp > 0 ? f.MTimestamp : null,
                            ThumbnailUrl = null // PrusaLink doesn't expose thumbnail URLs yet
                        })
                        .ToList();
                }

                return [];
            }

            return [];
        }
        catch (Exception ex)
        {
            // Fallback to legacy /api/files endpoint (OctoPrint compatibility)
            _logger?.LogWarning("Failed to get file list from v1 API, trying legacy endpoint: {Message}", ex.Message);
            try
            {
                List<FileChild> legacyFiles = await _apiClient.GetFilesLegacyAsync(baseUrl, credential, ct);
                return legacyFiles
                    .Where(f => f.Type != "FOLDER" && !string.IsNullOrEmpty(f.Display))
                    .Select(f => new PrinterFileInfo
                    {
                        Name = f.Display,
                        Path = f.Display,

                        // Legacy API (FileChild model) doesn't provide size, modified timestamp, or thumbnails
                        Size = null,
                        Modified = null,
                        ThumbnailUrl = null
                    })
                    .ToList();
            }
            catch (Exception legacyEx)
            {
                _logger?.LogError(legacyEx, "Failed to get file list from legacy endpoint as well");
                return [];
            }
        }
    }

    async Task<bool> ISupportsFileUpload.UploadGcodeAsync(string baseUrl, string fileName, Stream fileContent, PrinterCredential? credential = null, CancellationToken ct = default)
        => await UploadGcodeAsync(baseUrl, fileName, fileContent, credential, ct);

    public async Task<bool> DeleteFileAsync(string baseUrl, string filePath, PrinterCredential? credential, CancellationToken ct)
        => await _apiClient.DeleteFileAsync(baseUrl, "/local/", filePath.TrimStart('/'), credential, force: false, ct);

    async Task<bool> ISupportsStartPrint.StartPrintAsync(string baseUrl, string fileName, PrinterCredential? credential = null, CancellationToken ct = default)
        => await StartPrintAsync(baseUrl, fileName, credential, ct);

    async Task<string?> ISupportsCamera.GetCameraStreamUrlAsync(string baseUrl, int? frontendPort = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            // PrusaLink doesn't expose camera URLs directly through main API
            // Would need custom implementation if camera is configured
            return null;
        }
        catch
        {
            return null;
        }
    }

    async Task<string?> ISupportsCamera.GetCameraSnapshotUrlAsync(string baseUrl, int? frontendPort = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            // PrusaLink doesn't expose camera URLs directly through main API
            return null;
        }
        catch
        {
            return null;
        }
    }

    async Task<StandardPrinterInfo> ISupportsPrinterInformation.GetPrinterInformationAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            PrinterInformation? info = await GetPrinterInformationAsync(baseUrl, credential, ct);
            return new StandardPrinterInfo
            {
                Name = info?.Name ?? "Unknown",
                Firmware = info?.FirmwareVersion ?? "Unknown",
                BackendVersion = info?.PrusaLinkVersion,
                ApiVersion = info?.ApiVersion,
                Serial = string.IsNullOrWhiteSpace(info?.Serial) ? null : info?.Serial,
                Model = "Prusa MK" // PrusaLink doesn't expose model info directly
            };
        }
        catch
        {
            return new StandardPrinterInfo { Name = "Unknown", Firmware = "Unknown", Model = "Unknown" };
        }
    }

    /// <summary>
    /// ISupportsControlOperations implementations - pause, resume, and cancel operations.
    /// PrusaLink supports job cancel via StopPrintAsync.
    /// Pause/Resume require HTTP Digest Auth via legacy /api/job endpoint.
    /// Credential should contain Username and Password for digest auth operations.
    /// </summary>
    public async Task<bool> PauseAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        if (credential?.HasDigestAuth != true)
        {
            _logger?.LogWarning("[PrusaLink] Pause requires digest authentication credentials");
            return false;
        }

        return await _apiClient.PausePrintLegacyAsync(baseUrl, credential, ct);
    }

    public async Task<bool> ResumeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        if (credential?.HasDigestAuth != true)
        {
            _logger?.LogWarning("[PrusaLink] Resume requires digest authentication credentials");
            return false;
        }

        return await _apiClient.ResumePrintLegacyAsync(baseUrl, credential, ct);
    }

    public async Task<bool> CancelAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
        => await StopPrintAsync(baseUrl, credential, ct);

    /// <summary>
    /// ISupportsMovement implementations - home and jog operations.
    /// These require HTTP Digest Auth via legacy /api/printer/printhead endpoint.
    /// Credential should contain Username and Password for digest auth operations.
    /// </summary>
    public async Task<bool> HomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        if (credential?.HasDigestAuth != true && credential?.HasApiKey != true)
        {
            _logger?.LogWarning("[PrusaLink] Home requires an API key or digest auth credentials at {BaseUrl}", baseUrl);
            return false;
        }

        return await _apiClient.HomePrintHeadLegacyAsync(baseUrl, homeX: true, homeY: true, homeZ: true, credential, ct);
    }

    public async Task<bool> SendHomeAsync(string baseUrl, CancellationToken ct = default)
    {
        // Without credentials, we can't perform the operation
        _logger?.LogWarning("[PrusaLink] SendHome requires digest auth credentials at {BaseUrl}", baseUrl);
        return false;
    }

    public async Task<bool> HomeXYAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        // Use PrinterCredential directly
        if (credential?.HasDigestAuth != true && credential?.HasApiKey != true)
        {
            _logger?.LogWarning("[PrusaLink] HomeXY requires an API key or digest auth credentials at {BaseUrl}", baseUrl);
            return false;
        }

        return await _apiClient.HomePrintHeadLegacyAsync(baseUrl, homeX: true, homeY: true, homeZ: false, credential, ct);
    }

    public async Task<bool> HomeZAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        // Use PrinterCredential directly
        if (credential?.HasDigestAuth != true && credential?.HasApiKey != true)
        {
            _logger?.LogWarning("[PrusaLink] HomeZ requires an API key or digest auth credentials at {BaseUrl}", baseUrl);
            return false;
        }

        return await _apiClient.HomePrintHeadLegacyAsync(baseUrl, homeX: false, homeY: false, homeZ: true, credential, ct);
    }

    public async Task<bool> MoveAsync(string baseUrl, double? x = null, double? y = null, double? z = null, double? f = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        // Use PrinterCredential directly
        if (credential?.HasDigestAuth != true && credential?.HasApiKey != true)
        {
            _logger?.LogWarning("[PrusaLink] Move requires an API key or digest auth credentials at {BaseUrl}", baseUrl);
            return false;
        }

        return await _apiClient.JogPrintHeadLegacyAsync(baseUrl, x, y, z, f, credential, ct);
    }

    public async Task<bool> MoveToAsync(string baseUrl, double? x = null, double? y = null, double? z = null, double? f = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        // PrusaLink legacy API only supports relative jog, not absolute positioning
        _logger?.LogWarning("[PrusaLink] MoveToAsync (absolute positioning) not supported via legacy API at {BaseUrl}", baseUrl);
        return false;
    }

    /// <summary>
    /// ISupportsTemperatureControl implementation - set hotend and bed temperatures.
    /// Requires HTTP Digest Auth via legacy /api/printer/tool and /api/printer/bed endpoints.
    /// Credential should contain Username and Password for digest auth operations.
    /// </summary>
    public async Task<bool> SetTemperaturesAsync(string baseUrl, double? hotendTemp = null, double? bedTemp = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        // Use PrinterCredential directly
        if (credential?.HasDigestAuth != true)
        {
            _logger?.LogWarning("[PrusaLink] SetTemperatures requires digest auth credentials at {BaseUrl}", baseUrl);
            return false;
        }

        bool success = true;

        // Set hotend temperature if specified
        if (hotendTemp.HasValue)
        {
            bool toolResult = await _apiClient.SetToolTemperatureLegacyAsync(baseUrl, hotendTemp.Value, credential, toolIndex: 0, ct);
            if (!toolResult)
            {
                _logger?.LogWarning("[PrusaLink] Failed to set hotend temperature to {HotendTempValue}°C at {BaseUrl}", hotendTemp.Value, baseUrl);
                success = false;
            }
        }

        // Set bed temperature if specified
        if (bedTemp.HasValue)
        {
            bool bedResult = await _apiClient.SetBedTemperatureLegacyAsync(baseUrl, bedTemp.Value, credential, ct);
            if (!bedResult)
            {
                _logger?.LogWarning("[PrusaLink] Failed to set bed temperature to {BedTempValue}°C at {BaseUrl}", bedTemp.Value, baseUrl);
                success = false;
            }
        }

        return success;
    }

    /// <summary>
    /// ISupportsFilamentUsageQuery implementation — uses PrusaLink job metadata for filament usage.
    /// PrusaLink provides slicer-estimated filament usage from file metadata (not actual extrusion tracking).
    /// </summary>
#pragma warning disable CA1033
    async Task<double?> ISupportsFilamentUsageQuery.GetLastJobFilamentUsageGramsAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct)
#pragma warning restore CA1033
    {
        try
        {
            // PrusaLink's job endpoint includes file metadata with slicer estimates
            Job? job = await _apiClient.GetJobAsync(baseUrl, credential, ct);
            double? grams = job?.File?.Meta?.FilamentUsedG;
            if (grams is > 0)
            {
                return grams.Value;
            }

            // Fallback: try converting from mm if grams unavailable
            double? mm = job?.File?.Meta?.FilamentUsedMm;
            if (mm is > 0)
            {
                // Standard PLA 1.75mm rough estimate
                return mm.Value / 335.0;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to get filament usage from PrusaLink job metadata");
            return null;
        }
    }
}

#pragma warning restore CS1066
