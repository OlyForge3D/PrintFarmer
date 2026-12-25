#pragma warning disable S1006, S1939, CS1066 // Default parameters, interface inheritance, and optional arguments on interface implementations are intentional

using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Contracts.Printers.Moonraker;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.OctoPrint;

public partial class OctoPrintClient(
    HttpClient httpClient,
    ILogger<OctoPrintClient>? logger = null,
    BackendTimeoutSettings? timeouts = null,
    TimeProvider? timeProvider = null) : IOctoPrintClient,
    ISupportsFileDownload,
    ISupportsSensorTelemetry,
    ISupportsFileList,
    ISupportsFileUpload,
    ISupportsFileDelete,
    ISupportsStartPrint,
    ISupportsUploadAndPrint,
    ISupportsCamera,
    ISupportsPrinterInformation,
    ISupportsHistory,
    ISupportsTemperatureControl,
    ISupportsControlOperations,
    ISupportsGcodeExecution,
    ISupportsOctoPrintTemperature,
    ISupportsMovement,
    ISupportsFilamentUsageQuery
{
    private readonly HttpClient _httpClient = httpClient;
    private readonly ILogger<OctoPrintClient>? _logger = logger;
    private readonly BackendTimeoutSettings _timeouts = timeouts ?? new BackendTimeoutSettings();

    // Drives the per-request command deadlines; file-inventory scan budgets use _inventoryTimeProvider.
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // Configuration
    private int DefaultTimeoutSeconds => _timeouts.CommandTimeoutSeconds;

    private const int MaxRetryAttempts = 3;
    private const int RetryDelayMs = 1000;
    private const int HistoryPageSize = 100;
    private const int MaxHistoryPagesForList = 20;
    private const int MaxHistoryEntriesForList =
        HistoryPageSize * MaxHistoryPagesForList;

    private const int MaxHistoryPagesForTotals = 20;
    private const int MaxHistoryEntriesForTotals =
        HistoryPageSize * MaxHistoryPagesForTotals;

    private const int MaxHistoryPageBytes = 2 * 1024 * 1024;

    // Keep HttpClient internal; callers should use IOctoPrintClient.SendAsync
    internal HttpClient HttpClient => _httpClient;

    /// <summary>
    /// Normalizes a base URL by ensuring it doesn't have a trailing slash.
    /// </summary>
    /// <param name="baseUrl">The base URL to normalize</param>
    /// <returns>Normalized URL without trailing slash</returns>
    private static string NormalizeBaseUrl(string baseUrl)
    {
        return string.IsNullOrWhiteSpace(baseUrl)
            ? throw new ArgumentException("Base URL cannot be null or empty", nameof(baseUrl))
            : baseUrl.TrimEnd('/');
    }

    /// <summary>
    /// Logs an HTTP request for debugging purposes.
    /// </summary>
    /// <param name="request">The HTTP request message to log.</param>
    private void LogRequest(HttpRequestMessage request)
    {
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
        {
            _logger.LogDebug(
                "OctoPrint HTTP Request: {Method} {Uri}",
                request.Method,
                request.RequestUri);
        }
    }

    /// <summary>
    /// Logs an HTTP response for debugging purposes.
    /// </summary>
    /// <param name="response">The HTTP response message to log.</param>
    private void LogResponse(HttpResponseMessage response)
    {
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
        {
            _logger.LogDebug(
                "OctoPrint HTTP Response: {StatusCode} {ReasonPhrase}",
                response.StatusCode,
                response.ReasonPhrase);
        }
    }

    /// <summary>
    /// Logs an error or warning.
    /// </summary>
    /// <param name="message">The error or warning message to log.</param>
    /// <param name="ex">Optional exception associated with the error.</param>
    private void LogError(string message, Exception? ex = null)
    {
        if (ex != null)
        {
            _logger?.LogError(ex, "OctoPrint Client Error: {Message}", message);
        }
        else
        {
            _logger?.LogWarning("OctoPrint Client Warning: {Message}", message);
        }
    }

    /// <summary>
    /// Executes an HTTP request with retry logic and timeout handling.
    /// </summary>
    /// <param name="request">The HTTP request to send</param>
    /// <param name="timeoutSeconds">Timeout in seconds (default: 30)</param>
    /// <param name="allowRetry">Whether a transient transport failure may be retried.</param>
    /// <param name="timeoutAsTimeoutException">
    /// Whether an internal request timeout is surfaced as a
    /// <see cref="TimeoutException"/>.
    /// </param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The HTTP response</returns>
    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpRequestMessage request,
        int timeoutSeconds = 0,
        bool allowRetry = true,
        bool timeoutAsTimeoutException = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (timeoutSeconds <= 0)
        {
            timeoutSeconds = DefaultTimeoutSeconds;
        }

        LogRequest(request);

        byte[]? bufferedContent = null;
        List<KeyValuePair<string, IEnumerable<string>>>? bufferedContentHeaders = null;
        if (request.Content is not null)
        {
            bufferedContent = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            bufferedContentHeaders = request.Content.Headers
                .Select(header =>
                    new KeyValuePair<string, IEnumerable<string>>(
                        header.Key,
                        header.Value.ToArray()))
                .ToList();
            request.Content = CreateBufferedContent(
                bufferedContent,
                bufferedContentHeaders);
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), _timeProvider);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        int attemptNumber = 0;
        while (true)
        {
            attemptNumber++;
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                HttpResponseMessage response = await _httpClient.SendAsync(request, cts.Token);
                LogResponse(response);
                return response;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Timeout occurred
                LogError($"Request timeout after {timeoutSeconds} seconds");
                if (timeoutAsTimeoutException)
                {
                    throw new TimeoutException(
                        $"OctoPrint request timeout after {timeoutSeconds} seconds.");
                }

                throw new HttpRequestException($"OctoPrint request timeout after {timeoutSeconds} seconds");
            }
            catch (HttpRequestException ex)
                when (allowRetry &&
                      attemptNumber < MaxRetryAttempts &&
                      IsTransientError(ex))
            {
                // Transient error - retry
                LogError($"Transient error on attempt {attemptNumber}, retrying in {RetryDelayMs}ms", ex);
                await Task.Delay(RetryDelayMs * attemptNumber, cancellationToken); // Exponential backoff

                // Recreate request for retry (important: HttpRequestMessage can only be sent once)
                request = CloneRequest(
                    request,
                    bufferedContent,
                    bufferedContentHeaders);
            }
        }
    }

    /// <summary>
    /// Determines if an exception is transient (worth retrying).
    /// </summary>
    /// <param name="ex">The HTTP request exception to evaluate.</param>
    /// <returns>True if the error is transient and worth retrying; otherwise, false.</returns>
    private static bool IsTransientError(HttpRequestException ex)
    {
        // Retry on connection errors, timeouts, and 5xx errors
        return ex.InnerException is IOException or TimeoutException
               || ex.Message.Contains("Connection", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Creates a copy of an HTTP request (since requests can only be sent once).
    /// </summary>
    /// <param name="request">The HTTP request message to clone.</param>
    /// <param name="bufferedContent">The exact buffered request body.</param>
    /// <param name="bufferedContentHeaders">The original content headers.</param>
    /// <returns>A new HttpRequestMessage with the same properties as the original.</returns>
    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage request,
        byte[]? bufferedContent,
        List<KeyValuePair<string, IEnumerable<string>>>? bufferedContentHeaders)
    {
        var newRequest = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };

        // Copy headers
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            newRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        // Copy content if present
        if (bufferedContent is not null && bufferedContentHeaders is not null)
        {
            newRequest.Content = CreateBufferedContent(
                bufferedContent,
                bufferedContentHeaders);
        }

        return newRequest;
    }

    private static ByteArrayContent CreateBufferedContent(
        byte[] content,
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        var buffered = new ByteArrayContent(content);
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
        {
            buffered.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return buffered;
    }

    public async Task<bool> TestConnectionAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/version");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request, timeoutSeconds: _timeouts.StatusPollTimeoutSeconds);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Test connection failed", ex);
            return false;
        }
    }

    public async Task<OctoPrintPrinterState?> GetPrinterStateAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/printer");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, cancellationToken: ct);
            string content = await response.Content.ReadAsStringAsync(ct);
            return ParsePrinterState(content);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogError("Get printer state failed", ex);
            return null;
        }
    }

    public async Task<OctoPrintJobStatus?> GetJobStatusAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/job");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, cancellationToken: ct);
            string content = await response.Content.ReadAsStringAsync(ct);
            return ParseJobStatus(content);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogError("Get job status failed", ex);
            return null;
        }
    }

    public async Task<bool> StartJobAsync(string baseUrl, PrinterCredential? credential, string fileName)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);

        // OctoPrint API: Select and start print via /api/files/local/{filename}
        // This endpoint requires URL encoding of special characters in filename
        string encodedFileName = Uri.EscapeDataString(fileName);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/files/local/{encodedFileName}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        var payload = new { command = "select", print = true };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(
                request,
                allowRetry: false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Start job failed", ex);
            throw;
        }
    }

    /// <summary>
    /// ISupportsStartPrint implementation — delegates to StartJobAsync.
    /// </summary>
    public Task<bool> StartPrintAsync(string baseUrl, string fileName, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        return StartJobAsync(baseUrl, credential, fileName);
    }

    public async Task<bool> CancelJobAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/job");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        var payload = new { command = "cancel" };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Cancel job failed", ex);
            throw;
        }
    }

    public async Task<bool> PauseJobAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/job");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        var payload = new { command = "pause", action = "pause" };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Pause job failed", ex);
            throw;
        }
    }

    public async Task<bool> ResumeJobAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/job");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        var payload = new { command = "pause", action = "resume" };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Resume job failed", ex);
            throw;
        }
    }

    public Task<string?> GetCameraStreamUrlAsync(string baseUrl, PrinterCredential? credential)
    {
        // OctoPrint camera stream is typically a static URL, not an API call
        // This can be constructed from the baseUrl or stored in the printer config
        baseUrl = NormalizeBaseUrl(baseUrl);
        return Task.FromResult<string?>($"{baseUrl}/webcam/?action=stream");
    }

    public async Task<string[]> GetFileNameListAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/files/local?recursive=true");
            request.Headers.Add("X-Api-Key", credential?.ApiKey);
            HttpResponseMessage response = await SendWithRetryAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                return Array.Empty<string>();
            }

            string jsonContent = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(jsonContent);
            JsonElement root = doc.RootElement;

            List<string> files = new();
            if (root.TryGetProperty("files", out JsonElement filesArray))
            {
                ExtractFileNamesFromJson(filesArray, files, string.Empty);
            }

            return files.ToArray();
        }
        catch (Exception ex)
        {
            LogError("Get file list failed", ex);
            return Array.Empty<string>();
        }
    }

    private static void ExtractFileNamesFromJson(JsonElement element, List<string> files, string path)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray().Where(item =>
                         item.TryGetProperty("name", out _) && item.TryGetProperty("type", out _)))
            {
                JsonElement nameEl = item.GetProperty("name");
                JsonElement typeEl = item.GetProperty("type");
                string name = nameEl.GetString() ?? string.Empty;
                string type = typeEl.GetString() ?? string.Empty;
                string fullPath = string.IsNullOrEmpty(path) ? name : $"{path}/{name}";

                // Filter for machine code files (gcode)
                if (type.Equals("machinecode", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(fullPath);
                }
            }
        }
    }

    public async Task<PrinterDto> CreatePrinterDtoAsync(Printer printer, string printerStateJson, string jobStatusJson, PrinterCredential? credential, CancellationToken ct = default)
    {
        // Check for position and spool manager plugins
        bool hasPositionPlugin = false;
        string normalizedUrl = NormalizeBaseUrl(printer.ServerUrl);
        try
        {
            using HttpRequestMessage pluginsRequest = new(HttpMethod.Get, $"{normalizedUrl}/api/plugins");
            pluginsRequest.Headers.Add("X-Api-Key", credential?.ApiKey);
            HttpResponseMessage pluginsResponse = await SendWithRetryAsync(pluginsRequest, cancellationToken: ct);
            string pluginsJson = await pluginsResponse.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(pluginsJson))
            {
                using JsonDocument doc = JsonDocument.Parse(pluginsJson);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("plugins", out JsonElement pluginsProp))
                {
                    foreach (JsonElement plugin in pluginsProp.EnumerateArray().Where(plugin => plugin.TryGetProperty("key", out _)))
                    {
                        JsonElement keyProp = plugin.GetProperty("key");
                        string? key = keyProp.GetString();
                        if (!string.IsNullOrEmpty(key) && (key.Equals("display_current_position", StringComparison.OrdinalIgnoreCase) || key.Equals("positioninfo", StringComparison.OrdinalIgnoreCase)))
                        {
                            hasPositionPlugin = true;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        // Parse printer state JSON
        bool isOnline = false;
        string? state = null;
        double? hotendTemp = null;
        double? bedTemp = null;
        double? hotendTarget = null;
        double? bedTarget = null;
        double? x = null, y = null, z = null;

        if (!string.IsNullOrWhiteSpace(printerStateJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(printerStateJson);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("state", out JsonElement stateProp))
                {
                    state = stateProp.GetString();
                    isOnline = state != null && state != "Offline";
                }

                if (root.TryGetProperty("temperature", out JsonElement tempProp))
                {
                    if (tempProp.TryGetProperty("tool0", out JsonElement tool0))
                    {
                        if (tool0.TryGetProperty("actual", out JsonElement actual))
                        {
                            hotendTemp = actual.GetDouble();
                        }

                        if (tool0.TryGetProperty("target", out JsonElement target))
                        {
                            hotendTarget = target.GetDouble();
                        }
                    }

                    if (tempProp.TryGetProperty("bed", out JsonElement bed))
                    {
                        if (bed.TryGetProperty("actual", out JsonElement actual))
                        {
                            bedTemp = actual.GetDouble();
                        }

                        if (bed.TryGetProperty("target", out JsonElement target))
                        {
                            bedTarget = target.GetDouble();
                        }
                    }
                }

                if (hasPositionPlugin && root.TryGetProperty("position", out JsonElement posProp))
                {
                    if (posProp.TryGetProperty("x", out JsonElement xProp))
                    {
                        x = xProp.GetDouble();
                    }

                    if (posProp.TryGetProperty("y", out JsonElement yProp))
                    {
                        y = yProp.GetDouble();
                    }

                    if (posProp.TryGetProperty("z", out JsonElement zProp))
                    {
                        z = zProp.GetDouble();
                    }
                }
            }
            catch
            {
            }
        }

        // Parse job JSON
        double? progress = null;
        string? jobName = null;
        if (!string.IsNullOrWhiteSpace(jobStatusJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(jobStatusJson);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("progress", out JsonElement progressProp) && progressProp.TryGetProperty("completion", out JsonElement completion))
                {
                    progress = completion.GetDouble();
                }

                if (root.TryGetProperty("job", out JsonElement jobProp) && jobProp.TryGetProperty("file", out JsonElement fileProp) && fileProp.TryGetProperty("name", out JsonElement nameProp))
                {
                    jobName = nameProp.GetString();
                }
            }
            catch
            {
            }
        }

        return new PrinterDto(
            Id: printer.Id,
            Name: printer.Name,
            Notes: printer.Notes,
            IsOnline: isOnline,
            State: state,
            ManufacturerName: printer.Manufacturer?.Name,
            ModelName: printer.Model?.Name,
            Progress: progress,
            JobName: jobName,
            FileName: PrinterStatusDto.ExtractFileName(jobName),
            ThumbnailUrl: null,
            CameraStreamUrl: await GetCameraStreamUrlAsync(printer.ServerUrl, credential),
            CameraSnapshotUrl: null,
            HotendTemp: hotendTemp,
            BedTemp: bedTemp,
            HotendTarget: hotendTarget,
            BedTarget: bedTarget,
            X: x,
            Y: y,
            Z: z,
            Backend: PrinterBackend.OctoPrint,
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
            PrintGuardEnabled: printer.PrintGuardEnabled);
    }

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        return SendWithRetryAsync(request, cancellationToken: cancellationToken);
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
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        try
        {
            int requestedStart = Math.Max(0, start ?? 0);
            int? requestedLimit = limit is > 0 ? limit : null;
            bool requiresFullScan =
                since.HasValue ||
                before.HasValue ||
                !string.IsNullOrWhiteSpace(order) ||
                !requestedLimit.HasValue;
            long requestedEnd = requestedLimit.HasValue
                ? (long)requestedStart + requestedLimit.Value
                : long.MaxValue;

            int offset = 0;
            int sourceCount = -1;
            int examinedCount = 0;
            int pagesFetched = 0;
            bool reachedSourceEnd = false;
            var allJobs = new List<HistoryJob>();
            var excludedEntries = new List<HistoryExcludedEntryEvidence>();
            while (true)
            {
                int pageSize = !requiresFullScan
                    ? (int)Math.Min(
                        HistoryPageSize,
                        Math.Max(1L, requestedEnd - allJobs.Count))
                    : HistoryPageSize;
                HistoryListResponse? fetchedPage = await FetchOctoPrintHistoryPageAsync(
                    baseUrl,
                    pageSize,
                    offset,
                    credential,
                    ct);
                if (fetchedPage is null)
                {
                    return null;
                }

                HistoryListResponse page = fetchedPage;
                pagesFetched++;
                int examined = page.ExaminedSourceEntries;
                if (examined > pageSize ||
                    (examined > 0 && page.Count < offset + examined))
                {
                    throw new InvalidDataException(
                        "OctoPrint history count did not cover the returned source page.");
                }

                if (sourceCount < 0)
                {
                    sourceCount = page.Count;
                    if (requiresFullScan &&
                        sourceCount > MaxHistoryEntriesForList)
                    {
                        throw new InvalidDataException(
                            $"OctoPrint history contains {sourceCount} entries, exceeding the authoritative list scan limit of {MaxHistoryEntriesForList}.");
                    }
                }
                else if (page.Count != sourceCount)
                {
                    throw new InvalidDataException(
                        "OctoPrint history count changed during an authoritative list scan.");
                }

                allJobs.AddRange(page.Jobs);
                excludedEntries.AddRange(page.ExcludedEntries);
                examinedCount += examined;
                if (examinedCount > MaxHistoryEntriesForList)
                {
                    throw new InvalidDataException(
                        $"OctoPrint history list exceeded the authoritative scan limit of {MaxHistoryEntriesForList} source entries.");
                }

                offset += examined;
                reachedSourceEnd = offset == sourceCount;
                bool requestedRangeFilled =
                    !requiresFullScan &&
                    allJobs.Count >= requestedEnd;
                if (reachedSourceEnd || requestedRangeFilled)
                {
                    break;
                }

                if (examined == 0 || offset > sourceCount)
                {
                    throw new InvalidDataException(
                        "OctoPrint history ended before the advertised source count.");
                }

                if (pagesFetched >= MaxHistoryPagesForList ||
                    examinedCount >= MaxHistoryEntriesForList)
                {
                    throw new InvalidDataException(
                        $"OctoPrint history list exceeded the authoritative scan bounds of {MaxHistoryPagesForList} pages and {MaxHistoryEntriesForList} source entries.");
                }
            }

            IEnumerable<HistoryJob> filtered = allJobs;
            if (since.HasValue)
            {
                double sinceSeconds = new DateTimeOffset(NormalizeUtc(since.Value))
                    .ToUnixTimeMilliseconds() / 1000d;
                filtered = filtered.Where(job => job.StartTime > sinceSeconds);
            }

            if (before.HasValue)
            {
                double beforeSeconds = new DateTimeOffset(NormalizeUtc(before.Value))
                    .ToUnixTimeMilliseconds() / 1000d;
                filtered = filtered.Where(job => job.StartTime < beforeSeconds);
            }

            filtered = string.Equals(order, "asc", StringComparison.OrdinalIgnoreCase)
                ? filtered.OrderBy(job => job.StartTime)
                : string.Equals(order, "desc", StringComparison.OrdinalIgnoreCase)
                    ? filtered.OrderByDescending(job => job.StartTime)
                    : filtered;
            HistoryJob[] filteredJobs = filtered.ToArray();
            HistoryJob[] requestedJobs = filteredJobs
                .Skip(requestedStart)
                .Take(requestedLimit ?? int.MaxValue)
                .ToArray();
            if (!requiresFullScan &&
                requestedEnd <= sourceCount &&
                requestedJobs.Length < requestedLimit!.Value)
            {
                throw new InvalidDataException(
                    "OctoPrint history contained excluded entries that prevented proving the requested range.");
            }

            bool coversRequestedRange = requiresFullScan
                ? reachedSourceEnd
                : requestedLimit.HasValue &&
                  (requestedJobs.Length >= requestedLimit.Value || reachedSourceEnd);
            return new HistoryListResponse
            {
                Count = requiresFullScan ? filteredJobs.Length : sourceCount,
                Jobs = requestedJobs,
                ExaminedSourceEntries = examinedCount,
                AuthorityEvidence = new HistoryListAuthorityEvidence(
                    "octoprint",
                    Math.Max(sourceCount, examinedCount),
                    examinedCount,
                    StartsAtBeginning: true,
                    HasUnambiguousEnd: reachedSourceEnd,
                    CoversRequestedRange: coversRequestedRange,
                    ExcludedEntryCount: excludedEntries.Count),
                ExcludedEntries = [.. excludedEntries],
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            LogError("Get history list timed out", ex);
            throw new TimeoutException("OctoPrint history request timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            LogError("Get history list transport failed", ex);
            throw;
        }
        catch (InvalidDataException ex)
        {
            LogError("Get history list validation failed", ex);
            throw;
        }
        catch (Exception ex)
        {
            LogError("Get history list failed", ex);
            return null;
        }
    }

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    private async Task<HistoryListResponse?> FetchOctoPrintHistoryPageAsync(
        string baseUrl,
        int? limit,
        int start,
        PrinterCredential? credential,
        CancellationToken ct,
        bool timeoutAsTimeoutException = false)
    {
        var queryParams = new List<string>();
        if (limit.HasValue)
        {
            queryParams.Add($"limit={limit.Value}");
        }

        queryParams.Add($"start={start}");
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{baseUrl}/api/history?{string.Join("&", queryParams)}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        using HttpResponseMessage response = await SendWithRetryAsync(
            request,
            timeoutAsTimeoutException: timeoutAsTimeoutException,
            cancellationToken: ct);
        response.EnsureSuccessStatusCode();
        string content = await ReadBoundedStringAsync(
            response.Content,
            MaxHistoryPageBytes,
            "OctoPrint history response",
            ct);
        return ParseOctoPrintHistoryList(content);
    }

    private static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        int maxBytes,
        string responseName,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            throw new InvalidDataException(
                $"{responseName} exceeded the size limit.");
        }

        await using Stream stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxBytes)
            {
                throw new InvalidDataException(
                    $"{responseName} exceeded the size limit.");
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }

        return Encoding.UTF8.GetString(
            buffer.GetBuffer(),
            0,
            (int)buffer.Length);
    }

    public async Task<HistoryJob?> GetHistoryJobAsync(string baseUrl, string jobId, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/history/{Uri.EscapeDataString(jobId)}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, cancellationToken: ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new HistoryJobNotFoundException(
                    $"OctoPrint history job {jobId} was not found.");
            }

            response.EnsureSuccessStatusCode();
            string content = await response.Content.ReadAsStringAsync(ct);
            HistoryJob? parsed = ParseOctoPrintHistoryJob(content);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.JobId))
            {
                throw new InvalidDataException(
                    $"OctoPrint returned malformed history detail for {jobId}.");
            }

            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogError("Get history job failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Gets history totals (wrapper for interface compatibility)
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<HistoryTotals?> GetHistoryTotalsAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        try
        {
            IReadOnlyList<HistoryJob> jobs =
                await FetchCompleteHistoryForTotalsAsync(
                    baseUrl,
                    credential,
                    ct);

            double totalPrintTime = 0;
            double totalFilamentUsed = 0;

            foreach (HistoryJob job in jobs.Where(job =>
                         job.Status.Equals(
                             "Completed",
                             StringComparison.OrdinalIgnoreCase)))
            {
                totalPrintTime += job.PrintDuration;
                totalFilamentUsed += job.FilamentUsed;
            }

            return new HistoryTotals
            {
                JobTotals = new JobTotals
                {
                    TotalJobs = jobs.Count,
                    TotalPrintTime = totalPrintTime,
                    TotalFilamentUsed = totalFilamentUsed
                }
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            LogError("Get history totals timed out", ex);
            throw new TimeoutException(
                "OctoPrint history totals request timed out.",
                ex);
        }
        catch (SocketException ex)
        {
            LogError("Get history totals transport failed", ex);
            throw new HttpRequestException(
                "OctoPrint history totals transport failed.",
                ex);
        }
        catch (IOException ex)
        {
            LogError("Get history totals transport failed", ex);
            throw new HttpRequestException(
                "OctoPrint history totals transport failed.",
                ex);
        }
        catch (Exception ex)
        {
            LogError("Get history totals failed", ex);
            throw;
        }
    }

    private async Task<IReadOnlyList<HistoryJob>>
        FetchCompleteHistoryForTotalsAsync(
            string baseUrl,
            PrinterCredential? credential,
            CancellationToken ct)
    {
        var jobs = new List<HistoryJob>();
        int expectedSourceCount = -1;
        int offset = 0;

        for (int pageNumber = 0;
             pageNumber < MaxHistoryPagesForTotals;
             pageNumber++)
        {
            HistoryListResponse? fetchedPage =
                await FetchOctoPrintHistoryPageAsync(
                    baseUrl,
                    HistoryPageSize,
                    offset,
                    credential,
                    ct,
                    timeoutAsTimeoutException: true);
            if (fetchedPage is null)
            {
                throw new InvalidDataException(
                    "OctoPrint returned malformed history while calculating totals.");
            }

            HistoryListResponse page = fetchedPage;
            int examined = page.ExaminedSourceEntries;
            if (expectedSourceCount < 0)
            {
                expectedSourceCount = page.Count;
                if (expectedSourceCount > MaxHistoryEntriesForTotals)
                {
                    throw new InvalidDataException(
                        $"OctoPrint history contains {expectedSourceCount} entries, exceeding the authoritative totals limit of {MaxHistoryEntriesForTotals}.");
                }
            }
            else if (page.Count != expectedSourceCount)
            {
                throw new InvalidDataException(
                    "OctoPrint history count changed while calculating totals.");
            }

            if (examined > HistoryPageSize ||
                (examined > 0 && page.Count < offset + examined))
            {
                throw new InvalidDataException(
                    "OctoPrint history page exceeded the requested range.");
            }

            if (page.ExcludedEntries.Length > 0)
            {
                throw new InvalidDataException(
                    "OctoPrint history contained malformed entries, so authoritative totals could not be calculated.");
            }

            jobs.AddRange(page.Jobs);
            offset += examined;
            if (offset == expectedSourceCount)
            {
                if (jobs.Count != expectedSourceCount)
                {
                    throw new InvalidDataException(
                        "OctoPrint history totals did not cover every source entry.");
                }

                return jobs;
            }

            if (examined == 0 || offset > expectedSourceCount)
            {
                throw new InvalidDataException(
                    "OctoPrint history ended before the advertised source count.");
            }
        }

        throw new InvalidDataException(
            $"OctoPrint history totals exceeded the authoritative paging limit of {MaxHistoryPagesForTotals} pages.");
    }

    /// <summary>
    /// Deletes a job from history (wrapper for interface compatibility)
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="jobId">The job identifier to delete</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<bool> DeleteHistoryJobAsync(string baseUrl, string jobId, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Delete, $"{baseUrl}/api/history/{Uri.EscapeDataString(jobId)}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Delete history job failed", ex);
            return false;
        }
    }

    /// <summary>
    /// Sets temperatures (unified method for both bed and hotend temperatures)
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="hotendTemp">Target hotend temperature in Celsius (optional)</param>
    /// <param name="bedTemp">Target bed temperature in Celsius (optional)</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<bool> SetTemperaturesAsync(string baseUrl, double? hotendTemp = null, double? bedTemp = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool success = true;

        if (bedTemp.HasValue)
        {
            success = await SetBedTempAsync(baseUrl, credential, bedTemp.Value, ct) && success;
        }

        if (hotendTemp.HasValue)
        {
            success = await SetHotendTempAsync(baseUrl, credential, hotendTemp.Value, "tool0", ct) && success;
        }

        return success;
    }

    public async Task<bool> SendGcodeAsync(string baseUrl, PrinterCredential? credential, string gcode)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/printer/command");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        // Use JsonSerializer to properly escape special characters and newlines
        var payload = new { command = gcode };
        string json = JsonSerializer.Serialize(payload);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Send gcode failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Homes all axes using native OctoPrint API (preferred over gcode).
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    public Task<bool> SendHomeAsync(string baseUrl, PrinterCredential? credential)
        => SendHomeAsync(baseUrl, credential, CancellationToken.None);

    private async Task<bool> SendHomeAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/printer/printhead");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        var homeCommand = new { command = "home", axes = new[] { "x", "y", "z" } };
        string json = JsonSerializer.Serialize(homeCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, allowRetry: false, cancellationToken: ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Send home failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Homes XY axes only using native OctoPrint API.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<bool> HomeXYAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/printer/printhead");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        var homeCommand = new { command = "home", axes = new[] { "x", "y" } };
        string json = JsonSerializer.Serialize(homeCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, allowRetry: false, cancellationToken: ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Home XY failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Homes Z axis only using native OctoPrint API.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<bool> HomeZAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/printer/printhead");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        var homeCommand = new { command = "home", axes = new[] { "z" } };
        string json = JsonSerializer.Serialize(homeCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, allowRetry: false, cancellationToken: ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Home Z failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Sets target temperature for bed using native OctoPrint API (preferred method).
    /// Uses /api/printer/bed endpoint which is the OctoPrint-native way to control bed temperature.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="bedTemp">Target bed temperature in Celsius (0 to turn off)</param>
    public Task<bool> SetBedTempAsync(string baseUrl, PrinterCredential? credential, double bedTemp)
        => SetBedTempAsync(baseUrl, credential, bedTemp, CancellationToken.None);

    private async Task<bool> SetBedTempAsync(string baseUrl, PrinterCredential? credential, double bedTemp, CancellationToken ct)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/printer/bed");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        var bedCommand = new { command = "target", target = (int)bedTemp };
        string json = JsonSerializer.Serialize(bedCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, cancellationToken: ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                throw new Farm.Infrastructure.Services.Printers.PrinterBackendBusyException(
                    $"OctoPrint refused bed temperature (409 Conflict) at {baseUrl}.");
            }

            return response.IsSuccessStatusCode;
        }
        catch (Farm.Infrastructure.Services.Printers.PrinterBackendBusyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogError("Set bed temperature failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Sets target temperature for hotend (tool) using native OctoPrint API.
    /// Uses the /api/printer/tool endpoint with the "target" command.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="hotendTemp">Target temperature in Celsius (0 to turn off)</param>
    /// <param name="tool">Tool index to set temperature for (default "tool0" for first hotend)</param>
    public Task<bool> SetHotendTempAsync(string baseUrl, PrinterCredential? credential, double hotendTemp, string tool = "tool0")
        => SetHotendTempAsync(baseUrl, credential, hotendTemp, tool, CancellationToken.None);

    private async Task<bool> SetHotendTempAsync(string baseUrl, PrinterCredential? credential, double hotendTemp, string tool, CancellationToken ct)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/printer/tool");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        var toolCommand = new { command = "target", targets = new Dictionary<string, int> { { tool, (int)hotendTemp } } };
        string json = JsonSerializer.Serialize(toolCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, cancellationToken: ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                throw new Farm.Infrastructure.Services.Printers.PrinterBackendBusyException(
                    $"OctoPrint refused hotend temperature (409 Conflict) at {baseUrl}.");
            }

            return response.IsSuccessStatusCode;
        }
        catch (Farm.Infrastructure.Services.Printers.PrinterBackendBusyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogError("Set hotend temperature failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Pauses the current print job. Implements ISupportsControlOperations.PauseAsync.
    /// </summary>
    public Task<bool> PauseAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
        => PauseJobAsync(baseUrl, credential);

    /// <summary>
    /// Resumes a paused print job. Implements ISupportsControlOperations.ResumeAsync.
    /// </summary>
    public Task<bool> ResumeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
        => ResumeJobAsync(baseUrl, credential);

    /// <summary>
    /// Cancels the current print job. Implements ISupportsControlOperations.CancelAsync.
    /// </summary>
    public Task<bool> CancelAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
        => CancelJobAsync(baseUrl, credential);

    public Task<bool> CancelPrintAsync(string baseUrl, PrinterCredential? credential)
        => CancelJobAsync(baseUrl, credential);

    /// <summary>
    /// Jogs the printhead (moves axes incrementally without homing).
    /// Allows relative movement for bed leveling, nozzle positioning, etc.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="x">X axis movement (mm), optional</param>
    /// <param name="y">Y axis movement (mm), optional</param>
    /// <param name="z">Z axis movement (mm), optional</param>
    /// <param name="speed">Movement speed (mm/min), optional</param>
    /// <returns>Success status</returns>
    public Task<bool> JogAsync(string baseUrl, PrinterCredential? credential, double? x = null, double? y = null, double? z = null, double? speed = null)
        => JogAsync(baseUrl, credential, x, y, z, CancellationToken.None);

    private async Task<bool> JogAsync(string baseUrl, PrinterCredential? credential, double? x, double? y, double? z, CancellationToken ct)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/printer/printhead");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        // Build jog command with only provided axes
        var jogCommand = new { command = "jog", x = x ?? 0, y = y ?? 0, z = z ?? 0 };
        string json = JsonSerializer.Serialize(jogCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            using HttpResponseMessage response = await SendWithRetryAsync(request, allowRetry: false, cancellationToken: ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                throw new Farm.Infrastructure.Services.Printers.PrinterBackendBusyException(
                    $"OctoPrint refused jog (409 Conflict) at {baseUrl}.");
            }

            return response.IsSuccessStatusCode;
        }
        catch (Farm.Infrastructure.Services.Printers.PrinterBackendBusyException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogError("Jog printhead failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Connects the printer (initiates connection to physical device).
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <returns>Success status</returns>
    public async Task<bool> ConnectAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/connection");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        request.Content = new StringContent("{\"command\":\"connect\"}", Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Connect to printer failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Disconnects the printer (closes connection to physical device).
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <returns>Success status</returns>
    public async Task<bool> DisconnectAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/connection");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        request.Content = new StringContent("{\"command\":\"disconnect\"}", Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Disconnect from printer failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Gets the current connection state of the printer.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <returns>JSON string with connection information</returns>
    public async Task<string> GetConnectionStateAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/connection");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            LogError("Get connection state failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Gets file details/metadata for a specific file on the printer.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="path">File path (e.g., "folder/file.gcode" or just "file.gcode")</param>
    /// <returns>JSON string with file metadata (name, size, date, hash, etc.)</returns>
    public async Task<string> GetFileDetailsAsync(string baseUrl, PrinterCredential? credential, string path)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);

        // Ensure path doesn't start with slash (OctoPrint expects clean paths)
        string cleanPath = path.TrimStart('/');
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/files/local/{cleanPath}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            LogError("Get file details failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Moves or renames a file or folder on the printer.
    /// Uses OctoPrint /api/files/local/{path} POST endpoint with "move" command.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="source">Source file/folder path (e.g., "old_name.gcode")</param>
    /// <param name="destination">Destination path (e.g., "new_folder/new_name.gcode")</param>
    /// <returns>Success status</returns>
    public async Task<bool> MoveFileAsync(string baseUrl, PrinterCredential? credential, string source, string destination)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);

        // Clean paths
        string cleanSource = source.TrimStart('/');
        string cleanDestination = destination.TrimStart('/');

        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/files/local/{cleanSource}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        // Build move command
        var moveCommand = new { command = "move", destination = cleanDestination };
        string json = JsonSerializer.Serialize(moveCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Move file failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Deletes a file or folder from the printer.
    /// Uses OctoPrint /api/files/local/{path} DELETE endpoint.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="filePath">File/folder path to delete (e.g., "folder/file.gcode")</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Success status</returns>
    public async Task<bool> DeleteFileAsync(string baseUrl, string filePath, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);

        // Clean path
        string cleanPath = filePath.TrimStart('/');

        using HttpRequestMessage request = new(HttpMethod.Delete, $"{baseUrl}/api/files/local/{cleanPath}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Delete file failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Creates a new folder on the printer's storage.
    /// Uses OctoPrint /api/files/local/{path} POST endpoint with "makedir" command.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="path">Path where folder should be created (e.g., "folder")</param>
    /// <param name="folderName">Name of the new folder</param>
    /// <returns>Success status</returns>
    public async Task<bool> CreateFolderAsync(string baseUrl, PrinterCredential? credential, string path, string folderName)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);

        // Clean path - use empty string for root, otherwise clean the path
        string cleanPath = string.IsNullOrWhiteSpace(path) ? string.Empty : path.TrimStart('/');

        // Build the full endpoint path
        string endpoint = string.IsNullOrEmpty(cleanPath)
            ? $"{baseUrl}/api/files/local"
            : $"{baseUrl}/api/files/local/{cleanPath}";

        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        // Build makedir command
        var mkdirCommand = new { command = "makedir", foldername = folderName };
        string json = JsonSerializer.Serialize(mkdirCommand);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Create folder failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Uploads a gcode file to the printer.
    /// Uses OctoPrint /api/files/local POST endpoint with multipart form data.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="fileContent">File content as byte array</param>
    /// <param name="fileName">Name of the file to upload</param>
    /// <param name="path">Optional destination folder (e.g., "folder" or null for root)</param>
    /// <param name="startPrint">Whether to start printing immediately after upload</param>
    /// <returns>Success status</returns>
    public async Task<bool> UploadFileAsync(string baseUrl, PrinterCredential? credential, byte[] fileContent, string fileName, string? path = null, bool startPrint = false)
    {
        using HttpResponseMessage response = await SendUploadFileAsync(
            baseUrl,
            credential,
            fileContent,
            fileName,
            path,
            startPrint,
            CancellationToken.None);
        return response.IsSuccessStatusCode;
    }

    private async Task<HttpResponseMessage> SendUploadFileAsync(
        string baseUrl,
        PrinterCredential? credential,
        byte[] fileContent,
        string fileName,
        string? path,
        bool startPrint,
        CancellationToken ct)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);

        // Build endpoint URL
        string endpoint = path == null || string.IsNullOrWhiteSpace(path)
            ? $"{baseUrl}/api/files/local"
            : $"{baseUrl}/api/files/local/{path.TrimStart('/')}";

        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        // Build multipart form data
        using var content = new MultipartFormDataContent();

        // Add file content
        var streamContent = new ByteArrayContent(fileContent);
        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        content.Add(streamContent, "file", fileName);

        // Add print parameter if requested
        if (startPrint)
        {
            content.Add(new StringContent("true"), "print");
        }

        request.Content = content;

        try
        {
            return await SendWithRetryAsync(
                request,
                cancellationToken: ct,
                allowRetry: !startPrint);
        }
        catch (Exception ex)
        {
            LogError("Upload file failed", ex);
            throw;
        }
    }

    // Priority 3: Settings Management

    /// <summary>
    /// Gets OctoPrint server configuration/settings.
    /// Includes API version, data folder, temperature profiles, and other settings.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <returns>JSON string with server settings</returns>
    public async Task<string> GetSettingsAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/settings");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            LogError("Get settings failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Updates OctoPrint server settings.
    /// Allows configuration changes via API.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="settingsJson">JSON settings object to update</param>
    /// <returns>Success status</returns>
    public async Task<bool> UpdateSettingsAsync(string baseUrl, PrinterCredential? credential, string settingsJson)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/settings");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        request.Content = new StringContent(settingsJson, Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Update settings failed", ex);
            throw;
        }
    }

    // Priority 3: System Operations

    /// <summary>
    /// Restarts the OctoPrint server.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <returns>Success status</returns>
    public async Task<bool> RestartServerAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/system/commands/core/restart");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        request.Content = new StringContent(string.Empty, Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError("Restart server failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Gets detailed system information about the OctoPrint server.
    /// Includes operating system, Python version, OctoPrint version, and environment details.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <returns>JSON string with system information</returns>
    public async Task<string> GetSystemInfoAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/system");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            LogError("Get system info failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Executes a system command on the OctoPrint host via the system endpoint.
    /// Requires system command plugin or appropriate permissions.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="commandId">System command ID to execute (e.g., "reboot", "shutdown")</param>
    /// <returns>Success status</returns>
    public async Task<bool> ExecuteSystemCommandAsync(string baseUrl, PrinterCredential? credential, string commandId)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/system/commands/core/{commandId}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);
        request.Content = new StringContent(string.Empty, Encoding.UTF8, "application/json");

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LogError($"Execute system command '{commandId}' failed", ex);
            throw;
        }
    }

    // Priority 3: Server Info

    /// <summary>
    /// Gets detailed version information for OctoPrint server components.
    /// Includes OctoPrint version, OS, Python version, and plugin versions.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <returns>JSON string with detailed version information</returns>
    public async Task<string> GetVersionInfoAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/version");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            HttpResponseMessage response = await SendWithRetryAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            LogError("Get version info failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Downloads the contents of a gcode file from OctoPrint storage.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="filePath">File path relative to local storage (e.g., "my_print.gcode")</param>
    /// <returns>File contents as byte array</returns>
    public async Task<byte[]> DownloadFileAsync(string baseUrl, PrinterCredential? credential, string filePath)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);

        // Clean up file path - remove leading/trailing slashes
        filePath = filePath?.TrimStart('/').TrimEnd('/') ?? string.Empty;

        using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/downloads/files/local/{filePath}");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        try
        {
            LogRequest(request);
            HttpResponseMessage response = await SendWithRetryAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                LogError($"Download file failed with status {response.StatusCode}", null);
                throw new HttpRequestException($"Download file failed: {response.StatusCode}");
            }

            byte[] content = await response.Content.ReadAsByteArrayAsync();
            LogResponse(response);
            return content;
        }
        catch (Exception ex)
        {
            LogError("Download file failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Selects a file for printing without automatically starting the print job.
    /// Use this to prepare a file; call StartJobAsync to begin printing.
    /// </summary>
    /// <param name="baseUrl">Base URL of OctoPrint server</param>
    /// <param name="credential">Printer credential for authentication</param>
    /// <param name="filePath">File path relative to local storage (e.g., "my_print.gcode")</param>
    /// <returns>Success status</returns>
    public async Task<bool> LoadFileAsync(string baseUrl, PrinterCredential? credential, string filePath)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        using HttpRequestMessage request = new(HttpMethod.Post, $"{baseUrl}/api/job");
        request.Headers.Add("X-Api-Key", credential?.ApiKey);

        // Create the select command
        var selectCommand = new { command = "select", file = filePath };
        string jsonContent = JsonSerializer.Serialize(selectCommand);
        request.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        try
        {
            LogRequest(request);
            HttpResponseMessage response = await SendWithRetryAsync(request);
            bool success = response.IsSuccessStatusCode;

            if (!success)
            {
                LogError($"Load file failed with status {response.StatusCode}", null);
            }
            else
            {
                LogResponse(response);
            }

            return success;
        }
        catch (Exception ex)
        {
            LogError("Load file failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Parses OctoPrint history JSON response into a HistoryListResponse object.
    /// </summary>
    /// <param name="historyJson">JSON response from OctoPrint history endpoint</param>
    private static HistoryListResponse? ParseOctoPrintHistoryList(string historyJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(historyJson);
            JsonElement root = doc.RootElement;

            // Check if the response indicates success
            if (!root.TryGetProperty("success", out JsonElement successProp) || !successProp.GetBoolean())
            {
                return null;
            }

            if (!root.TryGetProperty("results", out JsonElement resultsProp) ||
                resultsProp.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            List<HistoryJob> jobs = new();
            List<HistoryExcludedEntryEvidence> excludedEntries = new();
            int examinedEntries = resultsProp.GetArrayLength();
            foreach (JsonElement jobElement in resultsProp.EnumerateArray())
            {
                HistoryJob? job = ParseOctoPrintJobElement(
                    jobElement,
                    requireCompleteListEntry: true);
                if (job is null)
                {
                    try
                    {
                        excludedEntries.Add(
                            CreateExcludedHistoryEvidence(jobElement));
                    }
                    catch (Exception)
                    {
                        excludedEntries.Add(new HistoryExcludedEntryEvidence(
                            BackendJobId: null,
                            Filename: null,
                            StartTime: null,
                            Reason: "malformed_history_entry"));
                    }

                    continue;
                }

                jobs.Add(job);
            }

            if (!root.TryGetProperty("count", out JsonElement countProp) ||
                !countProp.TryGetInt32(out int count) ||
                count < 0 ||
                count < examinedEntries)
            {
                return null;
            }

            return new HistoryListResponse
            {
                Count = count,
                Jobs = jobs.ToArray(),
                ExaminedSourceEntries = examinedEntries,
                ExcludedEntries = excludedEntries.ToArray(),
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses a single OctoPrint job element into a HistoryJob object.
    /// </summary>
    /// <param name="jobElement">JSON element representing a job from OctoPrint</param>
    /// <param name="requireCompleteListEntry">Whether list-authority fields are mandatory.</param>
    private static HistoryJob? ParseOctoPrintJobElement(
        JsonElement jobElement,
        bool requireCompleteListEntry = false)
    {
        try
        {
            if (jobElement.ValueKind != JsonValueKind.Object ||
                !jobElement.TryGetProperty("name", out JsonElement nameProp) ||
                nameProp.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(nameProp.GetString()))
            {
                return null;
            }

            var job = new HistoryJob
            {
                Filename = nameProp.GetString()!,
                JobId = nameProp.GetString()!,
            };

            bool successPresent =
                jobElement.TryGetProperty("success", out JsonElement successProp);
            bool timestampPresent =
                jobElement.TryGetProperty("timestamp", out JsonElement timestampProp);
            if ((successPresent &&
                 successProp.ValueKind is not JsonValueKind.True and not JsonValueKind.False) ||
                (timestampPresent && timestampProp.ValueKind != JsonValueKind.Number))
            {
                return null;
            }

            bool hasSuccess = successPresent;
            bool hasTimestamp = timestampPresent;
            if (requireCompleteListEntry && (!hasSuccess || !hasTimestamp))
            {
                return null;
            }

            if (hasSuccess)
            {
                job.Status = successProp.GetBoolean() ? "Completed" : "Failed";
            }

            if (hasTimestamp)
            {
                job.StartTime = timestampProp.GetDouble();
            }

            if (jobElement.TryGetProperty("printTime", out JsonElement printTimeProp) && printTimeProp.ValueKind != JsonValueKind.Null)
            {
                if (printTimeProp.ValueKind != JsonValueKind.Number)
                {
                    return null;
                }

                job.PrintDuration = printTimeProp.GetDouble();
            }

            if (jobElement.TryGetProperty("filament", out JsonElement filamentProp) && filamentProp.ValueKind == JsonValueKind.Object && filamentProp.TryGetProperty("length", out JsonElement lengthProp))
            {
                if (lengthProp.ValueKind != JsonValueKind.Number)
                {
                    return null;
                }

                job.FilamentUsed = lengthProp.GetDouble() / 1000.0; // Convert from mm to m
            }

            if (jobElement.TryGetProperty("completionTime", out JsonElement completionProp) && completionProp.ValueKind != JsonValueKind.Null)
            {
                if (completionProp.ValueKind != JsonValueKind.Number)
                {
                    return null;
                }

                job.EndTime = completionProp.GetDouble();
            }

            return job;
        }
        catch
        {
            return null;
        }
    }

    private static HistoryExcludedEntryEvidence CreateExcludedHistoryEvidence(
        JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return new HistoryExcludedEntryEvidence(
                BackendJobId: null,
                Filename: null,
                StartTime: null,
                Reason: "malformed_history_entry");
        }

        string? filename = TryReadString(entry, "name");
        return new HistoryExcludedEntryEvidence(
            TryReadString(entry, "id") ?? filename,
            filename,
            TryReadNumber(entry, "timestamp"),
            "malformed_history_entry");
    }

    private static string? TryReadString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : property.ToString();
    }

    private static double? TryReadNumber(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out JsonElement property) &&
        property.ValueKind == JsonValueKind.Number &&
        property.TryGetDouble(out double value)
            ? value
            : null;

    /// <summary>
    /// Parses an OctoPrint history job detail JSON response into a HistoryJob object.
    /// </summary>
    /// <param name="jobJson">JSON response from OctoPrint job detail endpoint</param>
    private static HistoryJob? ParseOctoPrintHistoryJob(string jobJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(jobJson);
            JsonElement root = doc.RootElement;

            // Check if the response indicates success
            if (!root.TryGetProperty("success", out JsonElement successProp) || !successProp.GetBoolean())
            {
                return null;
            }

            // The actual job data is in the root (not nested under "result")
            return ParseOctoPrintJobElement(root);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses OctoPrint /api/printer response into OctoPrintPrinterState.
    /// </summary>
    /// <param name="json">JSON response from OctoPrint printer state endpoint</param>
    private static OctoPrintPrinterState? ParsePrinterState(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            var state = new OctoPrintPrinterState();

            if (root.TryGetProperty("state", out JsonElement stateObj))
            {
                if (stateObj.TryGetProperty("text", out JsonElement textProp))
                {
                    state.State = textProp.GetString() ?? string.Empty;
                }

                if (stateObj.TryGetProperty("flags", out JsonElement flagsProp))
                {
                    if (flagsProp.TryGetProperty("operational", out JsonElement opProp))
                    {
                        state.Operational = opProp.GetBoolean();
                    }

                    if (flagsProp.TryGetProperty("printing", out JsonElement printProp))
                    {
                        state.Printing = printProp.GetBoolean();
                    }
                }
            }

            if (root.TryGetProperty("temperature", out JsonElement tempObj))
            {
                state.Temperatures = new Dictionary<string, object>();
                foreach (JsonProperty prop in tempObj.EnumerateObject())
                {
                    state.Temperatures[prop.Name] = prop.Value.GetRawText();
                }
            }

            return state;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Parses OctoPrint /api/job response into OctoPrintJobStatus.
    /// </summary>
    /// <param name="json">JSON response from OctoPrint job status endpoint</param>
    private static OctoPrintJobStatus? ParseJobStatus(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            var status = new OctoPrintJobStatus();

            if (root.TryGetProperty("job", out JsonElement jobObj))
            {
                if (jobObj.TryGetProperty("file", out JsonElement fileObj) && fileObj.TryGetProperty("name", out JsonElement nameProp))
                {
                    status.Filename = nameProp.GetString();
                }

                if (jobObj.TryGetProperty("filament", out JsonElement filamentObj))
                {
                    status.Filament = new Dictionary<string, object>();
                    foreach (JsonProperty prop in filamentObj.EnumerateObject())
                    {
                        status.Filament[prop.Name] = prop.Value.GetRawText();
                    }
                }
            }

            if (root.TryGetProperty("progress", out JsonElement progressObj))
            {
                if (progressObj.TryGetProperty("completion", out JsonElement completionProp) && completionProp.ValueKind != JsonValueKind.Null)
                {
                    status.Progress = completionProp.GetDouble(); // OctoPrint sends 0-100, keep as-is
                }

                if (progressObj.TryGetProperty("printTime", out JsonElement printTimeProp) && printTimeProp.ValueKind != JsonValueKind.Null)
                {
                    status.PrintTime = printTimeProp.GetDouble();
                }

                if (progressObj.TryGetProperty("printTimeLeft", out JsonElement leftProp) && leftProp.ValueKind != JsonValueKind.Null)
                {
                    status.PrintTimeLeft = leftProp.GetDouble();
                }
            }

            return status;
        }
        catch
        {
            return null;
        }
    }

    // ========== ISupportsFileDownload ==========

    /// <summary>
    /// Downloads a file from OctoPrint storage without credentials (ISupportsFileDownload).
    /// </summary>
    public async Task<byte[]?> DownloadFileAsync(string baseUrl, string filePath, CancellationToken ct = default)
    {
        try
        {
            string url = $"{baseUrl.TrimEnd('/')}/api/files/local/{Uri.EscapeDataString(filePath)}";
            HttpResponseMessage response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);

            return !response.IsSuccessStatusCode ? null : await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch
        {
            return null;
        }
    }

    // ========== ISupportsFileList ==========

    /// <summary>
    /// Gets a list of files with metadata from the printer (ISupportsFileList).
    /// </summary>
    public async Task<List<PrinterFileInfo>> GetFileListAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        return await GetFileListWithMetadataAsync(baseUrl, credential);
    }

    private async Task<List<PrinterFileInfo>> GetFileListWithMetadataAsync(string baseUrl, PrinterCredential? credential)
    {
        baseUrl = NormalizeBaseUrl(baseUrl);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, $"{baseUrl}/api/files/local?recursive=true");
            request.Headers.Add("X-Api-Key", credential?.ApiKey);
            HttpResponseMessage response = await SendWithRetryAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            string jsonContent = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(jsonContent);
            JsonElement root = doc.RootElement;

            List<PrinterFileInfo> files = new();
            if (root.TryGetProperty("files", out JsonElement filesArray))
            {
                ExtractFileInfoFromJson(filesArray, files, string.Empty);
            }

            return files;
        }
        catch (Exception ex)
        {
            LogError("Get file list failed", ex);
            return [];
        }
    }

    private static void ExtractFileInfoFromJson(JsonElement element, List<PrinterFileInfo> files, string path)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray().Where(item =>
                         item.TryGetProperty("name", out _) && item.TryGetProperty("type", out _)))
            {
                JsonElement nameEl = item.GetProperty("name");
                JsonElement typeEl = item.GetProperty("type");
                string name = nameEl.GetString() ?? string.Empty;
                string type = typeEl.GetString() ?? string.Empty;
                string fullPath = string.IsNullOrEmpty(path) ? name : $"{path}/{name}";

                // Filter for machine code files (gcode)
                if (type.Equals("machinecode", StringComparison.OrdinalIgnoreCase))
                {
                    // Extract size if available
                    long? size = null;
                    if (item.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.ValueKind == JsonValueKind.Number)
                    {
                        size = sizeEl.GetInt64();
                    }

                    // Extract modified timestamp if available (OctoPrint uses "date" field with Unix timestamp in seconds)
                    long? modified = null;
                    if (item.TryGetProperty("date", out JsonElement dateEl) && dateEl.ValueKind == JsonValueKind.Number)
                    {
                        long timestamp = (long)dateEl.GetDouble();
                        modified = timestamp;
                    }

                    files.Add(new PrinterFileInfo
                    {
                        Name = Path.GetFileName(fullPath),
                        Path = fullPath,
                        Size = size,
                        Modified = modified,
                        ThumbnailUrl = null // OctoPrint doesn't expose thumbnail URLs
                    });
                }
            }
        }
    }

    // ========== ISupportsFileUpload ==========

    /// <summary>
    /// Uploads a G-code file to the printer (ISupportsFileUpload).
    /// </summary>
    public async Task<bool> UploadGcodeAsync(string baseUrl, string fileName, Stream fileContent, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        // Convert Stream to byte array for the existing UploadFileAsync method
        if (fileContent is MemoryStream ms)
        {
            return await UploadFileAsync(baseUrl, credential, ms.ToArray(), fileName, null, false);
        }

        using var memoryStream = new MemoryStream();
        await fileContent.CopyToAsync(memoryStream, ct);
        return await UploadFileAsync(baseUrl, credential, memoryStream.ToArray(), fileName, null, false);
    }

    // ========== ISupportsUploadAndPrint ==========

    /// <summary>
    /// Uploads a G-code file and starts printing it on OctoPrint in a single API call.
    /// OctoPrint natively supports the "print" parameter on its upload endpoint,
    /// making this an atomic operation.
    /// </summary>
    public async Task<UploadAndPrintResult> UploadAndStartPrintAsync(string baseUrl, string fileName, Stream fileContent, PrinterCredential? credential = null, IProgress<UploadAndPrintStage>? progress = null, CancellationToken ct = default)
    {
        // OctoPrint supports upload+start as a single atomic operation via the "print" form param.
        progress?.Report(UploadAndPrintStage.Uploading);

        byte[] bytes;
        if (fileContent is MemoryStream ms)
        {
            bytes = ms.ToArray();
        }
        else
        {
            using var memoryStream = new MemoryStream();
            await fileContent.CopyToAsync(memoryStream, ct);
            bytes = memoryStream.ToArray();
        }

        try
        {
            using HttpResponseMessage response = await SendUploadFileAsync(
                baseUrl,
                credential,
                bytes,
                fileName,
                path: null,
                startPrint: true,
                ct);
            if (!response.IsSuccessStatusCode)
            {
                progress?.Report(UploadAndPrintStage.Failed);
                return (int)response.StatusCode is >= 400 and < 500
                    ? UploadAndPrintResult.FailedBeforeStart(
                        UploadAndPrintStage.StartingPrint,
                        $"OctoPrint explicitly rejected upload+print with HTTP {(int)response.StatusCode}.")
                    : UploadAndPrintResult.Unknown(
                        UploadAndPrintStage.StartingPrint,
                        $"OctoPrint upload+print outcome is unknown for {fileName}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            progress?.Report(UploadAndPrintStage.Failed);
            return UploadAndPrintResult.Unknown(
                UploadAndPrintStage.StartingPrint,
                ex.Message);
        }

        progress?.Report(UploadAndPrintStage.Completed);
        return UploadAndPrintResult.Ok();
    }

    // ========== ISupportsCamera ==========

    /// <summary>
    /// Gets the camera stream URL (ISupportsCamera overload with frontendPort).
    /// </summary>
    public async Task<string?> GetCameraStreamUrlAsync(string baseUrl, int? frontendPort = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        return await GetCameraStreamUrlAsync(baseUrl, credential);
    }

    /// <summary>
    /// Gets the camera snapshot URL (ISupportsCamera).
    /// </summary>
    public Task<string?> GetCameraSnapshotUrlAsync(string baseUrl, int? frontendPort = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            // OctoPrint snapshot is typically /webcam/?action=snapshot
            return Task.FromResult<string?>($"{baseUrl.TrimEnd('/')}/webcam/?action=snapshot");
        }
        catch
        {
            return Task.FromResult<string?>(null);
        }
    }

    // ========== ISupportsPrinterInformation ==========

    /// <summary>
    /// Gets printer information from OctoPrint version API (ISupportsPrinterInformation).
    /// </summary>
    public async Task<StandardPrinterInfo> GetPrinterInformationAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        try
        {
            string versionJson = await GetVersionInfoAsync(baseUrl, credential);
            OctoPrintVersionResponse? version = JsonSerializer.Deserialize<OctoPrintVersionResponse>(versionJson);
            return new StandardPrinterInfo
            {
                Name = "OctoPrint Printer",
                Firmware = "OctoPrint",
                BackendVersion = version?.Server,
                ApiVersion = version?.Api,
                Model = "Unknown"
            };
        }
        catch
        {
            return new StandardPrinterInfo { Name = "Unknown", Firmware = "Unknown", Model = "Unknown" };
        }
    }

    // ========== ISupportsGcodeExecution ==========

    /// <summary>
    /// Sends a raw G-code command without credentials (ISupportsGcodeExecution).
    /// </summary>
    public Task<bool> SendGcodeAsync(string baseUrl, string gcode, CancellationToken ct = default)
        => SendGcodeAsync(baseUrl, null, gcode);

    // ========== ISupportsOctoPrintTemperature ==========

    /// <summary>
    /// Sets bed temperature using API key string (ISupportsOctoPrintTemperature).
    /// </summary>
    public Task<bool> SetBedTempAsync(string baseUrl, string apiKey, double bedTemp, CancellationToken ct = default)
        => SetBedTempAsync(baseUrl, new PrinterCredential { ApiKey = apiKey }, bedTemp);

    /// <summary>
    /// Sets hotend temperature using API key string (ISupportsOctoPrintTemperature).
    /// </summary>
    public Task<bool> SetHotendTempAsync(string baseUrl, string apiKey, double hotendTemp, string tool = "tool0", CancellationToken ct = default)
        => SetHotendTempAsync(baseUrl, new PrinterCredential { ApiKey = apiKey }, hotendTemp, tool);

    // ========== ISupportsMovement ==========

    /// <summary>
    /// Homes all axes (ISupportsMovement.HomeAsync).
    /// </summary>
    public Task<bool> HomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
        => SendHomeAsync(baseUrl, credential, ct);

    /// <summary>
    /// Homes all axes without credentials (ISupportsMovement.SendHomeAsync).
    /// </summary>
    public Task<bool> SendHomeAsync(string baseUrl, CancellationToken ct = default)
        => SendHomeAsync(baseUrl, null, ct);

    /// <summary>
    /// Moves the printer incrementally (ISupportsMovement.MoveAsync).
    /// </summary>
    public Task<bool> MoveAsync(string baseUrl, double? x = null, double? y = null, double? z = null, double? f = null, PrinterCredential? credential = null, CancellationToken ct = default)
        => JogAsync(baseUrl, credential, x, y, z, ct);

    /// <summary>
    /// Absolute positioning is not supported by OctoPrint (ISupportsMovement.MoveToAsync).
    /// </summary>
    public Task<bool> MoveToAsync(string baseUrl, double? x = null, double? y = null, double? z = null, double? f = null, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        _logger?.LogWarning("MoveToAsync (absolute positioning) is not supported by OctoPrint");
        return Task.FromResult(false);
    }

    /// <summary>
    /// ISupportsFilamentUsageQuery implementation — uses OctoPrint history to get filament usage.
    /// OctoPrint tracks filament.tool0.length (in mm). Convert mm → grams using PLA density estimate.
    /// </summary>
#pragma warning disable CA1033
    async Task<double?> ISupportsFilamentUsageQuery.GetLastJobFilamentUsageGramsAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct)
#pragma warning restore CA1033
    {
        try
        {
            HistoryListResponse? history = await GetHistoryListAsync(baseUrl, limit: 1, credential: credential, ct: ct);
            HistoryJob? lastJob = history?.Jobs?.FirstOrDefault();
            if (lastJob is null || lastJob.FilamentUsed <= 0)
            {
                return null;
            }

            // FilamentUsed is in meters (converted from mm in parser), convert to mm then to grams
            double actualMm = lastJob.FilamentUsed * 1000.0;

            // Standard PLA 1.75mm rough estimate: ~1g per 335mm
            return actualMm / 335.0;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to get filament usage from OctoPrint history");
            return null;
        }
    }
}
